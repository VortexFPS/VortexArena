using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VortexArena.Engine.Collision;

/// <summary>
/// Data-oriented flat layout of a <see cref="CollisionBih"/> + its <see cref="Brush"/> SAT planes for
/// zero-pointer-chase, SIMD-accelerated axis-aligned box sweeps and stationary start-solid probes.
///
/// <para>Preserves exact DarkPlaces BIH traversal order, leaf-culling predicates, and IEEE-754 floating-point
/// operation order (no FMA contraction in SAT plane dot products) while eliminating per-leaf pointer chases
/// and evaluating 8 SAT planes per AVX iteration.</para>
/// </summary>
internal sealed class PackedBih
{
    private const int StackSize = 1024;
    private const int Unordered = 3;
    private const int UnclippedFlag = int.MinValue;
    private const byte FlagLeafUnpadded = 1;

    private struct PackedNode
    {
        public Vector128<float> Mins;
        public Vector128<float> Maxs;
        public int Type;
        public int FrontOrFirst;
        public int BackOrCount;
        public float FrontMin;
        public float BackMax;
    }

    private struct PackedLeaf
    {
        public Vector128<float> BrushMins;
        public Vector128<float> BrushMaxs;
        public int Contents;
        public int ChunkStart;
        public int PlaneCount;
        public int MetaStart;
        public byte Flags;
    }

    private struct PackedSatChunk
    {
        public Vector256<float> NX;
        public Vector256<float> NY;
        public Vector256<float> NZ;
        public Vector256<float> Dist;
    }

    private readonly struct PlaneMeta
    {
        public readonly int SurfaceFlags;
        public readonly string? Texture;

        public PlaneMeta(int surfaceFlags, string? texture)
        {
            SurfaceFlags = surfaceFlags;
            Texture = texture;
        }
    }

    private readonly PackedNode[] _nodes;
    private readonly PackedLeaf[] _leaves;
    private readonly PackedSatChunk[] _chunks;
    private readonly PlaneMeta[] _metas;

    private PackedBih(PackedNode[] nodes, PackedLeaf[] leaves, PackedSatChunk[] chunks, PlaneMeta[] metas)
    {
        _nodes = nodes;
        _leaves = leaves;
        _chunks = chunks;
        _metas = metas;
    }

    public static PackedBih Build(CollisionBih bih, Brush[] brushes)
    {
        ReadOnlySpan<CollisionBih.Node> rawNodes = bih.RawNodes;
        ReadOnlySpan<int> rawChildren = bih.RawChildren;
        ReadOnlySpan<Vector3> rawLeafMins = bih.RawLeafMins;
        ReadOnlySpan<Vector3> rawLeafMaxs = bih.RawLeafMaxs;

        int nodeCount = rawNodes.Length;
        var nodes = new PackedNode[nodeCount];
        for (int i = 0; i < nodeCount; i++)
        {
            ref readonly CollisionBih.Node src = ref rawNodes[i];
            bool isUnord = src.Type == Unordered;
            nodes[i] = new PackedNode
            {
                Mins = ToVec128(src.Mins),
                Maxs = ToVec128(src.Maxs),
                Type = src.Type,
                FrontOrFirst = isUnord ? src.FirstChild : src.Front,
                BackOrCount = isUnord ? src.ChildCount : src.Back,
                FrontMin = src.FrontMin,
                BackMax = src.BackMax,
            };
        }

        int childCount = rawChildren.Length;
        var leaves = new PackedLeaf[childCount];
        var chunkList = new List<PackedSatChunk>(childCount);
        var metaList = new List<PlaneMeta>(childCount * 7);
        var planeScratch = new List<Brush.AabbSatPlane>(32);

        Span<float> nxBuf = stackalloc float[8];
        Span<float> nyBuf = stackalloc float[8];
        Span<float> nzBuf = stackalloc float[8];
        Span<float> dBuf = stackalloc float[8];

        for (int ci = 0; ci < childCount; ci++)
        {
            int brushIdx = rawChildren[ci];
            Brush b = brushes[brushIdx];
            bool unpadded = rawLeafMins[brushIdx] == b.Mins && rawLeafMaxs[brushIdx] == b.Maxs;

            int chunkStart = chunkList.Count;
            int metaStart = metaList.Count;
            int planeCount = 0;

            if (b.Points.Length > 0)
            {
                planeScratch.Clear();
                b.AppendAabbSatPlanes(planeScratch);
                planeCount = planeScratch.Count;

                for (int p = 0; p < planeCount; p++)
                {
                    Brush.AabbSatPlane sp = planeScratch[p];
                    metaList.Add(new PlaneMeta(sp.SurfaceFlags, sp.Texture));
                }

                for (int p = 0; p < planeCount; p += 8)
                {
                    int rem = Math.Min(8, planeCount - p);
                    for (int k = 0; k < rem; k++)
                    {
                        Brush.AabbSatPlane sp = planeScratch[p + k];
                        nxBuf[k] = sp.NX;
                        nyBuf[k] = sp.NY;
                        nzBuf[k] = sp.NZ;
                        dBuf[k] = sp.Dist;
                    }
                    // Repeat the last valid plane in padded lanes so SIMD separating-axis tests never
                    // introduce a spurious separating plane while inactive lanes stay masked out.
                    Brush.AabbSatPlane pad = planeScratch[p + rem - 1];
                    for (int k = rem; k < 8; k++)
                    {
                        nxBuf[k] = pad.NX;
                        nyBuf[k] = pad.NY;
                        nzBuf[k] = pad.NZ;
                        dBuf[k] = pad.Dist;
                    }

                    chunkList.Add(new PackedSatChunk
                    {
                        NX = Vector256.Create((ReadOnlySpan<float>)nxBuf),
                        NY = Vector256.Create((ReadOnlySpan<float>)nyBuf),
                        NZ = Vector256.Create((ReadOnlySpan<float>)nzBuf),
                        Dist = Vector256.Create((ReadOnlySpan<float>)dBuf),
                    });
                }
            }

            leaves[ci] = new PackedLeaf
            {
                BrushMins = ToVec128(b.Mins),
                BrushMaxs = ToVec128(b.Maxs),
                Contents = b.Contents,
                ChunkStart = chunkStart,
                PlaneCount = planeCount,
                MetaStart = metaStart,
                Flags = unpadded ? FlagLeafUnpadded : (byte)0,
            };
        }

        return new PackedBih(nodes, leaves, chunkList.ToArray(), metaList.ToArray());
    }

