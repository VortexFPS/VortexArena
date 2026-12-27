using System;

namespace VortexArena.Common.Loading;

/// <summary>Which tip the loading screen shows: a random first one, then the next every few seconds.</summary>
public static class LoadingTipClock
{
    /// <summary>Long enough to read the longest tip twice.</summary>
    public const double SecondsEach = 8.0;
    public const double FadeSeconds = 0.35;

    public static int IndexAt(int first, double seconds, int count)
    {
        if (count <= 0) return 0;
        long turns = seconds > 0 && double.IsFinite(seconds) ? (long)(seconds / SecondsEach) : 0;
        return (int)(((first % count + count) % count + turns % count) % count);
    }

    /// <summary>How visible the tip is, 0 to 1. The first one is there at once.</summary>
    public static float AlphaAt(double seconds) =>
        !(seconds >= SecondsEach) ? 1f : (float)System.Math.Clamp(seconds % SecondsEach / FadeSeconds, 0.0, 1.0);
}
