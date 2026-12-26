using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// An axis-aligned world-space region in Quake coordinates whose derived render geometry needs
/// regeneration after an edit (backlog P7).
/// </summary>
public readonly record struct VmapDirtyRegion(Vector3 Min, Vector3 Max)
{
    /// <summary>True when all bounds are finite and <see cref="Min"/> does not exceed <see cref="Max"/>.</summary>
    public bool IsValid =>
        float.IsFinite(Min.X) && float.IsFinite(Min.Y) && float.IsFinite(Min.Z)
        && float.IsFinite(Max.X) && float.IsFinite(Max.Y) && float.IsFinite(Max.Z)
        && Min.X <= Max.X && Min.Y <= Max.Y && Min.Z <= Max.Z;

    /// <summary>Return this region grown symmetrically by <paramref name="padding"/> Quake units on every axis.</summary>
    public VmapDirtyRegion Expanded(float padding)
    {
        float p = MathF.Max(0f, padding);
        var pad = new Vector3(p);
        return new VmapDirtyRegion(Min - pad, Max + pad);
    }

    /// <summary>True when this region overlaps the axis-aligned box [<paramref name="min"/>, <paramref name="max"/>].</summary>
    public bool Overlaps(Vector3 min, Vector3 max)
        => Max.X >= min.X && Min.X <= max.X
           && Max.Y >= min.Y && Min.Y <= max.Y
           && Max.Z >= min.Z && Min.Z <= max.Z;

    /// <summary>True when this region overlaps <paramref name="other"/>.</summary>
    public bool Overlaps(VmapDirtyRegion other) => Overlaps(other.Min, other.Max);

    /// <summary>Smallest region enclosing both <paramref name="a"/> and <paramref name="b"/>.</summary>
    public static VmapDirtyRegion Union(VmapDirtyRegion a, VmapDirtyRegion b)
        => new(Vector3.Min(a.Min, b.Min), Vector3.Max(a.Max, b.Max));

    /// <summary>
    /// Add every spatial cell overlapped by this region (expanded by <paramref name="padding"/>) into
    /// <paramref name="cells"/>. Returns <c>false</c> if the region is invalid or would push the dirty set
    /// past <paramref name="maxCells"/>, signalling the caller to fall back to a full rebuild.
    /// </summary>
    public bool TryAddCells(
        HashSet<(int X, int Y, int Z)> cells,
        float cellSize,
        float padding = VmapIncrementalTracker.BoundaryPadding,
        int maxCells = VmapIncrementalTracker.MaxDirtyCells)
    {
        ArgumentNullException.ThrowIfNull(cells);
        if (!IsValid || cellSize <= 0f || !float.IsFinite(cellSize))
            return false;

        float pad = MathF.Max(0f, padding);
        var padVec = new Vector3(pad);
        (int x0, int y0, int z0) = VmapGeometryBuilder.CellKey(Min - padVec, cellSize);
        (int x1, int y1, int z1) = VmapGeometryBuilder.CellKey(Max + padVec, cellSize);

        long nx = (long)x1 - x0 + 1;
        long ny = (long)y1 - y0 + 1;
        long nz = (long)z1 - z0 + 1;
        if (nx <= 0 || ny <= 0 || nz <= 0 || nx > maxCells || ny > maxCells || nz > maxCells)
            return false;
        if (nx * ny > maxCells || nx * ny * nz > maxCells)
            return false;

        for (int x = x0; x <= x1; x++)
        for (int y = y0; y <= y1; y++)
        for (int z = z0; z <= z1; z++)
        {
            cells.Add((x, y, z));
            if (cells.Count > maxCells)
                return false;
        }

        return true;
    }
}

/// <summary>
/// Tracks world-space dirty regions accumulated across edit operations (<c>Apply</c>, <c>Undo</c>, <c>Redo</c>)
/// and converts them into bounded 1024-unit spatial cell sets for incremental world rebuilds (backlog P7).
///
/// Regions are padded by <see cref="BoundaryPadding"/> (2 Quake units) before mapping through
/// <see cref="VmapGeometryBuilder.CellKey"/> so faces resting directly on a cell boundary and adjacent brushes
/// whose occlusion culling (<see cref="VmapFaceCulling"/>) may be uncovered or newly occluded are always
/// included. Bulk edits touching more than 50% of occupied cells or global-state changes (blend-atlas layout,
/// group visibility, entity/light edits, or unsnapshotted removals) cleanly flag
/// <see cref="FullRebuildRequired"/>.
/// </summary>
public sealed class VmapIncrementalTracker
{
    /// <summary>
    /// World-space padding applied when mapping dirty AABBs to spatial cells so boundary-flush faces and
    /// touching neighbours in adjacent cells are always rebuilt together.
    /// </summary>
    public const float BoundaryPadding = 2f;

