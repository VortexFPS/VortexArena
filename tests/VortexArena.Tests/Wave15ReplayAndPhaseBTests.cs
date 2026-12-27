using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.NeuralHost;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

/// <summary>
/// Wave 15 engineering gates covering Tracks F2, D1 (R4 Failure Replay + Paired Benchmark Fix),
/// and D2 (Phase B: F3 Shared Traversal Gaze, F4 Pro Strafejump, F5 Tick Telemetry, Speed Drills).
/// </summary>
[Collection("GlobalState")]
public sealed class Wave15ReplayAndPhaseBTests
{
    private const string EvalDataRoot = "/home/tasual/.tasual/scratch/01a2a404fbcc72fd926a/eval_data";

    private readonly ITestOutputHelper _out;

    public Wave15ReplayAndPhaseBTests(ITestOutputHelper output) => _out = output;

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

    private static string? ResolveRealMapDataRoot()
    {
        if (Directory.Exists(Path.Combine(EvalDataRoot, "maps")))
            return EvalDataRoot;
        string? root = FindRepoRoot();
        if (root is not null && Directory.Exists(Path.Combine(root, "data", "maps")))
            return Path.Combine(root, "data");
        return null;
    }

    private static void ResetWave15Cvars()
    {
        string[] names =
        {
            "bot_neural_failure_replay",
            "bot_neural_traversal_gaze",
            "bot_neural_pro_strafe",
            "bot_neural_speed_drills",
            "bot_neural_traversal_shadow",
            "bot_neural_water_resolve",
            "bot_neural_world_reuse",
        };
        foreach (string n in names)
        {
            TrainingEnv.ExtraCvars.Remove(n);
            if (Api.Services is not null)
                Cvars.Set(n, n == "bot_neural_world_reuse" ? "4" : "0");
        }
    }

    // =============================================================================================
    // Shared Contract: 5 new Wave 15 cvars default 0 & frozen 576/322/23/8 contract
    // =============================================================================================

    [Fact]
    public void Wave15_SharedContract_AllFiveNewCvarsDefaultZero_AndLayoutFrozen()
    {
        var store = new CvarService();
        Cvars.RegisterDefaultsInto(store);

        string[] wave15Cvars =
        {
            "bot_neural_failure_replay",
            "bot_neural_traversal_gaze",
            "bot_neural_pro_strafe",
            "bot_neural_speed_drills",
            "bot_neural_traversal_shadow",
        };
        foreach (string name in wave15Cvars)
        {
            Assert.True(store.Has(name), $"cvar '{name}' must be registered");
            Assert.Equal("0", store.GetString(name));
            Assert.Equal(0f, store.GetFloat(name));
        }

        // Frozen contract check
        Assert.Equal(576, NeuralObservation.Size);
        Assert.Equal(322, NeuralObservation.LegacySize);
        Assert.Equal(0xc3ef4af651a12912UL, NeuralLayoutDescriptor.CurrentFingerprint);
        Assert.Equal(0x0a87e28dc85c9e5eUL, NeuralLayoutDescriptor.LegacyFingerprint);
        Assert.Equal(23, ActionSpace.Size);
        Assert.Equal(8, ActionEncoding.Size);
    }

    // =============================================================================================
    // F2 — Wave 14 Water-Cache Refinement: unsampled brush collision, concrete TraceService,
    //      unbound fail-closed, and static geometry mutation ownership invalidation
    // =============================================================================================

