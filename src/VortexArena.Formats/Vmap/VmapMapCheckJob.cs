using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Runs <see cref="VmapMapChecker.Check(VmapDocument, EntityDefs?, int, CancellationToken)"/> on a worker
/// thread against an immutable chunked snapshot of the document so brush edits on very large maps (tens of
/// thousands of brushes) never freeze the editor's main thread or trigger multi-megabyte LOH Gen2 GC pauses.
/// </summary>
public sealed class VmapMapCheckJob
{
    /// <summary>
    /// Below this brush count <see cref="VmapMapChecker.Check"/> finishes in a couple of milliseconds, so
    /// running inline avoids any delayed panel update on small maps.
    /// </summary>
    public const int LargeMapBrushThreshold = 256;

    // 1024-element pooled chunks keep every backing array strictly below .NET's 85 KB LOH threshold:
    // VmapBrush[1024] = 8 KB, BrushSnap[1024] = 40 KB, FaceSnap[1024] = 32 KB.
    // Dedicated bounded pools avoid ArrayPool<T>.Shared's ~8-array-per-core cap (which discarded 95% of
    // chunks to GC on 75k-brush maps like Catharsis) while ClearPools() releases all retained arrays on exit.
    internal const int ChunkShift = 10;
    internal const int ChunkSize = 1 << ChunkShift;
    internal const int ChunkMask = ChunkSize - 1;

    private sealed class SohChunkPool<T>
    {
        private readonly object _gate = new();
        private readonly Stack<T[]> _stack;
        private readonly int _maxRetained;
        private long _generation;

        public SohChunkPool(int maxRetained)
        {
            _maxRetained = maxRetained;
            _stack = new Stack<T[]>(Math.Min(maxRetained, 64));
        }

        public T[] Rent(long expectedGen)
        {
            lock (_gate)
            {
                if (expectedGen == _generation && _stack.Count > 0)
                    return _stack.Pop();
            }
            return new T[ChunkSize];
        }

        public void Return(T[] chunk, bool clear, long poolGen)
        {
            if (chunk.Length != ChunkSize)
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
    private static readonly SohChunkPool<VmapBrush> s_sourceBrushPool = new(128);
    private static readonly SohChunkPool<BrushSnap> s_brushSnapPool = new(128);
    private static readonly SohChunkPool<FaceSnap> s_faceSnapPool = new(768);

    internal static long CurrentPoolGeneration() => Volatile.Read(ref s_poolGeneration);

    /// <summary>Release all retained SOH snapshot chunks when leaving the map editor.</summary>
    public static void ClearPools()
    {
        long nextGen = Interlocked.Increment(ref s_poolGeneration);
        s_sourceBrushPool.Clear(nextGen);
        s_brushSnapPool.Clear(nextGen);
        s_faceSnapPool.Clear(nextGen);
    }

    private static T[] RentRawChunk<T>(long poolGen)
    {
        if (typeof(T) == typeof(VmapBrush))
            return (T[])(object)s_sourceBrushPool.Rent(poolGen);
        if (typeof(T) == typeof(BrushSnap))
            return (T[])(object)s_brushSnapPool.Rent(poolGen);
        if (typeof(T) == typeof(FaceSnap))
            return (T[])(object)s_faceSnapPool.Rent(poolGen);
        return ArrayPool<T>.Shared.Rent(ChunkSize);
    }

    internal static void ReturnRawChunk<T>(T[] chunk, bool clear, long poolGen)
    {
        if (typeof(T) == typeof(VmapBrush))
        {
            s_sourceBrushPool.Return((VmapBrush[])(object)chunk, clear, poolGen);
            return;
        }
        if (typeof(T) == typeof(BrushSnap))
        {
            s_brushSnapPool.Return((BrushSnap[])(object)chunk, clear, poolGen);
            return;
        }
        if (typeof(T) == typeof(FaceSnap))
        {
            s_faceSnapPool.Return((FaceSnap[])(object)chunk, clear, poolGen);
            return;
        }
        ArrayPool<T>.Shared.Return(chunk, clearArray: clear);
    }

    internal readonly struct ChunkedSnap<T>
    {
        private readonly T[][]? _chunks;
        public int Count { get; }

        public ChunkedSnap(T[][]? chunks, int count)
        {
            _chunks = chunks;
            Count = count;
        }

        public static ChunkedSnap<T> Empty => new(null, 0);

        public T this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _chunks![index >> ChunkShift][index & ChunkMask];
        }

        internal T[][]? Chunks => _chunks;
    }