    /// <summary>
    /// If dirty cells exceed this fraction (50%) of the document's occupied cells, fall back to a full rebuild
    /// rather than patching cell by cell.
    /// </summary>
    public const float FullRebuildCellFraction = 0.5f;

    /// <summary>Hard ceiling on dirty cells before falling back to a full rebuild (guards degenerate bounds).</summary>
    public const int MaxDirtyCells = 512;

    private readonly List<VmapDirtyRegion> _regions = new();
    private bool _fullRebuildRequired;

    /// <summary>True when global state changed or a bulk/unbounded edit requires a full world rebuild.</summary>
    public bool FullRebuildRequired => _fullRebuildRequired;

    /// <summary>True when at least one dirty region or a full-rebuild flag is pending.</summary>
    public bool HasDirtyChanges => _fullRebuildRequired || _regions.Count > 0;

    /// <summary>Accumulated world-space dirty regions since the last drain.</summary>
    public IReadOnlyList<VmapDirtyRegion> DirtyRegions => _regions;

    /// <summary>Flag that the next world refresh must perform a full rebuild.</summary>
    public void MarkFullRebuildRequired() => _fullRebuildRequired = true;

    /// <summary>Clear all pending dirty regions and reset <see cref="FullRebuildRequired"/>.</summary>
    public void Clear()
    {
        _regions.Clear();
        _fullRebuildRequired = false;
    }

    /// <summary>Record one dirty world-space region. Invalid/non-finite regions trigger a full rebuild.</summary>
    public void RecordRegion(VmapDirtyRegion region)
    {
        if (!region.IsValid)
        {
            _fullRebuildRequired = true;
            return;
        }
        _regions.Add(region);
    }

    /// <summary>Record the exact winding bounds of a brush, if non-null.</summary>
    public bool TryRecordBrush(VmapBrush? brush, out VmapDirtyRegion region)
    {
        region = default;
        if (brush is null)
            return false;
        if (!VmapWinding.TryGetBounds(brush, out Vector3 min, out Vector3 max))
        {
            _fullRebuildRequired = true;
            return false;
        }
        region = new VmapDirtyRegion(min, max);
        RecordRegion(region);
        return true;
    }

    /// <summary>Record the control-hull bounds of a bezier patch, if non-null.</summary>
    public bool TryRecordPatch(VmapPatch? patch, out VmapDirtyRegion region)
    {
        region = default;
        if (patch is null)
            return false;
        if (!TryGetPatchBounds(patch, out Vector3 min, out Vector3 max))
        {
            _fullRebuildRequired = true;
            return false;
        }
        region = new VmapDirtyRegion(min, max);
        RecordRegion(region);
        return true;
    }

