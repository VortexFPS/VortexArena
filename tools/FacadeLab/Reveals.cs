namespace FacadeLab;

// All sections start and end on the collision plane. Between them the skin
// folds into solid material. Negative depth is a recess, never a new ledge.
sealed class Reveals(TraceService world, bool hand)
{
    static readonly Vector4 Stone = new(.72f,.68f,.59f,0);
    static readonly Vector4 Cap = new(.83f,.78f,.67f,0);
    static readonly Vector4 Ash = new(.48f,.50f,.48f,0);
    static readonly Vector4 Blue = new(.16f,.32f,.36f,0);
    static readonly Vector4 Edge = new(.25f,.34f,.37f,0);
    static readonly Vector4 Dark = new(.12f,.16f,.18f,0);
    static readonly Vector4 Brass = new(.82f,.51f,.23f,0);
    static readonly Vector4 Glow = new(1,.77f,.45f,.83f);
    static readonly Vector4 White = new(.84f,.97f,1,.82f);

    public int Runs, Slopes, Flat, Thin;
    public readonly List<object> Paths = [];
    public readonly DecorMeshData Mesh = new();
    public int StairSides, Fitted;

    // Only the manual reference uses map coordinates. The east wall continues
    // beyond the last tread, the west wall ends at a return to the left.
    static bool Stair(Elevation e) => Math.Abs(e.Wall.X) == 65536 &&
        (e.Wall.D == 832 * 16 || e.Wall.D == -1024 * 16) &&
        e.Nodes.Any(p => Math.Abs(p.X) == 384 && p.Foot == 64) &&
        e.Nodes.Any(p => Math.Abs(p.X) == 256 && p.Foot == 128);

