using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>What kind of sub-object a selection refers to.</summary>
public enum VmapSelectionKind
{
    None,
    Brush,
    Face,
    Edge,
    Vertex,

    /// <summary>
    /// A whole bezier patch (curved surface / terrain mesh). Patches are NOT plane sets, so face, edge and
    /// vertex modes are meaningless for them — Radiant treats them the same way: you select the OBJECT and
    /// edit its control grid, rather than picking faces off a hull it does not have.
    /// </summary>
    Patch,

    /// <summary>
    /// A map entity. A POINT entity is its origin key plus a descriptor box; a BRUSH entity is the geometry it
    /// owns, so selecting one selects the solid rather than a bounding volume that does not exist.
    /// </summary>
    Entity,
}

/// <summary>
/// A reference to something selectable, by STABLE ids rather than list positions: a brush id plus, for a
/// sub-object, the face index and/or the world positions of the vertices involved.
///
/// Positions rather than vertex indices because a brush has no stored vertex list — its corners are derived
/// from the plane set, so any "index" would be an artefact of the derivation order and would silently point
/// at a different corner the moment a neighbouring plane moved.
/// </summary>
public readonly struct VmapSelection
{
    public VmapSelectionKind Kind { get; init; }
    public int BrushId { get; init; }

    /// <summary>Face index within the brush, for <see cref="VmapSelectionKind.Face"/>; -1 otherwise.</summary>
    public int FaceIndex { get; init; }

    /// <summary>Patch id for <see cref="VmapSelectionKind.Patch"/>; 0 otherwise. Kept separate from
    /// <see cref="BrushId"/> because brush and patch ids are independent sequences.</summary>
    public int PatchId { get; init; }

    /// <summary>Entity id for <see cref="VmapSelectionKind.Entity"/>; 0 otherwise. A third independent id
    /// sequence, for the same reason patches have their own.</summary>
    public int EntityId { get; init; }

    /// <summary>World positions of the referenced vertices (one for a vertex, two for an edge).</summary>
    public IReadOnlyList<Vector3> Vertices { get; init; }

    public static VmapSelection None => new() { Kind = VmapSelectionKind.None, FaceIndex = -1, Vertices = Array.Empty<Vector3>() };

    public static VmapSelection OfBrush(int brushId) => new()
    { Kind = VmapSelectionKind.Brush, BrushId = brushId, FaceIndex = -1, Vertices = Array.Empty<Vector3>() };

    public static VmapSelection OfFace(int brushId, int faceIndex) => new()
    { Kind = VmapSelectionKind.Face, BrushId = brushId, FaceIndex = faceIndex, Vertices = Array.Empty<Vector3>() };

    public static VmapSelection OfVertex(int brushId, Vector3 vertex) => new()
    { Kind = VmapSelectionKind.Vertex, BrushId = brushId, FaceIndex = -1, Vertices = new[] { vertex } };

    /// <summary>Select a whole bezier patch.</summary>
    public static VmapSelection OfPatch(int patchId) => new()
    { Kind = VmapSelectionKind.Patch, PatchId = patchId, FaceIndex = -1, Vertices = Array.Empty<Vector3>() };

    public static VmapSelection OfEdge(int brushId, Vector3 a, Vector3 b) => new()
    { Kind = VmapSelectionKind.Edge, BrushId = brushId, FaceIndex = -1, Vertices = new[] { a, b } };

    /// <summary>Select a whole map entity.</summary>
    public static VmapSelection OfEntity(int entityId) => new()
    { Kind = VmapSelectionKind.Entity, EntityId = entityId, FaceIndex = -1, Vertices = Array.Empty<Vector3>() };

    public bool IsEmpty => Kind == VmapSelectionKind.None;
}

/// <summary>Which history track an integrated undo/redo step acted upon (backlog T9).</summary>
public enum VmapUndoStepKind
{
    None,
    Edit,
    Selection,
}

/// <summary>
/// An editing session over one document: the op journal with undo/redo, and the current selection.
///
/// Undo is by SNAPSHOT, not by inverse op. A vertex drag re-derives planes through a least-squares fit, so
/// "apply the reverse drag" is not an exact inverse and geometry would drift a little with every undo/redo
/// cycle. Snapshotting the touched brushes instead makes undo exact by construction, and it costs almost
/// nothing because ops declare precisely which brushes they touch.
///
/// The same journal is what a co-editing server replays and what an autosave replays after a crash
/// (design doc §11.7, §11.8) — one mechanism, three uses.
/// </summary>
public sealed class VmapEditSession
{
    private readonly List<Entry> _undo = new();
    private readonly List<Entry> _redo = new();
    private readonly List<SelectionEntry> _selUndo = new();
    private readonly List<SelectionEntry> _selRedo = new();
    private VmapSelection[] _selBaseline = Array.Empty<VmapSelection>();
    private long _timelineSeq;
    private readonly VmapIncrementalTracker _incremental = new();
    private readonly HashSet<int> _idsBeforeScratch = new();
    private readonly HashSet<int> _patchIdsBeforeScratch = new();
    private readonly HashSet<int> _entityIdsBeforeScratch = new();

    /// <summary>Maximum retained undo steps; older entries are dropped from the bottom.</summary>
    public int UndoLimit { get; set; } = 256;

    /// <summary>Maximum retained selection undo steps (backlog T9); older entries are dropped from the bottom.</summary>
    public int SelectionUndoLimit { get; set; } = 256;

    public VmapEditSession(VmapDocument document)
        => Document = document ?? throw new ArgumentNullException(nameof(document));

    public VmapDocument Document { get; }

    /// <summary>Currently selected sub-objects. Multi-select is a list; most edits act on all of them.</summary>
    public List<VmapSelection> Selection { get; } = new();

    /// <summary>True when the document has changes not yet written to disk.</summary>
    public bool IsDirty { get; private set; }

    /// <summary>
    /// Monotonic counter incremented ONLY when brushes, patches, entities, groups, or blend layouts mutate —
    /// NEVER when a pure block-layer op runs. Lets hosts and tests verify that placing/breaking blocks does not
    /// trigger an 880 ms brush world rebuild.
    /// </summary>
    public uint GeometryVersion { get; private set; }

    /// <summary>True when the most recent <see cref="Apply"/>, <see cref="Undo"/>, or <see cref="Redo"/> mutated brush/patch/entity/group/blend geometry.</summary>
    public bool LastTransitionTouchedBrushes { get; private set; }

    /// <summary>True when the most recent <see cref="Apply"/>, <see cref="Undo"/>, or <see cref="Redo"/> mutated <see cref="VmapDocument.Blocks"/>.</summary>
    public bool LastTransitionTouchedBlocks { get; private set; }

    /// <summary>True when the most recent <see cref="Apply"/>, <see cref="Undo"/>, or <see cref="Redo"/> mutated <see cref="VmapDocument.Decor"/>.</summary>
    public bool LastTransitionTouchedDecor { get; private set; }

    /// <summary>
    /// True when the most recent <see cref="Apply"/>, <see cref="Undo"/>, or <see cref="Redo"/> changed the decoration
    /// recipe and nothing else, so the map's own geometry, picking and collision are still current. Decoration is
    /// drawn by its own renderer, which follows <see cref="VmapDecorState.DecorVersion"/>.
    /// </summary>
    public bool LastTransitionWasDecorOnly =>
        LastTransitionTouchedDecor && !LastTransitionTouchedBrushes && !LastTransitionTouchedBlocks;

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>True when at least one selection change can be undone (backlog T9).</summary>
    public bool CanUndoSelection => _selUndo.Count > 0;

    /// <summary>True when at least one undone selection change can be redone (backlog T9).</summary>
    public bool CanRedoSelection => _selRedo.Count > 0;

    /// <summary>Number of recorded selection undo entries currently retained.</summary>
    public int SelectionUndoCount => _selUndo.Count;

