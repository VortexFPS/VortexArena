using System.Numerics;

namespace VortexArena.Decor;

/// <summary>Linear pigments of one wall, resolved from its district.</summary>
internal readonly record struct OrderPaint(Vector3 Wall, Vector3 Dado, Vector3 Frame, Vector3 Metal, Vector3 Accent, Vector3 Light)
{
    // The alpha of a kit vertex tells the shader what the pigment sits on.
    public Vector4 DadoStone => new(Dado, .75f);
    public Vector4 Body => new(Frame, .75f);
    public Vector4 Shade => new(Frame * .52f, .75f);
    public Vector4 Fitting => new(Metal, .25f);
    public Vector4 Inlay => new(Accent, .75f);
    public Vector4 Lamp => new(Vector3.Min(Light, Vector3.One), .5f);
}

/// <summary>Heights of the members of one wall above the floor line, in Quake units.</summary>
/// <param name="Bottom">Where the piers rise out of the base moulding.</param>
/// <param name="Base">Top of the base moulding.</param>
/// <param name="Rail">Top of the wainscot, or 0 on a wall without one.</param>
/// <param name="Head">Underside of the coping, where the fields stop.</param>
/// <param name="Top">Where the piers disappear into the coping.</param>
internal readonly record struct OrderLevels(float Bottom, float Base, float Rail, float Head, float Top)
{
    public float Sill => Rail > 0 ? Rail : Base;
}

public static partial class DecorKitGeometry
{
    /// <summary>
    /// Wall orders. One order is a family of piers, wainscot, rail and field panels that dresses a whole room and is laid
    /// out to the length of each wall, the way a mason sets out an elevation.
    /// </summary>
    public static IReadOnlyList<string> OrderIds { get; } =
    [
        "order_deco", "order_gothic", "order_masonry", "order_module", "order_organic", "order_plate", "order_tile", "order_timber",
    ];

    /// <summary>The number of field patterns that each order has.</summary>
    internal const int OrderMotifs = 3;

    public static bool IsOrder(string? id) => id != null && OrderIds.Contains(id, StringComparer.OrdinalIgnoreCase);

    // ---- Members --------------------------------------------------------------------------------

    /// <summary>One pier. With <paramref name="turn"/> it wraps round the outside corner between two walls.</summary>
    internal static DecorMeshData GeneratePier(string order, Vector3 foot, Vector3 right, Vector3 normal, float half, float relief,
        OrderLevels at, OrderPaint paint, bool lit, string material, DecorColorGrade grade, float uv,
        (Vector3 Along, Vector3 Normal)? turn = null)
    {
        var mesh = new DecorMeshData { MaterialName = material, ColorGrade = grade };
        if (half > 1 && relief > .5f && at.Top - at.Bottom > 8)
        {
            BuildPier(new(mesh, foot, right, normal, uv, turn), order.ToLowerInvariant(), half, relief, at, paint, lit);
            // A cut with nothing over it still needs its upper face.
            mesh.RecalculateBounds();
        }
        return mesh;
    }

    /// <summary>The wall between two piers: the panel of the wainscot and the field above the rail.</summary>
    internal static DecorMeshData GenerateBay(string order, Vector3 foot, Vector3 right, Vector3 normal, float from, float to, float relief,
        OrderLevels at, OrderPaint paint, int motif, bool accent, string material, DecorColorGrade grade, float uv, float rise = 0, float pitch = 0,
        Vector2[]? outline = null, string crest = "", int seed = 0, bool figure = true)
    {
        var mesh = new DecorMeshData { MaterialName = material, ColorGrade = grade };
        var pen = new OrderPen(mesh, foot, right, normal, uv, null);
        order = order.ToLowerInvariant();
        float width = to - from;
        if (width < 14) return mesh;
        float side = Math.Clamp(width * .06f, 4, 9), mid = (from + to) * .5f;
        // The panel stops short of the lowest member of its own rail.
        float under = at.Rail - RailCap - order switch { "order_tile" => 6.4f, "order_organic" => 5.6f, "order_deco" or "order_plate" => 2.8f, _ => 1.5f };
        if (at.Rail > 0 && at.Rail - 9 - at.Base > 12)
            BuildDado(pen, order, new(from + side, at.Base + 3.5f, to - side, under), Math.Min(2.6f, relief), paint, motif);
        // Beside a flight of stairs the wainscot climbs with the treads.
        if (rise != 0)
            for (int i = 0; i < mesh.Vertices.Count; i++)
                mesh.Vertices[i] += Vector3.UnitZ * (rise * (Vector3.Dot(mesh.Vertices[i] - foot, right) - mid));
        if (outline != null)
        {
            if (outline.Length > 2) BuildRake(pen, order, outline, Math.Min(3.2f, relief), paint);
            return Finish();
        }
        float gap = Math.Clamp((at.Head - at.Sill) * .06f, 4, 10);
        if (rise != 0 || pitch != 0)
        {
            Vector2 Low(float x) => new(x, at.Sill + gap + rise * (x - mid));
            Vector2 High(float x) => new(x, at.Head - gap + pitch * (x - mid));
            float x0 = from + side, x1 = to - side, h0 = High(x0).Y - Low(x0).Y, h1 = High(x1).Y - Low(x1).Y;
            // The field ends upright where the stairs come too close to the ceiling.
            const float least = 16;
            if (Math.Max(h0, h1) < least) return Finish();
            if (h0 < least) x0 += (x1 - x0) * (least - h0) / (h1 - h0);
            else if (h1 < least) x1 -= (x1 - x0) * (least - h1) / (h0 - h1);
            if (x1 - x0 < 14) return Finish();
            // A long flight carries a row of panels that climb with it. One sheet from top to bottom has no scale.
            int steps = x1 - x0 > 150 ? (int)MathF.Round((x1 - x0) / 96) : 1;
            float wide = (x1 - x0) / steps, joint = steps > 1 ? 2.6f : 0;
            for (int i = 0; i < steps; i++)
            {
                float l = x0 + wide * i + (i > 0 ? joint : 0), r = x0 + wide * (i + 1) - (i + 1 < steps ? joint : 0);
                BuildRake(pen, order, [Low(l), Low(r), High(r), High(l)], Math.Min(3.2f, relief), paint);
            }
            return Finish();
        }
        // A plinth or a low parapet is all wainscot.
        if (at.Rail <= 0 && at.Head - at.Base < 44)
        {
            if (at.Head - at.Base > 13) BuildDado(pen, order, new(from + side, at.Base + 3, to - side, at.Head - 3), Math.Min(2.6f, relief), paint, motif);
            return Finish();
        }
        var field = new Box2(from + side, at.Sill + gap, to - side, at.Head - gap);
        // A tall wall is divided by a second course. One panel stretched over two storeys has no scale.
        if (field.Height > Math.Max(236, field.Width * 1.9f))
        {
            float split = field.Y0 + field.Height * .66f;
            pen.Ledge(order, from, to, split, Math.Min(3.4f, relief), paint);
            BuildField(pen, order, field with { Y0 = split + 5 + gap }, Math.Min(2.6f, relief), paint, -1, false);
            field = field with { Y1 = split - 5 - gap };
        }
        float high = Math.Min(3.4f, relief);
        if (!accent || crest.Length == 0 || !BuildCrest(pen, order, crest, field, high, paint, seed)) BuildField(pen, order, field, high, paint, motif, accent, figure || accent);
        return Finish();

        DecorMeshData Finish()
        {
            mesh.RecalculateBounds();
            return mesh;
        }
    }

    // A field with a sloping or an arched foot or head is one plain panel in the manner of the order.
    private static void BuildRake(OrderPen pen, string order, Vector2[] quad, float q, OrderPaint p)
    {
        float tall = quad.Max(v => v.Y) - quad.Min(v => v.Y), rim = Math.Clamp(tall * .055f, 2.4f, 4.6f);
        if (order is "order_masonry" or "order_plate" or "order_module" or "order_tile")
        {
            pen.Slab(quad, 0, Math.Min(q, 2), 1, new(p.Wall * .74f, .75f));
            if (tall > 34) pen.Rib(Offset(quad, 5), .8f, Math.Min(q, 2) - .3f, Math.Min(q, 2) + .7f, order == "order_masonry" ? p.Body : p.Fitting, closed: true);
            return;
        }
        pen.Frame(quad, rim, 0, q * .85f, p.Body);
        if (order == "order_deco" && tall > 34) pen.Rib(Offset(quad, rim + 3), .75f, .2f, q * .55f, p.Fitting, closed: true);
    }

    /// <summary>Tilts upright work onto a leaning wall that moves out along <paramref name="normal"/> by <paramref name="lean"/> per unit of height.</summary>
    internal static DecorMeshData Lean(DecorMeshData mesh, Vector3 normal, float lean, float foot)
    {
        for (int i = 0; i < mesh.Vertices.Count; i++)
        {
            mesh.Vertices[i] += normal * (lean * (mesh.Vertices[i].Z - foot));
            var n = mesh.Normals[i];
            mesh.Normals[i] = Vector3.Normalize(n - Vector3.UnitZ * (lean * Vector3.Dot(n, normal)));
        }
        mesh.RecalculateBounds();
        return mesh;
    }

    /// <summary>
    /// Lays flat work round a curved wall. The mesh is drawn along <paramref name="right"/> from the start of the path, and is cut at
    /// every joint so that it stays on the chords.
    /// </summary>
    internal static DecorMeshData Bend(DecorMeshData flat, Vector3 right, Vector3 normal, (float T, Vector3 P, Vector3 Normal)[] path)
    {
        var bent = new DecorMeshData { MaterialName = flat.MaterialName, ColorGrade = flat.ColorGrade, IsSoft = flat.IsSoft, IsGlass = flat.IsGlass };
        int chords = path.Length - 1;
        // The mitre at a joint lies half way between the two chords.
        var joint = new Vector3[path.Length];
        for (int i = 0; i < path.Length; i++)
        {
            Vector3 a = path[Math.Max(0, i - 1)].Normal, b = path[Math.Min(i, chords - 1)].Normal;
            joint[i] = (a + b) / (1 + Vector3.Dot(a, b));
        }
        var ring = new List<(Vector3 P, Vector3 N, Vector2 Uv, Vector4 C)>(8);
        var cut = new List<(Vector3 P, Vector3 N, Vector2 Uv, Vector4 C)>(8);
        float T(Vector3 v) => Vector3.Dot(v, right);
        void Clip(float limit, float sign)
        {
            cut.Clear();
            for (int i = 0; i < ring.Count; i++)
            {
                var a = ring[i];
                var b = ring[(i + 1) % ring.Count];
                float da = (T(a.P) - limit) * sign, db = (T(b.P) - limit) * sign;
                if (da >= 0) cut.Add(a);
                if (da > 0 == db > 0 || da == 0 || db == 0) continue;
                float k = da / (da - db);
                cut.Add((Vector3.Lerp(a.P, b.P, k), Vector3.Lerp(a.N, b.N, k), Vector2.Lerp(a.Uv, b.Uv, k), Vector4.Lerp(a.C, b.C, k)));
            }
            (ring, cut) = (cut, ring);
        }
        for (int t = 0; t + 2 < flat.Indices.Count; t += 3)
        {
            float lo = float.MaxValue, hi = float.MinValue;
            for (int k = 0; k < 3; k++)
            {
                float at = T(flat.Vertices[flat.Indices[t + k]]);
                lo = Math.Min(lo, at);
                hi = Math.Max(hi, at);
            }
            for (int c = 0; c < chords; c++)
            {
                float from = path[c].T, to = path[c + 1].T;
                if ((c > 0 && hi <= from + 1e-3f && lo < from) || (c < chords - 1 && lo >= to - 1e-3f)) continue;
                ring.Clear();
                for (int k = 0; k < 3; k++)
                {
                    int v = flat.Indices[t + k];
                    ring.Add((flat.Vertices[v], flat.Normals[v], flat.Uvs[v], flat.Colors[v]));
                }
                if (c > 0) Clip(from, 1);
                if (c < chords - 1) Clip(to, -1);
                if (ring.Count < 3) continue;
                var outward = path[c].Normal;
                var along = Vector3.Normalize(path[c + 1].P - path[c].P);
                float leftMitre = Vector3.Dot(joint[c], along), rightMitre = Vector3.Dot(joint[c + 1], along);
                int first = bent.Vertices.Count;
                foreach (var (p, n, uv, color) in ring)
                {
                    float off = Vector3.Dot(p, normal), at = T(p) - from, k = at / Math.Max(.001f, to - from);
                    // The room this depth has between the two mitres. In a hollow it is shorter than the chord, and work close to the
                    // joint stops there instead of running through the work of the next chord.
                    float left = leftMitre * off, end = to - from + rightMitre * off;
                    if (left > end) left = end = (left + end) / 2;
                    at = k <= .0005f ? left : k >= .9995f ? end : Math.Clamp(at, Math.Max(0, left), Math.Max(Math.Max(0, left), Math.Min(to - from, end)));
                    bent.Vertices.Add((path[c].P + along * at + outward * off) with { Z = p.Z });
                    bent.Normals.Add(Vector3.Normalize(along * Vector3.Dot(n, right) + outward * Vector3.Dot(n, normal) + Vector3.UnitZ * n.Z));
                    bent.Uvs.Add(uv);
                    bent.Colors.Add(color);
                }
                for (int k = 2; k < ring.Count; k++)
                {
                    bent.Indices.Add(first);
                    bent.Indices.Add(first + k - 1);
                    bent.Indices.Add(first + k);
                }
            }
        }
        bent.RecalculateBounds();
        return bent;
    }

