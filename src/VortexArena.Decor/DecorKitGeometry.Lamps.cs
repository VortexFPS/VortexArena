using System.Numerics;

namespace VortexArena.Decor;

/// <summary>How a ceiling lamp is hung. Low ceilings take a flat fitting, and the middle of a hall takes a large one.</summary>
internal enum LampForm { Flush, Pendant, Grand }

public static partial class DecorKitGeometry
{
    // Vertex colours at or above .76 mark glass. The renderer turns them into the light of the lamp, and a colour below
    // one dims it, so that a broad diffuser does not outshine a small flame.
    private static readonly Vector4 LampGlass = new(1, .81f, .49f, 1), LampPanel = new(.86f, .80f, .70f, 1);

    /// <summary>Greatest distance of a lamp from its axis, for keeping it clear of walls.</summary>
    internal static float LampRadius(string theme, LampForm form) => form switch
    {
        _ when form != LampForm.Grand && Family(theme) == LampFamily.Panel => 54,
        LampForm.Grand => 46,
        LampForm.Pendant => Family(theme) == LampFamily.Beam ? 27 : 19,
        _ => 22,
    };

    /// <summary>Panels are part of the ceiling at any height. Everything else hangs from a high one.</summary>
    internal static bool LampIsPanel(string theme) => Family(theme) == LampFamily.Panel;

    private enum LampFamily { Hoop, Beam, Bowl, Crystal, Globe, Dish, Paper, Tiers, Sun, Panel, Bulbs, Silk, Chandelier, Sputnik }

    private static LampFamily Family(string theme) => theme switch
    {
        "cathedral" => LampFamily.Hoop,
        "stone_keep" => LampFamily.Beam,
        "infernal" or "jungle_ruin" => LampFamily.Bowl,
        "elder_runic" or "frozen_keep" or "salt_palace" => LampFamily.Crystal,
        "brassworks" or "tideglass" => LampFamily.Globe,
        "foundry" or "undercity" => LampFamily.Dish,
        "dojo" => LampFamily.Paper,
        "deco_tower" => LampFamily.Tiers,
        "sun_temple" => LampFamily.Sun,
        "installation" or "orbital_station" or "neon_district" or "void_platforms" => LampFamily.Panel,
        "canopy_lab" or "hive" => LampFamily.Bulbs,
        "silk_lantern" => LampFamily.Silk,
        "chandelier" => LampFamily.Chandelier,
        "sputnik" => LampFamily.Sputnik,
        _ => LampFamily.Dish,
    };

    /// <summary>
    /// A ceiling lamp in the manner of a theme. <paramref name="along"/> follows the pattern of the ceiling and
    /// <paramref name="drop"/> is the length of the chain or rod between the ceiling and the lamp. A flat fitting on a
    /// sloped ceiling takes the slope from <paramref name="up"/>, which points into the ceiling.
    /// </summary>
    internal static DecorMeshData GenerateLamp(string theme, LampForm form, Vector3 origin, Vector3 along, float drop,
        string materialName = "", DecorColorGrade? colorGrade = null, Vector3? up = null)
    {
        var mesh = new DecorMeshData { MaterialName = materialName, ColorGrade = colorGrade ?? DecorColorGrade.Identity, IsSoft = true };
        Vector3 u = up ?? Vector3.UnitZ;
        BuildLamp(mesh, origin, Vector3.Normalize(along - u * Vector3.Dot(along, u)), u, theme, form, drop, 1);
        mesh.RecalculateBounds();
        return mesh;
    }

    private static void BuildLamp(DecorMeshData mesh, Vector3 o, Vector3 x, Vector3 u, string theme, LampForm form, float drop, float s)
    {
        var l = new LampBuilder(mesh, o, x, Vector3.Cross(u, x), -u, s);
        var family = Family(theme);
        if (family == LampFamily.Panel) { if (form == LampForm.Grand) l.Halo(theme, drop); else l.Panel(theme); return; }
        if (form == LampForm.Flush) { l.Flush(family, theme); return; }
        bool grand = form == LampForm.Grand;
        switch (family)
        {
            case LampFamily.Hoop: l.Hoops(grand, drop); break;
            case LampFamily.Beam: l.Beams(grand, drop); break;
            case LampFamily.Bowl: l.Bowl(theme, grand, drop); break;
            case LampFamily.Crystal: l.Crystal(theme, grand, drop); break;
            case LampFamily.Globe: l.Globes(theme, grand, drop); break;
            case LampFamily.Paper: l.Paper(grand, drop); break;
            case LampFamily.Tiers: l.Tiers(grand, drop); break;
            case LampFamily.Sun: l.Sun(grand, drop); break;
            case LampFamily.Bulbs: l.Bulbs(theme, grand, drop); break;
            case LampFamily.Silk: l.Silk(grand, drop); break;
            case LampFamily.Chandelier: l.Chandelier(grand, drop); break;
            case LampFamily.Sputnik: l.Sputnik(grand, drop); break;
            default: l.Dish(theme, grand, drop); break;
        }
    }

