// Camera paths (T75) — the interpolation primitives of a cinematic script, Godot-free.
//
// Design note (planning/specs/cinematic-playback-scripts.md §4, locked 2026-06-13): position follows a Catmull-Rom
// spline through the keyframes, orientation slerps between keys, and each key eases the parameter of the segment
// that leaves it. Two refinements of the textbook formulas, both because keyframes are placed in DEMO TIME and are
// not evenly spaced:
//
//   * The spline is the non-uniform (time-aware) Catmull-Rom: the tangent at key i is the finite difference
//     (p[i+1] − p[i−1]) / (t[i+1] − t[i−1]) in units per second, and each segment is a cubic Hermite scaled by its
//     own duration. With evenly spaced keys it is exactly the uniform Catmull-Rom; with uneven ones the camera's
//     VELOCITY stays continuous across a key, where the uniform form would jerk the speed at every key whose
//     neighbours are not the same distance away in time.
//   * Endpoints use a phantom key mirrored in time and duplicated in position (the spec's "endpoints duplicated"),
//     which gives the first and last segment half the secant as their end tangent, as uniform Catmull-Rom does.
using System;
using System.Numerics;
using VortexArena.Net.Camera;

namespace VortexArena.Net.Cinematic;

/// <summary>
/// [T75] How the segment that LEAVES a keyframe is paced (CSS naming: "in" = slow start, "out" = slow end). The
/// ease shapes the segment parameter before position, orientation and fov are interpolated, so a key with
/// <see cref="EaseInOut"/> starts and ends its segment at rest.
/// </summary>
public enum KeyEase : byte
{
    Linear = 0,
    EaseIn = 1,
    EaseOut = 2,
    EaseInOut = 3,
}

/// <summary>[T75] The pure math under <see cref="CinematicScript.EvaluateAt"/>: easing, the time-aware spline, slerp.</summary>
public static class CinematicMath
{
    /// <summary>Apply <paramref name="ease"/> to a segment parameter (clamped to [0, 1]; NaN reads as 0).</summary>
    public static float Ease(KeyEase ease, float u)
    {
        if (!(u > 0f)) return 0f;
        if (u >= 1f) return 1f;
        return ease switch
        {
            KeyEase.EaseIn => u * u,
            KeyEase.EaseOut => 1f - (1f - u) * (1f - u),
            KeyEase.EaseInOut => u * u * (3f - 2f * u),
            _ => u,
        };
    }

    /// <summary>
    /// The time-aware Catmull-Rom between <paramref name="p1"/> (at <paramref name="t1"/>) and <paramref name="p2"/>
    /// (at <paramref name="t2"/>), with neighbours <paramref name="p0"/>/<paramref name="t0"/> and
    /// <paramref name="p3"/>/<paramref name="t3"/>, at segment parameter <paramref name="u"/> ∈ [0, 1]. Times must
    /// ascend strictly (t0 &lt; t1 &lt; t2 &lt; t3); a phantom endpoint is built by <see cref="PhantomBefore"/>/<see cref="PhantomAfter"/>.
    /// </summary>
    public static Vector3 CatmullRom(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
        double t0, double t1, double t2, double t3, float u)
    {
        double d = t2 - t1;
        if (!(d > 0))
            return p1;
        Vector3 m1 = (p2 - p0) * (float)(d / Math.Max(t2 - t0, 1e-9)); // tangent at p1, already scaled by d
        Vector3 m2 = (p3 - p1) * (float)(d / Math.Max(t3 - t1, 1e-9));
        float u2 = u * u, u3 = u2 * u;
        float h00 = 2f * u3 - 3f * u2 + 1f;
        float h10 = u3 - 2f * u2 + u;
        float h01 = -2f * u3 + 3f * u2;
        float h11 = u3 - u2;
        return h00 * p1 + h10 * m1 + h01 * p2 + h11 * m2;
    }

    /// <summary>
    /// The phantom key before the first one: the second key reflected through the first, in space and in time, so
    /// the path leaves its first key at the velocity of the first segment (a straight constant-speed run is
    /// reproduced exactly by its two end keys). Spec §4 said "endpoints duplicated"; a duplicated end halves the end
    /// velocity, which bends every recorded fly-through at both ends and costs the decimator extra keys there. A slow
    /// start is still one word away: <see cref="KeyEase.EaseIn"/> on the first key.
    /// </summary>
    public static (Vector3 P, double T) PhantomBefore(Vector3 first, double tFirst, Vector3 second, double tSecond)
        => (2f * first - second, tFirst - (tSecond - tFirst));

    /// <summary>The phantom key after the last one: the one before reflected through it (see
    /// <see cref="PhantomBefore"/>).</summary>
    public static (Vector3 P, double T) PhantomAfter(Vector3 last, double tLast, Vector3 before, double tBefore)
        => (2f * last - before, tLast + (tLast - tBefore));

    /// <summary>
    /// Slerp two view-angle sets through quaternions (shortest arc, never an Euler lerp: 350° → 10° turns 20°).
    /// Returns angles folded into (−180, 180].
    /// </summary>
    public static Vector3 SlerpAngles(Vector3 a, Vector3 b, float t)
        => ViewPose.AnglesFromRotation(Quaternion.Slerp(new ViewPose(Vector3.Zero, a).ToRotation(),
            new ViewPose(Vector3.Zero, b).ToRotation(), Math.Clamp(t, 0f, 1f)));

    /// <summary>Interpolate two fovs where 0 means "the viewer's own": a side without one borrows the other's, so
    /// a key that sets a fov is eased into instead of popping; both 0 stays 0 (the same rule as ViewPose.Blend).</summary>
    public static float LerpFov(float a, float b, float t)
    {
        if (a <= 0f && b <= 0f) return 0f;
        float fa = a > 0f ? a : b;
        float fb = b > 0f ? b : a;
        return fa + (fb - fa) * Math.Clamp(t, 0f, 1f);
    }

    /// <summary>The angle in degrees between two orientations (0 … 180), through their quaternions.</summary>
    public static float AngleBetween(Vector3 anglesA, Vector3 anglesB)
    {
        Quaternion qa = new ViewPose(Vector3.Zero, anglesA).ToRotation();
        Quaternion qb = new ViewPose(Vector3.Zero, anglesB).ToRotation();
        float dot = Math.Abs(Quaternion.Dot(qa, qb));
        return 2f * MathF.Acos(Math.Clamp(dot, -1f, 1f)) * (180f / MathF.PI);
    }
}
