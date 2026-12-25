using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// The six architectural block shapes supported by the chunked block layer (backlog K3, overhaul plan §8).
/// </summary>
public enum BlockShape : byte
{
    /// <summary>Full cubic block spanning <c>[0..1]^3</c> in cell space.</summary>
    Block = 0,

    /// <summary>Half-height horizontal slab (<c>0..0.5</c> Z, or <c>0.5..1.0</c> Z when <see cref="BlockCell.FlagTopHalf"/> is set).</summary>
    Slab = 1,

    /// <summary>Walkable 45-degree sloped wedge rising toward the cell's rotation direction.</summary>
    Ramp = 2,

    /// <summary>Walkable 4-step staircase rising toward the cell's rotation direction (riser &lt;= 16u even at 64u block size).</summary>
    Stairs = 3,

    /// <summary>Centered chamfered octagonal column (<c>0.25..0.75</c> XY) with flush plinth and cap bands.</summary>
    Pillar = 4,

    /// <summary>Open doorway archway frame oriented along the cell's rotation axis with jambs and curved 4-segment header.</summary>
    Arch = 5,
}

/// <summary>
/// Semantic architectural role carried by a block material so Phase 4's procedural decorator can read
/// intent directly from block builds without guessing (backlog K7, overhaul plan §8).
/// </summary>
public enum BlockMeaning : byte
{
    Generic = 0,
    Wall = 1,
    Floor = 2,
    Roof = 3,
    Window = 4,
    Lamp = 5,
    Frame = 6,
    Trim = 7,
    Stone = 8,
    Wood = 9,
    Metal = 10,
    Sand = 11,
    Glass = 12,
    Foliage = 13,
    Water = 14,
}

/// <summary>
/// Built-in semantic block material entry: maps a compact palette id/name to its <see cref="BlockMeaning"/>,
/// default shipped texture path (from <c>shared.pk3</c>), display name, preview RGBA tint, and physical flags.
/// </summary>
public sealed record BlockMaterialDef(
    ushort CatalogId,
    string Id,
    string DisplayName,
    BlockMeaning Meaning,
    string TextureName,
    uint PreviewRgba,
    bool IsTranslucent = false,
    bool IsEmissive = false,
    bool IsLiquid = false)
{
    /// <summary>Red channel of <see cref="PreviewRgba"/> in <c>[0, 1]</c>.</summary>
    public float R => ((PreviewRgba >> 24) & 0xFF) / 255f;

    /// <summary>Green channel of <see cref="PreviewRgba"/> in <c>[0, 1]</c>.</summary>
    public float G => ((PreviewRgba >> 16) & 0xFF) / 255f;

    /// <summary>Blue channel of <see cref="PreviewRgba"/> in <c>[0, 1]</c>.</summary>
    public float B => ((PreviewRgba >> 8) & 0xFF) / 255f;

    /// <summary>Alpha channel of <see cref="PreviewRgba"/> in <c>[0, 1]</c>.</summary>
    public float A => (PreviewRgba & 0xFF) / 255f;
}

/// <summary>
/// Built-in catalog of semantic block materials (backlog K1 &amp; K7).
///
/// Every entry carries a stable <see cref="BlockMaterialDef.Id"/>, a compact <see cref="BlockMaterialDef.CatalogId"/>,
/// a <see cref="BlockMeaning"/> read directly by the procedural decorator, a default texture shipped in
/// <c>shared.pk3</c>, and a distinct preview colour so block greyboxes stay readable even when textures are absent.
/// </summary>
public static class BlockMaterialCatalog
{
    private static readonly BlockMaterialDef[] Entries =
    {
        new(1,  "brick",    "Brick Wall",    BlockMeaning.Wall,    "textures/phillipk2x/wall_big02b",       0xB65B46FFu),
        new(2,  "stone",    "Stone",         BlockMeaning.Stone,   "textures/stein1x/stein_wall01",         0x868B92FFu),
        new(3,  "floor",    "Floor Tile",    BlockMeaning.Floor,   "textures/trak5x/base/base_base1b",      0x6E7680FFu),
        new(4,  "wood",     "Wood Planks",   BlockMeaning.Wood,    "textures/phillipk2x/floor01a",          0x9E7348FFu),
        new(5,  "metal",    "Metal Plate",   BlockMeaning.Metal,   "textures/metaltechx/metal_wall01",      0x5A6674FFu),
        new(6,  "roof",     "Roof Slate",    BlockMeaning.Roof,    "textures/trak5x/base/base_base1c",      0x4D5564FFu),
        new(7,  "frame",    "Steel Frame",   BlockMeaning.Frame,   "textures/trak5x/trim-basictrim1a",      0x47505BFFu),
        new(8,  "trim",     "Trim Band",     BlockMeaning.Trim,    "textures/phillipk2x/trims-pk02_trim04b",0x78828EFFu),
        new(9,  "window",   "Window Glass",  BlockMeaning.Window,  "textures/trak5x/misc-glass",            0x7FD4F0AAu, IsTranslucent: true),
        new(10, "glass",    "Clear Glass",   BlockMeaning.Glass,   "textures/trak5x/misc-glass",            0xA8E8F899u, IsTranslucent: true),
        new(11, "lamp",     "Light Fixture", BlockMeaning.Lamp,    "textures/trak5x/light/light1a",         0xFFF0B8FFu, IsEmissive: true),
        new(12, "sand",     "Sandstone",     BlockMeaning.Sand,    "textures/phillipk2x/natural-pk02_rock01", 0xC9B17EFFu),
        new(13, "foliage",  "Foliage",       BlockMeaning.Foliage, "textures/terrain01x/grass01",           0x4F8A47FFu),
        new(14, "water",    "Water",         BlockMeaning.Water,   "textures/liquids/water01",              0x3582C4AAu, IsTranslucent: true, IsLiquid: true),
        new(15, "generic",  "Concrete",      BlockMeaning.Generic, "textures/exx/base_wall01",              0x92969CFFu),
    };

    private static readonly Dictionary<string, BlockMaterialDef> ById;
    private static readonly Dictionary<ushort, BlockMaterialDef> ByCatalogId;
    private static readonly Dictionary<string, BlockMaterialDef> ByTexture;