    internal readonly record struct BrushSnap(
        int Id,
        int ContentFlags,
        int SubmodelIndex,
        bool IsDetail,
        bool IsToolBrush,
        ulong PlaneHash,
        VmapBrush.WindingsCacheEntry? CachedWindings,
        int FaceStart,
        int FaceCount);

    internal readonly record struct FaceSnap(
        VmapPlane Plane,
        string Material,
        int SurfaceFlags);

    private readonly CancellationTokenSource _cts = new();
    private readonly long _poolGen;
    private VmapBrush[][]? _sourceBrushChunks;
    private int _sourceBrushCount;
    private readonly Task<(IReadOnlyList<MapCheckIssue> Issues, (int BrushIndex, VmapBrush.WindingsCacheEntry Windings, VmapBrush.BoundsCacheEntry Bounds)[]? NewCaches)?> _task;
    private volatile bool _canceled;
    private bool _taken;

    /// <summary>
    /// Above this brush count, the editor captures the map-check snapshot incrementally across frames in small
    /// slices (<see cref="IncrementalCapture"/>) so launching a background check on 75,000-brush maps never
    /// creates a 65 ms main-thread snapshot hitch.
    /// </summary>
    public const int IncrementalCaptureBrushThreshold = 8192;

    /// <summary>
    /// Incremental multi-frame builder for <see cref="VmapMapCheckJob"/>'s SOH-chunked snapshot arrays.
    /// Each <see cref="Step"/> copies at most <c>brushBudget</c> brushes (~1–2 ms) and rents 1024-element chunks
    /// lazily from <see cref="ArrayPool{T}.Shared"/> so huge documents never allocate on the LOH or scan all
    /// brush faces up front.
    /// </summary>
    public sealed class IncrementalCapture
    {
        private readonly object _gate = new();
        private readonly VmapDocument _source;
        private long _poolGen;
        private List<VmapBrush[]>? _sourceBrushChunks;
        private List<BrushSnap[]>? _brushChunks;
        private List<FaceSnap[]>? _faceChunks;
        private int _brushCount;
        private int _brushCursor;
        private int _faceCursor;
        private VmapEntity[]? _entities;
        private Dictionary<int, Vector3>? _brushEntityCenters;
        private bool _canceled;
        private bool _extracted;

        public IncrementalCapture(VmapDocument source)
        {
            ArgumentNullException.ThrowIfNull(source);
            _source = source;
            _poolGen = CurrentPoolGeneration();
            _brushCount = _source.Brushes.Count;
        }

        private void ResetLocked()
        {
            ReturnBuffersLocked();
            _poolGen = CurrentPoolGeneration();
            _brushCount = _source.Brushes.Count;
            _brushCursor = 0;
            _faceCursor = 0;
            _entities = null;
            _brushEntityCenters = null;
        }

        private void ReturnBuffersLocked()
        {
            long poolGen = _poolGen;
            ReturnChunkList(ref _sourceBrushChunks, clear: true, poolGen);
            ReturnChunkList(ref _brushChunks, clear: true, poolGen);
            ReturnChunkList(ref _faceChunks, clear: true, poolGen);
        }

        public bool IsComplete
        {
            get
            {
                lock (_gate)
                    return _entities is not null && !_canceled;
            }
        }

        /// <summary>Return rented snapshot buffers when an incremental capture is abandoned before handoff.</summary>
        public void Cancel()
        {
            lock (_gate)
            {
                if (_canceled || _extracted)
                    return;
                _canceled = true;
                ReturnBuffersLocked();
            }
        }

        /// <summary>Copy up to <paramref name="brushBudget"/> brushes within <paramref name="maxMillis"/> ms;
        /// returns <c>true</c> once complete.</summary>
        public bool Step(int brushBudget = 4096, double maxMillis = 1.5)
        {
            lock (_gate)
                return StepLocked(brushBudget, maxMillis);
        }

