namespace FacadeLab;

// Material-independent construction. The two strips share a flush perimeter
// with the field, so a height mismatch never needs a box over the opening.
sealed class Casing(JoinPlan plan, string style)
{
    readonly record struct Point(Vector3 P, Vector4 Tint);
    readonly record struct Moulding(float Height, float Depth, Vector4 Tint);

    static Vector4 Paint(int rgb, float emission = 0) =>
        new((rgb >> 16) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, emission);

    readonly bool ash = style == "basalt", ceramic = style == "porcelain";
    readonly Vector4 wall = Paint(style switch { "basalt" => 0x898681, "porcelain" => 0xc1d0d3, _ => 0xb8ae98 });
    readonly Vector4 inset = Paint(style switch { "basalt" => 0x48454a, "porcelain" => 0x8096aa, _ => 0x756f62 });
    readonly Vector4 frame = Paint(style switch { "basalt" => 0x393841, "porcelain" => 0x24437e, _ => 0x224951 });
    readonly Vector4 highlight = Paint(style switch { "basalt" => 0xb49e87, "porcelain" => 0xd6e2e7, _ => 0xd2c6ac });
    readonly Vector4 metal = Paint(style switch { "basalt" => 0xcb7140, "porcelain" => 0x3264ab, _ => 0xc28a4c });
    readonly Vector4 light = Paint(style switch { "basalt" => 0xff6724, "porcelain" => 0x69e3ff, _ => 0xffdeab }, .78f);
    static readonly Vector4 Gap = Paint(0x1a242d);
    readonly Dictionary<JoinPlan.Joint, Point[]> connected = [];
    public int Checked, Caps, Edges;
    public readonly DecorMeshData Mesh = new();

    Moulding[] Band(bool upper)
    {
        if (ash)
            return [new(0,0,Gap), new(3,0,inset), new(5,1.6f,Gap), new(6,1.6f,metal),
                new(7,.25f,metal), new(12,.25f,frame), new(14,1.4f,inset), new(16,0,highlight)];
        if (ceramic)
            return [new(0,0,Gap), new(1.5f,1,frame), new(4,1.5f,frame), new(5.5f,1.5f,metal),
                new(7,1.2f,frame), new(10,.32f,frame), new(11,0,metal), new(16,0,highlight)];
        return [new(0,0,Gap), new(2,.7f,Gap), new(4,0,frame), new(6,0,metal),
            new(7,1.6f,Gap), new(12,1.6f,frame), new(14,0,inset), new(16,0,upper ? metal : highlight)];
    }

