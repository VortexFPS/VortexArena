using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Formats.Lighting;

/// <summary>Static, two-sided triangle rays in Quake units. The tree is built once per bake. Each node holds up to eight
/// boxes and each leaf up to eight triangles, so one instruction tests eight of them. The order of the tree, and with it every
/// result, depends only on the triangles given.
/// Payload identifies a material or a compiled lightmap triangle, independent of sort order.</summary>
public sealed class LightTrace
{
    public readonly record struct Triangle(Vector3 A, Vector3 B, Vector3 C, int Payload = 0);
    public readonly record struct Hit(float Distance, Vector3 Normal, int Payload, float U, float V);

    private const int Wide = 8, BoxStride = 6 * Wide, LeafStride = 9 * Wide, Bins = 16;
    private float[] _boxes = [];     // per node: min x, y, z then max x, y, z of eight children
    private int[] _children = [];    // per node: a node, or ~leaf. An empty slot has a box that no ray meets.
    private float[] _leaves = [];    // per leaf: A, B - A and C - A of eight triangles. Unused ones have no area.
    private int[] _payloads = [];

    private sealed class Branch
    {
        public Vector3 Min, Max;
        public int Start, Count;
        public Branch[]? Children;
        public float Cost => Half(Max - Min) * Count;
        public static float Half(Vector3 size) => size.X * size.Y + size.Y * size.Z + size.Z * size.X;
    }

    public LightTrace(IEnumerable<Triangle> source)
    {
        var triangles = source.ToArray();
        if (triangles.Length == 0) return;
        var order = new int[triangles.Length];
        var min = new Vector3[triangles.Length];
        var max = new Vector3[triangles.Length];
        for (int i = 0; i < triangles.Length; i++)
        {
            ref readonly var t = ref triangles[i];
            order[i] = i;
            min[i] = Vector3.Min(t.A, Vector3.Min(t.B, t.C));
            max[i] = Vector3.Max(t.A, Vector3.Max(t.B, t.C));
        }
        var root = Bound(0, triangles.Length);
        Divide(root);

        int nodes = 0, leaves = 0;
        Count(root);
        _boxes = new float[Math.Max(1, nodes) * BoxStride];
        _children = new int[Math.Max(1, nodes) * Wide];
        _leaves = new float[leaves * LeafStride];
        _payloads = new int[leaves * Wide];
        nodes = leaves = 0;
        if (root.Children is null) WriteNode([root]);
        else WriteNode(root.Children);

        Branch Bound(int start, int count)
        {
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            for (int i = start; i < start + count; i++)
            {
                lo = Vector3.Min(lo, min[order[i]]);
                hi = Vector3.Max(hi, max[order[i]]);
            }
            return new() { Min = lo, Max = hi, Start = start, Count = count };
        }

        void Divide(Branch branch)
        {
            if (branch.Count <= Wide) return;
            var parts = new List<Branch>(Wide) { branch };
            while (parts.Count < Wide)
            {
                int widest = -1;
                for (int i = 0; i < parts.Count; i++)
                    if (parts[i].Count > Wide && (widest < 0 || parts[i].Cost > parts[widest].Cost)) widest = i;
                if (widest < 0) break;
                var part = parts[widest];
                int left = Split(part);
                parts[widest] = Bound(part.Start, left);
                parts.Insert(widest + 1, Bound(part.Start + left, part.Count - left));
            }
            branch.Children = parts.ToArray();
            if (branch.Count > 4096) Parallel.ForEach(branch.Children, Divide);
            else foreach (var child in branch.Children) Divide(child);
        }

        // Surface area heuristic over equal slices of the centres. Moves the near side to the front and returns its size.
        int Split(Branch part)
        {
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            int end = part.Start + part.Count;
            for (int i = part.Start; i < end; i++)
            {
                var centre = min[order[i]] + max[order[i]];
                lo = Vector3.Min(lo, centre);
                hi = Vector3.Max(hi, centre);
            }
            float best = float.MaxValue;
            int axis = -1, slice = 0;
            Span<int> counts = stackalloc int[Bins];
            Span<Vector3> mins = stackalloc Vector3[Bins], maxs = stackalloc Vector3[Bins];
            Span<float> after = stackalloc float[Bins];
            for (int a = 0; a < 3; a++)
            {
                float size = hi[a] - lo[a];
                if (!(size > 1e-4f)) continue;
                float scale = Bins * .9999f / size;
                counts.Clear();
                mins.Fill(new(float.MaxValue));
                maxs.Fill(new(float.MinValue));
                for (int i = part.Start; i < end; i++)
                {
                    int t = order[i], bin = (int)((min[t][a] + max[t][a] - lo[a]) * scale);
                    counts[bin]++;
                    mins[bin] = Vector3.Min(mins[bin], min[t]);
                    maxs[bin] = Vector3.Max(maxs[bin], max[t]);
                }
                Vector3 from = new(float.MaxValue), to = new(float.MinValue);
                int count = 0;
                for (int k = Bins - 1; k > 0; k--)
                {
                    count += counts[k];
                    from = Vector3.Min(from, mins[k]);
                    to = Vector3.Max(to, maxs[k]);
                    after[k] = count == 0 ? float.MaxValue : Branch.Half(to - from) * ((count + Wide - 1) / Wide);
                }
                from = new(float.MaxValue);
                to = new(float.MinValue);
                count = 0;
                for (int k = 0; k < Bins - 1; k++)
                {
                    count += counts[k];
                    from = Vector3.Min(from, mins[k]);
                    to = Vector3.Max(to, maxs[k]);
                    if (count == 0 || count == part.Count) continue;
                    float cost = Branch.Half(to - from) * ((count + Wide - 1) / Wide) + after[k + 1];
                    if (cost < best) (best, axis, slice) = (cost, a, k);
                }
            }
            if (axis < 0) return part.Count / 2;
            float unit = Bins * .9999f / (hi[axis] - lo[axis]);
            int near = part.Start, far = end - 1;
            while (near <= far)
            {
                int t = order[near];
                if ((int)((min[t][axis] + max[t][axis] - lo[axis]) * unit) <= slice) near++;
                else (order[near], order[far]) = (order[far--], t);
            }
            return near - part.Start;
        }

        void Count(Branch branch)
        {
            if (branch.Children is null) { leaves++; if (nodes == 0) nodes = 1; return; }
            nodes++;
            foreach (var child in branch.Children) Count(child);
        }

        int WriteNode(Branch[] children)
        {
            int index = nodes++, box = index * BoxStride;
            for (int k = 0; k < Wide; k++)
            {
                bool used = k < children.Length;
                var lo = used ? children[k].Min - new Vector3(.001f) : new(float.PositiveInfinity);
                var hi = used ? children[k].Max + new Vector3(.001f) : new(float.NegativeInfinity);
                for (int a = 0; a < 3; a++)
                {
                    _boxes[box + a * Wide + k] = lo[a];
                    _boxes[box + (a + 3) * Wide + k] = hi[a];
                }
            }
            for (int k = 0; k < children.Length; k++)
                _children[index * Wide + k] = children[k].Children is { } inner ? WriteNode(inner) : ~WriteLeaf(children[k]);
            return index;
        }

        int WriteLeaf(Branch branch)
        {
            int index = leaves++, to = index * LeafStride;
            for (int k = 0; k < branch.Count; k++)
            {
                var t = triangles[order[branch.Start + k]];
                var (e1, e2) = (t.B - t.A, t.C - t.A);
                for (int a = 0; a < 3; a++)
                {
                    _leaves[to + a * Wide + k] = t.A[a];
                    _leaves[to + (a + 3) * Wide + k] = e1[a];
                    _leaves[to + (a + 6) * Wide + k] = e2[a];
                }
                _payloads[index * Wide + k] = t.Payload;
            }
            return index;
        }
    }

