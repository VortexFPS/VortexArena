using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// The brush CSG kernel: turns a convex brush's plane set into the polygon ("winding") of each face.
/// This is the port of q3map2's <c>polylib.c</c> (<c>BaseWindingForPlane</c> / <c>ChopWindingInPlace</c>)
/// reduced to what map geometry needs, and it is the foundation of the whole editable-geometry pipeline:
/// both importers (<see cref="BspToVmap"/>, <see cref="MapSourceReader"/>) and the render/collision builders
/// evaluate geometry through it, because a <c>.map</c> file — and an edited brush — carry ONLY planes.
///
/// Method: start each face with a huge quad lying in its own plane, then clip that quad against every OTHER
/// face's half-space. What survives is exactly the face's polygon. Vertices come out in counter-clockwise
/// order seen from OUTSIDE the brush (the face normal's side).
/// </summary>
public static class VmapWinding
{
    /// <summary>
    /// Half-extent of the initial quad, matching q3map2's <c>MAX_WORLD_COORD</c> (128k). Comfortably larger
    /// than any legal map (±32k), and the quad is immediately clipped down, so the coarse float precision at
    /// this magnitude never reaches the final vertices.
    /// </summary>
    public const float BaseExtent = 128f * 1024f;

    /// <summary>Points closer than this to a clip plane count as ON it (q3map2 <c>ON_EPSILON</c>).</summary>
    public const float OnEpsilon = 0.1f;

    /// <summary>Vertices closer together than this are merged when a winding is finalized.</summary>
    public const float WeldEpsilon = 0.01f;

    /// <summary>
    /// The polygons of every face of <paramref name="brush"/>, in the same order as
    /// <see cref="VmapBrush.Faces"/>. A face that is entirely clipped away by the other planes (a "bevel"
    /// plane that contributes no surface) yields an EMPTY array at its index rather than being dropped, so
    /// indices stay aligned with the face list.
    /// </summary>
    public static Vector3[][] BuildBrushWindings(VmapBrush brush)
    {
        Vector3[][] kept = Outline(brush).Windings;
        var result = new Vector3[kept.Length][];
        for (int i = 0; i < kept.Length; i++)
            result[i] = kept[i].Length == 0 ? kept[i] : (Vector3[])kept[i].Clone();
        return result;
    }

    /// <summary>
    /// Fast, zero-wrapper winding builder directly from a flat span of face planes (used by background workers
    /// like <see cref="VmapMapChecker"/>, Radiant render cache, and wireframe builders so they never allocate
    /// temporary <see cref="VmapBrush"/>, <see cref="VmapFace"/>, or <see cref="BrushOutline"/> wrappers).
    /// </summary>
    public static Vector3[][] BuildWindingsFromPlanes(ReadOnlySpan<VmapPlane> planes)
    {
        int n = planes.Length;
        if (n == 0)
            return Array.Empty<Vector3[]>();
        if (n < 4)
        {
            var empty = new Vector3[n][];
            Array.Fill(empty, Array.Empty<Vector3>());
            return empty;
        }

        if (n == 6 && TryGetExactAxialBoxBoundsFromPlanes(planes, out Vector3 lo, out Vector3 hi))
            return BuildExactAxialBoxWindingsFromPlanes(planes, lo, hi);

        var windings = new Vector3[n][];
        for (int i = 0; i < n; i++)
            windings[i] = ClipFaceFromPlanes(planes, i);
        return windings;
    }