    public void Build()
    {
        var lo = Band(false);
        var hi = Band(true);
        foreach (var span in plan.Spans)
        {
            var run = span.Run;
            var nodes = run.Nodes;
            var first = nodes[0];
            var last = nodes[^1];
            if (span.Fitted)
            {
                var original = span.Original.Nodes;
                int i = 1;
                foreach (var (a,b) in nodes.Zip(nodes.Skip(1)))
                {
                    while (b.X > original[i].X) i++;
                    var u = original[i-1];
                    var v = original[i];
                    float Bottom(float x) => x == u.X ? u.Foot : x == v.X ? v.Foot : u.To(v,x).Foot;
                    Quad(At(a.X,Bottom(a.X)), At(b.X,Bottom(b.X)), At(b.X,b.Foot), At(a.X,a.Foot), inset);
                }
            }
            if (!span.Start.Active)
            {
                foreach (var (a,b) in nodes.Zip(nodes.Skip(1)))
                    Quad(At(a.X,a.Foot), At(b.X,b.Foot), At(b.X,b.Head), At(a.X,a.Head),
                        Math.Max(a.Height,b.Height) <= 24 ? inset : wall);
                continue;
            }
            // There is one structural rhythm along a run. Landings break the
            // rhythm, never an arbitrary compiler seam in the middle of a bay.
            bool narrow = run.Length < 48;
            var supports = new List<float> { first.X, last.X };
            foreach (var (a,b) in nodes.Zip(nodes.Skip(1)))
            {
                if (Math.Abs(a.Foot-b.Foot) < 24 || b.X-a.X < 42) continue;
                foreach (float x in new[] { a.X-18, b.X+18 })
                    if (x > first.X && x < last.X && supports.All(s => Math.Abs(x-s) >= 52)) supports.Add(x);
            }
            supports.Sort();
            float pitch = ash ? 156 : ceramic ? 240 : 196;
            foreach (var (a,b) in supports.Zip(supports.Skip(1)).ToArray())
            {
                int count = Math.Clamp((int)Math.Round((b-a) / pitch), 1, 48);
                for (int j = 1; j < count; j++) supports.Add(a + (b-a)*j/count);
            }
            supports.Sort();
            var joints = new SortedSet<float>(nodes.Select(s => s.X));
            var lights = new List<float>();
            void Mark(float x)
            {
                if (x > first.X && x < last.X && joints.GetViewBetween(x-.002f,x+.002f).Count == 0)
                    joints.Add(x);
            }
            foreach (float p in supports)
            {
                if (narrow) continue;
                Mark(p);
                foreach (float w in new[] { 4f, 7, 13, 25 }) { Mark(p-w); Mark(p+w); }
            }
            foreach (var (a,b) in supports.Zip(supports.Skip(1)))
            {
                if (b-a < 90) continue;
                float x = (a+b)*.5f;
                lights.Add(x);
                Mark(x-10);
                Mark(x+10);
            }
            foreach (var (a,b) in nodes.Zip(nodes.Skip(1)))
            {
                // Retain section changes when a flight runs into the soffit.
                foreach (float h in new[] { 16f, 32, 64 })
                    if (Math.Min(a.Height,b.Height) < h && Math.Max(a.Height,b.Height) > h)
                        Mark(a.X+(b.X-a.X)*(h-a.Height)/(b.Height-a.Height));
            }

            Vector3 At(float x, float z)
            {
                if (plan.Anchors.TryGetValue((run.Wall,x),out var v)) return v with { Z = z };
                float t = (x-first.X) / run.Length;
                return Vector3.Lerp(span.Start.XY,span.Finish.XY,t) with { Z = z };
            }

            float Near(float x) => supports.Min(p => Math.Abs(p-x));
            int segment = 1;
            Point[]? prev = null;
            float prevX = first.X;
            foreach (float x in joints)
            {
                while (x > nodes[segment].X) segment++;
                var a = nodes[segment-1];
                var b = nodes[segment];
                var s = x == a.X ? a : x == b.X ? b : a.To(b,x);
                var end = x == first.X ? span.Start : x == last.X ? span.Finish : null;
                float h = Math.Max(0,s.Height);
                float toe = Math.Min(16,h);
                float crown = Math.Min(16,h-toe);
                float d = Near(x);
                Vector3 origin = At(x,0);
                float depth = Math.Min(span.Depth, ash ? 7 : ceramic ? 5 : 8);
                var ring = new List<Point>(24);
                void Strip(Moulding[] profile, bool top, float size)
                {
                    var link = top ? end?.Upper : end?.Lower;
                    if (end != null && link == null && size > 0) Caps++;
                    float scale = size/16;
                    var points = new Point[profile.Length];
                    for (int j = 0; j < points.Length; j++)
                    {
                        var row = profile[j];
                        float z = top ? s.Head-row.Height*scale : s.Foot+row.Height*scale;
                        float offset = row.Depth * scale;
                        var p = link != null ? link.Offset(offset) :
                            origin - run.Wall.N * (end != null ? 0 : Math.Min(offset,depth));
                        points[j] = new(p with { Z = z },row.Tint);
                    }
                    if (link != null)
                    {
                        if (connected.Remove(link,out var other))
                        {
                            Checks.Require(points.SequenceEqual(other), "split strip at shared corner");
                            Checked++;
                        }
                        else connected.Add(link,points);
                    }
                    if (!top) ring.AddRange(points);
                    else
                    {
                        ring.Add(new(points[^1].P,inset));
                        for (int j = points.Length-2; j >= 0; j--)
                            ring.Add(new(points[j].P,points[j+1].Tint));
                    }
                }
                Strip(lo,false,toe);
                float middle = h-toe-crown;
                float q = Math.Clamp((d-7)/6,0,1);
                float recess = depth * q * Math.Clamp(middle/28,0,1);
                float shoulder = Math.Clamp((25-d)/12,0,1);
                float cut = Math.Min(middle * .19f, ceramic ? 8 + 11*shoulder : ash ? 6 : 5+12*shoulder);
                float low = s.Foot+toe, high = s.Head-crown;
                void Field(float z, float amount, Vector4 color)
                {
                    var v = origin - run.Wall.N * (amount * recess);
                    ring.Add(new(v with { Z = z },color));
                }
                Field(low+cut*.65f,.77f,inset);
                Field(low+cut,1,highlight);
                // Broad fields and a low contrast change of plane keep the
                // player-height band free of bright motifs.
                Field(low+middle*.34f,ash ? .84f : 1,wall);
                Field(high-cut,1,wall);
                Field(high-cut*.55f,ceramic ? .48f : .8f,highlight);
                Strip(hi,true,crown);

                var current = ring.ToArray();
                if (prev != null)
                {
                    float mid = (prevX+x)*.5f;
                    float space = Near(mid);
                    bool lamp = lights.Any(c => Math.Abs(mid-c) < 10);
                    for (int k = 1; k < current.Length; k++)
                    {
                        Vector4 tint = current[k].Tint;
                        if (k >= lo.Length && k <= current.Length-hi.Length)
                        {
                            if (narrow) tint = inset;
                            else if (space <= 4) tint = frame;
                            else if (space <= 7) tint = ash ? metal : inset;
                            else if (space <= 13) tint = highlight;
                        }
                        else if (lamp && (k == 3 || k == current.Length-3)) tint = light;
                        int start = Mesh.Indices.Count;
                        Quad(prev[k-1].P,current[k-1].P,current[k].P,prev[k].P,tint);
                        // Check the emitted triangles too. A matching pair of planned
                        // profiles could still lose a triangle to a degenerate quad.
                        bool Linked(JoinPlan.End e) => (k < lo.Length && e.Lower != null) ||
                            (k > current.Length-hi.Length && e.Upper != null);
                        if (prevX == first.X && Linked(span.Start))
                            CheckEdge(start,prev[k-1].P,prev[k].P);
                        if (end != null && Linked(span.Finish))
                            CheckEdge(start,current[k].P,current[k-1].P);
                    }
                }
                prevX = x;
                prev = current;
            }
        }
        Checks.Require(connected.Count == 0 && Checked == plan.Joints.Count, "unpaired trim");
        Checks.Require(Edges == Checked * 2 * (lo.Length-1), "missing trim edges");
        Mesh.RecalculateBounds();
        Checks.Require(Mesh.ValidateGeometry(out var reason), "casing " + reason);
    }

    void CheckEdge(int start, Vector3 a, Vector3 b)
    {
        for (int i = start; i < Mesh.Indices.Count; i += 3)
        for (int k = 0; k < 3; k++)
        {
            if (Mesh.Vertices[Mesh.Indices[i+k]] != a || Mesh.Vertices[Mesh.Indices[i+(k+1)%3]] != b)
                continue;
            Edges++;
            return;
        }
        throw new InvalidDataException($"missing directed trim edge {a} to {b}");
    }

    void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector4 tint)
    {
        void Triangle(Vector3 p, Vector3 q, Vector3 r)
        {
            var n = Vector3.Cross(q-p,r-p);
            if (n.LengthSquared() < 1e-11f) return;
            n = Vector3.Normalize(n);
            void Vertex(Vector3 v)
            {
                Mesh.Indices.Add(Mesh.VertexCount);
                Mesh.Vertices.Add(v);
                Mesh.Normals.Add(n);
                Mesh.Colors.Add(tint);
                Mesh.Uvs.Add(new(v.X+v.Y,v.Z));
            }
            Vertex(p);
            Vertex(r);
            Vertex(q);
        }
        Triangle(a,b,c);
        Triangle(a,c,d);
    }
}