    public void Build(List<Elevation> runs, List<FlightFit> flights, bool checkStair)
    {
        foreach (var original in runs)
        {
            var fits = flights.Select(f => f.Fit(original)).OfType<Elevation>().ToList();
            var e = fits.Count == 1 ? fits[0] : original;
            if (e != original)
            {
                float floor = original.Nodes[0].Foot;
                foreach (var (a,b) in e.Nodes.Zip(e.Nodes.Skip(1)))
                    Quad(e.Wall.Point(a.X,floor), e.Wall.Point(b.X,floor),
                        e.Wall.Point(b.X,b.Foot), e.Wall.Point(a.X,a.Foot), Edge);
                Fitted++;
            }
            bool reference = checkStair && Stair(e);
            if (e.Length < 72 || e.Nodes.Min(s => s.Height) < 68)
            {
                foreach (var (a,b) in e.Nodes.Zip(e.Nodes.Skip(1)))
                    Quad(e.Wall.Point(a.X,a.Foot), e.Wall.Point(b.X,b.Foot),
                        e.Wall.Point(b.X,b.Head), e.Wall.Point(a.X,a.Head),
                        Math.Max(a.Height,b.Height) <= 24 ? Edge : Ash);
                Flat++;
                continue;
            }

            bool custom = hand && reference;
            float depth = Backing(e, custom ? 10 : 8);
            if (depth < 4) Thin++;
            var joints = new SortedSet<float>(e.Nodes.Select(s => s.X));
            float start = e.Nodes[0].X, end = e.Nodes[^1].X;
            var piers = new List<float> { start, end };
            if (custom)
            {
                // Intentionally offset the two buttresses from the climb.
                piers.Add(e.Wall.X > 0 ? 414 : -414);
                if (e.Wall.X < 0) piers.Add(-217);
            }
            else
            {
                // Put structural joints on the landings. Avoid a repeated post
                // half-way up a short incline, and avoid slivers at the ends.
                foreach (var (a,b) in e.Nodes.Zip(e.Nodes.Skip(1)))
                {
                    if (Math.Abs(b.Foot - a.Foot) < 24 || b.X - a.X < 42) continue;
                    foreach (float p in new[] { a.X - 18, b.X + 18 })
                        if (piers.All(x => Math.Abs(p - x) >= 42)) piers.Add(p);
                }
                piers.Sort();
                foreach (var (a,b) in piers.Zip(piers.Skip(1)).ToArray())
                {
                    int n = Math.Clamp((int)Math.Round((b - a) / 196), 1, 48);
                    for (int j = 1; j < n; j++) piers.Add(a + (b - a) * j / n);
                }
            }
            piers.Sort();
            var lamps = new List<float>();
            void Mark(float x) { if (x > start && x < end) joints.Add(x); }
            foreach (var p in piers)
                foreach (float w in new[] { 4f, 6, 8, 15, 16, 31 }) { Mark(p - w); Mark(p + w); }
            foreach (var (a,b) in piers.Zip(piers.Skip(1)))
            {
                if (b - a < 80) continue;
                var mid = (a + b) * .5f;
                lamps.Add(mid);
                Mark(mid - 11);
                Mark(mid + 11);
            }
            float Distance(float x) => piers.Min(p => Math.Abs(x - p));
            var path = new List<Station>();
            int segment = 1;
            foreach (float x in joints)
            {
                while (x > e.Nodes[segment].X) segment++;
                path.Add(e.Nodes[segment - 1].To(e.Nodes[segment], x));
            }

            // Each ring is constructed once, including at both slope changes.
            // Adjacent faces use those exact points. Course widths are vertical.
            var sections = path.Select(s => Profile(e.Wall, s, Distance(s.X), depth, custom)).ToArray();
            bool merge = !e.Inclined;
            var starts = new int[sections[0].Length];
            var previous = new Vector4[starts.Length];
            for (int i = 1; i < sections.Length; i++)
            {
                float mid = (path[i - 1].X + path[i].X) * .5f;
                float d = Distance(mid);
                float lamp = lamps.Count == 0 ? 999 : lamps.Min(p => Math.Abs(mid - p));
                var l = sections[i - 1];
                var r = sections[i];
                for (int k = 1; k < l.Length; k++)
                {
                    var tint = l[k].Tint;
                    if (k == 4 && lamp < 11) tint = Glow;
                    if (k == 16 && lamp < 11) tint = White;
                    if (k is >= 10 and <= 13)
                    {
                        if (d <= 4) tint = Blue;
                        else if (d <= 6) tint = Brass;
                        else if (d <= 8) tint = Dark;
                        else if (d <= 15) tint = Cap;
                        else if (d <= 16) tint = Ash;
                    }
                    // A joint through the field need not subdivide a straight
                    // moulding. Preserve the curved returns and both landings.
                    int j = starts[k];
                    var first = sections[j];
                    bool straight = merge && (k is < 9 or > 14) && previous[k] == tint;
                    if (straight)
                    {
                        float t = (path[i - 1].X - path[j].X) / (path[i].X - path[j].X);
                        for (int row = k - 1; row <= k; row++)
                            if (Vector3.DistanceSquared(Vector3.Lerp(first[row].P, r[row].P, t),
                                l[row].P) > .000001f) straight = false;
                    }
                    if (!straight && j < i - 1)
                    {
                        Quad(first[k-1].P, l[k-1].P, l[k].P, first[k].P, previous[k]);
                        starts[k] = i - 1;
                        first = l;
                    }
                    previous[k] = tint;
                    if (i == sections.Length - 1)
                        Quad(first[k-1].P, r[k-1].P, r[k].P, first[k].P, tint);
                }
            }
            Runs++;
            if (e.Inclined) Slopes++;
            if (reference)
            {
                var foot = path.Where(s => Math.Abs(s.X) is >= 256 and <= 384).ToList();
                Checks.Require(foot.Count >= 2 && foot.All(p => Math.Abs(p.Foot - (256 - Math.Abs(p.X) / 2)) < .01f),
                    "profile does not touch both landing levels");
                Checks.Require(depth >= 4, "insufficient backing at reference stairs");
                StairSides++;
            }
            if (reference || e.Inclined) Paths.Add(new { e.Wall.X, e.Wall.Y, e.Wall.D,
                e.Nodes, depth, piers, reference, custom });
        }
        Mesh.RecalculateBounds();
        Checks.Require(Mesh.ValidateGeometry(out var error), "wall geometry " + error);
        if (checkStair) Checks.Require(StairSides == 2, $"expected two continuous stair profiles, found {StairSides}");
    }