    /// <summary>Takes out the slivers that cutting and mitring leave behind: triangles without area, and ones under half a unit wide that turned over.</summary>
    internal static DecorMeshData DropSlivers(DecorMeshData mesh)
    {
        var (v, n, index) = (mesh.Vertices, mesh.Normals, mesh.Indices);
        int kept = 0;
        for (int t = 0; t + 2 < index.Count; t += 3)
        {
            var (a, b, c) = (index[t], index[t + 1], index[t + 2]);
            var face = Vector3.Cross(v[c] - v[a], v[b] - v[a]);
            float twice = face.Length(), longest = Math.Max(Vector3.Distance(v[a], v[b]), Math.Max(Vector3.Distance(v[b], v[c]), Vector3.Distance(v[c], v[a])));
            if (twice < 1e-4f || (twice < .5f * longest && Vector3.Dot(face, n[a] + n[b] + n[c]) <= 0)) continue;
            (index[kept], index[kept + 1], index[kept + 2]) = (a, b, c);
            kept += 3;
        }
        index.RemoveRange(kept, index.Count - kept);
        return mesh;
    }

    /// <summary>Height of the rail that finishes a wainscot. Over a baseboard of the map it stands by itself.</summary>
    internal const float RailCap = 9;

    /// <summary>Real section of the wainscot and the rail on top of it, from the base moulding up.</summary>
    internal static DecorSweepSection WainscotSection(string order, float height, OrderPaint paint)
    {
        float top = height, rail = top - RailCap;
        const float face = 1.1f;
        Vector4 dado = paint.DadoStone, body = paint.Body, metal = paint.Fitting;
        // Outer edge of the section from the bottom to the top, as depth, height and the colour of the strip that starts there.
        (float D, float Z, Vector4 C)[] line = order.ToLowerInvariant() switch
        {
            "order_gothic" => [(face, 0, dado), (face, rail, body), (2.3f, rail + 1.6f, body), (2.3f, rail + 2.6f, metal), (3.1f, rail + 3.2f, metal),
                (3.1f, rail + 4.4f, body), (3.9f, rail + 5.6f, body), (3.9f, rail + 7.2f, body), (1.4f, top, body)],
            "order_masonry" => [(face, 0, dado), (face, rail - 1, body), (3.4f, rail + 1.2f, body), (3.9f, rail + 1.8f, body), (3.9f, rail + 6, body), (1.2f, top, body)],
            "order_timber" => [(face, 0, dado), (face, rail, body), (.5f, rail, body), (.5f, rail + 1.4f, body), (3.7f, rail + 1.4f, body), (3.7f, rail + 7.8f, body), (2.9f, top, body)],
            "order_plate" => [(face, 0, dado), (face, rail - 2, metal), (3.8f, rail - 2, metal), (3.8f, rail, body), (1.7f, rail, body), (1.7f, rail + 5.2f, metal),
                (3.8f, rail + 5.2f, metal), (3.8f, rail + 7.2f, metal), (1.7f, rail + 7.2f, body), (1.7f, top, body)],
            "order_module" => [(face, 0, dado), (face, rail - 1, body), (3.4f, rail + 1.4f, body), (3.4f, rail + 3, body), (1.9f, rail + 3.5f, paint.Lamp),
                (1.9f, rail + 5.1f, body), (3.4f, rail + 5.6f, body), (3.4f, rail + 7, body), (1.2f, top, body)],
            "order_deco" => [(face, 0, dado), (face, rail - 2, body), (2.2f, rail - 2, body), (2.2f, rail + .6f, metal), (3, rail + .6f, metal), (3, rail + 2.4f, body),
                (2.2f, rail + 2.4f, body), (2.2f, rail + 3.8f, metal), (3.8f, rail + 3.8f, metal), (3.8f, rail + 7, body), (2.4f, top, body)],
            "order_organic" => [(face, 0, dado), (1.7f, rail - 5, body), (3, rail - 2, body), (3.8f, rail + 1.5f, body), (3.8f, rail + 4, body), (3, rail + 7, body), (1.2f, top, body)],
            "order_tile" => [(face, 0, dado), (face, rail - 5.4f, metal), (1.7f, rail - 5, metal), (1.7f, rail - 3, paint.Inlay), (1.3f, rail - 2.6f, paint.Inlay),
                (1.3f, rail + 2, body), (2.9f, rail + 2.4f, body), (3.7f, rail + 4.2f, body), (3.7f, rail + 6.4f, body), (2.4f, top, body)],
            _ => [(face, 0, dado), (face, rail, body), (3.4f, rail + 2, body), (3.4f, rail + 7, body), (1.2f, top, body)],
        };
        // On a low plinth the members below the rail go, and the lowest one left starts at the ledge.
        int skip = 0;
        while (skip + 1 < line.Length && line[skip + 1].Z <= .4f) skip++;
        if (skip > 0)
        {
            line = line[skip..];
            line[0].Z = 0;
        }
        const float relief = 4;
        var points = new List<Vector2> { new(0, 0) };
        points.AddRange(line.Select(l => new Vector2(l.D / relief, l.Z / height)));
        points.Add(new(0, 1));
        var colors = line.Select(l => (l.Z / height, l.C)).ToArray();
        return new([.. points], relief, (a, b) =>
        {
            // Strips run between two points of the outline. The lower one names the colour.
            float z = Math.Min(a.Y, b.Y);
            var c = colors[^1].C;
            for (int i = 0; i < colors.Length; i++)
                if (Math.Abs(colors[i].Item1 - a.Y) < 1e-4f && Math.Abs(line[i].D / relief - a.X) < 1e-4f) return colors[i].C;
            foreach (var (at, color) in colors)
                if (at <= z + 1e-4f) c = color;
            return c;
        });
    }

    // A whole sample for the kit browser and the module tests: one bay between two half piers.
    private static void BuildOrder(DecorMeshData mesh, string order, DecorModuleSpec s, Vector3 right, Vector3 normal)
    {
        var paint = new OrderPaint(new(.42f, .40f, .36f), new(.12f, .10f, .09f), new(.30f, .28f, .25f), new(.42f, .22f, .07f), new(.06f, .17f, .2f), new(1, .8f, .5f));
        float half = Math.Min(Math.Max(3, s.Width * .06f), s.Width * .2f), relief = Math.Min(6.4f, s.ReliefDepth * .84f);
        float rail = s.Height >= 120 ? 48 : 0;
        var at = new OrderLevels(0, 0, rail, s.Height, s.Height);
        float x = s.Width * .5f - half * 1.35f;
        foreach (float side in new[] { -x, x })
            BuildPier(new(mesh, s.Origin + right * side, right, normal, s.UvScale, null), order, half, relief, at, paint, true);
        mesh.Merge(GenerateBay(order, s.Origin, right, normal, -x + half, x - half, relief * .55f, at, paint, s.Seed % OrderMotifs, true,
            mesh.MaterialName, mesh.ColorGrade, s.UvScale));
    }

    // ---- Piers ----------------------------------------------------------------------------------

    private static void BuildPier(OrderPen pen, string order, float w, float d, OrderLevels at, OrderPaint p, bool lit)
    {
        float z0 = at.Bottom, z1 = at.Top, tall = z1 - z0;
        // The plinth is as high as the wainscot, and the capital takes its share of what is left.
        float knee = at.Rail > 0 ? at.Rail : at.Base + Math.Clamp(tall * .16f, 6, 26);
        float neck = at.Head - Math.Clamp((at.Head - knee) * .11f, 7, 20);
        (float S, float D)[] box = [(w, 0), (w, d), (0, d)];
        (float S, float D)[] bevel = [(w, 0), (w, d - 1.3f), (w - 1.3f, d), (0, d)];
        Vector4 body = p.Body, shade = p.Shade, metal = p.Fitting;
        switch (order)
        {
            case "order_gothic":
            {
                // Three engaged shafts on a plate, between a moulded plinth and a bell capital.
                pen.Loft(bevel, [(z0, .8f, body), (knee - 5, .8f, body), (knee - 2, -.6f, body), (knee - .8f, -.6f, metal), (knee + 1, .3f, metal), (knee + 2.4f, -1.2f, metal)], top: true);
                var shaft = new List<(float, float)> { (w * .9f, 0), (w * .9f, d * .36f) };
                Bump(w * .86f, w * .50f, d * .36f, d * .72f, 3);
                Bump(w * .42f, -w * .42f, d * .36f, d * .94f, 6);
                pen.Loft([.. shaft], [(knee + 1, 0, body), (neck, 0, body)], smooth: true);
                if (neck - knee > 90)
                {
                    float ring = knee + (neck - knee) * .56f;
                    pen.Loft([(w * .66f, d * .3f), (w * .66f, d * .8f), (w * .4f, d * .97f), (0, d * .97f)],
                        [(ring - 2.2f, 0, metal), (ring - 1, .7f, metal), (ring + 1, .7f, metal), (ring + 2.2f, 0, metal)]);
                }
                pen.Loft(bevel, [(neck - 1.6f, -1.2f, metal), (neck, -.4f, metal), (neck + 1.2f, -1.6f, body), (at.Head - 3, .4f, body), (at.Head - 1.6f, .9f, body), (z1, .9f, body)], bottom: true, top: true);
                void Bump(float s0, float s1, float d0, float d1, int n)
                {
                    float mid = (s0 + s1) * .5f, r = (s0 - s1) * .5f;
                    for (int i = 0; i <= n; i++)
                    {
                        float a = MathF.PI * i / n;
                        float s = mid + r * MathF.Cos(a);
                        if (s < -.001f) break;
                        shaft.Add((Math.Max(0, s), d0 + (d1 - d0) * MathF.Sin(a)));
                    }
                }
                break;
            }
            case "order_masonry":
            {
                // Long and short dressed blocks with open joints over a dark core.
                pen.Loft([(w * .72f, 0), (w * .72f, d * .62f), (0, d * .62f)], [(z0, 0, shade), (z1, 0, shade)], top: true);
                pen.Block(box, z0, knee, .7f, 1.5f, body);
                float from = knee + .5f, to = at.Head - 1;
                int n = Math.Max(2, (int)MathF.Round((to - from) / Math.Clamp(w * 2.1f, 18, 34)));
                for (int i = 0; i < n; i++)
                {
                    float a = from + (to - from) * i / n, b = from + (to - from) * (i + 1) / n;
                    bool last = i == n - 1;
                    bool narrow = !last && i % 2 == 0;
                    pen.Block(narrow ? [(w * .82f, 0), (w * .82f, d * .92f), (0, d * .92f)] : box, a + .5f, last ? z1 : b - .5f, last ? .7f : -.2f, 1.3f, body);
                }
                break;
            }
            case "order_timber":
            {
                // A squared post in a metal shoe, with a boat-shaped bracket under the beam.
                float shoe = Math.Min(z0 + 13 + at.Base, knee);
                pen.Loft([(w * .82f, 0), (w * .82f, d - 2.2f), (w * .82f - 1.4f, d - .8f), (0, d - .8f)], [(shoe, 0, body), (neck, 0, body)]);
                pen.Block(bevel, z0, shoe, .2f, 1, metal);
                if (at.Rail > 0) pen.Block(box, knee - 9.6f, knee + .8f, .1f, 1, body);
                pen.Loft(box, [(neck, -w * .2f, body), (neck + (at.Head - neck) * .55f, w * .45f, body), (z1, w * .45f, body)], bottom: true, top: true, front: .4f / w);
                pen.Loft([(w * .84f, 0), (w * .84f, d - .3f), (0, d - .3f)], [(neck - 5, 0, metal), (neck - 2, 0, metal)], bottom: true, top: true);
                break;
            }
            case "order_plate":
            {
                // A rolled I section with riveted gussets at the foot and the head.
                (float, float)[] beam = [(w, 0), (w, d), (w * .62f, d), (w * .56f, d * .42f), (0, d * .42f)];
                pen.Loft(beam, [(z0, 0, body), (z1, 0, body)], top: true);
                pen.Block(box, z0, knee, .6f, 1, body);
                pen.Block(box, at.Head - (at.Head - neck) * 1.35f, z1, .6f, 1, body);
                foreach (var (lo, hi) in new[] { (Math.Max(z0, at.Base), knee), (at.Head - (at.Head - neck) * 1.35f, at.Head) })
                    for (int r = 0; r < 2; r++)
                    foreach (float s in new[] { -.62f, .62f })
                        pen.Stud(s * w, lo + (hi - lo) * (r == 0 ? .2f : .8f), 1.5f, d + .6f, d + 1.5f, metal);
                int n = (int)((neck - knee) / 58);
                for (int i = 1; i <= n; i++)
                {
                    float z = knee + (neck - knee) * i / (n + 1);
                    pen.Loft([(w * .6f, d * .3f), (w * .6f, d * .86f), (0, d * .86f)], [(z - 1.6f, 0, metal), (z + 1.6f, 0, metal)], bottom: true, top: true);
                }
                break;
            }
            case "order_module":
            {
                // A pressed hull rib. The groove down its face can hold a lamp.
                float g = w * .3f;
                (float, float)[] rib = [(w, 0), (w - d * .42f, d), (g, d), (g - .7f, d - 2.4f), (0, d - 2.4f)];
                pen.Loft(rib, [(z0, 0, body), (z1, 0, body)], top: true);
                pen.Block(bevel, z0, knee, .5f, 1.2f, body);
                float upper = at.Head - (at.Head - neck) * .8f;
                pen.Block(bevel, upper, z1, .5f, 1.2f, body);
                float a = knee + 6, b = upper - 6, run = Math.Min(b - a, 120);
                if (b - a > 18) pen.Strip(g - 1.1f, b - run, b, d - 1.9f, lit ? p.Lamp : metal);
                pen.Strip(w * .45f, knee - 7, knee - 5, d + .75f, p.Inlay);
                break;
            }
            case "order_deco":
            {
                // Three set-backs with metal arrises, finished by a ziggurat.
                (float, float)[] steps = [(w, 0), (w, d * .42f), (w * .72f, d * .42f), (w * .72f, d * .72f), (w * .4f, d * .72f), (w * .4f, d), (0, d)];
                pen.Loft(steps, [(knee, 0, body), (neck, 0, body)]);
                pen.Block(box, z0, knee, .6f, 1.4f, body);
                float rise = at.Head - neck;
                pen.Loft(box, [(neck - 1, -w * .3f, metal), (neck + rise * .25f, -w * .3f, body), (neck + rise * .25f, -w * .14f, body), (neck + rise * .6f, -w * .14f, metal),
                    (neck + rise * .6f, .5f, metal), (z1, .5f, body)], bottom: true, top: true, front: .1f);
                foreach (float s in new[] { -.2f, .2f })
                    pen.Rib([new(s * w, knee), new(s * w, neck - 1)], Math.Min(1.1f, w * .1f), d - .2f, d + .8f, metal);
                break;
            }
            case "order_organic":
            {
                // A grown rib: every vertebra swells and closes on the next.
                var arc = new List<(float, float)>();
                for (int i = 0; i <= 5; i++)
                {
                    float a = MathF.PI * .5f * i / 5;
                    arc.Add((w * .82f * MathF.Cos(a), d * .84f * MathF.Sin(a)));
                }
                int n = Math.Max(2, (int)MathF.Round((z1 - z0) / 26));
                var levels = new List<(float, float, Vector4)>();
                for (int i = 0; i < n; i++)
                {
                    float a = z0 + tall * i / n, h = tall / n;
                    levels.Add((a, -.6f, shade));
                    levels.Add((a + h * .2f, .6f, body));
                    levels.Add((a + h * .72f, .95f, body));
                    levels.Add((a + h * .9f, .2f, body));
                }
                levels.Add((z1, -.6f, body));
                pen.Loft([.. arc], [.. levels], smooth: true, top: true);
                break;
            }
            default:
            {
                // A glazed pilaster with rounded arrises and two listels.
                (float, float)[] round = [(w * .86f, 0), (w * .86f, d - 2.6f), (w * .86f - .8f, d - 1.2f), (w * .86f - 2.2f, d - .5f), (0, d - .5f)];
                pen.Loft(round, [(knee, 0, body), (neck, 0, body)]);
                pen.Block(bevel, z0, knee, .4f, 1.4f, p.DadoStone);
                foreach (float z in new[] { knee + 4, neck - 4 })
                    pen.Loft(round, [(z - 1.6f, 0, metal), (z - .8f, .7f, metal), (z + .8f, .7f, metal), (z + 1.6f, 0, metal)]);
                pen.Loft(bevel, [(neck, -1.4f, body), (neck + (at.Head - neck) * .7f, .5f, body), (z1, .5f, body)], bottom: true, top: true);
                break;
            }
        }
    }