    /// <summary>Number of selection redo entries currently retained.</summary>
    public int SelectionRedoCount => _selRedo.Count;

    /// <summary>True when either an edit or a selection change can be undone on the integrated timeline.</summary>
    public bool CanUndoWithSelection => CanUndo || CanUndoSelection;

    /// <summary>True when either an edit or a selection change can be redone on the integrated timeline.</summary>
    public bool CanRedoWithSelection => CanRedo || CanRedoSelection;

    /// <summary>Label of the next undo step, for the HUD ("Undo: Push face...").</summary>
    public string? UndoLabel => _undo.Count > 0 ? _undo[^1].Label : null;

    /// <summary>Label of the next redo step.</summary>
    public string? RedoLabel => _redo.Count > 0 ? _redo[^1].Label : null;

    /// <summary>Label of the next selection undo step (backlog T9).</summary>
    public string? SelectionUndoLabel => _selUndo.Count > 0 ? _selUndo[^1].Label : null;

    /// <summary>Label of the next selection redo step (backlog T9).</summary>
    public string? SelectionRedoLabel => _selRedo.Count > 0 ? _selRedo[^1].Label : null;

    /// <summary>Label of the next step on the integrated edit + selection undo timeline.</summary>
    public string? UndoWithSelectionLabel => NextUndoIsSelection() ? SelectionUndoLabel : UndoLabel;

    /// <summary>Label of the next step on the integrated edit + selection redo timeline.</summary>
    public string? RedoWithSelectionLabel => NextRedoIsSelection() ? SelectionRedoLabel : RedoLabel;

    /// <summary>True when pending changes since the last drain require a full world rebuild (backlog P7).</summary>
    public bool FullRebuildRequired => _incremental.FullRebuildRequired;

    /// <summary>Flag that the next world refresh must perform a full rebuild.</summary>
    public void MarkFullRebuildRequired() => _incremental.MarkFullRebuildRequired();

    /// <summary>
    /// Drain all spatial cells dirtied since the last call (backlog P7).
    /// Returns the dirty cell set at <paramref name="cellSize"/> (padded by
    /// <see cref="VmapIncrementalTracker.BoundaryPadding"/>) and sets <paramref name="fullRebuild"/> when global
    /// state changed or dirty cells exceed 50% of occupied cells.
    /// </summary>
    public HashSet<(int X, int Y, int Z)> ConsumeDirtyCells(float cellSize, out bool fullRebuild)
        => _incremental.ConsumeDirtyCells(Document, cellSize, out fullRebuild);

    /// <summary>
    /// Apply an op. On success it is journalled and the redo stack is cleared (the standard linear-history
    /// rule: editing after undoing abandons the redone future). On failure the document is untouched and
    /// nothing is journalled — a rejected drag must not leave an empty step in the undo list.
    /// </summary>
    public bool Apply(IVmapOp op) => Apply(op, recordInUndo: true);

    /// <summary>
    /// Apply an op, optionally skipping the local undo/redo journal (<paramref name="recordInUndo"/> = <c>false</c>
    /// when mirroring replicated broadcasts on a co-editor guest so remote edits never clutter local history).
    /// </summary>
    public bool Apply(IVmapOp op, bool recordInUndo) => ApplyCore(op, recordInUndo, out _);

    /// <summary>
    /// Apply a guest-submitted op on the authoritative server without pushing it onto the host's local undo
    /// stack, returning the captured journal entry so <see cref="VmapEditServer"/> can store it on the guest's
    /// own per-client undo stack.
    /// </summary>
    internal bool ApplyForClient(IVmapOp op, out Entry entry) => ApplyCore(op, recordInUndo: false, out entry);

