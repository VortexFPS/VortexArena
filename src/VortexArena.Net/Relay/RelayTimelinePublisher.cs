using System;
using System.Collections.Generic;

namespace VortexArena.Net.Relay;

/// <summary>One packet for one viewer: the bytes, and whether they go on the reliable channel.</summary>
public readonly record struct RelayTimelinePacket(byte[] Data, bool Reliable);

/// <summary>
/// [T80] When the relay sends each viewer their timeline message (<see cref="RelayTimelineWire"/>), and what it
/// sends. Godot-free so the rate rules are tested; <c>ServerNet.Relay</c> calls <see cref="Collect"/> once per viewer
/// per broadcast and sends what it returns.
///
/// <para><b>The rates.</b> A periodic state at <see cref="StateIntervalSeconds"/> (default 4 Hz, <c>sv_relay_timeline_rate</c>)
/// goes unreliable: it is superseded a quarter second later, and the client extrapolates the playhead between
/// messages, so a lost one costs nothing. A <i>change</i> (pause, speed, leaving or rejoining the live edge, a jump of
/// the playhead, a new marker digest) goes out at once and reliably, so a pressed button is answered within one
/// broadcast and cannot be lost, but never more often than <see cref="MinChangeIntervalSeconds"/> per viewer (a
/// change inside that gap waits for it). The two channels can reorder, which the client handles with the sequence
/// number (<see cref="RelayTimelineWire.IsNewer"/>). The marker list is rebuilt at most every
/// <see cref="MarkerIntervalSeconds"/> for everyone at once (one copy, one encode, shared) and sent reliably to each
/// viewer whose last list differs.</para>
///
/// <para>Viewers that did not ask for the message (<see cref="HandshakeWire.ClientFeatures.RelayTimeline"/>) are never
/// passed in: the caller filters on the handshake, so an older client receives nothing new.</para>
/// </summary>
public sealed class RelayTimelinePublisher
{
    /// <summary>Default periodic rate, in messages per second per viewer.</summary>
    public const double DefaultRateHz = 4.0;

    /// <summary>Fastest a change can be answered per viewer (a held key or a dragged scrub bar cannot flood).</summary>
    public const double MinChangeIntervalSeconds = 0.1;

    /// <summary>How often the shared marker list is rebuilt.</summary>
    public const double MarkerIntervalSeconds = 1.0;

    /// <summary>A playhead this far from where the last message predicted it counts as a jump (a change).</summary>
    public const double JumpToleranceSeconds = 0.5;

    private readonly RelayViewers _viewers;
    private readonly Dictionary<int, PeerSchedule> _peers = new();
    private double _interval = 1.0 / DefaultRateHz;
    private double _marksAt = double.NegativeInfinity;
    private uint _marksDigest;
    private byte[]? _marksPacket;

    public RelayTimelinePublisher(RelayViewers viewers)
        => _viewers = viewers ?? throw new ArgumentNullException(nameof(viewers));

    /// <summary>Seconds between periodic states. Set from <c>sv_relay_timeline_rate</c> through <see cref="SetRate"/>.</summary>
    public double StateIntervalSeconds => _interval;

    /// <summary>False when the operator turned the message off (<c>sv_relay_timeline_rate 0</c>).</summary>
    public bool Enabled { get; private set; } = true;

    /// <summary>Apply <c>sv_relay_timeline_rate</c>: messages per second, clamped to [1, 20]; 0, negative or NaN turns the
    /// message off. The bar then stays hidden on a viewer who has had no state, and hides on one already showing it
    /// once the states stop (<see cref="RelayTimelineProxy.StaleAfterSeconds"/>); the same happens while the relay shows
    /// no live picture (<see cref="Collect"/> sends nothing then).</summary>
    public void SetRate(double hz)
    {
        Enabled = double.IsFinite(hz) && hz > 0;
        if (Enabled)
            _interval = 1.0 / Math.Clamp(hz, 1.0, 20.0);
    }

