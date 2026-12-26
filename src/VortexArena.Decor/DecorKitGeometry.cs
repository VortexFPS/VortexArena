using System.Numerics;

namespace VortexArena.Decor;

/// <summary>
/// Dimensional and local-frame inputs for <see cref="DecorKitGeometry.GenerateModule"/>.
///
/// Surface-mounted modules (doorway frames, windows, buttresses, pilasters, girders, vault ribs) use the
/// unified convention: <see cref="Origin"/> sits on the host surface plane, <see cref="Normal"/> points into
/// the room, <see cref="Right"/> spans <c>[-Width/2, +Width/2]</c>, and <see cref="Up"/> spans <c>[0, Height]</c>
/// (or across the member width for horizontal ceiling ribs). All surface-mounted geometry stays within
/// <c>[0, ReliefDepth]</c> along <see cref="Normal"/>.
///
/// Pillar modules wrap a pillar centered at <see cref="Origin"/> (base center) with footprint
/// <c>[-Width/2, +Width/2]</c> along <see cref="Right"/> and <c>[-Depth/2, +Depth/2]</c> along
/// <see cref="Normal"/>, height <c>[0, Height]</c> along <see cref="Up"/>, and stay strictly within
/// <see cref="ReliefDepth"/> outside that footprint.
/// </summary>
public readonly record struct DecorModuleSpec(
    Vector3 Origin,
    Vector3 Right,
    Vector3 Up,
    Vector3 Normal,
    float Width,
    float Height,
    float Depth,
    float ReliefDepth,
    float FrameWidth = 16f,
    float UvScale = 1f / 64f,
    int Seed = 0);

/// <summary>
/// Pure Godot-free parametric kit geometry generator (backlog D12):
/// 12 extruded 2D profile sweeps with mitered corners and end caps,
/// 18 architectural modules sized dynamically to measured openings/bays/pillars, and
/// procedural props and soft foliage clusters.
///
/// All geometry is 100% deterministic, strictly finite (zero NaN/Infinity), outward-wound in Quake Z-up
/// clockwise convention, and honours requested span and relief bounds.
/// </summary>
public static partial class DecorKitGeometry
{
    private static readonly Vector4 White = Vector4.One;

    /// <summary>All supported sweep profile IDs, sorted deterministically.</summary>
    public static IReadOnlyList<string> SweepProfileIds { get; } = new[]
    {
        "bio_tendril",
        "cable_bundle",
        "cornice_cove",
        "cornice_stepped",
        "pipe_single",
        "pipe_twin",
        "rail_bar",
        "skirting_bevel",
        "skirting_heavy",
        "trim_deco",
        "trim_gothic",
        "trim_strip",
        "wainscot",
    };

    /// <summary>All supported parametric architectural module IDs, sorted deterministically.</summary>
    public static IReadOnlyList<string> ModuleIds { get; } = new[]
    {
        "bio_rib",
        "buttress_rib",
        "carapace",
        "ceiling_girder",
        "conduit",
        "flat_lintel",
        "heat_sink",
        "industrial_frame",
        "lancet",
        "lattice",
        "order_deco",
        "order_gothic",
        "order_masonry",
        "order_module",
        "order_organic",
        "order_plate",
        "order_tile",
        "order_timber",
        "pillar_fluted_collar",
        "pillar_plinth_cap",
        "pillar_tech_brace",
        "pointed_arch",
        "reliquary",
        "round_arch",
        "service_bay",
        "stained_glass_pane",
        "sunburst",
        "tech_bulkhead_frame",
        "vault_rib",
        "wall_pilaster",
        "window_mullions",
        "window_tracery",
    };

