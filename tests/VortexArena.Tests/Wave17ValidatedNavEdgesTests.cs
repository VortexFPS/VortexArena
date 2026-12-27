using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

/// <summary>
/// Wave 17 G1 — Geometry-Validated Static <see cref="NavDistanceField"/> Graph Edges verification suite:
/// <list type="bullet">
///   <item>Zero through-floor drop edges across solid multi-storey floor slabs; routes detour to real stairwell openings.</item>
///   <item>Zero through-wall edges across solid walls at both adjacent (<c>step=1</c>) and thin-wall (<c>step=2</c>) spans.</item>
///   <item>Genuine open drop ledges (<c>Z=300 -> Z=0</c>) admitted with realistic vertical drop cost (&gt; flat 32 qu).</item>
///   <item>Moving door and lift submodels (<c>func_door</c> / <c>func_plat</c>) remain 100% passable (static world-only checks).</item>
///   <item>Zero hot-path runtime heap allocations (<c>0 B</c>) and <see cref="NavFieldIo.Version"/> == 4 unchanged.</item>
/// </list>
/// </summary>
[Collection("GlobalState")]
public sealed class Wave17ValidatedNavEdgesTests
{
    private const string EvalDataRoot = "/home/tasual/.tasual/scratch/01a2a404fbcc72fd926a/eval_data";

    private readonly ITestOutputHelper _out;

    public Wave17ValidatedNavEdgesTests(ITestOutputHelper output) => _out = output;

    private static string? ResolveEvalDataRoot()
        => Directory.Exists(Path.Combine(EvalDataRoot, "maps")) ? EvalDataRoot : null;

