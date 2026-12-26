using System.Globalization;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Read-only summary of the active editor selection for the collapsible Inspector panel (backlog H4,
/// overhaul plan §5, mockup 1). Godot-free so snapshot construction, formatting, and op building are
/// fully unit-tested without a running Godot runtime.
/// </summary>
public readonly record struct EditorInspectorSnapshot
{
    public static readonly EditorInspectorSnapshot Empty = new()
    {
        HasSelection = false,
        SelectionTitle = "No selection",
        SelectionKindLabel = string.Empty,
        PrimaryIcon = EditorIconId.ToolSelect,
        SelectionCount = 0,
        BrushCount = 0,
        PatchCount = 0,
        EntityCount = 0,
        HasBounds = false,
        CanResize = false,
        Mins = Vector3.Zero,
        Maxs = Vector3.Zero,
        Center = Vector3.Zero,
        Size = Vector3.Zero,
        PrimaryMaterial = string.Empty,
        MaterialFaceCount = 0,
        IsDetail = null,
        GroupName = EditorInspectorModel.NoGroupLabel,
        GroupMemberCount = 0,
    };

    /// <summary>True when at least one valid document object is selected.</summary>
    public bool HasSelection { get; init; }

    /// <summary>Primary display title (e.g. <c>Brush #412</c>, <c>3 brushes</c>, <c>light "hall_01"</c>).</summary>
    public string SelectionTitle { get; init; }

    /// <summary>Short kind badge label (e.g. <c>Brush</c>, <c>Face</c>, <c>Patch</c>, <c>Entity</c>, <c>Mixed</c>).</summary>
    public string SelectionKindLabel { get; init; }

    /// <summary>Icon reflecting the primary selected object kind.</summary>
    public EditorIconId PrimaryIcon { get; init; }

    /// <summary>Total valid selection entries.</summary>
    public int SelectionCount { get; init; }

    /// <summary>Distinct live brushes referenced by the selection.</summary>
    public int BrushCount { get; init; }

    /// <summary>Distinct live bezier patches referenced by the selection.</summary>
    public int PatchCount { get; init; }

    /// <summary>Distinct live entities referenced by the selection.</summary>
    public int EntityCount { get; init; }

    /// <summary>True when world-space axis-aligned bounds could be resolved for the selection.</summary>
    public bool HasBounds { get; init; }

    /// <summary>True when typed Size edits can meaningfully scale this selection.</summary>
    public bool CanResize { get; init; }

    /// <summary>Axis-aligned bounds minimum corner in Quake coordinates.</summary>
    public Vector3 Mins { get; init; }

    /// <summary>Axis-aligned bounds maximum corner in Quake coordinates.</summary>
    public Vector3 Maxs { get; init; }

    /// <summary>World-space centre of the selection bounds in Quake coordinates.</summary>
    public Vector3 Center { get; init; }

    /// <summary>World-space extents (<c>Maxs - Mins</c>) in Quake units.</summary>
    public Vector3 Size { get; init; }

    /// <summary>
    /// Shared shader/material path across selected surfaces, <see cref="EditorInspectorModel.MixedLabel"/>
    /// when multiple distinct materials are present, or empty when no textured surface is selected.
    /// </summary>
    public string PrimaryMaterial { get; init; }

    /// <summary>Number of faces/patches inspected when resolving <see cref="PrimaryMaterial"/>.</summary>
    public int MaterialFaceCount { get; init; }

    /// <summary>
    /// Shared <see cref="VmapBrush.IsDetail"/> flag across selected brushes, or <c>null</c> when mixed or
    /// when no brushes are selected.
    /// </summary>
    public bool? IsDetail { get; init; }

    /// <summary>
    /// Shared group name, <see cref="EditorInspectorModel.NoGroupLabel"/> when ungrouped, or
    /// <see cref="EditorInspectorModel.MixedLabel"/> when selected objects span multiple groups.
    /// </summary>
    public string GroupName { get; init; }

    /// <summary>Total members in the shared group across the document (0 when ungrouped or mixed).</summary>
    public int GroupMemberCount { get; init; }
}

/// <summary>
/// Atomic composite <see cref="IVmapOp"/> wrapping multiple sub-ops into a single undoable step
/// (used by the Inspector when moving or rotating mixed brush + patch + entity selections).
/// Declares the union of all touched ids up front so <see cref="VmapEditSession"/> snapshots every
/// modified object before <see cref="Apply"/> runs.
/// </summary>
public sealed class CompositeVmapOp : IVmapBlockOp
{
    private readonly IVmapOp[] _ops;
    private readonly string _description;
    private readonly int[] _brushIds;
    private readonly int[] _patchIds;
    private readonly int[] _entityIds;
    private readonly VmapBlendRegion[] _blendRegions;
    private VmapBlockDelta? _lastBlockDelta;

    public CompositeVmapOp(string description, IReadOnlyList<IVmapOp> ops)
    {
        ArgumentNullException.ThrowIfNull(ops);
        _description = string.IsNullOrWhiteSpace(description) ? "Edit selection" : description.Trim();
        _ops = new IVmapOp[ops.Count];

        var brushes = new List<int>();
        var patches = new List<int>();
        var entities = new List<int>();
        var blend = new List<VmapBlendRegion>();

        for (int i = 0; i < ops.Count; i++)
        {
            IVmapOp op = ops[i] ?? throw new ArgumentNullException(nameof(ops), "Composite sub-op cannot be null.");
            _ops[i] = op;

            foreach (int id in op.TouchedBrushIds)
                if (!brushes.Contains(id))
                    brushes.Add(id);

            foreach (int id in op.TouchedPatchIds)
                if (!patches.Contains(id))
                    patches.Add(id);

            foreach (int id in op.TouchedEntityIds)
                if (!entities.Contains(id))
                    entities.Add(id);

            foreach (VmapBlendRegion region in op.TouchedBlendRegions)
                blend.Add(region);
        }

        _brushIds = brushes.ToArray();
        _patchIds = patches.ToArray();
        _entityIds = entities.ToArray();
        _blendRegions = blend.ToArray();
    }

    public IReadOnlyList<IVmapOp> SubOps => _ops;
    public IReadOnlyList<int> TouchedBrushIds => _brushIds;
    public IReadOnlyList<int> TouchedPatchIds => _patchIds;
    public IReadOnlyList<int> TouchedEntityIds => _entityIds;
    public IReadOnlyList<VmapBlendRegion> TouchedBlendRegions => _blendRegions;
    public VmapBlockDelta? LastBlockDelta => _lastBlockDelta;

    public string Describe() => _description;

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        _lastBlockDelta = null;
        if (_ops.Length == 0)
            return false;

        int initialBlockSize = doc.Blocks.BlockSize;
        List<VmapBlockCellDelta>? blockChanges = null;
        bool anyApplied = false;
        for (int i = 0; i < _ops.Length; i++)
        {
            // False means this child changed nothing. Earlier changes still need their undo entry.
            if (!_ops[i].Apply(doc))
                continue;
            anyApplied = true;

            if (_ops[i] is IVmapBlockOp blockOp && blockOp.LastBlockDelta is { IsEmpty: false } delta)
            {
                blockChanges ??= new List<VmapBlockCellDelta>(delta.Changes.Count);
                for (int c = 0; c < delta.Changes.Count; c++)
                    blockChanges.Add(delta.Changes[c]);
            }
        }

        if (anyApplied && ((blockChanges is { Count: > 0 }) || initialBlockSize != doc.Blocks.BlockSize))
        {
            _lastBlockDelta = new VmapBlockDelta(
                initialBlockSize,
                doc.Blocks.BlockSize,
                (IReadOnlyList<VmapBlockCellDelta>?)blockChanges ?? Array.Empty<VmapBlockCellDelta>());
        }

        return anyApplied;
    }
}

