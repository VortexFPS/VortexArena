// Port of Base/darkplaces/clvm_cmds.c VM_CL_R_ClearScene, VM_CL_R_AddEntity, VM_CL_R_SetView,
// VM_CL_R_RenderScene, VM_CL_R_AddDynamicLight, VM_CL_R_PolygonBegin/Vertex/End (the 3D case),
// VM_CL_project / VM_CL_unproject and VM_CL_V_CalcRefdef; csprogs.c CSQC_AddRenderEdict (what the
// renderer does with an entity's fields) and CSQC_RelinkAllEntities; cl_main.c CL_UpdateNetworkEntity and
// CL_RelinkStaticEntities for the entities the engine itself adds to the scene.
using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Math;
using VortexArena.Formats.Md3;
using VortexArena.Game.Client;
using VortexArena.Game.Loaders;
using VortexArena.Game.Loaders.Models;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Presentation;
using VortexArena.Legacy.Protocol;
using VortexArena.QuakeC;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Legacy;

public sealed partial class GodotLegacyPresentation
{
    // csprogs.h RF_* and protocol.h EF_*.
    private const int RfViewModel = 1, RfExternalModel = 2, RfDepthHack = 4, RfAdditive = 8, RfUseAxis = 16, RfFullBright = 256, RfNoShadow = 512;
    private const int EfNoDraw = 16, EfAdditive = 32, EfFullBright = 512, EfNoShadow = 4096, EfNoDepthTest = 8192, EfDoubleSided = 32768;

    // Proxy key spaces. The program's edicts are below MAX_EDICTS; the rest are made up here.
    private const int NetworkKeyBase = 0x10000, StaticKeyBase = 0x20000, OneOffKeyBase = 0x30000;

    // Bounds on what one frame of a stranger's program may ask of the renderer.
    private const int MaxProxies = 2048;
    private const int MaxOneOffsPerFrame = 512;
    private const int MaxModelBuildsPerFrame = 6;
    private const double ModelBuildBudgetSeconds = 0.008;
    private const int MaxDynamicLights = 32;         // DarkPlaces: MAX_DLIGHTS 256; a Forward+ frame affords far fewer
    private const int MaxPolygonsPerFrame = 256;
    private const int MaxPolygonVerticesPerFrame = 16384;
    private const int MaxStaticEntities = 1024;
    private const int MaxMaterialVariants = 512;
    private const int MaxBones = 256;

    // Render-state bits a proxy's materials are rebuilt for.
    private const int BitAdditive = 1, BitFullBright = 2, BitDoubleSided = 8;

    private sealed class Proxy
    {
        public Node3D? Node;
        public bool Built, Failed;
        // What the node was built for. A proxy whose entity has since changed to a model that is still being
        // read (Stale) goes on showing this one until the new one can be built.
        public string Model = "";
        public int Skin;
        public bool Stale;
        public Skeleton3D? Skeleton;
        public int[]? BoneParents;
        public Rid DirectSkelRid;
        public int[]? DirectBindBones;
        public Transform3D[]? DirectBindPoses;
        public Transform3D[]? DirectSkinPushed;
        public float[]? DirectSkinBuffer; // SkeletonBones.SetAll's
        public List<Skin>? OwnedDetachedSkins;
        public ModelAnimator? Animator;

        public void FreeDirectSkeleton()
        {
            if (DirectSkelRid.IsValid)
            {
                RenderingServer.FreeRid(DirectSkelRid);
                DirectSkelRid = default;
            }
            DirectBindBones = null;
            DirectBindPoses = null;
            DirectSkinPushed = null;
            if (OwnedDetachedSkins is not null)
            {
                for (int i = 0; i < OwnedDetachedSkins.Count; i++)
                    if (GodotObject.IsInstanceValid(OwnedDetachedSkins[i]))
                        OwnedDetachedSkins[i].Dispose();
                OwnedDetachedSkins.Clear();
            }
        }
        // A vertex-animated model the asset pipeline built (a skin other than the first): posed the same way.
        public VortexArena.Game.Loaders.Models.Md3Morph? Morph;
        // A Quake .mdl (its Morph is the field above; this adds the skin pictures) and a sprite drawn the
        // DarkPlaces way (oriented against the view each frame): GodotLegacyPresentation.Quake.cs.
        public VortexArena.Game.Loaders.Models.MdlModel? Mdl;
        public VortexArena.Game.Loaders.SpriteModel? Sprite;
        public bool SpriteQueued;
        public int LastFrame = int.MinValue;
        public readonly List<GeometryInstance3D> Geometry = new();
        public List<(MeshInstance3D Mesh, int Surface, Material? Original)>? Surfaces;
        public float Alpha = 1;
        public int Bits;
        public bool CastsShadow = true, ShadowOnly;
        public List<MeshInstance3D>? Meshes;
        public bool DepthHack, IsSubmodel;
        public NVec3 SubmodelMins, SubmodelMaxs;
        public int DepthHackAsserted;
        public (Color ColorMod, Color GlowMod, Color Shirt, Color Pants)? Tint;
        public int LastFrameB = int.MinValue;
        public float LastLerp = -1;
        // What the node was last told, so that a frame in which nothing about an entity changed (most
        // entities, most frames: items, torches, a player standing still) makes no call into the engine for it.
        public bool HasPlacement, Shown;
        public BoneMatrix Placement;
        /// <summary>The bone-local pose last handed to the skeleton, per bone (NaN before the first).</summary>
        public Transform3D[]? PoseLocals;
        /// <summary>Raw Quake-space bone transforms last processed, so unchanged poses skip conjugation + AffineInverse.</summary>
        public BoneMatrix[]? RawPose;
        public bool HasRawPose;
        // The visibility cull (PvsCulled): how far the model reaches from its origin (0 = not measured yet,
        // negative = too large to cull), and the last answer with what it was an answer about.
        public float CullRadius;
        public int CullStamp = -1;
        public NVec3 CullOrigin;
        public bool CullHidden;
        // The scene frame in which the entity stopped being submitted (see StealIdle).
        public long HiddenAt;
        // A Quake 1 format level (GodotLegacyPresentation.Q1.cs): the map this brush model is of, and the
        // light last sampled for a model that is lit from the lightmap under it.
        public Q1Level? Q1;
        public int Q1LightStamp = -1;
        public NVec3 Q1LightAt;
        public bool Q1LightSet;
        public Vector3 Q1Light;
    }

    private readonly Dictionary<int, Proxy> _proxies = new();
    private readonly Proxy?[] _edictProxies = new Proxy?[DpProtocol.MaxEdicts];

    private bool TryGetProxy(int key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Proxy? proxy)
    {
        if ((uint)key < (uint)_edictProxies.Length)
        {
            proxy = _edictProxies[key];
            return proxy is not null;
        }
        return _proxies.TryGetValue(key, out proxy);
    }

    private void SetProxy(int key, Proxy proxy)
    {
        if ((uint)key < (uint)_edictProxies.Length) _edictProxies[key] = proxy;
        else _proxies[key] = proxy;
    }

    private bool RemoveProxy(int key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Proxy? proxy)
    {
        if ((uint)key < (uint)_edictProxies.Length)
        {
            proxy = _edictProxies[key];
            _edictProxies[key] = null;
            return proxy is not null;
        }
        return _proxies.Remove(key, out proxy);
    }

    private sealed class PolyBatch
    {
        public string Texture = "";
        public int DrawFlags;
        public readonly List<Vector3> Positions = new();
        public readonly List<Vector2> Uvs = new();
        public readonly List<Color> Colors = new();
    }
    private readonly Dictionary<(string Texture, int DrawFlags), PolyBatch> _polyBatches = new();
    private readonly List<PolyBatch> _activePolyBatches = new();
    private bool _polygonsFlushed;
    // An entity not submitted for this many frames gives its node back. It was 180, which at 200 frames a second
    // is under a second: a door out of sight for a moment was built again when it came back (50-100 ms for a
    // map submodel), and every weapon model a few times a minute. A hidden node costs the renderer nothing.
    private readonly LegacySceneLedger _ledger = new() { Capacity = MaxProxies, ReleaseAfterFrames = 3600 };
    private readonly List<int> _hide = new(), _release = new();
    private readonly List<LegacyDynamicLight> _lights = new();
    private readonly List<(Proxy Proxy, BoneMatrix ViewLocalPlacement)> _deferredViewModels = new();
    private readonly List<OmniLight3D> _lightPool = new();
    private readonly List<EntityState> _staticEntities = new();
    private readonly Dictionary<(ulong Material, int Bits), Material> _materialVariants = new();
    private readonly Dictionary<(string Texture, int Flags), ShaderMaterial> _polygonMaterials = new();
    private readonly string?[] _lightStyles = new string?[DpProtocol.MaxLightStyles];
    private readonly LegacyRefdef _refdef = new();
    private ArrayMesh _polygonMesh = null!;
    private MeshInstance3D _polygonNode = null!;
    private Vector3[] _polyPosArr = Array.Empty<Vector3>();
    private Vector2[] _polyUvArr = Array.Empty<Vector2>();
    private Color[] _polyColArr = Array.Empty<Color>();
    private int _proxyNodes, _oneOffs, _buildsThisFrame, _polygonsThisFrame, _polygonVertices, _submittedThisFrame, _viewsThisFrame;
    private bool _mainRendered;
    private double _buildSecondsThisFrame;

    private void InitializeScene()
    {
        _polygonMesh = new ArrayMesh();
        _polygonNode = new MeshInstance3D { Name = "LegacyPolygons", Mesh = _polygonMesh, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Visible = false };
        _sceneRoot.AddChild(_polygonNode);
    }

