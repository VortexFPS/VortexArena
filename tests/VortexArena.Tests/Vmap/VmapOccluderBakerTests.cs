using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Vmap;

public sealed class VmapOccluderBakerTests : IDisposable
{
    private const int ContentsSolid       = 0x0000_0001;
    private const int ContentsWater       = 0x0000_0020;
    private const int ContentsTranslucent = 0x2000_0000;
    private const int ContentsTrigger     = 0x4000_0000;
    private const int SurfaceNonSolid     = 0x4000;

    private readonly string _tempDir;

    public VmapOccluderBakerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vmap_occluder_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException) { }
    }

    private static VmapBrush MakeBox(
        int id,
        Vector3 min,
        Vector3 max,
        string material = "textures/stone/wall01",
        int contentFlags = ContentsSolid,
        int surfaceFlags = 0,
        int submodelIndex = 0,
        bool isDetail = false)
    {
        var brush = new VmapBrush
        {
            Id = id,
            ContentFlags = contentFlags,
            SubmodelIndex = submodelIndex,
            IsDetail = isDetail,
        };
        (Vector3 Normal, float Dist)[] planes =
        {
            (new Vector3( 1,  0,  0),  max.X),
            (new Vector3(-1,  0,  0), -min.X),
            (new Vector3( 0,  1,  0),  max.Y),
            (new Vector3( 0, -1,  0), -min.Y),
            (new Vector3( 0,  0,  1),  max.Z),
            (new Vector3( 0,  0, -1), -min.Z),
        };
        foreach ((Vector3 normal, float dist) in planes)
        {
            brush.Faces.Add(new VmapFace
            {
                Plane = new VmapPlane(normal, dist),
                Material = material,
                Projection = VmapTexProjection.AxialFor(normal),
                SurfaceFlags = surfaceFlags,
                ContentFlags = contentFlags,
            });
        }
        return brush;
    }

    private static VmapPatch MakeFlatPatch(int id, Vector3 origin, float size, string material = "textures/stone/arch01")
    {
        var patch = new VmapPatch
        {
            Id = id,
            Width = 3,
            Height = 3,
            Material = material,
            ContentFlags = ContentsSolid,
            SurfaceFlags = 0,
        };
        for (int r = 0; r < 3; r++)
        for (int c = 0; c < 3; c++)
        {
            patch.Controls.Add(origin + new Vector3(c * (size * 0.5f), r * (size * 0.5f), 0f));
            patch.ControlUvs.Add(new Vector2(c * 0.5f, r * 0.5f));
        }
        return patch;
    }

    private static VmapPatch MakeCurvedPatch(int id, Vector3 origin, float size, float bulgeZ, string material = "textures/stone/arch01")
    {
        var patch = new VmapPatch
        {
            Id = id,
            Width = 3,
            Height = 3,
            Material = material,
            ContentFlags = ContentsSolid,
            SurfaceFlags = 0,
        };
        for (int r = 0; r < 3; r++)
        for (int c = 0; c < 3; c++)
        {
            // Raise the interior control column/row so both u and v axes bend genuinely.
            float z = (r == 1 ? bulgeZ : 0f) + (c == 1 ? bulgeZ : 0f);
            patch.Controls.Add(origin + new Vector3(c * (size * 0.5f), r * (size * 0.5f), z));
            patch.ControlUvs.Add(new Vector2(c * 0.5f, r * 0.5f));
        }
        return patch;
    }

    [Fact]
    public void Bake_SingleOpaqueBox_Welds8Vertices12TrianglesWithClockwiseFrontFaces()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(1, new Vector3(0, 0, 0), new Vector3(128, 128, 128)));

        VmapOccluderBakeResult result = VmapOccluderBaker.Bake(doc);

        Assert.False(result.IsEmpty);
        Assert.Equal(1, result.SourceBrushCount);
        Assert.Equal(8, result.VertexCount);
        Assert.Equal(12, result.TriangleCount);
        Assert.True(result.WeldedVertexCount > 0);

        // Every triangle on the box must wind clockwise seen from outside (matching VmapGeometryBuilder /
        // Godot ArrayOccluder3D front-face convention under right-handed Coords.ToGodot).
        Vector3 center = new(64, 64, 64);
        for (int i = 0; i < result.Indices.Length; i += 3)
        {
            Vector3 p0 = result.QuakeVertices[result.Indices[i]];
            Vector3 p1 = result.QuakeVertices[result.Indices[i + 1]];
            Vector3 p2 = result.QuakeVertices[result.Indices[i + 2]];
            Vector3 triCenter = (p0 + p1 + p2) / 3f;
            Vector3 outward = triCenter - center;
            Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
            Assert.True(Vector3.Dot(cross, outward) < 0f,
                $"Triangle {i / 3} wound counter-clockwise instead of Q3/Godot clockwise front-face order.");
        }
    }

    [Fact]
    public void Bake_AbuttingOpaqueBoxes_SubtractsBuriedInteriorFaces()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(1, new Vector3(0, 0, 0), new Vector3(128, 128, 128)));
        doc.Brushes.Add(MakeBox(2, new Vector3(128, 0, 0), new Vector3(256, 128, 128)));

        VmapOccluderBakeResult result = VmapOccluderBaker.Bake(doc);

        // Two abutting cubes share 2 buried interior faces (4 triangles subtracted -> 20 tris instead of 24).
        Assert.Equal(2, result.SourceBrushCount);
        Assert.Equal(20, result.TriangleCount);
        Assert.Equal(12, result.VertexCount);
    }

    [Fact]
    public void Bake_ExcludesNonOpaqueSkyToolLiquidSubmodelAndEntityOwnedBrushes()
    {
        var doc = new VmapDocument();
        // 1. Valid opaque worldspawn wall
        doc.Brushes.Add(MakeBox(1, new Vector3(0, 0, 0), new Vector3(64, 64, 64), "textures/stone/brick"));
        // 2. Submodel brush (e.g. func_door with SubmodelIndex = 1)
        doc.Brushes.Add(MakeBox(2, new Vector3(200, 0, 0), new Vector3(264, 64, 64), "textures/metal/door", submodelIndex: 1));
        // 3. Entity-owned brush with SubmodelIndex = 0 (unassigned func_door)
        doc.Brushes.Add(MakeBox(3, new Vector3(400, 0, 0), new Vector3(464, 64, 64), "textures/metal/door", submodelIndex: 0));
        doc.Entities.Add(new VmapEntity { Id = 10, ClassName = "func_door", BrushIds = { 3 } });
        // 4. Translucent glass brush
        doc.Brushes.Add(MakeBox(4, new Vector3(600, 0, 0), new Vector3(664, 64, 64), "textures/glass/clear", contentFlags: ContentsSolid | ContentsTranslucent));
        // 5. Water volume
        doc.Brushes.Add(MakeBox(5, new Vector3(800, 0, 0), new Vector3(864, 64, 64), "textures/liquids/water1", contentFlags: ContentsWater));
        // 6. Trigger volume
        doc.Brushes.Add(MakeBox(6, new Vector3(1000, 0, 0), new Vector3(1064, 64, 64), "common/trigger", contentFlags: ContentsTrigger));
        // 7. Sky brush
        doc.Brushes.Add(MakeBox(7, new Vector3(1200, 0, 0), new Vector3(1264, 64, 64), "textures/skies/dusk", surfaceFlags: VmapGeometryBuilder.SurfaceSky));
        // 8. Nonsolid grate brush
        doc.Brushes.Add(MakeBox(8, new Vector3(1400, 0, 0), new Vector3(1464, 64, 64), "textures/metal/grate01", surfaceFlags: SurfaceNonSolid));
        // 9. Worldspawn brush named glass/portal by material heuristic even if content flags are plain solid
        doc.Brushes.Add(MakeBox(9, new Vector3(1600, 0, 0), new Vector3(1664, 64, 64), "textures/common/stained_glass02"));
        doc.Brushes.Add(MakeBox(10, new Vector3(1800, 0, 0), new Vector3(1864, 64, 64), "textures/effects_warpzone/portal_cam"));
        // 10. func_group brush SHOULD still be included (structural editor grouping, not a moving entity)
        doc.Brushes.Add(MakeBox(11, new Vector3(2000, 0, 0), new Vector3(2064, 64, 64), "textures/stone/pillar"));
        doc.Entities.Add(new VmapEntity { Id = 11, ClassName = "func_group", BrushIds = { 11 } });

        VmapOccluderBakeResult result = VmapOccluderBaker.Bake(doc);

        // Only brushes #1 and #11 qualify (2 boxes = 16 verts, 24 tris).
        Assert.Equal(2, result.SourceBrushCount);
        Assert.Equal(16, result.VertexCount);
        Assert.Equal(24, result.TriangleCount);
    }

    [Fact]
    public void Bake_RespectsCustomIsOpaqueMaterialPredicateAndDetailOption()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(1, new Vector3(0, 0, 0), new Vector3(64, 64, 64), "textures/custom/opaque_shader", isDetail: false));
        doc.Brushes.Add(MakeBox(2, new Vector3(200, 0, 0), new Vector3(264, 64, 64), "textures/custom/detail_trim", isDetail: true));
        doc.Brushes.Add(MakeBox(3, new Vector3(400, 0, 0), new Vector3(464, 64, 64), "textures/custom/alpha_banner", isDetail: false));

        VmapOccluderBakeResult result = VmapOccluderBaker.Bake(doc, new VmapOccluderBakeOptions
        {
            IncludeDetailBrushes = false,
            IsOpaqueMaterial = mat => !mat.Contains("alpha_banner", StringComparison.OrdinalIgnoreCase),
        });

        Assert.Equal(1, result.SourceBrushCount);
        Assert.Equal(12, result.TriangleCount);
    }

    [Fact]
    public void Bake_IncludesOpaqueBlocksAndExcludesGlassWaterFoliageLampBlocks()
    {
        var doc = new VmapDocument();
        ushort brick = doc.Blocks.InternMaterial("brick");
        ushort glass = doc.Blocks.InternMaterial("window_glass");
        ushort water = doc.Blocks.InternMaterial("water");
        ushort foliage = doc.Blocks.InternMaterial("foliage");
        ushort lamp = doc.Blocks.InternMaterial("lamp");

        // 2x2x1 solid brick wall (greedy merged into 6 faces = 12 tris)
        doc.Blocks.SetCell(new BlockCoord(0, 0, 0), new BlockCell(brick));
        doc.Blocks.SetCell(new BlockCoord(1, 0, 0), new BlockCell(brick));
        doc.Blocks.SetCell(new BlockCoord(0, 0, 1), new BlockCell(brick));
        doc.Blocks.SetCell(new BlockCoord(1, 0, 1), new BlockCell(brick));

        // Non-occluder blocks placed separately
        doc.Blocks.SetCell(new BlockCoord(5, 0, 0), new BlockCell(glass));
        doc.Blocks.SetCell(new BlockCoord(7, 0, 0), new BlockCell(water));
        doc.Blocks.SetCell(new BlockCoord(9, 0, 0), new BlockCell(foliage));
        doc.Blocks.SetCell(new BlockCoord(11, 0, 0), new BlockCell(lamp));

        VmapOccluderBakeResult result = VmapOccluderBaker.Bake(doc);

        Assert.False(result.IsEmpty);
        Assert.Equal(1, result.SourceBlockChunkCount);
        Assert.Equal(12, result.TriangleCount);
        Assert.Equal(8, result.VertexCount);
    }

    [Fact]
    public void Bake_IncludesWorldspawnOpaquePatchAndSkipsEntityOwnedPatch()
    {
        var flatDoc = new VmapDocument();
        flatDoc.Patches.Add(MakeFlatPatch(1, Vector3.Zero, 128f, "textures/stone/vault"));
        flatDoc.Patches.Add(MakeFlatPatch(2, new Vector3(256, 0, 0), 128f, "textures/stone/door_curve"));
        flatDoc.Entities.Add(new VmapEntity { Id = 20, ClassName = "func_door", PatchIds = { 2 } });

        VmapOccluderBakeResult flatWithPatches = VmapOccluderBaker.Bake(flatDoc, new VmapOccluderBakeOptions
        {
            IncludePatches = true,
            PatchSubdivisions = 2,
        });
        VmapOccluderBakeResult withoutPatches = VmapOccluderBaker.Bake(flatDoc, new VmapOccluderBakeOptions
        {
            IncludePatches = false,
        });

        Assert.Equal(1, flatWithPatches.SourcePatchCount);
        // Flat patches adaptively collapse straight axes to a single quad (2 triangles).
        Assert.Equal(2, flatWithPatches.TriangleCount);
        Assert.True(withoutPatches.IsEmpty);

        // Curved patches still honour PatchSubdivisions on both curved axes (2x2 quads = 8 triangles).
        var curvedDoc = new VmapDocument();
        curvedDoc.Patches.Add(MakeCurvedPatch(1, Vector3.Zero, 128f, bulgeZ: 48f, "textures/stone/vault"));
        curvedDoc.Patches.Add(MakeCurvedPatch(2, new Vector3(256, 0, 0), 128f, bulgeZ: 48f, "textures/stone/door_curve"));
        curvedDoc.Entities.Add(new VmapEntity { Id = 20, ClassName = "func_door", PatchIds = { 2 } });

        VmapOccluderBakeResult curvedWithPatches = VmapOccluderBaker.Bake(curvedDoc, new VmapOccluderBakeOptions
        {
            IncludePatches = true,
            PatchSubdivisions = 2,
        });

        Assert.Equal(1, curvedWithPatches.SourcePatchCount);
        Assert.Equal(8, curvedWithPatches.TriangleCount); // 2x2 quads = 8 triangles
    }

    [Fact]
    public void Bake_DropsTinySliverTrianglesBelowMinArea()
    {
        var doc = new VmapDocument();
        // 2x2x2 cube -> each face is 4 sq units -> each triangle is 2 sq units (< default 16 sq units)
        doc.Brushes.Add(MakeBox(1, new Vector3(0, 0, 0), new Vector3(2, 2, 2)));

        VmapOccluderBakeResult filtered = VmapOccluderBaker.Bake(doc, new VmapOccluderBakeOptions { MinTriangleArea = 16f });
        VmapOccluderBakeResult unfiltered = VmapOccluderBaker.Bake(doc, new VmapOccluderBakeOptions { MinTriangleArea = 0f });

        Assert.True(filtered.IsEmpty);
        Assert.Equal(12, filtered.DroppedSliverCount);
        Assert.Equal(12, unfiltered.TriangleCount);
    }

    [Fact]
    public void Bake_IsDeterministicAndRoundTripsThroughP6CachePreservingSiblingBlobs()
    {
        var doc = new VmapDocument { Manifest = new VmapManifest { Name = "occ_arena" } };
        doc.Brushes.Add(MakeBox(1, new Vector3(-256, -256, -32), new Vector3(256, 256, 0)));
        doc.Brushes.Add(MakeBox(2, new Vector3(-256, -256, 0), new Vector3(-224, 256, 256)));
        ushort stone = doc.Blocks.InternMaterial("stone");
        doc.Blocks.SetCell(new BlockCoord(4, 4, 0), new BlockCell(stone));

        VmapOccluderBakeResult r1 = VmapOccluderBaker.Bake(doc);
        VmapOccluderBakeResult r2 = VmapOccluderBaker.Bake(doc);
        byte[] blob1 = r1.EncodeBlob();
        byte[] blob2 = r2.EncodeBlob();

        Assert.Equal(blob1, blob2);
        Assert.True(VmapBuildCache.TryDecodeOccluderBlob(blob1, out Vector3[] decodedVerts, out int[] decodedIndices));
        Assert.Equal(r1.QuakeVertices, decodedVerts);
        Assert.Equal(r1.Indices, decodedIndices);

        // Seed baked.vcache with existing lightmaps & decor blobs, then run BakeAndSave and verify both survive.
        string docHash = VmapBuildCache.ComputeDocumentHash(doc);
        byte[] fakeLightmaps = { 1, 2, 3, 4, 5 };
        byte[] fakeDecor = { 9, 8, 7, 6 };
        VmapBuildCache.SaveBaked(_tempDir, docHash, new VmapBakedCache
        {
            DocumentHash = docHash,
            RecipeHash = "recipe-123",
            Blobs =
            {
                [VmapBakedCache.LightmapsBlob] = fakeLightmaps,
                [VmapBakedCache.DecorBlob] = fakeDecor,
            },
            BlobVersions =
            {
                [VmapBakedCache.LightmapsBlob] = 1,
                [VmapBakedCache.DecorBlob] = 1,
            },
        });

        VmapOccluderBakeResult saved = VmapOccluderBaker.BakeAndSave(doc, _tempDir, docHash);
        Assert.False(saved.IsEmpty);

        Assert.True(VmapBuildCache.TryLoadBaked(_tempDir, docHash, out VmapBakedCache? loaded, out string? missReason));
        Assert.Null(missReason);
        Assert.NotNull(loaded);
        Assert.Equal("recipe-123", loaded!.RecipeHash);
        Assert.Equal(fakeLightmaps, loaded.Blobs[VmapBakedCache.LightmapsBlob]);
        Assert.Equal(fakeDecor, loaded.Blobs[VmapBakedCache.DecorBlob]);
        Assert.True(loaded.TryGetBlob(VmapBakedCache.OccludersBlob, out byte[]? loadedOccBlob));
        Assert.Equal(blob1, loadedOccBlob);

        // Mutating the document invalidates the hash so stale occluders are never silently served.
        doc.Brushes.Add(MakeBox(99, new Vector3(512, 0, 0), new Vector3(576, 64, 64)));
        string mutatedHash = VmapBuildCache.ComputeDocumentHash(doc);
        Assert.False(VmapBuildCache.TryLoadBaked(_tempDir, mutatedHash, out _, out string? staleReason));
        Assert.Contains("stale", staleReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("textures/stone/brick_wall", true)]
    [InlineData("textures/metal/steel_plate_02", true)]
    [InlineData("textures/common/caulk", false)]
    [InlineData("textures/common/nodraw", false)]
    [InlineData("textures/skies/night_skybox", false)]
    [InlineData("textures/glass/window_blue", false)]
    [InlineData("textures/liquids/water_clear", false)]
    [InlineData("textures/metal/floor_grate01", false)]
    [InlineData("textures/effects_warpzone/portal", false)]
    [InlineData("textures/foliage/ivy_vines", false)]
    [InlineData("electro_plasma_hull", false)]
    public void IsLikelyOpaqueMaterial_ClassifiesConservatively(string material, bool expectedOpaque)
    {
        Assert.Equal(expectedOpaque, VmapOccluderBaker.IsLikelyOpaqueMaterial(material));
    }

    [Fact]
    public void IsShaderOpaqueOccluder_RejectsAlphaTestAndBlendedStagesWithoutSurfaceParmTrans()
    {
        // Regression test for shaders like electro_plasma_hull (alphaFunc GE128, no surfaceparm trans)
        // and blended stages without surfaceparm trans.
        var parsed = VortexArena.Formats.Materials.Q3ShaderParser.Parse("""
            electro_plasma_hull
            {
                {
                    map textures/electro_plasma_hull.tga
                    alphaFunc GE128
                    rgbGen Vertex
                }
            }
            blended_glass_no_parm
            {
                {
                    map textures/glass.tga
                    blendFunc blend
                }
            }
            solid_brick
            {
                {
                    map $lightmap
                    rgbGen identity
                }
                {
                    map textures/stone/brick.tga
                    blendFunc filter
                }
            }
            """);

        Assert.False(VmapOccluderBaker.IsShaderOpaqueOccluder(parsed["electro_plasma_hull"]));
        Assert.False(VmapOccluderBaker.IsShaderOpaqueOccluder(parsed["blended_glass_no_parm"]));
        Assert.True(VmapOccluderBaker.IsShaderOpaqueOccluder(parsed["solid_brick"]));
    }

    [Fact]
    public void BakeAndSave_WhenEmpty_ClearsStaleOccluderBlobWhilePreservingSiblingBlobs()
    {
        var doc = new VmapDocument { Manifest = new VmapManifest { Name = "empty_rebake" } };
        doc.Brushes.Add(MakeBox(1, new Vector3(0, 0, 0), new Vector3(2, 2, 2))); // all faces below MinTriangleArea=16
        string docHash = VmapBuildCache.ComputeDocumentHash(doc);

        byte[] fakeLightmaps = { 1, 2, 3 };
        byte[] staleOcc = VmapBuildCache.EncodeOccluderBlob(
            new[] { Vector3.Zero, Vector3.UnitX * 64, Vector3.UnitY * 64 }, new[] { 0, 1, 2 });
        VmapBuildCache.SaveBaked(_tempDir, docHash, new VmapBakedCache
        {
            DocumentHash = docHash,
            Blobs =
            {
                [VmapBakedCache.LightmapsBlob] = fakeLightmaps,
                [VmapBakedCache.OccludersBlob] = staleOcc,
            },
            BlobVersions =
            {
                [VmapBakedCache.LightmapsBlob] = 1,
                [VmapBakedCache.OccludersBlob] = VmapBuildCache.OccluderBlobVersion,
            },
        });

        VmapOccluderBakeResult rebake = VmapOccluderBaker.BakeAndSave(doc, _tempDir, docHash);
        Assert.True(rebake.IsEmpty);

        Assert.True(VmapBuildCache.TryLoadBaked(_tempDir, docHash, out VmapBakedCache? loaded, out _));
        Assert.NotNull(loaded);
        Assert.Equal(fakeLightmaps, loaded!.Blobs[VmapBakedCache.LightmapsBlob]);
        Assert.False(loaded.Blobs.ContainsKey(VmapBakedCache.OccludersBlob));
        Assert.False(loaded.BlobVersions.ContainsKey(VmapBakedCache.OccludersBlob));
    }

    [Fact]
    public void CommandFinder_ExposesBakeOccludersCommand()
    {
        IReadOnlyList<EditorCommandEntry> hits = EditorCommandFinderModel.Search("editor_bake_occluders");
        Assert.Contains(hits, e => string.Equals(e.Command, "editor_bake_occluders", StringComparison.OrdinalIgnoreCase));
    }
}
