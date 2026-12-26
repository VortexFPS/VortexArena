using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Runs <see cref="VmapMapChecker.Check(VmapDocument, EntityDefs?, int, CancellationToken)"/> on a worker
/// thread against an immutable flat snapshot of the document so brush edits on very large maps (tens of
/// thousands of brushes) never freeze the editor's main thread or allocate millions of temporary objects.
/// </summary>
public sealed class VmapMapCheckJob
{
    /// <summary>
    /// Below this brush count <see cref="VmapMapChecker.Check"/> finishes in a couple of milliseconds, so
    /// running inline avoids any delayed panel update on small maps.
    /// </summary>
    public const int LargeMapBrushThreshold = 256;

    internal readonly record struct BrushSnap(
        int Id,
        int ContentFlags,
        int SubmodelIndex,
        bool IsDetail,
        bool IsToolBrush,
        ulong PlaneHash,
        VmapBrush.WindingsCacheEntry? CachedWindings,
        int FaceStart,
        int FaceCount);

    internal readonly record struct FaceSnap(
        VmapPlane Plane,
        string Material,
        int SurfaceFlags);

    private readonly CancellationTokenSource _cts = new();
    private readonly Task<IReadOnlyList<MapCheckIssue>?> _task;
    private volatile bool _canceled;
    private bool _taken;

    /// <summary>
    /// Above this brush count, the editor captures the map-check snapshot incrementally across frames in small
    /// slices (<see cref="IncrementalCapture"/>) so launching a background check on 75,000-brush maps never
    /// creates a 65 ms main-thread snapshot hitch.
    /// </summary>
    public const int IncrementalCaptureBrushThreshold = 8192;

    /// <summary>
    /// Incremental multi-frame builder for <see cref="VmapMapCheckJob"/>'s flat snapshot arrays.
    /// Each <see cref="Step"/> copies at most <c>brushBudget</c> brushes (~1–2 ms) so huge documents stay
    /// below frame budget while preserving bit-identical validation results.
    /// </summary>
    public sealed class IncrementalCapture
    {
        private readonly VmapDocument _source;
        private readonly BrushSnap[] _brushes;
        private readonly FaceSnap[] _faces;
        private int _brushCursor;
        private int _faceCursor;
        private VmapEntity[]? _entities;
        private Dictionary<int, Vector3>? _brushEntityCenters;

        public IncrementalCapture(VmapDocument source)
        {
            ArgumentNullException.ThrowIfNull(source);
            _source = source;
            int brushCount = source.Brushes.Count;
            int totalFaces = 0;
            for (int i = 0; i < brushCount; i++)
                totalFaces += source.Brushes[i].Faces.Count;
            _brushes = new BrushSnap[brushCount];
            _faces = new FaceSnap[totalFaces];
        }

        public bool IsComplete => _entities is not null;

        /// <summary>Copy up to <paramref name="brushBudget"/> brushes; returns <c>true</c> once complete.</summary>
        public bool Step(int brushBudget = 4096)
        {
            if (_entities is not null)
                return true;

            int end = Math.Min(_brushes.Length, _brushCursor + Math.Max(1, brushBudget));
            int fi = _faceCursor;
            for (int i = _brushCursor; i < end; i++)
            {
                VmapBrush b = _source.Brushes[i];
                int fc = b.Faces.Count;
                ulong planeHash = b.ComputePlaneHash();
                VmapBrush.WindingsCacheEntry? cachedW = Volatile.Read(ref b.CachedWindings);
                if (cachedW is not null && cachedW.PlaneHash != planeHash)
                    cachedW = null;
                _brushes[i] = new BrushSnap(b.Id, b.ContentFlags, b.SubmodelIndex, b.IsDetail, b.IsToolBrush,
                    planeHash, cachedW, fi, fc);
                for (int f = 0; f < fc; f++)
                {
                    VmapFace face = b.Faces[f];
                    _faces[fi++] = new FaceSnap(face.Plane, face.Material, face.SurfaceFlags);
                }
            }
            _brushCursor = end;
            _faceCursor = fi;

            if (_brushCursor < _brushes.Length)
                return false;

            CaptureEntities(_source, out _entities, out _brushEntityCenters);
            return true;
        }