    private bool ApplyCore(IVmapOp op, bool recordInUndo, out Entry entry)
    {
        ArgumentNullException.ThrowIfNull(op);
        entry = default;

        // Snapshot BEFORE applying. An op that creates a brush reports no touched ids yet, so also capture the
        // brush-id set to detect additions.
        var before = Snapshot(op.TouchedBrushIds);
        var patchBefore = SnapshotPatches(op.TouchedPatchIds);
        var entityBefore = SnapshotEntities(op.TouchedEntityIds);
        var blendBefore = SnapshotBlend(op.TouchedBlendRegions);
        MeshState? meshState = CaptureMeshes(op);

        // An entity that OWNS a touched brush or patch is itself touched, whether or not the op said so. Geometry
        // ops mutate ownership links as a side effect — a clip hands the off-cut to the same brush entity, a
        // delete unhooks the brush from it — and an op cannot name those entities up front because it has no
        // document until Apply. Deriving them here is what stops undo leaving an entity pointing at a brush that
        // no longer exists.
        if (op.TouchedBrushIds.Count > 0 || op.TouchedPatchIds.Count > 0)
        {
            HashSet<int>? touchedBrushesSet = op.TouchedBrushIds.Count > 4 ? new HashSet<int>(op.TouchedBrushIds) : null;
            HashSet<int>? touchedPatchesSet = op.TouchedPatchIds.Count > 4 ? new HashSet<int>(op.TouchedPatchIds) : null;
            foreach (VmapEntity owner in Document.Entities)
            {
                if (entityBefore.ContainsKey(owner.Id))
                    continue;
                bool ownsBrush = op.TouchedBrushIds.Count > 0 && owner.BrushIds.Exists(
                    id => touchedBrushesSet is not null ? touchedBrushesSet.Contains(id) : op.TouchedBrushIds.Contains(id));
                bool ownsPatch = !ownsBrush && op.TouchedPatchIds.Count > 0 && owner.PatchIds.Exists(
                    id => touchedPatchesSet is not null ? touchedPatchesSet.Contains(id) : op.TouchedPatchIds.Contains(id));
                if (ownsBrush || ownsPatch)
                    entityBefore[owner.Id] = owner.Clone();
            }
        }

        // Pure block-only, decor-only, and CreateBoxBrushOp never remove brushes/patches/entities.
        // Fast-pathing CreateBoxBrushOp avoids building and tearing down a 75,000-entry HashSet on huge maps.
        bool isSingleBoxCreate = op is CreateBoxBrushOp;
        int brushCountBeforeCreate = Document.Brushes.Count;
        bool listsAll = !isSingleBoxCreate && op is not (SetDecorStateOp or SetDecorCorrectionOp
            or SetBlockOp or FillBlocksOp or ReplaceBlocksOp or SetBlockSizeOp or SetBlocksBatchOp);
        HashSet<int>? idsBefore = null;
        HashSet<int>? patchIdsBefore = null;
        HashSet<int>? entityIdsBefore = null;
        if (listsAll)
        {
            idsBefore = _idsBeforeScratch;
            patchIdsBefore = _patchIdsBeforeScratch;
            entityIdsBefore = _entityIdsBeforeScratch;
            idsBefore.Clear();
            patchIdsBefore.Clear();
            entityIdsBefore.Clear();
            idsBefore.EnsureCapacity(Document.Brushes.Count);
            patchIdsBefore.EnsureCapacity(Document.Patches.Count);
            entityIdsBefore.EnsureCapacity(Document.Entities.Count);
            for (int i = 0; i < Document.Brushes.Count; i++)
                idsBefore.Add(Document.Brushes[i].Id);
            for (int i = 0; i < Document.Patches.Count; i++)
                patchIdsBefore.Add(Document.Patches[i].Id);
            for (int i = 0; i < Document.Entities.Count; i++)
                entityIdsBefore.Add(Document.Entities[i].Id);
        }
        List<(int Id, int Width, int Height)>? blendLayoutBefore = CaptureBlendLayout(Document);
        List<(int Id, string Name, bool Hidden)>? groupLayoutBefore = CaptureGroupLayout(Document);

        uint blockVersionBefore = Document.Blocks.BlockVersion;
        uint decorVersionBefore = Document.Decor.DecorVersion;
        if (!op.Apply(Document))
            return false;

        VmapBlockDelta? blockDelta = (op as IVmapBlockOp)?.LastBlockDelta;
        bool touchedBlocks = (blockDelta is { IsEmpty: false }) || Document.Blocks.BlockVersion != blockVersionBefore;

        VmapDecorDelta? decorDelta = (op as IVmapDecorOp)?.LastDecorDelta;
        bool touchedDecor = (decorDelta is { IsEmpty: false }) || Document.Decor.DecorVersion != decorVersionBefore;

        bool unsnapshottedRemoval = false;

        // Fold in anything the op created or removed that its declared set did not cover.
        // Removing surviving ids from *IdsBefore leaves exactly the removed ids in O(N) instead of O(N^2) Find* scans.
        if (isSingleBoxCreate && op is CreateBoxBrushOp createdBox && createdBox.CreatedBrushId != 0
            && Document.Brushes.Count == brushCountBeforeCreate + 1
            && !before.ContainsKey(createdBox.CreatedBrushId))
        {
            before[createdBox.CreatedBrushId] = null;
        }
        else if (listsAll)
        {
            foreach (VmapBrush b in Document.Brushes)
                if (!idsBefore!.Remove(b.Id))
                    before[b.Id] = null;                       // created: undo removes it
            foreach (int id in idsBefore!)
                if (!before.ContainsKey(id))
                {
                    before[id] = null;                          // removed but unsnapshotted: cannot restore
                    unsnapshottedRemoval = true;
                }

            foreach (VmapPatch p in Document.Patches)
                if (!patchIdsBefore!.Remove(p.Id))
                    patchBefore[p.Id] = null;
            foreach (int id in patchIdsBefore!)
                if (!patchBefore.ContainsKey(id))
                {
                    patchBefore[id] = null;
                    unsnapshottedRemoval = true;
                }

            foreach (VmapEntity e in Document.Entities)
                if (!entityIdsBefore!.Remove(e.Id))
                    entityBefore[e.Id] = null;
            foreach (int id in entityIdsBefore!)
                if (!entityBefore.ContainsKey(id))
                    entityBefore[id] = null;
        }

        Dictionary<int, VmapBrush?> after = before.Count == 0 ? new() : Snapshot(before.Keys.ToList());
        Dictionary<int, VmapPatch?> patchAfter = patchBefore.Count == 0 ? new() : SnapshotPatches(patchBefore.Keys.ToList());
        Dictionary<int, VmapEntity?> entityAfter = entityBefore.Count == 0 ? new() : SnapshotEntities(entityBefore.Keys.ToList());
        List<BlendPatch> blendAfter = SnapshotBlend(op.TouchedBlendRegions);

        (Dictionary<int, VmapMesh?> meshBefore, Dictionary<int, VmapMesh?> meshAfter) = CompareMeshes(meshState);

        bool requiresFullRebuild = unsnapshottedRemoval
            || !BlendLayoutsEqual(blendLayoutBefore, Document)
            || !GroupLayoutsEqual(groupLayoutBefore, Document)
            || EntitiesChangedMetadata(entityBefore, entityAfter);

        bool touchedBrushes = requiresFullRebuild
            || before.Count > 0 || after.Count > 0
            || patchBefore.Count > 0 || patchAfter.Count > 0
            || entityBefore.Count > 0 || entityAfter.Count > 0 || meshBefore.Count > 0;
        if (!unsnapshottedRemoval && before.Count == 0 && patchBefore.Count == 0 && meshBefore.Count == 0
            && blendBefore.Count == 0 && blendAfter.Count == 0
            && BlendLayoutsEqual(blendLayoutBefore, Document) && GroupLayoutsEqual(groupLayoutBefore, Document)
            && OnlyAtmosphereChanged(entityBefore, entityAfter))
            requiresFullRebuild = touchedBrushes = false;

        if (touchedBrushes)
        {
            RecordDirtyTransition(before, after, patchBefore, patchAfter, requiresFullRebuild);
            RecordDirtyMeshes(meshBefore, meshAfter);
            GeometryVersion++;
            bool patchesOrEnts = patchBefore.Count > 0 || patchAfter.Count > 0
                || entityBefore.Count > 0 || entityAfter.Count > 0;
            GeometryDelta?.Invoke(before.Keys, patchesOrEnts, requiresFullRebuild);
        }

        LastTransitionTouchedBrushes = touchedBrushes;
        LastTransitionTouchedBlocks = touchedBlocks;
        LastTransitionTouchedDecor = touchedDecor;

        entry = new Entry(op.Describe(), before, after,
            patchBefore, patchAfter,
            entityBefore, entityAfter,
            blendBefore, blendAfter,
            requiresFullRebuild,
            ++_timelineSeq,
            blockDelta,
            decorDelta,
            meshBefore, meshAfter);

        if (recordInUndo)
        {
            _undo.Add(entry);
            if (_undo.Count > UndoLimit)
                _undo.RemoveAt(0);

            // Editing after undoing normally DISCARDS the redone future. Filing it as a branch instead costs the
            // memory that was already allocated and removes the whole class of "I undid four steps, touched one
            // thing, and lost the rest" — which the design doc calls out as strictly better than warning about it
            // (§11.9), because a warning still ends with the work gone.
            if (_redo.Count > 0)
            {
                _branches.Add(new Branch(_redo[^1].Label, _redo.ToList()));
                if (_branches.Count > BranchLimit)
                    _branches.RemoveAt(0);
                _redo.Clear();
            }
            _selRedo.Clear();
        }

        IsDirty = true;
        if (recordInUndo)
            HostMutated?.Invoke(entry);
        Applied?.Invoke(op);
        return true;
    }

    /// <summary>
    /// Raised whenever the local/host session mutates the document through its own <see cref="Apply(IVmapOp)"/>,
    /// <see cref="Undo"/>, or <see cref="Redo"/> so <see cref="VmapEditServer"/> can advance per-object conflict
    /// sequence numbers against guest-local undo stacks.
    /// </summary>
    internal event Action<Entry>? HostMutated;

    /// <summary>
    /// Raised after an op has successfully changed the document (phase E6).
    ///
    /// One choke point for replication. Every tool in the editor goes through <see cref="Apply"/>, so a host
    /// that broadcasts from here cannot forget to replicate a gesture the way it could if each of the twenty
    /// call sites had to remember. Fires AFTER the apply, so a create's assigned id is already in the op.
    /// </summary>
    public event Action<IVmapOp>? Applied;

    /// <summary>
    /// Raised after an <see cref="Apply"/>, <see cref="Undo"/>, or <see cref="Redo"/> mutated brush, patch,
    /// entity, or group geometry, carrying the exact touched brush IDs so spatial pick indexes
    /// (<see cref="VmapPickIndex"/>) can patch small edits in O(k) without rescanning 75,000+ brushes.
    /// </summary>
    public event Action<IReadOnlyCollection<int>, bool, bool>? GeometryDelta;

    // =============================================================================================
    //  History (design doc §11.9) — the journal as something you can look at and travel through
    // =============================================================================================

    /// <summary>How many abandoned branches to keep before the oldest is dropped.</summary>
    public const int BranchLimit = 8;

    /// <summary>An abandoned redo stack, kept so an undo-then-edit does not destroy the work it skipped.</summary>
    private readonly record struct Branch(string Label, List<Entry> Entries);

    private readonly List<Branch> _branches = new();

    /// <summary>One row of the history list.</summary>
    /// <param name="Label">What the step did.</param>
    /// <param name="IsCurrent">True for the step the document is currently sitting at.</param>
    /// <param name="IsUndone">True for steps that have been undone and could be redone.</param>
    public readonly record struct HistoryStep(string Label, bool IsCurrent, bool IsUndone);

