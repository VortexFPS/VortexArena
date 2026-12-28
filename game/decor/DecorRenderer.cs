using System;
using System.Linq;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using VortexArena.Formats.Lighting;
using VortexArena.Game.Editor.Hud;
using VortexArena.Game.Loaders;
using VortexArena.Game.Vmap;
using NVec2 = System.Numerics.Vector2;
using NVec3 = System.Numerics.Vector3;
using NVec4 = System.Numerics.Vector4;

namespace VortexArena.Game.Decor;

/// <summary>
/// Live Godot 3D procedural decoration renderer for Phase 4 D17 (Theme Lighting, Sky, Fog &amp; Decoration
/// Meshes) plus D14 "What is solid" and Hold-C / V split-wipe visual compare modes
/// (overhaul plan §11.4, §11.5, §11.6, §11.8, Mockup 10).
///
/// <para><b>Architecture &amp; Guarantees:</b></para>
/// <list type="bullet">
///   <item><b>No <c>_Process</c>:</b> work happens on <see cref="ApplySolution"/>, <see cref="SetCompareMode"/>,
///     <see cref="SetSplitWipeX"/>, <see cref="HighlightPiece"/>, and <see cref="Clear"/>. Only a solution begun with
///     <c>overFrames</c> needs its owner to call <see cref="ContinueBuild"/> each frame until it is shown.</item>
///   <item><b>Strict D14 collision parity:</b> EVERY mesh emitted by this node is render-only. Zero physics or
///     collision bodies (<c>StaticBody3D</c>/<c>CollisionShape3D</c>) are ever created.</item>
///   <item><b>Room-grouped draw-call batching:</b> kit geometry pieces are merged per
///     <c>(RoomId, MaterialName, ColorGradeHash, IsSoft, IsGlass)</c> via <see cref="DecorMeshBatcher"/> so
///     each room renders in minimal <see cref="ArrayMesh"/> draw calls.</item>
///   <item><b>Reversible atmosphere:</b> captures the scene's original <see cref="Godot.Environment"/> and
///     <see cref="DirectionalLight3D"/> state before applying a variant's sky, sun, ambient, and fog, and
///     restores them 100% cleanly on <see cref="Clear"/>, <see cref="DecorCompareMode.OriginalHoldC"/>,
///     <see cref="DecorCompareMode.SolidCollisionView"/>, or tree exit.</item>
///   <item><b>P3 lightmap bake bridge:</b> exposes <see cref="GetBakeLights"/> so background P3 lightmap baking
///     includes every theme fixture light, stained-glass tinted window light, fairness fill light, and sun.</item>
/// </list>
/// </summary>
public sealed partial class DecorRenderer : Node3D
{
    private static readonly Color SolidCollisionTint = new(0.68f, 0.77f, 0.86f, 1f);
    private static readonly Color GhostDecorWireColor = new(0.95f, 0.65f, 0.22f, 0.28f);

    private readonly struct SavedEnvironmentState
    {
        public readonly Godot.Environment Env;
        public readonly Godot.Environment.BGMode BackgroundMode;
        public readonly Sky? Sky;
        public readonly Godot.Environment.AmbientSource AmbientLightSource;
        public readonly Color AmbientLightColor;
        public readonly float AmbientLightEnergy;
        public readonly bool FogEnabled;
        public readonly Color FogLightColor;
        public readonly float FogDensity;
        public readonly float FogSkyAffect;
        public readonly Godot.Environment.ToneMapper Tonemapper;
        public readonly bool AmbientOcclusionEnabled;
        public readonly bool Reflections;
        public readonly bool SdfgiEnabled;

        public SavedEnvironmentState(Godot.Environment env)
        {
            Env = env;
            BackgroundMode = env.BackgroundMode;
            Sky = env.Sky;
            AmbientLightSource = env.AmbientLightSource;
            AmbientLightColor = env.AmbientLightColor;
            AmbientLightEnergy = env.AmbientLightEnergy;
            FogEnabled = env.FogEnabled;
            FogLightColor = env.FogLightColor;
            FogDensity = env.FogDensity;
            FogSkyAffect = env.FogSkyAffect;
            Tonemapper = env.TonemapMode;
            AmbientOcclusionEnabled = env.SsaoEnabled;
            Reflections = env.SsrEnabled;
            SdfgiEnabled = env.SdfgiEnabled;
        }

        public void Restore()
        {
            if (!GodotObject.IsInstanceValid(Env))
                return;
            Env.BackgroundMode = BackgroundMode;
            Env.Sky = Sky;
            Env.AmbientLightSource = AmbientLightSource;
            Env.AmbientLightColor = AmbientLightColor;
            Env.AmbientLightEnergy = AmbientLightEnergy;
            Env.FogEnabled = FogEnabled;
            Env.FogLightColor = FogLightColor;
            Env.FogDensity = FogDensity;
            Env.FogSkyAffect = FogSkyAffect;
            Env.TonemapMode = Tonemapper;
            Env.SsaoEnabled = AmbientOcclusionEnabled;
            Env.SsrEnabled = Reflections;
            Env.SdfgiEnabled = SdfgiEnabled;
        }
    }

    private readonly struct SavedSunState
    {
        public readonly DirectionalLight3D Sun;
        public readonly bool Visible;
        public readonly Color LightColor;
        public readonly float LightEnergy;
        public readonly Transform3D Transform;
        public readonly bool ShadowEnabled;
        public readonly float ShadowDistance;

        public SavedSunState(DirectionalLight3D sun)
        {
            Sun = sun;
            Visible = sun.Visible;
            LightColor = sun.LightColor;
            LightEnergy = sun.LightEnergy;
            Transform = sun.Transform;
            ShadowEnabled = sun.ShadowEnabled;
            ShadowDistance = sun.DirectionalShadowMaxDistance;
        }

        public void Restore()
        {
            if (!GodotObject.IsInstanceValid(Sun))
                return;
            Sun.Visible = Visible;
            Sun.LightColor = LightColor;
            Sun.LightEnergy = LightEnergy;
            Sun.Transform = Transform;
            Sun.ShadowEnabled = ShadowEnabled;
            Sun.DirectionalShadowMaxDistance = ShadowDistance;
        }
    }

    private readonly DecorCompareState _compareState = new();
    private readonly Dictionary<string, Sky?> _skyCache = new(StringComparer.OrdinalIgnoreCase);

    private Node3D? _solidDiagnosticRoot;
    private Node3D? _highlightRoot;

    private Godot.Environment? _targetEnv;
    private DirectionalLight3D? _targetSun;
    private SavedEnvironmentState? _savedEnv;
    private SavedSunState? _savedSun;
    private uint? _sceneSunLayers;
    private bool _atmosphereApplied;
    private bool _atmosphereDeferred;
    public bool ControlsSceneLighting => _atmosphereApplied && !_lightingConfig.PreserveOriginalMapLights;
    private bool _solidDiagnosticBuilt;

    private bool _cutawayEnabled;
    private float _cutawayYMax = 1e9f;

    /// <summary>Current rendered <see cref="DecorSolution"/>, or null when cleared.</summary>
    public DecorSolution? CurrentSolution => _solution;

    /// <summary>Current deterministic preview/bake lighting configuration derived from <see cref="CurrentSolution"/>.</summary>
    public DecorLightingPreviewConfig LightingConfig => _lightingConfig;

    /// <summary>Current compare/diagnostic mode state (<see cref="DecorCompareMode"/> and split-wipe X).</summary>
    public DecorCompareState CompareState => _compareState;

    /// <summary>Active compare mode shorthand.</summary>
    public DecorCompareMode CompareMode => _compareState.ActiveMode;

    /// <summary>Current horizontal split-wipe coordinate in <c>[0.02, 0.98]</c>.</summary>
    public float SplitWipeX => _compareState.SplitX;

    /// <summary>Resolved per-<see cref="DecorSolvedSurface.SurfaceRunId"/> <see cref="ShaderMaterial"/>s with D2 blend masks.</summary>
    public IReadOnlyDictionary<int, ShaderMaterial> ResolvedSurfaceMaterials => _resolvedSurfaceMaterials;

    /// <summary>Resolved per-brush-face <see cref="ShaderMaterial"/> lookup for direct surface consumers.</summary>
    public IReadOnlyDictionary<(int BrushId, int FaceIndex), ShaderMaterial> ResolvedFaceMaterials => _resolvedFaceMaterials;

    /// <summary>Every live <see cref="EditorDecorShader"/> material managed by this renderer (pieces + surfaces).</summary>
    public IReadOnlyList<ShaderMaterial> ActiveMaterials => _activeMaterials;

    /// <summary>True when a decorated theme is actively rendered and owns the scene sky and fog.</summary>
    internal bool OwnsThemeAtmosphere => _compareState.UsesThemeAtmosphere && _solution is not null;

    /// <summary>Raised whenever <see cref="SetCompareMode"/> or <see cref="SetSplitWipeX"/> updates compare state.</summary>
    public event Action<DecorCompareMode, float>? CompareStateChanged;

    public DecorRenderer()
    {
        Name = "DecorRenderer";
        EnsureContainerNodes();
    }

    public override void _Ready()
    {
        EnsureContainerNodes();
    }

    public override void _ExitTree()
    {
        CancelBuild();
        _picture.Shading?.Cancel();
        RestoreAtmosphere();
        Sky? preservedSky = _savedEnv?.Sky;
        Sky? liveSky = _targetEnv is not null && GodotObject.IsInstanceValid(_targetEnv) ? _targetEnv.Sky : null;
        foreach (Sky? sky in _skyCache.Values)
            if (sky is not null && !ReferenceEquals(sky, preservedSky) && !ReferenceEquals(sky, liveSky))
                SkyboxLoader.DisposeSky(sky);
        _skyCache.Clear();
        Discard(_picture, keep: null);
        _picture = new Picture();
        VmapMapBuilder.ShowCoveredFaces(true);
    }

    // =============================================================================================
    //  Public API — Solution Application, Clear, Atmosphere Binding
    // =============================================================================================

    /// <summary>
    /// Bind the host scene's <see cref="Godot.Environment"/> and optional <see cref="DirectionalLight3D"/>
    /// so variant sky, sun, ambient, and fog changes apply and restore cleanly.
    /// </summary>
    public void BindSceneAtmosphere(Godot.Environment? worldEnvironment, DirectionalLight3D? sceneSun = null)
    {
        _atmosphereDeferred = false;
        if (!ReferenceEquals(_targetEnv, worldEnvironment) || !ReferenceEquals(_targetSun, sceneSun))
            RestoreAtmosphere();

        _targetEnv = worldEnvironment;
        _targetSun = sceneSun;

        if (_solution is not null && _compareState.UsesThemeAtmosphere)
            ApplyAtmosphere(_lightingConfig);
    }

    /// <summary>
    /// Render an entire <see cref="DecorSolution"/> into the live 3D scene:
    /// batched kit geometry pieces (render-only, zero collision), colour-graded/weathered surface overlays
    /// with D2 blend-mask textures, budgeted real-time preview lights, and variant sky/sun/ambient/fog.
    /// </summary>
    public void ApplySolution(
        DecorSolution? solution,
        VmapDocument? doc = null,
        AssetSystem? assets = null,
        Godot.Environment? worldEnvironment = null,
        DirectionalLight3D? sceneSun = null,
        bool keepCustomLights = false,
        int maxDynamicPreviewLights = DecorLightingPreviewConfig.DefaultMaxDynamicPreviewLights,
        IReadOnlySet<int>? authoredLightRoomIds = null,
        float previewBrightnessScale = 1f,
        VmapBakedCache? baked = null,
        float unlitAmbientFloor = 0f)
        => ApplySolution(solution, null, doc, assets, worldEnvironment, sceneSun, keepCustomLights,
            maxDynamicPreviewLights, authoredLightRoomIds, previewBrightnessScale, baked,
            unlitAmbientFloor: unlitAmbientFloor);

