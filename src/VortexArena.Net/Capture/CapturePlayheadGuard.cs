using VortexArena.Net.Replay;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] Which console commands a capture render child refuses, and the refusal itself (video-capture.md §11.1).
/// Inside a render child the capture drive owns the demo playhead: a bind or a cfg line that seeks, changes the
/// rate, pauses, steps, jumps to a bookmark, plays another demo or starts another capture runner (and with it
/// another 2.5-4 GB game client) would make the clip nondeterministic or worse. <c>demo_at</c> and
/// <c>demo_at_clear</c> stay allowed: they only edit the trigger list, and the triggers never fire in a render child
/// (NetGame.RunReplayTriggers), so whatever they would run is never run.
///
/// <para>NetGame's command registrations ask this class with the name they registered, so the refused set is one
/// list, tested in VideoCaptureDeterminismTests over the real command runners. The camera-path commands (T75) are
/// guarded as a whole: in a render child the capture drive owns the camera as well as the playhead.</para>
/// </summary>
public static class CapturePlayheadGuard
{
    /// <summary>The line printed for a refused command.</summary>
    public const string Refusal = "refused: this process is rendering a video capture, which owns the demo playhead";

    private static readonly HashSet<string> Extra = new(StringComparer.Ordinal)
    {
        "playdemo",
        "capture",
        "demo_bookmark_next",
        "demo_bookmark_prev",
    };

    /// <summary>True when a render child refuses <paramref name="command"/> (a registered command name).</summary>
    public static bool Guards(string command)
    {
        if (Extra.Contains(command))
            return true;
        if (command is "demo_at" or "demo_at_clear")
            return false;
        // [T75] A render child pins its camera too: the campath_* commands (and opening the editor) would edit or
        // preview a script, move the playhead (campath_goto, campath_play) or take the view from the capture drive.
        if (command == "campath_edit")
            return true;
        foreach ((string name, _) in VortexArena.Net.Cinematic.CampathCommands.All)
            if (name == command)
                return true;
        foreach ((string name, _) in ReplayTimelineCommands.All)
            if (name == command)
                return true;
        return false;
    }

    /// <summary>
    /// [T65] One replay time command as NetGame's registration loop runs it (RegisterReplayTimeCommands): the guard
    /// under the REGISTERED <paramref name="name"/>, then the shared runner. Kept here so the tests run the
    /// registered path, not a copy of it.
    /// </summary>
    public static void RunTimelineCommand(bool captureActive, string name, IReadOnlyList<string> argv, Func<int, string> tail,
        IReplayTimeline? timeline, ReplayTriggerSchedule triggers, Action<string> print)
    {
        if (Refuse(captureActive, name, print))
            return;
        ReplayTimelineCommands.Run(argv, tail, timeline, triggers, print);
    }

    /// <summary>
    /// The guard every call site runs first: when <paramref name="captureActive"/> and <paramref name="command"/> is
    /// guarded, print <see cref="Refusal"/> and return true (the caller then does nothing). Otherwise false.
    /// </summary>
    public static bool Refuse(bool captureActive, string command, Action<string> print)
    {
        if (!captureActive || !Guards(command))
            return false;
        print(Refusal);
        return true;
    }
}
