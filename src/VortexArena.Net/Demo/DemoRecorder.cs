using System;
using System.Collections.Generic;
using System.IO;

namespace VortexArena.Net.Demo;

/// <summary>
/// The server's per-tick demo tap (planning/specs/demo-replay-and-spectator.md §4): <c>ServerNet</c> exposes a
/// single optional <c>DemoSink</c> and, when one is installed, hands it the data it already assembled each
/// tick — the omniscient entity set right after <c>BuildEntitySet</c>, and each broadcast event bundle in its
/// exact wire framing. Null sink = not recording; the live path pays one null check.
/// </summary>
public interface IDemoSink
{
    /// <summary>Record this tick's full networked entity set (called once per advanced server frame, right
    /// after the set is built and before the per-client encode). The dictionary is the server's reused
    /// scratch — copy what you keep.</summary>
    void RecordTick(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities);

    /// <summary>Record a broadcast server→client event packet (effect/sound/notification bundle) verbatim,
    /// including its leading NetControl byte. <paramref name="reliable"/> mirrors the channel it went out on
    /// so playback re-broadcasts it identically.</summary>
    void RecordEventPacket(ReadOnlySpan<byte> packet, bool reliable);

    // [T78] Format v3 taps. Default no-ops so a sink that only forwards entities and events (a relay fan-out, a test
    // double) keeps compiling; DemoRecorder implements all of them.

    /// <summary>[T78] What this sink records: an omniscient server demo, or one viewer's stream. The chat privacy
    /// rule (<see cref="DemoChatPolicy"/>) keys on it.</summary>
    DemoKind Kind => DemoKind.Server;

    /// <summary>[T78] Every player's true view angles this tick (call right after <see cref="RecordTick"/>).</summary>
    void RecordViewAngles(IReadOnlyList<DemoViewAngle> angles) { }

    /// <summary>[T78] The current value of one sticky state block. Cheap to call every tick: the recorder writes it
    /// only when it differs from the last one it wrote (and re-emits it after every keyframe on its own).</summary>
    void RecordState(DemoStateChannel channel, ReadOnlySpan<byte> block) { }

    /// <summary>[T78] Drop a timeline marker at the last recorded tick (spec §15 marker sidecar, §17 bookmarks).
    /// Returns the marker, or null when it was refused (not recording, or a user bookmark inside
    /// <paramref name="minIntervalSeconds"/> of the same author's previous one — spec §17.1 debounce).</summary>
    DemoMarker? AddMarker(DemoMarkerKind kind, string label, int authorNetId, double minIntervalSeconds = 0) => null;

    /// <summary>[T80] Record one chat line (the ServerPrint packet a client received) if this sink's
    /// <see cref="Kind"/> may keep its <paramref name="scope"/> (<see cref="DemoChatPolicy"/>). The default applies the
    /// rule and records the packet; <see cref="DemoSinkFanOut"/> forwards to each child so a server recording keeps team
    /// chat while the relay uplink beside it does not.</summary>
    void RecordChat(DemoChatScope scope, ReadOnlySpan<byte> packet)
    {
        if (DemoChatPolicy.ShouldRecord(scope, Kind))
            RecordEventPacket(packet, reliable: true);
    }

    /// <summary>[match events] Record one match moment at the last recorded tick (the tick in <paramref name="e"/> is
    /// ignored: the sink stamps its own). Default: nothing.</summary>
    void RecordMatchEvent(in DemoMatchEvent e) { }

    /// <summary>[T80] A client joined after the recording started (roster catch-up). Default: nothing.</summary>
    void AddRosterEntry(DemoRosterEntry entry) { }
}

/// <summary>The fixed timebase shared by a recording's header and frame encoder, including relay streams.</summary>
public readonly record struct DemoRecordingTiming(float TickRate, float KeyframeIntervalSeconds)
{
    public static DemoRecordingTiming FromTicks(float tickSeconds, float intervalTicks)
        => new(1f / tickSeconds, intervalTicks > 0f
            ? intervalTicks * tickSeconds
            : DemoRecorder.DefaultKeyframeIntervalSeconds);
}