    /// <param name="prepared">Work already done for this solution, or null to do it here and now.</param>
    /// <param name="overFrames">Keep the present picture and build this one out of sight, a little each time
    /// <see cref="ContinueBuild"/> is called.</param>
    internal void ApplySolution(
        DecorSolution? solution,
        Prepared? prepared,
        VmapDocument? doc,
        AssetSystem? assets = null,
        Godot.Environment? worldEnvironment = null,
        DirectionalLight3D? sceneSun = null,
        bool keepCustomLights = false,
        int maxDynamicPreviewLights = DecorLightingPreviewConfig.DefaultMaxDynamicPreviewLights,
        IReadOnlySet<int>? authoredLightRoomIds = null,
        float previewBrightnessScale = 1f,
        VmapBakedCache? baked = null,
        bool overFrames = false,
        bool editable = false,
        bool deferAtmosphere = false,
        float unlitAmbientFloor = 0f)
    {
        EnsureContainerNodes();

        _atmosphereDeferred = deferAtmosphere && worldEnvironment is null && sceneSun is null;
        if (worldEnvironment is not null || sceneSun is not null)
            BindSceneAtmosphere(worldEnvironment ?? _targetEnv, sceneSun ?? _targetSun);
        else if (!_atmosphereDeferred)
            TryAutoDiscoverAtmosphere();

        var lighting = MapLighting.Read(doc);
        if (solution is null || lighting.Path == LightingPath.Q3Map2)
        {
            Clear();
            return;
        }

        // Standalone review scenes skip Main's registration of dp_framebuffer.
        WorldTint.EnsureRegistered();
        bool enhanced = lighting.Path == LightingPath.Enhanced;
        if (enhanced)
            maxDynamicPreviewLights = keepCustomLights ? 0 : Math.Min(maxDynamicPreviewLights, lighting.Lights);
        else
            maxDynamicPreviewLights = DecorRoomLight.ResolveLegacyDynamicLightBudget(maxDynamicPreviewLights, editable);
        Func<DecorSolution, DecorLightingPreviewConfig> lightingFor = shown => DecorLightingPreviewConfig.Build(
            shown,
            keepCustomLights: keepCustomLights,
            maxDynamicPreviewLights: maxDynamicPreviewLights,
            authoredLightRoomIds: authoredLightRoomIds,
            brightnessScale: previewBrightnessScale);
        var config = lightingFor(solution);

        // The map's lighting settings can change while a preview is being prepared.
        bool surroundings = MirrorsRooms(lighting) && !config.PreserveOriginalMapLights;
        if (prepared is null || !ReferenceEquals(prepared.Solution, solution) || prepared.Lighting != lighting ||
            surroundings && !prepared.HasSurroundings)
            prepared = Prepared.Build(solution, doc, lighting, surroundings, baked);

        float clampedUnlitFloor = float.IsFinite(unlitAmbientFloor) && unlitAmbientFloor > 0f
            ? Math.Clamp(unlitAmbientFloor, 0f, 1.5f)
            : 0f;
        var next = new Picture
        {
            Solution = solution,
            Document = doc,
            Assets = assets,
            MapLighting = lighting,
            Editable = editable,
            UnlitAmbientFloor = clampedUnlitFloor,
            LightingConfig = config,
            LightingFor = lightingFor,
            Prepared = prepared,
            Finishes = prepared.Walls,
            Skins = prepared.Skins,
            Former = prepared.Former,
            Skylights = prepared.Skylights,
        };
        foreach (var (id, piece) in PiecesById(solution.Pieces.Concat(prepared.Former))) next.PiecesById[id] = piece;
        next.SunlitRooms.UnionWith(prepared.SunlitRooms);
        Begin(next, surroundings, overFrames);
    }

    /// <summary>
    /// Everything a picture needs from the GPU, in pieces small enough to spread over frames. A step yields false
    /// while it can only wait for the worker.
    /// </summary>
    private IEnumerable<bool> BuildSteps(Prepared prepared, bool surroundings, bool overFrames)
    {
        var skins = prepared.Skins;
        if (overFrames && _assets is { } assets)
        {
            // Keep Shader creation on the main thread when the editor's load-time PSO warm did not already run.
            if (!_shadersWarmed)
            {
                foreach (var shader in (ReadOnlySpan<Shader>)[EditorDecorShader.FixedLitInstance, EditorDecorShader.LitInstance,
                    EditorDecorShader.DoubleSidedLitInstance, EditorDecorShader.TranslucentGlassInstance,
                    EditorDecorShader.CutoutShadowInstance, ContactShadowShader, ScatterShadowShader, AirShader])
                    shader.GetShaderUniformList();
                _shadersWarmed = true;
            }
            string skyId = _lightingConfig.SkyId ?? "";
            bool wantsSky = _compareState.UsesThemeAtmosphere && skyId.Length != 0 && !_skyCache.ContainsKey(skyId);
            var files = Task.Run(() => LoadFiles(prepared, assets, wantsSky ? skyId : null));
            while (!files.IsCompleted) yield return false;
            // The steps below load whatever is still missing.
            if (files.Exception is { } problem)
                GD.Print($"[Decor] could not load theme files ahead: {problem.InnerException?.Message}");
            else if (wantsSky)
                _skyCache[skyId] = files.Result is { } preparedSky ? SkyboxLoader.BuildFromPrepared(preparedSky) : null;
            yield return true;
        }
        if (prepared.Contact is { } contact)
        {
            BindContact(contact);
            yield return true;
        }

        // 1. Batched kit geometry meshes (1 draw call per unique material/grade/flags per room).
        using (LoadTimeline.Phase("decor.kit.upload"))
            foreach (bool step in BuildKitGeometryNodes(prepared.Kits, _assets, prepared.Keys)) yield return step;
        using (LoadTimeline.Phase("decor.scatter.upload"))
            BuildScatterContacts(prepared.Solution, prepared.Scatter);
        yield return true;

        // 2. Surface material / weathering overlays + ResolvedSurfaceMaterials dictionary.
        using (LoadTimeline.Phase("decor.skin.upload"))
            foreach (bool step in BuildSurfaceMaterialsAndOverlays(prepared.Solution, _document, _assets, prepared))
                yield return step;

        // 3. Budgeted dynamic preview lights + complete P3 bake light config.
        _airTrace ??= prepared.Air;
        using (LoadTimeline.Phase("decor.lighting"))
            BuildDynamicPreviewLights(_lightingConfig, skins);
        if (!prepared.Solution.CanBeEdited) _airTrace = null;
        yield return true;
        if (surroundings)
        {
            using (LoadTimeline.Phase("decor.reflections.upload"))
                ShowSurroundings(prepared);
            yield return true;
        }
        int foldedBaked = 0;
        foreach (var mat in _surfaceMaterials)
            if (LightSurface(mat)) foldedBaked++;
        if (Enhanced && MirrorsRooms(_mapLighting) && !_editable && foldedBaked > 0)
            GD.Print($"[MapLighting] baked-only shading folded on {foldedBaked}/{_surfaceMaterials.Count} Balanced materials");
        if (skins.Length > 0) BuildContactShadows();
        // Every switch of a material is set now, so it can get the shader for exactly those.
        List<(ShaderMaterial Mat, bool IsSurface)>? newExactShaders = null;
        if (_compareState.ActiveMode == DecorCompareMode.Decorated)
            using (LoadTimeline.Phase("decor.shaders"))
                for (int i = 0; i < _activeMaterials.Count; i++)
                {
                    int known = EditorDecorShader.ExactCount;
                    ShaderMaterial mat = _activeMaterials[i];
                    EditorDecorShader.ApplyDiagnosticOverlay(mat, EditorDecorOverlayMode.None, Colors.White,
                        _cutawayEnabled, _cutawayYMax);
                    if (EditorDecorShader.ExactCount != known)
                    {
                        if (overFrames && DisplayServer.GetName() != "headless")
                            (newExactShaders ??= new()).Add((mat, _surfaceMaterials.Contains(mat)));
                        yield return true;
                    }
                }
        GD.Print($"[Decor] {_activeMaterials.Count} materials, {EditorDecorShader.ExactCount} shaders");
        if (newExactShaders is { Count: > 0 } && IsInsideTree())
        {
            // Specialized ExactShaders were just created while _piecesRoot/_surfacesRoot are hidden, so Godot
            // would otherwise compile all of them synchronously on the single ShowBuilt() frame (>=4 s stall).
            // Warm them 1 per frame through an offscreen shared-World3D GpuWarmPass before unhiding the picture.
            var warmExact = BuildExactShaderWarmupNodes(newExactShaders);
            if (warmExact.Count > 0)
            {
                bool warmDone = false;
                if (Enhanced)
                    Client.GpuWarmPass.TagEditorPostFxWarmNodes(warmExact);
                Client.GpuWarmPass pass = Client.GpuWarmPass.WarmNodes(
                    this,
                    warmExact,
                    () =>
                    {
                        if (warmDone) return;
                        warmDone = true;
                        FreeExactWarmupNodes(warmExact);
                    },
                    warmEditorPostProcess: false,
                    allowLiveSceneMutation: false,
                    maxNodesPerFrame: 1);
                try
                {
                    while (!warmDone && GodotObject.IsInstanceValid(pass))
                        yield return false;
                }
                finally
                {
                    if (!warmDone)
                    {
                        warmDone = true;
                        if (GodotObject.IsInstanceValid(pass))
                            pass.QueueFree();
                        FreeExactWarmupNodes(warmExact);
                    }
                }
            }
        }
        if (_compareState.UsesThemeAtmosphere) SkyOf(_lightingConfig);
        yield return true;
    }

    private static readonly StringName ParamFloorPlan = "floor_plan";
    private static readonly StringName ParamSurfaceLevels = "surface_levels";
    private static readonly StringName ParamSurfaceAttributes = "surface_attributes";

    private static List<Node3D> BuildExactShaderWarmupNodes(List<(ShaderMaterial Mat, bool IsSurface)> entries)
    {
        var nodes = new List<Node3D>(entries.Count);
        ArrayMesh? kitTri = null;
        ArrayMesh? skinTri = null;
        ArrayMesh? skinPlanTri = null;
        ArrayMesh? skinAttrPlanTri = null;
        for (int i = 0; i < entries.Count; i++)
        {
            var (mat, isSurface) = entries[i];
            if (!GodotObject.IsInstanceValid(mat))
                continue;
            ArrayMesh mesh;
            if (!isSurface)
            {
                mesh = kitTri ??= BuildWarmupTriangle(withNormal: true, withUv: true, withUv2: true, withColor: true, withPlan: false);
            }
            else
            {
                bool hasPlan = mat.GetShaderParameter(ParamFloorPlan).AsBool()
                    || mat.GetShaderParameter(ParamSurfaceLevels).AsBool();
                bool hasAttr = mat.GetShaderParameter(ParamSurfaceAttributes).AsBool();
                mesh = (hasPlan, hasAttr) switch
                {
                    (true, true) => skinAttrPlanTri ??= BuildWarmupTriangle(withNormal: true, withUv: true, withUv2: true, withColor: true, withPlan: true),
                    (true, false) => skinPlanTri ??= BuildWarmupTriangle(withNormal: true, withUv: true, withUv2: true, withColor: false, withPlan: true),
                    (false, true) => kitTri ??= BuildWarmupTriangle(withNormal: true, withUv: true, withUv2: true, withColor: true, withPlan: false),
                    _ => skinTri ??= BuildWarmupTriangle(withNormal: true, withUv: true, withUv2: true, withColor: false, withPlan: false),
                };
            }
            nodes.Add(new MeshInstance3D
            {
                Name = $"WarmExactDecor_{i}",
                Mesh = mesh,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                Layers = EditorLighting.WorldLayerMask,
            });
        }
        return nodes;
    }

    private static void FreeExactWarmupNodes(List<Node3D> nodes)
    {
        var meshes = new HashSet<Mesh>();
        for (int i = 0; i < nodes.Count; i++)
        {
            if (!GodotObject.IsInstanceValid(nodes[i]))
                continue;
            if (nodes[i].GetParent() is { } parent)
                parent.RemoveChild(nodes[i]);
            if (nodes[i] is MeshInstance3D mi)
            {
                if (mi.Mesh is { } m) meshes.Add(m);
                mi.Mesh = null;
                mi.MaterialOverride = null;
            }
            nodes[i].QueueFree();
        }
        foreach (Mesh m in meshes)
            if (GodotObject.IsInstanceValid(m))
                m.Dispose();
    }

    /// <summary>Whether a map with these settings mirrors its rooms in what shines. Fast does not.</summary>
    internal static bool MirrorsRooms(MapLighting lighting) =>
        lighting.Path == LightingPath.Enhanced && lighting.Quality > 0 && EnhancedShadows.Forward;

