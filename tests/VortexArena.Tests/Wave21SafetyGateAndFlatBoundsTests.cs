using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.NeuralHost;
using VortexArena.Server;
using VortexArena.Server.Bot.Neural;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

/// <summary>
/// Wave 21A VortexArena C# fix tests covering:
/// - W21-A1: Real-map-only <see cref="TrainingEnv.IsSafetyVerifierActive"/> gating (strictly active ONLY on
///   real-map traversal/combat/CTF/circuit stages S6, S9, S10, S11 during live training with
///   <c>bot_neural_safety_verifier=1</c>; strictly OFF on S1, S2, S3, S4, S5, S7, S8, S12, in <c>BenchMode</c>,
///   and under <see cref="TrainingEnv.SetEvalPolicy"/>), while preserving <c>S1/S2</c> SpeedDrill
///   <see cref="TrainingEnv.TrainSupFlagSpeedJumpOpp"/> supervision.
/// - W21-A2: <see cref="CourseGenerator.Stage.Flat"/> goal bounds guarantee across 300+ seeds (including exact
///   reproducer seeds and SpeedDrill seeds), ensuring every target stays strictly inside the walkable room
///   interior with full wall margin, minimum separation from spawn, unobstructed hull clearance, and navfield reachability.
/// </summary>
[Collection("GlobalState")]
public sealed class Wave21SafetyGateAndFlatBoundsTests
{
    private readonly ITestOutputHelper _out;

    public Wave21SafetyGateAndFlatBoundsTests(ITestOutputHelper output) => _out = output;

    private static void ResetWave21Cvars()
    {
        string[] names =
        {
            "bot_neural_safety_verifier",
            "bot_neural_train_supervision",
            "bot_neural_speed_drills",
            "bot_neural_pro_strafe",
            "bot_neural_traversal_gaze",
            "bot_neural_auto_reset",
        };
        foreach (string n in names)
        {
            TrainingEnv.ExtraCvars.Remove(n);
            if (Api.Services is not null)
                Cvars.Set(n, n == "bot_neural_auto_reset" ? "1" : "0");
        }
    }

    // =============================================================================================
    // W21-A1: Real-Map-Only IsSafetyVerifierActive Gate & S1/S2 SpeedDrill Supervision Preservation
    // =============================================================================================

    [Fact]
    public void W21A1_IsSafetyVerifierActive_StrictlyRealMapStagesOnly_AndZeroTrickJumpsPoisoning()
    {
        ResetWave21Cvars();
        try
        {
            TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_train_supervision"] = "1";

            // (a) Generated / early / SpeedDrill / S12 stages MUST have IsSafetyVerifierActive == false.
            CourseGenerator.Stage[] excludedStages =
            {
                CourseGenerator.Stage.Flat,
                CourseGenerator.Stage.Corridor,
                CourseGenerator.Stage.Terrain,
                CourseGenerator.Stage.Furniture,
                CourseGenerator.Stage.WeaponGaps,
                CourseGenerator.Stage.Transits,
                CourseGenerator.Stage.TrickJumps,
                CourseGenerator.Stage.ArrivalHold,
            };
            foreach (CourseGenerator.Stage stage in excludedStages)
            {
                Assert.False(TrainingEnv.StageSupportsSafetyVerifier(stage),
                    $"StageSupportsSafetyVerifier({stage}) MUST be false");

                var env = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = stage,
                    Seed = 2101,
                    BenchMode = false,
                    TraceFan = false,
                });
                Assert.False(env.IsSafetyVerifierActive,
                    $"IsSafetyVerifierActive MUST be false on {stage} even when bot_neural_safety_verifier=1");

                // Also verify with speed drills explicitly enabled on S1/S2.
                if (stage is CourseGenerator.Stage.Flat or CourseGenerator.Stage.Corridor)
                {
                    TrainingEnv.ExtraCvars["bot_neural_speed_drills"] = "1";
                    Assert.False(env.IsSafetyVerifierActive,
                        $"IsSafetyVerifierActive MUST be false on {stage} speed drill");
                    TrainingEnv.ExtraCvars.Remove("bot_neural_speed_drills");
                }
            }

