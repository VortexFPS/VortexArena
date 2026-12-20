// Port of Base/darkplaces/collision.c Collision_NewBrushFromPlanes (the points and edge directions it
// derives from a brush's planes) and polygon.c PolygonD_QuadForPlane / PolygonD_Divide.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace VortexArena.Engine.Collision;

/// <summary>
/// The corner points and edge directions of a brush as DarkPlaces derives them: for each plane in
/// turn a huge quad on it is clipped by every other plane ("construct a collision brush (points,
/// planes, and renderable mesh) from a set of planes"), and the corners of what is left are collected
/// - a corner closer than a quarter of a unit to one already collected being that one.
///
/// <see cref="BspCollisionBuilder"/>'s own way (intersect every three planes, keep what lies inside)
/// finds the same brush, but not the same floats: where several corners fall within that quarter
/// unit of each other - the thin end of a sliver, of which model clip brushes are full - DarkPlaces
/// keeps the first one its plane order reaches and this builder kept another, and the sweep measures
/// a brush by its corners ("startplane[3] = furthestplanedist_float(startplane, other->points)"). On
/// xoylent that put the top of one such brush 0.06 units lower than a DarkPlaces server has it.
/// Used when <see cref="BspCollisionOptions.DarkPlacesBrushPoints"/> is set.
/// </summary>
internal static class DarkPlacesBrushGeometry
{
    private const int MaxPlanes = 256, MaxPoints = 256, MaxEdgeDirs = 256, MaxElements = 256, PolygonMaxPoints = 64;
    private const double PlaneDistEpsilon = 2.0f / 32.0f;   // COLLISION_PLANE_DIST_EPSILON
    private const float Snap2 = 2.0f / 32.0f;               // COLLISION_SNAP2, compared with a squared distance
    private const float EdgeDirDotEpsilon = 0.999f;         // COLLISION_EDGEDIR_DOT_EPSILON

    private sealed class Scratch
    {
        public readonly double[] Pnx = new double[MaxPlanes];
        public readonly double[] Pny = new double[MaxPlanes];
        public readonly double[] Pnz = new double[MaxPlanes];
        public readonly double[] Pdist = new double[MaxPlanes];
        public readonly double[] BufA = new double[3 * PolygonMaxPoints];
        public readonly double[] BufB = new double[3 * PolygonMaxPoints];
        public readonly double[] Dists = new double[PolygonMaxPoints];
        public readonly Vector3[] Points = new Vector3[MaxPoints];
        public readonly Vector3[] Edges = new Vector3[MaxEdgeDirs];
    }

    [ThreadStatic] private static Scratch? t_scratch;

