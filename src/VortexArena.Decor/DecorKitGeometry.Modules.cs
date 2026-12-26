using System.Numerics;

namespace VortexArena.Decor;

public static partial class DecorKitGeometry
{
    /// <summary>
    /// Generate a parametric architectural module sized dynamically to <paramref name="spec"/>.
    /// Doorway modules strictly preserve 100% of the clear opening <c>(-Width/2, +Width/2) x (0, Height)</c>.
    /// Pillar modules stay strictly within <c>ReliefDepth</c> around the pillar footprint.
    /// Surface-mounted modules stay strictly within <c>[0, ReliefDepth]</c> along <see cref="DecorModuleSpec.Normal"/>.
    /// </summary>
    public static DecorMeshData GenerateModule(
        string moduleId,
        DecorModuleSpec spec,
        string materialName = "",
        DecorColorGrade? colorGrade = null)
    {
        if (!IsKnownModule(moduleId))
            throw new ArgumentException($"Unknown module id '{moduleId}'.", nameof(moduleId));

        bool isGlass = string.Equals(moduleId, "stained_glass_pane", StringComparison.OrdinalIgnoreCase);

        var mesh = new DecorMeshData
        {
            MaterialName = materialName ?? string.Empty,
            ColorGrade = colorGrade ?? DecorColorGrade.Identity,
            IsSoft = false,
            IsGlass = isGlass,
        };

        if (!float.IsFinite(spec.Width) || spec.Width <= 1e-3f
            || !float.IsFinite(spec.Height) || spec.Height <= 1e-3f
            || !float.IsFinite(spec.ReliefDepth) || spec.ReliefDepth <= 1e-4f
            || !float.IsFinite(spec.UvScale) || spec.UvScale <= 0f)
        {
            return mesh;
        }

        OrthonormalizeBasis(spec.Right, spec.Up, spec.Normal, out Vector3 right, out Vector3 up, out Vector3 normal);
        float w = spec.Width;
        float h = spec.Height;
        float d = float.IsFinite(spec.Depth) && spec.Depth > 1e-3f ? spec.Depth : w;
        float r = spec.ReliefDepth;
        float fw = float.IsFinite(spec.FrameWidth) && spec.FrameWidth > 1e-3f ? spec.FrameWidth : Math.Clamp(w * 0.14f, 6f, 24f);
        float uv = spec.UvScale;

        switch (moduleId.ToLowerInvariant())
        {
            // Doorway frames (strictly outside clear opening [-w/2, +w/2] x [0, h])
            case "pointed_arch":
                BuildPointedArchFrame(mesh, spec.Origin, right, up, normal, w, h, r, fw, uv);
                break;
            case "round_arch":
                BuildRoundArchFrame(mesh, spec.Origin, right, up, normal, w, h, r, fw, uv);
                break;
            case "flat_lintel":
                BuildFlatLintelFrame(mesh, spec.Origin, right, up, normal, w, h, r, fw, uv);
                break;
            case "industrial_frame":
                BuildIndustrialDoorFrame(mesh, spec.Origin, right, up, normal, w, h, r, fw, uv);
                break;
            case "tech_bulkhead_frame":
                BuildTechBulkheadFrame(mesh, spec.Origin, right, up, normal, w, h, r, fw, uv);
                break;

            // Window modules
            case "window_tracery":
                BuildWindowTracery(mesh, spec.Origin, right, up, normal, w, h, r, fw, uv);
                break;
            case "window_mullions":
                BuildWindowMullions(mesh, spec.Origin, right, up, normal, w, h, r, fw, uv);
                break;
            case "stained_glass_pane":
                BuildStainedGlassPane(mesh, spec.Origin, right, up, normal, w, h, r, uv, spec.Seed);
                break;

            // Pillar wraps (strictly within ReliefDepth of [-w/2, +w/2] x [-d/2, +d/2])
            case "pillar_plinth_cap":
                BuildPillarPlinthCap(mesh, spec.Origin, right, normal, up, w, d, h, r, uv);
                break;
            case "pillar_fluted_collar":
                BuildPillarFlutedCollar(mesh, spec.Origin, right, normal, up, w, d, h, r, uv);
                break;
            case "pillar_tech_brace":
                BuildPillarTechBrace(mesh, spec.Origin, right, normal, up, w, d, h, r, uv);
                break;

            // Wall bay & ceiling vault modules
            case "buttress_rib":
                BuildButtressRib(mesh, spec.Origin, right, up, normal, w, h, r, fw, uv);
                break;
            case "ceiling_girder":
                BuildCeilingGirder(mesh, spec.Origin, right, up, normal, w, r, fw, uv);
                break;
            case "vault_rib":
                BuildVaultRib(mesh, spec.Origin, right, up, normal, w, r, fw, uv);
                break;
            case var order when IsOrder(order):
                BuildOrder(mesh, order, spec, right, normal);
                break;
            case var panel when IsPanel(panel):
                BuildPanel(mesh, panel, spec, right, up, normal);
                break;
            case "service_bay":
            case "reliquary":
                BuildFacade(mesh, moduleId.ToLowerInvariant(), spec, right, up, normal);
                break;
            case "wall_pilaster":
                BuildWallPilaster(mesh, spec.Origin, right, up, normal, w, h, r, fw, uv);
                break;
            case "bio_rib":
                BuildBioRib(mesh, spec.Origin, right, up, normal, w, h, r, fw, uv);
                break;
        }

        mesh.RecalculateBounds();
        return mesh;
    }