    /// <summary>All supported procedural prop, lighting fixture, and foliage IDs, sorted deterministically.</summary>
    public static IReadOnlyList<string> PropIds { get; } = new[]
    {
        "alien_tendrils",
        "autumn_drift",
        "barrel_cyl",
        "bio_pod_lamp",
        "brazier",
        "ceiling_pendant",
        "console_panel",
        "crate_box",
        "crate_stack",
        "fern_cluster",
        "forest_litter",
        "glow_rune",
        "grass_tuft",
        "hanging_vines",
        "ivy_patch",
        "moss_clump",
        "neon_strip",
        "pipe_valve",
        "rubble_fan",
        "rune_tablet",
        "spider_web",
        "spore_cluster",
        "spore_litter",
        "steam_gauge",
        "steampunk_lantern",
        "torch_sconce",
        "vent_grate",
        "wall_banner",
        "wall_lamp_tech",
        "workshop_spill",
    };

    private static readonly HashSet<string> SweepSet = new(SweepProfileIds, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ModuleSet = new(ModuleIds, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> PropSet = new(PropIds, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The modules that go round an opening and leave it free. Every other one is made for a wall or a pillar and would
    /// stand in the middle of the doorway.
    /// </summary>
    public static bool IsDoorFrame(string? id)
        => id?.ToLowerInvariant() is "flat_lintel" or "industrial_frame" or "pointed_arch" or "round_arch" or "tech_bulkhead_frame";

    public static bool IsKnownSweepProfile(string? id) => !string.IsNullOrEmpty(id) && SweepSet.Contains(id);
    public static bool IsKnownModule(string? id) => !string.IsNullOrEmpty(id) && ModuleSet.Contains(id);
    public static bool IsKnownProp(string? id) => !string.IsNullOrEmpty(id) && PropSet.Contains(id);

    /// <summary>Check whether <paramref name="id"/> is registered for the given <see cref="DecorKitRuleKind"/>.</summary>
    public static bool IsKnownKitId(DecorKitRuleKind kind, string? id) => kind switch
    {
        DecorKitRuleKind.Sweep => IsKnownSweepProfile(id),
        DecorKitRuleKind.Module => IsKnownModule(id),
        DecorKitRuleKind.Prop or DecorKitRuleKind.LightFixture or DecorKitRuleKind.FoliageCluster => IsKnownProp(id),
        _ => false,
    };

    // =============================================================================================
    //  Deterministic Seeded PRNG (no Random.Shared / platform variance)
    // =============================================================================================

    internal struct DecorRng
    {
        private uint _state;

        public DecorRng(int seed)
        {
            _state = unchecked((uint)seed * 0x9E3779B9u ^ 0x85EBCA6Bu);
            if (_state == 0)
                _state = 0xA5A5A5A5u;
        }

        public uint NextUInt()
        {
            _state = unchecked(_state + 0x9E3779B9u);
            uint z = _state;
            z = unchecked((z ^ (z >> 16)) * 0x85EBCA6Bu);
            z = unchecked((z ^ (z >> 13)) * 0xC2B2AE35u);
            return z ^ (z >> 16);
        }

        public float NextFloat() => (NextUInt() >> 8) * (1f / 16777216f);

        public float Range(float min, float max) => min + (max - min) * NextFloat();
    }

    // =============================================================================================
    //  Orthonormal Basis & Mesh Construction Helpers
    // =============================================================================================

    internal static void OrthonormalizeBasis(
        Vector3 rightHint, Vector3 upHint, Vector3 normalHint,
        out Vector3 right, out Vector3 up, out Vector3 normal)
    {
        normal = SafeNormalize(normalHint, Vector3.UnitY);

        Vector3 u = upHint - normal * Vector3.Dot(upHint, normal);
        if (u.LengthSquared() < 1e-8f)
        {
            Vector3 fallback = MathF.Abs(normal.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX;
            u = fallback - normal * Vector3.Dot(fallback, normal);
        }
        up = Vector3.Normalize(u);

        Vector3 r = rightHint - normal * Vector3.Dot(rightHint, normal) - up * Vector3.Dot(rightHint, up);
        if (r.LengthSquared() < 1e-8f)
            r = Vector3.Cross(normal, up);
        right = Vector3.Normalize(r);
    }

    internal static void OrthonormalizePropBasis(
        Vector3 forwardHint, Vector3 upHint,
        out Vector3 right, out Vector3 forward, out Vector3 up)
    {
        forward = SafeNormalize(forwardHint, Vector3.UnitY);
        Vector3 u = upHint - forward * Vector3.Dot(upHint, forward);
        if (u.LengthSquared() < 1e-8f)
        {
            Vector3 fallback = MathF.Abs(forward.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX;
            u = fallback - forward * Vector3.Dot(fallback, forward);
        }
        up = Vector3.Normalize(u);
        right = Vector3.Normalize(Vector3.Cross(forward, up));
    }

    internal static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z))
            return fallback;
        float lenSq = v.LengthSquared();
        return lenSq > 1e-10f ? v / MathF.Sqrt(lenSq) : fallback;
    }

    /// <summary>
    /// Emit one outward-wound clockwise triangle (Quake Z-up / Godot 4 convention:
    /// <c>Dot(Cross(p2 - p0, p1 - p0), normal) &gt; 0</c>). Degenerate sliver triangles are skipped cleanly.
    /// </summary>
    internal static void AddTriangle(
        DecorMeshData mesh,
        Vector3 p0, Vector3 p1, Vector3 p2,
        Vector3 n0, Vector3 n1, Vector3 n2,
        Vector2 uv0, Vector2 uv1, Vector2 uv2,
        Vector4 c0, Vector4 c1, Vector4 c2)
    {
        Vector3 geo = Vector3.Cross(p2 - p0, p1 - p0);
        float geoLenSq = geo.LengthSquared();
        if (!float.IsFinite(geoLenSq) || geoLenSq < 1e-10f)
            return;

        Vector3 geoN = geo / MathF.Sqrt(geoLenSq);
        n0 = SafeNormalize(n0, geoN);
        n1 = SafeNormalize(n1, geoN);
        n2 = SafeNormalize(n2, geoN);

        Vector3 avgN = n0 + n1 + n2;
        float dot = Vector3.Dot(geo, avgN);
        if (MathF.Abs(dot) < 1e-9f)
        {
            n0 = n1 = n2 = geoN;
        }
        else if (dot < 0f)
        {
            (p1, p2) = (p2, p1);
            (n1, n2) = (n2, n1);
            (uv1, uv2) = (uv2, uv1);
            (c1, c2) = (c2, c1);
        }

        int baseIdx = mesh.Vertices.Count;
        mesh.Vertices.Add(p0);
        mesh.Vertices.Add(p1);
        mesh.Vertices.Add(p2);
        mesh.Normals.Add(n0);
        mesh.Normals.Add(n1);
        mesh.Normals.Add(n2);
        mesh.Uvs.Add(uv0);
        mesh.Uvs.Add(uv1);
        mesh.Uvs.Add(uv2);
        mesh.Colors.Add(c0);
        mesh.Colors.Add(c1);
        mesh.Colors.Add(c2);
        mesh.Indices.Add(baseIdx);
        mesh.Indices.Add(baseIdx + 1);
        mesh.Indices.Add(baseIdx + 2);
    }

    internal static void AddFlatQuad(
        DecorMeshData mesh,
        Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
        Vector3 outwardHint,
        Vector2 uv0, Vector2 uv1, Vector2 uv2, Vector2 uv3,
        Vector4 color)
    {
        Vector3 geo = Vector3.Cross(p2 - p0, p1 - p0);
        if (geo.LengthSquared() < 1e-10f)
            geo = Vector3.Cross(p3 - p0, p2 - p0);
        if (geo.LengthSquared() < 1e-10f)
            return;

        Vector3 faceN = Vector3.Normalize(geo);
        if (Vector3.Dot(faceN, outwardHint) < 0f)
            faceN = -faceN;

        // Share the diagonal only inside the same flat face. Keep independent hard normals
        // and UV seams at every bevel. Degenerate/folded quads still use the triangle fixer.
        float first = Vector3.Dot(Vector3.Cross(p2 - p0, p1 - p0), faceN);
        float second = Vector3.Dot(Vector3.Cross(p3 - p0, p2 - p0), faceN);
        if (MathF.Abs(first) < 1e-5f || MathF.Abs(second) < 1e-5f || first * second < 0)
        {
            AddTriangle(mesh, p0, p1, p2, faceN, faceN, faceN, uv0, uv1, uv2, color, color, color);
            AddTriangle(mesh, p0, p2, p3, faceN, faceN, faceN, uv0, uv2, uv3, color, color, color);
            return;
        }
        if (first < 0)
        {
            (p1,p3) = (p3,p1);
            (uv1,uv3) = (uv3,uv1);
        }
        int start = mesh.Vertices.Count;
        mesh.Vertices.Add(p0);
        mesh.Vertices.Add(p1);
        mesh.Vertices.Add(p2);
        mesh.Vertices.Add(p3);
        mesh.Uvs.Add(uv0);
        mesh.Uvs.Add(uv1);
        mesh.Uvs.Add(uv2);
        mesh.Uvs.Add(uv3);
        for (int i = 0; i < 4; i++)
        {
            mesh.Normals.Add(faceN);
            mesh.Colors.Add(color);
        }
        mesh.Indices.Add(start);
        mesh.Indices.Add(start+1);
        mesh.Indices.Add(start+2);
        mesh.Indices.Add(start);
        mesh.Indices.Add(start+2);
        mesh.Indices.Add(start+3);
    }

    internal static void AddDoubleSidedQuad(
        DecorMeshData mesh,
        Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
        Vector3 outwardHint,
        Vector2 uv0, Vector2 uv1, Vector2 uv2, Vector2 uv3,
        Vector4 color)
    {
        AddFlatQuad(mesh, p0, p1, p2, p3, outwardHint, uv0, uv1, uv2, uv3, color);
        AddFlatQuad(mesh, p0, p3, p2, p1, -outwardHint, uv0, uv3, uv2, uv1, color);
    }

    /// <summary>
    /// Emit an oriented 6-face box in local <c>(right, forward, up)</c> coordinates with world-unit UVs.
    /// </summary>
    internal static void AddBox(
        DecorMeshData mesh,
        Vector3 origin, Vector3 right, Vector3 forward, Vector3 up,
        float x0, float x1, float y0, float y1, float z0, float z1,
        float uvScale, Vector4 color)
    {
        if (x1 < x0) (x0, x1) = (x1, x0);
        if (y1 < y0) (y0, y1) = (y1, y0);
        if (z1 < z0) (z0, z1) = (z1, z0);

        float dx = x1 - x0;
        float dy = y1 - y0;
        float dz = z1 - z0;
        if (dx < 1e-4f || dy < 1e-4f || dz < 1e-4f)
            return;

        Vector3 P(float x, float y, float z) => origin + right * x + forward * y + up * z;

        Vector3 v000 = P(x0, y0, z0);
        Vector3 v100 = P(x1, y0, z0);
        Vector3 v110 = P(x1, y1, z0);
        Vector3 v010 = P(x0, y1, z0);
        Vector3 v001 = P(x0, y0, z1);
        Vector3 v101 = P(x1, y0, z1);
        Vector3 v111 = P(x1, y1, z1);
        Vector3 v011 = P(x0, y1, z1);

        float ux = dx * uvScale, uy = dy * uvScale, uz = dz * uvScale;

        // +forward (front)
        AddFlatQuad(mesh, v010, v110, v111, v011, forward,
            new(0, 0), new(ux, 0), new(ux, uz), new(0, uz), color);
        // -forward (back)
        AddFlatQuad(mesh, v100, v000, v001, v101, -forward,
            new(0, 0), new(ux, 0), new(ux, uz), new(0, uz), color);
        // +right
        AddFlatQuad(mesh, v110, v100, v101, v111, right,
            new(0, 0), new(uy, 0), new(uy, uz), new(0, uz), color);
        // -right
        AddFlatQuad(mesh, v000, v010, v011, v001, -right,
            new(0, 0), new(uy, 0), new(uy, uz), new(0, uz), color);
        // +up (top)
        AddFlatQuad(mesh, v001, v011, v111, v101, up,
            new(0, 0), new(0, uy), new(ux, uy), new(ux, 0), color);
        // -up (bottom)
        AddFlatQuad(mesh, v000, v100, v110, v010, -up,
            new(0, 0), new(ux, 0), new(ux, uy), new(0, uy), color);
    }

    /// <summary>
    /// Emit a regular N-sided prism, cylinder, frustum, or cone along <paramref name="axis"/>.
    /// </summary>
    internal static void AddPrism(
        DecorMeshData mesh,
        Vector3 baseCenter, Vector3 radialX, Vector3 radialY, Vector3 axis,
        float radiusBottom, float radiusTop, float height,
        int sides, float uvScale, Vector4 color,
        bool smoothNormals = false, bool capBottom = true, bool capTop = true)
    {
        if (sides < 3 || height < 1e-4f || (radiusBottom < 1e-4f && radiusTop < 1e-4f))
            return;

        float dr = radiusBottom - radiusTop;
        float slantLen = MathF.Sqrt(height * height + dr * dr);
        float radialComp = height / slantLen;
        float axisComp = dr / slantLen;

        Vector3 topCenter = baseCenter + axis * height;
        float circum = 2f * MathF.PI * MathF.Max(radiusBottom, radiusTop);
        float vTop = height * uvScale;

        for (int i = 0; i < sides; i++)
        {
            float a0 = (2f * MathF.PI * i) / sides;
            float a1 = (2f * MathF.PI * ((i + 1) % sides)) / sides;
            float u0 = (circum * i / sides) * uvScale;
            float u1 = (circum * (i + 1) / sides) * uvScale;

            Vector3 dir0 = radialX * MathF.Cos(a0) + radialY * MathF.Sin(a0);
            Vector3 dir1 = radialX * MathF.Cos(a1) + radialY * MathF.Sin(a1);
            Vector3 b0 = baseCenter + dir0 * radiusBottom;
            Vector3 b1 = baseCenter + dir1 * radiusBottom;
            Vector3 t0 = topCenter + dir0 * radiusTop;
            Vector3 t1 = topCenter + dir1 * radiusTop;

            Vector3 n0 = Vector3.Normalize(dir0 * radialComp + axis * axisComp);
            Vector3 n1 = Vector3.Normalize(dir1 * radialComp + axis * axisComp);
            Vector3 nMid = SafeNormalize(n0 + n1, dir0);

            if (radiusBottom >= 1e-4f && radiusTop >= 1e-4f)
            {
                if (smoothNormals)
                {
                    AddTriangle(mesh, b0, b1, t1, n0, n1, n1, new(u0, 0), new(u1, 0), new(u1, vTop), color, color, color);
                    AddTriangle(mesh, b0, t1, t0, n0, n1, n0, new(u0, 0), new(u1, vTop), new(u0, vTop), color, color, color);
                }
                else
                {
                    AddFlatQuad(mesh, b0, b1, t1, t0, nMid, new(u0, 0), new(u1, 0), new(u1, vTop), new(u0, vTop), color);
                }
            }
            else if (radiusBottom >= 1e-4f)
            {
                // Pointed cone at topCenter
                Vector3 sn0 = smoothNormals ? n0 : nMid;
                Vector3 sn1 = smoothNormals ? n1 : nMid;
                AddTriangle(mesh, b0, b1, topCenter, sn0, sn1, nMid,
                    new(u0, 0), new(u1, 0), new((u0 + u1) * 0.5f, vTop), color, color, color);
            }
            else
            {
                // Inverted cone from baseCenter
                Vector3 sn0 = smoothNormals ? n0 : nMid;
                Vector3 sn1 = smoothNormals ? n1 : nMid;
                AddTriangle(mesh, baseCenter, t1, t0, nMid, sn1, sn0,
                    new((u0 + u1) * 0.5f, 0), new(u1, vTop), new(u0, vTop), color, color, color);
            }

            if (capBottom && radiusBottom >= 1e-4f)
            {
                AddTriangle(mesh, baseCenter, b1, b0, -axis, -axis, -axis,
                    new(0.5f, 0.5f),
                    new(0.5f + MathF.Cos(a1) * radiusBottom * uvScale, 0.5f + MathF.Sin(a1) * radiusBottom * uvScale),
                    new(0.5f + MathF.Cos(a0) * radiusBottom * uvScale, 0.5f + MathF.Sin(a0) * radiusBottom * uvScale),
                    color, color, color);
            }

            if (capTop && radiusTop >= 1e-4f)
            {
                AddTriangle(mesh, topCenter, t0, t1, axis, axis, axis,
                    new(0.5f, 0.5f),
                    new(0.5f + MathF.Cos(a0) * radiusTop * uvScale, 0.5f + MathF.Sin(a0) * radiusTop * uvScale),
                    new(0.5f + MathF.Cos(a1) * radiusTop * uvScale, 0.5f + MathF.Sin(a1) * radiusTop * uvScale),
                    color, color, color);
            }
        }
    }

    /// <summary>
    /// Extrude any simple 2D polygon defined in local <c>(right, up)</c> coordinates from
    /// <paramref name="depthStart"/> to <paramref name="depthEnd"/> along <paramref name="normal"/>.
    /// Caps are triangulated with exact 2D ear-clipping; side faces receive outward normals.
    /// </summary>
    internal static void AddExtruded2DPolygon(
        DecorMeshData mesh,
        Vector3 origin, Vector3 right, Vector3 up, Vector3 normal,
        ReadOnlySpan<Vector2> poly,
        float depthStart, float depthEnd,
        float uvScale, Vector4 color,
        bool capFront = true, bool capBack = true)
    {
        if (poly.Length < 3 || MathF.Abs(depthEnd - depthStart) < 1e-4f)
            return;

        if (depthEnd < depthStart)
            (depthStart, depthEnd) = (depthEnd, depthStart);

        List<Vector2> ccw = NormalizeSimplePolygonCcw(poly);
        if (ccw.Count < 3)
            return;

        Vector3 To3D(Vector2 p, float d) => origin + right * p.X + up * p.Y + normal * d;

        // Side faces around perimeter
        float arc = 0f;
        float depthSpan = (depthEnd - depthStart) * uvScale;
        for (int i = 0; i < ccw.Count; i++)
        {
            Vector2 a = ccw[i];
            Vector2 b = ccw[(i + 1) % ccw.Count];
            Vector2 edge = b - a;
            float edgeLen = edge.Length();
            if (edgeLen < 1e-5f)
                continue;

            // Outward 2D normal for CCW loop is (edge.Y, -edge.X)
            Vector3 sideOut = SafeNormalize(right * edge.Y - up * edge.X, right);
            float u0 = arc * uvScale;
            float u1 = (arc + edgeLen) * uvScale;
            arc += edgeLen;

            AddFlatQuad(
                mesh,
                To3D(a, depthStart), To3D(b, depthStart), To3D(b, depthEnd), To3D(a, depthEnd),
                sideOut,
                new(u0, 0f), new(u1, 0f), new(u1, depthSpan), new(u0, depthSpan),
                color);
        }

        // Ear-clipped front & back caps
        if (capFront || capBack)
        {
            List<(int A, int B, int C)> tris = TriangulateSimplePolygon2D(ccw);
            for (int t = 0; t < tris.Count; t++)
            {
                (int ia, int ib, int ic) = tris[t];
                Vector2 pa = ccw[ia], pb = ccw[ib], pc = ccw[ic];
                Vector2 uva = pa * uvScale, uvb = pb * uvScale, uvc = pc * uvScale;

                if (capFront)
                {
                    AddTriangle(mesh,
                        To3D(pa, depthEnd), To3D(pb, depthEnd), To3D(pc, depthEnd),
                        normal, normal, normal, uva, uvb, uvc, color, color, color);
                }
                if (capBack)
                {
                    AddTriangle(mesh,
                        To3D(pa, depthStart), To3D(pc, depthStart), To3D(pb, depthStart),
                        -normal, -normal, -normal, uva, uvc, uvb, color, color, color);
                }
            }
        }
    }

    internal static List<Vector2> NormalizeSimplePolygonCcw(ReadOnlySpan<Vector2> poly)
    {
        var pts = new List<Vector2>(poly.Length);
        for (int i = 0; i < poly.Length; i++)
        {
            Vector2 p = poly[i];
            if (pts.Count == 0 || Vector2.DistanceSquared(pts[^1], p) > 1e-8f)
                pts.Add(p);
        }
        if (pts.Count >= 2 && Vector2.DistanceSquared(pts[0], pts[^1]) <= 1e-8f)
            pts.RemoveAt(pts.Count - 1);

        if (pts.Count < 3)
            return pts;

        float area2 = 0f;
        for (int i = 0; i < pts.Count; i++)
        {
            Vector2 a = pts[i];
            Vector2 b = pts[(i + 1) % pts.Count];
            area2 += a.X * b.Y - b.X * a.Y;
        }
        if (area2 < 0f)
            pts.Reverse();

        return pts;
    }

    /// <summary>
    /// Deterministic 2D ear-clipping triangulator for any simple CCW polygon (including concave moldings/arches).
    /// </summary>
    internal static List<(int A, int B, int C)> TriangulateSimplePolygon2D(IReadOnlyList<Vector2> ccw)
    {
        var result = new List<(int, int, int)>(Math.Max(0, ccw.Count - 2));
        if (ccw.Count < 3)
            return result;

        var idx = new List<int>(ccw.Count);
        for (int i = 0; i < ccw.Count; i++)
            idx.Add(i);

        int guard = ccw.Count * ccw.Count;
        while (idx.Count > 3 && guard-- > 0)
        {
            bool clipped = false;
            int n = idx.Count;
            for (int i = 0; i < n; i++)
            {
                int iPrev = idx[(i - 1 + n) % n];
                int iCurr = idx[i];
                int iNext = idx[(i + 1) % n];

                Vector2 a = ccw[iPrev];
                Vector2 b = ccw[iCurr];
                Vector2 c = ccw[iNext];

                float cross = Cross2D(a, b, c);
                if (cross <= 1e-7f)
                    continue;

                bool containsOther = false;
                for (int j = 0; j < n; j++)
                {
                    int k = idx[j];
                    if (k == iPrev || k == iCurr || k == iNext)
                        continue;
                    if (PointInTriangle2D(ccw[k], a, b, c))
                    {
                        containsOther = true;
                        break;
                    }
                }

                if (containsOther)
                    continue;

                result.Add((iPrev, iCurr, iNext));
                idx.RemoveAt(i);
                clipped = true;
                break;
            }

            if (!clipped)
            {
                // Near-collinear fallback: clip the sharpest convex corner remaining.
                int bestIdx = 0;
                float bestCross = float.NegativeInfinity;
                for (int i = 0; i < n; i++)
                {
                    float cr = Cross2D(ccw[idx[(i - 1 + n) % n]], ccw[idx[i]], ccw[idx[(i + 1) % n]]);
                    if (cr > bestCross)
                    {
                        bestCross = cr;
                        bestIdx = i;
                    }
                }
                int prev = idx[(bestIdx - 1 + n) % n];
                int curr = idx[bestIdx];
                int next = idx[(bestIdx + 1) % n];
                result.Add((prev, curr, next));
                idx.RemoveAt(bestIdx);
            }
        }

        if (idx.Count == 3)
            result.Add((idx[0], idx[1], idx[2]));

        return result;
    }

    private static float Cross2D(Vector2 a, Vector2 b, Vector2 c)
        => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static bool PointInTriangle2D(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
    {
        float c1 = Cross2D(a, b, p);
        float c2 = Cross2D(b, c, p);
        float c3 = Cross2D(c, a, p);
        return c1 >= -1e-6f && c2 >= -1e-6f && c3 >= -1e-6f;
    }
}