    static BlockMaterialCatalog()
    {
        ById = new Dictionary<string, BlockMaterialDef>(Entries.Length, StringComparer.OrdinalIgnoreCase);
        ByCatalogId = new Dictionary<ushort, BlockMaterialDef>(Entries.Length);
        ByTexture = new Dictionary<string, BlockMaterialDef>(Entries.Length, StringComparer.OrdinalIgnoreCase);

        foreach (BlockMaterialDef def in Entries)
        {
            ById[def.Id] = def;
            ByCatalogId[def.CatalogId] = def;
            if (!ByTexture.ContainsKey(def.TextureName))
                ByTexture[def.TextureName] = def;
        }
    }

    /// <summary>All built-in semantic block materials in palette order.</summary>
    public static IReadOnlyList<BlockMaterialDef> All => Entries;

    /// <summary>Default material id used when none is specified.</summary>
    public const string DefaultMaterialId = "brick";

    /// <summary>Look up a built-in material by id (e.g. <c>"brick"</c>, <c>"window"</c>, <c>"lamp"</c>).</summary>
    public static bool TryGet(string? id, out BlockMaterialDef def)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            def = Entries[0];
            return false;
        }
        return ById.TryGetValue(id.Trim(), out def!);
    }

    /// <summary>Look up a built-in material by its compact <see cref="BlockMaterialDef.CatalogId"/>.</summary>
    public static bool TryGet(ushort catalogId, out BlockMaterialDef def)
        => ByCatalogId.TryGetValue(catalogId, out def!);

    /// <summary>
    /// Resolve any block palette entry — either a built-in catalog id (e.g. <c>"brick"</c>) or a raw shader
    /// path (e.g. <c>"textures/trak5x/base/base_base1b"</c>) — into a <see cref="BlockMaterialDef"/>.
    /// Unknown shader paths infer a sensible <see cref="BlockMeaning"/> from path keywords.
    /// </summary>
    public static BlockMaterialDef Resolve(string? materialIdOrTexture)
    {
        if (string.IsNullOrWhiteSpace(materialIdOrTexture))
            return Entries[^1]; // generic

        string key = materialIdOrTexture.Trim();
        if (ById.TryGetValue(key, out BlockMaterialDef? found))
            return found;
        if (ByTexture.TryGetValue(key, out BlockMaterialDef? byTex))
            return byTex;

        BlockMeaning inferred = InferMeaningFromName(key);
        bool translucent = inferred is BlockMeaning.Window or BlockMeaning.Glass or BlockMeaning.Water;
        bool emissive = inferred == BlockMeaning.Lamp;
        bool liquid = inferred == BlockMeaning.Water;
        uint color = DefaultPreviewColor(inferred);
        string texture = key.Contains('/', StringComparison.Ordinal) ? key : Entries[^1].TextureName;
        return new BlockMaterialDef(0, key, key, inferred, texture, color, translucent, emissive, liquid);
    }

    /// <summary>Resolve a block palette entry to a renderable shader/texture path.</summary>
    public static string ResolveTexture(string? materialIdOrTexture)
    {
        if (string.IsNullOrWhiteSpace(materialIdOrTexture))
            return Entries[^1].TextureName;

        string key = materialIdOrTexture.Trim();
        if (ById.TryGetValue(key, out BlockMaterialDef? found))
            return found.TextureName;
        return key;
    }

    /// <summary>Resolve the semantic <see cref="BlockMeaning"/> of a palette entry.</summary>
    public static BlockMeaning ResolveMeaning(string? materialIdOrTexture)
        => Resolve(materialIdOrTexture).Meaning;

    /// <summary>True when a block material is translucent (glass/window/water) and should not cull opaque neighbours.</summary>
    public static bool IsTranslucent(string? materialIdOrTexture)
        => Resolve(materialIdOrTexture).IsTranslucent;

    /// <summary>True when a block material represents a swimmable liquid rather than a solid obstacle.</summary>
    public static bool IsLiquid(string? materialIdOrTexture)
        => Resolve(materialIdOrTexture).IsLiquid;

    private static BlockMeaning InferMeaningFromName(string name)
    {
        string lower = name.ToLowerInvariant();
        if (lower.Contains("water") || lower.Contains("liquid") || lower.Contains("slime") || lower.Contains("lava"))
            return BlockMeaning.Water;
        if (lower.Contains("window"))
            return BlockMeaning.Window;
        if (lower.Contains("glass"))
            return BlockMeaning.Glass;
        if (lower.Contains("lamp") || lower.Contains("light") || lower.Contains("glow"))
            return BlockMeaning.Lamp;
        if (lower.Contains("frame") || lower.Contains("beam") || lower.Contains("girder"))
            return BlockMeaning.Frame;
        if (lower.Contains("trim"))
            return BlockMeaning.Trim;
        if (lower.Contains("roof") || lower.Contains("ceil") || lower.Contains("slate"))
            return BlockMeaning.Roof;
        if (lower.Contains("floor") || lower.Contains("tile"))
            return BlockMeaning.Floor;
        if (lower.Contains("wood") || lower.Contains("plank") || lower.Contains("timber"))
            return BlockMeaning.Wood;
        if (lower.Contains("metal") || lower.Contains("steel") || lower.Contains("iron") || lower.Contains("pipe"))
            return BlockMeaning.Metal;
        if (lower.Contains("sand") || lower.Contains("dirt") || lower.Contains("mud"))
            return BlockMeaning.Sand;
        if (lower.Contains("grass") || lower.Contains("leaf") || lower.Contains("foliage") || lower.Contains("moss"))
            return BlockMeaning.Foliage;
        if (lower.Contains("stone") || lower.Contains("rock") || lower.Contains("stein") || lower.Contains("cobble"))
            return BlockMeaning.Stone;
        if (lower.Contains("wall") || lower.Contains("brick"))
            return BlockMeaning.Wall;
        return BlockMeaning.Generic;
    }

    private static uint DefaultPreviewColor(BlockMeaning meaning) => meaning switch
    {
        BlockMeaning.Wall => 0xB65B46FFu,
        BlockMeaning.Stone => 0x868B92FFu,
        BlockMeaning.Floor => 0x6E7680FFu,
        BlockMeaning.Roof => 0x4D5564FFu,
        BlockMeaning.Window => 0x7FD4F0AAu,
        BlockMeaning.Lamp => 0xFFF0B8FFu,
        BlockMeaning.Frame => 0x47505BFFu,
        BlockMeaning.Trim => 0x78828EFFu,
        BlockMeaning.Wood => 0x9E7348FFu,
        BlockMeaning.Metal => 0x5A6674FFu,
        BlockMeaning.Sand => 0xC9B17EFFu,
        BlockMeaning.Glass => 0xA8E8F899u,
        BlockMeaning.Foliage => 0x4F8A47FFu,
        BlockMeaning.Water => 0x3582C4AAu,
        _ => 0x92969CFFu,
    };
}

