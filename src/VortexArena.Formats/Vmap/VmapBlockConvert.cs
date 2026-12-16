using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Dominant spatial orientation of an extracted <see cref="BlockSemanticRegion"/> (backlog K7), consumed by
/// Phase 4's procedural decorator (<c>MapInterpreter</c>).
/// </summary>
public enum BlockSemanticOrientation : byte
{
    /// <summary>Single isolated cell (e.g. a wall lamp or lone pillar cell).</summary>
    Point = 0,

    /// <summary>Flat horizontal slab (floor, ceiling, roof, walkway, water surface).</summary>
    Horizontal = 1,

    /// <summary>Vertical wall/window/frame slab thin along X (face normal along +/-X).</summary>
    VerticalX = 2,

    /// <summary>Vertical wall/window/frame slab thin along Y (face normal along +/-Y).</summary>
    VerticalY = 3,

    /// <summary>Vertical column taller than it is wide (pillar / post).</summary>
    Column = 4,

    /// <summary>General 3D volumetric block cluster.</summary>
    Volume = 5,
}

/// <summary>
/// One contiguous semantic region exported from <see cref="VmapBlockLayer"/> for Phase 4's procedural
/// decorator (backlog K7): carries the author's <see cref="BlockMeaning"/> (Wall, Floor, Roof, Window, Lamp,
/// Frame, etc.), exact Quake-space world bounds, orientation, and cell count.
/// </summary>
public sealed record BlockSemanticRegion(
    BlockMeaning Meaning,
    string MaterialId,
    Vector3 WorldMin,
    Vector3 WorldMax,
    BlockCoord GridMin,
    BlockCoord GridMax,
    BlockSemanticOrientation Orientation,
    Vector3 FacingNormal,
    byte DominantRotation,
    int CellCount,
    IReadOnlyList<BlockShape> Shapes)
{
    /// <summary>World-space centre of this semantic region.</summary>
    public Vector3 Center => (WorldMin + WorldMax) * 0.5f;

    /// <summary>World-space extents of this semantic region in Quake units.</summary>
    public Vector3 Size => WorldMax - WorldMin;
}

/// <summary>
/// K7 utilities: 3D greedy conversion of blocks into minimal valid convex <see cref="VmapBrush"/>es, plus
/// semantic region extraction for Phase 4's procedural decorator (<c>MapInterpreter</c>).
/// </summary>
public static class VmapBlockConvert
{
    private const int Q3ContentsSolid = 0x00000001;
    private const int Q3ContentsWater = 0x00000020;
    private const int Q3ContentsTranslucent = 0x20000000;

    /// <summary>
    /// Convert the selected (or all) blocks in <paramref name="layer"/> into minimal closed-convex
    /// <see cref="VmapBrush"/>es without mutating <paramref name="layer"/>.
    /// Full <see cref="BlockShape.Block"/> cells of matching material are 3D greedy-merged across the entire
    /// selection (even across chunk boundaries) into minimal axis-aligned box brushes; non-full shapes
    /// (<see cref="BlockShape.Slab"/>, <see cref="BlockShape.Ramp"/>, <see cref="BlockShape.Stairs"/>,
    /// <see cref="BlockShape.Pillar"/>, <see cref="BlockShape.Arch"/>) become exact convex brushes.
    /// </summary>
    public static List<VmapBrush> BuildBrushes(
        VmapBlockLayer layer,
        Func<int> allocateBrushId,
        IReadOnlyCollection<BlockCoord>? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(allocateBrushId);

        List<(BlockCoord Coord, BlockCell Cell)> targets = CollectTargetCells(layer, selection);
        return BuildBrushesFromCells(layer, targets, allocateBrushId);
    }

