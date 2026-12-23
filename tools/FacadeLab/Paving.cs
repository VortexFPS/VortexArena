using Face = VortexArena.Decor.DecorMapInventory.Face;

namespace FacadeLab;

// Render-only relief over static, flat, visible triangle footprints. A stone has
// a single world-space joint pattern even where the compiler split the floor.
static class Paving
{
    public static DecorMeshData Build(BspData bsp, DecorMapInventory inventory, bool stone,
        Probes probes, HashSet<int> limited, IReadOnlyList<DecorSolvedPiece>? bands = null, string finish = "tide")
    {
        var mesh = new DecorMeshData { MaterialName = "lab/paving" };
        var floors = inventory.Faces.Where(f => f.Model == 0 && f.Role == "Floor" &&
            f.Geometry == BspFaceType.Flat && f.Max.Z - f.Min.Z < .001f).ToArray();
        var steps = Flights(floors);
        foreach (var face in floors)
        {
            string mat = face.Material.ToLowerInvariant();
            bool tread = steps.TryGetValue(face.Index, out Vector3 uphill);
            if (mat.Contains("light") || mat.Contains("grate") || mat.Contains("glass") ||
                mat.Contains("decal") || mat.Contains("warn") || mat.Contains("wrn") ||
                mat.Contains("jump") || mat.Contains("trigger") || mat.Contains("lava")) continue;
            var size = face.Max - face.Min;
            if (!tread && (mat.Contains("trim") || Math.Min(size.X, size.Y) < 12)) continue;
            bool masonry = stone || mat.Contains("stone") || mat.Contains("brick") || mat.Contains("marble");
            var f = bsp.Faces[face.Index];
            Vector3 P(int i) => bsp.Vertices[f.FirstVertex + bsp.Triangles[f.FirstIndex + i]].Position;
            float clearance = Clearance(face, probes);
            if (clearance < .82f) limited.Add(face.Index);
            if (clearance < .18f) continue;
            var frame = new Frame(mesh, face, masonry, uphill, clearance, finish);
            for (int i = 0; i < f.IndexCount; i += 3)
                frame.Cover(P(i), P(i + 1), P(i + 2), bands);
        }
        mesh.RecalculateBounds();
        return mesh;
    }

    // A ledge can be level with a distant eye even when the floor under
    // that eye is far below it. Bound the whole face, including cut edges.
    static float Clearance(Face face, Probes probes)
    {
        float budget = .82f;
        foreach (var (p,d) in probes.Rays)
        {
            float gap = p.Z - face.Max.Z;
            if (gap < 0 || gap > budget + .15f) continue;
            float lo = 0, hi = 1;
            bool Crosses(float x, float delta, float a, float b)
            {
                if (Math.Abs(delta) < 1e-6f) return x >= a && x <= b;
                float l = (a - x) / delta, r = (b - x) / delta;
                lo = Math.Max(lo, Math.Min(l,r));
                hi = Math.Min(hi, Math.Max(l,r));
                return lo <= hi;
            }
            if (Crosses(p.X, d.X, face.Min.X - 1, face.Max.X + 1) &&
                Crosses(p.Y, d.Y, face.Min.Y - 1, face.Max.Y + 1))
                budget = Math.Min(budget, gap - .15f);
        }
        return budget;
    }

    // Do not mistake a single platform lip for a stair. Confirm a centre
    // tread against both neighbours, then give all three the same orientation.
    public static Dictionary<int, Vector3> Flights(Face[] floors)
    {
        static bool Narrow(Face face)
        {
            var d = face.Max - face.Min;
            return Math.Min(d.X, d.Y) is >= 8 and <= 40 && Math.Max(d.X, d.Y) >= 48;
        }
        static Vector3 Center(Face f) => (f.Min + f.Max) * .5f;
        var candidates = Array.FindAll(floors, Narrow);
        var steps = new Dictionary<int, Vector3>();
        foreach (var middle in candidates)
        {
            var size = middle.Max - middle.Min;
            var axis = size.X < size.Y ? Vector3.UnitX : Vector3.UnitY;
            foreach (var lower in candidates)
            {
                var d = Center(middle) - Center(lower);
                if (d.Z is < 4 or > 20 || Math.Abs(Vector3.Dot(d, axis)) is < 8 or > 40 ||
                    Vector3.DistanceSquared(lower.Max - lower.Min, size) > .1f ||
                    Math.Abs(Vector3.Dot(d, Vector3.Cross(axis, Vector3.UnitZ))) > .2f) continue;
                var upper = Array.Find(candidates, c => Vector3.DistanceSquared(Center(c), Center(middle) + d) < .1f
                    && Vector3.DistanceSquared(c.Max - c.Min, size) < .1f);
                if (upper == null) continue;
                var up = axis * Math.Sign(Vector3.Dot(d, axis));
                steps[lower.Index] = steps[middle.Index] = steps[upper.Index] = up;
                break;
            }
        }
        return steps;
    }

