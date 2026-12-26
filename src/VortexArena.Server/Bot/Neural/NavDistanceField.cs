using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// Geodesic distance from every standable span of a <see cref="NavField"/> to a goal, computed by reverse
/// Dijkstra over a cached Compressed Sparse Row (CSR) reverse-adjacency graph plus one-way warp/pad links.
///
/// <para><b>What it is for.</b> The training reward shapes on progress toward the goal, and straight-line
/// distance is the wrong potential: it rewards a bot for pressing into the wall between it and the target.
/// Graph distance rewards actual progress along a route that exists. Both training and live play also follow
/// the Dijkstra shortest-path tree (<see cref="_nextSpan"/>) for corridor look-aheads and the route ribbon,
/// so every hop is a verified directed edge (including jump pads, teleporters, and warpzones) with zero
/// oscillation or multi-floor jumping.</para>
/// </summary>
public sealed class NavDistanceField
{
    private readonly NavField _field;
    private readonly SpanIndex _index;

    /// <summary>Distance in Quake units per span, indexed the same way the field's flat span array is.</summary>
    private readonly float[] _dist;

    /// <summary>
    /// Next-hop parent pointer per span: the flat span index one directed step closer to the goal along
    /// Dijkstra's shortest-path tree, or -1 at the goal seed / unreachable spans.
    /// </summary>
    private readonly int[] _nextSpan;

    /// <summary>Unreachable spans carry this. Finite so arithmetic on it stays well-behaved.</summary>
    public const float Unreachable = 1e9f;

    /// <summary>
    /// How far a link may reach, in lattice cells. Ten cells is 320 qu, about what a running jump clears at
    /// <c>sv_maxspeed</c>. Past this the router should be finding a way around, not a way across.
    /// </summary>
    public const int MaxJumpCells = 10;

    /// <summary>Spans that Dijkstra actually reached. Low coverage means the goal is walled off.</summary>
    public int ReachedSpans { get; private set; }

    /// <summary>True 3D goal position this distance field was built toward.</summary>
    public Vector3 Goal { get; private set; }

    /// <summary>True when this field lives in a shared read-only cache whose buffers must never be reused/overwritten.</summary>
    internal bool IsSharedImmutable { get; set; }

    internal int TotalSpans => _index.Total;

    private NavDistanceField(NavField field, SpanIndex index, float[] dist, int[] nextSpan)
    {
        _field = field;
        _index = index;
        _dist = dist;
        _nextSpan = nextSpan;
    }

    /// <summary>The distance buffer, so a probing caller can hand it back to the next <see cref="Build"/>.</summary>
    public float[] Buffer => _dist;

    /// <summary>The next-hop parent buffer, so a probing caller can hand it back to the next <see cref="Build"/>.</summary>
    public int[] NextBuffer => _nextSpan;

    internal int[] ColumnStarts => _index.Start;

    /// <summary>
    /// A copy that owns its distance and parent buffers (or writes into caller-supplied reusable buffers),
    /// so a shared probe buffer can keep being reused without LOH churn.
    /// </summary>
    public NavDistanceField DetachCopy(float[]? destDist = null, int[]? destNext = null)
    {
        int total = _index.Total;
        float[] distCopy = destDist is not null && destDist.Length >= total ? destDist : new float[total];
        int[] nextCopy = destNext is not null && destNext.Length >= total ? destNext : new int[total];
        if (total > 0)
        {
            _dist.AsSpan(0, total).CopyTo(distCopy);
            _nextSpan.AsSpan(0, total).CopyTo(nextCopy);
        }
        return new NavDistanceField(_field, _index, distCopy, nextCopy)
        {
            ReachedSpans = ReachedSpans,
            Goal = Goal,
        };
    }

    /// <summary>
    /// Goal-independent span index and static CSR reverse-adjacency graph for a <see cref="NavField"/>.
    /// Built once per field and cached weakly so every Dijkstra flood over the field runs a tight sequential
    /// array loop with O(1) span-to-cell mapping and zero per-call geometry scans.
    /// </summary>
    private sealed class SpanIndex
    {
        public readonly int[] Start;
        public readonly byte[] Count;
        public readonly int[] FlatToCell;
        public readonly short[] FlatFloorZ;
        public readonly float[] FlatWorldX;
        public readonly float[] FlatWorldY;
        public readonly int Total;

        // CSR reverse-adjacency: for destination span `cur`, edges [EdgeOffset[cur] .. EdgeOffset[cur + 1])
        // list every predecessor span `pred` that can legally walk/jump/drop FORWARD into `cur`, with cost.
        public readonly int[] EdgeOffset;
        public readonly int[] EdgePred;
        public readonly float[] EdgeCost;

        public SpanIndex(NavField field)
        {
            int w = field.Width, h = field.Height;
            int cells = w * h;
            Start = new int[cells];
            Count = new byte[cells];

            int total = 0;
            for (int y = 0; y < h; y++)
            {
                int rowOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    int c = rowOff + x;
                    Start[c] = total;
                    int n = field.Column(x, y).Length;
                    Count[c] = (byte)n;
                    total += n;
                }
            }
            Total = total;

            FlatToCell = new int[total];
            FlatFloorZ = new short[total];
            FlatWorldX = new float[total];
            FlatWorldY = new float[total];
            for (int y = 0; y < h; y++)
            {
                int rowOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    int c = rowOff + x;
                    ReadOnlySpan<FloorSpan> col = field.Column(x, y);
                    int s = Start[c];
                    Vector3 centre = field.CellCentre(x, y);
                    for (int t = 0; t < col.Length; t++)
                    {
                        FlatToCell[s + t] = c;
                        FlatFloorZ[s + t] = col[t].FloorZ;
                        FlatWorldX[s + t] = centre.X;
                        FlatWorldY[s + t] = centre.Y;
                    }
                }
            }

            EdgeOffset = new int[total + 1];
            if (total == 0)
            {
                EdgePred = Array.Empty<int>();
                EdgeCost = Array.Empty<float>();
                return;
            }

            ReadOnlySpan<int> dxs = stackalloc int[] { 1, 1, 0, -1, -1, -1, 0, 1 };
            ReadOnlySpan<int> dys = stackalloc int[] { 0, 1, 1, 1, 0, -1, -1, -1 };

            var preds = new List<int>(total * 8);
            var costs = new List<float>(total * 8);

