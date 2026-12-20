using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// One outward-facing convex polygon of a <see cref="BlockConvexSolid"/>.
/// <see cref="Vertices"/> are ordered counter-clockwise when viewed from the <c>+Normal</c> side (matching
/// <see cref="VmapWinding"/>), and the solid interior satisfies <c>Dot(Normal, p) &lt;= Dist</c>.
/// </summary>
public readonly record struct BlockConvexFace(
    Vector3 Normal,
    float Dist,
    Vector3[] Vertices);

/// <summary>
/// One closed convex solid piece belonging to a block shape (an axis-aligned box or a convex prism).
/// Shared as the single source of truth by <see cref="VmapBlockMesher"/> (rendering),
/// <c>VmapBlockCollision</c> (engine physics), and <see cref="VmapBlockConvert"/> (brush conversion) so
/// visual geometry, collision, and brush conversion never drift apart.
/// </summary>
public sealed class BlockConvexSolid
{
    public BlockConvexSolid(
        bool isBox,
        Vector3 mins,
        Vector3 maxs,
        BlockConvexFace[] faces,
        Vector3[] points)
    {
        IsBox = isBox;
        Mins = mins;
        Maxs = maxs;
        Faces = faces;
        Points = points;
    }

    /// <summary>True when this solid is an exact axis-aligned box spanning <see cref="Mins"/>..<see cref="Maxs"/>.</summary>
    public bool IsBox { get; }

    /// <summary>World-space AABB minimum corner.</summary>
    public Vector3 Mins { get; }

    /// <summary>World-space AABB maximum corner.</summary>
    public Vector3 Maxs { get; }

    /// <summary>Outward-facing bounding faces (at least 4).</summary>
    public BlockConvexFace[] Faces { get; }

    /// <summary>Deduplicated corner points of this solid.</summary>
    public Vector3[] Points { get; }
}

/// <summary>
/// Exact convex solid decomposition for all six <see cref="BlockShape"/> kinds across all 4 quarter-turn
/// Z rotations (<c>0..3</c>) and <see cref="BlockCell.FlagInverted"/> (backlog K3).
/// </summary>
public static class VmapBlockShapeGeometry
{
    private const float Cos45 = 0.70710678f;

    /// <summary>
    /// Append all closed convex solids representing <paramref name="cell"/> at grid coordinate
    /// <paramref name="coord"/> with cell size <paramref name="blockSize"/> Quake units.
    /// </summary>
    public static void BuildSolids(
        BlockCoord coord,
        BlockCell cell,
        int blockSize,
        List<BlockConvexSolid> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (cell.IsEmpty || blockSize <= 0)
            return;

        var origin = new Vector3(
            coord.X * (float)blockSize,
            coord.Y * (float)blockSize,
            coord.Z * (float)blockSize);
        float size = blockSize;
        byte rot = cell.NormalizedRotation;
        bool inv = cell.IsInverted;

        switch (cell.Shape)
        {
            case BlockShape.Block:
                output.Add(MakeWorldBox(origin, origin + new Vector3(size, size, size)));
                break;

            case BlockShape.Slab:
            {
                float z0 = inv ? 0.5f : 0f;
                float z1 = inv ? 1.0f : 0.5f;
                output.Add(MakeUnitBox(origin, size, new Vector3(0f, 0f, z0), new Vector3(1f, 1f, z1), rot));
                break;
            }

            case BlockShape.Ramp:
                output.Add(BuildRamp(origin, size, rot, inv));
                break;

            case BlockShape.Stairs:
                BuildStairs(origin, size, rot, inv, output);
                break;

            case BlockShape.Pillar:
                BuildPillar(origin, size, rot, output);
                break;

            case BlockShape.Arch:
                BuildArch(origin, size, rot, inv, output);
                break;
        }
    }

    /// <summary>Convenience overload returning a fresh list of convex solids for one block cell.</summary>
    public static List<BlockConvexSolid> BuildSolids(BlockCoord coord, BlockCell cell, int blockSize)
    {
        var list = new List<BlockConvexSolid>(6);
        BuildSolids(coord, cell, blockSize, list);
        return list;
    }

