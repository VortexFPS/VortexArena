using System;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Presentation;
using VortexArena.Net.Capture;

namespace VortexArena.Game;

/// <summary>
/// [T65] The render child's side of video capture (planning/specs/video-capture.md §3a/§3b), the multi-frame
/// sibling of <see cref="ScreenshotHook"/>. <see cref="Main"/> attaches it when the process was launched by the
/// capture runner with <c>--capture-job &lt;file&gt; --write-movie &lt;raw.avi&gt; --fixed-fps N</c>.
///
/// The work is split three ways on purpose:
/// <list type="bullet">
///   <item>Godot's Movie Maker (switched on by the launch flags) gives every frame the same fixed delta and writes
///   every drawn frame plus exactly one frame's worth of audio. That is the deterministic clock and the A/V sync.</item>
///   <item>The replay drive (<c>NetGame.Capture.cs</c>) steps a <see cref="CaptureDrivePlan"/> once per frame in place
///   of the wall-clock playhead advance: exact frame steps, seek before the clip, quit after it.</item>
///   <item>This node owns the process-level parts: it refuses to run without Movie Maker, turns vsync off (only a
///   wall-clock cost under Movie Maker, never a content change; the runner's <c>--cvar</c> pins keep the config
///   from turning it back on), writes the result file the runner reads, quits, and fails the run when the replay
///   never becomes ready or stops driving the capture (<see cref="CaptureWatchdog"/>: the only wall clock in the
///   capture, and it only decides failure, never what a frame shows).</item>
/// </list>
/// </summary>
public partial class VideoCaptureHook : Node
{
    /// <summary>Profiler scope of this node's per-frame work (registered in FrameProfiler.TopLevelNodeScopes).</summary>
    public const string ProfScope = "capture";

    /// <summary>True in a render child: read by NetGame (single-threaded server, the capture drive, no replay UI, the
    /// playhead commands and <c>capture run</c> refused) and by the debug overlays that default on in debug builds
    /// (showfps, showposition, the frame profiler graph: their numbers are wall-clock and would differ per render).
    /// Config saving is off by the <c>--capture-job</c> flag itself (MenuState.ConfigSaveSuppressedBy).</summary>
    public static bool Active { get; private set; }

    /// <summary>The clip this child renders.</summary>
    public static CaptureRenderJob? Job { get; private set; }

    private static long s_windowStartFrame = -1;
    private static bool s_finished;

    /// <summary>The environment variable that keeps ENet over UDP in a render child (a fallback should the in-process
    /// link misbehave on some platform; the capture is then not guaranteed bit-identical).</summary>
    public const string UdpEnvVar = "VORTEX_CAPTURE_UDP";

    /// <summary>
    /// Called by Main before the Shell boots, so every consumer sees <see cref="Active"/> from the start. Also turns
    /// on the process-wide determinism switches before anything they govern exists (video-capture.md §11.7): the
    /// presentation clock and asset pacing (<see cref="PresentationDeterminism"/>; the clock reads the drive plan's
    /// <see cref="CaptureDrivePlan.PresentationSeconds"/>, published by <see cref="AfterStep"/>), and the in-process
    /// transport for the replay host and its viewer (<see cref="Net.NetTransport.InProcessOnly"/>).
    /// </summary>
    public static void Configure(CaptureRenderJob job)
    {
        Job = job;
        Active = true;
        s_windowStartFrame = -1;
        s_finished = false;
        s_replayReady = false;
        s_lastStepMsec = 0;
        s_presentationSeconds = 0;
        s_shaderSeconds = 0;
        // [T65] The surface shaders' clock (CaptureShaderTime): every generated shader created from here on reads this
        // global in place of TIME, so it must exist before the first one compiles. Main registers it at boot already
        // (EnsureShaderClockRegistered, beside WorldTint); this call is the guarantee for any other entry point, and it
        // comes BEFORE determinism is switched on, so no rewritten shader can ever compile against a missing global.
        EnsureShaderClockRegistered();
        PresentationDeterminism.Enable(static () => s_presentationSeconds);
        Net.NetTransport.InProcessOnly = System.Environment.GetEnvironmentVariable(UdpEnvVar) is not ("1" or "true");
    }

    private static bool s_shaderClockRegistered;

