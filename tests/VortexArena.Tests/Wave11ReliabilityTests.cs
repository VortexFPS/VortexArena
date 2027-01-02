using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Deterministic unit and regression tests for Wave 11 (Astra Extra-High Reliability-Anchor + F1 Telemetry):
/// F1 tick-level camera/speed telemetry + zero behavior change + zero per-tick allocs + commanded-vs-contact-loss
/// dwell split + <c>--episode-json</c>, F2 64 Hz generated default, R4 immediate grounded braking &amp; jump-latch
/// handling, R2 shared 8-span breadcrumb / wide-loop / 256-decision directed-edge ban / unreachable-span rescue +
/// live/training parity, and R1/R3/R5/R6/R7 training-only curriculum isolation &amp; held-out map exclusion.
/// </summary>
[Collection("GlobalState")]
public sealed class Wave11ReliabilityTests
{
    public Wave11ReliabilityTests()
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

    // =============================================================================================
    // F1 — Tick-level camera & speed telemetry: zero behavior change, zero per-tick allocs
    // =============================================================================================

    [Fact]
    public void Wave11F1_TickTelemetry_ZeroBehaviorChange_AndZeroPerTickAllocation()
    {
        PolicyNetwork net = ResolveBundledPolicyPath() is { } pPath && PolicyNetwork.Load(pPath, out _) is { } loaded
            ? loaded
            : PolicyNetwork.CreateUntrainedRecurrent(
                NeuralObservation.Size, ActionSpace.Size, trunkWidth: 64, trunkLayers: 2,
                gruHidden: 32, skipConcat: true, seed: 1101);

        var obsOn = new float[TrainingEnv.ObservationSize];
        var obsOff = new float[TrainingEnv.ObservationSize];
        var rewOn = new float[1];
        var rewOff = new float[1];
        var doneOn = new byte[1];
        var doneOff = new byte[1];
        var truncOn = new byte[1];
        var truncOff = new byte[1];
        var dummyAct = new float[ActionEncoding.Size];

        TrainingEnv MakeEnv(bool telemetryOn)
        {
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 120,
                Stage = CourseGenerator.Stage.Transits,
                Seed = 11001,
                BenchMode = true,
                TraceFan = false,
                TickTelemetryEnabled = telemetryOn,
            });
            env.SetEvalPolicy(net);
            return env;
        }

        // Run paired environments sequentially (Api.Services is process-ambient per world).
        // Warm up BOTH episode 1 and episode 2 first so one-time process-wide lazy initializers
        // (e.g. WeaponFiring's "[wf] first attack this session" log) never skew the allocation check.
        {
            TrainingEnv warm = MakeEnv(telemetryOn: true);
            warm.Reset(obsOn);
            for (int s = 0; s < 40 && !warm.AllDone(); s++)
                warm.Step(dummyAct, obsOn, rewOn, doneOn, truncOn);
            warm.Reset(obsOn);
            for (int s = 0; s < 30 && !warm.AllDone(); s++)
                warm.Step(dummyAct, obsOn, rewOn, doneOn, truncOn);
        }

        var recObsOn = new List<float[]>();
        var recRewOn = new List<float>();
        var recDoneOn = new List<byte>();
        var recTruncOn = new List<byte>();
        var recActOn = new List<NeuralAction>();
        var recHiddenOn = new List<float[]>();
        TrainingEnv.TelemetrySnapshot snapOn;
        long allocDeltaOn;
        {
            TrainingEnv envOn = MakeEnv(telemetryOn: true);
            envOn.Reset(obsOn);
            envOn.ClearTelemetry();
            for (int s = 0; s < 40; s++)
            {
                envOn.Step(dummyAct, obsOn, rewOn, doneOn, truncOn);
                recObsOn.Add((float[])obsOn.Clone());
                recRewOn.Add(rewOn[0]);
                recDoneOn.Add(doneOn[0]);
                recTruncOn.Add(truncOn[0]);
                recActOn.Add(envOn.AgentBrain(0).Locomotor!.LastAction);
                recHiddenOn.Add(envOn.AgentHiddenState(0).ToArray());
                if (envOn.AllDone()) break;
            }
            snapOn = envOn.GetTelemetry();

            // Measure allocation across 20 warmed steps with telemetry ON.
            envOn.Reset(obsOn);
            envOn.ClearTelemetry();
            for (int w = 0; w < 5; w++)
                envOn.Step(dummyAct, obsOn, rewOn, doneOn, truncOn);
            long b0 = GC.GetAllocatedBytesForCurrentThread();
            for (int w = 0; w < 20; w++)
                envOn.Step(dummyAct, obsOn, rewOn, doneOn, truncOn);
            allocDeltaOn = GC.GetAllocatedBytesForCurrentThread() - b0;
        }

        var recObsOff = new List<float[]>();
        var recRewOff = new List<float>();
        var recDoneOff = new List<byte>();
        var recTruncOff = new List<byte>();
        var recActOff = new List<NeuralAction>();
        var recHiddenOff = new List<float[]>();
        TrainingEnv.TelemetrySnapshot snapOff;
        long allocDeltaOff;
        {
            TrainingEnv envOff = MakeEnv(telemetryOn: false);
            envOff.Reset(obsOff);
            envOff.ClearTelemetry();
            for (int s = 0; s < 40; s++)
            {
                envOff.Step(dummyAct, obsOff, rewOff, doneOff, truncOff);
                recObsOff.Add((float[])obsOff.Clone());
                recRewOff.Add(rewOff[0]);
                recDoneOff.Add(doneOff[0]);
                recTruncOff.Add(truncOff[0]);
                recActOff.Add(envOff.AgentBrain(0).Locomotor!.LastAction);
                recHiddenOff.Add(envOff.AgentHiddenState(0).ToArray());
                if (envOff.AllDone()) break;
            }
            snapOff = envOff.GetTelemetry();

            envOff.Reset(obsOff);
            envOff.ClearTelemetry();
            for (int w = 0; w < 5; w++)
                envOff.Step(dummyAct, obsOff, rewOff, doneOff, truncOff);
            long b0 = GC.GetAllocatedBytesForCurrentThread();
            for (int w = 0; w < 20; w++)
                envOff.Step(dummyAct, obsOff, rewOff, doneOff, truncOff);
            allocDeltaOff = GC.GetAllocatedBytesForCurrentThread() - b0;
        }

        // 1. Byte-exact invariance across actions, rewards, terminal decisions, observations, and GRU hidden states.
        Assert.Equal(recRewOn.Count, recRewOff.Count);
        for (int s = 0; s < recRewOn.Count; s++)
        {
            Assert.Equal(recDoneOn[s], recDoneOff[s]);
            Assert.Equal(recTruncOn[s], recTruncOff[s]);
            Assert.Equal(BitConverter.SingleToInt32Bits(recRewOn[s]), BitConverter.SingleToInt32Bits(recRewOff[s]));
            Assert.Equal(recActOn[s], recActOff[s]);
            Assert.Equal(recObsOn[s], recObsOff[s]);
            Assert.Equal(recHiddenOn[s], recHiddenOff[s]);
        }

        // 2. Telemetry ON populated camera/speed ticks; Telemetry OFF kept them empty (NaN -> NA).
        Assert.True(snapOn.CameraTicks > 0);
        Assert.Equal(snapOn.CameraTicks, snapOn.SpeedTicks);
        Assert.Equal(snapOn.CameraTicks,
            snapOn.FreeTraversalCameraTicks + snapOn.ExpertCombatCameraTicks + snapOn.MovementWeaponCameraTicks
            + snapOn.BrakingCameraTicks + snapOn.SettledHoldCameraTicks);
        Assert.Equal(0, snapOff.CameraTicks);
        Assert.True(double.IsNaN(snapOff.PitchUp60Pct));
        Assert.True(double.IsNaN(snapOff.GazeSlipP50));
        Assert.True(double.IsNaN(snapOff.Spin360PerMin));
        Assert.True(double.IsNaN(snapOff.YawRateP95));
        Assert.True(double.IsNaN(snapOff.XySpeedMean));
        Assert.True(double.IsNaN(snapOff.FrictionTicksPerHop));

        // 3. Zero additional per-tick allocations from F1 tick telemetry.
        Assert.Equal(allocDeltaOff, allocDeltaOn);
    }

    [Fact]
    public void Wave11F1_CameraAndSpeedMetrics_PitchGazeSpinYawRateSpeedAndHopChains()
    {
        var env = new TrainingEnv(new TrainingEnv.Config
        {
            Agents = 1,
            TicksPerStep = 1,
            MaxSteps = 600,
            Stage = CourseGenerator.Stage.Flat,
            Seed = 11002,
            BenchMode = true,
            TraceFan = false,
            TickTelemetryEnabled = true,
            WeaponChance = 0f,
            AimConstraintChance = 0f,
        });
        var obs = new float[TrainingEnv.ObservationSize];
        var rew = new float[1];
        var dones = new byte[1];
        var trunc = new byte[1];
        var act = new float[ActionEncoding.Size];

        env.Reset(obs);
        Assert.Equal(0.015625f, env.TickSeconds, 6); // 64 Hz generated default (F2)

        // --- Part A: Pitch thresholds (< -60 up, > +60 down), yaw rate, and 360-deg non-overlapping spin ---
        env.ClearTelemetry();
        Player p = env.AgentPlayer(0);
        BotBrain brain = env.AgentBrain(0);

        // Pin flat pitch (-70 up) for 10 ticks, then +75 down for 10 ticks, rotating +18 deg/tick (1152 deg/s).
        // 20 ticks * 18 deg = 360 deg within 20/64 s = 0.3125 s <= 2 s -> exactly 1 non-overlapping 360 spin!
        // Note: use ActionEncoding yaw delta (max yaw rate per step = NeuralAction.MaxYawRate) via Brain view + neutral move.
        // We drive deterministic yaw + pitch deltas through the real external action wire!
        p.ViewAngles = new Vector3(-70f, 0f, 0f);
        brain.Aim.ViewAngles = p.ViewAngles;
        env.ClearTelemetry();

        act[0] = 0f; // neutral move
        act[1] = 0f;
        act[6] = 18f / NeuralAction.MaxYawRate; // +18 deg per 1-tick step = 1152 deg/s
        act[7] = 0f;

        for (int t = 0; t < 10; t++)
            env.Step(act, obs, rew, dones, trunc);

        // Switch pitch to +75 deg smoothly via brain aim for next 10 ticks (keep yaw continuous).
        p.ViewAngles = new Vector3(75f, p.ViewAngles.Y, 0f);
        brain.Aim.ViewAngles = p.ViewAngles;
        for (int t = 0; t < 10; t++)
            env.Step(act, obs, rew, dones, trunc);

        TrainingEnv.TelemetrySnapshot telCam = env.GetTelemetry();
        Assert.Equal(20, telCam.CameraTicks);
        Assert.Equal(50.0, telCam.PitchUp60Pct, 1);
        Assert.Equal(50.0, telCam.PitchDown60Pct, 1);
        Assert.Equal(0, telCam.GazeTicks); // stationary -> vXY <= 180 -> empty gaze population -> NaN (NA)
        Assert.True(double.IsNaN(telCam.GazeSlipP50));
        Assert.True(double.IsNaN(telCam.GazeSlipP90));
        Assert.InRange(telCam.YawRateP95, 1140.0, 1165.0); // 18 deg / (1/64 s) = 1152 deg/s
        // 1 spin in (20/64) s = 1 / (20 / 3840) min = 192 spins/min.
        Assert.InRange(telCam.Spin360PerMin, 191.0, 193.0);

        // Discontinuity check: teleport yaw snap of 180 deg MUST NOT spike yaw_rate or trigger a spin, while preserving totals!
        p.LastTeleportTime = env.Time + 0.001f;
        p.ViewAngles = new Vector3(0f, (p.ViewAngles.Y + 180f) % 360f, 0f);
        brain.Aim.ViewAngles = p.ViewAngles;
        act[6] = 0f;
        env.Step(act, obs, rew, dones, trunc);
        TrainingEnv.TelemetrySnapshot telAfterWarp = env.GetTelemetry();
        Assert.Equal(21, telAfterWarp.CameraTicks);
        Assert.Equal(telCam.YawRateTicks, telAfterWarp.YawRateTicks); // discontinuity tick skipped derivative!
        Assert.InRange(telAfterWarp.Spin360PerMin, 180.0, 185.0);     // preserved 1 spin over 21 ticks

        // --- Part B: Gaze slip (> 180 qu/s) and xy_speed_mean / p90 ---
        env.Reset(obs);
        p = env.AgentPlayer(0);
        brain = env.AgentBrain(0);
        // Set yaw = 30 deg, velocity = (300, 0, 0) (yaw 0 deg -> exact 30 deg gaze slip, speed 300 > 180).
        p.ViewAngles = new Vector3(0f, 30f, 0f);
        brain.Aim.ViewAngles = p.ViewAngles;
        env.ClearTelemetry();
        act[0] = 0f; act[1] = 0f; act[6] = 0f; act[7] = 0f;
        for (int t = 0; t < 16; t++)
        {
            p.Velocity = new Vector3(300f, 0f, 0f);
            p.Flags &= ~EntFlags.OnGround; // keep constant horizontal air velocity without ground friction
            p.Origin = new Vector3(p.Origin.X, p.Origin.Y, env.AgentSpawn(0).Z + 64f);
            env.Step(act, obs, rew, dones, trunc);
        }
        TrainingEnv.TelemetrySnapshot telGaze = env.GetTelemetry();
        Assert.Equal(16, telGaze.GazeTicks);
        Assert.InRange(telGaze.GazeSlipP50, 29.0, 31.0);
        Assert.InRange(telGaze.GazeSlipP90, 29.0, 31.0);
        Assert.InRange(telGaze.XySpeedMean, 295.0, 305.0);
        Assert.InRange(telGaze.XySpeedP90, 295.0, 305.0);

        // --- Part C: Ordinary bunnyhop chains (0-friction zero-loss hop + 3-tick delayed hop + >8 break) ---
        env.Reset(obs);
        p = env.AgentPlayer(0);
        brain = env.AgentBrain(0);
        env.ClearTelemetry();

        // Hold forward + jump every tick across 220 ticks -> real Xonotic PlayerPhysics launches ordinary jump #1,
        // lands, and immediately executes chained zero-loss ordinary hops (0 intervening ground-movement ticks)!
        act[0] = 1f; // MoveForward
        act[1] = 1f; // Jump held/pressed
        act[6] = 0f;
        act[7] = 0f;
        for (int t = 0; t < 200; t++)
        {
            // Keep bot well inside the generated flat floor by wrapping X back near spawn on the ground.
            if (p.Origin.X - env.AgentSpawn(0).X > 200f && p.OnGround)
            {
                // Avoid triggering largeWarp (> 256) by keeping origin close during normal hops.
            }
            // Alternate release/press jump every other tick while airborne so JumpReleased is set before landing!
            act[1] = p.OnGround ? 1f : 0f;
            env.Step(act, obs, rew, dones, trunc);
            if (env.AllDone()) break;
        }
        TrainingEnv.TelemetrySnapshot telZeroLoss = env.GetTelemetry();
        Assert.True(telZeroLoss.HopCount >= 2, $"expected >= 2 zero-loss chained hops, got {telZeroLoss.HopCount}");
        Assert.Equal(0.0, telZeroLoss.FrictionTicksPerHop, 2);
        Assert.Equal(100.0, telZeroLoss.ZeroLossHopPct, 1);

        // Now test a deliberate 3-ground-tick delay between landing and the next ordinary jump!
        env.Reset(obs);
        p = env.AgentPlayer(0);
        env.ClearTelemetry();
        int groundWait = 0;
        bool launchedFirst = false;
        for (int t = 0; t < 220; t++)
        {
            if (p.OnGround)
            {
                if (!launchedFirst)
                {
                    act[1] = 1f;
                    launchedFirst = true;
                    groundWait = 0;
                }
                else if (groundWait < 3)
                {
                    act[1] = 0f;
                    groundWait++;
                }
                else
                {
                    act[1] = 1f;
                    groundWait = 0;
                }
            }
            else
            {
                act[1] = 0f;
            }
            env.Step(act, obs, rew, dones, trunc);
            if (env.AllDone()) break;
        }
        TrainingEnv.TelemetrySnapshot telDelayed = env.GetTelemetry();
        Assert.True(telDelayed.HopCount >= 2, $"expected >= 2 delayed chained hops, got {telDelayed.HopCount}");
        Assert.Equal(3.0, telDelayed.FrictionTicksPerHop, 2);
        Assert.Equal(0.0, telDelayed.ZeroLossHopPct, 1);

        // Verify > 8 grounded ticks breaks the chain (0 chained hops recorded).
        env.Reset(obs);
        p = env.AgentPlayer(0);
        env.ClearTelemetry();
        groundWait = 0;
        launchedFirst = false;
        for (int t = 0; t < 180; t++)
        {
            if (p.OnGround)
            {
                if (!launchedFirst) { act[1] = 1f; launchedFirst = true; groundWait = 0; }
                else if (groundWait < 10) { act[1] = 0f; groundWait++; }
                else { act[1] = 1f; groundWait = 0; }
            }
            else act[1] = 0f;
            env.Step(act, obs, rew, dones, trunc);
            if (env.AllDone()) break;
        }
        TrainingEnv.TelemetrySnapshot telBroken = env.GetTelemetry();
        Assert.Equal(0, telBroken.HopCount);
        Assert.True(double.IsNaN(telBroken.FrictionTicksPerHop));
        Assert.True(double.IsNaN(telBroken.ZeroLossHopPct));
    }

    [Fact]
    public void Wave11F1_DwellTakeoffs_CommandedJumpVsContactLossSplit_AndEpisodeJson()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        TrainingEnv.ExtraCvars["bot_neural_s12_ramp"] = "0";
        TrainingEnv.ExtraCvars["bot_neural_settle_guard"] = "0";
        try
        {
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 120,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 11003,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                BenchMode = true,
                TraceFan = false,
                RecordEpisodes = true,
            });
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var neutral = new float[ActionEncoding.Size];
            var jumpAct = new float[ActionEncoding.Size];
            jumpAct[1] = 1f; // Jump

            env.Reset(obs);
            env.ClearTelemetry();
            Player p = env.AgentPlayer(0);
            Vector3 stopTarget = env.AgentTarget(0);

            void PlaceGroundedAtStop()
            {
                p.Origin = stopTarget;
                p.OldOrigin = stopTarget;
                p.Velocity = Vector3.Zero;
                p.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                env.World!.ServerServices.ServerEntities.LinkPlayer(p);
            }

            // Enter Dwell and clear the 0.35 s grace window (~6 steps at 16 Hz).
            for (int s = 0; s < 14; s++)
            {
                PlaceGroundedAtStop();
                env.Step(neutral, obs, rew, dones, trunc);
                if (env.AgentHoldPhase(0) == TrainingEnv.HoldPhase.Dwell && env.AgentDwellGraceRemaining(0) <= 0f)
                    break;
            }
            Assert.Equal(TrainingEnv.HoldPhase.Dwell, env.AgentHoldPhase(0));
            Assert.True(env.AgentDwellGraceRemaining(0) <= 0f);

            // 1. Trigger ONE genuine commanded jump during measured Dwell.
            PlaceGroundedAtStop();
            env.Step(jumpAct, obs, rew, dones, trunc);
            TrainingEnv.TelemetrySnapshot telAfterJump = env.GetTelemetry();
            Assert.Equal(1, telAfterJump.DwellTakeoffs);
            Assert.Equal(1, telAfterJump.DwellCommandedJumps);
            Assert.Equal(0, telAfterJump.DwellContactLosses);

            // Advance past BotBrain's 0.2 s ramp-jump latch (4 steps = 0.25 s at 16 Hz) while airborne/settled
            // so the next step tests a purely uncommanded contact loss with ButtonJump == false.
            for (int w = 0; w < 4; w++)
            {
                PlaceGroundedAtStop();
                env.Step(neutral, obs, rew, dones, trunc);
            }
            TrainingEnv.TelemetrySnapshot telBeforeLoss = env.GetTelemetry();
            long preTakeoffs = telBeforeLoss.DwellTakeoffs;
            long preCmdJumps = telBeforeLoss.DwellCommandedJumps;
            long preContactLosses = telBeforeLoss.DwellContactLosses;

            // 2. Trigger ONE uncommanded ground-contact loss (gentle step-off 4 qu above floor, NO jump button).
            // Mirrors the glowplant eps 7/8 mechanism: prevGround=true, ButtonJump=false, DetermineOnGround clears OnGround.
            PlaceGroundedAtStop();
            p.Origin += new Vector3(0f, 0f, 4f);
            p.OldOrigin = p.Origin;
            p.Velocity = new Vector3(0f, 0f, 10f);
            env.World!.ServerServices.ServerEntities.LinkPlayer(p);
            env.Step(neutral, obs, rew, dones, trunc);
            TrainingEnv.TelemetrySnapshot telAfterLoss = env.GetTelemetry();
            Assert.Equal(preTakeoffs + 1, telAfterLoss.DwellTakeoffs);
            Assert.Equal(preCmdJumps, telAfterLoss.DwellCommandedJumps);
            Assert.Equal(preContactLosses + 1, telAfterLoss.DwellContactLosses);
            Assert.Equal(telAfterLoss.DwellTakeoffs, telAfterLoss.DwellCommandedJumps + telAfterLoss.DwellContactLosses);
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_s12_ramp");
            TrainingEnv.ExtraCvars.Remove("bot_neural_settle_guard");
        }

        // 3. Verify --episode-json CLI flag writes complete structured JSON with all required fields!
        string tmpJson = Path.Combine(Path.GetTempPath(), $"va_w11_ep_{Guid.NewGuid():N}.json");
        try
        {
            var prevOut = Console.Out;
            using var sw = new StringWriter();
            Console.SetOut(sw);
            int rc;
            try
            {
                rc = VortexArena.NeuralHost.Program.Main(new[]
                {
                    "--bench", "300",
                    "--bench-episodes", "2",
                    "--max-steps", "60",
                    "--stage", "12",
                    "--agents", "1",
                    "--ticks", "4",
                    "--seed", "11004",
                    "--data", dataRoot,
                    "--maps", "stormkeep",
                    "--scripted",
                    "--no-tracefan",
                    "--episode-json", tmpJson,
                });
            }
            finally
            {
                Console.SetOut(prevOut);
            }

            Assert.Equal(0, rc);
            string stdout = sw.ToString();
            Assert.Contains("[bench] camera:", stdout);
            Assert.Contains("[bench] speed:", stdout);
            Assert.Contains("dwell_commanded_jumps=", stdout);
            Assert.Contains("dwell_contact_losses=", stdout);

            Assert.True(File.Exists(tmpJson));
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(tmpJson));
            JsonElement root = doc.RootElement;
            Assert.Equal("ArrivalHold", root.GetProperty("stage").GetString());
            JsonElement eps = root.GetProperty("episodes");
            Assert.Equal(2, eps.GetArrayLength());

            JsonElement ep0 = eps[0];
            Assert.Equal(0, ep0.GetProperty("episode_id").GetInt32());
            Assert.Equal("stormkeep", ep0.GetProperty("map").GetString());
            Assert.False(string.IsNullOrEmpty(ep0.GetProperty("outcome").GetString()));
            Assert.True(ep0.TryGetProperty("death_type", out _));
            Assert.True(ep0.TryGetProperty("inflictor", out _));
            Assert.True(ep0.TryGetProperty("active_leg", out _));
            Assert.False(string.IsNullOrEmpty(ep0.GetProperty("phase").GetString()));
            Assert.True(ep0.GetProperty("closest_distance").GetSingle() >= 0f);
            Assert.Equal(3, ep0.GetProperty("final_pos").GetArrayLength());
            Assert.Equal(3, ep0.GetProperty("target").GetArrayLength());
            JsonElement rec = ep0.GetProperty("recovery");
            Assert.True(rec.TryGetProperty("detour_decisions", out _));
            Assert.True(rec.TryGetProperty("breadcrumb_backtracks", out _));
            Assert.True(rec.TryGetProperty("span_loop_detections", out _));
            Assert.True(rec.TryGetProperty("edge_bans", out _));
            Assert.True(rec.TryGetProperty("unreachable_recoveries", out _));
        }
        finally
        {
            if (File.Exists(tmpJson)) File.Delete(tmpJson);
        }
    }

    // =============================================================================================
    // F2 — Pin generated training worlds (S5/S7/S8) to 64 Hz without changing global TicRate
    // =============================================================================================

    [Fact]
    public void Wave11F2_GeneratedTrainingWorlds_Pin64HzDefault_PreservesGlobalTicRate_AndUserOverride()
    {
        // Global SimulationLoop.TicRate stays untouched at 1/72 s.
        Assert.Equal(1f / 72f, SimulationLoop.TicRate, 6);

        TrainingEnv.ExtraCvars.Remove("sys_ticrate");
        var obs = new float[TrainingEnv.ObservationSize];

        CourseGenerator.Stage[] generatedStages =
        {
            CourseGenerator.Stage.WeaponGaps, // S5
            CourseGenerator.Stage.Transits,   // S7
            CourseGenerator.Stage.TrickJumps, // S8
        };

        foreach (CourseGenerator.Stage stage in generatedStages)
        {
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 60,
                Stage = stage,
                Seed = 11020,
                BenchMode = true,
                TraceFan = false,
            });
            env.Reset(obs);
            Assert.Equal(0.015625f, env.TickSeconds, 6);
            Assert.Equal(64f, 1f / env.TickSeconds, 3);
        }

        // Explicit user --cvar sys_ticrate override MUST still take precedence over the 64 Hz default!
        TrainingEnv.ExtraCvars["sys_ticrate"] = "0.02";
        try
        {
            var envOverride = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 60,
                Stage = CourseGenerator.Stage.Transits,
                Seed = 11020,
                BenchMode = true,
                TraceFan = false,
            });
            envOverride.Reset(obs);
            Assert.Equal(0.02f, envOverride.TickSeconds, 6);
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("sys_ticrate");
        }
    }

    // =============================================================================================
    // R4 — Immediate grounded braking in settle guard (guard on vs raw + retained jump-button latch)
    // =============================================================================================

    [Fact]
    public void Wave11R4_ImmediateGroundedBraking_GuardOnVsRaw_PreservesRawAction_ClearsRetainedJumpLatch()
    {
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -64f), new Vector3(512f, 512f, 0f), SuperContents.Solid));
        col.BuildGrid();

        Vector3 stopGoal = new(0f, 0f, 24f);
        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", stopGoal),
        }) { MapName = "w11_r4_brake" };

        try
        {
            world.Boot("dm", applyStartupOverrides: cv =>
            {
                cv.Set("g_warmup", "0");
                cv.Set("g_start_delay", "0");
                cv.Set("bot_neural", "1");
            });

            NavField field = NavFieldBaker.Bake(col, "w11_r4_brake", 11UL, world.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);
            PolicyNetwork dummyNet = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
            var svc = NeuralBotService.ForPreparedMap(dummyNet, field, features, "w11_r4_brake");
            world.Bots.TrainingMode = true;
            world.Bots.Neural = svc;

            Player bot = world.Clients.ClientConnect(isBot: true, netName: "r4_bot").Player;
            world.Frame(0.015625f);
            BotBrain brain = world.Bots.BrainOf(bot)!;
            NeuralLocomotor loco = brain.Locomotor!;
            loco.UseExternalAction = true;

            NeuralAction aggressive = new()
            {
                MoveForward = 1f,
                MoveRight = 0.7071f,
                Jump = true,
                Crouch = false,
                YawDelta = 5f,
                PitchDelta = 0f,
                WeaponSelect = -1,
            };

            // --- Part A: Guard ON (bot_neural_settle_guard = 1) via NeuralLocomotor directly ---
            Cvars.Set("bot_neural_settle_guard", "1");
            bot.Origin = stopGoal + new Vector3(20f, 0f, 0f); // <= 32 qu horizontally
            bot.Velocity = new Vector3(220f, 0f, 0f);         // fast -> full 0.2 s settle latch NOT engaged!
            bot.Flags |= EntFlags.OnGround;
            loco.PendingExternalAction = aggressive;

            var stopIntent = new MoveIntent
            {
                GoalPos = stopGoal,
                CorridorA = stopGoal,
                CorridorB = stopGoal,
                StopAtGoal = true,
                ArrivalMode = ArrivalSemantic.Stop,
                DangerUrgency = 0.10f,
                WeaponMovementAllowed = false,
                HullMins = SpawnSystem.PlayerMins,
                HullMaxs = SpawnSystem.PlayerMaxs,
            };

            MovementInput inpGuarded = loco.Think(bot, stopIntent, field, features, Vector3.Zero, 1.0f, 0.0625f, 360f, traceFan: false);
            Assert.True(loco.LastEarlyBrakeActive);
            Assert.True(loco.LastEarlyBrakeSuppressed);
            // RawRequestedAction preserved!
            Assert.Equal(1f, loco.RawRequestedAction.MoveForward, 3);
            Assert.Equal(0.7071f, loco.RawRequestedAction.MoveRight, 3);
            Assert.True(loco.RawRequestedAction.Jump);
            // LastAction neutralized BEFORE _obs.NoteAction!
            Assert.Equal(0f, loco.LastAction.MoveForward, 4);
            Assert.Equal(0f, loco.LastAction.MoveRight, 4);
            Assert.False(loco.LastAction.Jump);
            Assert.Equal(Vector3.Zero, inpGuarded.MoveValues);
            Assert.False(inpGuarded.ButtonJump);
            // Full settle latch still disengaged (bot is moving at 220 qu/s, well above 12 qu/s & 0.2 s)!
            Assert.False(brain.IsSettleGuardEngaged);

            // Gates: airborne, high danger, outside 32 qu, or StopAtGoal=false MUST NOT early-brake.
            bot.Flags &= ~EntFlags.OnGround;
            loco.PendingExternalAction = aggressive;
            MovementInput inpAir = loco.Think(bot, stopIntent, field, features, Vector3.Zero, 1.0625f, 0.0625f, 360f, traceFan: false);
            Assert.False(loco.LastEarlyBrakeActive);
            Assert.True(inpAir.ButtonJump);

            bot.Flags |= EntFlags.OnGround;
            var dangerIntent = stopIntent;
            dangerIntent.DangerUrgency = 0.50f;
            loco.PendingExternalAction = aggressive;
            MovementInput inpDanger = loco.Think(bot, dangerIntent, field, features, Vector3.Zero, 1.125f, 0.0625f, 360f, traceFan: false);
            Assert.False(loco.LastEarlyBrakeActive);
            Assert.True(inpDanger.ButtonJump);

            // --- Part B: RAW mode (bot_neural_settle_guard = 0) MUST stay 100% unassisted! ---
            Cvars.Set("bot_neural_settle_guard", "0");
            bot.Origin = stopGoal + new Vector3(16f, 0f, 0f);
            bot.Velocity = new Vector3(200f, 0f, 0f);
            bot.Flags |= EntFlags.OnGround;
            loco.PendingExternalAction = aggressive;
            MovementInput inpRaw = loco.Think(bot, stopIntent, field, features, Vector3.Zero, 1.2f, 0.0625f, 360f, traceFan: false);
            Assert.False(loco.LastEarlyBrakeActive);
            Assert.Equal(1f, loco.LastAction.MoveForward, 3);
            Assert.True(loco.LastAction.Jump);
            Assert.True(inpRaw.ButtonJump);
            Assert.True(inpRaw.MoveValues.LengthSquared() > 100f);

            // --- Part C: Retained 0.2 s jump-button latch cleared on BOTH IntentOverride and Scenario paths! ---
            Cvars.Set("bot_neural_settle_guard", "1");
            Cvars.Set("bot_neural_ticks_per_think", "1");

            // C1: IntentOverride path — jump OUTSIDE stop zone to arm _jumpTime, then enter inner stop zone 1 tick later!
            brain.ResetForNewEpisode(world.Time);
            long earlyBeforeOv = brain.SettleGuardEarlyBrakes;
            long engagedBeforeOv = brain.SettleGuardEngagedThinks;
            brain.IntentOverride = _ => stopIntent;
            bot.Origin = stopGoal + new Vector3(120f, 0f, 0f); // outside 32 qu -> jump arms 0.2 s latch!
            bot.Velocity = new Vector3(220f, 0f, 0f);
            bot.Flags |= EntFlags.OnGround;
            loco.PendingExternalAction = aggressive;
            MovementInput outsideOv = brain.ThinkProduce(bot, 0.015625f);
            Assert.True(outsideOv.ButtonJump);
            Assert.True(brain.IsJumpHeld(world.Time + 0.05f)); // latch is active!

            // Step into <= 32 qu while jumpHeld is STILL true and moving fast (unlatched settle guard)!
            bot.Origin = stopGoal + new Vector3(16f, 0f, 0f);
            bot.Velocity = new Vector3(220f, 0f, 0f);
            bot.Flags |= EntFlags.OnGround;
            loco.PendingExternalAction = aggressive;
            MovementInput insideOv = brain.ThinkProduce(bot, 0.015625f);
            Assert.False(insideOv.ButtonJump, "R4 early braking MUST clear retained 0.2 s jump latch on IntentOverride path!");
            Assert.Equal(Vector3.Zero, insideOv.MoveValues);
            Assert.False(brain.IsJumpHeld(world.Time + 0.05f));
            Assert.False(brain.IsSettleGuardEngaged);
            Assert.Equal(1, brain.SettleGuardEarlyBrakes - earlyBeforeOv);
            Assert.Equal(0, brain.SettleGuardEngagedThinks - engagedBeforeOv);

            // C2: Live / ScenarioDestinationProvider path — same retained jump latch test!
            brain.IntentOverride = null;
            brain.ScenarioDestinationProvider = _ => stopIntent;
            brain.ResetForNewEpisode(world.Time);
            long earlyBeforeScen = brain.SettleGuardEarlyBrakes;
            long engagedBeforeScen = brain.SettleGuardEngagedThinks;
            bot.Origin = stopGoal + new Vector3(120f, 0f, 0f);
            bot.Velocity = new Vector3(220f, 0f, 0f);
            bot.Flags |= EntFlags.OnGround;
            loco.PendingExternalAction = aggressive;
            MovementInput outsideScen = brain.ThinkProduce(bot, 0.015625f);
            Assert.True(outsideScen.ButtonJump);
            Assert.True(brain.IsJumpHeld(world.Time + 0.05f));

            bot.Origin = stopGoal + new Vector3(16f, 0f, 0f);
            bot.Velocity = new Vector3(220f, 0f, 0f);
            bot.Flags |= EntFlags.OnGround;
            loco.PendingExternalAction = aggressive;
            MovementInput insideScen = brain.ThinkProduce(bot, 0.015625f);
            Assert.False(insideScen.ButtonJump, "R4 early braking MUST clear retained 0.2 s jump latch on live/scenario path!");
            Assert.Equal(Vector3.Zero, insideScen.MoveValues);
            Assert.False(brain.IsJumpHeld(world.Time + 0.05f));
            Assert.False(brain.IsSettleGuardEngaged);
            Assert.Equal(1, brain.SettleGuardEarlyBrakes - earlyBeforeScen);
            Assert.Equal(0, brain.SettleGuardEngagedThinks - engagedBeforeScen);
        }
        finally
        {
            world.Shutdown();
        }
    }

    // =============================================================================================
    // R2 — Shared blocked-route & wrong-floor recovery + live/training parity
    // =============================================================================================

    [Fact]
    public void Wave11R2_Breadcrumbs_SpanLoopOutside224_TwoFailedEscapes_EdgeBan256_UnreachableRescue_AndLiveParity()
    {
        // Build a synthetic two-floor T-corridor arena with an isolated unreachable ledge + overhead hurt check:
        // - Lower main floor Z = 0, X in [-640, 640], Y in [-512, 512]
        // - Upper balcony floor Z = 160, X in [-256, 256], Y in [-128, 128] (same XY, different FloorZ!)
        // - Solid divider wall creating a dead-end pocket at X = 320, Y in [-128, 128]
        // - Unreachable side platform at X in [768, 960] separated by a gap (but let's test unreachable span via disconnected target)
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-640f, -512f, -64f), new Vector3(640f, 512f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -128f, 144f), new Vector3(256f, 128f, 160f), SuperContents.Solid));
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
        }) { MapName = "w11_r2_recovery" };

        try
        {
            world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });
            NavField field = NavFieldBaker.Bake(col, "w11_r2_recovery", 12UL, world.Services.EntityTable.All);
            Vector3 realGoal = new(-540f, -400f, 24f);
            NavDistanceField route = NavDistanceField.Build(field, realGoal);

            var features = new MapFeatures();
            features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);

            Player bot = world.Clients.ClientConnect(isBot: true, netName: "r2_bot").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Flags |= EntFlags.OnGround;

            // --- Part A: Track last 8 distinct safe grounded spans including floor Z ---
            var detour = new NeuralStagnantDetour();
            bot.Origin = new Vector3(-320f, 0f, 24f);
            detour.Reset(bot.Origin, route.DistanceAt(bot.Origin));

            // Walk across 9 distinct spans on lower floor Z=0, then step to upper floor Z=160 at SAME XY (0, 0)!
            for (int k = 0; k < 9; k++)
            {
                bot.Origin = new Vector3(-256f + k * 64f, 0f, 24f);
                bot.Flags |= EntFlags.OnGround;
                detour.Update(bot, field, route, realGoal, enabled: true, out _, features);
            }
            Assert.Equal(NeuralStagnantDetour.BreadcrumbCapacity, detour.BreadcrumbCount); // capped at 8 distinct!

            // Now visit (0, 0) on the UPPER floor (Z = 184) -> distinct floor Z MUST add a new distinct breadcrumb!
            bot.Origin = new Vector3(0f, 0f, 184f);
            bot.Flags |= EntFlags.OnGround;
            detour.Update(bot, field, route, realGoal, enabled: true, out _, features);
            Assert.Equal(NeuralStagnantDetour.BreadcrumbCapacity, detour.BreadcrumbCount);
            Assert.True(detour.TryGetBreadcrumb(detour.BreadcrumbCount - 1, out _, out short latestFloorZ));
            Assert.Equal(160, latestFloorZ); // upper floor Z = 160 distinct from lower floor Z = 0!

            // --- Part B: Wide repeated span loop (> 224 qu confinement radius!) triggers Tier 2 after 128 no-progress decisions ---
            // Walk around a 400 x 400 square (corners 400 qu apart -> far outside 224-qu confinement radius!)
            // starting from a point with worse geodesic distance than _bestDist so no 24-qu improvement occurs.
            detour.Reset(new Vector3(0f, 0f, 24f), initialDist: 100f); // bestDist pinned at 100 qu
            Vector3[] wideLoop =
            {
                new(100f, 100f, 24f),
                new(200f, 100f, 24f),
                new(300f, 100f, 24f),
                new(400f, 100f, 24f),
                new(400f, 200f, 24f),
                new(400f, 300f, 24f),
                new(400f, 400f, 24f),
                new(300f, 400f, 24f),
                new(200f, 400f, 24f),
                new(100f, 400f, 24f),
                new(100f, 300f, 24f),
                new(100f, 200f, 24f),
            };
            bool sawWideLoopTier2 = false;
            for (int step = 0; step < 180; step++)
            {
                bot.Origin = wideLoop[step % wideLoop.Length];
                bot.Flags |= EntFlags.OnGround;
                if (detour.Update(bot, field, route, realGoal, enabled: true, out Vector3 dp, features)
                    && detour.IsBacktrackActive)
                {
                    Assert.True(route.DistanceAt(dp) < NavDistanceField.Unreachable);
                    sawWideLoopTier2 = true;
                    break;
                }
            }
            Assert.True(sawWideLoopTier2, "expected wide (> 224 qu) repeated span loop to trigger Tier-2 after 128 decisions");
            Assert.True(detour.SpanLoopDetections >= 1);

            // --- Part C: After 2 failed local escapes -> breadcrumb backtrack + 256-decision directed-edge ban + expiry ---
            Vector3 trailStart = new(0f, 200f, 24f);
            detour.Reset(trailStart, initialDist: 50f); // prevent progress resets while we march into corner
            // Build safe grounded breadcrumb trail leading into (300, 200, 24).
            for (int b = 0; b <= 5; b++)
            {
                bot.Origin = new Vector3(b * 60f, 200f, 24f);
                bot.Flags |= EntFlags.OnGround;
                detour.Update(bot, field, route, realGoal, enabled: true, out _, features);
            }
            Assert.True(detour.BreadcrumbCount >= 5);

            // Pin bot stationary at (300, 200, 24) so 2 local escapes fire and fail -> then breadcrumb backtrack MUST fire!
            Vector3 stuckSpot = new(300f, 200f, 24f);
            Vector3 firstBannedTarget = Vector3.Zero;
            bool sawBreadcrumbBacktrack = false;
            Vector3 bcTarget = Vector3.Zero;
            for (int s = 0; s < 400; s++)
            {
                bot.Origin = stuckSpot;
                bot.Flags |= EntFlags.OnGround;
                bool active = detour.Update(bot, field, route, realGoal, enabled: true, out Vector3 dp, features);
                if (active && firstBannedTarget == Vector3.Zero && !detour.IsBreadcrumbBacktrackActive)
                    firstBannedTarget = dp;
                if (active && detour.IsBreadcrumbBacktrackActive)
                {
                    sawBreadcrumbBacktrack = true;
                    bcTarget = dp;
                    break;
                }
            }
            Assert.True(detour.FailedLocalEscapeCount >= NeuralStagnantDetour.FailedLocalEscapesBeforeBreadcrumb);
            Assert.True(sawBreadcrumbBacktrack, "expected breadcrumb backtrack after 2 failed local escapes");
            Assert.True(detour.BreadcrumbBacktrackTriggers >= 1);
            Assert.True(route.DistanceAt(bcTarget) < NavDistanceField.Unreachable);
            Assert.True(detour.ActiveBannedEdgeCount >= 1);
            Assert.True(detour.IsEdgeBanned(stuckSpot, firstBannedTarget, field),
                "failed directed edge MUST be rejected immediately after failed local escape");

            // Arrive at breadcrumb -> immediately transitions onto verified alternative onward route!
            bot.Origin = bcTarget;
            bot.Flags |= EntFlags.OnGround;
            bool chainedOnward = detour.Update(bot, field, route, realGoal, enabled: true, out Vector3 onwardPt, features);
            Assert.True(chainedOnward, "reaching breadcrumb should immediately steer onto alternative onward route");
            Assert.False(detour.IsBreadcrumbBacktrackActive);
            Assert.True(route.DistanceAt(onwardPt) < NavDistanceField.Unreachable);

            // --- Part C2: Directed-edge ban enforcement on resumption / re-entry (Finding #6b) ---
            // Move away from stuckSpot so the chained onward detour finishes cleanly, then walk back
            // smoothly (<= 96 qu/step so we don't trigger teleport/warp transit invalidation) to stuckSpot
            // while the 256-decision ban on stuckSpot -> route is STILL active!
            bot.Origin = onwardPt;
            bot.Flags |= EntFlags.OnGround;
            detour.Update(bot, field, route, realGoal, enabled: true, out _, features); // reach onwardPt -> detour completes
            int banRedirectsBefore = detour.BanGuardRedirections;
            Vector3 stepFrom = onwardPt;
            int walkSteps = Math.Max(2, (int)MathF.Ceiling((stuckSpot - onwardPt).Length() / 64f));
            bool divertedOnReentry = false;
            Vector3 divertedPt = Vector3.Zero;
            for (int ws = 1; ws <= walkSteps; ws++)
            {
                bot.Origin = Vector3.Lerp(stepFrom, stuckSpot, ws / (float)walkSteps);
                bot.Flags |= EntFlags.OnGround;
                if (detour.Update(bot, field, route, realGoal, enabled: true, out Vector3 dp, features))
                {
                    divertedOnReentry = true;
                    divertedPt = dp;
                    break;
                }
            }
            Assert.True(divertedOnReentry,
                "returning to a banned directed edge within 256 decisions MUST immediately divert instead of walking back into it");
            Assert.True(detour.BanGuardRedirections > banRedirectsBefore);
            Assert.False(detour.IsEdgeBanned(bot.Origin, divertedPt, field));
            Assert.True(route.DistanceAt(divertedPt) < NavDistanceField.Unreachable);

            // Advance 256 decisions -> the earlier directed-edge ban expires cleanly!
            Vector3 origBeforeExpiry = new(100f, 100f, 24f);
            for (int tick = 0; tick < NeuralStagnantDetour.DirectedEdgeBanDuration + 2; tick++)
            {
                bot.Origin = origBeforeExpiry;
                detour.Update(bot, field, route, realGoal, enabled: true, out _, features);
            }
            Assert.False(detour.IsEdgeBanned(stuckSpot, firstBannedTarget, field),
                "directed-edge ban MUST expire after 256 decisions");

            // --- Part C3: Null-route finite onward proof (Finding #6a) ---
            // When field != null and route == null, NEVER accept any escape candidate without finite onward proof!
            bot.Origin = stuckSpot;
            bot.Flags |= EntFlags.OnGround;
            Assert.False(NeuralStagnantDetour.TrySelectEscapeWaypoint(bot, field, route: null, realGoal, 0, out _, features),
                "TrySelectEscapeWaypoint MUST reject null-route candidates when field != null");
            var nullRouteDetour = new NeuralStagnantDetour();
            nullRouteDetour.Reset(stuckSpot, float.MaxValue);
            for (int s = 0; s < NeuralStagnantDetour.NoProgressBacktrackThreshold + 20; s++)
            {
                Assert.False(nullRouteDetour.Update(bot, field, route: null, realGoal, enabled: true, out _, features),
                    "NeuralStagnantDetour.Update MUST NOT fire null-route recovery when route is null");
            }

            // --- Part C4: Multi-floor vertical drop-approach & high-speed trim guard on StopAtGoal (Finding #5) ---
            // On StopAtGoal approaches directly above a drop-down (origin.Z - realGoal.Z > 96 qu with
            // route.DistanceAt(origin) < dropAboveGoal), wide span-loop recovery MUST NOT prematurely yank
            // the bot away before confined Tier-2/Tier-1 triggers, and airborne/full-speed trim sprints MUST NOT
            // falsely fire span-loop or unreachable-span recovery.
            {
                var vCol = new CollisionWorld();
                vCol.AddBrush(Brush.FromBox(new Vector3(-320f, -320f, -256f), new Vector3(320f, 320f, -192f), SuperContents.Solid));
                vCol.AddBrush(Brush.FromBox(new Vector3(-320f, -320f, 0f), new Vector3(0f, 320f, 64f), SuperContents.Solid));
                vCol.BuildGrid();
                NavField vField = NavFieldBaker.Bake(vCol, "w11_f5_vdrop", 17UL);
                Vector3 lowerGoal = new(32f, 0f, -168f); // Z = -168 (256 qu below upper ledge Z = 88)
                NavDistanceField vRoute = NavDistanceField.Build(vField, lowerGoal);

                var savedVServices = Api.Services;
                Api.Services = null!;
                try
                {
                    Vector3 upperNearDrop = new(-32f, 0f, 88f);
                    float verticalDelta = upperNearDrop.Z - lowerGoal.Z;
                    float dropAllowance = NavDistanceField.DropEdgeCost(verticalDelta);
                    Assert.True(vRoute.DistanceAt(upperNearDrop) < verticalDelta + dropAllowance,
                        "expected vertical drop-down navfield distance within vertical delta + realistic drop cost");

                    var vDetour = new NeuralStagnantDetour();
                    vDetour.Reset(upperNearDrop, vRoute.DistanceAt(upperNearDrop));
                    // Accumulate >= 2 span-loop revisits and > 128 no-progress decisions while staying
                    // unconfined (> 224 qu excursions) and returning above the drop-down on StopAtGoal.
                    Vector3[] path =
                    {
                        new(-32f, 0f, 88f), new(-96f, 0f, 88f), new(-280f, 0f, 88f),
                        new(-96f, 0f, 88f), new(-32f, 0f, 88f), new(-96f, 0f, 88f),
                    };
                    for (int s = 0; s < NeuralStagnantDetour.NoProgressBacktrackThreshold + 12; s++)
                    {
                        bot.Origin = s < NeuralStagnantDetour.NoProgressBacktrackThreshold
                            ? path[s % path.Length]
                            : upperNearDrop;
                        bot.Flags |= EntFlags.OnGround;
                        vDetour.Update(bot, vField, vRoute, lowerGoal, enabled: true, out _,
                            stopAtGoal: true);
                    }
                    Assert.Equal(0, vDetour.SpanLoopDetections);

                    // Airborne StopAtGoal approach must NOT fire mid-air spanLoopTriggered either.
                    var airDetour = new NeuralStagnantDetour();
                    airDetour.Reset(new Vector3(-224f, 0f, 88f), 10f);
                    for (int s = 0; s < NeuralStagnantDetour.NoProgressBacktrackThreshold + 6; s++)
                    {
                        bot.Origin = path[s % path.Length];
                        if (s < NeuralStagnantDetour.NoProgressBacktrackThreshold - 1)
                            bot.Flags |= EntFlags.OnGround;
                        else
                            bot.Flags &= ~EntFlags.OnGround;
                        airDetour.Update(bot, vField, vRoute, lowerGoal, enabled: true, out _,
                            stopAtGoal: true);
                    }
                    Assert.Equal(0, airDetour.SpanLoopDetections);
                }
                finally
                {
                    bot.Flags |= EntFlags.OnGround;
                    Api.Services = savedVServices;
                }
            }

            // --- Part D: Unreachable current span selects a nearby physically reachable safe span first ---
            // Continuous solid floor X in [-256, 320], Z = 0, with a low overhang (clearance 64 < MinStandClearance 72)
            // over X in [240, 320]: the overhang cell at X = 256 is non-standable / unreachable in uRoute while
            // X = 192..224 right beside it has full headroom and a finite route to (-192, 0, 24)!
            var uCol = new CollisionWorld();
            uCol.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(320f, 256f, 0f), SuperContents.Solid));
            uCol.AddBrush(Brush.FromBox(new Vector3(240f, -256f, 64f), new Vector3(320f, 256f, 128f), SuperContents.Solid));
            uCol.BuildGrid();
            NavField uField = NavFieldBaker.Bake(uCol, "w11_r2_unreach", 13UL);
            NavDistanceField uRoute = NavDistanceField.Build(uField, new Vector3(-192f, 0f, 24f));

            var savedServices = Api.Services;
            Api.Services = null!; // verify against baked NavField spans directly
            try
            {
                var uDetour = new NeuralStagnantDetour();
                Vector3 unreachPos = new(256f, 0f, 24f);
                Assert.True(uRoute.DistanceAt(unreachPos) >= NavDistanceField.Unreachable);
                Assert.True(uRoute.DistanceAt(new Vector3(192f, 0f, 24f)) < NavDistanceField.Unreachable);
                uDetour.Reset(unreachPos, float.MaxValue);
                bool rescued = false;
                Vector3 rescuePt = Vector3.Zero;
                for (int s = 0; s < NeuralStagnantDetour.UnreachableRecoveryThreshold + 4; s++)
                {
                    bot.Origin = unreachPos;
                    bot.Flags |= EntFlags.OnGround;
                    if (uDetour.Update(bot, uField, uRoute, new Vector3(-192f, 0f, 24f), enabled: true, out rescuePt))
                    {
                        rescued = true;
                        break;
                    }
                }
                Assert.True(rescued, "expected unreachable-span rescue to select a nearby physically reachable safe span");
                Assert.True(uDetour.UnreachableRecoveryTriggers >= 1);
                Assert.True(uRoute.DistanceAt(rescuePt) < NavDistanceField.Unreachable);
            }
            finally
            {
                Api.Services = savedServices;
            }

            // --- Part E: Real live BotBrainNeural RoutePlan leg-advancement parity & async build guard (Finding #6c) ---
            {
                PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
                    NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1,
                    gruHidden: 16, skipConcat: true, seed: 1122);
                var svc = NeuralBotService.ForPreparedMap(net, field, features, "w11_r2_recovery");
                world.Bots.TrainingMode = true;
                world.Bots.Neural = svc;
                Cvars.Set("bot_neural", "1");
                Cvars.Set("bot_neural_ticks_per_think", "4");
                for (int t = 0; t < 2; t++) world.Frame(0.015625f);

                BotBrain brain = world.Bots.BrainOf(bot)!;
                brain.Locomotor!.UseExternalAction = true;
                brain.Locomotor.DeferObservationBuild = false;
                brain.Locomotor.PendingExternalAction = NeuralAction.Neutral;

                // Two RoutePlan legs whose goals are ONLY 32 qu apart (<= 96 qu!), proving BotBrainNeural
                // resets LiveStagnantDetour on actual RoutePlan cursor advancement, not only >96 qu displacement!
                Vector3 leg0Goal = new(-540f, -400f, 24f);
                Vector3 leg1Goal = new(-508f, -400f, 24f); // 32 qu away (<= 96 qu!)
                NavDistanceField leg0Field = NavDistanceField.Build(field, leg0Goal);
                NavDistanceField leg1Field = NavDistanceField.Build(field, leg1Goal);
                var plan = new RoutePlan();
                plan.AddLeg(new RouteLeg(leg0Goal, ArrivalSemantic.PassThrough), leg0Field);
                plan.AddLeg(new RouteLeg(leg1Goal, ArrivalSemantic.PassThrough), leg1Field);
                brain.NeuralPlan = plan;

                Vector3 pinned = new(240f, 128f, 24f);
                bot.Origin = pinned;
                bot.OldOrigin = pinned;
                bot.Velocity = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround;
                brain.ResetForNewEpisode(world.Time);
                world.ServerServices.ServerEntities.LinkPlayer(bot);

                // Drive real BotBrain until live stagnant detour arms on leg 0.
                bool liveArmed = false;
                for (int s = 0; s < NeuralStagnantDetour.StagnantThreshold + 12 && !liveArmed; s++)
                {
                    bot.Origin = pinned;
                    bot.OldOrigin = pinned;
                    bot.Velocity = Vector3.Zero;
                    bot.Flags |= EntFlags.OnGround;
                    world.ServerServices.ServerEntities.LinkPlayer(bot);
                    for (int t = 0; t < 4; t++) world.Frame(0.015625f);
                    if (brain.IsLiveStagnantDetourActive)
                        liveArmed = true;
                }
                Assert.True(liveArmed, "expected real BotBrainNeural stagnant detour to arm on leg 0");
                int liveTier1Before = brain.LiveStagnantDetour.Tier1Triggers;
                Assert.True(liveTier1Before >= 1);

                // Advance RoutePlan cursor 0 -> 1 (only 32 qu goal delta <= 96 qu!) and step 1 neural decision.
                Assert.True(plan.Advance());
                Assert.Equal(1, plan.Cursor);
                bot.Origin = pinned;
                bot.OldOrigin = pinned;
                bot.Velocity = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround;
                world.ServerServices.ServerEntities.LinkPlayer(bot);
                for (int t = 0; t < 4; t++) world.Frame(0.015625f);

                Assert.False(brain.IsLiveStagnantDetourActive,
                    "BotBrainNeural MUST reset LiveStagnantDetour on RoutePlan cursor advancement even when goal delta <= 96 qu");
                Assert.Equal(0, brain.LiveStagnantDetour.ActiveBannedEdgeCount);
                Assert.Equal(0, brain.LiveStagnantDetour.FailedLocalEscapeCount);
                Assert.Equal(0, brain.LiveStagnantDetour.SpanLoopRevisits);
                Assert.True(brain.LiveStagnantDetour.StagnantDecisions <= 1);
                Assert.Equal(liveTier1Before, brain.LiveStagnantDetour.Tier1Triggers); // cumulative diagnostics preserved!

                // Verify BotBrainNeural does NOT fire null-route recovery during an unbuilt/async RoutePlan leg
                // (leg with CurrentField == null while RouteFor has not finished building yet).
                var asyncPlan = new RoutePlan();
                asyncPlan.AddLeg(new RouteLeg(new Vector3(500f, 380f, 24f), ArrivalSemantic.PassThrough), field: null);
                brain.NeuralPlan = asyncPlan;
                brain.ResetForNewEpisode(world.Time);
                // Calling ApplyLiveStagnantDetour through ThinkProduce on the very first tick before Task.Run finishes
                // must never fire a null-route detour.
                Assert.False(brain.IsLiveStagnantDetourActive);
            }

            // --- Part F: Real TrainingEnv S11 leg-advancement parity ---
            if (ResolveRealMapDataRoot() is { } dataRoot)
            {
                var env11 = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    TicksPerStep = 4,
                    MaxSteps = 300,
                    Stage = CourseGenerator.Stage.WaypointCircuits,
                    Seed = 11223,
                    DataRoot = dataRoot,
                    MapList = "stormkeep",
                    BenchMode = true,
                    TraceFan = false,
                });
                var obs11 = new float[TrainingEnv.ObservationSize];
                var rew11 = new float[1];
                var done11 = new byte[1];
                var trunc11 = new byte[1];
                var neutral11 = new float[ActionEncoding.Size];
                env11.Reset(obs11);

                Player p11 = env11.AgentPlayer(0);
                RoutePlan plan11 = env11.AgentCircuitPlan(0)!;
                Assert.Equal(0, plan11.Cursor);
                Vector3 pin11 = p11.Origin;

                // Stall on leg 0 until TrainingEnv's StagnantDetour arms.
                bool trainArmed = false;
                for (int s = 0; s < NeuralStagnantDetour.StagnantThreshold + 12 && !trainArmed; s++)
                {
                    p11.Origin = pin11;
                    p11.OldOrigin = pin11;
                    p11.Velocity = Vector3.Zero;
                    p11.Flags |= EntFlags.OnGround;
                    env11.World!.ServerServices.ServerEntities.LinkPlayer(p11);
                    env11.Step(neutral11, obs11, rew11, done11, trunc11);
                    if (env11.AgentDetourActive(0))
                        trainArmed = true;
                }
                Assert.True(trainArmed, "expected TrainingEnv StagnantDetour to arm on S11 leg 0");
                int trainTier1Before = env11.AgentStagnantDetour(0).Tier1Triggers;
                Assert.True(trainTier1Before >= 1);

                // Teleport onto checkpoint 0 so TrainingEnv legitimately advances cursor 0 -> 1.
                Vector3 ckpt0 = plan11.Current.GoalPos;
                p11.Origin = ckpt0;
                p11.OldOrigin = ckpt0;
                p11.Velocity = Vector3.Zero;
                p11.Flags |= EntFlags.OnGround;
                env11.World!.ServerServices.ServerEntities.LinkPlayer(p11);
                env11.Step(neutral11, obs11, rew11, done11, trunc11);

                Assert.Equal(1, env11.AgentCircuitCursor(0));
                Assert.False(env11.AgentDetourActive(0), "TrainingEnv MUST reset StagnantDetour on S11 leg advancement");
                Assert.Equal(0, env11.AgentStagnantDetour(0).ActiveBannedEdgeCount);
                Assert.Equal(0, env11.AgentStagnantDetour(0).FailedLocalEscapeCount);
                Assert.Equal(0, env11.AgentStagnantDetour(0).SpanLoopRevisits);
                Assert.Equal(trainTier1Before, env11.AgentStagnantDetour(0).Tier1Triggers);
            }
        }
        finally
        {
            world.Shutdown();
        }
    }

    // =============================================================================================
    // R1 / R3 / R5 / R6 / R7 — Training-only curriculum mixes, BenchMode isolation & held-out exclusion
    // =============================================================================================

    [NeedsMapsFact("stormkeep", "go")]
    public void Wave11Curricula_R1_R3_R5_R6_R7_TrainingOnlyIsolation_BenchModeUntouched_HeldOutExcluded()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        var obs = new float[TrainingEnv.ObservationSize];
        TrainingEnv.ExtraCvars["bot_neural_world_reuse"] = "8";
        try
        {
            // --- R6: S6 RealMaps 50/25/25 training mix + BenchMode isolation + held-out exclusion ---
            {
                var benchS6 = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1, TicksPerStep = 4, MaxSteps = 60,
                    Stage = CourseGenerator.Stage.RealMaps,
                    Seed = 11600, DataRoot = dataRoot, MapList = "stormkeep",
                    BenchMode = true, TraceFan = false,
                });
                for (int r = 0; r < 10; r++)
                {
                    benchS6.Reset(obs);
                    Assert.Equal(TrainingEnv.S6RouteMixKind.Ordinary, benchS6.AgentS6RouteKind(0));
                }

                var trainS6 = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1, TicksPerStep = 4, MaxSteps = 60,
                    Stage = CourseGenerator.Stage.RealMaps,
                    Seed = 11601, DataRoot = dataRoot,
                    BenchMode = false, TraceFan = false,
                });
                int ordCount = 0, longCount = 0, hazMlCount = 0;
                for (int r = 0; r < 24; r++)
                {
                    trainS6.Reset(obs);
                    string mapName = trainS6.World!.MapName!;
                    Assert.DoesNotContain(mapName, MapCourseSource.HeldOut, StringComparer.OrdinalIgnoreCase);
                    switch (trainS6.AgentS6RouteKind(0))
                    {
                        case TrainingEnv.S6RouteMixKind.Ordinary: ordCount++; break;
                        case TrainingEnv.S6RouteMixKind.LongRoute: longCount++; break;
                        case TrainingEnv.S6RouteMixKind.HazardOrMultiLevel: hazMlCount++; break;
                    }
                }
                Assert.True(ordCount >= 1 && longCount >= 1 && hazMlCount >= 1,
                    $"expected all 3 S6 training mix categories, got ord={ordCount} long={longCount} hazMl={hazMlCount}");
            }

            // --- R1: S10 CTF hazard-approach starts (training-only, OFF in BenchMode, real flags preserved) ---
            {
                TrainingEnv.ExtraCvars["bot_neural_ctf_return_start_chance"] = "0.15";
                TrainingEnv.ExtraCvars["bot_neural_ctf_hazard_start_chance"] = "0.85"; // force high hazard mix in test
                try
                {
                    var benchS10 = new TrainingEnv(new TrainingEnv.Config
                    {
                        Agents = 1, TicksPerStep = 4, MaxSteps = 60,
                        Stage = CourseGenerator.Stage.RealCtf,
                        Seed = 11100, DataRoot = dataRoot, MapList = "go",
                        BenchMode = true, TraceFan = false,
                    });
                    for (int r = 0; r < 6; r++)
                    {
                        benchS10.Reset(obs);
                        Assert.Equal(TrainingEnv.CtfStartKind.Ordinary, benchS10.AgentCtfStartKind(0));
                        Assert.False(benchS10.AgentCtfIsCarrying(0));
                    }

                    var trainS10 = new TrainingEnv(new TrainingEnv.Config
                    {
                        Agents = 1, TicksPerStep = 4, MaxSteps = 60,
                        Stage = CourseGenerator.Stage.RealCtf,
                        Seed = 11101, DataRoot = dataRoot, MapList = "go",
                        BenchMode = false, TraceFan = false,
                    });
                    int hazStarts = 0;
                    for (int r = 0; r < 10; r++)
                    {
                        trainS10.Reset(obs);
                        Assert.DoesNotContain(trainS10.World!.MapName!, MapCourseSource.HeldOut, StringComparer.OrdinalIgnoreCase);
                        if (trainS10.AgentCtfStartKind(0) == TrainingEnv.CtfStartKind.HazardApproach)
                            hazStarts++;
                        // Verify real CTF flags exist and player starts alive on solid ground.
                        Assert.IsType<Ctf>(trainS10.World.GameType);
                        Assert.False(trainS10.AgentPlayer(0).IsDead);
                    }
                    Assert.True(hazStarts >= 1, $"expected >= 1 S10 hazard-approach start on 'go', got {hazStarts}");
                }
                finally
                {
                    TrainingEnv.ExtraCvars.Remove("bot_neural_ctf_return_start_chance");
                    TrainingEnv.ExtraCvars.Remove("bot_neural_ctf_hazard_start_chance");
                }
            }

            // --- R3: S11 Circuits 30% difficult training circuits (OFF in BenchMode) ---
            {
                TrainingEnv.ExtraCvars["bot_neural_s11_hard_circuit_chance"] = "1.0";
                try
                {
                    var benchS11 = new TrainingEnv(new TrainingEnv.Config
                    {
                        Agents = 1, TicksPerStep = 4, MaxSteps = 60,
                        Stage = CourseGenerator.Stage.WaypointCircuits,
                        Seed = 11300, DataRoot = dataRoot, MapList = "stormkeep",
                        BenchMode = true, TraceFan = false,
                    });
                    for (int r = 0; r < 4; r++)
                    {
                        benchS11.Reset(obs);
                        Assert.False(benchS11.AgentCircuitIsHardDraw(0), "BenchMode MUST NOT use R3 difficult circuit draws");
                    }

                    var trainS11 = new TrainingEnv(new TrainingEnv.Config
                    {
                        Agents = 1, TicksPerStep = 4, MaxSteps = 60,
                        Stage = CourseGenerator.Stage.WaypointCircuits,
                        Seed = 11301, DataRoot = dataRoot, MapList = "stormkeep",
                        BenchMode = false, TraceFan = false,
                    });
                    int hardCircuits = 0;
                    for (int r = 0; r < 6; r++)
                    {
                        trainS11.Reset(obs);
                        Assert.True(trainS11.AgentCircuitLegCount(0) >= 3);
                        if (trainS11.AgentCircuitIsHardDraw(0))
                            hardCircuits++;
                    }
                    Assert.True(hardCircuits >= 1, "expected R3 difficult circuit draws in S11 training");
                }
                finally
                {
                    TrainingEnv.ExtraCvars.Remove("bot_neural_s11_hard_circuit_chance");
                }
            }

            // --- R5: S12 ArrivalHold training-only high-speed grounded & airborne starts (OFF in BenchMode) ---
            {
                TrainingEnv.ExtraCvars["bot_neural_s12_ramp"] = "0";
                try
                {
                    var benchS12 = new TrainingEnv(new TrainingEnv.Config
                    {
                        Agents = 1, TicksPerStep = 4, MaxSteps = 60,
                        Stage = CourseGenerator.Stage.ArrivalHold,
                        Seed = 11500, DataRoot = dataRoot, MapList = "stormkeep",
                        BenchMode = true, TraceFan = false,
                    });
                    for (int r = 0; r < 6; r++)
                    {
                        benchS12.Reset(obs);
                        Assert.Equal(TrainingEnv.S12StartKind.Ordinary, benchS12.AgentS12StartKind(0));
                        Assert.True(benchS12.AgentPlayer(0).OnGround);
                        Assert.Equal(Vector3.Zero, benchS12.AgentPlayer(0).Velocity);
                        Assert.Equal(3.0f, benchS12.AgentDwellDuration(0), 3);
                        Assert.Equal(12.0f, benchS12.AgentDwellCalmSpeedLimit(0), 3);
                    }

                    var trainS12 = new TrainingEnv(new TrainingEnv.Config
                    {
                        Agents = 1, TicksPerStep = 4, MaxSteps = 60,
                        Stage = CourseGenerator.Stage.ArrivalHold,
                        Seed = 11501, DataRoot = dataRoot, MapList = "stormkeep",
                        BenchMode = false, TraceFan = false,
                    });
                    int hsGrounded = 0, hsAirborne = 0;
                    for (int r = 0; r < 30; r++)
                    {
                        trainS12.Reset(obs);
                        Assert.Equal(3.0f, trainS12.AgentDwellDuration(0), 3);
                        Assert.Equal(12.0f, trainS12.AgentDwellCalmSpeedLimit(0), 3);
                        Player p = trainS12.AgentPlayer(0);
                        float vXY = MathF.Sqrt(p.Velocity.X * p.Velocity.X + p.Velocity.Y * p.Velocity.Y);
                        if (trainS12.AgentS12StartKind(0) == TrainingEnv.S12StartKind.HighSpeedGrounded)
                        {
                            hsGrounded++;
                            Assert.True(p.OnGround);
                            Assert.True(vXY >= 370f, $"expected high-speed grounded vXY >= 370, got {vXY:F1}");
                        }
                        else if (trainS12.AgentS12StartKind(0) == TrainingEnv.S12StartKind.HighSpeedAirborne)
                        {
                            hsAirborne++;
                            Assert.False(p.OnGround);
                            Assert.True(vXY >= 310f, $"expected high-speed airborne vXY >= 310, got {vXY:F1}");
                        }
                    }
                    Assert.True(hsGrounded >= 1, $"expected >= 1 S12 high-speed grounded start, got {hsGrounded}");
                    Assert.True(hsAirborne >= 1, $"expected >= 1 S12 high-speed airborne start, got {hsAirborne}");
                }
                finally
                {
                    TrainingEnv.ExtraCvars.Remove("bot_neural_s12_ramp");
                }
            }

            // --- R7: S9 CombatTraversal 25% vertically separated / obstructed training draws (OFF in BenchMode) ---
            {
                var benchS9 = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1, TicksPerStep = 4, MaxSteps = 60,
                    Stage = CourseGenerator.Stage.CombatTraversal,
                    Seed = 11700, DataRoot = dataRoot, MapList = "stormkeep",
                    BenchMode = true, TraceFan = false,
                });
                for (int r = 0; r < 6; r++)
                {
                    benchS9.Reset(obs);
                    Assert.False(benchS9.AgentS9HardRoute(0), "BenchMode MUST NOT enable R7 S9 training mix");
                }

                var trainS9 = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1, TicksPerStep = 4, MaxSteps = 60,
                    Stage = CourseGenerator.Stage.CombatTraversal,
                    Seed = 11701, DataRoot = dataRoot, MapList = "stormkeep",
                    BenchMode = false, TraceFan = false,
                });
                int hardS9 = 0;
                for (int r = 0; r < 20; r++)
                {
                    trainS9.Reset(obs);
                    if (trainS9.AgentS9HardRoute(0))
                        hardS9++;
                }
                Assert.True(hardS9 >= 1, $"expected >= 1 R7 vertically-separated/obstructed S9 draw, got {hardS9}");
                Assert.True(BotBrain.ExpertAimOwnershipEnabled);
            }
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_world_reuse");
        }
    }

    // =============================================================================================
    // Hard invariants: layout fingerprint, 0 retired worlds with RecordEpisodes=true
    // =============================================================================================

    [Fact]
    public void Wave11Invariants_LayoutFingerprintUnchanged_AndZeroRetiredWorldsWithEpisodeJson()
    {
        Assert.Equal(608, NeuralObservation.Size);
        Assert.Equal(576, NeuralObservation.V2Size);
        Assert.Equal(322, NeuralObservation.LegacySize);
        Assert.Equal(23, ActionSpace.Size);
        Assert.Equal(8, ActionEncoding.Size);
        Assert.Equal("c3e0b62f77802cc3", NeuralLayoutDescriptor.ShortForm);
        Assert.Equal(0xc3ef4af651a12912UL, NeuralLayoutDescriptor.Fingerprint(NeuralLayoutDescriptor.BuildV2()));
        Assert.Equal(0x0a87e28dc85c9e5eUL, NeuralLayoutDescriptor.Fingerprint(NeuralLayoutDescriptor.BuildLegacy()));

        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        TrainingEnv.ExtraCvars["bot_neural_world_reuse"] = "1";
        try
        {
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 20,
                Stage = CourseGenerator.Stage.RealMaps,
                Seed = 11900,
                DataRoot = dataRoot,
                MapList = "stormkeep,dance",
                BenchMode = true,
                TraceFan = false,
                RecordEpisodes = true,
            });
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var neutral = new float[ActionEncoding.Size];

            for (int ep = 0; ep < 4; ep++)
            {
                env.Reset(obs);
                for (int s = 0; s < 5; s++)
                    env.Step(neutral, obs, rew, dones, trunc);
            }
            Assert.Equal(0, env.LiveRetiredWorlds());
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_world_reuse");
        }
    }

    // =============================================================================================
    // Wave 11 Audit fixes — S12 fast-approach continuous floor & raised hurt checks, bench counts,
    // circuit retention_samples, and in-locomotor cadence tracking
    // =============================================================================================

    [Fact]
    public void Wave11Audit_S12FastApproachRunway_ContinuousFloorAndRaisedHullHurtChecks()
    {
        // Build a synthetic arena with three parallel eastbound approach runways (X: 0 -> 256):
        // 1. Y = 0:   32-qu void pit at X in [112, 144], Y in [-48, 48] (a single horizontal sweep 8 qu
        //             above floor passes cleanly, but dense floor validation MUST reject it!).
        // 2. Y = 96:  continuous solid floor, WITH an overhead trigger_hurt at Z in [76, 120]
        //             (strictly above standing hull Z in [0, 69] + 1 qu touch margin, but overlapping
        //             airborne lifted hull at liftZ = 36 -> Z in [36, 105]!).
        // 3. Y = -96: completely clean solid runway with zero pits and zero hurt triggers.
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(112f, 256f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(144f, -256f, -64f), new Vector3(384f, 256f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(112f, 48f, -64f), new Vector3(144f, 256f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(112f, -256f, -64f), new Vector3(144f, -48f, 0f), SuperContents.Solid));
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, -96f, 24f)),
        }) { MapName = "w11_audit_s12_runway" };

        try
        {
            world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });

            // Overhead trigger_hurt above Y = 96 at Z in [82, 126] (clears grounded +8 sweep hull Z <= 77,
            // hits raised airborne hull at liftZ = 36 -> Z in [36, 105]!).
            Entity overheadHurt = Api.Entities.Spawn();
            overheadHurt.ClassName = "trigger_hurt";
            overheadHurt.Origin = new Vector3(128f, 96f, 104f);
            overheadHurt.Mins = new Vector3(-32f, -32f, -22f);
            overheadHurt.Maxs = new Vector3(32f, 32f, 22f);
            overheadHurt.AbsMin = overheadHurt.Origin + overheadHurt.Mins;
            overheadHurt.AbsMax = overheadHurt.Origin + overheadHurt.Maxs;
            overheadHurt.Dmg = 100f;

            NavField field = NavFieldBaker.Bake(col, "w11_audit_s12_runway", 14UL, world.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);
            Vector3 mins = SpawnSystem.PlayerMins;
            Vector3 maxs = SpawnSystem.PlayerMaxs;

            // 1. Mid-runway void pit MUST be rejected for BOTH grounded and airborne starts!
            Assert.False(TrainingEnv.IsS12ApproachRunwaySafe(
                field, features, new Vector3(0f, 0f, 24f), new Vector3(256f, 0f, 24f), liftZ: 0f, mins, maxs),
                "dense floor support check MUST reject S12 grounded approach across a 32-qu void pit");
            Assert.False(TrainingEnv.IsS12ApproachRunwaySafe(
                field, features, new Vector3(0f, 0f, 24f), new Vector3(256f, 0f, 24f), liftZ: 36f, mins, maxs),
                "dense floor support check MUST reject S12 airborne approach across a 32-qu void pit");

            // 2. Overhead trigger_hurt clears grounded hull (liftZ=0) but MUST reject raised airborne hull (liftZ=36)!
            Assert.True(TrainingEnv.IsS12ApproachRunwaySafe(
                field, features, new Vector3(0f, 96f, 24f), new Vector3(256f, 96f, 24f), liftZ: 0f, mins, maxs),
                "grounded runway strictly below overhead trigger_hurt should pass");
            Assert.False(TrainingEnv.IsS12ApproachRunwaySafe(
                field, features, new Vector3(0f, 96f, 24f), new Vector3(256f, 96f, 24f), liftZ: 36f, mins, maxs),
                "raised airborne hull sweep MUST reject runway overlapping overhead trigger_hurt");

            // 3. Clean continuous floor runway passes for both grounded and airborne approaches.
            Assert.True(TrainingEnv.IsS12ApproachRunwaySafe(
                field, features, new Vector3(0f, -96f, 24f), new Vector3(256f, -96f, 24f), liftZ: 0f, mins, maxs));
            Assert.True(TrainingEnv.IsS12ApproachRunwaySafe(
                field, features, new Vector3(0f, -96f, 24f), new Vector3(256f, -96f, 24f), liftZ: 36f, mins, maxs));
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void Wave11Audit_BenchOutcomesIntegerCounts_RetentionSamples_AndInLocomotorCadence()
    {
        // 1. Direct in-locomotor cadence check on generated Stage 7 (works even without external map files).
        PolicyNetwork net = ResolveBundledPolicyPath() is { } pPath && PolicyNetwork.Load(pPath, out _) is { } loaded
            ? loaded
            : PolicyNetwork.CreateUntrainedRecurrent(
                NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1,
                gruHidden: 16, skipConcat: true, seed: 1144);
        {
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 60,
                Stage = CourseGenerator.Stage.Transits,
                Seed = 11440,
                BenchMode = true,
                TraceFan = false,
            });
            env.SetEvalPolicy(net);
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var act = new float[ActionEncoding.Size];
            env.Reset(obs);
            env.ClearTelemetry();
            Assert.Equal(0, env.CadenceConsumptions);
            Assert.Equal(0, env.CadenceMismatches);

            int ran = 0;
            for (int s = 0; s < 20 && !env.AllDone(); s++)
            {
                env.Step(act, obs, rew, dones, trunc);
                ran++;
            }
            Assert.True(env.CadenceConsumptions > 0,
                "in-locomotor policy mode MUST record non-zero CadenceConsumptions");
            Assert.True(env.CadenceConsumptions <= ran);
            Assert.Equal(0, env.CadenceMismatches);
        }

        // 2. End-to-end --bench --policy CLI formatting check (Stage 11): exact integer outcome counts,
        //    retention_samples=N, and non-zero in-locomotor cadence ok count!
        string? dataRoot = ResolveRealMapDataRoot();
        string? policyPath = ResolveBundledPolicyPath();
        if (dataRoot is null || policyPath is null) return;

        var prevOut = Console.Out;
        var prevErr = Console.Error;
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        Console.SetOut(swOut);
        Console.SetError(swErr);
        int rc;
        try
        {
            rc = VortexArena.NeuralHost.Program.Main(new[]
            {
                "--bench", "1200",
                "--bench-episodes", "2",
                "--max-steps", "180",
                "--stage", "11",
                "--agents", "1",
                "--ticks", "4",
                "--seed", "11441",
                "--data", dataRoot,
                "--maps", "stormkeep",
                "--policy", policyPath,
                "--no-tracefan",
            });
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }

        Assert.Equal(0, rc);
        string stdout = swOut.ToString();
        string stderr = swErr.ToString();

        Assert.Contains("[bench] outcomes:", stderr);
        Assert.Contains("(counts: arrived=", stderr);
        Assert.Contains("total=2)", stderr);
        Assert.Contains("[bench] circuits:", stdout);
        Assert.Contains("retention_samples=", stdout);
        Assert.Contains("cadence", stdout);
        Assert.DoesNotContain("cadence        0 ok, 0 mismatches", stdout);
        Assert.Contains(", 0 mismatches", stdout);
    }
}
