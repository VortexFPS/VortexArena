using System;
using System.Collections.Generic;
using System.Globalization;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Relay;

/// <summary>
/// [T80] A remote relay viewer's <see cref="IReplayTimeline"/>: the client-side stand-in for the viewer's DVR timeline,
/// which lives on the relay (planning/specs/demo-replay-and-spectator.md §18.5). It lets the ordinary replay control bar
/// drive a timeline it does not host.
///
/// <para><b>Reads</b> come from the relay's timeline messages (<see cref="RelayTimelineWire"/>), extrapolated between
/// them at the viewer's speed (never past the live edge, never more than <see cref="MaxExtrapolationSeconds"/> past
/// the last message, so a relay that stops talking freezes the bar instead of running it on). <b>Writes</b> are the
/// viewer's own <c>demo_*</c> client commands, sent through <paramref name="sendCommand"/> exactly as typed in the
/// console: the proxy can do nothing the console could not, and the relay judges every one (the DVR cap, the delay).
/// Nothing is applied locally except a scrub's target, which the bar shows until the relay answers, so the slider does
/// not jump back under the mouse.</para>
///
/// <para><b>Scrubbing</b> is clamped to the buffer the relay holds (<see cref="EarliestTime"/> to
/// <see cref="LiveEdge"/>); reaching the live edge (within <see cref="LiveSnapSeconds"/>) sends <c>demo_live</c>. A drag produces a seek per mouse event, and
/// the relay's client-command flood limit (<c>sv_clientcommand_antispam_*</c>, 8 per second by default) would drop
/// most of them, so seeks are coalesced: at most one per <see cref="MinSeekIntervalSeconds"/>, the newest target
/// winning, the last one sent by <see cref="Pump"/> when the gap has passed.</para>
///
/// <para>Discontinuities reach the client as the relay's markers, through the same gate as before
/// (<c>ReplayDiscontinuityPolicy.ViewerAcceptsMarkers</c>), so this timeline raises none of its own.</para>
/// </summary>
public sealed class RelayTimelineProxy : IReplayTimeline, IReplayLiveWindow, IReplayTimelineMarks, IReplayMatchEvents
{
    /// <summary>Fewest seconds between two seeks sent to the relay.</summary>
    public const double MinSeekIntervalSeconds = 0.25;

    /// <summary>The furthest the playhead and live edge are extrapolated past the last message: a little over the
    /// slowest periodic rate's gap, so a live bar moves smoothly but a silent relay freezes it.</summary>
    public const double MaxExtrapolationSeconds = 1.5;

    /// <summary>How long a scrub's target is shown before the relay's answer must have come.</summary>
    public const double PendingSeekHoldSeconds = 1.0;

    /// <summary>A scrub target this close to the live edge goes live (<c>demo_live</c>) rather than seeking. Not one
    /// tick: the bar's slider maximum is the previous frame's edge, the slider rounds to its step, and this client's
    /// view of the edge trails the relay's by the one-way latency, so "dragged to the right end" lands tens of
    /// milliseconds short. A seek that short of live would only take a DVR slot (<c>sv_relay_dvr_viewers</c>) to
    /// show a picture indistinguishable from live.</summary>
    public const double LiveSnapSeconds = 0.25;

    /// <summary>No state for this long and the window counts as unknown again (<see cref="WindowKnown"/> false, so the
    /// bar hides): the relay stopped sending, because the operator set <c>sv_relay_timeline_rate 0</c> or the live
    /// picture went away (a stream gap, the stream's end). Three periods of the slowest rate the relay allows (1 Hz),
    /// so one or two lost unreliable states do not flicker the bar.</summary>
    public const double StaleAfterSeconds = 3.0;

    private readonly Action<string> _send;
    private readonly Func<double> _clock;
    private RelayTimelineState _state;
    private double _stateAt;
    private bool _hasState;
    private bool _hasSequence;
    private ushort _sequence;
    private double? _queuedSeek;
    private double _lastSeekSentAt = double.NegativeInfinity;
    private double? _shownSeek;
    private bool _shownLive;      // a go-live scrub awaiting the relay's answer: show the (moving) live edge
    private double _shownSeekUntil;
    private IReadOnlyList<(double Seconds, DemoMarkerSource Source)> _marks = Array.Empty<(double, DemoMarkerSource)>();
    // [match events] The relay's events this viewer has been sent, oldest first; _eventsNext numbers the next one due.
    private readonly List<ReplayMatchEvent> _events = new();
    private readonly List<RelayTimelineEvent> _eventScratch = new();
    private uint _eventEpoch;
    private long _eventsNext;

