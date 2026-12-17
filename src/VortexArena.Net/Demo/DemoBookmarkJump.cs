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
    /// <summary>
    /// Jump <paramref name="direction"/> (+1 next, −1 previous) on <paramref name="playback"/> and return the console
    /// reply. The jump is an ordinary timeline seek, so it raises the same Seek discontinuity (transient clear, v3
    /// loop/chat/notification rebuild, demo_at re-arm, camera cut, visual reseed) as demo_seek and the scrub bar.
    /// </summary>
    public static string Jump(DemoPlayback playback, int direction, bool all, double defaultPreSeconds)
    {
        ArgumentNullException.ThrowIfNull(playback);
        var marks = new List<(double, double)>();
        foreach (DemoMarker m in playback.Markers)
            if (all || m.Source == DemoMarkerSource.User)
                marks.Add((playback.MarkerSeconds(m), m.PreSeconds > 0f ? m.PreSeconds : defaultPreSeconds));
        if (DemoMarkerNavigation.Target(marks, playback.Time, direction) is not { } target)
            return direction > 0 ? "no later bookmark" : "no earlier bookmark";
        IReplayTimeline timeline = playback;
        if (!timeline.Seek(target))
            return "demo_bookmark: this demo has no seekable frame";
        return $"demo at {ReplayTimelineCommands.Clock(timeline)}";
    }
}
