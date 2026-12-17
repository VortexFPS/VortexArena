using VortexArena.Net.Demo;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] The replay as the capture drives it: the few playhead operations the drive needs. A seam so the drive
/// plan is tested against a fake, and so the relay DVR or the legacy <c>.dem</c> timeline could be captured later
/// by adapting them here.
/// </summary>
public interface ICaptureTimeline
{
    double Time { get; }
    double Duration { get; }
    bool Paused { get; set; }
    bool Seek(double seconds);
    void SetSpeed(float speed);

    /// <summary>Play forward to the absolute playhead <paramref name="seconds"/>, landing on it exactly and whatever
    /// the playback rate is (crossed events fire). No-op for a target at or before the playhead.</summary>
    void AdvanceTo(double seconds);
}

/// <summary>[T65] <see cref="ICaptureTimeline"/> over the native replay's <see cref="DemoPlayback"/>.</summary>
public sealed class DemoCaptureTimeline : ICaptureTimeline
{
    private readonly DemoPlayback _playback;

    public DemoCaptureTimeline(DemoPlayback playback) => _playback = playback;

    public double Time => _playback.Time;
    public double Duration => _playback.Duration;
    public bool Paused { get => _playback.Paused; set => _playback.Paused = value; }
    public bool Seek(double seconds) => _playback.Seek(seconds);
    public void SetSpeed(float speed) => _playback.SetSpeed(speed);
    public void AdvanceTo(double seconds) => _playback.AdvanceTo(seconds);
}

public enum CapturePhase
{
    /// <summary>The replay is still loading; the playhead is held paused.</summary>
    WaitingForReplay,
    /// <summary>Ready; rendering warm-up frames (asset streaming, shaders, the loading curtain), still paused.</summary>
    Warmup,
    /// <summary>Seeked to the pre-roll start; held paused while the seek's marker and snapshot reach the viewer.</summary>
    Settle,
    /// <summary>Playing at exact frame steps; these frames are rendered but trimmed from the clip.</summary>
    Preroll,
    /// <summary>Playing at exact frame steps; these frames ARE the clip.</summary>
    Window,
    /// <summary>Held after the last clip frame for a couple of frames, then quit (finalizes the movie).</summary>
    Tail,
    Done,
    Failed,
}

/// <summary>
/// [T65] The render child's per-frame drive (video-capture.md §3a/§3b), Godot-free. Called exactly once per host
/// frame from the replay drive (where the old code advanced the playhead by the frame's real delta), it owns the
/// playhead for the whole capture:
/// <list type="number">
///   <item>hold paused until the replay is ready, then for <see cref="CaptureSettings.WarmupFrames"/> more;</item>
///   <item>seek to <c>start − preroll</c> on a frame aligned to the tick phase (<see cref="FixedStepClock.TickPhasePeriod"/>),
///   before any clip frame, so the seek's transient clear and rebuild (spec §7) settle off camera;</item>
///   <item>hold for a whole number of tick-phase periods, then play the pre-roll and the window by exact frame
///   steps (<see cref="FixedStepClock"/>, speed 1), and hold a short tail before asking to quit.</item>
/// </list>
/// Frame <c>n</c> of the window shows demo time <c>start + n/fps</c>. Nothing here reads a wall clock.
/// </summary>
public sealed class CaptureDrivePlan
{
    /// <summary>Frames held after the last window frame before the quit: the trim calibrates the movie's frame
    /// numbering from the quit frame, so the clip's own frames are never the last ones written.</summary>
    public const int TailFrames = 2;

    private readonly CaptureTimeRange _window;
    private readonly int _fps;
    private readonly int _warmup;
    private readonly int _period;
    private readonly int _settleFrames;
    private readonly int _prerollFrames;
    private readonly FixedStepClock _clock;
    private long _driveFrame = -1;
    private int _counter;
    private long _playFrame;

    public CaptureDrivePlan(CaptureTimeRange window, int fps, int warmupFrames, double prerollSeconds, double tickSeconds)
    {
        if (!(window.End > window.Start) || window.Start < 0)
            throw new ArgumentException("empty capture window", nameof(window));
        _window = window;
        _fps = fps;
        _warmup = Math.Max(0, warmupFrames);
        _period = FixedStepClock.TickPhasePeriod(fps, tickSeconds);
        // About a quarter second (at least 8 frames) for the seek marker, the Teleported snapshot and the camera's
        // cut to reach the viewer, rounded up to whole tick-phase periods so play starts on the same phase.
        int settle = Math.Max(8, fps / 4);
        _settleFrames = (settle + _period - 1) / _period * _period;
        _prerollFrames = FixedStepClock.PrerollFrames(window.Start, prerollSeconds, fps);
        // Anchored at the clip start, not at the pre-roll start: window frame n is then start + n/fps to the bit,
        // whatever the pre-roll (origin + (P + n)/fps would differ from it in the last place).
        _clock = new FixedStepClock(window.Start, fps);
        WindowFrames = FixedStepClock.FramesIn(window.Length, fps);
    }

