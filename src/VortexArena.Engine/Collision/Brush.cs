using System.Numerics;

namespace VortexArena.Engine.Collision;

// Port of the Darkplaces collision world (Base/darkplaces/collision.c, world.c).
//
// The collision world is the BSP brush set (convex planar half-space groups carrying contentflags),
// kept entirely separate from render geometry — see planning/specs/determinism-and-physics.md.
// A brush is the intersection of its plane half-spaces: a point is inside the brush when it lies on
// the back side of (or on) every plane (Dot(normal, p) <= dist for all planes).
//
// The trace algorithm (TraceService) needs three things from each brush to run the Separating Axis
// Theorem sweep that Collision_TraceBrushBrushFloat implements:
//   - planes    (face normals + dists)
//   - points    (the corner vertices — used for furthest/nearest plane-dist along candidate axes)
//   - edgedirs  (unique edge directions — crossed with the box edge dirs to build separating axes)
// For axis-aligned map brushes derived from an AABB the points/edgedirs are trivial; for general
// convex brushes the caller supplies them (the BSP loader will, in a later phase).

/// <summary>
/// SUPERCONTENTS_* bitmask (Base/darkplaces/bspfile.h). Engine traces use these richer masks rather
/// than the legacy CONTENT_* enum; <see cref="VortexArena.Common.Framework.Contents"/> is the QC-facing
/// point-content value. TraceResult.DpHitContents carries the SUPERCONTENTS of the surface hit.
/// </summary>
public static class SuperContents
{
    public const int Solid          = 0x00000001;
    public const int Water          = 0x00000010;
    public const int Slime          = 0x00000020;
    public const int Lava           = 0x00000040;
    public const int Sky            = 0x00000080;
    public const int Body           = 0x02000000;
    public const int PlayerClip     = 0x00000100;
    public const int MonsterClip    = 0x00000200;
    public const int DonotEnter     = 0x00000400;   // bot-only AI hint; never blocks a physical move
    public const int BotClip        = 0x00000800;   // blocks bots/monsters only
    public const int Corpse         = 0x20000000;
    public const int NoDrop         = unchecked((int)0x80000000);
    public const int Opaque         = 0x10000000;

    /// <summary>SUPERCONTENTS_LIQUIDSMASK — water/slime/lava together (used by waterlevel checks).</summary>
    public const int LiquidsMask = Water | Slime | Lava;

    /// <summary>
    /// Default hit mask DP uses when no dphitcontentsmask is set on a generic entity
    /// (SV_GenericHitSuperContentsMask): solid + body + corpse.
    /// </summary>
    public const int DefaultHitMask = Solid | Body | Corpse;

    /// <summary>
    /// Port of Darkplaces <c>Mod_Q3BSP_SuperContentsFromNativeContents</c> (model_brush.c): convert the RAW Q3
    /// BSP native content bits (<see cref="Q3Contents"/>) stored in the texture lump into this engine's
    /// SUPERCONTENTS bitspace. This MUST run on every brush/leaf content value the loader reads — the on-disk
    /// Q3 bits are a <i>different</i> bitspace, and feeding them straight to a trace makes Q3
    /// <see cref="Q3Contents.Translucent"/> (0x20000000) alias <see cref="Corpse"/>, so water/lava/slime,
    /// <c>common/hint</c>, <c>common/donotenter</c> and nodraw decals all gain a hit-mask bit and become
    /// invisible walls.
    ///
    /// Exactly like DP, the partitioning/decoration bits (STRUCTURAL/DETAIL/TRANSLUCENT/TRIGGER/FOG/AREAPORTAL/
    /// TELEPORTER/JUMPPAD/CLUSTERPORTAL/ORIGIN) map to nothing — a hint/trigger/translucent brush carries no
    /// SOLID and never blocks — while OPAQUE is set whenever the brush is NOT translucent (DP's inverted test,
    /// used for vis, not collision).
    /// </summary>
    public static int FromQ3Native(int q3)
    {
        int s = 0;
        if ((q3 & Q3Contents.Solid)       != 0) s |= Solid;
        if ((q3 & Q3Contents.Water)       != 0) s |= Water;
        if ((q3 & Q3Contents.Slime)       != 0) s |= Slime;
        if ((q3 & Q3Contents.Lava)        != 0) s |= Lava;
        if ((q3 & Q3Contents.Body)        != 0) s |= Body;
        if ((q3 & Q3Contents.Corpse)      != 0) s |= Corpse;
        if ((q3 & Q3Contents.NoDrop)      != 0) s |= NoDrop;
        if ((q3 & Q3Contents.PlayerClip)  != 0) s |= PlayerClip;
        if ((q3 & Q3Contents.MonsterClip) != 0) s |= MonsterClip;
        if ((q3 & Q3Contents.DonotEnter)  != 0) s |= DonotEnter;
        if ((q3 & Q3Contents.BotClip)     != 0) s |= BotClip;
        if ((q3 & Q3Contents.Translucent) == 0) s |= Opaque;
        return s;
    }
}

/// <summary>
/// Raw Q3 BSP native content flags (<c>CONTENTSQ3_*</c>, Base/darkplaces/bspfile.h) as stored on disk in the
/// texture lump's <c>contents</c> field and read verbatim by <c>BspReader</c>. These are a DIFFERENT bitspace
/// from <see cref="SuperContents"/> and must be converted via <see cref="SuperContents.FromQ3Native"/> before
/// any trace consumes them.
/// </summary>
public static class Q3Contents
{
    public const int Solid         = 0x00000001;
    public const int Lava          = 0x00000008;
    public const int Slime         = 0x00000010;
    public const int Water         = 0x00000020;
    public const int Fog           = 0x00000040;
    public const int AreaPortal    = 0x00008000;
    public const int PlayerClip    = 0x00010000;
    public const int MonsterClip   = 0x00020000;
    public const int Teleporter    = 0x00040000;
    public const int JumpPad       = 0x00080000;
    public const int ClusterPortal = 0x00100000;
    public const int DonotEnter    = 0x00200000;
    public const int BotClip       = 0x00400000;
    public const int Origin        = 0x01000000;
    public const int Body          = 0x02000000;
    public const int Corpse        = 0x04000000;
    public const int Detail        = 0x08000000;
    public const int Structural    = 0x10000000;
    public const int Translucent   = 0x20000000;
    public const int Trigger       = 0x40000000;
    public const int NoDrop        = unchecked((int)0x80000000);
}

/// <summary>Q3SURFACEFLAG_* (Base/darkplaces — Q3 surface flags). Game logic reads these for slick/ladder/clip etc.</summary>
public static class Q3SurfaceFlags
{
    public const int NoDamage   = 0x0001;
    public const int Slick      = 0x0002;
    public const int Sky        = 0x0004;
    public const int Ladder     = 0x0008;
    public const int NoImpact   = 0x0010;
    public const int NoMarks    = 0x0020;
    public const int Flesh      = 0x0040;
    public const int NoDraw     = 0x0080;
    public const int NoSteps    = 0x2000;
    public const int NonSolid   = 0x4000;
}

/// <summary>
/// One bounding plane of a convex brush (DP <c>colplanef_t</c>). The half-space is
/// <c>Dot(Normal, p) &lt;= Dist</c>. SurfaceFlags/Contents are the Q3 surfaceflags / SUPERCONTENTS of
/// the face this plane came from (used to fill TraceResult.DpHitQ3SurfaceFlags / DpHitContents).
/// <see cref="Texture"/> is the per-plane shader/texture name (DP <c>colplanef_t.texture-&gt;name</c>),
/// used to fill TraceResult.DpHitTextureName — the value <c>world.qc</c> compares against
/// <c>"common/caulk"</c>. Null for a generated box brush (DP's box planes carry a NULL texture).
/// </summary>
public struct BrushPlane
{
    public Vector3 Normal;
    public float Dist;
    public int SurfaceFlags;   // Q3SURFACEFLAG_*
    public int Contents;       // SUPERCONTENTS_* of this face (informational; brush-wide Contents is authoritative)
    public string? Texture;    // shader/texture name of this face (DP texture->name); null on a box brush

    public BrushPlane(Vector3 normal, float dist, int surfaceFlags = 0, int contents = 0, string? texture = null)
    {
        Normal = normal;
        Dist = dist;
        SurfaceFlags = surfaceFlags;
        Contents = contents;
        Texture = texture;
    }
}

/// <summary>
/// A convex brush: the intersection of its <see cref="Sides"/> half-spaces (DP <c>colbrushf_t</c>).
/// Carries a brush-wide <see cref="Contents"/> (SUPERCONTENTS bitmask) tested against the trace's
/// hit mask. <see cref="Points"/> and <see cref="EdgeDirs"/> feed the SAT sweep; <see cref="IsAabb"/>
/// marks the fast path (DP's <c>hasaabbplanes</c>) where edge-cross axes are unnecessary because the
/// brush's own face planes already separate it from any AABB.
/// </summary>
public sealed class Brush
{
    public BrushPlane[] Sides;
    public Vector3[] Points;
    public Vector3[] EdgeDirs;
    public int Contents;
    public int SurfaceFlags;

    /// <summary>Brush-wide shader/texture name (DP <c>colbrushf_t.texture-&gt;name</c>). Used as the
    /// hit-texture for an edge-cross separating axis (DP collision.c:693) and to fill
    /// TraceResult.DpHitTextureName. Null for a generated box brush (the moving trace box).</summary>
    public string? Texture;

    // Cached AABB of the brush (for broadphase + grid linking).
    public Vector3 Mins;
    public Vector3 Maxs;

    /// <summary>True when the brush is axis-aligned and its planes already cover AABB separation (DP hasaabbplanes).</summary>
    public bool IsAabb;

    /// <summary>Packed SAT plane for axis-aligned moving box sweeps against an immutable brush or patch
    /// triangle: combines the unit normal, precomputed <c>furthestplanedist_float(normal, Points)</c>, and
    /// impact surface metadata into a single contiguous array (zero per-trace cross products, square roots,
    /// or vertex dot-product scans).</summary>
    internal readonly struct AabbSatPlane
    {
        public readonly float NX, NY, NZ, Dist;
        public readonly int SurfaceFlags;
        public readonly string? Texture;

        public AabbSatPlane(float nx, float ny, float nz, float dist, int surfaceFlags, string? texture)
        {
            NX = nx; NY = ny; NZ = nz; Dist = dist;
            SurfaceFlags = surfaceFlags;
            Texture = texture;
        }
    }

    internal const float ExactEdgeCrossMinLength2 = 1.0f / 4194304.0f;

    /// <summary>Lazily cached <c>furthestplanedist_float(Sides[i].Normal, Points)</c> per side plane, exact
    /// IEEE-754 order. Cleared whenever mutable scratch brushes are refilled.</summary>
    internal float[]? SideFurthestDists;

    /// <summary>Lazily cached full AABB SAT plane table for immutable brushes &amp; patch triangles.</summary>
    internal AabbSatPlane[]? AabbSatPlanes;

    internal AabbSatPlane[] GetAabbSatPlanes()
    {
        if (AabbSatPlanes is { } cached) return cached;
        return BuildAabbSatPlanes();
    }