    // ---- Wainscot panels ------------------------------------------------------------------------

    private static void BuildDado(OrderPen pen, string order, Box2 b, float q, OrderPaint p, int motif)
    {
        const float back = 1;
        q = Math.Max(q, back + .8f);
        var dado = p.DadoStone;
        var lift = new Vector4(Vector3.Min(p.Dado * 1.35f + new Vector3(.012f), Vector3.One), .75f);
        float w = b.Width, h = b.Height;
        switch (order)
        {
            case "order_masonry":
            {
                // Two courses of ashlar with broken joints.
                float mid = b.Y0 + h * .5f;
                int n = Math.Max(1, (int)MathF.Round(w / 46));
                for (int row = 0; row < 2; row++)
                {
                    float y0 = row == 0 ? b.Y0 : mid + .6f, y1 = row == 0 ? mid - .6f : b.Y1;
                    int cells = row == 0 ? n : n + 1;
                    for (int i = 0; i < cells; i++)
                    {
                        float x0 = row == 0 ? i / (float)n : Math.Max(0, (i - .5f) / n), x1 = row == 0 ? (i + 1f) / n : Math.Min(1, (i + .5f) / n);
                        pen.Slab(new Box2(b.X0 + w * x0 + .6f, y0, b.X0 + w * x1 - .6f, y1).Outline, back, q, .9f, dado);
                    }
                }
                break;
            }
            case "order_plate":
            {
                pen.Slab(b.Outline, back, q, .8f, dado);
                pen.Rivets(b.Inset(3.2f), 26, q, metalRadius: 1.1f, p.Fitting, sides: 5);
                break;
            }
            case "order_module":
            {
                pen.Slab(b.Cut(0, 7, 0, 7), back, q, .9f, dado);
                if (w > 44)
                    for (int i = 0; i < 3; i++)
                        pen.Rib([new(b.X0 + w * .5f - Math.Min(30, w * .3f), b.Y0 + h * (.3f + i * .2f)), new(b.X0 + w * .5f + Math.Min(30, w * .3f), b.Y0 + h * (.3f + i * .2f))],
                            1.3f, q - .3f, q + .7f, p.Shade);
                break;
            }
            case "order_timber":
            {
                int n = Math.Max(2, (int)MathF.Round(w / 13));
                for (int i = 0; i < n; i++)
                    pen.Slab(new Box2(b.X0 + w * i / n + .35f, b.Y0 - 3, b.X0 + w * (i + 1) / n - .35f, b.Y1 + 1).Outline, back - .4f, q - .5f, .6f, i % 2 == 0 ? dado : lift);
                break;
            }
            case "order_organic":
            {
                int n = Math.Max(2, (int)MathF.Round(w / 30));
                for (int i = 0; i < n; i++)
                    pen.Mound(Lens(b.X0 + w * (i + .5f) / n, b.Y0 + h * .5f, w / n * .46f, h * .5f), back, q, i % 2 == 0 ? dado : lift);
                break;
            }
            case "order_tile":
            {
                int n = Math.Max(1, (int)MathF.Round(w / Math.Max(16, h * .5f)));
                for (int row = 0; row < 2; row++)
                for (int i = 0; i < n; i++)
                    pen.Slab(new Box2(b.X0 + w * i / n + .5f, b.Y0 + h * row * .5f + .5f, b.X0 + w * (i + 1) / n - .5f, b.Y0 + h * (row + 1) * .5f - .5f).Outline, back, q - .4f, 1.1f, dado);
                break;
            }
            case "order_deco":
            {
                pen.Frame(b.Outline, Math.Min(4, h * .16f), back, q, lift);
                var inner = b.Inset(Math.Min(7, h * .24f));
                if (inner.Height > 5) pen.Slab(inner.Outline, back, q - .2f, 1.2f, dado);
                break;
            }
            default:
            {
                // Sunk linenfold panels, two or three to a bay.
                int n = Math.Clamp((int)MathF.Round(w / Math.Max(26, h * 1.5f)), 1, 4);
                for (int i = 0; i < n; i++)
                {
                    var cell = new Box2(b.X0 + w * i / n + (i > 0 ? 2 : 0), b.Y0, b.X0 + w * (i + 1) / n - (i < n - 1 ? 2 : 0), b.Y1);
                    pen.Frame(cell.Outline, Math.Min(3.4f, h * .14f), back, q, lift);
                    if ((i + motif) % 2 == 0 && cell.Width > 18) pen.Slab(cell.Inset(Math.Min(6.4f, h * .23f)).Outline, back, q - .5f, 1.4f, dado);
                }
                break;
            }
        }
    }

    // ---- Fields ---------------------------------------------------------------------------------

