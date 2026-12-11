using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for P3 lightmap &amp; deluxemap atlas packing, luxel projection, half-texel UV mapping,
/// parallel sqrt-HDR baking with 2-texel clamped gutters, deterministic binary serialization,
/// geometry-builder UV2/F2 coexistence, and editor cvar registry entries.
/// </summary>
public class VmapLightmapAtlasTests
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

    private static VmapBrush Ramp(int id = 1, string material = "textures/test/ramp")
    {
        // A 128x128x128 wedge cut diagonally by normal (0, -1, 1)/sqrt(2) through (0,0,0) -> (0,128,128).
        var b = new VmapBrush { Id = id, ContentFlags = 1 };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
        });
        Face(new Vector3(1, 0, 0), 128f);
        Face(new Vector3(-1, 0, 0), 0f);
        Face(new Vector3(0, 1, 0), 128f);
        Face(new Vector3(0, 0, -1), 0f);
        Vector3 slopeN = Vector3.Normalize(new Vector3(0f, -1f, 1f));
        Face(slopeN, 0f);
        return b;
    }

    private static (byte R, byte G, byte B, byte A) ReadPixel(byte[] buffer, int stride, int x, int y)
    {
        int i = (y * stride + x) * 4;
        return (buffer[i], buffer[i + 1], buffer[i + 2], buffer[i + 3]);
    }

    // ---------------------------------------------------------------- BuildCharts: sizing, clamping, determinism

    [Fact]
    public void BuildCharts_SizesFromFaceWindingsAndClampsToRangeFourThroughTwoFiftySix()
    {
        var doc = new VmapDocument();
        // Tiny 16x16x16 brush at 16u luxel -> 1x1 clamped up to 4x4.
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(16, 16, 16), id: 1));
        // Standard 128x256x64 brush at 16u luxel -> top (+Z) is 128x256 -> 8x16; +X is 256x64 -> 16x4.
        doc.Brushes.Add(Box(new Vector3(256, 0, 0), new Vector3(384, 256, 64), id: 2));
        // Giant 8192x8192x64 brush at 16u luxel -> 512x512 clamped down to 256x256 on +Z/-Z faces.
        doc.Brushes.Add(Box(new Vector3(1024, 0, 0), new Vector3(9216, 8192, 64), id: 3));

        VmapLightmapAtlas atlas = VmapLightmapAtlas.BuildCharts(doc, new VmapSurfaceOptions(), luxelSize: 16f, pageSize: 1024);

        Assert.False(atlas.IsEmpty);
        Assert.Equal(18, atlas.Charts.Count);
        Assert.Equal(18, atlas.Slots.Count);

        // Brush 1: all 6 faces clamped to minimum 4x4.
        for (int f = 0; f < 6; f++)
        {
            VmapLightmapChart c = atlas.Charts[(1, f)];
            Assert.Equal(VmapLightmapAtlas.MinChartSide, c.Width);
            Assert.Equal(VmapLightmapAtlas.MinChartSide, c.Height);
        }

        // Brush 2: face 4 (+Z) spans 128 along X and 256 along Y -> 8x16 luxels.
        VmapLightmapChart midTop = atlas.Charts[(2, 4)];
        Assert.Equal(8, midTop.Width);
        Assert.Equal(16, midTop.Height);
        // Brush 2: face 0 (+X) spans 256 along Y and 64 along Z -> 16x4 luxels.
        VmapLightmapChart midEast = atlas.Charts[(2, 0)];
        Assert.Equal(16, midEast.Width);
        Assert.Equal(4, midEast.Height);

        // Brush 3: face 4 (+Z) clamped to maximum 256x256.
        VmapLightmapChart giantTop = atlas.Charts[(3, 4)];
        Assert.Equal(VmapLightmapAtlas.MaxChartSide, giantTop.Width);
        Assert.Equal(VmapLightmapAtlas.MaxChartSide, giantTop.Height);

        // Every chart obeys [4..256] bounds.
        Assert.All(atlas.Charts.Values, c =>
        {
            Assert.InRange(c.Width, VmapLightmapAtlas.MinChartSide, VmapLightmapAtlas.MaxChartSide);
            Assert.InRange(c.Height, VmapLightmapAtlas.MinChartSide, VmapLightmapAtlas.MaxChartSide);
        });
    }

    [Fact]
    public void BuildCharts_IsDeterministicAcrossCallsAndBrushInsertionOrder()
    {
        var docA = new VmapDocument();
        docA.Brushes.Add(Box(new Vector3(0, 0, 0), new Vector3(128, 64, 96), id: 10));
        docA.Brushes.Add(Box(new Vector3(200, 0, 0), new Vector3(456, 192, 64), id: 2));
        docA.Brushes.Add(Box(new Vector3(600, 0, 0), new Vector3(728, 320, 128), id: 5));

        var docB = new VmapDocument();
        // Same brushes inserted in reverse order.
        docB.Brushes.Add(Box(new Vector3(600, 0, 0), new Vector3(728, 320, 128), id: 5));
        docB.Brushes.Add(Box(new Vector3(0, 0, 0), new Vector3(128, 64, 96), id: 10));
        docB.Brushes.Add(Box(new Vector3(200, 0, 0), new Vector3(456, 192, 64), id: 2));

        VmapLightmapAtlas a1 = VmapLightmapAtlas.BuildCharts(docA, new VmapSurfaceOptions(), luxelSize: 16f, pageSize: 128);
        VmapLightmapAtlas a2 = VmapLightmapAtlas.BuildCharts(docA, new VmapSurfaceOptions(), luxelSize: 16f, pageSize: 128);
        VmapLightmapAtlas b = VmapLightmapAtlas.BuildCharts(docB, new VmapSurfaceOptions(), luxelSize: 16f, pageSize: 128);

        Assert.Equal(a1.PageCount, a2.PageCount);
        Assert.Equal(a1.PageCount, b.PageCount);
        Assert.Equal(a1.Slots.Count, b.Slots.Count);

        foreach (((int BrushId, int FaceIndex) key, VmapLightmapAtlas.Slot slot) in a1.Slots)
        {
            Assert.Equal(slot, a2.Slots[key]);
            Assert.Equal(slot, b.Slots[key]);
        }

        // Verify no two slots on the same page overlap even including their 2-texel gutters.
        int g = VmapLightmapAtlas.Gutter;
        List<VmapLightmapAtlas.Slot> slots = a1.Slots.Values.ToList();
        for (int i = 0; i < slots.Count; i++)
        {
            VmapLightmapAtlas.Slot si = slots[i];
            Assert.InRange(si.X - g, 0, a1.PageSize - 1);
            Assert.InRange(si.Y - g, 0, a1.PageSize - 1);
            Assert.InRange(si.X + si.Width + g, 1, a1.PageSize);
            Assert.InRange(si.Y + si.Height + g, 1, a1.PageSize);

            for (int j = i + 1; j < slots.Count; j++)
            {
                VmapLightmapAtlas.Slot sj = slots[j];
                if (si.Page != sj.Page)
                    continue;
                bool separated =
                    (si.X + si.Width + g) <= (sj.X - g)
                    || (sj.X + sj.Width + g) <= (si.X - g)
                    || (si.Y + si.Height + g) <= (sj.Y - g)
                    || (sj.Y + sj.Height + g) <= (si.Y - g);
                Assert.True(separated, $"Slots {si} and {sj} overlap (including {g}-texel gutter).");
            }
        }
    }

    [Fact]
    public void BuildCharts_SlopedFaceLuxelsLieOnFacePlaneWithOrthonormalAxes()
    {
        var doc = new VmapDocument();
        VmapBrush ramp = Ramp(id: 7);
        doc.Brushes.Add(ramp);

        VmapLightmapAtlas atlas = VmapLightmapAtlas.BuildCharts(doc, new VmapSurfaceOptions(), luxelSize: 16f, pageSize: 256);

        VmapLightmapChart slope = atlas.Charts[(7, 4)];
        VmapPlane plane = ramp.Faces[4].Plane;

        // Axes lie strictly in the face plane and are mutually orthogonal.
        Assert.Equal(0f, Vector3.Dot(slope.AxisU, slope.Normal), 4);
        Assert.Equal(0f, Vector3.Dot(slope.AxisV, slope.Normal), 4);
        Assert.Equal(0f, Vector3.Dot(slope.AxisU, slope.AxisV), 4);

        // Every sampled luxel center lies on the slope plane.
        for (int ly = 0; ly < slope.Height; ly++)
        for (int lx = 0; lx < slope.Width; lx++)
        {
            Vector3 p = slope.LuxelWorldPosition(lx, ly);
            Assert.InRange(MathF.Abs(plane.Distance(p)), 0f, 1e-3f);
        }
    }

    [Fact]
    public void BuildCharts_SkipsToolNodrawAndSkyUnlessIncluded()
    {
        var doc = new VmapDocument();
        VmapBrush b = Box(Vector3.Zero, new Vector3(128, 128, 128), id: 1);
        b.Faces[0].Material = "textures/common/caulk";
        b.Faces[1].SurfaceFlags = VmapGeometryBuilder.SurfaceNoDraw;
        b.Faces[2].SurfaceFlags = VmapGeometryBuilder.SurfaceSky;
        doc.Brushes.Add(b);

        VmapLightmapAtlas noSky = VmapLightmapAtlas.BuildCharts(doc, new VmapSurfaceOptions { IncludeSky = false });
        Assert.Equal(3, noSky.Charts.Count);
        Assert.False(noSky.Charts.ContainsKey((1, 0)));
        Assert.False(noSky.Charts.ContainsKey((1, 1)));
        Assert.False(noSky.Charts.ContainsKey((1, 2)));

        VmapLightmapAtlas withSky = VmapLightmapAtlas.BuildCharts(doc, new VmapSurfaceOptions { IncludeSky = true });
        Assert.Equal(4, withSky.Charts.Count);
        Assert.True(withSky.Charts.ContainsKey((1, 2)));
    }

    // ---------------------------------------------------------------- TryToAtlasUv & half-texel inset

    [Fact]
    public void TryToAtlasUv_LandsStrictlyWithinHalfTexelInsetSlotBoundsAndMatchesLuxelCenters()
    {
        var doc = new VmapDocument();
        VmapBrush brush = Box(new Vector3(32, -64, 16), new Vector3(288, 192, 144), id: 42);
        doc.Brushes.Add(brush);

        const int pageSize = 256;
        VmapLightmapAtlas atlas = VmapLightmapAtlas.BuildCharts(doc, new VmapSurfaceOptions(), luxelSize: 16f, pageSize: pageSize);

        Assert.False(atlas.TryToAtlasUv(999, 0, Vector3.Zero, out _, out _));

        Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
        for (int f = 0; f < windings.Length; f++)
        {
            VmapLightmapChart chart = atlas.Charts[(42, f)];
            VmapLightmapAtlas.Slot slot = atlas.Slots[(42, f)];

            float minU = (slot.X + 0.5f) / pageSize;
            float maxU = (slot.X + slot.Width - 0.5f) / pageSize;
            float minV = (slot.Y + 0.5f) / pageSize;
            float maxV = (slot.Y + slot.Height - 0.5f) / pageSize;

            // All face winding corners must land strictly inside the half-texel-inset slot rectangle.
            foreach (Vector3 corner in windings[f])
            {
                Assert.True(atlas.TryToAtlasUv(42, f, corner, out int page, out Vector2 uv));
                Assert.Equal(slot.Page, page);
                Assert.InRange(uv.X, minU - 1e-6f, maxU + 1e-6f);
                Assert.InRange(uv.Y, minV - 1e-6f, maxV + 1e-6f);
            }

            // Every integer luxel center maps to its exact (slot.X + lx + 0.5) / pageSize texel center.
            for (int ly = 0; ly < chart.Height; ly++)
            for (int lx = 0; lx < chart.Width; lx++)
            {
                Vector3 wp = chart.LuxelWorldPosition(lx, ly);
                Assert.True(atlas.TryToAtlasUv(42, f, wp, out int page, out Vector2 uv));
                Assert.Equal(slot.Page, page);
                Assert.Equal((slot.X + lx + 0.5f) / pageSize, uv.X, 5);
                Assert.Equal((slot.Y + ly + 0.5f) / pageSize, uv.Y, 5);
            }
        }
    }

    // ---------------------------------------------------------------- BakeCharts: HDR encoding, EncodeRange, 2-texel gutter

    [Fact]
    public void BakeCharts_EncodesHdrLuxelsAutoScalesEncodeRangeAndReplicatesTwoTexelGutter()
    {
        var doc = new VmapDocument();
        // Single 128x128x64 brush -> 6 faces packed cleanly on a 64x64 page at 16u luxel (max chart 8x8 -> 12x12 w/ gutter).
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(128, 128, 64), id: 1));

        const int pageSize = 64;
        VmapLightmapAtlas atlas = VmapLightmapAtlas.BuildCharts(doc, new VmapSurfaceOptions(), luxelSize: 16f, pageSize: pageSize);
        Assert.Equal(1, atlas.PageCount);

        // Synthetic HDR light field exceeding the default 48f encode range to prove auto-scaling.
        atlas.BakeCharts((pos, normal) =>
        {
            float r = 120f + pos.X * 1.5f;   // up to ~312f
            float g = 60f + pos.Y * 0.75f;   // up to ~156f
            float b = 30f + pos.Z * 0.5f;    // up to ~62f
            Vector3 deluxe = Vector3.Normalize(normal + new Vector3(0.25f, -0.35f, 0.5f));
            return (new Vector3(r, g, b), deluxe);
        });

        Assert.True(atlas.HasLightmapPages);
        Assert.True(atlas.HasDeluxemapPages);
        Assert.Single(atlas.LightmapPages);
        Assert.Single(atlas.DeluxemapPages);
        Assert.True(atlas.EncodeRange > 250f, $"Expected EncodeRange to auto-scale above 250, got {atlas.EncodeRange}.");

        byte[] lmPage = atlas.LightmapPages[0];
        byte[] dmPage = atlas.DeluxemapPages[0];
        Assert.Equal(pageSize * pageSize * 4, lmPage.Length);
        Assert.Equal(pageSize * pageSize * 4, dmPage.Length);

        int g = VmapLightmapAtlas.Gutter;
        foreach (((int BrushId, int FaceIndex) key, VmapLightmapAtlas.Slot slot) in atlas.Slots)
        {
            VmapLightmapChart chart = atlas.Charts[key];

            // 1. Verify interior luxels decode back to the synthetic HDR light & deluxe direction.
            for (int ly = 0; ly < chart.Height; ly++)
            for (int lx = 0; lx < chart.Width; lx++)
            {
                Vector3 pos = chart.LuxelWorldPosition(lx, ly);
                (byte pr, byte pg, byte pb, byte pa) = ReadPixel(lmPage, pageSize, slot.X + lx, slot.Y + ly);
                Assert.Equal(255, pa);
                Assert.True(pr > 0 && pg > 0 && pb > 0, "Expected non-zero encoded RGB luxel.");

                float expectedR = MathF.Min(120f + pos.X * 1.5f, atlas.EncodeRange);
                float decodedR = (pr / 255f) * (pr / 255f) * atlas.EncodeRange;
                Assert.InRange(MathF.Abs(decodedR - expectedR), 0f, atlas.EncodeRange * 0.02f + 1f);

                (byte dr, byte dg, byte db, byte da) = ReadPixel(dmPage, pageSize, slot.X + lx, slot.Y + ly);
                Assert.Equal(255, da);
                Vector3 expectedDir = Vector3.Normalize(chart.Normal + new Vector3(0.25f, -0.35f, 0.5f));
                Vector3 decodedDir = new(dr / 255f * 2f - 1f, dg / 255f * 2f - 1f, db / 255f * 2f - 1f);
                Assert.True(Vector3.Dot(expectedDir, Vector3.Normalize(decodedDir)) > 0.995f);
            }

            // 2. Verify exact 2-texel clamped gutter replication on ALL 4 edges and ALL 4 corners.
            for (int dy = slot.Y - g; dy < slot.Y + slot.Height + g; dy++)
            for (int dx = slot.X - g; dx < slot.X + slot.Width + g; dx++)
            {
                int cx = slot.X + Math.Clamp(dx - slot.X, 0, slot.Width - 1);
                int cy = slot.Y + Math.Clamp(dy - slot.Y, 0, slot.Height - 1);
                Assert.Equal(ReadPixel(lmPage, pageSize, cx, cy), ReadPixel(lmPage, pageSize, dx, dy));
                Assert.Equal(ReadPixel(dmPage, pageSize, cx, cy), ReadPixel(dmPage, pageSize, dx, dy));
            }

            // Explicitly verify all 4 outer gutter corners at offset 2.
            Assert.Equal(ReadPixel(lmPage, pageSize, slot.X, slot.Y),
                ReadPixel(lmPage, pageSize, slot.X - g, slot.Y - g));
            Assert.Equal(ReadPixel(lmPage, pageSize, slot.X + slot.Width - 1, slot.Y),
                ReadPixel(lmPage, pageSize, slot.X + slot.Width + g - 1, slot.Y - g));
            Assert.Equal(ReadPixel(lmPage, pageSize, slot.X, slot.Y + slot.Height - 1),
                ReadPixel(lmPage, pageSize, slot.X - g, slot.Y + slot.Height + g - 1));
            Assert.Equal(ReadPixel(lmPage, pageSize, slot.X + slot.Width - 1, slot.Y + slot.Height - 1),
                ReadPixel(lmPage, pageSize, slot.X + slot.Width + g - 1, slot.Y + slot.Height + g - 1));
        }

        // Unused corner outside packed shelves remains zeroed.
        Assert.Equal((0, 0, 0, 0), ReadPixel(lmPage, pageSize, pageSize - 1, pageSize - 1));
    }

    [Fact]
    public void BakeCharts_WithoutDeluxemapProducesLightmapPagesOnly()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));

        VmapLightmapAtlas atlas = VmapLightmapAtlas.BuildCharts(doc, new VmapSurfaceOptions(), luxelSize: 16f, pageSize: 64);
        atlas.BakeCharts(static (_, _) => (new Vector3(12f, 24f, 36f), Vector3.Zero), includeDeluxemap: false);

        Assert.True(atlas.HasLightmapPages);
        Assert.False(atlas.HasDeluxemapPages);
        Assert.Empty(atlas.DeluxemapPages);
        Assert.Equal(36f, atlas.EncodeRange, 3);
    }

    // ---------------------------------------------------------------- Binary Serialize / Deserialize

    [Fact]
    public void SerializeDeserialize_LosslessDeterministicRoundTrip()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(256, 256, 128), id: 3));
        doc.Brushes.Add(Ramp(id: 9));

        VmapLightmapAtlas original = VmapLightmapAtlas.BuildCharts(doc, new VmapSurfaceOptions(), luxelSize: 16f, pageSize: 128);
        original.BakeCharts((p, n) => (new Vector3(MathF.Abs(p.X) + 10f, MathF.Abs(p.Y) + 20f, MathF.Abs(p.Z) + 5f), n));

        byte[] bytes1 = original.Serialize();
        byte[] bytes2 = original.Serialize();
        Assert.Equal(bytes1, bytes2); // byte-for-byte deterministic

        VmapLightmapAtlas restored = VmapLightmapAtlas.Deserialize(bytes1);

        Assert.Equal(original.PageSize, restored.PageSize);
        Assert.Equal(original.PageCount, restored.PageCount);
        Assert.Equal(original.LuxelSize, restored.LuxelSize);
        Assert.Equal(original.EncodeRange, restored.EncodeRange);
        Assert.Equal(original.HasLightmapPages, restored.HasLightmapPages);
        Assert.Equal(original.HasDeluxemapPages, restored.HasDeluxemapPages);
        Assert.Equal(original.Slots.Count, restored.Slots.Count);
        Assert.Equal(original.Charts.Count, restored.Charts.Count);

        foreach (((int BrushId, int FaceIndex) key, VmapLightmapAtlas.Slot slot) in original.Slots)
        {
            Assert.Equal(slot, restored.Slots[key]);

            VmapLightmapChart oc = original.Charts[key];
            VmapLightmapChart rc = restored.Charts[key];
            Assert.Equal(oc.Width, rc.Width);
            Assert.Equal(oc.Height, rc.Height);
            Assert.Equal(oc.Origin, rc.Origin);
            Assert.Equal(oc.AxisU, rc.AxisU);
            Assert.Equal(oc.AxisV, rc.AxisV);
            Assert.Equal(oc.Normal, rc.Normal);
            Assert.Equal(oc.Projection.AxisU, rc.Projection.AxisU);
            Assert.Equal(oc.Projection.AxisV, rc.Projection.AxisV);
            Assert.Equal(oc.Projection.OffsetU, rc.Projection.OffsetU);
            Assert.Equal(oc.Projection.OffsetV, rc.Projection.OffsetV);
        }

        Assert.Equal(original.LightmapPages.Count, restored.LightmapPages.Count);
        for (int p = 0; p < original.LightmapPages.Count; p++)
            Assert.Equal(original.LightmapPages[p], restored.LightmapPages[p]);

        Assert.Equal(original.DeluxemapPages.Count, restored.DeluxemapPages.Count);
        for (int p = 0; p < original.DeluxemapPages.Count; p++)
            Assert.Equal(original.DeluxemapPages[p], restored.DeluxemapPages[p]);

        // Re-serializing the restored atlas produces identical bytes.
        Assert.Equal(bytes1, restored.Serialize());
    }

    [Fact]
    public void Deserialize_RejectsCorruptHeadersVersionsTruncationsAndTrailingGarbage()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
        VmapLightmapAtlas atlas = VmapLightmapAtlas.BuildCharts(doc, new VmapSurfaceOptions(), luxelSize: 16f, pageSize: 64);
        atlas.BakeCharts(static (_, n) => (new Vector3(10f, 10f, 10f), n));
        byte[] valid = atlas.Serialize();

        // Too short
        Assert.Throws<InvalidDataException>(() => VmapLightmapAtlas.Deserialize(Array.Empty<byte>()));
        Assert.Throws<InvalidDataException>(() => VmapLightmapAtlas.Deserialize(new byte[16]));

        // Bad magic
        byte[] badMagic = (byte[])valid.Clone();
        badMagic[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => VmapLightmapAtlas.Deserialize(badMagic));

        // Unsupported version
        byte[] badVersion = (byte[])valid.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(badVersion.AsSpan(4, 4), 99);
        Assert.Throws<InvalidDataException>(() => VmapLightmapAtlas.Deserialize(badVersion));

        // Unknown flags bit
        byte[] badFlags = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badFlags.AsSpan(24, 4), 0x80u);
        Assert.Throws<InvalidDataException>(() => VmapLightmapAtlas.Deserialize(badFlags));

        // Truncated payload
        Assert.Throws<InvalidDataException>(() => VmapLightmapAtlas.Deserialize(valid[..^4]));

        // Trailing garbage bytes
        byte[] trailing = new byte[valid.Length + 4];
        Buffer.BlockCopy(valid, 0, trailing, 0, valid.Length);
        Assert.Throws<InvalidDataException>(() => VmapLightmapAtlas.Deserialize(trailing));
    }

    // ---------------------------------------------------------------- VmapGeometryBuilder UV2 + F2 coexistence

    [Fact]
    public void BuildSurfaces_EmitsLightmapUvsAndCoexistsWithF2BlendAtlas()
    {
        var doc = new VmapDocument();
        VmapBrush brush = Box(Vector3.Zero, new Vector3(256, 256, 64), id: 1);
        brush.Faces[4].Layers.Add(new VmapFaceLayer
        {
            Material = "textures/exx/moss01",
            Projection = VmapTexProjection.AxialFor(Vector3.UnitZ),
            Blend = VmapBlend.Vertex,
            WeightChannel = 0,
        });
        doc.Brushes.Add(brush);
        Assert.True(new CreateBlendMapOp(brushId: 1, faceIndex: 4, unitsPerTexel: 8f).Apply(doc));

        VmapLightmapAtlas lmAtlas = VmapLightmapAtlas.BuildCharts(doc, new VmapSurfaceOptions(), luxelSize: 16f, pageSize: 128);
        lmAtlas.BakeCharts(static (_, n) => (new Vector3(32f, 32f, 32f), n));

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(
            doc, new VmapSurfaceOptions { LightmapAtlas = lmAtlas });

        Assert.Equal(2, surfaces.Count);
        VmapSurface painted = Assert.Single(surfaces, s => s.BlendAtlasPage >= 0);
        VmapSurface plain = Assert.Single(surfaces, s => s.BlendAtlasPage < 0);

        Assert.Equal(lmAtlas.Slots[(1, 4)].Page, painted.LightmapAtlasPage);
        Assert.Equal(painted.Positions.Count, painted.BlendUvs.Count);
        Assert.Equal(painted.Positions.Count, painted.LightmapUvs.Count);

        Assert.True(plain.LightmapAtlasPage >= 0);
        Assert.Empty(plain.BlendUvs);
        Assert.Equal(plain.Positions.Count, plain.LightmapUvs.Count);

        // Verify emitted lightmap UV2s match TryToAtlasUv exactly.
        for (int i = 0; i < painted.Positions.Count; i++)
        {
            Assert.True(lmAtlas.TryToAtlasUv(1, 4, painted.Positions[i], out int page, out Vector2 expected));
            Assert.Equal(painted.LightmapAtlasPage, page);
            Assert.Equal(expected.X, painted.LightmapUvs[i].X, 6);
            Assert.Equal(expected.Y, painted.LightmapUvs[i].Y, 6);
        }
    }

    // ---------------------------------------------------------------- EditorCvarRegistry P3 cvars

    [Fact]
    public void EditorCvarRegistry_RegistersLightmapAtlasAndLuxelUnderLightingPage()
    {
        Assert.True(EditorCvarRegistry.TryGet("cl_editor_lightmap_atlas", out EditorCvarSpec atlasSpec));
        Assert.Equal(EditorSettingsPage.Lighting, atlasSpec.Page);
        Assert.Equal(EditorCvarControlKind.Toggle, atlasSpec.ControlKind);
        Assert.Equal("0", atlasSpec.DefaultValue);

        Assert.True(EditorCvarRegistry.TryGet("cl_editor_lightmap_luxel", out EditorCvarSpec luxelSpec));
        Assert.Equal(EditorSettingsPage.Lighting, luxelSpec.Page);
        Assert.Equal("16", luxelSpec.DefaultValue);
        Assert.Equal(8f, luxelSpec.Min);
        Assert.Equal(64f, luxelSpec.Max);
        Assert.True(luxelSpec.TryValidateValue("8", out _));
        Assert.True(luxelSpec.TryValidateValue("16", out _));
        Assert.True(luxelSpec.TryValidateValue("64", out _));
        Assert.False(luxelSpec.TryValidateValue("4", out _));
        Assert.False(luxelSpec.TryValidateValue("128", out _));
    }
}
