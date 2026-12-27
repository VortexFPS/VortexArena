using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Scoring;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

/// <summary>
/// Wave 15 F1 + F2 verification suite:
/// <list type="bullet">
///   <item><b>F2-A:</b> Training vs live <see cref="NavField"/> hazard/mover entity baking parity,
///     Q3 <see cref="Q3SurfaceFlags.Sky"/> void stamping, and <see cref="NavFieldIo.Version"/> v2-&gt;v3 cache invalidation.</item>
///   <item><b>F2-B:</b> Shared bounded physical-floor-supported navigation/recovery fallback (synthetic + real
///     <c>monstrosity_a6</c> at <c>(889, 737, 52)</c>) with strict hull/hazard safety and zero allocations.</item>
///   <item><b>F1:</b> Paired benchmark opening determinism (clean episode-0 reset for movers/CTF scores) and
///     deterministic unique <c>pair_key</c> / <c>occurrence_index</c> alongside verbatim canonical <c>scenario_id</c>.</item>
/// </list>
/// </summary>
[Collection("GlobalState")]
public sealed class Wave15F1F2DeterminismAndNavTests
{
    private const string EvalDataRoot = "/home/tasual/.tasual/scratch/01a2a404fbcc72fd926a/eval_data";

    private readonly ITestOutputHelper _out;

    public Wave15F1F2DeterminismAndNavTests(ITestOutputHelper output) => _out = output;

    private static string? ResolveEvalDataRoot()
        => Directory.Exists(Path.Combine(EvalDataRoot, "maps")) ? EvalDataRoot : null;

    // =============================================================================================
    // F2-A: NavFieldIo v3 cache invalidation, BSP entity baking parity, Q3 sky void channel, Lumia2
    // =============================================================================================

