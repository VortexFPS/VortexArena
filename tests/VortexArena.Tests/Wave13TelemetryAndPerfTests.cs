using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.NeuralHost;
using VortexArena.Server;
using VortexArena.Server.Bot.Neural;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Deterministic unit and regression tests for Wave 13 C# upgrades:
/// <list type="bullet">
///   <item><description>F1: exact unrounded <see cref="TrainingEnv.TelemetrySnapshot.CheckpointSpeedRetentionSum"/>,
///   exact <c>retention_sum</c> round-trip formatting in <see cref="Program.FormatCircuitsBenchLine"/>, and
///   <c>--episode-json</c> summary export.</description></item>
///   <item><description>F2: eager <see cref="Brush.GetAabbSatPlanes"/> precomputation in
///   <see cref="BspCollisionBuilder.RegisterSubmodels"/> with zero hot-path managed allocations and bit-identical
///   collision physics.</description></item>
/// </list>
/// </summary>
[Collection("GlobalState")]
public sealed class Wave13TelemetryAndPerfTests
{
    public Wave13TelemetryAndPerfTests()
    {
        Api.Services = new EngineServices(new CollisionWorld());
        Cvars.RegisterDefaults();
    }

    private static string? ResolveRealMapDataRoot()
    {
        if (TestPaths.Data is { } td && File.Exists(Path.Combine(td, "maps", "stormkeep.pk3")))
            return td;
        const string evalScratch = "/home/tasual/.tasual/scratch/01a2a404fbcc72fd926a/eval_data";
        if (File.Exists(Path.Combine(evalScratch, "maps", "stormkeep.pk3")))
            return evalScratch;
        return null;
    }

    private static string? ResolveBundledPolicyPath()
    {
        string? repo = TestPaths.RepoRoot;
        if (repo is not null)
        {
            string p = Path.Combine(repo, "data", "neural", "policy.vxpw");
            if (File.Exists(p)) return p;
        }
        const string fallback = "/home/tasual/projects/VortexArena/data/neural/policy.vxpw";
        return File.Exists(fallback) ? fallback : null;
    }

    private static TrainingEnv.TelemetrySnapshot MakeCircuitSnapshot(
        long checkpoints,
        long completions,
        long retentionSamples,
        double retentionSum)
        => new(
            DwellTakeoffs: 0,
            DwellSeconds: 0.0,
            DwellSpeedP95: 0f,
            AngularJerkP95: 0f,
            MoveReversalsPerSec: 0.0,
            GuardSuppressedCount: 0,
            GuardEngagedThinks: 0,
            DwellCompletions: 0,
            CombatShotsFired: 0,
            CombatHits: 0,
            CombatDamageDealt: 0.0,
            CtfPickups: 0,
            CtfCaptures: 0,
            CircuitCheckpoints: checkpoints,
            CircuitCompletions: completions,
            CheckpointSpeedRetention: retentionSamples > 0 ? (float)(retentionSum / retentionSamples) : 0f,
            CheckpointSpeedRetentionSamples: retentionSamples,
            TotalSimSeconds: 0.0,
            DwellCommandedJumps: 0,
            DwellContactLosses: 0,
            GuardEarlyBrakes: 0,
            PitchUp60Pct: double.NaN,
            PitchDown60Pct: double.NaN,
            GazeSlipP50: double.NaN,
            GazeSlipP90: double.NaN,
            Spin360PerMin: double.NaN,
            YawRateP95: double.NaN,
            CameraTicks: 0,
            GazeTicks: 0,
            YawRateTicks: 0,
            XySpeedMean: double.NaN,
            XySpeedP90: double.NaN,
            FrictionTicksPerHop: double.NaN,
            ZeroLossHopPct: double.NaN,
            SpeedTicks: 0,
            HopCount: 0,
            FreeTraversalCameraTicks: 0,
            ExpertCombatCameraTicks: 0,
            MovementWeaponCameraTicks: 0,
            BrakingCameraTicks: 0,
            SettledHoldCameraTicks: 0,
            CheckpointSpeedRetentionSum: retentionSum);

    private static Dictionary<string, string> ParseKvTokens(string line, string prefix)
    {
        int idx = line.IndexOf(prefix, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Expected prefix '{prefix}' in line: {line}");
        string tail = line[(idx + prefix.Length)..].Trim();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string tok in tail.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = tok.IndexOf('=');
            if (eq > 0)
                map[tok[..eq]] = tok[(eq + 1)..];
        }
        return map;
    }