/// <summary>
/// Shared file sink for the server encoder and already-encoded relay frames. The owner locks this object
/// across each tap. Keep storage failures here: a bad disk must not take down the network or the other
/// children of a fan-out. Opening the file still throws to the host before a sink is installed.
/// </summary>
internal sealed class DemoRecordingFile : IDemoFrameOutput
{
    private readonly DemoFormat.Writer _writer;
    private readonly DemoHeaderInfo _header;
    private readonly DemoLoopIndex _loops = new();
    private readonly List<SoundWire> _soundScratch = new();
    private readonly HashSet<string> _sounds = new(StringComparer.Ordinal);
    private volatile bool _stopped;
    private volatile Exception? _fault;

    public DemoRecordingFile(Stream stream, DemoHeaderInfo header, bool leaveOpen = false)
    {
        _header = header;
        _writer = new DemoFormat.Writer(stream, header, leaveOpen);
    }

    public bool Recording => !_stopped;
    public Exception? Fault => _fault;
    public event Action<Exception>? Faulted;
    public uint FrameCount => _writer.FrameCount;
    public float DurationSeconds => _writer.DurationSeconds;
    public DemoFormat.TrailerData Trailer => _writer.Trailer;
    public HashSet<string> Models { get; } = new(StringComparer.Ordinal);

    public void WriteFrame(DemoFrameType type, uint tick, float serverTime, ReadOnlySpan<byte> payload)
    {
        if (_stopped)
            return; // an encoder can still be emitting sticky state after a failed keyframe
        try
        {
            _writer.WriteRawFrame(type, tick, serverTime, payload);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            Close(ex);
            return;
        }

        if (type is DemoFrameType.Keyframe or DemoFrameType.Snapshot)
            _loops.Expire(serverTime);
        else if (type == DemoFrameType.Event && payload.Length > 1)
            IndexSounds(serverTime, payload[1..]); // skip the event's reliability flag
    }

    private void IndexSounds(float serverTime, ReadOnlySpan<byte> packet)
    {
        _soundScratch.Clear();
        if (DemoEventIndex.ReadSounds(packet, _soundScratch))
            foreach (SoundWire s in _soundScratch)
            {
                _loops.Observe(serverTime, s);
                if (!s.Stop && !string.IsNullOrEmpty(s.Sample))
                    _sounds.Add(s.Sample);
            }
    }

    public void AddRosterEntry(in DemoRosterEntry entry)
    {
        lock (this)
        {
            if (_stopped)
                return;
            foreach (DemoRosterEntry e in _header.Roster)
                if (e.NetId == entry.NetId)
                    return;
            _header.Roster.Add(entry);
        }
    }

    public void Stop()
    {
        lock (this)
        {
            if (_stopped)
                return;
            _loops.Close();
            Trailer.Loops.AddRange(_loops.Intervals);
            DemoAssetManifest assets = Trailer.Assets;
            assets.MapName = _header.MapName;
            assets.MapHash = _header.MapHash;
            assets.Models.AddRange(Models);
            assets.Models.Sort(StringComparer.Ordinal);
            assets.Sounds.AddRange(_sounds);
            assets.Sounds.Sort(StringComparer.Ordinal);
            try
            {
                _writer.Finish();
            }
            catch (Exception ex) when (IsStorageError(ex))
            {
                Close(ex);
                return;
            }
            Close(null);
        }
    }

    private static bool IsStorageError(Exception ex)
        => ex is IOException or UnauthorizedAccessException or ObjectDisposedException or NotSupportedException;

    private void Close(Exception? fault)
    {
        try
        {
            _writer.Close();
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            fault ??= ex; // a second failure flushing buffered bytes must not hide the first error
        }
        _fault = fault;
        _stopped = true;
        if (fault is not null)
            Faulted?.Invoke(fault);
    }
}

/// <summary>
/// Records a match to a <c>.xgd</c> demo file (T62, planning/specs/demo-replay-and-spectator.md §4-5): one
/// entity frame per server tick (a keyframe with the FULL state every
/// <see cref="DefaultKeyframeIntervalSeconds"/> so playback can seek, a delta against the previous frame
/// otherwise), plus every broadcast event bundle verbatim. The file is self-contained (map/gametype/roster in
/// the header) and playable without a live server. Pure C# — no Godot types; the Godot host only opens the
/// stream and wires the sink.
/// </summary>
public sealed class DemoRecorder : IDemoSink, IDisposable
{
    /// <summary>Keyframe cadence in seconds (T62 acceptance: a full-state keyframe every 5 s = every 360
    /// ticks at 72 Hz). Denser keyframes = faster seeks but a larger file.</summary>
    public const float DefaultKeyframeIntervalSeconds = 5f;

