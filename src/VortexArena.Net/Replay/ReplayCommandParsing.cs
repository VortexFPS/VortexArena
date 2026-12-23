using System;
using System.Globalization;

namespace VortexArena.Net.Replay;

/// <summary>
/// [T76] Argument parsing for the replay time-control console commands (<c>demo_seek</c>, <c>demo_speed</c>,
/// <c>demo_step</c>, <c>demo_at</c>). Pure so every accepted and refused spelling is unit-tested; the commands in
/// <c>NetGame.Replay.cs</c> only call these and the <see cref="IReplayTimeline"/>.
///
/// Every parser refuses NaN and infinity: a typo must never reach the playhead (plan §3.9, "demo_seek nan freezes
/// the playhead"). Numbers are invariant-culture so a cfg behaves the same on every locale.
/// </summary>
public static class ReplayCommandParsing
{
    /// <summary>
    /// Parse a <c>demo_seek</c> target. Accepted forms:
    /// <list type="bullet">
    ///   <item><c>83.5</c> — absolute seconds.</item>
    ///   <item><c>1:23.5</c> / <c>1:02:03</c> — absolute m:ss or h:mm:ss (what the control bar displays).</item>
    ///   <item><c>+5</c> / <c>-5</c> — relative to <paramref name="now"/>. A leading sign always means relative,
    ///   so <c>-5</c> is "five seconds back", never "absolute minus five".</item>
    ///   <item><c>50%</c> — a fraction of <paramref name="duration"/>; <c>+10%</c>/<c>-10%</c> relative.</item>
    /// </list>
    /// The result is NOT clamped (the timeline clamps); it is finite whenever this returns true.
    /// </summary>
    public static bool TryParseSeek(string? arg, double now, double duration, out double target)
    {
        target = 0;
        if (string.IsNullOrWhiteSpace(arg))
            return false;
        string s = arg.Trim();
        int sign = 0;
        if (s[0] is '+' or '-')
        {
            sign = s[0] == '+' ? 1 : -1;
            s = s[1..].TrimStart();
            if (s.Length == 0)
                return false;
        }

        double amount;
        if (s.EndsWith('%'))
        {
            if (!TryParseNumber(s[..^1], out double pct) || pct < 0 || !double.IsFinite(duration))
                return false;
            amount = pct / 100.0 * duration;
        }
        else if (s.Contains(':'))
        {
            if (!TryParseClock(s, out amount))
                return false;
        }
        else
        {
            if (!TryParseNumber(s, out amount) || amount < 0)
                return false;
        }

        target = sign == 0 ? amount : now + sign * amount;
        return double.IsFinite(target);
    }

    /// <summary>Parse a <c>demo_speed</c> factor: any finite number, negative = rewind, 0 = pause. The timeline
    /// clamps the magnitude.</summary>
    public static bool TryParseSpeed(string? arg, out float speed)
    {
        speed = 0f;
        if (!TryParseNumber(arg, out double v) || Math.Abs(v) > float.MaxValue)
            return false;
        speed = (float)v;
        return true;
    }

    /// <summary>Parse a <c>demo_step</c> count: an integer (negative steps back), default 1 when absent. Capped
    /// at ±1,000,000 ticks (about 3.8 hours at 72 Hz) so an absurd count cannot overflow tick arithmetic.</summary>
    public static bool TryParseStep(string? arg, out int ticks)
    {
        ticks = 1;
        if (string.IsNullOrWhiteSpace(arg))
            return true;
        if (!int.TryParse(arg.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n)
            || Math.Abs((long)n) > 1_000_000)
            return false;
        ticks = n;
        return true;
    }

    /// <summary>Parse a <c>demo_at</c> time: absolute seconds or m:ss (no relative/percent forms — a trigger is
    /// tied to an instant of the recording, not to where the playhead happened to be when it was typed).</summary>
    public static bool TryParseTriggerTime(string? arg, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(arg))
            return false;
        string s = arg.Trim();
        if (s.Contains(':'))
            return TryParseClock(s, out seconds);
        return TryParseNumber(s, out seconds) && seconds >= 0;
    }

    /// <summary>Format seconds the way the control bar shows them (m:ss.s), for console replies.</summary>
    public static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
            seconds = 0;
        int minutes = (int)(seconds / 60);
        double rest = seconds - minutes * 60;
        return string.Create(CultureInfo.InvariantCulture, $"{minutes}:{rest:00.0}");
    }

    private static bool TryParseNumber(string? s, out double value)
    {
        value = 0;
        return !string.IsNullOrWhiteSpace(s)
               && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
               && double.IsFinite(value);
    }

    // m:ss(.f) or h:mm:ss(.f); every field non-negative, minutes/seconds below 60 when a larger unit precedes them.
    private static bool TryParseClock(string s, out double seconds)
    {
        seconds = 0;
        string[] parts = s.Split(':');
        if (parts.Length is < 2 or > 3)
            return false;
        double total = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            bool last = i == parts.Length - 1;
            if (last)
            {
                if (!TryParseNumber(parts[i], out double sec) || sec < 0 || sec >= 60)
                    return false;
                total = total * 60 + sec;
            }
            else
            {
                if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int unit)
                    || (i > 0 && unit >= 60))
                    return false;
                total = total * 60 + unit;
            }
        }
        seconds = total;
        return true;
    }
}

/// <summary>
/// [T76] The control bar's slower/faster ladder (0.25× … 4×), derived from the CURRENT speed every time rather than
/// kept as a separate index: the old bar held its own index, so after <c>demo_speed 2</c> from the console its
/// "faster" jumped from wherever the index had been, not from 2×.
/// </summary>
public static class ReplaySpeedLadder
{
    public static readonly float[] Rungs = { 0.25f, 0.5f, 1f, 2f, 4f };

    /// <summary>The next rung above (<paramref name="direction"/> &gt; 0) or below the magnitude of
    /// <paramref name="speed"/>; holds at the ends. Always positive: stepping the ladder means forward play, so
    /// "faster" during a rewind resumes forward rather than rewinding harder.</summary>
    public static float Next(float speed, int direction)
    {
        float mag = float.IsFinite(speed) ? Math.Abs(speed) : 1f;
        if (direction > 0)
        {
            foreach (float r in Rungs)
                if (r > mag + 1e-4f)
                    return r;
            return Rungs[^1];
        }
        for (int i = Rungs.Length - 1; i >= 0; i--)
            if (Rungs[i] < mag - 1e-4f)
                return Rungs[i];
        return Rungs[0];
    }
}
