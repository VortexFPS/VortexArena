// Port of Base/darkplaces/cl_parse.c CL_BeginDownloads (loading the level's world model before the
// client program starts) and of the frame bracket around csprogs.c CL_VM_UpdateView: what the engine
// sets up before CSQC_UpdateView runs (the view it computed, r_refdef.scene emptied) and what it does
// with the result afterwards. The scene, 2D, sound and effect halves are in the sibling partial files.
using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Game.Client;
using VortexArena.Game.Loaders;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Presentation;
using VortexArena.Legacy.Protocol;
using VortexArena.Legacy.Replay;
using VortexArena.QuakeC;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Legacy;

/// <summary>
/// <see cref="ILegacyPresentation"/> on Godot: what a server-supplied client program draws and plays.
///
/// Every QUESTION the program asks (traces, model bounds and tags, skeletons, picture sizes) is answered
/// by the same Godot-free classes the headless client uses - <see cref="BspLegacyWorld"/>,
/// <see cref="FormatLegacyModels"/>, <see cref="LegacyPictureCatalog"/> - so the program computes the
/// same numbers with or without a window. What is new here is the OUTPUT: the scene it submits each
/// frame becomes pooled Godot nodes (mark-and-sweep, see GodotLegacyPresentation.Scene.cs), its 2D
/// calls are recorded and replayed by <see cref="LegacyDrawLayer"/>, its sounds and effects go to the
/// existing audio and particle systems.
///
/// The program and everything the server sends are untrusted. Nothing here hands a name to Godot's
/// resource loader: models, pictures and sounds are read through the session's own virtual
/// filesystem, after <see cref="LegacyQcHost.IsSafePath"/>, and every per-frame list is bounded.
/// </summary>
public sealed partial class GodotLegacyPresentation : ILegacyPresentation, ILegacyScene, ILegacySound, ILegacyEffects, IDpClientHandler
{
    private const int StatViewHeight = 16, StatViewZoom = 21;

    private readonly Node3D _sceneRoot;
    private readonly LegacyDrawLayer _drawLayer;
    private readonly VirtualFileSystem _vfs;
    private readonly AssetLoader _assets;
    private readonly CvarService _cvars;
    private readonly Action<string> _note;
    private CsqcHost? _host;
    private CsqcClientState? _state;
    private Node3D? _mapRoot;
    private WorldEnvironment? _environment;
    private readonly Camera3D _camera;
    /// <summary>Where the camera was put for the last view drawn, in Godot space (a developer aid: the review script's "track").</summary>
    public Vector3 CameraPosition => GodotObject.IsInstanceValid(_camera) ? _camera.Position : default;
    private readonly EffectSystem _effects;
    private readonly WaterRenderer _water;
    private double _time, _oldTime;