    internal void AppendAabbSatPlanes(List<AabbSatPlane> dest)
    {
        BrushPlane[] sides = Sides;
        Vector3[] pts = Points;
        if (pts.Length == 0) return;

        static float FurthestDist(Vector3[] points, float nx, float ny, float nz)
        {
            float best = points[0].X * nx + points[0].Y * ny + points[0].Z * nz;
            for (int i = 1; i < points.Length; i++)
            {
                float d = points[i].X * nx + points[i].Y * ny + points[i].Z * nz;
                if (best < d) best = d;
            }
            return best;
        }

        if (IsAabb || HasAabbPlanes)
        {
            for (int n = 0; n < sides.Length; n++)
            {
                ref readonly BrushPlane sp = ref sides[n];
                Vector3 pn = sp.Normal;
                dest.Add(new AabbSatPlane(pn.X, pn.Y, pn.Z, FurthestDist(pts, pn.X, pn.Y, pn.Z), sp.SurfaceFlags, sp.Texture));
            }
            return;
        }

        for (int n = 0; n < sides.Length; n++)
        {
            ref readonly BrushPlane sp = ref sides[n];
            Vector3 pn = sp.Normal;
            dest.Add(new AabbSatPlane(pn.X, pn.Y, pn.Z, FurthestDist(pts, pn.X, pn.Y, pn.Z), sp.SurfaceFlags, sp.Texture));
        }

        dest.Add(new AabbSatPlane(-1f,  0f,  0f, FurthestDist(pts, -1f,  0f,  0f), 0, null));
        dest.Add(new AabbSatPlane( 1f,  0f,  0f, FurthestDist(pts,  1f,  0f,  0f), 0, null));
        dest.Add(new AabbSatPlane( 0f, -1f,  0f, FurthestDist(pts,  0f, -1f,  0f), 0, null));
        dest.Add(new AabbSatPlane( 0f,  1f,  0f, FurthestDist(pts,  0f,  1f,  0f), 0, null));
        dest.Add(new AabbSatPlane( 0f,  0f, -1f, FurthestDist(pts,  0f,  0f, -1f), 0, null));
        dest.Add(new AabbSatPlane( 0f,  0f,  1f, FurthestDist(pts,  0f,  0f,  1f), 0, null));

        Vector3[] edges = EdgeDirs;
        Vector3[] boxEdges = BoxEdgeDirs;
        int totalCross = 3 * edges.Length * 2;
        int surf = SurfaceFlags;
        string? tex = Texture;
        for (int nplane2 = 0; nplane2 < totalCross; nplane2++)
        {
            int nedge1 = nplane2 >> 1;
            int nedge2 = nedge1 / 3;
            nedge1 -= nedge2 * 3;
            Vector3 a = (nplane2 & 1) != 0 ? boxEdges[nedge1] : edges[nedge2];
            Vector3 b = (nplane2 & 1) != 0 ? edges[nedge2] : boxEdges[nedge1];
            float px = a.Y * b.Z - a.Z * b.Y;
            float py = a.Z * b.X - a.X * b.Z;
            float pz = a.X * b.Y - a.Y * b.X;
            float length2 = px * px + py * py + pz * pz;
            if (length2 < ExactEdgeCrossMinLength2) continue;
            float ilength = (float)(1.0 / Math.Sqrt(length2));
            px *= ilength; py *= ilength; pz *= ilength;
            dest.Add(new AabbSatPlane(px, py, pz, FurthestDist(pts, px, py, pz), surf, tex));
        }
    }

    private AabbSatPlane[] BuildAabbSatPlanes()
    {
        BrushPlane[] sides = Sides;
        Vector3[] pts = Points;
        if (pts.Length == 0)
        {
            var empty = System.Array.Empty<AabbSatPlane>();
            AabbSatPlanes = empty;
            return empty;
        }

        static float FurthestDist(Vector3[] points, float nx, float ny, float nz)
        {
            float best = points[0].X * nx + points[0].Y * ny + points[0].Z * nz;
            for (int i = 1; i < points.Length; i++)
            {
                float d = points[i].X * nx + points[i].Y * ny + points[i].Z * nz;
                if (best < d) best = d;
            }
            return best;
        }

        if (IsAabb || HasAabbPlanes)
        {
            var arr = new AabbSatPlane[sides.Length];
            for (int n = 0; n < sides.Length; n++)
            {
                ref readonly BrushPlane sp = ref sides[n];
                Vector3 pn = sp.Normal;
                arr[n] = new AabbSatPlane(pn.X, pn.Y, pn.Z, FurthestDist(pts, pn.X, pn.Y, pn.Z), sp.SurfaceFlags, sp.Texture);
            }
            AabbSatPlanes = arr;
            return arr;
        }

        // General brush / patch triangle vs AABB moving box: sides + 6 cardinal box planes + 3 * EdgeDirs * 2 cross axes.
        Vector3[] edges = EdgeDirs;
        int maxCount = sides.Length + 6 + 3 * edges.Length * 2;
        var list = new AabbSatPlane[maxCount];
        int w = 0;

        for (int n = 0; n < sides.Length; n++)
        {
            ref readonly BrushPlane sp = ref sides[n];
            Vector3 pn = sp.Normal;
            list[w++] = new AabbSatPlane(pn.X, pn.Y, pn.Z, FurthestDist(pts, pn.X, pn.Y, pn.Z), sp.SurfaceFlags, sp.Texture);
        }

        // Exact DP box plane order (-X, +X, -Y, +Y, -Z, +Z), surfaceFlags=0, texture=null.
        list[w++] = new AabbSatPlane(-1f,  0f,  0f, FurthestDist(pts, -1f,  0f,  0f), 0, null);
        list[w++] = new AabbSatPlane( 1f,  0f,  0f, FurthestDist(pts,  1f,  0f,  0f), 0, null);
        list[w++] = new AabbSatPlane( 0f, -1f,  0f, FurthestDist(pts,  0f, -1f,  0f), 0, null);
        list[w++] = new AabbSatPlane( 0f,  1f,  0f, FurthestDist(pts,  0f,  1f,  0f), 0, null);
        list[w++] = new AabbSatPlane( 0f,  0f, -1f, FurthestDist(pts,  0f,  0f, -1f), 0, null);
        list[w++] = new AabbSatPlane( 0f,  0f,  1f, FurthestDist(pts,  0f,  0f,  1f), 0, null);

        // Exact edge-cross order matching TraceBrushVsBrushExact (box.EdgeDirs = BoxEdgeDirs).
        Vector3[] boxEdges = BoxEdgeDirs;
        int totalCross = 3 * edges.Length * 2;
        int surf = SurfaceFlags;
        string? tex = Texture;
        for (int nplane2 = 0; nplane2 < totalCross; nplane2++)
        {
            int nedge1 = nplane2 >> 1;
            int nedge2 = nedge1 / 3;
            nedge1 -= nedge2 * 3;
            Vector3 a = (nplane2 & 1) != 0 ? boxEdges[nedge1] : edges[nedge2];
            Vector3 b = (nplane2 & 1) != 0 ? edges[nedge2] : boxEdges[nedge1];
            float px = a.Y * b.Z - a.Z * b.Y;
            float py = a.Z * b.X - a.X * b.Z;
            float pz = a.X * b.Y - a.Y * b.X;
            float length2 = px * px + py * py + pz * pz;
            if (length2 < ExactEdgeCrossMinLength2) continue;
            float ilength = (float)(1.0 / Math.Sqrt(length2));
            px *= ilength; py *= ilength; pz *= ilength;
            list[w++] = new AabbSatPlane(px, py, pz, FurthestDist(pts, px, py, pz), surf, tex);
        }

        if (w < list.Length)
            System.Array.Resize(ref list, w);
        AabbSatPlanes = list;
        return list;
    }

    internal float[] GetSideFurthestDists()
    {
        if (SideFurthestDists is { } cached) return cached;
        BrushPlane[] sides = Sides;
        Vector3[] pts = Points;
        float[] dists = new float[sides.Length];
        if (pts.Length > 0)
        {
            for (int n = 0; n < sides.Length; n++)
            {
                Vector3 plane = sides[n].Normal;
                float best = pts[0].X * plane.X + pts[0].Y * plane.Y + pts[0].Z * plane.Z;
                for (int i = 1; i < pts.Length; i++)
                {
                    float d = pts[i].X * plane.X + pts[i].Y * plane.Y + pts[i].Z * plane.Z;
                    if (best < d) best = d;
                }
                dists[n] = best;
            }
        }
        SideFurthestDists = dists;
        return dists;
    }

    /// <summary>
    /// DP <c>hasaabbplanes</c> on a brush that is not itself a box: its planes include the bevels that
    /// separate it from any axis-aligned box, so a box is swept against its own planes and nothing else
    /// ("fast case for AABB vs compiled brushes (which begin with AABB planes and also have precomputed
    /// bevels for AABB collisions)"). DarkPlaces says this of every brush of a compiled Q3 map. Only set
    /// when the builder is asked to (<see cref="BspCollisionOptions.CompiledBrushesHaveAabbPlanes"/>) and
    /// only read by a <see cref="TraceService"/> with <see cref="TraceService.DarkPlacesArithmetic"/> on.
    /// </summary>
    public bool HasAabbPlanes;

    /// <summary>
    /// True for a DarkPlaces collision triangle (<see cref="DarkPlacesPatchCollision"/>): three points, no
    /// thickness. A box is swept against it as against any brush; a line is stopped by it from its front side
    /// only (Collision_TraceLineTriangleFloat) and a point is never inside it ("skipped because they have no
    /// volume"), which is what <see cref="TraceService"/> does on seeing this. Never set by the default
    /// builder, whose patch slabs are ordinary brushes.
    /// </summary>
    public bool IsTriangle;

    /// <summary>BSP brush index this brush was built from, or -1 for patch/generated brushes (used by <see cref="BspCollisionCache"/>).</summary>
    internal int SourceBspBrushIndex = -1;

    public Brush(BrushPlane[] sides, Vector3[] points, Vector3[] edgeDirs, int contents, int surfaceFlags = 0, bool isAabb = false, string? texture = null)
    {
        Sides = sides;
        Points = points;
        EdgeDirs = edgeDirs;
        Contents = contents;
        SurfaceFlags = surfaceFlags;
        IsAabb = isAabb;
        Texture = texture;
        ComputeBounds();
    }

    internal Brush(BrushPlane[] sides, Vector3[] points, Vector3[] edgeDirs, int contents, int surfaceFlags,
        bool isAabb, bool hasAabbPlanes, bool isTriangle, string? texture, Vector3 mins, Vector3 maxs, int sourceBspBrushIndex)
    {
        Sides = sides;
        Points = points;
        EdgeDirs = edgeDirs;
        Contents = contents;
        SurfaceFlags = surfaceFlags;
        IsAabb = isAabb;
        HasAabbPlanes = hasAabbPlanes;
        IsTriangle = isTriangle;
        Texture = texture;
        Mins = mins;
        Maxs = maxs;
        SourceBspBrushIndex = sourceBspBrushIndex;
    }

    public void ComputeBounds()
    {
        if (Points.Length == 0)
        {
            Mins = Maxs = Vector3.Zero;
            return;
        }
        Vector3 lo = Points[0], hi = Points[0];
        for (int i = 1; i < Points.Length; i++)
        {
            lo = Vector3.Min(lo, Points[i]);
            hi = Vector3.Max(hi, Points[i]);
        }
        Mins = lo;
        Maxs = hi;
    }

