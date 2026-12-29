using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Decor;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Loaders;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    /// <summary>One solution as nodes and materials. While a new theme is built there are two: the one on screen,
    /// and the next one, hidden until it is complete.</summary>
    private sealed class Picture
    {
        public DecorSolution? Solution;
        public VmapDocument? Document;
        public AssetSystem? Assets;
        public MapLighting MapLighting;
        public bool Editable;
        public float UnlitAmbientFloor;
        public DecorLightingPreviewConfig LightingConfig = DecorLightingPreviewConfig.Empty;
        public Func<DecorSolution, DecorLightingPreviewConfig>? LightingFor;
        public Prepared? Prepared; // only while it is being built
        public LightTrace? AirTrace;
        public WallFinishes Finishes = new(null);
        public IReadOnlyList<DecorSkinBatch> Skins = [];
        public IReadOnlyList<DecorSolvedPiece> Former = [];
        public (Vector3[] Points, int[] Indices)? Skylights;
        public (Texture2D Texture, Vector4[] Sites, int Count)? Surroundings;
        public DecorRadiance? RadianceCapture;

        public Node3D? PiecesRoot, ShadowsRoot, SurfacesRoot, LightsRoot;
        public MeshInstance3D? ContactShadows;
        public ImageTexture3D? ContactLight;
        public Vector3 ContactScale, ContactOffset;

        public readonly HashSet<int> SunlitRooms = new();
        public bool DirectSun;
        public readonly List<DecorRoomLight.LiveWorldLight> WorldLiveLights = new();
        public readonly HashSet<ShaderMaterial> SunlitMaterials = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<int, RoomKit> Rooms = new();
        public readonly Dictionary<CasterBlock, MeshInstance3D> ShadowBlocks = new();
        public readonly Dictionary<(KitMaterialKey Key, bool Sunlit, int Cx, int Cy, int Cz), ShaderMaterial> KitMaterials = new();
        public readonly Dictionary<CutoutShadowKey, ShaderMaterial> CutoutShadowMaterials = new();
        public RoomKit? Scatter;
        public readonly Dictionary<Resource, Func<UInt128?>> Uploaded = new(ReferenceEqualityComparer.Instance);
        public readonly List<ShaderMaterial> ActiveMaterials = new();
        public readonly List<ShaderMaterial> SurfaceMaterials = new();
        public readonly Dictionary<ShaderMaterial, (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)> MaterialBounds = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<int, ShaderMaterial> ResolvedSurfaces = new();
        public readonly Dictionary<(int BrushId, int FaceIndex), ShaderMaterial> ResolvedFaces = new();
        public readonly Dictionary<string, DecorSolvedPiece> PiecesById = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Faces of the map that lie wholly behind an opaque skin.</summary>
        public readonly HashSet<(int BrushId, int FaceIndex)> SkinnedFaces = new();
        public readonly List<SunReceiver> Sunlit = new();
        public CancellationTokenSource? Shading;
    }

    // The picture every method below and in the other parts of this class works on. It is the one on screen,
    // except during a build step.
    private Picture _picture = new();

    private DecorSolution? _solution { get => _picture.Solution; set => _picture.Solution = value; }
    private VmapDocument? _document => _picture.Document;
    private AssetSystem? _assets => _picture.Assets;
    private MapLighting _mapLighting => _picture.MapLighting;
    private bool _editable => _picture.Editable;
    private float _unlitAmbientFloor => _picture.UnlitAmbientFloor;
    private bool Enhanced => _mapLighting.Path == LightingPath.Enhanced;
    private DecorLightingPreviewConfig _lightingConfig { get => _picture.LightingConfig; set => _picture.LightingConfig = value; }
    private Func<DecorSolution, DecorLightingPreviewConfig>? _lightingFor { get => _picture.LightingFor; set => _picture.LightingFor = value; }
    private Prepared? _prepared => _picture.Prepared;
    private LightTrace? _airTrace { get => _picture.AirTrace; set => _picture.AirTrace = value; }
    private WallFinishes _finishes { get => _picture.Finishes; set => _picture.Finishes = value; }
    private IReadOnlyList<DecorSkinBatch> _skins { get => _picture.Skins; set => _picture.Skins = value; }
    private IReadOnlyList<DecorSolvedPiece> _former { get => _picture.Former; set => _picture.Former = value; }
    private (Vector3[] Points, int[] Indices)? _skylights { get => _picture.Skylights; set => _picture.Skylights = value; }
    private (Texture2D Texture, Vector4[] Sites, int Count)? _surroundings { get => _picture.Surroundings; set => _picture.Surroundings = value; }
    private DecorRadiance? _radianceCapture { get => _picture.RadianceCapture; set => _picture.RadianceCapture = value; }
    internal MapLighting CurrentMapLighting => _picture.MapLighting;
    internal IReadOnlyList<DecorSkinBatch> CurrentSkins => _picture.Skins;
    internal DecorRadiance? CurrentRadianceCapture => _picture.RadianceCapture;
    private Node3D? _piecesRoot { get => _picture.PiecesRoot; set => _picture.PiecesRoot = value; }
    private Node3D? _shadowsRoot { get => _picture.ShadowsRoot; set => _picture.ShadowsRoot = value; }
    private Node3D? _surfacesRoot { get => _picture.SurfacesRoot; set => _picture.SurfacesRoot = value; }
    private Node3D? _lightsRoot { get => _picture.LightsRoot; set => _picture.LightsRoot = value; }
    private MeshInstance3D? _contactShadows { get => _picture.ContactShadows; set => _picture.ContactShadows = value; }
    private ImageTexture3D? _contactLight { get => _picture.ContactLight; set => _picture.ContactLight = value; }
    private Vector3 _contactScale { get => _picture.ContactScale; set => _picture.ContactScale = value; }
    private Vector3 _contactOffset { get => _picture.ContactOffset; set => _picture.ContactOffset = value; }
    private HashSet<int> _sunlitRooms => _picture.SunlitRooms;
    private Dictionary<int, RoomKit> _rooms => _picture.Rooms;
    private Dictionary<CasterBlock, MeshInstance3D> _shadowBlocks => _picture.ShadowBlocks;
    private Dictionary<(KitMaterialKey Key, bool Sunlit, int Cx, int Cy, int Cz), ShaderMaterial> _kitMaterials => _picture.KitMaterials;
    private Dictionary<CutoutShadowKey, ShaderMaterial> _cutoutShadowMaterials => _picture.CutoutShadowMaterials;
    private RoomKit? _scatter { get => _picture.Scatter; set => _picture.Scatter = value; }
    private Dictionary<Resource, Func<UInt128?>> _uploaded => _picture.Uploaded;
    private List<ShaderMaterial> _activeMaterials => _picture.ActiveMaterials;
    private List<ShaderMaterial> _surfaceMaterials => _picture.SurfaceMaterials;
    private Dictionary<ShaderMaterial, (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)> _materialBounds => _picture.MaterialBounds;
    private Dictionary<int, ShaderMaterial> _resolvedSurfaceMaterials => _picture.ResolvedSurfaces;
    private Dictionary<(int BrushId, int FaceIndex), ShaderMaterial> _resolvedFaceMaterials => _picture.ResolvedFaces;
    private Dictionary<string, DecorSolvedPiece> _piecesById => _picture.PiecesById;
    private HashSet<(int BrushId, int FaceIndex)> _skinnedFaces => _picture.SkinnedFaces;

    private sealed class Build(Picture picture, IEnumerator<bool> steps)
    {
        public Picture Picture { get; } = picture;
        public IEnumerator<bool> Steps { get; } = steps;
        public DecorSolution? PendingEdit { get; set; }
    }

    private Build? _building;
    private Build? _waiting;
    private readonly HashSet<Resource> _mutatedWhileBuilding = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether a solution is on its way to the screen.</summary>
    internal bool Building => _building != null;

    private void Begin(Picture picture, bool surroundings, bool overFrames)
    {
        var build = new Build(picture, BuildSteps(picture.Prepared!, surroundings, overFrames).GetEnumerator());
        // Finish what is under way for the same map, then show the newest. Starting over each time would show
        // nothing at all while someone drags a slider.
        if (overFrames && _building is { } current && ReferenceEquals(current.Picture.Document, picture.Document))
        {
            _waiting = build;
            return;
        }
        CancelBuild();
        Start(build);
        if (overFrames) return;
        while (Step()) { }
        ShowBuilt();
    }

    private void Start(Build build)
    {
        _building = build;
        _mutatedWhileBuilding.Clear();
        KeepUploads();
        var shown = _picture;
        _picture = build.Picture;
        try
        {
            EnsureContainerNodes();
            _piecesRoot!.Visible = _surfacesRoot!.Visible = _lightsRoot!.Visible = false;
        }
        finally { _picture = shown; }
    }

    /// <summary>
    /// Work on the next picture for about <paramref name="budgetMs"/>, and show it once it is complete. The owner
    /// calls this once a frame. A single step cannot be split, so a frame may run over by one step.
    /// </summary>
    /// <returns>True in the frame that shows the new picture.</returns>
    internal bool ContinueBuild(double budgetMs)
    {
        if (_building == null) return false;
        using var scope = Prof.Sample("decor.build");
        long start = Stopwatch.GetTimestamp(); // capture-audit: incremental editor preview frame budget; runtime builds synchronously before play
        for (bool first = true; ; first = false)
        {
            if (!Step())
            {
                // The change of picture has costs of its own, so it gets a frame of its own.
                if (!first) return false;
                ShowBuilt();
                if (_waiting is { } next)
                {
                    _waiting = null;
                    Start(next);
                }
                return true;
            }
            bool waits = !_building.Steps.Current;
            if (waits || Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs) return false; // capture-audit: incremental editor preview frame budget; runtime builds synchronously before play
        }
    }

    private bool Step()
    {
        var shown = _picture;
        _picture = _building!.Picture;
        try
        {
            return _building.Steps.MoveNext();
        }
        catch
        {
            // Keep the present picture rather than failing again in every frame.
            CancelBuild();
            throw;
        }
        finally { _picture = shown; }
    }

    private void ShowBuilt()
    {
        var build = _building!;
        var next = build.Picture;
        _building = null;
        _reusable.Clear();
        next.Prepared = null;
        if (Enhanced || next.MapLighting.Path == LightingPath.Enhanced)
            RestoreAtmosphere();
        Replace(next);
        StyleLiquids();
        // The faces behind the skins would be shaded only to be painted over.
        VmapMapBuilder.CoverFaces(_skinnedFaces, visible: ShowsMapBehindSkins);
        if (_mutatedWhileBuilding.Count > 0)
        {
            var taintedRooms = new HashSet<int>();
            foreach (var (roomId, kit) in _rooms)
                if (kit.Drawn.Exists(d => _mutatedWhileBuilding.Contains(d.Mesh)))
                    taintedRooms.Add(roomId);
            _mutatedWhileBuilding.Clear();
            if (taintedRooms.Count > 0) RebuildRooms(taintedRooms);
        }
        if (build.PendingEdit is { } edited && TryApplyEdit(edited))
            return;
        // Re-apply active compare mode and cutaway cleanly.
        ApplyCurrentCompareVisuals();
    }

    private void Replace(Picture next)
    {
        Discard(_picture, keep: next);
        _picture = next;
        EnsureContainerNodes();
        ClearChildren(_solidDiagnosticRoot!);
        _solidDiagnosticBuilt = false;
        ResetEditVisuals();
    }

    private void CancelBuild()
    {
        _waiting = null;
        _reusable.Clear();
        _mutatedWhileBuilding.Clear();
        if (_building is not { } build) return;
        _building = null;
        build.Steps.Dispose();
        Discard(build.Picture, keep: _picture);
    }

    private void Discard(Picture picture, Picture? keep = null)
    {
        picture.Shading?.Cancel();
        var dead = new HashSet<Resource>();
        if (picture.ContactLight is { } contact && GodotObject.IsInstanceValid(contact))
            dead.Add(contact);
        if (picture.Surroundings is { Texture: { } surr } && GodotObject.IsInstanceValid(surr))
            dead.Add(surr);
        foreach (Resource r in picture.Uploaded.Keys)
            if ((keep is null || !keep.Uploaded.ContainsKey(r)) && GodotObject.IsInstanceValid(r))
                dead.Add(r);
        foreach (ShaderMaterial m in picture.ActiveMaterials)
            if (GodotObject.IsInstanceValid(m))
                dead.Add(m);
        foreach (ShaderMaterial m in picture.CutoutShadowMaterials.Values)
            if (GodotObject.IsInstanceValid(m))
                dead.Add(m);
        picture.ContactLight = null;
        picture.Surroundings = null;
        picture.Uploaded.Clear();
        picture.ActiveMaterials.Clear();
        picture.SurfaceMaterials.Clear();
        picture.MaterialBounds.Clear();
        picture.SunlitMaterials.Clear();
        picture.WorldLiveLights.Clear();
        picture.DirectSun = false;
        picture.KitMaterials.Clear();
        picture.CutoutShadowMaterials.Clear();
        picture.ResolvedSurfaces.Clear();
        picture.ResolvedFaces.Clear();

        foreach (var root in (ReadOnlySpan<Node3D?>)[picture.PiecesRoot, picture.SurfacesRoot, picture.LightsRoot, picture.Scatter?.Node])
        {
            if (root is null || !GodotObject.IsInstanceValid(root)) continue;
            if (root.GetParent() == this) RemoveChild(root);
            else if (root.GetParent() is not null) continue;
            root.QueueFree();
        }
        if (dead.Count > 0)
            _ = ResourceDisposer.DisposeAllAsync(Godot.Engine.GetMainLoop() as SceneTree, dead);
    }
}