    [Fact]
    public void F2A_NavFieldIo_Version3_RejectsStaleV2_And_PreservesGeometryHash()
    {
        Assert.Equal(3, NavFieldIo.Version);

        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-128f, -128f, -32f), new Vector3(128f, 128f, 0f), SuperContents.Solid));
        col.BuildGrid();

        ulong hash1 = NavFieldIo.GeometryHash(col);
        ulong hash2 = NavFieldIo.GeometryHash(col);
        Assert.Equal(hash1, hash2);

        NavField baked = NavFieldBaker.Bake(col, "f2a_v3_test", hash1);
        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            NavFieldIo.Write(ms, baked);
            bytes = ms.ToArray();
        }
        Assert.Equal(3, BitConverter.ToInt32(bytes, 4));

        // v3 loads cleanly.
        using (var ms = new MemoryStream(bytes))
        {
            NavField? reloaded = NavFieldIo.Read(ms);
            Assert.NotNull(reloaded);
            Assert.Equal(hash1, reloaded!.GeometryHash);
            Assert.Equal(baked.SpanCount, reloaded.SpanCount);
        }

        // Stale v2 and v1 caches MUST be rejected so they re-bake with entities.
        foreach (int oldVer in new[] { 1, 2 })
        {
            byte[] stale = (byte[])bytes.Clone();
            BitConverter.TryWriteBytes(stale.AsSpan(4, 4), oldVer);
            using var ms = new MemoryStream(stale);
            Assert.Null(NavFieldIo.Read(ms));
        }
    }

    [Fact]
    public void F2A_BuildNavBakeEntities_ResolvesSubmodelsOriginDefaultDmg_And_Q3SkySetsVoid()
    {
        // Build a synthetic room with:
        //  - normal solid floor at Z=0
        //  - Q3SURF_SKY floor brush (Contents=Solid only, SurfaceFlags=Q3SurfaceFlags.Sky) at Y in [-256..-128]
        //  - submodel *1 lethal trigger_hurt (omitted dmg -> default 10000 in Xonotic, 5 in q3compat!)
        //  - submodel *2 nonlethal trigger_hurt (dmg=20) with non-zero origin offset
        //  - submodel *3 func_bobbing with non-zero origin offset
        //  - submodel *4 func_door
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -128f, -32f), new Vector3(256f, 256f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -32f), new Vector3(256f, -128f, 0f),
            SuperContents.Solid, Q3SurfaceFlags.Sky));
        col.BuildGrid();

        var submodels = new List<BspCollisionBuilder.Submodel>
        {
            new("*1", new Vector3(64f, -32f, -8f), new Vector3(160f, 32f, 64f), Array.Empty<Brush>()),
            new("*2", new Vector3(-32f, -32f, -8f), new Vector3(32f, 32f, 64f), Array.Empty<Brush>()),
            new("*3", new Vector3(-32f, -32f, -8f), new Vector3(32f, 32f, 64f), Array.Empty<Brush>()),
            new("*4", new Vector3(-160f, 96f, -8f), new Vector3(-96f, 160f, 64f), Array.Empty<Brush>()),
        };

        var hurtDefault = new EntityDict("trigger_hurt");
        hurtDefault.Fields["model"] = "*1"; // omitted dmg -> 10000 on Xonotic, 5 on q3compat

        var hurtOffset = new EntityDict("trigger_hurt", new Vector3(-128f, 0f, 0f));
        hurtOffset.Fields["model"] = "*2";
        hurtOffset.Fields["dmg"] = "20";

        var bobber = new EntityDict("func_bobbing", new Vector3(0f, 128f, 0f));
        bobber.Fields["model"] = "*3";

        var door = new EntityDict("func_door");
        door.Fields["model"] = "*4";

        var dicts = new List<EntityDict> { hurtDefault, hurtOffset, bobber, door };

        // Xonotic mode: omitted dmg defaults to 10000 -> Lethal.
        List<Entity> xonEntities = MapCourseSource.BuildNavBakeEntities(dicts, submodels, q3compat: false);
        Assert.Equal(4, xonEntities.Count);
        Assert.Equal(10000f, xonEntities[0].Dmg);
        Assert.Equal(20f, xonEntities[1].Dmg);
        Assert.Equal(new Vector3(-160f, -32f, -8f), xonEntities[1].AbsMin);
        Assert.Equal(new Vector3(-96f, 32f, 64f), xonEntities[1].AbsMax);

        // q3compat mode: omitted dmg defaults to 5 -> Harmful (NOT Lethal).
        List<Entity> q3Entities = MapCourseSource.BuildNavBakeEntities(dicts, submodels, q3compat: true);
        Assert.Equal(5f, q3Entities[0].Dmg);

        ulong hash = NavFieldIo.GeometryHash(col);
        NavField xonField = NavFieldBaker.Bake(col, "f2a_xon", hash, xonEntities);
        NavField q3Field = NavFieldBaker.Bake(col, "f2a_q3", hash, q3Entities);

        // Lethal trigger_hurt (omitted dmg on Xonotic) -> Lethal, NOT Standable.
        Assert.True(xonField.TrySampleBelow(new Vector3(96f, 0f, 24f), out FloorSpan lethalSp));
        Assert.True(lethalSp.Has(NavContent.Lethal));
        Assert.False(lethalSp.Has(NavContent.Standable));

        // Same entity in q3compat -> Harmful (dmg=5), still Standable.
        Assert.True(q3Field.TrySampleBelow(new Vector3(96f, 0f, 24f), out FloorSpan q3Sp));
        Assert.False(q3Sp.Has(NavContent.Lethal));
        Assert.True(q3Sp.Has(NavContent.Harmful));

        // Origin-offset nonlethal trigger_hurt -> Harmful at (-128, 0).
        Assert.True(xonField.TrySampleBelow(new Vector3(-128f, 0f, 24f), out FloorSpan harmSp));
        Assert.True(harmSp.Has(NavContent.Harmful));
        Assert.False(harmSp.Has(NavContent.Lethal));

        // Origin-offset func_bobbing -> Mover at (0, 128), func_door -> Mover at (-128, 128).
        Assert.True(xonField.TrySampleBelow(new Vector3(0f, 128f, 24f), out FloorSpan bobSp));
        Assert.True(bobSp.Has(NavContent.Mover));
        Assert.True(xonField.TrySampleBelow(new Vector3(-128f, 128f, 24f), out FloorSpan doorSp));
        Assert.True(doorSp.Has(NavContent.Mover));

        // Q3SurfaceFlags.Sky floor -> Void, NOT Standable, and populates patch void channel (ch4 = 1.0).
        Assert.True(xonField.TrySampleBelow(new Vector3(0f, -192f, 24f), out FloorSpan skySp));
        Assert.True(skySp.Has(NavContent.Void));
        Assert.False(skySp.Has(NavContent.Standable));

        var patch = new float[NavField.PatchFloats];
        xonField.SampleLocalPatch(new Vector3(0f, -192f, 24f), Vector3.UnitX, patch);
        int center = (2 * NavField.PatchGridDim + 2) * NavField.PatchChannels;
        Assert.Equal(1f, patch[center + 0]); // valid
        Assert.Equal(0f, patch[center + 3]); // not standable
        Assert.Equal(1f, patch[center + 4]); // explicit void channel (obs 326+8k) == 1.0
    }

    [Fact]
    public void F2A_RealMap_Lumia2_TrainingMatchesLiveNeuralBotService_PitFloorIsLethalVoid()
    {
        string? evalData = ResolveEvalDataRoot();
        if (evalData is null || !File.Exists(Path.Combine(evalData, "maps", "vampy_Lumia2v3.pk3")))
            return;

        string tmpCache = Path.Combine(Path.GetTempPath(), $"va_f2a_lumia2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpCache);
        try
        {
            var src = new MapCourseSource(evalData, "Lumia2", allowHeldOutForEvalOnly: true)
            {
                CacheDir = tmpCache,
            };
            MapCourseSource.PreparedMap? pm = src.Prepare("Lumia2");
            Assert.NotNull(pm);

            var world = new GameWorld(pm!.World, pm.Entities)
            {
                MapName = "Lumia2",
                BrushModels = pm.Submodels,
                MapBsp = pm.Bsp,
                PreloadedServerConfig = src.ServerConfig,
                PreloadedBspSurfaces = pm.Surfaces,
                ConfigReader = p => src.Vfs.Exists(p) ? src.Vfs.ReadText(p) : null,
            };
            try
            {
                world.Boot("ctf", applyStartupOverrides: cv =>
                {
                    cv.Set("bot_neural", "0");
                    cv.Set("g_warmup", "0");
                    cv.Set("g_start_delay", "0");
                });

                ulong hash = NavFieldIo.GeometryHash(pm.World);
                NavField liveField = NavFieldBaker.BakeParallel(
                    pm.World, "Lumia2", hash, new List<Entity>(world.Services.EntityTable.All),
                    threads: src.BakeThreads);

                // Training/benchmark NavField MUST match live NeuralBotService bit-for-bit across every span!
                Assert.Equal(liveField.GeometryHash, pm.Field.GeometryHash);
                Assert.Equal(liveField.Width, pm.Field.Width);
                Assert.Equal(liveField.Height, pm.Field.Height);
                Assert.Equal(liveField.SpanCount, pm.Field.SpanCount);

                int lethalCount = 0, voidCount = 0, moverCount = 0;
                for (int y = 0; y < liveField.Height; y++)
                {
                    for (int x = 0; x < liveField.Width; x++)
                    {
                        ReadOnlySpan<FloorSpan> liveCol = liveField.Column(x, y);
                        ReadOnlySpan<FloorSpan> trainCol = pm.Field.Column(x, y);
                        Assert.Equal(liveCol.Length, trainCol.Length);
                        for (int i = 0; i < liveCol.Length; i++)
                        {
                            Assert.Equal(liveCol[i].FloorZ, trainCol[i].FloorZ);
                            Assert.Equal(liveCol[i].CeilZ, trainCol[i].CeilZ);
                            Assert.Equal(liveCol[i].SlopeDot, trainCol[i].SlopeDot);
                            Assert.Equal(liveCol[i].Content, trainCol[i].Content);
                            Assert.Equal(liveCol[i].JumpReachMask, trainCol[i].JumpReachMask);
                            if (trainCol[i].Has(NavContent.Lethal)) lethalCount++;
                            if (trainCol[i].Has(NavContent.Void)) voidCount++;
                            if (trainCol[i].Has(NavContent.Mover)) moverCount++;
                        }
                    }
                }
                Assert.True(lethalCount > 100000, $"expected Lumia2 pit trigger_hurt to stamp Lethal spans (got {lethalCount})");
                Assert.True(voidCount > 100000, $"expected Lumia2 sky pit to stamp Void spans (got {voidCount})");
                Assert.True(moverCount > 0, $"expected Lumia2 movers to stamp Mover spans (got {moverCount})");

                // Specific Astra probe point: pit floor under (1647, 514, 64) at Z=-3072.
                Vector3 probePt = new(1647f, 514f, 64f);
                Assert.True(pm.Field.TrySampleBelow(probePt, out FloorSpan pitSpan));
                Assert.Equal(-3072, pitSpan.FloorZ);
                Assert.True(pitSpan.Has(NavContent.Lethal), "Lumia2 pit floor at Z=-3072 must be Lethal");
                Assert.True(pitSpan.Has(NavContent.Void), "Lumia2 pit floor at Z=-3072 must be Void");
                Assert.False(pitSpan.Has(NavContent.Standable), "Lumia2 pit floor at Z=-3072 must NOT be Standable");

                var patch = new float[NavField.PatchFloats];
                pm.Field.SampleLocalPatch(probePt, Vector3.UnitX, patch);
                int center = (2 * NavField.PatchGridDim + 2) * NavField.PatchChannels;
                Assert.Equal(1f, patch[center + 0]);   // valid
                Assert.Equal(0f, patch[center + 3]);   // not standable
                Assert.Equal(1f, patch[center + 4]);   // explicit void channel (obs 326+8k) == 1.0!
                Assert.Equal(0.5f, patch[center + 5]); // lethal non-lava trigger_hurt == 0.5

                _out.WriteLine($"Lumia2 parity OK: spans={pm.Field.SpanCount} lethal={lethalCount} void={voidCount} mover={moverCount} pit={pitSpan.FloorZ}:{(NavContent)pitSpan.Content}");
            }
            finally
            {
                world.Shutdown();
            }
        }
        finally
        {
            if (Directory.Exists(tmpCache)) Directory.Delete(tmpCache, recursive: true);
        }
    }

    // =============================================================================================
    // F2-B: Physical-floor-supported navigation / recovery fallback (synthetic + monstrosity_a6)
    // =============================================================================================

    [Fact]
    public void F2B_PhysicalFloorFallback_SyntheticTruncatedColumn_RecoversSafelyAndEnforcesHazardWallGates()
    {
        // Build 5 stacked slabs over X in [-48..48], Y in [-48..48] so NavField.MaxSpansPerColumn (4)
        // truncates the bottom solid floor at Z=0 in the center column (0, 0), while X in [48..256] has
        // open headroom with a standable finite-route span at Z=0!
        var col = new CollisionWorld();
        // Continuous solid floor across [-256..256, -256..256] at Z=0.
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -32f), new Vector3(256f, 256f, 0f), SuperContents.Solid));
        // Four overhead slabs ONLY over X in [-48..48], Y in [-48..48] (Z=120, 220, 320, 420) -> 4 spans above Z=0.
        col.AddBrush(Brush.FromBox(new Vector3(-48f, -48f, 112f), new Vector3(48f, 48f, 120f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(-48f, -48f, 212f), new Vector3(48f, 48f, 220f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(-48f, -48f, 312f), new Vector3(48f, 48f, 320f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(-48f, -48f, 412f), new Vector3(48f, 48f, 420f), SuperContents.Solid));
        // Blocking wall on -X side at X in [-60..-48], Y in [-256..256], Z in [0..112].
        col.AddBrush(Brush.FromBox(new Vector3(-60f, -256f, 0f), new Vector3(-48f, 256f, 112f), SuperContents.Solid));
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(160f, 0f, 24f)),
        }) { MapName = "f2b_trunc_test" };

        try
        {
            world.Boot("dm", applyStartupOverrides: cv =>
            {
                cv.Set("bot_neural", "0");
                cv.Set("g_warmup", "0");
                cv.Set("g_start_delay", "0");
            });

            NavField field = NavFieldBaker.Bake(col, "f2b_trunc_test", NavFieldIo.GeometryHash(col),
                world.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(192f, 0f, 24f));

            Vector3 origin = new(0f, 0f, 24f);
            // Confirm exact column (0, 0) truncated the Z=0 span because 4 overhead slabs filled MaxSpansPerColumn.
            Assert.False(field.TrySampleBelow(origin, out _), "expected bottom span at Z=0 to be truncated by 4 overhead slabs");
            Assert.True(route.DistanceAt(origin) >= NavDistanceField.Unreachable);

            // Physical-floor fallback MUST resolve safely to the open finite-route span on +X (not through the -X wall).
            Assert.True(route.IsReachable(origin, features));
            Assert.True(route.TryResolvePhysicalFloorDistance(origin, features, out Vector3 snapped, out float fbDist));
            Assert.True(fbDist < NavDistanceField.Unreachable && fbDist > 0f);
            Assert.True(snapped.X > 0f, $"expected fallback to snap onto unobstructed +X side, got {snapped}");

            var ribPts = new Vector3[NeuralObservation.RouteSamples];
            var ribHaz = new float[NeuralObservation.RouteSamples];
            var ribExt = new float[NeuralObservation.RibbonExtraFloats];
            route.SampleCompositeCorridorAndRibbon(origin, null, 320f, NeuralObservation.RouteSpacing,
                ribPts, ribHaz, ribExt, out Vector3 near, out Vector3 far, out float distHere,
                isAirborne: false, features: features);
            Assert.True(distHere < NavDistanceField.Unreachable);
            Assert.True(near.X > origin.X + 32f, $"expected corridorNear to advance toward goal on +X, got {near}");

            // Zero per-tick heap allocations after JIT warmup.
            for (int i = 0; i < 64; i++)
                route.TryResolvePhysicalFloorDistance(origin, features, out _, out _);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++)
                route.TryResolvePhysicalFloorDistance(origin, features, out _, out _);
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, allocAfter - allocBefore);

            // NeuralStagnantDetour MUST accept the physical-floor-supported path and NOT count unreachable decisions.
            Player bot = world.Clients.ClientConnect(isBot: true, netName: "f2b_bot").Player;
            bot.Origin = origin;
            bot.OldOrigin = origin;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Flags |= EntFlags.OnGround;
            Assert.True(NeuralStagnantDetour.IsHullAndFloorSafe(bot, origin, snapped, bot.Mins, bot.Maxs, field, features));

            var detour = new NeuralStagnantDetour();
            detour.Reset(origin, float.MaxValue);
            for (int s = 0; s < 30; s++)
                detour.Update(bot, field, route, new Vector3(192f, 0f, 24f), enabled: true, out _, features);
            Assert.Equal(0, detour.UnreachableDecisions);

            // Negative safety gate 1: airborne 80 qu above floor (outside 32u support range) MUST NOT use floor fallback.
            Assert.False(route.TryResolvePhysicalFloorDistance(new Vector3(0f, 0f, 104f), features, out _, out _));

            // Negative safety gate 2: trigger_hurt overlapping origin MUST be rejected by fallback!
            Entity hurt = Api.Entities.Spawn();
            hurt.ClassName = "trigger_hurt";
            hurt.Origin = origin;
            hurt.Mins = new Vector3(-24f, -24f, -24f);
            hurt.Maxs = new Vector3(24f, 24f, 48f);
            hurt.AbsMin = hurt.Origin + hurt.Mins;
            hurt.AbsMax = hurt.Origin + hurt.Maxs;
            hurt.Dmg = 1000f;
            var hurtFeatures = new MapFeatures();
            hurtFeatures.Build(world.Services.EntityTable.All, world.Warpzones.Zones);
            Assert.False(route.TryResolvePhysicalFloorDistance(origin, hurtFeatures, out _, out _),
                "physical-floor fallback MUST fail closed when origin overlaps trigger_hurt");
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void F2B_RealMap_MonstrosityA6_At889_737_52_ResolvesValidRouteAndRecovery()
    {
        string? evalData = ResolveEvalDataRoot();
        if (evalData is null || !File.Exists(Path.Combine(evalData, "maps", "monstrosity_a6.pk3")))
            return;

        string tmpCache = Path.Combine(Path.GetTempPath(), $"va_f2b_monst_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpCache);
        try
        {
            var src = new MapCourseSource(evalData, "monstrosity_a6", allowHeldOutForEvalOnly: true)
            {
                CacheDir = tmpCache,
            };
            MapCourseSource.PreparedMap? pm = src.Prepare("monstrosity_a6");
            Assert.NotNull(pm);

            var world = new GameWorld(pm!.World, pm.Entities)
            {
                MapName = "monstrosity_a6",
                BrushModels = pm.Submodels,
                MapBsp = pm.Bsp,
                PreloadedServerConfig = src.ServerConfig,
                PreloadedBspSurfaces = pm.Surfaces,
                ConfigReader = p => src.Vfs.Exists(p) ? src.Vfs.ReadText(p) : null,
            };
            try
            {
                world.Boot("dm", applyStartupOverrides: cv =>
                {
                    cv.Set("bot_neural", "0");
                    cv.Set("g_warmup", "0");
                    cv.Set("g_start_delay", "0");
                });

                var features = new MapFeatures();
                features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);
                NavDistanceField.RegisterWarps(pm.Field, features);
                NavDistanceField route = NavDistanceField.Build(pm.Field, pm.Anchors[0]);

                // Test both exact resting origin (52.19f) and Astra's rounded log origin (52f).
                foreach (Vector3 pt in new[] { new Vector3(889f, 737f, 52.19125f), new Vector3(889f, 737f, 52f) })
                {
                    // Exact column has no floor span at z=28 (truncated by 4 upper spans).
                    Assert.True(route.DistanceAt(pt) >= NavDistanceField.Unreachable);

                    // Physical-floor fallback resolves a valid, hull-safe, non-lethal finite-route span!
                    Assert.True(route.IsReachable(pt, features));
                    Assert.True(route.TryResolvePhysicalFloorDistance(pt, features, out Vector3 snapped, out float fbDist));
                    Assert.True(fbDist < NavDistanceField.Unreachable && fbDist > 0f);
                    Assert.True(route.DistanceAt(snapped) < NavDistanceField.Unreachable);

                    var ribPts = new Vector3[NeuralObservation.RouteSamples];
                    var ribHaz = new float[NeuralObservation.RouteSamples];
                    var ribExt = new float[NeuralObservation.RibbonExtraFloats];
                    route.SampleCompositeCorridorAndRibbon(pt, null, 320f, NeuralObservation.RouteSpacing,
                        ribPts, ribHaz, ribExt, out Vector3 near, out Vector3 far, out float distHere,
                        isAirborne: false, features: features);
                    Assert.True(distHere < NavDistanceField.Unreachable);
                    Assert.True((near - pt).Length() > 16f, $"expected onward corridor from {pt}, got {near}");

                    Player bot = world.Clients.ClientConnect(isBot: true, netName: "monst_probe").Player;
                    bot.Origin = pt;
                    bot.OldOrigin = pt;
                    bot.Mins = SpawnSystem.PlayerMins;
                    bot.Maxs = SpawnSystem.PlayerMaxs;
                    bot.Flags |= EntFlags.OnGround;

                    var detour = new NeuralStagnantDetour();
                    detour.Reset(pt, float.MaxValue);
                    for (int s = 0; s < 40; s++)
                        detour.Update(bot, pm.Field, route, pm.Anchors[0], enabled: true, out _, features);
                    Assert.Equal(0, detour.UnreachableDecisions);

                    _out.WriteLine($"monstrosity_a6 OK at {pt}: snapped={snapped} fbDist={fbDist:F1} near={near}");
                }
            }
            finally
            {
                world.Shutdown();
            }
        }
        finally
        {
            if (Directory.Exists(tmpCache)) Directory.Delete(tmpCache, recursive: true);
        }
    }

    // =============================================================================================
    // F1: Evaluation identity, paired benchmark opening determinism, unique pairKey, CTF cap reset
    // =============================================================================================

    [Fact]
    public void F1_FormatPairKey_ProducesUniqueDeterministicKeysPreservingCanonicalScenarioId()
    {
        string sid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        Assert.Equal(sid, TrainingEnv.FormatPairKey(sid, 0));
        Assert.Equal($"{sid}#occ1", TrainingEnv.FormatPairKey(sid, 1));
        Assert.Equal($"{sid}#occ2", TrainingEnv.FormatPairKey(sid, 2));
        Assert.Equal("", TrainingEnv.FormatPairKey("", 0));
    }

    [Fact]
    public void F1_PairedBench_TwoDifferentPolicies_Match100PctOpeningChecksumsAndUniquePairKeys()
    {
        string? evalData = ResolveEvalDataRoot();
        if (evalData is null)
            return;

        string mapName = File.Exists(Path.Combine(evalData, "maps", "vampy_Lumia2v3.pk3")) ? "Lumia2" : "dance";
        bool heldOut = mapName.Equals("Lumia2", StringComparison.OrdinalIgnoreCase);

        PolicyNetwork netA = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, skipConcat: true, seed: 101);
        PolicyNetwork netB = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, skipConcat: true, seed: 909);

        List<TrainingEnv.EpisodeTelemetryRecord> RunShortBench(PolicyNetwork net)
        {
            SpawnSystem.Reseed(0x5EED);
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 20,
                Stage = CourseGenerator.Stage.RealCtf,
                Seed = 777,
                DataRoot = evalData,
                MapList = mapName,
                AllowHeldOutForEvalOnly = heldOut,
                BenchMode = true,
                RecordEpisodes = true,
                TraceFan = true,
            });
            env.SetEvalPolicy(net);
            try
            {
                var obs = new float[TrainingEnv.ObservationSize];
                var act = new float[ActionEncoding.Size];
                var rew = new float[1];
                var done = new byte[1];
                var trunc = new byte[1];

                env.Reset(obs);
                env.ClearTelemetry();
                int completed = 0;
                while (completed < 6)
                {
                    env.Step(act, obs, rew, done, trunc);
                    if (env.AllDone())
                    {
                        completed++;
                        if (completed < 6)
                            env.Reset(obs);
                    }
                }
                return new List<TrainingEnv.EpisodeTelemetryRecord>(env.CompletedEpisodes);
            }
            finally
            {
                env.Shutdown();
            }
        }

        List<TrainingEnv.EpisodeTelemetryRecord> recsA = RunShortBench(netA);
        List<TrainingEnv.EpisodeTelemetryRecord> recsB = RunShortBench(netB);

        Assert.Equal(6, recsA.Count);
        Assert.Equal(6, recsB.Count);

        var pairKeys = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < recsA.Count; i++)
        {
            Assert.Equal(i, recsA[i].EpisodeIndex);
            Assert.Equal(recsA[i].EpisodeIndex, recsB[i].EpisodeIndex);
            Assert.Equal(64, recsA[i].ScenarioId.Length);
            Assert.Equal(64, recsA[i].OpeningObsSha256.Length);
            Assert.Equal(recsA[i].ScenarioId, recsB[i].ScenarioId);
            Assert.Equal(recsA[i].OccurrenceIndex, recsB[i].OccurrenceIndex);
            Assert.Equal(recsA[i].PairKey, recsB[i].PairKey);
            Assert.Equal(recsA[i].OpeningObsSha256, recsB[i].OpeningObsSha256);
            Assert.True(pairKeys.Add(recsA[i].PairKey), $"duplicate pair_key '{recsA[i].PairKey}' at episode {i}");
        }

        _out.WriteLine($"Paired bench {mapName}: {recsA.Count}/{recsA.Count} identical opening_obs_sha256, {pairKeys.Count}/{recsA.Count} unique pair_keys");
    }

    [Fact]
    public void F1_WorldReuse_CtfCapturesAndScoresDoNotLeakAcrossEpisodes()
    {
        string? evalData = ResolveEvalDataRoot();
        if (evalData is null)
            return;

        string? prevReuse = TrainingEnv.ExtraCvars.TryGetValue("bot_neural_world_reuse", out string? oldVal) ? oldVal : null;
        TrainingEnv.ExtraCvars["bot_neural_world_reuse"] = "4";
        var env = new TrainingEnv(new TrainingEnv.Config
        {
            Agents = 1,
            TicksPerStep = 4,
            MaxSteps = 60,
            Stage = CourseGenerator.Stage.RealCtf,
            Seed = 7771,
            DataRoot = evalData,
            MapList = "dance",
            BenchMode = false,
            TraceFan = false,
        });
        try
        {
            var obs = new float[TrainingEnv.ObservationSize];
            env.Reset(obs);
            var ctf = Assert.IsType<Ctf>(env.World!.GameType);
            Player p = env.AgentPlayer(0);
            int team = (int)p.Team;

            // Simulate a capture scoring on episode 0 before in-place world reuse.
            GameScores.SetTeamScore(team, GameScores.TeamSlotSecondary, 1);
            if (GameScores.Field("CTF_CAPS") is { } capField)
                GameScores.AddToPlayer(p, capField, 1);
            Assert.Equal(1, ctf.GetTeamCaps(team));

            // Next episode reuses the world in-place: team & player capture counters MUST reset to 0.
            env.Reset(obs);
            Assert.Equal(0, ctf.GetTeamCaps(Teams.Red));
            Assert.Equal(0, ctf.GetTeamCaps(Teams.Blue));
            if (GameScores.Field("CTF_CAPS") is { } capField2)
                Assert.Equal(0, GameScores.Get(env.AgentPlayer(0), capField2));
        }
        finally
        {
            env.Shutdown();
            if (prevReuse is null) TrainingEnv.ExtraCvars.Remove("bot_neural_world_reuse");
            else TrainingEnv.ExtraCvars["bot_neural_world_reuse"] = prevReuse;
        }
    }
}