    // The panelling of a motif may run round a whole room. Its emblem may not: a roundel on every panel is wallpaper, so the
    // solver names the few fields that carry one, and all others are laid out to stand beside them.
    private static void BuildField(OrderPen pen, string order, Box2 b, float q, OrderPaint p, int motif, bool accent, bool figure = false)
    {
        float w = b.Width, h = b.Height;
        if (w < 12 || h < 12) return;
        Vector4 body = p.Body, metal = p.Fitting, inlay = p.Inlay;
        if (h >= 18 && w > h * (order == "order_gothic" && h > 60 ? 2.7f : 1.9f) && w > 60)
        {
            BuildBand(pen, order, b, q, p, accent, figure);
            return;
        }
        // Low or narrow fields have room for one moulding and nothing else.
        if (h < 44 || w < 30) motif = -1;
        float rim = Math.Clamp(Math.Min(w, h) * .055f, 2.6f, 5.4f);
        void Ground(Vector2[] outline, float inset, Vector4 color) => pen.Fill(Offset(outline, inset), .45f, color);
        var quiet = new Vector4(p.Wall * .74f, .75f);
        switch (order)
        {
            case "order_gothic":
            {
                if (motif < 0)
                {
                    pen.Frame(b.Outline, rim, 0, q, body);
                    break;
                }
                if (motif == 1 || (motif == 0 && w > h * 1.7f))
                {
                    // One wide arch over a row of mullions, with a roundel in its head.
                    float rise = Math.Min(h * .52f, w * .5f);
                    var arch = Pointed(b.X0, b.X1, b.Y0, b.Y1, rise, out var top);
                    if (accent) Ground(arch, rim * .7f, inlay);
                    pen.Frame(arch, rim, 0, q, body);
                    int lights = Math.Clamp((int)MathF.Round(w / Math.Max(24, h * .3f)), 2, 6);
                    float spring = b.Y1 - rise, eye = figure ? Math.Min(rise * .3f, w * .15f) : 0, cx = (b.X0 + b.X1) * .5f, cy = b.Y1 - rise * .5f;
                    for (int i = 1; i < lights; i++)
                    {
                        float x = b.X0 + w * i / lights;
                        float end = Math.Abs(x - cx) < eye * 1.1f ? cy - MathF.Sqrt(Math.Max(0, eye * eye - (x - cx) * (x - cx))) : top(x) - rim * .6f;
                        pen.Rib([new(x, b.Y0 + rim * .6f), new(x, end)], rim * .3f, 0, q * .72f, body);
                    }
                    for (int i = 0; i < lights; i++)
                    {
                        float x0 = b.X0 + w * i / lights, x1 = b.X0 + w * (i + 1) / lights;
                        float limit = Math.Min(top(x0 + 2), top(x1 - 2)) - rim * 2, y = Math.Min(spring, limit);
                        if (x0 + 4 < cx + eye && x1 - 4 > cx - eye) y = Math.Min(y, cy - eye - rim - (x1 - x0) * .6f);
                        if (y > b.Y0 + 14) pen.Rib(Arch(x0, x1, y, (x1 - x0) * .6f, 3), rim * .26f, 0, q * .6f, body);
                    }
                    if (eye > 7)
                    {
                        pen.Rib(Circle(cx, cy, eye, 14), rim * .34f, 0, q * .85f, accent ? metal : body, closed: true);
                        if (eye > 11)
                            for (int i = 0; i < 4; i++)
                            {
                                float a = MathF.PI * (.25f + i * .5f);
                                pen.Rib(Circle(cx + MathF.Cos(a) * eye * .44f, cy + MathF.Sin(a) * eye * .44f, eye * .4f, 8), rim * .17f, 0, q * .55f, body, closed: true);
                            }
                    }
                    break;
                }
                if (motif == 2)
                {
                    // Square-headed panel: a rose over slender lancets.
                    pen.Frame(b.Outline, rim, 0, q, body);
                    float r = figure ? Math.Min(w * .36f, h * .2f) : 0, cx = (b.X0 + b.X1) * .5f, cy = b.Y1 - rim - r - 4;
                    if (r > 9)
                    {
                        if (accent) pen.Fill(Circle(cx, cy, r, 16), .45f, inlay);
                        pen.Rib(Circle(cx, cy, r, 16), rim * .42f, 0, q * .9f, accent ? metal : body, closed: true);
                        for (int i = 0; i < 6; i++)
                        {
                            float a = MathF.PI * i / 3;
                            pen.Rib([new(cx + MathF.Cos(a) * r * .28f, cy + MathF.Sin(a) * r * .28f), new(cx + MathF.Cos(a) * r * .94f, cy + MathF.Sin(a) * r * .94f)], rim * .2f, 0, q * .6f, body);
                        }
                        pen.Rib(Circle(cx, cy, r * .3f, 8), rim * .22f, 0, q * .7f, body, closed: true);
                    }
                    else (r, cy) = (0, b.Y1 - rim + 3);
                    Lancets(new(b.X0 + rim + 3, b.Y0 + rim + 2, b.X1 - rim - 3, cy - r - 6), false);
                    break;
                }
                Lancets(b, accent);
                break;
                void Lancets(Box2 row, bool filled)
                {
                    if (row.Height < 20) return;
                    int n = Math.Clamp((int)MathF.Round(row.Width / Math.Max(26, row.Height * .42f)), 1, 5);
                    if (n == 2 && filled) n = 3;
                    float pitch = row.Width / n;
                    for (int i = 0; i < n; i++)
                    {
                        // The middle light of three stands higher.
                        float drop = n >= 3 && i * 2 + 1 != n ? row.Height * .11f : 0;
                        var arch = Pointed(row.X0 + pitch * i + 1.5f, row.X0 + pitch * (i + 1) - 1.5f, row.Y0, row.Y1 - drop, Math.Min(pitch * .8f, row.Height * .5f), out _);
                        if (filled) Ground(arch, rim * .6f, inlay);
                        pen.Frame(arch, rim * .85f, 0, q, body);
                        if (filled && pitch > 26) pen.Rib(Offset(arch, rim * 1.5f), .7f, .3f, 1.5f, metal, closed: true);
                    }
                }
            }
            case "order_masonry":
            {
                if (motif < 0)
                {
                    pen.Slab(b.Outline, 0, Math.Min(q, 1.8f), 1.2f, quiet);
                    break;
                }
                // A course of dressed stones carries the frieze. The field below stays plain.
                float band = Math.Clamp(h * .16f, 12, 24);
                int stones = Math.Max(1, (int)MathF.Round(w / (band * 2.1f)));
                if (stones % 2 == 0) stones++;
                for (int i = 0; i < stones; i++)
                {
                    bool key = i * 2 + 1 == stones;
                    pen.Slab(new Box2(b.X0 + w * i / stones + .5f, b.Y1 - band - (key ? 3 : 0), b.X0 + w * (i + 1) / stones - .5f, b.Y1).Outline, 0, key ? q : q * .8f, 1.1f, body);
                }
                var field = b with { Y1 = b.Y1 - band - 7 };
                if (field.Height < 34) break;
                float cy = (field.Y0 + field.Y1) * .5f, cx = (field.X0 + field.X1) * .5f;
                if (motif == 1)
                {
                    // Sunk panel, with a carved, stepped medallion where it is the only one in view.
                    float r = Math.Min(field.Width, field.Height) * .3f;
                    if (figure && r > 12)
                    {
                        pen.Frame(field.Outline, rim, 0, q * .8f, body);
                        Medallion(cx, cy, r);
                        break;
                    }
                    foreach (var leaf in Leaves(field, rim * .8f))
                    {
                        pen.Frame(leaf.Outline, Math.Min(rim, leaf.Width * .12f), 0, q * .8f, body);
                        if (leaf.Width > 34 && r > 12) pen.Slab(leaf.Inset(rim * 2.2f).Outline, 0, q * .45f, 1.6f, quiet);
                    }
                }
                else if (motif == 2)
                {
                    // Tall slabs, the middle one inlaid.
                    int n = Math.Clamp((int)MathF.Round(field.Width / Math.Max(24, field.Height * .42f)), 1, 5);
                    if (n % 2 == 0) n++;
                    for (int i = 0; i < n; i++)
                    {
                        var cell = new Box2(field.X0 + field.Width * i / n + 1, field.Y0, field.X0 + field.Width * (i + 1) / n - 1, field.Y1);
                        bool mid = i * 2 + 1 == n;
                        pen.Slab(cell.Outline, 0, mid ? q * .8f : q * .5f, 1.5f, mid && accent ? inlay : quiet);
                        if (mid && cell.Width > 20) pen.Rib(Offset(cell.Steps(Math.Min(4, cell.Width * .1f)), 5), .9f, q * .7f, q * .8f + .8f, accent ? metal : body, closed: true);
                    }
                }
                else
                {
                    pen.Frame(field.Outline, rim * .8f, 0, q * .7f, body);
                    // Fret at both ends of the panel, turned toward the middle.
                    float f = Math.Min(Math.Min(field.Width * .17f, field.Height * .3f), 24);
                    if (figure && f > 9)
                        foreach (float s in new[] { -1f, 1f })
                            pen.Rib([new(cx + s * (field.Width * .5f - rim - 3), cy + f), new(cx + s * (field.Width * .5f - rim - 3 - f), cy + f),
                                new(cx + s * (field.Width * .5f - rim - 3 - f), cy - f * .45f), new(cx + s * (field.Width * .5f - rim - 3 - f * .42f), cy - f * .45f),
                                new(cx + s * (field.Width * .5f - rim - 3 - f * .42f), cy + f * .4f)], f * .11f, 0, q * .7f, accent ? metal : body);
                    if (accent && field.Width > 70) Medallion(cx, cy, Math.Min(field.Width, field.Height) * .26f);
                }
                break;
                void Medallion(float x, float y, float r)
                {
                    pen.Slab(new Box2(x - r, y - r, x + r, y + r).Steps(r * .2f), 0, q * .75f, 1.1f, body);
                    pen.Slab(new Box2(x - r * .68f, y - r * .68f, x + r * .68f, y + r * .68f).Steps(r * .14f), q * .7f, q * .7f + 1, .7f, accent ? inlay : quiet);
                    pen.Slab([new(x - r * .34f, y), new(x, y - r * .34f), new(x + r * .34f, y), new(x, y + r * .34f)], q * .7f + .8f, q + 1, .9f, metal);
                }
            }
            case "order_timber":
            {
                float beam = Math.Clamp(h * .05f, 3.4f, 6.5f);
                if (motif < 0)
                {
                    pen.Frame(b.Outline, Math.Min(rim, 3.2f), 0, q * .7f, body);
                    break;
                }
                if (motif == 1)
                {
                    // Battened boarding between two rails.
                    int n = Math.Max(3, (int)MathF.Round(w / 19));
                    if (accent) pen.Fill(b.Outline, .4f, inlay);
                    for (int i = 0; i <= n; i++)
                    {
                        float x = b.X0 + w * i / n;
                        pen.Slab(new Box2(Math.Max(b.X0, x - 1.7f), b.Y0, Math.Min(b.X1, x + 1.7f), b.Y1).Outline, 0, q * .62f, .5f, body);
                    }
                    foreach (float t in new[] { .02f, .7f, .98f })
                        pen.Slab(new Box2(b.X0 - 2, b.Y0 + h * t - beam * .5f, b.X1 + 2, b.Y0 + h * t + beam * .5f).Outline, 0, q, .7f, body);
                    break;
                }
                // The transom takes the lattice, the plaster under it is left to breathe.
                float sill = b.Y1 - Math.Clamp(h * .36f, 26, 74);
                pen.Slab(new Box2(b.X0 - 3, sill - beam, b.X1 + 3, sill).Outline, 0, q, .7f, body);
                var head = new Box2(b.X0, sill + 2.5f, b.X1, b.Y1);
                var paper = new Vector4(Vector3.Min(p.Light, Vector3.One) * .62f, .625f);
                if (accent) pen.Glass(head.Outline, new((head.X0 + head.X1) * .5f, head.Mid), .4f, new(paper.X, paper.Y, paper.Z), new(paper.X, paper.Y, paper.Z), .625f);
                else pen.Fill(head.Outline, .4f, quiet);
                pen.Frame(head.Outline, 2.6f, 0, q * .9f, body);
                float cell = head.Height / 3;
                int across = Math.Max(3, (int)MathF.Round(head.Width / cell));
                if (motif == 2)
                {
                    // Lozenges, all cut from the same diagonals.
                    across = Math.Max(2, (int)MathF.Round(head.Width / head.Height * 2));
                    float step = head.Width / across;
                    for (int i = 0; i < across; i++)
                    {
                        float x = head.X0 + step * i;
                        pen.Rib([new(x, head.Y0 + 2), new(x + step, head.Y1 - 2)], .75f, .3f, q * .55f, body);
                        pen.Rib([new(x, head.Y1 - 2), new(x + step, head.Y0 + 2)], .75f, .3f, q * .55f, body);
                    }
                }
                else
                {
                    for (int i = 1; i < across; i++)
                        pen.Rib([new(head.X0 + head.Width * i / across, head.Y0 + 2), new(head.X0 + head.Width * i / across, head.Y1 - 2)], .8f, .3f, q * .6f, body);
                    foreach (float t in new[] { .3f, .7f })
                        pen.Rib([new(head.X0 + 2, head.Y0 + head.Height * t), new(head.X1 - 2, head.Y0 + head.Height * t)], .8f, .3f, q * .52f, body);
                }
                break;
            }
            case "order_plate":
            {
                if (motif < 0)
                {
                    pen.Slab(b.Outline, 0, Math.Min(q, 2), .8f, quiet);
                    pen.Rivets(b.Inset(3.6f), 34, Math.Min(q, 2), 1.2f, metal, 5);
                    break;
                }
                float plate = Math.Min(q, 2.1f);
                float cx = (b.X0 + b.X1) * .5f, cy = (b.Y0 + b.Y1) * .5f;
                if (motif == 1 && !figure)
                {
                    // The braced frame without its braces: one plate behind a girt.
                    pen.Frame(b.Outline, rim, 0, q, body);
                    pen.Slab(b.Inset(rim + 1.5f).Outline, 0, plate * .8f, .8f, quiet);
                    float girt = b.Y0 + h * .62f;
                    pen.Slab(new Box2(b.X0 + rim * .5f, girt - rim * .7f, b.X1 - rim * .5f, girt + rim * .7f).Outline, 0, q * .8f, .7f, body);
                    pen.Rivets(new(b.X0 + rim * 2.4f, girt, b.X1 - rim * 2.4f, girt), 34, q * .8f, 1.1f, metal, 5);
                    break;
                }
                if (motif == 1)
                {
                    // Braced frame. The wall shows behind it.
                    pen.Frame(b.Outline, rim, 0, q, body);
                    float r = Math.Min(w, h) * .11f;
                    if (accent) Ground(b.Outline, rim, inlay);
                    foreach (float s in new[] { -1f, 1f })
                    foreach (float t in new[] { -1f, 1f })
                    {
                        var dir = Vector2.Normalize(new Vector2(s * (w * .5f - rim), t * (h * .5f - rim)));
                        pen.Rib([new Vector2(cx, cy) + dir * r, new(cx + s * (w * .5f - rim * .8f), cy + t * (h * .5f - rim * .8f))], rim * .5f, 0, q * .8f, body);
                    }
                    pen.Slab(Circle(cx, cy, r * 1.35f, 12), 0, q, .8f, body);
                    for (int i = 0; i < 6; i++)
                        pen.Stud(cx + MathF.Cos(i * MathF.PI / 3) * r, cy + MathF.Sin(i * MathF.PI / 3) * r, 1.1f, q, q + .8f, metal, 5);
                    break;
                }
                if (motif == 2)
                {
                    // Louvres under a plain plate.
                    float cut = b.Y0 + h * .42f;
                    var upper = b with { Y0 = cut + 1 };
                    pen.Slab(upper.Outline, 0, plate, .8f, accent ? inlay : quiet);
                    pen.Rivets(upper.Inset(3.6f), 34, plate, 1.2f, metal, 5);
                    var lower = b with { Y1 = cut - 1 };
                    pen.Fill(lower.Outline, .3f, p.Shade);
                    if (!figure)
                    {
                        pen.Slab(lower.Outline, 0, plate + .7f, .8f, body);
                        break;
                    }
                    pen.Frame(lower.Outline, rim * .8f, 0, q, body);
                    int n = Math.Clamp((int)((lower.Height - rim * 2) / 8), 2, 9);
                    for (int i = 0; i < n; i++)
                    {
                        float y = lower.Y0 + rim + (lower.Height - rim * 2) * (i + .5f) / n;
                        pen.Blade(lower.X0 + rim * .7f, lower.X1 - rim * .7f, y, (lower.Height - rim * 2) / n * .72f, .4f, q * .7f, body);
                    }
                    break;
                }
                // Lapped plates, two over one, with a porthole in the middle bay.
                float seam = b.Y0 + h * .4f;
                pen.Slab((b with { Y1 = seam + 2 }).Outline, 0, plate + .9f, .8f, quiet);
                foreach (var side in w > 70 ? new[] { b with { X1 = cx - .5f, Y0 = seam - 1 }, b with { X0 = cx + .5f, Y0 = seam - 1 } } : [b with { Y0 = seam - 1 }])
                {
                    pen.Slab(side.Outline, 0, plate, .8f, quiet);
                    pen.Rivets(side.Inset(3.6f), 30, plate, 1.2f, metal, 5);
                }
                pen.Rivets(new(b.X0 + 3.6f, seam - 4, b.X1 - 3.6f, seam - 4), 30, plate + .9f, 1.2f, metal, 5);
                if (accent)
                {
                    float r = Math.Min(w * .24f, h * .22f), y = b.Y0 + h * .68f;
                    pen.Fill(Circle(cx, y, r, 16), plate + .5f, inlay);
                    pen.Rib(Circle(cx, y, r, 16), Math.Max(1.6f, r * .16f), plate - .4f, plate + 1.6f, metal, closed: true);
                }
                break;
            }
            case "order_module":
            {
                float cut = Math.Min(14, Math.Min(w, h) * .16f), plate = Math.Min(q, 2.2f);
                if (motif < 0)
                {
                    pen.Slab(b.Cut(0, cut, 0, cut), 0, plate, 1, quiet);
                    break;
                }
                // The livery of the area runs through every bay at one height, and past the piers between them.
                if (h > 72 && w > 30)
                {
                    float line = b.Y1 - cut - 7;
                    pen.Fill(new Box2(b.X0 + 1.2f, line - 2.8f, b.X1 - 1.2f, line + 2.8f).Outline, plate + .45f, p.Inlay);
                    pen.Fill(new Box2(b.X0 + 1.2f, line - 5.2f, b.X1 - 1.2f, line - 4f).Outline, plate + .45f, p.Shade);
                }
                if (motif == 1)
                {
                    // Two plates with a service gap.
                    float seam = b.Y0 + h * .36f;
                    var lower = b with { Y1 = seam - 3 };
                    pen.Slab(lower.Cut(0, 0, cut, 0), 0, plate, 1, quiet);
                    pen.Slab((b with { Y0 = seam + 3 }).Cut(cut, 0, 0, cut), 0, plate, 1, accent ? inlay : quiet);
                    pen.Rib([new(b.X0 + 3, seam), new(b.X1 - 3, seam)], 1.5f, 0, 1.6f, metal);
                    int n = Math.Clamp((int)(lower.Height / 9), 2, 6);
                    float x1 = b.X1 - 6 - cut, x0 = Math.Max(b.X0 + 6, x1 - Math.Min(54, w * .45f));
                    for (int i = 0; i < n && lower.Height > 26; i++)
                        pen.Rib([new(x0, lower.Y0 + lower.Height * (i + 1) / (n + 1)), new(x1, lower.Y0 + lower.Height * (i + 1) / (n + 1))], 1.2f, plate - .4f, plate + .8f, p.Shade);
                    break;
                }
                if (motif == 2)
                {
                    // Narrow, wide, narrow.
                    float s = w * .24f;
                    pen.Slab((b with { X1 = b.X0 + s - 1 }).Cut(0, 0, 0, cut * .7f), 0, plate, 1, quiet);
                    pen.Slab((b with { X0 = b.X1 - s + 1 }).Cut(0, 0, cut * .7f, 0), 0, plate, 1, quiet);
                    var middle = b with { X0 = b.X0 + s + 1.5f, X1 = b.X1 - s - 1.5f };
                    pen.Slab(middle.Outline, 0, q, 1.4f, accent ? inlay : quiet);
                    if (middle.Height > 40)
                        pen.Rib([new(middle.X0 + 5, middle.Y1 - 9), new(middle.X1 - 5, middle.Y1 - 9)], 1.1f, q - .3f, q + .4f, accent ? p.Lamp : metal);
                    break;
                }
                var hull = b.Cut(0, cut, 0, cut);
                pen.Slab(hull, 0, plate, 1, quiet);
                pen.Rib(Offset(hull, 6), .8f, plate - .3f, plate + .7f, body, closed: true);
                var bay = b.Inset(Math.Min(w, h) * .2f);
                if (accent && bay.Width > 26 && bay.Height > 26)
                {
                    pen.Fill(Offset(bay.Cut(0, cut * .7f, 0, cut * .7f), 1), plate + .3f, inlay);
                    pen.Rib(bay.Cut(0, cut * .7f, 0, cut * .7f), 1.6f, plate - .2f, q + .6f, body, closed: true);
                    pen.Rib([new(bay.X0 + 6, bay.Y1 - 7), new(bay.X1 - 6 - cut * .7f, bay.Y1 - 7)], 1, plate, plate + 1, p.Lamp);
                }
                break;
            }
            case "order_deco":
            {
                if (motif < 0)
                {
                    pen.Frame(b.Outline, Math.Min(rim, 4), 0, q * .8f, body);
                    break;
                }
                float notch = Math.Clamp(Math.Min(w, h) * .055f, 4, 9);
                var outline = b.Steps(notch);
                if (accent) Ground(outline, 2, inlay);
                pen.Frame(outline, Math.Min(rim, notch * .8f), 0, q, body);
                pen.Rib(Offset(outline, notch * .8f + 3.4f), .75f, .2f, q * .55f, metal, closed: true);
                var inner = b.Inset(notch * 2.6f + 5);
                if (inner.Width < 16 || inner.Height < 24) break;
                float cx = (b.X0 + b.X1) * .5f;
                if (motif == 1)
                {
                    // Reeds that open into chevrons.
                    float spread = Math.Min(inner.Width * .5f, 26), knot = inner.Y0 + inner.Height * .62f;
                    if (!figure) knot = inner.Y1;
                    foreach (float s in new[] { -1f, 0, 1f })
                        pen.Rib([new(cx + s * 5, inner.Y0), new(cx + s * 5, knot)], 1.3f, .2f, q * .75f, s == 0 ? metal : body);
                    if (!figure) break;
                    for (int i = 0; i < 4; i++)
                    {
                        float y = knot + (inner.Y1 - knot - spread * .7f) * i / 3;
                        if (y + spread * .7f <= inner.Y1 + .1f)
                            pen.Rib([new(cx - spread, y + spread * .7f), new(cx, y), new(cx + spread, y + spread * .7f)], 1.4f, .2f, q * .7f, i % 2 == 0 ? metal : body);
                    }
                    break;
                }
                if (motif == 2 && !figure)
                {
                    // The panel a fan would stand on, stepped like the frame.
                    foreach (var leaf in Leaves(inner, notch * .6f))
                        pen.Slab(leaf.Steps(Math.Min(notch * .7f, leaf.Width * .12f)), 0, q * .5f, 1.2f, quiet);
                    break;
                }
                if (motif == 2)
                {
                    // A fan rising from the rail.
                    float r = Math.Min(inner.Width * .5f, inner.Height * .8f);
                    int rays = 9;
                    for (int i = 0; i <= rays; i++)
                    {
                        float a = MathF.PI * i / rays;
                        var dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
                        float reach = i % 2 == 0 ? r : r * .8f;
                        pen.Rib([new Vector2(cx, inner.Y0) + dir * r * .24f, new Vector2(cx, inner.Y0) + dir * reach], Math.Max(.9f, r * .02f), .2f, q * .7f, i % 2 == 0 ? metal : body);
                    }
                    pen.Rib(Arch(cx - r * .24f, cx + r * .24f, inner.Y0, r * .24f, 5, round: true), Math.Max(1.2f, r * .03f), .2f, q * .85f, metal);
                    break;
                }
                // Tall, plain and gilt: a second panel inside the first.
                var core = inner.Width > 44 ? new Box2(cx - inner.Width * .26f, inner.Y0, cx + inner.Width * .26f, inner.Y1) : inner;
                pen.Slab(core.Steps(notch * .7f), 0, q * .6f, 1.1f, accent ? body : quiet);
                if (figure) pen.Slab([new(cx - core.Width * .16f, core.Mid), new(cx, core.Mid - core.Width * .3f), new(cx + core.Width * .16f, core.Mid), new(cx, core.Mid + core.Width * .3f)], q * .5f, q * .6f + 1, .8f, metal);
                break;
            }
            case "order_organic":
            {
                if (motif < 0)
                {
                    pen.Frame(Round(b, Math.Min(w, h) * .3f), rim, 0, q * .8f, body);
                    break;
                }
                float cx = (b.X0 + b.X1) * .5f, cy = b.Mid;
                var glow = new Vector4(Vector3.Min(p.Light, Vector3.One) * .42f, .5f);
                if (motif == 1)
                {
                    // Ribs that sag between the piers.
                    int n = Math.Clamp((int)(h / 26), 2, 7);
                    for (int i = 0; i < n; i++)
                    {
                        float y = b.Y0 + h * (i + 1) / (n + 1), sag = Math.Min(10, h / n * .4f);
                        var path = Enumerable.Range(0, 9).Select(k => new Vector2(b.X0 - 3 + (w + 6) * k / 8, y - sag * MathF.Sin(MathF.PI * k / 8))).ToArray();
                        pen.Rib(path, Math.Min(3, h / n * .13f), 0, q * .9f, body);
                    }
                    if (accent) pen.Mound(Lens(cx, cy, Math.Min(w * .2f, 26), Math.Min(h * .32f, 46)), .4f, q, glow);
                    break;
                }
                if (!figure)
                {
                    // One skin drawn tight over the wall. A row of eyes would stare.
                    var hide = Round(b, Math.Min(w, h) * .3f);
                    pen.Fill(Offset(hide, rim * .5f), .4f, quiet);
                    pen.Frame(hide, rim, 0, q * .9f, body);
                    pen.Rib(Offset(hide, Math.Min(Math.Min(w, h) * .14f, 12)), 1, .3f, q * .6f, body, closed: true);
                    break;
                }
                int cells = motif == 2 ? 1 : Math.Clamp((int)MathF.Round(w / Math.Max(34, h * .5f)), 1, 4);
                for (int i = 0; i < cells; i++)
                {
                    float x = b.X0 + w * (i + .5f) / cells, half = Math.Min(w / cells * .47f, h * .62f);
                    var lens = Lens(x, cy, half, h * .5f);
                    bool lit = accent && i * 2 + 1 == cells;
                    pen.Fill(Offset(lens, rim * .5f), .4f, lit ? glow : quiet);
                    pen.Frame(lens, rim, 0, q, body);
                    pen.Rib(Offset(lens, Math.Min(half * .4f, 12)), 1, .3f, q * .6f, body, closed: true);
                }
                break;
            }
            default:
            {
                if (motif < 0)
                {
                    pen.Frame(b.Outline, Math.Min(rim, 3.4f), 0, q * .8f, body);
                    break;
                }
                float cx = (b.X0 + b.X1) * .5f;
                if (motif == 1)
                {
                    // Large bevelled tiles in one frame, set out from the centre line.
                    pen.Frame(b.Outline, rim, 0, q, body);
                    var inner = b.Inset(rim + 1.5f);
                    int n = Math.Clamp((int)MathF.Round(inner.Width / 27), 1, 7), m = Math.Clamp((int)MathF.Round(inner.Height / (inner.Width / n)), 1, 7);
                    if (n % 2 == 0) n++;
                    for (int i = 0; i < n; i++)
                    for (int j = 0; j < m; j++)
                    {
                        bool diamond = Math.Abs(i - (n - 1) * .5f) / n + Math.Abs(j - (m - 1) * .5f) / m < .34f;
                        pen.Slab(new Box2(inner.X0 + inner.Width * i / n + .5f, inner.Y0 + inner.Height * j / m + .5f, inner.X0 + inner.Width * (i + 1) / n - .5f, inner.Y0 + inner.Height * (j + 1) / m - .5f).Outline,
                            0, q * .55f, 1.2f, accent && diamond ? inlay : quiet);
                    }
                    break;
                }
                if (motif == 2 && !figure)
                {
                    // The long panel alone, under a plain course.
                    float course = b.Y1 - Math.Clamp(h * .14f, 9, 20);
                    pen.Slab((b with { Y0 = course }).Outline, 0, q * .55f, 1.2f, quiet);
                    var panel = b with { Y1 = course - 3 };
                    pen.Frame(panel.Outline, rim * .8f, 0, q * .8f, body);
                    pen.Rib(Offset(panel.Outline, rim * 1.6f), .7f, .3f, q * .5f, metal, closed: true);
                    break;
                }
                if (motif == 2)
                {
                    // An oculus over a long panel.
                    float r = Math.Min(w * .3f, h * .2f), cy = b.Y1 - r - 2;
                    if (accent) pen.Fill(Circle(cx, cy, r, 20), .45f, inlay);
                    pen.Rib(Circle(cx, cy, r, 20), rim * .6f, 0, q, body, closed: true);
                    pen.Rib(Circle(cx, cy, r * .72f, 16), .8f, .2f, q * .6f, metal, closed: true);
                    pen.Frame((b with { Y1 = cy - r - rim - 4 }).Outline, rim * .8f, 0, q * .8f, body);
                    break;
                }
                // Round-headed niches.
                int arches = Math.Clamp((int)MathF.Round(w / Math.Max(34, h * .6f)), 1, 4);
                for (int i = 0; i < arches; i++)
                {
                    float x0 = b.X0 + w * i / arches + 1.5f, x1 = b.X0 + w * (i + 1) / arches - 1.5f, rise = Math.Min((x1 - x0) * .5f, h * .45f);
                    Vector2[] niche = [new(x0, b.Y0), new(x1, b.Y0), .. Arch(x0, x1, b.Y1 - rise, rise, 6, round: true).Reverse()];
                    if (accent) Ground(niche, rim * .7f, inlay);
                    pen.Frame(niche, rim, 0, q, body);
                    pen.Rib(Offset(niche, rim * 1.6f), .7f, .3f, q * .5f, metal, closed: true);
                }
                break;
            }
        }
    }