/// <summary>
/// Compact per-cell block value (6 bytes): palette material index (<c>0</c> = air/empty), architectural
/// <see cref="BlockShape"/>, quarter-turn Z rotation (<c>0..3</c>), and bit flags (e.g. inverted / top-half slab).
/// </summary>
public readonly record struct BlockCell
{
    /// <summary>Flag bit 0: inverted orientation (top-half slab <c>0.5..1.0</c> Z, upside-down ramp/stairs/arch).</summary>
    public const byte FlagInverted = 1 << 0;

    /// <summary>Alias of <see cref="FlagInverted"/> for half-height slabs occupying the upper half of the cell.</summary>
    public const byte FlagTopHalf = FlagInverted;

    /// <summary>Canonical empty/air cell.</summary>
    public static readonly BlockCell Empty = default;

    /// <summary>Palette index into <see cref="VmapBlockLayer.Palette"/> (<c>0</c> = air/empty).</summary>
    public ushort MaterialIndex { get; }

    /// <summary>Architectural shape inside the cell.</summary>
    public BlockShape Shape { get; }

    /// <summary>Quarter-turn rotation around <c>+Z</c> (<c>0..3</c>, representing 0/90/180/270 degrees CCW).</summary>
    public byte Rotation { get; }

    /// <summary>Per-cell shape flags (<see cref="FlagInverted"/> / <see cref="FlagTopHalf"/>).</summary>
    public byte Flags { get; }

    public BlockCell(ushort materialIndex, BlockShape shape = BlockShape.Block, byte rotation = 0, byte flags = 0)
    {
        if (materialIndex == 0)
        {
            MaterialIndex = 0;
            Shape = BlockShape.Block;
            Rotation = 0;
            Flags = 0;
            return;
        }

        MaterialIndex = materialIndex;
        Shape = shape;
        Rotation = (byte)(rotation & 3);
        Flags = flags;
    }

    /// <summary>True when this cell is air/empty.</summary>
    public bool IsEmpty => MaterialIndex == 0;

    /// <summary>True when this cell holds a non-empty full cube (<see cref="BlockShape.Block"/>).</summary>
    public bool IsFullBlock => MaterialIndex != 0 && Shape == BlockShape.Block;

    /// <summary>True when <see cref="FlagInverted"/> / <see cref="FlagTopHalf"/> is set.</summary>
    public bool IsInverted => (Flags & FlagInverted) != 0;

    /// <inheritdoc cref="IsInverted"/>
    public bool IsTopHalf => IsInverted;

    /// <summary>Quarter-turn rotation normalized into <c>0..3</c>.</summary>
    public byte NormalizedRotation => (byte)(Rotation & 3);
}

/// <summary>
/// Resolved, palette-independent snapshot of one cell's state — safe across palette mutations, undo/redo,
/// and wire replication. Empty <see cref="Material"/> represents air.
/// </summary>
public readonly record struct BlockCellSnapshot
{
    public static readonly BlockCellSnapshot Empty = new(string.Empty, BlockShape.Block, 0, 0);

    public string Material { get; }
    public BlockShape Shape { get; }
    public byte Rotation { get; }
    public byte Flags { get; }

    public BlockCellSnapshot(string? material, BlockShape shape = BlockShape.Block, byte rotation = 0, byte flags = 0)
    {
        if (string.IsNullOrEmpty(material))
        {
            Material = string.Empty;
            Shape = BlockShape.Block;
            Rotation = 0;
            Flags = 0;
            return;
        }

        Material = material;
        Shape = shape;
        Rotation = (byte)(rotation & 3);
        Flags = flags;
    }

    public bool IsEmpty => Material.Length == 0;
}

/// <summary>
/// Integer block-grid coordinate in Quake-axis order (<c>X</c> forward, <c>Y</c> left, <c>Z</c> up).
/// </summary>
public readonly record struct BlockCoord(int X, int Y, int Z) : IComparable<BlockCoord>
{
    public BlockCoord Offset(int dx, int dy, int dz) => new(X + dx, Y + dy, Z + dz);

    public static BlockCoord operator +(BlockCoord a, BlockCoord b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public static BlockCoord operator -(BlockCoord a, BlockCoord b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public static BlockCoord Min(BlockCoord a, BlockCoord b)
        => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));

    public static BlockCoord Max(BlockCoord a, BlockCoord b)
        => new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));

    public int CompareTo(BlockCoord other)
    {
        int c = Z.CompareTo(other.Z);
        if (c != 0) return c;
        c = Y.CompareTo(other.Y);
        if (c != 0) return c;
        return X.CompareTo(other.X);
    }
}

