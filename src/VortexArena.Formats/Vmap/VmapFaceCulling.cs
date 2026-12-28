using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Removes the parts of a brush face that are buried inside another solid brush — the step a compiler does and
/// a raw plane-set evaluation does not.
///
/// Why this is not optional. A Quake map is authored as heavily OVERLAPPING solids: a wall brush runs straight
/// through the floor brush, a pillar is sunk into both, trim is embedded in the wall behind it. q3map2 chops
/// every brush side against the other brushes and emits only the fragments with empty space in front of them,
/// so the compiled level contains just its visible skin. Evaluating the plane sets directly — which is what
/// makes an edited map viewable with no compile step — reproduces the mapper's overlapping solids instead, and
/// the buried faces are then painted over the rooms: measured on stormkeep, that is an extra ~38% of drawn
/// surface area, and from inside a corridor you end up looking at the far side of the masonry behind you
/// rather than at the corridor.
///
/// The rule is q3map2's, and it is exact rather than a heuristic: subtract each overlapping opaque solid from
/// the face polygon and keep whatever survives. Faces that merely TOUCH another brush (two floor brushes
/// sharing a seam) keep their full area, because a winding lying on a clip plane counts as inside that plane
/// but is still separated by the brush's other planes — the same epsilon convention as
/// <c>ClipWindingEpsilon</c>. A face lying flush against a solid's surface, with nothing but that solid in
/// front of it, ends up inside every plane and is dropped, which is exactly right: nobody can see it.
/// </summary>
public sealed class VmapFaceCulling
{
    /// <summary>Q3 CONTENTS_SOLID.</summary>
    private const int ContentsSolid = 0x1;

    /// <summary>Q3 CONTENTS_TRANSLUCENT — you can see through it, so it must not erase what is behind it.</summary>
    private const int ContentsTranslucent = 0x2000_0000;

    /// <summary>Grid cell edge in Quake units for the occluder broadphase.</summary>
    private const float CellSize = 128f;

    /// <summary>Bounds slack when gathering candidates, so a face flush against a brush still finds it.</summary>
    private const float BoundsSlack = 1f;

    /// <summary>On-plane tolerance, in Quake units. Matches q3map2's winding epsilon.</summary>
    private const float SplitEpsilon = 0.01f;

    /// <summary>Normal agreement (cos ~2.5°) for calling two planes the same surface.</summary>
    private const float CoplanarDot = 0.999f;

    /// <summary>Plane-distance tolerance, in Quake units, for calling two planes the same surface.</summary>
    private const float CoplanarDistance = 0.1f;

    private readonly List<Occluder> _occluders;
    private readonly Dictionary<(int X, int Y, int Z), List<int>> _grid;

    /// <summary>An opaque solid that can hide other faces, with its planes, drawable-face mask, and bounds precomputed.</summary>
    private readonly struct Occluder
    {
        public Occluder(
            VmapBrush? brush,
            int brushId,
            VmapPlane[] planes,
            ulong drawableMask,
            bool[]? drawableOverflow,
            Vector3 min,
            Vector3 max)
        {
            Brush = brush;
            BrushId = brushId;
            Planes = planes;
            DrawableMask = drawableMask;
            DrawableOverflow = drawableOverflow;
            Min = min;
            Max = max;
            Center = (min + max) * 0.5f;
            Extent = (max - min) * 0.5f;
        }

        public VmapBrush? Brush { get; }
        public int BrushId { get; }
        public VmapPlane[] Planes { get; }
        public ulong DrawableMask { get; }
        public bool[]? DrawableOverflow { get; }
        public Vector3 Min { get; }
        public Vector3 Max { get; }
        public Vector3 Center { get; }
        public Vector3 Extent { get; }

        public bool FaceDraws(int faceIndex)
            => faceIndex < 64
                ? (DrawableMask & (1UL << faceIndex)) != 0
                : (DrawableOverflow is not null && (uint)(faceIndex - 64) < (uint)DrawableOverflow.Length && DrawableOverflow[faceIndex - 64]);
    }

