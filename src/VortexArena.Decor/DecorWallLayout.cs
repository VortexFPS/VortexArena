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

    // Coplanar merging can give a balcony and the taller wall beyond it one
    // bounding box. Subtract the wall above each lower horizontal top edge.
    internal static IEnumerable<(Vector3 A, Vector3 B)> LowerLedges(InterpretedSurfaceRun wall, float height)
    {
        if (wall.Polygons.Count < 2 || Math.Abs(wall.Normal.Z) > .001f) yield break;
        var right = Vector3.Normalize(wall.FootEnd - wall.FootStart);
        var levels = new SortedSet<float>();
        foreach (var poly in wall.Polygons)
        {
            if (poly.Length < 3) continue;
            float top = poly.Max(p => p.Z);
            if (top < wall.HeadStart.Z - .1f && top >= wall.FootStart.Z + height &&
                poly.Count(p => Math.Abs(p.Z - top) < .05f) >= 2)
                levels.Add(MathF.Round(top * 16) / 16);
        }
        foreach (float top in levels)
        {
            var above = wall.FootStart with { Z = top + .125f };
            var occupied = wall.Polygons.Select(p => Section(p, above, right))
                .Where(c => c.Max > c.Min).OrderBy(c => c.Min).ToArray();
            var origin = above with { Z = top - height };
            foreach (var (a, b) in Strips(wall, origin.Z, height))
            {
                float start = Vector3.Dot(a - origin, right), end = Vector3.Dot(b - origin, right);
                foreach (var cut in occupied)
                {
                    if (cut.Min >= end) break;
                    if (cut.Min > start) yield return (origin + right * start, origin + right * cut.Min);
                    start = Math.Max(start, cut.Max);
                }
                if (start < end) yield return (origin + right * start, b);
            }
        }
    }

    // A ramp fascia has two vertical ends and parallel top and bottom edges.
    // Only continue an existing level coping. A diagonal cut in a wall is insufficient.
    internal static void AppendRampReturns(InterpretedSurfaceRun wall, float height,
        List<(Vector3 A, Vector3 B)> strips, Func<Vector3, Vector3, bool> clear)
    {
        int levelCount = strips.Count;
        if (levelCount == 0 || wall.Polygons.Count < 2 || Math.Abs(wall.Normal.Z) > .001f) return;
        var along = Vector3.Normalize(wall.FootEnd - wall.FootStart);
        foreach (var poly in wall.Polygons)
        {
            if (poly.Length != 4) continue;
            var corners = poly.OrderBy(v => Vector3.Dot(v, along)).ToArray();
            static bool End(Vector3 a, Vector3 b) =>
                Vector3.DistanceSquared(a, b with { Z = a.Z }) < .0001f;
            if (!End(corners[0], corners[1]) || !End(corners[2], corners[3])) continue;
            float depth = Math.Abs(corners[0].Z - corners[1].Z);
            if (depth < height + 1 || Math.Abs(Math.Abs(corners[2].Z - corners[3].Z) - depth) > .05f) continue;
            var a = corners[0] with { Z = Math.Max(corners[0].Z, corners[1].Z) - height };
            var b = corners[2] with { Z = Math.Max(corners[2].Z, corners[3].Z) - height };
            float span = Vector3.Dot(b - a, along), rise = Math.Abs(b.Z - a.Z);
            if (span < 32 || rise < 4 || rise > span || !clear(a, b)) continue;

            // The section just above the ledge clips a fraction into the incline.
            // Restore the exact station shared by the two source polygons.
            bool attached = false;
            for (int i = 0; i < levelCount; i++)
            {
                var (left, right) = strips[i];
                if (Vector3.DistanceSquared(right, a) < .25f)
                {
                    strips[i] = (left, a);
                    attached = true;
                }
                if (Vector3.DistanceSquared(left, b) < .25f)
                {
                    strips[i] = (b, right);
                    attached = true;
                }
            }
            if (attached) strips.Add((a, b));
        }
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