/// <summary>
/// Integer coordinate of a 16x16x16 sparse chunk (<see cref="VmapBlockLayer.ChunkSize"/> cells per axis).
/// </summary>
public readonly record struct ChunkCoord(int Cx, int Cy, int Cz) : IComparable<ChunkCoord>
{
    /// <summary>Chunk coordinate containing <paramref name="block"/>, using exact floor division for negatives.</summary>
    public static ChunkCoord FromBlock(BlockCoord block)
        => new(block.X >> VmapBlockLayer.ChunkShift, block.Y >> VmapBlockLayer.ChunkShift, block.Z >> VmapBlockLayer.ChunkShift);

    /// <summary>Chunk coordinate containing block <c>(x, y, z)</c>.</summary>
    public static ChunkCoord FromBlock(int x, int y, int z)
        => new(x >> VmapBlockLayer.ChunkShift, y >> VmapBlockLayer.ChunkShift, z >> VmapBlockLayer.ChunkShift);

    /// <summary>Minimum block coordinate inside this chunk.</summary>
    public BlockCoord MinBlock => new(
        Cx << VmapBlockLayer.ChunkShift,
        Cy << VmapBlockLayer.ChunkShift,
        Cz << VmapBlockLayer.ChunkShift);

    public int CompareTo(ChunkCoord other)
    {
        int c = Cx.CompareTo(other.Cx);
        if (c != 0) return c;
        c = Cy.CompareTo(other.Cy);
        if (c != 0) return c;
        return Cz.CompareTo(other.Cz);
    }
}

/// <summary>
/// Result of an exact 3D DDA voxel raycast (<see cref="VmapBlockLayer.Raycast"/>).
/// </summary>
public readonly record struct BlockRaycastHit(
    bool Hit,
    BlockCoord Cell,
    BlockCoord PlaceCell,
    Vector3 FaceNormal,
    BlockCoord NormalOffset,
    float Distance,
    Vector3 HitPoint,
    BlockCell Block)
{
    public static readonly BlockRaycastHit Miss = default;
}

/// <summary>
/// One sparse 16x16x16 chunk of blocks (4096 cells).
/// <see cref="ChunkVersion"/> increments ONLY when a cell inside THIS chunk mutates;
/// <see cref="AdjacencyVersion"/> also bumps when a neighbour chunk's touching boundary cell changes so
/// greedy cross-chunk face culling stays seamless without falsely claiming this chunk's own cells mutated.
/// </summary>
public sealed class VmapBlockChunk
{
    public const int Size = VmapBlockLayer.ChunkSize;
    public const int CellCount = Size * Size * Size;

    private readonly BlockCell[] _cells = new BlockCell[CellCount];

    public VmapBlockChunk(ChunkCoord coord, uint incarnation = 1)
    {
        Coord = coord;
        Incarnation = incarnation;
    }

    /// <summary>Chunk grid coordinate.</summary>
    public ChunkCoord Coord { get; }

    /// <summary>Unique per-layer incarnation assigned when this chunk was created (distinguishes a chunk that
    /// was emptied/pruned and later recreated at the same coordinate from an earlier chunk with version 1).</summary>
    public uint Incarnation { get; }

    /// <summary>Combined monotonic identity + mutation stamp for incremental collision synchronization.</summary>
    public ulong ChunkStamp => ((ulong)Incarnation << 32) | ChunkVersion;

    /// <summary>Number of non-empty cells currently stored in this chunk.</summary>
    public int NonEmptyCount { get; private set; }

    /// <summary>True when all 4096 cells are empty.</summary>
    public bool IsEmpty => NonEmptyCount == 0;

    /// <summary>
    /// Monotonic version counter that increments ONLY when a cell inside THIS chunk changes.
    /// Untouched chunks retain their version across edits elsewhere in the map.
    /// </summary>
    public uint ChunkVersion { get; private set; }

    /// <summary>
    /// Combined render-mesh version bumped both when this chunk mutates and when a boundary cell in an
    /// immediately adjacent chunk mutates (for cross-chunk greedy face culling).
    /// </summary>
    public uint MeshVersion { get; private set; }

    /// <summary>Read-only span over all 4096 cells in linear <c>(lz &lt;&lt; 8) | (ly &lt;&lt; 4) | lx</c> order.</summary>
    public ReadOnlySpan<BlockCell> Cells => _cells;

    /// <summary>Linear cell index for local coordinates <c>lx, ly, lz</c> in <c>0..15</c>.</summary>
    public static int LinearIndex(int lx, int ly, int lz) => (lz << 8) | (ly << 4) | lx;

    /// <summary>Decompose a linear index <c>0..4095</c> back into local <c>(lx, ly, lz)</c>.</summary>
    public static void FromLinearIndex(int index, out int lx, out int ly, out int lz)
    {
        lx = index & 15;
        ly = (index >> 4) & 15;
        lz = (index >> 8) & 15;
    }

    /// <summary>Read cell at local coordinates <c>0..15</c>.</summary>
    public BlockCell GetLocal(int lx, int ly, int lz) => _cells[LinearIndex(lx, ly, lz)];

    /// <summary>Read cell at linear index <c>0..4095</c>.</summary>
    public BlockCell GetByIndex(int index) => _cells[index];

    /// <summary>
    /// Write cell at local coordinates <c>0..15</c>. Returns true when the cell actually changed, updating
    /// <see cref="NonEmptyCount"/>, <see cref="ChunkVersion"/>, and <see cref="MeshVersion"/>.
    /// </summary>
    internal bool SetLocal(int lx, int ly, int lz, BlockCell cell)
    {
        int idx = LinearIndex(lx, ly, lz);
        BlockCell prev = _cells[idx];
        if (prev == cell)
            return false;

        bool wasEmpty = prev.IsEmpty;
        bool nowEmpty = cell.IsEmpty;
        _cells[idx] = cell;

        if (wasEmpty && !nowEmpty)
            NonEmptyCount++;
        else if (!wasEmpty && nowEmpty)
            NonEmptyCount--;

        ChunkVersion++;
        MeshVersion++;
        return true;
    }

    /// <summary>Bump <see cref="MeshVersion"/> only (without bumping <see cref="ChunkVersion"/>) when a neighbour border changes.</summary>
    internal void NotifyNeighborBorderChanged() => MeshVersion++;

    /// <summary>Deep copy of this chunk's cells and counters.</summary>
    public VmapBlockChunk Clone()
    {
        var copy = new VmapBlockChunk(Coord, Incarnation)
        {
            NonEmptyCount = NonEmptyCount,
            ChunkVersion = ChunkVersion,
            MeshVersion = MeshVersion,
        };
        Array.Copy(_cells, copy._cells, CellCount);
        return copy;
    }
}

