using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace VortexArena.Decor;

/// <summary>Where one flat surface lies in the plan texture, and the frame its paving is laid out from.</summary>
/// <param name="Origin">Texel at the world origin. A point is at <c>xy / Cell + Origin</c>.</param>
/// <param name="Centre">Middle of the space, where the pattern starts.</param>
/// <param name="Angle">Direction of the walls in radians.</param>
public readonly record struct DecorPlanFrame(Vector2 Origin, Vector2 Centre, float Angle, bool Valid)
{
    /// <summary>Texel (XY) and distance from the centre along and across the walls (ZW) of a point on the surface.</summary>
    public Vector4 At(Vector3 p)
    {
        var (sin, cos) = MathF.SinCos(Angle);
        float x = p.X - Centre.X, y = p.Y - Centre.Y;
        return new(p.X / DecorFloorPlan.Cell + Origin.X, p.Y / DecorFloorPlan.Cell + Origin.Y, x * cos + y * sin, y * cos - x * sin);
    }
}

/// <summary>
/// The plan of all flat floors and ceilings of a map. A paving needs to know where its walls and drops are, or it is
/// only a texture that the walls happen to cut. Each texel holds the distance to the nearest edge (R, half units), whether
/// that edge is a drop (G), half the width of the space around it (B, half units) and the radius of a rose in its middle (A).
/// </summary>
public sealed record DecorFloorPlan(int Width, int Height, byte[] Rgba)
{
    public const float Cell = 8;
    public const int MaxSize = 4096;

    /// <summary>Distance to the nearest edge, and half the width of the space there, at a point with this frame.</summary>
    public (float Edge, float Half) Sample(in DecorPlanFrame frame, Vector3 p)
    {
        var at = frame.At(p);
        int x = (int)MathF.Floor(at.X), y = (int)MathF.Floor(at.Y);
        if (x < 0 || y < 0 || x >= Width || y >= Height) return default;
        int i = (y * Width + x) * 4;
        return (Rgba[i] * .5f, Rgba[i + 2] * .5f);
    }

    // Before and After are the walls that go on round an outer corner at either end.
    private readonly record struct Edge(Vector2 A, Vector2 Along, float Length, Vector2 Inward, bool Drop, Vector2? Before = null, Vector2? After = null);
    private sealed record Region(int[] Runs, bool Up, float Z, float Top)
    {
        public Vector2 Low = new(float.MaxValue), High = new(float.MinValue), Centre;
        public float Angle, Rose;
        public int W, H, X, Y;
        public byte[] Texels = [];
        public bool Kept;
    }