    /// <summary>Build an exact axis-aligned <see cref="BlockConvexSolid"/> from world-space <paramref name="mins"/>..<paramref name="maxs"/>.</summary>
    public static BlockConvexSolid MakeWorldBox(Vector3 mins, Vector3 maxs)
    {
        var p000 = new Vector3(mins.X, mins.Y, mins.Z);
        var p100 = new Vector3(maxs.X, mins.Y, mins.Z);
        var p010 = new Vector3(mins.X, maxs.Y, mins.Z);
        var p110 = new Vector3(maxs.X, maxs.Y, mins.Z);
        var p001 = new Vector3(mins.X, mins.Y, maxs.Z);
        var p101 = new Vector3(maxs.X, mins.Y, maxs.Z);
        var p011 = new Vector3(mins.X, maxs.Y, maxs.Z);
        var p111 = new Vector3(maxs.X, maxs.Y, maxs.Z);

        // Each face has vertices ordered CCW when viewed from outside (+Normal side).
        var faces = new[]
        {
            new BlockConvexFace(new Vector3( 1,  0,  0),  maxs.X, new[] { p100, p110, p111, p101 }),
            new BlockConvexFace(new Vector3(-1,  0,  0), -mins.X, new[] { p010, p000, p001, p011 }),
            new BlockConvexFace(new Vector3( 0,  1,  0),  maxs.Y, new[] { p110, p010, p011, p111 }),
            new BlockConvexFace(new Vector3( 0, -1,  0), -mins.Y, new[] { p000, p100, p101, p001 }),
            new BlockConvexFace(new Vector3( 0,  0,  1),  maxs.Z, new[] { p001, p101, p111, p011 }),
            new BlockConvexFace(new Vector3( 0,  0, -1), -mins.Z, new[] { p010, p110, p100, p000 }),
        };

        var points = new[] { p000, p100, p010, p110, p001, p101, p011, p111 };
        return new BlockConvexSolid(isBox: true, mins, maxs, faces, points);
    }

    // =============================================================================================
    //  Individual shape builders (canonical local [0..1]^3 rotated by quarter-turn around Z)
    // =============================================================================================

    private static BlockConvexSolid BuildRamp(Vector3 origin, float size, byte rot, bool inv)
    {
        // Canonical rot=0 rises toward +X (low at x=0, high at x=1) — 45 degree walkable wedge.
        // Ordered CCW in (X, Z) so (b-a) x (c-a) points along -Y.
        ReadOnlySpan<Vector2> polyXZ = inv
            ? stackalloc Vector2[] { new(0f, 1f), new(1f, 0f), new(1f, 1f) }
            : stackalloc Vector2[] { new(0f, 0f), new(1f, 0f), new(1f, 1f) };

        return MakePrismXZ(origin, size, rot, polyXZ, y0: 0f, y1: 1f);
    }

    private static void BuildStairs(
        Vector3 origin, float size, byte rot, bool inv, List<BlockConvexSolid> output)
    {
        // 4 walkable steps rising toward +X (at rot=0):
        //   32u block -> 8u riser / 8u tread; 64u block -> 16u riser / 16u tread (always <= 31u step limit).
        const int steps = 4;
        const float invSteps = 1f / steps;
        for (int i = 0; i < steps; i++)
        {
            float x0 = i * invSteps;
            float x1 = (i + 1) * invSteps;
            float h = (i + 1) * invSteps;
            float z0 = inv ? 1f - h : 0f;
            float z1 = inv ? 1f : h;
            output.Add(MakeUnitBox(origin, size, new Vector3(x0, 0f, z0), new Vector3(x1, 1f, z1), rot));
        }
    }

    private static void BuildPillar(
        Vector3 origin, float size, byte rot, List<BlockConvexSolid> output)
    {
        // Flush plinth band (0..0.125 Z), centered chamfered octagonal shaft (0.25..0.75 XY, 0.125..0.875 Z),
        // and flush cap band (0.875..1.0 Z).
        output.Add(MakeUnitBox(origin, size, new Vector3(0.1875f, 0.1875f, 0f), new Vector3(0.8125f, 0.8125f, 0.125f), rot));

        ReadOnlySpan<Vector2> octagon = stackalloc Vector2[]
        {
            new(0.3125f, 0.25f),
            new(0.6875f, 0.25f),
            new(0.75f,   0.3125f),
            new(0.75f,   0.6875f),
            new(0.6875f, 0.75f),
            new(0.3125f, 0.75f),
            new(0.25f,   0.6875f),
            new(0.25f,   0.3125f),
        };
        output.Add(MakePrismXY(origin, size, rot, octagon, z0: 0.125f, z1: 0.875f));

        output.Add(MakeUnitBox(origin, size, new Vector3(0.1875f, 0.1875f, 0.875f), new Vector3(0.8125f, 0.8125f, 1f), rot));
    }

