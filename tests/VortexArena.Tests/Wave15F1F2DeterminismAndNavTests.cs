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
    // F2-A / B2: NavFieldIo v4 cache invalidation, BSP entity baking parity, Q3 sky void, Lumia2, xoylent
    // =============================================================================================

    [Fact]
    public void F2A_NavFieldIo_Version4_RejectsStaleV1ToV3_And_PreservesGeometryHash()
    {
        Assert.Equal(4, NavFieldIo.Version);

        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-128f, -128f, -32f), new Vector3(128f, 128f, 0f), SuperContents.Solid));
        col.BuildGrid();

        ulong hash1 = NavFieldIo.GeometryHash(col);
        ulong hash2 = NavFieldIo.GeometryHash(col);
        Assert.Equal(hash1, hash2);

        NavField baked = NavFieldBaker.Bake(col, "f2a_v4_test", hash1);
        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            NavFieldIo.Write(ms, baked);
            bytes = ms.ToArray();
        }
        Assert.Equal(4, BitConverter.ToInt32(bytes, 4));

        // v4 loads cleanly.
        using (var ms = new MemoryStream(bytes))
        {
            NavField? reloaded = NavFieldIo.Read(ms);
            Assert.NotNull(reloaded);
            Assert.Equal(hash1, reloaded!.GeometryHash);
            Assert.Equal(baked.SpanCount, reloaded.SpanCount);
        }

        // Stale v1, v2, and v3 caches MUST be rejected so stale cached navfields (e.g. xoylent v3) re-bake cleanly.
        foreach (int oldVer in new[] { 1, 2, 3 })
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

                // Probe the same column's solid Z=0 floor (which canonical DP arithmetic preserves across the
                // X=1632 brush seam instead of leaking through) and the Z=-3072 pit floor directly beneath it.
                Vector3 walkwayPt = new(1647f, 514f, 64f);
                Assert.True(pm.Field.TrySampleBelow(walkwayPt, out FloorSpan walkwaySpan));
                Assert.Equal(0, walkwaySpan.FloorZ);
                Assert.True(walkwaySpan.Has(NavContent.Standable));

                Vector3 probePt = new(1647f, 514f, -64f);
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

    [Fact]
    public void B2_BuildNavBakeEntities_StartOpenDoors_MatchLiveDoorsPlacement()
    {
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-1024f, -1024f, -32f), new Vector3(1024f, 1024f, 0f), SuperContents.Solid));
        col.BuildGrid();

        var submodels = new List<BspCollisionBuilder.Submodel>
        {
            // *1: xoylent-style START_OPEN door (spawnflags=37, angle=270, lip=-480, size.Y=32 -> moves -512 along Y)
            new("*1", new Vector3(-32f, 0f, 0f), new Vector3(32f, 32f, 64f), Array.Empty<Brush>()),
            // *2: START_OPEN door with default lip (omitted -> 8), angle=0 (+X), size.X=64 -> moves +56 along X
            new("*2", new Vector3(100f, -32f, 0f), new Vector3(164f, 32f, 64f), Array.Empty<Brush>()),
            // *3: START_OPEN door with vertical sentinel angle=-1 (+Z), lip=4, size.Z=100 -> moves +96 along Z
            new("*3", new Vector3(200f, -32f, 0f), new Vector3(232f, 32f, 100f), Array.Empty<Brush>()),
            // *4: START_OPEN door with explicit movedir="0 2 0" (normalized to +Y), lip=16, size.Y=64 -> moves +48 along Y
            new("*4", new Vector3(300f, 0f, 0f), new Vector3(332f, 64f, 64f), Array.Empty<Brush>()),
            // *5: closed door (spawnflags=36, START_OPEN bit 1 NOT set) -> stays at spawn origin
            new("*5", new Vector3(400f, 0f, 0f), new Vector3(464f, 32f, 64f), Array.Empty<Brush>()),
        };

        var d1 = new EntityDict("func_door") { Fields = { ["model"] = "*1", ["spawnflags"] = "37", ["angle"] = "270", ["lip"] = "-480", ["targetname"] = "d1" } };
        var d2 = new EntityDict("func_door") { Fields = { ["model"] = "*2", ["spawnflags"] = "1", ["angle"] = "0", ["targetname"] = "d2" } };
        var d3 = new EntityDict("func_door") { Fields = { ["model"] = "*3", ["spawnflags"] = "1", ["angle"] = "-1", ["lip"] = "4", ["targetname"] = "d3" } };
        var d4 = new EntityDict("func_door") { Fields = { ["model"] = "*4", ["spawnflags"] = "1", ["movedir"] = "0 2 0", ["lip"] = "16", ["targetname"] = "d4" } };
        var d5 = new EntityDict("func_door") { Fields = { ["model"] = "*5", ["spawnflags"] = "36", ["angle"] = "270", ["lip"] = "-480", ["targetname"] = "d5" } };
        var dicts = new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 256f, 24f)),
            d1, d2, d3, d4, d5,
        };

        List<Entity> bakeEnts = MapCourseSource.BuildNavBakeEntities(dicts, submodels, q3compat: false);
        Assert.Equal(5, bakeEnts.Count);

        var world = new GameWorld(col, dicts)
        {
            MapName = "b2_startopen_doors_test",
            BrushModels = submodels,
        };
        try
        {
            world.Boot("dm", applyStartupOverrides: cv =>
            {
                cv.Set("bot_neural", "0");
                cv.Set("g_warmup", "0");
                cv.Set("g_start_delay", "0");
            });

            var liveByModel = new Dictionary<string, Entity>(StringComparer.Ordinal);
            foreach (Entity e in world.Services.EntityTable.All)
            {
                if (!e.IsFreed && e.ClassName == "door" && !string.IsNullOrEmpty(e.Model))
                    liveByModel[e.Model] = e;
            }
            Assert.Equal(5, liveByModel.Count);

            string[] models = { "*1", "*2", "*3", "*4", "*5" };
            for (int i = 0; i < models.Length; i++)
            {
                Entity live = liveByModel[models[i]];
                Entity bake = bakeEnts[i];
                Assert.Equal(live.Origin, bake.Origin);
                Assert.Equal(live.AbsMin, bake.AbsMin);
                Assert.Equal(live.AbsMax, bake.AbsMax);
            }

            // Explicit delta verification for *1 (xoylent *10 mirror: -512 along Y).
            Assert.Equal(-512f, bakeEnts[0].Origin.Y, 3);
            Assert.Equal(56f, bakeEnts[1].Origin.X, 3);
            Assert.Equal(96f, bakeEnts[2].Origin.Z, 3);
            Assert.Equal(48f, bakeEnts[3].Origin.Y, 3);
            Assert.Equal(Vector3.Zero, bakeEnts[4].Origin);
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void B2_RealMap_Xoylent_StartOpenDoor10_MatchesLiveNeuralBotServiceBitForBit()
    {
        string? evalData = ResolveEvalDataRoot();
        if (evalData is null || !File.Exists(Path.Combine(evalData, "maps", "xoylent.pk3")))
            return;

        string tmpCache = Path.Combine(Path.GetTempPath(), $"va_b2_xoylent_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpCache);
        try
        {
            var src = new MapCourseSource(evalData, "xoylent", allowHeldOutForEvalOnly: false)
            {
                CacheDir = tmpCache,
            };
            MapCourseSource.PreparedMap? pm = src.Prepare("xoylent");
            Assert.NotNull(pm);

            var world = new GameWorld(pm!.World, pm.Entities)
            {
                MapName = "xoylent",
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

                // Confirm door *10 START_OPEN placement matches live world exact bounds.
                Entity? liveDoor10 = null;
                foreach (Entity e in world.Services.EntityTable.All)
                {
                    if (!e.IsFreed && e.Model == "*10")
                    {
                        liveDoor10 = e;
                        break;
                    }
                }
                Assert.NotNull(liveDoor10);

                List<Entity> bakeEnts = MapCourseSource.BuildNavBakeEntities(pm.Entities, pm.Submodels, q3compat: false);
                bool foundDoor10Match = false;
                for (int i = 0; i < bakeEnts.Count; i++)
                {
                    if (bakeEnts[i].AbsMin == liveDoor10!.AbsMin && bakeEnts[i].AbsMax == liveDoor10.AbsMax)
                    {
                        foundDoor10Match = true;
                        break;
                    }
                }
                Assert.True(foundDoor10Match,
                    $"BuildNavBakeEntities must place xoylent *10 START_OPEN door at live bounds {liveDoor10!.AbsMin}..{liveDoor10.AbsMax}");

                ulong hash = NavFieldIo.GeometryHash(pm.World);
                NavField liveField = NavFieldBaker.BakeParallel(
                    pm.World, "xoylent", hash, new List<Entity>(world.Services.EntityTable.All),
                    threads: src.BakeThreads);

                // Training/benchmark NavField MUST match live NeuralBotService 100.0% bit-for-bit across ALL spans!
                Assert.Equal(liveField.GeometryHash, pm.Field.GeometryHash);
                Assert.Equal(liveField.Width, pm.Field.Width);
                Assert.Equal(liveField.Height, pm.Field.Height);
                Assert.Equal(liveField.SpanCount, pm.Field.SpanCount);

                int mismatches = 0;
                for (int y = 0; y < liveField.Height; y++)
                {
                    for (int x = 0; x < liveField.Width; x++)
                    {
                        ReadOnlySpan<FloorSpan> liveCol = liveField.Column(x, y);
                        ReadOnlySpan<FloorSpan> trainCol = pm.Field.Column(x, y);
                        Assert.Equal(liveCol.Length, trainCol.Length);
                        for (int i = 0; i < liveCol.Length; i++)
                        {
                            if (liveCol[i].FloorZ != trainCol[i].FloorZ
                                || liveCol[i].CeilZ != trainCol[i].CeilZ
                                || liveCol[i].SlopeDot != trainCol[i].SlopeDot
                                || liveCol[i].Content != trainCol[i].Content
                                || liveCol[i].JumpReachMask != trainCol[i].JumpReachMask)
                            {
                                mismatches++;
                            }
                        }
                    }
                }
                Assert.Equal(0, mismatches);

                // Explicitly verify Astra's two previously disagreeing cells (71, 42) and (71, 43) at floor Z=640.
                foreach ((int cx, int cy) in new[] { (71, 42), (71, 43) })
                {
                    ReadOnlySpan<FloorSpan> liveCol = liveField.Column(cx, cy);
                    ReadOnlySpan<FloorSpan> trainCol = pm.Field.Column(cx, cy);
                    Assert.Equal(liveCol.Length, trainCol.Length);
                    bool found640 = false;
                    for (int i = 0; i < liveCol.Length; i++)
                    {
                        Assert.Equal(liveCol[i].Content, trainCol[i].Content);
                        if (liveCol[i].FloorZ == 640)
                        {
                            found640 = true;
                            _out.WriteLine($"xoylent ({cx},{cy}) Z=640 content={(NavContent)trainCol[i].Content}");
                        }
                    }
                    Assert.True(found640, $"expected floor Z=640 span in xoylent cell ({cx},{cy})");
                }

                _out.WriteLine($"xoylent parity OK: {pm.Field.SpanCount}/{liveField.SpanCount} spans 100% bit-identical, door *10={liveDoor10.AbsMin}..{liveDoor10.AbsMax}");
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

            // Negative safety gate 2: trigger_hurt overlapping origin MUST be rejected by fallback AND IsReachable!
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
            Assert.False(route.IsReachable(origin, hurtFeatures),
                "IsReachable MUST fail closed when origin overlaps trigger_hurt");
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void B1_OverheadTrigger30uAboveSupport_And_GroundedPocketRecoveryHurtBox_StrictlyRejected()
    {
        // Part A: Overhead trigger 30u above settled support (reproduces Astra B1-a).
        // Truncated center column over X in [-48..48], Y in [-48..48] with continuous Z=0 floor and open +X route.
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -32f), new Vector3(256f, 256f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(-48f, -48f, 160f), new Vector3(48f, 48f, 168f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(-48f, -48f, 260f), new Vector3(48f, 48f, 268f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(-48f, -48f, 360f), new Vector3(48f, 48f, 368f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(-48f, -48f, 460f), new Vector3(48f, 48f, 468f), SuperContents.Solid));
            col.BuildGrid();

            var world = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(160f, 0f, 24f)),
            }) { MapName = "b1_overhead_trigger_test" };
            try
            {
                world.Boot("dm", applyStartupOverrides: cv =>
                {
                    cv.Set("bot_neural", "0");
                    cv.Set("g_warmup", "0");
                    cv.Set("g_start_delay", "0");
                });

                NavField field = NavFieldBaker.Bake(col, "b1_overhead_trigger_test", NavFieldIo.GeometryHash(col),
                    world.Services.EntityTable.All);
                NavDistanceField route = NavDistanceField.Build(field, new Vector3(192f, 0f, 24f));

                // Player standing 30 qu above settled floor (settled Z=24 -> player origin Z=54; hull Z in [30, 99]).
                Vector3 settledOrigin = new(0f, 0f, 24f);
                Vector3 elevatedOrigin = new(0f, 0f, 54f);
                Assert.False(field.TrySampleBelow(elevatedOrigin, out _), "center column Z=0 span must be truncated");

                var cleanFeatures = new MapFeatures();
                cleanFeatures.Build(world.Services.EntityTable.All, world.Warpzones.Zones);
                // Baseline without trigger: 30u above supported floor resolves cleanly.
                Assert.True(route.TryResolvePhysicalFloorDistance(elevatedOrigin, cleanFeatures, out _, out _));

                // Overhead trigger_hurt at Z in [78, 108]: overlaps player's ACTUAL hull at elevatedOrigin [30, 99],
                // but does NOT overlap settledOrigin hull [0, 69] (69 + 1 = 70 < 78)!
                Entity overheadHurt = Api.Entities.Spawn();
                overheadHurt.ClassName = "trigger_hurt";
                overheadHurt.Origin = new Vector3(0f, 0f, 93f);
                overheadHurt.Mins = new Vector3(-24f, -24f, -15f);
                overheadHurt.Maxs = new Vector3(24f, 24f, 15f);
                overheadHurt.AbsMin = overheadHurt.Origin + overheadHurt.Mins;
                overheadHurt.AbsMax = overheadHurt.Origin + overheadHurt.Maxs;
                overheadHurt.Dmg = 1000f;

                var overheadFeatures = new MapFeatures();
                overheadFeatures.Build(world.Services.EntityTable.All, world.Warpzones.Zones);

                Assert.True(overheadFeatures.OverlapsHurtBox(
                    elevatedOrigin + SpawnSystem.PlayerMins, elevatedOrigin + SpawnSystem.PlayerMaxs),
                    "precondition: overhead trigger must overlap player's actual hull at 30u above support");
                Assert.False(overheadFeatures.OverlapsHurtBox(
                    settledOrigin + SpawnSystem.PlayerMins, settledOrigin + SpawnSystem.PlayerMaxs),
                    "precondition: overhead trigger must NOT overlap settled lower hull");

                Assert.False(route.TryResolvePhysicalFloorDistance(elevatedOrigin, overheadFeatures, out _, out _),
                    "B1-a: TryResolvePhysicalFloorDistance MUST reject when OverlapsHurtBox(origin) is true");
                Assert.False(route.IsReachable(elevatedOrigin, overheadFeatures),
                    "B1-a: IsReachable(features) MUST reject overhead trigger overlapping origin");
                Assert.False(route.IsReachable(elevatedOrigin),
                    "B1-a: IsReachable(null features) MUST also reject via Api.Entities.All fallback");

                var ribPts = new Vector3[NeuralObservation.RouteSamples];
                var ribHaz = new float[NeuralObservation.RouteSamples];
                var ribExt = new float[NeuralObservation.RibbonExtraFloats];
                route.SampleCompositeCorridorAndRibbon(elevatedOrigin, null, 320f, NeuralObservation.RouteSpacing,
                    ribPts, ribHaz, ribExt, out _, out _, out float distOverhead,
                    isAirborne: false, features: overheadFeatures);
                Assert.True(distOverhead >= NavDistanceField.Unreachable,
                    "B1-a: SampleCompositeCorridorAndRibbon MUST reject overhead trigger overlapping origin");

                // Also test a lower vertical-descent trigger at Z in [8, 20]:
                // does NOT overlap elevatedOrigin hull [30, 99], DOES overlap vertical descent to settledOrigin [0, 69]!
                Api.Entities.Remove(overheadHurt);
                Entity descentHurt = Api.Entities.Spawn();
                descentHurt.ClassName = "trigger_hurt";
                descentHurt.Origin = new Vector3(0f, 0f, 14f);
                descentHurt.Mins = new Vector3(-24f, -24f, -6f);
                descentHurt.Maxs = new Vector3(24f, 24f, 6f);
                descentHurt.AbsMin = descentHurt.Origin + descentHurt.Mins;
                descentHurt.AbsMax = descentHurt.Origin + descentHurt.Maxs;
                descentHurt.Dmg = 1000f;

                var descentFeatures = new MapFeatures();
                descentFeatures.Build(world.Services.EntityTable.All, world.Warpzones.Zones);
                Assert.False(descentFeatures.OverlapsHurtBox(
                    elevatedOrigin + SpawnSystem.PlayerMins, elevatedOrigin + SpawnSystem.PlayerMaxs));
                Assert.True(descentFeatures.SweptHullOverlapsHurt(
                    elevatedOrigin, settledOrigin, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs));

                Assert.False(route.TryResolvePhysicalFloorDistance(elevatedOrigin, descentFeatures, out _, out _),
                    "B1-a: TryResolvePhysicalFloorDistance MUST reject hurt volume intersected during vertical descent");
                Assert.False(route.IsReachable(elevatedOrigin, descentFeatures),
                    "B1-a: IsReachable MUST reject hurt volume intersected during vertical descent");
            }
            finally
            {
                world.Shutdown();
            }
        }

        // Part B: Grounded probe 1 cell away from a reachable span where pocket recovery is active (reproduces Astra B1-b).
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -32f), new Vector3(256f, 256f, 0f), SuperContents.Solid));
            // Truncate ONLY cell (0,0) via 4 narrow overhead slabs over X in [-12..12], Y in [-12..12],
            // leaving 1-cell neighbor (32, 0) open and reachable so 3x3 pocket recovery IS active!
            col.AddBrush(Brush.FromBox(new Vector3(-12f, -12f, 160f), new Vector3(12f, 12f, 168f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(-12f, -12f, 260f), new Vector3(12f, 12f, 268f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(-12f, -12f, 360f), new Vector3(12f, 12f, 368f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(-12f, -12f, 460f), new Vector3(12f, 12f, 468f), SuperContents.Solid));
            col.BuildGrid();

            var world = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(160f, 0f, 24f)),
            }) { MapName = "b1_pocket_hurt_test" };
            try
            {
                world.Boot("dm", applyStartupOverrides: cv =>
                {
                    cv.Set("bot_neural", "0");
                    cv.Set("g_warmup", "0");
                    cv.Set("g_start_delay", "0");
                });

                NavField field = NavFieldBaker.Bake(col, "b1_pocket_hurt_test", NavFieldIo.GeometryHash(col),
                    world.Services.EntityTable.All);
                NavDistanceField route = NavDistanceField.Build(field, new Vector3(192f, 0f, 24f));

                // Grounded probe at (10, 0, 24): exact cell (0, 0) has no Z=0 span, while (32, 0) is 1 cell away
                // and midpoint (21, 0) lands in open cell (32, 0), so pocket recovery is genuinely active here!
                Vector3 grounded = new(10f, 0f, 24f);
                Assert.True(route.DistanceAt(grounded) >= NavDistanceField.Unreachable,
                    "precondition: grounded probe must have no direct span so pocket recovery runs");

                var cleanFeatures = new MapFeatures();
                cleanFeatures.Build(world.Services.EntityTable.All, world.Warpzones.Zones);
                Assert.True(NavDistanceField.PocketTolerantReach);
                Assert.True(route.IsReachable(grounded, cleanFeatures),
                    "precondition: without hurt trigger, pocket recovery must reach 1-cell neighbor cleanly");

                // Add grounded trigger_hurt overlapping the probe (both torso-level and overhead standing-hull cases).
                Entity groundedHurt = Api.Entities.Spawn();
                groundedHurt.ClassName = "trigger_hurt";
                groundedHurt.Origin = new Vector3(10f, 0f, 52f); // overhead Z in [44, 60] inside standing hull [0, 69]!
                groundedHurt.Mins = new Vector3(-12f, -12f, -8f);
                groundedHurt.Maxs = new Vector3(12f, 12f, 8f);
                groundedHurt.AbsMin = groundedHurt.Origin + groundedHurt.Mins;
                groundedHurt.AbsMax = groundedHurt.Origin + groundedHurt.Maxs;
                groundedHurt.Dmg = 1000f;

                var hurtFeatures = new MapFeatures();
                hurtFeatures.Build(world.Services.EntityTable.All, world.Warpzones.Zones);

                Assert.False(route.TryResolvePhysicalFloorDistance(grounded, hurtFeatures, out _, out _),
                    "physical fallback MUST reject grounded trigger_hurt");
                Assert.False(route.IsReachable(grounded, hurtFeatures),
                    "B1-b: IsReachable MUST NOT bypass hurt-box rejection via pocket recovery");
                Assert.False(route.IsReachable(grounded),
                    "B1-b: IsReachable(null features) MUST NOT bypass hurt-box rejection via pocket recovery");

                var ribPts = new Vector3[NeuralObservation.RouteSamples];
                var ribHaz = new float[NeuralObservation.RouteSamples];
                var ribExt = new float[NeuralObservation.RibbonExtraFloats];
                route.SampleCompositeCorridorAndRibbon(grounded, null, 320f, NeuralObservation.RouteSpacing,
                    ribPts, ribHaz, ribExt, out _, out _, out float distPocketHurt,
                    isAirborne: false, features: hurtFeatures);
                Assert.True(distPocketHurt >= NavDistanceField.Unreachable,
                    "B1-b: SampleCompositeCorridorAndRibbon MUST NOT bypass hurt-box rejection via pocket recovery");
            }
            finally
            {
                world.Shutdown();
            }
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
                    long detourFirstBefore = GC.GetAllocatedBytesForCurrentThread();
                    for (int s = 0; s < 40; s++)
                        detour.Update(bot, pm.Field, route, pm.Anchors[0], enabled: true, out _, features);
                    long detourFirstAlloc = GC.GetAllocatedBytesForCurrentThread() - detourFirstBefore;
                    Assert.Equal(0, detour.UnreachableDecisions);
                    Assert.Equal(0L, detourFirstAlloc);

                    // Continue past StagnantThreshold (68) so Tier-1 escape selection fires too — 0 B even on first trigger!
                    long detourSecondBefore = GC.GetAllocatedBytesForCurrentThread();
                    for (int s = 0; s < 40; s++)
                        detour.Update(bot, pm.Field, route, pm.Anchors[0], enabled: true, out _, features);
                    long detourSecondAlloc = GC.GetAllocatedBytesForCurrentThread() - detourSecondBefore;
                    Assert.Equal(0L, detourSecondAlloc);

                    Assert.Equal(928f, snapped.X, 1);
                    Assert.Equal(736f, snapped.Y, 1);
                    Assert.Equal(52f, snapped.Z, 1);

                    _out.WriteLine($"monstrosity_a6 OK at {pt}: snapped={snapped} fbDist={fbDist:F1} near={near} firstAlloc={detourFirstAlloc}B secondAlloc={detourSecondAlloc}B");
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

    private static string? FindRepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "data", "neural", "policy.vxpw")))
                return dir.FullName;
        return null;
    }

    [Fact]
    public void F1_PairedBench_Stage9RealCombat_Seed1777_40Episodes_NoStepRngBleed()
    {
        string? evalData = ResolveEvalDataRoot();
        if (evalData is null)
            return;

        // Use two genuinely divergent policies (bundled trained policy.vxpw vs untrained recurrent network)
        // so Stage 9 WeaponHandoff episodes (including ep 13 on seed 1777) reach step >= 20 at different
        // world positions and/or finish in different step counts, exercising PreStepWave7's TryFindValidDummySpot
        // reveal path. BenchMode MUST strictly isolate in-episode step RNG from episode-draw RNG so all
        // 40/40 episodes produce bit-identical scenario_id, pair_key, and opening_obs_sha256.
        string? repoRoot = FindRepoRoot();
        PolicyNetwork? bundled = repoRoot is not null
            ? PolicyNetwork.Load(Path.Combine(repoRoot, "data", "neural", "policy.vxpw"), out _)
            : null;
        PolicyNetwork netA = bundled ?? PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, skipConcat: true, seed: 101);
        PolicyNetwork netB = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, skipConcat: true, seed: 909);

        const int totalEpisodes = 40;
        const int maxSteps = 90; // > 20 so WeaponHandoff reveals execute while staying fast in CI.

        List<TrainingEnv.EpisodeTelemetryRecord> RunStage9Bench(PolicyNetwork net)
        {
            SpawnSystem.Reseed(0x5EED);
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = maxSteps,
                Stage = CourseGenerator.Stage.CombatTraversal,
                Seed = 1777,
                DataRoot = evalData,
                BenchMode = true,
                RecordEpisodes = true,
                TraceFan = true,
                WeaponChance = 1f,
                PermitFlipChance = 0f,
                AimConstraintChance = 0f,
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
                while (completed < totalEpisodes)
                {
                    env.Step(act, obs, rew, done, trunc);
                    if (env.AllDone())
                    {
                        completed++;
                        if (completed < totalEpisodes)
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

        List<TrainingEnv.EpisodeTelemetryRecord> recsA = RunStage9Bench(netA);
        List<TrainingEnv.EpisodeTelemetryRecord> recsB = RunStage9Bench(netB);

        Assert.Equal(totalEpisodes, recsA.Count);
        Assert.Equal(totalEpisodes, recsB.Count);

        var pairKeys = new HashSet<string>(StringComparer.Ordinal);
        int weaponHandoffCount = 0;
        int divergentWeaponHandoffCount = 0;
        for (int i = 0; i < totalEpisodes; i++)
        {
            TrainingEnv.EpisodeTelemetryRecord a = recsA[i];
            TrainingEnv.EpisodeTelemetryRecord b = recsB[i];

            Assert.Equal(i, a.EpisodeIndex);
            Assert.Equal(a.EpisodeIndex, b.EpisodeIndex);
            Assert.Equal(a.Map, b.Map);
            Assert.Equal(a.Phase, b.Phase);
            Assert.Equal(64, a.ScenarioId.Length);
            Assert.Equal(64, a.OpeningObsSha256.Length);
            Assert.Equal(a.ScenarioId, b.ScenarioId);
            Assert.Equal(a.OccurrenceIndex, b.OccurrenceIndex);
            Assert.Equal(a.PairKey, b.PairKey);
            Assert.Equal(a.OpeningObsSha256, b.OpeningObsSha256);
            Assert.True(pairKeys.Add(a.PairKey), $"duplicate pair_key '{a.PairKey}' at episode {i}");

            if (string.Equals(a.Phase, "WeaponHandoff", StringComparison.Ordinal))
            {
                weaponHandoffCount++;
                bool diverged = a.Decisions != b.Decisions
                    || a.OutcomeCode != b.OutcomeCode
                    || MathF.Abs(a.FinalPosX - b.FinalPosX) > 1f
                    || MathF.Abs(a.FinalPosY - b.FinalPosY) > 1f;
                if (diverged)
                    divergentWeaponHandoffCount++;
            }
        }

        Assert.True(weaponHandoffCount > 0, "expected Stage 9 seed 1777 to draw at least one WeaponHandoff episode");
        Assert.True(divergentWeaponHandoffCount > 0,
            "expected the two policies to diverge during at least one WeaponHandoff episode to exercise step-RNG isolation");

        _out.WriteLine(
            $"Stage 9 seed 1777 paired bench: {totalEpisodes}/{totalEpisodes} bit-identical scenario_id/pair_key/opening_obs_sha256 " +
            $"(WeaponHandoff episodes={weaponHandoffCount}, divergent={divergentWeaponHandoffCount}, unique pair_keys={pairKeys.Count})");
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
