namespace FacadeLab;

// Offline clay study. Project the same compiled static faces, patches and shared
// solved kit in all three arms. Keep a depth buffer before adding the wall layer.
sealed partial class Review
{
    public const int Width = 800, Height = 450;
    const int Pixels = Width * Height;
    const float Near = 2;
    readonly float focal;
    readonly Vector3 eye, right, down, forward;
    readonly float[] depth = new float[Pixels];
    readonly Vector3[] color = new Vector3[Pixels], normal = new Vector3[Pixels];
    static readonly Vector3 Sky = new(.70f, .84f, .87f);

    public Review(DecorReviewView view)
    {
        eye = view.Eye;
        forward = Vector3.Normalize(view.Target - eye);
        right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitZ));
        down = Vector3.Cross(forward, right);
        focal = Height / (2 * MathF.Tan(MathF.PI * (view.Kind is "detail" or "exterior" ? 48 : 76) / 360));
        Array.Fill(depth, 32000);
    }

    // Independent depth check on the exact stream sent to the Godot viewer.
    public object CompareSection(string path, Review original, bool checkRays = false)
    {
        var raw = File.ReadAllBytes(path + ".bin");
        var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte,float>(raw.AsSpan(4));
        for (int i = 0; i < floats.Length; i += 21)
            Triangle(new(floats[i..]), new(floats[(i+7)..]), new(floats[(i+14)..]), new(floats[(i+3)..]));
        var uncovered = new List<int>();
        int lost = 0, gained = 0, closer = 0, further = 0;
        for (int i = 0; i < Pixels; i++)
        {
            if (depth[i] == 32000 && original.depth[i] < 32000)
            {
                lost++;
                if (!checkRays) continue;
                var ray = forward + ((i%Width+.5f-Width/2)/focal)*right + ((i/Width+.5f-Height/2)/focal)*down;
                if (!Intersects(floats, eye, ray))
                {
                    uncovered.Add(i);
                    if (uncovered.Count <= 4)
                        Console.WriteLine($"{path} open at {i%Width},{i/Width} source {eye+ray*original.depth[i]}");
                }
            }
            else if (depth[i] < 32000 && original.depth[i] == 32000) gained++;
            else if (depth[i] < original.depth[i] - 32) closer++;
            else if (depth[i] > original.depth[i] + 32) further++;
        }
        if (checkRays) return new { lost, gained, closer, further, uncovered };
        return new { lost, gained, closer, further };
    }

    // Re-test a missing raster sample in world space. Two-sided scalar triple
    // products in double precision avoid screen-space division on thin strips.
    static bool Intersects(ReadOnlySpan<float> data, Vector3 eye, Vector3 d)
    {
        static double Det(Vector3 a, Vector3 b, Vector3 c) =>
            a.X*((double)b.Y*c.Z-(double)b.Z*c.Y) +
            a.Y*((double)b.Z*c.X-(double)b.X*c.Z) +
            a.Z*((double)b.X*c.Y-(double)b.Y*c.X);
        for (int i=0; i<data.Length; i+=21)
        {
            var a = new Vector3(data[i..])-eye;
            var b = new Vector3(data[(i+7)..])-eye;
            var c = new Vector3(data[(i+14)..])-eye;
            double u = Det(d,b,c), v = Det(d,c,a);
            if (u*v < 0) continue;
            double w = Det(d,a,b);
            if (w*u < 0 || w*v < 0 || u+v+w == 0) continue;
            double t = Det(a,b,c)/(u+v+w);
            if (t is >= Near and < 32000) return true;
        }
        return false;
    }

    public void Preview(string path) => Save(path);

    Vector3 Camera(Vector3 p) => new(Vector3.Dot(p, right), Vector3.Dot(p, down), Vector3.Dot(p, forward));

    static Vector3 Project(Vector3 p, float f) =>
        new(Width * .5f + p.X * f / p.Z, Height * .5f + p.Y * f / p.Z, 1 / p.Z);

    void Triangle(Vector3 a, Vector3 b, Vector3 c, Vector3 tint)
    {
        a = Camera(a - eye);
        b = Camera(b - eye);
        c = Camera(c - eye);
        if (Math.Max(a.Z, Math.Max(b.Z, c.Z)) < Near) return;
        var n = Vector3.Cross(b - a, c - a);
        if (n.LengthSquared() < 1e-12f) return;
        n = Vector3.Normalize(n) * (Vector3.Dot(n, a) > 0 ? -1 : 1);
        if (Math.Min(a.Z, Math.Min(b.Z, c.Z)) >= Near)
        {
            Raster(Project(a, focal), Project(b, focal), Project(c, focal), n, tint);
            return;
        }
        Span<Vector3> src = [a, b, c];
        Span<Vector3> dst = stackalloc Vector3[4];
        int count = 0;
        for (int i = 0; i < 3; i++)
        {
            var p = src[i];
            var q = src[(i + 1) % 3];
            if (p.Z >= Near) dst[count++] = Project(p, focal);
            if ((p.Z >= Near) != (q.Z >= Near))
                dst[count++] = Project(Vector3.Lerp(p, q, (Near - p.Z) / (q.Z - p.Z)), focal);
        }
        for (int i = 2; i < count; i++) Raster(dst[0], dst[i - 1], dst[i], n, tint);
    }

    void Raster(Vector3 a, Vector3 b, Vector3 c, Vector3 n, Vector3 tint)
    {
        var lo = Vector3.Min(a, Vector3.Min(b, c));
        var hi = Vector3.Max(a, Vector3.Max(b, c));
        if (hi.X < 0 || hi.Y < 0 || lo.X >= Width || lo.Y >= Height) return;
        var u = b - a;
        var v = c - a;
        float area = u.X * v.Y - u.Y * v.X;
        if (Math.Abs(area) < .0001f) return;
        for (int y = Math.Max(0, (int)lo.Y); y <= Math.Min(Height - 1, (int)hi.Y); y++)
        for (int x = Math.Max(0, (int)lo.X); x <= Math.Min(Width - 1, (int)hi.X); x++)
        {
            float dx = x + .5f - a.X, dy = y + .5f - a.Y;
            float s = (dx * v.Y - dy * v.X) / area, t = (dy * u.X - dx * u.Y) / area;
            if (s < -1e-6f || t < -1e-6f || s + t > 1.000001f) continue;
            int k = y * Width + x;
            float z = 1 / (a.Z + s * u.Z + t * v.Z);
            if (z >= depth[k]) continue;
            depth[k] = z;
            color[k] = tint;
            normal[k] = n;
        }
    }

    public void ShellGeometry(BspData bsp, DecorMapInventory inventory)
    {
        foreach (var face in inventory.Faces)
        {
            if (face.Model != 0 || face.Role is "NoDraw" or "Clip" or "Trigger" or "Sky" or "Glass") continue;
            var f = bsp.Faces[face.Index];
            Vector3 tint = face.Role switch
            {
                "Floor" => new(.55f, .61f, .60f),
                "Ceiling" => new(.40f, .48f, .52f),
                "Curve" or "Mesh" => new(.46f, .55f, .58f),
                _ => new(.68f, .65f, .58f)
            };
            if (f.Type == BspFaceType.Patch)
            {
                var patch = BezierPatch.Tessellate(f, bsp.Vertices, 4);
                if (patch == null) continue;
                Vector3 P(int i) => patch.Vertices[patch.Indices[i]].Position;
                for (int j = 0; j + 2 < patch.Indices.Count; j += 3) Triangle(P(j), P(j + 1), P(j + 2), tint);
            }
            else
            {
                Vector3 P(int i) => bsp.Vertices[f.FirstVertex + bsp.Triangles[f.FirstIndex + i]].Position;
                for (int j = 0; j + 2 < f.IndexCount; j += 3) Triangle(P(j), P(j + 1), P(j + 2), tint);
            }
        }
    }

    public void Pieces(List<DecorSolvedPiece> pieces)
    {
        foreach (var piece in pieces)
        {
            var mesh = piece.Mesh;
            var center = (piece.BoundsMin + piece.BoundsMax) * .5f;
            var p = Camera(center - eye);
            float radius = Vector3.Distance(center, piece.BoundsMax);
            if (p.Z + radius < Near || Math.Abs(p.X) > (p.Z + radius) * Width / (2 * focal) + radius
                || Math.Abs(p.Y) > (p.Z + radius) * Height / (2 * focal) + radius) continue;
            Vector3 V(int i) => mesh.Vertices[mesh.Indices[i]];
            for (int i = 0; i < mesh.Indices.Count; i += 3)
            {
                Vector4 col = mesh.Colors[mesh.Indices[i]];
                Vector3 tint = new(col.X, col.Y, col.Z);
                if (piece.ProfileOrModuleId != "observatory")
                {
                    if (piece.IsSoft) tint = new(.25f, .46f, .32f);
                    else if (col.W == 0) tint = new(.40f, .88f, .82f);
                    else if (piece.TargetClass == DecorTargetClass.Panel) tint *= new Vector3(.90f, .75f, .55f);
                    else tint *= new Vector3(.67f, .47f, .31f);
                }
                Triangle(V(i), V(i + 1), V(i + 2), tint);
            }
        }
    }

    static readonly (int X, int Y)[] Taps = Enumerable.Range(0, 24).Select(i =>
    {
        float r = 2 + i * i * .05f;
        return ((int)MathF.Round(r * MathF.Cos(i * 2.4f)), (int)MathF.Round(r * MathF.Sin(i * 2.4f)));
    }).ToArray();

    // Screen-space contact shading only. Neither material nor light fidelity is being scored.
    Vector3 Shade(int k)
    {
        float z = depth[k];
        if (z == 32000) return Sky;
        int x = k % Width, y = k / Width;
        var ray = new Vector3((x + .5f - Width / 2) / focal, (y + .5f - Height / 2) / focal, 1);
        var n = normal[k];
        float ao = 0;
        foreach (var (dx, dy) in Taps)
        {
            if ((uint)(x + dx) >= Width || (uint)(y + dy) >= Height) continue;
            float other = depth[k + dy * Width + dx];
            Vector3 delta = ray * (other - z) + new Vector3(dx, dy, 0) * (other / focal);
            float length = delta.Length();
            if (length > 64 || length < .001f) continue;
            ao += Math.Max(0, Vector3.Dot(n, delta) / length - .05f) * (1 - length / 64);
        }
        float light = .66f + Math.Max(0, Vector3.Dot(n, new Vector3(-.44f, -.74f, -.50f))) * .58f;
        var lit = color[k] * light * MathF.Exp(-ao * .113f);
        return Vector3.Lerp(lit, Sky, Math.Min(.82f, z * .00038f));
    }

    void Save(string path)
    {
        byte[] rgb = new byte[Pixels * 3];
        for (int k = 0; k < Pixels; k++)
        {
            var c = Vector3.Clamp(Shade(k) * 255, Vector3.Zero, new(255));
            rgb[3 * k] = (byte)c.X;
            rgb[3 * k + 1] = (byte)c.Y;
            rgb[3 * k + 2] = (byte)c.Z;
        }
        using var file = File.Create(path + ".ppm");
        file.Write(System.Text.Encoding.ASCII.GetBytes($"P6\n{Width} {Height}\n255\n"));
        file.Write(rgb);
    }

    public object Compare(string path, List<DecorSolvedPiece> common, List<DecorSolvedPiece> control,
        List<DecorSolvedPiece> grammar, List<DecorSolvedPiece> wave, List<DecorSolvedPiece> dense,
        List<DecorSolvedPiece> edit, List<DecorSolvedPiece>? unguarded)
    {
        Save(path + "-import");
        Pieces(common);
        var baseZ = depth.ToArray();
        var baseColor = color.ToArray();
        var baseNormals = normal.ToArray();
        object Arm(string id, List<DecorSolvedPiece> pieces)
        {
            baseZ.CopyTo(depth, 0);
            baseColor.CopyTo(color, 0);
            baseNormals.CopyTo(normal, 0);
            Pieces(pieces);
            Save(path + "-" + id);
            int visible = 0, closer = 0;
            for (int k = 0; k < Pixels; k++)
            {
                if (baseZ[k] > depth[k] + .01f) visible++;
                if (baseZ[k] > depth[k] + 32) closer++;
            }
            if (path.EndsWith("-exterior", StringComparison.Ordinal))
                Checks.Require(id == "unguarded" ? closer > 100000 : closer == 0, "exterior visibility " + id);
            return new { visible, closer };
        }
        return new { baseline = Arm("baseline", control), grammar = Arm("grammar", grammar), wfc = Arm("wfc", wave), dense = Arm("dense", dense),
            edit = Arm("edit", edit), unguarded = unguarded == null ? null : Arm("unguarded", unguarded) };
    }
}