    private static void BuildArch(
        Vector3 origin, float size, byte rot, bool inv, List<BlockConvexSolid> output)
    {
        // Open doorway archway with passage along +/-X at rot=0 (along +/-Y at rot=1/3):
        //   Left jamb:  y in [0, 0.20], z in [0, 0.65]
        //   Right jamb: y in [0.80, 1.0], z in [0, 0.65]
        //   Curved 4-segment semicircular header: center (y=0.5, z=0.65), radius 0.30, crown at z=0.95, top flush at z=1.0.
        const float jambW = 0.20f;
        const float springZ = 0.65f;
        const float radius = 0.30f;

        if (!inv)
        {
            output.Add(MakeUnitBox(origin, size, new Vector3(0f, 0f, 0f), new Vector3(1f, jambW, springZ), rot));
            output.Add(MakeUnitBox(origin, size, new Vector3(0f, 1f - jambW, 0f), new Vector3(1f, 1f, springZ), rot));
        }
        else
        {
            output.Add(MakeUnitBox(origin, size, new Vector3(0f, 0f, 1f - springZ), new Vector3(1f, jambW, 1f), rot));
            output.Add(MakeUnitBox(origin, size, new Vector3(0f, 1f - jambW, 1f - springZ), new Vector3(1f, 1f, 1f), rot));
        }

        // Inner circular arc points p0..p4 from angle 0 to pi (radius = 0.30 around y=0.5, z=0.65).
        float d45 = radius * Cos45;
        Vector2 p0 = new(0.5f - radius, springZ);
        Vector2 p1 = new(0.5f - d45,    springZ + d45);
        Vector2 p2 = new(0.5f,          springZ + radius);
        Vector2 p3 = new(0.5f + d45,    springZ + d45);
        Vector2 p4 = new(0.5f + radius, springZ);

        // Outer box boundary points q0..q4 enclosing the spandrels cleanly up to z=1.0.
        Vector2 q0 = new(0f,   springZ);
        Vector2 q1 = new(0f,   1f);
        Vector2 q2 = new(0.5f, 1f);
        Vector2 q3 = new(1f,   1f);
        Vector2 q4 = new(1f,   springZ);

        // 4 strictly convex CCW spandrel quads in (Y, Z) extruded across x in [0..1].
        EmitArchSegment(origin, size, rot, inv, q0, p0, p1, q1, output);
        EmitArchSegment(origin, size, rot, inv, q1, p1, p2, q2, output);
        EmitArchSegment(origin, size, rot, inv, q2, p2, p3, q3, output);
        EmitArchSegment(origin, size, rot, inv, q3, p3, p4, q4, output);
    }

    private static void EmitArchSegment(
        Vector3 origin, float size, byte rot, bool inv,
        Vector2 a, Vector2 b, Vector2 c, Vector2 d,
        List<BlockConvexSolid> output)
    {
        if (!inv)
        {
            ReadOnlySpan<Vector2> poly = stackalloc Vector2[] { a, b, c, d };
            output.Add(MakePrismYZ(origin, size, rot, poly, x0: 0f, x1: 1f));
        }
        else
        {
            // Reflecting Z -> 1-Z reverses 2D orientation, so reverse vertex order to keep strictly CCW in (Y, Z).
            ReadOnlySpan<Vector2> poly = stackalloc Vector2[]
            {
                new(d.X, 1f - d.Y),
                new(c.X, 1f - c.Y),
                new(b.X, 1f - b.Y),
                new(a.X, 1f - a.Y),
            };
            output.Add(MakePrismYZ(origin, size, rot, poly, x0: 0f, x1: 1f));
        }
    }

    // =============================================================================================
    //  Unit-to-world rotation & prism construction helpers
    // =============================================================================================

    /// <summary>
    /// Rotate a unit-cell point <paramref name="u"/> in <c>[0..1]^3</c> by <paramref name="rot"/> quarter-turns
    /// CCW around the cell's vertical centreline <c>(0.5, 0.5, z)</c>, then scale to world space.
    /// Determinant is strictly +1 for all 4 rotations.
    /// </summary>
    public static Vector3 TransformPoint(Vector3 origin, float size, Vector3 u, byte rot)
    {
        (float rx, float ry) = (rot & 3) switch
        {
            1 => (1f - u.Y, u.X),
            2 => (1f - u.X, 1f - u.Y),
            3 => (u.Y, 1f - u.X),
            _ => (u.X, u.Y),
        };
        return new Vector3(origin.X + rx * size, origin.Y + ry * size, origin.Z + u.Z * size);
    }