    public CapturePhase Phase { get; private set; } = CapturePhase.WaitingForReplay;

    /// <summary>Frames the clip holds.</summary>
    public int WindowFrames { get; }

    public int PrerollFrameCount => _prerollFrames;
    public int SettleFrames => _settleFrames;
    public int PhasePeriod => _period;

    /// <summary>Where the pre-roll starts (the seek target).</summary>
    public double SeekTarget => _clock.TimeAt(-_prerollFrames);

    /// <summary>The window frame this step rendered (0-based), or −1 when this frame is not part of the clip.</summary>
    public int WindowIndex { get; private set; } = -1;

    /// <summary>True on the one step that performed the seek: the host seeds its client-side random generators
    /// there, so effects spawned from then on draw the same numbers in every run.</summary>
    public bool SeekedThisStep { get; private set; }

    /// <summary>True on the step after which the host must quit the tree (that finalizes the movie file).</summary>
    public bool QuitThisStep { get; private set; }

    public string? Error { get; private set; }

    /// <summary>The playhead this step set, for the log and the result file.</summary>
    public double TargetTime { get; private set; }

    /// <summary>
    /// One host frame. <paramref name="replayReady"/>: the viewer is connected, has its first snapshot and the
    /// loading curtain is gone. Call exactly once per frame, before the replay server's tick.
    /// </summary>
    public void Step(ICaptureTimeline timeline, bool replayReady)
    {
        _driveFrame++;
        WindowIndex = -1;
        SeekedThisStep = false;
        QuitThisStep = false;

        switch (Phase)
        {
            case CapturePhase.WaitingForReplay:
                Hold(timeline);
                if (replayReady)
                {
                    Phase = CapturePhase.Warmup;
                    _counter = 0;
                }
                break;

            case CapturePhase.Warmup:
                Hold(timeline);
                _counter++;
                if (_counter >= _warmup && _driveFrame % _period == 0)
                {
                    timeline.SetSpeed(1f);
                    timeline.Paused = true;
                    if (!timeline.Seek(SeekTarget))
                    {
                        Fail($"the replay could not seek to {SeekTarget:0.###}s (no keyframe)");
                        break;
                    }
                    SeekedThisStep = true;
                    TargetTime = SeekTarget;
                    Phase = CapturePhase.Settle;
                    _counter = 0;
                }
                break;

            case CapturePhase.Settle:
                Hold(timeline);
                if (++_counter >= _settleFrames)
                {
                    Phase = CapturePhase.Preroll;
                    _playFrame = 0;
                    PlayFrame(timeline);
                }
                break;

            case CapturePhase.Preroll:
            case CapturePhase.Window:
                _playFrame++;
                PlayFrame(timeline);
                break;

            case CapturePhase.Tail:
                Hold(timeline);
                if (++_counter >= TailFrames)
                {
                    Phase = CapturePhase.Done;
                    QuitThisStep = true;
                }
                break;

            case CapturePhase.Done:
            case CapturePhase.Failed:
                Hold(timeline);
                break;
        }
    }

    /// <summary>Stop the capture with an error (the host also uses it for its own failures, e.g. a ready timeout).</summary>
    public void Fail(string error)
    {
        Error = error;
        Phase = CapturePhase.Failed;
        QuitThisStep = true;
    }

    private static void Hold(ICaptureTimeline timeline)
    {
        if (!timeline.Paused)
            timeline.Paused = true;
    }

    /// <summary>How far past this frame's target the playhead may be before the plan concludes that something else
    /// moved it (a stray seek): far below one frame, far above rounding.</summary>
    private const double PlayheadSlack = 1e-6;

    // Play frame _playFrame of the pre-roll + window run: playhead = start + n/fps exactly (an absolute target, so
    // it lands on the product instead of accumulating 1/fps, and a stray demo_speed cannot scale it).
    private void PlayFrame(ICaptureTimeline timeline)
    {
        long n = _playFrame - _prerollFrames;
        if (n >= WindowFrames)
        {
            Phase = CapturePhase.Tail;
            _counter = 0;
            Hold(timeline);
            return;
        }

        double target = _clock.TimeAt(n); // n < 0 in the pre-roll: start − k/fps
        TargetTime = target;
        // The render child refuses the playhead commands, but should anything still move the playhead past where
        // the plan put it, the clip is no longer the asked one: fail rather than write it.
        if (timeline.Time > target + PlayheadSlack)
        {
            Fail($"the playhead moved outside the capture's control ({timeline.Time:0.######}s, expected {target:0.######}s)");
            return;
        }
        timeline.Paused = false;
        timeline.AdvanceTo(target);
        if (n >= 0)
        {
            Phase = CapturePhase.Window;
            WindowIndex = (int)n;
        }
        else
        {
            Phase = CapturePhase.Preroll;
        }
    }
}