    /// <summary>Lamp parts round one axis. Heights count downwards from the ceiling.</summary>
    private sealed partial class LampBuilder(DecorMeshData mesh, Vector3 o, Vector3 x, Vector3 y, Vector3 down, float s)
    {
        private const float Uv = 1 / 64f;
        private static readonly Vector4 Iron = new(.085f, .072f, .064f, 1), Edge = new(.30f, .235f, .165f, 1), Gilt = new(.71f, .43f, .15f, 1),
            Steel = new(.24f, .26f, .28f, 1), Dark = new(.075f, .080f, .088f, 1), Timber = new(.20f, .108f, .052f, .75f), Wax = new(.70f, .62f, .48f, 1);

        private Vector3 P(float px, float py, float z) => o + (x * px + y * py + down * z) * s;

        /// <summary>A solid of revolution, given as height and radius from the top down.</summary>
        private void Turned(Vector3 at, int sides, Vector4 colour, bool smooth, params Vector2[] profile)
        {
            for (int i = 0; i + 1 < profile.Length; i++)
            {
                float h = profile[i + 1].X - profile[i].X;
                if (h > .01f) AddPrism(mesh, at + down * (profile[i].X * s), x, y, down, profile[i].Y * s, profile[i + 1].Y * s, h * s, sides, Uv, colour, smooth,
                    capBottom: i == 0 || profile[i - 1].X == profile[i].X, capTop: i + 2 == profile.Length || profile[i + 2].X == profile[i + 1].X);
            }
        }

        /// <summary>A flat ring with four faces.</summary>
        private void Hoop(float z, float h, float inner, float outer, int sides, Vector4 colour, Vector4? inside = null, Vector4? under = null, float turn = 0)
        {
            for (int i = 0; i < sides; i++)
            {
                var (s0, c0) = MathF.SinCos(MathF.Tau * i / sides + turn);
                var (s1, c1) = MathF.SinCos(MathF.Tau * (i + 1) / sides + turn);
                Vector3 mid = x * (c0 + c1) + y * (s0 + s1);
                float a = MathF.Tau * outer * i / sides * Uv, b = MathF.Tau * outer * (i + 1) / sides * Uv, v = h * Uv, w = (outer - inner) * Uv;
                Vector3 At(float r, float c, float si, float d) => P(r * c, r * si, z + d);
                AddFlatQuad(mesh, At(outer, c0, s0, 0), At(outer, c1, s1, 0), At(outer, c1, s1, h), At(outer, c0, s0, h), mid, new(a, 0), new(b, 0), new(b, v), new(a, v), colour);
                AddFlatQuad(mesh, At(inner, c0, s0, 0), At(inner, c1, s1, 0), At(inner, c1, s1, h), At(inner, c0, s0, h), -mid, new(a, 0), new(b, 0), new(b, v), new(a, v), inside ?? colour);
                AddFlatQuad(mesh, At(inner, c0, s0, h), At(inner, c1, s1, h), At(outer, c1, s1, h), At(outer, c0, s0, h), down, new(a, 0), new(b, 0), new(b, w), new(a, w), under ?? colour);
                AddFlatQuad(mesh, At(inner, c0, s0, 0), At(inner, c1, s1, 0), At(outer, c1, s1, 0), At(outer, c0, s0, 0), -down, new(a, 0), new(b, 0), new(b, w), new(a, w), colour);
            }
        }

        private void Rod(Vector3 a, Vector3 b, float r, Vector4 colour, int sides = 4)
        {
            var axis = b - a;
            float length = axis.Length();
            if (length < .1f) return;
            axis /= length;
            var side = Vector3.Normalize(Vector3.Cross(axis, Math.Abs(Vector3.Dot(axis, down)) > .9f ? x : down));
            AddPrism(mesh, a, side, Vector3.Cross(axis, side), axis, r * s, r * s, length, sides, Uv, colour, sides > 4, false, false);
        }

        private void Box(Vector3 at, Vector3 along, float x0, float x1, float y0, float y1, float z0, float z1, Vector4 colour)
            => AddBox(mesh, at, along, Vector3.Cross(down, along), down, x0 * s, x1 * s, y0 * s, y1 * s, z0 * s, z1 * s, Uv, colour);

        private void Rose(Vector4 colour, float r = 6)
            => Turned(o, 10, colour, false, new(0, r), new(1.4f, r), new(1.4f, r * .72f), new(3.4f, r * .3f));

        private (float X, float Y) Turn(int i, int n, float r, float phase = 0)
        {
            var (sin, cos) = MathF.SinCos(MathF.Tau * (i + phase) / n);
            return (cos * r, sin * r);
        }

        /// <summary>A cup of horn or glass round a flame on the rim of a hoop.</summary>
        private void Cups(float z, float r, int n, float size, float phase = 0)
        {
            for (int i = 0; i < n; i++)
            {
                var (px, py) = Turn(i, n, r, phase);
                var at = P(px, py, z);
                Turned(at, 6, Edge, false, new(-1, size * .55f), new(1.2f, size * 1.15f), new(2, size * .5f));
                Turned(at, 6, LampGlass, true, new(-size * 2.5f, size * .82f), new(-1, size * .72f));
                Turned(at, 6, Iron, false, new(-size * 2.5f - .7f, size * .95f), new(-size * 2.5f, size * .95f));
            }
        }

