using System;
using System.Collections.Generic;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Demo
{
    /// <summary>
    /// [T80 F2] Per-viewer replay routing for a host whose viewers do not all watch the same instant (the relay's DVR,
    /// spec §18.5). The host's <c>ReplaySource</c> stays the SHARED source (every viewer at the live edge); a viewer who
    /// paused, rewound or seeked has a private source instead, and only that viewer's snapshots, events and state come
    /// from it. <c>ServerNet</c> consults this once per viewer per broadcast.
    /// </summary>
    public interface IReplayPeerRouter
    {
        /// <summary>The private source <paramref name="peerId"/> watches, or null for the shared one. The returned
        /// object also implements <see cref="IReplayStateSource"/> (scoreboard, match clock at that viewer's instant).</summary>
        IReplayEntitySource? PrivateSourceFor(int peerId);

        /// <summary>Packets for this viewer alone (the discontinuity marker of a jump back to the live edge), drained.</summary>
        void DrainPeerPackets(int peerId, List<DemoEventPacket> into);

        /// <summary>True once after this viewer jumped between sources: stamp every entity Teleported in its next
        /// snapshot so its client snaps instead of lerping from the old instant to the new one.</summary>
        bool TakeTeleport(int peerId);

        /// <summary>The viewer disconnected: release whatever it held.</summary>
        void PeerLeft(int peerId);
    }
}

namespace VortexArena.Net.Relay
{
    /// <summary>
    /// [T80 F2] Every relay viewer's view of the shared buffer (spec §18.5): one shared live playback and, per viewer
    /// who left the live edge, a DVR playback of their own.
    ///
    /// <para><b>Why grouping, not one playback per viewer.</b> A crowd watches live; a few scrub. Building a snapshot
    /// per viewer would cost every viewer a full decode-and-copy per tick. So all viewers at the live edge share ONE
    /// <see cref="DemoPlayback"/> (one decode, one entity set, one event drain, exactly the replay host's own path), and
    /// only a viewer who pauses, rewinds, steps or seeks costs a playback of their own: its decoded set, and one
    /// decode-from-keyframe per seek. The number of those is capped (<see cref="MaxDvrViewers"/>). A DVR viewer playing
    /// forward who reaches the live edge is put back in the shared group automatically, as is anyone who asks to go
    /// live (<c>demo_live</c>, or seeking to or past the edge).</para>
    ///
    /// <para><b>The delay holds for DVR too.</b> Every playback reads through the buffer's delay-gated view, so a DVR
    /// viewer can go back as far as the buffer reaches but never further forward than the shared live playhead.</para>
    ///
    /// <para><b>Seams to viewers.</b> Leaving the live edge is silent (the new playback starts on exactly the instant the
    /// viewer was watching, <see cref="DemoPlayback.AlignTo"/>); a DVR seek/rewind/step raises its own markers like any
    /// replay; going back to live sends that viewer alone a Seek marker with the live instant's rebuild window
    /// (<see cref="DemoPlayback.EncodeJumpMarker"/>) and a one-snapshot Teleported stamp. Each viewer's markers keep one
    /// rising generation across all of it, so its client never drops one as a duplicate.</para>
    /// </summary>
    public sealed class RelayViewers : IReplayEntitySource, IReplayStateSource, IReplayPeerRouter, IDisposable
    {
        private readonly RelayStream? _stream;
        private readonly Func<double>? _now;
        private readonly RelayFrameBuffer _buffer;
        private readonly RelayLiveClock _clock;
        private readonly Dictionary<int, Viewer> _viewers = new();
        private readonly List<int> _scratchIds = new();
        private double _rebuildWindow = DemoPlayback.DefaultRebuildWindow;
        private double _chatRebuild = 30.0;

        /// <summary>Open a match for viewing. Use the ingest clock for the delay gate, including time spent queued
        /// behind an earlier map. The host frame delta may include time before the goodbye arrived.</summary>
        public RelayViewers(RelayStream stream, Func<double> now)
            : this(stream.Buffer, new RelayLiveClock { Delay = stream.Config.DelaySeconds })
        {
            _stream = stream;
            _now = now;
            if (stream.EndedAt is { } endedAt)
                _clock.SetTailAge(now() - endedAt);
            if (_buffer.HasKeyframe)
                _clock.StartQueued(_buffer.OriginServerTime, _buffer.NewestServerTime);
        }

        public RelayViewers(RelayFrameBuffer buffer, RelayLiveClock clock)
        {
            _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        }

        /// <summary>The shared playback at the live edge, or null while the stream is younger than the delay.</summary>
        public DemoPlayback? Live { get; private set; }