/// <summary>
/// Sparse 16x16x16 chunked block layer owned directly by <see cref="VmapDocument"/> (backlog K1, decision O2-A).
///
/// Stored natively inside <c>.vmap</c> with zero entity cap, and versioned via <see cref="BlockVersion"/>
/// completely independently of brush <c>GeometryVersion</c> so placing or breaking blocks re-meshes and
/// re-collides ONLY the touched chunk(s) in microseconds instead of triggering a full map rebuild.
/// </summary>
public sealed class VmapBlockLayer
{
    public const int ChunkSize = 16;
    public const int ChunkShift = 4;
    public const int ChunkMask = ChunkSize - 1;
    public const int DefaultBlockSize = 32;

    private readonly List<string> _palette = new() { string.Empty };
    private readonly Dictionary<string, ushort> _paletteLookup = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ChunkCoord, VmapBlockChunk> _chunks = new();
    private readonly HashSet<ChunkCoord> _dirtyChunks = new();

    /// <summary>
    /// World size in Quake units of one cubic block cell. Supports <c>16</c>, <c>32</c> (default), or <c>64</c>
    /// (backlog K8).
    /// </summary>
    public int BlockSize { get; private set; } = DefaultBlockSize;

    /// <summary>
    /// Palette of block material ids/names. Index <c>0</c> is always empty string (air); indices <c>1..N</c>
    /// map to material ids or texture paths.
    /// </summary>
    public IReadOnlyList<string> Palette => _palette;

    /// <summary>Sparse dictionary of currently non-empty 16^3 chunks.</summary>
    public IReadOnlyDictionary<ChunkCoord, VmapBlockChunk> Chunks => _chunks;

    /// <summary>Total number of non-empty blocks across all chunks.</summary>
    public int TotalBlockCount { get; private set; }

    /// <summary>True when the layer contains zero blocks.</summary>
    public bool IsEmpty => TotalBlockCount == 0;

    /// <summary>
    /// Monotonic version counter bumped on every block or block-size mutation — strictly SEPARATE from brush
    /// <c>GeometryVersion</c> so block edits never trigger a brush world rebuild.
    /// </summary>
    public uint BlockVersion { get; private set; }

    /// <summary>
    /// Chunks dirtied since the last <see cref="ClearDirtyChunks"/> / <see cref="ConsumeDirtyChunks"/> call,
    /// including removed chunks and neighbouring chunks touched across a chunk boundary.
    /// </summary>
    public IReadOnlySet<ChunkCoord> DirtyChunks => _dirtyChunks;

    /// <summary>True when <paramref name="blockSize"/> is one of the supported sizes (16, 32, or 64).</summary>
    public static bool IsValidBlockSize(int blockSize) => blockSize is 16 or 32 or 64;

    /// <summary>
    /// Change <see cref="BlockSize"/> (must be 16, 32, or 64). Marks every occupied chunk dirty and bumps
    /// <see cref="BlockVersion"/>. Returns false when invalid or unchanged.
    /// </summary>
    public bool SetBlockSize(int blockSize)
    {
        if (!IsValidBlockSize(blockSize) || BlockSize == blockSize)
            return false;

        BlockSize = blockSize;
        foreach (KeyValuePair<ChunkCoord, VmapBlockChunk> kv in _chunks)
        {
            _dirtyChunks.Add(kv.Key);
            kv.Value.NotifyNeighborBorderChanged();
        }
        BlockVersion++;
        return true;
    }

    /// <summary>
    /// Intern a material id/texture name into <see cref="Palette"/>, returning its non-zero index
    /// (or <c>0</c> for null/empty air).
    /// </summary>
    public ushort InternMaterial(string? material)
    {
        if (string.IsNullOrWhiteSpace(material))
            return 0;

        string trimmed = material.Trim();
        if (_paletteLookup.TryGetValue(trimmed, out ushort existing))
            return existing;

        if (_palette.Count >= ushort.MaxValue)
            throw new InvalidOperationException("Block material palette exceeded maximum capacity (65534 entries).");

        ushort index = (ushort)_palette.Count;
        _palette.Add(trimmed);
        _paletteLookup[trimmed] = index;
        return index;
    }

    /// <summary>Resolve palette index <paramref name="materialIndex"/> back to its material id/name (empty for air).</summary>
    public string GetMaterialName(ushort materialIndex)
        => materialIndex > 0 && materialIndex < _palette.Count ? _palette[materialIndex] : string.Empty;

    /// <summary>Look up a chunk if it currently exists (has at least one non-empty cell).</summary>
    public bool TryGetChunk(ChunkCoord coord, out VmapBlockChunk chunk)
        => _chunks.TryGetValue(coord, out chunk!);

    /// <summary>Read the block cell at grid coordinate <c>(x, y, z)</c>, returning <see cref="BlockCell.Empty"/> when absent.</summary>
    public BlockCell GetCell(int x, int y, int z)
    {
        var cc = ChunkCoord.FromBlock(x, y, z);
        if (!_chunks.TryGetValue(cc, out VmapBlockChunk? chunk))
            return BlockCell.Empty;
        return chunk.GetLocal(x & ChunkMask, y & ChunkMask, z & ChunkMask);
    }

    /// <inheritdoc cref="GetCell(int, int, int)"/>
    public BlockCell GetCell(BlockCoord coord) => GetCell(coord.X, coord.Y, coord.Z);

    /// <summary>Read a palette-independent snapshot of the cell at <paramref name="coord"/>.</summary>
    public BlockCellSnapshot GetSnapshot(BlockCoord coord)
    {
        BlockCell cell = GetCell(coord);
        if (cell.IsEmpty)
            return BlockCellSnapshot.Empty;
        return new BlockCellSnapshot(GetMaterialName(cell.MaterialIndex), cell.Shape, cell.Rotation, cell.Flags);
    }

    /// <summary>
    /// Set the cell at <c>(x, y, z)</c>. Allocates the sparse chunk on demand, prunes it when it becomes
    /// empty, updates <see cref="TotalBlockCount"/>, bumps <see cref="BlockVersion"/>, and marks the chunk
    /// (plus any adjacent boundary neighbour chunks) in <see cref="DirtyChunks"/>.
    /// Returns true if the cell actually changed.
    /// </summary>
    public bool SetCell(int x, int y, int z, BlockCell cell)
    {
        if (!cell.IsEmpty && cell.MaterialIndex >= _palette.Count)
            throw new ArgumentOutOfRangeException(nameof(cell), $"MaterialIndex {cell.MaterialIndex} is not in palette (count {_palette.Count}).");

        if (!SetCellInternal(x, y, z, cell))
            return false;

        BlockVersion++;
        return true;
    }