    private static bool TryGetExactAxialBoxBoundsFromPlanes(ReadOnlySpan<VmapPlane> planes, out Vector3 mins, out Vector3 maxs)
    {
        mins = maxs = Vector3.Zero;
        if (planes.Length != 6)
            return false;

        int mask = 0;
        float minX = 0f, maxX = 0f, minY = 0f, maxY = 0f, minZ = 0f, maxZ = 0f;
        for (int i = 0; i < 6; i++)
        {
            VmapPlane p = planes[i];
            Vector3 n = p.Normal;
            if (n.X == 1f && n.Y == 0f && n.Z == 0f)       { mask |= 1;  maxX = p.Dist; }
            else if (n.X == -1f && n.Y == 0f && n.Z == 0f) { mask |= 2;  minX = -p.Dist; }
            else if (n.X == 0f && n.Y == 1f && n.Z == 0f)  { mask |= 4;  maxY = p.Dist; }
            else if (n.X == 0f && n.Y == -1f && n.Z == 0f) { mask |= 8;  minY = -p.Dist; }
            else if (n.X == 0f && n.Y == 0f && n.Z == 1f)  { mask |= 16; maxZ = p.Dist; }
            else if (n.X == 0f && n.Y == 0f && n.Z == -1f) { mask |= 32; minZ = -p.Dist; }
            else return false;
        }
        if (mask != 63)
            return false;
        if (minX >= maxX - OnEpsilon || minY >= maxY - OnEpsilon || minZ >= maxZ - OnEpsilon)
            return false;

        mins = new Vector3(minX, minY, minZ);
        maxs = new Vector3(maxX, maxY, maxZ);
        return true;
    }

    private static Vector3[][] BuildExactAxialBoxWindingsFromPlanes(ReadOnlySpan<VmapPlane> planes, Vector3 lo, Vector3 hi)
    {
        var windings = new Vector3[6][];
        for (int i = 0; i < 6; i++)
        {
            Vector3 n = planes[i].Normal;
            if (n.X == 1f)
                windings[i] = new[] { new Vector3(hi.X, lo.Y, lo.Z), new Vector3(hi.X, hi.Y, lo.Z), new Vector3(hi.X, hi.Y, hi.Z), new Vector3(hi.X, lo.Y, hi.Z) };
            else if (n.X == -1f)
                windings[i] = new[] { new Vector3(lo.X, hi.Y, lo.Z), new Vector3(lo.X, lo.Y, lo.Z), new Vector3(lo.X, lo.Y, hi.Z), new Vector3(lo.X, hi.Y, hi.Z) };
            else if (n.Y == 1f)
                windings[i] = new[] { new Vector3(hi.X, hi.Y, lo.Z), new Vector3(lo.X, hi.Y, lo.Z), new Vector3(lo.X, hi.Y, hi.Z), new Vector3(hi.X, hi.Y, hi.Z) };
            else if (n.Y == -1f)
                windings[i] = new[] { new Vector3(lo.X, lo.Y, lo.Z), new Vector3(hi.X, lo.Y, lo.Z), new Vector3(hi.X, lo.Y, hi.Z), new Vector3(lo.X, lo.Y, hi.Z) };
            else if (n.Z == 1f)
                windings[i] = new[] { new Vector3(lo.X, lo.Y, hi.Z), new Vector3(hi.X, lo.Y, hi.Z), new Vector3(hi.X, hi.Y, hi.Z), new Vector3(lo.X, hi.Y, hi.Z) };
            else
                windings[i] = new[] { new Vector3(lo.X, hi.Y, lo.Z), new Vector3(hi.X, hi.Y, lo.Z), new Vector3(hi.X, lo.Y, lo.Z), new Vector3(lo.X, lo.Y, lo.Z) };
        }
        return windings;
    }

    [SkipLocalsInit]
    private static Vector3[] ClipFaceFromPlanes(ReadOnlySpan<VmapPlane> planes, int faceIndex)
    {
        const int Room = 96;
        Span<Vector3> points = stackalloc Vector3[Room], next = stackalloc Vector3[Room];
        if (!BaseQuad(planes[faceIndex], points))
            return Array.Empty<Vector3>();

        int count = 4;
        for (int i = 0; i < planes.Length; i++)
        {
            if (i == faceIndex)
                continue;
            VmapPlane clip = planes[i];
            if (count * 2 > points.Length)
            {
                var (wider, spare) = (new Vector3[count * 4], new Vector3[count * 4]);
                points[..count].CopyTo(wider);
                points = wider;
                next = spare;
            }

            int left = Chop(points[..count], new VmapPlane(-clip.Normal, -clip.Dist), next);
            if (left == Unchanged)
                continue;
            if (left < 3)
                return Array.Empty<Vector3>();
            count = left;
            var swap = points;
            points = next;
            next = swap;
        }

        count = RemoveDuplicatePoints(points[..count]);
        return count < 3 ? Array.Empty<Vector3>() : points[..count].ToArray();
    }

