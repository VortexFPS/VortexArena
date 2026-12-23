using Godot;
using VortexArena.Common.Presentation;

namespace VortexArena.Game.Client;

/// <summary>
/// [T65] The clock client presentation code reads where it used to read <c>Time.GetTicksMsec()</c> directly: light
/// style animation, HUD fades and announcer queues, damage-number lifetimes, antispam windows, cache lifetimes.
/// Outside a video capture it IS that wall clock; under capture it is the drive plan's presentation clock
/// (<see cref="PresentationDeterminism"/>), so frame n of a clip reads the same instant in every render.
/// Timing that only measures performance (profilers, budgets, logs) keeps the real clock on purpose.
/// </summary>
public static class VisualClock
{
    /// <summary>Seconds (wall since engine start, or the capture clock).</summary>
    public static double Seconds => PresentationDeterminism.Seconds(Time.GetTicksMsec() / 1000.0); // capture-audit: the capture clock's wall-clock fallback outside a capture

    /// <summary>Milliseconds (wall since engine start, or the capture clock).</summary>
    public static ulong Msec => PresentationDeterminism.Msec(Time.GetTicksMsec()); // capture-audit: the capture clock's wall-clock fallback outside a capture
}
