using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Common.Math;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class Wave23CameraAndSpeedTests(ITestOutputHelper output)
{
    private sealed class CameraSample
    {
        internal float Time, Pitch, Yaw, Teleport;
        internal int Pads;
        internal Vector3 Origin;
        internal TrainingEnv.MouseHistory Mouse;
        internal readonly TrainingEnv.SpinWindow Spin = new();
    }

    [Fact]
    public void LiveCtfCamera()
    {
        int ticks = 0, extreme = 0, sky = 0;
        int matches = 0, bad = 0, spins = 0;
        const float dt = 1f / 64f;
        var history = new Dictionary<BotBrain, CameraSample>();
        TrainingEnv.MouseMetrics metrics = default;
        new Wave23PathfindingAndDecisionTests(output).RunGauntlet(brain =>
        {
            if (brain is null)
            {
                output.WriteLine($"ticks={ticks} extreme={extreme} sky={sky} spins={spins} " +
                    $"jerk={metrics.YawRms:F1}/{metrics.PitchRms:F1} " +
                    $"reversals/s={metrics.YawReversals / (ticks * dt):F2}/{metrics.PitchReversals / (ticks * dt):F2}");
                matches++;
                if (extreme * 200 >= ticks || sky != 0 || spins != 0 || metrics.Samples == 0) bad++;
                ticks = extreme = sky = spins = 0;
                metrics = default;
                history.Clear();
                return;
            }
            float pitch = QMath.NormalizeSignedAngle(brain.Bot.ViewAngles.X);
            var bot = brain.Bot;
            if (!history.TryGetValue(brain, out var prev))
                history.Add(brain, prev = new CameraSample());
            if (Api.Clock.Time - prev.Time != dt || bot.LastTeleportTime != prev.Teleport
                || bot.JumpPadCount > prev.Pads || Vector3.DistanceSquared(bot.Origin, prev.Origin) > 256f * 256f)
            {
                prev.Spin.SeedAtZero();
                prev.Mouse = default;
            }
            else
            {
                float dyaw = TraversalController.WrapAngle180(bot.ViewAngles.Y - prev.Yaw);
                prev.Mouse.Add(dyaw, pitch - prev.Pitch, dt, ref metrics);
                if (prev.Spin.AddDelta(dt, dyaw)) spins++;
            }
            prev.Yaw = bot.ViewAngles.Y;
            prev.Pitch = pitch;
            prev.Origin = bot.Origin;
            prev.Pads = bot.JumpPadCount;
            prev.Teleport = bot.LastTeleportTime;
            prev.Time = Api.Clock.Time;
            ticks++;
            if (MathF.Abs(pitch) > 60f) extreme++;
            if (pitch < -35f && !(brain.LastControlMode == NeuralControlMode.CombatTracking
                && brain.Enemy is { IsFreed: false, DeadState: DeadFlag.No } enemy
                && enemy.Origin.Z > brain.Bot.Origin.Z + 16f)) sky++;
        });
        Assert.True(matches > 0);
        Assert.Equal(0, bad);
    }

    private static TrainingEnv.Config Config(CourseGenerator.Stage stage, bool bench = false) => new()
    {
        Stage = stage, Agents = 1, Seed = 777, BenchMode = bench, TicksPerStep = 4,
        WeaponChance = 1, PermitFlipChance = 0, AimConstraintChance = 0,
    };

    [Fact]
    public void WeaponGapsBlasterLaunchNeedsNoJumpButtonOrSkyAim()
    {
        var cv = TrainingEnv.ExtraCvars;
        cv.Clear();
        cv["bot_neural_traversal_gaze"] = cv["bot_neural_pro_strafe"] = "1";
        cv["bot_neural_failure_replay"] = "0";
        cv["bot_neural_expert_aim_ownership"] = "1";
        var env = new TrainingEnv(Config(CourseGenerator.Stage.WeaponGaps, bench: true));
        try
        {
            float[] obs = new float[608], act = new float[8], reward = new float[1];
            byte[] done = new byte[1], trunc = new byte[1];
            act[0] = 1; // Forward
            act[5] = 1; // Blaster
            env.Reset(obs);
            env.ClearTelemetry();
            bool launched = false;
            for (int step = 0; step < 80 && done[0] == 0; step++)
            {
                act[3] = step == 10 ? 1 : 0;
                env.Step(act, obs, reward, done, trunc);
                if (step == 10)
                    launched = env.AgentPlayer(0).Velocity.Z > 400f;
            }
            Assert.True(launched);
            Assert.Equal(1, env.OutcomeCounts().Arrived);
            var raw = env.GetRawTelemetry();
            Assert.Equal(1, raw.CameraAll.PitchDown60Ticks);
            Assert.Equal(0, raw.AllMouse.SkyTicks);
            Assert.Equal(0, raw.CameraAll.Spin360Count);
        }
        finally { env.Shutdown(); cv.Clear(); }
    }

    [NeedsMapsTheory("stormkeep")]
    [InlineData(CourseGenerator.Stage.RealMaps)]
    [InlineData(CourseGenerator.Stage.WaypointCircuits)]
    public void FreshReplayRotatesGeometryOnlyAtDeckBoundaries(CourseGenerator.Stage stage)
    {
        var cfg = Config(stage);
        cfg.DataRoot = Environment.GetEnvironmentVariable("VA_CTF_DATA") ?? TestPaths.Data;
        if (!Directory.Exists(Path.Combine(cfg.DataRoot, "maps"))) return;

        var cv = TrainingEnv.ExtraCvars;
        cv.Clear();
        cv["bot_neural_failure_replay"] = cv["bot_neural_hazard_curriculum"] = "1";
        cv["bot_neural_map_cache"] = "4";
        var env = new TrainingEnv(cfg);
        try
        {
            float[] obs = new float[TrainingEnv.ObservationSize];
            env.Reset(obs);
            var src = env.MapSource!;
            var first = env.World!;
            int preparations = 0;
            src.Log = line => { if (line.StartsWith("[maps] preparing ", StringComparison.Ordinal)) preparations++; };
            Assert.Null(src.NextEpisode(new Random(1), 4000f, 2600f));
            for (int i = 1; i < FailureReplayDeck.DeckSize; ++i)
            {
                env.Reset(obs);
                Assert.NotSame(first, env.World);
                Assert.Equal(first.MapName, env.World!.MapName);
                Assert.True(MapCourseSource.RouteFlagsMatchCategory(
                    env.AgentRouteGeometryFlags(0), env.AgentHazardCategory(0)));
            }
            Assert.Equal(0, preparations);
            long recorded = src.GetHazardCurriculumStats().TotalRealized;
            if (stage == CourseGenerator.Stage.WaypointCircuits)
                Assert.InRange(recorded, FailureReplayDeck.OrdinarySlots,
                    FailureReplayDeck.DeckSize - FailureReplayDeck.HardSlots);
            else
                Assert.Equal(FailureReplayDeck.DeckSize, recorded);
        }
        finally
        {
            env.Shutdown();
            cv.Clear();
            if (Api.Services is not null)
            {
                Cvars.Set("bot_neural_failure_replay", "0");
                Cvars.Set("bot_neural_hazard_curriculum", "0");
                Cvars.Set("bot_neural_map_cache", "32");
            }
        }
    }

    [Fact]
    public void CombatPitchDependsOnTargetElevation()
    {
        Assert.Equal(-22f, BotAim.TrackingPitch(-89f, 0, 100));
        Assert.Equal(-22f, BotAim.TrackingPitch(-70f, -100, 100));
        Assert.Equal(-44f, BotAim.TrackingPitch(-44f, 100, 100));
        Assert.InRange(BotAim.TrackingPitch(-89f, 100, 1), -58f, -45f);
    }

    [Fact]
    public void WeaponCommitCannotOverrideCameraOrLatchAgainstWall()
    {
        const float dt = 1f / 64f;
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new(-1024, -512, -64), new(1024, 512, 0), SuperContents.Solid));
        world.AddBrush(Brush.FromBox(new(16, -128, 0), new(48, 128, 256), SuperContents.Solid));
        world.BuildGrid();
        var game = new GameWorld(world, new EntityDict[] { new("worldspawn"), new("info_player_deathmatch", new(-256, 0, 24)) });
        game.Boot("dm");
        try
        {
            Cvars.Set("bot_neural_traversal_gaze", "1");
            var bot = game.Clients.ClientConnect(isBot: true, netName: "jump").Player;
            bot.Health = 100;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new(0, 0, 24);
            bot.Flags |= EntFlags.OnGround;
            bot.Velocity = new(0.75f, 0, 0);
            var weapon = NeuralObservation.MovementWeaponAt(0)!;
            bot.OwnedWeaponSet.Add(weapon);
            Inventory.SwitchWeapon(bot, weapon);
            WeaponSlotState slot = bot.WeaponState(new WeaponSlot(0));
            slot.CurrentWeaponId = slot.SwitchWeaponId = weapon.RegistryId;
            slot.State = WeaponFireState.Ready;
            NavField field = NavFieldBaker.Bake(world, "wall", NavFieldIo.GeometryHash(world));
            var intent = MoveIntent.Idle(new(320, 0, 160));
            intent.WeaponCommitActive = intent.WeaponFireReady = true;
            var loco = new NeuralLocomotor(PolicyNetwork.CreateUntrained(608, ActionSpace.Size))
            {
                UseExternalAction = true,
                PendingExternalAction = new NeuralAction
                {
                    MoveForward = 1, Jump = true, Attack1 = true, WeaponSelect = 0,
                    PitchDelta = -12f, YawDelta = 22f
                }
            };
            Vector3 view = new(12, 90, 0);
            for (int i = 0; i < 32; ++i)
            {
                var input = loco.Think(bot, intent, field, null, view, i * 4 * dt, 4 * dt, 360, false, tickDt: dt);
                Assert.False(loco.Traversal.WeaponCameraActive);
                for (int t = 0; t < 4; ++t)
                {
                    if (t > 0) loco.AdvanceRepeatTick(bot, field, dt, (i * 4 + t) * dt, 360, false, ref input);
                    Assert.InRange(input.ViewAngles.X, -22f, 22f);
                    float turn = MathF.Abs(TraversalController.WrapAngle180(input.ViewAngles.Y - view.Y));
                    Assert.InRange(turn, i == 0 ? 0.05f : 0f, TraversalController.MaxYawRate * dt + 0.001f);
                    view = input.ViewAngles;
                }
                if (i >= 4)
                {
                    Assert.True(loco.Traversal.WeaponStalled);
                    Assert.Equal(0f, loco.Traversal.WeaponUntil);
                    Assert.Equal(TraversalOwnerMode.OrdinaryTraversal, loco.Traversal.OwnerMode);
                }
            }
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 32; i < 96; ++i)
            {
                var input = loco.Think(bot, intent, field, null, view, i * 4 * dt, 4 * dt, 360, false, tickDt: dt);
                for (int t = 1; t < 4; ++t)
                    loco.AdvanceRepeatTick(bot, field, dt, (i * 4 + t) * dt, 360, false, ref input);
                view = input.ViewAngles;
            }
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - start);
            bot.Origin = new(-256, 0, 24);
            bot.Velocity = new(320, 0, 0);
            intent.GoalPos = new(96, 0, 160);
            loco.Think(bot, intent, field, null, view, 6, 4 * dt, 360, false, tickDt: dt);
            Assert.False(loco.Traversal.WeaponStalled);
            Assert.True(loco.Traversal.WeaponCameraActive);
            Assert.InRange(loco.Traversal.TargetPitch, 45f, 60f);
        }
        finally { game.Shutdown(); }
    }

    [Fact]
    public void MouseReversalsAndJerkIncludeRepeatsWithoutAllocations()
    {
        const float dt = 1f / 64f;
        TrainingEnv.MouseHistory raw = default, smooth = default;
        TrainingEnv.MouseMetrics before = default, after = default;
        float yaw = 0, pitch = 0, yawRate = 0, pitchRate = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int tick = 0; tick < 16384; tick++)
        {
            float sign = (tick & 4) == 0 ? 1 : -1;
            float jump = tick % 4 == 0 ? sign : 0;
            raw.Add(jump * 22, jump * 12, dt, ref before);
            float dy = TraversalController.AdvanceAxis(60 + 0.02f * sign - yaw, ref yawRate, dt, 175, 2400, 7);
            float dp = TraversalController.AdvanceAxis(10 + 0.02f * sign - pitch, ref pitchRate, dt, 120, 1440, 5);
            smooth.Add(dy, dp, dt, ref after);
            yaw += dy;
            pitch += dp;
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - start);
        Assert.True(after.YawRms < before.YawRms / 10 && after.PitchRms < before.PitchRms / 10);
        Assert.True(after.YawReversals < before.YawReversals / 10 && after.PitchReversals < before.PitchReversals / 10);
    }

    [Fact]
    public void RealRunwaySupervisionIsOptInAndRequiresSafeArc()
    {
        var cv = TrainingEnv.ExtraCvars;
        cv.Clear();
        var env = new TrainingEnv(Config(CourseGenerator.Stage.RealMaps));
        try
        {
            Assert.False(env.FastCaptureReward || env.RealMapSpeedSupervision);
            cv["bot_neural_train_supervision"] = cv["bot_neural_real_map_speed_sup"] = "1";
            cv["bot_neural_fast_capture_reward"] = cv["bot_neural_pro_strafe"] = "1";
            cv["bot_neural_auto_reset"] = "0";
            foreach (var stage in new[] { CourseGenerator.Stage.RealMaps, CourseGenerator.Stage.RealCtf,
                         CourseGenerator.Stage.WaypointCircuits, CourseGenerator.Stage.ArrivalHold })
            {
                var train = new TrainingEnv(Config(stage));
                Assert.Equal(stage != CourseGenerator.Stage.ArrivalHold, train.RealMapSpeedSupervision);
                Assert.Equal(stage != CourseGenerator.Stage.ArrivalHold, train.FastCaptureReward);
                if (stage != CourseGenerator.Stage.ArrivalHold)
                    Assert.True(train.FastCompletionBonus(100) > train.FastCompletionBonus(500));
                Assert.Equal(0, train.FastCompletionBonus(900));
                train.SetEvalPolicy(PolicyNetwork.CreateUntrained(608, ActionSpace.Size));
                Assert.False(train.RealMapSpeedSupervision || train.FastCaptureReward);
                Assert.Equal(0, train.FastCompletionBonus(100));
                var bench = new TrainingEnv(Config(stage, true));
                Assert.False(bench.RealMapSpeedSupervision || bench.FastCaptureReward);
            }

            float[] obs = new float[608], act = new float[8], reward = new float[1];
            byte[] done = new byte[1], trunc = new byte[1], flags = new byte[1], move = new byte[1];
            act[0] = 1;
            bool emitted = false;
            for (int trial = 0; trial < 8 && !emitted; trial++)
            {
                env.Reset(obs);
                for (int i = 0; i < 30; ++i)
                {
                    var player = env.AgentPlayer(0);
                    bool eligible = player.OnGround && obs[588] >= 0.5f && obs[602] >= 0.65f
                        && Vector3.Distance(player.Origin, env.AgentTarget(0)) > 192;
                    env.Step(act, obs, reward, done, trunc);
                    env.CopyTrainSupervision(flags, move);
                    if ((flags[0] & TrainingEnv.TrainSupFlagSpeedJumpOpp) != 0)
                    {
                        Assert.True(eligible);
                        emitted = true;
                        break;
                    }
                    if (done[0] != 0) break;
                }
            }
            Assert.True(emitted);
            var bot = env.AgentPlayer(0);
            bot.Origin = env.AgentSpawn(0);
            var intent = MoveIntent.Idle(env.AgentTarget(0));
            var field = env.World!.Bots.Neural!.Field;
            Vector3 heading = Vector3.Normalize(intent.GoalPos - bot.Origin);
            bot.Velocity = heading * 360;
            bot.Flags |= EntFlags.OnGround;
            Array.Clear(obs);
            obs[588] = obs[602] = 1;
            Assert.True(TrainingEnv.IsRealRunway(bot, intent, obs, default, field, null));
            var unsafeChoice = new SafetyVerificationResult(true, true, false, false, SafetyAlternativeKind.None, 0.1f);
            Assert.False(TrainingEnv.IsRealRunway(bot, intent, obs, unsafeChoice, field, null));
            intent.StopAtGoal = true;
            Assert.False(TrainingEnv.IsRealRunway(bot, intent, obs, default, field, null));
            intent.StopAtGoal = false;
            foreach (int offset in new[] { 4, 5 })
            {
                obs[NeuralObservation.OffPatch] = 1;
                obs[NeuralObservation.OffPatch + offset] = 1;
                Assert.False(TrainingEnv.IsRealRunway(bot, intent, obs, default, field, null));
                obs[NeuralObservation.OffPatch + offset] = 0;
            }
            obs[588] = 0;
            Assert.False(TrainingEnv.IsRealRunway(bot, intent, obs, default, field, null));
            obs[588] = 1;
            obs[602] = 0.5f;
            Assert.False(TrainingEnv.IsRealRunway(bot, intent, obs, default, field, null));
            obs[602] = 1;
            bot.Velocity *= -1;
            Assert.False(TrainingEnv.IsRealRunway(bot, intent, obs, default, field, null));
        }
        finally { env.Shutdown(); cv.Clear(); }
    }

    [NeedsMapsTheory("dance")]
    [InlineData(6)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(15)]
    public void TimedCameraBenchmark(int id)
    {
        var stage = (CourseGenerator.Stage)id;
        var cfg = Config(stage, true);
        cfg.DataRoot = Environment.GetEnvironmentVariable("VA_CTF_DATA") ?? TestPaths.Data;
        if (!Directory.Exists(Path.Combine(cfg.DataRoot, "maps")))
        {
            if (id == 15)
            {
                cfg.DataRoot = "";
                Assert.Throws<InvalidOperationException>(() => new TrainingEnv(cfg).Reset(new float[608]));
            }
            return;
        }
        cfg.MapList = "dance";
        cfg.MaxSteps = 1800;
        var policy = PolicyNetwork.Load(Environment.GetEnvironmentVariable("VA_CTF_POLICY")
            ?? Path.Combine(TestPaths.Data, "neural", "policy.vxpw"), out string? error);
        Assert.True(policy != null, error);
        TrainingEnv.ExtraCvars.Clear();
        if (id != 15)
            TrainingEnv.ExtraCvars["bot_neural_traversal_gaze"] = "1";
        try
        {
            (long ticks, double speed, double jerk, Vector3 end) Run()
            {
                var env = new TrainingEnv(cfg);
                env.SetEvalPolicy(policy);
                try
                {
                    float[] obs = new float[608], act = new float[8], reward = new float[1];
                    byte[] done = new byte[1], trunc = new byte[1];
                    env.Reset(obs);
                    env.ClearTelemetry();
                    int decisions = 0;
                    do
                    {
                        env.Step(act, obs, reward, done, trunc);
                        decisions++;
                    } while (decisions < cfg.MaxSteps && done[0] == 0 && trunc[0] == 0);
                    var tel = env.GetTelemetry();
                    if (id == 15)
                    {
                        Assert.True(tel.CtfCaptures > 0);
                        Assert.Equal(decisions * 4 * env.TickSeconds, tel.MeanCaptureSeconds, 3);
                        Assert.True(tel.AllYawJerkRms > 0 && tel.AllPitchJerkRms > 0);
                    }
                    var raw = env.GetRawTelemetry();
                    Assert.True(raw.CameraAll.Ticks > 0 && raw.AllMouse.Samples > 0);
                    Assert.True((raw.CameraAll.PitchUp60Ticks + raw.CameraAll.PitchDown60Ticks) * 100 < raw.CameraAll.Ticks);
                    Assert.Equal(0, raw.AllMouse.SkyTicks);
                    Assert.Equal(0, raw.CameraAll.Spin360Count);
                    return (raw.CameraAll.Ticks, raw.XySpeedSum, raw.AllMouse.YawRms, env.AgentOrigin(0));
                }
                finally { env.Shutdown(); }
            }
            var result = Run();
            if (id == 15) Assert.Equal(result, Run());
        }
        finally { TrainingEnv.ExtraCvars.Clear(); }
    }

    [Fact]
    public void LiveCtfCamera_IsDeterministicAcrossRepeatedRuns()
    {
        (int ticks, int extreme, int sky, int spins, double yawRms, double pitchRms) RunOnce()
        {
            int ticks = 0, extreme = 0, sky = 0, spins = 0;
            const float dt = 1f / 64f;
            var history = new Dictionary<BotBrain, CameraSample>();
            TrainingEnv.MouseMetrics metrics = default;
            int outTicks = 0, outExtreme = 0, outSky = 0, outSpins = 0;
            TrainingEnv.MouseMetrics outMetrics = default;
            new Wave23PathfindingAndDecisionTests(output).RunGauntlet(brain =>
            {
                if (brain is null)
                {
                    outTicks = ticks; outExtreme = extreme; outSky = sky; outSpins = spins; outMetrics = metrics;
                    ticks = extreme = sky = spins = 0;
                    metrics = default;
                    history.Clear();
                    return;
                }
                float pitch = QMath.NormalizeSignedAngle(brain.Bot.ViewAngles.X);
                var bot = brain.Bot;
                if (!history.TryGetValue(brain, out var prev))
                    history.Add(brain, prev = new CameraSample());
                if (Api.Clock.Time - prev.Time != dt || bot.LastTeleportTime != prev.Teleport
                    || bot.JumpPadCount > prev.Pads || Vector3.DistanceSquared(bot.Origin, prev.Origin) > 256f * 256f)
                {
                    prev.Spin.SeedAtZero();
                    prev.Mouse = default;
                }
                else
                {
                    float dyaw = TraversalController.WrapAngle180(bot.ViewAngles.Y - prev.Yaw);
                    prev.Mouse.Add(dyaw, pitch - prev.Pitch, dt, ref metrics);
                    if (prev.Spin.AddDelta(dt, dyaw)) spins++;
                }
                prev.Yaw = bot.ViewAngles.Y;
                prev.Pitch = pitch;
                prev.Origin = bot.Origin;
                prev.Pads = bot.JumpPadCount;
                prev.Teleport = bot.LastTeleportTime;
                prev.Time = Api.Clock.Time;
                ticks++;
                if (MathF.Abs(pitch) > 60f) extreme++;
                if (pitch < -35f && !(brain.LastControlMode == NeuralControlMode.CombatTracking
                    && brain.Enemy is { IsFreed: false, DeadState: DeadFlag.No } enemy
                    && enemy.Origin.Z > brain.Bot.Origin.Z + 16f)) sky++;
            });
            return (outTicks, outExtreme, outSky, outSpins, outMetrics.YawRms, outMetrics.PitchRms);
        }

        var first = RunOnce();
        var second = RunOnce();
        Assert.Equal(first, second);
        Assert.Equal(0, first.spins);
        Assert.Equal(0, first.sky);
    }
}