    /// <inheritdoc cref="SetCell(int, int, int, BlockCell)"/>
    public bool SetCell(BlockCoord coord, BlockCell cell) => SetCell(coord.X, coord.Y, coord.Z, cell);

    /// <summary>Set a cell by material name (empty/null clears the cell).</summary>
    public bool SetCell(BlockCoord coord, string? material, BlockShape shape = BlockShape.Block, byte rotation = 0, byte flags = 0)
    {
        ushort matIdx = InternMaterial(material);
        return SetCell(coord.X, coord.Y, coord.Z, matIdx == 0 ? BlockCell.Empty : new BlockCell(matIdx, shape, rotation, flags));
    }

    /// <summary>Apply a palette-independent cell snapshot at <paramref name="coord"/>.</summary>
    public bool SetSnapshot(BlockCoord coord, BlockCellSnapshot snapshot)
        => SetCell(coord, snapshot.Material, snapshot.Shape, snapshot.Rotation, snapshot.Flags);

    /// <summary>
    /// Internal batch setter: applies a single cell mutation without bumping <see cref="BlockVersion"/>
    /// until the caller finishes the batch and calls <see cref="BumpBlockVersion"/>.
    /// </summary>
    internal bool SetCellInternal(int x, int y, int z, BlockCell cell)
    {
        var cc = ChunkCoord.FromBlock(x, y, z);
        int lx = x & ChunkMask;
        int ly = y & ChunkMask;
        int lz = z & ChunkMask;

        if (!_chunks.TryGetValue(cc, out VmapBlockChunk? chunk))
        {
            if (cell.IsEmpty)
                return false;
            chunk = new VmapBlockChunk(cc, _nextChunkIncarnation++);
            if (_nextChunkIncarnation == 0) _nextChunkIncarnation = 1;
            _chunks[cc] = chunk;
        }

        int prevCount = chunk.NonEmptyCount;
        if (!chunk.SetLocal(lx, ly, lz, cell))
            return false;

        TotalBlockCount += chunk.NonEmptyCount - prevCount;
        if (chunk.IsEmpty)
            _chunks.Remove(cc);

        _dirtyChunks.Add(cc);
        MarkBoundaryNeighbors(cc, lx, ly, lz);
        return true;
    }

    internal void BumpBlockVersion() => BlockVersion++;

    private void MarkBoundaryNeighbors(ChunkCoord cc, int lx, int ly, int lz)
    {
        if (lx == 0) MarkNeighbor(new ChunkCoord(cc.Cx - 1, cc.Cy, cc.Cz));
        else if (lx == ChunkMask) MarkNeighbor(new ChunkCoord(cc.Cx + 1, cc.Cy, cc.Cz));

        if (ly == 0) MarkNeighbor(new ChunkCoord(cc.Cx, cc.Cy - 1, cc.Cz));
        else if (ly == ChunkMask) MarkNeighbor(new ChunkCoord(cc.Cx, cc.Cy + 1, cc.Cz));

        if (lz == 0) MarkNeighbor(new ChunkCoord(cc.Cx, cc.Cy, cc.Cz - 1));
        else if (lz == ChunkMask) MarkNeighbor(new ChunkCoord(cc.Cx, cc.Cy, cc.Cz + 1));
    }

    private void MarkNeighbor(ChunkCoord neighbor)
    {
        _dirtyChunks.Add(neighbor);
        if (_chunks.TryGetValue(neighbor, out VmapBlockChunk? chunk))
            chunk.NotifyNeighborBorderChanged();
    }

    /// <summary>Return and clear all currently dirty chunks.</summary>
    public HashSet<ChunkCoord> ConsumeDirtyChunks()
    {
        var copy = new HashSet<ChunkCoord>(_dirtyChunks);
        _dirtyChunks.Clear();
        return copy;
    }

    /// <summary>Clear the dirty-chunk set after synchronizing consumers.</summary>
    public void ClearDirtyChunks() => _dirtyChunks.Clear();

    /// <summary>Mark all currently occupied chunks dirty (e.g. after loading or changing lighting mode).</summary>
    public void MarkAllChunksDirty()
    {
        foreach (ChunkCoord cc in _chunks.Keys)
            _dirtyChunks.Add(cc);
    }

    /// <summary>Clear all chunks, reset palette to air-only, and mark any previously occupied chunks dirty.</summary>
    public void Clear()
    {
        if (_chunks.Count == 0 && _palette.Count <= 1)
            return;
        foreach (ChunkCoord cc in _chunks.Keys)
            _dirtyChunks.Add(cc);
        _chunks.Clear();
        _palette.Clear();
        _palette.Add(string.Empty);
        _paletteLookup.Clear();
        TotalBlockCount = 0;
        BlockVersion++;
    }

    /// <summary>Reset block size directly during deserialization without marking dirty chunks.</summary>
    internal void LoadBlockSize(int blockSize)
    {
        if (!IsValidBlockSize(blockSize))
            throw new ArgumentOutOfRangeException(nameof(blockSize), $"BlockSize must be 16, 32, or 64 (got {blockSize}).");
        BlockSize = blockSize;
    }

    // =============================================================================================
    //  Coordinate conversions & bounds
    // =============================================================================================

    /// <summary>Convert a Quake-space world position to its containing <see cref="BlockCoord"/>.</summary>
    public BlockCoord WorldToCell(Vector3 worldPos)
    {
        float inv = 1f / BlockSize;
        return new BlockCoord(
            (int)MathF.Floor(worldPos.X * inv),
            (int)MathF.Floor(worldPos.Y * inv),
            (int)MathF.Floor(worldPos.Z * inv));
    }

    /// <summary>Minimum Quake-space world corner of <paramref name="coord"/>.</summary>
    public Vector3 CellToWorldMin(BlockCoord coord)
        => new(coord.X * (float)BlockSize, coord.Y * (float)BlockSize, coord.Z * (float)BlockSize);

