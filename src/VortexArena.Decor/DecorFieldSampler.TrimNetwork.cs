using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>What a horizontal (or raking) edge of a visible wall meets.</summary>
internal enum TrimEdge
{
    /// <summary>The wall stands on a floor deep enough to be walked on.</summary>
    Floor,
    /// <summary>The wall stands on something too narrow to walk on: the baseboard of the map itself, or a string course.</summary>
    Ledge,
    /// <summary>The wall stops above open air: the underside of a deck or an overhanging storey.</summary>
    Underside,
    /// <summary>The wall runs up into a ceiling.</summary>
    Ceiling,
    /// <summary>The wall stops below open air: a deck edge, a parapet or a wall under the sky.</summary>
    Coping,
    /// <summary>Visible wall that no moulding can stand on: a set-back course, or a storey over a chamfer.</summary>
    Field,
}

/// <summary>Why an edge has no neighbour at one of its ends.</summary>
internal enum TrimStop
{
    /// <summary>Another wall, a column or a stringer stands in the way.</summary>
    Butt,
    /// <summary>The wall goes on but its edge changes level.</summary>
    Step,
    /// <summary>The wall ends and nothing takes the edge round the corner.</summary>
    Free,
}

/// <summary>One straight length of wall edge that a moulding could follow, linked to its neighbours.</summary>
internal sealed class TrimLine
{
    public required InterpretedSurfaceRun Run { get; init; }
    public required TrimEdge Edge { get; set; }
    public required Vector3 Normal { get; init; }
    public Vector3 A, B;
    /// <summary>Visible wall between this edge and whatever is opposite it, piecewise linear in the distance from A.</summary>
    public readonly List<(float Start, float End, float ClearStart, float ClearEnd)> Clear = [];
    /// <summary>Open height in front of the wall, down to the next floor.</summary>
    public float Drop;
    /// <summary>Height of a ledge above the floor in front of it, and how far it stands out from the wall.</summary>
    public float Plinth, Shelf;
    /// <summary>The wall carries on past both ends, as over a doorway or under a window.</summary>
    public bool Opening;
    public TrimLine? Prev, Next;
    public TrimStop StopA, StopB;
    /// <summary>Source patch of one chord of a curved wall, or 0.</summary>
    public int Patch;
    public int Chord;
    /// <summary>Height of the risers hidden behind a raking skirting, or 0 on any other edge.</summary>
    public float Riser;
    public int Id;

    public bool Head => Edge is TrimEdge.Ceiling or TrimEdge.Coping;
    public int RoomId => Run.RoomId;
    public float Length => Vector3.Distance(A, B);
    public Vector3 Along => Vector3.Normalize(B - A);
    public bool Raking => Math.Abs(A.Z - B.Z) > .05f;
    public float MinClear => Clear.Count == 0 ? 0 : Clear.Min(c => Math.Min(c.ClearStart, c.ClearEnd));

    public TrimLine Copy(Vector3 a, Vector3 b)
    {
        var line = new TrimLine { Run = Run, Edge = Edge, Normal = Normal, A = a, B = b, Drop = Drop, Opening = Opening, Plinth = Plinth, Shelf = Shelf,
            Patch = Patch, Chord = Chord, Riser = Riser, Id = Id };
        float start = Vector3.Distance(A, a), end = start + Vector3.Distance(a, b);
        foreach (var c in Clear)
        {
            float lo = Math.Max(c.Start, start), hi = Math.Min(c.End, end);
            if (hi <= lo) continue;
            float At(float t) => c.End - c.Start < .001f ? c.ClearStart
                : c.ClearStart + (c.ClearEnd - c.ClearStart) * (t - c.Start) / (c.End - c.Start);
            line.Clear.Add((lo - start, hi - start, At(lo), At(hi)));
        }
        return line;
    }
}

public sealed partial class DecorFieldSampler
{
    private IReadOnlyList<TrimLine>? _trimLines;
    private List<TrimLine> _fieldLines = [];
    private List<(int Lower, int Upper, Vector3 Joint)> _courses = [];

    /// <summary>
    /// Every top and bottom edge of the walls a player can see, found in the solids themselves and joined
    /// round corners, over material seams and across rooms. It depends on the map alone, never on a theme.
    /// </summary>
    internal IReadOnlyList<TrimLine> TrimLines => LazyInitializer.EnsureInitialized(ref _trimLines, () =>
    {
        var tracer = new TrimTracer(this);
        var lines = tracer.Trace();
        _fieldLines = tracer.Fields;
        _courses = tracer.Courses;
        return lines;
    });

    /// <summary>Curved walls that stand one on another, with a point in the air in front of the middle of each joint.</summary>
    internal IReadOnlyList<(int Lower, int Upper, Vector3 Joint)> Courses => TrimLines.Count >= 0 ? _courses : [];

    /// <summary>The lower edge of every stretch of visible wall that has no base line in <see cref="TrimLines"/>.</summary>
    internal IReadOnlyList<TrimLine> FieldLines => TrimLines.Count >= 0 ? _fieldLines : [];

    private sealed class TrimTracer(DecorFieldSampler fields)
    {
        private const float Skin = .5f, Depth = 6f, Tread = 20f, Context = 192f;

        // One edge of a sliced solid: z = Z + Slope * t between two stations.
        private readonly record struct Rake(float T0, float T1, float Z, float Slope)
        {
            public float At(float t) => Z + Slope * t;
        }
        private sealed record Section(Rake[] Low, Rake[] High, float Min, float Max, bool Sky, bool Glass, bool Curved, bool Rough, bool Natural = false);
        private readonly record struct Band(Rake Low, Rake High, float Lo, float Hi, bool LowSky, bool LowRough, bool HighRough);
        private readonly record struct Edge(TrimEdge Kind, Rake Line, Rake Opposite, float Plinth = 0, float Shelf = 0, bool Set = false);

        private readonly List<TrimLine> _lines = [];
        // Tops the wall rises from again a little further back. They have no edge of their own, see Carry.
        private readonly List<TrimLine> _setBack = [];
        public readonly List<TrimLine> Fields = [];
        public readonly List<(int Lower, int Upper, Vector3 Joint)> Courses = [];

