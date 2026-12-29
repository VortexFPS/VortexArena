using System;

namespace VortexArena.Net.Replay;

/// <summary>
/// [T80] The Godot-free half of the replay control bar (game/hud/ReplayControlBar.cs): the slider's span and the time
/// readout, for a local replay and for a relay viewer's live window alike, so both are unit-tested.
/// </summary>
public static class ReplayBarLayout
{
    /// <summary>The slider's span: <c>[0, Duration]</c> for a replay; for a live window (a relay's DVR) what the relay
    /// holds, buffer start to live edge, so a drag cannot ask for an instant the relay has forgotten or not shown yet.
    /// Never empty, so the slider has somewhere to be.</summary>
    public static (double Lo, double Hi) ScrubRange(IReplayTimeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        double lo = 0.0, hi = timeline.Duration;
        if (timeline is IReplayLiveWindow w)
        {
            lo = Math.Max(0.0, w.EarliestTime);
            hi = w.LiveEdge;
        }
        if (!(hi >= lo + 0.001))
            hi = lo + 0.001;
        return (lo, hi);
    }

    /// <summary>[T80] What a scrub to slider <paramref name="value"/> seeks. A live window's slider at its right end
    /// (within <paramref name="snapSeconds"/> of <paramref name="sliderMax"/>, the span the slider was given, which is
    /// the previous frame's live edge) asks for the live edge as it is NOW, so the timeline goes live rather than
    /// seeking a frame short of it. Anything else seeks the value as is.</summary>
    /// <param name="snapSeconds">How close to the end counts as the end: at least the slider's step, and a pixel or
    /// two of its span (a long buffer makes a pixel worth seconds).</param>
    public static double ScrubTarget(IReplayTimeline timeline, double value, double sliderMax, double snapSeconds)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        if (timeline is IReplayLiveWindow w && value >= sliderMax - Math.Max(0.0, snapSeconds))
            return Math.Max(value, w.LiveEdge);
        return value;
    }

    /// <summary>"1:05 / 3:20" for a replay. On a relay: "LIVE" (with the delay when there is one) while following the
    /// live picture, else the playhead and how far behind live it is, "9:12 (-1:36)".</summary>
    public static string TimeText(IReplayTimeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        if (timeline is not IReplayLiveWindow w)
            return $"{Clock(timeline.Time)} / {Clock(timeline.Duration)}";
        if (w.AtLiveEdge)
            return w.DelaySeconds >= 1.0 ? $"LIVE ({Math.Round(w.DelaySeconds):0} s delay)" : "LIVE";
        return $"{Clock(timeline.Time)} (-{Clock(w.LiveEdge - timeline.Time)})";
    }

    /// <summary>Whole seconds as m:ss (negative and NaN read as 0).</summary>
    public static string Clock(double seconds)
    {
        if (!(seconds > 0)) seconds = 0;
        int total = (int)Math.Min(seconds, int.MaxValue);
        return $"{total / 60}:{total % 60:00}";
    }
}
