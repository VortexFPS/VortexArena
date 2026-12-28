namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] The capture's clock: frame <c>n</c> shows demo time <c>origin + n / fps</c>, computed from the integer frame
/// number every time rather than summed frame by frame. A sum of <c>1/60</c> drifts (it is not exact in binary) and
/// its error depends on how many frames came before, so two captures that started a frame apart would land on
/// different instants; the product does not drift and depends only on <c>n</c>. This is what makes "frame n of
/// the clip" the same picture in every run (the owner's bar: bit-identical frames under capture).
/// </summary>
public readonly struct FixedStepClock
{
    public FixedStepClock(double origin, int fps)
    {
        if (fps < CaptureSettings.MinFps || fps > CaptureSettings.MaxFps)
            throw new ArgumentOutOfRangeException(nameof(fps), fps, "capture fps out of range");
        if (!double.IsFinite(origin))
            throw new ArgumentOutOfRangeException(nameof(origin), origin, "origin must be finite");
        Origin = origin;
        Fps = fps;
    }

    public double Origin { get; }
    public int Fps { get; }

    /// <summary>Demo time of frame <paramref name="frame"/> (0 = <see cref="Origin"/>).</summary>
    public double TimeAt(long frame) => Origin + frame / (double)Fps;

    /// <summary>How far the playhead moves INTO frame <paramref name="frame"/>: <c>TimeAt(frame) − TimeAt(frame−1)</c>.
    /// Not always bit-equal to <c>1/fps</c>, and that is the point: adding these lands on <see cref="TimeAt"/>.</summary>
    public double DeltaInto(long frame) => frame <= 0 ? 0.0 : TimeAt(frame) - TimeAt(frame - 1);

    /// <summary>
    /// Frames a window of <paramref name="seconds"/> holds at <paramref name="fps"/>: <c>ceil(seconds × fps)</c>, at
    /// least one. A frame is the instant its picture shows, so a 15 s window at 60 fps is frames 0..899, the last
    /// one 1/60 s before the end. A product that lands a hair above a whole number (<c>15.000000001 × 60</c>) is
    /// read as that whole number, not one frame more.
    /// </summary>
    public static int FramesIn(double seconds, int fps)
    {
        if (!double.IsFinite(seconds) || seconds <= 0)
            return 1;
        double exact = seconds * fps;
        double rounded = Math.Round(exact);
        double frames = Math.Abs(exact - rounded) < 1e-6 ? rounded : Math.Ceiling(exact);
        return (int)Math.Clamp(frames, 1, int.MaxValue);
    }

    /// <summary>
    /// Whole frames of pre-roll before a window starting at <paramref name="start"/>: the wanted
    /// <paramref name="prerollSeconds"/> rounded to frames, but never reaching before the demo's first frame. Whole
    /// frames so the playhead lands EXACTLY on <paramref name="start"/> at window frame 0 (origin = start − k/fps).
    /// </summary>
    public static int PrerollFrames(double start, double prerollSeconds, int fps)
    {
        if (!double.IsFinite(start) || start <= 0 || !double.IsFinite(prerollSeconds) || prerollSeconds <= 0)
            return 0;
        int wanted = (int)Math.Round(prerollSeconds * fps);
        int available = (int)Math.Floor(start * fps + 1e-9);
        return Math.Max(0, Math.Min(wanted, available));
    }

    /// <summary>
    /// Frames after which the server's fixed tick and the capture's frames line up again: a 72 Hz tick under 60 fps
    /// runs 6 ticks every 5 frames, so the phase repeats every 5 frames. The capture starts its seek on a multiple
    /// of this (counted from the replay's first frame), so the tick boundaries fall at the same place inside the
    /// clip whatever frame the replay happened to become ready on. 1 when the tick is not a whole rate.
    /// </summary>
    public static int TickPhasePeriod(int fps, double tickSeconds)
    {
        if (fps <= 0 || !double.IsFinite(tickSeconds) || tickSeconds <= 0)
            return 1;
        double hz = 1.0 / tickSeconds;
        long tickHz = (long)Math.Round(hz);
        if (tickHz <= 0 || Math.Abs(hz - tickHz) > 1e-3)
            return 1;
        long g = Gcd(fps, tickHz);
        return (int)(fps / g);
    }

    /// <summary>Shortest whole number of movie frames that consumes whole Godot mixer blocks.</summary>
    public static int AudioPhasePeriod(int fps, int mixRate)
    {
        const int block = 512;
        return (int)(block / Gcd(block, mixRate / fps));
    }

    private static long Gcd(long a, long b)
    {
        while (b != 0)
            (a, b) = (b, a % b);
        return Math.Abs(a);
    }
}
