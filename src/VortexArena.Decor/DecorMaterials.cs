using System.Numerics;

namespace VortexArena.Decor;

// Serialized in VDEC1. Zero preserves a theme's own finish without a generated layer.
public enum DecorMaterialSet : byte { None, Alloy, Verdigris, Travertine, Slate, Ice, Cedar, Porcelain, Chitin }

/// <summary>Linear colour + metalness and tangent normal XY + height + roughness. Both maps
/// derive from the same periodic relief, including at the wrap, before mip generation.</summary>
public sealed record DecorMaterials(int Size, byte[] ColorMetal, byte[] NormalHeightRough)
{
    public static DecorMaterialSet Select(string theme, SurfaceRole role)
    {
        bool paving = role is SurfaceRole.Floor or SurfaceRole.Ramp or SurfaceRole.StairTread or SurfaceRole.FloorTrim;
        return theme switch
        {
            "brassworks" or "foundry" or "undercity" => paving ? DecorMaterialSet.Alloy : DecorMaterialSet.Verdigris,
            "orbital_station" or "installation" => paving ? DecorMaterialSet.Porcelain : DecorMaterialSet.Alloy,
            "deco_tower" or "neon_district" => paving ? DecorMaterialSet.Alloy : DecorMaterialSet.Porcelain,
            "tideglass" or "salt_palace" => paving ? DecorMaterialSet.Travertine : DecorMaterialSet.Ice,
            "frozen_keep" => paving ? DecorMaterialSet.Ice : DecorMaterialSet.Slate,
            "canopy_lab" => paving ? DecorMaterialSet.Slate : DecorMaterialSet.Porcelain,
            "dojo" => paving ? DecorMaterialSet.Slate : DecorMaterialSet.Cedar,
            "hive" => DecorMaterialSet.Chitin,
            "void_platforms" => paving ? DecorMaterialSet.Alloy : DecorMaterialSet.Slate,
            "infernal" or "elder_runic" => paving ? DecorMaterialSet.Verdigris : DecorMaterialSet.Slate,
            "cathedral" or "jungle_ruin" or "sun_temple" or "stone_keep" =>
                paving ? DecorMaterialSet.Slate : DecorMaterialSet.Travertine,
            _ => DecorMaterialSet.None
        };
    }

    private static float Unit(float x) => Math.Clamp(x, 0, 1);
    private static byte Encode(float x) => (byte)(Unit(x) * 255 + .5f);
    internal static float Hash(int x, int y)
    {
        uint v = unchecked((uint)x * 0x9e3779b1 ^ (uint)y * 0x85ebca77);
        v ^= v >> 16;
        v = unchecked(v * 0x7feb352d);
        v ^= v >> 15;
        return (v & 65535) / 65535f;
    }

    // Integer frequencies make the warped coordinates periodic in both directions.
    internal static float Noise(float u, float v, int nx, int ny)
    {
        float x = u * nx, y = v * ny;
        int i = (int)MathF.Floor(x), j = (int)MathF.Floor(y);
        x -= i;
        y -= j;
        int a = (i % nx + nx) % nx, b = (j % ny + ny) % ny;
        int c = (a + 1) % nx, d = (b + 1) % ny;
        x *= x * (3 - 2 * x);
        y *= y * (3 - 2 * y);
        return (Hash(a, b) * (1 - x) + Hash(c, b) * x) * (1 - y) + (Hash(a, d) * (1 - x) + Hash(c, d) * x) * y;
    }