    // [T76] Serializes the sim-thread taps (RecordTick/RecordEventPacket/AddRosterEntry, on the worker when
    // sv_threaded) against Stop, which the console `stop` command and shutdown call from the MAIN thread. Without
    // it a stop landing mid-RecordTick disposed the writer under the encoder (a torn final frame, or an
    // ObjectDisposedException on the worker). Uncontended in the common case: one Monitor enter per tick.
    private readonly DemoRecordingFile _file;
    private readonly DemoFrameEncoder _encoder; // [T80] the frame codec shared with the relay uplink
    private readonly DemoHeaderInfo _header;
    private readonly Dictionary<int, float> _lastBookmark = new();
    private uint _nextMarkerId = 1;

    /// <summary>Where this demo is being written (diagnostics/console feedback); "" for a bare stream.</summary>
    public string Path { get; }

    /// <summary>True until stopped or a storage failure closes the file.</summary>
    public bool Recording => _file.Recording;

    /// <summary>The first storage error, including a failure at Stop.</summary>
    public Exception? Fault => _file.Fault;

    /// <summary>Reported once after cleanup, on the writing thread (possibly the sim worker).</summary>
    public event Action<Exception>? Faulted
    {
        add => _file.Faulted += value;
        remove => _file.Faulted -= value;
    }

    /// <summary>Frames written so far.</summary>
    public uint FrameCount => _file.FrameCount;

    /// <inheritdoc />
    public DemoKind Kind => _header.Kind;

    /// <summary>[T78] Markers taken so far (a copy, for the console's feedback).</summary>
    public int MarkerCount
    {
        get
        {
            lock (_file)
                return _file.Trailer.Markers.Count;
        }
    }

    /// <summary>Seconds of match time captured so far.</summary>
    public float DurationSeconds => _file.DurationSeconds;

    public DemoRecorder(Stream stream, DemoHeaderInfo header,
        float keyframeIntervalSeconds = DefaultKeyframeIntervalSeconds, bool leaveOpen = false, string path = "")
    {
        if (header is null) throw new ArgumentNullException(nameof(header));
        float keyframeInterval = keyframeIntervalSeconds > 0f ? keyframeIntervalSeconds : DefaultKeyframeIntervalSeconds;
        header.KeyframeIntervalSeconds = keyframeInterval;
        _header = header;
        _file = new DemoRecordingFile(stream, header, leaveOpen);
        _encoder = new DemoFrameEncoder(_file, header.TickRate, keyframeInterval);
        Path = path;
    }

    /// <summary>
    /// Roster catch-up (spec §5): add a client who connected AFTER recording started. The header roster was
    /// written before the first frame and cannot grow, so late entries accumulate here and are serialized as
    /// the FINAL roster in the file trailer at <see cref="Stop"/> (a crash falls back to the header roster).
    /// Deduplicated by net id — reconnects and the record-start players are ignored.
    /// </summary>
    public void AddRosterEntry(DemoRosterEntry entry) => _file.AddRosterEntry(entry);

