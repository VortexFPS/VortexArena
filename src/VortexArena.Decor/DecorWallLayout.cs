using System.Numerics;

namespace VortexArena.Decor;

/// <summary>Mounting intervals in the actual brush polygons, in world units along a vertical wall.</summary>
public static class DecorWallLayout
{
    public static List<(Vector3 A, Vector3 B)> Strips(InterpretedSurfaceRun wall, float z, float height)
    {
        var strips = new List<(Vector3 A, Vector3 B)>();
        if (wall.IsPatch || MathF.Abs(wall.Normal.Z) > 0.001f || height <= 0 || wall.SpanLength < 1f) return strips;
        Vector3 origin = wall.FootStart with { Z = z };
        Vector3 right = Vector3.Normalize(wall.FootEnd - wall.FootStart);
        var intervals = new List<(float Start, float End)>();
        if (wall.Polygons.Count == 0) intervals.Add((0, wall.SpanLength));
        foreach (var poly in wall.Polygons)
        {
            // A brush winding is convex. Intersecting both horizontal cross sections guarantees
            // the entire rectangle is backed, even below a raking roof or over a triangular cut.
            var bottom = Section(poly, origin, right);
            var top = Section(poly, origin + Vector3.UnitZ * height, right);
            float lo = MathF.Max(bottom.Min, top.Min);
            float hi = MathF.Min(bottom.Max, top.Max);
            if (hi > lo) intervals.Add((lo, hi));
        }
        intervals.Sort();
        for (int i = 0; i < intervals.Count; i++)
        {
            (float start, float end) = intervals[i];
            while (i + 1 < intervals.Count && intervals[i + 1].Start <= end + 0.125f)
                end = MathF.Max(end, intervals[++i].End);
            strips.Add((origin + right * start, origin + right * end));
        }
        return strips;
    }

    private static (float Min, float Max) Section(Vector3[] poly, Vector3 origin, Vector3 right)
    {
        float min = float.PositiveInfinity, max = float.NegativeInfinity;
        for (int i = 0; i < poly.Length; i++)
        {
            Vector3 a = poly[i] - origin;
            Vector3 b = poly[(i + 1) % poly.Length] - origin;
            if (MathF.Abs(a.Z) > 0.05f)
            {
                if (a.Z * b.Z >= 0) continue;
                a = Vector3.Lerp(a, b, a.Z / (a.Z - b.Z));
            }
            float t = Vector3.Dot(a, right);
            min = MathF.Min(min, t);
            max = MathF.Max(max, t);
        }
        return (min, max);
    }

    // Offset-plane intersection. An isolated cap, hairpin or tiny return must never spike.
    public static Vector3 Miter(Vector3 normal, Vector3 other, float relief, float length)
    {
        float dot = Vector3.Dot(normal, other);
        if (dot is < -0.65f or > 0.9999f) return normal;
        Vector3 miter = (normal + other) / (1f + dot);
        return (miter - normal).Length() * relief < length * 0.48f ? miter : normal;
    }
}