    /// <summary>
    /// Return cached immutable face windings for <paramref name="brush"/> when its face-plane hash already
    /// matches, without building windings on a miss. Callers must treat the returned polygons as read-only.
    /// </summary>
    public static bool TryGetCachedBrushWindings(VmapBrush brush, out Vector3[][] windings)
    {
        ArgumentNullException.ThrowIfNull(brush);
        VmapBrush.WindingsCacheEntry? cached = System.Threading.Volatile.Read(ref brush.CachedWindings);
        if (cached is not null && cached.PlaneHash == brush.ComputePlaneHash())
        {
            windings = cached.Windings;
            return true;
        }
        windings = Array.Empty<Vector3[]>();
        return false;
    }

    /// <summary>
    /// Return cached immutable face windings and bounds for <paramref name="brush"/> when its face-plane hash
    /// still matches, or build and publish them atomically onto <see cref="VmapBrush.CachedWindings"/> and
    /// <see cref="VmapBrush.CachedBounds"/>. Callers must treat the returned polygons as read-only.
    /// </summary>
    public static Vector3[][] GetOrBuildBrushWindings(
        VmapBrush brush,
        out bool hasBounds,
        out Vector3 mins,
        out Vector3 maxs)
    {
        ArgumentNullException.ThrowIfNull(brush);
        ulong hash = brush.ComputePlaneHash();
        VmapBrush.WindingsCacheEntry? cached = System.Threading.Volatile.Read(ref brush.CachedWindings);
        if (cached is not null && cached.PlaneHash == hash)
        {
            hasBounds = cached.HasBounds;
            mins = cached.Mins;
            maxs = cached.Maxs;
            return cached.Windings;
        }

        Vector3[][] windings = BuildBrushWindings(brush);
        mins = new Vector3(float.MaxValue);
        maxs = new Vector3(float.MinValue);
        hasBounds = false;
        for (int i = 0; i < windings.Length; i++)
        {
            Vector3[] w = windings[i];
            for (int j = 0; j < w.Length; j++)
            {
                mins = Vector3.Min(mins, w[j]);
                maxs = Vector3.Max(maxs, w[j]);
                hasBounds = true;
            }
        }
        if (!hasBounds)
            mins = maxs = Vector3.Zero;

        System.Threading.Volatile.Write(ref brush.CachedWindings,
            new VmapBrush.WindingsCacheEntry(hash, windings, hasBounds, mins, maxs));
        System.Threading.Volatile.Write(ref brush.CachedBounds,
            new VmapBrush.BoundsCacheEntry(hash, hasBounds, mins, maxs));
        return windings;
    }

