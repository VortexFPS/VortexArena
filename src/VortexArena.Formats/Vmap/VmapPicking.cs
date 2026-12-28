using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>What a camera ray hit, and where.</summary>
public readonly struct VmapPickResult
{
    public bool Hit { get; init; }
    public VmapSelection Selection { get; init; }

    /// <summary>World position of the hit point on the surface.</summary>
    public Vector3 Point { get; init; }

    /// <summary>Distance along the ray to <see cref="Point"/>.</summary>
    public float Distance { get; init; }

    /// <summary>Outward normal of the face that was hit (useful for the drag axis of a face push).</summary>
    public Vector3 Normal { get; init; }

    public static VmapPickResult Miss => new() { Hit = false, Selection = VmapSelection.None };
}

/// <summary>
/// A cached, broadphase-accelerated view of a document's geometry for picking and snapping.
///
/// Evaluating brush windings is the expensive part of every spatial query, and a real map is thousands of
/// brushes — solving a crosshair pick from scratch on stormkeep's 5400 cost ~43 ms, which is fine standing
/// still and unusable while flying. So windings are computed ONCE per geometry version and kept, together
/// with each brush's bounds; a query then rejects almost every brush with a ray/AABB slab test and only looks
/// at polygons for the handful the ray actually crosses.
///
/// The cache is keyed on <see cref="Version"/>: bump it after an edit and the next query rebuilds. Holding
/// the windings is also what lets the orthographic wireframe be rebuilt without recomputing them a second
/// time — the same data serves picking, snapping and drawing.
/// </summary>
public sealed class VmapPickIndex
{
    /// <summary>One brush's cached geometry.</summary>
    public sealed class Entry
    {
        private Vector3[][]? _windings;

        public required VmapBrush Brush { get; init; }
        public required Vector3 Mins { get; init; }
        public required Vector3 Maxs { get; init; }

        /// <summary>
        /// Per-face polygons, parallel to <see cref="VmapBrush.Faces"/>; empty for a bevel plane.
        /// Computed lazily on first access via <see cref="VmapWinding.GetOrBuildBrushWindings"/> so indexing
        /// huge maps only reads cached bounds and never materializes windings for brushes no ray touches.
        /// </summary>
        public Vector3[][] Windings
        {
            get
            {
                Vector3[][]? cached = System.Threading.Volatile.Read(ref _windings);
                if (cached is not null)
                    return cached;
                Vector3[][] built = VmapWinding.GetOrBuildBrushWindings(Brush, out _, out _, out _);
                System.Threading.Volatile.Write(ref _windings, built);
                return built;
            }
            init => _windings = value;
        }
    }

    /// <summary>A cached patch: its tessellated triangles and bounds, for object-level picking.</summary>
    public sealed class PatchEntry
    {
        public required VmapPatch Patch { get; init; }
        public required Vector3 Mins { get; init; }
        public required Vector3 Maxs { get; init; }

        /// <summary>Triangle soup, three vertices per triangle.</summary>
        public required Vector3[] Triangles { get; init; }
    }

    /// <summary>
    /// A cached POINT entity: its descriptor box in world space. Brush entities are not here — they are picked
    /// through the geometry they own, which is already in the brush index.
    /// </summary>
    public sealed class EntityEntry
    {
        public required VmapEntity Entity { get; init; }
        public required Vector3 Mins { get; init; }
        public required Vector3 Maxs { get; init; }
    }

    private List<Entry> _entries = new();
    private List<PatchEntry> _patches = new();
    private List<EntityEntry> _entities = new();
    // Reuse unchanged brush windings & tessellated patches across edits on the same document in-place
    // (avoiding multi-megabyte Dictionary/List/array reallocations on every single edit of huge maps).
    private readonly Dictionary<VmapBrush, (ulong PlaneHash, Entry? Entry, uint Epoch)> _brushCache = new(ReferenceEqualityComparer.Instance);
    private Dictionary<int, int> _brushIdToEntryIndex = new();
    private readonly List<VmapBrush> _visibleBrushesScratch = new();
    private readonly List<int> _toBuildScratch = new();
    private readonly List<int> _gridChangedScratch = new(32);
    private (ulong Hash, Entry? Entry)[] _builtScratch = Array.Empty<(ulong, Entry?)>();
    private uint _brushCacheEpoch;
    private Dictionary<VmapPatch, (ulong PatchHash, PatchEntry? Entry)> _patchCache = new(ReferenceEqualityComparer.Instance);

    // Optional bound edit session for O(k) dirty-brush fast path on huge maps (e.g. 75K-brush Catharsis).
    private VmapEditSession? _boundSession;
    private readonly HashSet<int> _deltaBrushIds = new();
    private bool _deltaReady;
    private bool _deltaNeedsFull;
    private uint _syncedSessionGeomVersion;
    private int _lastDocBrushCount;
    private int _lastDocPatchCount;
    private int _lastDocEntityCount;
    private VmapBrush? _lastFirstDocBrush;
    private VmapBrush? _lastMidDocBrush;
    private VmapBrush? _lastTailDocBrush;
    private ulong _lastFirstDocHash;
    private ulong _lastMidDocHash;
    private ulong _lastTailDocHash;

    // Brush and patch bounds again, as flat floats (six per item, parallel to Entries/Patches): min x/y/z then
    // max x/y/z. The same numbers the Entry objects hold, laid out contiguously.
    //
    // One crosshair pick a frame can afford to walk a List of heap objects; the entity-occlusion sweep
    // (backlog T1) fires many rays a frame, and there the cost is the pointer chase rather than the slab
    // arithmetic. Flattening keeps the reject pass in cache and costs one array per rebuild.
    private float[] _brushBounds = Array.Empty<float>();
    private float[] _patchBounds = Array.Empty<float>();

    /// <summary>Flat brush bounds, six floats per <see cref="Entries"/> item.</summary>
    internal float[] BrushBounds => _brushBounds;

    /// <summary>Flat patch bounds, six floats per <see cref="Patches"/> item.</summary>
    internal float[] PatchBounds => _patchBounds;

    // Segment broadphase, built LAZILY: only the occlusion sweep needs it, and an editing session that never
    // opens the entity tool should not pay to bucket 75,000 brushes after every edit.
    private readonly VmapCellGrid _brushGrid = new();
    private readonly VmapCellGrid _patchGrid = new();
    private readonly List<int> _brushCandidates = new();
    private readonly List<int> _patchCandidates = new();

    /// <summary>
    /// Indices into <see cref="Entries"/> that a segment could cross. The returned list is REUSED between
    /// calls — copy it if you need it to outlive the next query.
    /// </summary>
    internal List<int> BrushesAlong(Vector3 from, Vector3 to)
    {
        if (!_brushGrid.Built)
            _brushGrid.Build(_brushBounds, _entries.Count);
        _brushGrid.Segment(from, to, _brushCandidates);
        return _brushCandidates;
    }

    /// <summary>Indices into <see cref="Patches"/> that a segment could cross. Same reuse caveat.</summary>
    internal List<int> PatchesAlong(Vector3 from, Vector3 to)
    {
        if (!_patchGrid.Built)
            _patchGrid.Build(_patchBounds, _patches.Count);
        _patchGrid.Segment(from, to, _patchCandidates);
        return _patchCandidates;
    }

    /// <summary>Cell size the brush broadphase settled on, in world units. Diagnostics only.</summary>
    public float BrushGridCellSize => _brushGrid.CellSize;

    /// <summary>Brushes too large to bucket, so tested on every segment query. Diagnostics only.</summary>
    public int BrushGridOversized => _brushGrid.OversizedCount;

    /// <summary>Cached point entities, for picking and for drawing their boxes.</summary>
    public IReadOnlyList<EntityEntry> Entities => _entities;

    /// <summary>
    /// Class descriptors used to size entity boxes. Assign before the first build; null falls back to a small
    /// cube per entity, which still draws and still picks.
    /// </summary>
    public EntityDefs? Defs { get; set; }

    /// <summary>Cached patches, for picking and for drawing their outlines.</summary>
    public IReadOnlyList<PatchEntry> Patches => _patches;
    private VmapDocument? _doc;
    private bool _includedTools;
    private int _hiddenStamp;
    private int _visStamp = -1;
    private bool _externalDirty;

    /// <summary>
    /// Inline model indices hidden by the gametype filter. Assign, then call <see cref="Invalidate"/>.
    /// </summary>
    public HashSet<int> HiddenSubmodels { get; } = new();

    /// <summary>
    /// The editor's live view filter (backlog F8, F9). The picker and the renderer read the SAME object, which
    /// is what stops the map growing brushes you can click but not see.
    /// </summary>
    public VmapVisibility? Visibility { get; set; }

    /// <summary>Geometry version this cache was built for; -1 when never built.</summary>
    public int Version { get; private set; } = -1;

    /// <summary>The cached brushes, for consumers that want the windings directly (e.g. wireframe drawing).</summary>
    public IReadOnlyList<Entry> Entries => _entries;

    /// <summary>
    /// Bind the active <see cref="VmapEditSession"/> so small brush-only edits (1–16 creates, in-place moves/drags,
    /// or tail undos) patch <see cref="Entries"/>, flat bounds, and the cell grid in O(k) instead of hashing all
    /// brushes on every edit. Callers that mutate the bound document directly outside <paramref name="session"/>
    /// must invoke <see cref="NotifyExternalMutation"/> (or <see cref="Invalidate"/>); middle removals, patch/entity
    /// edits, and visibility changes transparently fall back to a full scan.
    /// </summary>
    // Incremental idle warmup state: populates PickIndex across 1.5 ms frames while Tool == None on huge maps
    // (e.g. 75k-brush Catharsis) so the first edit/tool pick hits O(k) TryApplyBrushDelta instead of a 158 ms stall.
    private VmapDocument? _warmDoc;
    private int _warmVersion = -1;
    private bool _warmIncludeTools;
    private int _warmHiddenStamp = -1;
    private int _warmVisStamp = -1;
    private int _warmBrushCount = -1;
    private int _warmPatchCount = -1;
    private int _warmEntityCount = -1;
    private int _warmPhase;
    private int _warmCursor;
    private uint _warmSessionGeomVersion;
    private List<Entry> _warmEntries = new();
    private readonly List<(VmapBrush Brush, ulong Hash, Entry? Entry)> _warmCacheRecords = new();
    private List<PatchEntry> _warmPatches = new();
    private Dictionary<VmapPatch, (ulong PatchHash, PatchEntry? Entry)>? _warmPatchCache;
    private List<EntityEntry> _warmEntities = new();
    private float[]? _warmBrushBounds;
    private Dictionary<int, int>? _warmBrushIdToEntryIndex;
    private bool _warmUniqueIds = true;

