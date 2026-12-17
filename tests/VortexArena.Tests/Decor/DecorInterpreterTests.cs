using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using VortexArena.Formats.Bsp;
using Xunit;

namespace VortexArena.Tests.Decor;

public sealed class DecorInterpreterTests
{
    private const int Q3ContentsSolid = 0x00000001;
    private const int Q3ContentsWater = 0x00000020;
    private const int Q3ContentsTranslucent = 0x20000000;

    // =============================================================================================
    //  Geometry Builder Helpers
    // =============================================================================================

    private static VmapBrush MakeBox(
        int id,
        Vector3 min,
        Vector3 max,
        string material = "textures/exx/base_wall01",
        int contentFlags = Q3ContentsSolid,
        int surfaceFlags = 0)
    {
        var b = new VmapBrush { Id = id, ContentFlags = contentFlags };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            SurfaceFlags = surfaceFlags,
            ContentFlags = contentFlags,
        });

        Face(new Vector3( 1,  0,  0),  max.X);
        Face(new Vector3(-1,  0,  0), -min.X);
        Face(new Vector3( 0,  1,  0),  max.Y);
        Face(new Vector3( 0, -1,  0), -min.Y);
        Face(new Vector3( 0,  0,  1),  max.Z);
        Face(new Vector3( 0,  0, -1), -min.Z);
        b.IsToolBrush = b.ClassifyToolBrush();
        return b;
    }

    private static VmapBrush MakeRampWedge(
        int id,
        Vector3 min,
        Vector3 max,
        string material = "textures/trak5x/base/base_base1b")
    {
        // Ramp rising along +X from z = min.Z at x = min.X to z = max.Z at x = max.X.
        var b = new VmapBrush { Id = id, ContentFlags = Q3ContentsSolid };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = Q3ContentsSolid,
        });

        float dx = max.X - min.X;
        float dz = max.Z - min.Z;
        Vector3 slopeN = Vector3.Normalize(new Vector3(-dz, 0f, dx));
        float slopeD = Vector3.Dot(slopeN, new Vector3(min.X, min.Y, min.Z));

        Face(new Vector3( 1,  0,  0),  max.X);
        Face(new Vector3(-1,  0,  0), -min.X);
        Face(new Vector3( 0,  1,  0),  max.Y);
        Face(new Vector3( 0, -1,  0), -min.Y);
        Face(new Vector3( 0,  0, -1), -min.Z);
        Face(slopeN, slopeD);
        b.IsToolBrush = b.ClassifyToolBrush();
        return b;
    }

    internal static VmapEntity MakePointEntity(int id, string className, Vector3 origin)
    {
        var e = new VmapEntity { Id = id, ClassName = className };
        e.Fields["classname"] = className;
        e.SetOrigin(origin);
        return e;
    }

    /// <summary>
    /// Build a sealed rectangular room with interior spanning [min, max], walls of thickness <paramref name="wall"/>,
    /// optionally omitting the ceiling (open courtyard) or capping with a sky brush.
    /// </summary>
    internal static void AddRoomShell(
        VmapDocument doc,
        Vector3 min,
        Vector3 max,
        float wall = 32f,
        bool addCeiling = true,
        bool skyCeiling = false,
        bool omitEastWall = false,
        bool omitWestWall = false)
    {
        // Floor
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),
            new Vector3(min.X - wall, min.Y - wall, min.Z - wall),
            new Vector3(max.X + wall, max.Y + wall, min.Z),
            "textures/trak5x/base/base_base1b"));

        // Ceiling (opaque or sky)
        if (addCeiling)
        {
            doc.Brushes.Add(MakeBox(doc.NextBrushId(),
                new Vector3(min.X - wall, min.Y - wall, max.Z),
                new Vector3(max.X + wall, max.Y + wall, max.Z + wall),
                skyCeiling ? "textures/skies/dusk" : "textures/trak5x/base/base_base1c",
                surfaceFlags: skyCeiling ? VmapGeometryBuilder.SurfaceSky : 0));
        }

        // North (+Y) & South (-Y) walls
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),
            new Vector3(min.X - wall, max.Y, min.Z),
            new Vector3(max.X + wall, max.Y + wall, max.Z)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),
            new Vector3(min.X - wall, min.Y - wall, min.Z),
            new Vector3(max.X + wall, min.Y, max.Z)));

        // West (-X) & East (+X) walls
        if (!omitWestWall)
        {
            doc.Brushes.Add(MakeBox(doc.NextBrushId(),
                new Vector3(min.X - wall, min.Y, min.Z),
                new Vector3(min.X, max.Y, max.Z)));
        }
        if (!omitEastWall)
        {
            doc.Brushes.Add(MakeBox(doc.NextBrushId(),
                new Vector3(max.X, min.Y, min.Z),
                new Vector3(max.X + wall, max.Y, max.Z)));
        }
    }

    /// <summary>Build a dividing wall along X in [x0, x1] spanning Y in [yMin, yMax], Z in [zMin, zMax] with a rectangular opening.</summary>
    private static void AddWallWithOpeningX(
        VmapDocument doc,
        float x0, float x1,
        float yMin, float yMax,
        float zMin, float zMax,
        float openY0, float openY1,
        float openZ0, float openZ1,
        string? fillOpeningMaterial = null,
        int fillContentFlags = Q3ContentsSolid)
    {
        // Left jamb
        if (openY0 > yMin)
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, yMin, zMin), new Vector3(x1, openY0, zMax)));
        // Right jamb
        if (openY1 < yMax)
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, openY1, zMin), new Vector3(x1, yMax, zMax)));
        // Sill
        if (openZ0 > zMin)
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, openY0, zMin), new Vector3(x1, openY1, openZ0)));
        // Header / lintel
        if (openZ1 < zMax)
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, openY0, openZ1), new Vector3(x1, openY1, zMax)));
        // Optional glass pane filling opening
        if (!string.IsNullOrEmpty(fillOpeningMaterial))
        {
            float xm = (x0 + x1) * 0.5f;
            doc.Brushes.Add(MakeBox(doc.NextBrushId(),
                new Vector3(xm - 4f, openY0, openZ0),
                new Vector3(xm + 4f, openY1, openZ1),
                fillOpeningMaterial,
                fillContentFlags));
        }
    }

    private static DecorThemePack MakeSampleTheme() => new()
    {
        Id = "test_stone_keep",
        DisplayName = "Test Stone Keep",
        Version = 1,
        Category = DecorThemeCategory.Medieval,
        Materials = new Dictionary<SurfaceRole, DecorRoleMaterialSpec>
        {
            [SurfaceRole.WallMain] = new DecorRoleMaterialSpec
            {
                Role = SurfaceRole.WallMain,
                BaseTexture = "textures/stein1x/stein_wall01",
                OverlayLayers = new[]
                {
                    new DecorMaterialLayerSpec { Texture = "textures/terrain01x/dirt01", Channel = WeatheringChannel.Dirt, Strength = 0.7f, HeightMin = 0f, HeightMax = 80f },
                    new DecorMaterialLayerSpec { Texture = "textures/terrain01x/moss01", Channel = WeatheringChannel.Moss, Strength = 0.8f },
                },
            },
            [SurfaceRole.Floor] = new DecorRoleMaterialSpec
            {
                Role = SurfaceRole.Floor,
                BaseTexture = "textures/stein1x/stein_floor01",
                OverlayLayers = new[]
                {
                    new DecorMaterialLayerSpec { Texture = "textures/terrain01x/dirt01", Channel = WeatheringChannel.Grime, Strength = 0.6f },
                    new DecorMaterialLayerSpec { Texture = "textures/stein1x/stein_worn", Channel = WeatheringChannel.Wear, Strength = 0.7f },
                    new DecorMaterialLayerSpec { Texture = "textures/terrain01x/moss01", Channel = WeatheringChannel.Moss, Strength = 0.7f },
                },
            },
        },
        Variants = new[]
        {
            new DecorVariantSpec
            {
                Id = "overgrown",
                DisplayName = "Overgrown",
                DirtBias = 1.2f,
                WearBias = 1.1f,
                GreeneryBias = 1.4f,
            },
        },
    };

    // =============================================================================================
    //  D2 — Spatial Fields & Deterministic Blend-Mask Generation
    // =============================================================================================

    [Fact]
    public void ReviewViews_SelectSupportedCamerasAndOmitMissingFeatures()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, Vector3.Zero, new Vector3(512,512,192));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(256,256,32)));
        var map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, map);
        var views = DecorReviewViews.Select(fields);
        Assert.Equal(views, DecorReviewViews.Select(fields));
        Assert.Equal(new[] { "corner", "room" }, views.Select(v => v.Kind));
        foreach (var view in views)
        {
            Assert.True(map.Voxels.TryGetCell(view.Eye, out var air) && !air.InLiquid);
            Assert.InRange(view.Eye.Z, 45.99f, 46.01f);
            Assert.InRange(view.Eye.X, 18, 494);
            Assert.InRange(view.Eye.Y, 18, 494);
            Assert.True(Vector3.Distance(view.Target, view.Eye) > 64);
        }
        Assert.Empty(DecorReviewViews.Select(new DecorFieldSampler(doc, new InterpretedMap())));
    }

    [Fact]
    public void ReviewViews_RejectSightlinesBlockedByNonSolidPatches()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, Vector3.Zero, new Vector3(512, 512, 192));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(256, 256, 32)));
        var map = MapInterpreter.Interpret(doc);
        var view = DecorReviewViews.Select(new DecorFieldSampler(doc, map)).Single(v => v.Kind == "room");
        var forward = Vector3.Normalize(view.Target - view.Eye);
        var side = Vector3.Cross(forward, Vector3.UnitZ);
        var panel = new VmapPatch { Id = 1, Width = 3, Height = 3, Material = "textures/test/curved" };
        for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            panel.Controls.Add(view.Eye + forward * (x == 0 ? 67 : 60) + side * (42 * x) + Vector3.UnitZ * (38 * y));
            panel.ControlUvs.Add(new Vector2(x, y));
        }
        doc.Patches.Add(panel);
        var index = new VmapPickIndex();
        index.EnsureBuilt(doc, 0);
        Assert.True(VmapPicking.IsOccluded(index, view.Eye, view.Target));
        var updated = DecorReviewViews.Select(new DecorFieldSampler(doc, map)).Single(v => v.Kind == "room");
        Assert.False(VmapPicking.IsOccluded(index, updated.Eye, updated.Target));
    }

    [Fact]
    public void ReviewAndSolver_RejectDoorwayBetweenTwoOpenSpaces()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, Vector3.Zero, new Vector3(512,512,192));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(128,256,32)));
        var layout = MapInterpreter.Interpret(doc);
        Vector3 min = new(248,192,0), max = new(264,320,128);
        var map = new InterpretedMap
        {
            Rooms = layout.Rooms, Voxels = layout.Voxels, Surfaces = layout.Surfaces,
            Features = [new InterpretedFeature
            {
                Id = 1, RoomId = layout.Rooms.First().Id, Kind = InterpretedFeatureKind.Doorway,
                FacingNormal = Vector3.UnitX, ClearMin = min, ClearMax = max, BoundsMin = min, BoundsMax = max,
                Width = 128, Height = 128, Depth = 16,
            }],
        };
        var pack = new DecorThemePack
        {
            Id = "doors", KitRules = [new DecorKitRule
            {
                RuleId = "arch", Kind = DecorKitRuleKind.Module, TargetClass = DecorTargetClass.Doorway,
                ProfileOrModuleId = "round_arch", DensityWeight = 2, ScaleDial = DecorDialKind.None,
                Width = 128, Height = 128, ReliefDepth = 6,
            }]
        };
        Assert.DoesNotContain(DecorReviewViews.Select(new DecorFieldSampler(doc, map)), v => v.Kind == "door");
        Assert.Empty(DecorSolver.Solve(doc, map, pack).Pieces);
    }

    [Fact]
    public void Panels_FollowActualBrushPlanesAndRespectDetailAndPreservation()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, Vector3.Zero, new Vector3(512,512,192));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(256,256,32)));
        var map = MapInterpreter.Interpret(doc);
        var rule = new DecorKitRule
        {
            Kind = DecorKitRuleKind.Module, TargetClass = DecorTargetClass.Panel, ProfileOrModuleId = "conduit",
            RuleId = "test", Width = 112, Height = 120, ReliefDepth = 7, DialSensitivity = 1,
            ScaleDial = DecorDialKind.Detail, DensityWeight = 2,
            MaterialRole = SurfaceRole.WallMain, SecondaryRole = SurfaceRole.Floor,
        };
        var pack = new DecorThemePack { Id = "paneltest", KitRules = [rule] };
        var recipe = doc.Decor.Recipe;
        recipe.KeepCustomTextures = false;
        recipe.Detail = 1;
        var solved = DecorSolver.Solve(doc, map, pack);
        Assert.NotEmpty(solved.Pieces);
        Assert.All(solved.Pieces, piece =>
        {
            Assert.Equal(DecorTargetClass.Panel, piece.TargetClass);
            Assert.True(piece.Mesh.ValidateGeometry(out _));
            Assert.All(piece.Mesh.Vertices, v =>
            {
                float d = Vector3.Dot(v - piece.AnchorPos, piece.AnchorNormal);
                Assert.InRange(d, -.01f, piece.AnchorNormal.Z > .45f ? .85f : 7.01f);
            });
        });
        var returns = solved.Pieces.Where(p => p.AnchorKey.Contains(":return:")).ToArray();
        Assert.Equal(4, returns.Length);
        foreach (var piece in returns)
        {
            Assert.True(piece.Mesh.TriangleCount >= 32);
            Assert.True(piece.BoundsMax.X-piece.BoundsMin.X < 6);
            Assert.True(piece.BoundsMax.Y-piece.BoundsMin.Y < 6);
        }
        Assert.All(solved.Surfaces, s => Assert.Equal("conduit", s.Finish.Profile));
        recipe.Detail = 0;
        Assert.Empty(DecorSolver.Solve(doc, map, pack).Pieces);
        recipe.Detail = 1;
        recipe.KeepCustomTextures = true;
        Assert.Empty(DecorSolver.Solve(doc, map, pack).Pieces);
    }

    [Fact]
    public void FieldSampler_Enclosure_HigherInCornersThanOpenCenter()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(512, 512, 192));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(256, 256, 32)));

        InterpretedMap interpreted = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, interpreted);

        DecorFieldSample openFloor = fields.Sample(new Vector3(256, 256, 0), Vector3.UnitZ);
        DecorFieldSample cornerFloor = fields.Sample(new Vector3(8, 8, 0), Vector3.UnitZ);
        DecorFieldSample openWall = fields.Sample(new Vector3(0, 256, 96), Vector3.UnitX);
        DecorFieldSample cornerWall = fields.Sample(new Vector3(0, 8, 8), Vector3.UnitX);

        Assert.InRange(openFloor.Enclosure, 0f, 0.08f);
        Assert.True(cornerFloor.Enclosure > openFloor.Enclosure + 0.25f,
            $"Expected corner floor enclosure ({cornerFloor.Enclosure:F3}) >> open floor ({openFloor.Enclosure:F3})");
        Assert.True(cornerWall.Enclosure > openWall.Enclosure + 0.20f,
            $"Expected corner wall enclosure ({cornerWall.Enclosure:F3}) >> mid-wall ({openWall.Enclosure:F3})");
    }

    [Fact]
    public void FieldSampler_SkyExposure_HigherOutdoorsThanIndoors()
    {
        var doc = new VmapDocument();
        // Indoor room: x in [0, 384]
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(384, 384, 192), addCeiling: true, skyCeiling: false, omitEastWall: true);
        // Dividing wall with doorway at x in [384, 416]
        AddWallWithOpeningX(doc, 384, 416, 0, 384, 0, 192, 128, 256, 0, 128);
        // Outdoor courtyard with sky ceiling: x in [416, 800]
        AddRoomShell(doc, new Vector3(416, 0, 0), new Vector3(800, 384, 192), addCeiling: true, skyCeiling: true, omitWestWall: true);
        // Floor continuity across doorway threshold
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(384, 0, -32), new Vector3(416, 384, 0)));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(192, 192, 32)));

        InterpretedMap interpreted = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, interpreted);

        DecorFieldSample indoors = fields.Sample(new Vector3(192, 192, 0), Vector3.UnitZ);
        DecorFieldSample outdoors = fields.Sample(new Vector3(608, 192, 0), Vector3.UnitZ);

        Assert.InRange(indoors.SkyExposure, 0f, 0.15f);
        Assert.True(outdoors.SkyExposure > 0.75f,
            $"Expected courtyard SkyExposure > 0.75, got {outdoors.SkyExposure:F3}");
        Assert.True(outdoors.SkyExposure > indoors.SkyExposure + 0.6f);
    }

    [Fact]
    public void FieldSampler_FloorHeight_TrafficWear_AndDampness_RespondAccurately()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(512, 512, 192));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(128, 128, 32)));
        doc.Entities.Add(MakePointEntity(2, "weapon_rocketlauncher", new Vector3(160, 128, 24)));

        // Water pool in the northeast quadrant
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),
            new Vector3(368, 368, 0),
            new Vector3(512, 512, 32),
            "textures/liquids/water01",
            contentFlags: Q3ContentsWater | Q3ContentsTranslucent));

        InterpretedMap interpreted = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, interpreted);

        // FloorHeight
        DecorFieldSample floorPt = fields.Sample(new Vector3(256, 256, 0), Vector3.UnitZ);
        DecorFieldSample lowWall = fields.Sample(new Vector3(0, 256, 24), Vector3.UnitX);
        DecorFieldSample highWall = fields.Sample(new Vector3(0, 256, 132), Vector3.UnitX);
        Assert.Equal(0f, floorPt.FloorHeight, precision: 2);
        Assert.InRange(lowWall.FloorHeight, 20f, 28f);
        Assert.InRange(highWall.FloorHeight, 126f, 138f);

        // TrafficWear: near spawn+weapon vs far corner
        DecorFieldSample busyFloor = fields.Sample(new Vector3(144, 128, 0), Vector3.UnitZ);
        DecorFieldSample quietFloor = fields.Sample(new Vector3(480, 48, 0), Vector3.UnitZ);
        Assert.True(busyFloor.TrafficWear > 0.5f, $"Expected high traffic wear near spawn/weapon, got {busyFloor.TrafficWear:F3}");
        Assert.True(busyFloor.TrafficWear > quietFloor.TrafficWear + 0.4f);

        // Dampness: near water volume vs dry high wall
        DecorFieldSample nearWater = fields.Sample(new Vector3(360, 400, 0), Vector3.UnitZ);
        Assert.True(nearWater.Dampness > 0.65f, $"Expected high dampness near water, got {nearWater.Dampness:F3}");
        Assert.True(nearWater.Dampness > highWall.Dampness + 0.4f);
    }

    [Fact]
    public void GenerateFaceBlendMask_IsDeterministic_RespondsToDials_AndPacksIntoBlendAtlas()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(512, 512, 192), addCeiling: true, skyCeiling: true);
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(256, 256, 32)));

        InterpretedMap interpreted = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, interpreted);
        DecorThemePack theme = MakeSampleTheme();
        DecorVariantSpec variant = theme.Variants[0];

        // Floor brush is brush 0, top face (+Z) is face index 4
        VmapBrush floorBrush = doc.Brushes[0];
        int topFaceIdx = floorBrush.Faces.FindIndex(f => f.Plane.Normal.Z > 0.9f);
        Assert.True(topFaceIdx >= 0);

        byte[] maskA = DecorFieldSampler.GenerateFaceBlendMask(
            interpreted, fields, floorBrush, topFaceIdx, theme, variant, wearDial: 0.7f, greeneryDial: 0.8f, resolution: 16, seed: 42);
        byte[] maskB = DecorFieldSampler.GenerateFaceBlendMask(
            interpreted, fields, floorBrush, topFaceIdx, theme, variant, wearDial: 0.7f, greeneryDial: 0.8f, resolution: 16, seed: 42);
        byte[] maskNoGreen = DecorFieldSampler.GenerateFaceBlendMask(
            interpreted, fields, floorBrush, topFaceIdx, theme, variant, wearDial: 0.7f, greeneryDial: 0.0f, resolution: 16, seed: 42);
        byte[] maskOtherSeed = DecorFieldSampler.GenerateFaceBlendMask(
            interpreted, fields, floorBrush, topFaceIdx, theme, variant, wearDial: 0.7f, greeneryDial: 0.8f, resolution: 16, seed: 999);

        Assert.Equal(16 * 16 * 4, maskA.Length);
        Assert.Equal(maskA, maskB); // 100% deterministic!
        Assert.NotEqual(maskA, maskOtherSeed);

        long sumR = 0, sumG = 0, sumA = 0, sumANoGreen = 0;
        for (int i = 0; i < maskA.Length; i += 4)
        {
            sumR += maskA[i];
            sumG += maskA[i + 1];
            sumA += maskA[i + 3];
            sumANoGreen += maskNoGreen[i + 3];
        }
        Assert.True(sumR > 0, "Expected non-zero R (Dirt/Grime) channel");
        Assert.True(sumG > 0, "Expected non-zero G (Wear/Rust) channel");
        Assert.True(sumA > 0, "Expected non-zero A (Moss/Greenery) channel under sky with greeneryDial=0.8");
        Assert.Equal(0, sumANoGreen); // greeneryDial=0 suppresses A channel completely

        // Emit directly into VmapBlendMap and pack into VmapBlendAtlas
        VmapBlendMap bm = DecorFieldSampler.ApplyFaceBlendMaskToDocument(
            doc, interpreted, fields, floorBrush, topFaceIdx, theme, variant, wearDial: 0.7f, greeneryDial: 0.8f, resolution: 16, seed: 42);
        Assert.True(bm.IsValid);
        Assert.Equal(bm.Id, floorBrush.Faces[topFaceIdx].BlendMapId);

        VmapBlendAtlas atlas = VmapBlendAtlas.Build(doc);
        Assert.False(atlas.IsEmpty);
        Assert.True(atlas.Slots.ContainsKey(bm.Id));
        byte[][] pages = atlas.RasterizePages(doc);
        Assert.Single(pages);
        Assert.Contains(pages[0], b => b > 0);
    }

    // =============================================================================================
    //  D9 — Playable-Air Voxel Flood & Watershed Multi-Room Segmentation
    // =============================================================================================

    [Fact]
    public void Interpreter_VoxelFlood_SingleRoomHasAccurateMetricsAndClearance()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(512, 512, 192));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(256, 256, 32)));

        InterpretedMap map = MapInterpreter.Interpret(doc);

        Assert.True(map.UsedSpawnSeeds);
        Assert.Single(map.Rooms);
        Assert.True(map.Voxels.PlayableCellCount >= 30 * 30 * 10);

        Assert.True(map.Voxels.TryGetCell(new Vector3(256, 256, 24), out PlayableAirCell centerCell));
        Assert.True(map.Voxels.TryGetCell(new Vector3(8, 256, 24), out PlayableAirCell edgeCell));
        Assert.True(centerCell.WallDistance > edgeCell.WallDistance + 160f,
            $"Expected center WallDistance ({centerCell.WallDistance}) >> edge ({edgeCell.WallDistance})");
        Assert.InRange(centerCell.ClearanceHeight, 176f, 208f);
        Assert.False(centerCell.SkyVisible);
    }

    [Fact]
    public void Interpreter_Watershed_SplitsTwoRoomsThroughDoorwayPinch()
    {
        var doc = new VmapDocument();
        // West Room: x in [0, 512], y in [0, 512], z in [0, 192]
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(512, 512, 192), omitEastWall: true);
        // Dividing wall x in [512, 544] with 128u wide x 128u tall doorway at y in [192, 320], z in [0, 128]
        AddWallWithOpeningX(doc, 512, 544, 0, 512, 0, 192, 192, 320, 0, 128);
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(512, 0, -32), new Vector3(544, 512, 0)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(512, 0, 192), new Vector3(544, 512, 224)));
        // East Room: x in [544, 1056], y in [0, 512], z in [0, 192]
        AddRoomShell(doc, new Vector3(544, 0, 0), new Vector3(1056, 512, 192), omitWestWall: true);

        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(256, 256, 32)));

        InterpretedMap map = MapInterpreter.Interpret(doc);

        Assert.Equal(2, map.Rooms.Count);
        Assert.Single(map.Portals);
        Assert.True(map.Portals[0].IsWalkable);
        Assert.Contains(map.Rooms[1].Id, map.Rooms[0].AdjacentRoomIds);
        Assert.Contains(map.Rooms[0].Id, map.Rooms[1].AdjacentRoomIds);

        IReadOnlyList<InterpretedFeature> doors = map.FeaturesOfKind(InterpretedFeatureKind.Doorway);
        Assert.Single(doors);
        InterpretedFeature door = doors[0];
        Assert.InRange(door.Width, 96f, 144f);
        Assert.InRange(door.Height, 112f, 144f);
        Assert.True(door.ClearMax.Y - door.ClearMin.Y >= 96f);
        Assert.True(door.ClearMax.Z - door.ClearMin.Z >= 112f);
        Assert.True(door.RoomId > 0 && door.SecondaryRoomId > 0 && door.RoomId != door.SecondaryRoomId);
    }

    [Fact]
    public void Interpreter_ThreeRooms_InfersHallCorridorAndCourtyardRoles()
    {
        var doc = new VmapDocument();
        // Room 1: Hall [0..512, 0..512, 0..192]
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(512, 512, 192), omitEastWall: true);
        // Doorway 1: x in [512..544], y in [208..304] (96u wide)
        AddWallWithOpeningX(doc, 512, 544, 0, 512, 0, 192, 208, 304, 0, 128);
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(512, 176, -32), new Vector3(544, 336, 0)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(512, 176, 192), new Vector3(544, 336, 224)));

        // Room 2: Narrow Corridor [544..1056, 176..336, 0..160] (512u long x 160u wide)
        AddRoomShell(doc, new Vector3(544, 176, 0), new Vector3(1056, 336, 160), omitWestWall: true, omitEastWall: true);

        // Doorway 2: x in [1056..1088], y in [208..304] (96u wide)
        AddWallWithOpeningX(doc, 1056, 1088, 0, 512, 0, 192, 208, 304, 0, 128);
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(1056, 176, -32), new Vector3(1088, 336, 0)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(1056, 176, 192), new Vector3(1088, 336, 224)));

        // Room 3: Open-sky Courtyard [1088..1600, 0..512, 0..192]
        AddRoomShell(doc, new Vector3(1088, 0, 0), new Vector3(1600, 512, 192), addCeiling: false, omitWestWall: true);

        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(256, 256, 32)));

        InterpretedMap map = MapInterpreter.Interpret(doc);

        Assert.Equal(3, map.Rooms.Count);
        Assert.Contains(map.Rooms, r => r.Role == RoomRole.Courtyard);
        Assert.Contains(map.Rooms, r => r.Role == RoomRole.Corridor);
        Assert.True(map.FeaturesOfKind(InterpretedFeatureKind.Doorway).Count >= 2);
        Assert.Contains(DecorReviewViews.Select(new DecorFieldSampler(doc, map)), v => v.Kind == "door");
    }

    // =============================================================================================
    //  D9 — Surface Classification, Pillars, Stairs, Ramps, Windows, Bays, Vaults
    // =============================================================================================

    [Fact]
    public void Interpreter_FitsRotatedColumnAndRejectsSquareBoundsOfDiagonalWallAndWedge()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, Vector3.Zero, new Vector3(640, 640, 192));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(64, 64, 32)));
        VmapBrush RotatedBox(Vector3 center, float width, float depth, float angle)
        {
            var extents = new Vector3(width / 2, depth / 2, 96);
            var box = MakeBox(doc.NextBrushId(), -extents, extents);
            foreach (var face in box.Faces)
            {
                var n = Vector3.Transform(face.Plane.Normal, Matrix4x4.CreateRotationZ(angle));
                face.Plane = new VmapPlane(n, face.Plane.Dist + Vector3.Dot(center, n));
            }
            return box;
        }

        doc.Brushes.Add(RotatedBox(new Vector3(160, 160, 96), 64, 32, MathF.PI / 6));
        doc.Brushes.Add(RotatedBox(new Vector3(448, 160, 96), 112, 16, MathF.PI / 4));
        doc.Brushes.Add(MakeRampWedge(doc.NextBrushId(), new Vector3(128, 420, 0), new Vector3(192, 484, 128)));
        var map = MapInterpreter.Interpret(doc);
        var pillar = Assert.Single(map.FeaturesOfKind(InterpretedFeatureKind.Pillar));
        Assert.InRange(pillar.Width, 63.9f, 64.1f);
        Assert.InRange(pillar.Depth, 31.9f, 32.1f);
        Assert.InRange(pillar.TangentRight.Y, 0.499f, 0.501f);
        Assert.InRange(pillar.FacingNormal.X, -0.501f, -0.499f);

        var origin = pillar.Center with { Z = pillar.BoundsMin.Z };
        var mesh = DecorKitGeometry.GenerateModule("pillar_tech_brace", new DecorModuleSpec(
            origin, pillar.TangentRight, Vector3.UnitZ, pillar.FacingNormal,
            pillar.Width, pillar.Height, pillar.Depth, ReliefDepth: 8));
        var pieces = new List<DecorSolvedPiece>
        {
            new()
            {
                PieceId = $"room:{pillar.RoomId}:pillar:{pillar.Id}:pillar_tech_brace",
                RoomId = pillar.RoomId, LayerKind = DecorKitRuleKind.Module, TargetClass = DecorTargetClass.Pillar,
                Mesh = mesh, AnchorPos = origin, BoundsMin = mesh.BoundsMin, BoundsMax = mesh.BoundsMax,
            },
        };
        DecorFairnessChecker.CheckAndRemediate(map, pieces, [], new DecorVariantSpec(), doc,
            new DecorFairnessSettings { MaxTouchRelief = 3 });
        Assert.Single(pieces);
        Assert.NotEmpty(mesh.Vertices);
        Assert.All(mesh.Vertices, vertex =>
        {
            Vector3 offset = vertex - origin;
            Assert.True(MathF.Abs(Vector3.Dot(offset, pillar.TangentRight)) <= 35.01f);
            Assert.True(MathF.Abs(Vector3.Dot(offset, pillar.FacingNormal)) <= 19.01f);
        });
    }

    [Fact]
    public void Interpreter_ClassifiesAndMergesSurfaces_RecognizesPillarStairsRampAndWindows()
    {
        var doc = new VmapDocument();
        // Large hall [0..640, 0..512, 0..192] with east wall split for glass window + unglazed window
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(640, 512, 192), omitEastWall: true);

        // East wall at x in [640..672]:
        //   y in [0..96]: solid
        //   y in [96..192], z in [48..128]: glass window
        //   y in [192..320]: solid
        //   y in [320..416], z in [64..144]: unglazed window opening
        //   y in [416..512]: solid
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(640, 0, 0), new Vector3(672, 96, 192)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(640, 96, 0), new Vector3(672, 192, 48)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(640, 96, 128), new Vector3(672, 192, 192)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(652, 96, 48), new Vector3(660, 192, 128),
            "textures/glassx/clear_window", Q3ContentsSolid | Q3ContentsTranslucent));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(640, 192, 0), new Vector3(672, 320, 192)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(640, 320, 0), new Vector3(672, 416, 64)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(640, 320, 144), new Vector3(672, 416, 192)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(640, 416, 0), new Vector3(672, 512, 192)));

        // Tall freestanding pillar: 48x48x192
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(240, 240, 0), new Vector3(288, 288, 192)));

        // Ambiguous short freestanding block (48x48x56) -> should trigger Pillar vs Cover question!
        int shortBlockId = doc.NextBrushId();
        doc.Brushes.Add(MakeBox(shortBlockId, new Vector3(440, 240, 0), new Vector3(488, 288, 56)));

        // 4-step brush staircase rising along +X (16u rise, 24u run, 96u wide)
        for (int s = 0; s < 4; s++)
        {
            float x0 = 64f + s * 24f;
            float z1 = (s + 1) * 16f;
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, 48, 0), new Vector3(x0 + 24f, 144, z1)));
        }

        // Walkable ramp (~26.5 deg slope: 128u run, 64u rise, 96u wide)
        doc.Brushes.Add(MakeRampWedge(doc.NextBrushId(), new Vector3(64, 352, 0), new Vector3(192, 448, 64)));

        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(320, 128, 32)));

        InterpretedMap map = MapInterpreter.Interpret(doc);

        // Pillar doesn't split the single hall into multiple rooms
        Assert.Single(map.Rooms);

        // Surface runs: Floor, Wall, Ceiling, Slope, Step all present
        Assert.Contains(map.Surfaces, s => s.Class == SurfaceClass.Floor);
        Assert.Contains(map.Surfaces, s => s.Class == SurfaceClass.Wall && s.SpanLength >= 400f && Vector3.Distance(s.FootStart, s.FootEnd) >= 400f);
        Assert.Contains(map.Surfaces, s => s.Class == SurfaceClass.Ceiling);
        Assert.Contains(map.Surfaces, s => s.Class == SurfaceClass.Slope);
        Assert.Contains(map.Surfaces, s => s.Class == SurfaceClass.Step);

        // Features
        IReadOnlyList<InterpretedFeature> pillars = map.FeaturesOfKind(InterpretedFeatureKind.Pillar);
        Assert.True(pillars.Count >= 2, $"Expected tall pillar + ambiguous short block, got {pillars.Count}");
        Assert.Contains(pillars, p => p.Height >= 180f && p.Confidence >= 0.85f);

        Assert.Contains(DecorReviewViews.Select(new DecorFieldSampler(doc, map)), v => v.Kind == "stairs");
        IReadOnlyList<InterpretedFeature> stairs = map.FeaturesOfKind(InterpretedFeatureKind.Stairs);
        Assert.Single(stairs);
        Assert.True(stairs[0].StepCount >= 4);
        Assert.InRange(stairs[0].StepRise, 14f, 18f);

        IReadOnlyList<InterpretedFeature> ramps = map.FeaturesOfKind(InterpretedFeatureKind.Ramp);
        Assert.Single(ramps);
        Assert.InRange(ramps[0].SlopeDegrees, 22f, 32f);

        // Both glass window AND unglazed window recognised
        IReadOnlyList<InterpretedFeature> windows = map.FeaturesOfKind(InterpretedFeatureKind.Window);
        Assert.True(windows.Count >= 2, $"Expected >= 2 windows (glass + unglazed), got {windows.Count}");

        // Architectural wall bays & ceiling vault emitted
        Assert.NotEmpty(map.FeaturesOfKind(InterpretedFeatureKind.Bay));
        Assert.NotEmpty(map.FeaturesOfKind(InterpretedFeatureKind.CeilingVault));

        // Ambiguity question raised for the short freestanding block
        Assert.Contains(map.Questions, q => q.Prompt.Contains("Pillar", StringComparison.OrdinalIgnoreCase)
            && q.CorrectionOptions.Count >= 2);
    }

    [Fact]
    public void Interpreter_BlockLayerMap_ReadsSemanticRegionsAndShapesDirectly()
    {
        var doc = new VmapDocument();
        VmapBlockLayer blk = doc.Blocks; // Default 32u block size

        // Hollow 14x14x7 room (interior x=1..12 -> 384u, y=1..12 -> 384u, z=1..5 -> 160u)
        for (int y = 0; y <= 13; y++)
        for (int x = 0; x <= 13; x++)
        {
            blk.SetCell(new BlockCoord(x, y, 0), "floor");
            blk.SetCell(new BlockCoord(x, y, 6), "roof");
        }
        for (int z = 1; z <= 5; z++)
        {
            for (int x = 0; x <= 13; x++)
            {
                blk.SetCell(new BlockCoord(x, 0, z), "brick");
                blk.SetCell(new BlockCoord(x, 13, z), "brick");
            }
            for (int y = 1; y <= 12; y++)
            {
                blk.SetCell(new BlockCoord(0, y, z), "brick");
                blk.SetCell(new BlockCoord(13, y, z), "brick");
            }
        }

        // Window blocks on east wall (x=13, y=5..7, z=2..4)
        for (int z = 2; z <= 4; z++)
        for (int y = 5; y <= 7; y++)
            blk.SetCell(new BlockCoord(13, y, z), "window");

        // Lamp block on north wall (x=6, y=12, z=4)
        blk.SetCell(new BlockCoord(6, 12, 4), "lamp");

        // Explicit BlockShape.Pillar stack
        for (int z = 1; z <= 5; z++)
            blk.SetCell(new BlockCoord(6, 6, z), "stone", BlockShape.Pillar);

        // Explicit BlockShape.Stairs
        blk.SetCell(new BlockCoord(3, 3, 1), "stone", BlockShape.Stairs, rotation: 0);
        blk.SetCell(new BlockCoord(4, 3, 2), "stone", BlockShape.Stairs, rotation: 0);

        // Explicit BlockShape.Ramp
        blk.SetCell(new BlockCoord(3, 9, 1), "stone", BlockShape.Ramp, rotation: 0);

        // Explicit BlockShape.Arch
        blk.SetCell(new BlockCoord(9, 6, 1), "stone", BlockShape.Arch, rotation: 0);
        blk.SetCell(new BlockCoord(9, 6, 2), "stone", BlockShape.Arch, rotation: 0);

        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(128, 224, 64)));

        InterpretedMap map = MapInterpreter.Interpret(doc);

        Assert.NotEmpty(map.BlockRegions);
        Assert.NotEmpty(map.Rooms);
        Assert.Contains(map.Features, f => f.Kind == InterpretedFeatureKind.Window && f.FromBlockLayer);
        Assert.Contains(map.Features, f => f.Kind == InterpretedFeatureKind.LightFixture && f.FromBlockLayer);
        Assert.Contains(map.Features, f => f.Kind == InterpretedFeatureKind.Pillar && f.FromBlockLayer);
        Assert.Contains(map.Features, f => f.Kind == InterpretedFeatureKind.Stairs && f.FromBlockLayer);
        Assert.Contains(map.Features, f => f.Kind == InterpretedFeatureKind.Ramp && f.FromBlockLayer);
        Assert.Contains(map.Features, f => f.Kind == InterpretedFeatureKind.Doorway && f.FromBlockLayer);
    }

    [Fact]
    public void Interpreter_AttachesGameplayEntities_AndHandlesNoSpawnFallback()
    {
        // Part 1: Gameplay entities attachment
        var doc = new VmapDocument();
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(512, 512, 192));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(128, 128, 32)));
        doc.Entities.Add(MakePointEntity(2, "weapon_railgun", new Vector3(256, 256, 24)));
        doc.Entities.Add(MakePointEntity(3, "item_health_mega", new Vector3(384, 128, 24)));
        doc.Entities.Add(MakePointEntity(4, "team_ctf_redflag", new Vector3(384, 384, 24)));
        doc.Entities.Add(MakePointEntity(5, "light", new Vector3(256, 256, 160)));

        // Brush entity jump pad (trigger_push)
        int padBrushId = doc.NextBrushId();
        doc.Brushes.Add(MakeBox(padBrushId, new Vector3(96, 352, 0), new Vector3(160, 416, 16), "common/trigger"));
        var padEnt = new VmapEntity { Id = 6, ClassName = "trigger_push" };
        padEnt.Fields["classname"] = "trigger_push";
        padEnt.BrushIds.Add(padBrushId);
        doc.Entities.Add(padEnt);

        InterpretedMap map = MapInterpreter.Interpret(doc);
        Assert.Equal(6, map.Entities.Count);
        foreach (InterpretedEntityAttachment ea in map.Entities)
        {
            Assert.Equal(1, ea.RoomId);
            Assert.True(ea.NearestFloorRunId > 0);
            Assert.True(ea.NearestWallRunId > 0);
            Assert.True(ea.ClearanceRadius >= 24f);
        }
        Assert.Contains(map.Entities, e => e.Kind == GameplayEntityKind.Spawn);
        Assert.Contains(map.Entities, e => e.Kind == GameplayEntityKind.Weapon);
        Assert.Contains(map.Entities, e => e.Kind == GameplayEntityKind.Item);
        Assert.Contains(map.Entities, e => e.Kind == GameplayEntityKind.Flag);
        Assert.Contains(map.Entities, e => e.Kind == GameplayEntityKind.Light);
        Assert.Contains(map.Entities, e => e.Kind == GameplayEntityKind.JumpPad && e.Origin.X > 100f && e.Origin.Y > 360f);

        // Part 2: No-spawn fallback seeding & ambiguity question
        var noSpawnDoc = new VmapDocument();
        AddRoomShell(noSpawnDoc, new Vector3(0, 0, 0), new Vector3(384, 384, 160));
        InterpretedMap fallbackMap = MapInterpreter.Interpret(noSpawnDoc);
        Assert.False(fallbackMap.UsedSpawnSeeds);
        Assert.Single(fallbackMap.Rooms);
        Assert.Contains(fallbackMap.Questions, q => q.Id == "q:nospawn");
    }

    // =============================================================================================
    //  D9 — Persistent .vmap VmapDecorState, Undoable Ops, Wire Codec, & Determinism
    // =============================================================================================

    [Fact]
    public void VmapDecor_PlainMapHasZeroDiff_FullDecorRoundTripsByteIdentically()
    {
        // Plain map must emit ZERO decor records.
        var plain = new VmapDocument();
        AddRoomShell(plain, new Vector3(0, 0, 0), new Vector3(256, 256, 128));
        Assert.True(plain.Decor.IsEmpty);
        string plainText = VmapText.Write(plain);
        Assert.DoesNotContain("decor {", plainText, StringComparison.Ordinal);

        // Rich decor state with recipe, corrections, room overrides, piece overrides, and painted masks.
        var doc = new VmapDocument();
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(256, 256, 128));
        doc.Decor.Recipe.ThemeId = "cathedral";
        doc.Decor.Recipe.VariantId = "sanctified";
        doc.Decor.Recipe.Seed = 7;
        doc.Decor.Recipe.Detail = 0.72f;
        doc.Decor.Recipe.Wear = 0.45f;
        doc.Decor.Recipe.Clutter = 0.30f;
        doc.Decor.Recipe.Greenery = 0.60f;
        doc.Decor.Recipe.LightWarmth = 0.25f;
        doc.Decor.Recipe.Brightness = 1.15f;
        doc.Decor.Recipe.KeepItems = true;
        doc.Decor.Recipe.KeepCustomTextures = true;
        doc.Decor.Recipe.KeepCustomLights = false;

        doc.Decor.SetCorrection(new DecorCorrection
        {
            TargetKey = "room:1",
            RoomName = "Main Nave",
            RoomRole = "Arena",
        });
        doc.Decor.SetCorrection(new DecorCorrection
        {
            TargetKey = "feature:pillar:2",
            OverrideClass = "Cover",
            Ignore = false,
        });

        var roomOv = new DecorRoomOverride
        {
            RoomKey = "room:1",
            ThemeId = "stone_keep",
            VariantId = null,
            Seed = 99,
            Detail = 0.85f,
            Greenery = 0.9f,
        };
        roomOv.HiddenLayers.Add("props");
        roomOv.HiddenLayers.Add("lights");
        doc.Decor.Recipe.RoomOverrides.Add(roomOv);

        doc.Decor.Recipe.PieceOverrides.Add(new DecorPieceOverride
        {
            PieceId = "pillar:1:torch:n",
            Pinned = true,
            Removed = false,
            SwapModuleOrPropId = "brazier",
            NudgeOffset = new Vector3(2f, -4f, 8f),
            YawOffsetDeg = 45f,
            LightIntensityOverride = 350f,
        });

        doc.Decor.Recipe.PaintedMasks.Add(new DecorPaintedMaskChannel
        {
            TargetKey = "face:1:0",
            Channel = "greenery",
            Center = new Vector3(64f, 96f, 48f),
            Radius = 96f,
            Strength = 0.8f,
        });

        string written1 = VmapText.Write(doc);
        Assert.Contains("decor {", written1, StringComparison.Ordinal);

        VmapDocument parsed = VmapText.Read(written1);
        Assert.True(doc.Decor.ContentEquals(parsed.Decor));

        string written2 = VmapText.Write(parsed);
        Assert.Equal(written1, written2); // Byte-identical round-trip!
    }

    [Fact]
    public void VmapDecor_UndoableCorrectionOps_ApplyToInterpreter_SuppressQuestions_AndWireRoundTrip()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(512, 512, 192));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(240, 240, 0), new Vector3(288, 288, 56)));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(128, 128, 32)));

        InterpretedMap before = MapInterpreter.Interpret(doc);
        MapInterpretationQuestion pillarQ = Assert.Single(before.Questions);
        string targetFeatureKey = pillarQ.TargetKey;

        var session = new VmapEditSession(doc);
        uint geomBefore = session.GeometryVersion;

        // 1. Apply room rename + role correction
        var roomOp = new SetDecorCorrectionOp("room:1", roomName: "Grand Sanctuary", roomRole: "Arena");
        Assert.True(session.Apply(roomOp));
        Assert.Equal(geomBefore, session.GeometryVersion); // Must NOT trigger world geometry rebuild!
        Assert.True(session.LastTransitionTouchedDecor);
        Assert.False(session.LastTransitionTouchedBrushes);

        // 2. Apply feature reclassification correction (Pillar -> Cover)
        var corrOp = new SetDecorCorrectionOp(targetFeatureKey, overrideClass: "Cover");
        Assert.True(session.Apply(corrOp));

        InterpretedMap after = MapInterpreter.Interpret(doc);
        Assert.Equal("Grand Sanctuary", after.Rooms[0].Name);
        Assert.Equal(RoomRole.Arena, after.Rooms[0].Role);
        Assert.Empty(after.Questions); // Answered question is suppressed!
        Assert.Contains(after.Features, f => f.TargetKey == targetFeatureKey && f.Kind == InterpretedFeatureKind.Cover);

        // 3. Undo & Redo via VmapEditSession
        Assert.True(session.Undo());
        InterpretedMap afterUndo = MapInterpreter.Interpret(doc);
        Assert.Single(afterUndo.Questions); // Question returns after undoing correction!
        Assert.Equal("Grand Sanctuary", afterUndo.Rooms[0].Name);

        Assert.True(session.Redo());
        InterpretedMap afterRedo = MapInterpreter.Interpret(doc);
        Assert.Empty(afterRedo.Questions);

        // 4. Wire codec round-trip for SetDecorCorrectionOp and SetDecorStateOp
        string? corrWire = VmapOpWire.Serialize(corrOp);
        Assert.NotNull(corrWire);
        Assert.StartsWith("decorcorr ", corrWire, StringComparison.Ordinal);
        IVmapOp? decodedCorr = VmapOpWire.Deserialize(corrWire!, doc);
        Assert.IsType<SetDecorCorrectionOp>(decodedCorr);

        var stateClone = doc.Decor.Clone();
        stateClone.Recipe.ThemeId = "foundry";
        stateClone.Recipe.VariantId = "abandoned";
        stateClone.Recipe.Seed = 12;
        var stateOp = new SetDecorStateOp(stateClone, "Switch to Foundry");
        string? stateWire = VmapOpWire.Serialize(stateOp);
        Assert.NotNull(stateWire);
        Assert.StartsWith("decorstate ", stateWire, StringComparison.Ordinal);

        var freshDoc = new VmapDocument();
        IVmapOp? decodedState = VmapOpWire.Deserialize(stateWire!, freshDoc);
        Assert.IsType<SetDecorStateOp>(decodedState);
        Assert.True(decodedState!.Apply(freshDoc));
        Assert.True(stateClone.ContentEquals(freshDoc.Decor));

        // Malformed wire payloads safely return null
        Assert.Null(VmapOpWire.Deserialize("decorcorr 0 1", freshDoc));
        Assert.Null(VmapOpWire.Deserialize("decorstate short", freshDoc));
    }

    [Fact]
    public void Interpreter_Determinism_ProducesByteIdenticalFingerprintAcrossRuns()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(512, 512, 192), omitEastWall: true);
        AddWallWithOpeningX(doc, 512, 544, 0, 512, 0, 192, 192, 320, 0, 128);
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(512, 0, -32), new Vector3(544, 512, 0)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(512, 0, 192), new Vector3(544, 512, 224)));
        AddRoomShell(doc, new Vector3(544, 0, 0), new Vector3(1056, 512, 192), omitWestWall: true);
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(240, 240, 0), new Vector3(288, 288, 192)));
        doc.Brushes.Add(MakeRampWedge(doc.NextBrushId(), new Vector3(640, 64, 0), new Vector3(768, 160, 64)));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(128, 128, 32)));
        doc.Entities.Add(MakePointEntity(2, "weapon_rocketlauncher", new Vector3(800, 256, 24)));

        string fp1 = MapInterpreter.Interpret(doc).ComputeFingerprint();
        string fp2 = MapInterpreter.Interpret(doc).ComputeFingerprint();
        string fp3 = MapInterpreter.Interpret(VmapText.Read(VmapText.Write(doc))).ComputeFingerprint();

        Assert.Equal(64, fp1.Length);
        Assert.Equal(fp1, fp2);
        Assert.Equal(fp1, fp3);
    }

    [Fact]
    public void WidelySeparatedSpawnRoomsBothSurviveTheVoxelBudget()
    {
        var doc = new VmapDocument();
        Vector3 distant = new(12000, 12000, 0);
        foreach (var origin in new[] { Vector3.Zero, distant })
        {
            AddRoomShell(doc, origin, origin + new Vector3(512, 512, 256), wall: 96f);
            doc.Entities.Add(MakePointEntity(doc.Entities.Count + 1, "info_player_deathmatch", origin + new Vector3(256, 256, 64)));
        }

        var grid = MapInterpreter.Interpret(doc).Voxels;
        Assert.True(grid.CellSize > MapInterpreter.VoxelSize);
        var first = grid.FindRoomIdNear(new(256, 256, 64));
        var second = grid.FindRoomIdNear(distant + new Vector3(256, 256, 64));
        Assert.True(first > 0 && second > 0);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void CollapsedControlNetStillSkinsTriangularFloor()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, default, new(320, 320, 192));
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new(160, 160, 96)));
        var patch = new VmapPatch { Id = 84, Material = "textures/test/stone", Width = 3, Height = 3 };
        for (int y = 0; y < 3; y++)
        for (int x = 0; x < 3; x++)
        {
            patch.Controls.Add(new(x == 0 ? 144 : 80, x == 2 && y == 2 ? 80 : 144, 16));
            patch.ControlUvs.Add(new(x*.5f, y*.5f));
        }
        doc.Patches.Add(patch);
        var map = MapInterpreter.Interpret(doc);
        var run = Assert.Single(map.Surfaces, r => r.IsPatch);
        Assert.Equal(SurfaceClass.Floor, run.Class);
        // Integrate 4 * 64² * (1-u) * u² * v over the unit square.
        Assert.Equal(4096f / 6, run.Area, 2);
        doc.Decor.Recipe.KeepCustomTextures = false;
        var solution = DecorSolver.Solve(doc, map, MakeSampleTheme());
        var surface = Assert.Single(solution.Surfaces, s => s.TargetKey == "patch:84");
        Assert.Equal(SurfaceRole.Floor, surface.SurfaceRole);
        var skin = Assert.Single(DecorSkinBatcher.Build(doc, [surface])).Skin;
        Assert.All(skin.VerticesQuake, v => Assert.Equal(16.25f, v.Z, 3));
    }

    private static VmapDocument? ImportReviewMap(string name)
    {
        string pack = Path.Combine(TestPaths.Data, "maps", name + ".pk3");
        if (!File.Exists(pack)) return null;
        using var archive = System.IO.Compression.ZipFile.OpenRead(pack);
        using var stream = archive.GetEntry($"maps/{name}.bsp")!.Open();
        using var data = new MemoryStream();
        stream.CopyTo(data);
        return BspToVmap.Import(BspReader.Read(data.ToArray()), name);
    }

    [Fact]
    public void FuseDoesNotHangVinesFromStairRisers()
    {
        if (ImportReviewMap("fuse") is not { } doc) return;
        var catalog = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]);
        var jungle = catalog.Packs.Single(t => t.Id == "jungle_ruin");
        DecorReviewSettings.Configure(doc, jungle);
        var map = MapInterpreter.Interpret(doc);
        var flight = Assert.Single(map.Features, f => f.Kind == InterpretedFeatureKind.Stairs && f.Id == 180);
        var solved = DecorSolver.Solve(doc, map, jungle);
        Assert.Contains(solved.Pieces, p => p.ProfileOrModuleId == "hanging_vines");
        // On the spawn ramp the pile belongs on the flat landing, beside the
        // short curb, without spreading onto the inclined running surface.
        var toe = Assert.Single(solved.Pieces, p => p.PieceId.Contains(":2597:toe:0:forest_litter:0"));
        Assert.Equal(-128f, toe.BoundsMin.Z, 2);
        Assert.True(toe.BoundsMin.Y > -128 && toe.BoundsMax.X <= -1648);
        foreach (var vine in solved.Pieces.Where(p => p.ProfileOrModuleId == "hanging_vines"))
            Assert.True(vine.Mesh.ValidateGeometry(out var error), $"{vine.PieceId} {error}");
        Assert.DoesNotContain(solved.Pieces, p => p.ProfileOrModuleId == "hanging_vines" &&
            p.BoundsMin.X < flight.BoundsMax.X && p.BoundsMax.X > flight.BoundsMin.X &&
            p.BoundsMin.Y < flight.BoundsMax.Y && p.BoundsMax.Y > flight.BoundsMin.Y &&
            p.BoundsMin.Z < flight.BoundsMax.Z && p.BoundsMax.Z > flight.BoundsMin.Z);
    }

    [Fact]
    public void StormkeepHealthPickupRejectsEntireRound()
    {
        if (ImportReviewMap("stormkeep") is not { } doc) return;
        var catalog = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]);
        var dojo = catalog.Packs.Single(t => t.Id == "dojo");
        DecorReviewSettings.Configure(doc, dojo);
        var solved = DecorSolver.Solve(doc, MapInterpreter.Interpret(doc), dojo);
        Assert.True(solved.Fairness.Passed);
        Assert.DoesNotContain(solved.Pieces, p => p.PieceId == "room:12:panel:2233:face:lattice:7");
        foreach (int id in new[] { 134, 277 })
        {
            string key = $":patch:{id}:head:";
            Assert.Contains(solved.Fairness.Findings, f => f.PieceId.Contains(key) &&
                f.Rule == DecorFairnessRuleKind.GameplayEntityClearance);
            Assert.DoesNotContain(solved.Pieces, p => p.PieceId.Contains(key));
        }
        Assert.Contains(solved.Pieces, p => p.PieceId.Contains(":patch:"));
    }

    [Fact]
    public void AfterSlimeFoldedLeavesKeepOutwardNormalsAfterCompression()
    {
        if (ImportReviewMap("afterslime") is not { } doc) return;
        var catalog = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]);
        var theme = catalog.Packs.Single(t => t.Id == "canopy_lab");
        DecorReviewSettings.Configure(doc, theme);
        var solved = DecorSolver.Solve(doc, MapInterpreter.Interpret(doc), theme);
        var vines = solved.Pieces.Where(p => p.ProfileOrModuleId == "hanging_vines").ToArray();
        Assert.NotEmpty(vines);
        foreach (var vine in vines)
            Assert.True(vine.Mesh.ValidateGeometry(out var error), $"{vine.PieceId} {error}");
    }

    [Fact]
    public void FinalRageConcaveReturnsReceiveAmbientLight()
    {
        if (ImportReviewMap("finalrage") is not { } doc) return;
        var catalog = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]);
        var dojo = catalog.Packs.Single(t => t.Id == "dojo");
        DecorReviewSettings.Configure(doc, dojo);
        doc.Worldspawn()!.Fields[Formats.Lighting.MapLighting.Key] = "enhanced 24 8 6 2";
        var solved = DecorSolver.Solve(doc, MapInterpreter.Interpret(doc), dojo);
        foreach (int patch in new[] { 27, 90 })
        {
            var skin = Assert.Single(solved.Surfaces, s => s.TargetKey == $"patch:{patch}");
            var light = Assert.IsType<byte[]>(skin.LightingRgba);
            Assert.True(light.Where((_,i) => i%4 == 3).Average(v => (double)v) > 96);
        }
    }

    [Fact]
    public void FinalRageRoundMeetsBothCornicesAndDojoClearsCanopy()
    {
        if (ImportReviewMap("finalrage") is not { } doc) return;
        var map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, map);
        var catalog = DecorThemeCatalog.LoadFromDirectories([Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes")]);
        var canopy = catalog.Packs.Single(t => t.Id == "canopy_lab");
        var dojo = catalog.Packs.Single(t => t.Id == "dojo");
        DecorReviewSettings.Configure(doc, canopy);
        var green = DecorSolver.Solve(doc, map, canopy, fields: fields);
        Assert.Contains(green.Pieces, p => p.LayerKind == DecorKitRuleKind.FoliageCluster);
        var beds = green.Pieces.Where(p => p.PieceId.Contains(":growth:")).ToArray();
        Assert.True(beds.Select(p => p.AnchorPos.Z).Distinct().Count() > 2);
        foreach (var bed in beds)
        {
            Assert.True(bed.IsSoft && bed.Mesh.ValidateGeometry(out _));
            Assert.InRange(bed.BoundsMax.Z - bed.AnchorPos.Z, 0, 36);
            Assert.InRange(bed.BoundsMin.Z - bed.AnchorPos.Z, -.05f, .05f);
        }
        Assert.Contains(green.Pieces, p => p.PieceId.Contains(":patch:97:head:"));
        // Fairness used to lift a rooted vine on the front gallery over 80 units
        // off the ledge. Every crown must stay on its original wall header.
        var vines = green.Pieces.Where(p => p.ProfileOrModuleId == "hanging_vines").ToList();
        Assert.NotEmpty(vines);
        // Sky brushes close the level at the parapet itself. Only the
        // unwalkable skyline may carry a full-height flowering thicket.
        Assert.Contains(vines, v => v.AnchorPos.Z > 779 && v.BoundsMax.Z > 840 &&
            v.Mesh.Colors.Any(c => c.X > .7f && c.Y < .12f));
        Assert.All(vines.Where(v => v.AnchorPos.Z < 340), v =>
            Assert.True(v.BoundsMax.Z <= v.AnchorPos.Z + 36));
        foreach (var vine in vines)
        {
            Assert.True(DecorPieceAnchorId.TryParse(vine.PieceId, out var key));
            var wall = map.Surfaces.Single(w => w.Id == key.AnchorIndex);
            Assert.Equal(wall.HeadStart.Z - 4, vine.AnchorPos.Z, 2);
        }
        Assert.All(green.Pieces.Where(p => p.TargetClass == DecorTargetClass.FloorMargin), p =>
        {
            Assert.True(DecorPieceAnchorId.TryParse(p.PieceId, out var anchor));
            Assert.True(map.Surfaces.Single(r => r.Id == anchor.AnchorIndex).Height >= 40);
        });
        DecorReviewSettings.Configure(doc, dojo);
        var solved = DecorSolver.SolveRoom(doc, map, 1, dojo, green, fields);
        Assert.True(solved.Fairness.Passed);
        Assert.Contains(solved.Pieces, p => p.ProfileOrModuleId == "autumn_drift" &&
            p.PieceId.Contains(":drift:") && p.BoundsMax.Z - p.AnchorPos.Z is > 0 and < 7);
        Assert.DoesNotContain(solved.Pieces, p => p.LayerKind == DecorKitRuleKind.FoliageCluster);
        Assert.Equal(DecorSolver.Solve(doc, map, dojo, fields: fields).SolutionFingerprint, solved.SolutionFingerprint);
        var infill = Assert.Single(solved.Surfaces, s => s.TargetKey == "patch:84");
        Assert.Equal(SurfaceRole.Floor, infill.SurfaceRole);
        Assert.True(infill.MaskProjection.IsValid);
        Assert.Contains(solved.Surfaces, s => s.BrushId != 0 && s.SurfaceRole == SurfaceRole.Floor &&
            s.MaskProjection.Equals(infill.MaskProjection) && ReferenceEquals(infill.BlendMaskRgba, s.BlendMaskRgba));
        // Outer return, inner return and a lower balcony merging into a taller wall.
        foreach (var (patch, from, to) in new[]
        {
            (97, "164:head", "218:head"), (90, "218:head", "217:ledge"), (132, "171:head", "173:ledge")
        })
        {
            var chain = solved.Pieces.Where(p => p.PieceId.Contains($":patch:{patch}:head:"))
                .OrderBy(p => p.PieceId, StringComparer.Ordinal).ToList();
            Assert.Equal(VmapGeometryBuilder.DefaultPatchSubdivisions, chain.Count);
            chain.Insert(0, Assert.Single(solved.Pieces, p => p.PieceId.Contains($":wallrun:{from}:")));
            chain.Add(Assert.Single(solved.Pieces, p => p.PieceId.Contains($":wallrun:{to}:")));
            for (int i = 1; i < chain.Count; i++)
            {
                var left = chain[i-1];
                var right = chain[i];
                Assert.True(right.Mesh.ValidateGeometry(out var error), error);
                Assert.Equal(left.BoundsMin.Z, right.BoundsMin.Z, 3);
                Assert.Equal(left.BoundsMax.Z, right.BoundsMax.Z, 3);
                Assert.Equal(left.Mesh.MaterialName, right.Mesh.MaterialName);
                var shared = left.Mesh.Vertices.Distinct().Count(v =>
                    right.Mesh.Vertices.Any(w => Vector3.DistanceSquared(v, w) < .00001f));
                Assert.True(shared >= 8, $"Only {shared} points joined at {right.PieceId}");
            }
        }
        var landing = Assert.Single(solved.Pieces, p => p.PieceId.Contains(":wallrun:217:ledge:"));
        var ramp = Assert.Single(solved.Pieces, p => p.PieceId.Contains(":wallrun:217:ramp:"));
        Assert.Equal(320, ramp.BoundsMax.Z, 2);
        Assert.True(landing.Mesh.Vertices.Distinct().Count(v =>
            ramp.Mesh.Vertices.Any(w => Vector3.DistanceSquared(v, w) < .00001f)) >= 8);
        foreach (var result in new[] { green, solved })
        {
            var panels = result.Pieces.Where(p => p.TargetClass == DecorTargetClass.Panel &&
                !p.AnchorKey.Contains(":return:")).ToArray();
            Assert.NotEmpty(panels);
            Assert.All(panels, p => Assert.True(Math.Abs(p.AnchorNormal.Z) < .01f));
            Assert.True(panels.Length < 100);
        }
    }

    [Fact]
    public void CurvesUseRealTessellationAndMoversKeepTheirOwnPatches()
    {
        var verts = Enumerable.Range(0, 9).Select(i => new BspVertex
        {
            Position = new(64 + i % 3 * 64, 64 + i / 3 * 64, i % 3 == 1 ? 56 : 16),
            TexCoord = new(i % 3 * 0.5f, i / 3 * 0.5f), Normal = Vector3.UnitZ,
        }).ToArray();
        var face = new BspFace { Type = BspFaceType.Patch, VertexCount = 9, PatchWidth = 3, PatchHeight = 3 };
        var bsp = new BspData
        {
            Models = [new(default, default, 0, 1, 0, 0), new(default, default, 1, 1, 0, 0)],
            Vertices = verts, Faces = [face, face], Textures = [new("textures/exx/base_wall01", 0, 1)],
            Entities = [new Dictionary<string, string> { ["classname"] = "worldspawn" },
                new Dictionary<string, string> { ["classname"] = "func_door", ["model"] = "*1" }],
        };
        var inventory = DecorMapInventory.Read(bsp);
        Assert.All(inventory.Faces, f => Assert.Equal("Curve", f.Role));
        Assert.NotEqual(inventory.Faces[0].Component, inventory.Faces[1].Component);
        var doc = BspToVmap.Import(bsp, "test");
        Assert.Equal(2, Assert.Single(doc.Entities.Single(e => e.ClassName == "func_door").PatchIds));
        AddRoomShell(doc, default, new(320, 320, 192));
        doc.Entities.Add(MakePointEntity(3, "info_player_deathmatch", new(160, 160, 96)));
        var map = MapInterpreter.Interpret(doc);
        var run = Assert.Single(map.Surfaces, r => r.IsPatch);
        Assert.Equal((0, 1), Assert.Single(run.SourceFaces));
        doc.Decor.Recipe.KeepCustomTextures = false;
        var solved = DecorSolver.Solve(doc, map, MakeSampleTheme());
        var cached = DecorCacheCodec.Decode(DecorCacheCodec.Encode(solved));
        var curve = Assert.Single(cached.Surfaces, s => s.SurfaceRunId == run.Id);
        Assert.Equal(curve.MaskRes * curve.MaskRes * 4, curve.LightingRgba!.Length);
        Assert.Equal(solved.Surfaces.Single(s => s.SurfaceRunId == run.Id).LightingRgba, curve.LightingRgba);
        var skin = Assert.Single(DecorSkinBatcher.Build(doc, [curve])).Skin;
        Assert.True(skin.VerticesQuake.Count > 9);
        Assert.Contains(skin.VerticesQuake, p => p.Z > 30 && p.Z < 40);
        Assert.All(skin.Uv2, uv => Assert.True(uv.X > 0 && uv.X < 1 && uv.Y > 0 && uv.Y < 1));
    }

    [Fact]
    public void BatchedPipeAxesAndFlatWallRemainDistinctWithinOneDraw()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(1, default, new(128,128,128)));
        DecorSolvedSurface Face(int index, byte axis) => new()
        {
            RoomId = 1, SurfaceRunId = index+1, SourceFaces = [(1,index)], SurfaceRole = SurfaceRole.WallMain,
            Finish = new DecorFinish("conduit","",Vector3.One,100,1,DecorMaterialSet.Alloy) with {PipeAxis=axis},
            OriginalMaterial="textures/walls/paint", ResolvedMaterial = new() { BaseTexture = "stone" }
        };
        var skin = Assert.Single(DecorSkinBatcher.Build(doc,[Face(0,0),Face(1,1),Face(2,3)])).Skin;
        Assert.Equal(skin.VerticesQuake.Count,skin.SurfaceAttributes.Count);
        var tags = skin.SurfaceAttributes.Distinct().ToArray();
        Assert.Equal(3,tags.Length);
        Assert.Contains(Vector4.Zero,tags);
        Assert.Contains(new Vector4(.125f,.25f,0,0),tags);
        Assert.Contains(new Vector4(.125f,.75f,0,0),tags);
        foreach (var tri in skin.Indices.Chunk(3))
        {
            var a = skin.SurfaceAttributes[tri[0]];
            Assert.Equal(a,skin.SurfaceAttributes[tri[1]]);
            Assert.Equal(a,skin.SurfaceAttributes[tri[2]]);
        }
    }

    [Fact]
    public void AtlasDuplicatesTheOuterTexelsAndKeepsMasksAndLightAligned()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(1, default, new(64, 64, 64)));
        DecorSolvedSurface Face(int index, byte channel) => new()
        {
            RoomId = 1, SurfaceRunId = index + 1, SourceFaces = [(1, index)], MaskRes = 2,
            ResolvedMaterial = new() { BaseTexture = "stone" },
            BlendMaskRgba = Enumerable.Repeat(channel, 16).ToArray(),
            LightingRgba = Enumerable.Repeat((byte)(channel + 1), 16).ToArray(),
        };
        var batch = Assert.Single(DecorSkinBatcher.Build(doc, [Face(0, 12), Face(1, 213)]));
        Assert.Equal(8, batch.Size);
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 8; x++)
        {
            int i = (y * batch.Size + x) * 4;
            Assert.Equal(x < 4 ? 12 : 213, batch.Atlas![i]);
            Assert.Equal(batch.Atlas[i] + 1, batch.LightingRgba![i]);
        }
    }

    [Theory]
    [InlineData(128, false, InterpretedFeatureKind.Doorway)]
    [InlineData(192, false, InterpretedFeatureKind.Passage)]
    [InlineData(128, true, InterpretedFeatureKind.BlockedOpening)]
    public void OpeningsRequireAHeaderAndFullStandingClearance(int top, bool clip, InterpretedFeatureKind kind)
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, Vector3.Zero, new(1056,512,192));
        AddWallWithOpeningX(doc,512,544,0,512,0,192,192,320,0,top);
        if (clip)
        {
            // Past the wall. The centre ray, both jambs and the floor remain clear.
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new(556,267,51), new(564,272,90),
                "textures/common/playerclip", contentFlags: 0x10000));
        }
        doc.Entities.Add(MakePointEntity(1,"info_player_deathmatch",new(256,256,32)));
        var map = MapInterpreter.Interpret(doc);
        var f = Assert.Single(map.Features, f => f.Kind == kind);
        Assert.InRange(f.Center.Y,252,260);
        var views = DecorReviewViews.Select(new DecorFieldSampler(doc,map));
        Assert.Equal(kind == InterpretedFeatureKind.Doorway, views.Any(v => v.Kind == "door"));
        Assert.Equal(kind == InterpretedFeatureKind.Passage, views.Any(v => v.Kind == "passage"));
        if (kind != InterpretedFeatureKind.Doorway) Assert.Empty(map.FeaturesOfKind(InterpretedFeatureKind.Doorway));
    }

    [Fact]
    public void ThreeLintelSlabsMakeOneContinuousOpening()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc,Vector3.Zero,new(1056,1024,256));
        AddWallWithOpeningX(doc,480,544,320,704,0,192,416,608,0,192);
        foreach (var (a,b) in new[] { (480,496), (496,528), (528,544) })
            doc.Brushes.Add(MakeBox(doc.NextBrushId(),new(a,416,128),new(b,608,192)));
        doc.Entities.Add(MakePointEntity(1,"info_player_deathmatch",new(256,512,32)));
        var map = MapInterpreter.Interpret(doc);
        var door = Assert.Single(map.FeaturesOfKind(InterpretedFeatureKind.Doorway));
        Assert.Equal(64,door.Depth,2);
        Assert.Equal(512,door.Center.X,2);
        Assert.Equal(192,door.Width,2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DoorRouteIncludesSolidPatchSlabsButIgnoresNonSolidOnes(bool solid)
    {
        var doc = new VmapDocument();
        AddRoomShell(doc,Vector3.Zero,new(1056,512,192));
        AddWallWithOpeningX(doc,512,544,0,512,0,192,192,320,0,128);
        doc.Entities.Add(MakePointEntity(1,"info_player_deathmatch",new(256,256,32)));
        var panel = new VmapPatch
        {
            Id = 1, Width = 3, Height = 3, Material = "textures/test/curved",
            SurfaceFlags = solid ? 0 : 0x4000,
        };
        for (int v = 0; v < 3; v++)
        for (int u = 0; u < 3; u++)
        {
            panel.Controls.Add(new(568+(u==1 ? 3 : 0),210+u*46,v*47));
            panel.ControlUvs.Add(new(u,v));
        }
        doc.Patches.Add(panel);
        var map = MapInterpreter.Interpret(doc);
        Assert.Equal(!solid,map.Features.Any(f => f.Kind == InterpretedFeatureKind.Doorway));
    }

    [Theory]
    [InlineData("heat_sink")]
    [InlineData("conduit")]
    [InlineData("lattice")]
    [InlineData("carapace")]
    [InlineData("sunburst")]
    [InlineData("lancet")]
    public void ArcadesUseSharedStationsAcrossBrushSeamsButStopAtGaps(string profile)
    {
        var doc = new VmapDocument();
        AddRoomShell(doc,Vector3.Zero,new(512,512,192));
        doc.Entities.Add(MakePointEntity(1,"info_player_deathmatch",new(256,256,32)));
        var layout = MapInterpreter.Interpret(doc);
        var room = layout.Rooms.First();
        var rule = new DecorKitRule
        {
            Kind = DecorKitRuleKind.Module, TargetClass = DecorTargetClass.Panel, ProfileOrModuleId = profile,
            RuleId = "test", Width = 128, Height = 160, ReliefDepth = 7, DensityWeight = 2,
            ScaleDial = DecorDialKind.Detail, MaterialRole = SurfaceRole.WallMain,
        };
        var pack = new DecorThemePack { Id = "dojo", KitRules = [rule] };
        var recipe = doc.Decor.Recipe;
        recipe.KeepCustomTextures = false;
        recipe.Detail = 1;
        InterpretedSurfaceRun Wall(int id, float a, float b) => new()
        {
            Id = id, RoomId = room.Id, Class = SurfaceClass.Wall, Normal = Vector3.UnitY, Area = 192*(b-a),
            BoundsMin = new(a,0,0), BoundsMax = new(b,0,192), SpanLength = b-a, Height = 192,
            Polygons = [[new(a,0,0),new(b,0,0),new(b,0,192),new(a,0,192)]],
        };
        var map = new InterpretedMap
        {
            Rooms = layout.Rooms, Voxels = layout.Voxels,
            Surfaces = [Wall(1,8,136), Wall(2,136,264), Wall(3,344,472)]
        };
        var result = DecorSolver.Solve(doc,map,pack);
        var arcade = Assert.Single(result.Pieces, p => p.AnchorKey.Contains("arcade"));
        Assert.Equal(2,result.Pieces.Count);
        Assert.True(arcade.Mesh.ValidateGeometry(out string? error),error);
        Assert.True(arcade.BoundsMin.X < 24 && arcade.BoundsMax.X > 240);
        Assert.All(result.Pieces, p => Assert.All(p.Mesh.Vertices,v =>
        {
            Assert.InRange(v.Y,-.01f,7.01f);
            Assert.InRange(v.Z,14.99f,174.01f);
            Assert.True(v.X < 264 || v.X > 344);
        }));
        var cached = DecorCacheCodec.Decode(DecorCacheCodec.Encode(result));
        Assert.Equal(result.SolutionFingerprint,cached.SolutionFingerprint);
        Assert.All(cached.Surfaces,s => Assert.Equal(DecorMaterialSet.Cedar,s.Finish.Material));
        string mesh = arcade.Mesh.ComputeGeometryHash();
        Assert.Equal(mesh,DecorSolver.Solve(doc,map,pack).Pieces.Single(p => p.AnchorKey == arcade.AnchorKey).Mesh.ComputeGeometryHash());
        recipe.PieceOverrides.Add(new DecorPieceOverride { PieceId = arcade.PieceId, Pinned = true });
        var pinned = Assert.Single(DecorSolver.Solve(doc,map,pack).Pieces, p => p.AnchorKey == arcade.AnchorKey);
        Assert.True(pinned.IsPinned);
        Assert.Equal(mesh, pinned.Mesh.ComputeGeometryHash());
        recipe.PieceOverrides.Clear();
        recipe.Seed += 23;
        Assert.NotEqual(mesh,DecorSolver.Solve(doc,map,pack).Pieces.Single(p => p.AnchorKey == arcade.AnchorKey).Mesh.ComputeGeometryHash());
        recipe.PaintedMasks.Add(new() { Channel = "clear", Center = new(136,0,94), Radius = 40, Strength = 1 });
        Assert.DoesNotContain(DecorSolver.Solve(doc,map,pack).Pieces,p => p.AnchorKey.Contains("arcade"));
    }

    [Theory]
    [InlineData("bio_tendril")]
    [InlineData("skirting_bevel")]
    [InlineData("cornice_stepped")]
    public void MiteredTrimSharesAllProfileVerticesAndTexturePhase(string profile)
    {
        var first = DecorKitGeometry.GenerateSweep(profile, [new(-125,0,0),Vector3.Zero],Vector3.UnitY,6,16,
            endJoin: -Vector3.UnitX,capEnds:false);
        var second = DecorKitGeometry.GenerateSweep(profile,[Vector3.Zero,new(0,87,0)],-Vector3.UnitX,6,16,
            startJoin:Vector3.UnitY,textureOffset:125,capEnds:false);
        static (Vector3,Vector2)[] AtJoint(DecorMeshData m) => m.Vertices.Zip(m.Uvs)
            .Where(p => p.First.Length() < 26).Distinct().OrderBy(p => p.Second.Y).ToArray();
        Assert.NotEmpty(AtJoint(first));
        Assert.Equal(AtJoint(first),AtJoint(second));
        Assert.True(first.ValidateGeometry(out string? error),error);
        Assert.True(second.ValidateGeometry(out error),error);
    }

    [Fact]
    public void OutsideCornerReturnFitsBothWallsAndStopsAtTheTrim()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc,Vector3.Zero,new(512,512,192));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),new(128,128,0),new(320,320,192)));
        doc.Entities.Add(MakePointEntity(1,"info_player_deathmatch",new(64,64,32)));
        doc.Decor.Recipe.KeepCustomTextures = false;
        doc.Decor.Recipe.Detail = 1;
        var layout = MapInterpreter.Interpret(doc);
        var map = new InterpretedMap
        {
            Rooms = layout.Rooms, Voxels = layout.Voxels,
            Surfaces = new[] {Vector3.UnitX,Vector3.UnitY}.Select((n,i) =>
            {
                Vector3 p = new(320,320,0), q = p - new Vector3(n.Y,n.X,0)*192;
                Vector3 u = Vector3.UnitZ*192;
                return new InterpretedSurfaceRun
                {
                    Id = i+1, RoomId = layout.Rooms.First().Id, Class = SurfaceClass.Wall, Normal = n,
                    BoundsMin = q, BoundsMax = p+u, Height = 192, SpanLength = 192, Area = 192*192,
                    FootStart = i==0 ? q : p, FootEnd = i==0 ? p : q,
                    HeadStart = (i==0 ? q : p)+u, HeadEnd = (i==0 ? p : q)+u,
                    Polygons = [[p,q,q+u,p+u]],
                };
            }).ToArray()
        };
        DecorKitRule Rule(DecorTargetClass target,string profile,float height) => new()
        {
            Kind = target == DecorTargetClass.Panel ? DecorKitRuleKind.Module : DecorKitRuleKind.Sweep,
            RuleId = profile, TargetClass = target, ProfileOrModuleId = profile,
            Height = height, Width = 128, ReliefDepth = 6, DensityWeight = 2, ScaleDial = DecorDialKind.Detail,
            MaterialRole = SurfaceRole.Trim,
        };
        var theme = new DecorThemePack { Id = "dojo", KitRules =
        [
            Rule(DecorTargetClass.WallFoot,"skirting_bevel",14),
            Rule(DecorTargetClass.WallHead,"cornice_stepped",18),
            Rule(DecorTargetClass.Panel,"lattice",156),
        ]};
        var solved = DecorSolver.Solve(doc,map,theme);
        var post = Assert.Single(solved.Pieces,p => p.AnchorKey.Contains(":return:"));
        Assert.True(post.Mesh.ValidateGeometry(out var error),error);
        Assert.Equal(14,post.BoundsMin.Z,3);
        Assert.Equal(174,post.BoundsMax.Z,3);
        Assert.Contains(post.Mesh.Vertices,p => p.X > 321 && p.Y > 321);
        Assert.All(post.Mesh.Vertices,p => Assert.True(p.X >= 320 || p.Y >= 320));
    }

    [Fact]
    public void MaterialNormalsFollowWrappedHeightAndRoughnessVaries()
    {
        var seen = new HashSet<string>();
        foreach (var set in Enum.GetValues<DecorMaterialSet>().Where(s => s != DecorMaterialSet.None))
        {
            var maps = DecorMaterials.Generate(set);
            int n = maps.Size;
            var packed = maps.NormalHeightRough;
            Assert.Equal(n*n*4,maps.ColorMetal.Length);
            Assert.Equal(n*n*4,packed.Length);
            Assert.True(seen.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(packed))));
            int Height(int x,int y) => packed[4*((y+n)%n*n+(x+n)%n)+2];
            int min = 255, max = 0;
            for (int y = 0; y < n; y+=7)
            for (int x = 0; x < n; x+=7)
            {
                int p = 4*(y*n+x);
                var normal = Vector3.Normalize(new Vector3(Height(x-1,y)-Height(x+1,y),
                    Height(x,y-1)-Height(x,y+1),.38f*255));
                Assert.InRange(Math.Abs(packed[p] - (normal.X+1)*127.5f),0,2.5f);
                Assert.InRange(Math.Abs(packed[p+1] - (normal.Y+1)*127.5f),0,2.5f);
                min = Math.Min(min,packed[p+3]);
                max = Math.Max(max,packed[p+3]);
            }
            Assert.True(max-min > 24);
        }
        Assert.Equal(8,seen.Count);
        Assert.Equal(DecorMaterialSet.None,DecorMaterials.Select("third_party",SurfaceRole.Floor));
    }

    [Fact]
    public void WallSweepsStopAtAnOpeningAndFollowSlopingCuts()
    {
        var wall = new InterpretedSurfaceRun
        {
            Normal = Vector3.UnitY, FootEnd = new(300, 0, 0), SpanLength = 300,
            Polygons = [
                [new(0, 0, 0), new(100, 0, 0), new(0, 0, 100)],
                [new(180, 0, 0), new(300, 0, 0), new(300, 0, 100), new(180, 0, 100)],
            ],
        };
        var strips = DecorWallLayout.Strips(wall, 20, 10);
        Assert.Equal(2, strips.Count);
        Assert.Equal(70, strips[0].B.X, 3);
        Assert.Equal(180, strips[1].A.X, 3);
        Assert.Empty(DecorWallLayout.Strips(wall, 99, 10));
        var x = Vector3.UnitX;
        var y = Vector3.UnitY;
        Assert.Equal(x + y, DecorWallLayout.Miter(x, y, 4, 100));
        Assert.Equal(x + y, DecorWallLayout.Miter(y, x, 4, 100));
        Assert.Equal(x, DecorWallLayout.Miter(x, -x, 4, 100));
        Assert.Equal(x, DecorWallLayout.Miter(x, y, 4, 6));
    }

    [Fact]
    public void ComponentsJoinSplitVerticesAlongEdgesOnlyAndRespectSpecialMaterials()
    {
        var v = new BspVertex { Normal = Vector3.UnitZ };
        var tri = new BspFace { Type = BspFaceType.Flat, VertexCount = 3, IndexCount = 3 };
        var bsp = new BspData
        {
            Models = [new(default, default, 0, 4, 0, 1)],
            Textures = [new("stone", 0, 1), new("liquid", 0, Q3ContentsWater)],
            BrushSides = [], Brushes = [new(0, 0, 1)], Triangles = [0, 1, 2],
            Vertices = new Vector3[] { new(0,0,0), new(1,0,0), new(0,1,0),
                new(1.001f,0,0), new(1,1,0), new(0,1,0), new(1,1,0), new(2,1,0), new(1,2,0) }
                .Select(p => v with { Position = p }).ToArray(),
            Faces = [tri, tri with { FirstVertex = 3 }, tri with { FirstVertex = 6 }, tri with { TextureIndex = 1 }],
        };
        var inv = DecorMapInventory.Read(bsp);
        Assert.Equal("Floor", inv.Faces[0].Role);
        Assert.Equal(inv.Faces[0].Component, inv.Faces[1].Component);
        Assert.NotEqual(inv.Faces[1].Component, inv.Faces[2].Component);
        Assert.Equal("Water", inv.Faces[3].Role);
        Assert.Equal("Water", inv.Brushes[0].Role);
    }

    [Fact]
    public void TranslucentGratesAndLightStripsDoNotReceiveWindowFrames()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, default, new(512, 512, 256));
        var grate = MakeBox(11, new(96, 128, 0), new(104, 256, 160),
            "textures/exx/floor-grate01", Q3ContentsSolid | Q3ContentsTranslucent);
        var light = MakeBox(12, new(180, 128, 0), new(188, 256, 160),
            "textures/map_glowplant/biolumi2_blue", Q3ContentsSolid | Q3ContentsTranslucent);
        var glass = MakeBox(13, new(352, 128, 0), new(360, 256, 160),
            "textures/trak5x/misc-glass", Q3ContentsSolid | Q3ContentsTranslucent);
        doc.Brushes.AddRange([grate, light, glass]);
        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new(256, 256, 64)));
        var windows = MapInterpreter.Interpret(doc).FeaturesOfKind(InterpretedFeatureKind.Window);
        Assert.Contains(windows, f => f.SourceBrushIds.Contains(glass.Id));
        Assert.DoesNotContain(windows, f => f.SourceBrushIds.Contains(grate.Id) || f.SourceBrushIds.Contains(light.Id));
    }
}