        /// <summary>The buffer every playback reads.</summary>
        public RelayFrameBuffer Buffer => _buffer;

        /// <summary>The shared live playhead's clock.</summary>
        public RelayLiveClock Clock => _clock;

        /// <summary>Only switch viewer hosts once the last frame made it through the delay gate. Ignore empty
        /// finalized streams (a header followed by a disconnect before the first keyframe).</summary>
        public bool Drained => _stream is { Ended: true } && (!_buffer.HasKeyframe || _clock.Playhead >= _buffer.NewestServerTime);

        /// <summary>The next playable map, only once this one has played out. An empty uplink attempt must not
        /// displace a rewindable match or cause a needless reconnect.</summary>
        public RelayStream? NextStream
        {
            get
            {
                if (_stream?.Next is not { } next || !Drained)
                    return null;
                while (!next.Buffer.HasKeyframe)
                {
                    if (next.Next is not { } later)
                        return null;
                    next = later;
                }
                return next;
            }
        }

        private bool LiveHeld => _clock.Held || Drained;

        /// <summary>How many viewers may hold a DVR playback at once (<c>sv_relay_dvr_viewers</c>). A viewer over the cap
        /// stays live and is told why.</summary>
        public int MaxDvrViewers { get; set; } = 16;

        /// <summary>How far back the buffer keeps frames behind the live playhead (<c>sv_relay_dvr_seconds</c>).</summary>
        public double DvrSeconds { get; set; } = 600.0;

        /// <summary>The buffer's byte cap (<c>sv_relay_buffer_mb</c>).</summary>
        public long MaxBufferBytes { get; set; } = 256L * 1024 * 1024;

        /// <summary>Seconds of recorded notifications a jump re-applies (the replay host's <c>demo_seek_rebuild_window</c>).</summary>
        public double RebuildWindowSeconds
        {
            get => _rebuildWindow;
            set
            {
                if (_rebuildWindow == value)
                    return;
                _rebuildWindow = value;
                if (Live is { } live)
                    live.RebuildWindowSeconds = value;
                foreach (Viewer v in _viewers.Values)
                    if (v.Dvr is { } pb)
                        pb.RebuildWindowSeconds = value;
            }
        }

        /// <summary>Seconds of recorded chat a jump re-applies (<c>con_chattime</c>).</summary>
        public double ChatRebuildSeconds
        {
            get => _chatRebuild;
            set
            {
                if (_chatRebuild == value)
                    return; // set every host frame from con_chattime; only a change touches the playbacks
                _chatRebuild = value;
                if (Live is { } live)
                    live.ChatRebuildSeconds = value;
                foreach (Viewer v in _viewers.Values)
                    if (v.Dvr is { } pb)
                        pb.ChatRebuildSeconds = value;
            }
        }

        /// <summary>Optional diagnostics sink.</summary>
        public Action<string>? Log { get; set; }

        /// <summary>Viewers currently on a DVR playback of their own.</summary>
        public int DetachedCount
        {
            get
            {
                int n = 0;
                foreach (Viewer v in _viewers.Values)
                    if (v.Dvr is not null)
                        n++;
                return n;
            }
        }

        /// <summary>
        /// Once per host frame, before the server tick: move the shared live playhead on (the delay rule), let the
        /// buffer show up to it, play the live playback to it, play each DVR playback by its own speed, put DVR viewers
        /// who caught up back on the live edge, rescue DVR viewers the buffer evicted from under, and trim the buffer.
        /// </summary>
        public void Tick(double realDelta)
        {
            if (_stream is { } stream)
            {
                _clock.Delay = stream.Config.DelaySeconds;
                if (stream.EndedAt is { } endedAt)
                    _clock.SetTailAge(_now!() - endedAt);
            }
            if (!double.IsNaN(_clock.Playhead))
                _clock.SkipGap(_buffer.NextFrameTimeAfter(_clock.Playhead), _buffer.NewestServerTime); // a resumed blip
            double horizon = _clock.Advance(realDelta, _buffer.OriginServerTime, _buffer.NewestServerTime);
            if (double.IsNaN(horizon))
                return;
            _buffer.Horizon = horizon;
            if (Live is null)
            {
                if (!_buffer.HasKeyframe || _buffer.EarliestServerTime > horizon)
                    return;
                Live = NewPlayback();
                Live.AlignTo(horizon - _buffer.OriginServerTime);
            }
            Live.AdvanceLiveTo(horizon - _buffer.OriginServerTime);

            _buffer.Trim(DvrSeconds, MaxBufferBytes);
            _scratchIds.Clear();
            _scratchIds.AddRange(_viewers.Keys);
            foreach (int id in _scratchIds)
            {
                Viewer v = _viewers[id];
                if (v.Dvr is not { } pb)
                    continue;
                // Recover BEFORE advancing: advancing a stale offset moves the timestamp but decodes nothing.
                // A moving viewer may already have crossed the new start this tick; only play the remaining span.
                double delta = realDelta;
                double oldest = pb.MinPlayhead;
                if (pb.Time < oldest)
                {
                    if (!pb.Paused && pb.Speed > 0f)
                        delta -= (oldest - pb.Time) / pb.Speed;
                    pb.Seek(oldest);
                }
                pb.Advance(delta);
                if (!pb.Paused && pb.Speed > 0f && pb.EndReached && pb.Time >= Live.Time - pb.TickSeconds)
                    Reattach(v);
            }
        }

