using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using VortexArena.Server.Bot.Neural;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Deterministic regression tests for Wave 12 C1 (reject lethal circuit placements in
/// <see cref="TrainingEnv.TryValidateCircuitPoint"/>): standable baked spans intersecting live active
/// <c>trigger_hurt</c> volumes, hull-edge and overhead overlaps, non-boxy wedge brushes, safe adjacent points,
/// valid 3-leg redraws across random/fixed/difficult circuit construction, fail-closed rejection when no safe
/// circuit exists, and separate course-filter counter reporting.
/// </summary>
[Collection("GlobalState")]
public sealed class Wave12CircuitValidationTests
{
    public Wave12CircuitValidationTests()
    {
        Api.Services = new EngineServices(new CollisionWorld());
        Cvars.RegisterDefaults();
    }

    private static Entity SpawnTriggerHurt(Vector3 mins, Vector3 maxs, float dmg = 10000f,
        int active = MapMover.ActiveActive)
    {
        Entity hurt = Api.Entities.Spawn();
        hurt.ClassName = "trigger_hurt";
        hurt.Solid = Solid.Trigger;
        hurt.Active = active;
        hurt.Dmg = dmg;
        Vector3 center = (mins + maxs) * 0.5f;
        Vector3 half = (maxs - mins) * 0.5f;
        hurt.Origin = center;
        hurt.Mins = -half;
        hurt.Maxs = half;
        hurt.AbsMin = mins;
        hurt.AbsMax = maxs;
        return hurt;
    }

    private static TrainingEnv CreateCircuitEnv(int seed, bool benchMode)
        => new(new TrainingEnv.Config
        {
            Agents = 1,
            TicksPerStep = 4,
            MaxSteps = 1800,
            Stage = CourseGenerator.Stage.WaypointCircuits,
            Seed = seed,
            BenchMode = benchMode,
            TraceFan = false,
        });

    [Fact]
    public void Wave12C1_TryValidateCircuitPoint_RejectsStandableSpanIntersectingActiveTriggerHurt_AndCountsRejections()
    {
        // Flat standable floor at Z = 0 baked WITHOUT entities so every span reports Standable only
        // (reproducing trident's baked NavField span intersecting a live trigger_hurt).
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-1024f, -1024f, -64f), new Vector3(1024f, 1024f, 0f), SuperContents.Solid));
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-512f, 0f, 24f)),
        }) { MapName = "w12_c1_points" };

        try
        {
            world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });

            NavField field = NavFieldBaker.Bake(col, "w12_c1_points", 1201UL);

            // 1) Active floor-level lethal trigger_hurt in [-64..64, -64..64, 0..32].
            SpawnTriggerHurt(new Vector3(-64f, -64f, 0f), new Vector3(64f, 64f, 32f), dmg: 10000f,
                active: MapMover.ActiveActive);

            // 2) Active overhead trigger_hurt at Z in [50..84] (above center Z=24 and floor+8 Z=8,
            //    but overlapping upper standing player hull Z in [0..69]).
            SpawnTriggerHurt(new Vector3(200f, -48f, 50f), new Vector3(280f, 48f, 84f), dmg: 1000f,
                active: MapMover.ActiveActive);

            // 3) Inactive trigger_hurt in [-320..-240, -48..48, 0..64] (must NOT reject).
            SpawnTriggerHurt(new Vector3(-320f, -48f, 0f), new Vector3(-240f, 48f, 64f), dmg: 10000f,
                active: MapMover.ActiveNot);

            // Confirm the baked NavField spans themselves report ONLY Standable (not Lethal/Harmful/Void).
            Assert.True(field.TrySampleBelow(new Vector3(0f, 0f, 24f), out FloorSpan centerSpan));
            Assert.True(centerSpan.Has(NavContent.Standable));
            Assert.False(centerSpan.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void));

            Assert.True(field.TrySampleBelow(new Vector3(74f, 0f, 24f), out FloorSpan edgeSpan));
            Assert.True(edgeSpan.Has(NavContent.Standable));
            Assert.False(edgeSpan.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void));

            TrainingEnv env = CreateCircuitEnv(seed: 1201, benchMode: true);
            Assert.Equal(0, env.RejectedCircuitLethalPlacements);

            // (a1) Center inside active trigger_hurt -> rejected & counted.
            Assert.False(env.TryValidateCircuitPoint(field, new Vector3(0f, 0f, 24f), out _),
                "standable span directly inside active trigger_hurt must be rejected");
            Assert.Equal(1, env.RejectedCircuitLethalPlacements);
            Assert.NotNull(env.CourseFilterStats);
            Assert.Contains("lethal-placement 1", env.CourseFilterStats);

            // (a2) Hull-edge overlap: origin X=74 is OUTSIDE [-64, 64], but player hull X in [58, 90] overlaps by 6 qu!
            Assert.False(env.TryValidateCircuitPoint(field, new Vector3(74f, 0f, 24f), out _),
                "player hull-edge overlap with active trigger_hurt (center outside) must be rejected");
            Assert.Equal(2, env.RejectedCircuitLethalPlacements);

            // (a3) 1-qu DP areagrid grazing touch: origin X=80.5 -> hull X in [64.5, 96.5], 0.5 qu from 64 (TriggerTouch fires!).
            Assert.False(env.TryValidateCircuitPoint(field, new Vector3(80.5f, 0f, 24f), out _),
                "1-qu areagrid grazing touch against active trigger_hurt must be rejected");
            Assert.Equal(3, env.RejectedCircuitLethalPlacements);

            // (a4) Overhead trigger_hurt intersecting upper standing hull (Z in [50..84] vs hull [0..69]).
            Assert.False(env.TryValidateCircuitPoint(field, new Vector3(240f, 0f, 24f), out _),
                "overhead active trigger_hurt intersecting standing player hull must be rejected");
            Assert.Equal(4, env.RejectedCircuitLethalPlacements);

            // (b1) Safe adjacent points strictly outside the hurt volume + 1-qu margin are accepted.
            Assert.True(env.TryValidateCircuitPoint(field, new Vector3(96f, 0f, 24f), out Vector3 safeEast),
                "safe adjacent point outside trigger_hurt must be accepted");
            Assert.InRange(safeEast.Z, 23f, 25f);
            Assert.True(env.TryValidateCircuitPoint(field, new Vector3(0f, 96f, 24f), out _));
            Assert.True(env.TryValidateCircuitPoint(field, new Vector3(-96f, 0f, 24f), out _));
            Assert.Equal(4, env.RejectedCircuitLethalPlacements);

            // (b2) Inactive trigger_hurt does not reject.
            Assert.True(env.TryValidateCircuitPoint(field, new Vector3(-280f, 0f, 24f), out _),
                "inactive trigger_hurt must not reject circuit placements");
            Assert.Equal(4, env.RejectedCircuitLethalPlacements);

            // Zero managed allocations on HullIntersectsActiveTriggerHurt (warmed).
            Vector3 mins = SpawnSystem.PlayerMins;
            Vector3 maxs = SpawnSystem.PlayerMaxs;
            _ = TrainingEnv.HullIntersectsActiveTriggerHurt(new Vector3(96f, 0f, 24f), mins, maxs);
            long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
                _ = TrainingEnv.HullIntersectsActiveTriggerHurt(new Vector3(96f, 0f, 24f), mins, maxs);
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
            Assert.Equal(0, allocDelta);
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void Wave12C1_NonBoxyWedgeTriggerHurt_AcceptsSafeCorner_RejectsInsideBrush()
    {
        // Mirrors ExactTriggerTouchTests (boil's diagonal trigger_hurt): box [0..100]^3 cut by x + y >= 100.
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -64f), new Vector3(512f, 512f, 0f), SuperContents.Solid));
        col.BuildGrid();

        Brush box = Brush.FromBox(Vector3.Zero, new Vector3(100f), SuperContents.Solid);
        Vector3 n = Vector3.Normalize(new Vector3(-1f, -1f, 0f));
        var sides = box.Sides.ToList();
        sides.Add(new BrushPlane(n, Vector3.Dot(n, new Vector3(50f, 50f, 0f))));
        var wedge = new Brush(sides.ToArray(), box.Points, box.EdgeDirs, SuperContents.Solid);
        var submodel = new BspCollisionBuilder.Submodel("*1", Vector3.Zero, new Vector3(100f), new[] { wedge });

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-256f, 0f, 24f)),
        })
        {
            MapName = "w12_c1_wedge",
            BrushModels = new[] { submodel },
        };

        try
        {
            world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });
            NavField field = NavFieldBaker.Bake(col, "w12_c1_wedge", 1202UL);

            Entity wedgeHurt = Api.Entities.Spawn();
            wedgeHurt.Model = "*1";
            Triggers.HurtSetup(wedgeHurt);

            TrainingEnv env = CreateCircuitEnv(seed: 1202, benchMode: true);

            // Safe cut-away corner of bbox (20, 20, 24): inside AABB [0..100], clear of diagonal brush x+y >= 100.
            Assert.True(env.TryValidateCircuitPoint(field, new Vector3(20f, 20f, 24f), out _),
                "safe cut-away corner of non-boxy wedge trigger_hurt must not be falsely rejected");
            Assert.Equal(0, env.RejectedCircuitLethalPlacements);

            // Inside the real diagonal prism (80, 80, 24): must be rejected and counted.
            Assert.False(env.TryValidateCircuitPoint(field, new Vector3(80f, 80f, 24f), out _),
                "point inside non-boxy wedge trigger_hurt brush must be rejected");
            Assert.Equal(1, env.RejectedCircuitLethalPlacements);
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void Wave12C1_CircuitRedraw_SucceedsAroundLethalAnchors_AndFailsClosedWhenNoneSafe()
    {
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-1536f, -1536f, -64f), new Vector3(1536f, 1536f, 0f), SuperContents.Solid));
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-900f, -900f, 24f)),
        }) { MapName = "w12_c1_redraw" };

        try
        {
            world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });

            // Bake WITHOUT entities so every anchor sits on a Standable span.
            NavField field = NavFieldBaker.Bake(col, "w12_c1_redraw", 1203UL);

            // Active lethal trigger_hurt covering center [-200..200, -200..200, 0..64].
            SpawnTriggerHurt(new Vector3(-200f, -200f, 0f), new Vector3(200f, 200f, 64f), dmg: 10000f,
                active: MapMover.ActiveActive);

            Vector3 lethalCenter = new(0f, 0f, 24f);
            Vector3 lethalEdge = new(210f, 0f, 24f); // center outside [-200..200], hull X in [194..226] overlaps!
            Vector3 safeA = new(-900f, -900f, 24f);
            Vector3 safeB = new(900f, -900f, 24f);
            Vector3 safeC = new(900f, 900f, 24f);
            Vector3 safeD = new(-900f, 900f, 24f);

            var mixedMap = new MapCourseSource.PreparedMap
            {
                Name = "w12_c1_redraw_mixed",
                World = col,
                Field = field,
                Anchors = new List<Vector3> { lethalCenter, lethalEdge, safeA, safeB, safeC, safeD },
            };

            // 1) Valid 3-leg random redraw succeeds for BOTH BenchMode=true (eval) and BenchMode=false (training),
            //    rejecting lethal anchors and selecting strictly safe spawn + checkpoints.
            long totalRejectionsAcrossSeeds = 0;
            for (int mode = 0; mode < 2; mode++)
            {
                bool bench = mode == 0;
                for (int seed = 100; seed < 112; seed++)
                {
                    TrainingEnv env = CreateCircuitEnv(seed, benchMode: bench);
                    var plan = new RoutePlan();
                    Assert.True(env.TryBuildRandomCircuit(mixedMap, targetLegs: 3, plan, out Vector3 spawn),
                        $"valid 3-leg circuit redraw must succeed (bench={bench}, seed={seed})");
                    Assert.Equal(3, plan.Count);

                    Assert.False(TrainingEnv.HullIntersectsActiveTriggerHurt(
                        spawn, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs),
                        "redrawn circuit spawn must not intersect active trigger_hurt");
                    for (int leg = 0; leg < plan.Count; leg++)
                    {
                        Assert.False(TrainingEnv.HullIntersectsActiveTriggerHurt(
                            plan.Legs[leg].GoalPos, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs),
                            $"redrawn circuit checkpoint leg {leg} must not intersect active trigger_hurt");
                    }
                    totalRejectionsAcrossSeeds += env.RejectedCircuitLethalPlacements;
                }
            }
            Assert.True(totalRejectionsAcrossSeeds > 0,
                "circuit redraws over mixed anchor pool must hit and count lethal-placement rejections");

            // 2) Fixed circuit fails closed when any checkpoint hits the lethal volume (center or hull-edge),
            //    and succeeds when all checkpoints + spawn are clear.
            {
                TrainingEnv env = CreateCircuitEnv(seed: 201, benchMode: true);
                var plan = new RoutePlan();
                Assert.False(env.TryBuildFixedCircuit(mixedMap, new[] { safeA, lethalEdge, safeC }, plan, out _),
                    "fixed circuit with hull-edge lethal checkpoint must fail closed");
                Assert.Equal(0, plan.Count);
                Assert.True(env.RejectedCircuitLethalPlacements >= 1);

                Assert.True(env.TryBuildFixedCircuit(mixedMap, new[] { safeA, safeB, safeC }, plan, out Vector3 fixedSpawn),
                    "fixed circuit with all safe checkpoints must succeed");
                Assert.Equal(3, plan.Count);
                Assert.False(TrainingEnv.HullIntersectsActiveTriggerHurt(
                    fixedSpawn, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs));
            }

            // 3) Fails closed when NO safe circuit can be constructed (all anchors hit active trigger_hurt).
            var allLethalMap = new MapCourseSource.PreparedMap
            {
                Name = "w12_c1_all_lethal",
                World = col,
                Field = field,
                Anchors = new List<Vector3>
                {
                    new(-150f, -150f, 24f),
                    new(150f, -150f, 24f),
                    new(150f, 150f, 24f),
                    new(-150f, 150f, 24f),
                    lethalEdge,
                },
            };

            {
                TrainingEnv env = CreateCircuitEnv(seed: 301, benchMode: true);
                var plan = new RoutePlan();
                Assert.False(env.TryBuildRandomCircuit(allLethalMap, targetLegs: 3, plan, out _),
                    "random circuit construction must fail closed when no safe anchor exists");
                Assert.Equal(0, plan.Count);
                Assert.True(env.RejectedCircuitLethalPlacements > 0,
                    "failed circuit construction must record lethal-placement rejections");
                Assert.Contains("lethal-placement", env.CourseFilterStats!);
            }

            // 4) Fails closed even with 1 safe anchor when no 3-leg circuit can be formed without lethal points.
            var insufficientSafeMap = new MapCourseSource.PreparedMap
            {
                Name = "w12_c1_insufficient_safe",
                World = col,
                Field = field,
                Anchors = new List<Vector3> { safeA, lethalCenter, lethalEdge, new(-100f, 100f, 24f) },
            };

            {
                TrainingEnv env = CreateCircuitEnv(seed: 302, benchMode: false);
                var plan = new RoutePlan();
                Assert.False(env.TryBuildRandomCircuit(insufficientSafeMap, targetLegs: 3, plan, out _),
                    "random circuit construction must fail closed when safe anchors cannot form 3 legs");
                Assert.Equal(0, plan.Count);
                Assert.True(env.RejectedCircuitLethalPlacements > 0);
            }
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void Wave12C1_DifficultCircuit_RejectsLethalElevationAnchors_AndFailsClosed()
    {
        // Two-tier arena: lower floor Z = 0, step-connected staircase rising to upper terrace Z = 192
        // (>= 160 qu elevation change so IsDifficultCircuitLeg returns true).
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-1200f, -1200f, -64f), new Vector3(1200f, 1200f, 0f), SuperContents.Solid));
        // 12 walkable 16-qu steps from X = 0..384 rising Z = 16..192 across Y in [-400, 400].
        for (int step = 0; step < 12; step++)
        {
            float x0 = step * 32f;
            float zTop = (step + 1) * 16f;
            col.AddBrush(Brush.FromBox(new Vector3(x0, -400f, 0f), new Vector3(1200f, 400f, zTop), SuperContents.Solid));
        }
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-800f, 0f, 24f)),
        }) { MapName = "w12_c1_difficult" };

        try
        {
            world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });
            NavField field = NavFieldBaker.Bake(col, "w12_c1_difficult", 1204UL);

            // Active trigger_hurt covering the southern upper terrace (Y in [-380, -40], Z in [192, 260]).
            Entity upperHurt1 = SpawnTriggerHurt(new Vector3(500f, -380f, 192f), new Vector3(1100f, -40f, 260f),
                dmg: 10000f, active: MapMover.ActiveActive);

            Vector3 lowA = new(-900f, -300f, 24f);
            Vector3 lowB = new(-400f, 0f, 24f);
            Vector3 lowC = new(-900f, 300f, 24f);
            Vector3 highLethal = new(800f, -200f, 216f);
            Vector3 highSafe = new(800f, 200f, 216f);

            var map = new MapCourseSource.PreparedMap
            {
                Name = "w12_c1_difficult",
                World = col,
                Field = field,
                Anchors = new List<Vector3> { lowA, lowB, lowC, highLethal, highSafe },
            };

            TrainingEnv env = CreateCircuitEnv(seed: 401, benchMode: false);
            var plan = new RoutePlan();
            Assert.True(env.TryBuildDifficultCircuit(map, targetLegs: 3, plan, out Vector3 spawn),
                "difficult circuit should succeed via safe upper terrace anchor while rejecting lethal upper anchor");
            Assert.True(plan.Count >= 3);
            Assert.False(TrainingEnv.HullIntersectsActiveTriggerHurt(
                spawn, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs));
            for (int i = 0; i < plan.Count; i++)
            {
                Assert.False(TrainingEnv.HullIntersectsActiveTriggerHurt(
                    plan.Legs[i].GoalPos, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs));
            }

            // Now cover the remaining safe upper anchor too -> no valid difficult (>= 160 qu) leg remains -> fail closed!
            Entity upperHurt2 = SpawnTriggerHurt(new Vector3(500f, 40f, 192f), new Vector3(1100f, 380f, 260f),
                dmg: 10000f, active: MapMover.ActiveActive);
            Assert.False(upperHurt1.IsFreed);
            Assert.False(upperHurt2.IsFreed);

            TrainingEnv failEnv = CreateCircuitEnv(seed: 402, benchMode: false);
            var failPlan = new RoutePlan();
            Assert.False(failEnv.TryBuildDifficultCircuit(map, targetLegs: 3, failPlan, out _),
                "difficult circuit must fail closed when all elevated anchors intersect active trigger_hurt");
            Assert.Equal(0, failPlan.Count);
            Assert.True(failEnv.RejectedCircuitLethalPlacements > 0);
        }
        finally
        {
            world.Shutdown();
        }
    }
}