    /// <summary>
    /// Descend to the deepest node strictly containing [<paramref name="boxMins"/>, <paramref name="boxMaxs"/>]
    /// on one side of every ancestor split without clipping, or -1 if disjoint from the root.
    /// </summary>
    public int FindEnclosingNode(Vector3 boxMins, Vector3 boxMaxs)
    {
        PackedNode[] nodes = _nodes;
        if (nodes.Length == 0) return -1;
        Vector128<float> one = Vector128.Create(1f, 1f, 1f, 0f);
        Vector128<float> qMins = ToVec128(boxMins) - one;
        Vector128<float> qMaxs = ToVec128(boxMaxs) + one;
        int cur = 0;
        while (true)
        {
            ref readonly PackedNode node = ref nodes[cur];
            if (!BoxesOverlap128(qMins, qMaxs, node.Mins, node.Maxs))
                return -1;
            if (node.Type == Unordered)
                return cur;
            int axis = node.Type;
            float bMin, bMax;
            if (axis == 0) { bMin = boxMins.X; bMax = boxMaxs.X; }
            else if (axis == 1) { bMin = boxMins.Y; bMax = boxMaxs.Y; }
            else { bMin = boxMins.Z; bMax = boxMaxs.Z; }

            if (bMax < node.FrontMin && bMax <= node.BackMax)
            {
                cur = node.BackOrCount;
                continue;
            }
            if (bMin > node.BackMax && bMin >= node.FrontMin)
            {
                cur = node.FrontOrFirst;
                continue;
            }
            return cur;
        }
    }

    /// <summary>
    /// Stationary start-solid box test matching <see cref="CollisionBih.WalkBox{TVisitor}"/> +
    /// <c>BihStartSolidVisitor</c> bit-for-bit.
    /// </summary>
    public bool TestBoxStartSolid(CollisionBih.Walker walker, Vector3 boxMins, Vector3 boxMaxs, int hitMask)
    {
        PackedNode[] nodes = _nodes;
        if (nodes.Length == 0) return false;
        PackedLeaf[] leaves = _leaves;
        PackedSatChunk[] chunks = _chunks;
        int[] stack = walker.Nodes;

        Vector128<float> one = Vector128.Create(1f, 1f, 1f, 0f);
        Vector128<float> bMinV = ToVec128(boxMins);
        Vector128<float> bMaxV = ToVec128(boxMaxs);
        Vector128<float> qMinV = bMinV - one;
        Vector128<float> qMaxV = bMaxV + one;

        bool useAvx = Avx.IsSupported;

        int pos = 0;
        stack[pos++] = 0;
        while (pos != 0)
        {
            ref readonly PackedNode node = ref nodes[stack[--pos]];
            if (!BoxesOverlap128(qMinV, qMaxV, node.Mins, node.Maxs))
                continue;

            if (node.Type != Unordered)
            {
                if (pos > StackSize - 2) continue;
                int axis = node.Type;
                float bMin, bMax;
                if (axis == 0) { bMin = boxMins.X; bMax = boxMaxs.X; }
                else if (axis == 1) { bMin = boxMins.Y; bMax = boxMaxs.Y; }
                else { bMin = boxMins.Z; bMax = boxMaxs.Z; }
                if (bMin <= node.BackMax) stack[pos++] = node.BackOrCount;
                if (bMax >= node.FrontMin) stack[pos++] = node.FrontOrFirst;
                continue;
            }

            if (!BoxesOverlap128(bMinV, bMaxV, node.Mins, node.Maxs))
                continue;

            int first = node.FrontOrFirst;
            int last = first + node.BackOrCount;
            for (int i = first; i < last; i++)
            {
                ref readonly PackedLeaf leaf = ref leaves[i];
                if ((hitMask & leaf.Contents) == 0) continue;
                int planeCount = leaf.PlaneCount;
                if (planeCount == 0) continue;
                if (!BoxesOverlap128(bMinV, bMaxV, leaf.BrushMins, leaf.BrushMaxs))
                    continue;

                if (useAvx)
                {
                    if (!IsBoxSeparatedAvx(chunks, leaf.ChunkStart, planeCount, boxMins, boxMaxs))
                        return true;
                }
                else
                {
                    if (!IsBoxSeparatedScalar(chunks, leaf.ChunkStart, planeCount, boxMins, boxMaxs))
                        return true;
                }
            }
        }
        return false;
    }