    /// <summary>Create a new recording, suffixing an occupied name. <see cref="Path"/> is the actual file.</summary>
    public static DemoRecorder CreateFile(string path, DemoHeaderInfo header,
        float keyframeIntervalSeconds = DefaultKeyframeIntervalSeconds)
    {
        FileStream stream = CreateRecordingFile(path, out string actualPath);
        try
        {
            return new DemoRecorder(stream, header, keyframeIntervalSeconds, leaveOpen: false, path: actualPath);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // Both the match server and the relay can start the same map twice in one timestamp, or share a
    // directory with another host. Claim each candidate atomically; only retry actual name collisions.
    internal static FileStream CreateRecordingFile(string path, out string actualPath)
    {
        const int maxNameAttempts = 1000;
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        actualPath = path;
        for (int i = 1; ; i++)
        {
            try
            {
                return new FileStream(actualPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            }
            catch (IOException) when (i < maxNameAttempts && File.Exists(actualPath))
            {
                ReadOnlySpan<char> extension = System.IO.Path.GetExtension(path.AsSpan());
                actualPath = $"{path.AsSpan(0, path.Length - extension.Length)}_{i + 1}{extension}";
            }
        }
    }

    /// <inheritdoc />
    public void RecordTick(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities)
    {
        lock (_file)
            RecordTickLocked(serverTime, entities);
    }

    private void RecordTickLocked(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities)
    {
        if (!Recording)
            return;

        // [T78] Asset manifest (names only): look at an entity's model only when it is new or its model string is
        // not the same instance as last tick's — an int lookup per entity instead of hashing every model string of
        // every entity at the tick rate for the whole recording. Different text is always a different reference, so
        // nothing is missed; the same text in a new instance just costs one redundant Add. Read before the encoder
        // moves its baseline on to this tick.
        IReadOnlyDictionary<int, NetEntityState> previous = _encoder.Previous;
        foreach (KeyValuePair<int, NetEntityState> kv in entities)
        {
            string? model = kv.Value.Model;
            if (!string.IsNullOrEmpty(model)
                && (!previous.TryGetValue(kv.Key, out NetEntityState before) || !ReferenceEquals(before.Model, model)))
                _file.Models.Add(model);
        }

        _encoder.RecordTick(serverTime, entities);
    }

    /// <inheritdoc />
    public void RecordEventPacket(ReadOnlySpan<byte> packet, bool reliable)
    {
        // Events are flushed after the snapshot each tick, so the last recorded tick is their timestamp. A
        // packet arriving before any entity frame has no time anchor on the demo timeline — drop it (only
        // possible in the sub-tick window between attaching the sink and the first broadcast).
        lock (_file)
        {
            if (Recording)
                _encoder.RecordEventPacket(packet, reliable);
        }
    }

    /// <inheritdoc />
    public void RecordViewAngles(IReadOnlyList<DemoViewAngle> angles)
    {
        lock (_file)
        {
            if (Recording)
                _encoder.RecordViewAngles(angles);
        }
    }

    /// <inheritdoc />
    public void RecordState(DemoStateChannel channel, ReadOnlySpan<byte> block)
    {
        lock (_file)
        {
            if (Recording)
                _encoder.RecordState(channel, block);
        }
    }

    /// <inheritdoc />
    public void RecordMatchEvent(in DemoMatchEvent e)
    {
        lock (_file)
        {
            if (!Recording || !_encoder.RecordMatchEvent(e))
                return;
            if (Recording && _file.Trailer.MatchEvents.Count < DemoFormat.MaxMatchEvents)
                _file.Trailer.MatchEvents.Add(e with { Tick = _encoder.LastTick });
        }
    }

    /// <inheritdoc />
    public DemoMarker? AddMarker(DemoMarkerKind kind, string label, int authorNetId, double minIntervalSeconds = 0)
    {
        lock (_file)
        {
            if (!Recording)
                return null;
            DemoMarkerSource source = kind == DemoMarkerKind.UserBookmark ? DemoMarkerSource.User : DemoMarkerSource.Auto;
            if (source == DemoMarkerSource.User)
            {
                // Spec §17.1: a held or mashed key is one bookmark, per author.
                if (_lastBookmark.TryGetValue(authorNetId, out float at) && minIntervalSeconds > 0
                    && _encoder.LastServerTime - at < minIntervalSeconds)
                    return null;
                _lastBookmark[authorNetId] = _encoder.LastServerTime;
            }
            var marker = new DemoMarker(_nextMarkerId++, _encoder.LastTick, source, kind, label ?? "",
                source == DemoMarkerSource.User ? authorNetId : -1);
            _file.Trailer.Markers.Add(marker);
            return marker;
        }
    }

    /// <summary>Finalize the demo (write the keyframe index, patch duration/frame count, close the file).
    /// Idempotent; the host calls it on the <c>stop</c> command, at match boundaries, and on shutdown.</summary>
    public void Stop() => _file.Stop();

    public void Dispose() => Stop();
}
