namespace VortexArena.Formats.Vmap;

/// <summary>
/// Fill pattern for <see cref="FillBlocksOp"/> (backlog K1 &amp; K4, overhaul plan §8).
/// </summary>
public enum BlockFillMode : byte
{
    /// <summary>Fill every cell inside the inclusive axis-aligned box.</summary>
    Solid = 0,

    /// <summary>Fill only the 6 outer faces (shell) of the box, leaving the interior untouched.</summary>
    Hollow = 1,

    /// <summary>Fill only the 12 edges (structural wireframe) of the box.</summary>
    Frame = 2,
}

/// <summary>One block cell transition recorded for exact undo/redo.</summary>
public readonly record struct VmapBlockCellDelta(
    BlockCoord Coord,
    BlockCellSnapshot Before,
    BlockCellSnapshot After);

/// <summary>
/// Exact, palette-independent block-layer delta captured during an <see cref="IVmapBlockOp"/> apply so
/// <see cref="VmapEditSession"/> can roll block edits back and forward without touching brush geometry.
/// </summary>
public sealed class VmapBlockDelta
{
    public VmapBlockDelta(
        int previousBlockSize,
        int newBlockSize,
        IReadOnlyList<VmapBlockCellDelta> changes)
    {
        PreviousBlockSize = previousBlockSize;
        NewBlockSize = newBlockSize;
        Changes = changes ?? Array.Empty<VmapBlockCellDelta>();
    }

    public int PreviousBlockSize { get; }
    public int NewBlockSize { get; }
    public IReadOnlyList<VmapBlockCellDelta> Changes { get; }

    public bool BlockSizeChanged => PreviousBlockSize != NewBlockSize;
    public bool IsEmpty => !BlockSizeChanged && Changes.Count == 0;

    /// <summary>Roll this delta backwards on <paramref name="blocks"/> (Undo).</summary>
    public void ApplyUndo(VmapBlockLayer blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        bool any = false;
        if (BlockSizeChanged && VmapBlockLayer.IsValidBlockSize(PreviousBlockSize))
            any |= blocks.SetBlockSize(PreviousBlockSize);

        bool cellsChanged = false;
        for (int i = Changes.Count - 1; i >= 0; i--)
        {
            VmapBlockCellDelta c = Changes[i];
            ushort matIdx = blocks.InternMaterial(c.Before.Material);
            BlockCell cell = matIdx == 0
                ? BlockCell.Empty
                : new BlockCell(matIdx, c.Before.Shape, c.Before.Rotation, c.Before.Flags);
            cellsChanged |= blocks.SetCellInternal(c.Coord.X, c.Coord.Y, c.Coord.Z, cell);
        }

        if (cellsChanged)
            blocks.BumpBlockVersion();
        else if (!any && Changes.Count > 0)
            blocks.BumpBlockVersion();
    }

    /// <summary>Re-apply this delta forwards on <paramref name="blocks"/> (Redo).</summary>
    public void ApplyRedo(VmapBlockLayer blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        bool any = false;
        if (BlockSizeChanged && VmapBlockLayer.IsValidBlockSize(NewBlockSize))
            any |= blocks.SetBlockSize(NewBlockSize);

        bool cellsChanged = false;
        for (int i = 0; i < Changes.Count; i++)
        {
            VmapBlockCellDelta c = Changes[i];
            ushort matIdx = blocks.InternMaterial(c.After.Material);
            BlockCell cell = matIdx == 0
                ? BlockCell.Empty
                : new BlockCell(matIdx, c.After.Shape, c.After.Rotation, c.After.Flags);
            cellsChanged |= blocks.SetCellInternal(c.Coord.X, c.Coord.Y, c.Coord.Z, cell);
        }

        if (cellsChanged)
            blocks.BumpBlockVersion();
        else if (!any && Changes.Count > 0)
            blocks.BumpBlockVersion();
    }
}

/// <summary>
/// Marker interface for edit ops that mutate <see cref="VmapDocument.Blocks"/> so
/// <see cref="VmapEditSession"/> records block deltas separately from brush/patch geometry snapshots.
/// </summary>
public interface IVmapBlockOp : IVmapOp
{
    /// <summary>Block delta captured during the most recent successful <see cref="IVmapOp.Apply"/>.</summary>
    VmapBlockDelta? LastBlockDelta { get; }
}

