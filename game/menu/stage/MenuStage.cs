using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Framework;
using VortexArena.Common.Menu;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Game.Client;
using VortexArena.Game.Loaders;
using VortexArena.Game.Loaders.Models;

namespace VortexArena.Game.Menu.Stage;

/// <summary>
/// The frozen battle behind the main menu: one player standing in a real map corner while an explosion, rockets
/// and debris hang in the air around them, moving so slowly that they read as stopped. Each menu tab has its own
/// framed camera position (<see cref="ShowShot"/>), the camera glides between them, and the mouse nudges it.
///
/// <para>The Vortex menu puts it behind its pages (<see cref="Background"/>). <c>--menu-stage [shot]</c> opens it on
/// its own: keys 1-9 switch shots, and <c>--menu-stage-capture &lt;dir&gt;</c> saves every shot as a PNG and quits. It is built from
/// <see cref="StageDef"/>, loads its map through the ordinary loader and swaps the materials for
/// <see cref="StageShaders.Surface"/>, because the match renderer's baked look cannot be relit.</para>
/// </summary>
public sealed partial class MenuStage : Node3D
{
    private const float Metres = 1f / 38f;          // a 69-unit player stands about 1.8 m tall
    private const string DefPath = "menu/stage.json";
    private const float GlideSeconds = 1.25f;

    public VirtualFileSystem? SharedVfs { get; set; }
    /// <summary>Shot to open on, "tour" to glide through all of them (needs a capture
    /// folder), "measure" to time every shot at every quality, or "scout" to photograph every spawn point of the
    /// map instead.</summary>
    public string StartShot { get; set; } = "home";
    public string? CaptureDir { get; set; }
    /// <summary>True behind the menu: the scene is made while the menu already answers, over a dark ground, and is there
    /// all at once. The saved pictures are for players who chose them, and for when the scene cannot be drawn.</summary>
    public bool Background { get; set; }
    /// <summary>A stage file on disk to use in place of the gamedir's (tuning without a rebuild).</summary>
    public string? DefFile { get; set; }

    private readonly List<(PlayerModel Model, Entity Body, StageDef.Figure Def, bool Still)> _figures = new();
    private readonly List<(Light3D Light, float Energy, float Flicker, float Phase)> _flickers = new();
    private readonly List<ShaderMaterial> _debrisMats = new();
    private static readonly StringName ParamClock = "clock";
    private readonly List<string> _shotNames = new();
    private StageDef _def = new();
    private AssetLoader _assets = null!;
    private Texture3D _noise = null!;
    private ShaderMaterial? _sky;
    private Camera3D? _camera;
    private Viewport? _viewport;
    private float _lastCamFov = float.NaN;
    private float _lastLensFocus = float.NaN;
    private readonly CameraAttributesPractical _lens = new() { DofBlurFarEnabled = true, DofBlurAmount = 0.04f };
    private Node3D? _map;
    private Vector3 _fromPos, _fromLook, _toPos, _toLook, _pos, _look;
    private float _fromFov = 40, _toFov = 40, _fov = 40, _fromFocus = 4, _toFocus = 4, _focus = 4, _roll, _fromRoll, _toRoll;
    private int _wanted = -1;                       // last value read from the cvar; the scene may have had to settle for less
    private float _glide = 1f, _sway = 1f, _clock;
    private Vector2 _mouse;
    private bool _warmPaused;
    private bool _live3DHeld;

    private static int s_buildingOrPending;
    private static int s_live3D;
    /// <summary>True while a live <see cref="MenuStage"/> is waiting to build or actively building so background
    /// menu prefetching (<see cref="MenuAssetWarmer"/>) yields CPU/GC/GPU upload bandwidth until the stage is up.</summary>
    public static bool IsBuildingOrPending => System.Threading.Volatile.Read(ref s_buildingOrPending) > 0;
    /// <summary>True while a live 3D <see cref="MenuStage"/> (quality above Still) is actively rendering.</summary>
    public static bool IsLive3D => System.Threading.Volatile.Read(ref s_live3D) > 0;

    private void SetLive3D(bool hold)
    {
        if (_live3DHeld == hold) return;
        _live3DHeld = hold;
        if (hold) System.Threading.Interlocked.Increment(ref s_live3D);
        else System.Threading.Interlocked.Decrement(ref s_live3D);
    }

    private void SetWarmPause(bool hold)
    {
        if (_warmPaused == hold) return;
        _warmPaused = hold;
        if (hold) System.Threading.Interlocked.Increment(ref s_buildingOrPending);
        else
        {
            System.Threading.Interlocked.Decrement(ref s_buildingOrPending);
            MenuAssetWarmer.NotifyResume();
        }
    }

    public IReadOnlyList<string> ShotNames => _shotNames;

    public override void _Ready()
    {
        s_alive++;
        _counted = true;
        if (Background) ClientSettings.SetMenuScene(MenuState.Cvars, true);
        if (!Background) GetTree().Root.FindChild("FrameProfiler", recursive: true, owned: false)?.QueueFree();
        if (SharedVfs is null)
        {
            GD.PrintErr("[MenuStage] no game data mounted.");
            if (!Background)
                CaptureGate.MarkReady();
            return;
        }
        // Own a private AssetLoader so StageResources.FreeResources() can release menu VRAM on leaving the
        // menu without touching MenuState.SharedAssets.
        _assets = new AssetLoader(SharedVfs);
        Own(_lens);
        string json = DefFile is not null ? System.IO.File.ReadAllText(DefFile)
            : System.Text.Encoding.UTF8.GetString(SharedVfs.ReadBytes(DefPath));
        _def = StageDef.Parse(json);
        _shotNames.AddRange(_def.Shots.Keys);
        ShowShot(_def.Shots.ContainsKey(StartShot) ? StartShot : _shotNames[0], instant: true);
        if (Background && StartShot != "measure" && !StageCachePolicy.StartsWithPicture(WantedQuality))
        {
            _wanted = WantedQuality;
            _quality = Still;
            ShowCover(true);
            BuildLater();
        }
        else
            SetQuality(StartShot == "measure" || Background ? Still : WantedQuality);
        if (!Background)
            CaptureGate.MarkReady();
        if (CaptureDir is not null || StartShot == "measure")
            Capture();
    }

    private void BuildScene()
    {
        ulong t = Time.GetTicksMsec();
        Prepared set = Prepare(CaptureStageWorldCacheEpoch(), System.Threading.CancellationToken.None);
        _work = System.Threading.Tasks.Task.FromResult(set);
        foreach (Action step in BuildSteps(set)) step();
        _building = true;
        BuildHeroNow();
        (_building, _built) = (false, true);
        GD.Print($"[MenuStage] built in {Time.GetTicksMsec() - t} ms");
    }

    private sealed class PackedMegaBucket
    {
        public int BucketId;
        public Vector3[] Positions = Array.Empty<Vector3>();
        public Vector3[] Normals = Array.Empty<Vector3>();
        public Vector2[] Uvs = Array.Empty<Vector2>();
        public Vector2[] Uv2 = Array.Empty<Vector2>();
        public float[] Custom0 = Array.Empty<float>();
        public float[] Custom1 = Array.Empty<float>();
        public int[] Indices = Array.Empty<int>();
    }

    private sealed class PackedFallbackSurface
    {
        public MapLoader.SurfaceKey Key;
        public MapLoader.PackedSurfaceData Data;
    }

    private sealed class PackedStageWorld
    {
        public WorldMegaBatch.StagePlan? MegaPlan;
        public Texture2D? LightmapAtlas;
        public List<PackedMegaBucket> MegaBuckets = new();
        public List<PackedFallbackSurface> FallbackSurfaces = new();
        public Vector3[] ShadowPositions = Array.Empty<Vector3>();
        public int[] ShadowIndices = Array.Empty<int>();
        public List<int> PortalFaces = new();
        public List<int> DecorFaces = new();
        public Dictionary<int, List<int>> CameraFaces = new();
        public bool Deluxe;
        public MapLoader.LightmapAtlas? Atlas;
    }

    /// <summary>What can be made away from the main thread: files read and parsed, geometry, mega-batches, and textures.</summary>
    private sealed record Prepared(
        Godot.Collections.Array<Image>? Noise,
        BspData? Bsp,
        PackedStageWorld? StageWorld,
        float? Floor,
        MapLoader.PreparedLightmapPages? Light = null,
        MapLoader.PreparedWorldGeometry? World = null);

    private static readonly object s_stageWorldCacheGate = new();
    private static long s_stageWorldCacheEpoch;
    private static WeakReference<AssetSystem>? s_cachedWorldAssets;
    private static int s_cachedWorldContentGen = int.MinValue;
    private static string? s_cachedWorldMap;
    private static System.Numerics.Vector3 s_cachedWorldOrigin;
    private static float s_cachedWorldTessTol;
    private static float s_cachedWorldCellSize;
    private static BspData? s_cachedWorldBsp;
    private static PackedStageWorld? s_cachedStageWorld;
    private static float? s_cachedWorldFloor;

    internal static void ClearCachedStageWorld()
    {
        lock (s_stageWorldCacheGate)
        {
            s_stageWorldCacheEpoch++;
            s_cachedWorldAssets = null;
            s_cachedWorldContentGen = int.MinValue;
            s_cachedWorldMap = null;
            s_cachedWorldBsp = null;
            s_cachedStageWorld = null;
            s_cachedWorldFloor = null;
        }
    }

    private static bool AreStageWorldTexturesValid(PackedStageWorld sw)
    {
        if (sw.LightmapAtlas is not null && !GodotObject.IsInstanceValid(sw.LightmapAtlas))
            return false;
        if (sw.MegaPlan is { } plan)
        {
            foreach (WorldMegaBatch.StageBucket bk in plan.Buckets)
            {
                if (!GodotObject.IsInstanceValid(bk.AlbedoArr)) return false;
                if (bk.NormalArr is not null && !GodotObject.IsInstanceValid(bk.NormalArr)) return false;
                if (bk.GlossArr is not null && !GodotObject.IsInstanceValid(bk.GlossArr)) return false;
                if (bk.GlowArr is not null && !GodotObject.IsInstanceValid(bk.GlowArr)) return false;
            }
        }
        return true;
    }

    private static long CaptureStageWorldCacheEpoch()
    {
        lock (s_stageWorldCacheGate)
            return s_stageWorldCacheEpoch;
    }