    /// <param name="sceneRoot">The node the 3D scene is built under. It must already be in the tree.</param>
    /// <param name="files">The session's own virtual filesystem: Xonotic's game data, nothing of the player's.</param>
    /// <param name="cvars">The session's own cvar store.</param>
    /// <param name="note">Where one-line diagnostics go (a missing map, a model that would not build).</param>
    /// <param name="canvas">The 2D canvas to draw the HUD on; null makes one. A session started from the Xonotic
    /// menu is handed a canvas that already has the fonts the shared configuration loaded.</param>
    public GodotLegacyPresentation(Node3D sceneRoot, LegacyDrawLayer drawLayer, VirtualFileSystem files, AssetLoader assets, CvarService cvars, Action<string> note,
        LegacyCanvas? canvas = null)
    {
        _sceneRoot = sceneRoot ?? throw new ArgumentNullException(nameof(sceneRoot));
        _drawLayer = drawLayer ?? throw new ArgumentNullException(nameof(drawLayer));
        _vfs = files ?? throw new ArgumentNullException(nameof(files));
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _cvars = cvars ?? throw new ArgumentNullException(nameof(cvars));
        _note = note ?? (_ => { });
        // --legacy-extra-data <dir>: more packages on the session's file system (LegacyData.MountExtraData).
        if (LegacyData.MountExtraData(files) is { } extra) _note(extra);
        // First: what is built below (the particle renderer's shader among it) is built for the session's colour.
        ApplyLegacyColour();

        // The client program poses every skeleton itself: the clip library a model's builder would make (a
        // hundred milliseconds and tens of megabytes for a player model) would never be played.
        assets.SkipModelAnimations = true;
        // Xonotic's shaders are drawn by DarkPlaces' rules, not the native compiler's (DpSurfaceShader).
        assets.Assets.DarkPlacesRules = true;
        Map = new BspLegacyWorld(files);
        ModelData = new FormatLegacyModels(files, Map) { View = () => (View.Origin, View.Angles) };
        Canvas = canvas ?? new LegacyCanvas(files, assets);

        // The view camera. Xonotic's fov is horizontal at 4:3; the view state holds the vertical angle.
        _camera = new Camera3D { Name = "LegacyCamera", Near = 1f, Far = 32768f, Fov = LegacyViewState.VerticalFov(90), Current = true };
        _sceneRoot.AddChild(_camera);

        // (N6) the light arbiter first: the lights made below register with it, and Register is a no-op without one.
        // r_water: reflective and refractive water. The session's own cvars decide (Xonotic's client program turns
        // r_water on by itself on a level with warpzones).
        _water = new WaterRenderer { Name = "Water", CvarSource = (name, fallback) => string.IsNullOrWhiteSpace(_cvars.GetString(name)) ? fallback : _cvars.GetFloat(name) };
        _sceneRoot.AddChild(_water);
        _sceneRoot.AddChild(new LightBudget { Name = "LightBudget" });

        _effects = new EffectSystem { Name = "Effects" };
        _sceneRoot.AddChild(_effects);
        // The particle atlas and effectinfo.txt come from the session's data, so the names the server's
        // program asks for are the names this catalog holds.
        _effects.TextureLoader = name => LegacyQcHost.IsSafePath(name) ? _assets.LoadTexture(name) : null;
        _effects.VfsTextLoader = path =>
        {
            try { return LegacyQcHost.IsSafePath(path) && _vfs.Exists(path) ? _vfs.ReadText(path) : null; }
            catch (Exception e) when (e is System.IO.IOException or InvalidOperationException) { return null; }
        };
        _effects.ModelLoader = path => LegacyQcHost.IsSafePath(path) && _vfs.Exists(path) ? _assets.LoadModel(path) : null;
        _effects.MeshCacheScope = _assets;

        InitializeScene();
        InitializeSound();
        if (LegacyMemoryMap.Enabled) LegacyData.LevelReport = _memoryLine = MemoryLine;
    }