/// <summary>
/// Godot-free model and undoable op builders for the collapsible Inspector panel (backlog H4).
/// </summary>
public static class EditorInspectorModel
{
    /// <summary>Sentinel label displayed when selected objects disagree on material or group.</summary>
    public const string MixedLabel = "<mixed>";

    /// <summary>Label displayed when no selected object belongs to a named group.</summary>
    public const string NoGroupLabel = "None";

    /// <summary>Q3 native <c>CONTENTS_DETAIL</c> bit kept in sync with <see cref="VmapBrush.IsDetail"/>.</summary>
    public const int Q3ContentsDetail = 0x08000000;

    /// <summary>Minimum delta magnitude below which typed position/size/angle edits are treated as no-ops.</summary>
    public const float EditEpsilon = 1e-4f;

    /// <summary>Safe floor for typed target dimensions (in Quake units) to prevent degenerate brushes.</summary>
    public const float MinTargetExtent = 1f;

    /// <summary>Safe upper bound on any single-step resize scale factor.</summary>
    public const float MaxScaleFactor = 1000f;

    /// <summary>
    /// Build a read-only <see cref="EditorInspectorSnapshot"/> describing <paramref name="selection"/>
    /// against <paramref name="doc"/>.
    /// </summary>
    public static EditorInspectorSnapshot BuildSnapshot(
        VmapDocument? doc,
        IReadOnlyList<VmapSelection>? selection,
        EntityDefs? defs = null)
    {
        if (doc is null || selection is null || selection.Count == 0)
            return EditorInspectorSnapshot.Empty;

        ExtractSelectionIds(
            doc,
            selection,
            out List<int> brushIds,
            out List<int> patchIds,
            out List<int> entityIds,
            out int validCount,
            out VmapSelection firstValid,
            out bool mixedKinds);

        if (validCount == 0)
            return EditorInspectorSnapshot.Empty;

        string title = FormatSelectionTitle(doc, validCount, firstValid, mixedKinds, brushIds.Count, patchIds.Count, entityIds.Count);
        string kindLabel = mixedKinds ? "Mixed" : FormatKindLabel(firstValid.Kind);
        EditorIconId primaryIcon = ResolvePrimaryIcon(doc, firstValid, mixedKinds);

        bool hasBounds = VmapEdit.TryGetSelectionBounds(
            doc, brushIds, patchIds, entityIds, defs, out Vector3 mins, out Vector3 maxs);
        Vector3 center = hasBounds ? (mins + maxs) * 0.5f : Vector3.Zero;
        Vector3 size = hasBounds ? maxs - mins : Vector3.Zero;

        bool canResize = hasBounds && CanResizeSelection(doc, brushIds, patchIds, entityIds);

        ResolveMaterial(doc, selection, out string primaryMaterial, out int materialFaceCount);
        bool? isDetail = ResolveDetailState(doc, brushIds);
        ResolveGroup(doc, brushIds, patchIds, entityIds, out string groupName, out int groupMemberCount);

        return new EditorInspectorSnapshot
        {
            HasSelection = true,
            SelectionTitle = title,
            SelectionKindLabel = kindLabel,
            PrimaryIcon = primaryIcon,
            SelectionCount = validCount,
            BrushCount = brushIds.Count,
            PatchCount = patchIds.Count,
            EntityCount = entityIds.Count,
            HasBounds = hasBounds,
            CanResize = canResize,
            Mins = mins,
            Maxs = maxs,
            Center = center,
            Size = size,
            PrimaryMaterial = primaryMaterial,
            MaterialFaceCount = materialFaceCount,
            IsDetail = isDetail,
            GroupName = groupName,
            GroupMemberCount = groupMemberCount,
        };
    }