        private DemoPlayback NewPlayback()
        {
            var pb = new DemoPlayback(_buffer.View)
            {
                Log = Log,
                RebuildWindowSeconds = _rebuildWindow,
                ChatRebuildSeconds = _chatRebuild,
            };
            return pb;
        }

        private Viewer Get(int peerId)
        {
            if (!_viewers.TryGetValue(peerId, out Viewer? v))
            {
                v = new Viewer(this, peerId);
                _viewers[peerId] = v;
            }
            return v;
        }

        /// <summary>The time-control surface for one viewer (what the relay's <c>demo_*</c> commands drive).</summary>
        public IReplayTimeline TimelineFor(int peerId) => Get(peerId);

        /// <summary>Put <paramref name="peerId"/> back on the shared live edge. False when they already were.</summary>
        public bool GoLive(int peerId) => _viewers.TryGetValue(peerId, out Viewer? v) && v.Dvr is not null && Reattach(v);

        /// <summary>True when the viewer is on a DVR playback of their own.</summary>
        public bool IsDetached(int peerId) => _viewers.TryGetValue(peerId, out Viewer? v) && v.Dvr is not null;

        /// <summary>The last refusal message for this viewer (DVR cap reached, not live yet), or "".</summary>
        public string LastRefusal(int peerId) => _viewers.TryGetValue(peerId, out Viewer? v) ? v.Refusal : "";

        /// <summary>The last refusal message, cleared: what the host echoes to the viewer once after a command.</summary>
        public string TakeRefusal(int peerId)
        {
            if (!_viewers.TryGetValue(peerId, out Viewer? v))
                return "";
            string why = v.Refusal;
            v.Refusal = "";
            return why;
        }

        /// <summary>
        /// [T80] One viewer's timeline as the control-bar message carries it (<see cref="RelayTimelineWire"/>), or false
        /// while the relay shows nothing yet (no live playback: the stream is younger than the delay). A viewer the
        /// relay has not seen yet is live, and is not created by asking.
        /// </summary>
        public bool TryGetTimelineState(int peerId, uint markerDigest, out RelayTimelineState state)
        {
            state = default;
            if (Live is not { } live)
                return false;
            DemoPlayback? dvr = _viewers.TryGetValue(peerId, out Viewer? v) ? v.Dvr : null;
            double edge = live.Time;
            double start = Math.Min(live.MinPlayhead, edge);
            double play = dvr?.Time ?? edge;
            float speed = dvr?.Speed ?? _clock.Speed;
            state = new RelayTimelineState(play, edge, start, speed, dvr?.Paused ?? LiveHeld, dvr is not null,
                (float)_clock.EffectiveDelay(_buffer.NewestServerTime), (float)live.TickSeconds, markerDigest)
            {
                Terminal = dvr is null && Drained,
            };
            return true;
        }

        /// <summary>
        /// [T80] The marker ticks every viewer's bar shows, oldest first: the markers the delay has reached (the
        /// buffer's view never lists one past the live instant) that are still inside the buffer, as timeline seconds.
        /// The same for every viewer: nobody sees past the live edge, and the buffer is shared. Allocates; the caller
        /// rate-limits.
        /// </summary>
        public List<RelayTimelineMark> TimelineMarks()
        {
            var list = new List<RelayTimelineMark>();
            if (Live is not { } live)
                return list;
            double start = live.MinPlayhead, edge = live.Time + live.TickSeconds;
            foreach (DemoMarker m in live.Markers)
            {
                double at = live.MarkerSeconds(m);
                if (at >= start && at <= edge)
                    list.Add(new RelayTimelineMark(at, m.Source, m.Kind));
            }
            list.Sort(static (a, b) => a.Seconds.CompareTo(b.Seconds));
            return list;
        }

