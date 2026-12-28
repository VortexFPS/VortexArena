using System;
using System.Collections.Generic;
using VortexArena.Net.Demo;

namespace VortexArena.Net.Relay;

/// <summary>
/// [T80 F2] The relay's ring buffer (spec §18.4): the match's ENCODED frames exactly as they arrived (keyframes,
/// deltas, events, state blocks, view angles; never decoded sets, the §15 rule), with a keyframe index, evicting the
/// oldest whole keyframe group first so whatever remains always starts on a keyframe.
///
/// <para>Viewers read it through <see cref="View"/>, an <see cref="IDemoFrameSource"/> that hides every frame and
/// marker newer than <see cref="Horizon"/>: the shared live playhead, i.e. upstream time minus the delay. That one
/// gate is what stops a relay viewer from seeing past the delay: their <see cref="DemoPlayback"/> cannot read,
/// interpolate towards, rebuild from or be told about (markers) anything beyond it. Every playback on the buffer
/// (the shared live one and each viewer's DVR one) shares the view, so one decode path serves all of them.</para>
///
/// <para>Offsets handed to readers are frame sequence numbers (monotonic, never reused), so a playback whose
/// cursor points at an evicted frame simply finds nothing there instead of reading a different frame.</para>
///
/// <para>Thread-safety: one lock around everything. The relay feeds it and drains it on its main thread today; the
/// lock keeps a future threaded relay from tearing a frame list mid-read.</para>
/// </summary>
public sealed class RelayFrameBuffer
{
    private readonly object _sync = new();
    private readonly DemoHeaderInfo _header;
    private readonly List<Entry> _frames = new();
    private int _head;                    // index of the oldest retained entry in _frames
    private long _baseSeq;                // sequence number of _frames[_head]
    private readonly List<(float Time, long Seq)> _keyframes = new();
    private int _keyHead;
    private readonly List<DemoMarker> _markers = new();
    private readonly List<(float Time, DemoRosterEntry Entry)> _pendingRoster = new(); // joined after the horizon
    private long _bytes;
    private float _origin = float.NaN;
    private float _newest;
    private double _horizon = double.NegativeInfinity;
    // [match events] The MatchEvent frames, decoded once as they arrive, in feed order. _eventBaseSeq numbers
    // _events[_eventHead]; numbers never repeat within a buffer, so a viewer's "next to send" survives trims.
    private readonly List<(float Time, DemoMatchEvent Event)> _events = new();
    private int _eventHead;
    private long _eventBaseSeq;
    private static int s_nextEpoch;

    private readonly struct Entry
    {
        public readonly DemoFrameType Type;
        public readonly uint Tick;
        public readonly float Time;
        public readonly byte[] Payload;

        public Entry(DemoFrameType type, uint tick, float time, byte[] payload)
        {
            Type = type;
            Tick = tick;
            Time = time;
            Payload = payload;
        }
    }

    /// <summary>[match events] Names this buffer (one per stream) to a viewer's event list, so a client that sees
    /// another epoch knows the old list belongs to a stream that is gone. Unique within the process.</summary>
    public uint EventEpoch { get; } = (uint)System.Threading.Interlocked.Increment(ref s_nextEpoch);

    public RelayFrameBuffer(DemoHeaderInfo header)
    {
        _header = header ?? throw new ArgumentNullException(nameof(header));
        View = new DelayedView(this);
    }

    /// <summary>The stream's header (map, gametype, tick rate, roster). The roster grows with roster catch-up.</summary>
    public DemoHeaderInfo Header => _header;

    /// <summary>The delay-gated reader every playback uses.</summary>
    public IDemoFrameSource View { get; }

    /// <summary>A first keyframe arrived: the buffer can be played.</summary>
    public bool HasKeyframe
    {
        get
        {
            lock (_sync)
                return _keyframes.Count > _keyHead;
        }
    }

    /// <summary>Server time of the stream's first frame ever (the timeline origin; NaN before any frame).</summary>
    public float OriginServerTime
    {
        get
        {
            lock (_sync)
                return _origin;
        }
    }

    /// <summary>Server time of the newest frame received (the undelayed live edge).</summary>
    public float NewestServerTime
    {
        get
        {
            lock (_sync)
                return _newest;
        }
    }

    /// <summary>Server time of the oldest retained keyframe (the furthest back a DVR seek can land).</summary>
    public float EarliestServerTime
    {
        get
        {
            lock (_sync)
                return _keyframes.Count > _keyHead ? _keyframes[_keyHead].Time : _origin;
        }
    }