    public const int PatchSteps = 6;

    /// <summary>Everything that casts a baked shadow. Doors and lifts cast none: their shadow would stay behind.</summary>
    public static IEnumerable<Triangle> World(VmapDocument doc)
    {
        var moving = VmapSubmodels.Moving(doc);
        var options = new VmapSurfaceOptions
        {
            PatchSubdivisions = PatchSteps,
            HiddenSubmodels = moving.Submodels,
            HiddenPatches = moving.Patches,
        };
        var surfaces = VmapGeometryBuilder.BuildSurfaces(doc, options, trace: true);
        foreach (var s in surfaces.Concat(doc.Blocks.Chunks.Keys.SelectMany(
            c => VmapBlockMesher.MeshChunk(doc.Blocks, c).Surfaces)))
        {
            for (int i = 0; i < s.Indices.Count; i += 3)
            {
                if (moving.Brushes.Count > 0 && s.Sources.Count > 0 && moving.Brushes.Contains(s.SourceOf(s.Indices[i]).Item1)) continue;
                yield return new(s.Positions[s.Indices[i]], s.Positions[s.Indices[i + 1]], s.Positions[s.Indices[i + 2]]);
            }
        }
    }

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
    [SkipLocalsInit]
    public bool Trace(Vector3 origin, Vector3 direction, float distance, out Hit hit, bool any = false)
    {
        hit = default;
        if (_children.Length == 0 || distance <= .001f) return false;
        static float Inverse(float x) => Math.Abs(x) < 1e-12f ? MathF.CopySign(1e12f, x) : 1 / x;
        Vector256<float> ox = Vector256.Create(origin.X), oy = Vector256.Create(origin.Y), oz = Vector256.Create(origin.Z);
        Vector256<float> dx = Vector256.Create(direction.X), dy = Vector256.Create(direction.Y), dz = Vector256.Create(direction.Z);
        Vector256<float> ix = Vector256.Create(Inverse(direction.X)), iy = Vector256.Create(Inverse(direction.Y)), iz = Vector256.Create(Inverse(direction.Z));
        // The side of a box a ray enters by is the same for every box.
        int nearX = direction.X < 0 ? 3 * Wide : 0, nearY = direction.Y < 0 ? 4 * Wide : Wide, nearZ = direction.Z < 0 ? 5 * Wide : 2 * Wide;
        int farX = 3 * Wide - nearX, farY = 5 * Wide - nearY, farZ = 7 * Wide - nearZ;
        ref float boxes = ref MemoryMarshal.GetArrayDataReference(_boxes);
        ref float leaves = ref MemoryMarshal.GetArrayDataReference(_leaves);
        ref int children = ref MemoryMarshal.GetArrayDataReference(_children);
        Vector256<float> limit = Vector256.Create(distance), low = Vector256.Create(-1e-5f), high = Vector256.Create(1.00001f),
            flat = Vector256.Create(1e-8f), start = Vector256.Create(.001f);

        Span<float> reached = stackalloc float[Wide];
        Span<(int Node, float From)> stack = stackalloc (int, float)[Depth * (Wide - 1) + 1];
        int top = 0;
        stack[top++] = (0, 0);
        while (top > 0)
        {
            var (node, from) = stack[--top];
            if (from > distance) continue;
            if (node >= 0)
            {
                ref float box = ref Unsafe.Add(ref boxes, node * BoxStride);
                var enter = Vector256.Max(Vector256.Max(
                    (Vector256.LoadUnsafe(ref box, (nuint)nearX) - ox) * ix,
                    (Vector256.LoadUnsafe(ref box, (nuint)nearY) - oy) * iy), Vector256.Max(
                    (Vector256.LoadUnsafe(ref box, (nuint)nearZ) - oz) * iz, Vector256<float>.Zero));
                var leave = Vector256.Min(Vector256.Min(
                    (Vector256.LoadUnsafe(ref box, (nuint)farX) - ox) * ix,
                    (Vector256.LoadUnsafe(ref box, (nuint)farY) - oy) * iy), Vector256.Min(
                    (Vector256.LoadUnsafe(ref box, (nuint)farZ) - oz) * iz, limit));
                uint met = Vector256.LessThanOrEqual(enter, leave).ExtractMostSignificantBits();
                if (met == 0) continue;
                enter.StoreUnsafe(ref MemoryMarshal.GetReference(reached));
                int bottom = top;
                for (; met != 0; met &= met - 1)
                {
                    int k = BitOperations.TrailingZeroCount(met);
                    var entry = (Unsafe.Add(ref children, node * Wide + k), reached[k]);
                    // The nearest goes on top. A close blocker shortens the rest of the way, or ends a shadow ray.
                    int at = top++;
                    for (; at > bottom && stack[at - 1].From < entry.Item2; at--) stack[at] = stack[at - 1];
                    stack[at] = entry;
                }
                continue;
            }

            int leaf = ~node;
            ref float t = ref Unsafe.Add(ref leaves, leaf * LeafStride);
            Vector256<float> e1x = Vector256.LoadUnsafe(ref t, 3 * Wide), e1y = Vector256.LoadUnsafe(ref t, 4 * Wide), e1z = Vector256.LoadUnsafe(ref t, 5 * Wide);
            Vector256<float> e2x = Vector256.LoadUnsafe(ref t, 6 * Wide), e2y = Vector256.LoadUnsafe(ref t, 7 * Wide), e2z = Vector256.LoadUnsafe(ref t, 8 * Wide);
            Vector256<float> px = dy * e2z - dz * e2y, py = dz * e2x - dx * e2z, pz = dx * e2y - dy * e2x;
            var det = e1x * px + e1y * py + e1z * pz;
            var one = Vector256<float>.One / det;
            Vector256<float> tx = ox - Vector256.LoadUnsafe(ref t), ty = oy - Vector256.LoadUnsafe(ref t, Wide), tz = oz - Vector256.LoadUnsafe(ref t, 2 * Wide);
            var u = (tx * px + ty * py + tz * pz) * one;
            Vector256<float> qx = ty * e1z - tz * e1y, qy = tz * e1x - tx * e1z, qz = tx * e1y - ty * e1x;
            var v = (dx * qx + dy * qy + dz * qz) * one;
            var d = (e2x * qx + e2y * qy + e2z * qz) * one;
            uint hits = (Vector256.GreaterThanOrEqual(Vector256.Abs(det), flat)
                & Vector256.GreaterThanOrEqual(u, low) & Vector256.GreaterThanOrEqual(v, low)
                & Vector256.LessThanOrEqual(u + v, high)
                & Vector256.GreaterThan(d, start) & Vector256.LessThan(d, limit)).ExtractMostSignificantBits();
            if (hits == 0) continue;
            if (any) return true;
            for (; hits != 0; hits &= hits - 1)
            {
                int k = BitOperations.TrailingZeroCount(hits);
                if (d[k] >= distance) continue;
                distance = d[k];
                var normal = Vector3.Normalize(Vector3.Cross(new(e1x[k], e1y[k], e1z[k]), new(e2x[k], e2y[k], e2z[k])));
                hit = new(distance, det[k] > 0 ? normal : -normal, _payloads[leaf * Wide + k], u[k], v[k]);
            }
            limit = Vector256.Create(distance);
        }
        return hit.Distance > 0;
    }

    // Each level of the tree leaves at most seven branches waiting. A split always takes something off both sides, so a
    // tree this deep would need far more triangles than fit in memory.
    private const int Depth = 24;
}
