using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Covers the F2 blend-map shader data pipeline: CPU atlas page rasterization (including 2-texel replicated
/// gutters and multi-page overflow), per-vertex blend-atlas UV2 generation and page-keyed surface batching in
/// <see cref="VmapGeometryBuilder"/>, and channel mask mapping on <see cref="VmapSurface"/>.
/// </summary>
public class VmapBlendShaderTests
{
    private static VmapBrush Box(Vector3 mins, Vector3 maxs, int id = 1, string material = "textures/test/wall")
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

    private static VmapFaceLayer MossLayer(int channel = 0, VmapBlend blend = VmapBlend.Vertex) => new()
    {
        Material = "textures/exx/moss01",
        Projection = VmapTexProjection.AxialFor(Vector3.UnitZ),
        Blend = blend,
        WeightChannel = channel,
    };

    private static VmapBlendMap PatternMap(int id, int width, int height, byte tag = 0)
    {
        var texels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                texels[i + 0] = (byte)((x * 17 + tag * 31 + 11) & 0xFF);
                texels[i + 1] = (byte)((y * 23 + tag * 13 + 37) & 0xFF);
                texels[i + 2] = (byte)(((x + y) * 19 + tag * 7 + 53) & 0xFF);
                texels[i + 3] = (byte)(((x * 3 + y * 5 + tag * 41) + 97) & 0xFF);
            }
        }
        return new VmapBlendMap
        {
            Id = id,
            Width = width,
            Height = height,
            UnitsPerTexel = 4f,
            Projection = VmapTexProjection.AxialFor(Vector3.UnitZ, 1f),
            Texels = texels,
        };
    }

    private static (byte R, byte G, byte B, byte A) ReadPixel(byte[] buffer, int stride, int x, int y)
    {
        int i = (y * stride + x) * 4;
        return (buffer[i], buffer[i + 1], buffer[i + 2], buffer[i + 3]);
    }

    // ---------------------------------------------------------------- RasterizePages / RasterizePage

    [Fact]
    public void RasterizePages_EmptyDocument_ReturnsEmptyArray()
    {
        var doc = new VmapDocument();
        VmapBlendAtlas atlas = VmapBlendAtlas.Build(doc);

        Assert.Empty(atlas.RasterizePages(doc));
    }

    [Fact]
    public void RasterizePages_PlacesInteriorTexelsAndReplicatesTwoTexelGutterOnAllSidesAndCorners()
    {
        const int pageSize = 64;
        VmapBlendMap map = PatternMap(id: 1, width: 8, height: 6, tag: 3);
        var doc = new VmapDocument();
        doc.BlendMaps.Add(map);

        VmapBlendAtlas atlas = VmapBlendAtlas.Build(doc, pageSize);
        Assert.Equal(1, atlas.PageCount);

        byte[][] pages = atlas.RasterizePages(doc);
        Assert.Single(pages);
        byte[] page = pages[0];
        Assert.Equal(pageSize * pageSize * 4, page.Length);

        VmapBlendAtlas.Slot slot = atlas.Slots[1];
        Assert.Equal(0, slot.Page);
        Assert.Equal(VmapBlendAtlas.Gutter, slot.X);
        Assert.Equal(VmapBlendAtlas.Gutter, slot.Y);

        // 1. Exact interior RGBA texels.
        for (int sy = 0; sy < map.Height; sy++)
            for (int sx = 0; sx < map.Width; sx++)
            {
                Assert.Equal(
                    ReadPixel(map.Texels, map.Width, sx, sy),
                    ReadPixel(page, pageSize, slot.X + sx, slot.Y + sy));
            }

        // 2. All 4 gutter edges (2 texels wide) and all 4 corner blocks (2x2 texels each).
        int g = VmapBlendAtlas.Gutter;
        for (int dy = slot.Y - g; dy < slot.Y + slot.Height + g; dy++)
        {
            for (int dx = slot.X - g; dx < slot.X + slot.Width + g; dx++)
            {
                int clampedX = Math.Clamp(dx - slot.X, 0, map.Width - 1);
                int clampedY = Math.Clamp(dy - slot.Y, 0, map.Height - 1);
                Assert.Equal(
                    ReadPixel(map.Texels, map.Width, clampedX, clampedY),
                    ReadPixel(page, pageSize, dx, dy));
            }
        }

        // Explicitly verify each of the 4 outer corners at distance 2 from the slot.
        Assert.Equal(ReadPixel(map.Texels, map.Width, 0, 0),
            ReadPixel(page, pageSize, slot.X - g, slot.Y - g));
        Assert.Equal(ReadPixel(map.Texels, map.Width, map.Width - 1, 0),
            ReadPixel(page, pageSize, slot.X + slot.Width + g - 1, slot.Y - g));
        Assert.Equal(ReadPixel(map.Texels, map.Width, 0, map.Height - 1),
            ReadPixel(page, pageSize, slot.X - g, slot.Y + slot.Height + g - 1));
        Assert.Equal(ReadPixel(map.Texels, map.Width, map.Width - 1, map.Height - 1),
            ReadPixel(page, pageSize, slot.X + slot.Width + g - 1, slot.Y + slot.Height + g - 1));

        // 3. Pixels outside slot + gutter stay zeroed.
        Assert.Equal((0, 0, 0, 0), ReadPixel(page, pageSize, slot.X + slot.Width + g, slot.Y));
        Assert.Equal((0, 0, 0, 0), ReadPixel(page, pageSize, slot.X, slot.Y + slot.Height + g));
        Assert.Equal((0, 0, 0, 0), ReadPixel(page, pageSize, pageSize - 1, pageSize - 1));
    }

    [Fact]
    public void RasterizePages_MultipleMapsOnOnePageAndOverflowAcrossMultiplePages()
    {
        const int pageSize = 64;
        // Each 28x28 map occupies (28 + 4) = 32 texels, so exactly 4 fit on one 64x64 page (2x2 shelves).
        // Adding a 5th and 6th forces a second page.
        var doc = new VmapDocument();
        for (int id = 1; id <= 6; id++)
            doc.BlendMaps.Add(PatternMap(id, width: 28, height: 28, tag: (byte)id));

        VmapBlendAtlas atlas = VmapBlendAtlas.Build(doc, pageSize);
        Assert.Equal(2, atlas.PageCount);

        byte[][] pages = atlas.RasterizePages(doc);
        Assert.Equal(2, pages.Length);

        foreach (VmapBlendMap map in doc.BlendMaps)
        {
            VmapBlendAtlas.Slot slot = atlas.Slots[map.Id];
            byte[] page = pages[slot.Page];

            // Verify every interior pixel and its 2-texel gutter without cross-slot bleed.
            int g = VmapBlendAtlas.Gutter;
            for (int dy = slot.Y - g; dy < slot.Y + slot.Height + g; dy++)
                for (int dx = slot.X - g; dx < slot.X + slot.Width + g; dx++)
                {
                    int sx = Math.Clamp(dx - slot.X, 0, map.Width - 1);
                    int sy = Math.Clamp(dy - slot.Y, 0, map.Height - 1);
                    Assert.Equal(
                        ReadPixel(map.Texels, map.Width, sx, sy),
                        ReadPixel(page, pageSize, dx, dy));
                }
        }

        // Single-page RasterizePage into a dirty reused buffer clears stale data and matches RasterizePages.
        byte[] reused = new byte[pageSize * pageSize * 4];
        Array.Fill(reused, (byte)0xAB);
        atlas.RasterizePage(doc, 1, reused);
        Assert.Equal(pages[1], reused);
    }

    [Fact]
    public void MatchesDocumentLayout_TrueForInPlaceTexelEditsAndFalseWhenMapsChange()
    {
        var doc = new VmapDocument();
        doc.BlendMaps.Add(PatternMap(1, 16, 16, tag: 1));
        VmapBlendAtlas atlas = VmapBlendAtlas.Build(doc, pageSize: 64);

        Assert.True(atlas.MatchesDocumentLayout(doc));

        // Mutating texels in place (a paint stroke) preserves the layout.
        doc.BlendMaps[0].Texels[0] ^= 0xFF;
        Assert.True(atlas.MatchesDocumentLayout(doc));

        // Adding a new blend map invalidates the layout so the caller knows to rebuild UV2s.
        doc.BlendMaps.Add(PatternMap(2, 16, 16, tag: 2));
        Assert.False(atlas.MatchesDocumentLayout(doc));
    }

    // ---------------------------------------------------------------- VmapGeometryBuilder UV2 & page keying

    [Fact]
    public void BuildSurfaces_UnpaintedFacesHaveNegativePageAndEmptyBlendUvs()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(128, 128, 64), id: 1));

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(doc, new VmapSurfaceOptions());

        VmapSurface surface = Assert.Single(surfaces);
        Assert.Equal(-1, surface.BlendAtlasPage);
        Assert.Empty(surface.BlendUvs);
        Assert.Equal("textures/test/wall", surface.StackKey);
    }

    [Fact]
    public void BuildSurfaces_FaceWithMissingBlendMapFallsBackToUnpainted()
    {
        var doc = new VmapDocument();
        VmapBrush brush = Box(Vector3.Zero, new Vector3(128, 128, 64), id: 1);
        brush.Faces[4].BlendMapId = 999; // dangling id, no blend map in doc
        doc.Brushes.Add(brush);

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(doc, new VmapSurfaceOptions());

        VmapSurface surface = Assert.Single(surfaces);
        Assert.Equal(-1, surface.BlendAtlasPage);
        Assert.Empty(surface.BlendUvs);
    }

    [Fact]
    public void BuildSurfaces_PaintedFaceEmitsBlendUvsStrictlyInsideHalfTexelInsetSlotBounds()
    {
        var doc = new VmapDocument();
        VmapBrush brush = Box(Vector3.Zero, new Vector3(256, 256, 64), id: 1);
        brush.Faces[4].Layers.Add(MossLayer(channel: 0));
        doc.Brushes.Add(brush);

        // Face 4 is +Z (256x256 -> 64x64 blend map at 4 units/texel).
        var make = new CreateBlendMapOp(brushId: 1, faceIndex: 4, unitsPerTexel: 4f);
        Assert.True(make.Apply(doc));

        const int pageSize = 256;
        VmapBlendAtlas atlas = VmapBlendAtlas.Build(doc, pageSize);
        VmapBlendAtlas.Slot slot = atlas.Slots[make.BlendMapId];
        VmapBlendMap bm = doc.FindBlendMap(make.BlendMapId)!;

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(
            doc, new VmapSurfaceOptions { BlendAtlasPageSize = pageSize });

        // 1 unpainted surface (5 remaining faces) + 1 painted layered surface (+Z face).
        Assert.Equal(2, surfaces.Count);

        VmapSurface unpainted = Assert.Single(surfaces, s => s.BlendAtlasPage < 0);
        Assert.Equal(-1, unpainted.BlendAtlasPage);
        Assert.Empty(unpainted.BlendUvs);
        Assert.Equal(10, unpainted.TriangleCount);

        VmapSurface painted = Assert.Single(surfaces, s => s.BlendAtlasPage >= 0);
        Assert.Equal(slot.Page, painted.BlendAtlasPage);
        Assert.Equal(painted.Positions.Count, painted.BlendUvs.Count);
        Assert.Equal(4, painted.BlendUvs.Count); // 1 quad face = 4 vertices

        float minU = (slot.X + 0.5f) / pageSize;
        float maxU = (slot.X + slot.Width - 0.5f) / pageSize;
        float minV = (slot.Y + 0.5f) / pageSize;
        float maxV = (slot.Y + slot.Height - 0.5f) / pageSize;

        for (int i = 0; i < painted.Positions.Count; i++)
        {
            Vector2 uv2 = painted.BlendUvs[i];
            Assert.InRange(uv2.X, minU - 1e-6f, maxU + 1e-6f);
            Assert.InRange(uv2.Y, minV - 1e-6f, maxV + 1e-6f);

            // Exact match against atlas TryToAtlasUv.
            Assert.True(atlas.TryToAtlasUv(bm.Id, bm.Projection.Evaluate(painted.Positions[i]), out int p, out Vector2 expected));
            Assert.Equal(painted.BlendAtlasPage, p);
            Assert.Equal(expected.X, uv2.X, 6);
            Assert.Equal(expected.Y, uv2.Y, 6);
        }
    }

    [Fact]
    public void BuildSurfaces_TwoPaintedFacesOnDifferentAtlasPagesStayInSeparateSurfacesWithDistinctStackKeys()
    {
        var doc = new VmapDocument();
        // Two brushes with identical base + overlay material stack on face 4 (+Z).
        VmapBrush b1 = Box(new Vector3(0, 0, 0), new Vector3(256, 256, 64), id: 1);
        VmapBrush b2 = Box(new Vector3(320, 0, 0), new Vector3(576, 256, 64), id: 2);
        b1.Faces[4].Layers.Add(MossLayer(channel: 1));
        b2.Faces[4].Layers.Add(MossLayer(channel: 1));
        doc.Brushes.Add(b1);
        doc.Brushes.Add(b2);

        // At 4 units/texel each 256x256 face creates a 64x64 map (68x68 with gutter).
        // With pageSize = 96, only one 68x68 slot fits per page, forcing page 0 and page 1.
        var op1 = new CreateBlendMapOp(1, 4, unitsPerTexel: 4f);
        var op2 = new CreateBlendMapOp(2, 4, unitsPerTexel: 4f);
        Assert.True(op1.Apply(doc));
        Assert.True(op2.Apply(doc));

        const int pageSize = 96;
        VmapBlendAtlas atlas = VmapBlendAtlas.Build(doc, pageSize);
        Assert.Equal(2, atlas.PageCount);
        Assert.NotEqual(atlas.Slots[op1.BlendMapId].Page, atlas.Slots[op2.BlendMapId].Page);

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(
            doc, new VmapSurfaceOptions { BlendAtlasPageSize = pageSize });

        List<VmapSurface> painted = surfaces.Where(s => s.BlendAtlasPage >= 0).ToList();
        Assert.Equal(2, painted.Count);
        Assert.NotEqual(painted[0].BlendAtlasPage, painted[1].BlendAtlasPage);
        Assert.NotEqual(painted[0].StackKey, painted[1].StackKey);
        Assert.All(painted, s => Assert.Equal(s.Positions.Count, s.BlendUvs.Count));
    }

    [Fact]
    public void BuildSurfaces_PlainAndPaintedFacesSharingSameMaterialStackGetDistinctStackKeys()
    {
        var doc = new VmapDocument();
        // Both brushes have the exact same material stack (base + moss overlay) on face 4,
        // and the exact same plain material on all other faces.
        // Only brush 1 gets a blend map on face 4 (layered) and face 0 (plain single-layer).
        VmapBrush b1 = Box(new Vector3(0, 0, 0), new Vector3(128, 128, 64), id: 1);
        VmapBrush b2 = Box(new Vector3(200, 0, 0), new Vector3(328, 128, 64), id: 2);
        b1.Faces[4].Layers.Add(MossLayer(channel: 0));
        b2.Faces[4].Layers.Add(MossLayer(channel: 0));
        doc.Brushes.Add(b1);
        doc.Brushes.Add(b2);

        Assert.True(new CreateBlendMapOp(1, 4, unitsPerTexel: 8f).Apply(doc));
        Assert.True(new CreateBlendMapOp(1, 0, unitsPerTexel: 8f).Apply(doc));

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(doc, new VmapSurfaceOptions());

        // Expect 4 distinct surfaces:
        //  1) plain unpainted
        //  2) plain painted (page 0)
        //  3) layered unpainted
        //  4) layered painted (page 0)
        Assert.Equal(4, surfaces.Count);

        VmapSurface plainUnpainted = Assert.Single(surfaces, s => s.ExtraLayers.Count == 0 && s.BlendAtlasPage < 0);
        VmapSurface plainPainted = Assert.Single(surfaces, s => s.ExtraLayers.Count == 0 && s.BlendAtlasPage == 0);
        VmapSurface layeredUnpainted = Assert.Single(surfaces, s => s.ExtraLayers.Count == 1 && s.BlendAtlasPage < 0);
        VmapSurface layeredPainted = Assert.Single(surfaces, s => s.ExtraLayers.Count == 1 && s.BlendAtlasPage == 0);

        Assert.Equal("textures/test/wall", plainUnpainted.StackKey);
        Assert.Empty(plainUnpainted.BlendUvs);
        Assert.Empty(layeredUnpainted.BlendUvs);
        Assert.Equal(plainPainted.Positions.Count, plainPainted.BlendUvs.Count);
        Assert.Equal(layeredPainted.Positions.Count, layeredPainted.BlendUvs.Count);

        var distinctKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            plainUnpainted.StackKey,
            plainPainted.StackKey,
            layeredUnpainted.StackKey,
            layeredPainted.StackKey,
        };
        Assert.Equal(4, distinctKeys.Count);
    }

    [Fact]
    public void BuildSurfaces_TwoPaintedFacesOnSameAtlasPageBatchIntoOneSurface()
    {
        var doc = new VmapDocument();
        VmapBrush b1 = Box(new Vector3(0, 0, 0), new Vector3(128, 128, 64), id: 1);
        VmapBrush b2 = Box(new Vector3(200, 0, 0), new Vector3(328, 128, 64), id: 2);
        b1.Faces[4].Layers.Add(MossLayer(channel: 0));
        b2.Faces[4].Layers.Add(MossLayer(channel: 0));
        doc.Brushes.Add(b1);
        doc.Brushes.Add(b2);

        var op1 = new CreateBlendMapOp(1, 4, unitsPerTexel: 8f);
        var op2 = new CreateBlendMapOp(2, 4, unitsPerTexel: 8f);
        Assert.True(op1.Apply(doc));
        Assert.True(op2.Apply(doc));

        VmapBlendAtlas atlas = VmapBlendAtlas.Build(doc);
        Assert.Equal(1, atlas.PageCount);
        Assert.Equal(0, atlas.Slots[op1.BlendMapId].Page);
        Assert.Equal(0, atlas.Slots[op2.BlendMapId].Page);

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(doc, new VmapSurfaceOptions());
        VmapSurface batched = Assert.Single(surfaces, s => s.BlendAtlasPage == 0);
        Assert.Equal(4, batched.TriangleCount); // 2 quad faces merged into 1 draw surface
        Assert.Equal(8, batched.Positions.Count);
        Assert.Equal(batched.Positions.Count, batched.BlendUvs.Count);
    }

    [Fact]
    public void BucketSurfaceTriangles_SeparatesPaintedPagesAndUnpaintedFacesWithinSameCell()
    {
        var doc = new VmapDocument();
        // Three brushes inside the same 1024-unit cell (0, 0, 0), all sharing the same material stack on face 4.
        VmapBrush b0 = Box(new Vector3(0, 0, 0), new Vector3(256, 256, 64), id: 1);
        VmapBrush b1 = Box(new Vector3(300, 0, 0), new Vector3(556, 256, 64), id: 2);
        VmapBrush b2 = Box(new Vector3(600, 0, 0), new Vector3(856, 256, 64), id: 3);
        b0.Faces[4].Layers.Add(MossLayer(channel: 0));
        b1.Faces[4].Layers.Add(MossLayer(channel: 0));
        b2.Faces[4].Layers.Add(MossLayer(channel: 0));
        doc.Brushes.Add(b0);
        doc.Brushes.Add(b1);
        doc.Brushes.Add(b2);

        // Give b1 and b2 64x64 blend maps forced onto page 0 and page 1 via pageSize = 96; leave b0 unpainted.
        Assert.True(new CreateBlendMapOp(2, 4, unitsPerTexel: 4f).Apply(doc));
        Assert.True(new CreateBlendMapOp(3, 4, unitsPerTexel: 4f).Apply(doc));

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(
            doc, new VmapSurfaceOptions { BlendAtlasPageSize = 96 });

        var cells = new Dictionary<(int X, int Y, int Z), Dictionary<string, (int Page, int Triangles)>>();
        foreach (VmapSurface surface in surfaces)
        {
            VmapGeometryBuilder.BucketSurfaceTriangles(
                cells,
                surface,
                1024f,
                static s => (s.BlendAtlasPage, 0),
                static (bucket, s, _, _, _) => { _ = bucket; _ = s; });
        }

        Dictionary<string, (int Page, int Triangles)> cell0 = Assert.Single(cells).Value;
        // 4 buckets in cell (0,0,0): plain unpainted, layered unpainted, layered page 0, layered page 1.
        Assert.Equal(4, cell0.Count);
        Assert.Contains(cell0.Values, b => b.Page == 0);
        Assert.Contains(cell0.Values, b => b.Page == 1);
    }

    [Fact]
    public void ComputeStackKey_IncludesBlendAtlasPageWithBackwardCompatibleDefault()
    {
        const string mat = "textures/test/wall";
        VmapFaceLayer[] layers = { MossLayer(channel: 2) };

        // Default blendAtlasPage = -1 preserves verbatim base material and existing layered keys.
        Assert.Equal(mat, VmapSurface.ComputeStackKey(mat, null));
        Assert.Equal(mat, VmapSurface.ComputeStackKey(mat, null, -1));
        Assert.Equal(VmapSurface.ComputeStackKey(mat, layers), VmapSurface.ComputeStackKey(mat, layers, -1));

        // Non-negative atlas pages distinguish plain vs painted and page 0 vs page 1.
        string plainPage0 = VmapSurface.ComputeStackKey(mat, null, 0);
        string plainPage1 = VmapSurface.ComputeStackKey(mat, null, 1);
        Assert.NotEqual(mat, plainPage0);
        Assert.NotEqual(plainPage0, plainPage1);

        string layeredUnpainted = VmapSurface.ComputeStackKey(mat, layers, -1);
        string layeredPage0 = VmapSurface.ComputeStackKey(mat, layers, 0);
        string layeredPage1 = VmapSurface.ComputeStackKey(mat, layers, 1);
        Assert.NotEqual(layeredUnpainted, layeredPage0);
        Assert.NotEqual(layeredPage0, layeredPage1);
        Assert.NotEqual(layeredUnpainted, layeredPage1);

        // Direct VmapSurface construction derives StackKey including BlendAtlasPage.
        var direct = new VmapSurface { Material = mat, ExtraLayers = layers, BlendAtlasPage = 2 };
        Assert.Equal(VmapSurface.ComputeStackKey(mat, layers, 2), direct.StackKey);
    }

    // ---------------------------------------------------------------- WeightChannelMask

    [Fact]
    public void WeightChannelMask_MapsChannelsZeroThroughThreeToRgbaUnitVectorsAndInvalidToZero()
    {
        Assert.Equal(new Vector4(1f, 0f, 0f, 0f), VmapSurface.WeightChannelMask(0));
        Assert.Equal(new Vector4(0f, 1f, 0f, 0f), VmapSurface.WeightChannelMask(1));
        Assert.Equal(new Vector4(0f, 0f, 1f, 0f), VmapSurface.WeightChannelMask(2));
        Assert.Equal(new Vector4(0f, 0f, 0f, 1f), VmapSurface.WeightChannelMask(3));

        Assert.Equal(Vector4.Zero, VmapSurface.WeightChannelMask(-1));
        Assert.Equal(Vector4.Zero, VmapSurface.WeightChannelMask(4));
        Assert.Equal(Vector4.Zero, VmapSurface.WeightChannelMask(int.MinValue));
    }
}