    /// <summary>
    /// False where Collision_NewBrushFromPlanes returns NULL - the brush then does not exist for a
    /// DarkPlaces server: 256 planes or more, a face of more than 64 corners, more than 256 distinct
    /// corners or edge directions, faces that make more than 85 triangles between them, or fewer
    /// than four planes.
    /// </summary>
    public static bool Build(BrushPlane[] planes, out Vector3[] points, out Vector3[] edgeDirs, bool needEdgeDirs = true)
    {
        points = edgeDirs = Array.Empty<Vector3>();
        int count = planes.Length;
        // check if there are too many planes and skip the brush
        if (count >= MaxPlanes || count < 4) return false;

        // Per-thread reusable scratch buffers avoid both heap allocation and stackalloc localsinit zeroing
        // (~7 KB zeroed per brush across 75k+ brushes on large maps).
        Scratch sc = t_scratch ??= new Scratch();
        double[] pnx = sc.Pnx, pny = sc.Pny, pnz = sc.Pnz, pdist = sc.Pdist;
        double maxdist = 0;
        for (int j = 0; j < count; j++)
        {
            ref readonly BrushPlane p = ref planes[j];
            pnx[j] = p.Normal.X;
            pny[j] = p.Normal.Y;
            pnz[j] = p.Normal.Z;
            double d = p.Dist;
            pdist[j] = d;
            double ad = Math.Abs(d);
            if (ad > maxdist) maxdist = ad;
        }
        // now make it large enough to enclose the entire brush, and round it off to a reasonable multiple of 1024
        maxdist = Math.Floor(maxdist * (4.0 / 1024.0) + 2) * 1024.0;

        Vector3[] pointsBuf = sc.Points;
        Vector3[] edgeBuf = sc.Edges;
        int pointCount = 0, edgeCount = 0;
        double[] bufA = sc.BufA;
        double[] bufB = sc.BufB;
        double[] dists = sc.Dists;
        int elements = 0;
        for (int j = 0; j < count; j++)
        {
            // create a large polygon from the plane
            bool useA = true;
            QuadForPlane(bufA, pnx[j], pny[j], pnz[j], pdist[j], maxdist);
            int n = 4;
            // clip it by all other planes
            for (int k = 0; k < count && n >= 3 && n <= PolygonMaxPoints; k++)
            {
                if (k == j) continue;
                // we want to keep the inside of the brush plane so we flip the cutting plane
                int nextN = useA
                    ? Divide(n, bufA, -pnx[k], -pny[k], -pnz[k], -pdist[k], PlaneDistEpsilon, bufB, dists, out bool unchanged)
                    : Divide(n, bufB, -pnx[k], -pny[k], -pnz[k], -pdist[k], PlaneDistEpsilon, bufA, dists, out unchanged);
                n = nextN;
                if (!unchanged)
                    useA = !useA;
            }
            // if nothing is left, skip it
            if (n < 3) continue;
            // check if there are too many polygon vertices for buffer
            if (n > PolygonMaxPoints) return false;
            // check if there are too many triangle elements for buffer
            if (elements + (n - 2) * 3 > MaxElements) return false;
            elements += (n - 2) * 3;

            double[] poly = useA ? bufA : bufB;

            // add the unique points for this polygon
            for (int k = 0; k < n; k++)
            {
                int k3 = k * 3;
                // downgrade to float precision before comparing
                Vector3 v = new((float)poly[k3], (float)poly[k3 + 1], (float)poly[k3 + 2]);
                // check if there is already a matching point (no duplicates)
                int m;
                for (m = 0; m < pointCount; m++)
                {
                    Vector3 d = v - pointsBuf[m];
                    if (d.X * d.X + d.Y * d.Y + d.Z * d.Z < Snap2) break;
                }
                if (m == pointCount)
                {
                    // check if there are too many and skip the brush
                    if (pointCount >= MaxPoints) return false;
                    pointsBuf[pointCount++] = v;
                }
            }

            // add the unique edgedirs for this polygon (skipped for static worldspawn brushes with
            // HasAabbPlanes: TraceService never consults EdgeDirs when box.IsAabb && other.HasAabbPlanes,
            // and because every polygon of n >= 3 vertices adds (n-2)*3 >= n to elements <= 256, edgeCount
            // can never exceed MaxEdgeDirs = 256 before MaxElements rejects the brush).
            if (needEdgeDirs)
            {
                for (int k = 0, prev = n - 1; k < n; prev = k, k++)
                {
                    int k3 = k * 3, p3 = prev * 3;
                    // downgrade to float precision before comparing
                    Vector3 dir = new((float)(poly[k3] - poly[p3]), (float)(poly[k3 + 1] - poly[p3 + 1]), (float)(poly[k3 + 2] - poly[p3 + 2]));
                    // VectorNormalize
                    float ilength = dir.X * dir.X + dir.Y * dir.Y + dir.Z * dir.Z;
                    if (ilength != 0) ilength = (float)(1.0 / Math.Sqrt(ilength));
                    dir = new Vector3(dir.X * ilength, dir.Y * ilength, dir.Z * ilength);
                    // check if there is already a matching edgedir (no duplicates)
                    if (HasEdgeDir(edgeBuf, edgeCount, dir)) continue;
                    // try again with negated edgedir
                    dir = -dir;
                    if (HasEdgeDir(edgeBuf, edgeCount, dir)) continue;
                    // check if there are too many and skip the brush
                    if (edgeCount >= MaxEdgeDirs) return false;
                    // add the new one (the negated one, as the C does)
                    edgeBuf[edgeCount++] = dir;
                }
            }
        }
        points = new Vector3[pointCount];
        Array.Copy(pointsBuf, points, pointCount);
        if (needEdgeDirs)
        {
            edgeDirs = new Vector3[edgeCount];
            Array.Copy(edgeBuf, edgeDirs, edgeCount);
        }
        else
        {
            edgeDirs = Array.Empty<Vector3>();
        }
        return true;
    }

    private static bool HasEdgeDir(Vector3[] edges, int count, Vector3 dir)
    {
        for (int i = 0; i < count; i++)
        {
            Vector3 e = edges[i];
            if (dir.X * e.X + dir.Y * e.Y + dir.Z * e.Z >= EdgeDirDotEpsilon) return true;
        }
        return false;
    }