        public List<TrimLine> Trace()
        {
            // Each wall is read by itself, so the walls are shared out and their lines put back in order.
            _planes = fields.Map.Surfaces.Where(r => r.Class == SurfaceClass.Wall && !r.IsPatch && r.Polygons.Count > 0).ToLookup(Plane);
            var runs = fields.Map.Surfaces.Where(run => run.Class == SurfaceClass.Wall && !run.IsPatch && Math.Abs(run.Normal.Z) < .001f
                && run.SpanLength >= 1 && run.Height >= 8 && run.Polygons.Count > 0).ToArray();
            var parts = new TrimTracer[runs.Length];
            Parallel.For(0, runs.Length,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) },
                i =>
            {
                parts[i] = new TrimTracer(fields) { _planes = _planes };
                parts[i].TraceRun(runs[i]);
            });
            foreach (var part in parts)
            {
                _lines.AddRange(part._lines);
                _setBack.AddRange(part._setBack);
                Fields.AddRange(part.Fields);
            }
            RakeStairs();
            AddRounds();
            Tangents();
            Link();
            Bridge();
            // A curve takes hold of its neighbours before an edge that is still loose runs on into it.
            if (Carry() | Turn()) Link();
            if (Extend()) Link();
            // A crack in the floor at the foot of a wall is no underside.
            foreach (var l in _lines)
                if (l is { Edge: TrimEdge.Underside, Length: <= 8, Prev.Edge: TrimEdge.Floor, Next.Edge: TrimEdge.Floor }) l.Edge = TrimEdge.Floor;
            for (int i = 0; i < _lines.Count; i++) _lines[i].Id = i;
            LinkFields();
            for (int i = 0; i < Fields.Count; i++) Fields[i].Id = _lines.Count + i;
            return _lines;
        }

        // A wall without a base still goes on across a change of material.
        private void LinkFields()
        {
            static (int, int, int) Key(Vector3 p) => ((int)MathF.Round(p.X), (int)MathF.Round(p.Y), (int)MathF.Round(p.Z));
            var starts = Fields.Where(l => l.Prev == null).ToLookup(l => Key(l.A));
            foreach (var l in Fields)
            {
                if (l.Next != null) continue;
                l.Next = starts[Key(l.B)].FirstOrDefault(n => n != l && n.Prev == null && Vector3.Dot(n.Normal, l.Normal) > .9999f && Vector3.DistanceSquared(n.A, l.B) < .3f);
                if (l.Next != null) l.Next.Prev = l;
            }
        }

        // ---- One wall -------------------------------------------------------------------------

        private void TraceRun(InterpretedSurfaceRun run)
        {
            var n = Vector3.Normalize(run.Normal);
            var right = Vector3.Cross(Vector3.UnitZ, n);
            var origin = run.FootStart with { Z = 0 };
            float t0 = float.MaxValue, t1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
            foreach (var poly in run.Polygons)
                foreach (var v in poly)
                {
                    float t = Vector3.Dot(v - origin, right);
                    t0 = Math.Min(t0, t);
                    t1 = Math.Max(t1, t);
                    z0 = Math.Min(z0, v.Z);
                    z1 = Math.Max(z1, v.Z);
                }
            if (t1 - t0 < 1 || z1 - z0 < 8) return;
            var faces = new List<Section>();
            foreach (var poly in run.Polygons)
                if (MakeSection(poly.Select(v => new Vector2(Vector3.Dot(v - origin, right), v.Z)).ToList(), false, false, false, false) is { } face)
                    faces.Add(face);
            // Other materials of the same wall, which have edges of their own.
            var mates = new List<Section>();
            foreach (var mate in _planes![Plane(run)])
                if (mate != run && mate.BoundsMax.X > run.BoundsMin.X - 1 && mate.BoundsMin.X < run.BoundsMax.X + 1 && mate.BoundsMax.Y > run.BoundsMin.Y - 1 && mate.BoundsMin.Y < run.BoundsMax.Y + 1)
                    foreach (var poly in mate.Polygons)
                        if (MakeSection(poly.Select(v => new Vector2(Vector3.Dot(v - origin, right), v.Z)).ToList(), false, false, false, false) is { } other)
                            mates.Add(other);
            var window = (T0: t0 - 4, T1: t1 + 4, Z0: z0 - Context, Z1: z1 + Context);
            var near = Nearby(origin, right, n, window.T0, window.T1, window.Z0, window.Z1);
            var front = Slice(near, origin + n * Skin, right, window);
            var back = Slice(near, origin - n * Skin, right, window).Where(s => !s.Sky && !s.Glass).ToList();
            var frontDeep = Slice(near, origin + n * Depth, right, window);
            // A lamp or a crate standing a little back from a deck edge does not end the edge.
            var backDeep = Slice(near.Where(s => !Loose(s)).ToList(), origin - n * Depth, right, window).Where(s => !s.Sky && !s.Glass).ToList();

            // A plinth or a set-back course a hand deep is part of the wall. It is no floor to stand a base on and no
            // deck to finish with a coping.
            var tread = Slice(near, origin + n * Tread, right, window);
            var shelf = Slice(near.Where(s => !Loose(s)).ToList(), origin - n * Tread, right, window).Where(s => !s.Sky && !s.Glass).ToList();

            var stations = new List<float> { t0, t1 };
            void Mark(float t) { if (t > t0 && t < t1) stations.Add(t); }
            foreach (var set in new[] { faces, mates, front, back, frontDeep, backDeep, tread, shelf })
                foreach (var s in set)
                {
                    foreach (var r in s.Low) { Mark(r.T0); Mark(r.T1); }
                    foreach (var r in s.High) { Mark(r.T0); Mark(r.T1); }
                }
            // Sloping edges change which solid is outermost part way along.
            var rakes = front.Concat(back).SelectMany(s => s.Low.Concat(s.High)).ToArray();
            for (int i = 0; i < rakes.Length; i++)
            {
                if (Math.Abs(rakes[i].Slope) < .0005f) continue;
                for (int j = 0; j < rakes.Length; j++)
                {
                    float turn = rakes[i].Slope - rakes[j].Slope;
                    if (Math.Abs(turn) < .0005f) continue;
                    float t = (rakes[j].Z - rakes[i].Z) / turn;
                    if (t > Math.Max(rakes[i].T0, rakes[j].T0) && t < Math.Min(rakes[i].T1, rakes[j].T1)) Mark(t);
                }
            }
            stations.Sort();

            var open = new List<(TrimLine Line, Rake Path, float End)>();
            float from = stations[0];
            for (int i = 1; i < stations.Count; i++)
            {
                float to = stations[i];
                if (to - from < .2f) continue;
                float mid = (from + to) * .5f;
                var edges = Column(faces, mates, front, back, frontDeep, backDeep, tread, shelf, mid);
                var next = new List<(TrimLine Line, Rake Path, float End)>();
                foreach (var e in edges)
                {
                    float a = e.Line.At(from), b = e.Line.At(to);
                    bool head = e.Kind is TrimEdge.Ceiling or TrimEdge.Coping;
                    if (fields.Cased(origin + right * mid + Vector3.UnitZ * ((a + b) * .5f + (head ? -10 : 10)), n)) continue;
                    float sign = head ? 1 : -1;
                    float clearA = Math.Max(0, (a - e.Opposite.At(from)) * sign), clearB = Math.Max(0, (b - e.Opposite.At(to)) * sign);
                    if (e.Set)
                    {
                        Vector3 p = origin + right * from + Vector3.UnitZ * a, q = origin + right * to + Vector3.UnitZ * b;
                        var held = _setBack.Find(l => Vector3.DistanceSquared(l.B, p) < .1f);
                        if (held == null) _setBack.Add(held = new TrimLine { Run = run, Edge = e.Kind, Normal = n, A = p, B = p });
                        float start0 = held.Length;
                        held.B = q;
                        held.Clear.Add((start0, held.Length, clearA, clearB));
                        continue;
                    }
                    TrimLine? line = null, before = null;
                    foreach (var (candidate, path, end) in open)
                    {
                        if (candidate.Head != head || from - end > .3f || Math.Abs(path.At(from) - a) > .3f) continue;
                        if (candidate.Next != null || (candidate.Edge == TrimEdge.Field) != (e.Kind == TrimEdge.Field)) continue;
                        before = candidate;
                        if (candidate.Edge == e.Kind && Math.Abs(path.Slope - e.Line.Slope) < .003f && Math.Abs(candidate.Plinth - e.Plinth) < 1
                            && candidate.Shelf == e.Shelf) line = candidate;
                        break;
                    }
                    Vector3 At(float t, float z) => origin + right * t + Vector3.UnitZ * z;
                    if (line == null)
                    {
                        line = new TrimLine { Run = run, Edge = e.Kind, Normal = n, A = At(from, a), B = At(to, b), Plinth = e.Plinth, Shelf = e.Shelf };
                        if (before != null)
                        {
                            line.Prev = before;
                            before.Next = line;
                        }
                        (e.Kind == TrimEdge.Field ? Fields : _lines).Add(line);
                    }
                    float start = Vector3.Distance(line.A, At(from, a));
                    line.B = At(to, b);
                    line.Clear.Add((start, Vector3.Distance(line.A, line.B), clearA, clearB));
                    next.Add((line, e.Line, to));
                }
                open = next;
                from = to;
            }
        }

        private ILookup<(int, int, int), InterpretedSurfaceRun>? _planes;

        private static (int, int, int) Plane(InterpretedSurfaceRun r) => ((int)MathF.Round(r.Normal.X * 512), (int)MathF.Round(r.Normal.Y * 512),
            (int)MathF.Round(Vector3.Dot(r.Normal, r.Polygons[0][0]) * 2));

        private static bool Loose(TraceSolid s)
        {
            var size = s.BoundsMax - s.BoundsMin;
            return Math.Max(size.X, size.Y) <= 40 && size.Z <= 40;
        }

        // The visible part of the wall at one station is solid just behind the face and air just in front.
        private static List<Edge> Column(List<Section> faces, List<Section> mates, List<Section> front, List<Section> back,
            List<Section> frontDeep, List<Section> backDeep, List<Section> tread, List<Section> shelf, float t)
        {
            var edges = new List<Edge>();
            var own = Bands(faces, t);
            if (own.Count == 0) return edges;
            var beside = Bands(mates, t);
            var solid = Bands(back, t);
            var cover = Bands(front, t);
            var deep = Bands(frontDeep, t);
            var rear = Bands(backDeep, t);
            var ground = Bands(tread, t);
            // A wall is finished with a coping where the hill behind it goes on up, as a retaining wall is.
            var built = Bands(backDeep, t, true);
            var raised = Bands(shelf, t, true);
            static bool Covers(List<Band> bands, float z)
            {
                foreach (var b in bands)
                    if (z > b.Lo && z < b.Hi) return true;
                return false;
            }
            static bool Overlaps(List<Band> bands, float from, float to)
            {
                foreach (var b in bands)
                    if (b.Hi > from && b.Lo < to) return true;
                return false;
            }
            static bool Leans(List<Band> bands, float z)
            {
                foreach (var b in bands)
                    if (!b.LowSky && b.Lo >= z - 1 && b.Lo < z + Depth * 2.6f) return true;
                return false;
            }
            static float Fall(List<Band> bands, float z)
            {
                float fall = Context;
                foreach (var b in bands) if (b.Hi < z + 2) fall = Math.Min(fall, Math.Max(0, z - b.Hi));
                return MathF.Round(fall * 4) / 4;
            }
            // The outline of a pipe or a vault on the wall is a curve, and no straight moulding follows that.
            void Visible(Rake lowLine, float lo, bool floor, bool rough, Rake highLine, float hi, bool ceiling, bool sky, bool vault)
            {
                if (hi - lo < 8) return;
                int found = edges.Count;
                if (Covers(own, lo + 1) && !Covers(deep, lo + 2))
                {
                    bool seat = floor && Covers(deep, lo - 1);
                    if (seat && Overlaps(ground, lo - 14, lo + 2)) { if (!rough) edges.Add(new(TrimEdge.Floor, lowLine, highLine)); }
                    else if (floor)
                    {
                        if (!rough) edges.Add(new(TrimEdge.Ledge, lowLine, highLine, Fall(ground, lo), seat ? Depth : Depth * .5f));
                    }
                    else if (!Covers(rear, lo - 1)) edges.Add(new(TrimEdge.Underside, lowLine, highLine));
                }
                if (edges.Count == found && hi - lo >= 40)
                {
                    // Something stands close in front of the foot, or the wall goes on behind the surface.
                    foreach (var b in deep)
                        if (b.Lo < lo + 2 && b.Hi > lo + 2) lowLine = b.High;
                    // Or the lower part of it was never meant to be seen.
                    if (!Covers(own, lowLine.At(t) + 4) && !Covers(beside, lowLine.At(t) + 4))
                        foreach (var o in own)
                            if (o.Lo > lowLine.At(t) && o.Lo < hi && !Covers(beside, o.Lo - 2)) { lowLine = o.Low; break; }
                    if (Covers(own, lowLine.At(t) + 4) && !vault && highLine.At(t) - lowLine.At(t) >= 40)
                        edges.Add(new(TrimEdge.Field, lowLine, highLine));
                }
                if (Covers(own, hi - 1) && !Covers(deep, hi - 2))
                {
                    // Under a canopy that leans out from the head of the wall there is as good as a ceiling.
                    if (!vault && Leans(deep, hi)) edges.Add(new(TrimEdge.Ceiling, highLine, lowLine));
                    else if (ceiling && !sky && Covers(deep, hi + 1)) { if (!vault) edges.Add(new(TrimEdge.Ceiling, highLine, lowLine)); }
                    else if (sky || (!ceiling && !Covers(built, hi + 1))) edges.Add(new(TrimEdge.Coping, highLine, lowLine, Set: !sky && Covers(raised, hi + 8)));
                }
            }
            foreach (var wall in solid)
            {
                var low = wall.Low;
                float lo = wall.Lo;
                bool floor = false, rough = false;
                foreach (var c in cover)
                {
                    if (c.Hi <= lo + .3f)
                    {
                        if (c.Hi > lo - .3f)
                        {
                            floor = true;
                            rough = c.HighRough;
                            low = c.High;
                            lo = c.Hi;
                        }
                        continue;
                    }
                    if (c.Lo >= wall.Hi - .3f)
                    {
                        if (c.Lo > wall.Hi + .3f) break;
                        Visible(low, lo, floor, rough, c.Low, c.Lo, true, c.LowSky, c.LowRough);
                        lo = float.PositiveInfinity;
                        break;
                    }
                    if (c.Lo > lo) Visible(low, lo, floor, rough, c.Low, c.Lo, true, c.LowSky, c.LowRough);
                    low = c.High;
                    lo = c.Hi;
                    floor = true;
                    rough = c.HighRough;
                    if (lo >= wall.Hi) break;
                }
                if (lo < wall.Hi) Visible(low, lo, floor, rough, wall.High, wall.Hi, false, false, false);
            }
            return edges;
        }

        private static List<Band> Bands(List<Section> sections, float t, bool built = false)
        {
            var bands = new List<Band>();
            foreach (var s in sections)
            {
                if (t <= s.Min || t >= s.Max || built && s.Natural) continue;
                Rake? low = null, high = null;
                foreach (var r in s.Low) if (t >= r.T0 && t <= r.T1) { low = r; break; }
                foreach (var r in s.High) if (t >= r.T0 && t <= r.T1) { high = r; break; }
                if (low is not { } l || high is not { } h || h.At(t) - l.At(t) < .02f) continue;
                bands.Add(new(l, h, l.At(t), h.At(t), s.Sky, s.Curved && Math.Abs(l.Slope) > .02f,
                    s.Rough || (s.Curved && Math.Abs(h.Slope) > .02f)));
            }
            if (bands.Count < 2) return bands;
            bands.Sort(static (a, b) => a.Lo.CompareTo(b.Lo));
            int count = 0;
            for (int i = 1; i < bands.Count; i++)
            {
                var top = bands[count];
                var b = bands[i];
                if (b.Lo > top.Hi + .15f) bands[++count] = b;
                else if (b.Hi > top.Hi) bands[count] = top with { High = b.High, Hi = b.Hi, HighRough = b.HighRough };
            }
            bands.RemoveRange(count + 1, bands.Count - count - 1);
            return bands;
        }

        private List<TraceSolid> Nearby(Vector3 origin, Vector3 right, Vector3 n, float t0, float t1, float z0, float z1)
        {
            var a = origin + right * t0;
            var b = origin + right * t1;
            var lo = Vector3.Min(a, b) with { Z = z0 } - new Vector3(Tread + 1, Tread + 1, 0);
            var hi = Vector3.Max(a, b) with { Z = z1 } + new Vector3(Tread + 1, Tread + 1, 0);
            var found = new List<TraceSolid>();
            float plane = Vector3.Dot(origin, n);
            foreach (var grid in new[] { fields._solids, fields.Curves.Solids })
            {
                var seen = new HashSet<int>();
                for (int gz = (int)MathF.Floor(lo.Z / SpatialCellSize); gz <= (int)MathF.Floor(hi.Z / SpatialCellSize); gz++)
                for (int gy = (int)MathF.Floor(lo.Y / SpatialCellSize); gy <= (int)MathF.Floor(hi.Y / SpatialCellSize); gy++)
                for (int gx = (int)MathF.Floor(lo.X / SpatialCellSize); gx <= (int)MathF.Floor(hi.X / SpatialCellSize); gx++)
                {
                    foreach (int id in grid.Ids(gx, gy, gz))
                    {
                        if (id < 0) break;
                        var s = grid.Solids[id];
                        if (s.BoundsMax.X < lo.X || s.BoundsMax.Y < lo.Y || s.BoundsMax.Z < lo.Z ||
                            s.BoundsMin.X > hi.X || s.BoundsMin.Y > hi.Y || s.BoundsMin.Z > hi.Z) continue;
                        var centre = (s.BoundsMin + s.BoundsMax) * .5f;
                        var half = (s.BoundsMax - s.BoundsMin) * .5f;
                        float reach = Math.Abs(n.X) * half.X + Math.Abs(n.Y) * half.Y + Tread + 1;
                        if (Math.Abs(Vector3.Dot(centre, n) - plane) <= reach && seen.Add(id)) found.Add(s);
                    }
                }
            }
            return found;
        }

        private static List<Section> Slice(List<TraceSolid> solids, Vector3 origin, Vector3 right,
            (float T0, float T1, float Z0, float Z1) window)
        {
            var sections = new List<Section>();
            var poly = new List<Vector2>();
            var clipped = new List<Vector2>();
            foreach (var solid in solids)
            {
                poly.Clear();
                poly.Add(new(window.T0, window.Z0));
                poly.Add(new(window.T1, window.Z0));
                poly.Add(new(window.T1, window.Z1));
                poly.Add(new(window.T0, window.Z1));
                foreach (var plane in solid.Planes)
                {
                    var axis = new Vector2(Vector3.Dot(plane.Normal, right), plane.Normal.Z);
                    float limit = plane.Dist - Vector3.Dot(plane.Normal, origin);
                    if (axis.LengthSquared() < 1e-9f)
                    {
                        if (limit < 0) poly.Clear();
                        if (poly.Count == 0) break;
                        continue;
                    }
                    clipped.Clear();
                    for (int i = 0; i < poly.Count; i++)
                    {
                        var p = poly[i];
                        var q = poly[(i + 1) % poly.Count];
                        float dp = Vector2.Dot(axis, p) - limit, dq = Vector2.Dot(axis, q) - limit;
                        if (dp <= 0) clipped.Add(p);
                        if ((dp < 0 && dq > 0) || (dp > 0 && dq < 0)) clipped.Add(Vector2.Lerp(p, q, dp / (dp - dq)));
                    }
                    (poly, clipped) = (clipped, poly);
                    if (poly.Count < 3) break;
                }
                if (poly.Count >= 3 && MakeSection(poly, solid.IsSky, solid.IsGlass, solid.IsCurve, solid.IsRough) is { } section)
                    sections.Add(solid.IsNatural ? section with { Natural = true } : section);
            }
            return sections;
        }

        private static Section? MakeSection(List<Vector2> poly, bool sky, bool glass, bool curved, bool rough)
        {
            float area = 0;
            for (int i = 0; i < poly.Count; i++)
            {
                var p = poly[i] - poly[0];
                var q = poly[(i + 1) % poly.Count] - poly[0];
                area += p.X * q.Y - p.Y * q.X;
            }
            if (Math.Abs(area) < .1f) return null;
            var low = new List<Rake>();
            var high = new List<Rake>();
            float min = float.MaxValue, max = float.MinValue;
            for (int i = 0; i < poly.Count; i++)
            {
                var p = poly[i];
                var q = poly[(i + 1) % poly.Count];
                min = Math.Min(min, p.X);
                max = Math.Max(max, p.X);
                if (Math.Abs(p.X - q.X) < .02f) continue;
                bool bottom = (q.X > p.X) == (area > 0);
                if (q.X < p.X) (p, q) = (q, p);
                float slope = (q.Y - p.Y) / (q.X - p.X);
                if (Math.Abs(slope) < .0005f) slope = 0;
                (bottom ? low : high).Add(new(p.X, q.X, slope == 0 ? (p.Y + q.Y) * .5f : p.Y - slope * p.X, slope));
            }
            return low.Count == 0 || high.Count == 0 ? null : new([.. low], [.. high], min, max, sky, glass, curved, rough);
        }

        // ---- Stairs ---------------------------------------------------------------------------

        // Treads leave a wall one short level contact each. Give the flight a single raking
        // skirting along its nosings, as a joiner would, and meet the level runs at both ends.
        private void RakeStairs()
        {
            var planes = _lines.Where(l => l.Edge == TrimEdge.Floor && !l.Raking && l.Patch == 0).GroupBy(l =>
                (MathF.Round(l.Normal.X * 500), MathF.Round(l.Normal.Y * 500), MathF.Round(Vector3.Dot(l.Normal, l.A) * 4)));
            var dropped = new HashSet<TrimLine>();
            var added = new List<TrimLine>();
            foreach (var plane in planes)
            {
                var right = Vector3.Cross(Vector3.UnitZ, plane.First().Normal);
                var starts = plane.OrderBy(l => Vector3.Dot(l.A, right)).ThenBy(l => l.A.Z).ToArray();
                TrimLine? After(TrimLine line, int sign, float rise)
                {
                    float end = Vector3.Dot(line.B, right);
                    TrimLine? best = null;
                    foreach (var l in starts)
                    {
                        float gap = Vector3.Dot(l.A, right) - end, dz = (l.A.Z - line.B.Z) * sign;
                        if (gap > 1) break;
                        if (gap < -1 || dz < 3 || dz > 24 || (rise > 0 && Math.Abs(dz - rise) > 1.5f) || dropped.Contains(l)) continue;
                        if (best == null || dz < (best.A.Z - line.B.Z) * sign) best = l;
                    }
                    return best;
                }
                foreach (var start in starts)
                foreach (int sign in new[] { 1, -1 })
                {
                    if (dropped.Contains(start)) continue;
                    var flight = new List<TrimLine> { start };
                    float rise = 0, tread = 0;
                    while (After(flight[^1], sign, rise) is { } next)
                    {
                        // Only the first and the last may be landings.
                        if (flight.Count > 1)
                        {
                            float length = flight[^1].Length;
                            if (length > 40 || (tread > 0 && Math.Abs(length - tread) > 2)) break;
                            tread = length;
                        }
                        rise = Math.Abs(next.A.Z - flight[^1].B.Z);
                        flight.Add(next);
                    }
                    if (flight.Count < 4 || tread < 5) continue;
                    var first = flight[0];
                    var last = flight[^1];
                    // The lower landing gives up one going so that the rake meets it at the floor.
                    var lower = sign > 0 ? first : last;
                    Vector3 a, b;
                    if (sign > 0)
                    {
                        bool room = first.Length > tread + 8;
                        a = room ? first.B - right * tread : first.B + Vector3.UnitZ * rise;
                        b = last.A;
                        if (room) added.Add(first.Copy(first.A, a));
                        added.Add(last);
                    }
                    else
                    {
                        bool room = last.Length > tread + 8;
                        a = first.B;
                        b = room ? last.A + right * tread : last.A + Vector3.UnitZ * rise;
                        added.Add(first);
                        if (room) added.Add(last.Copy(b, last.B));
                    }
                    var rake = new TrimLine { Run = flight[flight.Count / 2].Run, Edge = TrimEdge.Floor, Normal = first.Normal,
                        A = a, B = b, Riser = rise };
                    float clear = Math.Max(0, flight.Skip(1).Take(flight.Count - 2).Min(l => l.MinClear) - rise);
                    rake.Clear.Add((0, rake.Length, clear, clear));
                    foreach (var l in flight) dropped.Add(l);
                    added.Add(rake);
                    if (lower.Next is { } n) n.Prev = null;
                    if (lower.Prev is { } p) p.Next = null;
                }
            }
            if (dropped.Count == 0) return;
            foreach (var l in dropped)
            {
                if (l.Prev is { } p && p.Next == l) p.Next = null;
                if (l.Next is { } n && n.Prev == l) n.Prev = null;
                l.Prev = l.Next = null;
            }
            _lines.RemoveAll(dropped.Contains);
            _lines.AddRange(added.Distinct());
        }

        // ---- Curved walls ---------------------------------------------------------------------

        private readonly List<(InterpretedSurfaceRun Run, int Patch, Vector3[] Foot, float Height)> _rounds = [];

        private void AddRounds()
        {
            var paths = new List<(InterpretedSurfaceRun Run, int Patch, bool Head, Vector3[] Path, float Plumb)>();
            foreach (var run in fields.Map.Surfaces)
            {
                if (!run.IsPatch || run.Class != SurfaceClass.Wall || !fields.Patches.TryGetValue(run.SourceFaces[0].FaceIndex, out var patch)) continue;
                foreach (bool head in new[] { false, true })
                    if (DecorSolver.RoundEdge(patch, run, head, out float plumb) is { } path)
                    {
                        paths.Add((run, patch.Id, head, path, plumb));
                        if (!head) _rounds.Add((run, patch.Id, path, plumb));
                    }
            }
            static (int, int, int, int, int) Key(Vector3 a, Vector3 b) => ((int)MathF.Round(a.X), (int)MathF.Round(a.Y),
                (int)MathF.Round(b.X), (int)MathF.Round(b.Y), (int)MathF.Round(a.Z));
            // Curves are often built from stacked courses. Only the outermost ones have an edge.
            var feet = new HashSet<(int, int, int, int, int)>(paths.Where(p => !p.Head).Select(p => Key(p.Path[0], p.Path[^1])));
            var heads = new HashSet<(int, int, int, int, int)>(paths.Where(p => p.Head).Select(p => Key(p.Path[0], p.Path[^1])));
            // The wall goes on through every course above a foot, and below a head, just as it does on the flat wall beside it.
            var courses = paths.GroupBy(p => (p.Head, p.Run.Id)).ToDictionary(g => g.Key, g => g.First());
            var footings = courses.Values.GroupBy(p => (p.Head, Key(p.Path[0], p.Path[^1]))).ToDictionary(g => g.Key, g => g.First());
            float Stacked(InterpretedSurfaceRun run, bool top)
            {
                float more = 0;
                for (int n = 0; n < 16 && courses.TryGetValue((!top, run.Id), out var far) && footings.TryGetValue((top, Key(far.Path[0], far.Path[^1])), out var next); n++)
                {
                    more += next.Plumb;
                    run = next.Run;
                }
                return more;
            }
            foreach (var foot in courses.Values.Where(c => !c.Head))
            {
                int mid = foot.Path.Length / 2;
                if (footings.TryGetValue((true, Key(foot.Path[0], foot.Path[^1])), out var below) && below.Run != foot.Run)
                    Courses.Add((below.Run.Id, foot.Run.Id, foot.Path[mid] + DecorSolver.ChordNormal(foot.Path[mid - 1], foot.Path[mid]) * 8));
            }
            foreach (var (run, patch, top, path, plumb) in paths)
            {
                if ((top ? feet : heads).Contains(Key(path[0], path[^1])) || path.Zip(path.Skip(1)).Any(p => Vector3.Distance(p.First, p.Second) < .5f)) continue;
                var up = top ? -Vector3.UnitZ : Vector3.UnitZ;
                float more = Stacked(run, top);
                var level = new float?[path.Length];
                var normals = new Vector3[path.Length];
                for (int i = 0; i < path.Length; i++)
                {
                    normals[i] = Vector3.Normalize((i > 0 ? DecorSolver.ChordNormal(path[i - 1], path[i]) : Vector3.Zero)
                        + (i + 1 < path.Length ? DecorSolver.ChordNormal(path[i], path[i + 1]) : Vector3.Zero));
                    level[i] = Level(path[i] + normals[i] * Depth, up, Math.Min(plumb, 96));
                    if (top && level[i] == null && Canopy(path[i] + normals[i] * Depth)) level[i] = path[i].Z;
                }
                // A curve often runs on below the floor it stands on. The base belongs where the two meet.
                TrimLine? before = null;
                for (int i = 1; i < path.Length; i++)
                {
                    var (a, b) = (path[i - 1], path[i]);
                    bool contact = level[i - 1] != null && level[i] != null;
                    if (contact)
                    {
                        a.Z = level[i - 1]!.Value;
                        b.Z = level[i]!.Value;
                    }
                    var normal = DecorSolver.ChordNormal(path[i - 1], path[i]);
                    var mid = (a + b) * .5f + normal * 2 + up * 6;
                    // The curve of a plinth carries no base, just as the straight plinth beside it does not.
                    var tread = (a + b) * .5f + normal * Tread;
                    bool narrow = contact && !top && Enumerable.Range(0, 6).All(k => !fields.Occupied(tread + Vector3.UnitZ * (1.5f - 3 * k)));
                    var kind = top ? contact ? TrimEdge.Ceiling : TrimEdge.Coping : !contact ? TrimEdge.Underside : narrow ? TrimEdge.Ledge : TrimEdge.Floor;
                    float clear = Math.Min(plumb - Math.Abs(a.Z - path[0].Z), plumb - Math.Abs(b.Z - path[0].Z));
                    if (level[i - 1] != null != (level[i] != null) || fields.Occupied(mid) || clear < 20
                        || (!contact && (top ? Backed(mid - normal * 2 - up * 6, normal) : fields.Occupied(mid + normal * 2 - up * 12)))) { before = null; continue; }
                    var line = new TrimLine { Run = run, Normal = normal, A = a, B = b, Patch = patch, Chord = i - 1, Edge = kind, Shelf = narrow ? Depth : 0,
                        Plinth = kind == TrimEdge.Ledge ? Fall(tread + Vector3.UnitZ) : 0 };
                    line.Clear.Add((0, line.Length, more + Math.Max(clear, run.Height - Math.Abs(a.Z - path[0].Z)), more + Math.Max(clear, run.Height - Math.Abs(b.Z - path[0].Z))));
                    line.Prev = before;
                    if (before != null) before.Next = line;
                    before = line;
                    _lines.Add(line);
                }
            }
        }

        // Height of a ledge over the floor in front of it.
        private float Fall(Vector3 p) =>
            fields.TraceRay(p, -Vector3.UnitZ, Context, out float fall, out bool sky, out _) && !sky ? MathF.Round(Math.Max(0, fall - 1) * 4) / 4 : Context;

        // A slope leans out over the head of a wall and leaves a wedge of air between the two.
        private bool Canopy(Vector3 p)
        {
            for (float z = 2; z < Depth * 2.6f; z += 3)
                if (fields.SolidAt(p + Vector3.UnitZ * z) is { } s) return !s.IsSky && !s.IsRough;
            return false;
        }

        // Something built rises close behind the top of a wall, so that it ends in a ledge and not in a deck or in the open.
        private bool Backed(Vector3 p, Vector3 normal) =>
            fields.SolidAt(p - normal * Tread + Vector3.UnitZ * 8) is { IsNatural: false } || fields.SolidAt(p - normal * Depth + Vector3.UnitZ * 4) is { IsNatural: false };

        // Height at which a curve meets the floor in front of its foot, or the ceiling in front of its head.
        private float? Level(Vector3 p, Vector3 up, float reach)
        {
            if (fields.SolidAt(p - up * .5f) is null or { IsSky: true } or { IsRough: true }) return null;
            for (float t = .5f; t <= reach; t += 6)
            {
                if (fields.Occupied(p + up * t)) continue;
                if (t < 1) return p.Z;
                float solid = Math.Max(0, t - 6), open = t;
                while (open - solid > .01f)
                {
                    float mid = (solid + open) * .5f;
                    if (fields.SolidAt(p + up * mid) is { } s)
                    {
                        if (s.IsSky || s.IsRough) return null;
                        solid = mid;
                    }
                    else open = mid;
                }
                return MathF.Round((p.Z + up.Z * open) * 8) / 8;
            }
            return null;
        }

        // ---- Joints ---------------------------------------------------------------------------

        // A flat wall is often built on into the corner that a curve then rounds off. Its edge ends where the curve begins.
        private void Tangents()
        {
            var flat = _lines.Where(l => l.Patch == 0).GroupBy(l => (int)MathF.Round(l.A.Z)).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var curve in _lines.Where(l => l.Patch != 0))
                foreach (bool start in new[] { true, false })
                {
                    if ((start ? curve.Prev : curve.Next) != null) continue;
                    var p = start ? curve.A : curve.B;
                    var inward = start ? curve.Along : -curve.Along;
                    for (int z = (int)MathF.Round(p.Z) - 1; z <= (int)MathF.Round(p.Z) + 1; z++)
                    {
                        if (!flat.TryGetValue(z, out var level)) continue;
                        foreach (var l in level)
                        {
                            if (l.Head != curve.Head || l.Raking || Math.Abs(l.A.Z - p.Z) > .4f || Vector3.Dot(l.Normal, curve.Normal) < .9f
                                || Math.Abs(Vector3.Dot(p - l.A, l.Normal)) > .5f) continue;
                            float t = Vector3.Dot(p - l.A, l.Along), length = l.Length;
                            bool forward = Vector3.Dot(inward, l.Along) > 0;
                            if (t < 1 || t > length - 1 || (forward ? length - t : t) > 40 || (forward ? l.Next : l.Prev) != null) continue;
                            var part = forward ? l.Copy(l.A, l.A + l.Along * t) : l.Copy(l.A + l.Along * t, l.B);
                            (l.A, l.B) = (part.A, part.B);
                            l.Clear.Clear();
                            l.Clear.AddRange(part.Clear);
                        }
                    }
                }
        }

        private void Link()
        {
            var starts = new Dictionary<(int, int, int), List<TrimLine>>();
            static (int X, int Y, int Z) Key(Vector3 p) =>
                ((int)MathF.Floor(p.X / 4), (int)MathF.Floor(p.Y / 4), (int)MathF.Floor(p.Z / 4));
            foreach (var l in _lines)
            {
                if (l.Prev != null) continue;
                var key = Key(l.A);
                if (!starts.TryGetValue(key, out var at)) starts[key] = at = [];
                at.Add(l);
            }
            var pairs = new List<(float Cost, int Order, TrimLine Left, TrimLine Right, Vector3 Joint)>();
            foreach (var l in _lines)
            {
                if (l.Next != null) continue;
                var (x, y, z) = Key(l.B);
                for (int i = x - 1; i <= x + 1; i++)
                for (int j = y - 1; j <= y + 1; j++)
                for (int k = z - 1; k <= z + 1; k++)
                {
                    if (!starts.TryGetValue((i, j, k), out var at)) continue;
                    foreach (var r in at)
                    {
                        if (r.Head != l.Head || r == l || Math.Abs(r.A.Z - l.B.Z) > .4f) continue;
                        float gap = Vector2.Distance(new(r.A.X, r.A.Y), new(l.B.X, l.B.Y));
                        float dot = Vector3.Dot(r.Normal, l.Normal);
                        if (gap > 1.8f || dot < -.75f || !Meet(l, r, dot, out var joint)) continue;
                        pairs.Add((gap + (l.Edge == r.Edge ? 0 : .5f) + (l.Run.RoomId == r.Run.RoomId ? 0 : .1f), pairs.Count, l, r, joint));
                    }
                }
            }
            pairs.Sort(static (a, b) => a.Cost != b.Cost ? a.Cost.CompareTo(b.Cost) : a.Order.CompareTo(b.Order));
            foreach (var (_, _, left, right, joint) in pairs)
            {
                if (left.Next != null || right.Prev != null) continue;
                left.Next = right;
                right.Prev = left;
                if (left.Patch == 0) left.B = joint;
                if (right.Patch == 0) right.A = joint;
            }
            foreach (var l in _lines)
            {
                // A wall that carries on past an end has a jamb there, not a corner.
                bool Jamb(Vector3 p, Vector3 outward)
                {
                    var q = p + outward * 1.5f + Vector3.UnitZ * (l.Head ? 3 : -3);
                    return fields.Occupied(q - l.Normal) && !fields.Occupied(q + l.Normal);
                }
                if (l.Patch == 0 && l.Prev == null && l.Next == null)
                    l.Opening = Jamb(l.A, -l.Along) && Jamb(l.B, l.Along);
                l.StopA = Stop(l, l.A, -l.Along);
                l.StopB = Stop(l, l.B, l.Along);
                if (l.Edge != TrimEdge.Coping) continue;
                var open = (l.A + l.B) * .5f + l.Normal * 12 - Vector3.UnitZ;
                l.Drop = fields.TraceRay(open, -Vector3.UnitZ, 512, out float drop, out _, out _) ? drop + 1 : 512;
            }
        }

        // A bracket, a bolt or a thin post on a wall is an ornament of that wall. The edge runs on behind it.
        private void Bridge()
        {
            var gone = new HashSet<TrimLine>();
            foreach (var plane in _lines.Where(l => l.Patch == 0).GroupBy(l => (l.Run, l.Edge)))
            {
                if (plane.Count() < 2) continue;
                var right = Vector3.Cross(Vector3.UnitZ, plane.First().Normal);
                var list = plane.OrderBy(l => Vector3.Dot(l.A, right)).ToList();
                for (int i = 0; i < list.Count; i++)
                {
                    var l = list[i];
                    if (gone.Contains(l)) continue;
                    for (int j = i + 1; j < list.Count; j++)
                    {
                        var r = list[j];
                        if (l.Next != null) break;
                        if (r.Prev != null || gone.Contains(r)) continue;
                        float gap = Vector3.Dot(r.A - l.B, right);
                        if (gap > 26) break;
                        if (gap < .1f) continue;
                        float slope = (l.B.Z - l.A.Z) / Math.Max(.1f, Vector3.Dot(l.B - l.A, right)), next = (r.B.Z - r.A.Z) / Math.Max(.1f, Vector3.Dot(r.B - r.A, right));
                        if (Math.Abs(slope - next) > .02f || Math.Abs(r.A.Z - l.B.Z - slope * gap) > .5f) continue;
                        var mid = (l.B + r.A) * .5f + Vector3.UnitZ * (l.Head ? -4 : 4);
                        if (!fields.Occupied(mid - l.Normal)) continue;
                        float start = l.Length, clear = Math.Min(l.Clear[^1].ClearEnd, r.Clear[0].ClearStart);
                        l.Clear.Add((start, start + Vector3.Distance(l.B, r.A), clear, clear));
                        start += Vector3.Distance(l.B, r.A);
                        foreach (var c in r.Clear) l.Clear.Add((c.Start + start, c.End + start, c.ClearStart, c.ClearEnd));
                        l.B = r.B;
                        l.StopB = r.StopB;
                        l.Drop = Math.Min(l.Drop, r.Drop);
                        l.Opening = false;
                        l.Next = r.Next;
                        if (r.Next is { } after) after.Prev = l;
                        gone.Add(r);
                    }
                }
            }
            _lines.RemoveAll(gone.Contains);
        }

        // Behind one part of a ledge the wall may stand closer, or be thicker, than behind the rest. A coping that stops there and is
        // taken up again beyond it runs through.
        private bool Carry()
        {
            static bool Meets(TrimLine l, TrimLine r) => Math.Abs(l.B.Z - r.A.Z) < .4f && Vector3.DistanceSquared(l.B, r.A) < 1.8f * 1.8f && Vector3.Dot(l.Normal, r.Normal) > -.1f;
            var level = _setBack.Where(l => !l.Raking).ToList();
            bool any = false;
            // The front of a box against a wall overhangs it a little at either end, and that is no ledge.
            static bool Ledge(TrimLine l) => l.Edge == TrimEdge.Coping && !l.Raking && l.Length >= 16;
            foreach (var l in _lines.Where(l => l.Next == null && Ledge(l)).ToArray())
            {
                var between = new List<TrimLine>();
                var at = l;
                while (between.Count < 8 && level.Find(h => !between.Contains(h) && Meets(at, h)) is { } next) between.Add(at = next);
                if (between.Count == 0 || !_lines.Exists(r => r.Prev == null && Ledge(r) && Meets(at, r))) continue;
                _lines.AddRange(between);
                level.RemoveAll(between.Contains);
                any = true;
            }
            return any;
        }

        // A cornice that ends at a rounded corner goes round it when it is taken up again on the far side, even where the
        // curve itself runs on to another storey.
        private bool Turn()
        {
            var made = new List<TrimLine>();
            var gone = new HashSet<TrimLine>();
            foreach (var l in _lines.ToArray())
            {
                if (l.Next != null || l.Raking || gone.Contains(l)) continue;
                foreach (var (run, patch, foot, height) in _rounds)
                {
                    float up = l.B.Z - foot[0].Z;
                    if (l.Patch == patch) { Bridge(l, run, foot, height, up); break; }
                    if (l.Head ? up < 20 || up > height + 1 : up < -1 || up > height - 20) continue;
                    if (Vector2.Distance(new(foot[0].X, foot[0].Y), new(l.B.X, l.B.Y)) > 2) continue;
                    var to = foot[^1] with { Z = l.B.Z };
                    var r = _lines.FirstOrDefault(r => r.Prev == null && r != l && r.Head == l.Head && !r.Raking && Vector3.Distance(r.A, to) < 2);
                    if (r == null) continue;
                    var normals = Enumerable.Range(1, foot.Length - 1).Select(i => DecorSolver.ChordNormal(foot[i - 1], foot[i])).ToArray();
                    if (Vector3.Dot(normals[0], l.Normal) < .5f || Vector3.Dot(normals[^1], r.Normal) < .5f) continue;
                    // The curve may have an edge of its own at this height already.
                    if (_lines.Concat(made).Any(o => o.Patch == patch && o.Head == l.Head && Math.Abs(o.A.Z - l.B.Z) < 1)) continue;
                    bool free = true;
                    for (int i = 1; i < foot.Length && free; i++)
                    {
                        var mid = (foot[i - 1] + foot[i]) * .5f + normals[i - 1] * 4;
                        free = !fields.Occupied(mid with { Z = l.B.Z + (l.Head ? -6 : 6) }) && !fields.Occupied(mid with { Z = l.B.Z + (l.Head ? -16 : 16) });
                    }
                    if (!free) continue;
                    float clear = l.Head ? up : height - up;
                    TrimLine? before = null;
                    for (int i = 1; i < foot.Length; i++)
                    {
                        var line = new TrimLine { Run = run, Normal = normals[i - 1], A = foot[i - 1] with { Z = l.B.Z }, B = foot[i] with { Z = l.B.Z },
                            Patch = patch, Chord = i - 1, Edge = l.Edge, Plinth = l.Plinth, Shelf = l.Shelf };
                        if (line.Length < .5f) continue;
                        line.Clear.Add((0, line.Length, clear, clear));
                        line.Prev = before;
                        if (before != null) before.Next = line;
                        before = line;
                        made.Add(line);
                    }
                    break;
                }
            }
            _lines.RemoveAll(gone.Contains);
            _lines.AddRange(made);
            return made.Count > 0;

            // A light or a beam in the middle of a curve must not leave a crown in two halves that look at each other.
            void Bridge(TrimLine l, InterpretedSurfaceRun run, Vector3[] foot, float height, float up)
            {
                if (up < -1 || up > height + 1) return;
                var r = _lines.Where(r => r.Patch == l.Patch && r.Prev == null && r.Edge == l.Edge && r.Chord > l.Chord && Math.Abs(r.A.Z - l.B.Z) < 1).MinBy(r => r.Chord);
                if (r == null || r.Chord - l.Chord > foot.Length / 2 + 1) return;
                TrimLine? before = null;
                var gap = new List<TrimLine>();
                for (int c = l.Chord + 1; c < r.Chord && c + 1 < foot.Length; c++)
                {
                    Vector3 a = foot[c] with { Z = l.B.Z }, b = foot[c + 1] with { Z = l.B.Z };
                    var normal = DecorSolver.ChordNormal(foot[c], foot[c + 1]);
                    if (Vector3.Distance(a, b) < .5f) continue;
                    if (fields.Occupied((a + b) * .5f + normal * 4 + new Vector3(0, 0, l.Head ? -6 : 6))) return;
                    float clear = Math.Min(l.Clear[^1].ClearEnd, r.Clear[0].ClearStart);
                    var line = new TrimLine { Run = run, Normal = normal, A = a, B = b, Patch = l.Patch, Chord = c, Edge = l.Edge, Drop = l.Drop, Plinth = l.Plinth, Shelf = l.Shelf };
                    line.Clear.Add((0, line.Length, clear, clear));
                    line.Prev = before;
                    if (before != null) before.Next = line;
                    before = line;
                    gap.Add(line);
                }
                if (gap.Count == 0 || Vector3.Distance(gap[0].A, l.B) > 2 || Vector3.Distance(gap[^1].B, r.A) > 2) return;
                // A few chords may stand alone in the gap with an edge of another kind.
                gone.UnionWith(_lines.Where(o => o.Patch == l.Patch && o.Head == l.Head && o.Chord > l.Chord && o.Chord < r.Chord && Math.Abs(o.A.Z - l.B.Z) < 1));
                made.AddRange(gap);
            }
        }

        // Where a coping or a base stops short because the wall rises or drops beside it, it runs on over the rest of the
        // wall as a string course, provided the next corner is near. A moulding that ends at a corner looks finished.
        private bool Extend()
        {
            const float Reach = 96;
            bool any = false;
            foreach (var l in _lines)
            {
                if (l.Patch > 0 || l.Raking || l.Length < 16) continue;
                if (l.Next == null && l.StopB == TrimStop.Step && Rest(l, l.B, l.Along) is { } end)
                {
                    float from = l.Length, clear = Math.Min(l.Clear[^1].ClearEnd, 48);
                    l.B += l.Along * end;
                    l.Clear.Add((from, from + end, clear, clear));
                    any = true;
                }
                if (l.Prev == null && l.StopA == TrimStop.Step && Rest(l, l.A, -l.Along) is { } start)
                {
                    float clear = Math.Min(l.Clear[0].ClearStart, 48);
                    l.A -= l.Along * start;
                    for (int i = 0; i < l.Clear.Count; i++)
                    {
                        var c = l.Clear[i];
                        l.Clear[i] = (c.Start + start, c.End + start, c.ClearStart, c.ClearEnd);
                    }
                    l.Clear.Insert(0, (0, start, clear, clear));
                    any = true;
                }
            }
            return any;

            // Length of bare, flush wall beyond an end, or null when it is none, too long or already has an edge of its own there.
            float? Rest(TrimLine l, Vector3 p, Vector3 outward)
            {
                bool Flush(float t)
                {
                    foreach (float z in new[] { 2f, 11f, 20f })
                    {
                        var q = p + outward * t + Vector3.UnitZ * (l.Head ? -z : z);
                        if (!fields.Occupied(q - l.Normal) || fields.Occupied(q + l.Normal) || fields.Occupied(q + l.Normal * 5)) return false;
                    }
                    return true;
                }
                float t = 1;
                while (t < Reach && Flush(t)) t += 3;
                if (t >= Reach || t < 4) return null;
                float lo = t - 3, hi = t;
                while (hi - lo > .02f)
                {
                    float mid = (lo + hi) * .5f;
                    if (Flush(mid)) lo = mid;
                    else hi = mid;
                }
                lo = MathF.Round(lo * 8) / 8;
                foreach (var o in _lines)
                {
                    if (o == l || o.Head != l.Head || o.Run != l.Run && Vector3.Dot(o.Normal, l.Normal) < .999f) continue;
                    foreach (var q in new[] { o.A, o.B })
                    {
                        var d = q - p;
                        float along = Vector3.Dot(d, outward);
                        if (along > -2 && along < lo + 2 && Math.Abs(Vector3.Dot(d, l.Normal)) < 1 && Math.Abs(d.Z) < 40) return null;
                    }
                }
                return lo;
            }
        }

        private TrimStop Stop(TrimLine l, Vector3 p, Vector3 outward)
        {
            var q = p + outward * 1.5f + Vector3.UnitZ * (l.Head ? -4 : 4);
            return fields.Occupied(q + l.Normal * 3) ? TrimStop.Butt : fields.Occupied(q - l.Normal) ? TrimStop.Step : TrimStop.Free;
        }

        private static bool Meet(TrimLine l, TrimLine r, float dot, out Vector3 joint)
        {
            joint = (l.B + r.A) * .5f;
            if (dot > .9995f) return Math.Abs(Vector3.Dot(r.A - l.B, l.Normal)) < .3f;
            // Intersect the two wall planes, so a corner is exact whatever its angle.
            float cross = l.Normal.X * r.Normal.Y - l.Normal.Y * r.Normal.X;
            if (Math.Abs(cross) < .01f) return true;
            float d = Vector3.Dot(l.Normal, l.B with { Z = 0 }), e = Vector3.Dot(r.Normal, r.A with { Z = 0 });
            var corner = new Vector3((d * r.Normal.Y - e * l.Normal.Y) / cross, (e * l.Normal.X - d * r.Normal.X) / cross, joint.Z);
            if (Vector3.DistanceSquared(corner, joint) > 4) return false;
            joint = corner;
            return true;
        }
    }
}
