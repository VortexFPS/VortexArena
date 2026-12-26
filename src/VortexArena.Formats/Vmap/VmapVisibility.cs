using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// What the editor is currently SHOWING: one object, read by everything that has to agree about it (backlog
/// F9, and the per-group half of F8).
///
/// One object rather than a field per consumer, because the failure this must not have is a brush you can
/// click but cannot see — or worse, one you can see and cannot click. The renderer and the picker each used
/// to carry their own copy of the filter, hand-synced at the call site; adding region, ad-hoc hide and group
/// visibility to both of those is how they drift apart.
///
/// This is VIEW state, not document state. It is not saved, not replicated and not undoable: what one mapper
/// has narrowed their view to is their business, and a co-editing peer's region has nothing to do with yours.
/// The one exception is a group's own <see cref="VmapGroup.Hidden"/> flag, which IS document state — that is
/// a property of the map, and it lands here through <see cref="HiddenGroups"/>.
///
/// Two places this must deliberately NOT reach, and both would read as bugs if it did:
/// the shadow trace (narrowing your view would change the map's lighting) and the playtest collision build
/// (you would walk through everything you had hidden). Both take the gametype filter alone.
/// </summary>
public sealed class VmapVisibility
{
    /// <summary>Show q3map2 tool brushes (hint/skip/clip/trigger/caulk) as ordinary geometry.</summary>
    public bool IncludeToolBrushes { get; set; }

    // ---- Kind-level filter toggles (backlog T14) ------------------------------------------------
    private bool _hideCurves;
    private bool _hideDetail;
    private bool _hideTriggers;
    private bool _hideLights;
    private bool _hideWorld;
    private bool _hideEntities;
    private bool _hideBlocks;

    /// <summary>Hide all bezier patch curves (backlog T14).</summary>
    public bool HideCurves
    {
        get => _hideCurves;
        set { if (_hideCurves != value) { _hideCurves = value; Bump(); } }
    }

    /// <summary>Hide detail brushes (<see cref="VmapBrush.IsDetail"/>) (backlog T14).</summary>
    public bool HideDetail
    {
        get => _hideDetail;
        set { if (_hideDetail != value) { _hideDetail = value; Bump(); } }
    }

    /// <summary>Hide trigger entities and trigger volumes (backlog T14).</summary>
    public bool HideTriggers
    {
        get => _hideTriggers;
        set { if (_hideTriggers != value) { _hideTriggers = value; Bump(); } }
    }

    /// <summary>Hide light entities (backlog T14).</summary>
    public bool HideLights
    {
        get => _hideLights;
        set { if (_hideLights != value) { _hideLights = value; Bump(); } }
    }

    /// <summary>Hide structural worldspawn brushes (backlog T14).</summary>
    public bool HideWorld
    {
        get => _hideWorld;
        set { if (_hideWorld != value) { _hideWorld = value; Bump(); } }
    }

    /// <summary>Hide all non-worldspawn point and brush entities (backlog T14).</summary>
    public bool HideEntities
    {
        get => _hideEntities;
        set { if (_hideEntities != value) { _hideEntities = value; Bump(); } }
    }

    /// <summary>Hide block-layer geometry (backlog T14 / K1).</summary>
    public bool HideBlocks
    {
        get => _hideBlocks;
        set { if (_hideBlocks != value) { _hideBlocks = value; Bump(); } }
    }

    /// <summary>
    /// Brush ids owned by trigger entities (populated by <see cref="SyncDocumentKinds"/> so newly created
    /// <c>trigger_*</c> brush entities without a compiled submodel index are filtered accurately).
    /// </summary>
    public HashSet<int> TriggerBrushIds { get; } = new();

    /// <summary>Brush ids owned by any non-worldspawn brush entity (populated by <see cref="SyncDocumentKinds"/>).</summary>
    public HashSet<int> EntityOwnedBrushIds { get; } = new();

    /// <summary>Brush ids tagged as block geometry (for <see cref="HideBlocks"/>).</summary>
    public HashSet<int> BlockBrushIds { get; } = new();

    /// <summary>True when at least one kind-level filter toggle is active.</summary>
    public bool HasKindFilters =>
        _hideCurves || _hideDetail || _hideTriggers || _hideLights || _hideWorld || _hideEntities || _hideBlocks;

    /// <summary>Count of active kind-level filter toggles.</summary>
    public int ActiveKindFilterCount =>
        (_hideCurves ? 1 : 0) + (_hideDetail ? 1 : 0) + (_hideTriggers ? 1 : 0)
        + (_hideLights ? 1 : 0) + (_hideWorld ? 1 : 0) + (_hideEntities ? 1 : 0) + (_hideBlocks ? 1 : 0);