    /// <summary>
    /// The journal as a list, oldest first: applied steps then undone ones. Index 0 is the oldest APPLIED step,
    /// so travelling to index i means "leave i+1 steps applied".
    /// </summary>
    public IReadOnlyList<HistoryStep> History()
    {
        var rows = new List<HistoryStep>(_undo.Count + _redo.Count);
        for (int i = 0; i < _undo.Count; i++)
            rows.Add(new HistoryStep(_undo[i].Label, i == _undo.Count - 1, false));

        // _redo is a stack: its LAST element is the next step to redo, so it reads oldest-first reversed.
        for (int i = _redo.Count - 1; i >= 0; i--)
            rows.Add(new HistoryStep(_redo[i].Label, false, true));
        return rows;
    }

    /// <summary>How many steps are currently applied. 0 means the document is at its opened state.</summary>
    public int HistoryPosition => _undo.Count;

    /// <summary>Total steps known, applied plus undone.</summary>
    public int HistoryLength => _undo.Count + _redo.Count;

    /// <summary>
    /// Travel to a point in the history: leave exactly <paramref name="appliedSteps"/> steps applied, undoing
    /// or redoing as needed. Returns true when the position actually changed.
    ///
    /// Walks one step at a time through the same Undo/Redo path rather than trying to compose a jump. Each
    /// entry's snapshot describes one transition, so composing would mean merging snapshots — and a merge that
    /// is subtly wrong produces geometry that never existed, which is far worse than a loop that is O(steps).
    /// </summary>
    public bool TravelTo(int appliedSteps)
    {
        int target = Math.Clamp(appliedSteps, 0, HistoryLength);
        if (target == _undo.Count)
            return false;

        while (_undo.Count > target && Undo()) { }
        while (_undo.Count < target && Redo()) { }
        return true;
    }

    /// <summary>Abandoned branches, newest first, for the history dialog to offer.</summary>
    public IReadOnlyList<string> Branches()
    {
        var names = new List<string>(_branches.Count);
        for (int i = _branches.Count - 1; i >= 0; i--)
            names.Add($"{_branches[i].Entries.Count} step(s) ending in \"{_branches[i].Label}\"");
        return names;
    }

    /// <summary>
    /// Put an abandoned branch back on the redo stack so it can be replayed. Indexed the way
    /// <see cref="Branches"/> lists them, newest first.
    ///
    /// Only restores the ABILITY to redo; it does not replay anything. The branch was abandoned from some
    /// earlier point in the history, so replaying blind could apply it on top of a document it was never
    /// authored against — the mapper travels back first, then redoes.
    /// </summary>
    public bool RestoreBranch(int index)
    {
        if (index < 0 || index >= _branches.Count)
            return false;

        Branch b = _branches[_branches.Count - 1 - index];
        _branches.RemoveAt(_branches.Count - 1 - index);
        _redo.Clear();
        _redo.AddRange(b.Entries);
        return true;
    }

    /// <summary>
    /// Raised after an undo, redo or history jump, with the brush, patch and entity ids whose state was put
    /// back (phase E6).
    ///
    /// Undo does not replay an op — it restores a snapshot — so it has nothing an op wire could carry. What
    /// replicates instead is the RESULT: these objects now look like this. Without this hook an undo on one
    /// machine is invisible on every other one, and a co-editing session diverges the first time anyone
    /// presses Ctrl+Z, which in a map editor is immediately.
    /// </summary>
    public event Action<IReadOnlyList<int>, IReadOnlyList<int>, IReadOnlyList<int>,
        IReadOnlyList<VmapBlendRegion>>? Restored;

    /// <summary>The models that the undo or redo behind the current <see cref="Restored"/> put back or took away.</summary>
    public IReadOnlyList<int> LastRestoredMeshIds { get; private set; } = Array.Empty<int>();

    /// <summary>
    /// Raised after an undo, redo, or history jump restored block-layer changes (backlog K1 co-editing).
    /// Separate from <see cref="Restored"/> so existing brush/patch/entity subscribers stay unchanged.
    /// </summary>
    public event Action<VmapBlockDelta>? BlocksRestored;

    /// <summary>
    /// Raised after an undo, redo, or history jump restored procedural decoration state (backlog D9 / D13).
    /// </summary>
    public event Action<VmapDecorDelta>? DecorRestored;

    /// <summary>Roll back the most recent op.</summary>
    public bool Undo()
    {
        if (_undo.Count == 0)
            return false;
        Entry e = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        RestoreEntry(e, undo: true);
        _redo.Add(e);
        HostMutated?.Invoke(e);
        return true;
    }

    /// <summary>Re-apply the most recently undone op.</summary>
    public bool Redo()
    {
        if (_redo.Count == 0)
            return false;
        Entry e = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        RestoreEntry(e, undo: false);
        _undo.Add(e);
        HostMutated?.Invoke(e);
        return true;
    }

    /// <summary>
    /// Apply a guest-local undo or redo entry captured earlier by <see cref="ApplyForClient"/> without mutating
    /// the host's own undo/redo stacks. Still bumps versions, updates incremental dirty tracking, and raises
    /// <see cref="Restored"/> / <see cref="BlocksRestored"/> / <see cref="DecorRestored"/> so every peer mirrors
    /// the restored state.
    /// </summary>
    internal void RestoreExternal(Entry e, bool undo) => RestoreEntry(e, undo);

    private void RestoreEntry(Entry e, bool undo)
    {
        Dictionary<int, VmapBrush?> fromBrushes = undo ? e.After : e.Before;
        Dictionary<int, VmapBrush?> toBrushes = undo ? e.Before : e.After;
        Dictionary<int, VmapPatch?> fromPatches = undo ? e.PatchesAfter : e.PatchesBefore;
        Dictionary<int, VmapPatch?> toPatches = undo ? e.PatchesBefore : e.PatchesAfter;
        Dictionary<int, VmapMesh?>? fromMeshes = undo ? e.MeshesAfter : e.MeshesBefore;
        Dictionary<int, VmapMesh?>? toMeshes = undo ? e.MeshesBefore : e.MeshesAfter;
        Dictionary<int, VmapEntity?> fromEntities = undo ? e.EntitiesAfter : e.EntitiesBefore;
        Dictionary<int, VmapEntity?> toEntities = undo ? e.EntitiesBefore : e.EntitiesAfter;
        List<BlendPatch> toBlend = undo ? e.BlendBefore : e.BlendAfter;

        Restore(toBrushes);
        RestorePatches(toPatches);
        RestoreMeshes(toMeshes);
        RestoreEntities(toEntities);
        RestoreBlend(toBlend);

        bool touchedBlocks = e.BlockDelta is { IsEmpty: false };
        if (touchedBlocks)
        {
            if (undo) e.BlockDelta!.ApplyUndo(Document.Blocks);
            else e.BlockDelta!.ApplyRedo(Document.Blocks);
        }

        bool touchedDecor = e.DecorDelta is { IsEmpty: false };
        if (touchedDecor)
        {
            if (undo) e.DecorDelta!.ApplyUndo(Document.Decor);
            else e.DecorDelta!.ApplyRedo(Document.Decor);
        }

        bool requiresFull = e.RequiresFullRebuild
            || e.BlendBefore.Count > 0 || e.BlendAfter.Count > 0
            || EntitiesChangedMetadata(fromEntities, toEntities);
        bool touchedBrushes = requiresFull
            || e.Before.Count > 0 || e.After.Count > 0
            || e.PatchesBefore.Count > 0 || e.PatchesAfter.Count > 0
            || e.EntitiesBefore.Count > 0 || e.EntitiesAfter.Count > 0 || e.MeshesBefore is { Count: > 0 };
        if (IsAtmosphereOnly(e))
            requiresFull = touchedBrushes = false;
        if (touchedBrushes)
        {
            RecordDirtyTransition(fromBrushes, toBrushes, fromPatches, toPatches, requiresFull);
            RecordDirtyMeshes(fromMeshes, toMeshes);
            GeometryVersion++;
            bool patchesOrEnts = e.PatchesBefore.Count > 0 || e.PatchesAfter.Count > 0
                || e.EntitiesBefore.Count > 0 || e.EntitiesAfter.Count > 0;
            GeometryDelta?.Invoke(e.Before.Keys, patchesOrEnts, requiresFull);
        }

        LastTransitionTouchedBrushes = touchedBrushes;
        LastTransitionTouchedBlocks = touchedBlocks;
        LastTransitionTouchedDecor = touchedDecor;

        IsDirty = true;
        RaiseRestored(e);
        if (touchedBlocks)
            BlocksRestored?.Invoke(e.BlockDelta!);
        if (touchedDecor)
            DecorRestored?.Invoke(e.DecorDelta!);
    }

