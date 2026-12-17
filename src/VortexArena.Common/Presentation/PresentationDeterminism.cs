using System;
using System.Threading;

namespace VortexArena.Common.Presentation;

/// <summary>
/// [T65] The process-wide "this run must render the same frames as every other run" switch
/// (planning/specs/video-capture.md §11.7). A video capture's render child turns it on before the replay boots;
/// nothing else does. While it is on, client presentation code:
/// <list type="bullet">
///   <item>reads time through <see cref="Seconds"/>/<see cref="Msec"/>, which return the CAPTURE clock (a function
///   of the drive frame, not of how long the machine took) instead of the wall clock it passes in;</item>
///   <item>gives every GPU particle system a fixed seed from <see cref="VisualRandom.NextGpuParticleSeed"/>;</item>
///   <item>loads assets synchronously and drains warm queues without a millisecond budget (a budget measured in
///   wall time decides WHICH frame an asset lands on);</item>
///   <item>redraws every HUD panel every frame (the redraw throttle is wall-clock).</item>
/// </list>
/// Godot-free so the clock contract is testable; the game reads it through <c>VisualClock</c>.
/// </summary>
public static class PresentationDeterminism
{
    private static Func<double>? s_clock;

    /// <summary>True in a render child (video capture).</summary>
    public static bool Active { get; private set; }

    /// <summary>
    /// Turn determinism on with <paramref name="clock"/> as the presentation clock (seconds, monotonic, a function
    /// of the frame being rendered). The capture installs <c>CaptureDrivePlan.PresentationSeconds</c>.
    /// </summary>
    public static void Enable(Func<double> clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        Volatile.Write(ref s_clock, clock);
        Active = true;
    }

    /// <summary>Back to wall-clock presentation (tests; a render child never turns it off).</summary>
    public static void Disable()
    {
        Active = false;
        Volatile.Write(ref s_clock, null);
    }

    /// <summary>The presentation time in seconds: the capture clock while <see cref="Active"/>, otherwise
    /// <paramref name="wallSeconds"/> (whatever wall clock the caller used before, so live play is unchanged).</summary>
    public static double Seconds(double wallSeconds) => Volatile.Read(ref s_clock) is { } c ? c() : wallSeconds;

    /// <summary><see cref="Seconds"/> in whole milliseconds, for code written against <c>Time.GetTicksMsec</c>.</summary>
    public static ulong Msec(ulong wallMsec)
    {
        if (Volatile.Read(ref s_clock) is not { } c)
            return wallMsec;
        double s = c();
        return s > 0 && double.IsFinite(s) ? (ulong)System.Math.Round(s * 1000.0) : 0UL;
    }
}
