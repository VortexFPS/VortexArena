using System;
using System.Collections.Generic;
using System.Threading;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Lightweight flat-struct snapshot of the visible portion of a <see cref="VmapDocument"/> for building
/// render surfaces (<see cref="VmapGeometryBuilder.BuildSurfaces"/>) on a worker thread without touching live
/// editor objects or allocating millions of <see cref="VmapFace"/> instances on the main thread.
/// </summary>
public sealed class VmapSurfaceSnapshot
{
    private readonly record struct BrushSnap(
        int Id,
        int ContentFlags,
        int SubmodelIndex,
        bool IsDetail,
        bool IsToolBrush,
        int GroupId,
        VmapBrush.BoundsCacheEntry? CachedBounds,
        int FaceStart,
        int FaceCount);

    private readonly record struct FaceSnap(
        VmapPlane Plane,
        string Material,
        VmapTexProjection Projection,
        VmapBlend Blend,
        int WeightChannel,
        int SurfaceFlags,
        int ContentFlags,
        int BlendMapId,
        int ExtraStart,
        int ExtraCount);

    private readonly BrushSnap[] _brushes;
    private readonly FaceSnap[] _faces;
    private readonly VmapFaceLayer[] _extraLayers;
    private readonly VmapPatch[] _patches;
    private readonly VmapMesh[] _meshes;
    private readonly VmapBlendMap[] _blendMaps;

    private VmapSurfaceSnapshot(
        BrushSnap[] brushes,
        FaceSnap[] faces,
        VmapFaceLayer[] extraLayers,
        VmapPatch[] patches,
        VmapMesh[] meshes,
        VmapBlendMap[] blendMaps)
    {
        _brushes = brushes;
        _faces = faces;
        _extraLayers = extraLayers;
        _patches = patches;
        _meshes = meshes;
        _blendMaps = blendMaps;
    }

    public int BrushCount => _brushes.Length;

    /// <summary>
    /// Capture only brushes, patches and meshes visible under <paramref name="options"/> into flat arrays.
    /// Carries each brush's cached winding bounds so <see cref="VmapFaceCulling"/> on the worker avoids
    /// recomputing plane-triple intersections for unchanged brushes.
    /// </summary>
    public static VmapSurfaceSnapshot Capture(VmapDocument doc, VmapSurfaceOptions options)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(options);