    /// <summary>
    /// Fast path for axis-aligned 6-plane box brushes (the overwhelming majority of Q3/Vmap geometry):
    /// produces exact counter-clockwise windings for all 6 faces with zero clipping or scratch lists.
    /// </summary>
    private static bool TryBuildExactAxialBoxWindings(VmapBrush brush, out Vector3[][] windings)
    {
        windings = null!;
        if (!TryGetExactAxialBoxBounds(brush, out Vector3 lo, out Vector3 hi))
            return false;

        windings = new Vector3[6][];
        List<VmapFace> faces = brush.Faces;
        for (int i = 0; i < 6; i++)
        {
            Vector3 n = faces[i].Plane.Normal;
            // Counter-clockwise seen from outside (+normal side), matching BaseWindingForPlane + ChopWinding.
            if (n.X == 1f)
            {
                windings[i] = new[]
                {
                    new Vector3(hi.X, lo.Y, lo.Z),
                    new Vector3(hi.X, hi.Y, lo.Z),
                    new Vector3(hi.X, hi.Y, hi.Z),
                    new Vector3(hi.X, lo.Y, hi.Z),
                };
            }
            else if (n.X == -1f)
            {
                windings[i] = new[]
                {
                    new Vector3(lo.X, hi.Y, lo.Z),
                    new Vector3(lo.X, lo.Y, lo.Z),
                    new Vector3(lo.X, lo.Y, hi.Z),
                    new Vector3(lo.X, hi.Y, hi.Z),
                };
            }
            else if (n.Y == 1f)
            {
                windings[i] = new[]
                {
                    new Vector3(hi.X, hi.Y, lo.Z),
                    new Vector3(lo.X, hi.Y, lo.Z),
                    new Vector3(lo.X, hi.Y, hi.Z),
                    new Vector3(hi.X, hi.Y, hi.Z),
                };
            }
            else if (n.Y == -1f)
            {
                windings[i] = new[]
                {
                    new Vector3(lo.X, lo.Y, lo.Z),
                    new Vector3(hi.X, lo.Y, lo.Z),
                    new Vector3(hi.X, lo.Y, hi.Z),
                    new Vector3(lo.X, lo.Y, hi.Z),
                };
            }
            else if (n.Z == 1f)
            {
                windings[i] = new[]
                {
                    new Vector3(lo.X, lo.Y, hi.Z),
                    new Vector3(hi.X, lo.Y, hi.Z),
                    new Vector3(hi.X, hi.Y, hi.Z),
                    new Vector3(lo.X, hi.Y, hi.Z),
                };
            }
            else // n.Z == -1f
            {
                windings[i] = new[]
                {
                    new Vector3(lo.X, hi.Y, lo.Z),
                    new Vector3(hi.X, hi.Y, lo.Z),
                    new Vector3(hi.X, lo.Y, lo.Z),
                    new Vector3(lo.X, lo.Y, lo.Z),
                };
            }
        }
        return true;
    }

    /// <summary>
    /// The polygon of a single face: the face's own plane quad clipped by every other face's half-space.
    /// Returns an empty array when the face contributes no surface (degenerate or fully clipped).
    /// </summary>
    public static Vector3[] BuildFaceWinding(VmapBrush brush, int faceIndex)
    {
        ArgumentNullException.ThrowIfNull(brush);
        int faceCount = brush.Faces.Count;
        if (faceIndex < 0 || faceIndex >= faceCount)
            return Array.Empty<Vector3>();
        if (brush.Outline is { } kept && kept.Fits(brush))
            return kept.Windings[faceIndex].Length == 0 ? kept.Windings[faceIndex] : (Vector3[])kept.Windings[faceIndex].Clone();
        return ClipFace(brush, faceIndex);
    }

    /// <summary>
    /// What a brush's planes enclose. Reading a map, building its geometry, tracing light and decorating it all ask for the
    /// same outlines, so a brush keeps its own until one of its planes changes. Never handed out: callers get copies.
    /// </summary>
    internal sealed class BrushOutline
    {
        public required VmapPlane[] Planes { get; init; }
        public required Vector3[][] Windings { get; init; }
        public required Vector3[] Points { get; init; }

        public bool Fits(VmapBrush brush)
        {
            var faces = brush.Faces;
            if (faces.Count != Planes.Length)
                return false;
            for (int i = 0; i < Planes.Length; i++)
                if (faces[i].Plane != Planes[i])
                    return false;
            return true;
        }
    }

    private static BrushOutline Outline(VmapBrush brush)
    {
        ArgumentNullException.ThrowIfNull(brush);
        if (brush.Outline is { } kept && kept.Fits(brush))
            return kept;
        int n = brush.Faces.Count;
        var planes = new VmapPlane[n];
        for (int i = 0; i < n; i++)
            planes[i] = brush.Faces[i].Plane;

        if (n == 6 && TryGetExactAxialBoxBounds(brush, out Vector3 lo, out Vector3 hi)
            && TryBuildExactAxialBoxWindings(brush, out Vector3[][] axial))
        {
            Vector3[] axialPts =
            [
                new(lo.X, lo.Y, lo.Z),
                new(hi.X, lo.Y, lo.Z),
                new(hi.X, hi.Y, lo.Z),
                new(lo.X, hi.Y, lo.Z),
                new(lo.X, lo.Y, hi.Z),
                new(hi.X, lo.Y, hi.Z),
                new(hi.X, hi.Y, hi.Z),
                new(lo.X, hi.Y, hi.Z),
            ];
            return brush.Outline = new() { Planes = planes, Windings = axial, Points = axialPts };
        }

        var windings = new Vector3[n][];
        for (int i = 0; i < n; i++)
            windings[i] = ClipFace(brush, i);
        return brush.Outline = new() { Planes = planes, Windings = windings, Points = Corners(windings) };
    }