    /// <summary>
    /// Index every brush in <paramref name="doc"/> that can hide geometry.
    /// </summary>
    /// <param name="doc">The document being drawn.</param>
    /// <param name="isVisible">
    /// Predicate for "this brush is part of the world being shown". Hidden brushes must not occlude: filtering
    /// another gametype's <c>func_wall</c> out of the view and still letting it carve holes in the walls
    /// behind it would leave the mapper looking at gaps with no visible cause.
    /// </param>
    public VmapFaceCulling(VmapDocument doc, Func<VmapBrush, bool>? isVisible = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        _occluders = new();
        _grid = new();

        var solids = new List<VmapBrush>(doc.Brushes.Count);
        foreach (VmapBrush brush in doc.Brushes)
            if (!brush.IsToolBrush && IsOpaqueSolid(brush) && (isVisible is null || isVisible(brush)))
                solids.Add(brush);

        // The bounds need every face winding, which is most of this constructor's cost and independent per brush.
        var bounds = new (bool Ok, Vector3 Min, Vector3 Max)[solids.Count];
        Parallel.For(0, solids.Count, i =>
        {
            bool ok = VmapWinding.TryGetBounds(solids[i], out Vector3 min, out Vector3 max);
            bounds[i] = (ok, min, max);
        });
        for (int i = 0; i < solids.Count; i++)
            if (bounds[i].Ok)
                AddOccluder(solids[i], bounds[i].Min, bounds[i].Max);
    }

    /// <summary>
    /// Index opaque solids whose planes and winding bounds were already computed by the caller (e.g.
    /// <see cref="VmapMapChecker"/>), avoiding a duplicate full-map winding pass.
    /// </summary>
    internal VmapFaceCulling(IEnumerable<(VmapBrush Brush, VmapPlane[] Planes, Vector3 Min, Vector3 Max)> precomputed)
    {
        _occluders = new();
        _grid = new();
        foreach ((VmapBrush brush, VmapPlane[] planes, Vector3 min, Vector3 max) in precomputed)
            AddOccluderWithPlanes(brush, planes, min, max);
    }

    /// <summary>
    /// Index flat-snapshot opaque solids without hydrating <see cref="VmapBrush"/> or <see cref="VmapFace"/> objects.
    /// </summary>
    internal VmapFaceCulling(IEnumerable<(int BrushId, VmapPlane[] Planes, ulong DrawableMask, bool[]? DrawableOverflow, Vector3 Min, Vector3 Max)> precomputed)
    {
        _occluders = new();
        _grid = new();
        foreach (var item in precomputed)
            AddOccluderCore(null, item.BrushId, item.Planes, item.DrawableMask, item.DrawableOverflow, item.Min, item.Max);
    }

    /// <summary>
    /// A second culler over the same finished index with working memory of its own, so several threads can call
    /// <see cref="Subtract"/> at once: one fork each.
    /// </summary>
    public VmapFaceCulling Fork() => new(this);

    private VmapFaceCulling(VmapFaceCulling source)
    {
        _occluders = source._occluders;
        _grid = source._grid;
    }

    /// <summary>
    /// Index only opaque solid brushes in <paramref name="doc"/> that can overlap any of
    /// <paramref name="regions"/> (expanded by <see cref="BoundsSlack"/> + margin), skipping untouched parts
    /// of the map during incremental cell rebuilds (backlog P7).
    ///
    /// Occluders are still indexed in exact <see cref="VmapDocument.Brushes"/> order so <see cref="Subtract"/>
    /// produces bit-identical face fragments for every face inside <paramref name="regions"/> compared to a
    /// full-map culler.
    /// </summary>
    public VmapFaceCulling(
        VmapDocument doc,
        Func<VmapBrush, bool>? isVisible,
        IReadOnlyList<VmapDirtyRegion> regions)
        : this(doc, isVisible, regions, knownBounds: null)
    {
    }

    internal VmapFaceCulling(
        VmapDocument doc,
        Func<VmapBrush, bool>? isVisible,
        IReadOnlyList<VmapDirtyRegion> regions,
        IReadOnlyDictionary<VmapBrush, (Vector3 Min, Vector3 Max)>? knownBounds,
        int maxParallelism = -1)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(regions);
        _occluders = new();
        _grid = new();
        if (regions.Count == 0)
            return;

        // Pad past BoundsSlack (1f) by an extra unit so a face flush against a neighbour outside the region
        // always indexes that neighbour identically to a full-map culler.
        const float regionPad = BoundsSlack + 1f;
        var padded = new VmapDirtyRegion[regions.Count];
        VmapDirtyRegion union = regions[0].Expanded(regionPad);
        padded[0] = union;
        for (int i = 1; i < regions.Count; i++)
        {
            VmapDirtyRegion pr = regions[i].Expanded(regionPad);
            padded[i] = pr;
            union = VmapDirtyRegion.Union(union, pr);
        }

