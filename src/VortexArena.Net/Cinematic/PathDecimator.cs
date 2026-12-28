// Camera paths (T75) — record-by-flying: turn a densely sampled flight into a few keyframes.
//
// Design note. `campath_record` samples the presented camera at N Hz of demo time while the author flies; a
// 30 Hz minute is 1800 poses, far too many to edit. Ramer-Douglas-Peucker keeps the samples the flight cannot be
// reconstructed without: on a span [a, b] it interpolates every inner sample from the endpoints (position linearly
// in time, orientation by slerp, fov linearly) and splits at the worst one if its error exceeds the tolerance.
// The error is normalised per channel — position in units against posTolerance, orientation in degrees against
// angleTolerance (fov folded in as degrees) — so one number decides.
//
// RDP's straight-line reconstruction is not what plays back: the keys are joined by a Catmull-Rom curve, which can
// overshoot between keys that the line fit accepted. So a second pass evaluates the ACTUAL path through the kept
// keys at every sample time and re-inserts the worst sample until every sample is within tolerance (bounded
// passes; each pass is linear in the samples). What the author flew is then what plays, within the tolerance, at
// every recorded instant.
using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Net.Camera;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75] One recorded camera sample (demo time + pose).</summary>
public readonly record struct PathSample(double Time, Vector3 Position, Vector3 Angles, float Fov);

/// <summary>[T75] Decimation of a recorded flight into keyframes.</summary>
public static class PathDecimator
{
    /// <summary>Default position tolerance, Quake units (about a player's foot).</summary>
    public const float DefaultPositionTolerance = 4f;

    /// <summary>Default orientation tolerance, degrees.</summary>
    public const float DefaultAngleTolerance = 1.5f;

    /// <summary>Upper bound on the spline-refinement passes (each adds at least one key).</summary>
    public const int MaxRefinePasses = 256;

    /// <summary>
    /// The indices of <paramref name="samples"/> (ascending strictly in time) to keep as keyframes: always the
    /// first and last, plus what RDP and the spline check need for every sample to be within
    /// <paramref name="posTolerance"/> units and <paramref name="angleTolerance"/> degrees of the played path.
    /// </summary>
    public static List<int> Decimate(IReadOnlyList<PathSample> samples, float posTolerance = DefaultPositionTolerance,
        float angleTolerance = DefaultAngleTolerance)
    {
        ArgumentNullException.ThrowIfNull(samples);
        posTolerance = posTolerance > 0f && float.IsFinite(posTolerance) ? posTolerance : DefaultPositionTolerance;
        angleTolerance = angleTolerance > 0f && float.IsFinite(angleTolerance) ? angleTolerance : DefaultAngleTolerance;
        int n = samples.Count;
        var keep = new List<int>();
        if (n == 0)
            return keep;
        if (n == 1)
        {
            keep.Add(0);
            return keep;
        }

        var marked = new bool[n];
        marked[0] = marked[n - 1] = true;
        // Iterative RDP (an explicit stack: a long straight-then-wiggly flight must not recurse thousands deep).
        var stack = new Stack<(int A, int B)>();
        stack.Push((0, n - 1));
        while (stack.Count > 0)
        {
            (int a, int b) = stack.Pop();
            if (b - a < 2)
                continue;
            int worst = -1;
            float worstErr = 1f;
            for (int i = a + 1; i < b; i++)
            {
                float err = LineError(samples[a], samples[b], samples[i], posTolerance, angleTolerance);
                if (err > worstErr)
                {
                    worstErr = err;
                    worst = i;
                }
            }
            if (worst < 0)
                continue;
            marked[worst] = true;
            stack.Push((a, worst));
            stack.Push((worst, b));
        }

        // Spline refinement: what plays is the Catmull-Rom through the kept keys, not the line RDP judged.
        // Each pass marks the worst out-of-tolerance sample of EVERY segment between kept keys, so the pass count
        // stays small even for a long flight.
        var ctx = new ShotContext(0, EmptyEntitySampler.Instance, CinematicEnvironment.Default, EmptyScript, 0);
        for (int pass = 0; pass < MaxRefinePasses; pass++)
        {
            List<PoseKey> keys = ToKeys(samples, Indices(marked));
            bool added = false;
            int worst = -1;
            float worstErr = 1f;
            for (int i = 0; i < n; i++)
            {
                if (marked[i])
                {
                    // A kept key closes the segment before it.
                    if (worst >= 0)
                    {
                        marked[worst] = true;
                        added = true;
                    }
                    worst = -1;
                    worstErr = 1f;
                    continue;
                }
                if (CinematicPathSource.EvaluatePath(keys, samples[i].Time, ctx) is not { } p)
                    continue;
                float err = Error(p.Origin, p.Angles, p.Fov, samples[i], posTolerance, angleTolerance);
                if (err > worstErr)
                {
                    worstErr = err;
                    worst = i;
                }
            }
            if (!added)
                break;
        }

        return Indices(marked);
    }

    /// <summary>Keyframes for the kept samples (linear ease: a flown path has its own pacing in the key spacing).</summary>
    public static List<PoseKey> ToKeys(IReadOnlyList<PathSample> samples, IReadOnlyList<int> indices)
    {
        var keys = new List<PoseKey>(indices.Count);
        foreach (int i in indices)
        {
            PathSample s = samples[i];
            keys.Add(new PoseKey { Time = s.Time, Position = s.Position, Angles = s.Angles, Fov = s.Fov });
        }
        return keys;
    }

    private static readonly CinematicScript EmptyScript = new();

    private static List<int> Indices(bool[] marked)
    {
        var list = new List<int>();
        for (int i = 0; i < marked.Length; i++)
            if (marked[i])
                list.Add(i);
        return list;
    }

    private static float LineError(in PathSample a, in PathSample b, in PathSample s, float posTol, float angTol)
    {
        double span = b.Time - a.Time;
        float u = span > 0 ? (float)Math.Clamp((s.Time - a.Time) / span, 0, 1) : 0f;
        Vector3 p = Vector3.Lerp(a.Position, b.Position, u);
        Vector3 ang = CinematicMath.SlerpAngles(a.Angles, b.Angles, u);
        float fov = CinematicMath.LerpFov(a.Fov, b.Fov, u);
        return Error(p, ang, fov, s, posTol, angTol);
    }

    /// <summary>The larger of the normalised position and orientation (+fov) errors; above 1 = out of tolerance.</summary>
    private static float Error(Vector3 pos, Vector3 ang, float fov, in PathSample s, float posTol, float angTol)
    {
        float dp = Vector3.Distance(pos, s.Position) / posTol;
        float da = (CinematicMath.AngleBetween(ang, s.Angles) + Math.Abs(fov - s.Fov)) / angTol;
        float e = Math.Max(dp, da);
        return float.IsFinite(e) ? e : float.MaxValue;
    }
}
