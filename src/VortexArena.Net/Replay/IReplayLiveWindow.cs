using System.Collections.Generic;
using VortexArena.Net.Demo;

namespace VortexArena.Net.Replay;

/// <summary>
/// [T80] An <see cref="IReplayTimeline"/> whose reachable span is a moving window rather than <c>[0, Duration]</c>: a
/// relay viewer's DVR (planning/specs/demo-replay-and-spectator.md §18.5). The oldest instants fall out of the relay's
/// buffer behind it, and its end is the shared live (delayed) instant, which keeps moving. A consumer that knows
/// about the window (the control bar's scrub range and LIVE button, the bookmark jump's refusal line) asks for this
/// interface; one that does not still works through <see cref="IReplayTimeline"/> alone.
/// </summary>
public interface IReplayLiveWindow
{
    /// <summary>False until the window is known (a remote viewer before the relay's first state message, or a relay
    /// that is not showing the match yet). The other members are 0 until then.</summary>
    bool WindowKnown { get; }

    /// <summary>The oldest instant still held: the furthest back a seek can land, in timeline seconds.</summary>
    double EarliestTime { get; }

    /// <summary>The live (delayed) instant: the end of the timeline, which nobody can see past.</summary>
    double LiveEdge { get; }

    /// <summary>The viewer follows the live edge (not paused, rewound or seeked back).</summary>
    bool AtLiveEdge { get; }

    /// <summary>The delay between the match and the live edge, in seconds (0 = live).</summary>
    double DelaySeconds { get; }
}

/// <summary>[T80] A timeline that can list marker ticks for a scrub bar (kills, flag events, rounds, bookmarks), in
/// timeline seconds. <see cref="MarksVersion"/> changes whenever the list does, so a drawer redraws only then.</summary>
public interface IReplayTimelineMarks
{
    IReadOnlyList<(double Seconds, DemoMarkerSource Source)> Marks { get; }

    int MarksVersion { get; }
}

/// <summary>[T80] The one-line answers about a live window that the console commands and the bar share.</summary>
public static class ReplayLiveWindowText
{
    /// <summary>"0:48.0 to 10:48.0": the span a viewer can reach.</summary>
    public static string Span(IReplayLiveWindow w)
        => $"{ReplayCommandParsing.FormatTime(w.EarliestTime)} to {ReplayCommandParsing.FormatTime(w.LiveEdge)}";

    /// <summary>Why a seek on a relay did not move, when the relay gave no reason of its own (the DVR cap, the delay):
    /// where the viewer is and what the relay holds, instead of a file replay's "no seekable frame", which on a relay
    /// is never the explanation.</summary>
    public static string SeekRefused(string command, IReplayTimeline timeline, IReplayLiveWindow w, double? target)
    {
        if (!w.WindowKnown)
            return $"{command}: the relay is not showing the match yet (the delay has not elapsed)";
        string to = target is { } t && double.IsFinite(t) ? $" to {ReplayCommandParsing.FormatTime(t)}" : "";
        return $"{command}: cannot move{to}; the relay holds {Span(w)} (you are at {ReplayCommandParsing.FormatTime(timeline.Time)}"
               + (w.AtLiveEdge ? ", live)" : $", {ReplayCommandParsing.FormatTime(w.LiveEdge - timeline.Time)} behind live)");
    }
}