        // ---- Hanging lamps --------------------------------------------------------------------------

        // Wrought hoops with a ring of lights, after the crown lights of a nave.
        public void Hoops(bool grand, float drop)
        {
            float r = grand ? 40 : 16.5f, hub = drop + 3, z = hub + (grand ? 34 : 17);
            int n = grand ? 12 : 6;
            Rose(Iron);
            Rod(P(0, 0, 3), P(0, 0, hub), .8f, Iron);
            Turned(P(0, 0, hub), 8, Edge, false, new(-2, 1.2f), new(0, 2.6f), new(2, 1));
            for (int i = 0; i < n / 2; i++)
            {
                var (px, py) = Turn(i, n / 2, r - .8f, .25f);
                Rod(P(px * .06f, py * .06f, hub), P(px, py, z), .5f, Iron);
            }
            Hoop(z, grand ? 4.2f : 3, r - 1.5f, r, grand ? 24 : 18, Iron);
            Hoop(z + (grand ? 1.4f : 1), grand ? 1.4f : 1, r, r + .7f, grand ? 24 : 18, Gilt);
            Cups(z - 1, r - .7f, n, grand ? 3.3f : 2.5f);
            if (!grand)
            {
                Turned(P(0, 0, hub), 6, Iron, false, new(2, .8f), new(z - hub + 3, .8f), new(z - hub + 5, 2), new(z - hub + 7.5f, .2f));
                for (int i = 0; i < 3; i++) { var (px, py) = Turn(i, 3, r - 1); Rod(P(0, 0, z + 1.5f), P(px, py, z + 1.5f), .55f, Iron); }
                return;
            }
            Hoop(z - 17, 3.2f, 21.6f, 23, 18, Iron);
            Hoop(z - 16, 1.1f, 23, 23.6f, 18, Gilt);
            Cups(z - 18, 22.3f, 6, 2.9f, .5f);
            for (int i = 0; i < 6; i++) { var (px, py) = Turn(i, 6, r - 1); Rod(P(0, 0, z + 2), P(px, py, z + 2), .8f, Iron); }
            Turned(P(0, 0, z), 8, Edge, false, new(-2, 1.5f), new(1, 4.6f), new(4, 4.6f), new(7, 2), new(12, .3f));
            Rod(P(0, 0, hub), P(0, 0, z), 1.1f, Iron, 6);
        }

        // Crossed timbers with a lantern at every end.
        public void Beams(bool grand, float drop)
        {
            float r = grand ? 40 : 21, z = drop + (grand ? 30 : 17), t = grand ? 3.2f : 2.3f;
            Rose(Iron);
            Rod(P(0, 0, 3), P(0, 0, drop + 4), .9f, Iron);
            Turned(P(0, 0, drop + 4), 6, Iron, false, new(-1, 1), new(1, 2.4f), new(3, 1));
            for (int k = 0; k < 2; k++)
            {
                var along = k == 0 ? x : y;
                Box(P(0, 0, z + k * .02f), along, -r, r, -t, t, -t, t, Timber);
                foreach (int side in new[] { -1, 1 })
                {
                    Rod(P(0, 0, drop + 5), P(0, 0, z - t) + along * (side * (r - 5) * s), .5f, Iron);
                    Box(P(0, 0, z), along, side * (r - 7), side * (r - 4.6f), -t - .5f, t + .5f, -t - .5f, t + .5f, Iron);
                    Lantern(P(0, 0, z + t) + along * (side * (r - 5.8f) * s), grand ? 1.25f : .86f);
                }
            }
            Box(P(0, 0, z), x, -t - 1, t + 1, -t - 1, t + 1, -t - .8f, t + .8f, Iron);
            if (grand) Lantern(P(0, 0, z + t), 1.7f);
        }

        private void Lantern(Vector3 at, float k)
        {
            Turned(at, 6, Iron, false, new(0, .7f * k), new(2.4f * k, .7f * k), new(2.4f * k, 1.6f * k), new(4.6f * k, 5 * k), new(5.3f * k, 5 * k));
            Turned(at, 6, LampGlass, true, new(5.3f * k, 3.9f * k), new(12 * k, 3.3f * k));
            Turned(at, 6, Iron, false, new(12 * k, 4.3f * k), new(13 * k, 4.3f * k), new(14.4f * k, 1.6f * k));
            for (int i = 0; i < 6; i += 2)
            {
                var (px, py) = Turn(i, 6, k);
                Rod(at + (x * px * 4.3f + y * py * 4.3f + down * (5 * k)) * s, at + (x * px * 3.9f + y * py * 3.9f + down * (12.4f * k)) * s, .42f, Iron);
            }
        }