            for (int cur = 0; cur < total; cur++)
            {
                EdgeOffset[cur] = preds.Count;
                int cell = FlatToCell[cur];
                int cx = cell % w;
                int cy = cell / w;
                short curFloorZ = FlatFloorZ[cur];

                for (int dir = 0; dir < 8; dir++)
                {
                    float diag = (dir % 2 == 1) ? 1.41421f : 1f;
                    int dx = dxs[dir], dy = dys[dir];
                    bool addedDrop = false;

                    for (int step = 1; step <= MaxJumpCells; step++)
                    {
                        int nx = cx + dx * step, ny = cy + dy * step;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) break;

                        ReadOnlySpan<FloorSpan> col = field.Column(nx, ny);
                        if (col.Length == 0) continue;

                        // Real Xonotic jump+step vertical reach: sv_jumpvelocity=260, sv_gravity=800 gives
                        // ~42 qu apex plus sv_stepheight=31 (~73 qu close, tapering to ~32 qu at max running
                        // jump distance where step-up still clears the landing lip).
                        const float maxJumpClimb = 72f;
                        const float farJumpClimb = 32f;
                        float rise = maxJumpClimb - ((step - 1) / (float)(MaxJumpCells - 1)) * (maxJumpClimb - farJumpClimb);

                        int nStart = Start[ny * w + nx];
                        bool foundSameLevel = false;
                        bool foundDropInCol = false;

                        for (int t = 0; t < col.Length; t++)
                        {
                            if (((NavContent)col[t].Content & NavContent.Standable) == 0) continue;

                            // Reverse flood expands backward from destination `cur` to predecessor `col[t]`.
                            // Forward movement goes from `col[t]` -> `cur`, so vertical rise is cur - pred.
                            float forwardDz = curFloorZ - col[t].FloorZ;
                            if (forwardDz > rise || forwardDz < -400f) continue;

                            bool isSameLevel = MathF.Abs(forwardDz) <= maxJumpClimb;
                            if (!isSameLevel && addedDrop) continue;

                            float horiz = NavField.CellSize * diag * step;
                            float climb = forwardDz > BotNavigation.StepHeight ? forwardDz * 2.5f : 0f;
                            float gap = step > 1 ? (step - 1) * NavField.CellSize * 1.5f : 0f;
                            float hazard = ((NavContent)col[t].Content & NavContent.Harmful) != 0 ? 600f : 0f;

                            preds.Add(nStart + t);
                            costs.Add(horiz + climb + gap + hazard);

                            if (isSameLevel) foundSameLevel = true;
                            else foundDropInCol = true;
                        }

                        if (foundDropInCol) addedDrop = true;
                        if (foundSameLevel) break;
                    }
                }
            }
            EdgeOffset[total] = preds.Count;
            EdgePred = preds.ToArray();
            EdgeCost = costs.ToArray();
        }
    }

    // Keyed weakly so a field that falls out of the map cache does not pin its index here.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NavField, SpanIndex> _indexCache = new();

    // Per-thread specialized 4-ary min-heap matching PriorityQueue<int, float> exact sift order
    // without generic comparer indirection or per-build heap allocations.
    private sealed class FloatMinHeap
    {
        private int[] _nodes;
        private float[] _dists;
        private int _count;

        public FloatMinHeap(int capacity)
        {
            int cap = Math.Max(256, capacity);
            _nodes = new int[cap];
            _dists = new float[cap];
        }

        public void Clear() => _count = 0;

        public void Enqueue(int node, float dist)
        {
            int idx = _count;
            if (idx == _nodes.Length)
            {
                int nextCap = _nodes.Length * 2;
                Array.Resize(ref _nodes, nextCap);
                Array.Resize(ref _dists, nextCap);
            }
            _count = idx + 1;
            int[] nodes = _nodes;
            float[] dists = _dists;
            while (idx > 0)
            {
                int parent = (idx - 1) >> 2;
                if (dist < dists[parent])
                {
                    nodes[idx] = nodes[parent];
                    dists[idx] = dists[parent];
                    idx = parent;
                }
                else
                {
                    break;
                }
            }
            nodes[idx] = node;
            dists[idx] = dist;
        }

        public bool TryDequeue(out int node, out float dist)
        {
            int count = _count;
            if (count == 0)
            {
                node = 0;
                dist = 0f;
                return false;
            }
            int[] nodes = _nodes;
            float[] dists = _dists;
            node = nodes[0];
            dist = dists[0];
            int lastIdx = count - 1;
            _count = lastIdx;
            if (lastIdx > 0)
            {
                int moveNode = nodes[lastIdx];
                float moveDist = dists[lastIdx];
                int idx = 0;
                int firstChild;
                while ((firstChild = (idx << 2) + 1) < lastIdx)
                {
                    int minChild = firstChild;
                    float minDist = dists[firstChild];
                    int end = Math.Min(firstChild + 4, lastIdx);
                    for (int c = firstChild + 1; c < end; c++)
                    {
                        float cd = dists[c];
                        if (cd < minDist)
                        {
                            minDist = cd;
                            minChild = c;
                        }
                    }
                    if (moveDist <= minDist)
                        break;
                    nodes[idx] = nodes[minChild];
                    dists[idx] = minDist;
                    idx = minChild;
                }
                nodes[idx] = moveNode;
                dists[idx] = moveDist;
            }
            return true;
        }
    }

    [ThreadStatic]
    private static FloatMinHeap? t_heap;

    /// <summary>
    /// One-way connections the 32 qu lattice cannot express: jump pads, teleporters and warpzones.
    /// </summary>
    private sealed class WarpLinks
    {
        /// <summary>Destination span -> the spans that can reach it by entering a pad or teleporter, and at what cost.</summary>
        public readonly Dictionary<int, List<(int Source, float Cost)>> IntoDest = new();
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NavField, WarpLinks> _warpCache = new();

    private const float WarpBaseCost = 128f;
    private const float WarpSpeedEquivalent = 400f;
    private const float WarpVolumeSlack = 64f;

    /// <summary>Set false to build no warp links at all, for A/B against the pre-warp router.</summary>
    public static bool WarpsEnabled = true;

    /// <summary>
    /// Teach every distance field over <paramref name="field"/> about the map's pads, teleporters and warpzones.
    /// Idempotent and cheap; call once per prepared or loaded map after <see cref="MapFeatures.Build"/>.
    /// </summary>
    public static (int Dests, int Sources) RegisterWarps(NavField field, MapFeatures features)
    {
        if (_warpCache.TryGetValue(field, out WarpLinks? existing))
            return (existing.IntoDest.Count, existing.IntoDest.Sum(kv => kv.Value.Count));
        if (!WarpsEnabled)
        {
            _warpCache.AddOrUpdate(field, new WarpLinks());
            return (0, 0);
        }

        SpanIndex index = _indexCache.GetValue(field, static f => new SpanIndex(f));
        var links = new WarpLinks();

        foreach (MapFeature f in features.All)
        {
            if (f.Kind is not (MapFeatureKind.JumpPad or MapFeatureKind.Teleporter or MapFeatureKind.Warpzone)) continue;
            if (f.Exit == Vector3.Zero) continue;
            if (!field.TryCell(f.Exit, out int ex, out int ey)) continue;

            int dest = SpanUnderStatic(field, index, ex, ey, f.Exit.Z);
            if (dest < 0) continue;

            float cost = WarpBaseCost + f.TransitTime * WarpSpeedEquivalent;
            if (!links.IntoDest.TryGetValue(dest, out var sources))
                links.IntoDest[dest] = sources = new List<(int, float)>();

            for (float wy = f.Mins.Y; wy <= f.Maxs.Y + NavField.CellSize; wy += NavField.CellSize)
            {
                for (float wx = f.Mins.X; wx <= f.Maxs.X + NavField.CellSize; wx += NavField.CellSize)
                {
                    if (!field.TryCell(new Vector3(wx, wy, f.Centre.Z), out int cx, out int cy)) continue;
                    ReadOnlySpan<FloorSpan> col = field.Column(cx, cy);
                    for (int t = 0; t < col.Length; t++)
                    {
                        if (((NavContent)col[t].Content & NavContent.Standable) == 0) continue;
                        if (col[t].FloorZ < f.Mins.Z - WarpVolumeSlack) continue;
                        if (col[t].FloorZ > f.Maxs.Z + WarpVolumeSlack) continue;
                        int src = index.Start[cy * field.Width + cx] + t;
                        if (src != dest) sources.Add((src, cost));
                    }
                }
            }
            if (sources.Count == 0) links.IntoDest.Remove(dest);
        }

        _warpCache.AddOrUpdate(field, links);
        return (links.IntoDest.Count, links.IntoDest.Sum(kv => kv.Value.Count));
    }

    private static int SpanUnderStatic(NavField field, SpanIndex index, int cx, int cy, float z)
    {
        ReadOnlySpan<FloorSpan> col = field.Column(cx, cy);
        float feet = FeetResolution ? z - OriginAboveFloor : z;
        float probe = feet + BotNavigation.StepHeight;
        for (int i = 0; i < col.Length; i++)
            if (col[i].FloorZ <= probe) return index.Start[cy * field.Width + cx] + i;
        return -1;
    }

    /// <summary>
    /// Resolve the deterministic cache key for <see cref="Build"/> on <paramref name="field"/>: the seed
    /// span index and the registered warp-links identity token (null before <see cref="RegisterWarps"/>).
    /// Returns false when <paramref name="goal"/> does not map to a valid span.
    /// </summary>
    internal static bool TryResolveCacheKey(NavField field, Vector3 goal, out int seedSpan, out object? warpToken, out int totalSpans)
    {
        SpanIndex index = _indexCache.GetValue(field, static f => new SpanIndex(f));
        totalSpans = index.Total;
        _warpCache.TryGetValue(field, out WarpLinks? warps);
        warpToken = warps is not null && warps.IntoDest.Count > 0 ? warps : null;
        if (totalSpans == 0 || !field.TryCell(goal, out int gx, out int gy))
        {
            seedSpan = -1;
            return false;
        }
        seedSpan = SpanUnderStatic(field, index, gx, gy, goal.Z);
        return seedSpan >= 0;
    }

    /// <summary>
    /// Build the distance field for one goal position, optionally reusing caller-supplied distance and
    /// next-hop parent buffers to avoid Large Object Heap allocations on repeated probes.
    /// </summary>
    public static NavDistanceField Build(NavField field, Vector3 goal, float[]? reuse = null, int[]? reuseNext = null)
    {
        SpanIndex index = _indexCache.GetValue(field, static f => new SpanIndex(f));
        int total = index.Total;

        float[] dist = reuse is not null && reuse.Length >= total ? reuse : new float[total];
        int[] nextSpan = reuseNext is not null && reuseNext.Length >= total ? reuseNext : new int[total];
        if (total > 0)
        {
            dist.AsSpan(0, total).Fill(Unreachable);
            nextSpan.AsSpan(0, total).Fill(-1);
        }

        var result = new NavDistanceField(field, index, dist, nextSpan) { Goal = goal };
        if (total == 0) return result;

        if (!field.TryCell(goal, out int gx, out int gy)) return result;
        int seed = result.SpanIndexUnder(gx, gy, goal.Z, enforceSameLayer: true);
        if (seed < 0)
            seed = result.SpanIndexUnder(gx, gy, goal.Z, enforceSameLayer: false);
        if (seed < 0) return result;

        dist[seed] = 0f;
        nextSpan[seed] = -1;

        FloatMinHeap heap = t_heap ??= new FloatMinHeap(Math.Max(256, total / 4));
        heap.Clear();
        heap.Enqueue(seed, 0f);

        _warpCache.TryGetValue(field, out WarpLinks? warps);
        if (warps is not null && warps.IntoDest.Count == 0) warps = null;

        int[] edgeOffset = index.EdgeOffset;
        int[] edgePred = index.EdgePred;
        float[] edgeCost = index.EdgeCost;

        int reached = 0;
        while (heap.TryDequeue(out int cur, out float d))
        {
            if (d > dist[cur]) continue;
            reached++;

            if (warps is not null && warps.IntoDest.TryGetValue(cur, out var riders))
            {
                for (int ri = 0; ri < riders.Count; ri++)
                {
                    (int src, float cost) = riders[ri];
                    float nd = d + cost;
                    if (nd < dist[src])
                    {
                        dist[src] = nd;
                        nextSpan[src] = cur;
                        heap.Enqueue(src, nd);
                    }
                }
            }

            int edgeEnd = edgeOffset[cur + 1];
            for (int e = edgeOffset[cur]; e < edgeEnd; e++)
            {
                int ni = edgePred[e];
                float nd = d + edgeCost[e];
                if (nd < dist[ni])
                {
                    dist[ni] = nd;
                    nextSpan[ni] = cur;
                    heap.Enqueue(ni, nd);
                }
            }
        }

        result.ReachedSpans = reached;
        return result;
    }

    /// <summary>Geodesic distance from <paramref name="world"/> to the goal, or <see cref="Unreachable"/>.</summary>
    public float DistanceAt(Vector3 world)
    {
        if (!_field.TryCell(world, out int cx, out int cy)) return Unreachable;
        int idx = SpanIndexUnder(cx, cy, world.Z);
        return idx < 0 ? Unreachable : _dist[idx];
    }

    /// <summary>Fast-path lookup when the caller has already resolved the cell and its column span.</summary>
    internal float DistanceAtCell(int cx, int cy, ReadOnlySpan<FloorSpan> col, float z)
    {
        int c = cy * _field.Width + cx;
        float feet = FeetResolution ? z - OriginAboveFloor : z;
        float probe = feet + BotNavigation.StepHeight;
        float originOffset = FeetResolution ? OriginAboveFloor : 0f;
        for (int i = 0; i < col.Length; i++)
        {
            if (col[i].FloorZ <= probe)
            {
                if (MathF.Abs(col[i].FloorZ + originOffset - z) > BotNavigation.JumpStepHeight)
                    return Unreachable;
                return _dist[_index.Start[c] + i];
            }
        }
        return Unreachable;
    }

    /// <summary>
    /// Whether a route exists from <paramref name="from"/> to the goal this field was built for.
    /// </summary>
    public bool IsReachable(Vector3 from)
    {
        if (!_field.TryCell(from, out int cx, out int cy)) return false;
        int rawIdx = SpanIndexUnder(cx, cy, from.Z, enforceSameLayer: true);
        if (rawIdx >= 0 && _dist[rawIdx] < Unreachable) return true;
        if (!PocketTolerantReach) return false;
        return TryFindNearbyReachableSameLayerSpan(from, cx, cy, out _);
    }

    /// <summary>Set false to restore the single-cell reachability test, for A/B.</summary>
    public static bool PocketTolerantReach = true;

    /// <summary>How far a body's origin sits above the surface it rests on: 24 qu, from the player hull.</summary>
    public static readonly float OriginAboveFloor = -SpawnSystem.PlayerMins.Z;

    /// <summary>Set false to restore the pre-S6 resolution, for A/B.</summary>
    public static bool FeetResolution = true;

    private int SpanIndexUnder(int cx, int cy, float z, bool enforceSameLayer = true)
    {
        int c = cy * _field.Width + cx;
        ReadOnlySpan<FloorSpan> col = _field.Column(cx, cy);
        float feet = FeetResolution ? z - OriginAboveFloor : z;
        float probe = feet + BotNavigation.StepHeight;
        float originOffset = FeetResolution ? OriginAboveFloor : 0f;
        for (int i = 0; i < col.Length; i++)
        {
            if (col[i].FloorZ <= probe)
            {
                if (enforceSameLayer && MathF.Abs(col[i].FloorZ + originOffset - z) > BotNavigation.JumpStepHeight)
                    return -1;
                return _index.Start[c] + i;
            }
        }
        return -1;
    }

    // Distance threshold above which a parent hop is a warp/pad transit rather than a foot/jump step.
    private const float TransitHopDistSq = (MaxJumpCells * NavField.CellSize * 1.5f) * (MaxJumpCells * NavField.CellSize * 1.5f);

    /// <summary>
    /// Verify clear line-of-sight, passable corridor clearance, and continuous walkable floor between
    /// <paramref name="origin"/> and a candidate 3x3 recovery span <paramref name="candPos"/> so pocket
    /// recovery never points straight through a solid wall or across a pit/lava gap.
    /// </summary>
    private bool HasNeighborRecoveryClearance(Vector3 origin, Vector3 candPos)
    {
        Vector3 delta = candPos - origin;
        float horizSq = delta.X * delta.X + delta.Y * delta.Y;

        if (horizSq < 4f)
        {
            if (Api.Services is null || MathF.Abs(delta.Z) <= 2f)
                return true;
            TraceResult vTr = Api.Trace.Trace(origin, Vector3.Zero, Vector3.Zero, candPos, MoveFilter.NoMonsters, null);
            return !vTr.StartSolid && !vTr.AllSolid && vTr.Fraction >= 0.999f;
        }

        bool originAlreadyHarmful = _field.TrySampleBelow(origin, out FloorSpan origSpan)
            && origSpan.Has(NavContent.Harmful);
        float maxZ = MathF.Max(origin.Z, candPos.Z);
        float horizDist = MathF.Sqrt(horizSq);
        int floorSamples = horizDist > 48f ? 2 : 1;

        for (int s = 1; s <= floorSamples; s++)
        {
            float t = s / (float)(floorSamples + 1);
            Vector3 mid = Vector3.Lerp(origin, candPos, t);
            if (!_field.TrySampleBelow(new Vector3(mid.X, mid.Y, maxZ), out FloorSpan midSpan)
                || !midSpan.Has(NavContent.Standable)
                || midSpan.Has(NavContent.Lethal | NavContent.Void)
                || (!originAlreadyHarmful && midSpan.Has(NavContent.Harmful))
                || MathF.Abs(midSpan.FloorZ + OriginAboveFloor - origin.Z) > BotNavigation.JumpStepHeight)
            {
                return false;
            }
        }

        if (Api.Services is null)
            return true;

        // 1. Unobstructed LOS at origin and torso (+16 qu) heights rejects solid walls/partitions.
        TraceResult losLow = Api.Trace.Trace(origin, Vector3.Zero, Vector3.Zero, candPos, MoveFilter.NoMonsters, null);
        if (losLow.StartSolid || losLow.AllSolid || losLow.Fraction < 0.999f)
            return false;

        Vector3 torsoOffset = new(0f, 0f, 16f);
        TraceResult losHigh = Api.Trace.Trace(origin + torsoOffset, Vector3.Zero, Vector3.Zero,
            candPos + torsoOffset, MoveFilter.NoMonsters, null);
        if (losHigh.StartSolid || losHigh.AllSolid || losHigh.Fraction < 0.999f)
            return false;

        // 2. Clearance box sweep (24x24x40) rejects narrow cracks/slits through walls while tolerating corner contact.
        var clearMins = new Vector3(-12f, -12f, -16f);
        var clearMaxs = new Vector3(12f, 12f, 24f);
        Vector3 sweepStart = new(origin.X, origin.Y, maxZ + 8f);
        Vector3 sweepEnd = new(candPos.X, candPos.Y, maxZ + 8f);
        TraceResult sweep = Api.Trace.Trace(sweepStart, clearMins, clearMaxs, sweepEnd, MoveFilter.NoMonsters, null);
        if (sweep.StartSolid)
        {
            sweepStart = new Vector3(origin.X, origin.Y, maxZ);
            sweepEnd = new Vector3(candPos.X, candPos.Y, maxZ);
            sweep = Api.Trace.Trace(sweepStart, clearMins, clearMaxs, sweepEnd, MoveFilter.NoMonsters, null);
        }
        if (sweep.StartSolid || sweep.AllSolid || sweep.Fraction < 0.999f)
            return false;

        // 3. Physical downward floor & liquid probes at midpoint(s) reject pits, voids, and lava trenches.
        for (int s = 1; s <= floorSamples; s++)
        {
            float t = s / (float)(floorSamples + 1);
            Vector3 mid = Vector3.Lerp(origin, candPos, t);
            Vector3 downStart = new(mid.X, mid.Y, maxZ + 8f);
            Vector3 downEnd = new(mid.X, mid.Y, maxZ - 88f);
            TraceResult down = Api.Trace.Trace(downStart, Vector3.Zero, Vector3.Zero, downEnd, MoveFilter.NoMonsters, null);
            if (down.StartSolid || down.AllSolid || down.Fraction >= 1f || down.PlaneNormal.Z <= 0.7f)
                return false;
            if ((down.DpHitContents & (SuperContents.Lava | SuperContents.Sky)) != 0)
                return false;
            if (!originAlreadyHarmful && (down.DpHitContents & SuperContents.Slime) != 0)
                return false;
            if (MathF.Abs(down.EndPos.Z + OriginAboveFloor - origin.Z) > BotNavigation.JumpStepHeight)
                return false;
            int pc = Api.Trace.PointContents(down.EndPos + new Vector3(0f, 0f, 4f));
            if ((pc & (SuperContents.Lava | SuperContents.Sky)) != 0)
                return false;
            if (!originAlreadyHarmful && (pc & SuperContents.Slime) != 0)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Find the closest reachable, standable, same-layer (<c>|dz| &lt;= JumpStepHeight</c>), LOS/clearance-verified
    /// span in the 3x3 cell neighborhood around <paramref name="origin"/> when the exact cell/span is unreachable.
    /// </summary>
    private bool TryFindNearbyReachableSameLayerSpan(Vector3 origin, int cx, int cy, out int bestSpanIdx)
    {
        bestSpanIdx = -1;
        float bestMetric = float.MaxValue;
        float bestRouteDist = float.MaxValue;
        int w = _field.Width, h = _field.Height;

        for (int dy = -1; dy <= 1; dy++)
        {
            int ny = cy + dy;
            if ((uint)ny >= (uint)h) continue;
            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = cx + dx;
                if ((uint)nx >= (uint)w) continue;
                int c = ny * w + nx;
                int colStart = _index.Start[c];
                ReadOnlySpan<FloorSpan> col = _field.Column(nx, ny);
                for (int i = 0; i < col.Length; i++)
                {
                    if (!col[i].Has(NavContent.Standable)) continue;
                    if (col[i].Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)) continue;
                    int idx = colStart + i;
                    float d = _dist[idx];
                    if (d >= Unreachable) continue;
                    float posZ = col[i].FloorZ + OriginAboveFloor;
                    float dz = MathF.Abs(posZ - origin.Z);
                    if (dz > BotNavigation.JumpStepHeight) continue;
                    float ox = _index.FlatWorldX[idx] - origin.X;
                    float oy = _index.FlatWorldY[idx] - origin.Y;
                    float metric = ox * ox + oy * oy + dz * dz * 4f;
                    if (metric < bestMetric - 1e-3f || (MathF.Abs(metric - bestMetric) <= 1e-3f && d < bestRouteDist))
                    {
                        var candPos = new Vector3(_index.FlatWorldX[idx], _index.FlatWorldY[idx], posZ);
                        if (!HasNeighborRecoveryClearance(origin, candPos))
                            continue;
                        bestMetric = metric;
                        bestRouteDist = d;
                        bestSpanIdx = idx;
                    }
                }
            }
        }
        return bestSpanIdx >= 0;
    }

    /// <summary>
    /// Wave 10 F1a: when an airborne bot is &gt; <see cref="BotNavigation.JumpStepHeight"/> above the floor
    /// (jump arc or jump-pad flight) and same-layer start + 3x3 pocket recovery both fail, trace straight down
    /// with the standing player hull (<see cref="SpawnSystem.PlayerMins"/>/<see cref="SpawnSystem.PlayerMaxs"/>)
    /// to locate the hull-verified unobstructed landing floor directly below <paramref name="origin"/>.
    /// Rejects intervening solid upper decks (trace stops at upper deck), steep slopes (&lt; 0.7 normal Z),
    /// void/sky drops, and lava/slime/harmful surfaces. Used ONLY for airborne corridor/ribbon guidance.
    /// </summary>
    private bool TryResolveAirborneLandingSpan(Vector3 origin, int cx, int cy,
        out int startIdx, out Vector3 startPos, out float distHere)
    {
        startIdx = -1;
        startPos = origin;
        distHere = Unreachable;

        if (Api.Services is not null)
        {
            Vector3 mins = SpawnSystem.PlayerMins;
            Vector3 maxs = SpawnSystem.PlayerMaxs;
            Vector3 downEnd = new(origin.X, origin.Y, origin.Z - 2048f);
            TraceResult tr = Api.Trace.Trace(origin, mins, maxs, downEnd, MoveFilter.NoMonsters, null);
            if (tr.StartSolid || tr.AllSolid || tr.Fraction >= 1f || tr.PlaneNormal.Z < 0.7f)
                return false;
            if ((tr.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;

            Vector3 landingPos = tr.EndPos;
            int pcFeet = Api.Trace.PointContents(new Vector3(landingPos.X, landingPos.Y, landingPos.Z + mins.Z + 4f));
            int pcBody = Api.Trace.PointContents(landingPos);
            if (((pcFeet | pcBody) & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;

            int directIdx = SpanIndexUnder(cx, cy, landingPos.Z, enforceSameLayer: true);
            if (directIdx >= 0 && _dist[directIdx] < Unreachable)
            {
                FloorSpan sp = _field.SpanAt(directIdx);
                if (sp.Has(NavContent.Standable) && !sp.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void))
                {
                    startIdx = directIdx;
                    startPos = landingPos;
                    distHere = _dist[directIdx];
                    return true;
                }
            }

            if (PocketTolerantReach && TryFindNearbyReachableSameLayerSpan(landingPos, cx, cy, out int nearIdx))
            {
                startIdx = nearIdx;
                startPos = new Vector3(_index.FlatWorldX[nearIdx], _index.FlatWorldY[nearIdx],
                    _index.FlatFloorZ[nearIdx] + OriginAboveFloor);
                distHere = _dist[nearIdx];
                return true;
            }
            return false;
        }

        // Geometry-only fallback when Api.Services is null: inspect ONLY the highest baked span directly
        // below origin.Z so an unreachable intervening upper deck still blocks lower-floor leakage.
        int topIdx = SpanIndexUnder(cx, cy, origin.Z, enforceSameLayer: false);
        if (topIdx < 0)
            return false;
        FloorSpan topSpan = _field.SpanAt(topIdx);
        if (!topSpan.Has(NavContent.Standable) || topSpan.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void))
            return false;

        Vector3 topPos = new(origin.X, origin.Y, _index.FlatFloorZ[topIdx] + OriginAboveFloor);
        if (_dist[topIdx] < Unreachable)
        {
            startIdx = topIdx;
            startPos = topPos;
            distHere = _dist[topIdx];
            return true;
        }
        if (PocketTolerantReach && TryFindNearbyReachableSameLayerSpan(topPos, cx, cy, out int fallbackNearIdx))
        {
            startIdx = fallbackNearIdx;
            startPos = new Vector3(_index.FlatWorldX[fallbackNearIdx], _index.FlatWorldY[fallbackNearIdx],
                _index.FlatFloorZ[fallbackNearIdx] + OriginAboveFloor);
            distHere = _dist[fallbackNearIdx];
            return true;
        }
        return false;
    }

    private bool TryResolveStartSpan(Vector3 origin, int cx, int cy, bool isAirborne,
        out int startIdx, out Vector3 startPos, out float rawDistHere, out bool airborneResolved)
    {
        airborneResolved = false;
        int rawIdx = SpanIndexUnder(cx, cy, origin.Z, enforceSameLayer: true);
        rawDistHere = rawIdx < 0 ? Unreachable : _dist[rawIdx];
        if (rawIdx >= 0 && rawDistHere < Unreachable)
        {
            startIdx = rawIdx;
            startPos = origin;
            return true;
        }

        startIdx = -1;
        startPos = origin;
        if (PocketTolerantReach && TryFindNearbyReachableSameLayerSpan(origin, cx, cy, out int nearIdx))
        {
            startIdx = nearIdx;
            startPos = new Vector3(_index.FlatWorldX[nearIdx], _index.FlatWorldY[nearIdx],
                _index.FlatFloorZ[nearIdx] + OriginAboveFloor);
            return true;
        }

        if (isAirborne && TryResolveAirborneLandingSpan(origin, cx, cy, out int landIdx, out Vector3 landPos, out float landDist))
        {
            startIdx = landIdx;
            startPos = landPos;
            rawDistHere = landDist;
            airborneResolved = true;
            return true;
        }
        return false;
    }

    private static float InitialWalkTravel(Vector3 origin, Vector3 startPos, bool airborneResolved)
    {
        if (startPos == origin) return 0f;
        if (airborneResolved)
        {
            float dx = startPos.X - origin.X;
            float dy = startPos.Y - origin.Y;
            return MathF.Sqrt(dx * dx + dy * dy);
        }
        return (startPos - origin).Length();
    }

    /// <summary>
    /// Follow verified shortest-path parent pointers from <paramref name="from"/> and return the point roughly
    /// <paramref name="lookahead"/> Quake units along the route to the goal. O(1) per hop, cycle-free, and
    /// follows jump-pad, teleporter, and warpzone links without multi-floor jumps or oscillation.
    /// </summary>
    public Vector3 PointAlongRoute(Vector3 from, float lookahead)
    {
        if (!_field.TryCell(from, out int cx, out int cy)) return from;
        if (!TryResolveStartSpan(from, cx, cy, isAirborne: false, out int curIdx, out Vector3 startPos, out _, out _))
            return from;

        float initTravel = startPos == from ? 0f : (startPos - from).Length();
        if (initTravel >= lookahead) return startPos;
        return WalkFromSpan(startPos, curIdx, lookahead - initTravel, out _);
    }

    /// <summary>
    /// Fused corridor + route ribbon walk: resolves <c>TryCell</c>/<c>SpanIndexUnder</c> once at
    /// <paramref name="origin"/>, shares the initial walk prefix between the first ribbon sample and
    /// <paramref name="corridorNear"/>, and chains subsequent hops directly from cached span indices
    /// with exact multi-span equivalence to repeated <see cref="PointAlongRoute"/> calls.
    /// When <paramref name="isAirborne"/> is true, falls back to hull-verified unobstructed landing-floor
    /// guidance if same-layer and 3x3 pocket resolution both fail.
    /// </summary>
    public void SampleCorridorAndRibbon(Vector3 origin, float corridorDist, float ribbonSpacing,
        Span<Vector3> ribbonPoints, Span<float> ribbonHazards,
        out Vector3 corridorNear, out Vector3 corridorFar, out float distanceHere,
        bool isAirborne = false)
    {
        if (!_field.TryCell(origin, out int cx, out int cy))
        {
            distanceHere = Unreachable;
            corridorNear = origin;
            corridorFar = origin;
            float h0 = _field.TrySampleBelow(origin, out FloorSpan s0) ? NavField.HazardScore(s0) : 0f;
            ribbonPoints.Fill(origin);
            ribbonHazards.Fill(h0);
            return;
        }

        if (!TryResolveStartSpan(origin, cx, cy, isAirborne, out int startIdx, out Vector3 startPos,
                out float rawDistHere, out bool airborneResolved))
        {
            distanceHere = rawDistHere;
            corridorNear = origin;
            corridorFar = origin;
            float h0 = _field.TrySampleBelow(origin, out FloorSpan s0) ? NavField.HazardScore(s0) : 0f;
            ribbonPoints.Fill(origin);
            ribbonHazards.Fill(h0);
            return;
        }

        distanceHere = rawDistHere;

        // Shared first walk: capture Ribbon[0] at ribbonSpacing and CorridorNear at corridorDist in one pass.
        float[] flatWorldX = _index.FlatWorldX;
        float[] flatWorldY = _index.FlatWorldY;
        short[] flatFloorZ = _index.FlatFloorZ;
        int[] nextSpan = _nextSpan;

        float maxWalk = MathF.Max(corridorDist, ribbonSpacing);
        float travelled = InitialWalkTravel(origin, startPos, airborneResolved);
        Vector3 cur = startPos;
        int curIdx = startIdx;
        int steps = 0;

        bool gotR0 = travelled >= ribbonSpacing;
        Vector3 r0 = startPos;
        int r0Idx = startIdx;
        bool gotNear = travelled >= corridorDist;
        Vector3 near = startPos;
        int nearIdx = startIdx;

        while (travelled < maxWalk && steps++ < 96)
        {
            int nxt = nextSpan[curIdx];
            if (nxt < 0) break;

            var next = new Vector3(flatWorldX[nxt], flatWorldY[nxt], flatFloorZ[nxt] + OriginAboveFloor);

            float stepSq = (next - cur).LengthSquared();
            if (travelled > 0f && stepSq > TransitHopDistSq) break;

            travelled += MathF.Sqrt(stepSq);
            cur = next;
            curIdx = nxt;

            if (!gotR0 && travelled >= ribbonSpacing)
            {
                r0 = cur;
                r0Idx = curIdx;
                gotR0 = true;
            }
            if (!gotNear && travelled >= corridorDist)
            {
                near = cur;
                nearIdx = curIdx;
                gotNear = true;
            }
        }

        if (!gotR0) { r0 = cur; r0Idx = curIdx; }
        if (!gotNear) { near = cur; nearIdx = curIdx; }

        corridorNear = near;
        int nearResolved = ResolveChainedSpan(nearIdx, near);
        corridorFar = nearResolved >= 0 && _dist[nearResolved] < Unreachable
            ? WalkFromSpan(near, nearResolved, corridorDist, out _)
            : near;

        if (ribbonPoints.Length > 0)
        {
            ribbonPoints[0] = r0;
            ribbonHazards[0] = HazardAtSample(r0, r0Idx);
            Vector3 rp = r0;
            int rIdx = r0Idx;
            for (int i = 1; i < ribbonPoints.Length; i++)
            {
                int resolved = ResolveChainedSpan(rIdx, rp);
                if (resolved >= 0 && _dist[resolved] < Unreachable)
                    rp = WalkFromSpan(rp, resolved, ribbonSpacing, out rIdx);
                ribbonPoints[i] = rp;
                ribbonHazards[i] = HazardAtSample(rp, rIdx);
            }
        }
    }

    /// <summary>
    /// Default physical touch radius (qu) at which composite cross-leg lookahead transitions into the next
    /// leg's distance field rather than waiting for the exact zero-distance seed span (Finding #6).
    /// </summary>
    public const float CompositeTransitionRadius = 96f;

    /// <summary>
    /// Composite cross-leg corridor + route ribbon walk (Wave 7 D4 / S11). Walks along the current leg
    /// (<c>this</c>) in a single continuous arc-length pass, interpolating smoothly along normal segments to
    /// exact <paramref name="ribbonSpacing"/> / <paramref name="corridorDist"/> arc lengths, handling
    /// transit hops (<c>&gt; 480 qu</c>) without stalling, and transitioning into <paramref name="nextRoute"/>
    /// at the physical checkpoint touch radius rather than only at the seed span. Keeps
    /// <paramref name="distanceHere"/> anchored to the current mandatory leg and delegates straight to
    /// <see cref="SampleCorridorAndRibbon"/> when <paramref name="nextRoute"/> is null.
    /// </summary>
    public void SampleCompositeCorridorAndRibbon(Vector3 origin, NavDistanceField? nextRoute,
        float corridorDist, float ribbonSpacing,
        Span<Vector3> ribbonPoints, Span<float> ribbonHazards,
        out Vector3 corridorNear, out Vector3 corridorFar, out float distanceHere,
        bool isAirborne = false)
        => SampleCompositeCorridorAndRibbon(origin, nextRoute, corridorDist, ribbonSpacing,
            CompositeTransitionRadius, ribbonPoints, ribbonHazards,
            out corridorNear, out corridorFar, out distanceHere, isAirborne);

    /// <inheritdoc cref="SampleCompositeCorridorAndRibbon(Vector3, NavDistanceField?, float, float, Span{Vector3}, Span{float}, out Vector3, out Vector3, out float, bool)"/>
    public void SampleCompositeCorridorAndRibbon(Vector3 origin, NavDistanceField? nextRoute,
        float corridorDist, float ribbonSpacing, float transitionRadius,
        Span<Vector3> ribbonPoints, Span<float> ribbonHazards,
        out Vector3 corridorNear, out Vector3 corridorFar, out float distanceHere,
        bool isAirborne = false)
    {
        if (nextRoute is null)
        {
            SampleCorridorAndRibbon(origin, corridorDist, ribbonSpacing, ribbonPoints, ribbonHazards,
                out corridorNear, out corridorFar, out distanceHere, isAirborne);
            return;
        }

        if (!_field.TryCell(origin, out int cx, out int cy))
        {
            distanceHere = Unreachable;
            corridorNear = origin;
            corridorFar = origin;
            float h0 = _field.TrySampleBelow(origin, out FloorSpan s0) ? NavField.HazardScore(s0) : 0f;
            ribbonPoints.Fill(origin);
            ribbonHazards.Fill(h0);
            return;
        }

        if (!TryResolveStartSpan(origin, cx, cy, isAirborne, out int startIdx, out Vector3 startPos,
                out float rawDistHere, out bool airborneResolved))
        {
            distanceHere = rawDistHere;
            corridorNear = origin;
            corridorFar = origin;
            float h0 = _field.TrySampleBelow(origin, out FloorSpan s0) ? NavField.HazardScore(s0) : 0f;
            ribbonPoints.Fill(origin);
            ribbonHazards.Fill(h0);
            return;
        }

        distanceHere = rawDistHere;

        NavDistanceField active = this;
        bool switched = false;
        int curIdx = startIdx;
        Vector3 cur = startPos;
        float travelled = InitialWalkTravel(origin, startPos, airborneResolved);

        bool gotNear = travelled >= corridorDist;
        bool gotFar = travelled >= corridorDist * 2f;
        corridorNear = startPos;
        corridorFar = startPos;

        int nextRibbon = 0;
        float farDist = corridorDist * 2f;
        float safeSpacing = MathF.Max(1f, ribbonSpacing);
        float maxTarget = MathF.Max(farDist, ribbonPoints.Length * safeSpacing);
        while (nextRibbon < ribbonPoints.Length && travelled >= (nextRibbon + 1) * safeSpacing)
        {
            ribbonPoints[nextRibbon] = startPos;
            ribbonHazards[nextRibbon] = active.HazardAtSample(startPos, startIdx);
            nextRibbon++;
        }
        int steps = 0;

        while (travelled < maxTarget && steps++ < 256)
        {
            // Transition smoothly into nextRoute ONLY when physically inside the checkpoint touch volume
            // (3D Euclidean radius + |dz| <= 48 qu + clear LOS) so exhausted seeds or off-layer/walled
            // cells never veer off prematurely, and defer premature cliff drops (> 128 qu) until the seed.
            bool withinTouchAndLayer = (cur - active.Goal).LengthSquared() <= transitionRadius * transitionRadius
                && MathF.Abs(cur.Z - active.Goal.Z) <= 48f;
            bool atSeed = active._nextSpan[curIdx] < 0;
            if (!switched && !ReferenceEquals(active, nextRoute) && withinTouchAndLayer
                && HasCompositeCheckpointLos(cur, active.Goal)
                && TrySwitchCompositeField(nextRoute, cur, out int switchedIdx))
            {
                bool abruptDrop = false;
                if (!atSeed)
                {
                    int nextHop = nextRoute._nextSpan[switchedIdx];
                    if (nextHop >= 0)
                    {
                        float nextHopZ = nextRoute._index.FlatFloorZ[nextHop] + OriginAboveFloor;
                        if (nextHopZ - cur.Z < -128f)
                            abruptDrop = true;
                    }
                }
                if (!abruptDrop)
                {
                    active = nextRoute;
                    curIdx = switchedIdx;
                    switched = true;
                }
            }

            int nxt = active._nextSpan[curIdx];
            if (nxt < 0)
            {
                if (!switched && !ReferenceEquals(active, nextRoute)
                    && (cur - active.Goal).LengthSquared() <= transitionRadius * transitionRadius
                    && MathF.Abs(cur.Z - active.Goal.Z) <= 48f
                    && HasCompositeCheckpointLos(cur, active.Goal)
                    && TrySwitchCompositeField(nextRoute, cur, out int switchedIdx2))
                {
                    active = nextRoute;
                    curIdx = switchedIdx2;
                    switched = true;
                    continue;
                }
                break;
            }

            var next = new Vector3(
                active._index.FlatWorldX[nxt],
                active._index.FlatWorldY[nxt],
                active._index.FlatFloorZ[nxt] + OriginAboveFloor);

            Vector3 seg = next - cur;
            float stepSq = seg.LengthSquared();

            if (stepSq > TransitHopDistSq)
            {
                // Transit hop (jump pad / teleporter / warpzone > 480 qu): guide corridorNear into the
                // entrance when we have already walked up to it, then advance across the transit exit
                // without interpolating through solid walls or breaking the remaining ribbon walk.
                if (!gotNear && travelled >= 32f && travelled < corridorDist)
                {
                    corridorNear = cur;
                    gotNear = true;
                }

                cur = next;
                curIdx = nxt;

                float nextRibbonArc = (nextRibbon + 1) * safeSpacing;
                float hopEnd = MathF.Max(travelled + safeSpacing, nextRibbonArc);
                if (!gotNear && hopEnd >= corridorDist)
                {
                    corridorNear = cur;
                    gotNear = true;
                }
                if (!gotFar && hopEnd >= farDist)
                {
                    corridorFar = cur;
                    gotFar = true;
                }
                if (nextRibbon < ribbonPoints.Length)
                {
                    ribbonPoints[nextRibbon] = cur;
                    ribbonHazards[nextRibbon] = active.HazardAtSample(cur, curIdx);
                    nextRibbon++;
                }
                travelled = hopEnd;
                continue;
            }

            float stepLen = MathF.Sqrt(stepSq);
            if (stepLen < 1e-4f)
            {
                cur = next;
                curIdx = nxt;
                continue;
            }

            float segEnd = travelled + stepLen;

            if (!gotNear && segEnd >= corridorDist)
            {
                float t = (corridorDist - travelled) / stepLen;
                corridorNear = cur + seg * t;
                gotNear = true;
            }
            if (!gotFar && segEnd >= farDist)
            {
                float t = (farDist - travelled) / stepLen;
                corridorFar = cur + seg * t;
                gotFar = true;
            }
            while (nextRibbon < ribbonPoints.Length)
            {
                float targetArc = (nextRibbon + 1) * safeSpacing;
                if (segEnd < targetArc) break;
                float t = (targetArc - travelled) / stepLen;
                Vector3 pt = cur + seg * t;
                ribbonPoints[nextRibbon] = pt;
                ribbonHazards[nextRibbon] = active.HazardAtSample(pt, t < 0.5f ? curIdx : nxt);
                nextRibbon++;
            }

            travelled = segEnd;
            cur = next;
            curIdx = nxt;
        }

        if (!gotNear) corridorNear = cur;
        if (!gotFar) corridorFar = cur;
        if (nextRibbon < ribbonPoints.Length)
        {
            float endHazard = curIdx >= 0
                ? active.HazardAtSample(cur, curIdx)
                : (active._field.TrySampleBelow(cur, out FloorSpan sEnd) ? NavField.HazardScore(sEnd) : 0f);
            for (int j = nextRibbon; j < ribbonPoints.Length; j++)
            {
                ribbonPoints[j] = cur;
                ribbonHazards[j] = endHazard;
            }
        }
    }

    private static bool HasCompositeCheckpointLos(Vector3 cur, Vector3 goal)
    {
        if (VortexArena.Common.Services.Api.Services is null)
            return true;
        if ((goal - cur).LengthSquared() <= 4f)
            return true;
        var trOrigin = VortexArena.Common.Services.Api.Trace.Trace(
            cur, Vector3.Zero, Vector3.Zero, goal, VortexArena.Common.Framework.MoveFilter.NoMonsters, null);
        if (!trOrigin.StartSolid && !trOrigin.AllSolid && trOrigin.Fraction >= 0.99f)
            return true;
        Vector3 eye = new(0f, 0f, 24f);
        var trEye = VortexArena.Common.Services.Api.Trace.Trace(
            cur + eye, Vector3.Zero, Vector3.Zero, goal + eye, VortexArena.Common.Framework.MoveFilter.NoMonsters, null);
        return !trEye.StartSolid && !trEye.AllSolid && trEye.Fraction >= 0.99f;
    }

    private static bool TrySwitchCompositeField(NavDistanceField nextField, Vector3 at, out int switchedIdx)
    {
        switchedIdx = -1;
        if (!nextField._field.TryCell(at, out int ncx, out int ncy))
            return false;
        int idx = nextField.SpanIndexUnder(ncx, ncy, at.Z);
        if (idx >= 0 && nextField._dist[idx] < Unreachable
            && MathF.Abs(nextField._index.FlatFloorZ[idx] + OriginAboveFloor - at.Z) <= BotNavigation.JumpStepHeight)
        {
            switchedIdx = idx;
            return true;
        }
        if (PocketTolerantReach && nextField.TryFindNearbyReachableSameLayerSpan(at, ncx, ncy, out int nearIdx))
        {
            switchedIdx = nearIdx;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Fused route-ribbon sampler for callers that did not precompute the ribbon alongside the corridor
    /// (e.g. live match play). Resolves <c>TryCell</c>/<c>SpanIndexUnder</c> once at <paramref name="origin"/>.
    /// </summary>
    public void SampleRouteRibbon(Vector3 origin, float spacing, Span<Vector3> ribbonPoints, Span<float> ribbonHazards,
        bool isAirborne = false)
    {
        if (ribbonPoints.Length == 0) return;
        if (!_field.TryCell(origin, out int cx, out int cy))
        {
            float h0 = _field.TrySampleBelow(origin, out FloorSpan s0) ? NavField.HazardScore(s0) : 0f;
            ribbonPoints.Fill(origin);
            ribbonHazards.Fill(h0);
            return;
        }
        if (!TryResolveStartSpan(origin, cx, cy, isAirborne, out int curIdx, out Vector3 startPos, out _, out bool airborneResolved))
        {
            float h0 = _field.TrySampleBelow(origin, out FloorSpan s0) ? NavField.HazardScore(s0) : 0f;
            ribbonPoints.Fill(origin);
            ribbonHazards.Fill(h0);
            return;
        }

        Vector3 rp = startPos;
        float firstRemaining = MathF.Max(0f, spacing - InitialWalkTravel(origin, startPos, airborneResolved));
        for (int i = 0; i < ribbonPoints.Length; i++)
        {
            if (i > 0)
            {
                curIdx = ResolveChainedSpan(curIdx, rp);
                if (curIdx < 0 || _dist[curIdx] >= Unreachable)
                {
                    float h = _field.TrySampleBelow(rp, out FloorSpan s) ? NavField.HazardScore(s) : 0f;
                    for (int j = i; j < ribbonPoints.Length; j++)
                    {
                        ribbonPoints[j] = rp;
                        ribbonHazards[j] = h;
                    }
                    return;
                }
            }
            float stepDist = i == 0 ? firstRemaining : spacing;
            if (stepDist > 0f)
                rp = WalkFromSpan(rp, curIdx, stepDist, out curIdx);
            ribbonPoints[i] = rp;
            ribbonHazards[i] = HazardAtSample(rp, curIdx);
        }
    }

    private Vector3 WalkFromSpan(Vector3 from, int curIdx, float lookahead, out int endIdx)
    {
        float[] flatWorldX = _index.FlatWorldX;
        float[] flatWorldY = _index.FlatWorldY;
        short[] flatFloorZ = _index.FlatFloorZ;
        int[] nextSpan = _nextSpan;

        float travelled = 0f;
        Vector3 cur = from;
        int steps = 0;

        while (travelled < lookahead && steps++ < 96)
        {
            int nxt = nextSpan[curIdx];
            if (nxt < 0) break;

            var next = new Vector3(flatWorldX[nxt], flatWorldY[nxt], flatFloorZ[nxt] + OriginAboveFloor);

            float stepSq = (next - cur).LengthSquared();
            // When we have already walked up to a warp/pad entrance, pause at the entrance on this sample so
            // look-ahead aims into the trigger first; the next sample starting at the entrance takes the hop.
            if (travelled > 0f && stepSq > TransitHopDistSq) break;

            travelled += MathF.Sqrt(stepSq);
            cur = next;
            curIdx = nxt;
        }
        endIdx = curIdx;
        return cur;
    }

    // Replicate SpanIndexUnder(cellOf(idx), pos.Z) in O(1) when idx is already the highest matching span.
    private int ResolveChainedSpan(int idx, Vector3 pos)
    {
        int cell = _index.FlatToCell[idx];
        int colStart = _index.Start[cell];
        float feet = FeetResolution ? pos.Z - OriginAboveFloor : pos.Z;
        float probe = feet + BotNavigation.StepHeight;
        short[] floorZ = _index.FlatFloorZ;
        if (idx == colStart)
            return floorZ[idx] <= probe ? idx : -1;
        if (floorZ[idx - 1] > probe && floorZ[idx] <= probe)
            return idx;
        int colEnd = colStart + _index.Count[cell];
        for (int i = colStart; i < colEnd; i++)
            if (floorZ[i] <= probe) return i;
        return -1;
    }

    // Replicate _field.TrySampleBelow(p, out s) ? HazardScore(s) : 0f in O(1) when spanIdx is the top span.
    private float HazardAtSample(Vector3 p, int spanIdx)
    {
        int cell = _index.FlatToCell[spanIdx];
        if (spanIdx == _index.Start[cell] && _index.FlatFloorZ[spanIdx] <= p.Z + BotNavigation.StepHeight)
            return NavField.HazardScore(_field.SpanAt(spanIdx));
        return _field.TrySampleBelow(p, out FloorSpan s) ? NavField.HazardScore(s) : 0f;
    }

    /// <summary>
    /// Every standable span whose distance from the goal falls in [<paramref name="min"/>,
    /// <paramref name="max"/>], as world positions.
    /// </summary>
    public List<Vector3> SpansInRange(float min, float max, int limit = 4096)
    {
        var result = new List<Vector3>();
        for (int y = 0; y < _field.Height && result.Count < limit; y++)
        {
            for (int x = 0; x < _field.Width && result.Count < limit; x++)
            {
                int c = y * _field.Width + x;
                ReadOnlySpan<FloorSpan> col = _field.Column(x, y);
                for (int i = 0; i < col.Length; i++)
                {
                    float d = _dist[_index.Start[c] + i];
                    if (d < min || d > max) continue;
                    if (((NavContent)col[i].Content & NavContent.Standable) == 0) continue;
                    Vector3 centre = _field.CellCentre(x, y);
                    result.Add(new Vector3(centre.X, centre.Y, col[i].FloorZ + 26f));
                    break;
                }
            }
        }
        return result;
    }
}