        private bool StepLocked(int brushBudget, double maxMillis)
        {
            if (_canceled || _extracted)
                return false;
            if (_entities is not null)
                return true;
            if (_source.Brushes.Count != _brushCount)
            {
                ResetLocked();
                if (_brushCount > 0)
                    return false;
            }

            try
            {
                if (_brushCount > 0)
                {
                    if (_sourceBrushChunks is null)
                    {
                        int estBrushChunks = (_brushCount + ChunkSize - 1) >> ChunkShift;
                        _sourceBrushChunks = new List<VmapBrush[]>(estBrushChunks);
                        _brushChunks = new List<BrushSnap[]>(estBrushChunks);
                        _faceChunks = new List<FaceSnap[]>(Math.Max(1, estBrushChunks * 6));
                    }

                    long poolGen = _poolGen;
                    long startTicks = maxMillis > 0.0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                    long budgetTicks = maxMillis > 0.0
                        ? (long)(maxMillis * System.Diagnostics.Stopwatch.Frequency / 1000.0)
                        : long.MaxValue;
                    int end = Math.Min(_brushCount, _brushCursor + Math.Max(1, brushBudget));
                    int fi = _faceCursor;
                    int processed = 0;
                    int actualEnd = _brushCursor;
                    for (int i = _brushCursor; i < end; i++)
                    {
                        actualEnd = i + 1;
                        processed++;
                        VmapBrush b = _source.Brushes[i];
                        int fc = b.Faces.Count;

                        int bChunkIdx = i >> ChunkShift;
                        int bOffset = i & ChunkMask;
                        while (_sourceBrushChunks.Count <= bChunkIdx)
                            RentChunk(_sourceBrushChunks, poolGen);
                        while (_brushChunks!.Count <= bChunkIdx)
                            RentChunk(_brushChunks, poolGen);

                        _sourceBrushChunks[bChunkIdx][bOffset] = b;
                        ulong planeHash = b.ComputePlaneHash();
                        VmapBrush.WindingsCacheEntry? cachedW = Volatile.Read(ref b.CachedWindings);
                        if (cachedW is not null && cachedW.PlaneHash != planeHash)
                            cachedW = null;
                        _brushChunks[bChunkIdx][bOffset] = new BrushSnap(b.Id, b.ContentFlags, b.SubmodelIndex, b.IsDetail, b.IsToolBrush,
                            planeHash, cachedW, fi, fc);

                        for (int f = 0; f < fc; f++)
                        {
                            int fIdx = fi++;
                            int fChunkIdx = fIdx >> ChunkShift;
                            int fOffset = fIdx & ChunkMask;
                            while (_faceChunks!.Count <= fChunkIdx)
                                RentChunk(_faceChunks, poolGen);
                            VmapFace face = b.Faces[f];
                            _faceChunks[fChunkIdx][fOffset] = new FaceSnap(face.Plane, face.Material, face.SurfaceFlags);
                        }
                        if ((processed & 255) == 0 && processed >= 256
                            && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                            break;
                    }
                    _brushCursor = actualEnd;
                    _faceCursor = fi;

                    if (_brushCursor < _brushCount)
                        return false;
                }

                // Publish entity arrays only after CaptureEntities completes without throwing so an exception
                // mid-capture can never leave _entities non-null and falsely mark the capture complete.
                CaptureEntities(_source, out VmapEntity[] entities, out Dictionary<int, Vector3>? centers);
                _brushEntityCenters = centers;
                _entities = entities;
                return true;
            }
            catch
            {
                // Return any partially rented chunks on exception so standalone callers never leak buffers.
                ResetLocked();
                throw;
            }
        }

        internal void Extract(
            out VmapBrush[][]? sourceBrushChunks,
            out int brushCount,
            out ChunkedSnap<BrushSnap> brushes,
            out ChunkedSnap<FaceSnap> faces,
            out VmapEntity[] entities,
            out Dictionary<int, Vector3>? brushEntityCenters,
            out long poolGen)
        {
            lock (_gate)
            {
                if (_canceled)
                    throw new ObjectDisposedException(nameof(IncrementalCapture));
                if (_extracted)
                    throw new InvalidOperationException("IncrementalCapture has already been extracted.");
                while (_entities is null)
                    StepLocked(Math.Max(1, _brushCount - _brushCursor + 1), maxMillis: 0.0);

                // Materialize chunk-pointer tables before transferring ownership so any OOM leaves the capture
                // owning its rented chunks cleanly for Cancel().
                VmapBrush[][]? srcArr = _sourceBrushChunks is { Count: > 0 } ? _sourceBrushChunks.ToArray() : null;
                BrushSnap[][]? brushArr = _brushChunks is { Count: > 0 } ? _brushChunks.ToArray() : null;
                FaceSnap[][]? faceArr = _faceChunks is { Count: > 0 } ? _faceChunks.ToArray() : null;

                _sourceBrushChunks = null;
                _brushChunks = null;
                _faceChunks = null;
                _extracted = true;

                sourceBrushChunks = srcArr;
                brushCount = _brushCount;
                brushes = new ChunkedSnap<BrushSnap>(brushArr, _brushCount);
                faces = new ChunkedSnap<FaceSnap>(faceArr, _faceCursor);
                entities = _entities!;
                brushEntityCenters = _brushEntityCenters;
                poolGen = _poolGen;
            }
        }
    }