        // A bowl of embers or burning oil on three chains.
        public void Bowl(string theme, bool grand, float drop)
        {
            float r = grand ? 34 : 15, z = drop + (grand ? 34 : 19);
            var metal = theme == "jungle_ruin" ? new Vector4(.30f, .20f, .085f, 1) : Iron;
            var rim = theme == "jungle_ruin" ? Gilt : Edge;
            Rose(metal);
            Rod(P(0, 0, 3), P(0, 0, drop + 3), .8f, metal);
            Turned(P(0, 0, drop + 3), 6, rim, false, new(-1, 1), new(1, 2.4f), new(2.6f, .8f));
            for (int i = 0; i < 3; i++) { var (px, py) = Turn(i, 3, r - .4f, .5f); Rod(P(0, 0, drop + 4), P(px, py, z), .55f, metal); }
            Hoop(z, 2.2f, r - 2.4f, r + .8f, 16, rim);
            // The glow shows over the rim and through slots in the side.
            float h = r * .62f;
            Turned(P(0, 0, z), 12, metal, false, new(2.2f, r - .4f), new(h * .42f, r * .93f));
            Turned(P(0, 0, z), 12, LampGlass, true, new(h * .42f, r * .86f), new(h * .66f, r * .74f));
            Turned(P(0, 0, z), 12, metal, false, new(h * .66f, r * .80f), new(h * .9f, r * .5f), new(h, r * .2f), new(h + 2, r * .12f), new(h + 4.5f, .2f));
            for (int i = 0; i < 6; i++)
            {
                var (px, py) = Turn(i, 6, 1);
                Rod(P(px * r * .95f, py * r * .95f, z + h * .38f), P(px * r * .79f, py * r * .79f, z + h * .7f), grand ? 1.5f : .9f, metal);
            }
            for (int i = 0; i < (grand ? 7 : 4); i++)
            {
                var (px, py) = Turn(i, grand ? 7 : 4, i == 0 ? 0 : r * .46f);
                AddPrism(mesh, P(px, py, z + 1.4f), x, y, -down, r * .19f * s, 0, r * (i == 0 ? .62f : .42f) * s, 6, Uv, LampGlass, true, false);
            }
        }

        // A cut crystal held in a claw. The large one has a ring of splinters.
        public void Crystal(string theme, bool grand, float drop)
        {
            float k = grand ? 2.1f : 1;
            float z = drop + 5;
            var metal = theme == "salt_palace" ? Gilt * new Vector4(.8f, .8f, .8f, 1) : theme == "frozen_keep" ? Steel : Edge;
            Rose(metal);
            Rod(P(0, 0, 3), P(0, 0, z), .8f, metal);
            Turned(P(0, 0, z), 6, metal, false, new(0, 1.2f * k), new(2.5f * k, 5.4f * k), new(4.2f * k, 5.4f * k), new(5.5f * k, 3.4f * k));
            Turned(P(0, 0, z), 6, LampGlass, false, new(4.4f * k, 3.2f * k), new(11 * k, 6.4f * k), new(28 * k, .1f));
            Hoop(z + 10 * k, 1.8f * k, 6.6f * k, 8.2f * k, 6, metal);
            for (int i = 0; i < 6; i++)
            {
                var (px, py) = Turn(i, 6, 1);
                Rod(P(px * 5 * k, py * 5 * k, z + 3.4f * k), P(px * 7.6f * k, py * 7.6f * k, z + 11 * k), .6f * k, metal);
            }
            if (!grand) return;
            Hoop(z + 22, 2.4f, 35, 37.4f, 12, metal);
            for (int i = 0; i < 12; i++)
            {
                var (px, py) = Turn(i, 12, 36.2f, .5f);
                bool even = i % 2 == 0;
                if (i % 3 == 0) Rod(P(px * .16f, py * .16f, z + 4), P(px, py, z + 22), .7f, metal);
                Turned(P(px, py, z + 24), 4, metal, false, new(-1.4f, 1.4f), new(1.2f, 2.6f));
                Turned(P(px, py, z + 24), 4, LampGlass, false, new(1.2f, 2.1f), new(even ? 5 : 3.8f, 3), new(even ? 17 : 11, .1f));
            }
        }

        // Glass globes in brass. A spreader carries six of them in a hall.
        public void Globes(string theme, bool grand, float drop)
        {
            var brass = theme == "tideglass" ? new Vector4(.13f, .33f, .30f, 1) : new Vector4(.56f, .335f, .12f, 1);
            Rose(brass);
            if (!grand)
            {
                Rod(P(0, 0, 3), P(0, 0, drop + 6), 1.1f, brass, 6);
                Globe(P(0, 0, drop + 6), 9.4f, brass);
                return;
            }
            float z = drop + 14, r = 34;
            Rod(P(0, 0, 3), P(0, 0, z), 1.8f, brass, 8);
            Turned(P(0, 0, z), 10, brass, false, new(-7, 2.2f), new(-5, 4.4f), new(2, 6.4f), new(5, 6.4f), new(8, 3), new(12, .4f));
            Hoop(z - .8f, 1.8f, r * .56f, r * .56f + 1.8f, 24, brass);
            for (int i = 0; i < 6; i++)
            {
                var (px, py) = Turn(i, 6, r);
                Rod(P(px * .1f, py * .1f, z), P(px, py, z), 1.3f, brass, 6);
                Rod(P(px * .12f, py * .12f, z - 9), P(px * .57f, py * .57f, z), .7f, brass);
                Turned(P(px, py, z), 8, brass, false, new(-2.4f, 1.2f), new(-1.5f, 2.3f), new(2, 2.3f));
                Globe(P(px, py, z + 2), 7.4f, brass);
            }
        }