        Vector3 unionCenter = (union.Min + union.Max) * 0.5f;
        Vector3 unionExtent = (union.Max - union.Min) * 0.5f;

        var candidates = new List<VmapBrush>();
        foreach (VmapBrush brush in doc.Brushes)
        {
            if (brush.IsToolBrush || !IsOpaqueSolid(brush))
                continue;
            if (isVisible is not null && !isVisible(brush))
                continue;

            // Zero-allocation plane test against the padded union skips untouched brushes without evaluating windings.
            if (VmapIncrementalTracker.BoxIsOutsideBrush(brush, unionCenter, unionExtent, tolerance: 0.5f))
                continue;

            if (padded.Length > 1)
            {
                bool hitAny = false;
                for (int r = 0; r < padded.Length; r++)
                {
                    VmapDirtyRegion pr = padded[r];
                    Vector3 rc = (pr.Min + pr.Max) * 0.5f;
                    Vector3 re = (pr.Max - pr.Min) * 0.5f;
                    if (!VmapIncrementalTracker.BoxIsOutsideBrush(brush, rc, re, tolerance: 0.5f))
                    {
                        hitAny = true;
                        break;
                    }
                }
                if (!hitAny)
                    continue;
            }

            candidates.Add(brush);
        }

        if (candidates.Count == 0)
            return;

        var bounds = new (bool Ok, Vector3 Min, Vector3 Max)[candidates.Count];
        if (candidates.Count >= 64 && maxParallelism != 1)
        {
            var pOpts = maxParallelism > 1
                ? new ParallelOptions { MaxDegreeOfParallelism = maxParallelism }
                : new ParallelOptions();
            Parallel.For(0, candidates.Count, pOpts, i =>
            {
                VmapBrush brush = candidates[i];
                if (knownBounds is not null && knownBounds.TryGetValue(brush, out (Vector3 Min, Vector3 Max) known))
                {
                    bounds[i] = (true, known.Min, known.Max);
                    return;
                }
                bool ok = VmapWinding.TryGetBounds(brush, out Vector3 min, out Vector3 max);
                bounds[i] = (ok, min, max);
            });
        }
        else
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                VmapBrush brush = candidates[i];
                if (knownBounds is not null && knownBounds.TryGetValue(brush, out (Vector3 Min, Vector3 Max) known))
                {
                    bounds[i] = (true, known.Min, known.Max);
                    continue;
                }
                bool ok = VmapWinding.TryGetBounds(brush, out Vector3 min, out Vector3 max);
                bounds[i] = (ok, min, max);
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            if (!bounds[i].Ok)
                continue;

            Vector3 min = bounds[i].Min;
            Vector3 max = bounds[i].Max;
            bool overlaps = false;
            for (int r = 0; r < padded.Length; r++)
            {
                if (padded[r].Overlaps(min, max))
                {
                    overlaps = true;
                    break;
                }
            }
            if (!overlaps)
                continue;