    /// <summary>Clear all kind-level filter toggles (backlog T14).</summary>
    public void ResetKindFilters()
    {
        if (!HasKindFilters)
            return;
        _hideCurves = false;
        _hideDetail = false;
        _hideTriggers = false;
        _hideLights = false;
        _hideWorld = false;
        _hideEntities = false;
        _hideBlocks = false;
        Bump();
    }

    /// <summary>
    /// Populate <see cref="TriggerBrushIds"/> and <see cref="EntityOwnedBrushIds"/> from the live document's
    /// brush-entity ownership lists so kind filters stay accurate for newly authored brush entities.
    /// </summary>
    public void SyncDocumentKinds(VmapDocument? doc)
    {
        TriggerBrushIds.Clear();
        EntityOwnedBrushIds.Clear();
        if (doc is null)
            return;

        foreach (VmapEntity e in doc.Entities)
        {
            if (!e.IsBrushEntity || string.Equals(e.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                continue;
            bool isTrigger = IsTriggerEntity(e);
            foreach (int bid in e.BrushIds)
            {
                EntityOwnedBrushIds.Add(bid);
                if (isTrigger)
                    TriggerBrushIds.Add(bid);
            }
        }
    }

    /// <summary>
    /// Inline-model indices the GAMETYPE filter hides. The oldest of these axes, and the only one that also
    /// reaches collision and lighting.
    /// </summary>
    public HashSet<int> HiddenSubmodels { get; } = new();

    /// <summary>Groups hidden as a unit (backlog F8). Mirrors each group's own persisted flag.</summary>
    public HashSet<int> HiddenGroups { get; } = new();

    /// <summary>Objects hidden individually — the ad-hoc hide and isolate gestures (backlog F9).</summary>
    public HashSet<int> HiddenBrushIds { get; } = new();

    public HashSet<int> HiddenPatchIds { get; } = new();

    public HashSet<int> HiddenEntityIds { get; } = new();

    /// <summary>The region box, or null when the whole map is in view.</summary>
    public Vector3? RegionMins { get; private set; }

    public Vector3? RegionMaxs { get; private set; }

    /// <summary>True when a region is narrowing the view.</summary>
    public bool HasRegion => RegionMins is not null && RegionMaxs is not null;

    /// <summary>How many objects are hidden one at a time — for the HUD, which has to say so.</summary>
    public int ExplicitHiddenCount => HiddenBrushIds.Count + HiddenPatchIds.Count + HiddenEntityIds.Count;

    /// <summary>
    /// Bumped by every mutation, so a cache can compare one int instead of hashing five sets.
    ///
    /// The sets are public and mutable — callers add to them directly — so this is not automatic. Every
    /// mutator calls <see cref="Bump"/>; the alternative (wrapping each set behind methods) buys nothing that
    /// the one call site per gesture does not.
    /// </summary>
    public int Version { get; private set; }

    public void Bump() => Version++;

    /// <summary>Narrow the view to a box. Anything TOUCHING it stays visible — Radiant's rule.</summary>
    public void SetRegion(Vector3 mins, Vector3 maxs)
    {
        RegionMins = Vector3.Min(mins, maxs);
        RegionMaxs = Vector3.Max(mins, maxs);
        Bump();
    }

    public void ClearRegion()
    {
        if (RegionMins is null && RegionMaxs is null)
            return;
        RegionMins = null;
        RegionMaxs = null;
        Bump();
    }

    /// <summary>Forget every individually hidden object. Groups and the gametype filter are left alone.</summary>
    public void ShowAllHidden()
    {
        if (ExplicitHiddenCount == 0)
            return;
        HiddenBrushIds.Clear();
        HiddenPatchIds.Clear();
        HiddenEntityIds.Clear();
        Bump();
    }

    public bool IsBrushHidden(VmapBrush brush) => !IsBrushVisible(brush);

    public bool IsPatchHidden(VmapPatch patch) => !IsPatchVisible(patch);

    public bool IsEntityHidden(VmapEntity entity) => !IsEntityVisible(entity);

    public bool IsBrushVisible(VmapBrush brush)
    {
        ArgumentNullException.ThrowIfNull(brush);
        if (brush.IsToolBrush && !IncludeToolBrushes)
            return false;
        if (brush.SubmodelIndex != 0 && HiddenSubmodels.Contains(brush.SubmodelIndex))
            return false;
        if (brush.GroupId != 0 && HiddenGroups.Contains(brush.GroupId))
            return false;
        if (HiddenBrushIds.Contains(brush.Id))
            return false;

        // Kind-level filters (backlog T14) — skip all per-face trigger scans and HashSet lookups when none are active.
        if (_hideTriggers || _hideBlocks || _hideEntities || _hideDetail || _hideWorld)
        {
            bool isTrigger = IsTriggerBrush(brush);
            bool isEntityBrush = brush.SubmodelIndex != 0 || EntityOwnedBrushIds.Contains(brush.Id);
            bool isBlock = BlockBrushIds.Contains(brush.Id);

            if (_hideTriggers && isTrigger)
                return false;
            if (_hideBlocks && isBlock)
                return false;
            if (_hideEntities && isEntityBrush)
                return false;
            if (_hideDetail && brush.IsDetail)
                return false;
            if (_hideWorld && !brush.IsDetail && !isEntityBrush && !isTrigger && !isBlock)
                return false;
        }

        if (!HasRegion)
            return true;
        return VmapWinding.TryGetBounds(brush, out Vector3 lo, out Vector3 hi) && OverlapsRegion(lo, hi);
    }

    public bool IsPatchVisible(VmapPatch patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (_hideCurves)
            return false;
        if (patch.GroupId != 0 && HiddenGroups.Contains(patch.GroupId))
            return false;
        if (HiddenPatchIds.Contains(patch.Id))
            return false;
        if (!HasRegion)
            return true;
        if (patch.Controls.Count == 0)
            return true;

        // A bezier lies inside the hull of its control points, so control bounds are conservative — which is
        // the right direction for a region: it shows things that touch the box.
        Vector3 lo = patch.Controls[0], hi = patch.Controls[0];
        foreach (Vector3 c in patch.Controls)
        {
            lo = Vector3.Min(lo, c);
            hi = Vector3.Max(hi, c);
        }
        return OverlapsRegion(lo, hi);
    }

    /// <summary>A compiled mesh has no group and no kind of its own: only its gametype and the region hide it.</summary>
    public bool IsMeshVisible(VmapMesh mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (mesh.SubmodelIndex != 0 && (_hideEntities || HiddenSubmodels.Contains(mesh.SubmodelIndex)))
            return false;
        return !HasRegion || mesh.TryGetBounds(out Vector3 lo, out Vector3 hi) && OverlapsRegion(lo, hi);
    }

    public bool IsEntityVisible(VmapEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        bool isWorldspawn = string.Equals(entity.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase);

        if (_hideEntities && !isWorldspawn)
            return false;
        if (_hideLights && IsLightEntity(entity))
            return false;
        if (_hideTriggers && IsTriggerEntity(entity))
            return false;
        if (entity.GroupId != 0 && HiddenGroups.Contains(entity.GroupId))
            return false;
        if (HiddenEntityIds.Contains(entity.Id))
            return false;
        if (!HasRegion)
            return true;

        // A brush entity has no origin of its own; it is in view when any of its geometry is, and the caller
        // filters that geometry separately.
        if (entity.IsBrushEntity)
            return true;

        Vector3 origin = entity.Origin();
        return OverlapsRegion(origin, origin);
    }

    /// <summary>True when <paramref name="brush"/> is a trigger volume (owned by a trigger entity or textured with a trigger shader).</summary>
    public bool IsTriggerBrush(VmapBrush brush)
    {
        ArgumentNullException.ThrowIfNull(brush);
        if (TriggerBrushIds.Contains(brush.Id))
            return true;

        for (int i = 0; i < brush.Faces.Count; i++)
        {
            string mat = brush.Faces[i].Material;
            if (string.IsNullOrEmpty(mat))
                continue;
            ReadOnlySpan<char> m = mat.AsSpan();
            int slash = m.LastIndexOf('/');
            ReadOnlySpan<char> leaf = slash >= 0 ? m[(slash + 1)..] : m;
            if (leaf.StartsWith("trigger", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>True when <paramref name="entity"/> is a trigger entity (<c>trigger_*</c>).</summary>
    public static bool IsTriggerEntity(VmapEntity entity)
        => entity is not null && entity.ClassName.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="entity"/> is a light entity (<c>light</c>, <c>lightJunior</c>, etc.).</summary>
    public static bool IsLightEntity(VmapEntity entity)
        => entity is not null && string.Equals(EntityDefs.CategoryFor(entity.ClassName), "light", StringComparison.OrdinalIgnoreCase);

    private bool OverlapsRegion(Vector3 lo, Vector3 hi)
    {
        Vector3 rMin = RegionMins!.Value, rMax = RegionMaxs!.Value;
        return lo.X <= rMax.X && hi.X >= rMin.X
            && lo.Y <= rMax.Y && hi.Y >= rMin.Y
            && lo.Z <= rMax.Z && hi.Z >= rMin.Z;
    }
}