    [SkipLocalsInit]
    private static Vector3[] ClipFace(VmapBrush brush, int faceIndex)
    {
        const int Room = 96;
        Span<Vector3> points = stackalloc Vector3[Room], next = stackalloc Vector3[Room];
        var faces = CollectionsMarshal.AsSpan(brush.Faces);
        if (!BaseQuad(faces[faceIndex].Plane, points))
            return Array.Empty<Vector3>();

        int count = 4;
        for (int i = 0; i < faces.Length; i++)
        {
            if (i == faceIndex)
                continue;
            VmapPlane clip = faces[i].Plane;

            // A cut adds at most one corner for every two there are.
            if (count * 2 > points.Length)
            {
                var (wider, spare) = (new Vector3[count * 4], new Vector3[count * 4]);
                points[..count].CopyTo(wider);
                points = wider;
                next = spare;
            }

            // Keep the half-space BEHIND the other face's outward normal (the brush interior side). Flipping
            // the plane turns "keep behind" into Chop's "keep in front", which is what it implements.
            int left = Chop(points[..count], new VmapPlane(-clip.Normal, -clip.Dist), next);
            if (left == Unchanged)
                continue;
            if (left < 3)
                return Array.Empty<Vector3>();
            count = left;
            var swap = points;
            points = next;
            next = swap;
        }

        count = RemoveDuplicatePoints(points[..count]);
        return count < 3 ? Array.Empty<Vector3>() : points[..count].ToArray();
    }

    /// <summary>
    /// A large quad lying in <paramref name="plane"/>, counter-clockwise seen from the front (normal side).
    /// Null when the plane's normal is degenerate.
    /// </summary>
    public static List<Vector3>? BaseWindingForPlane(VmapPlane plane)
    {
        Span<Vector3> quad = stackalloc Vector3[4];
        return BaseQuad(plane, quad) ? new List<Vector3>(4) { quad[0], quad[1], quad[2], quad[3] } : null;
    }

    private static bool BaseQuad(VmapPlane plane, Span<Vector3> quad)
    {
        Vector3 n = plane.Normal;
        float len = n.Length();
        if (len < 1e-6f)
            return false;
        n /= len;
        float dist = plane.Dist / len;

        // Pick the axis LEAST aligned with the normal as the seed "up", so the cross products stay well conditioned.
        float ax = MathF.Abs(n.X), ay = MathF.Abs(n.Y), az = MathF.Abs(n.Z);
        Vector3 up = az >= ax && az >= ay
            ? new Vector3(1f, 0f, 0f)
            : new Vector3(0f, 0f, 1f);

        // Gram-Schmidt: remove the normal component, then form the tangent frame.
        up -= n * Vector3.Dot(up, n);
        float upLen = up.Length();
        if (upLen < 1e-6f)
            return false;
        up /= upLen;

        // right = n x up (NOT up x n): this handedness is what makes the quad below run counter-clockwise
        // seen from the +normal side, which is the orientation every consumer of a winding relies on.
        Vector3 right = Vector3.Cross(n, up);
        Vector3 origin = n * dist;

        up *= BaseExtent;
        right *= BaseExtent;

        // Counter-clockwise seen from the +normal side.
        quad[0] = origin - right + up;
        quad[1] = origin + right + up;
        quad[2] = origin + right - up;
        quad[3] = origin - right - up;
        return true;
    }

