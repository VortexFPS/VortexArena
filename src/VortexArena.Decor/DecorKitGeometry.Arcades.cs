using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    // Extrude a chamfered crown along a planar centreline. Both segments at a bend
    // use the same cross section, including its returns and texture coordinates.
    private static void RaisedRib(DecorMeshData mesh, DecorModuleSpec spec, Vector2[] path,
        float radius, float back, float front, Vector4 color)
    {
        var normal = spec.Normal;
        var dark = new Vector4(.21f, .24f, .28f, 1);
        var lip = new Vector4(.92f, .91f, .83f, 1);
        var stations = new Vector3[path.Length, 4];
        float length = 0;
        Vector2 Left(int i)
        {
            var t = Vector2.Normalize(path[i + 1] - path[i]);
            return new(-t.Y, t.X);
        }
        for (int i = 0; i < path.Length; i++)
        {
            Vector2 a = Left(Math.Max(i - 1, 0)), b = Left(Math.Min(i, path.Length - 2));
            var miter = (a + b) / Math.Max(.55f, 1 + Vector2.Dot(a, b));
            for (int k = 0; k < 4; k++)
            {
                float offset = k switch { 0 => -1, 1 => -.57f, 2 => .57f, _ => 1 };
                var p = path[i] + miter * (radius * offset);
                stations[i, k] = spec.Origin + spec.Right * p.X + spec.Up * p.Y + normal * (k is 0 or 3 ? back : front);
            }
            if (i == 0) continue;
            float next = length + Vector2.Distance(path[i - 1], path[i]) * spec.UvScale;
            for (int k = 0; k < 3; k++)
            {
                float u = radius * spec.UvScale;
                AddFlatQuad(mesh, stations[i - 1, k], stations[i, k], stations[i, k + 1], stations[i - 1, k + 1], normal,
                    new(length, 0), new(next, 0), new(next, u), new(length, u), k switch { 0 => dark, 1 => color, _ => lip });
            }
            length = next;
        }
        foreach (int end in new[] { 0, path.Length - 1 })
        {
            int previous = end == 0 ? 1 : end - 1;
            AddFlatQuad(mesh, stations[end, 0], stations[end, 1], stations[end, 2], stations[end, 3],
                stations[end, 0] - stations[previous, 0], Vector2.Zero, Vector2.UnitY, Vector2.One, Vector2.UnitX, dark);
        }
    }

    // Unequal bays share a sill, cornice and a single pier at each division. Spring lines
    // and socket widths come from the same stations, rather than intersecting loose panels.
    internal static DecorMeshData GenerateArcade(string profile, DecorModuleSpec spec, int count,
        string material, DecorColorGrade grade)
    {
        var mesh = new DecorMeshData { MaterialName = material, ColorGrade = grade };
        var rng = new DecorRng(spec.Seed);
        var patina = new Vector4(rng.Range(.48f, .77f), .57f, rng.Range(.41f, .67f), 1);
        var polished = new Vector4(.93f, .90f, .78f, 1);
        var recess = new Vector4(.18f, .21f, .24f, 1);
        var light = new Vector4(1, 1, 1, 0);
        float h = spec.Height, w = spec.Width, d = spec.ReliefDepth, uv = spec.UvScale;
        float unit = Math.Clamp(Math.Min(w / count, h) / 100, .54f, 1.65f);
        float post = unit * 5;
        float left = -w * .5f, right = -left;
        bool machine = profile is "heat_sink" or "conduit";
        bool shell = profile == "carapace";
        bool flat = profile == "lattice";
        bool pointed = profile == "lancet";
        int principal = (int)(rng.NextUInt() % count);
        float emphasis = rng.Range(.45f, 1.08f);
        float pitch = (w - post * 3) / (count + emphasis);
        var divisions = new float[count + 1];
        divisions[0] = left + post * 1.5f;
        for (int i = 0; i < count; i++) divisions[i + 1] = divisions[i] + pitch * (i == principal ? 1 + emphasis : 1);
        void Rail(float a, float b, float low, float high, float back, float front, Vector4 tint) =>
            AddDressedBox(mesh, spec.Origin, spec.Right, spec.Normal, spec.Up, a, b, back * d, front * d, low, high, uv, tint);
        void Rib(Vector2[] path, float width, float back, float front, Vector4 tint) =>
            RaisedRib(mesh, spec, path, width * unit, back * d, front * d, tint);
        float sill = post * 1.22f;
        float head = h - post * 1.56f;
        Rail(left, right, 0, sill, .01f, .79f, patina);
        Rail(left, right, head, h, .01f, .81f, patina);
        Rail(left, right, head + unit, head + unit * 2.6f, .8f, .94f, polished);
        // The piers widen into shoes and spring blocks. Keep the fluted shafts recessed.
        float spring = h * (flat ? .79f : machine ? .68f : rng.Range(.49f, .59f));
        foreach (float x in divisions)
        {
            Rail(x - post, x + post, sill, head, .01f, .69f, recess);
            Rail(x - post * 1.4f, x + post * 1.4f, sill, sill + post * 1.55f, .04f, .97f, patina);
            Rail(x - post * 1.37f, x + post * 1.37f, spring - post * .54f, spring + post * .54f, .04f, .99f, polished);
            foreach (float k in new[] { -.58f, 0, .58f })
            {
                float t = x + k * post;
                Rib([new(t, sill + post * 1.55f), new(t, spring - post * .54f)], 1.36f, .67f, .87f, k == 0 ? polished : patina);
                Rib([new(t, spring + post * .54f), new(t, head)], 1.16f, .67f, .86f, patina);
            }
        }
        for (int i = 0; i < count; i++)
        {
            float a = divisions[i] + post, b = divisions[i + 1] - post;
            float mid = (a + b) * .5f, span = (b - a) * .5f;
            bool focal = i == principal;
            float rise = (head - spring - unit * 3.3f) * (focal ? 1f : rng.Range(.61f, .88f));
            if (machine || flat)
            {
                float bevel = Math.Min(span * .48f, rise * .9f);
                Vector2[] arch = [new(a, spring), new(a + bevel, spring + rise), new(b - bevel, spring + rise), new(b, spring)];
                Rib(arch, 2.52f, .03f, .8f, patina);
                Rib(arch, 1.1f, .79f, .9f, flat ? polished : light);
                if (flat || (focal && rng.NextFloat() > .5f))
                {
                    // Window lattice, or a deep V truss with a keyed central coupling.
                    if (flat && !focal) continue;
                    if (flat)
                    {
                        for (int bar = -2; bar <= 2; bar++)
                        {
                            float x = mid + bar * span * .31f;
                            Rib([new(x, sill), new(x, spring)], 1.2f, .02f, .51f, patina);
                        }
                        for (int j = 1; j < 4; j++)
                        {
                            float y = sill + (spring - sill) * j / 4;
                            Rib([new(a, y), new(b, y)], 1.11f, .43f, .7f, polished);
                        }
                    }
                    else
                    {
                        Rib([new(a,spring-post),new(mid-span*.11f,sill+post),new(mid+span*.11f,sill+post),
                            new(b,spring-post)], 3, .04f, .6f, patina);
                        Rail(mid - post * 1.5f, mid + post * 1.5f, sill, sill + post * 2, .1f, .96f, polished);
                    }
                }
                else
                {
                    float bottom = sill + post, top = spring - post;
                    int slats = Math.Clamp((int)((top - bottom) / (unit * 6)), 4, 13);
                    for (int j = 0; j < slats; j++)
                    {
                        float y = bottom + (top - bottom) * (j + .5f) / slats;
                        Rib([new(a, y), new(b, y)], 1.84f, .06f, .49f, j == slats - 2 && focal ? light : patina);
                    }
                    int ribs = focal ? 4 : 2;
                    for (int j = 1; j < ribs; j++)
                    {
                        float x = a + (b - a) * j / ribs;
                        Rib([new(x, sill), new(x, spring)], 2.44f, .47f, .74f, polished);
                    }
                }
            }
            else
            {
                // A doubled archivolt. Each curve terminates inside its pier's capital.
                var arc = new Vector2[17];
                for (int j = 0; j < arc.Length; j++)
                {
                    float t = MathF.PI * j / (arc.Length - 1);
                    float y = pointed ? 1 - MathF.Pow(MathF.Abs(MathF.Cos(t)), .84f) : MathF.Sin(t);
                    arc[j] = new(mid - span * MathF.Cos(t), spring + rise * y);
                }
                Rib(arc, 2.92f, .04f, .71f, patina);
                Rib(arc, 1.13f, .68f, .88f, polished);
                if (!focal) continue;
                float baseY = spring - post;
                foreach (float sign in new[] { -1f, 1f })
                {
                    float t = mid + sign * span * .62f;
                    Rib([new(t, sill), new(t, baseY), new(mid + sign * span * .29f, spring + rise * .25f)],
                        1.91f, .03f, .54f, patina);
                }
                float radius = Math.Min(span * .37f, h * .146f);
                float y0 = spring - radius * .5f;
                Vector2 Pt(float phase, float r) => new(mid + MathF.Cos(phase) * r, y0 + MathF.Sin(phase) * r);
                int petals = shell ? 6 : 12;
                for (int j = 0; j < petals; j++)
                {
                    float angle = j * MathF.Tau / petals;
                    float r = radius * (j % 2 == 0 ? 1 : .76f);
                    Rib([Pt(angle, radius * .21f), Pt(angle + .15f, r * .68f), Pt(angle, r)], .95f, .07f, .53f, polished);
                }
                var boss = spec.Origin + spec.Up * y0 + spec.Right * mid;
                AddPrism(mesh, boss, spec.Right, spec.Up, spec.Normal, radius * .33f, radius * .24f, d * .68f, 12, uv, patina, capBottom: false);
                AddPrism(mesh, boss + spec.Normal * d * .68f, spec.Right, spec.Up, spec.Normal,
                    radius * .21f, radius * .15f, d * .14f, 12, uv, light, capBottom: false);
                Rail(mid - post * .6f, mid + post * .6f, spring + rise - unit * 2, head, .06f, .98f, polished);
            }
        }
        mesh.RecalculateBounds();
        return mesh;
    }
}
