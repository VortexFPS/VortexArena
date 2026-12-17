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
}

/// <summary>
/// Records a match to a <c>.xgd</c> demo file (T62, planning/specs/demo-replay-and-spectator.md §4-5): one
/// entity frame per server tick (72 Hz — a keyframe with the FULL state every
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
    private readonly object _sync = new();
    private readonly DemoFormat.Writer _writer;
    private readonly DemoHeaderInfo _header; // live: roster catch-up appends here, serialized in the Finish trailer
    private readonly float _keyframeInterval;
    private readonly float _tickRate;

    // The previous frame's entity set — the delta baseline (reused; RecordTick copies into it after encoding).
    private readonly Dictionary<int, NetEntityState> _previous = new();

    private bool _hasFrame;               // a first (key)frame was written — event packets need a time anchor
    private float _lastKeyframeTime;
    private float _lastServerTime;
    private uint _lastTick;
    private bool _stopped;

    // [T78] v3 state. Sticky blocks: the last bytes written per channel (re-emitted after each keyframe so a seek
    // rebuilds them from the keyframe forward). View angles: the last quantized pair written per player, and
    // whether the next RecordViewAngles must write the full set (true right after a keyframe).
    private readonly Dictionary<DemoStateChannel, byte[]> _states = new();
    private readonly Dictionary<int, (ushort Pitch, ushort Yaw)> _viewAngles = new();
    private readonly List<DemoViewAngle> _angleScratch = new();
    private bool _fullAnglesPending = true;
    private readonly DemoLoopIndex _loops = new();
    private readonly List<SoundWire> _soundScratch = new();
    private readonly HashSet<string> _models = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sounds = new(StringComparer.Ordinal);
    private readonly Dictionary<int, float> _lastBookmark = new();
    private uint _nextMarkerId = 1;

    /// <summary>Where this demo is being written (diagnostics/console feedback); "" for a bare stream.</summary>
    public string Path { get; }

    /// <summary>True until <see cref="Stop"/> finalizes the file.</summary>
    public bool Recording => !_stopped;

    /// <summary>Frames written so far.</summary>
    public uint FrameCount => _writer.FrameCount;

    /// <inheritdoc />
    public DemoKind Kind => _header.Kind;

    /// <summary>[T78] Markers taken so far (a copy, for the console's feedback).</summary>
    public int MarkerCount
    {
        get
        {
            lock (_sync)
                return _writer.Trailer.Markers.Count;
        }
    }

    /// <summary>Seconds of match time captured so far.</summary>
    public float DurationSeconds => _writer.DurationSeconds;

    public DemoRecorder(Stream stream, DemoHeaderInfo header,
        float keyframeIntervalSeconds = DefaultKeyframeIntervalSeconds, bool leaveOpen = false, string path = "")
    {
        if (header is null) throw new ArgumentNullException(nameof(header));
        _keyframeInterval = keyframeIntervalSeconds > 0f ? keyframeIntervalSeconds : DefaultKeyframeIntervalSeconds;
        header.KeyframeIntervalSeconds = _keyframeInterval;
        _tickRate = header.TickRate > 0f ? header.TickRate : 72f;
        _header = header;
        _writer = new DemoFormat.Writer(stream, header, leaveOpen);
        Path = path;
    }

    /// <summary>
    /// Roster catch-up (spec §5): add a client who connected AFTER recording started. The header roster was
    /// written before the first frame and cannot grow, so late entries accumulate here and are serialized as
    /// the FINAL roster in the file trailer at <see cref="Stop"/> (a crash falls back to the header roster).
    /// Deduplicated by net id — reconnects and the record-start players are ignored.
    /// </summary>
    public void AddRosterEntry(DemoRosterEntry entry)
    {
        lock (_sync)
        {
            if (_stopped)
                return;
            for (int i = 0; i < _header.Roster.Count; i++)
                if (_header.Roster[i].NetId == entry.NetId)
                    return;
            _header.Roster.Add(entry);
        }
    }

    /// <summary>Open <paramref name="path"/> for writing (creating its directory) and start a recorder on it.</summary>
    public static DemoRecorder CreateFile(string path, DemoHeaderInfo header,
        float keyframeIntervalSeconds = DefaultKeyframeIntervalSeconds)
    {
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        return new DemoRecorder(stream, header, keyframeIntervalSeconds, leaveOpen: false, path: path);
    }

    /// <inheritdoc />
    public void RecordTick(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities)
    {
        lock (_sync)
            RecordTickLocked(serverTime, entities);
    }

    private void RecordTickLocked(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities)
    {
        if (_stopped)
            return;

        // Tick number derived from the recorded server clock (BroadcastSnapshots runs once per advanced host
        // frame, which may span several 72 Hz sim ticks on a catch-up frame — the timestamp, not a frame
        // counter, is the authoritative timeline).
        uint tick = (uint)Math.Max(0, (long)MathF.Round(serverTime * _tickRate));

        bool keyframe = !_hasFrame || serverTime - _lastKeyframeTime >= _keyframeInterval;
        if (keyframe)
        {
            _writer.WriteKeyframe(tick, serverTime, entities);
            _lastKeyframeTime = serverTime;
            // [T78] Make the keyframe a complete seek anchor for the v3 state too: every sticky block right behind
            // it, and the next view-angle frame a full set. Playback then rebuilds them from the keyframe forward.
            foreach (KeyValuePair<DemoStateChannel, byte[]> kv in _states)
                _writer.WriteState(tick, serverTime, kv.Key, kv.Value);
            _fullAnglesPending = true;
        }
        else
        {
            _writer.WriteSnapshotDelta(tick, serverTime, entities, _previous);
        }

        // [T78] Asset manifest (names only): look at an entity's model only when it is new or its model string is
        // not the same instance as last tick's — an int lookup per entity instead of hashing every model string of
        // every entity at the tick rate for the whole recording. Different text is always a different reference, so
        // nothing is missed; the same text in a new instance just costs one redundant Add.
        foreach (KeyValuePair<int, NetEntityState> kv in entities)
        {
            string? model = kv.Value.Model;
            if (!string.IsNullOrEmpty(model)
                && (!_previous.TryGetValue(kv.Key, out NetEntityState before) || !ReferenceEquals(before.Model, model)))
                _models.Add(model);
        }
        _previous.Clear();
        foreach (KeyValuePair<int, NetEntityState> kv in entities)
            _previous[kv.Key] = kv.Value;
        _loops.Expire(serverTime);

        _hasFrame = true;
        _lastServerTime = serverTime;
        _lastTick = tick;
    }

    /// <inheritdoc />
    public void RecordEventPacket(ReadOnlySpan<byte> packet, bool reliable)
    {
        // Events are flushed after the snapshot each tick, so the last recorded tick is their timestamp. A
        // packet arriving before any entity frame has no time anchor on the demo timeline — drop it (only
        // possible in the sub-tick window between attaching the sink and the first broadcast).
        lock (_sync)
        {
            if (_stopped || !_hasFrame || packet.IsEmpty)
                return;
            _writer.WriteEventPacket(_lastTick, _lastServerTime, packet, reliable);

            // [T78] The loop-sound index and the sound half of the asset manifest read the typed sound records.
            _soundScratch.Clear();
            if (DemoEventIndex.ReadSounds(packet, _soundScratch))
                foreach (SoundWire s in _soundScratch)
                {
                    _loops.Observe(_lastServerTime, s);
                    if (!s.Stop && !string.IsNullOrEmpty(s.Sample))
                        _sounds.Add(s.Sample);
                }
        }
    }

    /// <inheritdoc />
    public void RecordViewAngles(IReadOnlyList<DemoViewAngle> angles)
    {
        lock (_sync)
        {
            if (_stopped || !_hasFrame)
                return;
            bool full = _fullAnglesPending;
            _angleScratch.Clear();
            for (int i = 0; i < angles.Count; i++)
            {
                DemoViewAngle a = angles[i];
                var q = (DemoFormat.QuantizeAngle(a.Angles.X), DemoFormat.QuantizeAngle(a.Angles.Y));
                if (!full && _viewAngles.TryGetValue(a.NetId, out var last) && last == q)
                    continue; // unchanged at wire precision: costs nothing
                _angleScratch.Add(a);
            }
            if (full)
                _viewAngles.Clear();
            foreach (DemoViewAngle a in _angleScratch)
                _viewAngles[a.NetId] = (DemoFormat.QuantizeAngle(a.Angles.X), DemoFormat.QuantizeAngle(a.Angles.Y));
            if (full || _angleScratch.Count > 0)
                _writer.WriteViewAngles(_lastTick, _lastServerTime, _angleScratch, full);
            _fullAnglesPending = false;
        }
    }

    /// <inheritdoc />
    public void RecordState(DemoStateChannel channel, ReadOnlySpan<byte> block)
    {
        lock (_sync)
        {
            if (_stopped || !_hasFrame)
                return;
            if (_states.TryGetValue(channel, out byte[]? last) && block.SequenceEqual(last))
                return;
            byte[] copy = block.ToArray();
            _states[channel] = copy;
            _writer.WriteState(_lastTick, _lastServerTime, channel, copy);
        }
    }

    /// <inheritdoc />
    public DemoMarker? AddMarker(DemoMarkerKind kind, string label, int authorNetId, double minIntervalSeconds = 0)
    {
        lock (_sync)
        {
            if (_stopped)
                return null;
            DemoMarkerSource source = kind == DemoMarkerKind.UserBookmark ? DemoMarkerSource.User : DemoMarkerSource.Auto;
            if (source == DemoMarkerSource.User)
            {
                // Spec §17.1: a held or mashed key is one bookmark, per author.
                if (_lastBookmark.TryGetValue(authorNetId, out float at) && minIntervalSeconds > 0
                    && _lastServerTime - at < minIntervalSeconds)
                    return null;
                _lastBookmark[authorNetId] = _lastServerTime;
            }
            var marker = new DemoMarker(_nextMarkerId++, _lastTick, source, kind, label ?? "",
                source == DemoMarkerSource.User ? authorNetId : -1);
            _writer.Trailer.Markers.Add(marker);
            return marker;
        }
    }

    /// <summary>Finalize the demo (write the keyframe index, patch duration/frame count, close the file).
    /// Idempotent; the host calls it on the <c>stop</c> command, at match boundaries, and on shutdown.</summary>
    public void Stop()
    {
        lock (_sync)
        {
            if (_stopped)
                return;
            _stopped = true;
            // [T78] Close the open loops and hand the trailer its index and manifest before Finish writes it.
            _loops.Close();
            _writer.Trailer.Loops.AddRange(_loops.Intervals);
            DemoAssetManifest assets = _writer.Trailer.Assets;
            assets.MapName = _header.MapName;
            assets.MapHash = _header.MapHash;
            assets.Models.AddRange(Sorted(_models));
            assets.Sounds.AddRange(Sorted(_sounds));
            _writer.Dispose();
        }
    }

    public void Dispose() => Stop();

    private static List<string> Sorted(HashSet<string> set)
    {
        var list = new List<string>(set);
        list.Sort(StringComparer.Ordinal);
        return list;
    }
}
