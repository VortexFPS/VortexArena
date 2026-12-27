using System.Numerics;

namespace VortexArena.Formats.Cosmetics;

/// <summary>A cape's skin. The cloth is drawn flat, in the space of <see cref="CapeCloth.Frames"/>, and follows up to
/// four nodes at each point; its collar and clasps are in the model's own space and follow the chest, which is the
/// bone after the last node.</summary>
public sealed class CapeSkin
{
    public readonly CosmeticMesh Mesh = new();
    public readonly List<int> Bones = [];
    public readonly List<float> Weights = [];
}

/// <summary>Cuts the capes to a measured back.</summary>
public static class CapeShapes
{
    private const float Thick = .3f;

    public static CapeSkin Build(int cape, CapeFit fit)
    {
        CapeCut cut = CapeCut.Of(cape);
        var s = new Tailor(cape, fit, cut);
        for (int panel = 0; panel < cut.Panels; panel++)
            s.Sheet(panel);
        switch (cape)
        {
            case 2: Discs(s); break;
            case 3: Fur(s); break;
            case 4: Scarf(s); break;
            case 5: Circuit(s); break;
            case 6: Hood(s); break;
            default: Clasps(s); break;
        }
        s.Finish();
        return s.Skin;
    }

    /// <summary>How far down the cloth is cut at a place across it, as a share of the full length.</summary>
    private static float Hem(int cape, float across)
    {
        switch (cape)
        {
            case 2:
            {
                // Rags of uneven length, some torn far up.
                float tear = 0;
                foreach (var (at, wide, deep) in new[] { (.09f, .05f, .16f), (.27f, .045f, .30f), (.41f, .05f, .12f), (.58f, .06f, .24f), (.73f, .04f, .14f), (.88f, .06f, .33f) })
                    tear = MathF.Max(tear, deep * MathF.Max(0, 1 - MathF.Abs(across - at) / wide));
                return .985f - tear - .035f * MathF.Abs(MathF.Sin(across * 37)) - .02f * MathF.Abs(MathF.Sin(across * 91 + 1));
            }
            case 4: return 1 - .035f * MathF.Abs(MathF.Sin(across * MathF.PI * 6));
            case 5: return .86f + .14f * MathF.Pow(1 - MathF.Abs(across * 2 - 1), .9f);
            default: return 1 - .05f * MathF.Pow(MathF.Abs(across * 2 - 1), 2.5f);
        }
    }

    // Folds hang from the shoulders and open towards the hem.
    private static float Pleat(int cape, float across, float down)
    {
        (float folds, float deep) = cape switch { 3 => (5.5f, .62f), 4 => (1.5f, .35f), 5 => (0, 0), 6 => (5, .6f), 2 => (4.5f, .5f), _ => (6, .58f) };
        float grow = .25f + .75f * MathF.Sqrt(down), edge = MathF.Min(1, MathF.Min(across, 1 - across) * 9 + .3f);
        return deep * grow * edge * MathF.Cos(across * MathF.Tau * folds + .6f * MathF.Sin(across * 9)) + .12f;
    }

    private static void Clasps(Tailor s)
    {
        CosmeticMesh m = s.Fittings;
        m.Tube(s.Ring(t => .55f + .5f * MathF.Pow(.5f - .5f * MathF.Cos(t), 2), .5f), _ => .75f, Swatch.Player, 8, closed: true);
        foreach (float side in new[] { -1f, 1f })
        {
            Vector3 p = s.Fit.Hang(side) + new Vector3(side * .2f, -.3f, .2f), n = Vector3.Normalize(new Vector3(side * .45f, -.35f, .8f));
            m.Ball(p, 1.05f, Swatch.Gold, 12);
            m.Star(p + n * 1.08f, n, .6f, Swatch.RedRibbon);
        }
    }

    private static void Discs(Tailor s)
    {
        CosmeticMesh m = s.Fittings;
        m.Tube(Enumerable.Range(0, 13).Select(i => s.Fit.Hang(i / 6f - 1) + new Vector3(0, .1f, .15f)).ToArray(), _ => .62f, Swatch.DarkLeather, 8);
        foreach (float side in new[] { -1f, 1f })
        {
            Vector3 p = s.Fit.Hang(side) + new Vector3(side * .1f, -.4f, .1f), n = Vector3.Normalize(new Vector3(side * .6f, .1f, .75f));
            Vector3 u = Vector3.Normalize(Vector3.Cross(n, Vector3.UnitY)), v = Vector3.Cross(n, u);
            m.Loft([Round(p - n * .5f, u, v, 2), Round(p + n * .15f, u, v, 2), Round(p + n * .6f, u, v, 1.35f), Round(p + n * .8f, u, v, 0)], Swatch.Iron);
            m.Ball(p + n * .75f, .55f, Swatch.Gold);
            for (int i = 0; i < 6; i++)
            {
                (float sin, float cos) = MathF.SinCos(i * MathF.Tau / 6);
                m.Ball(p + n * .35f + (u * cos + v * sin) * 1.6f, .2f, Swatch.Gold, 6);
            }
        }
    }