    /// <summary>Rotate a unit normal vector by <paramref name="rot"/> quarter-turns CCW around <c>+Z</c>.</summary>
    public static Vector3 TransformNormal(Vector3 n, byte rot) => (rot & 3) switch
    {
        1 => new Vector3(-n.Y, n.X, n.Z),
        2 => new Vector3(-n.X, -n.Y, n.Z),
        3 => new Vector3(n.Y, -n.X, n.Z),
        _ => n,
    };

    private static BlockConvexSolid MakeUnitBox(Vector3 origin, float size, Vector3 uMin, Vector3 uMax, byte rot)
    {
        Vector3 a = TransformPoint(origin, size, uMin, rot);
        Vector3 b = TransformPoint(origin, size, uMax, rot);
        return MakeWorldBox(Vector3.Min(a, b), Vector3.Max(a, b));
    }

    /// <summary>Extrude a strictly convex CCW polygon in <c>(X, Y)</c> across <c>z in [z0, z1]</c>.</summary>
    private static BlockConvexSolid MakePrismXY(
        Vector3 origin, float size, byte rot, ReadOnlySpan<Vector2> polyXY, float z0, float z1)
    {
        int n = polyXY.Length;
        var bot = new Vector3[n];
        var top = new Vector3[n];
        var points = new Vector3[n * 2];
        Vector3 mins = new(float.MaxValue), maxs = new(float.MinValue);

        for (int i = 0; i < n; i++)
        {
            Vector3 pb = TransformPoint(origin, size, new Vector3(polyXY[i].X, polyXY[i].Y, z0), rot);
            Vector3 pt = TransformPoint(origin, size, new Vector3(polyXY[i].X, polyXY[i].Y, z1), rot);
            bot[i] = pb;
            top[i] = pt;
            points[i] = pb;
            points[n + i] = pt;
            mins = Vector3.Min(mins, Vector3.Min(pb, pt));
            maxs = Vector3.Max(maxs, Vector3.Max(pb, pt));
        }

        var faces = new BlockConvexFace[n + 2];

        // Top (+Z) CCW
        var topNormal = Vector3.UnitZ;
        faces[0] = new BlockConvexFace(topNormal, Vector3.Dot(topNormal, top[0]), top);

        // Bottom (-Z) CCW (reversed order)
        var botRev = new Vector3[n];
        for (int i = 0; i < n; i++)
            botRev[i] = bot[n - 1 - i];
        var botNormal = -Vector3.UnitZ;
        faces[1] = new BlockConvexFace(botNormal, Vector3.Dot(botNormal, botRev[0]), botRev);

        // Side quads
        for (int i = 0; i < n; i++)
        {
            int next = (i + 1) % n;
            Vector2 p = polyXY[i];
            Vector2 q = polyXY[next];
            Vector3 localNormal = Vector3.Normalize(new Vector3(q.Y - p.Y, -(q.X - p.X), 0f));
            Vector3 wn = TransformNormal(localNormal, rot);
            var quad = new[] { bot[i], bot[next], top[next], top[i] };
            faces[2 + i] = new BlockConvexFace(wn, Vector3.Dot(wn, quad[0]), quad);
        }

        return new BlockConvexSolid(isBox: false, mins, maxs, faces, points);
    }