    public static DecorMaterials Generate(DecorMaterialSet set)
    {
        if (set == DecorMaterialSet.None || !Enum.IsDefined(set)) throw new ArgumentOutOfRangeException(nameof(set));
        const int size = 512;
        var color = new byte[size * size * 4];
        var packed = new byte[color.Length];
        var heights = new float[size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int p = y * size + x;
                float u = x / (float)size, v = y / (float)size;
                float warp = Noise(u, v, 5, 4) - .5f;
                float cloud = Noise(u + warp * .12f, v, 10, 9);
                float grit = Noise(u, v, 115, 131);
                float pores = Unit((grit - .71f) * 5);
                float grain = Hash(x, y) - .5f;
                float strata = v + warp * .08f + cloud * .023f + grit * .0016f;
                float band = Noise(u, strata, 6, 59);
                float vein = Unit(1 - MathF.Abs(cloud + warp * .31f + .03f * grit - .53f) * 24);
                float h, rough, metal = 0;
                Vector3 pigment;
                switch (set)
                {
                    case DecorMaterialSet.Alloy:
                        float lathe = Noise(u, v, 7, 244);
                        float score = Unit((Noise(u, v, 3, 163) - .83f) * 9);
                        h = .47f + .13f * lathe - .25f * score + grain * .05f;
                        pigment = new Vector3(.66f, .75f, .82f) * (.75f + lathe * .38f - .52f * score);
                        rough = .43f + .21f * cloud - .22f * lathe + .23f * score;
                        metal = .83f - score * .5f;
                        break;
                    case DecorMaterialSet.Verdigris:
                        float oxide = Unit((cloud + .38f * grit - .74f) * 6);
                        h = .42f + .18f * oxide + .19f * Noise(u, v, 39, 41) - pores * .14f;
                        pigment = Vector3.Lerp(new(.96f, .66f, .37f), new(.21f, .49f, .46f), oxide);
                        rough = .32f + .51f * oxide + .1f * grit;
                        metal = .81f * (1 - oxide);
                        break;
                    case DecorMaterialSet.Travertine:
                        float pit = pores * Unit((.68f - band) * 4);
                        h = .4f + .21f * band + .08f * grit - .35f * pit;
                        pigment = Vector3.Lerp(new(.46f, .32f, .22f), new(.99f, .93f, .79f), band) * (1 - .55f * pit);
                        rough = .85f - .23f * band + pit * .14f;
                        break;
                    case DecorMaterialSet.Slate:
                        float flake = MathF.Floor((cloud + band * .34f) * 6) / 6;
                        h = .26f + .38f * flake - .19f * vein + grit * .06f;
                        pigment = new Vector3(.67f, .75f, .81f) * (.53f + flake * .62f - vein * .42f);
                        rough = .86f - .31f * flake + vein * .15f;
                        break;
                    case DecorMaterialSet.Ice:
                        float frost = Unit((warp + grit * .26f - .2f) * 5);
                        h = .55f - .28f * vein + .11f * frost + .03f * band;
                        pigment = Vector3.Lerp(new(.33f, .58f, .75f), Vector3.One, Unit(vein * 1.6f + frost * .71f));
                        rough = .19f + frost * .49f + vein * .24f;
                        break;
                    case DecorMaterialSet.Cedar:
                        float rings = .5f + .5f * MathF.Sin(MathF.Tau * (strata * 22 + .58f * cloud));
                        float fiber = Noise(u, strata, 8, 182);
                        h = .33f + .16f * rings + .17f * fiber;
                        pigment = Vector3.Lerp(new(.38f, .18f, .10f), new(1, .75f, .48f), .7f * rings + .3f * fiber);
                        rough = .65f - .21f * fiber + .12f * rings;
                        break;
                    case DecorMaterialSet.Porcelain:
                        float crazing = vein * Unit((grit + .45f) * .8f);
                        h = .48f + .08f * cloud - .18f * crazing + .02f * grit;
                        pigment = Vector3.Lerp(new(.91f, .91f, .87f), new(.35f, .27f, .18f), crazing);
                        rough = .24f + .08f * cloud + crazing * .39f;
                        break;
                    default: // Overlapping longitudinal scales with a raised leading lip.
                        float row = v * 14 + warp * .43f;
                        float shell = .5f + .5f * MathF.Cos(MathF.Tau * (u * 9 + row * .5f));
                        float ridge = row - .46f * shell;
                        ridge -= MathF.Floor(ridge);
                        h = .23f + .29f * shell + .21f * ridge + .05f * grit;
                        pigment = Vector3.Lerp(new(.43f, .19f, .18f), new(.98f, .85f, .56f), Unit(h + ridge * .24f));
                        rough = .72f - .39f * shell;
                        break;
                }
                heights[p] = Unit(h);
                pigment *= .89f + grain * .16f + .22f * cloud;
                color[4 * p] = Encode(pigment.X);
                color[4 * p + 1] = Encode(pigment.Y);
                color[4 * p + 2] = Encode(pigment.Z);
                color[4 * p + 3] = Encode(metal);
                packed[4 * p + 2] = Encode(h);
                packed[4 * p + 3] = Encode(rough + grain * .07f);
            }
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int p = y * size + x;
                float dx = heights[y * size + (x + size - 1) % size] - heights[y * size + (x + 1) % size];
                float dy = heights[((y + size - 1) % size) * size + x] - heights[((y + 1) % size) * size + x];
                var n = Vector3.Normalize(new Vector3(dx, dy, .38f));
                packed[p * 4] = Encode(n.X * .5f + .5f);
                packed[p * 4 + 1] = Encode(n.Y * .5f + .5f);
            }
        return new(size, color, packed);
    }
}