    private sealed class StubTraceService : ITraceService
    {
        public TraceResult Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end, MoveFilter filter, Entity? ignore)
            => new() { Fraction = 1f, EndPos = end };
        public TraceResult TraceMove(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end, MoveFilter filter, Entity? ignore,
            int hitContentsMask, int extraSolidMask = 0)
            => new() { Fraction = 1f, EndPos = end };
        public int PointContents(Vector3 point) => SuperContents.Water;
        public int PointLiquidContents(Vector3 point) => SuperContents.Water;
        public bool HasLiquidBrushes => true;
        public bool CheckPvs(Vector3 a, Vector3 b) => true;
    }

    private sealed class StubEngineServicesProxy : IEngineServices
    {
        private readonly IEngineServices _inner;
        public ITraceService Trace { get; }
        public StubEngineServicesProxy(IEngineServices inner, ITraceService trace) { _inner = inner; Trace = trace; }
        public IEntityService Entities => _inner.Entities;
        public ICvarService Cvars => _inner.Cvars;
        public ISoundService Sound => _inner.Sound;
        public IModelService Models => _inner.Models;
        public IGameClock Clock => _inner.Clock;
        public ISurfaceService Surfaces => _inner.Surfaces;
    }

    [Fact]
    public void Wave15_F2_WaterCache_UnsampledBrushMismatch_UnboundFailClosed_StaticMutation_ConcreteTrace()
    {
        // Build two worlds with EQUAL bounds and EQUAL brush count (40 brushes) where ONLY unsampled
        // brush index 1 differs (Brush.GetGeometryHash samples i = 0, 37 -> skips index 1!).
        static CollisionWorld BuildWorldWithUnsampledBrush1(int brush1Contents)
        {
            var col = new CollisionWorld();
            // Index 0 (sampled): outer pool floor slab spanning [-256..576, -256..256]
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -168f), new Vector3(160f, 256f, -104f), SuperContents.Solid));
            // Index 1 (UNSAMPLED by i += 37!): differs between World A (Solid hidden low slab) and World B (deep Water pool!)
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -104f), new Vector3(352f, 256f, 20f), brush1Contents));
            // Indices 2..6: stepped exit staircase from -104 up to +32
            col.AddBrush(Brush.FromBox(new Vector3(160f, -256f, -168f), new Vector3(224f, 256f, -72f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(224f, -256f, -168f), new Vector3(288f, 256f, -40f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(288f, -256f, -168f), new Vector3(352f, 256f, -8f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(352f, -256f, -168f), new Vector3(416f, 256f, 24f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(416f, -256f, -168f), new Vector3(576f, 256f, 32f), SuperContents.Solid));
            // Indices 7..39: identical buried filler brushes inside overall bounds so count == 40 and index 37 matches.
            for (int k = 7; k < 40; k++)
            {
                float x = -200f + (k - 7) * 8f;
                col.AddBrush(Brush.FromBox(new Vector3(x, -200f, -168f), new Vector3(x + 4f, -196f, -140f), SuperContents.Solid));
            }
            col.BuildGrid();
            return col;
        }

        // World A has brush 1 as Trigger (non-solid, non-water, identical AABB -> identical world bounds & brush count & sampled hash!).
        CollisionWorld worldA = BuildWorldWithUnsampledBrush1(0);
        // World B has brush 1 as Water (deep pool).
        CollisionWorld worldB = BuildWorldWithUnsampledBrush1(SuperContents.Water);

        Assert.Equal(worldA.Brushes.Count, worldB.Brushes.Count);
        Assert.Equal(worldA.WorldMins, worldB.WorldMins);
        Assert.Equal(worldA.WorldMaxs, worldB.WorldMaxs);
        // Proof that the 37th-brush geometry hash collides identically between World A and World B!
        Assert.Equal(worldA.GetGeometryHash(), worldB.GetGeometryHash());
        Assert.NotEqual(worldA.IdentityId, worldB.IdentityId);

        static bool MatchesWorld(NavField f, CollisionWorld w)
            => (bool)typeof(NavField).GetMethod("MatchesCollisionWorld", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(f, new object[] { w })!;

        NavField fieldB = NavFieldBaker.Bake(worldB, "f2_unsampled_b", worldB.GetGeometryHash());
        Assert.True(MatchesWorld(fieldB, worldB));
        Assert.False(MatchesWorld(fieldB, worldA)); // F2: strictly identity-authoritative, never falls back to hash!

        // Cloned ShareForThread preserves identity token.
        CollisionWorld sharedB = worldB.ShareForThread();
        Assert.True(MatchesWorld(fieldB, sharedB));

        // Unbound deserialized NavField (OwnerCollisionWorldId == 0) MUST fail closed!
        byte[] serialized;
        using (var ms = new MemoryStream())
        {
            NavFieldIo.Write(ms, fieldB);
            serialized = ms.ToArray();
        }
        NavField? unbound;
        using (var ms = new MemoryStream(serialized))
            unbound = NavFieldIo.Read(ms);
        Assert.NotNull(unbound);
        Assert.False(MatchesWorld(unbound!, worldB));
        Assert.False(MatchesWorld(unbound!, worldA));

        Vector3 dryGoal = new(480f, 0f, 56f);
        NavDistanceField routeB = NavDistanceField.Build(fieldB, dryGoal);
        Vector3 poolFloorPos = new(0f, 0f, -80f);
        Vector3 swimPos = new(0f, 0f, 10f);
        float expectedFloorDist = routeB.DistanceAt(poolFloorPos);
        Assert.True(expectedFloorDist < NavDistanceField.Unreachable);

        // Boot World A (same hash, different identity, dry brush 1) -> MUST reject water resolution and NOT poison cache.
        var gwA = new GameWorld(worldA, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch") { Origin = new Vector3(480f, 0f, 64f) },
        });
        gwA.Boot("dm");
        Cvars.Set("bot_neural_water_resolve", "1");
        try
        {
            Assert.Equal(NavDistanceField.Unreachable, routeB.DistanceAt(swimPos));

            // Non-concrete TraceService proxy MUST also be rejected even when reporting Water!
            IEngineServices realSvc = Api.Services!;
            Api.Services = new StubEngineServicesProxy(realSvc, new StubTraceService());
            try
            {
                Assert.Equal(NavDistanceField.Unreachable, routeB.DistanceAt(swimPos));
            }
            finally
            {
                Api.Services = realSvc;
            }

            // Retire World A and boot World B (the true owner) -> resolves cleanly!
            gwA.Shutdown();
            var gwB = new GameWorld(worldB, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch") { Origin = new Vector3(480f, 0f, 64f) },
            });
            gwB.Boot("dm");
            Cvars.Set("bot_neural_water_resolve", "1");

            Assert.Equal(expectedFloorDist, routeB.DistanceAt(swimPos));
            Assert.True(routeB.IsReachable(swimPos));

            // Static geometry mutation (AddBrush) MUST invalidate CollisionWorld ownership!
            long prevId = worldB.IdentityId;
            worldB.AddBrush(Brush.FromBox(new Vector3(0f, 0f, -168f), new Vector3(8f, 8f, -160f), SuperContents.Solid));
            Assert.NotEqual(prevId, worldB.IdentityId);
            Assert.False(MatchesWorld(fieldB, worldB));
            // Water cache now refuses the mutated world immediately!
            Assert.Equal(NavDistanceField.Unreachable, routeB.DistanceAt(swimPos));

            gwB.Shutdown();
        }
        finally
        {
            ResetWave15Cvars();
        }
    }

    // =============================================================================================
    // T1 — Every feature disabled (and shadow-only mode) reproduces legacy observations, actions,
    //      recurrent states, movement commands, rewards and trajectories bit-identically
    // =============================================================================================

    [Fact]
    public void Wave15_T1_DisabledFeaturesAndShadowOnly_ReproduceLegacyTrajectoriesBitIdentically()
    {
        ResetWave15Cvars();
        PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size, trunkWidth: 64, trunkLayers: 1, gruHidden: 32, seed: 1501);

        static (float[] ObsTrace, float[] RewTrace, float[] HiddenTrace, Vector3[] OriginTrace, Vector3[] ViewTrace, Vector3[] MoveTrace)
            RunDeterministicRollout(PolicyNetwork policy, bool shadowOn)
        {
            ResetWave15Cvars();
            if (shadowOn)
                TrainingEnv.ExtraCvars["bot_neural_traversal_shadow"] = "1";

            SpawnSystem.Reseed(0x5EED);
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 40,
                Stage = CourseGenerator.Stage.TrickJumps,
                Seed = 15101,
                BenchMode = true,
                TraceFan = false,
            });
            env.SetEvalPolicy(policy);

            const int steps = 20;
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var dummyAct = new float[ActionEncoding.Size];

            var obsTrace = new float[(steps + 1) * TrainingEnv.ObservationSize];
            var rewTrace = new float[steps];
            var hiddenTrace = new float[steps * policy.GruHiddenSize];
            var originTrace = new Vector3[steps];
            var viewTrace = new Vector3[steps];
            var moveTrace = new Vector3[steps];

            env.Reset(obs);
            obs.CopyTo(obsTrace, 0);

            for (int s = 0; s < steps; s++)
            {
                env.Step(dummyAct, obs, rew, dones, trunc);
                obs.CopyTo(obsTrace, (s + 1) * TrainingEnv.ObservationSize);
                rewTrace[s] = rew[0];
                env.AgentHiddenState(0).CopyTo(hiddenTrace.AsSpan(s * policy.GruHiddenSize, policy.GruHiddenSize));
                originTrace[s] = env.AgentOrigin(0);
                viewTrace[s] = env.AgentPlayer(0).ViewAngles;
                moveTrace[s] = env.AgentBrain(0).LastInput.MoveValues;
            }
            env.Shutdown();
            ResetWave15Cvars();
            return (obsTrace, rewTrace, hiddenTrace, originTrace, viewTrace, moveTrace);
        }

        var baseline1 = RunDeterministicRollout(net, shadowOn: false);
        var baseline2 = RunDeterministicRollout(net, shadowOn: false);
        var shadowRun = RunDeterministicRollout(net, shadowOn: true);

        for (int i = 0; i < baseline1.ObsTrace.Length; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(baseline1.ObsTrace[i]), BitConverter.SingleToInt32Bits(baseline2.ObsTrace[i]));
            Assert.Equal(BitConverter.SingleToInt32Bits(baseline1.ObsTrace[i]), BitConverter.SingleToInt32Bits(shadowRun.ObsTrace[i]));
        }
        for (int i = 0; i < baseline1.RewTrace.Length; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(baseline1.RewTrace[i]), BitConverter.SingleToInt32Bits(shadowRun.RewTrace[i]));
            Assert.Equal(baseline1.OriginTrace[i], shadowRun.OriginTrace[i]);
            Assert.Equal(baseline1.ViewTrace[i], shadowRun.ViewTrace[i]);
            Assert.Equal(baseline1.MoveTrace[i], shadowRun.MoveTrace[i]);
        }
        for (int i = 0; i < baseline1.HiddenTrace.Length; i++)
            Assert.Equal(BitConverter.SingleToInt32Bits(baseline1.HiddenTrace[i]), BitConverter.SingleToInt32Bits(shadowRun.HiddenTrace[i]));
    }

    // =============================================================================================
    // T2 — Deterministic replay reconstruction across distinct env instances (S6, S9, S10, S11, S12)
    //      + strict JSON schema, canonical IEEE-754 hashing, & mismatch rejection
    // =============================================================================================

    [Fact]
    public void Wave15_T2_DeterministicReplayReconstruction_AndStrictJsonAndMismatchRejection()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        ResetWave15Cvars();
        try
        {
            CourseGenerator.Stage[] stages =
            {
                CourseGenerator.Stage.RealMaps,
                CourseGenerator.Stage.CombatTraversal,
                CourseGenerator.Stage.RealCtf,
                CourseGenerator.Stage.WaypointCircuits,
                CourseGenerator.Stage.ArrivalHold,
            };

            var obsA = new float[TrainingEnv.ObservationSize];
            var obsB = new float[TrainingEnv.ObservationSize];
            var rewA = new float[1];
            var rewB = new float[1];
            var doneA = new byte[1];
            var doneB = new byte[1];
            var truncA = new byte[1];
            var truncB = new byte[1];

            // Fixed deterministic action sequence (forward + occasional jump + yaw delta).
            float[][] fixedActions = new float[12][];
            for (int s = 0; s < fixedActions.Length; s++)
                fixedActions[s] = new float[] { 1f, s % 4 == 0 ? 1f : 0f, 0f, 0f, 0f, 0f, 0.25f * MathF.Sin(s), 0.1f * MathF.Cos(s) };

            foreach (CourseGenerator.Stage stage in stages)
            {
                TrainingEnv.ExtraCvars["bot_neural_failure_replay"] = "1";
                var hostA = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    TicksPerStep = 4,
                    MaxSteps = 60,
                    Stage = stage,
                    Seed = 15200 + (int)stage,
                    DataRoot = dataRoot,
                    MapList = stage == CourseGenerator.Stage.RealCtf ? "runningmanctf" : "stormkeep",
                    TraceFan = false,
                });

                hostA.Reset(obsA);
                ReplayScenario? captured = hostA.LastCapturedScenario;
                Assert.NotNull(captured);
                Assert.Equal(ReplayScenario.CurrentVersion, captured!.Version);
                Assert.Equal(16, captured.GeometryHash.Length);
                Assert.Equal(64, captured.BspSha256.Length);
                Assert.Equal(64, captured.ConfigSha256.Length);
                Assert.Equal(64, captured.OpeningObsSha256.Length);

                // Round-trip through strict JSON + verify canonical key excludes OpeningObsSha256.
                string json = FailureReplayJson.SerializeScenario(captured);
                Assert.True(FailureReplayJson.TryDeserializeScenario(json, out ReplayScenario? roundTripped, out string? jsonErr), jsonErr);
                Assert.NotNull(roundTripped);
                string key1 = FailureReplayJson.ComputeScenarioKey(captured);
                string key2 = FailureReplayJson.ComputeScenarioKey(roundTripped! with { OpeningObsSha256 = new string('0', 64) });
                Assert.Equal(key1, key2);

                // Unknown JSON property must be rejected strictly!
                string badJson = json.TrimEnd('}') + ",\"unexpectedExtraField\":123}";
                Assert.False(FailureReplayJson.TryDeserializeScenario(badJson, out _, out _));

                // Step hostA with fixed actions and record trajectory.
                var trajOriginA = new Vector3[fixedActions.Length];
                var trajVelA = new Vector3[fixedActions.Length];
                var trajRewA = new float[fixedActions.Length];
                for (int s = 0; s < fixedActions.Length; s++)
                {
                    hostA.Step(fixedActions[s], obsA, rewA, doneA, truncA);
                    trajOriginA[s] = hostA.AgentOrigin(0);
                    trajVelA[s] = hostA.AgentPlayer(0).Velocity;
                    trajRewA[s] = rewA[0];
                }
                hostA.Shutdown();

                // Reconstruct in a SECOND fresh TrainingEnv ("host B") from the deserialized JSON snapshot!
                var hostB = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    TicksPerStep = 4,
                    MaxSteps = 60,
                    Stage = stage,
                    Seed = 99999, // deliberately DIFFERENT host seed to prove reconstruction is seed-independent!
                    DataRoot = dataRoot,
                    MapList = stage == CourseGenerator.Stage.RealCtf ? "runningmanctf" : "stormkeep",
                    TraceFan = false,
                });

                Assert.True(hostB.ResetToScenario(roundTripped!, obsB, allowEvalManifest: false, out string? recErr),
                    $"stage {stage} reconstruction failed: {recErr}");
                Assert.Equal(captured.OpeningObsSha256, hostB.LastOpeningObsSha256);

                for (int s = 0; s < fixedActions.Length; s++)
                {
                    hostB.Step(fixedActions[s], obsB, rewB, doneB, truncB);
                    Assert.Equal(trajOriginA[s], hostB.AgentOrigin(0));
                    Assert.Equal(trajVelA[s], hostB.AgentPlayer(0).Velocity);
                    Assert.Equal(BitConverter.SingleToInt32Bits(trajRewA[s]), BitConverter.SingleToInt32Bits(rewB[0]));
                }

                // Tampering OpeningObsSha256 MUST fail verification before returning to learner!
                ReplayScenario tampered = roundTripped! with { OpeningObsSha256 = new string('a', 64) };
                Assert.False(hostB.ResetToScenario(tampered, obsB, allowEvalManifest: false, out string? mismatchReason));
                Assert.Contains("openingObsSha256", mismatchReason ?? "", StringComparison.OrdinalIgnoreCase);

                hostB.Shutdown();
            }
        }
        finally
        {
            ResetWave15Cvars();
        }
    }

    // =============================================================================================
    // T3 — Reject all 8 held-out names, case variants, renamed BSP aliases, _hudsetup, erbium,
    //      invalid names, and --bench combined with replay flags/cvars
    // =============================================================================================

    [Fact]
    public void Wave15_T3_HeldOutIsolation_CaseVariants_RenamedBspAlias_AndBenchCliRejection()
    {
        ResetWave15Cvars();

        // 1. All 8 held-out maps + case variants + excluded + _hudsetup + traversal/invalid names
        string[] forbidden =
        {
            "catharsis", "CATHARSIS", "CaThArSiS",
            "fuse", "FUSE",
            "afterslime", "AfterSlime",
            "revving", "REVVING",
            "dreamscape_r1", "DREAMSCAPE_R1",
            "monstrosity_a6", "Monstrosity_A6",
            "Lumia2", "lumia2", "LUMIA2",
            "cupolaarena1", "CupolaArena1",
            "erbium", "ERBIUM",
            "_hudsetup", "_HUDSETUP",
            "", " ", ".", "..", "../stormkeep", "maps/stormkeep", "stormkeep\\foo", "a:b",
        };
        foreach (string bad in forbidden)
        {
            Assert.True(FailureReplayGuard.IsForbiddenMapName(bad), $"expected '{bad}' to be forbidden");
            Assert.False(FailureReplayGuard.ValidateMapAdmission(
                bad, null, CourseGenerator.Stage.RealMaps, source: null,
                isTrainingCurriculumActive: true, hasEvalPolicy: false, benchMode: false,
                allowHeldOutForEvalOnly: false, agents: 1, out _));
        }

        // 2. Context rejection (benchMode, evalPolicy, allowHeldOutForEvalOnly, agents > 1, non-replay stage)
        Assert.False(FailureReplayGuard.ValidateMapAdmission("stormkeep", null, CourseGenerator.Stage.RealMaps, null, true, false, true, false, 1, out _));
        Assert.False(FailureReplayGuard.ValidateMapAdmission("stormkeep", null, CourseGenerator.Stage.RealMaps, null, true, true, false, false, 1, out _));
        Assert.False(FailureReplayGuard.ValidateMapAdmission("stormkeep", null, CourseGenerator.Stage.RealMaps, null, true, false, false, true, 1, out _));
        Assert.False(FailureReplayGuard.ValidateMapAdmission("stormkeep", null, CourseGenerator.Stage.RealMaps, null, true, false, false, false, 2, out _));
        Assert.False(FailureReplayGuard.ValidateMapAdmission("stormkeep", null, CourseGenerator.Stage.WeaponGaps, null, true, false, false, false, 1, out _));

        // 3. Renamed BSP alias detection (synthetic pk3 containing catharsis.bsp AND renamed alias with identical bytes!)
        string tmpData = Path.Combine(Path.GetTempPath(), "va_w15_t3_" + Guid.NewGuid().ToString("N"));
        string mapsDir = Path.Combine(tmpData, "maps");
        Directory.CreateDirectory(mapsDir);
        try
        {
            byte[] heldOutBytes = Encoding.ASCII.GetBytes("IBSP_SYNTHETIC_HELD_OUT_CATHARSIS_PAYLOAD_1234567890");
            byte[] trainBytes = Encoding.ASCII.GetBytes("IBSP_SYNTHETIC_TRAIN_STORMKEEP_PAYLOAD_0987654321");
            static void WritePk3(string path, string entry, byte[] payload)
            {
                using FileStream fs = File.Create(path);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
                ZipArchiveEntry e = zip.CreateEntry(entry);
                using Stream es = e.Open();
                es.Write(payload, 0, payload.Length);
            }
            WritePk3(Path.Combine(mapsDir, "catharsis.pk3"), "maps/catharsis.bsp", heldOutBytes);
            WritePk3(Path.Combine(mapsDir, "renamed_alias.pk3"), "maps/sneaky_arena.bsp", heldOutBytes);
            WritePk3(Path.Combine(mapsDir, "stormkeep.pk3"), "maps/stormkeep.bsp", trainBytes);

            var src = new MapCourseSource(tmpData, mapList: "", allowHeldOutForEvalOnly: false);
            Assert.Contains("stormkeep", src.Pool, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("catharsis", src.Pool, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("sneaky_arena", src.Pool, StringComparer.OrdinalIgnoreCase);

            string heldSha = Convert.ToHexString(SHA256.HashData(heldOutBytes)).ToLowerInvariant();
            Assert.True(src.IsHeldOutBspDigest(heldSha));
            Assert.Throws<InvalidOperationException>(() => src.Prepare("sneaky_arena"));
            Assert.False(FailureReplayGuard.ValidateMapAdmission(
                "sneaky_arena", heldSha, CourseGenerator.Stage.RealMaps, src,
                isTrainingCurriculumActive: true, hasEvalPolicy: false, benchMode: false,
                allowHeldOutForEvalOnly: false, agents: 1, out string? aliasReason));
            Assert.Contains("alias", aliasReason ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tmpData)) Directory.Delete(tmpData, recursive: true);
        }

        // 4. Program CLI guard: --bench combined with replay flags or cvar MUST be rejected (including --policy-external)
        Assert.False(Program.ValidateCliArgs(new[] { "--bench", "100", "--failure-replay-dir", "/tmp/r" }, out _));
        Assert.False(Program.ValidateCliArgs(new[] { "--bench", "100", "--failure-replay-host", "0" }, out _));
        Assert.False(Program.ValidateCliArgs(new[] { "--bench", "100", "--cvar", "bot_neural_failure_replay=1" }, out _));
        Assert.False(Program.ValidateCliArgs(new[] { "--bench", "100", "--policy", "p.vxpw", "--policy-external", "--cvar", "bot_neural_failure_replay=1" }, out _));
        Assert.False(Program.ValidateCliArgs(new[] { "--port", "0", "--agents", "4", "--stage", "6", "--failure-replay-dir", "/tmp/r" }, out _));
        Assert.True(Program.ValidateCliArgs(new[] { "--port", "0", "--agents", "1", "--stage", "6", "--failure-replay-dir", "/tmp/r", "--failure-replay-host", "3" }, out _));
    }

    // =============================================================================================
    // T4 — Duplicate JSONL ingestion, interrupted writes, corrupt tickets, host restart, & R4.3 math
    // =============================================================================================

    [Fact]
    public void Wave15_T4_MailboxAtomicResilience_DuplicateAndPartialJsonl_AndDeckPriorityMath()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "va_w15_t4_" + Guid.NewGuid().ToString("N"));
        try
        {
            var mbGen1 = new FailureReplayMailbox(tmpDir, hostId: 2, runId: "w15-test", generation: 1);

            // Inject a corrupt/truncated ticket ahead of a valid ticket: must skip corrupt and consume valid!
            File.WriteAllText(Path.Combine(mbGen1.InboxDir, "ticket-00000001.json"), "{ \"ticketId\": \"broken\", ");
            var validTicket = new ReplayTicket(
                TicketId: "t-002", Source: (byte)ReplaySource.FreshHard,
                RequestedSubtype: (byte)ReplayHardSubtype.S6LongRoute,
                Stage: 6, ScenarioKey: null, Scenario: null, ScenarioSeed: 42, BotSeed: 7, SpawnSeed: 9);
            FailureReplayMailbox.PublishTicketAtomic(mbGen1.InboxDir, 2, validTicket);

            Assert.True(mbGen1.TryConsumeNextTicket(out ReplayTicket? consumed, out _));
            Assert.NotNull(consumed);
            Assert.Equal("t-002", consumed!.TicketId);
            Assert.Equal(1, mbGen1.CorruptedTicketsSkipped);
            // Missing ticket never blocks — returns false immediately and increments counter.
            Assert.False(mbGen1.TryConsumeNextTicket(out _, out _));
            Assert.Equal(1, mbGen1.MissingTicketCount);

            // Publish batch 1, simulate duplicate batch copy + interrupted trailing line + host restart (gen 2).
            var ev1 = new ReplayOutcomeEvent("w15-test", 2, 1, 1, "t-002", new string('1', 64), new string('2', 64),
                6, "stormkeep", (byte)ReplaySource.FreshHard, 1, 1, 4, 0, 900, 0f, 0.55f, 0.62f, 1800f, 0, 0, 2, null);
            var ev2 = new ReplayOutcomeEvent("w15-test", 2, 1, 2, "t-003", new string('3', 64), new string('4', 64),
                6, "stormkeep", (byte)ReplaySource.FreshOrdinary, 0, 0, 1, 0, 210, 13.1f, 1f, 1f, 1400f, 0, 0, 0, null);
            string? batchPath = mbGen1.PublishOutboxBatch(new[] { ev1, ev2 });
            Assert.NotNull(batchPath);

            // Duplicate file + truncated partial JSON line appended (simulating interrupted crash write).
            File.Copy(batchPath!, Path.Combine(mbGen1.OutboxDir, "batch-duplicate.jsonl"));
            File.AppendAllText(batchPath!, "{\"runId\":\"w15-test\",\"hostId\":2,\"partial_truncated");

            // Host restart with generation=2 emits sequence=1 (same seq as gen1, distinct generation -> NOT a duplicate!).
            var mbGen2 = new FailureReplayMailbox(tmpDir, hostId: 2, runId: "w15-test", generation: 2);
            var ev3 = new ReplayOutcomeEvent("w15-test", 2, 2, 1, "t-004", new string('5', 64), new string('6', 64),
                6, "solarium", (byte)ReplaySource.PrioritizedFailure, 0, 0, 2, (byte)ReplayDeathCause.FallVoid, 120, 0f, 0.30f, 0.35f, 1200f, 0, 0, 1, null);
            mbGen2.PublishOutboxBatch(new[] { ev3 });

            var seen = new HashSet<(string, int, int, long)>();
            var accepted = new List<ReplayOutcomeEvent>();
            int added = FailureReplayMailbox.IngestOutboxDirectory(mbGen1.OutboxDir, seen, accepted, out int dupes, out int malformed);

            Assert.Equal(3, added);
            Assert.Equal(3, accepted.Count);
            Assert.Equal(2, dupes);
            Assert.Equal(1, malformed);

            // Re-ingesting the exact same directory again yields 0 new events (idempotent!).
            int addedAgain = FailureReplayMailbox.IngestOutboxDirectory(mbGen1.OutboxDir, seen, accepted, out int dupes2, out _);
            Assert.Equal(0, addedAgain);
            Assert.Equal(3, accepted.Count);
            Assert.Equal(5, dupes2);

            // R4.3 20-slot deck exact shares (7 ordinary, 5 hard, 6 failure, 2 sentinel).
            var deck = new FailureReplayDeck();
            var rng = new Random(1540);
            int[] counts = new int[4];
            for (int i = 0; i < 20; i++)
                counts[(int)deck.NextSlot(rng, hasFailures: true, hasSentinels: true)]++;
            Assert.Equal(7, counts[(int)ReplaySource.FreshOrdinary]);
            Assert.Equal(5, counts[(int)ReplaySource.FreshHard]);
            Assert.Equal(6, counts[(int)ReplaySource.PrioritizedFailure]);
            Assert.Equal(2, counts[(int)ReplaySource.SolvedSentinel]);

            // Priority bounds and EMA formula.
            float pHigh = FailureReplayPriority.ComputePriority(0, 0f, 1f, 0f, 0.8f, 0.8f, 1000, 0);
            float pLow = FailureReplayPriority.ComputePriority(10, 1f, 0f, 0f, 1f, 0.8f, 10, 10);
            Assert.InRange(pHigh, 0.05f, 1f);
            Assert.Equal(0.05f, pLow, 4);
            Assert.True(pHigh > pLow);
            Assert.Equal(1f, FailureReplayPriority.UpdateEma(0f, 1f, isFirst: true));
            Assert.Equal(0.8f, FailureReplayPriority.UpdateEma(1f, 0f, isFirst: false), 4);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    // =============================================================================================
    // T6 — Adversarial constant max yaw & pitch requests never cause vertical lock or 2s 360° spin
    // =============================================================================================

    [Fact]
    public void Wave15_T6_AdversarialConstantYawPitch_NeverVerticalLocksOrSpins360In2s()
    {
        ResetWave15Cvars();
        TrainingEnv.ExtraCvars["bot_neural_traversal_gaze"] = "1";
        try
        {
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 200,
                Stage = CourseGenerator.Stage.Flat,
                Seed = 1560,
                BenchMode = true,
                TraceFan = false,
                WeaponChance = 0f,
                PermitFlipChance = 0f,
                AimConstraintChance = 0f,
            });
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];

            env.Reset(obs);
            // Constant adversarial +1.0 yaw (+22 deg/think) and -1.0 pitch (-12 deg/think -> ceiling lock in legacy!).
            float[] advAction = { 1f, 0f, 0f, 0f, 0f, 0f, 1f, -1f };

            float maxAbsPitch = 0f;
            for (int s = 0; s < 160; s++) // 160 steps * 4 ticks / 64 Hz = 10.0 seconds!
            {
                env.Step(advAction, obs, rew, dones, trunc);
                float pitch = MathF.Abs(QMath.NormalizeSignedAngle(env.AgentPlayer(0).ViewAngles.X));
                if (pitch > maxAbsPitch) maxAbsPitch = pitch;
                if (env.AllDone()) break;
            }

            TrainingEnv.TelemetrySnapshot tel = env.GetTelemetry();
            _out.WriteLine($"T6 adversarial: maxAbsPitch={maxAbsPitch:F2}, pct_pitch_extreme={tel.PctPitchExtreme:F2}, " +
                           $"spin360={tel.Spin360PerMin:F2}, yaw_rate_p95={tel.YawRateP95:F1}, yaw_accel_p99={tel.YawAccelP99:F1}");

            Assert.True(maxAbsPitch <= 26f, $"expected bounded pitch <= 26 deg, got {maxAbsPitch:F2}");
            Assert.Equal(0.0, tel.PctPitchExtreme);
            Assert.Equal(0.0, tel.Spin360PerMin);
            Assert.True(tel.YawRateP95 <= TraversalController.MaxYawRate + 1f, $"yaw rate p95 {tel.YawRateP95:F1} exceeded 175 deg/s");
            Assert.True(tel.YawAccelP99 <= TraversalController.MaxYawAccel + 25f, $"yaw accel p99 {tel.YawAccelP99:F1} exceeded 2400 deg/s^2");
            env.Shutdown();
        }
        finally
        {
            ResetWave15Cvars();
        }
    }

    // =============================================================================================
    // T7 — Shortest-arc yaw across 359°/1° AND bounded smooth motion on ALL 4 simulation ticks
    // =============================================================================================

    [Fact]
    public void Wave15_T7_ShortestArcWrap359To1_AndAllFourTicksAdvanceSmoothly()
    {
        // Part 1: Shortest-arc wrap 359° -> 1° (+2°) and 1° -> 359° (-2°)
        Assert.Equal(2f, TraversalController.WrapAngle180(1f - 359f), 4);
        Assert.Equal(-2f, TraversalController.WrapAngle180(359f - 1f), 4);

        float rate = 0f;
        float dt = 1f / 64f;
        float yaw = 359f;
        for (int t = 0; t < 16; t++)
        {
            float err = TraversalController.WrapAngle180(1f - yaw);
            float step = TraversalController.AdvanceAxis(err, ref rate, dt,
                TraversalController.MaxYawRate, TraversalController.MaxYawAccel, TraversalController.YawGain);
            Assert.True(step >= -1e-4f, $"expected positive shortest-arc step from 359->1, got {step} at tick {t}");
            Assert.True(MathF.Abs(step) <= TraversalController.MaxYawRate * dt + 1e-4f);
            yaw = TraversalController.WrapAngle360(yaw + step);
        }
        Assert.True(MathF.Abs(TraversalController.WrapAngle180(1f - yaw)) < 0.5f, $"expected convergence near 1°, got {yaw:F2}°");

        // Part 2: All 4 ticks of a 4-tick BotBrain step advance smoothly (no 4-tick staircase freeze!)
        ResetWave15Cvars();
        TrainingEnv.ExtraCvars["bot_neural_traversal_gaze"] = "1";
        try
        {
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 20,
                Stage = CourseGenerator.Stage.Flat,
                Seed = 1570,
                BenchMode = true,
                TraceFan = false,
                WeaponChance = 0f,
                PermitFlipChance = 0f,
                AimConstraintChance = 0f,
            });
            var obs = new float[TrainingEnv.ObservationSize];
            env.Reset(obs);

            Player p = env.AgentPlayer(0);
            BotBrain brain = env.AgentBrain(0);
            // Point bot 90 deg away from target so traversal controller must turn smoothly across all 4 ticks.
            float initYaw = TraversalController.WrapAngle360(p.ViewAngles.Y + 90f);
            p.Angles = new Vector3(-40f, initYaw, 0f);
            p.ViewAngles = p.Angles;
            brain.Aim.ViewAngles = p.Angles;

            env.AgentBrain(0).Locomotor!.PendingExternalAction = new NeuralAction
            {
                MoveForward = 1f,
                MoveRight = 0f,
                WeaponSelect = -1,
            };

            float tickSec = env.TickSeconds;
            var tickYaws = new float[4];
            var tickPitches = new float[4];
            for (int t = 0; t < 4; t++)
            {
                env.World!.Frame(tickSec);
                tickYaws[t] = p.ViewAngles.Y;
                tickPitches[t] = QMath.NormalizeSignedAngle(p.ViewAngles.X);
                Assert.Equal(p.ViewAngles, brain.Aim.ViewAngles);
                Assert.Equal(p.ViewAngles, brain.LastInput.ViewAngles);
            }

            // Every single one of ticks 0, 1, 2, 3 must advance strictly and stay bounded!
            float prevY = initYaw;
            float prevP = -40f;
            for (int t = 0; t < 4; t++)
            {
                float dy = MathF.Abs(TraversalController.WrapAngle180(tickYaws[t] - prevY));
                float dp = MathF.Abs(tickPitches[t] - prevP);
                Assert.True(dy > 0.05f, $"tick {t} froze yaw (staircase defect!): dy={dy:F4}");
                Assert.True(dp > 0.05f, $"tick {t} froze pitch (staircase defect!): dp={dp:F4}");
                Assert.True(dy <= TraversalController.MaxYawRate * tickSec + 0.05f, $"tick {t} exceeded yaw rate cap: dy={dy:F3}");
                Assert.True(dp <= TraversalController.MaxPitchRate * tickSec + 0.05f, $"tick {t} exceeded pitch rate cap: dp={dp:F3}");
                prevY = tickYaws[t];
                prevP = tickPitches[t];
            }
            env.Shutdown();
        }
        finally
        {
            ResetWave15Cvars();
        }
    }

    // =============================================================================================
    // T8 — Ownership handoffs: expert combat, rocket/blaster weapon window, settle, recenter,
    //      external recoil/teleport/pad perturbation, and <= 0.75 s recovery from ±90° to ±25°
    // =============================================================================================

    [Fact]
    public void Wave15_T8_OwnershipPrecedence_Handoffs_Perturbations_AndBoundedRecovery()
    {
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-1024f, -1024f, -64f), new Vector3(1024f, 1024f, 0f), SuperContents.Solid));
        col.BuildGrid();
        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch") { Origin = new Vector3(0f, 0f, 24f) },
        });
        gw.Boot("dm");
        NavField field = NavFieldBaker.Bake(col, "w15_t8_room", NavFieldIo.GeometryHash(col));

        try
        {
            Cvars.Set("bot_neural_traversal_gaze", "1");
            Cvars.Set("bot_neural_pro_strafe", "1");

            var bot = new Player
            {
                Origin = new Vector3(0f, 0f, 24f),
                Velocity = new Vector3(320f, 0f, 0f),
                ViewAngles = new Vector3(0f, 0f, 0f),
                Health = 100f,
                Mins = SpawnSystem.PlayerMins,
                Maxs = SpawnSystem.PlayerMaxs,
                Flags = EntFlags.OnGround,
            };
            Weapon blaster = Weapons.ByName("blaster")!;
            Weapon devastator = Weapons.ByName("devastator")!;
            bot.OwnedWeaponSet.Add(blaster);
            bot.OwnedWeaponSet.Add(devastator);
            Inventory.SwitchWeapon(bot, blaster);
            WeaponSlotState st = bot.WeaponState(new WeaponSlot(0));
            st.CurrentWeaponId = blaster.RegistryId;
            st.SwitchWeaponId = blaster.RegistryId;
            st.State = WeaponFireState.Ready;

            var intent = MoveIntent.Idle(new Vector3(800f, 0f, 24f));
            intent.CorridorA = new Vector3(320f, 0f, 24f);
            intent.CorridorB = new Vector3(640f, 0f, 24f);
            intent.Urgency = 1f;
            intent.WeaponMovementAllowed = true;
            intent.WeaponFireReady = true;

            var state = default(TraversalState);
            TraversalController.Reset(ref state, bot);

            // 1. Expert combat unconditionally overrides & cancels weapon prep.
            state.WeaponUntil = 10f;
            var act = new NeuralAction { MoveForward = 1f, YawDelta = 22f, PitchDelta = 12f, WeaponSelect = -1 };
            TraversalController.BeginDecision(ref state, bot, in intent, in act, Vector3.UnitX,
                new Vector3(15f, 120f, 0f), field, now: 1f, maxSpeed: 360f,
                hasFinalViewOverride: true, isCombatTracking: true, isSettledHold: false,
                earlyBrakeActive: false, recenterActive: false, excludeProStrafe: false);
            Assert.Equal(TraversalOwnerMode.ExpertCombat, state.OwnerMode);
            Assert.Equal(0f, state.WeaponUntil);
            Assert.False(state.Active);

            // 2. Settled hold disables traversal & repeat projection.
            TraversalController.BeginDecision(ref state, bot, in intent, in act, Vector3.UnitX,
                new Vector3(0f, 0f, 0f), field, now: 1.1f, maxSpeed: 360f,
                hasFinalViewOverride: true, isCombatTracking: false, isSettledHold: true,
                earlyBrakeActive: false, recenterActive: false, excludeProStrafe: false);
            Assert.Equal(TraversalOwnerMode.SettledHold, state.OwnerMode);
            Assert.False(state.AllowRepeatProjection);

            // 3. Movement-weapon genuine switch enters 0.45 s commit; downward pitch alone AND no-op Attack2
            //    (Blaster secondary / Devastator secondary with no live rocket) do NOT exempt!
            var pitchDownOnly = new NeuralAction { MoveForward = 1f, PitchDelta = 12f, WeaponSelect = -1 };
            TraversalController.BeginDecision(ref state, bot, in intent, in pitchDownOnly, Vector3.UnitX,
                new Vector3(10f, 0f, 0f), field, now: 2.0f, maxSpeed: 360f,
                hasFinalViewOverride: false, isCombatTracking: false, isSettledHold: false,
                earlyBrakeActive: false, recenterActive: false, excludeProStrafe: false);
            Assert.Equal(TraversalOwnerMode.OrdinaryTraversal, state.OwnerMode);

            var noopBlasterSecondary = new NeuralAction { MoveForward = 1f, Attack2 = true, PitchDelta = -12f, WeaponSelect = 0 };
            TraversalController.BeginDecision(ref state, bot, in intent, in noopBlasterSecondary, Vector3.UnitX,
                new Vector3(10f, 0f, 0f), field, now: 2.05f, maxSpeed: 360f,
                hasFinalViewOverride: false, isCombatTracking: false, isSettledHold: false,
                earlyBrakeActive: false, recenterActive: false, excludeProStrafe: false);
            Assert.Equal(TraversalOwnerMode.OrdinaryTraversal, state.OwnerMode);

            var switchDev = new NeuralAction { MoveForward = 1f, WeaponSelect = 2 }; // devastator
            TraversalController.BeginDecision(ref state, bot, in intent, in switchDev, Vector3.UnitX,
                new Vector3(85f, 0f, 0f), field, now: 2.1f, maxSpeed: 360f,
                hasFinalViewOverride: false, isCombatTracking: false, isSettledHold: false,
                earlyBrakeActive: false, recenterActive: false, excludeProStrafe: false);
            Assert.Equal(TraversalOwnerMode.MovementWeapon, state.OwnerMode);
            Assert.True(state.WeaponUntil >= 2.54f);

            // 4. Handoff from +88° downward weapon pitch back to OrdinaryTraversal recovers within ±25° in <= 0.75 s!
            Vector3 view = new(88f, 0f, 0f);
            Vector3 move = new(360f, 0f, 0f);
            float now = 2.60f; // past WeaponUntil
            float dt = 1f / 64f;
            TraversalController.BeginDecision(ref state, bot, in intent, in pitchDownOnly, Vector3.UnitX,
                view, field, now: now, maxSpeed: 360f,
                hasFinalViewOverride: false, isCombatTracking: false, isSettledHold: false,
                earlyBrakeActive: false, recenterActive: false, excludeProStrafe: false);
            Assert.Equal(TraversalOwnerMode.OrdinaryTraversal, state.OwnerMode);
            Assert.True(state.InRecovery);

            int recoveryTicks = 0;
            for (int t = 0; t < 48; t++) // 48 ticks = 0.75 s
            {
                TraversalController.AdvanceTick(ref state, bot, field, dt, now + t * dt, 360f,
                    gazeEnabled: true, proStrafeEnabled: false, shadowEnabled: false, preserveMaskedMove: false,
                    ref view, ref move);
                recoveryTicks++;
                if (MathF.Abs(view.X) <= 25f) break;
            }
            Assert.True(MathF.Abs(view.X) <= 25f, $"expected recovery to <= 25° within 0.75s, got {view.X:F2}° after {recoveryTicks} ticks");

            // 5. Braking / recenter sets TargetPitch = 0 and disables pro-strafe & repeat move overwrite.
            TraversalController.BeginDecision(ref state, bot, in intent, in act, Vector3.UnitX,
                new Vector3(20f, 10f, 0f), field, now: 4.0f, maxSpeed: 360f,
                hasFinalViewOverride: false, isCombatTracking: false, isSettledHold: false,
                earlyBrakeActive: false, recenterActive: true, excludeProStrafe: false);
            Assert.Equal(TraversalOwnerMode.BrakingOrRecenter, state.OwnerMode);
            Assert.Equal(0f, state.TargetPitch);
            Assert.False(state.ProStrafeDecisionEligible);
            Assert.False(state.AllowRepeatProjection);

            // 6. External recoil / teleport / jump pad perturbations reset YawRate & PitchRate cleanly.
            state.YawRate = 120f;
            state.PitchRate = -60f;
            bot.JumpPadCount++;
            TraversalController.AdvanceTick(ref state, bot, field, dt, 4.1f, 360f,
                gazeEnabled: true, proStrafeEnabled: false, shadowEnabled: false, preserveMaskedMove: false,
                ref view, ref move);
            Assert.Equal(0f, state.YawRate);
            Assert.Equal(0f, state.PitchRate);

            state.Active = true;
            state.OwnerMode = TraversalOwnerMode.OrdinaryTraversal;
            state.YawRate = 95f;
            bot.LastTeleportTime = 4.2f;
            TraversalController.AdvanceTick(ref state, bot, field, dt, 4.2f, 360f,
                gazeEnabled: true, proStrafeEnabled: false, shadowEnabled: false, preserveMaskedMove: false,
                ref view, ref move);
            Assert.Equal(0f, state.YawRate);
        }
        finally
        {
            gw.Shutdown();
            ResetWave15Cvars();
        }
    }

    // =============================================================================================
    // T9 — Pure EvaluateAirAcceleration helper matches stock PlayerPhysics bit-identically across
    //      both strafe directions, duck states, speeds, and all 4 landing phases
    // =============================================================================================

    [Fact]
    public void Wave15_T9_AirAccelerationHelper_MatchesStockPhysicsBitIdentically_AllDirectionsAndPhases()
    {
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-4096f, -4096f, -64f), new Vector3(4096f, 4096f, 0f), SuperContents.Solid));
        col.BuildGrid();
        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch") { Origin = new Vector3(0f, 0f, 24f) },
        });
        gw.Boot("dm");

        try
        {
            MovementParameters mp = MovementParameters.FromCvars();
            float dt = 1f / 64f;
            var physics = new PlayerPhysics();

            Vector3[] moves =
            {
                new(0f, 0f, 0f),
                new(360f, 0f, 0f),
                new(0f, 360f, 0f),
                new(0f, -360f, 0f),
                new(254.56f, 254.56f, 0f),
                new(254.56f, -254.56f, 0f),
                new(-360f, 0f, 0f),
            };
            float[] speeds = { 260f, 420f, 650f, 880f };
            float[] yaws = { 0f, 37.5f, 179.2f, 270f, 359.5f };

            foreach (bool ducked in new[] { false, true })
            {
                foreach (float spd in speeds)
                {
                    foreach (float yaw in yaws)
                    {
                        foreach (Vector3 move in moves)
                        {
                            // Place high in open air so WalkMove cannot collide with floor/walls;
                            // stock Simulate runs: half-gravity -> AirBranch -> WalkMove -> half-gravity!
                            // Verify exact bit-identity of XY velocity (gravity only modifies Z!).
                            var p = new Player
                            {
                                Origin = new Vector3(0f, 0f, 512f),
                                Velocity = new Vector3(spd, 45f, 120f),
                                Angles = new Vector3(0f, yaw, 0f),
                                ViewAngles = new Vector3(0f, yaw, 0f),
                                Mins = ducked ? new Vector3(-16f, -16f, -24f) : SpawnSystem.PlayerMins,
                                Maxs = ducked ? new Vector3(16f, 16f, 25f) : SpawnSystem.PlayerMaxs,
                                IsDucked = ducked,
                                MoveType = MoveType.Walk,
                                Solid = Solid.SlideBox,
                                Health = 100f,
                                Flags = EntFlags.JumpReleased,
                            };

                            // Run 4 ticks (covering all 4 ticks of a 4-tick phase) comparing XY velocity bit-for-bit!
                            for (int phase = 0; phase < 4; phase++)
                            {
                                Vector3 vBefore = p.Velocity;
                                Vector3 helperVel = PlayerPhysics.EvaluateAirAcceleration(
                                    vBefore, in mp, p.IsDucked, p.ViewAngles, move, dt);

                                var input = new MovementInput
                                {
                                    ViewAngles = p.ViewAngles,
                                    MoveValues = move,
                                    FrameTime = dt,
                                    ButtonCrouch = ducked,
                                };
                                physics.Move(p, input);

                                Assert.Equal(BitConverter.SingleToInt32Bits(helperVel.X), BitConverter.SingleToInt32Bits(p.Velocity.X));
                                Assert.Equal(BitConverter.SingleToInt32Bits(helperVel.Y), BitConverter.SingleToInt32Bits(p.Velocity.Y));
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            gw.Shutdown();
        }
    }

    // =============================================================================================
    // Speed Drills (bot_neural_speed_drills=1), Prof.Sample Scope, & F5 Raw Histogram Pooling
    // =============================================================================================

    [Fact]
    public void Wave15_SpeedDrills_ProfSampleScope_AndF5RawTelemetryPooling()
    {
        ResetWave15Cvars();
        try
        {
            // 1. Speed drill fixtures: 6144/8192 length, 768/1024 width, valid navfield reachability, weapons/tactics off.
            bool saw6144 = false, saw8192 = false;
            for (int seed = 1; seed <= 24; seed++)
            {
                CourseGenerator.Course flatDrill = CourseGenerator.GenerateSpeedDrill(CourseGenerator.Stage.Flat, seed);
                Assert.True(flatDrill.IsSpeedDrill);
                Assert.True(flatDrill.ValidatedReferenceTime > 5f);
                float span = flatDrill.SpanLength;
                if (span > 5000f && span < 6200f) saw6144 = true;
                if (span > 7000f && span < 8200f) saw8192 = true;

                CourseGenerator.Course bendDrill = CourseGenerator.GenerateSpeedDrill(CourseGenerator.Stage.Corridor, seed);
                Assert.True(bendDrill.IsSpeedDrill);
                Assert.True(bendDrill.ValidatedReferenceTime > 5f);
            }
            Assert.True(saw6144 && saw8192, "expected both 6144 qu and 8192 qu speed drills across seeds");

            // Running S2 with bot_neural_speed_drills=1 uses generated speed drill even if DataRoot is set!
            TrainingEnv.ExtraCvars["bot_neural_speed_drills"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_traversal_gaze"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_pro_strafe"] = "1";

            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 60,
                Stage = CourseGenerator.Stage.Corridor,
                Seed = 1580,
                DataRoot = ResolveRealMapDataRoot() ?? "",
                BenchMode = true,
                TraceFan = false,
            });
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            env.Reset(obs);

            Assert.StartsWith("nbcourse", env.World!.MapName);
            // Movement weapons disabled on speed fixtures (obs weapon permit slot == 0).
            Assert.Equal(0f, obs[NeuralObservation.OffWeapon + 11]);

            // 2. Verify registered Prof.Sample("bot.nn.traversal") records timing cleanly.
            Prof.Enabled = true;
            var incl = new Dictionary<string, double>();
            var counters = new Dictionary<string, double>();
            var alloc = new Dictionary<string, double>();
            var self = new Dictionary<string, double>();
            var parent = new Dictionary<string, string>();
            Prof.SnapshotAndReset(incl, counters, alloc, self, parent);

            float[] forwardHop = { 1f, 1f, 0f, 0f, 0f, 0f, 0f, 0f };
            for (int s = 0; s < 10; s++)
                env.Step(forwardHop, obs, rew, dones, trunc);

            Prof.SnapshotAndReset(incl, counters, alloc, self, parent);
            Prof.Enabled = false;
            Assert.True(incl.ContainsKey(TraversalController.ProfScopeName),
                $"expected Prof.Sample scope '{TraversalController.ProfScopeName}' to be recorded");

            // 3. F5 raw telemetry bins export cleanly for cross-shard pooling.
            TrainingEnv.RawTelemetryExport raw = env.GetRawTelemetry();
            Assert.Equal(TrainingEnv.CameraOwnershipCount, raw.CameraByOwner.Length);
            Assert.True(raw.CameraAll.Ticks > 0);
            Assert.True(raw.OrdSpeedTicks > 0);
            long sumSpeedBins = 0;
            foreach (long c in raw.OrdSpeedBins) sumSpeedBins += c;
            Assert.Equal(raw.OrdSpeedTicks, sumSpeedBins);
            long sumOwnerTicks = 0;
            foreach (TrainingEnv.RawCameraHistogram h in raw.CameraByOwner) sumOwnerTicks += h.Ticks;
            Assert.Equal(raw.CameraAll.Ticks, sumOwnerTicks);

            env.Shutdown();
        }
        finally
        {
            Prof.Enabled = false;
            ResetWave15Cvars();
        }
    }

    // =============================================================================================
    // T12 — Zero warmed controller allocations over 100,000 ticks + retiredWorldsAlive == 0 across
    //       500 alternating-map resets covering all replay stages
    // =============================================================================================

    [Fact]
    public void Wave15_T12_ZeroWarmedControllerAllocations_100kTicks()
    {
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-2048f, -2048f, -64f), new Vector3(2048f, 2048f, 0f), SuperContents.Solid));
        col.BuildGrid();
        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch") { Origin = new Vector3(0f, 0f, 24f) },
        });
        gw.Boot("dm");

        NavField field = NavFieldBaker.Bake(col, "w15_t12_alloc", NavFieldIo.GeometryHash(col));
        NavDistanceField route = NavDistanceField.Build(field, new Vector3(1600f, 0f, 24f));

        try
        {
            Cvars.Set("bot_neural_traversal_gaze", "1");
            Cvars.Set("bot_neural_pro_strafe", "1");

            var bot = new Player
            {
                Origin = new Vector3(0f, 0f, 48f),
                Velocity = new Vector3(420f, 15f, 40f),
                ViewAngles = new Vector3(0f, 10f, 0f),
                Health = 100f,
                Mins = SpawnSystem.PlayerMins,
                Maxs = SpawnSystem.PlayerMaxs,
            };

            var ribPts = new Vector3[NeuralObservation.RouteSamples];
            var ribHaz = new float[NeuralObservation.RouteSamples];
            var ribExtra = new float[NeuralObservation.RibbonExtraFloats];
            route.SampleCompositeCorridorAndRibbon(bot.Origin, null, 320f, NeuralObservation.RouteSpacing,
                ribPts, ribHaz, ribExtra, out Vector3 near, out Vector3 far, out float dHere, isAirborne: true);

            var intent = MoveIntent.Idle(new Vector3(1600f, 0f, 24f));
            intent.Route = route;
            intent.CorridorA = near;
            intent.CorridorB = far;
            intent.Urgency = 1f;
            object boxedIntent = intent;
            typeof(MoveIntent).GetField("PrecomputedRibbonPoints", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxedIntent, ribPts);
            typeof(MoveIntent).GetField("PrecomputedRibbonHazards", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxedIntent, ribHaz);
            typeof(MoveIntent).GetField("PrecomputedRibbonExtra", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxedIntent, ribExtra);
            typeof(MoveIntent).GetField("PrecomputedDistanceHere", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxedIntent, dHere);
            typeof(MoveIntent).GetField("HasPrecomputedDistanceHere", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxedIntent, true);
            intent = (MoveIntent)boxedIntent;

            var action = new NeuralAction { MoveForward = 1f, MoveRight = 0f, YawDelta = 8f, PitchDelta = -3f, WeaponSelect = -1 };
            var state = default(TraversalState);
            TraversalController.Reset(ref state, bot);
            Vector3 view = bot.ViewAngles;
            Vector3 move = new(360f, 0f, 0f);
            float dt = 1f / 64f;

            // Warm up JIT / tiered compilation thoroughly (2,000 ticks).
            for (int i = 0; i < 2000; i++)
            {
                if ((i & 3) == 0)
                    TraversalController.BeginDecision(ref state, bot, in intent, in action, Vector3.UnitX, view, field,
                        i * dt, 360f, false, false, false, false, false, false);
                TraversalController.AdvanceTick(ref state, bot, field, dt, i * dt, 360f,
                    gazeEnabled: true, proStrafeEnabled: true, shadowEnabled: false, preserveMaskedMove: false,
                    ref view, ref move);
            }

            const int measuredTicks = 100_000;
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < measuredTicks; i++)
            {
                if ((i & 3) == 0)
                    TraversalController.BeginDecision(ref state, bot, in intent, in action, Vector3.UnitX, view, field,
                        i * dt, 360f, false, false, false, false, false, false);
                TraversalController.AdvanceTick(ref state, bot, field, dt, i * dt, 360f,
                    gazeEnabled: true, proStrafeEnabled: true, shadowEnabled: false, preserveMaskedMove: false,
                    ref view, ref move);
            }
            long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

            _out.WriteLine($"T12 100,000 controller ticks (gaze=1 + pro_strafe=1): {allocBytes} bytes allocated");
            Assert.Equal(0, allocBytes);
        }
        finally
        {
            gw.Shutdown();
            ResetWave15Cvars();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunAlternatingReplayResets(TrainingEnv env, int totalResets)
    {
        CourseGenerator.Stage[] replayStages =
        {
            CourseGenerator.Stage.RealMaps,
            CourseGenerator.Stage.CombatTraversal,
            CourseGenerator.Stage.RealCtf,
            CourseGenerator.Stage.WaypointCircuits,
            CourseGenerator.Stage.ArrivalHold,
        };

        var obs = new float[TrainingEnv.ObservationSize];
        var rew = new float[1];
        var dones = new byte[1];
        var trunc = new byte[1];
        var action = new float[] { 1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f };

        for (int i = 0; i < totalResets; i++)
        {
            env.SetStage(replayStages[i % replayStages.Length]);
            env.Reset(obs);
            env.Step(action, obs, rew, dones, trunc);
        }
    }

    [Fact]
    public void Wave15_T12_FiveHundredAlternatingMapResets_AllReplayStages_ZeroRetiredWorldsAlive()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        ResetWave15Cvars();
        Program.InstallHeadlessNoopSinks();
        TrainingEnv.ExtraCvars["bot_neural_failure_replay"] = "1";
        TrainingEnv.ExtraCvars["bot_neural_traversal_gaze"] = "1";
        TrainingEnv.ExtraCvars["bot_neural_pro_strafe"] = "1";
        TrainingEnv.ExtraCvars["bot_neural_world_reuse"] = "1";
        try
        {
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 20,
                Stage = CourseGenerator.Stage.RealMaps,
                Seed = 15120,
                DataRoot = dataRoot,
                MapList = "runningmanctf,dance,stormkeep",
                TraceFan = false,
            });

            RunAlternatingReplayResets(env, totalResets: 500);
            int retiredAlive = env.LiveRetiredWorlds();

            _out.WriteLine($"T12 500 alternating-map resets (S6/S9/S10/S11/S12): retiredWorldsAlive={retiredAlive}");
            Assert.Equal(0, retiredAlive);
        }
        finally
        {
            ResetWave15Cvars();
        }
    }

    // =============================================================================================
    // Paired Benchmark Warm-up Fix (§3): different policies completing different episode counts
    // during warm-up produce IDENTICAL measured episode scenario IDs & opening obs checksums!
    // =============================================================================================

    [Fact]
    public void Wave15_D1_PairedBenchmarkWarmup_IdenticalScenarioIdsAndOpeningChecksumsAcrossPolicies()
    {
        ResetWave15Cvars();
        string tmpDir = Path.Combine(Path.GetTempPath(), "va_w15_paired_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string jsonA = Path.Combine(tmpDir, "ep_random.json");
            string jsonB = Path.Combine(tmpDir, "ep_scripted.json");

            // Run two completely different action sources (--scripted vs random) on the same stage & seed!
            // Before the warm-up fix, scripted vs random completed different warm-up episode counts and diverged.
            int rcA = Program.Main(new[]
            {
                "--bench", "600", "--bench-episodes", "3", "--max-steps", "80", "--stage", "1", "--agents", "1",
                "--seed", "15777", "--no-tracefan", "--cvar", "bot_neural_traversal_gaze=0", "--episode-json", jsonA,
            });
            int rcB = Program.Main(new[]
            {
                "--bench", "600", "--bench-episodes", "3", "--max-steps", "80", "--stage", "1", "--agents", "1",
                "--seed", "15777", "--no-tracefan", "--scripted", "--cvar", "bot_neural_traversal_gaze=1", "--episode-json", jsonB,
            });

            Assert.Equal(0, rcA);
            Assert.Equal(0, rcB);
            Assert.True(File.Exists(jsonA));
            Assert.True(File.Exists(jsonB));

            using var docA = System.Text.Json.JsonDocument.Parse(File.ReadAllText(jsonA));
            using var docB = System.Text.Json.JsonDocument.Parse(File.ReadAllText(jsonB));

            var epsA = docA.RootElement.GetProperty("episodes");
            var epsB = docB.RootElement.GetProperty("episodes");
            Assert.Equal(3, epsA.GetArrayLength());
            Assert.Equal(3, epsB.GetArrayLength());

            for (int i = 0; i < 3; i++)
            {
                string idA = epsA[i].GetProperty("scenario_id").GetString()!;
                string idB = epsB[i].GetProperty("scenario_id").GetString()!;
                string obsA = epsA[i].GetProperty("opening_obs_sha256").GetString()!;
                string obsB = epsB[i].GetProperty("opening_obs_sha256").GetString()!;
                Assert.Equal(64, idA.Length);
                Assert.Equal(64, obsA.Length);
                Assert.Equal(idA, idB);
                Assert.Equal(obsA, obsB);
            }

            // Confirm telemetry_raw is emitted cleanly with integer counts & histogram bins.
            var rawA = docA.RootElement.GetProperty("telemetry_raw");
            Assert.True(rawA.GetProperty("CameraAll").GetProperty("Ticks").GetInt64() > 0);
            Assert.True(rawA.GetProperty("OrdSpeedBins").GetArrayLength() > 0);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            ResetWave15Cvars();
        }
    }
}
