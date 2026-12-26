using System;
using System.Threading.Tasks;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Serializes and writes editor autosave snapshots on a background worker thread so large maps (thousands of
/// brushes) never stall the editor's main thread during periodic autosave.
///
/// The caller snapshots the live <see cref="VmapDocument"/> via <see cref="VmapDocument.Clone"/> on the main
/// thread (in-memory copy, no float-to-text formatting or disk I/O), then hands the private snapshot to a single
/// serialized worker task that calls <see cref="VmapPackage.Write"/> (atomic <c>.tmp</c> rename). At most one
/// write runs at a time, so two autosaves can never race on the same temporary file.
/// </summary>
public sealed class VmapAutosaveWorker
{
    public readonly record struct Completion(string Path, Exception? Error);

    private Task<Completion>? _inFlight;

    /// <summary>True while a background write is still running.</summary>
    public bool IsRunning => _inFlight is { IsCompleted: false };

    /// <summary>
    /// Snapshot <paramref name="doc"/> on the calling thread and start writing it to <paramref name="path"/> on
    /// a background thread. Returns <c>false</c> if a write is already in flight (or an uncollected completion is
    /// waiting — call <see cref="TryTakeCompleted"/> first).
    /// </summary>
    public bool TryStart(VmapDocument doc, string path)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentException.ThrowIfNullOrEmpty(path);

        if (_inFlight is not null)
            return false;

        VmapDocument snapshot = doc.Clone();
        _inFlight = Task.Run(() => WriteSnapshot(snapshot, path));
        return true;
    }

    /// <summary>Collect a finished background write without blocking. Returns <c>false</c> if none is ready.</summary>
    public bool TryTakeCompleted(out Completion result)
    {
        if (_inFlight is not { IsCompleted: true } task)
        {
            result = default;
            return false;
        }

        _inFlight = null;
        result = task.GetAwaiter().GetResult();
        return true;
    }

    /// <summary>Wait briefly on shutdown so an in-flight autosave completes its atomic rename cleanly.</summary>
    public bool WaitPending(int timeoutMs = 2000)
    {
        Task<Completion>? task = _inFlight;
        if (task is null)
            return true;
        return task.Wait(timeoutMs);
    }

    private static Completion WriteSnapshot(VmapDocument snapshot, string path)
    {
        try
        {
            VmapPackage.Write(snapshot, path);
            return new Completion(path, null);
        }
        catch (Exception ex)
        {
            return new Completion(path, ex);
        }
    }
}