    /// <summary>The journal entry names every id it snapshotted, which is exactly the set a restore rewrote.</summary>
    private void RaiseRestored(Entry e)
    {
        LastRestoredMeshIds = e.MeshesBefore?.Keys.ToArray() ?? Array.Empty<int>();
        if (Restored is null)
            return;
        var blend = new List<VmapBlendRegion>(e.BlendBefore.Count);
        foreach (BlendPatch b in e.BlendBefore)
            if (b.W > 0 && b.H > 0)
                blend.Add(new VmapBlendRegion(b.MapId, b.X, b.Y, b.W, b.H));

        Restored(e.Before.Keys.ToList(), e.PatchesBefore.Keys.ToList(), e.EntitiesBefore.Keys.ToList(), blend);
    }

    /// <summary>Write the document out and clear the dirty flag.</summary>
    public void Save(string path)
    {
        VmapPackage.Write(Document, path);
        IsDirty = false;
    }

    /// <summary>
    /// Brush ids in the current selection, deduplicated.
    ///
    /// Only the kinds that actually reference a brush are read. A patch or entity selection leaves
    /// <see cref="VmapSelection.BrushId"/> at zero — they carry their own id fields, because the three are
    /// independent sequences — and taking it anyway puts a brush id of 0 into a list that every caller treats
    /// as real geometry. Ops respond to that differently and all of them badly: a snap refuses outright
    /// because one of "its" brushes cannot be found, while a translate quietly works on fewer objects than
    /// were selected.
    /// </summary>
    public List<int> SelectedBrushIds()
    {
        int n = Selection.Count;
        var ids = new List<int>(Math.Min(n, 64));
        if (n <= 8)
        {
            for (int i = 0; i < n; i++)
            {
                VmapSelection s = Selection[i];
                if (s.Kind is not (VmapSelectionKind.Brush or VmapSelectionKind.Face
                                   or VmapSelectionKind.Vertex or VmapSelectionKind.Edge))
                    continue;
                if (s.BrushId != 0 && !ids.Contains(s.BrushId))
                    ids.Add(s.BrushId);
            }
            return ids;
        }

        var seen = new HashSet<int>(n);
        for (int i = 0; i < n; i++)
        {
            VmapSelection s = Selection[i];
            if (s.Kind is not (VmapSelectionKind.Brush or VmapSelectionKind.Face
                               or VmapSelectionKind.Vertex or VmapSelectionKind.Edge))
                continue;
            if (s.BrushId != 0 && seen.Add(s.BrushId))
                ids.Add(s.BrushId);
        }
        return ids;
    }

    /// <summary>Replace the selection with a single item (a plain click) and record it in selection history.</summary>
    public void Select(VmapSelection selection)
    {
        Selection.Clear();
        if (!selection.IsEmpty)
            Selection.Add(selection);
        RecordSelectionSnapshot();
    }

    /// <summary>Add to / remove from the selection (a shift-click) and record it in selection history.</summary>
    public void ToggleSelect(VmapSelection selection)
    {
        if (selection.IsEmpty)
            return;
        int existing = Selection.FindIndex(s => SameTarget(s, selection));
        if (existing >= 0)
            Selection.RemoveAt(existing);
        else
            Selection.Add(selection);
        RecordSelectionSnapshot();
    }

    /// <summary>Replace the selection with <paramref name="items"/> and record a single selection undo step.</summary>
    public bool SetSelection(IEnumerable<VmapSelection> items, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        Selection.Clear();
        foreach (VmapSelection item in items)
        {
            if (!item.IsEmpty)
                Selection.Add(item);
        }
        return RecordSelectionSnapshot(label);
    }

    /// <summary>Clear the current selection and record a single selection undo step.</summary>
    public bool ClearSelection(string? label = null)
    {
        if (Selection.Count == 0)
            return false;
        Selection.Clear();
        return RecordSelectionSnapshot(label ?? "Clear selection");
    }

    /// <summary>
    /// Snapshot the current <see cref="Selection"/> onto the bounded selection undo stack (backlog T9).
    /// Consecutive identical selections are deduplicated. Returns true when a new step was recorded.
    /// </summary>
    public bool RecordSelectionSnapshot(string? label = null)
    {
        VmapSelection[] current = CloneSelectionArray(Selection);
        if (SelectionsEqual(_selBaseline, current))
            return false;

        string desc = string.IsNullOrWhiteSpace(label) ? DescribeSelectionSnapshot(current) : label.Trim();
        _selUndo.Add(new SelectionEntry(desc, _selBaseline, current, ++_timelineSeq));

        int limit = Math.Max(1, SelectionUndoLimit);
        while (_selUndo.Count > limit)
            _selUndo.RemoveAt(0);

        _selRedo.Clear();
        _selBaseline = current;
        return true;
    }

    /// <summary>Undo the most recent selection change without modifying map geometry (backlog T9).</summary>
    public bool UndoSelection()
    {
        if (_selUndo.Count == 0)
            return false;

        // If the caller mutated Selection directly since the last snapshot, treat that unrecorded delta
        // as the most recent change so a mis-click clearing Selection directly is still recoverable.
        VmapSelection[] live = CloneSelectionArray(Selection);
        if (!SelectionsEqual(live, _selBaseline))
        {
            var implicitEntry = new SelectionEntry(
                DescribeSelectionSnapshot(live), _selBaseline, live, ++_timelineSeq);
            ApplySelectionArray(_selBaseline);
            _selRedo.Add(implicitEntry);
            return true;
        }

        SelectionEntry entry = _selUndo[^1];
        _selUndo.RemoveAt(_selUndo.Count - 1);
        ApplySelectionArray(entry.Before);
        _selBaseline = entry.Before;
        _selRedo.Add(entry);
        return true;
    }

    /// <summary>Redo the most recently undone selection change without modifying map geometry (backlog T9).</summary>
    public bool RedoSelection()
    {
        if (_selRedo.Count == 0)
            return false;

        SelectionEntry entry = _selRedo[^1];
        _selRedo.RemoveAt(_selRedo.Count - 1);
        ApplySelectionArray(entry.After);
        _selBaseline = entry.After;
        _selUndo.Add(entry);

        int limit = Math.Max(1, SelectionUndoLimit);
        while (_selUndo.Count > limit)
            _selUndo.RemoveAt(0);

        return true;
    }

    /// <summary>
    /// Undo whichever happened more recently on the integrated timeline: a selection change or a document op
    /// (backlog T9, controlled by <c>cl_editor_selection_undo</c>).
    /// </summary>
    public bool UndoWithSelection(out VmapUndoStepKind kind)
    {
        if (NextUndoIsSelection())
        {
            if (UndoSelection())
            {
                kind = VmapUndoStepKind.Selection;
                return true;
            }
        }

        if (Undo())
        {
            kind = VmapUndoStepKind.Edit;
            return true;
        }

        if (UndoSelection())
        {
            kind = VmapUndoStepKind.Selection;
            return true;
        }

        kind = VmapUndoStepKind.None;
        return false;
    }

