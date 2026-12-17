using VortexArena.Net.Capture;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Demo;

/// <summary>
/// [T78] <c>demo_bookmark_next</c> / <c>demo_bookmark_prev</c> (spec §17), the whole command after the capture guard:
/// pick the next or previous mark from the playhead (user marks, or every mark with <c>all</c>), and seek to its
/// window start (the marker's own pre-roll override, else <c>demo_bookmark_pre</c>). Moved out of NetGame.Replay.cs
/// [T65] so the path the console runs is the path the tests run.
/// </summary>
public static class DemoBookmarkJump
{
    /// <summary>[T65] The two jump commands as NetGame registers them: name, direction, help.</summary>
    public static readonly IReadOnlyList<(string Name, int Direction, string Help)> Commands = new[]
    {
        ("demo_bookmark_next", +1, "demo_bookmark_next [all] — jump to the next bookmark, demo_bookmark_pre seconds before it"),
        ("demo_bookmark_prev", -1, "demo_bookmark_prev [all] — jump to the previous bookmark, demo_bookmark_pre seconds before it"),
    };

    /// <summary>The default for <c>demo_bookmark_pre</c> when the cvar store lacks it.</summary>
    public const double DefaultPreSeconds = 10.0;

    /// <summary>
    /// [T65] The whole console command, as NetGame's registration runs it: the capture guard under the registered
    /// <paramref name="name"/> (a render child refuses it before anything moves), the "not playing" reply, the
    /// <c>all</c> argument, the <c>demo_bookmark_pre</c> cvar (<paramref name="cvar"/>; null when unset), and
    /// <see cref="Jump"/>. Kept here so the tests run the registered path, not a copy of it. The host's own replay:
    /// the playback is both the marker list and the timeline that seeks.
    /// </summary>
    public static void RunCommand(string name, IReadOnlyList<string> argv, bool captureActive, DemoPlayback? playback,
        Func<string, double?> cvar, Action<string> print)
        => RunCommand(name, argv, captureActive, playback, timelineRefusal: null, playback, cvar, print, seekRefusal: null);

    /// <summary>
    /// [T65 x T80] The same command where the timeline that seeks and the markers browsed can differ: on a relay host
    /// a viewer jumps on THEIR OWN DVR timeline (never another viewer's), over the markers the delay has reached.
    /// <paramref name="timeline"/> null prints <paramref name="timelineRefusal"/> (why this caller moves nothing), else
    /// "not playing a demo". A refused seek prints <paramref name="seekRefusal"/>'s reason when it has one (the relay's
    /// DVR cap or delay), else the native "no seekable frame" line.
    /// </summary>
    public static void RunCommand(string name, IReadOnlyList<string> argv, bool captureActive, IReplayTimeline? timeline,
        string? timelineRefusal, DemoPlayback? markers, Func<string, double?> cvar, Action<string> print,
        Func<string?>? seekRefusal)
    {
        ArgumentNullException.ThrowIfNull(argv);
        ArgumentNullException.ThrowIfNull(cvar);
        ArgumentNullException.ThrowIfNull(print);
        int direction = 0;
        foreach ((string n, int d, _) in Commands)
            if (n == name)
                direction = d;
        if (direction == 0)
            throw new ArgumentException($"'{name}' is not a bookmark jump command", nameof(name));
        if (CapturePlayheadGuard.Refuse(captureActive, name, print))
            return;
        if (timeline is null)
        {
            print(timelineRefusal ?? "not playing a demo");
            return;
        }
        if (markers is null)
        {
            print("not playing a demo");
            return;
        }
        bool all = argv.Count > 1 && string.Equals(argv[1], "all", StringComparison.OrdinalIgnoreCase);
        print(Jump(markers, timeline, direction, all, cvar("demo_bookmark_pre") ?? DefaultPreSeconds, seekRefusal));
    }

    /// <summary>
    /// Jump <paramref name="direction"/> (+1 next, −1 previous) on <paramref name="playback"/> and return the console
    /// reply. The jump is an ordinary timeline seek, so it raises the same Seek discontinuity (transient clear, v3
    /// loop/chat/notification rebuild, demo_at re-arm, camera cut, visual reseed) as demo_seek and the scrub bar.
    /// </summary>
    public static string Jump(DemoPlayback playback, int direction, bool all, double defaultPreSeconds)
        => Jump(playback, playback, direction, all, defaultPreSeconds, seekRefusal: null);

    /// <summary>[T80] <see cref="Jump(DemoPlayback, int, bool, double)"/> over <paramref name="markers"/>, measured from
    /// and seeking <paramref name="timeline"/> (a relay viewer's DVR; the same object as the markers natively).</summary>
    public static string Jump(DemoPlayback markers, IReplayTimeline timeline, int direction, bool all, double defaultPreSeconds,
        Func<string?>? seekRefusal)
    {
        ArgumentNullException.ThrowIfNull(markers);
        ArgumentNullException.ThrowIfNull(timeline);
        // [T80] On a relay the reachable span is the buffer, not [0, end]: a mark the buffer has forgotten cannot be
        // jumped to, and one whose pre-roll reaches past the buffer's start lands at the start instead (the moment
        // itself is still there to see).
        IReplayLiveWindow? window = timeline is IReplayLiveWindow { WindowKnown: true } w ? w : null;
        var marks = new List<(double, double)>();
        foreach (DemoMarker m in markers.Markers)
        {
            if (!all && m.Source != DemoMarkerSource.User)
                continue;
            double at = markers.MarkerSeconds(m);
            double pre = m.PreSeconds > 0f ? m.PreSeconds : defaultPreSeconds;
            if (window is not null)
            {
                if (at < window.EarliestTime)
                    continue;
                pre = Math.Min(pre, at - window.EarliestTime);
            }
            marks.Add((at, pre));
        }
        if (DemoMarkerNavigation.Target(marks, timeline.Time, direction) is not { } target)
        {
            string none = direction > 0 ? "no later bookmark" : "no earlier bookmark";
            return window is null ? none : $"{none} in the relay's buffer ({ReplayLiveWindowText.Span(window)})";
        }
        if (!timeline.Seek(target))
        {
            if (seekRefusal?.Invoke() is { Length: > 0 } why)
                return why;
            // [T80] A relay refused with no reason of its own: say where the viewer is and what the relay holds. "No
            // seekable frame" is a file replay's answer and is never the reason on a relay.
            return timeline is IReplayLiveWindow live
                ? ReplayLiveWindowText.SeekRefused("demo_bookmark", timeline, live, target)
                : "demo_bookmark: this demo has no seekable frame";
        }
        return $"demo at {ReplayTimelineCommands.Clock(timeline)}";
    }
}
