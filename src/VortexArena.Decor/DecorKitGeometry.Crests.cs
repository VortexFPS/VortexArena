using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    /// <summary>
    /// The themes that have a centrepiece of their own for the middle bay of a long wall: a gear train, a stained window, a
    /// viewport. It is part of the wall. It fills the field between two piers and takes the colours of the district.
    /// </summary>
    public static IReadOnlyList<string> CrestThemes { get; } =
    [
        "brassworks", "canopy_lab", "cathedral", "deco_tower", "dojo", "elder_runic", "foundry", "frozen_keep", "hive", "infernal", "installation",
        "jungle_ruin", "neon_district", "orbital_station", "salt_palace", "stone_keep", "sun_temple", "tideglass", "undercity", "void_platforms",
    ];

    /// <summary>Every centrepiece that a theme may ask for by name.</summary>
    public static IReadOnlyList<string> CrestStyles { get; } =
    [
        .. CrestThemes, "aedicule", "fretwork_gate", "tile_star", "war_shield", "step_fret", "proscenium", "bookcase", "dharma_wheel", "niche_wall", "composition",
        "starburst_clock", "arcade_screen", "candy_swirl", "airlock", "reactor_ring", "porthole", "orrery", "geode", "coral_fan", "mushrooms",
    ];

    private static bool BuildCrest(OrderPen pen, string order, string theme, Box2 b, float q, OrderPaint p, int seed)
    {
        const float least = 50;
        if (b.Width < least || b.Height < least) return false;
        // Every centrepiece has a shape of its own. What is left of a long or a tall field gets plain panels.
        (float wide, float tall) = theme switch
        {
            "brassworks" => (1.7f, 1.25f),
            "installation" => (1.7f, 1.05f),
            "neon_district" or "orbital_station" => (1.75f, 1.1f),
            "canopy_lab" or "jungle_ruin" => (1.7f, 1.45f),
            "cathedral" => (1.5f, 1.9f),
            "infernal" => (1.25f, 1.7f),
            "deco_tower" => (1.3f, 1.7f),
            "hive" => (1.45f, 1.3f),
            "salt_palace" or "stone_keep" => (1.2f, 1.45f),
            "tideglass" => (1.35f, 1.3f),
            _ => MotifShape(theme) ?? (1.12f, 1.12f),
        };
        const float gap = 5;
        if (b.Height > b.Width * tall + 34)
        {
            float split = b.Y1 - b.Width * tall;
            // The plain panel goes to the foot, where it is out of the way of the eye.
            BuildField(pen, order, b with { Y1 = split - gap }, q, p, -1, false);
            b = b with { Y0 = split };
        }
        else if (b.Width > b.Height * wide + 44)
        {
            float half = b.Height * wide * .5f, x = (b.X0 + b.X1) * .5f;
            BuildField(pen, order, b with { X1 = x - half - gap }, q, p, -1, false);
            BuildField(pen, order, b with { X0 = x + half + gap }, q, p, -1, false);
            b = b with { X0 = x - half, X1 = x + half };
        }
        var crest = new Crest(pen, b, q, p, seed);
        switch (theme)
        {
            case "brassworks": crest.GearTrain(); break;
            case "canopy_lab": crest.Conservatory(); break;
            case "cathedral": crest.StainedWindow(); break;
            case "deco_tower": crest.Skyscraper(); break;
            case "dojo": crest.MoonWindow(); break;
            case "elder_runic": crest.RuneRing(); break;
            case "foundry": crest.FurnaceDoor(); break;
            case "frozen_keep": crest.SnowCrystal(); break;
            case "hive": crest.Membrane(); break;
            case "infernal": crest.LavaWindow(); break;
            case "installation": crest.StatusBoard(); break;
            case "jungle_ruin": crest.TempleOpening(); break;
            case "neon_district": crest.NeonSkyline(); break;
            case "orbital_station": crest.Viewport(); break;
            case "salt_palace": crest.StarNiche(); break;
            case "stone_keep": crest.Heraldry(); break;
            case "sun_temple": crest.SunDisc(); break;
            case "tideglass": crest.Shell(); break;
            case "undercity": crest.Ventilator(); break;
            case "void_platforms": crest.Portal(); break;
            default: return crest.Draw(theme);
        }
        return true;
    }

    /// <summary>The centrepieces. Each one is drawn in wall coordinates inside <paramref name="b"/>.</summary>
    private sealed partial class Crest(OrderPen pen, Box2 b, float q, OrderPaint p, int seed)
    {
        // Codes that the shader reads from the alpha of a vertex.
        private const float Stone = .75f, Lit = .5f, Paper = .625f, Garden = .4375f, Leaded = .5625f, LeadedLeft = .53125f, LeadedRight = .59375f;

        private readonly float _x = (b.X0 + b.X1) * .5f, _y = b.Mid, _rim = Math.Clamp(Math.Min(b.Width, b.Height) * .055f, 3, 6.5f);
        // Round work fits inside the frame.
        private readonly float _r = Math.Min(b.Width, b.Height) * .5f - Math.Clamp(Math.Min(b.Width, b.Height) * .055f, 3, 6.5f) - 2;

        private Vector4 Quiet => new(p.Wall * .74f, Stone);
        private Vector4 Night => new(p.Frame * .24f, Stone);

        /// <summary>The light of the district with its hue brought out. A pale lamp colour looks white on a pane.</summary>
        private Vector3 Hue
        {
            get
            {
                var c = p.Light * p.Light * p.Light;
                return c / Math.Max(.001f, Math.Max(c.X, Math.Max(c.Y, c.Z)));
            }
        }

        private Vector4 Glow(float strength) => new(Hue * strength, Lit);
        private static Vector4 Pane(Vector3 c, float finish = Lit) => new(Vector3.Clamp(c, Vector3.Zero, Vector3.One), finish);
        private static Vector4 Dim(Vector4 c, float by) => new(c.X * by, c.Y * by, c.Z * by, c.W);
        private static Vector2 Polar(float a, float r) => new(MathF.Cos(a) * r, MathF.Sin(a) * r);
        private Vector2 On(float a, float r) => new Vector2(_x, _y) + Polar(a, r);

        // The part of a ring between two angles.
        private static Vector2[] Sector(Vector2 c, float r0, float r1, float a0, float a1, int n)
        {
            var path = new Vector2[n * 2 + 2];
            for (int i = 0; i <= n; i++)
            {
                float a = a0 + (a1 - a0) * i / n;
                path[i] = c + Polar(a, r1);
                path[^(i + 1)] = c + Polar(a, r0);
            }
            return path;
        }

        private static Vector2[] Star(Vector2 c, float outer, float inner, int points, float turn = MathF.PI * .5f)
        {
            var path = new Vector2[points * 2];
            for (int i = 0; i < path.Length; i++) path[i] = c + Polar(turn + MathF.PI * i / points, i % 2 == 0 ? outer : inner);
            return path;
        }

        // Cuts a polygon to a convex, anticlockwise outline.
        private static Vector2[] Clip(Vector2[] poly, Vector2[] window)
        {
            var from = new List<Vector2>(poly);
            for (int e = 0; e < window.Length && from.Count > 0; e++)
            {
                Vector2 a = window[e], d = window[(e + 1) % window.Length] - a;
                float Side(Vector2 v) => d.X * (v.Y - a.Y) - d.Y * (v.X - a.X);
                var to = new List<Vector2>();
                for (int i = 0; i < from.Count; i++)
                {
                    Vector2 s = from[i], t = from[(i + 1) % from.Count];
                    float x = Side(s), y = Side(t);
                    if (x >= 0) to.Add(s);
                    if (x >= 0 != y >= 0) to.Add(Vector2.Lerp(s, t, x / (x - y)));
                }
                from = to;
            }
            return [.. from];
        }

        private void Line(float half, float back, float front, Vector4 color, params Vector2[] path) => pen.Rib(path, half, back, front, color);

        // ---- Machines ---------------------------------------------------------------------------

        /// <summary>Three wheels in mesh behind a riveted frame.</summary>
        public void GearTrain()
        {
            pen.Fill(b.Outline, .4f, Night);
            pen.Frame(b.Outline, _rim, 0, q + 1.4f, p.Body);
            pen.Rivets(b.Inset(_rim * .3f), 26, q + 1.1f, 1.2f, p.Fitting, 6);
            float edge = _rim + 3, r = b.Height * .5f - edge, small = 0;
            Vector2 a = default, c = default;
            for (; r > 9; r *= .97f)
            {
                small = r * 7 / 12;
                float tooth = r / 12 * 1.1f;
                a = new(b.X0 + edge + r + tooth, b.Y1 - edge - r - tooth);
                c = new(0, Math.Max(b.Y0 + edge + small + tooth, a.Y - (r + small) * .86f));
                c.X = a.X + MathF.Sqrt((r + small) * (r + small) - (a.Y - c.Y) * (a.Y - c.Y));
                if (c.X + small + tooth <= b.X1 - edge && a.Y - r - tooth >= b.Y0 + edge) break;
            }
            float spare = (b.X1 - edge - (c.X + small + r / 12)) * .5f;
            a.X += spare;
            c.X += spare;
            float module = r / 12, toward = MathF.Atan2(c.Y - a.Y, c.X - a.X);
            float phase = toward + MathF.PI;
            Wheel(a, module, 24, toward + MathF.PI / 24, .5f, q + .6f, p.Fitting, 6);
            Wheel(c, module, 14, phase, .4f, q - .4f, Dim(p.Fitting, .72f), 5);
            // The third wheel goes where it clears the first and the frame.
            float third = module * 5;
            for (float at = 1.5f; at > -.3f; at -= .05f)
            {
                var o = c + Polar(at, small + third);
                if (Vector2.Distance(o, a) < r + third + module * 2.6f || o.X + third + module > b.X1 - edge || o.Y + third + module > b.Y1 - edge) continue;
                // Teeth of one wheel meet the gaps of the other.
                float u = (at - phase) * 14 / MathF.Tau;
                u -= MathF.Floor(u);
                Wheel(o, module, 10, at + MathF.PI + (u - .5f) * MathF.Tau / 10, .5f, q + .8f, Dim(p.Fitting, 1.12f), 0);
                break;
            }
        }

        private void Wheel(Vector2 c, float module, int teeth, float phase, float back, float front, Vector4 color, int spokes)
        {
            float r = module * teeth * .5f, tooth = MathF.Tau / teeth;
            var edge = new Vector2[teeth * 4];
            for (int i = 0; i < teeth; i++)
            {
                float a = phase + i * tooth;
                edge[i * 4] = c + Polar(a - tooth * .29f, r - module * 1.05f);
                edge[i * 4 + 1] = c + Polar(a - tooth * .15f, r + module * .85f);
                edge[i * 4 + 2] = c + Polar(a + tooth * .15f, r + module * .85f);
                edge[i * 4 + 3] = c + Polar(a + tooth * .29f, r - module * 1.05f);
            }
            pen.Slab(edge, back, front, .7f, color);
            float web = r - module * 2.4f, hub = Math.Max(module * 1.5f, r * .2f);
            for (int i = 0; i < spokes; i++)
            {
                // Dark openings between the spokes.
                float a = phase + (i + .5f) * MathF.Tau / spokes, half = MathF.PI / spokes - .17f;
                pen.Fill(Sector(c, hub + module * .9f, web, a - half, a + half, 4), front + .12f, Night);
            }
            if (spokes > 0) pen.Rib(Circle(c.X, c.Y, web + module * .5f, 28), module * .4f, front - .1f, front + .9f, color, closed: true);
            pen.Stud(c.X, c.Y, hub, front - .1f, front + 1.8f, color, 12);
            pen.Stud(c.X, c.Y, hub * .42f, front + 1.6f, front + 2.6f, p.Body, 6);
        }

        /// <summary>A round fire door on strap hinges, with the glow behind its grate.</summary>
        public void FurnaceDoor()
        {
            float r = _r * .8f, front = q + 1.6f;
            pen.Slab(b.Cut(8, 8, 8, 8), 0, 1.8f, .8f, Quiet);
            pen.Rivets(b.Inset(4.2f) with { X0 = b.X0 + 10, X1 = b.X1 - 10 }, 26, 1.8f, 1.3f, p.Fitting, 6);
            pen.Shade(Circle(_x, _y, r * .82f, 24), new(_x, _y - r * .2f), 2, 4, v =>
            {
                float t = Math.Clamp((v - new Vector2(_x, _y - r * .25f)).Length() / (r * .95f), 0, 1);
                return Pane(Vector3.Lerp(new(1, .5f, .13f), new(.3f, .035f, .004f), MathF.Pow(t, .7f)));
            });
            for (int i = -2; i <= 2; i++)
            {
                float x = _x + i * r * .28f, reach = MathF.Sqrt(Math.Max(0, .64f * r * r - (x - _x) * (x - _x)));
                Line(r * .045f, 1.9f, front - .4f, Dim(p.Fitting, .4f), new(x, _y - reach), new(x, _y + reach));
            }
            Line(r * .055f, 1.9f, front + .2f, Dim(p.Fitting, .4f), new(_x - r * .78f, _y + r * .12f), new(_x + r * .78f, _y + r * .12f));
            pen.Rings(Circle(_x, _y, r * 1.1f, 28), [(0, 0), (0, front - 1), (1, front), (r * .16f, front), (r * .2f, front - 1), (r * .27f, front - 1), (r * .31f, .5f)], p.Body);
            for (int i = 0; i < 14; i++)
            {
                var s = On(MathF.Tau * (i + .5f) / 14, r * 1.01f);
                pen.Stud(s.X, s.Y, r * .04f + .5f, front - .1f, front + 1, p.Fitting);
            }
            // Hinges on one side, a drop latch on the other.
            foreach (float s in new[] { -.5f, .5f })
            {
                float y = _y + s * r;
                pen.Slab(new Box2(Math.Max(b.X0 + 2, _x - r * 1.3f), y - r * .09f, _x - r * .72f, y + r * .09f).Outline, 1, front + .8f, .7f, p.Fitting);
                pen.Stud(Math.Max(b.X0 + 2, _x - r * 1.3f) + 3, y, r * .12f, 1.6f, front + 1.6f, p.Body, 8);
            }
            pen.Slab(new Box2(_x + r * .82f, _y - r * .3f, _x + r * 1.02f, _y + r * .3f).Outline, front - .4f, front + 1.4f, .8f, p.Fitting);
        }

        /// <summary>A fan in its shroud over a hazard strip.</summary>
        public void Ventilator()
        {
            float r = _r * .96f, front = q + 1.4f;
            var c = new Vector2(_x, _y);
            pen.Slab(b.Outline, 0, 1.5f, .8f, Quiet);
            pen.Fill(Circle(_x, _y, r * .9f, 28), 1.7f, Night);
            for (int i = 0; i < 7; i++)
            {
                float a = MathF.Tau * i / 7 + .2f;
                // Each blade is pitched: one edge stands off the wall, the other falls back.
                pen.Sheet(Dim(p.Fitting, .42f), At(a - .06f, .2f, front), At(a - .16f, .84f, front - .6f), At(a + .44f, .86f, 1.9f), At(a + .5f, .22f, 1.9f));
            }
            pen.Stud(_x, _y, r * .24f, 1.8f, front + 1.4f, p.Fitting, 14);
            pen.Rings(Circle(_x, _y, r, 32), [(0, 1.4f), (0, front), (.8f, front + .8f), (r * .09f, front + .8f), (r * .13f, 1.6f)], p.Body);
            foreach (float t in new[] { .42f, .66f }) pen.Rib(Circle(_x, _y, r * t, 24), .75f, front + .4f, front + 1.4f, p.Fitting, closed: true);
            for (int i = 0; i < 4; i++)
            {
                float a = MathF.PI * (.25f + .5f * i);
                Line(1.1f, front + .3f, front + 1.6f, p.Fitting, c + Polar(a, r * .2f), c + Polar(a, r * .95f));
            }
            foreach (float s in new[] { -1f, 1f })
            foreach (float t in new[] { -1f, 1f })
                pen.Stud(_x + s * (b.Width * .5f - 6), _y + t * (b.Height * .5f - 6), 2.2f, 1.4f, 2.8f, p.Fitting);
            // A painted warning in the lower corners, cut from diagonals.
            foreach (float s in new[] { -1f, 1f })
            for (int i = 0; i < 3; i++)
            {
                float x = _x + s * (b.Width * .5f - 12 - i * 7.5f), y = b.Y0 + 4;
                if (Vector2.Distance(new(x, y + 7), c) < r + 5) break;
                pen.Fill([new(x - 2, y), new(x + 1.6f, y), new(x + 5.2f, y + 7), new(x + 1.6f, y + 7)], 1.62f, p.Inlay);
            }

            Vector3 At(float a, float t, float d)
            {
                var v = c + Polar(a, r * t);
                return new(v.X, v.Y, d);
            }
        }

        /// <summary>A display wall: a sweep, a trace and a row of readings.</summary>
        public void StatusBoard()
        {
            float cut = Math.Min(12, b.Height * .12f), plate = 2.4f;
            pen.Slab(b.Cut(0, cut, 0, cut), 0, plate, 1, p.Body);
            var glass = b.Inset(_rim + 2) with { Y0 = b.Y0 + _rim + 11 };
            var hull = glass.Cut(0, cut * .6f, 0, cut * .6f);
            pen.Shade(hull, new(glass.X0 + glass.Width * .4f, glass.Mid), plate + .3f, 3, v => Pane(new Vector3(.006f, .012f, .018f) + Hue * (.024f - .018f * Math.Clamp(Vector2.Distance(v, new(_x, glass.Mid)) / glass.Width, 0, 1))));
            pen.Rib(hull, 1.2f, plate - .2f, q + 1.6f, Dim(p.Body, .7f), closed: true);
            float line = plate + .42f, r = Math.Min(glass.Height * .4f, glass.Width * .24f);
            var c = new Vector2(glass.X0 + r + 7, glass.Mid);
            // The sweep brightens toward its leading edge.
            for (int i = 0; i < 6; i++)
                pen.Fill(Sector(c, 0.2f, r * .97f, .35f + i * .17f, .35f + (i + 1) * .17f, 2), line, Glow(.16f + .5f * MathF.Pow(1 - i / 6f, 2)));
            foreach (float t in new[] { .34f, .67f, 1f }) Ring(c, r * t, t == 1 ? .8f : .45f, Glow(t == 1 ? .95f : .5f));
            Hair(new(c.X - r, c.Y), new(c.X + r, c.Y), .35f, .45f);
            Hair(new(c.X, c.Y - r), new(c.X, c.Y + r), .35f, .45f);
            var rng = new DecorRng(seed);
            for (int i = 0; i < 4; i++)
            {
                var at = c + Polar(rng.Range(0, MathF.Tau), r * rng.Range(.25f, .85f));
                pen.Fill(Circle(at.X, at.Y, 1.5f, 6), line + .2f, i == 0 ? new(p.Accent / Math.Max(.01f, Peak(p.Accent)), Lit) : Glow(1));
            }
            // Beside it a trace over bars.
            float x0 = c.X + r + 9, x1 = glass.X1 - 7 - cut * .4f;
            if (x1 - x0 > 20)
            {
                float split = glass.Y0 + glass.Height * .5f;
                var trace = new Vector2[13];
                for (int i = 0; i < trace.Length; i++)
                    trace[i] = new(x0 + (x1 - x0) * i / 12, split + glass.Height * (.2f + .13f * MathF.Sin(i * 1.7f + seed % 7) * MathF.Sin(i * .5f + 1)));
                for (int i = 1; i < trace.Length; i++) Hair(trace[i - 1], trace[i], .7f, 1);
                Hair(new(x0, split + 2), new(x1, split + 2), .3f, .5f);
                int bars = Math.Clamp((int)((x1 - x0) / 5.5f), 4, 16);
                for (int i = 0; i < bars; i++)
                {
                    float x = x0 + (x1 - x0) * (i + .5f) / bars, tall = (glass.Height * .5f - 10) * rng.Range(.25f, 1);
                    pen.Fill(new Box2(x - 1.4f, glass.Y0 + 5, x + 1.4f, glass.Y0 + 5 + tall).Outline, line, i % 5 == 3 ? new(p.Accent / Math.Max(.01f, Peak(p.Accent)) * .9f, Lit) : Glow(.55f));
                }
            }
            // Controls under the glass.
            int keys = Math.Clamp((int)(b.Width / 13), 4, 16);
            for (int i = 0; i < keys; i++)
            {
                float x = b.X0 + 9 + (b.Width - 18 - cut) * (i + .5f) / keys;
                pen.Slab(new Box2(x - 3.4f, b.Y0 + 4.5f, x + 3.4f, b.Y0 + 9.5f).Outline, plate - .1f, plate + 1.1f, .5f, i % 4 == 1 ? p.Inlay : p.Fitting);
            }

            void Hair(Vector2 a, Vector2 e, float half, float strength)
            {
                var d = Vector2.Normalize(e - a);
                var n = new Vector2(-d.Y, d.X) * half;
                pen.Fill([a - n, e - n, e + n, a + n], line + .1f, Glow(strength));
            }
            void Ring(Vector2 o, float radius, float half, Vector4 color)
            {
                for (int i = 0; i < 4; i++) pen.Fill(Sector(o, radius - half, radius + half, i * MathF.PI * .5f, (i + 1) * MathF.PI * .5f, 7), line + .1f, color);
            }
        }

        private static float Peak(Vector3 c) => Math.Max(c.X, Math.Max(c.Y, c.Z));

        /// <summary>A thick window on a planet and its night side.</summary>
        public void Viewport()
        {
            var view = b.Inset(_rim + 2);
            var pane = Round(view, Math.Min(view.Width, view.Height) * .3f);
            var space = new Vector3(.012f, .016f, .034f) + p.Accent * .012f;
            pen.Shade(pane, new(_x, _y), .4f, 2, _ => Pane(space));
            var rng = new DecorRng(seed);
            float radius = Math.Max(view.Width, view.Height) * rng.Range(.62f, .82f), side = rng.NextFloat() < .5f ? -1 : 1;
            var c = new Vector2(_x + side * view.Width * .3f, view.Y0 - radius * .42f);
            for (int i = 0; i < 46; i++)
            {
                var at = new Vector2(rng.Range(view.X0 + 7, view.X1 - 7), rng.Range(view.Y0 + 7, view.Y1 - 7));
                if (Vector2.Distance(at, c) < radius + 5) continue;
                float s = rng.Range(.35f, .85f), bright = rng.Range(.35f, 1);
                pen.Fill([at - new Vector2(s, 0), at - new Vector2(0, s), at + new Vector2(s, 0), at + new Vector2(0, s)], .5f, Pane(Vector3.Lerp(Vector3.One, Hue, .4f) * bright));
            }
            var land = Vector3.Lerp(p.Accent / Math.Max(.01f, Peak(p.Accent)), Vector3.One, .18f);
            var sea = Vector3.Lerp(Hue, Vector3.One, .25f);
            var sun = Vector3.Normalize(new(-side * .62f, .66f, .43f));
            // A veil of air stands above the limb on the lit side.
            Disc(radius * 1.045f, .52f, (v, _) => Vector3.Lerp(space, sea * .55f, Math.Clamp(Vector2.Dot(v, new(sun.X, sun.Y)) * 1.1f + .1f, 0, 1)));
            Disc(radius, .56f, (v, z) =>
            {
                float day = Math.Clamp(Vector3.Dot(new(v.X, v.Y, z), sun) * 1.25f, 0, 1);
                float band = .5f + .5f * MathF.Sin(v.Y * 21 + 1.7f * MathF.Sin(v.X * 4.3f + seed % 5) + .8f * MathF.Sin(v.X * 11));
                return Vector3.Lerp(sea * .7f, land * .85f, band) * MathF.Pow(day, .8f) + space * .5f;
            });
            float front = q + 1.8f;
            pen.Rings(Offset(pane, -_rim - 1), [(0, 0), (0, front - 1.2f), (1.2f, front), (_rim * .55f, front), (_rim * .8f, front - 1.4f), (_rim + 1.6f, front - 1.6f), (_rim + 2.6f, .3f)], p.Body);
            int studs = 18;
            var track = Offset(pane, -_rim * .62f);
            for (int i = 0; i < studs; i++)
            {
                var at = Along(track, i / (float)studs);
                pen.Stud(at.X, at.Y, 1.2f, front - .2f, front + .7f, p.Fitting);
            }
            // Raked posts divide a wide window.
            if (view.Width > view.Height * 1.25f)
                foreach (float s in new[] { -1f, 1f })
                    Line(1.7f, .5f, front - .8f, p.Body, new(_x + s * view.Width * .27f, view.Y0), new(_x + s * view.Width * .2f, view.Y1));

            void Disc(float r, float d, Func<Vector2, float, Vector3> paint)
            {
                var seen = Clip(Circle(c.X, c.Y, r, 72), pane);
                if (seen.Length < 3) return;
                var heart = seen.Aggregate(Vector2.Zero, (s, v) => s + v) / seen.Length;
                pen.Shade(seen, heart, d, 7, v =>
                {
                    var n = (v - c) / r;
                    return Pane(paint(n, MathF.Sqrt(Math.Max(0, 1 - n.LengthSquared()))));
                });
            }
        }

        private static Vector2 Along(Vector2[] ring, float t)
        {
            float total = 0;
            for (int i = 0; i < ring.Length; i++) total += Vector2.Distance(ring[i], ring[(i + 1) % ring.Length]);
            float left = total * t;
            for (int i = 0; i < ring.Length; i++)
            {
                float step = Vector2.Distance(ring[i], ring[(i + 1) % ring.Length]);
                if (left <= step) return Vector2.Lerp(ring[i], ring[(i + 1) % ring.Length], step > 0 ? left / step : 0);
                left -= step;
            }
            return ring[0];
        }

        /// <summary>A sign: the sun going down behind a city, drawn in tube light.</summary>
        public void NeonSkyline()
        {
            float cut = Math.Min(14, b.Height * .14f);
            pen.Slab(b.Cut(cut, 0, cut, 0), 0, 1.6f, .8f, Night);
            var view = b.Inset(6);
            pen.Rib(view.Cut(cut * .8f, 0, cut * .8f, 0), 1.05f, 1.8f, 3.6f, Glow(.95f), closed: true);
            var hot = p.Accent / Math.Max(.01f, Peak(p.Accent));
            float r = Math.Min(view.Height * .4f, view.Width * .34f), ground = view.Y0 + view.Height * .2f;
            var c = new Vector2(_x, view.Y0 + view.Height * .5f);
            // The slats of the sun get further apart toward the horizon.
            float top = c.Y + r;
            for (int i = 0; i < 9 && top > ground; i++)
            {
                float tall = r * (.36f - .03f * i), foot = Math.Max(top - tall, ground);
                var slat = Clip(Circle(c.X, c.Y, r, 36), new Box2(c.X - r, foot, c.X + r, top).Outline);
                if (slat.Length > 2) pen.Shade(slat, new(c.X, (foot + top) * .5f), 1.9f, 2, v => Pane(Vector3.Lerp(hot, Hue, Math.Clamp((v.Y - ground) / (c.Y + r - ground), 0, 1))));
                top = foot - r * (.025f + .018f * i);
            }
            var rng = new DecorRng(seed);
            float x = view.X0 + 7;
            var sky = new List<Vector2> { new(x, ground) };
            while (x < view.X1 - 12)
            {
                float width = rng.Range(6, 13), middle = 1 - Math.Abs(x + width * .5f - _x) / (view.Width * .5f);
                float tall = view.Height * (rng.Range(.07f, .2f) + .1f * middle);
                width = Math.Min(width, view.X1 - 7 - x);
                var tower = new Box2(x, ground, x + width, ground + tall);
                pen.Slab(tower.Outline, 1.8f, 3, .5f, Night);
                for (float wy = ground + 4; wy < tower.Y1 - 3; wy += 4.4f)
                    if (rng.NextFloat() < .55f) pen.Fill(new Box2(x + 2, wy, x + width - 2, wy + 1.2f).Outline, 3.1f, new(hot * .55f, Lit));
                sky.Add(new(x, tower.Y1));
                sky.Add(new(x + width, tower.Y1));
                x += width;
            }
            sky.Add(new(x, ground));
            var tube = Glow(1);
            pen.Rib([.. sky], .7f, 3, 4, tube);
            // The street runs to the horizon.
            Line(.8f, 1.8f, 3.4f, new(hot, Lit), new(view.X0 + 6, ground), new(view.X1 - 6, ground));
            for (int i = -3; i <= 3; i++)
                Line(.45f, 1.7f, 2.4f, new(hot * .8f, Lit), new(_x + i * view.Width * .045f, ground - 1.5f), new(_x + i * view.Width * .13f, view.Y0 + 6));
            foreach (float t in new[] { .38f, .72f })
                Line(.45f, 1.7f, 2.4f, new(hot * .8f, Lit), new(view.X0 + 10, ground - (ground - view.Y0 - 6) * t), new(view.X1 - 10, ground - (ground - view.Y0 - 6) * t));
        }

        /// <summary>Broken rings that turn about a bright core.</summary>
        public void Portal()
        {
            var c = new Vector2(_x, _y);
            float r = _r;
            pen.Slab(b.Cut(9, 9, 9, 9), 0, 1.4f, .8f, Quiet);
            pen.Rib(Offset(b.Cut(9, 9, 9, 9), 4), .8f, 1.2f, 2.2f, p.Fitting, closed: true);
            pen.Fill(Circle(_x, _y, r * .93f, 32), 1.6f, Night);
            var hot = p.Accent / Math.Max(.01f, Peak(p.Accent));
            pen.Shade(Circle(_x, _y, r * .4f, 24), c, 1.8f, 4, v =>
            {
                float t = Vector2.Distance(v, c) / (r * .4f);
                return Pane(Vector3.Lerp(Vector3.Lerp(hot, Vector3.One, .14f), hot * .04f, MathF.Pow(t, .8f)));
            });
            (float R0, float R1, int Parts, float Gap, float Turn, float Front, Vector4 Paint)[] rings =
            [
                (.8f, .95f, 4, .16f, .3f, q + 1.8f, p.Body), (.58f, .7f, 3, .3f, 1.1f, q + .6f, p.Fitting), (.42f, .49f, 5, .22f, .6f, q + 2.4f, p.Body),
            ];
            foreach (var g in rings)
                for (int i = 0; i < g.Parts; i++)
                {
                    float a = g.Turn + seed % 6 + MathF.Tau * i / g.Parts, e = a + MathF.Tau / g.Parts - g.Gap;
                    pen.Slab(Sector(c, r * g.R0, r * g.R1, a, e, Math.Max(3, 24 / g.Parts)), 1.6f, g.Front, .9f, g.Paint);
                    // Light runs along each part and stands in the gaps.
                    pen.Fill(Sector(c, r * (g.R0 + g.R1) * .5f - .7f, r * (g.R0 + g.R1) * .5f + .7f, a + .12f, e - .12f, 8), g.Front + .12f, new(hot * .95f, Lit));
                }
            pen.Fill(Sector(c, r * .745f, r * .765f, 0, MathF.PI, 20), 1.75f, Glow(.7f));
            pen.Fill(Sector(c, r * .745f, r * .765f, MathF.PI, MathF.Tau, 20), 1.75f, Glow(.7f));
            for (int i = 0; i < 4; i++)
            {
                var corner = new Vector2(i is 0 or 3 ? 1 : -1, i < 2 ? 1 : -1);
                var at = c + corner * new Vector2(b.Width * .5f - 13, b.Height * .5f - 13);
                if (Vector2.Distance(at, c) > r + 7) pen.Slab([at - new Vector2(4, 0), at - new Vector2(0, 4), at + new Vector2(4, 0), at + new Vector2(0, 4)], 1.3f, 3.2f, .8f, p.Fitting);
            }
        }

        // ---- Windows ----------------------------------------------------------------------------

        /// <summary>A timber window that looks out over the canopy.</summary>
        public void Conservatory()
        {
            var o = b with { Y0 = b.Y0 + 9 };
            float rise = Math.Min(o.Width * .22f, o.Height * .3f);
            Vector2[] outline = [new(o.X0, o.Y0), new(o.X1, o.Y0), .. Arch(o.X0, o.X1, o.Y1 - rise, rise, 8, round: true).Reverse()];
            pen.Glass(Offset(outline, _rim * .7f), new(_x, o.Mid), .4f, new(.003f, .026f, .024f), new(.037f, .27f, .189f), Garden);
            pen.Frame(outline, _rim * 1.2f, 0, q + 2, p.Body);
            float Head(float x)
            {
                float t = (x - _x) / (o.Width * .5f);
                return o.Y1 - rise + rise * MathF.Sqrt(Math.Max(0, 1 - t * t)) - _rim * .8f;
            }
            int lights = Math.Clamp((int)MathF.Round(o.Width / 40), 2, 5);
            float transom = o.Y0 + o.Height * .66f;
            for (int i = 1; i < lights; i++)
            {
                float x = o.X0 + o.Width * i / lights;
                Line(1.5f, .4f, q + .8f, p.Body, new(x, o.Y0 + _rim * .8f), new(x, Head(x)));
            }
            Line(1.7f, .4f, q + 1.2f, p.Body, new(o.X0 + _rim * .8f, transom), new(o.X1 - _rim * .8f, transom));
            // A planting trough on brackets.
            pen.Slab(new Box2(b.X0 + 1, b.Y0 + 3, b.X1 - 1, b.Y0 + 11).Outline, 0, q + 3.4f, 1, p.Body);
            pen.Slab(new Box2(b.X0 + 1, b.Y0 + 9.6f, b.X1 - 1, b.Y0 + 11.4f).Outline, 1, q + 4.2f, .6f, p.Fitting);
            var rng = new DecorRng(seed);
            for (float x = b.X0 + 6; x < b.X1 - 6; x += rng.Range(2.6f, 5.4f))
            {
                float lean = rng.Range(-4, 4), tall = rng.Range(6, 15), d = rng.Range(1.5f, q + 2.6f);
                var leaf = Vector3.Lerp(new(.03f, .115f, .025f), new(.1f, .22f, .04f), rng.NextFloat());
                pen.Sheet(new(leaf, Stone), new(x - 1.4f, b.Y0 + 10, d), new(x + 1.4f, b.Y0 + 10, d), new(x + lean + .5f, b.Y0 + 10 + tall, d + .7f), new(x + lean - .5f, b.Y0 + 10 + tall, d + .7f));
            }
        }

        /// <summary>Painted glass under one, two or three pointed heads.</summary>
        public void StainedWindow()
        {
            var rim = new Vector3(.028f, .008f, .09f);
            var glow = new Vector3(.39f, .127f, .69f);
            float w = b.Width, wing = w > b.Height * .95f ? w * .27f : 0, half = wing > 0 ? w * .5f - wing : Math.Min(w * .5f, b.Height * .42f);
            Light(_x - half + 1, _x + half - 1, b.Y1, Leaded, 1.15f);
            if (wing <= 0) return;
            Light(b.X0 + 1, b.X0 + wing - 1, b.Y1 - b.Height * .16f, LeadedLeft, .8f);
            Light(b.X1 - wing + 1, b.X1 - 1, b.Y1 - b.Height * .16f, LeadedRight, .8f);

            void Light(float x0, float x1, float top, float finish, float weight)
            {
                float width = x1 - x0, x = (x0 + x1) * .5f, sill = b.Y0 + 6, rise = Math.Min(width * .92f, (top - sill) * .5f), bar = _rim * weight;
                var arch = Pointed(x0, x1, sill, top, rise, out var head);
                pen.Glass(Offset(arch, bar * .6f), new(x, sill + (top - sill) * .45f), .4f, rim, glow, finish);
                pen.Frame(arch, bar * 1.15f, 0, q + 2, p.Body);
                pen.Rib(Offset(arch, bar * 1.35f), .7f, .5f, q * .8f, p.Fitting, closed: true);
                float spring = top - rise;
                if (width > 40)
                {
                    // Two lights and a roundel, as a mason draws them with the same compass.
                    float eye = width * .16f, cy = spring + rise * .36f;
                    Line(bar * .26f, .4f, q + .6f, p.Body, new(x, sill + bar), new(x, cy - eye));
                    pen.Rib(Circle(x, cy, eye, 16), bar * .28f, .4f, q + .8f, p.Body, closed: true);
                    foreach (float s in new[] { -1f, 1f })
                    {
                        float a = s < 0 ? x0 + bar : x, e = s < 0 ? x : x1 - bar, foot = Math.Min(spring - width * .1f, cy - eye - width * .28f);
                        pen.Rib(Arch(a, e, foot, (e - a) * .72f, 4), bar * .22f, .4f, q + .4f, p.Body);
                        Line(bar * .18f, .4f, q + .2f, p.Body, new(x + s * width * .13f, cy + eye * .75f), new(x + s * width * .2f, head(x + s * width * .2f) - bar));
                    }
                }
                // Iron saddle bars.
                int bars = Math.Clamp((int)((spring - sill) / 22), 1, 5);
                for (int i = 1; i <= bars; i++)
                {
                    float y = sill + (spring - sill) * i / (bars + 1);
                    Line(.45f, .4f, 1.3f, Dim(p.Fitting, .4f), new(x0 + bar, y), new(x1 - bar, y));
                }
                // A sloping sill.
                pen.Sheet(p.Body, new(x0 - 2, sill - 6, q + 2.4f), new(x1 + 2, sill - 6, q + 2.4f), new(x1 + 2, sill + 1, .6f), new(x0 - 2, sill + 1, .6f));
                pen.Sheet(p.Body, new(x0 - 2, sill - 6, 0), new(x1 + 2, sill - 6, 0), new(x1 + 2, sill - 6, q + 2.4f), new(x0 - 2, sill - 6, q + 2.4f));
            }
        }

        /// <summary>A barred opening over the lava, under a crown of spikes.</summary>
        public void LavaWindow()
        {
            float half = Math.Min(b.Width * .5f - 1, b.Height * .5f), top = b.Y1 - 6, rise = Math.Min(half * 1.25f, (top - b.Y0) * .52f), bar = _rim * 1.1f;
            var arch = Pointed(_x - half, _x + half, b.Y0, top, rise, out var head);
            pen.Glass(Offset(arch, bar * .6f), new(_x, b.Y0 + b.Height * .4f), .4f, new(.12f, .013f, .005f), new(1, .22f, .012f), Leaded);
            pen.Frame(arch, bar * 1.2f, 0, q + 2.2f, p.Body);
            // Grille of forged bars with spear heads.
            int bars = Math.Clamp((int)(half * 2 / 13), 3, 9);
            for (int i = 1; i < bars; i++)
            {
                float x = _x - half + half * 2 * i / bars, end = Math.Min(head(x) - bar * 1.2f, b.Y0 + b.Height * (.5f + .07f * (i % 2)));
                Line(1.05f, .5f, q + .6f, p.Shade, new(x, b.Y0 + bar), new(x, end - 7));
                pen.Slab([new(x, end - 10), new(x + 2.8f, end - 5), new(x, end + 3), new(x - 2.8f, end - 5)], .8f, q + 1.4f, 1.2f, p.Fitting);
            }
            foreach (float t in new[] { .12f, .34f })
                Line(1.3f, .5f, q + 1.3f, p.Shade, new(_x - half + bar, b.Y0 + b.Height * t), new(_x + half - bar, b.Y0 + b.Height * t));
            // Thorns grow out of the arch.
            foreach (float s in new[] { -1f, 1f })
            for (int i = 0; i < 4; i++)
            {
                float x = _x + s * half * (.96f - i * .23f), y = head(x);
                var o = Vector2.Normalize(new Vector2(s * (1 - i * .2f), .55f + i * .25f));
                Spike(new Vector2(x, y) - o * 2, new Vector2(x, y) + o * Math.Min(11, half * .26f), 3, .5f, q + 1.6f, p.Body);
            }
            Spike(new(_x, top - 3), new(_x, b.Y1 + 2), 3.4f, .5f, q + 2.4f, p.Fitting);
        }

        // A tapering blade with a ridge.
        private void Spike(Vector2 root, Vector2 tip, float half, float back, float front, Vector4 color)
        {
            var d = Vector2.Normalize(tip - root);
            var n = new Vector2(-d.Y, d.X) * half;
            Vector3 l = new(root + n, back), r = new(root - n, back), ridge = new(root, front), end = new(tip, back + (front - back) * .3f);
            pen.Sheet(color, l, ridge, end, end);
            pen.Sheet(Dim(color, .86f), ridge, r, end, end);
        }

        /// <summary>A stepped opening between carved stones, with the forest behind.</summary>
        public void TempleOpening()
        {
            float cheek = Math.Clamp(b.Width * .16f, 11, 26), lintel = Math.Clamp(b.Height * .17f, 11, 24);
            var o = new Box2(b.X0 + cheek, b.Y0 + 5, b.X1 - cheek, b.Y1 - lintel);
            float step = Math.Min(o.Width * .1f, 9);
            Vector2[] opening =
            [
                new(o.X0, o.Y0), new(o.X1, o.Y0), new(o.X1, o.Y1 - 2 * step), new(o.X1 - step, o.Y1 - 2 * step), new(o.X1 - step, o.Y1 - step), new(o.X1 - 2 * step, o.Y1 - step),
                new(o.X1 - 2 * step, o.Y1), new(o.X0 + 2 * step, o.Y1), new(o.X0 + 2 * step, o.Y1 - step), new(o.X0 + step, o.Y1 - step), new(o.X0 + step, o.Y1 - 2 * step), new(o.X0, o.Y1 - 2 * step),
            ];
            pen.Glass(Offset(opening, 1), new(_x, o.Mid), .4f, new(.003f, .026f, .024f), new(.037f, .27f, .189f), Garden);
            pen.Frame(opening, Math.Min(_rim, step * .8f), 0, q + 1.6f, p.Body);
            // The cheeks are piles of dressed stones, each second one carved.
            int courses = Math.Clamp((int)MathF.Round((o.Height + 5) / cheek), 2, 8);
            foreach (float s in new[] { -1f, 1f })
            for (int i = 0; i < courses; i++)
            {
                float y0 = b.Y0 + (o.Y1 - b.Y0) * i / courses, y1 = b.Y0 + (o.Y1 - b.Y0) * (i + 1) / courses, x = _x + s * (b.Width - cheek) * .5f;
                var stone = new Box2(x - cheek * .5f + .6f, y0 + .5f, x + cheek * .5f - .6f, y1 - .5f);
                pen.Slab(stone.Outline, 0, i % 2 == 0 ? q + 1 : q, 1.2f, i % 2 == 0 ? p.Body : Quiet);
                if (i % 2 == 0) Glyph(new(x, (y0 + y1) * .5f), Math.Min(cheek, y1 - y0) * .32f, i / 2 + seed, q + 1, s);
            }
            // Lintel: a mask between two frets.
            pen.Slab(new Box2(b.X0, o.Y1 + 1, b.X1, b.Y1).Outline, 0, q + 1.8f, 1.4f, p.Body);
            float mid = (o.Y1 + 1 + b.Y1) * .5f, tall = b.Y1 - o.Y1 - 1;
            pen.Slab(new Box2(_x - tall * .62f, o.Y1 - tall * .16f, _x + tall * .62f, b.Y1).Steps(tall * .12f), q, q + 3, 1.2f, p.Body);
            foreach (float s in new[] { -1f, 1f })
            {
                pen.Stud(_x + s * tall * .25f, mid + tall * .1f, tall * .12f, q + 2.8f, q + 3.8f, p.Inlay, 8);
                Glyph(new(_x + s * (tall * .62f + (b.Width * .5f - tall * .62f) * .5f), mid), tall * .27f, 2, q + 1.8f, s);
            }
            Line(tall * .05f, q + 2.8f, q + 3.7f, p.Fitting, new(_x - tall * .28f, mid - tall * .24f), new(_x + tall * .28f, mid - tall * .24f));
        }

        private void Glyph(Vector2 c, float r, int kind, float d, float hand)
        {
            Vector2 At(float x, float y) => c + new Vector2(x * hand, y) * r;
            float half = Math.Max(.6f, r * .13f), front = d + .9f;
            var paint = p.Inlay;
            switch ((kind % 3 + 3) % 3)
            {
                case 0: // A square spiral.
                    Line(half, d - .1f, front, paint, At(1, -1), At(-1, -1), At(-1, 1), At(1, 1), At(1, -.3f), At(-.3f, -.3f), At(-.3f, .35f));
                    break;
                case 1: // An eye.
                    pen.Rib([At(-1, 0), At(0, .8f), At(1, 0), At(0, -.8f)], half, d - .1f, front, paint, closed: true);
                    pen.Stud(c.X, c.Y, r * .3f, d - .1f, front + .3f, paint, 8);
                    break;
                default: // Stairs.
                    Line(half, d - .1f, front, paint, At(-1.3f, -.8f), At(-.7f, -.8f), At(-.7f, -.1f), At(0, -.1f), At(0, .7f), At(.8f, .7f), At(.8f, -.8f), At(1.3f, -.8f));
                    break;
            }
        }

        /// <summary>A round paper window, crossed by a stand of bamboo.</summary>
        public void MoonWindow()
        {
            float r = _r * .92f, beam = Math.Clamp(_rim, 3.4f, 5.6f);
            pen.Fill(b.Outline, .35f, Quiet);
            pen.Frame(b.Outline, beam, 0, q + .8f, p.Body);
            var paper = Vector3.Min(p.Light, Vector3.One) * .62f;
            pen.Glass(Circle(_x, _y, r, 32), new(_x, _y), .5f, paper, paper, Paper);
            for (int i = -2; i <= 2; i++)
            {
                float v = i * r * .36f, reach = MathF.Sqrt(Math.Max(0, r * r - v * v)) * .98f;
                Line(.75f, .5f, 1.8f, p.Body, new(_x + v, _y - reach), new(_x + v, _y + reach));
                if (i is -1 or 1) Line(.65f, .5f, 1.5f, p.Body, new(_x - reach, _y + v), new(_x + reach, _y + v));
            }
            pen.Rings(Circle(_x, _y, r + 3.4f, 36), [(0, .3f), (0, q + 1.4f), (1, q + 2), (3.4f, q + 2), (4.4f, q + 1), (5.6f, q + 1), (6.2f, .5f)], p.Body);
            var rng = new DecorRng(seed);
            var cane = new Vector4(p.Body.X * .55f, p.Body.Y * .55f, p.Body.Z * .55f, Stone);
            float side = rng.NextFloat() < .5f ? -1 : 1;
            for (int k = 0; k < 3; k++)
            {
                float x = _x + side * r * (.62f - k * .27f), lean = side * -r * (.05f + .07f * k), reach = r * (1.02f - .16f * k), thick = 1.7f - .35f * k;
                float low = MathF.Sqrt(Math.Max(1, r * r - (x - _x) * (x - _x)));
                Vector2 root = new(x, _y - low), tip = new(x + lean, _y - low + (low + reach * .62f));
                Line(thick, 1.6f, 3.2f + k * .3f, cane, root, tip);
                int nodes = 5;
                for (int i = 1; i < nodes; i++)
                {
                    var at = Vector2.Lerp(root, tip, i / (float)nodes);
                    Line(thick * 1.35f, 1.6f, 3.7f + k * .3f, cane, at - new Vector2(0, .8f), at + new Vector2(0, .8f));
                    if (i < 2) continue;
                    foreach (float s in new[] { -1f, 1f })
                    for (int j = 0; j < 2; j++)
                    {
                        float a = s > 0 ? rng.Range(-.75f, .35f) : MathF.PI - rng.Range(-.75f, .35f), size = r * rng.Range(.2f, .34f);
                        var end = at + Polar(a, size);
                        if (Vector2.Distance(end, new(_x, _y)) > r * .95f) continue;
                        var n = Polar(a + MathF.PI * .5f, size * .1f);
                        var belly = Vector2.Lerp(at, end, .38f);
                        pen.Fill([at, belly - n, end, belly + n], 3.4f + k * .3f + j * .1f, cane);
                    }
                }
            }
        }

        // ---- Carving ----------------------------------------------------------------------------

        /// <summary>A stepped tower in front of a gilt sunburst.</summary>
        public void Skyscraper()
        {
            float notch = Math.Clamp(Math.Min(b.Width, b.Height) * .055f, 4, 9);
            var outline = b.Steps(notch);
            pen.Fill(Offset(outline, 2), .45f, p.Inlay);
            var inner = b.Inset(notch * 2 + 3);
            var root = new Vector2(_x, inner.Y0);
            // Rays reach the edge of the panel, whatever its shape.
            const int rays = 13;
            for (int i = 0; i <= rays; i++)
            {
                float a = MathF.PI * i / rays;
                var d = Polar(a, 1);
                float reach = Math.Min(Math.Abs(d.X) > .01f ? inner.Width * .5f / Math.Abs(d.X) : 9999, d.Y > .01f ? inner.Height / d.Y : 9999);
                if (i % 2 == 1) reach *= .82f;
                if (reach < 14) continue;
                var n = new Vector2(-d.Y, d.X);
                float half = Math.Max(1, reach * .022f);
                pen.Slab([root + d * 7 - n * .7f, root + d * reach - n * half, root + d * reach + n * half, root + d * 7 + n * .7f], .4f, i % 2 == 0 ? q * .7f : q * .5f, .6f, i % 2 == 0 ? p.Fitting : Dim(p.Fitting, .7f));
            }
            pen.Frame(outline, Math.Min(_rim, notch * .8f), 0, q + 1, p.Body);
            pen.Rib(Offset(outline, notch * .8f + 3), .75f, .3f, q * .7f, p.Fitting, closed: true);
            float tall = inner.Height * .94f, broad = Math.Min(inner.Width * .5f, tall * .42f);
            (float W, float H)[] tiers = [(1, .3f), (.76f, .5f), (.54f, .68f), (.32f, .82f), (.12f, 1)];
            for (int i = 0; i < tiers.Length; i++)
            {
                float half = broad * .5f * tiers[i].W, back = .6f, front = q * .8f + i * .75f;
                pen.Slab(new Box2(_x - half, inner.Y0, _x + half, inner.Y0 + tall * tiers[i].H).Outline, back, front, .7f, i % 2 == 0 ? p.Body : p.Fitting);
                if (i >= 3) continue;
                float next = broad * .5f * tiers[i + 1].W, x = (half + next) * .5f;
                // Lit slots between the setbacks.
                foreach (float s in new[] { -1f, 1f })
                    pen.Fill(new Box2(_x + s * x - .8f, inner.Y0 + 5, _x + s * x + .8f, inner.Y0 + tall * tiers[i].H - 4).Outline, front + .12f, Glow(.9f));
            }
            pen.Slab(new Box2(_x - broad * .8f, inner.Y0 - 2, _x + broad * .8f, inner.Y0 + 4).Outline, .5f, q + 2.4f, .8f, p.Body);
        }

        /// <summary>A stone ring cut with runes, some of them alight.</summary>
        public void RuneRing()
        {
            var c = new Vector2(_x, _y);
            float r = _r, inner = r * .66f, front = q + 1.4f;
            pen.Slab(b.Outline, 0, .9f, .5f, Quiet);
            pen.Rib(Offset(b.Outline, 3.4f), 1, .7f, 1.9f, p.Body, closed: true);
            const int stones = 10;
            for (int i = 0; i < stones; i++)
            {
                float a = MathF.Tau * i / stones + MathF.PI * .5f, half = MathF.PI / stones - .025f;
                pen.Slab(Sector(c, inner, r, a - half, a + half, 4), .6f, front - (i % 3 == 1 ? .8f : 0), 1.1f, p.Body);
                Rune(i + seed, c + Polar(a, (inner + r) * .5f), a - MathF.PI * .5f, (r - inner) * .32f, front - (i % 3 == 1 ? .8f : 0), true);
            }
            pen.Fill(Circle(_x, _y, inner - 1, 28), 1.1f, Night);
            pen.Rib(Circle(_x, _y, inner * .88f, 28), .8f, 1, 2.2f, p.Fitting, closed: true);
            // Three arms that wind out of one point.
            for (int k = 0; k < 3; k++)
            {
                var arm = new Vector2[13];
                for (int i = 0; i < arm.Length; i++)
                {
                    float t = i / 12f;
                    arm[i] = c + Polar(MathF.Tau * k / 3 + MathF.PI * .5f + t * 3.6f, inner * .74f * MathF.Pow(t, .75f));
                }
                pen.Rib(arm, Math.Max(1.2f, inner * .055f), 1.1f, q + .6f, Glow(.95f));
            }
            pen.Stud(_x, _y, inner * .15f, 1.2f, q + 1.8f, p.Fitting, 10);
            foreach (float s in new[] { -1f, 1f })
            foreach (float t in new[] { -1f, 1f })
            {
                var at = c + new Vector2(s * (b.Width * .5f - 11), t * (b.Height * .5f - 11));
                if (Vector2.Distance(at, c) > r + 5) pen.Slab([at - new Vector2(4.5f, 0), at - new Vector2(0, 4.5f), at + new Vector2(4.5f, 0), at + new Vector2(0, 4.5f)], .8f, 3, 1, p.Body);
            }
        }

        private void Rune(int kind, Vector2 c, float turn, float r, float d, bool lit)
        {
            float cos = MathF.Cos(turn), sin = MathF.Sin(turn);
            Vector2 At(float x, float y) => c + new Vector2(x * cos - y * sin, x * sin + y * cos) * r;
            void Cut(params Vector2[] path) => pen.Rib(path, Math.Max(.55f, r * .11f), d - .1f, d + .5f, lit ? Glow(1) : p.Shade);
            switch ((kind % 7 + 7) % 7)
            {
                case 0: Cut(At(-.4f, -1), At(-.4f, 1)); Cut(At(-.4f, .1f), At(.5f, .7f)); Cut(At(-.4f, -.4f), At(.5f, .2f)); break;
                case 1: Cut(At(.4f, 1), At(-.4f, 0), At(.4f, -1)); break;
                case 2: Cut(At(-.6f, -.9f), At(.6f, .9f)); Cut(At(-.6f, .9f), At(.6f, -.9f)); break;
                case 3: Cut(At(-.3f, -1), At(-.3f, 1), At(.5f, .3f)); break;
                case 4: pen.Rib([At(0, -.8f), At(.6f, 0), At(0, .8f), At(-.6f, 0)], Math.Max(.55f, r * .11f), d - .1f, d + .5f, lit ? Glow(1) : p.Shade, closed: true); break;
                case 5: Cut(At(-.6f, -1), At(-.6f, 1), At(0, .4f), At(.6f, 1), At(.6f, -1)); break;
                default: Cut(At(-.6f, -.9f), At(-.6f, .9f), At(.6f, -.9f), At(.6f, .9f)); break;
            }
        }

        /// <summary>A shield of arms on crossed lances.</summary>
        public void Heraldry()
        {
            pen.Fill(b.Outline, .4f, Night);
            pen.Frame(b.Outline, _rim, 0, q + .8f, p.Body);
            var c = new Vector2(_x, _y + b.Height * .02f);
            var view = b.Inset(_rim + 4);
            foreach (float s in new[] { -1f, 1f })
            {
                Vector2 foot = new(_x - s * view.Width * .46f, view.Y0), tip = new(_x + s * view.Width * .46f, view.Y1), d = Vector2.Normalize(tip - foot);
                Line(1.5f, .6f, q + (s < 0 ? -.4f : .8f), new(.115f, .058f, .026f, Stone), foot, tip - d * 13);
                pen.Slab([tip - d * 15, tip - d * 10 + new Vector2(d.Y, -d.X) * 3.4f, tip, tip - d * 10 - new Vector2(d.Y, -d.X) * 3.4f], .8f, q + (s < 0 ? .2f : 1.4f), 1.2f, p.Fitting);
                // A pennon under each head.
                Vector2 top = tip - d * 17, low = tip - d * 31, fly = top - new Vector2(s * Math.Min(24, view.Width * .24f), 6);
                pen.Sheet(p.Inlay, new(top, q * .8f), new(low, q * .8f), new(fly, 1.2f), new(fly, 1.2f));
            }
            float half = Math.Min(view.Width * .36f, view.Height * .34f), tall = half * 2.35f;
            var shield = Shield(1);
            pen.Slab(shield, .8f, q + 1.6f, 1.2f, p.Fitting);
            var field = Shield(.86f);
            pen.Slab(field, q + 1, q + 2.2f, .6f, p.Inlay);
            float face = q + 2.35f;
            var pale = new Vector4(Vector3.Min(p.Wall * 1.25f + new Vector3(.06f), new(.78f)), Stone);
            switch ((seed & 0x7fffffff) % 3)
            {
                case 0:
                    // Quartered, with a boss.
                    pen.Fill(Clip(field, new Box2(_x, c.Y, _x + half, c.Y + tall).Outline), face, pale);
                    pen.Fill(Clip(field, new Box2(_x - half, c.Y - tall, _x, c.Y).Outline), face, pale);
                    Line(1.1f, face - .1f, face + .9f, p.Fitting, new(_x, c.Y - tall * .46f), new(_x, c.Y + tall * .4f));
                    Line(1.1f, face - .1f, face + .9f, p.Fitting, new(_x - half * .82f, c.Y), new(_x + half * .82f, c.Y));
                    pen.Stud(_x, c.Y, half * .24f, face, face + 2, p.Fitting, 12);
                    break;
                case 1:
                    // A tower.
                    Tower(pale);
                    break;
                default:
                    // Two chevrons and three studs.
                    foreach (float y in new[] { -.16f, .06f })
                        pen.Rib([new(_x - half * .8f, c.Y + tall * (y - .1f)), new(_x, c.Y + tall * (y + .13f)), new(_x + half * .8f, c.Y + tall * (y - .1f))], half * .1f, face - .2f, face + .7f, pale);
                    foreach (var at in new Vector2[] { new(_x - half * .48f, c.Y + tall * .3f), new(_x + half * .48f, c.Y + tall * .3f), new(_x, c.Y - tall * .3f) })
                        pen.Stud(at.X, at.Y, half * .13f, face - .1f, face + 1.2f, p.Fitting, 8);
                    break;
            }

            Vector2[] Shield(float scale)
            {
                float hw = half * scale, top = c.Y + tall * .42f * (1 - (1 - scale) * .6f), waist = c.Y + tall * .05f, foot = c.Y - tall * .55f * scale;
                var path = new List<Vector2> { new(_x, foot) };
                for (int i = 1; i <= 6; i++)
                {
                    float t = i / 6f;
                    path.Add(new(_x + hw * MathF.Sin(t * MathF.PI * .5f), foot + (waist - foot) * (1 - MathF.Cos(t * MathF.PI * .5f))));
                }
                path.Add(new(_x + hw, top));
                path.Add(new(_x, top + hw * .1f));
                path.Add(new(_x - hw, top));
                for (int i = 6; i >= 1; i--)
                {
                    float t = i / 6f;
                    path.Add(new(_x - hw * MathF.Sin(t * MathF.PI * .5f), foot + (waist - foot) * (1 - MathF.Cos(t * MathF.PI * .5f))));
                }
                return [.. path];
            }
            void Tower(Vector4 paint)
            {
                float w = half * .36f, y0 = c.Y - tall * .26f, y1 = c.Y + tall * .2f, t = w * .4f;
                pen.Slab([new(_x - w, y0), new(_x + w, y0), new(_x + w * .84f, y1 - t), new(_x + w * 1.1f, y1 - t), new(_x + w * 1.1f, y1 + t), new(_x + w * .6f, y1 + t), new(_x + w * .6f, y1 + t * .3f),
                    new(_x + w * .26f, y1 + t * .3f), new(_x + w * .26f, y1 + t), new(_x - w * .26f, y1 + t), new(_x - w * .26f, y1 + t * .3f), new(_x - w * .6f, y1 + t * .3f), new(_x - w * .6f, y1 + t),
                    new(_x - w * 1.1f, y1 + t), new(_x - w * 1.1f, y1 - t), new(_x - w * .84f, y1 - t)], face - .2f, face + .9f, .4f, paint);
                pen.Fill([new(_x - w * .34f, y0 + .5f), new(_x + w * .34f, y0 + .5f), new(_x + w * .34f, y0 + w), new(_x, y0 + w * 1.5f), new(_x - w * .34f, y0 + w)], face + 1.05f, Night);
            }
        }

        /// <summary>A six-armed crystal set in clear ice.</summary>
        public void SnowCrystal()
        {
            var c = new Vector2(_x, _y);
            float r = _r * .96f;
            var ice = Vector3.Lerp(new(.4f, .78f, 1), Hue, .3f);
            pen.Slab(b.Outline, 0, .9f, .5f, Quiet);
            pen.Frame(b.Outline, _rim * .8f, 0, q, p.Body);
            var hex = Circle(_x, _y, r, 6);
            pen.Shade(hex, c, 1.1f, 4, v => Pane(Vector3.Lerp(ice * .6f, ice * .035f + p.Accent * .05f, MathF.Pow(Math.Clamp(Vector2.Distance(v, c) / r, 0, 1), .7f))));
            pen.Frame(Offset(hex, -1), _rim * 1.1f, .5f, q + 1.6f, p.Body);
            var frost = new Vector4(.72f, .84f, .92f, Stone);
            for (int i = 0; i < 6; i++)
            {
                float a = MathF.PI * i / 3 + MathF.PI / 6;
                float reach = r * .8f;
                Line(r * .032f, 1.2f, q + 1.6f, frost, c + Polar(a, r * .12f), c + Polar(a, reach));
                foreach (var (at, len) in new[] { (.34f, .2f), (.52f, .26f), (.7f, .15f) })
                foreach (float s in new[] { -1f, 1f })
                {
                    var root = c + Polar(a, r * at * .96f);
                    Line(r * .021f, 1.2f, q + 1, frost, root, root + Polar(a + s * MathF.PI / 3, r * len));
                }
                pen.Slab([c + Polar(a, reach - 4), c + Polar(a + .07f, reach), c + Polar(a, reach + 5), c + Polar(a - .07f, reach)], 1.3f, q + 2.2f, 1, frost);
            }
            pen.Rib(Circle(_x, _y, r * .24f, 6), r * .026f, 1.2f, q + 1.4f, frost, closed: true);
            pen.Slab(Circle(_x, _y, r * .13f, 6), 1.2f, q + 2.4f, 1.4f, Pane(Vector3.Lerp(ice, Vector3.One, .3f)));
        }

        /// <summary>A tight skin over something bright, with veins that run in from the rim.</summary>
        public void Membrane()
        {
            float hw = b.Width * .5f - 1, hh = b.Height * .5f - 1;
            var c = new Vector2(_x, _y);
            var rng = new DecorRng(seed);
            const int n = 28;
            var lip = new Vector2[n];
            float w0 = rng.Range(0, 6), w1 = rng.Range(0, 6);
            for (int i = 0; i < n; i++)
            {
                // Between an ellipse and the box, a little out of true.
                float a = MathF.Tau * i / n, x = MathF.Cos(a), y = MathF.Sin(a);
                float s = .93f + .035f * MathF.Sin(a * 3 + w0) + .025f * MathF.Sin(a * 5 + w1);
                lip[i] = c + new Vector2(MathF.CopySign(MathF.Pow(Math.Abs(x), .8f), x) * hw, MathF.CopySign(MathF.Pow(Math.Abs(y), .8f), y) * hh) * s;
            }
            var heart = c + new Vector2(rng.Range(-.12f, .12f) * hw, rng.Range(-.1f, .16f) * hh);
            var hot = Vector3.Lerp(Hue, p.Accent / Math.Max(.01f, Peak(p.Accent)), .5f);
            Vector2 Toward(Vector2 at, float t) => heart + (at - heart) * t;
            float Swell(float t) => .6f + (q + .8f) * MathF.Pow(Math.Clamp(1 - t * t, 0, 1), .7f);
            Vector4 Skin(Vector2 v)
            {
                float t = Math.Clamp(((v - heart) / new Vector2(hw, hh)).Length(), 0, 1);
                return Pane(Vector3.Lerp(hot, hot * hot * .03f + p.Frame * .02f, MathF.Pow(t, .5f)));
            }
            pen.Shade(lip, heart, .6f, 6, Skin, Swell);
            // Dark bodies hang behind the skin.
            for (int i = 0; i < 4; i++)
            {
                var at = heart + Polar(rng.Range(0, MathF.Tau), 1) * new Vector2(hw, hh) * rng.Range(.2f, .5f);
                float r = Math.Min(hw, hh) * rng.Range(.07f, .14f), t = Vector2.Distance(at, heart) / Math.Min(hw, hh);
                pen.Shade(Circle(at.X, at.Y, r, 9), at, Swell(t) + .15f, 2, v => Pane(Vector3.Lerp(hot * hot * .04f, hot * .3f, Vector2.Distance(v, at) / r)));
            }
            int veins = 9;
            for (int i = 0; i < veins; i++)
            {
                float at = (i + rng.Range(-.3f, .3f)) * n / veins, turn = rng.Range(-.24f, .24f), reach = rng.Range(.3f, .55f);
                var from = lip[(int)(at + n) % n];
                var path = new Vector2[5];
                for (int k = 0; k < path.Length; k++)
                {
                    float t = 1 - (1 - reach) * k / (path.Length - 1f);
                    var v = Toward(from, t) - heart;
                    float a = turn * MathF.Sin((1 - t) * 5);
                    path[k] = heart + new Vector2(v.X * MathF.Cos(a) - v.Y * MathF.Sin(a), v.X * MathF.Sin(a) + v.Y * MathF.Cos(a));
                }
                for (int k = 1; k < path.Length; k++)
                {
                    float t = 1 - (1 - reach) * (k - .5f) / (path.Length - 1f), half = 2.1f * (1 - (k - 1) * .2f);
                    Line(half, Swell(t) - .7f, Swell(t) + 1.1f, Dim(p.Body, .8f), path[k - 1], path[k]);
                }
            }
            // The lip is thick flesh that has grown over the edge.
            pen.Rib(lip, _rim * .95f, 0, q + 2.4f, p.Body, closed: true);
            pen.Rib(Array.ConvertAll(lip, v => Toward(v, .9f)), _rim * .5f, .4f, q + 1.4f, Dim(p.Body, .72f), closed: true);
            for (int i = 0; i < n; i += 3)
            {
                float r = _rim * rng.Range(.55f, 1.05f);
                pen.Mound(Circle(lip[i].X, lip[i].Y, r, 7), q * .6f, q + 2.2f + r * .22f, p.Body);
            }
        }

        /// <summary>The disc of the sun over an inlaid ground.</summary>
        public void SunDisc()
        {
            float notch = Math.Clamp(Math.Min(b.Width, b.Height) * .05f, 3.5f, 8), r = _r * .97f;
            var c = new Vector2(_x, _y);
            var outline = b.Steps(notch);
            pen.Fill(Offset(outline, 1.5f), .45f, Dim(p.Inlay, .42f));
            pen.Frame(outline, Math.Min(_rim, notch * .85f), 0, q + 1, p.Body);
            const int rays = 16;
            var gilt = Dim(p.Fitting, 1.3f);
            for (int i = 0; i < rays; i++)
            {
                float a = MathF.Tau * i / rays + MathF.PI * .5f;
                bool major = i % 2 == 0;
                Spike(c + Polar(a, r * .42f), c + Polar(a, r * (major ? .97f : .78f)), r * (major ? .09f : .07f), .5f, q + (major ? 1.2f : .2f), major ? gilt : p.Body);
            }
            pen.Rings(Circle(_x, _y, r * .53f, 28), [(0, .5f), (0, q + .6f), (1, q + 1.4f), (r * .07f, q + 1.4f), (r * .1f, q + .4f), (r * .14f, q + .4f)], p.Body);
            for (int i = 0; i < 20; i++)
            {
                var at = c + Polar(MathF.Tau * i / 20, r * .365f);
                pen.Stud(at.X, at.Y, r * .032f, q + .3f, q + 1.3f, p.Fitting, 6);
            }
            pen.Fill(Circle(_x, _y, r * .4f, 24), q + .35f, Dim(p.Inlay, .3f));
            pen.Mound(Circle(_x, _y, r * .31f, 24), q + .3f, q + 3, gilt);
            // A calm face of few lines would be a mask. An eye is enough.
            pen.Rib([.. Lens(0, 0, r * .075f, r * .19f).Select(v => c + new Vector2(v.Y, v.X))], r * .016f, q + 2, q + 3.4f, p.Body, closed: true);
            pen.Stud(_x, _y, r * .05f, q + 2.4f, q + 3.8f, p.Inlay, 10);
            // Quarter suns fill the corners.
            foreach (float s in new[] { -1f, 1f })
            foreach (float t in new[] { -1f, 1f })
            {
                var corner = new Vector2(_x + s * (b.Width * .5f - notch * 2 - 3), _y + t * (b.Height * .5f - notch * 2 - 3));
                float room = Vector2.Distance(corner, c) - r - 2;
                if (room > 5) pen.Slab(Circle(corner.X, corner.Y, Math.Min(room, 7), 8), .4f, q * .8f, 1, p.Fitting);
            }
        }

        /// <summary>A keel-arched niche with an eight-pointed star.</summary>
        public void StarNiche()
        {
            float rise = Math.Min(b.Width * .46f, b.Height * .42f), spring = b.Y1 - rise;
            var arch = new List<Vector2> { new(b.X0, b.Y0), new(b.X1, b.Y0) };
            // Out, then back in to a point: the line of an onion dome.
            for (int side = 0; side < 2; side++)
                for (int i = side; i <= 10; i++)
                {
                    float t = side == 0 ? i / 10f : 1 - i / 10f;
                    float x = (1 - t) * (1 + .32f * t * (1 - t)) * MathF.Sqrt(Math.Max(0, 1 - t * t * .45f)), y = spring + rise * (1 - MathF.Pow(1 - t, 1.55f));
                    arch.Add(new(_x + (side == 0 ? 1 : -1) * Math.Min(1, x) * b.Width * .5f, y));
                }
            Vector2[] outline = [.. NormalizeSimplePolygonCcw(arch.ToArray())];
            pen.Fill(Offset(outline, 2), .45f, Quiet);
            pen.Frame(outline, _rim, 0, q + 1.6f, p.Body);
            pen.Rib(Offset(outline, _rim + 2.4f), .75f, .3f, q * .8f, p.Fitting, closed: true);
            float r = Math.Min(b.Width * .5f - _rim - 7, (spring + rise * .5f - b.Y0) * .5f - 4);
            var c = new Vector2(_x, b.Y0 + _rim + 7 + r);
            // Two squares turned through each other make the star. Its lines run on to the next one.
            for (int i = 0; i < 8; i++)
            {
                float a = MathF.PI * i / 4;
                pen.Slab([c + Polar(a, r * .5f), c + Polar(a + MathF.PI / 8, r * .66f), c + Polar(a, r), c + Polar(a - MathF.PI / 8, r * .66f)], .4f, q * .8f, 1, i % 2 == 0 ? p.Inlay : Dim(p.Inlay, .55f));
            }
            pen.Slab(Star(c, r * .56f, r * .41f, 8), .5f, q + .6f, 1.1f, p.Body);
            pen.Slab(Star(c, r * .4f, r * .295f, 8), q + .5f, q + 1.5f, .8f, p.Inlay);
            pen.Slab(Star(c, r * .22f, r * .162f, 8), q + 1.4f, q + 2.6f, .8f, p.Fitting);
            foreach (var hw in new[] { 0f, MathF.PI / 4 })
            {
                var square = new Vector2[4];
                for (int i = 0; i < 4; i++) square[i] = c + Polar(hw + MathF.PI * .5f * i, r * .97f);
                pen.Rib(square, .8f, .4f, q + (hw > 0 ? .3f : .6f), p.Fitting, closed: true);
            }
            // Pendants step down out of the point of the arch.
            float top = b.Y1 - _rim * 2 - 4;
            for (int i = 0; i < 3; i++)
            {
                float y = top - i * rise * .13f;
                if (y - 8 < c.Y + r) break;
                for (int k = 0; k <= i; k++)
                {
                    float x = _x + (k - i * .5f) * rise * .17f;
                    pen.Slab([new(x, y - rise * .12f), new(x + rise * .075f, y - rise * .03f), new(x, y + rise * .06f), new(x - rise * .075f, y - rise * .03f)], .5f, q + 1.6f - i * .5f, 1, i % 2 == 0 ? p.Fitting : p.Body);
                }
            }
        }

        /// <summary>A scallop under a round head, with water light behind it.</summary>
        public void Shell()
        {
            float rise = Math.Min(b.Width * .5f, b.Height * .5f);
            Vector2[] niche = [new(b.X0, b.Y0), new(b.X1, b.Y0), .. Arch(b.X0, b.X1, b.Y1 - rise, rise, 10, round: true).Reverse()];
            var water = Vector3.Lerp(Hue, p.Accent / Math.Max(.01f, Peak(p.Accent)), .22f);
            pen.Shade(Offset(niche, _rim * .7f), new(_x, b.Y0 + b.Height * .5f), .4f, 4, v =>
            {
                float t = Math.Clamp((v.Y - b.Y0) / b.Height, 0, 1);
                return Pane(Vector3.Lerp(water * water * .07f, water * .62f, t * t) * (.8f + .2f * MathF.Sin(v.X * .21f + v.Y * .09f)));
            });
            pen.Frame(niche, _rim * 1.1f, 0, q + 1.8f, p.Body);
            pen.Rib(Offset(niche, _rim * 1.6f), .8f, .4f, q * .8f, p.Fitting, closed: true);
            float r = Math.Min(b.Width * .5f - _rim - 5, (b.Height - _rim * 2) * .66f);
            var hinge = new Vector2(_x, b.Y0 + _rim + 8 + (b.Height - r - _rim * 2 - 14) * .35f);
            const int flutes = 11;
            float a0 = -.2f, span = MathF.PI - 2 * a0;
            var pale = new Vector4(Vector3.Lerp(p.Wall, p.Frame, .5f) * 1.1f, Stone);
            for (int i = 0; i < flutes; i++)
            {
                float a = a0 + span * i / flutes, e = a0 + span * (i + 1) / flutes, m = (a + e) * .5f;
                float Reach(float at) => r * (.9f + .1f * MathF.Sin(MathF.PI * Math.Clamp((at - a0) / span, 0, 1)));
                Vector3 On(float at, float t, float d) => new(hinge + Polar(at, Reach(at) * t), d);
                float[] stops = [.1f, .45f, .8f, .97f];
                for (int k = 1; k < stops.Length; k++)
                {
                    float s = stops[k - 1], t = stops[k];
                    float High(float v) => 1.4f + (q + 1.6f) * MathF.Pow(MathF.Sin(MathF.PI * Math.Clamp(v * .8f + .12f, 0, 1)), .7f);
                    float Low(float v) => High(v) * .5f;
                    var tint = i % 2 == 0 ? pale : Vector4.Lerp(pale, p.Inlay, .45f);
                    pen.Sheet(tint, On(a, s, Low(s)), On(a, t, Low(t)), On(m, t, High(t)), On(m, s, High(s)));
                    pen.Sheet(Dim(tint, .84f), On(m, s, High(s)), On(m, t, High(t)), On(e, t, Low(t)), On(e, s, Low(s)));
                }
                // A scalloped lip closes each flute.
                var lip = new Vector2[5];
                for (int k = 0; k < 5; k++)
                {
                    float at = a + (e - a) * k / 4;
                    lip[k] = hinge + Polar(at, Reach(at) * (.955f + .045f * MathF.Sin(MathF.PI * k / 4)));
                }
                pen.Rib(lip, 1.3f, .5f, q + 1.2f, p.Fitting);
            }
            pen.Mound(Circle(hinge.X, hinge.Y - 1, r * .15f, 14), .6f, q + 3, pale);
            pen.Slab([new(hinge.X - r * .34f, hinge.Y - 6), new(hinge.X + r * .34f, hinge.Y - 6), new(hinge.X + r * .16f, hinge.Y), new(hinge.X - r * .16f, hinge.Y)], .5f, q + 1.4f, 1, pale);
            // Two lines of surf at the foot.
            for (int k = 0; k < 2; k++)
            {
                float y = b.Y0 + _rim + 3.5f + k * 5;
                if (y > hinge.Y - 9) break;
                var wave = new Vector2[17];
                for (int i = 0; i < wave.Length; i++) wave[i] = new(b.X0 + _rim + 3 + (b.Width - _rim * 2 - 6) * i / 16, y + 1.8f * MathF.Sin(i * 1.57f + k * 1.6f));
                pen.Rib(wave, .9f, .5f, q * .7f, p.Fitting);
            }
        }
    }
}