    /// <summary>Safe on any thread, as long as nothing else uses <see cref="_assets"/> meanwhile.</summary>
    private Prepared Prepare(long buildEpoch, System.Threading.CancellationToken ct)
    {
        var emptyNoise = new Godot.Collections.Array<Image>();
        if (ct.IsCancellationRequested) return new Prepared(emptyNoise, null, null, null);
        Godot.Collections.Array<Image> noise = NoiseSlices();
        if (ct.IsCancellationRequested) return new Prepared(noise, null, null, null);
        // Figures, weapons and rockets come out of the loader's caches afterwards. The player in the middle has loaders of
        // their own (StageHero.cs); only their weapon is made here.
        if (_def.Hero.Weapon.Length > 0) Warm(_assets.PrepareModel($"models/weapons/{_def.Hero.Weapon}.md3"), ct);
        foreach (StageDef.Figure f in _def.Figures)
        {
            if (ct.IsCancellationRequested) return new Prepared(noise, null, null, null);
            if (_assets.ParseSkeletalModel($"models/player/{f.Model}.iqm", f.Skin) is { } parse) Warm(AssetLoader.EffectiveMaterials(parse), ct);
            if (ct.IsCancellationRequested) return new Prepared(noise, null, null, null);
            if (f.Weapon.Length > 0) Warm(_assets.PrepareModel($"models/weapons/{f.Weapon}.md3"), ct);
        }
        if (ct.IsCancellationRequested) return new Prepared(noise, null, null, null);
        if (_def.Rockets.Count > 0) Warm(_assets.PrepareModel("models/rocket.md3"), ct);
        if (ct.IsCancellationRequested) return new Prepared(noise, null, null, null);

        if (_def.Map.Length == 0) return new Prepared(noise, null, null, null);
        AssetSystem assets = _assets.Assets;
        int contentGen = assets.ContentGeneration;
        System.Numerics.Vector3 origin = StageDef_Origin();
        float tessTol = MapLoader.ReadSubdivisionTolerance();

        lock (s_stageWorldCacheGate)
        {
            if (s_stageWorldCacheEpoch == buildEpoch
                && s_cachedStageWorld is { } cachedSw
                && s_cachedWorldBsp is { } cachedBsp
                && s_cachedWorldContentGen == contentGen
                && string.Equals(s_cachedWorldMap, _def.Map, StringComparison.OrdinalIgnoreCase)
                && s_cachedWorldOrigin == origin
                && MathF.Abs(s_cachedWorldTessTol - tessTol) < 1e-4f
                && MathF.Abs(s_cachedWorldCellSize - MapLoader.ResolveStageCellSize(cachedBsp)) < 1e-4f
                && s_cachedWorldAssets is { } weakA && weakA.TryGetTarget(out AssetSystem? cachedA)
                && ReferenceEquals(cachedA, assets)
                && AreStageWorldTexturesValid(cachedSw))
            {
                return new Prepared(noise, cachedBsp, cachedSw, s_cachedWorldFloor);
            }
        }

        string path = $"maps/{_def.Map}.bsp";
        BspData? bsp = _assets.ReadBsp(path);
        if (bsp is null) return new Prepared(noise, null, null, null);
        float cellSize = MapLoader.ResolveStageCellSize(bsp);
        MapLoader.PreparedLightmapPages? light = MapLoader.PreloadExternalLightmaps(bsp, assets, path, maxDop: 2);
        if (ct.IsCancellationRequested) return new Prepared(noise, bsp, null, null, light, null);
        MapLoader.PreparedWorldGeometry world = MapLoader.PrepareWorldGeometry(
            bsp, assets, path, null, false,
            tessTol, cellSize, () => light,
            maxDop: 2, mergeBelow: -1, skipOccluder: true, skipPvs: true);
        if (ct.IsCancellationRequested) return new Prepared(noise, bsp, null, null, light, world);

        PackedStageWorld stageWorld = PackStageWorldOffThread(bsp, assets, world, ct);
        if (ct.IsCancellationRequested) return new Prepared(noise, bsp, stageWorld, null, light, world);
        float? floor = FindFloor(bsp, origin);
        lock (s_stageWorldCacheGate)
        {
            // Only publish if ClearCachedStageWorld() and ReloadShaders() have not raced since Prepare() started.
            if (s_stageWorldCacheEpoch == buildEpoch && assets.ContentGeneration == contentGen)
            {
                s_cachedWorldAssets = new WeakReference<AssetSystem>(assets);
                s_cachedWorldContentGen = contentGen;
                s_cachedWorldMap = _def.Map;
                s_cachedWorldOrigin = origin;
                s_cachedWorldTessTol = tessTol;
                s_cachedWorldCellSize = cellSize;
                s_cachedWorldBsp = bsp;
                s_cachedStageWorld = stageWorld;
                s_cachedWorldFloor = floor;
            }
        }
        return new Prepared(noise, bsp, stageWorld, floor, light, world);
    }

    private static PackedStageWorld PackStageWorldOffThread(
        BspData bsp, AssetSystem assets, MapLoader.PreparedWorldGeometry world, System.Threading.CancellationToken ct)
    {
        int atlasKey = MapLoader.AtlasLitKeyValue;
        int vertexLitKey = MapLoader.VertexLitKeyValue;
        WorldMegaBatch.StagePlan? plan = null;
        using (assets.AcquireWorldTextureImageCache())
        {
            if (!ct.IsCancellationRequested && assets.SupportsParallelTextureUploads)
                MapLoader.WarmWorldSurfaceTexturesOffThread(bsp, assets, world, skipReflectCubes: true, ct: ct);

            if (!ct.IsCancellationRequested && world.Atlas is not null)
            {
                var atlasTexIndices = new HashSet<int>();
                foreach (var cellKv in world.Cells)
                    foreach (var kv in cellKv.Value)
                        if (kv.Key.LightmapIndex == atlasKey && kv.Value.Indices.Count > 0)
                            atlasTexIndices.Add(kv.Key.TextureIndex);
                if (atlasTexIndices.Count >= 2)
                    plan = WorldMegaBatch.TryBuildStagePlan(bsp, assets, atlasTexIndices);
            }
        }

        var result = new PackedStageWorld
        {
            MegaPlan = plan,
            LightmapAtlas = world.Atlas?.Lightmap,
            PortalFaces = world.PortalFaces,
            DecorFaces = world.DecorFaces,
            CameraFaces = world.CameraFaces,
            Deluxe = world.Deluxe,
            Atlas = world.Atlas,
        };

        int bucketCount = plan?.Buckets.Count ?? 0;
        var megaPos = new List<Vector3>[bucketCount];
        var megaNrm = new List<Vector3>[bucketCount];
        var megaUv = new List<Vector2>[bucketCount];
        var megaUv2 = new List<Vector2>[bucketCount];
        var megaC0 = new List<float>[bucketCount];
        var megaC1 = new List<float>[bucketCount];
        var megaIdx = new List<int>[bucketCount];
        for (int b = 0; b < bucketCount; b++)
        {
            megaPos[b] = new List<Vector3>();
            megaNrm[b] = new List<Vector3>();
            megaUv[b] = new List<Vector2>();
            megaUv2[b] = new List<Vector2>();
            megaC0[b] = new List<float>();
            megaC1[b] = new List<float>();
            megaIdx[b] = new List<int>();
        }

        var shadowPos = new List<Vector3>();
        var shadowIdx = new List<int>();

        foreach (var cellKv in world.Cells)
        {
            foreach (var kv in cellKv.Value)
            {
                MapLoader.SurfaceBuilder sb = kv.Value;
                if (sb.Indices.Count == 0 || sb.Positions.Count == 0)
                    continue;

                if (plan is not null && kv.Key.LightmapIndex == atlasKey
                    && plan.Slots.TryGetValue(kv.Key.TextureIndex, out WorldMegaBatch.StageSlot slot))
                {
                    // Opaque surfaces merge their shadow geometry into one bare shadow mesh. A cutout surface casts
                    // its own shadow, with the holes in it.
                    if (slot.AlphaCutoff <= 0f)
                    {
                        int shBase = shadowPos.Count;
                        shadowPos.AddRange(sb.Positions);
                        for (int i = 0; i < sb.Indices.Count; i++)
                            shadowIdx.Add(shBase + sb.Indices[i]);
                    }

                    int b = slot.BucketId;
                    int vBase = megaPos[b].Count;
                    int vCount = sb.Positions.Count;
                    megaPos[b].AddRange(sb.Positions);
                    megaNrm[b].AddRange(sb.Normals);
                    Vector2 uvScale = slot.UvScale;
                    if (uvScale == Vector2.One)
                        megaUv[b].AddRange(sb.Uvs);
                    else
                        for (int i = 0; i < vCount; i++)
                            megaUv[b].Add(sb.Uvs[i] * uvScale);
                    megaUv2[b].AddRange(sb.Uv2);
                    List<float> c0 = megaC0[b], c1 = megaC1[b];
                    float la = slot.AlbedoLayer, ln = slot.NormalLayer, lg = slot.GlossLayer, lgw = slot.GlowLayer;
                    float tx = slot.TileScale.X, ty = slot.TileScale.Y;
                    for (int i = 0; i < vCount; i++)
                    {
                        c0.Add(la); c0.Add(ln); c0.Add(lg); c0.Add(lgw);
                        c1.Add(tx); c1.Add(ty); c1.Add(slot.AlphaCutoff); c1.Add(0f);
                    }
                    List<int> idxDst = megaIdx[b];
                    for (int i = 0; i < sb.Indices.Count; i++)
                        idxDst.Add(vBase + sb.Indices[i]);
                }
                else
                {
                    // Preserve full per-surface vertex streams (tangents, vertex colors, uv2) and keep fallback
                    // surfaces separate so blended/alpha-tested surfaces preserve exact sorting and shadow semantics.
                    bool lightmapped = kv.Key.LightmapIndex >= 0 || kv.Key.LightmapIndex == atlasKey;
                    bool vertexLit = kv.Key.LightmapIndex == vertexLitKey;
                    bool withColor = (vertexLit || (assets.DarkPlacesRules && !lightmapped))
                        && sb.Colors.Count == sb.Positions.Count;
                    MapLoader.PackedSurfaceData data = MapLoader.PrepareStageFallbackSurface(
                        sb, lightmapped && sb.Uv2.Count == sb.Positions.Count,
                        withTangents: lightmapped || kv.Key.WaterFace >= 0,
                        withColor: withColor);
                    result.FallbackSurfaces.Add(new PackedFallbackSurface
                    {
                        Key = kv.Key,
                        Data = data,
                    });
                }
            }
        }

        for (int b = 0; b < bucketCount; b++)
        {
            if (megaIdx[b].Count == 0) continue;
            result.MegaBuckets.Add(new PackedMegaBucket
            {
                BucketId = b,
                Positions = megaPos[b].ToArray(),
                Normals = megaNrm[b].ToArray(),
                Uvs = megaUv[b].ToArray(),
                Uv2 = megaUv2[b].ToArray(),
                Custom0 = megaC0[b].ToArray(),
                Custom1 = megaC1[b].ToArray(),
                Indices = megaIdx[b].ToArray(),
            });
        }
        result.ShadowPositions = shadowPos.ToArray();
        result.ShadowIndices = shadowIdx.ToArray();
        return result;
    }

