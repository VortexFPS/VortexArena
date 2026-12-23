using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Formats.Lighting;

/// <summary>Static, two-sided triangle rays in Quake units. Median BVH built once per bake.
/// Payload identifies a material or a compiled lightmap triangle, independent of sort order.</summary>
public sealed class LightTrace
{
    public readonly record struct Triangle(Vector3 A, Vector3 B, Vector3 C, int Payload = 0);
    public readonly record struct Hit(float Distance, Vector3 Normal, int Payload, float U, float V);
    private readonly record struct Node(Vector3 Min, Vector3 Max, int Start, int Count, int Right, int Axis);
    private readonly Triangle[] _triangles;
    private readonly List<Node> _nodes = new();

    public LightTrace(IEnumerable<Triangle> triangles)
    {
        _triangles = triangles.ToArray();
        if (_triangles.Length > 0) Build(0, _triangles.Length);
        // The built tree owns this copy. Store edge vectors after the bounds
        // and centroid sort, saving two subtractions per ray/triangle test.
        for (int i = 0; i < _triangles.Length; i++)
        {
            var t = _triangles[i];
            _triangles[i] = new(t.A, t.B - t.A, t.C - t.A, t.Payload);
        }
    }

    public const int PatchSteps = 6;

    public static IEnumerable<Triangle> World(VmapDocument doc)
    {
        var surfaces = VmapGeometryBuilder.BuildSurfaces(doc, new VmapSurfaceOptions { PatchSubdivisions = PatchSteps }, trace: true);
        foreach (var s in surfaces.Concat(doc.Blocks.Chunks.Keys.SelectMany(
            c => VmapBlockMesher.MeshChunk(doc.Blocks, c).Surfaces)))
        {
            for (int i = 0; i < s.Indices.Count; i += 3)
                yield return new(s.Positions[s.Indices[i]], s.Positions[s.Indices[i + 1]], s.Positions[s.Indices[i + 2]]);
        }
    }

    private int Build(int start, int count)
    {
        int index = _nodes.Count;
        _nodes.Add(default);
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        for (int i = start; i < start + count; i++)
        {
            ref readonly var t = ref _triangles[i];
            min = Vector3.Min(min, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
            max = Vector3.Max(max, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
        }
        int right = 0, axis = 0;
        if (count > 8)
        {
            var size = max - min;
            axis = size.Z >= Math.Max(size.X, size.Y) ? 2 : size.X >= size.Y ? 0 : 1;
            Array.Sort(_triangles, start, count, Comparers[axis]);
            Build(start, count / 2);
            right = Build(start + count / 2, count - count / 2);
        }
        _nodes[index] = new(min - new Vector3(.001f), max + new Vector3(.001f), start, count, right, axis);
        return index;
    }

    private static readonly IComparer<Triangle>[] Comparers = Enumerable.Range(0, 3).Select(axis =>
        Comparer<Triangle>.Create((a, b) => (a.A[axis] + a.B[axis] + a.C[axis])
            .CompareTo(b.A[axis] + b.B[axis] + b.C[axis]))).ToArray();

    public bool Blocked(Vector3 origin, Vector3 direction, float distance)
        => Trace(origin, direction, distance, out _, any: true);

    // Opposite pairs at increasing radii keep the centroid fixed for 4 and 8 taps.
    private static readonly Vector2[] Disk =
    [
        new(.39f, .16f), new(-.39f, -.16f), new(-.33f, .80f), new(.33f, -.80f),
        new(.25f, .60f), new(-.25f, -.60f), new(.88f, -.37f), new(-.88f, .37f),
    ];

    /// <summary>Trace segments to a disk facing the receiver. Partial visibility
    /// naturally widens with receiver to blocker separation. Direction is unit length.</summary>
    public float DiskVisibility(Vector3 origin, Vector3 direction, float distance, float radius, int samples)
    {
        if (samples <= 1 || radius <= 0)
            return Blocked(origin, direction, distance - .01f) ? 0 : 1;
        var u = Vector3.Normalize(Vector3.Cross(direction, Math.Abs(direction.Z) < .9f ? Vector3.UnitZ : Vector3.UnitY));
        var v = Vector3.Cross(direction, u);
        int count = samples <= 4 ? 4 : 8;
        int visible = 0;
        for (int i = 0; i < count; i++)
        {
            var delta = direction * distance + (u * Disk[i].X + v * Disk[i].Y) * radius;
            float length = delta.Length();
            if (!Blocked(origin, delta / length, length - .01f)) visible++;
        }
        return (float)visible / count;
    }

    /// <summary>Direction must be unit length. U and V are barycentric weights for B and C.</summary>
    public bool Trace(Vector3 origin, Vector3 direction, float distance, out Hit hit, bool any = false)
    {
        hit = default;
        if (_nodes.Count == 0 || distance <= .001f) return false;
        static float Inverse(float x) => Math.Abs(x) < 1e-12f ? MathF.CopySign(1e12f, x) : 1 / x;
        Vector3 inv = new(Inverse(direction.X), Inverse(direction.Y), Inverse(direction.Z));
        Span<int> stack = stackalloc int[40]; // halving at each split, depth < 32
        int top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            int index = stack[--top];
            Node node = _nodes[index];
            var a = (node.Min - origin) * inv;
            var b = (node.Max - origin) * inv;
            var lo = Vector3.Min(a, b);
            var hi = Vector3.Max(a, b);
            if (Math.Max(Math.Max(lo.X, lo.Y), Math.Max(lo.Z, 0)) >
                Math.Min(Math.Min(hi.X, hi.Y), Math.Min(hi.Z, distance))) continue;
            if (node.Right != 0)
            {
                // Visit the near side of the split first. A close blocker
                // shortens the remaining traversal or terminates a shadow ray.
                bool forward = direction[node.Axis] >= 0;
                stack[top++] = forward ? node.Right : index + 1;
                stack[top++] = forward ? index + 1 : node.Right;
                continue;
            }
            for (int i = node.Start; i < node.Start + node.Count; i++)
            {
                ref readonly var t = ref _triangles[i];
                var e1 = t.B;
                var e2 = t.C;
                var p = Vector3.Cross(direction, e2);
                float det = Vector3.Dot(e1, p);
                if (Math.Abs(det) < 1e-8f) continue;
                var delta = origin - t.A;
                float u = Vector3.Dot(delta, p) / det;
                if (u < -1e-5f || u > 1.00001f) continue;
                var q = Vector3.Cross(delta, e1);
                float v = Vector3.Dot(direction, q) / det;
                if (v < -1e-5f || u + v > 1.00001f) continue;
                float d = Vector3.Dot(e2, q) / det;
                if (!(d > .001f && d < distance)) continue;
                if (any) return true;
                var normal = Vector3.Normalize(Vector3.Cross(e1, e2));
                hit = new(d, det > 0 ? normal : -normal, t.Payload, u, v);
                distance = d;
            }
        }
        return hit.Distance > 0;
    }
}