    private static Vector3[] Round(Vector3 center, Vector3 u, Vector3 v, float r)
    {
        var row = new Vector3[16];
        for (int i = 0; i < row.Length; i++)
        {
            (float sin, float cos) = MathF.SinCos(i * MathF.Tau / row.Length);
            row[i] = center + (u * cos + v * sin) * r;
        }
        return row;
    }

    private static void Fur(Tailor s)
    {
        // A roll of ermine over both shoulders, and the same fur down the sides and round the hem.
        CosmeticMesh m = s.Fittings;
        Vector3[] line = Enumerable.Range(0, 25).Select(i => s.Fit.Hang(i / 12f - 1) + new Vector3(0, 0, .25f)).ToArray();
        m.Tube(line, t => 1.05f + .5f * MathF.Sin(t * MathF.PI) + .1f * MathF.Sin(t * 70), Swatch.Ermine, 10);
        for (int i = 1; i < 12; i++)
        {
            Vector3 p = s.Fit.Hang(i / 6f - 1) + new Vector3(0, .75f + .3f * (i % 2), .95f + .3f * MathF.Sin(i / 12f * MathF.PI));
            m.Ball(p, new Vector3(.22f, .3f, .42f), Swatch.BlackSilk, 6);
        }
        foreach (float side in new[] { -1f, 1f })
        {
            Vector3 p = s.Fit.Hang(side) + new Vector3(side * .2f, -.9f, .1f);
            m.Ball(p, 1.15f, Swatch.Gold, 12);
            m.Ball(p + new Vector3(side * .45f, -.75f, .3f), .55f, Swatch.Emerald, 8);
        }
        var edge = new List<(float, float)>();
        for (int i = 0; i <= 12; i++) edge.Add((0, .04f + .96f * i / 12));
        for (int i = 1; i < 24; i++) edge.Add((i / 24f, 1));
        for (int i = 12; i >= 0; i--) edge.Add((1, .04f + .96f * i / 12));
        s.Rim(edge, t => .62f + .07f * MathF.Sin(t * 160), Swatch.Ermine);
    }

    private static void Scarf(Tailor s)
    {
        CosmeticMesh m = s.Fittings;
        m.Tube(s.Ring(t => .75f + .15f * MathF.Sin(t * 3), .2f), t => 1.05f + .12f * MathF.Sin(t * 31), Swatch.Player, 10, closed: true);
        m.Tube(s.Ring(t => .55f + .2f * MathF.Cos(t * 2 + 1), 1.6f), t => .9f + .12f * MathF.Sin(t * 25 + 2), Swatch.PlayerLight, 10, closed: true);
        // The knot the tails come out of.
        Vector3 knot = s.Fit.Hang(0) + new Vector3(0, .35f, .1f);
        m.Ball(knot, new Vector3(s.Fit.Shoulder * .3f, 1.15f, 1.1f), Swatch.Player, 12);
    }