    // =============================================================================================
    //  Doorway Frames (zero vertices intruding into clear opening (-w/2, +w/2) x (0, h))
    // =============================================================================================

    private static void BuildPointedArchFrame(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float w, float h, float r, float fw, float uv)
    {
        float hw = w * 0.5f;
        float plinthH = MathF.Min(fw * 1.25f, h * 0.22f);
        float jambR = r * 0.85f;

        // Left & right jamb shafts + stepped base plinths (strictly outside |x| >= hw)
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw, -hw, 0f, jambR, 0f, h, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, hw, hw + fw, 0f, jambR, 0f, h, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw * 1.15f, -hw, 0f, r, 0f, plinthH, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, hw, hw + fw * 1.15f, 0f, r, 0f, plinthH, uv, White);

        // Impost blocks at springing line (strictly outside |x| >= hw)
        float impH = MathF.Min(fw * 0.55f, h * 0.12f);
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw * 1.18f, -hw, 0f, r, h - impH, h, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, hw, hw + fw * 1.18f, 0f, r, h - impH, h, uv, White);

        // Gothic pointed arch ring strictly at z >= h (left & right ogival halves meeting at apex)
        float archRise = Math.Clamp(w * 0.42f, fw * 1.2f, MathF.Max(fw * 1.5f, h * 0.6f));
        const int halfSegs = 6;

        // Curve parameterized t in [0, 1] from (-hw, h) to (0, h + archRise)
        static Vector2 PointedCurve(float t, float spanHalf, float baseZ, float rise, float signX)
        {
            // Smooth pointed lancet profile: steep launch at jambs, crisp point at crown
            float x = signX * spanHalf * MathF.Pow(1f - t, 1.35f);
            float z = baseZ + rise * MathF.Sin(t * MathF.PI * 0.5f);
            return new Vector2(x, z);
        }

        Span<Vector2> voussoir = stackalloc Vector2[4];
        Span<Vector2> rim = stackalloc Vector2[4];
        for (int side = -1; side <= 1; side += 2)
        {
            float sx = side;
            for (int i = 0; i < halfSegs; i++)
            {
                float t0 = (float)i / halfSegs;
                float t1 = (float)(i + 1) / halfSegs;

                Vector2 in0 = PointedCurve(t0, hw, h, archRise, sx);
                Vector2 in1 = PointedCurve(t1, hw, h, archRise, sx);
                Vector2 out0 = PointedCurve(t0, hw + fw, h, archRise + fw * 1.15f, sx);
                Vector2 out1 = PointedCurve(t1, hw + fw, h, archRise + fw * 1.15f, sx);

                voussoir[0] = in0; voussoir[1] = out0; voussoir[2] = out1; voussoir[3] = in1;
                AddExtruded2DPolygon(mesh, origin, right, up, normal, voussoir, 0f, jambR, uv, White);

                // Proud outer hood molding rim along arch back
                Vector2 rimIn0 = Vector2.Lerp(in0, out0, 0.72f);
                Vector2 rimIn1 = Vector2.Lerp(in1, out1, 0.72f);
                rim[0] = rimIn0; rim[1] = out0; rim[2] = out1; rim[3] = rimIn1;
                AddExtruded2DPolygon(mesh, origin, right, up, normal, rim, jambR * 0.9f, r, uv, White);
            }
        }

        // Apex finial block (strictly above h + archRise)
        AddDressedBox(mesh, origin, right, normal, up,
            -fw * 0.35f, fw * 0.35f, 0f, r,
            h + archRise, h + archRise + fw * 1.25f, uv, White);
    }

    private static void BuildRoundArchFrame(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float w, float h, float r, float fw, float uv)
    {
        float hw = w * 0.5f;
        float jambR = r * 0.82f;
        float plinthH = MathF.Min(fw * 1.1f, h * 0.2f);
        float impH = MathF.Min(fw * 0.5f, h * 0.12f);

        // Jambs, plinths, and impost capitals (strictly |x| >= hw)
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw, -hw, 0f, jambR, 0f, h, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, hw, hw + fw, 0f, jambR, 0f, h, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw * 1.12f, -hw, 0f, r, 0f, plinthH, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, hw, hw + fw * 1.12f, 0f, r, 0f, plinthH, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw * 1.15f, -hw, 0f, r, h - impH, h, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, hw, hw + fw * 1.15f, 0f, r, h - impH, h, uv, White);

        // Semicircular/segmental arch ring strictly at z >= h
        float archRise = Math.Clamp(w * 0.34f, fw, hw);
        const int segs = 12;
        Span<Vector2> voussoir = stackalloc Vector2[4];
        for (int i = 0; i < segs; i++)
        {
            float a0 = MathF.PI * i / segs;
            float a1 = MathF.PI * (i + 1) / segs;

            Vector2 in0 = new(-hw * MathF.Cos(a0), h + archRise * MathF.Sin(a0));
            Vector2 in1 = new(-hw * MathF.Cos(a1), h + archRise * MathF.Sin(a1));
            Vector2 out0 = new(-(hw + fw) * MathF.Cos(a0), h + (archRise + fw) * MathF.Sin(a0));
            Vector2 out1 = new(-(hw + fw) * MathF.Cos(a1), h + (archRise + fw) * MathF.Sin(a1));

            voussoir[0] = in0; voussoir[1] = out0; voussoir[2] = out1; voussoir[3] = in1;
            AddExtruded2DPolygon(mesh, origin, right, up, normal, voussoir, 0f, jambR, uv, White);
        }

        // Proud trapezoidal keystone at the crown (strictly at z >= h + archRise)
        Span<Vector2> keystone = stackalloc Vector2[4]
        {
            new(-fw * 0.42f, h + archRise),
            new(fw * 0.42f, h + archRise),
            new(fw * 0.65f, h + archRise + fw * 1.18f),
            new(-fw * 0.65f, h + archRise + fw * 1.18f),
        };
        AddExtruded2DPolygon(mesh, origin, right, up, normal, keystone, 0f, r, uv, White);
    }

    private static void BuildFlatLintelFrame(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float w, float h, float r, float fw, float uv)
    {
        float hw = w * 0.5f;
        float jambR = r * 0.80f;

        // Left & right jambs
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw, -hw, 0f, jambR, 0f, h, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, hw, hw + fw, 0f, jambR, 0f, h, uv, White);

        // Base plinths outside clear opening
        float baseH = MathF.Min(fw, h * 0.18f);
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw * 1.12f, -hw, 0f, r, 0f, baseH, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, hw, hw + fw * 1.12f, 0f, r, 0f, baseH, uv, White);

        // Stepped header lintel strictly above z >= h
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw * 1.15f, hw + fw * 1.15f, 0f, jambR, h, h + fw * 0.72f, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw * 1.25f, hw + fw * 1.25f, 0f, r, h + fw * 0.72f, h + fw * 1.15f, uv, White);

        // Corbel brackets under lintel overhang (strictly |x| >= hw)
        float corbH = MathF.Min(fw * 0.85f, h * 0.16f);
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw * 1.2f, -hw, 0f, r, h - corbH, h, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, hw, hw + fw * 1.2f, 0f, r, h - corbH, h, uv, White);
    }

    private static void BuildIndustrialDoorFrame(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float w, float h, float r, float fw, float uv)
    {
        float hw = w * 0.5f;
        float flangeW = fw * 0.28f;
        float webR = r * 0.55f;

        // Flanged I-beam jambs (strictly |x| >= hw)
        for (int side = -1; side <= 1; side += 2)
        {
            float xInner = side < 0 ? -hw - fw : hw;
            float xOuter = side < 0 ? -hw : hw + fw;
            // Web plate
            AddDressedBox(mesh, origin, right, normal, up, xInner, xOuter, 0f, webR, 0f, h, uv, White);
            // Inner & outer flanges protruding to full relief
            AddDressedBox(mesh, origin, right, normal, up, xInner, xInner + flangeW, 0f, r, 0f, h, uv, White);
            AddDressedBox(mesh, origin, right, normal, up, xOuter - flangeW, xOuter, 0f, r, 0f, h, uv, White);
        }

        // Heavy header girder (strictly z >= h)
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw, hw + fw, 0f, webR, h, h + fw, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw, hw + fw, 0f, r, h, h + flangeW, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, -hw - fw, hw + fw, 0f, r, h + fw - flangeW, h + fw, uv, White);

        // Bolt/gusset stiffener ribs along header (strictly z >= h)
        int ribs = Math.Max(2, (int)MathF.Round(w / 48f));
        for (int i = 0; i <= ribs; i++)
        {
            float x = -hw + (w * i / ribs);
            AddDressedBox(mesh, origin, right, normal, up, x - flangeW * 0.5f, x + flangeW * 0.5f, webR, r, h + flangeW, h + fw - flangeW, uv, White);
        }
    }

    private static void BuildTechBulkheadFrame(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float w, float h, float r, float fw, float uv)
    {
        float hw = w * 0.5f;
        float jambR = r * 0.85f;
        float accentR = r;

        // Beveled armored side jambs (strictly |x| >= hw)
        Span<Vector2> leftJamb = stackalloc Vector2[6]
        {
            new(-hw - fw, 0f),
            new(-hw, 0f),
            new(-hw, h),
            new(-hw - fw * 0.72f, h + fw * 0.45f),
            new(-hw - fw * 1.15f, h),
            new(-hw - fw * 1.15f, fw * 0.6f),
        };
        AddExtruded2DPolygon(mesh, origin, right, up, normal, leftJamb, 0f, jambR, uv, White);

        Span<Vector2> rightJamb = stackalloc Vector2[6]
        {
            new(hw, 0f),
            new(hw + fw, 0f),
            new(hw + fw * 1.15f, fw * 0.6f),
            new(hw + fw * 1.15f, h),
            new(hw + fw * 0.72f, h + fw * 0.45f),
            new(hw, h),
        };
        AddExtruded2DPolygon(mesh, origin, right, up, normal, rightJamb, 0f, jambR, uv, White);

        // Trapezoidal armored bulkhead header (strictly z >= h)
        Span<Vector2> header = stackalloc Vector2[6]
        {
            new(-hw - fw, h),
            new(hw + fw, h),
            new(hw + fw, h + fw * 0.65f),
            new(hw + fw * 0.35f, h + fw * 1.2f),
            new(-hw - fw * 0.35f, h + fw * 1.2f),
            new(-hw - fw, h + fw * 0.65f),
        };
        AddExtruded2DPolygon(mesh, origin, right, up, normal, header, 0f, jambR, uv, White);

        // Proud status light bezel bar across header (strictly z >= h + fw*0.3)
        AddDressedBox(mesh, origin, right, normal, up,
            -hw * 0.82f, hw * 0.82f, jambR * 0.85f, accentR,
            h + fw * 0.32f, h + fw * 0.72f, uv, new Vector4(0.85f, 0.95f, 1f, 1f));
    }

    // =============================================================================================
    //  Window Modules
    // =============================================================================================

    private static void BuildWindowTracery(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float w, float h, float r, float fw, float uv)
    {
        float hw = w * 0.5f;
        float frame = MathF.Min(fw, MathF.Min(w, h) * 0.18f);
        float mullionW = Math.Clamp(frame * 0.45f, 2f, 6f);
        float mullionR = r * 0.75f;

        // Outer window surround frame
        AddDressedBox(mesh, origin, right, normal, up, -hw - frame, -hw, 0f, r, 0f, h, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, hw, hw + frame, 0f, r, 0f, h, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, -hw - frame, hw + frame, 0f, r, -frame * 0.6f, 0f, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, -hw - frame, hw + frame, 0f, r, h, h + frame, uv, White);

        // Vertical Gothic mullions
        int bays = Math.Clamp((int)MathF.Round(w / 40f), 2, 5);
        float springZ = h * 0.66f;
        for (int i = 1; i < bays; i++)
        {
            float x = -hw + (w * i / bays);
            AddDressedBox(mesh, origin, right, normal, up, x - mullionW * 0.5f, x + mullionW * 0.5f, 0f, mullionR, 0f, springZ, uv, White);
        }

        // Horizontal transom bar at springing height
        AddDressedBox(mesh, origin, right, normal, up, -hw, hw, 0f, mullionR, springZ - mullionW * 0.5f, springZ + mullionW * 0.5f, uv, White);

        // Gothic lancet sub-arches above each bay
        float bayW = w / bays;
        float archH = MathF.Max(mullionW * 2f, (h - springZ) * 0.62f);
        Span<Vector2> leftStrut = stackalloc Vector2[4];
        Span<Vector2> rightStrut = stackalloc Vector2[4];
        for (int b = 0; b < bays; b++)
        {
            float x0 = -hw + b * bayW;
            float xMid = x0 + bayW * 0.5f;
            float x1 = x0 + bayW;
            // Left and right angled tracery struts meeting at sub-arch peak
            leftStrut[0] = new(x0, springZ);
            leftStrut[1] = new(x0 + mullionW, springZ);
            leftStrut[2] = new(xMid, springZ + archH);
            leftStrut[3] = new(xMid - mullionW * 0.7f, springZ + archH);

            rightStrut[0] = new(x1 - mullionW, springZ);
            rightStrut[1] = new(x1, springZ);
            rightStrut[2] = new(xMid + mullionW * 0.7f, springZ + archH);
            rightStrut[3] = new(xMid, springZ + archH);

            AddExtruded2DPolygon(mesh, origin, right, up, normal, leftStrut, 0f, mullionR, uv, White);
            AddExtruded2DPolygon(mesh, origin, right, up, normal, rightStrut, 0f, mullionR, uv, White);
        }

        // Rose / oculus ring centered in the upper tympanum
        float roseR = MathF.Min(w * 0.16f, (h - springZ) * 0.34f);
        if (roseR > mullionW * 1.1f)
        {
            float roseZ = springZ + (h - springZ) * 0.55f;
            const int ringSegs = 8;
            float innerR = MathF.Max(1f, roseR - mullionW * 0.75f);
            Span<Vector2> seg = stackalloc Vector2[4];
            for (int i = 0; i < ringSegs; i++)
            {
                float a0 = (2f * MathF.PI * i) / ringSegs;
                float a1 = (2f * MathF.PI * (i + 1)) / ringSegs;
                seg[0] = new(innerR * MathF.Cos(a0), roseZ + innerR * MathF.Sin(a0));
                seg[1] = new(roseR * MathF.Cos(a0), roseZ + roseR * MathF.Sin(a0));
                seg[2] = new(roseR * MathF.Cos(a1), roseZ + roseR * MathF.Sin(a1));
                seg[3] = new(innerR * MathF.Cos(a1), roseZ + innerR * MathF.Sin(a1));
                AddExtruded2DPolygon(mesh, origin, right, up, normal, seg, 0f, mullionR, uv, White);
            }
        }
    }

    private static void BuildWindowMullions(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float w, float h, float r, float fw, float uv)
    {
        float hw = w * 0.5f;
        float frame = MathF.Min(fw, MathF.Min(w, h) * 0.18f);
        float barW = Math.Clamp(frame * 0.4f, 2f, 6f);
        float barR = r * 0.72f;

        // Outer frame + window sill
        AddDressedBox(mesh, origin, right, normal, up, -hw - frame, -hw, 0f, r, 0f, h, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, hw, hw + frame, 0f, r, 0f, h, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, -hw - frame * 1.15f, hw + frame * 1.15f, 0f, r, -frame * 0.7f, 0f, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, -hw - frame, hw + frame, 0f, r, h, h + frame * 0.8f, uv, White);

        // Evenly spaced vertical mullions
        int cols = Math.Clamp((int)MathF.Round(w / 48f), 2, 6);
        for (int i = 1; i < cols; i++)
        {
            float x = -hw + (w * i / cols);
            AddDressedBox(mesh, origin, right, normal, up, x - barW * 0.5f, x + barW * 0.5f, 0f, barR, 0f, h, uv, White);
        }

        // Evenly spaced horizontal transoms
        int rows = Math.Clamp((int)MathF.Round(h / 48f), 2, 6);
        for (int j = 1; j < rows; j++)
        {
            float z = h * j / rows;
            AddDressedBox(mesh, origin, right, normal, up, -hw, hw, 0f, barR, z - barW * 0.5f, z + barW * 0.5f, uv, White);
        }
    }

    private static void BuildStainedGlassPane(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float w, float h, float r, float uv, int seed)
    {
        float hw = w * 0.5f;
        float dBack = MathF.Min(r * 0.20f, 0.5f);
        float dFront = MathF.Min(r, dBack + MathF.Min(1f, r * 0.35f));

        int cols = Math.Clamp((int)MathF.Round(w / 32f), 2, 8);
        int rows = Math.Clamp((int)MathF.Round(h / 32f), 2, 8);
        var rng = new DecorRng(seed ^ 0x51A1ED);

        // Jewel-tone stained glass palette (warm gold, ruby, cobalt, emerald)
        ReadOnlySpan<Vector4> palette =
        [
            new Vector4(0.95f, 0.76f, 0.30f, 0.82f),
            new Vector4(0.82f, 0.24f, 0.28f, 0.82f),
            new Vector4(0.24f, 0.46f, 0.86f, 0.82f),
            new Vector4(0.26f, 0.72f, 0.48f, 0.82f),
        ];

        for (int j = 0; j < rows; j++)
        {
            float z0 = h * j / rows;
            float z1 = h * (j + 1) / rows;
            for (int i = 0; i < cols; i++)
            {
                float x0 = -hw + w * i / cols;
                float x1 = -hw + w * (i + 1) / cols;

                // Mirror left-right symmetrically like real leaded cathedral windows
                int symCol = Math.Min(i, cols - 1 - i);
                int idx = (symCol * 3 + j + (int)(rng.NextUInt() & 1)) % palette.Length;
                Vector4 tint = palette[idx];

                Vector3 P(float x, float z, float d) => origin + right * x + up * z + normal * d;
                Vector2 uv00 = new((x0 + hw) * uv, z0 * uv);
                Vector2 uv10 = new((x1 + hw) * uv, z0 * uv);
                Vector2 uv11 = new((x1 + hw) * uv, z1 * uv);
                Vector2 uv01 = new((x0 + hw) * uv, z1 * uv);

                // Front glass face (+normal)
                AddFlatQuad(mesh, P(x0, z0, dFront), P(x1, z0, dFront), P(x1, z1, dFront), P(x0, z1, dFront),
                    normal, uv00, uv10, uv11, uv01, tint);
                // Back glass face (-normal)
                AddFlatQuad(mesh, P(x1, z0, dBack), P(x0, z0, dBack), P(x0, z1, dBack), P(x1, z1, dBack),
                    -normal, uv10, uv00, uv01, uv11, tint);
            }
        }
    }

    // =============================================================================================
    //  Pillar Modules (strictly within ReliefDepth around [-w/2, +w/2] x [-d/2, +d/2] x [0, h])
    // =============================================================================================

    private static void BuildPillarPlinthCap(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 forward, Vector3 up,
        float w, float d, float h, float r, float uv)
    {
        float hx = w * 0.5f;
        float hy = d * 0.5f;
        float plinthH = MathF.Min(28f, h * 0.22f);
        float capH = MathF.Min(30f, h * 0.24f);

        // Two-stepped base plinth
        AddBox(mesh, origin, right, forward, up, -(hx + r), hx + r, -(hy + r), hy + r, 0f, plinthH * 0.58f, uv, White);
        AddBox(mesh, origin, right, forward, up, -(hx + r * 0.58f), hx + r * 0.58f, -(hy + r * 0.58f), hy + r * 0.58f, plinthH * 0.58f, plinthH, uv, White);

        // Two-stepped flared capital at top
        AddBox(mesh, origin, right, forward, up, -(hx + r * 0.52f), hx + r * 0.52f, -(hy + r * 0.52f), hy + r * 0.52f, h - capH, h - capH * 0.45f, uv, White);
        AddBox(mesh, origin, right, forward, up, -(hx + r), hx + r, -(hy + r), hy + r, h - capH * 0.45f, h, uv, White);
    }

    private static void BuildPillarFlutedCollar(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 forward, Vector3 up,
        float w, float d, float h, float r, float uv)
    {
        BuildPillarPlinthCap(mesh, origin, right, forward, up, w, d, h, r, uv);

        float hx = w * 0.5f;
        float hy = d * 0.5f;
        float plinthH = MathF.Min(28f, h * 0.22f);
        float capH = MathF.Min(30f, h * 0.24f);
        float shaftZ0 = plinthH;
        float shaftZ1 = MathF.Max(shaftZ0 + 1f, h - capH);

        // Mid-height decorative collar ring (protruding up to full r)
        float midZ = h * 0.5f;
        float collarH = MathF.Min(12f, h * 0.08f);
        AddBox(mesh, origin, right, forward, up,
            -(hx + r), hx + r, -(hy + r), hy + r,
            midZ - collarH * 0.5f, midZ + collarH * 0.5f, uv, White);

        // Vertical fluted ribs on all 4 faces (strictly within r * 0.65)
        float ribR = r * 0.65f;
        float ribW = Math.Clamp(MathF.Min(w, d) * 0.12f, 2f, 8f);
        int countX = Math.Clamp((int)MathF.Round(w / 24f), 2, 4);
        int countY = Math.Clamp((int)MathF.Round(d / 24f), 2, 4);

        for (int i = 0; i < countX; i++)
        {
            float t = (i + 0.5f) / countX;
            float x = -hx + w * t;
            // +forward and -forward faces
            AddBox(mesh, origin, right, forward, up, x - ribW * 0.5f, x + ribW * 0.5f, hy, hy + ribR, shaftZ0, shaftZ1, uv, White);
            AddBox(mesh, origin, right, forward, up, x - ribW * 0.5f, x + ribW * 0.5f, -(hy + ribR), -hy, shaftZ0, shaftZ1, uv, White);
        }
        for (int j = 0; j < countY; j++)
        {
            float t = (j + 0.5f) / countY;
            float y = -hy + d * t;
            // +right and -right faces
            AddBox(mesh, origin, right, forward, up, hx, hx + ribR, y - ribW * 0.5f, y + ribW * 0.5f, shaftZ0, shaftZ1, uv, White);
            AddBox(mesh, origin, right, forward, up, -(hx + ribR), -hx, y - ribW * 0.5f, y + ribW * 0.5f, shaftZ0, shaftZ1, uv, White);
        }
    }

    private static void BuildPillarTechBrace(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 forward, Vector3 up,
        float w, float d, float h, float r, float uv)
    {
        float hx = w * 0.5f;
        float hy = d * 0.5f;
        float cornerSpanX = MathF.Min(hx * 0.45f, 14f);
        float cornerSpanY = MathF.Min(hy * 0.45f, 14f);
        float railR = r * 0.78f;

        // 4 full-height corner L-braces strictly within hx+r, hy+r
        for (int sx = -1; sx <= 1; sx += 2)
        for (int sy = -1; sy <= 1; sy += 2)
        {
            float x0 = sx < 0 ? -(hx + railR) : hx - cornerSpanX;
            float x1 = sx < 0 ? -hx + cornerSpanX : hx + railR;
            float yEdge0 = sy < 0 ? -(hy + railR) : hy;
            float yEdge1 = sy < 0 ? -hy : hy + railR;
            AddBox(mesh, origin, right, forward, up, x0, x1, yEdge0, yEdge1, 0f, h, uv, White);

            float y0 = sy < 0 ? -(hy + railR) : hy - cornerSpanY;
            float y1 = sy < 0 ? -hy + cornerSpanY : hy + railR;
            float xEdge0 = sx < 0 ? -(hx + railR) : hx;
            float xEdge1 = sx < 0 ? -hx : hx + railR;
            AddBox(mesh, origin, right, forward, up, xEdge0, xEdge1, y0, y1, 0f, h, uv, White);
        }

        // Clamping bands at base, mid, and crown (up to full r)
        float bandH = MathF.Min(14f, h * 0.1f);
        AddBox(mesh, origin, right, forward, up, -(hx + r), hx + r, -(hy + r), hy + r, 0f, bandH, uv, White);
        AddBox(mesh, origin, right, forward, up, -(hx + r), hx + r, -(hy + r), hy + r, h * 0.5f - bandH * 0.4f, h * 0.5f + bandH * 0.4f, uv, White);
        AddBox(mesh, origin, right, forward, up, -(hx + r), hx + r, -(hy + r), hy + r, h - bandH, h, uv, White);
    }

    // =============================================================================================
    //  Wall Bay & Ceiling Vault Modules (strictly within d in [0, r] along +normal)
    // =============================================================================================

    private static void BuildButtressRib(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float w, float h, float r, float fw, float uv)
    {
        float ribW = MathF.Min(w, fw);
        float hw = ribW * 0.5f;
        float footH = MathF.Min(28f, h * 0.2f);
        float capH = MathF.Min(22f, h * 0.16f);

        // Stepped base plinth hugging wall
        AddDressedBox(mesh, origin, right, normal, up, -hw * 1.15f, hw * 1.15f, 0f, r, 0f, footH, uv, White);
        // Main shaft
        AddDressedBox(mesh, origin, right, normal, up, -hw, hw, 0f, r * 0.82f, footH, MathF.Max(footH + 1f, h - capH), uv, White);
        // Sloped buttress cap (extruded along right across [-hw, +hw])
        float zCap0 = MathF.Max(footH, h - capH);
        Span<Vector2> capSide = stackalloc Vector2[4]
        {
            new(0f, zCap0),
            new(r * 0.95f, zCap0),
            new(r * 0.30f, h),
            new(0f, h),
        };
        AddExtruded2DPolygon(mesh, origin, normal, up, right, capSide, -hw * 1.08f, hw * 1.08f, uv, White);
    }

    private static void BuildCeilingGirder(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float spanW, float dropR, float beamW, float uv)
    {
        float hw = spanW * 0.5f;
        float hb = beamW * 0.5f;
        float flangeD = MathF.Max(1.5f, dropR * 0.22f);
        float webHalfW = MathF.Max(1f, hb * 0.34f);

        // Upper flange against ceiling (d in [0, flangeD])
        AddBox(mesh, origin, right, normal, up, -hw, hw, 0f, flangeD, -hb, hb, uv, White);
        // Central structural web (d in [flangeD, dropR - flangeD])
        AddBox(mesh, origin, right, normal, up, -hw, hw, flangeD, MathF.Max(flangeD + 0.5f, dropR - flangeD), -webHalfW, webHalfW, uv, White);
        // Lower flange at bottom of girder (d in [dropR - flangeD, dropR])
        AddBox(mesh, origin, right, normal, up, -hw, hw, MathF.Max(0f, dropR - flangeD), dropR, -hb, hb, uv, White);

        // Periodic web stiffener plates along span
        int bays = Math.Clamp((int)MathF.Round(spanW / 64f), 2, 12);
        float stiffW = Math.Clamp(beamW * 0.16f, 1.5f, 4f);
        for (int i = 0; i <= bays; i++)
        {
            float x = -hw + (spanW * i / bays);
            AddBox(mesh, origin, right, normal, up,
                MathF.Max(-hw, x - stiffW * 0.5f), MathF.Min(hw, x + stiffW * 0.5f),
                flangeD, MathF.Max(flangeD + 0.5f, dropR - flangeD),
                -hb * 0.92f, hb * 0.92f, uv, White);
        }
    }

    private static void BuildVaultRib(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float spanW, float dropR, float ribW, float uv)
    {
        float hw = spanW * 0.5f;
        float hr = ribW * 0.5f;
        const int segs = 10;

        // Arch rib curves smoothly across [-hw, +hw]: deeper springings at edges (d = dropR),
        // graceful arched soffit rising toward crown (d = dropR * 0.38), staying strictly in [0, dropR].
        Span<Vector2> ribSeg = stackalloc Vector2[4];
        for (int i = 0; i < segs; i++)
        {
            float t0 = (float)i / segs;
            float t1 = (float)(i + 1) / segs;
            float x0 = -hw + spanW * t0;
            float x1 = -hw + spanW * t1;
            float d0 = dropR * (0.38f + 0.62f * MathF.Pow(2f * t0 - 1f, 2f));
            float d1 = dropR * (0.38f + 0.62f * MathF.Pow(2f * t1 - 1f, 2f));

            ribSeg[0] = new(x0, 0f);
            ribSeg[1] = new(x1, 0f);
            ribSeg[2] = new(x1, d1);
            ribSeg[3] = new(x0, d0);
            AddExtruded2DPolygon(mesh, origin, right, normal, up, ribSeg, -hr, hr, uv, White);
        }

        // Central vault keystone boss
        float keyW = MathF.Min(ribW * 0.9f, spanW * 0.14f);
        AddBox(mesh, origin, right, normal, up, -keyW * 0.5f, keyW * 0.5f, 0f, dropR * 0.62f, -hr * 1.15f, hr * 1.15f, uv, White);
    }

    private static void BuildWallPilaster(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float w, float h, float r, float fw, float uv)
    {
        float pilW = MathF.Min(w, fw);
        float hw = pilW * 0.5f;
        float baseH = MathF.Min(22f, h * 0.16f);
        float capH = MathF.Min(20f, h * 0.15f);

        // Stepped base
        AddDressedBox(mesh, origin, right, normal, up, -hw * 1.15f, hw * 1.15f, 0f, r, 0f, baseH * 0.6f, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, -hw * 1.05f, hw * 1.05f, 0f, r * 0.85f, baseH * 0.6f, baseH, uv, White);

        // Grooved shaft (backing plate + 3 raised vertical reed strips)
        float shaftZ0 = baseH;
        float shaftZ1 = MathF.Max(shaftZ0 + 1f, h - capH);
        AddDressedBox(mesh, origin, right, normal, up, -hw, hw, 0f, r * 0.55f, shaftZ0, shaftZ1, uv, White);
        float reedW = pilW * 0.18f;
        for (int i = -1; i <= 1; i++)
        {
            float cx = i * pilW * 0.32f;
            AddDressedBox(mesh, origin, right, normal, up, cx - reedW * 0.5f, cx + reedW * 0.5f, r * 0.55f, r * 0.82f, shaftZ0, shaftZ1, uv, White);
        }

        // Stepped capital
        AddDressedBox(mesh, origin, right, normal, up, -hw * 1.08f, hw * 1.08f, 0f, r * 0.88f, shaftZ1, shaftZ1 + capH * 0.45f, uv, White);
        AddDressedBox(mesh, origin, right, normal, up, -hw * 1.22f, hw * 1.22f, 0f, r, shaftZ1 + capH * 0.45f, h, uv, White);
    }

    private static void BuildBioRib(
        DecorMeshData mesh, Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        float w, float h, float r, float fw, float uv)
    {
        float ribW = MathF.Min(w, fw);
        float hw = ribW * 0.5f;
        const int segs = 8;
        Span<Vector2> seg = stackalloc Vector2[4];
        for (int i = 0; i < segs; i++)
        {
            float t0 = (float)i / segs;
            float t1 = (float)(i + 1) / segs;
            float z0 = h * t0;
            float z1 = h * t1;

            // Organic bowed silhouette tapering cleanly toward ends, peaking at r in center
            float bulge0 = 0.35f + 0.65f * MathF.Sin(t0 * MathF.PI);
            float bulge1 = 0.35f + 0.65f * MathF.Sin(t1 * MathF.PI);
            float d0 = r * bulge0;
            float d1 = r * bulge1;
            float segHw = hw * (0.68f + 0.32f * MathF.Sin((t0 + t1) * 0.5f * MathF.PI));

            seg[0] = new(0f, z0);
            seg[1] = new(d0, z0);
            seg[2] = new(d1, z1);
            seg[3] = new(0f, z1);
            AddExtruded2DPolygon(mesh, origin, normal, up, right, seg, -segHw, segHw, uv, White);

            // Chitinous transverse ridge nodule between segments (strictly <= r)
            if (i > 0 && i < segs)
            {
                float nodD = MathF.Min(r, d0 * 1.08f);
                AddBox(mesh, origin, right, normal, up,
                    -segHw * 1.12f, segHw * 1.12f,
                    0f, nodD,
                    z0 - h * 0.018f, z0 + h * 0.018f, uv, new Vector4(0.92f, 0.96f, 0.90f, 1f));
            }
        }
    }
}