    /// <summary>Whether <paramref name="p"/> lies inside (or on the surface of) the brush.</summary>
    public bool ContainsPoint(Vector3 p)
    {
        for (int i = 0; i < Sides.Length; i++)
        {
            // outside if in front of any plane
            if (Vector3.Dot(Sides[i].Normal, p) - Sides[i].Dist > Collision.PlaneDistEpsilon)
                return false;
        }
        return true;
    }

    // -------------------------------------------------------------------------------------------
    // Box brushes (DP Collision_BrushForBox, collision.c:1141). The moving trace box and entity
    // bounding boxes are represented as 6-plane / 8-point / 3-edgedir AABB brushes. A degenerate
    // box (mins==maxs) is a single point (numplanes/edgedirs = 0).
    // -------------------------------------------------------------------------------------------

    public static readonly Vector3[] BoxEdgeDirs =
    {
        new(1, 0, 0),
        new(0, 1, 0),
        new(0, 0, 1),
    };

    /// <summary>
    /// Build an axis-aligned box brush spanning [mins,maxs] (already in world space). Port of DP
    /// <c>Collision_BrushForBox</c> (collision.c:1141). <paramref name="texture"/> is the box's shader name;
    /// the moving trace box passes null exactly like DP's SV_TraceBox box (which has a NULL texture), but an
    /// entity AABB body brush can carry a name so its hit reports a texture.
    /// </summary>
    public static Brush FromBox(Vector3 mins, Vector3 maxs, int contents = 0, int surfaceFlags = 0, string? texture = null)
    {
        if (mins == maxs)
        {
            // point brush
            return new Brush(
                System.Array.Empty<BrushPlane>(),
                new[] { mins },
                System.Array.Empty<Vector3>(),
                contents, surfaceFlags, isAabb: true, texture: texture);
        }

        var points = new Vector3[8];
        points[0] = new Vector3(mins.X, mins.Y, mins.Z);
        points[1] = new Vector3(maxs.X, mins.Y, mins.Z);
        points[2] = new Vector3(mins.X, maxs.Y, mins.Z);
        points[3] = new Vector3(maxs.X, maxs.Y, mins.Z);
        points[4] = new Vector3(mins.X, mins.Y, maxs.Z);
        points[5] = new Vector3(maxs.X, mins.Y, maxs.Z);
        points[6] = new Vector3(mins.X, maxs.Y, maxs.Z);
        points[7] = new Vector3(maxs.X, maxs.Y, maxs.Z);

        // DP plane order/signs (collision.c:1180): -X,+X,-Y,+Y,-Z,+Z with dist = ±mins/maxs.
        // Per-plane texture mirrors DP (collision.c:1189: boxbrush->brush.planes[i].texture = texture).
        var planes = new[]
        {
            new BrushPlane(new Vector3(-1, 0, 0), -mins.X, surfaceFlags, contents, texture),
            new BrushPlane(new Vector3( 1, 0, 0),  maxs.X, surfaceFlags, contents, texture),
            new BrushPlane(new Vector3( 0,-1, 0), -mins.Y, surfaceFlags, contents, texture),
            new BrushPlane(new Vector3( 0, 1, 0),  maxs.Y, surfaceFlags, contents, texture),
            new BrushPlane(new Vector3( 0, 0,-1), -mins.Z, surfaceFlags, contents, texture),
            new BrushPlane(new Vector3( 0, 0, 1),  maxs.Z, surfaceFlags, contents, texture),
        };

        return new Brush(planes, points, BoxEdgeDirs, contents, surfaceFlags, isAabb: true, texture: texture);
    }

    /// <summary>
    /// Refill an existing AABB box brush IN PLACE (no allocation) — the pooled-brush path for the per-candidate
    /// entity box in <c>ClipToEntities</c>, which would otherwise allocate a fresh Brush + Vector3[8] +
    /// BrushPlane[6] per solid entity per trace (the dominant sim.move GC churn under bot load). Requires
    /// <paramref name="b"/> to already be a non-degenerate box brush (8 points, 6 planes — e.g. built once by
    /// <see cref="FromBox"/>); it reuses those arrays. Mirrors FromBox's plane order/signs exactly, with no
    /// surface flags / texture (an entity body box, like the moving trace box).
    /// </summary>
    public static void RefillBox(Brush b, Vector3 mins, Vector3 maxs, int contents)
    {
        Vector3[] p = b.Points;
        p[0] = new Vector3(mins.X, mins.Y, mins.Z);
        p[1] = new Vector3(maxs.X, mins.Y, mins.Z);
        p[2] = new Vector3(mins.X, maxs.Y, mins.Z);
        p[3] = new Vector3(maxs.X, maxs.Y, mins.Z);
        p[4] = new Vector3(mins.X, mins.Y, maxs.Z);
        p[5] = new Vector3(maxs.X, mins.Y, maxs.Z);
        p[6] = new Vector3(mins.X, maxs.Y, maxs.Z);
        p[7] = new Vector3(maxs.X, maxs.Y, maxs.Z);

        BrushPlane[] s = b.Sides;
        s[0] = new BrushPlane(new Vector3(-1, 0, 0), -mins.X, 0, contents, null);
        s[1] = new BrushPlane(new Vector3( 1, 0, 0),  maxs.X, 0, contents, null);
        s[2] = new BrushPlane(new Vector3( 0,-1, 0), -mins.Y, 0, contents, null);
        s[3] = new BrushPlane(new Vector3( 0, 1, 0),  maxs.Y, 0, contents, null);
        s[4] = new BrushPlane(new Vector3( 0, 0,-1), -mins.Z, 0, contents, null);
        s[5] = new BrushPlane(new Vector3( 0, 0, 1),  maxs.Z, 0, contents, null);

        b.Contents = contents;
        b.SurfaceFlags = 0;
        b.Texture = null;
        b.IsAabb = true;
        b.Mins = mins;   // an AABB box's bounds ARE its mins/maxs (skip the ComputeBounds scan)
        b.Maxs = maxs;
        b.SideFurthestDists = null;
        b.AabbSatPlanes = null;
    }

    /// <summary>
    /// Port of <c>Collision_TransformBrush</c> (collision.c:1411): return a copy of this brush with every
    /// plane / point / edge direction carried through <paramref name="m"/> (a rigid local→world or
    /// world→local transform). The result is no longer axis-aligned (DP clears <c>isaabb</c>/
    /// <c>hasaabbplanes</c>), so the SAT sweep must test the full plane + edge-cross axis set against it.
    /// Bounds are recomputed from the transformed points. Plane normals are transformed by the rotation and
    /// the plane distance shifted by the translation (<c>Matrix4x4_TransformPositivePlane</c>, scale 1).
    /// </summary>
    internal Brush Transform(in EntityMatrix m)
    {
        var sides = new BrushPlane[Sides.Length];
        for (int i = 0; i < Sides.Length; i++)
        {
            (Vector3 n, float d) = m.TransformPositivePlane(Sides[i].Normal, Sides[i].Dist);
            sides[i] = new BrushPlane(n, d, Sides[i].SurfaceFlags, Sides[i].Contents, Sides[i].Texture);
        }

        var pts = new Vector3[Points.Length];
        for (int i = 0; i < Points.Length; i++)
            pts[i] = m.TransformPoint(Points[i]);

        var edges = new Vector3[EdgeDirs.Length];
        for (int i = 0; i < EdgeDirs.Length; i++)
            edges[i] = m.TransformDirection(EdgeDirs[i]);

        // isAabb: false — rotation breaks the axis-aligned fast path (DP brush->isaabb = false).
        return new Brush(sides, pts, edges, Contents, SurfaceFlags, isAabb: false, texture: Texture);
    }
}

/// <summary>
/// Shared collision constants and the static map geometry container with a broadphase.
///
/// The broadphase is a 2D uniform grid over the XY footprint of the world bounds — a simplified port
/// of DP's area grid (world.c <c>World_LinkEdict_AreaGrid</c> / <c>World_EntitiesInBox</c>): brushes
/// are bucketed into the grid cells their AABB overlaps; a query gathers candidates from the
/// overlapped cells with an epoch counter to dedup brushes that span several cells. Brushes whose
/// footprint exceeds the grid (or fall outside it) go on an "outside" list always scanned.
/// </summary>
public static class Collision
{
    // DP collision.c constants.
    public const float SnapScale = 32.0f;
    public const float PlaneDistEpsilon = 2.0f / SnapScale;     // COLLISION_PLANE_DIST_EPSILON
    public const float ImpactNudge = 0.03125f;                  // collision_impactnudge: back off from impact
    public const float EdgeCrossMinLength2 = 1.0f / (SnapScale * SnapScale * SnapScale); // COLLISION_EDGECROSS_MINLENGTH2 approx
}

/// <summary>The static map collision geometry plus broadphase. One per loaded map.</summary>
public sealed class CollisionWorld
{
    private readonly List<Brush> _brushes = new();

    // Uniform 2D grid broadphase (port of the area-grid idea, world.c).
    private const int GridDim = 128;                 // AREA_GRID (128x128)
    private List<int>[]? _cells;                     // GridDim*GridDim buckets of brush indices
    private readonly List<int> _outside = new();     // brushes too large / outside the grid
    private Vector3 _worldMins, _worldMaxs;
    private float _scaleX, _scaleY;
    private float _biasX, _biasY;
    private bool _gridBuilt;

    // The optional DarkPlaces broadphase (see UseBih). Null = the grid above, as always before.
    // Query scratch (t_bihWalker, t_bihLeaves) is [ThreadStatic] so concurrent readers (server sim thread,
    // main-thread client prediction, effects/decals, fake shadows) can safely query one immutable CollisionWorld
    // without racing on shared scratch buffers.
    private volatile CollisionBih? _bih;
    private volatile PackedBih? _packedBih;
    private readonly object _bihLock = new();
    private Brush[]? _bihBrushes;
    private bool _useBih;
    private bool _boundsComputed;
    private sealed class LiquidSpatialSnapshot
    {
        public static readonly LiquidSpatialSnapshot Empty = new(
            hasSlick: false,
            hasLiquid: false,
            brushes: Array.Empty<Brush>(),
            mins: Vector3.Zero,
            maxs: Vector3.Zero,
            originX: 0f,
            originY: 0f,
            invCell: 0f,
            gridW: 0,
            gridH: 0,
            gridStarts: Array.Empty<int>(),
            gridCounts: Array.Empty<int>(),
            gridEntries: Array.Empty<Brush>());

        public static readonly LiquidSpatialSnapshot SlickOnly = new(
            hasSlick: true,
            hasLiquid: false,
            brushes: Array.Empty<Brush>(),
            mins: Vector3.Zero,
            maxs: Vector3.Zero,
            originX: 0f,
            originY: 0f,
            invCell: 0f,
            gridW: 0,
            gridH: 0,
            gridStarts: Array.Empty<int>(),
            gridCounts: Array.Empty<int>(),
            gridEntries: Array.Empty<Brush>());

        public readonly bool HasSlick;
        public readonly bool HasLiquid;
        public readonly Brush[] Brushes;
        public readonly Vector3 Mins;
        public readonly Vector3 Maxs;
        public readonly float OriginX;
        public readonly float OriginY;
        public readonly float InvCell;
        public readonly int GridW;
        public readonly int GridH;
        public readonly int[] GridStarts;
        public readonly int[] GridCounts;
        public readonly Brush[] GridEntries;