    static float Noise(int x, int y, int z)
    {
        uint h = unchecked((uint)x * 0x9e3779b9u ^ (uint)y * 0x85ebca6bu ^ (uint)z * 0xc2b2ae35u);
        h = unchecked((h ^ h >> 16) * 0x7feb352du);
        h = unchecked((h ^ h >> 15) * 0x846ca68bu);
        return ((h ^ h >> 16) & 65535) / 65535f;
    }

    sealed class Frame
    {
        readonly DecorMeshData mesh;
        readonly Vector3 u, v;
        readonly bool stone, tread, basalt, porcelain;
        readonly float z, clearance;
        readonly Vector2 start, end;
        Vector2 Local(Vector3 p) => new(Vector3.Dot(p, u), Vector3.Dot(p, v));
        Vector3 World(Vector3 p) => u * p.X + v * p.Y + Vector3.UnitZ * (z + p.Z);

        public Frame(DecorMeshData mesh, Face face, bool stone, Vector3 uphill, float clearance, string finish)
        {
            this.clearance = clearance;
            this.mesh = mesh;
            basalt = finish == "basalt";
            porcelain = finish == "porcelain";
            this.stone = basalt || (stone && !porcelain);
            tread = uphill != default;
            v = tread ? uphill : Vector3.UnitY;
            u = Vector3.Cross(v, Vector3.UnitZ);
            z = face.Max.Z;
            start = Vector2.Min(Local(face.Min), Local(face.Max));
            end = Vector2.Max(Local(face.Min), Local(face.Max));
        }

        public void Cover(Vector3 a, Vector3 b, Vector3 c, IReadOnlyList<DecorSolvedPiece>? bands)
        {
            var p = Local(a);
            var q = Local(b);
            var r = Local(c);
            float area = Cross(q - p, r - p);
            if (Math.Abs(area) < .01f) return;
            if (area < 0) (q, r) = (r, q);
            Vector2 lo = Vector2.Min(p, Vector2.Min(q, r)), hi = Vector2.Max(p, Vector2.Max(q, r));
            if (!tread && bands != null)
            {
                // Conservative opt-in cut for a retained walkway. The original
                // surface stays visible wherever a triangle is withheld.
                foreach (var band in bands)
                    if (band.BoundsMin.Z < z + 1 && band.BoundsMax.Z > z - 1 &&
                        band.BoundsMin.X < hi.X && band.BoundsMax.X > lo.X &&
                        band.BoundsMin.Y < hi.Y && band.BoundsMax.Y > lo.Y) return;
            }

            var grout = basalt ? new Vector3(.15f, .156f, .17f) : porcelain ? new Vector3(.25f, .32f, .42f)
                : new Vector3(.26f, .28f, .29f);
            Emit(new(p, .08f), new(q, .08f), new(r, .08f), grout);
            if (tread)
            {
                float width = end.X - start.X;
                int count = Math.Max(1, (int)Math.Round(width / (stone ? 60 : 96)));
                float pitch = width / count;
                for (int i = 0; i < count; i++)
                {
                    float x = start.X + pitch * i;
                    Slab(p, q, r, new(x, start.Y), new(x + pitch, end.Y), (int)x, (int)start.Y);
                }
                return;
            }
            int length = basalt ? 96 : porcelain ? 144 : stone ? 80 : 112;
            int depth = basalt ? 52 : porcelain ? 84 : stone ? 44 : 96;
            for (int j = (int)Math.Floor(lo.Y / depth); j * depth < hi.Y; j++)
            {
                float offset = stone && (j & 1) != 0 ? length * .5f : 0;
                float Joint(int i) => i * length + offset + (stone ? 12 * (Noise(i, j, 47) - .5f) : 0);
                for (int i = (int)Math.Floor((lo.X - offset - 6) / length); Joint(i) < hi.X; i++)
                {
                    if (Joint(i + 1) <= lo.X) continue;
                    Slab(p, q, r, new(Joint(i), j * depth), new(Joint(i + 1), (j + 1) * depth), i, j);
                }
            }
        }