    /// <param name="sendCommand">Sends one console line to the relay as a client command.</param>
    /// <param name="clock">Monotonic wall seconds.</param>
    public RelayTimelineProxy(Action<string> sendCommand, Func<double> clock)
    {
        _send = sendCommand ?? throw new ArgumentNullException(nameof(sendCommand));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>The last state applied (unextrapolated).</summary>
    public RelayTimelineState LastState => _state;

    /// <summary>Independent of the optional bar: a disabled timeline still sends rate changes.</summary>
    public float PresentationScale { get; private set; } = 1f;

    /// <summary>Hold loops with the picture, except at the end of a match where keepalives will never resume.</summary>
    public float LoopKeepaliveScale { get; private set; } = 1f;

    /// <summary>Count of state messages refused as older than one already applied.</summary>
    public int StaleDropped { get; private set; }

    /// <summary>Apply a decoded state message. A message older (by sequence) than the last applied one is dropped:
    /// periodic states travel unreliably and changes reliably, so they can arrive out of order.</summary>
    public bool ApplyState(ushort sequence, in RelayTimelineState state)
    {
        if (!ApplyPresentation(sequence, state.PresentationScale, state.Terminal))
            return false;
        _state = state;
        _stateAt = _clock();
        _hasState = true;
        TrimEvents(state.BufferStart);
        // The relay has answered the scrub (it shows the target, or went live): stop showing the local target. A live
        // state answers a go-live whatever its edge says (that edge has moved on by the latency since the drag).
        if (!state.Detached)
            _shownLive = false;
        if (_shownSeek is { } shown && _queuedSeek is null
            && (Math.Abs(state.Playhead - shown) <= RelayTimelinePublisher.JumpToleranceSeconds || !state.Detached && shown >= state.LiveEdge - LiveSnapSeconds))
            _shownSeek = null;
        return true;
    }

    private bool ApplyPresentation(ushort sequence, float scale, bool terminal)
    {
        if (_hasSequence && !RelayTimelineWire.IsNewer(sequence, _sequence))
        {
            StaleDropped++;
            return false;
        }
        _hasSequence = true;
        _sequence = sequence;
        PresentationScale = scale;
        LoopKeepaliveScale = terminal ? 1f : scale;
        return true;
    }

    /// <summary>Apply a whole packet of either kind (what the client's dispatcher calls). False when malformed or
    /// stale; nothing changes then.</summary>
    public bool ApplyPacket(ReadOnlySpan<byte> packet)
    {
        switch (RelayTimelineWire.PeekKind(packet))
        {
            case RelayTimelineWire.KindPresentation:
                return RelayTimelineWire.TryDecodePresentation(packet, out ushort rateSeq, out float scale, out bool terminal)
                    && ApplyPresentation(rateSeq, scale, terminal);
            case RelayTimelineWire.KindState:
                return RelayTimelineWire.TryDecodeState(packet, out ushort seq, out RelayTimelineState s) && ApplyState(seq, s);
            case RelayTimelineWire.KindMarkers:
                if (RelayTimelineWire.TryDecodeMarkers(packet, out _) is not { } marks)
                    return false;
                var list = new (double, DemoMarkerSource)[marks.Count];
                for (int i = 0; i < marks.Count; i++)
                    list[i] = (marks[i].Seconds, marks[i].Source);
                _marks = list;
                MarksVersion++;
                return true;
            case RelayTimelineWire.KindEvents:
                return ApplyEvents(packet);
            default:
                return false;
        }
    }

    /// <summary>[match events] Append the new events of one message. A new epoch (the relay moved to another stream)
    /// starts the list over; an event already held (by number) is skipped, so a repeat changes nothing.</summary>
    private bool ApplyEvents(ReadOnlySpan<byte> packet)
    {
        if (!RelayTimelineWire.TryDecodeEvents(packet, out uint epoch, out uint first, _eventScratch))
            return false;
        if (epoch != _eventEpoch)
        {
            _eventEpoch = epoch;
            _events.Clear();
            _eventsNext = 0;
            MatchEventsVersion++;
        }
        bool added = false;
        for (int i = 0; i < _eventScratch.Count; i++)
        {
            long seq = (long)first + i;
            if (seq < _eventsNext)
                continue;
            RelayTimelineEvent e = _eventScratch[i];
            _events.Add(ReplayMatchEvent.FromDemo(e.Event, e.Seconds));
            _eventsNext = seq + 1;
            added = true;
        }
        if (added)
            MatchEventsVersion++;
        return true;
    }

    /// <summary>Drop events the relay no longer holds (before the buffer's start: no seek can reach them).</summary>
    private void TrimEvents(double bufferStart)
    {
        int n = 0;
        while (n < _events.Count && _events[n].Seconds < bufferStart - 0.5)
            n++;
        if (n == 0)
            return;
        _events.RemoveRange(0, n);
        MatchEventsVersion++;
    }

    // ---- IReplayMatchEvents ----------------------------------------------------------------------------------

    public IReadOnlyList<ReplayMatchEvent> MatchEvents => _events;

    public int MatchEventsVersion { get; private set; }

    /// <summary>Once per frame: send a coalesced seek whose gap has passed.</summary>
    public void Pump()
    {
        if (_queuedSeek is { } target && _clock() - _lastSeekSentAt >= MinSeekIntervalSeconds)
            SendSeek(target);
    }

    // ---- IReplayLiveWindow -------------------------------------------------------------------------------------

    /// <summary>A state has arrived, and recently (<see cref="StaleAfterSeconds"/>): a relay that went quiet hides the
    /// bar instead of leaving it frozen on its last state with live-looking controls.</summary>
    public bool WindowKnown => _hasState && _clock() - _stateAt <= StaleAfterSeconds;

    public double EarliestTime => _state.BufferStart;

    /// <summary>Attached viewers see the relay's actual hold or catch-up rate. A detached
    /// viewer's own pause or reverse must not stop extrapolation of the live edge.</summary>
    public double LiveEdge => _hasState ? _state.LiveEdge + Elapsed() * (_state.Detached ? 1f : _state.PresentationScale) : 0.0;

    /// <summary>Following the live picture, or about to (a go-live scrub the relay has not answered yet).</summary>
    public bool AtLiveEdge => _hasState && (!_state.Detached || PendingLive);

    public double DelaySeconds => _state.DelaySeconds;

    /// <summary>How far behind the live edge the viewer is now (0 when live).</summary>
    public double BehindLive => AtLiveEdge ? 0.0 : Math.Max(0.0, LiveEdge - Time);

    // ---- IReplayTimelineMarks ---------------------------------------------------------------------------------

    public IReadOnlyList<(double Seconds, DemoMarkerSource Source)> Marks => _marks;

    public int MarksVersion { get; private set; }

    // ---- IReplayTimeline --------------------------------------------------------------------------------------

    public double Time
    {
        get
        {
            if (!_hasState)
                return 0.0;
            if (_shownSeek is { } shown && _clock() < _shownSeekUntil)
                return shown;
            if (!_state.Detached || PendingLive)
                return LiveEdge;
            double t = _state.Paused ? _state.Playhead : _state.Playhead + _state.Speed * Elapsed();
            return Math.Clamp(t, _state.BufferStart, LiveEdge);
        }
    }

    /// <summary>The end of the timeline is the live edge (the slider's range starts at <see cref="EarliestTime"/>).</summary>
    public double Duration => LiveEdge;

    public float Speed => _hasState ? _state.Speed : 1f;

    /// <summary>Setting it sends <c>demo_pause</c> (a toggle on the relay) only when it would change something.</summary>
    public bool Paused
    {
        get => _hasState && _state.Detached && _state.Paused;
        set
        {
            if (_hasState && value != Paused)
                _send("demo_pause");
        }
    }

    /// <summary>At the live edge there is nothing further to play.</summary>
    public bool EndReached => !_hasState || !_state.Detached || Time >= LiveEdge - TickSeconds;

    public double TickSeconds => _hasState ? _state.TickSeconds : 1.0 / 72.0;

    public int DiscontinuityGeneration => 0;

    // The relay's markers do this job on the client (see the class remarks); nothing subscribes here.
    public event Action<ReplayDiscontinuity>? Discontinuity
    {
        add { }
        remove { }
    }

    /// <summary>Scrub to <paramref name="seconds"/>, clamped to the buffer. At (or past) the live edge this is
    /// <c>demo_live</c>; otherwise a coalesced <c>demo_seek</c>. False before the relay has said anything, or for a
    /// non-finite target.</summary>
    public bool Seek(double seconds)
    {
        if (!double.IsFinite(seconds) || !_hasState)
            return false;
        double edge = LiveEdge;
        double target = Math.Clamp(seconds, _state.BufferStart, edge);
        _shownSeekUntil = _clock() + PendingSeekHoldSeconds;
        if (target >= edge - Math.Max(LiveSnapSeconds, TickSeconds))
        {
            // Show the live edge (moving), not this instant's estimate of it, until the relay says live.
            _shownSeek = null;
            _shownLive = true;
            GoLive();
            return true;
        }
        _shownSeek = target;
        _shownLive = false;
        if (_clock() - _lastSeekSentAt >= MinSeekIntervalSeconds)
            SendSeek(target);
        else
            _queuedSeek = target;
        return true;
    }

    public bool Step(int ticks)
    {
        if (!_hasState)
            return false;
        _send(ticks == 1 ? "demo_step" : string.Create(CultureInfo.InvariantCulture, $"demo_step {ticks}"));
        return true;
    }

    public void SetSpeed(float speed)
    {
        if (float.IsNaN(speed) || !_hasState)
            return;
        _send(string.Create(CultureInfo.InvariantCulture, $"demo_speed {speed:0.###}"));
    }

    /// <summary>Back to the live picture (<c>demo_live</c>). A queued seek is dropped: it would undo this.</summary>
    public void GoLive()
    {
        _queuedSeek = null;
        _send("demo_live");
    }

    private void SendSeek(double target)
    {
        _queuedSeek = null;
        _lastSeekSentAt = _clock();
        _send(string.Create(CultureInfo.InvariantCulture, $"demo_seek {target:0.###}"));
    }

    private bool PendingLive => _shownLive && _clock() < _shownSeekUntil;

    private double Elapsed() => Math.Clamp(_clock() - _stateAt, 0.0, MaxExtrapolationSeconds);
}