    /// <summary>
    /// Clip <paramref name="winding"/> to the half-space IN FRONT of <paramref name="plane"/>
    /// (<c>Dot(Normal, p) &gt;= Dist</c>), splitting edges that cross it. Returns null when nothing survives.
    /// Port of q3map2 <c>ChopWindingInPlace</c>.
    /// </summary>
    public static List<Vector3>? ChopWinding(List<Vector3> winding, VmapPlane plane)
    {
        ArgumentNullException.ThrowIfNull(winding);
        Span<Vector3> kept = winding.Count <= 64 ? stackalloc Vector3[winding.Count * 2] : new Vector3[winding.Count * 2];
        int left = Chop(CollectionsMarshal.AsSpan(winding), plane, kept);
        if (left == Unchanged)
            return winding;
        if (left < 3)
            return null;
        var result = new List<Vector3>(left + 4);
        result.AddRange(kept[..left]);
        return result;
    }

    private const int Unchanged = -1;

    /// <summary>Writes what is left of the winding, and returns its number of corners or <see cref="Unchanged"/>.</summary>
    [SkipLocalsInit]
    private static int Chop(ReadOnlySpan<Vector3> winding, VmapPlane plane, Span<Vector3> kept)
    {
        int count = winding.Length;
        if (count == 0)
            return 0;

        Span<float> dists = count < 64 ? stackalloc float[64] : new float[count + 1];
        int front = 0, back = 0;
        for (int i = 0; i < count; i++)
        {
            float d = Vector3.Dot(plane.Normal, winding[i]) - plane.Dist;
            dists[i] = d;
            if (d > OnEpsilon) front++;
            else if (d < -OnEpsilon) back++;
        }
        if (front == 0)
            return 0;         // everything is behind (or on) the plane — fully clipped away
        if (back == 0)
            return Unchanged; // nothing crosses

        // Wrap-around sentinel so the edge loop can read [i+1] without a modulo.
        dists[count] = dists[0];
        static int Side(float d) => d > OnEpsilon ? 1 : d < -OnEpsilon ? -1 : 0;
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            Vector3 p1 = winding[i];
            int side = Side(dists[i]);

            // On the plane: keep it once and never split this edge.
            if (side >= 0)
                kept[written++] = p1;
            if (side == 0)
                continue;

            int after = Side(dists[i + 1]);
            if (after == 0 || after == side)
                continue;

            // The edge crosses the plane — emit the intersection point.
            Vector3 p2 = winding[i + 1 == count ? 0 : i + 1];
            float denom = dists[i] - dists[i + 1];
            if (MathF.Abs(denom) < 1e-12f)
                continue;
            float frac = dists[i] / denom;
            kept[written++] = SnapNearAxis(p1 + (p2 - p1) * frac, plane);
        }