        internal void Extract(
            out BrushSnap[] brushes,
            out FaceSnap[] faces,
            out VmapEntity[] entities,
            out Dictionary<int, Vector3>? brushEntityCenters)
        {
            if (_entities is null)
                Step(_brushes.Length - _brushCursor + 1);
            brushes = _brushes;
            faces = _faces;
            entities = _entities!;
            brushEntityCenters = _brushEntityCenters;
        }
    }

    public VmapMapCheckJob(
        VmapDocument source,
        EntityDefs? defs = null,
        int maxIssuesPerCategory = VmapMapChecker.DefaultMaxIssuesPerCategory)
    {
        ArgumentNullException.ThrowIfNull(source);
        // Copy into two flat struct arrays on the calling thread while reusing plane-hash-validated brush
        // windings, then validate directly against those flat arrays on the worker (zero VmapBrush / VmapFace /
        // VmapFaceLayer hydration and zero redundant winding clipping for unchanged brushes).
        CaptureFlat(source, out BrushSnap[] brushes, out FaceSnap[] faces, out VmapEntity[] entities,
            out Dictionary<int, Vector3>? brushEntityCenters);
        _task = StartWorker(brushes, faces, entities, brushEntityCenters, defs, maxIssuesPerCategory, _cts.Token);
    }

    public VmapMapCheckJob(
        IncrementalCapture completedCapture,
        EntityDefs? defs = null,
        int maxIssuesPerCategory = VmapMapChecker.DefaultMaxIssuesPerCategory)
    {
        ArgumentNullException.ThrowIfNull(completedCapture);
        completedCapture.Extract(out BrushSnap[] brushes, out FaceSnap[] faces, out VmapEntity[] entities,
            out Dictionary<int, Vector3>? brushEntityCenters);
        _task = StartWorker(brushes, faces, entities, brushEntityCenters, defs, maxIssuesPerCategory, _cts.Token);
    }