    /// <summary>
    /// The packets due for <paramref name="peerId"/> at wall time <paramref name="now"/> (seconds, any monotonic
    /// origin), appended to <paramref name="into"/>. With the bar off only presentation rate changes are sent.
    /// </summary>
    public void Collect(int peerId, double now, List<RelayTimelinePacket> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        if (Enabled)
            RefreshMarks(now);
        if (!_viewers.TryGetTimelineState(peerId, _marksDigest, out RelayTimelineState state))
            return;
        if (!_peers.TryGetValue(peerId, out PeerSchedule? p))
            _peers[peerId] = p = new PeerSchedule();

        if (!Enabled)
        {
            if ((state.PresentationScale != p.PresentationScale || state.Terminal != p.Terminal)
                && now - p.SentAt >= MinChangeIntervalSeconds)
            {
                into.Add(new RelayTimelinePacket(
                    RelayTimelineWire.EncodePresentation(++p.Sequence, state.PresentationScale, state.Terminal), Reliable: true));
                p.PresentationScale = state.PresentationScale;
                p.Terminal = state.Terminal;
                p.SentAt = now;
            }
            p.Last = null; // the next full state after enabling the bar must go out reliably
            return;
        }

        if (_marksPacket is not null && (!p.SentMarks || p.MarksDigest != _marksDigest))
        {
            into.Add(new RelayTimelinePacket(_marksPacket, Reliable: true));
            p.SentMarks = true;
            p.MarksDigest = _marksDigest;
        }

        CollectEvents(p, into);

        bool changed = p.Last is not { } last || Changed(last, state, now - p.SentAt);
        double since = now - p.SentAt;
        bool due = changed ? since >= MinChangeIntervalSeconds : since >= _interval;
        if (!due)
            return;
        p.Sequence++;
        into.Add(new RelayTimelinePacket(RelayTimelineWire.EncodeState(p.Sequence, state), Reliable: changed));
        p.Last = state;
        p.PresentationScale = state.PresentationScale;
        p.Terminal = state.Terminal;
        p.SentAt = now;
    }

    /// <summary>[match events] At most one event message per call, reliably: the events this viewer has not had, from
    /// where its last message ended (or from the start of a new stream's list). A backlog (a viewer who just joined a
    /// long match) drains <see cref="RelayTimelineWire.MaxEventsPerMessage"/> per broadcast.</summary>
    private void CollectEvents(PeerSchedule p, List<RelayTimelinePacket> into)
    {
        _eventScratch.Clear();
        long start = _viewers.TimelineEvents(p.EventsNext, RelayTimelineWire.MaxEventsPerMessage, _eventScratch,
            out uint epoch);
        if (epoch != p.EventEpoch)
        {
            // A new stream: its numbering starts over, and so does this viewer's list.
            p.EventEpoch = epoch;
            p.EventsNext = 0;
            _eventScratch.Clear();
            start = _viewers.TimelineEvents(0, RelayTimelineWire.MaxEventsPerMessage, _eventScratch, out _);
        }
        if (_eventScratch.Count == 0)
            return;
        into.Add(new RelayTimelinePacket(RelayTimelineWire.EncodeEvents(epoch, (uint)start, _eventScratch), Reliable: true));
        p.EventsNext = start + _eventScratch.Count;
        EventsSent += _eventScratch.Count;
    }

    /// <summary>[match events] Events sent, all viewers together (diagnostics and the perf test).</summary>
    public long EventsSent { get; private set; }

    private readonly List<RelayTimelineEvent> _eventScratch = new();

    /// <summary>The viewer left: forget its schedule (a reconnect starts with a full state and marker list).</summary>
    public void PeerLeft(int peerId) => _peers.Remove(peerId);

    /// <summary>A change worth answering at once: the viewer's mode or rate moved, the marker list changed, or the
    /// playhead is not where the last message (extrapolated like the client does) put it.</summary>
    internal static bool Changed(in RelayTimelineState last, in RelayTimelineState now, double elapsed)
    {
        if (last.Paused != now.Paused || last.Detached != now.Detached || last.Speed != now.Speed
            || last.Terminal != now.Terminal || last.MarkerDigest != now.MarkerDigest)
            return true;
        double predicted = last.Paused ? last.Playhead : last.Playhead + last.Speed * Math.Max(0.0, elapsed);
        predicted = Math.Min(predicted, now.LiveEdge);
        return Math.Abs(predicted - now.Playhead) > JumpToleranceSeconds;
    }

    private void RefreshMarks(double now)
    {
        if (_marksPacket is not null && now - _marksAt < MarkerIntervalSeconds)
            return;
        _marksAt = now;
        List<RelayTimelineMark> marks = _viewers.TimelineMarks();
        // Digest over what goes on the wire (the newest MaxMarkers), so a trimmed list does not resend forever.
        if (marks.Count > RelayTimelineWire.MaxMarkers)
            marks.RemoveRange(0, marks.Count - RelayTimelineWire.MaxMarkers);
        uint digest = RelayTimelineWire.MarkerDigest(marks);
        if (_marksPacket is not null && digest == _marksDigest)
            return;
        _marksDigest = digest;
        _marksPacket = RelayTimelineWire.EncodeMarkers(digest, marks);
    }

    private sealed class PeerSchedule
    {
        public ushort Sequence;
        public double SentAt = double.NegativeInfinity;
        public RelayTimelineState? Last;
        public float PresentationScale = 1f;
        public bool Terminal;
        public bool SentMarks;
        public uint MarksDigest;
        public uint EventEpoch;      // 0 = none yet (epochs start at 1)
        public long EventsNext;      // number of the next event this viewer has not been sent
    }
}
