using System.Globalization;
using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Face layer stacks (design doc §11.x): a face is a stack of textured layers rather than a single material.
///
/// The point of the format is to stop being bounded by what a BSP drawvert can carry — one shader per face,
/// one RGBA, two UV sets. What the tests hold down is that adding the stack did not cost anything that
/// already worked: a plain face still behaves exactly as it did, still writes the same bytes, and still
/// survives every path a face travels (clone, undo, package, wire).
/// </summary>
public class VmapFaceLayerTests
{
    private static VmapBrush Box(Vector3 mins, Vector3 maxs, int id = 1)
    {
        var b = new VmapBrush { Id = id, ContentFlags = 1 };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = "textures/test/wall",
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

    private static VmapFaceLayer Rust(VmapBlend blend = VmapBlend.Vertex, int channel = 0) => new()
    {
        Material = "textures/exx/rust overlay",     // a space, so escaping is exercised too
        Projection = new VmapTexProjection(
            new Vector3(0.03125f, 0f, 0f), new Vector3(0f, -0.03125f, 0f), 1.5f, -2.25f),
        Blend = blend,
        WeightChannel = channel,
    };

    // ---------------------------------------------------------------- the compatibility contract

    [Fact]
    public void APlainFace_HasExactlyOneLayerAndReadsThroughTheOldProperties()
    {
        var face = new VmapFace
        {
            Plane = new VmapPlane(new Vector3(0, 0, 1), 64f),
            Material = "textures/exx/floor01",
            Projection = VmapTexProjection.AxialFor(new Vector3(0, 0, 1)),
        };

        Assert.Single(face.Layers);
        Assert.False(face.IsLayered);
        Assert.Equal("textures/exx/floor01", face.Layers[0].Material);

        // The old properties are the base layer, both ways round.
        face.Layers[0].Material = "textures/exx/floor02";
        Assert.Equal("textures/exx/floor02", face.Material);
    }

    [Fact]
    public void CloningAFace_CopiesTheStackRatherThanSharingIt()
    {
        var face = new VmapFace { Material = "base" };
        face.Layers.Add(Rust());

        VmapFace copy = face.Clone();
        copy.Layers[1].Material = "changed";

        Assert.Equal("textures/exx/rust overlay", face.Layers[1].Material);
        Assert.Equal(2, copy.Layers.Count);
    }

    [Fact]
    public void CloningABrush_KeepsEveryFaceStack()
    {
        // VmapBrush.Clone used to copy Material/Projection by hand. Doing that now would silently flatten a
        // layered face to its base on every undo snapshot — the face would still look valid, just wrong.
        VmapBrush brush = Box(Vector3.Zero, new Vector3(64, 64, 64));
        brush.Faces[0].Layers.Add(Rust());

        VmapBrush copy = brush.Clone();
        Assert.Equal(2, copy.Faces[0].Layers.Count);
        Assert.Equal(VmapBlend.Vertex, copy.Faces[0].Layers[1].Blend);
        Assert.Equal(0, copy.Faces[0].Layers[1].WeightChannel);
    }

    [Fact]
    public void UndoRestoresAStackTheOpReplaced()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64)));
        var session = new VmapEditSession(doc);

        var stack = new List<VmapFaceLayer> { doc.Brushes[0].Faces[0].Base.Clone(), Rust() };
        Assert.True(session.Apply(new SetFaceLayersOp(1, 0, stack)));
        Assert.Equal(2, doc.Brushes[0].Faces[0].Layers.Count);

        Assert.True(session.Undo());
        Assert.Single(doc.Brushes[0].Faces[0].Layers);
        Assert.Equal("textures/test/wall", doc.Brushes[0].Faces[0].Material);
    }

    // ---------------------------------------------------------------- persistence

    [Fact]
    public void ALayeredFace_SurvivesAPackageRoundTrip()
    {
        var doc = new VmapDocument { Manifest = { Name = "layers" } };
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64)));
        doc.Brushes[0].Faces[0].Layers.Add(Rust(VmapBlend.Add, channel: 2));

        string dir = Path.Combine(Path.GetTempPath(), "vmap-layers-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(dir, "layers.vmap");
            VmapPackage.Write(doc, path);
            VmapDocument back = VmapPackage.Read(path);

            VmapFace face = back.Brushes[0].Faces[0];
            Assert.Equal(2, face.Layers.Count);
            Assert.Equal("textures/exx/rust overlay", face.Layers[1].Material);
            Assert.Equal(VmapBlend.Add, face.Layers[1].Blend);
            Assert.Equal(2, face.Layers[1].WeightChannel);
            Assert.Equal(1.5f, face.Layers[1].Projection.OffsetU, 4);

            // And the faces that were never layered stayed single.
            Assert.All(back.Brushes[0].Faces.Skip(1), f => Assert.Single(f.Layers));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void APlainFace_CostsNothingExtraInTheFile()
    {
        // A face with one layer writes one line. The stack is an addition to the format, not a tax on every
        // map that does not use it.
        var doc = new VmapDocument { Manifest = { Name = "plain" } };
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64)));

        string text = VmapText.Write(doc);
        Assert.DoesNotContain("\nl ", text, StringComparison.Ordinal);

        doc.Brushes[0].Faces[0].Layers.Add(Rust(VmapBlend.Add, channel: 2));
        Assert.Contains("\nl ", VmapText.Write(doc), StringComparison.Ordinal);
    }

    [Fact]
    public void APackageWrittenBeforeLayers_ReadsAsSingleLayerFaces()
    {
        // The forward half of the same contract: no extraLayers key at all is a one-layer face, no special case.
        const string manifest = """{"formatVersion":1,"name":"old"}""";
        const string geometry = """
        {"brushes":[{"id":1,"detail":false,"contents":1,"faces":[
          {"normal":[0,0,1],"dist":64,"material":"textures/old/floor",
           "axisU":[0.015625,0,0],"axisV":[0,-0.015625,0],"offsetU":0,"offsetV":0,
           "surface":0,"contents":1}]}],"patches":[]}
        """;

        string dir = Path.Combine(Path.GetTempPath(), "vmap-old-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, VmapPackage.ManifestSection), manifest);
            File.WriteAllText(Path.Combine(dir, VmapPackage.GeometrySection), geometry);

            VmapDocument back = VmapPackage.ReadFromDirectory(dir);
            VmapFace face = back.Brushes[0].Faces[0];
            Assert.Single(face.Layers);
            Assert.Equal("textures/old/floor", face.Material);
            Assert.False(face.IsLayered);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------------------------------------------------------- replication

    [Fact]
    public void SetFaceLayersOp_RoundTripsThroughTheWire()
    {
        var op = new SetFaceLayersOp(3, 2, new List<VmapFaceLayer>
        {
            new() { Material = "textures/exx/base", Projection = VmapTexProjection.AxialFor(Vector3.UnitZ) },
            Rust(VmapBlend.Multiply, channel: 3),
        });

        string line = VmapOpWire.Serialize(op)!;
        var decoded = (SetFaceLayersOp)VmapOpWire.Deserialize(line)!;

        Assert.Equal(line, VmapOpWire.Serialize(decoded));
        Assert.Equal(2, decoded.Layers.Count);
        Assert.Equal(VmapBlend.Multiply, decoded.Layers[1].Blend);
        Assert.Equal(3, decoded.Layers[1].WeightChannel);
        Assert.Equal("textures/exx/rust overlay", decoded.Layers[1].Material);
    }

    [Fact]
    public void ALayeredBrush_ReplicatesItsStackRatherThanArrivingFlattened()
    {
        // A receiver that decoded only the base would render a plausible-looking wall with the blend missing,
        // which is exactly the kind of divergence nobody notices until the map ships.
        var doc = new VmapDocument();
        VmapBrush brush = Box(Vector3.Zero, new Vector3(64, 64, 64), id: 7);
        brush.Faces[0].Layers.Add(Rust());
        brush.Faces[2].Layers.Add(Rust(VmapBlend.Alpha, channel: -1));
        doc.Brushes.Add(brush);

        var add = AddObjectsOp.Capture(doc, new[] { 7 }, Array.Empty<int>(), Array.Empty<int>());
        var decoded = (AddObjectsOp)VmapOpWire.Deserialize(VmapOpWire.Serialize(add)!)!;

        Assert.Equal(VmapOpWire.Serialize(add), VmapOpWire.Serialize(decoded));
        Assert.Equal(2, decoded.Brushes[0].Faces[0].Layers.Count);
        Assert.Equal(2, decoded.Brushes[0].Faces[2].Layers.Count);
        Assert.Single(decoded.Brushes[0].Faces[1].Layers);
        Assert.Equal(VmapBlend.Alpha, decoded.Brushes[0].Faces[2].Layers[1].Blend);
        Assert.Equal(-1, decoded.Brushes[0].Faces[2].Layers[1].WeightChannel);
    }

    [Fact]
    public void AHugeLayerCount_IsRejectedRatherThanAllocated()
    {
        // Same class as every other length on the wire: the count must not be trusted past what the line holds.
        Assert.Null(VmapOpWire.Deserialize("layers 1 0 2147483647"));
        Assert.Null(VmapOpWire.Deserialize("layers 1 0 0"));            // a face always has a base layer
        Assert.Null(VmapOpWire.Deserialize("add 1 1 1 0 0 1 64 1 0 0 0 -1 0 0 0 0 0 t 2147483647"));
    }

    // ---------------------------------------------------------------- batching

    [Fact]
    public void FacesBatchByTheirWholeStack_NotJustTheBaseMaterial()
    {
        // Two faces sharing a base but differing above it need different GPU materials, so they cannot share a
        // mesh surface. Keying on the base alone would merge them and the first one seen would decide how both
        // looked.
        var doc = new VmapDocument();
        VmapBrush plain = Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1);
        VmapBrush layered = Box(new Vector3(128, 0, 0), new Vector3(192, 64, 64), id: 2);
        layered.Faces[0].Layers.Add(Rust());
        doc.Brushes.Add(plain);
        doc.Brushes.Add(layered);

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(doc, new VmapSurfaceOptions());

        Assert.Contains(surfaces, s => s.ExtraLayers.Count == 1);
        Assert.Contains(surfaces, s => s.Material == "textures/test/wall" && s.ExtraLayers.Count == 0);
    }

    // ---------------------------------------------------------------- canonical stack key & cell bucketing

    [Fact]
    public void ComputeStackKey_PlainSurface_ReturnsBaseMaterialVerbatim()
    {
        const string baseMat = "textures/test/wall";

        Assert.Equal(baseMat, VmapSurface.ComputeStackKey(baseMat, null));
        Assert.Equal(baseMat, VmapSurface.ComputeStackKey(baseMat, Array.Empty<VmapFaceLayer>()));
        Assert.Equal(string.Empty, VmapSurface.ComputeStackKey(null!, null));

        // Direct VmapSurface construction without the builder still resolves StackKey cleanly.
        var directPlain = new VmapSurface { Material = baseMat };
        Assert.Equal(baseMat, directPlain.StackKey);

        var directLayered = new VmapSurface { Material = baseMat, ExtraLayers = new[] { Rust() } };
        Assert.Equal(VmapSurface.ComputeStackKey(baseMat, directLayered.ExtraLayers), directLayered.StackKey);
        Assert.NotEqual(baseMat, directLayered.StackKey);
    }

    [Fact]
    public void ComputeStackKey_DifferentOverlayMaterial_ProducesDifferentKey()
    {
        VmapFaceLayer rust = Rust();
        VmapFaceLayer moss = Rust();
        moss.Material = "textures/exx/moss overlay";

        string kRust = VmapSurface.ComputeStackKey("textures/test/wall", new[] { rust });
        string kMoss = VmapSurface.ComputeStackKey("textures/test/wall", new[] { moss });

        Assert.NotEqual(kRust, kMoss);
    }

    [Fact]
    public void ComputeStackKey_DifferentBlendModes_ProduceDistinctKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal)
        {
            VmapSurface.ComputeStackKey("textures/test/wall", new[] { Rust(VmapBlend.Alpha) }),
            VmapSurface.ComputeStackKey("textures/test/wall", new[] { Rust(VmapBlend.Add) }),
            VmapSurface.ComputeStackKey("textures/test/wall", new[] { Rust(VmapBlend.Multiply) }),
            VmapSurface.ComputeStackKey("textures/test/wall", new[] { Rust(VmapBlend.Vertex) }),
        };

        Assert.Equal(4, keys.Count);
    }

    [Fact]
    public void ComputeStackKey_DifferentWeightChannel_ProducesDifferentKey()
    {
        string k0 = VmapSurface.ComputeStackKey("textures/test/wall", new[] { Rust(VmapBlend.Vertex, channel: 0) });
        string k1 = VmapSurface.ComputeStackKey("textures/test/wall", new[] { Rust(VmapBlend.Vertex, channel: 1) });
        string kNone = VmapSurface.ComputeStackKey("textures/test/wall", new[] { Rust(VmapBlend.Vertex, channel: -1) });

        Assert.NotEqual(k0, k1);
        Assert.NotEqual(k0, kNone);
        Assert.NotEqual(k1, kNone);
    }

    [Fact]
    public void ComputeStackKey_DifferentProjectionOffsetOrAxis_ProducesDifferentKey()
    {
        VmapFaceLayer a = Rust();
        VmapFaceLayer diffOffset = Rust();
        diffOffset.Projection = new VmapTexProjection(
            a.Projection.AxisU, a.Projection.AxisV, a.Projection.OffsetU + 0.25f, a.Projection.OffsetV);

        VmapFaceLayer diffAxis = Rust();
        diffAxis.Projection = new VmapTexProjection(
            new Vector3(0.0625f, 0f, 0f), a.Projection.AxisV, a.Projection.OffsetU, a.Projection.OffsetV);

        string ka = VmapSurface.ComputeStackKey("textures/test/wall", new[] { a });
        string kOff = VmapSurface.ComputeStackKey("textures/test/wall", new[] { diffOffset });
        string kAxis = VmapSurface.ComputeStackKey("textures/test/wall", new[] { diffAxis });

        Assert.NotEqual(ka, kOff);
        Assert.NotEqual(ka, kAxis);
        Assert.NotEqual(kOff, kAxis);
    }

    [Fact]
    public void ComputeStackKey_SwappedExtraLayerOrder_ProducesDifferentKey()
    {
        VmapFaceLayer rust = Rust(VmapBlend.Alpha, channel: -1);
        VmapFaceLayer grime = new()
        {
            Material = "textures/exx/grime",
            Projection = VmapTexProjection.AxialFor(Vector3.UnitZ),
            Blend = VmapBlend.Multiply,
            WeightChannel = -1,
        };

        string ab = VmapSurface.ComputeStackKey("textures/test/wall", new[] { rust, grime });
        string ba = VmapSurface.ComputeStackKey("textures/test/wall", new[] { grime, rust });

        Assert.NotEqual(ab, ba);
    }

    [Fact]
    public void ComputeStackKey_PunctuationAndSpacesInMaterialNames_NeverCollideAcrossBoundaries()
    {
        var proj = VmapTexProjection.AxialFor(Vector3.UnitZ);

        // Two splits of the same printable characters across base + overlay must never produce the same key.
        string k1 = VmapSurface.ComputeStackKey("a,b|c d", new[]
        {
            new VmapFaceLayer { Material = "e", Projection = proj, Blend = VmapBlend.Alpha, WeightChannel = -1 },
        });
        string k2 = VmapSurface.ComputeStackKey("a,b", new[]
        {
            new VmapFaceLayer { Material = "|c d e", Projection = proj, Blend = VmapBlend.Alpha, WeightChannel = -1 },
        });
        string k3 = VmapSurface.ComputeStackKey("a,b|c d e", null);

        Assert.NotEqual(k1, k2);
        Assert.NotEqual(k1, k3);
        Assert.NotEqual(k2, k3);

        // Spoofing the serialized fields inside a single material name also cannot collide with a real 2-layer stack.
        string twoLayers = VmapSurface.ComputeStackKey("base", new[]
        {
            new VmapFaceLayer { Material = "layer1", Projection = proj, Blend = VmapBlend.Add, WeightChannel = 0 },
            new VmapFaceLayer { Material = "layer2", Projection = proj, Blend = VmapBlend.Alpha, WeightChannel = 1 },
        });
        string spoofedOneLayer = VmapSurface.ComputeStackKey("base", new[]
        {
            new VmapFaceLayer
            {
                Material = "layer1 2 0 0.015625,0,0 0,-0.015625,0 0,0 layer2",
                Projection = proj,
                Blend = VmapBlend.Alpha,
                WeightChannel = 1,
            },
        });

        Assert.NotEqual(twoLayers, spoofedOneLayer);
    }

    [Fact]
    public void ComputeStackKey_NegativeZeroAndPositiveZeroInProjection_ProduceIdenticalKey()
    {
        VmapFaceLayer posZero = new()
        {
            Material = "textures/exx/rust",
            Projection = new VmapTexProjection(
                new Vector3(0.03125f, 0f, 0f), new Vector3(0f, -0.03125f, 0f), 0f, 0f),
            Blend = VmapBlend.Alpha,
            WeightChannel = -1,
        };
        VmapFaceLayer negZero = new()
        {
            Material = "textures/exx/rust",
            Projection = new VmapTexProjection(
                new Vector3(0.03125f, -0f, -0f), new Vector3(-0f, -0.03125f, -0f), -0f, -0f),
            Blend = VmapBlend.Alpha,
            WeightChannel = -1,
        };

        string kPos = VmapSurface.ComputeStackKey("textures/test/wall", new[] { posZero });
        string kNeg = VmapSurface.ComputeStackKey("textures/test/wall", new[] { negZero });

        Assert.Equal(kPos, kNeg);
    }

    [Fact]
    public void ComputeStackKey_IsLocaleInvariantAcrossDecimalCommaCultures()
    {
        VmapFaceLayer[] layers = { Rust(VmapBlend.Add, channel: 2) };
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            string invariantKey = VmapSurface.ComputeStackKey("textures/test/wall", layers);

            CultureInfo commaCulture;
            try
            {
                commaCulture = CultureInfo.GetCultureInfo("de-DE");
            }
            catch (CultureNotFoundException)
            {
                // Directory.Build.props enables InvariantGlobalization, so named cultures throw. Clone the
                // invariant culture with a comma decimal separator so the test still actively proves
                // ComputeStackKey passes CultureInfo.InvariantCulture instead of reading CurrentCulture.
                commaCulture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
                commaCulture.NumberFormat.NumberDecimalSeparator = ",";
            }

            CultureInfo.CurrentCulture = commaCulture;
            Assert.Equal("1,5", 1.5f.ToString(CultureInfo.CurrentCulture));

            string commaKey = VmapSurface.ComputeStackKey("textures/test/wall", layers);

            Assert.Equal(invariantKey, commaKey);
            Assert.Contains("1.5", commaKey, StringComparison.Ordinal);
            Assert.DoesNotContain("1,5", commaKey, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void BuildSurfaces_EmitsDistinctStackKeysAndMergesIdenticalStacks()
    {
        var doc = new VmapDocument();
        VmapBrush plain = Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1);
        VmapBrush layeredA = Box(new Vector3(128, 0, 0), new Vector3(192, 64, 64), id: 2);
        VmapBrush layeredB = Box(new Vector3(256, 0, 0), new Vector3(320, 64, 64), id: 3);
        layeredA.Faces[0].Layers.Add(Rust(VmapBlend.Alpha, channel: -1));
        layeredB.Faces[0].Layers.Add(Rust(VmapBlend.Alpha, channel: -1));
        doc.Brushes.Add(plain);
        doc.Brushes.Add(layeredA);
        doc.Brushes.Add(layeredB);

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(doc, new VmapSurfaceOptions());

        Assert.Equal(2, surfaces.Count);
        VmapSurface plainSurface = Assert.Single(surfaces, s => s.ExtraLayers.Count == 0);
        VmapSurface layeredSurface = Assert.Single(surfaces, s => s.ExtraLayers.Count == 1);

        Assert.Equal("textures/test/wall", plainSurface.StackKey);
        Assert.Equal(
            VmapSurface.ComputeStackKey("textures/test/wall", new[] { Rust(VmapBlend.Alpha, channel: -1) }),
            layeredSurface.StackKey);
        Assert.NotEqual(plainSurface.StackKey, layeredSurface.StackKey);

        // Two identical layered quad faces (2 triangles each) merged into one 4-triangle surface.
        Assert.Equal(4, layeredSurface.TriangleCount);
        // Remaining 16 plain quad faces (6 + 5 + 5) merged into one 32-triangle plain surface.
        Assert.Equal(32, plainSurface.TriangleCount);
    }

    [Fact]
    public void CellBucketing_SeparatesPlainAndLayeredStacksSharingBaseMaterialInSameCell()
    {
        const float cellSize = 1024f;

        var doc = new VmapDocument();
        // Three brushes well inside the same 1024-unit cell (0, 0, 0), all using base material "textures/test/wall".
        VmapBrush plainBrush = Box(new Vector3(16, 16, 16), new Vector3(80, 80, 80), id: 1);
        VmapBrush layeredBrush1 = Box(new Vector3(128, 16, 16), new Vector3(192, 80, 80), id: 2);
        VmapBrush layeredBrush2 = Box(new Vector3(256, 16, 16), new Vector3(320, 80, 80), id: 3);
        // Fourth brush in adjacent cell (1, 0, 0) carrying the same Alpha overlay stack to verify cross-cell StackKey match.
        VmapBrush nextCellBrush = Box(new Vector3(1100, 16, 16), new Vector3(1164, 80, 80), id: 4);

        VmapFaceLayer alphaRust = Rust(VmapBlend.Alpha, channel: -1);
        VmapFaceLayer addRust = Rust(VmapBlend.Add, channel: -1);

        layeredBrush1.Faces[0].Layers.Add(alphaRust.Clone());
        layeredBrush1.Faces[1].Layers.Add(addRust.Clone());
        layeredBrush2.Faces[0].Layers.Add(alphaRust.Clone());
        nextCellBrush.Faces[0].Layers.Add(alphaRust.Clone());

        doc.Brushes.Add(plainBrush);
        doc.Brushes.Add(layeredBrush1);
        doc.Brushes.Add(layeredBrush2);
        doc.Brushes.Add(nextCellBrush);

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(doc, new VmapSurfaceOptions());

        var cells = new Dictionary<(int X, int Y, int Z), Dictionary<string, TestCellBucket>>();
        foreach (VmapSurface surface in surfaces)
        {
            VmapGeometryBuilder.BucketSurfaceTriangles(
                cells,
                surface,
                cellSize,
                static s => new TestCellBucket(s.Material, s.StackKey, s.ExtraLayers),
                static (bucket, _, _, _, _) => bucket.TriangleCount++);
        }

        Assert.Equal(2, cells.Count);
        Assert.True(cells.TryGetValue((0, 0, 0), out Dictionary<string, TestCellBucket>? cell0));
        Assert.True(cells.TryGetValue((1, 0, 0), out Dictionary<string, TestCellBucket>? cell1));

        // Cell (0,0,0) has 3 distinct stacks sharing the same base material: plain, +Alpha, +Add.
        Assert.Equal(3, cell0.Count);
        string plainKey = VmapSurface.ComputeStackKey("textures/test/wall", null);
        string alphaKey = VmapSurface.ComputeStackKey("textures/test/wall", new[] { alphaRust });
        string addKey = VmapSurface.ComputeStackKey("textures/test/wall", new[] { addRust });

        Assert.True(cell0.TryGetValue(plainKey, out TestCellBucket? plainBucket));
        Assert.True(cell0.TryGetValue(alphaKey, out TestCellBucket? alphaBucket));
        Assert.True(cell0.TryGetValue(addKey, out TestCellBucket? addBucket));

        Assert.Empty(plainBucket.ExtraLayers);
        Assert.Equal(30, plainBucket.TriangleCount); // (6 + 4 + 5) plain faces * 2 triangles

        Assert.Single(alphaBucket.ExtraLayers);
        Assert.Equal(VmapBlend.Alpha, alphaBucket.ExtraLayers[0].Blend);
        Assert.Equal(4, alphaBucket.TriangleCount); // 2 faces (layeredBrush1 + layeredBrush2) * 2 triangles

        Assert.Single(addBucket.ExtraLayers);
        Assert.Equal(VmapBlend.Add, addBucket.ExtraLayers[0].Blend);
        Assert.Equal(2, addBucket.TriangleCount); // 1 face * 2 triangles

        // Cell (1,0,0) has 2 buckets (plain + Alpha), with the exact same StackKey for Alpha as cell (0,0,0).
        Assert.Equal(2, cell1.Count);
        Assert.True(cell1.TryGetValue(alphaKey, out TestCellBucket? nextCellAlpha));
        Assert.Equal(alphaBucket.StackKey, nextCellAlpha.StackKey);
        Assert.Equal(2, nextCellAlpha.TriangleCount);
    }

    private sealed class TestCellBucket
    {
        public TestCellBucket(string material, string stackKey, IReadOnlyList<VmapFaceLayer> extraLayers)
        {
            Material = material;
            StackKey = stackKey;
            ExtraLayers = extraLayers;
        }

        public string Material { get; }
        public string StackKey { get; }
        public IReadOnlyList<VmapFaceLayer> ExtraLayers { get; }
        public int TriangleCount { get; set; }
    }
}
