using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    /// <summary>The light fittings that belong on an upright surface.</summary>
    internal static bool IsWallLamp(string profile) => profile is "torch_sconce" or "steampunk_lantern" or "wall_lamp_tech" or "neon_strip"
        or "glow_rune" or "bio_pod_lamp";

    /// <summary>
    /// A wall lamp of the theme. The origin lies on the wall at the height of the light. A fitting on a pier is slim, and
    /// one in the middle of a panel has a mount behind it that gives it enough weight for its place.
    /// </summary>
    internal static DecorMeshData GenerateWallLamp(string profile, string theme, Vector3 origin, Vector3 normal, float scale, bool panel,
        string materialName = "", DecorColorGrade? colorGrade = null, int seed = 0)
    {
        var mesh = new DecorMeshData { MaterialName = materialName, ColorGrade = colorGrade ?? DecorColorGrade.Identity };
        if (!float.IsFinite(scale) || scale <= 0) return mesh;
        OrthonormalizePropBasis(normal, Vector3.UnitZ, out var x, out var f, out var u);
        BuildWallLamp(mesh, profile, theme, origin, x, f, u, Math.Clamp(scale, .1f, 8), panel, seed);
        mesh.RecalculateBounds();
        return mesh;
    }

    private static void BuildWallLamp(DecorMeshData mesh, string profile, string theme, Vector3 o, Vector3 x, Vector3 f, Vector3 u, float s, bool panel, int seed)
    {
        var l = new LampBuilder(mesh, o, x, f, -u, s);
        switch (profile)
        {
            case "torch_sconce" when theme is "jungle_ruin" or "sun_temple": l.WallBowl(theme, panel); break;
            case "torch_sconce" when theme == "frozen_keep": l.WallCrystal(theme, panel); break;
            case "torch_sconce": l.Torch(panel); break;
            case "steampunk_lantern" when theme is "dojo" or "silk_lantern": l.Andon(panel); break;
            case "steampunk_lantern": l.SwanNeck(theme, panel); break;
            case "wall_lamp_tech" when theme is "deco_tower" or "chandelier" or "sputnik": l.Fan(panel); break;
            case "wall_lamp_tech" when theme is "foundry" or "undercity": l.Bulkhead(theme, panel); break;
            case "wall_lamp_tech": l.LightBar(theme, panel); break;
            case "neon_strip": l.Tubes(theme, panel); break;
            case "glow_rune" when theme == "frozen_keep": l.WallCrystal(theme, panel); break;
            case "glow_rune" when theme is "salt_palace" or "sun_temple": l.SunDisc(theme, panel); break;
            case "glow_rune" when theme == "infernal": l.FireSlit(panel); break;
            case "glow_rune": l.Stave(panel, seed); break;
            default: l.PodCluster(theme, panel); break;
        }
    }

    private sealed partial class LampBuilder
    {
        // Heights on a wall count upwards. The third axis points into the room.
        private Vector3 W(float along, float outward, float up) => P(along, outward, -up);

        private void Slab(float x0, float x1, float y0, float y1, float z0, float z1, Vector4 colour)
            => AddBox(mesh, o, x, y, -down, x0 * s, x1 * s, y0 * s, y1 * s, z0 * s, z1 * s, Uv, colour);

        /// <summary>A flat plate cut to an outline.</summary>
        private void Plate(float y0, float y1, Vector4 colour, params Vector2[] outline)
        {
            for (int i = 0; i < outline.Length; i++) outline[i] *= s;
            AddExtruded2DPolygon(mesh, o, x, -down, y, outline, y0 * s, y1 * s, Uv, colour, capBack: false);
        }

        /// <summary>The same plate mirrored about the upright axis, given from the bottom up along its right side.</summary>
        private void Shield(float y0, float y1, Vector4 colour, params Vector2[] side)
        {
            var outline = new List<Vector2>(side);
            for (int i = side.Length - 1; i >= 0; i--) if (side[i].X > .01f) outline.Add(new(-side[i].X, side[i].Y));
            Plate(y0, y1, colour, [.. outline]);
        }

        /// <summary>A disc or a dome that faces the room, as distance from the wall and radius.</summary>
        private void Facing(float px, float pz, int sides, Vector4 colour, bool smooth, params Vector2[] profile)
        {
            var at = W(px, 0, pz);
            for (int i = 0; i + 1 < profile.Length; i++)
            {
                float h = profile[i + 1].X - profile[i].X;
                if (h > .01f) AddPrism(mesh, at + y * (profile[i].X * s), x, -down, y, profile[i].Y * s, profile[i + 1].Y * s, h * s, sides, Uv, colour, smooth,
                    capBottom: false, capTop: i + 2 == profile.Length || profile[i + 2].X == profile[i + 1].X);
            }
        }

        private void Studs(float r, Vector4 colour, params Vector2[] at)
        {
            foreach (var p in at) Facing(p.X, p.Y, 6, colour, false, new(0, r), new(r * .5f, r), new(r, r * .5f));
        }

        private void Arm(Vector4 colour, float r, int sides, params Vector3[] points)
        {
            for (int i = 0; i + 1 < points.Length; i++) Rod(W(points[i].X, points[i].Y, points[i].Z), W(points[i + 1].X, points[i + 1].Y, points[i + 1].Z), r, colour, sides);
        }

        private void Flame(float px, float py, float pz, float r, float h)
            => Turned(W(px, py, pz), 7, LampGlass, true, new(-h, .12f), new(-h * .72f, r * .34f), new(-h * .42f, r * .82f), new(-h * .18f, r), new(0, r * .62f));

        // An iron fire basket on a strap.
        public void Torch(bool panel)
        {
            if (panel)
            {
                Shield(0, 1.4f, Iron, new(0, -31), new(5, -25), new(9.5f, -23), new(9.5f, 17), new(5, 21), new(0, 30));
                Shield(1.4f, 2.1f, Edge, new(0, -26), new(3.4f, -21.5f), new(6.8f, -20), new(6.8f, 14), new(3.4f, 17), new(0, 24));
                Studs(1.1f, Edge, new(-8.1f, -20), new(8.1f, -20), new(-8.1f, 14), new(8.1f, 14));
            }
            else
            {
                Shield(0, 1.5f, Iron, new(0, -24), new(3.6f, -19), new(3.6f, 11), new(0, 17));
                Studs(1, Edge, new(0, -17), new(0, 9));
            }
            Arm(Iron, 1.1f, 6, new(0, 1, -14), new(0, 5.5f, -13), new(0, 9.4f, -10.4f), new(0, 10.8f, -6));
            Arm(Iron, .8f, 4, new(0, 1, -2), new(0, 5.4f, -1.2f));
            var at = W(0, 10.8f, 0);
            Turned(at, 8, Iron, false, new(-1.4f, 5.8f), new(-1.4f, 6.4f), new(.4f, 6.4f), new(.4f, 5.3f), new(4, 3.9f), new(6.6f, 1.4f), new(9.4f, .3f));
            for (int i = 0; i < 8; i++)
            {
                var (px, py) = Turn(i, 8, 1, .5f);
                Rod(W(px * 5.7f, 10.8f + py * 5.7f, 1), W(px * 6.6f, 10.8f + py * 6.6f, 7), .45f, Iron, 3);
                Rod(W(px * 6.6f, 10.8f + py * 6.6f, 7), W(px * 6, 10.8f + py * 6, 10.4f), .4f, Iron, 3);
            }
            Band(10.8f, 5.6f, 6.4f, .9f, 5.9f, 8, Iron);
            Flame(0, 10.8f, .8f, 4.1f, 18);
            Flame(-2.4f, 11.8f, .8f, 2.6f, 11.5f);
            Flame(2.5f, 10.2f, .8f, 2.5f, 13);
        }

        /// <summary>A ring round an upright axis in front of the wall.</summary>
        private void Band(float outward, float inner, float outer, float h, float up, int sides, Vector4 colour)
        {
            for (int i = 0; i < sides; i++)
            {
                var (ax, ay) = Turn(i, sides, 1);
                var (bx, by) = Turn(i + 1, sides, 1);
                Vector3 Q(float px, float py, float r, float z) => W(px * r, outward + py * r, z);
                var mid = X(ax + bx, ay + by);
                AddFlatQuad(mesh, Q(ax, ay, outer, up), Q(bx, by, outer, up), Q(bx, by, outer, up + h), Q(ax, ay, outer, up + h), mid, new(0, 0), new(.1f, 0), new(.1f, .05f), new(0, .05f), colour);
                AddFlatQuad(mesh, Q(ax, ay, inner, up), Q(bx, by, inner, up), Q(bx, by, inner, up + h), Q(ax, ay, inner, up + h), -mid, new(0, 0), new(.1f, 0), new(.1f, .05f), new(0, .05f), colour);
                foreach (int k in new[] { 0, 1 })
                    AddFlatQuad(mesh, Q(ax, ay, inner, up + k * h), Q(bx, by, inner, up + k * h), Q(bx, by, outer, up + k * h), Q(ax, ay, outer, up + k * h), down * (1 - k * 2),
                        new(0, 0), new(.1f, 0), new(.1f, .05f), new(0, .05f), colour);
            }
        }

        // Burning oil in a bowl on a stepped stone bracket.
        public void WallBowl(string theme, bool panel)
        {
            var metal = theme == "jungle_ruin" ? new Vector4(.30f, .20f, .085f, 1) : Gilt * new Vector4(.82f, .82f, .82f, 1);
            var stone = theme == "jungle_ruin" ? new Vector4(.235f, .24f, .17f, .75f) : new Vector4(.55f, .42f, .27f, .75f);
            if (panel)
            {
                Shield(0, 1.6f, stone, new(4, -30), new(10, -24), new(10, -14), new(14, -14), new(14, 18), new(9, 18), new(9, 24), new(4, 24), new(4, 29));
                Shield(1.6f, 2.4f, metal, new(6, -12), new(10.5f, -12), new(10.5f, 14.5f), new(6, 14.5f));
            }
            else Shield(0, 1.4f, stone, new(2.6f, -20), new(5, -15), new(5, 9), new(2.6f, 9), new(2.6f, 14));
            float r = 8.4f, out0 = 9.6f;
            for (int i = 0; i < 3; i++) Slab(-4.2f + i * .9f, 4.2f - i * .9f, 1, 8.2f - i * 2.2f, -7.4f - i * 3, -4.4f - i * 3, stone);
            var at = W(0, out0, 0);
            Turned(at, 12, metal, true, new(-.6f, r), new(-.6f, r + .7f), new(.9f, r + .7f), new(.9f, r - .3f), new(3.4f, r * .86f), new(5.6f, r * .55f), new(6.8f, .4f));
            Turned(at, 12, LampPanel, true, new(-.8f, r * .7f), new(-.2f, r - .2f));
            Flame(0, out0, .6f, 4.6f, 16.5f);
            Flame(-3.6f, out0 + .8f, .5f, 2.7f, 10.6f);
            Flame(3.4f, out0 + .3f, .5f, 2.9f, 12);
        }

        // Splinters of crystal grown from a boss.
        public void WallCrystal(string theme, bool panel)
        {
            var frost = new Vector4(.43f, .56f, .64f, .75f);
            if (panel) Shield(0, 1.5f, frost, new(0, -30), new(7, -22), new(11, -9), new(11, 12), new(6.4f, 24), new(0, 33));
            Facing(0, -5, 6, frost, false, new(0, panel ? 8.6f : 5.4f), new(2.6f, panel ? 7 : 4.6f), new(4.4f, 2.8f));
            foreach (var (lean, up, size, length) in new[] { (0f, 1f, 3f, 26f), (-.52f, .85f, 2.3f, 17f), (.58f, .8f, 2.2f, 15f), (-.34f, -.9f, 1.9f, 12f), (.36f, -.94f, 1.7f, 9.4f) })
            {
                var axis = Vector3.Normalize(x * lean - down * up + y * .30f);
                var side = Vector3.Normalize(Vector3.Cross(axis, y));
                var front = Vector3.Cross(axis, side);
                var root = W(lean * 2, 3.2f, -5 + up * 2);
                AddPrism(mesh, root, side, front, axis, size * .62f * s, size * s, length * .34f * s, 6, Uv, LampGlass, false, false, false);
                AddPrism(mesh, root + axis * (length * .34f * s), side, front, axis, size * s, .1f * s, length * .66f * s, 6, Uv, LampGlass, false, false, false);
            }
            Band(3.4f, 3.4f, 4.4f, 1.6f, -4.6f, 6, Steel);
        }

        // A paper lantern in a timber frame under a small roof.
        public void Andon(bool panel)
        {
            float w = panel ? 9.4f : 6.2f, h = panel ? 17 : 14, y0 = 3, y1 = y0 + (panel ? 10 : 9), t = .75f;
            Slab(-2.2f, 2.2f, 0, 1.6f, -h - 6, h + 9, Timber);
            Slab(-w * .5f, w * .5f, 1, y0 + 1, h - 1, h + 1.6f, Timber);
            Slab(-w * .5f, w * .5f, 1, y0 + 1, -h - 1.8f, -h + .4f, Timber);
            Slab(-w + t, w - t, y0 + t, y1 - t, -h + 1, h - 1, LampGlass);
            foreach (int a in new[] { -1, 1 })
            {
                foreach (float b in new[] { y0, y1 - t * 2 }) Slab(a * w, a * (w - t * 2), b, b + t * 2, -h, h, Timber);
                Slab(a * (w - .1f), a * (w - t - .1f), y0, y1, -h * .36f - .4f, -h * .36f + .4f, Timber);
            }
            Slab(-w - .9f, w + .9f, y0 - .9f, y1 + .9f, -h - 1.6f, -h, Timber);
            Slab(-w - .9f, w + .9f, y0 - .9f, y1 + .9f, h, h + 1.4f, Timber);
            foreach (float z in new[] { -h * .36f, h * .52f }) Slab(-w + t, w - t, y1 - t - .1f, y1 - .1f, z - .4f, z + .4f, Timber);
            Slab(-.4f, .4f, y1 - t - .1f, y1 - .2f, -h, h, Timber);
            // The roof slopes to the front.
            Vector2[] roof = [new(y0 - 2.6f, h + 1.4f), new(y1 + 3.4f, h + 1.4f), new(y1 + 3.4f, h + 2.3f), new(y0 - 2.6f, h + 5.8f)];
            for (int i = 0; i < roof.Length; i++) roof[i] *= s;
            AddExtruded2DPolygon(mesh, o, y, -down, x, roof, (-w - 2.8f) * s, (w + 2.8f) * s, Uv, Timber);
        }

        // A caged globe at the end of a bent pipe.
        public void SwanNeck(string theme, bool panel)
        {
            var brass = theme == "tideglass" ? new Vector4(.13f, .33f, .30f, 1) : new Vector4(.56f, .335f, .12f, 1);
            float r = panel ? 6.6f : 5.4f;
            if (panel)
            {
                Facing(0, 0, 20, brass * new Vector4(.6f, .6f, .6f, 1), false, new(0, 17), new(1.2f, 17), new(1.2f, 15.6f), new(1.9f, 15));
                Facing(0, 0, 20, brass, true, new(1.9f, 12), new(2.6f, 12), new(4.4f, 8), new(4.9f, .4f));
                Studs(1, brass, new(-14.6f, 0), new(14.6f, 0), new(0, 14.6f), new(0, -14.6f));
            }
            Shield(0, 1.3f, brass, new(2.2f, -20), new(3.4f, -18), new(3.4f, 6), new(2.2f, 8));
            Facing(0, -12, 10, brass, false, new(1, 3.4f), new(2.6f, 3.4f), new(3.6f, 2));
            // Up from the plate and over.
            var path = new Vector3[9];
            for (int i = 0; i < path.Length; i++)
            {
                float t = MathF.PI * (i / 8f);
                path[i] = new(0, 7.4f - 4.4f * MathF.Cos(t) + (i > 4 ? (i - 4) * .1f : 0), 12 + 5.6f * MathF.Sin(t));
            }
            Arm(brass, 1.05f, 6, new(0, 2, -12), new(0, 3, -9), path[0]);
            Arm(brass, 1.05f, 6, path);
            Globe(W(0, path[^1].Y, path[^1].Z), r, brass);
            Band(3, .9f, 2, 1.8f, 1, 8, brass);
        }

        // Fluted glass between gilded bands, stepped like a crown.
        public void Fan(bool panel)
        {
            float h = panel ? 26 : 19;
            int n = panel ? 3 : 2;
            float w = panel ? 5 : 3.6f;
            for (int i = -n; i <= n; i++)
            {
                float top = h - Math.Abs(i) * h * (panel ? .30f : .36f), px = i * w, depth = 5.2f - Math.Abs(i) * (panel ? 1.1f : 1.4f);
                Turned(W(px, 1, 0), 8, LampGlass, true, new(-top, w * .40f), new(-top + 1, w * .47f), new(8, w * .47f));
                Slab(px - w * .24f, px + w * .24f, 0, depth, top, top + 1.5f, Gilt);
                if (i < n) Slab(px + w * .42f, px + w * .58f, 0, Math.Max(2, depth - .6f), -8, Math.Min(top, h - Math.Abs(i + 1) * h * (panel ? .30f : .36f)) + 2.4f, Gilt);
            }
            float half = (n + .5f) * w;
            Slab(-half - .8f, half + .8f, 0, 6.6f, -5.4f, -3.4f, Gilt);
            Slab(-half - .8f, half + .8f, 0, 6.6f, -9, -7.6f, Gilt);
            for (int i = 0; i < 4; i++)
            {
                float k = 1 - i * .24f;
                Slab(-half * k, half * k, 0, 6 * k, -9 - (i + 1) * 3.4f, -9 - i * 3.4f, i % 2 == 0 ? Dark : Gilt);
            }
            if (panel) Shield(0, .9f, Dark, new(2, -30), new(half + 4, -14), new(half + 4, 6), new(half * .5f + 3, h * .86f), new(3.4f, h + 7), new(1.4f, h + 10));
        }

        // A works lamp behind bars with a hood over it.
        public void Bulkhead(string theme, bool panel)
        {
            var enamel = theme == "undercity" ? new Vector4(.20f, .23f, .10f, 1) : new Vector4(.13f, .16f, .17f, 1);
            if (panel)
            {
                Shield(0, 1.2f, Steel, new(10, -26), new(13, -23), new(13, 23), new(10, 26));
                Studs(1.1f, Edge, new(-10.6f, -21), new(10.6f, -21), new(-10.6f, 21), new(10.6f, 21));
            }
            Shield(0, 3, enamel, new(4, -17), new(6.6f, -14), new(6.6f, 13), new(4, 16));
            var at = W(0, 4.2f, 0);
            Turned(at, 10, LampGlass, true, new(-11, 2), new(-9.6f, 3.6f), new(-7, 4.4f), new(8, 4.4f), new(10.8f, 3.4f), new(12, 1.4f));
            foreach (float z in new[] { -8.6f, -2.9f, 2.9f, 8.6f }) Band(4.2f, 4.6f, 5.5f, .9f, z - .45f, 10, Steel);
            for (int i = 0; i < 3; i++)
            {
                float a = MathF.PI * (.2f + i * .3f);
                Rod(W(MathF.Cos(a) * 5.2f, 4.2f + MathF.Sin(a) * 5.2f, -11), W(MathF.Cos(a) * 5.2f, 4.2f + MathF.Sin(a) * 5.2f, 11), .5f, Steel, 4);
            }
            Turned(W(0, 3.4f, 0), 10, enamel, false, new(-15.4f, 4.4f), new(-13.4f, 7.2f), new(-10.6f, 7.8f));
            Turned(W(0, 3.4f, 0), 10, enamel, false, new(10.6f, 5.8f), new(12.6f, 5.8f), new(14.6f, 3.4f));
            Arm(Steel, 1.3f, 6, new(0, 2.4f, 14), new(0, 2.4f, panel ? 25 : 24));
        }

        // An upright bar of light in a machined housing.
        public void LightBar(string theme, bool panel)
        {
            float h = panel ? 30 : 23, w = panel ? 7 : 4.6f;
            var shell = theme == "orbital_station" ? new Vector4(.52f, .55f, .58f, 1) : Steel;
            Shield(0, 2.2f, Dark, new(w * .6f, -h - 3), new(w, -h + 1), new(w, h - 1), new(w * .6f, h + 3));
            foreach (int side in new[] { -1, 1 })
            {
                Slab(side * w * .54f, side * w * .94f, 2.2f, 5, -h + 3, h - 3, shell);
                if (panel) Slab(side * (w + 2.6f), side * (w + 5), 0, 2, -h * .62f, h * .62f, shell);
            }
            Slab(-w * .54f, w * .54f, 2.2f, 5.6f, h - 6, h - 1, shell);
            Slab(-w * .54f, w * .54f, 2.2f, 5.6f, -h + 1, -h + 6, shell);
            Slab(-w * .46f, w * .46f, 2.2f, 3.6f, -h + 6, h - 6, LampPanel);
            int bars = theme == "installation" ? 6 : 1;
            for (int i = 1; i <= bars; i++)
            {
                float z = -h + 6 + (h * 2 - 12) * i / (bars + 1);
                Slab(-w * .54f, w * .54f, 3.4f, 4.6f, z - .55f, z + .55f, shell);
            }
        }

        // Bent glass tubes over a dark plate, or one slit of light.
        public void Tubes(string theme, bool panel)
        {
            float h = panel ? 33 : 27;
            if (theme == "neon_district")
            {
                float w = panel ? 9 : 5;
                Shield(0, 1.6f, Dark, new(w - 2, -h), new(w, -h + 2), new(w, h - 5), new(w - 4, h));
                int n = panel ? 4 : 2;
                for (int i = 0; i < n; i++)
                {
                    float px = (i - (n - 1) * .5f) * (panel ? 4.2f : 4.6f), top = h - 6 - (i % 2) * h * .36f, low = -h + 5 + ((i + 1) % 2) * h * .22f;
                    AddPrism(mesh, W(px, 3.8f, low), x, y, -down, 1.05f * s, 1.05f * s, (top - low) * s, 8, Uv, LampGlass, true, false, false);
                    foreach (float z in new[] { low, top })
                    {
                        Turned(W(px, 3.8f, z), 8, Steel, false, new(-1.8f, 1.6f), new(1.8f, 1.6f));
                        Slab(px - .7f, px + .7f, 1.5f, 3.6f, z - .7f, z + .7f, Steel);
                    }
                }
                return;
            }
            float half = panel ? 4.6f : 3.2f;
            var edge = theme == "tideglass" ? new Vector4(.13f, .33f, .30f, 1) : Steel;
            Shield(0, 2, Dark, new(half * .3f, -h - 3), new(half, -h + 1.4f), new(half, h - 1.4f), new(half * .3f, h + 3));
            foreach (int side in new[] { -1, 1 }) Slab(side * half * .44f, side * half * .8f, 2, 3.8f, -h + 2, h - 2, edge);
            Slab(-half * .36f, half * .36f, 2, 2.7f, -h + 3, h - 3, LampGlass);
            foreach (int side in new[] { -1, 1 }) Slab(-half * .8f, half * .8f, 2, 4.4f, side * (h - 3), side * (h - .4f), edge);
        }

        // Runes cut through a standing stone.
        public void Stave(bool panel, int seed)
        {
            float w = panel ? 11 : 6, h = panel ? 32 : 24;
            var stone = new Vector4(.27f, .27f, .29f, .75f);
            Shield(0, 2.6f, stone, new(w * .8f, -h), new(w, -h + 4), new(w * .92f, h * .62f), new(w * .5f, h * .92f), new(0, h));
            Shield(2.6f, 3.3f, stone * new Vector4(.72f, .72f, .72f, 1), new(w * .64f, -h + 3), new(w * .74f, -h + 6), new(w * .68f, h * .56f), new(w * .34f, h * .80f), new(0, h * .86f));
            float t = panel ? 1.15f : .85f;
            void Cut(float x0, float z0, float x1, float z1)
            {
                var a = W(x0, 3.4f, z0);
                var b = W(x1, 3.4f, z1);
                var axis = Vector3.Normalize(b - a);
                AddBox(mesh, a, Vector3.Cross(y, axis), y, axis, -t * s, t * s, -.4f * s, .5f * s, 0, (b - a).Length(), Uv, LampGlass);
            }
            // One rune above another, each a stem with branches.
            int count = panel ? 2 : 3;
            float cell = (h * 1.5f - 3) / count, arm = w * .44f;
            for (int i = 0; i < count; i++)
            {
                float z0 = -h + 6 + i * cell, z1 = z0 + cell - (panel ? 6 : 4), zm = (z0 + z1) * .5f, q = (z1 - z0) * .28f;
                switch (((seed & 0xffff) + i * 2) % 5)
                {
                    case 0: Cut(0, z0, 0, z1); Cut(0, z1 - q * .4f, arm, z1 - q * 1.6f); Cut(0, zm, arm, zm - q * 1.2f); break;
                    case 1: Cut(-arm * .8f, z0, -arm * .8f, z1); Cut(arm * .8f, z0, arm * .8f, z1); Cut(-arm * .8f, zm + q, arm * .8f, zm - q); break;
                    case 2: Cut(0, z0, 0, z1); Cut(0, zm - q * .3f, arm, zm + q * 1.1f); Cut(0, zm - q * .3f, -arm, zm + q * 1.1f); break;
                    case 3: Cut(0, zm + q * 1.6f, arm, zm); Cut(arm, zm, 0, zm - q * 1.6f); Cut(0, zm - q * 1.6f, -arm, zm); Cut(-arm, zm, 0, zm + q * 1.6f); break;
                    default: Cut(-arm * .7f, z0, -arm * .7f, z1); Cut(-arm * .7f, z1, arm * .8f, zm + q * .5f); Cut(arm * .8f, zm + q * .5f, -arm * .7f, zm - q * .4f); break;
                }
            }
        }

        // Fire seen through a slit in an iron door.
        public void FireSlit(bool panel)
        {
            float w = panel ? 13 : 6.4f, h = panel ? 34 : 25;
            Shield(0, 2.4f, Iron, new(0, -h), new(w * .5f, -h * .76f), new(w, -h * .56f), new(w, h * .46f), new(w * .56f, h * .74f), new(0, h));
            foreach (int side in new[] { -1, 1 })
            {
                Slab(side * w * .22f, side * w * .48f, 2.4f, 4.4f, -h * .5f, h * .5f, Edge);
                if (panel) Studs(1.2f, Edge, new(side * w * .78f, -h * .46f), new(side * w * .78f, h * .36f), new(side * w * .78f, -h * .05f));
            }
            Slab(-w * .22f, w * .22f, 2.4f, 2.9f, -h * .5f, h * .5f, LampGlass);
            foreach (float z in new[] { -.32f, 0, .32f }) Slab(-w * .5f, w * .5f, 2.8f, 4.9f, z * h - .8f, z * h + .8f, Edge);
            Shield(2.4f, 4.6f, Edge, new(0, h * .5f), new(w * .48f, h * .5f), new(0, h * .74f));
            Shield(2.4f, 4.6f, Edge, new(0, -h * .74f), new(w * .48f, -h * .5f), new(0, -h * .5f));
        }

        // A disc with gilded rays.
        public void SunDisc(string theme, bool panel)
        {
            float r = panel ? 11 : 5.6f, tip = panel ? 25 : 11;
            var gold = theme == "salt_palace" ? Gilt * new Vector4(.92f, .96f, 1.1f, 1) : Gilt;
            if (!panel) Shield(0, 1, gold * new Vector4(.6f, .6f, .6f, 1), new(1.4f, -25), new(3.2f, -20), new(3.2f, 20), new(1.4f, 25));
            Facing(0, 0, 20, gold, false, new(0, r + 2.4f), new(2.8f, r + 2.4f), new(4, r + .4f));
            Facing(0, 0, 20, LampGlass, true, new(3, r), new(5, r * .84f), new(6.3f, r * .46f), new(6.8f, r * .04f));
            for (int i = 0; i < 16; i++)
            {
                float end = i % 2 == 0 ? tip : r + (tip - r) * .62f, root = r + 2, w = panel ? 2 : 1.05f;
                var (sin, cos) = MathF.SinCos(MathF.Tau * i / 16);
                Vector3 Q(float along, float side, float d) => W(cos * along - sin * side, d, sin * along + cos * side);
                foreach (int side in new[] { -1, 1 })
                {
                    var n = Vector3.Normalize(y + (x * -sin - down * cos) * (side * .6f));
                    AddTriangle(mesh, Q(root, side * w, .4f), Q(root, 0, 2.6f), Q(end, 0, .7f), n, n, n, default, new(.1f, 0), new(0, .2f), gold, gold, gold);
                }
            }
        }

        // Living lights in claws along a root.
        public void PodCluster(string theme, bool panel)
        {
            bool hive = theme != "canopy_lab";
            var stem = hive ? new Vector4(.136f, .047f, .058f, .75f) : new Vector4(.085f, .13f, .055f, .75f);
            var claw = hive ? new Vector4(.42f, .178f, .124f, .75f) : new Vector4(.17f, .31f, .10f, .75f);
            var core = hive ? new Vector4(.95f, .139f, .046f, 1) : new Vector4(.24f, .92f, .42f, 1);
            float k = panel ? 1.5f : 1, reach = panel ? 7 : 2.4f;
            // The root splits round the pods.
            foreach (int side in new[] { -1, 1 })
            {
                Vector3 last = default;
                for (int i = 0; i <= 9; i++)
                {
                    float t = i / 9f, up = (-27 + t * 54) * k;
                    var point = W(side * (.8f + reach * MathF.Sin(t * MathF.PI)) + MathF.Sin(t * 7 + side) * .9f, 1.2f, up);
                    if (i > 0) Rod(last, point, (1.9f - 1.1f * Math.Abs(t * 2 - 1)) * k, stem, 6);
                    last = point;
                }
            }
            foreach (var (px, pz, size, lean) in new[] { (0f, -4f, 6.2f, -.1f), (-1.6f, 10f, 4.6f, .35f), (1.9f, -17f, 4.1f, -.45f) })
                Pod(W(px * k, .4f, pz * k), Vector3.Normalize(y - down * lean), size * k, stem, claw, core);
        }

        private void Pod(Vector3 at, Vector3 axis, float size, Vector4 stem, Vector4 claw, Vector4 core)
        {
            var side = Vector3.Normalize(Vector3.Cross(axis, down));
            var up = Vector3.Cross(side, axis);
            float k = size / 5.64f * s;
            AddPrism(mesh, at, side, up, axis, 8 * k, 6.5f * k, 3.2f * k, 10, Uv, stem, true);
            AddPod(mesh, at + axis * (1.8f * k), side, up, axis, 5.64f * k, 11.7f * k, core, 10);
            for (int i = 0; i < 6; i++)
            {
                var (sin, cos) = MathF.SinCos(i * (MathF.Tau / 6));
                var outward = side * cos + up * sin;
                var tangent = Vector3.Cross(axis, outward);
                for (int n = 0; n <= 5; n++)
                {
                    float t = n * .2f, radius = 6.56f + 1.42f * MathF.Sin(t * MathF.PI) - 3.75f * t * t;
                    var centre = at + k * (outward * radius + axis * (.88f + t * (i % 2 == 0 ? 11.1f : 8.88f)));
                    for (int j = -1; j <= 1; j++)
                    {
                        float half = (1.77f - 1.64f * t) * k;
                        int index = GrowthPoint(mesh, centre + tangent * (j * half) - outward * (Math.Abs(j) * half * .67f), outward + tangent * j + axis * t, j == 0 ? claw : stem, t, j * .5f + .5f);
                        if (n > 0 && j > -1) GrowthQuad(mesh, index - 4, index - 3, index, index - 1);
                    }
                }
            }
        }
    }
}