    /// <summary>
    /// [T65] Register the capture's shader-clock global (<see cref="CaptureShaderTime.Uniform"/>) and tell
    /// <see cref="CaptureShaderTime"/> it exists (its <c>Apply</c> rewrites only after that). Main calls this at boot,
    /// right after the other global shader parameters and before any scene, map or shader exists, in every process:
    /// one float global nobody reads outside a capture. Idempotent.
    /// </summary>
    public static void EnsureShaderClockRegistered()
    {
        if (s_shaderClockRegistered)
            return;
        s_shaderClockRegistered = true;
        RenderingServer.GlobalShaderParameterAdd(CaptureShaderTime.Uniform, RenderingServer.GlobalShaderParameterType.Float, 0f);
        CaptureShaderTime.MarkUniformRegistered();
    }

    // [T65] The capture's presentation clock, as the drive plan last stepped it (main thread only).
    private static double s_presentationSeconds;

    // [T65] The capture's shader clock (CaptureDrivePlan.ShaderSeconds), as last stepped (main thread only).
    private static double s_shaderSeconds;

    /// <summary>[T65] The surface shaders' clock in a render child: what the generated shaders read in place of
    /// <c>TIME</c> and what <c>dp_time</c> follows (NativeColour.Frame). 0 until the drive steps.</summary>
    public static double ShaderSeconds => s_shaderSeconds;

    // AudioServer mixes blocks of 512 stereo frames. MovieWriter consumes an integer number of
    // samples per picture and keeps the unconsumed end of the block across process frames.
    internal static bool AtAudioBoundary()
        => Godot.Engine.GetProcessFrames() % (ulong)FixedStepClock.AudioPhasePeriod(
            Job!.Fps, (int)AudioServer.GetMixRate()) == 0;

    private ulong _nextHeartbeatMsec;
    private static CapturePhase s_lastPhase = CapturePhase.WaitingForReplay;
    private static int s_lastWindowIndex = -1;

