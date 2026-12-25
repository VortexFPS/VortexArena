using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for backlog P7 (Incremental world rebuild):
/// dirty-cell tracking in <see cref="VmapIncrementalTracker"/> and <see cref="VmapEditSession"/>,
/// cell-scoped surface generation in <see cref="VmapGeometryBuilder.BuildSurfacesForCells"/>,
/// exact equivalence against full <see cref="VmapGeometryBuilder.BuildSurfaces"/>, and cvar registration.
/// </summary>
public class VmapIncrementalRebuildTests
{
    private const float CellSize = 1024f;

    private static VmapBrush Box(
        Vector3 min, Vector3 max, int id, string material = "textures/test/wall", int contentFlags = 1)
    {
        var b = new VmapBrush { Id = id, ContentFlags = contentFlags };
        void Side(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
        });

        Side(new Vector3(1, 0, 0), max.X);
        Side(new Vector3(-1, 0, 0), -min.X);
        Side(new Vector3(0, 1, 0), max.Y);
        Side(new Vector3(0, -1, 0), -min.Y);
        Side(new Vector3(0, 0, 1), max.Z);
        Side(new Vector3(0, 0, -1), -min.Z);
        return b;
    }

    private static VmapPatch FlatPatch(Vector3 min, Vector3 max, int id, string material = "textures/test/patch")
    {
        var p = new VmapPatch
        {
            Id = id,
            Material = material,
            Width = 3,
            Height = 3,
        };
        for (int row = 0; row < 3; row++)
        {
            float ty = row * 0.5f;
            float y = min.Y + (max.Y - min.Y) * ty;
            for (int col = 0; col < 3; col++)
            {
                float tx = col * 0.5f;
                float x = min.X + (max.X - min.X) * tx;
                float z = min.Z + (max.Z - min.Z) * (col == 1 && row == 1 ? 1f : 0f);
                p.Controls.Add(new Vector3(x, y, z));
                p.ControlUvs.Add(new Vector2(tx, ty));
            }
        }
        return p;
    }

    private readonly record struct TriData(
        Vector3 P0, Vector3 P1, Vector3 P2,
        Vector3 N0, Vector3 N1, Vector3 N2,
        Vector2 Uv0, Vector2 Uv1, Vector2 Uv2,
        bool HasBlend, Vector2 B0, Vector2 B1, Vector2 B2);

    private static Dictionary<(int X, int Y, int Z), Dictionary<string, List<TriData>>> Bucket(
        IReadOnlyList<VmapSurface> surfaces, float cellSize)
    {
        var cells = new Dictionary<(int X, int Y, int Z), Dictionary<string, List<TriData>>>();
        foreach (VmapSurface surface in surfaces)
        {
            VmapGeometryBuilder.BucketSurfaceTriangles(
                cells,
                surface,
                cellSize,
                static _ => new List<TriData>(),
                static (bucket, s, i0, i1, i2) =>
                {
                    bool hasBlend = s.BlendAtlasPage >= 0 && s.BlendUvs.Count == s.Positions.Count;
                    bucket.Add(new TriData(
                        s.Positions[i0], s.Positions[i1], s.Positions[i2],
                        s.Normals[i0], s.Normals[i1], s.Normals[i2],
                        s.Uvs[i0], s.Uvs[i1], s.Uvs[i2],
                        hasBlend,
                        hasBlend ? s.BlendUvs[i0] : default,
                        hasBlend ? s.BlendUvs[i1] : default,
                        hasBlend ? s.BlendUvs[i2] : default));
                });
        }
        return cells;
    }

    private static void AssertBucketTrianglesEqual(List<TriData> expected, List<TriData> actual, string context)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            TriData e = expected[i];
            TriData a = actual[i];
            Assert.True((e.P0 - a.P0).LengthSquared() < 1e-8f, $"{context} tri[{i}].P0 mismatch: {e.P0} vs {a.P0}");
            Assert.True((e.P1 - a.P1).LengthSquared() < 1e-8f, $"{context} tri[{i}].P1 mismatch: {e.P1} vs {a.P1}");
            Assert.True((e.P2 - a.P2).LengthSquared() < 1e-8f, $"{context} tri[{i}].P2 mismatch: {e.P2} vs {a.P2}");
            Assert.True((e.N0 - a.N0).LengthSquared() < 1e-8f, $"{context} tri[{i}].N0 mismatch");
            Assert.True((e.N1 - a.N1).LengthSquared() < 1e-8f, $"{context} tri[{i}].N1 mismatch");
            Assert.True((e.N2 - a.N2).LengthSquared() < 1e-8f, $"{context} tri[{i}].N2 mismatch");
            Assert.True((e.Uv0 - a.Uv0).LengthSquared() < 1e-8f, $"{context} tri[{i}].Uv0 mismatch");
            Assert.True((e.Uv1 - a.Uv1).LengthSquared() < 1e-8f, $"{context} tri[{i}].Uv1 mismatch");
            Assert.True((e.Uv2 - a.Uv2).LengthSquared() < 1e-8f, $"{context} tri[{i}].Uv2 mismatch");
            Assert.Equal(e.HasBlend, a.HasBlend);
            if (e.HasBlend)
            {
                Assert.True((e.B0 - a.B0).LengthSquared() < 1e-8f, $"{context} tri[{i}].B0 mismatch");
                Assert.True((e.B1 - a.B1).LengthSquared() < 1e-8f, $"{context} tri[{i}].B1 mismatch");
                Assert.True((e.B2 - a.B2).LengthSquared() < 1e-8f, $"{context} tri[{i}].B2 mismatch");
            }
        }
    }

    [Fact]
    public void SingleBrushMove_TouchesOnlyOldAndNewCells_LeavesDistantCellsUntouched()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(new Vector3(100, 100, 100), new Vector3(200, 200, 200), id: 1));   // cell (0,0,0)
        doc.Brushes.Add(Box(new Vector3(4200, 100, 100), new Vector3(4300, 200, 200), id: 2)); // cell (4,0,0)
        doc.Brushes.Add(Box(new Vector3(5200, 100, 100), new Vector3(5300, 200, 200), id: 3)); // cell (5,0,0)
        doc.Brushes.Add(Box(new Vector3(6200, 100, 100), new Vector3(6300, 200, 200), id: 4)); // cell (6,0,0)

        var session = new VmapEditSession(doc);
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 1 }, new Vector3(2048f, 0f, 0f))));

        HashSet<(int X, int Y, int Z)> dirty = session.ConsumeDirtyCells(CellSize, out bool fullRebuild);

        Assert.False(fullRebuild);
        Assert.Equal(2, dirty.Count);
        Assert.Contains((0, 0, 0), dirty);
        Assert.Contains((2, 0, 0), dirty);
        Assert.DoesNotContain((1, 0, 0), dirty);
        Assert.DoesNotContain((4, 0, 0), dirty);
        Assert.DoesNotContain((5, 0, 0), dirty);
        Assert.DoesNotContain((6, 0, 0), dirty);

        // Second drain with no further edits must be empty and clean.
        HashSet<(int X, int Y, int Z)> second = session.ConsumeDirtyCells(CellSize, out bool secondFull);
        Assert.False(secondFull);
        Assert.Empty(second);
    }

    [Fact]
    public void BoundaryStraddlingAndBoundaryFlushBrush_ExpandsIntoAdjacentCell()
    {
        var doc = new VmapDocument();
        // Brush 1 physically straddles x = 1024: cells (0,0,0) and (1,0,0).
        doc.Brushes.Add(Box(new Vector3(960, 100, 100), new Vector3(1088, 200, 200), id: 1));
        // Brush 2 sits strictly in cell (0,0,0) with its +X face flush on x = 1024.
        doc.Brushes.Add(Box(new Vector3(960, 400, 100), new Vector3(1024, 500, 200), id: 2));
        // Distant brushes so the map occupies enough cells to stay under the 50% bulk threshold.
        doc.Brushes.Add(Box(new Vector3(3200, 100, 100), new Vector3(3300, 200, 200), id: 3));
        doc.Brushes.Add(Box(new Vector3(4200, 100, 100), new Vector3(4300, 200, 200), id: 4));
        doc.Brushes.Add(Box(new Vector3(5200, 100, 100), new Vector3(5300, 200, 200), id: 5));

        var session = new VmapEditSession(doc);

        // 1. Straddling brush edit touches both (0,0,0) and (1,0,0).
        Assert.True(session.Apply(new SetFaceMaterialOp(1, 0, "textures/test/trim")));
        HashSet<(int X, int Y, int Z)> straddleDirty = session.ConsumeDirtyCells(CellSize, out bool straddleFull);
        Assert.False(straddleFull);
        Assert.Contains((0, 0, 0), straddleDirty);
        Assert.Contains((1, 0, 0), straddleDirty);
        Assert.DoesNotContain((3, 0, 0), straddleDirty);
        Assert.DoesNotContain((4, 0, 0), straddleDirty);

        // 2. Boundary-flush brush (max.X == 1024) expands across x = 1024 via the 2u padding epsilon.
        Assert.True(session.Apply(new SetFaceMaterialOp(2, 0, "textures/test/trim")));
        HashSet<(int X, int Y, int Z)> flushDirty = session.ConsumeDirtyCells(CellSize, out bool flushFull);
        Assert.False(flushFull);
        Assert.Contains((0, 0, 0), flushDirty);
        Assert.Contains((1, 0, 0), flushDirty);
        Assert.DoesNotContain((3, 0, 0), flushDirty);
        Assert.DoesNotContain((5, 0, 0), flushDirty);
    }

    [Fact]
    public void UndoAndRedo_MarkBothOldAndNewCellsDirty()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(new Vector3(100, 100, 100), new Vector3(200, 200, 200), id: 1));   // (0,0,0)
        doc.Brushes.Add(Box(new Vector3(4200, 100, 100), new Vector3(4300, 200, 200), id: 2)); // (4,0,0)
        doc.Brushes.Add(Box(new Vector3(5200, 100, 100), new Vector3(5300, 200, 200), id: 3)); // (5,0,0)
        doc.Brushes.Add(Box(new Vector3(6200, 100, 100), new Vector3(6300, 200, 200), id: 4)); // (6,0,0)

        var session = new VmapEditSession(doc);
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 1 }, new Vector3(2048f, 1024f, 0f))));
        session.ConsumeDirtyCells(CellSize, out _);

        // Undo moves brush 1 back from (2,1,0) to (0,0,0) -> both cells must be dirty.
        Assert.True(session.Undo());
        HashSet<(int X, int Y, int Z)> undoDirty = session.ConsumeDirtyCells(CellSize, out bool undoFull);
        Assert.False(undoFull);
        Assert.Contains((0, 0, 0), undoDirty);
        Assert.Contains((2, 1, 0), undoDirty);
        Assert.DoesNotContain((4, 0, 0), undoDirty);
        Assert.DoesNotContain((5, 0, 0), undoDirty);

        // Redo moves brush 1 forward from (0,0,0) to (2,1,0) -> both cells must be dirty again.
        Assert.True(session.Redo());
        HashSet<(int X, int Y, int Z)> redoDirty = session.ConsumeDirtyCells(CellSize, out bool redoFull);
        Assert.False(redoFull);
        Assert.Contains((0, 0, 0), redoDirty);
        Assert.Contains((2, 1, 0), redoDirty);
        Assert.DoesNotContain((4, 0, 0), redoDirty);
        Assert.DoesNotContain((6, 0, 0), redoDirty);
    }

    [Fact]
    public void BulkOpOverHalfOfCells_AndBlendMapCreation_FlagFullRebuildRequired()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(new Vector3(100, 100, 100), new Vector3(200, 200, 200), id: 1));
        doc.Brushes.Add(Box(new Vector3(1200, 100, 100), new Vector3(1300, 200, 200), id: 2));
        doc.Brushes.Add(Box(new Vector3(2200, 100, 100), new Vector3(2300, 200, 200), id: 3));
        doc.Brushes.Add(Box(new Vector3(3200, 100, 100), new Vector3(3300, 200, 200), id: 4));

        var session = new VmapEditSession(doc);

        // Moving 3 out of 4 occupied cells (75% > 50%) must require a full rebuild on Apply and Undo.
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 1, 2, 3 }, new Vector3(16f, 0f, 0f))));
        session.ConsumeDirtyCells(CellSize, out bool bulkFull);
        Assert.True(bulkFull);

        Assert.True(session.Undo());
        session.ConsumeDirtyCells(CellSize, out bool bulkUndoFull);
        Assert.True(bulkUndoFull);

        // Creating a blend map changes blend-atlas layout -> must require a full rebuild on Apply, Undo, and Redo.
        var createBlend = new CreateBlendMapOp(1, 4, 4f);
        Assert.True(session.Apply(createBlend));
        session.ConsumeDirtyCells(CellSize, out bool blendCreateFull);
        Assert.True(blendCreateFull);

        // A paint stroke on an existing blend map changes only texels (no geometry rebuild required).
        Assert.True(session.Apply(new PaintBlendOp(
            createBlend.BlendMapId, channel: 0, VmapPaintMode.Add,
            new[] { new Vector2(0.5f, 0.5f) }, radiusUv: 0.25f, strength: 0.8f, hardness: 0.5f, doc)));
        HashSet<(int X, int Y, int Z)> paintDirty = session.ConsumeDirtyCells(CellSize, out bool paintFull);
        Assert.False(paintFull);
        Assert.Empty(paintDirty);

        // Undo of paint, then undo of CreateBlendMapOp -> full rebuild required.
        Assert.True(session.Undo());
        session.ConsumeDirtyCells(CellSize, out _);
        Assert.True(session.Undo());
        session.ConsumeDirtyCells(CellSize, out bool blendUndoFull);
        Assert.True(blendUndoFull);
    }

    [Fact]
    public void MovingBrushOnMultiCellFloor_IncludesNeighborFloorCellForOcclusionCorrectness()
    {
        var doc = new VmapDocument();
        // Floor slab spanning (0,0,0) and (1,0,0).
        doc.Brushes.Add(Box(new Vector3(100, 100, 100), new Vector3(1500, 400, 116), id: 1, "textures/test/floor"));
        // Pillar standing on the floor strictly inside cell (0,0,0).
        doc.Brushes.Add(Box(new Vector3(200, 200, 116), new Vector3(300, 300, 240), id: 2, "textures/test/pillar"));
        // Distant brushes so the map has 6 occupied cells.
        doc.Brushes.Add(Box(new Vector3(4200, 100, 100), new Vector3(4300, 200, 200), id: 3));
        doc.Brushes.Add(Box(new Vector3(5200, 100, 100), new Vector3(5300, 200, 200), id: 4));
        doc.Brushes.Add(Box(new Vector3(6200, 100, 100), new Vector3(6300, 200, 200), id: 5));
        doc.Brushes.Add(Box(new Vector3(7200, 100, 100), new Vector3(7300, 200, 200), id: 6));

        var session = new VmapEditSession(doc);
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 2 }, new Vector3(64f, 0f, 0f))));

        HashSet<(int X, int Y, int Z)> dirty = session.ConsumeDirtyCells(CellSize, out bool fullRebuild);
        Assert.False(fullRebuild);
        Assert.Contains((0, 0, 0), dirty);
        Assert.Contains((1, 0, 0), dirty); // floor extends into (1,0,0) and its culled fragments shift
        Assert.DoesNotContain((4, 0, 0), dirty);
        Assert.DoesNotContain((5, 0, 0), dirty);
    }

    [Fact]
    public void BuildSurfacesForCells_MatchesFullBuildSurfacesExactly_WithCullingLayeredFacesPatchesAndBlendMaps()
    {
        var doc = new VmapDocument();

        // Multi-cell floor spanning (-1,0,0), (0,0,0), and (1,0,0) with a layered + blend-painted top face.
        VmapBrush floor = Box(new Vector3(-256, 64, 0), new Vector3(1536, 512, 32), id: 1, "textures/test/floor");
        floor.Faces[4].Layers.Add(new VmapFaceLayer
        {
            Material = "textures/test/moss",
            Projection = VmapTexProjection.AxialFor(new Vector3(0, 0, 1), 1f / 32f),
            Blend = VmapBlend.Vertex,
            WeightChannel = 0,
        });
        floor.Faces[4].Layers.Add(new VmapFaceLayer
        {
            Material = "textures/test/grime",
            Projection = VmapTexProjection.AxialFor(new Vector3(0, 0, 1), 1f / 128f),
            Blend = VmapBlend.Multiply,
            WeightChannel = -1,
        });
        doc.Brushes.Add(floor);

        // Overlapping wall standing on the floor and straddling the x = 1024 boundary.
        VmapBrush wall = Box(new Vector3(896, 128, 32), new Vector3(1152, 256, 256), id: 2, "textures/test/wall");
        wall.Faces[0].Layers.Add(new VmapFaceLayer
        {
            Material = "textures/test/decal",
            Projection = VmapTexProjection.AxialFor(new Vector3(1, 0, 0), 1f / 64f),
            Blend = VmapBlend.Alpha,
        });
        doc.Brushes.Add(wall);

        // Overlapping pillar in cell (0,0,0) partially sunk into both the floor and a neighbouring block.
        doc.Brushes.Add(Box(new Vector3(200, 180, 16), new Vector3(360, 340, 220), id: 3, "textures/test/pillar"));
        // Coplanar touching brush flush on x = 360 to test shared-seam preservation.
        doc.Brushes.Add(Box(new Vector3(360, 180, 32), new Vector3(520, 340, 220), id: 4, "textures/test/wall"));

        // Occluder strictly inside cell (1,0,0) that carves out part of the floor extending from (0,0,0)!
        doc.Brushes.Add(Box(new Vector3(1200, 128, 32), new Vector3(1400, 384, 160), id: 5, "textures/test/block"));

        // Angled / non-axial bevelled brush in cell (-1,0,0).
        VmapBrush angled = Box(new Vector3(-220, 100, 32), new Vector3(-40, 300, 180), id: 6, "textures/test/stone");
        Vector3 diagN = Vector3.Normalize(new Vector3(1, 1, 0));
        angled.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(diagN, Vector3.Dot(new Vector3(-80, 240, 32), diagN)),
            Material = "textures/test/trim",
            Projection = VmapTexProjection.AxialFor(diagN),
        });
        doc.Brushes.Add(angled);

        // Hidden submodel brush (must neither draw nor occlude).
        VmapBrush hiddenSubmodel = Box(new Vector3(100, 100, 32), new Vector3(180, 200, 128), id: 7, "textures/test/wall");
        hiddenSubmodel.SubmodelIndex = 3;
        doc.Brushes.Add(hiddenSubmodel);

        // Tool brush (must be ignored by default).
        VmapBrush clip = Box(new Vector3(600, 100, 32), new Vector3(700, 200, 160), id: 8, "common/clip");
        clip.IsToolBrush = true;
        doc.Brushes.Add(clip);

        // Distant brushes in cell (5,0,0) and (2,0,0).
        doc.Brushes.Add(Box(new Vector3(2200, 100, 32), new Vector3(2400, 300, 192), id: 9, "textures/test/wall"));
        doc.Brushes.Add(Box(new Vector3(5200, 100, 32), new Vector3(5400, 300, 192), id: 10, "textures/test/wall"));

        // Bezier patch straddling x = 1024 boundary between (0,0,0) and (1,0,0).
        doc.Patches.Add(FlatPatch(new Vector3(900, 300, 64), new Vector3(1140, 480, 140), id: 1));

        // Attach a blend map to the floor top face so BlendAtlasPage + BlendUvs are exercised too.
        var blendOp = new CreateBlendMapOp(1, 4, 16f);
        Assert.True(blendOp.Apply(doc));

        var options = new VmapSurfaceOptions
        {
            CullOccludedFaces = true,
            HiddenSubmodels = new HashSet<int> { 3 },
            PatchSubdivisions = 6,
        };

        IReadOnlyList<VmapSurface> fullSurfaces = VmapGeometryBuilder.BuildSurfaces(doc, options);
        Dictionary<(int X, int Y, int Z), Dictionary<string, List<TriData>>> fullBuckets = Bucket(fullSurfaces, CellSize);

        HashSet<(int X, int Y, int Z)>[] targetSubsets =
        {
            new() { (0, 0, 0) },
            new() { (1, 0, 0) },
            new() { (-1, 0, 0) },
            new() { (0, 0, 0), (1, 0, 0) },
            new() { (-1, 0, 0), (2, 0, 0) },
            new() { (9, 9, 9) },
        };

        foreach (HashSet<(int X, int Y, int Z)> subset in targetSubsets)
        {
            IReadOnlyList<VmapSurface> scopedSurfaces =
                VmapGeometryBuilder.BuildSurfacesForCells(doc, options, subset, CellSize);
            Dictionary<(int X, int Y, int Z), Dictionary<string, List<TriData>>> scopedBuckets =
                Bucket(scopedSurfaces, CellSize);

            // Scoped build must NEVER emit triangles outside targetCells.
            foreach ((int X, int Y, int Z) cell in scopedBuckets.Keys)
                Assert.Contains(cell, subset);

            foreach ((int X, int Y, int Z) cell in subset)
            {
                bool expectedOccupied = fullBuckets.TryGetValue(cell, out Dictionary<string, List<TriData>>? expectedByStack);
                bool actualOccupied = scopedBuckets.TryGetValue(cell, out Dictionary<string, List<TriData>>? actualByStack);
                Assert.Equal(expectedOccupied, actualOccupied);
                if (!expectedOccupied)
                    continue;

                Assert.Equal(
                    expectedByStack!.Keys.OrderBy(k => k, StringComparer.Ordinal),
                    actualByStack!.Keys.OrderBy(k => k, StringComparer.Ordinal));

                foreach (string stackKey in expectedByStack.Keys)
                {
                    AssertBucketTrianglesEqual(
                        expectedByStack[stackKey],
                        actualByStack[stackKey],
                        $"cell={cell} stack={stackKey}");
                }
            }
        }
    }

    [Fact]
    public void EndToEndIncrementalLoop_MatchesFullRebuildAfterMoveCreateDeleteUndoRedo()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(new Vector3(100, 100, 0), new Vector3(1400, 400, 16), id: 1, "textures/test/floor"));
        doc.Brushes.Add(Box(new Vector3(200, 180, 16), new Vector3(320, 300, 160), id: 2, "textures/test/wall"));
        doc.Brushes.Add(Box(new Vector3(3200, 100, 0), new Vector3(3400, 300, 128), id: 3, "textures/test/wall"));
        doc.Brushes.Add(Box(new Vector3(4200, 100, 0), new Vector3(4400, 300, 128), id: 4, "textures/test/wall"));
        doc.Brushes.Add(Box(new Vector3(5200, 100, 0), new Vector3(5400, 300, 128), id: 5, "textures/test/wall"));
        doc.Brushes.Add(Box(new Vector3(6200, 100, 0), new Vector3(6400, 300, 128), id: 6, "textures/test/wall"));

        var options = new VmapSurfaceOptions { CullOccludedFaces = true };
        var session = new VmapEditSession(doc);
        Dictionary<(int X, int Y, int Z), Dictionary<string, List<TriData>>> liveWorld =
            Bucket(VmapGeometryBuilder.BuildSurfaces(doc, options), CellSize);

        void ApplyIncrementalAndVerify(string stepLabel, bool expectIncremental)
        {
            HashSet<(int X, int Y, int Z)> dirty = session.ConsumeDirtyCells(CellSize, out bool fullRebuild);
            if (expectIncremental)
            {
                Assert.False(fullRebuild, $"{stepLabel}: expected incremental rebuild");
                Assert.NotEmpty(dirty);
            }

            if (fullRebuild)
            {
                liveWorld = Bucket(VmapGeometryBuilder.BuildSurfaces(doc, options), CellSize);
            }
            else
            {
                foreach ((int X, int Y, int Z) cell in dirty)
                    liveWorld.Remove(cell);
                Dictionary<(int X, int Y, int Z), Dictionary<string, List<TriData>>> rebuilt =
                    Bucket(VmapGeometryBuilder.BuildSurfacesForCells(doc, options, dirty, CellSize), CellSize);
                foreach (((int X, int Y, int Z) cell, Dictionary<string, List<TriData>> byStack) in rebuilt)
                    liveWorld[cell] = byStack;
            }

            Dictionary<(int X, int Y, int Z), Dictionary<string, List<TriData>>> expected =
                Bucket(VmapGeometryBuilder.BuildSurfaces(doc, options), CellSize);

            Assert.Equal(
                expected.Keys.OrderBy(k => k.X).ThenBy(k => k.Y).ThenBy(k => k.Z),
                liveWorld.Keys.OrderBy(k => k.X).ThenBy(k => k.Y).ThenBy(k => k.Z));

            foreach (((int X, int Y, int Z) cell, Dictionary<string, List<TriData>> expByStack) in expected)
            {
                Dictionary<string, List<TriData>> actByStack = liveWorld[cell];
                Assert.Equal(
                    expByStack.Keys.OrderBy(k => k, StringComparer.Ordinal),
                    actByStack.Keys.OrderBy(k => k, StringComparer.Ordinal));
                foreach (string stackKey in expByStack.Keys)
                    AssertBucketTrianglesEqual(expByStack[stackKey], actByStack[stackKey], $"{stepLabel} cell={cell}");
            }
        }

        // 1. Move brush 2 across the multi-cell floor into cell (1,0,0).
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 2 }, new Vector3(900f, 0f, 0f))));
        ApplyIncrementalAndVerify("move-onto-second-cell", expectIncremental: true);

        // 2. Create a new brush in cell (2,0,0).
        var create = new CreateBoxBrushOp(new Vector3(2100, 100, 0), new Vector3(2300, 300, 128), "textures/test/trim");
        Assert.True(session.Apply(create));
        ApplyIncrementalAndVerify("create-box", expectIncremental: true);

        // 3. Delete brush 3 from cell (3,0,0) (vacating cell (3,0,0) completely!).
        Assert.True(session.Apply(new DeleteBrushesOp(new[] { 3 })));
        ApplyIncrementalAndVerify("delete-vacate-cell", expectIncremental: true);

        // 4. Undo delete -> cell (3,0,0) reappears cleanly.
        Assert.True(session.Undo());
        ApplyIncrementalAndVerify("undo-delete", expectIncremental: true);

        // 5. Undo create -> cell (2,0,0) disappears cleanly.
        Assert.True(session.Undo());
        ApplyIncrementalAndVerify("undo-create", expectIncremental: true);

        // 6. Redo create -> cell (2,0,0) returns cleanly.
        Assert.True(session.Redo());
        ApplyIncrementalAndVerify("redo-create", expectIncremental: true);
    }

    [Fact]
    public void PatchMove_EntityEdit_AndBrushEntityBrushMove_TrackDirtyStateAccurately()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(new Vector3(100, 100, 100), new Vector3(200, 200, 200), id: 1));   // (0,0,0)
        doc.Brushes.Add(Box(new Vector3(4200, 100, 100), new Vector3(4300, 200, 200), id: 2)); // (4,0,0)
        doc.Brushes.Add(Box(new Vector3(5200, 100, 100), new Vector3(5300, 200, 200), id: 3)); // (5,0,0)
        doc.Brushes.Add(Box(new Vector3(6200, 100, 100), new Vector3(6300, 200, 200), id: 4)); // (6,0,0)
        doc.Patches.Add(FlatPatch(new Vector3(1100, 100, 100), new Vector3(1300, 300, 160), id: 1)); // (1,0,0)

        // Brush 1 is owned by a func_wall brush entity.
        var funcWall = new VmapEntity { Id = 1, ClassName = "func_wall" };
        funcWall.Fields["classname"] = "func_wall";
        funcWall.BrushIds.Add(1);
        doc.Entities.Add(funcWall);

        var session = new VmapEditSession(doc);

        // 1. Moving a brush owned by a brush entity (entity metadata unchanged) must stay incremental.
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 1 }, new Vector3(2048f, 0f, 0f))));
        HashSet<(int X, int Y, int Z)> brushEntDirty = session.ConsumeDirtyCells(CellSize, out bool brushEntFull);
        Assert.False(brushEntFull);
        Assert.Contains((0, 0, 0), brushEntDirty);
        Assert.Contains((2, 0, 0), brushEntDirty);
        Assert.DoesNotContain((4, 0, 0), brushEntDirty);

        // 2. Moving a bezier patch touches only old and new patch cells (plus undo/redo).
        Assert.True(session.Apply(new TranslatePatchesOp(new[] { 1 }, new Vector3(2048f, 0f, 0f))));
        HashSet<(int X, int Y, int Z)> patchDirty = session.ConsumeDirtyCells(CellSize, out bool patchFull);
        Assert.False(patchFull);
        Assert.Contains((1, 0, 0), patchDirty);
        Assert.Contains((3, 0, 0), patchDirty);
        Assert.DoesNotContain((5, 0, 0), patchDirty);

        Assert.True(session.Undo());
        HashSet<(int X, int Y, int Z)> patchUndoDirty = session.ConsumeDirtyCells(CellSize, out bool patchUndoFull);
        Assert.False(patchUndoFull);
        Assert.Contains((1, 0, 0), patchUndoDirty);
        Assert.Contains((3, 0, 0), patchUndoDirty);

        // 3. Creating or editing a light entity changes global lighting rig -> must flag fullRebuild.
        var createLight = new CreateEntityOp("light", new Vector3(150, 150, 250));
        Assert.True(session.Apply(createLight));
        session.ConsumeDirtyCells(CellSize, out bool lightCreateFull);
        Assert.True(lightCreateFull);

        Assert.True(session.Apply(new SetEntityKeyOp(createLight.CreatedEntityId, "light", "500")));
        session.ConsumeDirtyCells(CellSize, out bool lightKeyFull);
        Assert.True(lightKeyFull);
    }

    [Fact]
    public void BuildSurfacesForCells_EmptyTargetSetAndUnculledMode_BehaveCorrectly()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(new Vector3(100, 100, 0), new Vector3(1400, 400, 16), id: 1, "textures/test/floor"));
        doc.Brushes.Add(Box(new Vector3(200, 180, 16), new Vector3(320, 300, 160), id: 2, "textures/test/wall"));

        var options = new VmapSurfaceOptions { CullOccludedFaces = false };

        Assert.Empty(VmapGeometryBuilder.BuildSurfacesForCells(
            doc, options, new HashSet<(int X, int Y, int Z)>(), CellSize));

        var target = new HashSet<(int X, int Y, int Z)> { (0, 0, 0) };
        Dictionary<(int X, int Y, int Z), Dictionary<string, List<TriData>>> full =
            Bucket(VmapGeometryBuilder.BuildSurfaces(doc, options), CellSize);
        Dictionary<(int X, int Y, int Z), Dictionary<string, List<TriData>>> scoped =
            Bucket(VmapGeometryBuilder.BuildSurfacesForCells(doc, options, target, CellSize), CellSize);

        Assert.Single(scoped);
        Assert.True(scoped.ContainsKey((0, 0, 0)));
        foreach ((string stackKey, List<TriData> expectedTris) in full[(0, 0, 0)])
            AssertBucketTrianglesEqual(expectedTris, scoped[(0, 0, 0)][stackKey], $"unculled {stackKey}");
    }

    [Fact]
    public void IncrementalRebuildCvar_IsRegisteredUnderPerformance()
    {
        Assert.True(EditorCvarRegistry.TryGet(EditorCvarRegistry.CvarIncrementalRebuild, out EditorCvarSpec spec));
        Assert.Equal("cl_editor_incremental_rebuild", spec.Name);
        Assert.Equal(EditorSettingsPage.Performance, spec.Page);
        Assert.Equal(EditorCvarControlKind.Toggle, spec.ControlKind);
        Assert.Equal("1", spec.DefaultValue);
    }

    [Fact]
    public void VmapMapCheckJob_MatchesDirectCheckAndSupportsCancellation()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(new Vector3(-256, -256, -16), new Vector3(256, 256, 0), id: 1, "textures/test/floor"));
        doc.Brushes.Add(Box(new Vector3(0, 0, 0), new Vector3(64, 64, 48), id: 2, "textures/test/step"));
        doc.Entities.Add(new VmapEntity { Id = 10, ClassName = "info_player_deathmatch", Fields = { ["classname"] = "info_player_deathmatch", ["origin"] = "-128 0 32" } });

        IReadOnlyList<MapCheckIssue> direct = VmapMapChecker.Check(doc);
        var job = new VmapMapCheckJob(doc);
        // Mutating the live document after starting the job must not affect its snapshot.
        doc.Entities.Clear();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!job.IsCompleted && DateTime.UtcNow < deadline)
            Thread.Sleep(5);

        Assert.True(job.IsCompleted);
        Assert.True(job.TryTake(out IReadOnlyList<MapCheckIssue> background));
        Assert.Equal(direct.Select(i => (i.Severity, i.Category, i.Id)), background.Select(i => (i.Severity, i.Category, i.Id)));

        var canceledJob = new VmapMapCheckJob(doc);
        canceledJob.Cancel();
        while (!canceledJob.IsCompleted && DateTime.UtcNow < deadline)
            Thread.Sleep(5);
        Assert.True(canceledJob.IsCanceled);
        Assert.False(canceledJob.TryTake(out _));
    }

    [Fact]
    public void VmapSurfaceSnapshot_ProducesIdenticalSurfacesAndIsolatesMutations()
    {
        var doc = new VmapDocument();
        VmapBrush floor = Box(new Vector3(0, 0, 0), new Vector3(512, 512, 16), id: 1, "textures/test/floor");
        floor.Faces[0].Layers.Add(new VmapFaceLayer
        {
            Material = "textures/test/moss",
            Projection = VmapTexProjection.AxialFor(floor.Faces[0].Plane.Normal),
            Blend = VmapBlend.Vertex,
            WeightChannel = 0,
        });
        doc.Brushes.Add(floor);
        doc.Brushes.Add(Box(new Vector3(64, 64, 16), new Vector3(192, 192, 144), id: 2, "textures/test/pillar"));
        var mesh = new VmapMesh { Id = 1, Material = "textures/test/rock" };
        foreach (Vector3 corner in new Vector3[] { new(300, 300, 16), new(400, 300, 16), new(300, 400, 80) })
        {
            mesh.Positions.Add(corner);
            mesh.Normals.Add(Vector3.UnitZ);
            mesh.Uvs.Add(new Vector2(corner.X, corner.Y) / 64);
        }
        mesh.Indices.AddRange([0, 1, 2]);
        doc.Meshes.Add(mesh);

        var options = new VmapSurfaceOptions { CullOccludedFaces = true };
        IReadOnlyList<VmapSurface> expected = VmapGeometryBuilder.BuildSurfaces(doc, options);

        VmapSurfaceSnapshot snap = VmapSurfaceSnapshot.Capture(doc, options);
        Assert.Contains(expected, s => s.StackKey.Contains("rock", StringComparison.Ordinal));
        // Mutating live doc after capture must not affect hydrated surfaces.
        doc.Brushes.Clear();
        doc.Meshes.Clear();

        VmapDocument hydrated = snap.Hydrate();
        IReadOnlyList<VmapSurface> actual = VmapGeometryBuilder.BuildSurfaces(hydrated, new VmapSurfaceOptions
        {
            IncludeSky = options.IncludeSky,
            PatchSubdivisions = options.PatchSubdivisions,
            IncludeToolBrushes = true,
            CullOccludedFaces = options.CullOccludedFaces,
            BlendAtlasPageSize = options.BlendAtlasPageSize,
        });

        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].StackKey, actual[i].StackKey);
            Assert.Equal(expected[i].TriangleCount, actual[i].TriangleCount);
        }
    }
}
