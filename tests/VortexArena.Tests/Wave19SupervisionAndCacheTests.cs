using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Reflection;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.NeuralHost;
using VortexArena.Server;
using VortexArena.Server.Bot.Neural;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

/// <summary>
/// Wave 19 VortexArena C# Upgrade Package tests covering:
/// - W19-A: Canonical W18-A1 <see cref="NavFieldIo.GeometryHash"/> fingerprint invalidation while preserving
///   <see cref="NavFieldIo.Version"/> == 4.
/// - W19-B1: Extended 256-tick airborne forecast horizon, fast sloped ramp departure trigger, and verified
///   discrete <see cref="ActionSpace"/> corrective action export (<c>CorrectiveMove</c>, <c>CorrectiveJump</c>).
/// - W19-B2: Strictly gated training-only <c>StepResult</c> supervision trailer (<c>bot_neural_train_supervision</c>,
///   upgraded to <c>"SUP2"</c> in Wave 20 W20-F1) with state-<c>t</c> alignment, speed-drill launch/landing window
///   flags, pre-death hazard corrective labels, 0 B hot-path allocations, and 0 bytes when disabled or in <c>BenchMode</c>.
/// </summary>
[Collection("GlobalState")]
public sealed class Wave19SupervisionAndCacheTests
{
    private const string EvalDataRoot = "/home/tasual/.tasual/scratch/01a2a404fbcc72fd926a/eval_data";

    private readonly ITestOutputHelper _out;

    public Wave19SupervisionAndCacheTests(ITestOutputHelper output) => _out = output;