        private void Globe(Vector3 at, float r, Vector4 brass)
        {
            Turned(at, 10, brass, false, new(0, r * .22f), new(r * .28f, r * .7f), new(r * .52f, r * .74f));
            float c = r * 1.18f;
            var ball = new Vector2[7];
            for (int i = 0; i < 7; i++) { float t = -.70f + i * .27f; ball[i] = new(c + r * .92f * MathF.Sin(t * 1.35f), r * .92f * MathF.Cos(Math.Min(1.5f, t * 1.35f))); }
            Turned(at, 12, LampGlass, true, ball);

            void Ring(float z, float inner, float outer, float h)
            {
                for (int i = 0; i < 12; i++)
                {
                    var (ax, ay) = Turn(i, 12, 1);
                    var (bx, by) = Turn(i + 1, 12, 1);
                    Vector3 Q(float px, float py, float d) => at + (X(px, py) + Down * d) * Scale;
                    AddFlatQuad(Mesh, Q(ax * outer, ay * outer, z), Q(bx * outer, by * outer, z), Q(bx * outer, by * outer, z + h), Q(ax * outer, ay * outer, z + h),
                        X(ax + bx, ay + by), new(0, 0), new(.1f, 0), new(.1f, .05f), new(0, .05f), brass);
                    foreach (int k in new[] { 0, 1 })
                        AddFlatQuad(Mesh, Q(ax * inner, ay * inner, z + k * h), Q(bx * inner, by * inner, z + k * h), Q(bx * outer, by * outer, z + k * h), Q(ax * outer, ay * outer, z + k * h),
                            Down * (k * 2 - 1), new(0, 0), new(.1f, 0), new(.1f, .05f), new(0, .05f), brass);
                }
            }
            Ring(c - .6f, r * .9f, r * 1.08f, 1.3f);
            for (int i = 0; i < 4; i++)
            {
                var (px, py) = Turn(i, 4, 1, .5f);
                Vector3 last = default;
                for (int k = 0; k <= 5; k++)
                {
                    float t = -.75f + k * .46f;
                    var point = at + (X(px, py) * (r * 1.03f * MathF.Cos(Math.Min(1.52f, t))) + down * (c + r * 1.03f * MathF.Sin(Math.Min(1.52f, t)))) * s;
                    if (k > 0) Rod(last, point, .45f, brass, 3);
                    last = point;
                }
            }
            Turned(at, 6, brass, false, new(c + r * .93f, 1.9f), new(c + r * 1.13f, 1.9f), new(c + r * 1.4f, .2f));
        }

        private Vector3 X(float px, float py) => x * px + y * py;
        private Vector3 Down => down;
        private DecorMeshData Mesh => mesh;
        private float Scale => s;

        // An enamelled works lamp: a wide shade, a bright inside and a guard over the glass.
        public void Dish(string theme, bool grand, float drop)
        {
            var enamel = theme == "undercity" ? new Vector4(.20f, .23f, .10f, 1) : new Vector4(.13f, .16f, .17f, 1);
            var inner = new Vector4(.62f, .60f, .54f, 1);
            float r = grand ? 36 : 17, z = drop + (grand ? 12 : 7);
            Rose(Steel);
            if (grand) for (int i = 0; i < 3; i++) { var (px, py) = Turn(i, 3, r * .52f); Rod(P(px * .15f, py * .15f, 3), P(px, py, z + r * .2f), .8f, Steel); }
            else Rod(P(0, 0, 3), P(0, 0, z), 1.1f, Steel, 6);
            Turned(P(0, 0, z), 8, Steel, false, new(-5, r * .13f), new(-3, r * .24f), new(2, r * .24f), new(3, r * .19f));
            Turned(P(0, 0, z), 16, enamel, true, new(1, r * .2f), new(r * .14f, r * .42f), new(r * .3f, r * .78f), new(r * .47f, r));
            Hoop(z + r * .47f, 1.6f, r - 1.2f, r + .5f, 16, enamel, inner, Edge);
            // The inside faces the other way, so it is drawn as a ceiling of its own under the shade.
            Hoop(z + r * .36f, r * .10f, r * .46f, r * .95f, 16, enamel, inner, inner);
            Turned(P(0, 0, z), 12, LampGlass, true, new(r * .30f, r * .44f), new(r * .50f, r * .40f), new(r * .62f, r * .24f), new(r * .66f, r * .04f));
            for (int i = 0; i < 4; i++)
            {
                var (px, py) = Turn(i, 4, 1, .5f);
                Rod(P(px * r * .48f, py * r * .48f, z + r * .46f), P(px * r * .33f, py * r * .33f, z + r * .64f), .55f, Steel, 3);
                Rod(P(px * r * .33f, py * r * .33f, z + r * .64f), P(0, 0, z + r * .73f), .55f, Steel, 3);
            }
        }

