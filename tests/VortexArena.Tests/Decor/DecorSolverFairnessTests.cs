using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests.Decor;

/// <summary>
/// Comprehensive test suite for Phase 4 D13 (Deterministic Decoration Solver, Freeze Ops, P6 Cache Codec)
/// and D14 (Fairness Checker), including an end-to-end smoke pass across all 41 shipped <c>.vtheme</c> packs.
/// </summary>
public sealed class DecorSolverFairnessTests
{
    private const int Q3ContentsSolid = 0x00000001;
    private const int Q3ContentsTranslucent = 0x20000000;

    private readonly ITestOutputHelper _output;

    public DecorSolverFairnessTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string ShippedThemesDir
    {
        get
        {
            Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
            return Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes");
        }
    }

    internal static DecorThemeCatalog LoadShippedCatalog()
    {
        DecorThemeCatalog catalog = DecorThemeCatalog.LoadFromDirectories([ShippedThemesDir]);
        Assert.Empty(catalog.LoadErrors);
        Assert.Equal(41, catalog.Packs.Count);
        return catalog;
    }

    // =============================================================================================
    //  Multi-Room Test Map Builder (Hall + Doorway + Side Room + Window + Pillars + Stairs + Alcove)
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

        Face(new Vector3(1, 0, 0), max.X);
        Face(new Vector3(-1, 0, 0), -min.X);
        Face(new Vector3(0, 1, 0), max.Y);
        Face(new Vector3(0, -1, 0), -min.Y);
        Face(new Vector3(0, 0, 1), max.Z);
        Face(new Vector3(0, 0, -1), -min.Z);
        b.IsToolBrush = b.ClassifyToolBrush();
        return b;
    }

    private static VmapEntity MakePointEntity(int id, string className, Vector3 origin, Dictionary<string, string>? extra = null)
    {
        var e = new VmapEntity { Id = id, ClassName = className };
        e.Fields["classname"] = className;
        e.SetOrigin(origin);
        if (extra is not null)
        {
            foreach (KeyValuePair<string, string> kv in extra)
                e.Fields[kv.Key] = kv.Value;
        }
        return e;
    }

    private static void AddWallWithOpeningX(
        VmapDocument doc,
        float x0, float x1,
        float yMin, float yMax,
        float zMin, float zMax,
        float openY0, float openY1,
        float openZ0, float openZ1,
        string? fillMaterial = null,
        int fillContentFlags = Q3ContentsSolid)
    {
        if (openY0 > yMin)
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, yMin, zMin), new Vector3(x1, openY0, zMax)));
        if (openY1 < yMax)
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, openY1, zMin), new Vector3(x1, yMax, zMax)));
        if (openZ0 > zMin)
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, openY0, zMin), new Vector3(x1, openY1, openZ0)));
        if (openZ1 < zMax)
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, openY0, openZ1), new Vector3(x1, openY1, zMax)));

        if (!string.IsNullOrEmpty(fillMaterial))
        {
            float midX = (x0 + x1) * 0.5f;
            doc.Brushes.Add(MakeBox(doc.NextBrushId(),
                new Vector3(midX - 4f, openY0, openZ0),
                new Vector3(midX + 4f, openY1, openZ1),
                fillMaterial,
                contentFlags: fillContentFlags));
        }
    }

    /// <summary>
    /// Build a realistic multi-room arena map featuring:
    /// - Room A (Main Hall): X in [0, 512], Y in [0, 448], Z in [0, 256], with 2 pillars, 4-step stairs, spawn &amp; weapon
    /// - Doorway connecting Room A and Room B along X in [512, 544], Y in [160, 288], Z in [0, 128]
    /// - Room B (East Hall): X in [544, 960], Y in [0, 448], Z in [0, 256], with a glass window on the east wall &amp; spawn
    /// - Small recessed Alcove off Room A's south side: X in [192, 320], Y in [-128, 0], Z in [0, 160]
    /// </summary>
    internal static VmapDocument BuildMultiRoomArena(bool includeAuthoredLight = false)
    {
        const float wall = 32f;
        var doc = new VmapDocument { Manifest = new VmapManifest { Name = "test_decor_arena" } };
        doc.Entities.Add(new VmapEntity { Id = 1, ClassName = "worldspawn" });

        // Room A floor & ceiling
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-wall, -128f - wall, -wall), new Vector3(960f + wall, 448f + wall, 0f), "textures/trak5x/base/base_base1b"));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-wall, -wall, 256f), new Vector3(960f + wall, 448f + wall, 256f + wall), "textures/trak5x/base/base_base1c"));

        // West exterior wall of Room A (X = 0)
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-wall, 0f, 0f), new Vector3(0f, 448f, 256f)));
        // North exterior wall spanning both rooms (Y = 448)
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-wall, 448f, 0f), new Vector3(960f + wall, 448f + wall, 256f)));

        // South wall of Room A with opening into recessed alcove (X in [192, 320])
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(-wall, -wall, 0f), new Vector3(192f, 0f, 256f)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(320f, -wall, 0f), new Vector3(960f + wall, 0f, 256f)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(192f, -wall, 160f), new Vector3(320f, 0f, 256f)));

        // Alcove enclosure walls & ceiling (X in [192, 320], Y in [-128, 0], Z in [0, 160])
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(192f - wall, -128f - wall, 0f), new Vector3(192f, 0f, 160f)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(320f, -128f - wall, 0f), new Vector3(320f + wall, 0f, 160f)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(192f - wall, -128f - wall, 0f), new Vector3(320f + wall, -128f, 160f)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(192f - wall, -128f - wall, 160f), new Vector3(320f + wall, 0f, 160f + wall)));

        // Dividing wall between Room A and Room B with 128x128 doorway
        AddWallWithOpeningX(doc, 512f, 544f, 0f, 448f, 0f, 256f, 160f, 288f, 0f, 128f);

        // East exterior wall of Room B with glass window (Y in [160, 288], Z in [64, 192])
        AddWallWithOpeningX(doc, 960f, 992f, 0f, 448f, 0f, 256f, 160f, 288f, 64f, 192f,
            fillMaterial: "textures/glassx/base/hexglass",
            fillContentFlags: Q3ContentsSolid | Q3ContentsTranslucent);

        // Two freestanding pillars in Room A
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(160f, 128f, 0f), new Vector3(208f, 176f, 256f)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(160f, 272f, 0f), new Vector3(208f, 320f, 256f)));

        // Four-step stair flight in Room A near north-east corner rising along +X
        for (int s = 0; s < 4; s++)
        {
            float sx0 = 336f + s * 24f;
            float sz1 = (s + 1) * 16f;
            doc.Brushes.Add(MakeBox(doc.NextBrushId(),
                new Vector3(sx0, 352f, 0f),
                new Vector3(sx0 + 24f, 432f, sz1),
                "textures/trak5x/base/base_base1b"));
        }

        // Gameplay entities: spawns, weapon pickup, jump pad
        doc.Entities.Add(MakePointEntity(doc.NextEntityId(), "info_player_deathmatch", new Vector3(80f, 224f, 32f)));
        doc.Entities.Add(MakePointEntity(doc.NextEntityId(), "info_player_deathmatch", new Vector3(760f, 224f, 32f)));
        doc.Entities.Add(MakePointEntity(doc.NextEntityId(), "weapon_rocketlauncher", new Vector3(360f, 144f, 24f)));
        doc.Entities.Add(MakePointEntity(doc.NextEntityId(), "item_armor_big", new Vector3(680f, 112f, 24f)));

        if (includeAuthoredLight)
        {
            doc.Entities.Add(MakePointEntity(doc.NextEntityId(), "light", new Vector3(256f, 224f, 180f),
                new Dictionary<string, string> { ["light"] = "420" }));
            doc.Entities.Add(MakePointEntity(doc.NextEntityId(), "light", new Vector3(740f, 224f, 180f),
                new Dictionary<string, string> { ["light"] = "420" }));
        }

        return doc;
    }

    // =============================================================================================
    //  1. Cross-Run Determinism Test (Byte-Identical SHA-256 SolutionFingerprint)
    // =============================================================================================

    [Fact]
    public void Solve_IsByteIdenticalAcrossRepeatedIndependentRuns()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack cathedral));

        VmapDocument doc1 = BuildMultiRoomArena();
        doc1.Decor.Recipe.ThemeId = "cathedral";
        doc1.Decor.Recipe.VariantId = "sanctified";
        doc1.Decor.Recipe.Seed = 42;
        doc1.Decor.Recipe.Detail = 0.85f;
        doc1.Decor.Recipe.Wear = 0.45f;
        doc1.Decor.Recipe.Clutter = 0.65f;
        doc1.Decor.Recipe.Greenery = 0.55f;

        VmapDocument doc2 = BuildMultiRoomArena();
        doc2.Decor.Recipe.CopyFrom(doc1.Decor.Recipe);

        InterpretedMap map1 = MapInterpreter.Interpret(doc1);
        InterpretedMap map2 = MapInterpreter.Interpret(doc2);

        DecorSolution sol1 = DecorSolver.Solve(doc1, map1, cathedral);
        DecorSolution sol2 = DecorSolver.Solve(doc2, map2, cathedral);

        Assert.NotEmpty(sol1.Pieces);
        Assert.NotEmpty(sol1.Surfaces);
        Assert.NotEmpty(sol1.Lights);
        Assert.True(sol1.Fairness.Passed);
        Assert.Equal(sol1.SolutionFingerprint, sol2.SolutionFingerprint);
        Assert.Equal(sol1.Pieces.Count, sol2.Pieces.Count);

        for (int i = 0; i < sol1.Pieces.Count; i++)
        {
            Assert.Equal(sol1.Pieces[i].PieceId, sol2.Pieces[i].PieceId);
            Assert.Equal(sol1.Pieces[i].Mesh.ComputeGeometryHash(), sol2.Pieces[i].Mesh.ComputeGeometryHash());
        }
    }

    // =============================================================================================
    //  2. Permanent Semantic PieceId Stability Across Seed Re-Rolls AND Style Switches
    // =============================================================================================

    [Fact]
    public void PieceOverrides_PinSwapRemove_SurviveSeedRerollAndStyleSwitch()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack cathedral));
        Assert.True(catalog.TryGetById("installation", out DecorThemePack installation));

        VmapDocument doc = BuildMultiRoomArena();
        InterpretedMap map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, map);

        doc.Decor.Recipe.ThemeId = "cathedral";
        doc.Decor.Recipe.Seed = 1;
        doc.Decor.Recipe.Detail = 1.0f;
        doc.Decor.Recipe.Clutter = 0.8f;

        DecorSolution initial = DecorSolver.Solve(doc, map, cathedral, fields: fields);

        // Pick one doorway arch to Pin + Swap, and one wall skirting sweep to Remove.
        DecorSolvedPiece doorwayPiece = Assert.Single(initial.Pieces.Where(p => p.TargetClass == DecorTargetClass.Doorway).Take(1));
        DecorSolvedPiece skirtingPiece = Assert.Single(initial.Pieces.Where(p => p.TargetClass == DecorTargetClass.WallFoot).Take(1));

        // Every generated piece must have a parseable permanent semantic anchor ID (never a sequential counter).
        foreach (DecorSolvedPiece p in initial.Pieces)
        {
            Assert.StartsWith($"room:{p.RoomId}:", p.PieceId);
            Assert.True(DecorPieceAnchorId.TryParse(p.PieceId, out DecorPieceAnchorId parsed), $"Failed to parse PieceId '{p.PieceId}'");
            Assert.Equal(p.RoomId, parsed.RoomId);
        }

        doc.Decor.Recipe.PieceOverrides.Add(new DecorPieceOverride
        {
            PieceId = doorwayPiece.PieceId,
            Pinned = true,
            SwapModuleOrPropId = "round_arch",
        });
        doc.Decor.Recipe.PieceOverrides.Add(new DecorPieceOverride
        {
            PieceId = skirtingPiece.PieceId,
            Removed = true,
        });

        // A. Seed re-roll + drop Detail to 0.05 (so non-pinned pieces drop out, but pinned doorway survives!).
        doc.Decor.Recipe.Seed = 98765;
        doc.Decor.Recipe.Detail = 0.05f;
        DecorSolution rerolled = DecorSolver.Solve(doc, map, cathedral, fields: fields);

        DecorSolvedPiece? rerolledDoor = rerolled.Pieces.FirstOrDefault(p => p.PieceId == doorwayPiece.PieceId);
        Assert.NotNull(rerolledDoor);
        Assert.True(rerolledDoor!.IsPinned);
        Assert.True(rerolledDoor.IsUserSwapped);
        Assert.Equal("round_arch", rerolledDoor.ProfileOrModuleId);
        Assert.DoesNotContain(rerolled.Pieces, p => p.PieceId == skirtingPiece.PieceId);
        Assert.Empty(rerolled.OrphanedOverrides);

        // B. Style switch: Cathedral -> Installation!
        // Doorway rule in Installation uses tech_bulkhead_frame, WallFoot uses skirting_bevel.
        // Because matching uses structural AnchorKey across styles, the pin+swap on the doorway and
        // the removal on the wall skirting BOTH survive the style switch with zero orphaned overrides!
        doc.Decor.Recipe.ThemeId = "installation";
        doc.Decor.Recipe.Detail = 1.0f;
        DecorSolution switched = DecorSolver.Solve(doc, map, installation, fields: fields);

        DecorSolvedPiece? switchedDoor = switched.Pieces.FirstOrDefault(p => p.AnchorKey == doorwayPiece.AnchorKey);
        Assert.NotNull(switchedDoor);
        Assert.True(switchedDoor!.IsPinned);
        Assert.True(switchedDoor.IsUserSwapped);
        Assert.Equal("round_arch", switchedDoor.ProfileOrModuleId);
        Assert.DoesNotContain(switched.Pieces, p => p.AnchorKey == skirtingPiece.AnchorKey);
        Assert.Empty(switched.OrphanedOverrides);
    }

    [Theory]
    [InlineData(.05f)]
    [InlineData(0f)]
    public void PieceOverrides_OnMouldings_SurviveWhenTheDialDropsTheWholeCircuit(float detail)
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack theme));
        VmapDocument doc = BuildMultiRoomArena();
        InterpretedMap map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, map);
        doc.Decor.Recipe.ThemeId = "cathedral";
        doc.Decor.Recipe.Seed = 1;
        doc.Decor.Recipe.Detail = 1;
        var mouldings = DecorSolver.Solve(doc, map, theme, fields: fields).Pieces
            .Where(p => p.Trim != null).ToArray();
        Assert.True(mouldings.Length > 8);

        // Pin every third length and remove the others.
        for (int i = 0; i < mouldings.Length; i++)
            doc.Decor.Recipe.PieceOverrides.Add(new DecorPieceOverride { PieceId = mouldings[i].PieceId, Pinned = i % 3 == 0, Removed = i % 3 != 0 });
        doc.Decor.Recipe.Seed = 98765;
        doc.Decor.Recipe.Detail = detail;
        DecorSolution sparse = DecorSolver.Solve(doc, map, theme, fields: fields);

        Assert.Empty(sparse.OrphanedOverrides);
        for (int i = 0; i < mouldings.Length; i++)
            Assert.Equal(i % 3 == 0, sparse.Pieces.Any(p => p.PieceId == mouldings[i].PieceId && p.IsPinned));
    }

    // =============================================================================================
    //  3. Per-Room Incremental SolveRoom Preserves Untouched Rooms Identically
    // =============================================================================================

    [Fact]
    public void SolveRoom_UpdatesOnlyTargetRoomAndPreservesUntouchedRoomsIdentically()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack cathedral));
        Assert.True(catalog.TryGetById("foundry", out DecorThemePack foundry));

        VmapDocument doc = BuildMultiRoomArena();
        InterpretedMap map = MapInterpreter.Interpret(doc);
        Assert.True(map.Rooms.Count >= 2, $"Expected at least 2 rooms, got {map.Rooms.Count}.");

        var fields = new DecorFieldSampler(doc, map);
        doc.Decor.Recipe.ThemeId = "cathedral";
        doc.Decor.Recipe.Detail = 0.8f;
        doc.Decor.Recipe.Clutter = 0.6f;

        // The bounced light of the usual path crosses from room to room. The test after this one covers that.
        doc.Worldspawn()!.Fields[VortexArena.Formats.Lighting.MapLighting.Key] = "legacy";

        DecorSolution baseline = DecorSolver.Solve(doc, map, cathedral, fields: fields, themeCatalog: catalog, keepEditable: true);

        int room1Id = map.Rooms[0].Id;
        int room2Id = map.Rooms[1].Id;
        string room2Key = map.Rooms[1].Key;

        // Change ONLY Room 2 to Foundry with hidden props and custom seed.
        doc.Decor.Recipe.RoomOverrides.Add(new DecorRoomOverride
        {
            RoomKey = room2Key,
            ThemeId = foundry.Id,
            Seed = 555,
            Detail = 0.9f,
            Clutter = 0.0f,
        });

        DecorSolution incremental = DecorSolver.SolveRoom(
            doc, map, room2Id, cathedral, existing: baseline, fields: fields, themeCatalog: catalog, keepEditable: true);

        Assert.True(incremental.Fairness.Passed);
        Assert.NotEqual(baseline.SolutionFingerprint, incremental.SolutionFingerprint);

        // Untouched Room 1 must have byte-identical pieces, meshes, surfaces, and lights.
        var baseRoom1Pieces = baseline.Pieces.Where(p => p.RoomId == room1Id).ToList();
        var incRoom1Pieces = incremental.Pieces.Where(p => p.RoomId == room1Id).ToList();
        Assert.Equal(baseRoom1Pieces.Count, incRoom1Pieces.Count);
        for (int i = 0; i < baseRoom1Pieces.Count; i++)
        {
            Assert.Equal(baseRoom1Pieces[i].PieceId, incRoom1Pieces[i].PieceId);
            Assert.Equal(baseRoom1Pieces[i].Mesh.ComputeGeometryHash(), incRoom1Pieces[i].Mesh.ComputeGeometryHash());
        }

        var baseRoom1Surfs = baseline.Surfaces.Where(s => s.RoomId == room1Id).ToList();
        var incRoom1Surfs = incremental.Surfaces.Where(s => s.RoomId == room1Id).ToList();
        Assert.Equal(baseRoom1Surfs.Count, incRoom1Surfs.Count);
        for (int i = 0; i < baseRoom1Surfs.Count; i++)
            Assert.Equal(baseRoom1Surfs[i].ResolvedMaterial.BaseTexture, incRoom1Surfs[i].ResolvedMaterial.BaseTexture);

        // Target Room 2 must reflect the Foundry theme materials/pieces.
        var incRoom2Surfs = incremental.Surfaces.Where(s => s.RoomId == room2Id).ToList();
        var baseRoom2Surfs = baseline.Surfaces.Where(s => s.RoomId == room2Id).ToList();
        Assert.NotEmpty(incRoom2Surfs);
        Assert.True(
            incRoom2Surfs.Where((s, idx) =>
                s.ResolvedMaterial.BaseTexture != baseRoom2Surfs[idx].ResolvedMaterial.BaseTexture
                || s.EffectiveGrade != baseRoom2Surfs[idx].EffectiveGrade).Any(),
            "Expected Room 2 surfaces to reflect the overridden Foundry theme.");
    }

    [Fact]
    public void SolveRoom_InBouncedLightMatchesAFullSolve()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("stone_keep", out DecorThemePack keep));
        VmapDocument doc = BuildMultiRoomArena();
        InterpretedMap map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, map);
        doc.Worldspawn()!.Fields[VortexArena.Formats.Lighting.MapLighting.Key] = "enhanced 24 8 6 2 1";
        DecorSolution Full() => DecorSolver.Solve(doc, map, keep, fields: fields, themeCatalog: catalog, keepEditable: true);
        DecorSolution baseline = Full();
        var before = baseline.Surfaces.Select(s => (byte[])s.LightingRgba!.Clone()).ToList();

        // A room that did not change comes out as it was.
        foreach (var room in map.Rooms)
            Same(baseline, DecorSolver.SolveRoom(doc, map, room.Id, keep, existing: baseline, fields: fields, themeCatalog: catalog, keepEditable: true), 4);

        // And an edited one as a solve of the whole map would have it, also a second time from the result.
        var edited = baseline;
        foreach (float brightness in new[] { .5f, 1.4f })
        {
            doc.Decor.Recipe.RoomOverrides.Clear();
            doc.Decor.Recipe.RoomOverrides.Add(new DecorRoomOverride { RoomKey = map.Rooms[1].Key, Clutter = 0, Brightness = brightness });
            edited = DecorSolver.SolveRoom(doc, map, map.Rooms[1].Id, keep, existing: edited, fields: fields, themeCatalog: catalog, keepEditable: true);
            Same(Full(), edited, 8);
        }

        // The light still on show may not change under the renderer.
        for (int i = 0; i < before.Count; i++) Assert.Equal(before[i], baseline.Surfaces[i].LightingRgba);

        static void Same(DecorSolution whole, DecorSolution one, int tolerance)
        {
            Assert.Equal(whole.Pieces.Select(p => (p.PieceId, p.Mesh.ComputeGeometryHash())), one.Pieces.Select(p => (p.PieceId, p.Mesh.ComputeGeometryHash())));
            string[] Lamps(DecorSolution s) => [.. s.Lights.Select(l => $"{l.LightId} {l.Position} {l.Intensity} {l.Radius}")];
            Assert.Empty(Lamps(whole).Except(Lamps(one)).Select(l => "- " + l).Concat(Lamps(one).Except(Lamps(whole)).Select(l => "+ " + l)));
            foreach (var (a, b) in whole.Surfaces.Zip(one.Surfaces))
            {
                Assert.Equal(a.SurfaceRunId, b.SurfaceRunId);
                Assert.Equal(a.LightingRgba!.Length, b.LightingRgba!.Length);
                Assert.True(a.LightingRgba.Zip(b.LightingRgba).All(c => Math.Abs(c.First - c.Second) <= tolerance), $"Light differs on surface {a.SurfaceRunId}.");
            }
        }
    }

    // =============================================================================================
    //  4. Orphaned Override Detection
    // =============================================================================================

    [Fact]
    public void Solve_DetectsOrphanedOverridesWhenAnchorNoLongerExists()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack cathedral));

        VmapDocument doc = BuildMultiRoomArena();
        InterpretedMap map = MapInterpreter.Interpret(doc);

        const string vanishedId = "room:99:pillar:42:pillar_fluted_collar";
        doc.Decor.Recipe.PieceOverrides.Add(new DecorPieceOverride
        {
            PieceId = vanishedId,
            Pinned = true,
            SwapModuleOrPropId = "pillar_plinth_cap",
        });

        DecorSolution sol = DecorSolver.Solve(doc, map, cathedral);
        DecorOrphanedOverride orphan = Assert.Single(sol.OrphanedOverrides);
        Assert.Equal(vanishedId, orphan.PieceId);
        Assert.True(orphan.Override.Pinned);
        Assert.Equal("pillar_plinth_cap", orphan.Override.SwapModuleOrPropId);
        Assert.Contains(vanishedId, orphan.Reason);
    }

    // =============================================================================================
    //  5. All 6 Dials, Painted NoDecoration Mask, and Keep Switches
    // =============================================================================================

    [Fact]
    public void Solve_AllSixDialsAndNoDecorationMaskVisiblyAlterOutput()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("jungle_ruin", out DecorThemePack jungle));
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack cathedral));

        VmapDocument doc = BuildMultiRoomArena();
        InterpretedMap map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, map);

        // 1) Detail dial: 0.0 -> 1.0
        var lowDetailRecipe = new DecorRecipeState { ThemeId = "cathedral", Detail = 0f, Clutter = 0f, Greenery = 0f };
        var highDetailRecipe = new DecorRecipeState { ThemeId = "cathedral", Detail = 1f, Clutter = 0f, Greenery = 0f };
        DecorSolution solLowDetail = DecorSolver.Solve(doc, map, cathedral, lowDetailRecipe, fields);
        DecorSolution solHighDetail = DecorSolver.Solve(doc, map, cathedral, highDetailRecipe, fields);
        Assert.True(solHighDetail.Pieces.Count > solLowDetail.Pieces.Count,
            $"Expected Detail=1 ({solHighDetail.Pieces.Count}) > Detail=0 ({solLowDetail.Pieces.Count}).");

        // 2) Wear dial: 0.0 -> 1.0 increases R/G weathering bytes on surface blend masks
        var lowWearRecipe = new DecorRecipeState { ThemeId = "cathedral", Detail = 0.5f, Wear = 0f, Greenery = 0f };
        var highWearRecipe = new DecorRecipeState { ThemeId = "cathedral", Detail = 0.5f, Wear = 1f, Greenery = 0f };
        DecorSolution solLowWear = DecorSolver.Solve(doc, map, cathedral, lowWearRecipe, fields);
        DecorSolution solHighWear = DecorSolver.Solve(doc, map, cathedral, highWearRecipe, fields);
        long lowWearSum = SumMaskChannels(solLowWear.Surfaces, 0, 1);
        long highWearSum = SumMaskChannels(solHighWear.Surfaces, 0, 1);
        Assert.True(highWearSum > lowWearSum, $"Expected Wear=1 mask sum ({highWearSum}) > Wear=0 ({lowWearSum}).");

        // 3) Clutter dial: 0.0 -> 1.0 adds clutter props
        var lowClutterRecipe = new DecorRecipeState { ThemeId = "cathedral", Detail = 0.5f, Clutter = 0f, Greenery = 0f };
        var highClutterRecipe = new DecorRecipeState { ThemeId = "cathedral", Detail = 0.5f, Clutter = 1f, Greenery = 0f };
        DecorSolution solLowClutter = DecorSolver.Solve(doc, map, cathedral, lowClutterRecipe, fields);
        DecorSolution solHighClutter = DecorSolver.Solve(doc, map, cathedral, highClutterRecipe, fields);
        int lowProps = solLowClutter.Pieces.Count(p => p.LayerKind == DecorKitRuleKind.Prop);
        int highProps = solHighClutter.Pieces.Count(p => p.LayerKind == DecorKitRuleKind.Prop);
        Assert.True(highProps > lowProps, $"Expected Clutter=1 props ({highProps}) > Clutter=0 ({lowProps}).");

        // 4) Greenery dial: 0.0 -> 1.0 adds foliage clusters & increases mask A channel
        var lowGreenRecipe = new DecorRecipeState { ThemeId = "jungle_ruin", Detail = 0.5f, Greenery = 0f };
        var highGreenRecipe = new DecorRecipeState { ThemeId = "jungle_ruin", Detail = 0.5f, Greenery = 1f };
        DecorSolution solLowGreen = DecorSolver.Solve(doc, map, jungle, lowGreenRecipe, fields);
        DecorSolution solHighGreen = DecorSolver.Solve(doc, map, jungle, highGreenRecipe, fields);
        int lowFoliage = solLowGreen.Pieces.Count(p => p.LayerKind == DecorKitRuleKind.FoliageCluster);
        int highFoliage = solHighGreen.Pieces.Count(p => p.LayerKind == DecorKitRuleKind.FoliageCluster);
        Assert.Equal(0, lowFoliage);
        Assert.True(highFoliage > 0, "Expected Greenery=1 on jungle_ruin to emit foliage clusters.");
        Assert.True(SumMaskChannels(solHighGreen.Surfaces, 3) > SumMaskChannels(solLowGreen.Surfaces, 3));

        // 5) LightWarmth dial: -1.0 (cool) vs +1.0 (warm) shifts fixture light R/B ratio
        var coolRecipe = new DecorRecipeState { ThemeId = "cathedral", Detail = 1f, LightWarmth = -1f, Brightness = 1f };
        var warmRecipe = new DecorRecipeState { ThemeId = "cathedral", Detail = 1f, LightWarmth = 1f, Brightness = 1f };
        DecorSolution solCool = DecorSolver.Solve(doc, map, cathedral, coolRecipe, fields);
        DecorSolution solWarm = DecorSolver.Solve(doc, map, cathedral, warmRecipe, fields);
        DecorSolvedLight coolLight = solCool.Lights.First(l => l.SourceKind == DecorLightSourceKind.Fixture);
        DecorSolvedLight warmLight = Assert.Single(solWarm.Lights, l => l.LightId == coolLight.LightId);
        Assert.True(warmLight.Color.X / MathF.Max(0.01f, warmLight.Color.Z) > coolLight.Color.X / MathF.Max(0.01f, coolLight.Color.Z));

        // 6) Brightness dial: 0.4 vs 1.8 scales light intensity
        var dimRecipe = new DecorRecipeState { ThemeId = "cathedral", Detail = 1f, Brightness = 0.4f };
        var brightRecipe = new DecorRecipeState { ThemeId = "cathedral", Detail = 1f, Brightness = 1.8f };
        DecorSolution solDim = DecorSolver.Solve(doc, map, cathedral, dimRecipe, fields);
        DecorSolution solBright = DecorSolver.Solve(doc, map, cathedral, brightRecipe, fields);
        DecorSolvedLight dimL = solDim.Lights.First(l => l.SourceKind == DecorLightSourceKind.Fixture);
        DecorSolvedLight brightL = Assert.Single(solBright.Lights, l => l.LightId == dimL.LightId);
        Assert.True(brightL.Intensity > dimL.Intensity * 2f);

        // 7) NoDecoration painted mask suppresses pieces in its radius
        var maskedRecipe = highDetailRecipe.Clone();
        maskedRecipe.PaintedMasks.Add(new DecorPaintedMaskChannel
        {
            TargetKey = "world",
            Channel = "NoDecoration",
            Center = new Vector3(256f, 224f, 128f),
            Radius = 400f,
            Strength = 1.0f,
        });
        DecorSolution solMasked = DecorSolver.Solve(doc, map, cathedral, maskedRecipe, fields);
        Assert.True(solMasked.Pieces.Count < solHighDetail.Pieces.Count,
            $"Expected NoDecoration mask to suppress pieces ({solMasked.Pieces.Count} < {solHighDetail.Pieces.Count}).");

        // 8) KeepCustomTextures preserves authored map textures
        var keepTexRecipe = new DecorRecipeState { ThemeId = "cathedral", Detail = 0.6f, KeepCustomTextures = true };
        DecorSolution solKeepTex = DecorSolver.Solve(doc, map, cathedral, keepTexRecipe, fields);
        Assert.All(solKeepTex.Surfaces, s =>
        {
            Assert.True(s.PreservedCustomTexture);
            Assert.Equal(s.OriginalMaterial, s.ResolvedMaterial.BaseTexture);
        });

        // 9) KeepCustomLights suppresses theme fixture lights when authored map lights exist
        VmapDocument litDoc = BuildMultiRoomArena(includeAuthoredLight: true);
        InterpretedMap litMap = MapInterpreter.Interpret(litDoc);
        var keepLightsRecipe = new DecorRecipeState { ThemeId = "cathedral", Detail = 1f, KeepCustomLights = true };
        DecorSolution solKeepLights = DecorSolver.Solve(litDoc, litMap, cathedral, keepLightsRecipe);
        Assert.DoesNotContain(solKeepLights.Lights, l => l.SourceKind == DecorLightSourceKind.Fixture);
        Assert.True(solKeepLights.Fairness.Passed);
    }

    // =============================================================================================
    //  6. "Make it mine" Freeze Ops & Material Bake Ops (Atomic Undo / Redo)
    // =============================================================================================

    [Fact]
    public void FreezePieceOp_CreatesValidBrushesAndLightAndUndoesCleanly()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack cathedral));

        VmapDocument doc = BuildMultiRoomArena();
        InterpretedMap map = MapInterpreter.Interpret(doc);
        doc.Decor.Recipe.ThemeId = "cathedral";
        doc.Decor.Recipe.Detail = 1.0f;

        DecorSolution sol = DecorSolver.Solve(doc, map, cathedral);
        DecorSolvedPiece torchPiece = sol.Pieces.First(p => p.EmitsLight);
        DecorSolvedPiece doorPiece = sol.Pieces.First(p => p.TargetClass == DecorTargetClass.Doorway);

        var session = new VmapEditSession(doc);
        int brushCountBefore = doc.Brushes.Count;
        int entityCountBefore = doc.Entities.Count;
        int overrideCountBefore = doc.Decor.Recipe.PieceOverrides.Count;

        // Freeze emissive torch -> creates valid convex brush + light entity + Removed override in ONE op.
        FreezeDecorPieceOp freezeTorch = DecorFreezeOps.BuildFreezePieceOp(doc, torchPiece);
        Assert.True(session.Apply(freezeTorch));
        Assert.NotEmpty(freezeTorch.CreatedBrushIds);
        Assert.True(freezeTorch.CreatedLightEntityId > 0);
        Assert.Equal(brushCountBefore + freezeTorch.CreatedBrushIds.Count, doc.Brushes.Count);
        Assert.Equal(entityCountBefore + 1, doc.Entities.Count);

        foreach (int bid in freezeTorch.CreatedBrushIds)
        {
            VmapBrush? b = doc.FindBrush(bid);
            Assert.NotNull(b);
            Assert.True(VmapWinding.TryGetBounds(b!, out Vector3 lo, out Vector3 hi));
            Assert.True(hi.X > lo.X && hi.Y > lo.Y && hi.Z > lo.Z);
        }

        VmapEntity? createdLight = doc.FindEntity(freezeTorch.CreatedLightEntityId);
        Assert.NotNull(createdLight);
        Assert.Equal("light", createdLight!.ClassName);

        DecorPieceOverride? removedOv = doc.Decor.FindPieceOverride(torchPiece.PieceId);
        Assert.NotNull(removedOv);
        Assert.True(removedOv!.Removed);

        // Re-solve must NOT regenerate the frozen torch (no duplication!).
        DecorSolution afterFreeze = DecorSolver.Solve(doc, map, cathedral);
        Assert.DoesNotContain(afterFreeze.Pieces, p => p.PieceId == torchPiece.PieceId);

        // Undo restores exact prior state (brushes, entities, AND doc.Decor)!
        Assert.True(session.Undo());
        Assert.Equal(brushCountBefore, doc.Brushes.Count);
        Assert.Equal(entityCountBefore, doc.Entities.Count);
        Assert.Equal(overrideCountBefore, doc.Decor.Recipe.PieceOverrides.Count);
        Assert.Null(doc.Decor.FindPieceOverride(torchPiece.PieceId));

        // Redo re-applies atomically!
        Assert.True(session.Redo());
        Assert.Equal(brushCountBefore + freezeTorch.CreatedBrushIds.Count, doc.Brushes.Count);
        Assert.Equal(entityCountBefore + 1, doc.Entities.Count);
        Assert.True(doc.Decor.FindPieceOverride(torchPiece.PieceId)?.Removed == true);

        // Freeze doorway arch -> splits cleanly into 3 convex brushes (left jamb, right jamb, lintel).
        FreezeDecorPieceOp freezeDoor = DecorFreezeOps.BuildFreezePieceOp(doc, doorPiece);
        Assert.True(session.Apply(freezeDoor));
        Assert.Equal(3, freezeDoor.CreatedBrushIds.Count);
        foreach (int bid in freezeDoor.CreatedBrushIds)
            Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(bid)!, out _, out _));
    }

    [Fact]
    public void BakeMaterialsToMapOp_WritesFaceLayersAndBlendMapsAndUndoesCleanly()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack cathedral));

        VmapDocument doc = BuildMultiRoomArena();
        InterpretedMap map = MapInterpreter.Interpret(doc);
        doc.Decor.Recipe.ThemeId = "cathedral";
        doc.Decor.Recipe.Wear = 0.7f;
        doc.Decor.Recipe.Greenery = 0.6f;

        DecorSolution sol = DecorSolver.Solve(doc, map, cathedral);
        DecorSolvedSurface targetSurf = sol.Surfaces.First(s => s.BrushId > 0 && s.FaceIndex >= 0 && s.BlendMaskRgba is not null);
        string originalMat = doc.FindBrush(targetSurf.BrushId)!.Faces[targetSurf.FaceIndex].Material;

        var session = new VmapEditSession(doc);
        BakeDecorMaterialsOp bakeOp = DecorFreezeOps.BuildBakeMaterialsToMapOp(doc, sol);
        Assert.True(session.Apply(bakeOp));
        Assert.True(bakeOp.BakedFaceCount > 0);
        Assert.True(bakeOp.BakedBlendMapCount > 0);

        VmapFace bakedFace = doc.FindBrush(targetSurf.BrushId)!.Faces[targetSurf.FaceIndex];
        Assert.Equal(targetSurf.ResolvedMaterial.BaseTexture, bakedFace.Material);
        Assert.True(bakedFace.Layers.Count >= 1);
        Assert.True(bakedFace.BlendMapId > 0);
        Assert.NotNull(doc.FindBlendMap(bakedFace.BlendMapId));

        // Undo restores original face material and clears BlendMapId cleanly.
        Assert.True(session.Undo());
        VmapFace restoredFace = doc.FindBrush(targetSurf.BrushId)!.Faces[targetSurf.FaceIndex];
        Assert.Equal(originalMat, restoredFace.Material);
        Assert.Equal(0, restoredFace.BlendMapId);
    }

    // =============================================================================================
    //  7. DecorCacheCodec (VDEC1) Binary Round-Trip & VmapBakedCache Integration
    // =============================================================================================

    [Fact]
    public void DecorCacheCodec_RoundTripsThroughVmapBakedCacheWithIdenticalFingerprint()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack cathedral));

        VmapDocument doc = BuildMultiRoomArena();
        doc.Decor.Recipe.ThemeId = "cathedral";
        doc.Decor.Recipe.VariantId = "ruined";
        doc.Decor.Recipe.Seed = 77;
        doc.Decor.Recipe.Detail = 0.9f;
        doc.Decor.Recipe.Clutter = 0.7f;
        doc.Decor.Recipe.Greenery = 0.7f;
        doc.Decor.Recipe.PieceOverrides.Add(new DecorPieceOverride { PieceId = "room:88:pillar:9:pillar_plinth_cap", Pinned = true });

        InterpretedMap map = MapInterpreter.Interpret(doc);
        DecorSolution original = DecorSolver.Solve(doc, map, cathedral);

        byte[] encodedA = DecorCacheCodec.Encode(original);
        byte[] encodedB = DecorCacheCodec.Encode(original);
        Assert.Equal(encodedA, encodedB); // Byte-identical deterministic encoding!
        Assert.Equal("VDEC1"u8.ToArray(), encodedA[..5]);
        // Header = magic + version + decoded byte count. Reject dishonest bounds even
        // if a cache writer recomputes the checksum.
        int decodedSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(encodedA.AsSpan(9));
        Assert.True(encodedA.Length < decodedSize);
        foreach (int size in new[] { -1, int.MaxValue, decodedSize - 1, decodedSize + 1 })
        {
            byte[] invalid = encodedA.ToArray();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(invalid.AsSpan(9), size);
            System.Security.Cryptography.SHA256.HashData(invalid.AsSpan(..^32), invalid.AsSpan(^32..));
            Assert.False(DecorCacheCodec.TryDecode(invalid, out _, out _));
        }

        // Store inside Tier 2 VmapBakedCache under VmapBakedCache.DecorBlob and save/load on disk.
        string tempDir = Path.Combine(Path.GetTempPath(), "va-d13-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            string docHash = VmapBuildCache.ComputeDocumentHash(doc);
            var baked = new VmapBakedCache { DocumentHash = docHash, RecipeHash = original.ThemeContentHash };
            DecorCacheCodec.WriteToBakedCache(baked, original);
            VmapBuildCache.SaveBaked(tempDir, docHash, baked);

            Assert.True(VmapBuildCache.TryLoadBaked(tempDir, docHash, original.ThemeContentHash, out VmapBakedCache? loadedBaked, out string? missReason), missReason);
            Assert.True(DecorCacheCodec.TryReadFromBakedCache(loadedBaked!, out DecorSolution? decoded, out string? decodeErr), decodeErr);

            Assert.Equal(original.SolutionFingerprint, decoded!.SolutionFingerprint);
            Assert.Equal(original.ThemeId, decoded.ThemeId);
            Assert.Equal(original.VariantId, decoded.VariantId);
            Assert.Equal(original.Seed, decoded.Seed);
            Assert.Equal(original.Surfaces.Count, decoded.Surfaces.Count);
            Assert.Equal(original.Pieces.Count, decoded.Pieces.Count);
            Assert.Equal(original.Lights.Count, decoded.Lights.Count);
            Assert.Equal(original.OrphanedOverrides.Count, decoded.OrphanedOverrides.Count);
            Assert.Equal(original.Fairness.Passed, decoded.Fairness.Passed);
            Assert.Equal(original.Fairness.SummaryBadge, decoded.Fairness.SummaryBadge);

            for (int i = 0; i < original.Pieces.Count; i++)
                Assert.Equal(original.Pieces[i].Mesh.ComputeGeometryHash(), decoded.Pieces[i].Mesh.ComputeGeometryHash());

            // Corrupt 1 byte -> TryDecode must fail cleanly!
            byte[] corrupted = encodedA.ToArray();
            corrupted[corrupted.Length / 2] ^= 0xFF;
            Assert.False(DecorCacheCodec.TryDecode(corrupted, out _, out string? corruptErr));
            Assert.False(string.IsNullOrEmpty(corruptErr));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // =============================================================================================
    //  8. DecorFairnessChecker (D14) Adversarial Remediation Tests
    // =============================================================================================

    [Fact]
    public void FairnessChecker_CatchesAndRemediatesAllSixFairnessViolations()
    {
        VmapDocument doc = BuildMultiRoomArena();
        InterpretedMap map = MapInterpreter.Interpret(doc);

        InterpretedRoom room1 = map.Rooms[0];
        InterpretedFeature doorway = map.FeaturesOfKind(InterpretedFeatureKind.Doorway).First();
        InterpretedEntityAttachment spawn = map.Entities.First(e => e.Kind == GameplayEntityKind.Spawn);

        var pieces = new List<DecorSolvedPiece>();
        var lights = new List<DecorSolvedLight>();

        // 1) Violation: Low-height solid wall relief protruding 18u (> 8u touch-zone cap) at Z = 16..48
        Vector3 wallAnchor = new(0f, 100f, 16f);
        DecorMeshData deepSkirt = DecorKitGeometry.GenerateSweep(
            "skirting_heavy",
            new[] { new Vector3(0f, 60f, 16f), new Vector3(0f, 140f, 16f) },
            Vector3.UnitX,
            reliefDepth: 18f,
            height: 24f,
            materialName: "textures/stein1x/trim/trim_cement01");
        pieces.Add(new DecorSolvedPiece
        {
            PieceId = $"room:{room1.Id}:wallrun:1:foot:skirting_heavy",
            AnchorKey = $"room:{room1.Id}:wallrun:1:foot:molding",
            RoomId = room1.Id,
            RuleId = "test_deep_skirt",
            LayerKind = DecorKitRuleKind.Sweep,
            TargetClass = DecorTargetClass.WallFoot,
            ProfileOrModuleId = "skirting_heavy",
            Mesh = deepSkirt,
            AnchorPos = wallAnchor,
            AnchorNormal = Vector3.UnitX,
            BoundsMin = deepSkirt.BoundsMin,
            BoundsMax = deepSkirt.BoundsMax,
            IsSoft = false,
            PlainReason = "Adversarial over-deep skirting.",
        });

        // 2) Violation: Doorway intrusion (prop placed right inside doorway ClearMin..ClearMax)
        DecorMeshData doorBlocker = DecorKitGeometry.GenerateProp(
            "rune_tablet", doorway.Center, Vector3.UnitX, Vector3.UnitZ, 1f, 1, "textures/stein1x/base/base_cement01");
        pieces.Add(new DecorSolvedPiece
        {
            PieceId = $"room:{room1.Id}:bay:99:east:rune_tablet:0",
            AnchorKey = $"room:{room1.Id}:bay:99:east:prop:0",
            RoomId = room1.Id,
            RuleId = "test_door_blocker",
            LayerKind = DecorKitRuleKind.Prop,
            TargetClass = DecorTargetClass.WallBay,
            ProfileOrModuleId = "rune_tablet",
            Mesh = doorBlocker,
            AnchorPos = doorway.Center,
            AnchorNormal = Vector3.UnitX,
            BoundsMin = doorBlocker.BoundsMin,
            BoundsMax = doorBlocker.BoundsMax,
            IsSoft = false,
            PlainReason = "Adversarial doorway intruding piece.",
        });

        // 3) Violation: Spawn collision (crate overlapping player spawn)
        Vector3 spawnFloor = new(spawn.Origin.X, spawn.Origin.Y, room1.FloorZ);
        DecorMeshData spawnCrate = DecorKitGeometry.GenerateProp(
            "crate_box", spawnFloor, Vector3.UnitX, Vector3.UnitZ, 1f, 2, "textures/exx/base/base_metal01");
        pieces.Add(new DecorSolvedPiece
        {
            PieceId = $"room:{spawn.RoomId}:floormargin:77:crate_box:0",
            AnchorKey = $"room:{spawn.RoomId}:floormargin:77:prop:0",
            RoomId = spawn.RoomId,
            RuleId = "test_spawn_crate",
            LayerKind = DecorKitRuleKind.Prop,
            TargetClass = DecorTargetClass.FloorMargin,
            ProfileOrModuleId = "crate_box",
            Mesh = spawnCrate,
            AnchorPos = spawnFloor,
            AnchorNormal = Vector3.UnitX,
            BoundsMin = spawnCrate.BoundsMin,
            BoundsMax = spawnCrate.BoundsMax,
            IsSoft = false,
            PlainReason = "Adversarial spawn-blocking crate.",
        });

        // 4) Violation: Dense low-height soft foliage concealment cluster (5 oversized ferns at one spot) + low hanging banner
        Vector3 fernClusterPos = new(400f, 224f, room1.FloorZ);
        for (int f = 0; f < 5; f++)
        {
            Vector3 p = fernClusterPos + new Vector3(f * 6f, 0f, 0f);
            DecorMeshData fern = DecorKitGeometry.GenerateProp("fern_cluster", p, Vector3.UnitX, Vector3.UnitZ, 2.5f, f + 10, "textures/stein1x/terrain/terrain_mossystone01");
            pieces.Add(new DecorSolvedPiece
            {
                PieceId = $"room:{room1.Id}:floormargin:50:fern_cluster:{f}",
                AnchorKey = $"room:{room1.Id}:floormargin:50:foliage:{f}",
                RoomId = room1.Id,
                RuleId = "test_dense_fern",
                LayerKind = DecorKitRuleKind.FoliageCluster,
                TargetClass = DecorTargetClass.FloorMargin,
                ProfileOrModuleId = "fern_cluster",
                Mesh = fern,
                AnchorPos = p,
                AnchorNormal = Vector3.UnitX,
                BoundsMin = fern.BoundsMin,
                BoundsMax = fern.BoundsMax,
                IsSoft = true,
                PlainReason = "Adversarial dense foliage.",
            });
        }

        Vector3 lowBannerPos = new(0f, 320f, 80f); // Banner hangs 66u downward -> reaches Z=14 (< 72u)!
        DecorMeshData lowBanner = DecorKitGeometry.GenerateProp("wall_banner", lowBannerPos, Vector3.UnitX, Vector3.UnitZ, 1f, 3, "textures/narmorx/wall/brick01_red");
        pieces.Add(new DecorSolvedPiece
        {
            PieceId = $"room:{room1.Id}:bay:88:east:wall_banner:0",
            AnchorKey = $"room:{room1.Id}:bay:88:east:softprop:0",
            RoomId = room1.Id,
            RuleId = "test_low_banner",
            LayerKind = DecorKitRuleKind.Prop,
            TargetClass = DecorTargetClass.WallBay,
            ProfileOrModuleId = "wall_banner",
            Mesh = lowBanner,
            AnchorPos = lowBannerPos,
            AnchorNormal = Vector3.UnitX,
            BoundsMin = lowBanner.BoundsMin,
            BoundsMax = lowBanner.BoundsMax,
            IsSoft = true,
            PlainReason = "Adversarial low-hanging banner.",
        });

        // 5) Violation: Heavy crate sitting in open walkable center lane (WallDistance >= 24u)
        Vector3 openLanePos = new(300f, 224f, room1.FloorZ);
        DecorMeshData laneCrate = DecorKitGeometry.GenerateProp("crate_stack", openLanePos, Vector3.UnitX, Vector3.UnitZ, 1f, 4, "textures/exx/base/base_metal01");
        pieces.Add(new DecorSolvedPiece
        {
            PieceId = $"room:{room1.Id}:floormargin:80:crate_stack:0",
            AnchorKey = $"room:{room1.Id}:floormargin:80:prop:0",
            RoomId = room1.Id,
            RuleId = "test_lane_crate",
            LayerKind = DecorKitRuleKind.Prop,
            TargetClass = DecorTargetClass.FloorMargin,
            ProfileOrModuleId = "crate_stack",
            Mesh = laneCrate,
            AnchorPos = openLanePos,
            AnchorNormal = Vector3.UnitX,
            BoundsMin = laneCrate.BoundsMin,
            BoundsMax = laneCrate.BoundsMax,
            IsSoft = false,
            PlainReason = "Adversarial open-lane crate stack.",
        });

        // 6) Violation: Pitch-black room variant (0 ambient, 0 sun, 0 lights)
        var pitchBlackVariant = new DecorVariantSpec
        {
            Id = "pitch_black",
            DisplayName = "Pitch Black",
            AmbientColor = Vector3.Zero,
            SunColor = Vector3.Zero,
            Brightness = 1f,
        };

        DecorFairnessReport report = DecorFairnessChecker.CheckAndRemediate(map, pieces, lights, pitchBlackVariant, doc);

        Assert.True(report.Passed, $"Expected fairness auto-remediation to pass, got: {report.SummaryBadge}");
        Assert.True(report.RemediatedCount > 0);
        Assert.True(report.DroppedCount > 0);

        // Rule 1 verified: deep skirting was clamped to <= 8u relief and still has valid geometry!
        DecorSolvedPiece clampedSkirt = Assert.Single(pieces, p => p.RuleId == "test_deep_skirt");
        Assert.True(clampedSkirt.BoundsMax.X - wallAnchor.X <= 8.05f, $"Expected clamped relief <= 8u, got {clampedSkirt.BoundsMax.X - wallAnchor.X:0.##}u");
        Assert.True(clampedSkirt.Mesh.ValidateGeometry(out string? geoErr), geoErr);
        Assert.Contains(report.Findings, f => f.Rule == DecorFairnessRuleKind.TouchZoneRelief && f.Action == DecorFairnessAction.Clamped);

        // Rule 2 verified: doorway blocker dropped!
        Assert.DoesNotContain(pieces, p => p.RuleId == "test_door_blocker");
        Assert.Contains(report.Findings, f => f.Rule == DecorFairnessRuleKind.DoorwayClearance && f.Action == DecorFairnessAction.Dropped);

        // Rule 3 verified: spawn crate dropped!
        Assert.DoesNotContain(pieces, p => p.RuleId == "test_spawn_crate");
        Assert.Contains(report.Findings, f => f.Rule == DecorFairnessRuleKind.GameplayEntityClearance && f.Action == DecorFairnessAction.Dropped);

        // Rule 4 verified: low banner lifted above 72u, excess ferns thinned/dropped!
        DecorSolvedPiece liftedBanner = Assert.Single(pieces, p => p.RuleId == "test_low_banner");
        Assert.True(liftedBanner.BoundsMin.Z >= room1.FloorZ + 71.5f, $"Expected banner bottom >= 72u, got {liftedBanner.BoundsMin.Z:0.##}");
        Assert.True(pieces.Count(p => p.RuleId == "test_dense_fern") <= 2, "Expected dense fern cluster capped <= 2 pieces.");
        Assert.Contains(report.Findings, f => f.Rule == DecorFairnessRuleKind.SoftConcealment);

        // Rule 5 verified: open-lane crate stack dropped!
        Assert.DoesNotContain(pieces, p => p.RuleId == "test_lane_crate");
        Assert.Contains(report.Findings, f => f.Rule == DecorFairnessRuleKind.PlayableLaneObstruction && f.Action == DecorFairnessAction.Dropped);

        // Rule 6 verified: fairness fill lights added for pitch-black rooms!
        Assert.Contains(lights, l => l.SourceKind == DecorLightSourceKind.FairnessFill);
        Assert.Contains(report.Findings, f => f.Rule == DecorFairnessRuleKind.MinimumRoomBrightness && f.Action == DecorFairnessAction.FillLightAdded);
    }

    // =============================================================================================
    //  9. End-to-End Smoke Across ALL 41 Shipped .vtheme Packs
    // =============================================================================================

    [Fact]
    public void EndToEndSmoke_All41ShippedThemesSolveDeterministicallyAndPassFairness()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.Equal(41, catalog.Packs.Count);

        VmapDocument doc = BuildMultiRoomArena();
        InterpretedMap map = MapInterpreter.Interpret(doc);
        var fields = new DecorFieldSampler(doc, map);
        var doorways = map.FeaturesOfKind(InterpretedFeatureKind.Doorway);

        Assert.True(map.Rooms.Count >= 2);
        Assert.NotEmpty(doorways);
        Assert.NotEmpty(map.FeaturesOfKind(InterpretedFeatureKind.Pillar));
        Assert.NotEmpty(map.FeaturesOfKind(InterpretedFeatureKind.Window));
        Assert.NotEmpty(map.FeaturesOfKind(InterpretedFeatureKind.Stairs));

        foreach (DecorThemePack pack in catalog.Packs)
        {
            var recipe = new DecorRecipeState
            {
                ThemeId = pack.Id,
                VariantId = pack.DefaultVariant?.Id ?? string.Empty,
                Seed = 1337,
                Detail = 0.85f,
                Wear = 0.50f,
                Clutter = 0.65f,
                Greenery = 0.60f,
                LightWarmth = 0f,
                Brightness = 1f,
            };

            DecorSolution solA = DecorSolver.Solve(doc, map, pack, recipe, fields, catalog);
            DecorSolution solB = DecorSolver.Solve(doc, map, pack, recipe, fields, catalog);

            // Determinism across repeated solves
            Assert.Equal(solA.SolutionFingerprint, solB.SolutionFingerprint);

            // Fairness MUST pass on every single shipped theme
            Assert.True(
                solA.Fairness.Passed,
                $"Theme '{pack.Id}' failed fairness check ({solA.Fairness.SummaryBadge}): "
                + string.Join("; ", solA.Fairness.Findings.Select(f => f.Message)));

            // Surfaces & pieces checks
            Assert.NotEmpty(solA.Surfaces);
            Assert.NotEmpty(solA.Pieces);
            if (pack.KitRules.Any(static r => r.EmitsLight))
                Assert.NotEmpty(solA.Lights);

            // Every piece has valid outward-wound finite mesh, semantic PieceId, and plain-English reason
            var seenPieceIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (DecorSolvedPiece p in solA.Pieces)
            {
                Assert.False(string.IsNullOrWhiteSpace(p.PieceId), $"Empty PieceId in theme '{pack.Id}'.");
                Assert.True(seenPieceIds.Add(p.PieceId), $"Duplicate PieceId '{p.PieceId}' in theme '{pack.Id}'.");
                Assert.False(string.IsNullOrWhiteSpace(p.PlainReason), $"Empty PlainReason on '{p.PieceId}' in theme '{pack.Id}'.");
                Assert.True(p.Mesh.ValidateGeometry(out string? err), $"Invalid mesh on '{p.PieceId}' in theme '{pack.Id}': {err}");

                // Verify zero vertices intrude into any doorway clear box
                foreach (InterpretedFeature door in doorways)
                {
                    Vector3 cMin = door.ClearMin + new Vector3(0.15f);
                    Vector3 cMax = door.ClearMax - new Vector3(0.15f);
                    foreach (Vector3 v in p.Mesh.Vertices)
                    {
                        bool inside = v.X > cMin.X && v.X < cMax.X && v.Y > cMin.Y && v.Y < cMax.Y && v.Z > cMin.Z && v.Z < cMax.Z;
                        Assert.False(inside, $"Theme '{pack.Id}' piece '{p.PieceId}' intruded into doorway '{door.TargetKey}' at {v}.");
                    }
                }
            }

            // VDEC1 binary codec round-trip preserves identical fingerprint for every theme
            byte[] encoded = DecorCacheCodec.Encode(solA);
            Assert.True(DecorCacheCodec.TryDecode(encoded, out DecorSolution? decoded, out string? decodeErr),
                $"VDEC1 decode failed for theme '{pack.Id}': {decodeErr}");
            Assert.Equal(solA.SolutionFingerprint, decoded!.SolutionFingerprint);

            _output.WriteLine(
                $"Theme '{pack.Id,-16}' ({solA.VariantId,-14}): {solA.Surfaces.Count,2} surfaces, {solA.Pieces.Count,3} pieces, {solA.Lights.Count,2} lights | {solA.Fairness.SummaryBadge} | VDEC1 {encoded.Length:N0} B");
        }
    }

    private static long SumMaskChannels(IReadOnlyList<DecorSolvedSurface> surfaces, params int[] channels)
    {
        long sum = 0;
        for (int s = 0; s < surfaces.Count; s++)
        {
            byte[]? mask = surfaces[s].BlendMaskRgba;
            if (mask is null)
                continue;
            for (int i = 0; i + 3 < mask.Length; i += 4)
            {
                for (int c = 0; c < channels.Length; c++)
                    sum += mask[i + channels[c]];
            }
        }
        return sum;
    }
}