    /// <summary>Maximum Quake-space world corner of <paramref name="coord"/>.</summary>
    public Vector3 CellToWorldMax(BlockCoord coord)
        => new((coord.X + 1) * (float)BlockSize, (coord.Y + 1) * (float)BlockSize, (coord.Z + 1) * (float)BlockSize);

    /// <summary>World-space centre of <paramref name="coord"/>.</summary>
    public Vector3 CellToWorldCenter(BlockCoord coord)
        => new((coord.X + 0.5f) * BlockSize, (coord.Y + 0.5f) * BlockSize, (coord.Z + 0.5f) * BlockSize);

    /// <summary>
    /// Compute the conservative Quake-space AABB enclosing all occupied chunks (tight over occupied blocks).
    /// Returns false when the layer has no blocks.
    /// </summary>
    public bool TryGetWorldBounds(out Vector3 mins, out Vector3 maxs)
    {
        if (TotalBlockCount == 0 || _chunks.Count == 0)
        {
            mins = Vector3.Zero;
            maxs = Vector3.Zero;
            return false;
        }

        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;

        foreach (VmapBlockChunk chunk in _chunks.Values)
        {
            BlockCoord baseCoord = chunk.Coord.MinBlock;
            ReadOnlySpan<BlockCell> cells = chunk.Cells;
            for (int i = 0; i < cells.Length; i++)
            {
                if (cells[i].IsEmpty)
                    continue;
                VmapBlockChunk.FromLinearIndex(i, out int lx, out int ly, out int lz);
                int gx = baseCoord.X + lx;
                int gy = baseCoord.Y + ly;
                int gz = baseCoord.Z + lz;
                if (gx < minX) minX = gx;
                if (gy < minY) minY = gy;
                if (gz < minZ) minZ = gz;
                if (gx > maxX) maxX = gx;
                if (gy > maxY) maxY = gy;
                if (gz > maxZ) maxZ = gz;
            }
        }

        if (minX > maxX)
        {
            mins = Vector3.Zero;
            maxs = Vector3.Zero;
            return false;
        }

        mins = new Vector3(minX * (float)BlockSize, minY * (float)BlockSize, minZ * (float)BlockSize);
        maxs = new Vector3((maxX + 1) * (float)BlockSize, (maxY + 1) * (float)BlockSize, (maxZ + 1) * (float)BlockSize);
        return true;
    }

    // =============================================================================================
    //  Exact 3D DDA voxel raycast (Amanatides & Woo)
    // =============================================================================================

    /// <summary>
    /// Cast a ray through the block grid using exact 3D DDA traversal (Amanatides &amp; Woo).
    /// Returns the first non-empty <see cref="BlockCoord"/> hit within <paramref name="maxDistance"/> Quake
    /// units, the outward hit face normal, and the adjacent <see cref="BlockRaycastHit.PlaceCell"/>.
    /// </summary>
    public BlockRaycastHit Raycast(Vector3 origin, Vector3 direction, float maxDistance)
    {
        if (TotalBlockCount == 0 || maxDistance <= 0f)
            return BlockRaycastHit.Miss;

        float dirLenSq = direction.LengthSquared();
        if (dirLenSq < 1e-12f || !float.IsFinite(dirLenSq))
            return BlockRaycastHit.Miss;

        Vector3 dir = direction / MathF.Sqrt(dirLenSq);
        float invSize = 1f / BlockSize;

        // Coarse AABB clip against occupied world bounds so rays starting far away from the build
        // skip empty space cleanly without stepping thousands of air cells.
        if (!TryGetChunkEnvelopeBounds(out Vector3 envMin, out Vector3 envMax))
            return BlockRaycastHit.Miss;

        if (!IntersectRayAabb(origin, dir, envMin, envMax, maxDistance, out float tEnter, out float tExit))
            return BlockRaycastHit.Miss;

        // Back up by half a cell before the envelope entry so the DDA enters the first occupied block
        // across its true face plane and computes the exact face normal.
        float startT = MathF.Max(0f, tEnter - BlockSize * 0.5f);
        float endT = MathF.Min(maxDistance, tExit + BlockSize * 0.5f);
        Vector3 startPos = origin + dir * startT;

        float gx = startPos.X * invSize;
        float gy = startPos.Y * invSize;
        float gz = startPos.Z * invSize;

        int x = (int)MathF.Floor(gx);
        int y = (int)MathF.Floor(gy);
        int z = (int)MathF.Floor(gz);

        // Check starting cell (if ray began already inside a block).
        BlockCell startCell = GetCell(x, y, z);
        if (!startCell.IsEmpty)
        {
            BlockCoord hitCoord = new(x, y, z);
            BlockCoord normalOffset = DominantReverseAxis(dir);
            var faceNormal = new Vector3(normalOffset.X, normalOffset.Y, normalOffset.Z);
            return new BlockRaycastHit(
                Hit: true,
                Cell: hitCoord,
                PlaceCell: hitCoord + normalOffset,
                FaceNormal: faceNormal,
                NormalOffset: normalOffset,
                Distance: startT,
                HitPoint: startPos,
                Block: startCell);
        }

        int stepX = dir.X > 0f ? 1 : (dir.X < 0f ? -1 : 0);
        int stepY = dir.Y > 0f ? 1 : (dir.Y < 0f ? -1 : 0);
        int stepZ = dir.Z > 0f ? 1 : (dir.Z < 0f ? -1 : 0);

        float tDeltaX = stepX != 0 ? MathF.Abs(BlockSize / dir.X) : float.PositiveInfinity;
        float tDeltaY = stepY != 0 ? MathF.Abs(BlockSize / dir.Y) : float.PositiveInfinity;
        float tDeltaZ = stepZ != 0 ? MathF.Abs(BlockSize / dir.Z) : float.PositiveInfinity;

        float tMaxX = stepX > 0
            ? ((x + 1) * BlockSize - startPos.X) / dir.X
            : stepX < 0
                ? (x * BlockSize - startPos.X) / dir.X
                : float.PositiveInfinity;

        float tMaxY = stepY > 0
            ? ((y + 1) * BlockSize - startPos.Y) / dir.Y
            : stepY < 0
                ? (y * BlockSize - startPos.Y) / dir.Y
                : float.PositiveInfinity;

        float tMaxZ = stepZ > 0
            ? ((z + 1) * BlockSize - startPos.Z) / dir.Z
            : stepZ < 0
                ? (z * BlockSize - startPos.Z) / dir.Z
                : float.PositiveInfinity;

        float remaining = endT - startT;
        float traveled = 0f;

        // Hard iteration guard proportional to ray length in cells so degenerate floats can never loop forever.
        int maxSteps = Math.Clamp((int)MathF.Ceiling(remaining * invSize * 3f) + 16, 16, 131_072);

        for (int step = 0; step < maxSteps; step++)
        {
            BlockCoord normalOffset;
            if (tMaxX <= tMaxY && tMaxX <= tMaxZ)
            {
                traveled = tMaxX;
                if (traveled > remaining)
                    break;
                x += stepX;
                tMaxX += tDeltaX;
                normalOffset = new BlockCoord(-stepX, 0, 0);
            }
            else if (tMaxY <= tMaxZ)
            {
                traveled = tMaxY;
                if (traveled > remaining)
                    break;
                y += stepY;
                tMaxY += tDeltaY;
                normalOffset = new BlockCoord(0, -stepY, 0);
            }
            else
            {
                traveled = tMaxZ;
                if (traveled > remaining)
                    break;
                z += stepZ;
                tMaxZ += tDeltaZ;
                normalOffset = new BlockCoord(0, 0, -stepZ);
            }

            float totalDist = startT + traveled;
            if (totalDist > maxDistance)
                break;

            BlockCell cell = GetCell(x, y, z);
            if (!cell.IsEmpty)
            {
                var hitCoord = new BlockCoord(x, y, z);
                var faceNormal = new Vector3(normalOffset.X, normalOffset.Y, normalOffset.Z);
                return new BlockRaycastHit(
                    Hit: true,
                    Cell: hitCoord,
                    PlaceCell: hitCoord + normalOffset,
                    FaceNormal: faceNormal,
                    NormalOffset: normalOffset,
                    Distance: totalDist,
                    HitPoint: origin + dir * totalDist,
                    Block: cell);
            }
        }

        return BlockRaycastHit.Miss;
    }

