using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    // A map reads as a few quarters, each large enough to be recognised, and never as a paint chart.
    private const int MaxQuarters = 7;
    // Two hundred units square. Anything larger was meant to be a floor of its own.
    private const float MostScrap = 40_000;

    /// <summary>
    /// Divides the map among the districts of each theme. Rooms cannot do this: an arena is often one great room whose
    /// box spans the whole map. The building is cut where it is narrowest instead, at a passage, a doorway or a corner,
    /// so the paint changes where the architecture does.
    /// </summary>
    private static void AssignDistricts(DecorFieldSampler sampler, List<RoomSolveContext> rooms)
    {
        foreach (var theme in rooms.GroupBy(r => r.Theme.Id).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var districts = theme.First().Theme.Districts;
            if (districts.Count == 0) continue;
            var plan = new DistrictPlan(sampler, theme.Select(r => r.Room.Id).ToHashSet(), districts);
            foreach (var r in theme) r.Districts = plan;
        }
    }

    /// <summary>The quarters of one map and the district each belongs to.</summary>
    internal sealed class DistrictPlan
    {
        private readonly record struct Cut(int Axis, float At, int Low, int High, int Quarter);
        private sealed class Face
        {
            public required InterpretedSurfaceRun Run { get; init; }
            /// <summary>A point in the open air in front of the surface.</summary>
            public Vector3 Eye;
            public float Mass;
            public int Quarter;
        }

        private readonly IReadOnlyList<DecorDistrict> _districts;
        private readonly List<Cut> _cuts = [];
        private readonly Dictionary<int, int> _runs = [];
        private readonly Dictionary<int, int> _closets = [];
        private int[] _colour = [0];

        /// <summary>Share of the visible walls and floors given to each district.</summary>
        public float[] Shares { get; private set; }
        public int Quarters => _colour.Length;

        public DistrictPlan(DecorFieldSampler sampler, HashSet<int> rooms, IReadOnlyList<DecorDistrict> districts)
        {
            _districts = districts;
            Shares = new float[districts.Count];
            Shares[0] = 1;
            var runs = sampler.Map.Surfaces.Where(r => !r.Ignored && rooms.Contains(r.RoomId) && r.Area > 64).OrderBy(r => r.Id).ToArray();
            _cuts.Add(new(-1, 0, 0, 0, 0));
            if (runs.Length == 0 || districts.Count == 1) return;
            var items = Group(sampler, runs);
            Divide(items);
            Paint(sampler, items);
            var quarters = items.Select(i => i.Quarter).ToArray();
            Mend([.. items.Select(i => i.Run)], quarters, _colour);
            for (int i = 0; i < items.Count; i++) _runs[items[i].Run.Id] = quarters[i];
        }

        /// <summary>The district of one surface.</summary>
        public int Of(InterpretedSurfaceRun run) => _runs.TryGetValue(run.Id, out int q) ? _colour[q] : At(run.RoomId, run.Center + run.Normal * 24);

        /// <summary>The district of a place, for whatever does not belong to a surface.</summary>
        public int At(int room, Vector3 p) => _colour[_closets.TryGetValue(room, out int q) ? q : Quarter(p)];

        public DecorDistrict this[int district] => _districts[district];

        private int Quarter(Vector3 p)
        {
            int at = 0;
            while (_cuts[at].Axis >= 0) at = p[_cuts[at].Axis] < _cuts[at].At ? _cuts[at].Low : _cuts[at].High;
            return _cuts[at].Quarter;
        }

        // Surfaces that must share their paint count as one: the pieces of one wall, and everything inside a closet.
        private List<Face> Group(DecorFieldSampler sampler, InterpretedSurfaceRun[] runs)
        {
            var items = runs.Select(r => new Face
            {
                Run = r,
                Eye = Middle(r) + r.Normal * 24,
                Mass = r.Area * (r.Class is SurfaceClass.Wall or SurfaceClass.Slope ? 1 : r.Class == SurfaceClass.Floor ? .5f : .3f),
            }).ToList();
            var at = new Dictionary<int, int>();
            for (int i = 0; i < items.Count; i++) at[items[i].Run.Id] = i;
            var root = Enumerable.Range(0, items.Count).ToArray();
            var lo = items.Select(i => i.Eye).ToArray();
            var hi = items.Select(i => i.Eye).ToArray();
            int Find(int i) { while (root[i] != i) i = root[i] = root[root[i]]; return i; }
            void Fuse(int a, int b, float most)
            {
                a = Find(a);
                b = Find(b);
                if (a == b) return;
                Vector3 l = Vector3.Min(lo[a], lo[b]), h = Vector3.Max(hi[a], hi[b]);
                if (Vector3.Distance(l, h) > most) return;
                root[b] = a;
                (lo[a], hi[a]) = (l, h);
            }
            float whole = items.Sum(i => i.Mass);
            foreach (var room in items.GroupBy(i => i.Run.RoomId))
            {
                var box = room.Select(i => i.Eye).Aggregate((Lo: new Vector3(float.MaxValue), Hi: new Vector3(float.MinValue)),
                    (b, p) => (Vector3.Min(b.Lo, p), Vector3.Max(b.Hi, p)));
                if (Vector3.Distance(box.Lo, box.Hi) > 900 || room.Sum(i => i.Mass) > whole * .12f) continue;
                int first = at[room.First().Run.Id];
                foreach (var i in room) Fuse(first, at[i.Run.Id], float.MaxValue);
                _closets[room.Key] = first;
            }
            // A wall is often built from several faces above each other. Where no deck hides the joint, both wear one paint.
            void Stack(int lower, int upper, Vector3 joint)
            {
                if (at.TryGetValue(lower, out int a) && at.TryGetValue(upper, out int b) && !sampler.Occupied(joint)) Fuse(a, b, 1600);
            }
            foreach (var (lower, upper, joint) in sampler.Courses) Stack(lower, upper, joint);
            foreach (var plane in runs.Where(r => r.Class == SurfaceClass.Wall && !r.IsPatch && r.Polygons.Count > 0)
                .GroupBy(r => (MathF.Round(r.Normal.X * 512), MathF.Round(r.Normal.Y * 512), MathF.Round(Vector3.Dot(r.Normal, r.Polygons[0][0]) * 2))))
            foreach (var a in plane)
            foreach (var b in plane)
            {
                if (a.Id == b.Id || Math.Abs(a.BoundsMax.Z - b.BoundsMin.Z) > 1) continue;
                Vector3 l = Vector3.Max(a.BoundsMin, b.BoundsMin), h = Vector3.Min(a.BoundsMax, b.BoundsMax);
                float shared = Math.Max(h.X - l.X, h.Y - l.Y);
                if (Math.Min(h.X - l.X, h.Y - l.Y) < -1 || shared < 24 || shared < .5f * Math.Min(a.SpanLength, b.SpanLength)) continue;
                Stack(a.Id, b.Id, new Vector3((l.X + h.X) * .5f, (l.Y + h.Y) * .5f, b.BoundsMin.Z) + a.Normal * 8);
            }
            // A curve comes before a straight joint: paint that changes in the middle of a bend looks like a mistake.
            foreach (bool round in new[] { true, false })
            foreach (var l in sampler.TrimLines)
                if (l.Next is { } n && l.Run.Id != n.Run.Id && (l.Patch > 0 || n.Patch > 0) == round && Vector3.Dot(l.Normal, n.Normal) > .96f
                    && at.TryGetValue(l.Run.Id, out int a) && at.TryGetValue(n.Run.Id, out int b))
                    Fuse(a, b, round ? 1600 : 1100);
            // Each group votes as one, from its centre of mass.
            foreach (var group in Enumerable.Range(0, items.Count).GroupBy(Find))
            {
                float mass = group.Sum(i => items[i].Mass);
                var eye = group.Aggregate(Vector3.Zero, (sum, i) => sum + items[i].Eye * items[i].Mass) / mass;
                foreach (int i in group) items[i].Eye = eye;
            }
            return items;
        }

        /// <summary>
        /// Map makers cut a floor where a pillar or a stair meets it. A scrap that lies in one plane with a larger floor is
        /// part of that floor and wears its paint, or it shows up as a patch of the paving next door.
        /// </summary>
        internal static void Mend(InterpretedSurfaceRun[] runs, int[] quarters, int[] colour)
        {
            foreach (var level in Enumerable.Range(0, runs.Length)
                .Where(i => runs[i].Class is SurfaceClass.Floor or SurfaceClass.Ceiling && Math.Abs(runs[i].Normal.Z) > .999f && !runs[i].IsPatch)
                .GroupBy(i => (Up: runs[i].Normal.Z > 0, Z: MathF.Round(runs[i].BoundsMin.Z))))
            {
                var faces = level.ToArray();
                int Colour(int i) => colour[quarters[faces[i]]];
                if (faces.All(f => colour[quarters[f]] == Colour(0))) continue;
                var borders = new DecorFloorPlan.Seams(faces.SelectMany((f, i) => runs[f].Polygons.Select(p => (i, p)))).Borders().ToArray();
                for (int pass = 0; pass < 4; pass++)
                {
                    var root = Enumerable.Range(0, faces.Length).ToArray();
                    int Find(int i) { while (root[i] != i) i = root[i] = root[root[i]]; return i; }
                    foreach (var (a, b, length) in borders)
                        if (b >= 0 && length > 4 && Colour(a) == Colour(b)) root[Find(a)] = Find(b);
                    var parts = Enumerable.Range(0, faces.Length).GroupBy(Find).ToDictionary(g => g.Key, g => (Area: g.Sum(i => runs[faces[i]].Area), Faces: g.ToArray()));
                    var outline = borders.Where(b => b.Other < 0 || Find(b.Other) != Find(b.Run)).ToLookup(b => Find(b.Run));
                    bool changed = false;
                    foreach (var (at, part) in parts.OrderBy(p => p.Value.Area).ThenBy(p => p.Key))
                    {
                        if (part.Area > MostScrap) break;
                        var next = outline[at].Where(b => b.Other >= 0).GroupBy(b => Find(b.Other)).Where(g => parts[g.Key].Area > part.Area * 2)
                            .Select(g => (Part: g.Key, Length: g.Sum(b => b.Length))).OrderByDescending(n => n.Length).ThenBy(n => n.Part).FirstOrDefault();
                        // The floor of a closet meets the hall in its doorway only, and keeps its own paint.
                        if (next.Length < 24 || next.Length < .3f * outline[at].Sum(b => b.Length)) continue;
                        foreach (int i in part.Faces) quarters[faces[i]] = quarters[faces[next.Part]];
                        changed = true;
                        break;
                    }
                    if (!changed) break;
                }
            }
        }

        private static Vector3 Middle(InterpretedSurfaceRun run)
        {
            if (run.Polygons.Count == 0) return run.Center;
            Vector3 sum = Vector3.Zero;
            float all = 0;
            foreach (var p in run.Polygons)
                for (int i = 2; i < p.Length; i++)
                {
                    float area = Vector3.Cross(p[i - 1] - p[0], p[i] - p[0]).Length();
                    sum += (p[0] + p[i - 1] + p[i]) / 3 * area;
                    all += area;
                }
            return all > 1 ? sum / all : run.Center;
        }

        private void Divide(List<Face> items)
        {
            float whole = items.Sum(i => i.Mass);
            // Eight thousand square metres of wall make a large arena. A duel map gets by with three quarters.
            int wanted = Math.Clamp((int)MathF.Round(MathF.Sqrt(whole / 900_000)) + 2, 3, MaxQuarters);
            var leaves = new List<(int Node, List<Face> Items)> { (0, items) };
            var stuck = new HashSet<int>();
            while (leaves.Count < wanted)
            {
                var next = leaves.Where(l => !stuck.Contains(l.Node)).OrderByDescending(l => l.Items.Sum(i => i.Mass)).ThenBy(l => l.Node).FirstOrDefault();
                if (next.Items == null) break;
                if (next.Items.Sum(i => i.Mass) < whole * .16f || Narrowest(next.Items) is not { } cut)
                {
                    stuck.Add(next.Node);
                    continue;
                }
                var low = next.Items.Where(i => i.Eye[cut.Axis] < cut.At).ToList();
                var high = next.Items.Where(i => i.Eye[cut.Axis] >= cut.At).ToList();
                int node = _cuts.Count;
                _cuts[next.Node] = new(cut.Axis, cut.At, node, node + 1, 0);
                _cuts.Add(new(-1, 0, 0, 0, 0));
                _cuts.Add(new(-1, 0, 0, 0, 0));
                leaves.Remove(next);
                leaves.Add((node, low));
                leaves.Add((node + 1, high));
            }
            leaves.Sort((a, b) => a.Node.CompareTo(b.Node));
            for (int q = 0; q < leaves.Count; q++)
            {
                _cuts[leaves[q].Node] = _cuts[leaves[q].Node] with { Quarter = q };
                foreach (var i in leaves[q].Items) i.Quarter = q;
            }
            var closets = _closets.Keys.ToArray();
            foreach (int room in closets) _closets[room] = items.First(i => i.Run.RoomId == room).Quarter;
            _colour = new int[leaves.Count];
        }

        // The plane that crosses the least open floor and the fewest walls, and leaves enough on either side.
        private static (int Axis, float At)? Narrowest(List<Face> items)
        {
            Vector3 lo = items.Select(i => i.Eye).Aggregate(Vector3.Min), hi = items.Select(i => i.Eye).Aggregate(Vector3.Max);
            float whole = items.Sum(i => i.Mass);
            (int, float)? best = null;
            float least = float.MaxValue;
            for (int axis = 0; axis < 3; axis++)
            {
                float margin = axis == 2 ? 160 : 384, step = axis == 2 ? 16 : 32;
                for (float at = lo[axis] + margin + .37f; at < hi[axis] - margin; at += step)
                {
                    float below = 0;
                    foreach (var i in items) if (i.Eye[axis] < at) below += i.Mass;
                    float share = Math.Min(below, whole - below) / whole;
                    if (share < .22f) continue;
                    float cost = 160;
                    foreach (var i in items)
                    {
                        var run = i.Run;
                        if (run.BoundsMin[axis] > at - 8 || run.BoundsMax[axis] < at + 8) continue;
                        if (axis == 2) cost += run.Class == SurfaceClass.Wall && Math.Min(at - run.BoundsMin.Z, run.BoundsMax.Z - at) > 48 ? run.SpanLength : 0;
                        else if (run.Class == SurfaceClass.Wall) cost += .4f * (run.BoundsMax.Z - run.BoundsMin.Z);
                        else if (run.Class != SurfaceClass.Ceiling) foreach (var p in run.Polygons) cost += Across(p, axis, at, out _);
                    }
                    cost *= 1 + 5 * MathF.Pow(.5f - share, 2) * 4;
                    if (cost < least) { least = cost; best = (axis, at); }
                }
            }
            return best;
        }

        // Length of the line on which a plane meets a polygon.
        private static float Across(Vector3[] polygon, int axis, float at, out Vector3 middle)
        {
            Vector3? a = null, b = null;
            for (int i = 0; i < polygon.Length; i++)
            {
                Vector3 p = polygon[i], q = polygon[(i + 1) % polygon.Length];
                if (p[axis] < at == q[axis] < at) continue;
                var hit = Vector3.Lerp(p, q, (at - p[axis]) / (q[axis] - p[axis]));
                if (a == null) a = hit; else b = hit;
            }
            middle = a is { } x && b is { } y ? (x + y) * .5f : default;
            return a is { } u && b is { } v ? Vector3.Distance(u, v) : 0;
        }

        // The hall of the map wears the first district and about half of the rest goes with it. Quarters that lie open to
        // each other would rather match; those behind a door would rather not.
        private void Paint(DecorFieldSampler sampler, List<Face> items)
        {
            int quarters = _colour.Length, colours = _districts.Count;
            if (quarters < 2) return;
            var size = new float[quarters];
            foreach (var i in items) size[i.Quarter] += i.Mass;
            float whole = size.Sum();
            var open = new float[quarters, quarters];
            foreach (var cut in _cuts)
            {
                if (cut.Axis is < 0 or 2) continue;
                foreach (var i in items)
                {
                    if (i.Run.Class is SurfaceClass.Wall or SurfaceClass.Ceiling) continue;
                    foreach (var p in i.Run.Polygons)
                    {
                        float across = Across(p, cut.Axis, cut.At, out var middle);
                        if (across < 1) continue;
                        var step = Vector3.Zero;
                        step[cut.Axis] = 24;
                        int a = Quarter(middle - step + Vector3.UnitZ * 24), b = Quarter(middle + step + Vector3.UnitZ * 24);
                        if (a == b) continue;
                        open[a, b] += across;
                        open[b, a] += across;
                    }
                }
            }
            var hall = items.Where(i => i.Run.RoomId == sampler.Landmarks.PrincipalRoom).GroupBy(i => i.Quarter)
                .OrderByDescending(g => g.Sum(i => i.Mass)).ThenBy(g => g.Key).FirstOrDefault()?.Key ?? Array.IndexOf(size, size.Max());
            var paint = new int[quarters];
            var best = new int[quarters];
            float least = float.MaxValue;
            int all = (int)MathF.Pow(colours, quarters) + 1;
            for (int n = 0; n < all; n++)
            {
                for (int q = 0, k = n; q < quarters; q++, k /= colours) paint[q] = k % colours;
                float cost = Cost();
                if (cost < least - 1e-5f) { least = cost; paint.CopyTo(best, 0); }
            }
            _colour = best;
            Shares = new float[colours];
            for (int q = 0; q < quarters; q++) Shares[best[q]] += size[q] / whole;

            float Cost()
            {
                float cost = paint[hall] == 0 ? 0 : .35f;
                for (int c = 0; c < colours; c++)
                {
                    float share = 0;
                    for (int q = 0; q < quarters; q++) if (paint[q] == c) share += size[q] / whole;
                    float off = share - (c == 0 ? .46f : .54f / (colours - 1));
                    cost += 5 * off * off + (share == 0 ? .5f : 0);
                }
                for (int a = 0; a < quarters; a++)
                    for (int b = a + 1; b < quarters; b++)
                        if (open[a, b] > 0) cost += paint[a] == paint[b] ? .05f * Math.Clamp(1 - open[a, b] / 768, 0, 1) : .12f * Math.Clamp(open[a, b] / 1536 - .2f, 0, 1);
                return cost;
            }
        }
    }

    /// <summary>The pigments of a district. A theme without districts falls back on plain stone and brass.</summary>
    private static OrderPaint PaintOf(DecorDistrict? d)
    {
        if (d == null) return new(new(.42f, .40f, .36f), new(.12f, .10f, .09f), new(.30f, .28f, .25f), new(.42f, .22f, .07f), new(.06f, .17f, .2f), new(1, .8f, .5f));
        var frame = d.Frame == Vector3.Zero ? new Vector3(.26f, .24f, .22f) : d.Frame;
        return new(d.Wall == Vector3.Zero ? new(.4f, .38f, .35f) : d.Wall, d.Dado == Vector3.Zero ? frame * .5f : d.Dado, frame,
            d.Metal == Vector3.Zero ? new(.42f, .22f, .07f) : d.Metal, d.Accent == Vector3.Zero ? frame * .7f : d.Accent, d.Light);
    }

    /// <summary>The one rule that lays out whole walls, if the theme has one.</summary>
    private static DecorKitRule? OrderRule(DecorThemePack theme) =>
        theme.KitRules.FirstOrDefault(r => r.TargetClass == DecorTargetClass.WallField && DecorKitGeometry.IsOrder(r.ProfileOrModuleId));

    private static bool HasOrder(RoomSolveContext ctx) => OrderRule(ctx.Theme) is { } rule && !IsLayerHidden(ctx.HiddenLayers, rule.Kind)
        && ComputeMonotonicKeepProbability(ctx, rule, 1) > .001f;
}