    /// <summary>Prepare the theme's textures, patterns and sky faces on a worker, into the caches the steps use.</summary>
    private static SkyboxLoader.PreparedFaces? LoadFiles(Prepared prepared, AssetSystem assets, string? skyId)
    {
        foreach (var set in prepared.Materials.Keys) MaterialMapsOf(set, prepared);
        LoadSurfaces(prepared);
        WeatherAtlas();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in prepared.Kits.Batches) names.Add(batch.MaterialName ?? "");
        foreach (var run in prepared.Solution.Surfaces)
        {
            names.Add(run.ResolvedMaterial.BaseTexture ?? "");
            names.Add(run.Finish.Texture ?? "");
            foreach (var layer in run.ResolvedMaterial.OverlayLayers) names.Add(layer.Texture ?? "");
        }
        foreach (string name in names)
            if (!name.StartsWith('$')) // engine images are made on the main thread
                ResolveTextures(assets, name, out _, out _, out _, out _, out _);
        return skyId is null ? null : SkyboxLoader.PreloadFacesByName(skyId, assets, maxDop: 2);
    }

    private static volatile bool _shadersWarmed;

    private static Shader SharedShader(ref Shader? field, string code)
    {
        if (Volatile.Read(ref field) is { } shader) return shader;
        shader = new Shader { Code = code };
        return Interlocked.CompareExchange(ref field, shader, null) ?? shader;
    }

    /// <summary>
    /// Build tiny 1-triangle warmup nodes for every decoration shader and vertex layout so
    /// <see cref="Client.GpuWarmPass"/> compiles their Vulkan pipelines behind the editor's loading screen
    /// instead of stalling the first theme click.
    /// </summary>
    internal static List<Node3D> BuildWarmupInstances()
    {
        var list = new List<Node3D>(16);
        if (DisplayServer.GetName() == "headless")
            return list;

        WorldTint.EnsureRegistered();
        _shadersWarmed = true;

        var kitTri = BuildWarmupTriangle(withNormal: true, withUv: true, withUv2: true, withColor: true, withPlan: false);
        var skinTri = BuildWarmupTriangle(withNormal: true, withUv: true, withUv2: true, withColor: false, withPlan: false);
        var skinPlanTri = BuildWarmupTriangle(withNormal: true, withUv: true, withUv2: true, withColor: false, withPlan: true);
        var skinAttrPlanTri = BuildWarmupTriangle(withNormal: true, withUv: true, withUv2: true, withColor: true, withPlan: true);
        var shadowTri = BuildWarmupTriangle(withNormal: false, withUv: false, withUv2: false, withColor: false, withPlan: false);
        var scatterTri = BuildWarmupTriangle(withNormal: false, withUv: true, withUv2: false, withColor: false, withPlan: false);
        var scatterUv2Tri = BuildWarmupTriangle(withNormal: false, withUv: true, withUv2: true, withColor: false, withPlan: false);

        void Add(string name, Mesh mesh, Material? mat, GeometryInstance3D.ShadowCastingSetting shadow = GeometryInstance3D.ShadowCastingSetting.Off)
        {
            list.Add(new MeshInstance3D
            {
                Name = name,
                Mesh = mesh,
                MaterialOverride = mat,
                CastShadow = shadow,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                Layers = EditorLighting.WorldLayerMask,
            });
        }

        var fixedLitMat = new ShaderMaterial { Shader = EditorDecorShader.FixedLitInstance };
        var litMat = new ShaderMaterial { Shader = EditorDecorShader.LitInstance };
        var doubleLitMat = new ShaderMaterial { Shader = EditorDecorShader.DoubleSidedLitInstance };
        var glassMat = new ShaderMaterial { Shader = EditorDecorShader.TranslucentGlassInstance };
        var noiseVol = EditorDecorShader.NoiseVolume;
        fixedLitMat.SetShaderParameter(EditorDecorShader.NoiseVolParam, noiseVol);
        litMat.SetShaderParameter(EditorDecorShader.NoiseVolParam, noiseVol);
        doubleLitMat.SetShaderParameter(EditorDecorShader.NoiseVolParam, noiseVol);
        glassMat.SetShaderParameter(EditorDecorShader.NoiseVolParam, noiseVol);
        var cutoutShadowMat = new ShaderMaterial { Shader = EditorDecorShader.CutoutShadowInstance };
        var contactMat = new ShaderMaterial { Shader = ContactShadowShader, RenderPriority = -127 };
        var scatterMat = new ShaderMaterial { Shader = ScatterShadowShader };
        var airMat = new ShaderMaterial { Shader = AirShader };

        Add("WarmDecorFixedKit", kitTri, fixedLitMat);
        Add("WarmDecorFixedSkin", skinTri, fixedLitMat);
        Add("WarmDecorFixedSkinPlan", skinPlanTri, fixedLitMat);
        Add("WarmDecorFixedSkinAttrPlan", skinAttrPlanTri, fixedLitMat);
        Add("WarmDecorLitKit", kitTri, litMat);
        Add("WarmDecorLitSkin", skinTri, litMat);
        Add("WarmDecorLitSkinPlan", skinPlanTri, litMat);
        Add("WarmDecorLitSkinAttrPlan", skinAttrPlanTri, litMat);
        Add("WarmDecorDoubleLit", kitTri, doubleLitMat);
        Add("WarmDecorGlass", kitTri, glassMat);
        Add("WarmDecorCutoutShadow", kitTri, cutoutShadowMat, GeometryInstance3D.ShadowCastingSetting.ShadowsOnly);
        Add("WarmDecorRoomShadow", shadowTri, null, GeometryInstance3D.ShadowCastingSetting.ShadowsOnly);
        Add("WarmDecorContact", new QuadMesh { Size = new Vector2(2f, 2f) }, contactMat);
        Add("WarmDecorScatter", scatterTri, scatterMat);
        Add("WarmDecorScatterUv2", scatterUv2Tri, scatterMat);
        Add("WarmDecorAir", new BoxMesh { Size = new Vector3(4f, 4f, 4f) }, airMat);
        return list;
    }

    private static ArrayMesh BuildWarmupTriangle(bool withNormal, bool withUv, bool withUv2, bool withColor, bool withPlan)
    {
        using var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = new[] { new Vector3(0, 0, 0), new Vector3(4, 0, 0), new Vector3(0, 4, 0) };
        if (withNormal)
            arrays[(int)Mesh.ArrayType.Normal] = new[] { Vector3.Back, Vector3.Back, Vector3.Back };
        if (withUv)
            arrays[(int)Mesh.ArrayType.TexUV] = new[] { Vector2.Zero, Vector2.Right, Vector2.Down };
        if (withUv2)
            arrays[(int)Mesh.ArrayType.TexUV2] = new[] { Vector2.Zero, Vector2.Right, Vector2.Down };
        if (withColor)
            arrays[(int)Mesh.ArrayType.Color] = new[] { Colors.White, Colors.White, Colors.White };
        Mesh.ArrayFormat format = 0;
        if (withPlan)
        {
            arrays[(int)Mesh.ArrayType.Custom0] = new float[] { 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0 };
            format = (Mesh.ArrayFormat)((long)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift);
        }
        arrays[(int)Mesh.ArrayType.Index] = new[] { 0, 1, 2 };
        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays, flags: format);
        return mesh;
    }

    // The pools belong to the world mesh; only their colour and their sun come from the theme.
    private void StyleLiquids()
    {
        if (_solution is not { } solution) return;
        var travel = _lightingConfig.SunTravelDirectionGodot;
        var sun = _lightingConfig.HasSun ? _lightingConfig.SunColorRgb * Math.Min(2f, _lightingConfig.SunEnergy) : default;
        Vmap.VmapLiquids.Style(new(solution.Water.Body, solution.Water.Clarity),
            new Vector3(travel.X, travel.Y, travel.Z), new Vector3(sun.X, sun.Y, sun.Z));
        // Its grates and models: iron, warmed or cooled by the metal that most of the map wears.
        var edge = solution.Surfaces.GroupBy(s => s.Finish.Edge).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        var iron = new Color(.11f, .11f, .115f).Lerp(new Color(edge.X, edge.Y, edge.Z), edge == default ? 0 : .3f).LinearToSrgb();
        VmapMapBuilder.StyleMetal(new(iron.R, iron.G, iron.B));
    }

    /// <summary>
    /// Remove all rendered decoration meshes, surface overlays, preview lights, and highlights, and
    /// restore the scene's original <see cref="Godot.Environment"/> and <see cref="DirectionalLight3D"/>.
    /// </summary>
    public void Clear()
    {
        CancelBuild();
        _atmosphereDeferred = false;
        RestoreAtmosphere();
        Vmap.VmapLiquids.Style(null, Vector3.Zero, Vector3.Zero);
        VmapMapBuilder.StyleMetal(Vector3.Zero);
        Replace(new Picture());
        VmapMapBuilder.CoverFaces(_skinnedFaces, visible: true);
        _compareState.Reset();
    }

    // =============================================================================================
    //  Public API — P3 Lightmap Bake Bridge
    // =============================================================================================

    /// <summary>
    /// Return every theme light (fixtures, stained-glass tinted window area lights, D14 fairness fills,
    /// and theme sun) converted into <see cref="BakedLight"/> structs ready for background P3 lightmap baking.
    /// </summary>
    public IReadOnlyList<BakedLight> GetBakeLights()
    {
        IReadOnlyList<DecorBakeLightDescriptor> descriptors = _lightingConfig.BakeLights;
        if (descriptors.Count == 0)
            return Array.Empty<BakedLight>();

        var result = new BakedLight[descriptors.Count];
        for (int i = 0; i < descriptors.Count; i++)
        {
            DecorBakeLightDescriptor d = descriptors[i];
            BakedLightKind kind = d.BakeKind switch
            {
                DecorBakeLightKind.Spot => BakedLightKind.Spot,
                DecorBakeLightKind.Area => BakedLightKind.Area,
                DecorBakeLightKind.Sun => BakedLightKind.Sun,
                _ => BakedLightKind.Point,
            };

            result[i] = new BakedLight(
                position: d.PositionQuake,
                color: new Color(d.LinearColorRgb.X, d.LinearColorRgb.Y, d.LinearColorRgb.Z),
                photons: d.Photons,
                range: d.RangeQuake,
                radius: d.EmitterRadius,
                kind: kind,
                direction: d.DirectionQuake,
                coneCos: d.ConeCos);
        }

        return result;
    }

    // =============================================================================================
    //  Public API — Compare & Diagnostic Modes (Hold-C, V Split-Wipe, D14 What-is-solid)
    // =============================================================================================

    /// <summary>
    /// Switch instantaneously between <see cref="DecorCompareMode.Decorated"/>,
    /// <see cref="DecorCompareMode.OriginalHoldC"/>, <see cref="DecorCompareMode.SplitWipeV"/>, and
    /// <see cref="DecorCompareMode.SolidCollisionView"/> with zero solver re-execution.
    /// </summary>
    public void SetCompareMode(DecorCompareMode mode, float splitX = DecorCompareState.DefaultSplitX)
    {
        _compareState.SetMode(mode, splitX);
        ApplyCurrentCompareVisuals();
        CompareStateChanged?.Invoke(_compareState.ActiveMode, _compareState.SplitX);
    }

    /// <summary>Fast Hold-C press: hides decor &amp; restores original atmosphere while remembering the prior mode.</summary>
    public void BeginHoldC()
    {
        if (!_compareState.BeginHoldC())
            return;
        ApplyCurrentCompareVisuals();
        CompareStateChanged?.Invoke(_compareState.ActiveMode, _compareState.SplitX);
    }

    /// <summary>Fast Hold-C release: restores the mode active before holding C.</summary>
    public void EndHoldC()
    {
        if (!_compareState.EndHoldC())
            return;
        ApplyCurrentCompareVisuals();
        CompareStateChanged?.Invoke(_compareState.ActiveMode, _compareState.SplitX);
    }

    /// <summary>
    /// Fast path for dragging the split-wipe divider in <see cref="DecorCompareMode.SplitWipeV"/>:
    /// updates only the <c>split_wipe_x</c> shader uniform across active materials without rebuilding nodes.
    /// </summary>
    public void SetSplitWipeX(float splitX)
    {
        if (!_compareState.SetSplitX(splitX))
            return;

        if (_compareState.UsesSplitWipe)
        {
            float clamped = _compareState.SplitX;
            for (int i = 0; i < _activeMaterials.Count; i++)
            {
                ShaderMaterial mat = _activeMaterials[i];
                if (GodotObject.IsInstanceValid(mat))
                    EditorDecorShader.ApplySplitWipe(mat, enabled: true, clamped);
            }
        }

        CompareStateChanged?.Invoke(_compareState.ActiveMode, _compareState.SplitX);
    }

    /// <summary>Synchronize D10 ceiling cutaway height across all active decoration materials.</summary>
    public void ApplyCutaway(bool enabled, float cutawayZQuake)
    {
        _cutawayEnabled = enabled;
        _cutawayYMax = float.IsFinite(cutawayZQuake) ? cutawayZQuake : 1e9f;
        VmapMapBuilder.ShowCoveredFaces(ShowsMapBehindSkins);

        if (_compareState.ActiveMode != DecorCompareMode.SolidCollisionView)
        {
            for (int i = 0; i < _activeMaterials.Count; i++)
            {
                ShaderMaterial mat = _activeMaterials[i];
                if (GodotObject.IsInstanceValid(mat))
                    EditorDecorShader.ApplyDiagnosticOverlay(mat, EditorDecorOverlayMode.None, Colors.White, _cutawayEnabled, _cutawayYMax);
            }
        }
    }

    // =============================================================================================
    //  Internal Builders — Kit Geometry, Surface Overlays, Preview Lights, Solid Diagnostic
    // =============================================================================================

    private void EnsureContainerNodes()
    {
        _piecesRoot = EnsureChildNode(_piecesRoot, "DecorKitPieces");
        _surfacesRoot = EnsureChildNode(_surfacesRoot, "DecorSurfaceOverlays");
        _lightsRoot = EnsureChildNode(_lightsRoot, "DecorPreviewLights");
        _solidDiagnosticRoot = EnsureChildNode(_solidDiagnosticRoot, "DecorSolidDiagnostic");
        _highlightRoot = EnsureChildNode(_highlightRoot, "DecorSelectionHighlight");
    }

    private Node3D EnsureChildNode(Node3D? existing, string name)
    {
        if (existing is not null && GodotObject.IsInstanceValid(existing))
            return existing;
        var node = new Node3D { Name = name };
        AddChild(node);
        return node;
    }

    private static void ClearChildren(Node parent)
    {
        int count = parent.GetChildCount();
        for (int i = count - 1; i >= 0; i--)
        {
            Node child = parent.GetChild(i);
            parent.RemoveChild(child);
            child.QueueFree();
        }
    }

    internal readonly record struct KitMaterialKey(
        bool IsGlass,
        bool IsSoft,
        bool Sways,
        ulong ColorGradeHash,
        ulong AlbedoId,
        ulong NormalId,
        ulong GlowId,
        float AlphaCutoff,
        float GlowEnergy,
        bool HasFinish,
        DecorMaterialSet MaterialMap,
        int FinishFamily,
        float FinishDetail,
        string Palette,
        float Wear,
        bool HasRail,
        NVec3 Floor,
        NVec3 Apron,
        NVec3 Edge);

    internal readonly record struct CutoutShadowKey(ulong AlbedoId, float AlphaCutoff, Vector2 UvScale);

    private readonly record struct ResolvedKitBatch(
        DecorMeshBatch Batch,
        KitArrays Mesh,
        DecorFinish EffectiveFinish,
        KitMaterialKey MaterialKey,
        Texture2D? Albedo,
        Texture2D? Normal,
        Texture2D? Glow,
        float AlphaCutoff,
        float GlowEnergy);

    private static KitMaterialKey ComputeKitMaterialKey(
        DecorMeshBatch batch,
        AssetSystem? assets,
        DecorFinish finish,
        bool sways,
        out Texture2D? albedo,
        out Texture2D? normal,
        out Texture2D? glow,
        out float alphaCutoff,
        out float glowEnergy,
        out DecorFinish effectiveFinish)
    {
        ResolveTextures(assets, batch.MaterialName, out albedo, out normal,
            out glow, out alphaCutoff, out glowEnergy);

        // A trim texture carries printed bands and seams that only fit the strip it was drawn for.
        // Wrapped over a modelled piece they run across it at random, so the finish stands alone.
        bool finished = !batch.IsGlass && !batch.IsSoft && alphaCutoff <= 0 && finish.Detail > 0 && finish.Material != DecorMaterialSet.None;
        effectiveFinish = finish;
        if (finished)
        {
            albedo = normal = glow = null;
            glowEnergy = 0;
            // Patina gathers on sheet left out in the rain. On a beam its blotches read as camouflage.
            if (effectiveFinish.Material == DecorMaterialSet.Verdigris)
                effectiveFinish = effectiveFinish with { Material = DecorMaterialSet.Alloy };
        }

        float effectiveAlpha = batch.IsSoft && alphaCutoff <= 0f ? 0.35f : alphaCutoff;
        bool hasFinish = !batch.IsGlass && !batch.IsSoft && alphaCutoff <= 0 && effectiveFinish.Detail > 0;
        DecorMaterialSet materialMap = hasFinish
            ? (effectiveFinish.Material == DecorMaterialSet.Soil ? DecorMaterialSet.Rock : effectiveFinish.Material)
            : DecorMaterialSet.None;
        int family = hasFinish ? FinishFamily(effectiveFinish) : 0;

        return new KitMaterialKey(
            IsGlass: batch.IsGlass,
            IsSoft: batch.IsSoft,
            Sways: sways,
            ColorGradeHash: batch.Key.ColorGradeHash,
            AlbedoId: albedo?.GetInstanceId() ?? 0UL,
            NormalId: normal?.GetInstanceId() ?? 0UL,
            GlowId: glow?.GetInstanceId() ?? 0UL,
            AlphaCutoff: effectiveAlpha,
            GlowEnergy: glowEnergy,
            HasFinish: hasFinish,
            MaterialMap: materialMap,
            FinishFamily: family,
            FinishDetail: hasFinish ? effectiveFinish.Detail : 0f,
            Palette: hasFinish ? (effectiveFinish.Palette ?? string.Empty) : string.Empty,
            Wear: hasFinish ? effectiveFinish.Wear : 0f,
            HasRail: hasFinish && effectiveFinish.Rail > 0f,
            Floor: hasFinish ? effectiveFinish.Floor : default,
            Apron: hasFinish ? effectiveFinish.Apron : default,
            Edge: hasFinish ? effectiveFinish.Edge : default);
    }

    private IEnumerable<bool> BuildKitGeometryNodes(
        Kits source,
        AssetSystem? assets,
        ContentKeys? keys = null,
        HashSet<CasterBlock>? extraShadowBlocks = null)
    {
        var touchedBlocks = extraShadowBlocks is not null
            ? new HashSet<CasterBlock>(extraShadowBlocks)
            : new HashSet<CasterBlock>();

        if (source.Batches.Count > 0)
        {
            var resolved = new List<ResolvedKitBatch>(source.Batches.Count);
            var roomMin = new Dictionary<int, NVec3>();
            var roomMax = new Dictionary<int, NVec3>();
            NVec3 worldMin = new(float.PositiveInfinity);

            for (int i = 0; i < source.Batches.Count; i++)
            {
                if (source.Meshes[i] is not { } mesh)
                    continue;
                DecorMeshBatch batch = source.Batches[i];
                KitMaterialKey matKey = ComputeKitMaterialKey(
                    batch, assets, source.Finishes[i], mesh.Sways,
                    out Texture2D? albedo, out Texture2D? normal, out Texture2D? glow,
                    out float alphaCutoff, out float glowEnergy, out DecorFinish effFinish);
                resolved.Add(new(batch, mesh, effFinish, matKey, albedo, normal, glow, alphaCutoff, glowEnergy));

                if (!_editable)
                {
                    NVec3 lo = batch.MergedMesh.BoundsMin;
                    NVec3 hi = batch.MergedMesh.BoundsMax;
                    worldMin = NVec3.Min(worldMin, lo);
                    if (roomMin.TryGetValue(batch.RoomId, out NVec3 rLo))
                    {
                        roomMin[batch.RoomId] = NVec3.Min(rLo, lo);
                        roomMax[batch.RoomId] = NVec3.Max(roomMax[batch.RoomId], hi);
                    }
                    else
                    {
                        roomMin[batch.RoomId] = lo;
                        roomMax[batch.RoomId] = hi;
                    }
                }
            }

            const float KitCellXY = 2560f, KitCellZ = 2048f;
            var roomCell = new Dictionary<int, (int X, int Y, int Z)>(roomMin.Count);
            if (!_editable)
            {
                foreach (var (roomId, lo) in roomMin)
                {
                    NVec3 c = (lo + roomMax[roomId]) * 0.5f - worldMin;
                    roomCell[roomId] = ((int)MathF.Floor(c.X / KitCellXY), (int)MathF.Floor(c.Y / KitCellXY), (int)MathF.Floor(c.Z / KitCellZ));
                }
            }

            // Editable mode merges batches with identical effective materials inside each room so single-room
            // rebuilds and Lift() stay exact. Runtime matches merge across rooms within coarse spatial cells,
            // keeping sunlit rooms separate from shaded indoor rooms so ShadeFromSun retains ShadedLayerMask.
            var grouped = new Dictionary<(int RoomScope, bool Sunlit, int Cx, int Cy, int Cz, KitMaterialKey Key), List<ResolvedKitBatch>>();
            var groupOrder = new List<(int RoomScope, bool Sunlit, int Cx, int Cy, int Cz, KitMaterialKey Key)>();
            foreach (var item in resolved)
            {
                (int X, int Y, int Z) cell = _editable ? default : roomCell[item.Batch.RoomId];
                bool sunlit = !_editable && _sunlitRooms.Contains(item.Batch.RoomId);
                var gk = (_editable ? item.Batch.RoomId : 0, sunlit, cell.X, cell.Y, cell.Z, item.MaterialKey);
                if (!grouped.TryGetValue(gk, out var list))
                {
                    grouped[gk] = list = [];
                    groupOrder.Add(gk);
                }
                list.Add(item);
            }

            int drawIndex = 0;
            foreach (var gk in groupOrder)
            {
                List<ResolvedKitBatch> items = grouped[gk];
                int cursor = 0;
                while (cursor < items.Count)
                {
                    int start = cursor;
                    int vertSum = 0;
                    while (cursor < items.Count && (cursor == start || vertSum + items[cursor].Mesh.Points.Length <= DecorMeshBatcher.MaxBatchVertices))
                    {
                        vertSum += items[cursor].Mesh.Points.Length;
                        cursor++;
                    }
                    BuildMergedGroup(gk.RoomScope, gk.Sunlit, gk.Cx, gk.Cy, gk.Cz, items, start, cursor - start, drawIndex++);
                    yield return true;
                }
            }

            void BuildMergedGroup(int roomScope, bool groupSunlit, int cellX, int cellY, int cellZ, List<ResolvedKitBatch> items, int offset, int count, int idx)
            {
                ResolvedKitBatch first = items[offset];
                if (!_rooms.TryGetValue(roomScope, out RoomKit? kit))
                {
                    string containerName = _editable ? $"DecorRoom_{roomScope}" : "DecorKits";
                    kit = new RoomKit(new Node3D { Name = containerName });
                    _piecesRoot!.AddChild(kit.Node);
                    _rooms[roomScope] = kit;
                }
                Node3D parentNode = kit.Node;

                Func<UInt128?>? reuseKey = keys == null ? null
                    : count == 1
                        ? () => keys[first.Mesh]
                        : () => ContentKeys.Join(Enumerable.Range(offset, count).Select(k => keys[items[k].Mesh]));
                ArrayMesh arrayMesh = Reuse(reuseKey, () => UploadMergedKitMeshes(items, offset, count));

                var kitMatKey = (first.MaterialKey, groupSunlit, cellX, cellY, cellZ);
                if (!_kitMaterials.TryGetValue(kitMatKey, out ShaderMaterial? material))
                {
                    material = CreateBatchMaterialFromResolved(first);
                    _kitMaterials[kitMatKey] = material;
                    _activeMaterials.Add(material);
                    if (!first.Batch.IsGlass) _surfaceMaterials.Add(material);
                }
                if (!first.Batch.IsGlass)
                {
                    if (groupSunlit) _picture.SunlitMaterials.Add(material);
                    for (int k = 0; k < count; k++)
                        RecordMaterialBounds(material, items[offset + k].Batch.BoundsMinQuake, items[offset + k].Batch.BoundsMaxQuake);
                }
                if (_editable && !kit.Materials.Contains(material))
                    kit.Materials.Add(material);

                int vShift = 0;
                for (int k = 0; k < count; k++)
                {
                    ResolvedKitBatch part = items[offset + k];
                    foreach (var range in part.Batch.PieceRanges)
                        kit.Drawn.Add((range.PieceId, arrayMesh, range.VertexStart + vShift, range.VertexCount));
                    vShift += part.Mesh.Points.Length;
                }

                bool sways = first.Mesh.Sways;
                // Render-only MeshInstance3D — strictly ZERO StaticBody3D / CollisionShape3D (D14 parity).
                var instance = new MeshInstance3D
                {
                    Name = $"Batch_{idx}_{SanitizeNodeToken(first.Batch.MaterialName)}",
                    Mesh = arrayMesh,
                    MaterialOverride = material,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                };
                if (Enhanced || !_editable)
                    instance.Layers = EditorLighting.WorldLayerMask;
                if (Enhanced)
                {
                    var (sVerts, sNorms, sIdx) = CombineSunlitShape(items, offset, count);
                    _picture.Sunlit.Add(new(instance, sVerts, sNorms, sIdx, sways || first.Batch.IsSoft || first.Batch.IsGlass));
                }
                parentNode.AddChild(instance);
                if (!Enhanced || first.Batch.IsGlass) return;

                if (!sways && !first.Batch.IsSoft)
                {
                    for (int k = 0; k < count; k++)
                    {
                        KitArrays partMesh = items[offset + k].Mesh;
                        foreach (var (block, part) in partMesh.Casters)
                        {
                            kit.CasterParts.Add((block, partMesh, part));
                            touchedBlocks.Add(block);
                        }
                    }
                    return;
                }

                // Leaves move in the picture and rest in the shadow maps, so a lamp near them keeps its map.
                var uvScale = material.GetShaderParameter(EditorDecorShader.UvScaleParam).AsVector2();
                var cutoutKey = new CutoutShadowKey(first.MaterialKey.AlbedoId, first.MaterialKey.AlphaCutoff, uvScale);
                if (!_cutoutShadowMaterials.TryGetValue(cutoutKey, out ShaderMaterial? rest))
                {
                    rest = new ShaderMaterial { Shader = EditorDecorShader.CutoutShadowInstance };
                    foreach (var name in (ReadOnlySpan<StringName>)[EditorDecorShader.AlbedoTexParam,
                        EditorDecorShader.AlphaCutoffParam, EditorDecorShader.UvScaleParam])
                        rest.SetShaderParameter(name, material.GetShaderParameter(name));
                    _cutoutShadowMaterials[cutoutKey] = rest;
                }
                parentNode.AddChild(new MeshInstance3D
                {
                    Name = instance.Name + "_Shadow",
                    Mesh = arrayMesh,
                    MaterialOverride = rest,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly,
                    GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                    Layers = EditorLighting.WorldLayerMask,
                });
            }
        }

        if (touchedBlocks.Count == 0)
            yield break;

        // The sun redraws its casters in every frame, once for each cascade, and moving players redraw local
        // shadow maps too. Coarse cross-room blocks replace per-room fragments with uniquely named shadow meshes.
        var orderedBlocks = touchedBlocks
            .OrderBy(static b => b.Far)
            .ThenBy(static b => b.Cell.X)
            .ThenBy(static b => b.Cell.Y)
            .ThenBy(static b => b.Cell.Z)
            .ToArray();
        var orderedRooms = _rooms.OrderBy(static kv => kv.Key).Select(static kv => kv.Value).ToArray();

        foreach (CasterBlock block in orderedBlocks)
        {
            if (_shadowBlocks.Remove(block, out MeshInstance3D? oldNode) && GodotObject.IsInstanceValid(oldNode))
            {
                if (oldNode.GetParent() is { } oldParent)
                    oldParent.RemoveChild(oldNode);
                oldNode.QueueFree();
            }

            var blockParts = new List<(RoomKit Room, KitArrays Owner, CasterPart Part)>();
            foreach (RoomKit room in orderedRooms)
            {
                foreach (var (partBlock, owner, part) in room.CasterParts)
                {
                    if (partBlock == block)
                        blockParts.Add((room, owner, part));
                }
            }
            if (blockParts.Count == 0)
                continue;

            var uploadParts = new List<(KitArrays Owner, CasterPart Part)>(blockParts.Count);
            for (int p = 0; p < blockParts.Count; p++)
                uploadParts.Add((blockParts[p].Owner, blockParts[p].Part));

            var shadow = Reuse(keys == null ? null : () => ContentKeys.Join(uploadParts.Select(p => keys[p.Owner]).Append(KeyOf(block))),
                () => UploadCasters(uploadParts));
            int shift = 0;
            foreach (var (room, _, part) in blockParts)
            {
                foreach (var (id, start, count) in part.Ranges)
                    room.Drawn.Add((id, shadow, start + shift, count));
                shift += part.Points.Count;
            }
            if (_shadowsRoot is null || !GodotObject.IsInstanceValid(_shadowsRoot))
            {
                _shadowsRoot = new Node3D { Name = "DecorRoomShadows" };
                _piecesRoot!.AddChild(_shadowsRoot);
            }
            var shadowNode = new MeshInstance3D
            {
                Name = $"RoomShadow_{(block.Far ? "F" : "N")}_{block.Cell.X}_{block.Cell.Y}_{block.Cell.Z}",
                Mesh = shadow,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                Layers = EditorLighting.WorldLayerMask,
                // The range is measured to the middle of the mesh.
                VisibilityRangeEnd = block.Far ? 0 : SlightShadowRange + shadow.GetAabb().Size.Length() * .5f,
            };
            _shadowsRoot.AddChild(shadowNode);
            _shadowBlocks[block] = shadowNode;
            yield return true;
        }
    }

    private static ArrayMesh UploadMergedKitMeshes(List<ResolvedKitBatch> items, int offset, int count)
    {
        if (count == 1)
            return UploadKitMesh(items[offset].Mesh);

        int vTotal = 0, iTotal = 0;
        for (int k = 0; k < count; k++)
        {
            KitArrays m = items[offset + k].Mesh;
            vTotal += m.Points.Length;
            iTotal += m.Indices.Length;
        }

        var gPos = new Vector3[vTotal];
        var gNorm = new Vector3[vTotal];
        var gUv1 = new Vector2[vTotal];
        var gUv2 = new Vector2[vTotal];
        var gCol = new Color[vTotal];
        var gIdx = new int[iTotal];

        int vOff = 0, iOff = 0;
        for (int k = 0; k < count; k++)
        {
            KitArrays m = items[offset + k].Mesh;
            int vc = m.Points.Length;
            int ic = m.Indices.Length;
            Array.Copy(m.Points, 0, gPos, vOff, vc);
            Array.Copy(m.Normals, 0, gNorm, vOff, vc);
            Array.Copy(m.Uv1, 0, gUv1, vOff, vc);
            Array.Copy(m.Uv2, 0, gUv2, vOff, vc);
            Array.Copy(m.Colors, 0, gCol, vOff, vc);
            for (int j = 0; j < ic; j++)
                gIdx[iOff + j] = m.Indices[j] + vOff;
            vOff += vc;
            iOff += ic;
        }

        using var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = gPos;
        arrays[(int)Mesh.ArrayType.Normal] = gNorm;
        arrays[(int)Mesh.ArrayType.TexUV] = gUv1;
        arrays[(int)Mesh.ArrayType.TexUV2] = gUv2;
        arrays[(int)Mesh.ArrayType.Color] = gCol;
        arrays[(int)Mesh.ArrayType.Index] = gIdx;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private static (IReadOnlyList<NVec3> Points, IReadOnlyList<NVec3> Normals, IReadOnlyList<int> Indices) CombineSunlitShape(
        List<ResolvedKitBatch> items, int offset, int count)
    {
        if (count == 1)
        {
            var shape = items[offset].Batch.MergedMesh;
            return (shape.Vertices, shape.Normals, shape.Indices);
        }

        int vTotal = 0, nTotal = 0, iTotal = 0;
        bool allNormals = true;
        for (int k = 0; k < count; k++)
        {
            var s = items[offset + k].Batch.MergedMesh;
            vTotal += s.Vertices.Count;
            nTotal += s.Normals.Count;
            iTotal += s.Indices.Count;
            allNormals &= s.Normals.Count == s.Vertices.Count;
        }
        var verts = new NVec3[vTotal];
        var norms = allNormals ? new NVec3[nTotal] : Array.Empty<NVec3>();
        var idx = new int[iTotal];
        int vOff = 0, iOff = 0;
        for (int k = 0; k < count; k++)
        {
            var s = items[offset + k].Batch.MergedMesh;
            int vc = s.Vertices.Count;
            int ic = s.Indices.Count;
            s.Vertices.CopyTo(verts, vOff);
            if (allNormals) s.Normals.CopyTo(norms, vOff);
            for (int j = 0; j < ic; j++) idx[iOff + j] = s.Indices[j] + vOff;
            vOff += vc;
            iOff += ic;
        }
        return (verts, norms, idx);
    }

    // How far away the shadow of a shallow piece is still wider than a few pixels.
    private const float SlightShadowRange = 1024;

    // The key of a batch covers all of its blocks, so each block has to be told apart.
    private static UInt128 KeyOf(CasterBlock block) => new((block.Far ? 1ul << 32 : 0) | (uint)block.Cell.X,
        (ulong)(uint)block.Cell.Y << 32 | (uint)block.Cell.Z);

    private static ArrayMesh UploadCasters(List<(KitArrays Owner, CasterPart Part)> parts)
    {
        var points = new List<Vector3>();
        var indices = new List<int>();
        foreach (var (_, part) in parts)
        {
            int shift = points.Count;
            points.AddRange(part.Points);
            foreach (int index in part.Indices) indices.Add(index + shift);
        }
        using var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = points.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = indices.ToArray();
        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private static ArrayMesh UploadKitMesh(KitArrays kit)
    {
        using var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = kit.Points;
        arrays[(int)Mesh.ArrayType.Normal] = kit.Normals;
        arrays[(int)Mesh.ArrayType.TexUV] = kit.Uv1;
        arrays[(int)Mesh.ArrayType.TexUV2] = kit.Uv2;
        arrays[(int)Mesh.ArrayType.Color] = kit.Colors;
        arrays[(int)Mesh.ArrayType.Index] = kit.Indices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private ShaderMaterial CreateBatchMaterial(DecorMeshBatch batch, AssetSystem? assets, DecorFinish finish)
    {
        KitMaterialKey key = ComputeKitMaterialKey(batch, assets, finish, sways: false,
            out Texture2D? albedo, out Texture2D? normal, out Texture2D? glow,
            out float alphaCutoff, out float glowEnergy, out DecorFinish effFinish);
        return CreateBatchMaterialFromResolved(new ResolvedKitBatch(
            batch, default!, effFinish, key, albedo, normal, glow, alphaCutoff, glowEnergy));
    }

    private ShaderMaterial CreateBatchMaterialFromResolved(ResolvedKitBatch item)
    {
        DecorMeshBatch batch = item.Batch;
        DecorFinish finish = item.EffectiveFinish;
        EditorDecorShaderMode shaderMode = batch.IsGlass
            ? EditorDecorShaderMode.TranslucentGlass
            : (batch.IsSoft ? EditorDecorShaderMode.DoubleSidedLit : EditorDecorShaderMode.Lit);

        var roleSpec = new DecorRoleMaterialSpec
        {
            Role = SurfaceRole.Trim,
            BaseTexture = batch.MaterialName,
            BaseGrade = batch.ColorGrade,
            TexScale = 1f,
            OverlayLayers = Array.Empty<DecorMaterialLayerSpec>(),
        };

        ShaderMaterial mat = EditorDecorShader.CreateMaterial(
            roleSpec: roleSpec,
            variantGrade: DecorColorGrade.Identity,
            baseTex: item.Albedo,
            overlayTextures: null,
            blendMaskTex: null,
            normalTex: item.Normal,
            glowTex: item.Glow,
            glowEnergy: item.GlowEnergy,
            alphaCutoff: item.MaterialKey.AlphaCutoff,
            mode: shaderMode);

        if (item.MaterialKey.Sways && mat.Shader == EditorDecorShader.FixedLitInstance)
            mat.Shader = EditorDecorShader.LitInstance;

        SetIndirectLight(mat);
        mat.SetShaderParameter(EditorDecorShader.VertexTintParam, true);
        if (_contactLight is not null && !batch.IsGlass)
        {
            mat.SetShaderParameter("contact_light", _contactLight);
            mat.SetShaderParameter("contact_scale", _contactScale);
            mat.SetShaderParameter("contact_offset", _contactOffset);
        }
        if (item.MaterialKey.HasFinish)
        {
            BindMaterialMaps(mat, finish.Material);
            BindPalette(mat, finish);
            BindInterior(mat, finish);
            BindDetail(mat, finish, fitting: true);
            mat.SetShaderParameter(EditorDecorShader.FinishFamilyParam, item.MaterialKey.FinishFamily);
            mat.SetShaderParameter(EditorDecorShader.FinishDetailParam, finish.Detail);
            SetWeatherSeed(mat);
        }
        if (batch.IsGlass)
            mat.SetShaderParameter(EditorDecorShader.GlassAlphaParam, 0.62f);
        else if (_unlitAmbientFloor > 0f)
            mat.SetShaderParameter(EditorDecorShader.UnlitAmbientFloorParam, _unlitAmbientFloor);

        return mat;
    }

    private static void BindPortalPaint(ShaderMaterial mat, DecorSurfaceSkinMesh mesh, DecorSolvedPiece[] doors)
    {
        var low = new NVec3(float.MaxValue);
        var high = new NVec3(float.MinValue);
        foreach (var v in mesh.VerticesQuake)
        {
            low = NVec3.Min(low, v);
            high = NVec3.Max(high, v);
        }
        const int limit = 12;
        Vector4[]? sites = null, axes = null;
        int count = 0;
        var verts = mesh.VerticesQuake;
        var indices = mesh.Indices;
        foreach (var door in doors)
        {
            var extent = door.PortalReveal;
            var shift = door.AnchorNormal * extent.Z;
            var a = NVec3.Min(door.BoundsMin, door.BoundsMin - shift) - NVec3.One;
            var b = NVec3.Max(door.BoundsMax, door.BoundsMax - shift) + NVec3.One;
            if (a.X > high.X || a.Y > high.Y || a.Z > high.Z || b.X < low.X || b.Y < low.Y || b.Z < low.Z) continue;
            // Verify a real triangle in this merged skin overlaps the reveal box rather than only its outer AABB.
            bool touches = false;
            for (int t = 0; t + 2 < indices.Count; t += 3)
            {
                NVec3 v0 = verts[indices[t]], v1 = verts[indices[t + 1]], v2 = verts[indices[t + 2]];
                NVec3 tLo = NVec3.Min(v0, NVec3.Min(v1, v2));
                NVec3 tHi = NVec3.Max(v0, NVec3.Max(v1, v2));
                if (a.X <= tHi.X && a.Y <= tHi.Y && a.Z <= tHi.Z && b.X >= tLo.X && b.Y >= tLo.Y && b.Z >= tLo.Z)
                {
                    touches = true;
                    break;
                }
            }
            if (!touches) continue;
            var at = Coords.ToGodot(door.AnchorPos);
            var normal = Coords.ToGodot(door.AnchorNormal);
            (sites ??= new Vector4[limit])[count] = new(at.X, at.Y, at.Z, extent.X);
            (axes ??= new Vector4[limit])[count] = new(normal.X, normal.Z, extent.Y, extent.Z);
            if (++count == limit) break;
        }
        if (count == 0) return;
        mat.SetShaderParameter("jamb_centres", sites!);
        mat.SetShaderParameter("jamb_axes", axes!);
        mat.SetShaderParameter("jamb_count", count);
    }

    private IEnumerable<bool> BuildSurfaceMaterialsAndOverlays(DecorSolution solution, VmapDocument? doc, AssetSystem? assets,
        Prepared prepared)
    {
        var skins = prepared.Skins;
        if (solution.Surfaces.Count == 0)
            yield break;

        if (doc is null)
        {
            foreach (var run in solution.Surfaces)
                if (!run.PreservedCustomTexture)
                {
                    RegisterMaterial([run], CreateSurfaceMaterial(run, assets, run.BlendMaskRgba, run.MaskRes));
                    yield return true;
                }
            yield break;
        }

        var returns = solution.Pieces.Where(p => p.PortalReveal.Z > 0).ToArray();
        var courses = DecorElevation.PaintLevels(skins);
        ImageTexture? plan = null;
        if (solution.FloorPlan is { } survey)
        {
            using var image = Image.CreateFromData(survey.Width, survey.Height, false, Image.Format.Rgba8, survey.Rgba);
            plan = ImageTexture.CreateFromImage(image);
        }
        for (int page = 0; page < skins.Length; page++)
        {
            BuildPage(page);
            yield return true;
        }

        void BuildPage(int page)
        {
            var batch = skins[page];
            var surface = batch.Runs[0];
            var mat = CreateSurfaceMaterial(surface, assets, batch.Atlas, batch.Size, prepared.Keys);
            if (courses is { } z && surface.Finish.Palette is
                "brassworks" or "foundry" or "undercity" or "installation" or "orbital_station")
                mat.SetShaderParameter("paint_levels", new Vector3(z.X,z.Y,z.Z));
            if (batch.Skin.Plan.Count != 0)
            {
                if (surface.Plan.Valid)
                {
                    if (plan != null)
                    {
                        mat.SetShaderParameter(EditorDecorShader.NormalTexParam, plan);
                        mat.SetShaderParameter(EditorDecorShader.NormalStrengthParam, 0f);
                        mat.SetShaderParameter("floor_plan", true);
                    }
                }
                else
                {
                    mat.SetShaderParameter("surface_levels", true);
                }
            }
            if (CreateAtlasTexture(batch.LightingRgba, batch.Size, prepared.Keys) is { } lighting)
                mat.SetShaderParameter(EditorDecorShader.LightingTexParam, lighting);
            RegisterMaterial(batch.Runs, mat);
            _surfaceMaterials.Add(mat);
            if (batch.Sunlit) _picture.SunlitMaterials.Add(mat);
            RecordMaterialBounds(mat, batch.Skin.VerticesQuake);
            if (batch.Skin.SurfaceAttributes.Count != 0) mat.SetShaderParameter("surface_attributes",true);
            if (returns.Length != 0 && surface.Finish.Material != DecorMaterialSet.None)
                BindPortalPaint(mat, batch.Skin, returns);
            if (prepared.SkinMeshes[page] is not { } arrays)
                return;
            ArrayMesh skinMesh = Reuse(prepared.Keys is { } keys ? () => keys[arrays] : null, () => UploadSurfaceSkinMesh(arrays));
            if (mat.GetShaderParameter(EditorDecorShader.AlphaCutoffParam).AsSingle() <= 0)
                foreach (var run in batch.Runs)
                {
                    _skinnedFaces.UnionWith(run.SourceFaces);
                    if (run.SourceFaces.Count == 0) _skinnedFaces.Add((run.BrushId, run.FaceIndex));
                }

            // Render-only thin offset skin over brush faces — zero collision created (D14).
            var inst = new MeshInstance3D
            {
                Name = $"SurfaceOverlay_{page}_S{surface.SurfaceRunId}",
                Mesh = skinMesh,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            };
            if (Enhanced || !_editable)
                inst.Layers = EditorLighting.WorldLayerMask;
            if (Enhanced)
                _picture.Sunlit.Add(new(inst, batch.Skin.VerticesQuake, batch.Skin.NormalsQuake, batch.Skin.Indices, false));
            _surfacesRoot!.AddChild(inst);
        }
    }

    private void RecordMaterialBounds(ShaderMaterial mat, NVec3 lo, NVec3 hi)
    {
        if (_materialBounds.TryGetValue(mat, out var bounds))
            _materialBounds[mat] = (NVec3.Min(bounds.Min, lo), NVec3.Max(bounds.Max, hi));
        else
            _materialBounds[mat] = (lo, hi);
    }

    private void RecordMaterialBounds(ShaderMaterial mat, IReadOnlyList<NVec3> quakeVerts)
    {
        if (quakeVerts.Count == 0) return;
        NVec3 lo = new(float.MaxValue), hi = new(float.MinValue);
        for (int i = 0; i < quakeVerts.Count; i++)
        {
            NVec3 v = quakeVerts[i];
            lo = NVec3.Min(lo, v);
            hi = NVec3.Max(hi, v);
        }
        RecordMaterialBounds(mat, lo, hi);
    }

    private void RegisterMaterial(DecorSolvedSurface[] runs, ShaderMaterial mat)
    {
        _activeMaterials.Add(mat);
        foreach (var run in runs)
        {
            _resolvedSurfaceMaterials[run.SurfaceRunId] = mat;
            foreach (var face in run.SourceFaces) _resolvedFaceMaterials[face] = mat;
            if (run.SourceFaces.Count == 0 && run.BrushId > 0 && run.FaceIndex >= 0)
                _resolvedFaceMaterials[(run.BrushId, run.FaceIndex)] = mat;
        }
    }

    private void SetIndirectLight(ShaderMaterial mat)
    {
        if (Enhanced)
            mat.SetShaderParameter(EditorDecorShader.MapLightingParam, true);
        if (_lightingConfig.PreserveOriginalMapLights) return;
        // A small diffuse contribution retains the colour of materials in deep alcoves.
        var ambient = _lightingConfig.AmbientColorRgb;
        var tint = new Vector3(ambient.X, ambient.Y, ambient.Z).Lerp(Vector3.One, .76f);
        mat.SetShaderParameter(EditorDecorShader.BounceParam, tint * ((Enhanced ? .051f : .15f) * MathF.Sqrt(_lightingConfig.AmbientEnergy)));
    }

    // Built when first needed, by a theme's worker if there is one. A theme switch reuses the GPU pair
    // across all its rooms, including the small atlas pages of highly fragmented maps.
    private static readonly ConcurrentDictionary<DecorMaterialSet, (ImageTexture Color, ImageTexture Relief)> MaterialMaps = new();

    private void BindMaterialMaps(ShaderMaterial mat, DecorMaterialSet set)
    {
        if (set == DecorMaterialSet.None) return;
        // Soil lies on rock, and rock shows through it.
        var pair = MaterialMapsOf(set == DecorMaterialSet.Soil ? DecorMaterialSet.Rock : set, _prepared);
        mat.SetShaderParameter(EditorDecorShader.ColorMetalParam, pair.Color);
        mat.SetShaderParameter(EditorDecorShader.ReliefMapParam, pair.Relief);
        mat.SetShaderParameter(EditorDecorShader.HasMaterialParam, true);
    }

    private static (ImageTexture Color, ImageTexture Relief) MaterialMapsOf(DecorMaterialSet set, Prepared? prepared)
    {
        if (!MaterialMaps.TryGetValue(set, out var pair))
        {
            DecorMaterials? maps = null;
            if (prepared?.Materials.TryGetValue(set, out maps) != true)
                using (LoadTimeline.Phase("decor.material.generate"))
                    maps = DecorMaterials.Generate(set);
            ImageTexture Texture(byte[] bytes)
            {
                using var image = Image.CreateFromData(maps!.Size, maps.Size, false, Image.Format.Rgba8, bytes);
                image.GenerateMipmaps();
                return ImageTexture.CreateFromImage(image);
            }
            using (LoadTimeline.Phase("decor.material.upload"))
                MaterialMaps[set] = pair = (Texture(maps!.ColorMetal), Texture(maps.NormalHeightRough));
        }
        return pair;
    }

    private static int FinishFamily(DecorFinish finish) => finish.Profile switch
    {
        "heat_sink" or "conduit" => 1,
        "carapace" when finish.Material == DecorMaterialSet.Porcelain => 2,
        "lattice" when finish.Material == DecorMaterialSet.Cedar => 5,
        "lattice" => 3, _ => 4,
    };

    private ShaderMaterial CreateSurfaceMaterial(DecorSolvedSurface surface, AssetSystem? assets, byte[]? mask, int size,
        ContentKeys? keys = null)
    {
        DecorRoleMaterialSpec spec = surface.ResolvedMaterial;
        ResolveTextures(assets, spec.BaseTexture, out Texture2D? baseTex, out Texture2D? normalTex,
            out Texture2D? glowTex, out float alphaCutoff, out float glowEnergy);

        Texture2D?[]? overlayTextures = null;
        if (spec.OverlayLayers.Count > 0)
        {
            int count = Math.Min(spec.OverlayLayers.Count, EditorDecorShader.MaxOverlayLayers);
            overlayTextures = new Texture2D?[count];
            for (int l = 0; l < count; l++)
            {
                ResolveTextures(assets, spec.OverlayLayers[l].Texture, out Texture2D? layerTex, out _, out _, out _, out _);
                overlayTextures[l] = layerTex;
            }
        }

        Texture2D? blendMaskTex = CreateAtlasTexture(mask, size, keys);

        var mat = EditorDecorShader.CreateMaterial(
            roleSpec: spec,
            variantGrade: DecorColorGrade.Identity,
            baseTex: baseTex,
            overlayTextures: overlayTextures,
            blendMaskTex: blendMaskTex,
            normalTex: normalTex,
            glowTex: glowTex,
            glowEnergy: glowEnergy,
            alphaCutoff: alphaCutoff,
            mode: EditorDecorShaderMode.Lit,
            useTriplanarOverlays: true,
            useWorldMask: blendMaskTex is null);
        SetIndirectLight(mat);
        if (_unlitAmbientFloor > 0f)
            mat.SetShaderParameter(EditorDecorShader.UnlitAmbientFloorParam, _unlitAmbientFloor);
        var finish = surface.Finish;
        int natural = finish.Detail <= 0 || alphaCutoff > 0 ? 0 : finish.Material switch
        {
            DecorMaterialSet.Rock => 1,
            DecorMaterialSet.Soil => 2,
            _ => 0,
        };
        if (finish.Detail > 0 && alphaCutoff <= 0)
        {
            BindMaterialMaps(mat, finish.Material);
            BindPalette(mat, finish);
            mat.SetShaderParameter(EditorDecorShader.FinishDetailParam, finish.Detail);
        }
        if (natural != 0)
        {
            mat.SetShaderParameter("natural", natural);
            mat.SetShaderParameter("ground_lay", new Vector2(finish.Lay.X, finish.Lay.Y));
            mat.SetShaderParameter(EditorDecorShader.GlossTexParam, MaterialMapsOf(DecorMaterialSet.Soil, _prepared).Relief);
        }
        else if (finish.Detail > 0 && !string.IsNullOrEmpty(finish.Texture))
        {
            ResolveTextures(assets, finish.Texture, out Texture2D? insert, out _, out _, out _, out _);
            if (insert is not null)
            {
                mat.SetShaderParameter(EditorDecorShader.FinishFamilyParam, FinishFamily(finish));
                mat.SetShaderParameter(EditorDecorShader.FinishTexParam, insert);
                mat.SetShaderParameter(EditorDecorShader.FinishPitchParam, finish.Pitch);
                mat.SetShaderParameter(EditorDecorShader.FinishDetailParam, finish.Detail);
                mat.SetShaderParameter(EditorDecorShader.FinishAccentParam,
                    new Vector3(finish.Accent.X, finish.Accent.Y, finish.Accent.Z));
            }
        }
        SetWeatherSeed(mat);
        if (natural != 0)
            // Its second relief map took the place of the gloss.
            return mat;
        if (finish.Detail > 0 && finish.Material != DecorMaterialSet.None && alphaCutoff <= 0 && mask is not null)
            BindDetail(mat, finish);
        else if (assets?.ResolveLightmapDiffuse(spec.BaseTexture).Gloss is { } gloss)
            mat.SetShaderParameter(EditorDecorShader.GlossTexParam, gloss);
        if (spec.Role is SurfaceRole.MetalAccent or SurfaceRole.Trim or SurfaceRole.DoorFrame)
            mat.SetShaderParameter(EditorDecorShader.MetallicParam, 0.38f);
        return mat;
    }

    private void SetWeatherSeed(ShaderMaterial mat)
    {
        int seed = _solution?.Seed ?? 0;
        mat.SetShaderParameter(EditorDecorShader.WeatherSeedParam,
            new Vector3(seed & 1023, (seed >> 10) & 1023, (seed >> 20) & 1023) * 3.73f);
    }

    private ImageTexture? CreateAtlasTexture(byte[]? rgba, int res, ContentKeys? keys)
    {
        if (rgba is null || res < 2 || rgba.Length != res * res * 4)
            return null;

        return Reuse(keys == null ? null : () => keys[rgba], () =>
        {
            using Image img = Image.CreateFromData(res, res, useMipmaps: false, Image.Format.Rgba8, rgba);
            return ImageTexture.CreateFromImage(img);
        });
    }

    private static ArrayMesh UploadSurfaceSkinMesh(SkinArrays skin)
    {
        using var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = skin.Points;
        arrays[(int)Mesh.ArrayType.Normal] = skin.Normals;
        arrays[(int)Mesh.ArrayType.TexUV] = skin.Uv1;
        arrays[(int)Mesh.ArrayType.TexUV2] = skin.Uv2;
        if (skin.Attributes != null) arrays[(int)Mesh.ArrayType.Color] = skin.Attributes;
        arrays[(int)Mesh.ArrayType.Index] = skin.Indices;

        var mesh = new ArrayMesh();
        Mesh.ArrayFormat format = 0;
        if (skin.Plan != null)
        {
            arrays[(int)Mesh.ArrayType.Custom0] = skin.Plan;
            format = (Mesh.ArrayFormat)((long)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift);
        }
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays, flags: format);
        return mesh;
    }

    private void BuildDynamicPreviewLights(DecorLightingPreviewConfig config, IReadOnlyList<DecorSkinBatch> skins)
    {
        _picture.WorldLiveLights.Clear();
        IReadOnlyList<DecorPreviewLight> previewLights = config.DynamicPreviewLights;
        // NativeColour and r_shadows own the scene's Sun. They can hide or reorient
        // it after level load. The theme needs a stable light in its own compare group.
        bool directSun = Enhanced && config.HasSun && !config.PreserveOriginalMapLights && _mapLighting.Shadows > 0;
        _picture.DirectSun = directSun;
        if (directSun)
        {
            Client.ShadowSettings.EnsureDirectionalShadowAtlas();
            var sun = new DirectionalLight3D
            {
                Name = "DecorSun",
                LightCullMask = EditorLighting.WorldLayerMask,
            };
            _lightsRoot!.AddChild(sun);
            ConfigureSun(sun, config);
            EnhancedShadows.Sun(sun, _mapLighting);
            ShadeFromSun(config);
            FilterSkylights();
            bool factory = _solution?.Joinery is "brassworks" or "foundry" or "installation";
            sun.LightSpecular = factory ? .22f : .34f;
            if (factory) sun.LightColor = sun.LightColor.Lerp(new Color(.82f,.91f,1),.32f);
            sun.LightEnergy *= _solution?.Joinery switch
            {
                "cathedral" => .65f,
                "hive" or "stone_keep" => .81f,
                "foundry" or "brassworks" or "installation" => .68f,
                "sun_temple" => .82f,
                "canopy_lab" or "dojo" => 1.27f,
                _ => .87f,
            };
            if (EnhancedShadows.Forward && _mapLighting.Quality > 0) sun.LightVolumetricFogEnergy = 2.8f;
        }
        int lastShadow = Math.Min(previewLights.Count, _mapLighting.Shadows)-1;
        var window = _solution is null ? null : DecorRoomLight.Window(_solution.Pieces, _mapLighting,
            previewLights.Count, config.PreserveOriginalMapLights);
        var machinery = _solution is null ? null : DecorRoomLight.Machinery(_solution.Pieces, _mapLighting,
            previewLights.Count, config.PreserveOriginalMapLights);
        int worldOmniCount = 0;
        bool legacyRuntime = !Enhanced && !_editable;
        for (int i = 0; i < previewLights.Count; i++)
        {
            if (i == lastShadow && window is { } cast && ProjectWindow(cast, skins, out NVec3 windowDir))
            {
                _picture.WorldLiveLights.Add(new(cast.Origin, cast.Radius, windowDir));
                continue;
            }
            if (i == lastShadow - (window.HasValue ? 1 : 0) && machinery is { } task && EnhancedShadows.Forward)
            {
                LightMachinery(task);
                NVec3 delta = task.Target - task.Origin;
                NVec3 dir = delta.LengthSquared() > 1e-4f ? NVec3.Normalize(delta) : NVec3.Zero;
                _picture.WorldLiveLights.Add(new(task.Origin, DecorRoomLight.MachineLightRange(task), dir));
                continue;
            }
            DecorPreviewLight pl = previewLights[i];
            bool shadow = Enhanced && i < _mapLighting.Shadows;
            uint cullMask = DecorRoomLight.ResolveDynamicLightCullMask(
                Enhanced, shadow, _editable, worldOmniCount, EditorLighting.WorldLayers);
            bool affectsWorld = (cullMask & EditorLighting.WorldLayers) != 0;
            if (affectsWorld)
            {
                worldOmniCount++;
                _picture.WorldLiveLights.Add(new(pl.PositionQuake, pl.RangeQuake));
            }
            var omni = new OmniLight3D
            {
                Name = $"DecorLight_{i}_{pl.SourceKind}",
                Position = new Vector3(pl.PositionGodot.X, pl.PositionGodot.Y, pl.PositionGodot.Z),
                LightColor = new Color(pl.ColorRgb.X, pl.ColorRgb.Y, pl.ColorRgb.Z),
                LightVolumetricFogEnergy = .37f,
                LightEnergy = pl.Energy * (shadow ? .58f : (Enhanced ? .32f : .6f)),
                OmniRange = pl.RangeQuake,
                // The imported world is in arena units. A metre-scale exponent
                // would extinguish a fixture well before the floor beneath it.
                OmniAttenuation = shadow ? .19f : pl.Attenuation,
                ShadowEnabled = shadow,
                LightCullMask = cullMask,
                // A lamp set in a ceiling shines away from it. Its own ceiling must not mirror it at a grazing angle.
                LightSpecular = pl.SourceKind == DecorLightSourceKind.FairnessFill ? 0.05f
                    : (pl.DirectionQuake.Z < -.7f ? .09f : .25f),
                DistanceFadeEnabled = true,
                DistanceFadeBegin = legacyRuntime ? 1200f : 2400f,
                DistanceFadeLength = legacyRuntime ? 600f : 1200f,
            };
            if (Enhanced && shadow) EnhancedShadows.Local(omni, _mapLighting);
            _lightsRoot!.AddChild(omni);
        }
        if (Enhanced)
            GD.Print($"[MapLighting] {previewLights.Count} live theme lights, " +
                $"{Math.Min(previewLights.Count, _mapLighting.Shadows)} local shadow maps, shadowed sun={directSun}");
        else if (legacyRuntime)
            GD.Print($"[MapLighting] {previewLights.Count} live theme lights ({worldOmniCount} world-affecting), legacy lighting");
    }

    private static void ConfigureSun(DirectionalLight3D sun, DecorLightingPreviewConfig config)
    {
        sun.LightColor = new Color(config.SunColorRgb.X, config.SunColorRgb.Y, config.SunColorRgb.Z).Lerp(Colors.White, 0.22f);
        sun.LightEnergy = config.SunEnergy * .57f;
        sun.ShadowEnabled = true;
        sun.DirectionalShadowMaxDistance = MathF.Max(2048, sun.DirectionalShadowMaxDistance);
        var travel = new Vector3(config.SunTravelDirectionGodot.X, config.SunTravelDirectionGodot.Y,
            config.SunTravelDirectionGodot.Z).Normalized();
        if (travel.LengthSquared() > 1e-4f)
        {
            Vector3 up = Mathf.Abs(travel.Y) > 0.99f ? Vector3.Right : Vector3.Up;
            sun.LookAtFromPosition(sun.Position, sun.Position + travel, up);
        }
    }

    private void EnsureSolidDiagnosticGeometryBuilt()
    {
        if (_solidDiagnosticBuilt)
            return;
        _solidDiagnosticBuilt = true;

        ClearChildren(_solidDiagnosticRoot!);

        // 1. Flat-shaded solid collision hull built from real solid brushes (proves collision is untouched!).
        if (_document is not null)
        {
            ArrayMesh? solidMesh = BuildSolidCollisionDiagnosticMesh(_document);
            if (solidMesh is not null)
            {
                var solidMat = new ShaderMaterial { Shader = EditorDecorShader.FlatInstance };
                EditorDecorShader.ApplyDiagnosticOverlay(
                    solidMat,
                    EditorDecorOverlayMode.SolidView,
                    SolidCollisionTint,
                    _cutawayEnabled,
                    _cutawayYMax);

                _solidDiagnosticRoot!.AddChild(new MeshInstance3D
                {
                    Name = "SolidCollisionHull",
                    Mesh = solidMesh,
                    MaterialOverride = solidMat,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                });
            }
        }

        // 2. Faint wireframe ghost of non-solid decoration piece bounds so mappers see decor is visual-only.
        if (_solution is { Pieces.Count: > 0 })
        {
            ArrayMesh? ghostLines = BuildDecorGhostWireMesh(_solution.Pieces, GhostDecorWireColor);
            if (ghostLines is not null)
            {
                var ghostMat = new StandardMaterial3D
                {
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                    VertexColorUseAsAlbedo = true,
                    Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                    CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                };
                _solidDiagnosticRoot!.AddChild(new MeshInstance3D
                {
                    Name = "VisualOnlyDecorGhosts",
                    Mesh = ghostLines,
                    MaterialOverride = ghostMat,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                });
            }
        }
    }

    // =============================================================================================
    //  Compare Mode & Atmosphere Application / Restoration
    // =============================================================================================

    private bool ShowsMapBehindSkins => _cutawayEnabled || _solution is null || !_compareState.ShowsSurfaceOverlays
        || _compareState.UsesSplitWipe || _compareState.ShowsSolidDiagnostic;

    private void ApplyCurrentCompareVisuals()
    {
        EnsureContainerNodes();

        DecorCompareMode mode = _compareState.ActiveMode;
        bool showDecor = _compareState.ShowsDecorGeometry;
        bool showSurfaces = _compareState.ShowsSurfaceOverlays;
        bool splitWipe = _compareState.UsesSplitWipe;
        bool solidDiag = _compareState.ShowsSolidDiagnostic;

        _piecesRoot!.Visible = showDecor;
        _surfacesRoot!.Visible = showSurfaces;
        _lightsRoot!.Visible = showDecor;
        VmapMapBuilder.ShowCoveredFaces(ShowsMapBehindSkins);
        // A depth pass cannot see the uncut geometry behind a split view.
        if (_contactShadows != null) _contactShadows.Visible = mode == DecorCompareMode.Decorated;
        _highlightRoot!.Visible = showDecor;

        if (solidDiag)
        {
            EnsureSolidDiagnosticGeometryBuilt();
            _solidDiagnosticRoot!.Visible = true;
        }
        else
        {
            _solidDiagnosticRoot!.Visible = false;
        }

        EditorDecorOverlayMode overlayMode = solidDiag
            ? EditorDecorOverlayMode.SolidView
            : EditorDecorOverlayMode.None;
        Color overlayTint = solidDiag ? SolidCollisionTint : Colors.White;

        for (int i = 0; i < _activeMaterials.Count; i++)
        {
            ShaderMaterial mat = _activeMaterials[i];
            if (!GodotObject.IsInstanceValid(mat))
                continue;
            EditorDecorShader.ApplySplitWipe(mat, enabled: splitWipe, _compareState.SplitX);
            EditorDecorShader.ApplyDiagnosticOverlay(mat, overlayMode, overlayTint, _cutawayEnabled, _cutawayYMax);
        }

        if (_compareState.UsesThemeAtmosphere && _solution is not null)
        {
            if (!_atmosphereDeferred)
                ApplyAtmosphere(_lightingConfig);
        }
        else
            RestoreAtmosphere();
    }

    private Sky? SkyOf(DecorLightingPreviewConfig config)
    {
        if (string.IsNullOrEmpty(config.SkyId) || _assets is null) return null;
        if (!_skyCache.TryGetValue(config.SkyId, out Sky? sky))
            _skyCache[config.SkyId] = sky = SkyboxLoader.TryBuildByName(config.SkyId, _assets);
        return sky;
    }

    private void ApplyAtmosphere(DecorLightingPreviewConfig config)
    {
        TryAutoDiscoverAtmosphere();

        if (_targetEnv is not null && GodotObject.IsInstanceValid(_targetEnv))
        {
            EditorLighting.ShowAtFullLight(_targetEnv, false);
            if (!_savedEnv.HasValue || !ReferenceEquals(_savedEnv.Value.Env, _targetEnv))
            {
                Atmosphere.AtmosphereHost.Current?.ReleaseFog();   // the weather's fog is not part of the original scene
                _savedEnv = new SavedEnvironmentState(_targetEnv);
            }

            // Sky. A sky that the mapper chose for the map goes before the theme's.
            if (Atmosphere.AtmosphereHost.Current?.HasSky != true && SkyOf(config) is { } sky)
            {
                _targetEnv.BackgroundMode = Godot.Environment.BGMode.Sky;
                _targetEnv.Sky = sky;
            }

            _targetEnv.TonemapMode = Godot.Environment.ToneMapper.Filmic;
            if (!config.PreserveOriginalMapLights)
            {
                // The built-in pass crushed bare brush models to near-black
                // on Stormkeep. Keep the limited, short-range term separate
                // from the underlying lighting and occlusion buffers.
                _targetEnv.SsaoEnabled = false;
                if (Enhanced)
                    _targetEnv.SdfgiEnabled = false;
                // The walls already carry baked reflections of their room. What the screen pass adds
                // on top is hard to find in a picture and costs a tenth of a frame.
                if (Enhanced && _mapLighting.Quality > 1 && EnhancedShadows.Forward)
                    _targetEnv.SsrEnabled = true;
                else if (_savedEnv.HasValue) _targetEnv.SsrEnabled = _savedEnv.Value.Reflections;
            }

            // Ambient
            if (!config.PreserveOriginalMapLights && config.AmbientEnergy > 0f)
            {
                _targetEnv.AmbientLightSource = Godot.Environment.AmbientSource.Color;
                // Enhanced already integrates sky and diffuse light into the skin atlas.
                // Keep the response monotonic, even when the brightness dial is very low.
                float energy = config.AmbientEnergy;
                float indirect = MathF.Sqrt(energy * (Enhanced ? .116f : .62f));
                _targetEnv.AmbientLightColor = new Color(
                    config.AmbientColorRgb.X,
                    config.AmbientColorRgb.Y,
                    config.AmbientColorRgb.Z).Lerp(Colors.White, Math.Clamp(0.38f + (1f - energy / indirect) * 0.48f, 0, 1));
                _targetEnv.AmbientLightEnergy = indirect;
            }

            // Fog
            _targetEnv.FogEnabled = config.FogEnabled;
            if (config.FogEnabled)
            {
                _targetEnv.FogLightColor = new Color(
                    config.FogColorRgb.X,
                    config.FogColorRgb.Y,
                    config.FogColorRgb.Z);
                // Distances here are Quake units. Keep the near field legible even in large atriums.
                _targetEnv.FogDensity = MathF.Min(0.00042f, config.FogDensity * 0.28f);
                _targetEnv.FogSkyAffect = config.FogSkyAffect * .48f;
            }
        }

        if (_targetSun is not null && GodotObject.IsInstanceValid(_targetSun) && !config.PreserveOriginalMapLights)
        {
            if (Enhanced)
            {
                _sceneSunLayers ??= _targetSun.LightCullMask;
                _targetSun.LightCullMask &= ~EditorLighting.WorldLayers;
            }
            else
            {
                _savedSun ??= new SavedSunState(_targetSun);
                _targetSun.Visible = config.HasSun;
                if (_targetSun.Visible) ConfigureSun(_targetSun, config);
            }
        }

        PassAmbient();
        DepthFirst(Enhanced && EnhancedShadows.Forward);
        _atmosphereApplied = true;
    }

    private const string DepthFirstSetting = "rendering/driver/depth_prepass/enable";
    private static int s_depthFirst;
    private static bool s_depthFirstBefore;
    private bool _depthFirst;

    /// <summary>
    /// Draws the depth of the solid scene before its colour while a decorated map is on the screen.
    /// A pixel of a decorated wall costs far more than one of a lightmapped wall, and Godot sorts solid
    /// meshes by material, so without this a wall hidden behind another one is often shaded in full.
    /// The project leaves it off for ordinary maps, where the second submission costs more than it saves.
    /// </summary>
    private void DepthFirst(bool on)
    {
        if (on == _depthFirst) return;
        _depthFirst = on;
        if (on && s_depthFirst++ == 0)
        {
            s_depthFirstBefore = ProjectSettings.GetSetting(DepthFirstSetting, false).AsBool();
            ProjectSettings.SetSetting(DepthFirstSetting, true);
        }
        else if (!on && --s_depthFirst == 0)
            ProjectSettings.SetSetting(DepthFirstSetting, s_depthFirstBefore);
    }

    private void RestoreAtmosphere()
    {
        DepthFirst(false);
        if (_sceneSunLayers is { } mask && _targetSun is not null && GodotObject.IsInstanceValid(_targetSun))
            _targetSun.LightCullMask = mask;
        _sceneSunLayers = null;
        if (!_atmosphereApplied && !_savedEnv.HasValue && !_savedSun.HasValue)
            return;

        if (_savedEnv.HasValue)
        {
            EditorLighting.ShowAtFullLight(_savedEnv.Value.Env, false);
            Atmosphere.AtmosphereHost.Current?.ReleaseFog();
            _savedEnv.Value.Restore();
            _savedEnv = null;
        }
        if (_savedSun.HasValue)
        {
            _savedSun.Value.Restore();
            _savedSun = null;
        }

        _atmosphereApplied = false;
    }

    private void TryAutoDiscoverAtmosphere()
    {
        if (_targetEnv is not null && GodotObject.IsInstanceValid(_targetEnv)
            && _targetSun is not null && GodotObject.IsInstanceValid(_targetSun))
        {
            return;
        }

        Node? root = GetTree()?.Root ?? GetParent();
        if (root is null)
            return;

        FindAtmosphereRecursive(root);
    }

    private void FindAtmosphereRecursive(Node node)
    {
        if (_targetEnv is not null && _targetSun is not null)
            return;

        int childCount = node.GetChildCount();
        for (int i = 0; i < childCount; i++)
        {
            Node child = node.GetChild(i);
            if (ReferenceEquals(child, this))
                continue;

            if (_targetEnv is null && child is WorldEnvironment we && we.Environment is not null)
                _targetEnv = we.Environment;
            else if (_targetSun is null && child is DirectionalLight3D dl)
                _targetSun = dl;

            if (_targetEnv is not null && _targetSun is not null)
                return;

            if (child.GetChildCount() > 0)
                FindAtmosphereRecursive(child);
        }
    }

    // =============================================================================================
    //  Geometry & Texture Resolution Helpers
    // =============================================================================================

    private static void ResolveTextures(
        AssetSystem? assets,
        string? materialName,
        out Texture2D? albedo,
        out Texture2D? normal,
        out Texture2D? glow,
        out float alphaCutoff,
        out float glowEnergy)
    {
        albedo = null;
        normal = null;
        glow = null;
        alphaCutoff = 0f;
        glowEnergy = 0f;

        if (assets is null || string.IsNullOrWhiteSpace(materialName))
            return;

        string normalized = materialName.Trim().Replace('\\', '/');
        AssetSystem.LightmapDiffuse diffuse = assets.ResolveLightmapDiffuse(normalized);
        albedo = diffuse.Texture ?? assets.LoadTexture(normalized);
        normal = diffuse.Normal;
        glow = diffuse.Glow;
        alphaCutoff = diffuse.AlphaCutoff;
        if (glow is not null)
        {
            glowEnergy = 1.0f;
        }
        else
        {
            float emit = VmapMapBuilder.SurfaceEmit(assets, normalized);
            if (emit > 0f)
            {
                glow = albedo;
                glowEnergy = Math.Clamp(emit / 1000f, 0.3f, 1.4f);
            }
        }
    }

    private static ArrayMesh? BuildSolidCollisionDiagnosticMesh(VmapDocument doc)
    {
        var verts = new List<Vector3>(1024);
        var norms = new List<Vector3>(1024);
        var uvs = new List<Vector2>(1024);
        var indices = new List<int>(1536);

        const float surfaceBias = 0.45f;

        for (int b = 0; b < doc.Brushes.Count; b++)
        {
            VmapBrush brush = doc.Brushes[b];
            if (brush.IsToolBrush)
                continue;

            NVec3[][] windings = VmapWinding.BuildBrushWindings(brush);
            for (int f = 0; f < windings.Length && f < brush.Faces.Count; f++)
            {
                NVec3[] w = windings[f];
                if (w.Length < 3)
                    continue;

                VmapFace face = brush.Faces[f];
                if ((face.SurfaceFlags & VmapGeometryBuilder.SurfaceSky) != 0)
                    continue;

                float nLen = face.Plane.Normal.Length();
                if (nLen < 1e-6f)
                    continue;
                NVec3 nQuake = face.Plane.Normal / nLen;
                Vector3 nGodot = Coords.ToGodot(nQuake).Normalized();

                int baseIdx = verts.Count;
                for (int v = 0; v < w.Length; v++)
                {
                    verts.Add(Coords.ToGodot(w[v] + nQuake * surfaceBias));
                    norms.Add(nGodot);
                    uvs.Add(Vector2.Zero);
                }

                for (int v = 1; v + 1 < w.Length; v++)
                {
                    indices.Add(baseIdx);
                    indices.Add(baseIdx + v + 1);
                    indices.Add(baseIdx + v);
                }
            }
        }

        if (verts.Count == 0 || indices.Count < 3)
            return null;

        using var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arrays[(int)Mesh.ArrayType.Normal] = norms.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV] = uvs.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV2] = uvs.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = indices.ToArray();

        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private static ArrayMesh? BuildDecorGhostWireMesh(IReadOnlyList<DecorSolvedPiece> pieces, Color color)
    {
        var lineVerts = new List<Vector3>(pieces.Count * 24);
        var lineCols = new List<Color>(pieces.Count * 24);

        for (int i = 0; i < pieces.Count; i++)
        {
            DecorSolvedPiece p = pieces[i];
            if (p is null)
                continue;
            NVec3 lo = NVec3.Min(p.BoundsMin, p.BoundsMax);
            NVec3 hi = NVec3.Max(p.BoundsMin, p.BoundsMax);
            if ((hi - lo).LengthSquared() < 1e-3f)
                continue;
            AppendBoxWireEdges(lineVerts, lineCols, lo, hi, color);
        }

        if (lineVerts.Count < 2)
            return null;

        using var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = lineVerts.ToArray();
        arrays[(int)Mesh.ArrayType.Color] = lineCols.ToArray();

        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Lines, arrays);
        return mesh;
    }

    private static ArrayMesh BuildWireBoxMesh(NVec3 lo, NVec3 hi, Color color)
    {
        var verts = new List<Vector3>(24);
        var cols = new List<Color>(24);
        AppendBoxWireEdges(verts, cols, lo, hi, color);

        using var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arrays[(int)Mesh.ArrayType.Color] = cols.ToArray();

        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Lines, arrays);
        return mesh;
    }

    private static void AppendBoxWireEdges(List<Vector3> verts, List<Color> cols, NVec3 lo, NVec3 hi, Color color)
    {
        Vector3 c000 = Coords.ToGodot(new NVec3(lo.X, lo.Y, lo.Z));
        Vector3 c100 = Coords.ToGodot(new NVec3(hi.X, lo.Y, lo.Z));
        Vector3 c110 = Coords.ToGodot(new NVec3(hi.X, hi.Y, lo.Z));
        Vector3 c010 = Coords.ToGodot(new NVec3(lo.X, hi.Y, lo.Z));
        Vector3 c001 = Coords.ToGodot(new NVec3(lo.X, lo.Y, hi.Z));
        Vector3 c101 = Coords.ToGodot(new NVec3(hi.X, lo.Y, hi.Z));
        Vector3 c111 = Coords.ToGodot(new NVec3(hi.X, hi.Y, hi.Z));
        Vector3 c011 = Coords.ToGodot(new NVec3(lo.X, hi.Y, hi.Z));

        void Edge(Vector3 a, Vector3 b)
        {
            verts.Add(a);
            verts.Add(b);
            cols.Add(color);
            cols.Add(color);
        }

        // Bottom ring
        Edge(c000, c100); Edge(c100, c110); Edge(c110, c010); Edge(c010, c000);
        // Top ring
        Edge(c001, c101); Edge(c101, c111); Edge(c111, c011); Edge(c011, c001);
        // Vertical pillars
        Edge(c000, c001); Edge(c100, c101); Edge(c110, c111); Edge(c010, c011);
    }

    private static string SanitizeNodeToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "mat";
        int slash = raw.LastIndexOf('/');
        string tail = slash >= 0 && slash + 1 < raw.Length ? raw[(slash + 1)..] : raw;
        Span<char> buf = stackalloc char[Math.Min(tail.Length, 24)];
        int n = 0;
        for (int i = 0; i < tail.Length && n < buf.Length; i++)
        {
            char c = tail[i];
            buf[n++] = char.IsLetterOrDigit(c) ? c : '_';
        }
        return n > 0 ? new string(buf[..n]) : "mat";
    }
}