        // Paper on bamboo ribs. Three of different sizes share a hall.
        public void Paper(bool grand, float drop)
        {
            Rose(Timber, 5);
            if (!grand) { Lampion(0, 0, 3, drop + 5, 14.5f, 25); return; }
            Lampion(0, 0, 3, drop + 26, 21, 36);
            Lampion(-25, 9, 3, drop + 12, 12.5f, 22);
            Lampion(20, -19, 3, drop + 4, 12.5f, 22);
            foreach (var (px, py) in new[] { (-25f, 9f), (20f, -19f) }) Turned(P(px, py, 0), 8, Timber, false, new(0, 3.4f), new(2, 3.4f), new(3.4f, 1));
        }

        private void Lampion(float px, float py, float from, float z, float r, float h)
        {
            var at = P(px, py, z);
            Rod(P(px, py, from), at, .6f, Iron);
            Turned(at, 12, Timber, false, new(-1.6f, r * .2f), new(-1.6f, r * .5f), new(1, r * .5f));
            const int Ribs = 6;
            static float Round(float t) => .52f + .48f * MathF.Pow(MathF.Sin(MathF.PI * (.06f + t * .88f)), .62f);
            for (int i = 0; i < Ribs; i++)
            {
                float a = i / (float)Ribs, b = (i + 1) / (float)Ribs;
                Turned(at, 14, LampGlass, true, new(a * h + 1, r * Round(a)), new(b * h + 1, r * Round(b)));
                if (i > 0) Turned(at, 14, Timber, false, new(a * h + .72f, r * Round(a) + .42f), new(a * h + 1.28f, r * Round(a) + .42f));
            }
            Turned(at, 12, Timber, false, new(h + 1, r * .5f), new(h + 3.4f, r * .5f), new(h + 3.4f, r * .2f), new(h + 6, .4f));
        }

        // Stepped rings of frosted glass between polished bands.
        public void Tiers(bool grand, float drop)
        {
            float k = grand ? 2.25f : 1, z = drop + 7;
            Rose(Gilt, 7);
            for (int i = 0; i < 3; i++) { var (px, py) = Turn(i, 3, 14 * k, .5f); Rod(P(px * .2f / k, py * .2f / k, 3), P(px, py, z), .6f, Gilt); }
            int tiers = grand ? 4 : 3;
            float r = 18.5f * k, step = grand ? 9.4f : 5.4f, at = z;
            for (int i = 0; i < tiers; i++)
            {
                Hoop(at, 1.3f * (grand ? 1.5f : 1), r - 5 * k, r + .8f, 24, Gilt, null, Gilt);
                float band = 1.3f * (grand ? 1.5f : 1);
                Turned(P(0, 0, at), 24, LampGlass, true, new(band, r - .4f), new(step, r - .9f));
                at += step;
                r *= grand ? .70f : .64f;
            }
            Turned(P(0, 0, at), 12, Gilt, false, new(0, r * 1.5f), new(1.6f, r * 1.5f), new(3, r * .7f), new(5 * MathF.Sqrt(k), .3f));
        }

        // A disc of light with gilded rays.
        public void Sun(bool grand, float drop)
        {
            float k = grand ? 2.2f : 1, z = drop + 14 * MathF.Sqrt(k), r = 10.5f * k;
            Rose(Gilt, 6);
            Rod(P(0, 0, 3), P(0, 0, drop + 3), .9f, Gilt, 6);
            Turned(P(0, 0, drop + 3), 8, Gilt, false, new(-1, 1), new(1, 2.4f), new(3, .8f));
            for (int i = 0; i < 4; i++) { var (px, py) = Turn(i, 4, r + 1); Rod(P(0, 0, drop + 4), P(px, py, z), .55f, Gilt); }
            Hoop(z, 2.6f * MathF.Sqrt(k), r - .6f, r + 1.6f, 20, Gilt);
            Turned(P(0, 0, z), 20, LampGlass, true, new(.6f, r - .6f), new(2.8f * k, r * .82f), new(4.2f * k, r * .42f), new(4.7f * k, r * .06f));
            for (int i = 0; i < 16; i++)
            {
                float tip = i % 2 == 0 ? 18 * k : 14.4f * k, root = r + 1.4f, w = 1.7f * k;
                var (cx, cy) = Turn(i, 16, 1);
                Vector3 Q(float along, float side, float d) => P(cx * along - cy * side, cy * along + cx * side, z + d);
                float t = 1.1f;
                foreach (int up in new[] { 0, 1 })
                {
                    // A ridge down the middle of every ray catches the light.
                    float edge = up == 0 ? .8f : t, crest = up == 0 ? -.4f : t + .9f;
                    foreach (int side in new[] { -1, 1 })
                        AddTriangle(mesh, Q(root, side * w, edge), Q(root, 0, crest), Q(tip, 0, t), up == 0 ? -down : down, up == 0 ? -down : down, up == 0 ? -down : down,
                            default, new(.1f, 0), new(0, .2f), Gilt, Gilt, Gilt);
                }
            }
        }

