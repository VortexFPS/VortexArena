namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] The wall-clock limits of a capture, Godot-free. Under Movie Maker the frame delta is the fixed step, not
/// time, so nothing inside the drive can notice that it is stuck: a replay that never becomes ready (a stuck spawn,
/// a modal, a loading screen that never clears) or a drive that stops being called would otherwise let Movie Maker
/// append frames forever and fill the disk. These limits only ever decide FAILURE; they never change what a frame
/// shows, so they do not touch determinism.
/// <list type="bullet">
///   <item>Render child, before the replay is ready: <see cref="ReadyTimeoutSeconds"/> from launch.</item>
///   <item>Render child, after it: <see cref="StallTimeoutSeconds"/> without a drive step (once ready, every phase of
///   <see cref="CaptureDrivePlan"/> is a bounded number of steps, so only a drive that stopped being called can stall).</item>
///   <item>Runner, around the whole child: <see cref="ChildWallLimitSeconds"/>, the backstop for a child that hangs
///   somewhere its own watchdog cannot see (a frozen main loop, a deadlocked exit).</item>
/// </list>
/// </summary>
public static class CaptureWatchdog
{
    /// <summary>Wall seconds the replay may take to come up (map load, first snapshot, loading curtain).</summary>
    public const double ReadyTimeoutSeconds = 300;

    /// <summary>Wall seconds between two drive steps once the replay is ready. One frame of a capture is
    /// milliseconds to a second or so even at 8K; a minute without one means the drive is no longer called.</summary>
    public const double StallTimeoutSeconds = 60;

    /// <summary>Wall seconds the runner budgets per rendered frame in its backstop (generous: a backstop must
    /// never cut a slow but healthy render).</summary>
    public const double SecondsPerFrameBudget = 2;

    /// <summary>
    /// The render child's check, once per frame. <paramref name="lastStepSeconds"/> is the wall time of the last
    /// drive step, or null when there has been none since the replay became ready. Returns the failure, or null.
    /// </summary>
    public static string? Check(double nowSeconds, bool replayReady, double? lastStepSeconds)
    {
        if (!replayReady)
            return nowSeconds > ReadyTimeoutSeconds
                ? $"the replay did not become ready within {ReadyTimeoutSeconds:0} s (unreadable or incompatible demo, "
                  + "a stuck spawn or a loading screen that never cleared? see the log)"
                : null;
        if (lastStepSeconds is { } last && nowSeconds - last > StallTimeoutSeconds)
            return $"the replay stopped driving the capture ({StallTimeoutSeconds:0} s without a frame step)";
        return null;
    }

    /// <summary>
    /// The runner's limit for one render child: the child's own ready limit and stall limit, plus a per-frame
    /// budget for every frame the plan can render (warm-up, settle, pre-roll, the clip, the tail, and a second of
    /// phase alignment).
    /// </summary>
    public static double ChildWallLimitSeconds(CaptureTimeRange window, int fps, int warmupFrames, double prerollSeconds)
    {
        int clip = FixedStepClock.FramesIn(window.Length, fps);
        int preroll = FixedStepClock.PrerollFrames(window.Start, prerollSeconds, fps);
        // [T65] The seek waits for the pinned frame and, at worst, for the asset queues (CaptureDrivePlan).
        long frames = (long)Math.Max(0, warmupFrames) + preroll + clip + CaptureDrivePlan.TailFrames + fps + Math.Max(8, fps / 4)
                      + (long)CaptureDrivePlan.PinnedSeekSeconds * fps + (long)CaptureDrivePlan.MaxAssetWaitSeconds * fps;
        return ReadyTimeoutSeconds + StallTimeoutSeconds + frames * SecondsPerFrameBudget;
    }
}
