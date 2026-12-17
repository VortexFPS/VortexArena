using System;
using Godot;
using VortexArena.Common.Diagnostics;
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
///   wall-clock cost under Movie Maker, never a content change), writes the result file the runner reads, quits,
///   and fails the run when the replay never becomes ready (the only wall clock in the capture, and it only decides
///   failure, never what a frame shows).</item>
/// </list>
/// </summary>
public partial class VideoCaptureHook : Node
{
    /// <summary>Profiler scope of this node's per-frame work (registered in FrameProfiler.TopLevelNodeScopes).</summary>
    public const string ProfScope = "capture";

    /// <summary>Wall seconds the replay may take to come up before the capture gives up (a refused demo never does).</summary>
    public const double ReadyTimeoutSeconds = 300;

    /// <summary>True in a render child: read by NetGame (single-threaded server, the capture drive, no replay UI) and
    /// by the Shell (no config save on exit: a child must not overwrite the settings of the game that asked for it).</summary>
    public static bool Active { get; private set; }

    /// <summary>The clip this child renders.</summary>
    public static CaptureRenderJob? Job { get; private set; }

    private static long s_windowStartFrame = -1;
    private static bool s_finished;

    /// <summary>Called by Main before the Shell boots, so every consumer sees <see cref="Active"/> from the start.</summary>
    public static void Configure(CaptureRenderJob job)
    {
        Job = job;
        Active = true;
        s_windowStartFrame = -1;
        s_finished = false;
        ReplayDriving = false;
    }

    /// <summary>The drive reports that the replay has started driving the capture (it has a playback).</summary>
    public static bool ReplayDriving { get; set; }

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
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
        Godot.Engine.MaxFps = 0;
        Log.Info($"[capture] rendering {Job.Demo} {Job.Start:0.###}-{Job.End:0.###}s at {Job.Fps} fps, view {Job.View} "
                 + $"-> {Godot.Engine.GetWriteMoviePath()}");
    }

    public override void _Process(double delta)
    {
        using var _ = Prof.Sample(ProfScope);
        if (s_finished || Job is null || ReplayDriving)
            return;
        // Waiting for the replay to exist at all (map load, or a demo the replay host refused). Real seconds: under
        // Movie Maker the delta is the fixed step, not time, and a refused demo would otherwise spin frames forever.
        if ((Time.GetTicksMsec() - _startTicks) / 1000.0 > ReadyTimeoutSeconds)
            Finish(GetTree(), false,
                $"the replay did not start within {ReadyTimeoutSeconds:0} s (unreadable or incompatible demo? see the log)",
                (long)Godot.Engine.GetProcessFrames());
    }

    private readonly ulong _startTicks = Time.GetTicksMsec();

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
        ulong frame = Godot.Engine.GetProcessFrames();
        if (plan.WindowIndex == 0)
        {
            s_windowStartFrame = (long)frame;
            Log.Info($"[capture] clip starts (seeked to {plan.SeekTarget:0.###}s, {plan.PrerollFrameCount} pre-roll frames, "
                     + $"{plan.WindowFrames} clip frames)");
        }
        else if (plan.WindowIndex > 0 && plan.WindowIndex % (Job.Fps * 10) == 0)
        {
            Log.Info($"[capture] frame {plan.WindowIndex}/{plan.WindowFrames}");
        }
        if (plan.QuitThisStep)
            Finish(tree, plan.Phase == CapturePhase.Done, plan.Error, (long)frame, plan.WindowFrames);
    }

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