    [Fact]
    public void Wave17_G1_StackedSolidFloorSlab_ZeroThroughFloorDrops_RoutesViaStairwellOpening()
    {
        // Two stacked floors: lower Z = 0, upper Z = 300, separated by a solid concrete floor slab
        // covering X in [-256, 384], Y in [-192, 192].
        // An open vertical stairwell shaft sits at the far +X end (X in [384, 512], Y in [-192, 192]) where
        // the upper slab stops, allowing a genuine unobstructed drop down to the lower floor.
        var col = new CollisionWorld();
        // Continuous lower floor at Z = 0 covering X in [-256, 512].
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(512f, 192f, 0f), SuperContents.Solid));
        // Solid upper floor slab at Z = 300 (thickness 24 qu: [276, 300]) stopping at X = 384.
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, 276f), new Vector3(384f, 192f, 300f), SuperContents.Solid));
        col.BuildGrid();

        NavField field = NavFieldBaker.Bake(col, "w17_stacked_slab", col.GetGeometryHash());
        var stats = NavDistanceField.GetOrBuildGraphStats(field);
        Assert.True(stats.Validated, "NavField baked from CollisionWorld must build a geometry-validated graph");
        Assert.True(stats.RejectedEdges > 0, "expected solid floor slab to reject illegal through-floor drop edges");

        // Goal directly beneath the solid concrete floor slab at (-128, 0, 24).
        Vector3 lowerGoal = new(-128f, 0f, NavDistanceField.OriginAboveFloor);
        // Start directly above the goal (32 qu away horizontally, -300 qu drop straight through concrete!).
        Vector3 upperStart = new(-96f, 0f, 300f + NavDistanceField.OriginAboveFloor);

        NavDistanceField dist = NavDistanceField.Build(field, lowerGoal);
        float dUpper = dist.DistanceAt(upperStart);
        Assert.True(dUpper < NavDistanceField.Unreachable,
            "upper floor must still reach lower goal by routing around to the stairwell opening at X >= 384");

        // Old unvalidated router routed in 1 hop (~32 qu) straight through the solid slab!
        // True route MUST walk +X from -96 past X=384 (~480 qu), drop 300 qu (~359 qu), then walk back to -128 (~544 qu) -> > 1000 qu!
        Assert.True(dUpper > 900f,
            $"expected geodesic distance to detour around stairwell (> 900 qu), got {dUpper:F1} qu (through-floor leak!)");

        // Follow every single Dijkstra next-hop edge from upperStart to lowerGoal and verify ZERO through-floor hops!
        Assert.True(dist.TryResolveSpanIndex(upperStart, out int curSpan));
        bool droppedThroughOpenShaft = false;
        int hops = 0;
        while (curSpan >= 0 && hops++ < 256)
        {
            int nxtSpan = dist.NextSpanOf(curSpan);
            if (nxtSpan < 0) break;
            Assert.True(dist.TryGetSpanPosition(curSpan, out Vector3 pA, out short fA));
            Assert.True(dist.TryGetSpanPosition(nxtSpan, out Vector3 pB, out short fB));
            if (fA - fB > BotNavigation.StepHeight)
            {
                // Any drop MUST happen in the open stairwell shaft (landing X >= 384), NEVER through the solid slab (X < 384)!
                Assert.True(pB.X >= 384f,
                    $"illegal through-floor drop hop from {pA} (floor {fA}) to {pB} (floor {fB}) through solid slab X<=384!");
                droppedThroughOpenShaft = true;
            }
            curSpan = nxtSpan;
        }
        Assert.True(droppedThroughOpenShaft, "expected shortest path to descend via the genuine stairwell opening at X >= 384");

        // Now verify a completely sealed floor slab (NO stairwell opening anywhere): lower goal is 100% unreachable from upper floor!
        var sealedCol = new CollisionWorld();
        sealedCol.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(256f, 192f, 0f), SuperContents.Solid));
        sealedCol.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, 276f), new Vector3(256f, 192f, 300f), SuperContents.Solid));
        sealedCol.BuildGrid();

        NavField sealedField = NavFieldBaker.Bake(sealedCol, "w17_sealed_slab", sealedCol.GetGeometryHash());
        NavDistanceField sealedDist = NavDistanceField.Build(sealedField, new Vector3(0f, 0f, NavDistanceField.OriginAboveFloor));
        Assert.Equal(NavDistanceField.Unreachable,
            sealedDist.DistanceAt(new Vector3(32f, 0f, 300f + NavDistanceField.OriginAboveFloor)));
        Assert.Equal(NavDistanceField.Unreachable,
            sealedDist.DistanceAt(new Vector3(0f, 0f, 300f + NavDistanceField.OriginAboveFloor)));
    }

    [Fact]
    public void Wave17_G1_SolidWallBetweenAdjacentCells_ZeroThroughWallEdges_AdjacentAndThinWall()
    {
        // Case 1: Thin 8-qu solid partition right between adjacent step=1 cells (X=0 and X=32).
        var colThin = new CollisionWorld();
        colThin.AddBrush(Brush.FromBox(new Vector3(-192f, -192f, -32f), new Vector3(192f, 192f, 0f), SuperContents.Solid));
        // Full-height solid wall at X in [12, 20], Z in [0, 256] separating X<=0 from X>=32.
        colThin.AddBrush(Brush.FromBox(new Vector3(12f, -192f, 0f), new Vector3(20f, 192f, 256f), SuperContents.Solid));
        colThin.BuildGrid();

        NavField fieldThin = NavFieldBaker.Bake(colThin, "w17_wall_step1", colThin.GetGeometryHash());
        NavDistanceField distThin = NavDistanceField.Build(fieldThin, new Vector3(64f, 0f, NavDistanceField.OriginAboveFloor));

        // Same side of wall is reachable; opposite side (1 cell across wall) MUST be unreachable!
        Assert.True(distThin.DistanceAt(new Vector3(32f, 0f, NavDistanceField.OriginAboveFloor)) < NavDistanceField.Unreachable);
        Assert.Equal(NavDistanceField.Unreachable, distThin.DistanceAt(new Vector3(0f, 0f, NavDistanceField.OriginAboveFloor)));
        Assert.Equal(NavDistanceField.Unreachable, distThin.DistanceAt(new Vector3(-64f, 0f, NavDistanceField.OriginAboveFloor)));

        // Case 2: 32-qu solid wall occupying an entire column (X in [-16, +16]), so step=1 has empty column
        // and old unvalidated SpanIndex jumped straight through the wall at step=2!
        var colThick = new CollisionWorld();
        colThick.AddBrush(Brush.FromBox(new Vector3(-192f, -192f, -32f), new Vector3(192f, 192f, 0f), SuperContents.Solid));
        colThick.AddBrush(Brush.FromBox(new Vector3(-16f, -192f, 0f), new Vector3(16f, 192f, 256f), SuperContents.Solid));
        colThick.BuildGrid();

        NavField fieldThick = NavFieldBaker.Bake(colThick, "w17_wall_step2", colThick.GetGeometryHash());
        NavDistanceField distThick = NavDistanceField.Build(fieldThick, new Vector3(96f, 0f, NavDistanceField.OriginAboveFloor));
        Assert.True(distThick.DistanceAt(new Vector3(32f, 0f, NavDistanceField.OriginAboveFloor)) < NavDistanceField.Unreachable);
        Assert.Equal(NavDistanceField.Unreachable, distThick.DistanceAt(new Vector3(-32f, 0f, NavDistanceField.OriginAboveFloor)));
    }

    [Fact]
    public void Wave17_G1_GenuineOpenDropLedge_AdmittedWithRealisticDropCostAboveFlat32()
    {
        // High ledge Z = 300 (X in [-256, 0]) dropping cleanly into open air onto lower floor Z = 0 (X in [0, 384]).
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, 268f), new Vector3(0f, 192f, 300f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(0f, -192f, -32f), new Vector3(384f, 192f, 0f), SuperContents.Solid));
        col.BuildGrid();

        NavField field = NavFieldBaker.Bake(col, "w17_open_drop", col.GetGeometryHash());
        Vector3 lowerGoal = new(32f, 0f, NavDistanceField.OriginAboveFloor);
        Vector3 upperLedge = new(-32f, 0f, 300f + NavDistanceField.OriginAboveFloor);

        NavDistanceField dist = NavDistanceField.Build(field, lowerGoal);
        float d = dist.DistanceAt(upperLedge);

        Assert.True(d < NavDistanceField.Unreachable, "genuine open drop ledge Z=300 -> Z=0 MUST be admitted");
        float expectedMinCost = 64f + NavDistanceField.DropEdgeCost(300f) - 1f;
        Assert.True(d > 200f && d >= expectedMinCost,
            $"expected realistic vertical drop cost >> flat 32 qu (>= {expectedMinCost:F1}), got {d:F1} qu");

        // Verify reverse direction (climbing +300 qu straight UP a sheer cliff) is NOT admitted!
        NavDistanceField revDist = NavDistanceField.Build(field, upperLedge);
        Assert.Equal(NavDistanceField.Unreachable, revDist.DistanceAt(lowerGoal));
    }

    [Fact]
    public void Wave17_G1_MovingDoorAndLiftSubmodels_Remain100PercentPassable()
    {
        // Static worldspawn has a doorway opening between Room A (X < -32) and Room B (X > +32),
        // with solid jamb walls on Y < -48 and Y > +48, and open doorway in Y in [-48, +48].
        // A closed SOLID_BSP func_door submodel (*1) physically seals the doorway at spawn,
        // and a func_plat submodel (*2) sits in a lift shaft.
        var col = new CollisionWorld();
        // Continuous floor across Room A, doorway, Room B.
        col.AddBrush(Brush.FromBox(new Vector3(-320f, -192f, -32f), new Vector3(320f, 192f, 0f), SuperContents.Solid));
        // Left & right solid static door jamb walls (leaving a 96-qu doorway in Y in [-48, +48]).
        col.AddBrush(Brush.FromBox(new Vector3(-16f, -192f, 0f), new Vector3(16f, -48f, 192f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(-16f, 48f, 0f), new Vector3(16f, 192f, 192f), SuperContents.Solid));
        // Doorway lintel above Z = 128.
        col.AddBrush(Brush.FromBox(new Vector3(-16f, -48f, 128f), new Vector3(16f, 48f, 192f), SuperContents.Solid));
        col.BuildGrid();

        // Inline brush submodel *1 = closed func_door sealing Y in [-48, +48], Z in [0, 128].
        var doorBrush = Brush.FromBox(new Vector3(-16f, -48f, 0f), new Vector3(16f, 48f, 128f), SuperContents.Solid);
        // Inline brush submodel *2 = func_plat sitting in Room B at X in [160, 224], Y in [-32, 32], Z in [0, 32].
        var platBrush = Brush.FromBox(new Vector3(160f, -32f, 0f), new Vector3(224f, 32f, 32f), SuperContents.Solid);
        var submodels = new List<BspCollisionBuilder.Submodel>
        {
            new("*1", new Vector3(-16f, -48f, 0f), new Vector3(16f, 48f, 128f), new[] { doorBrush }),
            new("*2", new Vector3(160f, -32f, 0f), new Vector3(224f, 32f, 32f), new[] { platBrush }),
        };

        var dicts = new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-192f, 0f, 24f)),
            new("func_door")
            {
                Fields = { ["model"] = "*1", ["angle"] = "-1" },
            },
            new("func_plat")
            {
                Fields = { ["model"] = "*2", ["height"] = "128" },
            },
        };

        var gw = new GameWorld(col, dicts)
        {
            MapName = "w17_door_plat_test",
            BrushModels = submodels,
        };
        gw.Boot("dm", applyStartupOverrides: cv =>
        {
            cv.Set("bot_neural", "0");
            cv.Set("g_warmup", "0");
            cv.Set("g_start_delay", "0");
        });

        try
        {
            // Confirm live entity trace IS physically blocked by the closed func_door submodel!
            TraceResult liveDoorTr = gw.Services.Trace.Trace(
                new Vector3(-64f, 0f, 24f), SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                new Vector3(64f, 0f, 24f), MoveFilter.NoMonsters, null);
            Assert.True(liveDoorTr.Fraction < 0.9f,
                "sanity check: closed func_door submodel should block live NoMonsters trace");

            // Static world-only NavDistanceField graph MUST keep the doorway & lift 100% passable!
            NavField field = NavFieldBaker.Bake(col, "w17_door_plat_test", col.GetGeometryHash(), gw.Services.EntityTable.All);
            Assert.True(field.TrySampleBelow(new Vector3(0f, 0f, 24f), out FloorSpan doorSpan));
            Assert.True(doorSpan.Has(NavContent.Mover), "doorway span should carry Mover flag");

            NavDistanceField dist = NavDistanceField.Build(field, new Vector3(256f, 0f, NavDistanceField.OriginAboveFloor));
            float d = dist.DistanceAt(new Vector3(-192f, 0f, NavDistanceField.OriginAboveFloor));
            Assert.True(d < NavDistanceField.Unreachable,
                "moving func_door / func_plat submodels MUST NOT sever static NavDistanceField connectivity");
            Assert.True(d < 600f, $"expected direct path through open doorway (~448 qu), got {d:F1} qu");

            // Meanwhile, through the solid static door jamb wall at Y = -128, X = -32 -> X = +32 MUST route around through Y = 0!
            float dBehindJamb = dist.DistanceAt(new Vector3(-32f, -128f, NavDistanceField.OriginAboveFloor));
            Assert.True(dBehindJamb < NavDistanceField.Unreachable);
            Assert.True(dist.TryGetPlannedEdge(new Vector3(-32f, -128f, NavDistanceField.OriginAboveFloor),
                out _, out _, out Vector3 nextHop));
            Assert.True(nextHop.X <= 0f,
                $"expected path from behind solid door jamb (-32,-128) to detour toward doorway instead of piercing wall to {nextHop}");
        }
        finally
        {
            gw.Shutdown();
        }
    }

    [Fact]
    public void Wave17_G1_HotPathZeroAllocations_And_NavFieldIoVersion4Unchanged()
    {
        Assert.Equal(4, NavFieldIo.Version);

        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -32f), new Vector3(256f, 256f, 0f), SuperContents.Solid));
        col.BuildGrid();

        NavField field = NavFieldBaker.Bake(col, "w17_zero_alloc", col.GetGeometryHash());
        Vector3 goal = new(192f, 0f, NavDistanceField.OriginAboveFloor);
        Vector3 probe = new(-192f, 0f, NavDistanceField.OriginAboveFloor);

        // One-time warm-up: graph build + buffer creation + JIT.
        NavDistanceField warm = NavDistanceField.Build(field, goal);
        float[] distBuf = warm.Buffer;
        int[] nextBuf = warm.NextBuffer;
        for (int i = 0; i < 4; i++)
        {
            NavDistanceField r = NavDistanceField.Build(field, goal, distBuf, nextBuf);
            _ = r.DistanceAt(probe);
            _ = r.IsReachable(probe);
            _ = r.PointAlongRoute(probe, 128f);
            _ = r.TryGetPlannedEdge(probe, out _, out _, out _);
        }

        // Hot-path queries MUST allocate exactly 0 bytes!
        long beforeQueries = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; i++)
        {
            float d = warm.DistanceAt(probe);
            bool reach = warm.IsReachable(probe);
            Vector3 p = warm.PointAlongRoute(probe, 128f);
            bool edge = warm.TryGetPlannedEdge(probe, out _, out _, out _);
            Assert.True(d < NavDistanceField.Unreachable && reach && edge && p != probe);
        }
        long queryAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeQueries;
        Assert.Equal(0L, queryAlloc);

        // Cache-hit graph stats / SpanIndex lookup MUST also allocate 0 bytes!
        long beforeStats = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; i++)
        {
            var stats = NavDistanceField.GetOrBuildGraphStats(field);
            Assert.True(stats.Validated && stats.TotalSpans > 0 && stats.AdmittedEdges > 0);
        }
        long statsAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeStats;
        Assert.Equal(0L, statsAlloc);
    }

    [Fact]
    public void Wave17_G1_RealMaps_GraphBuildLatencyAndConnectivitySmoke()
    {
        string? evalData = ResolveEvalDataRoot();
        if (evalData is null) return;

        string tmpCache = Path.Combine(Path.GetTempPath(), $"va_w17_g1_bench_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpCache);
        string existingCache = "/home/tasual/projects/VortexArena/_scratch/navfields";
        string[] heldOutMaps = { "dreamscape_r1", "fuse", "cupolaarena1", "revving", "Lumia2", "monstrosity_a6", "afterslime", "catharsis" };
        string[] trainMaps = { "stormkeep", "xoylent" };

        void CopyCachedNavField(string map)
        {
            string srcPath = Path.Combine(existingCache, map + ".navfield");
            if (File.Exists(srcPath))
                File.Copy(srcPath, Path.Combine(tmpCache, map + ".navfield"), overwrite: true);
        }

        try
        {
            foreach (string map in heldOutMaps) CopyCachedNavField(map);
            foreach (string map in trainMaps) CopyCachedNavField(map);

            void CheckMap(MapCourseSource source, string mapName)
            {
                MapCourseSource.PreparedMap? pm = source.Prepare(mapName);
                Assert.NotNull(pm);
                var stats = NavDistanceField.GetOrBuildGraphStats(pm!.Field);
                Assert.True(stats.Validated, $"{mapName}: expected geometry-validated graph");
                Assert.True(stats.AdmittedEdges > 1000, $"{mapName}: expected healthy admitted edge count");
                Assert.True(stats.RejectedEdges > 0, $"{mapName}: expected real map to reject obstructed edges");

                int bestReached = 0;
                int goodAnchors = 0;
                int totalAnchors = pm.Anchors.Count;
                int probeStep = Math.Max(1, totalAnchors / 12);
                int probed = 0;
                int totalReachPairs = 0;
                int totalPairs = 0;
                for (int ai = 0; ai < totalAnchors; ai += probeStep)
                {
                    Vector3 g = pm.Anchors[ai];
                    if (!MapCourseSource.TargetIsTouchable(pm.Field, g)) continue;
                    probed++;
                    NavDistanceField df = NavDistanceField.Build(pm.Field, g);
                    if (df.ReachedSpans > bestReached) bestReached = df.ReachedSpans;
                    if (df.ReachedSpans >= 200) goodAnchors++;
                    for (int j = 0; j < totalAnchors; j++)
                    {
                        totalPairs++;
                        if (df.DistanceAt(pm.Anchors[j]) < NavDistanceField.Unreachable)
                            totalReachPairs++;
                    }
                }
                double pairPct = 100.0 * totalReachPairs / Math.Max(1, totalPairs);
                _out.WriteLine(
                    $"[W17-G1] {mapName,-16} spans={stats.TotalSpans,7} build={stats.BuildMs,6:F1} ms " +
                    $"admitted={stats.AdmittedEdges,7} rejected={stats.RejectedEdges,7} " +
                    $"goodAnchors={goodAnchors}/{probed} pairReach={pairPct:F1}% bestR={bestReached}");
                Assert.True(bestReached > 200, $"{mapName}: best goal flood reached only {bestReached} spans");
                Assert.True(goodAnchors == probed || goodAnchors >= probed - 2,
                    $"{mapName}: too few connected anchors ({goodAnchors}/{probed})");
            }

            var hoSrc = new MapCourseSource(evalData, string.Join(",", heldOutMaps), allowHeldOutForEvalOnly: true)
            {
                CacheDir = tmpCache,
            };
            foreach (string map in heldOutMaps) CheckMap(hoSrc, map);

            var trSrc = new MapCourseSource(evalData, string.Join(",", trainMaps), allowHeldOutForEvalOnly: false)
            {
                CacheDir = tmpCache,
            };
            foreach (string map in trainMaps) CheckMap(trSrc, map);
        }
        finally
        {
            if (Directory.Exists(tmpCache)) Directory.Delete(tmpCache, recursive: true);
        }
    }
}