    // Developer aid for finding out what a frame is spent on, as the other VORTEX_LEGACY_* variables:
    // VORTEX_LEGACY_ABLATE names parts of the picture to leave out, separated by commas - "hud" (the 2D list is
    // not handed to its canvas), "world" (the map is hidden), "ents" (no entity is shown), "fx" (no particles),
    // "3d" (the viewport draws no 3D at all), "msaa" (no multisampling), "sun" (the directional light is hidden),
    // "pose" (no entity is animated: "skel" the skeletons only, "morph" the vertex-animated models only), "move"
    // (an entity stays where it was first put), "hudchunk" (the 2D list is not cut into short stretches).
    // The frame time that disappears with a part is what the part costs.
    //
    // Two runs of one build differ by a tenth in frame time on this kind of machine for no reason of the
    // build's (where the scheduler put the threads), which is more than most parts cost. So the same names in
    // VORTEX_LEGACY_TOGGLE are left out only every other two seconds of the run, and the perf log marks each
    // frame with which half it was in: the two halves of ONE run are compared (_scratch/perf4/toggle.py).
    // Environment variables, so nothing a server or a program sends can blank the screen.
    private static readonly string[] s_ablate = Parts("VORTEX_LEGACY_ABLATE"), s_toggle = Parts("VORTEX_LEGACY_TOGGLE");
    private static readonly double s_togglePeriod = double.TryParse(System.Environment.GetEnvironmentVariable("VORTEX_LEGACY_TOGGLE_SECONDS"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double period) && period > 0.05 ? period : 2.0;
    private static bool s_noHud, s_noWorld, s_noEntities, s_noEffects, s_no3D, s_noMsaa, s_noSun, s_noPose, s_noMove, s_noSkeleton, s_noMorph;
    private static string[] Parts(string variable) =>
        (System.Environment.GetEnvironmentVariable(variable) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private int _ablationPhase = -1;
    private Viewport.Msaa _msaaBefore;

    private void ApplyAblation()
    {
        if (s_ablate.Length == 0 && s_toggle.Length == 0) return;
        if (_sceneRoot.GetViewport() is not { } viewport) return;
        int phase = s_toggle.Length == 0 ? 0 : (int)((long)(Time.GetTicksMsec() / (s_togglePeriod * 1000.0)) & 1);
        LegacyPerfLog.Flag = (byte)phase;
        if (phase == _ablationPhase) return;
        if (_ablationPhase < 0)
        {
            _msaaBefore = viewport.Msaa3D;
            _note("VORTEX_LEGACY_ABLATE: left out of the picture: " + string.Join(",", s_ablate)
                + (s_toggle.Length == 0 ? "" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"; left out every other {s_togglePeriod:0.##} s (VORTEX_LEGACY_TOGGLE): {string.Join(",", s_toggle)}")));
        }
        _ablationPhase = phase;
        bool Out(string part) => Array.IndexOf(s_ablate, part) >= 0 || (phase == 1 && Array.IndexOf(s_toggle, part) >= 0);
        s_noHud = Out("hud"); s_noWorld = Out("world"); s_noEntities = Out("ents"); s_noEffects = Out("fx");
        s_no3D = Out("3d"); s_noMsaa = Out("msaa"); s_noSun = Out("sun"); s_noPose = Out("pose"); s_noMove = Out("move");
        s_noSkeleton = Out("skel"); s_noMorph = Out("morph");
        LegacyDrawLayer.ChunkOff = Out("hudchunk");
        viewport.Disable3D = s_no3D;
        viewport.Msaa3D = s_noMsaa ? Viewport.Msaa.Disabled : _msaaBefore;
        _drawLayer.Visible = !s_noHud;
        if (_sun is not null) _sun.Visible = !s_noSun;
    }
    private DirectionalLight3D? _sun;

    // Developer aid (VORTEX_LEGACY_MEMMAP): what this session's level holds, for the review scripts' "mem".
    private Func<string>? _memoryLine;
    private string MemoryLine() =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"proxies {_proxies.Count}, nodes {_proxyNodes}, built ahead and waiting {_prebuilt.Count}; ") + _assets.Assets.TextureGroups();

    /// <summary>The level: collision, visibility, the area grid of the program's entities.</summary>
    public BspLegacyWorld Map { get; }
    /// <summary>Model files, parsed: bounds, tags, bones, scenes, skeleton objects.</summary>
    public FormatLegacyModels ModelData { get; }
    /// <summary>The view as the program has set it for this frame.</summary>
    public LegacyViewState View { get; } = new();

    public ILegacyScene Scene => this;
    public ILegacyDraw Draw => Canvas;
    public ILegacySound Sound => this;
    public ILegacyWorld World => Map;
    public ILegacyModels Models => ModelData;
    public ILegacyEffects Effects => this;

    // ---- the numbers a status line reports -----------------------------------------------------------