    /// <inheritdoc cref="UndoWithSelection(out VmapUndoStepKind)"/>
    public bool UndoWithSelection() => UndoWithSelection(out _);

    /// <summary>
    /// Redo the next step in chronological order on the integrated edit + selection timeline (backlog T9).
    /// </summary>
    public bool RedoWithSelection(out VmapUndoStepKind kind)
    {
        if (NextRedoIsSelection())
        {
            if (RedoSelection())
            {
                kind = VmapUndoStepKind.Selection;
                return true;
            }
        }

        if (Redo())
        {
            kind = VmapUndoStepKind.Edit;
            return true;
        }

        if (RedoSelection())
        {
            kind = VmapUndoStepKind.Selection;
            return true;
        }

        kind = VmapUndoStepKind.None;
        return false;
    }

    /// <inheritdoc cref="RedoWithSelection(out VmapUndoStepKind)"/>
    public bool RedoWithSelection() => RedoWithSelection(out _);

    /// <summary>Clear the selection undo/redo history and re-anchor the baseline to the current selection.</summary>
    public void ClearSelectionHistory()
    {
        _selUndo.Clear();
        _selRedo.Clear();
        _selBaseline = CloneSelectionArray(Selection);
    }

    private bool NextUndoIsSelection()
    {
        if (_selUndo.Count == 0)
            return false;
        if (_undo.Count == 0)
            return true;
        return _selUndo[^1].Sequence > _undo[^1].Sequence;
    }

    private bool NextRedoIsSelection()
    {
        if (_selRedo.Count == 0)
            return false;
        if (_redo.Count == 0)
            return true;
        // Chronological replay: smaller sequence number occurred earlier, so redo it first.
        return _selRedo[^1].Sequence < _redo[^1].Sequence;
    }

    private void ApplySelectionArray(VmapSelection[] items)
    {
        Selection.Clear();
        for (int i = 0; i < items.Length; i++)
            Selection.Add(CloneSelectionItem(items[i]));
    }

    private static VmapSelection[] CloneSelectionArray(IReadOnlyList<VmapSelection> items)
    {
        if (items.Count == 0)
            return Array.Empty<VmapSelection>();
        var copy = new VmapSelection[items.Count];
        for (int i = 0; i < items.Count; i++)
            copy[i] = CloneSelectionItem(items[i]);
        return copy;
    }

    private static VmapSelection CloneSelectionItem(VmapSelection s) => new()
    {
        Kind = s.Kind,
        BrushId = s.BrushId,
        FaceIndex = s.FaceIndex,
        PatchId = s.PatchId,
        EntityId = s.EntityId,
        Vertices = s.Vertices is { Count: > 0 } ? s.Vertices.ToArray() : Array.Empty<Vector3>(),
    };