            AddOccluder(candidates[i], min, max);
        }
    }

    private void AddOccluder(VmapBrush brush, Vector3 min, Vector3 max)
    {
        var planes = new VmapPlane[brush.Faces.Count];
        for (int i = 0; i < brush.Faces.Count; i++)
            planes[i] = brush.Faces[i].Plane;

        AddOccluderWithPlanes(brush, planes, min, max);
    }

    private void AddOccluderWithPlanes(VmapBrush brush, VmapPlane[] planes, Vector3 min, Vector3 max)
    {
        ulong mask = 0UL;
        bool[]? overflow = brush.Faces.Count > 64 ? new bool[brush.Faces.Count - 64] : null;
        for (int i = 0; i < brush.Faces.Count; i++)
        {
            VmapFace f = brush.Faces[i];
            bool draws = !VmapBrush.IsToolMaterial(f.Material)
                && (f.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) == 0;
            if (draws)
            {
                if (i < 64) mask |= 1UL << i;
                else overflow![i - 64] = true;
            }
        }
        AddOccluderCore(brush, brush.Id, planes, mask, overflow, min, max);
    }

    private void AddOccluderCore(
        VmapBrush? brush,
        int brushId,
        VmapPlane[] planes,
        ulong drawableMask,
        bool[]? drawableOverflow,
        Vector3 min,
        Vector3 max)
    {
        int index = _occluders.Count;
        _occluders.Add(new Occluder(brush, brushId, planes, drawableMask, drawableOverflow, min, max));

        int x0 = (int)MathF.Floor(min.X / CellSize), x1 = (int)MathF.Floor(max.X / CellSize);
        int y0 = (int)MathF.Floor(min.Y / CellSize), y1 = (int)MathF.Floor(max.Y / CellSize);
        int z0 = (int)MathF.Floor(min.Z / CellSize), z1 = (int)MathF.Floor(max.Z / CellSize);

        for (int x = x0; x <= x1; x++)
        for (int y = y0; y <= y1; y++)
        for (int z = z0; z <= z1; z++)
        {
            var cell = (x, y, z);
            if (!_grid.TryGetValue(cell, out List<int>? bucket))
            {
                bucket = new List<int>();
                _grid[cell] = bucket;
            }
            bucket.Add(index);
        }
    }

    /// <summary>Number of indexed occluders (diagnostics).</summary>
    public int OccluderCount => _occluders.Count;

    /// <summary>Per-occluder visit stamps, so a brush spanning several grid cells is only subtracted once.</summary>
    private int[] _stamp = Array.Empty<int>();
    private int _stampEpoch;

    private List<List<Vector3>> _fragments = new();
    private List<List<Vector3>> _scratch = new();
    // Pool of dead/buried intermediate polygon lists. Surviving fragments returned in `_fragments` are
    // NEVER returned to this pool, preserving the contract that callers own the returned polygons across calls.
    private readonly Stack<List<Vector3>> _freePolys = new(32);

    private List<Vector3> RentPoly(int minCap)
    {
        if (_freePolys.Count > 0)
        {
            List<Vector3> list = _freePolys.Pop();
            list.Clear();
            return list;
        }
        return new List<Vector3>(Math.Max(minCap, 8));
    }

    private void ReturnPoly(List<Vector3> list)
    {
        if (_freePolys.Count < 128)
        {
            list.Clear();
            _freePolys.Push(list);
        }
    }

    /// <summary>
    /// Zero-allocation boolean occlusion query: returns true when <paramref name="winding"/> is completely
    /// buried by overlapping solids, recycling all surviving fragment lists back to the internal pool.
    /// </summary>
    public bool IsFullyBuried(VmapBrush owner, VmapPlane facePlane, IReadOnlyList<Vector3> winding)
    {
        List<List<Vector3>> surviving = Subtract(owner, facePlane, winding);
        bool buried = surviving.Count == 0;
        for (int i = 0; i < surviving.Count; i++)
            ReturnPoly(surviving[i]);
        surviving.Clear();
        return buried;
    }

    internal bool IsFullyBuried(int ownerBrushId, VmapPlane facePlane, IReadOnlyList<Vector3> winding)
    {
        List<List<Vector3>> surviving = SubtractCore(null, ownerBrushId, facePlane, winding);
        bool buried = surviving.Count == 0;
        for (int i = 0; i < surviving.Count; i++)
            ReturnPoly(surviving[i]);
        surviving.Clear();
        return buried;
    }

    /// <summary>
    /// Subtract every overlapping opaque solid from <paramref name="winding"/>, returning the visible
    /// fragments. Returns an empty list when the face is completely buried.
    ///
    /// The returned list is REUSED between calls — copy anything you need to keep. It is called once per
    /// drawable face of every rebuild, so the alternative is thousands of throwaway lists per edit.
    /// </summary>
    /// <param name="owner">The brush the face belongs to — it never occludes its own faces.</param>
    /// <param name="facePlane">The face's own plane, used to reject occluders that cannot reach it.</param>
    /// <param name="winding">The face polygon, in Quake space.</param>
    public List<List<Vector3>> Subtract(VmapBrush owner, VmapPlane facePlane, IReadOnlyList<Vector3> winding)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return SubtractCore(owner, owner.Id, facePlane, winding);
    }

    private List<List<Vector3>> SubtractCore(VmapBrush? owner, int ownerId, VmapPlane facePlane, IReadOnlyList<Vector3> winding)
    {
        ArgumentNullException.ThrowIfNull(winding);

        _fragments.Clear();
        List<Vector3> init = RentPoly(winding.Count);
        for (int i = 0; i < winding.Count; i++)
            init.Add(winding[i]);
        _fragments.Add(init);
        if (winding.Count < 3 || _occluders.Count == 0)
            return _fragments;

        Vector3 fMin = winding[0], fMax = winding[0];
        for (int i = 1; i < winding.Count; i++)
        {
            fMin = Vector3.Min(fMin, winding[i]);
            fMax = Vector3.Max(fMax, winding[i]);
        }
        fMin -= new Vector3(BoundsSlack);
        fMax += new Vector3(BoundsSlack);

        Vector3 center = (fMin + fMax) * 0.5f, extent = (fMax - fMin) * 0.5f;

        if (_stamp.Length < _occluders.Count)
            _stamp = new int[_occluders.Count];
        _stampEpoch++;

        int x0 = (int)MathF.Floor(fMin.X / CellSize), x1 = (int)MathF.Floor(fMax.X / CellSize);
        int y0 = (int)MathF.Floor(fMin.Y / CellSize), y1 = (int)MathF.Floor(fMax.Y / CellSize);
        int z0 = (int)MathF.Floor(fMin.Z / CellSize), z1 = (int)MathF.Floor(fMax.Z / CellSize);

        for (int x = x0; x <= x1; x++)
        for (int y = y0; y <= y1; y++)
        for (int z = z0; z <= z1; z++)
        {
            if (!_grid.TryGetValue((x, y, z), out List<int>? bucket))
                continue;

            foreach (int oi in bucket)
            {
                if (_stamp[oi] == _stampEpoch)
                    continue;
                _stamp[oi] = _stampEpoch;

                Occluder o = _occluders[oi];
                if (owner is not null ? ReferenceEquals(o.Brush, owner) : o.BrushId == ownerId)
                    continue;
                if (o.Max.X < fMin.X || o.Min.X > fMax.X || o.Max.Y < fMin.Y || o.Min.Y > fMax.Y
                    || o.Max.Z < fMin.Z || o.Min.Z > fMax.Z)
                    continue;
                // The polygon lies in its own plane, so only a solid that CROSSES that plane can contain any
                // part of it. Rejecting the rest here is what keeps this loop off the frame budget: a face
                // typically shares its bounding box with many brushes that sit entirely above or below it.
                if (BoxMissesPlane(facePlane, o.Center, o.Extent))
                    continue;
                // A face lying on this solid's own OUTWARD surface, pointing the same way, is not buried by
                // it — the two brushes share a skin, and open space is still in front. Exactly one of the
                // pair may draw or they z-fight, so the loser is chopped by the winner instead, which is
                // what q3map2's brush CSG does for the same overlap.
                if (KeepsSharedSurface(ownerId, in o, facePlane))
                    continue;
                // Boxes overlapping is not volumes overlapping. Most survivors of the bounds test are still
                // wholly outside one of the occluder's planes, and answering that from the face's box costs a
                // handful of dot products against no allocation at all.
                if (BoxIsOutside(o.Planes, center, extent))
                    continue;

                _scratch.Clear();
                foreach (List<Vector3> fragment in _fragments)
                    SubtractOne(fragment, o.Planes, _scratch);

                (_fragments, _scratch) = (_scratch, _fragments);
                if (_fragments.Count == 0)
                    return _fragments;
            }
        }

        return _fragments;
    }

    /// <summary>
    /// Subtract one convex volume from one polygon, appending the surviving pieces to <paramref name="output"/>.
    ///
    /// The decomposition is the standard one: piece <c>i</c> is the part of the polygon outside plane <c>i</c>
    /// but inside planes <c>0..i-1</c>. Those pieces are disjoint, and whatever is still inside after the last
    /// plane is inside the volume and therefore invisible.
    ///
    /// The first plane the polygon lies wholly in front of separates it from the volume entirely: Split hands
    /// the whole polygon back as <c>outside</c> with nothing inside, which ends the loop immediately. That is
    /// the early-out for the large majority of pairs that clear the bounds test without really overlapping.
    ///
    /// Other pairs only turn out to be apart after a few cuts. The polygon is then handed back whole: kept, those
    /// cuts multiply with every solid nearby. A compiled-in model has one collision brush for each of its
    /// triangles, and four crates came to a million slivers that way.
    /// </summary>
    private void SubtractOne(List<Vector3> polygon, VmapPlane[] planes, List<List<Vector3>> output)
    {
        int start = output.Count;
        List<Vector3> remaining = polygon;
        for (int pi = 0; pi < planes.Length; pi++)
        {
            Split(remaining, planes[pi], out List<Vector3>? outside, out List<Vector3>? inside);
            // Never return `polygon` during the loop because Whole() may restore it if inside is null or IsHair.
            if (!ReferenceEquals(outside, remaining) && !ReferenceEquals(inside, remaining)
                && !ReferenceEquals(remaining, polygon))
                ReturnPoly(remaining);
            if (outside is not null)
                output.Add(outside);
            if (inside is null)
            {
                Whole();
                return;
            }
            remaining = inside;
        }
        // `remaining` is inside every plane — buried, so it is deliberately not emitted. A hair along an edge is
        // the rounding of two solids that touch.
        if (output.Count > start && IsHair(remaining))
        {
            if (!ReferenceEquals(remaining, polygon))
                ReturnPoly(remaining);
            Whole();
            return;
        }

        if (!ReferenceEquals(remaining, polygon))
            ReturnPoly(remaining);
        bool keptPolygon = false;
        for (int i = start; i < output.Count; i++)
        {
            if (ReferenceEquals(output[i], polygon))
            {
                keptPolygon = true;
                break;
            }
        }
        if (!keptPolygon)
            ReturnPoly(polygon);

        void Whole()
        {
            if (output.Count - start == 1 && ReferenceEquals(output[start], polygon))
                return;
            for (int i = start; i < output.Count; i++)
                if (!ReferenceEquals(output[i], polygon))
                    ReturnPoly(output[i]);
            output.RemoveRange(start, output.Count - start);
            output.Add(polygon);
        }
    }

    /// <summary>True for a piece narrower than the tolerance for calling two planes one.</summary>
    private static bool IsHair(List<Vector3> polygon)
    {
        Vector3 twice = Vector3.Zero;
        float longest = 0;
        for (int i = 1; i < polygon.Count; i++)
        {
            longest = MathF.Max(longest, Vector3.DistanceSquared(polygon[0], polygon[i]));
            if (i + 1 < polygon.Count)
                twice += Vector3.Cross(polygon[i] - polygon[0], polygon[i + 1] - polygon[0]);
        }
        return twice.LengthSquared() < longest * (4 * CoplanarDistance * CoplanarDistance);
    }

    /// <summary>
    /// Split a polygon by a plane into the part in FRONT (outside the brush) and the part BEHIND (inside it).
    ///
    /// Follows q3map2's <c>ClipWindingEpsilon</c> convention for the degenerate case: a polygon lying ON the
    /// plane goes wholly to the inside. That single choice is what makes touching brushes behave — a floor
    /// brush's top face is coplanar with its neighbour's top plane, so it survives on the neighbour's SIDE
    /// planes instead of being eaten at the seam.
    /// </summary>
    private void Split(List<Vector3> polygon, VmapPlane plane, out List<Vector3>? front, out List<Vector3>? back)
    {
        int count = polygon.Count;

        Span<float> dists = count <= 64 ? stackalloc float[count + 1] : new float[count + 1];
        Span<int> sides = count <= 64 ? stackalloc int[count + 1] : new int[count + 1];
        int frontCount = 0, backCount = 0;

        for (int i = 0; i < count; i++)
        {
            float d = Vector3.Dot(plane.Normal, polygon[i]) - plane.Dist;
            dists[i] = d;
            if (d > SplitEpsilon) { sides[i] = 1; frontCount++; }
            else if (d < -SplitEpsilon) { sides[i] = -1; backCount++; }
            else { sides[i] = 0; }
        }
        sides[count] = sides[0];
        dists[count] = dists[0];

        if (frontCount == 0)
        {
            // Nothing in front: either wholly behind, or wholly ON the plane. Both count as inside.
            front = null;
            back = polygon;
            return;
        }
        if (backCount == 0)
        {
            front = polygon;
            back = null;
            return;
        }

        List<Vector3> f = RentPoly(count + 4);
        List<Vector3> b = RentPoly(count + 4);

        for (int i = 0; i < count; i++)
        {
            Vector3 p1 = polygon[i];

            if (sides[i] == 0)
            {
                f.Add(p1);
                b.Add(p1);
                continue;
            }
            if (sides[i] == 1)
                f.Add(p1);
            else
                b.Add(p1);

            if (sides[i + 1] == 0 || sides[i + 1] == sides[i])
                continue;

            Vector3 p2 = polygon[i + 1 < count ? i + 1 : 0];
            float denom = dists[i] - dists[i + 1];
            if (MathF.Abs(denom) < 1e-12f)
                continue;
            Vector3 mid = p1 + (p2 - p1) * (dists[i] / denom);
            f.Add(mid);
            b.Add(mid);
        }

        if (f.Count >= 3)
            front = f;
        else
        {
            ReturnPoly(f);
            front = null;
        }
        if (b.Count >= 3)
            back = b;
        else
        {
            ReturnPoly(b);
            back = null;
        }
    }

    /// <summary>
    /// Whether <paramref name="owner"/> keeps a face lying in the same plane, facing the same way, as one of
    /// <paramref name="other"/>'s own outward faces.
    ///
    /// The brushes present one shared surface there, so only one of them may draw it. The winner must be a
    /// face that is actually DRAWN: Q3 maps routinely build a wall as a structural shell caulked on the
    /// visible side with a textured skin brush laid flush on top of it, and handing the surface to the caulk
    /// face would filter it away and leave a hole where the wall should be. When both are drawable the choice
    /// is arbitrary but must be stable across rebuilds, so it breaks on brush id.
    /// </summary>
    private static bool KeepsSharedSurface(int ownerId, in Occluder other, VmapPlane facePlane)
    {
        VmapPlane[] planes = other.Planes;
        for (int i = 0; i < planes.Length; i++)
        {
            VmapPlane p = planes[i];
            if (Vector3.Dot(p.Normal, facePlane.Normal) <= CoplanarDot
                || MathF.Abs(p.Dist - facePlane.Dist) >= CoplanarDistance)
                continue;

            bool otherDraws = other.FaceDraws(i);
            return !otherDraws || ownerId <= other.BrushId;
        }
        return false;   // no shared surface: the normal burial rules apply
    }

    /// <summary>True when the box lies wholly to one side of the plane, so the plane does not cut through it.</summary>
    private static bool BoxMissesPlane(VmapPlane plane, Vector3 center, Vector3 extent)
    {
        Vector3 n = plane.Normal;
        float d = Vector3.Dot(n, center) - plane.Dist;
        float reach = MathF.Abs(n.X) * extent.X + MathF.Abs(n.Y) * extent.Y + MathF.Abs(n.Z) * extent.Z;
        return d - reach > SplitEpsilon || d + reach < -SplitEpsilon;
    }

    /// <summary>
    /// True when the box lies wholly in front of at least one of the volume's planes, which proves the two do
    /// not intersect. The converse does not hold — a box can straddle every plane and still miss the volume —
    /// so this is a conservative reject, never an accept.
    /// </summary>
    private static bool BoxIsOutside(VmapPlane[] planes, Vector3 center, Vector3 extent)
    {
        foreach (VmapPlane plane in planes)
        {
            Vector3 n = plane.Normal;
            float reach = MathF.Abs(n.X) * extent.X + MathF.Abs(n.Y) * extent.Y + MathF.Abs(n.Z) * extent.Z;
            if (Vector3.Dot(n, center) - reach - plane.Dist > SplitEpsilon)
                return true;
        }
        return false;
    }

    /// <summary>Only opaque solids hide anything: water, fog, clip volumes, glass and warpzones all leave what is behind them visible.</summary>
    internal static bool IsOpaqueSolid(VmapBrush brush)
        => (brush.ContentFlags & ContentsSolid) != 0 && (brush.ContentFlags & ContentsTranslucent) == 0
            && !brush.HasWarpzoneWindow();

    private static IEnumerable<(int X, int Y, int Z)> CellsFor(Vector3 min, Vector3 max)
    {
        int x0 = (int)MathF.Floor(min.X / CellSize), x1 = (int)MathF.Floor(max.X / CellSize);
        int y0 = (int)MathF.Floor(min.Y / CellSize), y1 = (int)MathF.Floor(max.Y / CellSize);
        int z0 = (int)MathF.Floor(min.Z / CellSize), z1 = (int)MathF.Floor(max.Z / CellSize);

        for (int x = x0; x <= x1; x++)
        for (int y = y0; y <= y1; y++)
        for (int z = z0; z <= z1; z++)
            yield return (x, y, z);
    }
}
