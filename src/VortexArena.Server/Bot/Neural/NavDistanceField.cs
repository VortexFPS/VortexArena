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
public sealed partial class NavDistanceField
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

    // Immutable read-only player-collision mover sentinel matching PlayerPhysics (Solid | Body | PlayerClip,
    // thread-safe, 0 B alloc). Used for live NoMonsters reachability, direct-LOS, physical-floor fallback,
    // airborne landing, composite checkpoint LOS, and warp validation traces so PlayerClip barriers block
    // identically to a walking player while WorldOnly static graph traces keep moving submodels passable.
    private static readonly Entity LivePlayerTraceMover = new()
    {
        Solid = Solid.SlideBox,
        DpHitContentsMask = SuperContents.Solid | SuperContents.Body | SuperContents.PlayerClip,
    };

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
            _blasterSteps = _blasterSteps,
        };
    }

    /// <summary>
    /// Goal-independent span index and static CSR reverse-adjacency graph for a <see cref="NavField"/>.
    /// Built once per field and cached weakly so every Dijkstra flood over the field runs a tight sequential
    /// array loop with O(1) span-to-cell mapping and zero per-call geometry scans.
    /// </summary>
    private sealed partial class SpanIndex
    {
        public readonly int[] Start;
        public readonly byte[] Count;
        public readonly int[] FlatToCell;
        public readonly short[] FlatFloorZ;
        // Hull-settled effective floor Z per span (equals raw FlatFloorZ for normal floors, and the
        // player-hull-settled grate top height for slatted/open grates). Built once per graph, 0 B query allocs.
        public readonly float[] SettledFloorZ;
        public readonly float[] FlatWorldX;
        public readonly float[] FlatWorldY;
        public readonly int Total;
        public readonly bool HasAnyWaterSpans;
        // Cached water-surface world Z per span (NaN = unprobed, -Infinity = not a live water column, finite = surface Z).
        // Stores ONLY primitive floats (zero GameWorld/Player/Entity references) inside ConditionalWeakTable<NavField, SpanIndex>.
        private readonly float[]? _waterSurfaceZ;

        // CSR reverse-adjacency: for destination span `cur`, edges [EdgeOffset[cur] .. EdgeOffset[cur + 1])
        // list every predecessor span `pred` that can legally walk/jump/drop FORWARD into `cur`, with cost.
        public readonly int[] EdgeOffset;
        public readonly int[] EdgePred;
        public readonly float[] EdgeCost;

        // Wave 17 G1 graph-validation metadata & cache identity key (zero GameWorld/Entity references;
        // ValidatedWorld only references field.BoundWorld when cached so it adds zero extra retention).
        public readonly bool IsValidated;
        public readonly CollisionWorld? ValidatedWorld;
        public readonly long ValidatedGeometryVersion;
        public readonly ulong ValidatedHurtHash;
        public readonly long ValidatedHurtVersion;
        public readonly double BuildMilliseconds;
        public readonly int AdmittedEdges;
        public readonly int RejectedEdges;

        // Lazily initialized static-world-only TraceService for offline fallback/LOS checks when Api.Services
        // is null. Wraps ValidatedWorld (field.BoundWorld) only: zero Entity references, 0 B hot-path allocs.
        private TraceService? _staticWorldTrace;
        private object? _staticWorldTraceGate;

        public TraceService? GetStaticWorldTrace()
        {
            CollisionWorld? w = ValidatedWorld;
            if (w is null)
                return null;
            TraceService? existing = System.Threading.Volatile.Read(ref _staticWorldTrace);
            if (existing is not null)
                return existing;
            object gate = System.Threading.Volatile.Read(ref _staticWorldTraceGate)
                ?? (System.Threading.Interlocked.CompareExchange(ref _staticWorldTraceGate, new object(), null)
                    ?? System.Threading.Volatile.Read(ref _staticWorldTraceGate)!);
            var created = new TraceService(w) { ConcurrencyGate = gate };
            return System.Threading.Interlocked.CompareExchange(ref _staticWorldTrace, created, null) ?? created;
        }

        private const float MaxJumpClimb = 72f;
        private const float FarJumpClimb = 32f;
        private const float JumpApexHeight = 42.25f; // sv_jumpvelocity=260, sv_gravity=800 -> 260^2 / 1600
        private static readonly float HullHeight = SpawnSystem.PlayerMaxs.Z - SpawnSystem.PlayerMins.Z;

        // Immutable read-only mover sentinels for MoveFilter.WorldOnly static BSP model 0 traces (thread-safe, 0 B alloc).
        // StaticPlayerTraceMover matches PlayerPhysics player-world collision (Solid | PlayerClip) while leaving
        // moving doors/lifts (submodels outside CollisionWorld) 100% passable.
        private static readonly Entity StaticPlayerTraceMover = new()
        {
            Solid = Solid.SlideBox,
            DpHitContentsMask = SuperContents.Solid | SuperContents.PlayerClip,
        };

        // Static edge-sweep mover: rejects solid walls, PlayerClip walls, and mid-shaft Lava/Slime volumes
        // across the entire swept player hull in a single static world-only trace.
        private static readonly Entity StaticPlayerSafeEdgeMover = new()
        {
            Solid = Solid.SlideBox,
            DpHitContentsMask = SuperContents.Solid | SuperContents.PlayerClip | SuperContents.Lava | SuperContents.Slime,
        };

        private static readonly (float X, float Y)[] AnchorNudges =
        {
            ( 8f,  0f), (-8f,  0f), ( 0f,  8f), ( 0f, -8f),
            ( 6f,  6f), (-6f,  6f), ( 6f, -6f), (-6f, -6f),
            (14f,  0f), (-14f, 0f), ( 0f, 14f), ( 0f, -14f),
            (10f, 10f), (-10f, 10f), (10f, -10f), (-10f, -10f),
        };

        public SpanIndex(NavField field, CollisionWorld? traceWorld = null, CollisionWorld? cacheWorld = null,
            long geoVersion = 0L, ulong hurtHash = 0UL, long hurtVersion = 0L)
        {
            var buildSw = System.Diagnostics.Stopwatch.StartNew();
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
            SettledFloorZ = new float[total];
            FlatWorldX = new float[total];
            FlatWorldY = new float[total];
            bool hasWater = false;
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
                        SettledFloorZ[s + t] = col[t].FloorZ;
                        FlatWorldX[s + t] = centre.X;
                        FlatWorldY[s + t] = centre.Y;
                        if (!hasWater
                            && col[t].Has(NavContent.Water)
                            && col[t].Has(NavContent.Standable)
                            && !col[t].Has(NavContent.Lethal | NavContent.Void | NavContent.Harmful))
                        {
                            hasWater = true;
                        }
                    }
                }
            }
            HasAnyWaterSpans = hasWater;
            if (hasWater)
            {
                _waterSurfaceZ = new float[total];
                Array.Fill(_waterSurfaceZ, float.NaN);
            }

            IsValidated = traceWorld is not null;
            ValidatedWorld = cacheWorld;
            ValidatedGeometryVersion = geoVersion;
            ValidatedHurtHash = hurtHash;
            ValidatedHurtVersion = hurtVersion;
            EdgeOffset = new int[total + 1];
            if (total == 0)
            {
                EdgePred = Array.Empty<int>();
                EdgeCost = Array.Empty<float>();
                buildSw.Stop();
                BuildMilliseconds = buildSw.Elapsed.TotalMilliseconds;
                return;
            }

            if (traceWorld is null)
            {
                BuildUnvalidatedGraph(field, w, h, total, out EdgePred, out EdgeCost, out AdmittedEdges);
                buildSw.Stop();
                BuildMilliseconds = buildSw.Elapsed.TotalMilliseconds;
                return;
            }

            // Prepare immutable broadphase structures (Grid or BIH + PackedBih) and brush flags on the calling
            // thread before spawning concurrent world-only readers. CollisionWorld contains ONLY static worldspawn
            // (BSP model 0), so func_door / func_plat / mover submodels are never treated as permanent walls.
            traceWorld.BuildBroadphase();
            _ = traceWorld.HasLiquidBrushes;
            var primeTrace = new TraceService(traceWorld);
            _ = primeTrace.TestBoxStartSolid(
                new Vector3(FlatWorldX[0], FlatWorldY[0], FlatFloorZ[0] + OriginAboveFloor + 2f),
                SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, MoveFilter.WorldOnly, StaticPlayerTraceMover);

            NavField.LethalHurtBox[] hurtBoxes = field.LethalHurtBoxes.Length > 0
                ? field.LethalHurtBoxes.ToArray()
                : Array.Empty<NavField.LethalHurtBox>();

            var anchors = new Vector3[total];
            var effFloorZ = SettledFloorZ;
            var anchorValid = new bool[total];
            int workerCount = total >= 512 ? Math.Clamp(Environment.ProcessorCount, 1, 8) : 1;

            // Pass 1: Resolve a clear standing player-hull anchor once per non-lethal/non-void span.
            void ResolveAnchorRange(int startIdx, int endIdx, TraceService trace)
            {
                for (int i = startIdx; i < endIdx; i++)
                {
                    ref readonly FloorSpan sp = ref field.SpanAt(i);
                    if (sp.Has(NavContent.Lethal | NavContent.Void))
                        continue;
                    if (sp.Clearance < HullHeight)
                        continue;
                    bool isStandable = sp.Has(NavContent.Standable);
                    if (TryResolveSpanAnchor(trace, FlatWorldX[i], FlatWorldY[i], sp.FloorZ, sp.CeilZ,
                            allowFallbacks: isStandable, out Vector3 anchor, out float resolvedFloorZ))
                    {
                        effFloorZ[i] = resolvedFloorZ;
                        if (!SweptHullOverlapsLethalHurt(anchor, anchor, hurtBoxes))
                        {
                            anchors[i] = anchor;
                            anchorValid[i] = true;
                        }
                    }
                }
            }

            if (workerCount <= 1)
            {
                ResolveAnchorRange(0, total, primeTrace);
            }
            else
            {
                RunChunkedWorkers(total, workerCount, (s, e) => ResolveAnchorRange(s, e, new TraceService(traceWorld)));
            }

            // Pass 2: Build physics-validated reverse-adjacency CSR edges (chunked in exact span order
            // so multi-threaded builds are 100% bit-identical to single-threaded builds).
            var edgeCounts = new int[total];
            var chunkPreds = new List<int>[workerCount];
            var chunkCosts = new List<float>[workerCount];
            var chunkRejected = new int[workerCount];

            void BuildValidatedRange(int workerIdx, int startIdx, int endIdx, TraceService trace)
            {
                int chunkSpanCount = endIdx - startIdx;
                var localPreds = new List<int>(chunkSpanCount * 8);
                var localCosts = new List<float>(chunkSpanCount * 8);
                int localRejected = 0;

                ReadOnlySpan<int> dxs = stackalloc int[] { 1, 1, 0, -1, -1, -1, 0, 1 };
                ReadOnlySpan<int> dys = stackalloc int[] { 0, 1, 1, 1, 0, -1, -1, -1 };

                for (int cur = startIdx; cur < endIdx; cur++)
                {
                    int before = localPreds.Count;
                    if (!anchorValid[cur])
                    {
                        edgeCounts[cur] = 0;
                        continue;
                    }

                    Vector3 curAnchor = anchors[cur];
                    int cell = FlatToCell[cur];
                    int cx = cell % w;
                    int cy = cell / w;
                    float curFloorZ = effFloorZ[cur];
                    short curRawFloorZ = FlatFloorZ[cur];
                    short curCeilZ = field.SpanAt(cur).CeilZ;
                    bool curCentered = curAnchor.X == FlatWorldX[cur] && curAnchor.Y == FlatWorldY[cur];
                    bool curHasRealCeil = curCeilZ < curRawFloorZ + NavField.MaxClearance - 1;

                    for (int dir = 0; dir < 8; dir++)
                    {
                        float diag = (dir % 2 == 1) ? 1.41421f : 1f;
                        int dx = dxs[dir], dy = dys[dir];
                        bool foundSameLevel = false;
                        bool addedDrop = false;

                        for (int step = 1; step <= MaxJumpCells; step++)
                        {
                            // Once a same-level neighbor is connected, stop scanning further same-level jumps,
                            // while still allowing up to 4 cells (128 qu) to discover a valid upper-floor
                            // drop ledge past an overhang.
                            if (foundSameLevel && (addedDrop || step > 4)) break;

                            int nx = cx + dx * step, ny = cy + dy * step;
                            if (nx < 0 || ny < 0 || nx >= w || ny >= h) break;

                            ReadOnlySpan<FloorSpan> col = field.Column(nx, ny);
                            if (col.Length == 0) continue;

                            float rise = MaxJumpClimb - ((step - 1) / (float)(MaxJumpCells - 1)) * (MaxJumpClimb - FarJumpClimb);

                            int nStart = Start[ny * w + nx];
                            bool foundSameLevelInCol = false;
                            bool foundDropInCol = false;

                            for (int t = 0; t < col.Length; t++)
                            {
                                if (((NavContent)col[t].Content & NavContent.Standable) == 0) continue;

                                int predIdx = nStart + t;
                                if (!anchorValid[predIdx]) continue;

                                // Reverse flood expands backward from destination `cur` to predecessor `col[t]`.
                                // Forward movement goes from `col[t]` -> `cur`, so vertical rise is cur - pred.
                                float predFloorZ = effFloorZ[predIdx];
                                float forwardDz = curFloorZ - predFloorZ;
                                if (forwardDz > rise || forwardDz < -400f) continue;

                                bool isSameLevel = MathF.Abs(forwardDz) <= MaxJumpClimb;
                                if (isSameLevel && foundSameLevel) continue;
                                if (!isSameLevel && addedDrop) continue;

                                // Fast 0-trace ceiling occlusion pre-filter for through-floor drops:
                                // if cur's center sits under a solid ceiling strictly below predFloorZ,
                                // a vertical drop straight down onto cur cannot clear the ceiling slab.
                                bool curCeilingBlocksDrop = false;
                                if (forwardDz < -BotNavigation.StepHeight)
                                {
                                    if (curCentered && curHasRealCeil && curCeilZ < predFloorZ)
                                    {
                                        curCeilingBlocksDrop = true;
                                        if (step == 1)
                                        {
                                            localRejected++;
                                            continue;
                                        }
                                        int midCx = (cx + nx) >> 1;
                                        int midCy = (cy + ny) >> 1;
                                        int midStart = Start[midCy * w + midCx];
                                        ReadOnlySpan<FloorSpan> midCol = field.Column(midCx, midCy);
                                        bool midBlocked = false;
                                        for (int m = 0; m < midCol.Length; m++)
                                        {
                                            if (effFloorZ[midStart + m] <= curFloorZ + BotNavigation.StepHeight)
                                            {
                                                if (midCol[m].CeilZ < predFloorZ
                                                    && midCol[m].CeilZ < midCol[m].FloorZ + NavField.MaxClearance - 1)
                                                {
                                                    midBlocked = true;
                                                }
                                                break;
                                            }
                                        }
                                        if (midBlocked)
                                        {
                                            localRejected++;
                                            continue;
                                        }
                                    }
                                }

                                if (!ValidateDirectedEdge(trace, hurtBoxes, anchors[predIdx], curAnchor,
                                        predFloorZ, curFloorZ, step, curCeilingBlocksDrop, out bool neededJumpOver))
                                {
                                    localRejected++;
                                    continue;
                                }

                                float horiz = NavField.CellSize * diag * step;
                                float climb = forwardDz > BotNavigation.StepHeight ? forwardDz * 2.5f : 0f;
                                float drop = forwardDz < -BotNavigation.StepHeight ? DropEdgeCost(-forwardDz) : 0f;
                                float gap = step > 1 ? (step - 1) * NavField.CellSize * 1.5f : 0f;
                                float jumpOver = neededJumpOver ? 64f : 0f;
                                float hazard = ((NavContent)col[t].Content & NavContent.Harmful) != 0 ? 600f : 0f;

                                localPreds.Add(predIdx);
                                localCosts.Add(horiz + climb + drop + gap + jumpOver + hazard);

                                if (isSameLevel) foundSameLevelInCol = true;
                                else foundDropInCol = true;
                            }

                            if (foundSameLevelInCol) foundSameLevel = true;
                            if (foundDropInCol) addedDrop = true;
                        }
                    }

                    edgeCounts[cur] = localPreds.Count - before;
                }

                chunkPreds[workerIdx] = localPreds;
                chunkCosts[workerIdx] = localCosts;
                chunkRejected[workerIdx] = localRejected;
            }

            if (workerCount <= 1)
            {
                BuildValidatedRange(0, 0, total, primeTrace);
            }
            else
            {
                RunChunkedWorkersWithIndex(total, workerCount,
                    (workerIdx, s, e) => BuildValidatedRange(workerIdx, s, e, new TraceService(traceWorld)));
            }

            // Pass 3: Deterministic CSR assembly.
            int totalEdges = 0;
            for (int i = 0; i < total; i++)
            {
                EdgeOffset[i] = totalEdges;
                totalEdges += edgeCounts[i];
            }
            EdgeOffset[total] = totalEdges;

            EdgePred = new int[totalEdges];
            EdgeCost = new float[totalEdges];
            int writePos = 0;
            int rejectedSum = 0;
            for (int k = 0; k < workerCount; k++)
            {
                rejectedSum += chunkRejected[k];
                List<int>? lp = chunkPreds[k];
                if (lp is null || lp.Count == 0) continue;
                lp.CopyTo(EdgePred, writePos);
                chunkCosts[k].CopyTo(EdgeCost, writePos);
                writePos += lp.Count;
            }

            AdmittedEdges = totalEdges;
            RejectedEdges = rejectedSum;
            buildSw.Stop();
            BuildMilliseconds = buildSw.Elapsed.TotalMilliseconds;
        }

        private void BuildUnvalidatedGraph(NavField field, int w, int h, int total,
            out int[] edgePred, out float[] edgeCost, out int admitted)
        {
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

                        float rise = MaxJumpClimb - ((step - 1) / (float)(MaxJumpCells - 1)) * (MaxJumpClimb - FarJumpClimb);

                        int nStart = Start[ny * w + nx];
                        bool foundSameLevel = false;
                        bool foundDropInCol = false;

                        for (int t = 0; t < col.Length; t++)
                        {
                            if (((NavContent)col[t].Content & NavContent.Standable) == 0) continue;

                            float forwardDz = curFloorZ - col[t].FloorZ;
                            if (forwardDz > rise || forwardDz < -400f) continue;

                            bool isSameLevel = MathF.Abs(forwardDz) <= MaxJumpClimb;
                            if (!isSameLevel && addedDrop) continue;

                            float horiz = NavField.CellSize * diag * step;
                            float climb = forwardDz > BotNavigation.StepHeight ? forwardDz * 2.5f : 0f;
                            float drop = forwardDz < -BotNavigation.StepHeight ? DropEdgeCost(-forwardDz) : 0f;
                            float gap = step > 1 ? (step - 1) * NavField.CellSize * 1.5f : 0f;
                            float hazard = ((NavContent)col[t].Content & NavContent.Harmful) != 0 ? 600f : 0f;

                            preds.Add(nStart + t);
                            costs.Add(horiz + climb + drop + gap + hazard);

                            if (isSameLevel) foundSameLevel = true;
                            else foundDropInCol = true;
                        }

                        if (foundDropInCol) addedDrop = true;
                        if (foundSameLevel) break;
                    }
                }
            }
            EdgeOffset[total] = preds.Count;
            edgePred = preds.ToArray();
            edgeCost = costs.ToArray();
            admitted = preds.Count;
        }

        private static void RunChunkedWorkers(int total, int workers, Action<int, int> body)
            => RunChunkedWorkersWithIndex(total, workers, (_, s, e) => body(s, e));

        private static void RunChunkedWorkersWithIndex(int total, int workers, Action<int, int, int> body)
        {
            int perWorker = (total + workers - 1) / workers;
            System.Threading.Tasks.Parallel.For(0, workers, wIdx =>
            {
                int s = wIdx * perWorker;
                int e = Math.Min(total, s + perWorker);
                if (s < e)
                    body(wIdx, s, e);
            });
        }

        /// <summary>
        /// Resolve an unobstructed standing player-hull origin for a span on the 32-qu lattice:
        /// 1) standard resting clearance (+2 qu),
        /// 2) ramp/stair lifts up to StepHeight strictly within baked ceiling clearance,
        /// 3) slatted/open-grate floor settle (where the 0-width bake probe slipped between grate bars
        ///    to a sub-floor below while a 32x32 player hull stands cleanly on top of the grate), and
        /// 4) wall-safe sub-cell nudges (&lt;= 12 qu, line-trace verified so the anchor never crosses a wall).
        /// </summary>
        private static bool TryResolveSpanAnchor(TraceService trace, float wx, float wy, short floorZ, short ceilZ,
            bool allowFallbacks, out Vector3 anchor, out float resolvedFloorZ)
        {
            Vector3 mins = SpawnSystem.PlayerMins;
            Vector3 maxs = SpawnSystem.PlayerMaxs;
            float baseZ = floorZ + OriginAboveFloor;
            float availLift = (ceilZ - floorZ) - HullHeight - 0.5f;
            float lift0 = MathF.Min(2f, MathF.Max(0.5f, availLift));

            // 1. Standard resting standing position (resolves ~90%+ of open-floor spans in 1 call).
            var p0 = new Vector3(wx, wy, baseZ + lift0);
            if (!trace.TestBoxStartSolid(p0, mins, maxs, MoveFilter.WorldOnly, StaticPlayerTraceMover))
            {
                anchor = p0;
                resolvedFloorZ = floorZ;
                return true;
            }

            if (!allowFallbacks)
            {
                anchor = default;
                resolvedFloorZ = floorZ;
                return false;
            }

            // 2. Steep ramp / stair tread lift (32x32 box uphill edge can embed up to ~24 qu into a 45 deg ramp).
            float maxLift = MathF.Min(BotNavigation.StepHeight, availLift);
            if (maxLift > lift0 + 0.5f)
            {
                ReadOnlySpan<float> lifts = stackalloc float[] { 12f, 22f, 34f };
                for (int i = 0; i < lifts.Length; i++)
                {
                    float lift = lifts[i];
                    if (lift <= lift0 + 0.5f) continue;
                    if (lift > maxLift)
                    {
                        var pMax = new Vector3(wx, wy, baseZ + maxLift);
                        if (!trace.TestBoxStartSolid(pMax, mins, maxs, MoveFilter.WorldOnly, StaticPlayerTraceMover))
                        {
                            anchor = pMax;
                            resolvedFloorZ = floorZ;
                            return true;
                        }
                        break;
                    }
                    var pl = new Vector3(wx, wy, baseZ + lift);
                    if (!trace.TestBoxStartSolid(pl, mins, maxs, MoveFilter.WorldOnly, StaticPlayerTraceMover))
                    {
                        anchor = pl;
                        resolvedFloorZ = floorZ;
                        return true;
                    }
                }
            }

            // 3. Open-grate / slatted catwalk settle (e.g. xoylent metal grate floors where a 0-width point trace
            //    slips between bars to a sub-floor 40..96 qu below while the 32x32 player hull stands on top of the
            //    walkable grate). Strictly bounded below ceilZ so it can never jump onto an upper storey.
            float grateTopZ = MathF.Min(ceilZ - maxs.Z - 1f, baseZ + 112f);
            if (grateTopZ > baseZ + BotNavigation.StepHeight + 4f)
            {
                var botPos = new Vector3(wx, wy, baseZ + 1f);
                for (float startZ = grateTopZ; startZ > baseZ + BotNavigation.StepHeight + 4f; startZ -= 24f)
                {
                    var topPos = new Vector3(wx, wy, startZ);
                    TraceResult settle = trace.Trace(topPos, mins, maxs, botPos, MoveFilter.WorldOnly, StaticPlayerTraceMover);
                    if (settle.StartSolid || settle.AllSolid)
                        continue;
                    if (settle.Fraction < 1f && settle.PlaneNormal.Z >= NavField.MinWalkableSlope)
                    {
                        float settledFloor = settle.EndPos.Z - OriginAboveFloor;
                        if (settledFloor > floorZ && settledFloor - floorZ <= 104f)
                        {
                            var grateAnchor = new Vector3(wx, wy, settle.EndPos.Z + 1f);
                            if (!trace.TestBoxStartSolid(grateAnchor, mins, maxs, MoveFilter.WorldOnly, StaticPlayerTraceMover))
                            {
                                anchor = grateAnchor;
                                resolvedFloorZ = settledFloor;
                                return true;
                            }
                        }
                    }
                    break;
                }
            }

            // 4. Wall-hugging cell center (e.g. 48-qu doorway misaligned with the 32-qu lattice):
            //    nudge strictly inside the cell footprint (<= 14 qu) ONLY along a clear point trace.
            var centerPt = new Vector3(wx, wy, baseZ + lift0);
            float rampLift = MathF.Min(18f, maxLift);
            bool tryRampLift = rampLift >= 10f;
            for (int i = 0; i < AnchorNudges.Length; i++)
            {
                (float nx, float ny) = AnchorNudges[i];
                var cand = new Vector3(wx + nx, wy + ny, baseZ + lift0);
                TraceResult pt = trace.Trace(centerPt, Vector3.Zero, Vector3.Zero, cand, MoveFilter.WorldOnly, StaticPlayerTraceMover);
                if (pt.StartSolid || pt.AllSolid || pt.Fraction < 0.999f)
                    continue;
                if (!trace.TestBoxStartSolid(cand, mins, maxs, MoveFilter.WorldOnly, StaticPlayerTraceMover))
                {
                    anchor = cand;
                    resolvedFloorZ = floorZ;
                    return true;
                }
                if (tryRampLift)
                {
                    var candLifted = new Vector3(wx + nx, wy + ny, baseZ + rampLift);
                    if (!trace.TestBoxStartSolid(candLifted, mins, maxs, MoveFilter.WorldOnly, StaticPlayerTraceMover))
                    {
                        anchor = candLifted;
                        resolvedFloorZ = floorZ;
                        return true;
                    }
                }
            }

            anchor = default;
            resolvedFloorZ = floorZ;
            return false;
        }

        private static bool TraceHitsBox(Vector3 start, Vector3 end, Vector3 thmi, Vector3 thma)
        {
            Vector3 d = end - start;
            Vector3 lo = thmi - start;
            Vector3 hi = thma - start;
            float a0 = 0f, a1 = 1f;
            if (!HitsBox1D(d.X, lo.X, hi.X, ref a0, ref a1)) return false;
            if (!HitsBox1D(d.Y, lo.Y, hi.Y, ref a0, ref a1)) return false;
            if (!HitsBox1D(d.Z, lo.Z, hi.Z, ref a0, ref a1)) return false;
            return a0 <= a1;
        }

        private static bool HitsBox1D(float d, float lo, float hi, ref float a0, ref float a1)
        {
            if (d == 0f)
                return lo <= 0f && hi >= 0f;
            float inv = 1f / d;
            float t0 = lo * inv;
            float t1 = hi * inv;
            if (t0 > t1) (t0, t1) = (t1, t0);
            if (t0 > a0) a0 = t0;
            if (t1 < a1) a1 = t1;
            return a0 <= a1;
        }

        private static bool SweptHullOverlapsLethalHurt(Vector3 from, Vector3 to, ReadOnlySpan<NavField.LethalHurtBox> hurtBoxes)
        {
            if (hurtBoxes.IsEmpty)
                return false;
            Vector3 mins = SpawnSystem.PlayerMins;
            Vector3 maxs = SpawnSystem.PlayerMaxs;
            for (int i = 0; i < hurtBoxes.Length; i++)
            {
                ref readonly NavField.LethalHurtBox hb = ref hurtBoxes[i];
                if (TraceHitsBox(from, to, hb.Mins - maxs, hb.Maxs - mins))
                    return true;
            }
            return false;
        }

        private static bool SegmentTouchesQ1HazardLiquid(TraceService trace, Vector3 from, Vector3 to)
        {
            const int hazardLiquid = SuperContents.Lava | SuperContents.Slime;
            float len = (to - from).Length();
            int steps = Math.Max(1, (int)MathF.Ceiling(len / 24f));
            float feetOff = SpawnSystem.PlayerMins.Z + 4f;
            float headOff = SpawnSystem.PlayerMaxs.Z - 4f;
            for (int k = 0; k <= steps; k++)
            {
                Vector3 p = k == 0 ? from : (k == steps ? to : Vector3.Lerp(from, to, k / (float)steps));
                int pc = trace.PointLiquidContents(p)
                    | trace.PointLiquidContents(new Vector3(p.X, p.Y, p.Z + feetOff))
                    | trace.PointLiquidContents(new Vector3(p.X, p.Y, p.Z + headOff));
                if ((pc & hazardLiquid) != 0)
                    return true;
            }
            return false;
        }

        private static bool IsHullSweepClear(TraceService trace, ReadOnlySpan<NavField.LethalHurtBox> hurtBoxes,
            Vector3 from, Vector3 to)
        {
            if (SweptHullOverlapsLethalHurt(from, to, hurtBoxes))
                return false;
            TraceResult tr = trace.Trace(from, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, to,
                MoveFilter.WorldOnly, StaticPlayerSafeEdgeMover);
            if (tr.StartSolid || tr.AllSolid || tr.Fraction < 0.999f)
                return false;
            if (trace.World.Hulls is not null && SegmentTouchesQ1HazardLiquid(trace, from, to))
                return false;
            return true;
        }

        private static float TraceUpToZ(TraceService trace, ReadOnlySpan<NavField.LethalHurtBox> hurtBoxes,
            Vector3 start, float targetZ)
        {
            if (targetZ <= start.Z) return start.Z;
            var top = new Vector3(start.X, start.Y, targetZ);
            TraceResult tr = trace.Trace(start, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, top,
                MoveFilter.WorldOnly, StaticPlayerSafeEdgeMover);
            if (tr.StartSolid || tr.AllSolid) return start.Z;
            float endZ = tr.EndPos.Z;
            if (!hurtBoxes.IsEmpty)
            {
                Vector3 mins = SpawnSystem.PlayerMins;
                Vector3 maxs = SpawnSystem.PlayerMaxs;
                for (int i = 0; i < hurtBoxes.Length; i++)
                {
                    ref readonly NavField.LethalHurtBox hb = ref hurtBoxes[i];
                    if (start.X + maxs.X < hb.Mins.X || start.X + mins.X > hb.Maxs.X
                        || start.Y + maxs.Y < hb.Mins.Y || start.Y + mins.Y > hb.Maxs.Y)
                    {
                        continue;
                    }
                    if (start.Z + mins.Z <= hb.Maxs.Z && endZ + maxs.Z >= hb.Mins.Z)
                    {
                        float maxSafeZ = hb.Mins.Z - maxs.Z - 0.5f;
                        if (maxSafeZ < start.Z)
                            return start.Z;
                        if (maxSafeZ < endZ)
                            endZ = maxSafeZ;
                    }
                }
            }
            if (trace.World.Hulls is not null && endZ > start.Z
                && SegmentTouchesQ1HazardLiquid(trace, start, new Vector3(start.X, start.Y, endZ)))
            {
                return start.Z;
            }
            return endZ;
        }

        /// <summary>
        /// Wave 17 G1: Verify a physically continuous, unobstructed, hazard-free standing-player-hull polyline
        /// exists through static world geometry (<see cref="MoveFilter.WorldOnly"/>, <c>Solid | PlayerClip |
        /// Lava | Slime</c>) and active lethal <c>trigger_hurt</c> volumes from <paramref name="predAnchor"/> to
        /// <paramref name="curAnchor"/>. Rejects through-floor drops, through-wall / through-PlayerClip edges,
        /// blocked gaps, ceiling-blocked climbs, and mid-shaft lethal triggers/liquids while keeping doors/lifts
        /// (submodels outside CollisionWorld) 100% passable.
        /// </summary>
        private static bool ValidateDirectedEdge(
            TraceService trace,
            ReadOnlySpan<NavField.LethalHurtBox> hurtBoxes,
            Vector3 predAnchor,
            Vector3 curAnchor,
            float predFloorZ,
            float curFloorZ,
            int step,
            bool curCeilingBlocksDrop,
            out bool neededJumpOver)
        {
            neededJumpOver = false;
            float forwardDz = curFloorZ - predFloorZ;

            // Case C — Drop (forwardDz < -StepHeight, down to -400 qu):
            // Must walk off the upper ledge without hitting a wall AND descend through an open vertical shaft
            // with zero solid floor slabs, ceilings, PlayerClip walls, lethal triggers, or lava/slime in the way.
            if (forwardDz < -BotNavigation.StepHeight)
                return TryValidateDrop(trace, hurtBoxes, predAnchor, curAnchor, predFloorZ, step, curCeilingBlocksDrop);

            // Case A — Adjacent Walk / Step-Up / Shallow Drop (step == 1, |forwardDz| <= StepHeight):
            if (step == 1 && forwardDz <= BotNavigation.StepHeight)
            {
                // Fast path (1 trace): handles flat floors, doorways, smooth slopes, and diagonal stairs.
                if (IsHullSweepClear(trace, hurtBoxes, predAnchor, curAnchor))
                    return true;

                // Single ceiling-capped lift covering both step-up and low jump-over railings/curbs.
                float predBaseZ = predFloorZ + OriginAboveFloor;
                float stepTarget = MathF.Max(MathF.Max(predAnchor.Z, curAnchor.Z) + 2f, predBaseZ + BotNavigation.StepHeight);
                float apexTarget = MathF.Max(predBaseZ + JumpApexHeight, curAnchor.Z + 2f);
                float maxTopZ = TraceUpToZ(trace, hurtBoxes, predAnchor, MathF.Max(stepTarget, apexTarget));
                if (maxTopZ <= predAnchor.Z + 0.5f)
                    return false;

                float stepTopZ = MathF.Min(maxTopZ, stepTarget);
                var pStep = new Vector3(predAnchor.X, predAnchor.Y, stepTopZ);
                if (stepTopZ >= curAnchor.Z - 0.5f)
                {
                    var qStep = new Vector3(curAnchor.X, curAnchor.Y, stepTopZ);
                    bool stepHurt = SweptHullOverlapsLethalHurt(pStep, qStep, hurtBoxes);
                    TraceResult trStep = stepHurt
                        ? default
                        : trace.Trace(pStep, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, qStep,
                            MoveFilter.WorldOnly, StaticPlayerSafeEdgeMover);
                    bool stepClear = !stepHurt
                        && !trStep.StartSolid && !trStep.AllSolid && trStep.Fraction >= 0.999f
                        && (trace.World.Hulls is null || !SegmentTouchesQ1HazardLiquid(trace, pStep, qStep));
                    if (stepClear)
                    {
                        if (stepTopZ <= curAnchor.Z + 0.5f || IsHullSweepClear(trace, hurtBoxes, qStep, curAnchor))
                            return true;
                    }
                    // If blocked by a low 35..42 qu railing/curb or low hazard (not a ceiling), try full jump apex.
                    if (maxTopZ > stepTopZ + 1f && (stepHurt || trStep.PlaneNormal.Z > -0.5f))
                    {
                        var pApex = new Vector3(predAnchor.X, predAnchor.Y, maxTopZ);
                        var qApex = new Vector3(curAnchor.X, curAnchor.Y, maxTopZ);
                        if (IsHullSweepClear(trace, hurtBoxes, pApex, qApex)
                            && (maxTopZ <= curAnchor.Z + 0.5f || IsHullSweepClear(trace, hurtBoxes, qApex, curAnchor)))
                        {
                            neededJumpOver = true;
                            return true;
                        }
                    }
                }
                else if (IsHullSweepClear(trace, hurtBoxes, pStep, curAnchor))
                {
                    return true;
                }
                return false;
            }

            // Case B — Jump / Climb (forwardDz > StepHeight up to rise) OR Gap Jump (step > 1):
            return TryValidateJumpArc(trace, hurtBoxes, predAnchor, curAnchor, predFloorZ, curFloorZ, step, checkDirectFirst: true);
        }

        private static bool TryValidateJumpArc(
            TraceService trace,
            ReadOnlySpan<NavField.LethalHurtBox> hurtBoxes,
            Vector3 predAnchor,
            Vector3 curAnchor,
            float predFloorZ,
            float curFloorZ,
            int step,
            bool checkDirectFirst)
        {
            float forwardDz = curFloorZ - predFloorZ;

            // Short flat/downhill gaps (<= 3 cells = 96 qu) can be crossed cleanly even under a low ceiling
            // if the direct full-hull sweep is completely clear.
            if (checkDirectFirst && step <= 3 && forwardDz <= BotNavigation.StepHeight
                && IsHullSweepClear(trace, hurtBoxes, predAnchor, curAnchor))
            {
                return true;
            }

            float predBaseZ = predFloorZ + OriginAboveFloor;
            float desiredApexZ = MathF.Max(predBaseZ + JumpApexHeight, curAnchor.Z + 2f);
            float topZ = TraceUpToZ(trace, hurtBoxes, predAnchor, desiredApexZ);

            // Wide chasms (>= 4 cells = 128 qu) require genuine jump headroom above takeoff.
            if (step >= 4 && topZ < predAnchor.Z + 12f)
                return false;

            if (topZ >= curAnchor.Z - 0.5f)
            {
                var pTop = new Vector3(predAnchor.X, predAnchor.Y, topZ);
                var qTop = new Vector3(curAnchor.X, curAnchor.Y, topZ);
                bool acrossHurt = SweptHullOverlapsLethalHurt(pTop, qTop, hurtBoxes);
                TraceResult trAcross = acrossHurt
                    ? default
                    : trace.Trace(pTop, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, qTop,
                        MoveFilter.WorldOnly, StaticPlayerSafeEdgeMover);
                bool acrossClear = !acrossHurt
                    && !trAcross.StartSolid && !trAcross.AllSolid && trAcross.Fraction >= 0.999f
                    && (trace.World.Hulls is null || !SegmentTouchesQ1HazardLiquid(trace, pTop, qTop));
                if (acrossClear)
                {
                    if (topZ <= curAnchor.Z + 0.5f || IsHullSweepClear(trace, hurtBoxes, qTop, curAnchor))
                        return true;
                }
                else if (forwardDz <= BotNavigation.StepHeight
                         && (acrossHurt || trAcross.StartSolid || trAcross.PlaneNormal.Z < -0.5f))
                {
                    // Full apex clipped a mid-gap ceiling/arch/beam/overhead trigger: retry a lower jump arc.
                    float lowArcZ = MathF.Max(predAnchor.Z, curAnchor.Z) + 12f;
                    if (lowArcZ < topZ - 4f && lowArcZ >= curAnchor.Z - 0.5f)
                    {
                        var pMid = new Vector3(predAnchor.X, predAnchor.Y, lowArcZ);
                        var qMid = new Vector3(curAnchor.X, curAnchor.Y, lowArcZ);
                        if (IsHullSweepClear(trace, hurtBoxes, pMid, qMid)
                            && IsHullSweepClear(trace, hurtBoxes, qMid, curAnchor))
                            return true;
                    }
                }
            }
            else if (topZ >= curAnchor.Z - BotNavigation.StepHeight)
            {
                // Low overhang above pred: allow jump+step ONLY if the diagonal hull sweep from the
                // ceiling-capped apex directly onto curAnchor is completely unobstructed.
                var pTop = new Vector3(predAnchor.X, predAnchor.Y, topZ);
                if (IsHullSweepClear(trace, hurtBoxes, pTop, curAnchor))
                    return true;
            }

            return false;
        }

        private static bool TryValidateDrop(
            TraceService trace,
            ReadOnlySpan<NavField.LethalHurtBox> hurtBoxes,
            Vector3 predAnchor,
            Vector3 curAnchor,
            float predFloorZ,
            int step,
            bool curCeilingBlocksDrop)
        {
            Vector3 mins = SpawnSystem.PlayerMins;
            Vector3 maxs = SpawnSystem.PlayerMaxs;

            // 1. Primary L-shaped drop: walk horizontally off pred to directly above cur, then drop straight down.
            if (!curCeilingBlocksDrop)
            {
                var overCur = new Vector3(curAnchor.X, curAnchor.Y, predAnchor.Z);
                bool horizClear = IsHullSweepClear(trace, hurtBoxes, predAnchor, overCur);
                if (horizClear)
                {
                    bool dropHurt = SweptHullOverlapsLethalHurt(overCur, curAnchor, hurtBoxes);
                    TraceResult trV = dropHurt
                        ? default
                        : trace.Trace(overCur, mins, maxs, curAnchor, MoveFilter.WorldOnly, StaticPlayerSafeEdgeMover);
                    if (!dropHurt
                        && !trV.StartSolid && !trV.AllSolid && trV.Fraction >= 0.999f
                        && (trace.World.Hulls is null || !SegmentTouchesQ1HazardLiquid(trace, overCur, curAnchor)))
                    {
                        return true;
                    }

                    // Grid-aligned ledge lip graze (|normal.Z| < 0.5 = vertical solid/clip ledge face, NEVER a
                    // horizontal floor slab or liquid/hurt hazard): shift the drop column 8 qu outward along the
                    // ledge normal and verify all 3 hull segments.
                    if (!dropHurt
                        && !trV.StartSolid && !trV.AllSolid
                        && (trV.DpHitContents & (SuperContents.Lava | SuperContents.Slime)) == 0
                        && MathF.Abs(trV.PlaneNormal.Z) < 0.5f)
                    {
                        float nx = trV.PlaneNormal.X, ny = trV.PlaneNormal.Y;
                        float nLenSq = nx * nx + ny * ny;
                        if (nLenSq > 0.25f)
                        {
                            float invLen = 8f / MathF.Sqrt(nLenSq);
                            var nudgedTop = new Vector3(curAnchor.X + nx * invLen, curAnchor.Y + ny * invLen, predAnchor.Z);
                            var nudgedBot = new Vector3(nudgedTop.X, nudgedTop.Y, curAnchor.Z);
                            if (IsHullSweepClear(trace, hurtBoxes, predAnchor, nudgedTop)
                                && IsHullSweepClear(trace, hurtBoxes, nudgedTop, nudgedBot)
                                && IsHullSweepClear(trace, hurtBoxes, nudgedBot, curAnchor))
                            {
                                return true;
                            }
                        }
                    }
                }
                else
                {
                    // Low balcony railing / curb at ledge: allow hopping over (up to jump apex) ONLY if the
                    // elevated horizontal sweep AND full vertical drop shaft down to curAnchor are completely clear.
                    float topZ = TraceUpToZ(trace, hurtBoxes, predAnchor, predFloorZ + OriginAboveFloor + JumpApexHeight);
                    if (topZ > predAnchor.Z + 4f)
                    {
                        var pTop = new Vector3(predAnchor.X, predAnchor.Y, topZ);
                        var overCurTop = new Vector3(curAnchor.X, curAnchor.Y, topZ);
                        if (IsHullSweepClear(trace, hurtBoxes, pTop, overCurTop)
                            && IsHullSweepClear(trace, hurtBoxes, overCurTop, curAnchor))
                            return true;
                    }
                }
            }

            // 2. Multi-cell drop past an overhead beam/arch over cur: verify midpoint shaft polyline.
            if (step >= 2)
            {
                float midX = 0.5f * (predAnchor.X + curAnchor.X);
                float midY = 0.5f * (predAnchor.Y + curAnchor.Y);
                var midTop = new Vector3(midX, midY, predAnchor.Z);
                var midBot = new Vector3(midX, midY, curAnchor.Z);
                if (IsHullSweepClear(trace, hurtBoxes, predAnchor, midTop)
                    && IsHullSweepClear(trace, hurtBoxes, midTop, midBot)
                    && IsHullSweepClear(trace, hurtBoxes, midBot, curAnchor))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Cached water-surface Z for a safe standable water floor span (probed once per span per <see cref="NavField"/>
        /// lifetime using a verified matching <see cref="ITraceService"/>, then served from a primitive
        /// <c>float[]</c> with zero allocations). Never reads from or caches against an unbound or mismatched world.
        /// </summary>
        public float GetOrProbeWaterSurfaceZ(int spanIdx, in FloorSpan sp, ITraceService trace)
        {
            float[]? cache = _waterSurfaceZ;
            if (cache is null) return float.NegativeInfinity;
            float cached = System.Threading.Volatile.Read(ref cache[spanIdx]);
            if (!float.IsNaN(cached))
                return cached;

            float wx = FlatWorldX[spanIdx];
            float wy = FlatWorldY[spanIdx];
            float floorZ = sp.FloorZ;
            float ceilZ = sp.CeilZ;
            float probeZ = floorZ + 8f;
            if (probeZ > ceilZ)
            {
                System.Threading.Volatile.Write(ref cache[spanIdx], float.NegativeInfinity);
                return float.NegativeInfinity;
            }

            int pc = trace.PointContents(new Vector3(wx, wy, probeZ));
            if ((pc & SuperContents.Water) == 0
                || (pc & (SuperContents.Solid | SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
            {
                System.Threading.Volatile.Write(ref cache[spanIdx], float.NegativeInfinity);
                return float.NegativeInfinity;
            }

            float lastWaterZ = probeZ;
            float nextZ = probeZ + 16f;
            const int maxSteps = 64;
            int steps = 0;
            while (nextZ <= ceilZ && steps++ < maxSteps)
            {
                int npc = trace.PointContents(new Vector3(wx, wy, nextZ));
                if ((npc & SuperContents.Water) != 0
                    && (npc & (SuperContents.Solid | SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) == 0)
                {
                    lastWaterZ = nextZ;
                    nextZ += 16f;
                }
                else
                {
                    float lo = lastWaterZ;
                    float hi = nextZ;
                    for (int b = 0; b < 4; b++)
                    {
                        float mid = 0.5f * (lo + hi);
                        int mpc = trace.PointContents(new Vector3(wx, wy, mid));
                        if ((mpc & SuperContents.Water) != 0
                            && (mpc & (SuperContents.Solid | SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) == 0)
                            lo = mid;
                        else
                            hi = mid;
                    }
                    lastWaterZ = lo;
                    System.Threading.Volatile.Write(ref cache[spanIdx], lastWaterZ);
                    return lastWaterZ;
                }
            }

            float finalSurf = MathF.Min(lastWaterZ, ceilZ);
            System.Threading.Volatile.Write(ref cache[spanIdx], finalSurf);
            return finalSurf;
        }
    }

    // Keyed weakly so a field that falls out of the map cache does not pin its index here.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NavField, SpanIndex> _indexCache = new();

    /// <summary>
    /// Realistic vertical drop cost beyond <see cref="BotNavigation.StepHeight"/>: physics fall time at
    /// stock gravity (<c>sv_gravity=800</c>) scaled by run speed (<c>sv_maxspeed=320</c>), plus a landing /
    /// commitment margin so Dijkstra prefers smooth ramps/stairs over reckless cliff dives while still taking
    /// genuine open vertical drop shortcuts when significantly faster.
    /// </summary>
    public static float DropEdgeCost(float dropHeight)
    {
        float excess = dropHeight - BotNavigation.StepHeight;
        if (excess <= 0f) return 0f;
        return MathF.Sqrt(2f * excess / 800f) * 320f + excess * 0.25f;
    }

    private static SpanIndex GetOrBuildSpanIndex(NavField field, CollisionWorld? explicitWorld = null)
    {
        CollisionWorld? boundWorld = field.BoundWorld;
        ulong hurtHash = field.LethalHurtBoxesHash;
        long hurtVersion = field.LethalHurtBoxesVersion;

        if (explicitWorld is not null)
        {
            bool isAuthoritativeWorld = boundWorld is not null
                && field.IsAuthoritativeCollisionWorld(explicitWorld);

            if (!isAuthoritativeWorld)
            {
                // Explicit CollisionWorld is foreign, stale, or a diverged ShareForThread copy:
                // NEVER poison field's cached graph! Build uncached for this call only.
                return new SpanIndex(field, traceWorld: explicitWorld, cacheWorld: null,
                    geoVersion: explicitWorld.StaticGeometryVersion, hurtHash: hurtHash, hurtVersion: hurtVersion);
            }

            CollisionWorld cacheWorld = boundWorld!;
            long geoVersion = cacheWorld.StaticGeometryVersion;
            if (_indexCache.TryGetValue(field, out SpanIndex? existingExp)
                && ReferenceEquals(existingExp.ValidatedWorld, cacheWorld)
                && existingExp.ValidatedGeometryVersion == geoVersion
                && existingExp.ValidatedHurtHash == hurtHash
                && existingExp.ValidatedHurtVersion == hurtVersion)
            {
                return existingExp;
            }

            var rebuiltExp = new SpanIndex(field, traceWorld: explicitWorld, cacheWorld: cacheWorld,
                geoVersion: geoVersion, hurtHash: hurtHash, hurtVersion: hurtVersion);
            if (cacheWorld.HasSameStaticGeometryAs(explicitWorld)
                && cacheWorld.StaticGeometryVersion == geoVersion
                && field.LethalHurtBoxesHash == hurtHash
                && field.LethalHurtBoxesVersion == hurtVersion)
            {
                _indexCache.AddOrUpdate(field, rebuiltExp);
            }
            return rebuiltExp;
        }

        if (boundWorld is null)
        {
            if (_indexCache.TryGetValue(field, out SpanIndex? existingUnval)
                && existingUnval.ValidatedWorld is null
                && existingUnval.ValidatedHurtHash == hurtHash
                && existingUnval.ValidatedHurtVersion == hurtVersion)
            {
                return existingUnval;
            }
            var unvalidated = new SpanIndex(field, traceWorld: null, cacheWorld: null,
                geoVersion: 0L, hurtHash: hurtHash, hurtVersion: hurtVersion);
            _indexCache.AddOrUpdate(field, unvalidated);
            return unvalidated;
        }

        long curVersion = boundWorld.StaticGeometryVersion;
        if (_indexCache.TryGetValue(field, out SpanIndex? existing)
            && ReferenceEquals(existing.ValidatedWorld, boundWorld)
            && existing.ValidatedGeometryVersion == curVersion
            && existing.ValidatedHurtHash == hurtHash
            && existing.ValidatedHurtVersion == hurtVersion)
        {
            return existing;
        }

        var validated = new SpanIndex(field, traceWorld: boundWorld, cacheWorld: boundWorld,
            geoVersion: curVersion, hurtHash: hurtHash, hurtVersion: hurtVersion);
        _indexCache.AddOrUpdate(field, validated);
        return validated;
    }

    /// <summary>
    /// Diagnostic stats for the cached static <see cref="NavField"/> routing graph (Wave 17 G1).
    /// Triggers one-time construction if the graph has not been built yet.
    /// </summary>
    public static (bool Validated, double BuildMs, int TotalSpans, int AdmittedEdges, int RejectedEdges)
        GetOrBuildGraphStats(NavField field, CollisionWorld? world = null)
    {
        SpanIndex idx = GetOrBuildSpanIndex(field, world);
        return (idx.IsValidated, idx.BuildMilliseconds, idx.Total, idx.AdmittedEdges, idx.RejectedEdges);
    }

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

    private readonly record struct WarpCacheKey(
        bool WarpsEnabled,
        bool HasTrace,
        ulong WorldGeometryHash,
        int FeatureCount,
        ulong InputFingerprint);

    private readonly struct ValidatedTransit
    {
        public readonly MapFeatureKind Kind;
        public readonly Entity? Source;
        public readonly Vector3 Mins;
        public readonly Vector3 Maxs;
        public readonly Vector3 Exit;
        public readonly int DestSpan;

        public ValidatedTransit(MapFeatureKind kind, Entity? source, Vector3 mins, Vector3 maxs, Vector3 exit, int destSpan)
        {
            Kind = kind;
            Source = source;
            Mins = mins;
            Maxs = maxs;
            Exit = exit;
            DestSpan = destSpan;
        }

        public bool MatchesFeature(in MapFeature f)
        {
            if (Kind != f.Kind) return false;
            if (Source is not null || f.Source is not null)
                return ReferenceEquals(Source, f.Source);
            return Mins == f.Mins && Maxs == f.Maxs && Exit == f.Exit;
        }
    }

    /// <summary>
    /// One-way connections the 32 qu lattice cannot express: jump pads, teleporters and warpzones.
    /// </summary>
    private sealed class WarpLinks
    {
        public readonly WarpCacheKey Key;

        public WarpLinks(WarpCacheKey key) => Key = key;

        /// <summary>Destination span -> the spans that can reach it by entering a pad or teleporter, and at what cost.</summary>
        public readonly Dictionary<int, List<(int Source, float Cost)>> IntoDest = new();

        /// <summary>Directed transit edge <c>(src &lt;&lt; 32) | (uint)dest</c> -&gt; <see cref="MapFeatureKind"/> byte for extended ribbon classification.</summary>
        public readonly Dictionary<long, byte> EdgeKinds = new();

        /// <summary>All validated transit source span indices (for O(1) exposure &amp; routing checks).</summary>
        public readonly HashSet<int> SourceSpans = new();

        /// <summary>Exact validated transit features that registered at least one real link in <see cref="IntoDest"/>.</summary>
        public readonly List<ValidatedTransit> ValidatedTransits = new();

        /// <summary>Total count of registered (source -> dest) directed links.</summary>
        public int TotalSourceCount;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NavField, WarpLinks> _warpCache = new();

    private const float WarpBaseCost = 128f;
    private const float WarpSpeedEquivalent = 400f;
    private const float WarpVolumeSlack = 64f;

    /// <summary>Set false to build no warp links at all, for A/B against the pre-warp router.</summary>
    public static bool WarpsEnabled = true;

    private static ulong MixU64(ulong h, ulong v) => (h ^ v) * 1099511628211UL;
    private static ulong MixI32(ulong h, int v) => MixU64(h, (ulong)(uint)v);
    private static ulong MixF32(ulong h, float v) => MixU64(h, (ulong)(uint)BitConverter.SingleToInt32Bits(v));
    private static ulong MixVec3(ulong h, Vector3 v) => MixF32(MixF32(MixF32(h, v.X), v.Y), v.Z);
    private static ulong MixStr(ulong h, string? s)
    {
        if (string.IsNullOrEmpty(s)) return MixI32(h, 0);
        h = MixI32(h, s.Length);
        for (int i = 0; i < s.Length; i++)
            h = MixI32(h, s[i]);
        return h;
    }

    private static WarpCacheKey ComputeWarpCacheKey(
        MapFeatures features,
        bool hasTrace,
        ulong worldGeometryHash,
        bool warpsEnabled,
        float gravity)
    {
        ReadOnlySpan<MapFeature> span = features.AsSpan();
        ulong h = 14695981039346656037UL;
        h = MixI32(h, warpsEnabled ? 1 : 0);
        h = MixI32(h, hasTrace ? 1 : 0);
        h = MixU64(h, worldGeometryHash);
        h = MixI32(h, CompatRemaps.IsQ3Compat ? 1 : 0);
        h = MixF32(h, gravity);
        h = MixI32(h, span.Length);

        for (int i = 0; i < span.Length; i++)
        {
            ref readonly MapFeature f = ref span[i];
            if (f.Kind is not (MapFeatureKind.JumpPad or MapFeatureKind.Teleporter or MapFeatureKind.Warpzone or MapFeatureKind.Hurt))
                continue;
            h = MixI32(h, (int)f.Kind);
            h = MixVec3(h, f.Mins);
            h = MixVec3(h, f.Maxs);
            h = MixVec3(h, f.Centre);
            h = MixVec3(h, f.Exit);
            h = MixI32(h, f.HasResolvedExit ? 1 : 0);
            h = MixF32(h, f.TransitTime);
            h = MixF32(h, f.Damage);
            if (f.Source is { } s)
            {
                h = MixI32(h, s.Index);
                h = MixI32(h, s.IsFreed ? 1 : 0);
                h = MixI32(h, s.Active);
                h = MixI32(h, s.SpawnFlags);
                h = MixF32(h, s.Height);
                h = MixF32(h, s.Speed);
                h = MixF32(h, s.Count);
                h = MixF32(h, s.Team);
                h = MixF32(h, s.Dmg);
                h = MixVec3(h, s.MoveDir);
                h = MixVec3(h, s.AbsMin);
                h = MixVec3(h, s.AbsMax);
                h = MixStr(h, s.ClassName);
                h = MixStr(h, s.Target);
                if (s.Enemy is { } en)
                {
                    h = MixI32(h, en.Index);
                    h = MixI32(h, en.IsFreed ? 1 : 0);
                    h = MixStr(h, en.ClassName);
                    h = MixVec3(h, en.Origin);
                    h = MixVec3(h, en.Mins);
                    h = MixVec3(h, en.Maxs);
                }
                else
                {
                    h = MixI32(h, -1);
                }
            }
            else
            {
                h = MixI32(h, -2);
            }
        }

        return new WarpCacheKey(warpsEnabled, hasTrace, worldGeometryHash, span.Length, h);
    }

    /// <summary>
    /// Teach every distance field over <paramref name="field"/> about the map's validated pads, teleporters
    /// and warpzones. Keyed by input feature fingerprint + collision world so re-registering changed or empty
    /// features never returns stale links; <see cref="NavFieldIo.Version"/> stays 4.
    /// Rejects lethal/harmful/hurt-overlapping destination spans, blocked/unusable teleporter/warpzone exits,
    /// and physically broken or lethal jump-pad launch arcs (Wave 16 F2).
    /// </summary>
    public static (int Dests, int Sources) RegisterWarps(NavField field, MapFeatures features)
        => RegisterWarps(field, features, world: null);

    /// <inheritdoc cref="RegisterWarps(NavField, MapFeatures)"/>
    public static (int Dests, int Sources) RegisterWarps(NavField field, MapFeatures features, CollisionWorld? world)
    {
        CollisionWorld? boundWorld = field.BoundWorld;
        bool hasBoundOwner = boundWorld is not null || field.OwnerCollisionWorldId != 0;
        if (world is not null && hasBoundOwner && !field.IsAuthoritativeCollisionWorld(world))
        {
            // Foreign CollisionWorld or stale/divergent ShareForThread snapshot:
            // NEVER mutate field.LethalHurtBoxes, cached SpanIndex, or cached WarpLinks!
            return (0, 0);
        }

        ITraceService? trace = null;
        ulong worldHash = 0UL;
        if (world is not null)
        {
            trace = new TraceService(world);
            worldHash = MixU64(world.GetGeometryHash(), (ulong)world.StaticGeometryVersion);
        }
        else if (Api.Services is not null && Api.Services.Trace is TraceService ts && field.MatchesCollisionWorld(ts.World))
        {
            trace = ts;
            worldHash = MixU64(ts.World.GetGeometryHash(), (ulong)ts.World.StaticGeometryVersion);
        }
        else if (boundWorld is not null)
        {
            worldHash = MixU64(boundWorld.GetGeometryHash(), (ulong)boundWorld.StaticGeometryVersion);
        }

        field.BindLethalHurtBoxes(features);

        float gravity = Api.Services is not null && Api.Cvars.GetFloat("sv_gravity") is > 0f and float svG
            ? svG
            : 800f;

        WarpCacheKey key = ComputeWarpCacheKey(features, trace is not null, worldHash, WarpsEnabled, gravity);

        if (!WarpsEnabled || features.Count == 0)
        {
            if (world is not null && hasBoundOwner && !field.IsAuthoritativeCollisionWorld(world))
                return (0, 0);
            if (_warpCache.TryGetValue(field, out WarpLinks? existingEmpty)
                && existingEmpty.Key == key
                && existingEmpty.IntoDest.Count == 0)
            {
                return (0, 0);
            }
            _warpCache.AddOrUpdate(field, new WarpLinks(key));
            return (0, 0);
        }

        if (_warpCache.TryGetValue(field, out WarpLinks? existing) && existing.Key == key)
            return (existing.IntoDest.Count, existing.TotalSourceCount);

        CollisionWorld? validationWorld = world
            ?? (trace is TraceService tsWorld ? tsWorld.World : null)
            ?? boundWorld;
        SpanIndex index = GetOrBuildSpanIndex(field, validationWorld);
        var links = new WarpLinks(key);

        ReadOnlySpan<MapFeature> allFeatures = features.AsSpan();
        for (int fi = 0; fi < allFeatures.Length; fi++)
        {
            ref readonly MapFeature f = ref allFeatures[fi];
            if (f.Kind is not (MapFeatureKind.JumpPad or MapFeatureKind.Teleporter or MapFeatureKind.Warpzone)) continue;
            if (f.Kind == MapFeatureKind.Warpzone && f.Exit == Vector3.Zero) continue;
            if (f.Source is null && f.Exit == Vector3.Zero) continue;

            int dest;
            bool usedBalconyAirStrafe = false;
            bool valid = f.Kind == MapFeatureKind.JumpPad
                ? ValidateJumpPadWarp(field, index, in f, features, trace, gravity, out dest, out usedBalconyAirStrafe)
                : ValidateTeleporterOrWarpzoneExit(field, index, in f, features, trace, out dest);
            if (!valid || dest < 0) continue;

            // Validated jump pads carry a modest execution-risk margin (+256 qu direct ballistic landing,
            // +512 qu vertical-elevator balcony) so Dijkstra prefers adjacent walkable stairs/ramps when
            // nearly equivalent while still routing through validated pads for real vertical/chasm shortcuts.
            float padMargin = f.Kind == MapFeatureKind.JumpPad
                ? (usedBalconyAirStrafe ? 512f : 256f)
                : 0f;
            float cost = WarpBaseCost + f.TransitTime * WarpSpeedEquivalent + padMargin;
            if (!links.IntoDest.TryGetValue(dest, out var sources))
                links.IntoDest[dest] = sources = new List<(int, float)>();

            // Register source spans whose standing player hull overlaps the trigger volume (with modest
            // lip/quantization tolerance so recessed floor pads always register without pulling far-off cells).
            Vector3 pMins = SpawnSystem.PlayerMins;
            Vector3 pMaxs = SpawnSystem.PlayerMaxs;
            const float touchTol = 8f;
            float minTriggerZ = f.Mins.Z - (pMaxs.Z - pMins.Z) - touchTol;
            float maxTriggerZ = f.Maxs.Z + 24f;
            bool registeredFeatureEdge = false;

            for (float wy = f.Mins.Y - NavField.CellSize; wy <= f.Maxs.Y + NavField.CellSize; wy += NavField.CellSize)
            {
                for (float wx = f.Mins.X - NavField.CellSize; wx <= f.Maxs.X + NavField.CellSize; wx += NavField.CellSize)
                {
                    if (!field.TryCell(new Vector3(wx, wy, f.Centre.Z), out int cx, out int cy)) continue;
                    Vector3 cc = field.CellCentre(cx, cy);
                    if (cc.X + pMaxs.X + touchTol < f.Mins.X || cc.X + pMins.X - touchTol > f.Maxs.X) continue;
                    if (cc.Y + pMaxs.Y + touchTol < f.Mins.Y || cc.Y + pMins.Y - touchTol > f.Maxs.Y) continue;

                    ReadOnlySpan<FloorSpan> col = field.Column(cx, cy);
                    int colStart = index.Start[cy * field.Width + cx];
                    for (int t = 0; t < col.Length; t++)
                    {
                        NavContent c = (NavContent)col[t].Content;
                        if ((c & NavContent.Standable) == 0) continue;
                        if ((c & (NavContent.Lethal | NavContent.Void)) != 0) continue;
                        int src = colStart + t;
                        float srcFloorZ = index.SettledFloorZ[src];
                        if (srcFloorZ < minTriggerZ || srcFloorZ > maxTriggerZ) continue;
                        if (src == dest) continue;
                        long edgeKey = ((long)src << 32) | (uint)dest;
                        if (!links.EdgeKinds.ContainsKey(edgeKey))
                        {
                            sources.Add((src, cost));
                            links.SourceSpans.Add(src);
                            links.EdgeKinds[edgeKey] = (byte)f.Kind;
                            links.TotalSourceCount++;
                            registeredFeatureEdge = true;
                        }
                        else if (links.EdgeKinds[edgeKey] == (byte)f.Kind)
                        {
                            registeredFeatureEdge = true;
                        }
                    }
                }
            }
            if (sources.Count == 0 && field.TryCell(f.Centre, out int fcx, out int fcy))
            {
                // Fallback for thin/wall-flush triggers smaller than one nav cell: bind the closest center span.
                ReadOnlySpan<FloorSpan> col = field.Column(fcx, fcy);
                int fColStart = index.Start[fcy * field.Width + fcx];
                for (int t = 0; t < col.Length; t++)
                {
                    NavContent c = (NavContent)col[t].Content;
                    if ((c & NavContent.Standable) == 0 || (c & (NavContent.Lethal | NavContent.Void)) != 0) continue;
                    int src = fColStart + t;
                    float srcFloorZ = index.SettledFloorZ[src];
                    if (srcFloorZ < f.Mins.Z - WarpVolumeSlack || srcFloorZ > f.Maxs.Z + WarpVolumeSlack) continue;
                    if (src == dest) continue;
                    long edgeKey = ((long)src << 32) | (uint)dest;
                    if (!links.EdgeKinds.ContainsKey(edgeKey))
                    {
                        sources.Add((src, cost));
                        links.SourceSpans.Add(src);
                        links.EdgeKinds[edgeKey] = (byte)f.Kind;
                        links.TotalSourceCount++;
                        registeredFeatureEdge = true;
                    }
                    else if (links.EdgeKinds[edgeKey] == (byte)f.Kind)
                    {
                        registeredFeatureEdge = true;
                    }
                }
            }
            if (sources.Count == 0)
            {
                links.IntoDest.Remove(dest);
            }
            else if (registeredFeatureEdge)
            {
                links.ValidatedTransits.Add(new ValidatedTransit(f.Kind, f.Source, f.Mins, f.Maxs, f.Exit, dest));
            }
        }

        if (world is not null && hasBoundOwner && !field.IsAuthoritativeCollisionWorld(world))
            return (0, 0);
        _warpCache.AddOrUpdate(field, links);
        return (links.IntoDest.Count, links.TotalSourceCount);
    }

    /// <summary>
    /// Verify a warp destination span is standable, non-lethal, non-void, non-harmful, free of hurt-box
    /// overlap, and (when collision traces are available) clear of lava/slime/sky contents (Wave 16 F2).
    /// </summary>
    private static bool IsValidWarpDestinationSpan(NavField field, SpanIndex index, int spanIdx,
        MapFeatures features, ITraceService? trace)
    {
        if ((uint)spanIdx >= (uint)index.Total) return false;
        ref readonly FloorSpan sp = ref field.SpanAt(spanIdx);
        if (!sp.Has(NavContent.Standable)) return false;
        if (sp.Has(NavContent.Lethal | NavContent.Void | NavContent.Harmful)) return false;

        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;
        Vector3 pos = new(index.FlatWorldX[spanIdx], index.FlatWorldY[spanIdx], index.SettledFloorZ[spanIdx] + OriginAboveFloor);
        if (features.OverlapsHurtBox(pos + mins, pos + maxs)) return false;

        if (trace is not null)
        {
            int pc = trace.PointContents(pos)
                | trace.PointContents(new Vector3(pos.X, pos.Y, pos.Z + mins.Z + 4f));
            if ((pc & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;
        }
        return true;
    }

    private static int FindNearestSafeSameLayerSpan(NavField field, SpanIndex index, Vector3 pos,
        MapFeatures features, ITraceService? trace, int maxRadiusCells = 1)
    {
        if (!field.TryCell(pos, out int cx, out int cy))
            return -1;

        int direct = SpanUnderStatic(field, index, cx, cy, pos.Z);
        if (direct >= 0
            && MathF.Abs(index.SettledFloorZ[direct] + OriginAboveFloor - pos.Z) <= BotNavigation.JumpStepHeight
            && IsValidWarpDestinationSpan(field, index, direct, features, trace))
        {
            return direct;
        }

        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;
        int bestIdx = -1;
        float bestDistSq = float.MaxValue;
        int w = field.Width, h = field.Height;
        for (int dy = -maxRadiusCells; dy <= maxRadiusCells; dy++)
        {
            int ny = cy + dy;
            if ((uint)ny >= (uint)h) continue;
            for (int dx = -maxRadiusCells; dx <= maxRadiusCells; dx++)
            {
                int nx = cx + dx;
                if ((uint)nx >= (uint)w) continue;
                int c = ny * w + nx;
                int colStart = index.Start[c];
                ReadOnlySpan<FloorSpan> col = field.Column(nx, ny);
                for (int i = 0; i < col.Length; i++)
                {
                    int idx = colStart + i;
                    float sz = index.SettledFloorZ[idx] + OriginAboveFloor;
                    if (MathF.Abs(sz - pos.Z) > BotNavigation.JumpStepHeight) continue;
                    if (!IsValidWarpDestinationSpan(field, index, idx, features, trace)) continue;
                    float ox = index.FlatWorldX[idx] - pos.X;
                    float oy = index.FlatWorldY[idx] - pos.Y;
                    float oz = sz - pos.Z;
                    float dSq = ox * ox + oy * oy + oz * oz * 4f;
                    if (dSq >= bestDistSq) continue;

                    if (trace is not null && (Math.Abs(dx) > 1 || Math.Abs(dy) > 1))
                    {
                        Vector3 destPos = new(index.FlatWorldX[idx], index.FlatWorldY[idx], sz);
                        if (features.SweptHullOverlapsHurt(pos, destPos, mins, maxs)) continue;
                        Vector3 s0 = new(pos.X, pos.Y, MathF.Max(pos.Z, sz) + 4f);
                        Vector3 s1 = new(destPos.X, destPos.Y, MathF.Max(pos.Z, sz) + 4f);
                        TraceResult tr = trace.Trace(s0, mins, maxs, s1, MoveFilter.NoMonsters, LivePlayerTraceMover);
                        if (tr.StartSolid || tr.AllSolid || tr.Fraction < 0.95f) continue;
                    }
                    bestDistSq = dSq;
                    bestIdx = idx;
                }
            }
        }
        return bestIdx;
    }

    /// <summary>
    /// For tight indoor vertical-elevator jump pads (rise &lt;= 420 qu, non-void drop) whose unobstructed upward
    /// hull sweep cleanly reaches <paramref name="exitPos"/> before falling back down the shaft under zero
    /// air-control input, resolve the closest hull-reachable safe non-lethal upper balcony span within 96 qu.
    /// </summary>
    private static int FindNearestSafeExitBalconySpan(NavField field, SpanIndex index, Vector3 exitPos,
        Vector3 startPos, MapFeatures features, ITraceService trace)
    {
        if (!field.TryCell(exitPos, out int cx, out int cy))
            return -1;
        if (exitPos.Z - startPos.Z > 420f)
            return -1;

        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;
        float minUpperZ = startPos.Z + 48f;
        int bestIdx = -1;
        float bestDistSq = float.MaxValue;
        int w = field.Width, h = field.Height;
        const int radius = 3;
        const float maxHorizSq = 96f * 96f;

        for (int dy = -radius; dy <= radius; dy++)
        {
            int ny = cy + dy;
            if ((uint)ny >= (uint)h) continue;
            for (int dx = -radius; dx <= radius; dx++)
            {
                int nx = cx + dx;
                if ((uint)nx >= (uint)w) continue;
                int c = ny * w + nx;
                int colStart = index.Start[c];
                ReadOnlySpan<FloorSpan> col = field.Column(nx, ny);
                for (int i = 0; i < col.Length; i++)
                {
                    int idx = colStart + i;
                    float sz = index.SettledFloorZ[idx] + OriginAboveFloor;
                    if (sz < minUpperZ) continue;
                    if (sz < exitPos.Z - 128f || sz > exitPos.Z + 32f) continue;
                    if (!IsValidWarpDestinationSpan(field, index, idx, features, trace)) continue;

                    Vector3 destPos = new(index.FlatWorldX[idx], index.FlatWorldY[idx], sz);
                    float ox = destPos.X - exitPos.X;
                    float oy = destPos.Y - exitPos.Y;
                    if (ox * ox + oy * oy > maxHorizSq) continue;
                    float oz = destPos.Z - exitPos.Z;
                    float dSq = ox * ox + oy * oy + oz * oz * 0.5f;
                    if (dSq >= bestDistSq) continue;

                    float stepZ = MathF.Max(exitPos.Z, destPos.Z + 4f);
                    Vector3 apexProbe = new(exitPos.X, exitPos.Y, stepZ);
                    Vector3 overBalcony = new(destPos.X, destPos.Y, stepZ);
                    if (features.SweptHullOverlapsHurt(apexProbe, overBalcony, mins, maxs)
                        || features.SweptHullOverlapsHurt(overBalcony, destPos, mins, maxs))
                    {
                        continue;
                    }
                    TraceResult hTr = trace.Trace(apexProbe, mins, maxs, overBalcony, MoveFilter.NoMonsters, LivePlayerTraceMover);
                    if (hTr.StartSolid || hTr.AllSolid || hTr.Fraction < 0.95f)
                        continue;
                    TraceResult dTr = trace.Trace(overBalcony, mins, maxs, destPos, MoveFilter.NoMonsters, LivePlayerTraceMover);
                    if (dTr.StartSolid || dTr.AllSolid)
                        continue;
                    if ((dTr.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
                        || (dTr.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
                    {
                        continue;
                    }

                    bestDistSq = dSq;
                    bestIdx = idx;
                }
            }
        }
        return bestIdx;
    }

    /// <summary>
    /// Validate teleporter and warpzone exits with exact <see cref="Teleporters.TryResolveUsableDestination"/>
    /// usability rules, an occupiable standing player hull, non-lethal floor below, and zero overlap with solid
    /// geometry, lava/slime/sky, or <c>trigger_hurt</c> volumes (Wave 16 F2).
    /// </summary>
    private static bool ValidateTeleporterOrWarpzoneExit(NavField field, SpanIndex index, in MapFeature f,
        MapFeatures features, ITraceService? trace, out int destSpan)
    {
        destSpan = -1;
        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;
        Vector3 rawExit = f.Exit;

        if (f.Kind == MapFeatureKind.Teleporter)
        {
            if (f.Source is not null)
            {
                if (!Teleporters.TryResolveUsableDestination(f.Source, out Entity? resolvedDest) || resolvedDest is null)
                    return false;
                rawExit = resolvedDest.Origin;
            }
            else if (rawExit == Vector3.Zero || rawExit == f.Centre)
            {
                return false;
            }
        }
        else if (rawExit == Vector3.Zero || rawExit == f.Centre)
        {
            return false;
        }

        Vector3 exitOrg = f.Kind == MapFeatureKind.Teleporter
            ? rawExit + new Vector3(0f, 0f, Teleporters.DestZNudge)
            : rawExit;

        if (features.OverlapsHurtBox(exitOrg + mins, exitOrg + maxs))
            return false;

        Vector3 settled = exitOrg;
        if (trace is not null)
        {
            // Occupiable player hull check (allowing <= 2 qu floor-contact nudge matching PlayerPhysics).
            TraceResult occ = trace.Trace(exitOrg, mins, maxs, exitOrg, MoveFilter.NoMonsters, LivePlayerTraceMover);
            if (occ.StartSolid || occ.AllSolid)
            {
                Vector3 lifted = exitOrg + new Vector3(0f, 0f, 2f);
                occ = trace.Trace(lifted, mins, maxs, lifted, MoveFilter.NoMonsters, LivePlayerTraceMover);
                if (occ.StartSolid || occ.AllSolid)
                    return false;
                exitOrg = lifted;
            }

            int pcExit = trace.PointContents(exitOrg)
                | trace.PointContents(new Vector3(exitOrg.X, exitOrg.Y, exitOrg.Z + mins.Z + 4f));
            if ((pcExit & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;

            // Verify a survivable non-lethal walkable floor exists underneath the exit hull.
            TraceResult down = trace.Trace(exitOrg, mins, maxs,
                exitOrg - new Vector3(0f, 0f, 400f), MoveFilter.NoMonsters, LivePlayerTraceMover);
            if (down.StartSolid || down.AllSolid || down.Fraction >= 1f
                || down.PlaneNormal.Z < NavField.MinWalkableSlope)
            {
                return false;
            }
            if ((down.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
                || (down.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
            {
                return false;
            }

            settled = down.EndPos;
            if (features.SweptHullOverlapsHurt(exitOrg, settled, mins, maxs)
                || features.OverlapsHurtBox(settled + mins, settled + maxs))
            {
                return false;
            }

            int pcLand = trace.PointContents(settled)
                | trace.PointContents(new Vector3(settled.X, settled.Y, settled.Z + mins.Z + 4f));
            if ((pcLand & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;

            int spanIdx = FindNearestSafeSameLayerSpan(field, index, settled, features, trace);
            if (spanIdx < 0)
                return false;
            destSpan = spanIdx;
            return true;
        }

        // Geometry-only fallback when no live CollisionWorld trace is bound.
        if (!field.TryCell(rawExit, out int ex, out int ey))
            return false;
        int fallbackDest = SpanUnderStatic(field, index, ex, ey, rawExit.Z);
        if (fallbackDest < 0 || !IsValidWarpDestinationSpan(field, index, fallbackDest, features, trace: null))
            return false;
        destSpan = fallbackDest;
        return true;
    }

    /// <summary>
    /// Validate jump-pad launch edges using the exact <see cref="Jumppads.TryComputeLaunchVelocity"/> solver
    /// shared with runtime launches, gravity, standing player hull clearance, hurt-box sweep safety, and
    /// non-lethal landing floor validation (Wave 16 F2).
    /// </summary>
    private static bool ValidateJumpPadWarp(NavField field, SpanIndex index, in MapFeature f,
        MapFeatures features, ITraceService? trace, float gravity, out int destSpan, out bool usedBalconyAirStrafe)
    {
        destSpan = -1;
        usedBalconyAirStrafe = false;
        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;

        // 1. Find a standable launch origin inside the pad trigger volume (standing player origin above pad floor).
        bool foundSrcSpan = false;
        float bestSrcDistSq = float.MaxValue;
        Vector3 bestSrcPos = new(f.Centre.X, f.Centre.Y, f.Mins.Z + OriginAboveFloor + 1f);
        for (float wy = f.Mins.Y; wy <= f.Maxs.Y + NavField.CellSize; wy += NavField.CellSize)
        {
            for (float wx = f.Mins.X; wx <= f.Maxs.X + NavField.CellSize; wx += NavField.CellSize)
            {
                if (!field.TryCell(new Vector3(wx, wy, f.Centre.Z), out int cx, out int cy)) continue;
                ReadOnlySpan<FloorSpan> col = field.Column(cx, cy);
                int colStart = index.Start[cy * field.Width + cx];
                Vector3 cc = field.CellCentre(cx, cy);
                for (int t = 0; t < col.Length; t++)
                {
                    NavContent c = (NavContent)col[t].Content;
                    if ((c & NavContent.Standable) == 0 || (c & (NavContent.Lethal | NavContent.Void)) != 0) continue;
                    float sfz = index.SettledFloorZ[colStart + t];
                    if (sfz < f.Mins.Z - WarpVolumeSlack || sfz > f.Maxs.Z + WarpVolumeSlack) continue;
                    float dx = cc.X - f.Centre.X;
                    float dy = cc.Y - f.Centre.Y;
                    float dSq = dx * dx + dy * dy;
                    if (dSq < bestSrcDistSq)
                    {
                        bestSrcDistSq = dSq;
                        bestSrcPos = new Vector3(cc.X, cc.Y, sfz + OriginAboveFloor + 1f);
                        foundSrcSpan = true;
                    }
                }
            }
        }

        Vector3 startPos = foundSrcSpan
            ? new Vector3(f.Centre.X, f.Centre.Y, bestSrcPos.Z)
            : bestSrcPos;

        if (trace is not null)
        {
            // Settle startPos cleanly onto the actual pad surface (handles tilted/beveled dish jump pads whose
            // BSP surface sits slightly above the quantized NavField FloorZ).
            bool settledStart = false;
            ReadOnlySpan<Vector3> candidates = stackalloc Vector3[]
            {
                startPos,
                bestSrcPos,
                new Vector3(f.Centre.X, f.Centre.Y, f.Maxs.Z + OriginAboveFloor + 2f),
            };
            for (int ci = 0; ci < candidates.Length; ci++)
            {
                Vector3 c = candidates[ci];
                TraceResult occ = trace.Trace(c, mins, maxs, c, MoveFilter.NoMonsters, LivePlayerTraceMover);
                if (!occ.StartSolid && !occ.AllSolid)
                {
                    startPos = c;
                    settledStart = true;
                    break;
                }
                Vector3 high = new(c.X, c.Y, MathF.Max(c.Z, f.Maxs.Z + OriginAboveFloor) + 28f);
                TraceResult settleTr = trace.Trace(high, mins, maxs, c - new Vector3(0f, 0f, 16f), MoveFilter.NoMonsters, LivePlayerTraceMover);
                if (!settleTr.StartSolid && !settleTr.AllSolid)
                {
                    Vector3 lifted = settleTr.EndPos + new Vector3(0f, 0f, 2f);
                    TraceResult check = trace.Trace(lifted, mins, maxs, lifted, MoveFilter.NoMonsters, LivePlayerTraceMover);
                    if (!check.StartSolid && !check.AllSolid)
                    {
                        startPos = lifted;
                        settledStart = true;
                        break;
                    }
                }
            }
            if (!settledStart)
                return false;
        }

        // 2. Compute the EXACT launch vector applied by Jumppads.cs at runtime (including PushStatic, height=0,
        //    movedir, missing-target rejection, and trigger_push_velocity spawnflag semantics).
        Vector3 launchVel;
        Vector3 targetPos;
        bool hasExplicitTarget;

        if (f.Source is { } src)
        {
            if (src.IsFreed || src.Active == MapMover.ActiveNot)
                return false;

            bool isVelocityPad = src.ClassName == "trigger_push_velocity";
            if (isVelocityPad && src.Team != 0f)
                return false;

            Entity? tgt = src.Enemy is { IsFreed: false } ? src.Enemy : null;
            if (tgt is null && !string.IsNullOrEmpty(src.Target) && Api.Services is not null)
            {
                foreach (Entity d in MapMover.FindByTargetName(src.Target))
                {
                    if (!d.IsFreed) { tgt = d; break; }
                }
            }
            if (!string.IsNullOrEmpty(src.Target) && tgt is null)
                return false;
            if (isVelocityPad && tgt is null)
                return false;

            hasExplicitTarget = tgt is not null;
            targetPos = tgt is not null ? tgt.Origin + (tgt.Mins + tgt.Maxs) * 0.5f : f.Exit;

            Vector3 approachVel = Vector3.Zero;
            if (isVelocityPad && (src.SpawnFlags & Jumppads.PvPlayerDirXy) != 0 && tgt is not null)
            {
                Vector3 flatToTgt = new(targetPos.X - startPos.X, targetPos.Y - startPos.Y, 0f);
                if (flatToTgt.LengthSquared() > 1e-4f)
                    approachVel = Vector3.Normalize(flatToTgt);
            }

            if (!Jumppads.TryComputeLaunchVelocity(src, startPos, approachVel, toucherGravity: 0f, tgt,
                    isVelocityPad, alreadyPushed: false, out launchVel, gravityOverride: gravity))
            {
                return false;
            }
        }
        else
        {
            if (f.Exit == Vector3.Zero || f.Exit == f.Centre)
                return false;
            hasExplicitTarget = true;
            targetPos = f.Exit;
            launchVel = Jumppads.CalculateVelocity(startPos, targetPos, ht: 0f, entityGravity: 0f, gravityOverride: gravity);
        }

        if (!float.IsFinite(launchVel.X) || !float.IsFinite(launchVel.Y) || !float.IsFinite(launchVel.Z)
            || launchVel.LengthSquared() < 1f)
        {
            return false;
        }

        // 3. Geometry-only fallback (unit tests without CollisionWorld): verify exact ballistic reachability,
        //    sample parabolic arc for hurt boxes, and validate destination span.
        if (trace is null)
        {
            if (!hasExplicitTarget)
                return false;

            Vector3 flatDelta = new(targetPos.X - startPos.X, targetPos.Y - startPos.Y, 0f);
            float horizDist = flatDelta.Length();
            float vHoriz = MathF.Sqrt(launchVel.X * launchVel.X + launchVel.Y * launchVel.Y);
            float tTotal = f.TransitTime > 0.05f ? f.TransitTime : 1.0f;

            if (horizDist > 96f)
            {
                if (vHoriz < 1e-3f)
                    return false;
                float align = (flatDelta.X * launchVel.X + flatDelta.Y * launchVel.Y) / (horizDist * vHoriz);
                if (align < 0.5f)
                    return false;
                float tReach = horizDist / vHoriz;
                float zAtReach = startPos.Z + launchVel.Z * tReach - 0.5f * gravity * tReach * tReach;
                if (zAtReach < targetPos.Z - 128f)
                    return false;
                tTotal = tReach;
            }
            else if (targetPos.Z - startPos.Z > 48f)
            {
                float apexZ = startPos.Z + (launchVel.Z > 0f ? (launchVel.Z * launchVel.Z) / (2f * gravity) : 0f);
                if (apexZ < targetPos.Z - 32f)
                    return false;
            }

            Vector3 prevP = startPos;
            const int arcSamples = 16;
            for (int k = 1; k <= arcSamples; k++)
            {
                float t = tTotal * (k / (float)arcSamples);
                Vector3 curP = new(
                    startPos.X + launchVel.X * t,
                    startPos.Y + launchVel.Y * t,
                    startPos.Z + launchVel.Z * t - 0.5f * gravity * t * t);
                if (features.SweptHullOverlapsHurt(prevP, curP, mins, maxs))
                    return false;
                prevP = curP;
            }

            if (!field.TryCell(targetPos, out int ex, out int ey)) return false;
            int fallbackDest = SpanUnderStatic(field, index, ex, ey, targetPos.Z);
            if (fallbackDest < 0 || !IsValidWarpDestinationSpan(field, index, fallbackDest, features, trace: null))
                return false;
            destSpan = fallbackDest;
            return true;
        }

        // 4. Full physical ballistic player-hull sweep under actual gravity.
        const float stepDt = 2f / 64f;
        float maxFlightSec = Math.Clamp(MathF.Max(f.TransitTime + 1.5f, 3.0f), 2.0f, 6.0f);
        int maxSteps = (int)MathF.Ceiling(maxFlightSec / stepDt);
        float minAllowedZ = MathF.Min(startPos.Z, hasExplicitTarget ? targetPos.Z : startPos.Z) - 1024f;

        Vector3 pos = startPos;
        Vector3 vel = launchVel;
        bool landed = false;
        Vector3 landPos = Vector3.Zero;
        int wallHits = 0;
        float minDistToExit = hasExplicitTarget ? (startPos - targetPos).Length() : 0f;
        float maxReachedZ = startPos.Z;
        bool hitCeilingBeforeExit = false;

        for (int step = 0; step < maxSteps; step++)
        {
            Vector3 nextVel = new(vel.X, vel.Y, vel.Z - gravity * stepDt);
            Vector3 nextPos = pos + (vel + nextVel) * (0.5f * stepDt);

            if (features.SweptHullOverlapsHurt(pos, nextPos, mins, maxs))
                return false;

            TraceResult tr = trace.Trace(pos, mins, maxs, nextPos, MoveFilter.NoMonsters, LivePlayerTraceMover);
            if (tr.AllSolid || (tr.StartSolid && step > 0))
                return false;
            if (tr.StartSolid)
            {
                pos.Z += 4f;
                tr = trace.Trace(pos, mins, maxs, nextPos, MoveFilter.NoMonsters, LivePlayerTraceMover);
                if (tr.StartSolid || tr.AllSolid)
                    return false;
            }
            if ((tr.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
                || (tr.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
            {
                return false;
            }

            int pc = trace.PointContents(tr.EndPos);
            if ((pc & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;

            if (hasExplicitTarget)
            {
                float dExit = (tr.EndPos - targetPos).Length();
                if (dExit < minDistToExit) minDistToExit = dExit;
            }
            if (tr.EndPos.Z > maxReachedZ) maxReachedZ = tr.EndPos.Z;

            if (tr.Fraction < 1f)
            {
                if (tr.PlaneNormal.Z >= NavField.MinWalkableSlope)
                {
                    // Ignore a grazing floor contact on the launch tick while still rising off the pad.
                    if (step < 3 && vel.Z > 0f && (tr.EndPos - startPos).LengthSquared() < 48f * 48f)
                    {
                        pos = tr.EndPos + new Vector3(0f, 0f, 2f);
                        vel = nextVel;
                        continue;
                    }
                    landPos = tr.EndPos;
                    landed = true;
                    break;
                }

                if (hasExplicitTarget && tr.PlaneNormal.Z < -0.5f && tr.EndPos.Z < targetPos.Z - 32f)
                    hitCeilingBeforeExit = true;

                // Wall or ceiling collision: clip velocity along the plane (matching PlayerPhysics) and keep simulating
                // so a blocking ceiling either drops the bot back onto the pad (rejected below) or into hazard.
                float vn = Vector3.Dot(nextVel, tr.PlaneNormal);
                if (vn < 0f)
                    nextVel -= tr.PlaneNormal * vn;
                wallHits++;
                if (wallHits > 8)
                    return false;
                pos = tr.EndPos + tr.PlaneNormal * 0.25f;
                vel = nextVel;
                continue;
            }

            pos = nextPos;
            vel = nextVel;
            if (pos.Z < minAllowedZ)
                return false;
        }

        bool reachedExitCleanly = hasExplicitTarget
            && !hitCeilingBeforeExit
            && minDistToExit <= 96f
            && maxReachedZ >= targetPos.Z - 32f;
        bool fellBackOntoPad = landed
            && (landPos - startPos).LengthSquared() <= 64f * 64f
            && (!hasExplicitTarget || (targetPos - startPos).LengthSquared() > 96f * 96f);
        bool fellFarBelowExit = hasExplicitTarget && (!landed || (targetPos.Z - landPos.Z > 128f));

        // Tight indoor vertical-elevator jump pads (e.g. catharsis/monstrosity_a6): unobstructed ascent reaches
        // targetPos cleanly and lands on safe indoor floor below; resolve the hull-reachable upper balcony (<= 96 qu).
        if (reachedExitCleanly && landed && (fellBackOntoPad || fellFarBelowExit))
        {
            int balconySpan = FindNearestSafeExitBalconySpan(field, index, targetPos, startPos, features, trace);
            if (balconySpan >= 0)
            {
                destSpan = balconySpan;
                usedBalconyAirStrafe = true;
                return true;
            }
        }

        // Require actual physical ballistic landing on a safe non-lethal floor.
        if (!landed || fellBackOntoPad)
            return false;

        // Reject pads whose trajectory missed the intended exit and dropped far below and away from it.
        if (hasExplicitTarget)
        {
            float horizMiss = MathF.Sqrt(
                (landPos.X - targetPos.X) * (landPos.X - targetPos.X)
                + (landPos.Y - targetPos.Y) * (landPos.Y - targetPos.Y));
            if (targetPos.Z - landPos.Z > 160f && horizMiss > 192f)
                return false;
        }

        TraceResult landOcc = trace.Trace(landPos, mins, maxs, landPos, MoveFilter.NoMonsters, LivePlayerTraceMover);
        if (landOcc.StartSolid || landOcc.AllSolid)
            return false;
        if (features.OverlapsHurtBox(landPos + mins, landPos + maxs))
            return false;
        int pcLand = trace.PointContents(landPos)
            | trace.PointContents(new Vector3(landPos.X, landPos.Y, landPos.Z + mins.Z + 4f));
        if ((pcLand & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
            return false;

        int resolved = FindNearestSafeSameLayerSpan(field, index, landPos, features, trace);
        if (resolved < 0 && hasExplicitTarget && (landPos - targetPos).LengthSquared() <= 160f * 160f)
            resolved = FindNearestSafeSameLayerSpan(field, index, targetPos, features, trace);
        if (resolved < 0)
            return false;

        destSpan = resolved;
        return true;
    }

    internal static bool HasWarpCacheEntry(NavField field)
        => _warpCache.TryGetValue(field, out _);

    internal static bool HasValidatedTransitFeature(NavField field, in MapFeature feature)
    {
        if (!_warpCache.TryGetValue(field, out WarpLinks? warps)
            || warps.ValidatedTransits.Count == 0
            || warps.IntoDest.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < warps.ValidatedTransits.Count; i++)
        {
            ValidatedTransit vt = warps.ValidatedTransits[i];
            if (vt.MatchesFeature(in feature)
                && warps.IntoDest.TryGetValue(vt.DestSpan, out var srcs)
                && srcs.Count > 0)
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryResolveSameLayerSpanStatic(NavField field, SpanIndex index, Vector3 world, out int spanIdx)
    {
        spanIdx = -1;
        if (!field.TryCell(world, out int cx, out int cy))
            return false;
        int c = cy * field.Width + cx;
        int colStart = index.Start[c];
        int colCount = index.Count[c];
        float[] effFloorZ = index.SettledFloorZ;
        float feet = FeetResolution ? world.Z - OriginAboveFloor : world.Z;
        float probe = feet + BotNavigation.StepHeight;
        float originOffset = FeetResolution ? OriginAboveFloor : 0f;
        for (int i = 0; i < colCount; i++)
        {
            float fz = effFloorZ[colStart + i];
            if (fz <= probe)
            {
                if (MathF.Abs(fz + originOffset - world.Z) <= BotNavigation.JumpStepHeight)
                {
                    spanIdx = colStart + i;
                    return true;
                }
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// True ONLY when <paramref name="origin"/> sits inside a transit feature that actually registered at least
    /// one validated link in <see cref="RegisterWarps"/> for <paramref name="field"/> (and whose grounded span,
    /// when present, matches an exact registered directed transit edge in <c>EdgeKinds</c>). Zero heap allocations.
    /// </summary>
    internal static bool IsInsideValidatedTransit(NavField? field, Vector3 origin, MapFeatures features,
        MapFeatureKind filterKind = MapFeatureKind.None)
    {
        if (field is null
            || !_warpCache.TryGetValue(field, out WarpLinks? warps)
            || warps.ValidatedTransits.Count == 0
            || warps.IntoDest.Count == 0)
        {
            return false;
        }

        SpanIndex index = GetOrBuildSpanIndex(field);
        bool hasSpan = TryResolveSameLayerSpanStatic(field, index, origin, out int srcSpan);

        ReadOnlySpan<MapFeature> all = features.AsSpan();
        for (int i = 0; i < all.Length; i++)
        {
            ref readonly MapFeature f = ref all[i];
            if (filterKind != MapFeatureKind.None)
            {
                if (f.Kind != filterKind) continue;
            }
            else if (f.Kind is not (MapFeatureKind.JumpPad or MapFeatureKind.Teleporter or MapFeatureKind.Warpzone))
            {
                continue;
            }

            if (!f.Contains(origin)) continue;

            for (int vi = 0; vi < warps.ValidatedTransits.Count; vi++)
            {
                ValidatedTransit vt = warps.ValidatedTransits[vi];
                if (!vt.MatchesFeature(in f)) continue;
                if (!warps.IntoDest.TryGetValue(vt.DestSpan, out var srcs) || srcs.Count == 0) continue;

                if (hasSpan)
                {
                    if (warps.EdgeKinds.TryGetValue(((long)srcSpan << 32) | (uint)vt.DestSpan, out byte ek)
                        && ek == (byte)vt.Kind)
                    {
                        return true;
                    }
                }
                else
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// True when following this route's shortest-path parent pointers from <paramref name="from"/> for up to
    /// <paramref name="lookahead"/> traverses an actual verified warp/pad/teleporter edge registered on
    /// <see cref="NavField"/> (never true for an unused nearby pad or unverified long hop). Zero heap allocations.
    /// </summary>
    public bool RouteStepUsesVerifiedTransit(Vector3 from, float lookahead)
    {
        if (!_warpCache.TryGetValue(_field, out WarpLinks? warps) || warps.EdgeKinds.Count == 0)
            return false;
        if (!_field.TryCell(from, out int cx, out int cy))
            return false;
        if (!TryResolveStartSpan(from, cx, cy, isAirborne: false, out int curIdx, out Vector3 startPos, out _, out _))
            return false;

        int firstNxt = _nextSpan[curIdx];
        if (firstNxt >= 0 && warps.EdgeKinds.ContainsKey(((long)curIdx << 32) | (uint)firstNxt))
            return true;

        float initTravel = startPos == from ? 0f : (startPos - from).Length();
        if (initTravel >= lookahead)
            return false;

        float[] flatWorldX = _index.FlatWorldX;
        float[] flatWorldY = _index.FlatWorldY;
        float[] settledFloorZ = _index.SettledFloorZ;
        int[] nextSpan = _nextSpan;
        float travelled = 0f;
        float budget = lookahead - initTravel;
        Vector3 cur = startPos;
        int steps = 0;

        while (travelled < budget && steps++ < 96)
        {
            int nxt = nextSpan[curIdx];
            if (nxt < 0) break;

            var next = new Vector3(flatWorldX[nxt], flatWorldY[nxt], settledFloorZ[nxt] + OriginAboveFloor);
            float stepSq = (next - cur).LengthSquared();
            if (travelled > 0f && stepSq > TransitHopDistSq) break;

            if (warps.EdgeKinds.ContainsKey(((long)curIdx << 32) | (uint)nxt))
                return true;

            travelled += MathF.Sqrt(stepSq);
            cur = next;
            curIdx = nxt;
        }
        return false;
    }

    /// <summary>
    /// True when <paramref name="world"/> resolves to a span that has a validated outgoing warp, jump-pad,
    /// or teleporter link registered on this distance field's <see cref="NavField"/> (Wave 16 F2).
    /// </summary>
    public bool HasVerifiedTransitFrom(Vector3 world)
    {
        if (!_warpCache.TryGetValue(_field, out WarpLinks? warps) || warps.SourceSpans.Count == 0)
            return false;
        if (!TryResolveSpanIndex(world, out int spanIdx))
            return false;
        return warps.SourceSpans.Contains(spanIdx);
    }

    /// <summary>
    /// True when <paramref name="world"/> resolves to either a validated warp source or destination span,
    /// or its immediate next Dijkstra hop is a validated warp/pad/teleporter edge (Wave 16 F2).
    /// </summary>
    public bool HasVerifiedTransitAt(Vector3 world)
    {
        if (!_warpCache.TryGetValue(_field, out WarpLinks? warps) || warps.IntoDest.Count == 0)
            return false;
        if (!TryResolveSpanIndex(world, out int spanIdx))
            return false;
        if (warps.SourceSpans.Contains(spanIdx) || warps.IntoDest.ContainsKey(spanIdx))
            return true;
        int nxt = _nextSpan[spanIdx];
        return nxt >= 0 && warps.EdgeKinds.ContainsKey(((long)spanIdx << 32) | (uint)nxt);
    }

    /// <summary>
    /// Resolve the exact layer-specific flat span index (<c>0 .. TotalSpans - 1</c>) under
    /// <paramref name="world"/> on the same vertical layer. Zero heap allocations (Wave 16 F2).
    /// </summary>
    public bool TryResolveSpanIndex(Vector3 world, out int spanIdx)
    {
        spanIdx = -1;
        if (!_field.TryCell(world, out int cx, out int cy))
            return false;
        int idx = SpanIndexUnder(cx, cy, world.X, world.Y, world.Z, enforceSameLayer: true);
        if (idx < 0)
            return false;
        spanIdx = idx;
        return true;
    }

    /// <summary>
    /// Resolve the immediate planned directed edge <c>(fromSpanIdx -&gt; toSpanIdx)</c> along Dijkstra's
    /// shortest-path tree from <paramref name="origin"/>. Zero heap allocations (Wave 16 F2).
    /// </summary>
    public bool TryGetPlannedEdge(Vector3 origin, out int fromSpanIdx, out int toSpanIdx, out Vector3 toPos)
    {
        fromSpanIdx = -1;
        toSpanIdx = -1;
        toPos = origin;
        if (!TryResolveSpanIndex(origin, out fromSpanIdx))
            return false;
        int nxt = _nextSpan[fromSpanIdx];
        if (nxt < 0)
            return false;
        toSpanIdx = nxt;
        toPos = new Vector3(_index.FlatWorldX[nxt], _index.FlatWorldY[nxt], _index.SettledFloorZ[nxt] + OriginAboveFloor);
        return true;
    }

    /// <summary>Return the immediate Dijkstra successor span index for <paramref name="spanIdx"/>, or -1.</summary>
    public int NextSpanOf(int spanIdx)
        => (uint)spanIdx < (uint)_nextSpan.Length ? _nextSpan[spanIdx] : -1;

    /// <summary>True when the directed Dijkstra edge <c>(fromSpanIdx -&gt; toSpanIdx)</c> is a verified warp/pad/teleporter link. Zero heap allocations.</summary>
    public bool IsWarpEdge(int fromSpanIdx, int toSpanIdx)
    {
        if (fromSpanIdx < 0 || toSpanIdx < 0)
            return false;
        if (!_warpCache.TryGetValue(_field, out WarpLinks? warps) || warps.EdgeKinds.Count == 0)
            return false;
        return warps.EdgeKinds.ContainsKey(((long)fromSpanIdx << 32) | (uint)toSpanIdx);
    }

    /// <summary>Lookup the grid cell coordinates and hull-settled floor Z of flat <paramref name="spanIdx"/>. Zero heap allocations.</summary>
    public bool TryGetSpanCellAndSettledFloorZ(int spanIdx, out int cx, out int cy, out float settledFloorZ)
    {
        if ((uint)spanIdx >= (uint)_index.Total)
        {
            cx = 0;
            cy = 0;
            settledFloorZ = 0f;
            return false;
        }
        int cell = _index.FlatToCell[spanIdx];
        int w = _field.Width;
        cx = cell % w;
        cy = cell / w;
        settledFloorZ = _index.SettledFloorZ[spanIdx];
        return true;
    }

    /// <summary>
    /// Inspect a directed span edge <c>(fromSpanIdx -&gt; toSpanIdx)</c>, outputting its grid Chebyshev cell step,
    /// settled vertical climb (<c>toFloorZ - fromFloorZ</c>), and whether it is a verified warp/pad/teleporter edge.
    /// Zero heap allocations (Wave 22).
    /// </summary>
    public bool TryGetSpanEdgeInfo(int fromSpanIdx, int toSpanIdx,
        out int cellChebyshevStep, out float forwardDz, out bool isWarpEdge)
    {
        if ((uint)fromSpanIdx >= (uint)_index.Total || (uint)toSpanIdx >= (uint)_index.Total)
        {
            cellChebyshevStep = 0;
            forwardDz = 0f;
            isWarpEdge = false;
            return false;
        }
        int w = _field.Width;
        int c1 = _index.FlatToCell[fromSpanIdx];
        int c2 = _index.FlatToCell[toSpanIdx];
        int dx = Math.Abs((c2 % w) - (c1 % w));
        int dy = Math.Abs((c2 / w) - (c1 / w));
        cellChebyshevStep = Math.Max(dx, dy);
        forwardDz = _index.SettledFloorZ[toSpanIdx] - _index.SettledFloorZ[fromSpanIdx];
        isWarpEdge = IsWarpEdge(fromSpanIdx, toSpanIdx);
        return true;
    }

    /// <summary>
    /// Follow up to <paramref name="maxHops"/> immediate connected single-cell non-warp Dijkstra successors from
    /// <paramref name="origin"/> looking for an upward climb edge (<c>forwardDz &gt; BotNavigation.StepHeight</c>).
    /// Zero heap allocations (Wave 22 W22-F3a).
    /// </summary>
    public bool TryFindUpcomingSingleCellClimbEdge(
        Vector3 origin, int maxHops,
        out int hopIndex, out Vector3 climbTargetPos, out float climbDz)
    {
        hopIndex = 0;
        climbTargetPos = Vector3.Zero;
        climbDz = 0f;
        if (maxHops <= 0 || !TryResolveSpanIndex(origin, out int curIdx))
            return false;

        int w = _field.Width;
        int[] flatToCell = _index.FlatToCell;
        float[] settledZ = _index.SettledFloorZ;
        _warpCache.TryGetValue(_field, out WarpLinks? warps);
        bool hasWarps = warps is not null && warps.EdgeKinds.Count > 0;

        for (int hop = 1; hop <= maxHops; hop++)
        {
            int nxtIdx = _nextSpan[curIdx];
            if ((uint)nxtIdx >= (uint)_index.Total)
                return false;
            if (hasWarps && warps!.EdgeKinds.ContainsKey(((long)curIdx << 32) | (uint)nxtIdx))
                return false;

            int c1 = flatToCell[curIdx];
            int c2 = flatToCell[nxtIdx];
            int step = Math.Max(Math.Abs((c2 % w) - (c1 % w)), Math.Abs((c2 / w) - (c1 / w)));
            if (step != 1)
                return false;

            float forwardDz = settledZ[nxtIdx] - settledZ[curIdx];
            if (forwardDz > BotNavigation.StepHeight)
            {
                hopIndex = hop;
                climbDz = forwardDz;
                climbTargetPos = new Vector3(_index.FlatWorldX[nxtIdx], _index.FlatWorldY[nxtIdx],
                    settledZ[nxtIdx] + OriginAboveFloor);
                return true;
            }
            curIdx = nxtIdx;
        }
        return false;
    }

    /// <summary>
    /// Inspect immediate upcoming Dijkstra successors from <paramref name="origin"/> (up to <paramref name="maxHops"/>
    /// hops and <paramref name="maxHorizontalDist"/> qu). Returns false only when <paramref name="origin"/> does not
    /// resolve to a reachable span; otherwise classifies whether any immediate edge requires a vertical step-up climb
    /// (<c>forwardDz &gt; BotNavigation.StepHeight</c>), a multi-cell gap jump (<c>cellStep &gt; 1</c>), or a
    /// verified warp/pad/teleporter transit. Zero heap allocations (Wave 22 W22-F3b).
    /// </summary>
    public bool InspectImmediateRouteEdges(
        Vector3 origin, int maxHops, float maxHorizontalDist,
        out bool hasStepUpClimb, out bool hasGapJump, out bool hasWarpTransit)
        => InspectImmediateRouteEdges(
            origin, maxHops, maxHorizontalDist,
            out hasStepUpClimb, out hasGapJump, out hasWarpTransit,
            out _, out _);

    /// <summary>
    /// Extended zero-allocation immediate route edge inspection that additionally identifies whether a vertical
    /// step-up climb edge is truly <em>imminent</em> (within <paramref name="imminentMaxHops"/> hops AND within
    /// <paramref name="imminentMaxHorizontalDist"/> qu horizontally of <paramref name="origin"/>) and reports its
    /// horizontal climb direction so callers never grant unconditional jump exemptions for distant or perpendicular
    /// climbs. Zero heap allocations (Wave 22 W22-F3b).
    /// </summary>
    public bool InspectImmediateRouteEdges(
        Vector3 origin, int maxHops, float maxHorizontalDist,
        out bool hasStepUpClimb, out bool hasGapJump, out bool hasWarpTransit,
        out bool hasImminentStepUp, out Vector3 imminentClimbDir,
        int imminentMaxHops = 2, float imminentMaxHorizontalDist = 80f)
    {
        hasStepUpClimb = false;
        hasGapJump = false;
        hasWarpTransit = false;
        hasImminentStepUp = false;
        imminentClimbDir = Vector3.Zero;
        if (maxHops <= 0 || !TryResolveSpanIndex(origin, out int curIdx))
            return false;
        if (_dist[curIdx] >= Unreachable)
            return false;

        int w = _field.Width;
        int[] flatToCell = _index.FlatToCell;
        float[] settledZ = _index.SettledFloorZ;
        float[] worldX = _index.FlatWorldX;
        float[] worldY = _index.FlatWorldY;
        _warpCache.TryGetValue(_field, out WarpLinks? warps);
        bool hasWarps = warps is not null && warps.EdgeKinds.Count > 0;
        float imminentMaxDistSq = imminentMaxHorizontalDist * imminentMaxHorizontalDist;

        float walked = 0f;
        for (int hop = 0; hop < maxHops; hop++)
        {
            int nxtIdx = _nextSpan[curIdx];
            if ((uint)nxtIdx >= (uint)_index.Total)
                break;

            if (hasWarps && warps!.EdgeKinds.ContainsKey(((long)curIdx << 32) | (uint)nxtIdx))
            {
                hasWarpTransit = true;
                break;
            }

            int c1 = flatToCell[curIdx];
            int c2 = flatToCell[nxtIdx];
            int step = Math.Max(Math.Abs((c2 % w) - (c1 % w)), Math.Abs((c2 / w) - (c1 / w)));
            if (step > 1)
                hasGapJump = true;

            float forwardDz = settledZ[nxtIdx] - settledZ[curIdx];
            if (forwardDz > BotNavigation.StepHeight)
            {
                hasStepUpClimb = true;
                if (!hasImminentStepUp && hop < imminentMaxHops)
                {
                    float toClimbX = worldX[nxtIdx] - origin.X;
                    float toClimbY = worldY[nxtIdx] - origin.Y;
                    float toClimbDistSq = toClimbX * toClimbX + toClimbY * toClimbY;
                    if (toClimbDistSq <= imminentMaxDistSq)
                    {
                        hasImminentStepUp = true;
                        if (toClimbDistSq >= 16f)
                        {
                            float invC = 1f / MathF.Sqrt(toClimbDistSq);
                            imminentClimbDir = new Vector3(toClimbX * invC, toClimbY * invC, 0f);
                        }
                        else
                        {
                            float edx = worldX[nxtIdx] - worldX[curIdx];
                            float edy = worldY[nxtIdx] - worldY[curIdx];
                            float eLenSq = edx * edx + edy * edy;
                            if (eLenSq >= 1e-4f)
                            {
                                float invE = 1f / MathF.Sqrt(eLenSq);
                                imminentClimbDir = new Vector3(edx * invE, edy * invE, 0f);
                            }
                        }
                    }
                }
            }

            float dx = worldX[nxtIdx] - worldX[curIdx];
            float dy = worldY[nxtIdx] - worldY[curIdx];
            walked += MathF.Sqrt(dx * dx + dy * dy);
            curIdx = nxtIdx;
            if (walked >= maxHorizontalDist)
                break;
        }

        return true;
    }

    /// <summary>Lookup the world origin (player center height) and floor Z of flat <paramref name="spanIdx"/>.</summary>
    public bool TryGetSpanPosition(int spanIdx, out Vector3 position, out short floorZ)
    {
        if ((uint)spanIdx >= (uint)_index.Total)
        {
            position = Vector3.Zero;
            floorZ = 0;
            return false;
        }
        float sfz = _index.SettledFloorZ[spanIdx];
        floorZ = (short)Math.Clamp((int)MathF.Round(sfz), short.MinValue, short.MaxValue);
        position = new Vector3(_index.FlatWorldX[spanIdx], _index.FlatWorldY[spanIdx], sfz + OriginAboveFloor);
        return true;
    }

    private static bool IsSpanPairInList(int fromSpan, int toSpan,
        ReadOnlySpan<int> bannedFrom, ReadOnlySpan<int> bannedTo)
    {
        int n = Math.Min(bannedFrom.Length, bannedTo.Length);
        for (int i = 0; i < n; i++)
            if (bannedFrom[i] == fromSpan && bannedTo[i] == toSpan)
                return true;
        return false;
    }

    /// <summary>
    /// Collect up to <paramref name="destSpanIndices"/>.Length genuinely distinct standable, non-lethal,
    /// finite-route same-layer successor spans around <paramref name="fromSpanIdx"/> that avoid
    /// <paramref name="excludedToSpanIdx"/> and all banned <c>(fromSpan, toSpan)</c> transitions, ranked
    /// by onward route quality and divergence from banned edges. Zero heap allocations (Wave 16 F2).
    /// </summary>
    public int CollectAlternativeSuccessors(
        int fromSpanIdx,
        int excludedToSpanIdx,
        ReadOnlySpan<int> bannedFromSpans,
        ReadOnlySpan<int> bannedToSpans,
        Span<int> destSpanIndices,
        Span<Vector3> destPositions,
        int maxCellRadius = 6)
    {
        int cap = Math.Min(destSpanIndices.Length, destPositions.Length);
        if (cap <= 0 || (uint)fromSpanIdx >= (uint)_index.Total)
            return 0;

        int w = _field.Width, h = _field.Height;
        int fromCell = _index.FlatToCell[fromSpanIdx];
        int fcx = fromCell % w;
        int fcy = fromCell / w;
        float fromX = _index.FlatWorldX[fromSpanIdx];
        float fromY = _index.FlatWorldY[fromSpanIdx];
        float fromZ = _index.SettledFloorZ[fromSpanIdx] + OriginAboveFloor;
        float fromDist = _dist[fromSpanIdx];

        Vector3 exclDir = Vector3.Zero;
        if ((uint)excludedToSpanIdx < (uint)_index.Total)
        {
            Vector3 ed = new(_index.FlatWorldX[excludedToSpanIdx] - fromX,
                             _index.FlatWorldY[excludedToSpanIdx] - fromY, 0f);
            float lenSq = ed.LengthSquared();
            if (lenSq > 1f) exclDir = ed / MathF.Sqrt(lenSq);
        }

        Span<float> scores = cap <= 32 ? stackalloc float[cap] : new float[cap];
        int count = 0;

        int maxR = Math.Clamp(maxCellRadius, 3, 10);
        for (int radius = 3; radius <= maxR; radius++)
        {
            for (int dy = -radius; dy <= radius; dy++)
            {
                int ny = fcy + dy;
                if ((uint)ny >= (uint)h) continue;
                for (int dx = -radius; dx <= radius; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius) continue;
                    int nx = fcx + dx;
                    if ((uint)nx >= (uint)w) continue;

                    int cell = ny * w + nx;
                    int colStart = _index.Start[cell];
                    ReadOnlySpan<FloorSpan> col = _field.Column(nx, ny);
                    for (int i = 0; i < col.Length; i++)
                    {
                        ref readonly FloorSpan sp = ref col[i];
                        if (!sp.Has(NavContent.Standable)) continue;
                        if (sp.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)) continue;

                        int candIdx = colStart + i;
                        if (candIdx == fromSpanIdx || candIdx == excludedToSpanIdx) continue;

                        float candDist = _dist[candIdx];
                        if (candDist >= Unreachable) continue;

                        float candZ = _index.SettledFloorZ[candIdx] + OriginAboveFloor;
                        if (MathF.Abs(candZ - fromZ) > BotNavigation.JumpStepHeight) continue;

                        if (IsSpanPairInList(fromSpanIdx, candIdx, bannedFromSpans, bannedToSpans))
                            continue;

                        // Check whether following Dijkstra from candIdx immediately steps back into a banned edge.
                        bool reentersBanned = false;
                        int traceCur = candIdx;
                        for (int hop = 0; hop < 3 && traceCur >= 0; hop++)
                        {
                            int traceNxt = _nextSpan[traceCur];
                            if (traceNxt < 0) break;
                            if (traceNxt == excludedToSpanIdx
                                || IsSpanPairInList(traceCur, traceNxt, bannedFromSpans, bannedToSpans)
                                || IsSpanPairInList(fromSpanIdx, traceNxt, bannedFromSpans, bannedToSpans))
                            {
                                reentersBanned = true;
                                break;
                            }
                            traceCur = traceNxt;
                        }

                        float cx = _index.FlatWorldX[candIdx];
                        float cy = _index.FlatWorldY[candIdx];
                        Vector3 delta = new(cx - fromX, cy - fromY, 0f);
                        float hDist = delta.Length();
                        if (hDist < 96f) continue;

                        float score = 500f;
                        if (fromDist < Unreachable)
                            score += Math.Clamp((fromDist - candDist) * 0.35f, -220f, 260f);
                        if (reentersBanned)
                            score -= 420f;
                        if (exclDir != Vector3.Zero)
                        {
                            float align = (delta.X * exclDir.X + delta.Y * exclDir.Y) / hDist;
                            if (align > 0.85f)
                                score -= 240f;
                            else if (align < 0.35f)
                                score += 140f;
                        }
                        if (sp.Has(NavContent.Water))
                            score -= 120f;
                        score += MathF.Min(sp.Clearance, 128) * 0.25f;
                        score += MathF.Min(hDist, 224f) * 0.30f;

                        // Sorted insertion into fixed-size top-K output spans (0 allocations).
                        int insertPos = count < cap ? count : cap - 1;
                        if (count == cap && score <= scores[cap - 1])
                            continue;
                        if (count < cap)
                            count++;
                        while (insertPos > 0 && score > scores[insertPos - 1])
                        {
                            scores[insertPos] = scores[insertPos - 1];
                            destSpanIndices[insertPos] = destSpanIndices[insertPos - 1];
                            destPositions[insertPos] = destPositions[insertPos - 1];
                            insertPos--;
                        }
                        scores[insertPos] = score;
                        destSpanIndices[insertPos] = candIdx;
                        destPositions[insertPos] = new Vector3(cx, cy, candZ);
                    }
                }
            }
        }

        return count;
    }

    private static int SpanUnderStatic(NavField field, SpanIndex index, int cx, int cy, float z)
    {
        int c = cy * field.Width + cx;
        int colStart = index.Start[c];
        int colCount = index.Count[c];
        float[] effFloorZ = index.SettledFloorZ;
        float feet = FeetResolution ? z - OriginAboveFloor : z;
        float probe = feet + BotNavigation.StepHeight;
        for (int i = 0; i < colCount; i++)
            if (effFloorZ[colStart + i] <= probe) return colStart + i;
        return -1;
    }

    /// <summary>
    /// Value-type cache validity stamp for cached <see cref="NavDistanceField"/> instances (zero heap
    /// allocations). Invalidates immediately whenever the bound <see cref="CollisionWorld"/> identity,
    /// static geometry version, lethal hurt-box set, static <see cref="SpanIndex"/>, or registered warp
    /// links change.
    /// </summary>
    internal readonly struct DistanceCacheStamp : IEquatable<DistanceCacheStamp>
    {
        public readonly long WorldIdentityId;
        public readonly long StaticGeometryVersion;
        public readonly ulong LethalHurtBoxesHash;
        public readonly long LethalHurtBoxesVersion;
        public readonly object? SpanIndexToken;
        public readonly object? WarpToken;
        public readonly ulong WarpInputFingerprint;

        public DistanceCacheStamp(
            long worldIdentityId,
            long staticGeometryVersion,
            ulong lethalHurtBoxesHash,
            long lethalHurtBoxesVersion,
            object? spanIndexToken,
            object? warpToken,
            ulong warpInputFingerprint)
        {
            WorldIdentityId = worldIdentityId;
            StaticGeometryVersion = staticGeometryVersion;
            LethalHurtBoxesHash = lethalHurtBoxesHash;
            LethalHurtBoxesVersion = lethalHurtBoxesVersion;
            SpanIndexToken = spanIndexToken;
            WarpToken = warpToken;
            WarpInputFingerprint = warpInputFingerprint;
        }

        public bool Equals(DistanceCacheStamp other)
            => WorldIdentityId == other.WorldIdentityId
                && StaticGeometryVersion == other.StaticGeometryVersion
                && LethalHurtBoxesHash == other.LethalHurtBoxesHash
                && LethalHurtBoxesVersion == other.LethalHurtBoxesVersion
                && ReferenceEquals(SpanIndexToken, other.SpanIndexToken)
                && ReferenceEquals(WarpToken, other.WarpToken)
                && WarpInputFingerprint == other.WarpInputFingerprint;

        public override bool Equals(object? obj) => obj is DistanceCacheStamp other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(WorldIdentityId, StaticGeometryVersion, LethalHurtBoxesHash,
                LethalHurtBoxesVersion, WarpInputFingerprint);

        public static bool operator ==(DistanceCacheStamp left, DistanceCacheStamp right) => left.Equals(right);
        public static bool operator !=(DistanceCacheStamp left, DistanceCacheStamp right) => !left.Equals(right);
    }

    /// <summary>
    /// Resolve the deterministic cache key and full validity stamp for <see cref="Build"/> on
    /// <paramref name="field"/>: seed span index plus bound world identity/geometry version, lethal hurt-box
    /// hash/version, static <see cref="SpanIndex"/> token, and registered warp-links token/fingerprint.
    /// Returns false when <paramref name="goal"/> does not map to a valid span.
    /// </summary>
    internal static bool TryResolveCacheKey(
        NavField field,
        Vector3 goal,
        out int seedSpan,
        out DistanceCacheStamp cacheStamp,
        out int totalSpans)
    {
        SpanIndex index = GetOrBuildSpanIndex(field);
        totalSpans = index.Total;
        _warpCache.TryGetValue(field, out WarpLinks? warps);
        object? warpToken = warps is not null && warps.IntoDest.Count > 0 ? warps : null;
        ulong warpFp = warps is not null && warps.IntoDest.Count > 0 ? warps.Key.InputFingerprint : 0UL;
        CollisionWorld? bw = field.BoundWorld;
        cacheStamp = new DistanceCacheStamp(
            worldIdentityId: bw?.IdentityId ?? field.OwnerCollisionWorldId,
            staticGeometryVersion: bw?.StaticGeometryVersion ?? 0L,
            lethalHurtBoxesHash: field.LethalHurtBoxesHash,
            lethalHurtBoxesVersion: field.LethalHurtBoxesVersion,
            spanIndexToken: index,
            warpToken: warpToken,
            warpInputFingerprint: warpFp);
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
    public static NavDistanceField Build(NavField field, Vector3 goal, float[]? reuse = null, int[]? reuseNext = null,
        bool allowBlasterClimb = false)
        => BuildCore(field, goal, reuse, reuseNext, 0, allowBlasterClimb);

    private static NavDistanceField BuildCore(NavField field, Vector3 goal, float[]? reuse, int[]? reuseNext,
        float walkStep, bool allowBlasterClimb = false)
    {
        SpanIndex index = GetOrBuildSpanIndex(field);
        int total = index.Total;

        float[] dist = reuse is not null && reuse.Length >= total ? reuse : new float[total];
        int[] nextSpan = reuseNext is not null && reuseNext.Length >= total ? reuseNext : new int[total];
        if (total > 0)
        {
            dist.AsSpan(0, total).Fill(Unreachable);
            nextSpan.AsSpan(0, total).Fill(-1);
        }

        var result = new NavDistanceField(field, index, dist, nextSpan) { Goal = goal };
        bool useBlaster = allowBlasterClimb && walkStep <= 0;
        var climbs = useBlaster ? index.BlasterEdges(field) : null;
        bool[]? steps = result._blasterSteps = useBlaster ? new bool[total] : null;
        if (total == 0) return result;

        if (!field.TryCell(goal, out int gx, out int gy)) return result;
        int seed = result.SpanIndexUnder(gx, gy, goal.Z, enforceSameLayer: true, allowWaterResolve: false);
        if (seed < 0)
            seed = result.SpanIndexUnder(gx, gy, goal.Z, enforceSameLayer: false, allowWaterResolve: false);
        if (seed < 0) return result;

        dist[seed] = 0f;
        nextSpan[seed] = -1;

        FloatMinHeap heap = t_heap ??= new FloatMinHeap(Math.Max(256, total / 4));
        heap.Clear();
        heap.Enqueue(seed, 0f);

        _warpCache.TryGetValue(field, out WarpLinks? warps);
        if (walkStep > 0 || warps is not null && warps.IntoDest.Count == 0) warps = null;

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
                        if (steps != null) steps[src] = false;
                        heap.Enqueue(src, nd);
                    }
                }
            }

            if (climbs != null && climbs.TryGetValue(cur, out var incoming))
            {
                foreach (var (src, cost) in incoming)
                {
                    float nd = d + cost;
                    if (nd >= dist[src]) continue;
                    dist[src] = nd;
                    nextSpan[src] = cur;
                    steps![src] = true;
                    heap.Enqueue(src, nd);
                }
            }
            int edgeEnd = edgeOffset[cur + 1];
            for (int e = edgeOffset[cur]; e < edgeEnd; e++)
            {
                int ni = edgePred[e];
                // Only ordinary neighbouring steps. A diagonal costs sqrt(2) cells.
                // Gaps cost >= 2 cells, jump-overs add 64 and harmful spans add 600.
                if (walkStep > 0 && (edgeCost[e] > NavField.CellSize * 1.415f
                    || MathF.Abs(index.SettledFloorZ[cur] - index.SettledFloorZ[ni]) > walkStep
                    || field.SpanAt(ni).Has(NavContent.Lethal | NavContent.Void | NavContent.Harmful)))
                    continue;
                float nd = d + edgeCost[e];
                if (nd < dist[ni])
                {
                    dist[ni] = nd;
                    nextSpan[ni] = cur;
                    if (steps != null) steps[ni] = false;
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
        int idx = SpanIndexUnder(cx, cy, world.X, world.Y, world.Z);
        return idx < 0 ? Unreachable : _dist[idx];
    }

    /// <summary>Fast-path lookup when the caller has already resolved the cell and its column span.</summary>
    public float DistanceAtCell(int cx, int cy, ReadOnlySpan<FloorSpan> col, float z)
    {
        int c = cy * _field.Width + cx;
        int colStart = _index.Start[c];
        float[] effFloorZ = _index.SettledFloorZ;
        float feet = FeetResolution ? z - OriginAboveFloor : z;
        float probe = feet + BotNavigation.StepHeight;
        float originOffset = FeetResolution ? OriginAboveFloor : 0f;
        for (int i = 0; i < col.Length; i++)
        {
            int spanIdx = colStart + i;
            float fz = effFloorZ[spanIdx];
            if (fz <= probe)
            {
                if (MathF.Abs(fz + originOffset - z) <= BotNavigation.JumpStepHeight)
                    return _dist[spanIdx];
                if (TryResolveWaterSpanInColumn(c, col, i, _index.FlatWorldX[spanIdx], _index.FlatWorldY[spanIdx], z, feet, out int waterIdx))
                    return _dist[waterIdx];
                return Unreachable;
            }
        }
        return Unreachable;
    }

    /// <summary>
    /// Whether a route exists from <paramref name="from"/> to the goal this field was built for.
    /// </summary>
    public bool IsReachable(Vector3 from) => IsReachable(from, features: null);

    /// <summary>
    /// Whether a route exists from <paramref name="from"/> to the goal this field was built for, including
    /// bounded physical-floor-supported fallback when the exact column lacks a baked span.
    /// </summary>
    public bool IsReachable(Vector3 from, MapFeatures? features)
    {
        if (!_field.TryCell(from, out int cx, out int cy)) return false;
        int rawIdx = SpanIndexUnder(cx, cy, from.X, from.Y, from.Z, enforceSameLayer: true);
        if (rawIdx >= 0 && _dist[rawIdx] < Unreachable) return true;
        if (PocketTolerantReach && TryFindNearbyReachableSameLayerSpan(from, cx, cy, features, out _)) return true;
        return TryFindPhysicalFloorFallbackSpan(from, cx, cy, features, out _, out _, out _);
    }

    /// <summary>Set false to restore the single-cell reachability test, for A/B.</summary>
    public static bool PocketTolerantReach = true;

    /// <summary>How far a body's origin sits above the surface it rests on: 24 qu, from the player hull.</summary>
    public static readonly float OriginAboveFloor = -SpawnSystem.PlayerMins.Z;

    /// <summary>Set false to restore the pre-S6 resolution, for A/B.</summary>
    public static bool FeetResolution = true;

    /// <summary>
    /// Wave 14 N2-A: unified cached water-column resolution shared by <see cref="DistanceAt"/>,
    /// <see cref="DistanceAtCell"/>, <see cref="TryResolveStartSpan"/>, and <see cref="IsReachable"/>.
    /// Defaults to off (0) to preserve strict zero-regression on legacy W10_BASE S11; enable via
    /// <c>bot_neural_water_resolve=1</c> for Wave 14 training/eval (rescues solarium 1777/39 on W12_u3000).
    /// </summary>
    public static bool WaterResolveEnabled => Cvars.FloatOr("bot_neural_water_resolve", 0f) != 0f;

    /// <summary>
    /// Resolve the active ambient <see cref="ITraceService"/> ONLY when it is bound to the exact collision
    /// geometry that owns <see cref="_field"/>. Prevents cross-map probing and water-cache poisoning when
    /// <see cref="MapCourseSource"/> queries a candidate next map before the previous map's world is retired.
    /// </summary>
    private bool TryGetMatchingTraceService(out ITraceService trace)
    {
        IEngineServices? services = Api.Services;
        if (services is null || services.Trace is not TraceService ts || !_field.MatchesCollisionWorld(ts.World))
        {
            trace = null!;
            return false;
        }
        trace = ts;
        return true;
    }

    private bool TryResolveWaterSpanInColumn(int cell, ReadOnlySpan<FloorSpan> col, int colIdx,
        float wx, float wy, float z, float feet, out int waterIdx)
    {
        waterIdx = -1;
        if (!WaterResolveEnabled || !_index.HasAnyWaterSpans)
            return false;

        ref readonly FloorSpan sp = ref col[colIdx];
        if (!sp.Has(NavContent.Water) || !sp.Has(NavContent.Standable))
            return false;
        if (sp.Has(NavContent.Lethal | NavContent.Void | NavContent.Harmful))
            return false;
        if (z > sp.CeilZ)
            return false;

        // F2: Never read from or cache against an unbound or mismatched collision world.
        if (!TryGetMatchingTraceService(out ITraceService trace))
            return false;
        if (!trace.HasLiquidBrushes)
            return false;

        int spanIdx = _index.Start[cell] + colIdx;
        float surfZ = _index.GetOrProbeWaterSurfaceZ(spanIdx, in sp, trace);
        if (float.IsNegativeInfinity(surfZ))
            return false;

        // Require the player/probe feet (z - 23 qu, matching PlayerPhysics.CheckWater) to occupy
        // the connected safe liquid column at or below the cached water surface (never dry air above).
        if (feet + 1f > surfZ)
            return false;

        // Confirm the actual probe XY feet point is genuinely inside safe water (matching
        // PlayerPhysics.CheckWater) so dry pool-rim ledges never false-trigger.
        int pc = trace.PointLiquidContents(new Vector3(wx, wy, feet + 1f));
        if ((pc & SuperContents.Water) == 0 || (pc & (SuperContents.Lava | SuperContents.Slime)) != 0)
            return false;

        waterIdx = spanIdx;
        return true;
    }

    private int SpanIndexUnder(int cx, int cy, float z, bool enforceSameLayer = true, bool allowWaterResolve = true)
    {
        int c = cy * _field.Width + cx;
        int start = _index.Start[c];
        float wx = _index.Count[c] > 0 ? _index.FlatWorldX[start] : 0f;
        float wy = _index.Count[c] > 0 ? _index.FlatWorldY[start] : 0f;
        return SpanIndexUnder(cx, cy, wx, wy, z, enforceSameLayer, allowWaterResolve);
    }

    private int SpanIndexUnder(int cx, int cy, float wx, float wy, float z,
        bool enforceSameLayer = true, bool allowWaterResolve = true)
    {
        int c = cy * _field.Width + cx;
        int colStart = _index.Start[c];
        float[] effFloorZ = _index.SettledFloorZ;
        ReadOnlySpan<FloorSpan> col = _field.Column(cx, cy);
        float feet = FeetResolution ? z - OriginAboveFloor : z;
        float probe = feet + BotNavigation.StepHeight;
        float originOffset = FeetResolution ? OriginAboveFloor : 0f;
        for (int i = 0; i < col.Length; i++)
        {
            int spanIdx = colStart + i;
            float fz = effFloorZ[spanIdx];
            if (fz <= probe)
            {
                if (!enforceSameLayer || MathF.Abs(fz + originOffset - z) <= BotNavigation.JumpStepHeight)
                    return spanIdx;
                if (allowWaterResolve && TryResolveWaterSpanInColumn(c, col, i, wx, wy, z, feet, out int waterIdx))
                    return waterIdx;
                return -1;
            }
        }
        return -1;
    }

    private bool TrySampleBelowSettled(Vector3 world, out FloorSpan span, out float settledFloorZ)
    {
        span = default;
        settledFloorZ = 0f;
        if (!_field.TryCell(world, out int cx, out int cy)) return false;
        int c = cy * _field.Width + cx;
        int colStart = _index.Start[c];
        ReadOnlySpan<FloorSpan> col = _field.Column(cx, cy);
        float[] effFloorZ = _index.SettledFloorZ;
        float probe = world.Z + BotNavigation.StepHeight;
        for (int i = 0; i < col.Length; i++)
        {
            float fz = effFloorZ[colStart + i];
            if (fz <= probe)
            {
                span = col[i];
                settledFloorZ = fz;
                return true;
            }
        }
        return false;
    }

    // Distance threshold above which a parent hop is a warp/pad transit rather than a foot/jump step.
    internal const float TransitHopDistSq = (MaxJumpCells * NavField.CellSize * 1.5f) * (MaxJumpCells * NavField.CellSize * 1.5f);

    /// <summary>
    /// Verify clear line-of-sight, full player-hull clearance, continuous walkable floor, and full hurt-box
    /// safety between <paramref name="origin"/> and a candidate 3x3 recovery span <paramref name="candPos"/>
    /// so pocket recovery never bypasses a wall, pit/lava gap, or <c>trigger_hurt</c> volume.
    /// </summary>
    private bool HasNeighborRecoveryClearance(Vector3 origin, Vector3 candPos, MapFeatures? features)
    {
        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;

        // 1. Unconditional full-hull hurt-box safety at origin, destination, and swept segment.
        if (OverlapsHurtVolume(origin + mins, origin + maxs, features)
            || OverlapsHurtVolume(candPos + mins, candPos + maxs, features)
            || SweptHullOverlapsHurtVolume(origin, candPos, mins, maxs, features))
        {
            return false;
        }

        Vector3 delta = candPos - origin;
        float horizSq = delta.X * delta.X + delta.Y * delta.Y;

        if (horizSq < 4f)
        {
            ITraceService vTrace;
            if (Api.Services is not null)
            {
                if (!TryGetMatchingTraceService(out vTrace))
                    return false;
            }
            else if (_index.GetStaticWorldTrace() is { } staticVTrace)
            {
                vTrace = staticVTrace;
            }
            else
            {
                return true;
            }
            if (((vTrace.PointContents(origin) | vTrace.PointContents(candPos))
                 & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;
            if (MathF.Abs(delta.Z) <= 2f)
                return true;
            TraceResult vTr = vTrace.Trace(origin, Vector3.Zero, Vector3.Zero, candPos, MoveFilter.NoMonsters, LivePlayerTraceMover);
            if (vTr.StartSolid || vTr.AllSolid || vTr.Fraction < 0.999f)
                return false;
            TraceResult vHull = vTrace.Trace(origin, mins, maxs, candPos, MoveFilter.NoMonsters, LivePlayerTraceMover);
            return !vHull.StartSolid && !vHull.AllSolid && vHull.Fraction >= 0.999f;
        }

        bool hasSameLayerOrig = TrySampleBelowSettled(origin, out FloorSpan origSpan, out float origFloorZ)
            && MathF.Abs(origFloorZ + OriginAboveFloor - origin.Z) <= BotNavigation.JumpStepHeight;
        if (hasSameLayerOrig && origSpan.Has(NavContent.Lethal | NavContent.Void))
            return false;
        bool originAlreadyHarmful = hasSameLayerOrig && origSpan.Has(NavContent.Harmful);
        float maxZ = MathF.Max(origin.Z, candPos.Z);
        float horizDist = MathF.Sqrt(horizSq);
        int floorSamples = horizDist > 48f ? 2 : 1;

        for (int s = 1; s <= floorSamples; s++)
        {
            float t = s / (float)(floorSamples + 1);
            Vector3 mid = Vector3.Lerp(origin, candPos, t);
            if (!TrySampleBelowSettled(new Vector3(mid.X, mid.Y, maxZ), out FloorSpan midSpan, out float midFloorZ)
                || !midSpan.Has(NavContent.Standable)
                || midSpan.Has(NavContent.Lethal | NavContent.Void)
                || (!originAlreadyHarmful && midSpan.Has(NavContent.Harmful))
                || MathF.Abs(midFloorZ + OriginAboveFloor - origin.Z) > BotNavigation.JumpStepHeight)
            {
                return false;
            }
        }

        ITraceService trace;
        if (Api.Services is not null)
        {
            if (!TryGetMatchingTraceService(out trace))
                return false;
        }
        else if (_index.GetStaticWorldTrace() is { } staticTrace)
        {
            trace = staticTrace;
        }
        else
        {
            return true;
        }

        if ((trace.PointContents(origin) & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
            return false;

        // 2. Verify vertical support under origin and that descending from origin to settled support never
        //    enters solid hazards or trigger_hurt volumes (closing the overhead/descent trigger bypass).
        Vector3 downEnd = new(origin.X, origin.Y, origin.Z - BotNavigation.JumpStepHeight);
        Vector3 traceStart = origin;
        TraceResult origDown = trace.Trace(origin, mins, maxs, downEnd, MoveFilter.NoMonsters, LivePlayerTraceMover);
        if (origDown.StartSolid)
        {
            Vector3 lifted = new(origin.X, origin.Y, origin.Z + 2f);
            if (OverlapsHurtVolume(lifted + mins, lifted + maxs, features))
                return false;
            traceStart = lifted;
            origDown = trace.Trace(lifted, mins, maxs, downEnd, MoveFilter.NoMonsters, LivePlayerTraceMover);
            if (origDown.StartSolid || origDown.AllSolid || origDown.Fraction >= 1f
                || MathF.Abs(origDown.EndPos.Z - origin.Z) > 4f)
            {
                return false;
            }
        }
        if (origDown.StartSolid || origDown.AllSolid || origDown.Fraction >= 1f
            || origDown.PlaneNormal.Z < NavField.MinWalkableSlope)
        {
            return false;
        }
        if ((origDown.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
            || (origDown.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
        {
            return false;
        }

        Vector3 originSupport = origDown.EndPos;
        if (SweptHullOverlapsHurtVolume(origin, originSupport, mins, maxs, features)
            || (traceStart != origin && SweptHullOverlapsHurtVolume(traceStart, originSupport, mins, maxs, features))
            || OverlapsHurtVolume(originSupport + mins, originSupport + maxs, features))
        {
            return false;
        }

        int origPc = trace.PointContents(originSupport)
            | trace.PointContents(new Vector3(originSupport.X, originSupport.Y, originSupport.Z + mins.Z + 4f));
        if ((origPc & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
            return false;

        // 3. Unobstructed LOS at origin and torso (+16 qu) heights rejects solid walls/PlayerClip partitions.
        TraceResult losLow = trace.Trace(origin, Vector3.Zero, Vector3.Zero, candPos, MoveFilter.NoMonsters, LivePlayerTraceMover);
        if (losLow.StartSolid || losLow.AllSolid || losLow.Fraction < 0.999f)
            return false;

        Vector3 torsoOffset = new(0f, 0f, 16f);
        TraceResult losHigh = trace.Trace(origin + torsoOffset, Vector3.Zero, Vector3.Zero,
            candPos + torsoOffset, MoveFilter.NoMonsters, LivePlayerTraceMover);
        if (losHigh.StartSolid || losHigh.AllSolid || losHigh.Fraction < 0.999f)
            return false;

        // 4. Full player-hull sweep (>= 0.999f), dense physical floor/crack/liquid/sky probes, and hurt-box
        //    checks from settled support to candidate span — identical safety bar to physical-floor fallback.
        return HasPhysicalFloorFallbackClearance(trace, originSupport, candPos, features);
    }

    /// <summary>
    /// Find the closest reachable, standable, same-layer (<c>|dz| &lt;= JumpStepHeight</c>), LOS/hull/hurt-verified
    /// span in the 3x3 cell neighborhood around <paramref name="origin"/> when the exact cell/span is unreachable.
    /// </summary>
    private bool TryFindNearbyReachableSameLayerSpan(Vector3 origin, int cx, int cy, MapFeatures? features,
        out int bestSpanIdx)
    {
        bestSpanIdx = -1;
        if (OverlapsHurtVolume(origin + SpawnSystem.PlayerMins, origin + SpawnSystem.PlayerMaxs, features))
            return false;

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
                    float posZ = _index.SettledFloorZ[idx] + OriginAboveFloor;
                    float dz = MathF.Abs(posZ - origin.Z);
                    if (dz > BotNavigation.JumpStepHeight) continue;
                    float ox = _index.FlatWorldX[idx] - origin.X;
                    float oy = _index.FlatWorldY[idx] - origin.Y;
                    float metric = ox * ox + oy * oy + dz * dz * 4f;
                    if (metric < bestMetric - 1e-3f || (MathF.Abs(metric - bestMetric) <= 1e-3f && d < bestRouteDist))
                    {
                        var candPos = new Vector3(_index.FlatWorldX[idx], _index.FlatWorldY[idx], posZ);
                        if (!HasNeighborRecoveryClearance(origin, candPos, features))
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

    // Maximum horizontal Chebyshev cell radius for bounded physical-floor fallback (5 cells = 160 qu).
    private const int PhysicalFallbackMaxCellRadius = 5;

    internal static bool OverlapsHurtVolume(Vector3 boxMins, Vector3 boxMaxs, MapFeatures? features)
    {
        if (features is not null)
            return features.OverlapsHurtBox(boxMins, boxMaxs);
        IReadOnlyList<Entity>? all = Api.Services?.Entities.All;
        if (all is null) return false;
        for (int i = 0; i < all.Count; i++)
        {
            Entity e = all[i];
            if (e.IsFreed || !e.ClassName.StartsWith("trigger_hurt", StringComparison.Ordinal))
                continue;
            Vector3 mins = e.AbsMin, maxs = e.AbsMax;
            if (mins == maxs) { mins = e.Origin + e.Mins; maxs = e.Origin + e.Maxs; }
            if (mins == maxs) continue;
            if (boxMins.X - 1f <= maxs.X && boxMaxs.X + 1f >= mins.X
                && boxMins.Y - 1f <= maxs.Y && boxMaxs.Y + 1f >= mins.Y
                && boxMins.Z - 1f <= maxs.Z && boxMaxs.Z + 1f >= mins.Z)
            {
                return true;
            }
        }
        return false;
    }

    internal static bool SweptHullOverlapsHurtVolume(Vector3 from, Vector3 to, Vector3 hullMins, Vector3 hullMaxs,
        MapFeatures? features)
    {
        if (features is not null)
            return features.SweptHullOverlapsHurt(from, to, hullMins, hullMaxs);
        Vector3 boxMins = Vector3.Min(from, to) + hullMins;
        Vector3 boxMaxs = Vector3.Max(from, to) + hullMaxs;
        return OverlapsHurtVolume(boxMins, boxMaxs, features: null);
    }

    /// <summary>
    /// Verify via live collision traces bound to this <see cref="NavField"/>'s exact <see cref="CollisionWorld"/>
    /// that <paramref name="origin"/> is physically supported by a non-lethal, walkable solid floor within 32 qu
    /// (zero heap allocations). Never bypasses lava, slime, sky/void, steep slopes, or <c>trigger_hurt</c> volumes.
    /// </summary>
    private bool TryVerifyPhysicalFloorSupport(Vector3 origin, MapFeatures? features,
        out ITraceService trace, out float supportOriginZ)
    {
        supportOriginZ = origin.Z;
        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;

        // Immediately reject if the player's ACTUAL current hull at origin overlaps any trigger_hurt volume
        // (including overhead triggers that would be missed after settling downward onto the floor).
        if (OverlapsHurtVolume(origin + mins, origin + maxs, features))
        {
            trace = null!;
            return false;
        }

        if (!TryGetMatchingTraceService(out trace))
            return false;

        if ((trace.PointContents(origin) & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
            return false;

        Vector3 downEnd = new(origin.X, origin.Y, origin.Z - 32f);
        Vector3 traceStart = origin;
        TraceResult down = trace.Trace(origin, mins, maxs, downEnd, MoveFilter.NoMonsters, LivePlayerTraceMover);
        if (down.StartSolid)
        {
            // Tolerate a tiny (<= 2 qu) resting floor-contact embed only if lifting 2 qu clears solid and
            // immediately lands on a walkable floor within 4 qu of origin.Z (rejects walls/ceilings).
            Vector3 lifted = new(origin.X, origin.Y, origin.Z + 2f);
            if (OverlapsHurtVolume(lifted + mins, lifted + maxs, features))
                return false;
            traceStart = lifted;
            down = trace.Trace(lifted, mins, maxs, downEnd, MoveFilter.NoMonsters, LivePlayerTraceMover);
            if (down.StartSolid || down.AllSolid || down.Fraction >= 1f
                || MathF.Abs(down.EndPos.Z - origin.Z) > 4f)
            {
                return false;
            }
        }

        if (down.StartSolid || down.AllSolid || down.Fraction >= 1f
            || down.PlaneNormal.Z < NavField.MinWalkableSlope)
        {
            return false;
        }
        if ((down.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
            || (down.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
        {
            return false;
        }

        supportOriginZ = down.EndPos.Z;
        float floorZ = supportOriginZ + mins.Z;
        if (origin.Z - supportOriginZ > 32f)
            return false;

        // Verify the entire vertical descent segment (origin / lifted -> settled support) AND the settled
        // hull do not enter any trigger_hurt volume.
        if (SweptHullOverlapsHurtVolume(origin, down.EndPos, mins, maxs, features)
            || (traceStart != origin && SweptHullOverlapsHurtVolume(traceStart, down.EndPos, mins, maxs, features))
            || OverlapsHurtVolume(down.EndPos + mins, down.EndPos + maxs, features))
        {
            return false;
        }

        int pcFeet = trace.PointContents(new Vector3(origin.X, origin.Y, floorZ + 4f));
        int pcBody = trace.PointContents(down.EndPos);
        if (((pcFeet | pcBody) & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
            return false;

        // Confirm solid walkable non-hazard floor directly under center (prevents overhanging a void/lava pit).
        Vector3 ptStart = new(origin.X, origin.Y, supportOriginZ + 2f);
        TraceResult ptDown = trace.Trace(ptStart, Vector3.Zero, Vector3.Zero,
            new Vector3(origin.X, origin.Y, supportOriginZ - 56f), MoveFilter.NoMonsters, LivePlayerTraceMover);
        if (ptDown.StartSolid || ptDown.AllSolid || ptDown.Fraction >= 1f
            || ptDown.PlaneNormal.Z < NavField.MinWalkableSlope)
        {
            return false;
        }
        if ((ptDown.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
            || (ptDown.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
        {
            return false;
        }
        if (MathF.Abs(ptDown.EndPos.Z + OriginAboveFloor - supportOriginZ) > BotNavigation.JumpStepHeight)
            return false;
        if ((trace.PointContents(ptDown.EndPos + new Vector3(0f, 0f, 4f)) & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
            return false;

        // If the NavField already has a same-layer span here and stamped it Lethal/Void/Harmful, never bypass it.
        if (TrySampleBelowSettled(down.EndPos, out FloorSpan colSpan, out float colFloorZ)
            && MathF.Abs(colFloorZ + OriginAboveFloor - supportOriginZ) <= BotNavigation.JumpStepHeight
            && colSpan.Has(NavContent.Lethal | NavContent.Void | NavContent.Harmful))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Full player-hull sweep (&gt;= 0.999f), dense physical floor/crack/liquid/sky probes, and hurt-volume
    /// checks between a physically supported <paramref name="supportOrigin"/> and a candidate finite-route
    /// <see cref="NavField"/> span <paramref name="candPos"/> (zero heap allocations).
    /// </summary>
    private bool HasPhysicalFloorFallbackClearance(ITraceService trace, Vector3 supportOrigin, Vector3 candPos,
        MapFeatures? features)
    {
        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;

        if (SweptHullOverlapsHurtVolume(supportOrigin, candPos, mins, maxs, features))
            return false;

        float maxZ = MathF.Max(supportOrigin.Z, candPos.Z);
        Vector3 start = new(supportOrigin.X, supportOrigin.Y, supportOrigin.Z + 8f);
        Vector3 end = new(candPos.X, candPos.Y, maxZ + 8f);

        if (SweptHullOverlapsHurtVolume(start, end, mins, maxs, features))
            return false;

        TraceResult sweep = trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, LivePlayerTraceMover);
        if (sweep.StartSolid)
        {
            start = supportOrigin;
            end = new Vector3(candPos.X, candPos.Y, maxZ);
            if (SweptHullOverlapsHurtVolume(start, end, mins, maxs, features))
                return false;
            sweep = trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, LivePlayerTraceMover);
        }
        if (sweep.StartSolid || sweep.AllSolid || sweep.Fraction < 0.999f)
            return false;

        float horizLen = MathF.Sqrt(
            (candPos.X - supportOrigin.X) * (candPos.X - supportOrigin.X)
            + (candPos.Y - supportOrigin.Y) * (candPos.Y - supportOrigin.Y));
        int samples = Math.Max(2, (int)MathF.Ceiling(horizLen / 32f));
        float prevFloorZ = supportOrigin.Z;
        Vector3 lastFloorPos = candPos;

        for (int k = 1; k <= samples; k++)
        {
            float t = k / (float)samples;
            Vector3 c = Vector3.Lerp(start, end, t);

            TraceResult floorTr = trace.Trace(c, mins, maxs,
                c - new Vector3(0f, 0f, 72f), MoveFilter.NoMonsters, LivePlayerTraceMover);
            if (floorTr.StartSolid || floorTr.AllSolid || floorTr.Fraction >= 1f
                || floorTr.PlaneNormal.Z < NavField.MinWalkableSlope)
            {
                return false;
            }
            if ((floorTr.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
                || (floorTr.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
            {
                return false;
            }

            float sampleZ = floorTr.EndPos.Z;
            if (MathF.Abs(sampleZ - supportOrigin.Z) > BotNavigation.JumpStepHeight
                || MathF.Abs(sampleZ - prevFloorZ) > BotNavigation.JumpStepHeight)
            {
                return false;
            }

            Vector3 ptStart = new(c.X, c.Y, sampleZ);
            TraceResult ptDown = trace.Trace(ptStart, Vector3.Zero, Vector3.Zero,
                ptStart - new Vector3(0f, 0f, 96f), MoveFilter.NoMonsters, LivePlayerTraceMover);
            if (ptDown.StartSolid || ptDown.AllSolid || ptDown.Fraction >= 1f
                || ptDown.PlaneNormal.Z < NavField.MinWalkableSlope)
            {
                return false;
            }
            if ((ptDown.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
                || (ptDown.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
            {
                return false;
            }
            if (MathF.Abs(ptDown.EndPos.Z + OriginAboveFloor - supportOrigin.Z) > BotNavigation.JumpStepHeight)
                return false;

            int pc = trace.PointContents(new Vector3(c.X, c.Y, sampleZ + mins.Z + 4f))
                | trace.PointContents(floorTr.EndPos)
                | trace.PointContents(ptDown.EndPos + new Vector3(0f, 0f, 4f));
            if ((pc & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;

            if (OverlapsHurtVolume(floorTr.EndPos + mins, floorTr.EndPos + maxs, features)
                || SweptHullOverlapsHurtVolume(c, floorTr.EndPos, mins, maxs, features))
                return false;

            if (TrySampleBelowSettled(floorTr.EndPos, out FloorSpan under, out float underFloorZ)
                && MathF.Abs(underFloorZ + OriginAboveFloor - sampleZ) <= BotNavigation.JumpStepHeight
                && (!under.Has(NavContent.Standable)
                    || under.Has(NavContent.Lethal | NavContent.Void | NavContent.Harmful)))
            {
                return false;
            }

            prevFloorZ = sampleZ;
            lastFloorPos = floorTr.EndPos;
        }

        // Verify destination player hull on the physical settled surface (tolerates <= 0.5 qu integer
        // FloorSpan.FloorZ rounding, e.g. 28.19 -> 28 on monstrosity_a6) is free of overlap and hazards.
        TraceResult destOverlap = trace.Trace(lastFloorPos, mins, maxs, lastFloorPos, MoveFilter.NoMonsters, LivePlayerTraceMover);
        if (destOverlap.StartSolid || destOverlap.AllSolid)
            return false;
        int destPc = trace.PointContents(lastFloorPos)
            | trace.PointContents(new Vector3(lastFloorPos.X, lastFloorPos.Y, lastFloorPos.Z + mins.Z + 4f));
        if ((destPc & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
            return false;
        if (OverlapsHurtVolume(lastFloorPos + mins, lastFloorPos + maxs, features))
            return false;

        return true;
    }

    /// <summary>
    /// Bounded concentric-ring fallback for a physically supported bot standing on a real non-lethal floor
    /// whose column has no baked <see cref="NavField"/> span (e.g. a 5th stacked floor truncated by
    /// <see cref="NavField.MaxSpansPerColumn"/>). Returns the closest nearby standable, non-lethal,
    /// hurt-free, unobstructed player-hull-verified finite-route span (zero allocations).
    /// </summary>
    private bool TryFindPhysicalFloorFallbackSpan(Vector3 origin, int cx, int cy, MapFeatures? features,
        out int bestSpanIdx, out Vector3 bestPos, out float bestRouteDist)
    {
        bestSpanIdx = -1;
        bestPos = origin;
        bestRouteDist = Unreachable;

        if (!TryVerifyPhysicalFloorSupport(origin, features, out ITraceService trace, out float supportOriginZ))
            return false;

        Vector3 supportOrigin = new(origin.X, origin.Y, supportOriginZ);
        int w = _field.Width, h = _field.Height;

        for (int radius = 1; radius <= PhysicalFallbackMaxCellRadius; radius++)
        {
            float bestMetric = float.MaxValue;
            float bestDist = float.MaxValue;
            int ringBestIdx = -1;
            Vector3 ringBestPos = origin;

            for (int dy = -radius; dy <= radius; dy++)
            {
                int ny = cy + dy;
                if ((uint)ny >= (uint)h) continue;
                for (int dx = -radius; dx <= radius; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius) continue;
                    int nx = cx + dx;
                    if ((uint)nx >= (uint)w) continue;

                    int c = ny * w + nx;
                    int colStart = _index.Start[c];
                    ReadOnlySpan<FloorSpan> col = _field.Column(nx, ny);
                    for (int i = 0; i < col.Length; i++)
                    {
                        ref readonly FloorSpan sp = ref col[i];
                        if (!sp.Has(NavContent.Standable)) continue;
                        if (sp.Has(NavContent.Lethal | NavContent.Void | NavContent.Harmful)) continue;

                        int idx = colStart + i;
                        float d = _dist[idx];
                        if (d >= Unreachable) continue;

                        float posZ = _index.SettledFloorZ[idx] + OriginAboveFloor;
                        float dz = MathF.Abs(posZ - supportOriginZ);
                        if (dz > BotNavigation.JumpStepHeight) continue;

                        float ox = _index.FlatWorldX[idx] - supportOrigin.X;
                        float oy = _index.FlatWorldY[idx] - supportOrigin.Y;
                        float metric = ox * ox + oy * oy + dz * dz * 4f;
                        if (metric > bestMetric + 1e-3f
                            || (MathF.Abs(metric - bestMetric) <= 1e-3f && d >= bestDist))
                        {
                            continue;
                        }

                        var candPos = new Vector3(_index.FlatWorldX[idx], _index.FlatWorldY[idx], posZ);
                        if (!HasPhysicalFloorFallbackClearance(trace, supportOrigin, candPos, features))
                            continue;

                        bestMetric = metric;
                        bestDist = d;
                        ringBestIdx = idx;
                        ringBestPos = candPos;
                    }
                }
            }

            if (ringBestIdx >= 0)
            {
                bestSpanIdx = ringBestIdx;
                bestPos = ringBestPos;
                bestRouteDist = bestDist + (ringBestPos - supportOrigin).Length();
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Shared live + training query: when <see cref="DistanceAt"/> returns <see cref="Unreachable"/> at a
    /// physically supported floor position, snap to the nearest hull-safe, non-lethal, hurt-free finite-route
    /// span and return its snapped world origin and finite geodesic distance (zero allocations).
    /// Returns false if <paramref name="origin"/> already resolves directly via <see cref="DistanceAt"/> or
    /// fails physical floor / hull / hazard checks.
    /// </summary>
    public bool TryResolvePhysicalFloorDistance(Vector3 origin, MapFeatures? features,
        out Vector3 snappedPos, out float routeDist)
    {
        snappedPos = origin;
        routeDist = Unreachable;
        if (!_field.TryCell(origin, out int cx, out int cy))
            return false;
        int rawIdx = SpanIndexUnder(cx, cy, origin.X, origin.Y, origin.Z, enforceSameLayer: true);
        if (rawIdx >= 0 && _dist[rawIdx] < Unreachable)
            return false;
        return TryFindPhysicalFloorFallbackSpan(origin, cx, cy, features, out _, out snappedPos, out routeDist);
    }

    /// <summary>
    /// Wave 10 F1a: when an airborne bot is &gt; <see cref="BotNavigation.JumpStepHeight"/> above the floor
    /// (jump arc or jump-pad flight) and same-layer start + 3x3 pocket recovery both fail, trace straight down
    /// with the standing player hull (<see cref="SpawnSystem.PlayerMins"/>/<see cref="SpawnSystem.PlayerMaxs"/>)
    /// to locate the hull-verified unobstructed landing floor directly below <paramref name="origin"/>.
    /// Rejects intervening solid upper decks (trace stops at upper deck), steep slopes (&lt; 0.7 normal Z),
    /// void/sky drops, and lava/slime/harmful surfaces. Used ONLY for airborne corridor/ribbon guidance.
    /// </summary>
    private bool TryResolveAirborneLandingSpan(Vector3 origin, int cx, int cy, MapFeatures? features,
        out int startIdx, out Vector3 startPos, out float distHere)
    {
        startIdx = -1;
        startPos = origin;
        distHere = Unreachable;

        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;
        if (OverlapsHurtVolume(origin + mins, origin + maxs, features))
            return false;

        if (Api.Services is not null)
        {
            if (!TryGetMatchingTraceService(out ITraceService trace))
                return false;
            Vector3 downEnd = new(origin.X, origin.Y, origin.Z - 2048f);
            TraceResult tr = trace.Trace(origin, mins, maxs, downEnd, MoveFilter.NoMonsters, LivePlayerTraceMover);
            if (tr.StartSolid || tr.AllSolid || tr.Fraction >= 1f || tr.PlaneNormal.Z < 0.7f)
                return false;
            if ((tr.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
                || (tr.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
                return false;

            Vector3 landingPos = tr.EndPos;
            if (SweptHullOverlapsHurtVolume(origin, landingPos, mins, maxs, features)
                || OverlapsHurtVolume(landingPos + mins, landingPos + maxs, features))
                return false;

            int pcFeet = trace.PointContents(new Vector3(landingPos.X, landingPos.Y, landingPos.Z + mins.Z + 4f));
            int pcBody = trace.PointContents(landingPos);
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

            if (PocketTolerantReach && TryFindNearbyReachableSameLayerSpan(landingPos, cx, cy, features, out int nearIdx))
            {
                startIdx = nearIdx;
                startPos = new Vector3(_index.FlatWorldX[nearIdx], _index.FlatWorldY[nearIdx],
                    _index.SettledFloorZ[nearIdx] + OriginAboveFloor);
                distHere = _dist[nearIdx];
                return true;
            }

            if (TryFindPhysicalFloorFallbackSpan(landingPos, cx, cy, features, out int fbIdx, out Vector3 fbPos, out float fbDist))
            {
                startIdx = fbIdx;
                startPos = fbPos;
                distHere = fbDist;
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

        Vector3 topPos = new(origin.X, origin.Y, _index.SettledFloorZ[topIdx] + OriginAboveFloor);
        if (SweptHullOverlapsHurtVolume(origin, topPos, mins, maxs, features)
            || OverlapsHurtVolume(topPos + mins, topPos + maxs, features))
            return false;
        if (_dist[topIdx] < Unreachable)
        {
            startIdx = topIdx;
            startPos = topPos;
            distHere = _dist[topIdx];
            return true;
        }
        if (PocketTolerantReach && TryFindNearbyReachableSameLayerSpan(topPos, cx, cy, features, out int fallbackNearIdx))
        {
            startIdx = fallbackNearIdx;
            startPos = new Vector3(_index.FlatWorldX[fallbackNearIdx], _index.FlatWorldY[fallbackNearIdx],
                _index.SettledFloorZ[fallbackNearIdx] + OriginAboveFloor);
            distHere = _dist[fallbackNearIdx];
            return true;
        }
        return false;
    }

    private bool TryResolveStartSpan(Vector3 origin, int cx, int cy, bool isAirborne,
        out int startIdx, out Vector3 startPos, out float rawDistHere, out bool airborneResolved,
        MapFeatures? features = null)
    {
        airborneResolved = false;
        int rawIdx = SpanIndexUnder(cx, cy, origin.X, origin.Y, origin.Z, enforceSameLayer: true);
        rawDistHere = rawIdx < 0 ? Unreachable : _dist[rawIdx];
        if (rawIdx >= 0 && rawDistHere < Unreachable)
        {
            startIdx = rawIdx;
            startPos = origin;
            return true;
        }

        startIdx = -1;
        startPos = origin;
        if (PocketTolerantReach && TryFindNearbyReachableSameLayerSpan(origin, cx, cy, features, out int nearIdx))
        {
            startIdx = nearIdx;
            startPos = new Vector3(_index.FlatWorldX[nearIdx], _index.FlatWorldY[nearIdx],
                _index.SettledFloorZ[nearIdx] + OriginAboveFloor);
            return true;
        }

        if (TryFindPhysicalFloorFallbackSpan(origin, cx, cy, features, out int fbIdx, out Vector3 fbPos, out float fbDist))
        {
            startIdx = fbIdx;
            startPos = fbPos;
            rawDistHere = fbDist;
            return true;
        }

        if (isAirborne && TryResolveAirborneLandingSpan(origin, cx, cy, features, out int landIdx, out Vector3 landPos, out float landDist))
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

    private struct SegmentMeta
    {
        public int MinClearance;
        public float BestCategory;
        public int BestPriority;
        public bool AnyUncertain;
        public bool HasAnyHop;

        public static SegmentMeta Empty => new()
        {
            MinClearance = int.MaxValue,
            BestCategory = NeuralObservation.RibbonTransition.FlatWalk,
            BestPriority = 0,
            AnyUncertain = false,
            HasAnyHop = false,
        };

        public void NoteSpan(in FloorSpan sp)
        {
            int cl = sp.Clearance;
            if (cl < MinClearance) MinClearance = cl;
            if (!sp.Has(NavContent.Standable)
                || sp.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)
                || cl < NavField.MinStandClearance)
                AnyUncertain = true;
        }

        public void NoteHop(float category, int priority, bool uncertain)
        {
            HasAnyHop = true;
            if (priority > BestPriority)
            {
                BestPriority = priority;
                BestCategory = category;
            }
            if (uncertain) AnyUncertain = true;
        }
    }

    private void ClassifyHop(int fromIdx, int toIdx, bool isTransit, WarpLinks? warps,
        out float category, out int priority, out bool uncertain)
    {
        if (isTransit)
        {
            if (warps is not null
                && warps.EdgeKinds.TryGetValue(((long)fromIdx << 32) | (uint)toIdx, out byte kindByte)
                && (MapFeatureKind)kindByte == MapFeatureKind.JumpPad)
            {
                category = NeuralObservation.RibbonTransition.JumpPad;
                priority = 6;
                uncertain = false;
                return;
            }
            category = NeuralObservation.RibbonTransition.TeleporterOrWarpzone;
            priority = 7;
            uncertain = false;
            return;
        }

        ref readonly FloorSpan spA = ref _field.SpanAt(fromIdx);
        ref readonly FloorSpan spB = ref _field.SpanAt(toIdx);
        float hopDz = _index.SettledFloorZ[toIdx] - _index.SettledFloorZ[fromIdx];
        int w = _field.Width;
        int cellA = _index.FlatToCell[fromIdx];
        int cellB = _index.FlatToCell[toIdx];
        int dx = Math.Abs((cellB % w) - (cellA % w));
        int dy = Math.Abs((cellB / w) - (cellA / w));
        int cheb = dx > dy ? dx : dy;

        uncertain = !spB.Has(NavContent.Standable)
            || spB.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)
            || spB.Clearance < NavField.MinStandClearance
            || hopDz <= -192f;

        if (spA.Has(NavContent.Water) && !spB.Has(NavContent.Water))
        {
            category = NeuralObservation.RibbonTransition.SwimExit;
            priority = 4;
        }
        else if (cheb > 1 || hopDz > BotNavigation.StepHeight)
        {
            category = NeuralObservation.RibbonTransition.Jump;
            priority = 5;
        }
        else if (hopDz < -BotNavigation.StepHeight)
        {
            category = NeuralObservation.RibbonTransition.Drop;
            priority = 3;
        }
        else if (MathF.Abs(hopDz) > 2f || spB.SlopeDot < 250)
        {
            category = NeuralObservation.RibbonTransition.StepOrSlope;
            priority = 2;
        }
        else
        {
            category = NeuralObservation.RibbonTransition.FlatWalk;
            priority = 1;
        }
    }

    private static void WriteSegmentExtra(Span<float> ribbonExtra, int segIdx, float segStartZ, float segEndZ,
        in SegmentMeta meta, int fallbackClearance, bool available)
    {
        int o = segIdx * NeuralObservation.RibbonExtraChannels;
        if (o + 3 >= ribbonExtra.Length) return;
        if (!available)
        {
            ribbonExtra[o + 0] = 0f;
            ribbonExtra[o + 1] = Math.Clamp((segEndZ - segStartZ) / 128f, -2f, 2f);
            ribbonExtra[o + 2] = NeuralObservation.RibbonTransition.Unknown;
            ribbonExtra[o + 3] = -1f;
            return;
        }
        int cl = meta.MinClearance < int.MaxValue ? meta.MinClearance : fallbackClearance;
        ribbonExtra[o + 0] = Math.Clamp(cl / 288f, 0f, 1f);
        ribbonExtra[o + 1] = Math.Clamp((segEndZ - segStartZ) / 128f, -2f, 2f);
        ribbonExtra[o + 2] = meta.HasAnyHop ? meta.BestCategory : NeuralObservation.RibbonTransition.FlatWalk;
        ribbonExtra[o + 3] = meta.AnyUncertain ? 0f : 1f;
    }

    private static void FillUnavailableRibbonExtra(Span<float> ribbonExtra)
    {
        for (int i = 0; i + 3 < ribbonExtra.Length; i += 4)
        {
            ribbonExtra[i + 0] = 0f;
            ribbonExtra[i + 1] = 0f;
            ribbonExtra[i + 2] = NeuralObservation.RibbonTransition.Unknown;
            ribbonExtra[i + 3] = -1f;
        }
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
        => SampleCorridorAndRibbon(origin, corridorDist, ribbonSpacing,
            ribbonPoints, ribbonHazards, Span<float>.Empty,
            out corridorNear, out corridorFar, out distanceHere, isAirborne);

    /// <inheritdoc cref="SampleCorridorAndRibbon(Vector3, float, float, Span{Vector3}, Span{float}, out Vector3, out Vector3, out float, bool)"/>
    public void SampleCorridorAndRibbon(Vector3 origin, float corridorDist, float ribbonSpacing,
        Span<Vector3> ribbonPoints, Span<float> ribbonHazards, Span<float> ribbonExtra,
        out Vector3 corridorNear, out Vector3 corridorFar, out float distanceHere,
        bool isAirborne = false, MapFeatures? features = null)
    {
        bool wantExtra = !ribbonExtra.IsEmpty;
        if (!_field.TryCell(origin, out int cx, out int cy))
        {
            distanceHere = Unreachable;
            corridorNear = origin;
            corridorFar = origin;
            float h0 = _field.TrySampleBelow(origin, out FloorSpan s0) ? NavField.HazardScore(s0) : 0f;
            ribbonPoints.Fill(origin);
            ribbonHazards.Fill(h0);
            if (wantExtra) FillUnavailableRibbonExtra(ribbonExtra);
            return;
        }

        if (!TryResolveStartSpan(origin, cx, cy, isAirborne, out int startIdx, out Vector3 startPos,
                out float rawDistHere, out bool airborneResolved, features))
        {
            distanceHere = rawDistHere;
            corridorNear = origin;
            corridorFar = origin;
            float h0 = _field.TrySampleBelow(origin, out FloorSpan s0) ? NavField.HazardScore(s0) : 0f;
            ribbonPoints.Fill(origin);
            ribbonHazards.Fill(h0);
            if (wantExtra) FillUnavailableRibbonExtra(ribbonExtra);
            return;
        }

        distanceHere = rawDistHere;
        WarpLinks? warps = null;
        if (wantExtra) _warpCache.TryGetValue(_field, out warps);

        // Shared first walk: capture Ribbon[0] at ribbonSpacing and CorridorNear at corridorDist in one pass.
        float[] flatWorldX = _index.FlatWorldX;
        float[] flatWorldY = _index.FlatWorldY;
        float[] settledFloorZ = _index.SettledFloorZ;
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

        SegmentMeta seg0Meta = SegmentMeta.Empty;
        if (wantExtra) seg0Meta.NoteSpan(_field.SpanAt(startIdx));

        while (travelled < maxWalk && steps++ < 96)
        {
            int nxt = nextSpan[curIdx];
            if (nxt < 0) break;

            var next = new Vector3(flatWorldX[nxt], flatWorldY[nxt], settledFloorZ[nxt] + OriginAboveFloor);

            float stepSq = (next - cur).LengthSquared();
            if (travelled > 0f && stepSq > TransitHopDistSq) break;

            if (wantExtra && !gotR0)
            {
                ClassifyHop(curIdx, nxt, stepSq > TransitHopDistSq, warps, out float cat, out int prio, out bool unc);
                seg0Meta.NoteSpan(_field.SpanAt(nxt));
                seg0Meta.NoteHop(cat, prio, unc);
            }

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
            if (wantExtra)
                WriteSegmentExtra(ribbonExtra, 0, origin.Z, r0.Z, in seg0Meta, _field.SpanAt(r0Idx).Clearance, available: true);

            Vector3 rp = r0;
            int rIdx = r0Idx;
            for (int i = 1; i < ribbonPoints.Length; i++)
            {
                float prevZ = rp.Z;
                int resolved = ResolveChainedSpan(rIdx, rp);
                if (resolved >= 0 && _dist[resolved] < Unreachable)
                {
                    if (wantExtra)
                    {
                        rp = WalkFromSpanWithMeta(rp, resolved, ribbonSpacing, warps, out rIdx, out SegmentMeta segMeta);
                        WriteSegmentExtra(ribbonExtra, i, prevZ, rp.Z, in segMeta, _field.SpanAt(rIdx).Clearance, available: true);
                    }
                    else
                    {
                        rp = WalkFromSpan(rp, resolved, ribbonSpacing, out rIdx);
                    }
                }
                else if (wantExtra)
                {
                    SegmentMeta stale = SegmentMeta.Empty;
                    WriteSegmentExtra(ribbonExtra, i, prevZ, rp.Z, in stale, 0, available: false);
                }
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
            CompositeTransitionRadius, ribbonPoints, ribbonHazards, Span<float>.Empty,
            out corridorNear, out corridorFar, out distanceHere, isAirborne);

    /// <inheritdoc cref="SampleCompositeCorridorAndRibbon(Vector3, NavDistanceField?, float, float, Span{Vector3}, Span{float}, out Vector3, out Vector3, out float, bool)"/>
    public void SampleCompositeCorridorAndRibbon(Vector3 origin, NavDistanceField? nextRoute,
        float corridorDist, float ribbonSpacing,
        Span<Vector3> ribbonPoints, Span<float> ribbonHazards, Span<float> ribbonExtra,
        out Vector3 corridorNear, out Vector3 corridorFar, out float distanceHere,
        bool isAirborne = false, MapFeatures? features = null)
        => SampleCompositeCorridorAndRibbon(origin, nextRoute, corridorDist, ribbonSpacing,
            CompositeTransitionRadius, ribbonPoints, ribbonHazards, ribbonExtra,
            out corridorNear, out corridorFar, out distanceHere, isAirborne, features);

    /// <inheritdoc cref="SampleCompositeCorridorAndRibbon(Vector3, NavDistanceField?, float, float, Span{Vector3}, Span{float}, out Vector3, out Vector3, out float, bool)"/>
    public void SampleCompositeCorridorAndRibbon(Vector3 origin, NavDistanceField? nextRoute,
        float corridorDist, float ribbonSpacing, float transitionRadius,
        Span<Vector3> ribbonPoints, Span<float> ribbonHazards,
        out Vector3 corridorNear, out Vector3 corridorFar, out float distanceHere,
        bool isAirborne = false)
        => SampleCompositeCorridorAndRibbon(origin, nextRoute, corridorDist, ribbonSpacing,
            transitionRadius, ribbonPoints, ribbonHazards, Span<float>.Empty,
            out corridorNear, out corridorFar, out distanceHere, isAirborne, features: null);

    /// <inheritdoc cref="SampleCompositeCorridorAndRibbon(Vector3, NavDistanceField?, float, float, Span{Vector3}, Span{float}, out Vector3, out Vector3, out float, bool)"/>
    public void SampleCompositeCorridorAndRibbon(Vector3 origin, NavDistanceField? nextRoute,
        float corridorDist, float ribbonSpacing, float transitionRadius,
        Span<Vector3> ribbonPoints, Span<float> ribbonHazards, Span<float> ribbonExtra,
        out Vector3 corridorNear, out Vector3 corridorFar, out float distanceHere,
        bool isAirborne = false, MapFeatures? features = null)
    {
        if (nextRoute is null)
        {
            SampleCorridorAndRibbon(origin, corridorDist, ribbonSpacing, ribbonPoints, ribbonHazards, ribbonExtra,
                out corridorNear, out corridorFar, out distanceHere, isAirborne, features);
            return;
        }

        bool wantExtra = !ribbonExtra.IsEmpty;
        if (!_field.TryCell(origin, out int cx, out int cy))
        {
            distanceHere = Unreachable;
            corridorNear = origin;
            corridorFar = origin;
            float h0 = _field.TrySampleBelow(origin, out FloorSpan s0) ? NavField.HazardScore(s0) : 0f;
            ribbonPoints.Fill(origin);
            ribbonHazards.Fill(h0);
            if (wantExtra) FillUnavailableRibbonExtra(ribbonExtra);
            return;
        }

        if (!TryResolveStartSpan(origin, cx, cy, isAirborne, out int startIdx, out Vector3 startPos,
                out float rawDistHere, out bool airborneResolved, features))
        {
            distanceHere = rawDistHere;
            corridorNear = origin;
            corridorFar = origin;
            float h0 = _field.TrySampleBelow(origin, out FloorSpan s0) ? NavField.HazardScore(s0) : 0f;
            ribbonPoints.Fill(origin);
            ribbonHazards.Fill(h0);
            if (wantExtra) FillUnavailableRibbonExtra(ribbonExtra);
            return;
        }

        distanceHere = rawDistHere;

        NavDistanceField active = this;
        WarpLinks? activeWarps = null;
        if (wantExtra) _warpCache.TryGetValue(active._field, out activeWarps);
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

        float prevRibbonZ = origin.Z;
        SegmentMeta curSegMeta = SegmentMeta.Empty;
        if (wantExtra) curSegMeta.NoteSpan(active._field.SpanAt(startIdx));

        while (nextRibbon < ribbonPoints.Length && travelled >= (nextRibbon + 1) * safeSpacing)
        {
            ribbonPoints[nextRibbon] = startPos;
            ribbonHazards[nextRibbon] = active.HazardAtSample(startPos, startIdx);
            if (wantExtra)
            {
                WriteSegmentExtra(ribbonExtra, nextRibbon, prevRibbonZ, startPos.Z, in curSegMeta,
                    active._field.SpanAt(startIdx).Clearance, available: true);
                prevRibbonZ = startPos.Z;
                curSegMeta = SegmentMeta.Empty;
                curSegMeta.NoteSpan(active._field.SpanAt(startIdx));
            }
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
                && active.HasCompositeCheckpointLos(cur, active.Goal)
                && TrySwitchCompositeField(nextRoute, cur, features, out int switchedIdx))
            {
                bool abruptDrop = false;
                if (!atSeed)
                {
                    int nextHop = nextRoute._nextSpan[switchedIdx];
                    if (nextHop >= 0)
                    {
                        float nextHopZ = nextRoute._index.SettledFloorZ[nextHop] + OriginAboveFloor;
                        if (nextHopZ - cur.Z < -128f)
                            abruptDrop = true;
                    }
                }
                if (!abruptDrop)
                {
                    active = nextRoute;
                    curIdx = switchedIdx;
                    switched = true;
                    if (wantExtra)
                    {
                        _warpCache.TryGetValue(active._field, out activeWarps);
                        curSegMeta.NoteSpan(active._field.SpanAt(curIdx));
                    }
                }
            }

            int nxt = active._nextSpan[curIdx];
            if (nxt < 0)
            {
                if (!switched && !ReferenceEquals(active, nextRoute)
                    && (cur - active.Goal).LengthSquared() <= transitionRadius * transitionRadius
                    && MathF.Abs(cur.Z - active.Goal.Z) <= 48f
                    && active.HasCompositeCheckpointLos(cur, active.Goal)
                    && TrySwitchCompositeField(nextRoute, cur, features, out int switchedIdx2))
                {
                    active = nextRoute;
                    curIdx = switchedIdx2;
                    switched = true;
                    if (wantExtra)
                    {
                        _warpCache.TryGetValue(active._field, out activeWarps);
                        curSegMeta.NoteSpan(active._field.SpanAt(curIdx));
                    }
                    continue;
                }
                break;
            }

            var next = new Vector3(
                active._index.FlatWorldX[nxt],
                active._index.FlatWorldY[nxt],
                active._index.SettledFloorZ[nxt] + OriginAboveFloor);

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

                if (wantExtra)
                {
                    active.ClassifyHop(curIdx, nxt, isTransit: true, activeWarps, out float cat, out int prio, out bool unc);
                    curSegMeta.NoteSpan(active._field.SpanAt(nxt));
                    curSegMeta.NoteHop(cat, prio, unc);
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
                    if (wantExtra)
                    {
                        WriteSegmentExtra(ribbonExtra, nextRibbon, prevRibbonZ, cur.Z, in curSegMeta,
                            active._field.SpanAt(curIdx).Clearance, available: true);
                        prevRibbonZ = cur.Z;
                        curSegMeta = SegmentMeta.Empty;
                        curSegMeta.NoteSpan(active._field.SpanAt(curIdx));
                    }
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

            if (wantExtra)
            {
                active.ClassifyHop(curIdx, nxt, isTransit: false, activeWarps, out float cat, out int prio, out bool unc);
                curSegMeta.NoteSpan(active._field.SpanAt(nxt));
                curSegMeta.NoteHop(cat, prio, unc);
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
                int sampleSpan = t < 0.5f ? curIdx : nxt;
                ribbonPoints[nextRibbon] = pt;
                ribbonHazards[nextRibbon] = active.HazardAtSample(pt, sampleSpan);
                if (wantExtra)
                {
                    WriteSegmentExtra(ribbonExtra, nextRibbon, prevRibbonZ, pt.Z, in curSegMeta,
                        active._field.SpanAt(sampleSpan).Clearance, available: true);
                    prevRibbonZ = pt.Z;
                    curSegMeta = SegmentMeta.Empty;
                    curSegMeta.NoteSpan(active._field.SpanAt(sampleSpan));
                }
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
            int endClearance = curIdx >= 0 ? active._field.SpanAt(curIdx).Clearance : 0;
            for (int j = nextRibbon; j < ribbonPoints.Length; j++)
            {
                ribbonPoints[j] = cur;
                ribbonHazards[j] = endHazard;
                if (wantExtra)
                {
                    WriteSegmentExtra(ribbonExtra, j, prevRibbonZ, cur.Z, in curSegMeta, endClearance, available: true);
                    prevRibbonZ = cur.Z;
                    curSegMeta = SegmentMeta.Empty;
                    if (curIdx >= 0) curSegMeta.NoteSpan(active._field.SpanAt(curIdx));
                }
            }
        }
    }

    private bool HasCompositeCheckpointLos(Vector3 cur, Vector3 goal)
    {
        if ((goal - cur).LengthSquared() <= 4f)
            return true;
        ITraceService? trace;
        if (VortexArena.Common.Services.Api.Services is not null)
        {
            trace = TryGetMatchingTraceService(out ITraceService liveTrace)
                ? liveTrace
                : (_field.BoundWorld is null ? VortexArena.Common.Services.Api.Trace : _index.GetStaticWorldTrace());
        }
        else
        {
            trace = _index.GetStaticWorldTrace();
        }
        if (trace is null)
            return true;
        var trOrigin = trace.Trace(
            cur, Vector3.Zero, Vector3.Zero, goal, VortexArena.Common.Framework.MoveFilter.NoMonsters, LivePlayerTraceMover);
        if (!trOrigin.StartSolid && !trOrigin.AllSolid && trOrigin.Fraction >= 0.99f)
            return true;
        Vector3 eye = new(0f, 0f, 24f);
        var trEye = trace.Trace(
            cur + eye, Vector3.Zero, Vector3.Zero, goal + eye, VortexArena.Common.Framework.MoveFilter.NoMonsters, LivePlayerTraceMover);
        return !trEye.StartSolid && !trEye.AllSolid && trEye.Fraction >= 0.99f;
    }

    private static bool TrySwitchCompositeField(NavDistanceField nextField, Vector3 at, MapFeatures? features,
        out int switchedIdx)
    {
        switchedIdx = -1;
        if (!nextField._field.TryCell(at, out int ncx, out int ncy))
            return false;
        int idx = nextField.SpanIndexUnder(ncx, ncy, at.Z);
        if (idx >= 0 && nextField._dist[idx] < Unreachable
            && MathF.Abs(nextField._index.SettledFloorZ[idx] + OriginAboveFloor - at.Z) <= BotNavigation.JumpStepHeight)
        {
            switchedIdx = idx;
            return true;
        }
        if (PocketTolerantReach && nextField.TryFindNearbyReachableSameLayerSpan(at, ncx, ncy, features, out int nearIdx))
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
        => SampleRouteRibbon(origin, spacing, ribbonPoints, ribbonHazards, Span<float>.Empty, isAirborne);

    /// <inheritdoc cref="SampleRouteRibbon(Vector3, float, Span{Vector3}, Span{float}, bool)"/>
    public void SampleRouteRibbon(Vector3 origin, float spacing, Span<Vector3> ribbonPoints, Span<float> ribbonHazards,
        Span<float> ribbonExtra, bool isAirborne = false)
    {
        if (ribbonPoints.Length == 0) return;
        bool wantExtra = !ribbonExtra.IsEmpty;
        if (!_field.TryCell(origin, out int cx, out int cy))
        {
            float h0 = _field.TrySampleBelow(origin, out FloorSpan s0) ? NavField.HazardScore(s0) : 0f;
            ribbonPoints.Fill(origin);
            ribbonHazards.Fill(h0);
            if (wantExtra) FillUnavailableRibbonExtra(ribbonExtra);
            return;
        }
        if (!TryResolveStartSpan(origin, cx, cy, isAirborne, out int curIdx, out Vector3 startPos, out _, out bool airborneResolved))
        {
            float h0 = _field.TrySampleBelow(origin, out FloorSpan s0) ? NavField.HazardScore(s0) : 0f;
            ribbonPoints.Fill(origin);
            ribbonHazards.Fill(h0);
            if (wantExtra) FillUnavailableRibbonExtra(ribbonExtra);
            return;
        }

        WarpLinks? warps = null;
        if (wantExtra) _warpCache.TryGetValue(_field, out warps);

        Vector3 rp = startPos;
        float prevZ = origin.Z;
        float firstRemaining = MathF.Max(0f, spacing - InitialWalkTravel(origin, startPos, airborneResolved));
        for (int i = 0; i < ribbonPoints.Length; i++)
        {
            if (i > 0)
            {
                prevZ = rp.Z;
                curIdx = ResolveChainedSpan(curIdx, rp);
                if (curIdx < 0 || _dist[curIdx] >= Unreachable)
                {
                    float h = _field.TrySampleBelow(rp, out FloorSpan s) ? NavField.HazardScore(s) : 0f;
                    SegmentMeta stale = SegmentMeta.Empty;
                    for (int j = i; j < ribbonPoints.Length; j++)
                    {
                        ribbonPoints[j] = rp;
                        ribbonHazards[j] = h;
                        if (wantExtra) WriteSegmentExtra(ribbonExtra, j, prevZ, rp.Z, in stale, 0, available: false);
                        prevZ = rp.Z;
                    }
                    return;
                }
            }
            float stepDist = i == 0 ? firstRemaining : spacing;
            if (wantExtra)
            {
                SegmentMeta segMeta;
                if (stepDist > 0f)
                {
                    rp = WalkFromSpanWithMeta(rp, curIdx, stepDist, warps, out curIdx, out segMeta);
                }
                else
                {
                    segMeta = SegmentMeta.Empty;
                    segMeta.NoteSpan(_field.SpanAt(curIdx));
                }
                WriteSegmentExtra(ribbonExtra, i, prevZ, rp.Z, in segMeta, _field.SpanAt(curIdx).Clearance, available: true);
            }
            else if (stepDist > 0f)
            {
                rp = WalkFromSpan(rp, curIdx, stepDist, out curIdx);
            }
            ribbonPoints[i] = rp;
            ribbonHazards[i] = HazardAtSample(rp, curIdx);
        }
    }

    private Vector3 WalkFromSpanWithMeta(Vector3 from, int curIdx, float lookahead, WarpLinks? warps,
        out int endIdx, out SegmentMeta meta)
    {
        float[] flatWorldX = _index.FlatWorldX;
        float[] flatWorldY = _index.FlatWorldY;
        float[] settledFloorZ = _index.SettledFloorZ;
        int[] nextSpan = _nextSpan;

        meta = SegmentMeta.Empty;
        meta.NoteSpan(_field.SpanAt(curIdx));

        float travelled = 0f;
        Vector3 cur = from;
        int steps = 0;

        while (travelled < lookahead && steps++ < 96)
        {
            int nxt = nextSpan[curIdx];
            if (nxt < 0) break;

            var next = new Vector3(flatWorldX[nxt], flatWorldY[nxt], settledFloorZ[nxt] + OriginAboveFloor);

            float stepSq = (next - cur).LengthSquared();
            if (travelled > 0f && stepSq > TransitHopDistSq) break;

            ClassifyHop(curIdx, nxt, stepSq > TransitHopDistSq, warps, out float cat, out int prio, out bool unc);
            meta.NoteSpan(_field.SpanAt(nxt));
            meta.NoteHop(cat, prio, unc);

            travelled += MathF.Sqrt(stepSq);
            cur = next;
            curIdx = nxt;
        }
        endIdx = curIdx;
        return cur;
    }

    /// <summary>
    /// Compute a validated world-space unit swim-exit direction toward a reachable dry shore/surface or ladder
    /// exit when the bot is in water (<c>WaterLevel &gt; 0</c>). Returns <see cref="Vector3.Zero"/> on dry land
    /// or when no exit is available. Zero heap allocations.
    /// </summary>
    public static Vector3 ComputeSwimExitDirection(Player bot, NavField? field, NavDistanceField? route, MapFeatures? features)
    {
        if (bot.WaterLevel <= 0 || field is null)
            return Vector3.Zero;

        Vector3 origin = bot.Origin;

        // 1. Follow the active water-resolved route up to 16 hops for the first dry standable span.
        if (route is not null && field.TryCell(origin, out int cx, out int cy)
            && route.TryResolveStartSpan(origin, cx, cy, isAirborne: !bot.OnGround, out int curIdx, out _, out _, out _, features))
        {
            int idx = curIdx;
            for (int hop = 0; hop < 16; hop++)
            {
                int nxt = route._nextSpan[idx];
                if (nxt < 0) break;
                ref readonly FloorSpan sp = ref field.SpanAt(nxt);
                if (sp.Has(NavContent.Standable)
                    && !sp.Has(NavContent.Water | NavContent.Lethal | NavContent.Void | NavContent.Harmful))
                {
                    var exitPos = new Vector3(
                        route._index.FlatWorldX[nxt],
                        route._index.FlatWorldY[nxt],
                        route._index.SettledFloorZ[nxt] + OriginAboveFloor);
                    Vector3 d = exitPos - origin;
                    float lenSq = d.LengthSquared();
                    if (lenSq > 1e-4f)
                        return d * (1f / MathF.Sqrt(lenSq));
                }
                idx = nxt;
            }
        }

        // 2. Nearby ladder volume extending above the bot's current height.
        if (features is not null)
        {
            Vector3 bestLadderDir = Vector3.Zero;
            float bestLadderDistSq = 512f * 512f;
            IReadOnlyList<MapFeature> all = features.All;
            for (int i = 0; i < all.Count; i++)
            {
                MapFeature f = all[i];
                if (f.Kind != MapFeatureKind.Ladder || f.Maxs.Z <= origin.Z) continue;
                var target = new Vector3(f.Centre.X, f.Centre.Y, MathF.Min(f.Maxs.Z, origin.Z + 128f));
                Vector3 d = target - origin;
                float dSq = d.LengthSquared();
                if (dSq > 1e-4f && dSq < bestLadderDistSq)
                {
                    bestLadderDistSq = dSq;
                    bestLadderDir = d * (1f / MathF.Sqrt(dSq));
                }
            }
            if (bestLadderDir != Vector3.Zero)
                return bestLadderDir;
        }

        // 3. Local 8-direction shore scan at 64, 128, 192 qu for nearest dry standable span.
        ReadOnlySpan<float> dxs = stackalloc float[] { 1f, 0.7071f, 0f, -0.7071f, -1f, -0.7071f, 0f, 0.7071f };
        ReadOnlySpan<float> dys = stackalloc float[] { 0f, 0.7071f, 1f, 0.7071f, 0f, -0.7071f, -1f, -0.7071f };
        ReadOnlySpan<float> radii = stackalloc float[] { 64f, 128f, 192f };
        float bestScore = float.MaxValue;
        Vector3 bestDir = Vector3.Zero;
        for (int ri = 0; ri < radii.Length; ri++)
        {
            float r = radii[ri];
            for (int d = 0; d < 8; d++)
            {
                var probe = new Vector3(origin.X + dxs[d] * r, origin.Y + dys[d] * r, origin.Z + BotNavigation.JumpStepHeight);
                if (!field.TryCell(probe, out int pcx, out int pcy)) continue;
                ReadOnlySpan<FloorSpan> col = field.Column(pcx, pcy);
                int pColStart = route is not null ? route._index.Start[pcy * field.Width + pcx] : 0;
                for (int si = 0; si < col.Length; si++)
                {
                    FloorSpan sp = col[si];
                    if (!sp.Has(NavContent.Standable)
                        || sp.Has(NavContent.Water | NavContent.Lethal | NavContent.Void | NavContent.Harmful))
                        continue;
                    float shoreFloorZ = route is not null ? route._index.SettledFloorZ[pColStart + si] : sp.FloorZ;
                    float shoreZ = shoreFloorZ + OriginAboveFloor;
                    if (shoreZ > origin.Z + 96f || shoreZ < origin.Z - 96f) continue;
                    Vector3 centre = field.CellCentre(pcx, pcy);
                    var cand = new Vector3(centre.X, centre.Y, shoreZ);
                    float score = route is not null ? route.DistanceAt(cand) : (cand - origin).Length();
                    if (score >= Unreachable) score = 1e6f + (cand - origin).Length();
                    if (score < bestScore)
                    {
                        Vector3 delta = cand - origin;
                        float lenSq = delta.LengthSquared();
                        if (lenSq > 1e-4f)
                        {
                            bestScore = score;
                            bestDir = delta * (1f / MathF.Sqrt(lenSq));
                        }
                    }
                }
            }
            if (bestDir != Vector3.Zero)
                return bestDir;
        }
        return Vector3.Zero;
    }

    private Vector3 WalkFromSpan(Vector3 from, int curIdx, float lookahead, out int endIdx)
    {
        float[] flatWorldX = _index.FlatWorldX;
        float[] flatWorldY = _index.FlatWorldY;
        float[] settledFloorZ = _index.SettledFloorZ;
        int[] nextSpan = _nextSpan;

        float travelled = 0f;
        Vector3 cur = from;
        int steps = 0;

        while (travelled < lookahead && steps++ < 96)
        {
            int nxt = nextSpan[curIdx];
            if (nxt < 0) break;

            var next = new Vector3(flatWorldX[nxt], flatWorldY[nxt], settledFloorZ[nxt] + OriginAboveFloor);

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
        float[] floorZ = _index.SettledFloorZ;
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
        if (spanIdx == _index.Start[cell] && _index.SettledFloorZ[spanIdx] <= p.Z + BotNavigation.StepHeight)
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
                int colStart = _index.Start[c];
                ReadOnlySpan<FloorSpan> col = _field.Column(x, y);
                for (int i = 0; i < col.Length; i++)
                {
                    int idx = colStart + i;
                    float d = _dist[idx];
                    if (d < min || d > max) continue;
                    if (((NavContent)col[i].Content & NavContent.Standable) == 0) continue;
                    Vector3 centre = _field.CellCentre(x, y);
                    result.Add(new Vector3(centre.X, centre.Y, _index.SettledFloorZ[idx] + 26f));
                    break;
                }
            }
        }
        return result;
    }
}