    /// <summary>
    /// Build an undoable op translating the selected brushes, patches, and/or entities so the selection's
    /// bounding-box centre lands on <paramref name="targetCenter"/>. Returns <c>null</c> when nothing is
    /// selected, the target is non-finite, or the delta is negligibly small.
    /// </summary>
    public static IVmapOp? BuildMoveToCenterOp(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        Vector3 targetCenter,
        bool textureLock,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(selection);

        if (!IsFinite(targetCenter) || selection.Count == 0)
            return null;

        ExtractSelectionIds(doc, selection, out List<int> brushIds, out List<int> patchIds, out List<int> entityIds, out _, out _, out _);
        if (brushIds.Count == 0 && patchIds.Count == 0 && entityIds.Count == 0)
            return null;

        if (!VmapEdit.TryGetSelectionBounds(doc, brushIds, patchIds, entityIds, defs, out Vector3 mins, out Vector3 maxs))
            return null;

        Vector3 currentCenter = (mins + maxs) * 0.5f;
        Vector3 delta = targetCenter - currentCenter;
        if (delta.LengthSquared() < EditEpsilon * EditEpsilon)
            return null;

        // Avoid double-translating geometry owned by a selected brush entity.
        if (entityIds.Count > 0)
            RemoveEntityOwnedGeometry(doc, entityIds, brushIds, patchIds);

        var subOps = new List<IVmapOp>(3);
        if (brushIds.Count > 0)
            subOps.Add(new TranslateBrushesOp(brushIds, delta, textureLock));
        if (patchIds.Count > 0)
            subOps.Add(new TranslatePatchesOp(patchIds, delta));
        if (entityIds.Count > 0)
            subOps.Add(new MoveEntitiesOp(entityIds, delta, doc, textureLock));

        if (subOps.Count == 0)
            return null;
        if (subOps.Count == 1)
            return subOps[0];

        int total = brushIds.Count + patchIds.Count + entityIds.Count;
        return new CompositeVmapOp($"Move {total} objects", subOps);
    }

