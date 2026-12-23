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
        public DecorLightingPreviewConfig LightingConfig = DecorLightingPreviewConfig.Empty;
        public DecorMeshBatchResult Batches = DecorMeshBatchResult.Empty;
        public Prepared? Prepared; // only while it is being built
        public LightTrace? AirTrace;

        public Node3D? PiecesRoot, SurfacesRoot, LightsRoot;
        public MeshInstance3D? ContactShadows;
        public ImageTexture3D? ContactLight;
        public Vector3 ContactScale, ContactOffset;

        public readonly List<ShaderMaterial> ActiveMaterials = new();
        public readonly List<ShaderMaterial> SurfaceMaterials = new();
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

    private DecorSolution? _solution => _picture.Solution;
    private VmapDocument? _document => _picture.Document;
    private AssetSystem? _assets => _picture.Assets;
    private MapLighting _mapLighting => _picture.MapLighting;
    private bool Enhanced => _mapLighting.Path == LightingPath.Enhanced;
    private DecorLightingPreviewConfig _lightingConfig => _picture.LightingConfig;
    private Prepared? _prepared => _picture.Prepared;
    private DecorMeshBatchResult _batchResult { get => _picture.Batches; set => _picture.Batches = value; }
    private LightTrace? _airTrace { get => _picture.AirTrace; set => _picture.AirTrace = value; }
    private Node3D? _piecesRoot { get => _picture.PiecesRoot; set => _picture.PiecesRoot = value; }
    private Node3D? _surfacesRoot { get => _picture.SurfacesRoot; set => _picture.SurfacesRoot = value; }
    private Node3D? _lightsRoot { get => _picture.LightsRoot; set => _picture.LightsRoot = value; }
    private MeshInstance3D? _contactShadows { get => _picture.ContactShadows; set => _picture.ContactShadows = value; }
    private ImageTexture3D? _contactLight { get => _picture.ContactLight; set => _picture.ContactLight = value; }
    private Vector3 _contactScale { get => _picture.ContactScale; set => _picture.ContactScale = value; }
    private Vector3 _contactOffset { get => _picture.ContactOffset; set => _picture.ContactOffset = value; }
    private List<ShaderMaterial> _activeMaterials => _picture.ActiveMaterials;
    private List<ShaderMaterial> _surfaceMaterials => _picture.SurfaceMaterials;
    private Dictionary<int, ShaderMaterial> _resolvedSurfaceMaterials => _picture.ResolvedSurfaces;
    private Dictionary<(int BrushId, int FaceIndex), ShaderMaterial> _resolvedFaceMaterials => _picture.ResolvedFaces;
    private Dictionary<string, DecorSolvedPiece> _piecesById => _picture.PiecesById;
    private HashSet<(int BrushId, int FaceIndex)> _skinnedFaces => _picture.SkinnedFaces;

    private sealed record Build(Picture Picture, IEnumerator<bool> Steps);

    private Build? _building;
    private Build? _waiting;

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
        long start = Stopwatch.GetTimestamp();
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
            if (waits || Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs) return false;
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
        var next = _building!.Picture;
        _building = null;
        next.Prepared = null;
        if (Enhanced || next.MapLighting.Path == LightingPath.Enhanced)
            RestoreAtmosphere();
        Replace(next);
        StyleLiquids();
        // The faces behind the skins would be shaded only to be painted over.
        VmapMapBuilder.CoverFaces(_skinnedFaces, visible: ShowsMapBehindSkins);
        // Re-apply active compare mode, cutaway, and piece highlight cleanly.
        ApplyCurrentCompareVisuals();
        if (!string.IsNullOrEmpty(_highlightedPieceId))
            HighlightPiece(_highlightedPieceId);
    }

    private void Replace(Picture next)
    {
        Discard(_picture);
        _picture = next;
        EnsureContainerNodes();
        ClearChildren(_solidDiagnosticRoot!);
        ClearChildren(_highlightRoot!);
        _solidDiagnosticBuilt = false;
    }

    private void CancelBuild()
    {
        _waiting = null;
        if (_building is not { } build) return;
        _building = null;
        build.Steps.Dispose();
        Discard(build.Picture);
    }

    private void Discard(Picture picture)
    {
        picture.Shading?.Cancel();
        foreach (var root in (ReadOnlySpan<Node3D?>)[picture.PiecesRoot, picture.SurfacesRoot, picture.LightsRoot])
        {
            if (root is null || !GodotObject.IsInstanceValid(root)) continue;
            if (root.GetParent() == this) RemoveChild(root);
            root.QueueFree();
        }
    }
}