    private void Warm(IReadOnlyList<string> materials, System.Threading.CancellationToken ct)
    {
        AssetSystem assets = _assets.Assets;
        if (!assets.SupportsParallelTextureUploads) return;
        foreach (string m in materials)
        {
            if (ct.IsCancellationRequested) return;
            foreach (string t in assets.EnumerateMaterialTextureNames(m))
            {
                if (ct.IsCancellationRequested) return;
                assets.WarmTextureOffThread(t);
            }
        }
    }

    private void AddCamera()
    {
        AddChild(_camera = new Camera3D { Name = "StageCamera", Near = 0.05f, Far = 400f, Current = true, Attributes = _lens });
        _lastCamFov = float.NaN;
        _lastLensFocus = float.NaN;
        BuildEnvironment();
    }

    private IEnumerable<Action> BuildSteps(Prepared set)
    {
        if (_camera is null) yield return AddCamera;
        // Lamps BEFORE map/figures so world and character shaders compile ONCE with the final shadow-casting
        // SpotLight3D/OmniLight3D light configuration already active instead of compiling twice (unlit then shadowed).
        yield return () =>
        {
            _noise = Own(BuildNoise(set.Noise!));
            _sky?.SetShaderParameter("noise_tex", _noise);
            int q = Math.Max(Low, WantedQuality);
            foreach (StageDef.Lamp l in _def.Lamps) AddLamp(l);
            for (int i = 0; i < _shadowLamps.Count; i++)
                _shadowLamps[i].ShadowEnabled = q >= Medium || i == 0;
        };
        foreach (Action mapStep in BuildMapSteps(set))
            yield return mapStep;
        foreach (StageDef.Figure f in _def.Figures) yield return () => AddFigure(f);
        yield return () => { foreach (StageDef.Blast b in _def.Blasts) AddBlast(b); };
        yield return () => { foreach (StageDef.Rocket r in _def.Rockets) AddRocket(r); };
        yield return () =>
        {
            foreach (StageDef.Beam b in _def.Beams) AddBeam(b);
            foreach (StageDef.Burst b in _def.Sparks) AddSparks(b);
        };
        yield return () => { foreach (StageDef.Burst b in _def.Debris) AddDebris(b); };
    }

    private bool IsAliveAndInTree() => IsInstanceValid(this) && IsInsideTree() && !_released;

