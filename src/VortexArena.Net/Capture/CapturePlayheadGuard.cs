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
        "demo_live", // [T80] a relay viewer's jump back to the live picture (a render child is never a relay host)
        // [T75] A .dem render child (LegacyGame.Capture.cs): its restart moves the playhead, and the director and
        // the followed player are the capture's for the whole clip.
        "demo_restart",
        "camera_director",
        "camera_follow",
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
        => RunTimelineCommand(captureActive, name, argv, tail, timeline, timelineRefusal: null, hostConsole: true, triggers, print);

    /// <summary>
    /// [T65 x T80] The same, with the caller's routing: <paramref name="timeline"/> is the CALLER's timeline (the
    /// host's replay, or on a relay the calling viewer's own DVR) and <paramref name="timelineRefusal"/> why there is
    /// none for this caller. <c>demo_at</c>/<c>demo_at_clear</c> schedule a console line run with the host's
    /// privilege, so they are for the host console only (<paramref name="hostConsole"/>). Order: the capture guard,
    /// the demo_at privilege check, the refusal, then the shared runner.
    /// </summary>
    public static void RunTimelineCommand(bool captureActive, string name, IReadOnlyList<string> argv, Func<int, string> tail,
        IReplayTimeline? timeline, string? timelineRefusal, bool hostConsole, ReplayTriggerSchedule triggers, Action<string> print)
        => RunTimelineCommand(captureActive, name, argv, tail, timeline, timelineRefusal, hostConsole, triggers, print, seekRefusal: null);

    /// <summary>[T80] The same, passing <paramref name="seekRefusal"/> (the relay's reason for a refused seek) to the
    /// runner, which prints it instead of its own refused-seek line.</summary>
    public static void RunTimelineCommand(bool captureActive, string name, IReadOnlyList<string> argv, Func<int, string> tail,
        IReplayTimeline? timeline, string? timelineRefusal, bool hostConsole, ReplayTriggerSchedule triggers, Action<string> print,
        Func<string?>? seekRefusal)
    {
        if (Refuse(captureActive, name, print))
            return;
        bool trigger = name is "demo_at" or "demo_at_clear";
        if (trigger && !hostConsole)
        {
            print($"{name} is for the host console");
            return;
        }
        if (timeline is null && timelineRefusal is not null && !trigger)
        {
            print(timelineRefusal);
            return;
        }
        ReplayTimelineCommands.Run(argv, tail, timeline, triggers, print, seekRefusal);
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