        void Slab(Vector2 p, Vector2 q, Vector2 r, Vector2 lo, Vector2 hi, int i, int j)
        {
            float tone = Noise(i, j, (int)z + 47) - .5f;
            var color = stone ? new Vector3(.58f, .597f, .59f) + tone * new Vector3(.117f, .096f, .072f)
                              : new Vector3(.48f, .524f, .55f) + new Vector3(tone * .043f);
            float height = Math.Min(clearance, stone ? .64f + .18f * tone : .62f);
            float edge = stone ? 1.1f : .70f;
            float seam = stone ? .55f : .4f;
            if (basalt)
            {
                color = new Vector3(.355f, .366f, .385f) + tone * new Vector3(.101f, .085f, .07f);
                edge = 1.35f;
                seam = .65f;
            }
            if (porcelain)
            {
                color = new Vector3(.71f, .752f, .777f) + new Vector3(tone * .036f);
                edge = .92f;
                seam = .48f;
            }
            float x = lo.X + seam, y = lo.Y + seam, w = hi.X - seam, h = hi.Y - seam;
            float l = x + edge, t = y + edge, b = h - edge, m = w - edge;
            Vector3 a0 = new(x, y, .11f), a1 = new(w, y, .11f), a2 = new(w, h, .11f), a3 = new(x, h, .11f);
            Vector3 c0 = new(l, t, height), c1 = new(m, t, height), c2 = new(m, b, height), c3 = new(l, b, height);
            Quad(p, q, r, a0, a1, c1, c0, color * (tread ? 1.2f : .95f));
            Quad(p, q, r, a1, a2, c2, c1, color * .84f);
            Quad(p, q, r, a2, a3, c3, c2, color * .81f);
            Quad(p, q, r, a3, a0, c0, c3, color * 1.04f);
            if (basalt || porcelain)
            {
                var inlay = basalt ? new Vector3(.74f, .434f, .244f) : new Vector3(.19f, .38f, .674f);
                if (tread)
                {
                    // A honed nose wraps down into a shallow metal grip channel.
                    // All offsets descend from the sightline-limited tread plane.
                    void Strip(float width, float depth, Vector3 tint)
                    {
                        var d0 = new Vector3(l, c0.Y + width, height - depth);
                        var d1 = new Vector3(m, d0.Y, d0.Z);
                        Quad(p, q, r, c0, c1, d1, d0, tint);
                        c0 = d0;
                        c1 = d1;
                    }
                    float dip = Math.Min(.22f, height - .13f);
                    Strip(1.22f, 0, color * 1.18f);
                    Strip(.37f, dip, color * .52f);
                    Strip(1.04f, dip, inlay);
                    Strip(.37f, 0, color * .84f);
                }
                else if ((i + 2 * j) % 4 == 0)
                {
                    // A clipped metal key marks one joint in four. Its phase
                    // survives source face splits because i and j are world cells.
                    var left = c0 + new Vector3(0, 2.3f, 0);
                    var right = c1 + new Vector3(0, 2.3f, 0);
                    var toe = c0 + new Vector3(basalt ? 16 : 27, 0, 0);
                    var heel = toe + new Vector3(-2.3f, 2.3f, 0);
                    Quad(p, q, r, c0, toe, heel, left, Vector3.Lerp(color, inlay, .74f));
                    Quad(p, q, r, toe, c1, right, heel, color);
                    c0 = left;
                    c1 = right;
                }
            }
            else if (tread)
            {
                // Continuous honed lip and a single narrow traction cut. All
                // subdivisions are in-plane to avoid overlapping coplanar decals.
                Vector3 d0 = c0 + new Vector3(0, 1.75f, 0), d1 = c1 + new Vector3(0, 1.75f, 0);
                Quad(p, q, r, c0, c1, d1, d0, color * 1.15f);
                c0 = d0 + new Vector3(0, .6f, 0);
                c1 = d1 + new Vector3(0, .6f, 0);
                Quad(p, q, r, d0, d1, c1, c0, color * .67f);
            }
            Quad(p, q, r, c0, c1, c2, c3, color);
        }

        static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

        // Clip the finished stone, including its bevels, against each source
        // triangle. The joints follow the stone grid, never a triangulation seam.
        static int Clip(ReadOnlySpan<Vector3> src, Span<Vector3> dst, Vector2 a, Vector2 b)
        {
            if (src.IsEmpty) return 0;
            int n = 0;
            var prev = src[^1];
            float d = Cross(b - a, new Vector2(prev.X, prev.Y) - a);
            foreach (var next in src)
            {
                float e = Cross(b - a, new Vector2(next.X, next.Y) - a);
                if (d * e < 0) dst[n++] = prev + (next - prev) * (d / (d - e));
                if (e >= 0) dst[n++] = next;
                prev = next;
                d = e;
            }
            return n;
        }

        void Quad(Vector2 p, Vector2 q, Vector2 r, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 col)
        {
            Span<Vector3> one = stackalloc Vector3[8], two = stackalloc Vector3[8];
            one[0] = a; one[1] = b; one[2] = c; one[3] = d;
            int n = Clip(one[..4], two, p, q);
            n = Clip(two[..n], one, q, r);
            n = Clip(one[..n], two, r, p);
            for (int i = 2; i < n; i++) Emit(two[0], two[i - 1], two[i], col);
        }

        void Emit(Vector3 a, Vector3 b, Vector3 c, Vector3 color)
        {
            var wa = World(a);
            var wb = World(b);
            var wc = World(c);
            var n = Vector3.Cross(wb - wa, wc - wa);
            if (n.Z <= .0001f) return;
            n = Vector3.Normalize(n);
            void Vertex(Vector3 pos)
            {
                Checks.Require(pos.Z - z is >= .07f and <= .82f, "paver relief outside budget");
                mesh.Indices.Add(mesh.VertexCount);
                mesh.Vertices.Add(pos);
                mesh.Normals.Add(n);
                mesh.Colors.Add(new Vector4(color, 1));
                mesh.Uvs.Add(new Vector2(pos.X, pos.Y) / 96);
            }
            Vertex(wa); Vertex(wc); Vertex(wb);
        }
    }
}