/// <summary>
/// Place or break a single block at <see cref="Coord"/> (backlog K1, wire verb <c>blkset</c>).
/// Passing an empty material breaks (clears) the block.
/// </summary>
public sealed class SetBlockOp : IVmapBlockOp
{
    private VmapBlockDelta? _lastDelta;

    public SetBlockOp(
        BlockCoord coord,
        string? material,
        BlockShape shape = BlockShape.Block,
        byte rotation = 0,
        byte flags = 0)
    {
        Coord = coord;
        Material = string.IsNullOrWhiteSpace(material) ? string.Empty : material.Trim();
        Shape = Material.Length == 0 ? BlockShape.Block : shape;
        Rotation = Material.Length == 0 ? (byte)0 : (byte)(rotation & 3);
        Flags = Material.Length == 0 ? (byte)0 : flags;
    }

    public static SetBlockOp Place(
        BlockCoord coord, string material, BlockShape shape = BlockShape.Block, byte rotation = 0, byte flags = 0)
        => new(coord, material, shape, rotation, flags);

    public static SetBlockOp Break(BlockCoord coord)
        => new(coord, string.Empty);

    public BlockCoord Coord { get; }
    public string Material { get; }
    public BlockShape Shape { get; }
    public byte Rotation { get; }
    public byte Flags { get; }

    /// <summary>Cell state prior to the most recent successful <see cref="Apply"/>.</summary>
    public BlockCellSnapshot PreviousCell { get; private set; }

    public IReadOnlyList<int> TouchedBrushIds => Array.Empty<int>();
    public VmapBlockDelta? LastBlockDelta => _lastDelta;

    public string Describe() => Material.Length == 0
        ? $"Break block at ({Coord.X}, {Coord.Y}, {Coord.Z})"
        : $"Place {Material} ({Shape}) at ({Coord.X}, {Coord.Y}, {Coord.Z})";

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (!Enum.IsDefined(Shape))
            return false;

        VmapBlockLayer blocks = doc.Blocks;
        BlockCellSnapshot prev = blocks.GetSnapshot(Coord);
        var next = new BlockCellSnapshot(Material, Shape, Rotation, Flags);
        if (prev == next)
            return false;

        if (!blocks.SetSnapshot(Coord, next))
            return false;

        PreviousCell = prev;
        _lastDelta = new VmapBlockDelta(
            blocks.BlockSize,
            blocks.BlockSize,
            new[] { new VmapBlockCellDelta(Coord, prev, next) });
        return true;
    }
}

/// <summary>
/// Fill an inclusive axis-aligned box of blocks using <see cref="BlockFillMode.Solid"/>,
/// <see cref="BlockFillMode.Hollow"/>, or <see cref="BlockFillMode.Frame"/> (backlog K1, wire verb <c>blkfill</c>).
/// Passing an empty material breaks all blocks matching the pattern.
/// </summary>
public sealed class FillBlocksOp : IVmapBlockOp
{
    /// <summary>Maximum number of cells one fill op may span (64x64x64) to protect memory on untrusted wire input.</summary>
    public const int MaxFillCells = 262_144;

    private VmapBlockDelta? _lastDelta;

    public FillBlocksOp(
        BlockCoord cornerA,
        BlockCoord cornerB,
        BlockFillMode mode,
        string? material,
        BlockShape shape = BlockShape.Block,
        byte rotation = 0,
        byte flags = 0)
    {
        Min = BlockCoord.Min(cornerA, cornerB);
        Max = BlockCoord.Max(cornerA, cornerB);
        Mode = mode;
        Material = string.IsNullOrWhiteSpace(material) ? string.Empty : material.Trim();
        Shape = Material.Length == 0 ? BlockShape.Block : shape;
        Rotation = Material.Length == 0 ? (byte)0 : (byte)(rotation & 3);
        Flags = Material.Length == 0 ? (byte)0 : flags;
    }

    public BlockCoord Min { get; }
    public BlockCoord Max { get; }
    public BlockFillMode Mode { get; }
    public string Material { get; }
    public BlockShape Shape { get; }
    public byte Rotation { get; }
    public byte Flags { get; }

    public IReadOnlyList<int> TouchedBrushIds => Array.Empty<int>();
    public VmapBlockDelta? LastBlockDelta => _lastDelta;