    private static string? FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "data", "neural", "policy.vxpw")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private static string? ResolveTrainingMapDataRoot()
    {
        if (Directory.Exists(Path.Combine(EvalDataRoot, "maps")))
            return EvalDataRoot;
        string? root = FindRepoRoot();
        if (root is not null && Directory.Exists(Path.Combine(root, "data", "maps")))
            return Path.Combine(root, "data");
        return null;
    }

    private static void ResetWave19Cvars()
    {
        string[] names =
        {
            "bot_neural_train_supervision",
            "bot_neural_safety_verifier",
            "bot_neural_speed_drills",
            "bot_neural_pro_strafe",
            "bot_neural_traversal_gaze",
            "bot_neural_traversal_shadow",
            "bot_neural_failure_replay",
            "bot_neural_auto_reset",
        };
        foreach (string n in names)
        {
            TrainingEnv.ExtraCvars.Remove(n);
            if (Api.Services is not null)
                Cvars.Set(n, n == "bot_neural_auto_reset" ? "1" : "0");
        }
    }

    private static MoveIntent WithPrecomputedRibbon(MoveIntent intent, Vector3[] pts, float[] haz, float[] extra,
        float dHere = 0f, bool hasDHere = false)
    {
        object boxed = intent;
        typeof(MoveIntent).GetField("PrecomputedRibbonPoints", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxed, pts);
        typeof(MoveIntent).GetField("PrecomputedRibbonHazards", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxed, haz);
        typeof(MoveIntent).GetField("PrecomputedRibbonExtra", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxed, extra);
        if (hasDHere)
        {
            typeof(MoveIntent).GetField("PrecomputedDistanceHere", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxed, dHere);
            typeof(MoveIntent).GetField("HasPrecomputedDistanceHere", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxed, true);
        }
        return (MoveIntent)boxed;
    }

    /// <summary>
    /// Construct a convex ramp wedge spanning X in [x0, x1], Y in [y0, y1], flat bottom at zBase,
    /// rising linearly from z0 at x0 to z1 at x1.
    /// </summary>
    private static Brush BuildRampBrush(float x0, float x1, float y0, float y1, float zBase, float z0, float z1)
    {
        float dx = x1 - x0;
        float dz = z1 - z0;
        Vector3 topNormal = Vector3.Normalize(new Vector3(-dz, 0f, dx));
        float topDist = Vector3.Dot(topNormal, new Vector3(x0, 0f, z0));

        var planes = new[]
        {
            new BrushPlane(new Vector3(-1f, 0f, 0f), -x0, 0, SuperContents.Solid),
            new BrushPlane(new Vector3( 1f, 0f, 0f),  x1, 0, SuperContents.Solid),
            new BrushPlane(new Vector3( 0f,-1f, 0f), -y0, 0, SuperContents.Solid),
            new BrushPlane(new Vector3( 0f, 1f, 0f),  y1, 0, SuperContents.Solid),
            new BrushPlane(new Vector3( 0f, 0f,-1f), -zBase, 0, SuperContents.Solid),
            new BrushPlane(topNormal, topDist, 0, SuperContents.Solid),
        };

        var points = new[]
        {
            new Vector3(x0, y0, zBase),
            new Vector3(x1, y0, zBase),
            new Vector3(x0, y1, zBase),
            new Vector3(x1, y1, zBase),
            new Vector3(x0, y0, z0),
            new Vector3(x1, y0, z1),
            new Vector3(x0, y1, z0),
            new Vector3(x1, y1, z1),
        };

        var edgeDirs = new[]
        {
            new Vector3(1f, 0f, 0f),
            new Vector3(0f, 1f, 0f),
            new Vector3(0f, 0f, 1f),
            Vector3.Normalize(new Vector3(dx, 0f, dz)),
        };

        return new Brush(planes, points, edgeDirs, SuperContents.Solid, isAabb: false);
    }

    private sealed class TempMoveInput : IMovementInput
    {
        public Vector3 ViewAngles { get; set; }
        public Vector3 MoveValues { get; set; }
        public float FrameTime { get; set; } = NeuralSafetyVerifier.SimTickSeconds;
        public bool ButtonJump { get; set; }
        public bool ButtonCrouch { get; set; }
        public bool ButtonUse => false;
        public bool ButtonAttack1 => false;
        public bool ButtonAttack2 => false;
        public bool Predicted => true;
    }

    // =============================================================================================
    // Track W19-A: Canonical W18-A1 NavField Cache Fingerprint Invalidation (Version == 4 preserved)
    // =============================================================================================

    [Fact]
    public void W19A_NavFieldIo_GeometryHash_RejectsLegacyRawHashAndAcceptsCanonical()
    {
        Assert.Equal(4, NavFieldIo.Version);
        Assert.Equal(0x5731_3841_315F_5631UL, NavFieldIo.CanonicalBakeAlgorithmSalt);

        static CollisionWorld BuildBoxWorld(float halfExtent)
        {
            var w = new CollisionWorld();
            w.AddBrush(Brush.FromBox(new Vector3(-halfExtent, -halfExtent, -32f), new Vector3(halfExtent, halfExtent, 0f), SuperContents.Solid));
            w.BuildGrid();
            return w;
        }

        CollisionWorld colA = BuildBoxWorld(256f);
        CollisionWorld colA2 = BuildBoxWorld(256f);
        CollisionWorld colB = BuildBoxWorld(512f);

        ulong rawHashA = colA.GetGeometryHash();
        ulong canonicalHashA = NavFieldIo.GeometryHash(colA);
        ulong canonicalHashA2 = NavFieldIo.GeometryHash(colA2);
        ulong canonicalHashB = NavFieldIo.GeometryHash(colB);

        // Must differ from raw pre-W18-A1 CollisionWorld.GetGeometryHash(), remain deterministic across
        // identical collision worlds, and stay sensitive to geometry changes.
        Assert.NotEqual(rawHashA, canonicalHashA);
        Assert.Equal(canonicalHashA, canonicalHashA2);
        Assert.NotEqual(canonicalHashA, canonicalHashB);

        // A legacy v4 .navfield written with raw world.GetGeometryHash() deserializes as Version 4,
        // yet cleanly fails the canonical NavFieldIo.GeometryHash(world) equality check.
        NavField legacyField = NavFieldBaker.Bake(colA, "w19a_synth", rawHashA);
        byte[] legacyBytes;
        using (var ms = new MemoryStream())
        {
            NavFieldIo.Write(ms, legacyField);
            legacyBytes = ms.ToArray();
        }
        Assert.Equal(4, BitConverter.ToInt32(legacyBytes, 4));
        using (var ms = new MemoryStream(legacyBytes))
        {
            NavField? readLegacy = NavFieldIo.Read(ms);
            Assert.NotNull(readLegacy);
            Assert.Equal(rawHashA, readLegacy!.GeometryHash);
            Assert.NotEqual(canonicalHashA, readLegacy.GeometryHash);
        }

        // A canonical v4 .navfield written with NavFieldIo.GeometryHash(world) matches cleanly.
        NavField canonicalField = NavFieldBaker.Bake(colA, "w19a_synth", canonicalHashA);
        byte[] canonicalBytes;
        using (var ms = new MemoryStream())
        {
            NavFieldIo.Write(ms, canonicalField);
            canonicalBytes = ms.ToArray();
        }
        Assert.Equal(4, BitConverter.ToInt32(canonicalBytes, 4));
        using (var ms = new MemoryStream(canonicalBytes))
        {
            NavField? readCanonical = NavFieldIo.Read(ms);
            Assert.NotNull(readCanonical);
            Assert.Equal(canonicalHashA, readCanonical!.GeometryHash);
        }

        // Verify live NeuralBotService.BeginMap rejects a legacy raw-hash v4 .navfield and accepts a canonical one.
        {
            var svcLogs = new List<string>();
            var svc = new NeuralBotService
            {
                VfsReader = path => path == NavFieldIo.FileNameFor("w19a_synth") ? legacyBytes : null,
                Log = m => svcLogs.Add(m),
            };
            svc.BeginMap("w19a_synth", colA, Array.Empty<Entity>(), weightsPath: "", allowBake: false);
            Assert.Null(svc.Field);
            Assert.Contains(svcLogs, l => l.Contains("different geometry; re-baking", StringComparison.Ordinal));

            svcLogs.Clear();
            svc.VfsReader = path => path == NavFieldIo.FileNameFor("w19a_synth") ? canonicalBytes : null;
            svc.BeginMap("w19a_synth", colA, Array.Empty<Entity>(), weightsPath: "", allowBake: false);
            Assert.NotNull(svc.Field);
            Assert.False(svc.FieldWasBaked);
            Assert.Equal(canonicalHashA, svc.Field!.GeometryHash);
            Assert.DoesNotContain(svcLogs, l => l.Contains("re-baking", StringComparison.Ordinal));
        }

        // Verify live MapCourseSource rejects a legacy raw-hash .navfield on disk, canonically re-bakes,
        // writes the canonical v4 file, and hits cache cleanly on the subsequent load (training map only).
        string? dataRoot = ResolveTrainingMapDataRoot();
        if (dataRoot is not null)
        {
            string tmpCache = Path.Combine(Path.GetTempPath(), $"va_w19a_cache_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpCache);
            try
            {
                // First bake once to get the real map's CollisionWorld and raw hash.
                var initialSrc = new MapCourseSource(dataRoot, "stormkeep", allowHeldOutForEvalOnly: false)
                {
                    CacheDir = tmpCache,
                };
                MapCourseSource.PreparedMap? initial = initialSrc.Prepare("stormkeep");
                Assert.NotNull(initial);
                ulong mapRawHash = initial!.World.GetGeometryHash();
                ulong mapCanonicalHash = NavFieldIo.GeometryHash(initial.World);
                Assert.NotEqual(mapRawHash, mapCanonicalHash);
                Assert.Equal(mapCanonicalHash, initial.Field.GeometryHash);

                // Overwrite cache file with a stale pre-W18-A1 v4 .navfield stamped with raw world.GetGeometryHash().
                string cacheFile = Path.Combine(tmpCache, "stormkeep.navfield");
                NavField staleRawField = NavFieldBaker.Bake(colA, "stormkeep", mapRawHash);
                using (FileStream fs = File.Create(cacheFile))
                    NavFieldIo.Write(fs, staleRawField);
                Assert.Equal(4, BitConverter.ToInt32(File.ReadAllBytes(cacheFile), 4));

                // Fresh MapCourseSource MUST reject the stale raw-hash file and re-bake canonically.
                var rebakeLogs = new List<string>();
                var rebakeSrc = new MapCourseSource(dataRoot, "stormkeep", allowHeldOutForEvalOnly: false)
                {
                    CacheDir = tmpCache,
                    Log = m => rebakeLogs.Add(m),
                };
                MapCourseSource.PreparedMap? rebaked = rebakeSrc.Prepare("stormkeep");
                Assert.NotNull(rebaked);
                Assert.Equal(mapCanonicalHash, rebaked!.Field.GeometryHash);
                Assert.True(rebaked.Field.SpanCount > staleRawField.SpanCount,
                    "re-baked canonical field must replace stale raw-hash cache");
                Assert.Contains(rebakeLogs, l => l.Contains("different geometry; re-baking", StringComparison.Ordinal));
                Assert.Contains(rebakeLogs, l => l.Contains("field baked)", StringComparison.Ordinal));

                // Third MapCourseSource MUST hit the newly written canonical v4 cache without re-baking.
                var hitLogs = new List<string>();
                var hitSrc = new MapCourseSource(dataRoot, "stormkeep", allowHeldOutForEvalOnly: false)
                {
                    CacheDir = tmpCache,
                    Log = m => hitLogs.Add(m),
                };
                MapCourseSource.PreparedMap? cached = hitSrc.Prepare("stormkeep");
                Assert.NotNull(cached);
                Assert.Equal(mapCanonicalHash, cached!.Field.GeometryHash);
                Assert.Equal(rebaked.Field.SpanCount, cached.Field.SpanCount);
                Assert.Contains(hitLogs, l => l.Contains("field cached)", StringComparison.Ordinal));
                Assert.DoesNotContain(hitLogs, l => l.Contains("re-baking", StringComparison.Ordinal));
                _out.WriteLine($"W19-A stormkeep cache invalidation verified: raw=0x{mapRawHash:x16} rejected -> canonical=0x{mapCanonicalHash:x16} baked & cached (Version={NavFieldIo.Version})");
            }
            finally
            {
                if (Directory.Exists(tmpCache))
                    Directory.Delete(tmpCache, recursive: true);
            }
        }
    }

    // =============================================================================================
    // Track W19-B1: Extended 256-Tick Horizon + Slope/Ramp Departure Trigger + Discrete Corrective Export
    // =============================================================================================

    [Fact]
    public void W19B1_SafetyVerifier_Extended256TickHorizon_AndSlopeRampDeparture_FindsQuantizedSafeAction()
    {
        Assert.Equal(256, NeuralSafetyVerifier.ExtendedForecastTicks);

        // 0. Verify ActionSpace.NearestMoveIndex round-trips every discrete move 0..8 across rotated frames with 0 B allocs.
        Vector3[] frames =
        {
            Vector3.UnitX,
            Vector3.UnitY,
            -Vector3.UnitX,
            Vector3.Normalize(new Vector3(0.6f, 0.8f, 0f)),
        };
        foreach (Vector3 frame in frames)
        {
            float fx = frame.X, fy = frame.Y;
            Assert.Equal((byte)0, ActionSpace.NearestMoveIndex(Vector3.Zero, frame));
            for (byte idx = 1; idx < ActionSpace.MoveCount; idx++)
            {
                (float mf, float mr) = ActionSpace.MoveComponents(idx);
                Vector3 worldDir = new(fx * mf + fy * mr, fy * mf - fx * mr, 0f);
                Assert.Equal(idx, ActionSpace.NearestMoveIndex(worldDir, frame));
                Assert.Equal(idx, ActionSpace.NearestMoveIndexInFrame(mf, mr));
            }
        }
        // Up to 3 tries: the runtime may allocate once by itself while it recompiles hot code.
        long mapAllocated = long.MaxValue;
        byte accum = 0;
        for (int attempt = 0; attempt < 3 && mapAllocated != 0L; attempt++)
        {
            long mapAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 500; i++)
                accum ^= ActionSpace.NearestMoveIndex(new Vector3(1f, -0.5f, 0f), frames[i & 3]);
            mapAllocated = GC.GetAllocatedBytesForCurrentThread() - mapAllocBefore;
        }
        Assert.Equal(0L, mapAllocated);
        _ = accum;

        // (a) Tall sky drop taking ~180 ticks (strictly between 150 and 210 ticks!) to reach worldMinsZ - 64:
        //     previously Uncertain at 128 ticks, now caught as UnsafeLethal with a verified safe discrete corrective action!
        var skyCol = new CollisionWorld();
        skyCol.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(64f, 192f, 0f), SuperContents.Solid));
        skyCol.BuildGrid();

        var gwSky = new GameWorld(skyCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-128f, 0f, 24f)),
        });
        gwSky.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(skyCol, "w19b1_skydrop", NavFieldIo.GeometryHash(skyCol));
            var features = new MapFeatures();
            features.Build(gwSky.Services.EntityTable.All, gwSky.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(-192f, 0f, 24f));

            Player bot = gwSky.Clients.ClientConnect(isBot: true, netName: "w19sky").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(24f, 0f, 24f);
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            gwSky.ServerServices.ServerEntities.LinkPlayer(bot);

            const float tallSkyWorldMinsZ = -2400f;
            var obs = new float[NeuralObservation.Size];
            obs[NeuralObservation.OffContext + 28] = 1f;
            var fatalJump = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = true, WeaponSelect = -1 };
            Vector3 refFrame = Vector3.UnitX;

            // Confirm physics actually takes 150..210 ticks to hit tallSkyWorldMinsZ - 64 (so 128 ticks would have missed it!).
            {
                var probePhys = new PlayerPhysics();
                var probeEnt = ClonePlayerToScratch(bot);
                var inp = new TempMoveInput
                {
                    ViewAngles = bot.ViewAngles,
                    MoveValues = ActionSpace.ToMoveValues(in fatalJump, refFrame, bot.ViewAngles.Y, 360f),
                };
                int hitTick = -1;
                for (int t = 0; t < 256; t++)
                {
                    inp.ButtonJump = t < NeuralSafetyVerifier.TicksPerDecision;
                    probePhys.Move(probeEnt, inp);
                    if (probeEnt.Origin.Z < tallSkyWorldMinsZ - 64f)
                    {
                        hitTick = t;
                        break;
                    }
                }
                Assert.InRange(hitTick, 150, 210);
                _out.WriteLine($"W19-B1 tall sky drop hits worldMinsZ-64 at tick {hitTick} (beyond old 128 cap, inside new 256 cap)");
            }

            var verifier = new NeuralSafetyVerifier();
            SafetyVerificationResult res = verifier.Evaluate(
                bot, in fatalJump, refFrame, obs, field, route, features,
                gwSky.Time, maxSpeed: 360f, worldMinsZ: tallSkyWorldMinsZ, isStage12: false);

            Assert.True(res.Evaluated);
            Assert.False(res.Uncertain, "180-tick sky drop MUST be resolved as UnsafeLethal inside 256-tick horizon");
            Assert.True(res.ChosenUnsafe);
            Assert.True(res.SafeAlternativeFound);
            Assert.NotEqual(SafetyAlternativeKind.None, res.BestAlternative);
            Assert.InRange(res.CorrectiveMove, (byte)0, (byte)(ActionSpace.MoveCount - 1));
            Assert.False(res.CorrectiveJump);
            Assert.InRange(res.Penalty, 0.001f, NeuralSafetyVerifier.MaxHazardPenalty);

            // (c) Verify feeding (CorrectiveMove, CorrectiveJump) back through ActionSpace.ToMoveValues survives in physics!
            AssertQuantizedCorrectiveActionSurvivesInPhysics(
                bot, res.CorrectiveMove, res.CorrectiveJump, res.BestAlternative == SafetyAlternativeKind.Brake,
                refFrame, maxSpeed: 360f, worldMinsZ: tallSkyWorldMinsZ);

            // Zero allocations on warmed 256-tick Evaluate.
            // Up to 3 tries: the runtime may allocate once by itself while it recompiles hot code.
            long allocated = long.MaxValue;
            for (int attempt = 0; attempt < 3 && allocated != 0L; attempt++)
            {
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 6; i++)
                {
                    _ = verifier.Evaluate(
                        bot, in fatalJump, refFrame, obs, field, route, features,
                        gwSky.Time, maxSpeed: 360f, worldMinsZ: tallSkyWorldMinsZ, isStage12: false);
                }
                allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            }
            Assert.Equal(0L, allocated);
        }
        finally
        {
            gwSky.Shutdown();
        }

        // (b) Fast sloped ramp crest departure into void WITHOUT jumping and with safe landing-perception obs:
        //     initialize obs[OffLanding + 0/12/26] = 1.0f (safe clearance >= 0.25f) so ONLY the W19-B1
        //     slope/ramp departure trigger in IsNearExposedOrHazardEdge can fire (NOT zeroed obs[602] == 0.0f!).
        var rampCol = new CollisionWorld();
        // Solid base slab X in [-384, 128], Z in [-64, 0] with sloped ramp rising on top from X = -128 (Z = 0) to X = 128 (Z = 112, ~23.6 deg).
        // Open abyss beyond X > 128!
        rampCol.AddBrush(Brush.FromBox(new Vector3(-384f, -192f, -64f), new Vector3(128f, 192f, 0f), SuperContents.Solid));
        rampCol.AddBrush(BuildRampBrush(-128f, 128f, -192f, 192f, -64f, 0f, 112f));
        rampCol.BuildGrid();

        var gwRamp = new GameWorld(rampCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-224f, 0f, 24f)),
        });
        gwRamp.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(rampCol, "w19b1_ramp", NavFieldIo.GeometryHash(rampCol));
            var features = new MapFeatures();
            features.Build(gwRamp.Services.EntityTable.All, gwRamp.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(-224f, 0f, 24f));

            Player bot = gwRamp.Clients.ClientConnect(isBot: true, netName: "w19ramp").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;

            // Safe landing-perception obs (no patch hazard, no landing warning, safe forward clearance = 1.0 >= 0.25f)
            // so check 2b (obs[602] <= 0.25f) CANNOT trigger and slope/ramp departure is tested in isolation.
            var safeObs = new float[NeuralObservation.Size];
            safeObs[NeuralObservation.OffLanding + 0] = 1.0f;
            safeObs[NeuralObservation.OffLanding + 12] = 1.0f;
            safeObs[NeuralObservation.OffLanding + 26] = 1.0f;
            var runOffCrest = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };
            Vector3 refFrame = Vector3.UnitX;

            var verifier = new NeuralSafetyVerifier();
            const float rampWorldMinsZ = -1200f;

            // Control 1 (flat floor at X = -224): neither flat ground (UnitZ) nor uninitialized GroundNormal (Zero)
            // may trigger with safeObs.
            TraceResult flatTr = Api.Trace.Trace(
                new Vector3(-224f, 0f, 64f), bot.Mins, bot.Maxs,
                new Vector3(-224f, 0f, -32f), MoveFilter.NoMonsters, bot);
            Assert.True(flatTr.Fraction < 1f && flatTr.PlaneNormal.Z >= 0.999f);
            bot.Origin = flatTr.EndPos;
            bot.OldOrigin = flatTr.EndPos;
            bot.GroundEntity = flatTr.Ent;
            bot.Velocity = new Vector3(320f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            gwRamp.ServerServices.ServerEntities.LinkPlayer(bot);

            bot.GroundNormal = Vector3.UnitZ;
            SafetyVerificationResult flatRes = verifier.Evaluate(
                bot, in runOffCrest, refFrame, safeObs, field, route, features,
                gwRamp.Time, maxSpeed: 360f, worldMinsZ: rampWorldMinsZ, isStage12: false);
            Assert.False(flatRes.Evaluated, "flat ground with safeObs MUST NOT trigger verifier");

            bot.GroundNormal = Vector3.Zero;
            SafetyVerificationResult zeroNormalFlatRes = verifier.Evaluate(
                bot, in runOffCrest, refFrame, safeObs, field, route, features,
                gwRamp.Time, maxSpeed: 360f, worldMinsZ: rampWorldMinsZ, isStage12: false);
            Assert.False(zeroNormalFlatRes.Evaluated, "uninitialized GroundNormal == Vector3.Zero on flat ground with safeObs MUST NOT trigger verifier");

            // Control 2 (mid-ramp at X = -48, 176 qu before crest — outside flat 144-qu probe range, inside W19-B1 192-qu ramp probe):
            // flat GroundNormal == UnitZ and uninitialized GroundNormal == Zero MUST NOT trigger, whereas the real sloped
            // GroundNormal at the exact same position/velocity/safeObs MUST trigger on its own!
            TraceResult midRampTr = Api.Trace.Trace(
                new Vector3(-48f, 0f, 160f), bot.Mins, bot.Maxs,
                new Vector3(-48f, 0f, -32f), MoveFilter.NoMonsters, bot);
            Assert.True(midRampTr.Fraction < 1f && midRampTr.PlaneNormal.Z > 0.7f && midRampTr.PlaneNormal.Z < 0.995f,
                $"expected mid-ramp sloped normal Z in (0.7, 0.995), got {midRampTr.PlaneNormal}");
            bot.Origin = midRampTr.EndPos;
            bot.OldOrigin = midRampTr.EndPos;
            bot.GroundEntity = midRampTr.Ent;
            bot.Velocity = new Vector3(320f, 0f, 0f); // pure horizontal speed, Velocity.Z == 0
            gwRamp.ServerServices.ServerEntities.LinkPlayer(bot);

            bot.GroundNormal = Vector3.UnitZ;
            SafetyVerificationResult midFlatNormalRes = verifier.Evaluate(
                bot, in runOffCrest, refFrame, safeObs, field, route, features,
                gwRamp.Time, maxSpeed: 360f, worldMinsZ: rampWorldMinsZ, isStage12: false);
            Assert.False(midFlatNormalRes.Evaluated, "flat GroundNormal at 176 qu before crest with safeObs MUST NOT trigger");

            bot.GroundNormal = Vector3.Zero;
            SafetyVerificationResult midZeroNormalRes = verifier.Evaluate(
                bot, in runOffCrest, refFrame, safeObs, field, route, features,
                gwRamp.Time, maxSpeed: 360f, worldMinsZ: rampWorldMinsZ, isStage12: false);
            Assert.False(midZeroNormalRes.Evaluated, "uninitialized GroundNormal == Vector3.Zero at 176 qu before crest with safeObs MUST NOT trigger");

            bot.GroundNormal = midRampTr.PlaneNormal;
            SafetyVerificationResult midSlopedRes = verifier.Evaluate(
                bot, in runOffCrest, refFrame, safeObs, field, route, features,
                gwRamp.Time, maxSpeed: 360f, worldMinsZ: rampWorldMinsZ, isStage12: false);
            Assert.True(midSlopedRes.Evaluated, "real sloped GroundNormal at 176 qu before crest MUST fire slope/ramp departure trigger on its own with safeObs");

            // Ground-settle on the sloped ramp at X = 48 (80 qu before the crest at X = 128) via real trace!
            TraceResult rampTr = Api.Trace.Trace(
                new Vector3(48f, 0f, 160f), bot.Mins, bot.Maxs,
                new Vector3(48f, 0f, -32f), MoveFilter.NoMonsters, bot);
            Assert.True(rampTr.Fraction < 1f && rampTr.PlaneNormal.Z > 0.7f && rampTr.PlaneNormal.Z < 0.995f,
                $"expected sloped ramp contact normal Z in (0.7, 0.995), got {rampTr.PlaneNormal}");

            bot.Origin = rampTr.EndPos;
            bot.OldOrigin = rampTr.EndPos;
            bot.GroundNormal = rampTr.PlaneNormal;
            bot.GroundEntity = rampTr.Ent;
            // Fast ramp-up velocity (xySpeed = 320 >= 180, upward Velocity.Z = 140 > 40) — NO jump button!
            bot.Velocity = new Vector3(320f, 0f, 140f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            gwRamp.ServerServices.ServerEntities.LinkPlayer(bot);

            SafetyVerificationResult rampRes = verifier.Evaluate(
                bot, in runOffCrest, refFrame, safeObs, field, route, features,
                gwRamp.Time, maxSpeed: 360f, worldMinsZ: rampWorldMinsZ, isStage12: false);

            Assert.True(rampRes.Evaluated, "fast sloped ramp crest approaching void MUST trigger verifier with safeObs");
            Assert.True(rampRes.ChosenUnsafe, "running fast over sloped ramp crest into void without jumping MUST be flagged unsafe");
            Assert.True(rampRes.SafeAlternativeFound, "verifier MUST find a safe discrete corrective action on the ramp");
            Assert.NotEqual(SafetyAlternativeKind.None, rampRes.BestAlternative);
            Assert.InRange(rampRes.CorrectiveMove, (byte)0, (byte)(ActionSpace.MoveCount - 1));

            // Feeding quantized (CorrectiveMove, CorrectiveJump) back through ActionSpace.ToMoveValues survives in physics!
            AssertQuantizedCorrectiveActionSurvivesInPhysics(
                bot, rampRes.CorrectiveMove, rampRes.CorrectiveJump, rampRes.BestAlternative == SafetyAlternativeKind.Brake,
                refFrame, maxSpeed: 360f, worldMinsZ: rampWorldMinsZ);

            // Zero allocations on warmed ramp evaluation.
            // Up to 3 tries: the runtime may allocate once by itself while it recompiles hot code.
            long rampAllocated = long.MaxValue;
            for (int attempt = 0; attempt < 3 && rampAllocated != 0L; attempt++)
            {
                long rampAllocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 6; i++)
                {
                    _ = verifier.Evaluate(
                        bot, in runOffCrest, refFrame, safeObs, field, route, features,
                        gwRamp.Time, maxSpeed: 360f, worldMinsZ: rampWorldMinsZ, isStage12: false);
                }
                rampAllocated = GC.GetAllocatedBytesForCurrentThread() - rampAllocBefore;
            }
            Assert.Equal(0L, rampAllocated);
            _out.WriteLine($"W19-B1 sloped ramp departure caught (isolated with safeObs): alt={rampRes.BestAlternative} move={rampRes.CorrectiveMove} jump={rampRes.CorrectiveJump}");
        }
        finally
        {
            gwRamp.Shutdown();
        }

        // (d) Verify CorrectiveJump == true when jumping across a 180-qu chasm is the route-optimal safe alternative!
        // Walking at 360 qu/s falls ~67 qu before reaching X=180 (into the pit), while jumping carries ~234 qu cleanly onto the far deck.
        var gapCol = new CollisionWorld();
        gapCol.AddBrush(Brush.FromBox(new Vector3(-192f, -128f, -32f), new Vector3(0f, 128f, 0f), SuperContents.Solid));
        gapCol.AddBrush(Brush.FromBox(new Vector3(180f, -128f, -32f), new Vector3(512f, 128f, 0f), SuperContents.Solid));
        gapCol.BuildGrid();

        var gwGap = new GameWorld(gapCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-96f, 0f, 24f)),
        });
        gwGap.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(gapCol, "w19b1_gap_jump", NavFieldIo.GeometryHash(gapCol));
            var features = new MapFeatures();
            features.Build(gwGap.Services.EntityTable.All, gwGap.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(448f, 0f, 24f));

            Player bot = gwGap.Clients.ClientConnect(isBot: true, netName: "w19gap").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(-24f, 0f, 24f);
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            gwGap.ServerServices.ServerEntities.LinkPlayer(bot);

            var obs = new float[NeuralObservation.Size];
            var walkIntoPit = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };
            var verifier = new NeuralSafetyVerifier();
            SafetyVerificationResult gapRes = verifier.Evaluate(
                bot, in walkIntoPit, Vector3.UnitX, obs, field, route, features,
                gwGap.Time, maxSpeed: 360f, worldMinsZ: -512f, isStage12: false);

            _out.WriteLine($"W19-B1 gapRes: eval={gapRes.Evaluated} unsafe={gapRes.ChosenUnsafe} unc={gapRes.Uncertain} safeAlt={gapRes.SafeAlternativeFound} alt={gapRes.BestAlternative} move={gapRes.CorrectiveMove} jump={gapRes.CorrectiveJump}");
            Assert.True(gapRes.Evaluated && gapRes.ChosenUnsafe && gapRes.SafeAlternativeFound,
                $"expected unsafe walkIntoPit with safe Jump alternative, got eval={gapRes.Evaluated} unsafe={gapRes.ChosenUnsafe} unc={gapRes.Uncertain} safeAlt={gapRes.SafeAlternativeFound} alt={gapRes.BestAlternative}");
            Assert.Equal(SafetyAlternativeKind.Jump, gapRes.BestAlternative);
            Assert.Equal((byte)1, gapRes.CorrectiveMove);
            Assert.True(gapRes.CorrectiveJump);

            AssertQuantizedCorrectiveActionSurvivesInPhysics(
                bot, gapRes.CorrectiveMove, gapRes.CorrectiveJump, isBrake: false,
                Vector3.UnitX, maxSpeed: 360f, worldMinsZ: -512f);
        }
        finally
        {
            gwGap.Shutdown();
        }
    }

    private static Entity ClonePlayerToScratch(Player bot) => new()
    {
        Owner = bot,
        Origin = bot.Origin,
        OldOrigin = bot.Origin,
        Velocity = bot.Velocity,
        Angles = bot.Angles,
        ViewAngles = bot.ViewAngles,
        Mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins,
        Maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs,
        ViewOfs = bot.ViewOfs,
        IsDucked = bot.IsDucked,
        MoveType = MoveType.Walk,
        Solid = Solid.Not,
        DeadState = DeadFlag.No,
        Flags = (bot.Flags & ~EntFlags.Client) | EntFlags.JumpReleased,
        LastFlags = (bot.Flags & ~EntFlags.Client) | EntFlags.JumpReleased,
        Gravity = bot.Gravity,
        GroundEntity = bot.GroundEntity,
        GroundNormal = bot.GroundNormal,
        WaterLevel = bot.WaterLevel,
        WaterType = bot.WaterType,
        OnSlick = bot.OnSlick,
        LastGroundTime = bot.LastGroundTime,
        SpeedMultiplier = bot.SpeedMultiplier > 0f ? bot.SpeedMultiplier : 1f,
    };

    private static void AssertQuantizedCorrectiveActionSurvivesInPhysics(
        Player bot, byte correctiveMove, bool correctiveJump, bool isBrake,
        Vector3 refFrame, float maxSpeed, float worldMinsZ)
    {
        var phys = new PlayerPhysics();
        Entity ent = ClonePlayerToScratch(bot);
        (float qf, float qr) = ActionSpace.MoveComponents(correctiveMove);
        var act = new NeuralAction { MoveForward = qf, MoveRight = qr, Jump = correctiveJump, WeaponSelect = -1 };
        Vector3 firstMove = ActionSpace.ToMoveValues(in act, refFrame, bot.ViewAngles.Y, maxSpeed);

        var inp = new TempMoveInput { ViewAngles = bot.ViewAngles };
        int supportedTicks = 0;
        for (int t = 0; t < 96; t++)
        {
            if (isBrake && t >= NeuralSafetyVerifier.TicksPerDecision)
            {
                float vx = ent.Velocity.X, vy = ent.Velocity.Y;
                if (vx * vx + vy * vy > 225f)
                {
                    byte bm = ActionSpace.NearestMoveIndex(new Vector3(-vx, -vy, 0f), refFrame);
                    (float bf, float br) = ActionSpace.MoveComponents(bm);
                    var ba = new NeuralAction { MoveForward = bf, MoveRight = br, WeaponSelect = -1 };
                    inp.MoveValues = ActionSpace.ToMoveValues(in ba, refFrame, bot.ViewAngles.Y, maxSpeed);
                }
                else
                {
                    inp.MoveValues = Vector3.Zero;
                }
            }
            else
            {
                inp.MoveValues = firstMove;
            }
            inp.ButtonJump = correctiveJump && t < NeuralSafetyVerifier.TicksPerDecision;
            phys.Move(ent, inp);
            Assert.True(ent.Origin.Z >= worldMinsZ - 64f,
                $"quantized corrective action (move={correctiveMove}, jump={correctiveJump}) fell into void at tick {t}");
            if (ent.OnGround)
                supportedTicks++;
            else
                supportedTicks = 0;
            if (supportedTicks >= NeuralSafetyVerifier.MinSafeSupportedTicks && t >= NeuralSafetyVerifier.ShortForecastTicks - 1)
                return;
        }
        Assert.True(supportedTicks >= NeuralSafetyVerifier.MinSafeSupportedTicks,
            $"quantized corrective action (move={correctiveMove}, jump={correctiveJump}) failed to achieve >= 8 grounded ticks (got {supportedTicks})");
    }

    // =============================================================================================
    // Track W19-B2: Gated Training-Only Supervision Trailer on StepResult (Zero Alloc & Gated)
    // =============================================================================================

    [Fact]
    public void W19B2_TrainSupervisionTrailer_SpeedDrillAndHazardLabels_ZeroAllocAndGated()
    {
        // Verify magic constant byte order is exact ASCII "SUP2" little-endian (upgraded in Wave 20 W20-F1).
        Span<byte> magicBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(magicBytes, TrainingEnv.TrainSupervisionTrailerMagic);
        Assert.Equal((byte)'S', magicBytes[0]);
        Assert.Equal((byte)'U', magicBytes[1]);
        Assert.Equal((byte)'P', magicBytes[2]);
        Assert.Equal((byte)'2', magicBytes[3]);

        // Verify cvar default registration is "0".
        var store = new CvarService();
        Cvars.RegisterDefaultsInto(store);
        Assert.True(store.Has("bot_neural_train_supervision"));
        Assert.Equal("0", store.GetString("bot_neural_train_supervision"));
        Assert.Equal(0f, store.GetFloat("bot_neural_train_supervision"));

        ResetWave19Cvars();
        try
        {
            // (a) Default bot_neural_train_supervision=0 emits 0 extra trailer bytes and TrainSupervisionActive == false.
            {
                var envDefault = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 2,
                    Stage = CourseGenerator.Stage.Flat,
                    Seed = 1901,
                    BenchMode = false,
                });
                var obs = new float[2 * TrainingEnv.ObservationSize];
                var rew = new float[2];
                var done = new byte[2];
                var trunc = new byte[2];
                var act = new float[2 * ActionEncoding.Size];
                var trailerBuf = new byte[32];
                try
                {
                    envDefault.Reset(obs);
                    Assert.False(envDefault.TrainSupervisionActive);
                    Assert.Equal(0, Program.GetStepResultSupervisionTrailerLength(envDefault));
                    envDefault.Step(act, obs, rew, done, trunc);
                    Assert.Equal(0, Program.WriteStepResultSupervisionTrailer(envDefault, trailerBuf));
                }
                finally
                {
                    envDefault.Shutdown();
                }
            }

            // (b) BenchMode=true ALWAYS forces TrainSupervisionActive == false even when cvar=1,
            //     and SetEvalPolicy(net) also forces TrainSupervisionActive == false!
            {
                TrainingEnv.ExtraCvars["bot_neural_train_supervision"] = "1";
                TrainingEnv.ExtraCvars["bot_neural_speed_drills"] = "1";
                TrainingEnv.ExtraCvars["bot_neural_pro_strafe"] = "1";

                var envBench = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = CourseGenerator.Stage.Flat,
                    Seed = 1902,
                    BenchMode = true,
                });
                var obs = new float[TrainingEnv.ObservationSize];
                var rew = new float[1];
                var done = new byte[1];
                var trunc = new byte[1];
                var act = new float[ActionEncoding.Size];
                var trailerBuf = new byte[16];
                try
                {
                    Assert.False(envBench.TrainSupervisionActive);
                    envBench.Reset(obs);
                    Assert.False(envBench.TrainSupervisionActive, "BenchMode MUST force TrainSupervisionActive == false");
                    Assert.Equal(0f, Cvars.FloatOr("bot_neural_train_supervision", 0f));
                    Assert.Equal(0, Program.GetStepResultSupervisionTrailerLength(envBench));
                    envBench.Step(act, obs, rew, done, trunc);
                    Assert.Equal(0, Program.WriteStepResultSupervisionTrailer(envBench, trailerBuf));
                }
                finally
                {
                    envBench.Shutdown();
                }

                var envEval = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = CourseGenerator.Stage.Flat,
                    Seed = 1903,
                    BenchMode = false,
                });
                try
                {
                    envEval.SetEvalPolicy(PolicyNetwork.CreateUntrained(TrainingEnv.ObservationSize, ActionSpace.Size));
                    Assert.False(envEval.TrainSupervisionActive, "SetEvalPolicy MUST force TrainSupervisionActive == false");
                    envEval.Reset(obs);
                    Assert.False(envEval.TrainSupervisionActive);
                    Assert.Equal(0, Program.GetStepResultSupervisionTrailerLength(envEval));
                }
                finally
                {
                    envEval.Shutdown();
                }
            }

            // (c) On S1 (Flat straight) and S2 (Corridor gentle bend) with speed_drills=1, pro_strafe=1,
            //     train_supervision=1: TrainSupFlagSpeedJumpOpp fires cleanly on grounded launch AND airborne
            //     pre-landing window (obs[576]>=0.99 && obs[577]<=0.0625), NEVER at mid-air apex, NEVER within
            //     192 qu of goal, serializes exact [SUP1][flags][move] trailer, and incurs 0 B allocations!
            int gentleBendSeed = 1911;
            while (new Random(gentleBendSeed * 7919 + 1).Next(2) != 1)
                gentleBendSeed++;

            foreach (CourseGenerator.Stage stage in new[] { CourseGenerator.Stage.Flat, CourseGenerator.Stage.Corridor })
            {
                ResetWave19Cvars();
                TrainingEnv.ExtraCvars["bot_neural_speed_drills"] = "1";
                TrainingEnv.ExtraCvars["bot_neural_pro_strafe"] = "1";
                TrainingEnv.ExtraCvars["bot_neural_traversal_gaze"] = "1";
                TrainingEnv.ExtraCvars["bot_neural_train_supervision"] = "1";

                int stageSeed = stage == CourseGenerator.Stage.Flat ? 1910 : gentleBendSeed;
                var env = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = stage,
                    Seed = stageSeed,
                    BenchMode = false,
                    TraceFan = false,
                });
                var obs = new float[TrainingEnv.ObservationSize];
                var rew = new float[1];
                var done = new byte[1];
                var trunc = new byte[1];
                var act = new float[ActionEncoding.Size];
                var flagsOut = new byte[1];
                var moveOut = new byte[1];
                var maskOut = new uint[1];
                var trailerBuf = new byte[10];
                try
                {
                    env.Reset(obs);
                    Assert.True(env.TrainSupervisionActive);
                    Assert.Equal(10, Program.GetStepResultSupervisionTrailerLength(env));

                    // Immediately after Reset(), supervision labels MUST be zeroed.
                    env.CopyTrainSupervision(flagsOut, moveOut, maskOut);
                    Assert.Equal((byte)0, flagsOut[0]);
                    Assert.Equal((byte)0, moveOut[0]);
                    Assert.Equal(0u, maskOut[0]);

                    int groundedOppCount = 0;
                    int preLandAirOppCount = 0;
                    int apexNonOppCount = 0;
                    int nearGoalChecked = 0;

                    for (int step = 0; step < 220; step++)
                    {
                        Player p = env.AgentPlayer(0);
                        bool onGroundBefore = p.OnGround;
                        float landSafeBefore = obs[NeuralObservation.OffLanding + 0];
                        float landTimeBefore = obs[NeuralObservation.OffLanding + 1];
                        float distGoalBefore = (p.Origin - env.AgentTarget(0)).Length();
                        bool inWindowBefore = onGroundBefore
                            || (landSafeBefore >= 0.99f && landTimeBefore <= 0.0625f);

                        // Hold forward and jump in the hop window to build bunnyhop/strafe speed across 200+ steps.
                        act[0] = 1f;
                        act[1] = inWindowBefore ? 1f : 0f;
                        env.Step(act, obs, rew, done, trunc);

                        env.CopyTrainSupervision(flagsOut, moveOut, maskOut);
                        int written = Program.WriteStepResultSupervisionTrailer(env, trailerBuf);
                        Assert.Equal(10, written);
                        Assert.Equal(TrainingEnv.TrainSupervisionTrailerMagic, BinaryPrimitives.ReadUInt32LittleEndian(trailerBuf));
                        Assert.Equal(flagsOut[0], trailerBuf[4]);
                        Assert.Equal(moveOut[0], trailerBuf[5]);
                        Assert.Equal(maskOut[0], BinaryPrimitives.ReadUInt32LittleEndian(trailerBuf.AsSpan(6, 4)));

                        bool speedOpp = (flagsOut[0] & TrainingEnv.TrainSupFlagSpeedJumpOpp) != 0;
                        if (distGoalBefore <= 192f)
                        {
                            nearGoalChecked++;
                            Assert.False(speedOpp, "TrainSupFlagSpeedJumpOpp MUST NOT fire within 192 qu of goal");
                        }
                        if (!inWindowBefore)
                        {
                            Assert.False(speedOpp, "TrainSupFlagSpeedJumpOpp MUST NOT fire outside launch/pre-landing window");
                            if (!onGroundBefore && landTimeBefore > 0.12f)
                                apexNonOppCount++;
                        }
                        else if (speedOpp)
                        {
                            if (onGroundBefore) groundedOppCount++;
                            else preLandAirOppCount++;
                        }

                        if (done[0] != 0 || trunc[0] != 0)
                            break;
                    }

                    Assert.True(groundedOppCount >= 1, $"{stage}: expected grounded speed-drill jump opportunities, got {groundedOppCount}");
                    Assert.True(preLandAirOppCount >= 1, $"{stage}: expected airborne pre-landing hop-window opportunities, got {preLandAirOppCount}");
                    Assert.True(apexNonOppCount >= 1, $"{stage}: expected mid-air apex steps with SpeedJumpOpp == 0");

                    // Also test teleporting right next to the goal (<= 192 qu): SpeedJumpOpp MUST stay 0!
                    env.Reset(obs);
                    Player botNear = env.AgentPlayer(0);
                    Vector3 tgt = env.AgentTarget(0);
                    Vector3 toSp = Vector3.Normalize(env.AgentSpawn(0) - tgt);
                    botNear.Origin = tgt + toSp * 128f;
                    botNear.OldOrigin = botNear.Origin;
                    botNear.Velocity = Vector3.Zero;
                    botNear.Flags |= EntFlags.OnGround;
                    act[0] = 1f;
                    act[1] = 0f;
                    env.Step(act, obs, rew, done, trunc);
                    env.CopyTrainSupervision(flagsOut, moveOut);
                    Assert.Equal(0, flagsOut[0] & TrainingEnv.TrainSupFlagSpeedJumpOpp);

                    // Zero-allocation verification for supervision copy + trailer serialization + safety gate over 200+ calls!
                    env.Reset(obs);
                    Player botAlloc = env.AgentPlayer(0);
                    // Warm up JIT on CopyTrainSupervision + WriteStepResultSupervisionTrailer + Frames wire write.
                    var ms = new MemoryStream(1024);
                    var wireFrames = new Frames(ms);
                    for (int w = 0; w < 20; w++)
                    {
                        env.CopyTrainSupervision(flagsOut, moveOut, maskOut);
                        _ = Program.WriteStepResultSupervisionTrailer(env, trailerBuf);
                        Span<byte> dst = wireFrames.ReserveSendPayload(10);
                        _ = Program.WriteStepResultSupervisionTrailer(env, dst);
                    }

                    long supAlloc = long.MaxValue;
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        long supAllocBefore = GC.GetAllocatedBytesForCurrentThread();
                        for (int k = 0; k < 200; k++)
                        {
                            env.CopyTrainSupervision(flagsOut, moveOut, maskOut);
                            _ = Program.WriteStepResultSupervisionTrailer(env, trailerBuf);
                            Span<byte> dst = wireFrames.ReserveSendPayload(10);
                            _ = Program.WriteStepResultSupervisionTrailer(env, dst);
                        }
                        supAlloc = GC.GetAllocatedBytesForCurrentThread() - supAllocBefore;
                        if (supAlloc == 0L)
                            break;
                    }
                    Assert.Equal(0L, supAlloc);

                    // Verify EvaluateSpeedJumpSupervisionSafety itself allocates 0 B across 200 iterations!
                    NavField? liveField = env.World?.Bots.Neural?.Field;
                    Assert.NotNull(liveField);
                    NavDistanceField liveRoute = NavDistanceField.Build(liveField!, env.AgentTarget(0));
                    var ribPts = new Vector3[NeuralObservation.RouteSamples];
                    var ribHaz = new float[NeuralObservation.RouteSamples];
                    var ribExt = new float[NeuralObservation.RibbonExtraFloats];
                    liveRoute.SampleCompositeCorridorAndRibbon(
                        botAlloc.Origin, null, 320f, NeuralObservation.RouteSpacing,
                        ribPts, ribHaz, ribExt, out Vector3 nearPt, out Vector3 farPt, out float dHere,
                        isAirborne: false, features: null);
                    MoveIntent supIntent = WithPrecomputedRibbon(
                        new MoveIntent
                        {
                            GoalPos = env.AgentTarget(0),
                            CorridorA = nearPt,
                            CorridorB = farPt,
                            Urgency = 1f,
                            Route = liveRoute,
                            ArrivalMode = ArrivalSemantic.PassThrough,
                        },
                        ribPts, ribHaz, ribExt, dHere, hasDHere: true);
                    for (int w = 0; w < 16; w++)
                        _ = TraversalController.EvaluateSpeedJumpSupervisionSafety(botAlloc, in supIntent, liveField, null, 360f);

                    long gateAlloc = long.MaxValue;
                    bool gateRes = true;
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        long gateAllocBefore = GC.GetAllocatedBytesForCurrentThread();
                        gateRes = true;
                        for (int k = 0; k < 200; k++)
                            gateRes &= TraversalController.EvaluateSpeedJumpSupervisionSafety(botAlloc, in supIntent, liveField, null, 360f);
                        gateAlloc = GC.GetAllocatedBytesForCurrentThread() - gateAllocBefore;
                        if (gateAlloc == 0L)
                            break;
                    }
                    Assert.True(gateRes);
                    Assert.Equal(0L, gateAlloc);

                    // Verify 0 B additional allocation across 200 live env.Step() calls when supervision is active
                    // vs disabled on the exact same trajectory!
                    for (int w = 0; w < 10; w++)
                    {
                        act[0] = 1f;
                        act[1] = 1f;
                        env.Step(act, obs, rew, done, trunc);
                        if (done[0] != 0 || trunc[0] != 0) env.Reset(obs);
                    }

                    long RunTimedSteps(bool supOn, out int count)
                    {
                        TrainingEnv.ExtraCvars["bot_neural_train_supervision"] = supOn ? "1" : "0";
                        var timedEnv = new TrainingEnv(new TrainingEnv.Config
                        {
                            Agents = 1,
                            Stage = stage,
                            Seed = stageSeed,
                            BenchMode = false,
                            TraceFan = false,
                        });
                        try
                        {
                            timedEnv.Reset(obs);
                            long before = GC.GetAllocatedBytesForCurrentThread();
                            count = 0;
                            for (int k = 0; k < 200; k++)
                            {
                                act[0] = 1f;
                                act[1] = (k % 8 == 0) ? 1f : 0f;
                                timedEnv.Step(act, obs, rew, done, trunc);
                                _ = Program.WriteStepResultSupervisionTrailer(timedEnv, trailerBuf);
                                count++;
                                if (done[0] != 0 || trunc[0] != 0) break;
                            }
                            return GC.GetAllocatedBytesForCurrentThread() - before;
                        }
                        finally
                        {
                            timedEnv.Shutdown();
                        }
                    }

                    // Warm both supOn=false and supOn=true timed trajectories once before measuring, then allow up to
                    // 3 steady-state pairs so a one-time tiered-JIT / Dynamic PGO allocation during either branch
                    // cannot flake CI (e.g., supOn=false absorbing 1,408 B cold and making delta -1,408 B).
                    _ = RunTimedSteps(supOn: false, out _);
                    _ = RunTimedSteps(supOn: true, out _);

                    long stepAllocOff = 0, stepAllocOn = 0;
                    int steppedOff = 0, steppedOn = 0;
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        stepAllocOff = RunTimedSteps(supOn: false, out steppedOff);
                        stepAllocOn = RunTimedSteps(supOn: true, out steppedOn);
                        if (steppedOff == steppedOn && stepAllocOn - stepAllocOff == 0L)
                            break;
                    }
                    Assert.Equal(steppedOff, steppedOn);
                    Assert.Equal(0L, stepAllocOn - stepAllocOff);
                    _out.WriteLine($"W19-B2 {stage} (seed={stageSeed}): groundedOpp={groundedOppCount}, preLandAirOpp={preLandAirOppCount}, apexNonOpp={apexNonOppCount}, nearGoal={nearGoalChecked}, stepped={steppedOn}, supTrailerAlloc={supAlloc}B, gateAlloc={gateAlloc}B, stepDeltaAlloc={stepAllocOn - stepAllocOff}B");
                }
                finally
                {
                    env.Shutdown();
                }
            }

            // (d) Hazard corrective label (TrainSupFlagHazardCorrValid + quantized Move/Jump) fires at state t
            //     BEFORE death/auto-reset on a real-map stage (S6 RealMaps, Wave 21 W21-A1) when a grounded bot
            //     chooses a lethal hazard action!
            //     Tested with Agents=2 (auto-reset ON!) so even if agent 0 dies and auto-resets during Step(),
            //     its state-t corrective hazard label MUST survive intact in CopyTrainSupervision & trailer!
            {
                ResetWave19Cvars();
                TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "1";
                TrainingEnv.ExtraCvars["bot_neural_train_supervision"] = "1";
                TrainingEnv.ExtraCvars["bot_neural_auto_reset"] = "1";

                var envHaz = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 2,
                    Stage = CourseGenerator.Stage.RealMaps,
                    Seed = 1920,
                    BenchMode = false,
                    TraceFan = false,
                });
                var obs = new float[2 * TrainingEnv.ObservationSize];
                var rew = new float[2];
                var done = new byte[2];
                var trunc = new byte[2];
                var act = new float[2 * ActionEncoding.Size];
                var flagsOut = new byte[2];
                var moveOut = new byte[2];
                var maskOut = new uint[2];
                var trailerBuf = new byte[4 + 6 * 2];
                try
                {
                    envHaz.Reset(obs);
                    Assert.True(envHaz.IsSafetyVerifierActive);
                    Assert.True(envHaz.TrainSupervisionActive);

                    // Spawn a lethal trigger_hurt 220 qu ahead of agent 0 along fwdToGoal (guaranteed strictly inside
                    // the room since |Target - Spawn| >= 512 qu) while agent 1 stands safely still at spawn!
                    Player p0Walk = envHaz.AgentPlayer(0);
                    Vector3 walkFwd = envHaz.AgentTarget(0) - p0Walk.Origin;
                    walkFwd.Z = 0f;
                    walkFwd = walkFwd.LengthSquared() > 1f ? Vector3.Normalize(walkFwd) : Vector3.UnitX;

                    Entity aheadHurt = Api.Entities.Spawn();
                    aheadHurt.ClassName = "trigger_hurt";
                    aheadHurt.Dmg = 10000f;
                    aheadHurt.Solid = Solid.Trigger;
                    aheadHurt.Touch = (self, other) =>
                    {
                        if (other is Player pl && !pl.IsDead && pl.Health > 0f)
                            Combat.Damage(pl, self, self, 10000f, DeathTypes.Void, pl.Origin, Vector3.Zero);
                    };
                    Api.Entities.SetOrigin(aheadHurt, p0Walk.Origin + walkFwd * 220f);
                    Api.Entities.SetSize(aheadHurt, new Vector3(-32f, -32f, -32f), new Vector3(32f, 32f, 96f));
                    envHaz.World!.Bots.Neural!.Features!.Build(envHaz.World.Services.EntityTable.All, envHaz.World.Warpzones.Zones);

                    bool sawHazardCorrLabel = false;
                    byte capturedFlags = 0;
                    byte capturedMove = 0;
                    for (int step = 0; step < 120; step++)
                    {
                        // Agent 0: walk forward (move=1) directly toward the lethal trigger_hurt ahead.
                        act[0] = 1f;
                        act[1] = 0f;
                        // Agent 1: stand still safely at spawn.
                        act[ActionEncoding.Size + 0] = 0f;
                        act[ActionEncoding.Size + 1] = 0f;

                        envHaz.Step(act, obs, rew, done, trunc);
                        envHaz.CopyTrainSupervision(flagsOut, moveOut, maskOut);
                        int written = Program.WriteStepResultSupervisionTrailer(envHaz, trailerBuf);
                        Assert.Equal(16, written);
                        Assert.Equal(TrainingEnv.TrainSupervisionTrailerMagic, BinaryPrimitives.ReadUInt32LittleEndian(trailerBuf));
                        Assert.Equal(flagsOut[0], trailerBuf[4]);
                        Assert.Equal(flagsOut[1], trailerBuf[5]);
                        Assert.Equal(moveOut[0], trailerBuf[6]);
                        Assert.Equal(moveOut[1], trailerBuf[7]);
                        Assert.Equal(maskOut[0], BinaryPrimitives.ReadUInt32LittleEndian(trailerBuf.AsSpan(8, 4)));
                        Assert.Equal(maskOut[1], BinaryPrimitives.ReadUInt32LittleEndian(trailerBuf.AsSpan(12, 4)));

                        // Agent 1 standing at spawn MUST NOT emit hazard corrective label.
                        Assert.Equal(0, flagsOut[1] & TrainingEnv.TrainSupFlagHazardCorrValid);

                        if ((flagsOut[0] & TrainingEnv.TrainSupFlagHazardCorrValid) != 0)
                        {
                            sawHazardCorrLabel = true;
                            capturedFlags = flagsOut[0];
                            capturedMove = moveOut[0];
                            Assert.InRange(capturedMove, (byte)0, (byte)(ActionSpace.MoveCount - 1));
                            // SpeedJumpOpp must NEVER co-fire on RealMaps or when verifier flagged unsafe.
                            Assert.Equal(0, capturedFlags & TrainingEnv.TrainSupFlagSpeedJumpOpp);
                            break;
                        }
                    }

                    Assert.True(sawHazardCorrLabel,
                        "expected TrainSupFlagHazardCorrValid + quantized corrective move to fire on state t before hazard death");
                    Assert.NotNull(envHaz.SafetyVerifier);
                    Assert.True(envHaz.SafetyVerifier!.SafeAlternativeFoundCount >= 1);
                    _out.WriteLine($"W19-B2 hazard corrective label captured on RealMaps: flags=0x{capturedFlags:x2} move={capturedMove} jump={(capturedFlags & TrainingEnv.TrainSupFlagHazardCorrJump) != 0}");

                    // Verify state-t hazard corrective label STILL survives CopyTrainSupervision & trailer even when
                    // the agent dies AND auto-resets in-place during the EXACT same Step()!
                    envHaz.Reset(obs);
                    Player p0 = envHaz.AgentPlayer(0);
                    Vector3 fwdToGoal = envHaz.AgentTarget(0) - p0.Origin;
                    fwdToGoal.Z = 0f;
                    fwdToGoal = fwdToGoal.LengthSquared() > 1f ? Vector3.Normalize(fwdToGoal) : Vector3.UnitX;
                    // Spawn an immediate lethal trigger_hurt 8 qu outside the player+hurt Minkowski boundary along
                    // fwdToGoal (works for any heading angle) so stepping forward kills agent 0 inside the exact 4-tick
                    // Step() while the verifier certifies braking/lateral/back as safe at state t!
                    float edgeDist = 44f / MathF.Max(MathF.Abs(fwdToGoal.X), MathF.Abs(fwdToGoal.Y)) + 8f;
                    Entity edgeHurt = Api.Entities.Spawn();
                    edgeHurt.ClassName = "trigger_hurt";
                    edgeHurt.Dmg = 10000f;
                    edgeHurt.Solid = Solid.Trigger;
                    edgeHurt.Touch = (self, other) =>
                    {
                        if (other is Player pl && !pl.IsDead && pl.Health > 0f)
                            Combat.Damage(pl, self, self, 10000f, DeathTypes.Void, pl.Origin, Vector3.Zero);
                    };
                    Api.Entities.SetOrigin(edgeHurt, p0.Origin + fwdToGoal * edgeDist);
                    Api.Entities.SetSize(edgeHurt, new Vector3(-28f, -28f, -32f), new Vector3(28f, 28f, 96f));
                    envHaz.World!.Bots.Neural!.Features!.Build(envHaz.World.Services.EntityTable.All, envHaz.World.Warpzones.Zones);

                    p0.Velocity = fwdToGoal * 360f;
                    p0.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                    act[0] = 1f; // move forward into immediate lethal trigger_hurt!
                    act[1] = 0f;
                    act[ActionEncoding.Size + 0] = 0f;
                    act[ActionEncoding.Size + 1] = 0f;
                    envHaz.Step(act, obs, rew, done, trunc);
                    envHaz.CopyTrainSupervision(flagsOut, moveOut);
                    Assert.Equal((byte)1, done[0]); // agent 0 died and auto-reset on THIS step!
                    Assert.NotEqual(0, flagsOut[0] & TrainingEnv.TrainSupFlagHazardCorrValid);
                    Assert.InRange(moveOut[0], (byte)0, (byte)(ActionSpace.MoveCount - 1));

                    // Reset MUST clear supervision buffers cleanly.
                    envHaz.Reset(obs);
                    envHaz.CopyTrainSupervision(flagsOut, moveOut);
                    Assert.Equal((byte)0, flagsOut[0]);
                    Assert.Equal((byte)0, flagsOut[1]);
                    Assert.Equal((byte)0, moveOut[0]);
                    Assert.Equal((byte)0, moveOut[1]);
                }
                finally
                {
                    envHaz.Shutdown();
                }
            }
        }
        finally
        {
            ResetWave19Cvars();
        }
    }

    // =============================================================================================
    // Astra Pre-Launch Audit Finding #2: --eval-policy CLI Routing, Unknown Option Fail-Closed, & RunServer Guard
    // =============================================================================================

    [Fact]
    public void W19B2_EvalPolicyCli_ForcesBenchMode_SuppressesTrainingCvars_AndRejectsUnknownOptions()
    {
        ResetWave19Cvars();
        try
        {
            // 1. Exact Astra Finding #2 reproducer: --eval-policy with training supervision & safety verifier cvars
            //    MUST parse with BenchSteps > 0 and PolicyPath set, validate cleanly, NEVER enter RunServer,
            //    and suppress both TrainSupervisionActive and IsSafetyVerifierActive (0 SUP1 trailer bytes).
            Program.Options opts = Program.Options.Parse(new[]
            {
                "--eval-policy", "data/neural/policy.vxpw",
                "--cvar", "bot_neural_train_supervision=1",
                "--cvar", "bot_neural_safety_verifier=1",
            });
            Assert.True(opts.Validate(out string? err), $"expected valid --eval-policy args, got: {err}");
            Assert.Null(err);
            Assert.True(opts.BenchSteps > 0, $"expected --eval-policy to force BenchSteps > 0, got {opts.BenchSteps}");
            Assert.Equal("data/neural/policy.vxpw", opts.PolicyPath);
            Assert.True(opts.EvalPolicyFlagged);
            Assert.Null(opts.UnknownOption);

            // Mirror RunBenchmark's TrainingEnv configuration (BenchMode = opts.BenchSteps > 0) and verify
            // both cvars and runtime flags are stripped to 0 / false.
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                Stage = CourseGenerator.Stage.Flat,
                Seed = 1992,
                BenchMode = opts.BenchSteps > 0,
                TraceFan = false,
            });
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var done = new byte[1];
            var trunc = new byte[1];
            var act = new float[ActionEncoding.Size];
            var trailerBuf = new byte[16];
            try
            {
                Assert.False(env.TrainSupervisionActive, "--eval-policy BenchMode MUST suppress TrainSupervisionActive");
                Assert.False(env.IsSafetyVerifierActive, "--eval-policy BenchMode MUST suppress IsSafetyVerifierActive");
                env.Reset(obs);
                Assert.False(env.TrainSupervisionActive);
                Assert.False(env.IsSafetyVerifierActive);
                Assert.Equal(0f, Cvars.FloatOr("bot_neural_train_supervision", 0f));
                Assert.Equal(0f, Cvars.FloatOr("bot_neural_safety_verifier", 0f));
                Assert.False(NeuralSafetyVerifier.CvarEnabled);
                Assert.Equal(0, Program.GetStepResultSupervisionTrailerLength(env));
                env.Step(act, obs, rew, done, trunc);
                Assert.Equal(0, Program.WriteStepResultSupervisionTrailer(env, trailerBuf));
                Assert.Null(env.SafetyVerifier);
            }
            finally
            {
                env.Shutdown();
            }

            // Defense-in-depth: RunServer itself MUST refuse opts with PolicyPath / EvalPolicyFlagged (returns 2).
            Assert.Equal(2, Program.RunServer(opts));
            var rawPolicyOpts = new Program.Options { PolicyPath = "data/neural/policy.vxpw" };
            Assert.Equal(2, Program.RunServer(rawPolicyOpts));

            // 2. Explicit --bench N overrides the default 100000 steps; --bench 0 fails validation cleanly.
            Program.Options explicitBench = Program.Options.Parse(
                new[] { "--eval-policy", "data/neural/policy.vxpw", "--bench", "250" },
                applyExtraCvars: false);
            Assert.True(explicitBench.Validate(out string? errExplicit));
            Assert.Null(errExplicit);
            Assert.Equal(250, explicitBench.BenchSteps);
            Assert.Equal("data/neural/policy.vxpw", explicitBench.PolicyPath);

            Assert.False(Program.ValidateCliArgs(
                new[] { "--eval-policy", "data/neural/policy.vxpw", "--bench", "0" }, out string? errZeroBench));
            Assert.NotNull(errZeroBench);

            // 3. Missing or empty value for --eval-policy (and --policy without --bench) MUST fail validation cleanly.
            Assert.False(Program.ValidateCliArgs(new[] { "--eval-policy" }, out string? errMissing1));
            Assert.Contains("--eval-policy", errMissing1!, StringComparison.Ordinal);
            Assert.Equal(2, Program.Main(new[] { "--eval-policy" }));

            Assert.False(Program.ValidateCliArgs(new[] { "--eval-policy", "" }, out string? errMissing2));
            Assert.Contains("--eval-policy", errMissing2!, StringComparison.Ordinal);

            Assert.False(Program.ValidateCliArgs(
                new[] { "--eval-policy", "--cvar", "bot_neural_train_supervision=1" }, out string? errMissing3));
            Assert.Contains("--eval-policy", errMissing3!, StringComparison.Ordinal);

            Assert.False(Program.ValidateCliArgs(
                new[] { "--policy", "data/neural/policy.vxpw", "--cvar", "bot_neural_train_supervision=1" },
                out string? errPolicyNoBench));
            Assert.Contains("--bench", errPolicyNoBench!, StringComparison.Ordinal);

            // 4. Unknown options MUST fail closed in Options.Validate, ValidateCliArgs, and Program.Main!
            Program.Options bogus = Program.Options.Parse(new[] { "--bogus-flag" }, applyExtraCvars: false);
            Assert.Equal("--bogus-flag", bogus.UnknownOption);
            Assert.False(bogus.Validate(out string? bogusErr));
            Assert.Contains("unknown option: --bogus-flag", bogusErr!, StringComparison.Ordinal);

            Assert.False(Program.ValidateCliArgs(
                new[] { "--port", "0", "--bogus-flag" }, out string? bogusErr2));
            Assert.Contains("unknown option: --bogus-flag", bogusErr2!, StringComparison.Ordinal);
            Assert.Equal(2, Program.Main(new[] { "--bogus-flag" }));

            // 5. End-to-end Program.Main smoke with --eval-policy + training cvars enters RunBenchmark (rc == 0)
            //    and leaves both training cvars stripped to 0.
            string? repoRoot = FindRepoRoot();
            if (repoRoot is not null)
            {
                string policyPath = Path.Combine(repoRoot, "data", "neural", "policy.vxpw");
                TextWriter prevOut = Console.Out;
                TextWriter prevErr = Console.Error;
                using var swOut = new StringWriter();
                using var swErr = new StringWriter();
                Console.SetOut(swOut);
                Console.SetError(swErr);
                int rc;
                try
                {
                    rc = Program.Main(new[]
                    {
                        "--eval-policy", policyPath,
                        "--bench", "8",
                        "--stage", "1",
                        "--agents", "1",
                        "--no-tracefan",
                        "--cvar", "bot_neural_train_supervision=1",
                        "--cvar", "bot_neural_safety_verifier=1",
                    });
                }
                finally
                {
                    Console.SetOut(prevOut);
                    Console.SetError(prevErr);
                }

                Assert.Equal(0, rc);
                Assert.Contains("steps", swOut.ToString(), StringComparison.Ordinal);
                Assert.Equal(0f, Cvars.FloatOr("bot_neural_train_supervision", 0f));
                Assert.Equal(0f, Cvars.FloatOr("bot_neural_safety_verifier", 0f));
                Assert.False(NeuralSafetyVerifier.CvarEnabled);
            }
        }
        finally
        {
            ResetWave19Cvars();
        }
    }
}
