using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Godot;
using VortexArena.Common.Config;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Materials;
using VortexArena.Game.Client.Particles;
using VortexArena.Game.Loaders;
using PType = VortexArena.Game.Client.ProjectileCatalog.ProjectileType;

namespace VortexArena.Game.Client;

/// <summary>
/// Load-scoped multi-core prewarmer that saturates CPU cores from the start of <see cref="Net.NetGame._Ready"/>
/// through the end of map/asset precaching, then shuts down cleanly so zero extra worker threads survive into
/// live gameplay.
///
/// <para>Four strict consumption-ordered priority lanes (drained 0 → 1 → 2 → 3 so the main thread never stalls
/// behind later-stage work):</para>
/// <list type="number">
///   <item><b>Lane 0 (Map &amp; Boot):</b> <c>EffectInfo</c>, <c>ParticleFont</c> (CPU load + pre-crop),
///     <see cref="ConfigLoader.ServerConfigSnapshot"/>, external <c>lm_NNNN</c> lightmap+deluxe decode &amp;
///     atlas pack, 6-face skybox decode+mux, <c>DecalSplats</c> render soup, <c>gfx/&lt;map&gt;_radar</c>,
///     exact used map textures (zero over-warm), and map <c>dpreflectcube</c> cubemaps.</item>
///   <item><b>Lane 1 (Weapons):</b> weapon <c>v_</c>/<c>h_</c>/flash model parses + off-thread mesh/anim prep
///     + weapon textures.</item>
///   <item><b>Lane 2 (Sounds &amp; Players):</b> 36 combat OGG sounds + player-model roster parses + textures.</item>
///   <item><b>Lane 3 (Items &amp; Effects):</b> projectile/gib/casing/fireball-sphere/pickup item models + textures.</item>
/// </list>
/// </summary>
internal sealed class LoadPrewarmer : IDisposable
{
    private const int PrioBoot = 0;
    private const int PrioMap = 1;
    private const int PrioWeapons = 2;
    private const int PrioPlayers = 3;
    private const int PrioItems = 4;
    private const int LaneCount = 5;

    private readonly AssetLoader _loader;
    private readonly AssetSystem _assets;
    private readonly bool _slowEncoder;
    private readonly ConcurrentQueue<Action>[] _queues = new ConcurrentQueue<Action>[LaneCount];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly List<Thread> _workers = new();
    private readonly object _workersGate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly IDisposable _concurrencyBoost;
    private IDisposable? _fullBurstBoost;
    private int _waitBoosted;