        // Bell flowers or egg sacs on bent stems.
        public void Bulbs(string theme, bool grand, float drop)
        {
            bool hive = theme == "hive";
            var stem = hive ? new Vector4(.13f, .055f, .06f, .75f) : new Vector4(.075f, .15f, .05f, .75f);
            var leaf = hive ? new Vector4(.30f, .10f, .085f, .75f) : new Vector4(.13f, .28f, .075f, .75f);
            Turned(o, 8, stem, true, new(0, 7), new(2, 5.4f), new(6, 1.8f));
            int n = grand ? 7 : 3;
            for (int i = 0; i < n; i++)
            {
                bool middle = grand && i == 0;
                var (px, py) = Turn(i, grand ? 6 : 3, middle ? 0 : grand ? 27 : 9.5f, .15f);
                float length = drop + 9 + (middle ? 22 : (i * 5 % 3) * (grand ? 9 : 5)), size = middle ? 8.8f : grand ? 6.8f : 5.2f;
                Vector3 last = P(0, 0, 2);
                for (int j = 1; j <= 5; j++)
                {
                    float t = j / 5f, bow = MathF.Sin(t * MathF.PI * .5f);
                    var point = P(px * bow, py * bow, 2 + (length - 2) * t * (.55f + .45f * t));
                    Rod(last, point, .95f - .4f * t, stem, 5);
                    last = point;
                }
                Turned(P(px, py, length), 8, stem, true, new(-1, .8f), new(2, size * .5f), new(size * .55f, size * .72f));
                Turned(P(px, py, length), 10, LampGlass, true, new(size * .45f, size * .66f), new(size * .95f, size * .98f), new(size * 1.6f, size * .92f), new(size * 2.15f, size * .5f), new(size * 2.35f, .3f));
                for (int k = 0; k < 5; k++)
                {
                    var (lx, ly) = Turn(k, 5, 1, i * .37f);
                    Vector3 Q(float r, float side, float d) => P(px + lx * r - ly * side, py + ly * r + lx * side, length + d);
                    float r0 = size * .5f, r1 = size * 1.12f, r2 = size * .98f, w = size * .42f;
                    AddDoubleSidedQuad(mesh, Q(r0, -w * .4f, 1.6f), Q(r0, w * .4f, 1.6f), Q(r1, w, size * .75f), Q(r1, -w, size * .75f), X(lx, ly), new(0, 0), new(.1f, 0), new(.1f, .1f), new(0, .1f), leaf);
                    AddDoubleSidedQuad(mesh, Q(r1, -w, size * .75f), Q(r1, w, size * .75f), Q(r2, .1f, size * 1.7f), Q(r2, -.1f, size * 1.7f), X(lx, ly), new(0, 0), new(.1f, 0), new(.1f, .1f), new(0, .1f), leaf);
                }
            }
        }

        // ---- Fittings that lie on the ceiling -------------------------------------------------------

        // A light that fills one panel of the ceiling grid.
        public void Panel(string theme)
        {
            bool neon = theme == "neon_district";
            float a = 53, b = neon ? 12 : 23, d = 3.4f;
            var frame = theme == "installation" ? Steel : Dark;
            foreach (int side in new[] { -1, 1 })
            {
                Box(o, x, -a, a, side * b, side * (b - 2.6f), 0, d, frame);
                Box(o, y, -b + 2.6f, b - 2.6f, side * a, side * (a - 2.6f), 0, d, frame);
            }
            Box(o, x, -a + 2.6f, a - 2.6f, -b + 2.6f, b - 2.6f, 0, .7f, frame);
            if (neon)
            {
                foreach (int side in new[] { -1, 1 })
                    AddPrism(mesh, P(-a + 4, side * 4.6f, 2.5f), y, down, x, 1.5f * s, 1.5f * s, (a * 2 - 8) * s, 8, Uv, LampGlass, true, false, false);
                foreach (float at in new[] { -a * .5f, 0, a * .5f }) Box(o, y, -b + 2.6f, b - 2.6f, at - .8f, at + .8f, .7f, 4.4f, frame);
                return;
            }
            int bays = theme == "void_platforms" ? 1 : 3;
            float inner = a - 5, gap = 3, width = (inner * 2 - gap * (bays - 1)) / bays;
            for (int i = 0; i < bays; i++)
            {
                float from = -inner + i * (width + gap);
                Box(o, x, from, from + width, -b + 5, b - 5, .7f, 2.1f, LampPanel);
            }
            if (theme == "installation")
                for (int i = 1; i < 12; i++) Box(o, y, -b + 2.6f, b - 2.6f, -a + 2.6f + i * (a * 2 - 5.2f) / 12 - .35f, -a + 2.6f + i * (a * 2 - 5.2f) / 12 + .35f, 2.1f, 3.2f, frame);
        }