    /// <summary>The shared live playhead in upstream server time: frames and markers after it are invisible to every
    /// viewer. Never moves backwards (a shorter delay drains, a longer one holds; see <see cref="RelayLiveClock"/>).</summary>
    public double Horizon
    {
        get
        {
            lock (_sync)
                return _horizon;
        }
        set
        {
            lock (_sync)
            {
                if (value > _horizon)
                    _horizon = value;
                PromoteRoster();
            }
        }
    }

    /// <summary>Encoded bytes retained (payloads plus a fixed per-frame cost).</summary>
    public long RetainedBytes
    {
        get
        {
            lock (_sync)
                return _bytes;
        }
    }

    /// <summary>Frames retained.</summary>
    public int Count
    {
        get
        {
            lock (_sync)
                return _frames.Count - _head;
        }
    }

    /// <summary>The horizon's slack, in seconds: frames are stamped with float32 server times and the live clock runs in
    /// double, so a frame recorded exactly at the horizon can sit an ulp past it. A tenth of a millisecond (the same
    /// slack <see cref="DemoPlayback"/> selects frames with) is far below a tick and shows nothing early.</summary>
    public const double GateSlack = 1e-4;

    /// <summary>Frames refused because they arrived out of order or before any keyframe (diagnostics).</summary>
    public int Refused { get; private set; }

    /// <summary>
    /// Append one frame. Refused (false): anything before the first keyframe (a delta with no baseline), a frame older
    /// than the newest one (the uplink is ordered, so this is a broken or hostile sender), or a non-finite time.
    /// </summary>
    public bool Append(DemoFrameType type, uint tick, float serverTime, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        lock (_sync)
        {
            bool first = float.IsNaN(_origin);
            if (!float.IsFinite(serverTime) || (first && type != DemoFrameType.Keyframe) || (!first && serverTime < _newest))
            {
                Refused++;
                return false;
            }
            long seq = _baseSeq + (_frames.Count - _head);
            _frames.Add(new Entry(type, tick, serverTime, payload));
            if (type == DemoFrameType.Keyframe)
                _keyframes.Add((serverTime, seq));
            else if (type == DemoFrameType.MatchEvent && DemoMatchEvent.TryDecode(payload, tick, out DemoMatchEvent ev))
                _events.Add((serverTime, ev));
            if (first)
                _origin = serverTime;
            _newest = serverTime;
            _bytes += payload.Length + DemoFormat.FrameHeadBytes;
            return true;
        }
    }

    /// <summary>A marker from the match server. Kept even past the horizon; the view hides it until the playhead
    /// passes its tick (a marker announces a frag: shown early it spoils, and leaks, what the delay is hiding).</summary>
    public void AddMarker(in DemoMarker marker)
    {
        lock (_sync)
            _markers.Add(marker);
    }

    /// <summary>
    /// Roster catch-up (deduplicated by net id). Gated at the horizon like frames and markers: the entry is stamped with
    /// the newest frame's time when it arrives and joins the header roster (which playback name lookups, the marker
    /// list and the viewer host read) only once the live playhead reaches that time, so a relay viewer does not learn
    /// of a join <c>delay</c> seconds before the picture shows it.
    /// </summary>
    public void AddRosterEntry(in DemoRosterEntry entry) => AddRosterEntry(entry, null);

    internal void AddRosterEntry(in DemoRosterEntry entry, float? pendingKeyframeTime)
    {
        lock (_sync)
        {
            foreach (DemoRosterEntry e in _header.Roster)
                if (e.NetId == entry.NetId)
                    return;
            foreach ((float _, DemoRosterEntry e) in _pendingRoster)
                if (e.NetId == entry.NetId)
                    return;
            _pendingRoster.Add((pendingKeyframeTime ?? _newest, entry));
            PromoteRoster();
        }
    }

    /// <summary>Roster entries waiting for the horizon (diagnostics and tests).</summary>
    public int PendingRosterCount
    {
        get
        {
            lock (_sync)
                return _pendingRoster.Count;
        }
    }

    private void PromoteRoster()
    {
        // Entries arrive in feed order, so their stamps never decrease: promote from the front.
        int n = 0;
        while (n < _pendingRoster.Count && _pendingRoster[n].Time <= _horizon + GateSlack)
            _header.Roster.Add(_pendingRoster[n++].Entry);
        if (n > 0)
            _pendingRoster.RemoveRange(0, n);
    }

