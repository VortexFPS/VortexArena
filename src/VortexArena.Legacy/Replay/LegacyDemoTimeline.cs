// [T81] Legacy .dem timeline: IReplayTimeline over a DarkPlaces recording played through its own client program.
//
// Design note (owner decision 2026-12-16; planning/specs/demo-replay-and-spectator.md §19): a .dem has no keyframes and the
// client program's state (a QuakeC VM, its entity table, the parser's entity database, cvars) is not snapshotted,
// so the ONLY way to an earlier instant is the one DarkPlaces itself uses - start the playback again and read
// forward to the target without drawing. Forward seeks read forward from where the playback is. Everything the
// program could do differently on the second pass is pinned to the recording instead of the wall clock (its random
// numbers and gettime: LegacyClientSession.DemoSeed), so a seek lands on the state linear play reaches. A snapshot
// just after signon (skipping CSQC_Init and the signon on every backward seek) is the planned follow-up; see
// LegacyDemoTimelineTests.SeekCost_IsLogged and planning/specs/demo-replay-and-spectator.md §19.5 for the cost.
using VortexArena.Legacy.Protocol;
using VortexArena.Net.Replay;

namespace VortexArena.Legacy.Replay;

/// <summary>
/// [T81] The replay time controls (<c>demo_pause/seek/speed/step/time/at</c>, the control bar, camera scripts) over
/// a legacy <c>.dem</c> playback. Owns the <see cref="LegacyClientSession"/> that plays it and REPLACES it on a
/// backward seek (<see cref="SessionStarted"/> tells the owner, which re-hooks its own handlers). Godot-free; the
/// game drives the session's frames as before and uses this object only for time control.
///
/// What differs from the native <c>.xgd</c> timeline (spec §19): no smooth rewind (a negative speed is refused and
/// the rate kept: every rewind frame would be a restart), and a backward seek costs a restart plus a read up to
/// the target. Not thread-safe: the owner's main thread only, and never from inside the session's own frame (a
/// console command typed into the session runs during its frame; the game defers those to the end of the frame).
/// </summary>
public sealed class LegacyDemoTimeline : IReplayTimeline, IDisposable
{
    /// <summary>The rate bounds, as the native timeline's (DemoPlayback.MinSpeed/MaxSpeed).</summary>
    public const float MinSpeed = 0.25f, MaxSpeed = 4f;

    private readonly Func<LegacyClientSession> _createSession;
    private readonly Func<Stream> _openDemo;
    private readonly Func<double> _clock;
    private float _speed = 1f;
    private bool _paused;
    private double _observedEnd;
    // The last playhead read while signed on: a level change (signon starts over) does not show as a jump to 0.
    private double _lastTime;
    private int _generation;
    private bool _disposed;