    /// <summary>
    /// Build a <see cref="ScaleSelectionOp"/> resizing the current selection around its bounding-box centre
    /// to <paramref name="targetSize"/>. Safely clamps zero, negative, or degenerate extents and leaves
    /// zero-thickness axes (such as flat patches) unscaled. Returns <c>null</c> when no change results.
    /// </summary>
    public static ScaleSelectionOp? BuildResizeOp(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        Vector3 targetSize,
        bool textureLock,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(selection);

        if (!IsFinite(targetSize) || selection.Count == 0)
            return null;

        ExtractSelectionIds(doc, selection, out List<int> brushIds, out List<int> patchIds, out List<int> entityIds, out _, out _, out _);
        if (!CanResizeSelection(doc, brushIds, patchIds, entityIds))
            return null;

        if (!VmapEdit.TryGetSelectionBounds(doc, brushIds, patchIds, entityIds, defs, out Vector3 mins, out Vector3 maxs))
            return null;

        Vector3 currentSize = maxs - mins;
        Vector3 center = (mins + maxs) * 0.5f;

        var scale = new Vector3(
            ComputeAxisScale(currentSize.X, targetSize.X),
            ComputeAxisScale(currentSize.Y, targetSize.Y),
            ComputeAxisScale(currentSize.Z, targetSize.Z));

        if ((scale - Vector3.One).LengthSquared() < EditEpsilon * EditEpsilon)
            return null;

        return new ScaleSelectionOp(brushIds, patchIds, center, scale, textureLock, entityIds, doc);
    }

    /// <summary>
    /// Build an undoable rotation op turning the selection around its bounding-box centre by
    /// <paramref name="degrees"/> around <paramref name="axis"/>. Returns <see cref="RotateSelectionOp"/>
    /// for brush/patch selections, <see cref="RotateEntitiesOp"/> for Z-axis point-entity turns, or a
    /// <see cref="CompositeVmapOp"/> when both geometry and point entities are selected together.
    /// </summary>
    public static IVmapOp? BuildRotateOp(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        Vector3 axis,
        float degrees,
        bool textureLock,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(selection);

        if (!IsFinite(axis) || !float.IsFinite(degrees) || MathF.Abs(degrees) < EditEpsilon || selection.Count == 0)
            return null;

        float axisLen = axis.Length();
        if (axisLen < 1e-6f)
            return null;
        Vector3 axisNorm = axis / axisLen;

        ExtractSelectionIds(doc, selection, out List<int> brushIds, out List<int> patchIds, out List<int> entityIds, out _, out _, out _);
        if (brushIds.Count == 0 && patchIds.Count == 0 && entityIds.Count == 0)
            return null;

        if (!VmapEdit.TryGetSelectionBounds(doc, brushIds, patchIds, entityIds, defs, out Vector3 mins, out Vector3 maxs))
            return null;

        Vector3 center = (mins + maxs) * 0.5f;

        // Fold brush-entity geometry into the geometry sets, and isolate point entities for yaw rotation.
        var pointEntityIds = new List<int>();
        foreach (int id in entityIds)
        {
            if (doc.FindEntity(id) is not { } ent)
                continue;

            if (ent.IsBrushEntity)
            {
                foreach (int bid in ent.BrushIds)
                    if (!brushIds.Contains(bid))
                        brushIds.Add(bid);
                foreach (int pid in ent.PatchIds)
                    if (!patchIds.Contains(pid))
                        patchIds.Add(pid);
            }
            else
            {
                pointEntityIds.Add(id);
            }
        }

        bool hasGeometry = brushIds.Count > 0 || patchIds.Count > 0;
        bool isYawAxis = MathF.Abs(axisNorm.Z) > 0.999f;
        bool hasRotatableEntities = pointEntityIds.Count > 0 && isYawAxis;

        if (!hasGeometry && !hasRotatableEntities)
            return null;

        RotateSelectionOp? geomOp = hasGeometry
            ? new RotateSelectionOp(brushIds, patchIds, center, axisNorm, degrees, textureLock)
            : null;

        RotateEntitiesOp? entOp = hasRotatableEntities
            ? new RotateEntitiesOp(pointEntityIds, center, degrees * MathF.Sign(axisNorm.Z))
            : null;

        if (geomOp is not null && entOp is null)
            return geomOp;
        if (geomOp is null && entOp is not null)
            return entOp;

        int total = brushIds.Count + patchIds.Count + pointEntityIds.Count;
        return new CompositeVmapOp(
            string.Create(CultureInfo.InvariantCulture, $"Rotate {total} objects by {degrees:0.#}°"),
            new IVmapOp[] { geomOp!, entOp! });
    }

