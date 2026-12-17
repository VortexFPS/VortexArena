using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    // A runner connects the shoots along a ledge. Two uneven growth centres give nearby
    // stems a common silhouette, while each stem has its own bend, fork and leaf spacing.
    private static void BuildCurtain(DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u,
        float scale, Vector2 size, bool split, float crest, ref DecorRng rng)
    {
        float s = MathF.Min(scale, MathF.Min(size.X / 52, size.Y / 42));
        float width = size.X;
        float margin = 19 * s;
        float height = size.Y - margin;
        int count = Math.Clamp((int)(width / (s * rng.Range(14, 25))), 3, crest > 36 ? 20 : 22);
        float centre = rng.Range(.14f, .86f);
        float secondCentre = centre < .5f ? rng.Range(.61f, .91f) : rng.Range(.09f, .39f);
        float reach = rng.Range(.13f, .36f);
        float drift = rng.Range(-13, 13) * s;
        float leafWidth = split ? rng.Range(.37f, .46f) : rng.Range(.27f, .43f);
        Vector4 stem = new(.12f, .19f, .046f, 1);
        Vector4 leaf = split
            ? Vector4.Lerp(new(.06f, .31f, .14f, 1), new(.27f, .51f, .09f, 1), rng.NextFloat())
            : Vector4.Lerp(new(.014f, .19f, .065f, 1), new(.13f, .44f, .039f, 1), rng.NextFloat());
        var prev = o - r * (width * .5f - s) - u * s;
        int leader = (int)(centre * count);
        int companion = (int)(secondCentre * count);
        bool roof = crest > 36;
        bool flower = crest > 11 && rng.NextFloat() < (roof ? .86f : split ? .32f : .68f);
        bool deepRoot = height > 45 * s && width > 85 && rng.NextFloat() < (roof ? .97f : .78f);
        bool mature = !split && width > 124 && height > 34 * s && (deepRoot || crest > 8);
        int extraCrowns = roof ? 2 : 4;
        // A separate stream lets us vary the wood and fronds without shifting
        // every stem and gap in the original distribution.
        var runnerRng = rng;

        for (int i = 0; i < count; i++)
        {
            float q = (i + rng.Range(.1f, .9f)) / count;
            float lobe = MathF.Max(0, 1 - MathF.Abs(q - centre) / reach);
            float second = MathF.Max(0, 1 - MathF.Abs(q - secondCentre) * 4.5f);
            float spill = i == leader ? 1 : MathF.Max(lobe, .73f * second);
            // One old load-bearing stem, a younger spill and sparse new growth.
            float weight = i == leader ? 1 : (.07f + .88f * spill) * rng.Range(mature ? .57f : .42f, 1);
            float fall = MathF.Max(6 * s, height * weight - 6 * s);
            float x = (q - .5f) * (width - 2 * margin);
            // Arch over a cornice, then settle back towards the wall. At the
            // default scale the runner just clears the eight-unit metal lip.
            float rootDepth = rng.Range(8, 10) * s;
            float sag = rng.Range(3.8f, 5.8f) * s;
            var root = o + r * x + f * rootDepth - u * sag;
            AddGrowthStrip(mesh, prev, root, f, .94f * s, .94f * s, stem);
            AddLeafCrown(mesh, root, r, f, u, s, spill, leaf, split, ref rng);
            // Attach at the wall too, so a visible gap cannot open under thin trim.
            AddGrowthStrip(mesh, root, root - f * rootDepth - u * s, f, s, .7f * s, stem);
            if (mature && i > 0 && (spill > .13f || runnerRng.NextFloat() < .46f))
                AddDrapedFronds(mesh, root, r, f, u, width * .5f - MathF.Abs(x), height, spill, ref runnerRng);
            prev = root;
            if (i == leader && deepRoot)
            {
                if (mature)
                    AddBraid(mesh, root, r, f, u, width * .5f - MathF.Abs(x), rootDepth, fall, ref runnerRng);
                else
                    AddStranglerRoot(mesh, root, r, f, u, s, fall, ref rng);
            }
            // A tall species breaks the skyline, flanked by younger plants
            // clustered around each spill. Keep the quiet parts of the lip.
            bool primary = i == leader || i == companion && count > 5;
            if (crest > 8 && (primary || extraCrowns > 0 &&
                (roof && spill > .28f && i % 2 == 0 || i % 4 == 0 && rng.NextFloat() < .66f)))
            {
                if (!primary) extraCrowns--;
                // Embed skyline fans into the runner below the cap. Their
                // oldest leaves turn back down over it, hiding the crown joint.
                var knot = roof ? root - f * (rootDepth * .43f) : o + r * x + f * 7 + u * 3;
                AddGrowthStrip(mesh, root, knot, f, 3 * s, 2 * s, stem);
                float h = (crest - 3) * (i == leader ? rng.Range(.92f, 1) : rng.Range(.53f, .94f));
                if (roof && i != leader) h *= .45f + .34f * spill;
                bool bloom = flower && (i == leader || roof && i == companion && rng.NextFloat() < .41f);
                AddRosette(mesh, knot, r, f, u, h, width * .5f - MathF.Abs(x), bloom, ref rng, onLip: true);
            }

            float phase = rng.Range(-MathF.PI, MathF.PI);
            float bend = drift + rng.Range(-14, 14) * s;
            float amplitude = rng.Range(2, 9) * s;
            float thickness = rng.Range(.8f, 1.27f) * s * (.9f + weight);
            float freq = rng.Range(4, 10);
            int steps = Math.Clamp((int)(fall / (rng.Range(8.5f, 14.5f) * s)), 2, 14);
            Vector3 a = root;
            float radius = thickness;
            int forkAt = steps > 4 && rng.NextFloat() < .58f ? steps / 2 : -1;
            float polarity = rng.NextFloat() < .5f ? -1 : 1;
            for (int j = 1; j <= steps; j++)
            {
                float t = MathF.Pow(j / (float)steps, 1.19f);
                float offset = bend * t * (1.58f - .74f * t) + amplitude * MathF.Sin(t * freq + phase) * t;
                float limit = width * .5f - margin;
                float sway = (-3.5f + 1.6f * MathF.Cos(t * freq + phase)) * t * s;
                var b = root + r * (Math.Clamp(x + offset, -limit, limit) - x) + f * sway - u * (fall * t);
                float next = thickness * (1 - .88f * t);
                AddGrowthStrip(mesh, a, b, f, radius, next, stem);

                // A fork shares the stem joint. Keep each branch inside the measured ledge.
                if (j == forkAt)
                {
                    Vector3 branch = b + r * (Math.Clamp(x + offset + polarity * 19 * s, -limit, limit)
                        - Vector3.Dot(b - o, r)) - u * (fall * rng.Range(.15f, .38f));
                    AddGrowthStrip(mesh, b, branch, f, next, next * .4f, stem);
                    AddShootTip(mesh, branch, r * polarity, f, u, leaf, s, leafWidth, split, ref rng);
                }
                if (j == steps || rng.NextFloat() < .75f + .19f * spill)
                {
                    AddShootTip(mesh, Vector3.Lerp(a, b, rng.Range(.38f, .98f)), r * polarity,
                        f, u, leaf, s * (1 - .49f * t * t), leafWidth, split, ref rng);
                    polarity = -polarity;
                }
                a = b;
                radius = next;
            }
        }
        AddGrowthStrip(mesh, prev, o + r * (width * .5f - s) - u * s, f, .94f * s, .94f * s, stem);
    }

    // A mature plant with younger offshoots and low cushions growing into the
    // same seam. Sample each clump individually before evaluating the whole bed.
    internal static DecorMeshData GenerateThicket(Vector3 center, Vector3 forward, float width, int seed,
        string material, DecorColorGrade grade, Func<Vector3, float, bool> supported)
    {
        var mesh = new DecorMeshData { IsSoft = true, MaterialName = material, ColorGrade = grade };
        var rng = new DecorRng(seed);
        var up = Vector3.UnitZ;
        var right = Vector3.Cross(forward, up);
        float scale = Math.Min(width / 77, 1);
        float peak = rng.Range(26, 34) * scale;
        bool red = rng.NextFloat() < .48f;
        // Offsets follow a runner. One side carries new shoots and the
        // other can end at the parent, even when there is room to spare.
        float side = rng.NextFloat() < .5f ? -1 : 1;
        float parentX = rng.Range(-.10f, .035f);
        int plants = 2 + (int)(rng.NextUInt() % (width > 88 ? 4u : 2u));
        Span<Vector3> seats = stackalloc Vector3[5];
        Span<bool> planted = stackalloc bool[5];
        planted.Clear();
        for (int j = 0; j < plants; j++)
        {
            float pos = j switch
            {
                0 => parentX,
                1 => parentX + rng.Range(.17f, .29f),
                2 => parentX - rng.Range(.13f, .22f),
                3 => rng.Range(.36f, .41f),
                _ => rng.Range(-.41f, -.36f)
            };
            float x = width * pos * side;
            var root = center + right * x + forward * rng.Range(-5, 11);
            if (!supported(root, 6 * scale)) continue;
            seats[j] = root;
            planted[j] = true;
            float h = peak * (j == 0 ? 1 : j == 1 ? rng.Range(.56f, .87f) : rng.Range(.33f, .66f));
            AddRosette(mesh, root, right, forward, up, h, width * .5f - MathF.Abs(x), red && j == 0, ref rng);
            AddUnderstory(mesh, root, right, forward, up, MathF.Min(9, h * .6f), ref rng);
        }
        // Low woody runners join the parent cup to younger plants. Break
        // the connection if a painted opening or fitting divides the bed.
        for (int j = 1; j < plants; j++)
        {
            int parent = j <= 2 ? 0 : j - 2;
            if (!planted[j] || !planted[parent]) continue;
            var a = seats[parent];
            var b = seats[j];
            if (Vector3.DistanceSquared(a, b) < 15 * 15 || !supported(Vector3.Lerp(a, b, .5f), 8)) continue;
            AddRunner(mesh, a, b, forward, up, rng.Range(2.7f, 4.5f));
        }
        mesh.RecalculateBounds();
        return mesh;
    }

    // A folded rosette arches away from its cup. Keep the large blades around
    // the base and the high-contrast, upright bracts at the centre.
    private static void AddRosette(DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u,
        float height, float margin, bool flowering, ref DecorRng rng, bool onLip = false)
    {
        bool skyline = onLip && height > 32;
        int count = onLip ? (flowering ? 19 : height > 22 ? 13 : 9)
            : flowering ? 14 : height > 22 ? 10 : 7;
        int segments = onLip ? (skyline ? 7 : 4) : height > 22 ? 6 : 5;
        float phase = rng.Range(0, MathF.Tau);
        float reach = MathF.Min(margin * .85f, height * 1.69f);
        float hue = rng.NextFloat();
        var baseColor = Vector4.Lerp(new(.012f, .16f, .058f, 1), new(.083f, .41f, .022f, 1), hue);
        // Floor rosettes are often seen edge-on at ankle height. Vary the
        // broad parent cup and the thin new leaves of the runner separately.
        float slenderness = onLip ? 1 : rng.Range(.43f, .76f);
        for (int j = 0; j < count; j++)
        {
            float angle = phase + j * 2.39996f;
            float age = 1 - j / (float)count;
            bool bract = flowering && age < .59f;
            float spread = (bract ? .52f + .62f * age : .29f + .66f * age) * rng.Range(.79f, 1);
            float lift = height * rng.Range(.88f, 1);
            float x = reach * spread * MathF.Cos(angle);
            float depth = MathF.Sin(angle) * spread * MathF.Min(reach, MathF.Sin(angle) < 0 ? onLip ? 4 : 12 : 21);
            var arm = r * x + f * depth;
            var side = SafeNormalize(Vector3.Cross(arm, u), r);
            float blade = skyline ? MathF.Min(bract ? 17f : 14f, reach * rng.Range(.16f, .26f))
                : MathF.Min(bract ? 11f : 9.5f, reach * rng.Range(.22f, .33f));
            var color = bract
                ? Vector4.Lerp(new(.56f,.012f,.052f,1), new(1,.095f,.045f,1), rng.NextFloat())
                : Vector4.Lerp(baseColor, new(.22f,.56f,.024f,1), rng.Range(0, .45f));
            float fan = skyline ? .90f : .38f;
            float rise = skyline ? 2.14f : 2.78f;
            float curl = skyline ? 2.21f : 2.52f;
            float roll = 0;
            if (!onLip)
            {
                blade *= slenderness * rng.Range(.81f, 1.13f);
                fan = rng.Range(.54f, .92f);
                rise = rng.Range(2.13f, 2.85f);
                curl = rise - rng.Range(.09f, .54f);
                roll = rng.Range(-.85f, .85f);
            }
            for (int k = 0; k <= segments; k++)
            {
                float t = k / (float)segments;
                float arch = t * ((1 - age) + age * (rise - curl * t));
                // Spread from the base. A quadratic-only lateral displacement
                // makes the underside look like an inverted cone at a distance.
                var centre = o + arm * (t * (fan + (1 - fan) * t)) + u * (arch * lift);
                float w = blade * (k == segments ? .035f : .28f + .72f * MathF.Sin(t * MathF.PI));
                var tangent = arm * (fan + 2 * (1 - fan) * t) + u * (lift * ((1 - age) + age * (rise - 2 * curl * t)));
                var n = SafeNormalize(Vector3.Cross(side, tangent), u);
                var across = side;
                if (!onLip)
                {
                    // Rotate the margins about the changing tangent, leaving
                    // the midrib fixed. The unrolled base meets the ground.
                    float twist = roll * t * t;
                    across = side * MathF.Cos(twist) + n * MathF.Sin(twist);
                    n = n * MathF.Cos(twist) - side * MathF.Sin(twist);
                }
                var tint = Vector4.Lerp(color * new Vector4(.32f,.34f,.31f,1), color, MathF.Sqrt(t));
                for (int m = -1; m <= 1; m++)
                {
                    float fold = k == 0 ? 0 : w * .35f * Math.Abs(m);
                    Vector3 pos = centre + across * (w * m) - n * fold;
                    if (!onLip) pos.Z = MathF.Max(o.Z, pos.Z);
                    // Curve the rear blades along the wall instead of clipping
                    // through it. Stay in the tested depth range on a cornice.
                    float projection = Vector3.Dot(pos - o, f);
                    pos += f * (Math.Clamp(projection, skyline ? -2 : onLip ? -5 : -15, onLip ? 19 : 27) - projection);
                    var vein = Vector4.Lerp(tint, bract ? new(1,.28f,.05f,1) : new(.44f,.75f,.08f,1), .22f);
                    int i = GrowthPoint(mesh, pos, n + across * (.4f * m), m == 0 ? vein : tint,
                        LeafUvOffset + t, .5f + .5f * m);
                    if (k > 0 && m > -1) GrowthQuad(mesh, i - 4, i - 3, i, i - 1);
                }
            }
        }
    }

    private static void AddStranglerRoot(DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u,
        float scale, float length, ref DecorRng rng)
    {
        float phase = rng.Range(0, MathF.Tau);
        for (int arm = 0; arm < 2; arm++)
        {
            float reach = length * (arm == 0 ? .94f : rng.Range(.36f, .67f));
            const int sides = 5;
            for (int i = 0; i <= 11; i++)
            {
                float t = i / 11f;
                float wave = t * 9 + phase;
                float sway = (8 * MathF.Sin(wave) + 5 * MathF.Sin(wave * 1.3f + arm * 2)) * MathF.Sqrt(t);
                var centre = o + r * (sway * scale) + f * (3 * MathF.Sin(wave + arm) * t * scale) - u * (reach * t);
                float girth = scale * (arm == 0 ? 4.3f : 2.8f) * (1.035f - t);
                for (int j = 0; j < sides; j++)
                {
                    var n = r * MathF.Sin(j * MathF.Tau / sides) + f * MathF.Cos(j * MathF.Tau / sides);
                    var color = Vector4.Lerp(new(.107f,.046f,.021f,1), new(.42f,.27f,.079f,1),
                        MathF.Abs(MathF.Sin(j * 2.24f + .63f * i)));
                    int index = GrowthPoint(mesh, centre + n * girth, n, color, t, j / (float)sides);
                    if (i == 0 || j == 0) continue;
                    GrowthQuad(mesh, index - sides - 1, index - sides, index, index - 1);
                    if (j == sides - 1) GrowthQuad(mesh, index - sides, index + 1 - 2 * sides, index + 1 - sides, index);
                }
            }
        }
    }

    // Layer broad, overlapping leaves around the runner. Inner blades face up
    // to cover the lip in views from above. The outer skirt faces the arena.
    private static void AddLeafCrown(DecorMeshData mesh, Vector3 root, Vector3 right, Vector3 f, Vector3 u,
        float s, float spill, Vector4 leaf, bool split, ref DecorRng rng)
    {
        int blades = 3 + (int)(spill * 2 + rng.NextFloat());
        for (int i = 0; i < blades; i++)
        {
            float side = (i % 2 == 0 ? 1 : -1) * rng.Range(.65f, 1);
            bool upper = i < 2;
            var origin = root - f * (upper ? 7 * s : 0);
            var offset = right * (side * rng.Range(9, 17)) + f * (upper ? rng.Range(9, 16) : rng.Range(3, 8));
            var length = s * (offset - u * (upper ? rng.Range(2, 6) : rng.Range(12, 21)));
            var across = upper ? Vector3.Normalize(Vector3.Cross(u, offset)) : right;
            var normal = upper ? u : Vector3.Normalize(Vector3.Cross(length, across));
            if (Vector3.Dot(normal, f) < 0) normal = -normal;
            float w = rng.Range(5, 8.2f) * s;
            var color = Vector4.Lerp(leaf, upper ? new(.39f, .61f, .076f, 1) : new(.029f, .25f, .09f, 1),
                rng.Range(.17f, .57f));
            AddLeaf(mesh, origin, length, across * w, normal, color, split, rng.Range(-1, 1));
        }
    }

    private static void AddShootTip(DecorMeshData mesh, Vector3 root, Vector3 side, Vector3 f, Vector3 u,
        Vector4 leaf, float s, float leafWidth, bool split, ref DecorRng rng)
    {
        float length = s * rng.Range(10.5f, 17.8f);
        Vector3 direction = Vector3.Normalize(side * rng.Range(.34f, 1.12f) + f * rng.Range(.14f, .59f)
            - u * rng.Range(.61f, 1.26f));
        var across = Vector3.Normalize(Vector3.Cross(direction, f));
        var normal = Vector3.Cross(across, direction);
        Vector4 color = Vector4.Lerp(leaf, split ? new(.71f, .49f, .09f, 1) : new(.34f, .78f, .13f, 1),
            rng.Range(0, .4f));
        AddLeaf(mesh, root, direction * length, across * (length * leafWidth), normal, color, split,
            rng.Range(-1, 1), juvenile: length < 16 * s);
    }

    // Narrow tapered ribbons share the two-sided foliage shader. A single curtain has a
    // fixed upper bound on segment count, independent of map size or authoring mistakes.
    private static void AddGrowthStrip(DecorMeshData mesh, Vector3 a, Vector3 b, Vector3 f,
        float wa, float wb, Vector4 color)
    {
        Vector3 side = SafeNormalize(Vector3.Cross(b - a, f), Vector3.UnitZ);
        AddFlatQuad(mesh, a - side * wa, a + side * wa, b + side * wb, b - side * wb,
            f, Vector2.Zero, Vector2.UnitX, Vector2.One, Vector2.UnitY, color);
    }

    // A corner fan with a pulled-in hub, tension lines and partial sagging arcs.
    private static void BuildWeb(DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u,
        float s, Vector2 size, ref DecorRng rng)
    {
        float w = size.X - 2 * s;
        float h = size.Y - 2 * s;
        if (rng.NextFloat() < .5f) r = -r;
        var corner = o - r * (w * .5f) - u * s;
        var hub = corner + r * (w * rng.Range(.13f, .34f)) - u * (h * rng.Range(.12f, .29f)) + f * 3 * s;
        Vector4 silk = new(.52f, .6f, .62f, 1);
        int rays = (int)rng.Range(7, 11);
        Vector3 prior = default;
        for (int i = 0; i <= rays; i++)
        {
            float t = i == 0 ? 0 : i == rays ? 1 : (i + rng.Range(-.28f, .28f)) / rays;
            var end = corner + r * (w * (1 - t)) - u * (h * t);
            AddGrowthStrip(mesh, hub, end, f, s * .25f, s * .15f, silk);
            if (i > 0)
            {
                for (int j = 1; j <= 5; j++)
                {
                    if (j > 2 && rng.NextFloat() < .22f) continue;
                    float d = j * .165f;
                    var a = Vector3.Lerp(hub, prior, d);
                    var b = Vector3.Lerp(hub, end, d);
                    var mid = Vector3.Lerp((a + b) * .5f, hub, rng.Range(.045f, .13f));
                    AddGrowthStrip(mesh, a, mid, f, s * .15f, s * .11f, silk);
                    AddGrowthStrip(mesh, mid, b, f, s * .11f, s * .15f, silk);
                }
            }
            prior = end;
        }
        AddGrowthStrip(mesh, corner, hub, f, .21f * s, .25f * s, silk);
    }

    private static void BuildGrass(DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u,
        float s, ref DecorRng rng)
    {
        float lean = rng.Range(-5, 5) * s;
        float patch = rng.Range(5, 14) * s;
        int blades = (int)rng.Range(16, 34);
        for (int i = 0; i < blades; i++)
        {
            float x = rng.Range(-1, 1);
            Vector3 basePt = o + r * (x * patch) + f * (rng.Range(-4, 4) * s);
            float height = (1 - .42f * MathF.Abs(x)) * rng.Range(7, 19) * s;
            var direction = r * (lean + x * 4 * s) + f * (rng.Range(-4, 4) * s);
            var width = (r + f * rng.Range(-.9f, .9f)) * (s * rng.Range(.45f, 1.04f));
            var mid = basePt + u * (height * .65f) + direction * .29f;
            var tip = basePt + u * height + direction;
            var c = Vector4.Lerp(new(.14f, .32f, .1f, 1), new(.6f, .65f, .18f, 1), rng.NextFloat());
            AddFlatQuad(mesh, basePt - width, basePt + width, mid + width * .61f, mid - width * .61f, f,
                Vector2.Zero, Vector2.UnitX, Vector2.One, Vector2.UnitY, c);
            AddTriangle(mesh, mid - width * .61f, mid + width * .61f, tip, f, f, u,
                Vector2.Zero, Vector2.UnitX, Vector2.One, c, c, new(.75f, .8f, .32f, 1));
        }
    }

    // The dedicated UV tile is consumed by the kit renderer, keeping only living
    // tissue luminous while its host bone, roots and twigs remain shaded.
    public const float PodUvOffset = 4;
    public const float MembraneUvOffset = 6;
    public const float BarkUvOffset = 8;

    private static int GrowthPoint(DecorMeshData mesh, Vector3 p, Vector3 normal, Vector4 color, float x, float y)
    {
        int i = mesh.Vertices.Count;
        mesh.Vertices.Add(p);
        mesh.Normals.Add(SafeNormalize(normal, Vector3.UnitZ));
        mesh.Uvs.Add(new(x, y));
        mesh.Colors.Add(color);
        return i;
    }

    private static void GrowthFace(DecorMeshData mesh, int a, int b, int c)
    {
        var cross = Vector3.Cross(mesh.Vertices[c] - mesh.Vertices[a], mesh.Vertices[b] - mesh.Vertices[a]);
        var dot = Vector3.Dot(cross, mesh.Normals[a] + mesh.Normals[b] + mesh.Normals[c]);
        if (cross.LengthSquared() < 1e-10f || MathF.Abs(dot) < 1e-10f) return;
        mesh.Indices.Add(a);
        mesh.Indices.Add(dot > 0 ? b : c);
        mesh.Indices.Add(dot > 0 ? c : b);
    }

    private static void GrowthQuad(DecorMeshData mesh, int a, int b, int c, int d)
    {
        GrowthFace(mesh, a, b, c);
        GrowthFace(mesh, a, c, d);
    }

    private static void AddPod(DecorMeshData mesh, Vector3 basePt, Vector3 r, Vector3 f, Vector3 u,
        float radius, float height, Vector4 color, int sides = 7)
    {
        var dark = color * new Vector4(.39f, .24f, .23f, 1);
        var light = Vector4.Lerp(color, new(1, .72f, .34f, 1), .76f);
        int start = GrowthPoint(mesh, basePt, -u, dark, PodUvOffset, .5f);
        for (int k = 0; k < 3; k++)
        {
            float h = k == 0 ? .14f : k == 1 ? .46f : .82f;
            float w = k == 0 ? .68f : k == 1 ? 1 : .69f;
            for (int j = 0; j < sides; j++)
            {
                float angle = MathF.Tau * j / sides;
                var radial = r * MathF.Cos(angle) + f * MathF.Sin(angle);
                GrowthPoint(mesh, basePt + u * (height * h) + radial * (radius * w),
                    radial * w + u * (2 * h - 1), k == 0 ? dark : k == 1 ? color : light,
                    PodUvOffset + h, j / (float)sides);
            }
            int first = start + 1 + k * sides;
            for (int j = 0; j < sides; j++)
            {
                int i = first + j, n = first + (j + 1) % sides;
                if (k == 0) GrowthFace(mesh, start, i, n);
                else GrowthQuad(mesh, i - sides, n - sides, n, i);
            }
        }
        int peak = GrowthPoint(mesh, basePt + u * height, u, light, PodUvOffset + 1, .5f);
        for (int j = 0; j < sides; j++)
            GrowthFace(mesh, peak, peak - sides + j, peak - sides + (j + 1) % sides);
    }

    private static void BuildSporeCluster(DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u,
        float s, float uv, ref DecorRng rng)
    {
        float peak = rng.Range(.28f, .72f);
        int count = (int)rng.Range(4, 8);
        float pitch = s * 30 / count;
        for (int i = 0; i < count; i++)
        {
            float x = (i + .5f) / count;
            float width = pitch * (.97f - MathF.Abs(x - peak)) * rng.Range(.74f, 1);
            var seat = o + r * ((x - .5f) * 30 * s) + f * (s * (i % 2 == 0 ? 4 : -4));
            var c = Vector4.Lerp(new(1, .15f, .047f, 1), new(1, .49f, .18f, 1), rng.NextFloat());
            AddPod(mesh, seat, r, f, u, width, width * rng.Range(1.94f, 2.72f), c);
        }
    }

    private static void BuildBroodNest(DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u,
        float scale, Vector2 size, ref DecorRng rng)
    {
        float s = MathF.Min(scale, MathF.Min(size.X / 48, size.Y / 40));
        float w = size.X - 4 * s;
        float drop = size.Y * rng.Range(.32f, .84f);
        float centre = rng.Range(.15f, .85f);
        float bow = Math.Min(14, rng.Range(10, 15) * s);
        float phase = rng.Range(0, MathF.Tau);
        int cols = Math.Clamp((int)(w / (rng.Range(15, 24) * s)), 6, 16);
        int rows = Math.Clamp((int)(drop / (18 * s)), 3, 6);
        float left = centre < .5f ? rng.Range(.38f, .97f) : .035f;
        float right = centre > .5f ? rng.Range(.38f, .97f) : .035f;
        float lips = rng.Range(.34f, .76f);
        float skew = MathF.Log(.5f) / MathF.Log(centre);
        Vector3 Site(float x, float y)
        {
            // Displace shared attachment points instead of jittering individual cells.
            // Tension is highest at the corners, where the network meets the lip.
            float shear = MathF.Sin(phase + 18 * x + 6 * y) * MathF.Sin(MathF.PI * x);
            float bowl = MathF.Max(0, MathF.Sin(MathF.PI * MathF.Pow(x, skew)));
            float lip = left + (right - left) * x;
            // Irregular pores, a smooth load-bearing catenary. Keep the
            // high-frequency distortion away from the weighted perimeter.
            float weight = Math.Clamp(bowl * (1 - lips) + lip * lips +
                .053f * shear + .11f * MathF.Sin(phase + x * 7), .032f, 1);
            float tension = y + .21f / rows * MathF.Sin(y * MathF.PI) * shear;
            float z = s * 1.6f + tension * (drop * (.085f + .90f * weight) - 1.4f * s);
            float offset = w * (x - .5f + .21f / cols * shear);
            // Bulge the membrane around the clutch. Keep its top edge
            // attached to the beam and the lower rim tucked under the eggs.
            float bulge = MathF.Sin(MathF.PI * y) * (2 + 9 * weight) * s;
            float outward = y * (4 * s + bow * weight) + bulge;
            return o + r * offset + f * MathF.Min(outward, 25 * Math.Min(s, 1)) - u * z;
        }
        Vector3 Rim(float x)
        {
            // Seat the brood on the actual tessellated bone, including small spans.
            int i = Math.Clamp((int)(x * cols), 0, cols - 1);
            return Vector3.Lerp(Site(i / (float)cols, 1), Site((i + 1f) / cols, 1), x * cols - i);
        }
        var bone = new Vector4(.69f, .44f, .29f, 1);
        var skin = new Vector4(.56f, .21f, .12f, 1);
        var ridge = new Vector4(.92f, .49f, .28f, 1);
        var root = Site(0, 1);
        for (int j = 0; j < cols; j++)
        {
            float x = j / (float)cols;
            float x1 = (j + 1f) / cols;
            var next = Site(x1, 1);
            Filament(root, next, .61f * s, .52f * s, bone);
            for (int k = 0; k < rows; k++)
            {
                float y = k / (float)rows, y1 = (k + 1f) / rows;
                var a = Site(x, y);
                var b = Site(x1, y);
                var c = Site(x1, y1);
                var d = Site(x, y1);
                var eye = Vector3.Lerp(Vector3.Lerp(a, b, rng.Range(.4f, .6f)),
                    Vector3.Lerp(d, c, rng.Range(.4f, .6f)), rng.Range(.34f, .66f));
                float hole = .39f + .57f * MathF.Sqrt(rng.NextFloat());
                int first = mesh.Vertices.Count;
                for (int i = 0; i < 8; i++)
                {
                    var p = i switch
                    {
                        0 => a, 1 => (a + b) * .5f, 2 => b, 3 => (b + c) * .5f,
                        4 => c, 5 => (d + c) * .5f, 6 => d, _ => (a + d) * .5f
                    };
                    float t = i / 7f;
                    var normal = SafeNormalize(f + u * (.83f * (1 - 2 * y)) + r * ((x - centre) * .87f), f);
                    GrowthPoint(mesh, p, normal, skin, MembraneUvOffset + t, 0);
                    var inner = Vector3.Lerp(eye, p, hole * (i % 2 == 0 ? .73f : 1)) + f * (.7f * s);
                    GrowthPoint(mesh, inner, normal + SafeNormalize(eye - p, r) * .55f, ridge, MembraneUvOffset + t, 1);
                }
                for (int i = 0; i < 8; i++)
                {
                    int v = first + 2 * i, n = first + 2 * ((i + 1) % 8);
                    GrowthQuad(mesh, v, n, n + 1, v + 1);
                }
            }
            root = next;
        }
        // Stretched threads run from the two corners back to the brood rim.
        // Their loose middles hang in front of the sheet, under gravity.
        for (int side = 0; side < 2; side++)
        {
            var corner = Site(side, .35f);
            var target = Rim(side + (centre - side) * .73f);
            var prev = corner;
            for (int j = 1; j <= 7; j++)
            {
                float t = j / 7f;
                float curve = 4 * t * (1 - t);
                var point = Vector3.Lerp(corner, target, t) + (f * (2.6f * s) - u * (.11f * drop)) * curve;
                Filament(prev, point, .48f * s, .35f * s, bone);
                if (j % 2 == 0)
                    Filament(point, Rim(side + (centre - side) * (.73f * t)), .16f * s, .26f * s, skin);
                prev = point;
            }
        }
        // The heaviest sac deforms the lowest corner. Newer ones hug either
        // side at different heights, breaking up the rhythm across long sills.
        int pods = Math.Clamp((int)(w / (27 * s)), 3, 7);
        float step = Math.Min(w / (2.58f * pods), 21 * s);
        float nest = Math.Clamp(centre, .24f, .76f);
        for (int j = 0; j < pods; j++)
        {
            float offset = ((j + 1) / 2) * step * (j % 2 == 0 ? -1 : 1) * rng.Range(.72f, 1);
            var seat = Rim(nest + offset / w);
            float radius = MathF.Min(Vector3.Dot(o - seat, u) * .37f, step * (j == 0 ? .78f : rng.Range(.21f, .56f)));
            radius = MathF.Min(radius, size.X * .5f - MathF.Abs(Vector3.Dot(seat - o, r)) - .2f * s);
            float depth = Vector3.Dot(seat - o, f);
            radius = MathF.Min(radius, MathF.Min(depth, 26 - depth) * .96f);
            var color = Vector4.Lerp(new(.93f, .14f, .05f, 1), new(1, .47f, .23f, 1), rng.NextFloat());
            AddPod(mesh, seat, r, f, u, radius, radius * rng.Range(1.8f, 2.36f), color);
            // Small buds sit on the upper shoulders of mature sacs rather
            // than following the same horizontal row as their parents.
            if (radius > 4 * s && (j == 0 || rng.NextFloat() < .42f))
            {
                var bud = seat + (r * (j % 2 == 0 ? .41f : -.41f) + f * .52f + u * 1.56f) * radius;
                AddPod(mesh, bud, r, f, u, radius * .43f, radius * .98f, color, 6);
            }
            // Each soft sac sits in its own fluted skeletal cup. The paired
            // tendons return to the rim so a pod never hangs from a point.
            for (int k = 0; k < 2; k++)
            {
                float side = k == 0 ? -1 : 1;
                var rim = Rim(nest + (offset + radius * .86f * side) / w);
                var shoulder = seat + (r * (.73f * side) + f * .79f + u * .82f) * radius;
                var toe = seat + (f * .6f + r * (.42f * side)) * radius;
                Filament(rim, toe, radius * .22f, radius * .17f, skin);
                Filament(toe, shoulder, radius * .17f, radius * .037f, bone);
            }
        }
        int tails = (int)rng.Range(3, 9);
        for (int j = 0; j < tails; j++)
        {
            var start = Rim(rng.Range(.1f, .9f));
            float available = size.Y - Vector3.Dot(o - start, u) - s;
            var end = start - u * (available * rng.Range(.13f, .73f));
            var mid = Vector3.Lerp(start, end, .42f) + f * rng.Range(-2, 2) * s;
            Filament(start, mid, .64f * s, .29f * s, skin);
            Filament(mid, end, .29f * s, .08f * s, ridge);
            if (j % 2 == 0) Filament(mid, Rim(rng.Range(.12f, .88f)), .11f * s, .45f * s, skin);
        }

        void Filament(Vector3 a, Vector3 b, float wa, float wb, Vector4 color)
        {
            int startUv = mesh.Uvs.Count;
            AddGrowthStrip(mesh, a, b, f, wa, wb, color);
            for (int i = startUv; i < mesh.Uvs.Count; i++)
                mesh.Uvs[i] += new Vector2(MembraneUvOffset, 0);
        }
    }

    internal static void AddPipeGrowth(DecorMeshData mesh, Vector3 start, Vector3 axis,
        Vector3[] ring, float length, float greenery, int seed)
    {
        if (ring.Length < 4 || length < 32 || greenery <= 0) return;
        var rng = new DecorRng(seed);
        float radius = Vector3.Distance(start, ring[0]);
        float width = Math.Clamp(radius * (.23f + .17f * Math.Min(1, greenery)), 3, 14);
        float turns = Math.Clamp(length / (radius * rng.Range(2.4f, 3.8f)), .45f, 3.3f);
        float phase = rng.NextFloat();
        float direction = rng.NextFloat() < .5f ? 1 : -1;
        int steps = Math.Clamp((int)Math.Ceiling(turns * ring.Length * 2), 10, 90);
        float branch = rng.Range(.14f,.41f);
        float end = rng.Range(.69f,.94f);
        // Unroll the actual polygonal ring. Root, branching filaments and
        // clutches follow every seam. Their reach is limited by the same
        // relief envelope as the original band, including on horizontal runs.
        (Vector3 Shell,Vector3 Out) Surface(float turn)
        {
            float idx = (turn - MathF.Floor(turn))*ring.Length;
            int j = (int)idx % ring.Length;
            var p = Vector3.Lerp(ring[j],ring[(j+1)%ring.Length],idx-(int)idx);
            return (p,SafeNormalize(p-start,Vector3.UnitY));
        }

        float Turn(float t) => phase + direction*(turns*t+.041f*MathF.Sin(10*t+phase*6));
        var shell = new Vector4(.77f,.51f,.34f,.75f);
        var root = new Vector4(.25f,.043f,.055f,.75f);
        float run = length-2*width;
        for (int i=0;i<=steps;i++)
        {
            float t=i/(float)steps;
            float h=width+run*t;
            var (p,radial)=Surface(Turn(t));
            float girth=width*(MathF.Pow(MathF.Max(0,MathF.Sin(t*MathF.PI)),.4f)*.83f+.11f);
            float bulge=Math.Min(6.2f,.65f*girth+1);
            float fluting=.86f+.14f*MathF.Cos(62*t+phase);
            for (int k=-3;k<=3;k++)
            {
                float y=k/3f;
                float lift=k==0 ? .79f : Math.Abs(k)==1 ? 1 : Math.Abs(k)==2 ? .51f : .025f;
                var pos=p+axis*(h+y*girth)+radial*(bulge*lift*fluting);
                var shade=Vector4.Lerp(root,shell,lift*(k==0?.58f:1));
                int a=GrowthPoint(mesh,pos,radial+axis*y,shade,MembraneUvOffset+t,lift);
                if (i>0 && k>-3) GrowthQuad(mesh,a-8,a-7,a,a-1);
            }
        }
        if (greenery < .3f || length < 88 || radius < 13) return;
        int count=Math.Clamp((int)(turns*19),14,38);
        for(int side=-1;side<=1;side+=2)
        {
            float arc=side*rng.Range(.10f,.21f);
            float lo=side<0 ? branch*.47f : branch;
            float hi=side<0 ? end-.13f : end;
            for(int i=0;i<=count;i++)
            {
                float u=i/(float)count;
                float t=lo+(hi-lo)*u;
                float reach=MathF.Max(0,MathF.Sin(u*MathF.PI));
                var (p,radial)=Surface(Turn(t)+reach*arc);
                var point=p+axis*(width+t*run);
                float g=width*(.09f+.31f*reach*reach);
                for(int j=-1;j<=1;j++)
                {
                    var v=point+radial*(j==0?Math.Min(g,3.9f):.25f)+axis*(g*j);
                    int a=GrowthPoint(mesh,v,radial+axis*j,j==0?shell:root,MembraneUvOffset+t,j==0?.78f:.16f);
                    if (i>0 && j>-1) GrowthQuad(mesh,a-4,a-3,a,a-1);
                }
                if(i==count/2 && greenery>.55f && radius>=23 && length>=147)
                {
                    var tangent=Vector3.Cross(radial,axis);
                    for(int j=-1;j<=1;j++)
                    {
                        float size=j==0 ? 3.17f : rng.Range(1.54f,2.27f);
                        var seat=point+tangent*(j*4.3f)+axis*(side*(g+size*.4f))+radial*.38f;
                        AddPod(mesh,seat,tangent,axis,radial,size,size*1.48f,new(.99f,.16f,.03f,1),6);
                    }
                }
            }
        }
    }
}