    private static Task<IReadOnlyList<MapCheckIssue>?> StartWorker(
        BrushSnap[] brushes,
        FaceSnap[] faces,
        VmapEntity[] entities,
        Dictionary<int, Vector3>? brushEntityCenters,
        EntityDefs? defs,
        int maxIssuesPerCategory,
        CancellationToken token)
        => Task.Run<IReadOnlyList<MapCheckIssue>?>(() =>
        {
            try
            {
                return VmapMapChecker.CheckFlat(brushes, faces, entities, brushEntityCenters, defs, maxIssuesPerCategory, token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        });

    public static bool ShouldRunInBackground(VmapDocument doc)
        => doc.Brushes.Count >= LargeMapBrushThreshold;

    public bool IsCompleted => _task.IsCompleted;

    public bool IsCanceled => _canceled;

    /// <summary>Signal cancellation so an obsolete check stops early instead of burning CPU.</summary>
    public void Cancel()
    {
        _canceled = true;
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Collect the finished result once <see cref="IsCompleted"/> is true. Returns <c>false</c> when still
    /// running or cancelled.
    /// </summary>
    public bool TryTake(out IReadOnlyList<MapCheckIssue> issues)
    {
        if (_taken || !_task.IsCompleted)
        {
            issues = Array.Empty<MapCheckIssue>();
            return false;
        }

        _taken = true;
        IReadOnlyList<MapCheckIssue>? result = _task.GetAwaiter().GetResult();
        _cts.Dispose();
        if (result is null || _canceled)
        {
            issues = Array.Empty<MapCheckIssue>();
            return false;
        }

        issues = result;
        return true;
    }

    /// <summary>
    /// Copy only the fields <see cref="VmapMapChecker"/> inspects (brush classification, face planes/materials/flags,
    /// and entities), skipping texture projections, layer stacks, patches, blocks, blend maps, and decor state.
    /// </summary>
    public static VmapDocument CaptureSnapshot(VmapDocument source)
    {
        ArgumentNullException.ThrowIfNull(source);
        CaptureFlat(source, out BrushSnap[] brushes, out FaceSnap[] faces, out VmapEntity[] entities, out _);
        return Hydrate(brushes, faces, entities, CancellationToken.None);
    }

    private static void CaptureFlat(
        VmapDocument source,
        out BrushSnap[] brushes,
        out FaceSnap[] faces,
        out VmapEntity[] entities,
        out Dictionary<int, Vector3>? brushEntityCenters)
    {
        int brushCount = source.Brushes.Count;
        int totalFaces = 0;
        for (int i = 0; i < brushCount; i++)
            totalFaces += source.Brushes[i].Faces.Count;

        brushes = new BrushSnap[brushCount];
        faces = new FaceSnap[totalFaces];
        int fi = 0;
        for (int i = 0; i < brushCount; i++)
        {
            VmapBrush b = source.Brushes[i];
            int fc = b.Faces.Count;
            ulong planeHash = b.ComputePlaneHash();
            VmapBrush.WindingsCacheEntry? cachedW = Volatile.Read(ref b.CachedWindings);
            if (cachedW is not null && cachedW.PlaneHash != planeHash)
                cachedW = null;
            brushes[i] = new BrushSnap(b.Id, b.ContentFlags, b.SubmodelIndex, b.IsDetail, b.IsToolBrush,
                planeHash, cachedW, fi, fc);
            for (int f = 0; f < fc; f++)
            {
                VmapFace face = b.Faces[f];
                faces[fi++] = new FaceSnap(face.Plane, face.Material, face.SurfaceFlags);
            }
        }

        CaptureEntities(source, out entities, out brushEntityCenters);
    }

    private static void CaptureEntities(
        VmapDocument source,
        out VmapEntity[] entities,
        out Dictionary<int, Vector3>? brushEntityCenters)
    {
        int entityCount = source.Entities.Count;
        entities = new VmapEntity[entityCount];
        brushEntityCenters = null;
        for (int i = 0; i < entityCount; i++)
        {
            VmapEntity e = source.Entities[i];
            entities[i] = e.Clone();
            if (e.IsBrushEntity
                && (VmapMapChecker.IsJumpPadClass(e.ClassName)
                    || (e.Fields.TryGetValue("targetname", out string? tn) && !string.IsNullOrWhiteSpace(tn)))
                && VmapEdit.TryGetSelectionBounds(source, e.BrushIds, e.PatchIds, null, null, out Vector3 lo, out Vector3 hi))
            {
                brushEntityCenters ??= new Dictionary<int, Vector3>(8);
                brushEntityCenters[e.Id] = (lo + hi) * 0.5f;
            }
        }
    }

    private static VmapDocument Hydrate(
        BrushSnap[] brushes,
        FaceSnap[] faces,
        VmapEntity[] entities,
        CancellationToken cancellationToken)
    {
        var copy = new VmapDocument();
        copy.Brushes.Capacity = brushes.Length;
        for (int i = 0; i < brushes.Length; i++)
        {
            if ((i & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            BrushSnap b = brushes[i];
            var bc = new VmapBrush
            {
                Id = b.Id,
                IsDetail = b.IsDetail,
                ContentFlags = b.ContentFlags,
                SubmodelIndex = b.SubmodelIndex,
                IsToolBrush = b.IsToolBrush,
                CachedWindings = b.CachedWindings,
            };
            bc.Faces.Capacity = b.FaceCount;
            int end = b.FaceStart + b.FaceCount;
            for (int f = b.FaceStart; f < end; f++)
            {
                FaceSnap face = faces[f];
                bc.Faces.Add(new VmapFace
                {
                    Plane = face.Plane,
                    Material = face.Material,
                    SurfaceFlags = face.SurfaceFlags,
                });
            }
            copy.Brushes.Add(bc);
        }

        copy.Entities.Capacity = entities.Length;
        for (int i = 0; i < entities.Length; i++)
            copy.Entities.Add(entities[i]);

        return copy;
    }
}