        /// <summary>
        /// [match events] The match events numbered from <paramref name="fromSeq"/> that a viewer may know of now (the
        /// delay has reached them, the buffer still holds them), at most <paramref name="max"/>, in timeline seconds.
        /// Returns the number of the first one appended; <paramref name="epoch"/> names the stream. Empty while the
        /// relay shows nothing yet. The same for every viewer, like the markers.
        /// </summary>
        public long TimelineEvents(long fromSeq, int max, List<RelayTimelineEvent> into, out uint epoch)
        {
            ArgumentNullException.ThrowIfNull(into);
            epoch = _buffer.EventEpoch;
            if (Live is not { } live)
                return fromSeq;
            _eventScratch.Clear();
            long start = _buffer.CopyVisibleMatchEvents(fromSeq, max, _eventScratch);
            foreach ((float time, DemoMatchEvent e) in _eventScratch)
                into.Add(new RelayTimelineEvent(Math.Max(0.0, time - live.OriginServerTime), e));
            return start;
        }

        private readonly List<(float Time, DemoMatchEvent Event)> _eventScratch = new();

        private bool Detach(Viewer v)
        {
            v.Refusal = "";
            if (v.Dvr is not null)
                return true;
            if (Live is null)
            {
                v.Refusal = "the relay is not showing the match yet (the delay has not elapsed)";
                return false;
            }
            if (DetachedCount >= MaxDvrViewers)
            {
                v.Refusal = $"this relay's DVR is full ({MaxDvrViewers} viewers); you stay live";
                return false;
            }
            DemoPlayback pb = NewPlayback();
            pb.RaiseGenerationFloor(v.Generation);
            if (!pb.AlignTo(Live.Time))
            {
                pb.Dispose();
                v.Refusal = "the relay buffer holds no keyframe to start from";
                return false;
            }
            v.Dvr = pb;
            return true;
        }

        private bool Reattach(Viewer v)
        {
            if (v.Dvr is not { } pb || Live is null)
                return false;
            int generation = Math.Max(v.Generation, pb.DiscontinuityGeneration) + 1;
            v.Packets.Add(new DemoEventPacket(Live.EncodeJumpMarker(generation, pb.Time), reliable: true));
            v.Generation = generation;
            v.Teleport = true;
            v.Dvr = null;
            pb.Dispose();
            return true;
        }

        // ---- IReplayPeerRouter -----------------------------------------------------------------------------------

        public IReplayEntitySource? PrivateSourceFor(int peerId)
            => _viewers.TryGetValue(peerId, out Viewer? v) ? v.Dvr : null;

        public void DrainPeerPackets(int peerId, List<DemoEventPacket> into)
        {
            if (!_viewers.TryGetValue(peerId, out Viewer? v) || v.Packets.Count == 0)
                return;
            into.AddRange(v.Packets);
            v.Packets.Clear();
        }

        public bool TakeTeleport(int peerId)
        {
            if (!_viewers.TryGetValue(peerId, out Viewer? v) || !v.Teleport)
                return false;
            v.Teleport = false;
            return true;
        }

        public void PeerLeft(int peerId)
        {
            if (_viewers.Remove(peerId, out Viewer? v))
                v.Dvr?.Dispose();
        }

        // ---- the shared source (IReplayEntitySource / IReplayStateSource over the live playback) -----------------

        public void CopyEntities(Dictionary<int, NetEntityState> into, float replayServerTime)
            => Live?.CopyEntities(into, replayServerTime);

        public void DrainEvents(List<DemoEventPacket> into) => Live?.DrainEvents(into);

        public bool TryGetState(DemoStateChannel channel, out byte[] block, out int version)
        {
            if (Live is { } live)
                return live.TryGetState(channel, out block, out version);
            block = Array.Empty<byte>();
            version = 0;
            return false;
        }

        public byte[]? RebasedMatchState() => Live?.RebasedMatchState();

        public bool MatchClockFrozen => Live is null || LiveHeld;

        // [T78 recorder gaps] The keyed (per-player HUD) state, the clock offset and the version identity of the
        // shared playback. A relink replaces Live, so the identity follows it and every viewer's send gate resets.

        public bool TryGetPlayerState(DemoStateChannel channel, int replayId, out byte[] block, out int version)
        {
            if (Live is { } live)
                return live.TryGetPlayerState(channel, replayId, out block, out version);
            block = Array.Empty<byte>();
            version = 0;
            return false;
        }