    private static readonly bool s_debugEntities = !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("VORTEX_LEGACY_DUMP"));
    private readonly List<string> _debugEntities = new();

    private void BeginSceneFrame()
    {
        SyncVfsNegativeCaches();
        _debugEntities.Clear();
        // "Settled" is a run of frames in which every entity submitted already had its model - or was waiting
        // for one that is still being read and has been for longer than the screen is held for that.
        // (Counted once per level, from the first such wait: bots that respawn as other models one after
        // another would otherwise each start the wait again, to the full bound of the loading screen.)
        if (_readsWaiting > 0 && _readsWaitingSince == 0) _readsWaitingSince = System.Diagnostics.Stopwatch.GetTimestamp();
        bool heldForReads = _readsWaiting > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_readsWaitingSince).TotalSeconds < ReadGraceSeconds;
        _framesWithoutBuilds = _mainRendered && _buildsThisFrame == 0 && _buildsWaiting == 0 && !heldForReads ? _framesWithoutBuilds + 1 : 0;
        _readsWaiting = 0;
        _mainRendered = false;
        _viewsThisFrame = 0;
        _oneOffs = 0;
        _buildsThisFrame = 0;
        _buildsWaiting = 0;
        _buildSecondsThisFrame = 0;
        _submittedThisFrame = 0;
        _polygonsThisFrame = 0;
        _polygonVertices = 0;
        _lights.Clear();
        _deferredViewModels.Clear();
        _submittedWarpzones.Clear();
        _oneOffsOfModel.Clear();
        BeginQuakeFrame();
        CollectDeferredModels();
        if (_polygonMesh.GetSurfaceCount() > 0)
            _polygonMesh.ClearSurfaces();
        if (_polygonNode.Visible)
            _polygonNode.Visible = false;
        for (int i = 0; i < _activePolyBatches.Count; i++)
        {
            PolyBatch b = _activePolyBatches[i];
            b.Positions.Clear();
            b.Uvs.Clear();
            b.Colors.Clear();
        }
        _activePolyBatches.Clear();
        _polygonsFlushed = false;
        BeginStaticBatches();
        _ledger.BeginFrame();
        _idleFrame++;
        BeginCullFrame();
        _refdef.BeginFrame();
        _listenerOverridden = false;
    }

    private void EndSceneFrame()
    {
        // A frame in which the program never called renderscene (it faulted, or is between levels) leaves
        // the last scene standing rather than blanking it.
        if (!_mainRendered) return;
        LastSceneEntities = _submittedThisFrame;
        _ledger.Sweep(_hide, _release);
        foreach (int key in _hide)
            if (TryGetProxy(key, out Proxy? hidden) && hidden!.Node is { } node)
            {
                if (hidden.Shown)
                {
                    hidden.Shown = false;
                    node.Visible = false;
                }
                NoteIdle(key, hidden);
            }
        foreach (int key in _release) RetireProxy(key);
    }

    // ---- a node whose entity is no longer submitted, lent to the next entity of that model ---------------
    //
    // An entity that is not submitted keeps its node for ReleaseAfterFrames (some thirteen seconds) in case it
    // comes back: a door out of sight, a player behind a wall. But Xonotic's program spawns a fresh entity for
    // every muzzle flash, casing and gib, shows it for a few frames and removes it - each got a node built for
    // it (2 to 4 ms for uziflash.md3, 3 to 19 for a gib or a weapon) while the nodes of the ones before it sat
    // hidden waiting out their thirteen seconds: a dozen builds in every fire fight, each a long frame. So when
    // a node is wanted and none is spare, the node of an entity of the same model and skin that has not been
    // submitted for IdleStealFrames is taken (through the spare-node pool, so its state is applied as a
    // difference as always). Should that entity come back after all, it takes a node the same way.
    private const int IdleStealFrames = 45;
    private readonly Dictionary<(string Model, int Skin), Queue<(int Key, long HiddenAt)>> _idle = new();
    private long _idleFrame;

    /// <summary>Nodes taken from an entity that had stopped being submitted, instead of being built.</summary>
    public long IdleNodesTaken { get; private set; }

    private void NoteIdle(int key, Proxy proxy)
    {
        if (!proxy.Built || proxy.Failed || proxy.IsSubmodel || proxy.Node is null || proxy.Model.Length == 0) return;
        proxy.HiddenAt = _idleFrame;
        if (!_idle.TryGetValue((proxy.Model, proxy.Skin), out Queue<(int, long)>? queue))
        {
            if (_idle.Count >= 1024) return;
            queue = new Queue<(int, long)>();
            _idle[(proxy.Model, proxy.Skin)] = queue;
        }
        if (queue.Count < 256) queue.Enqueue((key, _idleFrame));
    }

    // Moves one long-unsubmitted node of that model and skin into the spare pool, if there is one.
    private void StealIdle(string model, int skin)
    {
        if (!_idle.TryGetValue((model, skin), out Queue<(int Key, long HiddenAt)>? queue)) return;
        while (queue.Count > 0)
        {
            (int key, long hiddenAt) = queue.Peek();
            if (_idleFrame - hiddenAt < IdleStealFrames) return;   // the oldest is too fresh, so are the rest
            queue.Dequeue();
            // Submitted again since (and perhaps hidden again: that is a later entry), rebuilt, or gone.
            if (!TryGetProxy(key, out Proxy? idle) || idle!.HiddenAt != hiddenAt || idle.Shown || !idle.Built || idle.Stale || idle.Node is null
                || _ledger.IsCurrent(key) || idle.Skin != skin || !string.Equals(idle.Model, model, StringComparison.Ordinal)) continue;
            _ledger.Release(key);
            RetireProxy(key);
            if (HasPooled(model, skin))
            {
                IdleNodesTaken++;
                return;
            }
        }
    }

    // ---- nodes kept for the next entity that shows the same model ---------------------------------------
    //
    // Xonotic's client program shows most short-lived things (a muzzle flash, a shell casing, a gib, the
    // weapon in the selection strip) by reusing a few edicts, each for a different model every time. Every
    // change threw the node away and built another: 3 to 20 ms for uziflash.md3, several times a second in a
    // fight, and 15 to 60 ms for a gib. A node that an entity has finished with is kept instead, hidden, with
    // everything this class last told it (so the next entity's state is applied as a difference, as always),
    // and handed to the next entity that shows that model and skin. Bounded per model and in all.
    private const int MaxPooledPerModel = 12, MaxPooled = 384;
    private readonly Dictionary<(string Model, int Skin), Stack<Proxy>> _pool = new();
    private int _pooled;

    /// <summary>Nodes waiting for another entity of their model, and how many builds they have saved.</summary>
    public int PooledNodes => _pooled;
    public long PoolHits { get; private set; }

    private bool HasPooled(string model, int skin) => _pool.TryGetValue((model, skin), out Stack<Proxy>? stack) && stack.Count > 0;

    private Proxy? TakePooled(string model, int skin)
    {
        if (_pooled == 0 || !_pool.TryGetValue((model, skin), out Stack<Proxy>? stack)) return null;
        while (stack.Count > 0)
        {
            Proxy proxy = stack.Pop();
            _pooled--;
            if (proxy.Node is not { } node || !GodotObject.IsInstanceValid(node))
            {
                _proxyNodes--;
                continue;
            }
            PoolHits++;
            return proxy;
        }
        return null;
    }

    // The proxy of a key whose entity is gone or shows something else now: kept for reuse if there is room.
    private void RetireProxy(int key)
    {
        if (!TryGetProxy(key, out Proxy? proxy) || proxy!.Node is not { } node || !GodotObject.IsInstanceValid(node)
            || proxy.IsSubmodel || proxy.Failed || proxy.Model.Length == 0 || _pooled >= MaxPooled)
        {
            FreeProxy(key);
            return;
        }
        if (!_pool.TryGetValue((proxy.Model, proxy.Skin), out Stack<Proxy>? stack))
        {
            stack = new Stack<Proxy>();
            _pool[(proxy.Model, proxy.Skin)] = stack;
        }
        if (stack.Count >= MaxPooledPerModel)
        {
            FreeProxy(key);
            return;
        }
        RemoveProxy(key, out _);
        if (proxy.Shown)
        {
            proxy.Shown = false;
            node.Visible = false;
        }
        proxy.Stale = false;
        proxy.HasRawPose = false;
        proxy.HasPlacement = false;
        proxy.CullStamp = -1;
        proxy.Q1LightStamp = -1;
        stack.Push(proxy);
        _pooled++;
    }

    private void FreePool()
    {
        foreach (Stack<Proxy> stack in _pool.Values)
            foreach (Proxy proxy in stack)
            {
                proxy.FreeDirectSkeleton();
                if (proxy.Node is { } node && GodotObject.IsInstanceValid(node)) node.QueueFree();
            }
        _pool.Clear();
        _pooled = 0;
    }

    private void FreeProxy(int key)
    {
        if (!RemoveProxy(key, out Proxy? proxy)) return;
        proxy!.FreeDirectSkeleton();
        if (proxy.Node is { } node && GodotObject.IsInstanceValid(node))
        {
            node.QueueFree();
            _proxyNodes--;
        }
    }

    private void ReleaseAllProxies()
    {
        _ledger.Clear(_release);
        foreach (int key in _release) FreeProxy(key);
        // Anything the ledger did not know (it should know all of them).
        for (int i = 0; i < _edictProxies.Length; i++)
            if (_edictProxies[i] is not null) FreeProxy(i);
        foreach (int key in new List<int>(_proxies.Keys)) FreeProxy(key);
        FreePool();
        _proxyNodes = 0;
        // The variants hold duplicates of the level's materials; a new level makes its own.
        _materialVariants.Clear();
        _oneOffKeys.Clear();
        _idle.Clear();
        ReleaseStaticBatches();
        ClearQuakeState();
    }

    // ---- ILegacyScene ---------------------------------------------------------------------------------

    // Only the first view of a frame is drawn (see RenderScene); what is submitted for a later one is counted.
    private bool Collecting => !_mainRendered;

    void ILegacyScene.ClearScene()
    {
        View.Reset();
        if (!Collecting) return;
        _lights.Clear();
        _deferredViewModels.Clear();
        _submittedWarpzones.Clear();
    }

    /// <summary>
    /// CSQC_RelinkAllEntities: the engine's own entities. The world is drawn by RenderScene when
    /// VF_DRAWWORLD says so; static entities always; the server's networked (non-CSQC) entities with
    /// ENTMASK_ENGINE. Beams and engine-side effect entities are the particle system's business, and
    /// the engine's own view model (ENTMASK_ENGINEVIEWMODELS) does not exist: Xonotic draws its own.
    /// </summary>
    void ILegacyScene.AddEngineEntities(int drawMask)
    {
        long began = SceneProfile is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        AddEngineEntitiesCore(drawMask);
        DpCalcViewUnderwater();   // "update view blend": V_CalcViewBlend
        Lap(SceneProfile, 0, began);
    }

    private void AddEngineEntitiesCore(int drawMask)
    {
        if (!Collecting || _state is not { } state) return;

        for (int i = 0; i < _staticEntities.Count; i++)
            SubmitNetworkState(StaticKeyBase + i, _staticEntities[i], state);
        SubmitSpriteEffects();

        if ((drawMask & 1) == 0 || state.NetworkEntities is not { } table) return;
        int count = Math.Min(table.Count, DpProtocol.MaxEdicts);
        for (int number = 1; number < count; number++)
        {
            ref readonly EntityState entity = ref table.Current(number);
            if (!entity.IsActive || entity.ModelIndex == 0) continue;
            // The view entity is RENDER_EXTERIORMODEL: seen in mirrors and shadows, not through its own eyes.
            if (number == state.ViewEntity) continue;
            SubmitNetworkState(NetworkKeyBase + number, entity, state);
        }
    }

    // CL_UpdateNetworkEntity: interpolates networked entities' origin and angles between the last two
    // server states (unless static or cl_nolerp), blends animation, adds model effects, and updates
    // EF_ROTATE spin and particle trails (UpdateNetworkEntity, GodotLegacyPresentation.Quake.cs).
    private void SubmitNetworkState(int key, in EntityState entity, CsqcClientState state)
    {
        if (s_noEntities) return;
        if (state.ModelNameForIndex(entity.ModelIndex) is not { Length: > 0 } model) return;
        bool submodel = model[0] == '*';
        bool isStatic = key >= StaticKeyBase && key < OneOffKeyBase;
        LegacyModel? info = submodel ? null : ModelData.Load(model);

        QcVector origin, angles;
        int snapGeneration = 0;
        if (isStatic)
        {
            origin = new QcVector(entity.Origin.X, entity.Origin.Y, entity.Origin.Z);
            angles = new QcVector(entity.Angles.X, entity.Angles.Y, entity.Angles.Z);
        }
        else
        {
            int entityNumber = key - NetworkKeyBase;
            state.GetNetworkEntityPose(entityNumber, out NVec3 interpOrigin, out NVec3 interpAngles);
            origin = new QcVector(interpOrigin.X, interpOrigin.Y, interpOrigin.Z);
            angles = new QcVector(interpAngles.X, interpAngles.Y, interpAngles.Z);
            snapGeneration = state.NetworkEntities?.SnapGeneration(entityNumber) ?? 0;
        }
        float scale = entity.Scale / 16f;
        if (!(scale > 0)) scale = 1;
        if (info?.Kind == LegacyModelKind.Alias) angles.X = -angles.X;   // CL_GetPitchSign
        // The trail is left whether or not the entity is drawn (EF_NODRAW is tested after it, as in the C).
        int effects = UpdateNetworkEntity(key, entity, info, isStatic, snapGeneration, ref origin, ref angles, out NetEntity net);
        if ((effects & EfNoDraw) != 0) return;
        _submittedThisFrame++;
        if (submodel) SubmodelSubmissions++;
        QcCoreBuiltins.AngleVectors(angles, out QcVector forward, out QcVector right, out QcVector up);
        BoneMatrix placement = new(N(forward) * scale, N(right) * -scale, N(up) * scale, N(origin));

        QcVector netColorMod = new(entity.ColorMod0 / 32f, entity.ColorMod1 / 32f, entity.ColorMod2 / 32f);
        QcVector netGlowMod = new(entity.GlowMod0 / 32f, entity.GlowMod1 / 32f, entity.GlowMod2 / 32f);
        if (!submodel && TrySubmitStaticBatch(key, model, entity.Skin, placement, scale, entity.Alpha / 255f,
            effects, 0, entity.Colormap, netColorMod, netGlowMod))
            return;

        if (Touch(key, model, entity.Skin) is not { Node: { } } proxy) return;
        if (s_debugEntities && _debugEntities.Count < 300)
            _debugEntities.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"net {key - NetworkKeyBase,4} {model} ef {entity.Effects}->{effects} a {entity.Alpha} skin {entity.Skin} fr {entity.Frame} org {origin.X:0.#} {origin.Y:0.#} {origin.Z:0.#} ang {angles.X:0.#} {angles.Y:0.#} {angles.Z:0.#} meshes {proxy.Geometry.Count}{Q1DebugSubmodel(proxy)}"));
        if ((effects & EfNoDepthTest) == 0 && PvsCulled(proxy, placement.Origin, scale, placement)) return;
        if (!PlaceProxy(proxy, placement)) return;
        if (_levelQ1 is not null) ApplyQ1ModelLight(proxy, placement.Origin);
        if (proxy.Q1 is not null) ApplyQ1Frame(proxy, entity.Frame);
        QcVector colorMod = new(entity.ColorMod0 / 32f, entity.ColorMod1 / 32f, entity.ColorMod2 / 32f);
        if (proxy.Sprite is not null)
        {
            // A sprite's alpha, colour and blending are its own material's (SubmitSprite).
            ApplyRenderState(proxy, entity.Alpha > 0 ? 1f : 0f, (effects & ~EfAdditive) | EfNoShadow, 0);
            ApplyNetworkPose(proxy, net, info);
            SubmitSprite(proxy, entity.Alpha / 255f, effects, 0, colorMod);
            return;
        }
        ApplyRenderState(proxy, entity.Alpha / 255f, effects, 0);
        // EntityState colormod / glowmod are bytes at 32 = 1.0 (protocol.h); zero-length means "not set".
        ApplyTint(proxy, entity.Colormap, colorMod,
            new QcVector(entity.GlowMod0 / 32f, entity.GlowMod1 / 32f, entity.GlowMod2 / 32f));
        UpdateMdlSkin(proxy, ClientTime - net.ShaderTime);
        ApplyNetworkPose(proxy, net, info);
    }

    /// <summary>
    /// CSQC_AddRenderEdict. The entity's placement is CL_GetTagMatrix on itself - its own origin, angles
    /// (pitch negated for an alias model) and scale, or its v_forward/v_right/v_up axes with RF_USEAXIS,
    /// carried through any chain of tag attachments, and relative to the view with RF_VIEWMODEL - which
    /// <see cref="FormatLegacyModels.TagMatrix"/> already computes from the same fields.
    /// </summary>
    /// <summary>Developer aid (VORTEX_LEGACY_QCPROFILE): where the time of submitting entities goes, in
    /// Stopwatch ticks - 0 engine entities, 1 placement (tag matrix), 2 proxy lookup and builds, 3 transform,
    /// 4 render state, 5 tint, 6 pose. Null: not measured.</summary>
    public long[]? SceneProfile { get; set; }

    bool ILegacyScene.AddEntity(in LegacyRenderEntity entity)
    {
        if (SceneProfile is not { } profile) return AddEntityCore(entity, null);
        return AddEntityCore(entity, profile);
    }

    void ILegacyScene.ReleaseEdict(int edict)
    {
        if (edict <= 0 || edict >= DpProtocol.MaxEdicts) return;
        _ledger.Release(edict);
        RetireProxy(edict);
        ReleaseEdictBatchCache(edict);
    }

    private static string s_lapModel = "";

    private static long Lap(long[]? profile, int slot, long since)
    {
        if (profile is null) return 0;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        profile[slot] += now - since;
        // One step of one entity that took a millisecond: named in the perf log (what a slow addentities was).
        if (now - since > System.Diagnostics.Stopwatch.Frequency / 1000)
            LegacyPerfLog.Event(slot switch { 0 => "entity step: engine entities", 1 => "entity step: placement", 2 => "entity step: proxy/build", 3 => "entity step: transform", 4 => "entity step: render state", 5 => "entity step: tint", _ => "entity step: pose" } + " " + s_lapModel, since);
        return now;
    }

    // ---- entities the level's visibility data proves cannot be seen -------------------------------------
    //
    // (perf 2026-11-19) R_View_UpdateEntityVisible: DarkPlaces does not draw an entity whose box touches no
    // leaf visible from the view ("BoxTouchingVisibleLeafs"). Legacy mode drew - and before that, moved,
    // posed and tinted - every entity the program or the server submitted, wherever it was. Xonotic's
    // program submits every pickup of the level on every frame and bobs and turns each one, so on a stock
    // map some sixty node transforms a frame were sent to the engine for things behind walls: a tenth of
    // the main thread's time in a sampled replay, before the renderer's share of drawing those the frustum
    // did not happen to exclude. An entity that fails the test is hidden and nothing else is done for it;
    // the frame it passes again it is placed and shown by the same code as always.
    //
    // Conservative on purpose (hiding something visible is far worse than drawing something hidden):
    //  - the view is the one the last frame was drawn from OR where the view stands when the entity is
    //    submitted - whichever sees it. The program usually sets the view before it submits, but need not;
    //  - the box is the model's own reach around the origin, padded; a model that reaches further than
    //    MaxCullRadius, a map submodel, a view model and anything drawn over the depth buffer are never culled;
    //  - no visibility data, or a view outside the level: everything is drawn.
    // r_pvs_cull_entities 0 (the native game's switch for the same cull) turns it off.

    private const float CullPadding = 32f, MaxCullRadius = 1024f;
    private bool _cullOn;
    private int _cullStamp, _cullPrevCluster = -1, _cullNowCluster = -1, _cullStampPrev = int.MinValue, _cullStampNow = int.MinValue;
    private bool _cullNowKnown;
    private VortexArena.Formats.Bsp.BspPvs? _cullPvs;

    /// <summary>Entities hidden by the visibility cull in the frame being built (for the status line).</summary>
    public int CulledThisFrame { get; private set; }

    private void BeginCullFrame()
    {
        CulledThisFrame = 0;
        _cullNowKnown = false;
        _cullPvs = DpPvs() is { HasVis: true } pvs ? pvs : null;
        _cullOn = _cullPvs is not null && !s_noCull && VortexArena.Game.Menu.MenuState.Cvars is { } cvars
            && (string.IsNullOrWhiteSpace(cvars.GetString("r_pvs_cull_entities")) || cvars.GetFloat("r_pvs_cull_entities") != 0f);
    }

    private static readonly bool s_noCull = System.Environment.GetEnvironmentVariable("VORTEX_LEGACY_NOCULL") == "1";

    /// <summary>RenderScene fixed the frame's view: the cluster the next frame's entities are tested from.</summary>
    private void NoteCullView(QcVector origin)
    {
        if (_cullPvs is { } pvs && Finite(origin)) _cullPrevCluster = pvs.LeafCluster(pvs.FindLeaf(N(origin)));
        else _cullPrevCluster = -1;
    }

    /// <summary>True when <paramref name="proxy"/> at <paramref name="origin"/> cannot be seen, in which case it
    /// has been hidden and the caller does nothing more for it this frame.</summary>
    private bool PvsCulled(Proxy proxy, NVec3 origin, float scale, in BoneMatrix placement = default)
    {
        // [T81] A director's camera is not where the program's view is, and the entities are added before its pose is
        // known: no culling from the wrong room while one drives (the recording holds only what the recorded player's
        // PVS let through anyway).
        if (!_cullOn || !VortexArena.Legacy.Replay.LegacyCameraView.CullsFromProgramView(CameraDriven) || proxy.Node is not { } node || _cullPvs is not { } pvs) return ClearCull(proxy);
        if (!Finite(origin)) return ClearCull(proxy);
        if (!proxy.IsSubmodel)
        {
            if (proxy.CullRadius == 0) proxy.CullRadius = MeasureCullRadius(proxy);
            if (proxy.CullRadius < 0) return ClearCull(proxy);
        }
        if (!_cullNowKnown)
        {
            _cullNowKnown = true;
            _cullNowCluster = Finite(View.Origin) ? pvs.LeafCluster(pvs.FindLeaf(N(View.Origin))) : -1;
            if (_cullNowCluster != _cullStampNow || _cullPrevCluster != _cullStampPrev)
            {
                _cullStampNow = _cullNowCluster;
                _cullStampPrev = _cullPrevCluster;
                _cullStamp++;
            }
        }
        // A view outside the level (a spectator in a wall) sees everything.
        if (_cullNowCluster < 0 || _cullPrevCluster < 0) return ClearCull(proxy);

        // The last answer stands while neither view has changed cluster and the entity is still inside the
        // padding of the box that was tested: that box contains the box asked about now.
        bool hidden;
        if (proxy.CullStamp == _cullStamp && NVec3.DistanceSquared(proxy.CullOrigin, origin) < CullPadding * CullPadding)
            hidden = proxy.CullHidden;
        else
        {
            NVec3 boxMin, boxMax;
            if (proxy.IsSubmodel)
            {
                NVec3 pad = new(CullPadding * 2f);
                NVec3 lo = proxy.SubmodelMins, hi = proxy.SubmodelMaxs;
                bool unrotated = MathF.Abs(placement.Fwd.X - 1f) < 1e-3f && MathF.Abs(placement.Left.Y - 1f) < 1e-3f && MathF.Abs(placement.Up.Z - 1f) < 1e-3f;
                if (unrotated || (placement.Fwd == default && placement.Left == default && placement.Up == default))
                {
                    boxMin = origin + lo - pad;
                    boxMax = origin + hi + pad;
                }
                else
                {
                    NVec3 c = (lo + hi) * 0.5f;
                    float rad = (hi - c).Length() * MathF.Max(1f, scale) + CullPadding * 2f;
                    NVec3 wc = origin + placement.Fwd * c.X + placement.Left * c.Y + placement.Up * c.Z;
                    NVec3 rv = new(rad);
                    boxMin = wc - rv;
                    boxMax = wc + rv;
                }
            }
            else
            {
                float reach = proxy.CullRadius * MathF.Max(1f, scale) + CullPadding * 2f;
                NVec3 box = new(reach, reach, reach);
                boxMin = origin - box;
                boxMax = origin + box;
            }
            hidden = !pvs.BoxAnyClusterVisibleFrom(_cullNowCluster, boxMin, boxMax)
                && (_cullPrevCluster == _cullNowCluster || !pvs.BoxAnyClusterVisibleFrom(_cullPrevCluster, boxMin, boxMax))
                && !_exitClusters.Sees(pvs, boxMin, boxMax);
            proxy.CullStamp = _cullStamp;
            proxy.CullOrigin = origin;
            proxy.CullHidden = hidden;
        }
        if (!hidden) return false;
        CulledThisFrame++;
        if (proxy.Shown)
        {
            proxy.Shown = false;
            node.Visible = false;
        }
        return true;
    }

    private static bool ClearCull(Proxy proxy)
    {
        proxy.CullStamp = -1;
        return false;
    }

    // How far a model's meshes reach from its origin, generously: for each mesh the farthest its box can be.
    // Negative for a model too large to cull by a box around its origin.
    private static float MeasureCullRadius(Proxy proxy)
    {
        float reach = 0;
        foreach (GeometryInstance3D geometry in proxy.Geometry)
        {
            if (!GodotObject.IsInstanceValid(geometry)) continue;
            Aabb box = geometry.GetAabb();
            reach = MathF.Max(reach, geometry.Position.Length() + box.Position.Length() + box.Size.Length());
        }
        // A model with no mesh yet (still loading) is measured again when it has one.
        if (proxy.Geometry.Count == 0) return 0;
        // An animated model moves outside the box of its first frame: half as much again.
        reach = MathF.Max(64f, reach * 1.5f);
        return reach > MaxCullRadius ? -1 : reach;
    }

    private bool AddEntityCore(in LegacyRenderEntity entity, long[]? profile)
    {
        long lap = profile is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        if (string.IsNullOrEmpty(entity.Model)) return false;
        if (!Collecting) return true;
        if (s_noEntities) return true;
        _submittedThisFrame++;
        string model = entity.Model;
        if (profile is not null) s_lapModel = model;
        if (model[0] == '*')
        {
            SubmodelSubmissions++;
            if (entity.CameraTransform != 0) RecordWarpzoneSubmission(in entity);
        }
        if (model == "null") return false;

        int key;
        if (entity.Edict > 0 && entity.Edict < DpProtocol.MaxEdicts) key = entity.Edict;
        else
        {
            if (_oneOffs >= MaxOneOffsPerFrame) return false;
            _oneOffs++;
            key = OneOffKey(model, entity.Skin);
        }

        BoneMatrix placement;
        bool hasGodotTransform = false;
        Transform3D cachedGodotTransform = default;
        float entScale = entity.Scale == 0 ? 1f : entity.Scale;
        int tagEdict = entity.SourceEdict > 0 ? entity.SourceEdict : entity.Edict;
        bool deferViewModel = false;
        if (tagEdict > 0 && tagEdict < DpProtocol.MaxEdicts
            && (entity.TagEntity != 0 || (entity.RenderFlags & RfViewModel) != 0)
            && ModelData.TagMatrix(tagEdict, 0, out BoneMatrix matrix, out bool chainViewModel, applyViewTransform: false) == 0)
        {
            placement = matrix;
            deferViewModel = chainViewModel;
        }
        else if ((entity.RenderFlags & RfUseAxis) != 0)
        {
            deferViewModel = (entity.RenderFlags & RfViewModel) != 0;
            placement = new BoneMatrix(
                N(entity.AxisForward) * entScale,
                N(entity.AxisRight) * -entScale,
                N(entity.AxisUp) * entScale,
                N(entity.Origin));
        }
        else if ((uint)key < (uint)_edictPlacementCache.Length)
        {
            deferViewModel = (entity.RenderFlags & RfViewModel) != 0;
            ref EdictPlacementCache cached = ref _edictPlacementCache[key];
            if (ReferenceEquals(cached.Model, model)
                && cached.Origin.X == entity.Origin.X && cached.Origin.Y == entity.Origin.Y && cached.Origin.Z == entity.Origin.Z
                && cached.Angles.X == entity.Angles.X && cached.Angles.Y == entity.Angles.Y && cached.Angles.Z == entity.Angles.Z
                && cached.Scale == entScale)
            {
                placement = cached.Placement;
                cachedGodotTransform = cached.GodotTransform;
                hasGodotTransform = true;
            }
            else
            {
                bool isAlias = ReferenceEquals(cached.Model, model)
                    ? cached.IsAlias
                    : ModelData.KindOf(model) == LegacyModelKind.Alias;
                QcVector angles = entity.Angles;
                if (isAlias) angles.X = -angles.X;
                var em = VortexArena.Engine.Collision.EntityMatrix.FromQuakeEntity(N(entity.Origin), new NVec3(angles.X, angles.Y, angles.Z));
                placement = new BoneMatrix(
                    new NVec3(em.M00, em.M10, em.M20) * entScale,
                    new NVec3(em.M01, em.M11, em.M21) * entScale,
                    new NVec3(em.M02, em.M12, em.M22) * entScale,
                    new NVec3(em.M03, em.M13, em.M23));
                cachedGodotTransform = IqmBuilder.ConjugateQuakeWorldToGodot(ToTransform(placement));
                hasGodotTransform = true;
                cached.Model = model;
                cached.Origin = entity.Origin;
                cached.Angles = entity.Angles;
                cached.Scale = entScale;
                cached.IsAlias = isAlias;
                cached.Placement = placement;
                cached.GodotTransform = cachedGodotTransform;
            }
        }
        else
        {
            deferViewModel = (entity.RenderFlags & RfViewModel) != 0;
            QcVector angles = entity.Angles;
            if (ModelData.KindOf(model) == LegacyModelKind.Alias) angles.X = -angles.X;
            QcCoreBuiltins.AngleVectors(angles, out QcVector forward, out QcVector right, out QcVector up);
            placement = new BoneMatrix(N(forward) * entScale, N(right) * -entScale, N(up) * entScale, N(entity.Origin));
        }

        lap = Lap(profile, 1, lap);
        float batchAlpha = entity.Alpha == 0 ? 1f : entity.Alpha;
        if (!deferViewModel && TrySubmitStaticBatch(key, model, entity.Skin, placement,
            entScale, batchAlpha, entity.Effects, entity.RenderFlags,
            entity.ColorMap, entity.ColorMod, entity.GlowMod,
            hasGodotTransform, cachedGodotTransform))
        {
            Lap(profile, 2, lap);
            return true;
        }
        if (Touch(key, model, entity.Skin) is not { } proxy) return false;
        lap = Lap(profile, 2, lap);
        if (s_debugEntities && _debugEntities.Count < 300)
            _debugEntities.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"ent {entity.Edict,4} {model} rf {entity.RenderFlags} ef {entity.Effects} a {entity.Alpha:0.##} sc {entity.Scale:0.##} cm {entity.ColorMap} skin {entity.Skin} fr {entity.Frame:0} tag {entity.TagEntity}/{entity.TagIndex} org {entity.Origin.X:0.#} {entity.Origin.Y:0.#} {entity.Origin.Z:0.#} ang {entity.Angles.X:0.#} {entity.Angles.Y:0.#} {entity.Angles.Z:0.#} -> at {placement.Origin.X:0.#} {placement.Origin.Y:0.#} {placement.Origin.Z:0.#} |fwd| {placement.Fwd.Length():0.###} colormod {entity.ColorMod.X:0.##} {entity.ColorMod.Y:0.##} {entity.ColorMod.Z:0.##} glow {entity.GlowMod.X:0.##} {entity.GlowMod.Y:0.##} {entity.GlowMod.Z:0.##} node {(proxy.Node is null ? "none" : "ok")} failed {proxy.Failed}"));
        if (proxy.Node is null) return !proxy.Failed;
        // Only an entity with a number of its own, drawn into the depth buffer like the level: a one-off
        // (a flash, a model in a HUD panel's own little view) and a view model are not in the level's space.
        if (!deferViewModel && key < DpProtocol.MaxEdicts && (entity.RenderFlags & (RfViewModel | RfDepthHack)) == 0 && (entity.Effects & EfNoDepthTest) == 0
            && PvsCulled(proxy, placement.Origin, entity.Scale, placement))
            return true;
        if (deferViewModel)
            _deferredViewModels.Add((proxy, placement));
        else if (!PlaceProxy(proxy, placement))
            return true;
        lap = Lap(profile, 3, lap);

        // "entrender->effects |= entrender->model->effects": what a Quake .mdl's header asks for (full
        // bright, no shadow ...). Trails and EF_ROTATE are the engine's for NETWORK entities only; an entity
        // the program draws gets neither from DarkPlaces (the program does its own).
        int effects = entity.Effects;
        if (proxy.Mdl is { } mdl) effects |= unchecked((int)mdl.Data.Effects);
        // "if (!entrender->alpha) entrender->alpha = 1"
        float alpha = entity.Alpha == 0 ? 1 : entity.Alpha;
        if (proxy.Sprite is not null)
        {
            ApplyRenderState(proxy, alpha > 0 ? 1f : 0f, (effects & ~EfAdditive) | EfNoShadow, entity.RenderFlags & ~RfAdditive);
            if (!proxy.Stale && !s_noPose) ApplyPose(proxy, entity);
            SubmitSprite(proxy, alpha, effects, entity.RenderFlags, entity.ColorMod);
            return true;
        }
        ApplyRenderState(proxy, alpha, effects, entity.RenderFlags);
        if (!deferViewModel && _levelQ1 is not null) ApplyQ1ModelLight(proxy, placement.Origin);
        if (proxy.Q1 is not null) ApplyQ1Frame(proxy, (int)entity.Frame);
        lap = Lap(profile, 4, lap);
        ApplyTint(proxy, entity.ColorMap, entity.ColorMod, entity.GlowMod);
        // "hack for csprogs.dat files that do not set shadertime, leaves the value at entity spawn time"
        if (proxy.Mdl is not null) UpdateMdlSkin(proxy, ClientTime - entity.ShaderTime);
        lap = Lap(profile, 5, lap);
        if (!proxy.Stale && !s_noPose) ApplyPose(proxy, entity);
        Lap(profile, 6, lap);
        return true;
    }

    // An entity submitted with addentity has no number of its own (a muzzle flash, a casing, the weapon in the
    // HUD's selection strip). Numbering them in the order they came made the n-th one of a frame share a proxy
    // with whatever was n-th in the frame before - another model as often as not, so the node was thrown away
    // and built again, a millisecond or two each time, all through a fight. They are numbered per model
    // instead: the first shotgun flash of a frame is the first shotgun flash of the last one.
    private readonly Dictionary<(string Model, int Skin, int Nth), int> _oneOffKeys = new();
    private readonly Dictionary<string, int> _oneOffsOfModel = new(StringComparer.Ordinal);
    private const int MaxOneOffKeys = 4096;

    private int OneOffKey(string model, int skin)
    {
        _oneOffsOfModel.TryGetValue(model, out int nth);
        _oneOffsOfModel[model] = nth + 1;
        (string, int, int) which = (model, skin, nth);
        if (_oneOffKeys.TryGetValue(which, out int key)) return key;
        // Past the bound the old numbering takes over for the rest: correct, only not stable.
        if (_oneOffKeys.Count >= MaxOneOffKeys) return OneOffKeyBase + MaxOneOffKeys + _oneOffs;
        key = OneOffKeyBase + _oneOffKeys.Count;
        _oneOffKeys[which] = key;
        return key;
    }

    // The proxy for a submission: built on first sight, rebuilt when its model or skin changes. At most a
    // few models are built per frame, so a level's first frames spread the loading instead of stalling on it.
    private Proxy? Touch(int key, string model, int skin)
    {
        LegacySceneLedger.TouchResult result = _ledger.Touch(key, model, skin);
        if (result == LegacySceneLedger.TouchResult.Refused) return null;
        if (!TryGetProxy(key, out Proxy? proxy))
        {
            proxy = new Proxy();
            SetProxy(key, proxy);
        }
        // One build always; more only while the frame has spent little on them. A level's first frames have
        // seventy models to build, and six a frame made each of those frames take half a second.
        // Under the loading screen nobody is watching the frame rate: the first frames' entities all get their
        // models at once. And while the models built ahead are still parked in the pipeline pass, nothing is
        // built at all - a few frames later each entity takes its model from there for nothing.
        bool budget = !_warmPending
            && (Loading ? _buildSecondsThisFrame < LoadingBuildBudgetSeconds
                        : _buildsThisFrame < MaxModelBuildsPerFrame && (_buildsThisFrame == 0 || _buildSecondsThisFrame < ModelBuildBudgetSeconds));
        if (proxy.Built && (proxy.Skin != skin || !string.Equals(proxy.Model, model, StringComparison.Ordinal)))
        {
            // The entity shows another model now. Only keep the old node on screen while loading if the new
            // path is the same model (skin change) or another LOD of the same model — never keep showing an
            // unrelated entity's model across an edict swap or model replacement.
            if (proxy.Node is not null
                && IsDeferredModel(model) && IsDeferredModel(proxy.Model)
                && LegacySceneLedger.IsSameModelLodVariant(proxy.Model, model))
            {
                if (!ModelAvailable(model))
                {
                    proxy.Stale = true;
                    return proxy;
                }
                if (!budget && !HasPooled(model, skin))
                {
                    proxy.Stale = true;
                    _buildsWaiting++;
                    return proxy;
                }
            }
            RetireProxy(key);
            proxy = new Proxy();
            SetProxy(key, proxy);
        }
        else if (proxy.Stale) proxy.Stale = false;   // it went back to the model it still shows
        if (proxy.Built || proxy.Failed) return proxy;
        // A node of this model that an earlier entity has finished with (a muzzle flash, a gib, a casing, a
        // player's other level of detail): taken back as it is, for nothing.
        if (!HasPooled(model, skin)) StealIdle(model, skin);
        if (TakePooled(model, skin) is { } pooled)
        {
            SetProxy(key, pooled);
            return pooled;
        }
        // Being read on a worker thread: nothing to draw for it yet, and no stall either.
        if (!ModelAvailable(model)) return proxy;
        if (budget)
        {
            _buildsThisFrame++;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            bool ahead = Build(proxy, model, skin);
            LegacyPerfLog.Event(ahead ? "model (built ahead) " + model : "model " + model, started);
            _buildSecondsThisFrame += System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
        }
        else _buildsWaiting++;
        return proxy;
    }

    private const double LoadingBuildBudgetSeconds = 0.1;
    private int _buildsWaiting;

    // True if the model's node had been built ahead (EndLevelLoad) and was only taken out of the pool here.
    private bool Build(Proxy proxy, string model, int skin)
    {
        proxy.Built = true;
        proxy.Model = model;
        proxy.Skin = skin;
        if (model[0] == '*')
        {
            BuildSubmodel(proxy, model);
            return false;
        }
        bool ahead = true;
        Node3D? node = TakePrebuilt(model, skin, out ModelAnimator? animator);
        if (node is null)
        {
            ahead = false;
            long step0 = LegacyPerfLog.Stamp();
            node = CreateModelNode(model, skin, out animator);
            if (LegacyPerfLog.Enabled && System.Diagnostics.Stopwatch.GetElapsedTime(step0).TotalMilliseconds >= 2) LegacyPerfLog.Event("model step: node " + model, step0);
        }
        if (node is null)
        {
            proxy.Failed = true;
            return false;
        }
        proxy.Animator = animator;
        proxy.Mdl = node as VortexArena.Game.Loaders.Models.MdlModel;
        proxy.Sprite = node as VortexArena.Game.Loaders.SpriteModel;
        node.Visible = false;
        long step = LegacyPerfLog.Stamp();
        _sceneRoot.AddChild(node);
        if (LegacyPerfLog.Enabled && System.Diagnostics.Stopwatch.GetElapsedTime(step).TotalMilliseconds >= 2) LegacyPerfLog.Event("model step: into the scene " + model, step);
        _proxyNodes++;
        proxy.Node = node;
        proxy.Q1 = IsQ1ModelName(model) && _q1Models.TryGetValue(model, out Q1Level? q1Model) ? q1Model : null;
        // The program sets every frame of every model (.frame, .frame2, .lerpfrac): nothing plays on its own. The
        // engine switches a node's per-frame call on when the node enters the tree, whatever was asked before, so
        // it is switched off here, after - some ninety vertex-animated nodes were each called every frame, most
        // of them playing their first clip, which no entity had asked for.
        animator?.SetProcess(false);
        if (animator is null && FindMorph(node) is { } morph)
        {
            morph.SetFrame(0);
            proxy.Morph = morph;
        }
        CollectGeometry(node, proxy.Geometry);
        // DarkPlaces lights every model from the map's light grid; the request is honoured while a grid is bound.
        step = LegacyPerfLog.Stamp();
        ModelTint.EnableGridLight(node, true);
        if (LegacyPerfLog.Enabled && System.Diagnostics.Stopwatch.GetElapsedTime(step).TotalMilliseconds >= 2) LegacyPerfLog.Event("model step: grid light " + model, step);

        proxy.FreeDirectSkeleton();
        proxy.Skeleton = IqmBuilder.FindSkeleton(node);
        if (proxy.Skeleton is { } skeleton)
        {
            // The program poses the skeleton (skeleton objects, or .frame blends); the clip player the
            // builder starts would fight it.
            foreach (Node child in node.GetChildren())
                if (child is AnimationPlayer player)
                {
                    player.Stop();
                    player.Active = false;
                }
            int bones = skeleton.GetBoneCount();
            proxy.BoneParents = new int[bones];
            for (int i = 0; i < bones; i++) proxy.BoneParents[i] = skeleton.GetBoneParent(i);
            SetupProxyDirectSkinning(proxy, node, skeleton, bones);
        }
        return ahead;
    }

    // The node for a model file, not yet in the scene: null if the name is not a file of the session's game
    // data or cannot be built. Used when an entity first shows a model, and ahead of time for a level's
    // precached models (EndLevelLoad).
    private Node3D? CreateModelNode(string model, int skin, out ModelAnimator? animator)
    {
        animator = null;
        // The name came from the server or its program: a path inside the session's game data, or nothing.
        if (!LegacyQcHost.IsSafePath(model) || !_vfs.Exists(model)) return null;
        try
        {
            // A Quake 1 format map as a model (Quake's item boxes): GodotLegacyPresentation.Q1.cs.
            Node3D? brushModel = CreateQ1ModelNode(model, out bool isQ1Model);
            if (isQ1Model) return brushModel;
            // A vertex-animated model with more than one frame gets the morphing animator, so .frame shows;
            // everything else (IQM/DPM skeletal, single-frame MD3, MDL, sprites) is the asset pipeline's node.
            Md3Data? md3 = skin == 0 && model.EndsWith(".md3", StringComparison.OrdinalIgnoreCase) ? _assets.LoadMd3(model) : null;
            if (md3 is { FrameCount: > 1 })
            {
                if (LegacyPerfLog.Enabled) ModelAnimator.BuildProbe ??= static (step, began) => { if (System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds >= 0.3) LegacyPerfLog.Event(step, began); };
                animator = ModelAnimator.Create(md3, null, _assets.Assets);
                long rawBegan = LegacyPerfLog.Stamp();
                animator.SetRawFrame(0);
                if (LegacyPerfLog.Enabled && System.Diagnostics.Stopwatch.GetElapsedTime(rawBegan).TotalMilliseconds >= 0.3) LegacyPerfLog.Event("animator step: raw frame 0 " + model, rawBegan);
                // The client program sets every frame itself (SetRawFrame / SetRawFrameBlend apply at once):
                // the animator's own per-frame step has nothing to play, for some seventy nodes in a fight.
                animator.SetProcess(false);
                return animator;
            }
            return _assets.LoadModel(model, Math.Clamp(skin, 0, 255));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _note($"model \"{model}\" could not be built: {e.GetType().Name}: {e.Message}");
            animator = null;
            return null;
        }
    }

    // ---- map submodels ("*N") ------------------------------------------------------------------------

    private VortexArena.Formats.Bsp.BspData? _levelBsp;
    private string _levelName = "";
    private static readonly System.Reflection.MethodInfo? s_memberwiseClone =
        typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.PropertyInfo? s_bspFaces = typeof(VortexArena.Formats.Bsp.BspData).GetProperty(nameof(VortexArena.Formats.Bsp.BspData.Faces));

    private readonly Dictionary<string, Image> _submodelImages = new(StringComparer.Ordinal);

    /// <summary>Submodels built since the level began, and the time that took.</summary>
    public int SubmodelsBuilt { get; private set; }
    public double SubmodelBuildSeconds { get; private set; }

    /// <summary>
    /// The render geometry of one inline brush model, as its own node. The map loader builds whatever faces a
    /// map has, so it is handed a view of the level in which every face outside this model's range
    /// [FirstFace, FirstFace + FaceCount) is a flare (a face type with no geometry): same vertices, same
    /// textures, same lightmap pages, one model's worth of triangles. The vertices are where the map compiler
    /// left them, so the entity's origin and angles (zero for a door at rest) move it from there, as in
    /// DarkPlaces. The world's visibility culling and occluder are not wanted on a thing that moves.
    /// </summary>
    private void BuildSubmodel(Proxy proxy, string model)
    {
        if (_q1 is not null)
        {
            BuildQ1Submodel(proxy, model);
            return;
        }
        if (_levelBsp is not { } bsp || s_memberwiseClone is null || s_bspFaces is null
            || !int.TryParse(model.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int index)
            || index < 1 || index >= bsp.Models.Length)
        {
            proxy.Failed = true;
            return;
        }
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        // Built behind the loading screen (PrebuildSubmodels): taken as it is. A warpzone's window is in the level already.
        if (!_prebuiltSubmodels.Remove(index, out Node3D? node) || !GodotObject.IsInstanceValid(node))
            node = IsWarpzoneWindow(index) ? new Node3D { Name = "Window" + index } : CreateSubmodelNode(bsp, index);
        if (node is null)
        {
            proxy.Failed = true;
            return;
        }
        node.Visible = false;
        _sceneRoot.AddChild(node);
        _proxyNodes++;
        proxy.Node = node;
        proxy.IsSubmodel = true;
        VortexArena.Formats.Bsp.BspModel subRange = bsp.Models[index];
        proxy.SubmodelMins = subRange.Mins;
        proxy.SubmodelMaxs = subRange.Maxs;
        CollectGeometry(node, proxy.Geometry);
        foreach (GeometryInstance3D geometry in proxy.Geometry) geometry.Visible = true;
        SubmodelsBuilt++;
        SubmodelBuildSeconds += System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
    }

    // One node per inline brush model of the level, made when the level is loaded and kept out of the scene
    // until an entity shows it. A door or a platform was otherwise built the first time it came into view - 6 to
    // 60 ms in the middle of a frame, once per door - and a level has a few dozen.
    private readonly Dictionary<int, Node3D> _prebuiltSubmodels = new();

    /// <summary>Builds every submodel of the level that has none yet; returns how many and how long it took.</summary>
    private (int Built, double Seconds) PrebuildSubmodels()
    {
        if (Headless || s_noPrecache || _levelBsp is not { } bsp || s_memberwiseClone is null || s_bspFaces is null) return (0, 0);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        int built = 0;
        for (int index = 1; index < bsp.Models.Length; index++)
        {
            if (_prebuiltSubmodels.ContainsKey(index) || IsWarpzoneWindow(index)) continue;
            if (CreateSubmodelNode(bsp, index) is not { } node) continue;
            _prebuiltSubmodels[index] = node;
            built++;
            if ((built & 7) == 0) ModelData.Working?.Invoke();
        }
        return (built, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds);
    }

    private void ReleasePrebuiltSubmodels()
    {
        foreach (Node3D node in _prebuiltSubmodels.Values)
            if (GodotObject.IsInstanceValid(node)) node.QueueFree();
        _prebuiltSubmodels.Clear();
    }

    // The node of one inline brush model, not yet in the scene; null if it has no faces or cannot be built.
    private Node3D? CreateSubmodelNode(VortexArena.Formats.Bsp.BspData bsp, int index)
    {
        string model = "*" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Node3D? node = null;
        try
        {
            VortexArena.Formats.Bsp.BspModel range = bsp.Models[index];
            VortexArena.Formats.Bsp.BspFace[] faces = new VortexArena.Formats.Bsp.BspFace[bsp.Faces.Length];
            int first = Math.Max(0, range.FirstFace), end = (int)Math.Min((long)range.FirstFace + range.FaceCount, faces.Length);
            for (int i = 0; i < faces.Length; i++)
                faces[i] = i >= first && i < end ? bsp.Faces[i] : bsp.Faces[i] with { Type = VortexArena.Formats.Bsp.BspFaceType.Flare, IndexCount = 0, VertexCount = 0 };
            if (end > first && s_memberwiseClone is not null && s_bspFaces is not null)
            {
                VortexArena.Formats.Bsp.BspData view = (VortexArena.Formats.Bsp.BspData)s_memberwiseClone.Invoke(bsp, null)!;
                s_bspFaces.SetValue(view, faces);
                _levelMaps.Add(view);
                // The lightmap pages are decoded once for all of the level's submodels, not once for each.
                _assets.Assets.LoadImageCache = _submodelImages;
                MapLoader.SharedLightmapAtlases = _levelAtlases;
                MapLoader.PieceBuild = true;
                AssetSystem.WorldScope = true;
                try { node = MapLoader.BuildMap(view, _assets.Assets, _levelName); }
                finally
                {
                    AssetSystem.WorldScope = false;
                    _assets.Assets.LoadImageCache = null;
                    MapLoader.SharedLightmapAtlases = null;
                    MapLoader.PieceBuild = false;
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _note($"map submodel {model} could not be built: {e.GetType().Name}: {e.Message}");
        }
        if (node is null) return null;
        foreach (Node child in node.GetChildren())
            if (child is WorldPvsCuller or WorldOcclusion)
            {
                node.RemoveChild(child);
                child.QueueFree();
            }
        node.Name = "Submodel" + index;
        return node;
    }

    private static VortexArena.Game.Loaders.Models.Md3Morph? FindMorph(Node node)
    {
        if (node is VortexArena.Game.Loaders.Models.Md3Morph morph) return morph;
        foreach (Node child in node.GetChildren())
            if (FindMorph(child) is { } found) return found;
        return null;
    }

    private static void CollectGeometry(Node node, List<GeometryInstance3D> into)
    {
        if (node is GeometryInstance3D geometry) into.Add(geometry);
        foreach (Node child in node.GetChildren()) CollectGeometry(child, into);
    }

    // A Quake-space placement (columns forward, left, up; then the origin) onto a node whose mesh was
    // built in Godot space: the similarity transform M * W * M^-1 the skeletal poser uses.
    private static bool ApplyPlacement(Proxy proxy, in BoneMatrix placement)
    {
        if (proxy.Node is not { } node) return false;
        if (!Finite(placement.Fwd) || !Finite(placement.Left) || !Finite(placement.Up) || !Finite(placement.Origin))
        {
            if (proxy.Shown)
            {
                proxy.Shown = false;
                node.Visible = false;
            }
            return false;
        }
        if (proxy.HasPlacement && proxy.Placement.Origin == placement.Origin && proxy.Placement.Fwd == placement.Fwd
            && proxy.Placement.Left == placement.Left && proxy.Placement.Up == placement.Up) return true;
        if (s_noMove && proxy.HasPlacement) return true;
        proxy.HasPlacement = true;
        proxy.Placement = placement;
        node.Transform = IqmBuilder.ConjugateQuakeWorldToGodot(ToTransform(placement));
        return true;
    }

    private static Transform3D ToTransform(in BoneMatrix m) =>
        new(new Basis(new Vector3(m.Fwd.X, m.Fwd.Y, m.Fwd.Z), new Vector3(m.Left.X, m.Left.Y, m.Left.Z), new Vector3(m.Up.X, m.Up.Y, m.Up.Z)),
            new Vector3(m.Origin.X, m.Origin.Y, m.Origin.Z));

    // The flags of CSQC_AddRenderEdict that change how an entity is drawn. RF_EXTERNALMODEL is "in mirrors
    // but not in the normal view": r_drawexteriormodel 0 hides it, 1 leaves its shadow, 2 draws it. RF_VIEWMODEL's depth-range hack
    // and RF_DEPTHHACK are not reproduced (a view model can poke into a wall it is pressed against).
    private void ApplyRenderState(Proxy proxy, float alpha, int effects, int renderFlags)
    {
        if (proxy.Node is not { } node) return;
        bool castsShadow = (renderFlags & (RfViewModel | RfNoShadow)) == 0 && (effects & (EfNoShadow | EfAdditive | EfNoDepthTest)) == 0 && alpha >= 1;
        bool chaseOn = _cvars.Has("chase_active") && _cvars.GetFloat("chase_active") != 0f;
        int exterior = (renderFlags & RfExternalModel) == 0 || chaseOn ? 2 : (int)_cvars.GetFloat("r_drawexteriormodel");
        bool shadowOnly = exterior == 1;
        bool hidden = (renderFlags & HiddenInViewFlag) != 0 || exterior <= 0 || (shadowOnly && !castsShadow) || (effects & EfNoDraw) != 0 || !(alpha > 0);
        long step = SceneProfile is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        if (proxy.Shown == hidden)
        {
            proxy.Shown = !hidden;
            node.Visible = !hidden;
        }
        if (hidden) return;
        step = Step("render state: shown", step);

        alpha = Math.Clamp(alpha, 0f, 1f);
        if (MathF.Abs(alpha - proxy.Alpha) > 0.004f)
        {
            proxy.Alpha = alpha;
            foreach (GeometryInstance3D geometry in proxy.Geometry) geometry.Transparency = 1f - alpha;
        }
        step = Step("render state: alpha", step);

        if (castsShadow != proxy.CastsShadow || shadowOnly != proxy.ShadowOnly)
        {
            proxy.CastsShadow = castsShadow;
            proxy.ShadowOnly = shadowOnly;
            foreach (GeometryInstance3D geometry in proxy.Geometry)
                geometry.CastShadow = shadowOnly ? GeometryInstance3D.ShadowCastingSetting.ShadowsOnly
                    : castsShadow ? GeometryInstance3D.ShadowCastingSetting.On : GeometryInstance3D.ShadowCastingSetting.Off;
        }

        int bits = 0;
        if ((effects & EfAdditive) != 0 || (renderFlags & RfAdditive) != 0) bits |= BitAdditive;
        if ((effects & EfFullBright) != 0 || (renderFlags & RfFullBright) != 0) bits |= BitFullBright;
        if ((effects & EfDoubleSided) != 0) bits |= BitDoubleSided;

        // RENDER_VIEWMODEL and RENDER_NODEPTHTEST (RF_VIEWMODEL, RF_DEPTHHACK, EF_NODEPTHTEST) are one thing to
        // DarkPlaces' model renderer: MATERIALFLAG_SHORTDEPTHRANGE, GL_DepthRange(0, 0.0625) with the depth
        // test still on (gl_rmain.c:6768). The entity keeps its own self-occlusion and always beats the world.
        bool depthHack = (renderFlags & (RfViewModel | RfDepthHack)) != 0 || (effects & EfNoDepthTest) != 0;
        if (depthHack != proxy.DepthHack)
        {
            proxy.DepthHack = depthHack;
            proxy.DepthHackAsserted = 0;
            // Leaving the state means giving back the gun-owned materials: the surface overrides are dropped
            // and the instance returns to the default layer.
            if (!depthHack)
            {
                foreach (GeometryInstance3D geometry in proxy.Geometry)
                {
                    geometry.Layers = 1;
                    geometry.IgnoreOcclusionCulling = false;
                    if (geometry is MeshInstance3D { Mesh: { } mesh } instance)
                        for (int s = 0, n = Math.Min(mesh.GetSurfaceCount(), 64); s < n; s++) instance.SetSurfaceOverrideMaterial(s, null);
                }
                proxy.Surfaces = null;
                proxy.Bits = 0;
            }
        }
        // A morphing model swaps its mesh on the first frame it is posed, so the state is asserted again for a
        // few frames after it is first wanted (the call is idempotent and walks only this entity's surfaces).
        step = Step("render state: shadow and depth flags", step);
        if (depthHack && proxy.DepthHackAsserted < 8)
        {
            proxy.DepthHackAsserted++;
            ViewModelRenderFx.Apply(node);
        }
        step = Step("render state: view model materials", step);
        if (bits != proxy.Bits)
        {
            proxy.Bits = bits;
            ApplyMaterialBits(proxy, bits);
        }
        Step("render state: material bits", step);
    }

    // Developer aid (VORTEX_LEGACY_QCPROFILE): a part of ApplyRenderState that took half a millisecond, by name.
    private long Step(string name, long since)
    {
        if (since == 0) return 0;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now - since > System.Diagnostics.Stopwatch.Frequency / 2000) LegacyPerfLog.Event(name + " " + s_lapModel, since);
        return now;
    }

    // ---- colormap, colormod, glowmod ---------------------------------------------------------------------

    private Color[]? _shirtPalette, _pantsPalette;

    // palette.c Palette_Load: r_colormap_palette (gfx/colormap_palette.lmp) is 16 shirt colours, 16 scoreboard
    // shirt colours, 16 pants colours, 16 scoreboard pants colours, three bytes each. Xonotic ships one. Without
    // it DarkPlaces derives the rows from the Quake palette; Xonotic's own table (lib/color.qh) stands in here.
    private void LoadColormapPalette()
    {
        _shirtPalette = new Color[16];
        _pantsPalette = new Color[16];
        for (int i = 0; i < 16; i++)
        {
            System.Numerics.Vector3 c = VortexArena.Common.Gameplay.Teams.ColormapPaletteColor(i == 15 ? 0 : i, 0);
            _shirtPalette[i] = _pantsPalette[i] = new Color(c.X, c.Y, c.Z);
        }
        string name = _cvars.Has("r_colormap_palette") && _cvars.GetString("r_colormap_palette") is { Length: > 0 } set ? set : "gfx/colormap_palette.lmp";
        try
        {
            if (!LegacyQcHost.IsSafePath(name) || !_vfs.Exists(name)) return;
            byte[] file = _vfs.ReadBytes(name);
            if (file.Length >= 96)
                for (int i = 0; i < 16; i++) _shirtPalette[i] = _pantsPalette[i] = new Color(file[i * 3] / 255f, file[i * 3 + 1] / 255f, file[i * 3 + 2] / 255f);
            if (file.Length >= 192)
                for (int i = 0; i < 16; i++) _pantsPalette[i] = new Color(file[96 + i * 3] / 255f, file[96 + i * 3 + 1] / 255f, file[96 + i * 3 + 2] / 255f);
        }
        catch (Exception e) when (e is System.IO.IOException or InvalidOperationException) { }
    }

    // CSQC_AddRenderEdict's colormap rule and CL_SetEntityColormapColors: nothing for 0 or less, a player's
    // scoreboard colours for a client number, otherwise the value itself (Xonotic passes 1024 + colours).
    // "if (!VectorLength2(colormod)) VectorSet(colormod, 1, 1, 1)", and the same for glowmod.
    private void ApplyTint(Proxy proxy, int colormap, QcVector colorMod, QcVector glowMod)
    {
        if (proxy.Node is null || proxy.IsSubmodel) return;
        if (_shirtPalette is null) LoadColormapPalette();
        Color shirt = ModelTint.Black, pants = ModelTint.Black;
        if (colormap > 0)
        {
            int colors = colormap;
            if (_state is { } state && colormap <= state.MaxClients) colors = state.Scores[colormap - 1].Colors;
            pants = _pantsPalette![colors & 15];
            shirt = _shirtPalette![(colors >> 4) & 15];
        }
        Color cm = Tint(colorMod), gm = Tint(glowMod);
        (Color, Color, Color, Color) tint = (cm, gm, shirt, pants);
        if (proxy.Tint is { } old && old == tint) return;
        proxy.Tint = tint;
        if (proxy.Meshes is null)
        {
            proxy.Meshes = new List<MeshInstance3D>();
            foreach (GeometryInstance3D geometry in proxy.Geometry)
                if (geometry is MeshInstance3D mesh) proxy.Meshes.Add(mesh);
        }
        ModelTint.Apply(proxy.Meshes, cm, gm, shirt, pants);

        // Not set means white; a negative component (Xonotic's ghost-item colour is -1 -1 -1) draws as black.
        static Color Tint(QcVector v) =>
            !Finite(v) || (v.X == 0 && v.Y == 0 && v.Z == 0) ? ModelTint.White : new Color(Math.Clamp(v.X, 0f, 8f), Math.Clamp(v.Y, 0f, 8f), Math.Clamp(v.Z, 0f, 8f));
    }

    // EF_ADDITIVE / EF_FULLBRIGHT / EF_DOUBLESIDED: a variant of each surface's material,
    // shared between every entity that needs the same one. Only Godot's standard materials can be varied
    // this way; a surface drawn by a custom shader (the player skin shader) keeps its own.
    private void ApplyMaterialBits(Proxy proxy, int bits)
    {
        if (proxy.Surfaces is null)
        {
            proxy.Surfaces = new List<(MeshInstance3D, int, Material?)>();
            foreach (GeometryInstance3D geometry in proxy.Geometry)
            {
                if (geometry is not MeshInstance3D { Mesh: { } mesh } instance) continue;
                int surfaces = Math.Min(mesh.GetSurfaceCount(), 64);
                for (int s = 0; s < surfaces; s++) proxy.Surfaces.Add((instance, s, instance.GetSurfaceOverrideMaterial(s)));
            }
        }
        // EF_FULLBRIGHT / RF_FULLBRIGHT on a surface drawn by one of the model shaders: MODE_FLATCOLOR, asked
        // for per instance (3), where 1 is the light grid.
        // (2 on a Quake 1 format level: lit by the instance's own values, ApplyQ1ModelLight.)
        float gridLit = (bits & BitFullBright) != 0 ? 3f : _levelQ1 is not null && proxy.Q1LightSet ? 2f : 1f;
        foreach (GeometryInstance3D geometry in proxy.Geometry)
            if (geometry is MeshInstance3D lit && GodotObject.IsInstanceValid(lit)) lit.SetInstanceShaderParameter(PlayerSkinShader.GridLitUniform, gridLit);
        foreach ((MeshInstance3D instance, int surface, Material? original) in proxy.Surfaces)
        {
            if (!GodotObject.IsInstanceValid(instance) || instance.Mesh is not { } mesh || surface >= mesh.GetSurfaceCount()) continue;
            if (bits == 0)
            {
                instance.SetSurfaceOverrideMaterial(surface, original);
                continue;
            }
            Material? source = original ?? mesh.SurfaceGetMaterial(surface);
            if (source is not BaseMaterial3D standard) continue;
            (ulong, int) variantKey = (standard.GetInstanceId(), bits);
            if (!_materialVariants.TryGetValue(variantKey, out Material? variant))
            {
                if (_materialVariants.Count >= MaxMaterialVariants) continue;
                long dupBegan = LegacyPerfLog.Stamp();
                BaseMaterial3D copy = (BaseMaterial3D)standard.Duplicate();
                if (LegacyPerfLog.Enabled && System.Diagnostics.Stopwatch.GetElapsedTime(dupBegan).TotalMilliseconds >= 0.3) LegacyPerfLog.Event($"material variant: duplicate {standard.GetClass()} bits {bits}", dupBegan);
                if ((bits & BitAdditive) != 0)
                {
                    copy.BlendMode = BaseMaterial3D.BlendModeEnum.Add;
                    copy.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
                }
                if ((bits & BitFullBright) != 0) copy.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
                if ((bits & BitDoubleSided) != 0) copy.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
                variant = copy;
                _materialVariants[variantKey] = variant;
            }
            instance.SetSurfaceOverrideMaterial(surface, variant);
        }
    }

    // VM_GenerateFrameGroupBlend + VM_FrameBlendFromFrameGroupBlend + VM_UpdateEdictSkeleton, as the model
    // file's parser already computes them for the tag builtins; here the result is pushed onto the node.
    private void ApplyPose(Proxy proxy, in LegacyRenderEntity entity)
    {
        bool persistent = entity.Edict > 0;
        bool posed = proxy.Animator is not null || proxy.Morph is not null || proxy.Sprite is not null;
        if (posed ? s_noMorph : s_noSkeleton) return;
        if (posed)
        {
            // frame / frame2 / lerpfrac as VM_FrameBlendFromFrameGroupBlend resolved them: the two strongest
            // poses and the weight of the second. (A frame number is an animscene: for a model or sprite with
            // frame groups - a Quake torch - it is not a pose number, and the group plays by the clock.)
            int frameA = (int)entity.Frame, frameB = frameA;
            float weight = 0;
            if (persistent && ModelData.RenderFrames(entity.Edict, out int a, out int b, out float lerp))
            {
                frameA = a;
                frameB = b;
                weight = lerp;
            }
            else if (ModelData.Load(proxy.Model)?.Scenes is { } scenes)
                frameA = frameB = (uint)frameA < (uint)scenes.Length ? scenes[frameA].FirstFrame : 0;
            ShowPoses(proxy, frameA, frameB, weight);
            return;
        }
        if (!persistent || proxy.Skeleton is not { } skeleton || proxy.BoneParents is not { } parents) return;

        Span<BoneMatrix> absolute = stackalloc BoneMatrix[MaxBones];
        int bones = ModelData.RenderBones(entity.Edict, absolute);
        // The Skeleton3D was built from the same file in the same bone order; a count that differs means it was not.
        if (bones == 0 || bones != parents.Length) return;

        // Fast skip: if every raw Quake-space bone matches last frame bit-for-bit, skip all conjugation,
        // matrix inversions, and SetBonePose calls.
        BoneMatrix[] raw = proxy.RawPose is { } keptRaw && keptRaw.Length == bones ? keptRaw : proxy.RawPose = new BoneMatrix[bones];
        if (proxy.HasRawPose)
        {
            bool same = true;
            for (int i = 0; i < bones; i++)
            {
                if (raw[i].Origin != absolute[i].Origin || raw[i].Fwd != absolute[i].Fwd
                    || raw[i].Left != absolute[i].Left || raw[i].Up != absolute[i].Up)
                {
                    same = false;
                    break;
                }
            }
            if (same) return;
        }

        Span<Transform3D> world = stackalloc Transform3D[MaxBones];
        for (int i = 0; i < bones; i++)
        {
            ref readonly BoneMatrix bone = ref absolute[i];
            if (!Finite(bone.Fwd) || !Finite(bone.Left) || !Finite(bone.Up) || !Finite(bone.Origin)) return;
            // Direct algebraic Quake->Godot similarity conjugation M * W * M^-1 (0 matrix multiplies).
            world[i] = new Transform3D(
                new Basis(
                    new Vector3(bone.Fwd.X, bone.Fwd.Z, -bone.Fwd.Y),
                    new Vector3(bone.Up.X, bone.Up.Z, -bone.Up.Y),
                    new Vector3(-bone.Left.X, -bone.Left.Z, bone.Left.Y)),
                new Vector3(bone.Origin.X, bone.Origin.Z, -bone.Origin.Y));
        }

        if (proxy.DirectSkelRid.IsValid && proxy.DirectBindBones is { } bindBones && proxy.DirectBindPoses is { } bindPoses)
        {
            int bindCount = bindBones.Length;
            bool first = proxy.DirectSkinPushed is null || proxy.DirectSkinPushed.Length != bindCount;
            if (first) proxy.DirectSkinPushed = new Transform3D[bindCount];
            Transform3D[] pushed = proxy.DirectSkinPushed!;
            Rid rid = proxy.DirectSkelRid;
            bool bulk = VortexArena.Game.Client.SkeletonBones.Bulk, changed = false;
            for (int k = 0; k < bindCount; k++)
            {
                int b = bindBones[k];
                Transform3D skinPose = (uint)b < (uint)bones ? world[b] * bindPoses[k] : Transform3D.Identity;
                if (!first && pushed[k] == skinPose) continue;
                pushed[k] = skinPose;
                changed = true;
                if (!bulk) RenderingServer.SkeletonBoneSetTransform(rid, k, skinPose);
            }
            if (bulk && changed) VortexArena.Game.Client.SkeletonBones.SetAll(rid, pushed, ref proxy.DirectSkinBuffer);
        }
        else
        {
            Span<Transform3D> worldInv = stackalloc Transform3D[MaxBones];
            Span<bool> hasInv = stackalloc bool[MaxBones];
            Transform3D[] locals = proxy.PoseLocals is { } kept && kept.Length == bones ? kept : proxy.PoseLocals = NewPoseCache(bones);
            for (int i = 0; i < bones; i++)
            {
                Transform3D pose = world[i];
                int parent = parents[i];
                Transform3D local;
                if (parent >= 0 && parent < i)
                {
                    if (!hasInv[parent])
                    {
                        worldInv[parent] = Client.PlayerModel.FastAffineInverse(in world[parent]);
                        hasInv[parent] = true;
                    }
                    local = worldInv[parent] * pose;
                }
                else
                {
                    local = pose;
                }
                if (locals[i] == local) continue;
                locals[i] = local;
                skeleton.SetBonePose(i, local);
            }
        }
        absolute[..bones].CopyTo(raw);
        proxy.HasRawPose = true;
    }

    private static readonly bool s_disableLegacyDirectSkinning =
        System.Environment.GetEnvironmentVariable("VORTEX_NO_DIRECT_SKINNING") == "1";

    private static void SetupProxyDirectSkinning(Proxy proxy, Node3D root, Skeleton3D skel, int boneCount)
    {
        if (s_disableLegacyDirectSkinning || DisplayServer.GetName() == "headless")
            return;
        var skinned = new List<MeshInstance3D>(4);
        Skin? firstSkin = null;
        void Walk(Node n)
        {
            if (n is MeshInstance3D mi && mi.Skin is Skin s)
            {
                firstSkin ??= s;
                skinned.Add(mi);
            }
            int cc = n.GetChildCount();
            for (int i = 0; i < cc; i++) Walk(n.GetChild(i));
        }
        Walk(root);
        if (firstSkin is null || skinned.Count == 0) return;
        int bindCount = firstSkin.GetBindCount();
        if (bindCount <= 0) return;
        for (int i = 0; i < skinned.Count; i++)
        {
            Skin? s = skinned[i].Skin;
            if (s is null || (!ReferenceEquals(s, firstSkin) && s.GetBindCount() != bindCount))
                return;
        }
        var bindBones = new int[bindCount];
        var bindPoses = new Transform3D[bindCount];
        for (int k = 0; k < bindCount; k++)
        {
            int b = firstSkin.GetBindBone(k);
            if (b < 0)
            {
                string bn = firstSkin.GetBindName(k);
                b = string.IsNullOrEmpty(bn) ? -1 : skel.FindBone(bn);
            }
            bindBones[k] = (uint)b < (uint)boneCount ? b : -1;
            bindPoses[k] = firstSkin.GetBindPose(k);
        }
        Rid rid = RenderingServer.SkeletonCreate();
        if (!rid.IsValid) return;
        RenderingServer.SkeletonAllocateData(rid, bindCount, false);
        for (int k = 0; k < bindCount; k++)
            RenderingServer.SkeletonBoneSetTransform(rid, k, Transform3D.Identity);
        for (int i = 0; i < skinned.Count; i++)
        {
            MeshInstance3D mi = skinned[i];
            if (mi.Skin is Skin s && !IqmBuilder.IsShared(s))
            {
                proxy.OwnedDetachedSkins ??= new List<Skin>(1);
                if (!proxy.OwnedDetachedSkins.Contains(s))
                    proxy.OwnedDetachedSkins.Add(s);
            }
            mi.Skin = null;
            mi.Skeleton = new NodePath();
            RenderingServer.InstanceAttachSkeleton(mi.GetInstance(), rid);
        }
        skel.SetProcessInternal(false);
        skel.SetProcess(false);
        proxy.DirectSkelRid = rid;
        proxy.DirectBindBones = bindBones;
        proxy.DirectBindPoses = bindPoses;
    }

    // A pose cache that matches nothing yet (NaN equals nothing), so the first pose sets every bone.
    private static Transform3D[] NewPoseCache(int bones)
    {
        Transform3D[] cache = new Transform3D[bones];
        Vector3 nan = new(float.NaN, float.NaN, float.NaN);
        Array.Fill(cache, new Transform3D(new Basis(nan, nan, nan), nan));
        return cache;
    }

    bool ILegacyScene.SetProperty(int property, QcVector a, QcVector b) => View.Set(property, a, b);
    bool ILegacyScene.GetProperty(int property, out QcVector value) => View.Get(property, out value);

    /// <summary>
    /// VM_CL_R_RenderScene. Godot draws the tree once, after the frame's script work, so "render" here
    /// means "this is the view": the first call of a frame fixes the camera, the world's visibility and
    /// the lights. Later calls in the same frame (a second view into a sub-rectangle) are counted and
    /// not drawn - there is one camera.
    /// </summary>
    // What RenderScene last told the camera and the level, so that a frame says only what changed.
    private bool _cameraSent, _cameraPerspective, _mapRootShown;
    private Transform3D _cameraTransform;
    private float _cameraLens = float.NaN;
    private Node3D? _mapRootShownFor;

    void ILegacyScene.RenderScene()
    {
        _viewsThisFrame++;
        if (_mainRendered)
        {
            ExtraViewsSkipped++;
            return;
        }
        _mainRendered = true;
        // [T81] A camera director's pose takes the program's view's place here, and only here.
        ResolveView(out QcVector viewOrigin, out QcVector viewAngles, out float verticalFov);
        NoteCullView(viewOrigin);

        if (Finite(viewOrigin) && Finite(viewAngles))
        {
            // r_refdef.view.matrix. A Godot camera looks along -Z with +Y up: columns right, up, -forward.
            QcCoreBuiltins.AngleVectors(viewAngles, out QcVector forward, out QcVector right, out QcVector up);
            // (perf 2026-11-19) The camera is told what changed, not everything every frame: the projection
            // was read back from the engine to be compared, and the field of view and the level's
            // visibility were written whether or not they had moved - five calls into the engine a frame
            // where a still spectator needs none and a player turning needs one.
            Transform3D cameraTransform = new(new Basis(G(right), G(up), -G(forward)), G(viewOrigin));
            if (!_cameraSent || cameraTransform != _cameraTransform)
            {
                _cameraTransform = cameraTransform;
                _camera.Transform = cameraTransform;
            }
            bool perspective = View.UsePerspective;
            // For a perspective view the vertical field of view; otherwise the height of the box.
            // VF_PERSPECTIVE 0: the two "field of view" numbers are the half-width and half-height of the box in
            // world units (gl_rmain.c R_View_SetFrustum, "ortho_x abused as angle by VM_CL_R_SetView").
            float lens = perspective ? Math.Clamp(verticalFov, 1f, 179f) : Math.Clamp(View.FovY * 2f, 1f, 131072f);
            if (!_cameraSent || perspective != _cameraPerspective)
            {
                _cameraPerspective = perspective;
                _camera.Projection = perspective ? Camera3D.ProjectionType.Perspective : Camera3D.ProjectionType.Orthogonal;
                if (!perspective) _camera.KeepAspect = Camera3D.KeepAspectEnum.Height;
                _cameraLens = float.NaN;
            }
            if (lens != _cameraLens)
            {
                _cameraLens = lens;
                if (perspective) _camera.Fov = lens;
                else _camera.Size = lens;
            }
            _cameraSent = true;
        }
        bool showWorld = View.DrawWorld && !s_noWorld;
        if (_mapRoot is not null && (!ReferenceEquals(_mapRoot, _mapRootShownFor) || showWorld != _mapRootShown))
        {
            _mapRootShownFor = _mapRoot;
            _mapRootShown = showWorld;
            _mapRoot.Visible = showWorld;
        }
        if (_deferredViewModels.Count > 0)
        {
            BoneMatrix viewMat = Finite(View.Origin) && Finite(View.Angles)
                ? FormatLegacyModels.ViewMatrix(View.Origin, View.Angles)
                : BoneMatrix.Identity;
            for (int i = 0; i < _deferredViewModels.Count; i++)
            {
                (Proxy proxy, BoneMatrix viewLocal) = _deferredViewModels[i];
                BoneMatrix worldPlacement = BoneMatrix.Concat(viewMat, viewLocal);
                if (PlaceProxy(proxy, worldPlacement) && _levelQ1 is not null && proxy.Sprite is null)
                    ApplyQ1ModelLight(proxy, worldPlacement.Origin);
            }
            _deferredViewModels.Clear();
        }
        OrientSprites();
        FlushPolygons();
        FlushStaticBatches();
        ApplyProgramFog();

        LastDynamicLights = _lights.Count;
        for (int i = 0; i < _lights.Count; i++)
        {
            if (i >= _lightPool.Count)
            {
                OmniLight3D made = new() { Name = "LegacyDynamicLight", ShadowEnabled = false, Visible = false };
                _sceneRoot.AddChild(made);
                LightBudget.Register(made, LightBudget.Role.Dynamic, noShadow: true);
                _lightPool.Add(made);
            }
            LegacyDynamicLight light = _lights[i];
            OmniLight3D node = _lightPool[i];
            float brightest = MathF.Max(light.Color.X, MathF.Max(light.Color.Y, light.Color.Z));
            node.Position = G(light.Origin);
            node.OmniRange = light.Radius;
            node.LightColor = brightest > 0 ? DisplayFramebuffer.ForEngine(new Color(light.Color.X / brightest, light.Color.Y / brightest, light.Color.Z / brightest)) : Colors.Black;
            node.LightEnergy = Math.Clamp(brightest, 0f, 16f);
            // On display values the session's shaders apply DarkPlaces' own falloff (LightmapShader.light):
            // the engine's is left at its range window alone.
            node.OmniAttenuation = DisplayFramebuffer.Active ? 0f : 1f;
            LightBudget.SetOwnerVisible(node, true);
        }
        // (Through the budget: it sets Visible on every light it ranks each frame, so a light hidden here
        // directly was shown again by it and a spent light stayed lit where it last was.)
        for (int i = _lights.Count; i < _lightPool.Count; i++) LightBudget.SetOwnerVisible(_lightPool[i], false);
    }

    // The VF_FOG_* keys: the program overrides the level's fog for the frame (Xonotic's Fog_Force and its
    // underwater tint). The conversion to Godot's exponential fog is MapLoader.ApplyFog's, with the program's
    // numbers in place of worldspawn's: DarkPlaces holds fog at 1 - exp(-density * 0.004 * range) * alpha
    // from fogrange = clamp(2048 / density + start, start, end) on. A frame that sets no fog key leaves the
    // level's fog as it was.
    private bool _programFog;
    private (bool On, Color Color, float Density) _levelFog;

    private void ApplyProgramFog()
    {
        if (_environment?.Environment is not { } env) return;
        if (!View.FogTouched)
        {
            if (_programFog)
            {
                _programFog = false;
                env.FogEnabled = _levelFog.On;
                env.FogLightColor = _levelFog.Color;   // already as the engine wants it
                env.FogDensity = _levelFog.Density;
                Client.Particles.ParticleFog.Apply(env);
            }
            return;
        }
        if (!_programFog)
        {
            _programFog = true;
            _levelFog = (env.FogEnabled, env.FogLightColor, env.FogDensity);
        }
        float density = View.FogDensity, alpha = Math.Clamp(View.FogAlpha, 0f, 1f), start = MathF.Max(0, View.FogStart), end = MathF.Max(start, View.FogEnd);
        if (!(density > 0) || !(alpha > 0) || !float.IsFinite(density) || !Finite(View.FogColor))
        {
            env.FogEnabled = false;
            Client.Particles.ParticleFog.Apply(env);
            return;
        }
        float range = Math.Clamp(2048f / density + start, start, end);
        float maxFog = (1f - MathF.Exp(-density * 0.004f * MathF.Max(1f, range - start))) * alpha;
        if (maxFog < 0.002f || !(range > 0))
        {
            env.FogEnabled = false;
            Client.Particles.ParticleFog.Apply(env);
            return;
        }
        env.FogEnabled = true;
        env.FogLightColor = DisplayFramebuffer.ForEngine(new Color(Math.Clamp(View.FogColor.X, 0f, 1f), Math.Clamp(View.FogColor.Y, 0f, 1f), Math.Clamp(View.FogColor.Z, 0f, 1f)));
        env.FogDensity = -MathF.Log(1f - MathF.Min(maxFog, 0.98f)) / range;
        Client.Particles.ParticleFog.Apply(env, new Vector4(density, alpha, start, range));
    }

    /// <summary>VM_CL_R_AddDynamicLight: "if we've run out of dlights, just return". The style, cubemap and corona are not used.</summary>
    void ILegacyScene.AddDynamicLight(in LegacyDynamicLight light)
    {
        if (!Collecting || _lights.Count >= MaxDynamicLights) return;
        if (!Finite(light.Origin) || !Finite(light.Color) || !(light.Radius > 0) || light.Radius > 65536) return;
        _lights.Add(light);
    }

    /// <summary>
    /// R_BeginPolygon .. R_EndPolygon. A 2D polygon joins the 2D draw list, in order with the pictures
    /// around it; a 3D one becomes a triangle fan in this frame's immediate mesh.
    /// </summary>
    void ILegacyScene.DrawPolygon(string texture, int drawFlags, bool is2D, ReadOnlySpan<LegacyPolygonVertex> vertices)
    {
        if (vertices.Length < 3) return;
        if (is2D)
        {
            DrawList.Polygon(texture, drawFlags, vertices);
            return;
        }
        if (!Collecting || _polygonsThisFrame >= MaxPolygonsPerFrame) return;
        int triangles = vertices.Length - 2;
        if (_polygonVertices + triangles * 3 > MaxPolygonVerticesPerFrame) return;
        foreach (ref readonly LegacyPolygonVertex vertex in vertices)
            if (!Finite(vertex.Position)) return;

        // Batch 3D polygons by (texture, drawFlags) so all polygons sharing a material emit 1 surface/draw call.
        (string, int) batchKey = (texture, drawFlags);
        if (!_polyBatches.TryGetValue(batchKey, out PolyBatch? batch))
        {
            batch = new PolyBatch { Texture = texture, DrawFlags = drawFlags };
            if (_polyBatches.Count < 256) _polyBatches[batchKey] = batch;
        }
        if (batch.Positions.Count == 0) _activePolyBatches.Add(batch);
        for (int i = 1; i + 1 < vertices.Length; i++)
        {
            Append(batch, vertices[0]);
            Append(batch, vertices[i]);
            Append(batch, vertices[i + 1]);
        }
        _polygonsThisFrame++;
        _polygonVertices += triangles * 3;
        PolygonsDrawn++;

        static void Append(PolyBatch b, in LegacyPolygonVertex vertex)
        {
            b.Colors.Add(new Color(vertex.Color.X, vertex.Color.Y, vertex.Color.Z, vertex.Alpha));
            b.Uvs.Add(new Vector2(vertex.TexCoord.X, vertex.TexCoord.Y));
            b.Positions.Add(G(vertex.Position));
        }
    }

    private void FlushPolygons()
    {
        if (_polygonsFlushed || _activePolyBatches.Count == 0) return;
        _polygonsFlushed = true;
        int surf = 0;
        for (int b = 0; b < _activePolyBatches.Count; b++)
        {
            PolyBatch batch = _activePolyBatches[b];
            int n = batch.Positions.Count;
            if (n < 3) continue;
            if (_polyPosArr.Length != n)
            {
                _polyPosArr = new Vector3[n];
                _polyUvArr = new Vector2[n];
                _polyColArr = new Color[n];
            }
            batch.Positions.CopyTo(_polyPosArr);
            batch.Uvs.CopyTo(_polyUvArr);
            batch.Colors.CopyTo(_polyColArr);
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = _polyPosArr;
            arrays[(int)Mesh.ArrayType.TexUV] = _polyUvArr;
            arrays[(int)Mesh.ArrayType.Color] = _polyColArr;
            _polygonMesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
            _polygonMesh.SurfaceSetMaterial(surf++, PolygonMaterial(batch.Texture, batch.DrawFlags));
        }
        if (surf > 0 && !_polygonNode.Visible)
            _polygonNode.Visible = true;
    }

    // One unlit, vertex-coloured, two-sided material per texture and draw flag.
    private ShaderMaterial PolygonMaterial(string texture, int drawFlags)
    {
        (string, int) key = (texture, drawFlags);
        if (_polygonMaterials.TryGetValue(key, out ShaderMaterial? material)) return material;
        material = new ShaderMaterial { Shader = PolygonShader(drawFlags == 1) };
        if (texture != "$whiteimage" && LoadPictureTexture(texture) is { } picture) material.SetShaderParameter("picture", picture);
        // Past the bound the material is made but not kept: correct, just not shared.
        if (_polygonMaterials.Count < 256) _polygonMaterials[key] = material;
        return material;
    }

    QcVector ILegacyScene.Unproject(QcVector screen) => View.Unproject(screen);
    QcVector ILegacyScene.Project(QcVector world) => View.Project(world);

    /// <summary>
    /// VM_CL_V_CalcRefdef: the engine's first-person view from the entity the program names, written
    /// into the view origin and angles (cl.csqc_vieworigin / cl.csqc_viewangles). The entity's origin is
    /// the origin of its render matrix; for an unattached entity that is its origin field.
    /// </summary>
    void ILegacyScene.CalcRefdef(in LegacyRefdefInput input)
    {
        LegacyRefdefSettings settings = LegacyRefdefSettings.Default;
        if (_cvars.Has("cl_stairsmoothspeed")) settings.StairSmoothSpeed = _cvars.GetFloat("cl_stairsmoothspeed");
        if (_cvars.Has("cl_smoothviewheight")) settings.SmoothViewHeight = _cvars.GetFloat("cl_smoothviewheight");
        if (_cvars.Has("sv_stepheight")) settings.StepHeight = _cvars.GetFloat("sv_stepheight");
        if (_cvars.Has("v_deathtilt")) settings.DeathTilt = _cvars.GetFloat("v_deathtilt") != 0;
        if (_cvars.Has("v_deathtiltangle")) settings.DeathTiltAngle = _cvars.GetFloat("v_deathtiltangle");
        if (_state is { } state)
        {
            settings.PunchAngle = state.PunchAngle;
            settings.PunchVector = state.PunchVector;
        }
        _refdef.Calculate(input, View.Angles, _time, _oldTime, settings, out QcVector origin, out QcVector angles);
        View.Set(LegacyViewState.VfOrigin, origin, default);
        View.Set(LegacyViewState.VfAngles, angles, default);
    }

    /// <summary>#35 lightstyle and svc_lightstyle: remembered. The map's baked light is not re-animated from them.</summary>
    void ILegacyScene.SetLightStyle(int style, string map)
    {
        if ((uint)style < (uint)_lightStyles.Length) _lightStyles[style] = map is { Length: <= 64 } ? map : null;
    }

    /// <summary>
    /// #92 getlight (R_CompleteLightPoint). The map's light grid is on the GPU for the model shaders and
    /// is not sampled here: the answer is full ambient light from above, the same as a map without
    /// light data. Xonotic uses the result to tint a few effects.
    /// </summary>
    QcVector ILegacyScene.GetLight(QcVector point, int flags, out QcVector ambient, out QcVector diffuse, out QcVector direction)
    {
        diffuse = default;
        direction = new QcVector(0, 0, 1);
        // A Quake 1 format level has its light in the lightmaps, which are sampled here as DarkPlaces does.
        if (Q1GetLight(point, out ambient)) return ambient;
        ambient = new QcVector(1, 1, 1);
        return ambient;
    }

    // ---- engine entities that arrive outside the entity frames -----------------------------------------

    /// <summary>svc_spawnstatic: an entity that never changes (a torch). Kept for the level and drawn with every scene.</summary>
    void IDpClientHandler.OnSpawnStatic(in EntityState state)
    {
        if (_staticEntities.Count < MaxStaticEntities) _staticEntities.Add(state);
    }
}