    // A wide field without an emblem is divided like a triptych, for a large blank sheet has no scale.
    private static Box2[] Leaves(Box2 b, float gap)
    {
        if (b.Width < 104 || b.Width < b.Height * .8f) return [b];
        float side = b.Width * .25f;
        return [b with { X1 = b.X0 + side - gap }, b with { X0 = b.X0 + side + gap, X1 = b.X1 - side - gap }, b with { X0 = b.X1 - side + gap }];
    }

    // A long, low field is set out as a frieze: equal parts from end to end, so the eye can follow it down a corridor.
    private static void BuildBand(OrderPen pen, string order, Box2 b, float q, OrderPaint p, bool accent, bool figure)
    {
        float w = b.Width, h = b.Height, cx = (b.X0 + b.X1) * .5f, cy = b.Mid, rim = Math.Clamp(h * .07f, 2, 4);
        Vector4 body = p.Body, metal = p.Fitting, inlay = p.Inlay, quiet = new(p.Wall * .74f, .75f);
        // Always an odd number, so that there is a middle.
        int Parts(float pitch, int most)
        {
            int n = Math.Clamp((int)MathF.Round(w / pitch), 1, most);
            return n % 2 == 0 ? n + 1 : n;
        }
        switch (order)
        {
            case "order_gothic":
            {
                int n = Parts(Math.Max(20, h * .6f), 13);
                float pitch = w / n;
                for (int i = 0; i < n; i++)
                {
                    var arch = Pointed(b.X0 + pitch * i + 1.2f, b.X0 + pitch * (i + 1) - 1.2f, b.Y0, b.Y1, Math.Min(pitch * .8f, h * .55f), out _);
                    if (accent && i % 2 == 0) pen.Fill(Offset(arch, rim * .5f), .45f, inlay);
                    pen.Frame(arch, rim * .8f, 0, q * .85f, body);
                }
                break;
            }
            case "order_masonry":
            {
                // Long stones either side of a carved tablet.
                int n = Parts(h * 1.7f, 7);
                if (!figure)
                {
                    if (n == 1) n = 3;
                    for (int i = 0; i < n; i++)
                        pen.Slab(new Box2(b.X0 + w * i / n + .7f, b.Y0, b.X0 + w * (i + 1) / n - .7f, b.Y1).Outline, 0, q * .55f, 1.6f, quiet);
                    break;
                }
                float tablet = Math.Min(h * 1.15f, w * .3f), side = (w - tablet) / Math.Max(1, n - 1);
                if (n == 1) { n = 3; side = (w - tablet) * .5f; }
                for (int i = 0; i < n - 1; i++)
                {
                    float x = b.X0 + side * i + (i * 2 >= n - 1 ? tablet : 0);
                    pen.Slab(new Box2(x + .7f, b.Y0, x + side - .7f, b.Y1).Outline, 0, q * .55f, 1.6f, quiet);
                }
                var mid = new Box2(cx - tablet * .5f + .7f, b.Y0, cx + tablet * .5f - .7f, b.Y1);
                pen.Slab(mid.Outline, 0, q * .85f, 1.4f, accent ? inlay : body);
                float f = Math.Min(mid.Width, h) * .5f - 4;
                if (f > 7) pen.Rib(new Box2(cx - f, cy - f, cx + f, cy + f).Steps(f * .24f), Math.Max(.9f, f * .06f), q * .6f, q * .85f + .8f, accent ? metal : quiet, closed: true);
                break;
            }
            case "order_timber":
            {
                pen.Frame(b.Outline, 2.8f, 0, q, body);
                int n = Parts(Math.Max(18, h * .9f), 13);
                for (int i = 0; i < n; i++)
                {
                    float x = b.X0 + w * i / n;
                    if (accent && i % 2 == 1) pen.Fill(new Box2(x, b.Y0 + 2, x + w / n, b.Y1 - 2).Outline, .4f, inlay);
                    if (i > 0) pen.Rib([new(x, b.Y0 + 2), new(x, b.Y1 - 2)], 1.2f, 0, q * .75f, body);
                }
                if (h > 26) pen.Rib([new(b.X0 + 2, b.Y1 - h * .3f), new(b.X1 - 2, b.Y1 - h * .3f)], 1, 0, q * .6f, body);
                break;
            }
            case "order_plate":
            {
                // Boiler plates under riveted straps.
                int n = Parts(Math.Max(44, h * 1.35f), 9);
                float plate = Math.Min(q, 2.1f), strap = Math.Clamp(h * .07f, 2.4f, 4);
                for (int i = 0; i < n; i++)
                    pen.Slab(new Box2(b.X0 + w * i / n + .4f, b.Y0, b.X0 + w * (i + 1) / n - .4f, b.Y1).Outline, 0, plate, .8f, accent && i * 2 + 1 == n ? inlay : quiet);
                for (int i = 0; i <= n; i++)
                {
                    float x = Math.Clamp(b.X0 + w * i / n, b.X0 + strap, b.X1 - strap);
                    pen.Slab(new Box2(x - strap, b.Y0, x + strap, b.Y1).Outline, 0, plate + 1, .7f, body);
                    int rivets = Math.Max(2, (int)MathF.Round(h / 17));
                    for (int j = 0; j < rivets; j++)
                        pen.Stud(x, b.Y0 + h * (j + .5f) / rivets, 1.15f, plate + 1, plate + 1.8f, metal, 5);
                }
                break;
            }
            case "order_module":
            {
                // One long plate between two grilles.
                float cut = Math.Min(10, h * .2f), plate = Math.Min(q, 2.2f), end = Math.Min(Math.Clamp(h * .8f, 22, 54), w * .22f);
                foreach (int side in new[] { -1, 1 })
                {
                    var box = side < 0 ? b with { X1 = b.X0 + end - 1.5f } : b with { X0 = b.X1 - end + 1.5f };
                    pen.Slab(side < 0 ? box.Cut(0, 0, 0, cut) : box.Cut(0, cut, 0, 0), 0, plate, 1, body);
                    int slots = Math.Clamp((int)((h - 12) / 6), 1, 6);
                    for (int i = 0; i < slots; i++)
                    {
                        float y = b.Y0 + 6 + (h - 12) * (i + .5f) / slots;
                        pen.Rib([new(box.X0 + 5 + (side < 0 ? cut * .3f : 0), y), new(box.X1 - 5 - (side > 0 ? cut * .3f : 0), y)], 1.1f, plate - .4f, plate + .7f, p.Shade);
                    }
                }
                var middle = b with { X0 = b.X0 + end + 1.5f, X1 = b.X1 - end - 1.5f };
                int parts = Math.Clamp((int)MathF.Round(middle.Width / (h * 2.6f)), 1, 4);
                for (int i = 0; i < parts; i++)
                {
                    var box = new Box2(middle.X0 + middle.Width * i / parts + (i > 0 ? 1.5f : 0), b.Y0, middle.X0 + middle.Width * (i + 1) / parts - (i + 1 < parts ? 1.5f : 0), b.Y1);
                    pen.Slab(box.Outline, 0, plate, 1, quiet);
                }
                float line = h > 40 ? b.Y1 - 9 : cy;
                pen.Fill(new Box2(middle.X0 + 1.2f, line - 2.2f, middle.X1 - 1.2f, line + 2.2f).Outline, plate + .45f, inlay);
                if (accent) pen.Rib([new(middle.X0 + 6, b.Y0 + 7), new(middle.X1 - 6, b.Y0 + 7)], 1, plate, plate + 1, p.Lamp);
                break;
            }
            case "order_deco":
            {
                float notch = Math.Clamp(h * .07f, 2.4f, 6), r = Math.Min(h * .36f, w * .12f);
                var outline = b.Steps(notch);
                if (accent) pen.Fill(Offset(outline, 1.5f), .45f, inlay);
                pen.Frame(outline, Math.Min(rim, notch * .9f), 0, q, body);
                if (r < 5) break;
                if (!figure)
                {
                    // Lines of speed from end to end.
                    for (int i = -1; i <= 1; i++)
                    {
                        float reach = w * .5f - notch * 3 - (i == 0 ? 4 : 4 + w * .09f);
                        if (reach > 8) pen.Rib([new(cx - reach, cy + i * r * .52f), new(cx + reach, cy + i * r * .52f)], Math.Max(.9f, h * .018f), .2f, q * .7f, i == 0 ? metal : body);
                    }
                    break;
                }
                pen.Slab([new(cx - r, cy), new(cx, cy - r), new(cx + r, cy), new(cx, cy + r)], 0, q * .8f, 1, metal);
                // Lines of speed run from the middle and shorten towards the edges.
                foreach (int side in new[] { -1, 1 })
                for (int i = -1; i <= 1; i++)
                {
                    float from = r * (i == 0 ? 1.35f : .95f) + 3, to = w * .5f - notch * 3 - (i == 0 ? 4 : 4 + w * .09f);
                    if (to > from + 8) pen.Rib([new(cx + side * from, cy + i * r * .52f), new(cx + side * to, cy + i * r * .52f)], Math.Max(.9f, h * .018f), .2f, q * .7f, i == 0 ? metal : body);
                }
                break;
            }
            case "order_organic":
            {
                int n = Parts(Math.Max(24, h * 1.1f), 11);
                for (int i = 0; i < n; i++)
                {
                    var lens = Lens(b.X0 + w * (i + .5f) / n, cy, w / n * .48f, h * (i % 2 == 0 ? .5f : .38f));
                    pen.Fill(Offset(lens, rim * .5f), .4f, accent && i % 2 == 0 ? inlay : quiet);
                    pen.Frame(lens, rim, 0, q * .9f, body);
                }
                break;
            }
            default:
            {
                pen.Frame(b.Outline, rim, 0, q, body);
                var inner = b.Inset(rim + 1.2f);
                int rows = h > 44 ? 2 : 1, n = Math.Clamp((int)MathF.Round(inner.Width / (inner.Height / rows)), 3, 17);
                if (n % 2 == 0) n--;
                for (int i = 0; i < n; i++)
                for (int j = 0; j < rows; j++)
                    pen.Slab(new Box2(inner.X0 + inner.Width * i / n + .5f, inner.Y0 + inner.Height * j / rows + .5f, inner.X0 + inner.Width * (i + 1) / n - .5f, inner.Y0 + inner.Height * (j + 1) / rows - .5f).Outline,
                        0, q * .55f, 1.2f, (accent ? (i + j + n / 2) % 2 == 0 : j == rows - 1 && Math.Abs(i - n / 2) % 4 == 0) ? inlay : quiet);
                break;
            }
        }
    }