    /// <summary>
    /// Build an undoable <see cref="SetObjectsOp"/> toggling structural (<c>false</c>) vs detail (<c>true</c>)
    /// on every selected brush whose current state differs. Keeps both <see cref="VmapBrush.IsDetail"/> and
    /// Q3 <see cref="Q3ContentsDetail"/> content flags synchronized. Returns <c>null</c> when no selected
    /// brush needs changing.
    /// </summary>
    public static IVmapOp? BuildSetDetailOp(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        bool detail)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(selection);

        if (selection.Count == 0)
            return null;

        ExtractSelectionIds(doc, selection, out List<int> brushIds, out _, out _, out _, out _, out _);
        if (brushIds.Count == 0)
            return null;

        var updated = new List<VmapBrush>(brushIds.Count);
        foreach (int id in brushIds)
        {
            if (doc.FindBrush(id) is not { } live)
                continue;

            bool contentMatches = ((live.ContentFlags & Q3ContentsDetail) != 0) == detail;
            bool facesMatch = true;
            for (int i = 0; i < live.Faces.Count; i++)
            {
                if (((live.Faces[i].ContentFlags & Q3ContentsDetail) != 0) != detail)
                {
                    facesMatch = false;
                    break;
                }
            }

            if (live.IsDetail == detail && contentMatches && facesMatch)
                continue;

            VmapBrush copy = live.Clone();
            copy.IsDetail = detail;
            copy.ContentFlags = detail
                ? (copy.ContentFlags | Q3ContentsDetail)
                : (copy.ContentFlags & ~Q3ContentsDetail);
            for (int i = 0; i < copy.Faces.Count; i++)
            {
                copy.Faces[i].ContentFlags = detail
                    ? (copy.Faces[i].ContentFlags | Q3ContentsDetail)
                    : (copy.Faces[i].ContentFlags & ~Q3ContentsDetail);
            }
            updated.Add(copy);
        }

        if (updated.Count == 0)
            return null;

