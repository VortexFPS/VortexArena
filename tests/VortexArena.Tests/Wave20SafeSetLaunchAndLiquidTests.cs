using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.NeuralHost;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

/// <summary>
/// Wave 20 VortexArena C# Upgrade Package tests covering:
/// - W20-F1: Action-independent 18-bit safe-set corrective supervision (<see cref="SafetyVerificationResult.SafeActionMask"/>),
///   near-touchdown airborne safety verification, and <c>SUP2</c> StepResult supervision trailer.
/// - W20-F2: Narrow high-speed (&gt; 560 qu/s) <see cref="TraversalOwnerMode.MovementWeapon"/> unsafe-hop emergency
///   veto (zero extra raycasts, 0 B allocs, preserves weapon fire &amp; speed drills, clears repeat-tick jump latch).
/// - W20-F3: Flat 2D XY liquid spatial grid index in <see cref="CollisionWorld.PointLiquidContents"/> with 100%
///   bit-exact parity against linear scan, 0 B hot-path allocations, invalidation on mutation, and speedup.
/// </summary>
[Collection("GlobalState")]
public sealed class Wave20SafeSetLaunchAndLiquidTests
{
    private readonly ITestOutputHelper _out;

    public Wave20SafeSetLaunchAndLiquidTests(ITestOutputHelper output) => _out = output;

