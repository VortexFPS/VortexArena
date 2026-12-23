using System.Numerics;

namespace VortexArena.Decor;

public sealed partial class DecorMaskFrame
{
    /// <summary>
    /// A floor, a wall or a curve often runs on from one face into the next. Each face holds its light at the middle of its own samples,
    /// so the last values on either side of the seam belong to two places, and a lamp nearby makes the seam show as a line. Give both the
    /// value at the seam itself.
    /// </summary>
    internal static Vector4[]?[] Weld(DecorMaskFrame?[] frames, Vector4[]?[] light, Func<Vector3, Vector3, bool> blocked)
    {
        var welded = light.Select(l => (Vector4[]?)l?.Clone()).ToArray();
        var touching = Touching(frames);
        Parallel.For(0, frames.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, s =>
        {
            if (touching[s] is not { } others) return;
            var one = frames[s]!;
            for (int i = 0; i < one._samples.Length; i++)
            {
                if (one._hidden[i] || !one.Outer(i)) continue;
                var (p, n) = one._samples[i];
                Vector4 sum = default;
                float total = 0, pull = 0;
                foreach (int t in others)
                {
                    var two = frames[t]!;
                    // Nothing on the far face lies within reach of this sample.
                    float gap = Vector3.Distance(p, Vector3.Clamp(p, two.Run.BoundsMin, two.Run.BoundsMax));
                    if (gap > Furthest || gap > 1.1f * one.Half(i).Length() + 1) continue;
                    for (int j = 0; j < two._samples.Length; j++)
                    {
                        if (two._hidden[j] || !two.Outer(j)) continue;
                        var (q, m) = two._samples[j];
                        var way = q - p;
                        float far = way.Length();
                        if (far is < .01f or > Furthest * 2 || Vector3.Dot(n, m) < .85f || MathF.Abs(Vector3.Dot(way, n + m)) * .5f > far * .1f + 1
                            || !one.Leaves(i, way) || !two.Leaves(j, -way)) continue;
                        float here = one.Reach(i, way / far), there = two.Reach(j, way / far);
                        // 1 where the two samples touch, 0 where another one fits in between.
                        float near = Math.Clamp(2 - far / (here + there), 0, 1);
                        if (near < .05f || blocked(p + n * 2, q + m * 2)) continue;
                        sum += light[t]![j] * near;
                        total += near;
                        pull = MathF.Max(pull, near * here / (here + there));
                    }
                }
                if (total > 0) welded[s]![i] = Vector4.Lerp(light[s]![i], sum / total, pull);
            }
        });
        return welded;
    }

    // Samples of long, thin faces stand far apart. Beyond this the two say nothing about each other.
    private const float Furthest = 96;

    /// <summary>Half the way from sample to sample along the rows and the columns.</summary>
    private (Vector3 U, Vector3 V) Pitch(int i)
    {
        int x = i % _res, y = i / _res;
        int a = x > 0 ? i - 1 : i, b = x < _res - 1 ? i + 1 : i, c = y > 0 ? i - _res : i, d = y < _res - 1 ? i + _res : i;
        return ((_samples[b].Position - _samples[a].Position) / (2 * (b - a)), (_samples[d].Position - _samples[c].Position) / (2 * (d - c) / _res));
    }

    private bool Outer(int i) => i % _res is var x && i / _res is var y && (x == 0 || y == 0 || x == _res - 1 || y == _res - 1);

    /// <summary>Whether the next thing in that direction is the edge of the face, and not another of its samples.</summary>
    private bool Leaves(int i, Vector3 way)
    {
        var (u, v) = Pitch(i);
        float a = Vector3.Dot(way, u) / MathF.Max(.01f, u.LengthSquared()), b = Vector3.Dot(way, v) / MathF.Max(.01f, v.LengthSquared());
        return MathF.Abs(a) > MathF.Abs(b) ? i % _res == (a > 0 ? _res - 1 : 0) : i / _res == (b > 0 ? _res - 1 : 0);
    }

    private Vector3 Half(int i)
    {
        var (u, v) = Pitch(i);
        return Vector3.Abs(u) + Vector3.Abs(v);
    }

    /// <summary>How far the part of the face that a sample stands for extends from its middle in one direction.</summary>
    private float Reach(int i, Vector3 way)
    {
        var (u, v) = Pitch(i);
        float most = 0;
        if (u.LengthSquared() is > .01f and var uu) most = MathF.Abs(Vector3.Dot(way, u)) / uu;
        if (v.LengthSquared() is > .01f and var vv) most = MathF.Max(most, MathF.Abs(Vector3.Dot(way, v)) / vv);
        return most > 0 ? MathF.Min(Furthest, 1 / most) : .5f;
    }

    private static List<int>?[] Touching(DecorMaskFrame?[] frames)
    {
        var found = new List<int>?[frames.Length];
        var order = Enumerable.Range(0, frames.Length).Where(i => frames[i] != null).OrderBy(i => frames[i]!.Run.BoundsMin.X).ToArray();
        for (int a = 0; a < order.Length; a++)
        {
            var one = frames[order[a]]!.Run;
            for (int b = a + 1; b < order.Length; b++)
            {
                var two = frames[order[b]]!.Run;
                if (two.BoundsMin.X > one.BoundsMax.X + 1) break;
                if (two.BoundsMin.Y > one.BoundsMax.Y + 1 || two.BoundsMax.Y < one.BoundsMin.Y - 1
                    || two.BoundsMin.Z > one.BoundsMax.Z + 1 || two.BoundsMax.Z < one.BoundsMin.Z - 1
                    || Vector3.Dot(one.Normal, two.Normal) < .5f) continue;
                (found[order[a]] ??= []).Add(order[b]);
                (found[order[b]] ??= []).Add(order[a]);
            }
        }
        return found;
    }
}