    // ---- Outlines on the wall -------------------------------------------------------------------

    private readonly record struct Box2(float X0, float Y0, float X1, float Y1)
    {
        public float Width => X1 - X0;
        public float Height => Y1 - Y0;
        public float Mid => (Y0 + Y1) * .5f;
        public Vector2[] Outline => [new(X0, Y0), new(X1, Y0), new(X1, Y1), new(X0, Y1)];
        public Box2 Inset(float by) => new(X0 + by, Y0 + by, X1 - by, Y1 - by);

        /// <summary>Corners taken off at 45 degrees: bottom left, bottom right, top right, top left.</summary>
        public Vector2[] Cut(float a, float b, float c, float d)
        {
            var p = new List<Vector2>(8);
            float most = Math.Min(Width, Height) * .45f;
            (a, b, c, d) = (Math.Min(a, most), Math.Min(b, most), Math.Min(c, most), Math.Min(d, most));
            if (a > .5f) { p.Add(new(X0, Y0 + a)); p.Add(new(X0 + a, Y0)); } else p.Add(new(X0, Y0));
            if (b > .5f) { p.Add(new(X1 - b, Y0)); p.Add(new(X1, Y0 + b)); } else p.Add(new(X1, Y0));
            if (c > .5f) { p.Add(new(X1, Y1 - c)); p.Add(new(X1 - c, Y1)); } else p.Add(new(X1, Y1));
            if (d > .5f) { p.Add(new(X0 + d, Y1)); p.Add(new(X0, Y1 - d)); } else p.Add(new(X0, Y1));
            return [.. p];
        }

        /// <summary>Every corner set back in two steps.</summary>
        public Vector2[] Steps(float c) =>
        [
            new(X0 + 2 * c, Y0), new(X1 - 2 * c, Y0), new(X1 - 2 * c, Y0 + c), new(X1 - c, Y0 + c), new(X1 - c, Y0 + 2 * c), new(X1, Y0 + 2 * c),
            new(X1, Y1 - 2 * c), new(X1 - c, Y1 - 2 * c), new(X1 - c, Y1 - c), new(X1 - 2 * c, Y1 - c), new(X1 - 2 * c, Y1),
            new(X0 + 2 * c, Y1), new(X0 + 2 * c, Y1 - c), new(X0 + c, Y1 - c), new(X0 + c, Y1 - 2 * c), new(X0, Y1 - 2 * c),
            new(X0, Y0 + 2 * c), new(X0 + c, Y0 + 2 * c), new(X0 + c, Y0 + c), new(X0 + 2 * c, Y0 + c),
        ];
    }