    /// <summary>Draws the plan and returns the frame of every run that has one.</summary>
    internal static (DecorFloorPlan? Plan, Dictionary<int, DecorPlanFrame> Frames) Draw(InterpretedMap map, DecorFieldSampler fields,
        Func<InterpretedSurfaceRun, int> district)
    {
        var runs = map.Surfaces.Where(r => !r.Ignored && !r.IsNatural && (r.Class is SurfaceClass.Floor or SurfaceClass.Ceiling
            && Math.Abs(r.Normal.Z) > .999f && r.BoundsMax.Z - r.BoundsMin.Z < .1f || Dished(r))).ToArray();
        var shapes = runs.Select(r => Shape(r, fields)).ToArray();
        var regions = new List<Region>();
        var levels = new List<(int[] Runs, float Low, float High, int District)>();
        foreach (var level in runs.Select((r, i) => (r, i)).Where(x => !Dished(x.r)).GroupBy(x => (Up: x.r.Normal.Z > 0, Z: MathF.Round(x.r.BoundsMin.Z), District: district(x.r)))
            .OrderBy(g => g.Key.Up).ThenBy(g => g.Key.Z).ThenBy(g => g.Key.District))
        {
            var members = level.Select(x => x.i).ToArray();
            var root = members.ToDictionary(i => i, i => i);
            int Find(int i) => root[i] == i ? i : root[i] = Find(root[i]);
            var seams = new Seams(members.SelectMany(i => shapes[i].Select(p => (i, p))));
            foreach (var (a, b) in seams.Touching()) root[Find(a)] = Find(b);
            foreach (var g in members.GroupBy(Find).OrderBy(g => g.Min()))
                if (level.Key.Up) levels.Add(([.. g.Order()], runs[g.Key].BoundsMin.Z, runs[g.Key].BoundsMin.Z, level.Key.District));
                else if (g.Sum(i => runs[i].Area) >= 4096) regions.Add(new([.. g.Order()], false, runs[g.Key].BoundsMin.Z, runs[g.Key].BoundsMin.Z));
        }
        foreach (var (members, low, high) in JoinSlopes(runs, shapes, levels, district))
            if (members.Sum(i => runs[i].Area) >= 4096) regions.Add(new(members, true, low, high));

        var lines = fields.TrimLines.Where(l => !l.Raking && l.Length > 1 && l.Edge is TrimEdge.Floor or TrimEdge.Ledge or TrimEdge.Ceiling
            && Circuit(l) >= 200).ToLookup(l => (l.Head, (int)MathF.Floor(l.A.Z / 4)));
        Parallel.ForEach(regions,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) },
            region => Survey(region, shapes, lines, fields));

        var kept = regions.Where(r => r.Kept).ToArray();
        if (kept.Length == 0) return (null, []);
        int width = Math.Clamp((int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(kept.Max(r => r.W), Math.Sqrt(kept.Sum(r => (double)r.W * r.H)))), 64, MaxSize);
        int x = 0, y = 0, row = 0;
        foreach (var r in kept.OrderByDescending(r => r.H).ThenByDescending(r => r.W))
        {
            if (r.W > width) { r.Kept = false; continue; }
            if (x + r.W > width) { x = 0; y += row; row = 0; }
            if (y + r.H > MaxSize) { r.Kept = false; continue; }
            (r.X, r.Y) = (x, y);
            x += r.W;
            row = Math.Max(row, r.H);
        }
        int height = y + row;
        var rgba = new byte[width * height * 4];
        var frames = new Dictionary<int, DecorPlanFrame>();
        foreach (var r in kept)
        {
            if (!r.Kept) continue;
            for (int j = 0; j < r.H; j++) Buffer.BlockCopy(r.Texels, j * r.W * 4, rgba, ((r.Y + j) * width + r.X) * 4, r.W * 4);
            var frame = new DecorPlanFrame(new(r.X + Pad - r.Low.X / Cell, r.Y + Pad - r.Low.Y / Cell), r.Centre, r.Angle, true);
            foreach (int i in r.Runs) frames[runs[i].Id] = frame;
        }
        return (new(width, height, rgba), frames);
    }

    private const int Pad = 2;

    // A dish or a threshold: too low to be a ramp. The paving runs on over it.
    private const float DishRise = 24;
    internal static bool Dished(InterpretedSurfaceRun run) => run.Class == SurfaceClass.Slope && !run.IsPatch && !run.IsNatural && !run.Ignored
        && run.Normal.Z is >= .93f and <= .999f && run.BoundsMax.Z - run.BoundsMin.Z <= DishRise;

    /// <summary>
    /// Joins level floors across the low slopes between them. A sunken floor with a sloping rim is one floor to anyone who walks
    /// there, and its parts are often too narrow to show a pattern of their own.
    /// </summary>
    private static IEnumerable<(int[] Runs, float Low, float High)> JoinSlopes(InterpretedSurfaceRun[] runs, IReadOnlyList<Vector3[]>[] shapes,
        List<(int[] Runs, float Low, float High, int District)> levels, Func<InterpretedSurfaceRun, int> district)
    {
        var slopes = Enumerable.Range(0, runs.Length).Where(i => Dished(runs[i])).ToArray();
        if (slopes.Length == 0) return levels.Select(l => (l.Runs, l.Low, l.High));
        foreach (int i in slopes) levels.Add(([i], runs[i].BoundsMin.Z, runs[i].BoundsMax.Z, district(runs[i])));
        var part = new Dictionary<int, int>();
        for (int k = 0; k < levels.Count; k++) foreach (int i in levels[k].Runs) part[i] = k;
        var root = Enumerable.Range(0, levels.Count).ToArray();
        int Find(int k) => root[k] == k ? k : root[k] = Find(root[k]);
        // Only floors near a slope can join, and most of a map is not.
        var near = new HashSet<int>(slopes);
        foreach (int i in slopes)
        for (int j = 0; j < runs.Length; j++)
        {
            var (a, b) = (runs[i], runs[j]);
            if (b.Normal.Z > 0 && !Dished(b) && a.BoundsMin.X <= b.BoundsMax.X + 1 && a.BoundsMax.X >= b.BoundsMin.X - 1 && a.BoundsMin.Y <= b.BoundsMax.Y + 1
                && a.BoundsMax.Y >= b.BoundsMin.Y - 1 && a.BoundsMin.Z <= b.BoundsMax.Z + 1 && a.BoundsMax.Z >= b.BoundsMin.Z - 1) near.Add(j);
        }
        var seams = new Seams(near.Order().SelectMany(i => shapes[i].Select(p => (i, p))));
        foreach (var (a, b) in seams.Touching())
        {
            int x = Find(part[a]), y = Find(part[b]);
            if (x == y || levels[x].District != levels[y].District) continue;
            // A ramp cut into short lengths would climb on for ever.
            float low = Math.Min(levels[x].Low, levels[y].Low), high = Math.Max(levels[x].High, levels[y].High);
            if (high - low > DishRise) continue;
            root[Math.Max(x, y)] = Math.Min(x, y);
            levels[Math.Min(x, y)] = levels[x] with { Low = low, High = high, Runs = [.. levels[x].Runs, .. levels[y].Runs] };
        }
        // A slope that joins no floor is a ramp like any other.
        return Enumerable.Range(0, levels.Count).Where(k => root[k] == k && levels[k].Runs.Any(i => !Dished(runs[i])))
            .Select(k => (levels[k].Runs.Order().ToArray(), levels[k].Low, levels[k].High)).ToArray();
    }

    // The outline of a level floor. A round one is a curve that lies flat, and is cut into small pieces here.
    private static IReadOnlyList<Vector3[]> Shape(InterpretedSurfaceRun run, DecorFieldSampler fields)
    {
        if (!run.IsPatch || !fields.Patches.TryGetValue(run.SourceFaces[0].FaceIndex, out var patch)) return run.Polygons;
        int w = patch.Width / 2 * 4, h = patch.Height / 2 * 4;
        var pieces = new List<Vector3[]>();
        for (int j = 0; j < h; j++)
        for (int i = 0; i < w; i++)
        {
            Vector3 At(int x, int y) => DecorMaskFrame.SamplePatch(patch, x / (float)w, y / (float)h).Position;
            Vector3[] piece = [At(i, j), At(i + 1, j), At(i + 1, j + 1), At(i, j + 1)];
            if (Vector3.Cross(piece[2] - piece[0], piece[3] - piece[1]).LengthSquared() > 4) pieces.Add(piece);
        }
        return pieces;
    }

    // Length of the whole circuit a line belongs to. A crate or a lamp post doesn't get a border of its own.
    private static float Circuit(TrimLine line)
    {
        float sum = line.Length;
        for (var l = line.Next; l != null && l != line && sum < 200; l = l.Next) sum += l.Length;
        for (var l = line.Prev; l != null && l != line && sum < 200; l = l.Prev) sum += l.Length;
        return sum;
    }

    private static void Survey(Region region, IReadOnlyList<Vector3[]>[] shapes, ILookup<(bool, int), TrimLine> lines, DecorFieldSampler fields)
    {
        var polygons = region.Runs.SelectMany(i => shapes[i].Select(p => (i, p))).ToArray();
        foreach (var (_, poly) in polygons)
            foreach (var v in poly)
            {
                region.Low = Vector2.Min(region.Low, new(v.X, v.Y));
                region.High = Vector2.Max(region.High, new(v.X, v.Y));
            }
        region.Low = new(MathF.Floor(region.Low.X / Cell) * Cell, MathF.Floor(region.Low.Y / Cell) * Cell);
        int w = region.W = (int)MathF.Ceiling((region.High.X - region.Low.X) / Cell) + Pad * 2;
        int h = region.H = (int)MathF.Ceiling((region.High.Y - region.Low.Y) / Cell) + Pad * 2;
        if (w > MaxSize || h > MaxSize) return;

        // Only the visible floor counts for the middle and the width of the space.
        bool dished = region.Top - region.Z > .5f;
        var inside = new bool[w * h];
        var height = new float[w * h];
        Array.Fill(height, region.Z);
        foreach (var (_, poly) in polygons) Fill(poly, inside);

        var edges = new List<Edge>();
        for (int k = (int)MathF.Floor(region.Z / 4) - 1; k <= (int)MathF.Floor(region.Top / 4) + 1; k++)
            foreach (var l in lines[(!region.Up, k)])
            {
                if (l.A.Z < region.Z - 1.5f || l.A.Z > region.Top + 1.5f) continue;
                Vector2 a = new(l.A.X, l.A.Y), b = new(l.B.X, l.B.Y);
                var lo = Vector2.Min(a, b);
                var hi = Vector2.Max(a, b);
                if (hi.X < region.Low.X - 1 || hi.Y < region.Low.Y - 1 || lo.X > region.High.X + 1 || lo.Y > region.High.Y + 1) continue;
                if (dished)
                {
                    var at = (((a + b) * .5f + Vector2.Normalize(new(l.Normal.X, l.Normal.Y)) * Cell - region.Low) / Cell);
                    int cell = Math.Clamp((int)at.Y + Pad, 0, h - 1) * w + Math.Clamp((int)at.X + Pad, 0, w - 1);
                    if (!inside[cell] || Math.Abs(height[cell] - l.A.Z) > 4) continue;
                }
                edges.Add(new(a, Vector2.Normalize(b - a), Vector2.Distance(a, b), Vector2.Normalize(new(l.Normal.X, l.Normal.Y)), false));
            }
        float side = region.Up ? 4 : -4;
        foreach (var (a, b, inward, rise, fall) in new Seams(polygons).Outline())
        {
            var along = Vector2.Normalize(b - a);
            float length = Vector2.Distance(a, b);
            int parts = Math.Max(1, (int)MathF.Ceiling(length / 32));
            float from = -1;
            bool drop = false;
            void Flush(float to)
            {
                if (from >= 0 && to - from >= 8) edges.Add(new(a + along * from, along, to - from, inward, drop));
                from = -1;
            }
            for (int i = 0; i < parts; i++)
            {
                var mid = a + along * (length * (i + .5f) / parts);
                float ground = float.Lerp(rise, fall, (i + .5f) / parts);
                Vector3 At(float d) => new(mid + inward * d, ground + side);
                bool seen = !fields.Occupied(At(3)), falls = seen && !fields.Occupied(At(-3)) && !fields.HasTread(new(mid - inward * 3, ground), 1.5f);
                if (!region.Up) falls = false;
                if (from >= 0 && (!seen || falls != drop)) Flush(length * i / parts);
                if (seen && from < 0) (from, drop) = (length * i / parts, falls);
            }
            Flush(length);
        }

        Straighten(edges);
        Mitre(edges);

        const float Far = 127.5f;
        var distance = new float[w * h];
        var nearest = new bool[w * h];
        Array.Fill(distance, Far);
        foreach (var e in edges)
        {
            var end = e.A + e.Along * e.Length;
            var reach = new Vector2(Far);
            var lo = (Vector2.Min(e.A, end) - reach - region.Low) / Cell;
            var hi = (Vector2.Max(e.A, end) + reach - region.Low) / Cell;
            for (int j = Math.Max(0, (int)lo.Y + Pad); j < Math.Min(h, (int)hi.Y + Pad + 1); j++)
            for (int i = Math.Max(0, (int)lo.X + Pad); i < Math.Min(w, (int)hi.X + Pad + 1); i++)
            {
                var p = Point(i, j) - e.A;
                float out_ = Vector2.Dot(p, e.Inward);
                if (out_ < -Cell * 1.5f) continue;
                float t = Vector2.Dot(p, e.Along), over = Math.Max(0, Math.Max(-t, t - e.Length));
                // Borders meet in a mitre round a corner, and square where the wall just stops.
                float d = Math.Max(0, out_);
                if (over > 0 && (t < 0 ? e.Before : e.After) is { } next)
                {
                    // On a round the wall keeps turning after the next piece, so these two lines alone would fall short.
                    var corner = Point(i, j) - (t < 0 ? e.A : end);
                    d = Math.Max(d, Math.Max(Vector2.Dot(corner, next), corner.Length() * .7f));
                }
                else if (out_ < 0 && over > 0) continue;
                else d = Math.Max(d, over);
                if (d < distance[j * w + i]) (distance[j * w + i], nearest[j * w + i]) = (d, e.Drop);
            }
        }

        for (int k = 0; k < inside.Length; k++)
            if (inside[k] && fields.Occupied(new(Point(k % w, k / w), height[k] + side * 2))) inside[k] = false;

        var open = (float[])distance.Clone();

        // A border runs past small recesses, and straight along a wall with shallow pilasters.
        Morph(distance, w, h, 2, false);
        Morph(distance, w, h, 2, true);
        var moved = new float[w * h];
        const int Span = 6;
        int wide = w + Span * 2, high = h + Span * 2;
        var level = new float[wide * high];
        for (int k = 0; k < w * h; k++) if (inside[k]) level[(k / w + Span) * wide + k % w + Span] = distance[k];
        Morph(level, wide, high, Span, true);
        Morph(level, wide, high, Span, false);
        float Rise(int k) => inside[k] ? level[(k / w + Span) * wide + k % w + Span] - distance[k] : 0;
        // Only what is shallow as a whole. A thin wall or a crate keeps its border on every side.
        Settle(Rise, 16.5f, int.MaxValue);
        // The other way round, a niche fills with stone, and the line runs straight past its mouth.
        var shut = (float[])distance.Clone();
        for (int k = 0; k < w * h; k++) if (!inside[k]) shut[k] = 0;
        Morph(shut, w, h, Span, false);
        Morph(shut, w, h, Span, true);
        Settle(k => inside[k] ? shut[k] - distance[k] : 0, 46, 160);

        // Moves the field by what a part of it differs, if that part is shallow and small.
        void Settle(Func<int, float> change, float depth, int size)
        {
            var taken = new bool[w * h];
            var part = new List<int>();
            for (int first = 0; first < w * h; first++)
            {
                if (taken[first] || Math.Abs(change(first)) < .5f) continue;
                part.Clear();
                part.Add(first);
                taken[first] = true;
                float most = 0;
                for (int n = 0; n < part.Count; n++)
                {
                    int k = part[n], x = k % w;
                    most = Math.Max(most, Math.Abs(change(k)));
                    foreach (int o in (ReadOnlySpan<int>)[x > 0 ? k - 1 : -1, x < w - 1 ? k + 1 : -1, k - w, k + w])
                        if (o >= 0 && o < taken.Length && !taken[o] && Math.Abs(change(o)) >= .5f) { taken[o] = true; part.Add(o); }
                }
                if (most > depth || part.Count > size) continue;
                foreach (int k in part) moved[k] = change(k);
            }
            for (int k = 0; k < w * h; k++) distance[k] += moved[k];
            Array.Clear(moved);
        }
        // Where two borders all but meet there is no field to frame, so the stone runs from wall to wall. The limit rises
        // steadily towards wider parts, which closes the line across the mouth of a passage in one clean stroke.
        for (int k = 0; k < w * h; k++) if (!inside[k]) distance[k] = 0;
        Morph(distance, w, h, 2, false);
        Morph(distance, w, h, 2, true);
        var room = (float[])distance.Clone();
        for (int k = 0; k < w * h; k++) if (!inside[k]) room[k] = 0;
        Morph(room, w, h, 5, true);
        for (int k = 0; k < w * h; k++) distance[k] = Math.Min(distance[k], 13 + Math.Max(0, room[k] - 27) * 3.3f);
        // A line needs a slope to be thin. A level part at just its height would turn into a broad patch, so it joins
        // the field when it lies beside one and the border when it doesn't.
        bool Level(int k) => distance[k] is > 20.5f and < 26 && k % w is var i && i > 0 && i < w - 1 && k >= w && k < w * (h - 1)
            && Math.Max(Math.Max(Math.Abs(distance[k + 1] - distance[k]), Math.Abs(distance[k] - distance[k - 1])),
                        Math.Max(Math.Abs(distance[k + w] - distance[k]), Math.Abs(distance[k] - distance[k - w]))) < 3;
        var patch = new List<int>();
        var flat = new bool[w * h];
        for (int k = 0; k < w * h; k++) flat[k] = inside[k] && Level(k);
        for (int first = 0; first < w * h; first++)
        {
            if (!flat[first]) continue;
            patch.Clear();
            patch.Add(first);
            flat[first] = false;
            bool field = false;
            for (int n = 0; n < patch.Count; n++)
                foreach (int o in (ReadOnlySpan<int>)[patch[n] - 1, patch[n] + 1, patch[n] - w, patch[n] + w])
                {
                    field |= distance[o] >= 26;
                    if (flat[o]) { flat[o] = false; patch.Add(o); }
                }
            foreach (int k in patch) distance[k] = field ? 28 : 16;
        }
        var order = Enumerable.Range(0, w * h).Where(k => inside[k]).OrderByDescending(k => distance[k]).ToArray();
        if (order.Length == 0) return;
        if (distance[order[0]] < 20)
        {
            // No room for a border anywhere: a walkway or a ledge. The field of the paving runs from side to side.
            if (!region.Up || order.Max(k => open[k]) < 12) return;
            foreach (int k in order) distance[k] = Math.Max(open[k], 28);
            Array.Sort(order, (a, b) => distance[b] != distance[a] ? distance[b].CompareTo(distance[a]) : a.CompareTo(b));
        }
        var half = new float[w * h];
        foreach (int k in order)
        {
            float d = distance[k];
            if (half[k] >= d) continue;
            int r = (int)(d / Cell);
            for (int j = Math.Max(0, k / w - r); j <= Math.Min(h - 1, k / w + r); j++)
            for (int i = Math.Max(0, k % w - r); i <= Math.Min(w - 1, k % w + r); i++)
                half[j * w + i] = Math.Max(half[j * w + i], d);
        }

        region.Angle = Direction(edges);
        Middle(order);
        region.Texels = new byte[w * h * 4];
        for (int k = 0; k < w * h; k++)
        {
            region.Texels[k * 4] = (byte)MathF.Round(Math.Min(255, distance[k] * 2));
            region.Texels[k * 4 + 1] = nearest[k] ? (byte)255 : (byte)0;
            region.Texels[k * 4 + 2] = (byte)MathF.Round(Math.Min(255, half[k] * 2));
            region.Texels[k * 4 + 3] = (byte)region.Rose;
        }
        region.Kept = true;

        Vector2 Point(int i, int j) => region.Low + new Vector2(i - Pad + .5f, j - Pad + .5f) * Cell;

        void Fill(Vector3[] poly, bool[] cells)
        {
            float low = poly.Min(v => v.Y), high = poly.Max(v => v.Y);
            var normal = Vector3.Zero;
            for (int i = 2; i < poly.Length; i++) normal += Vector3.Cross(poly[i - 1] - poly[0], poly[i] - poly[0]);
            for (int j = Math.Max(0, (int)((low - region.Low.Y) / Cell) + Pad); j < Math.Min(h, (int)((high - region.Low.Y) / Cell) + Pad + 1); j++)
            {
                float at = Point(0, j).Y, a = float.MaxValue, b = float.MinValue;
                for (int i = 0; i < poly.Length; i++)
                {
                    var p = poly[i];
                    var q = poly[(i + 1) % poly.Length];
                    if (p.Y > at == q.Y > at) continue;
                    float cut = p.X + (q.X - p.X) * (at - p.Y) / (q.Y - p.Y);
                    a = Math.Min(a, cut);
                    b = Math.Max(b, cut);
                }
                for (int i = Math.Max(0, (int)MathF.Ceiling((a - region.Low.X) / Cell - .5f) + Pad); i < w && Point(i, j).X <= b; i++)
                {
                    cells[j * w + i] = true;
                    if (dished && normal.Z != 0)
                        height[j * w + i] = poly[0].Z - ((Point(i, j).X - poly[0].X) * normal.X + (at - poly[0].Y) * normal.Y) / normal.Z;
                }
            }
        }

        // The pattern starts midway between opposite walls of the widest part.
        void Middle(int[] cells)
        {
            float widest = distance[cells[0]];
            var top = cells.TakeWhile(k => distance[k] >= widest * .92f).ToArray();
            var mean = top.Aggregate(Vector2.Zero, (s, k) => s + Point(k % w, k / w)) / top.Length;
            int seat = top.MinBy(k => Vector2.DistanceSquared(Point(k % w, k / w), mean));
            var c = Point(seat % w, seat / w);
            var (sin, cos) = MathF.SinCos(region.Angle);
            foreach (var axis in new[] { new Vector2(cos, sin), new Vector2(-sin, cos) })
            {
                float ahead = Free(c, axis), behind = Free(c, -axis);
                c += axis * ((ahead - behind) * .5f);
            }
            region.Centre = c;
            float clear = edges.Count == 0 ? 0 : edges.Min(e => Vector2.Distance(c, e.A + e.Along * Math.Clamp(Vector2.Dot(c - e.A, e.Along), 0, e.Length)));
            region.Rose = region.Up && clear >= 136 && clear < 900 ? Math.Clamp(MathF.Round(clear * .5f / 4) * 4, 68, 148) : 0;
        }

        float Free(Vector2 from, Vector2 direction)
        {
            float far = 2048;
            foreach (var e in edges)
            {
                float speed = Vector2.Dot(direction, e.Inward);
                if (speed > -.2f) continue;
                float t = Vector2.Dot(e.A - from, e.Inward) / speed;
                if (t < 0 || t > far) continue;
                float at = Vector2.Dot(from + direction * t - e.A, e.Along);
                if (at >= -1 && at <= e.Length + 1) far = t;
            }
            return far;
        }
    }

    // Neighbouring blocks seldom line up to the inch. A border that followed every small jog of the wall would wriggle, so
    // the shorter length comes forward to the line of the longer one.
    private static void Straighten(List<Edge> edges)
    {
        const float Jog = 14;
        Vector2 End(Edge e) => e.A + e.Along * e.Length;
        bool Meets(Vector2 a, Vector2 b) => Vector2.DistanceSquared(a, b) < 4;
        for (int i = 0; i < edges.Count; i++)
        {
            var step = edges[i];
            if (step.Length > Jog) continue;
            Vector2 p = step.A, q = End(step);
            int from = -1, to = -1;
            for (int k = 0; k < edges.Count; k++)
            {
                if (k == i || edges[k].Length <= Jog || Math.Abs(Vector2.Dot(edges[k].Inward, step.Along)) < .7f) continue;
                if (Meets(edges[k].A, p) || Meets(End(edges[k]), p)) from = k;
                else if (Meets(edges[k].A, q) || Meets(End(edges[k]), q)) to = k;
            }
            if (from < 0 || to < 0 || from == to || Vector2.Dot(edges[from].Inward, edges[to].Inward) < .999f) continue;
            float ahead = Vector2.Dot(q - p, edges[from].Inward);
            var (back, front) = ahead > 0 ? (from, to) : (to, from);
            if (edges[back].Length > Math.Max(edges[front].Length, 64)) continue;
            var e = edges[back];
            var shift = e.Inward * Math.Abs(ahead);
            Vector2 a = e.A, b = End(e);
            edges[back] = e with { A = a + shift };
            // What met the shorter length at its corners still does.
            for (int k = 0; k < edges.Count; k++)
            {
                if (k == back || k == i || Math.Abs(Vector2.Dot(edges[k].Along, e.Inward)) < .99f) continue;
                Vector2 c = edges[k].A, d = End(edges[k]);
                if (Meets(c, a) || Meets(c, b)) c += shift;
                else if (Meets(d, a) || Meets(d, b)) d += shift;
                else continue;
                float length = Vector2.Dot(d - c, edges[k].Along);
                if (length > .5f) edges[k] = edges[k] with { A = c, Length = length };
                else if (length > -.5f) edges[k] = edges[k] with { A = c, Length = 0 };
            }
            edges[i] = step with { Length = 0 };
        }
        edges.RemoveAll(e => e.Length <= .5f);
    }

    // Finds the walls that continue round the outer corners.
    private static void Mitre(List<Edge> edges)
    {
        var ends = new Dictionary<(int, int), List<int>>();
        static (int, int) Key(Vector2 p) => ((int)MathF.Floor(p.X / 4), (int)MathF.Floor(p.Y / 4));
        for (int i = 0; i < edges.Count; i++)
            foreach (var p in new[] { edges[i].A, edges[i].A + edges[i].Along * edges[i].Length })
            {
                if (!ends.TryGetValue(Key(p), out var list)) ends[Key(p)] = list = [];
                if (!list.Contains(i)) list.Add(i);
            }
        Vector2? Next(int index, Vector2 p, Vector2 outward)
        {
            var e = edges[index];
            var (x, y) = Key(p);
            Vector2? best = null;
            float turn = .9998f;
            for (int i = x - 1; i <= x + 1; i++)
            for (int j = y - 1; j <= y + 1; j++)
                foreach (int k in ends.GetValueOrDefault((i, j)) ?? [])
                {
                    var o = edges[k];
                    if (k == index) continue;
                    bool start = Vector2.DistanceSquared(o.A, p) < 4;
                    if (!start && Vector2.DistanceSquared(o.A + o.Along * o.Length, p) >= 4) continue;
                    // The other wall leads away behind this one.
                    var away = start ? o.Along : -o.Along;
                    if (Vector2.Dot(away, e.Inward) > -.01f || Vector2.Dot(o.Inward, outward) < .01f || Vector2.Dot(o.Inward, e.Inward) is var d && d > turn) continue;
                    (best, turn) = (o.Inward, d);
                }
            return best;
        }
        var turned = edges.Select((e, i) => e with { Before = Next(i, e.A, -e.Along), After = Next(i, e.A + e.Along * e.Length, e.Along) }).ToArray();
        edges.Clear();
        edges.AddRange(turned);
    }

    // Greatest or least value in a square around each texel. One after the other takes narrow ridges out of a field of
    // distances, or fills narrow furrows, and leaves straight and sloping edges as they are.
    private static void Morph(float[] field, int w, int h, int reach, bool grow)
    {
        // The rows of the field with room round them, so that eight texels at a time need no look at where it ends.
        int wide = w + reach * 2 + Vector256<float>.Count;
        var around = new float[wide * (h + reach * 2)];
        Array.Fill(around, grow ? float.MinValue : float.MaxValue);
        for (int y = 0; y < h; y++) field.AsSpan(y * w, w).CopyTo(around.AsSpan((y + reach) * wide + reach));
        var along = new float[around.Length];
        ref float source = ref MemoryMarshal.GetArrayDataReference(around);
        ref float middle = ref MemoryMarshal.GetArrayDataReference(along);
        for (int y = 0; y < h + reach * 2; y++)
        for (int x = 0; x < w; x += Vector256<float>.Count)
        {
            var v = Vector256.LoadUnsafe(ref source, (nuint)(y * wide + x));
            for (int k = 1; k <= reach * 2; k++)
            {
                var other = Vector256.LoadUnsafe(ref source, (nuint)(y * wide + x + k));
                v = grow ? Vector256.Max(v, other) : Vector256.Min(v, other);
            }
            v.StoreUnsafe(ref middle, (nuint)(y * wide + x));
        }
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x += Vector256<float>.Count)
            {
                var v = Vector256.LoadUnsafe(ref middle, (nuint)(y * wide + x));
                for (int k = 1; k <= reach * 2; k++)
                {
                    var other = Vector256.LoadUnsafe(ref middle, (nuint)((y + k) * wide + x));
                    v = grow ? Vector256.Max(v, other) : Vector256.Min(v, other);
                }
                v.StoreUnsafe(ref source, (nuint)(y * wide + x));
            }
            around.AsSpan(y * wide, w).CopyTo(field.AsSpan(y * w));
        }
    }

    // Direction most of the walls share, between -45 and 45 degrees.
    private static float Direction(List<Edge> edges)
    {
        var weight = new float[90];
        foreach (var e in edges)
        {
            float degrees = MathF.Atan2(e.Along.Y, e.Along.X) * (180 / MathF.PI);
            weight[((int)MathF.Round(degrees) % 90 + 90) % 90] += e.Length;
        }
        int best = 0;
        for (int i = 1; i < 90; i++) if (weight[i] > weight[best] * 1.25f) best = i;
        return (best > 45 ? best - 90 : best) * (MathF.PI / 180);
    }

    // Polygon edges filed by the line they lie on, to tell seams between neighbours from the outline they share.
    internal sealed class Seams
    {
        private readonly record struct Side(int Run, int Polygon, Vector2 A, Vector2 B, Vector2 Inward, float ZA, float ZB);
        private readonly List<Side> _sides = [];
        private readonly Dictionary<(int, int), List<int>> _lines = [];

        public Seams(IEnumerable<(int Run, Vector3[] Polygon)> polygons)
        {
            int n = 0;
            foreach (var (run, poly) in polygons)
            {
                var middle = poly.Aggregate(Vector3.Zero, (s, v) => s + v) / poly.Length;
                for (int i = 0; i < poly.Length; i++)
                {
                    Vector2 a = new(poly[i].X, poly[i].Y), b = new(poly[(i + 1) % poly.Length].X, poly[(i + 1) % poly.Length].Y);
                    if (Vector2.DistanceSquared(a, b) < 1) continue;
                    var along = Vector2.Normalize(b - a);
                    Vector2 normal = new(-along.Y, along.X);
                    if (Vector2.Dot(new Vector2(middle.X, middle.Y) - a, normal) < 0) normal = -normal;
                    var key = Key(a, b);
                    if (!_lines.TryGetValue(key, out var list)) _lines[key] = list = [];
                    list.Add(_sides.Count);
                    _sides.Add(new(run, n, a, b, normal, poly[i].Z, poly[(i + 1) % poly.Length].Z));
                }
                n++;
            }
        }

        private static (int, int) Key(Vector2 a, Vector2 b)
        {
            var d = Vector2.Normalize(b - a);
            if (d.X < -.0005f || (Math.Abs(d.X) <= .0005f && d.Y < 0)) d = -d;
            return ((int)MathF.Round(MathF.Atan2(d.Y, d.X) * 60), (int)MathF.Round((a.X * d.Y - a.Y * d.X) * .25f));
        }

        // Part of a side that another polygon covers, measured from its start.
        private IEnumerable<(int Side, float From, float To)> Shared(int index)
        {
            var s = _sides[index];
            var (angle, offset) = Key(s.A, s.B);
            var along = Vector2.Normalize(s.B - s.A);
            float length = Vector2.Distance(s.A, s.B);
            for (int i = angle - 1; i <= angle + 1; i++)
            for (int j = offset - 1; j <= offset + 1; j++)
            {
                if (!_lines.TryGetValue((i, j), out var list)) continue;
                foreach (int k in list)
                {
                    var o = _sides[k];
                    if (o.Polygon == s.Polygon || Vector2.Dot(o.Inward, s.Inward) > -.99f) continue;
                    if (Math.Abs(Vector2.Dot(o.A - s.A, s.Inward)) > .3f || Math.Abs(Vector2.Dot(o.B - s.A, s.Inward)) > .3f) continue;
                    float a = Vector2.Dot(o.A - s.A, along), b = Vector2.Dot(o.B - s.A, along);
                    float from = Math.Max(0, Math.Min(a, b)), to = Math.Min(length, Math.Max(a, b));
                    if (to - from <= .5f) continue;
                    float mid = (from + to) * .5f;
                    if (Math.Abs(float.Lerp(s.ZA, s.ZB, mid / length) - float.Lerp(o.ZA, o.ZB, (mid - a) / (b - a))) < 1.5f) yield return (k, from, to);
                }
            }
        }

        public IEnumerable<(int A, int B)> Touching() => Borders().Where(b => b.Other >= 0 && b.Other != b.Run && b.Length > 4).Select(b => (b.Run, b.Other));

        /// <summary>What lies along each side of every polygon: another run, more of the same run, or nothing (-1).</summary>
        public IEnumerable<(int Run, int Other, float Length)> Borders()
        {
            for (int i = 0; i < _sides.Count; i++)
            {
                float bare = Vector2.Distance(_sides[i].A, _sides[i].B);
                foreach (var (k, from, to) in Shared(i))
                {
                    bare -= to - from;
                    yield return (_sides[i].Run, _sides[k].Run, to - from);
                }
                if (bare > .5f) yield return (_sides[i].Run, -1, bare);
            }
        }

        public IEnumerable<(Vector2 A, Vector2 B, Vector2 Inward, float ZA, float ZB)> Outline()
        {
            for (int i = 0; i < _sides.Count; i++)
            {
                var s = _sides[i];
                var along = Vector2.Normalize(s.B - s.A);
                float length = Vector2.Distance(s.A, s.B), at = 0;
                foreach (var (_, from, to) in Shared(i).OrderBy(x => x.From))
                {
                    if (from - at > 4) yield return (s.A + along * at, s.A + along * from, s.Inward, Z(at), Z(from));
                    at = Math.Max(at, to);
                }
                if (length - at > 4) yield return (s.A + along * at, s.B, s.Inward, Z(at), s.ZB);
                float Z(float t) => float.Lerp(s.ZA, s.ZB, t / length);
            }
        }
    }
}
