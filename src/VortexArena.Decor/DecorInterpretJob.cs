using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// One map interpretation on a worker thread. Reading a large map's rooms and surfaces takes seconds, which
/// on the editor's main thread is a frozen window. The job owns a private copy of the document, so the mapper
/// can keep editing; the caller compares its own version keys and drops a result the edits have outdated.
/// </summary>
public sealed class DecorInterpretJob
{
    // Below this a map is read in a few milliseconds, and an immediate answer avoids an empty panel.
    private const int LargeMap = 256;

    private readonly Task<Result> _task;

    public sealed record Result(VmapDocument Snapshot, InterpretedMap Map, string Fingerprint, Exception? Error);

    public DecorInterpretJob(VmapDocument source)
        : this(VmapDocumentSnapshot.Capture(source))
    {
    }

    public DecorInterpretJob(VmapDocumentSnapshot flat)
    {
        ArgumentNullException.ThrowIfNull(flat);
        _task = Task.Run(() =>
        {
            VmapDocument snapshot = flat.Hydrate();
            try
            {
                var map = MapInterpreter.Interpret(snapshot);
                return new Result(snapshot, map, map.ComputeFingerprint(), null);
            }
            catch (Exception error)
            {
                var empty = new InterpretedMap();
                return new Result(snapshot, empty, empty.ComputeFingerprint(), error);
            }
        });
    }

    public static bool Worthwhile(VmapDocument doc) =>
        doc.Brushes.Count + doc.Patches.Count + doc.Blocks.TotalBlockCount >= LargeMap;

    public bool IsCompleted => _task.IsCompleted;

    public Result Take() => _task.GetAwaiter().GetResult();

    /// <summary>Copy the parts of a document that decoration reads. No live brush reaches a worker.</summary>
    internal static VmapDocument Capture(VmapDocument source)
        => VmapDocumentSnapshot.Capture(source).Hydrate();

    /// <summary>
    /// A new copy after nothing but brushes and lights made from decorations changed. It shares the building with
    /// <paramref name="earlier"/>, because copying a large map stops the editor for seconds.
    /// </summary>
    public static VmapDocument Recapture(VmapDocument earlier, VmapDocument source)
    {
        var known = new Dictionary<int, VmapBrush>(earlier.Brushes.Count);
        foreach (var b in earlier.Brushes)
            if (!b.IsFromDecoration) known[b.Id] = b;
        var copy = new VmapDocument
        {
            FormatVersion = source.FormatVersion,
            Manifest = source.Manifest.Clone(),
            Blocks = earlier.Blocks,
        };
        foreach (var b in source.Brushes)
            copy.Brushes.Add(!b.IsFromDecoration && known.TryGetValue(b.Id, out var same) ? same : b.Clone());
        copy.Patches.AddRange(earlier.Patches);
        copy.Meshes.AddRange(earlier.Meshes);
        foreach (var e in source.Entities) copy.Entities.Add(e.Clone());
        foreach (var m in source.BlendMaps) copy.BlendMaps.Add(m.Clone());
        foreach (var g in source.Groups) copy.Groups.Add(g.Clone());
        copy.Decor.CopyFrom(source.Decor);
        return copy;
    }
}