        // A ring of light on thin wires.
        public void Halo(string theme, float drop)
        {
            float z = drop + 10, r = 44;
            int sides = theme == "void_platforms" ? 6 : theme == "neon_district" ? 4 : 32;
            float turn = sides == 4 ? MathF.PI / 4 : 0;
            Turned(o, 12, Dark, false, new(0, 9), new(2.2f, 9), new(3.2f, 6));
            for (int i = 0; i < Math.Min(sides, 4); i++)
            {
                var (px, py) = Turn(i, Math.Min(sides, 4), r - 3.6f, turn / MathF.Tau * Math.Min(sides, 4));
                Rod(P(px * .12f, py * .12f, 3), P(px, py, z), .35f, Steel, 3);
            }
            Hoop(z, 3.4f, r - 7, r, sides, Dark, Dark, Dark, turn);
            Hoop(z + 3.4f, 1.4f, r - 6, r - 1.2f, sides, LampPanel, LampPanel, LampPanel, turn);
            if (theme != "orbital_station" && theme != "installation") return;
            Hoop(z - 7, 2.6f, r * .5f - 4.4f, r * .5f, sides, Dark, Dark, Dark, turn);
            Hoop(z - 4.4f, 1.1f, r * .5f - 3.6f, r * .5f - .9f, sides, LampPanel, LampPanel, LampPanel, turn);
        }

        // Close to the ceiling, where a hanging lamp would be in the way.
        public void Flush(LampFamily family, string theme)
        {
            switch (family)
            {
                case LampFamily.Paper or LampFamily.Silk:
                    foreach (int side in new[] { -1, 1 })
                    {
                        Box(o, x, -21, 21, side * 21, side * 18.4f, 0, 7, Timber);
                        Box(o, y, -18.4f, 18.4f, side * 21, side * 18.4f, 0, 7, Timber);
                        Box(o, x, -18.4f, 18.4f, side * 6.2f - .55f, side * 6.2f + .55f, 5, 6.6f, Timber);
                        Box(o, y, -18.4f, 18.4f, side * 6.2f - .55f, side * 6.2f + .55f, 5, 6.55f, Timber);
                    }
                    Box(o, x, -18.4f, 18.4f, -18.4f, 18.4f, 0, 5, LampPanel);
                    return;
                case LampFamily.Tiers or LampFamily.Chandelier:
                    Turned(o, 8, Gilt, false, new(0, 20), new(1.8f, 20));
                    Turned(o, 8, LampGlass, false, new(1.8f, 18.6f), new(5, 18));
                    Turned(o, 8, Gilt, false, new(5, 14.6f), new(6.4f, 14.6f));
                    Turned(o, 8, LampGlass, false, new(6.4f, 13.2f), new(9, 12.6f));
                    Turned(o, 8, Gilt, false, new(9, 7), new(10.4f, 7), new(12, 2));
                    return;
                case LampFamily.Sun or LampFamily.Sputnik:
                    Turned(o, 20, Gilt, false, new(0, 19), new(1.2f, 19), new(2.6f, 14));
                    Hoop(1, 3, 11, 13, 20, Gilt);
                    Turned(o, 20, LampGlass, true, new(2.6f, 11), new(5.4f, 9), new(7, 4.4f), new(7.4f, .5f));
                    return;
                case LampFamily.Crystal:
                    Turned(o, 6, theme == "frozen_keep" ? Steel : Edge, false, new(0, 13), new(2, 13), new(3.6f, 9));
                    Turned(o, 6, LampGlass, false, new(3.6f, 7.6f), new(8, 6), new(14, .2f));
                    return;
                case LampFamily.Bulbs:
                    Turned(o, 9, theme == "hive" ? new(.13f, .055f, .06f, .75f) : new(.10f, .20f, .06f, .75f), true, new(0, 15), new(2, 13), new(5, 9.5f));
                    Turned(o, 12, LampGlass, true, new(4, 9.6f), new(7, 9.2f), new(10.5f, 6), new(12, 1));
                    return;
                case LampFamily.Hoop or LampFamily.Beam or LampFamily.Bowl:
                    Turned(o, 6, Iron, false, new(0, 13), new(1.6f, 13), new(3.4f, 10));
                    Turned(o, 6, LampGlass, false, new(3.4f, 8.8f), new(11, 7.6f));
                    Turned(o, 6, Iron, false, new(11, 9), new(12.4f, 9), new(14, 4), new(16, .4f));
                    for (int i = 0; i < 6; i++) { var (px, py) = Turn(i, 6, 1); Rod(P(px * 9.4f, py * 9.4f, 3), P(px * 8.4f, py * 8.4f, 11.6f), .6f, Iron); }
                    return;
                default:
                    var metal = family == LampFamily.Globe ? theme == "tideglass" ? new Vector4(.13f, .33f, .30f, 1) : new Vector4(.56f, .335f, .12f, 1) : Steel;
                    Turned(o, 16, metal, false, new(0, 15), new(2.4f, 15), new(4, 12.4f));
                    Turned(o, 14, LampGlass, true, new(4, 10.6f), new(7, 9.8f), new(10, 6.6f), new(11.2f, 1));
                    Hoop(5.6f, 1.2f, 10.6f, 11.8f, 14, metal);
                    for (int i = 0; i < 4; i++)
                    {
                        var (px, py) = Turn(i, 4, 1, .5f);
                        Rod(P(px * 12, py * 12, 3.6f), P(px * 10.8f, py * 10.8f, 7.6f), .7f, metal, 3);
                        Rod(P(px * 10.8f, py * 10.8f, 7.6f), P(0, 0, 12.4f), .7f, metal, 3);
                    }
                    return;
            }
        }
    }
}
