using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Runs <see cref="VmapMapChecker.Check(VmapDocument, EntityDefs?, int, CancellationToken)"/> on a worker
/// thread against an immutable snapshot of the document so brush edits on very large maps (tens of thousands
/// of brushes) never freeze the editor's main thread.
/// </summary>
public sealed class VmapMapCheckJob
{
    /// <summary>
    /// Below this brush count <see cref="VmapMapChecker.Check"/> finishes in a couple of milliseconds, so
    /// running inline avoids any delayed panel update on small maps.
    /// </summary>
    public const int LargeMapBrushThreshold = 256;

    private readonly record struct BrushSnap(
        int Id,
        int ContentFlags,
        int SubmodelIndex,
        bool IsDetail,
        bool IsToolBrush,
        int FaceStart,
        int FaceCount);

    private readonly record struct FaceSnap(
        VmapPlane Plane,
        string Material,
        int SurfaceFlags);

    private readonly CancellationTokenSource _cts = new();
    private readonly Task<IReadOnlyList<MapCheckIssue>?> _task;
    private volatile bool _canceled;
    private bool _taken;

    public VmapMapCheckJob(
        VmapDocument source,
        EntityDefs? defs = null,
        int maxIssuesPerCategory = VmapMapChecker.DefaultMaxIssuesPerCategory)
    {
        ArgumentNullException.ThrowIfNull(source);
        // Copy into two flat struct arrays on the calling thread (2 allocations instead of millions of
        // VmapFace + List<VmapFaceLayer> objects), then hydrate a private VmapDocument on the worker.
        CaptureFlat(source, out BrushSnap[] brushes, out FaceSnap[] faces, out VmapEntity[] entities);
        CancellationToken token = _cts.Token;
        _task = Task.Run<IReadOnlyList<MapCheckIssue>?>(() =>
        {
            try
            {
                VmapDocument snapshot = Hydrate(brushes, faces, entities, token);
                return VmapMapChecker.Check(snapshot, defs, maxIssuesPerCategory, token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        });
    }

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
        CaptureFlat(source, out BrushSnap[] brushes, out FaceSnap[] faces, out VmapEntity[] entities);
        return Hydrate(brushes, faces, entities, CancellationToken.None);
    }

    private static void CaptureFlat(
        VmapDocument source,
        out BrushSnap[] brushes,
        out FaceSnap[] faces,
        out VmapEntity[] entities)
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
            brushes[i] = new BrushSnap(b.Id, b.ContentFlags, b.SubmodelIndex, b.IsDetail, b.IsToolBrush, fi, fc);
            for (int f = 0; f < fc; f++)
            {
                VmapFace face = b.Faces[f];
                faces[fi++] = new FaceSnap(face.Plane, face.Material, face.SurfaceFlags);
            }
        }

        int entityCount = source.Entities.Count;
        entities = new VmapEntity[entityCount];
        for (int i = 0; i < entityCount; i++)
            entities[i] = source.Entities[i].Clone();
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