    private void ResetWarmup()
    {
        _warmDoc = null;
        _warmVersion = -1;
        _warmBrushCount = -1;
        _warmPatchCount = -1;
        _warmEntityCount = -1;
        _warmPhase = 0;
        _warmCursor = 0;
        _warmEntries.Clear();
        _warmCacheRecords.Clear();
        _warmPatches.Clear();
        _warmPatchCache = null;
        _warmEntities.Clear();
        _warmBrushBounds = null;
        _warmBrushIdToEntryIndex = null;
        _warmUniqueIds = true;
    }

    public void BindSession(VmapEditSession? session)
    {
        if (ReferenceEquals(_boundSession, session))
            return;
        if (_boundSession is not null)
            _boundSession.GeometryDelta -= OnSessionGeometryDelta;
        _boundSession = session;
        if (_boundSession is not null)
            _boundSession.GeometryDelta += OnSessionGeometryDelta;
        _deltaReady = false;
        _deltaNeedsFull = true;
        _deltaBrushIds.Clear();
        ResetWarmup();
    }

    private void OnSessionGeometryDelta(IReadOnlyCollection<int> touchedBrushIds, bool patchesOrEntitiesTouched, bool requiresFullRebuild)
    {
        ResetWarmup();
        if (!_deltaReady || _deltaNeedsFull || patchesOrEntitiesTouched || requiresFullRebuild)
        {
            _deltaNeedsFull = true;
            _deltaBrushIds.Clear();
            return;
        }
        foreach (int id in touchedBrushIds)
        {
            _deltaBrushIds.Add(id);
            if (_deltaBrushIds.Count > 16)
            {
                _deltaNeedsFull = true;
                _deltaBrushIds.Clear();
                return;
            }
        }
    }

    private bool IsBrushVisibleForIndex(VmapBrush brush, bool includeToolBrushes)
    {
        if (brush.IsToolBrush && !includeToolBrushes)
            return false;
        if (brush.SubmodelIndex != 0 && HiddenSubmodels.Contains(brush.SubmodelIndex))
            return false;
        if (Visibility is { } vis && !vis.IsBrushVisible(brush))
            return false;
        return true;
    }

    private bool TryApplyBrushDelta(VmapDocument doc, int version, bool includeToolBrushes)
    {
        int newBrushCount = doc.Brushes.Count;
        // Sanity-check untouched anchor brushes against out-of-band direct document mutations mixed with a
        // session edit before EnsureBuilt().
        if (_lastDocBrushCount > 0 && newBrushCount >= _lastDocBrushCount)
        {
            if (_lastFirstDocBrush is not null && !_deltaBrushIds.Contains(_lastFirstDocBrush.Id)
                && (!ReferenceEquals(doc.Brushes[0], _lastFirstDocBrush) || _lastFirstDocBrush.ComputePlaneHash() != _lastFirstDocHash))
                return false;
            int midIdx = _lastDocBrushCount >> 1;
            if (_lastMidDocBrush is not null && !_deltaBrushIds.Contains(_lastMidDocBrush.Id)
                && (!ReferenceEquals(doc.Brushes[midIdx], _lastMidDocBrush) || _lastMidDocBrush.ComputePlaneHash() != _lastMidDocHash))
                return false;
            int tailIdx = _lastDocBrushCount - 1;
            if (_lastTailDocBrush is not null && !_deltaBrushIds.Contains(_lastTailDocBrush.Id)
                && (!ReferenceEquals(doc.Brushes[tailIdx], _lastTailDocBrush) || _lastTailDocBrush.ComputePlaneHash() != _lastTailDocHash))
                return false;
        }
        // Every brush appended at the tail since our last build must be accounted for in _deltaBrushIds,
        // so out-of-band mutations never slip past the fast path and tail order matches doc.Brushes verbatim.
        var tailAppends = new List<(VmapBrush Brush, ulong Hash, Entry? Entry)>();
        if (newBrushCount > _lastDocBrushCount)
        {
            for (int j = _lastDocBrushCount; j < newBrushCount; j++)
            {
                VmapBrush tb = doc.Brushes[j];
                if (!_deltaBrushIds.Contains(tb.Id) || _brushIdToEntryIndex.ContainsKey(tb.Id))
                    return false;
                if (IsBrushVisibleForIndex(tb, includeToolBrushes))
                {
                    ulong h = tb.ComputePlaneHash();
                    tailAppends.Add((tb, h, BuildBrushEntry(tb)));
                }
            }
        }

        var inPlaceUpdates = new List<(int EntryIdx, VmapBrush Brush, ulong Hash, Entry Entry)>();
        var entryRemovals = new List<int>();
        int removedFromDoc = 0;

        foreach (int id in _deltaBrushIds)
        {
            bool hadEntry = _brushIdToEntryIndex.TryGetValue(id, out int entryIdx);
            // O(1) fast check for single-brush tail pop (visible OR hidden brush on Undo of CreateBoxBrushOp):
            // avoid calling doc.FindBrush(id) on a known-removed tail brush, which would otherwise trigger
            // FindBrush's linear negative-miss safety scan over all brushes.
            if (newBrushCount == _lastDocBrushCount - 1
                && _deltaBrushIds.Count == 1
                && _lastTailDocBrush is not null
                && _lastTailDocBrush.Id == id
                && (!hadEntry || ((uint)entryIdx < (uint)_entries.Count && ReferenceEquals(_lastTailDocBrush, _entries[entryIdx].Brush)))
                && (newBrushCount == 0 || !ReferenceEquals(doc.Brushes[newBrushCount - 1], _lastTailDocBrush)))
            {
                removedFromDoc++;
                if (hadEntry)
                    entryRemovals.Add(entryIdx);
                continue;
            }

            VmapBrush? live = doc.FindBrush(id);
            if (live is null)
            {
                removedFromDoc++;
                if (hadEntry)
                    entryRemovals.Add(entryIdx);
                continue;
            }

            bool visible = IsBrushVisibleForIndex(live, includeToolBrushes);
            if (hadEntry)
            {
                if ((uint)entryIdx >= (uint)_entries.Count || !ReferenceEquals(_entries[entryIdx].Brush, live))
                    return false;
                if (!visible)
                {
                    entryRemovals.Add(entryIdx);
                }
                else
                {
                    Entry? rebuilt = BuildBrushEntry(live);
                    if (rebuilt is null)
                        entryRemovals.Add(entryIdx);
                    else
                        inPlaceUpdates.Add((entryIdx, live, live.ComputePlaneHash(), rebuilt));
                }
            }
            else if (visible)
            {
                // Newly visible brush must be one of the tail appends we already validated above (otherwise
                // an interior hidden/degenerate brush became visible and needs document-order insertion).
                bool isTail = false;
                for (int t = 0; t < tailAppends.Count; t++)
                {
                    if (ReferenceEquals(tailAppends[t].Brush, live))
                    {
                        isTail = true;
                        break;
                    }
                }
                if (!isTail)
                    return false;
            }
        }

        // Verify the total brush list count moved strictly by tail appends minus accounted removals.
        int addedToDoc = Math.Max(0, newBrushCount - _lastDocBrushCount);
        if (newBrushCount != _lastDocBrushCount + addedToDoc - removedFromDoc)
            return false;

        // If removing from _entries, removals must form a contiguous suffix at the tail (with no simultaneous
        // appends), preserving exact document order and existing VmapCellGrid item indices.
        if (entryRemovals.Count > 0)
        {
            if (tailAppends.Count > 0)
                return false;
            entryRemovals.Sort();
            int expectedStart = _entries.Count - entryRemovals.Count;
            for (int r = 0; r < entryRemovals.Count; r++)
            {
                if (entryRemovals[r] != expectedStart + r)
                    return false;
            }
        }

        // All invariants verified — apply mutations atomically in O(k).
        _gridChangedScratch.Clear();

        for (int r = entryRemovals.Count - 1; r >= 0; r--)
        {
            int idx = entryRemovals[r];
            VmapBrush oldBrush = _entries[idx].Brush;
            _entries.RemoveAt(idx);
            _brushIdToEntryIndex.Remove(oldBrush.Id);
            _brushCache.Remove(oldBrush);
        }

        for (int u = 0; u < inPlaceUpdates.Count; u++)
        {
            (int idx, VmapBrush b, ulong h, Entry e) = inPlaceUpdates[u];
            _entries[idx] = e;
            _brushCache[b] = (h, e, _brushCacheEpoch);
            if (_gridChangedScratch.Count <= 16)
                _gridChangedScratch.Add(idx);
        }

        for (int t = 0; t < tailAppends.Count; t++)
        {
            (VmapBrush b, ulong h, Entry? e) = tailAppends[t];
            _brushCache[b] = (h, e, _brushCacheEpoch);
            if (e is null)
                continue;
            int idx = _entries.Count;
            _entries.Add(e);
            _brushIdToEntryIndex[b.Id] = idx;
            if (_gridChangedScratch.Count <= 16)
                _gridChangedScratch.Add(idx);
        }

        int needBounds = _entries.Count * 6;
        if (_brushBounds.Length < needBounds)
        {
            int grown = Math.Max(needBounds, Math.Max(_brushBounds.Length * 2, 1024));
            var next = new float[grown];
            Array.Copy(_brushBounds, next, Math.Min(_brushBounds.Length, needBounds));
            _brushBounds = next;
        }
        for (int k = 0; k < _gridChangedScratch.Count; k++)
        {
            int idx = _gridChangedScratch[k];
            if ((uint)idx >= (uint)_entries.Count)
                continue;
            Entry e = _entries[idx];
            int b = idx * 6;
            _brushBounds[b] = e.Mins.X;
            _brushBounds[b + 1] = e.Mins.Y;
            _brushBounds[b + 2] = e.Mins.Z;
            _brushBounds[b + 3] = e.Maxs.X;
            _brushBounds[b + 4] = e.Maxs.Y;
            _brushBounds[b + 5] = e.Maxs.Z;
        }

        if (_brushGrid.Built)
        {
            if (_gridChangedScratch.Count > 16 || !_brushGrid.TryPatchIncremental(_entries.Count, _gridChangedScratch))
                _brushGrid.Reset();
        }
        _gridChangedScratch.Clear();
        _deltaBrushIds.Clear();
        _deltaNeedsFull = false;
        _syncedSessionGeomVersion = _boundSession!.GeometryVersion;
        _lastDocBrushCount = doc.Brushes.Count;
        _lastDocPatchCount = doc.Patches.Count;
        _lastDocEntityCount = doc.Entities.Count;
        CaptureDocBrushAnchors(doc);
        Version = version;
        return true;
    }