    private async System.Threading.Tasks.Task<bool> WaitFrames(int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (!IsAliveAndInTree()) return false;
            SceneTree? tree = GetTree();
            if (tree is null) return false;
            await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            // A match may have the screen by now. The work goes on when the menu is back.
            // Released while paused (the game quits from a match) it is never resumed: without that check this spins forever.
            while (_paused && !_released && _resumed is { } resumed) await resumed.Task;
            if (!IsAliveAndInTree()) return false;
        }
        return true;
    }

    /// <summary>Build the live scene behind the picture so the menu keeps answering: most of it on another thread, then
    /// what has to be done here a step per frame.</summary>
    private async void BuildLater()
    {
        _building = true;
        SetWarmPause(true);
        try
        {
            // The first frame with these effects costs the renderer most of a second, even with nothing in it. Spend that
            // behind the picture while the game is still starting, where nobody is pressing anything yet. Drawing stays on
            // while the scene is put together, so what is added is made ready for the graphics card as it comes.
            if (_camera is null) AddCamera();
            BeginDrawing();
            FollowSettings();
            AdvanceHeroLoad();

            ulong slowest = 0, total = 0, start = Time.GetTicksMsec();
            long buildEpoch = CaptureStageWorldCacheEpoch();
            Prepared preparedSet;
            if (_assets.Assets.SupportsParallelTextureUploads)
            {
                System.Threading.Tasks.Task<Prepared>? work = StartPrepare(buildEpoch);
                if (work is null) return;
                while (!work.IsCompleted)
                {
                    if (!await WaitFrames(1)) return;
                }
                if (work.IsFaulted)
                {
                    GD.PrintErr($"[MenuStage] the scene could not be loaded, showing the picture: {work.Exception?.InnerException?.Message}");
                    return;
                }
                preparedSet = work.Result;
            }
            else
            {
                // Dummy/headless texture storage is not thread-safe for off-thread RID allocation; build on main thread.
                if (!await WaitFrames(1)) return;
                try
                {
                    preparedSet = Prepare(buildEpoch, System.Threading.CancellationToken.None);
                    _work = System.Threading.Tasks.Task.FromResult(preparedSet);
                }
                catch (Exception ex)
                {
                    GD.PrintErr($"[MenuStage] the scene could not be loaded, showing the picture: {ex.Message}");
                    return;
                }
            }

            if (preparedSet.Bsp is null && _def.Map.Length > 0)
            {
                GD.Print($"[MenuStage] map '{_def.Map}' is not installed, showing the picture");
                return;
            }
            ulong prepared = Time.GetTicksMsec() - start;
            // As many steps in a frame as leave the menu answering: most are short.
            ulong frame = 0;
            foreach (Action step in BuildSteps(preparedSet))
            {
                if (!IsAliveAndInTree()) return;
                ulong t = Time.GetTicksMsec();
                step();
                t = Time.GetTicksMsec() - t;
                (slowest, total, frame) = (Math.Max(slowest, t), total + t, frame + t);
                if (frame < BuildBudgetMs) continue;
                frame = 0;
                if (!await WaitFrames(1)) return;
            }
            // What the scene was made from is on the graphics card now. Keep only what has to be freed one day.
            KeepForRelease(preparedSet);
            while (_hero is null && _heroPending)
            {
                if (!await WaitFrames(1)) return;
                AdvanceHeroLoad();
            }
            if (!await WaitFrames(1)) return;
            (_building, _built) = (false, true);
            GD.Print($"[MenuStage] prepared in {prepared} ms on another thread, built in {total} ms over several frames, the longest {slowest} ms");
            _wanted = WantedQuality;
            if (_wanted == Still) return;           // chosen meanwhile
            SetQuality(_wanted);
            ShowCover(false);
            await WarmShots();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[MenuStage] build step failed, showing the picture: {ex.Message}");
            _built = false;
        }
        finally
        {
            _building = false;
            SetWarmPause(false);
            if (_quality == Still && IsAliveAndInTree() && !_paused) FallBackToPicture();
        }
    }

    /// <summary>How long the main thread may work on the scene in one frame, in milliseconds, before the menu gets its turn.</summary>
    private const ulong BuildBudgetMs = 10;

    /// <summary>Make the graphics card ready for the views of the other tabs, or the first visit to each would stutter.
    /// They are drawn very small into a picture nobody sees, one per frame.</summary>
    private async System.Threading.Tasks.Task WarmShots()
    {
        if (!IsAliveAndInTree() || !_assets.Assets.SupportsParallelTextureUploads) return;
        Viewport main = GetViewport();
        SubViewport view = _shotWarmer = new SubViewport
        {
            Name = "ShotWarmer", Size = new Vector2I(96, 54), World3D = main.FindWorld3D(), RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
            Msaa3D = main.Msaa3D, UseTaa = main.UseTaa, ScreenSpaceAA = main.ScreenSpaceAA, PositionalShadowAtlasSize = 1024,
        };
        try
        {
            var camera = new Camera3D { Near = 0.05f, Far = 400f, Current = true };
            view.AddChild(camera);
            AddChild(view);
            foreach (StageDef.Shot shot in _def.Shots.Values)
            {
                camera.Fov = MathF.Max(shot.Fov, 90f);
                camera.LookAtFromPosition(StageDef.V(shot.Pos), StageDef.V(shot.Look), Vector3.Up);
                if (!await WaitFrames(1) || !IsInstanceValid(view)) return;
            }
            camera.Fov = 115f;
            camera.LookAtFromPosition(new Vector3(0f, 2f, -14f), new Vector3(0f, 1.5f, 4f), Vector3.Up);
            await WaitFrames(2);
        }
        finally
        {
            if (IsInstanceValid(view)) view.QueueFree();
            _shotWarmer = null;
        }
    }

    private SubViewport? _shotWarmer;

    private void BuildHeroNow()
    {
        FollowSettings();
        while (_heroPending && _heroWork is { } work)
        {
            Join(work);
            AdvanceHeroLoad();
        }
    }

    // ---------------------------------------------------------------------------------------------- camera

    /// <summary>Glide the camera to a named shot. Unknown names are ignored, so a tab without a shot stays put.</summary>
    public void ShowShot(string name, bool instant = false)
    {
        if (!_def.Shots.TryGetValue(name, out StageDef.Shot? s))
            return;
        (_fromPos, _fromLook, _fromFov, _fromFocus, _fromRoll) = (_pos, _look, _fov, _focus, _roll);
        (_toPos, _toLook, _toFov, _toFocus, _toRoll) = (StageDef.V(s.Pos), StageDef.V(s.Look), s.Fov, s.Focus, s.Roll);
        _sway = s.Sway;
        _lens.DofBlurAmount = s.Blur;
        _glide = instant ? 1f : 0f;
        _shot = name;
        if (_quality == Still) StillShot(name, instant);
    }

    public override void _Process(double delta)
    {
        if (_quality < 0)
            return;
        using var _ = Prof.Sample("menustage");
        FollowResolution();
        if (StartShot != "measure" && WantedQuality is var q && q != _wanted && !_building)
        {
            _wanted = q;
            if (Background && q != Still && !_built) BuildLater(); else { ShowCover(false); SetQuality(q); }
        }
        float dt = (float)delta;
        _clock += dt;

        _glide = Mathf.Min(1f, _glide + dt / GlideSeconds);
        float k = _glide * _glide * _glide * (_glide * (_glide * 6f - 15f) + 10f);
        // Swing around the player instead of cutting through them: blend the direction and the distance apart.
        Vector3 pivot = new(0f, 1.1f, 0f);
        Vector3 a = _fromPos - pivot, b = _toPos - pivot;
        _pos = a.LengthSquared() > 0.01f && b.LengthSquared() > 0.01f && a.Normalized().Dot(b.Normalized()) > -0.98f
            ? pivot + a.Normalized().Slerp(b.Normalized(), k) * Mathf.Lerp(a.Length(), b.Length(), k)
            : _fromPos.Lerp(_toPos, k);
        _look = _fromLook.Lerp(_toLook, k);
        _fov = Mathf.Lerp(_fromFov, _toFov, k);
        _focus = Mathf.Lerp(_fromFocus, _toFocus, k);
        _roll = Mathf.Lerp(_fromRoll, _toRoll, k);

        Viewport? vp = _viewport;
        if (vp is null || !IsInstanceValid(vp))
            _viewport = vp = GetViewport();
        Vector2 size = vp.GetVisibleRect().Size;
        Vector2 want = CaptureDir is null && size.X > 0
            ? (vp.GetMousePosition() / size * 2f - Vector2.One).Clamp(-Vector2.One, Vector2.One)
            : StartShot == "tour" ? new Vector2(Mathf.Sin(_clock * 1.3f), Mathf.Sin(_clock * 0.9f) * 0.6f) : Vector2.Zero;
        _mouse = _mouse.Lerp(want, 1f - Mathf.Exp(-dt * 3.5f));

        if (_quality == Still || _camera is null)
        {
            if (_building && _camera is not null)
            {
                _camera.LookAtFromPosition(_pos, _look, Vector3.Up);
                _camera.Fov = _fov;
                _lastCamFov = _fov;
            }
            MoveStills(k);
            return;
        }
        if (_reveal > 0f)
        {
            _reveal = Mathf.Max(0f, _reveal - dt / 0.7f);
            MoveStills(1f);
            if (_reveal <= 0f) DropStills();
        }

        // Compute the camera basis + mouse/breathing parallax in pure C# and issue ONE Transform write per frame
        // instead of 7 native Node3D Position/LookAt/Basis/RotateObjectLocal interop calls.
        Vector3 dir0 = _look - _pos;
        float dist0 = dir0.Length();
        Basis baseBasis = SafeLookingAt(dir0);
        float breathe = Mathf.Sin(_clock * 0.23f) * 0.012f;
        Vector3 off = baseBasis.X * (_mouse.X * 0.10f * _sway + breathe)
                    + baseBasis.Y * (-_mouse.Y * 0.05f * _sway + Mathf.Sin(_clock * 0.31f) * 0.006f);
        Vector3 finalPos = _pos + off * Mathf.Max(1f, dist0 * 0.35f);
        Basis finalBasis = SafeLookingAt(_look - finalPos);
        if (_roll != 0f)
            finalBasis *= new Basis(Vector3.Back, Mathf.DegToRad(_roll));
        // Slide sideways, so that the player stands where the page has its open window.
        _frameX = Mathf.Lerp(_frameX, _frameWanted, 1f - Mathf.Exp(-dt * 6f));
        if (Mathf.Abs(_frameX) > 0.0005f && size.Y > 0f)
            finalPos -= finalBasis.X * (_frameX * Mathf.Tan(Mathf.DegToRad(_fov) * 0.5f) * size.X / size.Y * dist0);
        _camera.Transform = new Transform3D(finalBasis, finalPos);
        if (_lastCamFov != _fov)
        {
            _camera.Fov = _fov;
            _lastCamFov = _fov;
        }
        if (_lastLensFocus != _focus)
        {
            _lens.DofBlurFarDistance = _focus;
            _lens.DofBlurFarTransition = _focus * 1.6f;
            _lastLensFocus = _focus;
        }

        MoveHero(dt);
        foreach (var (model, body, def, still) in _figures)
            if (!still) PoseFigure(model, body, def, dt * 0.45f);
        foreach (var (light, energy, flicker, phase) in _flickers)
            light.LightEnergy = energy * (1f + flicker * (Mathf.Sin(_clock * 1.7f + phase) * 0.5f + Mathf.Sin(_clock * 4.3f + phase * 2f) * 0.25f));
        for (int i = 0; i < _debrisMats.Count; i++)
            _debrisMats[i].SetShaderParameter(ParamClock, _clock);
    }

    private static Basis SafeLookingAt(Vector3 dir)
    {
        float lenSq = dir.LengthSquared();
        if (lenSq < 1e-8f)
            return Basis.Identity;
        Vector3 norm = dir / MathF.Sqrt(lenSq);
        // Match Godot Camera3D.LookAt(target, Vector3.Up): only substitute a fallback up vector when collinear
        // with Vector3.Up within Godot's CMP_EPSILON tolerance so steep non-vertical views keep identical roll.
        Vector3 up = (norm.X * norm.X + norm.Z * norm.Z) < 1e-10f ? Vector3.Right : Vector3.Up;
        return Basis.LookingAt(norm, up);
    }

    public override void _UnhandledKeyInput(InputEvent e)
    {
        if (!Background && e is InputEventKey { Pressed: true, Echo: false } key && key.Keycode is >= Key.Key1 and <= Key.Key9)
        {
            int i = (int)(key.Keycode - Key.Key1);
            if (i < _shotNames.Count)
                ShowShot(_shotNames[i]);
        }
    }

    private async void Capture()
    {
        if (CaptureDir is not null) System.IO.Directory.CreateDirectory(CaptureDir);
        MenuState.Cvars.Set("cl_showfps", "1");   // a debug build shows the readout until the cvar has been touched
        MenuState.Cvars.Set("showfps", "0");
        foreach (Node n in GetTree().Root.FindChildren("*", "", recursive: true, owned: false))
            if (n is VortexArena.Game.Hud.EngineOverlay) n.QueueFree();
        if (StartShot == "measure")
        {
            await Measure();
        }
        else if (StartShot == "scout")
        {
            await Scout();
        }
        else if (StartShot == "tour")
        {
            await Tour();
        }
        else
        {
            foreach (string name in _shotNames)
            {
                if (StartShot != "all" && StartShot != name) continue;
                ShowShot(name, instant: true);
                await Snap(name, 50);
            }
        }
        VortexArena.Main.Quit(GetTree(), 0);
    }

    private async System.Threading.Tasks.Task Snap(string name, int settle)
    {
        for (int i = 0; i < settle; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        Image img = GetViewport().GetTexture().GetImage();
        img.SavePng(System.IO.Path.Combine(CaptureDir!, name + ".png"));
        GD.Print($"[MenuStage] captured {name}");
    }

    /// <summary>Glide through every shot as the tabs would, with a wandering mouse. Record it with Godot's
    /// <c>--write-movie file.avi --fixed-fps 30</c>.</summary>
    private async System.Threading.Tasks.Task Tour()
    {
        ShowShot(_shotNames[0], instant: true);
        for (int i = 0; i <= _shotNames.Count; i++)
        {
            for (float until = _clock + GlideSeconds + 1.3f; _clock < until;)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (i < _shotNames.Count)
                ShowShot(_shotNames[(i + 1) % _shotNames.Count]);
        }
    }

    /// <summary>Location scouting: stand the player a few metres in front of every spawn point, facing back.</summary>
    private async System.Threading.Tasks.Task Scout()
    {
        BspData? bsp = _assets.ReadBsp($"maps/{_def.Map}.bsp");
        if (bsp is null || _map is null || _camera is null) return;
        _camera.Position = new Vector3(-1.2f, 1.5f, 4.4f);
        int n = 0;
        foreach (var ent in bsp.Entities)
        {
            if (!ent.TryGetValue("classname", out string? cls) || !cls.StartsWith("info_player", StringComparison.Ordinal)
                || !ent.TryGetValue("origin", out string? o)) continue;
            string[] p = o.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            float yaw = ent.TryGetValue("angle", out string? ang) && float.TryParse(ang, inv, out float v) ? v : 0f;
            var at = new System.Numerics.Vector3(float.Parse(p[0], inv), float.Parse(p[1], inv), float.Parse(p[2], inv));
            float rad = Mathf.DegToRad(yaw);
            at += new System.Numerics.Vector3(Mathf.Cos(rad), Mathf.Sin(rad), 0f) * 150f;
            PlaceMap(at, yaw + 180f);
            (_pos, _look, _toPos, _toLook, _fromPos, _fromLook, _toFov, _fromFov, _toFocus, _fromFocus)
                = (new(-1.2f, 1.5f, 4.4f), new(0.9f, 1.5f, 0f), new(-1.2f, 1.5f, 4.4f), new(0.9f, 1.5f, 0f),
                   new(-1.2f, 1.5f, 4.4f), new(0.9f, 1.5f, 0f), 55f, 55f, 40f, 40f);
            GD.Print($"[MenuStage] scout {n}: origin {at.X:F0} {at.Y:F0} {at.Z:F0} yaw {yaw + 180f:F0}");
            await Snap($"{_def.Map}-{n:00}", 12);
            if (++n >= 16) break;
        }
    }

    // ------------------------------------------------------------------------------------------------- set

    private static Shader? _skyShader;

    private void BuildEnvironment()
    {
        ShaderMaterial sky = Own(new ShaderMaterial { Shader = _skyShader ??= new Shader { Code = StageShaders.Sky } });
        _sky = sky;
        AddChild(_world = new WorldEnvironment
        {
            Name = "StageEnvironment",
            Environment = _env = Own(new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Sky,
                Sky = Own(new Sky { SkyMaterial = sky, RadianceSize = Sky.RadianceSizeEnum.Size128 }),
                AmbientLightSource = Godot.Environment.AmbientSource.Sky,
                AmbientLightEnergy = 0.7f,
                ReflectedLightSource = Godot.Environment.ReflectionSource.Sky,
                TonemapMode = Godot.Environment.ToneMapper.Aces,
                TonemapExposure = _def.Exposure,
                TonemapWhite = 6f,
                GlowEnabled = true,
                GlowIntensity = 0.55f,
                GlowBloom = 0.02f,
                GlowHdrThreshold = 1.1f,
                GlowBlendMode = Godot.Environment.GlowBlendModeEnum.Screen,
                SsrEnabled = true,
                SsrMaxSteps = 96,
                SsrFadeIn = 0.1f,
                SsrFadeOut = 1.5f,
                SsaoEnabled = true,
                SsaoRadius = 0.7f,
                SsaoIntensity = 2.4f,
                SsilEnabled = true,
                SsilRadius = 3f,
                SsilIntensity = 0.8f,
                VolumetricFogEnabled = _def.Fog > 0f,
                VolumetricFogDensity = _def.Fog,
                VolumetricFogAlbedo = new Color(0.62f, 0.72f, 0.85f),
                VolumetricFogLength = 45f,
                VolumetricFogAnisotropy = 0.35f,
                VolumetricFogAmbientInject = 0.25f,
                FogMode = Godot.Environment.FogModeEnum.Exponential,
                FogDensity = _def.Fog * 0.8f,
                FogLightColor = new Color(0.10f, 0.15f, 0.26f),
                FogSkyAffect = 0f,
                AdjustmentEnabled = true,
                AdjustmentContrast = 1.06f,
                AdjustmentSaturation = 1.05f,
            }),
        });
    }

    private static Shader? s_megaWorldShader;

    private static Shader MegaWorldShader => s_megaWorldShader ??= new Shader { Code = StageShaders.WorldMegaSurface };

    private static Shader? s_megaWorldCutoutShader;

    private static Shader MegaWorldCutoutShader => s_megaWorldCutoutShader ??= new Shader { Code = StageShaders.WorldMegaCutout() };

    private const uint MegaCustomFlags =
        ((uint)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift)
        | (uint)Mesh.ArrayFormat.FormatCustom0
        | ((uint)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift)
        | (uint)Mesh.ArrayFormat.FormatCustom1;

    private IEnumerable<Action> BuildMapSteps(Prepared set)
    {
        if (_def.Map.Length == 0)
            yield break;
        if (set.Bsp is null || set.StageWorld is null)
        {
            GD.PrintErr($"[MenuStage] map '{_def.Map}' is not installed.");
            yield break;
        }
        PackedStageWorld sw = set.StageWorld;
        var mapRoot = new Node3D { Name = "StageMap" };
        Vector3 bake = C3(_def.BakeTint);
        Vector3 glowTint = Vector3.One * _def.Glow;
        int megaDraws = 0, fallbackDraws = 0;

        yield return () =>
        {
            _map = mapRoot;
            if (set.Floor.HasValue)
                PlaceMap(StageDef_Origin(), _def.Yaw, set.Floor);
            AddChild(_map);
        };

        if (sw.MegaPlan is { } plan && sw.MegaBuckets.Count > 0)
        {
            foreach (PackedMegaBucket mb in sw.MegaBuckets)
            {
                PackedMegaBucket bucket = mb;
                yield return () =>
                {
                    WorldMegaBatch.StageBucket bk = plan.Buckets[bucket.BucketId];
                    var arrays = new Godot.Collections.Array();
                    arrays.Resize((int)Mesh.ArrayType.Max);
                    arrays[(int)Mesh.ArrayType.Vertex] = bucket.Positions;
                    arrays[(int)Mesh.ArrayType.Normal] = bucket.Normals;
                    arrays[(int)Mesh.ArrayType.TexUV] = bucket.Uvs;
                    arrays[(int)Mesh.ArrayType.TexUV2] = bucket.Uv2;
                    arrays[(int)Mesh.ArrayType.Custom0] = bucket.Custom0;
                    arrays[(int)Mesh.ArrayType.Custom1] = bucket.Custom1;
                    arrays[(int)Mesh.ArrayType.Index] = bucket.Indices;

                    var mesh = new ArrayMesh();
                    mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays, (Mesh.ArrayFormat)MegaCustomFlags);

                    bool hasNorm = bk.NormalArr is not null;
                    bool hasGloss = bk.GlossArr is not null;
                    bool hasGlow = bk.GlowArr is not null;
                    var mat = new ShaderMaterial { Shader = bk.Masked ? MegaWorldCutoutShader : MegaWorldShader };
                    mat.SetShaderParameter("albedo_arr", bk.AlbedoArr);
                    mat.SetShaderParameter("has_normal", hasNorm);
                    mat.SetShaderParameter("norm_rg", bk.NormRg);
                    mat.SetShaderParameter("has_gloss", hasGloss);
                    mat.SetShaderParameter("has_glow", hasGlow);
                    if (hasNorm) mat.SetShaderParameter("normal_arr", bk.NormalArr!);
                    if (hasGloss) mat.SetShaderParameter("gloss_arr", bk.GlossArr!);
                    if (hasGlow) mat.SetShaderParameter("glow_arr", bk.GlowArr!);
                    if (sw.LightmapAtlas is not null) mat.SetShaderParameter("lightmap_tex", sw.LightmapAtlas);
                    mat.SetShaderParameter("noise_tex", _noise);
                    mat.SetShaderParameter("wetness", _def.Wetness);
                    mat.SetShaderParameter("bake_tint", bake);
                    mat.SetShaderParameter("glow_tint", glowTint);
                    mesh.SurfaceSetMaterial(0, mat);

                    mapRoot.AddChild(new MeshInstance3D
                    {
                        Name = $"StageMega_{bucket.BucketId}",
                        Mesh = mesh,
                        CastShadow = bk.Masked
                            ? GeometryInstance3D.ShadowCastingSetting.On
                            : GeometryInstance3D.ShadowCastingSetting.Off,
                    });
                    megaDraws++;
                };
            }
        }

        var extraShadowPos = new List<Vector3>();
        var extraShadowIdx = new List<int>();

        if (sw.FallbackSurfaces.Count > 0)
        {
            string mapPath = $"maps/{_def.Map}.bsp";
            ArrayMesh? opaqueFbMesh = null;
            int opaqueSurfIdx = 0;
            int opaqueChunkIdx = 0;
            int nonOpaqueIdx = 0;
            const int FallbackSliceSize = 2;
            void FlushOpaqueFallback()
            {
                if (opaqueFbMesh is null)
                    return;
                mapRoot.AddChild(new MeshInstance3D
                {
                    Name = opaqueChunkIdx == 0 ? "StageFallbackOpaque" : $"StageFallbackOpaque_{opaqueChunkIdx}",
                    Mesh = opaqueFbMesh,
                    // Opaque relit fallback surfaces (StageShaders.Surface: cull_back, zero alpha discard)
                    // cast shadows through the single bare StageWorldShadow mesh instead of ~40 per-surface
                    // draws across all 8 shadow passes — bit-identical shadow maps with ~320 fewer draws.
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                });
                opaqueChunkIdx++;
                opaqueFbMesh = null;
                opaqueSurfIdx = 0;
            }
            for (int start = 0; start < sw.FallbackSurfaces.Count; start += FallbackSliceSize)
            {
                int sliceStart = start;
                int sliceEnd = Math.Min(sw.FallbackSurfaces.Count, start + FallbackSliceSize);
                bool isLastSlice = sliceEnd == sw.FallbackSurfaces.Count;
                yield return () =>
                {
                    for (int i = sliceStart; i < sliceEnd; i++)
                    {
                        PackedFallbackSurface fb = sw.FallbackSurfaces[i];
                        Material src = MapLoader.ResolveStageFallbackMaterial(set.Bsp, _assets.Assets, fb.Key, mapPath, sw.Deluxe, sw.Atlas);
                        Material? relit = Relight(src, _def.Wetness, bake, forCharacter: false);
                        Material mat = relit ?? src;
                        // ResolveStageFallbackMaterial can return cached materials shared across fallback
                        // surfaces; track replaced originals in _owned so StageResources.FreeLater disposes
                        // them safely after the stage finishes instead of disposing a shared material mid-build.
                        if (relit is not null && !ReferenceEquals(relit, src))
                            Own(src);
                        if (relit is not null && !IsCutout(relit))
                        {
                            if (opaqueSurfIdx >= RenderingServer.MaxMeshSurfaces)
                                FlushOpaqueFallback();
                            opaqueFbMesh ??= Own(new ArrayMesh());
                            MapLoader.AddStageFallbackSurface(opaqueFbMesh, in fb.Data);
                            opaqueFbMesh.SurfaceSetMaterial(opaqueSurfIdx++, mat);
                            if (fb.Data.Indices.Length > 0 && fb.Data.Positions.Length > 0)
                            {
                                int shBase = extraShadowPos.Count;
                                extraShadowPos.AddRange(fb.Data.Positions);
                                int[] fbIdx = fb.Data.Indices;
                                for (int k = 0; k < fbIdx.Length; k++)
                                    extraShadowIdx.Add(shBase + fbIdx[k]);
                            }
                        }
                        else
                        {
                            // Keep blended/alpha-tested/un-relit surfaces on separate MeshInstance3D nodes so transparent
                            // sorting and per-material shadow semantics stay faithful to MapLoader.Build.
                            var m = new ArrayMesh();
                            MapLoader.AddStageFallbackSurface(m, in fb.Data);
                            m.SurfaceSetMaterial(0, mat);
                            mapRoot.AddChild(new MeshInstance3D
                            {
                                Name = $"StageFallback_{nonOpaqueIdx++}",
                                Mesh = m,
                                CastShadow = MapLoader.IsStageDepthOrdered(mat)
                                    ? GeometryInstance3D.ShadowCastingSetting.On
                                    : GeometryInstance3D.ShadowCastingSetting.Off,
                            });
                        }
                        fallbackDraws++;
                    }
                    if (isLastSlice)
                        FlushOpaqueFallback();
                };
            }
        }

        if (sw.PortalFaces.Count > 0 || sw.DecorFaces.Count > 0 || sw.CameraFaces.Count > 0)
        {
            yield return () =>
            {
                int before = mapRoot.GetChildCount();
                MapLoader.BuildStagePortals(mapRoot, set.Bsp, _assets.Assets, $"maps/{_def.Map}.bsp",
                    sw.Deluxe, sw.Atlas, sw.PortalFaces, sw.DecorFaces, sw.CameraFaces);
                var swapped = new Dictionary<ulong, Material?>();
                for (int c = before; c < mapRoot.GetChildCount(); c++)
                {
                    foreach (MeshInstance3D mi in Meshes(mapRoot.GetChild(c)))
                    {
                        mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.On;
                        for (int s = 0; s < (mi.Mesh?.GetSurfaceCount() ?? 0); s++)
                        {
                            Material? src = mi.GetActiveMaterial(s);
                            if (src is null) continue;
                            if (!swapped.TryGetValue(src.GetInstanceId(), out Material? dst))
                                swapped[src.GetInstanceId()] = dst = Relight(src, _def.Wetness, bake, forCharacter: false);
                            if (dst is not null)
                                mi.SetSurfaceOverrideMaterial(s, dst);
                        }
                    }
                }
            };
        }

        yield return () =>
        {
            // When FindFloor(bsp, origin) returned null (only a curved patch below origin), resolve the floor
            // against the built map meshes now — BEFORE BuildStageShadowMesh computes lamp-range local bounds.
            if (!set.Floor.HasValue)
                PlaceMap(StageDef_Origin(), _def.Yaw, known: null);

            if (BuildStageShadowMesh(sw.ShadowPositions, sw.ShadowIndices, extraShadowPos, extraShadowIdx) is { } shMesh)
            {
                mapRoot.AddChild(new MeshInstance3D
                {
                    Name = "StageWorldShadow",
                    Mesh = shMesh,
                    MaterialOverride = Own(new StandardMaterial3D
                    {
                        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                        CullMode = BaseMaterial3D.CullModeEnum.Back,
                    }),
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly,
                });
            }

            GD.Print($"[MenuStage] {_def.Map}: {sw.MegaPlan?.BatchedMaterials ?? 0} materials mega-batched into {megaDraws} draws + {fallbackDraws} fallback + 1 shadow mesh");
        };
    }

    /// <summary>Merge mega-batched and relit opaque fallback shadow triangles into one bare shadow mesh,
    /// discarding triangles strictly outside the union of every shadow-casting lamp's range sphere (impossible
    /// to contribute to any shadow map texel) and compacting unused vertices.</summary>
    private ArrayMesh? BuildStageShadowMesh(
        Vector3[] megaPos, int[] megaIdx,
        List<Vector3> fbPos, List<int> fbIdx)
    {
        int totalIdx = megaIdx.Length + fbIdx.Count;
        if (totalIdx < 3)
            return null;

        // Collect all lamps that can cast shadows at any quality level (Low..High). Skip culling in scout mode
        // because Scout() relocates _map after building.
        bool cullByLamps = StartShot != "scout" && _map is not null;
        List<(Vector3 Center, float RadiusSq)>? spheres = null;
        if (cullByLamps)
        {
            spheres = new List<(Vector3, float)>(_def.Lamps.Count);
            Transform3D invMap = _map!.Transform.AffineInverse();
            for (int i = 0; i < _def.Lamps.Count; i++)
            {
                StageDef.Lamp l = _def.Lamps[i];
                if (!l.Shadow)
                    continue;
                Vector3 localPos = invMap * StageDef.V(l.Pos);
                // Conservative +16 Quake-unit (~0.42 m) pad over the lamp's range.
                float r = l.Range / Metres + 16f;
                spheres.Add((localPos, r * r));
            }
            if (spheres.Count == 0)
                return null;
        }

        static bool TriOverlapsAnySphere(Vector3 a, Vector3 b, Vector3 c, List<(Vector3 Center, float RadiusSq)> list)
        {
            float minX = MathF.Min(a.X, MathF.Min(b.X, c.X));
            float minY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
            float minZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
            float maxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
            float maxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
            float maxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
            for (int i = 0; i < list.Count; i++)
            {
                (Vector3 p, float rSq) = list[i];
                float dx = p.X < minX ? minX - p.X : (p.X > maxX ? p.X - maxX : 0f);
                float dy = p.Y < minY ? minY - p.Y : (p.Y > maxY ? p.Y - maxY : 0f);
                float dz = p.Z < minZ ? minZ - p.Z : (p.Z > maxZ ? p.Z - maxZ : 0f);
                if (dx * dx + dy * dy + dz * dz <= rSq)
                    return true;
            }
            return false;
        }

        var outPos = new List<Vector3>(Math.Min(megaPos.Length + fbPos.Count, 8192));
        var outIdx = new List<int>(Math.Min(totalIdx, 16384));

        void AppendMesh(ReadOnlySpan<Vector3> srcPos, ReadOnlySpan<int> srcIdx)
        {
            if (srcIdx.Length < 3 || srcPos.Length == 0)
                return;
            int[] remap = System.Buffers.ArrayPool<int>.Shared.Rent(srcPos.Length);
            try
            {
                Array.Fill(remap, -1, 0, srcPos.Length);
                for (int i = 0; i + 2 < srcIdx.Length; i += 3)
                {
                    int ia = srcIdx[i], ib = srcIdx[i + 1], ic = srcIdx[i + 2];
                    if ((uint)ia >= (uint)srcPos.Length || (uint)ib >= (uint)srcPos.Length || (uint)ic >= (uint)srcPos.Length)
                        continue;
                    Vector3 a = srcPos[ia], b = srcPos[ib], c = srcPos[ic];
                    if (spheres is not null && !TriOverlapsAnySphere(a, b, c, spheres))
                        continue;
                    int oa = remap[ia];
                    if (oa < 0) { oa = outPos.Count; outPos.Add(a); remap[ia] = oa; }
                    int ob = remap[ib];
                    if (ob < 0) { ob = outPos.Count; outPos.Add(b); remap[ib] = ob; }
                    int oc = remap[ic];
                    if (oc < 0) { oc = outPos.Count; outPos.Add(c); remap[ic] = oc; }
                    outIdx.Add(oa);
                    outIdx.Add(ob);
                    outIdx.Add(oc);
                }
            }
            finally
            {
                System.Buffers.ArrayPool<int>.Shared.Return(remap);
            }
        }

        AppendMesh(megaPos, megaIdx);
        AppendMesh(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(fbPos),
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(fbIdx));

        if (outIdx.Count < 3)
            return null;

        var shArrays = new Godot.Collections.Array();
        shArrays.Resize((int)Mesh.ArrayType.Max);
        shArrays[(int)Mesh.ArrayType.Vertex] = outPos.ToArray();
        shArrays[(int)Mesh.ArrayType.Index] = outIdx.ToArray();
        var shMesh = new ArrayMesh();
        shMesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, shArrays);
        return shMesh;
    }

    private System.Numerics.Vector3 StageDef_Origin() => new(_def.Origin[0], _def.Origin[1], _def.Origin[2]);

    /// <summary>Put the map around the stage so the player's spot is the origin and they face +Z.</summary>
    private void PlaceMap(System.Numerics.Vector3 origin, float yaw, float? known = null)
    {
        float r = Mathf.DegToRad(yaw);
        var turn = new Basis(Vector3.Up, Mathf.Atan2(-Mathf.Cos(r), -Mathf.Sin(r)));
        Vector3 at = Coords.ToGodot(origin);
        float floor = known ?? FindFloor(at);
        at.Y = floor;
        _map!.Transform = new Transform3D(turn.Scaled(Vector3.One * Metres), turn * (at * -Metres));
    }

    /// <summary><see cref="FindFloor(Vector3)"/> from the map file, for before there are any meshes. Null when there is
    /// only a curved surface below, which the meshes know about.</summary>
    private static float? FindFloor(BspData bsp, System.Numerics.Vector3 at)
    {
        float best = float.NegativeInfinity;
        foreach (BspFace f in bsp.Faces)
        {
            if (f.Type != BspFaceType.Flat && f.Type != BspFaceType.Mesh) continue;
            for (int i = 0; i + 2 < f.IndexCount; i += 3)
            {
                var a = Corner(f, i); var b = Corner(f, i + 1); var c = Corner(f, i + 2);
                // Where the point is in the triangle seen from above.
                float d = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
                if (Mathf.Abs(d) < 1e-4f) continue;
                float u = ((b.Y - c.Y) * (at.X - c.X) + (c.X - b.X) * (at.Y - c.Y)) / d, v = ((c.Y - a.Y) * (at.X - c.X) + (a.X - c.X) * (at.Y - c.Y)) / d;
                if (u < 0f || v < 0f || u + v > 1f) continue;
                float z = u * a.Z + v * b.Z + (1f - u - v) * c.Z;
                if (z <= at.Z + 8f) best = Mathf.Max(best, z);
            }
        }
        return float.IsFinite(best) ? best : null;

        System.Numerics.Vector3 Corner(in BspFace f, int i) => bsp.Vertices[f.FirstVertex + bsp.Triangles[f.FirstIndex + i]].Position;
    }

    /// <summary>Height of the floor under a point in map space (the map's own units).</summary>
    private float FindFloor(Vector3 at)
    {
        Vector3 from = at + Vector3.Up * 8f;
        float best = float.NegativeInfinity;
        foreach (MeshInstance3D mi in Meshes(_map!))
        {
            Aabb box = mi.Transform * mi.GetAabb();
            if (mi.Mesh is null || at.X < box.Position.X || at.X > box.End.X || at.Z < box.Position.Z || at.Z > box.End.Z)
                continue;
            using TriangleMesh? tm = mi.Mesh.GenerateTriangleMesh();
            Godot.Collections.Dictionary? hit = tm?.IntersectRay(mi.Transform.AffineInverse() * from, Vector3.Down);
            if (hit is { Count: > 0 })
                best = Mathf.Max(best, (mi.Transform * (Vector3)hit["position"]).Y);
        }
        return float.IsFinite(best) ? best : at.Y - 24f;
    }

    private Material? Relight(Material src, float wetness, Vector3 bake, bool forCharacter = false) =>
        Relit(src, () => NewSurface(wetness, bake), bake != Vector3.Zero, forCharacter);

    /// <summary>A material of the match as one that Godot's own lights can light, or null when it is not a solid surface.</summary>
    /// <param name="make">Makes the empty material that the textures go into.</param>
    private static ShaderMaterial? Relit(Material src, Func<ShaderMaterial> make, bool baked, bool forCharacter)
    {
        if (src is StandardMaterial3D std)
        {
            if (std.AlbedoTexture is null || std.Transparency != BaseMaterial3D.TransparencyEnum.Disabled) return null;
            ShaderMaterial m = make();
            m.SetShaderParameter("albedo_tex", std.AlbedoTexture);
            m.SetShaderParameter("has_gloss", false);
            m.SetShaderParameter("has_glow", false);
            m.SetShaderParameter("has_lightmap", false);
            m.SetShaderParameter("has_team_tint", false);
            return m;
        }
        if (src is not ShaderMaterial sm || sm.Shader is null)
            return null;
        if (!forCharacter && StageShaders.IsTranslucentShaderCode(sm.Shader.Code))
            return null;
        Texture2D? albedo = Tex(sm, "albedo_tex");
        if (albedo is null)
            return null;
        ShaderMaterial d = make();
        // A grate or a leaf keeps its holes.
        float cutoff = sm.GetShaderParameter(LightmapShader.AlphaCutoffUniform).AsSingle();
        if (cutoff > 0f)
        {
            d.Shader = CutoutShader(twoSided: sm.Shader.Code.Contains("cull_disabled", StringComparison.Ordinal));
            d.SetShaderParameter(LightmapShader.AlphaCutoffUniform, cutoff);
        }
        d.SetShaderParameter("albedo_tex", albedo);
        if (Tex(sm, "normal_tex") is { } n)
        {
            d.SetShaderParameter("normal_tex", n);
            d.SetShaderParameter("has_normal", true);
            d.SetShaderParameter("norm_rg", sm.GetShaderParameter("norm_rg").AsBool());
        }
        Texture2D? g = Tex(sm, "gloss_tex");
        d.SetShaderParameter("has_gloss", g is not null);
        if (g is not null) d.SetShaderParameter("gloss_tex", g);

        Texture2D? gl = Tex(sm, "glow_tex");
        d.SetShaderParameter("has_glow", gl is not null);
        if (gl is not null) d.SetShaderParameter("glow_tex", gl);

        Texture2D? lm = Tex(sm, "lightmap_tex");
        d.SetShaderParameter("has_lightmap", lm is not null && baked);
        if (lm is not null) d.SetShaderParameter("lightmap_tex", lm);

        Texture2D? sh = forCharacter ? Tex(sm, "shirt_mask") : null;
        Texture2D? pa = forCharacter ? Tex(sm, "pants_mask") : null;
        d.SetShaderParameter("has_team_tint", sh is not null || pa is not null);
        if (sh is not null) d.SetShaderParameter("shirt_tex", sh);
        if (pa is not null) d.SetShaderParameter("pants_tex", pa);

        Variant scale = sm.GetShaderParameter("albedo_uv_scale");
        if (scale.VariantType == Variant.Type.Vector2) d.SetShaderParameter("uv_scale", scale);
        return d;
    }

    private static Texture2D? Tex(ShaderMaterial m, string name) => m.GetShaderParameter(name).AsGodotObject() as Texture2D;
    private static Vector3 C3(float[] a) => new(a[0], a[1], a[2]);

    private static Shader? _surfaceShader, _cutoutShader, _cutoutTwoSidedShader;

    private static Shader CutoutShader(bool twoSided) => twoSided
        ? _cutoutTwoSidedShader ??= new Shader { Code = StageShaders.SurfaceCutout(twoSided: true) }
        : _cutoutShader ??= new Shader { Code = StageShaders.SurfaceCutout(twoSided: false) };

    /// <summary>The material has holes, so it casts its own shadow instead of joining the bare shadow mesh.</summary>
    private static bool IsCutout(Material m) =>
        m is ShaderMaterial { Shader: { } shader } && (shader == _cutoutShader || shader == _cutoutTwoSidedShader);

    private ShaderMaterial NewSurface(float wetness, Vector3 bake)
    {
        ShaderMaterial m = Own(PlainSurface());
        m.SetShaderParameter("noise_tex", _noise);
        m.SetShaderParameter("wetness", wetness);
        m.SetShaderParameter("bake_tint", bake);
        m.SetShaderParameter("glow_tint", Vector3.One * _def.Glow);
        return m;
    }

    /// <summary>A dry surface with no light of its own.</summary>
    internal static ShaderMaterial PlainSurface() => new() { Shader = _surfaceShader ??= new Shader { Code = StageShaders.Surface } };

    internal static IEnumerable<MeshInstance3D> Meshes(Node root)
    {
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Node n = stack.Pop();
            if (n is MeshInstance3D mi) yield return mi;
            foreach (Node c in n.GetChildren()) stack.Push(c);
        }
    }

    // --------------------------------------------------------------------------------------------- figures

    private void AddFigure(StageDef.Figure f)
    {
        AssetLoader.SkeletalModelParts? parts = _assets.LoadSkeletalModel($"models/player/{f.Model}.iqm", f.Skin);
        if (parts is null) { GD.PrintErr($"[MenuStage] no player model '{f.Model}'"); return; }
        var pm = new PlayerModel { Name = f.Model };
        // Before Setup: a mesh that enters the tree afterwards drops the skeleton Setup attached to it.
        AddChild(pm);
        // Alternate skins ship without the bone table, which names the weapon hand: take the first skin's.
        pm.Setup(parts.Iqm, parts.Root, parts.Groups, parts.Info ?? _assets.LoadModelInfo($"models/player/{f.Model}.iqm"));
        pm.Transform = FigureTransform(f, 0f, 0f);

        var body = new Entity { Health = 100f, MaxHealth = 100f };
        body.Velocity = new System.Numerics.Vector3(f.Velocity[0], f.Velocity[1], f.Velocity[2]);
        body.ViewPitch = f.AimPitch;
        if (!f.Air) body.Flags |= EntFlags.OnGround;
        if (f.Action != 0) { body.UpperAction = (byte)f.Action; body.AnimActionTime = 0f; }
        PoseFigure(pm, body, f, f.Time);
        bool still = f.Air || f.Action != 0 || body.Velocity != default;
        _figures.Add((pm, body, f, still));

        ArmFigure(pm, f);
        foreach (ShaderMaterial m in DressFigure(pm))
        {
            m.SetShaderParameter("shirt_color", new Color(f.Shirt[0], f.Shirt[1], f.Shirt[2]));
            m.SetShaderParameter("pants_color", new Color(f.Pants[0], f.Pants[1], f.Pants[2]));
            m.SetShaderParameter("glow_tint", new Vector3(f.GlowColor[0], f.GlowColor[1], f.GlowColor[2]) * f.Glow);
        }
    }

    /// <summary>Player models face +X with their origin 24 units above the feet.</summary>
    private static Transform3D FigureTransform(StageDef.Figure f, float turned, float height)
    {
        Basis b = new Basis(Vector3.Up, Mathf.DegToRad(f.Yaw - 90f) + turned);
        if (f.Tilt != 0f) b = new Basis(Vector3.Right, Mathf.DegToRad(f.Tilt)) * b;
        return new Transform3D(b.Scaled(Vector3.One * Metres), StageDef.V(f.Pos) + Vector3.Up * (24f + height) * Metres);
    }

    private void ArmFigure(PlayerModel pm, StageDef.Figure f)
    {
        if (f.Weapon.Length == 0 || pm.TagWeaponMarker is not { } hand || _assets.LoadModel($"models/weapons/{f.Weapon}.md3") is not { } gun) return;
        gun.Scale = Vector3.One * MenuState.Cvars.GetFloat("cl_player_weapon_scale");
        hand.AddChild(gun);
    }

    /// <summary>Give a figure (or worn cosmetic root) and its weapon materials that the scene's lamps can light. The caller colors them.</summary>
    private List<ShaderMaterial> DressFigure(Node3D pm) => DressFigure(pm, () => NewSurface(0f, Vector3.Zero));

    internal static List<ShaderMaterial> DressFigure(Node3D pm, Func<ShaderMaterial> make)
    {
        var made = new List<ShaderMaterial>();
        foreach (MeshInstance3D mi in Meshes(pm))
        {
            mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.On;
            for (int s = 0; s < (mi.Mesh?.GetSurfaceCount() ?? 0); s++)
                if (mi.GetActiveMaterial(s) is { } src && Relit(src, make, baked: false, forCharacter: true) is { } m)
                {
                    m.SetShaderParameter("metal", 0.65f);
                    m.SetShaderParameter("rough_dry", 0.72f);
                    m.SetShaderParameter("rough_gloss", 0.22f);
                    mi.SetSurfaceOverrideMaterial(s, m);
                    made.Add(m);
                }
        }
        return made;
    }

    private void PoseFigure(PlayerModel pm, Entity body, StageDef.Figure f, float dt)
    {
        bool still = f.Air || f.Action != 0 || body.Velocity != default;
        // Anyone caught mid-move stays caught; only a standing player is allowed to breathe.
        // A step has to be walked into, so the frozen ones use the model's own clips.
        pm.Pose(body, still && _clock > 0f ? 0f : dt, isLocal: true, serverNow: f.Action != 0 ? f.Time : float.NaN, blendTime: 0f,
            proceduralLegs: !still);
    }

    // --------------------------------------------------------------------------------------------- effects

    private void AddLamp(StageDef.Lamp l)
    {
        Light3D light;
        Vector3 pos = StageDef.V(l.Pos);
        if (l.Target is not null)
            light = new SpotLight3D { SpotRange = l.Range, SpotAngle = l.Angle, SpotAttenuation = 1.1f, SpotAngleAttenuation = 0.8f };
        else
            light = new OmniLight3D { OmniRange = l.Range, OmniAttenuation = 1.3f };
        light.LightColor = StageDef.C(l.Color);
        light.LightEnergy = l.Energy;
        light.ShadowEnabled = l.Shadow;
        if (l.Shadow) _shadowLamps.Add(light);
        light.ShadowBlur = 1.6f;
        light.LightSize = l.Size;
        light.LightVolumetricFogEnergy = l.Haze;
        light.Position = pos;
        AddChild(light);
        if (l.Target is not null)
        {
            Vector3 to = StageDef.V(l.Target);
            light.LookAt(to, Mathf.Abs((to - pos).Normalized().Y) > 0.98f ? Vector3.Right : Vector3.Up);
        }
        if (l.Flicker > 0f)
            _flickers.Add((light, l.Energy, l.Flicker, _flickers.Count * 2.1f));
    }

    private static Shader? _blastFireballShader, _blastTrailShader, _sparkShader, _beamShader, _debrisShader;

    private MeshInstance3D BlastBox(int mode, float seed, float heat, float thickness, float detail)
    {
        Shader shader = mode == 1
            ? (_blastTrailShader ??= new Shader { Code = StageShaders.BlastTrail })
            : (_blastFireballShader ??= new Shader { Code = StageShaders.BlastFireball });
        var m = new ShaderMaterial { Shader = shader };
        m.SetShaderParameter("noise_tex", _noise);
        m.SetShaderParameter("seed", seed);
        m.SetShaderParameter("heat", heat);
        m.SetShaderParameter("thickness", thickness);
        m.SetShaderParameter("detail", detail);
        int q = Math.Max(Low, WantedQuality);
        m.SetShaderParameter("steps", q == High ? 56 : q == Medium ? 36 : 22);
        _blasts.Add(m);
        return new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = Vector3.One * 2f },
            MaterialOverride = m,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
    }

    private void AddBlast(StageDef.Blast b)
    {
        MeshInstance3D box = BlastBox(0, b.Seed, b.Heat, b.Thickness, b.Detail);
        box.Position = StageDef.V(b.Pos);
        box.Scale = Vector3.One * b.Size;
        AddChild(box);
    }

    private void AddRocket(StageDef.Rocket r)
    {
        Vector3 dir = StageDef.V(r.Dir).Normalized();
        Vector3 up = Mathf.Abs(dir.Y) > 0.95f ? Vector3.Right : Vector3.Up;
        Vector3 side = dir.Cross(up).Normalized();
        var frame = new Basis(dir, side.Cross(dir), side);   // +X along the flight path
        Vector3 pos = StageDef.V(r.Pos);
        if (_assets.LoadModel("models/rocket.md3") is { } model)
        {
            model.Transform = new Transform3D(frame.Scaled(Vector3.One * Metres * r.Scale), pos);
            AddChild(model);
            foreach (MeshInstance3D mi in Meshes(model))
                for (int s = 0; s < (mi.Mesh?.GetSurfaceCount() ?? 0); s++)
                    if (mi.GetActiveMaterial(s) is { } src && Relight(src, 0f, Vector3.Zero) is { } m)
                        mi.SetSurfaceOverrideMaterial(s, m);
        }
        MeshInstance3D trail = BlastBox(1, r.Seed, 1.2f, 6f, 1f);
        var scaled = new Basis(dir * (r.Trail * 0.5f), side.Cross(dir) * r.Width, side * r.Width);
        trail.Transform = new Transform3D(scaled, pos - dir * (r.Trail * 0.5f + 0.12f));
        AddChild(trail);
        AddChild(new OmniLight3D
        {
            Position = pos - dir * 0.45f, LightColor = new Color(1f, 0.55f, 0.22f), LightEnergy = 2.2f, OmniRange = 5f,
            LightVolumetricFogEnergy = 1.5f,
        });
    }

    private void AddBeam(StageDef.Beam b)
    {
        Vector3 from = StageDef.V(b.From), to = StageDef.V(b.To), d = to - from;
        float len = d.Length();
        Vector3 y = d / len, x = y.Cross(Mathf.Abs(y.Y) > 0.9f ? Vector3.Right : Vector3.Up).Normalized();
        var frame = new Transform3D(new Basis(x, y, x.Cross(y)), (from + to) * 0.5f);
        Color tint = StageDef.C(b.Color);
        Material Mat(float energy, Color c)
        {
            var m = new ShaderMaterial { Shader = _beamShader ??= new Shader { Code = StageShaders.Beam } };
            m.SetShaderParameter("tint", c);
            m.SetShaderParameter("energy", energy);
            return m;
        }
        AddChild(new MeshInstance3D
        {
            Mesh = new CylinderMesh { TopRadius = b.Radius * 0.6f, BottomRadius = b.Radius * 0.6f, Height = len, RadialSegments = 12 },
            MaterialOverride = Mat(14f, tint.Lerp(Colors.White, 0.55f)), Transform = frame,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        });
        // The coil: a thin tube wound around the core.
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        int turns = Mathf.Max(6, (int)(len * 1.5f)), rings = turns * 14;
        const int seg = 5;
        for (int i = 0; i <= rings; i++)
        {
            float u = i / (float)rings, ang = u * turns * Mathf.Tau;
            float rad = b.Radius * 6.5f * (0.8f + 0.45f * Mathf.Sin(u * 23f));
            var c = new Vector3(Mathf.Cos(ang) * rad, (u - 0.5f) * len, Mathf.Sin(ang) * rad);
            Vector3 outw = new(Mathf.Cos(ang), 0f, Mathf.Sin(ang));
            for (int s = 0; s <= seg; s++)
            {
                float a = s / (float)seg * Mathf.Tau;
                Vector3 n = outw * Mathf.Cos(a) + Vector3.Up * Mathf.Sin(a);
                st.SetNormal(n);
                st.SetUV(new Vector2(s / (float)seg, u));
                st.AddVertex(c + n * b.Radius * 0.38f);
            }
        }
        for (int i = 0; i < rings; i++)
            for (int s = 0; s < seg; s++)
            {
                int p = i * (seg + 1) + s, q = p + seg + 1;
                st.AddIndex(p); st.AddIndex(q); st.AddIndex(p + 1);
                st.AddIndex(p + 1); st.AddIndex(q); st.AddIndex(q + 1);
            }
        AddChild(new MeshInstance3D
        {
            Mesh = st.Commit(), MaterialOverride = Mat(9f, tint), Transform = frame,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        });
        int lights = Mathf.Clamp((int)(len / 3f), 1, 8);
        for (int i = 0; i < lights; i++)
            AddChild(new OmniLight3D
            {
                Position = from.Lerp(to, (i + 0.5f) / lights), LightColor = tint, LightEnergy = 1.1f, OmniRange = 4.5f,
            });
    }

    private void AddSparks(StageDef.Burst b)
    {
        ShaderMaterial m = Own(new ShaderMaterial { Shader = _sparkShader ??= new Shader { Code = StageShaders.Spark } });
        m.SetShaderParameter("rate", b.Rate);
        m.SetShaderParameter("stretch", b.Stretch);
        m.SetShaderParameter("gravity", b.Gravity);
        m.SetShaderParameter("energy", b.Energy);
        var rng = new Random(b.Seed);
        MultiMesh mm = Own(new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, UseColors = true, UseCustomData = true,
            Mesh = Own(new QuadMesh { Size = Vector2.One }), InstanceCount = b.Count,
        });
        Color tint = StageDef.C(b.Color);
        for (int i = 0; i < b.Count; i++)
        {
            Vector3 dir = Ball(rng).Normalized();
            Vector3 v = dir * b.Speed * (0.25f + 0.75f * rng.NextSingle()) + Vector3.Up * b.Up;
            Vector3 at = StageDef.V(b.Pos) + new Vector3(S(rng) * b.Box[0], S(rng) * b.Box[1], S(rng) * b.Box[2]);
            mm.SetInstanceTransform(i, new Transform3D(Basis.Identity.Scaled(Vector3.One * b.Size * (0.4f + 1.2f * rng.NextSingle())), at));
            mm.SetInstanceColor(i, tint.Lerp(Colors.White, rng.NextSingle() * 0.35f) * (0.35f + rng.NextSingle()));
            mm.SetInstanceCustomData(i, new Color(v.X, v.Y, v.Z, rng.NextSingle()));
        }
        AddChild(new MultiMeshInstance3D
        {
            Multimesh = mm, MaterialOverride = m, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(StageDef.V(b.Pos) - Vector3.One * 60f, Vector3.One * 120f),
        });
    }

    private void AddDebris(StageDef.Burst b)
    {
        var rng = new Random(b.Seed);
        ShaderMaterial mat = Own(new ShaderMaterial { Shader = _debrisShader ??= new Shader { Code = StageShaders.DebrisSurface } });
        mat.SetShaderParameter("albedo_tint", new Vector3(0.10f, 0.10f, 0.11f));
        mat.SetShaderParameter(ParamClock, _clock);
        _debrisMats.Add(mat);
        const int kinds = 4;
        for (int k = 0; k < kinds; k++)
        {
            int n = b.Count / kinds;
            MultiMesh mm = Own(new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                UseColors = true,
                UseCustomData = true,
                Mesh = Own(Rock(rng)),
                InstanceCount = n,
            });
            Vector3 minBounds = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            Vector3 maxBounds = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            for (int i = 0; i < n; i++)
            {
                Vector3 dir = Ball(rng).Normalized();
                if (dir.Y < -0.2f) dir.Y = -dir.Y;
                float reach = Mathf.Pow(rng.NextSingle(), 0.7f) * b.Speed;
                float size = b.Size * Mathf.Lerp(0.25f, 1.6f, Mathf.Pow(rng.NextSingle(), 2.2f));
                Vector3 at = StageDef.V(b.Pos) + dir * (0.6f + reach) * new Vector3(b.Box[0], b.Box[1], b.Box[2]);
                at.Y = Mathf.Max(at.Y, 0.05f);
                var rest = new Transform3D(new Basis(Ball(rng).Normalized(), rng.NextSingle() * Mathf.Tau).Scaled(Vector3.One * size), at);
                Vector3 sp = Ball(rng).Normalized() * (0.03f + rng.NextSingle() * 0.10f);
                float spLen = sp.Length();
                Vector3 worldAxis = sp / spLen;
                Basis invBasis = rest.Basis.Inverse();
                Vector3 localAxis = (invBasis * worldAxis).Normalized();
                Vector3 localDrift = invBasis * (dir * 0.05f);
                mm.SetInstanceTransform(i, rest);
                mm.SetInstanceCustomData(i, new Color(localAxis.X, localAxis.Y, localAxis.Z, spLen));
                mm.SetInstanceColor(i, new Color(localDrift.X, localDrift.Y, localDrift.Z, i));
                float pad = size * 2.5f + 0.25f;
                minBounds = minBounds.Min(at - Vector3.One * pad);
                maxBounds = maxBounds.Max(at + Vector3.One * pad);
            }
            var mmi = new MultiMeshInstance3D { Multimesh = mm, MaterialOverride = mat };
            if (n > 0 && float.IsFinite(minBounds.X))
                mmi.CustomAabb = new Aabb(minBounds, maxBounds - minBounds);
            AddChild(mmi);
        }
    }

    /// <summary>A flat-shaded chunk of broken masonry: an icosahedron with its corners pushed about.</summary>
    private static ArrayMesh Rock(Random rng)
    {
        float t = 1.618f;
        Vector3[] p =
        {
            new(-1, t, 0), new(1, t, 0), new(-1, -t, 0), new(1, -t, 0), new(0, -1, t), new(0, 1, t),
            new(0, -1, -t), new(0, 1, -t), new(t, 0, -1), new(t, 0, 1), new(-t, 0, -1), new(-t, 0, 1),
        };
        var squash = new Vector3(0.6f + rng.NextSingle() * 0.7f, 0.35f + rng.NextSingle() * 0.5f, 0.6f + rng.NextSingle() * 0.7f);
        for (int i = 0; i < p.Length; i++)
            p[i] = p[i].Normalized() * (0.7f + rng.NextSingle() * 0.6f) * squash;
        int[] f = { 0,11,5, 0,5,1, 0,1,7, 0,7,10, 0,10,11, 1,5,9, 5,11,4, 11,10,2, 10,7,6, 7,1,8, 3,9,4, 3,4,2, 3,2,6, 3,6,8, 3,8,9, 4,9,5, 2,4,11, 6,2,10, 8,6,7, 9,8,1 };
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        for (int i = 0; i < f.Length; i += 3)
        {
            Vector3 a = p[f[i]], b = p[f[i + 2]], c = p[f[i + 1]];
            Vector3 n = (c - a).Cross(b - a).Normalized();
            foreach (Vector3 v in new[] { a, b, c })
            {
                st.SetNormal(n);
                st.SetUV(new Vector2(v.X + v.Y * 0.5f, v.Z + v.Y * 0.5f));
                st.AddVertex(v);
            }
        }
        return st.Commit();
    }

    private static float S(Random r) => r.NextSingle() * 2f - 1f;
    private static Vector3 Ball(Random r)
    {
        while (true)
        {
            var v = new Vector3(S(r), S(r), S(r));
            if (v.LengthSquared() is > 0.01f and <= 1f) return v;
        }
    }

    private const int NoiseSize = 64;

    private static Godot.Collections.Array<Image> NoiseSlices()
    {
        const int n = NoiseSize;
        // "using" is what keeps it alive: in an optimized build nothing else refers to it once the call below has
        // begun, and the collector freed it while the engine was still computing (a crash in release builds only).
        using var gen = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth, Seed = 7, Frequency = 0.045f,
            FractalType = FastNoiseLite.FractalTypeEnum.Fbm, FractalOctaves = 3,
        };
        return gen.GetSeamlessImage3D(n, n, n);
    }

    private static ImageTexture3D BuildNoise(Godot.Collections.Array<Image> slices)
    {
        const int n = NoiseSize;
        var tex = new ImageTexture3D();
        tex.CreateKept(slices[0].GetFormat(), n, n, slices.Count, false, slices);
        return tex;
    }
}