    // Dedup sets so shared models/textures/cubemaps across weapons/items/projectiles/map are warmed once.
    // Value = best (lowest) priority lane already queued for that texture so a higher-priority consumer can
    // still promote a texture that was only queued in a lower-priority lane.
    private readonly ConcurrentDictionary<string, int> _queuedTextures = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Path, int Skin), byte> _queuedModels = new();
    private readonly ConcurrentDictionary<string, byte> _queuedPlayerModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _queuedSounds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _queuedReflectCubes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _queuedModelMaterials = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _queuedWorldMaterials = new(StringComparer.OrdinalIgnoreCase);

    // Per-lane deferred material lists warmed once their lane's textures finish (zero race with WarmTextureForLoad).
    private readonly ConcurrentBag<string> _mapWorldMaterials = new();
    private readonly ConcurrentBag<string> _weaponMaterials = new();
    private readonly ConcurrentBag<string> _playerMaterials = new();
    private readonly ConcurrentBag<string> _itemMaterials = new();

    // Phase completion latches (each model/map phase has a texture/parse sub-latch that triggers material warm
    // upon reaching 0, completing the outer phase latch once all materials are cached).
    private readonly PhaseLatch _serverConfigLatch = new();
    private readonly PhaseLatch _catalogsLatch = new();
    private readonly PhaseLatch _collisionPreloadLatch = new();
    private readonly PhaseLatch _bspSurfacesLatch = new();
    private readonly PhaseLatch _effectsLatch = new();
    private readonly PhaseLatch _mapTexSubLatch = new();
    private readonly PhaseLatch _mapTexturesLatch = new();
    private readonly PhaseLatch _lightmapsLatch = new();
    private readonly PhaseLatch _worldGeometryLatch = new();
    private readonly PhaseLatch _skyboxLatch = new();
    private readonly PhaseLatch _lightGridLatch = new();
    private readonly PhaseLatch _decalsLatch = new();
    private readonly PhaseLatch _renderTexSubLatch = new();
    private readonly PhaseLatch _renderAssetsLatch = new();
    private readonly PhaseLatch _weaponTexSubLatch = new();
    private readonly PhaseLatch _weaponAssetsLatch = new();
    private readonly PhaseLatch _soundsAndPlayersTexSubLatch = new();
    private readonly PhaseLatch _soundsAndPlayersLatch = new();

    private volatile bool _stopping;
    private int _disposed;

    // Precomputed off-thread outputs consumed by the main thread.
    public ConfigLoader.ServerConfigSnapshot? PreloadedServerConfig { get; private set; }
    public BspCollisionCache.PreloadedCollision? PreloadedCollision { get; private set; }
    public ulong PreloadedBspFingerprint { get; private set; }
    public bool HasCollisionPreloadInFlight { get; private set; }
    public List<VortexArena.Engine.Simulation.ModelSurface>[]? PreloadedBspSurfaces { get; private set; }
    private static readonly string[] s_mapEntitySoundKeys = { "noise", "noise1", "noise2", "sound" };

    public ParticleFont? PreloadedOriginalFont { get; private set; }
    public ParticleFont? PreloadedAuthoredFont { get; private set; }
    public MapLoader.PreparedLightmapPages? PreloadedLightmaps { get; private set; }
    public MapLoader.PreparedWorldGeometry? PreloadedWorldGeometry { get; private set; }
    public SkyboxLoader.PreparedFaces? PreloadedSkybox { get; private set; }
    public LightGridTexture? PreloadedLightGrid { get; private set; }
    public DecalSplats.PreparedGeometry? PreloadedDecalGeometry { get; private set; }

    public LoadPrewarmer(AssetLoader loader, int? workerCount = null)
    {
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
        _assets = loader.Assets;
        _slowEncoder = AssetSystem.SlowEncoder;

        for (int i = 0; i < LaneCount; i++)
            _queues[i] = new ConcurrentQueue<Action>();

        // Prime shared textures/shaders/cubemap/StringNames on the main thread before any worker runs.
        _assets.PrimeSharedSingletons();
        _concurrencyBoost = AssetSystem.BeginLoadConcurrencyBoost();

        // Start with up to 4 base workers (ProcessorCount - 2 on 6-core hosts) so map/weapon/player/item
        // warm loads finish with zero main-thread wait stalls while leaving headroom for the main thread
        // and Godot's render thread; BoostForWait() scales up to ProcessorCount when main blocks on cold loads.
        // Under slow BC7 encoding, keep up to 2 workers so one can run serialized BC7 player-model encodes
        // (gated 1-wide inside AssetSystem) without stalling fast boot/map/sound prewarm jobs.
        int count = workerCount ?? (_slowEncoder
            ? Math.Clamp(System.Environment.ProcessorCount - 2, 1, 2)
            : Math.Clamp(System.Environment.ProcessorCount - 2, 2, 4));
        for (int i = 0; i < count; i++)
            SpawnWorker(i);
    }

    /// <summary>One thread: a wait runs the queued jobs itself until the one it waits for is done.</summary>
    [ThreadStatic] private static LoadPrewarmer? s_inline;

    private bool RunOneJob()
    {
        if (_stopping) return false;
        for (int lane = 0; lane < LaneCount; lane++)
        {
            if (!_queues[lane].TryDequeue(out Action? job)) continue;
            try { job(); }
            catch (Exception ex) { GD.PrintErr($"[LoadPrewarmer] job failed: {ex.Message}"); }
            return true;
        }
        return false;
    }

    private void SpawnWorker(int index)
    {
        if (VortexArena.Common.HostThreads.Single)
        {
            s_inline = this;
            return;
        }
        var t = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = $"XG-LoadPrewarm-{index}",
        };
        lock (_workersGate)
            _workers.Add(t);
        t.Start();
    }

    /// <summary>Scale worker pool up to ProcessorCount - 1 threads during post-collision setup on cold loads.</summary>
    public void WidenForColdLoad()
    {
        if (_stopping || _slowEncoder)
            return;
        int target = Math.Clamp(System.Environment.ProcessorCount - 1, 2, 5);
        int existing;
        lock (_workersGate)
            existing = _workers.Count;
        for (int i = existing; i < target; i++)
            SpawnWorker(i);
    }

    /// <summary>
    /// Called when the main thread finishes setup and blocks waiting on remaining cold-load asset work.
    /// Spawns burst workers up to <see cref="Environment.ProcessorCount"/> and widens S3TC compression
    /// concurrency to saturate all cores while the main thread is idle.
    /// </summary>
    public void BoostForWait()
    {
        if (_stopping || _slowEncoder)
            return;
        if (Interlocked.Exchange(ref _waitBoosted, 1) != 0)
            return;

        _fullBurstBoost = AssetSystem.BeginFullLoadCompressBurst();
        int target = Math.Max(2, System.Environment.ProcessorCount);
        int existing;
        lock (_workersGate)
            existing = _workers.Count;
        for (int i = existing; i < target; i++)
            SpawnWorker(i);
    }

    private void Enqueue(Action work, int lane)
    {
        if (_stopping) return;
        _queues[Math.Clamp(lane, 0, LaneCount - 1)].Enqueue(work);
        try { _signal.Release(); }
        catch (ObjectDisposedException) { }
    }

    private void WorkerLoop()
    {
        CancellationToken ct = _cts.Token;
        while (!_stopping)
        {
            try { _signal.Wait(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }

            if (_stopping) break;

            Action? job = null;
            for (int lane = 0; lane < LaneCount; lane++)
            {
                if (_queues[lane].TryDequeue(out job))
                    break;
            }
            if (job is not null)
            {
                try { job(); }
                catch (Exception ex)
                {
                    GD.PrintErr($"[LoadPrewarmer] worker job failed: {ex.Message}");
                }
            }
        }
    }

    private void QueueTexture(string baseName, PhaseLatch latch, int lane, bool stashForMegaBatch = false,
        bool allowSlowEncoder = false)
    {
        if (string.IsNullOrEmpty(baseName) || baseName[0] == '$')
            return;
        if (_slowEncoder && !allowSlowEncoder)
            return; // never oversubscribe BC7/CVTT with speculative worker jobs

        // Dedup, while allowing a higher-priority lane (smaller int) to promote an earlier lower-priority entry.
        while (true)
        {
            if (_queuedTextures.TryGetValue(baseName, out int existing))
            {
                if (existing <= lane)
                    return;
                if (_queuedTextures.TryUpdate(baseName, lane, existing))
                    break;
            }
            else if (_queuedTextures.TryAdd(baseName, lane))
            {
                break;
            }
        }

        // Fast skip if already GPU-cached or absent from VFS (avoids queueing ~70% absent companions).
        if (_assets.IsTextureCached(baseName))
            return;

        latch.Add();
        Enqueue(() =>
        {
            try
            {
                if (!_stopping)
                    _assets.WarmTextureForLoad(baseName, stashForMegaBatch);
            }
            finally { latch.Done(); }
        }, lane);
    }

    private void QueueReflectCube(string cubeName, PhaseLatch latch, int lane)
    {
        if (string.IsNullOrEmpty(cubeName) || !_queuedReflectCubes.TryAdd(cubeName, 0))
            return;
        latch.Add();
        Enqueue(() =>
        {
            try
            {
                if (!_stopping)
                    _assets.LoadReflectCubemap(cubeName);
            }
            finally { latch.Done(); }
        }, lane);
    }

    private void QueueModelAndTextures(string vpath, PhaseLatch texLatch, ConcurrentBag<string> matBag, int lane, int skin = 0)
    {
        if (string.IsNullOrEmpty(vpath))
            return;
        if (!_queuedModels.TryAdd((vpath.ToLowerInvariant(), skin), 0))
            return;

        texLatch.Add();
        Enqueue(() =>
        {
            try
            {
                if (_stopping) return;
                IReadOnlyList<string> mats = _loader.PrepareModel(vpath, skin);
                for (int i = 0; i < mats.Count; i++)
                {
                    string mat = mats[i];
                    if (_queuedModelMaterials.TryAdd(mat, 0))
                        matBag.Add(mat);
                    foreach (string tex in _assets.EnumerateMaterialTextureNames(mat))
                        QueueTexture(tex, texLatch, lane);
                    if (_assets.DarkPlacesRules && _assets.GetShader(mat)?.Dp.ReflectCube is { Length: > 0 } cube)
                        QueueReflectCube(cube, texLatch, lane);
                }
            }
            finally { texLatch.Done(); }
        }, lane);
    }

    private void TriggerMaterialWarm(ConcurrentBag<string> matBag, PhaseLatch outerLatch, int lane, bool isWorld)
    {
        // All model and world textures/cubemaps are already warm in AssetSystem by the time this latch fires.
        // Keep Godot Material/Shader instantiation on the main thread to avoid concurrent BaseMaterial3D /
        // ShaderMaterial races on Godot 4.6's MaterialStorage / dirty_materials under thread_model=2.
        while (matBag.TryTake(out _)) { }
        outerLatch.Done();
    }

    /// <summary>
    /// Wave 0b (launched at t=0 concurrently with <c>bsp.parse</c>): resolve the BSP's fast VFS fingerprint
    /// (zero decompression) and speculatively load + reconstruct the self-contained collision cache on a worker
    /// so <c>collision.build</c> finishes in ~2 ms verification on warm loads.
    /// </summary>
    public void StartPreloadCollision(IEnumerable<string> bspVpathCandidates, string gametype, string? cacheDir)
    {
        if (_stopping || string.IsNullOrWhiteSpace(cacheDir) || string.IsNullOrEmpty(gametype))
            return;

        ulong fp = 0;
        foreach (string vpath in bspVpathCandidates)
        {
            if (_loader.Vfs.TryGetFastFingerprint(vpath, out fp) && fp != 0)
                break;
        }
        PreloadedBspFingerprint = fp;
        if (fp == 0 || !BspCollisionCache.HasFingerprintIndex(cacheDir, fp, gametype))
            return;

        HasCollisionPreloadInFlight = true;
        _collisionPreloadLatch.Add();
        Enqueue(() =>
        {
            try
            {
                if (!_stopping)
                    PreloadedCollision = BspCollisionCache.TryPreloadByFingerprint(cacheDir, fp, gametype);
            }
            finally { _collisionPreloadLatch.Done(); }
        }, PrioBoot);
    }

    /// <summary>Wait for any speculative collision preload and verify it bit-for-bit against <paramref name="bsp"/>.</summary>
    public BspCollisionBuilder.Result? TakeVerifiedCollision(BspData bsp, IReadOnlySet<int>? droppedSubmodels)
    {
        _collisionPreloadLatch.Wait();
        BspCollisionCache.PreloadedCollision? pre = PreloadedCollision;
        PreloadedCollision = null;
        return pre is not null ? BspCollisionCache.VerifyPreloaded(bsp, pre, droppedSubmodels) : null;
    }

    /// <summary>
    /// Wave 0 (launched at t=0 before <c>StartListenServer</c>): lightweight EffectInfo + ParticleFont +
    /// off-thread server cfg snapshot so <c>bsp.parse</c> and <c>collision.build</c> stay uncontended while
    /// <c>world.boot</c> skips re-parsing 32 <c>.cfg</c> files.
    /// </summary>
    public void StartEarlyAssets(bool preloadOriginalParticles, bool preloadServerConfig)
    {
        Func<string, string?> readText = v =>
        {
            try { return _loader.Vfs.Exists(v) ? _loader.Vfs.ReadText(v) : null; }
            catch { return null; }
        };

        if (preloadServerConfig)
        {
            _serverConfigLatch.Add();
            Enqueue(() =>
            {
                try
                {
                    if (!_stopping)
                        PreloadedServerConfig = ConfigLoader.ServerConfigSnapshot.Build(
                            readText, VortexArena.Server.Cvars.RegisterDefaultsInto);
                }
                finally { _serverConfigLatch.Done(); }
            }, PrioBoot);
        }

        _catalogsLatch.Add();
        Enqueue(() =>
        {
            try
            {
                if (!_stopping)
                    VortexArena.Common.GameInit.PrewarmCatalogs();
            }
            finally { _catalogsLatch.Done(); }
        }, PrioBoot);

        // Warm the HUD reflection type scan and shared static shaders/resources off-thread so setup/warmup
        // never stalls compiling shaders or scanning assemblies on the main thread.
        Enqueue(() =>
        {
            if (_stopping) return;
            _ = VortexArena.Game.Hud.HudRegistry.PanelTypes;
            if (DisplayFramebuffer.Active)
                _ = DisplayFramebuffer.InverseOutputTable();
            ShellCasings.PrimeFadeShader(PlayerSkinShader.Shader, PlayerSkinShader.ActiveCode);
            EffectSystem.PrimeSharedShaders();
            ProjectileRenderer.PrimeSharedResources();
            FakeShadowRenderer.PrimeShader();
            VignetteOverlay.PrimeShader();
            VortexArena.Game.Hud.RadarPanel.PrimeShader();
            DecalSplats.PrimeShaders();
            _ = LightmapShader.UnshadedShader;
            _ = PlayerSkinShader.UnshadedShader;
            _ = Md3MorphShader.Shader;
            _ = WorldMegaBatch.UnshadedShader;
            _ = WorldMegaBatch.UnshadedMaskedShader;
        }, PrioBoot);

        _effectsLatch.Add();
        Enqueue(() =>
        {
            try
            {
                if (_stopping) return;
                if (preloadOriginalParticles)
                    EffectInfo.GetShared(EffectInfo.OriginalVPath, readText);
                EffectInfo.GetShared(EffectInfo.DefaultVPath, readText);
                EffectInfoOverlay.GetShared(EffectInfoOverlay.DefaultVPath, readText);
            }
            finally { _effectsLatch.Done(); }
        }, PrioBoot);

        _effectsLatch.Add();
        Enqueue(() =>
        {
            try
            {
                if (_stopping) return;
                if (preloadOriginalParticles)
                    PreloadedOriginalFont = ParticleFont.LoadFromImage(
                        _assets.LoadImage, readText, EffectInfo.OriginalRoot, precropWarmupCells: false);
                if (!preloadOriginalParticles || PreloadedOriginalFont?.Loaded != true)
                    PreloadedAuthoredFont = ParticleFont.LoadFromImage(
                        _assets.LoadImage, readText, "", precropWarmupCells: !preloadOriginalParticles);
            }
            finally { _effectsLatch.Done(); }
        }, PrioBoot);
    }

    /// <summary>
    /// Wave 2 (launched right after <c>collision.build</c>, or at t=0 for pure <c>--connect</c> clients):
    /// weapons (Lane 1), combat sounds &amp; players (Lane 2), and projectile/gib/casing/item models (Lane 3).
    /// Enumeration runs off-thread so calling this returns immediately on the main thread.
    /// </summary>
    public void StartMatchModelsAndSounds(
        bool warmAllWeapons,
        IEnumerable<string> initialPlayerModels,
        IEnumerable<(string Model, int Skin)>? initialPlayerSkins = null)
    {
        if (_stopping) return;
        var playerList = new List<string>(initialPlayerModels);
        var playerSkinList = initialPlayerSkins is not null ? new List<(string Model, int Skin)>(initialPlayerSkins) : null;
        var hudTextures = new List<string>(MenuAssetWarmer.CollectHudTextures());

        // Increment outer + texture sub-latches synchronously BEFORE enqueueing so no waiter can observe 0
        // before child jobs enqueue. Each sub-latch triggers off-thread material warming when its textures finish.
        _weaponAssetsLatch.Add();
        _weaponTexSubLatch.OnCompleted(() => TriggerMaterialWarm(_weaponMaterials, _weaponAssetsLatch, PrioMap, isWorld: false));
        _weaponTexSubLatch.Add();

        _soundsAndPlayersLatch.Add();
        _soundsAndPlayersTexSubLatch.OnCompleted(() => TriggerMaterialWarm(_playerMaterials, _soundsAndPlayersLatch, PrioMap, isWorld: false));
        _soundsAndPlayersTexSubLatch.Add();

        _renderAssetsLatch.Add();
        _renderTexSubLatch.OnCompleted(() => TriggerMaterialWarm(_itemMaterials, _renderAssetsLatch, PrioMap, isWorld: false));
        _renderTexSubLatch.Add();

        // Queue initial player models synchronously BEFORE enqueueing the async lane closure so
        // NetGame's post-world.boot QueuePlayerModels call never races ahead with useSubLatch:false
        // and skips off-thread player material warming. Voice sounds for the initial batch are fanned out
        // once in Lane 2 below (avoiding duplicate voice jobs per player worker).
        QueuePlayerModelsInternal(playerList, useSubLatch: true, queueVoiceSounds: false);

        Enqueue(() =>
        {
            try
            {
                if (_stopping) return;

                // Lane 1: Weapon models (v_ + h_ + droppable g_ pickups + muzzle flashes) + textures (consumed FIRST after camera.hud).
                if (warmAllWeapons)
                {
                    foreach (Weapon w in Weapons.All)
                    {
                        string vModel = Net.NetGame.WeaponVModelPath(w);
                        if (!string.IsNullOrEmpty(vModel))
                        {
                            string hModel = vModel.Replace("/v_", "/h_").Replace(".md3", ".iqm");
                            QueueModelAndTextures(vModel, _weaponTexSubLatch, _weaponMaterials, PrioWeapons);
                            if (hModel != vModel)
                                QueueModelAndTextures(hModel, _weaponTexSubLatch, _weaponMaterials, PrioWeapons);
                        }
                        if (!string.IsNullOrEmpty(w.ItemModel))
                        {
                            string gModel = w.ItemModel.Contains('/') ? w.ItemModel : "models/weapons/" + w.ItemModel;
                            QueueModelAndTextures(gModel, _weaponTexSubLatch, _weaponMaterials, PrioWeapons);
                        }
                    }
                    QueueModelAndTextures("models/flash.md3", _weaponTexSubLatch, _weaponMaterials, PrioWeapons);
                    QueueModelAndTextures("models/uziflash.md3", _weaponTexSubLatch, _weaponMaterials, PrioWeapons);
                }
                else
                {
                    QueueModelAndTextures("models/flash.md3", _weaponTexSubLatch, _weaponMaterials, PrioWeapons);
                    QueueModelAndTextures("models/uziflash.md3", _weaponTexSubLatch, _weaponMaterials, PrioWeapons);
                }

                // Lane 2: Combat & player-voice sounds (consumed SECOND alongside player models).
                // When DpNative is active, warm DpSampleBank directly (including misc/*, player/*, items/*,
                // announcer/*, ctf/*, and active player .sounds voice manifests) off-thread in parallel instead
                // of warming Godot's unused AudioStream cache — eliminates 257-443 KB/s main-thread cn.sounds
                // PK3 reads and first-combat sound hitches.
                VortexArena.Game.Audio.DpSampleBank? dpBank = VortexArena.Game.Audio.DpNative.Active
                    ? VortexArena.Game.Audio.DpNative.Bank((Func<string, AudioStream?>)_loader.LoadSound)
                    : null;
                var matchSamples = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (GameSound s in Sounds.All)
                {
                    if (string.IsNullOrEmpty(s.Sample))
                        continue;
                    if (dpBank is not null)
                    {
                        bool wanted = s.Sample.StartsWith("weapons/", StringComparison.OrdinalIgnoreCase)
                            || s.Sample.StartsWith("misc/", StringComparison.OrdinalIgnoreCase)
                            || s.Sample.StartsWith("player/", StringComparison.OrdinalIgnoreCase)
                            || s.Sample.StartsWith("items/", StringComparison.OrdinalIgnoreCase)
                            || s.Sample.StartsWith("announcer/", StringComparison.OrdinalIgnoreCase)
                            || s.Sample.StartsWith("ctf/", StringComparison.OrdinalIgnoreCase);
                        if (!wanted)
                            continue;
                        int globalCount = SoundVariantGroups.GlobalCount(s.NetName);
                        if (globalCount > 0)
                        {
                            for (int gi = 1; gi <= globalCount; gi++)
                                matchSamples.Add($"{s.Sample}{gi}.wav");
                        }
                        else
                        {
                            matchSamples.Add(s.Sample);
                        }
                    }
                    else if (s.Sample.StartsWith("weapons/", StringComparison.OrdinalIgnoreCase))
                    {
                        matchSamples.Add(s.Sample);
                    }
                }
                if (dpBank is not null)
                {
                    // Client debris & literal weapon/movement sounds not expanded from Sounds.All.
                    matchSamples.Add("weapons/casings1.wav");
                    matchSamples.Add("weapons/casings2.wav");
                    matchSamples.Add("weapons/casings3.wav");
                    matchSamples.Add("weapons/brass1.wav");
                    matchSamples.Add("weapons/brass2.wav");
                    matchSamples.Add("weapons/brass3.wav");
                    matchSamples.Add("weapons/rocket_fly");
                    matchSamples.Add("weapons/electro_fly");
                    matchSamples.Add("weapons/fireball_fly");
                    matchSamples.Add("weapons/fireball_fly2");
                    matchSamples.Add("weapons/seeker_fly");
                    matchSamples.Add("weapons/tag_rocket_fly");
                    matchSamples.Add("weapons/lasergun_fire.wav");
                    matchSamples.Add("weapons/shotgun_fire.wav");
                    matchSamples.Add("weapons/shotgun_melee.wav");
                    matchSamples.Add("weapons/uzi_fire.wav");
                    matchSamples.Add("weapons/grenade_fire.wav");
                    matchSamples.Add("weapons/grenade_impact.wav");
                    matchSamples.Add("weapons/grenade_det.wav");
                    matchSamples.Add("weapons/electro_fire.wav");
                    matchSamples.Add("weapons/electro_fire2.wav");
                    matchSamples.Add("weapons/electro_bounce.wav");
                    matchSamples.Add("weapons/electro_impact.wav");
                    matchSamples.Add("weapons/electro_impact_combo.wav");
                    matchSamples.Add("weapons/crylink_fire.wav");
                    matchSamples.Add("weapons/crylink_fire2.wav");
                    matchSamples.Add("weapons/crylink_impact.wav");
                    matchSamples.Add("weapons/crylink_impact2.wav");
                    matchSamples.Add("weapons/nexfire.wav");
                    matchSamples.Add("weapons/neximpact.wav");
                    matchSamples.Add("weapons/nexcharge.wav");
                    matchSamples.Add("weapons/minstanexfire.wav");
                    matchSamples.Add("weapons/hagar_fire.wav");
                    matchSamples.Add("weapons/hagar_beep.wav");
                    matchSamples.Add("weapons/hagar_load.wav");
                    matchSamples.Add("weapons/rocket_fire.wav");
                    matchSamples.Add("weapons/rocket_det.wav");
                    matchSamples.Add("weapons/rocket_impact.wav");
                    matchSamples.Add("weapons/rocket_mode.wav");
                    matchSamples.Add("weapons/fireball_fire.wav");
                    matchSamples.Add("weapons/fireball_fire2.wav");
                    matchSamples.Add("weapons/fireball_impact2.wav");
                    matchSamples.Add("weapons/fireball_prefire2.wav");
                    matchSamples.Add("weapons/flac_fire.wav");
                    matchSamples.Add("weapons/flacexp3.wav");
                    matchSamples.Add("weapons/campingrifle_fire.wav");
                    matchSamples.Add("weapons/campingrifle_fire2.wav");
                    matchSamples.Add("weapons/mine_fire.wav");
                    matchSamples.Add("weapons/mine_det.wav");
                    matchSamples.Add("weapons/mine_exp.wav");
                    matchSamples.Add("weapons/mine_stick.wav");
                    matchSamples.Add("weapons/mine_trigger.wav");
                    matchSamples.Add("weapons/mortar_stick.wav");
                    matchSamples.Add("weapons/hook_fire.wav");
                    matchSamples.Add("weapons/hook_impact.wav");
                    matchSamples.Add("weapons/hookbomb_fire.wav");
                    matchSamples.Add("weapons/seeker_fire.wav");
                    matchSamples.Add("weapons/seekerexp1.wav");
                    matchSamples.Add("weapons/seekerexp2.wav");
                    matchSamples.Add("weapons/seekerexp3.wav");
                    matchSamples.Add("weapons/strength_fire.wav");
                    matchSamples.Add("weapons/dryfire.wav");
                    matchSamples.Add("weapons/reload.wav");
                    matchSamples.Add("weapons/arc_loop.wav");
                    matchSamples.Add("weapons/arc_loop_overheat.wav");
                    matchSamples.Add("weapons/arc_stop.wav");
                    matchSamples.Add("porto/create.wav");
                    matchSamples.Add("porto/fire.wav");
                    matchSamples.Add("porto/unsupported.wav");
                    matchSamples.Add("misc/jumppad.wav");
                    matchSamples.Add("misc/teleport.wav");
                    matchSamples.Add("misc/trigger1.wav");
                    matchSamples.Add("misc/secret.wav");
                    matchSamples.Add("misc/mediumhealth.wav");
                    matchSamples.Add("misc/decreasevalue.wav");
                    matchSamples.Add("misc/poweroff.wav");
                    matchSamples.Add("misc/shield_respawn.wav");
                    matchSamples.Add("player/jump.wav");

                    if (playerSkinList is { Count: > 0 })
                        PlayerSoundResolver.CollectVoiceSamples(playerSkinList, matchSamples, includeDefault: true);
                    else
                        PlayerSoundResolver.CollectVoiceSamples(playerList, matchSamples, includeDefault: true);
                }

                foreach (string sample in matchSamples)
                {
                    if (!_queuedSounds.TryAdd(sample, 0))
                        continue;
                    if (dpBank is not null && dpBank.IsCached(sample))
                        continue;
                    string sPath = sample;
                    _soundsAndPlayersTexSubLatch.Add();
                    Enqueue(() =>
                    {
                        try
                        {
                            if (!_stopping)
                            {
                                if (dpBank is not null)
                                    dpBank.Get(sPath, forPlay: false);
                                else
                                    _loader.WarmSoundOffThread(sPath);
                            }
                        }
                        finally { _soundsAndPlayersTexSubLatch.Done(); }
                    }, PrioPlayers);
                }

                // Lane 3: Projectile, gib, casing, fireball sphere, and pickup item models + textures (consumed LAST).
                var renderModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (PType pt in Enum.GetValues<PType>())
                {
                    string? mp = ProjectileCatalog.DescOf(pt).ModelPath;
                    if (!string.IsNullOrEmpty(mp))
                        renderModels.Add(mp);
                }
                renderModels.Add("models/casing_bronze.iqm");
                renderModels.Add("models/casing_shell.mdl");
                renderModels.Add("models/sphere/sphere.md3");
                QueueTexture("models/sphere/sphere", _renderTexSubLatch, PrioItems);
                QueueTexture("particles/laserbeam", _renderTexSubLatch, PrioItems);
                QueueTexture("particles/hook_white", _renderTexSubLatch, PrioItems);
                QueueTexture("particles/hook_red", _renderTexSubLatch, PrioItems);
                QueueTexture("particles/hook_blue", _renderTexSubLatch, PrioItems);
                QueueTexture("particles/hook_yellow", _renderTexSubLatch, PrioItems);
                QueueTexture("particles/hook_pink", _renderTexSubLatch, PrioItems);
                foreach ((string gm, int skin) in ModelGibs.AllModelSkins)
                    QueueModelAndTextures(gm, _renderTexSubLatch, _itemMaterials, PrioItems, skin);
                foreach (Pickup def in Registry<Pickup>.All)
                {
                    string? mp = StartItem.ResolveModelPath(def);
                    if (!string.IsNullOrEmpty(mp))
                        renderModels.Add(mp);
                }
                foreach (string m in renderModels)
                    QueueModelAndTextures(m, _renderTexSubLatch, _itemMaterials, PrioItems);
                for (int i = 0; i < hudTextures.Count; i++)
                    QueueTexture(hudTextures[i], _renderTexSubLatch, PrioItems, allowSlowEncoder: true);
            }
            finally
            {
                _weaponTexSubLatch.Done();
                _soundsAndPlayersTexSubLatch.Done();
                _renderTexSubLatch.Done();
            }
        }, PrioWeapons);
    }

    /// <summary>Queue additional player models (skeletal parse + textures) onto Lane 2.</summary>
    public void QueuePlayerModels(IEnumerable<string> playerModels, IEnumerable<(string Model, int Skin)>? playerSkins = null)
        => QueuePlayerModelsInternal(playerModels, useSubLatch: false, queueVoiceSounds: true, playerSkins: playerSkins);

    private void QueuePlayerModelsInternal(
        IEnumerable<string> playerModels,
        bool useSubLatch,
        bool queueVoiceSounds,
        IEnumerable<(string Model, int Skin)>? playerSkins = null)
    {
        PhaseLatch latch = useSubLatch ? _soundsAndPlayersTexSubLatch : _soundsAndPlayersLatch;
        VortexArena.Game.Audio.DpSampleBank? dpBank = VortexArena.Game.Audio.DpNative.Active
            ? VortexArena.Game.Audio.DpNative.Bank((Func<string, AudioStream?>)_loader.LoadSound)
            : null;
        if (queueVoiceSounds && dpBank is not null && playerSkins is not null)
        {
            var extraSkins = new List<(string Model, int Skin)>(playerSkins);
            if (extraSkins.Count > 0)
            {
                latch.Add();
                Enqueue(() =>
                {
                    try
                    {
                        if (_stopping) return;
                        var voiceSamples = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        PlayerSoundResolver.CollectVoiceSamples(extraSkins, voiceSamples, includeDefault: false);
                        foreach (string vs in voiceSamples)
                        {
                            if (!_stopping && _queuedSounds.TryAdd(vs, 0) && !dpBank.IsCached(vs))
                                dpBank.Get(vs, forPlay: false);
                        }
                    }
                    finally { latch.Done(); }
                }, PrioPlayers);
            }
        }
        foreach (string m in playerModels)
        {
            if (string.IsNullOrEmpty(m) || !_queuedPlayerModels.TryAdd(m, 0))
                continue;
            string modelPath = m;
            latch.Add();
            Enqueue(() =>
            {
                try
                {
                    if (_stopping) return;
                    if (queueVoiceSounds && dpBank is not null && playerSkins is null)
                    {
                        var voiceSamples = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        PlayerSoundResolver.CollectVoiceSamples(new[] { modelPath }, voiceSamples, includeDefault: false);
                        foreach (string vs in voiceSamples)
                        {
                            if (!_stopping && _queuedSounds.TryAdd(vs, 0) && !dpBank.IsCached(vs))
                                dpBank.Get(vs, forPlay: false);
                        }
                    }
                    AssetLoader.SkeletalModelParse? parse = _loader.ParseSkeletalModel(modelPath, 0);
                    if (parse is null) return;
                    bool forgePrepared = false;
                    foreach (string mat in AssetLoader.EffectiveMaterials(parse))
                    {
                        if (!forgePrepared && ForgeSkinShader.Owns(mat))
                        {
                            forgePrepared = true;
                            ForgeSkinShader.Prepare(_assets.Vfs);
                        }
                        if (useSubLatch && _queuedModelMaterials.TryAdd(mat, 0))
                            _playerMaterials.Add(mat);
                        // Roster player models (especially newly forged Player Forge models) are loaded
                        // unconditionally right after sounds+models.wait — never speculative — so compress
                        // them off the main frame thread even under gl_texturecompression 2 (BC7), serialized
                        // 1-at-a-time by AssetSystem's BC7 gate.
                        foreach (string tex in _assets.EnumerateMaterialTextureNames(mat))
                            QueueTexture(tex, latch, PrioPlayers, allowSlowEncoder: true);
                        if (_assets.DarkPlacesRules && _assets.GetShader(mat)?.Dp.ReflectCube is { Length: > 0 } cube)
                            QueueReflectCube(cube, latch, PrioPlayers);
                    }
                }
                finally { latch.Done(); }
            }, PrioPlayers);
        }
    }

    /// <summary>
    /// Wave 1 (pushed onto Lane 0 immediately after <c>bsp.parse</c>):
    /// inline BSP surfaces, external lightmaps+deluxemaps (+ packed/uploaded GPU atlas), pure-C# world
    /// geometry (faces + bezier patches + occluder soup + PVS + cell regroup), 6-face skybox (+ GPU textures),
    /// DecalSplats geometry, exact used map textures, radar texture, and reflect cubemaps.
    /// </summary>
    public void StartMapAssets(BspData bsp, string mapName, IReadOnlySet<int>? droppedSubmodels,
        bool includeEmbeddedMonitors = false, float tessTol = 4f, float cellSize = 1024f,
        BspPvs? prebuiltPvs = null, int mergeBelow = -1)
    {
        if (bsp is null || _stopping)
            return;

        bool stashMega = WorldMegaBatch.Enabled();
        if (stashMega)
            _assets.BeginWorldTextureImageCache();

        // 0) Inline-model ModelSurface arrays for GameWorld.Boot (BspSurfaceBuilder).
        // Pushed to PrioBoot with maxDop=1 so it runs on one dedicated prewarm worker without flooding
        // the .NET ThreadPool while collision.build runs its own parallel pass.
        _bspSurfacesLatch.Add();
        Enqueue(() =>
        {
            try
            {
                if (!_stopping)
                    PreloadedBspSurfaces = BspSurfaceBuilder.BuildAll(bsp, maxDop: 1);
            }
            finally { _bspSurfacesLatch.Done(); }
        }, PrioBoot);

        // 1) 6-face skybox decode + ApplyMux + off-thread GPU ImageTexture upload (PrioBoot so AddLight
        // never blocks behind 200 map textures on warm loads).
        _skyboxLatch.Add();
        Enqueue(() =>
        {
            try
            {
                if (!_stopping)
                    PreloadedSkybox = SkyboxLoader.PreloadFaces(bsp, _assets, maxDop: 3);
            }
            finally { _skyboxLatch.Done(); }
        }, PrioBoot);

        // 1b) GPU 3D lightgrid texture (ImageTexture3D slices built off-thread so AddLight binds it in <0.2 ms).
        if (bsp.LightGrid is { } lightGrid)
        {
            _lightGridLatch.Add();
            Enqueue(() =>
            {
                try
                {
                    if (!_stopping)
                        PreloadedLightGrid = LightGridTexture.Build(lightGrid);
                }
                finally { _lightGridLatch.Done(); }
            }, PrioBoot);
        }

        // Prereq latch combining _worldGeometryLatch + _mapTexSubLatch so world/portal materials pre-build
        // off-thread as soon as BOTH geometry (atlas + cell keys) and map textures are ready.
        PhaseLatch? worldMatPrereq = null;
        if (!_slowEncoder)
        {
            worldMatPrereq = new PhaseLatch();
            worldMatPrereq.Add(); // ticked by _worldGeometryLatch
            worldMatPrereq.Add(); // ticked by _mapTexSubLatch
            _mapTexturesLatch.Add();
            worldMatPrereq.OnCompleted(() => TriggerWorldSurfaceMaterials(bsp, mapName));
        }

        // 2) Exact used map world textures + radar + reflect cubemaps FIRST on PrioMap so map textures
        // begin decoding/uploading immediately ahead of WorldGeometry and DecalSplats.
        if (!_slowEncoder)
        {
            _mapTexSubLatch.OnCompleted(() => worldMatPrereq!.Done());
            _mapTexSubLatch.Add();
            Enqueue(() =>
            {
                try
                {
                    if (_stopping) return;
                    if (!string.IsNullOrEmpty(mapName))
                        QueueTexture($"gfx/{mapName}_radar", _mapTexSubLatch, PrioMap);

                    bool[]? dropFace = null;
                    if (droppedSubmodels is { Count: > 0 } && bsp.Models.Length > 1)
                    {
                        dropFace = new bool[bsp.Faces.Length];
                        foreach (int mi in droppedSubmodels)
                        {
                            if (mi <= 0 || mi >= bsp.Models.Length) continue;
                            BspModel m = bsp.Models[mi];
                            int end = Math.Min(m.FirstFace + m.FaceCount, bsp.Faces.Length);
                            for (int fi = Math.Max(0, m.FirstFace); fi < end; fi++)
                                dropFace[fi] = true;
                        }
                    }

                    var seenTexLightmapped = new HashSet<(int Tex, bool Lit)>();
                    var mapTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var reflectCubes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    bool hasWarpzone = false;
                    for (int fi = 0; fi < bsp.Faces.Length; fi++)
                    {
                        BspFace face = bsp.Faces[fi];
                        if (face.Type is not (BspFaceType.Flat or BspFaceType.Mesh or BspFaceType.Patch))
                            continue;
                        if (dropFace is not null && dropFace[fi])
                            continue;
                        int ti = face.TextureIndex;
                        if (ti < 0 || ti >= bsp.Textures.Length)
                            continue;
                        BspTexture tex = bsp.Textures[ti];
                        if ((tex.SurfaceFlags & (Q3SurfaceFlags.NoDraw | Q3SurfaceFlags.Sky)) != 0)
                            continue;
                        string shaderName = tex.ShaderName ?? string.Empty;
                        ShaderDef? def = _assets.GetShader(shaderName);
                        if (def is not null && (def.IsNoDraw || def.IsSky))
                            continue;
                        if (!hasWarpzone && (def?.Dp.Camera == true
                            || shaderName.Contains("effects_warpzone", StringComparison.OrdinalIgnoreCase)))
                            hasWarpzone = true;
                        bool lit = face.LightmapIndex >= 0 && (def is null || def.Stages.Count == 0 || HasLightmapStage(def));
                        if (!seenTexLightmapped.Add((ti, lit)))
                            continue;
                        _assets.CollectWorldSurfaceTextures(shaderName, lit, mapTextures);
                        _assets.CollectWorldSurfaceReflectCube(shaderName, reflectCubes);
                        if (!lit && _queuedWorldMaterials.TryAdd(shaderName, 0))
                            _mapWorldMaterials.Add(shaderName);
                    }
                    if (hasWarpzone)
                        mapTextures.Add("textures/effects_warpzone/wavy_norm");

                    _assets.TagWorldTextures(mapTextures);
                    foreach (string texName in mapTextures)
                        QueueTexture(texName, _mapTexSubLatch, PrioMap, stashForMegaBatch: stashMega);
                    foreach (string cubeName in reflectCubes)
                        QueueReflectCube(cubeName, _mapTexSubLatch, PrioMap);

                    // Prewarm static map entity models (misc_gamemodel props, misc_breakablemodel + debris gibs,
                    // etc.) and map entity ambient sounds (target_speaker / misc_sound / door / jumppad noise)
                    // in parallel so first sight / first trigger never stalls decoding synchronously on main.
                    if (bsp.Entities is { Count: > 0 })
                    {
                        VortexArena.Game.Audio.DpSampleBank? mapDpBank = VortexArena.Game.Audio.DpNative.Active
                            ? VortexArena.Game.Audio.DpNative.Bank((Func<string, AudioStream?>)_loader.LoadSound)
                            : null;
                        for (int ei = 0; ei < bsp.Entities.Count; ei++)
                        {
                            if (_stopping) break;
                            var ent = bsp.Entities[ei];
                            if (ent.TryGetValue("model", out string? mp)
                                && !string.IsNullOrEmpty(mp)
                                && mp[0] != '*'
                                && mp.IndexOf("player", StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                QueueModelAndTextures(mp, _renderAssetsLatch, _itemMaterials, PrioItems);
                            }
                            if (ent.TryGetValue("debris", out string? debrisList) && !string.IsNullOrWhiteSpace(debrisList))
                            {
                                foreach (string tok in debrisList.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                                {
                                    if (_stopping) break;
                                    if (tok[0] != '*' && tok.IndexOf("player", StringComparison.OrdinalIgnoreCase) < 0)
                                        QueueModelAndTextures(tok, _renderAssetsLatch, _itemMaterials, PrioItems);
                                }
                            }
                            if (mapDpBank is not null)
                            {
                                foreach (string skey in s_mapEntitySoundKeys)
                                {
                                    if (!ent.TryGetValue(skey, out string? rawSnd) || string.IsNullOrWhiteSpace(rawSnd))
                                        continue;
                                    string snd = rawSnd.Trim();
                                    if (snd.Length == 0 || snd[0] == '*'
                                        || snd.IndexOf("cdtracks", StringComparison.OrdinalIgnoreCase) >= 0)
                                        continue;
                                    if (!_queuedSounds.TryAdd(snd, 0) || mapDpBank.IsCached(snd))
                                        continue;
                                    string capturedSnd = snd;
                                    _mapTexSubLatch.Add();
                                    Enqueue(() =>
                                    {
                                        try
                                        {
                                            if (!_stopping)
                                                mapDpBank.Get(capturedSnd, forPlay: false);
                                        }
                                        finally { _mapTexSubLatch.Done(); }
                                    }, PrioMap);
                                }
                            }
                        }
                    }
                }
                finally { _mapTexSubLatch.Done(); }
            }, PrioMap);
        }

        // 3) External lightmaps + deluxemaps + off-thread atlas pack, gutter blit, and GPU upload.
        // Enqueued before PrepareWorldGeometry so both overlap concurrently on separate workers.
        _lightmapsLatch.Add();
        Enqueue(() =>
        {
            try
            {
                if (!_stopping)
                    PreloadedLightmaps = MapLoader.PreloadExternalLightmaps(bsp, _assets, mapName, maxDop: 2);
            }
            finally { _lightmapsLatch.Done(); }
        }, PrioMap);

        // 4) World geometry: faces, bezier patches, occluder soup, PVS face-clusters, lightmap atlas bind,
        // and spatial cell regroup — overlaps directly with collision.build, world.boot, and lightmap decode.
        _worldGeometryLatch.Add();
        Enqueue(() =>
        {
            try
            {
                if (!_stopping)
                    PreloadedWorldGeometry = MapLoader.PrepareWorldGeometry(
                        bsp, _assets, mapName, droppedSubmodels, includeEmbeddedMonitors,
                        tessTol, cellSize,
                        getPreloadedLightmaps: () =>
                        {
                            _lightmapsLatch.Wait();
                            return _stopping ? null : PreloadedLightmaps;
                        },
                        prebuiltPvs: prebuiltPvs,
                        maxDop: 1,
                        mergeBelow: mergeBelow);
            }
            finally
            {
                _worldGeometryLatch.Done();
                worldMatPrereq?.Done();
            }
        }, PrioMap);

        // 5) DecalSplats triangle soup + spatial grid (consumed after map.build).
        _decalsLatch.Add();
        Enqueue(() =>
        {
            try
            {
                if (!_stopping)
                    PreloadedDecalGeometry = DecalSplats.BuildPreparedGeometry(bsp, tessTol);
            }
            finally { _decalsLatch.Done(); }
        }, PrioMap);
    }

    private void TriggerWorldSurfaceMaterials(BspData bsp, string mapName)
    {
        if (!_stopping && PreloadedWorldGeometry is { } geom)
        {
            // Enqueue off-thread WorldMegaBatch Texture2DArray upload + cell folding + remaining world
            // material builds on PrioBoot so they overlap with world.boot / render.clientworld while
            // _mapTexturesLatch stays held until complete.
            Enqueue(() =>
            {
                try
                {
                    if (!_stopping)
                    {
                        MapLoader.PrebuildMegaBatchOffThread(bsp, _assets, geom);
                    }
                }
                catch (Exception ex)
                {
                    GD.Print($"[LoadPrewarmer] megabatch off-thread warm failed: {ex.Message}");
                }
                finally { _mapTexturesLatch.Done(); }
            }, PrioBoot);
        }
        else
        {
            TriggerMaterialWarm(_mapWorldMaterials, _mapTexturesLatch, PrioMap, isWorld: true);
        }
    }

    private static bool HasLightmapStage(ShaderDef def)
    {
        foreach (ShaderStage st in def.Stages)
            if (st.IsLightmap) return true;
        return false;
    }

    // Main-thread synchronization points (drain relevant work before consuming it).
    public void WaitServerConfig() => _serverConfigLatch.Wait();
    public void WaitCatalogs() => _catalogsLatch.Wait();
    public void WaitBspSurfaces() => _bspSurfacesLatch.Wait();
    public void WaitEffects() => _effectsLatch.Wait();
    public void WaitLightmaps() => _lightmapsLatch.Wait();
    public void WaitWorldGeometry() => _worldGeometryLatch.Wait();
    public void WaitMapTextures() => _mapTexturesLatch.Wait();
    public void WaitDecalGeometry() => _decalsLatch.Wait();
    public void WaitSkybox() => _skyboxLatch.Wait();
    public void WaitLightGrid() => _lightGridLatch.Wait();
    public void WaitRenderAssets() => _renderAssetsLatch.Wait();
    public bool WaitRenderAssets(int timeoutMs) => _renderAssetsLatch.Wait(timeoutMs);
    public bool IsWeaponsReady => _weaponAssetsLatch.IsComplete;
    public bool IsSoundsAndPlayersReady => _soundsAndPlayersLatch.IsComplete;
    public void WaitWeapons() => _weaponAssetsLatch.Wait();
    public bool WaitWeapons(int timeoutMs) => _weaponAssetsLatch.Wait(timeoutMs);
    public void WaitSoundsAndPlayers() => _soundsAndPlayersLatch.Wait();
    public bool WaitSoundsAndPlayers(int timeoutMs) => _soundsAndPlayersLatch.Wait(timeoutMs);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _stopping = true;
        try { _cts.Cancel(); } catch { }
        Thread[] snapshot;
        lock (_workersGate)
            snapshot = _workers.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            try { snapshot[i].Join(1000); } catch { }
        }
        _fullBurstBoost?.Dispose();
        _concurrencyBoost.Dispose();
        _serverConfigLatch.Cancel();
        _catalogsLatch.Cancel();
        _collisionPreloadLatch.Cancel();
        _bspSurfacesLatch.Cancel();
        _effectsLatch.Cancel();
        _mapTexSubLatch.Cancel();
        _mapTexturesLatch.Cancel();
        _lightmapsLatch.Cancel();
        _worldGeometryLatch.Cancel();
        _skyboxLatch.Cancel();
        _lightGridLatch.Cancel();
        _decalsLatch.Cancel();
        _renderTexSubLatch.Cancel();
        _renderAssetsLatch.Cancel();
        _weaponTexSubLatch.Cancel();
        _weaponAssetsLatch.Cancel();
        _soundsAndPlayersTexSubLatch.Cancel();
        _soundsAndPlayersLatch.Cancel();
        if (s_inline == this) s_inline = null;
        _signal.Dispose();
        _cts.Dispose();
    }

    /// <summary>Race-free dynamic countdown latch supporting nested Add() before parent Done() and an optional
    /// one-shot continuation invoked when the pending count reaches 0.</summary>
    private sealed class PhaseLatch
    {
        private readonly object _gate = new();
        private int _pending;
        private bool _cancelled;
        private Action? _onCompleted;

        public bool IsComplete
        {
            get { lock (_gate) return _pending == 0 || _cancelled; }
        }

        public void OnCompleted(Action callback)
        {
            lock (_gate) _onCompleted = callback;
        }

        public void Add()
        {
            lock (_gate) _pending++;
        }

        public void Done()
        {
            Action? cb = null;
            lock (_gate)
            {
                if (--_pending <= 0)
                {
                    _pending = 0;
                    if (!_cancelled)
                    {
                        cb = _onCompleted;
                        _onCompleted = null;
                    }
                    Monitor.PulseAll(_gate);
                }
            }
            cb?.Invoke();
        }

        public void Cancel()
        {
            lock (_gate)
            {
                _cancelled = true;
                _onCompleted = null;
                Monitor.PulseAll(_gate);
            }
        }

        private void RunInline()
        {
            while (!IsComplete && s_inline is { } owner && owner.RunOneJob()) { }
            if (!IsComplete)
            {
                GD.PrintErr("[LoadPrewarmer] nothing left to run for a load step that is not done; going on without it.");
                Cancel();
            }
        }

        public void Wait()
        {
            if (VortexArena.Common.HostThreads.Single) { RunInline(); return; }
            lock (_gate)
            {
                while (_pending > 0 && !_cancelled)
                    Monitor.Wait(_gate);
            }
        }

        public bool Wait(int timeoutMs)
        {
            if (VortexArena.Common.HostThreads.Single) { RunInline(); return true; }
            long deadline = Stopwatch.GetTimestamp() + (long)timeoutMs * Stopwatch.Frequency / 1000L; // capture-audit: a load-time wait timeout, before any capture frame
            lock (_gate)
            {
                while (_pending > 0 && !_cancelled)
                {
                    long remMs = (deadline - Stopwatch.GetTimestamp()) * 1000L / Stopwatch.Frequency; // capture-audit: a load-time wait timeout, before any capture frame
                    if (remMs <= 0)
                        return false;
                    Monitor.Wait(_gate, (int)remMs);
                }
                return true;
            }
        }
    }
}
