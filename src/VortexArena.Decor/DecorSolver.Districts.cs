using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    // A map reads as a few areas, each large enough to be recognised, and never as a paint chart.
    private const int MaxAreas = 7;
    // Two hundred units square. Anything larger was meant to be a floor of its own.
    private const float MostScrap = 40_000;
    // Above this share of spots with two styles in one room, a team map is an open one.
    private const float OpenMap = .18f;

    /// <summary>
    /// Divides the map among the districts of each theme. The unit is the place, a whole room in most maps, so the paint changes
    /// where a player goes through a door and never from one wall of a room to the next.
    /// </summary>
    private static void AssignDistricts(DecorFieldSampler sampler, List<RoomSolveContext> rooms, DecorRecipeState recipe)
    {
        foreach (var theme in rooms.GroupBy(r => (r.Theme.Id, Variant: r.BaseVariant.Id)).OrderBy(g => g.Key.Id, StringComparer.Ordinal).ThenBy(g => g.Key.Variant, StringComparer.Ordinal))
        {
            var districts = theme.First().Theme.DistrictsIn(theme.First().BaseVariant);
            if (districts.Count == 0) continue;
            var plan = new DistrictPlan(sampler, theme.Select(r => r.Room.Id).ToHashSet(), districts, recipe.Districts, recipe.TeamColours);
            foreach (var r in theme) r.Districts = plan;
        }
    }

    /// <summary>The areas of one map and the district each belongs to.</summary>
    internal sealed class DistrictPlan
    {
        private sealed class Face
        {
            public required InterpretedSurfaceRun Run { get; init; }
            /// <summary>A point in the open air in front of the surface.</summary>
            public Vector3 Eye;
            public float Mass;
            public int Place, Quarter, Group;
        }

        private readonly DecorPlaces _places;
        private readonly DecorTeams.Ground? _teams;
        private readonly int _count;
        // Every district as it is, then once in the colours of each team, then as it looks on the ground between them.
        private readonly DecorDistrict[] _districts;
        private readonly Dictionary<int, int> _runs = [];
        // A quarter is a place, or the part of a very large one that lies on one side of the map.
        private readonly Dictionary<(int Place, int Part), int> _quarters = [];
        private readonly HashSet<int> _parted = [];
        private readonly Dictionary<int, int> _largest = [];
        private readonly Vector3 _middle;
        private readonly bool _quadrants;
        // An open team map: each team's half is one district in the colour of that team, and the halves meet on the middle line.
        private bool _halves;
        private int[] _colour = [0];

        /// <summary>Share of the visible walls and floors given to each district.</summary>
        public float[] Shares { get; private set; }
        public DecorDistrictMode Mode { get; }
        /// <summary>True for a team map without doors between its bases, where each half wears one district.</summary>
        internal bool Halves => _halves;
        /// <summary>The share of all spots from which a player sees two districts in the room they stand in.</summary>
        internal float Mixed { get; private set; }
        /// <summary>The areas of a map divided by its rooms: the share of the map each holds, its district, and how much of the views is shared with the others.</summary>
        internal (float[] Size, int[] District, float[,] Near) Layout { get; private set; } = ([], [], new float[0, 0]);

        public DistrictPlan(DecorFieldSampler sampler, HashSet<int> rooms, IReadOnlyList<DecorDistrict> districts,
            DecorDistrictMode mode = DecorDistrictMode.Auto, float teamColours = 0)
        {
            _count = districts.Count;
            _places = sampler.Places;
            Shares = new float[_count];
            Shares[0] = 1;
            var runs = sampler.Map.Surfaces.Where(r => !r.Ignored && rooms.Contains(r.RoomId) && r.Area > 64).OrderBy(r => r.Id).ToArray();
            _teams = teamColours > 0 || mode is DecorDistrictMode.Auto or DecorDistrictMode.Side ? sampler.Teams : null;
            _districts = teamColours > 0 && _teams != null ? DecorTeams.Paint(districts, _teams.Teams, teamColours) : [.. districts];
            if (mode == DecorDistrictMode.Auto) mode = _teams != null ? DecorDistrictMode.Side : DecorDistrictMode.Area;
            if (mode == DecorDistrictMode.Side && _teams == null) mode = DecorDistrictMode.Quadrant;
            Mode = mode;
            _quadrants = mode == DecorDistrictMode.Quadrant;
            if (runs.Length == 0) { _teams = null; return; }

            var items = Group(sampler, runs);
            float whole = items.Sum(i => i.Mass);
            _middle = new(Median(items.Select(i => (i.Eye.X, i.Mass)), .5f), Median(items.Select(i => (i.Eye.Y, i.Mass)), .5f), 0);
            Lay(sampler, items, whole);
            if (Mode != DecorDistrictMode.Side || Mixed < OpenMap) return;
            _halves = true;
            Lay(sampler, items, whole);
        }

        private void Lay(DecorFieldSampler sampler, List<Face> items, float whole)
        {
            var paint = Divide(sampler, items, whole);
            // After the quarters comes one more for every colour there is, for a wall that leaves its own.
            int own = _quarters.Count;
            _colour = new int[own + _districts.Length];
            var side = new int[own];
            foreach (var (key, q) in _quarters) _colour[q] = paint[q] + _count * (side[q] = _districts.Length > _count ? Side(key.Place, key.Part) : 0);
            for (int c = 0; c < _districts.Length; c++) _colour[own + c] = c;
            if (Mode is DecorDistrictMode.Area or DecorDistrictMode.Side) Match(items, paint, q => own + _count * side[q]);
            // On an open map the style is the side, so a wall that takes the style from across the line takes the team colour too.
            // With more teams than styles one style serves two sides, and then the wall keeps the colour of its own.
            if (_halves && _districts.Length > _count && _districts.Length / _count - 2 <= _count)
                foreach (var i in items)
                    if (i.Quarter >= own && (i.Quarter - own) % _count is var c) i.Quarter = own + c + _count * (c + 1);
            var quarters = items.Select(i => i.Quarter).ToArray();
            Shares = new float[_count];
            foreach (var i in items) Shares[_colour[i.Quarter] % _count] += i.Mass / whole;
            var twins = Mode == DecorDistrictMode.Side ? Twins(items) : null;
            if (twins != null) Mirror(items, twins, quarters, own, true);
            Mend([.. items.Select(i => i.Run)], quarters, _colour);
            if (twins != null) Mirror(items, twins, quarters, own, false);
            for (int i = 0; i < items.Count; i++) _runs[items[i].Run.Id] = quarters[i];
            Mixed = Mixture(items);
        }

        // Puts every face in its quarter and gives each quarter a district.
        private int[] Divide(DecorFieldSampler sampler, List<Face> items, float whole)
        {
            _quarters.Clear();
            _parted.Clear();
            foreach (var place in items.GroupBy(i => i.Place).OrderBy(g => g.Key))
            {
                // One great arena can hold both bases, and is then divided by whose half a wall stands in.
                bool shared = _teams != null && (_halves || _teams.Shared(place.Key)), wide = _quadrants && place.Sum(i => i.Mass) > whole * .45f;
                if (shared || wide) _parted.Add(place.Key);
                foreach (var i in place)
                {
                    var key = (place.Key, Part(place.Key, i.Eye));
                    if (!_quarters.TryGetValue(key, out i.Quarter)) _quarters[key] = i.Quarter = _quarters.Count;
                }
                _largest[place.Key] = place.GroupBy(i => i.Quarter).OrderByDescending(g => g.Sum(i => i.Mass)).ThenBy(g => g.Key).First().Key;
            }
            return Choose(sampler, items);
        }

        // A sliver of another style at the edge of the view is not a mixture.
        private float Mixture(List<Face> items)
        {
            var at = items.ToDictionary(i => i.Run.Id);
            int mixed = 0;
            var share = new float[_count];
            foreach (var sight in _places.Sights)
            {
                Array.Clear(share);
                foreach (var (run, part) in sight.Seen)
                    if (at.TryGetValue(run, out var face) && face.Place == sight.Place) share[_colour[_runs[run]] % _count] += part;
                if (share.Sum() - share.Max() > .03f * share.Sum()) mixed++;
            }
            return _places.Sights.Count == 0 ? 0 : mixed / (float)_places.Sights.Count;
        }

        /// <summary>The district of one surface.</summary>
        public int Of(InterpretedSurfaceRun run) => _runs.TryGetValue(run.Id, out int q) ? _colour[q] : At(run.RoomId, run.Center + run.Normal * 24);

        /// <summary>The district of a spot, for whatever does not belong to a surface.</summary>
        public int At(int room, Vector3 p)
        {
            int place = _places.At(room, p);
            return _quarters.TryGetValue((place, Part(place, p)), out int q) || _largest.TryGetValue(place, out q) ? _colour[q] : 0;
        }

        public DecorDistrict this[int district] => _districts[Math.Clamp(district, 0, _districts.Length - 1)];

        // Which part of a divided place a spot lies in. Zero in any other place.
        private int Part(int place, Vector3 p) => !_parted.Contains(place) ? 0
            : 1 + (_halves ? _teams!.HalfAt(p) : _teams != null && _teams.Shared(place) ? _teams.SideAt(p) : 0) + (_quadrants ? 8 * Quadrant(p) : 0);
        private int Side(int place, int part) => part > 0 && (_halves || _teams!.Shared(place)) ? (part - 1) % 8 : _teams!.SideOf(place);
        private int Quadrant(Vector3 p) => (p.X < _middle.X ? 0 : 1) + (p.Y < _middle.Y ? 0 : 2);

        private static float Median(IEnumerable<(float At, float Mass)> values, float share)
        {
            var all = values.OrderBy(v => v.At).ToArray();
            float left = all.Sum(v => v.Mass) * share;
            foreach (var v in all) if ((left -= v.Mass) <= 0) return v.At;
            return all.Length == 0 ? 0 : all[^1].At;
        }

        // Surfaces that must share their paint count as one, even where the edge of a room runs across a wall.
        private List<Face> Group(DecorFieldSampler sampler, InterpretedSurfaceRun[] runs)
        {
            var items = runs.Select(r => new Face { Run = r, Eye = Middle(r) + r.Normal * 24, Mass = DecorPlaces.Weight(r), Place = _places.Of(r) }).ToList();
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
                    && at.TryGetValue(l.Run.Id, out int a) && at.TryGetValue(n.Run.Id, out int b) && (round || items[a].Place == items[b].Place))
                    Fuse(a, b, round ? 1600 : 1100);
            // Each group votes as one, from its centre of mass, and goes with the place that sees most of it.
            foreach (var group in Enumerable.Range(0, items.Count).GroupBy(Find))
            {
                float mass = group.Sum(i => items[i].Mass);
                var eye = group.Aggregate(Vector3.Zero, (sum, i) => sum + items[i].Eye * items[i].Mass) / mass;
                int place = group.GroupBy(i => items[i].Place).OrderByDescending(g => g.Sum(i => items[i].Mass)).ThenBy(g => g.Key).First().Key;
                foreach (int i in group) (items[i].Eye, items[i].Place, items[i].Group) = (eye, place, group.Key);
            }
            return items;
        }

        /// <summary>
        /// Map makers cut a floor where a pillar or a stair meets it. A scrap that lies in one plane with a larger floor is
        /// part of that floor and wears its paint, or it shows up as a patch of the paving next door. The same goes for a small
        /// piece of a wall within its room.
        /// </summary>
        internal static void Mend(InterpretedSurfaceRun[] runs, int[] quarters, int[] colour)
        {
            foreach (var level in Enumerable.Range(0, runs.Length)
                .Where(i => runs[i].Class is SurfaceClass.Floor or SurfaceClass.Ceiling && Math.Abs(runs[i].Normal.Z) > .999f && !runs[i].IsPatch)
                .GroupBy(i => (Up: runs[i].Normal.Z > 0, Z: MathF.Round(runs[i].BoundsMin.Z))))
            {
                var faces = level.ToArray();
                if (faces.All(f => colour[quarters[f]] == colour[quarters[faces[0]]])) continue;
                // The floor of a closet meets the hall in its doorway only, and keeps its own paint.
                Join(runs, faces, new DecorFloorPlan.Seams(faces.SelectMany((f, i) => runs[f].Polygons.Select(p => (i, p)))).Borders(), quarters, colour);
            }
            // Walls that turn a corner in short slanted steps, or lean out above a ledge, are one wall too. Only the walls of one room
            // count here: where a wall runs on into the next room, the paint may change.
            foreach (var room in Enumerable.Range(0, runs.Length).Where(i => runs[i].Class == SurfaceClass.Wall && !runs[i].IsPatch).GroupBy(i => runs[i].RoomId))
            {
                var walls = room.ToArray();
                if (walls.All(w => colour[quarters[w]] == colour[quarters[walls[0]]])) continue;
                Join(runs, walls, Bends([.. walls.Select(i => runs[i])], .5f), quarters, colour);
            }
        }

        // Gives a scrap the paint of the larger part that it shares a good deal of its outline with.
        private static void Join(InterpretedSurfaceRun[] runs, int[] faces, IEnumerable<(int Run, int Other, float Length)> edges, int[] quarters, int[] colour)
        {
            var borders = edges.ToArray();
            int Colour(int i) => colour[quarters[faces[i]]];
            var root = new int[faces.Length];
            int Find(int i) { while (root[i] != i) i = root[i] = root[root[i]]; return i; }
            for (int pass = 0; pass < 4; pass++)
            {
                for (int i = 0; i < root.Length; i++) root[i] = i;
                foreach (var (a, b, length) in borders)
                    if (b >= 0 && length > 4 && Colour(a) == Colour(b)) root[Find(a)] = Find(b);
                var parts = Enumerable.Range(0, faces.Length).GroupBy(Find).ToDictionary(g => g.Key, g => (Area: g.Sum(i => runs[faces[i]].Area), Faces: g.ToArray()));
                var outline = borders.Where(b => b.Other < 0 || Find(b.Other) != Find(b.Run)).ToLookup(b => Find(b.Run));
                var done = new HashSet<int>();
                foreach (var (at, part) in parts.OrderBy(p => p.Value.Area).ThenBy(p => p.Key))
                {
                    if (part.Area > MostScrap) break;
                    var next = outline[at].Where(b => b.Other >= 0).GroupBy(b => Find(b.Other)).Where(g => parts[g.Key].Area > part.Area * 2)
                        .Select(g => (Part: g.Key, Length: g.Sum(b => b.Length))).OrderByDescending(n => n.Length).ThenBy(n => n.Part).FirstOrDefault();
                    if (next.Length < 24 || next.Length < .3f * outline[at].Sum(b => b.Length) || done.Contains(next.Part)) continue;
                    foreach (int i in part.Faces) quarters[faces[i]] = quarters[faces[next.Part]];
                    done.Add(at);
                }
                if (done.Count == 0) break;
            }
        }

        /// <summary>
        /// What each wall runs on into along its edges: another wall that turns away from it by less than the given cosine allows, or
        /// nothing (-1). A square corner ends a wall.
        /// </summary>
        private static List<(int Run, int Other, float Length)> Bends(InterpretedSurfaceRun[] walls, float turn)
        {
            const float Step = 8;
            var edges = walls.Select(w => w.Polygons.SelectMany(p => p.Select((a, i) => (A: a, Side: p[(i + 1) % p.Length] - a))).ToArray()).ToArray();
            var found = new List<(int, int, float)>();
            var near = new List<int>();
            var touched = new List<int>();
            var along = new SortedDictionary<int, float>();
            for (int w = 0; w < walls.Length; w++)
            {
                if (walls[w].Area > MostScrap) continue;
                Vector3 lo = walls[w].BoundsMin - Vector3.One, hi = walls[w].BoundsMax + Vector3.One;
                near.Clear();
                for (int o = 0; o < walls.Length; o++)
                {
                    Vector3 l = walls[o].BoundsMin, h = walls[o].BoundsMax;
                    if (l.X < hi.X && l.Y < hi.Y && l.Z < hi.Z && h.X > lo.X && h.Y > lo.Y && h.Z > lo.Z && Vector3.Dot(walls[o].Normal, walls[w].Normal) >= turn) near.Add(o);
                }
                if (near.Count < 2) continue;
                along.Clear();
                for (int e = 0; e < edges[w].Length; e++)
                {
                    var (a, side) = edges[w][e];
                    float length = side.Length();
                    if (length < 1) continue;
                    int steps = (int)(length / Step) + 1;
                    for (int i = 0; i < steps; i++)
                    {
                        var p = a + side * ((i + .5f) / steps);
                        touched.Clear();
                        foreach (int o in near)
                            for (int k = 0; k < edges[o].Length; k++)
                            {
                                if (o == w && k == e) continue;
                                var (x, y) = edges[o][k];
                                float t = Math.Clamp(Vector3.Dot(p - x, y) / Math.Max(y.LengthSquared(), 1e-6f), 0, 1);
                                if (Vector3.DistanceSquared(x + y * t, p) > .5f) continue;
                                touched.Add(o);
                                break;
                            }
                        // An edge between two polygons of the wall itself is not part of its outline.
                        if (touched.Contains(w)) continue;
                        if (touched.Count == 0) touched.Add(-1);
                        foreach (int o in touched) along[o] = along.GetValueOrDefault(o) + length / steps / touched.Count;
                    }
                }
                foreach (var (o, length) in along) found.Add((w, o, length));
            }
            return found;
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

        // The district of every quarter.
        private int[] Choose(DecorFieldSampler sampler, List<Face> items)
        {
            int n = _quarters.Count;
            if (_count == 1 || Mode == DecorDistrictMode.Single) return new int[n];
            var mass = new float[n];
            foreach (var i in items) mass[i.Quarter] += i.Mass;
            var key = _quarters.OrderBy(q => q.Value).Select(q => q.Key).ToArray();
            switch (Mode)
            {
                case DecorDistrictMode.Floor: return Bands([.. key.Select(k => _places.Floor[k.Place])], mass, 0);
                case DecorDistrictMode.Ceiling: return Bands([.. key.Select(k => _places.Height[k.Place])], mass, 0);
                case DecorDistrictMode.Side when _halves: return [.. key.Select(k => (k.Part - 2) % _count)];
                case DecorDistrictMode.Side:
                    // The middle of the map is common ground, and both bases are built alike.
                    var off = key.Select(k => k.Part > 0 ? _teams!.Lead(items.Where(i => i.Quarter == _quarters[k]).Select(i => i.Eye)) : _teams!.Lead(k.Place)).ToArray();
                    return Bands(off, mass, .08f);
                case DecorDistrictMode.Quadrant:
                    // Opposite corners share a district when there are not enough to go round, and neighbours never do.
                    int[] corner = _count > 3 ? [0, 1, 3, 2] : _count == 3 ? [0, 1, 1, 2] : [0, 1, 1, 0];
                    return [.. key.Select(k => corner[k.Part > 0 ? (k.Part - 1) / 8 : Quadrant(_places.Centre[k.Place])])];
            }
            bool rooms = Mode == DecorDistrictMode.Room;
            float whole = mass.Sum();
            for (int q = 0; q < n; q++) mass[q] /= whole;
            var view = Views(items, mass);
            if (!rooms) Bridge(sampler.Map.Passages, items, mass, view);
            var area = Areas(mass, view, rooms);
            int count = area.Max() + 1;
            var size = new float[count];
            var near = new float[count, count];
            for (int q = 0; q < n; q++) size[area[q]] += mass[q];
            for (int a = 0; a < n; a++) for (int b = 0; b < n; b++) near[area[a], area[b]] += view[a, b];
            int hall = Array.FindIndex(key, k => _places.RoomOf(k.Place) == sampler.Landmarks.PrincipalRoom);
            var paint = Colour(size, near, hall < 0 ? Array.IndexOf(size, size.Max()) : area[hall], rooms);
            Layout = (size, paint, near);
            var final = area.Select(a => paint[a]).ToArray();
            // An area is only a guess at what goes together. Let every room change to the paint of what it is seen with.
            if (!rooms) Settle(mass, view, final, hall < 0 ? Array.IndexOf(mass, mass.Max()) : hall);
            return final;
        }

        /// <summary>
        /// How often two quarters are in view together, over the whole map: the chance that a player who looks at two things at once sees
        /// one of them in the first quarter and one in the second. Adds up to 1.
        /// </summary>
        private float[,] Views(List<Face> items, float[] mass)
        {
            int n = mass.Length;
            var view = new float[n, n];
            var at = items.ToDictionary(i => i.Run.Id, i => i.Quarter);
            var share = new float[n];
            float all = 0;
            foreach (var sight in _places.Sights)
            {
                Array.Clear(share);
                foreach (var (run, part) in sight.Seen) if (at.TryGetValue(run, out int q)) share[q] += part;
                for (int a = 0; a < n; a++)
                    if (share[a] > 0) for (int b = 0; b < n; b++) { view[a, b] += share[a] * share[b]; all += share[a] * share[b]; }
            }
            // Where nobody can stand there is nothing to go by, and every quarter is on its own.
            for (int a = 0; a < n; a++)
                if (all <= 0) view[a, a] = mass[a];
                else for (int b = 0; b < n; b++) view[a, b] /= all;
            return view;
        }

        /// <summary>
        /// Counts the two ends of a warpzone as one space. A corridor that runs into one comes out as the same corridor somewhere else,
        /// and little of the far end shows through the opening until a player stands in front of it.
        /// </summary>
        private void Bridge(IReadOnlyList<DecorPassage> passages, List<Face> items, float[] mass, float[,] view)
        {
            // As firm a tie as that between two halves of a hall.
            const float Firm = .7f;
            int End(Vector3 at, Vector3 ahead)
            {
                var spot = at + ahead * 160;
                return items.Where(i => Vector3.DistanceSquared(Vector3.Clamp(spot, i.Run.BoundsMin, i.Run.BoundsMax), spot) < 240 * 240 && Vector3.Dot(i.Run.Center - at, ahead) > -8)
                    .GroupBy(i => i.Quarter).OrderByDescending(g => g.Sum(i => i.Mass)).ThenBy(g => g.Key).Select(g => g.Key).DefaultIfEmpty(-1).First();
            }
            var tied = new HashSet<(int, int)>();
            foreach (var through in passages.Select(p => p.Through))
            {
                int a = End(through.InOrigin, through.InForward), b = End(through.OutOrigin, through.OutForward);
                if (a < 0 || b < 0 || a == b || !tied.Add((Math.Min(a, b), Math.Max(a, b)))) continue;
                float tie = Firm * Math.Min(mass[a], mass[b]);
                view[a, b] += tie;
                view[b, a] += tie;
            }
        }

        // What it costs to give the districts these shares of the map. The first one leads, and no other may be too small to notice.
        private float Balance(ReadOnlySpan<float> share)
        {
            float cost = 0;
            for (int c = 0; c < share.Length; c++)
            {
                float off = share[c] - (c == 0 ? .46f : .54f / (share.Length - 1));
                cost += 1.6f * off * off + 3 * Math.Max(0, share[c] - .56f) + (share[c] == 0 ? .5f : share[c] < .13f ? 2.5f * (.13f - share[c]) : 0);
            }
            return cost;
        }

        /// <summary>
        /// Some walls are seen from the next room more than from their own, across a gallery or over a low roof. Such a wall takes the
        /// paint of what surrounds it in most views.
        /// </summary>
        private void Match(List<Face> items, int[] paint, Func<int, int> plain)
        {
            var group = items.ToDictionary(i => i.Run.Id, i => i.Group);
            var colour = new Dictionary<int, int>();
            foreach (var i in items) colour.TryAdd(i.Group, paint[i.Quarter]);
            var home = colour.ToDictionary();
            // One odd wall in a room is worse than a wall that differs from what lies behind an opening. On fourteen maps this leaves
            // it in one view out of fifteen, against one out of six without.
            const float stay = 3, slow = 1.4f;
            var place = items.GroupBy(i => i.Group).ToDictionary(g => g.Key, g => g.First().Place);
            // What each view shows of every group.
            var views = _places.Sights.Select(s => (s.Place, Seen: s.Seen.Where(v => group.ContainsKey(v.Run)).GroupBy(v => group[v.Run])
                .Select(g => (Group: g.Key, Share: g.Sum(v => v.Share))).ToArray())).ToArray();
            var share = new float[_count];
            var room = new float[_count];
            for (int pass = 0; pass < 6; pass++)
            {
                var ties = new Dictionary<int, float[]>();
                foreach (var view in views)
                {
                    Array.Clear(share);
                    Array.Clear(room);
                    foreach (var (g, part) in view.Seen) { share[colour[g]] += part; if (place[g] == view.Place) room[colour[g]] += part; }
                    foreach (var (g, part) in view.Seen)
                    {
                        if (!ties.TryGetValue(g, out var tie)) ties[g] = tie = new float[_count];
                        bool inside = place[g] == view.Place;
                        for (int c = 0; c < _count; c++) tie[c] += part * (share[c] + (inside ? stay * room[c] : 0) - (c == colour[g] ? inside ? (1 + stay) * part : part : 0));
                    }
                }
                bool moved = false;
                foreach (var (g, tie) in ties.OrderBy(t => t.Key))
                {
                    int now = colour[g], best = Array.IndexOf(tie, tie.Max());
                    // Its own room has the first claim.
                    if (best == now || tie[best] < slow * tie[now] || tie[best] < (now == home[g] ? slow : 1) * tie[home[g]]) continue;
                    colour[g] = best;
                    moved = true;
                }
                if (!moved) break;
            }
            foreach (var i in items) if (colour[i.Group] is var c && c != home[i.Group]) i.Quarter = plain(i.Quarter) + c;
        }

        /// <summary>
        /// Most team maps are built once and turned or mirrored for the other team. For each surface on the second side this finds the one
        /// it was copied from, or -1; null for a map whose sides differ.
        /// </summary>
        private int[]? Twins(List<Face> items)
        {
            if (_teams is not { Teams.Count: 2 }) return null;
            var (first, second) = _teams.Homes;
            Vector3 middle = (first + second) * .5f, along = first - second;
            along.Z = 0;
            if (along.LengthSquared() < 256 * 256) return null;
            static (int, int, int) Cell(Vector3 p) => ((int)MathF.Floor(p.X / 32), (int)MathF.Floor(p.Y / 32), (int)MathF.Floor(p.Z / 32));
            var near = Enumerable.Range(0, items.Count).ToLookup(i => Cell(items[i].Run.Center));
            float whole = items.Sum(i => i.Mass), best = whole * .6f;
            int[]? twins = null;
            // Half a turn, and a mirror along each axis and each diagonal.
            foreach (var (x, y) in new[] { (new Vector2(-1, 0), new Vector2(0, -1)), (new(-1, 0), new(0, 1)), (new(1, 0), new(0, -1)), (new(0, 1), new(1, 0)), (new(0, -1), new(-1, 0)) })
            {
                Vector3 Turn(Vector3 v) => new(v.X * x.X + v.Y * x.Y, v.X * y.X + v.Y * y.Y, v.Z);
                if (Vector3.Distance(Turn(first - middle), second - middle) > 96) continue;
                var found = new int[items.Count];
                float matched = 0;
                for (int i = 0; i < found.Length; i++)
                {
                    var run = items[i].Run;
                    Vector3 at = Turn(run.Center - middle) + middle, n = Turn(run.Normal);
                    var c = Cell(at);
                    found[i] = -1;
                    float close = 16;
                    for (int k = 0; k < 27; k++)
                        foreach (int o in near[(c.Item1 + k % 3 - 1, c.Item2 + k / 3 % 3 - 1, c.Item3 + k / 9 - 1)])
                            if (Vector3.Dot(items[o].Run.Normal, n) > .98f && MathF.Abs(items[o].Run.Area - run.Area) < .1f * run.Area + 64 && Vector3.Distance(items[o].Run.Center, at) is var d && d < close)
                                (close, found[i]) = (d, o);
                    if (found[i] >= 0) matched += items[i].Mass;
                    // The first team leads.
                    if (Vector3.Dot(run.Center - middle, along) >= -1) found[i] = found[i] >= 0 ? -2 : -1;
                }
                if (matched > best) (best, twins) = (matched, found);
            }
            return twins;
        }

        // Gives the second side what the first one wears, in its own colour. The rest of a room follows what has a twin if all is set.
        private void Mirror(List<Face> items, int[] twins, int[] quarters, int own, bool all)
        {
            // On an open map the second half has a district of its own.
            int Style(int district) => _halves && _count > 1 && district < 2 ? 1 - district : district;
            int Other(int colour) => Style(colour % _count) + _count * (colour / _count is 1 or 2 ? 3 - colour / _count : colour / _count);
            var want = twins.Select(t => t >= 0 ? Other(_colour[quarters[t]]) : -1).ToArray();
            if (all)
            {
                int Most(IEnumerable<int> of) => of.Where(i => want[i] >= 0).GroupBy(i => want[i]).OrderByDescending(g => g.Sum(i => items[i].Mass)).ThenBy(g => g.Key).Select(g => g.Key).DefaultIfEmpty(-1).First();
                foreach (var room in Enumerable.Range(0, items.Count).GroupBy(i => items[i].Place).ToArray())
                {
                    // A room in the middle leads one half of itself and follows with the other.
                    if (room.Any(i => twins[i] == -2)) continue;
                    int most = Most(room);
                    if (most < 0) continue;
                    foreach (int i in room) if (want[i] < 0) want[i] = most;
                    foreach (var (key, q) in _quarters) if (key.Place == room.Key) _colour[q] = most;
                }
                foreach (var group in Enumerable.Range(0, items.Count).Where(i => twins[i] != -2).GroupBy(i => items[i].Group).ToArray())
                    if (group.Any(i => want[i] < 0) && Most(group) is >= 0 and var most)
                        foreach (int i in group) if (want[i] < 0) want[i] = most;
            }
            for (int i = 0; i < want.Length; i++)
                if (want[i] >= 0 && _colour[quarters[i]] != want[i]) quarters[i] = own + want[i];
        }

        private void Settle(float[] mass, float[,] view, int[] paint, int hall)
        {
            int n = mass.Length;
            var share = new float[_count];
            for (int q = 0; q < n; q++) share[paint[q]] += mass[q];
            for (int pass = 0; pass < 12; pass++)
            {
                bool moved = false;
                foreach (int q in Enumerable.Range(0, n).OrderBy(q => mass[q]).ThenBy(q => q))
                {
                    if (q == hall) continue;
                    int was = paint[q], best = was;
                    var tie = new float[_count];
                    for (int o = 0; o < n; o++) if (o != q) tie[paint[o]] += 2 * view[q, o];
                    float now = Balance(share) - tie[was], least = now - 1e-4f;
                    for (int c = 0; c < _count; c++)
                    {
                        if (c == was) continue;
                        share[was] -= mass[q]; share[c] += mass[q];
                        float cost = Balance(share) - tie[c];
                        share[was] += mass[q]; share[c] -= mass[q];
                        if (cost < least) (least, best) = (cost, c);
                    }
                    if (best == was) continue;
                    share[was] -= mass[q]; share[best] += mass[q];
                    paint[q] = best;
                    moved = true;
                }
                if (!moved) break;
            }
        }

        /// <summary>
        /// Sorts places into as many bands as there are districts, by height or by distance, with the limits where the values leave the
        /// widest gaps. The largest band wears the first district, or the lowest one if <paramref name="low"/> is set.
        /// </summary>
        private int[] Bands(float[] value, float[] mass, float low)
        {
            var levels = value.Zip(mass).GroupBy(v => low > 0 ? MathF.Round(v.First / low) : MathF.Round(v.First / 24)).OrderBy(g => g.Key)
                .Select(g => (g.Key, Mass: g.Sum(v => v.Second), At: g.Sum(v => v.First * v.Second) / MathF.Max(1e-3f, g.Sum(v => v.Second)))).ToArray();
            int bands = Math.Min(_count, levels.Length);
            float whole = mass.Sum(), spread = MathF.Max(1e-3f, levels[^1].At - levels[0].At);
            // The least total spread within the bands, with a price on a band too small to notice.
            var least = new float[bands + 1, levels.Length + 1];
            var from = new int[bands + 1, levels.Length + 1];
            for (int b = 0; b <= bands; b++) for (int i = 0; i <= levels.Length; i++) least[b, i] = b == 0 && i == 0 ? 0 : float.MaxValue;
            for (int b = 1; b <= bands; b++)
                for (int i = 1; i <= levels.Length; i++)
                    for (int j = 0; j < i; j++)
                    {
                        if (least[b - 1, j] == float.MaxValue) continue;
                        float m = 0, sum = 0, square = 0;
                        for (int k = j; k < i; k++) { float x = (levels[k].At - levels[0].At) / spread; m += levels[k].Mass / whole; sum += x * levels[k].Mass / whole; square += x * x * levels[k].Mass / whole; }
                        float cost = least[b - 1, j] + square - sum * sum / MathF.Max(1e-6f, m) + (m < .14f ? .6f * (.14f - m) : 0);
                        if (cost < least[b, i]) (least[b, i], from[b, i]) = (cost, j);
                    }
            var band = new Dictionary<float, int>();
            for (int b = bands, i = levels.Length; b > 0; i = from[b, i], b--)
                for (int k = from[b, i]; k < i; k++) band[levels[k].Key] = b - 1;
            var share = new float[bands];
            foreach (var l in levels) share[band[l.Key]] += l.Mass;
            var order = low > 0 && bands > 2 ? Enumerable.Range(0, bands).OrderBy(b => b == 0 ? 0 : 1).ThenByDescending(b => b)
                : low > 0 ? Enumerable.Range(0, bands) : Enumerable.Range(0, bands).OrderByDescending(b => share[b]).ThenBy(b => b);
            var district = new int[bands];
            int next = 0;
            foreach (int b in order) district[b] = next++;
            return [.. value.Select(v => district[band[low > 0 ? MathF.Round(v / low) : MathF.Round(v / 24)]])];
        }

        /// <summary>Joins the places that are seen together most into areas, so that a hall goes with its aisles and one area ends at a door.</summary>
        private static int[] Areas(float[] mass, float[,] view, bool rooms)
        {
            int n = mass.Length;
            var root = Enumerable.Range(0, n).ToArray();
            int Find(int i) { while (root[i] != i) i = root[i] = root[root[i]]; return i; }
            var size = mass.ToArray();
            var near = (float[,])view.Clone();
            var seen = new float[n];
            for (int a = 0; a < n; a++) for (int b = 0; b < n; b++) seen[a] += view[a, b];
            var live = Enumerable.Range(0, n).ToList();
            float scrap = rooms ? .006f : .015f;
            while (live.Count > 1)
            {
                (int A, int B)? next = null;
                float best = 0;
                for (int x = 0; x < live.Count; x++)
                    for (int y = x + 1; y < live.Count; y++)
                    {
                        int a = live[x], b = live[y];
                        // How much of what is seen with the smaller one belongs to the larger one.
                        float tie = near[a, b] / MathF.Max(1e-6f, Math.Min(seen[a], seen[b])), sum = size[a] + size[b], score;
                        if (tie <= 1e-4f) continue;
                        if (Math.Min(size[a], size[b]) < scrap) score = 1000 + tie;
                        else if (sum > .42f) continue;
                        else if (tie > (rooms ? .5f : .3f)) score = 100 + tie;
                        else if (!rooms && live.Count > MaxAreas) score = tie / sum;
                        else continue;
                        if (score > best) (best, next) = (score, (a, b));
                    }
                if (next is not { } pair) break;
                root[pair.B] = pair.A;
                size[pair.A] += size[pair.B];
                seen[pair.A] += seen[pair.B];
                live.Remove(pair.B);
                foreach (int o in live) if (o != pair.A) near[pair.A, o] = near[o, pair.A] = near[pair.A, o] + near[pair.B, o];
            }
            var name = live.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => x.i);
            return [.. Enumerable.Range(0, n).Select(i => name[Find(i)])];
        }

        // The hall of the map wears the first district and about half of the rest goes with it. Areas that are seen together match, or,
        // where every room is to have its own paint, differ.
        private int[] Colour(float[] size, float[,] near, int hall, bool rooms)
        {
            int areas = size.Length, colours = _count;
            var paint = new int[areas];
            var best = new int[areas];
            float least = float.MaxValue;
            void Try()
            {
                float cost = Cost();
                if (cost < least - 1e-5f) { least = cost; paint.CopyTo(best, 0); }
            }
            if (Math.Pow(colours, areas) <= 20_000)
            {
                int all = (int)Math.Round(Math.Pow(colours, areas));
                for (int n = 0; n < all; n++)
                {
                    for (int q = 0, k = n; q < areas; q++, k /= colours) paint[q] = k % colours;
                    Try();
                }
                return best;
            }
            // Too many to try them all: improve one area, or swap two, until nothing helps.
            for (int start = 0; start < 8; start++)
            {
                for (int q = 0; q < areas; q++) paint[q] = q == hall ? 0 : (q * (start + 1) + start) % colours;
                float now = Cost();
                for (bool better = true; better;)
                {
                    better = false;
                    for (int a = 0; a < areas; a++)
                    {
                        int was = paint[a];
                        for (int c = 0; c < colours; c++)
                        {
                            paint[a] = c;
                            float cost = Cost();
                            if (cost < now - 1e-5f) { (now, was) = (cost, c); better = true; }
                        }
                        paint[a] = was;
                        for (int b = a + 1; b < areas; b++)
                        {
                            if (paint[a] == paint[b]) continue;
                            (paint[a], paint[b]) = (paint[b], paint[a]);
                            float cost = Cost();
                            if (cost < now - 1e-5f) { now = cost; better = true; }
                            else (paint[a], paint[b]) = (paint[b], paint[a]);
                        }
                    }
                }
                Try();
            }
            return best;

            float Cost()
            {
                Span<float> share = stackalloc float[colours];
                for (int q = 0; q < areas; q++) share[paint[q]] += size[q];
                float cost = (paint[hall] == 0 ? 0 : .15f) + Balance(share);
                for (int a = 0; a < areas; a++)
                    for (int b = a + 1; b < areas; b++)
                        // The room next door matters more than one that shows through two doors in a row.
                        if (rooms) cost += paint[a] == paint[b] && near[a, b] > 1e-5f ? .01f + MathF.Min(.08f, near[a, b] / MathF.Max(1e-6f, Math.Min(size[a], size[b]))) : 0;
                        else if (paint[a] != paint[b]) cost += 2 * near[a, b];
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
            d.Metal == Vector3.Zero ? new(.42f, .22f, .07f) : d.Metal, d.Accent == Vector3.Zero ? frame * .7f : d.Accent, DecorTeams.LampColour(Vector3.One, d));
    }

    /// <summary>The one rule that lays out whole walls, if the theme has one.</summary>
    private static DecorKitRule? OrderRule(DecorThemePack theme) =>
        theme.KitRules.FirstOrDefault(r => r.TargetClass == DecorTargetClass.WallField && DecorKitGeometry.IsOrder(r.ProfileOrModuleId));

    private static bool HasOrder(RoomSolveContext ctx) => OrderRule(ctx.Theme) is { } rule && !IsLayerHidden(ctx.HiddenLayers, rule.Kind)
        && ComputeMonotonicKeepProbability(ctx, rule, 1) > .001f;
}
