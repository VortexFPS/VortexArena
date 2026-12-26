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

    // A roof frieze may straddle multiple horizontal brush courses. Split
    // at each vertex elevation and intersect their supported intervals. A
    // gap at any level, even a narrow reveal in the middle, remains a gap.
    public static List<(Vector3 A, Vector3 B)> StackedStrips(InterpretedSurfaceRun wall, float z, float height)
    {
        var levels = new SortedSet<float> { z, z+height };
        foreach (var poly in wall.Polygons)
            foreach (var p in poly)
                if (p.Z>z && p.Z<z+height) levels.Add(p.Z);
        if (levels.Count==2) return Strips(wall,z,height);
        var axis=Vector3.Normalize(wall.FootEnd-wall.FootStart);
        float bottom=z;
        List<(Vector3 A,Vector3 B)>? common=null;
        foreach (float high in levels)
        {
            if (high<=bottom) continue;
            var row=Strips(wall,bottom,high-bottom);
            if (common==null) common=row;
            else
            {
                var overlap=new List<(Vector3,Vector3)>();
                int j=0;
                foreach(var (a,b) in common)
                {
                    float width=Vector3.Dot(b-a,axis);
                    while (j<row.Count && Vector3.Dot(row[j].B-a,axis)<=0) j++;
                    for(int i=j;i<row.Count;i++)
                    {
                        float lo=Math.Max(0,Vector3.Dot(row[i].A-a,axis));
                        if (lo>=width) break;
                        float hi=Math.Min(width,Vector3.Dot(row[i].B-a,axis));
                        if (hi>lo) overlap.Add((a+axis*lo,a+axis*hi));
                    }
                }
                common=overlap;
            }
            if (common.Count==0) break;
            bottom=high;
        }
        return common ?? [];
    }

    /// <summary>
    /// Intersect horizontal floor contacts with supported runs of wall, preserving gaps
    /// such as stairwells. Include the base level only if there is no ordinary skirting.
    /// </summary>
    public static IEnumerable<(Vector3 A, Vector3 B)> LandingStrips(InterpretedSurfaceRun wall,
        IReadOnlyList<InterpretedSurfaceRun> floors, float height, bool includeFoot = false, bool underside = false)
    {
        if (wall.IsPatch || wall.Height < 28 || Math.Abs(wall.Normal.Z) > .001f || wall.SpanLength < 1) yield break;
        var right = Vector3.Normalize(wall.FootEnd - wall.FootStart);
        var contacts = new List<(float Z, float Start, float End)>();
        foreach (var floor in floors)
        {
            var low = floor.BoundsMin;
            var high = floor.BoundsMax;
            float facing = underside ? -1 : 1;
            if (floor.IsPatch || floor.Class != (underside ? SurfaceClass.Ceiling : SurfaceClass.Floor) ||
                floor.Normal.Z * facing < .99999f || (underside && Math.Abs(low.Z - wall.FootStart.Z) > .05f) ||
                high.Z - low.Z >= .05f || low.Z > wall.HeadStart.Z - 28 + .05f || high.Z < wall.FootStart.Z - .05f ||
                (!includeFoot && low.Z < wall.FootStart.Z + height + 1) ||
                low.X > wall.BoundsMax.X + .05f || high.X < wall.BoundsMin.X - .05f ||
                low.Y > wall.BoundsMax.Y + .05f || high.Y < wall.BoundsMin.Y - .05f) continue;
            foreach (var poly in floor.Polygons)
            {
                if (poly.Length < 3) continue;
                for (int k = 0; k < poly.Length; k++)
                {
                    var b = poly[(k + 1) % poly.Length];
                    var p = poly[k] - wall.FootStart;
                    var q = b - wall.FootStart;
                    if (Math.Abs(Vector3.Dot(p, wall.Normal)) > .05f ||
                        Math.Abs(Vector3.Dot(q, wall.Normal)) > .05f ||
                        Math.Abs(p.Z - q.Z) > .05f) continue;
                    float t = Vector3.Dot(p, right), u = Vector3.Dot(q, right);
                    float start = Math.Max(0, Math.Min(t, u)), end = Math.Min(wall.SpanLength, Math.Max(t, u));
                    // The deck projects into the room. A soffit runs the other way.
                    if (end <= start) continue;
                    foreach (var v in poly)
                    {
                        if (Vector3.Dot(v - b, wall.Normal) * facing <= .1f) continue;
                        contacts.Add((MathF.Round(b.Z * 16) / 16, start, end));
                        break;
                    }
                }
            }
        }

        contacts.Sort();
        float last = float.NaN;
        List<(Vector3 A, Vector3 B)> supported = [];
        for (int i = 0; i < contacts.Count; i++)
        {
            var (z, start, end) = contacts[i];
            while (i + 1 < contacts.Count && contacts[i + 1].Z == z && contacts[i + 1].Start <= end + .125f)
                end = Math.Max(end, contacts[++i].End);
            if (z != last) supported = Strips(wall, z, height);
            last = z;
            var origin = wall.FootStart with { Z = z };
            foreach (var (a, b) in supported)
            {
                float lo = Math.Max(start, Vector3.Dot(a - origin, right));
                float hi = Math.Min(end, Vector3.Dot(b - origin, right));
                if (hi > lo) yield return (origin + right * lo, origin + right * hi);
            }
        }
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

        // A sloping top can also be made from several interlocking wedges. Only
        // bridge two existing landings, with a real top edge and a fully backed
        // section between them. An internal diagonal in a tessellated wall alone
        // is insufficient.
        foreach (var poly in wall.Polygons)
        for (int j = 0; j < poly.Length; j++)
        {
            var a = poly[j] - Vector3.UnitZ * height;
            var b = poly[(j + 1) % poly.Length] - Vector3.UnitZ * height;
            float span = Vector3.Dot(b - a, along), rise = Math.Abs(b.Z - a.Z);
            if (span < 0) (a, b, span) = (b, a, -span);
            if (span < 32 || rise < 4 || rise > span) continue;
            int left = -1, right = -1;
            for (int i = 0; i < levelCount; i++)
            {
                if (Vector3.DistanceSquared(strips[i].B, a) < .25f) left = i;
                if (Vector3.DistanceSquared(strips[i].A, b) < .25f) right = i;
            }
            if (left < 0 || right < 0 || strips.Any(s =>
                Vector3.DistanceSquared(s.A, a) < .25f && Vector3.DistanceSquared(s.B, b) < .25f)) continue;
            if (!clear(a, b) || !BackedSlope(wall, a, b, along, span, height)) continue;
            strips[left] = (strips[left].A, a);
            strips[right] = (b, strips[right].B);
            strips.Add((a, b));
        }
    }

    // Split at every change in the polygon boundaries. Within each span, the
    // contributing convex polygons have linear top and bottom edges. A wall
    // touching only the end of a span cannot supply its missing backing.
    private static bool BackedSlope(InterpretedSurfaceRun wall, Vector3 a, Vector3 b,
        Vector3 along, float span, float height)
    {
        var cuts = new SortedSet<float> { 0, span };
        var faces = new List<(float Min, float Max, Vector3[] Poly)>();
        foreach (var poly in wall.Polygons)
        {
            float min = float.PositiveInfinity, max = float.NegativeInfinity;
            foreach (var p in poly)
            {
                float t = Vector3.Dot(p - a, along);
                min = Math.Min(min, t);
                max = Math.Max(max, t);
                if (t > 0 && t < span) cuts.Add(t);
            }
            if (min < span && max > 0) faces.Add((min, max, poly));
        }
        var intervals = new List<(float Min, float Max)>();
        float start = 0;
        foreach (float end in cuts)
        {
            if (end - start < .05f) continue;
            for (int i = 0; i <= 2; i++)
            {
                var pt = Vector3.Lerp(a, b, (start + (end - start) * i * .5f) / span);
                intervals.Clear();
                foreach (var f in faces)
                {
                    if (f.Min > start + .05f || f.Max < end - .05f) continue;
                    var section = Section(f.Poly, pt, Vector3.UnitZ, along);
                    if (section.Min <= section.Max) intervals.Add(section);
                }
                intervals.Sort();
                float top = 0;
                foreach (var section in intervals)
                {
                    if (section.Min > top + .05f) break;
                    top = Math.Max(top, section.Max);
                }
                if (Math.Abs(top - height) > .05f) return false;
            }
            start = end;
        }
        return true;
    }

    private static (float Min, float Max) Section(Vector3[] poly, Vector3 origin, Vector3 right,
        Vector3? sliceNormal = null)
    {
        float min = float.PositiveInfinity, max = float.NegativeInfinity;
        for (int i = 0; i < poly.Length; i++)
        {
            Vector3 a = poly[i] - origin;
            Vector3 b = poly[(i + 1) % poly.Length] - origin;
            float da = sliceNormal is { } n ? Vector3.Dot(a, n) : a.Z;
            if (MathF.Abs(da) > 0.05f)
            {
                float db = sliceNormal is { } normal ? Vector3.Dot(b, normal) : b.Z;
                if (da * db >= 0) continue;
                a = Vector3.Lerp(a, b, da / (da - db));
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