    /// <summary>True when <paramref name="coord"/> lies on the cells selected by <paramref name="mode"/> within <c>[min..max]</c>.</summary>
    public static bool IsIncludedInMode(BlockCoord coord, BlockCoord min, BlockCoord max, BlockFillMode mode)
    {
        switch (mode)
        {
            case BlockFillMode.Solid:
                return true;

            case BlockFillMode.Hollow:
                return coord.X == min.X || coord.X == max.X
                    || coord.Y == min.Y || coord.Y == max.Y
                    || coord.Z == min.Z || coord.Z == max.Z;

            case BlockFillMode.Frame:
            {
                int boundaryAxes = 0;
                if (coord.X == min.X || coord.X == max.X) boundaryAxes++;
                if (coord.Y == min.Y || coord.Y == max.Y) boundaryAxes++;
                if (coord.Z == min.Z || coord.Z == max.Z) boundaryAxes++;
                return boundaryAxes >= 2;
            }

            default:
                return false;
        }
    }

    public string Describe()
    {
        int sx = Max.X - Min.X + 1;
        int sy = Max.Y - Min.Y + 1;
        int sz = Max.Z - Min.Z + 1;
        return Material.Length == 0
            ? $"Break {Mode} {sx}x{sy}x{sz} blocks"
            : $"Fill {Mode} {sx}x{sy}x{sz} with {Material}";
    }

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (!Enum.IsDefined(Mode) || !Enum.IsDefined(Shape))
            return false;

        long dx = (long)Max.X - Min.X + 1;
        long dy = (long)Max.Y - Min.Y + 1;
        long dz = (long)Max.Z - Min.Z + 1;
        if (dx <= 0 || dy <= 0 || dz <= 0)
            return false;
        if (dx > MaxFillCells || dy > MaxFillCells || dz > MaxFillCells
            || dx * dy > MaxFillCells || dx * dy * dz > MaxFillCells)
            return false;

        VmapBlockLayer blocks = doc.Blocks;
        ushort matIdx = blocks.InternMaterial(Material);
        BlockCell newCell = matIdx == 0 ? BlockCell.Empty : new BlockCell(matIdx, Shape, Rotation, Flags);
        var nextSnap = new BlockCellSnapshot(Material, Shape, Rotation, Flags);

        var changes = new List<VmapBlockCellDelta>();
        for (int z = Min.Z; z <= Max.Z; z++)
        for (int y = Min.Y; y <= Max.Y; y++)
        for (int x = Min.X; x <= Max.X; x++)
        {
            var coord = new BlockCoord(x, y, z);
            if (!IsIncludedInMode(coord, Min, Max, Mode))
                continue;

            BlockCellSnapshot prevSnap = blocks.GetSnapshot(coord);
            if (prevSnap == nextSnap)
                continue;

            if (blocks.SetCellInternal(x, y, z, newCell))
                changes.Add(new VmapBlockCellDelta(coord, prevSnap, nextSnap));
        }

        if (changes.Count == 0)
            return false;

        blocks.BumpBlockVersion();
        _lastDelta = new VmapBlockDelta(blocks.BlockSize, blocks.BlockSize, changes);
        return true;
    }
}

/// <summary>
/// Replace all blocks matching <see cref="SourceMaterial"/> (across the entire layer or inside an optional
/// inclusive box <see cref="Min"/>..<see cref="Max"/>) with a replacement cell (backlog K1, wire verb <c>blkrep</c>).
/// When <see cref="PreserveShape"/> is true, each replaced block keeps its original shape, rotation, and flags.
/// </summary>
public sealed class ReplaceBlocksOp : IVmapBlockOp
{
    private VmapBlockDelta? _lastDelta;

    public ReplaceBlocksOp(
        string? sourceMaterial,
        string? targetMaterial,
        BlockShape targetShape = BlockShape.Block,
        byte targetRotation = 0,
        byte targetFlags = 0,
        bool preserveShape = true,
        BlockCoord? cornerA = null,
        BlockCoord? cornerB = null)
    {
        SourceMaterial = string.IsNullOrWhiteSpace(sourceMaterial) ? string.Empty : sourceMaterial.Trim();
        TargetMaterial = string.IsNullOrWhiteSpace(targetMaterial) ? string.Empty : targetMaterial.Trim();
        TargetShape = TargetMaterial.Length == 0 ? BlockShape.Block : targetShape;
        TargetRotation = TargetMaterial.Length == 0 ? (byte)0 : (byte)(targetRotation & 3);
        TargetFlags = TargetMaterial.Length == 0 ? (byte)0 : targetFlags;
        PreserveShape = preserveShape;

        if (cornerA.HasValue && cornerB.HasValue)
        {
            HasBounds = true;
            Min = BlockCoord.Min(cornerA.Value, cornerB.Value);
            Max = BlockCoord.Max(cornerA.Value, cornerB.Value);
        }
        else if (cornerA.HasValue)
        {
            HasBounds = true;
            Min = cornerA.Value;
            Max = cornerA.Value;
        }
    }