    /// <summary>
    /// Evict the oldest keyframe groups while the buffer holds more than <paramref name="maxSeconds"/> before the
    /// horizon or more than <paramref name="maxBytes"/> in total. Never evicts the group the horizon is in (the live
    /// playhead must stay readable) nor anything after it (frames the delay still hides): when the delay alone needs
    /// more than <paramref name="maxBytes"/>, the cap is exceeded rather than the delay broken, and
    /// <see cref="OverBudget"/> says so. Returns the frames evicted.
    /// </summary>
    public int Trim(double maxSeconds, long maxBytes)
    {
        lock (_sync)
        {
            int evicted = 0;
            OverBudget = false;
            // Group g spans [_keyframes[g], _keyframes[g+1]); a group may go only when the NEXT keyframe is at or
            // before the horizon, so a keyframe at or before the live playhead always survives.
            while (_keyframes.Count - _keyHead >= 2)
            {
                (float nextTime, long nextSeq) = _keyframes[_keyHead + 1];
                if (nextTime > _horizon)
                {
                    OverBudget = _bytes > maxBytes;
                    break;
                }
                bool tooOld = double.IsFinite(_horizon) && _horizon - nextTime >= maxSeconds;
                bool tooBig = _bytes > maxBytes;
                if (!tooOld && !tooBig)
                    break;
                int drop = (int)(nextSeq - _baseSeq);
                for (int i = 0; i < drop; i++)
                {
                    _bytes -= _frames[_head + i].Payload.Length + DemoFormat.FrameHeadBytes;
                    _frames[_head + i] = default;
                }
                _head += drop;
                _baseSeq = nextSeq;
                _keyHead++;
                evicted += drop;
            }
            // [match events] An event before the oldest keyframe kept is out of every viewer's reach.
            float earliest = _keyframes.Count > _keyHead ? _keyframes[_keyHead].Time : _origin;
            while (_eventHead < _events.Count && _events[_eventHead].Time < earliest)
            {
                _events[_eventHead++] = default;
                _eventBaseSeq++;
            }
            Compact();
            return evicted;
        }
    }

    /// <summary>The last <see cref="Trim"/> had to keep more than its byte cap because the delay needs it.</summary>
    public bool OverBudget { get; private set; }

    private void Compact()
    {
        // Amortized: shift the lists down once the dead prefix is at least half of them.
        if (_head > 1024 && _head * 2 >= _frames.Count)
        {
            _frames.RemoveRange(0, _head);
            _head = 0;
        }
        if (_keyHead > 64 && _keyHead * 2 >= _keyframes.Count)
        {
            _keyframes.RemoveRange(0, _keyHead);
            _keyHead = 0;
        }
        if (_eventHead > 256 && _eventHead * 2 >= _events.Count)
        {
            _events.RemoveRange(0, _eventHead);
            _eventHead = 0;
        }
    }