    internal static List<(BlockCoord Coord, BlockCell Cell)> CollectTargetCells(
        VmapBlockLayer layer,
        IReadOnlyCollection<BlockCoord>? selection)
    {
        var targets = new List<(BlockCoord Coord, BlockCell Cell)>();
        if (layer.TotalBlockCount == 0)
            return targets;

        if (selection is not null)
        {
            var seen = new HashSet<BlockCoord>();
            foreach (BlockCoord coord in selection)
            {
                if (!seen.Add(coord))
                    continue;
                BlockCell cell = layer.GetCell(coord);
                if (!cell.IsEmpty)
                    targets.Add((coord, cell));
            }
            targets.Sort(static (a, b) => a.Coord.CompareTo(b.Coord));
            return targets;
        }

        var sortedChunks = new List<VmapBlockChunk>(layer.Chunks.Values);
        sortedChunks.Sort(static (a, b) => a.Coord.CompareTo(b.Coord));
        foreach (VmapBlockChunk chunk in sortedChunks)
        {
            BlockCoord baseCoord = chunk.Coord.MinBlock;
            ReadOnlySpan<BlockCell> cells = chunk.Cells;
            for (int i = 0; i < cells.Length; i++)
            {
                BlockCell cell = cells[i];
                if (cell.IsEmpty)
                    continue;
                VmapBlockChunk.FromLinearIndex(i, out int lx, out int ly, out int lz);
                targets.Add((new BlockCoord(baseCoord.X + lx, baseCoord.Y + ly, baseCoord.Z + lz), cell));
            }
        }

        targets.Sort(static (a, b) => a.Coord.CompareTo(b.Coord));
        return targets;
    }

    internal static List<VmapBrush> BuildBrushesFromCells(
        VmapBlockLayer layer,
        IReadOnlyList<(BlockCoord Coord, BlockCell Cell)> targets,
        Func<int> allocateBrushId)
    {
        var result = new List<VmapBrush>();
        if (targets.Count == 0)
            return result;

        int blockSize = layer.BlockSize;

        // Separate full blocks (for global 3D greedy box merging) from architectural shapes.
        var fullMap = new Dictionary<BlockCoord, ushort>();
        var fullCoords = new List<BlockCoord>();
        var shapeCells = new List<(BlockCoord Coord, BlockCell Cell)>();

        for (int i = 0; i < targets.Count; i++)
        {
            (BlockCoord coord, BlockCell cell) = targets[i];
            if (cell.IsFullBlock)
            {
                fullMap[coord] = cell.MaterialIndex;
                fullCoords.Add(coord);
            }
            else
            {
                shapeCells.Add((coord, cell));
            }
        }

        // ---- 1. 3D greedy box merging of full blocks with matching material ----
        if (fullCoords.Count > 0)
        {
            fullCoords.Sort();
            var consumed = new HashSet<BlockCoord>(fullCoords.Count);

            for (int i = 0; i < fullCoords.Count; i++)
            {
                BlockCoord start = fullCoords[i];
                if (!consumed.Add(start))
                    continue;

                ushort mat = fullMap[start];

                // Expand along +X
                int wx = 1;
                while (IsAvailableFull(fullMap, consumed, new BlockCoord(start.X + wx, start.Y, start.Z), mat))
                    wx++;

                // Expand along +Y
                int wy = 1;
                while (true)
                {
                    bool rowOk = true;
                    for (int dx = 0; dx < wx; dx++)
                    {
                        if (!IsAvailableFull(fullMap, consumed, new BlockCoord(start.X + dx, start.Y + wy, start.Z), mat))
                        {
                            rowOk = false;
                            break;
                        }
                    }
                    if (!rowOk)
                        break;
                    wy++;
                }

                // Expand along +Z
                int wz = 1;
                while (true)
                {
                    bool sliceOk = true;
                    for (int dy = 0; dy < wy && sliceOk; dy++)
                    for (int dx = 0; dx < wx; dx++)
                    {
                        if (!IsAvailableFull(fullMap, consumed, new BlockCoord(start.X + dx, start.Y + dy, start.Z + wz), mat))
                        {
                            sliceOk = false;
                            break;
                        }
                    }
                    if (!sliceOk)
                        break;
                    wz++;
                }

                // Mark merged box consumed
                for (int dz = 0; dz < wz; dz++)
                for (int dy = 0; dy < wy; dy++)
                for (int dx = 0; dx < wx; dx++)
                    consumed.Add(new BlockCoord(start.X + dx, start.Y + dy, start.Z + dz));

                string rawMat = layer.GetMaterialName(mat);
                BlockMaterialDef matDef = BlockMaterialCatalog.Resolve(rawMat);
                string texture = BlockMaterialCatalog.ResolveTexture(rawMat);
                int q3Contents = ResolveQ3Contents(matDef);

                var mins = new Vector3(start.X * (float)blockSize, start.Y * (float)blockSize, start.Z * (float)blockSize);
                var maxs = new Vector3(
                    (start.X + wx) * (float)blockSize,
                    (start.Y + wy) * (float)blockSize,
                    (start.Z + wz) * (float)blockSize);

                VmapBrush boxBrush = MakeBoxBrush(allocateBrushId(), mins, maxs, texture, q3Contents);
                if (VmapWinding.IsClosedConvex(boxBrush))
                    result.Add(boxBrush);
            }
        }

        // ---- 2. Exact convex brushes for Slab, Ramp, Stairs, Pillar, Arch ----
        if (shapeCells.Count > 0)
        {
            var solids = new List<BlockConvexSolid>(6);
            for (int i = 0; i < shapeCells.Count; i++)
            {
                (BlockCoord coord, BlockCell cell) = shapeCells[i];
                solids.Clear();
                VmapBlockShapeGeometry.BuildSolids(coord, cell, blockSize, solids);
                if (solids.Count == 0)
                    continue;

                string rawMat = layer.GetMaterialName(cell.MaterialIndex);
                BlockMaterialDef matDef = BlockMaterialCatalog.Resolve(rawMat);
                string texture = BlockMaterialCatalog.ResolveTexture(rawMat);
                int q3Contents = ResolveQ3Contents(matDef);

                for (int s = 0; s < solids.Count; s++)
                {
                    VmapBrush brush = SolidToVmapBrush(allocateBrushId(), solids[s], texture, q3Contents);
                    if (VmapWinding.IsClosedConvex(brush))
                        result.Add(brush);
                }
            }
        }

        return result;
    }

