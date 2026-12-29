using System;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// The timing of a MSG_CENTER_KILL (QC <c>centerprint_Kill</c> → <c>centerprint_Add(id, "", 0, 0)</c>): the line is
/// not deleted but re-armed to fade out over <c>min(5, fade_out)</c> seconds. Godot-free so the [T76] replay case is
/// unit-tested: a seek's silent rebuild replays a kill that happened <c>ageSeconds</c> before the target, and the
/// fade must be measured from THAT instant. Timed from "now" instead, a countdown pushed at T−4 s and killed at
/// T−3 s came back after <c>demo_seek T</c> and faded out again, though linear playback showed nothing at T.
/// </summary>
public static class CenterPrintKillTiming
{
    /// <summary>When the killed line's fade starts and ends on the panel clock, and whether it is already gone at
    /// <paramref name="now"/> (the caller drops it instead of drawing a fade that finished in the past).</summary>
    public static (double StartTime, double ExpireTime, double Fade, bool Gone) Compute(double now, double fadeOut,
        double ageSeconds = 0)
    {
        double fade = System.Math.Min(5.0, double.IsFinite(fadeOut) ? System.Math.Max(0.0, fadeOut) : 0.0);
        double age = double.IsFinite(ageSeconds) && ageSeconds > 0 ? ageSeconds : 0;
        double killedAt = now - age;
        // QC start_time=0 → past fade-in, so the alpha is driven by the fade-out alone.
        double expire = killedAt + fade;
        return (killedAt - fade, expire, fade, expire <= now && age > 0);
    }
}