    private void CaptureDocBrushAnchors(VmapDocument doc)
    {
        int n = doc.Brushes.Count;
        if (n <= 0)
        {
            _lastFirstDocBrush = _lastMidDocBrush = _lastTailDocBrush = null;
            _lastFirstDocHash = _lastMidDocHash = _lastTailDocHash = 0;
            return;
        }
        _lastFirstDocBrush = doc.Brushes[0];
        _lastMidDocBrush = doc.Brushes[n >> 1];
        _lastTailDocBrush = doc.Brushes[n - 1];
        _lastFirstDocHash = _lastFirstDocBrush.ComputePlaneHash();
        _lastMidDocHash = _lastMidDocBrush.ComputePlaneHash();
        _lastTailDocHash = _lastTailDocBrush.ComputePlaneHash();
    }

    /// <summary>Rebuild if the document or version changed. Cheap no-op when already current.</summary>
    /// <param name="includeToolBrushes">
    /// Include q3map2 tool brushes (hint/skip/clip/trigger/caulk). Off by default: they are scaffolding rather
    /// than architecture, and they sit in front of the geometry you actually want to grab.
    /// </param>
    /// <summary>
    /// Incrementally pre-warm the brush entries across bounded frame slices (~1.5 ms/frame) while the editor
    /// sits idle (e.g. <c>Tool == EditorTool.None</c> after opening a 75k-brush map). Returns <c>true</c> once
    /// the index is live and up to date; <c>false</c> while more slices remain.
    /// </summary>
    public bool StepIncrementalWarmup(
        VmapDocument doc,
        int version,
        bool includeToolBrushes = false,
        int brushBudget = 2048,
        double maxMillis = 1.5)
    {
        ArgumentNullException.ThrowIfNull(doc);
        int visStamp = Visibility?.Version ?? 0;
        if (!_externalDirty && Version == version && ReferenceEquals(_doc, doc) && _includedTools == includeToolBrushes
            && _hiddenStamp == HiddenSubmodels.Count && _visStamp == visStamp)
        {
            ResetWarmup();
            return true;
        }

        long startTicks = maxMillis > 0.0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
        long budgetTicks = maxMillis > 0.0
            ? (long)(maxMillis * System.Diagnostics.Stopwatch.Frequency / 1000.0)
            : long.MaxValue;

        // O(k) fast path for small brush edits (e.g. create/undo/redo/drag): patch the live pick index
        // in place instead of throwing away and re-warming all 75,000 brushes across dozens of frames.
        // Respect brushBudget and latch _deltaNeedsFull on failure so subsequent warmup slices for the
        // same revision never repeat a failed delta scan.
        int maxDeltaCount = Math.Min(16, Math.Max(1, brushBudget));
        if (_deltaReady && !_deltaNeedsFull
            && _boundSession is not null
            && ReferenceEquals(_boundSession.Document, doc)
            && ReferenceEquals(_doc, doc)
            && _includedTools == includeToolBrushes
            && _hiddenStamp == HiddenSubmodels.Count
            && _visStamp == visStamp
            && _boundSession.GeometryVersion != _syncedSessionGeomVersion
            && doc.Patches.Count == _lastDocPatchCount
            && doc.Entities.Count == _lastDocEntityCount
            && _deltaBrushIds.Count > 0 && _deltaBrushIds.Count <= maxDeltaCount)
        {
            if (TryApplyBrushDelta(doc, version, includeToolBrushes))
            {
                ResetWarmup();
                return true;
            }
            _deltaNeedsFull = true;
        }

        int brushCount = doc.Brushes.Count;
        int patchCount = doc.Patches.Count;
        int entityCount = doc.Entities.Count;
        uint sessionGeomVer = _boundSession is not null && ReferenceEquals(_boundSession.Document, doc)
            ? _boundSession.GeometryVersion
            : 0u;
        if (!ReferenceEquals(_warmDoc, doc)
            || _warmVersion != version
            || _warmIncludeTools != includeToolBrushes
            || _warmHiddenStamp != HiddenSubmodels.Count
            || _warmVisStamp != visStamp
            || _warmBrushCount != brushCount
            || _warmPatchCount != patchCount
            || _warmEntityCount != entityCount
            || _warmSessionGeomVersion != sessionGeomVer)
        {
            ResetWarmup();
            _warmDoc = doc;
            _warmVersion = version;
            _warmIncludeTools = includeToolBrushes;
            _warmHiddenStamp = HiddenSubmodels.Count;
            _warmVisStamp = visStamp;
            _warmBrushCount = brushCount;
            _warmPatchCount = patchCount;
            _warmEntityCount = entityCount;
            _warmSessionGeomVersion = sessionGeomVer;
            if (_warmEntries.Capacity < brushCount)
                _warmEntries.Capacity = brushCount;
            if (_warmCacheRecords.Capacity < brushCount)
                _warmCacheRecords.Capacity = brushCount;
        }

        bool sameDoc = ReferenceEquals(_doc, doc);

        // Phase 0: incrementally filter & compute brush bounds.
        if (_warmPhase == 0)
        {
            int end = Math.Min(brushCount, _warmCursor + Math.Max(1, brushBudget));
            int processed = 0;
            int actualEnd = _warmCursor;
            bool hasPrev = sameDoc && _brushCache.Count > 0;
            for (int i = _warmCursor; i < end; i++)
            {
                actualEnd = i + 1;
                processed++;
                VmapBrush brush = doc.Brushes[i];
                if (IsBrushVisibleForIndex(brush, includeToolBrushes))
                {
                    ulong hash = brush.ComputePlaneHash();
                    Entry? entry = null;
                    bool hit = false;
                    if (hasPrev && _brushCache.TryGetValue(brush, out var prev) && prev.PlaneHash == hash)
                    {
                        entry = prev.Entry;
                        hit = true;
                    }
                    if (!hit)
                        entry = BuildBrushEntry(brush);
                    _warmCacheRecords.Add((brush, hash, entry));
                    if (entry is not null)
                        _warmEntries.Add(entry);
                }
                if ((processed & 255) == 0 && processed >= 256
                    && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                    break;
            }
            _warmCursor = actualEnd;
            if (_warmCursor < brushCount)
                return false;
            _warmPhase = 1;
            _warmCursor = 0;
            _warmPatchCache = new Dictionary<VmapPatch, (ulong, PatchEntry?)>(patchCount, ReferenceEqualityComparer.Instance);
            if (budgetTicks < long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                return false;
        }

        // Phase 1: incrementally tessellate Bezier patches within the same frame budget.
        if (_warmPhase == 1)
        {
            var nextPatchCache = _warmPatchCache!;
            int processed = 0;
            int actualEnd = _warmCursor;
            for (int i = _warmCursor; i < patchCount; i++)
            {
                if (processed > 0 && budgetTicks < long.MaxValue
                    && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                    break;
                actualEnd = i + 1;
                processed++;
                VmapPatch patch = doc.Patches[i];
                if (!patch.IsValid)
                    continue;
                if (Visibility is { } patchVis && !patchVis.IsPatchVisible(patch))
                    continue;

                ulong pHash = ComputePatchHash(patch);
                if (_patchCache.TryGetValue(patch, out var cachedPatch) && cachedPatch.PatchHash == pHash)
                {
                    nextPatchCache[patch] = cachedPatch;
                    if (cachedPatch.Entry is not null)
                        _warmPatches.Add(cachedPatch.Entry);
                    continue;
                }

                PatchEntry? builtPatch = BuildPatchEntry(patch);
                nextPatchCache[patch] = (pHash, builtPatch);
                if (builtPatch is not null)
                    _warmPatches.Add(builtPatch);
            }
            _warmCursor = actualEnd;
            if (_warmCursor < patchCount)
                return false;
            _warmPhase = 2;
            _warmCursor = 0;
            if (budgetTicks < long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                return false;
        }

        // Phase 2: incrementally collect point-entity boxes.
        if (_warmPhase == 2)
        {
            int processed = 0;
            int actualEnd = _warmCursor;
            for (int i = _warmCursor; i < entityCount; i++)
            {
                actualEnd = i + 1;
                processed++;
                VmapEntity ent = doc.Entities[i];
                if (ent.IsBrushEntity)
                    continue;
                if (string.Equals(ent.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (Visibility is { } entVis && !entVis.IsEntityVisible(ent))
                    continue;
                EntityClassDef def = Defs?.GetOrPlaceholder(ent.ClassName)
                    ?? new EntityClassDef { Name = ent.ClassName };
                Vector3 origin = ent.Origin();
                _warmEntities.Add(new EntityEntry
                {
                    Entity = ent,
                    Mins = origin + def.DrawMins,
                    Maxs = origin + def.DrawMaxs,
                });
                if ((processed & 255) == 0 && processed >= 256
                    && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                    break;
            }
            _warmCursor = actualEnd;
            if (_warmCursor < entityCount)
                return false;
            _warmPhase = 3;
            _warmCursor = 0;
            // Give the final dictionary/bounds commit its own fresh frame slice so we never stack work on the same frame.
            if (budgetTicks < long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                return false;
        }

        // Phase 3: incrementally populate _brushCache and _brushIdToEntryIndex before committing.
        if (_warmPhase == 3)
        {
            if (_warmCursor == 0)
            {
                _brushCache.Clear();
                _brushCache.EnsureCapacity(_warmCacheRecords.Count);
                uint epoch = ++_brushCacheEpoch;
                if (epoch == 0)
                    _brushCacheEpoch = 1;
            }
            uint curEpoch = _brushCacheEpoch;
            int recCount = _warmCacheRecords.Count;
            int end = Math.Min(recCount, _warmCursor + Math.Max(1, brushBudget * 2));
            int processed = 0;
            int actualEnd = _warmCursor;
            for (int i = _warmCursor; i < end; i++)
            {
                actualEnd = i + 1;
                processed++;
                (VmapBrush b, ulong h, Entry? e) = _warmCacheRecords[i];
                _brushCache[b] = (h, e, curEpoch);
                if ((processed & 511) == 0 && processed >= 512
                    && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                    break;
            }
            _warmCursor = actualEnd;
            if (_warmCursor < recCount)
                return false;
            _warmPhase = 4;
            _warmCursor = 0;
            if (budgetTicks < long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                return false;
        }

        // Phase 4: incrementally flatten brush bounds into _warmBrushBounds within the frame budget.
        if (_warmPhase == 4)
        {
            int entryCount = _warmEntries.Count;
            if (_warmBrushBounds is null)
                _warmBrushBounds = new float[entryCount * 6 + 256 * 6];
            float[] flat = _warmBrushBounds;
            int processed = 0;
            int actualEnd = _warmCursor;
            for (int i = _warmCursor; i < entryCount; i++)
            {
                actualEnd = i + 1;
                processed++;
                Entry e = _warmEntries[i];
                int b = i * 6;
                flat[b] = e.Mins.X;
                flat[b + 1] = e.Mins.Y;
                flat[b + 2] = e.Mins.Z;
                flat[b + 3] = e.Maxs.X;
                flat[b + 4] = e.Maxs.Y;
                flat[b + 5] = e.Maxs.Z;
                if ((processed & 511) == 0 && processed >= 512
                    && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                    break;
            }
            _warmCursor = actualEnd;
            if (_warmCursor < entryCount)
                return false;
            _warmPhase = 5;
            _warmCursor = 0;
            _warmBrushIdToEntryIndex = new Dictionary<int, int>(entryCount);
            _warmUniqueIds = true;
            if (budgetTicks < long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                return false;
        }

        // Phase 5: incrementally populate the brush-ID lookup dictionary within the frame budget.
        if (_warmPhase == 5)
        {
            int entryCount = _warmEntries.Count;
            Dictionary<int, int> idMap = _warmBrushIdToEntryIndex ??= new Dictionary<int, int>(entryCount);
            int processed = 0;
            int actualEnd = _warmCursor;
            for (int i = _warmCursor; i < entryCount; i++)
            {
                actualEnd = i + 1;
                processed++;
                if (!idMap.TryAdd(_warmEntries[i].Brush.Id, i))
                    _warmUniqueIds = false;
                if ((processed & 511) == 0 && processed >= 512
                    && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                    break;
            }
            _warmCursor = actualEnd;
            if (_warmCursor < entryCount)
                return false;
            _warmPhase = 6;
            _warmCursor = 0;
            if (budgetTicks < long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                return false;
        }

        // Phase 6: O(1) swap of pre-built lists, flattened bounds, and ID dictionary.
        _includedTools = includeToolBrushes;
        _hiddenStamp = HiddenSubmodels.Count;
        _visStamp = visStamp;
        _doc = doc;
        Version = version;

        _entries = _warmEntries;
        _warmEntries = new List<Entry>();
        _patches = _warmPatches;
        _warmPatches = new List<PatchEntry>();
        _patchCache = _warmPatchCache ?? new Dictionary<VmapPatch, (ulong, PatchEntry?)>(0, ReferenceEqualityComparer.Instance);
        _entities = _warmEntities;
        _warmEntities = new List<EntityEntry>();
        _brushBounds = _warmBrushBounds ?? Array.Empty<float>();
        _brushIdToEntryIndex = _warmBrushIdToEntryIndex ?? new Dictionary<int, int>(0);
        bool uniqueIds = _warmUniqueIds;
        ResetWarmup();

        _patchBounds = FlattenPatchBounds(_patchBounds, _patches);
        _brushGrid.Reset();
        _gridChangedScratch.Clear();
        _patchGrid.Reset();
        _lastDocBrushCount = doc.Brushes.Count;
        _lastDocPatchCount = doc.Patches.Count;
        _lastDocEntityCount = doc.Entities.Count;
        CaptureDocBrushAnchors(doc);
        _deltaBrushIds.Clear();
        _deltaNeedsFull = false;
        _externalDirty = false;
        if (uniqueIds && _boundSession is not null && ReferenceEquals(_boundSession.Document, doc))
        {
            _syncedSessionGeomVersion = _boundSession.GeometryVersion;
            _deltaReady = true;
        }
        else
        {
            _deltaReady = false;
        }
        return true;
    }

    public void EnsureBuilt(VmapDocument doc, int version, bool includeToolBrushes = false)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ResetWarmup();
        // The submodel stamp is a COUNT, so swapping one hidden submodel for another of the same set size
        // would reuse a stale index. The visibility object carries a monotonic version instead, which is why
        // it is the one new axes key on.
        int visStamp = Visibility?.Version ?? 0;
        if (!_externalDirty && Version == version && ReferenceEquals(_doc, doc) && _includedTools == includeToolBrushes
            && _hiddenStamp == HiddenSubmodels.Count && _visStamp == visStamp)
            return;

        if (_deltaReady && !_deltaNeedsFull
            && _boundSession is not null
            && ReferenceEquals(_boundSession.Document, doc)
            && ReferenceEquals(_doc, doc)
            && _includedTools == includeToolBrushes
            && _hiddenStamp == HiddenSubmodels.Count
            && _visStamp == visStamp
            && _boundSession.GeometryVersion != _syncedSessionGeomVersion
            && doc.Patches.Count == _lastDocPatchCount
            && doc.Entities.Count == _lastDocEntityCount
            && _deltaBrushIds.Count > 0 && _deltaBrushIds.Count <= 16
            && TryApplyBrushDelta(doc, version, includeToolBrushes))
        {
            return;
        }

        bool sameDoc = ReferenceEquals(_doc, doc);
        bool canPatchGrid = sameDoc && _brushGrid.Built
            && _includedTools == includeToolBrushes
            && _hiddenStamp == HiddenSubmodels.Count
            && _visStamp == visStamp;
        _includedTools = includeToolBrushes;
        _hiddenStamp = HiddenSubmodels.Count;
        _visStamp = visStamp;

        if (!sameDoc)
            _brushCache.Clear();

        if (!canPatchGrid)
            _entries.Clear();
        _patches.Clear();
        _entities.Clear();
        _doc = doc;
        Version = version;

        _visibleBrushesScratch.Clear();
        if (_visibleBrushesScratch.Capacity < doc.Brushes.Count)
            _visibleBrushesScratch.Capacity = doc.Brushes.Count;
        foreach (VmapBrush brush in doc.Brushes)
        {
            if (brush.IsToolBrush && !includeToolBrushes)
                continue;
            // Geometry belonging to an inline model the current gametype filter hides (e.g. a CTF-only
            // func_wall while editing for deathmatch). Hidden, never discarded.
            if (brush.SubmodelIndex != 0 && HiddenSubmodels.Contains(brush.SubmodelIndex))
                continue;
            if (Visibility is { } vis && !vis.IsBrushVisible(brush))
                continue;   // hidden, out of region, or in a hidden group: not clickable either

            _visibleBrushesScratch.Add(brush);
        }

        int visibleCount = _visibleBrushesScratch.Count;
        if (_builtScratch.Length < visibleCount)
            _builtScratch = new (ulong Hash, Entry? Entry)[Math.Max(visibleCount, _builtScratch.Length * 2)];
        _toBuildScratch.Clear();
        uint epoch = ++_brushCacheEpoch;
        if (epoch == 0)
        {
            _brushCache.Clear();
            epoch = ++_brushCacheEpoch;
        }
        bool hasPrev = sameDoc && _brushCache.Count > 0;
        for (int i = 0; i < visibleCount; i++)
        {
            VmapBrush brush = _visibleBrushesScratch[i];
            ulong hash = brush.ComputePlaneHash();
            if (hasPrev)
            {
                ref var cachedRef = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(_brushCache, brush);
                if (!System.Runtime.CompilerServices.Unsafe.IsNullRef(ref cachedRef) && cachedRef.PlaneHash == hash)
                {
                    _builtScratch[i] = (hash, cachedRef.Entry);
                    cachedRef.Epoch = epoch;
                    continue;
                }
            }
            _builtScratch[i] = (hash, null);
            _toBuildScratch.Add(i);
        }

        if (_toBuildScratch.Count >= 64)
        {
            Parallel.For(0, _toBuildScratch.Count, k =>
            {
                int i = _toBuildScratch[k];
                _builtScratch[i] = (_builtScratch[i].Hash, BuildBrushEntry(_visibleBrushesScratch[i]));
            });
        }
        else
        {
            for (int k = 0; k < _toBuildScratch.Count; k++)
            {
                int i = _toBuildScratch[k];
                _builtScratch[i] = (_builtScratch[i].Hash, BuildBrushEntry(_visibleBrushesScratch[i]));
            }
        }

        for (int k = 0; k < _toBuildScratch.Count; k++)
        {
            int i = _toBuildScratch[k];
            _brushCache[_visibleBrushesScratch[i]] = (_builtScratch[i].Hash, _builtScratch[i].Entry, epoch);
        }

        if (_entries.Capacity < visibleCount)
            _entries.Capacity = visibleCount;
        _gridChangedScratch.Clear();
        int newEntryCount = 0;
        for (int i = 0; i < visibleCount; i++)
        {
            Entry? entry = _builtScratch[i].Entry;
            if (entry is null)
                continue;
            if (canPatchGrid && newEntryCount < _entries.Count)
            {
                if (!ReferenceEquals(_entries[newEntryCount], entry))
                {
                    if (_gridChangedScratch.Count <= 16)
                        _gridChangedScratch.Add(newEntryCount);
                    _entries[newEntryCount] = entry;
                }
            }
            else
            {
                if (canPatchGrid && _gridChangedScratch.Count <= 16)
                    _gridChangedScratch.Add(newEntryCount);
                _entries.Add(entry);
            }
            newEntryCount++;
        }
        if (newEntryCount < _entries.Count)
            _entries.RemoveRange(newEntryCount, _entries.Count - newEntryCount);
        Array.Clear(_builtScratch, 0, visibleCount);
        _visibleBrushesScratch.Clear();
        _toBuildScratch.Clear();

        // Periodically prune deleted/hidden brushes from _brushCache without reallocating the table on every edit.
        if (_brushCache.Count > visibleCount + Math.Max(256, visibleCount >> 2))
        {
            var dead = new List<VmapBrush>(_brushCache.Count - visibleCount);
            foreach (KeyValuePair<VmapBrush, (ulong PlaneHash, Entry? Entry, uint Epoch)> kv in _brushCache)
                if (kv.Value.Epoch != epoch)
                    dead.Add(kv.Key);
            for (int i = 0; i < dead.Count; i++)
                _brushCache.Remove(dead[i]);
        }

        RebuildPatchesEntitiesAndFinalize(doc, canPatchGrid);
    }

    private static PatchEntry? BuildPatchEntry(VmapPatch patch)
    {
        var single = new VmapDocument();
        single.Patches.Add(patch);
        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(single, includeSky: true);

        var tris = new List<Vector3>(256);
        var pmins = new Vector3(float.MaxValue);
        var pmaxs = new Vector3(float.MinValue);
        foreach (VmapSurface surf in surfaces)
        {
            foreach (int idx in surf.Indices)
            {
                Vector3 v = surf.Positions[idx];
                tris.Add(v);
                pmins = Vector3.Min(pmins, v);
                pmaxs = Vector3.Max(pmaxs, v);
            }
        }
        return tris.Count < 3
            ? null
            : new PatchEntry { Patch = patch, Mins = pmins, Maxs = pmaxs, Triangles = tris.ToArray() };
    }

    private void RebuildPatchesEntitiesAndFinalize(VmapDocument doc, bool canPatchGrid)
    {
        _patches.Clear();
        _entities.Clear();

        // Patches are tessellated once and cached per (patch reference, control-point hash) so brush edits
        // never re-tessellate unchanged Bezier patches serially on the main thread.
        var nextPatchCache = new Dictionary<VmapPatch, (ulong, PatchEntry?)>(doc.Patches.Count, ReferenceEqualityComparer.Instance);
        foreach (VmapPatch patch in doc.Patches)
        {
            if (!patch.IsValid)
                continue;
            if (Visibility is { } patchVis && !patchVis.IsPatchVisible(patch))
                continue;

            ulong pHash = ComputePatchHash(patch);
            if (_patchCache.TryGetValue(patch, out var cachedPatch) && cachedPatch.PatchHash == pHash)
            {
                nextPatchCache[patch] = cachedPatch;
                if (cachedPatch.Entry is not null)
                    _patches.Add(cachedPatch.Entry);
                continue;
            }

            PatchEntry? builtPatch = BuildPatchEntry(patch);
            nextPatchCache[patch] = (pHash, builtPatch);
            if (builtPatch is not null)
                _patches.Add(builtPatch);
        }
        _patchCache = nextPatchCache;

        // Point entities, boxed from their class descriptor. A brush entity is deliberately skipped: it has no
        // origin, and its geometry is already pickable through the brush index — giving it a second, invisible
        // box would mean clicking a door sometimes grabbed the door and sometimes a phantom volume around it.
        foreach (VmapEntity ent in doc.Entities)
        {
            if (ent.IsBrushEntity)
                continue;
            if (string.Equals(ent.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                continue;   // worldspawn is the map itself, not something you click
            if (Visibility is { } entVis && !entVis.IsEntityVisible(ent))
                continue;

            EntityClassDef def = Defs?.GetOrPlaceholder(ent.ClassName)
                ?? new EntityClassDef { Name = ent.ClassName };
            Vector3 origin = ent.Origin();
            _entities.Add(new EntityEntry
            {
                Entity = ent,
                Mins = origin + def.DrawMins,
                Maxs = origin + def.DrawMaxs,
            });
        }

        FinalizeBoundsAndDelta(doc, canPatchGrid);
    }

    private void FinalizeBoundsAndDelta(VmapDocument doc, bool canPatchGrid)
    {

        if (canPatchGrid && _gridChangedScratch.Count <= 16
            && _entries.Count * 6 <= _brushBounds.Length
            && _brushBounds.Length <= Math.Max(_entries.Count * 12, 1024))
        {
            for (int k = 0; k < _gridChangedScratch.Count; k++)
            {
                int idx = _gridChangedScratch[k];
                if ((uint)idx >= (uint)_entries.Count)
                    continue;
                Entry e = _entries[idx];
                int b = idx * 6;
                _brushBounds[b] = e.Mins.X;
                _brushBounds[b + 1] = e.Mins.Y;
                _brushBounds[b + 2] = e.Mins.Z;
                _brushBounds[b + 3] = e.Maxs.X;
                _brushBounds[b + 4] = e.Maxs.Y;
                _brushBounds[b + 5] = e.Maxs.Z;
            }
        }
        else
        {
            _brushBounds = FlattenBrushBounds(_brushBounds, _entries);
        }
        _patchBounds = FlattenPatchBounds(_patchBounds, _patches);
        if (!canPatchGrid || _gridChangedScratch.Count > 16 || !_brushGrid.TryPatchIncremental(_entries.Count, _gridChangedScratch))
            _brushGrid.Reset();
        _gridChangedScratch.Clear();
        _patchGrid.Reset();

        _brushIdToEntryIndex.Clear();
        _brushIdToEntryIndex.EnsureCapacity(_entries.Count);
        bool uniqueIds = true;
        for (int i = 0; i < _entries.Count; i++)
        {
            if (!_brushIdToEntryIndex.TryAdd(_entries[i].Brush.Id, i))
                uniqueIds = false;
        }
        _lastDocBrushCount = doc.Brushes.Count;
        _lastDocPatchCount = doc.Patches.Count;
        _lastDocEntityCount = doc.Entities.Count;
        CaptureDocBrushAnchors(doc);
        _deltaBrushIds.Clear();
        _deltaNeedsFull = false;
        _externalDirty = false;
        if (uniqueIds && _boundSession is not null && ReferenceEquals(_boundSession.Document, doc))
        {
            _syncedSessionGeomVersion = _boundSession.GeometryVersion;
            _deltaReady = true;
        }
        else
        {
            _deltaReady = false;
        }
    }

    private static float[] FlattenBrushBounds(float[] reuse, List<Entry> entries)
    {
        int count = entries.Count;
        int need = count * 6;
        // Allocate 256 brushes of tail headroom so subsequent CreateBoxBrushOp appends do not reallocate the
        // multi-megabyte flat bounds array on huge maps (e.g. 75k-brush Catharsis).
        int alloc = need + 256 * 6;
        float[] flat = reuse.Length >= need && reuse.Length <= Math.Max(alloc * 2, 2048) ? reuse : new float[alloc];
        for (int i = 0; i < count; i++)
        {
            Entry e = entries[i];
            int b = i * 6;
            flat[b] = e.Mins.X;
            flat[b + 1] = e.Mins.Y;
            flat[b + 2] = e.Mins.Z;
            flat[b + 3] = e.Maxs.X;
            flat[b + 4] = e.Maxs.Y;
            flat[b + 5] = e.Maxs.Z;
        }
        return flat;
    }

    private static float[] FlattenPatchBounds(float[] reuse, List<PatchEntry> patches)
    {
        int count = patches.Count;
        int need = count * 6;
        float[] flat = reuse.Length >= need && reuse.Length <= Math.Max(need * 2, 1024) ? reuse : new float[need];
        for (int i = 0; i < count; i++)
        {
            PatchEntry e = patches[i];
            int b = i * 6;
            flat[b] = e.Mins.X;
            flat[b + 1] = e.Mins.Y;
            flat[b + 2] = e.Mins.Z;
            flat[b + 3] = e.Maxs.X;
            flat[b + 4] = e.Maxs.Y;
            flat[b + 5] = e.Maxs.Z;
        }
        return flat;
    }

    private static ulong ComputePatchHash(VmapPatch patch)
    {
        ulong h = 14695981039346656037UL;
        h = (h ^ (ulong)(uint)patch.Width) * 1099511628211UL;
        h = (h ^ (ulong)(uint)patch.Height) * 1099511628211UL;
        h = (h ^ (ulong)(uint)patch.SurfaceFlags) * 1099511628211UL;
        h = (h ^ (ulong)(uint)patch.ContentFlags) * 1099511628211UL;
        for (int i = 0; i < patch.Controls.Count; i++)
        {
            Vector3 c = patch.Controls[i];
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(c.X)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(c.Y)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(c.Z)) * 1099511628211UL;
        }
        return h;
    }

    private static float[] FlattenBounds(float[] reuse, int count, Func<int, (Vector3 Mins, Vector3 Maxs)> at)
    {
        int need = count * 6;
        float[] flat = reuse.Length >= need && reuse.Length <= Math.Max(need * 2, 1024) ? reuse : new float[need];
        for (int i = 0; i < count; i++)
        {
            (Vector3 mins, Vector3 maxs) = at(i);
            int b = i * 6;
            flat[b] = mins.X;
            flat[b + 1] = mins.Y;
            flat[b + 2] = mins.Z;
            flat[b + 3] = maxs.X;
            flat[b + 4] = maxs.Y;
            flat[b + 5] = maxs.Z;
        }
        return flat;
    }

    private static Entry? BuildBrushEntry(VmapBrush brush)
    {
        if (!VmapWinding.TryGetBounds(brush, out Vector3 mins, out Vector3 maxs))
            return null;
        return new Entry { Brush = brush, Mins = mins, Maxs = maxs };
    }

    /// <summary>Whether this index was built including tool brushes (drives the per-face pick filter too).</summary>
    public bool IncludesToolBrushes => _includedTools;

    /// <summary>Signal that the document was mutated outside the bound <see cref="VmapEditSession"/> so the
    /// next <see cref="EnsureBuilt"/> performs a full scan instead of an incremental delta patch (even if the
    /// caller passes the same <see cref="Version"/>).</summary>
    public void NotifyExternalMutation()
    {
        _externalDirty = true;
        _deltaReady = false;
        _deltaNeedsFull = true;
        _deltaBrushIds.Clear();
        ResetWarmup();
    }

    /// <summary>Force a rebuild on the next <see cref="EnsureBuilt"/> call.</summary>
    public void Invalidate()
    {
        Version = -1;
        NotifyExternalMutation();
    }

    /// <summary>
    /// Slab test: does the ray reach this box within <paramref name="maxDistance"/>? Uses the reciprocal
    /// direction so the per-brush cost is a handful of multiplies — this is what makes rejecting 5400 brushes
    /// cheap enough to do every frame.
    /// </summary>
    internal static bool RayHitsBox(Vector3 origin, Vector3 invDir, Vector3 mins, Vector3 maxs, float maxDistance)
    {
        float t0 = (mins.X - origin.X) * invDir.X;
        float t1 = (maxs.X - origin.X) * invDir.X;
        float tmin = MathF.Min(t0, t1);
        float tmax = MathF.Max(t0, t1);

        t0 = (mins.Y - origin.Y) * invDir.Y;
        t1 = (maxs.Y - origin.Y) * invDir.Y;
        tmin = MathF.Max(tmin, MathF.Min(t0, t1));
        tmax = MathF.Min(tmax, MathF.Max(t0, t1));

        t0 = (mins.Z - origin.Z) * invDir.Z;
        t1 = (maxs.Z - origin.Z) * invDir.Z;
        tmin = MathF.Max(tmin, MathF.Min(t0, t1));
        tmax = MathF.Min(tmax, MathF.Max(t0, t1));

        return tmax >= MathF.Max(tmin, 0f) && tmin <= maxDistance;
    }

    /// <summary>
    /// The same slab test against <see cref="BrushBounds"/>-style flat storage: six floats from
    /// <paramref name="at"/>. Identical maths to <see cref="RayHitsBox"/>, reading contiguous memory.
    /// </summary>
    internal static bool RayHitsFlatBox(Vector3 origin, Vector3 invDir, float[] b, int at, float maxDistance)
    {
        float t0 = (b[at] - origin.X) * invDir.X;
        float t1 = (b[at + 3] - origin.X) * invDir.X;
        float tmin = MathF.Min(t0, t1);
        float tmax = MathF.Max(t0, t1);

        t0 = (b[at + 1] - origin.Y) * invDir.Y;
        t1 = (b[at + 4] - origin.Y) * invDir.Y;
        tmin = MathF.Max(tmin, MathF.Min(t0, t1));
        tmax = MathF.Min(tmax, MathF.Max(t0, t1));

        t0 = (b[at + 2] - origin.Z) * invDir.Z;
        t1 = (b[at + 5] - origin.Z) * invDir.Z;
        tmin = MathF.Max(tmin, MathF.Min(t0, t1));
        tmax = MathF.Min(tmax, MathF.Max(t0, t1));

        return tmax >= MathF.Max(tmin, 0f) && tmin <= maxDistance;
    }

    /// <summary>True when a sphere of <paramref name="radius"/> about <paramref name="p"/> overlaps the box.</summary>
    internal static bool SphereHitsBox(Vector3 p, float radius, Vector3 mins, Vector3 maxs)
    {
        Vector3 closest = Vector3.Clamp(p, mins, maxs);
        return (closest - p).LengthSquared() <= radius * radius;
    }
}

/// <summary>
/// Ray picking against truth geometry, and geometry-to-geometry snapping (design doc §11.4).
///
/// Picking runs against the brush planes, NOT the render mesh: the render mesh is derived and may be
/// spatially re-chunked, merged or (later) replaced by amplified decoration, so picking it would select
/// something that has no stable identity to edit. Going straight to the truth also means a pick can resolve
/// sub-objects — the face you hit, or the edge/vertex near where you hit it — which is what the vertex and
/// edge drags need.
/// </summary>
public static class VmapPicking
{
    /// <summary>
    /// Pick the nearest brush along a ray, resolving to a vertex, an edge or a face.
    ///
    /// Resolution is by SCREEN-SPACE proximity, approximated here as a world-space radius that the caller
    /// scales with distance (<paramref name="grabRadius"/>): a vertex within the radius of the hit point wins,
    /// then an edge, then the face itself. Without that, distant vertices would be unclickably small while
    /// nearby ones would swallow the whole face.
    /// </summary>
    /// <param name="doc">Document to pick against.</param>
    /// <param name="origin">Ray origin (world/Quake space).</param>
    /// <param name="direction">Ray direction; need not be normalized.</param>
    /// <param name="mode">Which sub-object kinds may be returned.</param>
    /// <param name="grabRadius">World-space radius within which a vertex/edge beats the face.</param>
    /// <param name="maxDistance">Ignore hits beyond this range.</param>
    public static VmapPickResult Pick(
        VmapDocument doc,
        Vector3 origin,
        Vector3 direction,
        VmapSelectionKind mode = VmapSelectionKind.Face,
        float grabRadius = 8f,
        float maxDistance = 8192f)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var scratch = new VmapPickIndex();
        scratch.EnsureBuilt(doc, 0);
        return Pick(scratch, origin, direction, mode, grabRadius, maxDistance);
    }

    /// <summary>
    /// The accelerated pick: same result as the document overload, but resolved against a prebuilt
    /// <see cref="VmapPickIndex"/> so a per-frame crosshair query does not rebuild every brush's geometry.
    /// </summary>
    /// <param name="entityFilter">
    /// Which point entities this pick may return. Null accepts them all. The caller supplies the rule rather
    /// than the pick inventing one, because the two rules that exist are the caller's business: the Light tool
    /// takes only lights (backlog T2), and no tool should return an entity whose box is hidden behind a wall
    /// (backlog T1) — clicking something you cannot see is the same bug as drawing it.
    /// </param>
    public static VmapPickResult Pick(
        VmapPickIndex index,
        Vector3 origin,
        Vector3 direction,
        VmapSelectionKind mode = VmapSelectionKind.Face,
        float grabRadius = 8f,
        float maxDistance = 8192f,
        Func<VmapEntity, bool>? entityFilter = null)
    {
        ArgumentNullException.ThrowIfNull(index);

        float dirLen = direction.Length();
        if (dirLen < 1e-6f)
            return VmapPickResult.Miss;
        Vector3 dir = direction / dirLen;

        // A zero component would divide by zero; the large reciprocal makes that axis' slab effectively
        // infinite, which is the correct answer for a ray parallel to it.
        Vector3 invDir = new(
            MathF.Abs(dir.X) > 1e-8f ? 1f / dir.X : 1e30f,
            MathF.Abs(dir.Y) > 1e-8f ? 1f / dir.Y : 1e30f,
            MathF.Abs(dir.Z) > 1e-8f ? 1f / dir.Z : 1e30f);

        VmapPickResult best = VmapPickResult.Miss;
        float bestDistance = maxDistance;
        int bestBrushIndex = int.MaxValue;

        IReadOnlyList<VmapPickIndex.Entry> entries = index.Entries;
        if (entries.Count > 256 && float.IsFinite(maxDistance) && maxDistance > 0f && maxDistance <= 1e6f)
        {
            // Broadphase DDA over VmapCellGrid with exact document-order tie-breaking so Pick() returns
            // bit-identical results to the linear scan while avoiding 75K-brush scans on catharsis.
            List<int> candidates = index.BrushesAlong(origin, origin + dir * maxDistance);
            for (int c = 0; c < candidates.Count; c++)
            {
                int entryIdx = candidates[c];
                VmapPickIndex.Entry entry = entries[entryIdx];
                if (!VmapPickIndex.RayHitsBox(origin, invDir, entry.Mins, entry.Maxs, bestDistance))
                    continue;

                VmapBrush brush = entry.Brush;
                Vector3[][] windings = entry.Windings;
                for (int f = 0; f < windings.Length; f++)
                {
                    Vector3[] w = windings[f];
                    if (w.Length < 3)
                        continue;

                    VmapFace pf = brush.Faces[f];
                    if (!index.IncludesToolBrushes && !IsPickableFace(pf))
                        continue;

                    VmapPlane plane = pf.Plane;
                    float denom = Vector3.Dot(plane.Normal, dir);
                    if (denom >= -1e-6f)
                        continue;

                    float t = (plane.Dist - Vector3.Dot(plane.Normal, origin)) / denom;
                    if (t < 0f || t >= maxDistance || t > bestDistance
                        || (t == bestDistance && (!best.Hit || entryIdx >= bestBrushIndex)))
                        continue;

                    Vector3 point = origin + dir * t;
                    if (!PointInPolygon(w, plane.Normal, point))
                        continue;

                    bestDistance = t;
                    bestBrushIndex = entryIdx;
                    best = new VmapPickResult
                    {
                        Hit = true,
                        Point = point,
                        Distance = t,
                        Normal = plane.Normal,
                        Selection = Resolve(brush, f, w, point, mode, grabRadius),
                    };
                }
            }
        }
        else
        {
            for (int entryIdx = 0; entryIdx < entries.Count; entryIdx++)
            {
                VmapPickIndex.Entry entry = entries[entryIdx];
                // Broadphase: skip the brush entirely unless the ray reaches its box within the current best hit.
                if (!VmapPickIndex.RayHitsBox(origin, invDir, entry.Mins, entry.Maxs, bestDistance))
                    continue;

                VmapBrush brush = entry.Brush;
                Vector3[][] windings = entry.Windings;
                for (int f = 0; f < windings.Length; f++)
                {
                    Vector3[] w = windings[f];
                    if (w.Length < 3)
                        continue;

                    VmapFace pf = brush.Faces[f];

                    // Skip faces that draw NOTHING. The brush-level tool filter is not enough on its own: an
                    // ordinary wall brush still carries caulk/noshader/nodraw sides, and those invisible planes sit
                    // in front of the visible surface, so the crosshair grabs a face that is not there. Only offer
                    // what the mapper can actually see (unless tool geometry was explicitly asked for).
                    if (!index.IncludesToolBrushes && !IsPickableFace(pf))
                        continue;

                    VmapPlane plane = pf.Plane;

                    // Only front faces: a ray leaving the camera should hit the outside of a solid, and skipping
                    // back faces stops a click from selecting the far wall of the room you are standing in.
                    float denom = Vector3.Dot(plane.Normal, dir);
                    if (denom >= -1e-6f)
                        continue;

                    float t = (plane.Dist - Vector3.Dot(plane.Normal, origin)) / denom;
                    if (t < 0f || t >= bestDistance)
                        continue;

                    Vector3 point = origin + dir * t;
                    if (!PointInPolygon(w, plane.Normal, point))
                        continue;

                    bestDistance = t;
                    best = new VmapPickResult
                    {
                        Hit = true,
                        Point = point,
                        Distance = t,
                        Normal = plane.Normal,
                        Selection = Resolve(brush, f, w, point, mode, grabRadius),
                    };
                }
            }
        }

        // --- patches: no plane set to intersect, so test the cached tessellation. Always picked as WHOLE
        // objects regardless of the sub-object tool: a curved surface has no faces or corners to grab.
        foreach (VmapPickIndex.PatchEntry pe in index.Patches)
        {
            if (!VmapPickIndex.RayHitsBox(origin, invDir, pe.Mins, pe.Maxs, bestDistance))
                continue;

            for (int i = 0; i + 2 < pe.Triangles.Length; i += 3)
            {
                if (!RayTriangle(origin, dir, pe.Triangles[i], pe.Triangles[i + 1], pe.Triangles[i + 2],
                        out float t, out Vector3 n) || t < 0f || t >= bestDistance)
                    continue;

                bestDistance = t;
                best = new VmapPickResult
                {
                    Hit = true,
                    Point = origin + dir * t,
                    Distance = t,
                    Normal = n,
                    Selection = VmapSelection.OfPatch(pe.Patch.Id),
                };
            }
        }

        // --- point entities: their descriptor box, and ONLY when the entity tool asked for them.
        //
        // Gated on the mode rather than always tested, because an entity box is a volume floating in the air
        // around a pickup: with it always live, aiming at the floor under a health pack would grab the pack
        // instead of the floor, and the geometry tools would become unusable anywhere a map is furnished.
        if (mode == VmapSelectionKind.Entity)
        {
            foreach (VmapPickIndex.EntityEntry ee in index.Entities)
            {
                if (entityFilter is not null && !entityFilter(ee.Entity))
                    continue;
                if (!RayBoxEntry(origin, dir, invDir, ee.Mins, ee.Maxs, bestDistance, out float t, out Vector3 n))
                    continue;

                bestDistance = t;
                best = new VmapPickResult
                {
                    Hit = true,
                    Point = origin + dir * t,
                    Distance = t,
                    Normal = n,
                    Selection = VmapSelection.OfEntity(ee.Entity.Id),
                };
            }
        }

        return best;
    }

    /// <summary>
    /// Is there solid, VISIBLE geometry between two points? (backlog T1.)
    ///
    /// A BOOLEAN test, not a pick: the first blocker ends it, nothing is sorted, and nothing is allocated. That
    /// is what makes it affordable to run many times a frame, which is what the entity overlay needs — a level
    /// holds hundreds of entities and each one's box has to answer "am I behind a wall" independently.
    ///
    /// "Visible" means the same thing it means to <see cref="Pick"/>: a face that draws nothing (caulk, nodraw,
    /// the common/* shader families) does not block. Without that, every entity inside a caulk shell — which is
    /// most of them, since a Xonotic map's architecture is wrapped in one — would be hidden behind a wall the
    /// editor does not draw.
    ///
    /// Entities are deliberately not tested. One entity's box must never hide another's, or a rack of pickups
    /// would show only its nearest item.
    /// </summary>
    /// <param name="index">Prebuilt geometry cache to test against.</param>
    /// <param name="from">Eye position (world/Quake space).</param>
    /// <param name="to">The point being tested for visibility.</param>
    /// <param name="bias">
    /// Shorten the ray by this much, so a surface the target is sitting ON does not occlude it. An entity box
    /// resting against a floor is the common case, not the exception.
    /// </param>
    public static bool IsOccluded(VmapPickIndex index, Vector3 from, Vector3 to, float bias = 1f)
    {
        ArgumentNullException.ThrowIfNull(index);

        Vector3 seg = to - from;
        float length = seg.Length();
        float reach = length - MathF.Max(0f, bias);
        if (reach <= 0f)
            return false;      // the target is at (or inside) the eye: nothing can be between them

        Vector3 dir = seg / length;
        Vector3 invDir = new(
            MathF.Abs(dir.X) > 1e-8f ? 1f / dir.X : 1e30f,
            MathF.Abs(dir.Y) > 1e-8f ? 1f / dir.Y : 1e30f,
            MathF.Abs(dir.Z) > 1e-8f ? 1f / dir.Z : 1e30f);

        // Narrow to the solids the segment could reach before touching a single winding. A flat slab test over
        // every brush measured 850 µs a ray on catharsis (75,537 of them); the cell walk is what makes a sweep
        // of one ray per entity a per-frame cost rather than a stall.
        float[] brushBounds = index.BrushBounds;
        IReadOnlyList<VmapPickIndex.Entry> entries = index.Entries;
        List<int> brushCandidates = index.BrushesAlong(from, from + dir * reach);
        for (int c = 0; c < brushCandidates.Count; c++)
        {
            int e = brushCandidates[c];
            if (!VmapPickIndex.RayHitsFlatBox(from, invDir, brushBounds, e * 6, reach))
                continue;

            VmapPickIndex.Entry entry = entries[e];
            VmapBrush brush = entry.Brush;
            Vector3[][] windings = entry.Windings;
            for (int f = 0; f < windings.Length; f++)
            {
                Vector3[] w = windings[f];
                if (w.Length < 3)
                    continue;

                VmapFace pf = brush.Faces[f];
                if (!index.IncludesToolBrushes && !IsPickableFace(pf))
                    continue;

                VmapPlane plane = pf.Plane;

                // Front faces only, exactly as Pick does: a ray leaving the eye meets the outside of a solid
                // first, and testing back faces too would make a room's far wall occlude everything in it.
                float denom = Vector3.Dot(plane.Normal, dir);
                if (denom >= -1e-6f)
                    continue;

                float t = (plane.Dist - Vector3.Dot(plane.Normal, from)) / denom;
                if (t < 0f || t >= reach)
                    continue;

                if (PointInPolygon(w, plane.Normal, from + dir * t))
                    return true;
            }
        }

        float[] patchBounds = index.PatchBounds;
        IReadOnlyList<VmapPickIndex.PatchEntry> patches = index.Patches;
        List<int> patchCandidates = index.PatchesAlong(from, from + dir * reach);
        for (int c = 0; c < patchCandidates.Count; c++)
        {
            int p = patchCandidates[c];
            if (!VmapPickIndex.RayHitsFlatBox(from, invDir, patchBounds, p * 6, reach))
                continue;

            Vector3[] tris = patches[p].Triangles;
            for (int i = 0; i + 2 < tris.Length; i += 3)
                if (RayTriangle(from, dir, tris[i], tris[i + 1], tris[i + 2], out float t, out _)
                    && t >= 0f && t < reach)
                    return true;
        }

        return false;
    }

    /// <summary>
    /// Ray against an axis-aligned box, returning the ENTRY distance and the face normal that was crossed.
    ///
    /// The slab test used by the broadphase only answers yes/no within a budget; picking needs the distance to
    /// sort against other candidates and the normal so the hover highlight faces the right way. An eye already
    /// inside the box counts as a hit at zero, which is what lets you grab an entity you are standing in.
    /// </summary>
    internal static bool RayBoxEntry(
        Vector3 origin, Vector3 dir, Vector3 invDir, Vector3 mins, Vector3 maxs, float maxDistance,
        out float distance, out Vector3 normal)
    {
        distance = 0f;
        normal = Vector3.UnitZ;

        float tmin = 0f, tmax = maxDistance;
        int axis = 2;
        float sign = 1f;

        for (int i = 0; i < 3; i++)
        {
            float o = i == 0 ? origin.X : i == 1 ? origin.Y : origin.Z;
            float inv = i == 0 ? invDir.X : i == 1 ? invDir.Y : invDir.Z;
            float lo = i == 0 ? mins.X : i == 1 ? mins.Y : mins.Z;
            float hi = i == 0 ? maxs.X : i == 1 ? maxs.Y : maxs.Z;

            float t1 = (lo - o) * inv;
            float t2 = (hi - o) * inv;
            float near = MathF.Min(t1, t2);
            float far = MathF.Max(t1, t2);

            if (near > tmin)
            {
                tmin = near;
                axis = i;
                sign = t1 > t2 ? 1f : -1f;   // which slab face was crossed
            }
            tmax = MathF.Min(tmax, far);
            if (tmin > tmax)
                return false;
        }

        distance = tmin;
        normal = axis switch
        {
            0 => new Vector3(sign, 0f, 0f),
            1 => new Vector3(0f, sign, 0f),
            _ => new Vector3(0f, 0f, sign),
        };
        return true;
    }

    /// <summary>
    /// Möller–Trumbore ray/triangle intersection. Two-sided: a patch is a surface, not a solid, and a mapper
    /// may well be looking at its back.
    /// </summary>
    public static bool RayTriangle(Vector3 origin, Vector3 dir, Vector3 a, Vector3 b, Vector3 c,
        out float t, out Vector3 normal)
    {
        t = 0f;
        normal = Vector3.Zero;

        Vector3 e1 = b - a, e2 = c - a;
        Vector3 h = Vector3.Cross(dir, e2);
        float det = Vector3.Dot(e1, h);
        if (MathF.Abs(det) < 1e-8f)
            return false;   // parallel

        float inv = 1f / det;
        Vector3 s = origin - a;
        float u = Vector3.Dot(s, h) * inv;
        if (u < 0f || u > 1f)
            return false;

        Vector3 q = Vector3.Cross(s, e1);
        float v = Vector3.Dot(dir, q) * inv;
        if (v < 0f || u + v > 1f)
            return false;

        t = Vector3.Dot(e2, q) * inv;
        if (t <= 0f)
            return false;

        Vector3 nn = Vector3.Cross(e1, e2);
        float len = nn.Length();
        if (len < 1e-8f)
            return false;
        nn /= len;
        // Face the normal back toward the ray so a face push on a patch reads sensibly from either side.
        normal = Vector3.Dot(nn, dir) > 0f ? -nn : nn;
        return true;
    }

    /// <summary>Choose the sub-object the hit point is closest to, honouring the requested mode.</summary>
    private static VmapSelection Resolve(
        VmapBrush brush, int faceIndex, Vector3[] winding, Vector3 point, VmapSelectionKind mode, float grabRadius)
    {
        if (mode == VmapSelectionKind.Brush)
            return VmapSelection.OfBrush(brush.Id);

        if (mode is VmapSelectionKind.Vertex or VmapSelectionKind.Edge)
        {
            // Vertices beat edges: a corner is harder to hit than an edge, so it gets first refusal.
            if (mode == VmapSelectionKind.Vertex)
            {
                Vector3 nearestVertex = winding[0];
                float bestSq = float.MaxValue;
                foreach (Vector3 v in winding)
                {
                    float d = (v - point).LengthSquared();
                    if (d < bestSq)
                    {
                        bestSq = d;
                        nearestVertex = v;
                    }
                }
                if (bestSq <= grabRadius * grabRadius)
                    return VmapSelection.OfVertex(brush.Id, nearestVertex);
            }
            else
            {
                Vector3 ea = Vector3.Zero, eb = Vector3.Zero;
                float bestDist = float.MaxValue;
                for (int i = 0; i < winding.Length; i++)
                {
                    Vector3 a = winding[i], b = winding[(i + 1) % winding.Length];
                    float d = DistancePointSegment(point, a, b);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        ea = a;
                        eb = b;
                    }
                }
                if (bestDist <= grabRadius)
                    return VmapSelection.OfEdge(brush.Id, ea, eb);
            }
        }

        return VmapSelection.OfFace(brush.Id, faceIndex);
    }

    /// <summary>Q3SURFACEFLAG_NODRAW — the face exists for collision/vis only.</summary>
    private const int SurfaceNoDraw = 0x0080;

    /// <summary>
    /// A face is pickable when it actually renders: not NODRAW, and not one of the invisible shader families
    /// (<c>common/*</c>, <c>noshader</c>, empty). This is what keeps the crosshair on the wall you can see
    /// instead of the caulk plane in front of it.
    /// </summary>
    private static bool IsPickableFace(VmapFace f)
        => (f.SurfaceFlags & SurfaceNoDraw) == 0 && !VmapBrush.IsToolMaterial(f.Material);

    /// <summary>Is a coplanar point inside a convex polygon? (Consistent sign of the edge cross products.)</summary>
    internal static bool PointInPolygon(Vector3[] w, Vector3 normal, Vector3 p)
    {
        for (int i = 0; i < w.Length; i++)
        {
            Vector3 a = w[i], b = w[(i + 1) % w.Length];
            // Winding is counter-clockwise seen from outside, so an interior point stays left of every edge.
            if (Vector3.Dot(Vector3.Cross(b - a, p - a), normal) < -VmapWinding.OnEpsilon)
                return false;
        }
        return true;
    }

    /// <summary>Shortest distance from a point to a line segment.</summary>
    public static float DistancePointSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        Vector3 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-12f)
            return (p - a).Length();
        float t = Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f);
        return (p - (a + ab * t)).Length();
    }

    // =============================================================================================
    //  Geometry-to-geometry snapping (E4)
    // =============================================================================================

    /// <summary>A resolved snap: where the dragged point should land, and what it snapped to (for the HUD).</summary>
    public readonly struct SnapResult
    {
        public bool Snapped { get; init; }
        public Vector3 Position { get; init; }
        public VmapSelectionKind TargetKind { get; init; }
        public int TargetBrushId { get; init; }

        /// <summary>The snapped-to feature's endpoints (one point for a vertex, two for an edge) — for drawing the hint.</summary>
        public IReadOnlyList<Vector3> TargetPoints { get; init; }
    }

    /// <summary>
    /// Pull a dragged position onto nearby geometry: vertex first, then edge, then face plane.
    ///
    /// This is what makes brushes actually meet instead of nearly meeting — a hairline gap between two walls
    /// leaks light and shows a seam, and it is invisible at editing zoom. Geometry snapping wins inside its
    /// radius; outside it, the caller falls back to the grid, so the two never fight.
    /// </summary>
    /// <param name="doc">Document to snap against.</param>
    /// <param name="position">The dragged position.</param>
    /// <param name="radius">Snap threshold in world units.</param>
    /// <param name="excludeBrushIds">Brushes being dragged — never snap geometry to itself.</param>
    public static SnapResult SnapToGeometry(
        VmapDocument doc, Vector3 position, float radius, IReadOnlyList<int>? excludeBrushIds = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var scratch = new VmapPickIndex();
        scratch.EnsureBuilt(doc, 0);
        return SnapToGeometry(scratch, position, radius, excludeBrushIds);
    }

    /// <summary>Accelerated snap against a prebuilt index (see the document overload for the policy).</summary>
    public static SnapResult SnapToGeometry(
        VmapPickIndex index, Vector3 position, float radius, IReadOnlyList<int>? excludeBrushIds = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (radius <= 0f)
            return default;

        float radiusSq = radius * radius;
        SnapResult best = default;
        float bestDist = float.MaxValue;

        foreach (VmapPickIndex.Entry entry in index.Entries)
        {
            if (excludeBrushIds is not null && excludeBrushIds.Contains(entry.Brush.Id))
                continue;
            if (!VmapPickIndex.SphereHitsBox(position, radius, entry.Mins, entry.Maxs))
                continue;

            foreach (Vector3[] w in entry.Windings)
            {
                if (w.Length < 3)
                    continue;

                // --- vertex ---
                foreach (Vector3 v in w)
                {
                    float d = (v - position).LengthSquared();
                    if (d <= radiusSq && d < bestDist)
                    {
                        bestDist = d;
                        best = new SnapResult
                        {
                            Snapped = true,
                            Position = v,
                            TargetKind = VmapSelectionKind.Vertex,
                            TargetBrushId = entry.Brush.Id,
                            TargetPoints = new[] { v },
                        };
                    }
                }
            }
        }

        // A vertex snap always wins — it is the most specific target, and settling for the edge through it
        // would leave the dragged point sliding along that edge instead of landing on the corner.
        if (best.Snapped)
            return best;

        foreach (VmapPickIndex.Entry entry in index.Entries)
        {
            if (excludeBrushIds is not null && excludeBrushIds.Contains(entry.Brush.Id))
                continue;
            if (!VmapPickIndex.SphereHitsBox(position, radius, entry.Mins, entry.Maxs))
                continue;

            foreach (Vector3[] w in entry.Windings)
            {
                if (w.Length < 3)
                    continue;

                for (int i = 0; i < w.Length; i++)
                {
                    Vector3 a = w[i], b = w[(i + 1) % w.Length];
                    float d = DistancePointSegment(position, a, b);
                    if (d > radius || d * d >= bestDist)
                        continue;

                    Vector3 ab = b - a;
                    float t = Math.Clamp(Vector3.Dot(position - a, ab) / MathF.Max(ab.LengthSquared(), 1e-12f), 0f, 1f);
                    bestDist = d * d;
                    best = new SnapResult
                    {
                        Snapped = true,
                        Position = a + ab * t,
                        TargetKind = VmapSelectionKind.Edge,
                        TargetBrushId = entry.Brush.Id,
                        TargetPoints = new[] { a, b },
                    };
                }
            }
        }

        // Patch control points and their spans, at the same two tiers. A patch is geometry a mapper aligns to
        // exactly as much as a brush is — a wall meeting the lip of a curved platform is the same job — and
        // leaving them out meant the snap silently stopped working near the parts of a map most likely to
        // need it.
        foreach (VmapPickIndex.PatchEntry patch in index.Patches)
        {
            if (!VmapPickIndex.SphereHitsBox(position, radius, patch.Mins, patch.Maxs))
                continue;

            foreach (Vector3 v in patch.Patch.Controls)
            {
                float d = (v - position).LengthSquared();
                if (d > radiusSq || d >= bestDist)
                    continue;
                bestDist = d;
                best = new SnapResult
                {
                    Snapped = true,
                    Position = v,
                    TargetKind = VmapSelectionKind.Vertex,
                    TargetPoints = new[] { v },
                };
            }
        }

        if (best.Snapped)
            return best;

        // --- face plane ---
        //
        // Last, and deliberately so: it is the least specific target, and it is what makes a brush land FLUSH
        // against a wall it is nowhere near a corner of. Only inside the face's winding — an infinite plane
        // would drag things onto surfaces they are not over, from across the map.
        foreach (VmapPickIndex.Entry entry in index.Entries)
        {
            if (excludeBrushIds is not null && excludeBrushIds.Contains(entry.Brush.Id))
                continue;
            if (!VmapPickIndex.SphereHitsBox(position, radius, entry.Mins, entry.Maxs))
                continue;

            for (int fi = 0; fi < entry.Windings.Length && fi < entry.Brush.Faces.Count; fi++)
            {
                Vector3[] w = entry.Windings[fi];
                if (w.Length < 3)
                    continue;

                VmapPlane plane = entry.Brush.Faces[fi].Plane;
                float signed = Vector3.Dot(plane.Normal, position) - plane.Dist;
                float d = MathF.Abs(signed);
                if (d > radius || d * d >= bestDist)
                    continue;

                Vector3 onPlane = position - plane.Normal * signed;
                if (!PointInPolygon(w, plane.Normal, onPlane))
                    continue;

                bestDist = d * d;
                best = new SnapResult
                {
                    Snapped = true,
                    Position = onPlane,
                    TargetKind = VmapSelectionKind.Face,
                    TargetBrushId = entry.Brush.Id,
                    TargetPoints = w,
                };
            }
        }

        return best;
    }

    /// <summary>
    /// Resolve a dragged position through the full snapping policy: geometry snap if anything is in range,
    /// otherwise the grid. This is the single place the precedence rule lives, so the 3D view, the ortho views
    /// and any scripted edit all behave identically.
    /// </summary>
    public static Vector3 ResolveDragPosition(
        VmapDocument doc,
        Vector3 position,
        float gridSize,
        float snapRadius,
        IReadOnlyList<int>? excludeBrushIds,
        out SnapResult snap)
    {
        snap = snapRadius > 0f
            ? SnapToGeometry(doc, position, snapRadius, excludeBrushIds)
            : default;

        return snap.Snapped ? snap.Position : VmapEdit.SnapToGrid(position, gridSize);
    }

    /// <summary>Accelerated drag resolution against a prebuilt index (same precedence rule).</summary>
    public static Vector3 ResolveDragPosition(
        VmapPickIndex index,
        Vector3 position,
        float gridSize,
        float snapRadius,
        IReadOnlyList<int>? excludeBrushIds,
        out SnapResult snap)
    {
        snap = snapRadius > 0f
            ? SnapToGeometry(index, position, snapRadius, excludeBrushIds)
            : default;

        return snap.Snapped ? snap.Position : VmapEdit.SnapToGrid(position, gridSize);
    }
}