    private static bool IsAvailableFull(
        Dictionary<BlockCoord, ushort> fullMap,
        HashSet<BlockCoord> consumed,
        BlockCoord coord,
        ushort expectedMat)
        => !consumed.Contains(coord) && fullMap.TryGetValue(coord, out ushort mat) && mat == expectedMat;

    private static int ResolveQ3Contents(BlockMaterialDef def)
    {
        if (def.IsLiquid)
            return Q3ContentsWater | Q3ContentsTranslucent;
        if (def.IsTranslucent)
            return Q3ContentsSolid | Q3ContentsTranslucent;
        return Q3ContentsSolid;
    }

    private static VmapBrush MakeBoxBrush(int id, Vector3 mins, Vector3 maxs, string material, int q3Contents)
    {
        var brush = new VmapBrush { Id = id, ContentFlags = q3Contents };
        void AddFace(Vector3 n, float d) => brush.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = q3Contents,
        });

        AddFace(new Vector3( 1,  0,  0),  maxs.X);
        AddFace(new Vector3(-1,  0,  0), -mins.X);
        AddFace(new Vector3( 0,  1,  0),  maxs.Y);
        AddFace(new Vector3( 0, -1,  0), -mins.Y);
        AddFace(new Vector3( 0,  0,  1),  maxs.Z);
        AddFace(new Vector3( 0,  0, -1), -mins.Z);
        brush.IsToolBrush = brush.ClassifyToolBrush();
        return brush;
    }

    private static VmapBrush SolidToVmapBrush(int id, BlockConvexSolid solid, string material, int q3Contents)
    {
        if (solid.IsBox)
            return MakeBoxBrush(id, solid.Mins, solid.Maxs, material, q3Contents);

        var brush = new VmapBrush { Id = id, ContentFlags = q3Contents };
        for (int i = 0; i < solid.Faces.Length; i++)
        {
            BlockConvexFace f = solid.Faces[i];
            brush.Faces.Add(new VmapFace
            {
                Plane = new VmapPlane(f.Normal, f.Dist),
                Material = material,
                Projection = VmapTexProjection.AxialFor(f.Normal),
                ContentFlags = q3Contents,
            });
        }
        brush.IsToolBrush = brush.ClassifyToolBrush();
        return brush;
    }

    // =============================================================================================
    //  Semantic region export for Phase 4 MapInterpreter (backlog K7)
    // =============================================================================================

    private static readonly BlockCoord[] NeighborOffsets6 =
    {
        new( 1,  0,  0),
        new(-1,  0,  0),
        new( 0,  1,  0),
        new( 0, -1,  0),
        new( 0,  0,  1),
        new( 0,  0, -1),
    };

    /// <summary>
    /// Export 6-connected semantic regions from <paramref name="layer"/> grouped by
    /// <c>(<see cref="BlockMeaning"/>, MaterialId)</c> so Phase 4's <c>MapInterpreter</c> can read
    /// <see cref="BlockMeaning.Window"/>, <see cref="BlockMeaning.Lamp"/>, <see cref="BlockMeaning.Wall"/>,
    /// <see cref="BlockMeaning.Floor"/>, <see cref="BlockMeaning.Roof"/>, <see cref="BlockMeaning.Frame"/>, etc.
    /// directly without geometric guesswork.
    /// </summary>
    public static IReadOnlyList<BlockSemanticRegion> ExtractBlockSemanticRegions(VmapBlockLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (layer.TotalBlockCount == 0 || layer.Chunks.Count == 0)
            return Array.Empty<BlockSemanticRegion>();

        int blockSize = layer.BlockSize;

        // Collect all occupied cells with their resolved semantic meaning.
        var cellMap = new Dictionary<BlockCoord, (BlockCell Cell, BlockMeaning Meaning, string MaterialId)>(layer.TotalBlockCount);
        var coords = new List<BlockCoord>(layer.TotalBlockCount);

        foreach (VmapBlockChunk chunk in layer.Chunks.Values)
        {
            if (chunk.IsEmpty)
                continue;
            BlockCoord baseCoord = chunk.Coord.MinBlock;
            ReadOnlySpan<BlockCell> cells = chunk.Cells;
            for (int i = 0; i < cells.Length; i++)
            {
                BlockCell cell = cells[i];
                if (cell.IsEmpty)
                    continue;
                string matName = layer.GetMaterialName(cell.MaterialIndex);
                BlockMaterialDef def = BlockMaterialCatalog.Resolve(matName);
                VmapBlockChunk.FromLinearIndex(i, out int lx, out int ly, out int lz);
                var coord = new BlockCoord(baseCoord.X + lx, baseCoord.Y + ly, baseCoord.Z + lz);
                cellMap[coord] = (cell, def.Meaning, matName);
                coords.Add(coord);
            }
        }

        coords.Sort();

        var visited = new HashSet<BlockCoord>(coords.Count);
        var queue = new Queue<BlockCoord>(64);
        var regions = new List<BlockSemanticRegion>();
        Span<int> rotCounts = stackalloc int[4];

        for (int i = 0; i < coords.Count; i++)
        {
            BlockCoord seed = coords[i];
            if (!visited.Add(seed))
                continue;

            (_, BlockMeaning meaning, string matId) = cellMap[seed];
            queue.Clear();
            queue.Enqueue(seed);

            BlockCoord gMin = seed;
            BlockCoord gMax = seed;
            int cellCount = 0;
            rotCounts.Clear();
            var shapes = new SortedSet<BlockShape>();

            while (queue.Count > 0)
            {
                BlockCoord cur = queue.Dequeue();
                (BlockCell curCell, _, _) = cellMap[cur];
                cellCount++;
                gMin = BlockCoord.Min(gMin, cur);
                gMax = BlockCoord.Max(gMax, cur);
                rotCounts[curCell.NormalizedRotation]++;
                shapes.Add(curCell.Shape);

                for (int n = 0; n < NeighborOffsets6.Length; n++)
                {
                    BlockCoord nxt = cur + NeighborOffsets6[n];
                    if (visited.Contains(nxt))
                        continue;
                    if (!cellMap.TryGetValue(nxt, out (BlockCell Cell, BlockMeaning Meaning, string MaterialId) nxtInfo))
                        continue;
                    if (nxtInfo.Meaning != meaning
                        || !string.Equals(nxtInfo.MaterialId, matId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    visited.Add(nxt);
                    queue.Enqueue(nxt);
                }
            }

            byte dominantRot = 0;
            for (byte r = 1; r < 4; r++)
                if (rotCounts[r] > rotCounts[dominantRot])
                    dominantRot = r;

            int spanX = gMax.X - gMin.X + 1;
            int spanY = gMax.Y - gMin.Y + 1;
            int spanZ = gMax.Z - gMin.Z + 1;

            (BlockSemanticOrientation orientation, Vector3 facingNormal) =
                ClassifyOrientation(meaning, spanX, spanY, spanZ, cellCount, dominantRot);

            var worldMin = new Vector3(gMin.X * (float)blockSize, gMin.Y * (float)blockSize, gMin.Z * (float)blockSize);
            var worldMax = new Vector3((gMax.X + 1) * (float)blockSize, (gMax.Y + 1) * (float)blockSize, (gMax.Z + 1) * (float)blockSize);

            regions.Add(new BlockSemanticRegion(
                Meaning: meaning,
                MaterialId: matId,
                WorldMin: worldMin,
                WorldMax: worldMax,
                GridMin: gMin,
                GridMax: gMax,
                Orientation: orientation,
                FacingNormal: facingNormal,
                DominantRotation: dominantRot,
                CellCount: cellCount,
                Shapes: shapes.ToArray()));
        }

        // Deterministic sort: Meaning, then GridMin (Z, Y, X).
        regions.Sort(static (a, b) =>
        {
            int c = a.Meaning.CompareTo(b.Meaning);
            if (c != 0) return c;
            return a.GridMin.CompareTo(b.GridMin);
        });

        return regions;
    }

    private static (BlockSemanticOrientation Orientation, Vector3 FacingNormal) ClassifyOrientation(
        BlockMeaning meaning, int spanX, int spanY, int spanZ, int cellCount, byte dominantRot)
    {
        if (cellCount == 1)
        {
            Vector3 rotDir = dominantRot switch
            {
                1 => Vector3.UnitY,
                2 => -Vector3.UnitX,
                3 => -Vector3.UnitY,
                _ => Vector3.UnitX,
            };
            return (BlockSemanticOrientation.Point, rotDir);
        }

        if (spanZ == 1 && (spanX > 1 || spanY > 1))
            return (BlockSemanticOrientation.Horizontal, meaning == BlockMeaning.Roof ? -Vector3.UnitZ : Vector3.UnitZ);

        if (spanX == 1 && spanY == 1 && spanZ > 1)
            return (BlockSemanticOrientation.Column, Vector3.UnitZ);

        if (spanX < spanY && spanX <= spanZ)
            return (BlockSemanticOrientation.VerticalX, Vector3.UnitX);

        if (spanY < spanX && spanY <= spanZ)
            return (BlockSemanticOrientation.VerticalY, Vector3.UnitY);

        if (spanZ < spanX && spanZ < spanY)
            return (BlockSemanticOrientation.Horizontal, meaning == BlockMeaning.Roof ? -Vector3.UnitZ : Vector3.UnitZ);

        return (BlockSemanticOrientation.Volume, Vector3.UnitZ);
    }
}

/// <summary>
/// Atomic, undoable op that converts selected (or all) blocks in <see cref="VmapDocument.Blocks"/> into
/// minimal 3D greedy-merged <see cref="VmapBrush"/>es plus exact convex shape brushes, removing the converted
/// blocks and adding the brushes in ONE undo step (backlog K7, wire verb <c>blkconv</c>).
/// </summary>
public sealed class ConvertBlocksToBrushesOp : IVmapBlockOp
{
    private readonly BlockCoord[]? _explicitCoords;
    private readonly int[] _forcedBrushIds;
    private readonly List<int> _createdBrushIds = new();
    private VmapBlockDelta? _lastDelta;

    /// <summary>Convert ALL non-empty blocks in the document into minimal brushes.</summary>
    public ConvertBlocksToBrushesOp(IReadOnlyList<int>? forcedBrushIds = null)
    {
        HasBounds = false;
        _explicitCoords = null;
        _forcedBrushIds = forcedBrushIds?.ToArray() ?? Array.Empty<int>();
    }

    /// <summary>Convert all non-empty blocks inside the inclusive box <paramref name="cornerA"/>..<paramref name="cornerB"/>.</summary>
    public ConvertBlocksToBrushesOp(
        BlockCoord cornerA,
        BlockCoord cornerB,
        IReadOnlyList<int>? forcedBrushIds = null)
    {
        HasBounds = true;
        Min = BlockCoord.Min(cornerA, cornerB);
        Max = BlockCoord.Max(cornerA, cornerB);
        _explicitCoords = null;
        _forcedBrushIds = forcedBrushIds?.ToArray() ?? Array.Empty<int>();
    }

    /// <summary>Convert an explicit list of block coordinates.</summary>
    public ConvertBlocksToBrushesOp(
        IReadOnlyCollection<BlockCoord> coords,
        IReadOnlyList<int>? forcedBrushIds = null)
    {
        ArgumentNullException.ThrowIfNull(coords);
        HasBounds = false;
        _explicitCoords = coords.Distinct().OrderBy(c => c).ToArray();
        _forcedBrushIds = forcedBrushIds?.ToArray() ?? Array.Empty<int>();
    }

    public bool HasBounds { get; }
    public BlockCoord Min { get; }
    public BlockCoord Max { get; }
    public IReadOnlyList<BlockCoord>? ExplicitCoords => _explicitCoords;

    /// <summary>Brush ids created by the most recent successful <see cref="Apply"/>.</summary>
    public IReadOnlyList<int> CreatedBrushIds => _createdBrushIds;

    /// <summary>Wire id handshake: server-assigned brush ids after apply, or forced ids prior to apply.</summary>
    public IReadOnlyList<int> WireBrushIds => _createdBrushIds.Count > 0 ? _createdBrushIds : _forcedBrushIds;

    public IReadOnlyList<int> TouchedBrushIds => Array.Empty<int>();
    public VmapBlockDelta? LastBlockDelta => _lastDelta;

    public string Describe()
    {
        if (_explicitCoords is not null)
            return $"Convert {_explicitCoords.Length} block{(_explicitCoords.Length == 1 ? "" : "s")} to brushes";
        if (HasBounds)
            return $"Convert blocks in ({Min.X},{Min.Y},{Min.Z})..({Max.X},{Max.Y},{Max.Z}) to brushes";
        return "Convert all blocks to brushes";
    }

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        VmapBlockLayer blocks = doc.Blocks;
        if (blocks.TotalBlockCount == 0)
            return false;

        List<(BlockCoord Coord, BlockCell Cell)> targets;
        if (_explicitCoords is not null)
        {
            targets = VmapBlockConvert.CollectTargetCells(blocks, _explicitCoords);
        }
        else if (HasBounds)
        {
            long dx = (long)Max.X - Min.X + 1;
            long dy = (long)Max.Y - Min.Y + 1;
            long dz = (long)Max.Z - Min.Z + 1;
            if (dx <= 0 || dy <= 0 || dz <= 0
                || dx > FillBlocksOp.MaxFillCells || dy > FillBlocksOp.MaxFillCells || dz > FillBlocksOp.MaxFillCells
                || dx * dy > FillBlocksOp.MaxFillCells || dx * dy * dz > FillBlocksOp.MaxFillCells)
                return false;

            targets = new List<(BlockCoord Coord, BlockCell Cell)>();
            for (int z = Min.Z; z <= Max.Z; z++)
            for (int y = Min.Y; y <= Max.Y; y++)
            for (int x = Min.X; x <= Max.X; x++)
            {
                var coord = new BlockCoord(x, y, z);
                BlockCell cell = blocks.GetCell(coord);
                if (!cell.IsEmpty)
                    targets.Add((coord, cell));
            }
        }
        else
        {
            targets = VmapBlockConvert.CollectTargetCells(blocks, selection: null);
        }

        if (targets.Count == 0)
            return false;

        int nextId = doc.NextBrushId();
        int forcedCursor = 0;
        int AllocId() => forcedCursor < _forcedBrushIds.Length
            ? _forcedBrushIds[forcedCursor++]
            : nextId++;

        List<VmapBrush> builtBrushes = VmapBlockConvert.BuildBrushesFromCells(blocks, targets, AllocId);
        if (builtBrushes.Count == 0)
            return false;

        // Snapshot and remove every converted block atomically.
        var cellDeltas = new List<VmapBlockCellDelta>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            (BlockCoord coord, _) = targets[i];
            BlockCellSnapshot prev = blocks.GetSnapshot(coord);
            if (prev.IsEmpty)
                continue;
            if (blocks.SetCellInternal(coord.X, coord.Y, coord.Z, BlockCell.Empty))
                cellDeltas.Add(new VmapBlockCellDelta(coord, prev, BlockCellSnapshot.Empty));
        }

        if (cellDeltas.Count == 0)
            return false;

        blocks.BumpBlockVersion();

        _createdBrushIds.Clear();
        for (int i = 0; i < builtBrushes.Count; i++)
        {
            doc.Brushes.Add(builtBrushes[i]);
            _createdBrushIds.Add(builtBrushes[i].Id);
        }

        _lastDelta = new VmapBlockDelta(blocks.BlockSize, blocks.BlockSize, cellDeltas);
        return true;
    }
}
