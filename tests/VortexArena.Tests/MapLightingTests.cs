using System.Numerics;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

public sealed class MapLightingTests
{
    [Theory]
    [InlineData("enhanced -1")]
    [InlineData("enhanced 24 33")]
    [InlineData("enhanced 24 0 25")]
    [InlineData("enhanced 24 8 2 9")]
    [InlineData("enhanced 24 8 6 2 3")]
    [InlineData("enhanced 24 8 6 2 1 0")]
    [InlineData("q3map2 8 99")]
    [InlineData("unknown")]
    public void SettingsRejectInvalidBudgets(string value)
        => Assert.False(MapLighting.TryParse(value, out _));

    [Fact]
    public void CompilerCachePreservesRawPageIndicesAndRejectsStaleOrCorruptInputs()
    {
        // One model and a face referencing raw page 2 in a four-page external set.
        byte[] model = new byte[144 + 40 + 104];
        void Int(int i, int value) => System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(model.AsSpan(i), value);
        "IBSP"u8.CopyTo(model);
        Int(4, 46);
        Int(8 + 7 * 8, 144);
        Int(12 + 7 * 8, 40);
        Int(8 + 13 * 8, 184);
        Int(12 + 13 * 8, 104);
        Int(184 + 8, (int)BspFaceType.Flat);
        Int(184 + 28, 2);
        byte[] pages = Enumerable.Range(0, 48).Select(i => (byte)i).ToArray();
        var compiled = new CompiledLight(model, pages);
        var doc = new VmapDocument();
        doc.Entities.Add(new() { Id = 1, ClassName = "worldspawn", Fields =
            { [MapLighting.Key] = "q3map2", [CompiledLight.SourceKey] = compiled.Fingerprint } });
        string hash = VmapBuildCache.ComputeDocumentHash(doc);
        var cache = new VmapBakedCache { DocumentHash = hash };
        cache.SetBlob(VmapBakedCache.LightmapsBlob, [1], 3);
        CompiledLight Load() => CompiledLight.Load(doc, cache, VmapBuildCache.ComputeDocumentHash(doc));
        Assert.Throws<InvalidDataException>(Load);
        compiled.Store(cache);
        var bsp = Load().World;
        Assert.Equal(2, bsp.LightmapWidth);
        Assert.Equal(2, bsp.Faces[0].LightmapIndex);
        Assert.Equal(pages[24..36], bsp.Lightmaps[bsp.RealLightmapIndex(2)]);
        Assert.Equal(pages[36..], bsp.Deluxemaps[1]);
        Assert.False(cache.TryGetBlob(VmapBakedCache.LightmapsBlob, out _));
        Assert.Throws<InvalidDataException>(() => new CompiledLight(model, pages[..47]));
        Assert.Throws<InvalidDataException>(() => new CompiledLight(model));
        int start = 8 + (int)BspLump.Lightmaps * 8;
        Int(start, model.Length);
        Int(start + 4, 1);
        Assert.Throws<InvalidDataException>(() => new CompiledLight([.. model, 0], pages));
        Int(start, 0);
        Int(start + 4, 0);
        doc.Worldspawn()!.Fields["ambient"] = "12";
        Assert.Throws<InvalidDataException>(Load);
        doc.Worldspawn()!.Fields.Remove("ambient");
        cache.SetBlob(CompiledLight.PagesBlob, pages, 22);
        Assert.Throws<InvalidDataException>(Load);
        compiled.Store(cache);
        pages[8] ^= 1;
        Assert.Throws<InvalidDataException>(Load);
        pages[8] ^= 1;
        model[150] ^= 1;
        Assert.Throws<InvalidDataException>(Load);
    }

    [Fact]
    public void ScaledCatharsisGridUsesAuthoredSpacingAndChecksCellCount()
    {
        Vector3 min = new(-1872, -1008, -475.19998f), max = new(1785.6f, 7545.5996f, 763.19995f);
        Vector3 cell = new(57.599998f, 57.599998f, 115.199997f);
        byte[] grid = new byte[839168];
        var result = Assert.IsType<LightGridData>(LightGridData.Build(min, max, grid, cell));
        Assert.Equal((64, 149, 11), (result.Nx, result.Ny, result.Nz));
        Assert.Equal(cell, result.CellSize);
        Assert.Null(LightGridData.Build(min, max, grid));
        Assert.Null(LightGridData.Build(min, max, grid, -cell));
        Assert.Null(LightGridData.Build(min, max, grid[..^8], cell));
    }