    private static bool s_replayReady;
    private static ulong s_lastStepMsec;

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
        if (Job is null)
        {
            GD.PrintErr("[capture] no render job; nothing to capture.");
            GetTree().Quit(2);
            return;
        }
        // Movie Maker is a launch-time switch. Without it nothing is recorded, and a run that "succeeds" with no
        // movie would be the worst outcome, so refuse loudly.
        if (string.IsNullOrEmpty(Godot.Engine.GetWriteMoviePath()))
        {
            Finish(GetTree(), false, "the render child was started without --write-movie (Movie Maker is off)", -1);
            return;
        }
        Client.DeterministicParticles.Install(GetTree()); // [T65] seed the particle nodes no code seeds itself
        Client.DeterministicShaders.Install(GetTree());   // [T65] scene/file shaders read the capture clock too
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
        Godot.Engine.MaxFps = 0;
        Log.Info($"[capture] rendering {Job.Demo} {Job.Start:0.###}-{Job.End:0.###}s at {Job.Fps} fps, view {Job.View} "
                 + $"-> {Godot.Engine.GetWriteMoviePath()} (replay link: "
                 + (Net.NetTransport.InProcessOnly ? "in-process" : $"UDP, {UdpEnvVar} set: frames may differ between renders") + ")");
    }

    public override void _Process(double delta)
    {
        using var _ = Prof.Sample(ProfScope);
        if (s_finished || Job is null)
            return;
        // Real seconds: under Movie Maker the delta is the fixed step, not time, so a replay that never becomes ready
        // or a drive that stops being called would otherwise spin frames (and fill the disk) forever.
        ulong now = Time.GetTicksMsec(); // capture-audit: capture watchdog and heartbeat: log lines and a give-up deadline, never a frame
        // [T65] The heartbeat the runner's silence watchdog listens for (CaptureWatchdog.SilenceLimitSeconds): a main
        // loop that stops running stops printing, and the runner stops this child within minutes. Wall clock on
        // purpose; it only writes a log line, never anything a frame shows.
        if (now >= _nextHeartbeatMsec)
        {
            if (_nextHeartbeatMsec != 0)
                Log.Info($"[capture] alive: {s_lastPhase}"
                         + (s_lastWindowIndex >= 0 ? $" (clip frame {s_lastWindowIndex})" : "")
                         + $", process frame {Godot.Engine.GetProcessFrames()}");
            _nextHeartbeatMsec = now + (ulong)(CaptureWatchdog.HeartbeatSeconds * 1000);
        }
        double? lastStep = s_lastStepMsec == 0 ? null : (s_lastStepMsec - _startTicks) / 1000.0;
        if (CaptureWatchdog.Check((now - _startTicks) / 1000.0, s_replayReady, lastStep) is { } error)
            Finish(GetTree(), false, error, (long)Godot.Engine.GetProcessFrames());
    }

    private readonly ulong _startTicks = Time.GetTicksMsec(); // capture-audit: capture watchdog start time

    /// <summary>
    /// After the plan stepped this frame (same frame, same _Process as the replay drive): remember the process frame
    /// of the first clip frame, log progress, and on the plan's last step write the result and quit. Quitting here,
    /// inside the frame the plan decided on, is what makes the quit frame the movie's last frame — the anchor the
    /// runner calibrates the trim from (<see cref="CaptureTrim.Locate"/>).
    /// </summary>
    public static void AfterStep(CaptureDrivePlan plan, SceneTree tree)
    {
        if (s_finished || Job is null)
            return;
        s_presentationSeconds = plan.PresentationSeconds;
        s_shaderSeconds = plan.ShaderSeconds;
        RenderingServer.GlobalShaderParameterSet(CaptureShaderTime.Uniform, CaptureShaderTime.Publish(s_shaderSeconds));
        s_lastPhase = plan.Phase;
        s_lastWindowIndex = plan.WindowIndex;
        // The ready watchdog ends when the plan leaves WaitingForReplay; from then on every phase is a bounded
        // number of steps, and the stall watchdog only checks that steps keep coming.
        if (plan.Phase != CapturePhase.WaitingForReplay)
        {
            s_replayReady = true;
            s_lastStepMsec = Math.Max(1UL, Time.GetTicksMsec()); // capture-audit: capture watchdog: last drive step time
        }
        ulong frame = Godot.Engine.GetProcessFrames();
        if (plan.WindowIndex == 0)
        {
            s_windowStartFrame = (long)frame;
            Log.Info($"[capture] clip starts (seeked to {plan.SeekTarget:0.###}s, {plan.PrerollFrameCount} pre-roll frames, "
                     + $"{plan.WindowFrames} clip frames)");
            // [T65] A shader compiled under capture before the clock global existed keeps Godot's TIME (it would not
            // have compiled otherwise); say so, because its animation phase then differs between renders.
            if (CaptureShaderTime.UnregisteredRequests > 0)
                GD.PrintErr($"[capture] {CaptureShaderTime.UnregisteredRequests} shader(s) were built before the capture "
                            + "clock existed and keep Godot's TIME (their animation may differ between renders)");
            if (Client.DeterministicShaders.Adopted > 0)
                Log.Info($"[capture] {Client.DeterministicShaders.Adopted} scene/file shader(s) moved onto the capture clock"
                         + $" ({Client.DeterministicShaders.AdoptedLate} found only after their node entered the tree)");
        }
        else if (plan.WindowIndex > 0 && plan.WindowIndex % (Job.Fps * 10) == 0)
        {
            Log.Info($"[capture] frame {plan.WindowIndex}/{plan.WindowFrames}");
        }
        if (plan.QuitThisStep)
            Finish(tree, plan.Phase == CapturePhase.Done, plan.Error, (long)frame, plan.WindowFrames);
    }

    /// <summary>Stop Movie Maker immediately when loading failed, rather than recording the menu until timeout.</summary>
    internal static void ReplayFailed(SceneTree tree, string reason)
        => Finish(tree, false, reason, (long)Godot.Engine.GetProcessFrames());

    private static void Finish(SceneTree tree, bool ok, string? error, long quitFrame, int windowFrames = 0)
    {
        if (s_finished || Job is null)
            return;
        s_finished = true;
        var result = new CaptureRenderResult
        {
            Ok = ok && s_windowStartFrame >= 0,
            Error = ok ? (s_windowStartFrame >= 0 ? null : "no clip frame was rendered") : error ?? "capture failed",
            WindowStartFrame = s_windowStartFrame,
            WindowFrames = windowFrames,
            QuitFrame = quitFrame,
            Start = Job.Start,
            End = Job.End,
            Fps = Job.Fps,
        };
        try
        {
            if (!string.IsNullOrEmpty(Job.ResultPath))
                System.IO.File.WriteAllText(Job.ResultPath, result.ToJson());
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            GD.PrintErr($"[capture] could not write the result file {Job.ResultPath}: {ex.Message}");
        }
        if (result.Ok)
            Log.Info($"[capture] clip rendered ({windowFrames} frames); finalizing the movie");
        else
            GD.PrintErr($"[capture] FAILED: {result.Error}");
        tree.Quit(result.Ok ? 0 : 3);
    }
}