        public LiquidSpatialSnapshot(
            bool hasSlick,
            bool hasLiquid,
            Brush[] brushes,
            Vector3 mins,
            Vector3 maxs,
            float originX,
            float originY,
            float invCell,
            int gridW,
            int gridH,
            int[] gridStarts,
            int[] gridCounts,
            Brush[] gridEntries)
        {
            HasSlick = hasSlick;
            HasLiquid = hasLiquid;
            Brushes = brushes;
            Mins = mins;
            Maxs = maxs;
            OriginX = originX;
            OriginY = originY;
            InvCell = invCell;
            GridW = gridW;
            GridH = gridH;
            GridStarts = gridStarts;
            GridCounts = gridCounts;
            GridEntries = gridEntries;
        }
    }

    private const float LiquidGridDefaultCellSize = 128f;
    private const int LiquidGridMaxDim = 128;
    private readonly object _liquidSync = new();
    private volatile LiquidSpatialSnapshot? _liquidSnapshot;
    private static long s_nextIdentityId;
    private static long s_nextStaticGeometryVersion;
    private long _identityId;
    private long _staticGeometryVersion;
    private long _brushGeometryVersion;
    private long _chunkGeometryVersion;
    private long _resetEpoch;
    private ulong _geometryHash;
    private volatile bool _geometryHashComputed;
    [ThreadStatic] private static CollisionBih.Walker? t_bihWalker;
    [ThreadStatic] private static List<int>? t_bihLeaves;

    // Epoch dedup for grid queries (DP areagrid_marknumber), per-thread so concurrent grid queries are also safe.
    [ThreadStatic] private static int[]? t_mark;
    [ThreadStatic] private static int t_markNumber;

    // Optional per-chunk block collision layer (backlog K2): copy-on-write dictionary so updating a single
    // chunk swaps ONLY that chunk's Brush[] in O(1) without touching static world brushes/grid/BIH and stays
    // lock-free safe for concurrent readers under sv_threaded.
    private readonly record struct ChunkBucket(Vector3 Mins, Vector3 Maxs, Brush[] Brushes);
    private volatile Dictionary<(int Cx, int Cy, int Cz), ChunkBucket>? _chunkBrushes;
    private float _chunkWorldSize;
    private readonly CollisionWorld? _chunkSource;
    private CollisionWorld ChunkOwner => _chunkSource ?? this;

    public IReadOnlyList<Brush> Brushes => _brushes;
    public int ChunkCount => ChunkOwner._chunkBrushes?.Count ?? 0;

    public int ChunkBrushCount
    {
        get
        {
            Dictionary<(int Cx, int Cy, int Cz), ChunkBucket>? chunks = ChunkOwner._chunkBrushes;
            if (chunks is null || chunks.Count == 0)
                return 0;
            int total = 0;
            foreach (ChunkBucket bucket in chunks.Values)
                total += bucket.Brushes.Length;
            return total;
        }
    }

    /// <summary>A list of every brush at this moment, those of the block layer included.</summary>
    public List<Brush> Snapshot()
    {
        var all = new List<Brush>(_brushes);
        if (ChunkOwner._chunkBrushes is { } chunks)
            foreach (ChunkBucket bucket in chunks.Values)
                all.AddRange(bucket.Brushes);
        return all;
    }

    internal bool DarkPlacesArithmetic { get; init; }

    /// <summary>
    /// Process-unique primitive identity for this static collision geometry (preserved across
    /// <see cref="ShareForThread()"/> views, refreshed on <see cref="Clear"/> or <see cref="LoadPrebuilt"/>).
    /// </summary>
    public long IdentityId => _identityId;

    /// <summary>
    /// Globally unique monotonic version counter bumped via <see cref="System.Threading.Interlocked.Increment(ref long)"/>
    /// on every static brush or chunk geometry mutation (<see cref="AddBrush"/>, <see cref="AddBrushes"/>,
    /// <see cref="Clear"/>, <see cref="LoadPrebuilt"/>, <see cref="SetChunkBrushes"/>, <see cref="ClearChunkBrushes"/>)
    /// and on fresh world construction. Preserved across unmutated <see cref="ShareForThread()"/> snapshots, while
    /// any mutation to either the owner or a share yields a globally unique value that cannot collide.
    /// </summary>
    public long StaticGeometryVersion
    {
        get
        {
            long selfVer = System.Threading.Volatile.Read(ref _staticGeometryVersion);
            if (_chunkSource is { } owner)
            {
                long ownerChunkVer = System.Threading.Volatile.Read(ref owner._chunkGeometryVersion);
                if (ownerChunkVer > selfVer)
                    return ownerChunkVer;
            }
            return selfVer;
        }
    }

    internal long BrushGeometryVersion => System.Threading.Volatile.Read(ref _brushGeometryVersion);

    internal long ChunkGeometryVersion => _chunkSource is { } owner
        ? System.Threading.Volatile.Read(ref owner._chunkGeometryVersion)
        : System.Threading.Volatile.Read(ref _chunkGeometryVersion);

    /// <summary>
    /// Monotonic reset epoch bumped on full world replacement (<see cref="Clear"/> / <see cref="LoadPrebuilt"/>).
    /// </summary>
    public long ResetEpoch => System.Threading.Volatile.Read(ref _resetEpoch);

    /// <summary>
    /// True iff <paramref name="other"/> represents the exact same static brush and chunk geometry snapshot
    /// as this world (either the same instance or an unmutated <see cref="ShareForThread()"/> view whose
    /// identity, reset epoch, brush version, and chunk version still match this world).
    /// </summary>
    public bool HasSameStaticGeometryAs(CollisionWorld other)
    {
        if (ReferenceEquals(this, other))
            return true;
        return _identityId == other._identityId
            && ResetEpoch == other.ResetEpoch
            && BrushGeometryVersion == other.BrushGeometryVersion
            && ChunkGeometryVersion == other.ChunkGeometryVersion
            && StaticGeometryVersion == other.StaticGeometryVersion;
    }

    /// <summary>
    /// Order-stable FNV-1a 64-bit fingerprint of this collision world's static brushes and world bounds,
    /// cached lazily and invalidated on geometry mutation. <c>NavFieldIo.GeometryHash</c> mixes in
    /// <c>NavFieldIo.CanonicalBakeAlgorithmSalt</c> on top of this raw collision fingerprint.
    /// </summary>
    public ulong GetGeometryHash()
    {
        if (_geometryHashComputed)
            return _geometryHash;
        ulong h = ComputeGeometryHash();
        _geometryHash = h;
        _geometryHashComputed = true;
        return h;
    }

    private ulong ComputeGeometryHash()
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong h = offset;

        void Mix(float f)
        {
            uint bits = (uint)BitConverter.SingleToInt32Bits(f);
            for (int b = 0; b < 4; b++)
            {
                h ^= (byte)(bits >> (b * 8));
                h *= prime;
            }
        }

        h ^= (ulong)_brushes.Count;
        h *= prime;
        Mix(_worldMins.X); Mix(_worldMins.Y); Mix(_worldMins.Z);
        Mix(_worldMaxs.X); Mix(_worldMaxs.Y); Mix(_worldMaxs.Z);