        var visible = new List<VmapBrush>(doc.Brushes.Count);
        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            VmapBrush b = doc.Brushes[i];
            if (options.IsBrushVisible(b))
                visible.Add(b);
        }

        var visPatches = new List<VmapPatch>(doc.Patches.Count);
        for (int i = 0; i < doc.Patches.Count; i++)
        {
            VmapPatch p = doc.Patches[i];
            if (options.IsPatchVisible(p))
                visPatches.Add(p.Clone());
        }

        var visMeshes = new List<VmapMesh>(doc.Meshes.Count);
        for (int i = 0; i < doc.Meshes.Count; i++)
        {
            VmapMesh m = doc.Meshes[i];
            if (options.IsMeshVisible(m))
                visMeshes.Add(m.Clone());
        }

        return BuildSnapshot(visible, visPatches, visMeshes, doc.BlendMaps);
    }

    /// <summary>
    /// Capture only the visible brushes, occluder neighbors, and patches that can contribute to or occlude
    /// <paramref name="targetCells"/> under <paramref name="options"/>. Avoids snapshotting and hydrating all
    /// 75,000+ brushes of huge maps like Catharsis when an edit only dirties 1–4 spatial cells.
    /// </summary>
    public static VmapSurfaceSnapshot CaptureForCells(
        VmapDocument doc,
        VmapSurfaceOptions options,
        IReadOnlySet<(int X, int Y, int Z)> targetCells,
        float cellSize)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(targetCells);
        if (targetCells.Count == 0 || cellSize <= 0f || !float.IsFinite(cellSize))
            return BuildSnapshot(new List<VmapBrush>(0), new List<VmapPatch>(0), new List<VmapMesh>(0), doc.BlendMaps);

        int minCx = int.MaxValue, minCy = int.MaxValue, minCz = int.MaxValue;
        int maxCx = int.MinValue, maxCy = int.MinValue, maxCz = int.MinValue;
        foreach ((int cx, int cy, int cz) in targetCells)
        {
            if (cx < minCx) minCx = cx;
            if (cy < minCy) minCy = cy;
            if (cz < minCz) minCz = cz;
            if (cx > maxCx) maxCx = cx;
            if (cy > maxCy) maxCy = cy;
            if (cz > maxCz) maxCz = cz;
        }

        const float candidatePad = 1f;
        var padVec = new System.Numerics.Vector3(candidatePad);
        var unionMin = new System.Numerics.Vector3(minCx * cellSize, minCy * cellSize, minCz * cellSize) - padVec;
        var unionMax = new System.Numerics.Vector3((maxCx + 1) * cellSize, (maxCy + 1) * cellSize, (maxCz + 1) * cellSize) + padVec;
        System.Numerics.Vector3 unionCenter = (unionMin + unionMax) * 0.5f;
        System.Numerics.Vector3 unionExtent = (unionMax - unionMin) * 0.5f;

        (System.Numerics.Vector3 Center, System.Numerics.Vector3 Extent)[]? cellBoxes = null;
        if (targetCells.Count > 1 && targetCells.Count <= 32)
        {
            cellBoxes = new (System.Numerics.Vector3 Center, System.Numerics.Vector3 Extent)[targetCells.Count];
            float half = cellSize * 0.5f + candidatePad;
            var ext = new System.Numerics.Vector3(half);
            int idx = 0;
            foreach ((int cx, int cy, int cz) in targetCells)
            {
                var c = new System.Numerics.Vector3((cx + 0.5f) * cellSize, (cy + 0.5f) * cellSize, (cz + 0.5f) * cellSize);
                cellBoxes[idx++] = (c, ext);
            }
        }

        var selected = new List<VmapBrush>(256);
        int brushCount = doc.Brushes.Count;
        bool[] selectedMask = brushCount > 0 ? System.Buffers.ArrayPool<bool>.Shared.Rent(brushCount) : Array.Empty<bool>();
        if (brushCount > 0) Array.Clear(selectedMask, 0, brushCount);
        var occlRegions = options.CullOccludedFaces ? new List<VmapDirtyRegion>(8) : null;
        const float largeBrushSpanSq = 1536f * 1536f;

        try
        {
        for (int i = 0; i < brushCount; i++)
        {
            VmapBrush b = doc.Brushes[i];
            if (!options.IsBrushVisible(b))
                continue;

            VmapBrush.BoundsCacheEntry? cb = Volatile.Read(ref b.CachedBounds);
            bool hasFreshBounds = false;
            if (cb is not null && cb.PlaneHash == b.ComputePlaneHash())
            {
                // Empty/degenerate brushes produce zero windings and occlude nothing.
                if (!cb.Ok)
                    continue;
                hasFreshBounds = true;
                if (cb.Maxs.X < unionMin.X || cb.Mins.X > unionMax.X
                    || cb.Maxs.Y < unionMin.Y || cb.Mins.Y > unionMax.Y
                    || cb.Maxs.Z < unionMin.Z || cb.Mins.Z > unionMax.Z)
                    continue;
            }
            else if (VmapIncrementalTracker.BoxIsOutsideBrush(b, unionCenter, unionExtent, tolerance: 0.5f))
            {
                continue;
            }

            if (targetCells.Count > 1)
            {
                if (hasFreshBounds)
                {
                    (int bx0, int by0, int bz0) = VmapGeometryBuilder.CellKey(cb!.Mins - padVec, cellSize);
                    (int bx1, int by1, int bz1) = VmapGeometryBuilder.CellKey(cb.Maxs + padVec, cellSize);
                    // Only run per-cell lookup when the brush spans a bounded cell count; huge brushes pass directly.
                    long span = (long)(bx1 - bx0 + 1) * (by1 - by0 + 1) * (bz1 - bz0 + 1);
                    if (span <= 64)
                    {
                        bool hitsAny = false;
                        for (int cx = bx0; cx <= bx1 && !hitsAny; cx++)
                        for (int cy = by0; cy <= by1 && !hitsAny; cy++)
                        for (int cz = bz0; cz <= bz1; cz++)
                        {
                            if (targetCells.Contains((cx, cy, cz)))
                            {
                                hitsAny = true;
                                break;
                            }
                        }
                        if (!hitsAny)
                            continue;
                    }
                }
                else if (cellBoxes is not null)
                {
                    bool hitsAny = false;
                    for (int c = 0; c < cellBoxes.Length; c++)
                    {
                        if (!VmapIncrementalTracker.BoxIsOutsideBrush(b, cellBoxes[c].Center, cellBoxes[c].Extent, tolerance: 0.5f))
                        {
                            hitsAny = true;
                            break;
                        }
                    }
                    if (!hitsAny)
                        continue;
                }
            }

            selected.Add(b);
            selectedMask[i] = true;
            if (occlRegions is not null)
            {
                System.Numerics.Vector3 bMin, bMax;
                bool hasBounds;
                if (hasFreshBounds)
                {
                    bMin = cb!.Mins;
                    bMax = cb.Maxs;
                    hasBounds = true;
                }
                else
                {
                    hasBounds = VmapWinding.TryGetBounds(b, out bMin, out bMax);
                }

                if (hasBounds)
                {
                    // For map-spanning structural brushes (skyboxes, huge floors), mirror
                    // VmapGeometryBuilder.BuildSurfacesForCells by using ONLY the bounds of faces that actually
                    // overlap targetCells so one giant brush never widens the occluder box across the entire map.
                    if ((bMax - bMin).LengthSquared() > largeBrushSpanSq)
                    {
                        System.Numerics.Vector3[][] windings = VmapWinding.GetOrBuildBrushWindings(b, out _, out _, out _);
                        if (VmapGeometryBuilder.TryGetTargetFacesBounds(
                            b, windings, options.IncludeSky, targetCells, cellSize, out System.Numerics.Vector3 fMin, out System.Numerics.Vector3 fMax))
                        {
                            VmapGeometryBuilder.MergeOccluderRegion(occlRegions, new VmapDirtyRegion(fMin, fMax));
                        }
                    }
                    else
                    {
                        VmapGeometryBuilder.MergeOccluderRegion(occlRegions, new VmapDirtyRegion(bMin, bMax));
                    }
                }
            }
        }

        // Include solid occluder neighbors overlapping the candidate brushes' target-face regions so
        // VmapFaceCulling on the worker produces bit-identical face splits to full-document BuildSurfacesForCells.
        if (occlRegions is { Count: > 0 } && selected.Count > 0)
        {
            const float occlPad = 2f;
            var expanded = new VmapDirtyRegion[occlRegions.Count];
            var centers = new System.Numerics.Vector3[occlRegions.Count];
            var extents = new System.Numerics.Vector3[occlRegions.Count];
            System.Numerics.Vector3 allMin = new(float.MaxValue);
            System.Numerics.Vector3 allMax = new(float.MinValue);
            for (int r = 0; r < occlRegions.Count; r++)
            {
                VmapDirtyRegion er = occlRegions[r].Expanded(occlPad);
                expanded[r] = er;
                centers[r] = (er.Min + er.Max) * 0.5f;
                extents[r] = (er.Max - er.Min) * 0.5f;
                allMin = System.Numerics.Vector3.Min(allMin, er.Min);
                allMax = System.Numerics.Vector3.Max(allMax, er.Max);
            }
            System.Numerics.Vector3 allCenter = (allMin + allMax) * 0.5f;
            System.Numerics.Vector3 allExtent = (allMax - allMin) * 0.5f;
            int regCount = expanded.Length;

            for (int i = 0; i < doc.Brushes.Count; i++)
            {
                if (selectedMask[i]) continue;
                VmapBrush b = doc.Brushes[i];
                if (b.IsToolBrush)
                    continue;
                VmapBrush.BoundsCacheEntry? cb = Volatile.Read(ref b.CachedBounds);
                if (cb is not null && cb.PlaneHash == b.ComputePlaneHash())
                {
                    if (!cb.Ok)
                        continue;
                    if (cb.Maxs.X < allMin.X || cb.Mins.X > allMax.X
                        || cb.Maxs.Y < allMin.Y || cb.Mins.Y > allMax.Y
                        || cb.Maxs.Z < allMin.Z || cb.Mins.Z > allMax.Z)
                        continue;
                    if (regCount > 1)
                    {
                        bool hit = false;
                        for (int r = 0; r < regCount; r++)
                        {
                            if (expanded[r].Overlaps(cb.Mins, cb.Maxs))
                            {
                                hit = true;
                                break;
                            }
                        }
                        if (!hit)
                            continue;
                    }
                }
                else
                {
                    if (VmapIncrementalTracker.BoxIsOutsideBrush(b, allCenter, allExtent, tolerance: 0.5f))
                        continue;
                    if (regCount > 1)
                    {
                        bool hit = false;
                        for (int r = 0; r < regCount; r++)
                        {
                            if (!VmapIncrementalTracker.BoxIsOutsideBrush(b, centers[r], extents[r], tolerance: 0.5f))
                            {
                                hit = true;
                                break;
                            }
                        }
                        if (!hit)
                            continue;
                    }
                }
                if (!VmapFaceCulling.IsOpaqueSolid(b) || !options.IsBrushVisible(b))
                    continue;
                selected.Add(b);
            }
        }
        }
        finally
        {
            if (selectedMask.Length > 0)
                System.Buffers.ArrayPool<bool>.Shared.Return(selectedMask);
        }

        var visPatches = new List<VmapPatch>(Math.Min(doc.Patches.Count, 32));
        for (int i = 0; i < doc.Patches.Count; i++)
        {
            VmapPatch p = doc.Patches[i];
            if (!options.IsPatchVisible(p))
                continue;
            if (VmapIncrementalTracker.TryGetPatchBounds(p, out System.Numerics.Vector3 pMin, out System.Numerics.Vector3 pMax)
                && (pMax.X < unionMin.X || pMin.X > unionMax.X
                    || pMax.Y < unionMin.Y || pMin.Y > unionMax.Y
                    || pMax.Z < unionMin.Z || pMin.Z > unionMax.Z))
                continue;
            visPatches.Add(p.Clone());
        }

        var visMeshes = new List<VmapMesh>(Math.Min(doc.Meshes.Count, 16));
        for (int i = 0; i < doc.Meshes.Count; i++)
        {
            VmapMesh m = doc.Meshes[i];
            if (options.IsMeshVisible(m))
                visMeshes.Add(m.Clone());
        }

        return BuildSnapshot(selected, visPatches, visMeshes, doc.BlendMaps);
    }

    /// <summary>
    /// Time-sliced main-thread equivalent of <see cref="CaptureForCells"/> for huge maps (8,192+ brushes):
    /// advances through Pass 1 (candidate brushes) and Pass 2 (occluder neighbors) in bounded brush slices
    /// (~1-2 ms/frame) so brush creation/editing on 75,000-brush maps never hitches launching a dirty-cell worker.
    /// Callers must discard this capture if the document mutates before <see cref="IsCompleted"/> is true.
    /// </summary>
    public sealed class IncrementalCellCapture
    {
        private const float CandidatePad = 1f;
        private const float LargeBrushSpanSq = 1536f * 1536f;

        private readonly VmapDocument _doc;
        private readonly VmapSurfaceOptions _options;
        private readonly IReadOnlySet<(int X, int Y, int Z)> _targetCells;
        private readonly float _cellSize;
        private readonly System.Numerics.Vector3 _padVec = new(CandidatePad);
        private readonly System.Numerics.Vector3 _unionMin;
        private readonly System.Numerics.Vector3 _unionMax;
        private readonly System.Numerics.Vector3 _unionCenter;
        private readonly System.Numerics.Vector3 _unionExtent;
        private readonly (System.Numerics.Vector3 Center, System.Numerics.Vector3 Extent)[]? _cellBoxes;
        private readonly List<VmapBrush> _selected = new(256);
        private readonly Func<int>? _revisionProvider;
        private bool[] _selectedMask;
        private readonly List<VmapDirtyRegion>? _occlRegions;
        private int _initialBrushCount;
        private int _initialPatchCount;
        private int _initialMeshCount;
        private int _initialBlendCount;
        private int _initialRevision;

        private int _phase; // 0 = pass 1, 1 = pass 2, 2 = build snapshot, 3 = done
        private int _cursor;
        private int _selectedFaceCount;
        private int _selectedExtraCount;
        private BrushSnap[]? _snapBrushes;
        private FaceSnap[]? _snapFaces;
        private VmapFaceLayer[]? _snapExtras;
        private int _snapFaceIdx;
        private int _snapExtraIdx;

        private void AddSelectedBrush(VmapBrush b)
        {
            _selected.Add(b);
            int fc = b.Faces.Count;
            _selectedFaceCount += fc;
            for (int f = 0; f < fc; f++)
            {
                int lc = b.Faces[f].Layers.Count;
                if (lc > 1)
                    _selectedExtraCount += lc - 1;
            }
        }

        private VmapDirtyRegion[]? _expanded;
        private System.Numerics.Vector3[]? _centers;
        private System.Numerics.Vector3[]? _extents;
        private System.Numerics.Vector3 _allMin;
        private System.Numerics.Vector3 _allMax;
        private System.Numerics.Vector3 _allCenter;
        private System.Numerics.Vector3 _allExtent;
        private List<VmapPatch>? _visPatches;
        private int _patchCursor;
        private List<VmapMesh>? _visMeshes;
        private int _meshCursor;
        private VmapBlendMap[]? _blendMaps;
        private int _blendCursor;

        private VmapSurfaceSnapshot? _result;

        public IncrementalCellCapture(
            VmapDocument doc,
            VmapSurfaceOptions options,
            IReadOnlySet<(int X, int Y, int Z)> targetCells,
            float cellSize,
            Func<int>? revisionProvider = null)
        {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(targetCells);
            _doc = doc;
            _options = options;
            _targetCells = targetCells;
            _cellSize = cellSize;
            _revisionProvider = revisionProvider;
            _initialBrushCount = doc.Brushes.Count;
            _initialPatchCount = doc.Patches.Count;
            _initialMeshCount = doc.Meshes.Count;
            _initialBlendCount = doc.BlendMaps.Count;
            _initialRevision = revisionProvider?.Invoke() ?? 0;
            _selectedMask = _initialBrushCount > 0 ? new bool[_initialBrushCount] : Array.Empty<bool>();
            _occlRegions = options.CullOccludedFaces ? new List<VmapDirtyRegion>(8) : null;

            if (targetCells.Count == 0 || cellSize <= 0f || !float.IsFinite(cellSize))
            {
                _result = BuildSnapshot(new List<VmapBrush>(0), new List<VmapPatch>(0), new List<VmapMesh>(0), doc.BlendMaps);
                _phase = 4;
                return;
            }

            int minCx = int.MaxValue, minCy = int.MaxValue, minCz = int.MaxValue;
            int maxCx = int.MinValue, maxCy = int.MinValue, maxCz = int.MinValue;
            foreach ((int cx, int cy, int cz) in targetCells)
            {
                if (cx < minCx) minCx = cx;
                if (cy < minCy) minCy = cy;
                if (cz < minCz) minCz = cz;
                if (cx > maxCx) maxCx = cx;
                if (cy > maxCy) maxCy = cy;
                if (cz > maxCz) maxCz = cz;
            }

            _unionMin = new System.Numerics.Vector3(minCx * cellSize, minCy * cellSize, minCz * cellSize) - _padVec;
            _unionMax = new System.Numerics.Vector3((maxCx + 1) * cellSize, (maxCy + 1) * cellSize, (maxCz + 1) * cellSize) + _padVec;
            _unionCenter = (_unionMin + _unionMax) * 0.5f;
            _unionExtent = (_unionMax - _unionMin) * 0.5f;

            if (targetCells.Count > 1 && targetCells.Count <= 32)
            {
                _cellBoxes = new (System.Numerics.Vector3 Center, System.Numerics.Vector3 Extent)[targetCells.Count];
                float half = cellSize * 0.5f + CandidatePad;
                var ext = new System.Numerics.Vector3(half);
                int idx = 0;
                foreach ((int cx, int cy, int cz) in targetCells)
                {
                    var c = new System.Numerics.Vector3((cx + 0.5f) * cellSize, (cy + 0.5f) * cellSize, (cz + 0.5f) * cellSize);
                    _cellBoxes[idx++] = (c, ext);
                }
            }
        }

        private bool HasDocumentMutated()
            => _doc.Brushes.Count != _initialBrushCount
               || _doc.Patches.Count != _initialPatchCount
               || _doc.Meshes.Count != _initialMeshCount
               || _doc.BlendMaps.Count != _initialBlendCount
               || (_revisionProvider is not null && _revisionProvider() != _initialRevision);

        private void ResetState()
        {
            _initialBrushCount = _doc.Brushes.Count;
            _initialPatchCount = _doc.Patches.Count;
            _initialMeshCount = _doc.Meshes.Count;
            _initialBlendCount = _doc.BlendMaps.Count;
            _initialRevision = _revisionProvider?.Invoke() ?? 0;
            _selectedMask = _initialBrushCount > 0 ? new bool[_initialBrushCount] : Array.Empty<bool>();
            _occlRegions?.Clear();
            _selected.Clear();
            _phase = 0;
            _cursor = 0;
            _selectedFaceCount = 0;
            _selectedExtraCount = 0;
            _snapBrushes = null;
            _snapFaces = null;
            _snapExtras = null;
            _snapFaceIdx = 0;
            _snapExtraIdx = 0;
            _expanded = null;
            _centers = null;
            _extents = null;
            _visPatches = null;
            _patchCursor = 0;
            _visMeshes = null;
            _meshCursor = 0;
            _blendMaps = null;
            _blendCursor = 0;
        }

        public bool IsCompleted => _result is not null;
        public VmapSurfaceSnapshot? Result => _result;

        public bool Step(int brushBudget = 8192, double maxMillis = 1.5)
        {
            if (_result is not null)
                return true;

            if (HasDocumentMutated())
            {
                ResetState();
                return false;
            }

            long startTicks = maxMillis > 0.0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            long budgetTicks = maxMillis > 0.0
                ? (long)(maxMillis * System.Diagnostics.Stopwatch.Frequency / 1000.0)
                : long.MaxValue;
            int remaining = Math.Max(16, brushBudget);
            if (_phase == 0)
            {
                int end = Math.Min(_initialBrushCount, _cursor + remaining);
                int processed = 0;
                int actualEnd = _cursor;
                for (int i = _cursor; i < end; i++)
                {
                    if ((processed & 255) == 0 && processed >= 256
                        && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                        break;
                    actualEnd = i + 1;
                    processed++;
                    VmapBrush b = _doc.Brushes[i];
                    if (!_options.IsBrushVisible(b))
                        continue;

                    VmapBrush.BoundsCacheEntry? cb = Volatile.Read(ref b.CachedBounds);
                    bool hasFreshBounds = false;
                    if (cb is not null && cb.PlaneHash == b.ComputePlaneHash())
                    {
                        if (!cb.Ok)
                            continue;
                        hasFreshBounds = true;
                        if (cb.Maxs.X < _unionMin.X || cb.Mins.X > _unionMax.X
                            || cb.Maxs.Y < _unionMin.Y || cb.Mins.Y > _unionMax.Y
                            || cb.Maxs.Z < _unionMin.Z || cb.Mins.Z > _unionMax.Z)
                            continue;
                    }
                    else if (VmapIncrementalTracker.BoxIsOutsideBrush(b, _unionCenter, _unionExtent, tolerance: 0.5f))
                    {
                        continue;
                    }

                    if (_targetCells.Count > 1)
                    {
                        if (hasFreshBounds)
                        {
                            (int bx0, int by0, int bz0) = VmapGeometryBuilder.CellKey(cb!.Mins - _padVec, _cellSize);
                            (int bx1, int by1, int bz1) = VmapGeometryBuilder.CellKey(cb.Maxs + _padVec, _cellSize);
                            long span = (long)(bx1 - bx0 + 1) * (by1 - by0 + 1) * (bz1 - bz0 + 1);
                            if (span <= 64)
                            {
                                bool hitsAny = false;
                                for (int cx = bx0; cx <= bx1 && !hitsAny; cx++)
                                for (int cy = by0; cy <= by1 && !hitsAny; cy++)
                                for (int cz = bz0; cz <= bz1; cz++)
                                {
                                    if (_targetCells.Contains((cx, cy, cz)))
                                    {
                                        hitsAny = true;
                                        break;
                                    }
                                }
                                if (!hitsAny)
                                    continue;
                            }
                        }
                        else if (_cellBoxes is not null)
                        {
                            bool hitsAny = false;
                            for (int c = 0; c < _cellBoxes.Length; c++)
                            {
                                if (!VmapIncrementalTracker.BoxIsOutsideBrush(b, _cellBoxes[c].Center, _cellBoxes[c].Extent, tolerance: 0.5f))
                                {
                                    hitsAny = true;
                                    break;
                                }
                            }
                            if (!hitsAny)
                                continue;
                        }
                    }

                    AddSelectedBrush(b);
                    _selectedMask[i] = true;
                    if (_occlRegions is not null)
                    {
                        System.Numerics.Vector3 bMin, bMax;
                        bool hasBounds;
                        if (hasFreshBounds)
                        {
                            bMin = cb!.Mins;
                            bMax = cb.Maxs;
                            hasBounds = true;
                        }
                        else
                        {
                            hasBounds = VmapWinding.TryGetBounds(b, out bMin, out bMax);
                        }

                        if (hasBounds)
                        {
                            if ((bMax - bMin).LengthSquared() > LargeBrushSpanSq)
                            {
                                System.Numerics.Vector3[][] windings = VmapWinding.GetOrBuildBrushWindings(b, out _, out _, out _);
                                if (VmapGeometryBuilder.TryGetTargetFacesBounds(
                                    b, windings, _options.IncludeSky, _targetCells, _cellSize, out System.Numerics.Vector3 fMin, out System.Numerics.Vector3 fMax))
                                {
                                    VmapGeometryBuilder.MergeOccluderRegion(_occlRegions, new VmapDirtyRegion(fMin, fMax));
                                }
                            }
                            else
                            {
                                VmapGeometryBuilder.MergeOccluderRegion(_occlRegions, new VmapDirtyRegion(bMin, bMax));
                            }
                        }
                    }
                }

                remaining -= (actualEnd - _cursor);
                _cursor = actualEnd;
                if (_cursor < _initialBrushCount)
                    return false;

                if (_occlRegions is { Count: > 0 } && _selected.Count > 0)
                {
                    const float occlPad = 2f;
                    _expanded = new VmapDirtyRegion[_occlRegions.Count];
                    _centers = new System.Numerics.Vector3[_occlRegions.Count];
                    _extents = new System.Numerics.Vector3[_occlRegions.Count];
                    _allMin = new System.Numerics.Vector3(float.MaxValue);
                    _allMax = new System.Numerics.Vector3(float.MinValue);
                    for (int r = 0; r < _occlRegions.Count; r++)
                    {
                        VmapDirtyRegion er = _occlRegions[r].Expanded(occlPad);
                        _expanded[r] = er;
                        _centers[r] = (er.Min + er.Max) * 0.5f;
                        _extents[r] = (er.Max - er.Min) * 0.5f;
                        _allMin = System.Numerics.Vector3.Min(_allMin, er.Min);
                        _allMax = System.Numerics.Vector3.Max(_allMax, er.Max);
                    }
                    _allCenter = (_allMin + _allMax) * 0.5f;
                    _allExtent = (_allMax - _allMin) * 0.5f;
                    _phase = 1;
                    _cursor = 0;
                    if (remaining <= 0 || System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                        return false;
                }
                else
                {
                    BeginBuildSnapshot();
                    return _result is not null;
                }
            }

            if (_phase == 1)
            {
                int end = Math.Min(_initialBrushCount, _cursor + remaining);
                VmapDirtyRegion[] expanded = _expanded!;
                System.Numerics.Vector3[] centers = _centers!;
                System.Numerics.Vector3[] extents = _extents!;
                int regCount = expanded.Length;
                int processed = 0;
                int actualEnd = _cursor;
                for (int i = _cursor; i < end; i++)
                {
                    if ((processed & 255) == 0 && processed >= 256
                        && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                        break;
                    actualEnd = i + 1;
                    processed++;
                    if (_selectedMask[i]) continue;
                    VmapBrush b = _doc.Brushes[i];
                    if (b.IsToolBrush)
                        continue;
                    VmapBrush.BoundsCacheEntry? cb = Volatile.Read(ref b.CachedBounds);
                    if (cb is not null && cb.PlaneHash == b.ComputePlaneHash())
                    {
                        if (!cb.Ok)
                            continue;
                        if (cb.Maxs.X < _allMin.X || cb.Mins.X > _allMax.X
                            || cb.Maxs.Y < _allMin.Y || cb.Mins.Y > _allMax.Y
                            || cb.Maxs.Z < _allMin.Z || cb.Mins.Z > _allMax.Z)
                            continue;
                        if (regCount > 1)
                        {
                            bool hit = false;
                            for (int r = 0; r < regCount; r++)
                            {
                                if (expanded[r].Overlaps(cb.Mins, cb.Maxs))
                                {
                                    hit = true;
                                    break;
                                }
                            }
                            if (!hit)
                                continue;
                        }
                    }
                    else
                    {
                        if (VmapIncrementalTracker.BoxIsOutsideBrush(b, _allCenter, _allExtent, tolerance: 0.5f))
                            continue;
                        if (regCount > 1)
                        {
                            bool hit = false;
                            for (int r = 0; r < regCount; r++)
                            {
                                if (!VmapIncrementalTracker.BoxIsOutsideBrush(b, centers[r], extents[r], tolerance: 0.5f))
                                {
                                    hit = true;
                                    break;
                                }
                            }
                            if (!hit)
                                continue;
                        }
                    }
                    if (!VmapFaceCulling.IsOpaqueSolid(b) || !_options.IsBrushVisible(b))
                        continue;
                    AddSelectedBrush(b);
                }

                remaining -= (actualEnd - _cursor);
                _cursor = actualEnd;
                if (_cursor < _initialBrushCount)
                    return false;

                BeginBuildSnapshot();
                if (_result is not null || remaining <= 0 || System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                    return _result is not null;
            }

            if (_phase == 2)
            {
                int count = _selected.Count;
                int end = Math.Min(count, _cursor + remaining);
                BrushSnap[] brushes = _snapBrushes!;
                FaceSnap[] faces = _snapFaces!;
                VmapFaceLayer[] extraLayers = _snapExtras!;
                int fi = _snapFaceIdx;
                int ei = _snapExtraIdx;
                int actualEnd = _cursor;
                int processed = 0;
                for (int i = _cursor; i < end; i++)
                {
                    if ((processed & 127) == 0 && processed >= 128
                        && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                        break;
                    actualEnd = i + 1;
                    processed++;
                    VmapBrush b = _selected[i];
                    int fc = b.Faces.Count;
                    if (fi + fc > faces.Length)
                    {
                        _result = CaptureForCells(_doc, _options, _targetCells, _cellSize);
                        _phase = 4;
                        return true;
                    }
                    brushes[i] = new BrushSnap(
                        b.Id, b.ContentFlags, b.SubmodelIndex, b.IsDetail, b.IsToolBrush, b.GroupId,
                        Volatile.Read(ref b.CachedBounds), fi, fc);
                    for (int f = 0; f < fc; f++)
                    {
                        VmapFace face = b.Faces[f];
                        VmapFaceLayer baseLayer = face.Base;
                        int lc = face.Layers.Count;
                        int extraCount = lc > 1 ? lc - 1 : 0;
                        if (ei + extraCount > extraLayers.Length)
                        {
                            _result = CaptureForCells(_doc, _options, _targetCells, _cellSize);
                            _phase = 4;
                            return true;
                        }
                        int extraStart = ei;
                        for (int l = 1; l < lc; l++)
                            extraLayers[ei++] = face.Layers[l].Clone();
                        faces[fi++] = new FaceSnap(
                            face.Plane, baseLayer.Material, baseLayer.Projection, baseLayer.Blend, baseLayer.WeightChannel,
                            face.SurfaceFlags, face.ContentFlags, face.BlendMapId, extraStart, extraCount);
                    }
                }
                _snapFaceIdx = fi;
                _snapExtraIdx = ei;
                remaining -= (actualEnd - _cursor);
                _cursor = actualEnd;
                if (_cursor < count)
                    return false;

                if (fi != faces.Length || ei != extraLayers.Length)
                {
                    _result = CaptureForCells(_doc, _options, _targetCells, _cellSize);
                    _phase = 4;
                    return true;
                }

                BeginPatchAndBlendPhase();
                if (_result is not null || remaining <= 0)
                    return _result is not null;
            }

            if (_phase == 3)
            {
                int patchCount = _doc.Patches.Count;
                if (_patchCursor < patchCount)
                {
                    int end = Math.Min(patchCount, _patchCursor + remaining);
                    var visPatches = _visPatches!;
                    int actualEnd = _patchCursor;
                    int processed = 0;
                    for (int i = _patchCursor; i < end; i++)
                    {
                        if (processed > 0 && (processed & 31) == 0
                            && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                            break;
                        actualEnd = i + 1;
                        processed++;
                        VmapPatch p = _doc.Patches[i];
                        if (!_options.IsPatchVisible(p))
                            continue;
                        if (VmapIncrementalTracker.TryGetPatchBounds(p, out System.Numerics.Vector3 pMin, out System.Numerics.Vector3 pMax)
                            && (pMax.X < _unionMin.X || pMin.X > _unionMax.X
                                || pMax.Y < _unionMin.Y || pMin.Y > _unionMax.Y
                                || pMax.Z < _unionMin.Z || pMin.Z > _unionMax.Z))
                            continue;
                        visPatches.Add(p.Clone());
                    }
                    remaining -= (actualEnd - _patchCursor);
                    _patchCursor = actualEnd;
                    if (_patchCursor < patchCount || remaining <= 0
                        || (budgetTicks < long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks))
                        return false;
                }

                int meshCount = _doc.Meshes.Count;
                if (_meshCursor < meshCount)
                {
                    int end = Math.Min(meshCount, _meshCursor + remaining);
                    var visMeshes = _visMeshes!;
                    int actualEnd = _meshCursor;
                    int processed = 0;
                    for (int i = _meshCursor; i < end; i++)
                    {
                        if (processed > 0 && (processed & 15) == 0
                            && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                            break;
                        actualEnd = i + 1;
                        processed++;
                        VmapMesh m = _doc.Meshes[i];
                        if (_options.IsMeshVisible(m))
                            visMeshes.Add(m.Clone());
                    }
                    remaining -= (actualEnd - _meshCursor);
                    _meshCursor = actualEnd;
                    if (_meshCursor < meshCount || remaining <= 0
                        || (budgetTicks < long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks))
                        return false;
                }

                int blendCount = _doc.BlendMaps.Count;
                if (blendCount == 0)
                {
                    _blendMaps = Array.Empty<VmapBlendMap>();
                    _blendCursor = 0;
                }
                else
                {
                    if (_blendMaps is null || _blendMaps.Length != blendCount)
                    {
                        _blendMaps = new VmapBlendMap[blendCount];
                        _blendCursor = 0;
                    }
                    if (_blendCursor < blendCount)
                    {
                        int blendBudget = Math.Max(1, remaining / 16);
                        int end = Math.Min(blendCount, _blendCursor + blendBudget);
                        int actualEnd = _blendCursor;
                        for (int i = _blendCursor; i < end; i++)
                        {
                            if (i > _blendCursor && budgetTicks < long.MaxValue
                                && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                                break;
                            _blendMaps[i] = _doc.BlendMaps[i].Clone();
                            actualEnd = i + 1;
                        }
                        _blendCursor = actualEnd;
                        if (_blendCursor < blendCount)
                            return false;
                    }
                }

                _result = new VmapSurfaceSnapshot(
                    _snapBrushes!, _snapFaces!, _snapExtras!,
                    _visPatches!.ToArray(),
                    _visMeshes!.ToArray(),
                    _blendMaps ?? Array.Empty<VmapBlendMap>());
                _phase = 4;
                return true;
            }

            return true;
        }

        private void BeginBuildSnapshot()
        {
            int count = _selected.Count;
            if (count == 0)
            {
                _snapBrushes = Array.Empty<BrushSnap>();
                _snapFaces = Array.Empty<FaceSnap>();
                _snapExtras = Array.Empty<VmapFaceLayer>();
                BeginPatchAndBlendPhase();
                return;
            }
            _snapBrushes = new BrushSnap[count];
            _snapFaces = _selectedFaceCount > 0 ? new FaceSnap[_selectedFaceCount] : Array.Empty<FaceSnap>();
            _snapExtras = _selectedExtraCount > 0 ? new VmapFaceLayer[_selectedExtraCount] : Array.Empty<VmapFaceLayer>();
            _snapFaceIdx = 0;
            _snapExtraIdx = 0;
            _cursor = 0;
            _phase = 2;
        }

        private void BeginPatchAndBlendPhase()
        {
            if (_doc.Patches.Count == 0 && _doc.Meshes.Count == 0 && _doc.BlendMaps.Count == 0)
            {
                _result = new VmapSurfaceSnapshot(
                    _snapBrushes!, _snapFaces!, _snapExtras!,
                    Array.Empty<VmapPatch>(), Array.Empty<VmapMesh>(), Array.Empty<VmapBlendMap>());
                _phase = 4;
                return;
            }
            _visPatches = new List<VmapPatch>(Math.Min(_doc.Patches.Count, 32));
            _patchCursor = 0;
            _visMeshes = new List<VmapMesh>(Math.Min(_doc.Meshes.Count, 16));
            _meshCursor = 0;
            _blendMaps = _doc.BlendMaps.Count > 0 ? new VmapBlendMap[_doc.BlendMaps.Count] : Array.Empty<VmapBlendMap>();
            _blendCursor = 0;
            _phase = 3;
        }
    }

    /// <summary>
    /// Time-sliced main-thread equivalent of <see cref="Capture"/> for huge maps (8,192+ brushes):
    /// steps brush visibility filtering, flat face/layer copying, and patch/mesh/blend cloning within a bounded
    /// per-frame budget (~1.5 ms) so full background editor world rebuilds never stall the main thread for
    /// 250–800 ms on 75,000-brush maps like Catharsis.
    /// </summary>
    public sealed class IncrementalFullCapture
    {
        private readonly VmapDocument _doc;
        private readonly VmapSurfaceOptions _options;
        private readonly Func<int>? _revisionProvider;
        private readonly List<VmapBrush> _visible;

        private int _capturedRevision;
        private int _initialBrushCount;
        private int _initialPatchCount;
        private int _initialMeshCount;
        private int _initialBlendCount;
        private int _phase; // 0 = filter brushes, 1 = copy brushes/faces/layers, 2 = patches/meshes/blends, 3 = done
        private int _cursor;
        private int _totalFaces;
        private int _totalExtras;
        private BrushSnap[]? _snapBrushes;
        private FaceSnap[]? _snapFaces;
        private VmapFaceLayer[]? _snapExtras;
        private int _snapFaceIdx;
        private int _snapExtraIdx;
        private List<VmapPatch>? _visPatches;
        private int _patchCursor;
        private List<VmapMesh>? _visMeshes;
        private int _meshCursor;
        private VmapBlendMap[]? _blendMaps;
        private int _blendCursor;
        private VmapSurfaceSnapshot? _result;

        public IncrementalFullCapture(VmapDocument doc, VmapSurfaceOptions options, Func<int>? revisionProvider = null)
        {
            ArgumentNullException.ThrowIfNull(doc);
            ArgumentNullException.ThrowIfNull(options);
            _doc = doc;
            _options = options;
            _revisionProvider = revisionProvider;
            _visible = new List<VmapBrush>(doc.Brushes.Count);
            ResetState();
        }

        private void ResetState()
        {
            _capturedRevision = _revisionProvider?.Invoke() ?? 0;
            _initialBrushCount = _doc.Brushes.Count;
            _initialPatchCount = _doc.Patches.Count;
            _initialMeshCount = _doc.Meshes.Count;
            _initialBlendCount = _doc.BlendMaps.Count;
            _visible.Clear();
            _phase = 0;
            _cursor = 0;
            _totalFaces = 0;
            _totalExtras = 0;
            _snapBrushes = null;
            _snapFaces = null;
            _snapExtras = null;
            _snapFaceIdx = 0;
            _snapExtraIdx = 0;
            _visPatches = null;
            _patchCursor = 0;
            _visMeshes = null;
            _meshCursor = 0;
            _blendMaps = null;
            _blendCursor = 0;
        }

        private bool DocumentMutated()
        {
            if (_revisionProvider is not null && _revisionProvider() != _capturedRevision)
                return true;
            return _doc.Brushes.Count != _initialBrushCount
                || _doc.Patches.Count != _initialPatchCount
                || _doc.Meshes.Count != _initialMeshCount
                || _doc.BlendMaps.Count != _initialBlendCount;
        }

        public bool IsCompleted => _result is not null;
        public VmapSurfaceSnapshot? Result => _result;

        public bool Step(int brushBudget = 8192, double maxMillis = 1.5)
        {
            if (_result is not null)
                return true;

            if (DocumentMutated())
            {
                // Restart incrementally from phase 0 on mutation (count change, shrink, or same-count revision bump)
                // so large documents never stall synchronously or publish stale/null entries.
                ResetState();
            }

            long startTicks = maxMillis > 0.0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            long budgetTicks = maxMillis > 0.0
                ? (long)(maxMillis * System.Diagnostics.Stopwatch.Frequency / 1000.0)
                : long.MaxValue;
            int remaining = Math.Max(16, brushBudget);

            if (_phase == 0)
            {
                int end = Math.Min(_initialBrushCount, _cursor + remaining);
                int processed = 0;
                int actualEnd = _cursor;
                for (int i = _cursor; i < end; i++)
                {
                    if ((processed & 255) == 0 && processed >= 256
                        && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                        break;
                    actualEnd = i + 1;
                    processed++;
                    VmapBrush b = _doc.Brushes[i];
                    if (!_options.IsBrushVisible(b))
                        continue;
                    _visible.Add(b);
                    int fc = b.Faces.Count;
                    _totalFaces += fc;
                    for (int f = 0; f < fc; f++)
                    {
                        int lc = b.Faces[f].Layers.Count;
                        if (lc > 1)
                            _totalExtras += lc - 1;
                    }
                }

                remaining -= (actualEnd - _cursor);
                _cursor = actualEnd;
                if (_cursor < _initialBrushCount)
                    return false;

                int count = _visible.Count;
                if (count == 0)
                {
                    _snapBrushes = Array.Empty<BrushSnap>();
                    _snapFaces = Array.Empty<FaceSnap>();
                    _snapExtras = Array.Empty<VmapFaceLayer>();
                    BeginPatchAndBlendPhase();
                    return _result is not null;
                }
                _snapBrushes = new BrushSnap[count];
                _snapFaces = _totalFaces > 0 ? new FaceSnap[_totalFaces] : Array.Empty<FaceSnap>();
                _snapExtras = _totalExtras > 0 ? new VmapFaceLayer[_totalExtras] : Array.Empty<VmapFaceLayer>();
                _snapFaceIdx = 0;
                _snapExtraIdx = 0;
                _cursor = 0;
                _phase = 1;
                if (remaining <= 0 || System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                    return false;
            }

            if (_phase == 1)
            {
                int count = _visible.Count;
                int end = Math.Min(count, _cursor + remaining);
                BrushSnap[] brushes = _snapBrushes!;
                FaceSnap[] faces = _snapFaces!;
                VmapFaceLayer[] extraLayers = _snapExtras!;
                int fi = _snapFaceIdx;
                int ei = _snapExtraIdx;
                int actualEnd = _cursor;
                int processed = 0;
                for (int i = _cursor; i < end; i++)
                {
                    if ((processed & 127) == 0 && processed >= 128
                        && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                        break;
                    actualEnd = i + 1;
                    processed++;
                    VmapBrush b = _visible[i];
                    int fc = b.Faces.Count;
                    if (fi + fc > faces.Length)
                    {
                        ResetState();
                        return false;
                    }
                    brushes[i] = new BrushSnap(
                        b.Id, b.ContentFlags, b.SubmodelIndex, b.IsDetail, b.IsToolBrush, b.GroupId,
                        Volatile.Read(ref b.CachedBounds), fi, fc);
                    for (int f = 0; f < fc; f++)
                    {
                        VmapFace face = b.Faces[f];
                        VmapFaceLayer baseLayer = face.Base;
                        int lc = face.Layers.Count;
                        int extraCount = lc > 1 ? lc - 1 : 0;
                        if (ei + extraCount > extraLayers.Length)
                        {
                            ResetState();
                            return false;
                        }
                        int extraStart = ei;
                        for (int l = 1; l < lc; l++)
                            extraLayers[ei++] = face.Layers[l].Clone();
                        faces[fi++] = new FaceSnap(
                            face.Plane, baseLayer.Material, baseLayer.Projection, baseLayer.Blend, baseLayer.WeightChannel,
                            face.SurfaceFlags, face.ContentFlags, face.BlendMapId, extraStart, extraCount);
                    }
                }
                _snapFaceIdx = fi;
                _snapExtraIdx = ei;
                remaining -= (actualEnd - _cursor);
                _cursor = actualEnd;
                if (_cursor < count)
                    return false;

                if (fi != faces.Length || ei != extraLayers.Length)
                {
                    ResetState();
                    return false;
                }

                BeginPatchAndBlendPhase();
                if (_result is not null || remaining <= 0 || System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                    return _result is not null;
            }

            if (_phase == 2)
            {
                int patchCount = _doc.Patches.Count;
                if (_patchCursor < patchCount)
                {
                    int end = Math.Min(patchCount, _patchCursor + remaining);
                    var visPatches = _visPatches!;
                    int actualEnd = _patchCursor;
                    int processed = 0;
                    for (int i = _patchCursor; i < end; i++)
                    {
                        if (processed > 0 && (processed & 31) == 0
                            && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                            break;
                        actualEnd = i + 1;
                        processed++;
                        VmapPatch p = _doc.Patches[i];
                        if (_options.IsPatchVisible(p))
                            visPatches.Add(p.Clone());
                    }
                    remaining -= (actualEnd - _patchCursor);
                    _patchCursor = actualEnd;
                    if (_patchCursor < patchCount || remaining <= 0
                        || (budgetTicks < long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks))
                        return false;
                }

                int meshCount = _doc.Meshes.Count;
                if (_meshCursor < meshCount)
                {
                    int end = Math.Min(meshCount, _meshCursor + remaining);
                    var visMeshes = _visMeshes!;
                    int actualEnd = _meshCursor;
                    int processed = 0;
                    for (int i = _meshCursor; i < end; i++)
                    {
                        if (processed > 0 && (processed & 15) == 0
                            && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                            break;
                        actualEnd = i + 1;
                        processed++;
                        VmapMesh m = _doc.Meshes[i];
                        if (_options.IsMeshVisible(m))
                            visMeshes.Add(m.Clone());
                    }
                    remaining -= (actualEnd - _meshCursor);
                    _meshCursor = actualEnd;
                    if (_meshCursor < meshCount || remaining <= 0
                        || (budgetTicks < long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks))
                        return false;
                }

                int blendCount = _doc.BlendMaps.Count;
                if (blendCount == 0)
                {
                    _blendMaps = Array.Empty<VmapBlendMap>();
                    _blendCursor = 0;
                }
                else
                {
                    if (_blendMaps is null || _blendMaps.Length != blendCount)
                    {
                        _blendMaps = new VmapBlendMap[blendCount];
                        _blendCursor = 0;
                    }
                    if (_blendCursor < blendCount)
                    {
                        int blendBudget = Math.Max(1, remaining / 16);
                        int end = Math.Min(blendCount, _blendCursor + blendBudget);
                        int actualEnd = _blendCursor;
                        for (int i = _blendCursor; i < end; i++)
                        {
                            if (i > _blendCursor && budgetTicks < long.MaxValue
                                && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                                break;
                            _blendMaps[i] = _doc.BlendMaps[i].Clone();
                            actualEnd = i + 1;
                        }
                        _blendCursor = actualEnd;
                        if (_blendCursor < blendCount)
                            return false;
                    }
                }

                _result = new VmapSurfaceSnapshot(
                    _snapBrushes!, _snapFaces!, _snapExtras!,
                    _visPatches!.ToArray(),
                    _visMeshes!.ToArray(),
                    _blendMaps ?? Array.Empty<VmapBlendMap>());
                _phase = 3;
                return true;
            }

            return true;
        }

        private void BeginPatchAndBlendPhase()
        {
            if (_doc.Patches.Count == 0 && _doc.Meshes.Count == 0 && _doc.BlendMaps.Count == 0)
            {
                _result = new VmapSurfaceSnapshot(
                    _snapBrushes!, _snapFaces!, _snapExtras!,
                    Array.Empty<VmapPatch>(), Array.Empty<VmapMesh>(), Array.Empty<VmapBlendMap>());
                _phase = 3;
                return;
            }
            _visPatches = new List<VmapPatch>(Math.Min(_doc.Patches.Count, 32));
            _patchCursor = 0;
            _visMeshes = new List<VmapMesh>(Math.Min(_doc.Meshes.Count, 16));
            _meshCursor = 0;
            _blendMaps = _doc.BlendMaps.Count > 0 ? new VmapBlendMap[_doc.BlendMaps.Count] : Array.Empty<VmapBlendMap>();
            _blendCursor = 0;
            _phase = 2;
        }
    }

    private static VmapSurfaceSnapshot BuildSnapshot(
        List<VmapBrush> visible,
        List<VmapPatch> visPatches,
        List<VmapMesh> visMeshes,
        IReadOnlyList<VmapBlendMap> docBlendMaps)
    {
        int totalFaces = 0;
        int totalExtras = 0;
        for (int i = 0; i < visible.Count; i++)
        {
            VmapBrush b = visible[i];
            int fc = b.Faces.Count;
            totalFaces += fc;
            for (int f = 0; f < fc; f++)
            {
                int lc = b.Faces[f].Layers.Count;
                if (lc > 1)
                    totalExtras += lc - 1;
            }
        }

        var brushes = new BrushSnap[visible.Count];
        var faces = new FaceSnap[totalFaces];
        var extraLayers = totalExtras > 0 ? new VmapFaceLayer[totalExtras] : Array.Empty<VmapFaceLayer>();
        int fi = 0;
        int ei = 0;
        for (int i = 0; i < visible.Count; i++)
        {
            VmapBrush b = visible[i];
            int fc = b.Faces.Count;
            brushes[i] = new BrushSnap(
                b.Id, b.ContentFlags, b.SubmodelIndex, b.IsDetail, b.IsToolBrush, b.GroupId,
                Volatile.Read(ref b.CachedBounds), fi, fc);
            for (int f = 0; f < fc; f++)
            {
                VmapFace face = b.Faces[f];
                VmapFaceLayer baseLayer = face.Base;
                int lc = face.Layers.Count;
                int extraCount = lc > 1 ? lc - 1 : 0;
                int extraStart = ei;
                for (int l = 1; l < lc; l++)
                    extraLayers[ei++] = face.Layers[l].Clone();
                faces[fi++] = new FaceSnap(
                    face.Plane, baseLayer.Material, baseLayer.Projection, baseLayer.Blend, baseLayer.WeightChannel,
                    face.SurfaceFlags, face.ContentFlags, face.BlendMapId, extraStart, extraCount);
            }
        }

        VmapBlendMap[] blendMaps;
        if (docBlendMaps.Count > 0)
        {
            blendMaps = new VmapBlendMap[docBlendMaps.Count];
            for (int i = 0; i < docBlendMaps.Count; i++)
                blendMaps[i] = docBlendMaps[i].Clone();
        }
        else
        {
            blendMaps = Array.Empty<VmapBlendMap>();
        }

        return new VmapSurfaceSnapshot(brushes, faces, extraLayers, visPatches.ToArray(), visMeshes.ToArray(), blendMaps);
    }

    /// <summary>Reconstruct a private <see cref="VmapDocument"/> on a worker thread.</summary>
    public VmapDocument Hydrate(CancellationToken cancellationToken = default)
    {
        var copy = new VmapDocument();
        copy.Brushes.Capacity = _brushes.Length;
        for (int i = 0; i < _brushes.Length; i++)
        {
            if ((i & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            BrushSnap b = _brushes[i];
            var bc = new VmapBrush
            {
                Id = b.Id,
                IsDetail = b.IsDetail,
                ContentFlags = b.ContentFlags,
                SubmodelIndex = b.SubmodelIndex,
                IsToolBrush = b.IsToolBrush,
                GroupId = b.GroupId,
                CachedBounds = b.CachedBounds,
            };
            bc.Faces.Capacity = b.FaceCount;
            int end = b.FaceStart + b.FaceCount;
            for (int f = b.FaceStart; f < end; f++)
            {
                FaceSnap fs = _faces[f];
                var face = new VmapFace
                {
                    Plane = fs.Plane,
                    SurfaceFlags = fs.SurfaceFlags,
                    ContentFlags = fs.ContentFlags,
                    BlendMapId = fs.BlendMapId,
                };
                VmapFaceLayer baseLayer = face.Layers[0];
                baseLayer.Material = fs.Material;
                baseLayer.Projection = fs.Projection;
                baseLayer.Blend = fs.Blend;
                baseLayer.WeightChannel = fs.WeightChannel;
                for (int e = 0; e < fs.ExtraCount; e++)
                    face.Layers.Add(_extraLayers[fs.ExtraStart + e]);
                bc.Faces.Add(face);
            }
            copy.Brushes.Add(bc);
        }

        copy.Patches.AddRange(_patches);
        copy.Meshes.AddRange(_meshes);
        copy.BlendMaps.AddRange(_blendMaps);
        return copy;
    }
}
