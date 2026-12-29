using System;
using System.Collections.Generic;

namespace VortexArena.Common.Hud;

/// <summary>
/// The chat panel's line store (QC the engine's chat ring), kept Godot-free so its replay rules are tested directly
/// (game/hud/ChatPanel draws it). Lines are time-ordered, oldest first, which is what lets expiry drop a contiguous
/// head.
///
/// <para>[T78] Two replay rules live here. A demo seek's rebuild re-adds the recorded chat of the last
/// <c>con_chattime</c> seconds BACKDATED by its age, so each line is as far into its fade as on first playback; such a
/// line is inserted after the last line not newer than it, keeping the order (and so the expiry) right even when the
/// replay session's own lines are newer. And recorded demo chat is tagged, so a seek clears exactly those lines
/// (<see cref="ClearRecorded"/>) and leaves the replay session's own prints (someone typing in the replay, join
/// notices) alone.</para>
/// </summary>
public sealed class ChatLineLog
{
    public readonly struct Line
    {
        public readonly string Text;
        /// <summary>The log's clock when the line was said (backdated lines are in the past).</summary>
        public readonly double Time;
        /// <summary>[T78] A demo's recorded chat (cleared and rebuilt by a replay seek).</summary>
        public readonly bool Recorded;
        /// <summary>True when the line calls for the local player and gets a tinted band.</summary>
        public readonly bool MentionsMe;

        public Line(string text, double time, bool recorded, bool mentionsMe = false)
        {
            Text = text;
            Time = time;
            Recorded = recorded;
            MentionsMe = mentionsMe;
        }
    }

    private readonly List<Line> _lines = new();
    private readonly int _capacity;

    public ChatLineLog(int capacity)
    {
        _capacity = System.Math.Max(1, capacity);
    }

    /// <summary>The log's own clock (seconds), advanced by <see cref="Advance"/>.</summary>
    public double Now { get; private set; }

    public int Count => _lines.Count;

    public Line this[int index] => _lines[index];

    public void Advance(double delta)
    {
        if (double.IsFinite(delta) && delta > 0.0)
            Now += delta;
    }

    /// <summary>Store one already-normalized row said <paramref name="ageSeconds"/> ago (0 for a live line). Dropping
    /// the oldest beyond capacity is left to <see cref="Trim"/>, so a multi-row add trims once.</summary>
    public void Add(string row, double ageSeconds, bool recorded, bool mentionsMe = false)
    {
        double age = double.IsFinite(ageSeconds) ? System.Math.Max(0.0, ageSeconds) : 0.0;
        var line = new Line(row, Now - age, recorded, mentionsMe);
        int at = _lines.Count;
        while (at > 0 && _lines[at - 1].Time > line.Time)
            at--;
        _lines.Insert(at, line);
    }

    /// <summary>Keep the newest <c>capacity</c> lines. True when any line was dropped.</summary>
    public bool Trim()
    {
        if (_lines.Count <= _capacity)
            return false;
        _lines.RemoveRange(0, _lines.Count - _capacity);
        return true;
    }

    /// <summary>Drop the lines said at or before <paramref name="cutoff"/> (a contiguous head). True when any were.</summary>
    public bool ExpireBefore(double cutoff)
    {
        int drop = 0;
        while (drop < _lines.Count && _lines[drop].Time <= cutoff)
            drop++;
        if (drop == 0)
            return false;
        _lines.RemoveRange(0, drop);
        return true;
    }

    /// <summary>[T78] Drop only the recorded demo chat. True when any line was dropped.</summary>
    public bool ClearRecorded() => _lines.RemoveAll(static l => l.Recorded) > 0;

    /// <summary>Drop everything. True when there was anything.</summary>
    public bool Clear()
    {
        if (_lines.Count == 0)
            return false;
        _lines.Clear();
        return true;
    }
}
