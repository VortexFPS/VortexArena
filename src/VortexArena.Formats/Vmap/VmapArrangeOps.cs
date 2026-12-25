using System.Globalization;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>Alignment target along an axis for <see cref="VmapArrangeOps.BuildAlignOp"/> (backlog T13).</summary>
public enum AlignMode
{
    Min,
    Center,
    Max,
}

/// <summary>
/// Phase 1 QoL repeat &amp; arrange operations (backlog T13): grid/linear array duplication, axis mirroring
/// (with valid outward-facing brush planes and patch windings), exact 90° turns, drop-to-floor, align, and
/// distribute.
///
/// Every builder returns a single undoable, wire-replicable <see cref="IVmapOp"/> (<see cref="AddObjectsOp"/>
/// or <see cref="SetObjectsOp"/>) — or null when the selection cannot perform the requested operation — so
/// one gesture always corresponds to one undo entry and one co-editing message.
/// </summary>
public static class VmapArrangeOps
{
    /// <summary>Safety cap on total generated copies in a single array op to prevent accidental OOM.</summary>
    public const int MaxArrayCopies = 1024;

    private const float ShiftEpsilon = 1e-4f;
    private const float FloorAboveTolerance = 0.5f;
    private const float FootprintInset = 0.01f;

    /// <summary>
    /// Clone the current selection into a 1D, 2D, or 3D grid of <paramref name="countX"/> ×
    /// <paramref name="countY"/> × <paramref name="countZ"/> total instances separated by
    /// <paramref name="spacing"/>. Cell <c>(0, 0, 0)</c> is the existing selection; every other cell
    /// mints fresh brushes, patches, and entities in a single <see cref="AddObjectsOp"/>.
    /// </summary>
    public static AddObjectsOp? BuildArrayOp(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        int countX,
        int countY,
        int countZ,
        Vector3 spacing,
        bool textureLock = true)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(selection);

        if (countX < 1 || countY < 1 || countZ < 1)
            return null;

        long totalCells = (long)countX * countY * countZ;
        if (totalCells <= 1 || totalCells - 1 > MaxArrayCopies)
            return null;

        ResolvedSelection resolved = ResolveSelection(doc, selection, includeOwningBrushEntities: true);
        if (resolved.IsEmpty)
            return null;

        var brushes = new List<VmapBrush>();
        var patches = new List<VmapPatch>();
        var entities = new List<VmapEntity>();
        var ownedBrushes = new List<int[]>();
        var ownedPatches = new List<int[]>();
        List<VmapMesh> carried = Carried(doc, resolved.Brushes);
        var meshes = new List<VmapMesh>();

        for (int ix = 0; ix < countX; ix++)
        for (int iy = 0; iy < countY; iy++)
        for (int iz = 0; iz < countZ; iz++)
        {
            if (ix == 0 && iy == 0 && iz == 0)
                continue;

            var offset = new Vector3(ix * spacing.X, iy * spacing.Y, iz * spacing.Z);
            var brushSlot = new Dictionary<int, int>(resolved.Brushes.Count);
            foreach (VmapBrush src in resolved.Brushes)
            {
                VmapBrush copy = src.Clone();
                copy.Id = 0;
                TranslateBrushInPlace(copy, offset, textureLock);
                brushSlot[src.Id] = brushes.Count;
                brushes.Add(copy);
            }

            AppendMeshes(carried, meshes, p => p + offset);

            var patchSlot = new Dictionary<int, int>(resolved.Patches.Count);
            foreach (VmapPatch src in resolved.Patches)
            {
                VmapPatch copy = src.Clone();
                copy.Id = 0;
                TranslatePatchInPlace(copy, offset);
                patchSlot[src.Id] = patches.Count;
                patches.Add(copy);
            }

            foreach (VmapEntity src in resolved.Entities)
            {
                VmapEntity copy = src.Clone();
                copy.Id = 0;
                if (!copy.IsBrushEntity)
                    copy.SetOrigin(copy.Origin() + offset);

                ownedBrushes.Add(copy.BrushIds.Where(brushSlot.ContainsKey).Select(id => brushSlot[id]).ToArray());
                ownedPatches.Add(copy.PatchIds.Where(patchSlot.ContainsKey).Select(id => patchSlot[id]).ToArray());
                entities.Add(copy);
            }
        }

        if (brushes.Count == 0 && patches.Count == 0 && entities.Count == 0)
            return null;