    private static bool IsBoxSeparatedAvx(PackedSatChunk[] chunks, int chunkStart, int planeCount, Vector3 boxMins, Vector3 boxMaxs)
    {
        Vector256<float> vZero = Vector256<float>.Zero;
        Vector256<float> vMinX = Vector256.Create(boxMins.X);
        Vector256<float> vMaxX = Vector256.Create(boxMaxs.X);
        Vector256<float> vMinY = Vector256.Create(boxMins.Y);
        Vector256<float> vMaxY = Vector256.Create(boxMaxs.Y);
        Vector256<float> vMinZ = Vector256.Create(boxMins.Z);
        Vector256<float> vMaxZ = Vector256.Create(boxMaxs.Z);

        int ci = chunkStart;
        int rem = planeCount;
        while (rem > 0)
        {
            ref readonly PackedSatChunk ch = ref chunks[ci++];
            Vector256<float> nx = ch.NX, ny = ch.NY, nz = ch.NZ;
            Vector256<float> sx = Avx.BlendVariable(vMinX, vMaxX, Avx.Compare(nx, vZero, FloatComparisonMode.OrderedLessThanNonSignaling));
            Vector256<float> sy = Avx.BlendVariable(vMinY, vMaxY, Avx.Compare(ny, vZero, FloatComparisonMode.OrderedLessThanNonSignaling));
            Vector256<float> sz = Avx.BlendVariable(vMinZ, vMaxZ, Avx.Compare(nz, vZero, FloatComparisonMode.OrderedLessThanNonSignaling));
            Vector256<float> sd = Avx.Subtract(
                Avx.Add(Avx.Add(Avx.Multiply(sx, nx), Avx.Multiply(sy, ny)), Avx.Multiply(sz, nz)),
                ch.Dist);
            if (Avx.MoveMask(Avx.Compare(sd, vZero, FloatComparisonMode.OrderedGreaterThanOrEqualNonSignaling)) != 0)
                return true;
            rem -= 8;
        }
        return false;
    }