    /// <summary>Entities the program submitted in the last frame that was drawn (models that could be shown or not).</summary>
    public int LastSceneEntities { get; private set; }
    /// <summary>Proxy nodes alive: models built and kept for the entities seen recently.</summary>
    public int ProxyNodes => _proxyNodes;
    /// <summary>2D draw commands recorded in the last frame, and how many were refused by the bound.</summary>
    public int LastDrawCommands { get; private set; }
    public long DrawCommandsDropped => DrawList.TotalDropped;
    public long SoundsStarted { get; private set; }
    public long EffectsSpawned { get; private set; }
    /// <summary>Effects asked for that named nothing this client can draw.</summary>
    public long EffectsUnknown { get; private set; }
    public int LastDynamicLights { get; private set; }
    /// <summary>renderscene calls after the first in a frame: views that were counted and not drawn.</summary>
    public long ExtraViewsSkipped { get; private set; }
    /// <summary>Submissions of "*N" map submodels: drawn as part of the static world, wherever the entity is.</summary>
    public long SubmodelSubmissions { get; private set; }
    public long PolygonsDrawn { get; private set; }
    public string? MapError => Map.LoadError;

    public void Attach(CsqcHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        Map.Attach(host);
        ModelData.Attach(host);
        _refdef.Reset();
        // A new program numbers its entities afresh: nothing drawn for the old one's edicts stays.
        ReleaseAllProxies();
    }

    // [T81] Which levels of a restarted recording keep the shown map, pass through, or load (KeepLoadedWorldForNextLevel).
    private readonly VortexArena.Legacy.Replay.LegacyRestartWorldKeeper _restartKeeper = new();

    /// <summary>
    /// [T81] A demo playback is restarting (a backward seek, a video capture's seek) towards level
    /// <paramref name="targetLevel"/> of the recording: the levels before it pass through without touching the
    /// shown world, and the target level keeps the map and what was built for it if it names the map being shown
    /// (LegacyRestartWorldKeeper). Any other map loads as usual. <see cref="EndRestart"/> after the seek.
    /// </summary>
    public void KeepLoadedWorldForNextLevel(int targetLevel = 0) => _restartKeeper.Arm(_state?.WorldModel, targetLevel);

    /// <summary>
    /// [T65 x T81] The restart's seek is over: a level it stopped in but only passed through (the recording held
    /// fewer stamped levels than it began) is loaded now. Returns true when it was.
    /// </summary>
    public bool EndRestart()
    {
        if (!_restartKeeper.Disarm() || _state is not { } state) return false;
        LoadLevel(state, state.WorldModel, first: false, preloaded: false);
        return true;
    }