        for (int i = 0; i < _brushes.Count; i += 37)
        {
            Brush b = _brushes[i];
            Mix(b.Mins.X); Mix(b.Mins.Y); Mix(b.Mins.Z);
            Mix(b.Maxs.X); Mix(b.Maxs.Y); Mix(b.Maxs.Z);
            h ^= (ulong)b.Contents;
            h *= prime;
        }
        return h;
    }

    public CollisionWorld()
    {
        _identityId = System.Threading.Interlocked.Increment(ref s_nextIdentityId);
        long ver = System.Threading.Interlocked.Increment(ref s_nextStaticGeometryVersion);
        _brushGeometryVersion = ver;
        _staticGeometryVersion = ver;
    }

    private CollisionWorld(
        CollisionWorld source,
        bool followChunkUpdates,
        List<Brush> copiedBrushes,
        Dictionary<(int Cx, int Cy, int Cz), ChunkBucket>? copiedChunks,
        float copiedChunkWorldSize,
        LiquidSpatialSnapshot? copiedLiquidSnapshot)
    {
        _identityId = source._identityId;
        _brushGeometryVersion = System.Threading.Volatile.Read(ref source._brushGeometryVersion);
        _chunkGeometryVersion = System.Threading.Volatile.Read(ref source.ChunkOwner._chunkGeometryVersion);
        _staticGeometryVersion = source.StaticGeometryVersion;
        _resetEpoch = System.Threading.Volatile.Read(ref source._resetEpoch);
        _geometryHash = source._geometryHash;
        _geometryHashComputed = source._geometryHashComputed;
        _brushes = copiedBrushes;
        _cells = source._cells;
        _outside = new List<int>(source._outside);
        _worldMins = source._worldMins;
        _worldMaxs = source._worldMaxs;
        _scaleX = source._scaleX;
        _scaleY = source._scaleY;
        _biasX = source._biasX;
        _biasY = source._biasY;
        _gridBuilt = source._gridBuilt;
        _boundsComputed = source._boundsComputed;
        _liquidSnapshot = copiedLiquidSnapshot;
        _bih = source._bih;
        _packedBih = source._packedBih;
        _bihBrushes = source._bihBrushes;
        _useBih = source._useBih;
        DarkPlacesArithmetic = source.DarkPlacesArithmetic;
        Hulls = source.Hulls;   // a Quake 1 format world: its hulls are only read by a query
        if (followChunkUpdates)
            _chunkSource = source.ChunkOwner;
        else
        {
            _chunkBrushes = copiedChunks;
            _chunkWorldSize = copiedChunkWorldSize;
        }
    }

    /// <summary>
    /// A second world over the same brushes for another thread to query: the brush list, the grid and the
    /// hierarchy are shared (queries only read them), the per-query scratch (the visit marks, the hierarchy
    /// walker) is thread-local, and the two lists are copied (clearing this world later does not pull the
    /// brushes from under the share). Two threads can then query the same geometry at once, each through its
    /// own world (or directly on the same world once finalized).
    /// Call it once the brush set is final, on the thread that owns this world: the active broadphase is built
    /// here if it was not yet. A brush added to this world afterwards is not in the share:
    /// make a new share after changing the set.
    /// </summary>
    public CollisionWorld ShareForThread() => ShareForThread(followChunkUpdates: false);

    // Prediction follows the editor's published block chunks even as the server replaces them.
    // Ordinary particle-worker shares keep their own snapshot, including on level teardown.
    internal CollisionWorld ShareForThread(bool followChunkUpdates)
    {
        BuildBroadphase();
        CollisionWorld owner = ChunkOwner;
        if (followChunkUpdates)
        {
            _ = owner.GetOrBuildLiquidSnapshot();
            List<Brush> brushesCopy;
            lock (_liquidSync)
                brushesCopy = new List<Brush>(_brushes);
            return new CollisionWorld(
                this,
                followChunkUpdates: true,
                copiedBrushes: brushesCopy,
                copiedChunks: null,
                copiedChunkWorldSize: 0f,
                copiedLiquidSnapshot: null);
        }

        List<Brush> snapBrushes;
        Dictionary<(int Cx, int Cy, int Cz), ChunkBucket>? chunksCopy;
        float chunkSizeCopy;
        LiquidSpatialSnapshot? snapCopy;
        if (ReferenceEquals(this, owner))
        {
            lock (owner._liquidSync)
            {
                snapBrushes = new List<Brush>(_brushes);
                chunksCopy = owner._chunkBrushes;
                chunkSizeCopy = owner._chunkWorldSize;
                snapCopy = owner.GetOrBuildLiquidSnapshotLocked();
            }
        }
        else
        {
            lock (_liquidSync)
                snapBrushes = new List<Brush>(_brushes);
            lock (owner._liquidSync)
            {
                chunksCopy = owner._chunkBrushes;
                chunkSizeCopy = owner._chunkWorldSize;
            }
            snapCopy = null;
        }

        return new CollisionWorld(
            this,
            followChunkUpdates: false,
            copiedBrushes: snapBrushes,
            copiedChunks: chunksCopy,
            copiedChunkWorldSize: chunkSizeCopy,
            copiedLiquidSnapshot: snapCopy);
    }

    /// <summary>
    /// Build whichever broadphase is active (<see cref="Bih"/> when <see cref="UseBih"/> is set, else the 2D
    /// grid) and compute <see cref="WorldMins"/>/<see cref="WorldMaxs"/>. Avoids building and populating the
    /// unused 128×128 2D grid when the BIH broadphase is active.
    /// </summary>
    internal void LoadPrebuilt(Brush[] brushes, Vector3 worldMins, Vector3 worldMaxs, CollisionBih? bih)
    {
        lock (_liquidSync)
        {
            _brushes.Clear();
            _brushes.EnsureCapacity(brushes.Length);
            for (int i = 0; i < brushes.Length; i++)
                _brushes.Add(brushes[i]);
            _liquidSnapshot = null;
        }
        _worldMins = worldMins;
        _worldMaxs = worldMaxs;
        _boundsComputed = true;
        _gridBuilt = false;
        _identityId = System.Threading.Interlocked.Increment(ref s_nextIdentityId);
        System.Threading.Interlocked.Increment(ref _resetEpoch);
        long ver = System.Threading.Interlocked.Increment(ref s_nextStaticGeometryVersion);
        System.Threading.Volatile.Write(ref _brushGeometryVersion, ver);
        System.Threading.Volatile.Write(ref _staticGeometryVersion, ver);
        _geometryHashComputed = false;
        _bih = bih;
        _packedBih = null;
        _bihBrushes = bih is not null ? brushes : null;
        if (bih is not null)
            _useBih = true;
    }

    public void BuildBroadphase()
    {
        if (_useBih)
        {
            if (!_boundsComputed)
                ComputeWorldBounds();
            _ = Bih;
        }
        else if (!_gridBuilt)
        {
            BuildGrid();
        }
    }

    private void ComputeWorldBounds()
    {
        if (_brushes.Count == 0)
        {
            _worldMins = _worldMaxs = Vector3.Zero;
            _boundsComputed = true;
            return;
        }
        Vector3 lo = _brushes[0].Mins, hi = _brushes[0].Maxs;
        for (int i = 1; i < _brushes.Count; i++)
        {
            lo = Vector3.Min(lo, _brushes[i].Mins);
            hi = Vector3.Max(hi, _brushes[i].Maxs);
        }
        _worldMins = lo;
        _worldMaxs = hi;
        _boundsComputed = true;
        _geometryHashComputed = false;
    }

    /// <summary>
    /// The clipping hulls of a Quake 1 format map, when this is the world of one: the format has no brushes,
    /// so <see cref="TraceService"/> clips a move against model 0 of this in addition to (in practice,
    /// instead of) the brushes above. Null for every other kind of map.
    /// </summary>
    public Q1HullCollision? Hulls { get; set; }

    public Vector3 WorldMins => _worldMins;
    public Vector3 WorldMaxs => _worldMaxs;

    /// <summary>True if any brush in this collision world (or Q1 clipping hulls) carries <see cref="Q3SurfaceFlags.Slick"/>.</summary>
    public bool HasSlickSurfaces
    {
        get
        {
            if (Hulls is not null) return true;
            if (_chunkSource is { } owner) return owner.HasSlickSurfaces;
            return GetOrBuildLiquidSnapshot().HasSlick;
        }
    }

    /// <summary>True if any brush in this collision world (or Q1 clipping hulls) carries <see cref="SuperContents.LiquidsMask"/>.</summary>
    public bool HasLiquidBrushes
    {
        get
        {
            if (Hulls is not null) return true;
            if (_chunkSource is { } owner) return owner.HasLiquidBrushes;
            return GetOrBuildLiquidSnapshot().HasLiquid;
        }
    }

    /// <summary>Number of cells in the active 2D liquid spatial grid (0 when linear scan is used).</summary>
    internal int LiquidGridCellCount
    {
        get
        {
            if (_chunkSource is { } owner) return owner.LiquidGridCellCount;
            return GetOrBuildLiquidSnapshot().GridStarts.Length;
        }
    }

    /// <summary>
    /// Fast, lock-free on warm cache, liquid-only point contents query against world brushes
    /// (uses an immutable flat 2D XY grid snapshot when &gt; 4 liquid brushes). Safe for concurrent
    /// <see cref="ShareForThread(bool)"/> readers while the owner thread mutates chunk brushes.
    /// </summary>
    internal int PointLiquidContents(Vector3 point)
    {
        if (_chunkSource is { } owner) return owner.PointLiquidContents(point);
        LiquidSpatialSnapshot snap = _liquidSnapshot ?? EnsureLiquidSnapshot();
        if (!snap.HasLiquid && Hulls is null) return 0;

        int contents = 0;
        Brush[] liquids = snap.Brushes;
        if (liquids.Length > 0
            && point.X >= snap.Mins.X && point.X <= snap.Maxs.X
            && point.Y >= snap.Mins.Y && point.Y <= snap.Maxs.Y
            && point.Z >= snap.Mins.Z && point.Z <= snap.Maxs.Z)
        {
            Brush[] gridEntries = snap.GridEntries;
            if (gridEntries.Length > 0)
            {
                int gx = (int)MathF.Floor((point.X - snap.OriginX) * snap.InvCell);
                int gy = (int)MathF.Floor((point.Y - snap.OriginY) * snap.InvCell);
                int gw = snap.GridW;
                int gh = snap.GridH;
                if (gx < 0) gx = 0;
                else if (gx >= gw) gx = gw - 1;
                if (gy < 0) gy = 0;
                else if (gy >= gh) gy = gh - 1;

                int cell = gy * gw + gx;
                int start = snap.GridStarts[cell];
                int end = start + snap.GridCounts[cell];
                for (int i = start; i < end; i++)
                {
                    Brush b = gridEntries[i];
                    if (point.X >= b.Mins.X - 1f && point.X <= b.Maxs.X + 1f
                        && point.Y >= b.Mins.Y - 1f && point.Y <= b.Maxs.Y + 1f
                        && point.Z >= b.Mins.Z - 1f && point.Z <= b.Maxs.Z + 1f
                        && b.ContainsPoint(point))
                    {
                        contents |= b.Contents & SuperContents.LiquidsMask;
                    }
                }
            }
            else
            {
                for (int i = 0; i < liquids.Length; i++)
                {
                    Brush b = liquids[i];
                    if (point.X >= b.Mins.X - 1f && point.X <= b.Maxs.X + 1f
                        && point.Y >= b.Mins.Y - 1f && point.Y <= b.Maxs.Y + 1f
                        && point.Z >= b.Mins.Z - 1f && point.Z <= b.Maxs.Z + 1f
                        && b.ContainsPoint(point))
                    {
                        contents |= b.Contents & SuperContents.LiquidsMask;
                    }
                }
            }
        }
        if (Hulls is { } h)
            contents |= h.PointContents(0, point) & SuperContents.LiquidsMask;
        return contents;
    }

    /// <summary>Reference linear-scan liquid contents query used by unit tests to verify 100% spatial-grid parity.</summary>
    internal int PointLiquidContentsLinearReference(Vector3 point)
    {
        if (_chunkSource is { } owner) return owner.PointLiquidContentsLinearReference(point);
        LiquidSpatialSnapshot snap = _liquidSnapshot ?? EnsureLiquidSnapshot();
        if (!snap.HasLiquid && Hulls is null) return 0;

        int contents = 0;
        Brush[] liquids = snap.Brushes;
        if (liquids.Length > 0
            && point.X >= snap.Mins.X && point.X <= snap.Maxs.X
            && point.Y >= snap.Mins.Y && point.Y <= snap.Maxs.Y
            && point.Z >= snap.Mins.Z && point.Z <= snap.Maxs.Z)
        {
            for (int i = 0; i < liquids.Length; i++)
            {
                Brush b = liquids[i];
                if (point.X >= b.Mins.X - 1f && point.X <= b.Maxs.X + 1f
                    && point.Y >= b.Mins.Y - 1f && point.Y <= b.Maxs.Y + 1f
                    && point.Z >= b.Mins.Z - 1f && point.Z <= b.Maxs.Z + 1f
                    && b.ContainsPoint(point))
                {
                    contents |= b.Contents & SuperContents.LiquidsMask;
                }
            }
        }
        if (Hulls is { } h)
            contents |= h.PointContents(0, point) & SuperContents.LiquidsMask;
        return contents;
    }

    private LiquidSpatialSnapshot GetOrBuildLiquidSnapshot()
        => _liquidSnapshot ?? EnsureLiquidSnapshot();

    private LiquidSpatialSnapshot EnsureLiquidSnapshot()
    {
        lock (_liquidSync)
            return GetOrBuildLiquidSnapshotLocked();
    }

    private LiquidSpatialSnapshot GetOrBuildLiquidSnapshotLocked()
    {
        LiquidSpatialSnapshot? snap = _liquidSnapshot;
        if (snap is not null)
            return snap;
        snap = BuildLiquidSpatialSnapshotLocked();
        _liquidSnapshot = snap;
        return snap;
    }

    private LiquidSpatialSnapshot BuildLiquidSpatialSnapshotLocked()
    {
        bool slick = false;
        bool liquid = false;
        List<Brush>? liquidList = null;
        Vector3 liqMin = new(float.PositiveInfinity);
        Vector3 liqMax = new(float.NegativeInfinity);
        for (int i = 0; i < _brushes.Count; i++)
        {
            Brush b = _brushes[i];
            if ((b.Contents & SuperContents.LiquidsMask) != 0)
            {
                liquid = true;
                if (!b.IsTriangle)
                {
                    (liquidList ??= new List<Brush>(8)).Add(b);
                    liqMin = Vector3.Min(liqMin, b.Mins);
                    liqMax = Vector3.Max(liqMax, b.Maxs);
                }
            }
            if (!slick)
            {
                if ((b.SurfaceFlags & Q3SurfaceFlags.Slick) != 0)
                    slick = true;
                else
                {
                    BrushPlane[] sides = b.Sides;
                    for (int s = 0; s < sides.Length; s++)
                    {
                        if ((sides[s].SurfaceFlags & Q3SurfaceFlags.Slick) != 0)
                        {
                            slick = true;
                            break;
                        }
                    }
                }
            }
        }
        Dictionary<(int Cx, int Cy, int Cz), ChunkBucket>? chunks = _chunkBrushes;
        if (chunks is not null)
        {
            foreach (ChunkBucket bucket in chunks.Values)
            {
                Brush[] list = bucket.Brushes;
                for (int i = 0; i < list.Length; i++)
                {
                    Brush b = list[i];
                    if ((b.Contents & SuperContents.LiquidsMask) != 0)
                    {
                        liquid = true;
                        if (!b.IsTriangle)
                        {
                            (liquidList ??= new List<Brush>(8)).Add(b);
                            liqMin = Vector3.Min(liqMin, b.Mins);
                            liqMax = Vector3.Max(liqMax, b.Maxs);
                        }
                    }
                    if (!slick)
                    {
                        if ((b.SurfaceFlags & Q3SurfaceFlags.Slick) != 0)
                            slick = true;
                        else
                        {
                            BrushPlane[] sides = b.Sides;
                            for (int s = 0; s < sides.Length; s++)
                            {
                                if ((sides[s].SurfaceFlags & Q3SurfaceFlags.Slick) != 0)
                                {
                                    slick = true;
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }

        if (!liquid)
            return slick ? LiquidSpatialSnapshot.SlickOnly : LiquidSpatialSnapshot.Empty;

        Brush[] liquids = liquidList is not null ? liquidList.ToArray() : Array.Empty<Brush>();
        if (liquids.Length == 0)
        {
            return new LiquidSpatialSnapshot(
                hasSlick: slick,
                hasLiquid: true,
                brushes: Array.Empty<Brush>(),
                mins: Vector3.Zero,
                maxs: Vector3.Zero,
                originX: 0f,
                originY: 0f,
                invCell: 0f,
                gridW: 0,
                gridH: 0,
                gridStarts: Array.Empty<int>(),
                gridCounts: Array.Empty<int>(),
                gridEntries: Array.Empty<Brush>());
        }

        Vector3 expandedMins = liqMin - Vector3.One;
        Vector3 expandedMaxs = liqMax + Vector3.One;
        if (liquids.Length <= 4)
        {
            return new LiquidSpatialSnapshot(
                hasSlick: slick,
                hasLiquid: true,
                brushes: liquids,
                mins: expandedMins,
                maxs: expandedMaxs,
                originX: 0f,
                originY: 0f,
                invCell: 0f,
                gridW: 0,
                gridH: 0,
                gridStarts: Array.Empty<int>(),
                gridCounts: Array.Empty<int>(),
                gridEntries: Array.Empty<Brush>());
        }

        float spanX = expandedMaxs.X - expandedMins.X;
        float spanY = expandedMaxs.Y - expandedMins.Y;
        if (!float.IsFinite(spanX) || !float.IsFinite(spanY) || spanX < 0f || spanY < 0f)
        {
            return new LiquidSpatialSnapshot(
                hasSlick: slick,
                hasLiquid: true,
                brushes: liquids,
                mins: expandedMins,
                maxs: expandedMaxs,
                originX: 0f,
                originY: 0f,
                invCell: 0f,
                gridW: 0,
                gridH: 0,
                gridStarts: Array.Empty<int>(),
                gridCounts: Array.Empty<int>(),
                gridEntries: Array.Empty<Brush>());
        }

        float originX = expandedMins.X;
        float originY = expandedMins.Y;
        float maxSpan = MathF.Max(MathF.Max(spanX, spanY), 1f);
        float cellSize = LiquidGridDefaultCellSize;
        if (maxSpan > LiquidGridDefaultCellSize * LiquidGridMaxDim)
            cellSize = maxSpan / LiquidGridMaxDim;
        float invCell = 1f / cellSize;

        int gridW = Math.Clamp((int)MathF.Floor(spanX * invCell) + 1, 1, LiquidGridMaxDim);
        int gridH = Math.Clamp((int)MathF.Floor(spanY * invCell) + 1, 1, LiquidGridMaxDim);
        int cellCount = gridW * gridH;

        var counts = new int[cellCount];
        int totalEntries = 0;

        for (int i = 0; i < liquids.Length; i++)
        {
            Brush b = liquids[i];
            int x0 = (int)MathF.Floor((b.Mins.X - 1f - originX) * invCell);
            int x1 = (int)MathF.Floor((b.Maxs.X + 1f - originX) * invCell);
            int y0 = (int)MathF.Floor((b.Mins.Y - 1f - originY) * invCell);
            int y1 = (int)MathF.Floor((b.Maxs.Y + 1f - originY) * invCell);

            if (x0 < 0) x0 = 0;
            else if (x0 >= gridW) x0 = gridW - 1;
            if (x1 < 0) x1 = 0;
            else if (x1 >= gridW) x1 = gridW - 1;
            if (y0 < 0) y0 = 0;
            else if (y0 >= gridH) y0 = gridH - 1;
            if (y1 < 0) y1 = 0;
            else if (y1 >= gridH) y1 = gridH - 1;

            for (int y = y0; y <= y1; y++)
            {
                int row = y * gridW;
                for (int x = x0; x <= x1; x++)
                {
                    counts[row + x]++;
                    totalEntries++;
                }
            }
        }

        if (totalEntries == 0)
        {
            return new LiquidSpatialSnapshot(
                hasSlick: slick,
                hasLiquid: true,
                brushes: liquids,
                mins: expandedMins,
                maxs: expandedMaxs,
                originX: 0f,
                originY: 0f,
                invCell: 0f,
                gridW: 0,
                gridH: 0,
                gridStarts: Array.Empty<int>(),
                gridCounts: Array.Empty<int>(),
                gridEntries: Array.Empty<Brush>());
        }

        var starts = new int[cellCount];
        int running = 0;
        for (int c = 0; c < cellCount; c++)
        {
            starts[c] = running;
            running += counts[c];
            counts[c] = 0;
        }

        var entries = new Brush[totalEntries];
        for (int i = 0; i < liquids.Length; i++)
        {
            Brush b = liquids[i];
            int x0 = (int)MathF.Floor((b.Mins.X - 1f - originX) * invCell);
            int x1 = (int)MathF.Floor((b.Maxs.X + 1f - originX) * invCell);
            int y0 = (int)MathF.Floor((b.Mins.Y - 1f - originY) * invCell);
            int y1 = (int)MathF.Floor((b.Maxs.Y + 1f - originY) * invCell);

            if (x0 < 0) x0 = 0;
            else if (x0 >= gridW) x0 = gridW - 1;
            if (x1 < 0) x1 = 0;
            else if (x1 >= gridW) x1 = gridW - 1;
            if (y0 < 0) y0 = 0;
            else if (y0 >= gridH) y0 = gridH - 1;
            if (y1 < 0) y1 = 0;
            else if (y1 >= gridH) y1 = gridH - 1;

            for (int y = y0; y <= y1; y++)
            {
                int row = y * gridW;
                for (int x = x0; x <= x1; x++)
                {
                    int cell = row + x;
                    entries[starts[cell] + counts[cell]++] = b;
                }
            }
        }

        return new LiquidSpatialSnapshot(
            hasSlick: slick,
            hasLiquid: true,
            brushes: liquids,
            mins: expandedMins,
            maxs: expandedMaxs,
            originX: originX,
            originY: originY,
            invCell: invCell,
            gridW: gridW,
            gridH: gridH,
            gridStarts: starts,
            gridCounts: counts,
            gridEntries: entries);
    }

    public void AddBrush(Brush b)
    {
        lock (_liquidSync)
        {
            _brushes.Add(b);
            _liquidSnapshot = null;
        }
        _gridBuilt = false;
        _boundsComputed = false;
        _identityId = System.Threading.Interlocked.Increment(ref s_nextIdentityId);
        long ver = System.Threading.Interlocked.Increment(ref s_nextStaticGeometryVersion);
        System.Threading.Volatile.Write(ref _brushGeometryVersion, ver);
        System.Threading.Volatile.Write(ref _staticGeometryVersion, ver);
        _geometryHashComputed = false;
        _bih = null;
        _packedBih = null;
        _bihBrushes = null;
    }

    public void AddBrushes(IEnumerable<Brush> brushes)
    {
        lock (_liquidSync)
        {
            _brushes.AddRange(brushes);
            _liquidSnapshot = null;
        }
        _gridBuilt = false;
        _boundsComputed = false;
        _identityId = System.Threading.Interlocked.Increment(ref s_nextIdentityId);
        long ver = System.Threading.Interlocked.Increment(ref s_nextStaticGeometryVersion);
        System.Threading.Volatile.Write(ref _brushGeometryVersion, ver);
        System.Threading.Volatile.Write(ref _staticGeometryVersion, ver);
        _geometryHashComputed = false;
        _bih = null;
        _packedBih = null;
        _bihBrushes = null;
    }

    public void Clear()
    {
        lock (_liquidSync)
        {
            _brushes.Clear();
            _chunkBrushes = null;
            _chunkWorldSize = 0f;
            _liquidSnapshot = null;
        }
        _gridBuilt = false;
        _boundsComputed = false;
        _identityId = System.Threading.Interlocked.Increment(ref s_nextIdentityId);
        System.Threading.Interlocked.Increment(ref _resetEpoch);
        long ver = System.Threading.Interlocked.Increment(ref s_nextStaticGeometryVersion);
        System.Threading.Volatile.Write(ref _brushGeometryVersion, ver);
        System.Threading.Volatile.Write(ref _chunkGeometryVersion, ver);
        System.Threading.Volatile.Write(ref _staticGeometryVersion, ver);
        _geometryHashComputed = false;
        _bih = null;
        _packedBih = null;
        _bihBrushes = null;
    }

    /// <summary>
    /// Replace or remove the collision brushes belonging to a single block chunk <c>(cx, cy, cz)</c> in place
    /// without rebuilding static world brushes, the broadphase grid, or the BIH (backlog K2).
    /// Copy-on-write dictionary swap keeps concurrent readers safe, and liquid spatial snapshot invalidation
    /// is synchronized with cold-miss rebuilds so concurrent <see cref="PointLiquidContents"/> calls never tear.
    /// </summary>
    public void SetChunkBrushes(int cx, int cy, int cz, float chunkWorldSize, Brush[]? brushes)
    {
        var key = (cx, cy, cz);
        Vector3 lo = default, hi = default;
        bool hasBrushes = brushes is not null && brushes.Length > 0;
        if (hasBrushes)
        {
            lo = brushes![0].Mins;
            hi = brushes[0].Maxs;
            for (int i = 1; i < brushes.Length; i++)
            {
                lo = Vector3.Min(lo, brushes[i].Mins);
                hi = Vector3.Max(hi, brushes[i].Maxs);
            }
        }

        bool worldBoundsEmpty = false;
        lock (_liquidSync)
        {
            Dictionary<(int Cx, int Cy, int Cz), ChunkBucket>? prev = _chunkBrushes;
            if (!hasBrushes)
            {
                if (prev is null || !prev.ContainsKey(key))
                    return;
                var removed = new Dictionary<(int Cx, int Cy, int Cz), ChunkBucket>(prev);
                removed.Remove(key);
                _chunkBrushes = removed.Count > 0 ? removed : null;
                _liquidSnapshot = null;
            }
            else
            {
                var next = prev is not null
                    ? new Dictionary<(int Cx, int Cy, int Cz), ChunkBucket>(prev)
                    : new Dictionary<(int Cx, int Cy, int Cz), ChunkBucket>(4);
                next[key] = new ChunkBucket(lo, hi, brushes!);
                _chunkWorldSize = chunkWorldSize > 0f ? chunkWorldSize : _chunkWorldSize;
                _chunkBrushes = next;
                _liquidSnapshot = null;
                worldBoundsEmpty = _brushes.Count == 0 && (prev is null || prev.Count == 0);
            }
        }

        if (!hasBrushes)
        {
            long remVer = System.Threading.Interlocked.Increment(ref s_nextStaticGeometryVersion);
            System.Threading.Volatile.Write(ref _chunkGeometryVersion, remVer);
            System.Threading.Volatile.Write(ref _staticGeometryVersion, remVer);
            return;
        }

        if (worldBoundsEmpty)
        {
            _worldMins = lo;
            _worldMaxs = hi;
        }
        else
        {
            _worldMins = Vector3.Min(_worldMins, lo);
            _worldMaxs = Vector3.Max(_worldMaxs, hi);
        }
        _geometryHashComputed = false;
        long chunkVer = System.Threading.Interlocked.Increment(ref s_nextStaticGeometryVersion);
        System.Threading.Volatile.Write(ref _chunkGeometryVersion, chunkVer);
        System.Threading.Volatile.Write(ref _staticGeometryVersion, chunkVer);
    }

    /// <summary>Remove all per-chunk block collision brushes without disturbing static world brushes.</summary>
    public void ClearChunkBrushes()
    {
        lock (_liquidSync)
        {
            _chunkBrushes = null;
            _chunkWorldSize = 0f;
            _liquidSnapshot = null;
        }
        long ver = System.Threading.Interlocked.Increment(ref s_nextStaticGeometryVersion);
        System.Threading.Volatile.Write(ref _chunkGeometryVersion, ver);
        System.Threading.Volatile.Write(ref _staticGeometryVersion, ver);
    }

    private void QueryChunkBrushes(Vector3 mins, Vector3 maxs, List<Brush> result)
    {
        CollisionWorld owner = ChunkOwner;
        Dictionary<(int Cx, int Cy, int Cz), ChunkBucket>? chunks = owner._chunkBrushes;
        if (chunks is null || chunks.Count == 0)
            return;

        float cw = owner._chunkWorldSize;
        if (cw > 0f)
        {
            float inv = 1f / cw;
            int x0 = (int)MathF.Floor(mins.X * inv);
            int y0 = (int)MathF.Floor(mins.Y * inv);
            int z0 = (int)MathF.Floor(mins.Z * inv);
            int x1 = (int)MathF.Floor(maxs.X * inv);
            int y1 = (int)MathF.Floor(maxs.Y * inv);
            int z1 = (int)MathF.Floor(maxs.Z * inv);

            long dx = (long)x1 - x0 + 1;
            long dy = (long)y1 - y0 + 1;
            long dz = (long)z1 - z0 + 1;

            if (dx > 0 && dy > 0 && dz > 0
                && dx <= chunks.Count && dy <= chunks.Count && dz <= chunks.Count
                && dx * dy <= chunks.Count && dx * dy * dz <= chunks.Count)
            {
                for (int cz = z0; cz <= z1; cz++)
                for (int cy = y0; cy <= y1; cy++)
                for (int cx = x0; cx <= x1; cx++)
                {
                    if (!chunks.TryGetValue((cx, cy, cz), out ChunkBucket bucket))
                        continue;
                    if (!BoxesOverlap(mins, maxs, bucket.Mins, bucket.Maxs))
                        continue;
                    Brush[] list = bucket.Brushes;
                    for (int i = 0; i < list.Length; i++)
                    {
                        Brush b = list[i];
                        if (BoxesOverlap(mins, maxs, b.Mins, b.Maxs))
                            result.Add(b);
                    }
                }
                return;
            }
        }

        foreach (ChunkBucket bucket in chunks.Values)
        {
            if (!BoxesOverlap(mins, maxs, bucket.Mins, bucket.Maxs))
                continue;
            Brush[] list = bucket.Brushes;
            for (int i = 0; i < list.Length; i++)
            {
                Brush b = list[i];
                if (BoxesOverlap(mins, maxs, b.Mins, b.Maxs))
                    result.Add(b);
            }
        }
    }

    /// <summary>
    /// Find candidates the way DarkPlaces does - by walking a bounding interval hierarchy over the brushes
    /// (<see cref="CollisionBih"/>, Mod_MakeCollisionBIH / Mod_CollisionBIH_TraceBrush) - instead of through
    /// the 2D grid. Off by default; the grid is what the native game runs and was validated on.
    ///
    /// What changes: the candidates of a sweep are the leaves along the path of the box rather than every
    /// brush under the cells it crosses (a long line costs what it crosses, at any height), and they come in
    /// DarkPlaces' order, which decides the outcome of exact ties (two impacts at one fraction, two brushes a
    /// box is equally deep in). The brushes must be in the order Mod_MakeCollisionBIH adds leaves - a model's
    /// brushes, then its collision triangles - which is the order <see cref="BspCollisionBuilder"/> adds them.
    /// </summary>
    public bool UseBih
    {
        get => _useBih;
        set
        {
            _useBih = value;
            if (!value) { _bih = null; _packedBih = null; }
        }
    }

    /// <summary>The hierarchy <see cref="UseBih"/> walks, built on first use. Null while the option is off.</summary>
    public CollisionBih? Bih
    {
        get
        {
            if (!_useBih) return null;
            CollisionBih? bih = _bih;
            if (bih is not null) return bih;
            lock (_bihLock)
                return _bih ??= BuildBih();
        }
    }

    /// <summary>Flat, SIMD-friendly packed BIH built lazily once per world when <see cref="UseBih"/> is active.</summary>
    internal PackedBih? PackedBih
    {
        get
        {
            if (!_useBih) return null;
            PackedBih? packed = _packedBih;
            if (packed is not null) return packed;
            CollisionBih? bih = Bih;
            Brush[]? brushes = _bihBrushes;
            if (bih is null || brushes is null) return null;
            lock (_bihLock)
                return _packedBih ??= PackedBih.Build(bih, brushes);
        }
    }

    internal CollisionBih.Walker BihWalker => t_bihWalker ??= new CollisionBih.Walker();
    internal Brush[]? BihBrushes => _bihBrushes;
    internal bool HasChunks => _chunkBrushes is { Count: > 0 };

    private CollisionBih BuildBih()
    {
        int n = _brushes.Count;
        Brush[] arr = _brushes.ToArray();
        _bihBrushes = arr;
        Vector3[] mins = new Vector3[n], maxs = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            // A leaf's box is the brush's bounds grown by one unit (Collision_NewBrushFromPlanes'
            // "brush->mins[0] -= 1", Mod_MakeCollisionBIH's "- 1" / "+ 1" for a triangle, whose
            // Brush carries its bounds already grown).
            Brush b = arr[i];
            if (b.IsTriangle)
            {
                mins[i] = b.Mins;
                maxs[i] = b.Maxs;
            }
            else
            {
                mins[i] = b.Mins - Vector3.One;
                maxs[i] = b.Maxs + Vector3.One;
            }
        }
        return CollisionBih.Build(mins, maxs);
    }

    // The leaves of a walk, as brushes, in the order walked.
    private void QueryBih(CollisionBih bih, Vector3 start, Vector3 end, Vector3 boxMins, Vector3 boxMaxs, List<Brush> result)
    {
        // "calculate tracebox-like parameters for efficient culling": the walk follows the centre of
        // the box's bounds.
        Vector3 centre = (boxMins + boxMaxs) * 0.5f;
        CollisionBih.Walker walker = t_bihWalker ??= new CollisionBih.Walker();
        List<int> leaves = t_bihLeaves ??= new List<int>(64);
        leaves.Clear();
        bih.QuerySwept(walker, start + centre, end + centre, boxMins - centre, boxMaxs - centre, leaves);
        Brush[]? brushes = _bihBrushes;
        if (brushes is not null)
        {
            for (int i = 0; i < leaves.Count; i++) result.Add(brushes[leaves[i]]);
        }
        else
        {
            for (int i = 0; i < leaves.Count; i++) result.Add(_brushes[leaves[i]]);
        }
    }

    private static int[] RentThreadMark(int brushCount, out int mark)
    {
        int[]? arr = t_mark;
        if (arr is null || arr.Length < brushCount)
        {
            t_mark = arr = new int[brushCount];
            t_markNumber = 1;
            mark = 1;
            return arr;
        }
        int next = ++t_markNumber;
        if (next == 0)
        {
            Array.Clear(arr, 0, arr.Length);
            t_markNumber = next = 1;
        }
        mark = next;
        return arr;
    }

    /// <summary>
    /// (Re)build the broadphase grid sized to the world bounds. Call after the brush set is finalized;
    /// <see cref="Query"/> builds it lazily if needed. Mirrors World_SetSize + World_LinkEdict_AreaGrid.
    /// </summary>
    public void BuildGrid()
    {
        if (_brushes.Count == 0)
        {
            _worldMins = _worldMaxs = Vector3.Zero;
            _cells = null;
            _outside.Clear();
            _boundsComputed = true;
            _gridBuilt = true;
            return;
        }

        // world bounds = union of all brush bounds
        ComputeWorldBounds();
        Vector3 lo = _worldMins, hi = _worldMaxs;

        // DP: areagrid_size = max(extent, AREA_GRID*mingridsize); scale = AREA_GRID/size; bias = -mins (+half-cell)
        float sizeX = MathF.Max(hi.X - lo.X, 1.0f);
        float sizeY = MathF.Max(hi.Y - lo.Y, 1.0f);
        _scaleX = GridDim / sizeX;
        _scaleY = GridDim / sizeY;
        _biasX = -lo.X;
        _biasY = -lo.Y;

        _cells = new List<int>[GridDim * GridDim];
        _outside.Clear();

        for (int bi = 0; bi < _brushes.Count; bi++)
            LinkBrush(bi, _brushes[bi]);

        _gridBuilt = true;
    }

    private void LinkBrush(int index, Brush b)
    {
        GridRange(b.Mins, b.Maxs, out int x0, out int y0, out int x1, out int y1, out bool outside);
        if (outside)
        {
            _outside.Add(index);
            return;
        }
        for (int y = y0; y < y1; y++)
        {
            int row = y * GridDim;
            for (int x = x0; x < x1; x++)
            {
                int cell = row + x;
                (_cells![cell] ??= new List<int>()).Add(index);
            }
        }
    }

    // Convert an AABB to inclusive-exclusive grid cell range; report 'outside' if it spills the grid.
    private void GridRange(Vector3 mins, Vector3 maxs, out int x0, out int y0, out int x1, out int y1, out bool outside)
    {
        x0 = (int)MathF.Floor((mins.X + _biasX) * _scaleX);
        y0 = (int)MathF.Floor((mins.Y + _biasY) * _scaleY);
        x1 = (int)MathF.Floor((maxs.X + _biasX) * _scaleX) + 1;
        y1 = (int)MathF.Floor((maxs.Y + _biasY) * _scaleY) + 1;

        outside = x0 < 0 || y0 < 0 || x1 > GridDim || y1 > GridDim;
        // Always clamp to the grid — callers rely on the clamped range even when 'outside' is reported. LinkBrush
        // sends a spilling brush to _outside; Query scans the clamped cells PLUS _outside, which is candidate-
        // identical to a full scan because every in-grid brush is linked to all cells it overlaps (see Query).
        if (x0 < 0) x0 = 0;
        if (y0 < 0) y0 = 0;
        if (x1 > GridDim) x1 = GridDim;
        if (y1 > GridDim) y1 = GridDim;
    }

    /// <summary>
    /// Gather candidate brushes whose AABB overlaps [mins,maxs], appending into <paramref name="result"/>.
    /// Uses the grid when built, otherwise brute-forces (still correct, just slower).
    /// </summary>
    public void Query(Vector3 mins, Vector3 maxs, List<Brush> result)
    {
        if (Bih is { } bih)
        {
            // A box at rest, walked as a move of no length. (DarkPlaces' walk pads the box by a unit;
            // the candidates are a superset of the grid's.)
            QueryBih(bih, Vector3.Zero, Vector3.Zero, mins, maxs, result);
            QueryChunkBrushes(mins, maxs, result);
            return;
        }
        if (!_gridBuilt) BuildGrid();

        if (_cells == null)
        {
            // brute force (no grid — e.g. empty or degenerate world)
            for (int i = 0; i < _brushes.Count; i++)
            {
                var b = _brushes[i];
                if (BoxesOverlap(mins, maxs, b.Mins, b.Maxs))
                    result.Add(b);
            }
            QueryChunkBrushes(mins, maxs, result);
            return;
        }

        int[] markArr = RentThreadMark(_brushes.Count, out int mark);

        // always-scan outside list
        for (int i = 0; i < _outside.Count; i++)
        {
            int idx = _outside[i];
            if (markArr[idx] == mark) continue;
            markArr[idx] = mark;
            var b = _brushes[idx];
            if (BoxesOverlap(mins, maxs, b.Mins, b.Maxs))
                result.Add(b);
        }

        // (perf 2026-06-14) A query box that SPILLS the grid — any long ray: weapon hitscan, AI line-of-sight,
        // and the 32768-qu crosshair true-aim ray — used to brute-force EVERY brush in the map here, making the
        // trace O(total brushes) and dominating frame time on brush-dense maps (catharsis: ~3 ms per such ray).
        // It suffices to scan the CLAMPED grid range plus _outside (already scanned just above): every brush is
        // either in _outside (it spilled the grid at link time) or linked to ALL in-grid cells it overlaps, so the
        // clamped scan yields the IDENTICAL candidate set the old full scan did — verified by the BspCollision /
        // differential trace suites. GridRange now always returns the clamped range.
        GridRange(mins, maxs, out int x0, out int y0, out int x1, out int y1, out _);

        for (int y = y0; y < y1; y++)
        {
            int row = y * GridDim;
            for (int x = x0; x < x1; x++)
            {
                var bucket = _cells[row + x];
                if (bucket == null) continue;
                for (int k = 0; k < bucket.Count; k++)
                {
                    int idx = bucket[k];
                    if (markArr[idx] == mark) continue;
                    markArr[idx] = mark;
                    var b = _brushes[idx];
                    if (BoxesOverlap(mins, maxs, b.Mins, b.Maxs))
                        result.Add(b);
                }
            }
        }

        QueryChunkBrushes(mins, maxs, result);
    }

    /// <summary>AABB overlap test (DP BoxesOverlap).</summary>
    public static bool BoxesOverlap(Vector3 amins, Vector3 amaxs, Vector3 bmins, Vector3 bmaxs)
        => amins.X <= bmaxs.X && amaxs.X >= bmins.X
        && amins.Y <= bmaxs.Y && amaxs.Y >= bmins.Y
        && amins.Z <= bmaxs.Z && amaxs.Z >= bmins.Z;

    /// <summary>
    /// Gather candidates for a SWEPT box move [start→end] expanded by [boxMins,boxMaxs] — the long-trace
    /// counterpart of <see cref="Query"/>. A long DIAGONAL trace's enclosing AABB covers O(length²) grid
    /// cells: the 2026-06-14 clamp bounded the scan, but a cross-map shot still visited half the grid and
    /// handed every brush under that rectangle to the narrowphase — the catharsis melts (a long shotgun
    /// blast = 14 penetrating pellet traces = 70–305 ms in <c>wf.shotgun</c>; the <c>hud.trueaim</c> box
    /// trace, bot line-of-sight — all the same rectangle). DP never sees this: its world trace recurses
    /// the BSP tree and only touches the ray corridor. Here we march the sweep in cell-sized segments and
    /// union each segment's small rectangle query. Correct by construction: the swept volume is contained
    /// in the union of the per-segment AABBs, so every brush the sweep can touch overlaps at least one
    /// segment's query box (the epoch mark dedups brushes shared by adjacent segments); the narrowphase
    /// then clips exactly as before. Cost: O(cells along the line), not O(width × height).
    /// Short sweeps (≤ ~3 cells of XY travel — every normal movement step) take the plain rectangle path.
    /// </summary>
    public void QuerySwept(Vector3 start, Vector3 end, Vector3 boxMins, Vector3 boxMaxs, List<Brush> result)
    {
        if (Bih is { } bih)
        {
            QueryBih(bih, start, end, boxMins, boxMaxs, result);
            Vector3 bihMins = new(
                MathF.Min(start.X, end.X) + boxMins.X - 1f,
                MathF.Min(start.Y, end.Y) + boxMins.Y - 1f,
                MathF.Min(start.Z, end.Z) + boxMins.Z - 1f);
            Vector3 bihMaxs = new(
                MathF.Max(start.X, end.X) + boxMaxs.X + 1f,
                MathF.Max(start.Y, end.Y) + boxMaxs.Y + 1f,
                MathF.Max(start.Z, end.Z) + boxMaxs.Z + 1f);
            QueryChunkBrushes(bihMins, bihMaxs, result);
            return;
        }
        if (!_gridBuilt) BuildGrid();

        // DP's world gather pads the sweep box by ±1 (see TraceService.SweptBounds, which the entity
        // broadphase still uses). Fold the pad in here so every path below keeps that slop; it also
        // covers the float drift the segment march accumulates (≤ ~0.5 over a max-range trace).
        boxMins -= Vector3.One;
        boxMaxs += Vector3.One;

        Vector3 delta = end - start;
        float cellX = _scaleX > 0f ? 1f / _scaleX : 0f;   // world units per grid cell
        float cellY = _scaleY > 0f ? 1f / _scaleY : 0f;
        float step = MathF.Max(cellX, cellY);
        float xyTravel = MathF.Max(MathF.Abs(delta.X), MathF.Abs(delta.Y));

        if (_cells == null || step <= 0f || xyTravel <= step * 3f)
        {
            // Short (or gridless) — the rectangle is already tight; keep the proven path.
            Vector3 qmins = new(
                MathF.Min(start.X, end.X) + boxMins.X,
                MathF.Min(start.Y, end.Y) + boxMins.Y,
                MathF.Min(start.Z, end.Z) + boxMins.Z);
            Vector3 qmaxs = new(
                MathF.Max(start.X, end.X) + boxMaxs.X,
                MathF.Max(start.Y, end.Y) + boxMaxs.Y,
                MathF.Max(start.Z, end.Z) + boxMaxs.Z);
            Query(qmins, qmaxs, result);
            return;
        }

        int[] markArr = RentThreadMark(_brushes.Count, out int mark);

        // MARK SEMANTICS (fixed 2026-07-27): the mark means "already IN result", NOT "already looked at".
        // Query can mark on sight because it has ONE test box — every brush is tested against it exactly once.
        // QuerySwept has one box PER SEGMENT, so marking on sight pins each brush to the verdict of the first
        // segment that happens to reach its cell: a brush that fails THAT segment's box but overlaps a LATER
        // one was never re-tested and silently vanished from the candidate set, so the narrowphase never clipped
        // it and the trace passed through solid geometry. Cells are XY buckets spanning all Z, and a segment's
        // box covers up to 4 cells, so an early segment routinely reaches a cell it is still far from in Z —
        // e.g. sweeping (0,0,0)→(200,0,2000) past a brush at x[100,128] z[1200,1300]: segment 1 reaches its cell
        // and fails on Z, segment 2 genuinely hits it and skipped it. Long traces with real Z travel (hitscan up
        // or down a height change, bot LOS, crosshair true-aim) are exactly the case this broadphase exists for.
        // Re-testing an unadded brush per overlapping segment is a handful of AABB compares — pay it.

        // The always-scan outside list, tested against the FULL sweep AABB (same as Query would). A brush that
        // fails THIS box cannot overlap any segment box (every segment box is contained in the full one), so
        // leaving it unmarked costs at most a repeat compare below and keeps one meaning for the mark.
        Vector3 fullMins = new(
            MathF.Min(start.X, end.X) + boxMins.X,
            MathF.Min(start.Y, end.Y) + boxMins.Y,
            MathF.Min(start.Z, end.Z) + boxMins.Z);
        Vector3 fullMaxs = new(
            MathF.Max(start.X, end.X) + boxMaxs.X,
            MathF.Max(start.Y, end.Y) + boxMaxs.Y,
            MathF.Max(start.Z, end.Z) + boxMaxs.Z);
        for (int i = 0; i < _outside.Count; i++)
        {
            int idx = _outside[i];
            if (markArr[idx] == mark) continue;
            var b = _brushes[idx];
            if (BoxesOverlap(fullMins, fullMaxs, b.Mins, b.Maxs))
            {
                markArr[idx] = mark;
                result.Add(b);
            }
        }

        // March cell-sized segments along the sweep; each segment queries its own small rectangle.
        int segs = (int)(xyTravel / step) + 1;
        Vector3 segDelta = delta / segs;
        Vector3 p = start;
        for (int s = 0; s < segs; s++)
        {
            Vector3 q = s == segs - 1 ? end : p + segDelta;   // land exactly on end — segDelta drift must not shorten the corridor
            Vector3 smins = new(
                MathF.Min(p.X, q.X) + boxMins.X,
                MathF.Min(p.Y, q.Y) + boxMins.Y,
                MathF.Min(p.Z, q.Z) + boxMins.Z);
            Vector3 smaxs = new(
                MathF.Max(p.X, q.X) + boxMaxs.X,
                MathF.Max(p.Y, q.Y) + boxMaxs.Y,
                MathF.Max(p.Z, q.Z) + boxMaxs.Z);
            GridRange(smins, smaxs, out int x0, out int y0, out int x1, out int y1, out _);
            for (int y = y0; y < y1; y++)
            {
                int row = y * GridDim;
                for (int x = x0; x < x1; x++)
                {
                    var bucket = _cells[row + x];
                    if (bucket == null) continue;
                    for (int k = 0; k < bucket.Count; k++)
                    {
                        int idx = bucket[k];
                        if (markArr[idx] == mark) continue;   // already in result
                        var b = _brushes[idx];
                        if (BoxesOverlap(smins, smaxs, b.Mins, b.Maxs))
                        {
                            markArr[idx] = mark;
                            result.Add(b);
                        }
                    }
                }
            }
            p = q;
        }

        QueryChunkBrushes(fullMins, fullMaxs, result);
    }
}
