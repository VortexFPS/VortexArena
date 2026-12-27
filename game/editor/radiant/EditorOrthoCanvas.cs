using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using VortexArena.Game.Vmap;
using NVec2 = System.Numerics.Vector2;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Editor.Radiant;

/// <summary>
/// Shared 3D geometry/link cache across all orthographic panes in <see cref="EditorRadiantWorkspace"/> so
/// brush face windings, bounds, entity links, and jump-pad arcs are computed at most once per
/// <c>(VmapDocument, GeometryVersion)</c> instead of once per pane per redraw.
/// </summary>
public sealed class RadiantDocumentRenderCache
{
    public sealed record CachedBrush(
        VmapBrush Brush,
        NVec3 Mins,
        NVec3 Maxs,
        NVec3[][] Windings,
        NVec3[] EdgePairs,
        bool IsTrigger,
        bool IsEntityBrush);

    public sealed record CachedPatch(VmapPatch Patch, NVec3 Mins, NVec3 Maxs);

    private VmapDocument? _doc;
    private bool _hasCommittedDoc;
    private int _geomVersion = -1;
    private uint _blockVersion;
    public int CommittedRevision { get; private set; }

    private const int AsyncBrushThreshold = 4096;
    // Dedicated bounded SOH chunk pools (< 85 KB LOH threshold) eliminate BOTH 7–16 MB LOH allocations AND
    // ArrayPool<T>.Shared's ~8-array-per-core eviction storm on 75k-brush maps (Catharsis), while Clear()
    // releases all retained arrays when Radiant closes.
    private const int BrushChunkShift = 10;
    private const int BrushChunkSize = 1 << BrushChunkShift; // 1024
    private const int BrushChunkMask = BrushChunkSize - 1;
    private const int PlaneChunkSize = 2048; // 32 KB per VmapPlane[2048]

    private sealed class SohChunkPool<T>
    {
        private readonly object _gate = new();
        private readonly Stack<T[]> _stack;
        private readonly int _exactLen;
        private readonly int _maxRetained;
        private long _generation;

        public SohChunkPool(int exactLen, int maxRetained)
        {
            _exactLen = exactLen;
            _maxRetained = maxRetained;
            _stack = new Stack<T[]>(Math.Min(maxRetained, 64));
        }

        public T[] Rent(int minLength, long expectedGen)
        {
            if (minLength <= _exactLen)
            {
                lock (_gate)
                {
                    if (expectedGen == _generation && _stack.Count > 0)
                        return _stack.Pop();
                }
                return new T[_exactLen];
            }
            return new T[minLength];
        }

        public void Return(T[] chunk, bool clear, long poolGen)
        {
            if (chunk.Length != _exactLen)
                return;
            if (clear)
                Array.Clear(chunk, 0, chunk.Length);
            lock (_gate)
            {
                if (poolGen == _generation && _stack.Count < _maxRetained)
                    _stack.Push(chunk);
            }
        }

        public void Clear(long nextGen)
        {
            lock (_gate)
            {
                _generation = nextGen;
                _stack.Clear();
            }
        }
    }

    private static long s_poolGeneration;
    private static readonly SohChunkPool<AsyncBrushInput> s_brushInputPool = new(BrushChunkSize, 128);
    private static readonly SohChunkPool<VmapPlane> s_planeChunkPool = new(PlaneChunkSize, 512);
    private static readonly SohChunkPool<CachedBrush?> s_builtBrushPool = new(BrushChunkSize, 128);

    public static void ClearPools()
    {
        long nextGen = System.Threading.Interlocked.Increment(ref s_poolGeneration);
        s_brushInputPool.Clear(nextGen);
        s_planeChunkPool.Clear(nextGen);
        s_builtBrushPool.Clear(nextGen);
    }
    private readonly record struct AsyncBrushInput(
        VmapBrush Brush,
        CachedBrushGeom? Cached,
        NVec3[][]? CachedWindings,
        ulong PlaneHash,
        int PlaneChunk,
        int PlaneStart,
        int PlaneCount,
        bool IsTrigger,
        bool IsEntityBrush);

    private sealed record AsyncBuildOutput(
        List<CachedBrush> Brushes,
        List<CachedPatch> Patches,
        List<VmapEntityLink> Links,
        List<JumpPadArc> JumpPadArcs);

    private VmapDocument? _pendingDoc;
    private int _pendingGeomVersion = -1;
    private uint _pendingBlockVersion;
    private int _pendingCaptureCursor;
    private int _pendingBrushCount;
    private long _pendingPoolGen;
    private List<AsyncBrushInput[]>? _pendingBrushChunks;
    private List<VmapPlane[]>? _pendingPlaneChunks;
    private int _pendingPlaneChunkUsed;
    private HashSet<int>? _pendingEntityIds;
    private HashSet<int>? _pendingTriggerIds;
    private System.Threading.CancellationTokenSource? _pendingCts;
    private System.Threading.Tasks.Task<AsyncBuildOutput?>? _pendingTask;
    private const int CaptureBrushesPerFrame = 8192;

    public List<CachedBrush> Brushes { get; private set; } = new();
    public List<CachedPatch> Patches { get; private set; } = new();
    public List<VmapEntityLink> Links { get; private set; } = new();
    public List<JumpPadArc> JumpPadArcs { get; private set; } = new();

    public void Clear()
    {
        CancelPending();
        _doc = null;
        _hasCommittedDoc = false;
        _geomVersion = -1;
        _blockVersion = 0;
        Brushes.Clear();
        Patches.Clear();
        Links.Clear();
        JumpPadArcs.Clear();
        CommittedRevision++;
    }

    private static T[] RentChunk<T>(SohChunkPool<T> pool, List<T[]> chunks, int minLength, long poolGen)
    {
        T[] chunk = pool.Rent(minLength, poolGen);
        try
        {
            chunks.Add(chunk);
            return chunk;
        }
        catch
        {
            pool.Return(chunk, clear: false, poolGen);
            throw;
        }
    }

    private static void ReturnChunkList<T>(SohChunkPool<T> pool, ref List<T[]>? chunks, bool clear, long poolGen)
    {
        List<T[]>? owned = chunks;
        chunks = null;
        if (owned is null)
            return;
        for (int i = 0; i < owned.Count; i++)
        {
            T[]? c = owned[i];
            if (c is { Length: > 0 })
                pool.Return(c, clear, poolGen);
        }
        owned.Clear();
    }

    private static void ReturnChunkArray<T>(SohChunkPool<T> pool, ref T[][]? chunks, bool clear, long poolGen)
    {
        T[][]? owned = chunks;
        chunks = null;
        if (owned is null)
            return;
        for (int i = 0; i < owned.Length; i++)
        {
            T[]? c = owned[i];
            if (c is { Length: > 0 })
            {
                owned[i] = null!;
                pool.Return(c, clear, poolGen);
            }
        }
    }

    public void CancelPending()
    {
        if (_pendingCts is not null)
        {
            try { _pendingCts.Cancel(); }
            catch (ObjectDisposedException) { }
            // Disposal is owned by the background worker's finally block so Parallel.For never observes a
            // disposed CancellationTokenSource mid-flight.
            _pendingCts = null;
        }
        _pendingTask = null;
        _pendingDoc = null;
        _pendingGeomVersion = -1;
        _pendingCaptureCursor = 0;
        _pendingBrushCount = 0;
        long poolGen = _pendingPoolGen;
        ReturnChunkList(s_brushInputPool, ref _pendingBrushChunks, clear: true, poolGen);
        ReturnChunkList(s_planeChunkPool, ref _pendingPlaneChunks, clear: false, poolGen);
        _pendingPlaneChunkUsed = 0;
        _pendingEntityIds = null;
        _pendingTriggerIds = null;
    }

    private sealed class CachedBrushGeom
    {
        public ulong PlaneHash;
        public bool Valid;
        public NVec3 Mins;
        public NVec3 Maxs;
        public NVec3[][] Windings = Array.Empty<NVec3[]>();
        public NVec3[] EdgePairs = Array.Empty<NVec3>();
    }

    private static readonly ConditionalWeakTable<VmapBrush, CachedBrushGeom> s_brushGeomCache = new();

