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
    {
        var snapshot = Capture(source);
        _task = Task.Run(() =>
        {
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
    {
        var copy = new VmapDocument { Blocks = source.Blocks.Clone() };
        foreach (var b in source.Brushes) copy.Brushes.Add(b.Clone());
        foreach (var p in source.Patches) copy.Patches.Add(p.Clone());
        foreach (var m in source.Meshes) copy.Meshes.Add(m.Clone());
        foreach (var e in source.Entities) copy.Entities.Add(e.Clone());
        copy.Decor.CopyFrom(source.Decor);
        return copy;
    }
}
