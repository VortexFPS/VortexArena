using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    public static bool IsScatterProp(string? id) => id?.ToLowerInvariant() is
        "autumn_drift" or "forest_litter" or "rubble_fan" or "workshop_spill" or "spore_litter";

    internal static DecorMeshData GenerateScatter(string id, Vector3 center, Vector3 normal, float width,
        int seed, string material, DecorColorGrade grade, Func<Vector3, float, bool> supported, string theme)
    {
        var mesh = new DecorMeshData { MaterialName = material, ColorGrade = grade };
        OrthonormalizePropBasis(normal, Vector3.UnitZ, out var right, out var forward, out var up);
        var rng = new DecorRng(seed ^ StringHashOrdinal(id));
        BuildScatter(mesh, id.ToLowerInvariant(), center, right, forward, up, 1, width, supported, ref rng, theme);
        mesh.RecalculateBounds();
        return mesh;
    }

    // A few large fragments sit near the source. Smaller chips fan out along the
    // wall and occasionally skip beyond the pile. Check each footprint separately.
    private static void BuildScatter(DecorMeshData mesh, string id, Vector3 o, Vector3 r, Vector3 f, Vector3 u,
        float s, float width, Func<Vector3, float, bool>? supported, ref DecorRng rng, string theme = "")
    {
        Span<Vector3> placed = stackalloc Vector3[48];
        Span<float> radii = stackalloc float[48];
        bool leaves = id is "autumn_drift" or "forest_litter";
        // Autumn drifts spread farther out onto wide, verified seats. Leave
        // narrow toes and the freestanding editor preview at their small size.
        bool drift = id == "autumn_drift" && supported != null && width >= 72;
        float depth = (drift ? 31 : 11) * s;
        int count = (int)(drift ? rng.Range(37, 48) : leaves ? rng.Range(13, 20) : rng.Range(17, 26));
        int accepted = 0;
        float bias = rng.Range(-.56f, .56f);
        float strength = rng.Range(.83f, 1);
        float breeze = rng.Range(-MathF.PI, MathF.PI);
        var tint = theme switch
        {
            "stone_keep" or "infernal" => new Vector4(1f, .58f, .38f, 1),
            "salt_palace" or "sun_temple" => new Vector4(1, .82f, .51f, 1),
            "cathedral" or "elder_runic" => new Vector4(.78f, .79f, .89f, 1),
            _ => Vector4.One,
        };

        for (int i = 0; i < count; i++)
        {
            float t = i / (count - 1f);
            float radius = s * strength * rng.Range(.78f, 1) *
                (drift ? 14 - 9 * t : leaves ? 10 - 6 * t : 1 + 8.6f * (1 - t) * (1 - t));
            if (id == "workshop_spill") radius *= i < 3 ? .71f : .60f;
            if (id == "spore_litter") radius *= .65f;
            for (int attempt = 0; attempt < (drift ? 11 : 6); attempt++)
            {
                float scatter = rng.Range(-1, 1) * (.22f + .78f * t);
                float x = (width * .5f - radius) * Math.Clamp(scatter + bias, -1, 1);
                float y = rng.Range(-1, 1) * (depth - radius);
                // Keep the inspector anchor on the originating fragment. Debris
                // can fan to either side, subject to local support and wind bias.
                if (i == 0)
                {
                    x = scatter * radius;
                    y *= .08f;
                }
                // A gust piles worn leaves against the larger ones, then
                // carries a handful of light leaves out beyond the main drift.
                if (i > 3 && accepted > 0 && attempt < (drift ? 8 : 3))
                {
                    int near = (int)(rng.NextUInt() % accepted);
                    float yaw = rng.Range(0, MathF.Tau);
                    float d = (radius + radii[near]) * (drift ? rng.Range(.83f, 1.13f) : rng.Range(1.09f, 1.52f));
                    x = Vector3.Dot(placed[near] - o, r) + d * MathF.Cos(yaw);
                    y = Vector3.Dot(placed[near] - o, f) + d * MathF.Sin(yaw);
                    if (MathF.Abs(x) + radius > width * .5f || MathF.Abs(y) + radius > depth) continue;
                }
                var p = o + r * x + f * y;
                bool overlap = false;
                for (int j = 0; j < accepted; j++)
                {
                    // The pointed lobes can interleave, while the two creases
                    // that rest on the floor still occupy separate seats.
                    float gap = (radii[j] + radius) * (drift ? .83f : 1) + .2f * s;
                    if (Vector3.DistanceSquared(p, placed[j]) < gap * gap) { overlap = true; break; }
                }
                if (overlap || supported != null && !supported(p, radius)) continue;
                placed[accepted] = p;
                radii[accepted++] = radius;
                break;
            }
        }

        for (int i = 0; i < accepted; i++)
        {
            float yaw = leaves && i % 4 != 0 ? breeze + rng.Range(-1.1f, 1.1f) : rng.Range(0, MathF.Tau);
            Vector3 a = r * MathF.Cos(yaw) + f * MathF.Sin(yaw);
            Vector3 b = Vector3.Cross(u, a);
            float radius = radii[i];
            Vector3 p = placed[i];
            switch (id)
            {
                case "rubble_fan" when theme is "sun_temple" or "salt_palace" && i == 0 && radius > s * 4:
                    AddSandDrift(mesh, p, a, b, u, radius, s, ref rng);
                    break;
                case "workshop_spill" when i < 3:
                    AddFastener(mesh, p, a, b, u, radius, i == 0 || rng.NextFloat() < .5f);
                    break;
                case "autumn_drift":
                    AddFallenLeaf(mesh, p, a, b, u, radius, true, ref rng);
                    break;
                case "forest_litter" when i % 3 != 0:
                    AddFallenLeaf(mesh, p, a, b, u, radius, false, ref rng);
                    break;
                case "forest_litter" when i == 0:
                    AddUnderstory(mesh, p, a, b, u, radius, ref rng);
                    break;
                case "spore_litter" when i < 5:
                    AddPod(mesh, p, a, b, u, radius * .61f, radius * rng.Range(.85f, 1.08f),
                        Vector4.Lerp(new(.76f, .12f, .042f, 1), new(1, .34f, .08f, 1), rng.NextFloat()), 6);
                    // A dark fluted calyx gives each fallen spore a broad
                    // ground contact without borrowing space from its neighbours.
                    for (int k = 0; k < 6; k++)
                    {
                        float angle = k * (MathF.Tau / 6);
                        var radial = a * MathF.Cos(angle) + b * MathF.Sin(angle);
                        var side = Vector3.Cross(u, radial) * (.29f * radius);
                        var foot = p + radial * (.87f * radius);
                        var shoulder = p + (u * (k % 2 == 0 ? .42f : .23f) + radial * .58f) * radius;
                        var n = SafeNormalize(radial + u, u);
                        var skin = new Vector4(.28f, .046f, .024f, 1);
                        AddTriangle(mesh, foot - side, foot + side, shoulder, n, n, n, Vector2.Zero,
                            Vector2.UnitX, Vector2.UnitY, skin, skin, new(.91f,.34f,.13f,1));
                    }
                    break;
                default:
                    AddFragment(mesh, p, a, b, u, radius, s, id, tint, ref rng);
                    break;
            }
        }
    }

    // A tuft in the lee of a stone occupies a verified seat. Blend the dust
    // with the existing floor plane in the footprint pass. A separate raised
    // sheet leaves an obvious edge where it touches the original floor.
    private static void AddSandDrift(DecorMeshData m, Vector3 p, Vector3 a, Vector3 b, Vector3 u,
        float radius, float scale, ref DecorRng rng)
    {
        Vector3 root = p - b * (radius * .14f);
        var gold = new Vector4(.92f,.57f,.21f,1);
        int blades = (int)rng.Range(6,11);
        for (int j = 0; j < blades; j++)
        {
            float t = j * 2.39996f + rng.Range(-.2f,.2f);
            Vector3 outwards = a * MathF.Cos(t) + b * MathF.Sin(t);
            Vector3 tangent = Vector3.Cross(outwards, u);
            float length = rng.Range(3.6f,6.84f) * scale;
            Vector3 top = root + outwards * (radius * rng.Range(.32f,.71f)) + u * length;
            Vector3 knee = Vector3.Lerp(root, top, .42f) + u * (.23f * length);
            Vector4 tip = Vector4.Lerp(gold, new(.95f,.86f,.65f,1), rng.NextFloat());
            var lower = tangent * (.24f * scale);
            var upper = tangent * (.19f * scale);
            var normal = Vector3.Normalize(-outwards + .33f*u);
            // Show the dry leaf from either side even when batched with opaque stone.
            for (int side=-1;side<=1;side+=2)
            {
                var n = normal*side;
                AddFlatQuad(m, root-lower*side, root+lower*side, knee+upper*side, knee-upper*side,
                    n, Vector2.Zero,Vector2.UnitX,Vector2.One,Vector2.UnitY,gold);
                AddTriangle(m, knee-upper*side,knee+upper*side,top,n,n,n,
                    Vector2.Zero,Vector2.UnitX,Vector2.UnitY,gold,gold,tip);
            }
        }
    }

    // Curl each lobe away from one grounded crease. The maple silhouette has
    // pronounced notches. Broad understory leaves have continuous margins.
    private static void AddFallenLeaf(DecorMeshData mesh, Vector3 p, Vector3 a, Vector3 b, Vector3 up,
        float radius, bool maple, ref DecorRng rng)
    {
        Vector4 color = maple
            ? Vector4.Lerp(new(.68f, .045f, .025f, 1), new(1, .63f, .07f, 1), rng.NextFloat())
            : Vector4.Lerp(new(.14f, .38f, .05f, 1), new(.78f, .66f, .16f, 1), rng.NextFloat());
        if (!maple && rng.NextFloat() < .21f) color = new(.84f, .075f, .031f, 1);
        float curl = rng.Range(.09f, .39f);
        float width = maple ? rng.Range(.74f, .98f) : rng.Range(.33f, .59f);
        int half = maple ? 12 : 6;
        var crease = p - b * (.36f * radius);
        // Trace each side from tip to stalk. The paired points alongside
        // each main lobe give the maple a serrated, uneven silhouette.
        ReadOnlySpan<float> lobes = [1, .64f, .44f, .57f, .94f, .58f, .38f, .51f, .77f, .5f, .46f, .56f, .62f];
        for (int sign = -1; sign <= 1; sign += 2)
        {
            Vector3 prev = p + (b + up * curl) * radius;
            Vector2 prevUv = new(2, 1);
            for (int i = 1; i <= half; i++)
            {
                float theta = i * MathF.PI / half;
                float length = i == half ? .62f : maple ? lobes[i] * rng.Range(.82f, 1.04f) : rng.Range(.79f, .98f);
                float x = sign * MathF.Sin(theta) * length * width;
                float y = MathF.Cos(theta) * length;
                var next = p + (a * x + b * y + up * (.035f + curl *
                    (MathF.Abs(x) + MathF.Max(0, y) * y))) * radius;
                var n = SafeNormalize(Vector3.Cross(next - crease, prev - crease) * sign, up);
                var rim = color * (sign < 0 ? new Vector4(.78f,.59f,.53f,1) : new Vector4(1,.91f,.66f,1));
                var nextUv = new Vector2(2 + .46f * x, (y + .62f) / 1.62f);
                AddTriangle(mesh, crease, prev, next, n, n, n, new(2, .16f), prevUv, nextUv, color, rim, rim);
                prev = next;
                prevUv = nextUv;
            }
        }
        var basePt = p - b * (.62f * radius) + up * (.035f * radius);
        AddGrowthStrip(mesh, basePt, p - b * (.98f * radius), up, radius * .034f, radius * .02f, color);
    }

    // Both pieces have a genuine through-hole. A nut has six flats and a
    // chamfered shoulder, a washer has a round rim and much less thickness.
    private static void AddFastener(DecorMeshData mesh, Vector3 p, Vector3 a, Vector3 b, Vector3 up,
        float radius, bool nut)
    {
        int sides = nut ? 6 : 10;
        float height = radius * (nut ? .69f : .18f);
        float bore = radius * (nut ? .46f : .55f);
        var top = p + up * height;
        var shoulder = p + up * (height * .8f);
        Vector4 steel = nut ? new(.325f, .38f, .43f, 1) : new(.46f, .219f, .059f, 1);
        Vector3 Direction(int i) => a * MathF.Cos(MathF.Tau * i / sides) + b * MathF.Sin(MathF.Tau * i / sides);
        // Distinguish flats, polished bevel, annulus and the recessed bore.
        // UV spans one face in the circumferential direction.
        void Band(Vector3 start, Vector3 end, float lo, float hi, Vector3 n, Vector4 c, Vector3 x, Vector3 y, float tag)
            => AddFlatQuad(mesh, start + x * lo, start + y * lo, end + y * hi, end + x * hi,
                n, Vector2.Zero, Vector2.UnitX, Vector2.One, Vector2.UnitY, c with { W = tag });
        for (int i = 0; i < sides; i++)
        {
            Vector3 x = Direction(i), y = Direction((i + 1) % sides);
            var outward = Vector3.Normalize(x + y);
            float rim = radius * (nut ? .86f : .96f);
            Band(p, shoulder, radius, radius, outward, steel * new Vector4(.55f, .54f, .51f, 1), x, y,.125f);
            Band(shoulder, top, radius, rim, up + outward, Vector4.Lerp(steel, Vector4.One, .32f), x, y,.25f);
            Band(top, top, rim, bore, up, steel, x, y,.375f);
            Band(top, p, bore, bore, -outward, new(.058f, .055f, .063f, 1), x, y,nut ? .5f : .625f);
        }
    }

    private static void AddUnderstory(DecorMeshData mesh, Vector3 p, Vector3 a, Vector3 b, Vector3 up,
        float radius, ref DecorRng rng)
    {
        // Interleave outward, fallen blades and younger leaves that have yet to unfurl.
        for (int j = 0; j < 9; j++)
        {
            float angle = j * 2.39996f;
            var radial = a * MathF.Cos(angle) + b * MathF.Sin(angle);
            float span = rng.Range(.61f, .97f) * radius;
            float height = radius * rng.Range(.22f, .65f);
            var width = Vector3.Cross(radial, up) * (span * .16f);
            var mid = p + radial * (.55f * span) + up * height;
            var tip = p + radial * span + up * (height * rng.Range(.22f, .79f));
            var green = Vector4.Lerp(new(.085f,.22f,.023f,1), new(.45f,.59f,.022f,1), rng.NextFloat());
            var pale = Vector4.Lerp(green, new(.94f, .89f, .22f, 1), .37f);
            // Ground litter uses its own stationary leaf projection. Planted
            // blades share the normalized base-to-tip UVs of the live foliage.
            Vector2 Leaf(float t, float across) => mesh.IsSoft
                ? new(LeafUvOffset + t, .5f + across) : new(2 + across, t);
            AddTriangle(mesh, p, mid - width, mid + width, up - radial, up, up,
                Leaf(0, 0), Leaf(.5f, -.3f), Leaf(.5f, .3f), green, green, pale);
            AddTriangle(mesh, mid - width, mid + width, tip, up, up, up + radial,
                Leaf(.5f, -.3f), Leaf(.5f, .3f), Leaf(1, 0), green, pale, pale);
        }
    }

    private static void AddFragment(DecorMeshData mesh, Vector3 p, Vector3 a, Vector3 b, Vector3 up,
        float radius, float scale, string id, Vector4 tint, ref DecorRng rng)
    {
        bool moss = id == "forest_litter";
        bool pod = id == "spore_litter";
        var color = id switch
        {
            "forest_litter" => new Vector4(.24f, .48f, .09f, 1),
            "spore_litter" => new Vector4(.47f, .18f, .09f, 1),
            "workshop_spill" => Vector4.Lerp(new(.23f,.21f,.17f,1), new(.57f,.59f,.63f,1), rng.NextFloat()),
            _ => tint * Vector4.Lerp(new(.19f, .16f, .15f, 1), new(.68f, .62f, .52f, 1), rng.NextFloat()),
        };
        float height = radius * (pod ? .78f : moss ? .29f : rng.Range(.26f, .72f));
        float width = rng.Range(.4f, .94f);
        bool chip = radius < 2.34f * scale;
        int sides = chip ? 4 : (int)rng.Range(5, 7);
        var highlight = Vector4.Lerp(color, Vector4.One, pod || moss ? .04f : .15f);
        var baseTint = color * new Vector4(.54f, .51f, .48f, 1);
        var peak = p + up * height + a * (radius * rng.Range(-.21f, .21f));
        Span<Vector3> ring = stackalloc Vector3[7];
        Span<Vector3> shoulder = stackalloc Vector3[7];
        for (int i = 0; i < sides; i++)
        {
            float angle = MathF.Tau * (i + rng.Range(-.13f, .13f)) / sides;
            var delta = (a * MathF.Cos(angle) + b * (MathF.Sin(angle) * width)) * radius * rng.Range(.78f, 1);
            ring[i] = p + delta;
            // Reserve space for the fruiting stalk at the edge of a moss pad.
            float taper = pod ? .53f : rng.Range(.63f, moss ? .87f : .96f);
            shoulder[i] = p + delta * taper + up * (height * rng.Range(.43f, .85f));
        }
        for (int i = 0; i < sides; i++)
        {
            int j = (i + 1) % sides;
            var n = Vector3.Normalize(ring[i] + ring[j] - p * 2);
            if (!chip)
                AddFlatQuad(mesh, ring[i], ring[j], shoulder[j], shoulder[i], n,
                    Vector2.Zero, Vector2.UnitX, Vector2.One, Vector2.UnitY, baseTint);
            var x = chip ? ring[i] : shoulder[i];
            var y = chip ? ring[j] : shoulder[j];
            var facet = SafeNormalize(Vector3.Cross(y - x, peak - x), up);
            AddTriangle(mesh, x, y, peak, facet, facet, facet,
                Vector2.Zero, Vector2.UnitX, Vector2.One, color, color, highlight);
            if (moss && i % 2 == 0)
                AddGrowthStrip(mesh, shoulder[i], shoulder[i] + up * (radius * .48f), b, radius * .09f, .02f, color);
        }
    }
}
