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
    /// <summary>[T65] Playing the pre-roll and the clip once, uncaptured (every frame is trimmed), so whatever the clip
    /// loads, streams or compiles is loaded before the real seek. Back to <see cref="Warmup"/> after it.</summary>
    Rehearsal,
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
    private readonly long _seekNotBefore;
    private long _driveFrame = -1;
    private long _seekDriveFrame = -1;
    private int _counter;
    private long _playFrame;
    private readonly bool _rehearse;
    private long _rehearsalFrame;

    /// <summary>
    /// [T65] Seconds of drive frames before which the capture never seeks, when pinned (<see cref="PinnedSeekFrame"/>):
    /// room for the map load, the first snapshot and the warm-up on any reasonable machine.
    /// </summary>
    public const int PinnedSeekSeconds = 30;

    /// <summary>
    /// [T65] The drive frame a capture seeks on when the replay was ready in time: <see cref="PinnedSeekSeconds"/> of
    /// frames, rounded up to whole tick-phase periods. Pinning the seek to an ABSOLUTE frame, rather than to "the
    /// warm-up after the replay became ready", is what makes the replay world's clock (it ticks from the first drive
    /// frame at the fixed delta) and the server's float tick accumulator identical at the seek in every render:
    /// world-clock visuals (item spin and bob, waypoint sprites, light styles keyed to world time) and the frames
    /// the server ticks on then repeat too. Independent of the warm-up on purpose, so a different
    /// <c>--capture-warmup</c> renders the same clip.
    /// </summary>
    /// <param name="extraFrames">[T65] Frames the plan spends before the seek on top of the usual allowance: the
    /// rehearsal (<see cref="RehearsalFrames"/>) when there is one.</param>
    public static int PinnedSeekFrame(int fps, double tickSeconds, long extraFrames = 0)
    {
        int period = FixedStepClock.TickPhasePeriod(fps, tickSeconds);
        long frames = (long)PinnedSeekSeconds * fps + Math.Max(0, extraFrames);
        return (int)Math.Min(int.MaxValue, (frames + period - 1) / period * period);
    }

    /// <summary>
    /// [T65] Drive frames a rehearsal takes (<see cref="CapturePhase.Rehearsal"/>): its seek frame, the pre-roll
    /// and the clip at one frame each, and the frame that ends it.
    /// </summary>
    public static long RehearsalFrames(CaptureTimeRange window, int fps, double prerollSeconds)
        => 2L + FixedStepClock.PrerollFrames(window.Start, prerollSeconds, fps) + FixedStepClock.FramesIn(window.Length, fps);

    /// <param name="seekNotBeforeFrame">[T65] The earliest drive frame the seek may happen on (0: as soon as the
    /// warm-up allows). The render child passes <see cref="PinnedSeekFrame"/>.</param>
    /// <param name="rehearse">[T65] Play the pre-roll and the clip once, uncaptured, before the real seek
    /// (<see cref="CapturePhase.Rehearsal"/>): every model, sound, texture and shader pipeline the clip shows is then
    /// loaded and compiled before its first captured frame, instead of whenever the disk and the driver finish.
    /// About doubles the render time of a clip.</param>
    public CaptureDrivePlan(CaptureTimeRange window, int fps, int warmupFrames, double prerollSeconds, double tickSeconds,
        int seekNotBeforeFrame = 0, bool rehearse = false)
    {
        _rehearse = rehearse;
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
        _seekNotBefore = Math.Max(0, seekNotBeforeFrame);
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

    /// <summary>[T65] Where the presentation clock stands at the seek: above anything the frames before it reach (the
    /// ready and asset watchdogs end those within minutes), so the clock only moves forward across the seek and a
    /// timestamp taken before it (a sound's antispam time, a panel's last flash) is long expired after it in every
    /// run alike. Small enough that the float clocks visual code keeps still resolve a millisecond.</summary>
    public const double PresentationClockAtSeek = 10_000.0;

    /// <summary>[T65] How long the warm-up waits for the asset queues to drain (in seconds of frames) before it seeks
    /// anyway and says so (<see cref="AssetsUnsettledAtSeek"/>): a queue that never drains must not hang a capture.</summary>
    public const int MaxAssetWaitSeconds = 120;

    /// <summary>
    /// [T65] The capture's presentation clock in seconds (<c>PresentationDeterminism</c> installs it): what visual
    /// code reads instead of the wall clock while capturing (light styles, HUD fades, damage numbers, antispam
    /// windows). Before the seek it counts drive frames from 0; from the seek on it is
    /// <see cref="PresentationClockAtSeek"/> + frames since the seek / fps, a product of the frame number (never a
    /// running sum), so frame n after the seek reads the same instant in every run whatever happened before it.
    /// </summary>
    public double PresentationSeconds => _seekDriveFrame < 0
        ? Math.Max(0, _driveFrame) / (double)_fps
        : PresentationClockAtSeek + (_driveFrame - _seekDriveFrame) / (double)_fps;

    /// <summary>[T65] The drive frame the seek happened on (−1 before it).</summary>
    public long SeekDriveFrame => _seekDriveFrame;

    /// <summary>[T65] True once the rehearsal (if asked for) has played through.</summary>
    public bool Rehearsed { get; private set; }

    /// <summary>[T65] True on the step that started the rehearsal with its own seek.</summary>
    public bool RehearsalStartedThisStep { get; private set; }

    /// <summary>[T65 x T75] True on the step the rehearsal ended on (back to <see cref="CapturePhase.Warmup"/>): a host
    /// whose rehearsal can leave the replay somewhere the clip does not start (a <c>.dem</c> that changes level inside
    /// the window) puts it back on the clip's start here, before the warm-up waits for the assets again.</summary>
    public bool RehearsalEndedThisStep { get; private set; }

    /// <summary>
    /// [T65] Seconds for the surface shaders' clock under capture (Godot's <c>TIME</c> and DarkPlaces' <c>dp_time</c>
    /// are replaced by it, see CaptureShaderTime): drive frames / fps before the seek, frames since the seek / fps
    /// from it on. Like <see cref="PresentationSeconds"/> a product of the frame number, but small, so float32
    /// shader arithmetic keeps its precision (the presentation clock is 10 000 s at the seek).
    /// </summary>
    public double ShaderSeconds => _seekDriveFrame < 0
        ? Math.Max(0, _driveFrame) / (double)_fps
        : (_driveFrame - _seekDriveFrame) / (double)_fps;

    /// <summary>[T65] True when a pinned seek (<see cref="PinnedSeekFrame"/>) could not happen on its frame because the
    /// replay, its warm-up or the asset queues took longer: the clip is still exact on the playhead, but the replay
    /// world's clock at the seek, and with it world-clock visuals, may differ from another render. Logged by the host.</summary>
    public bool SeekLate { get; private set; }

    /// <summary>[T65] True when the warm-up gave up waiting for the asset queues (<see cref="MaxAssetWaitSeconds"/>):
    /// the capture still runs, but an asset may land on a different frame in another run. Logged by the host.</summary>
    public bool AssetsUnsettledAtSeek { get; private set; }

    /// <summary>
    /// One host frame. <paramref name="replayReady"/>: the viewer is connected, has its first snapshot and the
    /// loading curtain is gone. <paramref name="assetsSettled"/>: no asset is streaming or queued for warming (an
    /// asset landing mid-clip lands on a frame that depends on disk and CPU speed), so the seek waits for it after
    /// the warm-up frames, up to <see cref="MaxAssetWaitSeconds"/>. Call exactly once per frame, before the replay
    /// server's tick.
    /// </summary>
    public void Step(ICaptureTimeline timeline, bool replayReady, bool assetsSettled = true)
    {
        _driveFrame++;
        WindowIndex = -1;
        SeekedThisStep = false;
        RehearsalStartedThisStep = false;
        RehearsalEndedThisStep = false;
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
                bool waitedTooLong = _counter >= _warmup + (long)MaxAssetWaitSeconds * _fps;
                if (_rehearse && !Rehearsed && _counter >= _warmup && (assetsSettled || waitedTooLong))
                {
                    // [T65] The rehearsal: what is already queued has settled; now play the clip once so whatever
                    // it needs gets asked for, then come back here and wait for THAT to settle before the real seek.
                    timeline.SetSpeed(1f);
                    timeline.Paused = true;
                    if (!timeline.Seek(SeekTarget))
                    {
                        Fail($"the replay could not seek to {SeekTarget:0.###}s (no keyframe)");
                        break;
                    }
                    RehearsalStartedThisStep = true;
                    Phase = CapturePhase.Rehearsal;
                    _rehearsalFrame = 0;
                    break;
                }
                if (_counter >= _warmup && (assetsSettled || waitedTooLong) && _driveFrame >= _seekNotBefore
                    && _driveFrame % _period == 0)
                {
                    AssetsUnsettledAtSeek = !assetsSettled;
                    SeekLate = _seekNotBefore > 0 && _driveFrame > _seekNotBefore;
                    timeline.SetSpeed(1f);
                    timeline.Paused = true;
                    if (!timeline.Seek(SeekTarget))
                    {
                        Fail($"the replay could not seek to {SeekTarget:0.###}s (no keyframe)");
                        break;
                    }
                    SeekedThisStep = true;
                    _seekDriveFrame = _driveFrame;
                    TargetTime = SeekTarget;
                    Phase = CapturePhase.Settle;
                    _counter = 0;
                }
                break;

            case CapturePhase.Rehearsal:
            {
                long n = _rehearsalFrame++ - _prerollFrames;
                if (n >= WindowFrames)
                {
                    Hold(timeline);
                    Rehearsed = true;
                    RehearsalEndedThisStep = true;
                    Phase = CapturePhase.Warmup; // the warm-up count is already met: wait for the pin and the assets
                    break;
                }
                timeline.Paused = false;
                timeline.AdvanceTo(_clock.TimeAt(n));
                break;
            }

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
