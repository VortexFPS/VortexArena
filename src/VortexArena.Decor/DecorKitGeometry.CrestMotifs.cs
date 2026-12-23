using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    /// <summary>Greatest width and height of a centrepiece, each as a multiple of the other side.</summary>
    private static (float Wide, float Tall)? MotifShape(string crest) => crest switch
    {
        "aedicule" => (1.05f, 1.75f),
        "fretwork_gate" => (1.15f, 1.6f),
        "tile_star" => (1.6f, 1.6f),
        "step_fret" => (1.8f, 1.5f),
        "proscenium" => (1.7f, 1.35f),
        "bookcase" => (1.75f, 1.7f),
        "niche_wall" => (1.8f, 1.5f),
        "composition" => (1.75f, 1.5f),
        "arcade_screen" => (1.6f, 1.2f),
        "porthole" => (1.9f, 1.3f),
        "geode" => (1.35f, 1.35f),
        "coral_fan" => (1.6f, 1.45f),
        "mushrooms" => (1.6f, 1.4f),
        _ => null,
    };

    private sealed partial class Crest
    {
        public bool Draw(string motif)
        {
            switch (motif)
            {
                case "aedicule": Aedicule(); return true;
                case "fretwork_gate": FretworkGate(); return true;
                case "tile_star": TileStar(); return true;
                case "war_shield": WarShield(); return true;
                case "step_fret": StepFret(); return true;
                case "proscenium": Proscenium(); return true;
                case "bookcase": Bookcase(); return true;
                case "dharma_wheel": DharmaWheel(); return true;
                case "niche_wall": NicheWall(); return true;
                case "composition": Composition(); return true;
                case "starburst_clock": StarburstClock(); return true;
                case "arcade_screen": ArcadeScreen(); return true;
                case "candy_swirl": CandySwirl(); return true;
                case "airlock": Airlock(); return true;
                case "reactor_ring": ReactorLid(); return true;
                case "porthole": Portholes(); return true;
                case "orrery": Orrery(); return true;
                case "geode": Geode(); return true;
                case "coral_fan": CoralFan(); return true;
                case "mushrooms": Mushrooms(); return true;
                default: return false;
            }
        }

        private static Vector4 Solid(Vector3 c) => new(Vector3.Clamp(c, Vector3.Zero, new(.95f)), Stone);
        private static Vector4 Solid(float r, float g, float b) => new(r, g, b, Stone);
        private Vector4 Pale => Solid(Vector3.Min(p.Wall * 1.25f + new Vector3(.05f), new(.82f)));

        private static Vector2[] Ccw(ReadOnlySpan<Vector2> poly) => [.. NormalizeSimplePolygonCcw(poly)];
        private static Vector2[] Box(float x0, float y0, float x1, float y1) => new Box2(x0, y0, x1, y1).Outline;

        // ---- Buildings and furniture ----------------------------------------------------------------

        // A half-round shaft that narrows upward, on a base and under a capital.
        private void Column(float x, float y0, float y1, float r, Vector4 color)
        {
            float foot = r * .95f, head = r * .85f, s0 = y0 + foot, s1 = y1 - head;
            pen.Slab(Box(x - r * 1.45f, y0, x + r * 1.45f, y0 + foot * .5f), .3f, r * 1.3f + .4f, .5f, color);
            pen.Slab(Box(x - r * 1.22f, y0 + foot * .5f, x + r * 1.22f, s0), .3f, r * 1.12f + .4f, .8f, color);
            const int faces = 8;
            for (int i = 0; i < faces; i++)
            {
                float a0 = MathF.PI * i / faces, a1 = MathF.PI * (i + 1) / faces;
                Vector3 At(float a, float y, float k) => new(x - MathF.Cos(a) * r * k, y, .4f + MathF.Sin(a) * r * k);
                pen.Sheet(i % 2 == 0 ? color : Dim(color, .9f), At(a0, s0, 1), At(a1, s0, 1), At(a1, s1, .86f), At(a0, s1, .86f));
            }
            pen.Slab(Box(x - r * 1.05f, s1, x + r * 1.05f, s1 + head * .45f), .3f, r + .6f, .7f, color);
            pen.Slab(Box(x - r * 1.45f, s1 + head * .45f, x + r * 1.45f, y1), .3f, r * 1.3f + .4f, .6f, color);
        }

        /// <summary>A small temple front: two columns and a pediment about a niche with a wreath.</summary>
        public void Aedicule()
        {
            float w = b.Width, h = b.Height, col = Math.Clamp(w * .055f, 3.2f, 7.5f);
            float gable = Math.Min(w * .2f, h * .2f), beam = Math.Clamp(h * .07f, 5, 11), foot = Math.Clamp(h * .06f, 4, 10), out1 = col * 1.3f + 1.6f;
            float y0 = b.Y0 + foot, y2 = b.Y1 - gable, y1 = y2 - beam, side = w * .5f - col * 1.6f - 1;
            pen.Fill(b.Outline, .35f, Quiet);
            pen.Slab(Box(b.X0, b.Y0, b.X1, y0), 0, out1 + 1, .9f, p.Body);
            foreach (float s in new[] { -1f, 1f }) Column(_x + s * side, y0, y1, col, p.Body);
            pen.Slab(Box(b.X0 + 1, y1, b.X1 - 1, y1 + beam * .55f), 0, out1 - .6f, .5f, p.Body);
            pen.Slab(Box(b.X0, y1 + beam * .68f, b.X1, y2), 0, out1 + 1.2f, .7f, p.Body);
            int teeth = Math.Max(6, (int)(w / 7));
            for (int i = 0; i < teeth; i++)
            {
                float x = b.X0 + 3 + (w - 6) * (i + .5f) / teeth;
                pen.Fill(Box(x - 1.3f, y1 + beam * .53f, x + 1.3f, y1 + beam * .7f), out1 + .2f, p.Body);
            }
            Vector2[] roof = [new(b.X0 - 0, y2), new(b.X1 + 0, y2), new(_x, b.Y1)];
            pen.Fill(roof, .8f, Dim(p.Inlay, .6f));
            pen.Frame(roof, gable * .2f, 0, out1 + 1.4f, p.Body);
            pen.Stud(_x, y2 + gable * .4f, gable * .17f, .7f, 2.6f, p.Fitting, 12);
            // The niche between the columns.
            float half = side - col * 1.7f - 2, rise = Math.Min(half, (y1 - y0) * .4f), top = y1 - 4;
            Vector2[] niche = [new(_x - half, y0), new(_x + half, y0), .. Arch(_x - half, _x + half, top - rise, rise, 8, round: true).Reverse()];
            var heart = new Vector2(_x, top - rise);
            pen.Shade(niche, heart, .6f, 3, v => Solid(Vector3.Lerp(p.Dado * .85f, p.Dado * .3f, Math.Clamp(Vector2.Distance(v, heart) / (y1 - y0), 0, 1))));
            pen.Frame(niche, Math.Max(2, half * .1f), .3f, q * .8f, p.Body);
            float r = half * .56f, cy = Math.Max(y0 + r + 5, heart.Y - r * .35f);
            for (int i = 0; i < 26; i++)
            {
                // Laurel leaves lie along the ring and splay to both sides of it.
                float a = MathF.PI * .5f + (i / 2 + .5f) * MathF.PI / 13 * (i % 2 == 0 ? 1 : -1);
                foreach (float s in new[] { -1f, 1f })
                {
                    Vector2 root = new Vector2(_x, cy) + Polar(a, r), t = Polar(a + MathF.PI * .5f * (i % 2 == 0 ? -1 : 1) + s * (i % 2 == 0 ? 1 : -1) * .5f, r * .3f), n = new Vector2(-t.Y, t.X) * .22f;
                    pen.Slab(Ccw([root, root + t * .5f + n, root + t, root + t * .5f - n]), .7f, 2.2f + .3f * s, .5f, p.Fitting);
                }
            }
            pen.Mound(Circle(_x, cy, r * .5f, 16), .7f, 3, p.Inlay);
        }

        /// <summary>The door of a palace: a fretwork light over two leaves with rows of gilt studs.</summary>
        public void FretworkGate()
        {
            pen.Fill(b.Outline, .4f, Night);
            pen.Frame(b.Outline, _rim * 1.2f, 0, q + 1.6f, p.Body);
            var view = b.Inset(_rim * 1.2f + 1);
            float split = view.Y0 + view.Height * .7f;
            pen.Slab(Box(view.X0, split - 3, view.X1, split + 3), .4f, q + 1, 1, p.Body);
            // Two leaves.
            foreach (float s in new[] { -1f, 1f })
            {
                float xa = s < 0 ? view.X0 + .5f : _x + .8f, xb = s < 0 ? _x - .8f : view.X1 - .5f;
                var leaf = new Box2(xa, view.Y0 + .5f, xb, split - 3.5f);
                pen.Slab(leaf.Outline, .5f, 2.4f, .7f, p.Inlay);
                int nx = Math.Max(3, (int)MathF.Round(leaf.Width / 9.5f)), ny = Math.Max(4, (int)MathF.Round(leaf.Height / 9.5f));
                float r = Math.Min(leaf.Width / nx, leaf.Height / ny) * .27f;
                float handle = Math.Min(leaf.Width * .24f, leaf.Height * .16f);
                var ring = new Vector2(_x + s * (leaf.Width * .3f), leaf.Y0 + leaf.Height * .52f);
                for (int i = 0; i < nx; i++)
                for (int j = 0; j < ny; j++)
                {
                    var at = new Vector2(leaf.X0 + leaf.Width * (i + .5f) / nx, leaf.Y0 + leaf.Height * (j + .5f) / ny);
                    if (Vector2.Distance(at, ring) > handle * 1.35f + r) pen.Stud(at.X, at.Y, r, 2.3f, 2.3f + r * .9f, p.Fitting, 8);
                }
                pen.Slab(Circle(ring.X, ring.Y, handle, 12), 2.3f, 3.8f, .8f, p.Fitting);
                pen.Mound(Circle(ring.X, ring.Y + handle * .15f, handle * .55f, 8), 3.6f, 5.6f, p.Fitting);
                pen.Rib(Circle(ring.X, ring.Y - handle * .42f, handle * .62f, 14), .8f, 4.2f, 5.6f, Dim(p.Fitting, 1.2f), closed: true);
            }
            // The light above: key patterns turned toward each other over oiled paper.
            var light = new Box2(view.X0, split + 3, view.X1, view.Y1);
            pen.Shade(light.Outline, new(_x, light.Mid), .6f, 2, v => Pane(Vector3.Lerp(Hue * .75f, Hue * .32f, Math.Clamp(Math.Abs(v.X - _x) / (light.Width * .5f), 0, 1)), Paper));
            int keys = Math.Clamp((int)MathF.Round(light.Width / Math.Max(10, light.Height)), 1, 4) * 2;
            float cw = light.Width / keys, ch = light.Height, bar = Math.Max(.6f, Math.Min(cw, ch) * .035f);
            for (int i = 0; i < keys; i++)
            {
                float cx = light.X0 + cw * (i + .5f), hand = i % 2 == 0 ? 1 : -1;
                Vector2 K(float u, float v) => new(cx + hand * u * cw * .5f, light.Mid + v * ch * .5f);
                Line(bar, .6f, 2.4f, p.Body, K(-1, -.8f), K(.72f, -.8f), K(.72f, .72f), K(-.62f, .72f), K(-.62f, -.38f), K(.3f, -.38f), K(.3f, .28f), K(-.2f, .28f), K(-.2f, -.02f));
                if (i > 0) Line(bar, .6f, 2.8f, p.Body, new(light.X0 + cw * i, light.Y0), new(light.X0 + cw * i, light.Y1));
            }
        }

        /// <summary>Shelves of books with a globe or a bust among them.</summary>
        public void Bookcase()
        {
            var rng = new DecorRng(seed);
            var view = b.Inset(_rim + 1);
            pen.Fill(b.Outline, .3f, Dim(p.Body, .3f));
            pen.Frame(b.Outline, _rim, 0, q + 2, p.Body);
            int shelves = Math.Clamp((int)MathF.Round(view.Height / 27), 2, 6), bays = view.Width > 92 ? 2 : 1;
            float pitch = view.Height / shelves, board = 1.7f, deep = q + .8f;
            if (bays == 2) pen.Slab(Box(_x - 1.7f, view.Y0, _x + 1.7f, view.Y1), .3f, deep + .6f, .7f, p.Body);
            Vector4[] cloth =
            [
                Dim(p.Inlay, .9f), Solid(.22f, .036f, .026f), Solid(.045f, .10f, .06f), Solid(.055f, .06f, .13f), Solid(.26f, .15f, .06f), Solid(.12f, .055f, .028f), Solid(p.Wall * .75f),
            ];
            for (int s = 0; s < shelves; s++)
            {
                float y = view.Y0 + pitch * s + board, room = pitch - board * 2;
                if (s > 0) pen.Slab(Box(view.X0, y - board * 2, view.X1, y), .3f, deep + .4f, .5f, p.Body);
                for (int bay = 0; bay < bays; bay++)
                {
                    float x = (bays == 1 || bay == 0 ? view.X0 : _x + 1.7f) + 1.2f, end = (bays == 1 || bay == 1 ? view.X1 : _x - 1.7f) - 1.2f;
                    int odd = (int)(rng.NextFloat() * 5);
                    float span = end - x, hole = x + span * rng.Range(.15f, .62f);
                    bool placed = odd > 2 || room < 14;
                    while (x < end - 2.4f)
                    {
                        if (!placed && x > hole)
                        {
                            placed = true;
                            float r = Math.Min(room * .34f, (end - x) * .4f);
                            if (r < 4) continue;
                            float c = x + r + 1;
                            if (odd == 0)
                            {
                                pen.Slab(Box(c - r * .5f, y, c + r * .5f, y + r * .26f), .4f, deep - .8f, .4f, p.Fitting);
                                pen.Mound(Circle(c, y + r * 1.25f, r, 14), .6f, deep, Dim(p.Inlay, .7f));
                                pen.Rib([.. Enumerable.Range(0, 9).Select(k => new Vector2(c, y + r * 1.25f) + Polar(-1.1f + k * .4f, r * 1.07f))], .5f, .6f, deep * .7f, p.Fitting);
                            }
                            else
                            {
                                // Some books lie down.
                                for (int k = 0; k < 3; k++)
                                {
                                    float inset = k * r * .12f, h = r * .34f;
                                    pen.Slab(Box(c - r + inset, y + k * h, c + r - inset * .5f, y + (k + 1) * h - .15f), .4f, deep - .4f - k * .5f, .5f, cloth[(int)(rng.NextFloat() * cloth.Length)]);
                                }
                            }
                            x = c + r + 1.2f;
                            continue;
                        }
                        float w = Math.Min(rng.Range(2.6f, 5.6f), end - x), tall = room * rng.Range(.62f, .95f), d = deep - rng.Range(.4f, 1.8f);
                        if (w < 2) break;
                        var paint = Dim(cloth[(int)(rng.NextFloat() * cloth.Length)], rng.Range(.75f, 1.25f));
                        pen.Slab(Box(x + .12f, y, x + w - .12f, y + tall), .4f, d, .7f, paint);
                        if (w > 3.2f)
                            foreach (float t in new[] { .16f, .8f }) pen.Fill(Box(x + .8f, y + tall * t, x + w - .8f, y + tall * t + 1.1f), d + .08f, p.Fitting);
                        x += w;
                    }
                }
            }
        }

        /// <summary>A stage in a gilt arch, with the curtain drawn to both sides.</summary>
        public void Proscenium()
        {
            float rise = Math.Min(b.Height * .24f, b.Width * .2f), spring = b.Y1 - rise;
            Vector2[] arch = [new(b.X0, b.Y0), new(b.X1, b.Y0), .. Arch(b.X0, b.X1, spring, rise, 9, round: true).Reverse()];
            float Top(float x)
            {
                float t = Math.Clamp((x - _x) / (b.Width * .5f), -1, 1);
                return spring + rise * MathF.Sqrt(Math.Max(0, 1 - t * t));
            }
            var glow = new Vector2(_x, b.Y0 + b.Height * .2f);
            pen.Shade(Offset(arch, _rim * .6f), glow, .4f, 4, v => Pane(Vector3.Lerp(Hue * .62f, p.Accent * .012f, MathF.Pow(Math.Clamp(Vector2.Distance(v, glow) / (b.Height * .75f), 0, 1), .55f))));
            var silk = p.Inlay;
            float edge = _rim * .9f, tie = b.Y0 + b.Height * .36f, half = b.Width * .5f - edge;
            const int folds = 7, rows = 9;
            foreach (float s in new[] { -1f, 1f })
            {
                // The free edge hangs from the middle, is gathered at the tie and falls straight below it.
                float Free(float y)
                {
                    float head = Top(_x) - _rim;
                    if (y > tie) return half * (.78f - .70f * MathF.Pow(Math.Clamp((y - tie) / (head - tie), 0, 1), 1.7f));
                    return half * (.78f - .12f * MathF.Pow((tie - y) / (tie - b.Y0), .6f));
                }
                Vector3 At(int i, int j)
                {
                    float t = i / (folds * 2f), y = b.Y0 + 1 + (b.Y1 - _rim * .6f - b.Y0 - 1) * j / rows;
                    float x = float.Lerp(half, Free(y), t);
                    y = Math.Min(y, Top(_x + s * x) - _rim * .5f);
                    return new(_x + s * x, y, 1 + (i % 2 == 1 ? q * .62f : 0) * (.55f + .45f * MathF.Min(1, MathF.Abs(y - tie) / 20)) + t * .8f);
                }
                for (int i = 0; i < folds * 2; i++)
                for (int j = 0; j < rows; j++)
                    pen.Sheet(Dim(silk, i % 2 == 0 ? .62f : 1.05f), At(i, j), At(i + 1, j), At(i + 1, j + 1), At(i, j + 1));
                float hold = _x + s * half * .84f;
                pen.Rib([new(_x + s * half * .99f, tie + 3), new(hold, tie - 1.5f), new(_x + s * half * .74f, tie + 1)], 1.3f, q * .4f, q + 1.8f, p.Fitting);
                pen.Slab([new(hold - 1.6f, tie - 11), new(hold + 1.6f, tie - 11), new(hold + 1, tie - 2), new(hold - 1, tie - 2)], q * .5f, q + 1.8f, .6f, p.Fitting);
            }
            // Three swags across the top.
            for (int k = 0; k < 3; k++)
            {
                float xa = b.X0 + edge + (half * 2) * k / 3, xb = b.X0 + edge + half * 2 * (k + 1) / 3, deep = b.Height * .15f;
                const int steps = 8, bands = 5;
                Vector3 At(int i, int j)
                {
                    float t = i / (float)steps, x = float.Lerp(xa, xb, t), roof = Top(x) - _rim * .7f, sag = MathF.Sin(t * MathF.PI);
                    return new(x, roof - (roof - (Math.Min(Top(xa), Top(xb)) - _rim - deep * (.35f + .65f * sag))) * j / bands, q * .75f + (j % 2 == 1 ? 1.7f : 0) + sag * .8f);
                }
                for (int i = 0; i < steps; i++)
                for (int j = 0; j < bands; j++)
                    pen.Sheet(j == bands - 1 ? p.Fitting : Dim(silk, j % 2 == 0 ? .8f : 1.12f), At(i, j + 1), At(i + 1, j + 1), At(i + 1, j), At(i, j));
            }
            pen.Frame(arch, _rim * 1.15f, 0, q + 3, p.Fitting);
            pen.Slab(Box(b.X0, b.Y0, b.X1, b.Y0 + 4), 0, q + 2.4f, .8f, p.Body);
            pen.Slab(Ccw([.. Star(new(_x, b.Y1 - _rim * .6f), _rim * 1.5f, _rim * .8f, 8)]), q, q + 4.2f, 1, p.Fitting);
        }

        /// <summary>A wall of graves: rows of niches with a skull in each, and bones laid between the rows.</summary>
        public void NicheWall()
        {
            var rng = new DecorRng(seed);
            pen.Slab(b.Outline, 0, 1.4f, .8f, Quiet);
            int rows = Math.Clamp((int)MathF.Round(b.Height / 38), 1, 4);
            float bone = Math.Clamp(b.Height * .055f, 4, 7), pitch = (b.Height - bone * 1.6f) / rows, tall = pitch - bone * 1.9f;
            int across = Math.Max(1, (int)(b.Width / (tall * .95f)));
            float step = b.Width / across, half = Math.Min(step * .5f - 3, tall * .46f);
            var ivory = Solid(Vector3.Lerp(new(.56f, .47f, .33f), p.Wall, .25f));
            for (int j = 0; j < rows; j++)
            {
                float y = b.Y0 + bone * 1.7f + pitch * j;
                for (int i = 0; i < across; i++)
                {
                    float x = b.X0 + step * (i + .5f);
                    Vector2[] hole = [new(x - half, y), new(x + half, y), .. Arch(x - half, x + half, y + tall - half, half, 6, round: true).Reverse()];
                    bool lit = rng.NextFloat() < .34f;
                    var flame = new Vector2(x + half * .5f, y + tall * .2f);
                    pen.Shade(hole, flame, 1.6f, 2, v => lit
                        ? Pane(Vector3.Lerp(new Vector3(1, .45f, .13f) * .8f, new(.05f, .014f, .004f), MathF.Pow(Math.Clamp(Vector2.Distance(v, flame) / tall, 0, 1), .6f)))
                        : Dim(p.Body, .14f));
                    pen.Frame(hole, Math.Max(1.6f, half * .14f), 1.2f, q + 1.2f, p.Body);
                    if (rng.NextFloat() < .12f) continue;
                    Skull(new(x + rng.Range(-.08f, .08f) * half, y + half * .74f), half * .6f, Dim(ivory, rng.Range(.78f, 1.08f)), rng.Range(-.12f, .12f));
                }
                Bones(y - bone * .85f);
            }

            void Bones(float y)
            {
                int n = Math.Max(2, (int)(b.Width / 24));
                for (int i = 0; i < n; i++)
                {
                    float x0 = b.X0 + 3 + (b.Width - 6) * i / n, x1 = b.X0 + 3 + (b.Width - 6) * (i + 1) / n - 1.4f, r = bone * .17f, tilt = rng.Range(-.5f, .5f);
                    Line(r, 1.2f, 2.9f, ivory, new(x0 + 1.5f, y - tilt), new(x1 - 1.5f, y + tilt));
                    foreach (var (ex, ey) in new[] { (x0 + 1.4f, y - tilt), (x1 - 1.4f, y + tilt) })
                        foreach (float s in new[] { -1f, 1f }) pen.Stud(ex, ey + s * r * 1.1f, r * 1.35f, 1.2f, 3.3f, ivory, 6);
                }
            }
        }

        private void Skull(Vector2 c, float r, Vector4 bone, float tilt)
        {
            float cos = MathF.Cos(tilt), sin = MathF.Sin(tilt), back = 1.7f, front = back + q * .85f;
            Vector2 At(float x, float y) => c + new Vector2(x * cos - y * sin, x * sin + y * cos) * r;
            Vector2[] jaw = [At(-.42f, -.98f), At(.42f, -.98f), At(.5f, -.35f), At(-.5f, -.35f)];
            pen.Slab(jaw, back, front - .8f, .6f, Dim(bone, .92f));
            var dome = new Vector2[14];
            for (int i = 0; i < dome.Length; i++)
            {
                float a = MathF.Tau * i / dome.Length;
                dome[i] = At(MathF.Cos(a) * (MathF.Sin(a) < 0 ? .78f : .86f), .18f + MathF.Sin(a) * (MathF.Sin(a) < 0 ? .62f : .8f));
            }
            pen.Mound(dome, back, front, bone);
            var dark = new Vector4(.012f, .009f, .007f, Stone);
            float face = back + (front - back) * .97f;
            foreach (float s in new[] { -1f, 1f })
                pen.Fill(Ccw([At(s * .12f, .06f), At(s * .3f, -.08f), At(s * .56f, .02f), At(s * .56f, .26f), At(s * .32f, .34f), At(s * .14f, .24f)]), face + .12f, dark);
            pen.Fill([At(-.12f, -.24f), At(.12f, -.24f), At(0, .02f)], face + .12f, dark);
            for (int i = -2; i <= 2; i++) pen.Fill([At(i * .15f - .012f, -.82f), At(i * .15f + .012f, -.82f), At(i * .15f + .012f, -.5f), At(i * .15f - .012f, -.5f)], front - .72f, dark);
        }

        // ---- Tiles, cloth and painted work ----------------------------------------------------------

        /// <summary>Painted tiles. Four of them make a star, and a border runs round the whole field.</summary>
        public void TileStar()
        {
            float tile = Math.Clamp(Math.Min(b.Width, b.Height) / 6, 13, 24);
            int nx = Math.Max(4, (int)MathF.Round(b.Width / tile)) / 2 * 2, ny = Math.Max(4, (int)MathF.Round(b.Height / tile)) / 2 * 2;
            float tw = b.Width / nx, th = b.Height / ny;
            Vector4 glaze = Pale, blue = p.Inlay, light = Solid(Vector3.Lerp(p.Accent, p.Wall, .55f)), gold = Dim(p.Fitting, 1.15f);
            pen.Fill(b.Outline, .4f, Dim(glaze, .55f));
            for (int i = 0; i < nx; i++)
            for (int j = 0; j < ny; j++)
            {
                bool rim = i == 0 || j == 0 || i == nx - 1 || j == ny - 1;
                var t = new Box2(b.X0 + i * tw + .35f, b.Y0 + j * th + .35f, b.X0 + (i + 1) * tw - .35f, b.Y0 + (j + 1) * th - .35f);
                pen.Slab(t.Outline, .3f, 1.5f, .45f, rim ? blue : glaze);
                var c = new Vector2((t.X0 + t.X1) * .5f, t.Mid);
                float r = Math.Min(t.Width, t.Height) * .5f;
                if (rim)
                {
                    pen.Fill(Star(c, r * .74f, r * .3f, 4), 1.62f, glaze);
                    pen.Fill(Circle(c.X, c.Y, r * .17f, 8), 1.74f, gold);
                    continue;
                }
                // A corner of this tile is the centre of the figure that four of them share.
                float sx = (i % 2 == 1) == (nx / 2 % 2 == 0) ? 1 : -1, sy = (j % 2 == 1) == (ny / 2 % 2 == 0) ? 1 : -1;
                Vector2 heart = new(c.X + sx * t.Width * .5f, c.Y + sy * t.Height * .5f), far = new(c.X - sx * t.Width * .5f, c.Y - sy * t.Height * .5f);
                Vector2 P(float u, float v) => heart + new Vector2(-sx * u * t.Width, -sy * v * t.Height);
                Paint(blue, 1.62f, P(0, 0), P(.92f, 0), P(.62f, .2f), P(.72f, .72f), P(.2f, .62f), P(0, .92f));
                Paint(light, 1.74f, P(0, 0), P(.62f, 0), P(.46f, .14f), P(.5f, .5f), P(.14f, .46f), P(0, .62f));
                Paint(glaze, 1.86f, P(0, 0), P(.34f, 0), P(.27f, .27f), P(0, .34f));
                Paint(gold, 1.98f, P(0, 0), P(.16f, 0), P(.12f, .12f), P(0, .16f));
                Vector2 Q(float u, float v) => far + new Vector2(sx * u * t.Width, sy * v * t.Height);
                Paint(blue, 1.62f, Q(0, 0), Q(.24f, 0), Q(.17f, .17f), Q(0, .24f));
            }
            pen.Frame(b.Outline, _rim * .7f, 0, q + .4f, p.Body);

            void Paint(Vector4 color, float d, params Vector2[] shape) => pen.Fill(Ccw(shape), d, color);
        }

        /// <summary>Woven bands with stepped frets about a stepped diamond.</summary>
        public void StepFret()
        {
            pen.Slab(b.Outline, 0, 1.2f, .6f, Dim(p.Inlay, .75f));
            var view = b.Inset(4);
            Vector4[] wool = [Pale, Solid(p.Accent * .3f), p.Body, Dim(p.Fitting, 1.1f)];
            float band = Math.Clamp(view.Height * .17f, 9, 26);
            foreach (float s in new[] { -1f, 1f })
            {
                float y0 = s < 0 ? view.Y0 : view.Y1 - band, mid = y0 + band * .5f;
                pen.Fill(Box(view.X0, y0, view.X1, y0 + band), 1.4f, wool[1]);
                pen.Fill(Box(view.X0, s < 0 ? y0 + band : y0 - 2.4f, view.X1, s < 0 ? y0 + band + 2.4f : y0), 1.4f, wool[3]);
                int n = Math.Max(2, (int)MathF.Round(view.Width / (band * 1.25f)));
                float w = view.Width / n;
                for (int i = 0; i < n; i++)
                {
                    float x = view.X0 + w * i;
                    // A stair climbs to the hook of the fret and the next one hangs from above.
                    for (int k = 0; k < 4; k++)
                        pen.Fill(Box(x + w * .125f * k, y0 + band * .06f, x + w * .125f * (k + 1), y0 + band * (.06f + .2f * (k + 1))), 1.6f, wool[0]);
                    float u = w * .11f, v = band * .16f, hx = x + w * .5f;
                    pen.Fill(Box(hx, y0 + band * .7f, hx + u * 3.6f, y0 + band * .7f + v), 1.6f, wool[0]);
                    pen.Fill(Box(hx + u * 2.7f, y0 + band * .28f, hx + u * 3.6f, y0 + band * .7f), 1.6f, wool[0]);
                    pen.Fill(Box(hx + u * 1.2f, y0 + band * .28f, hx + u * 2.7f, y0 + band * .28f + v), 1.6f, wool[0]);
                }
            }
            // The diamond and its smaller neighbours are built from the same steps.
            float r = Math.Min(view.Height * .5f - band - 5, view.Width * .5f - 4), cy = view.Mid;
            void Diamond(float x, float size, int turn)
            {
                for (int k = 0; k < 4; k++)
                {
                    float s = size * (1 - k * .24f), d = 1.4f + (k + 1) * .5f;
                    const int steps = 5;
                    for (int j = -steps + 1; j < steps; j++)
                    {
                        float half = s * (steps - Math.Abs(j)) / steps, h = s / steps;
                        pen.Fill(Box(x - half, cy + (j - .5f) * h, x + half, cy + (j + .5f) * h), d, wool[(k + turn) % 4]);
                    }
                }
                pen.Stud(x, cy, size * .12f, 3.4f, 4.8f, p.Fitting, 4);
            }
            Diamond(_x, r, 0);
            float rest = view.Width * .5f - r - 5, small = Math.Min(rest * .5f, r * .62f);
            if (small > 7)
                foreach (float s in new[] { -1f, 1f }) Diamond(_x + s * (r + 5 + small), small, 1);
            pen.Frame(b.Outline, 3.4f, 0, q * .8f, p.Body);
        }

        /// <summary>A round shield of painted boards on two crossed axes.</summary>
        public void WarShield()
        {
            pen.Fill(b.Outline, .4f, Night);
            int boards = Math.Max(4, (int)(b.Width / 13));
            for (int i = 0; i < boards; i++)
                pen.Slab(Box(b.X0 + b.Width * i / boards + .3f, b.Y0, b.X0 + b.Width * (i + 1) / boards - .3f, b.Y1), .4f, 1.4f + (i * 7 % 3) * .25f, .6f, Dim(p.Body, .62f + (i * 5 % 4) * .07f));
            pen.Frame(b.Outline, _rim, 0, q + 1.2f, p.Body);
            var c = new Vector2(_x, _y);
            float r = _r * .74f, front = q + 1.2f;
            foreach (float s in new[] { -1f, 1f })
            {
                // The haft runs corner to corner. The blade is outside the shield, turned down and out.
                Vector2 d = Vector2.Normalize(new(s * .8f, 1)), n = new(d.Y * s, -d.X * s), foot = c - d * _r * 1.16f, tip = c + d * _r * 1.2f;
                Line(1.7f, 1.6f, q + .2f + s * .4f, Solid(.16f, .078f, .032f), foot, tip);
                Vector2 At(float u, float v) => tip - d * u + n * v;
                float k = _r * .3f;
                pen.Slab(Ccw([At(k * .18f, 1.5f), At(k * .02f, k * .5f), At(-k * .16f, k * .92f), At(k * .42f, k * 1.12f), At(k * 1.08f, k * .86f), At(k * .74f, k * .45f), At(k * .66f, 1.5f), At(k * .66f, -2.6f), At(k * .18f, -2.6f)]),
                    2, q + 1.4f + s * .4f, 1.1f, p.Fitting);
            }
            // Two colours wind out of the boss.
            const int arms = 6, rings = 6;
            Vector2 Turn(int i, int k) => c + Polar(MathF.Tau * i / (arms * 2f) + k * .16f, r * (.18f + .74f * k / rings));
            for (int i = 0; i < arms * 2; i++)
            for (int k = 0; k < rings; k++)
            {
                float D(int j) => front - 1.3f * j / rings;
                Vector3 V(Vector2 v, int j) => new(v.X, v.Y, D(j));
                var paint = i % 2 == 0 ? p.Inlay : Pale;
                // Boards show as slight changes of tone.
                Vector2 a = Turn(i, k), e = Turn(i + 1, k), f = Turn(i + 1, k + 1), g = Turn(i, k + 1);
                Vector2 mid = c + Vector2.Normalize((a + e) * .5f - c) * Vector2.Distance(a, c), far = c + Vector2.Normalize((f + g) * .5f - c) * Vector2.Distance(g, c);
                pen.Sheet(paint, V(a, k), V(mid, k), V(far, k + 1), V(g, k + 1));
                pen.Sheet(Dim(paint, .93f), V(mid, k), V(e, k), V(f, k + 1), V(far, k + 1));
            }
            pen.Rings(Circle(_x, _y, r, 28), [(0, .5f), (0, front - .6f), (.8f, front + .4f), (r * .1f, front + .4f), (r * .12f, front - 1.6f)], p.Fitting);
            for (int i = 0; i < 16; i++)
            {
                var at = c + Polar(MathF.Tau * i / 16, r * .95f);
                pen.Stud(at.X, at.Y, r * .032f + .4f, front + .3f, front + 1.3f, p.Fitting, 6);
            }
            pen.Slab(Circle(_x, _y, r * .27f, 16), front - 1, front + .8f, .7f, p.Fitting);
            pen.Mound(Circle(_x, _y, r * .2f, 14), front + .6f, front + 4.2f, Dim(p.Fitting, 1.15f));
        }

        /// <summary>A wheel of eight spokes over lotus leaves.</summary>
        public void DharmaWheel()
        {
            var c = new Vector2(_x, _y);
            float r = _r * .98f;
            pen.Slab(b.Outline, 0, 1, .6f, Dim(p.Inlay, .75f));
            pen.Frame(b.Outline, _rim, 0, q + 1, p.Body);
            for (int layer = 0; layer < 2; layer++)
            for (int i = 0; i < 16; i++)
            {
                // A ring of petals, the near ones half a step on from those behind.
                float a = MathF.Tau * (i + layer * .5f) / 16, s0 = r * (layer == 0 ? .74f : .7f), s1 = r * (layer == 0 ? 1.02f : .92f), half = .19f;
                Vector2[] leaf = [c + Polar(a - half * .62f, s0), c + Polar(a + half * .62f, s0), c + Polar(a + half, (s0 + s1) * .5f), c + Polar(a, s1), c + Polar(a - half, (s0 + s1) * .5f)];
                pen.Slab(Ccw([leaf[0], leaf[4], leaf[3], leaf[2], leaf[1]]), .9f, q * (layer == 0 ? .5f : .85f), .9f, layer == 0 ? Pale : p.Inlay);
            }
            pen.Slab(Circle(_x, _y, r * .74f, 28), .9f, q * .6f, .8f, Dim(p.Inlay, .5f));
            var gilt = Dim(p.Fitting, 1.25f);
            pen.Rings(Circle(_x, _y, r * .72f, 32), [(0, q * .5f), (0, q + .8f), (.9f, q + 1.6f), (r * .07f, q + 1.6f), (r * .1f, q + .9f), (r * .13f, q + .9f), (r * .15f, q * .6f)], gilt);
            for (int i = 0; i < 8; i++)
            {
                float a = MathF.Tau * i / 8 + MathF.PI * .125f;
                Spike(c + Polar(a, r * .12f), c + Polar(a, r * .6f), r * .035f + .5f, q * .5f, q + 1.4f, gilt);
                var knot = c + Polar(a, r * .35f);
                pen.Stud(knot.X, knot.Y, r * .052f, q * .6f, q + 2.2f, gilt, 8);
                var knob = c + Polar(a, r * .79f);
                pen.Stud(knob.X, knob.Y, r * .062f, q * .5f, q + 2, gilt, 8);
            }
            pen.Slab(Circle(_x, _y, r * .2f, 18), q * .6f, q + 2, .9f, gilt);
            // Three colours turn about the hub.
            for (int i = 0; i < 3; i++)
                pen.Fill(Sector(c, r * .02f, r * .135f, MathF.Tau * i / 3, MathF.Tau * (i + .92f) / 3, 5), q + 2.2f, i == 0 ? p.Inlay : i == 1 ? Pale : Dim(p.Body, .5f));
        }

        /// <summary>A painting of circles and bars.</summary>
        public void Composition()
        {
            var rng = new DecorRng(seed);
            var view = b.Inset(_rim * .8f);
            pen.Slab(b.Outline, 0, 1, .5f, Pale);
            pen.Frame(b.Outline, _rim * .8f, 0, q, Dim(p.Fitting, .3f));
            Vector4 ink = Solid(.016f, .016f, .018f), first = p.Inlay, second = p.DadoStone, third = Dim(p.Fitting, 1.2f), warm = Solid(.72f, .43f, .025f), red = Solid(.52f, .035f, .02f), blue = Solid(.018f, .075f, .30f);
            // The accent of the district takes the largest shape. The others take what differs from it.
            var others = new[] { red, warm, blue }.OrderByDescending(c => Vector4.Distance(c, first)).ToArray();
            float w = view.Width, h = view.Height, m = Math.Min(w, h);
            float mirror = rng.NextFloat() < .5f ? 1 : -1;
            Vector2 At(float u, float v) => new(_x + mirror * (u - .5f) * w, view.Y0 + v * h);
            void Disc(Vector2 c, float r, float d, Vector4 color) => pen.Slab(Clip(Circle(c.X, c.Y, r, 28), view.Outline), .8f, d, .5f, color);
            void Bar(Vector2 from, Vector2 to, float half, float d, Vector4 color) => pen.Slab(Clip(Ccw(
                [from + Side(from, to) * half, to + Side(from, to) * half, to - Side(from, to) * half, from - Side(from, to) * half]), view.Outline), .8f, d, .35f, color);
            static Vector2 Side(Vector2 a, Vector2 b) { var d = Vector2.Normalize(b - a); return new(-d.Y, d.X); }
            switch ((seed & 0x7fffffff) % 3)
            {
                case 0:
                    // A great disc crossed by a black diagonal.
                    Disc(At(.4f, .58f), m * .34f, 2.2f, first);
                    Disc(At(.4f, .58f), m * .12f, 3, ink);
                    Bar(At(.02f, .12f), At(.9f, .94f), m * .022f, 3.6f, ink);
                    Bar(At(.12f, .1f), At(.98f, .9f), m * .008f, 3.6f, ink);
                    pen.Slab(Ccw([At(.62f, .06f), At(.95f, .06f), At(.95f, .42f)]), .8f, 2, .5f, others[0]);
                    Disc(At(.78f, .74f), m * .1f, 2.8f, others[1]);
                    for (int i = 0; i < 4; i++) Bar(At(.06f, .8f + i * .045f), At(.24f, .8f + i * .045f), m * .009f, 1.8f, ink);
                    break;
                case 1:
                    // Panes of a grid, after the painters who used nothing else.
                    foreach (var (x0, y0, x1, y1, color) in new[] { (0f, .52f, .56f, 1f, first), (.8f, .74f, 1f, 1f, others[0]), (.56f, 0f, .8f, .24f, others[1]), (0f, 0f, .2f, .3f, ink), (.8f, .24f, 1f, .52f, second) })
                    {
                        Vector2 a = At(x0, y0), c = At(x1, y1);
                        pen.Slab(Box(Math.Min(a.X, c.X), a.Y, Math.Max(a.X, c.X), c.Y), .8f, 1.8f, .3f, color);
                    }
                    foreach (var (x0, y0, x1, y1) in new[] { (0f, .52f, 1f, .52f), (.56f, 0f, .56f, 1f), (.8f, 0f, .8f, 1f), (.56f, .24f, 1f, .24f), (.8f, .74f, 1f, .74f), (0f, .3f, .56f, .3f), (.2f, 0f, .2f, .52f) })
                        Bar(At(x0, y0), At(x1, y1), m * .016f, 2.8f, ink);
                    break;
                default:
                    // Quarter rounds in a chequer of four by some.
                    int nx = Math.Max(2, (int)MathF.Round(w / 32)), ny = Math.Max(2, (int)MathF.Round(h / 32));
                    float cw = w / nx, ch = h / ny;
                    for (int i = 0; i < nx; i++)
                    for (int j = 0; j < ny; j++)
                    {
                        var cell = new Box2(view.X0 + i * cw, view.Y0 + j * ch, view.X0 + (i + 1) * cw, view.Y0 + (j + 1) * ch);
                        int kind = (int)(rng.NextFloat() * 5), hue = (int)(rng.NextFloat() * 6);
                        var color = hue switch { 0 or 1 => first, 2 => others[0], 3 => others[1], 4 => ink, _ => second };
                        var back = (i + j) % 2 == 0 ? Pale : third;
                        pen.Slab(cell.Outline, .6f, 1.4f, .25f, hue == 5 ? Pale : back);
                        Vector2 corner = new((kind & 1) == 0 ? cell.X0 : cell.X1, (kind & 2) == 0 ? cell.Y0 : cell.Y1);
                        float turn = (kind & 3) switch { 0 => 0, 1 => .5f, 2 => 1.5f, _ => 1 };
                        if (kind < 4) pen.Slab(Ccw([corner, .. Enumerable.Range(0, 9).Select(k => { var v = Polar(MathF.PI * (turn + k / 16f), 1); return corner + new Vector2(v.X * cw, v.Y * ch) * .98f; })]), 1.2f, 2.4f, .4f, color);
                        else pen.Slab(Circle((cell.X0 + cell.X1) * .5f, cell.Mid, Math.Min(cw, ch) * .36f, 18), 1.2f, 2.4f, .4f, color);
                    }
                    break;
            }
        }

        /// <summary>A great lollipop with a wrapped sweet to each side of its stick.</summary>
        public void CandySwirl()
        {
            var c = new Vector2(_x, _y + _r * .08f);
            float r = _r * .82f, front = q + .8f;
            pen.Slab(b.Cut(_r * .22f, _r * .22f, _r * .22f, _r * .22f), 0, 1.4f, 1, p.Body);
            pen.Rib(b.Inset(5).Cut(_r * .2f, _r * .2f, _r * .2f, _r * .2f), 1.1f, 1.2f, 2.8f, p.Inlay, closed: true);
            Line(r * .05f + .6f, 1.2f, q * .8f, Pale, new(_x, b.Y0 + 7), new(_x, c.Y - r * .8f));
            // Bands wind from the middle to the rim and swell on the way.
            const int arms = 12, rings = 8;
            Vector4[] sugar = [Pale, p.Inlay, Pale, Dim(p.Fitting, 1.1f)];
            Vector3 V(int i, int k)
            {
                float t = k / (float)rings;
                var at = c + Polar(MathF.Tau * i / (arms * 2f) + t * 2.6f, r * t);
                return new(at, front + r * .16f * MathF.Sqrt(Math.Max(0, 1 - t * t)));
            }
            for (int i = 0; i < arms * 2; i++)
            for (int k = 0; k < rings; k++)
                pen.Sheet(sugar[i / 2 % 4], V(i, k), V(i + 1, k), V(i + 1, k + 1), V(i, k + 1));
            pen.Rings(Circle(_x, c.Y, r * 1.06f, 32), [(0, 1.2f), (0, front - 1), (1.2f, front + 1), (r * .07f, front + .4f)], p.Inlay);
            foreach (float s in new[] { -1f, 1f })
            {
                float k = _r * .13f;
                Vector2 o = new(_x + s * (b.Width * .5f - k * 2.4f - 7), b.Y0 + k * 1.7f + 6);
                if (Vector2.Distance(o, c) < r * 1.06f + k * 1.2f) o.X = _x + s * (r * .62f + k);
                if (Vector2.Distance(o, c) < r * 1.06f + k) continue;
                foreach (float t in new[] { -1f, 1f })
                    pen.Slab(Ccw([new(o.X + t * k * .8f, o.Y), new(o.X + t * k * 1.9f, o.Y + k * .7f), new(o.X + t * k * 1.6f, o.Y), new(o.X + t * k * 1.9f, o.Y - k * .7f)]), 1.4f, 2.8f, .5f, p.Fitting);
                pen.Mound(Circle(o.X, o.Y, k, 12), 1.3f, 1.4f + k * .9f, s < 0 ? p.Inlay : Dim(p.Fitting, 1.15f));
            }
        }

        // ---- Machines and screens -------------------------------------------------------------------

        /// <summary>A clock with long and short rays that end in balls.</summary>
        public void StarburstClock()
        {
            var c = new Vector2(_x, _y);
            float r = _r * .98f, dial = r * .36f, front = q + 1.2f;
            pen.Slab(b.Cut(9, 9, 9, 9), 0, 1.4f, .8f, Quiet);
            // A soft four-pointed cloud behind the rays.
            var cloud = new Vector2[32];
            for (int i = 0; i < cloud.Length; i++) { float a = MathF.Tau * i / cloud.Length; cloud[i] = c + Polar(a, r * (.62f + .24f * MathF.Pow(Math.Abs(MathF.Cos(a * 2)), 1.6f))); }
            pen.Slab(cloud, 1.2f, 2.2f, .6f, p.Inlay);
            for (int i = 0; i < 24; i++)
            {
                float a = MathF.Tau * i / 24, reach = r * (i % 2 == 0 ? i % 4 == 0 ? .97f : .82f : .62f);
                Spike(c + Polar(a, dial * .9f), c + Polar(a, reach), i % 2 == 0 ? r * .028f + .5f : .8f, 1.8f, front - .4f, i % 2 == 0 ? p.Fitting : p.Body);
                if (i % 2 == 0)
                {
                    var tip = c + Polar(a, reach);
                    pen.Stud(tip.X, tip.Y, r * (i % 4 == 0 ? .05f : .036f) + .5f, 1.4f, front + .8f, i % 4 == 0 ? p.Body : p.Fitting, 8);
                }
            }
            pen.Rings(Circle(_x, _y, dial, 28), [(0, 1.6f), (0, front), (.8f, front + .8f), (dial * .13f, front + .8f), (dial * .17f, front)], p.Fitting);
            pen.Fill(Circle(_x, _y, dial * .84f, 24), front, Pale);
            for (int i = 0; i < 12; i++)
            {
                float a = MathF.Tau * i / 12;
                Line(i % 3 == 0 ? 1 : .55f, front, front + .4f, Solid(.02f, .02f, .024f), c + Polar(a, dial * .62f), c + Polar(a, dial * .76f));
            }
            Line(1, front, front + .9f, Solid(.02f, .02f, .024f), c, c + Polar(2.62f, dial * .4f));
            Line(.7f, front, front + 1.1f, Solid(.02f, .02f, .024f), c, c + Polar(.52f, dial * .66f));
            pen.Stud(_x, _y, dial * .11f, front, front + 1.8f, p.Inlay, 10);
        }

        /// <summary>A screen: a barred sun over a grid that runs to the horizon, and a row of invaders.</summary>
        public void ArcadeScreen()
        {
            pen.Slab(b.Cut(7, 7, 7, 7), 0, q + .6f, 1.2f, p.Body);
            var view = b.Inset(_rim + 2);
            float d = q + .8f, horizon = view.Y0 + view.Height * .36f;
            var warm = p.Accent / Math.Max(.01f, Peak(p.Accent));
            Vector3 cool = Hue, dusk = Vector3.Lerp(warm, cool, .5f);
            pen.Shade(Box(view.X0, horizon, view.X1, view.Y1), new(_x, horizon), d, 3, v => Pane(Vector3.Lerp(warm * .34f, cool * .02f + dusk * .015f, MathF.Pow(Math.Clamp((v.Y - horizon) / (view.Y1 - horizon), 0, 1), .6f))));
            pen.Fill(Box(view.X0, view.Y0, view.X1, horizon), d, Pane(cool * .012f + dusk * .01f));
            float r = Math.Min(view.Height * .36f, view.Width * .3f), cy = horizon + r * .42f;
            const int bars = 9;
            for (int i = 0; i < bars; i++)
            {
                float y0 = cy - r * .42f + r * 1.42f * i / bars, y1 = y0 + r * 1.42f / bars * (.5f + .5f * i / bars);
                float Half(float y) => MathF.Sqrt(Math.Max(.01f, r * r - (y - cy) * (y - cy)));
                pen.Fill([new(_x - Half(y0), y0), new(_x + Half(y0), y0), new(_x + Half(y1), y1), new(_x - Half(y1), y1)], d + .15f, Pane(Vector3.Lerp(warm, new(1, .72f, .16f), i / (bars - 1f))));
            }
            // The ground grid. Rows crowd together toward the horizon.
            for (int i = 0; i < 6; i++)
            {
                float t = MathF.Pow(i / 6f, 1.9f), y = horizon + (view.Y0 - horizon) * t;
                pen.Fill(Box(view.X0, y - .35f - t * .3f, view.X1, y + .35f), d + .15f, Glow(.95f));
            }
            for (int i = -5; i <= 5; i++)
            {
                float top = _x + i * view.Width * .055f, low = _x + i * view.Width * .19f, y = view.Y0;
                if (Math.Abs(low - _x) > view.Width * .5f)
                {
                    float t = (view.Width * .5f - Math.Abs(top - _x)) / Math.Abs(low - top);
                    (low, y) = (_x + MathF.Sign(i) * view.Width * .5f, horizon + (view.Y0 - horizon) * t);
                }
                pen.Fill([new(low - .55f, y), new(low + .55f, y), new(top + .28f, horizon), new(top - .28f, horizon)], d + .15f, Glow(.8f));
            }
            string[] alien = (seed & 1) == 0
                ? ["..#..#..", "...##...", "..####..", ".#.##.#.", "########", "#.####.#", "#.#..#.#", "...##..."]
                : ["...##...", "..####..", ".######.", "##.##.##", "########", "..#..#..", ".#.##.#.", "#.#..#.#"];
            float px = Math.Min(view.Width / 64, (view.Y1 - cy - r) / 10);
            if (px > .7f)
                for (int k = -2; k <= 2; k++)
                for (int y = 0; y < 8; y++)
                for (int x = 0; x < 8; x++)
                {
                    if (alien[y][x] != '#' || (x > 0 && alien[y][x - 1] == '#')) continue;
                    int run = 1;
                    while (x + run < 8 && alien[y][x + run] == '#') run++;
                    float left = _x + k * px * 12 + (x - 4) * px, high = view.Y1 - px * (1.4f + y);
                    pen.Fill(Box(left, high - px, left + run * px, high), d + .15f, Glow(1));
                }
            pen.Rib(view.Outline, 1.2f, q, q + 2.2f, Glow(.9f), closed: true);
        }

        /// <summary>The inner door of an airlock: clamps round a wheel, and a window over it.</summary>
        public void Airlock()
        {
            var c = new Vector2(_x, _y);
            float r = _r * .94f, front = q + 1.4f;
            pen.Slab(b.Cut(10, 10, 10, 10), 0, 1.6f, .8f, Quiet);
            // A warning band all round.
            for (int i = 0; i < 28; i++)
                pen.Fill(Sector(c, r * .9f, r, MathF.Tau * i / 28, MathF.Tau * (i + .5f) / 28, 2), 1.85f, i % 2 == 0 ? p.Inlay : Solid(.02f, .02f, .022f));
            pen.Rings(Circle(_x, _y, r * .89f, 32), [(0, 1.4f), (0, front - .8f), (1, front), (r * .09f, front), (r * .12f, front - 1.2f)], p.Body);
            pen.Fill(Circle(_x, _y, r * .78f, 28), front - 1.2f, Dim(p.Body, .82f));
            for (int i = 0; i < 6; i++)
            {
                float a = MathF.Tau * (i + .5f) / 6;
                pen.Slab(Ccw(Sector(c, r * .7f, r * .97f, a - .13f, a + .13f, 2)), front - 1.4f, front + 1.4f, .9f, p.Fitting);
                var bolt = c + Polar(a, r * .84f);
                pen.Stud(bolt.X, bolt.Y, r * .04f + .4f, front + 1.2f, front + 2.2f, p.Body, 6);
                // Ribs stiffen the leaf.
                Line(r * .03f + .5f, front - 1.3f, front - .2f, p.Body, c + Polar(a + MathF.PI / 6, r * .42f), c + Polar(a + MathF.PI / 6, r * .76f));
            }
            float w = r * .3f;
            pen.Shade(Circle(_x, _y, w, 20), c + new Vector2(-w * .3f, w * .4f), front - .6f, 3, v => Pane(Vector3.Lerp(Hue * .8f, Hue * .06f, MathF.Pow(Math.Clamp(Vector2.Distance(v, c + new Vector2(-w * .3f, w * .4f)) / (w * 1.4f), 0, 1), .7f))));
            pen.Rings(Circle(_x, _y, w * 1.32f, 24), [(0, front - 1.3f), (0, front + .6f), (.7f, front + 1.2f), (w * .2f, front + 1.2f), (w * .34f, front - .4f)], p.Fitting);
            for (int i = 0; i < 8; i++)
            {
                var at = c + Polar(MathF.Tau * i / 8, w * 1.2f);
                pen.Stud(at.X, at.Y, .9f, front + 1.1f, front + 1.8f, p.Body, 6);
            }
            // A lamp over the door and its name plate below.
            foreach (float s in new[] { -1f, 1f })
            {
                Vector2 lamp = new(_x + s * (b.Width * .5f - 8), b.Y1 - 8);
                if (Vector2.Distance(lamp, c) > r + 4) pen.Stud(lamp.X, lamp.Y, 3, 1.4f, 4, s < 0 ? Glow(1) : new(p.Accent / Math.Max(.01f, Peak(p.Accent)), Lit), 10);
            }
        }

        /// <summary>The lid of a reactor: square caps over the channels, a few of them lit.</summary>
        public void ReactorLid()
        {
            var c = new Vector2(_x, _y);
            float r = _r * .97f, front = q + .8f;
            pen.Slab(b.Outline, 0, 1.4f, .8f, Quiet);
            pen.Fill(Circle(_x, _y, r * .86f, 32), 1.6f, Pane(Hue * .22f));
            const int half = 7;
            float cell = r * .84f / (half + .3f);
            var rng = new DecorRng(seed);
            for (int i = -half; i <= half; i++)
            for (int j = -half; j <= half; j++)
            {
                if (i * i + j * j > half * half + 2) continue;
                // The plan has the symmetry of a core.
                int u = Math.Max(Math.Abs(i), Math.Abs(j)), v = Math.Min(Math.Abs(i), Math.Abs(j)), kind = (u * 5 + v * 3 + u * v) % 7;
                var at = c + new Vector2(i, j) * cell;
                float g = cell * .43f, tall = kind == 0 ? front + 1.2f : kind == 3 ? front - 1 : front;
                var paint = kind switch { 0 => p.Inlay, 3 => Glow(rng.Range(.45f, 1)), 5 => p.Fitting, _ => Dim(p.Body, .85f + .1f * (kind % 2)) };
                pen.Slab(Box(at.X - g, at.Y - g, at.X + g, at.Y + g), 1.5f, tall, .5f, paint);
            }
            pen.Rings(Circle(_x, _y, r, 36), [(0, 1.2f), (0, front), (1, front + 1), (r * .085f, front + 1), (r * .11f, front - .4f), (r * .13f, 1.4f)], p.Body);
            for (int i = 0; i < 18; i++)
            {
                var at = c + Polar(MathF.Tau * i / 18, r * .955f);
                pen.Stud(at.X, at.Y, r * .024f + .5f, front + .9f, front + 1.9f, p.Fitting, 6);
            }
            // Trefoils in the corners.
            foreach (float s in new[] { -1f, 1f })
            foreach (float t in new[] { -1f, 1f })
            {
                float k = Math.Min(9, r * .13f);
                var at = c + new Vector2(s * (b.Width * .5f - k - 2), t * (b.Height * .5f - k - 2));
                if (Vector2.Distance(at, c) < r + k) continue;
                pen.Slab(Circle(at.X, at.Y, k, 16), 1.3f, 2, .3f, p.Inlay);
                for (int i = 0; i < 3; i++) pen.Fill(Sector(at, k * .28f, k * .84f, MathF.PI * (.5f + i * 2 / 3f) - .5f, MathF.PI * (.5f + i * 2 / 3f) + .5f, 3), 2.15f, Solid(.015f, .015f, .016f));
                pen.Fill(Circle(at.X, at.Y, k * .17f, 8), 2.15f, Solid(.015f, .015f, .016f));
            }
        }

        /// <summary>Round windows in a riveted hull, with the sea outside.</summary>
        public void Portholes()
        {
            pen.Slab(b.Outline, 0, 1.6f, .7f, Quiet);
            pen.Rivets(b.Inset(4), 13, 1.6f, 1.1f, p.Body, 6);
            var c = new Vector2(_x, _y);
            float big = Math.Min(b.Height * .5f - 9, b.Width * .5f - 9);
            Window(c, big);
            float rest = b.Width * .5f - big - 12, small = Math.Min(rest * .5f, big * .5f);
            if (small < 11) return;
            foreach (float s in new[] { -1f, 1f })
            {
                float x = _x + s * (b.Width * .5f - 8 - small);
                Window(new(x, _y), small);
                pen.Rivets(new(x - s * (small + 5), b.Y0 + 5, x - s * (small + 5), b.Y1 - 5), 13, 1.6f, 1.1f, p.Body, 6);
            }

            void Window(Vector2 o, float r)
            {
                float glass = r * .74f, front = q + 1.6f, line = o.Y - glass * .12f;
                Vector3 sky = Vector3.Lerp(new(.42f, .60f, .74f), Hue, .25f), sea = Vector3.Lerp(new(.012f, .085f, .12f), p.Dado, .15f);
                Vector2[] round = Circle(o.X, o.Y, glass, 24);
                pen.Shade(Clip(round, Box(o.X - r, line, o.X + r, o.Y + r)), new(o.X + glass * .3f, line + 1), 1.9f, 3, v => Pane(Vector3.Lerp(new(.95f, .78f, .55f), sky * .72f, MathF.Pow(Math.Clamp((v.Y - line) / glass, 0, 1), .45f))));
                pen.Fill(Clip(round, Box(o.X - r, o.Y - r, o.X + r, line)), 1.9f, Pane(sea));
                // Swell in the near water, and the light on it.
                for (int i = 0; i < 5; i++)
                {
                    float y = line - glass * (.08f + i * .15f), w = MathF.Sqrt(Math.Max(0, glass * glass - (y - o.Y) * (y - o.Y))) * .92f, x = o.X + glass * .3f;
                    pen.Fill(Clip([new(x - w * .22f, y), new(x, y - .7f - i * .16f), new(x + w * .22f, y), new(x, y + .5f)], round), 2.05f, Pane(new Vector3(.9f, .78f, .6f) * (.8f - i * .1f)));
                    if (i > 0) pen.Fill([new(o.X - w, y), new(o.X - w * .3f, y - .5f), new(o.X - w * .1f, y), new(o.X - w * .3f, y + .5f)], 2.05f, Pane(sea * 2.2f));
                }
                pen.Rings(Circle(o.X, o.Y, r, 32), [(0, 1.4f), (0, front - .6f), (.9f, front), (r * .11f, front), (r * .13f, front - 1), (r * .2f, front - 1), (r * .22f, front - .2f), (r * .25f, front - .4f), (r * .28f, 1.7f)], p.Fitting);
                int dogs = r > 26 ? 8 : 6;
                for (int i = 0; i < dogs; i++)
                {
                    float a = MathF.Tau * (i + .5f) / dogs;
                    pen.Slab(Ccw(Sector(o, r * .8f, r * 1.03f, a - .1f, a + .1f, 1)), front - 1.2f, front + 1.2f, .6f, Dim(p.Fitting, 1.15f));
                }
                pen.Slab(Box(o.X - r * 1.06f - 3, o.Y - r * .2f, o.X - r * .92f, o.Y + r * .2f), 1.4f, front + .6f, .8f, p.Fitting);
            }
        }

        /// <summary>The planets on their rings about a lit sun, with the signs of the year round the edge.</summary>
        public void Orrery()
        {
            var c = new Vector2(_x, _y);
            float r = _r * .97f;
            var night = Vector3.Lerp(new(.010f, .016f, .045f), p.Dado, .25f);
            pen.Shade(b.Outline, c, .5f, 3, v => Solid(Vector3.Lerp(night * 2.4f, night, Math.Clamp(Vector2.Distance(v, c) / r, 0, 1))));
            pen.Frame(b.Outline, _rim, 0, q + 1, p.Body);
            var rng = new DecorRng(seed);
            // Constellations in the corners.
            foreach (float s in new[] { -1f, 1f })
            foreach (float t in new[] { -1f, 1f })
            {
                Vector2 last = default;
                for (int i = 0; i < 4; i++)
                {
                    var at = c + new Vector2(s * (b.Width * .5f - _rim - 4 - rng.Range(0, r * .3f)), t * (b.Height * .5f - _rim - 4 - rng.Range(0, r * .3f)));
                    if (Vector2.Distance(at, c) < r * 1.03f) continue;
                    pen.Fill(Star(at, rng.Range(1.3f, 2.3f), .6f, 4), 1, Glow(1));
                    if (last != default && Vector2.Distance(at, last) > 4) Line(.3f, .6f, .9f, p.Fitting, last, at);
                    last = at;
                }
            }
            pen.Rings(Circle(_x, _y, r, 40), [(0, .4f), (0, q), (.8f, q + .8f), (r * .1f, q + .8f), (r * .12f, q)], p.Fitting);
            for (int i = 0; i < 12; i++)
            {
                float a = MathF.Tau * (i + .5f) / 12;
                Line(.5f, q + .7f, q + 1.3f, p.Body, c + Polar(a, r * .895f), c + Polar(a, r * .995f));
                Rune(i + 2, c + Polar(MathF.Tau * i / 12, r * .945f), MathF.Tau * i / 12 - MathF.PI * .5f, r * .036f, q + .8f, false);
            }
            Vector3[] worlds = [new(.42f, .26f, .16f), new(.62f, .42f, .22f), new(.05f, .20f, .38f), new(.46f, .11f, .05f), new(.55f, .38f, .26f)];
            for (int i = 0; i < 5; i++)
            {
                float orbit = r * (.24f + i * .14f), a = rng.Range(0, MathF.Tau), size = r * (i == 4 ? .072f : .034f + (i * 3 % 4) * .008f), d = 1.6f + (5 - i) * .5f;
                pen.Rib(Circle(_x, _y, orbit, 24 + i * 4), .55f, .6f, d, p.Fitting, closed: true);
                var at = c + Polar(a, orbit);
                Line(.7f, 1, d + .3f, Dim(p.Fitting, .8f), c + Polar(a, r * .1f), at);
                pen.Mound(Circle(at.X, at.Y, size, 12), .8f, d + size * .8f, Solid(worlds[i]));
                if (i == 4) pen.Rib([.. Circle(0, 0, 1, 18).Select(v => at + new Vector2(v.X * size * 1.75f, v.X * size * .55f + v.Y * size * .5f))], .5f, d, d + 1.6f, Dim(p.Fitting, 1.2f), closed: true);
            }
            for (int i = 0; i < 12; i++) Spike(c + Polar(MathF.Tau * i / 12, r * .08f), c + Polar(MathF.Tau * i / 12, r * (i % 2 == 0 ? .19f : .155f)), r * .02f + .3f, 1, q, Dim(p.Fitting, 1.2f));
            pen.Shade(Circle(_x, _y, r * .115f, 16), c, q, 2, v => Glow(1), t => q + (1 - t * t) * r * .05f);
        }

        // ---- Things that grew -----------------------------------------------------------------------

        // A closed line about a centre that wanders by a share of its size.
        private Vector2[] Blob(Vector2 c, float hw, float hh, float wander, int n, float w0, float w1)
        {
            var path = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                float a = MathF.Tau * i / n, x = MathF.Cos(a), y = MathF.Sin(a);
                float s = 1 - wander + wander * (.5f * MathF.Sin(a * 3 + w0) + .3f * MathF.Sin(a * 5 + w1) + .2f * MathF.Sin(a * 9 + w0 * 2));
                path[i] = c + new Vector2(MathF.CopySign(MathF.Pow(Math.Abs(x), .85f), x) * hw, MathF.CopySign(MathF.Pow(Math.Abs(y), .85f), y) * hh) * s;
            }
            return path;
        }

        /// <summary>A stone broken open: bands of agate about a hollow full of crystals.</summary>
        public void Geode()
        {
            var rng = new DecorRng(seed);
            var c = new Vector2(_x, _y);
            float hw = b.Width * .5f - 1, hh = b.Height * .5f - 1, w0 = rng.Range(0, 6), w1 = rng.Range(0, 6);
            var skin = Blob(c, hw, hh, .07f, 36, w0, w1);
            Vector2[] In(float s) => Array.ConvertAll(skin, v => c + (v - c) * s);
            var gem = Vector3.Lerp(Hue, p.Accent / Math.Max(.01f, Peak(p.Accent)), .92f);
            (float S, float D, Vector4 Color)[] bands =
            [
                (1, 0, p.Body), (.985f, q + 1.8f, p.Body), (.9f, q + 2.4f, Solid(p.Frame * .5f)), (.86f, q + 1.6f, Pale), (.82f, q + 1.4f, Solid(gem * .25f)), (.79f, q + 1.2f, Pale),
                (.74f, q + 1, Solid(gem * .12f)), (.7f, q + .6f, Solid(Vector3.Lerp(gem, Vector3.One, .5f) * .7f)), (.64f, .9f, Solid(gem * .1f)),
            ];
            for (int k = 1; k < bands.Length; k++)
            {
                Vector2[] a = In(bands[k - 1].S), e = In(bands[k].S);
                for (int i = 0; i < a.Length; i++)
                {
                    int j = (i + 1) % a.Length;
                    pen.Sheet(bands[k - 1].Color with { W = Stone }, new(a[i], bands[k - 1].D), new(a[j], bands[k - 1].D), new(e[j], bands[k].D), new(e[i], bands[k].D));
                }
            }
            pen.Shade(In(.645f), c, .9f, 3, v => Pane(Vector3.Lerp(gem * .85f, gem * gem * .05f, MathF.Pow(Math.Clamp(((v - c) / new Vector2(hw, hh)).Length() / .64f, 0, 1), .6f))));
            // Crystals lean in from the wall of the hollow. Each has a lit and a dark side.
            for (int ring = 0; ring < 3; ring++)
            {
                int n = 15 - ring * 4;
                for (int i = 0; i < n; i++)
                {
                    float a = MathF.Tau * (i + rng.Range(-.3f, .3f) + ring * .5f) / n, s = .66f - ring * .16f;
                    Vector2 root = c + Polar(a, 1) * new Vector2(hw, hh) * s, d = Vector2.Normalize(c - root + Polar(rng.Range(0, 6), Math.Min(hw, hh) * .16f)), n0 = new(-d.Y, d.X);
                    float len = Math.Min(hw, hh) * rng.Range(.16f, .3f), half = len * rng.Range(.15f, .24f), tip = q * (.9f + ring * .5f) + rng.Range(.5f, 2);
                    Vector3 At(Vector2 v, float z) => new(v.X, v.Y, z);
                    var near = Pane(Vector3.Lerp(gem, Vector3.One, rng.Range(.04f, .4f)) * rng.Range(.5f, .95f));
                    var far = Pane(gem * rng.Range(.12f, .3f));
                    Vector2 neck = root + d * len * .66f, end = root + d * len;
                    pen.Sheet(near, At(root + n0 * half, 1), At(root, 1 + half), At(neck, tip), At(neck + n0 * half * .8f, tip - half));
                    pen.Sheet(far, At(root, 1 + half), At(root - n0 * half, 1), At(neck - n0 * half * .8f, tip - half), At(neck, tip));
                    pen.Sheet(near, At(neck + n0 * half * .8f, tip - half), At(neck, tip), At(end, tip - half * .6f), At(end, tip - half * .6f));
                    pen.Sheet(far, At(neck, tip), At(neck - n0 * half * .8f, tip - half), At(end, tip - half * .6f), At(end, tip - half * .6f));
                }
            }
        }

        /// <summary>A fan of coral before lit water, with bubbles that rise beside it.</summary>
        public void CoralFan()
        {
            var rng = new DecorRng(seed);
            var c = new Vector2(_x, _y);
            float hw = b.Width * .5f - 1, hh = b.Height * .5f - 1;
            var lip = Blob(c, hw, hh, .06f, 30, rng.Range(0, 6), rng.Range(0, 6));
            var water = Vector3.Lerp(Hue, new(.04f, .55f, .62f), .5f);
            pen.Shade(lip, new(_x, _y + hh * .55f), .5f, 4, v => Pane(Vector3.Lerp(water * water * .05f, water * .6f, MathF.Pow(Math.Clamp((v.Y - b.Y0) / b.Height, 0, 1), 1.6f))));
            bool Inside(Vector2 v) => ((v - c) / new Vector2(hw * .86f, hh * .86f)).LengthSquared() < 1;
            void Branch(Vector2 from, float a, float len, float half, int depth, Vector4 color, float d)
            {
                var to = from + Polar(a, len);
                if (!Inside(to)) { to = from + Polar(a, len * .45f); if (!Inside(to)) return; depth = 0; }
                Line(half, d - 1.4f, d + half * .7f, color, from, to);
                if (depth <= 0) { pen.Stud(to.X, to.Y, half * 1.25f, d - 1, d + half * .9f, Dim(color, 1.35f), 6); return; }
                int n = depth > 2 && rng.NextFloat() < .55f ? 3 : 2;
                for (int i = 0; i < n; i++) Branch(to, a + (i - (n - 1) * .5f) * rng.Range(.5f, .78f) + rng.Range(-.1f, .1f), len * rng.Range(.72f, .86f), half * .76f, depth - 1, color, d + .12f);
            }
            float foot = b.Y0 + b.Height * .1f, unit = Math.Min(hw * 1.1f, hh) * .4f;
            Branch(new(_x - hw * .4f, foot), 1.85f, unit * .72f, unit * .06f, 4, Dim(p.Fitting, 1.1f), 2.4f);
            Branch(new(_x + hw * .42f, foot), 1.25f, unit * .7f, unit * .06f, 4, Pale, 2.9f);
            Branch(new(_x + hw * .04f, foot), 1.6f, unit, unit * .085f, 5, p.Inlay, 3.8f);
            for (int i = 0; i < 9; i++)
            {
                var at = c + new Vector2(rng.Range(-.75f, .75f) * hw, rng.Range(-.2f, .8f) * hh);
                if (Inside(at)) pen.Rib(Circle(at.X, at.Y, rng.Range(1, 2.6f), 8), .35f, 2, 2.8f, Pane(Vector3.Lerp(water, Vector3.One, .5f)), closed: true);
            }
            // Rock and small sponges close the foot.
            for (int i = 0; i < 9; i++)
            {
                float x = _x + hw * (-.8f + i * .2f), r = b.Height * rng.Range(.055f, .1f), y = b.Y0 + b.Height * (.06f + .1f * MathF.Pow((x - _x) / hw, 2));
                pen.Mound(Circle(x, y + r * .4f, r, 8), .8f, q + rng.Range(.5f, 2.5f), i % 3 == 1 ? Dim(p.Inlay, .6f) : p.Body);
            }
            pen.Rib(lip, _rim * .9f, 0, q + 2.2f, p.Body, closed: true);
            for (int i = 0; i < lip.Length; i += 3) pen.Mound(Circle(lip[i].X, lip[i].Y, _rim * rng.Range(.5f, .95f), 7), q * .6f, q + 2.8f, p.Body);
        }

        /// <summary>A stand of mushrooms that light the hollow they grow in.</summary>
        public void Mushrooms()
        {
            var rng = new DecorRng(seed);
            var c = new Vector2(_x, _y);
            float hw = b.Width * .5f - 1, hh = b.Height * .5f - 1;
            var lip = Blob(c, hw, hh, .08f, 30, rng.Range(0, 6), rng.Range(0, 6));
            var heart = new Vector2(_x, b.Y0 + b.Height * .42f);
            pen.Shade(lip, heart, .5f, 4, v => Pane(Vector3.Lerp(Hue * .3f, Hue * Hue * .012f, MathF.Pow(Math.Clamp(((v - heart) / new Vector2(hw, hh)).Length(), 0, 1), .6f))));
            float unit = Math.Min(hw, hh);
            (float X, float H, float R)[] stand = [(-.55f, .52f, .3f), (.58f, .62f, .32f), (-.16f, 1.22f, .5f), (.24f, .8f, .36f), (-.36f, .3f, .2f), (.42f, .26f, .18f), (.04f, .36f, .22f)];
            for (int i = 0; i < stand.Length; i++)
            {
                var (sx, sh, sr) = stand[i];
                float x = _x + sx * hw * rng.Range(.9f, 1.05f), foot = b.Y0 + b.Height * .08f, tall = sh * unit * rng.Range(.9f, 1.1f), r = sr * unit, d = 1.2f + i * .55f, lean = rng.Range(-.12f, .12f) * tall;
                var stem = new Vector2[5];
                for (int k = 0; k < stem.Length; k++) { float t = k / 4f; stem[k] = new(x + lean * t * t, foot + tall * t); }
                Line(r * .15f, d - .6f, d + r * .1f + .6f, Pale, stem);
                var top = stem[^1];
                // Light falls from the gills under each cap.
                var gills = new Vector2[13];
                for (int k = 0; k < gills.Length; k++) { float a = MathF.Tau * k / gills.Length; gills[k] = top + new Vector2(MathF.Cos(a) * r * .93f, MathF.Sin(a) * r * .2f); }
                pen.Slab(gills, d - .4f, d + 1.4f, .3f, Glow(.95f));
                var cap = new List<Vector2>();
                for (int k = 0; k <= 10; k++) { float a = MathF.PI * k / 10; cap.Add(top + new Vector2(MathF.Cos(a) * r, r * .02f + MathF.Sin(a) * r * .74f)); }
                for (int k = 1; k < 5; k++) { float t = k / 5f; cap.Add(top + new Vector2(-r + 2 * r * t, r * .02f - MathF.Sin(t * MathF.PI) * r * .1f)); }
                var paint = i % 3 == 1 ? Dim(p.Fitting, 1.05f) : p.Inlay;
                pen.Mound([.. cap], d, d + 1.6f + r * .3f, paint);
                for (int k = 0; k < 5; k++)
                {
                    var spot = top + new Vector2((k - 2) * r * .3f, r * (.3f + .24f * (k % 2)));
                    float high = d + 1.8f + r * .3f * (1 - MathF.Pow((spot.X - top.X) / r, 2));
                    pen.Stud(spot.X, spot.Y, r * (.06f + .025f * (k % 3)), high - 1.6f, high + .3f, Pale, 6);
                }
            }
            for (int i = 0; i < 10; i++)
            {
                float x = _x + hw * (-.86f + i * .19f), r = b.Height * rng.Range(.04f, .08f);
                pen.Mound(Circle(x, b.Y0 + b.Height * (.05f + .12f * MathF.Pow((x - _x) / hw, 2)) + r * .3f, r, 8), .8f, q + rng.Range(1, 3), p.Body);
            }
            for (int i = 0; i < 12; i++)
            {
                // Spores drift up.
                var at = heart + new Vector2(rng.Range(-.7f, .7f) * hw, rng.Range(0, .9f) * hh);
                if (((at - c) / new Vector2(hw * .82f, hh * .82f)).LengthSquared() < 1) pen.Fill(Circle(at.X, at.Y, rng.Range(.5f, 1.1f), 6), .9f, Glow(1));
            }
            pen.Rib(lip, _rim * .9f, 0, q + 2.4f, p.Body, closed: true);
            for (int i = 0; i < lip.Length; i += 2) pen.Mound(Circle(lip[i].X, lip[i].Y, _rim * rng.Range(.45f, .9f), 7), q * .6f, q + 3, p.Body);
        }
    }
}