    [Fact]
    public void FlatGridReturnsExactEdgeProbesWithoutBlendingOrInvalidClamp()
    {
        byte[] cells = [0, 0, 0, 0, 0, 0, 0, 0, 200, 150, 100, 90, 40, 120, 0, 0];
        var grid = Assert.IsType<LightGridData>(LightGridData.Build(Vector3.Zero, new(64, 0, 0), cells));
        grid.Sample(new(1000, -400, 72), out var ambient, out var direct, out _);
        Assert.Equal(new Vector3(200, 150, 100), ambient);
        Assert.Equal(new Vector3(90, 40, 120), direct);
    }

    [Fact]
    public void ClassicImportsUseMountedImageDimensionsAfterGeometryEdits()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var files = new Formats.Vfs.VirtualFileSystem();
            var tex = root.CreateSubdirectory("textures/vx");
            var scripts = root.CreateSubdirectory("scripts");
            File.WriteAllText(Path.Combine(scripts.FullName, "import.shader"), """
                textures/vx/facade
                {
                    qer_editorimage textures/vx/absent.tga
                    {
                        map textures/vx/stone.tga
                    }
                }
                """);
            File.WriteAllBytes(Path.Combine(tex.FullName, "stone.tga"),
                [0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 128, 0, 32, 0, 24, 0]);
            files.MountContentRoot(root.FullName);
            var sizes = new MapTextureSizes(files);
            Assert.Equal((128, 32), sizes.Resolve("vx/facade"));
            Assert.Equal((128, 32), sizes.Resolve("textures/vx/stone.tga"));
            Assert.Equal((64, 64), sizes.Resolve("vx/unknown"));
            const string source = """
                {
                "classname" "worldspawn"
                {
                ( 0 0 0 ) ( 0 1 0 ) ( 0 0 1 ) vx/facade 32 16 0 1 1 0 0 0
                ( 0 0 0 ) ( 0 0 1 ) ( 1 0 0 ) vx/facade 0 0 0 1 1 0 0 0
                ( 0 0 0 ) ( 1 0 0 ) ( 0 1 0 ) vx/facade 0 0 0 1 1 0 0 0
                ( 32 0 0 ) ( 0 0 32 ) ( 0 32 0 ) vx/facade 0 0 0 1 1 0 0 0
                }
                }
                """;
            var doc = VmapText.Read(VmapText.Write(MapSourceReader.Read(source,
                textureSize: sizes.Resolve, preserveCompilerSource: true)));
            string saved = VmapText.Write(doc);
            Assert.Contains(" classic ", saved);
            Assert.Contains(" 128 32\n", saved);
            Assert.Throws<Formats.AssetParseException>(() => VmapText.Read(saved.Replace(" 128 32\n", " 0 32\n")));
            // Tilting one face forces all brushes to use primitive matrices.
            doc.Brushes[0].Faces[1].Plane = new(Vector3.Normalize(new Vector3(0, -1, .1f)), 8);
            var export = System.Text.Encoding.UTF8.GetString(Q3MapSource.Export(doc));
            Assert.Contains("brushDef", export);
            var uv = MapSourceReader.Read(export).Brushes[0].Faces[0].Projection;
            Assert.Equal(.25f, uv.OffsetU);
            Assert.Equal(.5f, uv.OffsetV);
            Assert.Equal(1f / 128, uv.AxisU.Length());
            Assert.Equal(1f / 32, uv.AxisV.Length());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void LightingAndParallelMovesRetainClassicTexdefsUntilReprojection()
    {
        const string source = """
            {
            "classname" "worldspawn"
            {
            ( 0 0 0 ) ( 0 1 0 ) ( 0 0 1 ) vx/matte 4 -8 17 0.5 1.25 0 0 0
            ( 0 0 0 ) ( 0 0 1 ) ( 1 0 0 ) vx/matte 0 0 0 1 1 0 0 0
            ( 0 0 0 ) ( 1 0 0 ) ( 0 1 0 ) vx/matte 0 0 0 1 1 0 0 0
            ( 32 0 0 ) ( 0 0 32 ) ( 0 32 0 ) vx/matte 0 0 0 1 1 0 0 0
            }
            }
            """;
        static string Export(VmapDocument doc) => System.Text.Encoding.UTF8.GetString(Q3MapSource.Export(doc));
        var ordinary = MapSourceReader.Read(source);
        Assert.DoesNotContain(" classic ", VmapText.Write(ordinary));
        var doc = VmapText.Read(VmapText.Write(MapSourceReader.Read(source, preserveCompilerSource: true)));
        doc.Worldspawn()!.Fields["ambient"] = "24";
        doc.Brushes[0] = doc.Brushes[0].Clone();
        Assert.Contains("( 0 0 0 ) ( 0 1 0 ) ( 0 0 1 ) vx/matte 4 -8 17 0.5 1.25", Export(doc));
        var face = doc.Brushes[0].Faces[0];
        var original = face.Plane;
        face.Plane = new(original.Normal, 2);
        string moved = Export(VmapText.Read(VmapText.Write(doc)));
        Assert.DoesNotContain("brushDef", moved);
        Assert.Contains("vx/matte 4 -8 17 0.5 1.25", moved);
        Assert.Equal(2, MapSourceReader.Read(moved).Brushes[0].Faces[0].Plane.Dist);
        face.Plane = original;
        var uv = face.Projection;
        uv.OffsetU = 0.125f;
        face.Projection = uv;
        string reprojected = Export(VmapText.Read(VmapText.Write(doc)));
        Assert.Contains("brushDef", reprojected);
        Assert.Equal(0.125f, MapSourceReader.Read(reprojected).Brushes[0].Faces[0].Projection.OffsetU);
    }