        string kindWord = detail ? "detail" : "structural";
        string desc = $"Mark {updated.Count} brush{(updated.Count == 1 ? "" : "es")} {kindWord}";
        return new SetObjectsOp(
            updated,
            Array.Empty<VmapPatch>(),
            Array.Empty<VmapEntity>(),
            Array.Empty<int>(),
            Array.Empty<int>(),
            Array.Empty<int>(),
            description: desc);
    }

    /// <summary>
    /// Culture-invariant numeric coordinate parser accepting integers, decimals, leading signs,
    /// surrounding whitespace, and an optional trailing <c>u</c>/<c>U</c> unit suffix.
    /// Rejects non-finite values, commas, and malformed suffixes.
    /// </summary>
    public static bool TryParseCoord(string? text, out float value)
    {
        value = 0f;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.Length == 0)
            return false;

        if (span[^1] is 'u' or 'U')
            span = span[..^1].TrimEnd();

        if (span.Length == 0)
            return false;

        const NumberStyles Styles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!float.TryParse(span, Styles, CultureInfo.InvariantCulture, out float parsed) || !float.IsFinite(parsed))
            return false;

        value = parsed == 0f ? 0f : parsed;
        return true;
    }

    /// <summary>
    /// Culture-invariant angle parser accepting integers, decimals, leading signs, and an optional
    /// trailing <c>°</c> or <c>deg</c> suffix.
    /// </summary>
    public static bool TryParseAngle(string? text, out float degrees)
    {
        degrees = 0f;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.Length == 0)
            return false;

        if (span[^1] == '°')
            span = span[..^1].TrimEnd();
        else if (span.EndsWith("deg", StringComparison.OrdinalIgnoreCase))
            span = span[..^3].TrimEnd();

        if (span.Length == 0)
            return false;

        const NumberStyles Styles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!float.TryParse(span, Styles, CultureInfo.InvariantCulture, out float parsed) || !float.IsFinite(parsed))
            return false;

        degrees = parsed == 0f ? 0f : parsed;
        return true;
    }

    /// <summary>Format a coordinate or dimension for Inspector <c>LineEdit</c> display (invariant culture).</summary>
    public static string FormatCoord(float value)
    {
        if (!float.IsFinite(value) || MathF.Abs(value) < 0.0005f)
            return "0";
        return value.ToString("0.##", CultureInfo.InvariantCulture);
    }

    /// <summary>Format <see cref="EditorInspectorSnapshot.PrimaryMaterial"/> concisely for UI display.</summary>
    public static string FormatDisplayMaterial(string? material)
    {
        if (string.IsNullOrWhiteSpace(material))
            return "(none)";
        if (string.Equals(material, MixedLabel, StringComparison.Ordinal))
            return MixedLabel;
        string shortName = EditorStatusFormatter.FormatShortMaterial(material);
        return shortName.Length > 0 ? shortName : "(none)";
    }

    // ---- Internal helpers ----

    private static float ComputeAxisScale(float currentExtent, float targetExtent)
    {
        if (currentExtent < EditEpsilon)
            return 1f;
        if (MathF.Abs(targetExtent - currentExtent) < EditEpsilon)
            return 1f;

        float safeTarget = MathF.Max(MinTargetExtent, targetExtent);
        return Math.Clamp(safeTarget / currentExtent, ScaleSelectionOp.MinFactor, MaxScaleFactor);
    }

    private static bool IsFinite(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool CanResizeSelection(
        VmapDocument doc,
        IReadOnlyList<int> brushIds,
        IReadOnlyList<int> patchIds,
        IReadOnlyList<int> entityIds)
    {
        if (brushIds.Count > 0 || patchIds.Count > 0)
            return true;

        int pointEntities = 0;
        for (int i = 0; i < entityIds.Count; i++)
        {
            if (doc.FindEntity(entityIds[i]) is not { } ent)
                continue;
            if (ent.IsBrushEntity)
                return true;
            pointEntities++;
        }
        return pointEntities >= 2;
    }

    private static void RemoveEntityOwnedGeometry(
        VmapDocument doc,
        IReadOnlyList<int> entityIds,
        List<int> brushIds,
        List<int> patchIds)
    {
        for (int i = 0; i < entityIds.Count; i++)
        {
            if (doc.FindEntity(entityIds[i]) is not { IsBrushEntity: true } ent)
                continue;
            for (int b = 0; b < ent.BrushIds.Count; b++)
                brushIds.Remove(ent.BrushIds[b]);
            for (int p = 0; p < ent.PatchIds.Count; p++)
                patchIds.Remove(ent.PatchIds[p]);
        }
    }

    private static void ExtractSelectionIds(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        out List<int> brushIds,
        out List<int> patchIds,
        out List<int> entityIds,
        out int validCount,
        out VmapSelection firstValid,
        out bool mixedKinds)
    {
        brushIds = new List<int>();
        patchIds = new List<int>();
        entityIds = new List<int>();
        validCount = 0;
        firstValid = VmapSelection.None;
        mixedKinds = false;

        for (int i = 0; i < selection.Count; i++)
        {
            VmapSelection s = selection[i];
            if (s.IsEmpty)
                continue;

            bool exists = false;
            switch (s.Kind)
            {
                case VmapSelectionKind.Brush:
                case VmapSelectionKind.Face:
                case VmapSelectionKind.Edge:
                case VmapSelectionKind.Vertex:
                    if (s.BrushId != 0 && doc.FindBrush(s.BrushId) is not null)
                    {
                        exists = true;
                        if (!brushIds.Contains(s.BrushId))
                            brushIds.Add(s.BrushId);
                    }
                    break;

                case VmapSelectionKind.Patch:
                    if (s.PatchId != 0 && doc.FindPatch(s.PatchId) is not null)
                    {
                        exists = true;
                        if (!patchIds.Contains(s.PatchId))
                            patchIds.Add(s.PatchId);
                    }
                    break;

                case VmapSelectionKind.Entity:
                    if (s.EntityId != 0 && doc.FindEntity(s.EntityId) is not null)
                    {
                        exists = true;
                        if (!entityIds.Contains(s.EntityId))
                            entityIds.Add(s.EntityId);
                    }
                    break;
            }

            if (!exists)
                continue;

            if (validCount == 0)
                firstValid = s;
            else if (s.Kind != firstValid.Kind)
                mixedKinds = true;

            validCount++;
        }
    }

    private static string FormatSelectionTitle(
        VmapDocument doc,
        int validCount,
        VmapSelection firstValid,
        bool mixedKinds,
        int brushCount,
        int patchCount,
        int entityCount)
    {
        if (validCount == 1)
        {
            string? entityLabel = firstValid.Kind == VmapSelectionKind.Entity
                ? FormatSingleEntityLabel(doc, firstValid.EntityId)
                : null;
            return EditorStatusFormatter.FormatSelectionSummary(
                count: 1,
                kind: firstValid.Kind,
                brushId: firstValid.BrushId,
                faceIndex: firstValid.FaceIndex,
                patchId: firstValid.PatchId,
                entityId: firstValid.EntityId,
                entityLabel: entityLabel,
                mixed: false);
        }

        if (mixedKinds)
            return $"{validCount.ToString(CultureInfo.InvariantCulture)} items";

        int count = firstValid.Kind switch
        {
            VmapSelectionKind.Brush => brushCount,
            VmapSelectionKind.Patch => patchCount,
            VmapSelectionKind.Entity => entityCount,
            _ => validCount,
        };

        return EditorStatusFormatter.FormatSelectionSummary(count, firstValid.Kind, mixed: false);
    }

    private static string FormatSingleEntityLabel(VmapDocument doc, int entityId)
    {
        if (doc.FindEntity(entityId) is not { } ent)
            return $"Entity #{entityId.ToString(CultureInfo.InvariantCulture)}";

        string cls = ent.ClassName?.Trim() ?? string.Empty;
        if (ent.Fields.TryGetValue("targetname", out string? tn) && !string.IsNullOrWhiteSpace(tn))
        {
            string trimmed = tn.Trim();
            return cls.Length > 0
                ? $"{cls} \"{trimmed}\""
                : $"Entity #{entityId.ToString(CultureInfo.InvariantCulture)} \"{trimmed}\"";
        }

        return cls.Length > 0
            ? $"{cls} #{entityId.ToString(CultureInfo.InvariantCulture)}"
            : $"Entity #{entityId.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string FormatKindLabel(VmapSelectionKind kind) => kind switch
    {
        VmapSelectionKind.Brush => "Brush",
        VmapSelectionKind.Face => "Face",
        VmapSelectionKind.Edge => "Edge",
        VmapSelectionKind.Vertex => "Vertex",
        VmapSelectionKind.Patch => "Patch",
        VmapSelectionKind.Entity => "Entity",
        _ => string.Empty,
    };

    private static EditorIconId ResolvePrimaryIcon(VmapDocument doc, VmapSelection firstValid, bool mixedKinds)
    {
        if (mixedKinds)
            return EditorIconId.ToolSelect;

        return firstValid.Kind switch
        {
            VmapSelectionKind.Brush => EditorIconId.ToolBrush,
            VmapSelectionKind.Face => EditorIconId.ToolFace,
            VmapSelectionKind.Edge => EditorIconId.ToolEdge,
            VmapSelectionKind.Vertex => EditorIconId.ToolVertex,
            VmapSelectionKind.Patch => EditorIconId.ToolPatch,
            VmapSelectionKind.Entity => doc.FindEntity(firstValid.EntityId) is { } ent
                && EntityDefs.CategoryFor(ent.ClassName) == "light"
                    ? EditorIconId.ToolLight
                    : EditorIconId.ToolEntity,
            _ => EditorIconId.ToolSelect,
        };
    }

    private static void ResolveMaterial(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        out string primaryMaterial,
        out int faceCount)
    {
        bool hasAny = false;
        bool mixed = false;
        string primary = string.Empty;
        int counted = 0;

        var seenBrushes = new HashSet<int>();
        var seenFaces = new HashSet<(int BrushId, int FaceIndex)>();
        var seenPatches = new HashSet<int>();
        var seenEntities = new HashSet<int>();

        void Note(string? mat)
        {
            string m = mat?.Trim() ?? string.Empty;
            counted++;
            if (!hasAny)
            {
                hasAny = true;
                primary = m;
            }
            else if (!mixed && !string.Equals(primary, m, StringComparison.OrdinalIgnoreCase))
            {
                mixed = true;
                primary = MixedLabel;
            }
        }

        void NoteBrush(int brushId)
        {
            if (!seenBrushes.Add(brushId) || doc.FindBrush(brushId) is not { } b)
                return;
            for (int f = 0; f < b.Faces.Count; f++)
                Note(b.Faces[f].Material);
        }

        void NotePatch(int patchId)
        {
            if (!seenPatches.Add(patchId) || doc.FindPatch(patchId) is not { } p)
                return;
            Note(p.Material);
        }

        for (int i = 0; i < selection.Count; i++)
        {
            VmapSelection s = selection[i];
            switch (s.Kind)
            {
                case VmapSelectionKind.Face:
                    if (s.BrushId != 0 && s.FaceIndex >= 0
                        && seenFaces.Add((s.BrushId, s.FaceIndex))
                        && doc.FindBrush(s.BrushId) is { } fb
                        && s.FaceIndex < fb.Faces.Count)
                    {
                        Note(fb.Faces[s.FaceIndex].Material);
                    }
                    break;

                case VmapSelectionKind.Brush:
                case VmapSelectionKind.Edge:
                case VmapSelectionKind.Vertex:
                    if (s.BrushId != 0)
                        NoteBrush(s.BrushId);
                    break;

                case VmapSelectionKind.Patch:
                    if (s.PatchId != 0)
                        NotePatch(s.PatchId);
                    break;

                case VmapSelectionKind.Entity:
                    if (s.EntityId != 0 && seenEntities.Add(s.EntityId)
                        && doc.FindEntity(s.EntityId) is { IsBrushEntity: true } ent)
                    {
                        for (int bi = 0; bi < ent.BrushIds.Count; bi++)
                            NoteBrush(ent.BrushIds[bi]);
                        for (int pi = 0; pi < ent.PatchIds.Count; pi++)
                            NotePatch(ent.PatchIds[pi]);
                    }
                    break;
            }
        }

        primaryMaterial = hasAny ? primary : string.Empty;
        faceCount = counted;
    }

    private static bool? ResolveDetailState(VmapDocument doc, IReadOnlyList<int> brushIds)
    {
        if (brushIds.Count == 0)
            return null;

        bool? shared = null;
        for (int i = 0; i < brushIds.Count; i++)
        {
            if (doc.FindBrush(brushIds[i]) is not { } b)
                continue;
            if (!shared.HasValue)
                shared = b.IsDetail;
            else if (shared.Value != b.IsDetail)
                return null;
        }
        return shared;
    }

    private static void ResolveGroup(
        VmapDocument doc,
        IReadOnlyList<int> brushIds,
        IReadOnlyList<int> patchIds,
        IReadOnlyList<int> entityIds,
        out string groupName,
        out int memberCount)
    {
        bool hasAny = false;
        int sharedGroupId = 0;
        bool mixed = false;

        void NoteGroup(int rawGroupId)
        {
            int effectiveId = rawGroupId != 0 && doc.FindGroup(rawGroupId) is not null ? rawGroupId : 0;
            if (!hasAny)
            {
                hasAny = true;
                sharedGroupId = effectiveId;
            }
            else if (sharedGroupId != effectiveId)
            {
                mixed = true;
            }
        }

        for (int i = 0; i < brushIds.Count; i++)
            if (doc.FindBrush(brushIds[i]) is { } b)
                NoteGroup(b.GroupId);

        for (int i = 0; i < patchIds.Count; i++)
            if (doc.FindPatch(patchIds[i]) is { } p)
                NoteGroup(p.GroupId);

        for (int i = 0; i < entityIds.Count; i++)
            if (doc.FindEntity(entityIds[i]) is { } e)
                NoteGroup(e.GroupId);

        if (!hasAny || (!mixed && sharedGroupId == 0))
        {
            groupName = NoGroupLabel;
            memberCount = 0;
            return;
        }

        if (mixed)
        {
            groupName = MixedLabel;
            memberCount = 0;
            return;
        }

        VmapGroup? group = doc.FindGroup(sharedGroupId);
        if (group is null || string.IsNullOrWhiteSpace(group.Name))
        {
            groupName = NoGroupLabel;
            memberCount = 0;
            return;
        }

        groupName = group.Name;
        memberCount = CountGroupMembers(doc, sharedGroupId);
    }

    private static int CountGroupMembers(VmapDocument doc, int groupId)
    {
        int count = 0;
        for (int i = 0; i < doc.Brushes.Count; i++)
            if (doc.Brushes[i].GroupId == groupId)
                count++;
        for (int i = 0; i < doc.Patches.Count; i++)
            if (doc.Patches[i].GroupId == groupId)
                count++;
        for (int i = 0; i < doc.Entities.Count; i++)
            if (doc.Entities[i].GroupId == groupId)
                count++;
        return count;
    }
}