        public void CollectPlayerStateIds(DemoStateChannel channel, List<int> into) => Live?.CollectPlayerStateIds(channel, into);

        public double ReplayClockOffset => Live?.ReplayClockOffset ?? 0.0;

        public object StateIdentity => (object?)Live ?? this;

        public void Dispose()
        {
            foreach (Viewer v in _viewers.Values)
                v.Dvr?.Dispose();
            _viewers.Clear();
            Live?.Dispose();
            Live = null;
        }

        // ---- one viewer --------------------------------------------------------------------------------------------

        /// <summary>One viewer's <see cref="IReplayTimeline"/>: live (the shared playback, read-only) until they touch
        /// time, then their own DVR playback until they go live again.</summary>
        private sealed class Viewer : IReplayTimeline, IReplayLiveWindow
        {
            private readonly RelayViewers _owner;

            public Viewer(RelayViewers owner, int peerId)
            {
                _owner = owner;
                PeerId = peerId;
            }

            public int PeerId { get; }
            public DemoPlayback? Dvr;
            public readonly List<DemoEventPacket> Packets = new();
            public int Generation;
            public bool Teleport;
            public string Refusal = "";

            private DemoPlayback? Live => _owner.Live;

            public double Time => Dvr?.Time ?? Live?.Time ?? 0.0;

            /// <summary>The live edge is the end of every viewer's timeline: nobody sees past the delay.</summary>
            public double Duration => Live?.Duration ?? 0.0;

            public float Speed => Dvr?.Speed ?? _owner._clock.Speed;

            public bool Paused
            {
                // demo_pause toggles the viewer's own pause, never a hold imposed by the shared clock.
                get => Dvr?.Paused ?? false;
                set
                {
                    if (value)
                    {
                        if (_owner.Detach(this))
                            Dvr!.Paused = true;
                    }
                    else if (Dvr is { } pb)
                    {
                        pb.Paused = false;
                    }
                }
            }

            /// <summary>At the live edge, the end of the timeline is where the viewer already is.</summary>
            public bool EndReached => Dvr?.EndReached ?? true;

            public double TickSeconds => Live?.TickSeconds ?? 1.0 / 72.0;

            // ---- IReplayLiveWindow [T80]: what the relay holds for this viewer --------------------------------------

            public bool WindowKnown => Live is not null;

            /// <summary>The oldest retained keyframe: a seek further back lands here (DemoPlayback clamps to it).</summary>
            public double EarliestTime => Live?.MinPlayhead ?? 0.0;

            public double LiveEdge => Live?.Time ?? 0.0;

            public bool AtLiveEdge => Dvr is null;

            public double DelaySeconds => _owner._clock.EffectiveDelay(_owner._buffer.NewestServerTime);

            public int DiscontinuityGeneration => Math.Max(Generation, Dvr?.DiscontinuityGeneration ?? 0);

            // Host-side discontinuity events are for local consumers (triggers, camera scripts); a relay viewer's
            // consumers are on their own client, reached by the markers. Nothing subscribes on the relay.
            public event Action<ReplayDiscontinuity>? Discontinuity
            {
                add { }
                remove { }
            }

            public bool Seek(double seconds)
            {
                if (!double.IsFinite(seconds))
                    return false;
                if (Live is null)
                {
                    Refusal = "the relay is not showing the match yet (the delay has not elapsed)";
                    return false;
                }
                if (seconds >= Live.Time - Live.TickSeconds)
                    return Dvr is null || _owner.Reattach(this); // at or past the edge: go live
                if (!_owner.Detach(this))
                    return false;
                return Dvr!.Seek(seconds);
            }

            public bool Step(int ticks)
            {
                if (Dvr is null && ticks > 0)
                {
                    // Already at the live edge: nothing ahead to step into. Pausing is still meaningful.
                    return _owner.Detach(this) && Dvr!.Step(0);
                }
                if (!_owner.Detach(this))
                    return false;
                return Dvr!.Step(ticks);
            }

            public void SetSpeed(float speed)
            {
                if (float.IsNaN(speed))
                    return;
                if (speed == 0f)
                {
                    Paused = true;
                    return;
                }
                if (Dvr is null)
                {
                    // Live already plays at 1x, and faster than live does not exist.
                    if (speed >= 1f)
                    {
                        if (speed > 1f)
                            Refusal = "you are watching live; nothing is ahead of you to play faster";
                        return;
                    }
                    if (!_owner.Detach(this))
                        return;
                }
                Dvr!.SetSpeed(speed);
            }
        }
    }
}