    public VmapMapCheckJob(
        VmapDocument source,
        EntityDefs? defs = null,
        int maxIssuesPerCategory = VmapMapChecker.DefaultMaxIssuesPerCategory)
    {
        ArgumentNullException.ThrowIfNull(source);
        // Copy into SOH-chunked pooled struct arrays on the calling thread while reusing plane-hash-validated
        // brush windings, then validate directly against those chunks on the worker (zero hydration, zero LOH).
        _poolGen = CurrentPoolGeneration();
        VmapBrush[][]? sourceChunks = null;
        BrushSnap[][]? brushChunks = null;
        FaceSnap[][]? faceChunks = null;
        try
        {
            CaptureFlat(source, pooled: true, _poolGen, out sourceChunks, out _sourceBrushCount, out ChunkedSnap<BrushSnap> brushes,
                out ChunkedSnap<FaceSnap> faces, out VmapEntity[] entities, out Dictionary<int, Vector3>? brushEntityCenters);
            _sourceBrushChunks = sourceChunks;
            sourceChunks = null;
            brushChunks = brushes.Chunks;
            faceChunks = faces.Chunks;
            _task = StartWorker(brushes, faces, entities, brushEntityCenters, defs, maxIssuesPerCategory, pooled: true, _poolGen, _cts.Token, out bool workerOwnsBuffers);
            if (workerOwnsBuffers)
            {
                brushChunks = null;
                faceChunks = null;
            }
        }
        catch
        {
            ReturnChunks(ref _sourceBrushChunks, clear: true, _poolGen);
            ReturnChunks(ref sourceChunks, clear: true, _poolGen);
            ReturnChunks(ref brushChunks, clear: true, _poolGen);
            ReturnChunks(ref faceChunks, clear: true, _poolGen);
            _cts.Dispose();
            throw;
        }
    }

    public VmapMapCheckJob(
        IncrementalCapture completedCapture,
        EntityDefs? defs = null,
        int maxIssuesPerCategory = VmapMapChecker.DefaultMaxIssuesPerCategory)
    {
        ArgumentNullException.ThrowIfNull(completedCapture);
        long poolGen = CurrentPoolGeneration();
        VmapBrush[][]? sourceChunks = null;
        BrushSnap[][]? brushChunks = null;
        FaceSnap[][]? faceChunks = null;
        try
        {
            completedCapture.Extract(out sourceChunks, out _sourceBrushCount, out ChunkedSnap<BrushSnap> brushes,
                out ChunkedSnap<FaceSnap> faces, out VmapEntity[] entities, out Dictionary<int, Vector3>? brushEntityCenters,
                out poolGen);
            _poolGen = poolGen;
            _sourceBrushChunks = sourceChunks;
            sourceChunks = null;
            brushChunks = brushes.Chunks;
            faceChunks = faces.Chunks;
            _task = StartWorker(brushes, faces, entities, brushEntityCenters, defs, maxIssuesPerCategory, pooled: true, _poolGen, _cts.Token, out bool workerOwnsBuffers);
            if (workerOwnsBuffers)
            {
                brushChunks = null;
                faceChunks = null;
            }
        }
        catch
        {
            completedCapture.Cancel();
            ReturnChunks(ref _sourceBrushChunks, clear: true, poolGen);
            ReturnChunks(ref sourceChunks, clear: true, poolGen);
            ReturnChunks(ref brushChunks, clear: true, poolGen);
            ReturnChunks(ref faceChunks, clear: true, poolGen);
            _cts.Dispose();
            throw;
        }
    }

