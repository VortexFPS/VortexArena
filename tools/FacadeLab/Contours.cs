namespace FacadeLab;

// Rebuild the visible vertical plane, not all brush windings behind it. A station
// is the entire backed cross section at one horizontal coordinate in that plane.
readonly record struct Station(float X, float Foot, float Head)
{
    public float Height => Head - Foot;
    public Station To(Station b, float x)
    {
        float t = (x - X) / (b.X - X);
        return new(x, Foot + (b.Foot - Foot) * t, Head + (b.Head - Head) * t);
    }
    public bool Meets(Station b) => Math.Abs(X - b.X) < .001f &&
        Math.Abs(Foot - b.Foot) < .02f && Math.Abs(Head - b.Head) < .02f;
}

sealed record Elevation(Wall Wall, List<Station> Nodes)
{
    public float Length => Nodes[^1].X - Nodes[0].X;
    public bool Inclined => Nodes.Zip(Nodes.Skip(1)).Any(t => Math.Abs(t.First.Foot - t.Second.Foot) >= 4);
}

static class Contours
{
    readonly record struct Cut(Station A, Station B);
    readonly record struct Triangle(Vector2 A, Vector2 B, Vector2 C)
    {
        public float Area => Math.Abs((B.X - A.X) * (C.Y - A.Y) - (B.Y - A.Y) * (C.X - A.X)) / 2;
        public Cut? Section(float l, float r)
        {
            float lo = float.PositiveInfinity, hi = float.NegativeInfinity, lo2 = lo, hi2 = hi;
            void Edge(Vector2 p, Vector2 q)
            {
                if (Math.Min(p.X,q.X) > l || Math.Max(p.X,q.X) < r) return;
                float slope = (q.Y - p.Y) / (q.X - p.X);
                float a = p.Y + slope * (l - p.X), b = p.Y + slope * (r - p.X);
                lo = Math.Min(lo, a);
                hi = Math.Max(hi, a);
                lo2 = Math.Min(lo2, b);
                hi2 = Math.Max(hi2, b);
            }
            Edge(A, B);
            Edge(B, C);
            Edge(C, A);
            return lo > hi ? null : new(new(l, lo, hi), new(r, lo2, hi2));
        }
    }

    static IEnumerable<Cut> Union(List<Triangle> triangles)
    {
        // The compiled triangulation supplies all breakpoints. A slit at either
        // end of a slab splits it. Never span a window using the wall's bounds.
        float[] xs = triangles.SelectMany(t => new[] { t.A.X, t.B.X, t.C.X }).Distinct().Order().ToArray();
        for (int i = 1; i < xs.Length; i++)
        {
            Cut? run = null;
            foreach (var c in triangles.Select(t => t.Section(xs[i - 1], xs[i]))
                .OfType<Cut>().OrderBy(c => c.A.Foot + c.B.Foot))
            {
                if (run is Cut p)
                {
                    if (c.A.Foot <= p.A.Head + .002f && c.B.Foot <= p.B.Head + .002f)
                    {
                        run = new(p.A with { Head = Math.Max(p.A.Head, c.A.Head) },
                                  p.B with { Head = Math.Max(p.B.Head, c.B.Head) });
                        continue;
                    }
                    yield return p;
                }
                run = c;
            }
            if (run.HasValue) yield return run.Value;
        }
    }