    /// <summary>
    /// A level begins (svc_serverinfo): its map is parsed once and used three ways - collision for the
    /// program's traces, the render geometry, and the particle system's own collision. This runs inside
    /// the parse of the server's message, before the program for the level is loaded.
    /// </summary>
    public void BeginLevel(CsqcClientState state)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        Loading = true;
        _readsWaitingSince = 0;
        string map = state.WorldModel;
        // The first level of a session may find its map already loaded (BeginPreload, a local game) and its
        // files already on the worker threads; a later level starts from nothing but the loader's caches.
        bool first = _levelsBegun++ == 0;
        bool preloaded = first && _preloadedWorld is { } ready && ready == map && _mapRoot is not null;
        _preloadedWorld = null;
        // [T81] A demo's backward seek restarts the recording, which begins the level being shown again: the map, the
        // models built for it and the parsed model data stay (rebuilding them froze the frame for seconds). What
        // belonged to the old program goes - its entities (the new program numbers its own), the statics and every
        // sound (the signon sends the statics again). [T65] The levels before the target are read through without
        // loading them: their maps would be thrown away by the next serverinfo, and loading them tore down the shown
        // map, so the target level loaded again after the seek, on frames a capture cannot repeat.
        LegacyRestartLevel restart = first
            ? LegacyRestartLevel.Load
            : _restartKeeper.OnLevel(map, _mapRoot is not null && _worldError is null && !state.LevelLoadDeferred);
        if (restart != LegacyRestartLevel.Load)
        {
            ReleaseAllProxies();
            _staticEntities.Clear();
            StopAllSounds();
            _refdef.Reset();
            _note(restart == LegacyRestartLevel.Keep
                ? $"map \"{map}\" kept: the recording restarted on the level it was showing"
                : $"map \"{map}\" read through: the restarted recording is on its way to a later level");
            return;
        }
        LoadLevel(state, map, first, preloaded);
    }

    // The part of BeginLevel that loads the level's map and starts its precache (EndRestart too).
    private void LoadLevel(CsqcClientState state, string map, bool first, bool preloaded)
    {
        _assets.Assets.BeginLevel(map);
        HashSet<Resource>? prevLevelResources = null;
        if (!first)
        {
            CancelPrecache();
            prevLevelResources = new HashSet<Resource>();
            ResourceDisposer.CollectMapOwnedResources(_mapRoot, _assets.Assets, prevLevelResources);
            foreach (Material mat in _materialVariants.Values)
                ResourceDisposer.Add(prevLevelResources, mat);
            ReleaseAllProxies();
            ReleasePrebuilt();
            ModelData.ClearCache();
        }
        _staticEntities.Clear();
        StopAllSounds();
        _refdef.Reset();
        if (preloaded)
        {
            BeginPrecache(state);
            _note($"map \"{map}\" was loaded while the server was starting");
            return;
        }
        ReleaseLevelMaps(prevLevelResources);
        if (_mapRoot is not null)
        {
            _mapRoot.QueueFree();
            _mapRoot = null;
        }
        if (prevLevelResources is { Count: > 0 })
        {
            AssetSystem assets = _assets.Assets;
            SceneTree? tree = Godot.Engine.GetMainLoop() as SceneTree;
            _ = ResourceDisposer.DisposeAllAsync(tree, prevLevelResources, waitFrames: 2, onDone: count =>
            {
                if (!assets.LevelTrimDue)
                    return;
                int mats = assets.ForgetUnreferencedMaterials();
                (int texs, long bytes) = assets.ForgetUnreferencedTextures();
                assets.EndLevelTrim();
                if (count > 0 || mats > 0 || texs > 0)
                    _note(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"previous level trimmed: {count} GPU resources, {mats} materials, {texs} textures (~{bytes / 1048576.0:0} MB)"));
            });
        }

        // A level whose server announced package downloads loads its files when they are mounted
        // (LevelFilesArrived, GodotLegacyPresentation.Downloads.cs); any other level loads them now.
        _levelBsp = null;
        if (state.LevelLoadDeferred)
        {
            _note($"map \"{map}\": the server announced package downloads; the level's files are loaded when they are done");
            return;
        }
        LoadLevelFiles(state);
    }

    // Why the level's map, which the game data has, could not be loaded or drawn; null when it could.
    private string? _worldError;

    /// <summary>See <see cref="ILegacyPresentation.WorldLoadError"/>: a session that reads a reason here leaves the server with it.</summary>
    public string? WorldLoadError => _worldError;

    // The level's map: parsed once and used three ways (see BeginLevel). False if it could not be drawn - the
    // world is then collision only, or empty, and the reason has been noted.
    private bool LoadWorld(string map, string levelName)
    {
        _worldError = null;
        try
        {
            // A Quake 1 format map (BSP 29, BSP2, 2PSB, Half-Life) has its own loader: GodotLegacyPresentation.Q1.cs.
            if (IsQ1Map(map)) return LoadQ1World(map, levelName);
            BspData? bsp = _assets.ReadBsp(map);
            if (bsp is null)
            {
                Map.LoadMap(map);
                _note($"map \"{map}\" could not be parsed: {Map.LoadError}");
                // The file is there and is not a map this client reads: the level is not entered (WorldLoadError).
                _worldError = Map.LoadError ?? $"map \"{map}\" could not be parsed";
                return false;
            }
            // One collision build, the DarkPlaces-exact one (curved surfaces as coarse triangles, as a
            // Xonotic server collides). Building the native slab form here first only had it thrown
            // away and rebuilt inside UseMap.
            Map.UseMap(map, bsp);

            // The client draws the world it loaded locally (VF_DRAWWORLD): model 0 only. Every "*N" submodel (a
            // door, a platform, a gametype-only wall) is an entity's model and is built when one is submitted
            // (BuildSubmodel), so it moves with its entity and is not there when nothing submits it.
            // The windows of warpzones are the exception: they stand still, and the renderer that shows the view
            // behind them looks for them in the level (GodotLegacyPresentation.Warpzones.cs).
            LegacyWarpzones warpzones = LegacyWarpzones.From(bsp);
            HashSet<int> submodels = warpzones.EntityModels(bsp.Models.Length);
            _levelBsp = bsp;
            _levelMaps.Add(bsp);
            _levelName = levelName;
            // The world's lightmap atlas is kept for the level: every door and platform built later draws from
            // the same texture instead of packing and uploading its own copy of the pages it touches.
            MapLoader.SharedLightmapAtlases = _levelAtlases;
            AssetSystem.WorldScope = true;   // what the level's own geometry asks for may be forgotten after the next level change
            try { _mapRoot = MapLoader.BuildMap(bsp, _assets.Assets, levelName, submodels); }
            finally
            {
                MapLoader.SharedLightmapAtlases = null;
                AssetSystem.WorldScope = false;
            }
            _sceneRoot.AddChild(_mapRoot);
            AttachWarpzones(bsp, warpzones);
            // Particles collide with the same world the game does.
            if (Map.Collision is { } collision) _effects.SetCollisionWorld(collision);
            _effects.SetDecalGeometry(bsp);
            ModelLighting.ApplyMap(bsp.LightGrid);
            ShadowSettings.ResetLevel();
            ApplyEnvironment(bsp);
            // Every door and platform now, under the loading screen, instead of each on the frame it is first seen.
            long submodelsBegan = LegacyPerfLog.Stamp();
            (int submodels2, double submodelSeconds) = PrebuildSubmodels();
            LegacyPerfLog.Event($"precache: {submodels2} map submodels built ahead", submodelsBegan);
            _note(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"map \"{map}\" loaded: {bsp.Models.Length} models, {bsp.Faces.Length} faces; {submodels2} submodels built ahead in {submodelSeconds:0.00} s"));
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A map from a server's download directory is as untrusted as anything else it sends.
            _note($"map \"{map}\" failed to build ({e.GetType().Name}: {e.Message}); falling back to collision only");
            LegacyLog.Write(e.ToString());
            Map.LoadMap(map);
            _worldError = $"map \"{map}\" could not be built for drawing ({e.GetType().Name}: {e.Message})";
            return false;
        }
    }

    // The sky, fog and tone mapping of the level: the same settings the native client applies (NetGame.AddLight).
    private void ApplyEnvironment(BspData bsp)
    {
        if (_environment is null)
        {
            _environment = new WorldEnvironment { Name = "WorldEnvironment" };
            _sceneRoot.AddChild(_environment);
            _sun = new DirectionalLight3D { Name = "Sun", RotationDegrees = new Vector3(-50f, -30f, 0f), ShadowEnabled = false };
            _sceneRoot.AddChild(_sun);
        }
        Sky sky = SkyboxLoader.TryBuild(bsp, _assets.Assets) ?? new Sky
        {
            SkyMaterial = new ProceduralSkyMaterial(),
            ProcessMode = Sky.ProcessModeEnum.Quality,
            RadianceSize = DisplayFramebuffer.Active ? Sky.RadianceSizeEnum.Size32 : Sky.RadianceSizeEnum.Size256,
        };
        Godot.Environment env = new()
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = sky,
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            AmbientLightEnergy = 0.6f,
            TonemapMode = Godot.Environment.ToneMapper.Linear,
        };
        MapLoader.ApplyFog(env, bsp);
        ApplyDisplayBuffer(env, bsp.LightGrid is not null);
        Client.Particles.ParticleFog.Apply(env);
        Godot.Environment? prevEnv = _environment.Environment;
        _environment.Environment = env;
        if (prevEnv is not null && !ReferenceEquals(prevEnv, env) && GodotObject.IsInstanceValid(prevEnv))
        {
            Sky? prevSky = prevEnv.Sky;
            prevEnv.Sky = null;
            SkyboxLoader.DisposeSky(prevSky);
            prevEnv.Dispose();
        }
    }

    /// <summary>
    /// Before CSQC_UpdateView: the engine's own view for this frame (what clearscene restores), and
    /// every per-frame list emptied.
    /// </summary>
    /// <param name="pixelSize">The window in pixels (vid.mode.width / height).</param>
    /// <param name="time">cl.time.</param>
    public void BeginFrame(Vector2 pixelSize, double time)
    {
        _oldTime = _time;
        _time = time;
        // rsurface.shadertime for the world: the surface shaders of the session animate on its clock.
        RenderingServer.GlobalShaderParameterSet(DpSurfaceShader.TimeUniform, (float)time);
        ApplyLightStyle(time);
        UpdateQ1Frame(time);   // a Quake 1 format level: light styles, animated textures
        View.ConWidth = Math.Max(1, _cvars.GetFloat("vid_conwidth"));
        View.ConHeight = Math.Max(1, _cvars.GetFloat("vid_conheight"));
        View.EngineDrawWorld = !_cvars.Has("r_drawworld") || _cvars.GetFloat("r_drawworld") != 0;

        QcVector eye = default, angles = default;
        float zoom = 1;
        if (_state is { } state)
        {
            // V_CalcRefdef's starting point: the view entity's origin raised by STAT_VIEWHEIGHT.
            eye = state.ViewEntityOrigin;
            eye.Z += state.Stats[StatViewHeight];
            angles = state.ViewAngles;
            zoom = state.ViewZoom > 0 ? state.ViewZoom : 1f;
        }
        float fov = _cvars.Has("fov") ? _cvars.GetFloat("fov") : 90;
        View.SetEngineView(pixelSize.X, pixelSize.Y, eye, angles, fov, zoom);
        View.Reset();

        Canvas.ConWidth = View.ConWidth;
        Canvas.ConHeight = View.ConHeight;
        Canvas.PixelWidth = pixelSize.X;
        Canvas.PixelHeight = pixelSize.Y;
        Canvas.ReadTextCvars(name => _cvars.Has(name) ? _cvars.GetFloat(name) : null);
        DrawList.Clear();
        BeginSceneFrame();
        BeginEffectsFrame();
    }

    /// <summary>After CSQC_UpdateView: sweep what was not submitted, hand the 2D list to its canvas, move the listener.</summary>
    public void EndFrame()
    {
        EndSceneFrame();
        LastDrawCommands = DrawList.Count;
        ApplyAblation();
        // [T81] A camera director's view is not the recorded player's eye: no HUD over it.
        if (s_noHud || !VortexArena.Legacy.Replay.LegacyCameraView.ShowsHud(CameraOverridden)) DrawList.Clear();
        _drawLayer.Present(Canvas);
        UpdateSounds();
    }

    /// <summary>Stops everything audible and drops every node: the session is over.</summary>
    public void Shutdown() => Shutdown(collectInto: null);

    /// <summary>Stops everything audible, detaches the environment, clears level/static registries, and optionally
    /// collects every session-owned GPU resource into <paramref name="collectInto"/> for deferred owner-first disposal.</summary>
    internal void Shutdown(HashSet<Resource>? collectInto)
    {
        CancelPrecache();
        StopAllSounds();
        ReleaseDpSound();
        if (collectInto is not null)
        {
            ResourceDisposer.CollectSceneResources(_sceneRoot, collectInto);
            ResourceDisposer.CollectSceneResources(_mapRoot, collectInto);
            ResourceDisposer.AddMesh(collectInto, _polygonMesh);
            foreach (ShaderMaterial mat in _polygonMaterials.Values)
                ResourceDisposer.Add(collectInto, mat);
            foreach (Material mat in _materialVariants.Values)
                ResourceDisposer.Add(collectInto, mat);
            SharedMeshCache.ClearScope(_assets, collectInto);
        }
        else
        {
            SharedMeshCache.ClearScope(_assets);
        }
        if (_environment is not null && GodotObject.IsInstanceValid(_environment))
            _environment.Environment = null;
        if (_polygonMesh is not null && GodotObject.IsInstanceValid(_polygonMesh) && _polygonMesh.GetSurfaceCount() > 0)
            _polygonMesh.ClearSurfaces();
        _polygonMaterials.Clear();
        ReleaseAllProxies();
        ReleasePrebuilt();
        ReleaseLevelMaps(collectInto);
        if (collectInto is not null)
        {
            Canvas.CollectResources(collectInto);
            _drawLayer.ReleaseResources(collectInto);
        }
        else
        {
            DrawList.Clear();
            _drawLayer.Present(Canvas);
        }
        _mapRoot = null;
        _mapRootShownFor = null;
        _environment = null;
        _sun = null;
        DpDynamicLightBuffer.ClearWorldCells();
        ShadowSettings.ResetLevel();
        ModelLighting.Clear();
        RestoreNativeColour();
        _host = null;
        if (_memoryLine is not null && LegacyData.LevelReport == _memoryLine) LegacyData.LevelReport = null;
        _memoryLine = null;
    }

    // The map loader keeps the lightmap pages it uploaded in a process-wide cache keyed by the parsed map - and
    // with them the parsed map. A level this session is done with (and every per-submodel view of it, each of
    // which got pages of its own) is taken out, or each level ever played stays in memory.
    private void ReleaseLevelMaps(HashSet<Resource>? collectInto = null)
    {
        ReleaseWarpzones();
        ReleasePrebuiltSubmodels();
        int pages = 0;
        foreach (BspData map in _levelMaps)
        {
            if (collectInto is not null)
            {
                int before = collectInto.Count;
                MapLoader.CollectResources(map, null, null, collectInto);
                pages += collectInto.Count - before;
            }
            else
                pages += MapLoader.ReleaseLightmaps(map);
        }
        if (_levelMaps.Count > 0) _note($"level released: {_levelMaps.Count} map views, {pages} lightmap pages forgotten");
        _levelMaps.Clear();
        if (collectInto is not null)
        {
            for (int i = 0; i < _levelAtlases.Count; i++)
            {
                if (_levelAtlases[i] is MapLoader.LightmapAtlas atlas)
                {
                    ResourceDisposer.Add(collectInto, atlas.Lightmap);
                    ResourceDisposer.Add(collectInto, atlas.Deluxe);
                    ResourceDisposer.Add(collectInto, atlas.DeluxeTangent);
                }
            }
        }
        _levelAtlases.Clear();
        _levelBsp = null;
        ReleaseQ1Level();
        foreach (Image image in _submodelImages.Values) image.Dispose();
        _submodelImages.Clear();
    }

    private readonly List<BspData> _levelMaps = new();
    private readonly List<object> _levelAtlases = new();

    // ---- small conversions shared by the partial files ------------------------------------------------

    private static NVec3 N(QcVector v) => new(v.X, v.Y, v.Z);
    private static Vector3 G(QcVector v) => Coords.ToGodot(new NVec3(v.X, v.Y, v.Z));
    private static Vector3 G(NVec3 v) => Coords.ToGodot(v);

    private static bool Finite(QcVector v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    private static bool Finite(NVec3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