    /// <param name="index">The scan of the recording (<see cref="DpDemoIndex.Scan(Stream)"/>).</param>
    /// <param name="createSession">A new, unconnected session each call, with everything the owner wires into one
    /// (presentation, console, options). Called once by <see cref="Start"/> and once per backward seek.</param>
    /// <param name="openDemo">The recording, from its start, as a new stream each call (the session owns it).</param>
    /// <param name="clock">The owner's frame clock (the <c>now</c> it passes to <see cref="LegacyClientSession.BeginFrame"/>).</param>
    public LegacyDemoTimeline(DpDemoIndex index, Func<LegacyClientSession> createSession, Func<Stream> openDemo, Func<double> clock)
    {
        Index = index ?? throw new ArgumentNullException(nameof(index));
        _createSession = createSession ?? throw new ArgumentNullException(nameof(createSession));
        _openDemo = openDemo ?? throw new ArgumentNullException(nameof(openDemo));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>The scan this timeline was built from.</summary>
    public DpDemoIndex Index { get; }

    /// <summary>The session playing the recording now (null before <see cref="Start"/>).</summary>
    public LegacyClientSession? Session { get; private set; }

    /// <summary>Hold on the last frame at the end instead of ending the connection (default on: a timeline can seek
    /// back from the end). Applied to every session this timeline starts.</summary>
    public bool HoldAtEnd { get; init; } = true;

    /// <summary>Seed the client program from the recording (<see cref="LegacyClientSession.DemoSeed"/>). On by
    /// default: without it a backward seek does not reproduce the program's random choices.</summary>
    public bool Deterministic { get; init; } = true;

    /// <summary>
    /// The undo log of the cvars the recording changes (<see cref="LegacyDemoCvarJournal"/>), restored before a
    /// backward seek's new session starts so it sees the store linear play saw there. Null: cvars are left as they
    /// are (a store nothing else shares). The timeline does not dispose it.
    /// </summary>
    public LegacyDemoCvarJournal? CvarJournal { get; init; }

    /// <summary>
    /// Seconds before a seek's target played with the client program DRAWING (unseen and unheard:
    /// <see cref="LegacyClientSession.DrawUnseen"/>), one frame per recorded tick. A fast-forward reads every message
    /// but draws nothing, and what the program keeps between frames - Xonotic's zoom smoothing (a seek otherwise
    /// landed zoomed in for half a second), HUD fades, the entities it spawns to draw name tags - is only run by its
    /// frames. One second of them brings that state to where play has it, so the first frame drawn after a seek is
    /// the picture linear play draws there (LegacyDemoTimelineTests.Seek_DrawsThePictureOfLinearPlay). 0: none (a
    /// seek then reproduces exactly what linear play READ, which is what the program-memory tests compare). Costs
    /// one CSQC_UpdateView per tick of it (about 30 at the bundled recordings' tick).
    /// </summary>
    public double WarmupSeconds { get; init; } = 1.0;

    /// <summary>
    /// A new session has started playing the recording - the first one, or the replacement a backward seek made.
    /// The owner hooks its handlers onto it here. Raised after <see cref="LegacyClientSession.PlayDemo"/> and before
    /// the session has read anything.
    /// </summary>
    public event Action<LegacyClientSession>? SessionStarted;

    /// <summary>The session is about to be replaced and disposed: the owner unhooks what it hooked.</summary>
    public event Action<LegacyClientSession>? SessionEnding;

    /// <inheritdoc />
    public event Action<ReplayDiscontinuity>? Discontinuity;

    /// <summary>
    /// [T65 x T81] The level (index segment, 0 = the first) the seek under way lands in; set before a restart's new
    /// session starts, so <see cref="SessionStarted"/>'s handler can tell the presentation which earlier levels the
    /// restart only reads through. 0 for the first session and for a recording without stamped levels.
    /// </summary>
    public int RestartTargetSegment { get; private set; }

    /// <summary>What the last seek did: messages read, whether it restarted, how long it took.</summary>
    public LegacySeekReport LastSeek { get; private set; }

    /// <summary>Start the first session.</summary>
    public LegacyClientSession Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Session is not null) return Session;
        return NewSession();
    }

    // ---- IReplayTimeline -------------------------------------------------------------------------------

    /// <inheritdoc />
    public double Time
    {
        get
        {
            if (Session is not { } s || s.DemoMessages == 0) return 0;
            // Between a level's serverinfo and its signon the clock has started over and means nothing yet: the
            // playhead stays where the last level left it.
            if (s.State.Signon < DpProtocol.Signons) return _lastTime;
            // The level is the session's own count (each serverinfo), not only the index's: the index knows a level
            // by its first stamp-first message, which can come a few messages after the level's first update.
            int segment = Math.Max(Index.SegmentOfMessage(s.DemoMessages - 1), s.LevelsBegun - 1);
            if (Index.Segments.Count > 0) segment = Math.Min(segment, Index.Segments.Count - 1);
            double t = Index.ToTimeline(segment, s.Clock.Time);
            if (!double.IsFinite(t)) return _lastTime;
            if (s.DemoAtEnd || !s.DemoPlaying) _observedEnd = Math.Max(_observedEnd, t);
            return _lastTime = Math.Clamp(t, 0, Duration);
        }
    }

    /// <inheritdoc />
    public double Duration => Math.Max(Index.Duration, _observedEnd);

    /// <inheritdoc />
    public float Speed => _speed;

    /// <summary><see cref="IReplayTimeline.Paused"/>: the session's own pause (a developer script's DemoPauseAt can
    /// pause it too), kept across the session a backward seek replaces.</summary>
    public bool Paused
    {
        get => Session is { } s ? s.DemoPaused : _paused;
        set
        {
            _paused = value;
            if (Session is { } s) s.DemoPaused = value;
        }
    }

    /// <inheritdoc />
    public bool EndReached => Session is not { } s || s.DemoAtEnd || !s.DemoPlaying;

    /// <inheritdoc />
    public double TickSeconds => Index.TickSeconds;

    /// <inheritdoc />
    public int DiscontinuityGeneration => _generation;

    /// <summary>
    /// <see cref="IReplayTimeline.SetSpeed"/>. 0 pauses and keeps the rate; NaN is ignored; a NEGATIVE rate is
    /// refused (the rate and pause state are kept): a legacy recording cannot rewind smoothly, because every
    /// rewind frame would be a restart. <c>demo_seek -5</c> is the way back.
    /// </summary>
    public void SetSpeed(float speed)
    {
        if (float.IsNaN(speed) || speed < 0f) return;
        if (speed == 0f)
        {
            Paused = true;
            return;
        }
        _speed = Math.Clamp(speed, MinSpeed, MaxSpeed);
        if (Session is { } s) s.DemoSpeed = _speed;
        Paused = false;
    }

    /// <inheritdoc />
    public bool Seek(double seconds) => Seek(seconds, restart: false);

    /// <summary>
    /// [T65 x T75] <see cref="Seek(double)"/>, and with <paramref name="restart"/> a seek that starts the recording
    /// again even when the target lies ahead: the state at the target is then a function of the recording alone,
    /// not of what this playback did before (how many frames it ran while a level loaded). A video capture seeks
    /// this way.
    /// </summary>
    public bool Seek(double seconds, bool restart)
    {
        if (!double.IsFinite(seconds) || Session is null) return false;
        double from = Time;
        double target = Math.Clamp(seconds, 0, Duration);
        if (!MoveTo(target, quiet: true, forceRestart: restart)) return false;
        Raise(ReplayDiscontinuityKind.Seek, from);
        return true;
    }

    /// <summary>
    /// <see cref="IReplayTimeline.Step"/>: pause, then move <paramref name="ticks"/> recorded frames. A forward step
    /// goes by the session's own parse (<see cref="LegacyClientSession.StepDemoFrame"/>: every frame the recording
    /// holds, also one whose stamp the index could not see) and plays its frames through with their sounds and
    /// effects, like forward play. A backward step goes to the frame the index puts <paramref name="ticks"/> before
    /// the one nearest the playhead (<see cref="DpDemoIndex.StepFrom"/>), restarts, and is a
    /// <see cref="ReplayDiscontinuityKind.Step"/> discontinuity.
    /// </summary>
    public bool Step(int ticks)
    {
        Paused = true;
        if (ticks == 0 || Session is not { } session) return false;
        double from = Time;
        if (ticks > 0)
        {
            long began = System.Diagnostics.Stopwatch.GetTimestamp(); // capture-audit: the seek report's duration, a log line only
            int before = session.DemoMessages, stepped = 0;
            while (stepped < ticks && session.StepDemoFrame()) stepped++;
            session.DemoPaused = true;
            session.ResumeFrameClock(_clock());
            // capture-audit: the step's duration for the seek report (logged), never the playhead
            LastSeek = new LegacySeekReport(Time, false, session.DemoMessages - before, System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalSeconds);
            return stepped > 0;
        }
        double target = Index.StepFrom(from, ticks);
        if (target >= from || !MoveTo(target, quiet: true)) return false;
        Raise(ReplayDiscontinuityKind.Step, from);
        return true;
    }

    // ---- headless drive (tests, tools) -----------------------------------------------------------------

    /// <summary>
    /// One headless frame: what the game's frame does with the session, minus the window - the clock (read from the
    /// owner's clock, so the frame lasts as long as that clock moved since the last one), the recording's messages
    /// whose time has come, and (with <paramref name="draw"/>) one CSQC_UpdateView told <paramref name="frameTime"/>.
    /// </summary>
    public void Advance(bool draw = false, double frameTime = 0)
    {
        if (Session is not { } s) return;
        s.BeginFrame(_clock());
        s.ReadDemo();
        if (draw) s.Draw(frameTime);
    }

    /// <summary>
    /// [T65 x T75] Play forward to the timeline instant <paramref name="seconds"/>, landing on it exactly, with the
    /// recording's sounds and effects (not quiet): what a video capture's fixed step does instead of the frame clock.
    /// The messages read are the ones linear play reads by then (<see cref="LegacyClientSession.FastForwardDemo"/>
    /// reads up to the first message stamped past the target and puts the clock on it), so a render reads the same
    /// recording on the same frames every time whatever the machine's speed. No-op at or before the playhead, at the
    /// end, or with nothing playing. The frame clock is resumed afterwards, so the next frame does not count the
    /// time spent here.
    /// </summary>
    public void AdvanceTo(double seconds)
    {
        if (Session is not { } s || !double.IsFinite(seconds) || EndReached) return;
        double target = Math.Min(seconds, Duration);
        if (target <= Time + 1e-9) return;
        double serverTime = Index.ToServerTime(target, out int segment);
        int through = Index.Segments.Count > 0 ? Index.Segments[segment].FirstMessage : 0;
        s.FastForwardDemo(serverTime, through, quiet: false);
        s.ResumeFrameClock(_clock());
    }

    // ---- the machinery ---------------------------------------------------------------------------------

    // Put the playback on timeline instant `target`: read forward from here, or restart first when it lies behind.
    private bool MoveTo(double target, bool quiet, bool forceRestart = false)
    {
        long began = System.Diagnostics.Stopwatch.GetTimestamp(); // capture-audit: the seek report's duration, a log line only
        double now = Time;
        _paused = Paused;
        bool restart = forceRestart || Session is not { } current || !current.DemoPlaying || target < now - 1e-6
            || current.State.Signon < DpProtocol.Signons && target < now;
        double serverTime = Index.ToServerTime(target, out int segment);
        // [T65 x T81] Read by SessionStarted's handler: a restarted recording begins its earlier levels again, and the
        // presentation lets those pass through rather than load them (LegacyRestartWorldKeeper).
        RestartTargetSegment = Index.Segments.Count > 0 ? segment : 0;
        if (restart) NewSession();
        LegacyClientSession s = Session!;
        int through = Index.Segments.Count > 0 ? Index.Segments[segment].FirstMessage : 0;
        int read = 0;
        double tick = Index.TickSeconds > 0 ? Index.TickSeconds : 1.0 / 30;
        if (quiet && WarmupSeconds > 0)
        {
            // The warm-up: read up to its start, then on to the target a tick at a time with the program drawing.
            // A forward seek shorter than the warm-up draws only the span it skips.
            double warmFrom = serverTime - WarmupSeconds;
            if (Index.Segments.Count > 0) warmFrom = Math.Max(warmFrom, Index.Segments[segment].StartServerTime);
            if (!restart && s.LevelsBegun - 1 >= segment && s.State.Signon >= DpProtocol.Signons) warmFrom = Math.Max(warmFrom, s.Clock.Time);
            read += s.FastForwardDemo(warmFrom, through, quiet: true);
            for (double t = warmFrom + tick; t < serverTime - 1e-9 && s.DemoPlaying && !s.DemoAtEnd; t += tick)
            {
                read += s.FastForwardDemo(t, through, quiet: true);
                s.DrawUnseen(tick);
            }
        }
        read += s.FastForwardDemo(serverTime, through, quiet);
        s.DemoPaused = _paused;
        s.ResumeFrameClock(_clock());
        // capture-audit: the seek's duration for the seek report (logged), never the playhead
        LastSeek = new LegacySeekReport(target, restart, read, System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalSeconds);
        return true;
    }

    private LegacyClientSession NewSession()
    {
        if (Session is { } old)
        {
            SessionEnding?.Invoke(old);
            // Disposed BEFORE the next is made: both run on one console interpreter, and the old one's command
            // registrations must be released before the new one registers its own.
            if (CvarJournal is { } journal) journal.AttributeAllToRecording = true;
            try { old.Dispose(); }
            finally { if (CvarJournal is { } journal2) journal2.AttributeAllToRecording = false; }
            Session = null;
            // The cvars the recording changed go back to what they were before it did: the new session starts on the
            // store linear play started on.
            CvarJournal?.Track(null);
            CvarJournal?.Restore();
        }
        _lastTime = 0;
        LegacyClientSession s = _createSession();
        s.HoldDemoAtEnd = HoldAtEnd;
        s.DemoSpeed = _speed;
        if (Deterministic) s.DemoSeed = Index.Seed;
        s.PlayDemo(_openDemo(), _clock());
        s.DemoPaused = _paused;
        Session = s;
        CvarJournal?.Track(s);
        SessionStarted?.Invoke(s);
        return s;
    }

    private void Raise(ReplayDiscontinuityKind kind, double from)
    {
        _generation++;
        Discontinuity?.Invoke(new ReplayDiscontinuity(kind, _generation, from, Time));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (Session is { } s)
        {
            SessionEnding?.Invoke(s);
            s.Dispose();
            Session = null;
        }
    }
}

/// <summary>[T81] One seek: where to, whether the playback was restarted for it, how many recorded messages were
/// read to get there, and how long that took (seconds of the caller's thread).</summary>
public readonly record struct LegacySeekReport(double Target, bool Restarted, int MessagesRead, double Seconds);