    // PolygonD_QuadForPlane
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void QuadForPlane(double[] o, double nx, double ny, double nz, double dist, double size)
    {
        double ux, uy, uz;
        if (Math.Abs(nz) > Math.Abs(nx) && Math.Abs(nz) > Math.Abs(ny)) { ux = 1; uy = 0; uz = 0; }
        else { ux = 0; uy = 0; uz = 1; }
        // d = -DotProduct(quadup, planenormal); VectorMA(quadup, d, planenormal, quadup); VectorNormalize(quadup)
        double d = -(ux * nx + uy * ny + uz * nz);
        ux += d * nx;
        uy += d * ny;
        uz += d * nz;
        d = 1.0 / Math.Sqrt(ux * ux + uy * uy + uz * uz);
        ux *= d;
        uy *= d;
        uz *= d;
        // CrossProduct(quadup, planenormal, quadright)
        double rx = uy * nz - uz * ny, ry = uz * nx - ux * nz, rz = ux * ny - uy * nx;
        // make the points
        double cx = dist * nx, cy = dist * ny, cz = dist * nz;
        double srx = size * rx, sry = size * ry, srz = size * rz;
        double sux = size * ux, suy = size * uy, suz = size * uz;
        o[0] = cx - srx + sux;
        o[1] = cy - sry + suy;
        o[2] = cz - srz + suz;
        o[3] = cx + srx + sux;
        o[4] = cy + sry + suy;
        o[5] = cz + srz + suz;
        o[6] = cx + srx - sux;
        o[7] = cy + sry - suy;
        o[8] = cz + srz - suz;
        o[9] = cx - srx - sux;
        o[10] = cy - sry - suy;
        o[11] = cz - srz - suz;
    }

    // PolygonD_Divide, the front half only: the part of the polygon on the front of the plane, and how
    // many points that takes (more than fit are counted and not stored, as in the C).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Divide(int inCount, double[] input, double nx, double ny, double nz, double dist, double epsilon, double[] front, double[] dists, out bool unchanged)
    {
        if (inCount == 0) { unchanged = true; return 0; }
        // Fast check: evaluate signed distances for all vertices first. Most brush planes do not clip most
        // faces at all (all vertices strictly on the front side or strictly behind), letting us return
        // immediately without copying any coordinates.
        int frontSides = 0, backSides = 0;
        for (int i = 0, p = 0; i < inCount; i++, p += 3)
        {
            double d = input[p] * nx + input[p + 1] * ny + input[p + 2] * nz - dist;
            dists[i] = d;
            if (d > epsilon) frontSides++;
            else if (d < -epsilon) backSides++;
        }
        if (backSides == 0)
        {
            // Every vertex has dist >= -epsilon and no edge crosses: output is identical to input.
            unchanged = true;
            return inCount;
        }
        if (frontSides == 0)
        {
            // No vertex strictly in front, and at least one strictly behind: only on-plane vertices remain,
            // zero edge crossings possible. If fewer than 3 on-plane vertices remain, caller skips the face
            // immediately so we don't even need to copy coordinates.
            int onCount = inCount - backSides;
            if (onCount < 3)
            {
                unchanged = true;
                return onCount;
            }
            unchanged = false;
            int kept = 0;
            for (int i = 0, p = 0; i < inCount; i++, p += 3)
            {
                if (dists[i] >= -epsilon)
                {
                    if (kept < PolygonMaxPoints)
                    {
                        int f3 = kept * 3;
                        front[f3] = input[p];
                        front[f3 + 1] = input[p + 1];
                        front[f3 + 2] = input[p + 2];
                    }
                    kept++;
                }
            }
            return kept;
        }

        unchanged = false;
        int frontCount = 0;
        const int max = PolygonMaxPoints;
        for (int i = 0; i < inCount; i++)
        {
            int nextIdx = (i + 1) < inCount ? (i + 1) : 0;
            int p = i * 3, n = nextIdx * 3;
            double pdist = dists[i];
            double ndist = dists[nextIdx];
            if (pdist >= -epsilon)
            {
                if (frontCount < max)
                {
                    int f3 = frontCount * 3;
                    front[f3] = input[p];
                    front[f3 + 1] = input[p + 1];
                    front[f3 + 2] = input[p + 2];
                }
                frontCount++;
            }
            if ((pdist > epsilon && ndist < -epsilon) || (pdist < -epsilon && ndist > epsilon))
            {
                double frac = pdist / (pdist - ndist);
                if (frontCount < max)
                {
                    int f3 = frontCount * 3;
                    front[f3] = input[p] + frac * (input[n] - input[p]);
                    front[f3 + 1] = input[p + 1] + frac * (input[n + 1] - input[p + 1]);
                    front[f3 + 2] = input[p + 2] + frac * (input[n + 2] - input[p + 2]);
                }
                frontCount++;
            }
        }
        return frontCount;
    }
}