    private static bool SelectionsEqual(VmapSelection[] a, VmapSelection[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
            if (!SameTarget(a[i], b[i]))
                return false;
        return true;
    }

    private static string DescribeSelectionSnapshot(VmapSelection[] items)
    {
        if (items.Length == 0)
            return "Clear selection";
        if (items.Length == 1)
        {
            VmapSelection s = items[0];
            return s.Kind switch
            {
                VmapSelectionKind.Brush => $"Select brush #{s.BrushId}",
                VmapSelectionKind.Face => $"Select face {s.FaceIndex} of brush #{s.BrushId}",
                VmapSelectionKind.Edge => $"Select edge of brush #{s.BrushId}",
                VmapSelectionKind.Vertex => $"Select vertex of brush #{s.BrushId}",
                VmapSelectionKind.Patch => $"Select patch #{s.PatchId}",
                VmapSelectionKind.Entity => $"Select entity #{s.EntityId}",
                _ => "Selection change",
            };
        }
        return $"Select {items.Length} items";
    }

    /// <summary>
    /// Whether two selections point at the same thing — what shift-click uses to decide add versus remove.
    ///
    /// Every distinguishing field has to be compared, and which ones those are depends on the kind. Comparing
    /// only kind/brush/face reads two patches as identical (both leave BrushId at zero and FaceIndex at -1),
    /// so shift-clicking a second patch DESELECTS the first instead of adding it. The same goes for two
    /// entities, and for two vertices of one brush, which differ only in the position they carry.
    /// </summary>
    private static bool SameTarget(VmapSelection a, VmapSelection b)
    {
        if (a.Kind != b.Kind)
            return false;

        return a.Kind switch
        {
            VmapSelectionKind.Patch => a.PatchId == b.PatchId,
            VmapSelectionKind.Entity => a.EntityId == b.EntityId,
            VmapSelectionKind.Vertex or VmapSelectionKind.Edge =>
                a.BrushId == b.BrushId && SameVertices(a.Vertices, b.Vertices),
            _ => a.BrushId == b.BrushId && a.FaceIndex == b.FaceIndex,
        };
    }

    /// <summary>
    /// Positional identity for vertex and edge selections. Compared with a tolerance rather than exactly: a
    /// vertex position is re-derived from plane intersections each time it is picked, so the same corner can
    /// come back a few ulps apart between one click and the next.
    /// </summary>
    private static bool SameVertices(IReadOnlyList<Vector3> a, IReadOnlyList<Vector3> b)
    {
        if (a is null || b is null || a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
            if ((a[i] - b[i]).LengthSquared() > 1e-6f)
                return false;
        return true;
    }

    // ---- snapshot plumbing -------------------------------------------------------------------

    /// <summary>A journal entry: the label plus the touched brushes, patches, entities, blends, block delta, and decor delta.</summary>
    internal readonly record struct Entry(
        string Label,
        Dictionary<int, VmapBrush?> Before, Dictionary<int, VmapBrush?> After,
        Dictionary<int, VmapPatch?> PatchesBefore, Dictionary<int, VmapPatch?> PatchesAfter,
        Dictionary<int, VmapEntity?> EntitiesBefore, Dictionary<int, VmapEntity?> EntitiesAfter,
        List<BlendPatch> BlendBefore, List<BlendPatch> BlendAfter,
        bool RequiresFullRebuild,
        long Sequence = 0,
        VmapBlockDelta? BlockDelta = null,
        VmapDecorDelta? DecorDelta = null,
        Dictionary<int, VmapMesh?>? MeshesBefore = null,
        Dictionary<int, VmapMesh?>? MeshesAfter = null);

    /// <summary>A recorded selection-history transition (backlog T9).</summary>
    private readonly record struct SelectionEntry(
        string Label,
        VmapSelection[] Before,
        VmapSelection[] After,
        long Sequence);

    // ---- models. No op names the ones it moves (see VmapMeshCarry), so they are found by asking the same question.

    private sealed record MeshState(HashSet<int> Ids, Dictionary<int, VmapMesh> Near);

    private MeshState? CaptureMeshes(IVmapOp op)
    {
        // An op can bring the first models into a map without any.
        var near = new Dictionary<int, VmapMesh>();
        if (Document.Meshes.Count > 0)
        {
            foreach (VmapMesh mesh in VmapMeshCarry.CarriedBy(Document, new HashSet<int>(op.TouchedBrushIds)))
                near[mesh.Id] = mesh.Clone();
            if (op is SetObjectsOp set)
                foreach (int id in set.Meshes.Select(static m => m.Id).Concat(set.RemovedMeshIds))
                    if (Document.FindMesh(id) is { } mesh)
                        near[id] = mesh.Clone();
        }
        return near.Count == 0 && op is not (PasteOp or AddObjectsOp or SetObjectsOp)
            ? null : new MeshState(Document.Meshes.Select(static m => m.Id).ToHashSet(), near);
    }

    private (Dictionary<int, VmapMesh?> Before, Dictionary<int, VmapMesh?> After) CompareMeshes(MeshState? state)
    {
        var before = new Dictionary<int, VmapMesh?>();
        var after = new Dictionary<int, VmapMesh?>();
        if (state is null)
            return (before, after);
        foreach ((int id, VmapMesh old) in state.Near)
        {
            VmapMesh? now = Document.FindMesh(id);
            if (now is not null && now.Positions.SequenceEqual(old.Positions))
                continue;
            before[id] = old;
            after[id] = now?.Clone();
        }
        foreach (VmapMesh mesh in Document.Meshes)
            if (!state.Ids.Contains(mesh.Id))
            {
                before[mesh.Id] = null;
                after[mesh.Id] = mesh.Clone();
            }
        return (before, after);
    }

    private void RestoreMeshes(Dictionary<int, VmapMesh?>? snapshot)
    {
        if (snapshot is null)
            return;
        foreach ((int id, VmapMesh? saved) in snapshot)
        {
            int at = Document.Meshes.FindIndex(m => m.Id == id);
            if (saved is null)
            {
                if (at >= 0)
                    Document.Meshes.RemoveAt(at);
            }
            else if (at >= 0)
                Document.Meshes[at] = saved.Clone();
            else
                Document.Meshes.Add(saved.Clone());
        }
    }

    private void RecordDirtyMeshes(params Dictionary<int, VmapMesh?>?[] states)
    {
        foreach (Dictionary<int, VmapMesh?>? state in states)
            foreach (VmapMesh? mesh in state?.Values ?? Enumerable.Empty<VmapMesh?>())
                if (mesh is not null && mesh.TryGetBounds(out var lo, out var hi))
                    _incremental.RecordRegion(new VmapDirtyRegion(lo, hi));
    }

    private void RecordDirtyTransition(
        Dictionary<int, VmapBrush?> brushesBefore,
        Dictionary<int, VmapBrush?> brushesAfter,
        Dictionary<int, VmapPatch?> patchesBefore,
        Dictionary<int, VmapPatch?> patchesAfter,
        bool requiresFullRebuild)
    {
        if (requiresFullRebuild)
        {
            _incremental.MarkFullRebuildRequired();
            return;
        }

        if (brushesBefore.Count == 0 && brushesAfter.Count == 0
            && patchesBefore.Count == 0 && patchesAfter.Count == 0)
            return;

        var directRegions = new List<VmapDirtyRegion>(
            brushesBefore.Count + brushesAfter.Count + patchesBefore.Count + patchesAfter.Count);

        foreach (VmapBrush? b in brushesBefore.Values)
            if (_incremental.TryRecordBrush(b, out VmapDirtyRegion r))
                directRegions.Add(r);
        foreach (VmapBrush? b in brushesAfter.Values)
            if (_incremental.TryRecordBrush(b, out VmapDirtyRegion r))
                directRegions.Add(r);

        foreach (VmapPatch? p in patchesBefore.Values)
            if (_incremental.TryRecordPatch(p, out VmapDirtyRegion r))
                directRegions.Add(r);
        foreach (VmapPatch? p in patchesAfter.Values)
            if (_incremental.TryRecordPatch(p, out VmapDirtyRegion r))
                directRegions.Add(r);

        if (directRegions.Count > 0 && !_incremental.FullRebuildRequired)
        {
            HashSet<int>? skipIds = brushesBefore.Count > 0 ? new HashSet<int>(brushesBefore.Keys) : null;
            _incremental.RecordOverlappingNeighbors(Document, directRegions, skipIds);
        }
    }

    private static List<(int Id, int Width, int Height)>? CaptureBlendLayout(VmapDocument doc)
    {
        if (doc.BlendMaps.Count == 0)
            return null;
        var list = new List<(int Id, int Width, int Height)>(doc.BlendMaps.Count);
        for (int i = 0; i < doc.BlendMaps.Count; i++)
        {
            VmapBlendMap bm = doc.BlendMaps[i];
            if (bm.IsValid)
                list.Add((bm.Id, bm.Width, bm.Height));
        }
        return list;
    }

    private static bool BlendLayoutsEqual(List<(int Id, int Width, int Height)>? before, VmapDocument doc)
    {
        int beforeCount = before?.Count ?? 0;
        if (beforeCount == 0 && doc.BlendMaps.Count == 0)
            return true;

        int validAfter = 0;
        for (int i = 0; i < doc.BlendMaps.Count; i++)
        {
            VmapBlendMap bm = doc.BlendMaps[i];
            if (!bm.IsValid)
                continue;
            if (validAfter >= beforeCount)
                return false;
            (int id, int w, int h) = before![validAfter];
            if (bm.Id != id || bm.Width != w || bm.Height != h)
                return false;
            validAfter++;
        }
        return validAfter == beforeCount;
    }

    private static List<(int Id, string Name, bool Hidden)>? CaptureGroupLayout(VmapDocument doc)
    {
        if (doc.Groups.Count == 0)
            return null;
        var list = new List<(int Id, string Name, bool Hidden)>(doc.Groups.Count);
        for (int i = 0; i < doc.Groups.Count; i++)
        {
            VmapGroup g = doc.Groups[i];
            list.Add((g.Id, g.Name, g.Hidden));
        }
        return list;
    }

    private static bool GroupLayoutsEqual(List<(int Id, string Name, bool Hidden)>? before, VmapDocument doc)
    {
        int beforeCount = before?.Count ?? 0;
        if (beforeCount != doc.Groups.Count)
            return false;
        for (int i = 0; i < beforeCount; i++)
        {
            VmapGroup g = doc.Groups[i];
            (int id, string name, bool hidden) = before![i];
            if (g.Id != id || g.Hidden != hidden || !string.Equals(g.Name, name, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool EntitiesChangedMetadata(
        Dictionary<int, VmapEntity?> before,
        Dictionary<int, VmapEntity?> after)
    {
        foreach ((int id, VmapEntity? a) in before)
        {
            after.TryGetValue(id, out VmapEntity? b);
            if (a is null && b is null)
                continue;
            if (a is null || b is null)
                return true;
            if (!string.Equals(a.ClassName, b.ClassName, StringComparison.OrdinalIgnoreCase))
                return true;
            if (a.Fields.Count != b.Fields.Count)
                return true;
            foreach ((string k, string v) in a.Fields)
                if (!b.Fields.TryGetValue(k, out string? bv) || !string.Equals(v, bv, StringComparison.Ordinal))
                    return true;
        }

        foreach ((int id, VmapEntity? b) in after)
            if (b is not null && !before.ContainsKey(id))
                return true;

        return false;
    }

    // Applying the op already sorted out layout changes and unsnapshotted removals: those leave the entry's
    // full-rebuild flag set, and an atmosphere-only op leaves it clear.
    private static bool IsAtmosphereOnly(in Entry e)
        => !e.RequiresFullRebuild
            && e.Before.Count == 0 && e.PatchesBefore.Count == 0 && e.MeshesBefore is not { Count: > 0 }
            && e.BlendBefore.Count == 0 && e.BlendAfter.Count == 0
            && OnlyAtmosphereChanged(e.EntitiesBefore, e.EntitiesAfter);

    /// <summary>
    /// True when the entities differ, and only in their sky and weather keys. Those are drawn over the finished
    /// map, so such a step must not rebuild the world or mark its baked light as out of date.
    /// </summary>
    private static bool OnlyAtmosphereChanged(
        Dictionary<int, VmapEntity?> before,
        Dictionary<int, VmapEntity?> after)
    {
        bool changed = false;
        foreach ((int id, VmapEntity? a) in before)
        {
            after.TryGetValue(id, out VmapEntity? b);
            if (a is null && b is null)
                continue;
            if (a is null || b is null
                || !string.Equals(a.ClassName, b.ClassName, StringComparison.OrdinalIgnoreCase)
                || a.GroupId != b.GroupId
                || !a.BrushIds.SequenceEqual(b.BrushIds) || !a.PatchIds.SequenceEqual(b.PatchIds))
                return false;
            foreach (string key in a.Fields.Keys.Union(b.Fields.Keys))
            {
                a.Fields.TryGetValue(key, out string? av);
                b.Fields.TryGetValue(key, out string? bv);
                if (string.Equals(av, bv, StringComparison.Ordinal))
                    continue;
                if (!key.StartsWith(VmapBuildCache.AtmosphereKeyPrefix, StringComparison.Ordinal))
                    return false;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// A rectangle of one blend map's texels, before or after an op (backlog F2).
    ///
    /// A RECTANGLE rather than the whole map, and that is not a nicety: the journal keeps 256 entries with a
    /// before and an after, so whole-map snapshots of one painted wall would cost 128 MB.
    /// </summary>
    internal readonly record struct BlendPatch(int MapId, int X, int Y, int W, int H, byte[]? Texels);

    /// <summary>Copy the declared rectangles out of the live maps; a null block records "did not exist".</summary>
    private List<BlendPatch> SnapshotBlend(IReadOnlyList<VmapBlendRegion> regions)
    {
        var patches = new List<BlendPatch>(regions.Count);
        foreach (VmapBlendRegion r in regions)
        {
            if (Document.FindBlendMap(r.BlendMapId) is not { } map || !map.IsValid)
            {
                patches.Add(new BlendPatch(r.BlendMapId, 0, 0, 0, 0, null));
                continue;
            }
            VmapBlendRegion c = SetBlendRegionOp.Clamp(map, r);
            patches.Add(c.Width <= 0 || c.Height <= 0
                ? new BlendPatch(r.BlendMapId, 0, 0, 0, 0, null)
                : new BlendPatch(r.BlendMapId, c.X, c.Y, c.Width, c.Height,
                    map.CopyRegion(c.X, c.Y, c.Width, c.Height)));
        }
        return patches;
    }

    /// <summary>Put snapshotted rectangles back.</summary>
    private void RestoreBlend(List<BlendPatch> patches)
    {
        foreach (BlendPatch b in patches)
        {
            if (b.Texels is null || b.W <= 0 || b.H <= 0)
                continue;
            Document.FindBlendMap(b.MapId)?.PasteRegion(b.X, b.Y, b.W, b.H, b.Texels);
        }
    }

    /// <summary>Clone the given brushes; a null value records "did not exist".</summary>
    private Dictionary<int, VmapBrush?> Snapshot(IReadOnlyList<int> ids)
    {
        if (ids.Count == 0)
            return new Dictionary<int, VmapBrush?>();
        var map = new Dictionary<int, VmapBrush?>(ids.Count);
        for (int i = 0; i < ids.Count; i++)
        {
            int id = ids[i];
            map[id] = Document.FindBrush(id)?.Clone();
        }
        return map;
    }

    /// <summary>Clone the given patches; a null value records "did not exist".</summary>
    private Dictionary<int, VmapPatch?> SnapshotPatches(IReadOnlyList<int> ids)
    {
        if (ids.Count == 0)
            return new Dictionary<int, VmapPatch?>();
        var map = new Dictionary<int, VmapPatch?>(ids.Count);
        for (int i = 0; i < ids.Count; i++)
        {
            int id = ids[i];
            map[id] = Document.FindPatch(id)?.Clone();
        }
        return map;
    }

    /// <summary>Clone the given entities; a null value records "did not exist".</summary>
    private Dictionary<int, VmapEntity?> SnapshotEntities(IReadOnlyList<int> ids)
    {
        if (ids.Count == 0)
            return new Dictionary<int, VmapEntity?>();
        var map = new Dictionary<int, VmapEntity?>(ids.Count);
        for (int i = 0; i < ids.Count; i++)
        {
            int id = ids[i];
            map[id] = Document.FindEntity(id)?.Clone();
        }
        return map;
    }

    /// <summary>
    /// Restore an entity snapshot. Without this, undoing a paste that brought a brush entity along removes the
    /// geometry and leaves the entity behind, owning nothing.
    /// </summary>
    private void RestoreEntities(Dictionary<int, VmapEntity?> snapshot)
    {
        if (snapshot.Count == 0)
            return;
        HashSet<int>? toRemove = null;
        foreach ((int id, VmapEntity? saved) in snapshot)
        {
            if (saved is null)
            {
                (toRemove ??= new HashSet<int>()).Add(id);
                continue;
            }
            VmapEntity? live = Document.FindEntity(id);
            if (live is null)
            {
                Document.Entities.Add(saved.Clone());
                continue;
            }

            live.ClassName = saved.ClassName;
            live.Fields.Clear();
            foreach (KeyValuePair<string, string> kv in saved.Fields)
                live.Fields[kv.Key] = kv.Value;
            live.BrushIds.Clear();
            live.BrushIds.AddRange(saved.BrushIds);
            live.PatchIds.Clear();
            live.PatchIds.AddRange(saved.PatchIds);
            live.GroupId = saved.GroupId;
        }
        if (toRemove is not null)
            Document.Entities.RemoveAll(e => toRemove.Contains(e.Id));
    }

    /// <summary>Restore a patch snapshot, mirroring <see cref="Restore"/>'s replace / re-add / remove cases.</summary>
    private void RestorePatches(Dictionary<int, VmapPatch?> snapshot)
    {
        if (snapshot.Count == 0)
            return;
        HashSet<int>? toRemove = null;
        foreach ((int id, VmapPatch? saved) in snapshot)
        {
            if (saved is null)
            {
                (toRemove ??= new HashSet<int>()).Add(id);
                continue;
            }
            VmapPatch? live = Document.FindPatch(id);
            if (live is null)
            {
                Document.Patches.Add(saved.Clone());
                continue;
            }

            // Mutate in place rather than swapping the list entry: the pick index and any other cache keyed on
            // the patch OBJECT would otherwise keep pointing at the replaced instance.
            live.Material = saved.Material;
            live.Width = saved.Width;
            live.Height = saved.Height;
            live.SurfaceFlags = saved.SurfaceFlags;
            live.ContentFlags = saved.ContentFlags;
            live.Controls.Clear();
            live.Controls.AddRange(saved.Controls);
            live.ControlUvs.Clear();
            live.ControlUvs.AddRange(saved.ControlUvs);
            live.GroupId = saved.GroupId;
        }
        if (toRemove is not null)
            Document.Patches.RemoveAll(p => toRemove.Contains(p.Id));
    }

    /// <summary>Restore a snapshot: replace present brushes, re-add missing ones, remove ones that should not exist.</summary>
    private void Restore(Dictionary<int, VmapBrush?> snapshot)
    {
        if (snapshot.Count == 0)
            return;
        HashSet<int>? toRemove = null;
        foreach ((int id, VmapBrush? saved) in snapshot)
        {
            if (saved is null)
            {
                (toRemove ??= new HashSet<int>()).Add(id);
                continue;
            }
            VmapBrush? live = Document.FindBrush(id);
            if (live is null)
            {
                Document.Brushes.Add(saved.Clone());
                continue;
            }

            live.Faces.Clear();
            foreach (VmapFace f in saved.Clone().Faces)
                live.Faces.Add(f);
            live.IsDetail = saved.IsDetail;
            live.ContentFlags = saved.ContentFlags;
            // Restore the CLASSIFICATION too, not just the geometry. These two decide which gametype the brush
            // belongs to and whether it is pickable at all, so leaving them out makes undo a lossy operation
            // for anything an op reclassified.
            live.SubmodelIndex = saved.SubmodelIndex;
            live.IsToolBrush = saved.IsToolBrush;
            live.GroupId = saved.GroupId;
        }
        if (toRemove is not null)
            Document.Brushes.RemoveAll(b => toRemove.Contains(b.Id));
    }
}