    private static Vector2[] Offset(Vector2[] poly, float by)
    {
        int n = poly.Length;
        var result = new Vector2[n];
        for (int i = 0; i < n; i++)
        {
            Vector2 a = poly[i] - poly[(i + n - 1) % n], b = poly[(i + 1) % n] - poly[i];
            a = Vector2.Normalize(new(-a.Y, a.X));
            b = Vector2.Normalize(new(-b.Y, b.X));
            result[i] = poly[i] + (a + b) * (by / Math.Max(.35f, 1 + Vector2.Dot(a, b)));
        }
        return result;
    }

    // Half a pointed or a round arch on each side of the crown, left to right.
    private static Vector2[] Arch(float x0, float x1, float y, float rise, int steps, bool round = false)
    {
        float w = x1 - x0, cx = (x0 + x1) * .5f;
        var path = new Vector2[steps * 2 + 1];
        if (round)
        {
            for (int i = 0; i < path.Length; i++)
            {
                float a = MathF.PI * (1 - i / (float)(path.Length - 1));
                path[i] = new(cx + MathF.Cos(a) * w * .5f, y + MathF.Sin(a) * rise);
            }
            return path;
        }
        // Two true arcs meet in a point only on a tall arch. A low one is that shape pressed flat, or it would dip in the middle.
        float tall = Math.Max(rise, w * .612f), press = rise / tall;
        float r = (w * w * .25f + tall * tall) / w, sweep = MathF.Asin(Math.Min(1, tall / r));
        for (int i = 0; i <= steps; i++)
        {
            float a = sweep * i / steps;
            var p = new Vector2(x0 + r - r * MathF.Cos(a), y + r * MathF.Sin(a) * press);
            path[i] = p;
            path[^(i + 1)] = new(x0 + x1 - p.X, p.Y);
        }
        path[steps] = new(cx, y + rise);
        return path;
    }

    private static Vector2[] Pointed(float x0, float x1, float y0, float y1, float rise, out Func<float, float> top)
    {
        var head = Arch(x0, x1, y1 - rise, rise, 5);
        top = x =>
        {
            for (int i = 1; i < head.Length; i++)
                if (x <= head[i].X) return head[i - 1].Y + (head[i].Y - head[i - 1].Y) * Math.Clamp((x - head[i - 1].X) / Math.Max(.001f, head[i].X - head[i - 1].X), 0, 1);
            return head[^1].Y;
        };
        return [new(x0, y0), new(x1, y0), .. head.Reverse()];
    }

    private static Vector2[] Circle(float x, float y, float r, int n)
    {
        var p = new Vector2[n];
        for (int i = 0; i < n; i++) p[i] = new(x + MathF.Cos(MathF.Tau * i / n) * r, y + MathF.Sin(MathF.Tau * i / n) * r);
        return p;
    }

