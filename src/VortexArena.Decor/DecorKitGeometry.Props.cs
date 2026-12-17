using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    public static bool IsOrganicProp(string? id) => id?.ToLowerInvariant() is
        "hanging_vines" or "ivy_patch" or "moss_clump" or "fern_cluster"
        or "alien_tendrils" or "spider_web" or "grass_tuft" or "spore_cluster";

    public static bool IsSoftProp(string? propId) => IsOrganicProp(propId)
        || propId?.ToLowerInvariant() is "wall_banner" or "ceiling_pendant";

    /// <summary>
    /// Generate a stylized low-poly procedural prop, lighting fixture, or soft foliage cluster mesh
    /// requiring zero external model files.
    /// </summary>
    /// <param name="propId">One of <see cref="PropIds"/>.</param>
    /// <param name="origin">World placement origin (wall mount point, ceiling anchor, or floor base center).</param>
    /// <param name="forward">Primary outward facing vector (away from host wall for wall props).</param>
    /// <param name="up">Local vertical up vector (typically world +Z).</param>
    /// <param name="scale">Uniform scale factor (for greenery, scaled cleanly by the Greenery dial; clamped &gt;= 0.1).</param>
    /// <param name="seed">Deterministic PRNG seed for subtle organic variation in foliage and stacks.</param>
    /// <param name="materialName">Material assigned to the returned mesh.</param>
    /// <param name="colorGrade">Optional colour grading attached to the mesh.</param>
    /// <param name="hangingSize">Optional measured width and available drop in world units for hanging growth.</param>
    /// <param name="splitLeaves">Grow a tropical split-leaf vine instead of a heart-leaf vine.</param>
    /// <param name="crestClearance">Measured free height above an exposed planted ledge.</param>
    /// <param name="fixtureTheme">Fitted lantern family for a themed ceiling fixture.</param>
    public static DecorMeshData GenerateProp(
        string propId,
        Vector3 origin,
        Vector3 forward,
        Vector3 up,
        float scale = 1f,
        int seed = 0,
        string materialName = "",
        DecorColorGrade? colorGrade = null,
        Vector2? hangingSize = null,
        bool splitLeaves = false,
        float crestClearance = 0,
        string fixtureTheme = "")
    {
        if (!IsKnownProp(propId))
            throw new ArgumentException($"Unknown prop id '{propId}'.", nameof(propId));

        var mesh = new DecorMeshData
        {
            MaterialName = materialName ?? string.Empty,
            ColorGrade = colorGrade ?? DecorColorGrade.Identity,
            IsSoft = IsSoftProp(propId),
            IsGlass = false,
        };

        if (!float.IsFinite(scale) || scale <= 0f
            || !float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z))
        {
            return mesh;
        }

        float s = Math.Clamp(scale, 0.1f, 8f);
        float uv = 1f / (64f * s);
        OrthonormalizePropBasis(forward, up, out Vector3 r, out Vector3 f, out Vector3 u);
        var rng = new DecorRng(seed ^ StringHashOrdinal(propId));

        switch (propId.ToLowerInvariant())
        {
            // Lighting fixtures (8)
            case "torch_sconce":
                BuildTorchSconce(mesh, origin, r, f, u, s, uv);
                break;
            case "wall_lamp_tech":
                BuildWallLampTech(mesh, origin, r, f, u, s, uv);
                break;
            case "ceiling_pendant":
                if (!BuildCagedLantern(mesh, origin, r, f, u, s, uv, fixtureTheme))
                    BuildCeilingPendant(mesh, origin, r, f, u, s, uv);
                break;
            case "neon_strip":
                BuildNeonStrip(mesh, origin, r, f, u, s, uv);
                break;
            case "brazier":
                BuildBrazier(mesh, origin, r, f, u, s, uv);
                break;
            case "glow_rune":
                BuildGlowRune(mesh, origin, r, f, u, s, uv);
                break;
            case "steampunk_lantern":
                BuildSteampunkLantern(mesh, origin, r, f, u, s, uv);
                break;
            case "bio_pod_lamp":
                BuildBioPodLamp(mesh, origin, r, f, u, s, uv);
                break;

            // Architecture & clutter props (9)
            case "wall_banner":
                BuildWallBanner(mesh, origin, r, f, u, s, uv);
                break;
            case "crate_box":
                BuildCrateBox(mesh, origin, r, f, u, 32f * s, uv);
                break;
            case "crate_stack":
                BuildCrateStack(mesh, origin, r, f, u, s, uv, ref rng);
                break;
            case "barrel_cyl":
                BuildBarrelCyl(mesh, origin, r, f, u, s, uv);
                break;
            case "steam_gauge":
                BuildSteamGauge(mesh, origin, r, f, u, s, uv);
                break;
            case "vent_grate":
                BuildVentGrate(mesh, origin, r, f, u, s, uv);
                break;
            case "console_panel":
                BuildConsolePanel(mesh, origin, r, f, u, s, uv);
                break;
            case "pipe_valve":
                BuildPipeValve(mesh, origin, r, f, u, s, uv);
                break;
            case "rune_tablet":
                BuildRuneTablet(mesh, origin, r, f, u, s, uv);
                break;

            case string id when IsScatterProp(id):
                BuildScatter(mesh, id, origin, r, f, u, s, 112 * s, null, ref rng, fixtureTheme);
                break;

            case "hanging_vines":
            case "alien_tendrils":
            case "spider_web":
                Vector2 extent = hangingSize ?? new Vector2(96, 112) * s;
                if (!float.IsFinite(extent.X) || !float.IsFinite(extent.Y) || extent.X < 18 * s || extent.Y < 14 * s)
                    return mesh;
                if (propId.Equals("spider_web", StringComparison.OrdinalIgnoreCase))
                    BuildWeb(mesh, origin, r, f, u, s, extent, ref rng);
                else if (propId.Equals("alien_tendrils", StringComparison.OrdinalIgnoreCase))
                    BuildBroodNest(mesh, origin, r, f, u, s, extent, ref rng);
                else
                    BuildCurtain(mesh, origin, r, f, u, s, extent, splitLeaves,
                        float.IsFinite(crestClearance) ? Math.Clamp(crestClearance, 0, 96) : 0, ref rng);
                break;
            case "spore_cluster":
                BuildSporeCluster(mesh, origin, r, f, u, s, uv, ref rng);
                break;
            case "grass_tuft":
                BuildGrass(mesh, origin, r, f, u, s, ref rng);
                break;
            case "moss_clump":
                BuildMossClump(mesh, origin, r, f, u, s, uv, ref rng);
                break;
            case "ivy_patch":
                BuildIvyPatch(mesh, origin, r, f, u, s, uv, ref rng);
                break;
            case "fern_cluster":
                BuildFernCluster(mesh, origin, r, f, u, s, uv, ref rng);
                break;
        }

        mesh.RecalculateBounds();
        return mesh;
    }

    // =============================================================================================
    //  Lighting Fixtures
    // =============================================================================================

    private static void BuildTorchSconce(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 iron = new(0.32f, 0.30f, 0.30f, 1f);
        Vector4 wood = new(0.48f, 0.32f, 0.20f, 1f);
        Vector4 flame = new(1.00f, 0.72f, 0.24f, 1f);

        // Shield wall backplate
        AddBox(mesh, o, r, f, u, -4f * s, 4f * s, 0f, 2f * s, -12f * s, 6f * s, uv, iron);
        // Horizontal bracket arm + collar ring
        AddBox(mesh, o, r, f, u, -1.6f * s, 1.6f * s, 2f * s, 9f * s, -4f * s, -1f * s, uv, iron);
        AddBox(mesh, o, r, f, u, -3.2f * s, 3.2f * s, 6.5f * s, 11.5f * s, -4.5f * s, -0.5f * s, uv, iron);

        // Tapered wooden torch shaft tilted slightly outward from wall
        Vector3 shaftAxis = Vector3.Normalize(u * 0.94f + f * 0.34f);
        Vector3 shaftFwd = Vector3.Normalize(Vector3.Cross(u, r));
        Vector3 shaftRadY = Vector3.Normalize(Vector3.Cross(shaftAxis, r));
        Vector3 shaftBase = o + f * (7.5f * s) - u * (11f * s);
        AddPrism(mesh, shaftBase, r, shaftRadY, shaftAxis, 1.4f * s, 2.8f * s, 19f * s, 6, uv, wood, smoothNormals: false);

        // Flared iron ember cup at top of torch
        Vector3 cupBase = shaftBase + shaftAxis * (18f * s);
        AddPrism(mesh, cupBase, r, shaftRadY, shaftAxis, 2.8f * s, 4.4f * s, 4f * s, 6, uv, iron, smoothNormals: false);

        // Multi-faceted flame tip (cone rising from ember cup)
        Vector3 flameBase = cupBase + shaftAxis * (3.8f * s);
        AddPrism(mesh, flameBase, r, shaftFwd, u, 3.4f * s, 0f, 11f * s, 6, uv, flame, smoothNormals: true, capBottom: true, capTop: false);
    }

    private static void BuildWallLampTech(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 housing = new(0.38f, 0.42f, 0.48f, 1f);
        Vector4 glow = new(0.82f, 0.96f, 1.00f, 1f);

        // Armored bulkhead mounting frame
        AddBox(mesh, o, r, f, u, -10f * s, 10f * s, 0f, 2.5f * s, -5f * s, 5f * s, uv, housing);
        AddBox(mesh, o, r, f, u, -10f * s, -7.5f * s, 2.5f * s, 6f * s, -5f * s, 5f * s, uv, housing);
        AddBox(mesh, o, r, f, u, 7.5f * s, 10f * s, 2.5f * s, 6f * s, -5f * s, 5f * s, uv, housing);

        // Glowing central diffuser lens
        AddBox(mesh, o, r, f, u, -7.5f * s, 7.5f * s, 2.2f * s, 5.2f * s, -3.2f * s, 3.2f * s, uv, glow);

        // Top & bottom protective guard bars
        AddBox(mesh, o, r, f, u, -8f * s, 8f * s, 5.2f * s, 6.4f * s, 2.8f * s, 4.2f * s, uv, housing);
        AddBox(mesh, o, r, f, u, -8f * s, 8f * s, 5.2f * s, 6.4f * s, -4.2f * s, -2.8f * s, uv, housing);
    }

    private static void BuildCeilingPendant(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 metal = new(0.35f, 0.35f, 0.38f, 1f);
        Vector4 glow = new(1.00f, 0.92f, 0.72f, 1f);
        Vector3 down = -u;

        // Ceiling canopy cone hanging downward from origin (ceiling anchor)
        AddPrism(mesh, o, r, f, down, 6f * s, 2.4f * s, 4f * s, 8, uv, metal, smoothNormals: false);
        // Suspension rod
        AddPrism(mesh, o + down * (4f * s), r, f, down, 1.1f * s, 1.1f * s, 22f * s, 6, uv, metal, smoothNormals: true);
        // Flared octagonal lamp shade
        AddPrism(mesh, o + down * (24f * s), r, f, down, 4f * s, 13f * s, 9f * s, 8, uv, metal, smoothNormals: false);
        // Glowing inner lantern bulb
        AddPrism(mesh, o + down * (30f * s), r, f, down, 5.5f * s, 2.5f * s, 5.5f * s, 8, uv, glow, smoothNormals: true);
    }

    private static void BuildNeonStrip(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 rail = new(0.24f, 0.26f, 0.30f, 1f);
        Vector4 neon = new(0.40f, 0.92f, 1.00f, 1f);

        // Backing channel + end caps
        AddBox(mesh, o, r, f, u, -24f * s, 24f * s, 0f, 1.8f * s, -2.4f * s, 2.4f * s, uv, rail);
        AddBox(mesh, o, r, f, u, -24f * s, -21.5f * s, 1.8f * s, 4.5f * s, -2.4f * s, 2.4f * s, uv, rail);
        AddBox(mesh, o, r, f, u, 21.5f * s, 24f * s, 1.8f * s, 4.5f * s, -2.4f * s, 2.4f * s, uv, rail);

        // Emissive cylindrical neon tube spanning between end caps
        Vector3 tubeStart = o - r * (21.5f * s) + f * (3.2f * s);
        AddPrism(mesh, tubeStart, f, u, r, 1.4f * s, 1.4f * s, 43f * s, 8, uv, neon, smoothNormals: true);
    }

    private static void BuildBrazier(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 iron = new(0.28f, 0.26f, 0.26f, 1f);
        Vector4 ember = new(1.00f, 0.50f, 0.14f, 1f);

        // 4 sturdy tripod/quad legs resting on z = 0
        for (int i = 0; i < 4; i++)
        {
            float a = (MathF.PI * 0.5f * i) + MathF.PI * 0.25f;
            Vector3 dir = r * MathF.Cos(a) + f * MathF.Sin(a);
            Vector3 foot = o + dir * (13f * s);
            Vector3 axis = Vector3.Normalize(u * 20f - dir * 5f);
            Vector3 sideX = Vector3.Normalize(Vector3.Cross(axis, dir));
            Vector3 sideY = Vector3.Normalize(Vector3.Cross(axis, sideX));
            AddPrism(mesh, foot, sideX, sideY, axis, 2.0f * s, 1.8f * s, 21f * s, 4, uv, iron, smoothNormals: false);
        }

        // Flared octagonal fire bowl + thick rim
        AddPrism(mesh, o + u * (15f * s), r, f, u, 8f * s, 15f * s, 11f * s, 8, uv, iron, smoothNormals: false);
        AddPrism(mesh, o + u * (25f * s), r, f, u, 16.5f * s, 16.5f * s, 2.6f * s, 8, uv, iron, smoothNormals: false);

        // Glowing ember mound + peaked flame cone
        AddPrism(mesh, o + u * (25.5f * s), r, f, u, 12.5f * s, 6f * s, 4f * s, 8, uv, ember, smoothNormals: true);
        AddPrism(mesh, o + u * (29f * s), r, f, u, 7f * s, 0f, 11f * s, 6, uv, new Vector4(1f, 0.78f, 0.26f, 1f), smoothNormals: true, capTop: false);
    }

    private static void BuildGlowRune(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 stone = new(0.36f, 0.36f, 0.40f, 1f);
        Vector4 runeGlow = new(0.55f, 0.90f, 1.00f, 1f);

        // Octagonal wall-mounted stone sigil plate
        AddPrism(mesh, o, r, u, f, 12f * s, 11f * s, 2.2f * s, 8, uv, stone, smoothNormals: false);

        // Raised geometric rune diamond + vertical axis bar
        Span<Vector2> diamond = stackalloc Vector2[4]
        {
            new(0f, -8f * s),
            new(6f * s, 0f),
            new(0f, 8f * s),
            new(-6f * s, 0f),
        };
        AddExtruded2DPolygon(mesh, o, r, u, f, diamond, 2.0f * s, 3.2f * s, uv, runeGlow);
        AddBox(mesh, o, r, f, u, -1.2f * s, 1.2f * s, 2.2f * s, 3.6f * s, -9.5f * s, 9.5f * s, uv, runeGlow);
        AddBox(mesh, o, r, f, u, -5.5f * s, 5.5f * s, 2.2f * s, 3.5f * s, 2.5f * s, 4.2f * s, uv, runeGlow);
    }

    private static void BuildSteampunkLantern(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 brass = new(0.76f, 0.58f, 0.26f, 1f);
        Vector4 warmGlass = new(1.00f, 0.84f, 0.48f, 1f);

        // Wall mounting plate & brass cantilever arm
        AddBox(mesh, o, r, f, u, -3.5f * s, 3.5f * s, 0f, 2f * s, -6f * s, 12f * s, uv, brass);
        AddBox(mesh, o, r, f, u, -1.5f * s, 1.5f * s, 2f * s, 13f * s, 8f * s, 10.5f * s, uv, brass);
        // Diagonal brace strut
        Span<Vector2> brace = stackalloc Vector2[4]
        {
            new(2f * s, -4f * s),
            new(2f * s, -1.5f * s),
            new(10f * s, 8f * s),
            new(7.5f * s, 8f * s),
        };
        AddExtruded2DPolygon(mesh, o, f, u, r, brace, -1.2f * s, 1.2f * s, uv, brass);

        // Hanging hexagonal brass lantern body
        Vector3 lanternCenter = o + f * (11f * s);
        AddPrism(mesh, lanternCenter - u * (10f * s), r, f, u, 4.2f * s, 6f * s, 2.5f * s, 6, uv, brass); // bottom cup
        AddPrism(mesh, lanternCenter - u * (7.5f * s), r, f, u, 5.2f * s, 5.8f * s, 10.5f * s, 6, uv, warmGlass, smoothNormals: true); // glass core
        AddPrism(mesh, lanternCenter + u * (3f * s), r, f, u, 7.2f * s, 1.5f * s, 5.2f * s, 6, uv, brass); // pointed cap
    }

    private static void BuildBioPodLamp(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        // A tapered sac held by six curved chitin claws. Only the living
        // core emits. The dark seat remains visible against a bright roof.
        Vector4 chitin = new(.136f,.047f,.058f,.75f);
        AddPrism(mesh,o,r,u,f,8*s,6.5f*s,3.2f*s,12,uv,chitin,smoothNormals:true);
        AddPod(mesh,o+f*(1.8f*s),r,u,f,5.64f*s,11.7f*s,new(.95f,.139f,.046f,1),10);
        for (int i=0;i<6;i++)
        {
            float angle=i*(MathF.Tau/6);
            var outward=r*MathF.Cos(angle)+u*MathF.Sin(angle);
            var tangent=Vector3.Cross(f,outward);
            for (int k=0;k<=5;k++)
            {
                float t=k*.2f;
                float radius=6.56f+1.42f*MathF.Sin(t*MathF.PI)-3.75f*t*t;
                var centre=o+s*(outward*radius+f*(.88f+t*(i%2==0?11.1f:8.88f)));
                for(int j=-1;j<=1;j++)
                {
                    float half=(1.77f-1.64f*t)*s;
                    var point=centre+tangent*(j*half)-outward*(Math.Abs(j)*half*.67f);
                    int index=GrowthPoint(mesh,point,outward+tangent*j+f*t,
                        j==0?new(.42f,.178f,.124f,.75f):chitin,t,j*.5f+.5f);
                    if (k>0 && j>-1) GrowthQuad(mesh,index-4,index-3,index,index-1);
                }
            }
        }
    }

    // =============================================================================================
    //  Architecture & Clutter Props
    // =============================================================================================

    private static void BuildWallBanner(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 rodColor = new(0.44f, 0.36f, 0.26f, 1f);
        Vector4 cloth = new(0.76f, 0.20f, 0.22f, 1f);

        // Two wall mounting brackets + horizontal crossbar + turned finials
        AddBox(mesh, o, r, f, u, -14f * s, -11.5f * s, 0f, 5f * s, -1.5f * s, 1.5f * s, uv, rodColor);
        AddBox(mesh, o, r, f, u, 11.5f * s, 14f * s, 0f, 5f * s, -1.5f * s, 1.5f * s, uv, rodColor);
        AddPrism(mesh, o - r * (18f * s) + f * (4.2f * s), f, u, r, 1.4f * s, 1.4f * s, 36f * s, 6, uv, rodColor, smoothNormals: true);
        AddPrism(mesh, o - r * (18f * s) + f * (4.2f * s), f, u, -r, 2.6f * s, 0f, 4f * s, 6, uv, rodColor);
        AddPrism(mesh, o + r * (18f * s) + f * (4.2f * s), f, u, r, 2.6f * s, 0f, 4f * s, 6, uv, rodColor);

        // Hanging gently undulating swallowtail cloth (double-sided soft cloth)
        const int rows = 5;
        float halfW = 13.5f * s;
        float len = 56f * s;
        for (int i = 0; i < rows; i++)
        {
            float t0 = (float)i / rows;
            float t1 = (float)(i + 1) / rows;
            float z0 = -t0 * len;
            float z1 = -t1 * len;
            float wave0 = (4.2f + 1.4f * MathF.Sin(t0 * MathF.PI * 2f)) * s;
            float wave1 = (4.2f + 1.4f * MathF.Sin(t1 * MathF.PI * 2f)) * s;
            float w0 = halfW * (1f - 0.14f * t0);
            float w1 = halfW * (1f - 0.14f * t1);

            Vector3 p00 = o - r * w0 + f * wave0 + u * z0;
            Vector3 p10 = o + r * w0 + f * wave0 + u * z0;
            Vector3 p11 = o + r * w1 + f * wave1 + u * z1;
            Vector3 p01 = o - r * w1 + f * wave1 + u * z1;

            AddDoubleSidedQuad(mesh, p00, p10, p11, p01, f,
                new(0f, t0), new(1f, t0), new(1f, t1), new(0f, t1), cloth);
        }

        // Tapered pennant point at bottom
        float zTip = -len - 10f * s;
        float wEnd = halfW * 0.86f;
        float waveEnd = 4.2f * s;
        Vector3 bL = o - r * wEnd + f * waveEnd - u * len;
        Vector3 bR = o + r * wEnd + f * waveEnd - u * len;
        Vector3 tip = o + f * (waveEnd + 0.8f * s) + u * zTip;
        AddTriangle(mesh, bL, bR, tip, f, f, f, new(0f, 1f), new(1f, 1f), new(0.5f, 1.2f), cloth, cloth, cloth);
        AddTriangle(mesh, bR, bL, tip, -f, -f, -f, new(1f, 1f), new(0f, 1f), new(0.5f, 1.2f), cloth, cloth, cloth);
    }

    private static void BuildCrateBox(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float size, float uv)
    {
        float hs = size * 0.5f;
        float b = size * 0.12f; // corner frame batten thickness
        float inset = size * 0.06f;

        Vector4 panel = new(0.68f, 0.56f, 0.42f, 1f);
        Vector4 frame = new(0.54f, 0.42f, 0.30f, 1f);

        // Recessed core cube
        AddBox(mesh, o, r, f, u, -(hs - inset), hs - inset, -(hs - inset), hs - inset, inset, size - inset, uv, panel);

        // 4 vertical corner posts
        for (int sx = -1; sx <= 1; sx += 2)
        for (int sy = -1; sy <= 1; sy += 2)
        {
            float x0 = sx < 0 ? -hs : hs - b;
            float y0 = sy < 0 ? -hs : hs - b;
            AddBox(mesh, o, r, f, u, x0, x0 + b, y0, y0 + b, 0f, size, uv, frame);
        }

        // Bottom & top perimeter rails
        AddBox(mesh, o, r, f, u, -hs, hs, -hs, -hs + b, 0f, b, uv, frame);
        AddBox(mesh, o, r, f, u, -hs, hs, hs - b, hs, 0f, b, uv, frame);
        AddBox(mesh, o, r, f, u, -hs, -hs + b, -hs, hs, 0f, b, uv, frame);
        AddBox(mesh, o, r, f, u, hs - b, hs, -hs, hs, 0f, b, uv, frame);

        AddBox(mesh, o, r, f, u, -hs, hs, -hs, -hs + b, size - b, size, uv, frame);
        AddBox(mesh, o, r, f, u, -hs, hs, hs - b, hs, size - b, size, uv, frame);
        AddBox(mesh, o, r, f, u, -hs, -hs + b, -hs, hs, size - b, size, uv, frame);
        AddBox(mesh, o, r, f, u, hs - b, hs, -hs, hs, size - b, size, uv, frame);
    }

    private static void BuildCrateStack(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv, ref DecorRng rng)
    {
        float baseSize = 30f * s;
        float smallSize = 24f * s;
        float yaw1 = rng.Range(-0.18f, 0.18f);
        float yaw2 = rng.Range(-0.22f, 0.22f);

        // Left & right base crates resting on z = 0
        BuildCrateBox(mesh, o - r * (baseSize * 0.56f), r, f, u, baseSize, uv);

        Vector3 r2 = r * MathF.Cos(yaw1) + f * MathF.Sin(yaw1);
        Vector3 f2 = -r * MathF.Sin(yaw1) + f * MathF.Cos(yaw1);
        BuildCrateBox(mesh, o + r * (baseSize * 0.58f) + f * (2f * s), r2, f2, u, baseSize * 0.92f, uv);

        // Top crate resting on base crates
        Vector3 r3 = r * MathF.Cos(yaw2) + f * MathF.Sin(yaw2);
        Vector3 f3 = -r * MathF.Sin(yaw2) + f * MathF.Cos(yaw2);
        BuildCrateBox(mesh, o - r * (baseSize * 0.1f) + u * baseSize, r3, f3, u, smallSize, uv);
    }

    private static void BuildBarrelCyl(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 body = new(0.56f, 0.46f, 0.36f, 1f);
        Vector4 hoop = new(0.32f, 0.34f, 0.38f, 1f);

        // Bilged 10-sided barrel body (3 stacked frustum segments)
        AddPrism(mesh, o, r, f, u, 13f * s, 15.5f * s, 14f * s, 10, uv, body, smoothNormals: true, capBottom: true, capTop: false);
        AddPrism(mesh, o + u * (14f * s), r, f, u, 15.5f * s, 15.5f * s, 12f * s, 10, uv, body, smoothNormals: true, capBottom: false, capTop: false);
        AddPrism(mesh, o + u * (26f * s), r, f, u, 15.5f * s, 13f * s, 14f * s, 10, uv, body, smoothNormals: true, capBottom: false, capTop: true);

        // Two raised iron hoops
        AddPrism(mesh, o + u * (9f * s), r, f, u, 15.2f * s, 15.8f * s, 2.6f * s, 10, uv, hoop, smoothNormals: false);
        AddPrism(mesh, o + u * (28.5f * s), r, f, u, 15.8f * s, 15.2f * s, 2.6f * s, 10, uv, hoop, smoothNormals: false);
    }

    private static void BuildSteamGauge(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 brass = new(0.76f, 0.60f, 0.28f, 1f);
        Vector4 dial = new(0.94f, 0.91f, 0.84f, 1f);
        Vector4 needle = new(0.80f, 0.16f, 0.14f, 1f);

        // Wall pipe stub & flange
        AddPrism(mesh, o, r, u, f, 4.2f * s, 4.2f * s, 1.5f * s, 8, uv, brass);
        AddPrism(mesh, o + f * (1.5f * s), r, u, f, 2.2f * s, 2.2f * s, 4.5f * s, 8, uv, brass, smoothNormals: true);

        // Round brass gauge casing + dial face
        AddPrism(mesh, o + f * (5.5f * s), r, u, f, 8.5f * s, 8.5f * s, 3.2f * s, 12, uv, brass, smoothNormals: true);
        AddPrism(mesh, o + f * (8.5f * s), r, u, f, 6.8f * s, 6.8f * s, 0.6f * s, 12, uv, dial, smoothNormals: false);

        // Angled indicator needle bar on front of dial
        Vector3 nDir = Vector3.Normalize(r * 0.65f + u * 0.76f);
        Vector3 nPerp = Vector3.Normalize(Vector3.Cross(f, nDir));
        AddBox(mesh, o + f * (9.1f * s), nDir, f, nPerp, -1.5f * s, 5.5f * s, 0f, 0.7f * s, -0.5f * s, 0.5f * s, uv, needle);
    }

    private static void BuildVentGrate(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 steel = new(0.46f, 0.50f, 0.54f, 1f);
        Vector4 dark = new(0.24f, 0.26f, 0.28f, 1f);

        float hw = 16f * s;
        float hh = 10f * s;
        float border = 2.4f * s;

        // Backing shadow plate + outer duct frame
        AddBox(mesh, o, r, f, u, -hw, hw, 0f, 0.8f * s, -hh, hh, uv, dark);
        AddBox(mesh, o, r, f, u, -hw, -hw + border, 0.8f * s, 3.6f * s, -hh, hh, uv, steel);
        AddBox(mesh, o, r, f, u, hw - border, hw, 0.8f * s, 3.6f * s, -hh, hh, uv, steel);
        AddBox(mesh, o, r, f, u, -hw, hw, 0.8f * s, 3.6f * s, -hh, -hh + border, uv, steel);
        AddBox(mesh, o, r, f, u, -hw, hw, 0.8f * s, 3.6f * s, hh - border, hh, uv, steel);

        // 5 angled louver blades across the opening
        const int blades = 5;
        float innerH = (hh - border) * 2f;
        Span<Vector2> blade = stackalloc Vector2[4];
        for (int i = 0; i < blades; i++)
        {
            float zc = -(hh - border) + innerH * (i + 0.5f) / blades;
            blade[0] = new(0.8f * s, zc + 1.0f * s);
            blade[1] = new(3.2f * s, zc - 0.8f * s);
            blade[2] = new(3.2f * s, zc - 1.5f * s);
            blade[3] = new(0.8f * s, zc + 0.3f * s);
            AddExtruded2DPolygon(mesh, o, f, u, r, blade, -(hw - border), hw - border, uv, steel);
        }
    }

    private static void BuildConsolePanel(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 chassis = new(0.36f, 0.40f, 0.45f, 1f);
        Vector4 screen = new(0.24f, 0.78f, 0.88f, 1f);
        Vector4 accent = new(0.92f, 0.56f, 0.18f, 1f);

        // Sloped side-extruded console body hugging wall/pedestal
        Span<Vector2> sideProfile = stackalloc Vector2[5]
        {
            new(0f, 0f),
            new(14f * s, 0f),
            new(16f * s, 26f * s),
            new(9f * s, 36f * s),
            new(0f, 36f * s),
        };
        AddExtruded2DPolygon(mesh, o, f, u, r, sideProfile, -18f * s, 18f * s, uv, chassis);

        // Glowing recessed display panel on sloped upper face
        Vector3 slopeUp = Vector3.Normalize(u * 10f - f * 7f);
        Vector3 slopeOut = Vector3.Normalize(Vector3.Cross(r, slopeUp));
        Vector3 screenOrigin = o + f * (12.8f * s) + u * (30.5f * s);
        AddBox(mesh, screenOrigin, r, slopeOut, slopeUp, -14f * s, 14f * s, 0f, 1.0f * s, -4.5f * s, 4.5f * s, uv, screen);

        // Button cluster blocks along lower ledge
        for (int i = -2; i <= 2; i++)
        {
            AddBox(mesh, o, r, f, u, (i * 5.2f - 1.6f) * s, (i * 5.2f + 1.6f) * s, 14.5f * s, 17f * s, 23f * s, 25f * s, uv, accent);
        }
    }

    private static void BuildPipeValve(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 pipe = new(0.42f, 0.44f, 0.46f, 1f);
        Vector4 wheel = new(0.78f, 0.22f, 0.18f, 1f);

        // Wall flange, pipe stub, hexagonal valve nut, and stem
        AddPrism(mesh, o, r, u, f, 4.5f * s, 4.5f * s, 1.5f * s, 8, uv, pipe);
        AddPrism(mesh, o + f * (1.5f * s), r, u, f, 2.2f * s, 2.2f * s, 4.5f * s, 8, uv, pipe, smoothNormals: true);
        AddPrism(mesh, o + f * (5.5f * s), r, u, f, 3.2f * s, 3.2f * s, 2.5f * s, 6, uv, pipe);
        AddPrism(mesh, o + f * (8.0f * s), r, u, f, 1.1f * s, 1.1f * s, 3.5f * s, 6, uv, pipe, smoothNormals: true);

        // 8-segment polygonal handwheel rim + 4 spokes at f = 11.2*s
        Vector3 wc = o + f * (11.2f * s);
        float rimR = 7.5f * s;
        float rimT = 1.1f * s;
        const int segs = 8;
        for (int i = 0; i < segs; i++)
        {
            float a0 = (2f * MathF.PI * i) / segs;
            float a1 = (2f * MathF.PI * (i + 1)) / segs;
            Vector3 p0 = wc + (r * MathF.Cos(a0) + u * MathF.Sin(a0)) * rimR;
            Vector3 p1 = wc + (r * MathF.Cos(a1) + u * MathF.Sin(a1)) * rimR;
            Vector3 dir = Vector3.Normalize(p1 - p0);
            Vector3 rad = Vector3.Normalize(Vector3.Cross(f, dir));
            AddPrism(mesh, p0, f, rad, dir, rimT, rimT, Vector3.Distance(p0, p1), 6, uv, wheel, smoothNormals: true);
        }
        // 4 spokes
        for (int k = 0; k < 4; k++)
        {
            float a = (MathF.PI * 0.5f * k);
            Vector3 dir = r * MathF.Cos(a) + u * MathF.Sin(a);
            Vector3 perp = Vector3.Normalize(Vector3.Cross(f, dir));
            AddPrism(mesh, wc, f, perp, dir, 0.8f * s, 0.8f * s, rimR, 4, uv, wheel);
        }
    }

    private static void BuildRuneTablet(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv)
    {
        Vector4 stone = new(0.46f, 0.46f, 0.48f, 1f);
        Vector4 glyph = new(0.68f, 0.72f, 0.78f, 1f);

        // Chamfered stele slab hugging wall (base at z = 0, height = 44*s)
        Span<Vector2> stele = stackalloc Vector2[6]
        {
            new(-13f * s, 0f),
            new(13f * s, 0f),
            new(12f * s, 36f * s),
            new(7f * s, 44f * s),
            new(-7f * s, 44f * s),
            new(-12f * s, 36f * s),
        };
        AddExtruded2DPolygon(mesh, o, r, u, f, stele, 0f, 4.2f * s, uv, stone);

        // Carved plinth + 3 raised horizontal glyph bands
        AddBox(mesh, o, r, f, u, -14.5f * s, 14.5f * s, 0f, 5.4f * s, 0f, 5f * s, uv, stone);
        for (int row = 0; row < 3; row++)
        {
            float z = (12f + row * 9f) * s;
            AddBox(mesh, o, r, f, u, -8.5f * s, 8.5f * s, 4.0f * s, 5.2f * s, z, z + 2.6f * s, uv, glyph);
        }
    }

    // =============================================================================================
    //  Greenery / Plant Growth (ALL tagged IsSoft = true, scaled cleanly by Greenery dial)
    // =============================================================================================

    // Leaf blades occupy their own UV tile so the batcher can distinguish them
    // from stems without allocating a second material or draw call.
    public const float LeafUvOffset = 2f;

    private static void AddLeaf(DecorMeshData mesh, Vector3 root, Vector3 length, Vector3 width,
        Vector3 normal, Vector4 color, bool split = false, float twist = 0, bool juvenile = false)
    {
        float half = width.Length();
        var along = SafeNormalize(length, Vector3.UnitX);
        var across = SafeNormalize(width - along * Vector3.Dot(width, along), Vector3.UnitY);
        var face = Vector3.Cross(across, along);
        if (Vector3.Dot(face, normal) < 0) face = -face;
        var arch = face * (half * (.31f + .1f * twist));
        var rib = Vector4.Lerp(color, new(.88f, .94f, .46f, 1), split ? .19f : .33f);
        var border = color * new Vector4(.55f, .69f, .67f, 1);
        var baseTint = color * new Vector4(.42f, .56f, .46f, 1);

        // Share the raised midrib and rim vertices across a fan. The slightly
        // uneven lobes fold along different axes on either side of the petiole.
        int start = Point(root, face - along * .25f, 0, 0, baseTint);
        int heart = Point(root + length * .4f + arch, face, .4f, 0, rib);
        int tip = Point(root + length - arch * .42f, face + along * .48f, 1, 0,
            Vector4.Lerp(color, new(.85f, .75f, .19f, 1), .28f));
        for (int side = -1; side <= 1; side += 2)
        {
            int last = start;
            float bend = side * twist;
            if (split)
            {
                Rim(.12f, .64f);
                Rim(.29f, 1);
                Rim(.395f, .29f);
                Rim(juvenile ? .55f : .49f, .94f);
                if (!juvenile) Rim(.73f, .55f);
            }
            else
            {
                Rim(.015f, .57f);
                Rim(.22f, 1);
                Rim(.52f, juvenile ? .79f : .86f);
                if (!juvenile) Rim(.76f, .43f);
            }
            Triangle(heart, last, tip);

            void Rim(float t, float w)
            {
                t += bend * t * .06f;
                w *= .92f + bend * .08f;
                var p = root + length * t + across * (half * w * side) + arch * (bend * w * .42f - t * .22f);
                var n = face + across * (side * (.54f - .22f * bend)) + along * (t - .4f);
                var tint = !split && bend > .34f && t < .45f
                    ? Vector4.Lerp(color, new(.85f, .87f, .42f, 1), .5f) : border;
                int next = Point(p, n, t, side * w, tint);
                Triangle(heart, last, next);
                last = next;
            }
        }

        int Point(Vector3 p, Vector3 n, float t, float side, Vector4 c)
        {
            int i = mesh.Vertices.Count;
            mesh.Vertices.Add(p);
            mesh.Uvs.Add(new Vector2(LeafUvOffset + t, .5f + side * .5f));
            mesh.Normals.Add(SafeNormalize(n, normal));
            mesh.Colors.Add(c);
            return i;
        }

        void Triangle(int a, int b, int c)
        {
            var geo = Vector3.Cross(mesh.Vertices[c] - mesh.Vertices[a], mesh.Vertices[b] - mesh.Vertices[a]);
            if (geo.LengthSquared() < 1e-10f) return;
            if (Vector3.Dot(geo, mesh.Normals[a] + mesh.Normals[b] + mesh.Normals[c]) < 0)
                (b, c) = (c, b);
            mesh.Indices.Add(a);
            mesh.Indices.Add(b);
            mesh.Indices.Add(c);
        }
    }

    private static void BuildMossClump(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv, ref DecorRng rng)
    {
        // Low scalloped cushions spread along the seam. Vary the footprint and the
        // density of upright fruiting stalks instead of placing a ring of identical domes.
        int mounds = (int)rng.Range(3, 9);
        float length = rng.Range(7, 17) * s;
        float tuft = rng.Range(.4f, 1);
        for (int i = 0; i < mounds; i++)
        {
            float x = 2f * (i + rng.Range(.24f, .76f)) / mounds - 1;
            float rad = rng.Range(5, 9) * s * (1 - .35f * MathF.Abs(x));
            float h = rad * tuft * rng.Range(.46f, .76f);
            Vector3 center = o + r * (x * length) + f * (rng.Range(-2, 2) * s);
            Vector4 mossCol = Vector4.Lerp(new(.13f, .27f, .08f, 1), new(.38f, .56f, .13f, 1), rng.NextFloat());
            AddPrism(mesh, center, r, f, u, rad, rad * .7f, h * .6f, 7, uv, mossCol,
                smoothNormals: true, capBottom: false, capTop: false);
            AddPrism(mesh, center + u * (h * .6f), r, f, u, rad * .7f, 0, h * .4f, 7, uv, mossCol,
                smoothNormals: true, capBottom: false, capTop: false);
            int sprouts = (int)rng.Range(2, 7);
            for (int j = 0; j < sprouts; j++)
            {
                var basePt = center + r * (rng.Range(-.4f, .4f) * rad) + u * (.68f * h);
                AddGrowthStrip(mesh, basePt, basePt + (r * rng.Range(-1, 1) + u * rng.Range(1, 4)) * s,
                    f, .35f * s, .16f * s, new(.52f, .66f, .18f, 1));
            }
        }
    }

    private static void BuildIvyPatch(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv, ref DecorRng rng)
    {
        Vector4 stemCol = new(0.22f, 0.38f, 0.16f, 1f);

        // 3 branching creeping stems spreading across the wall (r, u) plane slightly proud along +f
        for (int b = 0; b < 3; b++)
        {
            float baseAngle = ((b - 1) * 0.72f) + rng.Range(-0.18f, 0.18f);
            Vector3 branchDir = SafeNormalize(u * MathF.Cos(baseAngle) + r * MathF.Sin(baseAngle), u);
            Vector3 branchPerp = SafeNormalize(Vector3.Cross(f, branchDir), r);
            float branchLen = rng.Range(22f, 36f) * s;

            Vector3 p0 = o + f * (0.9f * s);
            Vector3 p1 = p0 + branchDir * branchLen + branchPerp * (rng.Range(-5f, 5f) * s);
            Vector3 axis = SafeNormalize(p1 - p0, branchDir);
            Vector3 bx = SafeNormalize(Vector3.Cross(axis, f), r);
            AddPrism(mesh, p0, bx, f, axis, 0.65f * s, 0.45f * s, Vector3.Distance(p0, p1), 4, uv, stemCol, capBottom: false, capTop: false);

            // 4 alternating clustered ivy leaves per branch
            for (int k = 1; k <= 4; k++)
            {
                float t = k / 4.2f;
                float side = (k % 2 == 0) ? 1f : -1f;
                Vector3 anchor = Vector3.Lerp(p0, p1, t) + f * (rng.Range(0.4f, 1.8f) * s);
                float leafLen = rng.Range(6f, 10f) * s;
                float leafW = leafLen * 0.52f;

                Vector3 lDir = SafeNormalize(branchDir * 0.55f + branchPerp * (0.75f * side) + f * 0.25f, branchPerp * side);
                Vector3 lPerp = SafeNormalize(Vector3.Cross(f, lDir), branchDir);
                Vector3 lNorm = SafeNormalize(Vector3.Cross(lPerp, lDir), f);
                Vector4 leafCol = new(rng.Range(0.20f, 0.32f), rng.Range(0.46f, 0.66f), rng.Range(0.16f, 0.28f), 1f);

                AddLeaf(mesh, anchor, lDir * leafLen, lPerp * leafW, -lNorm, leafCol);
            }
        }
    }

    private static void BuildFernCluster(
        DecorMeshData mesh, Vector3 o, Vector3 r, Vector3 f, Vector3 u, float s, float uv, ref DecorRng rng)
    {
        // Rosette of 6..8 arched segmented fern fronds radiating out from a central crown
        int fronds = 6 + (int)(rng.NextUInt() % 3);
        for (int i = 0; i < fronds; i++)
        {
            float yaw = (2f * MathF.PI * i) / fronds + rng.Range(-0.22f, 0.22f);
            Vector3 radial = r * MathF.Cos(yaw) + f * MathF.Sin(yaw);
            Vector3 tangent = -r * MathF.Sin(yaw) + f * MathF.Cos(yaw);

            float frondLen = rng.Range(18f, 28f) * s;
            float frondPeak = rng.Range(10f, 17f) * s;
            float maxHalfW = rng.Range(3.6f, 5.4f) * s;
            Vector4 frondCol = new(rng.Range(0.22f, 0.34f), rng.Range(0.54f, 0.74f), rng.Range(0.18f, 0.28f), 1f);

            const int segs = 4;
            for (int k = 0; k < segs; k++)
            {
                float t0 = (float)k / segs;
                float t1 = (float)(k + 1) / segs;
                float z0 = frondPeak * MathF.Sin(t0 * MathF.PI * 0.78f);
                float z1 = frondPeak * MathF.Sin(t1 * MathF.PI * 0.78f);
                float w0 = maxHalfW * MathF.Sin(MathF.Max(0.15f, t0) * MathF.PI);
                float w1 = maxHalfW * MathF.Sin(MathF.Min(0.96f, t1) * MathF.PI);

                Vector3 c0 = o + radial * (frondLen * t0) + u * z0;
                Vector3 c1 = o + radial * (frondLen * t1) + u * z1;
                Vector3 fwdDir = SafeNormalize(c1 - c0, radial);
                Vector3 upNorm = SafeNormalize(Vector3.Cross(tangent, fwdDir), u);

                for (int side = -1; side <= 1; side += 2)
                {
                    Vector3 mid = Vector3.Lerp(c0, c1, side < 0 ? 0.42f : 0.58f);
                    float size = (w0 + w1) * 0.82f;
                    AddLeaf(mesh, mid, (tangent * side + fwdDir * 0.62f) * size,
                        (fwdDir - tangent * (side * 0.62f)) * (size * 0.22f), -upNorm, frondCol);
                }
                w0 *= 0.26f;
                w1 *= 0.26f;
                if (k == segs - 1)
                {
                    // Pointed frond tip triangle (double-sided)
                    Vector3 pL = c0 - tangent * w0;
                    Vector3 pR = c0 + tangent * w0;
                    AddTriangle(mesh, pL, pR, c1, upNorm, upNorm, upNorm,
                        new(0f, t0), new(1f, t0), new(0.5f, 1f), frondCol, frondCol, frondCol);
                    AddTriangle(mesh, pR, pL, c1, -upNorm, -upNorm, -upNorm,
                        new(1f, t0), new(0f, t0), new(0.5f, 1f), frondCol, frondCol, frondCol);
                }
                else
                {
                    Vector3 p0L = c0 - tangent * w0;
                    Vector3 p0R = c0 + tangent * w0;
                    Vector3 p1R = c1 + tangent * w1;
                    Vector3 p1L = c1 - tangent * w1;
                    AddDoubleSidedQuad(mesh, p0L, p0R, p1R, p1L, upNorm,
                        new(0f, t0), new(1f, t0), new(1f, t1), new(0f, t1), frondCol);
                }
            }
        }
    }

    private static int StringHashOrdinal(string text)
    {
        // Deterministic FNV-1a 32-bit hash (unlike string.GetHashCode(), never randomized per process)
        unchecked
        {
            uint hash = 2166136261u;
            for (int i = 0; i < text.Length; i++)
            {
                hash ^= char.ToLowerInvariant(text[i]);
                hash *= 16777619u;
            }
            return (int)hash;
        }
    }
}