    private static void Circuit(Tailor s)
    {
        CosmeticMesh m = s.Fittings;
        // A stiff collar that stands up behind the neck, lit along its top.
        const int N = 13;
        Vector3[] At(float outward, float up) => Enumerable.Range(0, N).Select(i =>
        {
            float turn = MathF.PI * (.42f + 1.16f * i / (N - 1)), back = MathF.Pow(MathF.Max(0, -MathF.Cos(turn)), .7f);
            return s.Around(turn, .5f + outward + up * .16f * back, .2f + up * (.45f + .55f * back));
        }).ToArray();
        // Turns run clockwise seen from above, so outside faces list the inner edge of each pair first.
        Vector3[] low = At(.35f, 0), high = At(.35f, 3.2f), inHigh = At(0, 3.2f), inLow = At(0, 0);
        m.Loft([high, low], Swatch.Plastic, closed: false);
        m.Loft([inLow, inHigh], Swatch.Plastic, closed: false);
        m.Tube(high.Select((p, i) => (p + inHigh[i]) / 2).ToArray(), _ => .24f, Swatch.PlayerGlow, 6);
        Vector3[] line = Enumerable.Range(0, 13).Select(i => s.Fit.Hang((i / 6f - 1) * .96f) + new Vector3(0, .15f, .1f)).ToArray();
        m.Tube(line, _ => .6f, Swatch.Plastic, 6);
        foreach (float side in new[] { -1f, 1f })
        {
            Vector3 p = s.Fit.Hang(side * .97f) + new Vector3(side * .1f, -.2f, .2f), z = Vector3.Normalize(new Vector3(side * .35f, .15f, 1)), x = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, z));
            Vector3 y = Vector3.Cross(z, x);
            m.Box(p, x * 1.2f, y * 1.5f, z * .6f, Swatch.Plastic);
            m.Box(p + z * .5f, x * .3f, y * 1.2f, z * .2f, Swatch.PlayerGlow);
        }
    }

    private static void Hood(Tailor s)
    {
        // The hood lies in folds: snug at the throat, heavy between the shoulder blades.
        CosmeticMesh m = s.Fittings;
        static float Behind(float t) => MathF.Pow(.5f - .5f * MathF.Cos(t), 1.5f);
        m.Tube(s.Ring(t => .7f + 1.5f * Behind(t), t => .5f - .9f * Behind(t)), t => .8f + 1.35f * Behind(t * MathF.Tau), Swatch.Cloth, 12, closed: true);
        m.Tube(s.Ring(t => .45f + .75f * Behind(t), t => 1.1f + .55f * Behind(t)), t => .5f + .75f * Behind(t * MathF.Tau), Swatch.PlayerDark, 10, closed: true);
        Vector3 brooch = s.Around(0, 1.45f, .3f);
        m.Ball(brooch, new Vector3(.85f, .4f, .85f), Swatch.Silver, 12);
        m.Ball(brooch - Vector3.UnitY * .3f, new Vector3(.4f, .3f, .4f), Swatch.PlayerGlow, 8);
    }

    private sealed class Tailor(int cape, CapeFit fit, CapeCut cut)
    {
        public readonly CapeSkin Skin = new();
        public readonly CosmeticMesh Fittings = new();
        public CapeFit Fit => fit;

        public Vector3 Around(float turn, float outward, float up)
        {
            float r = fit.NeckReach(turn) + outward;
            return fit.Neck + new Vector3(MathF.Sin(turn) * r, -MathF.Cos(turn) * r, up - CapeFit.NeckTilt * (1 + MathF.Cos(turn)));
        }

        public Vector3[] Ring(Func<float, float> outward, float up) => Ring(outward, _ => up);

        /// <summary>A loop round the neck, counterclockwise from the front.</summary>
        public Vector3[] Ring(Func<float, float> outward, Func<float, float> up) =>
            Enumerable.Range(0, 28).Select(i => i * MathF.Tau / 28).Select(t => Around(t, outward(t), up(t))).ToArray();

        private Vector3 On(int panel, float across, float down)
        {
            float d = down * Hem(cape, across);
            return CapeCloth.Rest(fit, cut, Along(panel, across), d) + Vector3.UnitY * Pleat(cape, across, d);
        }

        private float Along(int panel, float across)
        {
            float c = across * (cut.Wide - 1);
            int i = Math.Min((int)c, cut.Wide - 2);
            return float.Lerp(CapeCloth.Across(cut, panel * cut.Wide + i), CapeCloth.Across(cut, panel * cut.Wide + i + 1), c - i);
        }

        private void Bind(int panel, float across, float down)
        {
            float c = across * (cut.Wide - 1), r = Math.Clamp(down * Hem(cape, across), 0, 1) * (cut.Rows - 1);
            int i = Math.Min((int)c, cut.Wide - 2), k = Math.Min((int)r, cut.Rows - 2), at = k * cut.Columns + panel * cut.Wide + i;
            (c, r) = (c - i, r - k);
            Skin.Bones.AddRange([at, at + 1, at + cut.Columns, at + cut.Columns + 1]);
            Skin.Weights.AddRange([(1 - c) * (1 - r), c * (1 - r), (1 - c) * r, c * r]);
        }

        /// <summary>One panel: its outside, its lining and the edge between them.</summary>
        public void Sheet(int panel)
        {
            int wide = cape == 2 ? 64 : cut.Panels > 1 ? 12 : cape == 5 ? 24 : 40, tall = (cut.Rows - 1) * 2;
            CosmeticMesh m = Skin.Mesh;
            int first = m.Points.Count, side = (wide + 1) * (tall + 1);
            Vector3 Out(float a, float d)
            {
                const float E = .004f;
                float a0 = MathF.Max(a - E, 0), a1 = MathF.Min(a + E, 1), d0 = MathF.Max(d - E, 0), d1 = MathF.Min(d + E, 1);
                // Where a tear starts the cut jumps; the cloth itself does not turn there.
                Vector3 across = CapeCloth.Rest(fit, cut, Along(panel, a1), d) - CapeCloth.Rest(fit, cut, Along(panel, a0), d)
                    + Vector3.UnitY * (Pleat(cape, a1, d) - Pleat(cape, a0, d));
                Vector3 down = CapeCloth.Rest(fit, cut, Along(panel, a), d1) - CapeCloth.Rest(fit, cut, Along(panel, a), d0)
                    + Vector3.UnitY * (Pleat(cape, a, d1) - Pleat(cape, a, d0));
                return CosmeticMesh.Unit(Vector3.Cross(across, down), Vector3.UnitY);
            }
            for (int layer = 0; layer < 2; layer++)
            for (int r = 0; r <= tall; r++)
            for (int c = 0; c <= wide; c++)
            {
                float a = c / (float)wide, d = r / (float)tall;
                Vector3 n = Out(a, d * Hem(cape, a));
                m.Add(On(panel, a, d) - (layer == 1 ? n * Thick : default), layer == 0 ? n : -n,
                    CapePaint.Uv(a, cape == 2 ? d * Hem(cape, a) : d, layer == 1));
                Bind(panel, a, d);
            }
            for (int r = 0; r < tall; r++)
            for (int c = 0; c < wide; c++)
            {
                int at = first + r * (wide + 1) + c, down = at + wide + 1;
                // Across is +X, down is -Z and out is +Y.
                m.Quad(at, at + 1, down + 1, down);
                m.Quad(at + side, down + side, down + side + 1, at + side + 1);
            }
            // The rim: outside and lining share its points but not their normals.
            var rim = new List<(int C, int R)>();
            for (int r = 0; r <= tall; r++) rim.Add((0, r));
            for (int c = 1; c <= wide; c++) rim.Add((c, tall));
            for (int r = tall - 1; r >= 0; r--) rim.Add((wide, r));
            for (int c = wide - 1; c >= 0; c--) rim.Add((c, 0));
            int edge = m.Points.Count;
            for (int i = 0; i < rim.Count; i++)
            {
                var (c, r) = rim[i];
                Vector3 n = c == 0 && r is > 0 && r < tall ? -Vector3.UnitX : c == wide && r > 0 && r < tall ? Vector3.UnitX : r == 0 ? Vector3.UnitZ : -Vector3.UnitZ;
                int at = first + r * (wide + 1) + c;
                foreach (int v in new[] { at, at + side })
                {
                    m.Add(m.Points[v], n, m.Uv[at]);
                    Bind(panel, c / (float)wide, r / (float)tall);
                }
                if (i > 0)
                    m.Quad(edge + i * 2 - 2, edge + i * 2, edge + i * 2 + 1, edge + i * 2 - 1);
            }
        }

        /// <summary>A roll along the edge of the first panel.</summary>
        public void Rim(List<(float Across, float Down)> path, Func<float, float> radius, Swatch swatch)
        {
            const int Sides = 7;
            var roll = new CosmeticMesh();
            roll.Tube(path.Select(p => On(0, p.Across, p.Down) - Vector3.UnitY * (Thick / 2)).ToArray(), radius, swatch, Sides);
            Append(roll);
            for (int i = 0; i < roll.Points.Count; i++)
            {
                var p = path[Math.Clamp(i / Sides - 1, 0, path.Count - 1)];
                Bind(0, p.Across, p.Down);
            }
        }

        private void Append(CosmeticMesh from)
        {
            CosmeticMesh m = Skin.Mesh;
            int first = m.Points.Count;
            for (int i = 0; i < from.Points.Count; i++)
                m.Add(from.Points[i], from.Normals[i], CapePaint.Uv(from.Uv[i]));
            m.Faces.AddRange(from.Faces.Select(f => f + first));
        }

        public void Finish()
        {
            Append(Fittings);
            for (int i = 0; i < Fittings.Points.Count; i++)
            {
                Skin.Bones.AddRange([cut.Nodes, 0, 0, 0]);
                Skin.Weights.AddRange([1, 0, 0, 0]);
            }
        }
    }
}