    /// <summary>
    /// Expand the pending dirty set with any surviving non-tool brush in <paramref name="doc"/> whose volume
    /// overlaps any region in <paramref name="directRegions"/> (padded by <see cref="BoundaryPadding"/>).
    ///
    /// Why: when a brush moves or is deleted, an overlapping brush that straddles a cell boundary (for example,
    /// a multi-cell floor slab) has its <see cref="VmapFaceCulling"/> fragments re-split, which can shift
    /// triangles whose centroids live in the neighbouring cell. Including those overlapping brushes keeps
    /// incremental rebuilds bit-identical to a full rebuild without z-fighting or stale fragments.
    /// </summary>
    public void RecordOverlappingNeighbors(
        VmapDocument doc,
        IReadOnlyList<VmapDirtyRegion> directRegions,
        IReadOnlySet<int>? skipBrushIds = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(directRegions);
        if (_fullRebuildRequired || directRegions.Count == 0)
            return;

        VmapDirtyRegion union = directRegions[0];
        for (int i = 1; i < directRegions.Count; i++)
            union = VmapDirtyRegion.Union(union, directRegions[i]);
        VmapDirtyRegion paddedUnion = union.Expanded(BoundaryPadding);
        Vector3 unionCenter = (paddedUnion.Min + paddedUnion.Max) * 0.5f;
        Vector3 unionExtent = (paddedUnion.Max - paddedUnion.Min) * 0.5f;

        VmapDirtyRegion[]? paddedIndividual = null;
        if (directRegions.Count > 1 && directRegions.Count <= 16)
        {
            paddedIndividual = new VmapDirtyRegion[directRegions.Count];
            for (int i = 0; i < directRegions.Count; i++)
                paddedIndividual[i] = directRegions[i].Expanded(BoundaryPadding);
        }

        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            VmapBrush neighbor = doc.Brushes[i];
            if (neighbor.IsToolBrush)
                continue;
            if (skipBrushIds is not null && skipBrushIds.Contains(neighbor.Id))
                continue;

            Vector3 nMin, nMax;
            VmapBrush.BoundsCacheEntry? cb = System.Threading.Volatile.Read(ref neighbor.CachedBounds);
            if (cb is not null && cb.PlaneHash == neighbor.ComputePlaneHash())
            {
                if (!cb.Ok)
                    continue;
                if (cb.Maxs.X < paddedUnion.Min.X || cb.Mins.X > paddedUnion.Max.X
                    || cb.Maxs.Y < paddedUnion.Min.Y || cb.Mins.Y > paddedUnion.Max.Y
                    || cb.Maxs.Z < paddedUnion.Min.Z || cb.Mins.Z > paddedUnion.Max.Z)
                    continue;
                nMin = cb.Mins;
                nMax = cb.Maxs;
            }
            else
            {
                // Zero-allocation separating-plane reject skips ~95%+ of untouched brushes in nanoseconds.
                if (BoxIsOutsideBrush(neighbor, unionCenter, unionExtent, tolerance: 0.5f))
                    continue;

                if (paddedIndividual is not null)
                {
                    bool hitAny = false;
                    for (int r = 0; r < paddedIndividual.Length; r++)
                    {
                        VmapDirtyRegion pr = paddedIndividual[r];
                        Vector3 rc = (pr.Min + pr.Max) * 0.5f;
                        Vector3 re = (pr.Max - pr.Min) * 0.5f;
                        if (!BoxIsOutsideBrush(neighbor, rc, re, tolerance: 0.5f))
                        {
                            hitAny = true;
                            break;
                        }
                    }
                    if (!hitAny)
                        continue;
                }

                if (!TryGetFastBrushBounds(neighbor, out nMin, out nMax))
                    continue;
            }

            bool overlaps = false;
            if (paddedIndividual is not null)
            {
                for (int r = 0; r < paddedIndividual.Length; r++)
                {
                    if (paddedIndividual[r].Overlaps(nMin, nMax))
                    {
                        overlaps = true;
                        break;
                    }
                }
            }
            else
            {
                for (int r = 0; r < directRegions.Count; r++)
                {
                    if (directRegions[r].Expanded(BoundaryPadding).Overlaps(nMin, nMax))
                    {
                        overlaps = true;
                        break;
                    }
                }
            }

            if (overlaps)
                RecordRegion(new VmapDirtyRegion(nMin, nMax));
        }
    }

    /// <summary>
    /// Drain all dirty regions since the last call into spatial cells of edge <paramref name="cellSize"/>
    /// (expanded by <see cref="BoundaryPadding"/>) and reset the tracker.
    ///
    /// Sets <paramref name="fullRebuild"/> to <c>true</c> if global state changed, a region exceeded
    /// <see cref="MaxDirtyCells"/>, or the unpadded dirty cells cover strictly more than 50% of the document's
    /// occupied cells.
    /// </summary>
    public HashSet<(int X, int Y, int Z)> ConsumeDirtyCells(
        VmapDocument doc, float cellSize, out bool fullRebuild)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (cellSize <= 0f || !float.IsFinite(cellSize))
            throw new ArgumentOutOfRangeException(nameof(cellSize), "Cell size must be positive and finite.");

        var dirtyCells = new HashSet<(int X, int Y, int Z)>();
        bool needFull = _fullRebuildRequired;

        var unpaddedDirty = new HashSet<(int X, int Y, int Z)>();
        if (!needFull && _regions.Count > 0)
        {
            for (int i = 0; i < _regions.Count; i++)
            {
                VmapDirtyRegion r = _regions[i];
                if (!r.TryAddCells(dirtyCells, cellSize, BoundaryPadding, MaxDirtyCells))
                {
                    needFull = true;
                    break;
                }
                // Track unpadded cells separately so a single brush sitting on the world origin (0,0,0)
                // padded into 7 empty negative cells does not falsely inflate the >50% bulk ratio.
                r.TryAddCells(unpaddedDirty, cellSize, padding: 0f, maxCells: MaxDirtyCells);
            }

            if (!needFull && unpaddedDirty.Count > 0)
            {
                int totalOccupiedCells = CountTotalCellsWithDirty(doc, cellSize, unpaddedDirty);
                if (totalOccupiedCells > 0
                    && unpaddedDirty.Count > totalOccupiedCells * FullRebuildCellFraction)
                {
                    needFull = true;
                }
            }
        }

        fullRebuild = needFull;
        Clear();
        return dirtyCells;
    }

    /// <summary>
    /// Count distinct spatial cells occupied by non-tool brushes and patches in <paramref name="doc"/>,
    /// unioned with <paramref name="unpaddedDirty"/> (so bulk deletions also count their vacated cells).
    /// </summary>
    private static int CountTotalCellsWithDirty(
        VmapDocument doc, float cellSize, HashSet<(int X, int Y, int Z)> unpaddedDirty)
    {
        var total = new HashSet<(int X, int Y, int Z)>(unpaddedDirty);
        // Once total cells reaches 2 * unpaddedDirty.Count, unpaddedDirty.Count <= total * 0.5f is guaranteed
        // and we can stop scanning early — making typical 1-brush edits on huge maps return in microseconds!
        int earlyStopThreshold = unpaddedDirty.Count * 2;

        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            VmapBrush brush = doc.Brushes[i];
            if (brush.IsToolBrush)
                continue;
            if (!TryGetFastBrushBounds(brush, out Vector3 min, out Vector3 max))
                continue;

            AddBoundsCellsCapped(total, min, max, cellSize, earlyStopThreshold);
            if (total.Count >= earlyStopThreshold)
                return total.Count;
        }

        for (int i = 0; i < doc.Patches.Count; i++)
        {
            VmapPatch patch = doc.Patches[i];
            if (!patch.IsValid)
                continue;
            if (!TryGetPatchBounds(patch, out Vector3 min, out Vector3 max))
                continue;

            AddBoundsCellsCapped(total, min, max, cellSize, earlyStopThreshold);
            if (total.Count >= earlyStopThreshold)
                return total.Count;
        }

        return total.Count;
    }

    private static void AddBoundsCellsCapped(
        HashSet<(int X, int Y, int Z)> cells, Vector3 min, Vector3 max, float cellSize, int stopAt)
    {
        (int x0, int y0, int z0) = VmapGeometryBuilder.CellKey(min, cellSize);
        (int x1, int y1, int z1) = VmapGeometryBuilder.CellKey(max, cellSize);

        // Guard against malformed huge brushes causing excessive loops.
        long spanX = (long)x1 - x0 + 1;
        long spanY = (long)y1 - y0 + 1;
        long spanZ = (long)z1 - z0 + 1;
        if (spanX <= 0 || spanY <= 0 || spanZ <= 0 || spanX > MaxDirtyCells || spanY > MaxDirtyCells || spanZ > MaxDirtyCells)
            return;

        for (int x = x0; x <= x1; x++)
        for (int y = y0; y <= y1; y++)
        for (int z = z0; z <= z1; z++)
        {
            cells.Add((x, y, z));
            if (cells.Count >= stopAt)
                return;
        }
    }

    /// <summary>
    /// Fast conservative AABB for a convex brush: derives bounds directly from axis-aligned bounding planes
    /// with zero heap allocation when all six axial slabs are present (true for ~90%+ of Quake brushes),
    /// falling back to <see cref="VmapWinding.TryGetBounds"/> for freely rotated solids.
    /// </summary>
    public static bool TryGetFastBrushBounds(VmapBrush brush, out Vector3 min, out Vector3 max)
    {
        ArgumentNullException.ThrowIfNull(brush);
        float minX = float.NegativeInfinity, maxX = float.PositiveInfinity;
        float minY = float.NegativeInfinity, maxY = float.PositiveInfinity;
        float minZ = float.NegativeInfinity, maxZ = float.PositiveInfinity;

        List<VmapFace> faces = brush.Faces;
        for (int i = 0; i < faces.Count; i++)
        {
            VmapPlane p = faces[i].Plane;
            Vector3 n = p.Normal;
            if (n.X > 0.9999f)       maxX = MathF.Min(maxX, p.Dist);
            else if (n.X < -0.9999f) minX = MathF.Max(minX, -p.Dist);
            else if (n.Y > 0.9999f)  maxY = MathF.Min(maxY, p.Dist);
            else if (n.Y < -0.9999f) minY = MathF.Max(minY, -p.Dist);
            else if (n.Z > 0.9999f)  maxZ = MathF.Min(maxZ, p.Dist);
            else if (n.Z < -0.9999f) minZ = MathF.Max(minZ, -p.Dist);
        }

        if (float.IsFinite(minX) && float.IsFinite(maxX)
            && float.IsFinite(minY) && float.IsFinite(maxY)
            && float.IsFinite(minZ) && float.IsFinite(maxZ))
        {
            if (minX > maxX + VmapWinding.OnEpsilon
                || minY > maxY + VmapWinding.OnEpsilon
                || minZ > maxZ + VmapWinding.OnEpsilon)
            {
                min = max = Vector3.Zero;
                return false;
            }
            min = new Vector3(MathF.Min(minX, maxX), MathF.Min(minY, maxY), MathF.Min(minZ, maxZ));
            max = new Vector3(MathF.Max(minX, maxX), MathF.Max(minY, maxY), MathF.Max(minZ, maxZ));
            return true;
        }

        return VmapWinding.TryGetBounds(brush, out min, out max);
    }

    /// <summary>
    /// Axis-aligned bounds enclosing a bezier patch's control grid. Because quadratic Bernstein weights are
    /// non-negative and sum to 1, every tessellated surface point lies inside the control-point convex hull,
    /// so this AABB strictly encloses all emitted patch triangles.
    /// </summary>
    public static bool TryGetPatchBounds(VmapPatch patch, out Vector3 min, out Vector3 max)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (patch.Controls.Count == 0)
        {
            min = max = Vector3.Zero;
            return false;
        }

        Vector3 lo = patch.Controls[0];
        Vector3 hi = lo;
        for (int i = 1; i < patch.Controls.Count; i++)
        {
            Vector3 cp = patch.Controls[i];
            lo = Vector3.Min(lo, cp);
            hi = Vector3.Max(hi, cp);
        }

        if (!float.IsFinite(lo.X) || !float.IsFinite(lo.Y) || !float.IsFinite(lo.Z)
            || !float.IsFinite(hi.X) || !float.IsFinite(hi.Y) || !float.IsFinite(hi.Z))
        {
            min = max = Vector3.Zero;
            return false;
        }

        min = lo;
        max = hi;
        return true;
    }

    /// <summary>
    /// Zero-allocation conservative reject: true when the axis-aligned box defined by
    /// (<paramref name="boxCenter"/>, <paramref name="boxExtent"/>) lies strictly in front of at least one of
    /// <paramref name="brush"/>'s outward face planes by more than <paramref name="tolerance"/> Quake units.
    /// Works identically for axial and arbitrarily rotated convex brushes.
    /// </summary>
    public static bool BoxIsOutsideBrush(
        VmapBrush brush, Vector3 boxCenter, Vector3 boxExtent, float tolerance = 0.5f)
    {
        List<VmapFace> faces = brush.Faces;
        for (int i = 0; i < faces.Count; i++)
        {
            VmapPlane plane = faces[i].Plane;
            Vector3 n = plane.Normal;
            float lenSq = n.LengthSquared();
            if (lenSq < 1e-12f)
                continue;

            float reach = MathF.Abs(n.X) * boxExtent.X
                        + MathF.Abs(n.Y) * boxExtent.Y
                        + MathF.Abs(n.Z) * boxExtent.Z;
            float threshold = MathF.Abs(lenSq - 1f) < 1e-3f ? tolerance : tolerance * MathF.Sqrt(lenSq);
            if (Vector3.Dot(n, boxCenter) - reach - plane.Dist > threshold)
                return true;
        }
        return false;
    }
}