    /// <summary>
    /// Swept AABB-vs-world-brushes trace in exact DarkPlaces BIH order and IEEE-754 SAT arithmetic.
    /// Equivalent bit-for-bit to <c>WalkSwept</c> + <c>TraceBrushVsBrushExact</c> for an axis-aligned
    /// moving box (<c>box.IsAabb &amp;&amp; box.SurfaceFlags == 0 &amp;&amp; box.Texture == null</c>).
    /// </summary>
    public void TraceSweptAabbExact(
        CollisionBih.Walker walker,
        Vector3 start, Vector3 end, Vector3 mins, Vector3 maxs,
        ref TraceService.SweepState trace,
        int rootNode = 0,
        bool ignoreStartContents = false)
    {
        PackedNode[] nodes = _nodes;
        if (nodes.Length == 0 || rootNode < 0) return;

        PackedLeaf[] leaves = _leaves;
        PackedSatChunk[] chunks = _chunks;
        PlaneMeta[] metas = _metas;

        int[] stack = walker.Nodes;
        Vector3[] starts = walker.Starts;
        Vector3[] ends = walker.Ends;

        Vector3 centre = (mins + maxs) * 0.5f;
        Vector3 relMins = mins - centre;
        Vector3 relMaxs = maxs - centre;
        Vector3 walkStart = start + centre;
        Vector3 walkEnd = end + centre;
        Vector3 delta = end - start;

        Vector3 exactStartMin = mins + start;
        Vector3 exactStartMax = maxs + start;
        Vector3 exactEndMin = mins + end;
        Vector3 exactEndMax = maxs + end;
        Vector3 exactSweepMin = Vector3.Min(exactStartMin, exactEndMin);
        Vector3 exactSweepMax = Vector3.Max(exactStartMax, exactEndMax);

        Vector128<float> oneV = Vector128.Create(1f, 1f, 1f, 0f);
        Vector128<float> padV = Vector128.Create(2f, 2f, 2f, 0f);
        Vector128<float> relMinsMinusOneV = ToVec128(relMins) - oneV;
        Vector128<float> relMaxsPlusOneV = ToVec128(relMaxs) + oneV;
        Vector128<float> exactStartMinV = ToVec128(exactStartMin);
        Vector128<float> exactStartMaxV = ToVec128(exactStartMax);
        Vector128<float> exactSweepMinV = ToVec128(exactSweepMin);
        Vector128<float> exactSweepMaxV = ToVec128(exactSweepMax);
        Vector128<float> walkStartV = ToVec128(walkStart);
        Vector128<float> walkEndV = ToVec128(walkEnd);
        Vector128<float> rootSweepMinV = Vector128.Min(walkStartV, walkEndV) + relMinsMinusOneV;
        Vector128<float> rootSweepMaxV = Vector128.Max(walkStartV, walkEndV) + relMaxsPlusOneV;
        Vector128<float> activeMinsV = exactSweepMinV - padV;
        Vector128<float> activeMaxsV = exactSweepMaxV + padV;
        Vector128<float> minsV = ToVec128(mins);
        Vector128<float> maxsV = ToVec128(maxs);

        bool useAvx = Avx.IsSupported;

        float bestFraction = trace.Fraction;
        bool hasHit = bestFraction < 1f;
        int hitMask = trace.HitMask;

        int pos = 0;
        stack[pos++] = rootNode | UnclippedFlag;

        while (pos != 0)
        {
            int entry = stack[--pos];
            bool unclipped = entry < 0;
            int nodeNum = entry & 0x7FFFFFFF;
            ref readonly PackedNode node = ref nodes[nodeNum];

            Vector3 nodeStart, nodeEnd;
            Vector128<float> nodeSweepMinV, nodeSweepMaxV;
            if (unclipped)
            {
                nodeStart = walkStart;
                nodeEnd = walkEnd;
                nodeSweepMinV = rootSweepMinV;
                nodeSweepMaxV = rootSweepMaxV;
            }
            else
            {
                nodeStart = starts[pos];
                nodeEnd = ends[pos];
                Vector128<float> nsV = ToVec128(nodeStart);
                Vector128<float> neV = ToVec128(nodeEnd);
                nodeSweepMinV = Vector128.Min(nsV, neV) + relMinsMinusOneV;
                nodeSweepMaxV = Vector128.Max(nsV, neV) + relMaxsPlusOneV;
            }

            if (hasHit)
            {
                if (!BoxesOverlap128(Vector128.Max(nodeSweepMinV, activeMinsV), Vector128.Min(nodeSweepMaxV, activeMaxsV), node.Mins, node.Maxs))
                    continue;
            }
            else
            {
                if (!BoxesOverlap128(nodeSweepMinV, nodeSweepMaxV, node.Mins, node.Maxs))
                    continue;
            }

            int nodeType = node.Type;
            if (nodeType != Unordered)
            {
                if (pos > StackSize - 2) continue;
                float s, e, mMin, mMax;
                if (nodeType == 0) { s = nodeStart.X; e = nodeEnd.X; mMin = relMins.X; mMax = relMaxs.X; }
                else if (nodeType == 1) { s = nodeStart.Y; e = nodeEnd.Y; mMin = relMins.Y; mMax = relMaxs.Y; }
                else { s = nodeStart.Z; e = nodeEnd.Z; mMin = relMins.Z; mMax = relMaxs.Z; }

                float backBound = node.BackMax - mMin;
                float frontBound = node.FrontMin - mMax;
                float d1 = backBound - s;
                float d2 = backBound - e;
                float d3 = s - frontBound;
                float d4 = e - frontBound;
                bool backOpen = !(d1 < 0f && d2 < 0f);
                bool frontOpen = !(d3 < 0f && d4 < 0f);
                bool needBackClip = backOpen && (d1 < 0f || d2 < 0f);
                bool needFrontClip = frontOpen && (d3 < 0f || d4 < 0f);
                float f = (needBackClip || needFrontClip) ? 1.0f / (e - s) : 0f;

                if (backOpen)
                {
                    if (needBackClip)
                    {
                        starts[pos] = d1 < 0f ? Lerp(nodeStart, d1 * f, nodeEnd) : nodeStart;
                        ends[pos] = d1 >= 0f && d2 < 0f ? Lerp(nodeStart, d1 * f, nodeEnd) : nodeEnd;
                        stack[pos++] = node.BackOrCount;
                    }
                    else if (unclipped)
                    {
                        stack[pos++] = node.BackOrCount | UnclippedFlag;
                    }
                    else
                    {
                        starts[pos] = nodeStart;
                        ends[pos] = nodeEnd;
                        stack[pos++] = node.BackOrCount;
                    }
                }
                if (frontOpen)
                {
                    if (needFrontClip)
                    {
                        starts[pos] = d3 < 0f ? Lerp(nodeStart, -d3 * f, nodeEnd) : nodeStart;
                        ends[pos] = d3 >= 0f && d4 < 0f ? Lerp(nodeStart, -d3 * f, nodeEnd) : nodeEnd;
                        stack[pos++] = node.FrontOrFirst;
                    }
                    else if (unclipped)
                    {
                        stack[pos++] = node.FrontOrFirst | UnclippedFlag;
                    }
                    else
                    {
                        starts[pos] = nodeStart;
                        ends[pos] = nodeEnd;
                        stack[pos++] = node.FrontOrFirst;
                    }
                }
                continue;
            }

            // Unordered node: clip line to Minkowski-enlarged node bounds.
            Vector3 preClipStart = nodeStart, preClipEnd = nodeEnd;
            float bigMinX = node.Mins.GetElement(0) - relMaxs.X;
            float bigMaxX = node.Maxs.GetElement(0) - relMins.X;
            if (!ClipLineX(ref nodeStart, ref nodeEnd, bigMinX, bigMaxX)) continue;
            float bigMinY = node.Mins.GetElement(1) - relMaxs.Y;
            float bigMaxY = node.Maxs.GetElement(1) - relMins.Y;
            if (!ClipLineY(ref nodeStart, ref nodeEnd, bigMinY, bigMaxY)) continue;
            float bigMinZ = node.Mins.GetElement(2) - relMaxs.Z;
            float bigMaxZ = node.Maxs.GetElement(2) - relMins.Z;
            if (!ClipLineZ(ref nodeStart, ref nodeEnd, bigMinZ, bigMaxZ)) continue;

            bool nodeWasClipped = !unclipped || nodeStart != preClipStart || nodeEnd != preClipEnd;
            Vector128<float> clippedSweepMinV, clippedSweepMaxV;
            if (!nodeWasClipped)
            {
                clippedSweepMinV = rootSweepMinV;
                clippedSweepMaxV = rootSweepMaxV;
            }
            else
            {
                Vector128<float> cnsV = ToVec128(nodeStart);
                Vector128<float> cneV = ToVec128(nodeEnd);
                clippedSweepMinV = Vector128.Min(cnsV, cneV) + relMinsMinusOneV;
                clippedSweepMaxV = Vector128.Max(cnsV, cneV) + relMaxsPlusOneV;
            }
            Vector128<float> combinedMinV = hasHit ? Vector128.Max(clippedSweepMinV, activeMinsV) : clippedSweepMinV;
            Vector128<float> combinedMaxV = hasHit ? Vector128.Min(clippedSweepMaxV, activeMaxsV) : clippedSweepMaxV;

            int first = node.FrontOrFirst;
            int last = first + node.BackOrCount;
            for (int i = first; i < last; i++)
            {
                ref readonly PackedLeaf leaf = ref leaves[i];
                // Primary tight reject against exact brush AABB: eliminates ~94% of unordered leaves with zero pointer chases.
                if (!BoxesOverlap128(exactSweepMinV, exactSweepMaxV, leaf.BrushMins, leaf.BrushMaxs))
                    continue;

                // When the line was clipped or tightened by an earlier hit, preserve exact BIH leaf-box culling.
                // When unclipped and no hit yet, clippedSweepMin/Max (±1) strictly contains exactSweepMin/Max.
                if (hasHit || nodeWasClipped)
                {
                    Vector128<float> leafMinV = (leaf.Flags & FlagLeafUnpadded) != 0 ? leaf.BrushMins : leaf.BrushMins - oneV;
                    Vector128<float> leafMaxV = (leaf.Flags & FlagLeafUnpadded) != 0 ? leaf.BrushMaxs : leaf.BrushMaxs + oneV;
                    if (!BoxesOverlap128(combinedMinV, combinedMaxV, leafMinV, leafMaxV))
                        continue;
                }

                int planeCount = leaf.PlaneCount;
                if (planeCount == 0) continue;

                int contents = leaf.Contents;
                if ((hitMask & contents) == 0)
                {
                    if (ignoreStartContents) continue;
                    if (!BoxesOverlap128(exactStartMinV, exactStartMaxV, leaf.BrushMins, leaf.BrushMaxs))
                        continue;
                }

                if (useAvx)
                {
                    TestLeafAvx(
                        chunks, metas, in leaf, planeCount, contents, hitMask,
                        exactStartMin, exactStartMax, exactEndMin, exactEndMax, ref trace);
                }
                else
                {
                    TestLeafScalar(
                        chunks, metas, in leaf, planeCount, contents, hitMask,
                        exactStartMin, exactStartMax, exactEndMin, exactEndMax, ref trace);
                }

                if (trace.Fraction < bestFraction)
                {
                    float f = trace.Fraction < 0f ? 0f : trace.Fraction;
                    bestFraction = f;
                    hasHit = true;
                    Vector3 hitEnd = start + delta * f;
                    Vector128<float> stV = ToVec128(start);
                    Vector128<float> heV = ToVec128(hitEnd);
                    activeMinsV = Vector128.Min(stV, heV) + minsV - padV;
                    activeMaxsV = Vector128.Max(stV, heV) + maxsV + padV;
                    combinedMinV = Vector128.Max(clippedSweepMinV, activeMinsV);
                    combinedMaxV = Vector128.Min(clippedSweepMaxV, activeMaxsV);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestLeafAvx(
        PackedSatChunk[] chunks, PlaneMeta[] metas, in PackedLeaf leaf, int planeCount, int contents, int hitMask,
        Vector3 startMin, Vector3 startMax, Vector3 endMin, Vector3 endMax,
        ref TraceService.SweepState trace)
    {
        Vector256<float> vZero = Vector256<float>.Zero;
        Vector256<float> vSMinX = Vector256.Create(startMin.X);
        Vector256<float> vSMaxX = Vector256.Create(startMax.X);
        Vector256<float> vSMinY = Vector256.Create(startMin.Y);
        Vector256<float> vSMaxY = Vector256.Create(startMax.Y);
        Vector256<float> vSMinZ = Vector256.Create(startMin.Z);
        Vector256<float> vSMaxZ = Vector256.Create(startMax.Z);
        Vector256<float> vEMinX = Vector256.Create(endMin.X);
        Vector256<float> vEMaxX = Vector256.Create(endMax.X);
        Vector256<float> vEMinY = Vector256.Create(endMin.Y);
        Vector256<float> vEMaxY = Vector256.Create(endMax.Y);
        Vector256<float> vEMinZ = Vector256.Create(endMin.Z);
        Vector256<float> vEMaxZ = Vector256.Create(endMax.Z);

        Span<float> sdTmp = stackalloc float[8];
        Span<float> edTmp = stackalloc float[8];
        ref float sdTmpRef = ref MemoryMarshal.GetReference(sdTmp);
        ref float edTmpRef = ref MemoryMarshal.GetReference(edTmp);

        float ef = -1f, lf = 1f, ef2 = -1f;
        int hitPlane = -1;
        int ci = leaf.ChunkStart;
        int planeBase = 0;
        int rem = planeCount;

        while (rem > 0)
        {
            ref readonly PackedSatChunk ch = ref chunks[ci++];
            Vector256<float> nx = ch.NX;
            Vector256<float> ny = ch.NY;
            Vector256<float> nz = ch.NZ;

            Vector256<float> negX = Avx.Compare(nx, vZero, FloatComparisonMode.OrderedLessThanNonSignaling);
            Vector256<float> negY = Avx.Compare(ny, vZero, FloatComparisonMode.OrderedLessThanNonSignaling);
            Vector256<float> negZ = Avx.Compare(nz, vZero, FloatComparisonMode.OrderedLessThanNonSignaling);

            Vector256<float> sx = Avx.BlendVariable(vSMinX, vSMaxX, negX);
            Vector256<float> ex = Avx.BlendVariable(vEMinX, vEMaxX, negX);
            Vector256<float> sy = Avx.BlendVariable(vSMinY, vSMaxY, negY);
            Vector256<float> ey = Avx.BlendVariable(vEMinY, vEMaxY, negY);
            Vector256<float> sz = Avx.BlendVariable(vSMinZ, vSMaxZ, negZ);
            Vector256<float> ez = Avx.BlendVariable(vEMinZ, vEMaxZ, negZ);

            // Exact IEEE-754 left-to-right order matching scalar (sx * nx + sy * ny + sz * nz) - dist (no FMA).
            Vector256<float> sd = Avx.Subtract(
                Avx.Add(Avx.Add(Avx.Multiply(sx, nx), Avx.Multiply(sy, ny)), Avx.Multiply(sz, nz)),
                ch.Dist);
            Vector256<float> ed = Avx.Subtract(
                Avx.Add(Avx.Add(Avx.Multiply(ex, nx), Avx.Multiply(ey, ny)), Avx.Multiply(ez, nz)),
                ch.Dist);

            Vector256<float> app = Avx.Compare(sd, ed, FloatComparisonMode.OrderedGreaterThanNonSignaling);
            Vector256<float> sepApp = Avx.And(app, Avx.Compare(ed, vZero, FloatComparisonMode.OrderedGreaterThanNonSignaling));
            Vector256<float> sepRec = Avx.AndNot(app, Avx.Compare(sd, vZero, FloatComparisonMode.OrderedGreaterThanOrEqualNonSignaling));
            if (Avx.MoveMask(Avx.Or(sepApp, sepRec)) != 0)
                return;

            int validMask = rem >= 8 ? 0xFF : ((1 << rem) - 1);
            int enterMask = Avx.MoveMask(Avx.And(app, Avx.Compare(sd, vZero, FloatComparisonMode.OrderedGreaterThanOrEqualNonSignaling))) & validMask;
            int leaveMask = Avx.MoveMask(Avx.AndNot(app, Avx.Compare(ed, vZero, FloatComparisonMode.OrderedGreaterThanNonSignaling))) & validMask;
            uint active = (uint)(enterMask | leaveMask);

            if (active != 0)
            {
                sd.StoreUnsafe(ref sdTmpRef);
                ed.StoreUnsafe(ref edTmpRef);
                while (active != 0)
                {
                    int lane = BitOperations.TrailingZeroCount(active);
                    active &= active - 1;
                    float s = Unsafe.Add(ref sdTmpRef, lane);
                    float e = Unsafe.Add(ref edTmpRef, lane);
                    if ((enterMask & (1 << lane)) != 0)
                    {
                        float imove = 1f / (s - e);
                        float f = s * imove;
                        if (ef < f)
                        {
                            ef = f;
                            if (ef > lf) return;
                            ef2 = (s - Collision.ImpactNudge) * imove;
                            if (ef2 >= trace.Fraction) return;
                            hitPlane = planeBase + lane;
                        }
                    }
                    else
                    {
                        float f = s / (s - e);
                        if (lf > f)
                        {
                            lf = f;
                            if (ef > lf) return;
                        }
                    }
                }
            }

            planeBase += 8;
            rem -= 8;
        }

        if (ef > -1f)
        {
            if ((hitMask & contents) != 0)
            {
                ref readonly PackedSatChunk hch = ref chunks[leaf.ChunkStart + (hitPlane >> 3)];
                int hl = hitPlane & 7;
                float hnx = hch.NX.GetElement(hl);
                float hny = hch.NY.GetElement(hl);
                float hnz = hch.NZ.GetElement(hl);
                float hdist = hch.Dist.GetElement(hl);
                float ie = 1.0f - ef;
                ref readonly PlaneMeta meta = ref metas[leaf.MetaStart + hitPlane];
                trace.HitContents = contents;
                trace.HitSurfaceFlags = meta.SurfaceFlags;
                trace.HitTexture = meta.Texture;
                trace.Fraction = ef2 < 0f ? 0f : (ef2 > 1f ? 1f : ef2);
                trace.PlaneNormal = new Vector3(hnx * ie + hnx * ef, hny * ie + hny * ef, hnz * ie + hnz * ef);
                trace.PlaneDist = hdist * ie + hdist * ef;
                trace.Ent = null;
                trace.Hit = true;
            }
        }
        else
        {
            trace.StartContents |= contents;
            if ((hitMask & contents) != 0)
            {
                trace.StartSolid = true;
                if (lf < 1f) trace.AllSolid = true;
                trace.PlaneNormal = Vector3.Zero;
                trace.PlaneDist = 0f;
            }
        }
    }

    private static void TestLeafScalar(
        PackedSatChunk[] chunks, PlaneMeta[] metas, in PackedLeaf leaf, int planeCount, int contents, int hitMask,
        Vector3 startMin, Vector3 startMax, Vector3 endMin, Vector3 endMax,
        ref TraceService.SweepState trace)
    {
        float ef = -1f, lf = 1f, ef2 = -1f;
        int hitPlane = -1;
        int ci = leaf.ChunkStart;
        int planeBase = 0;
        int rem = planeCount;

        while (rem > 0)
        {
            ref readonly PackedSatChunk ch = ref chunks[ci++];
            int lim = rem < 8 ? rem : 8;
            for (int lane = 0; lane < lim; lane++)
            {
                float nx = ch.NX.GetElement(lane);
                float ny = ch.NY.GetElement(lane);
                float nz = ch.NZ.GetElement(lane);
                float planeDist = ch.Dist.GetElement(lane);

                float sx, ex, sy, ey, sz, ez;
                if (nx >= 0f) { sx = startMin.X; ex = endMin.X; } else { sx = startMax.X; ex = endMax.X; }
                if (ny >= 0f) { sy = startMin.Y; ey = endMin.Y; } else { sy = startMax.Y; ey = endMax.Y; }
                if (nz >= 0f) { sz = startMin.Z; ez = endMin.Z; } else { sz = startMax.Z; ez = endMax.Z; }

                float startdist = (sx * nx + sy * ny + sz * nz) - planeDist;
                float enddist = (ex * nx + ey * ny + ez * nz) - planeDist;

                if (startdist > enddist)
                {
                    if (enddist > 0.0f) return;
                    if (startdist >= 0f)
                    {
                        float imove = 1f / (startdist - enddist);
                        float f = startdist * imove;
                        if (ef < f)
                        {
                            ef = f;
                            if (ef > lf) return;
                            ef2 = (startdist - Collision.ImpactNudge) * imove;
                            if (ef2 >= trace.Fraction) return;
                            hitPlane = planeBase + lane;
                        }
                    }
                }
                else
                {
                    if (startdist >= 0f) return;
                    if (enddist > 0f)
                    {
                        float f = startdist / (startdist - enddist);
                        if (lf > f)
                        {
                            lf = f;
                            if (ef > lf) return;
                        }
                    }
                }
            }
            planeBase += 8;
            rem -= 8;
        }

        if (ef > -1f)
        {
            if ((hitMask & contents) != 0)
            {
                ref readonly PackedSatChunk hch = ref chunks[leaf.ChunkStart + (hitPlane >> 3)];
                int hl = hitPlane & 7;
                float hnx = hch.NX.GetElement(hl);
                float hny = hch.NY.GetElement(hl);
                float hnz = hch.NZ.GetElement(hl);
                float hdist = hch.Dist.GetElement(hl);
                float ie = 1.0f - ef;
                ref readonly PlaneMeta meta = ref metas[leaf.MetaStart + hitPlane];
                trace.HitContents = contents;
                trace.HitSurfaceFlags = meta.SurfaceFlags;
                trace.HitTexture = meta.Texture;
                trace.Fraction = ef2 < 0f ? 0f : (ef2 > 1f ? 1f : ef2);
                trace.PlaneNormal = new Vector3(hnx * ie + hnx * ef, hny * ie + hny * ef, hnz * ie + hnz * ef);
                trace.PlaneDist = hdist * ie + hdist * ef;
                trace.Ent = null;
                trace.Hit = true;
            }
        }
        else
        {
            trace.StartContents |= contents;
            if ((hitMask & contents) != 0)
            {
                trace.StartSolid = true;
                if (lf < 1f) trace.AllSolid = true;
                trace.PlaneNormal = Vector3.Zero;
                trace.PlaneDist = 0f;
            }
        }
    }

    private static bool IsBoxSeparatedScalar(PackedSatChunk[] chunks, int chunkStart, int planeCount, Vector3 boxMins, Vector3 boxMaxs)
    {
        int ci = chunkStart;
        int rem = planeCount;
        while (rem > 0)
        {
            ref readonly PackedSatChunk ch = ref chunks[ci++];
            int lim = rem < 8 ? rem : 8;
            for (int lane = 0; lane < lim; lane++)
            {
                float nx = ch.NX.GetElement(lane);
                float ny = ch.NY.GetElement(lane);
                float nz = ch.NZ.GetElement(lane);
                float sx = nx >= 0f ? boxMins.X : boxMaxs.X;
                float sy = ny >= 0f ? boxMins.Y : boxMaxs.Y;
                float sz = nz >= 0f ? boxMins.Z : boxMaxs.Z;
                if ((sx * nx + sy * ny + sz * nz) - ch.Dist.GetElement(lane) >= 0f)
                    return true;
            }
            rem -= 8;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> ToVec128(Vector3 v) => Vector128.Create(v.X, v.Y, v.Z, 0f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BoxesOverlap128(Vector128<float> aMin, Vector128<float> aMax, Vector128<float> bMin, Vector128<float> bMax)
    {
        if (Sse.IsSupported)
        {
            Vector128<float> cmp = Sse.Or(
                Sse.CompareNotLessThanOrEqual(aMin, bMax),
                Sse.CompareNotGreaterThanOrEqual(aMax, bMin));
            return Sse.MoveMask(cmp) == 0;
        }
        return aMin.GetElement(0) <= bMax.GetElement(0) && aMax.GetElement(0) >= bMin.GetElement(0)
            && aMin.GetElement(1) <= bMax.GetElement(1) && aMax.GetElement(1) >= bMin.GetElement(1)
            && aMin.GetElement(2) <= bMax.GetElement(2) && aMax.GetElement(2) >= bMin.GetElement(2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ClipLineX(ref Vector3 start, ref Vector3 end, float lo, float hi)
    {
        float d1 = start.X - lo, d2 = end.X - lo;
        if (d1 < 0f) { if (d2 < 0f) return false; start = Lerp(start, d1 / (d1 - d2), end); }
        else if (d2 < 0f) end = Lerp(start, d1 / (d1 - d2), end);
        d1 = hi - start.X; d2 = hi - end.X;
        if (d1 < 0f) { if (d2 < 0f) return false; start = Lerp(start, d1 / (d1 - d2), end); }
        else if (d2 < 0f) end = Lerp(start, d1 / (d1 - d2), end);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ClipLineY(ref Vector3 start, ref Vector3 end, float lo, float hi)
    {
        float d1 = start.Y - lo, d2 = end.Y - lo;
        if (d1 < 0f) { if (d2 < 0f) return false; start = Lerp(start, d1 / (d1 - d2), end); }
        else if (d2 < 0f) end = Lerp(start, d1 / (d1 - d2), end);
        d1 = hi - start.Y; d2 = hi - end.Y;
        if (d1 < 0f) { if (d2 < 0f) return false; start = Lerp(start, d1 / (d1 - d2), end); }
        else if (d2 < 0f) end = Lerp(start, d1 / (d1 - d2), end);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ClipLineZ(ref Vector3 start, ref Vector3 end, float lo, float hi)
    {
        float d1 = start.Z - lo, d2 = end.Z - lo;
        if (d1 < 0f) { if (d2 < 0f) return false; start = Lerp(start, d1 / (d1 - d2), end); }
        else if (d2 < 0f) end = Lerp(start, d1 / (d1 - d2), end);
        d1 = hi - start.Z; d2 = hi - end.Z;
        if (d1 < 0f) { if (d2 < 0f) return false; start = Lerp(start, d1 / (d1 - d2), end); }
        else if (d2 < 0f) end = Lerp(start, d1 / (d1 - d2), end);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 Lerp(Vector3 a, float t, Vector3 b)
        => new(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y), a.Z + t * (b.Z - a.Z));
}