        return written;
    }

    /// <summary>
    /// Pull an intersection point exactly onto the clip plane when the plane is axis-aligned. Q3 brushes are
    /// overwhelmingly axis-aligned, and this removes the float drift that would otherwise leave hairline
    /// cracks between neighbouring brushes (q3map2 does the same in <c>ChopWindingInPlace</c>).
    /// </summary>
    private static Vector3 SnapNearAxis(Vector3 p, VmapPlane plane)
    {
        for (int axis = 0; axis < 3; axis++)
        {
            float nAxis = axis == 0 ? plane.Normal.X : axis == 1 ? plane.Normal.Y : plane.Normal.Z;
            if (MathF.Abs(nAxis - 1f) < 1e-6f)
            {
                if (axis == 0) p.X = plane.Dist; else if (axis == 1) p.Y = plane.Dist; else p.Z = plane.Dist;
                return p;
            }
            if (MathF.Abs(nAxis + 1f) < 1e-6f)
            {
                if (axis == 0) p.X = -plane.Dist; else if (axis == 1) p.Y = -plane.Dist; else p.Z = -plane.Dist;
                return p;
            }
        }
        return p;
    }

    /// <summary>Drop consecutive (and wrap-around) vertices closer together than <see cref="WeldEpsilon"/>.</summary>
    private static int RemoveDuplicatePoints(Span<Vector3> w)
    {
        int count = w.Length;
        for (int i = 0; i < count; i++)
        {
            int j = (i + 1) % count;
            if ((w[i] - w[j]).LengthSquared() < WeldEpsilon * WeldEpsilon)
            {
                w[(j + 1)..count].CopyTo(w[j..]);
                count--;
                i--;
                if (count < 3)
                    return count;
            }
        }
        return count;
    }

    /// <summary>
    /// Corner points of the whole brush (the union of its face windings, deduplicated) — what the collision
    /// builder needs for SAT projection, and what an editor vertex-drag manipulates.
    /// </summary>
    public static Vector3[] BrushPoints(VmapBrush brush) => (Vector3[])Outline(brush).Points.Clone();

    private static Vector3[] Corners(Vector3[][] windings)
    {
        var pts = new List<Vector3>(32);
        const float epsSq = WeldEpsilon * WeldEpsilon;
        for (int wi = 0; wi < windings.Length; wi++)
        {
            Vector3[] w = windings[wi];
            for (int pi = 0; pi < w.Length; pi++)
            {
                Vector3 p = w[pi];
                bool dup = false;
                for (int q = 0; q < pts.Count; q++)
                {
                    if ((pts[q] - p).LengthSquared() < epsSq)
                    {
                        dup = true;
                        break;
                    }
                }
                if (!dup)
                    pts.Add(p);
            }
        }
        return pts.ToArray();
    }

    /// <summary>
    /// Axis-aligned bounds of the brush, derived from its windings. Returns false for a brush that bounds no
    /// volume (fewer than 4 faces, or an open/degenerate plane set).
    /// </summary>
    public static bool TryGetBounds(VmapBrush brush, out Vector3 mins, out Vector3 maxs)
    {
        ulong planeHash = brush.ComputePlaneHash();
        VmapBrush.BoundsCacheEntry? cached = Volatile.Read(ref brush.CachedBounds);
        if (cached is not null && cached.PlaneHash == planeHash)
        {
            mins = cached.Mins;
            maxs = cached.Maxs;
            return cached.Ok;
        }

        if (TryGetExactAxialBoxBounds(brush, out mins, out maxs))
        {
            Volatile.Write(ref brush.CachedBounds, new VmapBrush.BoundsCacheEntry(planeHash, true, mins, maxs));
            return true;
        }

        mins = maxs = Vector3.Zero;
        Vector3[] pts = Outline(brush).Points;
        if (pts.Length < 4)
        {
            Volatile.Write(ref brush.CachedBounds, new VmapBrush.BoundsCacheEntry(planeHash, false, Vector3.Zero, Vector3.Zero));
            return false;
        }
        mins = maxs = pts[0];
        for (int i = 1; i < pts.Length; i++)
        {
            mins = Vector3.Min(mins, pts[i]);
            maxs = Vector3.Max(maxs, pts[i]);
        }
        Volatile.Write(ref brush.CachedBounds, new VmapBrush.BoundsCacheEntry(planeHash, true, mins, maxs));
        return true;
    }

    /// <summary>
    /// Exact zero-allocation bounds for an axis-aligned 6-plane box whose normals are exact unit axes.
    /// Produces bit-identical bounds to <see cref="BrushPoints"/> without plane-triple intersection.
    /// </summary>
    private static bool TryGetExactAxialBoxBounds(VmapBrush brush, out Vector3 mins, out Vector3 maxs)
    {
        mins = maxs = Vector3.Zero;
        List<VmapFace> faces = brush.Faces;
        if (faces.Count != 6)
            return false;

        int mask = 0;
        float minX = 0f, maxX = 0f, minY = 0f, maxY = 0f, minZ = 0f, maxZ = 0f;
        for (int i = 0; i < 6; i++)
        {
            VmapPlane p = faces[i].Plane;
            Vector3 n = p.Normal;
            if (n.X == 1f && n.Y == 0f && n.Z == 0f)       { mask |= 1;  maxX = p.Dist; }
            else if (n.X == -1f && n.Y == 0f && n.Z == 0f) { mask |= 2;  minX = -p.Dist; }
            else if (n.X == 0f && n.Y == 1f && n.Z == 0f)  { mask |= 4;  maxY = p.Dist; }
            else if (n.X == 0f && n.Y == -1f && n.Z == 0f) { mask |= 8;  minY = -p.Dist; }
            else if (n.X == 0f && n.Y == 0f && n.Z == 1f)  { mask |= 16; maxZ = p.Dist; }
            else if (n.X == 0f && n.Y == 0f && n.Z == -1f) { mask |= 32; minZ = -p.Dist; }
            else return false;
        }
        if (mask != 63)
            return false;
        if (minX >= maxX - OnEpsilon || minY >= maxY - OnEpsilon || minZ >= maxZ - OnEpsilon)
            return false;

        mins = new Vector3(minX, minY, minZ);
        maxs = new Vector3(maxX, maxY, maxZ);
        return true;
    }

    /// <summary>
    /// Volume enclosed by the plane set, in cubic world units; zero for anything that does not bound one.
    ///
    /// A tetrahedron fan from one vertex over every face polygon — the divergence-theorem sum, exact for a
    /// convex solid. It exists because it is the decisive test that a CSG merge invented no volume: the union
    /// of two convex solids is contained in the brush built from their outer planes, so the only way that
    /// brush can be wrong is by being BIGGER — which is precisely what a non-convex union (an L, a cross, a
    /// gap between them) looks like.
    /// </summary>
    public static float Volume(VmapBrush brush)
    {
        ArgumentNullException.ThrowIfNull(brush);

        Vector3[][] windings = Outline(brush).Windings;
        Vector3 apex = Vector3.Zero;
        bool haveApex = false;
        foreach (Vector3[] w in windings)
        {
            if (w.Length < 3)
                continue;
            apex = w[0];
            haveApex = true;
            break;
        }
        if (!haveApex)
            return 0f;

        double sum = 0.0;
        int contributing = 0;
        foreach (Vector3[] w in windings)
        {
            if (w.Length < 3)
                continue;
            contributing++;
            for (int i = 1; i + 1 < w.Length; i++)
            {
                Vector3 a = w[0] - apex, b = w[i] - apex, c = w[i + 1] - apex;
                sum += Vector3.Dot(a, Vector3.Cross(b, c));
            }
        }
        return contributing < 4 ? 0f : (float)(Math.Abs(sum) / 6.0);
    }

    /// <summary>
    /// Largest legal absolute world coordinate. A vertex beyond this can only be a surviving remnant of the
    /// huge base quad, which means the plane set never closed on that side.
    /// </summary>
    public const float MaxWorldCoord = 65536f;

    /// <summary>
    /// True when the plane set bounds a closed, non-degenerate convex volume — the validity test an editor
    /// geometry op must pass before it is allowed to commit (design doc §11.4, "the hard part: convexity").
    ///
    /// Two distinct failures have to be caught: too few contributing faces (degenerate/flat), and an OPEN
    /// plane set — half-spaces that never close, e.g. two planes both facing the same way. An open set still
    /// yields finite-looking polygons (the base quad gets clipped by the other planes), so counting faces
    /// alone is not enough; the giveaway is a vertex out at base-quad scale.
    /// </summary>
    public static bool IsClosedConvex(VmapBrush brush)
    {
        ArgumentNullException.ThrowIfNull(brush);
        if (brush.Faces.Count < 4)
            return false;

        Vector3[][] windings = Outline(brush).Windings;
        int contributing = 0;
        foreach (Vector3[] w in windings)
        {
            if (w.Length < 3)
                continue;
            contributing++;

            foreach (Vector3 p in w)
            {
                if (MathF.Abs(p.X) > MaxWorldCoord || MathF.Abs(p.Y) > MaxWorldCoord || MathF.Abs(p.Z) > MaxWorldCoord)
                    return false; // unbounded in at least one direction
            }
        }

        // Every face of a closed convex solid that is not a redundant bevel contributes a polygon, and a
        // volume needs at least 4 of them (a tetrahedron).
        return contributing >= 4;
    }
}