    // =============================================================================================
    // F1 — Exact unrounded circuit speed retention telemetry
    // =============================================================================================

    [Fact]
    public void Wave13F1_TelemetrySnapshot_CheckpointSpeedRetentionSum_ExactRatioAndZeroSamples()
    {
        // Positional backward compatibility: omitting CheckpointSpeedRetentionSum defaults to 0.0.
        var defaultSnap = new TrainingEnv.TelemetrySnapshot(
            0, 0.0, 0f, 0f, 0.0, 0, 0, 0, 0, 0, 0.0, 0, 0, 0, 0, 0f, 0, 0.0, 0, 0, 0,
            double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
            0, 0, 0, double.NaN, double.NaN, double.NaN, double.NaN, 0, 0, 0, 0, 0, 0, 0);
        Assert.Equal(0.0, defaultSnap.CheckpointSpeedRetentionSum);
        Assert.Equal(0f, defaultSnap.CheckpointSpeedRetention);
        Assert.Equal(0, defaultSnap.CheckpointSpeedRetentionSamples);

        // Zero-sample baseline on a generated TrainingEnv (requires no external map files).
        {
            var synthEnv = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 60,
                Stage = CourseGenerator.Stage.Transits,
                Seed = 13001,
                BenchMode = true,
                TraceFan = false,
            });
            var obs = new float[TrainingEnv.ObservationSize];
            synthEnv.Reset(obs);
            synthEnv.ClearTelemetry();
            TrainingEnv.TelemetrySnapshot zeroTel = synthEnv.GetTelemetry();
            Assert.Equal(0, zeroTel.CheckpointSpeedRetentionSamples);
            Assert.Equal(0.0, zeroTel.CheckpointSpeedRetentionSum);
            Assert.Equal(0f, zeroTel.CheckpointSpeedRetention);
        }

        // Live Stage 11 multi-checkpoint accumulation: verify exact unrounded sum and float ratio parity.
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        var env = new TrainingEnv(new TrainingEnv.Config
        {
            Agents = 1,
            TicksPerStep = 4,
            MaxSteps = 400,
            Stage = CourseGenerator.Stage.WaypointCircuits,
            Seed = 13002,
            DataRoot = dataRoot,
            MapList = "stormkeep",
            BenchMode = true,
            TraceFan = false,
        });
        var obsReal = new float[TrainingEnv.ObservationSize];
        var rew = new float[1];
        var dones = new byte[1];
        var trunc = new byte[1];
        var act = new float[ActionEncoding.Size];

        env.Reset(obsReal);
        env.ClearTelemetry();
        TrainingEnv.TelemetrySnapshot tel0 = env.GetTelemetry();
        Assert.Equal(0, tel0.CheckpointSpeedRetentionSamples);
        Assert.Equal(0.0, tel0.CheckpointSpeedRetentionSum);
        Assert.Equal(0f, tel0.CheckpointSpeedRetention);

        void CrossCheckpointWithSpeeds(float preSpeed, float spikeSpeed, float postSpeed)
        {
            Player p = env.AgentPlayer(0);
            Vector3 safeHoldPos = p.Origin;
            Vector3 cp = env.AgentTarget(0);
            int cursorBefore = env.AgentCircuitCursor(0);

            for (int s = 0; s < 4; s++)
            {
                p.Origin = safeHoldPos;
                p.OldOrigin = safeHoldPos;
                p.Velocity = new Vector3(preSpeed, 0f, 0f);
                p.Flags &= ~EntFlags.OnGround;
                env.World!.ServerServices.ServerEntities.LinkPlayer(p);
                env.Step(act, obsReal, rew, dones, trunc);
            }

            p.Origin = cp;
            p.OldOrigin = cp;
            p.Velocity = new Vector3(spikeSpeed, 0f, 0f);
            p.Flags &= ~EntFlags.OnGround;
            env.World!.ServerServices.ServerEntities.LinkPlayer(p);
            env.Step(act, obsReal, rew, dones, trunc);
            Assert.True(env.AgentCircuitCursor(0) > cursorBefore, "checkpoint crossing should advance cursor");

            for (int s = 0; s < 5; s++)
            {
                p.Origin = safeHoldPos;
                p.OldOrigin = safeHoldPos;
                p.Velocity = new Vector3(postSpeed, 0f, 0f);
                p.Flags &= ~EntFlags.OnGround;
                env.World!.ServerServices.ServerEntities.LinkPlayer(p);
                env.Step(act, obsReal, rew, dones, trunc);
            }
        }

        // First checkpoint crossing: ~281/300 (~0.9367).
        CrossCheckpointWithSpeeds(preSpeed: 300f, spikeSpeed: 900f, postSpeed: 281f);
        TrainingEnv.TelemetrySnapshot tel1 = env.GetTelemetry();
        Assert.Equal(1, tel1.CheckpointSpeedRetentionSamples);
        Assert.True(double.IsFinite(tel1.CheckpointSpeedRetentionSum));
        Assert.InRange(tel1.CheckpointSpeedRetentionSum, 0.85, 0.99);
        Assert.Equal((float)(tel1.CheckpointSpeedRetentionSum / tel1.CheckpointSpeedRetentionSamples),
            tel1.CheckpointSpeedRetention);

        // Second checkpoint crossing: ~283/300 (~0.9433).
        CrossCheckpointWithSpeeds(preSpeed: 300f, spikeSpeed: 950f, postSpeed: 283f);
        TrainingEnv.TelemetrySnapshot tel2 = env.GetTelemetry();
        Assert.Equal(2, tel2.CheckpointSpeedRetentionSamples);
        Assert.True(tel2.CheckpointSpeedRetentionSum > tel1.CheckpointSpeedRetentionSum);
        Assert.Equal((float)(tel2.CheckpointSpeedRetentionSum / tel2.CheckpointSpeedRetentionSamples),
            tel2.CheckpointSpeedRetention);

        // ClearTelemetry resets both sum and count to zero.
        env.ClearTelemetry();
        TrainingEnv.TelemetrySnapshot telCleared = env.GetTelemetry();
        Assert.Equal(0, telCleared.CheckpointSpeedRetentionSamples);
        Assert.Equal(0.0, telCleared.CheckpointSpeedRetentionSum);
        Assert.Equal(0f, telCleared.CheckpointSpeedRetention);
    }

    [Fact]
    public void Wave13F1_FormatCircuitsBenchLine_RoundTripsExactRetentionSum_At939849Boundary()
    {
        // Construct a two-shard pair reproducing the 1-decimal rounding false pass at the 94.0% gate:
        // Shard 1: 180 samples, exact mean 93.9710% -> displays "94.0%"
        // Shard 2:  35 samples, exact mean 94.0564% -> displays "94.1%"
        // True pooled retention:   (sum1 + sum2) / 215 * 100 = 93.9849%  (< 94.0% FAIL)
        // 1-decimal pooled avg:    (180 * 94.0 + 35 * 94.1) / 215 = 94.0163% (>= 94.0% FALSE PASS)
        const long n1 = 180;
        const long n2 = 35;
        const double sum1 = 169.1478;          // 180 * 0.93971
        const double sum2 = 32.919735;         // 215 * 0.939849 - 169.1478 (mean 0.9405638571428571)

        TrainingEnv.TelemetrySnapshot snap1 = MakeCircuitSnapshot(checkpoints: 180, completions: 32, n1, sum1);
        TrainingEnv.TelemetrySnapshot snap2 = MakeCircuitSnapshot(checkpoints: 35, completions: 6, n2, sum2);

        string line1 = Program.FormatCircuitsBenchLine(in snap1);
        string line2 = Program.FormatCircuitsBenchLine(in snap2);

        Dictionary<string, string> kv1 = ParseKvTokens(line1, "[bench] circuits:");
        Dictionary<string, string> kv2 = ParseKvTokens(line2, "[bench] circuits:");

        // Backward-compatible 1-decimal human display stays intact.
        Assert.Equal("94.0%", kv1["ckpt_speed_retention"]);
        Assert.Equal("94.1%", kv2["ckpt_speed_retention"]);
        Assert.Equal("180", kv1["retention_samples"]);
        Assert.Equal("35", kv2["retention_samples"]);

        // Exact "R" round-trip preserves IEEE-754 double bits identically.
        double parsedSum1 = double.Parse(kv1["retention_sum"], CultureInfo.InvariantCulture);
        double parsedSum2 = double.Parse(kv2["retention_sum"], CultureInfo.InvariantCulture);
        Assert.Equal(BitConverter.DoubleToInt64Bits(sum1), BitConverter.DoubleToInt64Bits(parsedSum1));
        Assert.Equal(BitConverter.DoubleToInt64Bits(sum2), BitConverter.DoubleToInt64Bits(parsedSum2));

        // Exact pooled retention stays strictly below 94.0% (93.9849%), whereas 1-decimal pooling falsely passes (94.0163%).
        double pooledExactPct = (parsedSum1 + parsedSum2) / (n1 + n2) * 100.0;
        double disp1 = double.Parse(kv1["ckpt_speed_retention"].TrimEnd('%'), CultureInfo.InvariantCulture);
        double disp2 = double.Parse(kv2["ckpt_speed_retention"].TrimEnd('%'), CultureInfo.InvariantCulture);
        double pooledRoundedPct = (disp1 * n1 + disp2 * n2) / (n1 + n2);

        Assert.Equal(93.9849, pooledExactPct, precision: 6);
        Assert.True(pooledExactPct < 94.0, $"Exact pooled retention {pooledExactPct:F6}% must stay < 94.0%");
        Assert.Equal(94.0163, pooledRoundedPct, precision: 4);
        Assert.True(pooledRoundedPct >= 94.0, $"1-decimal rounded average {pooledRoundedPct:F4}% demonstrates the rounding false pass");

        // Zero-sample formatting round-trips cleanly to 0.0.
        TrainingEnv.TelemetrySnapshot zeroSnap = MakeCircuitSnapshot(0, 0, 0, 0.0);
        Dictionary<string, string> kvZero = ParseKvTokens(Program.FormatCircuitsBenchLine(in zeroSnap), "[bench] circuits:");
        Assert.Equal("0.0%", kvZero["ckpt_speed_retention"]);
        Assert.Equal("0", kvZero["retention_samples"]);
        Assert.Equal(0.0, double.Parse(kvZero["retention_sum"], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Wave13F1_BenchCliAndEpisodeJson_EmitRetentionSumAlongsideExistingFields()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        string? policyPath = ResolveBundledPolicyPath();
        if (dataRoot is null || policyPath is null) return;

        string tmpJson = Path.Combine(Path.GetTempPath(), $"va_w13_f1_{Guid.NewGuid():N}.json");
        try
        {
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
                    "--bench", "1200",
                    "--bench-episodes", "2",
                    "--max-steps", "180",
                    "--stage", "11",
                    "--agents", "1",
                    "--ticks", "4",
                    "--seed", "13003",
                    "--data", dataRoot,
                    "--maps", "stormkeep",
                    "--policy", policyPath,
                    "--no-tracefan",
                    "--episode-json", tmpJson,
                });
            }
            finally
            {
                Console.SetOut(prevOut);
                Console.SetError(prevErr);
            }

            Assert.Equal(0, rc);
            string stdout = swOut.ToString();
            string? circuitsLine = null;
            foreach (string line in stdout.Split('\n'))
            {
                if (line.Contains("[bench] circuits:", StringComparison.Ordinal))
                {
                    circuitsLine = line.Trim();
                    break;
                }
            }
            Assert.NotNull(circuitsLine);
            Dictionary<string, string> kv = ParseKvTokens(circuitsLine!, "[bench] circuits:");
            Assert.True(kv.ContainsKey("ckpt_speed_retention"));
            Assert.True(kv.ContainsKey("retention_samples"));
            Assert.True(kv.ContainsKey("retention_sum"));

            long cliSamples = long.Parse(kv["retention_samples"], CultureInfo.InvariantCulture);
            double cliSum = double.Parse(kv["retention_sum"], CultureInfo.InvariantCulture);
            Assert.True(cliSamples >= 0);
            Assert.True(double.IsFinite(cliSum) && cliSum >= 0.0);

            Assert.True(File.Exists(tmpJson));
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(tmpJson));
            JsonElement root = doc.RootElement;
            Assert.Equal("WaypointCircuits", root.GetProperty("stage").GetString());
            Assert.Equal(11, root.GetProperty("stage_id").GetInt32());
            Assert.Equal(2, root.GetProperty("episodes").GetArrayLength());
            Assert.Equal(cliSamples, root.GetProperty("checkpoint_speed_retention_samples").GetInt64());
            double jsonSum = root.GetProperty("checkpoint_speed_retention_sum").GetDouble();
            Assert.Equal(BitConverter.DoubleToInt64Bits(cliSum), BitConverter.DoubleToInt64Bits(jsonSum));
            Assert.True(root.TryGetProperty("checkpoint_speed_retention", out _));
        }
        finally
        {
            if (File.Exists(tmpJson)) File.Delete(tmpJson);
        }
    }

    // =============================================================================================
    // F2 — Precompute immutable submodel collision SAT planes in BspCollisionBuilder.RegisterSubmodels
    // =============================================================================================

    private static void AddBspBox(
        List<BspPlane> planes,
        List<BspBrushSide> sides,
        List<BspBrush> brushes,
        Vector3 mn,
        Vector3 mx)
    {
        int firstSide = sides.Count;
        (Vector3 n, float d)[] faces =
        {
            (new Vector3(1, 0, 0), mx.X), (new Vector3(-1, 0, 0), -mn.X),
            (new Vector3(0, 1, 0), mx.Y), (new Vector3(0, -1, 0), -mn.Y),
            (new Vector3(0, 0, 1), mx.Z), (new Vector3(0, 0, -1), -mn.Z),
        };
        foreach ((Vector3 n, float d) in faces)
        {
            sides.Add(new BspBrushSide(planes.Count, 0, -1));
            planes.Add(new BspPlane(n, d));
        }
        brushes.Add(new BspBrush(firstSide, 6, 0));
    }

    private static void AddSlantedWedge(
        List<BspPlane> planes,
        List<BspBrushSide> sides,
        List<BspBrush> brushes,
        Vector3 mn,
        Vector3 mx)
    {
        // A 7-plane beveled/slanted convex solid whose diagonal normal generates non-trivial edge-cross axes.
        int firstSide = sides.Count;
        Vector3 diag = Vector3.Normalize(new Vector3(1f, 0.5f, 1f));
        float diagDist = Vector3.Dot(diag, new Vector3(mx.X - 12f, mx.Y - 8f, mx.Z - 12f));
        (Vector3 n, float d)[] faces =
        {
            (new Vector3(1, 0, 0), mx.X), (new Vector3(-1, 0, 0), -mn.X),
            (new Vector3(0, 1, 0), mx.Y), (new Vector3(0, -1, 0), -mn.Y),
            (new Vector3(0, 0, 1), mx.Z), (new Vector3(0, 0, -1), -mn.Z),
            (diag, diagDist),
        };
        foreach ((Vector3 n, float d) in faces)
        {
            sides.Add(new BspBrushSide(planes.Count, 0, -1));
            planes.Add(new BspPlane(n, d));
        }
        brushes.Add(new BspBrush(firstSide, faces.Length, 0));
    }

    private static BspData BuildSubmodelTestBsp()
    {
        var planes = new List<BspPlane>();
        var sides = new List<BspBrushSide>();
        var brushes = new List<BspBrush>();

        AddBspBox(planes, sides, brushes, new Vector3(-256, -256, -64), new Vector3(256, 256, 0)); // model 0: world floor
        AddBspBox(planes, sides, brushes, new Vector3(100, -32, 0), new Vector3(164, 32, 64));     // model 1 (*1): box door
        AddSlantedWedge(planes, sides, brushes, new Vector3(200, -48, 0), new Vector3(280, 48, 80)); // model 2 (*2): slanted wedge

        return new BspData
        {
            Planes = planes.ToArray(),
            BrushSides = sides.ToArray(),
            Brushes = brushes.ToArray(),
            Textures = new[] { new BspTexture("common/solid", 0, SuperContents.Solid) },
            Models = new[]
            {
                new BspModel(new Vector3(-256, -256, -64), new Vector3(256, 256, 0), 0, 0, 0, 1),
                new BspModel(new Vector3(100, -32, 0), new Vector3(164, 32, 64), 0, 0, 1, 1),
                new BspModel(new Vector3(200, -48, 0), new Vector3(280, 48, 80), 0, 0, 2, 1),
            },
        };
    }

    [Fact]
    public void Wave13F2_RegisterSubmodels_PrecomputesAabbSatPlanes_WithZeroHotPathAllocations()
    {
        // Warm up JIT for GetAabbSatPlanes() on a throwaway brush outside measurement.
        Brush warmupBrush = Brush.FromBox(new Vector3(-10, -10, -10), new Vector3(10, 10, 10), SuperContents.Solid);
        Assert.NotEmpty(warmupBrush.GetAabbSatPlanes());

        BspData bsp = BuildSubmodelTestBsp();
        BspCollisionBuilder.Result built = BspCollisionBuilder.Build(bsp, options: new BspCollisionOptions
        {
            CompiledBrushesHaveAabbPlanes = false,
            DarkPlacesBrushPoints = true,
            DarkPlacesArithmetic = true,
        });

        // Add a patch-triangle submodel (*3) and an empty decorative submodel (*4).
        Brush? patchTri = DarkPlacesPatchCollision.TriangleBrush(
            new Vector3(0, 0, 0), new Vector3(64, 0, 0), new Vector3(32, 64, 32),
            SuperContents.Solid, surfaceFlags: 0, texture: "common/solid");
        Assert.NotNull(patchTri);

        var allSubmodels = new List<BspCollisionBuilder.Submodel>(built.Submodels)
        {
            new("*3", patchTri!.Mins, patchTri.Maxs, new[] { patchTri }),
            new("*4", Vector3.Zero, Vector3.Zero, Array.Empty<Brush>()),
        };

        // Before RegisterSubmodels: no submodel brush has cached AabbSatPlanes yet.
        foreach (BspCollisionBuilder.Submodel sm in allSubmodels)
        {
            foreach (Brush b in sm.Brushes)
                Assert.Null(b.AabbSatPlanes);
        }

        var services = new EngineServices(built.World);
        BspCollisionBuilder.RegisterSubmodels(allSubmodels, services.ModelsImpl);

        // After RegisterSubmodels: every submodel brush has a non-null, populated AabbSatPlanes table.
        var registeredBrushes = new List<Brush>();
        var precomputedRefs = new List<Brush.AabbSatPlane[]>();
        foreach (BspCollisionBuilder.Submodel sm in allSubmodels)
        {
            Assert.True(services.ModelsImpl.TryGetModel(sm.Name, out ModelService.ModelDef def));
            Assert.NotNull(def.CollisionBrushes);
            Assert.Equal(sm.Brushes.Length, def.CollisionBrushes!.Length);
            foreach (Brush b in def.CollisionBrushes)
            {
                Assert.NotNull(b.AabbSatPlanes);
                Assert.NotEmpty(b.AabbSatPlanes!);
                registeredBrushes.Add(b);
                precomputedRefs.Add(b.AabbSatPlanes!);
            }
        }
        Assert.Equal(3, registeredBrushes.Count);

        // Subsequent GetAabbSatPlanes() calls allocate 0 managed bytes and return the exact cached array.
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        int totalPlanes = 0;
        for (int iter = 0; iter < 64; iter++)
        {
            for (int i = 0; i < registeredBrushes.Count; i++)
            {
                Brush.AabbSatPlane[] planes = registeredBrushes[i].GetAabbSatPlanes();
                totalPlanes += planes.Length;
                if (!ReferenceEquals(planes, precomputedRefs[i]))
                    throw new InvalidOperationException("Expected identical cached AabbSatPlanes reference.");
            }
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(totalPlanes > 0);
        Assert.Equal(0, allocAfter - allocBefore);

        // Idempotency: calling RegisterSubmodels again preserves exact cached arrays.
        BspCollisionBuilder.RegisterSubmodels(allSubmodels, services.ModelsImpl);
        for (int i = 0; i < registeredBrushes.Count; i++)
            Assert.Same(precomputedRefs[i], registeredBrushes[i].AabbSatPlanes);

        // Physics invariance: precomputed planes & SOLID_BSP trace match lazy computation bit-for-bit.
        BspCollisionBuilder.Result lazyBuilt = BspCollisionBuilder.Build(bsp, options: new BspCollisionOptions
        {
            CompiledBrushesHaveAabbPlanes = false,
            DarkPlacesBrushPoints = true,
            DarkPlacesArithmetic = true,
        });
        for (int m = 0; m < built.Submodels.Count; m++)
        {
            Brush preBrush = built.Submodels[m].Brushes[0];
            Brush lazyBrush = lazyBuilt.Submodels[m].Brushes[0];
            Assert.Null(lazyBrush.AabbSatPlanes);

            Brush.AabbSatPlane[] prePlanes = preBrush.GetAabbSatPlanes();
            Brush.AabbSatPlane[] lazyPlanes = lazyBrush.GetAabbSatPlanes();
            Assert.Equal(lazyPlanes.Length, prePlanes.Length);
            for (int p = 0; p < prePlanes.Length; p++)
            {
                Assert.Equal(lazyPlanes[p].NX, prePlanes[p].NX);
                Assert.Equal(lazyPlanes[p].NY, prePlanes[p].NY);
                Assert.Equal(lazyPlanes[p].NZ, prePlanes[p].NZ);
                Assert.Equal(lazyPlanes[p].Dist, prePlanes[p].Dist);
                Assert.Equal(lazyPlanes[p].SurfaceFlags, prePlanes[p].SurfaceFlags);
                Assert.Equal(lazyPlanes[p].Texture, prePlanes[p].Texture);
            }
        }

        // Trace an AABB player hull against registered SOLID_BSP slanted wedge *2; confirm zero allocations
        // during repeated traces once JIT/scratch buffers are warm.
        Entity wedge = services.Entities.Spawn();
        wedge.Solid = Solid.Bsp;
        services.Entities.SetModel(wedge, "*2");
        services.Entities.SetOrigin(wedge, Vector3.Zero);

        var mins = new Vector3(-16, -16, -24);
        var maxs = new Vector3(16, 16, 45);
        var start = new Vector3(150, 0, 32);
        var end = new Vector3(310, 0, 32);

        TraceResult trWarm = services.Trace.Trace(start, mins, maxs, end, MoveFilter.Normal, null);
        Assert.True(trWarm.Fraction < 1f && ReferenceEquals(trWarm.Ent, wedge),
            "trace should hit the registered SOLID_BSP slanted wedge entity");

        long traceAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        TraceResult trRepeat = services.Trace.Trace(start, mins, maxs, end, MoveFilter.Normal, null);
        long traceAllocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, traceAllocAfter - traceAllocBefore);
        Assert.Equal(trWarm.Fraction, trRepeat.Fraction);
        Assert.Equal(trWarm.EndPos, trRepeat.EndPos);
        Assert.Equal(trWarm.PlaneNormal, trRepeat.PlaneNormal);
        Assert.Equal(trWarm.PlaneDist, trRepeat.PlaneDist);
        Assert.Equal(trWarm.DpHitContents, trRepeat.DpHitContents);
    }

    private sealed class SingleSubmodelEnumerable : IEnumerable<BspCollisionBuilder.Submodel>, IEnumerator<BspCollisionBuilder.Submodel>
    {
        private BspCollisionBuilder.Submodel _value;
        private int _state = -1;

        public SingleSubmodelEnumerable(BspCollisionBuilder.Submodel value) => _value = value;

        public BspCollisionBuilder.Submodel Current => _value;
        object System.Collections.IEnumerator.Current => _value;

        public IEnumerator<BspCollisionBuilder.Submodel> GetEnumerator()
        {
            _state = -1;
            return this;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public bool MoveNext()
        {
            if (_state < 0)
            {
                _state = 0;
                return true;
            }
            _state = 1;
            return false;
        }

        public void Reset() => _state = -1;
        public void Dispose() { }
    }

    [Fact]
    public void Wave13F2_RegisterSubmodels_CompactsNullBrushes_AndPreservesNonNullArraysWithZeroExtraAllocation()
    {
        var services = new EngineServices(new CollisionWorld());

        // 1. Mixed array with null entries: strips nulls into a compacted array, precomputes SAT planes,
        // leaves the caller's array untouched, and prevents downstream NREs in GetBrushFlags / Trace.
        Brush bSolid = Brush.FromBox(new Vector3(64, -32, 0), new Vector3(128, 32, 64), SuperContents.Solid);
        Brush bWater = Brush.FromBox(new Vector3(140, -32, 0), new Vector3(204, 32, 64), SuperContents.Water);
        Assert.Null(bSolid.AabbSatPlanes);
        Assert.Null(bWater.AabbSatPlanes);

        Brush[] mixedSource = new Brush[] { null!, bSolid, null!, bWater, null! };
        var mixedSm = new BspCollisionBuilder.Submodel("*mixed", new Vector3(64, -32, 0), new Vector3(204, 32, 64), mixedSource);

        // 2. All-null array: collapses to Array.Empty<Brush>() without allocating a new array.
        Brush[] allNullSource = new Brush[] { null!, null! };
        var allNullSm = new BspCollisionBuilder.Submodel("*allnull", Vector3.Zero, Vector3.Zero, allNullSource);

        // 3. Null Brushes property: collapses to Array.Empty<Brush>().
        var nullPropSm = new BspCollisionBuilder.Submodel("*nullprop", Vector3.Zero, Vector3.Zero, null!);

        // 4. Normal all-non-null array: preserves the exact array reference (zero extra compaction allocation).
        Brush bNorm1 = Brush.FromBox(new Vector3(-64, -16, 0), new Vector3(-32, 16, 32), SuperContents.Solid);
        Brush bNorm2 = Brush.FromBox(new Vector3(-32, -16, 0), new Vector3(0, 16, 32), SuperContents.Solid);
        Assert.Null(bNorm1.AabbSatPlanes);
        Assert.Null(bNorm2.AabbSatPlanes);
        Brush[] normalSource = new[] { bNorm1, bNorm2 };
        var normalSm = new BspCollisionBuilder.Submodel("*normal", new Vector3(-64, -16, 0), new Vector3(0, 16, 32), normalSource);

        BspCollisionBuilder.RegisterSubmodels(new[] { mixedSm, allNullSm, nullPropSm, normalSm }, services.ModelsImpl);

        // Verify *mixed compaction + SAT precomputation + downstream safety.
        Assert.True(services.ModelsImpl.TryGetModel("*mixed", out ModelService.ModelDef mixedDef));
        Assert.NotNull(mixedDef.CollisionBrushes);
        Assert.NotSame(mixedSource, mixedDef.CollisionBrushes);
        Assert.Equal(2, mixedDef.CollisionBrushes!.Length);
        Assert.Same(bSolid, mixedDef.CollisionBrushes[0]);
        Assert.Same(bWater, mixedDef.CollisionBrushes[1]);
        Assert.NotNull(bSolid.AabbSatPlanes);
        Assert.NotEmpty(bSolid.AabbSatPlanes!);
        Assert.NotNull(bWater.AabbSatPlanes);
        Assert.NotEmpty(bWater.AabbSatPlanes!);
        // Caller-owned array was not mutated.
        Assert.Equal(5, mixedSource.Length);
        Assert.Null(mixedSource[0]);
        Assert.Null(mixedSource[2]);
        Assert.Null(mixedSource[4]);

        mixedDef.GetBrushFlags(out bool mixedSlick, out bool mixedLiquid);
        Assert.False(mixedSlick);
        Assert.True(mixedLiquid);

        Entity mixedEnt = services.Entities.Spawn();
        mixedEnt.Solid = Solid.Bsp;
        services.Entities.SetModel(mixedEnt, "*mixed");
        services.Entities.SetOrigin(mixedEnt, Vector3.Zero);
        TraceResult trMixed = services.Trace.Trace(
            new Vector3(0, 0, 32), new Vector3(-16, -16, -16), new Vector3(16, 16, 16),
            new Vector3(120, 0, 32), MoveFilter.Normal, null);
        Assert.True(trMixed.Fraction < 1f && ReferenceEquals(trMixed.Ent, mixedEnt),
            "trace against compacted *mixed SOLID_BSP entity should hit bSolid without NRE");

        // Verify *allnull and *nullprop resolve to Array.Empty<Brush>() and don't NRE in GetBrushFlags.
        Assert.True(services.ModelsImpl.TryGetModel("*allnull", out ModelService.ModelDef allNullDef));
        Assert.Same(Array.Empty<Brush>(), allNullDef.CollisionBrushes);
        allNullDef.GetBrushFlags(out bool allNullSlick, out bool allNullLiquid);
        Assert.False(allNullSlick);
        Assert.False(allNullLiquid);

        Assert.True(services.ModelsImpl.TryGetModel("*nullprop", out ModelService.ModelDef nullPropDef));
        Assert.Same(Array.Empty<Brush>(), nullPropDef.CollisionBrushes);
        nullPropDef.GetBrushFlags(out bool nullPropSlick, out bool nullPropLiquid);
        Assert.False(nullPropSlick);
        Assert.False(nullPropLiquid);

        // Verify *normal preserves exact Brush[] reference, precomputes SAT planes, and allocates 0 bytes
        // on the non-null registration path once the ModelDef and cached SAT planes exist.
        Assert.True(services.ModelsImpl.TryGetModel("*normal", out ModelService.ModelDef normalDef));
        Assert.Same(normalSource, normalDef.CollisionBrushes);
        Assert.NotNull(bNorm1.AabbSatPlanes);
        Assert.NotEmpty(bNorm1.AabbSatPlanes!);
        Assert.NotNull(bNorm2.AabbSatPlanes);
        Assert.NotEmpty(bNorm2.AabbSatPlanes!);

        var reusableSeq = new SingleSubmodelEnumerable(normalSm);
        // Warm up JIT for RegisterSubmodels on SingleSubmodelEnumerable before measuring allocations.
        BspCollisionBuilder.RegisterSubmodels(reusableSeq, services.ModelsImpl);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        BspCollisionBuilder.RegisterSubmodels(reusableSeq, services.ModelsImpl);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, allocAfter - allocBefore);
        Assert.Same(normalSource, normalDef.CollisionBrushes);
    }
}