    public static List<Elevation> Read(BspData bsp, DecorMapInventory inventory, HashSet<int> replaced, HashSet<int> risers,
        Dictionary<(Wall Plane, float X), Vector3>? anchors = null)
    {
        var planes = new Dictionary<Wall, List<int>>();
        foreach (var face in inventory.Faces.Where(f => f.Model == 0 && f.Role == "Wall"))
        {
            if (risers.Contains(face.Index)) continue;
            var f = bsp.Faces[face.Index];
            var a = bsp.Vertices[f.FirstVertex];
            var n = a.Normal;
            if (Math.Abs(n.Z) > .00001f || n.LengthSquared() < .95f) continue;
            n = Vector3.Normalize(n);
            var plane = new Wall((int)MathF.Round(n.X * 65536), (int)MathF.Round(n.Y * 65536),
                (int)MathF.Round(Vector3.Dot(n, a.Position) * 16));
            if (!planes.TryGetValue(plane, out var list)) planes[plane] = list = [];
            list.Add(face.Index);
        }

        var result = new List<Elevation>();
        foreach (var (plane, faces) in planes)
        {
            var triangles = new List<Triangle>();
            bool valid = true;
            foreach (int id in faces)
            {
                var f = bsp.Faces[id];
                Vector2 P(int i)
                {
                    var p = bsp.Vertices[f.FirstVertex + bsp.Triangles[f.FirstIndex + i]].Position;
                    if (Math.Abs(Vector3.Dot(p, plane.N) - plane.D / 16f) > (anchors == null ? .08f : .13f)) valid = false;
                    float x = MathF.Round(Vector3.Dot(p, plane.U) * 128) / 128;
                    // Quantized coordinates identify the vertical line. Restore
                    // the actual source vertex when constructing a corner.
                    if (anchors != null)
                    {
                        var xy = p with { Z = 0 };
                        if (anchors.TryGetValue((plane, x), out var old) &&
                            Vector3.DistanceSquared(old, xy) > .0001f) valid = false;
                        else anchors.TryAdd((plane,x),xy);
                    }
                    return new(x, p.Z);
                }
                for (int j = 0; j < f.IndexCount; j += 3)
                    triangles.Add(new(P(j), P(j + 1), P(j + 2)));
            }
            if (!valid || triangles.Count == 0) continue;
            var cuts = Union(triangles).ToList();
            double area = triangles.Sum(t => (double)t.Area);
            double covered = cuts.Sum(c => (c.B.X - c.A.X) * (c.A.Height + c.B.Height) * .5);
            if (Math.Abs(area - covered) > Math.Max(.01, area * .00001)) continue;
            var runs = new List<Elevation>();
            foreach (var c in cuts)
            {
                var match = runs.FindLast(e => e.Nodes[^1].Meets(c.A));
                if (match == null) runs.Add(new(plane, [c.A, c.B]));
                else
                {
                    var path = match.Nodes;
                    // Dissolve compiler cuts on straight edges, retain changes in
                    // pitch, even if only the ceiling or only the floor turns.
                    if (path[^2].To(c.B, c.A.X).Meets(c.A)) path.RemoveAt(path.Count - 1);
                    path.Add(c.B);
                }
            }
            float minWidth = anchors == null ? 72 : 12;
            float minHeight = anchors == null ? 72 : 36;
            if (!runs.Any(e => e.Length >= minWidth && e.Nodes.Any(p => p.Height >= minHeight))) continue;
            replaced.UnionWith(faces);
            result.AddRange(runs);
        }
        return result;
    }

    public static void Test()
    {
        // Two walls above and below a through-opening. AABB reconstruction would seal it.
        var cuts = Union([new(new(0,0),new(128,0),new(0,8)), new(new(128,0),new(128,8),new(0,8)),
            new(new(0,80),new(128,80),new(0,100)), new(new(128,80),new(128,100),new(0,100))]).ToList();
        Checks.Require(cuts.Count == 2 && cuts[0].B.Head == 8 && cuts[1].A.Foot == 80, "lost opening");

        bool Front(float x, float width, float z) => FlightFit.IsFront(-Vector3.UnitX, new(0,0,128),
            new(16,160,128), new(x,0,0), new(x,width,z));
        Checks.Require(Front(16,160,128) && !Front(0,160,128) && !Front(16,180,128) &&
            !Front(16,160,120), "riser reservation must fit tread nose exactly");
        var wall = new Wall(65536, 0, 0);
        var run = new Elevation(wall, [new(0,0,160), new(160,0,160)]);
        var flight = new FlightFit(Vector3.UnitY, 16, 144, 0, 64, 8, 120);
        var fitted = flight.Fit(run);
        Checks.Require(fitted is not null && fitted.Nodes.SequenceEqual(
            [new Station(0,0,160), new(16,0,160), new(144,64,160), new(160,64,160)]),
            "stringer must join two level ends");
        Checks.Require((flight with { Left = 40 }).Fit(run) == null &&
                       (flight with { Top = 120 }).Fit(run) == null &&
                       (flight with { Up = Vector3.UnitX }).Fit(run) == null,
            "detached, low clearance or perpendicular flight must not steer the trim");
    }
}