    /// <summary>Extrude a strictly convex CCW polygon in <c>(X, Z)</c> across <c>y in [y0, y1]</c>.</summary>
    private static BlockConvexSolid MakePrismXZ(
        Vector3 origin, float size, byte rot, ReadOnlySpan<Vector2> polyXZ, float y0, float y1)
    {
        int n = polyXZ.Length;
        var front = new Vector3[n]; // y = y0 (-Y normal)
        var back = new Vector3[n];  // y = y1 (+Y normal)
        var points = new Vector3[n * 2];
        Vector3 mins = new(float.MaxValue), maxs = new(float.MinValue);

        for (int i = 0; i < n; i++)
        {
            Vector3 pf = TransformPoint(origin, size, new Vector3(polyXZ[i].X, y0, polyXZ[i].Y), rot);
            Vector3 pb = TransformPoint(origin, size, new Vector3(polyXZ[i].X, y1, polyXZ[i].Y), rot);
            front[i] = pf;
            back[i] = pb;
            points[i] = pf;
            points[n + i] = pb;
            mins = Vector3.Min(mins, Vector3.Min(pf, pb));
            maxs = Vector3.Max(maxs, Vector3.Max(pf, pb));
        }

        var faces = new BlockConvexFace[n + 2];

        // -Y cap (CCW in XZ is already CCW from -Y)
        Vector3 nFront = TransformNormal(new Vector3(0f, -1f, 0f), rot);
        faces[0] = new BlockConvexFace(nFront, Vector3.Dot(nFront, front[0]), front);

        // +Y cap (reversed order)
        var backRev = new Vector3[n];
        for (int i = 0; i < n; i++)
            backRev[i] = back[n - 1 - i];
        Vector3 nBack = TransformNormal(new Vector3(0f, 1f, 0f), rot);
        faces[1] = new BlockConvexFace(nBack, Vector3.Dot(nBack, backRev[0]), backRev);

        // Side quads
        for (int i = 0; i < n; i++)
        {
            int next = (i + 1) % n;
            Vector2 p = polyXZ[i];
            Vector2 q = polyXZ[next];
            Vector3 localNormal = Vector3.Normalize(new Vector3(q.Y - p.Y, 0f, -(q.X - p.X)));
            Vector3 wn = TransformNormal(localNormal, rot);
            var quad = new[] { front[i], back[i], back[next], front[next] };
            faces[2 + i] = new BlockConvexFace(wn, Vector3.Dot(wn, quad[0]), quad);
        }

        return new BlockConvexSolid(isBox: false, mins, maxs, faces, points);
    }

    /// <summary>Extrude a strictly convex CCW polygon in <c>(Y, Z)</c> across <c>x in [x0, x1]</c>.</summary>
    private static BlockConvexSolid MakePrismYZ(
        Vector3 origin, float size, byte rot, ReadOnlySpan<Vector2> polyYZ, float x0, float x1)
    {
        int n = polyYZ.Length;
        var near = new Vector3[n]; // x = x0 (-X normal)
        var far = new Vector3[n];  // x = x1 (+X normal)
        var points = new Vector3[n * 2];
        Vector3 mins = new(float.MaxValue), maxs = new(float.MinValue);

        for (int i = 0; i < n; i++)
        {
            Vector3 pn = TransformPoint(origin, size, new Vector3(x0, polyYZ[i].X, polyYZ[i].Y), rot);
            Vector3 pf = TransformPoint(origin, size, new Vector3(x1, polyYZ[i].X, polyYZ[i].Y), rot);
            near[i] = pn;
            far[i] = pf;
            points[i] = pn;
            points[n + i] = pf;
            mins = Vector3.Min(mins, Vector3.Min(pn, pf));
            maxs = Vector3.Max(maxs, Vector3.Max(pn, pf));
        }

        var faces = new BlockConvexFace[n + 2];

        // +X cap (CCW in YZ is already CCW from +X)
        Vector3 nFar = TransformNormal(new Vector3(1f, 0f, 0f), rot);
        faces[0] = new BlockConvexFace(nFar, Vector3.Dot(nFar, far[0]), far);

        // -X cap (reversed order)
        var nearRev = new Vector3[n];
        for (int i = 0; i < n; i++)
            nearRev[i] = near[n - 1 - i];
        Vector3 nNear = TransformNormal(new Vector3(-1f, 0f, 0f), rot);
        faces[1] = new BlockConvexFace(nNear, Vector3.Dot(nNear, nearRev[0]), nearRev);

        // Side quads
        for (int i = 0; i < n; i++)
        {
            int next = (i + 1) % n;
            Vector2 p = polyYZ[i];
            Vector2 q = polyYZ[next];
            Vector3 localNormal = Vector3.Normalize(new Vector3(0f, q.Y - p.Y, -(q.X - p.X)));
            Vector3 wn = TransformNormal(localNormal, rot);
            var quad = new[] { near[i], near[next], far[next], far[i] };
            faces[2 + i] = new BlockConvexFace(wn, Vector3.Dot(wn, quad[0]), quad);
        }

        return new BlockConvexSolid(isBox: false, mins, maxs, faces, points);
    }
}
