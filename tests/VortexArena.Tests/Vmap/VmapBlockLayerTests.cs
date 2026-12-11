using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Formats;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Vmap;

/// <summary>
/// Comprehensive tests for Phase 3 Blocks Core:
/// <list type="bullet">
///   <item><b>K1:</b> sparse 16^3 chunk layer, <see cref="BlockMaterialCatalog"/>, deterministic text save/load
///         (byte-identical when empty), undoable &amp; wire-replicable ops (<c>blkset</c>/<c>blkfill</c>/
///         <c>blkrep</c>/<c>blksize</c>/<c>blkbatch</c>), <c>GeometryVersion</c> isolation, and 3D DDA raycast.</item>
///   <item><b>K2:</b> 2D greedy quad merging, cross-chunk face culling, dirty-chunk &amp; per-chunk version
///         tracking, and per-chunk collision swap.</item>
///   <item><b>K3:</b> all 6 <see cref="BlockShape"/> kinds across all 4 rotations (plus inverted flag) in both
///         meshing (strict Q3/Godot clockwise winding) and physics collision (<see cref="TraceService"/>).</item>
///   <item><b>K7:</b> 3D greedy <see cref="ConvertBlocksToBrushesOp"/> (atomic undo/redo + wire) and
///         <see cref="VmapBlockConvert.ExtractBlockSemanticRegions"/> for Phase 4's decorator.</item>
/// </list>
/// </summary>
public class VmapBlockLayerTests
{
    private static VmapBrush MakeBoxBrush(Vector3 mins, Vector3 maxs, int id = 1, string material = "textures/exx/base_wall01")
    {
        var b = new VmapBrush { Id = id, ContentFlags = 1 };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
        });
        Face(new Vector3(1, 0, 0), maxs.X);
        Face(new Vector3(-1, 0, 0), -mins.X);
        Face(new Vector3(0, 1, 0), maxs.Y);
        Face(new Vector3(0, -1, 0), -mins.Y);
        Face(new Vector3(0, 0, 1), maxs.Z);
        Face(new Vector3(0, 0, -1), -mins.Z);
        return b;
    }

    // =========================================================================
    //  K1 — Catalog, sparse chunks, coordinate conversions & DDA raycast
    // =========================================================================

    [Fact]
    public void MaterialCatalogCoversEveryBlockMeaningWithValidTexturesAndColors()
    {
        var covered = new HashSet<BlockMeaning>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (BlockMaterialDef def in BlockMaterialCatalog.All)
        {
            Assert.True(def.CatalogId > 0);
            Assert.False(string.IsNullOrWhiteSpace(def.Id));
            Assert.True(ids.Add(def.Id), $"Duplicate block catalog id '{def.Id}'.");
            Assert.False(string.IsNullOrWhiteSpace(def.DisplayName));
            Assert.StartsWith("textures/", def.TextureName, StringComparison.OrdinalIgnoreCase);
            Assert.True(def.PreviewRgba != 0);
            Assert.True(BlockMaterialCatalog.TryGet(def.Id, out BlockMaterialDef byId));
            Assert.Equal(def, byId);
            Assert.True(BlockMaterialCatalog.TryGet(def.CatalogId, out BlockMaterialDef byNum));
            Assert.Equal(def, byNum);
            covered.Add(def.Meaning);
        }

        foreach (BlockMeaning meaning in Enum.GetValues<BlockMeaning>())
            Assert.Contains(meaning, covered);

        // Heuristic inference for raw shader paths not explicitly in catalog
        Assert.Equal(BlockMeaning.Window, BlockMaterialCatalog.ResolveMeaning("textures/custom/blue_window01"));
        Assert.Equal(BlockMeaning.Lamp, BlockMaterialCatalog.ResolveMeaning("textures/custom/ceiling_lamp"));
        Assert.Equal(BlockMeaning.Water, BlockMaterialCatalog.ResolveMeaning("textures/liquids/clear_water"));
        Assert.True(BlockMaterialCatalog.IsTranslucent("window"));
        Assert.True(BlockMaterialCatalog.IsLiquid("water"));
        Assert.False(BlockMaterialCatalog.IsTranslucent("brick"));
    }

    [Fact]
    public void SparseChunksHandlePositiveAndNegativeCoordsAndPruneWhenEmpty()
    {
        var layer = new VmapBlockLayer();
        ushort brick = layer.InternMaterial("brick");
        Assert.Equal(1, brick);

        // Place in 3 distinct chunks including negative coordinates (-1 -> chunk -1, -17 -> chunk -2)
        Assert.True(layer.SetCell(new BlockCoord(0, 0, 0), new BlockCell(brick)));
        Assert.True(layer.SetCell(new BlockCoord(-1, -16, -1), new BlockCell(brick)));
        Assert.True(layer.SetCell(new BlockCoord(-17, 16, 32), new BlockCell(brick)));

        Assert.Equal(3, layer.TotalBlockCount);
        Assert.Equal(3, layer.Chunks.Count);
        Assert.True(layer.Chunks.ContainsKey(new ChunkCoord(0, 0, 0)));
        Assert.True(layer.Chunks.ContainsKey(new ChunkCoord(-1, -1, -1)));
        Assert.True(layer.Chunks.ContainsKey(new ChunkCoord(-2, 1, 2)));

        // Setting identical cell is a no-op
        uint verBefore = layer.BlockVersion;
        Assert.False(layer.SetCell(new BlockCoord(0, 0, 0), new BlockCell(brick)));
        Assert.Equal(verBefore, layer.BlockVersion);

        // Coordinate round-trip
        var negCoord = new BlockCoord(-17, 16, 32);
        Vector3 min = layer.CellToWorldMin(negCoord);
        Assert.Equal(new Vector3(-17 * 32f, 16 * 32f, 32 * 32f), min);
        Assert.Equal(negCoord, layer.WorldToCell(min + new Vector3(1f, 1f, 1f)));
        Assert.Equal(negCoord, layer.WorldToCell(layer.CellToWorldCenter(negCoord)));

        // Breaking the only block in chunk (-1,-1,-1) prunes that chunk
        Assert.True(layer.SetCell(new BlockCoord(-1, -16, -1), BlockCell.Empty));
        Assert.Equal(2, layer.TotalBlockCount);
        Assert.Equal(2, layer.Chunks.Count);
        Assert.False(layer.Chunks.ContainsKey(new ChunkCoord(-1, -1, -1)));
        Assert.Contains(new ChunkCoord(-1, -1, -1), layer.DirtyChunks);
    }

    [Fact]
    public void ChunkVersionBumpsOnlyOnMutatedChunkWhileBorderEditsDirtyNeighborMesh()
    {
        var layer = new VmapBlockLayer();
        ushort stone = layer.InternMaterial("stone");

        layer.SetCell(new BlockCoord(5, 5, 5), new BlockCell(stone));
        layer.SetCell(new BlockCoord(16, 5, 5), new BlockCell(stone));
        layer.ClearDirtyChunks();

        VmapBlockChunk c0 = layer.Chunks[new ChunkCoord(0, 0, 0)];
        VmapBlockChunk c1 = layer.Chunks[new ChunkCoord(1, 0, 0)];
        uint c0Ver = c0.ChunkVersion;
        uint c1Ver = c1.ChunkVersion;
        uint c1Mesh = c1.MeshVersion;

        // Interior mutation in chunk 0: dirties ONLY chunk 0, leaves chunk 1 untouched
        layer.SetCell(new BlockCoord(6, 5, 5), new BlockCell(stone));
        Assert.Equal(c0Ver + 1, c0.ChunkVersion);
        Assert.Equal(c1Ver, c1.ChunkVersion);
        Assert.Equal(c1Mesh, c1.MeshVersion);
        Assert.Single(layer.DirtyChunks);
        Assert.Contains(new ChunkCoord(0, 0, 0), layer.DirtyChunks);
        layer.ClearDirtyChunks();

        // Boundary mutation at x=15 (chunk 0 touching chunk 1):
        // chunk 0 ChunkVersion bumps; chunk 1 ChunkVersion does NOT bump,
        // but chunk 1 IS marked in DirtyChunks and its MeshVersion bumps for cross-chunk face culling.
        layer.SetCell(new BlockCoord(15, 5, 5), new BlockCell(stone));
        Assert.Equal(c0Ver + 2, c0.ChunkVersion);
        Assert.Equal(c1Ver, c1.ChunkVersion);
        Assert.Equal(c1Mesh + 1, c1.MeshVersion);
        Assert.Contains(new ChunkCoord(0, 0, 0), layer.DirtyChunks);
        Assert.Contains(new ChunkCoord(1, 0, 0), layer.DirtyChunks);
    }

    [Fact]
    public void VmapTextOmitsBlocksWhenEmptyAndRoundTripsDeterministicallyWhenPopulated()
    {
        // 1. Empty block layer produces ZERO extra bytes vs blockless map
        var blockless = new VmapDocument { Manifest = { Name = "plain" } };
        blockless.Brushes.Add(MakeBoxBrush(Vector3.Zero, new Vector3(64, 64, 64), 1));
        string plainText = VmapText.Write(blockless);
        Assert.DoesNotContain("blocks {", plainText, StringComparison.Ordinal);

        // Place and remove a block (leaving TotalBlockCount == 0) -> STILL byte-identical!
        blockless.Blocks.SetCell(new BlockCoord(1, 2, 3), "brick");
        blockless.Blocks.SetCell(new BlockCoord(1, 2, 3), string.Empty);
        Assert.Equal(0, blockless.Blocks.TotalBlockCount);
        Assert.Equal(plainText, VmapText.Write(blockless));

        // 2. Populated block layer round-trips every feature (blocksize, negative chunks, all 6 shapes,
        //    all 4 rotations, FlagInverted, and awkward material names with spaces/semicolons)
        var doc = new VmapDocument { Manifest = { Name = "fort" } };
        doc.Brushes.Add(MakeBoxBrush(new Vector3(-128, -128, -32), new Vector3(128, 128, 0), 1));
        Assert.True(doc.Blocks.SetBlockSize(64));

        // Unused palette entry should be compacted away cleanly
        doc.Blocks.InternMaterial("unused_mat");

        doc.Blocks.SetCell(new BlockCoord(0, 0, 0), "brick", BlockShape.Block, 0, 0);
        doc.Blocks.SetCell(new BlockCoord(1, 0, 0), "brick", BlockShape.Block, 0, 0);
        doc.Blocks.SetCell(new BlockCoord(2, 0, 0), "wood", BlockShape.Slab, 1, BlockCell.FlagTopHalf);
        doc.Blocks.SetCell(new BlockCoord(3, 0, 0), "stone", BlockShape.Ramp, 2, 0);
        doc.Blocks.SetCell(new BlockCoord(4, 0, 0), "metal", BlockShape.Stairs, 3, BlockCell.FlagInverted);
        doc.Blocks.SetCell(new BlockCoord(-1, -17, 2), "frame", BlockShape.Pillar, 1, 0);
        doc.Blocks.SetCell(new BlockCoord(16, 0, 0), "textures/custom;set/arch 01", BlockShape.Arch, 2, 0);

        string text1 = VmapText.Write(doc);
        Assert.Contains("blocks {", text1, StringComparison.Ordinal);
        Assert.Contains("blocksize 64", text1, StringComparison.Ordinal);

        VmapDocument back = VmapText.Parse(text1);
        Assert.Equal(64, back.Blocks.BlockSize);
        Assert.Equal(doc.Blocks.TotalBlockCount, back.Blocks.TotalBlockCount);
        Assert.Equal(doc.Blocks.Chunks.Count, back.Blocks.Chunks.Count);

        foreach (BlockCoord c in new[]
                 {
                     new BlockCoord(0, 0, 0),
                     new BlockCoord(1, 0, 0),
                     new BlockCoord(2, 0, 0),
                     new BlockCoord(3, 0, 0),
                     new BlockCoord(4, 0, 0),
                     new BlockCoord(-1, -17, 2),
                     new BlockCoord(16, 0, 0),
                 })
        {
            Assert.Equal(doc.Blocks.GetSnapshot(c), back.Blocks.GetSnapshot(c));
        }

        // Deterministic second write is byte-identical
        string text2 = VmapText.Write(back);
        Assert.Equal(text1, text2);
    }

    [Fact]
    public void VmapTextParsesInlineSemicolonBlocksSyntaxAndRefusesMalformedBlocks()
    {
        string inline = "// vmap 3\nblocks { blocksize 16; palette { 1 \"brick\"; }; chunk 0 0 0 { r 0 3 1; c 4 0 0 1 2 1 0; }; }\n";
        VmapDocument doc = VmapText.Parse(inline);
        Assert.Equal(16, doc.Blocks.BlockSize);
        Assert.Equal(4, doc.Blocks.TotalBlockCount);
        Assert.Equal("brick", doc.Blocks.GetSnapshot(new BlockCoord(0, 0, 0)).Material);
        Assert.Equal(BlockShape.Ramp, doc.Blocks.GetSnapshot(new BlockCoord(4, 0, 0)).Shape);
        Assert.Equal(1, doc.Blocks.GetSnapshot(new BlockCoord(4, 0, 0)).Rotation);

        foreach ((string bad, string expected) in new[]
                 {
                     ("// vmap 3\nblocks {\n  blocksize 24\n}\n", "invalid blocksize"),
                     ("// vmap 3\nblocks {\n  palette { 1 \"brick\" }\n  chunk 0 0 0 {\n    r 4095 2 1\n  }\n}\n", "exceeds chunk bounds"),
                     ("// vmap 3\nblocks {\n  palette { 1 \"brick\" }\n  chunk 0 0 0 {\n    r 0 1 9\n  }\n}\n", "not in the block palette"),
                     ("// vmap 3\nblocks {\n  palette { 1 \"brick\" }\n  chunk 0 0 0 {\n    r 0 1 1 9 0 0\n  }\n}\n", "invalid block shape"),
                     ("// vmap 3\nblocks {\n  blocksize 32\n", "unterminated"),
                 })
        {
            var ex = Assert.Throws<AssetParseException>(() => VmapText.Read(bad));
            Assert.Contains(expected, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("line ", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void BlockOpsUndoRedoAndNeverBumpGeometryVersion()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBoxBrush(new Vector3(0, 0, -32), new Vector3(256, 256, 0), 1));
        var session = new VmapEditSession(doc);
        Assert.Equal(0u, session.GeometryVersion);

        // 1. SetBlockOp
        Assert.True(session.Apply(new SetBlockOp(new BlockCoord(1, 2, 3), "brick", BlockShape.Ramp, rotation: 2)));
        Assert.Equal(0u, session.GeometryVersion);
        Assert.False(session.LastTransitionTouchedBrushes);
        Assert.True(session.LastTransitionTouchedBlocks);
        Assert.False(session.FullRebuildRequired);
        Assert.Empty(session.ConsumeDirtyCells(1024f, out bool full));
        Assert.False(full);
        Assert.Equal(1, doc.Blocks.TotalBlockCount);

        // 2. FillBlocksOp — Solid 4x4x4 = 64 blocks (overlaps (1,2,3)!)
        Assert.True(session.Apply(new FillBlocksOp(
            new BlockCoord(0, 0, 0), new BlockCoord(3, 3, 3), BlockFillMode.Solid, "stone")));
        Assert.Equal(64, doc.Blocks.TotalBlockCount);
        Assert.Equal(0u, session.GeometryVersion);

        // Undo Fill restores exact pre-existing ramp at (1,2,3) and empties the other 63 cells
        Assert.True(session.Undo());
        Assert.Equal(0u, session.GeometryVersion);
        Assert.Equal(1, doc.Blocks.TotalBlockCount);
        BlockCellSnapshot restored = doc.Blocks.GetSnapshot(new BlockCoord(1, 2, 3));
        Assert.Equal("brick", restored.Material);
        Assert.Equal(BlockShape.Ramp, restored.Shape);
        Assert.Equal(2, restored.Rotation);

        // Redo Fill restores all 64 stone blocks
        Assert.True(session.Redo());
        Assert.Equal(0u, session.GeometryVersion);
        Assert.Equal(64, doc.Blocks.TotalBlockCount);
        Assert.Equal("stone", doc.Blocks.GetSnapshot(new BlockCoord(1, 2, 3)).Material);

        // 3. ReplaceBlocksOp (box-bounded, replacing stone with wood)
        Assert.True(session.Apply(new ReplaceBlocksOp(
            "stone", "wood", preserveShape: true,
            cornerA: new BlockCoord(0, 0, 0), cornerB: new BlockCoord(1, 1, 1))));
        Assert.Equal("wood", doc.Blocks.GetSnapshot(new BlockCoord(0, 0, 0)).Material);
        Assert.Equal("stone", doc.Blocks.GetSnapshot(new BlockCoord(3, 3, 3)).Material);
        Assert.Equal(0u, session.GeometryVersion);

        // 4. SetBlockSizeOp
        Assert.True(session.Apply(new SetBlockSizeOp(64)));
        Assert.Equal(64, doc.Blocks.BlockSize);
        Assert.Equal(0u, session.GeometryVersion);
        Assert.False(session.Apply(new SetBlockSizeOp(24))); // invalid size rejected

        // Undo all the way back to empty
        Assert.True(session.Undo()); // block size -> 32
        Assert.Equal(32, doc.Blocks.BlockSize);
        Assert.True(session.Undo()); // replace -> all stone
        Assert.Equal("stone", doc.Blocks.GetSnapshot(new BlockCoord(0, 0, 0)).Material);
        Assert.True(session.Undo()); // fill -> single ramp
        Assert.Equal(1, doc.Blocks.TotalBlockCount);
        Assert.True(session.Undo()); // set -> empty
        Assert.Equal(0, doc.Blocks.TotalBlockCount);
        Assert.Equal(0u, session.GeometryVersion);
    }

    [Theory]
    [InlineData(BlockFillMode.Solid, 64)]
    [InlineData(BlockFillMode.Hollow, 56)]
    [InlineData(BlockFillMode.Frame, 32)]
    public void FillBlocksModesProduceExactBlockCounts(BlockFillMode mode, int expectedCount)
    {
        var doc = new VmapDocument();
        var op = new FillBlocksOp(new BlockCoord(0, 0, 0), new BlockCoord(3, 3, 3), mode, "brick");
        Assert.True(op.Apply(doc));
        Assert.Equal(expectedCount, doc.Blocks.TotalBlockCount);

        if (mode == BlockFillMode.Hollow)
        {
            Assert.True(doc.Blocks.GetCell(1, 1, 1).IsEmpty);
            Assert.True(doc.Blocks.GetCell(2, 2, 2).IsEmpty);
            Assert.False(doc.Blocks.GetCell(0, 1, 1).IsEmpty);
        }
        else if (mode == BlockFillMode.Frame)
        {
            Assert.True(doc.Blocks.GetCell(1, 1, 0).IsEmpty); // face interior empty
            Assert.False(doc.Blocks.GetCell(0, 1, 0).IsEmpty); // edge occupied
            Assert.False(doc.Blocks.GetCell(0, 0, 0).IsEmpty); // corner occupied
        }
    }

    [Fact]
    public void BlockOpsRoundTripThroughVmapOpWireAndRejectMalformedLines()
    {
        IVmapOp[] ops =
        {
            new SetBlockOp(new BlockCoord(-3, 12, 7), "brick", BlockShape.Stairs, rotation: 3, flags: BlockCell.FlagInverted),
            new SetBlockOp(new BlockCoord(1, 2, 3), string.Empty),
            new FillBlocksOp(new BlockCoord(-2, -1, 0), new BlockCoord(4, 5, 6), BlockFillMode.Hollow, "textures/my pack/wall 01", BlockShape.Slab, 1, BlockCell.FlagTopHalf),
            new ReplaceBlocksOp("brick", "stone", BlockShape.Block, 0, 0, preserveShape: true),
            new ReplaceBlocksOp("brick", "wood", BlockShape.Pillar, 2, 0, preserveShape: false, new BlockCoord(0, 0, 0), new BlockCoord(4, 4, 4)),
            new SetBlockSizeOp(64),
            new SetBlocksBatchOp(new[]
            {
                (new BlockCoord(0, 0, 0), new BlockCellSnapshot("brick", BlockShape.Block, 0, 0)),
                (new BlockCoord(1, 0, 0), BlockCellSnapshot.Empty),
            }, blockSize: 32),
            new ConvertBlocksToBrushesOp(new BlockCoord(0, 0, 0), new BlockCoord(3, 3, 1), new[] { 10, 11 }),
        };

        foreach (IVmapOp op in ops)
        {
            string? line = VmapOpWire.Serialize(op);
            Assert.NotNull(line);
            IVmapOp? decoded = VmapOpWire.Deserialize(line!);
            Assert.NotNull(decoded);
            Assert.Equal(op.GetType(), decoded!.GetType());
            Assert.Equal(line, VmapOpWire.Serialize(decoded));
        }

        // Verify malformed / hostile lines safely return null
        foreach (string bad in new[]
                 {
                     "blkset 0 0 0",
                     "blkset 0 0 0 9 0 0 brick",
                     "blkset 0 0 0 0 7 0 brick",
                     "blkfill 0 0 0 1 1 1 9 0 0 0 brick",
                     "blkrep 2 1 0 0 0 brick stone",
                     "blkrep 1 0 0 0",
                     "blksize 24",
                     "blkbatch 32 2147483647 0 0 0 0 0 0 brick",
                     "blkconv 2 2147483647 0 0 0 0",
                 })
        {
            Assert.Null(VmapOpWire.Deserialize(bad));
        }
    }

    [Fact]
    public void DdaVoxelRaycastHitsExactCellAndFaceNormalFromAllSixDirections()
    {
        var layer = new VmapBlockLayer(); // BlockSize = 32
        var target = new BlockCoord(-2, 3, 1);
        layer.SetCell(target, "brick");
        Vector3 center = layer.CellToWorldCenter(target);

        (Vector3 Dir, BlockCoord ExpectedNormal)[] directions =
        {
            (new Vector3( 1,  0,  0), new BlockCoord(-1,  0,  0)),
            (new Vector3(-1,  0,  0), new BlockCoord( 1,  0,  0)),
            (new Vector3( 0,  1,  0), new BlockCoord( 0, -1,  0)),
            (new Vector3( 0, -1,  0), new BlockCoord( 0,  1,  0)),
            (new Vector3( 0,  0,  1), new BlockCoord( 0,  0, -1)),
            (new Vector3( 0,  0, -1), new BlockCoord( 0,  0,  1)),
        };

        foreach ((Vector3 dir, BlockCoord expectedNormal) in directions)
        {
            Vector3 origin = center - dir * 200f;
            BlockRaycastHit hit = layer.Raycast(origin, dir, maxDistance: 500f);
            Assert.True(hit.Hit);
            Assert.Equal(target, hit.Cell);
            Assert.Equal(expectedNormal, hit.NormalOffset);
            Assert.Equal(target + expectedNormal, hit.PlaceCell);
            Assert.InRange(hit.Distance, 200f - 16f - 0.05f, 200f - 16f + 0.05f);
        }

        // Out of range misses
        BlockRaycastHit shortRay = layer.Raycast(center - Vector3.UnitX * 200f, Vector3.UnitX, maxDistance: 100f);
        Assert.False(shortRay.Hit);

        // Diagonal ray hits the closer of two blocks
        var closer = new BlockCoord(1, 1, 1);
        var farther = new BlockCoord(3, 3, 3);
        layer.SetCell(closer, "stone");
        layer.SetCell(farther, "wood");
        BlockRaycastHit diag = layer.Raycast(new Vector3(-32, -32, -32), Vector3.Normalize(Vector3.One), 1000f);
        Assert.True(diag.Hit);
        Assert.Equal(closer, diag.Cell);
    }

    // =========================================================================
    //  K2 — Greedy chunk mesher, cross-chunk culling & per-chunk collision
    // =========================================================================

    [Fact]
    public void GreedyMesherMerges16x16FloorIntoSixQuads()
    {
        var layer = new VmapBlockLayer();
        ushort brick = layer.InternMaterial("brick");
        for (int y = 0; y < 16; y++)
        for (int x = 0; x < 16; x++)
            layer.SetCell(x, y, 0, new BlockCell(brick));

        VmapBlockChunkMesh mesh = VmapBlockMesher.MeshChunk(layer, new ChunkCoord(0, 0, 0));
        Assert.False(mesh.IsEmpty);
        // 256 blocks unmerged would be 256 * 6 = 1536 quads (3072 tris).
        // Greedy merging collapses the entire 16x16x1 slab to 6 quads (1 top + 1 bottom + 4 sides = 12 tris)!
        Assert.Equal(6, mesh.FullBlockQuadCount);
        Assert.Equal(12, mesh.TotalTriangles);
        Assert.Single(mesh.Surfaces);
        Assert.Equal("brick", mesh.Surfaces[0].Material);
    }

    [Fact]
    public void GreedyMesherCullsFacesAcrossChunkBordersAndHandlesTranslucency()
    {
        var layer = new VmapBlockLayer();
        ushort brick = layer.InternMaterial("brick");
        ushort glass = layer.InternMaterial("glass");

        // Two adjacent opaque blocks straddling the chunk X=16 border
        layer.SetCell(15, 0, 0, new BlockCell(brick));
        layer.SetCell(16, 0, 0, new BlockCell(brick));

        VmapBlockChunkMesh c0 = VmapBlockMesher.MeshChunk(layer, new ChunkCoord(0, 0, 0));
        VmapBlockChunkMesh c1 = VmapBlockMesher.MeshChunk(layer, new ChunkCoord(1, 0, 0));
        Assert.Equal(5, c0.FullBlockQuadCount); // +X face culled against (16,0,0)
        Assert.Equal(5, c1.FullBlockQuadCount); // -X face culled against (15,0,0)

        // Replace (16,0,0) with translucent glass:
        // brick's +X face must NOT be culled by glass (6 quads), while glass's -X face IS culled by opaque brick (5 quads).
        layer.SetCell(16, 0, 0, new BlockCell(glass));
        c0 = VmapBlockMesher.MeshChunk(layer, new ChunkCoord(0, 0, 0));
        c1 = VmapBlockMesher.MeshChunk(layer, new ChunkCoord(1, 0, 0));
        Assert.Equal(6, c0.FullBlockQuadCount);
        Assert.Equal(5, c1.FullBlockQuadCount);

        // Two adjacent glass blocks DO cull their shared seam
        layer.SetCell(17, 0, 0, new BlockCell(glass));
        c1 = VmapBlockMesher.MeshChunk(layer, new ChunkCoord(1, 0, 0));
        // Merged 2x1x1 glass prism with -X culled against brick -> 5 greedy quads
        Assert.Equal(5, c1.FullBlockQuadCount);
    }

    [Fact]
    public void PerChunkCollisionMergesBlocksAndSupportsInPlaceChunkSwap()
    {
        var doc = new VmapDocument();
        // Floor across chunk 0 (16x16x1) and a wall in chunk 0 + pillar in chunk 1
        Assert.True(new FillBlocksOp(
            new BlockCoord(0, 0, 0), new BlockCoord(15, 15, 0), BlockFillMode.Solid, "floor").Apply(doc));
        doc.Blocks.SetCell(new BlockCoord(16, 0, 1), "brick");
        doc.Blocks.SetCell(new BlockCoord(5, 5, 1), "brick");
        doc.Blocks.SetCell(new BlockCoord(5, 5, 2), "brick");

        // 16x16x1 floor in chunk 0 merges into 1 brush + 1 merged 1x1x2 pillar brush = 2 brushes total!
        List<Brush> c0Brushes = VmapBlockCollision.BuildChunkBrushes(doc.Blocks, new ChunkCoord(0, 0, 0));
        Assert.Equal(2, c0Brushes.Count);
        Assert.All(c0Brushes, b => Assert.True(b.IsAabb));

        // Build full CollisionWorld via VmapCollisionBuilder
        BspCollisionBuilder.Result built = VmapCollisionBuilder.Build(doc);
        var trace = new TraceService(built.World);

        // Player drop onto floor hits exactly z = 32
        TraceResult drop = trace.Trace(
            new Vector3(64f, 64f, 128f), new Vector3(-16, -16, 0), new Vector3(16, 16, 56),
            new Vector3(64f, 64f, 0f), MoveFilter.WorldOnly, null);
        Assert.True(drop.Fraction < 1f);
        Assert.InRange(drop.EndPos.Z, 31.9f, 32.1f);
        Assert.True(drop.PlaneNormal.Z > 0.99f);

        // Horizontal ray hits wall at (5,5,1) (x in [160..192], y in [160..192], z in [32..64])
        TraceResult wallHit = trace.Trace(
            new Vector3(100f, 176f, 48f), Vector3.Zero, Vector3.Zero,
            new Vector3(240f, 176f, 48f), MoveFilter.WorldOnly, null);
        Assert.True(wallHit.Fraction < 1f);
        Assert.InRange(wallHit.EndPos.X, 159.9f, 160.1f);

        // Break (5,5,1) and swap ONLY chunk (0,0,0) in-place!
        doc.Blocks.SetCell(new BlockCoord(5, 5, 1), string.Empty);
        List<Brush> updatedC0 = VmapBlockCollision.BuildChunkBrushes(doc.Blocks, new ChunkCoord(0, 0, 0));
        built.World.SetChunkBrushes(0, 0, 0, 16 * 32f, updatedC0.ToArray());

        // Ray now passes cleanly through the opened cell in chunk 0
        TraceResult nowOpen = trace.Trace(
            new Vector3(100f, 176f, 48f), Vector3.Zero, Vector3.Zero,
            new Vector3(240f, 176f, 48f), MoveFilter.WorldOnly, null);
        Assert.Equal(1f, nowOpen.Fraction);

        // Meanwhile chunk (1,0,0) block at (16,0,1) (x in [512..544], y in [0..32], z in [32..64]) is still solid!
        TraceResult stillSolid = trace.Trace(
            new Vector3(480f, 16f, 48f), Vector3.Zero, Vector3.Zero,
            new Vector3(560f, 16f, 48f), MoveFilter.WorldOnly, null);
        Assert.True(stillSolid.Fraction < 1f);
        Assert.InRange(stillSolid.EndPos.X, 511.9f, 512.1f);

        // Water blocks report Water contents and do not block normal solid traces
        doc.Blocks.SetCell(new BlockCoord(2, 2, 1), "water");
        built.World.SetChunkBrushes(0, 0, 0, 16 * 32f, VmapBlockCollision.BuildChunkBrushes(doc.Blocks, new ChunkCoord(0, 0, 0)).ToArray());
        Assert.NotEqual(0, trace.PointContents(new Vector3(80f, 80f, 48f)) & SuperContents.Water);
        Assert.Equal(0, trace.PointContents(new Vector3(80f, 80f, 48f)) & SuperContents.Solid);
    }

    // =========================================================================
    //  K3 — All 6 shapes x 4 rotations (mesh winding + physics collision)
    // =========================================================================

    public static IEnumerable<object[]> AllShapesAndRotations()
    {
        foreach (BlockShape shape in Enum.GetValues<BlockShape>())
        for (byte rot = 0; rot < 4; rot++)
        foreach (byte flags in new byte[] { 0, BlockCell.FlagInverted })
            yield return new object[] { shape, rot, flags };
    }

    [Theory]
    [MemberData(nameof(AllShapesAndRotations))]
    public void EveryShapeAndRotationProducesValidClockwiseMeshAndClosedCollision(
        BlockShape shape, byte rotation, byte flags)
    {
        var doc = new VmapDocument();
        doc.Blocks.SetCell(new BlockCoord(0, 0, 0), "stone", shape, rotation, flags);

        // 1. Mesher produces valid non-empty CW-from-outside triangles matching VmapGeometryBuilder
        VmapBlockChunkMesh mesh = VmapBlockMesher.MeshChunk(doc.Blocks, new ChunkCoord(0, 0, 0));
        Assert.False(mesh.IsEmpty);
        Assert.True(mesh.TotalTriangles >= 8, $"{shape} rot={rotation} flags={flags} produced too few triangles ({mesh.TotalTriangles}).");

        foreach (VmapSurface surface in mesh.Surfaces)
        {
            Assert.Equal(surface.Positions.Count, surface.Normals.Count);
            Assert.Equal(surface.Positions.Count, surface.Uvs.Count);
            Assert.True(surface.Indices.Count % 3 == 0);

            for (int i = 0; i < surface.Positions.Count; i++)
            {
                Vector3 p = surface.Positions[i];
                Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z));
                Assert.InRange(p.X, -0.01f, 32.01f);
                Assert.InRange(p.Y, -0.01f, 32.01f);
                Assert.InRange(p.Z, -0.01f, 32.01f);
                Assert.InRange(surface.Normals[i].Length(), 0.99f, 1.01f);
            }

            for (int t = 0; t + 2 < surface.Indices.Count; t += 3)
            {
                Vector3 p0 = surface.Positions[surface.Indices[t]];
                Vector3 p1 = surface.Positions[surface.Indices[t + 1]];
                Vector3 p2 = surface.Positions[surface.Indices[t + 2]];
                Vector3 n = surface.Normals[surface.Indices[t]];
                Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                Assert.True(cross.LengthSquared() > 1e-6f, $"Degenerate triangle in {shape} rot={rotation}");
                // Strict Q3/Godot clockwise front-face winding: (p1-p0) x (p2-p0) opposes outward normal!
                Assert.True(Vector3.Dot(cross, n) < 0f,
                    $"Inverted triangle winding in {shape} rot={rotation} flags={flags}");
            }
        }

        // 2. Collision produces valid non-empty closed brushes inside cell bounds
        List<Brush> brushes = VmapBlockCollision.BuildChunkBrushes(doc.Blocks, new ChunkCoord(0, 0, 0));
        Assert.NotEmpty(brushes);
        foreach (Brush b in brushes)
        {
            Assert.True(b.Sides.Length >= 4);
            Assert.True(b.Points.Length >= 4);
            Assert.InRange(b.Mins.X, -0.01f, 32.01f);
            Assert.InRange(b.Mins.Y, -0.01f, 32.01f);
            Assert.InRange(b.Mins.Z, -0.01f, 32.01f);
            Assert.InRange(b.Maxs.X, -0.01f, 32.01f);
            Assert.InRange(b.Maxs.Y, -0.01f, 32.01f);
            Assert.InRange(b.Maxs.Z, -0.01f, 32.01f);
        }
    }

    [Fact]
    public void SpecialShapesCollideAccuratelyWithTraceService()
    {
        // Slab: bottom half (0..16) vs top half (16..32)
        {
            var doc = new VmapDocument();
            doc.Blocks.SetCell(new BlockCoord(0, 0, 0), "stone", BlockShape.Slab, 0, 0);
            doc.Blocks.SetCell(new BlockCoord(2, 0, 0), "stone", BlockShape.Slab, 0, BlockCell.FlagTopHalf);
            var trace = new TraceService(VmapCollisionBuilder.Build(doc).World);

            TraceResult hitBottom = trace.Trace(new Vector3(16, 16, 40), Vector3.Zero, Vector3.Zero, new Vector3(16, 16, 0), MoveFilter.WorldOnly, null);
            Assert.InRange(hitBottom.EndPos.Z, 15.9f, 16.1f);

            // Space beneath top-half slab (z=8) is open
            Assert.Equal(0, trace.PointContents(new Vector3(80, 16, 8)));
            Assert.NotEqual(0, trace.PointContents(new Vector3(80, 16, 24)) & SuperContents.Solid);
        }

        // Ramp: rot=0 rises along +X (45 degree walkable slope)
        {
            var doc = new VmapDocument();
            doc.Blocks.SetCell(new BlockCoord(0, 0, 0), "stone", BlockShape.Ramp, rotation: 0);
            var trace = new TraceService(VmapCollisionBuilder.Build(doc).World);

            TraceResult mid = trace.Trace(new Vector3(16, 16, 40), Vector3.Zero, Vector3.Zero, new Vector3(16, 16, 0), MoveFilter.WorldOnly, null);
            Assert.InRange(mid.EndPos.Z, 15.8f, 16.2f);
            Assert.InRange(mid.PlaneNormal.Z, 0.70f, 0.72f); // cos(45 deg) == 0.7071 -> walkable!
            Assert.InRange(mid.PlaneNormal.X, -0.72f, -0.70f);
        }

        // Stairs: rot=0 rises along +X with 4 steps at z = 8, 16, 24, 32
        {
            var doc = new VmapDocument();
            doc.Blocks.SetCell(new BlockCoord(0, 0, 0), "stone", BlockShape.Stairs, rotation: 0);
            var trace = new TraceService(VmapCollisionBuilder.Build(doc).World);

            for (int step = 0; step < 4; step++)
            {
                float x = step * 8f + 4f;
                float expectedZ = (step + 1) * 8f;
                TraceResult hit = trace.Trace(new Vector3(x, 16, 40), Vector3.Zero, Vector3.Zero, new Vector3(x, 16, 0), MoveFilter.WorldOnly, null);
                Assert.InRange(hit.EndPos.Z, expectedZ - 0.1f, expectedZ + 0.1f);
            }
        }

        // Pillar: solid at center, empty at outer corners
        {
            var doc = new VmapDocument();
            doc.Blocks.SetCell(new BlockCoord(0, 0, 0), "stone", BlockShape.Pillar, rotation: 0);
            var trace = new TraceService(VmapCollisionBuilder.Build(doc).World);

            Assert.NotEqual(0, trace.PointContents(new Vector3(16, 16, 16)) & SuperContents.Solid);
            Assert.Equal(0, trace.PointContents(new Vector3(2, 2, 16)));
        }

        // Arch: open doorway along X at rot=0 (and along Y at rot=1), solid jambs & header
        {
            var doc = new VmapDocument();
            doc.Blocks.SetCell(new BlockCoord(0, 0, 0), "stone", BlockShape.Arch, rotation: 0);
            doc.Blocks.SetCell(new BlockCoord(2, 0, 0), "stone", BlockShape.Arch, rotation: 1);
            var trace = new TraceService(VmapCollisionBuilder.Build(doc).World);

            // Ray passes cleanly through center doorway of rot=0 arch along +X
            TraceResult throughX = trace.Trace(new Vector3(-16, 16, 12), Vector3.Zero, Vector3.Zero, new Vector3(48, 16, 12), MoveFilter.WorldOnly, null);
            Assert.Equal(1f, throughX.Fraction);

            // Ray hits left jamb (y=3) and top crown (z=31)
            Assert.NotEqual(0, trace.PointContents(new Vector3(16, 3, 10)) & SuperContents.Solid);
            Assert.NotEqual(0, trace.PointContents(new Vector3(16, 29, 10)) & SuperContents.Solid);
            Assert.NotEqual(0, trace.PointContents(new Vector3(16, 16, 31)) & SuperContents.Solid);

            // Ray passes cleanly through center doorway of rot=1 arch along +Y
            TraceResult throughY = trace.Trace(new Vector3(80, -16, 12), Vector3.Zero, Vector3.Zero, new Vector3(80, 48, 12), MoveFilter.WorldOnly, null);
            Assert.Equal(1f, throughY.Fraction);
        }
    }

    // =========================================================================
    //  K7 — Greedy 3D Convert-to-Brushes & Semantic Block Regions
    // =========================================================================

    [Fact]
    public void ConvertBlocksToBrushesMerges3DAndUndoesRedoesAtomically()
    {
        var doc = new VmapDocument();
        var session = new VmapEditSession(doc);

        // 20x4x1 brick floor straddling chunk boundary (80 blocks -> should greedy-merge into 1 brush!)
        Assert.True(session.Apply(new FillBlocksOp(
            new BlockCoord(0, 0, 0), new BlockCoord(19, 3, 0), BlockFillMode.Solid, "brick")));

        // Plus one of every special shape on top
        Assert.True(session.Apply(new SetBlockOp(new BlockCoord(0, 0, 1), "wood", BlockShape.Slab, 0)));
        Assert.True(session.Apply(new SetBlockOp(new BlockCoord(2, 0, 1), "stone", BlockShape.Ramp, 1)));
        Assert.True(session.Apply(new SetBlockOp(new BlockCoord(4, 0, 1), "stone", BlockShape.Stairs, 2)));
        Assert.True(session.Apply(new SetBlockOp(new BlockCoord(6, 0, 1), "metal", BlockShape.Pillar, 0)));
        Assert.True(session.Apply(new SetBlockOp(new BlockCoord(8, 0, 1), "brick", BlockShape.Arch, 3)));

        int totalBlocksBefore = doc.Blocks.TotalBlockCount;
        Assert.Equal(85, totalBlocksBefore);
        Assert.Empty(doc.Brushes);

        var convertOp = new ConvertBlocksToBrushesOp();
        Assert.True(session.Apply(convertOp));

        // All blocks removed and replaced by minimal valid closed-convex brushes:
        // 1 merged floor + 1 slab + 1 ramp + 4 stair steps + 3 pillar solids + 6 arch solids = 16 brushes!
        Assert.Equal(0, doc.Blocks.TotalBlockCount);
        Assert.Equal(16, doc.Brushes.Count);
        Assert.Equal(16, convertOp.CreatedBrushIds.Count);
        Assert.True(session.LastTransitionTouchedBrushes);
        Assert.True(session.LastTransitionTouchedBlocks);
        Assert.Equal(1u, session.GeometryVersion);

        foreach (VmapBrush brush in doc.Brushes)
        {
            Assert.True(VmapWinding.IsClosedConvex(brush), $"Brush #{brush.Id} from conversion is not closed convex.");
            Assert.True(VmapWinding.Volume(brush) > 1f);
        }

        // Verify the merged floor brush spans the entire 20x4x1 = 640x128x32 box
        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out Vector3 floorMin, out Vector3 floorMax));
        Assert.Equal(new Vector3(0, 0, 0), floorMin);
        Assert.Equal(new Vector3(20 * 32f, 4 * 32f, 32f), floorMax);

        // Single atomic Undo removes all 16 brushes AND restores all 85 blocks!
        Assert.True(session.Undo());
        Assert.Empty(doc.Brushes);
        Assert.Equal(totalBlocksBefore, doc.Blocks.TotalBlockCount);
        Assert.Equal(BlockShape.Arch, doc.Blocks.GetSnapshot(new BlockCoord(8, 0, 1)).Shape);
        Assert.Equal(3, doc.Blocks.GetSnapshot(new BlockCoord(8, 0, 1)).Rotation);

        // Single atomic Redo re-converts identically
        Assert.True(session.Redo());
        Assert.Equal(0, doc.Blocks.TotalBlockCount);
        Assert.Equal(16, doc.Brushes.Count);
    }

    [Fact]
    public void ConvertBlocksToBrushesSelectionLeavesUnselectedBlocksIntact()
    {
        var doc = new VmapDocument();
        new FillBlocksOp(new BlockCoord(0, 0, 0), new BlockCoord(3, 3, 0), BlockFillMode.Solid, "floor").Apply(doc);
        new SetBlockOp(new BlockCoord(10, 10, 0), "lamp").Apply(doc);

        var op = new ConvertBlocksToBrushesOp(new BlockCoord(0, 0, 0), new BlockCoord(3, 3, 0));
        Assert.True(op.Apply(doc));

        Assert.Single(doc.Brushes);
        Assert.Equal(1, doc.Blocks.TotalBlockCount);
        Assert.Equal("lamp", doc.Blocks.GetSnapshot(new BlockCoord(10, 10, 0)).Material);
    }

    [Fact]
    public void ExtractBlockSemanticRegionsExportsMeaningsBoundsAndOrientationsForDecorator()
    {
        var layer = new VmapBlockLayer(); // 32u blocks

        // Floor: 6x6x1 at z=0
        for (int y = 0; y < 6; y++)
        for (int x = 0; x < 6; x++)
            layer.SetCell(new BlockCoord(x, y, 0), "floor");

        // Wall along X=0 (y=0..5, z=1..3) with a 2x2 Window embedded in the middle (y=2..3, z=2..3)
        for (int z = 1; z <= 3; z++)
        for (int y = 0; y < 6; y++)
        {
            bool isWindow = y is 2 or 3 && z is 2 or 3;
            layer.SetCell(new BlockCoord(0, y, z), isWindow ? "window" : "brick");
        }

        // Ceiling Lamp (single cell) + Roof slab
        layer.SetCell(new BlockCoord(3, 3, 4), "lamp");
        for (int y = 0; y < 6; y++)
        for (int x = 0; x < 6; x++)
            layer.SetCell(new BlockCoord(x, y, 5), "roof");

        // Structural frame column at (5,5,1..4)
        for (int z = 1; z <= 4; z++)
            layer.SetCell(new BlockCoord(5, 5, z), "frame", BlockShape.Pillar);

        IReadOnlyList<BlockSemanticRegion> regions = VmapBlockConvert.ExtractBlockSemanticRegions(layer);

        // Verify each semantic role is exported accurately
        BlockSemanticRegion wall = Assert.Single(regions, r => r.Meaning == BlockMeaning.Wall);
        Assert.Equal(14, wall.CellCount); // 18 - 4 window cells
        Assert.Equal(BlockSemanticOrientation.VerticalX, wall.Orientation);

        BlockSemanticRegion floor = Assert.Single(regions, r => r.Meaning == BlockMeaning.Floor);
        Assert.Equal(36, floor.CellCount);
        Assert.Equal(BlockSemanticOrientation.Horizontal, floor.Orientation);
        Assert.Equal(new Vector3(0, 0, 0), floor.WorldMin);
        Assert.Equal(new Vector3(6 * 32f, 6 * 32f, 32f), floor.WorldMax);

        BlockSemanticRegion roof = Assert.Single(regions, r => r.Meaning == BlockMeaning.Roof);
        Assert.Equal(36, roof.CellCount);
        Assert.Equal(BlockSemanticOrientation.Horizontal, roof.Orientation);
        Assert.Equal(-Vector3.UnitZ, roof.FacingNormal);

        BlockSemanticRegion window = Assert.Single(regions, r => r.Meaning == BlockMeaning.Window);
        Assert.Equal(4, window.CellCount);
        Assert.Equal(BlockSemanticOrientation.VerticalX, window.Orientation);
        Assert.Equal(new Vector3(0, 64f, 64f), window.WorldMin);
        Assert.Equal(new Vector3(32f, 128f, 128f), window.WorldMax);

        BlockSemanticRegion lamp = Assert.Single(regions, r => r.Meaning == BlockMeaning.Lamp);
        Assert.Equal(1, lamp.CellCount);
        Assert.Equal(BlockSemanticOrientation.Point, lamp.Orientation);

        BlockSemanticRegion frame = Assert.Single(regions, r => r.Meaning == BlockMeaning.Frame);
        Assert.Equal(4, frame.CellCount);
        Assert.Equal(BlockSemanticOrientation.Column, frame.Orientation);
        Assert.Contains(BlockShape.Pillar, frame.Shapes);
    }
}