            // (b) Real-map traversal/combat/CTF/circuit stages (S6, S9, S10, S11) MUST have
            //     IsSafetyVerifierActive == true during training with cvar=1, and false in BenchMode,
            //     with SetEvalPolicy, or when cvar=0.
            CourseGenerator.Stage[] activeStages =
            {
                CourseGenerator.Stage.RealMaps,
                CourseGenerator.Stage.CombatTraversal,
                CourseGenerator.Stage.RealCtf,
                CourseGenerator.Stage.WaypointCircuits,
            };
            PolicyNetwork dummyEval = PolicyNetwork.CreateUntrained(TrainingEnv.ObservationSize, ActionSpace.Size);
            foreach (CourseGenerator.Stage stage in activeStages)
            {
                Assert.True(TrainingEnv.StageSupportsSafetyVerifier(stage),
                    $"StageSupportsSafetyVerifier({stage}) MUST be true");

                var envTrain = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = stage,
                    Seed = 2102,
                    BenchMode = false,
                    TraceFan = false,
                });
                Assert.True(envTrain.IsSafetyVerifierActive,
                    $"IsSafetyVerifierActive MUST be true on {stage} when training with bot_neural_safety_verifier=1");

                envTrain.SetEvalPolicy(dummyEval);
                Assert.False(envTrain.IsSafetyVerifierActive,
                    $"SetEvalPolicy MUST suppress IsSafetyVerifierActive on {stage}");
                envTrain.SetEvalPolicy(null);
                Assert.True(envTrain.IsSafetyVerifierActive);

                var envBench = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = stage,
                    Seed = 2102,
                    BenchMode = true,
                    TraceFan = false,
                });
                Assert.False(envBench.IsSafetyVerifierActive,
                    $"BenchMode MUST suppress IsSafetyVerifierActive on {stage}");

                TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "0";
                Assert.False(envTrain.IsSafetyVerifierActive,
                    $"bot_neural_safety_verifier=0 MUST suppress IsSafetyVerifierActive on {stage}");
                TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "1";
            }

            // (c) Live Stage 8 TrickJumps training run walking straight off the platform edge into the lethal pit:
            //     ZERO NeuralSafetyVerifier instantiation/calls, ZERO SafetyVerifierPenalty, ZERO
            //     TrainSupFlagHazardCorrValid / TrainSupFlagHazardCorrJump, ZERO LastTrainSupSafeMask!
            {
                var envS8 = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 2,
                    Stage = CourseGenerator.Stage.TrickJumps,
                    Seed = 2108,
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
                    envS8.Reset(obs);
                    Assert.False(envS8.IsSafetyVerifierActive);
                    Assert.Null(envS8.SafetyVerifier);

                    int deathsObserved = 0;
                    for (int step = 0; step < 120; step++)
                    {
                        // Agent 0: strafe right off the platform into the pit; Agent 1: run forward + jump off gap!
                        act[0] = 3f;
                        act[1] = 0f;
                        act[ActionEncoding.Size + 0] = 1f;
                        act[ActionEncoding.Size + 1] = (step % 4 == 0) ? 1f : 0f;

                        envS8.Step(act, obs, rew, done, trunc);
                        envS8.CopyTrainSupervision(flagsOut, moveOut, maskOut);
                        int written = Program.WriteStepResultSupervisionTrailer(envS8, trailerBuf);
                        Assert.Equal(16, written);

                        for (int a = 0; a < 2; a++)
                        {
                            Assert.Equal(0f, envS8.AgentSafetyVerifierPenalty(a));
                            Assert.Equal(0, flagsOut[a] & TrainingEnv.TrainSupFlagHazardCorrValid);
                            Assert.Equal(0, flagsOut[a] & TrainingEnv.TrainSupFlagHazardCorrJump);
                            Assert.Equal((byte)0, moveOut[a]);
                            Assert.Equal(0u, maskOut[a]);
                            Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(trailerBuf.AsSpan(8 + 4 * a, 4)));
                            if (done[a] != 0)
                                deathsObserved++;
                        }
                    }

                    Assert.True(deathsObserved >= 1, "expected at least one TrickJumps pit death while walking/jumping off edge");
                    Assert.Null(envS8.SafetyVerifier);
                    _out.WriteLine($"W21-A1 S8 TrickJumps verified: {deathsObserved} edge deaths, SafetyVerifier=null, 0 hazard labels, 0 penalties");
                }
                finally
                {
                    envS8.Shutdown();
                }
            }

            // (d) Dynamic SetStage transition S6 RealMaps -> S8 TrickJumps:
            //     Verifier runs and catches lethal hazard on S6, then after SetStage(TrickJumps) + Reset(),
            //     IsSafetyVerifierActive flips false and SafetyVerifier.Checks NEVER increments again!
            {
                var envSwitch = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = CourseGenerator.Stage.RealMaps,
                    Seed = 2106,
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
                try
                {
                    envSwitch.Reset(obs);
                    Assert.True(envSwitch.IsSafetyVerifierActive);

                    Player p = envSwitch.AgentPlayer(0);
                    Vector3 fwd = envSwitch.AgentTarget(0) - p.Origin;
                    fwd.Z = 0f;
                    fwd = fwd.LengthSquared() > 1f ? Vector3.Normalize(fwd) : Vector3.UnitX;

                    float edgeDist = 44f / MathF.Max(MathF.Abs(fwd.X), MathF.Abs(fwd.Y)) + 8f;
                    Entity hurt = Api.Entities.Spawn();
                    hurt.ClassName = "trigger_hurt";
                    hurt.Dmg = 10000f;
                    hurt.Solid = Solid.Trigger;
                    hurt.Touch = (self, other) =>
                    {
                        if (other is Player pl && !pl.IsDead && pl.Health > 0f)
                            Combat.Damage(pl, self, self, 10000f, DeathTypes.Void, pl.Origin, Vector3.Zero);
                    };
                    Api.Entities.SetOrigin(hurt, p.Origin + fwd * edgeDist);
                    Api.Entities.SetSize(hurt, new Vector3(-28f, -28f, -32f), new Vector3(28f, 28f, 96f));
                    envSwitch.World!.Bots.Neural!.Features!.Build(
                        envSwitch.World.Services.EntityTable.All, envSwitch.World.Warpzones.Zones);

                    p.Velocity = fwd * 360f;
                    p.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                    act[0] = 1f;
                    act[1] = 0f;
                    envSwitch.Step(act, obs, rew, done, trunc);
                    envSwitch.CopyTrainSupervision(flagsOut, moveOut, maskOut);

                    Assert.NotNull(envSwitch.SafetyVerifier);
                    long checksAfterS6 = envSwitch.SafetyVerifier!.VerificationsRun;
                    Assert.True(checksAfterS6 >= 1);
                    Assert.NotEqual(0, flagsOut[0] & TrainingEnv.TrainSupFlagHazardCorrValid);
                    Assert.NotEqual(0u, maskOut[0]);

                    // Switch to Stage 8 TrickJumps: verifier must stay strictly silent!
                    envSwitch.SetStage(CourseGenerator.Stage.TrickJumps);
                    Assert.False(envSwitch.IsSafetyVerifierActive);
                    envSwitch.Reset(obs);
                    for (int step = 0; step < 60; step++)
                    {
                        act[0] = 3f; // strafe right off the TrickJumps platform
                        act[1] = 0f;
                        envSwitch.Step(act, obs, rew, done, trunc);
                        envSwitch.CopyTrainSupervision(flagsOut, moveOut, maskOut);
                        Assert.Equal(0f, envSwitch.AgentSafetyVerifierPenalty(0));
                        Assert.Equal(0, flagsOut[0] & TrainingEnv.TrainSupFlagHazardCorrValid);
                        Assert.Equal(0u, maskOut[0]);
                        if (done[0] != 0) break;
                    }
                    Assert.Equal(checksAfterS6, envSwitch.SafetyVerifier!.VerificationsRun);
                }
                finally
                {
                    envSwitch.Shutdown();
                }
            }
        }
        finally
        {
            ResetWave21Cvars();
        }
    }

    [Fact]
    public void W21A1_SpeedDrills_EmitSpeedJumpOpp_WithSafetyVerifierDisabled_EvenWhenSafetyCvarIsOn()
    {
        ResetWave21Cvars();
        try
        {
            int gentleBendSeed = 2111;
            while (new Random(gentleBendSeed * 7919 + 1).Next(2) != 1)
                gentleBendSeed++;

            foreach (CourseGenerator.Stage stage in new[] { CourseGenerator.Stage.Flat, CourseGenerator.Stage.Corridor })
            {
                ResetWave21Cvars();
                TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "1";
                TrainingEnv.ExtraCvars["bot_neural_train_supervision"] = "1";
                TrainingEnv.ExtraCvars["bot_neural_speed_drills"] = "1";
                TrainingEnv.ExtraCvars["bot_neural_pro_strafe"] = "1";
                TrainingEnv.ExtraCvars["bot_neural_traversal_gaze"] = "1";

                int seed = stage == CourseGenerator.Stage.Flat ? 2110 : gentleBendSeed;
                var env = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = stage,
                    Seed = seed,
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
                try
                {
                    env.Reset(obs);
                    Assert.False(env.IsSafetyVerifierActive,
                        $"{stage} SpeedDrill MUST keep IsSafetyVerifierActive == false even when bot_neural_safety_verifier=1");
                    Assert.True(env.TrainSupervisionActive);
                    Assert.Null(env.SafetyVerifier);

                    int speedOppCount = 0;
                    for (int step = 0; step < 160; step++)
                    {
                        Player p = env.AgentPlayer(0);
                        bool inWindow = p.OnGround
                            || (obs[NeuralObservation.OffLanding + 0] >= 0.99f
                                && obs[NeuralObservation.OffLanding + 1] <= 0.0625f);
                        act[0] = 1f;
                        act[1] = inWindow ? 1f : 0f;

                        env.Step(act, obs, rew, done, trunc);
                        env.CopyTrainSupervision(flagsOut, moveOut, maskOut);

                        if ((flagsOut[0] & TrainingEnv.TrainSupFlagSpeedJumpOpp) != 0)
                            speedOppCount++;

                        Assert.Equal(0, flagsOut[0] & TrainingEnv.TrainSupFlagHazardCorrValid);
                        Assert.Equal(0, flagsOut[0] & TrainingEnv.TrainSupFlagHazardCorrJump);
                        Assert.Equal(0u, maskOut[0]);
                        Assert.Equal(0f, env.AgentSafetyVerifierPenalty(0));

                        if (done[0] != 0 || trunc[0] != 0)
                            break;
                    }

                    Assert.True(speedOppCount >= 5,
                        $"{stage} SpeedDrill MUST continue emitting TrainSupFlagSpeedJumpOpp rows (got {speedOppCount})");
                    Assert.Null(env.SafetyVerifier);
                    _out.WriteLine($"W21-A1 {stage} SpeedDrill verified: speedOpp={speedOppCount}, SafetyVerifier=null, 0 hazard labels");
                }
                finally
                {
                    env.Shutdown();
                }
            }
        }
        finally
        {
            ResetWave21Cvars();
        }
    }

    // =============================================================================================
    // W21-A2: CourseGenerator.Flat Room-Bounds & Reachability Guarantee (300+ Seeds + SpeedDrills)
    // =============================================================================================

    [Fact]
    public void W21A2_CourseGenerator_Flat_AlwaysInBoundsWithWallMarginAndReachable_NormalAndSpeedDrill()
    {
        const float wallThickness = 32f;
        const float expectedFlatMargin = 96f;
        const float expectedSpeedDrillMargin = 192f;
        const float eps = 1e-3f;

        // Include 300 sequential seeds PLUS the exact Astra reproducer seeds (seed 777 ep 29, seed 1777 eps 12 & 36).
        var normalSeeds = new List<int>(310)
        {
            777 * 7919 + 29,
            1777 * 7919 + 12,
            1777 * 7919 + 36,
            777,
            1777,
        };
        for (int s = 0; s < 300; s++)
            normalSeeds.Add(s);

        int fallbackExercised = 0;
        int navVerifiedCount = 0;

        foreach (int seed in normalSeeds)
        {
            CourseGenerator.Course c = CourseGenerator.Generate(CourseGenerator.Stage.Flat, seed);

            // Detect whether this seed hit the < 512 qu push-out fallback by peeking at the same RNG draws.
            var peekRng = new Random(seed);
            float peekHalf = 768f + (float)peekRng.NextDouble() * 1024f;
            float peekInner = peekHalf - expectedFlatMargin;
            float sx = (float)(-peekInner + peekRng.NextDouble() * (2f * peekInner));
            float sy = (float)(-peekInner + peekRng.NextDouble() * (2f * peekInner));
            float tx = (float)(-peekInner + peekRng.NextDouble() * (2f * peekInner));
            float ty = (float)(-peekInner + peekRng.NextDouble() * (2f * peekInner));
            if (MathF.Sqrt((tx - sx) * (tx - sx) + (ty - sy) * (ty - sy)) < 512f)
                fallbackExercised++;

            // Perimeter walls sit immediately outside [-half, +half] with thickness 32 qu.
            float interiorMinX = c.World.WorldMins.X + wallThickness;
            float interiorMaxX = c.World.WorldMaxs.X - wallThickness;
            float interiorMinY = c.World.WorldMins.Y + wallThickness;
            float interiorMaxY = c.World.WorldMaxs.Y - wallThickness;

            Assert.InRange(c.Spawn.X, interiorMinX + expectedFlatMargin - eps, interiorMaxX - expectedFlatMargin + eps);
            Assert.InRange(c.Spawn.Y, interiorMinY + expectedFlatMargin - eps, interiorMaxY - expectedFlatMargin + eps);
            Assert.InRange(c.Target.X, interiorMinX + expectedFlatMargin - eps, interiorMaxX - expectedFlatMargin + eps);
            Assert.InRange(c.Target.Y, interiorMinY + expectedFlatMargin - eps, interiorMaxY - expectedFlatMargin + eps);

            float spanDist = (c.Target - c.Spawn).Length();
            Assert.True(spanDist >= 512f - eps,
                $"Flat seed={seed}: Target too close to Spawn ({spanDist:F1} qu < 512 qu)");

            // Verify player hull at Target is strictly clear of walls, stands on solid floor, and has unobstructed LOS from Spawn.
            var trace = new TraceService(c.World);
            TraceResult hullAtTarget = trace.Trace(
                c.Target, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, c.Target, MoveFilter.WorldOnly, ignore: null);
            Assert.False(hullAtTarget.StartSolid || hullAtTarget.AllSolid,
                $"Flat seed={seed}: Target {c.Target} overlaps solid geometry");

            TraceResult floorBelowTarget = trace.Trace(
                c.Target + new Vector3(0f, 0f, 8f), SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                c.Target - new Vector3(0f, 0f, 64f), MoveFilter.WorldOnly, ignore: null);
            Assert.False(floorBelowTarget.StartSolid || floorBelowTarget.AllSolid);
            Assert.True(floorBelowTarget.Fraction < 1f && floorBelowTarget.PlaneNormal.Z > 0.7f,
                $"Flat seed={seed}: Target {c.Target} lacks standable floor below");

            TraceResult pathCheck = trace.Trace(
                c.Spawn, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, c.Target, MoveFilter.WorldOnly, ignore: null);
            Assert.False(pathCheck.StartSolid || pathCheck.AllSolid);
            Assert.Equal(1f, pathCheck.Fraction);

            // Bake NavField & verify geodesic reachability on the 3 Astra reproducer seeds plus every 30th seed.
            if (seed == 777 * 7919 + 29 || seed == 1777 * 7919 + 12 || seed == 1777 * 7919 + 36 || (seed >= 0 && seed < 300 && seed % 30 == 0))
            {
                NavField field = NavFieldBaker.Bake(c.World, $"w21_flat_{seed}", NavFieldIo.GeometryHash(c.World));
                NavDistanceField distField = NavDistanceField.Build(field, c.Target);
                Assert.True(distField.IsReachable(c.Spawn),
                    $"Flat seed={seed}: Target {c.Target} MUST be NavField-reachable from Spawn {c.Spawn}");
                navVerifiedCount++;
            }
        }

        Assert.True(fallbackExercised >= 15,
            $"expected >= 15 Flat seeds to exercise the <512 qu fallback branch, saw {fallbackExercised}");
        Assert.True(navVerifiedCount >= 13);

        // Also verify 200+ seeds of SpeedDrill(Flat) stay strictly inside room bounds with full wall margin & clear hull path.
        for (int seed = 0; seed < 200; seed++)
        {
            CourseGenerator.Course drill = CourseGenerator.GenerateSpeedDrill(CourseGenerator.Stage.Flat, seed);
            Assert.True(drill.IsSpeedDrill);

            float interiorMinX = drill.World.WorldMins.X + wallThickness;
            float interiorMaxX = drill.World.WorldMaxs.X - wallThickness;
            float interiorMinY = drill.World.WorldMins.Y + wallThickness;
            float interiorMaxY = drill.World.WorldMaxs.Y - wallThickness;

            Assert.InRange(drill.Spawn.X, interiorMinX + expectedSpeedDrillMargin - eps, interiorMaxX - expectedSpeedDrillMargin + eps);
            Assert.InRange(drill.Spawn.Y, interiorMinY + expectedSpeedDrillMargin - eps, interiorMaxY - expectedSpeedDrillMargin + eps);
            Assert.InRange(drill.Target.X, interiorMinX + expectedSpeedDrillMargin - eps, interiorMaxX - expectedSpeedDrillMargin + eps);
            Assert.InRange(drill.Target.Y, interiorMinY + expectedSpeedDrillMargin - eps, interiorMaxY - expectedSpeedDrillMargin + eps);
            Assert.True((drill.Target - drill.Spawn).Length() >= 5000f);

            var drillTrace = new TraceService(drill.World);
            TraceResult hullAtTarget = drillTrace.Trace(
                drill.Target, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, drill.Target, MoveFilter.WorldOnly, ignore: null);
            Assert.False(hullAtTarget.StartSolid || hullAtTarget.AllSolid);

            TraceResult pathCheck = drillTrace.Trace(
                drill.Spawn, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, drill.Target, MoveFilter.WorldOnly, ignore: null);
            Assert.False(pathCheck.StartSolid || pathCheck.AllSolid);
            Assert.Equal(1f, pathCheck.Fraction);
        }

        _out.WriteLine($"W21-A2 verified: {normalSeeds.Count} normal Flat seeds ({fallbackExercised} hit push-out fallback, {navVerifiedCount} NavField-verified) + 200 SpeedDrill(Flat) seeds all strictly in bounds & reachable");
    }
}