    internal static T[] RentChunk<T>(List<T[]> chunks, long poolGen)
    {
        T[] chunk = RentRawChunk<T>(poolGen);
        try
        {
            chunks.Add(chunk);
            return chunk;
        }
        catch
        {
            ReturnRawChunk(chunk, clear: false, poolGen);
            throw;
        }
    }

    internal static void ReturnChunks<T>(ref T[][]? chunks, bool clear, long poolGen)
    {
        T[][]? owned = Interlocked.Exchange(ref chunks, null);
        if (owned is null)
            return;
        for (int i = 0; i < owned.Length; i++)
        {
            T[]? chunk = owned[i];
            if (chunk is { Length: > 0 })
            {
                owned[i] = null!;
                ReturnRawChunk(chunk, clear, poolGen);
            }
        }
    }

    internal static void ReturnChunkList<T>(ref List<T[]>? chunks, bool clear, long poolGen)
    {
        List<T[]>? owned = Interlocked.Exchange(ref chunks, null);
        if (owned is null)
            return;
        for (int i = 0; i < owned.Count; i++)
        {
            T[]? chunk = owned[i];
            if (chunk is { Length: > 0 })
                ReturnRawChunk(chunk, clear, poolGen);
        }
        owned.Clear();
    }

    private static Task<(IReadOnlyList<MapCheckIssue> Issues, (int BrushIndex, VmapBrush.WindingsCacheEntry Windings, VmapBrush.BoundsCacheEntry Bounds)[]? NewCaches)?> StartWorker(
        ChunkedSnap<BrushSnap> brushes,
        ChunkedSnap<FaceSnap> faces,
        VmapEntity[] entities,
        Dictionary<int, Vector3>? brushEntityCenters,
        EntityDefs? defs,
        int maxIssuesPerCategory,
        bool pooled,
        long poolGen,
        CancellationToken token,
        out bool workerOwnsBuffers)
    {
        workerOwnsBuffers = false;
        var tcs = new TaskCompletionSource<(IReadOnlyList<MapCheckIssue>, (int, VmapBrush.WindingsCacheEntry, VmapBrush.BoundsCacheEntry)[]?)?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BrushSnap[][]? workerBrushChunks = brushes.Chunks;
        FaceSnap[][]? workerFaceChunks = faces.Chunks;
        var thread = new Thread(() =>
        {
            try
            {
                IReadOnlyList<MapCheckIssue> issues = VmapMapChecker.CheckFlat(
                    brushes, faces, entities, brushEntityCenters, defs, maxIssuesPerCategory, token, out var newCaches);
                tcs.TrySetResult((issues, newCaches));
            }
            catch (OperationCanceledException)
            {
                tcs.TrySetResult(null);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                if (pooled)
                {
                    ReturnChunks(ref workerBrushChunks, clear: true, poolGen);
                    ReturnChunks(ref workerFaceChunks, clear: true, poolGen);
                }
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.Lowest,
            Name = "XG-MapCheck",
        };
        thread.Start();
        workerOwnsBuffers = true;
        return tcs.Task;
    }

    public static bool ShouldRunInBackground(VmapDocument doc)
        => doc.Brushes.Count >= LargeMapBrushThreshold;

    public bool IsCompleted => _task.IsCompleted;

    public bool IsCanceled => _canceled;

    /// <summary>Signal cancellation so an obsolete check stops early instead of burning CPU.</summary>
    public void Cancel()
    {
        _canceled = true;
        ReturnChunks(ref _sourceBrushChunks, clear: true, _poolGen);
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Collect the finished result once <see cref="IsCompleted"/> is true. Returns <c>false</c> when still
    /// running or cancelled. Pass <paramref name="documentUnchanged"/> = true when the caller already verified
    /// the document's <c>GeometryVersion</c> did not change since capture to skip 75k redundant plane rehashes.
    /// </summary>
    public bool TryTake(out IReadOnlyList<MapCheckIssue> issues, bool documentUnchanged = false)
    {
        if (_taken || !_task.IsCompleted)
        {
            issues = Array.Empty<MapCheckIssue>();
            return false;
        }

        _taken = true;
        VmapBrush[][]? sourceChunks = Interlocked.Exchange(ref _sourceBrushChunks, null);
        try
        {
            var result = _task.GetAwaiter().GetResult();
            if (result is null || _canceled)
            {
                issues = Array.Empty<MapCheckIssue>();
                return false;
            }

            // Publish freshly built immutable windings/bounds back onto unchanged live brushes so Radiant,
            // wireframe overlays, jump-pad arc checks, and subsequent map checks all get 100% cache hits.
            if (sourceChunks is not null && result.Value.NewCaches is { Length: > 0 } newCaches)
            {
                int limit = _sourceBrushCount;
                for (int i = 0; i < newCaches.Length; i++)
                {
                    var (idx, we, be) = newCaches[i];
                    if ((uint)idx < (uint)limit)
                    {
                        int c = idx >> ChunkShift;
                        if ((uint)c < (uint)sourceChunks.Length)
                        {
                            VmapBrush b = sourceChunks[c][idx & ChunkMask];
                            if (b is not null && (documentUnchanged || b.ComputePlaneHash() == we.PlaneHash))
                            {
                                Volatile.Write(ref b.CachedWindings, we);
                                Volatile.Write(ref b.CachedBounds, be);
                            }
                        }
                    }
                }
            }

            issues = result.Value.Issues;
            return true;
        }
        finally
        {
            _cts.Dispose();
            ReturnChunks(ref sourceChunks, clear: true, _poolGen);
        }
    }

    /// <summary>
    /// Copy only the fields <see cref="VmapMapChecker"/> inspects (brush classification, face planes/materials/flags,
    /// and entities), skipping texture projections, layer stacks, patches, blocks, blend maps, and decor state.
    /// </summary>
    public static VmapDocument CaptureSnapshot(VmapDocument source)
    {
        ArgumentNullException.ThrowIfNull(source);
        long poolGen = CurrentPoolGeneration();
        VmapBrush[][]? sourceChunks = null;
        BrushSnap[][]? brushChunks = null;
        FaceSnap[][]? faceChunks = null;
        try
        {
            CaptureFlat(source, pooled: true, poolGen, out sourceChunks, out _, out ChunkedSnap<BrushSnap> brushes,
                out ChunkedSnap<FaceSnap> faces, out VmapEntity[] entities, out _);
            brushChunks = brushes.Chunks;
            faceChunks = faces.Chunks;
            return Hydrate(brushes, faces, entities, CancellationToken.None);
        }
        finally
        {
            ReturnChunks(ref sourceChunks, clear: true, poolGen);
            ReturnChunks(ref brushChunks, clear: true, poolGen);
            ReturnChunks(ref faceChunks, clear: true, poolGen);
        }
    }

    private static void CaptureFlat(
        VmapDocument source,
        bool pooled,
        long poolGen,
        out VmapBrush[][]? sourceBrushChunks,
        out int brushCount,
        out ChunkedSnap<BrushSnap> brushes,
        out ChunkedSnap<FaceSnap> faces,
        out VmapEntity[] entities,
        out Dictionary<int, Vector3>? brushEntityCenters)
    {
        brushCount = source.Brushes.Count;
        int estBrushChunks = (brushCount + ChunkSize - 1) >> ChunkShift;
        var srcList = brushCount > 0 ? new List<VmapBrush[]>(estBrushChunks) : null;
        var brushList = brushCount > 0 ? new List<BrushSnap[]>(estBrushChunks) : null;
        var faceList = brushCount > 0 ? new List<FaceSnap[]>(Math.Max(1, estBrushChunks * 6)) : null;

        try
        {
            int fi = 0;
            for (int i = 0; i < brushCount; i++)
            {
                VmapBrush b = source.Brushes[i];
                int fc = b.Faces.Count;
                int bChunkIdx = i >> ChunkShift;
                int bOffset = i & ChunkMask;
                while (srcList!.Count <= bChunkIdx)
                {
                    if (pooled) RentChunk(srcList, poolGen);
                    else srcList.Add(new VmapBrush[ChunkSize]);
                }
                while (brushList!.Count <= bChunkIdx)
                {
                    if (pooled) RentChunk(brushList, poolGen);
                    else brushList.Add(new BrushSnap[ChunkSize]);
                }

                srcList[bChunkIdx][bOffset] = b;
                ulong planeHash = b.ComputePlaneHash();
                VmapBrush.WindingsCacheEntry? cachedW = Volatile.Read(ref b.CachedWindings);
                if (cachedW is not null && cachedW.PlaneHash != planeHash)
                    cachedW = null;
                brushList[bChunkIdx][bOffset] = new BrushSnap(b.Id, b.ContentFlags, b.SubmodelIndex, b.IsDetail, b.IsToolBrush,
                    planeHash, cachedW, fi, fc);

                for (int f = 0; f < fc; f++)
                {
                    int fIdx = fi++;
                    int fChunkIdx = fIdx >> ChunkShift;
                    int fOffset = fIdx & ChunkMask;
                    while (faceList!.Count <= fChunkIdx)
                    {
                        if (pooled) RentChunk(faceList, poolGen);
                        else faceList.Add(new FaceSnap[ChunkSize]);
                    }
                    VmapFace face = b.Faces[f];
                    faceList[fChunkIdx][fOffset] = new FaceSnap(face.Plane, face.Material, face.SurfaceFlags);
                }
            }

            CaptureEntities(source, out entities, out brushEntityCenters);

            // Publish pooled outputs only after every throwing step succeeds so caller catch blocks never
            // alias chunks already returned by CaptureFlat's own catch block.
            VmapBrush[][]? srcArr = srcList is { Count: > 0 } ? srcList.ToArray() : null;
            BrushSnap[][]? brushArr = brushList is { Count: > 0 } ? brushList.ToArray() : null;
            FaceSnap[][]? faceArr = faceList is { Count: > 0 } ? faceList.ToArray() : null;
            sourceBrushChunks = srcArr;
            brushes = new ChunkedSnap<BrushSnap>(brushArr, brushCount);
            faces = new ChunkedSnap<FaceSnap>(faceArr, fi);
        }
        catch
        {
            if (pooled)
            {
                ReturnChunkList(ref srcList, clear: true, poolGen);
                ReturnChunkList(ref brushList, clear: true, poolGen);
                ReturnChunkList(ref faceList, clear: true, poolGen);
            }
            throw;
        }
    }

    private static void CaptureEntities(
        VmapDocument source,
        out VmapEntity[] entities,
        out Dictionary<int, Vector3>? brushEntityCenters)
    {
        int entityCount = source.Entities.Count;
        var cloned = new VmapEntity[entityCount];
        Dictionary<int, Vector3>? centers = null;
        for (int i = 0; i < entityCount; i++)
        {
            VmapEntity e = source.Entities[i];
            cloned[i] = e.Clone();
            if (e.IsBrushEntity
                && (VmapMapChecker.IsJumpPadClass(e.ClassName)
                    || (e.Fields.TryGetValue("targetname", out string? tn) && !string.IsNullOrWhiteSpace(tn)))
                && VmapEdit.TryGetSelectionBounds(source, e.BrushIds, e.PatchIds, null, null, out Vector3 lo, out Vector3 hi))
            {
                centers ??= new Dictionary<int, Vector3>(8);
                centers[e.Id] = (lo + hi) * 0.5f;
            }
        }
        entities = cloned;
        brushEntityCenters = centers;
    }

    private static VmapDocument Hydrate(
        ChunkedSnap<BrushSnap> brushes,
        ChunkedSnap<FaceSnap> faces,
        VmapEntity[] entities,
        CancellationToken cancellationToken)
    {
        int brushCount = brushes.Count;
        var copy = new VmapDocument();
        copy.Brushes.Capacity = brushCount;
        for (int i = 0; i < brushCount; i++)
        {
            if ((i & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            BrushSnap b = brushes[i];
            var bc = new VmapBrush
            {
                Id = b.Id,
                IsDetail = b.IsDetail,
                ContentFlags = b.ContentFlags,
                SubmodelIndex = b.SubmodelIndex,
                IsToolBrush = b.IsToolBrush,
                CachedWindings = b.CachedWindings,
            };
            bc.Faces.Capacity = b.FaceCount;
            int end = b.FaceStart + b.FaceCount;
            for (int f = b.FaceStart; f < end; f++)
            {
                FaceSnap face = faces[f];
                bc.Faces.Add(new VmapFace
                {
                    Plane = face.Plane,
                    Material = face.Material,
                    SurfaceFlags = face.SurfaceFlags,
                });
            }
            copy.Brushes.Add(bc);
        }

        copy.Entities.Capacity = entities.Length;
        for (int i = 0; i < entities.Length; i++)
            copy.Entities.Add(entities[i]);

        return copy;
    }
}