    [Fact]
    public void BrushPrimitiveExportRetainsPlanarUvsIncludingObliqueFaces()
    {
        var doc = new VmapDocument();
        doc.Entities.Add(new() { Id = 1, ClassName = "worldspawn", Fields = { [MapLighting.Key] = "q3map2" } });
        var brush = new VmapBrush { Id = 1, IsDetail = true };
        doc.Brushes.Add(brush);
        foreach (var n in new[] { -Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ,
                     Vector3.Normalize(new Vector3(2, -3, 1)) })
            brush.Faces.Add(new() { Plane = new(n, 64), Material = "textures/vx/matte",
                Projection = new(new(.01f, .02f, .03f), new(.03f, -.04f, .02f), .75f, -.125f) });
        string source = System.Text.Encoding.UTF8.GetString(Q3MapSource.Export(doc));
        Assert.DoesNotContain(MapLighting.Key, source);
        var result = Assert.Single(MapSourceReader.Read(source).Brushes);
        Assert.True(result.IsDetail);
        Assert.Equal(brush.Faces.Count, result.Faces.Count);
        for (int i = 0; i < brush.Faces.Count; i++)
        {
            var before = brush.Faces[i];
            var after = result.Faces[i];
            Assert.InRange(Vector3.Distance(before.Plane.Normal, after.Plane.Normal), 0, .00001f);
            Assert.InRange(Math.Abs(before.Plane.Dist - after.Plane.Dist), 0, .0001f);
            Vector3 origin = before.Plane.Normal * before.Plane.Dist;
            Vector3 point = origin + Vector3.Cross(before.Plane.Normal, new Vector3(17, -56, 43));
            Assert.InRange(Vector2.Distance(before.Projection.Evaluate(point), after.Projection.Evaluate(point)), 0, .00001f);
        }
    }