    internal float Backing(Elevation e, float desired)
    {
        // Reduce the whole run together. A hollow or uncertain substrate gets
        // a flush colour treatment instead of cutting through to the next room.
        foreach (float depth in new[] { desired, 4f, 1f })
        {
            bool solid = true;
            foreach (var (a,b) in e.Nodes.Zip(e.Nodes.Skip(1)))
            {
                int n = Math.Max(1, (int)Math.Ceiling((b.X - a.X) / 24));
                for (int i = 0; i < n && solid; i++)
                {
                    var s = a.To(b, a.X + (b.X - a.X) * ((i + .5f) / n));
                    int m = (int)Math.Ceiling(s.Height / 24);
                    for (int j = 0; j <= m; j++)
                    {
                        float z = s.Foot + 4 + (s.Height - 8) * j / m;
                        var p = e.Wall.Point(s.X, z, -depth - .5f);
                        if ((world.PointContents(p) & SuperContents.Solid) == 0) { solid = false; break; }
                    }
                }
                if (!solid) break;
            }
            if (solid) return depth;
        }
        return 0;
    }

    readonly record struct Course(Vector3 P, Vector4 Tint);

    static Course[] Profile(Wall wall, Station s, float distance, float depth, bool custom)
    {
        float b = s.Foot, t = s.Head;
        float end = Math.Clamp(distance / 4, 0, 1);
        float rib = Math.Clamp((distance - 8) / 7, 0, 1);
        float field = .1f * end + .9f * rib;
        // Splayed shoulders tie the pier to the lintel and toe. Leave the
        // central register uninterrupted even in a short passage.
        float splay = Math.Clamp((31 - distance) / 16, 0, 1) * Math.Clamp((s.Height - 70) / 2, 0, 15);
        Course At(float z, float recess, Vector4 tint) => new(wall.Point(s.X, z, -depth * recess * end), tint);
        // Bottom boot, amber nosing, shadow gap, raked stone return, quiet field,
        // deep cooling reveal and cantilevered lintel. The ceiling stays level.
        return [
            At(b,0,Dark), At(b+1,.18f,Dark), At(b+4,.18f,Edge),
            At(b+5,0,Brass), At(b+7,0,Brass), At(b+8,.3f,Dark),
            At(b+13,.3f,Blue), At(b+15,0,Edge), At(b+17,0,Cap),
            At(b+21+splay*.55f,field*.82f,Ash), At(b+23+splay*.55f,field,Stone),
            At(b+32+splay*.55f,field,Stone), At(t-30-splay,field,Stone),
            At(t-25-splay,field*.76f,Cap), At(t-23,.83f,Dark), At(t-17,.83f,Blue),
            At(t-15,.81f,custom ? Brass : Edge), At(t-13,.14f,Dark),
            At(t-6,.14f,Edge), At(t-4,0,Brass), At(t,0,Blue)
        ];
    }

    void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector4 tint)
    {
        void Triangle(Vector3 i, Vector3 j, Vector3 k)
        {
            var n = Vector3.Cross(j - i, k - i);
            if (n.LengthSquared() < 1e-11f) return;
            n = Vector3.Normalize(n);
            int first = Mesh.VertexCount;
            foreach (var p in new[] { i, k, j })
            {
                Mesh.Indices.Add(Mesh.VertexCount);
                Mesh.Vertices.Add(p);
                Mesh.Normals.Add(n);
                Mesh.Colors.Add(tint);
                Mesh.Uvs.Add(new(p.X + p.Y, p.Z));
            }
            Checks.Require(n.LengthSquared() > .9f && first + 3 == Mesh.VertexCount, "invalid sweep");
        }
        Triangle(a,b,c);
        Triangle(a,c,d);
    }
}