    private static ulong ComputeBrushPlaneHash(VmapBrush b)
    {
        ulong h = 14695981039346656037UL ^ (uint)b.Faces.Count;
        h *= 1099511628211UL;
        for (int i = 0; i < b.Faces.Count; i++)
        {
            VmapPlane p = b.Faces[i].Plane;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(p.Normal.X)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(p.Normal.Y)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(p.Normal.Z)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(p.Dist)) * 1099511628211UL;
        }
        return h;
    }

    private static CachedBrushGeom BuildBrushGeomFromWindings(NVec3[][] windings, ulong sig)
    {
        NVec3 lo = new(float.MaxValue), hi = new(float.MinValue);
        bool any = false;
        for (int f = 0; f < windings.Length; f++)
        {
            NVec3[] w = windings[f];
            for (int v = 0; v < w.Length; v++)
            {
                lo = NVec3.Min(lo, w[v]);
                hi = NVec3.Max(hi, w[v]);
                any = true;
            }
        }
        return any
            ? new CachedBrushGeom
            {
                PlaneHash = sig,
                Valid = true,
                Mins = lo,
                Maxs = hi,
                Windings = windings,
                EdgePairs = BuildUniqueEdgePairs(windings),
            }
            : new CachedBrushGeom { PlaneHash = sig, Valid = false };
    }

    private static CachedBrushGeom BuildBrushGeomFromPlanes(VmapPlane[][]? planeChunks, int chunkIdx, int start, int count, ulong sig)
        => BuildBrushGeomFromWindings(
            count > 0 && planeChunks is not null && (uint)chunkIdx < (uint)planeChunks.Length
                ? VmapWinding.BuildWindingsFromPlanes(planeChunks[chunkIdx].AsSpan(start, count))
                : Array.Empty<NVec3[]>(),
            sig);

    private static CachedBrushGeom GetOrBuildBrushGeom(VmapBrush b)
    {
        ulong sig = ComputeBrushPlaneHash(b);
        if (s_brushGeomCache.TryGetValue(b, out CachedBrushGeom? cached) && cached.PlaneHash == sig)
            return cached;

        NVec3[][] windings = VmapWinding.TryGetCachedBrushWindings(b, out NVec3[][] existing)
            ? existing
            : VmapWinding.BuildBrushWindings(b);
        CachedBrushGeom entry = BuildBrushGeomFromWindings(windings, sig);
        s_brushGeomCache.AddOrUpdate(b, entry);
        return entry;
    }

    private static NVec3[] BuildUniqueEdgePairs(NVec3[][] windings)
    {
        int totalEdges = 0;
        for (int f = 0; f < windings.Length; f++)
            if (windings[f].Length >= 3)
                totalEdges += windings[f].Length;
        if (totalEdges == 0)
            return Array.Empty<NVec3>();

        // Fast zero-HashSet path for typical convex brushes (<= 64 half-edges, e.g. 6-face boxes have 24).
        if (totalEdges <= 64)
        {
            Span<ulong> keysA = stackalloc ulong[totalEdges];
            Span<ulong> keysB = stackalloc ulong[totalEdges];
            Span<NVec3> pairsBuf = stackalloc NVec3[totalEdges * 2];
            int unique = 0;
            for (int f = 0; f < windings.Length; f++)
            {
                NVec3[] w = windings[f];
                if (w.Length < 3)
                    continue;
                NVec3 prev = w[w.Length - 1];
                for (int v = 0; v < w.Length; v++)
                {
                    NVec3 cur = w[v];
                    if ((cur - prev).LengthSquared() >= 1e-4f)
                    {
                        long ax = (long)MathF.Round(prev.X * 16f), ay = (long)MathF.Round(prev.Y * 16f), az = (long)MathF.Round(prev.Z * 16f);
                        long bx = (long)MathF.Round(cur.X * 16f), by = (long)MathF.Round(cur.Y * 16f), bz = (long)MathF.Round(cur.Z * 16f);
                        bool flip = ax > bx || (ax == bx && (ay > by || (ay == by && az > bz)));
                        ulong k1 = flip
                            ? (unchecked((ulong)bx) * 73856093UL) ^ (unchecked((ulong)by) * 19349663UL) ^ (unchecked((ulong)bz) * 83492791UL)
                            : (unchecked((ulong)ax) * 73856093UL) ^ (unchecked((ulong)ay) * 19349663UL) ^ (unchecked((ulong)az) * 83492791UL);
                        ulong k2 = flip
                            ? (unchecked((ulong)ax) * 2654435761UL) ^ (unchecked((ulong)ay) * 2246822519UL) ^ (unchecked((ulong)az) * 3266489917UL)
                            : (unchecked((ulong)bx) * 2654435761UL) ^ (unchecked((ulong)by) * 2246822519UL) ^ (unchecked((ulong)bz) * 3266489917UL);
                        bool dup = false;
                        for (int k = 0; k < unique; k++)
                        {
                            if (keysA[k] == k1 && keysB[k] == k2)
                            {
                                dup = true;
                                break;
                            }
                        }
                        if (!dup)
                        {
                            keysA[unique] = k1;
                            keysB[unique] = k2;
                            pairsBuf[unique * 2] = prev;
                            pairsBuf[unique * 2 + 1] = cur;
                            unique++;
                        }
                    }
                    prev = cur;
                }
            }
            if (unique == 0)
                return Array.Empty<NVec3>();
            int outLen = unique * 2;
            var trimmed = new NVec3[outLen];
            pairsBuf[..outLen].CopyTo(trimmed);
            return trimmed;
        }

        var seen = new HashSet<(long, long, long, long, long, long)>(totalEdges);
        var pairs = new List<NVec3>(totalEdges);
        for (int f = 0; f < windings.Length; f++)
        {
            NVec3[] w = windings[f];
            if (w.Length < 3)
                continue;
            NVec3 prev = w[w.Length - 1];
            for (int v = 0; v < w.Length; v++)
            {
                NVec3 cur = w[v];
                if ((cur - prev).LengthSquared() >= 1e-4f)
                {
                    long ax = (long)MathF.Round(prev.X * 16f), ay = (long)MathF.Round(prev.Y * 16f), az = (long)MathF.Round(prev.Z * 16f);
                    long bx = (long)MathF.Round(cur.X * 16f), by = (long)MathF.Round(cur.Y * 16f), bz = (long)MathF.Round(cur.Z * 16f);
                    bool flip = ax > bx || (ax == bx && (ay > by || (ay == by && az > bz)));
                    var key = flip ? (bx, by, bz, ax, ay, az) : (ax, ay, az, bx, by, bz);
                    if (seen.Add(key))
                    {
                        pairs.Add(prev);
                        pairs.Add(cur);
                    }
                }
                prev = cur;
            }
        }
        return pairs.ToArray();
    }

    public bool EnsureFresh(VmapDocument? doc, int geometryVersion, VmapVisibility? visibility)
    {
        if (doc is null)
        {
            if (_doc is null && _pendingTask is null)
                return false;
            Clear();
            return true;
        }

        uint blockVersion = doc.Blocks.BlockVersion;
        if (_hasCommittedDoc && ReferenceEquals(doc, _doc) && geometryVersion == _geomVersion)
        {
            CancelPending();
            if (blockVersion == _blockVersion)
                return false;
            if (!VmapEntityLinks.TryStepCachedJumpPadArcs(doc, geometryVersion, maxMillis: 1.5, out List<JumpPadArc> updatedArcs))
                return false;
            JumpPadArcs.Clear();
            JumpPadArcs.AddRange(updatedArcs);
            _blockVersion = blockVersion;
            CommittedRevision++;
            return true;
        }

        // Clear stale geometry immediately on a document switch so old-map brushes/patches/arcs never linger
        // while a large newly-loaded document is building asynchronously.
        bool docSwitched = !ReferenceEquals(_doc, doc);
        if (docSwitched)
        {
            CancelPending();
            _doc = doc;
            _hasCommittedDoc = false;
            _geomVersion = -1;
            _blockVersion = 0;
            Brushes.Clear();
            Patches.Clear();
            Links.Clear();
            JumpPadArcs.Clear();
            CommittedRevision++;
        }

        // For huge maps (e.g. catharsis with 75k+ brushes), evaluate brush windings and edge pairs on a
        // worker thread so opening the Radiant workspace or editing a brush never freezes the main thread.
        int brushCount = doc.Brushes.Count;
        if (brushCount >= AsyncBrushThreshold)
        {
            if (_pendingTask is not null && ReferenceEquals(_pendingDoc, doc) && _pendingGeomVersion == geometryVersion)
            {
                if (!_pendingTask.IsCompleted)
                    return docSwitched;

                AsyncBuildOutput? built = null;
                try { built = _pendingTask.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
                catch (Exception) { }
                uint committedBlockVer = _pendingBlockVersion;
                CancelPending();
                if (built is null)
                    return docSwitched;

                _doc = doc;
                _hasCommittedDoc = true;
                _geomVersion = geometryVersion;
                _blockVersion = committedBlockVer;
                // Adopt the worker-built lists directly instead of allocating a second 75k-element backing
                // array on the main thread during commit.
                Brushes = built.Brushes;
                Patches = built.Patches;
                Links = built.Links;
                JumpPadArcs = built.JumpPadArcs;
                CommittedRevision++;
                return true;
            }

            // Time-sliced immutable snapshot capture across frames using SOH chunks so opening Radiant or
            // editing a brush on huge maps (75k+ brushes) never freezes the main thread or allocates on LOH.
            if (!ReferenceEquals(_pendingDoc, doc) || _pendingGeomVersion != geometryVersion
                || _pendingBrushChunks is null || _pendingBrushCount != brushCount)
            {
                CancelPending();
                visibility?.SyncDocumentKinds(doc);

                var asyncEntityIds = new HashSet<int>();
                var asyncTriggerIds = new HashSet<int>();
                foreach (VmapEntity e in doc.Entities)
                {
                    if (!e.IsBrushEntity || string.Equals(e.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                        continue;
                    bool isTrigger = VmapVisibility.IsTriggerEntity(e);
                    foreach (int bid in e.BrushIds)
                    {
                        asyncEntityIds.Add(bid);
                        if (isTrigger)
                            asyncTriggerIds.Add(bid);
                    }
                }
                _pendingDoc = doc;
                _pendingGeomVersion = geometryVersion;
                _pendingBrushCount = brushCount;
                _pendingPoolGen = System.Threading.Volatile.Read(ref s_poolGeneration);
                int estBrushChunks = (brushCount + BrushChunkSize - 1) >> BrushChunkShift;
                _pendingBrushChunks = new List<AsyncBrushInput[]>(estBrushChunks);
                _pendingPlaneChunks = null;
                _pendingPlaneChunkUsed = 0;
                _pendingEntityIds = asyncEntityIds;
                _pendingTriggerIds = asyncTriggerIds;
                _pendingCaptureCursor = 0;
            }

            List<AsyncBrushInput[]> pendingBrushChunks = _pendingBrushChunks;
            int totalBrushCount = _pendingBrushCount;
            long capturePoolGen = _pendingPoolGen;
            HashSet<int> entityIds = _pendingEntityIds!;
            HashSet<int> triggerIds = _pendingTriggerIds!;
            long capStart = System.Diagnostics.Stopwatch.GetTimestamp();
            long capBudget = (long)(1.5 * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            int endIdx = Math.Min(totalBrushCount, _pendingCaptureCursor + CaptureBrushesPerFrame);
            int processed = 0;
            int actualEnd = _pendingCaptureCursor;
            for (int i = _pendingCaptureCursor; i < endIdx; i++)
            {
                actualEnd = i + 1;
                processed++;
                int bChunkIdx = i >> BrushChunkShift;
                int bOffset = i & BrushChunkMask;
                while (pendingBrushChunks.Count <= bChunkIdx)
                    RentChunk(s_brushInputPool, pendingBrushChunks, BrushChunkSize, capturePoolGen);

                VmapBrush b = doc.Brushes[i];
                bool isTrig = triggerIds.Contains(b.Id) || (visibility?.IsTriggerBrush(b) ?? false);
                bool isEnt = b.SubmodelIndex != 0 || entityIds.Contains(b.Id);
                ulong sig = ComputeBrushPlaneHash(b);
                if (s_brushGeomCache.TryGetValue(b, out CachedBrushGeom? cached) && cached.PlaneHash == sig)
                {
                    pendingBrushChunks[bChunkIdx][bOffset] = new AsyncBrushInput(b, cached, null, sig, -1, 0, 0, isTrig, isEnt);
                }
                else if (VmapWinding.TryGetCachedBrushWindings(b, out NVec3[][] cachedWindings))
                {
                    pendingBrushChunks[bChunkIdx][bOffset] = new AsyncBrushInput(b, null, cachedWindings, sig, -1, 0, 0, isTrig, isEnt);
                }
                else
                {
                    int count = b.Faces.Count;
                    int pChunkIdx = -1;
                    int pStart = 0;
                    if (count > 0)
                    {
                        _pendingPlaneChunks ??= new List<VmapPlane[]>(16);
                        VmapPlane[] curChunk;
                        if (_pendingPlaneChunks.Count == 0
                            || _pendingPlaneChunkUsed + count > _pendingPlaneChunks[^1].Length)
                        {
                            curChunk = RentChunk(s_planeChunkPool, _pendingPlaneChunks, Math.Max(PlaneChunkSize, count), capturePoolGen);
                            _pendingPlaneChunkUsed = 0;
                        }
                        else
                        {
                            curChunk = _pendingPlaneChunks[^1];
                        }
                        pChunkIdx = _pendingPlaneChunks.Count - 1;
                        pStart = _pendingPlaneChunkUsed;
                        for (int f = 0; f < count; f++)
                            curChunk[pStart + f] = b.Faces[f].Plane;
                        _pendingPlaneChunkUsed = pStart + count;
                    }
                    pendingBrushChunks[bChunkIdx][bOffset] = new AsyncBrushInput(b, null, null, sig, pChunkIdx, pStart, count, isTrig, isEnt);
                }
                if ((processed & 255) == 0 && processed >= 256
                    && System.Diagnostics.Stopwatch.GetTimestamp() - capStart >= capBudget)
                    break;
            }
            _pendingCaptureCursor = actualEnd;
            if (_pendingCaptureCursor < totalBrushCount)
                return docSwitched;

            // Time-slice jump-pad arc computation so 75k-brush maps never stall main thread here either.
            if (!VmapEntityLinks.TryStepCachedJumpPadArcs(doc, geometryVersion, maxMillis: 1.5, out List<JumpPadArc> arcsCached))
                return docSwitched;
            var arcsSnap = new List<JumpPadArc>(arcsCached);
            _pendingBlockVersion = doc.Blocks.BlockVersion;

            var patchSnap = new List<CachedPatch>(doc.Patches.Count);
            for (int i = 0; i < doc.Patches.Count; i++)
            {
                VmapPatch p = doc.Patches[i];
                if (p.Controls.Count == 0)
                    continue;
                NVec3 lo = p.Controls[0], hi = p.Controls[0];
                for (int k = 1; k < p.Controls.Count; k++)
                {
                    lo = NVec3.Min(lo, p.Controls[k]);
                    hi = NVec3.Max(hi, p.Controls[k]);
                }
                patchSnap.Add(new CachedPatch(p, lo, hi));
            }
            var linksSnap = new List<VmapEntityLink>(VmapEntityLinks.GetCachedLinks(doc, geometryVersion));

            // Materialize chunk-pointer arrays and CancellationTokenSource BEFORE detaching from _pending* so any
            // allocation failure leaves _pending* owning all chunks for CancelPending() without leaks.
            AsyncBrushInput[][]? brushChunks = _pendingBrushChunks.ToArray();
            VmapPlane[][]? planeChunks = _pendingPlaneChunks is { Count: > 0 } ? _pendingPlaneChunks.ToArray() : null;
            var cts = new System.Threading.CancellationTokenSource();
            System.Threading.CancellationToken token = cts.Token;
            long workerPoolGen = capturePoolGen;
            _pendingBrushChunks = null;
            _pendingBrushCount = 0;
            _pendingPlaneChunks = null;
            _pendingPlaneChunkUsed = 0;
            _pendingEntityIds = null;
            _pendingTriggerIds = null;

            try
            {
                _pendingCts = cts;
                _pendingTask = System.Threading.Tasks.Task.Run<AsyncBuildOutput?>(() =>
                {
                    CachedBrush?[][]? builtChunks = null;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        int numBuiltChunks = (totalBrushCount + BrushChunkSize - 1) >> BrushChunkShift;
                        builtChunks = new CachedBrush?[numBuiltChunks][];
                        for (int c = 0; c < numBuiltChunks; c++)
                            builtChunks[c] = s_builtBrushPool.Rent(BrushChunkSize, workerPoolGen);
                        var opts = new System.Threading.Tasks.ParallelOptions
                        {
                            CancellationToken = token,
                            MaxDegreeOfParallelism = Math.Max(1, Math.Min(System.Environment.ProcessorCount - 3, 2)),
                        };
                        System.Threading.Tasks.Parallel.For(0, totalBrushCount, opts, i =>
                        {
                            AsyncBrushInput inp = brushChunks![i >> BrushChunkShift][i & BrushChunkMask];
                            CachedBrushGeom geom;
                            if (inp.Cached is not null)
                            {
                                geom = inp.Cached;
                            }
                            else
                            {
                                geom = inp.CachedWindings is { } cw
                                    ? BuildBrushGeomFromWindings(cw, inp.PlaneHash)
                                    : BuildBrushGeomFromPlanes(planeChunks, inp.PlaneChunk, inp.PlaneStart, inp.PlaneCount, inp.PlaneHash);
                                // ConditionalWeakTable is thread-safe and readers verify PlaneHash on every lookup,
                                // so publishing here avoids a 75k-brush main-thread hash/insert loop at commit time.
                                s_brushGeomCache.AddOrUpdate(inp.Brush, geom);
                            }
                            if (!geom.Valid)
                            {
                                // Explicitly clear slot in case any pool rental ever carried stale data.
                                builtChunks[i >> BrushChunkShift][i & BrushChunkMask] = null;
                                return;
                            }
                            builtChunks[i >> BrushChunkShift][i & BrushChunkMask] = new CachedBrush(
                                inp.Brush, geom.Mins, geom.Maxs, geom.Windings, geom.EdgePairs, inp.IsTrigger, inp.IsEntityBrush);
                        });
                        token.ThrowIfCancellationRequested();
                        var brushList = new List<CachedBrush>(totalBrushCount);
                        for (int i = 0; i < totalBrushCount; i++)
                        {
                            if (builtChunks[i >> BrushChunkShift][i & BrushChunkMask] is { } cb)
                                brushList.Add(cb);
                        }
                        return new AsyncBuildOutput(brushList, patchSnap, linksSnap, arcsSnap);
                    }
                    catch (OperationCanceledException)
                    {
                        return null;
                    }
                    finally
                    {
                        ReturnChunkArray(s_builtBrushPool, ref builtChunks, clear: true, workerPoolGen);
                        ReturnChunkArray(s_brushInputPool, ref brushChunks, clear: true, workerPoolGen);
                        ReturnChunkArray(s_planeChunkPool, ref planeChunks, clear: false, workerPoolGen);
                        cts.Dispose();
                    }
                });
            }
            catch
            {
                _pendingCts = null;
                ReturnChunkArray(s_brushInputPool, ref brushChunks, clear: true, workerPoolGen);
                ReturnChunkArray(s_planeChunkPool, ref planeChunks, clear: false, workerPoolGen);
                cts.Dispose();
                throw;
            }
            return docSwitched;
        }

        CancelPending();
        _doc = doc;
        _hasCommittedDoc = true;
        _geomVersion = geometryVersion;
        _blockVersion = blockVersion;

        Brushes.Clear();
        Patches.Clear();
        Links.Clear();
        JumpPadArcs.Clear();

        visibility?.SyncDocumentKinds(doc);

        var entityBrushIds = new HashSet<int>();
        var triggerBrushIds = new HashSet<int>();
        foreach (VmapEntity e in doc.Entities)
        {
            if (!e.IsBrushEntity || string.Equals(e.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                continue;
            bool isTrigger = VmapVisibility.IsTriggerEntity(e);
            foreach (int bid in e.BrushIds)
            {
                entityBrushIds.Add(bid);
                if (isTrigger)
                    triggerBrushIds.Add(bid);
            }
        }

        if (brushCount >= 64)
        {
            var built = new CachedBrush?[brushCount];
            var syncNewGeoms = new (VmapBrush Brush, CachedBrushGeom Geom)?[brushCount];
            var inputs = new (VmapBrush Brush, CachedBrushGeom? Cached, ulong Hash, bool IsTrig, bool IsEnt)[brushCount];
            for (int i = 0; i < brushCount; i++)
            {
                VmapBrush b = doc.Brushes[i];
                ulong sig = ComputeBrushPlaneHash(b);
                bool isTrig = triggerBrushIds.Contains(b.Id) || (visibility?.IsTriggerBrush(b) ?? false);
                bool isEnt = b.SubmodelIndex != 0 || entityBrushIds.Contains(b.Id);
                CachedBrushGeom? cached = s_brushGeomCache.TryGetValue(b, out CachedBrushGeom? hit) && hit.PlaneHash == sig
                    ? hit
                    : null;
                inputs[i] = (b, cached, sig, isTrig, isEnt);
            }
            var opts = new System.Threading.Tasks.ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Math.Min(System.Environment.ProcessorCount, 8)),
            };
            System.Threading.Tasks.Parallel.For(0, brushCount, opts, i =>
            {
                var inp = inputs[i];
                CachedBrushGeom geom;
                if (inp.Cached is not null)
                {
                    geom = inp.Cached;
                }
                else
                {
                    NVec3[][] windings = VmapWinding.TryGetCachedBrushWindings(inp.Brush, out NVec3[][] existingW)
                        ? existingW
                        : VmapWinding.BuildBrushWindings(inp.Brush);
                    geom = BuildBrushGeomFromWindings(windings, inp.Hash);
                    syncNewGeoms[i] = (inp.Brush, geom);
                }
                if (!geom.Valid)
                    return;
                built[i] = new CachedBrush(inp.Brush, geom.Mins, geom.Maxs, geom.Windings, geom.EdgePairs, inp.IsTrig, inp.IsEnt);
            });
            Brushes.Capacity = Math.Max(Brushes.Capacity, brushCount);
            for (int i = 0; i < brushCount; i++)
            {
                if (syncNewGeoms[i] is { } ng)
                    s_brushGeomCache.AddOrUpdate(ng.Brush, ng.Geom);
                if (built[i] is { } cb)
                    Brushes.Add(cb);
            }
        }
        else
        {
            for (int i = 0; i < brushCount; i++)
            {
                VmapBrush b = doc.Brushes[i];
                CachedBrushGeom geom = GetOrBuildBrushGeom(b);
                if (!geom.Valid)
                    continue;
                bool isTrig = triggerBrushIds.Contains(b.Id) || (visibility?.IsTriggerBrush(b) ?? false);
                bool isEnt = b.SubmodelIndex != 0 || entityBrushIds.Contains(b.Id);
                Brushes.Add(new CachedBrush(b, geom.Mins, geom.Maxs, geom.Windings, geom.EdgePairs, isTrig, isEnt));
            }
        }

        foreach (VmapPatch p in doc.Patches)
        {
            if (p.Controls.Count == 0)
                continue;
            NVec3 lo = p.Controls[0], hi = p.Controls[0];
            for (int i = 1; i < p.Controls.Count; i++)
            {
                lo = NVec3.Min(lo, p.Controls[i]);
                hi = NVec3.Max(hi, p.Controls[i]);
            }
            Patches.Add(new CachedPatch(p, lo, hi));
        }

        Links.AddRange(VmapEntityLinks.GetCachedLinks(doc, geometryVersion));
        JumpPadArcs.AddRange(VmapEntityLinks.GetCachedJumpPadArcs(doc, geometryVersion));
        CommittedRevision++;

        return true;
    }
}

/// <summary>Live visual settings snapshot shared across all <see cref="EditorOrthoCanvas"/> panes.</summary>
public readonly record struct RadiantCanvasViewState
{
    public RadiantCanvasViewState()
    {
    }

    public float VisualGridSize { get; init; } = 64f;
    public int GridMajorInterval { get; init; } = 8;
    public float WireAlpha { get; init; } = 0.72f;
    public EditorUnitMode UnitMode { get; init; } = EditorUnitMode.GameUnits;
    public EditorSizeLabelMode SizeLabelMode { get; init; } = EditorSizeLabelMode.Always;
    public bool ShowEntityLinks { get; init; } = true;
    public bool ShowJumpPadArcs { get; init; } = true;
    public bool ColorblindAxes { get; init; }
    public bool ShowPlainEntityLabels { get; init; } = true;
    public bool HasCamera { get; init; }
    public NVec3 CameraPosQuake { get; init; }
    public NVec3 CameraForwardQuake { get; init; } = NVec3.UnitX;
    public NVec3 CameraRightQuake { get; init; } = -NVec3.UnitY;
    public NVec3 CameraUpQuake { get; init; } = NVec3.UnitZ;
    public float CameraFovDeg { get; init; } = 90f;
}

/// <summary>
/// Custom-drawn 2D orthographic viewport for the Radiant workspace (backlog R2 &amp; R3, overhaul plan §7).
///
/// Zero <c>_Process</c> overhead: redraws exclusively via <see cref="CanvasItem.QueueRedraw"/> on pointer
/// events, resize, or version changes pushed from <see cref="EditorRadiantWorkspace"/>.
/// </summary>
public sealed partial class EditorOrthoCanvas : Control
{
    public const float BaseHeaderHeight = 22f;
    public const float BaseTopRulerHeight = 18f;
    public const float BaseLeftRulerWidth = 40f;

    private static readonly Color BgDefault = new(0.051f, 0.071f, 0.102f, 1f);
    private static readonly Color BgHighContrast = new(0.024f, 0.035f, 0.055f, 1f);
    private static readonly Color RulerBg = new(0.039f, 0.055f, 0.082f, 1f);
    private static readonly Color GridMinorColor = new(0.118f, 0.161f, 0.231f, 0.65f);
    private static readonly Color GridMajorColor = new(0.188f, 0.255f, 0.357f, 0.85f);
    private static readonly Color StructuralBrushColor = new(0.569f, 0.659f, 0.773f, 0.85f);
    private static readonly Color DetailBrushColor = new(0.322f, 0.718f, 0.808f, 0.85f);
    private static readonly Color EntityBrushColor = new(0.451f, 0.671f, 0.945f, 0.88f);
    private static readonly Color TriggerBrushColor = new(0.925f, 0.706f, 0.298f, 0.78f);
    private static readonly Color ToolBrushColor = new(0.686f, 0.545f, 0.863f, 0.68f);
    private static readonly Color PatchWireColor = new(0.376f, 0.816f, 0.635f, 0.82f);
    private static readonly Color LinkTriggerColor = new(1.000f, 0.780f, 0.251f, 0.88f);
    private static readonly Color LinkTeleporterColor = new(0.851f, 0.400f, 1.000f, 0.90f);
    private static readonly Color LinkJumpPadColor = new(0.251f, 0.922f, 1.000f, 0.85f);
    private static readonly Color LinkGenericColor = new(1.000f, 0.549f, 0.902f, 0.80f);
    private static readonly Color ArcClearColor = new(0.302f, 0.949f, 0.651f, 0.92f);
    private static readonly Color ArcBlockedColor = new(1.000f, 0.380f, 0.365f, 0.95f);
    private static readonly Color ClipLineColor = new(1.000f, 0.851f, 0.240f, 0.95f);

    private readonly StyleBoxFlat _pillBox = new() { AntiAliasing = true };
    private readonly HashSet<int> _selBrushSet = new();
    private readonly HashSet<int> _selPatchSet = new();
    private readonly HashSet<int> _selEntitySet = new();
    private readonly HashSet<ulong> _seenEdges = new(8192);
    private readonly Vector2[] _diamondPts = new Vector2[4];
    private readonly Vector2[] _conePts = new Vector2[3];

    private SubViewport? _staticVp;
    private StaticLayerCanvas? _staticCanvas;
    private bool _hasStaticCacheKey;
    private StaticCacheKey _lastStaticCacheKey;
    private int _staticCacheRevision;
    private bool _deferredStaticRetry;
    private SceneTree? _retryTree;
    private static ulong s_lastLargeStaticBuildFrame = ulong.MaxValue;
    private const int LargeStaticStaggerBrushThreshold = 4096;

    private readonly record struct StaticCacheKey(
        int Width,
        int Height,
        RadiantPaneAxis Axis,
        float CenterU,
        float CenterV,
        float UnitsPerPixel,
        float? SlabMin,
        float? SlabMax,
        VmapDocument? Doc,
        int CacheCommittedRevision,
        int VisVersion,
        int SelHash,
        float VisualGridSize,
        int GridMajorInterval,
        float WireAlpha,
        bool ShowEntityLinks,
        bool ShowJumpPadArcs,
        bool ColorblindAxes,
        bool ShowPlainEntityLabels,
        bool HighContrast,
        float HudScale);

    private sealed partial class StaticLayerCanvas : Control
    {
        private readonly EditorOrthoCanvas _owner;
        public StaticLayerCanvas(EditorOrthoCanvas owner)
        {
            _owner = owner;
            Name = "StaticLayerCanvas";
            MouseFilter = MouseFilterEnum.Ignore;
        }
        public override void _Draw() => _owner.DrawStaticLayer(this, new Rect2D(0f, 0f, Size.X, Size.Y));
    }

    private float _hudScale = 1f;
    private bool _hovered;
    private bool _hasMousePos;
    private Vector2 _mouseLocalPos;
    private Rect2 _cycleChipRect;
    private Rect2 _maximizeChipRect;
    private bool _showCycleButton;
    private bool _isMaximized;
    private RadiantCanvasViewState _viewState = new();

    public EditorOrthoCanvas() : this(RadiantPaneAxis.TopXY, new EditorRadiantInteraction(), new RadiantDocumentRenderCache())
    {
    }

    public EditorOrthoCanvas(
        RadiantPaneAxis axis,
        EditorRadiantInteraction interaction,
        RadiantDocumentRenderCache renderCache)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        ArgumentNullException.ThrowIfNull(renderCache);

        Viewport = new OrthoPaneViewport(axis);
        Interaction = interaction;
        RenderCache = renderCache;

        Name = $"OrthoPane_{RadiantPaneAxisInfo.ShortTitle(axis)}";
        ClipContents = true;
        FocusMode = FocusModeEnum.Click;
        MouseFilter = MouseFilterEnum.Stop;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        SizeFlagsVertical = SizeFlags.ExpandFill;
        CustomMinimumSize = new Vector2(140f, 110f);
        _pillBox.SetBorderWidthAll(1);

        MouseEntered += OnMouseEntered;
        MouseExited += OnMouseExited;
        Resized += QueueRedraw;
    }

    /// <summary>Orthographic projection and pan/zoom state for this pane.</summary>
    public OrthoPaneViewport Viewport { get; }

    /// <summary>Shared NetRadiant 2D mouse interaction engine.</summary>
    public EditorRadiantInteraction Interaction { get; }

    /// <summary>Shared cached brush windings, entity links, and jump-pad arcs.</summary>
    public RadiantDocumentRenderCache RenderCache { get; }

    /// <summary>Logical pane identifier derived from <see cref="OrthoPaneViewport.Axis"/>.</summary>
    public RadiantPaneId PaneId => RadiantPaneAxisInfo.ToPaneId(Viewport.Axis);

    /// <summary>Provider returning the active <see cref="EditorController"/>.</summary>
    public Func<EditorController?>? ControllerProvider { get; set; }

    /// <summary>Op commit callback routing through <c>NetGame.ApplyEditorInspectorOp</c>.</summary>
    public Func<IVmapOp, bool>? CommitOpSink { get; set; }

    /// <summary>Notifies sibling panes and workspace chrome to redraw after an edit or live drag update.</summary>
    public Action? AllPanesRedrawRequested { get; set; }

    /// <summary>Raised when the user double-clicks the pane header (or clicks its maximize toggle).</summary>
    public event Action<RadiantPaneId>? MaximizeToggleRequested;

    /// <summary>Raised when the user clicks the axis-cycle button in <see cref="RadiantLayoutPreset.SingleOrtho"/> mode.</summary>
    public event Action? CycleAxisRequested;

    /// <summary>Raised whenever hover preview, drag state, commit, or refusal updates the status line.</summary>
    public event Action<RadiantActionStatus>? StatusChanged;

    public float HeaderHeightPx => BaseHeaderHeight * _hudScale;
    public float TopRulerHeightPx => BaseTopRulerHeight * _hudScale;
    public float LeftRulerWidthPx => BaseLeftRulerWidth * _hudScale;

    /// <summary>Inner drawing rect excluding the pane title bar and coordinate rulers.</summary>
    public Rect2D CanvasRect
    {
        get
        {
            float left = LeftRulerWidthPx;
            float top = HeaderHeightPx + TopRulerHeightPx;
            return new Rect2D(
                left,
                top,
                MathF.Max(1f, Size.X - left),
                MathF.Max(1f, Size.Y - top));
        }
    }

    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;
        _hudScale = clamped;
        QueueRedraw();
    }

    public void SetHeaderFlags(bool showCycleButton, bool isMaximized)
    {
        if (_showCycleButton == showCycleButton && _isMaximized == isMaximized)
            return;
        _showCycleButton = showCycleButton;
        _isMaximized = isMaximized;
        QueueRedraw();
    }

    public void ApplyViewState(in RadiantCanvasViewState state)
    {
        _viewState = state;
        RefreshStaticLayerIfNeeded(out _);
        QueueRedraw();
    }

    public override void _ExitTree()
    {
        CancelDeferredStaticRetry();
        base._ExitTree();
    }

    private void CancelDeferredStaticRetry()
    {
        _deferredStaticRetry = false;
        if (_retryTree is not null)
        {
            if (GodotObject.IsInstanceValid(_retryTree))
                _retryTree.ProcessFrame -= OnDeferredStaticRetryFrame;
            _retryTree = null;
        }
    }

    private void ScheduleDeferredStaticRetry()
    {
        if (_deferredStaticRetry || !GodotObject.IsInstanceValid(this) || !IsInsideTree())
            return;
        SceneTree? tree = GetTree();
        if (tree is null)
            return;
        _deferredStaticRetry = true;
        _retryTree = tree;
        tree.ProcessFrame += OnDeferredStaticRetryFrame;
    }

    private void OnDeferredStaticRetryFrame()
    {
        CancelDeferredStaticRetry();
        if (GodotObject.IsInstanceValid(this) && IsInsideTree() && IsVisibleInTree())
            QueueRedraw();
    }

    private bool CanUseStaticCache(Rect2D canvas)
        => DisplayServer.GetName() != "headless"
           && IsInsideTree()
           && IsVisibleInTree()
           && canvas.Width >= 4f
           && canvas.Height >= 4f;

    private StaticCacheKey BuildStaticCacheKey(Rect2D canvas, EditorController? controller)
    {
        int w = Math.Max(2, (int)MathF.Ceiling(canvas.Width));
        int h = Math.Max(2, (int)MathF.Ceiling(canvas.Height));
        VmapDocument? doc = controller?.Document;
        int visVer = controller?.Visibility.Version ?? -1;
        int selHash = ComputeSelectionHash(controller?.Session?.Selection);
        return new StaticCacheKey(
            w,
            h,
            Viewport.Axis,
            Viewport.Center.X,
            Viewport.Center.Y,
            Viewport.UnitsPerPixel,
            Viewport.SlabMin,
            Viewport.SlabMax,
            doc,
            RenderCache.CommittedRevision,
            visVer,
            selHash,
            _viewState.VisualGridSize,
            _viewState.GridMajorInterval,
            _viewState.WireAlpha,
            _viewState.ShowEntityLinks,
            _viewState.ShowJumpPadArcs,
            _viewState.ColorblindAxes,
            _viewState.ShowPlainEntityLabels,
            EditorHudPalette.HighContrast,
            _hudScale);
    }

    private static int ComputeSelectionHash(IReadOnlyList<VmapSelection>? selection)
    {
        if (selection is null || selection.Count == 0)
            return 0;
        var hc = new HashCode();
        hc.Add(selection.Count);
        for (int i = 0; i < selection.Count; i++)
        {
            VmapSelection s = selection[i];
            hc.Add(s.Kind);
            hc.Add(s.BrushId);
            hc.Add(s.FaceIndex);
            hc.Add(s.PatchId);
            hc.Add(s.EntityId);
        }
        return hc.ToHashCode();
    }

    public override void _Ready()
    {
        base._Ready();
        EnsureStaticViewport();
    }

    private void EnsureStaticViewport()
    {
        if (DisplayServer.GetName() == "headless" || !IsInsideTree())
            return;
        if (_staticVp is not null && GodotObject.IsInstanceValid(_staticVp))
            return;
        _staticVp = new SubViewport
        {
            Name = "OrthoStaticLayerVp",
            Disable3D = true,
            TransparentBg = false,
            Snap2DTransformsToPixel = true,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled,
        };
        _staticCanvas = new StaticLayerCanvas(this);
        _staticVp.AddChild(_staticCanvas);
        AddChild(_staticVp);
        _hasStaticCacheKey = false;
    }

    private bool RefreshStaticLayerIfNeeded(out bool deferredPending)
    {
        deferredPending = false;
        Rect2D canvas = CanvasRect;
        if (!CanUseStaticCache(canvas))
            return false;

        if (_staticVp is null || !GodotObject.IsInstanceValid(_staticVp))
            return false;

        EditorController? controller = ControllerProvider?.Invoke();
        StaticCacheKey key = BuildStaticCacheKey(canvas, controller);
        if (_hasStaticCacheKey && key.Equals(_lastStaticCacheKey))
            return true;

        // On huge maps (e.g. catharsis with 75k+ brushes), stagger only the initial cold SubViewport build
        // (! _hasStaticCacheKey) to 1 ortho pane per frame so opening Radiant never stacks 3x75k wireframe
        // redraws into a single frame spike, while every subsequent pan/zoom/edit updates coherently in-frame
        // with zero misaligned overlays and zero possibility of pane starvation.
        bool isActivelyDraggingHere = Interaction.DragMode != RadiantDragMode.None
            && Interaction.ActiveDragAxis == Viewport.Axis;
        if (!_hasStaticCacheKey && RenderCache.Brushes.Count >= LargeStaticStaggerBrushThreshold && !isActivelyDraggingHere)
        {
            ulong frame = Godot.Engine.GetProcessFrames();
            if (s_lastLargeStaticBuildFrame == frame)
            {
                deferredPending = true;
                ScheduleDeferredStaticRetry();
                return false;
            }
            s_lastLargeStaticBuildFrame = frame;
        }

        _lastStaticCacheKey = key;
        _hasStaticCacheKey = true;
        _staticCacheRevision++;

        var sz = new Vector2I(key.Width, key.Height);
        if (_staticVp.Size != sz)
            _staticVp.Size = sz;
        if (_staticCanvas is not null)
        {
            var fsz = new Vector2(key.Width, key.Height);
            if (_staticCanvas.Size != fsz)
                _staticCanvas.Size = fsz;
            _staticCanvas.QueueRedraw();
        }
        _staticVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
        return true;
    }

    public void SetInteractive(bool interactive)
    {
        MouseFilter = interactive ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
        if (!interactive)
            MouseDefaultCursorShape = CursorShape.Arrow;
    }

    // =========================================================================
    //  Input handling (R3)
    // =========================================================================

    public override void _GuiInput(InputEvent @event)
    {
        if (ControllerProvider?.Invoke() is not { Session: { } session } controller)
            return;

        Rect2D canvas = CanvasRect;

        if (@event is InputEventMouseButton mb)
        {
            _hasMousePos = true;
            _mouseLocalPos = mb.Position;

            // Header bar interaction: double-click maximizes/restores; [Cycle] cycles axis in SingleOrtho mode.
            if (mb.Position.Y < HeaderHeightPx)
            {
                if (mb.ButtonIndex == MouseButton.Left && mb.Pressed)
                {
                    if (_showCycleButton && _cycleChipRect.HasPoint(mb.Position))
                    {
                        CycleAxisRequested?.Invoke();
                        AcceptEvent();
                        return;
                    }
                    if (_maximizeChipRect.HasPoint(mb.Position) || mb.DoubleClick)
                    {
                        MaximizeToggleRequested?.Invoke(PaneId);
                        AcceptEvent();
                        return;
                    }
                }
                AcceptEvent();
                return;
            }

            // Mouse wheel: zoom toward pointer.
            if (mb.ButtonIndex == MouseButton.WheelUp && mb.Pressed)
            {
                RadiantInteractionResult zoomIn = Interaction.OnMouseWheel(Viewport, canvas, ToNum(mb.Position), +1);
                ApplyInteractionFeedback(zoomIn, redrawAll: false);
                AcceptEvent();
                return;
            }
            if (mb.ButtonIndex == MouseButton.WheelDown && mb.Pressed)
            {
                RadiantInteractionResult zoomOut = Interaction.OnMouseWheel(Viewport, canvas, ToNum(mb.Position), -1);
                ApplyInteractionFeedback(zoomOut, redrawAll: false);
                AcceptEvent();
                return;
            }

            if (!TryMapButton(mb.ButtonIndex, out RadiantMouseButton btn))
                return;

            var mods = new RadiantModifiers(mb.ShiftPressed, mb.CtrlPressed, mb.AltPressed);
            RadiantInteractionResult result = mb.Pressed
                ? Interaction.OnMouseDown(session, Viewport, canvas, ToNum(mb.Position), btn, mods, controller.Visibility, controller.Defs)
                : Interaction.OnMouseUp(session, Viewport, canvas, ToNum(mb.Position), btn, mods, controller.Visibility, controller.Defs, CommitOpSink);

            if (result.SelectionChanged)
                controller.NotifySelectionChangedExternal();

            bool redrawAll = result.CommittedOp is not null
                || result.SelectionChanged
                || Interaction.DragPreview.Active
                || Interaction.ClipPoints.Count > 0;
            ApplyInteractionFeedback(result, redrawAll);

            if (result.Handled)
                AcceptEvent();
            return;
        }

        if (@event is InputEventMouseMotion mm)
        {
            _hasMousePos = true;
            _mouseLocalPos = mm.Position;

            if (mm.Position.Y < HeaderHeightPx && Interaction.DragMode == RadiantDragMode.None)
            {
                MouseDefaultCursorShape = (_showCycleButton && _cycleChipRect.HasPoint(mm.Position))
                    || _maximizeChipRect.HasPoint(mm.Position)
                    ? CursorShape.PointingHand
                    : CursorShape.Arrow;
                QueueRedraw();
                return;
            }

            var mods = new RadiantModifiers(mm.ShiftPressed, mm.CtrlPressed, mm.AltPressed);
            RadiantInteractionResult result = Interaction.OnMouseMove(
                session, Viewport, canvas, ToNum(mm.Position), ToNum(mm.Relative), mods, controller.Visibility, controller.Defs);

            bool redrawAll = Interaction.DragPreview.Active;
            ApplyInteractionFeedback(result, redrawAll);

            // Always update ruler cursor tick smoothly while hovering.
            QueueRedraw();

            if (result.Handled)
                AcceptEvent();
        }
    }

    private void ApplyInteractionFeedback(RadiantInteractionResult result, bool redrawAll)
    {
        MouseDefaultCursorShape = MapCursor(result.Status.Cursor);
        StatusChanged?.Invoke(result.Status);

        if (redrawAll)
            AllPanesRedrawRequested?.Invoke();
        else if (result.NeedsRedraw)
            QueueRedraw();
    }

    // =========================================================================
    //  Custom 2D Rendering (R2)
    // =========================================================================

    public override void _Draw()
    {
        if (Size.X < 8f || Size.Y < 8f)
            return;

        Font? bodyFont = EditorHudStyle.BodyFont;
        Font? boldFont = EditorHudStyle.BoldFont ?? bodyFont;
        Rect2D canvas = CanvasRect;
        EditorController? controller = ControllerProvider?.Invoke();

        // 1-3) Static backdrop, grid, brush/patch wireframe, entity links, jump-pad arcs & point entities:
        //      cached in a per-pane SubViewport (UpdateMode.Once) so steady/hover/camera-fly frames submit
        //      1 single textured quad instead of re-emitting 75,000 brushes every frame!
        if (RefreshStaticLayerIfNeeded(out bool deferredPending) && _staticVp is not null && GodotObject.IsInstanceValid(_staticVp))
        {
            DrawTextureRect(_staticVp.GetTexture(), new Rect2(canvas.X, canvas.Y, canvas.Width, canvas.Height), tile: false);
        }
        else if (deferredPending)
        {
            Color bg = EditorHudPalette.HighContrast ? BgHighContrast : BgDefault;
            DrawRect(new Rect2(Vector2.Zero, Size), bg, filled: true);
            DrawGrid(this, canvas);
        }
        else
        {
            Color bg = EditorHudPalette.HighContrast ? BgHighContrast : BgDefault;
            DrawRect(new Rect2(Vector2.Zero, Size), bg, filled: true);
            DrawStaticLayer(this, canvas);
        }

        // Dynamic overlays (camera frustum marker, live selection box/handles, drag ghost, clip line).
        // Skip overlays on a single cold-open deferred frame so overlays never draw against empty space.
        if (!deferredPending)
        {
            if (controller is { Document: not null, Session: { } session })
            {
                DrawCameraMarker(canvas);
                DrawSelectionOverlay(session, controller.Defs, canvas, boldFont);
                DrawDragGhostAndClip(canvas, boldFont);
            }
            else
            {
                DrawCameraMarker(canvas);
            }
        }

        // 4) Coordinate rulers along top & left edges (monospace 9.5px matching 04-radiant.html)
        DrawRulers(canvas, EditorHudStyle.MonoFont ?? bodyFont);

        // 5) Pane title bar
        DrawHeaderBar(boldFont, bodyFont);

        // 6) Crisp outer border (2px orange outline on active pane matching .pane.act)
        bool activeBorder = _hovered || Interaction.ActiveDragAxis == Viewport.Axis;
        Color borderColor = activeBorder ? EditorHudPalette.Accent : EditorHudPalette.Border;
        DrawRect(new Rect2(0.5f, 0.5f, Size.X - 1f, Size.Y - 1f), borderColor, filled: false, width: activeBorder ? 2f : 1f);
    }

    private void DrawStaticLayer(CanvasItem target, Rect2D canvas)
    {
        if (canvas.Width < 2f || canvas.Height < 2f)
            return;
        Font? bodyFont = EditorHudStyle.BodyFont;
        Color bg = EditorHudPalette.HighContrast ? BgHighContrast : BgDefault;
        target.DrawRect(new Rect2(canvas.X, canvas.Y, canvas.Width, canvas.Height), bg, filled: true);
        DrawGrid(target, canvas);
        EditorController? controller = ControllerProvider?.Invoke();
        if (controller is { Document: { } doc, Session: { } session })
        {
            BuildSelectionSets(session);
            DrawWorldGeometry(target, doc, controller.Visibility, canvas);
            DrawEntityLinksAndArcs(target, doc, canvas, bodyFont);
            DrawEntities(target, doc, controller.Visibility, controller.Defs, canvas, bodyFont);
        }
    }

    /// <summary>
    /// Pooled SOH-only chunked vertex buffer (<c>8192</c> <see cref="Vector2"/> = 64 KB per chunk, strictly below
    /// the 85 KB LOH threshold) backed by a dedicated bounded pool so drawing 75,000+ brushes across 3
    /// orthographic panes avoids both 32 MB LOH arrays and <see cref="System.Buffers.ArrayPool{T}.Shared"/>'s
    /// 8-array-per-core eviction churn while preserving 100% exact per-bucket Z-order and segment order.
    /// </summary>
    private sealed class ChunkedSegBuffer
    {
        private const int ChunkVerts = 8192; // 8192 * 8 bytes = 65,536 bytes (SOH, even count of pairs)
        private const int MaxPooledChunks = 256; // up to 16 MB peak during 75k-brush Radiant redraws, cleared on exit
        private static readonly object s_segPoolGate = new();
        private static readonly Stack<Vector2[]> s_segPool = new(32);

        private readonly List<Vector2[]> _chunks = new(8);
        private Vector2[]? _cur;
        private int _curCount;

        private static Vector2[] RentSegChunk()
        {
            lock (s_segPoolGate)
            {
                if (s_segPool.Count > 0)
                    return s_segPool.Pop();
            }
            return new Vector2[ChunkVerts];
        }

        private static void ReturnSegChunk(Vector2[] chunk)
        {
            if (chunk.Length != ChunkVerts)
                return;
            lock (s_segPoolGate)
            {
                if (s_segPool.Count < MaxPooledChunks)
                    s_segPool.Push(chunk);
            }
        }

        public static void ClearPool()
        {
            lock (s_segPoolGate)
                s_segPool.Clear();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddPair(Vector2 a, Vector2 b)
        {
            if (_cur is null || _curCount + 2 > ChunkVerts)
            {
                _cur = RentSegChunk();
                _chunks.Add(_cur);
                _curCount = 0;
            }
            _cur[_curCount++] = a;
            _cur[_curCount++] = b;
        }

        public void Flush(CanvasItem target, Color color, float width)
        {
            int n = _chunks.Count;
            if (n == 0)
                return;
            for (int i = 0; i < n; i++)
            {
                int count = (i == n - 1) ? _curCount : ChunkVerts;
                if (count >= 2)
                    target.DrawMultiline(_chunks[i].AsSpan(0, count), color, width);
            }
        }

        public void ClearAndReturn()
        {
            for (int i = 0; i < _chunks.Count; i++)
                ReturnSegChunk(_chunks[i]);
            _chunks.Clear();
            _cur = null;
            _curCount = 0;
        }
    }

    internal static void ClearStaticSegmentPool() => ChunkedSegBuffer.ClearPool();

    private readonly List<Vector2> _gridMinorSegs = new(256);
    private readonly List<Vector2> _gridMajorSegs = new(64);
    private readonly ChunkedSegBuffer _segStructural = new();
    private readonly ChunkedSegBuffer _segDetail = new();
    private readonly ChunkedSegBuffer _segEntity = new();
    private readonly ChunkedSegBuffer _segTrigger = new();
    private readonly ChunkedSegBuffer _segTool = new();
    private readonly ChunkedSegBuffer _segSelected = new();
    private readonly ChunkedSegBuffer _segPatch = new();
    private readonly ChunkedSegBuffer _segPatchSelected = new();

    private static void FlushMultiline(CanvasItem target, List<Vector2> segs, Color color, float width)
    {
        if (segs.Count >= 2)
            target.DrawMultiline(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(segs), color, width);
    }

    private void DrawGrid(CanvasItem target, Rect2D canvas)
    {
        (NVec2 minUV, NVec2 maxUV) = Viewport.GetVisibleWorldBounds(canvas);
        (float minorStep, float majorStep) = Viewport.ComputeAdaptiveGridStep(
            _viewState.VisualGridSize, _viewState.GridMajorInterval, minMinorPixels: 12f * _hudScale);

        float x0 = canvas.X, x1 = canvas.Right;
        float y0 = canvas.Y, y1 = canvas.Bottom;

        _gridMinorSegs.Clear();
        _gridMajorSegs.Clear();

        // Vertical lines (constant U)
        float firstU = MathF.Floor(minUV.X / minorStep) * minorStep;
        int safetyU = 0;
        for (float u = firstU; u <= maxUV.X + minorStep * 0.5f && safetyU < 512; u += minorStep, safetyU++)
        {
            float sx = Viewport.World2DToScreen(new NVec2(u, 0f), canvas).X;
            if (sx < x0 || sx > x1)
                continue;
            List<Vector2> bucket = IsMultiple(u, majorStep) ? _gridMajorSegs : _gridMinorSegs;
            bucket.Add(new Vector2(sx, y0));
            bucket.Add(new Vector2(sx, y1));
        }

        // Horizontal lines (constant V)
        float firstV = MathF.Floor(minUV.Y / minorStep) * minorStep;
        int safetyV = 0;
        for (float v = firstV; v <= maxUV.Y + minorStep * 0.5f && safetyV < 512; v += minorStep, safetyV++)
        {
            float sy = Viewport.World2DToScreen(new NVec2(0f, v), canvas).Y;
            if (sy < y0 || sy > y1)
                continue;
            List<Vector2> bucket = IsMultiple(v, majorStep) ? _gridMajorSegs : _gridMinorSegs;
            bucket.Add(new Vector2(x0, sy));
            bucket.Add(new Vector2(x1, sy));
        }

        FlushMultiline(target, _gridMinorSegs, GridMinorColor, 1.0f);
        FlushMultiline(target, _gridMajorSegs, GridMajorColor, 1.2f);

        // World origin axes tinted with X/Y/Z axis palette
        (Color colX, Color colY, Color colZ) = EditorHudPalette.AxisColors(_viewState.ColorblindAxes);
        Color hAxisColor = Viewport.Axis == RadiantPaneAxis.SideYZ ? colY : colX;
        Color vAxisColor = Viewport.Axis == RadiantPaneAxis.TopXY ? colY : colZ;

        Vector2 origin = ToGodot(Viewport.World2DToScreen(NVec2.Zero, canvas));
        if (origin.Y >= y0 && origin.Y <= y1)
            target.DrawLine(new Vector2(x0, origin.Y), new Vector2(x1, origin.Y), EditorHudPalette.WithAlpha(hAxisColor, 0.50f), 1.5f);
        if (origin.X >= x0 && origin.X <= x1)
            target.DrawLine(new Vector2(origin.X, y0), new Vector2(origin.X, y1), EditorHudPalette.WithAlpha(vAxisColor, 0.50f), 1.5f);
    }

    private void DrawWorldGeometry(CanvasItem target, VmapDocument doc, VmapVisibility visibility, Rect2D canvas)
    {
        (NVec2 minUV, NVec2 maxUV) = Viewport.GetVisibleWorldBounds(canvas);
        float alphaScale = Math.Clamp(_viewState.WireAlpha, 0.15f, 1f);
        Color selFill = EditorHudPalette.WithAlpha(EditorHudPalette.Accent, 0.18f);
        Color selLine = EditorHudPalette.Accent;

        _seenEdges.Clear();

        float clipL = canvas.X - 2f, clipR = canvas.Right + 2f;
        float clipT = canvas.Y - 2f, clipB = canvas.Bottom + 2f;

        RadiantPaneAxis axis = Viewport.Axis;
        NVec2 vpCenter = Viewport.Center;
        float upp = Viewport.UnitsPerPixel;
        float invUpp = 1f / upp;
        NVec2 rectCenter = canvas.Center;
        float rcX = rectCenter.X, rcY = rectCenter.Y;
        float vcX = vpCenter.X, vcY = vpCenter.Y;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        Vector2 FastProject(NVec3 p)
        {
            float u, v;
            if (axis == RadiantPaneAxis.TopXY) { u = p.X; v = p.Y; }
            else if (axis == RadiantPaneAxis.FrontXZ) { u = p.X; v = p.Z; }
            else { u = p.Y; v = p.Z; }
            return new Vector2(rcX + (u - vcX) * invUpp, rcY - (v - vcY) * invUpp);
        }

        static bool ClipEdgeParam(float p, float q, ref float t0, ref float t1)
        {
            if (p == 0f)
                return q >= 0f;
            float r = q / p;
            if (p < 0f)
            {
                if (r > t1) return false;
                if (r > t0) t0 = r;
            }
            else
            {
                if (r < t0) return false;
                if (r < t1) t1 = r;
            }
            return true;
        }

        void TryEmitEdge(ChunkedSegBuffer bucket, byte bucketId, Vector2 a, Vector2 b, bool dedup, bool skipTiny = true)
        {
            float dx = b.X - a.X;
            float dy = b.Y - a.Y;
            if (skipTiny && dx * dx + dy * dy < 0.25f)
                return;
            // Exact Liang-Barsky clip to the pane viewport BEFORE deduplicating so long segments extending
            // outside the screen never alias after coordinate quantization.
            float t0 = 0f, t1 = 1f;
            if (!ClipEdgeParam(-dx, a.X - clipL, ref t0, ref t1)
                || !ClipEdgeParam(dx, clipR - a.X, ref t0, ref t1)
                || !ClipEdgeParam(-dy, a.Y - clipT, ref t0, ref t1)
                || !ClipEdgeParam(dy, clipB - a.Y, ref t0, ref t1))
                return;
            Vector2 ca = t0 > 0f ? new Vector2(a.X + dx * t0, a.Y + dy * t0) : a;
            Vector2 cb = t1 < 1f ? new Vector2(a.X + dx * t1, a.Y + dy * t1) : b;
            if (skipTiny && (cb - ca).LengthSquared() < 0.25f)
                return;
            if (dedup)
            {
                // Clipped coordinates lie strictly in [clipL, clipR] x [clipT, clipB]; quantize at 0.5 px
                // (14 bits covers up to 8191 px per axis with zero clamping collisions).
                int ax = Math.Clamp((int)MathF.Round((ca.X - clipL) * 2f), 0, 16383);
                int ay = Math.Clamp((int)MathF.Round((ca.Y - clipT) * 2f), 0, 16383);
                int bx = Math.Clamp((int)MathF.Round((cb.X - clipL) * 2f), 0, 16383);
                int by = Math.Clamp((int)MathF.Round((cb.Y - clipT) * 2f), 0, 16383);
                if (ax == bx && ay == by)
                    return;
                if (ax > bx || (ax == bx && ay > by))
                    (ax, ay, bx, by) = (bx, by, ax, ay);
                ulong key = ((ulong)(uint)ax)
                    | (((ulong)(uint)ay) << 14)
                    | (((ulong)(uint)bx) << 28)
                    | (((ulong)(uint)by) << 42)
                    | ((ulong)bucketId << 56);
                if (!_seenEdges.Add(key))
                    return;
            }
            bucket.AddPair(ca, cb);
        }

        Color colStructural = EditorHudPalette.WithAlpha(StructuralBrushColor, StructuralBrushColor.A * alphaScale);
        Color colDetail = EditorHudPalette.WithAlpha(DetailBrushColor, DetailBrushColor.A * alphaScale);
        Color colEntity = EditorHudPalette.WithAlpha(EntityBrushColor, EntityBrushColor.A * alphaScale);
        Color colTrigger = EditorHudPalette.WithAlpha(TriggerBrushColor, TriggerBrushColor.A * alphaScale);
        Color colTool = EditorHudPalette.WithAlpha(ToolBrushColor, ToolBrushColor.A * alphaScale);

        try
        {
            float subPixelWorldLimit = 0.35f * upp;
            List<RadiantDocumentRenderCache.CachedBrush> cachedBrushes = RenderCache.Brushes;
            for (int i = 0; i < cachedBrushes.Count; i++)
            {
                RadiantDocumentRenderCache.CachedBrush cb = cachedBrushes[i];
                if (!visibility.IsBrushVisible(cb.Brush))
                    continue;

                float dLo = RadiantPaneAxisInfo.Depth(axis, cb.Mins);
                float dHi = RadiantPaneAxisInfo.Depth(axis, cb.Maxs);
                if (!Viewport.IsDepthInSlab(MathF.Min(dLo, dHi), MathF.Max(dLo, dHi)))
                    continue;

                NVec2 bLo = RadiantPaneAxisInfo.Project2D(axis, cb.Mins);
                NVec2 bHi = RadiantPaneAxisInfo.Project2D(axis, cb.Maxs);
                if (bHi.X < minUV.X || bLo.X > maxUV.X || bHi.Y < minUV.Y || bLo.Y > maxUV.Y)
                    continue;

                bool isSel = _selBrushSet.Contains(cb.Brush.Id);
                if (isSel)
                {
                    Rect2D r = EditorRadiantInteraction.ProjectBoundsToScreenRect(Viewport, canvas, cb.Mins, cb.Maxs);
                    target.DrawRect(new Rect2(r.X, r.Y, r.Width, r.Height), selFill, filled: true);
                }
                else if ((bHi.X - bLo.X) < subPixelWorldLimit && (bHi.Y - bLo.Y) < subPixelWorldLimit)
                {
                    // Diagonal < 0.35 * sqrt(2) = 0.495 px -> every edge has len^2 < 0.25 and TryEmitEdge drops it.
                    continue;
                }

                byte bucketId;
                ChunkedSegBuffer bucket;
                float bucketAlpha;
                if (isSel) { bucket = _segSelected; bucketId = 5; bucketAlpha = 0f; }
                else if (cb.IsTrigger) { bucket = _segTrigger; bucketId = 3; bucketAlpha = colTrigger.A; }
                else if (cb.Brush.IsToolBrush) { bucket = _segTool; bucketId = 4; bucketAlpha = colTool.A; }
                else if (cb.Brush.IsDetail) { bucket = _segDetail; bucketId = 1; bucketAlpha = colDetail.A; }
                else if (cb.IsEntityBrush) { bucket = _segEntity; bucketId = 2; bucketAlpha = colEntity.A; }
                else { bucket = _segStructural; bucketId = 0; bucketAlpha = colStructural.A; }

                // Preserve multiplicity for semi-transparent wireframes so overlapping alpha strokes composite
                // identically to original rendering; only deduplicate fully opaque strokes.
                bool allowDedup = !isSel && bucketAlpha >= 0.999f;
                NVec3[] pairs = cb.EdgePairs;
                for (int e = 0; e + 1 < pairs.Length; e += 2)
                {
                    Vector2 a = FastProject(pairs[e]);
                    Vector2 b = FastProject(pairs[e + 1]);
                    TryEmitEdge(bucket, bucketId, a, b, dedup: allowDedup);
                }
            }

            _segStructural.Flush(target, colStructural, 1.0f);
            _segDetail.Flush(target, colDetail, 1.0f);
            _segEntity.Flush(target, colEntity, 1.0f);
            _segTrigger.Flush(target, colTrigger, 1.0f);
            _segTool.Flush(target, colTool, 1.0f);
            _segSelected.Flush(target, selLine, 2.0f);

            // Bezier patches (control grid wireframe)
            Color colPatch = EditorHudPalette.WithAlpha(PatchWireColor, PatchWireColor.A * alphaScale);
            List<RadiantDocumentRenderCache.CachedPatch> cachedPatches = RenderCache.Patches;
            for (int i = 0; i < cachedPatches.Count; i++)
            {
                RadiantDocumentRenderCache.CachedPatch cp = cachedPatches[i];
                if (!visibility.IsPatchVisible(cp.Patch))
                    continue;

                float dLo = RadiantPaneAxisInfo.Depth(axis, cp.Mins);
                float dHi = RadiantPaneAxisInfo.Depth(axis, cp.Maxs);
                if (!Viewport.IsDepthInSlab(MathF.Min(dLo, dHi), MathF.Max(dLo, dHi)))
                    continue;

                NVec2 bLo = RadiantPaneAxisInfo.Project2D(axis, cp.Mins);
                NVec2 bHi = RadiantPaneAxisInfo.Project2D(axis, cp.Maxs);
                if (bHi.X < minUV.X || bLo.X > maxUV.X || bHi.Y < minUV.Y || bLo.Y > maxUV.Y)
                    continue;

                bool isSel = _selPatchSet.Contains(cp.Patch.Id);
                ChunkedSegBuffer bucket = isSel ? _segPatchSelected : _segPatch;
                bool allowPatchDedup = !isSel && colPatch.A >= 0.999f;

                VmapPatch patch = cp.Patch;
                int w = patch.Width;
                int h = patch.Height;
                if (w <= 0 || h <= 0 || patch.Controls.Count < w * h)
                    continue;

                for (int r = 0; r < h; r++)
                {
                    for (int c = 0; c < w; c++)
                    {
                        Vector2 p0 = FastProject(patch.Controls[r * w + c]);
                        if (c + 1 < w)
                            TryEmitEdge(bucket, 6, p0, FastProject(patch.Controls[r * w + c + 1]), dedup: allowPatchDedup, skipTiny: false);
                        if (r + 1 < h)
                            TryEmitEdge(bucket, 6, p0, FastProject(patch.Controls[(r + 1) * w + c]), dedup: allowPatchDedup, skipTiny: false);
                    }
                }
            }

            _segPatch.Flush(target, colPatch, 1.0f);
            _segPatchSelected.Flush(target, selLine, 2.0f);
        }
        finally
        {
            _segStructural.ClearAndReturn();
            _segDetail.ClearAndReturn();
            _segEntity.ClearAndReturn();
            _segTrigger.ClearAndReturn();
            _segTool.ClearAndReturn();
            _segSelected.ClearAndReturn();
            _segPatch.ClearAndReturn();
            _segPatchSelected.ClearAndReturn();
        }

        _ = doc;
    }

    private void DrawEntityLinksAndArcs(CanvasItem target, VmapDocument doc, Rect2D canvas, Font? bodyFont)
    {
        if (_viewState.ShowEntityLinks)
        {
            for (int i = 0; i < RenderCache.Links.Count; i++)
            {
                VmapEntityLink link = RenderCache.Links[i];
                if (_viewState.ShowJumpPadArcs && link.LinkKind == EntityLinkKind.JumpPad)
                    continue;

                Vector2 a = ToGodot(Viewport.WorldToScreen(link.SourcePos, canvas));
                Vector2 b = ToGodot(Viewport.WorldToScreen(link.TargetPos, canvas));
                if (!SegmentNearRect(a, b, canvas))
                    continue;

                Color color = link.LinkKind switch
                {
                    EntityLinkKind.Trigger => LinkTriggerColor,
                    EntityLinkKind.Teleporter => LinkTeleporterColor,
                    EntityLinkKind.JumpPad => LinkJumpPadColor,
                    _ => LinkGenericColor,
                };

                DrawArrow2D(target, a, b, color, 1.4f, headPx: 8f * _hudScale);
            }
        }

        if (_viewState.ShowJumpPadArcs)
        {
            int labelSize = EditorHudStyle.Px(10f, _hudScale);
            for (int i = 0; i < RenderCache.JumpPadArcs.Count; i++)
            {
                JumpPadArc arc = RenderCache.JumpPadArcs[i];
                if (arc.Points.Length < 2)
                    continue;

                bool blocked = arc.HitsCeiling || arc.MissesTarget;
                Color arcColor = blocked ? ArcBlockedColor : ArcClearColor;

                for (int p = 0; p + 1 < arc.Points.Length; p++)
                {
                    Vector2 pa = ToGodot(Viewport.WorldToScreen(arc.Points[p], canvas));
                    Vector2 pb = ToGodot(Viewport.WorldToScreen(arc.Points[p + 1], canvas));
                    if (!SegmentNearRect(pa, pb, canvas))
                        continue;

                    if (blocked || (p & 1) == 0)
                        target.DrawDashedLine(pa, pb, arcColor, 1.8f, dash: 6f * _hudScale, aligned: false);
                    else
                        target.DrawLine(pa, pb, arcColor, 1.8f, antialiased: true);
                }

                Vector2 land = ToGodot(Viewport.WorldToScreen(arc.LandingPos, canvas));
                if (canvas.Contains(ToNum(land)))
                    target.DrawArc(land, 6f * _hudScale, 0f, Mathf.Tau, 16, arcColor, 1.5f, antialiased: true);

                Vector2 apex = ToGodot(Viewport.WorldToScreen(arc.Apex, canvas));
                if (bodyFont is not null && arc.FlightTimeSeconds > 0.01f && canvas.Contains(ToNum(apex)))
                {
                    string flightText = string.Create(CultureInfo.InvariantCulture, $"{arc.FlightTimeSeconds:0.0}s");
                    target.DrawString(bodyFont, apex + new Vector2(5f, -4f), flightText, HorizontalAlignment.Left, -1f, labelSize, arcColor);
                }
            }
        }

        _ = doc;
    }

    private static readonly EntityClassDef s_defaultEntityDef = new();

    private void DrawEntities(CanvasItem target, VmapDocument doc, VmapVisibility visibility, EntityDefs? defs, Rect2D canvas, Font? bodyFont)
    {
        (NVec2 minUV, NVec2 maxUV) = Viewport.GetVisibleWorldBounds(canvas);
        float diamondR = 5.5f * _hudScale;
        int fontSize = EditorHudStyle.Px(10f, _hudScale);
        bool drawLabels = bodyFont is not null && Viewport.UnitsPerPixel <= 4.5f;

        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity e = doc.Entities[i];
            if (e.IsBrushEntity || string.Equals(e.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!visibility.IsEntityVisible(e))
                continue;

            NVec3 origin = e.Origin();
            float depth = RadiantPaneAxisInfo.Depth(Viewport.Axis, origin);
            if (!Viewport.IsDepthInSlab(depth, depth))
                continue;

            NVec2 uv = RadiantPaneAxisInfo.Project2D(Viewport.Axis, origin);
            if (uv.X < minUV.X - 64f || uv.X > maxUV.X + 64f || uv.Y < minUV.Y - 64f || uv.Y > maxUV.Y + 64f)
                continue;

            EntityClassDef def = defs?.GetOrPlaceholder(e.ClassName) ?? s_defaultEntityDef;
            bool isSel = _selEntitySet.Contains(e.Id);
            Color baseColor = isSel
                ? EditorHudPalette.Accent
                : new Color(
                    Math.Clamp(def.Color.X, 0.25f, 1f),
                    Math.Clamp(def.Color.Y, 0.25f, 1f),
                    Math.Clamp(def.Color.Z, 0.25f, 1f),
                    0.95f);

            // Draw entity bounding box when zoomed in enough that the box is larger than the diamond icon.
            Rect2D boxRect = EditorRadiantInteraction.ProjectBoundsToScreenRect(
                Viewport, canvas, origin + def.DrawMins, origin + def.DrawMaxs);
            if (boxRect.Width >= 10f || boxRect.Height >= 10f)
            {
                target.DrawRect(
                    new Rect2(boxRect.X, boxRect.Y, boxRect.Width, boxRect.Height),
                    EditorHudPalette.WithAlpha(baseColor, isSel ? 0.24f : 0.12f),
                    filled: true);
                target.DrawRect(
                    new Rect2(boxRect.X, boxRect.Y, boxRect.Width, boxRect.Height),
                    baseColor,
                    filled: false,
                    width: isSel ? 2f : 1.1f);
            }

            Vector2 center = ToGodot(Viewport.WorldToScreen(origin, canvas));
            DrawDiamond(target, center, isSel ? diamondR * 1.25f : diamondR, baseColor, filled: true);
            DrawDiamond(target, center, isSel ? diamondR * 1.25f : diamondR, EditorHudPalette.KeyLip, filled: false);

            if (drawLabels || isSel)
            {
                string shortLabel = ShortEntityLabel(e.ClassName);
                target.DrawString(
                    bodyFont!,
                    center + new Vector2(diamondR + 4f, fontSize * 0.35f),
                    shortLabel,
                    HorizontalAlignment.Left,
                    -1f,
                    fontSize,
                    isSel ? EditorHudPalette.Bright : EditorHudPalette.WithAlpha(baseColor, 0.90f));
            }
        }
    }

    private void DrawCameraMarker(Rect2D canvas)
    {
        if (!_viewState.HasCamera)
            return;

        Vector2 eye = ToGodot(Viewport.WorldToScreen(_viewState.CameraPosQuake, canvas));
        if (!canvas.Contains(ToNum(eye)))
            return;

        // Project camera forward vector into this pane's 2D screen direction.
        NVec2 fwd2 = RadiantPaneAxisInfo.Project2D(Viewport.Axis, _viewState.CameraForwardQuake);
        Vector2 dirScreen = new(fwd2.X, -fwd2.Y); // screen Y grows downward
        float dirLen = dirScreen.Length();

        Color camColor = EditorHudPalette.Info;
        Color coneFill = EditorHudPalette.WithAlpha(camColor, 0.14f);

        if (dirLen > 0.05f)
        {
            Vector2 dir = dirScreen / dirLen;
            Vector2 perp = new(-dir.Y, dir.X);
            float coneLen = 34f * _hudScale;
            float halfAngle = Mathf.DegToRad(Math.Clamp(_viewState.CameraFovDeg * 0.5f, 20f, 65f));
            float halfSpread = coneLen * MathF.Tan(halfAngle) * 0.65f;

            Vector2 leftTip = eye + dir * coneLen + perp * halfSpread;
            Vector2 rightTip = eye + dir * coneLen - perp * halfSpread;
            _conePts[0] = eye;
            _conePts[1] = leftTip;
            _conePts[2] = rightTip;
            DrawColoredPolygon(_conePts, coneFill);
            DrawLine(eye, leftTip, EditorHudPalette.WithAlpha(camColor, 0.78f), 1.4f, antialiased: true);
            DrawLine(eye, rightTip, EditorHudPalette.WithAlpha(camColor, 0.78f), 1.4f, antialiased: true);
            DrawArrow2D(this, eye, eye + dir * (coneLen * 0.85f), camColor, 1.8f, headPx: 7f * _hudScale);
        }
        else
        {
            // Camera looking directly into/out of this pane: draw target ring.
            DrawArc(eye, 10f * _hudScale, 0f, Mathf.Tau, 18, camColor, 1.6f, antialiased: true);
        }

        DrawCircle(eye, 4.5f * _hudScale, camColor);
        DrawArc(eye, 4.5f * _hudScale, 0f, Mathf.Tau, 12, EditorHudPalette.Bright, 1f, antialiased: true);
    }

    private void DrawSelectionOverlay(VmapEditSession session, EntityDefs? defs, Rect2D canvas, Font? boldFont)
    {
        if (session.Selection.Count == 0)
            return;

        List<int> brushIds = session.SelectedBrushIds();
        var patchIds = new List<int>();
        var entityIds = new List<int>();
        foreach (VmapSelection s in session.Selection)
        {
            if (s.Kind == VmapSelectionKind.Patch && s.PatchId != 0 && !patchIds.Contains(s.PatchId))
                patchIds.Add(s.PatchId);
            else if (s.Kind == VmapSelectionKind.Entity && s.EntityId != 0 && !entityIds.Contains(s.EntityId))
                entityIds.Add(s.EntityId);
        }

        if (!VmapEdit.TryGetSelectionBounds(session.Document, brushIds, patchIds, entityIds, defs, out NVec3 mins, out NVec3 maxs))
            return;

        Rect2D selRect = EditorRadiantInteraction.ProjectBoundsToScreenRect(Viewport, canvas, mins, maxs);
        var godotRect = new Rect2(selRect.X, selRect.Y, MathF.Max(1f, selRect.Width), MathF.Max(1f, selRect.Height));

        // Dashed amber bounding frame around whole selection
        DrawDashedRect(godotRect, EditorHudPalette.Accent, 1.6f, dashPx: 6f * _hudScale);

        // Rotate ring when Rotate mode is active
        if (Interaction.ActiveMode == ToolMode.Rotate)
        {
            float ringR = EditorRadiantInteraction.ComputeRotateRingRadiusPx(selRect);
            Vector2 center = ToGodot(selRect.Center);
            Color ringColor = Interaction.DragMode == RadiantDragMode.RotateHandle
                ? EditorHudPalette.Good
                : EditorHudPalette.WithAlpha(EditorHudPalette.Accent, 0.80f);
            DrawArc(center, ringR, 0f, Mathf.Tau, 40, ringColor, 1.6f, antialiased: true);
            DrawCircle(center + new Vector2(ringR, 0f), 4f * _hudScale, ringColor);
        }

        // 8 corner & edge stretch handles
        float handleHalf = 3.5f * _hudScale;
        RadiantStretchHandle hoveredHandle = _hovered ? Interaction.LastHover.StretchHandle : RadiantStretchHandle.None;
        RadiantStretchHandle activeHandle = Interaction.DragPreview.Active ? Interaction.DragPreview.ActiveHandle : RadiantStretchHandle.None;
        var handles = EditorRadiantInteraction.GetHandlePositions(selRect);
        for (int i = 0; i < handles.Length; i++)
        {
            RadiantStretchHandle h = handles[i].Handle;
            Vector2 p = ToGodot(handles[i].ScreenPos);
            bool emphasized = h == activeHandle || h == hoveredHandle;
            float r = emphasized ? handleHalf * 1.35f : handleHalf;
            var hr = new Rect2(p.X - r, p.Y - r, r * 2f, r * 2f);
            DrawRect(hr, emphasized ? EditorHudPalette.Bright : EditorHudPalette.Accent, filled: true);
            DrawRect(hr, EditorHudPalette.KeyLip, filled: false, width: 1f);
        }

        // Live W × D dimension badges on the selection edges (honoring cl_editor_size_labels & cl_editor_units)
        bool showSize = _viewState.SizeLabelMode == EditorSizeLabelMode.Always
            || (_viewState.SizeLabelMode == EditorSizeLabelMode.WhileDragging && Interaction.DragPreview.Active);
        if (showSize && boldFont is not null && !Interaction.DragPreview.Active)
            DrawBoundsDimensionLabels(selRect, mins, maxs, EditorHudPalette.Accent, boldFont);
    }

    private void DrawDragGhostAndClip(Rect2D canvas, Font? boldFont)
    {
        RadiantDragPreview ghost = Interaction.DragPreview;
        if (ghost.Active)
        {
            if (ghost.HasBounds)
            {
                // Faint starting outline for Move/Stretch/Scale
                if (ghost.Mode != RadiantDragMode.CreateBrush)
                {
                    Rect2D origR = EditorRadiantInteraction.ProjectBoundsToScreenRect(Viewport, canvas, ghost.OriginalMins, ghost.OriginalMaxs);
                    DrawDashedRect(
                        new Rect2(origR.X, origR.Y, origR.Width, origR.Height),
                        EditorHudPalette.WithAlpha(EditorHudPalette.DimText, 0.55f),
                        1.2f,
                        dashPx: 4f * _hudScale);
                }

                Rect2D ghostR = EditorRadiantInteraction.ProjectBoundsToScreenRect(Viewport, canvas, ghost.GhostMins, ghost.GhostMaxs);
                var gr = new Rect2(ghostR.X, ghostR.Y, MathF.Max(1f, ghostR.Width), MathF.Max(1f, ghostR.Height));
                Color ghostAccent = ghost.Mode == RadiantDragMode.CreateBrush ? EditorHudPalette.Accent : EditorHudPalette.Good;
                DrawRect(gr, EditorHudPalette.WithAlpha(ghostAccent, 0.22f), filled: true);
                DrawRect(gr, ghostAccent, filled: false, width: 2f);

                if (boldFont is not null)
                    DrawBoundsDimensionLabels(ghostR, ghost.GhostMins, ghost.GhostMaxs, ghostAccent, boldFont);
            }
            else if (ghost.Mode == RadiantDragMode.RotateHandle && boldFont is not null)
            {
                Vector2 pivot = ToGodot(Viewport.WorldToScreen(ghost.RotationPivot, canvas));
                float r = 42f * _hudScale;
                float rad = Mathf.DegToRad(ghost.RotationDegrees);
                DrawArc(pivot, r, 0f, Mathf.Tau, 32, EditorHudPalette.Good, 1.6f, antialiased: true);
                DrawLine(pivot, pivot + new Vector2(MathF.Cos(-rad), MathF.Sin(-rad)) * r, EditorHudPalette.Bright, 2f, antialiased: true);
                string deg = string.Create(CultureInfo.InvariantCulture, $"{ghost.RotationDegrees:0.#}°");
                DrawPill(pivot + new Vector2(0f, -r - 12f * _hudScale), deg, boldFont, EditorHudStyle.Px(11f, _hudScale), EditorHudPalette.Good);
            }
        }

        // Clip points & cutting line (shown in the pane where they were placed)
        IReadOnlyList<NVec3> clipPts = Interaction.ClipPoints;
        if (clipPts.Count > 0 && Interaction.ClipAxis == Viewport.Axis)
        {
            Vector2 p0 = ToGodot(Viewport.WorldToScreen(clipPts[0], canvas));
            if (clipPts.Count >= 2)
            {
                Vector2 p1 = ToGodot(Viewport.WorldToScreen(clipPts[1], canvas));
                Vector2 dir = p1 - p0;
                float len = dir.Length();
                if (len > 1f)
                {
                    Vector2 unit = dir / len;
                    float extend = MathF.Max(canvas.Width, canvas.Height) * 1.5f;
                    DrawDashedLine(p0 - unit * extend, p1 + unit * extend, ClipLineColor, 1.8f, dash: 8f * _hudScale, aligned: false);

                    // Draw kept-side normal indicator arrow at midpoint
                    if (Interaction.TryGetClipPlane(out VmapPlane plane))
                    {
                        NVec2 n2 = RadiantPaneAxisInfo.Project2D(Viewport.Axis, -plane.Normal);
                        Vector2 keepDir = new(n2.X, -n2.Y);
                        if (keepDir.LengthSquared() > 1e-4f)
                        {
                            keepDir = keepDir.Normalized();
                            Vector2 mid = (p0 + p1) * 0.5f;
                            DrawArrow2D(this, mid, mid + keepDir * (20f * _hudScale), EditorHudPalette.Good, 1.8f, 6f * _hudScale);
                        }
                    }
                }
            }

            int badgeFont = EditorHudStyle.Px(10f, _hudScale);
            for (int i = 0; i < clipPts.Count; i++)
            {
                Vector2 pt = ToGodot(Viewport.WorldToScreen(clipPts[i], canvas));
                DrawCircle(pt, 5.5f * _hudScale, ClipLineColor);
                DrawArc(pt, 5.5f * _hudScale, 0f, Mathf.Tau, 14, EditorHudPalette.KeyLip, 1.4f, antialiased: true);
                if (boldFont is not null)
                {
                    DrawString(
                        boldFont,
                        pt + new Vector2(8f * _hudScale, -4f * _hudScale),
                        (i + 1).ToString(CultureInfo.InvariantCulture),
                        HorizontalAlignment.Left,
                        -1f,
                        badgeFont,
                        ClipLineColor);
                }
            }
        }
    }

    private void DrawBoundsDimensionLabels(Rect2D boxRect, NVec3 mins, NVec3 maxs, Color accent, Font boldFont)
    {
        NVec2 lo = RadiantPaneAxisInfo.Project2D(Viewport.Axis, mins);
        NVec2 hi = RadiantPaneAxisInfo.Project2D(Viewport.Axis, maxs);
        float spanU = MathF.Abs(hi.X - lo.X);
        float spanV = MathF.Abs(hi.Y - lo.Y);
        int fontSize = EditorHudStyle.Px(10.5f, _hudScale);

        if (spanU >= 0.5f && boxRect.Width >= 24f)
        {
            string uText = EditorDragReadoutModel.FormatDimension(spanU, _viewState.UnitMode);
            Vector2 topMid = new(boxRect.Center.X, boxRect.Y - 12f * _hudScale);
            DrawPill(topMid, uText, boldFont, fontSize, accent);
        }

        if (spanV >= 0.5f && boxRect.Height >= 22f)
        {
            string vText = EditorDragReadoutModel.FormatDimension(spanV, _viewState.UnitMode);
            Vector2 rightMid = new(boxRect.Right + 24f * _hudScale, boxRect.Center.Y);
            DrawPill(rightMid, vText, boldFont, fontSize, accent);
        }
    }

    private void DrawRulers(Rect2D canvas, Font? bodyFont)
    {
        float headerH = HeaderHeightPx;
        float topRulerH = TopRulerHeightPx;
        float leftRulerW = LeftRulerWidthPx;

        // Opaque ruler backdrops
        DrawRect(new Rect2(0f, headerH, Size.X, topRulerH), RulerBg, filled: true);
        DrawRect(new Rect2(0f, headerH + topRulerH, leftRulerW, Size.Y - headerH - topRulerH), RulerBg, filled: true);

        // Corner axis legend cell
        DrawLine(new Vector2(0f, headerH + topRulerH), new Vector2(Size.X, headerH + topRulerH), EditorHudPalette.Border, 1f);
        DrawLine(new Vector2(leftRulerW, headerH), new Vector2(leftRulerW, Size.Y), EditorHudPalette.Border, 1f);

        int tickFontPx = EditorHudStyle.Px(9.5f, _hudScale);
        if (bodyFont is not null)
        {
            string corner = $"{RadiantPaneAxisInfo.HorizontalName(Viewport.Axis)}/{RadiantPaneAxisInfo.VerticalName(Viewport.Axis)}";
            DrawString(
                bodyFont,
                new Vector2(5f * _hudScale, headerH + topRulerH - 4f * _hudScale),
                corner,
                HorizontalAlignment.Left,
                leftRulerW - 6f,
                tickFontPx,
                EditorHudPalette.FaintText);
        }

        (NVec2 minUV, NVec2 maxUV) = Viewport.GetVisibleWorldBounds(canvas);
        (_, float majorStep) = Viewport.ComputeAdaptiveGridStep(
            _viewState.VisualGridSize, _viewState.GridMajorInterval, minMinorPixels: 12f * _hudScale);

        // Choose label step wide enough that ruler numbers never collide horizontally or vertically.
        float labelStep = majorStep;
        while (labelStep / Viewport.UnitsPerPixel < 56f * _hudScale && labelStep < 32768f)
            labelStep *= 2f;
        while (labelStep / Viewport.UnitsPerPixel > 180f * _hudScale && labelStep > 16f)
            labelStep *= 0.5f;

        // Top horizontal ruler ticks
        float firstU = MathF.Floor(minUV.X / labelStep) * labelStep;
        int guardU = 0;
        for (float u = firstU; u <= maxUV.X + labelStep * 0.5f && guardU < 128; u += labelStep, guardU++)
        {
            float sx = Viewport.World2DToScreen(new NVec2(u, 0f), canvas).X;
            if (sx < canvas.X + 4f || sx > canvas.Right - 4f)
                continue;
            DrawLine(new Vector2(sx, headerH + topRulerH - 5f * _hudScale), new Vector2(sx, headerH + topRulerH), EditorHudPalette.BorderBright, 1f);
            if (bodyFont is not null)
            {
                string label = OrthoPaneViewport.FormatRulerTick(u, _viewState.UnitMode);
                DrawString(bodyFont, new Vector2(sx + 3f, headerH + topRulerH - 4f * _hudScale), label, HorizontalAlignment.Left, -1f, tickFontPx, EditorHudPalette.DimText);
            }
        }

        // Left vertical ruler ticks
        float firstV = MathF.Floor(minUV.Y / labelStep) * labelStep;
        int guardV = 0;
        for (float v = firstV; v <= maxUV.Y + labelStep * 0.5f && guardV < 128; v += labelStep, guardV++)
        {
            float sy = Viewport.World2DToScreen(new NVec2(0f, v), canvas).Y;
            if (sy < canvas.Y + 6f || sy > canvas.Bottom - 4f)
                continue;
            DrawLine(new Vector2(leftRulerW - 5f * _hudScale, sy), new Vector2(leftRulerW, sy), EditorHudPalette.BorderBright, 1f);
            if (bodyFont is not null)
            {
                string label = OrthoPaneViewport.FormatRulerTick(v, _viewState.UnitMode);
                DrawString(bodyFont, new Vector2(3f * _hudScale, sy + tickFontPx * 0.35f), label, HorizontalAlignment.Left, leftRulerW - 8f * _hudScale, tickFontPx, EditorHudPalette.DimText);
            }
        }

        // Live cursor tick indicator on both rulers
        if (_hovered && _hasMousePos && canvas.Contains(ToNum(_mouseLocalPos)))
        {
            DrawLine(new Vector2(_mouseLocalPos.X, headerH), new Vector2(_mouseLocalPos.X, headerH + topRulerH), EditorHudPalette.Accent, 1.5f);
            DrawLine(new Vector2(0f, _mouseLocalPos.Y), new Vector2(leftRulerW, _mouseLocalPos.Y), EditorHudPalette.Accent, 1.5f);
        }
    }

    private void DrawHeaderBar(Font? boldFont, Font? bodyFont)
    {
        float h = HeaderHeightPx;
        Color headerBg = _hovered || _isMaximized
            ? EditorHudPalette.SurfaceHeader.Lightened(0.06f)
            : EditorHudPalette.SurfaceHeader;

        DrawRect(new Rect2(0f, 0f, Size.X, h), headerBg, filled: true);
        DrawLine(new Vector2(0f, h), new Vector2(Size.X, h), EditorHudPalette.Border, 1f);

        int titlePx = EditorHudStyle.Px(11f, _hudScale);
        int metaPx = EditorHudStyle.Px(10f, _hudScale);
        float baseline = h * 0.5f + titlePx * 0.34f;

        // Left: pane title
        float x = 8f * _hudScale;
        string title = RadiantPaneAxisInfo.Title(Viewport.Axis);
        if (boldFont is not null)
        {
            DrawString(boldFont, new Vector2(x, baseline), title, HorizontalAlignment.Left, -1f, titlePx, EditorHudPalette.Bright);
            x += boldFont.GetStringSize(title, HorizontalAlignment.Left, -1f, titlePx).X + 8f * _hudScale;
        }

        // Optional [Cycle] chip when in SingleOrtho layout
        _cycleChipRect = default;
        if (_showCycleButton && bodyFont is not null)
        {
            const string cycleText = "Cycle View";
            Vector2 ts = bodyFont.GetStringSize(cycleText, HorizontalAlignment.Left, -1f, metaPx);
            float cw = ts.X + 12f * _hudScale;
            float ch = h - 6f * _hudScale;
            _cycleChipRect = new Rect2(x, 3f * _hudScale, cw, ch);
            bool chipHot = _hovered && _hasMousePos && _cycleChipRect.HasPoint(_mouseLocalPos);
            DrawRect(_cycleChipRect, chipHot ? EditorHudPalette.AccentSoft : EditorHudPalette.ButtonBg, filled: true);
            DrawRect(_cycleChipRect, chipHot ? EditorHudPalette.Accent : EditorHudPalette.BorderBright, filled: false, width: 1f);
            DrawString(bodyFont, new Vector2(_cycleChipRect.Position.X + 6f * _hudScale, baseline), cycleText, HorizontalAlignment.Left, -1f, metaPx, EditorHudPalette.Bright);
        }

        // Right: [Max]/[Restore] button + zoom readout
        float rightX = Size.X - 6f * _hudScale;
        string maxLabel = _isMaximized ? "Restore" : "Max";
        if (bodyFont is not null)
        {
            Vector2 ms = bodyFont.GetStringSize(maxLabel, HorizontalAlignment.Left, -1f, metaPx);
            float mw = ms.X + 10f * _hudScale;
            float mh = h - 6f * _hudScale;
            _maximizeChipRect = new Rect2(rightX - mw, 3f * _hudScale, mw, mh);
            bool maxHot = _hovered && _hasMousePos && _maximizeChipRect.HasPoint(_mouseLocalPos);
            DrawRect(_maximizeChipRect, maxHot || _isMaximized ? EditorHudPalette.AccentSoft : EditorHudPalette.ButtonBg, filled: true);
            DrawRect(_maximizeChipRect, maxHot || _isMaximized ? EditorHudPalette.AccentBorder : EditorHudPalette.Border, filled: false, width: 1f);
            DrawString(bodyFont, new Vector2(_maximizeChipRect.Position.X + 5f * _hudScale, baseline), maxLabel, HorizontalAlignment.Left, -1f, metaPx, EditorHudPalette.Text);
            rightX = _maximizeChipRect.Position.X - 8f * _hudScale;

            string zoomText = Viewport.FormatZoomReadout();
            Vector2 zs = bodyFont.GetStringSize(zoomText, HorizontalAlignment.Left, -1f, metaPx);
            DrawString(bodyFont, new Vector2(rightX - zs.X, baseline), zoomText, HorizontalAlignment.Left, -1f, metaPx, EditorHudPalette.DimText);
        }
    }

    private void DrawPill(Vector2 center, string text, Font font, int fontSize, Color borderColor)
    {
        Vector2 textSize = font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize);
        float padH = 5f * _hudScale;
        float padV = 2.5f * _hudScale;
        Vector2 boxSize = new(textSize.X + padH * 2f, textSize.Y + padV * 2f);
        var rect = new Rect2(center - boxSize * 0.5f, boxSize);

        _pillBox.BgColor = EditorHudPalette.WithAlpha(EditorHudPalette.SurfaceRaised, 0.92f);
        _pillBox.BorderColor = EditorHudPalette.WithAlpha(borderColor, 0.85f);
        _pillBox.SetCornerRadiusAll(EditorHudStyle.Px(3f, _hudScale));
        DrawStyleBox(_pillBox, rect);

        float ascent = font.GetAscent(fontSize);
        DrawString(
            font,
            new Vector2(rect.Position.X + padH, rect.Position.Y + padV + ascent - 1f),
            text,
            HorizontalAlignment.Left,
            -1f,
            fontSize,
            EditorHudPalette.Bright);
    }

    private void DrawDashedRect(Rect2 r, Color color, float width, float dashPx)
    {
        Vector2 tl = r.Position;
        Vector2 tr = new(r.End.X, r.Position.Y);
        Vector2 br = r.End;
        Vector2 bl = new(r.Position.X, r.End.Y);
        DrawDashedLine(tl, tr, color, width, dashPx, aligned: false);
        DrawDashedLine(tr, br, color, width, dashPx, aligned: false);
        DrawDashedLine(br, bl, color, width, dashPx, aligned: false);
        DrawDashedLine(bl, tl, color, width, dashPx, aligned: false);
    }

    private static void DrawArrow2D(CanvasItem target, Vector2 from, Vector2 to, Color color, float width, float headPx)
    {
        Vector2 diff = to - from;
        float len = diff.Length();
        if (len < 1f)
            return;
        target.DrawLine(from, to, color, width, antialiased: true);

        Vector2 dir = diff / len;
        Vector2 perp = new(-dir.Y, dir.X);
        float head = MathF.Min(headPx, len * 0.45f);
        Vector2 back = to - dir * head;
        target.DrawLine(to, back + perp * (head * 0.48f), color, width, antialiased: true);
        target.DrawLine(to, back - perp * (head * 0.48f), color, width, antialiased: true);
    }

    private void DrawDiamond(CanvasItem target, Vector2 center, float r, Color color, bool filled)
    {
        _diamondPts[0] = new Vector2(center.X, center.Y - r);
        _diamondPts[1] = new Vector2(center.X + r, center.Y);
        _diamondPts[2] = new Vector2(center.X, center.Y + r);
        _diamondPts[3] = new Vector2(center.X - r, center.Y);
        if (filled)
        {
            target.DrawColoredPolygon(_diamondPts, color);
        }
        else
        {
            for (int i = 0; i < 4; i++)
                target.DrawLine(_diamondPts[i], _diamondPts[(i + 1) & 3], color, 1f, antialiased: true);
        }
    }

    // =========================================================================
    //  Small pure helpers
    // =========================================================================

    private void BuildSelectionSets(VmapEditSession session)
    {
        _selBrushSet.Clear();
        _selPatchSet.Clear();
        _selEntitySet.Clear();
        for (int i = 0; i < session.Selection.Count; i++)
        {
            VmapSelection s = session.Selection[i];
            switch (s.Kind)
            {
                case VmapSelectionKind.Brush:
                case VmapSelectionKind.Face:
                case VmapSelectionKind.Edge:
                case VmapSelectionKind.Vertex:
                    if (s.BrushId != 0) _selBrushSet.Add(s.BrushId);
                    break;
                case VmapSelectionKind.Patch:
                    if (s.PatchId != 0) _selPatchSet.Add(s.PatchId);
                    break;
                case VmapSelectionKind.Entity:
                    if (s.EntityId != 0) _selEntitySet.Add(s.EntityId);
                    break;
            }
        }
    }

    private void OnMouseEntered()
    {
        _hovered = true;
        QueueRedraw();
    }

    private void OnMouseExited()
    {
        _hovered = false;
        _hasMousePos = false;
        if (Interaction.DragMode == RadiantDragMode.None)
            MouseDefaultCursorShape = CursorShape.Arrow;
        QueueRedraw();
    }

    private static bool TryMapButton(MouseButton button, out RadiantMouseButton mapped)
    {
        switch (button)
        {
            case MouseButton.Left:
                mapped = RadiantMouseButton.Left;
                return true;
            case MouseButton.Right:
                mapped = RadiantMouseButton.Right;
                return true;
            case MouseButton.Middle:
                mapped = RadiantMouseButton.Middle;
                return true;
            default:
                mapped = RadiantMouseButton.Left;
                return false;
        }
    }

    private static CursorShape MapCursor(RadiantCursorHint hint) => hint switch
    {
        RadiantCursorHint.Move => CursorShape.Move,
        RadiantCursorHint.ResizeH => CursorShape.Hsize,
        RadiantCursorHint.ResizeV => CursorShape.Vsize,
        RadiantCursorHint.ResizeDiagNESW => CursorShape.Bdiagsize,
        RadiantCursorHint.ResizeDiagNWSE => CursorShape.Fdiagsize,
        RadiantCursorHint.Crosshair => CursorShape.Cross,
        RadiantCursorHint.Rotate => CursorShape.PointingHand,
        RadiantCursorHint.Pan => CursorShape.Drag,
        _ => CursorShape.Arrow,
    };

    private static bool IsMultiple(float value, float step)
    {
        if (step <= 0f)
            return false;
        float rem = MathF.Abs(value - MathF.Round(value / step) * step);
        return rem < step * 0.01f;
    }

    private static bool SegmentNearRect(Vector2 a, Vector2 b, Rect2D rect)
    {
        float minX = MathF.Min(a.X, b.X);
        float maxX = MathF.Max(a.X, b.X);
        float minY = MathF.Min(a.Y, b.Y);
        float maxY = MathF.Max(a.Y, b.Y);
        return maxX >= rect.X - 32f && minX <= rect.Right + 32f
            && maxY >= rect.Y - 32f && minY <= rect.Bottom + 32f;
    }

    private static string ShortEntityLabel(string className)
    {
        if (string.IsNullOrWhiteSpace(className))
            return "ent";
        if (className.StartsWith("info_player_", StringComparison.OrdinalIgnoreCase))
            return "spawn_" + className[12..];
        if (className.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase))
            return className[7..];
        if (className.StartsWith("item_", StringComparison.OrdinalIgnoreCase))
            return className[5..];
        if (className.StartsWith("target_", StringComparison.OrdinalIgnoreCase))
            return className[7..];
        return className;
    }

    private static Vector2 ToGodot(NVec2 v) => new(v.X, v.Y);
    private static NVec2 ToNum(Vector2 v) => new(v.X, v.Y);
}
