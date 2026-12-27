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
    public void Wave17_G1_PlayerClipWall_ZeroEdgesCrossStaticPlayerClipBarrier()
    {
        // Case 1: Thin 8-qu SuperContents.PlayerClip wall between adjacent step=1 spans (X=0 and X=32).
        var colThin = new CollisionWorld();
        colThin.AddBrush(Brush.FromBox(new Vector3(-192f, -192f, -32f), new Vector3(192f, 192f, 0f), SuperContents.Solid));
        colThin.AddBrush(Brush.FromBox(new Vector3(12f, -192f, 0f), new Vector3(20f, 192f, 256f), SuperContents.PlayerClip));
        colThin.BuildGrid();

        // Sanity check: a real walking player (Solid.SlideBox) trace is blocked by the PlayerClip wall.
        var playerMover = new Entity { Solid = Solid.SlideBox };
        var tsThin = new TraceService(colThin);
        TraceResult walkTrThin = tsThin.Trace(
            new Vector3(-32f, 0f, NavDistanceField.OriginAboveFloor),
            SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
            new Vector3(32f, 0f, NavDistanceField.OriginAboveFloor),
            MoveFilter.WorldOnly, playerMover);
        Assert.True(walkTrThin.Fraction < 0.9f, $"expected walking player trace to stop at PlayerClip wall, got frac={walkTrThin.Fraction}");

        NavField fieldThin = NavFieldBaker.Bake(colThin, "w17_playerclip_step1", colThin.GetGeometryHash());
        NavDistanceField distThin = NavDistanceField.Build(fieldThin, new Vector3(64f, 0f, NavDistanceField.OriginAboveFloor));

        // Same side is reachable; opposite side across the PlayerClip wall MUST have 0 crossing edges (Unreachable).
        Assert.True(distThin.DistanceAt(new Vector3(32f, 0f, NavDistanceField.OriginAboveFloor)) < NavDistanceField.Unreachable);
        Assert.Equal(NavDistanceField.Unreachable, distThin.DistanceAt(new Vector3(0f, 0f, NavDistanceField.OriginAboveFloor)));
        Assert.Equal(NavDistanceField.Unreachable, distThin.DistanceAt(new Vector3(-32f, 0f, NavDistanceField.OriginAboveFloor)));
        Assert.Equal(NavDistanceField.Unreachable, distThin.DistanceAt(new Vector3(-64f, 0f, NavDistanceField.OriginAboveFloor)));

        // Case 2: 32-qu PlayerClip barrier occupying X in [-8, +8] between X=-32 and X=+32 (64u step=2 edge).
        var colWide = new CollisionWorld();
        colWide.AddBrush(Brush.FromBox(new Vector3(-192f, -192f, -32f), new Vector3(192f, 192f, 0f), SuperContents.Solid));
        colWide.AddBrush(Brush.FromBox(new Vector3(-8f, -192f, 0f), new Vector3(8f, 192f, 256f), SuperContents.PlayerClip));
        colWide.BuildGrid();

        var tsWide = new TraceService(colWide);
        TraceResult walkTrWide = tsWide.Trace(
            new Vector3(-32f, 0f, NavDistanceField.OriginAboveFloor),
            SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
            new Vector3(32f, 0f, NavDistanceField.OriginAboveFloor),
            MoveFilter.WorldOnly, playerMover);
        Assert.True(walkTrWide.Fraction < 0.25f, $"expected walking player trace to stop at PlayerClip wall (~0.125), got {walkTrWide.Fraction:F5}");

        NavField fieldWide = NavFieldBaker.Bake(colWide, "w17_playerclip_step2", colWide.GetGeometryHash());
        NavDistanceField distWide = NavDistanceField.Build(fieldWide, new Vector3(96f, 0f, NavDistanceField.OriginAboveFloor));
        Assert.True(distWide.DistanceAt(new Vector3(32f, 0f, NavDistanceField.OriginAboveFloor)) < NavDistanceField.Unreachable);
        Assert.Equal(NavDistanceField.Unreachable, distWide.DistanceAt(new Vector3(-32f, 0f, NavDistanceField.OriginAboveFloor)));
        Assert.Equal(NavDistanceField.Unreachable, distWide.DistanceAt(new Vector3(-96f, 0f, NavDistanceField.OriginAboveFloor)));

        // Case 3: PlayerClip barrier with a doorway gap at Y in [96, 192] routes cleanly around through the gap.
        var colDoor = new CollisionWorld();
        colDoor.AddBrush(Brush.FromBox(new Vector3(-192f, -192f, -32f), new Vector3(192f, 192f, 0f), SuperContents.Solid));
        colDoor.AddBrush(Brush.FromBox(new Vector3(12f, -192f, 0f), new Vector3(20f, 96f, 256f), SuperContents.PlayerClip));
        colDoor.BuildGrid();

        NavField fieldDoor = NavFieldBaker.Bake(colDoor, "w17_playerclip_doorway", colDoor.GetGeometryHash());
        NavDistanceField distDoor = NavDistanceField.Build(fieldDoor, new Vector3(64f, -64f, NavDistanceField.OriginAboveFloor));
        float dDetour = distDoor.DistanceAt(new Vector3(-32f, -64f, NavDistanceField.OriginAboveFloor));
        Assert.True(dDetour < NavDistanceField.Unreachable && dDetour > 350f,
            $"expected route to detour around PlayerClip wall through Y>=96 gap (> 350 qu), got {dDetour:F1}");
    }

    [Fact]
    public void Wave17_G1_MidShaftLethalTriggerHurtAndHazardLiquids_ZeroEdgesAdmitted()
    {
        // Reproduce Astra's exact 300-unit vertical drop shaft with a mid-shaft lethal trigger_hurt (Dmg=1000
        // at Z in [125, 150]), verifying BOTH step=1 direct drop AND step=2 drop after a step=1 same-level match
        // admit 0 edges through the lethal trigger, and likewise for mid-shaft Lava and Slime layers!
        static CollisionWorld BuildDropShaftWorld(float upperMaxX, int midLiquidContents = 0)
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, 268f), new Vector3(upperMaxX, 192f, 300f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(384f, 192f, 0f), SuperContents.Solid));
            if (midLiquidContents != 0)
                col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, 125f), new Vector3(384f, 192f, 150f), midLiquidContents));
            col.BuildGrid();
            return col;
        }

        static List<Entity> MakeMidShaftLethalHurt()
            => new()
            {
                new Entity
                {
                    ClassName = "trigger_hurt",
                    AbsMin = new Vector3(-256f, -192f, 125f),
                    AbsMax = new Vector3(384f, 192f, 150f),
                    Dmg = 1000f,
                    Active = MapMover.ActiveActive,
                },
            };

        Vector3 lowerGoal = new(96f, 0f, NavDistanceField.OriginAboveFloor);
        Vector3 upperLedge = new(-32f, 0f, 300f + NavDistanceField.OriginAboveFloor);

        // Control: WITHOUT the mid-shaft trigger_hurt, both step=1 (upperMaxX=0) and step=2 (upperMaxX=-16) drops ARE admitted.
        {
            CollisionWorld ctrl1 = BuildDropShaftWorld(upperMaxX: 0f);
            NavField fCtrl1 = NavFieldBaker.Bake(ctrl1, "w17_shaft_ctrl1", ctrl1.GetGeometryHash());
            Assert.True(NavDistanceField.Build(fCtrl1, lowerGoal).DistanceAt(upperLedge) < NavDistanceField.Unreachable,
                "control sanity: open step=1 300u drop must be admitted");

            CollisionWorld ctrl2 = BuildDropShaftWorld(upperMaxX: -16f);
            NavField fCtrl2 = NavFieldBaker.Bake(ctrl2, "w17_shaft_ctrl2", ctrl2.GetGeometryHash());
            Assert.True(NavDistanceField.Build(fCtrl2, lowerGoal).DistanceAt(upperLedge) < NavDistanceField.Unreachable,
                "control sanity: open step=2 300u drop must be admitted");
        }

        // Case 1 (step=1 drop AND step=2 drop with upperMaxX=0): mid-shaft Dmg=1000 trigger_hurt at Z=125..150 -> 0 drop edges!
        {
            CollisionWorld col1 = BuildDropShaftWorld(upperMaxX: 0f);
            NavField f1 = NavFieldBaker.Bake(col1, "w17_shaft_hurt_step1", col1.GetGeometryHash(), MakeMidShaftLethalHurt());
            NavDistanceField d1 = NavDistanceField.Build(f1, lowerGoal);
            for (float ux = -192f; ux <= 0f; ux += 32f)
            {
                Assert.Equal(NavDistanceField.Unreachable,
                    d1.DistanceAt(new Vector3(ux, 0f, 300f + NavDistanceField.OriginAboveFloor)));
            }
            // Lower floor spans themselves (strictly below z=125) remain cleanly connected to lowerGoal.
            Assert.True(d1.DistanceAt(new Vector3(32f, 0f, NavDistanceField.OriginAboveFloor)) < NavDistanceField.Unreachable);
        }

        // Case 2 (step=2 after a step=1 same-level match, upperMaxX=-16): at lower cur X=32, step=1 X=0 has ONLY Z=0
        // (same-level match -> foundSameLevel=true), and step=2 X=-32 has Z=300! MUST still reject 100% of drop edges!
        {
            CollisionWorld col2 = BuildDropShaftWorld(upperMaxX: -16f);
            NavField f2 = NavFieldBaker.Bake(col2, "w17_shaft_hurt_step2", col2.GetGeometryHash(), MakeMidShaftLethalHurt());
            NavDistanceField d2 = NavDistanceField.Build(f2, lowerGoal);
            for (float ux = -192f; ux <= -32f; ux += 32f)
            {
                Assert.Equal(NavDistanceField.Unreachable,
                    d2.DistanceAt(new Vector3(ux, 0f, 300f + NavDistanceField.OriginAboveFloor)));
            }
        }

        // Case 3: Mid-shaft SuperContents.Lava layer at Z=125..150 -> 0 drop edges admitted!
        {
            CollisionWorld colLava = BuildDropShaftWorld(upperMaxX: -16f, midLiquidContents: SuperContents.Lava);
            NavField fLava = NavFieldBaker.Bake(colLava, "w17_shaft_lava", colLava.GetGeometryHash());
            NavDistanceField dLava = NavDistanceField.Build(fLava, lowerGoal);
            Assert.Equal(NavDistanceField.Unreachable, dLava.DistanceAt(upperLedge));
            Assert.Equal(NavDistanceField.Unreachable, dLava.DistanceAt(new Vector3(-64f, 0f, 300f + NavDistanceField.OriginAboveFloor)));
        }

        // Case 4: Mid-shaft SuperContents.Slime layer at Z=125..150 -> 0 drop edges admitted!
        {
            CollisionWorld colSlime = BuildDropShaftWorld(upperMaxX: -16f, midLiquidContents: SuperContents.Slime);
            NavField fSlime = NavFieldBaker.Bake(colSlime, "w17_shaft_slime", colSlime.GetGeometryHash());
            NavDistanceField dSlime = NavDistanceField.Build(fSlime, lowerGoal);
            Assert.Equal(NavDistanceField.Unreachable, dSlime.DistanceAt(upperLedge));
            Assert.Equal(NavDistanceField.Unreachable, dSlime.DistanceAt(new Vector3(-64f, 0f, 300f + NavDistanceField.OriginAboveFloor)));
        }

        // Case 5: Horizontal walk/jump across a floor bisected by a vertical curtain lethal trigger_hurt -> 0 crossing edges!
        {
            var colWalk = new CollisionWorld();
            colWalk.AddBrush(Brush.FromBox(new Vector3(-192f, -192f, -32f), new Vector3(192f, 192f, 0f), SuperContents.Solid));
            colWalk.BuildGrid();
            var curtainHurt = new List<Entity>
            {
                new()
                {
                    ClassName = "trigger_hurt",
                    AbsMin = new Vector3(8f, -192f, 40f),
                    AbsMax = new Vector3(24f, 192f, 256f),
                    Dmg = 1000f,
                    Active = MapMover.ActiveActive,
                },
            };
            NavField fWalk = NavFieldBaker.Bake(colWalk, "w17_walk_hurt", colWalk.GetGeometryHash(), curtainHurt);
            NavDistanceField dWalk = NavDistanceField.Build(fWalk, new Vector3(96f, 0f, NavDistanceField.OriginAboveFloor));
            Assert.Equal(NavDistanceField.Unreachable, dWalk.DistanceAt(new Vector3(-64f, 0f, NavDistanceField.OriginAboveFloor)));
        }
    }

    [Fact]
    public void Wave17_G1_SettledGrateFloorLookupParity_SyntheticAndXoylent()
    {
        // Part A — Synthetic slatted-grate fixture matching xoylent's exact dimensions:
        // Solid sub-floor at Z=586, slatted metal grate bars at Z=636..640 with gaps directly at the 32-qu
        // column centers (X = -32, 0, +32) so the 0-width point bake probe slips between bars to FloorZ=586
        // while the 32x32 player hull settles cleanly onto the grate at floor Z=640 (standing origin Z=664).
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-160f, -128f, 554f), new Vector3(160f, 128f, 586f), SuperContents.Solid));
        // Grate slats placed 8..12 qu off each 32-qu cell center along X so every cell center X = 32*k is open
        // to a 0-width point trace, while every 32x32 player hull [X-16, X+16] rests squarely on the slats at Z=640!
        for (int cx = -128; cx <= 128; cx += 32)
        {
            col.AddBrush(Brush.FromBox(new Vector3(cx + 8f, -128f, 636f), new Vector3(cx + 12f, 128f, 640f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(cx - 12f, -128f, 636f), new Vector3(cx - 8f, 128f, 640f), SuperContents.Solid));
        }
        col.BuildGrid();

        NavField synthField = NavFieldBaker.Bake(col, "w17_slatted_grate", col.GetGeometryHash());
        Assert.True(synthField.TrySampleBelow(new Vector3(-32f, 0f, 664f), out FloorSpan rawSpan));
        Assert.Equal(586, rawSpan.FloorZ); // Confirms 0-width point bake hit sub-floor 586

        Vector3 synthStart = new(-32f, 0f, 664f);
        Vector3 synthGoal = new(0f, 0f, 664f);
        NavDistanceField synthDist = NavDistanceField.Build(synthField, synthGoal);

        float dSynth = synthDist.DistanceAt(synthStart);
        Assert.InRange(dSynth, 31.9f, 32.1f);
        Assert.True(synthDist.IsReachable(synthStart));
        Assert.True(synthDist.TryGetPlannedEdge(synthStart, out _, out _, out Vector3 synthNext));
        Assert.InRange(synthNext.Z, 663.5f, 664.5f);
        // Embedded sub-grate query at Z=604 must NOT falsely match the grate top settled at Z=640 (origin 664).
        Assert.Equal(NavDistanceField.Unreachable, synthDist.DistanceAt(new Vector3(-32f, 0f, 604f)));

        // Part B — Real training-pool map `xoylent` metal grate (-32,-1152,664) -> (0,-1152,664):
        string? evalData = ResolveEvalDataRoot();
        if (evalData is null) return;

        string tmpCache = Path.Combine(Path.GetTempPath(), $"va_w17_g1_grate_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpCache);
        try
        {
            string existingXoylent = "/home/tasual/projects/VortexArena/_scratch/navfields/xoylent.navfield";
            if (File.Exists(existingXoylent))
                File.Copy(existingXoylent, Path.Combine(tmpCache, "xoylent.navfield"), overwrite: true);

            var src = new MapCourseSource(evalData, "xoylent", allowHeldOutForEvalOnly: false)
            {
                CacheDir = tmpCache,
            };
            MapCourseSource.PreparedMap? pm = src.Prepare("xoylent");
            Assert.NotNull(pm);

            Vector3 grateStart = new(-32f, -1152f, 664f);
            Vector3 grateGoal = new(0f, -1152f, 664f);
            NavDistanceField xoyDist = NavDistanceField.Build(pm!.Field, grateGoal);
            float dGrate = xoyDist.DistanceAt(grateStart);
            Assert.InRange(dGrate, 31.5f, 32.5f);
            Assert.True(xoyDist.TryResolveSpanIndex(grateStart, out _));
            Assert.True(xoyDist.TryGetPlannedEdge(grateStart, out _, out _, out Vector3 xoyNext));
            Assert.InRange(xoyNext.Z, 660f, 668f);
        }
        finally
        {
            if (Directory.Exists(tmpCache)) Directory.Delete(tmpCache, recursive: true);
        }
    }

    [Fact]
    public void Wave17_G1_GraphCacheInvalidation_AddBrushInvalidatesAndForeignWorldNeverPoisons()
    {
        Vector3 start = new(-192f, 0f, NavDistanceField.OriginAboveFloor);
        Vector3 goal = new(192f, 0f, NavDistanceField.OriginAboveFloor);

        // (a) world.AddBrush(...) MUST immediately invalidate the cached validated graph!
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(256f, 192f, 0f), SuperContents.Solid));
        world.BuildGrid();

        NavField field = NavFieldBaker.Bake(world, "w17_cache_inval", world.GetGeometryHash());
        NavDistanceField distBefore = NavDistanceField.Build(field, goal);
        Assert.InRange(distBefore.DistanceAt(start), 383.5f, 384.5f);

        long verBefore = world.StaticGeometryVersion;
        world.AddBrush(Brush.FromBox(new Vector3(-16f, -192f, 0f), new Vector3(16f, 192f, 256f), SuperContents.Solid));
        Assert.NotEqual(verBefore, world.StaticGeometryVersion);

        // Immediately after AddBrush (even without re-baking field), the blocked route MUST become Unreachable!
        NavDistanceField distAfter = NavDistanceField.Build(field, goal);
        Assert.Equal(NavDistanceField.Unreachable, distAfter.DistanceAt(start));

        // (b) Passing a different explicit CollisionWorld MUST NEVER poison field's cached graph
        //     (tested both before AND after field's own cached graph has been populated).
        var openWorldA = new CollisionWorld();
        openWorldA.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(256f, 192f, 0f), SuperContents.Solid));
        openWorldA.BuildGrid();

        var walledWorldB = new CollisionWorld();
        walledWorldB.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(256f, 192f, 0f), SuperContents.Solid));
        walledWorldB.AddBrush(Brush.FromBox(new Vector3(-16f, -192f, 0f), new Vector3(16f, 192f, 256f), SuperContents.Solid));
        walledWorldB.BuildGrid();

        // Sub-case b1: field1 already has a cached graph for openWorldA; query with foreign walledWorldB.
        NavField field1 = NavFieldBaker.Bake(openWorldA, "w17_no_poison_1", openWorldA.GetGeometryHash());
        var statsOpen1 = NavDistanceField.GetOrBuildGraphStats(field1);
        var statsForeign1 = NavDistanceField.GetOrBuildGraphStats(field1, walledWorldB);
        Assert.True(statsForeign1.Validated && statsForeign1.RejectedEdges > statsOpen1.RejectedEdges);
        // field1's cached graph MUST still reflect openWorldA!
        Assert.InRange(NavDistanceField.Build(field1, goal).DistanceAt(start), 383.5f, 384.5f);

        // Sub-case b2: field2 has NO cached graph yet; first call passes foreign walledWorldB (both GetOrBuildGraphStats & RegisterWarps).
        NavField field2 = NavFieldBaker.Bake(openWorldA, "w17_no_poison_2", openWorldA.GetGeometryHash());
        var statsForeign2 = NavDistanceField.GetOrBuildGraphStats(field2, walledWorldB);
        Assert.True(statsForeign2.Validated && statsForeign2.RejectedEdges > 0);
        var emptyFeatures = new MapFeatures();
        NavDistanceField.RegisterWarps(field2, emptyFeatures, walledWorldB);
        // Subsequent Build(field2, goal) MUST build against openWorldA, NOT the foreign walledWorldB!
        Assert.InRange(NavDistanceField.Build(field2, goal).DistanceAt(start), 383.5f, 384.5f);

        // Multi-core determinism check (>= 512 spans triggers Parallel.For chunked workers):
        // building two independent NavFields over the same large geometry must yield bit-identical edge counts & distances.
        var bigCol = new CollisionWorld();
        bigCol.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -32f), new Vector3(512f, 512f, 0f), SuperContents.Solid));
        bigCol.AddBrush(Brush.FromBox(new Vector3(-16f, -320f, 0f), new Vector3(16f, 320f, 192f), SuperContents.PlayerClip));
        bigCol.BuildGrid();
        NavField bigA = NavFieldBaker.Bake(bigCol, "w17_det_a", bigCol.GetGeometryHash());
        NavField bigB = NavFieldBaker.Bake(bigCol, "w17_det_b", bigCol.GetGeometryHash());
        Assert.True(bigA.SpanCount >= 512, "determinism test must exercise multi-core worker path (>= 512 spans)");
        var sA = NavDistanceField.GetOrBuildGraphStats(bigA);
        var sB = NavDistanceField.GetOrBuildGraphStats(bigB);
        Assert.Equal(sA.TotalSpans, sB.TotalSpans);
        Assert.Equal(sA.AdmittedEdges, sB.AdmittedEdges);
        Assert.Equal(sA.RejectedEdges, sB.RejectedEdges);
        NavDistanceField dfA = NavDistanceField.Build(bigA, new Vector3(320f, 0f, NavDistanceField.OriginAboveFloor));
        NavDistanceField dfB = NavDistanceField.Build(bigB, new Vector3(320f, 0f, NavDistanceField.OriginAboveFloor));
        Assert.Equal(dfA.ReachedSpans, dfB.ReachedSpans);
        Assert.Equal(dfA.Buffer, dfB.Buffer);
        Assert.Equal(dfA.NextBuffer, dfB.NextBuffer);
    }

    [Fact]
    public void Wave17_G1_RealMaps_GraphBuildLatencyAndConnectivitySmoke()
    {
        string? evalData = ResolveEvalDataRoot();
        if (evalData is null) return;

        string tmpCache = Path.Combine(Path.GetTempPath(), $"va_w17_g1_bench_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpCache);
        string existingCache = "/home/tasual/projects/VortexArena/_scratch/navfields";
        string[] trainMaps = { "stormkeep", "xoylent", "solarium", "runningman", "vorix", "courtfun" };

        void CopyCachedNavField(string map)
        {
            string srcPath = Path.Combine(existingCache, map + ".navfield");
            if (File.Exists(srcPath))
                File.Copy(srcPath, Path.Combine(tmpCache, map + ".navfield"), overwrite: true);
        }

        try
        {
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

    [Fact]
    public void Wave17_G1_Audit2_F1_LiveSealedPlayerClipWall_UnreachableAndPointAlongRouteBlocked()
    {
        // Reproduces Astra Finding #1 exact probe:
        // Sealed PlayerClip wall at X in [-8, +8] separating (-32, 0, 24) and (32, 0, 24) in a LIVE GameWorld.
        // Live direct-LOS / physical-floor fallback traces MUST use the PlayerClip-aware player mover so
        // DistanceAt >= 1e8f, IsReachable == false, and PointAlongRoute NEVER returns (32, 0, 24) across the wall.
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-192f, -192f, -32f), new Vector3(192f, 192f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(-8f, -192f, 0f), new Vector3(8f, 192f, 256f), SuperContents.PlayerClip));
        col.BuildGrid();

        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-32f, 0f, 24f)),
        }) { MapName = "w17_live_playerclip_sealed" };
        gw.Boot("dm", applyStartupOverrides: cv =>
        {
            cv.Set("bot_neural", "0");
            cv.Set("g_warmup", "0");
            cv.Set("g_start_delay", "0");
        });

        try
        {
            Vector3 from = new(-32f, 0f, NavDistanceField.OriginAboveFloor);
            Vector3 goal = new(32f, 0f, NavDistanceField.OriginAboveFloor);

            // Confirm live walking player trace hits the sealed PlayerClip wall at ~0.12451172.
            var playerMover = new Entity { Solid = Solid.SlideBox };
            TraceResult playerTr = gw.Services.Trace.Trace(
                from, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, goal, MoveFilter.NoMonsters, playerMover);
            Assert.True(playerTr.Fraction < 0.2f,
                $"sanity check: live player trace must stop at PlayerClip wall (~0.1245), got {playerTr.Fraction:F6}");

            NavField field = NavFieldBaker.Bake(col, "w17_live_playerclip_sealed", col.GetGeometryHash(), gw.Services.EntityTable.All);
            NavDistanceField dist = NavDistanceField.Build(field, goal);

            Assert.True(dist.DistanceAt(from) >= 1e8f,
                $"DistanceAt across sealed PlayerClip wall must be Unreachable (>= 1e8f), got {dist.DistanceAt(from)}");
            Assert.False(dist.IsReachable(from),
                "IsReachable across live sealed PlayerClip wall MUST be false");
            Vector3 pt = dist.PointAlongRoute(from, 128f);
            Assert.Equal(from, pt);
            Assert.True(pt.X < -8f,
                $"PointAlongRoute MUST NOT cross sealed PlayerClip wall x=-8..8 (returned {pt})");
            Assert.False(dist.TryResolvePhysicalFloorDistance(from, features: null, out _, out _),
                "TryResolvePhysicalFloorDistance MUST NOT cross sealed PlayerClip wall");

            var rib = new Vector3[NeuralObservation.RouteSamples];
            var haz = new float[NeuralObservation.RouteSamples];
            dist.SampleCorridorAndRibbon(from, 128f, NeuralObservation.RouteSpacing, rib, haz,
                out Vector3 near, out _, out float distHere);
            Assert.True(distHere >= 1e8f);
            Assert.Equal(from, near);
            Assert.Equal(from, rib[0]);

            // Positive control: same side of PlayerClip wall remains reachable.
            Assert.True(dist.IsReachable(new Vector3(64f, 0f, NavDistanceField.OriginAboveFloor)));
        }
        finally
        {
            gw.Shutdown();
        }

        // Adjacent step=1 thin PlayerClip wall (X in [12, 20]) between (0, 0, 24) and (32, 0, 24):
        // verify 3x3 pocket recovery ALSO blocks across the PlayerClip wall both live and offline!
        var thinCol = new CollisionWorld();
        thinCol.AddBrush(Brush.FromBox(new Vector3(-192f, -192f, -32f), new Vector3(192f, 192f, 0f), SuperContents.Solid));
        thinCol.AddBrush(Brush.FromBox(new Vector3(12f, -192f, 0f), new Vector3(20f, 192f, 256f), SuperContents.PlayerClip));
        thinCol.BuildGrid();

        NavField thinField = NavFieldBaker.Bake(thinCol, "w17_thin_playerclip_offline", thinCol.GetGeometryHash());
        NavDistanceField thinDist = NavDistanceField.Build(thinField, new Vector3(32f, 0f, NavDistanceField.OriginAboveFloor));
        Vector3 thinFrom = new(0f, 0f, NavDistanceField.OriginAboveFloor);
        Assert.Equal(NavDistanceField.Unreachable, thinDist.DistanceAt(thinFrom));
        Assert.False(thinDist.IsReachable(thinFrom),
            "offline 3x3 pocket recovery MUST NOT bypass adjacent thin PlayerClip wall");
        Assert.Equal(thinFrom, thinDist.PointAlongRoute(thinFrom, 128f));

        var thinGw = new GameWorld(thinCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", thinFrom),
        }) { MapName = "w17_thin_playerclip_live" };
        thinGw.Boot("dm", applyStartupOverrides: cv =>
        {
            cv.Set("bot_neural", "0");
            cv.Set("g_warmup", "0");
            cv.Set("g_start_delay", "0");
        });
        try
        {
            Assert.False(thinDist.IsReachable(thinFrom),
                "live 3x3 pocket recovery MUST NOT bypass adjacent thin PlayerClip wall");
            Assert.Equal(thinFrom, thinDist.PointAlongRoute(thinFrom, 128f));
        }
        finally
        {
            thinGw.Shutdown();
        }
    }

    [Fact]
    public void Wave17_G1_Audit2_F2_MapCourseSourceCache_InvalidatesOnAddBrushAndLethalHurtRegistration()
    {
        // Reproduces Astra Finding #2 exact probes:
        // MapCourseSource cached NavDistanceField MUST invalidate immediately on BOTH:
        //   (1) CollisionWorld.AddBrush(...) mutation (384 -> 1E+09 matching fresh build)
        //   (2) Post-build lethal trigger_hurt registration via RegisterWarps (455.45 -> 1E+09 matching fresh build).
        string tmpData = Path.Combine(Path.GetTempPath(), $"va_w17_f2_cache_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tmpData, "maps"));
        File.WriteAllBytes(Path.Combine(tmpData, "maps", "w17_dummy.bsp"), new byte[] { 0 });
        try
        {
            var src = new MapCourseSource(tmpData, mapList: "", allowHeldOutForEvalOnly: false);

            // Probe 2a: AddBrush invalidation.
            Vector3 start = new(-192f, 0f, NavDistanceField.OriginAboveFloor);
            Vector3 goal = new(192f, 0f, NavDistanceField.OriginAboveFloor);

            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(256f, 192f, 0f), SuperContents.Solid));
            col.BuildGrid();
            NavField field = NavFieldBaker.Bake(col, "w17_f2_addbrush", col.GetGeometryHash());

            NavDistanceField cachedBefore = src.GetOrBuildCachedDistanceField(field, goal);
            NavDistanceField cachedBeforeHit = src.GetOrBuildCachedDistanceField(field, goal);
            Assert.Same(cachedBefore, cachedBeforeHit); // sanity: field genuinely entered MapCourseSource._distCache
            Assert.InRange(cachedBefore.DistanceAt(start), 383.5f, 384.5f);

            // Mutate world with a sealed wall -> cached lookup MUST invalidate and match fresh build (Unreachable).
            col.AddBrush(Brush.FromBox(new Vector3(-16f, -192f, 0f), new Vector3(16f, 192f, 256f), SuperContents.Solid));
            NavDistanceField cachedAfter = src.GetOrBuildCachedDistanceField(field, goal);
            NavDistanceField freshAfter = NavDistanceField.Build(field, goal);
            Assert.Equal(NavDistanceField.Unreachable, freshAfter.DistanceAt(start));
            Assert.Equal(freshAfter.DistanceAt(start), cachedAfter.DistanceAt(start));

            // Probe 2b: Post-build lethal trigger_hurt registration via RegisterWarps (0 warps -> warpToken stays null!).
            var dropCol = new CollisionWorld();
            dropCol.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, 268f), new Vector3(0f, 192f, 300f), SuperContents.Solid));
            dropCol.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(384f, 192f, 0f), SuperContents.Solid));
            dropCol.BuildGrid();

            NavField dropField = NavFieldBaker.Bake(dropCol, "w17_f2_lethal_reg", dropCol.GetGeometryHash());
            Vector3 upperLedge = new(-32f, 0f, 300f + NavDistanceField.OriginAboveFloor);
            Vector3 lowerGoal = new(96f, 0f, NavDistanceField.OriginAboveFloor);

            NavDistanceField dropCachedBefore = src.GetOrBuildCachedDistanceField(dropField, lowerGoal);
            NavDistanceField dropCachedBeforeHit = src.GetOrBuildCachedDistanceField(dropField, lowerGoal);
            Assert.Same(dropCachedBefore, dropCachedBeforeHit); // sanity: drop field entered MapCourseSource._distCache
            float openDist = dropCachedBefore.DistanceAt(upperLedge);
            Assert.True(openDist < NavDistanceField.Unreachable && openDist > 200f,
                $"expected open drop distance before lethal trigger registration, got {openDist}");

            var lethalHurt = new Entity
            {
                ClassName = "trigger_hurt",
                AbsMin = new Vector3(-256f, -192f, 125f),
                AbsMax = new Vector3(384f, 192f, 150f),
                Dmg = 1000f,
                Active = MapMover.ActiveActive,
            };
            var hurtFeatures = new MapFeatures();
            hurtFeatures.Build(new[] { lethalHurt });
            NavDistanceField.RegisterWarps(dropField, hurtFeatures, dropCol);

            NavDistanceField dropCachedAfter = src.GetOrBuildCachedDistanceField(dropField, lowerGoal);
            NavDistanceField dropFreshAfter = NavDistanceField.Build(dropField, lowerGoal);
            Assert.Equal(NavDistanceField.Unreachable, dropFreshAfter.DistanceAt(upperLedge));
            Assert.Equal(dropFreshAfter.DistanceAt(upperLedge), dropCachedAfter.DistanceAt(upperLedge));
        }
        finally
        {
            if (Directory.Exists(tmpData)) Directory.Delete(tmpData, recursive: true);
        }
    }

    [Fact]
    public void Wave17_G1_Audit2_F3_ShareForThreadDivergentStaleAndForeignRegisterWarps_NeverPoisonOwner()
    {
        Vector3 start = new(-192f, 0f, NavDistanceField.OriginAboveFloor);
        Vector3 goal = new(192f, 0f, NavDistanceField.OriginAboveFloor);
        var emptyFeatures = new MapFeatures();

        // Probe 3(a): Divergent ShareForThread() copy mutated independently CANNOT produce the same
        // StaticGeometryVersion as the owner and CANNOT poison the owner's cached static graph!
        {
            // Sub-case 3(a)-i: Both owner and share mutated via AddBrush.
            var owner = new CollisionWorld();
            owner.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(256f, 192f, 0f), SuperContents.Solid));
            owner.BuildGrid();

            NavField field = NavFieldBaker.Bake(owner, "w17_f3a_addbrush", owner.GetGeometryHash());
            CollisionWorld divergentShare = owner.ShareForThread();

            owner.AddBrush(Brush.FromBox(new Vector3(-16f, -192f, 0f), new Vector3(16f, 192f, 256f), SuperContents.Solid));
            divergentShare.AddBrush(Brush.FromBox(new Vector3(900f, 900f, 0f), new Vector3(932f, 932f, 32f), SuperContents.Solid));
            Assert.NotEqual(owner.StaticGeometryVersion, divergentShare.StaticGeometryVersion);

            _ = NavDistanceField.GetOrBuildGraphStats(field, divergentShare);
            _ = NavDistanceField.RegisterWarps(field, emptyFeatures, divergentShare);

            Assert.Equal(NavDistanceField.Unreachable, NavDistanceField.Build(field, goal).DistanceAt(start));

            // Sub-case 3(a)-ii: Both owner and share mutated via SetChunkBrushes (same IdentityId!).
            var chunkOwner = new CollisionWorld();
            chunkOwner.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(256f, 192f, 0f), SuperContents.Solid));
            chunkOwner.BuildGrid();

            NavField chunkField = NavFieldBaker.Bake(chunkOwner, "w17_f3a_chunk", chunkOwner.GetGeometryHash());
            CollisionWorld chunkShare = chunkOwner.ShareForThread();

            chunkOwner.SetChunkBrushes(0, 0, 0, 256f, new[]
            {
                Brush.FromBox(new Vector3(-16f, -192f, 0f), new Vector3(16f, 192f, 256f), SuperContents.Solid),
            });
            chunkShare.SetChunkBrushes(4, 4, 0, 256f, new[]
            {
                Brush.FromBox(new Vector3(1024f, 1024f, 0f), new Vector3(1056f, 1056f, 32f), SuperContents.Solid),
            });
            Assert.NotEqual(chunkOwner.StaticGeometryVersion, chunkShare.StaticGeometryVersion);
            Assert.False(chunkOwner.HasSameStaticGeometryAs(chunkShare));

            _ = NavDistanceField.GetOrBuildGraphStats(chunkField, chunkShare);
            _ = NavDistanceField.RegisterWarps(chunkField, emptyFeatures, chunkShare);

            Assert.Equal(NavDistanceField.Unreachable, NavDistanceField.Build(chunkField, goal).DistanceAt(start));
        }

        // Probe 3(b): Stale ShareForThread() copy passed to RegisterWarps / graph build CANNOT override
        // owner's lethal drop (stays 1E+09, never reverts to open drop ~455.45)!
        {
            Vector3 upperLedge = new(-32f, 0f, 300f + NavDistanceField.OriginAboveFloor);
            Vector3 lowerGoal = new(96f, 0f, NavDistanceField.OriginAboveFloor);

            // Sub-case 3(b)-i: Owner gains a mid-shaft lava brush after ShareForThread snapshot.
            var dropOwner = new CollisionWorld();
            dropOwner.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, 268f), new Vector3(0f, 192f, 300f), SuperContents.Solid));
            dropOwner.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(384f, 192f, 0f), SuperContents.Solid));
            dropOwner.BuildGrid();

            NavField dropField = NavFieldBaker.Bake(dropOwner, "w17_f3b_stale_lava", dropOwner.GetGeometryHash());
            CollisionWorld staleShare = dropOwner.ShareForThread();

            dropOwner.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, 125f), new Vector3(384f, 192f, 150f), SuperContents.Lava));
            Assert.Equal(NavDistanceField.Unreachable, NavDistanceField.Build(dropField, lowerGoal).DistanceAt(upperLedge));

            _ = NavDistanceField.GetOrBuildGraphStats(dropField, staleShare);
            _ = NavDistanceField.RegisterWarps(dropField, emptyFeatures, staleShare);
            Assert.Equal(NavDistanceField.Unreachable, NavDistanceField.Build(dropField, lowerGoal).DistanceAt(upperLedge));

            // Sub-case 3(b)-ii: Owner has a lethal trigger_hurt + geometry update making staleShare stale;
            // passing staleShare with non-lethal/empty features MUST NOT clear owner's lethal hurt box!
            var hurtOwner = new CollisionWorld();
            hurtOwner.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, 268f), new Vector3(0f, 192f, 300f), SuperContents.Solid));
            hurtOwner.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(384f, 192f, 0f), SuperContents.Solid));
            hurtOwner.BuildGrid();

            var lethalEntity = new Entity
            {
                ClassName = "trigger_hurt",
                AbsMin = new Vector3(-256f, -192f, 125f),
                AbsMax = new Vector3(384f, 192f, 150f),
                Dmg = 1000f,
                Active = MapMover.ActiveActive,
            };
            NavField hurtField = NavFieldBaker.Bake(hurtOwner, "w17_f3b_stale_hurt", hurtOwner.GetGeometryHash(), new[] { lethalEntity });
            CollisionWorld staleHurtShare = hurtOwner.ShareForThread();

            // Mutate owner slightly so staleHurtShare is stale.
            hurtOwner.AddBrush(Brush.FromBox(new Vector3(900f, 900f, 0f), new Vector3(932f, 932f, 32f), SuperContents.Solid));
            Assert.Equal(NavDistanceField.Unreachable, NavDistanceField.Build(hurtField, lowerGoal).DistanceAt(upperLedge));

            var benignFeatures = new MapFeatures();
            benignFeatures.Build(Array.Empty<Entity>());
            _ = NavDistanceField.RegisterWarps(hurtField, benignFeatures, staleHurtShare);

            Assert.Equal(NavDistanceField.Unreachable, NavDistanceField.Build(hurtField, lowerGoal).DistanceAt(upperLedge));
        }

        // Probe 3(c): Foreign CollisionWorld with a Warpzone passed to RegisterWarps CANNOT alter owner
        // distance (must stay 384, never drop to 128)!
        {
            var ownerWorld = new CollisionWorld();
            ownerWorld.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(256f, 192f, 0f), SuperContents.Solid));
            ownerWorld.BuildGrid();

            var foreignWorld = new CollisionWorld();
            foreignWorld.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(256f, 192f, 0f), SuperContents.Solid));
            foreignWorld.BuildGrid();

            NavField ownerField = NavFieldBaker.Bake(ownerWorld, "w17_f3c_foreign_warp", ownerWorld.GetGeometryHash());
            Assert.InRange(NavDistanceField.Build(ownerField, goal).DistanceAt(start), 383.5f, 384.5f);

            var wzMgr = new WarpzoneManager();
            var wzIn = wzMgr.Add(new Warpzone
            {
                InOrigin = start,
                InAngles = Vector3.Zero,
                Trigger = new Entity
                {
                    ClassName = "trigger_warpzone",
                    AbsMin = start - new Vector3(32f, 32f, 24f),
                    AbsMax = start + new Vector3(32f, 32f, 48f),
                },
            });
            var wzOut = wzMgr.Add(new Warpzone
            {
                InOrigin = new Vector3(goal.X + NavField.CellSize, goal.Y, goal.Z),
                InAngles = new Vector3(0f, 180f, 0f),
                Trigger = new Entity
                {
                    ClassName = "trigger_warpzone",
                    AbsMin = goal - new Vector3(32f, 32f, 24f),
                    AbsMax = goal + new Vector3(32f, 32f, 48f),
                },
            });
            wzMgr.LinkPair(wzIn, wzOut);

            var warpFeatures = new MapFeatures();
            warpFeatures.Build(Array.Empty<Entity>(), wzMgr.Zones);

            // Foreign world MUST be rejected completely: 0 registered links, owner distance remains 384!
            (int fDests, int fSources) = NavDistanceField.RegisterWarps(ownerField, warpFeatures, foreignWorld);
            Assert.Equal(0, fDests);
            Assert.Equal(0, fSources);
            Assert.InRange(NavDistanceField.Build(ownerField, goal).DistanceAt(start), 383.5f, 384.5f);

            // Positive control: registering the same warpzone against the true owner world DOES take effect (~128).
            (int oDests, int oSources) = NavDistanceField.RegisterWarps(ownerField, warpFeatures, ownerWorld);
            Assert.True(oDests >= 1 && oSources >= 1);
            Assert.InRange(NavDistanceField.Build(ownerField, goal).DistanceAt(start), 127.5f, 128.5f);
        }
    }

    [Fact]
    public void Wave17_G1_Audit2_F4_DowngradingLastLethalTriggerHurt_1000To999_ClearsHazardMatchingFreshControl()
    {
        // Reproduces Astra Finding #4 exact probe:
        // Register lethal trigger_hurt (Dmg = 1000) blocking a 300u drop shaft (1E+09),
        // then downgrade to Dmg = 999 (yielding 0 lethal hurt boxes) and re-register ->
        // stale lethal hurt box MUST be cleared so distance matches fresh control!
        static CollisionWorld BuildDropWorld()
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, 268f), new Vector3(0f, 192f, 300f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(384f, 192f, 0f), SuperContents.Solid));
            col.BuildGrid();
            return col;
        }

        Vector3 upperLedge = new(-32f, 0f, 300f + NavDistanceField.OriginAboveFloor);
        Vector3 lowerGoal = new(96f, 0f, NavDistanceField.OriginAboveFloor);

        // Fresh control with Dmg = 999 (non-lethal).
        CollisionWorld ctrlWorld = BuildDropWorld();
        var ctrlHurt = new Entity
        {
            ClassName = "trigger_hurt",
            AbsMin = new Vector3(-256f, -192f, 125f),
            AbsMax = new Vector3(384f, 192f, 150f),
            Dmg = 999f,
            Active = MapMover.ActiveActive,
        };
        NavField ctrlField = NavFieldBaker.Bake(ctrlWorld, "w17_f4_ctrl", ctrlWorld.GetGeometryHash(), new[] { ctrlHurt });
        var ctrlFeats = new MapFeatures();
        ctrlFeats.Build(new[] { ctrlHurt });
        NavDistanceField.RegisterWarps(ctrlField, ctrlFeats, ctrlWorld);
        float freshControlDist = NavDistanceField.Build(ctrlField, lowerGoal).DistanceAt(upperLedge);
        Assert.True(freshControlDist < NavDistanceField.Unreachable && freshControlDist > 200f,
            $"control sanity: Dmg=999 must not block drop, got {freshControlDist}");

        string tmpData = Path.Combine(Path.GetTempPath(), $"va_w17_f4_downgrade_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tmpData, "maps"));
        File.WriteAllBytes(Path.Combine(tmpData, "maps", "w17_dummy.bsp"), new byte[] { 0 });
        try
        {
            var src = new MapCourseSource(tmpData, mapList: "", allowHeldOutForEvalOnly: false);

            // Target field: register Dmg = 1000 -> blocked (1E+09).
            CollisionWorld world = BuildDropWorld();
            NavField field = NavFieldBaker.Bake(world, "w17_f4_target", world.GetGeometryHash());
            var hurt = new Entity
            {
                ClassName = "trigger_hurt",
                AbsMin = new Vector3(-256f, -192f, 125f),
                AbsMax = new Vector3(384f, 192f, 150f),
                Dmg = 1000f,
                Active = MapMover.ActiveActive,
            };
            var feats = new MapFeatures();
            feats.Build(new[] { hurt });
            NavDistanceField.RegisterWarps(field, feats, world);

            Assert.Equal(NavDistanceField.Unreachable, NavDistanceField.Build(field, lowerGoal).DistanceAt(upperLedge));
            Assert.Equal(NavDistanceField.Unreachable, src.GetOrBuildCachedDistanceField(field, lowerGoal).DistanceAt(upperLedge));

            // Case 1: Downgrade Dmg 1000 -> 999, rebuild MapFeatures, re-register -> cleared, matches fresh control!
            hurt.Dmg = 999f;
            feats.Build(new[] { hurt });
            NavDistanceField.RegisterWarps(field, feats, world);

            Assert.Equal(freshControlDist, NavDistanceField.Build(field, lowerGoal).DistanceAt(upperLedge));
            Assert.Equal(freshControlDist, src.GetOrBuildCachedDistanceField(field, lowerGoal).DistanceAt(upperLedge));

            // Case 2: Re-upgrade to 1000 -> blocked again, then downgrade in-place WITHOUT rebuilding MapFeatures -> still clears!
            hurt.Dmg = 1000f;
            feats.Build(new[] { hurt });
            NavDistanceField.RegisterWarps(field, feats, world);
            Assert.Equal(NavDistanceField.Unreachable, NavDistanceField.Build(field, lowerGoal).DistanceAt(upperLedge));

            hurt.Dmg = 999f;
            NavDistanceField.RegisterWarps(field, feats, world);
            Assert.Equal(freshControlDist, NavDistanceField.Build(field, lowerGoal).DistanceAt(upperLedge));
            Assert.Equal(freshControlDist, src.GetOrBuildCachedDistanceField(field, lowerGoal).DistanceAt(upperLedge));

            // Case 3: Re-upgrade to 1000 -> blocked again, then clear with empty feature scan (0 features) -> clears!
            hurt.Dmg = 1000f;
            feats.Build(new[] { hurt });
            NavDistanceField.RegisterWarps(field, feats, world);
            Assert.Equal(NavDistanceField.Unreachable, NavDistanceField.Build(field, lowerGoal).DistanceAt(upperLedge));

            feats.Build(Array.Empty<Entity>());
            NavDistanceField.RegisterWarps(field, feats, world);
            Assert.Equal(freshControlDist, NavDistanceField.Build(field, lowerGoal).DistanceAt(upperLedge));
        }
        finally
        {
            if (Directory.Exists(tmpData)) Directory.Delete(tmpData, recursive: true);
        }
    }
}
