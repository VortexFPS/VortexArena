using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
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
///   <item><b>Zero <c>_Process</c> overhead:</b> all work is purely event-driven on <see cref="ApplySolution"/>,
///     <see cref="SetCompareMode"/>, <see cref="SetSplitWipeX"/>, <see cref="HighlightPiece"/>, and <see cref="Clear"/>.</item>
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
    private static readonly Color HighlightBoxColor = new(1.00f, 0.76f, 0.14f, 0.96f);
    private static readonly Color HighlightFillColor = new(1.00f, 0.72f, 0.12f, 0.24f);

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

        public SavedSunState(DirectionalLight3D sun)
        {
            Sun = sun;
            Visible = sun.Visible;
            LightColor = sun.LightColor;
            LightEnergy = sun.LightEnergy;
            Transform = sun.Transform;
            ShadowEnabled = sun.ShadowEnabled;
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
        }
    }

    private readonly DecorCompareState _compareState = new();
    private readonly List<ShaderMaterial> _activeMaterials = new();
    private readonly Dictionary<int, ShaderMaterial> _resolvedSurfaceMaterials = new();
    private readonly Dictionary<(int BrushId, int FaceIndex), ShaderMaterial> _resolvedFaceMaterials = new();
    private readonly Dictionary<string, DecorSolvedPiece> _piecesById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Sky?> _skyCache = new(StringComparer.OrdinalIgnoreCase);

    private Node3D? _piecesRoot;
    private Node3D? _surfacesRoot;
    private Node3D? _lightsRoot;
    private Node3D? _solidDiagnosticRoot;
    private Node3D? _highlightRoot;

    private DecorSolution? _solution;
    private VmapDocument? _document;
    private AssetSystem? _assets;
    private DecorMeshBatchResult _batchResult = DecorMeshBatchResult.Empty;
    private DecorLightingPreviewConfig _lightingConfig = DecorLightingPreviewConfig.Empty;

    private Godot.Environment? _targetEnv;
    private DirectionalLight3D? _targetSun;
    private SavedEnvironmentState? _savedEnv;
    private SavedSunState? _savedSun;
    private bool _atmosphereApplied;
    private bool _solidDiagnosticBuilt;
    private float _unlitAmbientFloor;

    private bool _cutawayEnabled;
    private float _cutawayYMax = 1e9f;
    private string _highlightedPieceId = string.Empty;

    /// <summary>Current rendered <see cref="DecorSolution"/>, or null when cleared.</summary>
    public DecorSolution? CurrentSolution => _solution;

    /// <summary>Current batched draw-call layout produced by <see cref="DecorMeshBatcher"/>.</summary>
    public DecorMeshBatchResult BatchResult => _batchResult;

    /// <summary>Current deterministic preview/bake lighting configuration derived from <see cref="CurrentSolution"/>.</summary>
    public DecorLightingPreviewConfig LightingConfig => _lightingConfig;

    /// <summary>Current compare/diagnostic mode state (<see cref="DecorCompareMode"/> and split-wipe X).</summary>
    public DecorCompareState CompareState => _compareState;

    /// <summary>Active compare mode shorthand.</summary>
    public DecorCompareMode CompareMode => _compareState.ActiveMode;

    /// <summary>Current horizontal split-wipe coordinate in <c>[0.02, 0.98]</c>.</summary>
    public float SplitWipeX => _compareState.SplitX;

    /// <summary>Currently highlighted piece ID (empty when no piece is highlighted).</summary>
    public string HighlightedPieceId => _highlightedPieceId;

    /// <summary>Resolved per-<see cref="DecorSolvedSurface.SurfaceRunId"/> <see cref="ShaderMaterial"/>s with D2 blend masks.</summary>
    public IReadOnlyDictionary<int, ShaderMaterial> ResolvedSurfaceMaterials => _resolvedSurfaceMaterials;

    /// <summary>Resolved per-brush-face <see cref="ShaderMaterial"/> lookup for direct surface consumers.</summary>
    public IReadOnlyDictionary<(int BrushId, int FaceIndex), ShaderMaterial> ResolvedFaceMaterials => _resolvedFaceMaterials;

    /// <summary>Every live <see cref="EditorDecorShader"/> material managed by this renderer (pieces + surfaces).</summary>
    public IReadOnlyList<ShaderMaterial> ActiveMaterials => _activeMaterials;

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
        RestoreAtmosphere();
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
        float unlitAmbientFloor = 0f)
    {
        EnsureContainerNodes();
        _unlitAmbientFloor = float.IsFinite(unlitAmbientFloor) && unlitAmbientFloor > 0f ? unlitAmbientFloor : 0f;

        if (worldEnvironment is not null || sceneSun is not null)
            BindSceneAtmosphere(worldEnvironment ?? _targetEnv, sceneSun ?? _targetSun);
        else
            TryAutoDiscoverAtmosphere();

        if (solution is null)
        {
            Clear();
            return;
        }

        ClearGeneratedNodesOnly();

        _solution = solution;
        _document = doc;
        _assets = assets;
        _solidDiagnosticBuilt = false;

        // Index pieces for O(1) highlight lookup.
        for (int i = 0; i < solution.Pieces.Count; i++)
        {
            DecorSolvedPiece p = solution.Pieces[i];
            if (p is not null && !string.IsNullOrEmpty(p.PieceId))
                _piecesById[p.PieceId] = p;
        }

        // 1. Batched kit geometry meshes (1 draw call per unique material/grade/flags per room).
        _batchResult = DecorMeshBatcher.BatchSolution(solution);
        BuildKitGeometryNodes(_batchResult, assets);

        // 2. Surface material / weathering overlays + ResolvedSurfaceMaterials dictionary.
        BuildSurfaceMaterialsAndOverlays(solution, doc, assets);

        // 3. Budgeted dynamic preview lights + complete P3 bake light config.
        _lightingConfig = DecorLightingPreviewConfig.Build(
            solution,
            keepCustomLights: keepCustomLights,
            maxDynamicPreviewLights: maxDynamicPreviewLights,
            authoredLightRoomIds: authoredLightRoomIds,
            brightnessScale: previewBrightnessScale);
        BuildDynamicPreviewLights(_lightingConfig);

        // 4. Re-apply active compare mode, cutaway, and piece highlight cleanly.
        ApplyCurrentCompareVisuals();

        if (!string.IsNullOrEmpty(_highlightedPieceId))
            HighlightPiece(_highlightedPieceId);
    }

    /// <summary>
    /// Remove all rendered decoration meshes, surface overlays, preview lights, and highlights, and
    /// restore the scene's original <see cref="Godot.Environment"/> and <see cref="DirectionalLight3D"/>.
    /// </summary>
    public void Clear()
    {
        RestoreAtmosphere();
        ClearGeneratedNodesOnly();
        _solution = null;
        _document = null;
        _batchResult = DecorMeshBatchResult.Empty;
        _lightingConfig = DecorLightingPreviewConfig.Empty;
        _highlightedPieceId = string.Empty;
        _solidDiagnosticBuilt = false;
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
    //  Public API — Step 3 Refine Piece Highlighting & Ray-Picking
    // =============================================================================================

    /// <summary>
    /// Highlight a single selected decoration piece by <paramref name="pieceId"/> with an amber bounding box
    /// and subtle emissive frame. Pass null or empty to clear the selection highlight.
    /// </summary>
    public void HighlightPiece(string? pieceId)
    {
        EnsureContainerNodes();
        ClearChildren(_highlightRoot!);
        _highlightedPieceId = pieceId?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(_highlightedPieceId)
            || !_piecesById.TryGetValue(_highlightedPieceId, out DecorSolvedPiece? piece))
        {
            return;
        }

        NVec3 bMin = NVec3.Min(piece.BoundsMin, piece.BoundsMax);
        NVec3 bMax = NVec3.Max(piece.BoundsMin, piece.BoundsMax);
        // Inflate slightly so the amber frame sits cleanly around thin sweeps and panels.
        NVec3 pad = new(1.25f, 1.25f, 1.25f);
        bMin -= pad;
        bMax += pad;

        ArrayMesh wireMesh = BuildWireBoxMesh(bMin, bMax, HighlightBoxColor);
        var wireMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            NoDepthTest = true,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
        };
        _highlightRoot!.AddChild(new MeshInstance3D
        {
            Name = "SelectedPieceWire",
            Mesh = wireMesh,
            MaterialOverride = wireMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
        });

        // Subtle emissive highlight shell over the piece's actual mesh (when available).
        if (piece.Mesh is { IsEmpty: false } meshData)
        {
            ArrayMesh? pieceMesh = BuildPieceHighlightMesh(meshData);
            if (pieceMesh is not null)
            {
                var shellMat = new StandardMaterial3D
                {
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                    AlbedoColor = HighlightFillColor,
                    Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                    CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                    DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled,
                };
                _highlightRoot.AddChild(new MeshInstance3D
                {
                    Name = "SelectedPieceGlow",
                    Mesh = pieceMesh,
                    MaterialOverride = shellMat,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                });
            }
        }

        _highlightRoot.Visible = _compareState.ShowsDecorGeometry;
    }

    /// <summary>
    /// Pick the closest rendered <see cref="DecorSolvedPiece"/> intersected by a Quake-space ray
    /// (for Step 3 Refine clicks). Returns null if no piece is hit or decoration is hidden.
    /// </summary>
    public DecorSolvedPiece? PickPiece(NVec3 rayOriginQuake, NVec3 rayDirQuake, float maxDist = 4096f)
    {
        if (_solution is null || !_compareState.ShowsDecorGeometry)
            return null;
        return DecorPiecePicker.PickPiece(_solution.Pieces, rayOriginQuake, rayDirQuake, maxDist);
    }

    /// <summary>Detailed ray-pick returning piece, distance, hit position, and surface normal in Quake space.</summary>
    public DecorPiecePickHit? PickPieceHit(NVec3 rayOriginQuake, NVec3 rayDirQuake, float maxDist = 4096f)
    {
        if (_solution is null || !_compareState.ShowsDecorGeometry)
            return null;
        return DecorPiecePicker.PickClosest(_solution.Pieces, rayOriginQuake, rayDirQuake, maxDist);
    }

    /// <summary>Godot-space convenience overload converting ray origin and direction through <see cref="Coords.ToQuake"/>.</summary>
    public DecorSolvedPiece? PickPieceGodot(Vector3 rayOriginGodot, Vector3 rayDirGodot, float maxDist = 4096f)
        => PickPiece(Coords.ToQuake(rayOriginGodot), Coords.ToQuake(rayDirGodot), maxDist);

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

    private void ClearGeneratedNodesOnly()
    {
        if (_piecesRoot is not null && GodotObject.IsInstanceValid(_piecesRoot))
            ClearChildren(_piecesRoot);
        if (_surfacesRoot is not null && GodotObject.IsInstanceValid(_surfacesRoot))
            ClearChildren(_surfacesRoot);
        if (_lightsRoot is not null && GodotObject.IsInstanceValid(_lightsRoot))
            ClearChildren(_lightsRoot);
        if (_solidDiagnosticRoot is not null && GodotObject.IsInstanceValid(_solidDiagnosticRoot))
            ClearChildren(_solidDiagnosticRoot);
        if (_highlightRoot is not null && GodotObject.IsInstanceValid(_highlightRoot))
            ClearChildren(_highlightRoot);

        _activeMaterials.Clear();
        _resolvedSurfaceMaterials.Clear();
        _resolvedFaceMaterials.Clear();
        _piecesById.Clear();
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

    private void BuildKitGeometryNodes(DecorMeshBatchResult batchResult, AssetSystem? assets)
    {
        if (batchResult.Batches.Count == 0)
            return;

        var roomNodes = new Dictionary<int, Node3D>();

        for (int i = 0; i < batchResult.Batches.Count; i++)
        {
            DecorMeshBatch batch = batchResult.Batches[i];
            if (batch.MergedMesh.IsEmpty)
                continue;

            if (!roomNodes.TryGetValue(batch.RoomId, out Node3D? roomNode))
            {
                roomNode = new Node3D { Name = $"DecorRoom_{batch.RoomId}" };
                _piecesRoot!.AddChild(roomNode);
                roomNodes[batch.RoomId] = roomNode;
            }

            ArrayMesh? arrayMesh = UploadBatchArrayMesh(batch);
            if (arrayMesh is null)
                continue;

            ShaderMaterial material = CreateBatchMaterial(batch, assets);
            _activeMaterials.Add(material);

            // Render-only MeshInstance3D — strictly ZERO StaticBody3D / CollisionShape3D (D14 parity).
            var instance = new MeshInstance3D
            {
                Name = $"Batch_{i}_{SanitizeNodeToken(batch.MaterialName)}",
                Mesh = arrayMesh,
                MaterialOverride = material,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            };
            roomNode.AddChild(instance);
        }
    }

    private static ArrayMesh? UploadBatchArrayMesh(DecorMeshBatch batch)
    {
        batch.BuildGodotSpaceBuffers(
            out NVec3[] pos,
            out NVec3[] norm,
            out NVec2[] uvs,
            out NVec4[] cols,
            out int[] idx);

        if (pos.Length == 0 || idx.Length < 3)
            return null;

        var gPos = new Vector3[pos.Length];
        var gNorm = new Vector3[pos.Length];
        var gUv = new Vector2[pos.Length];
        var gUv2 = new Vector2[pos.Length];
        var gCol = new Color[pos.Length];

        for (int i = 0; i < pos.Length; i++)
        {
            gPos[i] = new Vector3(pos[i].X, pos[i].Y, pos[i].Z);
            gNorm[i] = new Vector3(norm[i].X, norm[i].Y, norm[i].Z);
            gUv[i] = new Vector2(uvs[i].X, uvs[i].Y);
            gUv2[i] = gUv[i];
            gCol[i] = new Color(cols[i].X, cols[i].Y, cols[i].Z, cols[i].W);
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = gPos;
        arrays[(int)Mesh.ArrayType.Normal] = gNorm;
        arrays[(int)Mesh.ArrayType.TexUV] = gUv;
        arrays[(int)Mesh.ArrayType.TexUV2] = gUv2;
        arrays[(int)Mesh.ArrayType.Color] = gCol;
        arrays[(int)Mesh.ArrayType.Index] = idx;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private ShaderMaterial CreateBatchMaterial(DecorMeshBatch batch, AssetSystem? assets)
    {
        ResolveTextures(assets, batch.MaterialName, out Texture2D? albedo, out Texture2D? normal,
            out Texture2D? glow, out float alphaCutoff, out float glowEnergy);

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
            baseTex: albedo,
            overlayTextures: null,
            blendMaskTex: null,
            normalTex: normal,
            glowTex: glow,
            glowEnergy: glowEnergy,
            alphaCutoff: batch.IsSoft && alphaCutoff <= 0f ? 0.35f : alphaCutoff,
            mode: shaderMode);

        if (batch.IsGlass)
            mat.SetShaderParameter(EditorDecorShader.GlassAlphaParam, 0.62f);
        else if (_unlitAmbientFloor > 0f)
            mat.SetShaderParameter(EditorDecorShader.UnlitAmbientFloorParam, _unlitAmbientFloor);

        return mat;
    }

    private void BuildSurfaceMaterialsAndOverlays(DecorSolution solution, VmapDocument? doc, AssetSystem? assets)
    {
        if (solution.Surfaces.Count == 0)
            return;

        for (int i = 0; i < solution.Surfaces.Count; i++)
        {
            DecorSolvedSurface surface = solution.Surfaces[i];
            if (surface is null || surface.PreservedCustomTexture)
                continue;

            ShaderMaterial mat = CreateSurfaceMaterial(surface, assets, _unlitAmbientFloor);
            _resolvedSurfaceMaterials[surface.SurfaceRunId] = mat;
            _activeMaterials.Add(mat);

            if (surface.SourceFaces.Count > 0)
            {
                for (int f = 0; f < surface.SourceFaces.Count; f++)
                    _resolvedFaceMaterials[surface.SourceFaces[f]] = mat;
            }
            else if (surface.BrushId > 0 && surface.FaceIndex >= 0)
            {
                _resolvedFaceMaterials[(surface.BrushId, surface.FaceIndex)] = mat;
            }

            if (doc is null)
                continue;

            DecorSurfaceSkinMesh skin = DecorSurfaceSkinBuilder.Build(doc, surface);
            if (skin.IsEmpty)
                continue;

            ArrayMesh? skinMesh = UploadSurfaceSkinMesh(skin);
            if (skinMesh is null)
                continue;

            // Render-only thin offset skin over brush faces — zero collision created (D14).
            var inst = new MeshInstance3D
            {
                Name = $"SurfaceOverlay_R{surface.RoomId}_S{surface.SurfaceRunId}",
                Mesh = skinMesh,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            };
            _surfacesRoot!.AddChild(inst);
        }
    }

    private static ShaderMaterial CreateSurfaceMaterial(
        DecorSolvedSurface surface, AssetSystem? assets, float unlitAmbientFloor = 0f)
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

        Texture2D? blendMaskTex = CreateBlendMaskTexture(surface.BlendMaskRgba, surface.MaskRes);

        ShaderMaterial mat = EditorDecorShader.CreateMaterial(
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
        if (unlitAmbientFloor > 0f)
            mat.SetShaderParameter(EditorDecorShader.UnlitAmbientFloorParam, unlitAmbientFloor);
        return mat;
    }

    private static ImageTexture? CreateBlendMaskTexture(byte[]? rgba, int res)
    {
        if (rgba is null || res < 2 || rgba.Length != res * res * 4)
            return null;

        Image img = Image.CreateFromData(res, res, useMipmaps: false, Image.Format.Rgba8, rgba);
        return ImageTexture.CreateFromImage(img);
    }

    private static ArrayMesh? UploadSurfaceSkinMesh(DecorSurfaceSkinMesh skin)
    {
        int vc = skin.VerticesQuake.Count;
        int ic = skin.Indices.Count;
        if (vc == 0 || ic < 3)
            return null;

        var gPos = new Vector3[vc];
        var gNorm = new Vector3[vc];
        var gUv1 = new Vector2[vc];
        var gUv2 = new Vector2[vc];
        var indices = new int[ic];

        for (int i = 0; i < vc; i++)
        {
            gPos[i] = Coords.ToGodot(skin.VerticesQuake[i]);
            gNorm[i] = Coords.ToGodot(skin.NormalsQuake[i]).Normalized();
            gUv1[i] = new Vector2(skin.Uv1[i].X, skin.Uv1[i].Y);
            gUv2[i] = new Vector2(skin.Uv2[i].X, skin.Uv2[i].Y);
        }

        for (int i = 0; i < ic; i++)
            indices[i] = skin.Indices[i];

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = gPos;
        arrays[(int)Mesh.ArrayType.Normal] = gNorm;
        arrays[(int)Mesh.ArrayType.TexUV] = gUv1;
        arrays[(int)Mesh.ArrayType.TexUV2] = gUv2;
        arrays[(int)Mesh.ArrayType.Index] = indices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private void BuildDynamicPreviewLights(DecorLightingPreviewConfig config)
    {
        IReadOnlyList<DecorPreviewLight> previewLights = config.DynamicPreviewLights;
        for (int i = 0; i < previewLights.Count; i++)
        {
            DecorPreviewLight pl = previewLights[i];
            var omni = new OmniLight3D
            {
                Name = $"DecorLight_{i}_{pl.SourceKind}",
                Position = new Vector3(pl.PositionGodot.X, pl.PositionGodot.Y, pl.PositionGodot.Z),
                LightColor = new Color(pl.ColorRgb.X, pl.ColorRgb.Y, pl.ColorRgb.Z),
                LightEnergy = pl.Energy,
                OmniRange = pl.RangeQuake,
                OmniAttenuation = pl.Attenuation,
                ShadowEnabled = false,
                LightSpecular = pl.SourceKind == DecorLightSourceKind.FairnessFill ? 0.05f : 0.25f,
                DistanceFadeEnabled = true,
                DistanceFadeBegin = 2400f,
                DistanceFadeLength = 1200f,
            };
            _lightsRoot!.AddChild(omni);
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
        _highlightRoot!.Visible = showDecor && !string.IsNullOrEmpty(_highlightedPieceId);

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
            ApplyAtmosphere(_lightingConfig);
        else
            RestoreAtmosphere();
    }

    private void ApplyAtmosphere(DecorLightingPreviewConfig config)
    {
        TryAutoDiscoverAtmosphere();

        if (_targetEnv is not null && GodotObject.IsInstanceValid(_targetEnv))
        {
            if (!_savedEnv.HasValue || !ReferenceEquals(_savedEnv.Value.Env, _targetEnv))
                _savedEnv = new SavedEnvironmentState(_targetEnv);

            // Sky
            if (!string.IsNullOrEmpty(config.SkyId) && _assets is not null)
            {
                if (!_skyCache.TryGetValue(config.SkyId, out Sky? cachedSky))
                {
                    cachedSky = SkyboxLoader.TryBuildByName(config.SkyId, _assets);
                    _skyCache[config.SkyId] = cachedSky;
                }
                if (cachedSky is not null)
                {
                    _targetEnv.BackgroundMode = Godot.Environment.BGMode.Sky;
                    _targetEnv.Sky = cachedSky;
                }
            }

            // Ambient
            if (!config.PreserveOriginalMapLights && config.AmbientEnergy > 0f)
            {
                _targetEnv.AmbientLightSource = Godot.Environment.AmbientSource.Color;
                _targetEnv.AmbientLightColor = new Color(
                    config.AmbientColorRgb.X,
                    config.AmbientColorRgb.Y,
                    config.AmbientColorRgb.Z);
                _targetEnv.AmbientLightEnergy = config.AmbientEnergy;
            }

            // Fog
            _targetEnv.FogEnabled = config.FogEnabled;
            if (config.FogEnabled)
            {
                _targetEnv.FogLightColor = new Color(
                    config.FogColorRgb.X,
                    config.FogColorRgb.Y,
                    config.FogColorRgb.Z);
                _targetEnv.FogDensity = config.FogDensity;
                _targetEnv.FogSkyAffect = config.FogSkyAffect;
            }
        }

        if (_targetSun is not null && GodotObject.IsInstanceValid(_targetSun))
        {
            if (!_savedSun.HasValue || !ReferenceEquals(_savedSun.Value.Sun, _targetSun))
                _savedSun = new SavedSunState(_targetSun);

            if (!config.PreserveOriginalMapLights)
            {
                _targetSun.Visible = config.HasSun;
                if (config.HasSun)
                {
                    _targetSun.LightColor = new Color(config.SunColorRgb.X, config.SunColorRgb.Y, config.SunColorRgb.Z);
                    _targetSun.LightEnergy = config.SunEnergy;

                    Vector3 travel = new Vector3(
                        config.SunTravelDirectionGodot.X,
                        config.SunTravelDirectionGodot.Y,
                        config.SunTravelDirectionGodot.Z).Normalized();
                    if (travel.LengthSquared() > 1e-4f)
                    {
                        Vector3 up = Mathf.Abs(travel.Y) > 0.99f ? Vector3.Right : Vector3.Up;
                        _targetSun.LookAtFromPosition(_targetSun.Position, _targetSun.Position + travel, up);
                    }
                }
            }
        }

        _atmosphereApplied = true;
    }

    private void RestoreAtmosphere()
    {
        if (!_atmosphereApplied && !_savedEnv.HasValue && !_savedSun.HasValue)
            return;

        if (_savedEnv.HasValue)
        {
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

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arrays[(int)Mesh.ArrayType.Normal] = norms.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV] = uvs.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV2] = uvs.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = indices.ToArray();

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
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

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = lineVerts.ToArray();
        arrays[(int)Mesh.ArrayType.Color] = lineCols.ToArray();

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Lines, arrays);
        return mesh;
    }

    private static ArrayMesh BuildWireBoxMesh(NVec3 lo, NVec3 hi, Color color)
    {
        var verts = new List<Vector3>(24);
        var cols = new List<Color>(24);
        AppendBoxWireEdges(verts, cols, lo, hi, color);

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arrays[(int)Mesh.ArrayType.Color] = cols.ToArray();

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Lines, arrays);
        return mesh;
    }

    private static ArrayMesh? BuildPieceHighlightMesh(DecorMeshData data)
    {
        int vc = data.Vertices.Count;
        int ic = data.Indices.Count;
        if (vc == 0 || ic < 3)
            return null;

        var gPos = new Vector3[vc];
        var indices = new int[ic];
        for (int i = 0; i < vc; i++)
        {
            NVec3 n = i < data.Normals.Count ? data.Normals[i] : NVec3.UnitZ;
            gPos[i] = Coords.ToGodot(data.Vertices[i] + n * 0.6f);
        }
        for (int i = 0; i < ic; i++)
            indices[i] = data.Indices[i];

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = gPos;
        arrays[(int)Mesh.ArrayType.Index] = indices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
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
