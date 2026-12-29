using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

/// <summary>
/// Unit tests for Phase 4 D17 (Theme Lighting, Sky, Fog &amp; Live Godot Decoration Renderer),
/// P6 <c>"decor"</c> build-cache integration, Hold-C / V split-wipe / D14 "What is solid"
/// compare state transitions, piece ray-picking, and surface weathering skin generation.
/// </summary>
public sealed class DecorRendererModelTests
{
    private const int Q3ContentsSolid = 0x00000001;

    private static string ShippedThemesDir
    {
        get
        {
            Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
            return Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes");
        }
    }

    // =============================================================================================
    //  Helpers — Synthetic Maps, Meshes, Pieces, Lights
    // =============================================================================================

    private static VmapBrush MakeBox(int id, Vector3 min, Vector3 max, string material = "textures/exx/base_wall01")
    {
        var b = new VmapBrush { Id = id, ContentFlags = Q3ContentsSolid };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = Q3ContentsSolid,
        });

        Face(new Vector3(1, 0, 0), max.X);
        Face(new Vector3(-1, 0, 0), -min.X);
        Face(new Vector3(0, 1, 0), max.Y);
        Face(new Vector3(0, -1, 0), -min.Y);
        Face(new Vector3(0, 0, 1), max.Z);
        Face(new Vector3(0, 0, -1), -min.Z);
        b.IsToolBrush = b.ClassifyToolBrush();
        return b;
    }

    private static VmapDocument BuildSimpleRoomDoc()
    {
        var doc = new VmapDocument();
        doc.Manifest.Name = "d17_test_room";
        doc.Entities.Add(new VmapEntity
        {
            Id = 0,
            ClassName = "worldspawn",
            Fields = { ["classname"] = "worldspawn" },
        });

        // Hollow 512x512x256 stone room centered around (256, 256, 128)
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-32, -32, -32), new Vector3(544, 544, 0)));   // floor
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-32, -32, 256), new Vector3(544, 544, 288))); // ceiling
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-32, -32, 0), new Vector3(0, 544, 256)));     // west wall
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(512, -32, 0), new Vector3(544, 544, 256)));   // east wall
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(0, -32, 0), new Vector3(512, 0, 256)));       // south wall
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(0, 512, 0), new Vector3(512, 544, 256)));     // north wall
        // Central pillar so modules & sconces generate reliably
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(224, 224, 0), new Vector3(288, 288, 256)));

        var spawn = new VmapEntity { Id = doc.NextEntityId(), ClassName = "info_player_deathmatch" };
        spawn.Fields["classname"] = "info_player_deathmatch";
        spawn.SetOrigin(new Vector3(96, 96, 32));
        doc.Entities.Add(spawn);
        return doc;
    }

    /// <summary>Build a valid outward-wound clockwise Quake-space quad mesh facing +Z.</summary>
    private static DecorMeshData MakeQuadMesh(
        Vector3 origin,
        float size,
        string materialName,
        DecorColorGrade? grade = null,
        bool isSoft = false,
        bool isGlass = false)
    {
        var m = new DecorMeshData
        {
            MaterialName = materialName,
            ColorGrade = grade ?? DecorColorGrade.Identity,
            IsSoft = isSoft,
            IsGlass = isGlass,
        };

        // Four vertices in XY plane at origin.Z, facing +Z.
        // Clockwise when viewed from +Z: p0=(0,0), p1=(0,s), p2=(s,s), p3=(s,0)
        // Cross(p2 - p0, p1 - p0) = Cross((s,s,0), (0,s,0)) = (0,0,s^2) -> +Z!
        m.Vertices.Add(origin);
        m.Vertices.Add(origin + new Vector3(0f, size, 0f));
        m.Vertices.Add(origin + new Vector3(size, size, 0f));
        m.Vertices.Add(origin + new Vector3(size, 0f, 0f));

        for (int i = 0; i < 4; i++)
        {
            m.Normals.Add(Vector3.UnitZ);
            m.Colors.Add(Vector4.One);
        }
        m.Uvs.Add(new Vector2(0, 0));
        m.Uvs.Add(new Vector2(0, 1));
        m.Uvs.Add(new Vector2(1, 1));
        m.Uvs.Add(new Vector2(1, 0));

        m.Indices.AddRange([0, 1, 2, 0, 2, 3]);
        m.RecalculateBounds();
        Assert.True(m.ValidateGeometry(out string? err), err);
        return m;
    }

    private static DecorSolvedPiece MakePiece(
        string id,
        int roomId,
        Vector3 origin,
        string material = "textures/stone/wall01",
        DecorColorGrade? grade = null,
        bool isSoft = false,
        bool isGlass = false,
        float size = 32f)
    {
        DecorMeshData mesh = MakeQuadMesh(origin, size, material, grade, isSoft, isGlass);
        return new DecorSolvedPiece
        {
            PieceId = id,
            AnchorKey = id,
            RoomId = roomId,
            RuleId = "test_rule",
            LayerKind = DecorKitRuleKind.Sweep,
            TargetClass = DecorTargetClass.WallFoot,
            ProfileOrModuleId = "skirting_bevel",
            MaterialRole = SurfaceRole.Trim,
            Mesh = mesh,
            AnchorPos = origin,
            AnchorNormal = Vector3.UnitZ,
            BoundsMin = mesh.BoundsMin,
            BoundsMax = mesh.BoundsMax,
            IsSoft = isSoft,
            IsGlass = isGlass,
        };
    }

    // =============================================================================================
    //  1. DecorMeshBatcher — Draw-Call Reduction & Quake-to-Godot Coordinate Consistency
    // =============================================================================================

    [Fact]
    public void MeshBatcher_MergesMatchingRoomMaterialAndFlagsIntoSingleBatch()
    {
        var warmGrade = new DecorColorGrade(new Vector3(1.1f, 0.95f, 0.85f), 5f, 1.05f, 1.02f, 1.0f);
        var coolGrade = new DecorColorGrade(new Vector3(0.8f, 0.95f, 1.2f), -10f, 0.9f, 1.0f, 0.95f);

        var pieces = new List<DecorSolvedPiece>
        {
            // 4 pieces sharing (Room 1, stone/wall01, warmGrade, opaque) -> 1 batch!
            MakePiece("room:1:wallrun:1:foot:skirting", 1, new Vector3(0, 0, 0), "textures/stone/wall01", warmGrade),
            MakePiece("room:1:wallrun:2:foot:skirting", 1, new Vector3(64, 0, 0), "textures\\STONE\\wall01", warmGrade),
            MakePiece("room:1:wallrun:3:foot:skirting", 1, new Vector3(128, 0, 0), "textures/stone/wall01", warmGrade),
            MakePiece("room:1:wallrun:4:foot:skirting", 1, new Vector3(192, 0, 0), "textures/stone/wall01", warmGrade),

            // Different ColorGrade in same room -> separate batch
            MakePiece("room:1:wallrun:5:head:cornice", 1, new Vector3(0, 64, 0), "textures/stone/wall01", coolGrade),

            // Soft foliage in Room 1 -> separate batch (IsSoft = true)
            MakePiece("room:1:bay:1:foliage", 1, new Vector3(0, 128, 0), "textures/stone/wall01", warmGrade, isSoft: true),

            // Stained glass in Room 1 -> separate batch (IsGlass = true)
            MakePiece("room:1:window:1:glass", 1, new Vector3(0, 192, 0), "textures/stone/wall01", warmGrade, isGlass: true),

            // Room 2 with same material & grade -> separate room batch
            MakePiece("room:2:wallrun:1:foot:skirting", 2, new Vector3(512, 0, 0), "textures/stone/wall01", warmGrade),
            MakePiece("room:2:wallrun:2:foot:skirting", 2, new Vector3(576, 0, 0), "textures/stone/wall01", warmGrade),
        };

        DecorMeshBatchResult result = DecorMeshBatcher.BatchPieces(pieces);

        Assert.Equal(9, result.TotalPieces);
        Assert.Equal(5, result.BatchCount); // 4 in Room 1 + 1 in Room 2
        Assert.Equal(2, result.RoomCount);
        Assert.True(result.DrawCallReductionRatio > 0.4f);
        Assert.Equal(9 * 4, result.TotalVertices);
        Assert.Equal(9 * 2, result.TotalTriangles);

        DecorMeshBatch r1Stone = result.Batches.Single(b =>
            b.RoomId == 1 && !b.IsSoft && !b.IsGlass && b.ColorGrade == warmGrade.Clamped());
        Assert.Equal(4, r1Stone.PieceCount);
        Assert.Equal(16, r1Stone.VertexCount);
        Assert.Equal(8, r1Stone.TriangleCount);
        Assert.Equal(4, r1Stone.PieceRanges.Count);
    }

    [Fact]
    public void MeshBatcher_QuakeToGodotConversion_IsExactProperRotationAndPreservesWinding()
    {
        // Round-trip test on arbitrary asymmetric points
        Vector3[] samples =
        {
            new(128f, -256f, 64f),
            new(-312.5f, 48.25f, 192.75f),
            new(0f, 100f, 0f),
            new(0f, 0f, 100f),
        };
        foreach (Vector3 q in samples)
        {
            Vector3 g = DecorMeshBatcher.QuakeToGodot(q);
            Assert.Equal(q.X, g.X);
            Assert.Equal(q.Z, g.Y);
            Assert.Equal(-q.Y, g.Z);
            Assert.Equal(q, DecorMeshBatcher.GodotToQuake(g));
        }

        // Verify batched Godot buffers preserve outward front-face winding, unit normals, and bounds
        var pieces = new[]
        {
            MakePiece("room:1:p1", 1, new Vector3(32f, 64f, 16f), "textures/metal/trim"),
            MakePiece("room:1:p2", 1, new Vector3(-48f, 128f, 96f), "textures/metal/trim"),
        };

        DecorMeshBatchResult res = DecorMeshBatcher.BatchPieces(pieces);
        Assert.Single(res.Batches);
        DecorMeshBatch batch = res.Batches[0];

        batch.BuildGodotSpaceBuffers(
            out Vector3[] positions,
            out Vector3[] normals,
            out Vector2[] uvs,
            out Vector4[] colors,
            out int[] indices);

        Assert.Equal(8, positions.Length);
        Assert.Equal(8, normals.Length);
        Assert.Equal(8, uvs.Length);
        Assert.Equal(8, colors.Length);
        Assert.Equal(12, indices.Length);

        Vector3 bMinG = batch.BoundsMinGodot;
        Vector3 bMaxG = batch.BoundsMaxGodot;
        for (int i = 0; i < positions.Length; i++)
        {
            // Quake +Z normal must become Godot +Y normal (0, 1, 0)
            Assert.True(MathF.Abs(normals[i].Length() - 1f) < 1e-4f);
            Assert.True(normals[i].Y > 0.999f);

            // Godot bounds must tightly contain every converted vertex
            Assert.True(positions[i].X >= bMinG.X - 1e-4f && positions[i].X <= bMaxG.X + 1e-4f);
            Assert.True(positions[i].Y >= bMinG.Y - 1e-4f && positions[i].Y <= bMaxG.Y + 1e-4f);
            Assert.True(positions[i].Z >= bMinG.Z - 1e-4f && positions[i].Z <= bMaxG.Z + 1e-4f);
        }

        // Every triangle in Godot space must keep Dot(Cross(p2 - p0, p1 - p0), normal) > 0 (Godot CW front face)
        for (int t = 0; t < indices.Length; t += 3)
        {
            Vector3 p0 = positions[indices[t]];
            Vector3 p1 = positions[indices[t + 1]];
            Vector3 p2 = positions[indices[t + 2]];
            Vector3 geoN = Vector3.Cross(p2 - p0, p1 - p0);
            Vector3 avgN = normals[indices[t]] + normals[indices[t + 1]] + normals[indices[t + 2]];
            Assert.True(Vector3.Dot(geoN, avgN) > 0f, $"Triangle {t / 3} winding flipped after Quake->Godot conversion.");
        }
    }

    [Fact]
    public void MeshBatcher_OnRealSolvedTheme_ReducesDrawCallsDeterministically()
    {
        DecorThemeCatalog catalog = DecorThemeCatalog.LoadFromDirectories([ShippedThemesDir]);
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack cathedral));

        VmapDocument doc = BuildSimpleRoomDoc();
        doc.Decor.Recipe.ThemeId = "cathedral";
        doc.Decor.Recipe.Detail = 0.85f;
        InterpretedMap map = MapInterpreter.Interpret(doc);
        DecorSolution solved = DecorSolver.Solve(doc, map, cathedral);

        Assert.True(solved.Pieces.Count > 0, "Expected cathedral theme to generate pieces on test room.");

        DecorMeshBatchResult batchA = DecorMeshBatcher.BatchSolution(solved);
        DecorMeshBatchResult batchB = DecorMeshBatcher.BatchSolution(solved);

        Assert.Equal(batchA.BatchCount, batchB.BatchCount);
        Assert.True(batchA.BatchCount <= batchA.TotalPieces);
        Assert.True(batchA.TotalTriangles > 0);
        for (int i = 0; i < batchA.BatchCount; i++)
        {
            Assert.Equal(batchA.Batches[i].Key, batchB.Batches[i].Key);
            Assert.Equal(batchA.Batches[i].PieceIds, batchB.Batches[i].PieceIds);
        }
    }

    // =============================================================================================
    //  2. DecorLightingPreviewConfig — Budgeting, Room Coverage, Stained Glass & KeepCustomLights
    // =============================================================================================

    [Fact]
    public void LightingPreviewConfig_PrioritizesRoomCoverageUnderStrictBudget()
    {
        var lights = new List<DecorSolvedLight>();

        // Room 1 floods with 30 very bright fixtures; Rooms 2..6 have 2 modest fixtures each.
        for (int i = 0; i < 30; i++)
        {
            lights.Add(new DecorSolvedLight
            {
                LightId = $"light:r1:f{i:D2}",
                SourcePieceId = $"room:1:bay:{i}:torch",
                RoomId = 1,
                SourceKind = DecorLightSourceKind.Fixture,
                Position = new Vector3(i * 32f, 64f, 128f),
                Color = new Vector3(1.0f, 0.78f, 0.45f),
                Intensity = 2.5f - i * 0.03f,
                Radius = 320f,
            });
        }

        for (int room = 2; room <= 6; room++)
        {
            for (int j = 0; j < 2; j++)
            {
                lights.Add(new DecorSolvedLight
                {
                    LightId = $"light:r{room}:f{j}",
                    SourcePieceId = $"room:{room}:bay:{j}:torch",
                    RoomId = room,
                    SourceKind = DecorLightSourceKind.Fixture,
                    Position = new Vector3(room * 512f + j * 64f, 64f, 128f),
                    Color = new Vector3(0.95f, 0.85f, 0.70f),
                    Intensity = 0.85f - j * 0.1f,
                    Radius = 260f,
                });
            }
        }

        var solution = new DecorSolution
        {
            ThemeId = "cathedral",
            VariantId = "sanctified",
            Lights = lights,
            EffectiveVariant = new DecorVariantSpec
            {
                Id = "sanctified",
                SunColor = new Vector3(1.1f, 0.94f, 0.72f),
                SunDirection = new Vector3(0.72f, -0.18f, 0.67f),
                AmbientColor = new Vector3(0.12f, 0.10f, 0.08f),
                FogColor = new Vector3(0.12f, 0.09f, 0.06f),
                FogDensity = 0.00045f,
                SkyId = "textures/skies/heaven",
            },
        };

        DecorLightingPreviewConfig cfg = DecorLightingPreviewConfig.Build(solution, maxDynamicPreviewLights: 12);

        Assert.Equal(40, cfg.TotalCandidateLightCount);
        Assert.Equal(12, cfg.DynamicPreviewLights.Count);
        Assert.Equal(28, cfg.DroppedPreviewLightCount);

        // Room-coverage-first guarantee: EVERY ONE of the 6 rooms gets at least one preview light!
        Assert.Equal(6, cfg.CoveredRoomCount);
        for (int room = 1; room <= 6; room++)
            Assert.Contains(cfg.DynamicPreviewLights, l => l.RoomId == room);

        // Meanwhile, P3 bake lights are NOT truncated by the preview budget (40 lights + 1 theme sun = 41)!
        Assert.Equal(41, cfg.BakeLights.Count);
        Assert.Contains(cfg.BakeLights, b => b.BakeKind == DecorBakeLightKind.Sun);

        // Atmosphere decomposition preserves exact RGB * Energy product
        Assert.True(cfg.HasSun);
        Assert.True(MathF.Abs(cfg.SunColorRgb.X * cfg.SunEnergy - 1.1f) < 1e-4f);
        Assert.True(MathF.Abs(cfg.SunColorRgb.Y * cfg.SunEnergy - 0.94f) < 1e-4f);
        Assert.True(MathF.Abs(cfg.SunColorRgb.Z * cfg.SunEnergy - 0.72f) < 1e-4f);
        Assert.True(MathF.Abs(cfg.AmbientColorRgb.X * cfg.AmbientEnergy - 0.12f) < 1e-4f);
        Assert.True(cfg.FogEnabled);
        Assert.Equal(0.00045f, cfg.FogDensity);
        Assert.Equal("textures/skies/heaven", cfg.SkyId);
    }

    [Fact]
    public void LightingPreviewConfig_ConvertsStainedGlassToDirectionalAreaBakeLights()
    {
        var solution = new DecorSolution
        {
            ThemeId = "cathedral",
            VariantId = "sanctified",
            EffectiveVariant = new DecorVariantSpec
            {
                Id = "sanctified",
                SunColor = Vector3.Zero, // Sun off -> no sun bake light
                AmbientColor = new Vector3(0.10f, 0.10f, 0.12f),
                FogDensity = 0f,
            },
            Lights = new[]
            {
                new DecorSolvedLight
                {
                    LightId = "light:glass:room:1:window:1",
                    SourcePieceId = "room:1:window:1:stained_glass_pane",
                    RoomId = 1,
                    SourceKind = DecorLightSourceKind.StainedGlass,
                    Position = new Vector3(128f, 32f, 140f),
                    Direction = new Vector3(0f, 1f, 0f),
                    Color = new Vector3(0.95f, 0.35f, 0.20f),
                    Intensity = 1.4f,
                    Radius = 320f,
                    IsStainedGlass = true,
                    PlainReason = "Coloured light transmitted through stained glass.",
                },
                new DecorSolvedLight
                {
                    LightId = "light:fixture:room:1:torch:1",
                    SourcePieceId = "room:1:bay:1:torch_sconce",
                    RoomId = 1,
                    SourceKind = DecorLightSourceKind.Fixture,
                    Position = new Vector3(256f, 256f, 128f),
                    Direction = Vector3.Zero,
                    Color = new Vector3(1.0f, 0.75f, 0.40f),
                    Intensity = 1.2f,
                    Radius = 280f,
                },
            },
        };

        DecorLightingPreviewConfig cfg = DecorLightingPreviewConfig.Build(solution);

        Assert.False(cfg.HasSun);
        Assert.False(cfg.FogEnabled);
        Assert.Equal(2, cfg.DynamicPreviewLights.Count);
        Assert.Equal(2, cfg.BakeLights.Count);

        DecorPreviewLight previewGlass = Assert.Single(cfg.DynamicPreviewLights, l => l.IsStainedGlass);
        Assert.Equal(DecorLightSourceKind.StainedGlass, previewGlass.SourceKind);
        Assert.Equal(DecorMeshBatcher.QuakeToGodot(new Vector3(128f, 32f, 140f)), previewGlass.PositionGodot);
        Assert.True(previewGlass.ColorRgb.X > previewGlass.ColorRgb.Z);

        DecorBakeLightDescriptor bakeGlass = Assert.Single(cfg.BakeLights, b => b.IsStainedGlass);
        Assert.Equal(DecorBakeLightKind.Area, bakeGlass.BakeKind);
        Assert.True(bakeGlass.EmitterRadius >= 16f);
        Assert.Equal(new Vector3(0f, 1f, 0f), bakeGlass.DirectionQuake);
        Assert.True(bakeGlass.Photons > 10_000f);

        // Vmap light entity export compatibility
        Dictionary<string, string> fields = bakeGlass.ToVmapLightFields();
        Assert.Equal("light", fields["classname"]);
        Assert.Contains("128", fields["origin"]);
        Assert.True(fields.ContainsKey("light"));
        Assert.True(fields.ContainsKey("_color"));
    }

    [Fact]
    public void LightingPreviewConfig_RespectsKeepCustomLightsPerRoomAndGlobally()
    {
        var solution = new DecorSolution
        {
            EffectiveVariant = new DecorVariantSpec
            {
                Id = "default",
                SunColor = new Vector3(1f, 0.9f, 0.8f),
                SunDirection = new Vector3(0.4f, -0.3f, 0.86f),
            },
            Lights = new[]
            {
                new DecorSolvedLight
                {
                    LightId = "light:r1:fixture",
                    RoomId = 1,
                    SourceKind = DecorLightSourceKind.Fixture,
                    Position = new Vector3(64, 64, 128),
                    Color = Vector3.One,
                    Intensity = 1.5f,
                    Radius = 300f,
                },
                new DecorSolvedLight
                {
                    LightId = "light:r1:glass",
                    RoomId = 1,
                    SourceKind = DecorLightSourceKind.StainedGlass,
                    Position = new Vector3(128, 32, 128),
                    Direction = Vector3.UnitY,
                    Color = new Vector3(0.4f, 0.6f, 1f),
                    Intensity = 1.2f,
                    Radius = 280f,
                    IsStainedGlass = true,
                },
                new DecorSolvedLight
                {
                    LightId = "light:r1:fairness",
                    RoomId = 1,
                    SourceKind = DecorLightSourceKind.FairnessFill,
                    Position = new Vector3(256, 256, 160),
                    Color = new Vector3(0.95f, 0.96f, 1f),
                    Intensity = 0.7f,
                    Radius = 400f,
                },
                new DecorSolvedLight
                {
                    LightId = "light:r2:fixture",
                    RoomId = 2,
                    SourceKind = DecorLightSourceKind.Fixture,
                    Position = new Vector3(700, 64, 128),
                    Color = Vector3.One,
                    Intensity = 1.5f,
                    Radius = 300f,
                },
            },
        };

        // Per-room KeepCustomLights: Room 1 has authored lights -> suppress Room 1 fixture & glass, KEEP Room 1 fairness & Room 2 fixture!
        var authoredRooms = new HashSet<int> { 1 };
        DecorLightingPreviewConfig perRoomCfg = DecorLightingPreviewConfig.Build(
            solution, keepCustomLights: true, authoredLightRoomIds: authoredRooms);

        Assert.True(perRoomCfg.KeepCustomLights);
        Assert.True(perRoomCfg.PreserveOriginalMapLights);
        Assert.Equal(2, perRoomCfg.DynamicPreviewLights.Count);
        Assert.Contains(perRoomCfg.DynamicPreviewLights, l => l.LightId == "light:r1:fairness");
        Assert.Contains(perRoomCfg.DynamicPreviewLights, l => l.LightId == "light:r2:fixture");
        Assert.DoesNotContain(perRoomCfg.DynamicPreviewLights, l => l.LightId == "light:r1:fixture");
        Assert.DoesNotContain(perRoomCfg.DynamicPreviewLights, l => l.LightId == "light:r1:glass");

        // Global KeepCustomLights (no authored room set passed): suppress all non-fairness theme lights and theme sun bake light
        DecorLightingPreviewConfig globalCfg = DecorLightingPreviewConfig.Build(
            solution, keepCustomLights: true, authoredLightRoomIds: null);

        Assert.Single(globalCfg.DynamicPreviewLights);
        Assert.Equal(DecorLightSourceKind.FairnessFill, globalCfg.DynamicPreviewLights[0].SourceKind);
        Assert.Single(globalCfg.BakeLights);
        Assert.DoesNotContain(globalCfg.BakeLights, b => b.BakeKind == DecorBakeLightKind.Sun);
    }

    // =============================================================================================
    //  3. DecorCacheHelper — P6 VmapBuildCache Store / Load / Invalidation / Sibling Preservation
    // =============================================================================================

    [Fact]
    public void CacheHelper_RoundTripsAndInvalidatesOnSeedThemeOrMapChange_PreservingSiblingBlobs()
    {
        DecorThemeCatalog catalog = DecorThemeCatalog.LoadFromDirectories([ShippedThemesDir]);
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack cathedral));
        Assert.True(catalog.TryGetById("foundry", out DecorThemePack foundry));

        string tempDir = Path.Combine(Path.GetTempPath(), $"va_d17_cache_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            VmapDocument doc = BuildSimpleRoomDoc();
            doc.Decor.Recipe.ThemeId = "cathedral";
            doc.Decor.Recipe.VariantId = "sanctified";
            doc.Decor.Recipe.Seed = 42;
            InterpretedMap map = MapInterpreter.Interpret(doc);

            string mapHash = VmapBuildCache.ComputeDocumentHash(doc);
            string recipeFp = DecorCacheHelper.ComputeRecipeFingerprint(doc.Decor.Recipe, doc.Decor.Corrections);
            string themeHash = cathedral.ComputeContentHash();

            // Pre-populate baked.vcache with sibling P3/P4 blobs to verify DecorCacheHelper preserves them!
            var seedBaked = new VmapBakedCache { DocumentHash = mapHash, RecipeHash = "prior" };
            byte[] fakeLm = { 1, 2, 3, 4, 5, 6 };
            byte[] fakeOcc = { 9, 8, 7, 6 };
            seedBaked.SetBlob(VmapBakedCache.LightmapsBlob, fakeLm, version: 1);
            seedBaked.SetBlob(VmapBakedCache.OccludersBlob, fakeOcc, version: 1);
            VmapBuildCache.SaveBaked(tempDir, mapHash, seedBaked);

            // 1. GetOrSolve misses initially, solves, and writes "decor" blob into baked.vcache
            DecorSolution solved = DecorCacheHelper.GetOrSolve(doc, map, cathedral, tempDir, out bool hit1, out string? miss1);
            Assert.False(hit1);
            Assert.False(string.IsNullOrEmpty(miss1));
            Assert.True(solved.Pieces.Count > 0);

            // 2. Immediate second call is a P6 cache HIT with identical SolutionFingerprint!
            DecorSolution cached = DecorCacheHelper.GetOrSolve(doc, map, cathedral, tempDir, out bool hit2, out string? miss2);
            Assert.True(hit2);
            Assert.Null(miss2);
            Assert.Equal(solved.SolutionFingerprint, cached.SolutionFingerprint);
            Assert.Equal(solved.Pieces.Count, cached.Pieces.Count);
            Assert.Equal(solved.Surfaces.Count, cached.Surfaces.Count);
            Assert.Equal(solved.Lights.Count, cached.Lights.Count);

            // 3. Sibling blobs ("lightmaps" & "occluders") survived untouched inside baked.vcache!
            Assert.True(VmapBuildCache.TryLoadBaked(tempDir, mapHash, expectedRecipeHash: null, out VmapBakedCache? loadedBaked, out _));
            Assert.True(loadedBaked.TryGetBlob(VmapBakedCache.LightmapsBlob, out byte[]? gotLm));
            Assert.True(loadedBaked.TryGetBlob(VmapBakedCache.OccludersBlob, out byte[]? gotOcc));
            Assert.Equal(fakeLm, gotLm);
            Assert.Equal(fakeOcc, gotOcc);

            // 4. Changing recipe seed invalidates cache cleanly (never serves stale solution)
            DecorRecipeState differentSeedRecipe = doc.Decor.Recipe.Clone();
            differentSeedRecipe.Seed = 99;
            string seedFp = DecorCacheHelper.ComputeRecipeFingerprint(differentSeedRecipe, doc.Decor.Corrections);
            Assert.NotEqual(recipeFp, seedFp);
            Assert.False(DecorCacheHelper.TryLoad(tempDir, mapHash, seedFp, themeHash, out _, out string? seedMiss));
            Assert.Contains("recipe hash mismatch", seedMiss, StringComparison.OrdinalIgnoreCase);

            // 5. Changing theme pack content hash invalidates cache cleanly
            string otherThemeHash = foundry.ComputeContentHash();
            Assert.NotEqual(themeHash, otherThemeHash);
            Assert.False(DecorCacheHelper.TryLoad(tempDir, mapHash, recipeFp, otherThemeHash, out _, out string? themeMiss));
            Assert.Contains("recipe hash mismatch", themeMiss, StringComparison.OrdinalIgnoreCase);

            // 6. Changing map document geometry invalidates cache cleanly
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(384, 384, 0), new Vector3(416, 416, 128)));
            string mutatedMapHash = VmapBuildCache.ComputeDocumentHash(doc);
            Assert.NotEqual(mapHash, mutatedMapHash);
            Assert.False(DecorCacheHelper.TryLoad(tempDir, mutatedMapHash, recipeFp, themeHash, out _, out string? mapMiss));
            Assert.Contains("document hash mismatch", mapMiss, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // =============================================================================================
    //  4. DecorCompareMode / DecorCompareState Transitions
    // =============================================================================================

    [Fact]
    public void CompareState_TransitionsHoldC_SplitWipeV_AndSolidCollisionViewCleanly()
    {
        var state = new DecorCompareState();

        // Default: Decorated
        Assert.Equal(DecorCompareMode.Decorated, state.ActiveMode);
        Assert.Equal(0.5f, state.SplitX);
        Assert.True(state.ShowsDecorGeometry);
        Assert.True(state.ShowsSurfaceOverlays);
        Assert.True(state.UsesThemeAtmosphere);
        Assert.False(state.UsesSplitWipe);
        Assert.False(state.ShowsSolidDiagnostic);
        Assert.Equal(string.Empty, state.StatusBannerText);

        // Hold C from Decorated -> OriginalHoldC -> release C -> back to Decorated
        Assert.True(state.BeginHoldC());
        Assert.Equal(DecorCompareMode.OriginalHoldC, state.ActiveMode);
        Assert.False(state.ShowsDecorGeometry);
        Assert.False(state.ShowsSurfaceOverlays);
        Assert.False(state.UsesThemeAtmosphere);
        Assert.Equal("Comparing: Original (release C to return)", state.StatusBannerText);
        Assert.False(state.BeginHoldC()); // idempotent while held

        Assert.True(state.EndHoldC());
        Assert.Equal(DecorCompareMode.Decorated, state.ActiveMode);
        Assert.False(state.EndHoldC()); // idempotent when not held

        // Toggle V split-wipe & drag divider
        Assert.Equal(DecorCompareMode.SplitWipeV, state.ToggleSplitWipe(0.65f));
        Assert.True(state.ShowsDecorGeometry);
        Assert.True(state.UsesSplitWipe);
        Assert.Equal(0.65f, state.SplitX, 4);

        // Clamping extreme & non-finite split values
        Assert.True(state.SetSplitX(-10f));
        Assert.Equal(DecorCompareState.MinSplitX, state.SplitX, 4);
        Assert.True(state.SetSplitX(2.5f));
        Assert.Equal(DecorCompareState.MaxSplitX, state.SplitX, 4);
        Assert.True(state.SetSplitX(float.NaN));
        Assert.Equal(DecorCompareState.DefaultSplitX, state.SplitX, 4);
        state.SetSplitX(0.35f);

        // Hold C WHILE in SplitWipeV -> releasing C restores SplitWipeV and SplitX!
        Assert.True(state.BeginHoldC());
        Assert.Equal(DecorCompareMode.OriginalHoldC, state.ActiveMode);
        Assert.True(state.EndHoldC());
        Assert.Equal(DecorCompareMode.SplitWipeV, state.ActiveMode);
        Assert.Equal(0.35f, state.SplitX, 4);

        // Toggle V again exits SplitWipeV back to Decorated
        Assert.Equal(DecorCompareMode.Decorated, state.ToggleSplitWipe());

        // Toggle D14 SolidCollisionView
        Assert.Equal(DecorCompareMode.SolidCollisionView, state.ToggleSolidView());
        Assert.True(state.ShowsSolidDiagnostic);
        Assert.False(state.ShowsDecorGeometry);
        Assert.False(state.UsesThemeAtmosphere);
        Assert.Equal("What is solid — Decoration is visual only", state.StatusBannerText);

        // Hold C from SolidCollisionView returns to SolidCollisionView on release
        Assert.True(state.BeginHoldC());
        Assert.True(state.EndHoldC());
        Assert.Equal(DecorCompareMode.SolidCollisionView, state.ActiveMode);

        // Toggle SolidView off returns to Decorated
        Assert.Equal(DecorCompareMode.Decorated, state.ToggleSolidView());
    }

    // =============================================================================================
    //  5. Piece Ray-Picking, Surface Weathering Skin & Architectural Invariants
    // =============================================================================================

    [Fact]
    public void PiecePicker_ReturnsClosestIntersectedPieceAndIgnoresMisses()
    {
        DecorSolvedPiece nearPiece = MakePiece("room:1:near", 1, new Vector3(0, 0, 100), size: 64f);
        DecorSolvedPiece farPiece = MakePiece("room:1:far", 1, new Vector3(0, 0, 40), size: 64f);
        var pieces = new[] { farPiece, nearPiece };

        // Ray straight down from Z = 200 through (32, 32) hits Z=100 before Z=40
        DecorPiecePickHit? hit = DecorPiecePicker.PickClosest(
            pieces,
            rayOriginQuake: new Vector3(32f, 32f, 200f),
            rayDirQuake: new Vector3(0f, 0f, -1f),
            maxDist: 512f);

        Assert.NotNull(hit);
        Assert.Equal("room:1:near", hit.Value.Piece.PieceId);
        Assert.True(MathF.Abs(hit.Value.Distance - 100f) < 1e-3f);

        // Ray shorter than 100u misses both
        Assert.Null(DecorPiecePicker.PickPiece(pieces, new Vector3(32f, 32f, 200f), new Vector3(0f, 0f, -1f), maxDist: 50f));

        // Ray off to the side misses both
        Assert.Null(DecorPiecePicker.PickPiece(pieces, new Vector3(500f, 500f, 200f), new Vector3(0f, 0f, -1f), maxDist: 512f));
    }

    [Fact]
    public void SurfaceSkinBuilder_EmitsOutwardWoundTrianglesWithUnitUv2AndSkipsPreservedCustom()
    {
        VmapDocument doc = BuildSimpleRoomDoc();
        VmapBrush floor = doc.Brushes[0];
        // Face index 4 on MakeBox is top (+Z) face
        var surface = new DecorSolvedSurface
        {
            SurfaceRunId = 1,
            RoomId = 1,
            BrushId = floor.Id,
            FaceIndex = 4,
            SourceFaces = new[] { (floor.Id, 4) },
            SurfaceRole = SurfaceRole.Floor,
            ResolvedMaterial = new DecorRoleMaterialSpec
            {
                Role = SurfaceRole.Floor,
                BaseTexture = "textures/stone/floor01",
            },
            PreservedCustomTexture = false,
        };

        DecorSurfaceSkinMesh skin = DecorSurfaceSkinBuilder.Build(doc, surface);
        Assert.False(skin.IsEmpty);
        Assert.Equal(4, skin.VerticesQuake.Count);
        Assert.Equal(6, skin.Indices.Count);

        for (int i = 0; i < skin.Uv2.Count; i++)
        {
            Assert.InRange(skin.Uv2[i].X, 0f, 1f);
            Assert.InRange(skin.Uv2[i].Y, 0f, 1f);
        }

        // Preserved custom texture produces empty skin overlay (leaves original brush texture visible!)
        var preserved = new DecorSolvedSurface
        {
            SurfaceRunId = 2,
            RoomId = 1,
            BrushId = floor.Id,
            FaceIndex = 4,
            SourceFaces = new[] { (floor.Id, 4) },
            PreservedCustomTexture = true,
            ResolvedMaterial = new DecorRoleMaterialSpec { BaseTexture = "textures/custom/myfloor" },
        };
        Assert.True(DecorSurfaceSkinBuilder.Build(doc, preserved).IsEmpty);
    }

    [Fact]
    public void ArchitecturalConstraints_NoGodotInDecorLib_NoProcessOrCollisionInRenderer()
    {
        string repoRoot = TestPaths.RepoRoot;
        Assert.NotEqual(TestPaths.Unresolved, repoRoot);

        string renderStateSrc = File.ReadAllText(Path.Combine(repoRoot, "src", "VortexArena.Decor", "DecorRenderState.cs"));
        Assert.DoesNotContain("using Godot", renderStateSrc, StringComparison.Ordinal);

        string[] rendererFiles = Directory.GetFiles(Path.Combine(repoRoot, "game", "decor"), "DecorRenderer*.cs");
        Assert.NotEmpty(rendererFiles);
        foreach (string file in rendererFiles)
        {
            string rendererSrc = File.ReadAllText(file);
            Assert.DoesNotContain("override void _Process(", rendererSrc, StringComparison.Ordinal);
            Assert.DoesNotContain("new StaticBody3D", rendererSrc, StringComparison.Ordinal);
            Assert.DoesNotContain("new CollisionShape3D", rendererSrc, StringComparison.Ordinal);
        }

        string overlaySrc = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "DecorCompareOverlay.cs"));
        Assert.DoesNotContain("override void _Process(", overlaySrc, StringComparison.Ordinal);
    }

    [Fact]
    public void EditorTheme_IsUploadedOverFrames_AndItsOwnerKeepsItGoing()
    {
        // The renderer has no _Process, so a theme begun over frames never appears unless the owner continues it.
        string owner = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "net", "NetGame.Decor.cs"));
        Assert.Contains("overFrames: prepared is not null", owner, StringComparison.Ordinal);
        Assert.Contains(".ContinueBuild(DecorBuildBudgetMs)", owner, StringComparison.Ordinal);
    }

    /// <summary>The metal and water of a style are kept for the whole program, and the renderer that set them is gone by the
    /// time the next map loads. A map without decoration never makes one, so the reset has to come before that is decided.</summary>
    [Fact]
    public void AnUndecoratedMap_DoesNotKeepTheStyleOfTheMapBefore()
    {
        string src = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "net", "NetGame.Decor.cs"));
        int start = src.IndexOf("void AttachVmapRuntimeDecoration(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string before = src[start..src.IndexOf("return;", start, StringComparison.Ordinal)];
        Assert.Contains("VmapMapBuilder.StyleMetal(Vector3.Zero);", before, StringComparison.Ordinal);
        Assert.Contains("VmapLiquids.Style(null,", before, StringComparison.Ordinal);
    }

    [Fact]
    public void DecorShaders_AreCachedStatically_AndWarmedBehindEditorLoadScreen()
    {
        string repoRoot = TestPaths.RepoRoot;
        string obscurance = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "DecorRenderer.Obscurance.cs"));
        string scatter = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "DecorRenderer.Scatter.cs"));
        string surfaces = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "DecorRenderer.Surfaces.cs"));
        string netGame = File.ReadAllText(Path.Combine(repoRoot, "game", "net", "NetGame.cs"));

        // Neither shader may allocate a fresh Shader resource per theme switch (which triggers a sync compile every time).
        Assert.DoesNotContain("new Shader { Code = ContactShadowCode }", obscurance, StringComparison.Ordinal);
        Assert.DoesNotContain("new Shader { Code = ScatterShadow }", scatter, StringComparison.Ordinal);
        Assert.Contains("ContactShadowShader", obscurance, StringComparison.Ordinal);
        Assert.Contains("ScatterShadowShader", scatter, StringComparison.Ordinal);

        // Debug review teardown disposes all static shaders so leak checks stay clean.
        Assert.Contains("_contactShadowShader?.Dispose();", surfaces, StringComparison.Ordinal);
        Assert.Contains("_scatterShadowShader?.Dispose();", surfaces, StringComparison.Ordinal);

        // Editor loads warm decoration shaders in GpuWarmPass behind the loading screen.
        Assert.Contains("Decor.DecorRenderer.BuildWarmupInstances()", netGame, StringComparison.Ordinal);

        // Selecting a theme or variant updates existing gallery cards in place rather than rebuilding all card nodes.
        string stylePanel = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "EditorDecorStylePanel.cs"));
        Assert.Contains("UpdateGalleryCardSelection(activeThemeId, activeVariantId);", stylePanel, StringComparison.Ordinal);
    }

    [Fact]
    public void MeshBatcher_SplitsBatchesExceedingMaxBatchVertices()
    {
        // Build enough small pieces with the same key to cross MaxBatchVertices (65,536).
        // Each quad has 4 vertices, so 17,000 pieces = 68,000 vertices -> must split into 2 batches.
        const int pieceCount = 17_000;
        var pieces = new List<DecorSolvedPiece>(pieceCount);
        for (int i = 0; i < pieceCount; i++)
            pieces.Add(MakePiece($"room:1:p:{i:D5}", 1, new Vector3(i * 4f, 0f, 0f), "textures/stone/wall01"));

        DecorMeshBatchResult res = DecorMeshBatcher.BatchPieces(pieces);
        Assert.Equal(2, res.BatchCount);
        Assert.Equal(pieceCount, res.TotalPieces);
        Assert.Equal(pieceCount * 4, res.TotalVertices);
        Assert.All(res.Batches, b => Assert.True(b.VertexCount <= DecorMeshBatcher.MaxBatchVertices));
    }

    // =============================================================================================
    //  6. Cross-Room Skin Batching, Per-Vertex Landing Levels & Shadow Block Guards (W2-A)
    // =============================================================================================

    [Fact]
    public void SkinBatcher_MergesNearbyRoomsWithDistinctLevelsAndRailHeights_AndEncodesPerVertexLevels()
    {
        var doc = new VmapDocument();
        // Room 1 and Room 2 are nearby (< 2560u apart); Room 3 is far away (> 2560u away).
        VmapBrush b1 = MakeBox(1, new Vector3(0, 0, 0), new Vector3(128, 128, 128));
        VmapBrush b2 = MakeBox(2, new Vector3(384, 0, 0), new Vector3(512, 128, 128));
        VmapBrush b3 = MakeBox(3, new Vector3(3200, 0, 0), new Vector3(3328, 128, 128));
        doc.Brushes.AddRange([b1, b2, b3]);

        var spec = new DecorRoleMaterialSpec
        {
            Role = SurfaceRole.WallMain,
            BaseTexture = "textures/stone/wall01",
            TexScale = 1f,
        };
        var baseFinish = new DecorFinish(
            Profile: "ashlar",
            Texture: "",
            Accent: Vector3.One,
            Pitch: 128f,
            Detail: 0.9f,
            Material: DecorMaterialSet.Travertine,
            Palette: "stone_keep");

        var s1 = new DecorSolvedSurface
        {
            RoomId = 1,
            SurfaceRunId = 1,
            SourceFaces = [(1, 0)],
            SurfaceRole = SurfaceRole.WallMain,
            ResolvedMaterial = spec,
            Finish = baseFinish with { Levels = new Vector3(0f, 128f, 256f), Rail = 44f, Broad = true, District = 0 },
        };
        var s2 = new DecorSolvedSurface
        {
            RoomId = 2,
            SurfaceRunId = 2,
            SourceFaces = [(2, 0)],
            SurfaceRole = SurfaceRole.WallMain,
            ResolvedMaterial = spec,
            // Different room, different landing_z, different positive rail magnitude, different Broad/District -> must merge with s1!
            Finish = baseFinish with { Levels = new Vector3(64f, 192f, 320f), Rail = 58f, Broad = false, District = 1 },
        };
        var s3 = new DecorSolvedSurface
        {
            RoomId = 3,
            SurfaceRunId = 3,
            SourceFaces = [(3, 0)],
            SurfaceRole = SurfaceRole.WallMain,
            ResolvedMaterial = spec,
            // Beyond the 2560u spatial cell -> must stay in its own batch for coarse culling.
            Finish = baseFinish with { Levels = new Vector3(0f, 128f, 256f), Rail = 44f },
        };

        DecorSkinBatch[] batches = DecorSkinBatcher.Build(doc, [s1, s2, s3]).ToArray();
        Assert.Equal(2, batches.Length);

        DecorSkinBatch merged = Assert.Single(batches, b => b.Runs.Length == 2);
        Assert.Equal(merged.Skin.VerticesQuake.Count, merged.Skin.Plan.Count);
        Assert.Contains(merged.Skin.Plan, p => p == new Vector4(0f, 128f, 256f, 0f));
        Assert.Contains(merged.Skin.Plan, p => p == new Vector4(64f, 192f, 320f, 0f));

        // Every triangle in the merged batch keeps its own face's landing_z uniformly across its 3 vertices.
        foreach (int[] tri in merged.Skin.Indices.Chunk(3))
        {
            Assert.Equal(merged.Skin.Plan[tri[0]], merged.Skin.Plan[tri[1]]);
            Assert.Equal(merged.Skin.Plan[tri[0]], merged.Skin.Plan[tri[2]]);
        }
    }

    [Fact]
    public void SkinBatcher_KeepsFloorRampCeilingWallRolesAndRailSignDistinct()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(1, Vector3.Zero, new Vector3(128, 128, 128)));

        var spec = new DecorRoleMaterialSpec { Role = SurfaceRole.Floor, BaseTexture = "textures/stone/floor01" };
        var finish = new DecorFinish("slab", "", Vector3.One, 128f, 0.9f, DecorMaterialSet.Slate, "stone_keep");

        DecorSolvedSurface Make(int id, int face, SurfaceRole role, float rail) => new()
        {
            RoomId = 1,
            SurfaceRunId = id,
            SourceFaces = [(1, face)],
            SurfaceRole = role,
            ResolvedMaterial = spec,
            Finish = finish with { Rail = rail },
        };

        // Floor, Ramp, Ceiling (+rail), Ceiling (-rail), WallMain must stay in separate role/rail-sign batches
        // so DecorElevation.PaintLevels, DecorRoomLight.Reflections, DecorRadiance.Tone, and negative-rail soffits stay exact.
        var inputs = new[]
        {
            Make(1, 4, SurfaceRole.Floor, 48f),
            Make(2, 0, SurfaceRole.Ramp, 48f),
            Make(3, 5, SurfaceRole.Ceiling, 48f),
            Make(4, 1, SurfaceRole.Ceiling, -1f),
            Make(5, 2, SurfaceRole.WallMain, 48f),
        };

        DecorSkinBatch[] batches = DecorSkinBatcher.Build(doc, inputs).ToArray();
        Assert.Equal(5, batches.Length);
    }

    [Fact]
    public void SkinBatcher_PreservesFloorPlanCoordinatesAndSkipsLevelsOnNaturalGround()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(1, Vector3.Zero, new Vector3(128, 128, 128)));

        var spec = new DecorRoleMaterialSpec { Role = SurfaceRole.Floor, BaseTexture = "textures/stone/floor01" };
        var rockFinish = new DecorFinish("cliff", "", Vector3.One, 128f, 0.9f, DecorMaterialSet.Rock, "stone_keep");
        var floorFinish = new DecorFinish("slab", "", Vector3.One, 128f, 0.9f, DecorMaterialSet.Slate, "stone_keep")
        {
            Levels = new Vector3(0f, 128f, 256f),
        };

        var rock = new DecorSolvedSurface
        {
            RoomId = 1,
            SurfaceRunId = 1,
            SourceFaces = [(1, 0)],
            SurfaceRole = SurfaceRole.WallMain,
            ResolvedMaterial = spec,
            Finish = rockFinish,
        };
        var plannedFloor = new DecorSolvedSurface
        {
            RoomId = 1,
            SurfaceRunId = 2,
            SourceFaces = [(1, 4)],
            SurfaceRole = SurfaceRole.Floor,
            ResolvedMaterial = spec,
            Finish = floorFinish,
            Plan = new DecorPlanFrame(Vector2.Zero, new Vector2(64f, 64f), 4f, true),
        };

        DecorSkinBatch[] batches = DecorSkinBatcher.Build(doc, [rock, plannedFloor]).ToArray();
        Assert.Equal(2, batches.Length);

        DecorSkinBatch rockBatch = Assert.Single(batches, b => b.Runs[0].SurfaceRunId == 1);
        Assert.Empty(rockBatch.Skin.Plan);

        DecorSkinBatch floorBatch = Assert.Single(batches, b => b.Runs[0].SurfaceRunId == 2);
        Assert.Equal(floorBatch.Skin.VerticesQuake.Count, floorBatch.Skin.Plan.Count);
        // Must hold floor-plan coordinates from Plan.At(v), NOT floorFinish.Levels!
        Assert.DoesNotContain(floorBatch.Skin.Plan, p => p == new Vector4(0f, 128f, 256f, 0f));
    }

    [Fact]
    public void BatchingShaderAndShadowBlockContracts_AreWiredAcrossRendererAndVmapBuilder()
    {
        string repoRoot = TestPaths.RepoRoot;
        string shaderSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "EditorDecorShader.cs"));
        string rendererSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "DecorRenderer.cs"));
        string vmapSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "vmap", "VmapMapBuilder.cs"));
        string vmapBgSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "vmap", "VmapMapBuilder.Background.cs"));

        // Shader supports per-vertex wall landing levels and up to 12 portal reveal jambs for merged skins.
        Assert.Contains("uniform bool surface_levels = false;", shaderSrc, StringComparison.Ordinal);
        Assert.Contains("surface_levels ? v_plan.xyz : landing_z", shaderSrc, StringComparison.Ordinal);
        Assert.Contains("uniform vec4 jamb_centres[12];", shaderSrc, StringComparison.Ordinal);

        // Renderer names cross-room shadow blocks uniquely (no duplicate "RoomShadow" Godot auto-renames)
        // and guards floor_plan vs surface_levels bindings.
        Assert.Contains("RoomShadow_{(block.Far ? \"F\" : \"N\")}_", rendererSrc, StringComparison.Ordinal);
        Assert.Contains("mat.SetShaderParameter(\"surface_levels\", true);", rendererSrc, StringComparison.Ordinal);

        // VmapMapBuilder groups 1024u world cells into coarser shadow super-blocks across sync, background, and dirty paths.
        Assert.Contains("ShadowBlockOf(", vmapSrc, StringComparison.Ordinal);
        Assert.Contains("Name = $\"VmapShadow_{block.X}_{block.Y}_{block.Z}\"", vmapSrc, StringComparison.Ordinal);
        Assert.Contains("RebuildShadowBlocks(", vmapBgSrc, StringComparison.Ordinal);
        Assert.Contains("RebuildDirtyShadowBlocks(", vmapBgSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void SkinBatcher_SplitsSunlitAndShadedSurfacesWhenTowardSunProvided()
    {
        var doc = new VmapDocument();
        // Room 1: open floor with clear sky above.
        doc.Brushes.Add(MakeBox(1, new Vector3(0, 0, -32), new Vector3(256, 256, 0)));
        // Room 2: nearby floor covered by a solid roof blocking overhead sun.
        doc.Brushes.Add(MakeBox(2, new Vector3(384, 0, -32), new Vector3(640, 256, 0)));
        doc.Brushes.Add(MakeBox(3, new Vector3(352, -32, 160), new Vector3(672, 288, 192)));

        var spec = new DecorRoleMaterialSpec { Role = SurfaceRole.Floor, BaseTexture = "textures/stone/floor01" };
        var finish = new DecorFinish("slab", "", Vector3.One, 128f, 0.9f, DecorMaterialSet.Slate, "stone_keep");

        var openFloor = new DecorSolvedSurface
        {
            RoomId = 1,
            SurfaceRunId = 1,
            SourceFaces = [(1, 4)],
            SurfaceRole = SurfaceRole.Floor,
            ResolvedMaterial = spec,
            Finish = finish,
        };
        var roofedFloor = new DecorSolvedSurface
        {
            RoomId = 2,
            SurfaceRunId = 2,
            SourceFaces = [(2, 4)],
            SurfaceRole = SurfaceRole.Floor,
            ResolvedMaterial = spec,
            Finish = finish,
        };

        // Without towardSun, both nearby floors merge into 1 batch.
        Assert.Single(DecorSkinBatcher.Build(doc, [openFloor, roofedFloor]));

        // With overhead sun, sunlit Room 1 and roofed Room 2 stay separate so ShadeFromSun keeps Room 2 on ShadedLayerMask.
        var sunlitRooms = new HashSet<int>();
        DecorSkinBatch[] batches = DecorSkinBatcher.Build(doc, [openFloor, roofedFloor], Vector3.UnitZ, sunlitRooms).ToArray();
        Assert.Equal(2, batches.Length);
        Assert.Contains(1, sunlitRooms);
        Assert.DoesNotContain(2, sunlitRooms);
        Assert.True(Assert.Single(batches, b => b.Runs[0].RoomId == 1).Sunlit);
        Assert.False(Assert.Single(batches, b => b.Runs[0].RoomId == 2).Sunlit);
    }

    [Fact]
    public void UnbakedAmbientFallbackContracts_AreWiredAcrossWorldBlocksDecorAndRuntime()
    {
        string repoRoot = TestPaths.RepoRoot;
        string worldShaderSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "vmap", "EditorWorldShader.cs"));
        string blendShaderSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "vmap", "EditorBlendShader.cs"));
        string decorShaderSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "EditorDecorShader.cs"));
        string rendererSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "DecorRenderer.cs"));
        string vmapSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "vmap", "VmapMapBuilder.cs"));
        string vmapBgSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "vmap", "VmapMapBuilder.Background.cs"));
        string blockWorldSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "vmap", "EditorBlockWorld.cs"));
        string netGameSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "net", "NetGame.cs"));
        string netDecorSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "net", "NetGame.Decor.cs"));
        string netLightingSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "net", "NetGame.MapLighting.cs"));

        // L1-A world & blend shaders disable scene ambient (preventing Legacy BindSceneAtmosphere double-lighting),
        // support two-sided alpha cutouts, and use OriginalLightFunctions for dp_framebuffer parity.
        Assert.Contains("AmbientFloorParam = \"ambient_floor\";", worldShaderSrc, StringComparison.Ordinal);
        Assert.Contains("UnbakedFallbackMaskedInstance", worldShaderSrc, StringComparison.Ordinal);
        Assert.Contains("cull_disabled, depth_draw_opaque, ambient_light_disabled;", worldShaderSrc, StringComparison.Ordinal);
        Assert.Contains("cull_back, depth_draw_opaque, ambient_light_disabled;", worldShaderSrc, StringComparison.Ordinal);
        Assert.Contains("UnbakedFallbackOverlayInstance(VmapBlend blend)", worldShaderSrc, StringComparison.Ordinal);
        Assert.Contains("UnbakedFallbackInstance(VmapBlend blend)", blendShaderSrc, StringComparison.Ordinal);
        Assert.Contains("EMISSION = original_light(base, vec3(clamp(ambient_floor, 0.0, 1.5) * hemi * key_fill), glow);", worldShaderSrc, StringComparison.Ordinal);

        // Decor shader declares unlit_ambient_floor, folds it into glow inside LitOutput (zero TIME usage),
        // and runs dp_display when unlit_ambient_floor > 0 even on Legacy (decor_map_lighting == false).
        Assert.Contains("UnlitAmbientFloorParam = \"unlit_ambient_floor\";", decorShaderSrc, StringComparison.Ordinal);
        Assert.Contains("uniform float unlit_ambient_floor = 0.0;", decorShaderSrc, StringComparison.Ordinal);
        Assert.Contains("if (unlit_ambient_floor > 0.0 && overlay_mode == 0)", decorShaderSrc, StringComparison.Ordinal);
        Assert.Contains("(decor_map_lighting || unlit_ambient_floor > 0.0) && overlay_mode == 0 && dp_framebuffer > 0.5", decorShaderSrc, StringComparison.Ordinal);

        // DecorRenderer stores UnlitAmbientFloor per Picture and applies it to both non-glass pieces and surfaces.
        Assert.Contains("UnlitAmbientFloor = clampedUnlitFloor,", rendererSrc, StringComparison.Ordinal);
        Assert.Contains("mat.SetShaderParameter(EditorDecorShader.UnlitAmbientFloorParam, _unlitAmbientFloor);", rendererSrc, StringComparison.Ordinal);

        // VmapMapBuilder and EditorBlockWorld pass fallback explicitly and reset static flags on clear/background build.
        Assert.Contains("UnbakedAmbientFallback = !lit && unbakedAmbientFallback;", vmapSrc, StringComparison.Ordinal);
        Assert.Contains("sm.SetShaderParameter(EditorWorldShader.AmbientFloorParam, UnbakedAmbientFloor);", vmapSrc, StringComparison.Ordinal);
        Assert.Contains("UnbakedAmbientFallback = false;", vmapBgSrc, StringComparison.Ordinal);
        Assert.Contains("VmapMapBuilder.ResolveBlockMaterial(", blockWorldSrc, StringComparison.Ordinal);
        Assert.Contains("unbakedAmbientFallback, unbakedAmbientFloor", blockWorldSrc, StringComparison.Ordinal);

        // NetGame validates legacy baked lightmaps via TryDeserialize + IsUsable before disabling fallback.
        Assert.Contains("VmapLightmapAtlas.TryDeserialize(legacyLmBlob", netGameSrc, StringComparison.Ordinal);
        Assert.Contains("Register(\"r_vmap_unlit_ambient\"", netGameSrc, StringComparison.Ordinal);
        Assert.Contains("unlitAmbientFloor: useUnbakedFallback ? unlitAmbient * 0.80f : 0f", netGameSrc, StringComparison.Ordinal);
        Assert.Contains("unlitAmbientFloor: unlitAmbientFloor", netDecorSrc, StringComparison.Ordinal);
        Assert.Contains("decor.BindSceneAtmosphere(_worldEnv, sun);", netLightingSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void VmapLightmapAtlas_TryDeserialize_RejectsCorruptEmptyAndOverflowBlobs()
    {
        Assert.False(VmapLightmapAtlas.TryDeserialize(null, out _));
        Assert.False(VmapLightmapAtlas.TryDeserialize(Array.Empty<byte>(), out _));
        Assert.False(VmapLightmapAtlas.TryDeserialize(new byte[] { 1, 2, 3, 4, 5, 6 }, out _));

        // Empty serialized atlas (0 pages / 0 charts) deserializes safely but is NOT usable.
        var empty = VmapLightmapAtlas.BuildCharts(new VmapDocument());
        byte[] emptyBytes = empty.Serialize();
        Assert.True(VmapLightmapAtlas.TryDeserialize(emptyBytes, out VmapLightmapAtlas? parsedEmpty));
        Assert.NotNull(parsedEmpty);
        Assert.False(parsedEmpty!.IsUsable);
    }

    [Fact]
    public void RuntimeLighting_BindsDecorAtmosphereOnLegacyAndDefersUntilSkyIsReady()
    {
        string repoRoot = TestPaths.RepoRoot;
        string lightingSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "net", "NetGame.MapLighting.cs"));
        string decorNetSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "net", "NetGame.Decor.cs"));
        string rendererSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "DecorRenderer.cs"));

        // S19-A: BindRuntimeLighting must not early-return on LightingPath.Legacy before binding VmapRuntimeDecorRenderer.
        int bindStart = lightingSrc.IndexOf("private void BindRuntimeLighting()", StringComparison.Ordinal);
        int bindEnd = lightingSrc.IndexOf("private static void AddLiveLights(", bindStart, StringComparison.Ordinal);
        string bindBody = lightingSrc[bindStart..bindEnd];
        Assert.DoesNotContain("MapLighting.Read(_vmapDoc).Path == LightingPath.Legacy) return;", bindBody, StringComparison.Ordinal);
        Assert.Contains("decor.BindSceneAtmosphere(_worldEnv, sun);", bindBody, StringComparison.Ordinal);
        Assert.Contains("SceneLightingSettings.NoteSkyChanged(_worldEnv.Sky);", bindBody, StringComparison.Ordinal);
        Assert.Contains("SceneLightingSettings.NoteMapFogChanged();", bindBody, StringComparison.Ordinal);

        // AttachVmapRuntimeDecoration defers atmosphere binding until BindRuntimeLighting runs after AddLight/ApplyMapSky.
        int attachStart = decorNetSrc.IndexOf("private void AttachVmapRuntimeDecoration(", StringComparison.Ordinal);
        string attachBody = decorNetSrc[attachStart..];
        Assert.Contains("deferAtmosphere: true", attachBody, StringComparison.Ordinal);
        Assert.Contains("worldEnvironment: null", attachBody, StringComparison.Ordinal);

        // DecorRenderer respects _atmosphereDeferred until BindSceneAtmosphere is called.
        Assert.Contains("_atmosphereDeferred", rendererSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void FourKShaderAndLiquidOptimizations_RemainWired()
    {
        string repoRoot = TestPaths.RepoRoot;
        string shaderSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "EditorDecorShader.cs"));
        string exactSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "EditorDecorShader.Exact.cs"));
        string liquidShaderSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "vmap", "VmapLiquids.Shaders.cs"));

        // S22-A: 3D noise volume, dead-fetch guards, flat paved lattice, and per-batch radiance probe rows.
        Assert.Contains("uniform sampler3D noise_vol", shaderSrc, StringComparison.Ordinal);
        Assert.Contains("uniform bool full_material_cover = false;", shaderSrc, StringComparison.Ordinal);
        Assert.Contains("uniform bool has_normal_map = true;", shaderSrc, StringComparison.Ordinal);
        Assert.Contains("uniform bool has_glow_map = true;", shaderSrc, StringComparison.Ordinal);
        Assert.Contains("void decor_material_flat(", shaderSrc, StringComparison.Ordinal);
        Assert.Contains("uniform float capture_rows[16];", shaderSrc, StringComparison.Ordinal);

        // Paving must be specialised per active value (removed from Counts).
        int countsStart = exactSrc.IndexOf("Counts = [", StringComparison.Ordinal);
        string countsLine = exactSrc[countsStart..exactSrc.IndexOf(';', countsStart)];
        Assert.DoesNotContain("\"paving\"", countsLine, StringComparison.Ordinal);

        // Liquid shader caches web(q, lod) once per pixel and uses scalar depth_z in reflection raymarch.
        Assert.Contains("vec3 caust = web(q,lod);", liquidShaderSrc, StringComparison.Ordinal);
        Assert.Contains("float depth_z(float d, mat4 inv)", liquidShaderSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void BalancedBakedLightFolding_TestsSunOmniAndSpotPlaneCulling()
    {
        var boxMin = new Vector3(0f, 0f, 0f);
        var boxMax = new Vector3(128f, 128f, 128f);

        // Sunlit material always receives live world light regardless of local lights.
        Assert.True(DecorRoomLight.MaterialReceivesLiveWorldLight(
            receivesSun: true, boxMin, boxMax, Array.Empty<DecorRoomLight.LiveWorldLight>()));

        // Shaded material with no local lights folds to baked-only shading.
        Assert.False(DecorRoomLight.MaterialReceivesLiveWorldLight(
            receivesSun: false, boxMin, boxMax, Array.Empty<DecorRoomLight.LiveWorldLight>()));

        // Omnidirectional light inside range touches the box; outside range or zero range does not.
        Assert.True(DecorRoomLight.MaterialReceivesLiveWorldLight(
            receivesSun: false, boxMin, boxMax,
            [new DecorRoomLight.LiveWorldLight(new Vector3(200f, 64f, 64f), 100f)]));
        Assert.False(DecorRoomLight.MaterialReceivesLiveWorldLight(
            receivesSun: false, boxMin, boxMax,
            [new DecorRoomLight.LiveWorldLight(new Vector3(300f, 64f, 64f), 100f)]));
        Assert.False(DecorRoomLight.MaterialReceivesLiveWorldLight(
            receivesSun: false, boxMin, boxMax,
            [new DecorRoomLight.LiveWorldLight(new Vector3(64f, 64f, 64f), 0f)]));

        // Spotlight aiming toward +X excludes a room strictly behind its origin (-X), but includes one in front.
        var spotFacingPlusX = new DecorRoomLight.LiveWorldLight(
            CenterQuake: new Vector3(200f, 64f, 64f),
            Range: 256f,
            SpotDirQuake: Vector3.UnitX);
        Assert.False(DecorRoomLight.MaterialReceivesLiveWorldLight(
            receivesSun: false, boxMin, boxMax, [spotFacingPlusX]));

        var spotFacingMinusX = spotFacingPlusX with { SpotDirQuake = -Vector3.UnitX };
        Assert.True(DecorRoomLight.MaterialReceivesLiveWorldLight(
            receivesSun: false, boxMin, boxMax, [spotFacingMinusX]));
    }

    [Fact]
    public void LegacyRuntimeLightBudget_CapsDynamicAndWorldLightsWithoutRestrictingEditor()
    {
        const uint worldLayers = (1u << 1) | (1u << 12);

        // Runtime Legacy clamps requested preview budgets to LegacyRuntimeMaxDynamicLights (8).
        Assert.Equal(DecorRoomLight.LegacyRuntimeMaxDynamicLights,
            DecorRoomLight.ResolveLegacyDynamicLightBudget(24, editable: false));
        Assert.Equal(5, DecorRoomLight.ResolveLegacyDynamicLightBudget(5, editable: false));
        Assert.Equal(0, DecorRoomLight.ResolveLegacyDynamicLightBudget(-2, editable: false));

        // Editor preview stays uncapped so mappers see the requested interactive budget.
        Assert.Equal(24, DecorRoomLight.ResolveLegacyDynamicLightBudget(24, editable: true));

        // First LegacyRuntimeMaxWorldLights (4) illuminate world + actors; excess Legacy runtime lights exclude world layers.
        for (int i = 0; i < DecorRoomLight.LegacyRuntimeMaxWorldLights; i++)
            Assert.Equal(0xFFFFFu, DecorRoomLight.ResolveDynamicLightCullMask(false, false, false, i, worldLayers));
        Assert.Equal(0xFFFFFu & ~worldLayers,
            DecorRoomLight.ResolveDynamicLightCullMask(false, false, false, DecorRoomLight.LegacyRuntimeMaxWorldLights, worldLayers));
        // Editor Legacy keeps all lights world-affecting; Enhanced only allows shadowed lights on world layers.
        Assert.Equal(0xFFFFFu, DecorRoomLight.ResolveDynamicLightCullMask(false, false, true, 10, worldLayers));
        Assert.Equal(0xFFFFFu, DecorRoomLight.ResolveDynamicLightCullMask(true, true, false, 10, worldLayers));
        Assert.Equal(0xFFFFFu & ~worldLayers, DecorRoomLight.ResolveDynamicLightCullMask(true, false, false, 0, worldLayers));
    }

    [Fact]
    public void S24_S25_S27_RuntimeWiring_RemainsIntact()
    {
        string repoRoot = TestPaths.RepoRoot;
        string lightingSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "DecorRenderer.Lighting.cs"));
        string rendererSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "DecorRenderer.cs"));
        string scatterSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "decor", "DecorRenderer.Scatter.cs"));
        string netGameSrc = File.ReadAllText(Path.Combine(repoRoot, "game", "net", "NetGame.cs"));

        // S24-A: LightSurface folds baked_light on out-of-range Balanced runtime materials via DecorRoomLight.
        Assert.Contains("DecorRoomLight.MaterialReceivesLiveWorldLight(", lightingSrc, StringComparison.Ordinal);
        Assert.Contains("var kitMatKey = (first.MaterialKey, groupSunlit, cellX, cellY, cellZ);", rendererSrc, StringComparison.Ordinal);

        // S27-A: Legacy runtime caps live lights, puts meshes on WorldLayerMask, and uses ResolveDynamicLightCullMask.
        Assert.Contains("DecorRoomLight.ResolveLegacyDynamicLightBudget(", rendererSrc, StringComparison.Ordinal);
        Assert.Contains("DecorRoomLight.ResolveDynamicLightCullMask(", rendererSrc, StringComparison.Ordinal);
        Assert.Contains("if (Enhanced || !_editable) instance.Layers = EditorLighting.WorldLayerMask;", scatterSrc, StringComparison.Ordinal);

        // S25-A: Pure --connect clients must not overwrite decorated theme fog with pre-decoration ClientInit ServerFog.
        Assert.Contains("internal bool OwnsThemeAtmosphere =>", rendererSrc, StringComparison.Ordinal);
        int fogStart = netGameSrc.IndexOf("private void ApplyServerMapFog()", StringComparison.Ordinal);
        int fogEnd = netGameSrc.IndexOf("private void ConfigureRadarMap(", fogStart, StringComparison.Ordinal);
        string fogBody = netGameSrc[fogStart..fogEnd];
        Assert.Contains("VmapRuntimeDecorRenderer", fogBody, StringComparison.Ordinal);
        Assert.Contains("OwnsThemeAtmosphere: true", fogBody, StringComparison.Ordinal);
    }

    [Fact]
    public void S30_DecorReview_FinalizerTimeoutStartsAfterLibraryRelease()
    {
        string reviewSrc = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "decor", "DecorReview.cs"));
        int shutdownStart = reviewSrc.IndexOf("private async Task ShutdownReview()", StringComparison.Ordinal);
        int shutdownEnd = reviewSrc.IndexOf("public override void _ExitTree()", shutdownStart, StringComparison.Ordinal);
        Assert.True(shutdownStart >= 0 && shutdownEnd > shutdownStart);
        string body = reviewSrc[shutdownStart..shutdownEnd];

        int releaseIdx = body.IndexOf("DecorRenderer.ReleaseReviewLibrary();", StringComparison.Ordinal);
        int timerIdx = body.IndexOf("var finalizerWait = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal);
        int drainIdx = body.IndexOf("Task.Run(GC.WaitForPendingFinalizers)", StringComparison.Ordinal);
        Assert.True(releaseIdx >= 0 && timerIdx > releaseIdx && drainIdx > timerIdx,
            "finalizerWait stopwatch must start after ReleaseReviewLibrary() and before WaitForPendingFinalizers.");
        Assert.Contains("if (finalizerWait.Elapsed.TotalSeconds > 20)", body, StringComparison.Ordinal);
        Assert.DoesNotContain("if (_shutdown.Elapsed.TotalSeconds > 20)", body, StringComparison.Ordinal);
    }
}