    /// <summary>Server time of the first retained frame strictly after <paramref name="serverTime"/>, ungated (the live
    /// clock asks it to step over a gap in the feed), or NaN when there is none.</summary>
    public double NextFrameTimeAfter(double serverTime)
    {
        lock (_sync)
        {
            int lo = _head, hi = _frames.Count - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                if (_frames[mid].Time > serverTime + GateSlack)
                {
                    found = mid;
                    hi = mid - 1;
                }
                else
                    lo = mid + 1;
            }
            return found < 0 ? double.NaN : _frames[found].Time;
        }
    }

    /// <summary>[match events] Number of the oldest match event still held (events before it were trimmed).</summary>
    public long MatchEventsStart
    {
        get
        {
            lock (_sync)
                return _eventBaseSeq;
        }
    }

    /// <summary>[match events] Number one past the newest match event the horizon has reached: what a viewer may know
    /// of. Events past the horizon stay hidden like frames and markers (a frag shown early spoils what the delay hides).</summary>
    public long MatchEventsVisibleEnd
    {
        get
        {
            lock (_sync)
                return VisibleEventEndLocked();
        }
    }

    private long VisibleEventEndLocked()
    {
        // Feed order is time order, so the visible ones are a prefix: binary search the first one past the horizon.
        int lo = _eventHead, hi = _events.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_events[mid].Time <= _horizon + GateSlack)
                lo = mid + 1;
            else
                hi = mid;
        }
        return _eventBaseSeq + (lo - _eventHead);
    }

    /// <summary>[match events] Append up to <paramref name="max"/> visible match events numbered from
    /// <paramref name="fromSeq"/> (or from the oldest held, if that is later) to <paramref name="into"/>. Returns the
    /// number of the first one appended (where the copy started), whether or not anything was appended.</summary>
    public long CopyVisibleMatchEvents(long fromSeq, int max, List<(float Time, DemoMatchEvent Event)> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        lock (_sync)
        {
            long start = Math.Max(fromSeq, _eventBaseSeq);
            long end = Math.Min(VisibleEventEndLocked(), start + Math.Max(0, max));
            for (long seq = start; seq < end; seq++)
                into.Add(_events[_eventHead + (int)(seq - _eventBaseSeq)]);
            return start;
        }
    }

    /// <summary>The markers at or before the horizon, oldest first (a copy).</summary>
    public List<DemoMarker> VisibleMarkers()
    {
        lock (_sync)
        {
            var list = new List<DemoMarker>();
            float rate = _header.TickRate > 0f ? _header.TickRate : 72f;
            foreach (DemoMarker m in _markers)
                if (m.ServerTime(rate) <= _horizon + 0.5 / rate) // a marker's tick is rounded to the nearest tick
                    list.Add(m);
            return list;
        }
    }

    /// <summary>Every marker received, past the horizon included (the relay's recording wants all of them).</summary>
    public List<DemoMarker> AllMarkers()
    {
        lock (_sync)
            return new List<DemoMarker>(_markers);
    }

    // ---- the view ------------------------------------------------------------------------------------------------

    private bool TryPeek(long offset, bool gate, out Entry entry, out long next)
    {
        entry = default;
        next = offset;
        long idx = offset - _baseSeq;
        if (idx < 0 || idx >= _frames.Count - _head)
            return false;
        entry = _frames[_head + (int)idx];
        if (gate && entry.Time > _horizon + GateSlack)
            return false;
        next = offset + 1;
        return true;
    }

    /// <summary>The <see cref="IDemoFrameSource"/> over the buffer, gated at the horizon.</summary>
    private sealed class DelayedView : IDemoFrameSource
    {
        private readonly RelayFrameBuffer _b;

        public DelayedView(RelayFrameBuffer buffer) => _b = buffer;

        public DemoHeaderInfo Header => _b._header;

        public long FirstFrameOffset
        {
            get
            {
                lock (_b._sync)
                    return _b._baseSeq;
            }
        }

        public float FirstServerTime
        {
            get
            {
                lock (_b._sync)
                    return float.IsNaN(_b._origin) ? 0f : _b._origin;
            }
        }

        public float LastServerTime
        {
            get
            {
                lock (_b._sync)
                {
                    if (float.IsNaN(_b._origin))
                        return 0f;
                    double edge = Math.Min(_b._horizon, _b._newest);
                    return (float)Math.Max(edge, _b._origin);
                }
            }
        }

        public float EarliestServerTime => _b.EarliestServerTime;

        public float DurationSeconds => LastServerTime - FirstServerTime;

        public IReadOnlyList<DemoMarker> Markers => _b.VisibleMarkers();

        public DemoLoopIndex? LoopIndex => null;   // live: playback folds the keepalive window instead
        public DemoAssetManifest? Assets => null;  // live: the manifest is only known when the stream ends

        public bool TryPeekFrameHead(long offset, out DemoFrameType type, out uint tick, out float serverTime, out long nextOffset)
        {
            lock (_b._sync)
            {
                bool ok = _b.TryPeek(offset, gate: true, out Entry e, out nextOffset);
                type = e.Type;
                tick = e.Tick;
                serverTime = e.Time;
                return ok;
            }
        }

        public bool ReadFrameAt(ref long offset, out DemoFrame frame)
        {
            frame = default;
            lock (_b._sync)
            {
                if (!_b.TryPeek(offset, gate: true, out Entry e, out long next))
                    return false;
                // Payloads are immutable once appended, so readers share the array (no copy per playback).
                frame = new DemoFrame { Type = e.Type, Tick = e.Tick, ServerTime = e.Time, Payload = e.Payload };
                offset = next;
                return true;
            }
        }

        public bool TryFindKeyframeAtOrBefore(float serverTime, out DemoFormat.KeyframeIndexEntry entry)
        {
            entry = default;
            lock (_b._sync)
            {
                int lo = _b._keyHead, hi = _b._keyframes.Count - 1;
                if (hi < lo)
                    return false;
                double limit = Math.Min(serverTime, _b._horizon + GateSlack);
                int best = lo;
                while (lo <= hi)
                {
                    int mid = (lo + hi) / 2;
                    if (_b._keyframes[mid].Time <= limit) { best = mid; lo = mid + 1; }
                    else hi = mid - 1;
                }
                (float t, long seq) = _b._keyframes[best];
                uint tick = _b.TryPeek(seq, gate: false, out Entry e, out _) ? e.Tick : 0u;
                entry = new DemoFormat.KeyframeIndexEntry(t, tick, seq);
                return true;
            }
        }

        public void Dispose()
        {
            // The buffer outlives every playback on it.
        }
    }
}