    private bool TryGetChunkEnvelopeBounds(out Vector3 mins, out Vector3 maxs)
    {
        if (_chunks.Count == 0)
        {
            mins = Vector3.Zero;
            maxs = Vector3.Zero;
            return false;
        }

        int minCx = int.MaxValue, minCy = int.MaxValue, minCz = int.MaxValue;
        int maxCx = int.MinValue, maxCy = int.MinValue, maxCz = int.MinValue;
        foreach (ChunkCoord cc in _chunks.Keys)
        {
            if (cc.Cx < minCx) minCx = cc.Cx;
            if (cc.Cy < minCy) minCy = cc.Cy;
            if (cc.Cz < minCz) minCz = cc.Cz;
            if (cc.Cx > maxCx) maxCx = cc.Cx;
            if (cc.Cy > maxCy) maxCy = cc.Cy;
            if (cc.Cz > maxCz) maxCz = cc.Cz;
        }

        float chunkWorld = ChunkSize * (float)BlockSize;
        mins = new Vector3(minCx * chunkWorld, minCy * chunkWorld, minCz * chunkWorld);
        maxs = new Vector3((maxCx + 1) * chunkWorld, (maxCy + 1) * chunkWorld, (maxCz + 1) * chunkWorld);
        return true;
    }

    private static bool IntersectRayAabb(
        Vector3 origin, Vector3 dir, Vector3 mins, Vector3 maxs, float maxDist, out float tEnter, out float tExit)
    {
        tEnter = 0f;
        tExit = maxDist;

        for (int axis = 0; axis < 3; axis++)
        {
            float o = axis == 0 ? origin.X : axis == 1 ? origin.Y : origin.Z;
            float d = axis == 0 ? dir.X : axis == 1 ? dir.Y : dir.Z;
            float lo = axis == 0 ? mins.X : axis == 1 ? mins.Y : mins.Z;
            float hi = axis == 0 ? maxs.X : axis == 1 ? maxs.Y : maxs.Z;

            if (MathF.Abs(d) < 1e-12f)
            {
                if (o < lo || o > hi)
                    return false;
                continue;
            }

            float invD = 1f / d;
            float t0 = (lo - o) * invD;
            float t1 = (hi - o) * invD;
            if (t0 > t1)
                (t0, t1) = (t1, t0);

            if (t0 > tEnter) tEnter = t0;
            if (t1 < tExit) tExit = t1;
            if (tEnter > tExit)
                return false;
        }

        return true;
    }

    private static BlockCoord DominantReverseAxis(Vector3 dir)
    {
        float ax = MathF.Abs(dir.X), ay = MathF.Abs(dir.Y), az = MathF.Abs(dir.Z);
        if (ax >= ay && ax >= az)
            return new BlockCoord(dir.X >= 0f ? -1 : 1, 0, 0);
        if (ay >= az)
            return new BlockCoord(0, dir.Y >= 0f ? -1 : 1, 0);
        return new BlockCoord(0, 0, dir.Z >= 0f ? -1 : 1);
    }

    private uint _nextChunkIncarnation = 1;

    /// <summary>Deep copy of the block layer (chunks, palette, block size, and version).</summary>
    public VmapBlockLayer Clone()
    {
        var copy = new VmapBlockLayer
        {
            BlockSize = BlockSize,
            TotalBlockCount = TotalBlockCount,
            BlockVersion = BlockVersion,
            _nextChunkIncarnation = _nextChunkIncarnation,
        };
        copy._palette.Clear();
        copy._palette.AddRange(_palette);
        foreach (KeyValuePair<string, ushort> kv in _paletteLookup)
            copy._paletteLookup[kv.Key] = kv.Value;
        foreach (KeyValuePair<ChunkCoord, VmapBlockChunk> kv in _chunks)
            copy._chunks[kv.Key] = kv.Value.Clone();
        return copy;
    }
}