    // A pointed lens on its long axis.
    private static Vector2[] Lens(float x, float y, float half, float tall)
    {
        const int n = 6;
        var p = new Vector2[n * 2];
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)n;
            float s = MathF.Pow(MathF.Sin(MathF.PI * t), .8f);
            p[i] = new(x + half * s, y - tall + 2 * tall * t);
            p[i + n] = new(x - half * s, y + tall - 2 * tall * t);
        }
        return p;
    }

    private static Vector2[] Round(Box2 b, float r)
    {
        var p = new List<Vector2>();
        void Corner(float x, float y, float from)
        {
            for (int i = 0; i <= 3; i++)
            {
                float a = from + MathF.PI * .5f * i / 3;
                p.Add(new(x + MathF.Cos(a) * r, y + MathF.Sin(a) * r));
            }
        }
        Corner(b.X1 - r, b.Y0 + r, -MathF.PI * .5f);
        Corner(b.X1 - r, b.Y1 - r, 0);
        Corner(b.X0 + r, b.Y1 - r, MathF.PI * .5f);
        Corner(b.X0 + r, b.Y0 + r, MathF.PI);
        return [.. p];
    }

    // ---- Drawing on the wall --------------------------------------------------------------------

    /// <summary>Draws in wall coordinates: along the wall, up, and out into the room.</summary>
    private sealed class OrderPen(DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 normal, float uv, (Vector3 Along, Vector3 Normal)? turn)
    {
        private Vector3 At(Vector2 p, float d) => origin + right * p.X + Vector3.UnitZ * p.Y + normal * d;

        /// <summary>Lofts a closed outline through a series of insets, from the outside in.</summary>
        public void Rings(Vector2[] poly, (float In, float D)[] section, Vector4 color)
        {
            int n = poly.Length;
            var ring = Offset(poly, section[0].In);
            float v = 0;
            for (int s = 1; s < section.Length; s++)
            {
                var next = Offset(poly, section[s].In);
                float run = section[s].In - section[s - 1].In, climb = section[s].D - section[s - 1].D, step = MathF.Sqrt(run * run + climb * climb) * uv;
                for (int i = 0; i < n; i++)
                {
                    int j = (i + 1) % n;
                    var e = Vector2.Normalize(poly[j] - poly[i]);
                    var hint = (right * -e.Y + Vector3.UnitZ * e.X) * -climb + normal * run;
                    float a0 = Vector2.Dot(ring[i], e) * uv, a1 = Vector2.Dot(ring[j], e) * uv, b0 = Vector2.Dot(next[i], e) * uv, b1 = Vector2.Dot(next[j], e) * uv;
                    AddFlatQuad(mesh, At(ring[i], section[s - 1].D), At(ring[j], section[s - 1].D), At(next[j], section[s].D), At(next[i], section[s].D), hint,
                        new(a0, v), new(a1, v), new(b1, v + step), new(b0, v + step), color);
                }
                ring = next;
                v += step;
            }
        }

        public void Fill(Vector2[] poly, float d, Vector4 color)
        {
            // The grain runs the long way.
            Vector2 size = poly.Aggregate(Vector2.Max) - poly.Aggregate(Vector2.Min);
            bool tall = size.Y > size.X;
            Vector2 Uv(Vector2 v) => (tall ? new(v.Y, v.X) : v) * uv;
            if (poly.Length == 4)
            {
                AddFlatQuad(mesh, At(poly[0], d), At(poly[1], d), At(poly[2], d), At(poly[3], d), normal, Uv(poly[0]), Uv(poly[1]), Uv(poly[2]), Uv(poly[3]), color);
                return;
            }
            foreach (var (a, b, c) in TriangulateSimplePolygon2D(poly))
                AddTriangle(mesh, At(poly[a], d), At(poly[b], d), At(poly[c], d), normal, normal, normal, Uv(poly[a]), Uv(poly[b]), Uv(poly[c]), color, color, color);
        }

        /// <summary>Glass with one picture across the whole opening.</summary>
        public void Glass(Vector2[] outline, Vector2 heart, float d, Vector3 rim, Vector3 glow, float finish)
        {
            Vector2 min = outline.Aggregate(Vector2.Min), size = outline.Aggregate(Vector2.Max) - min;
            Vector2 Uv(Vector2 v) => (v - min) / size;
            for (int i = 0; i < outline.Length; i++)
            {
                Vector2 a = outline[i], b = outline[(i + 1) % outline.Length];
                AddTriangle(mesh, At(a, d), At(b, d), At(heart, d), normal, normal, normal, Uv(a), Uv(b), Uv(heart), new(rim, finish), new(rim, finish), new(glow, finish));
            }
        }

        /// <summary>A face whose colour changes from point to point. It is divided into rings about <paramref name="heart"/>, and may swell.</summary>
        public void Shade(Vector2[] outline, Vector2 heart, float d, int rings, Func<Vector2, Vector4> paint, Func<float, float>? swell = null)
        {
            Vector3 Point(Vector2 v, float t) => At(v, swell?.Invoke(t) ?? d);
            for (int k = 0; k < rings; k++)
            {
                float t0 = 1 - k / (float)rings, t1 = 1 - (k + 1) / (float)rings;
                for (int i = 0; i < outline.Length; i++)
                {
                    Vector2 a = Vector2.Lerp(heart, outline[i], t0), b = Vector2.Lerp(heart, outline[(i + 1) % outline.Length], t0);
                    Vector2 c = Vector2.Lerp(heart, outline[(i + 1) % outline.Length], t1), e = Vector2.Lerp(heart, outline[i], t1);
                    Vector3 pa = Point(a, t0), pb = Point(b, t0), pc = Point(c, t1), pe = Point(e, t1);
                    var n = Vector3.Cross(pb - pa, pe - pa);
                    if (k == rings - 1) n = Vector3.Cross(pb - pa, pc - pa);
                    if (n.LengthSquared() < 1e-9f) continue;
                    n = Vector3.Normalize(n);
                    if (Vector3.Dot(n, normal) < 0) n = -n;
                    AddTriangle(mesh, pa, pb, pc, n, n, n, a * uv, b * uv, c * uv, paint(a), paint(b), paint(c));
                    if (k < rings - 1) AddTriangle(mesh, pa, pc, pe, n, n, n, a * uv, c * uv, e * uv, paint(a), paint(c), paint(e));
                }
            }
        }

        /// <summary>Four points at any depth: along the wall, up, and out. The last two may coincide.</summary>
        public void Sheet(Vector4 color, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            Vector3 To(Vector3 v) => At(new(v.X, v.Y), v.Z);
            Vector2 Uv(Vector3 v) => new Vector2(v.X, v.Y + v.Z) * uv;
            Vector3 pa = To(a), pb = To(b), pc = To(c), pd = To(d), n = Vector3.Cross(pb - pa, pc - pa);
            if (n.LengthSquared() < 1e-9f) return;
            n = Vector3.Normalize(n);
            if (Vector3.Dot(n, normal) < -.001f || (Math.Abs(Vector3.Dot(n, normal)) <= .001f && n.Z > 0)) n = -n;
            AddTriangle(mesh, pa, pb, pc, n, n, n, Uv(a), Uv(b), Uv(c), color, color, color);
            if (Vector3.DistanceSquared(pc, pd) > 1e-6f) AddTriangle(mesh, pa, pc, pd, n, n, n, Uv(a), Uv(c), Uv(d), color, color, color);
        }

        /// <summary>A plate with a worked edge.</summary>
        public void Slab(Vector2[] poly, float back, float front, float chamfer, Vector4 color)
        {
            chamfer = Math.Min(chamfer, (front - back) * .8f);
            Rings(poly, [(0, back), (0, front - chamfer), (chamfer, front)], color);
            Fill(Offset(poly, chamfer), front, color);
        }

        /// <summary>A soft swelling, for shells and pods.</summary>
        public void Mound(Vector2[] poly, float back, float front, Vector4 color)
        {
            var mid = poly.Aggregate(Vector2.Zero, (a, b) => a + b) / poly.Length;
            Vector2[] Scale(float s) => Array.ConvertAll(poly, p => mid + (p - mid) * s);
            (float S, float D)[] rings = [(1, 0), (.86f, .5f), (.6f, .84f), (.3f, 1)];
            for (int r = 1; r < rings.Length; r++)
            {
                Vector2[] a = Scale(rings[r - 1].S), b = Scale(rings[r].S);
                float da = back + (front - back) * rings[r - 1].D, db = back + (front - back) * rings[r].D;
                for (int i = 0; i < poly.Length; i++)
                {
                    int j = (i + 1) % poly.Length;
                    AddFlatQuad(mesh, At(a[i], da), At(a[j], da), At(b[j], db), At(b[i], db), normal, a[i] * uv, a[j] * uv, b[j] * uv, b[i] * uv, color);
                }
            }
            Fill(Scale(rings[^1].S), front, color);
        }

        /// <summary>A moulding that follows an outline: a raised fillet, a hollow and an inner bead.</summary>
        public void Frame(Vector2[] poly, float width, float back, float front, Vector4 color) =>
            Rings(poly, [(0, back), (0, back + (front - back) * .72f), (width * .16f, front), (width * .44f, front), (width * .62f, back + (front - back) * .42f),
                (width * .84f, back + (front - back) * .5f), (width, back)], color);

        /// <summary>A bar with splayed sides that follows a path, mitred at each bend.</summary>
        public void Rib(Vector2[] path, float half, float back, float front, Vector4 color, bool closed = false)
        {
            int n = path.Length;
            var side = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                Vector2 a = i > 0 || closed ? path[i] - path[(i + n - 1) % n] : path[1] - path[0], b = i < n - 1 || closed ? path[(i + 1) % n] - path[i] : path[^1] - path[^2];
                a = Vector2.Normalize(new(-a.Y, a.X));
                b = Vector2.Normalize(new(-b.Y, b.X));
                side[i] = (a + b) / Math.Max(.4f, 1 + Vector2.Dot(a, b));
            }
            (float S, float D)[] cut = [(1, back), (.55f, front), (-.55f, front), (-1, back)];
            float run = 0;
            for (int i = 0; i < (closed ? n : n - 1); i++)
            {
                int j = (i + 1) % n;
                float next = run + Vector2.Distance(path[i], path[j]) * uv;
                var left = side[i] + side[j];
                for (int k = 1; k < cut.Length; k++)
                {
                    var hint = k == 2 ? normal : (right * left.X + Vector3.UnitZ * left.Y) * (k == 1 ? 1 : -1) + normal * .3f;
                    AddFlatQuad(mesh, At(path[i] + side[i] * half * cut[k - 1].S, cut[k - 1].D), At(path[j] + side[j] * half * cut[k - 1].S, cut[k - 1].D),
                        At(path[j] + side[j] * half * cut[k].S, cut[k].D), At(path[i] + side[i] * half * cut[k].S, cut[k].D), hint,
                        new(run, k * half * uv), new(next, k * half * uv), new(next, (k + 1) * half * uv), new(run, (k + 1) * half * uv), color);
                }
                run = next;
            }
            if (closed) return;
            foreach (int i in new[] { 0, n - 1 })
            {
                var d = i == 0 ? path[0] - path[1] : path[^1] - path[^2];
                AddFlatQuad(mesh, At(path[i] + side[i] * half, back), At(path[i] + side[i] * half * .55f, front), At(path[i] - side[i] * half * .55f, front), At(path[i] - side[i] * half, back),
                    right * d.X + Vector3.UnitZ * d.Y, default, new(uv, 0), new(uv, uv), new(0, uv), color);
            }
        }

        /// <summary>One louvre, tilted so that it sheds water.</summary>
        public void Blade(float x0, float x1, float y, float tall, float back, float front, Vector4 color)
        {
            Vector3 a = At(new(x0, y - tall * .5f), front), b = At(new(x1, y - tall * .5f), front), c = At(new(x1, y + tall * .5f), back), d = At(new(x0, y + tall * .5f), back);
            AddFlatQuad(mesh, a, b, c, d, normal + Vector3.UnitZ * .4f, new(x0 * uv, 0), new(x1 * uv, 0), new(x1 * uv, tall * uv), new(x0 * uv, tall * uv), color);
            AddFlatQuad(mesh, a, b, At(new(x1, y - tall * .5f), back), At(new(x0, y - tall * .5f), back), -Vector3.UnitZ, new(x0 * uv, 0), new(x1 * uv, 0), new(x1 * uv, front * uv), new(x0 * uv, front * uv), color);
        }

        public void Stud(float x, float y, float r, float back, float front, Vector4 color, int sides = 6)
        {
            var foot = Circle(x, y, r, sides);
            var cap = Circle(x, y, r * .55f, sides);
            for (int i = 0; i < sides; i++)
            {
                int j = (i + 1) % sides;
                var e = (foot[i] + foot[j]) * .5f - new Vector2(x, y);
                AddFlatQuad(mesh, At(foot[i], back), At(foot[j], back), At(cap[j], front), At(cap[i], front), right * e.X + Vector3.UnitZ * e.Y + normal * r * .5f,
                    foot[i] * uv, foot[j] * uv, cap[j] * uv, cap[i] * uv, color);
            }
            Fill(cap, front, color);
        }

        /// <summary>Rivets round a rectangle, or along a line when it has no height.</summary>
        public void Rivets(Box2 b, float pitch, float depth, float metalRadius, Vector4 color, int sides)
        {
            if (b.Width < 4) return;
            int n = Math.Max(1, (int)MathF.Round(b.Width / pitch)), m = Math.Max(1, (int)MathF.Round(b.Height / pitch));
            for (int i = 0; i <= n; i++)
            {
                Stud(b.X0 + b.Width * i / n, b.Y0, metalRadius, depth, depth + metalRadius * .7f, color, sides);
                if (b.Height > 4) Stud(b.X0 + b.Width * i / n, b.Y1, metalRadius, depth, depth + metalRadius * .7f, color, sides);
            }
            if (b.Height <= 4) return;
            for (int i = 1; i < m; i++)
            {
                Stud(b.X0, b.Y0 + b.Height * i / m, metalRadius, depth, depth + metalRadius * .7f, color, sides);
                Stud(b.X1, b.Y0 + b.Height * i / m, metalRadius, depth, depth + metalRadius * .7f, color, sides);
            }
        }

        /// <summary>The course between two storeys of a tall wall. It runs from pier to pier.</summary>
        public void Ledge(string order, float x0, float x1, float y, float q, OrderPaint p)
        {
            var c = order == "order_plate" ? p.Fitting : p.Body;
            (float Y, float D)[] cut = [(-5, 0), (-5, q * .5f), (-1.6f, q * .6f), (-.6f, q), (3.4f, q), (5, 0)];
            for (int i = 1; i < cut.Length; i++)
                AddFlatQuad(mesh, At(new(x0, y + cut[i - 1].Y), cut[i - 1].D), At(new(x1, y + cut[i - 1].Y), cut[i - 1].D), At(new(x1, y + cut[i].Y), cut[i].D), At(new(x0, y + cut[i].Y), cut[i].D),
                    normal * (cut[i].Y - cut[i - 1].Y) + Vector3.UnitZ * (cut[i - 1].D - cut[i].D) + normal * .001f,
                    new(x0 * uv, i * 3 * uv), new(x1 * uv, i * 3 * uv), new(x1 * uv, (i + 1) * 3 * uv), new(x0 * uv, (i + 1) * 3 * uv), c);
        }

        // ---- Piers: half a plan from the wall to the centre line, drawn through a series of levels --------

        /// <summary>A flat strip on the face of a pier, on both walls when it stands on a corner.</summary>
        public void Strip(float half, float z0, float z1, float d, Vector4 color)
        {
            if (turn is not { } t)
            {
                Fill([new(-half, z0), new(half, z0), new(half, z1), new(-half, z1)], d, color);
                return;
            }
            var mitre = (normal + t.Normal) / (1 + Vector3.Dot(normal, t.Normal));
            foreach (var (n, back) in new[] { (normal, -right), (t.Normal, t.Along) })
            {
                Vector3 a = origin + mitre * d, b = origin + back * half + n * d;
                AddFlatQuad(mesh, a + Vector3.UnitZ * z0, b + Vector3.UnitZ * z0, b + Vector3.UnitZ * z1, a + Vector3.UnitZ * z1, n, new(0, z0 * uv), new(half * uv, z0 * uv), new(half * uv, z1 * uv), new(0, z1 * uv), color);
            }
        }

        public void Block((float S, float D)[] half, float z0, float z1, float grow, float chamfer, Vector4 color)
        {
            if (z1 - z0 < 1) return;
            chamfer = Math.Min(chamfer, (z1 - z0) * .3f);
            Loft(half, [(z0, grow - chamfer, color), (z0 + chamfer, grow, color), (z1 - chamfer, grow, color), (z1, grow - chamfer, color)], top: true, bottom: true);
        }

        /// <param name="front">How much of the growth of a level also goes outward. 1 grows evenly.</param>
        public void Loft((float S, float D)[] half, (float Z, float Grow, Vector4 Color)[] levels, bool top = false, bool bottom = false, bool smooth = false, float front = 1)
        {
            // From the wall on the left to the wall on the right, or from one wall round the corner to the other.
            var plan = new List<Vector3>();
            Vector3 mitre = turn is { } c ? (normal + c.Normal) / (1 + Vector3.Dot(normal, c.Normal)) : normal;
            for (int i = 0; i < half.Length; i++)
                plan.Add(half[i].S < .001f ? mitre * half[i].D : -right * half[i].S + normal * half[i].D);
            for (int i = half.Length - 1; i >= 0; i--)
                if (half[i].S >= .001f) plan.Add(turn is { } t ? t.Along * half[i].S + t.Normal * half[i].D : right * half[i].S + normal * half[i].D);
            if (turn == null)
            {
                int mid = half.Length - 1;
                if (half[mid].S < .001f && half.Length > 1 && Math.Abs(half[mid].D - half[mid - 1].D) < .01f) plan.RemoveAt(mid);
            }
            for (int i = plan.Count - 1; i > 0; i--)
                if (Vector3.DistanceSquared(plan[i], plan[i - 1]) < 1e-4f) plan.RemoveAt(i);
            int n = plan.Count;
            var facing = turn is { } w ? normal + w.Normal : normal;
            var edge = new Vector3[n - 1];
            float sign = 0;
            for (int i = 0; i < n - 1; i++)
            {
                var e = Vector3.Normalize(plan[i + 1] - plan[i]);
                edge[i] = new(-e.Y, e.X, 0);
                sign += Vector3.Dot(edge[i], facing) * Vector3.Distance(plan[i], plan[i + 1]);
            }
            if (sign < 0) for (int i = 0; i < edge.Length; i++) edge[i] = -edge[i];
            var outward = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                var a = edge[Math.Max(0, i - 1)];
                var b = edge[Math.Min(n - 2, i)];
                outward[i] = (a + b) / Math.Max(.45f, 1 + Vector3.Dot(a, b));
                if (front != 1)
                {
                    // The corner itself only moves out. Every other point belongs to one of the two walls.
                    bool corner = turn != null && i * 2 == n - 1;
                    var face = turn is { } far && i * 2 > n - 1 ? far.Normal : normal;
                    outward[i] = corner ? outward[i] * front : outward[i] - face * (Vector3.Dot(outward[i], face) * (1 - front));
                }
            }
            float u = 0;
            for (int i = 0; i < n - 1; i++)
            {
                float next = u + Vector3.Distance(plan[i], plan[i + 1]) * uv;
                Vector3 na = edge[i], nb = edge[i];
                if (smooth && i > 0 && Vector3.Dot(edge[i - 1], edge[i]) > .55f) na = Vector3.Normalize(edge[i - 1] + edge[i]);
                if (smooth && i < n - 2 && Vector3.Dot(edge[i + 1], edge[i]) > .55f) nb = Vector3.Normalize(edge[i + 1] + edge[i]);
                for (int l = 1; l < levels.Length; l++)
                {
                    var (z0, g0, color) = levels[l - 1];
                    var (z1, g1, _) = levels[l];
                    if (Math.Abs(z1 - z0) < .001f && Math.Abs(g1 - g0) < .001f) continue;
                    Vector3 P(int k, float z, float g) => origin + plan[k] + outward[k] * g + Vector3.UnitZ * z;
                    Vector3 a = P(i, z0, g0), b = P(i + 1, z0, g0), d = P(i + 1, z1, g1), e = P(i, z1, g1);
                    Vector2 ua = new(u, z0 * uv), ub = new(next, z0 * uv), ud = new(next, z1 * uv + Math.Abs(g1 - g0) * uv), ue = new(u, z1 * uv + Math.Abs(g1 - g0) * uv);
                    var lift = Vector3.UnitZ * (g0 - g1);
                    if (!smooth)
                    {
                        AddFlatQuad(mesh, a, b, d, e, edge[i] * (z1 - z0) + lift, ua, ub, ud, ue, color);
                        continue;
                    }
                    Vector3 sa = na * (z1 - z0) + lift, sb = nb * (z1 - z0) + lift;
                    AddTriangle(mesh, a, b, d, sa, sb, sb, ua, ub, ud, color, color, color);
                    AddTriangle(mesh, a, d, e, sa, sb, sa, ua, ud, ue, color, color, color);
                }
                u = next;
            }
            if (top) Cap(levels[^1].Z, levels[^1].Grow, Vector3.UnitZ, levels[^1].Color);
            if (bottom) Cap(levels[0].Z, levels[0].Grow, -Vector3.UnitZ, levels[0].Color);
            void Cap(float z, float grow, Vector3 up, Vector4 color)
            {
                var ring = new List<Vector2>();
                for (int k = 0; k < n; k++)
                {
                    var p = plan[k] + outward[k] * grow;
                    ring.Add(new(p.X, p.Y));
                }
                if (turn != null) ring.Add(Vector2.Zero);
                var flat = NormalizeSimplePolygonCcw([.. ring]);
                foreach (var (a, b, c2) in TriangulateSimplePolygon2D(flat))
                    AddTriangle(mesh, origin + new Vector3(flat[a], z), origin + new Vector3(flat[b], z), origin + new Vector3(flat[c2], z), up, up, up, flat[a] * uv, flat[b] * uv, flat[c2] * uv, color, color, color);
            }
        }
    }
}