    public string SourceMaterial { get; }
    public string TargetMaterial { get; }
    public BlockShape TargetShape { get; }
    public byte TargetRotation { get; }
    public byte TargetFlags { get; }
    public bool PreserveShape { get; }
    public bool HasBounds { get; }
    public BlockCoord Min { get; }
    public BlockCoord Max { get; }

    public IReadOnlyList<int> TouchedBrushIds => Array.Empty<int>();
    public VmapBlockDelta? LastBlockDelta => _lastDelta;

    public string Describe()
    {
        string src = SourceMaterial.Length == 0 ? "all blocks" : SourceMaterial;
        string dst = TargetMaterial.Length == 0 ? "air" : TargetMaterial;
        return HasBounds
            ? $"Replace {src} with {dst} in box"
            : $"Replace {src} with {dst}";
    }

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (!Enum.IsDefined(TargetShape))
            return false;

        VmapBlockLayer blocks = doc.Blocks;
        if (blocks.TotalBlockCount == 0)
            return false;

        // Collect candidate coordinates first so chunk pruning while replacing with air never invalidates enumeration.
        var candidates = new List<(BlockCoord Coord, BlockCellSnapshot Prev)>();

        if (HasBounds)
        {
            long dx = (long)Max.X - Min.X + 1;
            long dy = (long)Max.Y - Min.Y + 1;
            long dz = (long)Max.Z - Min.Z + 1;
            if (dx <= 0 || dy <= 0 || dz <= 0)
                return false;
            if (dx > FillBlocksOp.MaxFillCells || dy > FillBlocksOp.MaxFillCells || dz > FillBlocksOp.MaxFillCells
                || dx * dy > FillBlocksOp.MaxFillCells || dx * dy * dz > FillBlocksOp.MaxFillCells)
                return false;

            for (int z = Min.Z; z <= Max.Z; z++)
            for (int y = Min.Y; y <= Max.Y; y++)
            for (int x = Min.X; x <= Max.X; x++)
            {
                var coord = new BlockCoord(x, y, z);
                BlockCellSnapshot prev = blocks.GetSnapshot(coord);
                if (Matches(prev))
                    candidates.Add((coord, prev));
            }
        }
        else
        {
            var sortedChunks = new List<VmapBlockChunk>(blocks.Chunks.Values);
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
                    string mat = blocks.GetMaterialName(cell.MaterialIndex);
                    var prev = new BlockCellSnapshot(mat, cell.Shape, cell.Rotation, cell.Flags);
                    if (!Matches(prev))
                        continue;
                    VmapBlockChunk.FromLinearIndex(i, out int lx, out int ly, out int lz);
                    candidates.Add((new BlockCoord(baseCoord.X + lx, baseCoord.Y + ly, baseCoord.Z + lz), prev));
                }
            }
        }

        if (candidates.Count == 0)
            return false;

        ushort targetMatIdx = blocks.InternMaterial(TargetMaterial);
        var changes = new List<VmapBlockCellDelta>(candidates.Count);

        for (int i = 0; i < candidates.Count; i++)
        {
            (BlockCoord coord, BlockCellSnapshot prev) = candidates[i];
            BlockCellSnapshot next = targetMatIdx == 0
                ? BlockCellSnapshot.Empty
                : PreserveShape
                    ? new BlockCellSnapshot(TargetMaterial, prev.Shape, prev.Rotation, prev.Flags)
                    : new BlockCellSnapshot(TargetMaterial, TargetShape, TargetRotation, TargetFlags);

            if (prev == next)
                continue;

            BlockCell cell = targetMatIdx == 0
                ? BlockCell.Empty
                : new BlockCell(targetMatIdx, next.Shape, next.Rotation, next.Flags);

            if (blocks.SetCellInternal(coord.X, coord.Y, coord.Z, cell))
                changes.Add(new VmapBlockCellDelta(coord, prev, next));
        }

        if (changes.Count == 0)
            return false;

        blocks.BumpBlockVersion();
        _lastDelta = new VmapBlockDelta(blocks.BlockSize, blocks.BlockSize, changes);
        return true;
    }

    private bool Matches(BlockCellSnapshot snap)
    {
        if (snap.IsEmpty)
            return false;
        if (SourceMaterial.Length == 0)
            return true;
        return string.Equals(snap.Material, SourceMaterial, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Change <see cref="VmapBlockLayer.BlockSize"/> (16, 32, or 64 Quake units) undoably (backlog K1 &amp; K8,
/// wire verb <c>blksize</c>).
/// </summary>
public sealed class SetBlockSizeOp : IVmapBlockOp
{
    private VmapBlockDelta? _lastDelta;

    public SetBlockSizeOp(int blockSize)
        => BlockSize = blockSize;

    public int BlockSize { get; }
    public int PreviousBlockSize { get; private set; }

    public IReadOnlyList<int> TouchedBrushIds => Array.Empty<int>();
    public VmapBlockDelta? LastBlockDelta => _lastDelta;

    public string Describe() => $"Set block size to {BlockSize}u";

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        int prev = doc.Blocks.BlockSize;
        if (!doc.Blocks.SetBlockSize(BlockSize))
            return false;

        PreviousBlockSize = prev;
        _lastDelta = new VmapBlockDelta(prev, BlockSize, Array.Empty<VmapBlockCellDelta>());
        return true;
    }
}

/// <summary>
/// Apply a batch of explicit cell states (and optional block size) — used to replicate block-layer undo/redo
/// restores across co-editing peers (wire verb <c>blkbatch</c>).
/// </summary>
public sealed class SetBlocksBatchOp : IVmapBlockOp
{
    private readonly (BlockCoord Coord, BlockCellSnapshot Cell)[] _entries;
    private VmapBlockDelta? _lastDelta;

    public SetBlocksBatchOp(
        IReadOnlyList<(BlockCoord Coord, BlockCellSnapshot Cell)> entries,
        int blockSize = 0)
    {
        _entries = entries?.ToArray() ?? throw new ArgumentNullException(nameof(entries));
        BlockSize = blockSize;
    }

    public int BlockSize { get; }
    public IReadOnlyList<(BlockCoord Coord, BlockCellSnapshot Cell)> Entries => _entries;
    public bool IsEmpty => BlockSize == 0 && _entries.Length == 0;

    public IReadOnlyList<int> TouchedBrushIds => Array.Empty<int>();
    public VmapBlockDelta? LastBlockDelta => _lastDelta;

    public string Describe() => $"Restore {_entries.Length} block{(_entries.Length == 1 ? "" : "s")}";

    /// <summary>Capture the current document state for every cell touched by <paramref name="delta"/>.</summary>
    public static SetBlocksBatchOp Capture(VmapDocument doc, VmapBlockDelta delta)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(delta);

        var list = new List<(BlockCoord, BlockCellSnapshot)>(delta.Changes.Count);
        var seen = new HashSet<BlockCoord>();
        foreach (VmapBlockCellDelta ch in delta.Changes)
        {
            if (seen.Add(ch.Coord))
                list.Add((ch.Coord, doc.Blocks.GetSnapshot(ch.Coord)));
        }

        int bs = delta.BlockSizeChanged ? doc.Blocks.BlockSize : 0;
        return new SetBlocksBatchOp(list, bs);
    }

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        VmapBlockLayer blocks = doc.Blocks;
        int prevSize = blocks.BlockSize;
        bool sizeChanged = BlockSize != 0 && blocks.SetBlockSize(BlockSize);

        var changes = new List<VmapBlockCellDelta>(_entries.Length);
        for (int i = 0; i < _entries.Length; i++)
        {
            (BlockCoord coord, BlockCellSnapshot next) = _entries[i];
            BlockCellSnapshot prev = blocks.GetSnapshot(coord);
            if (prev == next)
                continue;

            ushort matIdx = blocks.InternMaterial(next.Material);
            BlockCell cell = matIdx == 0
                ? BlockCell.Empty
                : new BlockCell(matIdx, next.Shape, next.Rotation, next.Flags);

            if (blocks.SetCellInternal(coord.X, coord.Y, coord.Z, cell))
                changes.Add(new VmapBlockCellDelta(coord, prev, next));
        }

        if (!sizeChanged && changes.Count == 0)
            return false;

        if (changes.Count > 0)
            blocks.BumpBlockVersion();

        _lastDelta = new VmapBlockDelta(prevSize, blocks.BlockSize, changes);
        return true;
    }
}