    [Fact]
    public void MountedDdsEditorImageOverridesTheDiffuseStage()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using (var pack = System.IO.Compression.ZipFile.Open(Path.Combine(root.FullName, "textures.pk3"),
                System.IO.Compression.ZipArchiveMode.Create))
            {
                using (var data = pack.CreateEntry("dds/textures/vx/editor.dds").Open())
                    data.Write([68, 68, 83, 32, 124, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0]);
                using (var data = pack.CreateEntry("textures/vx/wall.tga").Open())
                    data.Write([0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 128, 0, 32, 0, 24, 0]);
                using var writer = new StreamWriter(pack.CreateEntry("scripts/wall.shader").Open());
                writer.WriteLine("""
                    textures/vx/wall
                    {
                        qer_editorimage textures/vx/editor.tga
                        {
                            map textures/vx/wall.tga
                        }
                    }
                    """);
            }
            using var files = new Formats.Vfs.VirtualFileSystem();
            files.MountContentRoot(root.FullName);
            Assert.Equal((512, 256), new MapTextureSizes(files).Resolve("vx/wall"));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("enhanced", 4)]
    [InlineData("enhanced 24 8 6 2 0", 1)]
    [InlineData("enhanced 24 8 6 2 2", 8)]
    [InlineData("enhanced 24 0 6 2 2", 1)]
    public void QualityBoundsAreaVisibilityCosts(string command, int taps)
    {
        Assert.True(MapLighting.TryParse(command, out var settings));
        Assert.Equal(taps, settings.AreaSamples);
        Assert.Equal(2, settings.Shadows);
    }

    [Fact]
    public void TranslucentNonSolidDecalsStayVisibleWithoutBlockingTheBake()
    {
        var doc = new VmapDocument();
        var patch = new VmapPatch { Id = 1, Width = 3, Height = 3, Material = "textures/decals/test",
            SurfaceFlags = 0x24c00, ContentFlags = 0x20000000 };
        for (int i = 0; i < 9; i++)
        {
            patch.Controls.Add(new(i % 3, i / 3, 5));
            patch.ControlUvs.Add(new(i % 3, i / 3));
        }
        doc.Patches.Add(patch);
        Assert.NotEmpty(VmapGeometryBuilder.BuildSurfaces(doc));
        Assert.Empty(LightTrace.World(doc));
        patch.ContentFlags |= 1;
        Assert.NotEmpty(LightTrace.World(doc));
    }

    [Fact]
    public void AreaShadowHardensAtContactAndWidensWithSeparation()
    {
        static LightTrace Blocker(float z, float left) => new([
            new(new(left, -20, z), new(20, -20, z), new(left, 20, z), 0),
            new(new(20, -20, z), new(20, 20, z), new(left, 20, z), 0)
        ]);
        static float Visibility(LightTrace scene, int taps = 8)
            => scene.DiskVisibility(default, Vector3.UnitZ, 100, 4, taps);
        Assert.Equal(0, Visibility(Blocker(10, -5)));
        Assert.Equal(1, Visibility(Blocker(10, 1)));
        var distant = Blocker(90, 1);
        Assert.Equal(1, Visibility(distant, 1));
        Assert.InRange(Visibility(distant), .5f, .875f);
        Assert.Equal(Visibility(distant), Visibility(Blocker(90, 1)));
        Assert.Equal(1, Visibility(Blocker(105, -5)));
    }

    [Fact]
    public void DistantRoofStopsSkyWithoutCastingContactOrBouncingLight()
    {
        static Vector3 Sky(LightTrace scene)
        {
            var rgb = DiffuseGather.Sample(scene, default, Vector3.UnitZ, 8,
                (_, _, _) => throw new Exception(), out var visibility, Vector3.One);
            Assert.Equal(1, visibility);
            return rgb;
        }
        Assert.InRange(Sky(new LightTrace([])).X, .74f, .76f);
        Assert.Equal(Vector3.Zero, Sky(new LightTrace([
            new(new(-20000, -20000, 1000), new(20000, -20000, 1000), new(0, 20000, 1000), 0)
        ])));
    }

    [Fact]
    public void ZeroBudgetDoesNotTraceSecondaryRays()
    {
        Assert.True(MapLighting.TryParse("enhanced 24 0 0", out var settings));
        Assert.Equal(0, settings.Shadows);
        Assert.Equal(Vector3.Zero, DiffuseGather.Sample(new LightTrace([]), default, Vector3.UnitZ,
            settings.Rays, (_, _, _) => throw new Exception(), out var visibility));
        Assert.Equal(1, visibility);
    }

    [Fact]
    public void FirstHitBlocksIndirectTransferAndMeasuresContact()
    {
        static LightTrace.Triangle Surface(float z, int payload)
            => new(new(-5000, -5000, z), new(5000, -5000, z), new(0, 5000, z), payload);
        var far = new LightTrace([Surface(200, 1)]);
        var near = new LightTrace(Enumerable.Range(0, 32).Select(i => Surface(200 - i * 6, i == 31 ? 2 : 1)));
        static Vector3 Incident(Vector3 p, Vector3 normal, int id)
        {
            Assert.Equal(-Vector3.UnitZ, normal);
            return id == 1 ? Vector3.UnitX : Vector3.Zero;
        }
        Assert.True(DiffuseGather.Sample(far, default, Vector3.UnitZ, 16, Incident, out float open).X > .8f);
        Assert.Equal(Vector3.Zero, DiffuseGather.Sample(near, default, Vector3.UnitZ, 16, Incident, out float contact));
        Assert.InRange(contact, .2f, .65f);
        Assert.InRange(open, .97f, 1f);
        Assert.False(near.Blocked(default, Vector3.UnitZ, 13));
        Assert.True(near.Blocked(default, Vector3.UnitZ, 15));
        Assert.False(near.Blocked(default, Vector3.UnitX, 100));
    }

    [Fact]
    public void XonoticPointScaleNormalizesLinearColorAndClampsDistance()
    {
        var doc = new VmapDocument();
        doc.Entities.Add(new() { ClassName = "light", Fields =
            { ["origin"] = "0 0 96", ["light"] = "120", ["_color"] = "0.25 0.5 0.8" } });
        var light = Assert.Single(MapEmitter.Read(doc));
        Assert.Equal(900000, light.Photons);
        Assert.Equal(1, light.Color.Z);
        Assert.InRange(light.Color.X, .084f, .085f);
        var trace = new LightTrace([]);
        Vector3 dir = default;
        Assert.Equal(900000f / (95 * 95) / 255, light.Sample(Vector3.UnitZ, Vector3.UnitZ, trace, ref dir).Z, 5);
        Assert.Equal(900000f / (16 * 16) / 255, light.Sample(new(0, 0, 95), Vector3.UnitZ, trace, ref dir).Z, 5);
        Assert.Equal(Vector3.Zero, light.Sample(default, -Vector3.UnitZ, trace, ref dir));
    }
}