    private static void ResetWave20Cvars()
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
            "bot_neural_mw_hop_veto_speed",
        };
        foreach (string n in names)
        {
            TrainingEnv.ExtraCvars.Remove(n);
            if (Api.Services is not null)
                Cvars.Set(n, n == "bot_neural_auto_reset" ? "1" : (n == "bot_neural_mw_hop_veto_speed" ? "320" : "0"));
        }
    }

    private sealed class ScratchInput : IMovementInput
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

    private static Entity CloneBotForPhysicsCheck(Player bot) => new()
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

    private static void AssertActionSurvivesPhysics(
        Player bot,
        byte moveIdx,
        bool jump,
        Vector3 refFrame,
        MapFeatures? features,
        float maxSpeed,
        float worldMinsZ)
    {
        var phys = new PlayerPhysics();
        Entity ent = CloneBotForPhysicsCheck(bot);
        (float qf, float qr) = ActionSpace.MoveComponents(moveIdx);
        var act = new NeuralAction { MoveForward = qf, MoveRight = qr, Jump = jump, WeaponSelect = -1 };
        Vector3 curView = new(Math.Clamp(bot.ViewAngles.X, -90f, 90f),
            bot.ViewAngles.Y - MathF.Floor(bot.ViewAngles.Y / 360f) * 360f, 0f);
        Vector3 moveVals = ActionSpace.ToMoveValues(in act, refFrame, curView.Y, maxSpeed);

        int jumpHoldTicks = !bot.OnGround ? 13 : NeuralSafetyVerifier.TicksPerDecision;
        int horizon = NeuralSafetyVerifier.ShortForecastTicks;
        bool wentAirborne = false;
        int supported = 0;

        var inp = new ScratchInput { ViewAngles = curView, MoveValues = moveVals };
        for (int t = 0; t < horizon; t++)
        {
            inp.ButtonJump = jump && t < jumpHoldTicks;
            Vector3 prevOrg = ent.Origin;
            phys.Move(ent, inp);
            Vector3 curOrg = ent.Origin;

            Assert.True(curOrg.Z >= worldMinsZ - 64f,
                $"safe-mask bit (move={moveIdx}, jump={jump}) fell into void at tick {t}");
            if (features is not null)
            {
                Assert.False(
                    features.OverlapsHurtBox(curOrg + ent.Mins, curOrg + ent.Maxs)
                    || features.SweptHullOverlapsHurt(prevOrg, curOrg, ent.Mins, ent.Maxs),
                    $"safe-mask bit (move={moveIdx}, jump={jump}) hit trigger_hurt at tick {t}");
            }

            if (ent.OnGround)
            {
                supported++;
                if (wentAirborne && supported == 1 && t + NeuralSafetyVerifier.MinSafeSupportedTicks > horizon)
                    horizon = Math.Min(NeuralSafetyVerifier.ExtendedForecastTicks + NeuralSafetyVerifier.MinSafeSupportedTicks,
                        t + NeuralSafetyVerifier.MinSafeSupportedTicks);
                if (supported >= NeuralSafetyVerifier.MinSafeSupportedTicks && t >= NeuralSafetyVerifier.ShortForecastTicks - 1)
                    return;
            }
            else
            {
                supported = 0;
                if (!wentAirborne)
                {
                    wentAirborne = true;
                    horizon = NeuralSafetyVerifier.ExtendedForecastTicks;
                }
            }
        }

        Assert.True(supported >= NeuralSafetyVerifier.MinSafeSupportedTicks,
            $"safe-mask bit (move={moveIdx}, jump={jump}) ended with only {supported} grounded ticks");
    }

    // =============================================================================================
    // Track W20-F1: Action-Independent 18-Bit Safe-Set Mask, Near-Touchdown Airborne, & SUP2 Trailer
    // =============================================================================================

    [Fact]
    public void W20F1_SafetyVerifier_18BitSafeMask_IsActionIndependent_AndCoversNearTouchdown()
    {
        // Arena: high platform X in [-256, 64], Y in [-192, 192], Z = 0; open abyss past X > 64 with lethal trigger_hurt pit.
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(64f, 192f, 0f), SuperContents.Solid));
        col.BuildGrid();

        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-128f, 0f, 24f)),
            new("trigger_hurt", new Vector3(320f, 0f, -176f))
            {
                Fields = { ["mins"] = "-256 -256 -80", ["maxs"] = "256 256 80", ["dmg"] = "10000" },
            },
        });
        gw.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w20f1_edge", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(-192f, 0f, 24f));

            Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w20f1").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(24f, 0f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(380f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            gw.ServerServices.ServerEntities.LinkPlayer(bot);

            var obs = new float[NeuralObservation.Size];
            obs[NeuralObservation.OffContext + 28] = 1f;
            Vector3 refFrame = Vector3.UnitX;

            var verifier = new NeuralSafetyVerifier();

            // (a) Sweep ALL 18 discrete chosenActions (and two distinct yaw deltas!) on the identical physical state.
            // Every failing chosenAction MUST emit the EXACT SAME SafeActionMask, CorrectiveMove, CorrectiveJump,
            // and BestAlternative (0 action-dependent label flips!).
            int failingCount = 0;
            uint expectedMask = 0u;
            byte expectedMove = 0;
            bool expectedJump = false;
            SafetyAlternativeKind expectedAlt = SafetyAlternativeKind.None;

            float[] yawDeltas = { 0f, 14f, -18f };
            foreach (float yawDelta in yawDeltas)
            {
                for (int j = 0; j < 2; j++)
                {
                    bool cj = j != 0;
                    for (int m = 0; m < ActionSpace.MoveCount; m++)
                    {
                        (float mf, float mr) = ActionSpace.MoveComponents((byte)m);
                        var chosen = new NeuralAction
                        {
                            MoveForward = mf,
                            MoveRight = mr,
                            Jump = cj,
                            YawDelta = yawDelta,
                            WeaponSelect = -1,
                        };
                        SafetyVerificationResult res = verifier.Evaluate(
                            bot, in chosen, refFrame, obs, field, route, features,
                            gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);

                        Assert.True(res.Evaluated);
                        if (!res.ChosenUnsafe) continue;

                        failingCount++;
                        Assert.True(res.SafeAlternativeFound);
                        Assert.NotEqual(0u, res.SafeActionMask);
                        Assert.Equal(0u, res.SafeActionMask & ~NeuralSafetyVerifier.FullSafeActionMask);
                        int corrBit = (res.CorrectiveJump ? ActionSpace.MoveCount : 0) + res.CorrectiveMove;
                        Assert.NotEqual(0u, res.SafeActionMask & (1u << corrBit));

                        if (failingCount == 1)
                        {
                            expectedMask = res.SafeActionMask;
                            expectedMove = res.CorrectiveMove;
                            expectedJump = res.CorrectiveJump;
                            expectedAlt = res.BestAlternative;
                        }
                        else
                        {
                            Assert.Equal(expectedMask, res.SafeActionMask);
                            Assert.Equal(expectedMove, res.CorrectiveMove);
                            Assert.Equal(expectedJump, res.CorrectiveJump);
                            Assert.Equal(expectedAlt, res.BestAlternative);
                        }
                    }
                }
            }

            Assert.True(failingCount >= 6, $"expected multiple failing chosenActions on cliff edge, saw {failingCount}");

            // (b) Every set bit in SafeActionMask MUST survive real physics!
            int safeBitCount = 0;
            for (int bit = 0; bit < NeuralSafetyVerifier.SafeActionCount; bit++)
            {
                if ((expectedMask & (1u << bit)) == 0u) continue;
                safeBitCount++;
                bool bitJump = bit >= ActionSpace.MoveCount;
                byte bitMove = (byte)(bit % ActionSpace.MoveCount);
                AssertActionSurvivesPhysics(bot, bitMove, bitJump, refFrame, features, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z);
            }
            Assert.True(safeBitCount >= 2, $"expected multiple safe discrete actions in mask, got {safeBitCount}");
            _out.WriteLine($"W20-F1 grounded edge: {failingCount} failing actions tested across 3 yaw deltas -> 0 flips, mask=0x{expectedMask:x5} ({safeBitCount} safe bits), best=(move={expectedMove}, jump={expectedJump}, alt={expectedAlt})");

            // (c) Near-touchdown airborne bot (!OnGround, obs[576]=1.0, obs[577]=0.0625) approaching cliff:
            //     - High-airborne (obs[577]=0.25 or obs[576]=0.0) MUST be skipped.
            //     - Near-touchdown airborne with unsafe latched jump MUST be caught with non-zero action-independent SafeActionMask.
            bot.Flags &= ~EntFlags.OnGround;
            bot.GroundEntity = null;
            bot.Origin = new Vector3(12f, 0f, 34f); // ~10 qu above floor Z=0 (feet at Z=10), touching down in ~3 ticks at vz=-140!
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(360f, 0f, -140f);
            gw.ServerServices.ServerEntities.LinkPlayer(bot);

            var airObsSkippedTime = new float[NeuralObservation.Size];
            airObsSkippedTime[NeuralObservation.OffLanding + 0] = 1.0f;
            airObsSkippedTime[NeuralObservation.OffLanding + 1] = 0.25f; // > 0.125s -> skip!
            airObsSkippedTime[NeuralObservation.OffContext + 28] = 1.0f;
            var airFatalJump = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = true, WeaponSelect = -1 };
            SafetyVerificationResult skippedHigh = verifier.Evaluate(
                bot, in airFatalJump, refFrame, airObsSkippedTime, field, route, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
            Assert.False(skippedHigh.Evaluated, "airborne bot with touchdown time > 0.125 s MUST be skipped");

            var airObsSkippedUnsafeLand = new float[NeuralObservation.Size];
            airObsSkippedUnsafeLand[NeuralObservation.OffLanding + 0] = 0.0f; // < 0.5f -> skip!
            airObsSkippedUnsafeLand[NeuralObservation.OffLanding + 1] = 0.0625f;
            airObsSkippedUnsafeLand[NeuralObservation.OffContext + 28] = 1.0f;
            SafetyVerificationResult skippedNoFloor = verifier.Evaluate(
                bot, in airFatalJump, refFrame, airObsSkippedUnsafeLand, field, route, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
            Assert.False(skippedNoFloor.Evaluated, "airborne bot without safe touchdown (obs[576] < 0.5) MUST be skipped");

            var airObsNearTouchdown = new float[NeuralObservation.Size];
            airObsNearTouchdown[NeuralObservation.OffLanding + 0] = 1.0f;
            airObsNearTouchdown[NeuralObservation.OffLanding + 1] = 0.0625f;
            airObsNearTouchdown[NeuralObservation.OffLanding + 26] = 1.0f; // safe forward clearance so cliff probe handles edge cleanly!

            SafetyVerificationResult airRes = verifier.Evaluate(
                bot, in airFatalJump, refFrame, airObsNearTouchdown, field, route, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
            Assert.True(airRes.Evaluated, "near-touchdown airborne bot (obs[576]=1.0, obs[577]=0.0625) MUST be evaluated");
            Assert.True(airRes.ChosenUnsafe, "near-touchdown airborne latched jump into pit MUST be flagged UnsafeLethal");
            Assert.True(airRes.SafeAlternativeFound);
            Assert.NotEqual(0u, airRes.SafeActionMask);
            Assert.Equal(0u, airRes.SafeActionMask & ~NeuralSafetyVerifier.FullSafeActionMask);

            // Verify every set bit in the near-touchdown airborne SafeActionMask survives physics!
            int airSafeBits = 0;
            for (int bit = 0; bit < NeuralSafetyVerifier.SafeActionCount; bit++)
            {
                if ((airRes.SafeActionMask & (1u << bit)) == 0u) continue;
                airSafeBits++;
                AssertActionSurvivesPhysics(bot, (byte)(bit % ActionSpace.MoveCount), bit >= ActionSpace.MoveCount,
                    refFrame, features, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z);
            }
            Assert.True(airSafeBits >= 1);

            // Verify near-touchdown airborne Evaluate is also 100% action-independent across a second failing action!
            var airFatalFwdRight = new NeuralAction { MoveForward = 0.7071f, MoveRight = 0.7071f, Jump = true, YawDelta = 11f, WeaponSelect = -1 };
            SafetyVerificationResult airRes2 = verifier.Evaluate(
                bot, in airFatalFwdRight, refFrame, airObsNearTouchdown, field, route, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
            Assert.True(airRes2.Evaluated && airRes2.ChosenUnsafe);
            Assert.Equal(airRes.SafeActionMask, airRes2.SafeActionMask);
            Assert.Equal(airRes.CorrectiveMove, airRes2.CorrectiveMove);
            Assert.Equal(airRes.CorrectiveJump, airRes2.CorrectiveJump);

            // Zero allocations on warmed Evaluate (both grounded and near-touchdown airborne).
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 6; i++)
            {
                _ = verifier.Evaluate(
                    bot, in airFatalJump, refFrame, airObsNearTouchdown, field, route, features,
                    gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
            _out.WriteLine($"W20-F1 near-touchdown airborne caught: mask=0x{airRes.SafeActionMask:x5} ({airSafeBits} safe bits), best=(move={airRes.CorrectiveMove}, jump={airRes.CorrectiveJump}), 0 B allocs");
        }
        finally
        {
            gw.Shutdown();
        }

        // (d) SUP2 trailer wire round-trip (4 + 6*agents), 0 bytes when disabled/BenchMode, survives auto-reset, 0 B allocs!
        Span<byte> supMagic = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(supMagic, TrainingEnv.TrainSupervisionTrailerMagic);
        Assert.Equal(0x32505553u, TrainingEnv.TrainSupervisionTrailerMagic);
        Assert.Equal((byte)'S', supMagic[0]);
        Assert.Equal((byte)'U', supMagic[1]);
        Assert.Equal((byte)'P', supMagic[2]);
        Assert.Equal((byte)'2', supMagic[3]);

        ResetWave20Cvars();
        try
        {
            TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_train_supervision"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_auto_reset"] = "1";

            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 2,
                Stage = CourseGenerator.Stage.RealMaps,
                Seed = 2020,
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
                env.Reset(obs);
                Assert.True(env.IsSafetyVerifierActive);
                Assert.True(env.TrainSupervisionActive);
                Assert.Equal(16, Program.GetStepResultSupervisionTrailerLength(env));

                // Place lethal trigger_hurt 8 qu outside the player+hurt Minkowski boundary along fwdToGoal so
                // stepping forward kills & auto-resets agent 0 on the exact same Step(), proving SUP2 safe_mask
                // survives same-step auto-reset on S6 RealMaps regardless of heading angle!
                Player p0 = env.AgentPlayer(0);
                Vector3 fwdToGoal = env.AgentTarget(0) - p0.Origin;
                fwdToGoal.Z = 0f;
                fwdToGoal = fwdToGoal.LengthSquared() > 1f ? Vector3.Normalize(fwdToGoal) : Vector3.UnitX;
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
                env.World!.Bots.Neural!.Features!.Build(env.World.Services.EntityTable.All, env.World.Warpzones.Zones);

                p0.Velocity = fwdToGoal * 360f;
                p0.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                act[0] = 1f; // move forward directly into trigger_hurt
                act[1] = 0f;
                act[ActionEncoding.Size + 0] = 0f;
                act[ActionEncoding.Size + 1] = 0f;

                env.Step(act, obs, rew, done, trunc);
                Assert.Equal((byte)1, done[0]);

                env.CopyTrainSupervision(flagsOut, moveOut, maskOut);
                int written = Program.WriteStepResultSupervisionTrailer(env, trailerBuf);
                Assert.Equal(16, written);
                Assert.Equal(0x32505553u, BinaryPrimitives.ReadUInt32LittleEndian(trailerBuf.AsSpan(0, 4)));
                Assert.Equal(flagsOut[0], trailerBuf[4]);
                Assert.Equal(flagsOut[1], trailerBuf[5]);
                Assert.Equal(moveOut[0], trailerBuf[6]);
                Assert.Equal(moveOut[1], trailerBuf[7]);
                Assert.Equal(maskOut[0], BinaryPrimitives.ReadUInt32LittleEndian(trailerBuf.AsSpan(8, 4)));
                Assert.Equal(maskOut[1], BinaryPrimitives.ReadUInt32LittleEndian(trailerBuf.AsSpan(12, 4)));

                Assert.NotEqual(0, flagsOut[0] & TrainingEnv.TrainSupFlagHazardCorrValid);
                Assert.NotEqual(0u, maskOut[0]);
                Assert.Equal(0u, maskOut[0] & ~NeuralSafetyVerifier.FullSafeActionMask);
                int corrBit = ((flagsOut[0] & TrainingEnv.TrainSupFlagHazardCorrJump) != 0 ? ActionSpace.MoveCount : 0) + moveOut[0];
                Assert.NotEqual(0u, maskOut[0] & (1u << corrBit));
                Assert.Equal(0u, maskOut[1]);

                // Zero-allocation serialization of SUP2 trailer & 3-arg CopyTrainSupervision across 200 calls!
                var ms = new MemoryStream(512);
                var frames = new Frames(ms);
                for (int w = 0; w < 16; w++)
                {
                    env.CopyTrainSupervision(flagsOut, moveOut, maskOut);
                    _ = Program.WriteStepResultSupervisionTrailer(env, trailerBuf);
                    Span<byte> dst = frames.ReserveSendPayload(16);
                    _ = Program.WriteStepResultSupervisionTrailer(env, dst);
                }
                long trailerAllocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int k = 0; k < 200; k++)
                {
                    env.CopyTrainSupervision(flagsOut, moveOut, maskOut);
                    _ = Program.WriteStepResultSupervisionTrailer(env, trailerBuf);
                    Span<byte> dst = frames.ReserveSendPayload(16);
                    _ = Program.WriteStepResultSupervisionTrailer(env, dst);
                }
                Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - trailerAllocBefore);

                // Reset MUST zero flags, move, and safeMask!
                env.Reset(obs);
                env.CopyTrainSupervision(flagsOut, moveOut, maskOut);
                Assert.Equal((byte)0, flagsOut[0]);
                Assert.Equal((byte)0, moveOut[0]);
                Assert.Equal(0u, maskOut[0]);
            }
            finally
            {
                env.Shutdown();
            }
        }
        finally
        {
            ResetWave20Cvars();
        }
    }

    // =============================================================================================
    // Track W20-F2: High-Speed MovementWeapon Unsafe-Hop Emergency Veto (Zero Extra Raycasts)
    // =============================================================================================

    [Fact]
    public void W20F2_HighSpeedMovementWeaponHopVeto_CancelsUnsafeOrdinaryHop_PreservesWeaponFireAndSpeedDrills()
    {
        // Arena: solid platform X in [-1024, 128], Y in [-256, 256], Z in [-32, 0]; pure void past X > 128.
        // - Near X = 48 heading +X at 650 qu/s: straight jump arc lands in void (obs[588] == -1.0f <= -0.5f).
        // - Back at X = -900 heading +X at 650 qu/s: straight jump arc lands cleanly on floor (obs[588] == +1.0f).
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-1024f, -256f, -32f), new Vector3(128f, 256f, 0f), SuperContents.Solid));
        col.BuildGrid();

        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-512f, 0f, 24f)),
        });
        gw.Boot("dm");
        ResetWave20Cvars();
        try
        {
            Cvars.Set("bot_neural", "1");
            Cvars.Set("bot_neural_pro_strafe", "1");
            Cvars.Set("bot_neural_traversal_gaze", "1");
            Cvars.Set("bot_neural_traversal_shadow", "0");
            Cvars.Set("bot_neural_mw_hop_veto_speed", "560");

            NavField field = NavFieldBaker.Bake(col, "w20f2_mw_veto", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(96f, 0f, 24f));

            Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w20f2").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Health = 100f;
            if (NeuralObservation.MovementWeaponAt(0) is { } blaster)
            {
                bot.OwnedWeaponSet.Add(blaster);
                Inventory.SwitchWeapon(bot, blaster);
                WeaponSlotState st = bot.WeaponState(new WeaponSlot(0));
                st.CurrentWeaponId = blaster.RegistryId;
                st.SwitchWeaponId = blaster.RegistryId;
                st.State = WeaponFireState.Ready;
            }

            PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
            var loco = new NeuralLocomotor(net)
            {
                UseExternalAction = true,
                DeferObservationBuild = false,
            };

            MoveIntent MakeIntent(Vector3 goal, bool weaponCommit = true) => new()
            {
                GoalPos = goal,
                OriginalGoalPos = goal,
                HasOriginalGoalPos = true,
                CorridorA = goal,
                CorridorB = goal,
                Route = route,
                Urgency = 1f,
                WeaponMovementAllowed = true,
                WeaponCommitActive = weaponCommit,
                WeaponFireReady = true,
                HullMins = bot.Mins,
                HullMaxs = bot.Maxs,
            };

            void PlaceBot(Vector3 origin, Vector3 velocity)
            {
                bot.Origin = origin;
                bot.OldOrigin = origin;
                bot.Velocity = velocity;
                bot.Angles = Vector3.Zero;
                bot.ViewAngles = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                bot.GroundNormal = Vector3.UnitZ;
                bot.WaterLevel = 0;
                bot.LadderEntity = null;
                bot.UsingJetpack = false;
                bot.JumpPadCount = 0;
                gw.ServerServices.ServerEntities.LinkPlayer(bot);
            }

            Vector3 edgePos = new(48f, 0f, 24f);
            Vector3 safePos = new(-900f, 0f, 24f);
            Vector3 edgeGoal = new(96f, 0f, 24f);
            float now = gw.Time + 1f;
            const float dt = 1f / 16f;
            const float tickDt = 1f / 64f;

            // 1. High speed (650 > 560) + MovementWeapon + obs[588] <= -0.5 + !Attack1/2 -> CANCELLED on Think!
            PlaceBot(edgePos, new Vector3(650f, 0f, 0f));
            loco.Reset(bot, now);
            loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };
            MovementInput vetoedThink = loco.Think(
                bot, MakeIntent(edgeGoal), field, features, Vector3.Zero, now, dt, 360f,
                traceFan: false, tickDt: tickDt);
            Assert.Equal(TraversalOwnerMode.MovementWeapon, loco.Traversal.OwnerMode);
            Assert.False(loco.Traversal.ValidatedWeaponGapActive,
                "non-gap WeaponCommitActive must leave ValidatedWeaponGapActive=false so W20-F2 veto still fires");
            Assert.True(loco.LastObservation[NeuralObservation.OffLanding + 12] <= -0.5f,
                $"expected unsafe straight-jump arc obs[588] <= -0.5, got {loco.LastObservation[NeuralObservation.OffLanding + 12]}");
            Assert.False(vetoedThink.ButtonJump, "high-speed MovementWeapon unsafe ordinary hop MUST be cancelled on Think");
            Assert.True(loco.LastUnsafeHopCancelled);

            // 2. Also cancelled when action.Jump == false BUT 0.2 s jumpHeld == true on Think!
            loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = false, WeaponSelect = -1 };
            MovementInput vetoedLatchThink = loco.Think(
                bot, MakeIntent(edgeGoal), field, features, Vector3.Zero, now + dt, dt, 360f,
                traceFan: false, tickDt: tickDt, jumpHeld: true);
            Assert.False(vetoedLatchThink.ButtonJump);
            Assert.True(loco.LastUnsafeHopCancelled, "0.2s jumpHeld latch on Think MUST trigger unsafe-hop cancellation");

            // 3. Cancelled on AdvanceRepeatTick when repeat.ButtonJump == true!
            MovementInput repeat = new()
            {
                ViewAngles = Vector3.Zero,
                MoveValues = vetoedThink.MoveValues,
                FrameTime = tickDt,
                ButtonJump = true,
            };
            loco.AdvanceRepeatTick(bot, field, tickDt, now + dt + tickDt, 360f, preserveMaskedMove: false, ref repeat, features);
            Assert.False(repeat.ButtonJump, "high-speed MovementWeapon unsafe hop MUST be cancelled on AdvanceRepeatTick");
            Assert.True(loco.LastUnsafeHopCancelled);

            // 4. Actual weapon shot (Attack1 = true) -> MUST NOT be vetoed!
            loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, Attack1 = true, WeaponSelect = -1 };
            MovementInput attack1Think = loco.Think(
                bot, MakeIntent(edgeGoal), field, features, Vector3.Zero, now + 2f * dt, dt, 360f,
                traceFan: false, tickDt: tickDt);
            Assert.True(attack1Think.ButtonJump, "actual weapon fire (Attack1=true) MUST NOT be vetoed");
            Assert.False(loco.LastUnsafeHopCancelled);

            MovementInput repeatAttack = new()
            {
                ViewAngles = Vector3.Zero,
                MoveValues = attack1Think.MoveValues,
                FrameTime = tickDt,
                ButtonJump = true,
                ButtonAttack1 = true,
            };
            loco.AdvanceRepeatTick(bot, field, tickDt, now + 2f * dt + tickDt, 360f, preserveMaskedMove: false, ref repeatAttack, features);
            Assert.True(repeatAttack.ButtonJump, "repeat tick of weapon fire MUST NOT be vetoed");
            Assert.False(loco.LastUnsafeHopCancelled);

            // 5. Speed <= 560 qu/s (exact boundary 560 qu/s and 500 qu/s) -> MUST NOT be vetoed!
            foreach (float spd in new[] { 560f, 500f })
            {
                PlaceBot(edgePos, new Vector3(spd, 0f, 0f));
                loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };
                MovementInput lowSpdThink = loco.Think(
                    bot, MakeIntent(edgeGoal), field, features, Vector3.Zero, now + 3f * dt, dt, 360f,
                    traceFan: false, tickDt: tickDt);
                Assert.True(lowSpdThink.ButtonJump, $"speed {spd} <= 560 qu/s MUST NOT be vetoed by W20-F2");
                Assert.False(loco.LastUnsafeHopCancelled);
            }

            // 6. Safe straight-jump arc (obs[588] == +1.0f on open runway at 650 qu/s — speed drill preservation!) -> MUST NOT be vetoed!
            PlaceBot(safePos, new Vector3(650f, 0f, 0f));
            loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };
            MovementInput safeArcThink = loco.Think(
                bot, MakeIntent(edgeGoal), field, features, Vector3.Zero, now + 4f * dt, dt, 360f,
                traceFan: false, tickDt: tickDt);
            Assert.True(loco.LastObservation[NeuralObservation.OffLanding + 12] >= 0.5f,
                $"expected safe straight-jump arc obs[588] >= 0.5 on runway, got {loco.LastObservation[NeuralObservation.OffLanding + 12]}");
            Assert.True(safeArcThink.ButtonJump, "safe jump arc (obs[588] >= +0.5) at 650 qu/s MUST NOT be vetoed");
            Assert.False(loco.LastUnsafeHopCancelled);

            // 7. Live BotBrain repeat-tick jump latch verification: once cancelled on tick 0 or tick 1,
            //    IsJumpHeld(now) is cleared and repeat ticks 1..3 NEVER re-inject ButtonJump!
            BotBrain? brain = gw.Bots.BrainOf(bot);
            Assert.NotNull(brain);
            NeuralBotService svc = NeuralBotService.ForPreparedMap(net, field, features, "w20f2_mw_veto");
            brain!.Neural = svc;
            brain.Locomotor = loco;
            Cvars.Set("bot_neural_ticks_per_think", "4");
            PlaceBot(edgePos, new Vector3(650f, 0f, 0f));
            brain.ResetForNewEpisode(gw.Time);
            brain.IntentOverride = _ => MakeIntent(edgeGoal);
            loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };

            MovementInput tick0 = brain.ThinkProduce(bot, tickDt);
            Assert.False(tick0.ButtonJump, "BotBrain tick 0 MUST cancel high-speed MovementWeapon unsafe hop");
            Assert.False(brain.IsJumpHeld(gw.Time), "BotBrain 0.2s jump latch MUST be cleared after cancellation");
            for (int rt = 1; rt < 4; rt++)
            {
                MovementInput rTick = brain.ThinkProduce(bot, tickDt);
                Assert.False(rTick.ButtonJump, $"BotBrain repeat tick {rt} MUST NOT re-inject cancelled hop");
            }

            // 8. Zero heap allocations across 200 warmed Think + AdvanceRepeatTick calls!
            PlaceBot(edgePos, new Vector3(650f, 0f, 0f));
            loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };
            MoveIntent allocIntent = MakeIntent(edgeGoal);
            for (int w = 0; w < 20; w++)
            {
                MovementInput mi = loco.Think(bot, in allocIntent, field, features, Vector3.Zero, now + w * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                mi.ButtonJump = true;
                loco.AdvanceRepeatTick(bot, field, tickDt, now + w * dt + tickDt, 360f, preserveMaskedMove: false, ref mi, features);
            }
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int k = 0; k < 200; k++)
            {
                MovementInput mi = loco.Think(bot, in allocIntent, field, features, Vector3.Zero, now + k * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.False(mi.ButtonJump);
                mi.ButtonJump = true;
                loco.AdvanceRepeatTick(bot, field, tickDt, now + k * dt + tickDt, 360f, preserveMaskedMove: false, ref mi, features);
                Assert.False(mi.ButtonJump);
            }
            long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Assert.Equal(0L, allocBytes);
            _out.WriteLine($"W20-F2 verified: unsafe >560 MovementWeapon hop vetoed on Think & repeat ticks (0 B allocs across 200 cycles), Attack1/speed<=560/safe-arc preserved");
        }
        finally
        {
            ResetWave20Cvars();
            gw.Shutdown();
        }
    }

    // =============================================================================================
    // Track W20-F3: Static 2D XY Liquid Spatial Grid Index (Exact Parity, 0 B Allocs, Speedup)
    // =============================================================================================

    [Fact]
    public void W20F3_CollisionWorld_LiquidSpatialGrid_ExactParity_ZeroAlloc_AndFast()
    {
        var world = new CollisionWorld();
        var rng = new Random(20203);

        // Add solid floor and wall brushes alongside 64 scattered liquid brushes (Lava / Slime / Water).
        world.AddBrush(Brush.FromBox(new Vector3(-4096f, -4096f, -256f), new Vector3(4096f, 4096f, -192f), SuperContents.Solid));
        int[] liquidKinds = { SuperContents.Lava, SuperContents.Slime, SuperContents.Water };
        var brushBoxes = new (Vector3 Mins, Vector3 Maxs, int Contents)[64];

        for (int i = 0; i < 64; i++)
        {
            float cx = (float)(rng.NextDouble() * 7200.0 - 3600.0);
            float cy = (float)(rng.NextDouble() * 7200.0 - 3600.0);
            float cz = (float)(rng.NextDouble() * 320.0 - 160.0);
            float hx = 32f + (float)(rng.NextDouble() * 192.0);
            float hy = 32f + (float)(rng.NextDouble() * 192.0);
            float hz = 16f + (float)(rng.NextDouble() * 64.0);
            Vector3 mins = new(cx - hx, cy - hy, cz - hz);
            Vector3 maxs = new(cx + hx, cy + hy, cz + hz);
            int contents = liquidKinds[i % liquidKinds.Length];
            brushBoxes[i] = (mins, maxs, contents);
            world.AddBrush(Brush.FromBox(mins, maxs, contents));
        }

        // Add an intentional overlapping Lava+Slime pair to verify bitwise-OR parity across stacked brushes.
        world.AddBrush(Brush.FromBox(new Vector3(-64f, -64f, -32f), new Vector3(64f, 64f, 32f), SuperContents.Lava));
        world.AddBrush(Brush.FromBox(new Vector3(-32f, -32f, -16f), new Vector3(96f, 96f, 48f), SuperContents.Slime));

        Assert.True(world.HasLiquidBrushes);
        Assert.InRange(world.LiquidGridCellCount, 1, 16384);

        // Generate 10,000 test points: random interior, boundary edges (+/- 0, 0.5, 1.0 qu), overlaps, and exterior.
        const int PointCount = 10_000;
        var points = new Vector3[PointCount];
        int pIdx = 0;
        // First 2560 points specifically probe brush interiors & exact +/-1f boundaries.
        for (int i = 0; i < 64; i++)
        {
            (Vector3 bMin, Vector3 bMax, _) = brushBoxes[i];
            Vector3 mid = (bMin + bMax) * 0.5f;
            points[pIdx++] = mid;
            points[pIdx++] = bMin;
            points[pIdx++] = bMax;
            points[pIdx++] = bMin - new Vector3(0.5f, 0.5f, 0.5f);
            points[pIdx++] = bMax + new Vector3(0.5f, 0.5f, 0.5f);
            points[pIdx++] = bMin - Vector3.One;
            points[pIdx++] = bMax + Vector3.One;
            for (int k = 0; k < 33; k++)
            {
                points[pIdx++] = new Vector3(
                    bMin.X - 4f + (float)rng.NextDouble() * (bMax.X - bMin.X + 8f),
                    bMin.Y - 4f + (float)rng.NextDouble() * (bMax.Y - bMin.Y + 8f),
                    bMin.Z - 4f + (float)rng.NextDouble() * (bMax.Z - bMin.Z + 8f));
            }
        }
        // Remaining points distributed across the full world + beyond aggregate liquid bounds.
        while (pIdx < PointCount)
        {
            points[pIdx++] = new Vector3(
                (float)(rng.NextDouble() * 9000.0 - 4500.0),
                (float)(rng.NextDouble() * 9000.0 - 4500.0),
                (float)(rng.NextDouble() * 480.0 - 240.0));
        }

        // 1. Exact bit-for-bit parity across all 10,000 points (including overlapping Lava|Slime intersection!).
        Assert.Equal(SuperContents.Lava | SuperContents.Slime, world.PointLiquidContents(Vector3.Zero));
        int mismatches = 0;
        int nonZeroHits = 0;
        for (int i = 0; i < PointCount; i++)
        {
            int fast = world.PointLiquidContents(points[i]);
            int linear = world.PointLiquidContentsLinearReference(points[i]);
            if (fast != linear) mismatches++;
            if (fast != 0) nonZeroHits++;
        }
        Assert.Equal(0, mismatches);
        Assert.True(nonZeroHits >= 1000, $"expected rich liquid hit coverage, got {nonZeroHits}/{PointCount}");

        // 2. ShareForThread preserves exact grid & parity.
        CollisionWorld shared = world.ShareForThread();
        Assert.Equal(world.LiquidGridCellCount, shared.LiquidGridCellCount);
        for (int i = 0; i < 1000; i++)
            Assert.Equal(world.PointLiquidContentsLinearReference(points[i]), shared.PointLiquidContents(points[i]));

        // 3. Zero heap allocations on warmed PointLiquidContents across 10,000 queries!
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        int checksumGrid = 0;
        for (int i = 0; i < PointCount; i++)
            checksumGrid ^= world.PointLiquidContents(points[i]);
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, allocBytes);

        // 4. Measure speedup over linear scan (66 liquid brushes, 10x10,000 = 100,000 queries).
        const int Rounds = 10;
        int checksumLinear = 0;
        for (int i = 0; i < PointCount; i++)
            checksumLinear ^= world.PointLiquidContentsLinearReference(points[i]);
        Assert.Equal(checksumLinear, checksumGrid);

        var swGrid = Stopwatch.StartNew();
        int accG = 0;
        for (int r = 0; r < Rounds; r++)
            for (int i = 0; i < PointCount; i++)
                accG ^= world.PointLiquidContents(points[i]);
        swGrid.Stop();

        var swLin = Stopwatch.StartNew();
        int accL = 0;
        for (int r = 0; r < Rounds; r++)
            for (int i = 0; i < PointCount; i++)
                accL ^= world.PointLiquidContentsLinearReference(points[i]);
        swLin.Stop();
        Assert.Equal(accL, accG);

        double gridNs = swGrid.Elapsed.TotalNanoseconds / (Rounds * PointCount);
        double linNs = swLin.Elapsed.TotalNanoseconds / (Rounds * PointCount);
        double speedup = linNs / Math.Max(0.1, gridNs);
        Assert.True(swGrid.ElapsedTicks < swLin.ElapsedTicks,
            $"expected 2D liquid spatial grid ({gridNs:F1} ns/q) to beat linear scan ({linNs:F1} ns/q)");

        // 5. AddBrush invalidation: adding a liquid brush outside previous bounds + inside bounds rebuilds grid cleanly!
        Vector3 farPos = new(6000f, -5500f, 10f);
        Assert.Equal(0, world.PointLiquidContents(farPos));
        world.AddBrush(Brush.FromBox(new Vector3(5900f, -5600f, -32f), new Vector3(6100f, -5400f, 64f), SuperContents.Water));
        Assert.Equal(SuperContents.Water, world.PointLiquidContents(farPos));
        Assert.Equal(world.PointLiquidContentsLinearReference(farPos), world.PointLiquidContents(farPos));
        for (int i = 0; i < 2000; i++)
            Assert.Equal(world.PointLiquidContentsLinearReference(points[i]), world.PointLiquidContents(points[i]));

        // 6. Huge span (> 16,384 qu) auto-scales cell size so cell count stays <= 16,384 with 0 mismatches!
        world.AddBrush(Brush.FromBox(new Vector3(-16000f, -16000f, -32f), new Vector3(-15800f, -15800f, 32f), SuperContents.Lava));
        world.AddBrush(Brush.FromBox(new Vector3(15800f, 15800f, -32f), new Vector3(16000f, 16000f, 32f), SuperContents.Slime));
        Assert.InRange(world.LiquidGridCellCount, 1, 16384);
        Assert.Equal(SuperContents.Lava, world.PointLiquidContents(new Vector3(-15900f, -15900f, 0f)));
        Assert.Equal(SuperContents.Slime, world.PointLiquidContents(new Vector3(15900f, 15900f, 0f)));
        for (int i = 0; i < 2000; i++)
            Assert.Equal(world.PointLiquidContentsLinearReference(points[i]), world.PointLiquidContents(points[i]));

        // 7. Clear() resets liquid grid cleanly.
        world.Clear();
        Assert.False(world.HasLiquidBrushes);
        Assert.Equal(0, world.LiquidGridCellCount);
        Assert.Equal(0, world.PointLiquidContents(Vector3.Zero));

        _out.WriteLine($"W20-F3 liquid 2D grid verified: 0/{PointCount} mismatches, {nonZeroHits} hits, 0 B allocs, grid={gridNs:F1} ns/query vs linear={linNs:F1} ns/query ({speedup:F2}x speedup)");
    }

    // =============================================================================================
    // Astra Wave 20 Audit Regressions (t-625e0212):
    // - Finding #1: ValidatedWeaponGapActive preserves required Stage 8 TrickJumps takeoff
    // - Finding #2: Atomic immutable LiquidSpatialSnapshot under ShareForThread(true) chunk swaps
    // =============================================================================================

    [Fact]
    public void W20F2_AstraFinding1_Stage8TrickJumps_ValidatedWeaponGapJumpNotVetoed_ClearsGapAndLandsSafely()
    {
        ResetWave20Cvars();
        try
        {
            TrainingEnv.ExtraCvars["bot_neural_traversal_gaze"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_pro_strafe"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_auto_reset"] = "0";

            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                Stage = CourseGenerator.Stage.TrickJumps,
                Seed = 22,
                ObsSize = NeuralObservation.Size,
                TraceFan = false,
                WeaponChance = 1f,
                PermitFlipChance = 0f,
                AimConstraintChance = 0f,
            });
            var obs = new float[NeuralObservation.Size];
            var rew = new float[1];
            var done = new byte[1];
            var trunc = new byte[1];
            var act = new float[ActionEncoding.Size];
            try
            {
                env.Reset(obs);
                Player p = env.AgentPlayer(0);
                BotBrain brain = env.AgentBrain(0);
                NeuralLocomotor? loco = brain.Locomotor;
                Assert.NotNull(loco);
                Assert.NotNull(brain.IntentOverride);

                // Place player at the exact Astra Finding #1 takeoff rim (-12, 0, 24.03125) and run one neutral
                // zero-velocity step so TrainingEnv refreshes the live corridor/ribbon/distanceHere at the rim.
                p.Origin = new Vector3(-12f, 0f, 24.03125f);
                p.OldOrigin = p.Origin;
                p.Velocity = Vector3.Zero;
                p.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                p.GroundNormal = Vector3.UnitZ;
                p.WaterLevel = 0;
                env.World!.ServerServices.ServerEntities.LinkPlayer(p);
                env.Step(act, obs, rew, done, trunc);

                // Now set the exact high-speed rim approach state (-12, 0, 24.03125), vel (650, 130, 0),
                // and rebuild the 608-float observation so obs[588] reflects this rim launch.
                p.Origin = new Vector3(-12f, 0f, 24.03125f);
                p.OldOrigin = p.Origin;
                p.Velocity = new Vector3(650f, 130f, 0f);
                p.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                p.GroundNormal = Vector3.UnitZ;
                p.WaterLevel = 0;
                env.World.ServerServices.ServerEntities.LinkPlayer(p);

                MoveIntent takeoffIntent = brain.IntentOverride!(default);
                loco!.BuildObservationOnly(
                    p,
                    in takeoffIntent,
                    env.World.Bots.Neural!.Field,
                    env.World.Bots.Neural.Features,
                    p.ViewAngles,
                    env.World.Time,
                    traceFan: false);

                Assert.Equal(608, loco.LastObservation.Length);
                float obs588 = loco.LastObservation[NeuralObservation.OffLanding + 12];
                Assert.Equal(-1f, obs588);

                // Step 0: forward + jump, NO attacks (Attack1=0, Attack2=0, WeaponSelect=none).
                act[0] = 1f; // MoveForward = 1
                act[1] = 1f; // Jump = true
                act[2] = 0f;
                act[3] = 0f; // Attack1 = false
                act[4] = 0f; // Attack2 = false
                act[5] = 0f; // WeaponSelect = -1
                act[6] = 0f;
                act[7] = 0f;

                env.Step(act, obs, rew, done, trunc);

                Assert.Equal(TraversalOwnerMode.MovementWeapon, loco.Traversal.OwnerMode);
                Assert.True(loco.Traversal.ValidatedWeaponGapActive,
                    "Stage 8 TrickJumps validated gap approach MUST set ValidatedWeaponGapActive");
                Assert.False(loco.LastUnsafeHopCancelled,
                    "W20-F2 MovementWeapon hop veto MUST NOT cancel a validated required weapon-gap jump");
                Assert.False(p.OnGround, "required gap jump must launch the bot airborne");
                Assert.True(p.Origin.Z > 24.5f && p.Velocity.Z > 0f,
                    $"expected upward gap takeoff, got origin={p.Origin}, vel={p.Velocity}");
                Assert.False(p.IsDead);

                // Continue stepping forward (no jump, no attacks) until the bot clears the gap and lands safely.
                act[1] = 0f;
                bool landedSafelyAcrossGap = false;
                Vector3 landOrigin = p.Origin;
                int landStep = -1;
                for (int s = 1; s <= 40; s++)
                {
                    env.Step(act, obs, rew, done, trunc);
                    Assert.False(p.IsDead, $"bot died at step {s}, origin={p.Origin}, vel={p.Velocity}");
                    if (p.OnGround && p.Origin.X > 150f && p.Origin.Z > 0f)
                    {
                        landedSafelyAcrossGap = true;
                        landOrigin = p.Origin;
                        landStep = s;
                        break;
                    }
                    if (done[0] != 0)
                    {
                        // Reached goal cleanly while alive.
                        if (!p.IsDead && p.Origin.X > 150f)
                        {
                            landedSafelyAcrossGap = true;
                            landOrigin = p.Origin;
                            landStep = s;
                        }
                        break;
                    }
                }

                Assert.True(landedSafelyAcrossGap,
                    $"expected bot to clear TrickJumps gap and land safely across gap; final origin={p.Origin}, vel={p.Velocity}, onGround={p.OnGround}, dead={p.IsDead}, done={done[0]}");
                // After landing safely on the reachable far platform, next decision leaves MovementWeapon and clears ValidatedWeaponGapActive.
                env.Step(act, obs, rew, done, trunc);
                Assert.False(loco.Traversal.ValidatedWeaponGapActive,
                    "ValidatedWeaponGapActive must clear to false once off the validated gap approach");
                _out.WriteLine($"Astra Finding #1 verified: Stage 8 TrickJumps seed 22 takeoff obs[588]={obs588:F1}, ValidatedWeaponGapActive=true, jump NOT vetoed, landed safely at {landOrigin} on step {landStep}, cleared on far platform");
            }
            finally
            {
                env.Shutdown();
            }
        }
        finally
        {
            ResetWave20Cvars();
        }
    }

    [Fact]
    public void W20F3_AstraFinding2_ShareForThreadLiveChunks_50kConcurrentSwaps_ZeroExceptions_100PctWaterHits()
    {
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new Vector3(-4096f, -512f, -64f), new Vector3(4096f, 512f, -32f), SuperContents.Solid));
        world.BuildGrid();

        // Both sets cover probe (912, 20, 20) inside box i=7 ([896,960] x [0,64] x [0,64]), while producing
        // drastically different 2D liquid grid origins, dimensions, cell counts, and query cell indices (7 vs 31).
        var water8 = new Brush[8];
        for (int i = 0; i < 8; i++)
        {
            float x0 = i * 128f;
            water8[i] = Brush.FromBox(new Vector3(x0, 0f, 0f), new Vector3(x0 + 64f, 64f, 64f), SuperContents.Water);
        }

        var water32 = new Brush[32];
        for (int k = 0; k < 32; k++)
        {
            int idx = k - 24; // -24..7 -> box idx=7 is [896,960] x [0,64] x [0,64]
            float x0 = idx * 128f;
            water32[k] = Brush.FromBox(new Vector3(x0, 0f, 0f), new Vector3(x0 + 64f, 64f, 64f), SuperContents.Water);
        }

        Vector3 probe = new(912f, 20f, 20f);
        world.SetChunkBrushes(0, 0, 0, 1024f, water8);
        int cells8 = world.LiquidGridCellCount;
        Assert.Equal(SuperContents.Water, world.PointLiquidContents(probe));

        world.SetChunkBrushes(0, 0, 0, 1024f, water32);
        int cells32 = world.LiquidGridCellCount;
        Assert.Equal(SuperContents.Water, world.PointLiquidContents(probe));
        Assert.NotEqual(cells8, cells32);

        world.SetChunkBrushes(0, 0, 0, 1024f, water8);
        CollisionWorld sharedLive = world.ShareForThread(followChunkUpdates: true);
        CollisionWorld sharedFrozen = world.ShareForThread(followChunkUpdates: false);

        Assert.Equal(SuperContents.Water, sharedLive.PointLiquidContents(probe));
        Assert.Equal(SuperContents.Water, sharedFrozen.PointLiquidContents(probe));

        const int SwapCount = 50_000;
        using var startGate = new ManualResetEventSlim(false);
        using var readerReady = new ManualResetEventSlim(false);
        int writerDone = 0;
        long totalReads = 0;
        long waterHits = 0;
        long nonWaterHits = 0;
        Exception? readerException = null;

        var reader = new Thread(() =>
        {
            readerReady.Set();
            startGate.Wait();
            try
            {
                while (Volatile.Read(ref writerDone) == 0)
                {
                    int pc = sharedLive.PointLiquidContents(probe);
                    totalReads++;
                    if (pc == SuperContents.Water)
                        waterHits++;
                    else
                        nonWaterHits++;
                }
            }
            catch (Exception ex)
            {
                readerException = ex;
            }
        })
        {
            IsBackground = true,
            Name = "W20F3_LiquidConcurrencyReader",
        };

        reader.Start();
        Assert.True(readerReady.Wait(TimeSpan.FromSeconds(5)));
        startGate.Set();

        for (int i = 0; i < SwapCount; i++)
        {
            world.SetChunkBrushes(0, 0, 0, 1024f, (i & 1) == 0 ? water32 : water8);
        }

        Volatile.Write(ref writerDone, 1);
        Assert.True(reader.Join(TimeSpan.FromSeconds(30)), "reader thread failed to finish in time");

        Assert.Null(readerException);
        Assert.True(totalReads > 0, "reader thread must execute concurrent queries during chunk swaps");
        Assert.Equal(0L, nonWaterHits);
        Assert.Equal(totalReads, waterHits);

        // Verify warm hot path on live share allocates 0 B after swaps settle.
        _ = sharedLive.PointLiquidContents(probe);
        int warmMismatches = 0;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int k = 0; k < 2000; k++)
        {
            if (sharedLive.PointLiquidContents(probe) != SuperContents.Water)
                warmMismatches++;
        }
        long warmAllocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0, warmMismatches);
        Assert.Equal(0L, warmAllocBytes);

        // Verify liveChunks: true follows ClearChunkBrushes while liveChunks: false preserves its immutable snapshot.
        world.ClearChunkBrushes();
        Assert.Equal(0, sharedLive.PointLiquidContents(probe));
        Assert.Equal(SuperContents.Water, sharedFrozen.PointLiquidContents(probe));

        _out.WriteLine($"Astra Finding #2 verified: {SwapCount} concurrent chunk swaps (8<->32 water boxes, cells {cells8}<->{cells32}), {totalReads} concurrent live-share reads, 0 exceptions, 100% Water hits, 0 B warm allocs");
    }
}
