using System;
using System.Collections.Generic;

namespace VortexArena.Net.Replay;

/// <summary>
/// [T76] The <c>demo_at &lt;t&gt; &lt;command…&gt;</c> trigger list: console commands bound to instants of the
/// replay timeline, for scripted frag movies and clip dumps (planning/demo-features-2026-12-16.md, "Path API").
///
/// Runs on the PLAYHEAD clock, not the sim clock (<c>defer</c> runs on the sim clock, which keeps ticking while the
/// replay is paused or slowed, so it cannot time anything inside a recording). The host calls
/// <see cref="Update"/> once per frame with the playhead before and after, and whether the timeline reported a
/// discontinuity in between.
///
/// Semantics, chosen so a script behaves the same however the viewer drives time:
/// <list type="bullet">
///   <item>A trigger fires when continuous FORWARD play carries the playhead from <c>prev</c> to <c>now</c> with
///   <c>prev ≤ t ≤ now</c>, once: firing disarms it. The inclusive lower bound lets a trigger registered at the
///   current (paused) instant fire on the first frame of play.</item>
///   <item>A jump (seek, backward step) or any backward motion fires nothing, and re-arms every trigger at or after
///   the new playhead, so playing over it again fires it again. Triggers the jump skipped over forwards stay as they
///   were (they are behind the playhead; going back before them re-arms them).</item>
///   <item>Several triggers crossed in one frame fire in time order (registration order for equal times).</item>
/// </list>
/// </summary>
public sealed class ReplayTriggerSchedule
{
    private sealed class Trigger
    {
        public double Time;
        public string Command = "";
        public long Order;
        public bool Armed = true;
    }

    private readonly List<Trigger> _triggers = new();
    private long _nextOrder;

    /// <summary>Registered triggers, armed or not.</summary>
    public int Count => _triggers.Count;

    /// <summary>Register <paramref name="command"/> at timeline second <paramref name="seconds"/>. Returns false for
    /// a non-finite/negative time or an empty command.</summary>
    public bool Add(double seconds, string command)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || string.IsNullOrWhiteSpace(command))
            return false;
        var t = new Trigger { Time = seconds, Command = command.Trim(), Order = _nextOrder++ };
        int i = _triggers.Count;
        while (i > 0 && Compare(_triggers[i - 1], t) > 0)
            i--;
        _triggers.Insert(i, t);
        return true;
    }

    /// <summary>Remove every trigger (<c>demo_at_clear</c>).</summary>
    public void Clear() => _triggers.Clear();

    /// <summary>Remove the triggers at exactly <paramref name="seconds"/> (within a millisecond). Returns how many.</summary>
    public int RemoveAt(double seconds) => _triggers.RemoveAll(t => Math.Abs(t.Time - seconds) < 1e-3);

    /// <summary>Snapshot for listing: time, command, and whether it will still fire going forward.</summary>
    public IEnumerable<(double Time, string Command, bool Armed)> List()
    {
        foreach (Trigger t in _triggers)
            yield return (t.Time, t.Command, t.Armed);
    }

    /// <summary>Advance the schedule from <paramref name="previous"/> to <paramref name="now"/> (timeline seconds),
    /// appending the commands to run, in order, to <paramref name="fire"/>. <paramref name="jumped"/> = the
    /// timeline's discontinuity generation changed since the last call.</summary>
    public void Update(double previous, double now, bool jumped, List<string> fire)
    {
        if (_triggers.Count == 0 || !double.IsFinite(previous) || !double.IsFinite(now))
            return;
        if (jumped || now < previous)
        {
            foreach (Trigger t in _triggers)
                if (t.Time >= now)
                    t.Armed = true;
            return;
        }
        if (now == previous)
            return;
        foreach (Trigger t in _triggers)
        {
            if (t.Time > now)
                break; // sorted by time
            if (t.Armed && t.Time >= previous)
            {
                t.Armed = false;
                fire.Add(t.Command);
            }
        }
    }

    private static int Compare(Trigger a, Trigger b)
    {
        int c = a.Time.CompareTo(b.Time);
        return c != 0 ? c : a.Order.CompareTo(b.Order);
    }
}