        meshes.ForEach(static m => m.Id = 0);
        return new AddObjectsOp(brushes, patches, entities, ownedBrushes, ownedPatches, meshes);
    }

    /// <summary>
    /// Mirror the selection across axis <paramref name="axis"/> (0 = X, 1 = Y, 2 = Z) about the selection's
    /// bounding-box center. Brush planes are reflected so outward normals and convex windings stay valid;
    /// patch control columns are reversed to preserve outward surface orientation; entity origins and facing
    /// keys are mirrored. Returns a single undoable <see cref="SetObjectsOp"/>.
    /// </summary>
    public static SetObjectsOp? BuildMirrorOp(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        int axis,
        bool textureLock = true,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(selection);
        if (axis is < 0 or > 2)
            return null;

        ResolvedSelection resolved = ResolveSelection(doc, selection, includeOwningBrushEntities: false);
        if (resolved.IsEmpty)
            return null;

        if (!TryGetResolvedBounds(doc, resolved, defs, out Vector3 mins, out Vector3 maxs))
            return null;

        Vector3 pivot = (mins + maxs) * 0.5f;

        var outBrushes = new List<VmapBrush>(resolved.Brushes.Count);
        foreach (VmapBrush src in resolved.Brushes)
        {
            VmapBrush copy = src.Clone();
            foreach (VmapFace f in copy.Faces)
            {
                VmapPlane p = f.Plane;
                Vector3 onPlane = p.Normal * p.Dist;
                Vector3 newNormal = MirrorDirection(p.Normal, axis);
                Vector3 newPoint = MirrorPoint(onPlane, pivot, axis);
                f.Plane = new VmapPlane(newNormal, Vector3.Dot(newPoint, newNormal));
            }

            if (textureLock)
            {
                VmapTexLock.ApplyToBrush(copy, proj =>
                {
                    Vector3 u = MirrorDirection(proj.AxisU, axis);
                    Vector3 v = MirrorDirection(proj.AxisV, axis);
                    return new VmapTexProjection(
                        u, v,
                        proj.OffsetU + Vector3.Dot(pivot, proj.AxisU - u),
                        proj.OffsetV + Vector3.Dot(pivot, proj.AxisV - v));
                });
            }

            if (!VmapWinding.IsClosedConvex(copy))
                return null;

            outBrushes.Add(copy);
        }

        var outPatches = new List<VmapPatch>(resolved.Patches.Count);
        foreach (VmapPatch src in resolved.Patches)
        {
            VmapPatch copy = src.Clone();
            for (int i = 0; i < copy.Controls.Count; i++)
                copy.Controls[i] = MirrorPoint(copy.Controls[i], pivot, axis);

            // Reversing columns flips dP/du so reflection preserves the patch's outward winding/normal.
            if (copy.IsValid)
            {
                for (int row = 0; row < copy.Height; row++)
                {
                    int rowBase = row * copy.Width;
                    for (int col = 0; col < copy.Width / 2; col++)
                    {
                        int a = rowBase + col;
                        int b = rowBase + (copy.Width - 1 - col);
                        (copy.Controls[a], copy.Controls[b]) = (copy.Controls[b], copy.Controls[a]);
                        (copy.ControlUvs[a], copy.ControlUvs[b]) = (copy.ControlUvs[b], copy.ControlUvs[a]);
                    }
                }
            }

            if (!copy.IsValid)
                return null;

            outPatches.Add(copy);
        }

        var outEntities = new List<VmapEntity>();
        foreach (VmapEntity src in resolved.Entities)
        {
            if (src.IsBrushEntity)
                continue;

            VmapEntity copy = src.Clone();
            copy.SetOrigin(MirrorPoint(copy.Origin(), pivot, axis));
            MirrorEntityFacing(copy, axis);
            outEntities.Add(copy);
        }

        if (outBrushes.Count == 0 && outPatches.Count == 0 && outEntities.Count == 0)
            return null;

        var outMeshes = new List<VmapMesh>();
        AppendMeshes(Carried(doc, resolved.Brushes), outMeshes,
            p => MirrorPoint(p, pivot, axis), n => MirrorDirection(n, axis));
        // A reflection turns every triangle inside out, so its corners go the other way round.
        foreach (VmapMesh mesh in outMeshes)
            for (int i = 0; i + 2 < mesh.Indices.Count; i += 3)
                (mesh.Indices[i + 1], mesh.Indices[i + 2]) = (mesh.Indices[i + 2], mesh.Indices[i + 1]);

        return new SetObjectsOp(
            outBrushes, outPatches, outEntities,
            Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>(),
            description: $"Mirror across {AxisName(axis)}", meshes: outMeshes);
    }

    /// <summary>
    /// Rotate the selection by exactly 90° around <paramref name="axis"/> (0 = X, 1 = Y, 2 = Z) about its
    /// bounding-box center. Uses exact integer 90° coordinate swaps (zero trig drift on axis-aligned brushes)
    /// and updates point-entity origins and <c>angle</c>/<c>angles</c> facing keys.
    /// </summary>
    public static SetObjectsOp? BuildTurn90Op(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        int axis,
        bool clockwise = true,
        bool textureLock = true,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(selection);
        if (axis is < 0 or > 2)
            return null;

        ResolvedSelection resolved = ResolveSelection(doc, selection, includeOwningBrushEntities: false);
        if (resolved.IsEmpty)
            return null;

        if (!TryGetResolvedBounds(doc, resolved, defs, out Vector3 mins, out Vector3 maxs))
            return null;

        Vector3 pivot = (mins + maxs) * 0.5f;
        float sign = clockwise ? -1f : 1f;

        var outBrushes = new List<VmapBrush>(resolved.Brushes.Count);
        foreach (VmapBrush src in resolved.Brushes)
        {
            VmapBrush copy = src.Clone();
            foreach (VmapFace f in copy.Faces)
            {
                VmapPlane p = f.Plane;
                Vector3 onPlane = p.Normal * p.Dist;
                Vector3 newNormal = Rotate90(p.Normal, axis, sign);
                Vector3 newPoint = pivot + Rotate90(onPlane - pivot, axis, sign);
                f.Plane = new VmapPlane(newNormal, Vector3.Dot(newPoint, newNormal));
            }

            if (textureLock)
            {
                VmapTexLock.ApplyToBrush(copy, proj =>
                {
                    Vector3 u = Rotate90(proj.AxisU, axis, sign);
                    Vector3 v = Rotate90(proj.AxisV, axis, sign);
                    return new VmapTexProjection(
                        u, v,
                        proj.OffsetU + Vector3.Dot(pivot, proj.AxisU - u),
                        proj.OffsetV + Vector3.Dot(pivot, proj.AxisV - v));
                });
            }

            if (!VmapWinding.IsClosedConvex(copy))
                return null;

            outBrushes.Add(copy);
        }

        var outPatches = new List<VmapPatch>(resolved.Patches.Count);
        foreach (VmapPatch src in resolved.Patches)
        {
            VmapPatch copy = src.Clone();
            for (int i = 0; i < copy.Controls.Count; i++)
                copy.Controls[i] = pivot + Rotate90(copy.Controls[i] - pivot, axis, sign);

            if (!copy.IsValid)
                return null;

            outPatches.Add(copy);
        }

        var outEntities = new List<VmapEntity>();
        foreach (VmapEntity src in resolved.Entities)
        {
            if (src.IsBrushEntity)
                continue;

            VmapEntity copy = src.Clone();
            copy.SetOrigin(pivot + Rotate90(copy.Origin() - pivot, axis, sign));
            RotateEntityFacing90(copy, axis, sign);
            outEntities.Add(copy);
        }

        if (outBrushes.Count == 0 && outPatches.Count == 0 && outEntities.Count == 0)
            return null;

        var outMeshes = new List<VmapMesh>();
        AppendMeshes(Carried(doc, resolved.Brushes), outMeshes,
            p => pivot + Rotate90(p - pivot, axis, sign), n => Rotate90(n, axis, sign));

        return new SetObjectsOp(
            outBrushes, outPatches, outEntities,
            Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>(),
            description: $"Turn 90° {(clockwise ? "CW" : "CCW")} around {AxisName(axis)}", meshes: outMeshes);
    }

    /// <summary>
    /// Drop every selected brush, patch, and entity straight down (<c>-Z</c> in Quake space) onto the
    /// highest non-selected solid brush top surface underneath its XY footprint.
    /// </summary>
    public static SetObjectsOp? BuildDropToFloorOp(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        bool textureLock = true,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(selection);

        List<ArrangeUnit> units = BuildUnits(doc, selection, defs);
        if (units.Count == 0)
            return null;

        var selectedBrushIds = new HashSet<int>();
        foreach (ArrangeUnit u in units)
            foreach (VmapBrush b in u.Brushes)
                selectedBrushIds.Add(b.Id);

        // Precompute non-selected candidate floor surfaces once.
        var floorCandidates = new List<FloorBrushCandidate>();
        foreach (VmapBrush brush in doc.Brushes)
        {
            if (selectedBrushIds.Contains(brush.Id) || brush.IsToolBrush)
                continue;
            if (!VmapWinding.TryGetBounds(brush, out Vector3 bMin, out Vector3 bMax))
                continue;

            Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
            var upFaces = new List<(VmapPlane Plane, Vector3[] Winding)>();
            int count = Math.Min(brush.Faces.Count, windings.Length);
            for (int fi = 0; fi < count; fi++)
            {
                if (windings[fi].Length < 3)
                    continue;
                if (brush.Faces[fi].Plane.Normal.Z > 0.1f)
                    upFaces.Add((brush.Faces[fi].Plane, windings[fi]));
            }

            if (upFaces.Count > 0)
                floorCandidates.Add(new FloorBrushCandidate(bMin, bMax, upFaces));
        }

        if (floorCandidates.Count == 0)
            return null;

        var outBrushes = new List<VmapBrush>();
        var outPatches = new List<VmapPatch>();
        var outEntities = new List<VmapEntity>();
        var outMeshes = new List<VmapMesh>();

        foreach (ArrangeUnit unit in units)
        {
            float bestFloorZ = float.NegativeInfinity;
            float maxAllowedZ = unit.Mins.Z + FloorAboveTolerance;

            // Shrink horizontal footprint slightly when non-degenerate so flush adjacent walls do not snag.
            float insetX = unit.Maxs.X - unit.Mins.X > 0.05f ? FootprintInset : 0f;
            float insetY = unit.Maxs.Y - unit.Mins.Y > 0.05f ? FootprintInset : 0f;
            float x0 = unit.Mins.X + insetX;
            float x1 = unit.Maxs.X - insetX;
            float y0 = unit.Mins.Y + insetY;
            float y1 = unit.Maxs.Y - insetY;

            foreach (FloorBrushCandidate cand in floorCandidates)
            {
                if (cand.Mins.Z > maxAllowedZ)
                    continue;
                if (cand.Maxs.X < x0 || cand.Mins.X > x1 || cand.Maxs.Y < y0 || cand.Mins.Y > y1)
                    continue;

                foreach ((VmapPlane plane, Vector3[] winding) in cand.UpFaces)
                {
                    if (TryFindSurfaceZUnderRect(plane, winding, x0, x1, y0, y1, maxAllowedZ, out float surfaceZ)
                        && surfaceZ > bestFloorZ)
                    {
                        bestFloorZ = surfaceZ;
                    }
                }
            }

            if (float.IsNegativeInfinity(bestFloorZ))
                continue;

            float dz = bestFloorZ - unit.Mins.Z;
            if (dz >= -ShiftEpsilon)
                continue; // already resting on (or below) the surface

            AppendTranslatedUnit(doc, unit, new Vector3(0f, 0f, dz), textureLock, outBrushes, outPatches, outEntities, outMeshes);
        }

        if (outBrushes.Count == 0 && outPatches.Count == 0 && outEntities.Count == 0)
            return null;

        return new SetObjectsOp(
            outBrushes, outPatches, outEntities,
            Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>(),
            description: "Drop selection to floor", meshes: outMeshes);
    }

    /// <summary>
    /// Align 2 or more selected objects to the selection's <see cref="AlignMode.Min"/>,
    /// <see cref="AlignMode.Center"/>, or <see cref="AlignMode.Max"/> coordinate along <paramref name="axis"/>
    /// (0 = X, 1 = Y, 2 = Z).
    /// </summary>
    public static SetObjectsOp? BuildAlignOp(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        int axis,
        AlignMode mode,
        bool textureLock = true,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(selection);
        if (axis is < 0 or > 2)
            return null;

        List<ArrangeUnit> units = BuildUnits(doc, selection, defs);
        if (units.Count < 2)
            return null;

        float unionMin = float.MaxValue;
        float unionMax = float.MinValue;
        foreach (ArrangeUnit u in units)
        {
            unionMin = MathF.Min(unionMin, Comp(u.Mins, axis));
            unionMax = MathF.Max(unionMax, Comp(u.Maxs, axis));
        }

        float target = mode switch
        {
            AlignMode.Min => unionMin,
            AlignMode.Center => (unionMin + unionMax) * 0.5f,
            AlignMode.Max => unionMax,
            _ => unionMin,
        };

        var outBrushes = new List<VmapBrush>();
        var outPatches = new List<VmapPatch>();
        var outEntities = new List<VmapEntity>();
        var outMeshes = new List<VmapMesh>();

        foreach (ArrangeUnit u in units)
        {
            float current = mode switch
            {
                AlignMode.Min => Comp(u.Mins, axis),
                AlignMode.Center => (Comp(u.Mins, axis) + Comp(u.Maxs, axis)) * 0.5f,
                AlignMode.Max => Comp(u.Maxs, axis),
                _ => Comp(u.Mins, axis),
            };
            float shift = target - current;
            if (MathF.Abs(shift) < ShiftEpsilon)
                continue;

            AppendTranslatedUnit(doc, u, AxisVector(axis, shift), textureLock, outBrushes, outPatches, outEntities, outMeshes);
        }

        if (outBrushes.Count == 0 && outPatches.Count == 0 && outEntities.Count == 0)
            return null;

        return new SetObjectsOp(
            outBrushes, outPatches, outEntities,
            Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>(),
            description: $"Align selection {mode} on {AxisName(axis)}", meshes: outMeshes);
    }

    /// <summary>
    /// Evenly space 3 or more selected objects between the outer two along <paramref name="axis"/>
    /// (0 = X, 1 = Y, 2 = Z). The minimum-most and maximum-most objects stay fixed.
    /// </summary>
    public static SetObjectsOp? BuildDistributeOp(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        int axis,
        bool textureLock = true,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(selection);
        if (axis is < 0 or > 2)
            return null;

        List<ArrangeUnit> units = BuildUnits(doc, selection, defs);
        if (units.Count < 3)
            return null;

        // Sort ascending by center coordinate along the requested axis (stable tie-breaker on original index).
        var ordered = units
            .Select((u, idx) => (Unit: u, Center: (Comp(u.Mins, axis) + Comp(u.Maxs, axis)) * 0.5f, Index: idx))
            .OrderBy(x => x.Center)
            .ThenBy(x => x.Index)
            .ToList();

        float firstCenter = ordered[0].Center;
        float lastCenter = ordered[^1].Center;
        float step = (lastCenter - firstCenter) / (ordered.Count - 1);

        var outBrushes = new List<VmapBrush>();
        var outPatches = new List<VmapPatch>();
        var outEntities = new List<VmapEntity>();
        var outMeshes = new List<VmapMesh>();

        for (int i = 1; i < ordered.Count - 1; i++)
        {
            float targetCenter = firstCenter + i * step;
            float shift = targetCenter - ordered[i].Center;
            if (MathF.Abs(shift) < ShiftEpsilon)
                continue;

            AppendTranslatedUnit(doc, ordered[i].Unit, AxisVector(axis, shift), textureLock, outBrushes, outPatches, outEntities, outMeshes);
        }

        if (outBrushes.Count == 0 && outPatches.Count == 0 && outEntities.Count == 0)
            return null;

        return new SetObjectsOp(
            outBrushes, outPatches, outEntities,
            Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>(),
            description: $"Distribute {units.Count} objects along {AxisName(axis)}", meshes: outMeshes);
    }

    // =============================================================================================
    //  Selection & logical-unit resolution
    // =============================================================================================

    private sealed record ResolvedSelection(
        List<VmapBrush> Brushes,
        List<VmapPatch> Patches,
        List<VmapEntity> Entities)
    {
        public bool IsEmpty => Brushes.Count == 0 && Patches.Count == 0 && Entities.Count == 0;
    }

    private sealed record ArrangeUnit(
        List<VmapBrush> Brushes,
        List<VmapPatch> Patches,
        List<VmapEntity> PointEntities,
        Vector3 Mins,
        Vector3 Maxs);

    private sealed record FloorBrushCandidate(
        Vector3 Mins,
        Vector3 Maxs,
        List<(VmapPlane Plane, Vector3[] Winding)> UpFaces);

    private static ResolvedSelection ResolveSelection(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        bool includeOwningBrushEntities)
    {
        var brushes = new List<VmapBrush>();
        var patches = new List<VmapPatch>();
        var entities = new List<VmapEntity>();
        var seenBrushes = new HashSet<int>();
        var seenPatches = new HashSet<int>();
        var seenEntities = new HashSet<int>();

        void AddBrush(int id)
        {
            if (id != 0 && seenBrushes.Add(id) && doc.FindBrush(id) is { } b)
                brushes.Add(b);
        }

        void AddPatch(int id)
        {
            if (id != 0 && seenPatches.Add(id) && doc.FindPatch(id) is { } p)
                patches.Add(p);
        }

        foreach (VmapSelection s in selection)
        {
            if (s.IsEmpty)
                continue;

            switch (s.Kind)
            {
                case VmapSelectionKind.Brush:
                case VmapSelectionKind.Face:
                case VmapSelectionKind.Edge:
                case VmapSelectionKind.Vertex:
                    AddBrush(s.BrushId);
                    break;

                case VmapSelectionKind.Patch:
                    AddPatch(s.PatchId);
                    break;

                case VmapSelectionKind.Entity:
                    if (s.EntityId != 0 && seenEntities.Add(s.EntityId) && doc.FindEntity(s.EntityId) is { } e)
                    {
                        entities.Add(e);
                        if (e.IsBrushEntity)
                        {
                            foreach (int bid in e.BrushIds)
                                AddBrush(bid);
                            foreach (int pid in e.PatchIds)
                                AddPatch(pid);
                        }
                    }
                    break;
            }
        }

        if (includeOwningBrushEntities && (seenBrushes.Count > 0 || seenPatches.Count > 0))
        {
            foreach (VmapEntity e in doc.Entities)
            {
                if (!e.IsBrushEntity || seenEntities.Contains(e.Id))
                    continue;
                if (e.BrushIds.Exists(seenBrushes.Contains) || e.PatchIds.Exists(seenPatches.Contains))
                {
                    seenEntities.Add(e.Id);
                    entities.Add(e);
                }
            }
        }

        return new ResolvedSelection(brushes, patches, entities);
    }

    private static List<ArrangeUnit> BuildUnits(
        VmapDocument doc,
        IReadOnlyList<VmapSelection> selection,
        EntityDefs? defs)
    {
        var units = new List<ArrangeUnit>();
        var claimedBrushes = new HashSet<int>();
        var claimedPatches = new HashSet<int>();
        var claimedEntities = new HashSet<int>();

        // 1) Directly selected entities first (brush entities act as one rigid unit with their geometry).
        foreach (VmapSelection s in selection)
        {
            if (s.Kind != VmapSelectionKind.Entity || s.EntityId == 0 || !claimedEntities.Add(s.EntityId))
                continue;
            if (doc.FindEntity(s.EntityId) is not { } e)
                continue;

            if (e.IsBrushEntity)
            {
                var uBrushes = new List<VmapBrush>();
                var uPatches = new List<VmapPatch>();
                foreach (int bid in e.BrushIds)
                    if (claimedBrushes.Add(bid) && doc.FindBrush(bid) is { } b)
                        uBrushes.Add(b);
                foreach (int pid in e.PatchIds)
                    if (claimedPatches.Add(pid) && doc.FindPatch(pid) is { } p)
                        uPatches.Add(p);

                if (TryComputeUnitBounds(uBrushes, uPatches, null, defs, out Vector3 lo, out Vector3 hi))
                    units.Add(new ArrangeUnit(uBrushes, uPatches, new List<VmapEntity>(), lo, hi));
            }
            else
            {
                var uEnts = new List<VmapEntity> { e };
                if (TryComputeUnitBounds(null, null, uEnts, defs, out Vector3 lo, out Vector3 hi))
                    units.Add(new ArrangeUnit(new List<VmapBrush>(), new List<VmapPatch>(), uEnts, lo, hi));
            }
        }

        // 2) Remaining selected brushes and patches as individual units.
        foreach (VmapSelection s in selection)
        {
            if (s.IsEmpty)
                continue;

            if (s.Kind is VmapSelectionKind.Brush or VmapSelectionKind.Face
                or VmapSelectionKind.Edge or VmapSelectionKind.Vertex)
            {
                if (s.BrushId != 0 && claimedBrushes.Add(s.BrushId) && doc.FindBrush(s.BrushId) is { } b
                    && VmapWinding.TryGetBounds(b, out Vector3 lo, out Vector3 hi))
                {
                    units.Add(new ArrangeUnit(new List<VmapBrush> { b }, new List<VmapPatch>(), new List<VmapEntity>(), lo, hi));
                }
            }
            else if (s.Kind == VmapSelectionKind.Patch)
            {
                if (s.PatchId != 0 && claimedPatches.Add(s.PatchId) && doc.FindPatch(s.PatchId) is { } p)
                {
                    var pList = new List<VmapPatch> { p };
                    if (TryComputeUnitBounds(null, pList, null, defs, out Vector3 lo, out Vector3 hi))
                        units.Add(new ArrangeUnit(new List<VmapBrush>(), pList, new List<VmapEntity>(), lo, hi));
                }
            }
        }

        return units;
    }

    private static bool TryGetResolvedBounds(
        VmapDocument doc,
        ResolvedSelection resolved,
        EntityDefs? defs,
        out Vector3 mins,
        out Vector3 maxs)
    {
        return VmapEdit.TryGetSelectionBounds(
            doc,
            resolved.Brushes.Select(b => b.Id).ToArray(),
            resolved.Patches.Select(p => p.Id).ToArray(),
            resolved.Entities.Select(e => e.Id).ToArray(),
            defs,
            out mins,
            out maxs);
    }

    private static bool TryComputeUnitBounds(
        IReadOnlyList<VmapBrush>? brushes,
        IReadOnlyList<VmapPatch>? patches,
        IReadOnlyList<VmapEntity>? pointEntities,
        EntityDefs? defs,
        out Vector3 mins,
        out Vector3 maxs)
    {
        var lo = new Vector3(float.MaxValue);
        var hi = new Vector3(float.MinValue);
        bool any = false;

        if (brushes is not null)
        {
            foreach (VmapBrush b in brushes)
            {
                if (!VmapWinding.TryGetBounds(b, out Vector3 bl, out Vector3 bh))
                    continue;
                lo = Vector3.Min(lo, bl);
                hi = Vector3.Max(hi, bh);
                any = true;
            }
        }

        if (patches is not null)
        {
            foreach (VmapPatch p in patches)
            {
                foreach (Vector3 c in p.Controls)
                {
                    lo = Vector3.Min(lo, c);
                    hi = Vector3.Max(hi, c);
                    any = true;
                }
            }
        }

        if (pointEntities is not null)
        {
            foreach (VmapEntity e in pointEntities)
            {
                EntityClassDef def = defs?.GetOrPlaceholder(e.ClassName)
                    ?? new EntityClassDef { Name = e.ClassName };
                Vector3 origin = e.Origin();
                lo = Vector3.Min(lo, origin + def.DrawMins);
                hi = Vector3.Max(hi, origin + def.DrawMaxs);
                any = true;
            }
        }

        mins = any ? lo : Vector3.Zero;
        maxs = any ? hi : Vector3.Zero;
        return any;
    }

    // =============================================================================================
    //  Transform & geometry helpers
    // =============================================================================================

    private static void TranslateBrushInPlace(VmapBrush brush, Vector3 delta, bool textureLock)
    {
        foreach (VmapFace f in brush.Faces)
            f.Plane = new VmapPlane(f.Plane.Normal, f.Plane.Dist + Vector3.Dot(f.Plane.Normal, delta));

        if (textureLock)
            VmapTexLock.ApplyToBrush(brush, p => VmapTexLock.Translate(p, delta));
    }

    private static void TranslatePatchInPlace(VmapPatch patch, Vector3 delta)
    {
        for (int i = 0; i < patch.Controls.Count; i++)
            patch.Controls[i] += delta;
    }

    /// <summary>The models that go where <paramref name="brushes"/> go.</summary>
    private static List<VmapMesh> Carried(VmapDocument doc, List<VmapBrush> brushes)
        => VmapMeshCarry.CarriedBy(doc, brushes.ConvertAll(static b => b.Id));

    /// <summary>Adds moved copies of <paramref name="meshes"/> to <paramref name="into"/>, ids included.</summary>
    private static void AppendMeshes(
        List<VmapMesh> meshes, List<VmapMesh> into, Func<Vector3, Vector3> point, Func<Vector3, Vector3>? normal = null)
    {
        List<VmapMesh> copies = meshes.ConvertAll(static m => m.Clone());
        VmapMeshCarry.Transform(copies, point, normal);
        into.AddRange(copies);
    }

    private static void AppendTranslatedUnit(
        VmapDocument doc,
        ArrangeUnit unit,
        Vector3 delta,
        bool textureLock,
        List<VmapBrush> outBrushes,
        List<VmapPatch> outPatches,
        List<VmapEntity> outEntities,
        List<VmapMesh> outMeshes)
    {
        AppendMeshes(Carried(doc, unit.Brushes), outMeshes, p => p + delta);
        foreach (VmapBrush b in unit.Brushes)
        {
            VmapBrush copy = b.Clone();
            TranslateBrushInPlace(copy, delta, textureLock);
            outBrushes.Add(copy);
        }

        foreach (VmapPatch p in unit.Patches)
        {
            VmapPatch copy = p.Clone();
            TranslatePatchInPlace(copy, delta);
            outPatches.Add(copy);
        }

        foreach (VmapEntity e in unit.PointEntities)
        {
            VmapEntity copy = e.Clone();
            copy.SetOrigin(copy.Origin() + delta);
            outEntities.Add(copy);
        }
    }

    private static Vector3 MirrorPoint(Vector3 p, Vector3 pivot, int axis) => axis switch
    {
        0 => new Vector3(2f * pivot.X - p.X, p.Y, p.Z),
        1 => new Vector3(p.X, 2f * pivot.Y - p.Y, p.Z),
        _ => new Vector3(p.X, p.Y, 2f * pivot.Z - p.Z),
    };

    private static Vector3 MirrorDirection(Vector3 v, int axis) => axis switch
    {
        0 => new Vector3(-v.X, v.Y, v.Z),
        1 => new Vector3(v.X, -v.Y, v.Z),
        _ => new Vector3(v.X, v.Y, -v.Z),
    };

    /// <summary>Exact right-handed 90° rotation (<paramref name="sign"/> = +1 CCW, -1 CW) around a world axis.</summary>
    private static Vector3 Rotate90(Vector3 v, int axis, float sign) => axis switch
    {
        0 => new Vector3(v.X, -sign * v.Z, sign * v.Y),
        1 => new Vector3(sign * v.Z, v.Y, -sign * v.X),
        _ => new Vector3(-sign * v.Y, sign * v.X, v.Z),
    };

    private static void MirrorEntityFacing(VmapEntity e, int axis)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;

        if (e.Fields.TryGetValue("angles", out string? anglesStr)
            && VmapEntity.TryParseVector(anglesStr, out Vector3 pyr))
        {
            float pitch = pyr.X;
            float yaw = pyr.Y;
            float roll = pyr.Z;
            switch (axis)
            {
                case 0: yaw = WrapAngle(180f - yaw); roll = WrapAngle(-roll); break;
                case 1: yaw = WrapAngle(-yaw); roll = WrapAngle(-roll); break;
                case 2: pitch = WrapAngle(-pitch); roll = WrapAngle(-roll); break;
            }
            e.Fields["angles"] = string.Create(inv, $"{pitch:0.###} {yaw:0.###} {roll:0.###}");
            return;
        }

        if (e.Fields.TryGetValue("angle", out string? angleStr)
            && float.TryParse(angleStr, NumberStyles.Float, inv, out float angle))
        {
            if (axis == 2)
            {
                if (MathF.Abs(angle + 1f) < 1e-3f) e.Fields["angle"] = "-2";
                else if (MathF.Abs(angle + 2f) < 1e-3f) e.Fields["angle"] = "-1";
            }
            else if (MathF.Abs(angle + 1f) > 1e-3f && MathF.Abs(angle + 2f) > 1e-3f)
            {
                float mirrored = axis == 0 ? WrapAngle(180f - angle) : WrapAngle(-angle);
                e.Fields["angle"] = mirrored.ToString("0.###", inv);
            }
        }
    }

    private static void RotateEntityFacing90(VmapEntity e, int axis, float sign)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        float deltaDeg = sign * 90f;

        if (e.Fields.TryGetValue("angles", out string? anglesStr)
            && VmapEntity.TryParseVector(anglesStr, out Vector3 pyr))
        {
            if (axis == 2)
            {
                e.Fields["angles"] = string.Create(inv, $"{pyr.X:0.###} {WrapAngle(pyr.Y + deltaDeg):0.###} {pyr.Z:0.###}");
                return;
            }

            Vector3 fwd = AnglesToForward(pyr.X, pyr.Y);
            Vector3 rotFwd = Rotate90(fwd, axis, sign);
            ForwardToPitchYaw(rotFwd, out float newPitch, out float newYaw);
            e.Fields["angles"] = string.Create(inv, $"{newPitch:0.###} {newYaw:0.###} {pyr.Z:0.###}");
            return;
        }

        if (e.Fields.TryGetValue("angle", out string? angleStr)
            && float.TryParse(angleStr, NumberStyles.Float, inv, out float angle))
        {
            bool isUp = MathF.Abs(angle + 1f) < 1e-3f;
            bool isDown = MathF.Abs(angle + 2f) < 1e-3f;

            if (axis == 2)
            {
                if (!isUp && !isDown)
                    e.Fields["angle"] = WrapAngle(angle + deltaDeg).ToString("0.###", inv);
                return;
            }

            Vector3 fwd = isUp ? new Vector3(0f, 0f, 1f)
                : isDown ? new Vector3(0f, 0f, -1f)
                : AnglesToForward(0f, angle);
            Vector3 rotFwd = Rotate90(fwd, axis, sign);
            if (rotFwd.Z > 0.99f)
                e.Fields["angle"] = "-1";
            else if (rotFwd.Z < -0.99f)
                e.Fields["angle"] = "-2";
            else
            {
                float newYaw = WrapAngle(MathF.Atan2(rotFwd.Y, rotFwd.X) * (180f / MathF.PI));
                e.Fields["angle"] = newYaw.ToString("0.###", inv);
            }
        }
    }

    private static Vector3 AnglesToForward(float pitchDeg, float yawDeg)
    {
        float p = pitchDeg * (MathF.PI / 180f);
        float y = yawDeg * (MathF.PI / 180f);
        float cp = MathF.Cos(p);
        return new Vector3(cp * MathF.Cos(y), cp * MathF.Sin(y), -MathF.Sin(p));
    }

    private static void ForwardToPitchYaw(Vector3 fwd, out float pitchDeg, out float yawDeg)
    {
        float horiz = MathF.Sqrt(fwd.X * fwd.X + fwd.Y * fwd.Y);
        pitchDeg = MathF.Atan2(-fwd.Z, horiz) * (180f / MathF.PI);
        yawDeg = horiz > 1e-5f ? WrapAngle(MathF.Atan2(fwd.Y, fwd.X) * (180f / MathF.PI)) : 0f;
    }

    private static float WrapAngle(float deg)
    {
        float d = deg % 360f;
        if (d < 0f)
            d += 360f;
        return MathF.Abs(d - 360f) < 1e-4f || MathF.Abs(d) < 1e-4f ? 0f : d;
    }

    /// <summary>
    /// Clip an upward-facing brush polygon's XY projection against the footprint rectangle
    /// <c>[x0, x1] × [y0, y1]</c> and return the highest point of that face over the overlap
    /// that does not sit above <paramref name="maxAllowedZ"/>.
    /// </summary>
    private static bool TryFindSurfaceZUnderRect(
        VmapPlane plane,
        Vector3[] winding,
        float x0, float x1,
        float y0, float y1,
        float maxAllowedZ,
        out float surfaceZ)
    {
        surfaceZ = float.NegativeInfinity;
        if (plane.Normal.Z <= 0.1f || winding.Length < 3)
            return false;

        var poly = new List<Vector2>(winding.Length + 4);
        for (int i = 0; i < winding.Length; i++)
            poly.Add(new Vector2(winding[i].X, winding[i].Y));

        poly = ClipPolygon2D(poly, p => p.X >= x0, (a, b) => IntersectX(a, b, x0));
        if (poly.Count < 3) return false;
        poly = ClipPolygon2D(poly, p => p.X <= x1, (a, b) => IntersectX(a, b, x1));
        if (poly.Count < 3) return false;
        poly = ClipPolygon2D(poly, p => p.Y >= y0, (a, b) => IntersectY(a, b, y0));
        if (poly.Count < 3) return false;
        poly = ClipPolygon2D(poly, p => p.Y <= y1, (a, b) => IntersectY(a, b, y1));
        if (poly.Count < 3) return false;

        // Ignore degenerate hairline overlaps.
        float area2 = 0f;
        for (int i = 0; i < poly.Count; i++)
        {
            Vector2 a = poly[i];
            Vector2 b = poly[(i + 1) % poly.Count];
            area2 += a.X * b.Y - b.X * a.Y;
        }
        if (MathF.Abs(area2) < 1e-4f)
            return false;

        float minZ = float.MaxValue;
        float maxZ = float.NegativeInfinity;
        foreach (Vector2 pt in poly)
        {
            float z = (plane.Dist - plane.Normal.X * pt.X - plane.Normal.Y * pt.Y) / plane.Normal.Z;
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
        }

        // Skip ceilings / upper floors whose lowest overlapping point is above the object's bottom.
        if (minZ > maxAllowedZ)
            return false;

        surfaceZ = MathF.Min(maxZ, maxAllowedZ);
        return true;
    }

    private static List<Vector2> ClipPolygon2D(
        List<Vector2> input,
        Func<Vector2, bool> inside,
        Func<Vector2, Vector2, Vector2> intersect)
    {
        var output = new List<Vector2>(input.Count + 2);
        if (input.Count == 0)
            return output;

        Vector2 prev = input[^1];
        bool prevIn = inside(prev);
        for (int i = 0; i < input.Count; i++)
        {
            Vector2 curr = input[i];
            bool currIn = inside(curr);
            if (currIn)
            {
                if (!prevIn)
                    output.Add(intersect(prev, curr));
                output.Add(curr);
            }
            else if (prevIn)
            {
                output.Add(intersect(prev, curr));
            }
            prev = curr;
            prevIn = currIn;
        }
        return output;
    }

    private static Vector2 IntersectX(Vector2 a, Vector2 b, float x)
    {
        float dx = b.X - a.X;
        float t = MathF.Abs(dx) < 1e-12f ? 0f : (x - a.X) / dx;
        return new Vector2(x, a.Y + (b.Y - a.Y) * t);
    }

    private static Vector2 IntersectY(Vector2 a, Vector2 b, float y)
    {
        float dy = b.Y - a.Y;
        float t = MathF.Abs(dy) < 1e-12f ? 0f : (y - a.Y) / dy;
        return new Vector2(a.X + (b.X - a.X) * t, y);
    }

    private static float Comp(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    private static Vector3 AxisVector(int axis, float value) => axis switch
    {
        0 => new Vector3(value, 0f, 0f),
        1 => new Vector3(0f, value, 0f),
        _ => new Vector3(0f, 0f, value),
    };

    private static string AxisName(int axis) => axis switch { 0 => "X", 1 => "Y", _ => "Z" };
}
