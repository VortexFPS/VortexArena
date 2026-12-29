using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

/// <summary>
/// Regression tests for Batch G2:
/// <list type="number">
///   <item>#11 — Key Hunt carried-key 72 Hz tracking + smooth client attachment for Key Hunt keys, CTF flags,
///         Keepaway balls, Nexball, and generic carried items;</item>
///   <item>#23 — Ascending respawn ghost smoothness (16-bit entity angles eliminate 1.4° snap jolts);</item>
///   <item>#27 — Slowmo interpolation (<c>slowmo 0.1</c> / <c>0.5</c> monotonic smooth poses without jolts)
///         and high-FPS <see cref="PerFrameInputPacer"/> lockstep with server dt clamping.</item>
/// </list>
/// </summary>
[Collection("GlobalState")]
public sealed class InterpolationSlowmoAndCarryTests
{
    private readonly ITestOutputHelper _out;
    public InterpolationSlowmoAndCarryTests(ITestOutputHelper o) => _out = o;

    // =========================================================================
    //  Item 1 (#11) — Carried entity tracking (Key Hunt, CTF, Keepaway, Nexball)
    // =========================================================================

    [Fact]
    public void KeyHunt_CarriedKey_UpdatesEveryServerTick_No50msFreeze()
    {
        var collision = new CollisionWorld();
        var services = new EngineServices(collision);
        Api.Services = services;
        services.Cvars.Set("g_keyhunt_teams", "2");
        var sim = new SimulationLoop(services, collision);

        var kh = new KeyHunt();
        var red = new Player { Team = Teams.Red, Flags = EntFlags.Client, Origin = new Vector3(0f, 0f, 32f) };
        var blue = new Player { Team = Teams.Blue, Flags = EntFlags.Client, Origin = new Vector3(500f, 0f, 32f) };
        kh.SetRoster(new[] { red, blue });
        kh.StartRound();

        KeyState key = kh.Keys[Teams.Red];
        Assert.Same(red, key.Carrier);
        Entity keyEnt = key.Entity!;
        Vector3 prevKeyOrigin = keyEnt.Origin;
        const float tic = 1f / 72f;

        // Move carrier smoothly every server tick for 0.5 s (36 ticks = 10x the old 0.05 s think interval).
        for (int i = 1; i <= 36; i++)
        {
            sim.Advance(tic);
            red.Origin = new Vector3(i * 5f, 0f, 32f);
            kh.Tick(gameStartTime: 0f, gameStopped: false);

            float moveDist = Vector3.Distance(prevKeyOrigin, keyEnt.Origin);
            Assert.True(moveDist > 1f, $"tick {i}: carried key froze instead of tracking carrier (moved {moveDist:F4}u)");

            Vector3 rel = keyEnt.Origin - red.Origin;
            float horizRadius = MathF.Sqrt(rel.X * rel.X + rel.Y * rel.Y);
            Assert.InRange(horizRadius, KeyHunt.KeyXyDist - 0.05f, KeyHunt.KeyXyDist + 0.05f);
            Assert.InRange(rel.Z, KeyHunt.KeyZShift - 0.01f, KeyHunt.KeyZShift + 0.01f);
            prevKeyOrigin = keyEnt.Origin;
        }
    }

    [Fact]
    public void CarriedItemAttachment_KeyHuntMultiKeyOrbit_TracksCarrierSmoothlyAcrossSnapshots()
    {
        // Two keys held by the same carrier at opposite phases (0° and 180°) under slowmo 0.1 @ 144 fps.
        const float slowmo = 0.1f;
        const float renderDt = 1f / 144f;
        const float serverTick = 1f / 72f;
        const float speed = 320f;

        Vector3 prevK0 = default, prevK1 = default;
        bool hasPrev = false;
        float maxStepK0 = 0f;

        float simTime = 10f;
        float serverSnapTime = 10f;
        float simAccum = 0f;

        for (int frame = 0; frame < 300; frame++)
        {
            float dtSim = renderDt * slowmo;
            simTime += dtSim;
            simAccum += dtSim;
            while (simAccum >= serverTick)
            {
                simAccum -= serverTick;
                serverSnapTime += serverTick;
            }

            Vector3 carrierServerOrg = new(serverSnapTime * speed, 0f, 32f);
            Vector3 carrierRenderOrg = new(simTime * speed, 0f, 32f);

            // Authoritative server key positions at serverSnapTime (0° and 180° spawn phases).
            Vector3 key0Server = KeyOrbitAt(carrierServerOrg, serverSnapTime, 0f);
            Vector3 key1Server = KeyOrbitAt(carrierServerOrg, serverSnapTime, 180f);

            float dtFromSnap = simTime - serverSnapTime;
            Vector3 outK0 = key0Server, outK1 = key1Server;
            Vector3 ang0 = Vector3.Zero, ang1 = Vector3.Zero;

            Assert.True(CarriedItemAttachment.TryComputeCarriedPose(
                CarriedItemKind.KeyHuntKey, key0Server, carrierServerOrg, carrierRenderOrg, Vector3.Zero,
                carrierInVehicle: false, carrierCrouched: false, dtFromSnap, ref outK0, ref ang0));
            Assert.True(CarriedItemAttachment.TryComputeCarriedPose(
                CarriedItemKind.KeyHuntKey, key1Server, carrierServerOrg, carrierRenderOrg, Vector3.Zero,
                carrierInVehicle: false, carrierCrouched: false, dtFromSnap, ref outK1, ref ang1));

            // Both keys stay anchored to the exact live rendered carrier at radius 24u, Z +22u, 180° apart.
            Vector3 r0 = outK0 - carrierRenderOrg;
            Vector3 r1 = outK1 - carrierRenderOrg;
            Assert.InRange(MathF.Sqrt(r0.X * r0.X + r0.Y * r0.Y), KeyHunt.KeyXyDist - 0.05f, KeyHunt.KeyXyDist + 0.05f);
            Assert.InRange(MathF.Sqrt(r1.X * r1.X + r1.Y * r1.Y), KeyHunt.KeyXyDist - 0.05f, KeyHunt.KeyXyDist + 0.05f);
            Assert.InRange(r0.Z, KeyHunt.KeyZShift - 0.01f, KeyHunt.KeyZShift + 0.01f);
            Assert.True(Vector3.Distance(new Vector3(r0.X, r0.Y, 0f), new Vector3(-r1.X, -r1.Y, 0f)) < 0.05f,
                "multi-key 180° phase separation must be preserved");

            // Also matches exact analytical orbit at simTime with zero discontinuity across snapshot boundaries.
            Vector3 exact0 = KeyOrbitAt(carrierRenderOrg, simTime, 0f);
            Assert.True(Vector3.Distance(outK0, exact0) < 0.05f,
                $"frame {frame}: key0 drifted from analytical orbit by {Vector3.Distance(outK0, exact0):F4}u");

            if (hasPrev)
            {
                float step = Vector3.Distance(prevK0, outK0);
                if (step > maxStepK0) maxStepK0 = step;
            }
            prevK0 = outK0;
            prevK1 = outK1;
            hasPrev = true;
        }

        // Expected smooth step per frame at slowmo 0.1 @ 144 fps is ~0.23u (320u/s + 18.8u/s tangential) * 0.000694s.
        Assert.True(maxStepK0 < 0.5f, $"carried key had a jolt (max step {maxStepK0:F3}u)");
    }

    private static Vector3 KeyOrbitAt(Vector3 carrierOrigin, float time, float spawnAngle)
    {
        float yaw = spawnAngle + (time % 360f) * KeyHunt.KeyOrbitSpeed;
        QMath.AngleVectors(new Vector3(0f, yaw, 0f), out Vector3 fwd, out _, out _);
        return carrierOrigin + fwd * KeyHunt.KeyXyDist + new Vector3(0f, 0f, KeyHunt.KeyZShift);
    }

    [Fact]
    public void CarriedItemAttachment_CtfKeepawayNexballGeneric_BehaveCorrectly()
    {
        Assert.Equal(CarriedItemKind.CtfFlag, CarriedItemAttachment.ClassifyModel("models/ctf/flags.md3"));
        Assert.Equal(CarriedItemKind.KeyHuntKey, CarriedItemAttachment.ClassifyModel("models/keyhunt/key.md3"));
        Assert.Equal(CarriedItemKind.KeepawayBall, CarriedItemAttachment.ClassifyModel("models/orbs/orbblue.md3"));
        Assert.Equal(CarriedItemKind.Nexball, CarriedItemAttachment.ClassifyModel("models/nexball/ball.md3"));
        Assert.Equal(CarriedItemKind.GenericAttached, CarriedItemAttachment.ClassifyModel("models/items/custom.md3"));

        // CTF flag on foot tracks rendered carrier origin + yaw; in vehicle returns false.
        Vector3 org = Vector3.Zero, ang = Vector3.Zero;
        Assert.True(CarriedItemAttachment.TryComputeCarriedPose(
            CarriedItemKind.CtfFlag, Vector3.Zero, Vector3.Zero,
            new Vector3(100f, 200f, 30f), new Vector3(15f, 90f, 0f),
            carrierInVehicle: false, carrierCrouched: false, 0f, ref org, ref ang));
        Assert.Equal(new Vector3(0f, 90f, 0f), ang);
        Assert.True(Vector3.Distance(org, new Vector3(100f, 184f, 38f)) < 0.05f);

        Assert.False(CarriedItemAttachment.TryComputeCarriedPose(
            CarriedItemKind.CtfFlag, Vector3.Zero, Vector3.Zero,
            new Vector3(100f, 200f, 30f), new Vector3(0f, 90f, 0f),
            carrierInVehicle: true, carrierCrouched: false, 0f, ref org, ref ang));

        // Keepaway ball orbits smoothly at 100 deg/s.
        Vector3 kaServer = new(24f, 0f, 32f);
        Vector3 kaOut = kaServer;
        Assert.True(CarriedItemAttachment.TryComputeCarriedPose(
            CarriedItemKind.KeepawayBall, kaServer, new Vector3(0f, 0f, 32f),
            new Vector3(50f, 10f, 32f), Vector3.Zero,
            carrierInVehicle: false, carrierCrouched: false, 0.09f /* 9° */, ref kaOut, ref ang));
        Vector3 kaRel = kaOut - new Vector3(50f, 10f, 32f);
        Assert.InRange(MathF.Sqrt(kaRel.X * kaRel.X + kaRel.Y * kaRel.Y), 23.95f, 24.05f);
        Assert.True(kaRel.Y > 3.5f, "Keepaway orbit must advance counterclockwise at 100°/s");

        // Nexball tracks crouched eye height + view basis offset.
        Vector3 nbOut = Vector3.Zero;
        Assert.True(CarriedItemAttachment.TryComputeCarriedPose(
            CarriedItemKind.Nexball, new Vector3(10f, 10f, 50f), new Vector3(0f, 0f, 32f),
            new Vector3(200f, 100f, 32f), new Vector3(0f, 0f, 0f),
            carrierInVehicle: false, carrierCrouched: true, 0f, ref nbOut, ref ang));
        // At yaw 0: fwd = (+1,0,0), right = (0,-1,0), eyeZ = 20 -> (208, 92, 52).
        Assert.True(Vector3.Distance(nbOut, new Vector3(208f, 92f, 52f)) < 0.05f);

        // Out-of-range dropped item is NOT snapped back to a stale owner.
        Vector3 droppedOut = new(900f, 0f, 32f);
        Assert.False(CarriedItemAttachment.TryComputeCarriedPose(
            CarriedItemKind.GenericAttached, new Vector3(900f, 0f, 32f), new Vector3(0f, 0f, 32f),
            new Vector3(10f, 0f, 32f), Vector3.Zero,
            carrierInVehicle: false, carrierCrouched: false, 0f, ref droppedOut, ref ang));
    }

    // =========================================================================
    //  Item 2 (#23) — Ascending respawn ghost smoothness (16-bit angles)
    // =========================================================================

    [Theory]
    [InlineData(1.0f)]
    [InlineData(0.1f)]
    public void RespawnGhost_AscendingAndTumbling_IsSilkySmoothWithoutQuantizationJolts(float slowmo)
    {
        // Simulate a respawn ghost ascending at g_respawn_ghosts_speed = 5 u/s and tumbling slowly at (9, -12, 7) deg/s,
        // serialized through EntityStateCodec on every 72 Hz server tick and interpolated at 144 Hz render framerate.
        const float serverTick = 1f / 72f;
        const float renderDt = 1f / 144f;
        const float ascendSpeed = 5f;
        var avel = new Vector3(9f, -12f, 7f);

        var interp = new InterpolationBuffer();
        var clock = RenderClockSync.Create();
        var writer = new BitWriter(256);

        float serverTime = 1.0f;
        float prevServerTime = 0f;
        Vector3 serverOrigin = new(100f, 200f, 32f);
        Vector3 serverAngles = new(10f, 45f, -5f);
        NetEntityState baseline = NetEntityState.Empty(42);
        NetEntityState decoded = baseline;

        void PushServerTick()
        {
            var cur = new NetEntityState
            {
                EntNum = 42,
                Kind = NetEntityKind.Body,
                Origin = serverOrigin,
                Angles = serverAngles,
                Effects = CsqcModelEffectFlags.CSQCMODEL_EF_RESPAWNGHOST,
                Flags = NetEntityFlags.Dead,
            };
            writer.Reset();
            EntityStateCodec.WriteDelta(writer, in baseline, in cur);
            var reader = new BitReader(writer.WrittenSpan);
            decoded = EntityStateCodec.ReadDelta(ref reader, in baseline);
            baseline = decoded;

            var snap = new Snapshot { Time = serverTime, Origin = decoded.Origin, Angles = decoded.Angles };
            interp.Note(in snap, teleported: false, prevServerTime);
            prevServerTime = serverTime;
        }

        // Seed two initial snapshots so interpolation has a live interval immediately.
        PushServerTick();
        serverTime += serverTick;
        serverOrigin += Vector3.UnitZ * (ascendSpeed * serverTick);
        serverAngles += avel * serverTick;
        PushServerTick();
        clock.Step(renderDt, slowmo, serverTime);

        float simAccum = 0f;
        float prevZ = interp.Sample(clock.Clock).Origin.Z;
        Vector3 prevAng = interp.Sample(clock.Clock).Angles;
        float maxAngleJump = 0f;
        float minDz = float.MaxValue, maxDz = 0f;
        int measuredFrames = 0;

        int totalFrames = slowmo < 0.5f ? 400 : 240;
        for (int f = 0; f < totalFrames; f++)
        {
            simAccum += renderDt * slowmo;
            while (simAccum >= serverTick)
            {
                simAccum -= serverTick;
                serverTime += serverTick;
                serverOrigin += Vector3.UnitZ * (ascendSpeed * serverTick);
                serverAngles += avel * serverTick;
                PushServerTick();
            }

            clock.Step(renderDt, slowmo, serverTime);
            Snapshot pose = interp.Sample(clock.Clock);

            float dz = pose.Origin.Z - prevZ;
            // Compare basis-angle difference (handles any angle wrapping cleanly).
            float angJump = AngularDistanceDeg(prevAng, pose.Angles);

            if (f >= 10) // after initial settle
            {
                measuredFrames++;
                Assert.True(dz > 0f, $"slowmo={slowmo} frame={f}: ghost Z must ascend monotonically (dz={dz:F6})");
                if (dz < minDz) minDz = dz;
                if (dz > maxDz) maxDz = dz;
                if (angJump > maxAngleJump) maxAngleJump = angJump;
            }

            prevZ = pose.Origin.Z;
            prevAng = pose.Angles;
        }

        float expectedDz = ascendSpeed * renderDt * slowmo;
        float expectedAngStep = avel.Length() * renderDt * slowmo;
        _out.WriteLine($"Ghost slowmo={slowmo}: dz=[{minDz:F5}..{maxDz:F5}] (expect {expectedDz:F5}), maxAngStep={maxAngleJump:F4}° (expect ~{expectedAngStep:F4}°)");

        Assert.True(measuredFrames > 100);
        // Old 8-bit angles jolted by 1.406° in a single snapshot; 16-bit angles stay within 2x of the true smooth step.
        Assert.True(maxAngleJump < MathF.Max(0.25f, expectedAngStep * 2.5f),
            $"ghost rotation jolted by {maxAngleJump:F3}° (expected ~{expectedAngStep:F4}°)");
        Assert.True(maxDz < expectedDz * 1.5f,
            $"ghost ascension jolted (maxDz={maxDz:F5} vs expected {expectedDz:F5})");
    }

    private static float AngularDistanceDeg(Vector3 a, Vector3 b)
    {
        QMath.AngleVectors(a, out Vector3 fa, out Vector3 ra, out Vector3 ua);
        QMath.AngleVectors(b, out Vector3 fb, out Vector3 rb, out Vector3 ub);
        // Rotation angle between two orthonormal frames: cos(theta) = (trace(R_a^T R_b) - 1) / 2.
        float trace = Vector3.Dot(fa, fb) + Vector3.Dot(ra, rb) + Vector3.Dot(ua, ub);
        float cos = System.Math.Clamp((trace - 1f) * 0.5f, -1f, 1f);
        return MathF.Acos(cos) * QMath.Rad2Deg;
    }

    // =========================================================================
    //  Item 3 (#27) — Slowmo interpolation & high-FPS input pacing
    // =========================================================================

    [Theory]
    [InlineData(0.1f, 144f)]
    [InlineData(0.1f, 240f)]
    [InlineData(0.5f, 144f)]
    [InlineData(1.0f, 144f)]
    [InlineData(2.0f, 144f)]
    public void SlowmoInterpolation_ProducesMonotonicSmoothPositionsWithoutJolts(float slowmo, float fps)
    {
        const float serverTick = 1f / 72f;
        const float speed = 320f;
        float renderDt = 1f / fps;

        var interp = new InterpolationBuffer();
        var clock = RenderClockSync.Create();

        float serverTime = 5.0f;
        float prevServerTime = 0f;

        void PushTick()
        {
            var snap = new Snapshot
            {
                Time = serverTime,
                Origin = new Vector3(serverTime * speed, 0f, 32f),
                Angles = new Vector3(0f, (serverTime * 90f) % 360f, 0f),
            };
            interp.Note(in snap, teleported: false, prevServerTime);
            prevServerTime = serverTime;
        }

        // Seed initial two snapshots.
        PushTick();
        serverTime += serverTick;
        PushTick();
        clock.Step(renderDt, slowmo, serverTime);

        float simAccum = 0f;
        float prevX = interp.Sample(clock.Clock).Origin.X;
        float expectedStep = speed * renderDt * slowmo;
        float minStep = float.MaxValue, maxStep = 0f;
        int flatFrames = 0;

        int frames = (int)(fps * 2.5f);
        for (int f = 0; f < frames; f++)
        {
            simAccum += renderDt * slowmo;
            while (simAccum >= serverTick)
            {
                simAccum -= serverTick;
                serverTime += serverTick;
                PushTick();
            }

            clock.Step(renderDt, slowmo, serverTime);
            float x = interp.Sample(clock.Clock).Origin.X;
            float dx = x - prevX;

            Assert.True(dx >= -1e-4f, $"slowmo={slowmo} fps={fps} frame={f}: position stepped backward (dx={dx:F5})");
            if (f >= 10)
            {
                if (dx <= 1e-5f) flatFrames++;
                if (dx < minStep) minStep = dx;
                if (dx > maxStep) maxStep = dx;
            }
            prevX = x;
        }

        _out.WriteLine($"slowmo={slowmo} @ {fps}fps: step=[{minStep:F4}..{maxStep:F4}] (expect {expectedStep:F4}), flat={flatFrames}");
        Assert.Equal(0, flatFrames);
        Assert.True(maxStep <= expectedStep * 1.25f,
            $"slowmo={slowmo} @ {fps}fps jolted: maxStep={maxStep:F4}u vs expected {expectedStep:F4}u");
        Assert.True(minStep >= expectedStep * 0.75f,
            $"slowmo={slowmo} @ {fps}fps stalled: minStep={minStep:F4}u vs expected {expectedStep:F4}u");
    }

    [Fact]
    public void SlowmoInterpolation_MidMatchTransitionsAndPause_StaySmoothAndFreezeCleanly()
    {
        const float serverTick = 1f / 72f;
        const float renderDt = 1f / 144f;
        const float speed = 320f;

        var interp = new InterpolationBuffer();
        var clock = RenderClockSync.Create();
        float serverTime = 2.0f;
        float prevServerTime = 0f;

        void PushTick()
        {
            var snap = new Snapshot { Time = serverTime, Origin = new Vector3(serverTime * speed, 0f, 32f) };
            interp.Note(in snap, teleported: false, prevServerTime);
            prevServerTime = serverTime;
        }

        PushTick();
        serverTime += serverTick;
        PushTick();
        clock.Step(renderDt, 1.0f, serverTime);

        float simAccum = 0f;
        float prevX = interp.Sample(clock.Clock).Origin.X;

        // Regime schedule: 1.0x -> 0.1x -> 0.0x (pause) -> 0.5x -> 1.0x
        (float slowmo, int frames)[] phases =
        {
            (1.0f, 100),
            (0.1f, 200),
            (0.0f, 60),
            (0.5f, 150),
            (1.0f, 100),
        };

        foreach (var (slowmo, count) in phases)
        {
            float expectedStep = speed * renderDt * slowmo;
            for (int i = 0; i < count; i++)
            {
                simAccum += renderDt * slowmo;
                while (simAccum >= serverTick)
                {
                    simAccum -= serverTick;
                    serverTime += serverTick;
                    PushTick();
                }

                clock.Step(renderDt, slowmo, serverTime);
                float x = interp.Sample(clock.Clock).Origin.X;
                float dx = x - prevX;

                if (slowmo == 0f)
                {
                    Assert.Equal(0f, dx, 5);
                }
                else
                {
                    Assert.True(dx > 0f, $"phase slowmo={slowmo} frame={i}: must advance monotonically (dx={dx:F6})");
                    Assert.True(dx <= expectedStep * 1.3f,
                        $"phase slowmo={slowmo} frame={i}: jolt detected (dx={dx:F4} vs expect {expectedStep:F4})");
                }
                prevX = x;
            }
        }
    }

    [Theory]
    [InlineData(0.1f, 300f)]
    [InlineData(0.1f, 1000f)]
    [InlineData(0.01f, 300f)]
    [InlineData(0.0001f, 144f)]
    [InlineData(1.0f, 144f)]
    public void PerFrameInputPacer_HighFpsSlowmo_NeverEmitsSubMinDt_AndNeverOverflowsBuffer(float slowmo, float fps)
    {
        var pacer = new PerFrameInputPacer();
        float rawDt = 1f / fps;
        const float realDuration = 2.0f;
        int frames = (int)(realDuration * fps);

        float totalEmittedSimTime = 0f;
        int cmdsSinceTick = 0;
        int maxCmdsPerTick = 0;
        float simTickAccum = 0f;
        const float serverTick = 1f / 72f;

        for (int f = 0; f < frames; f++)
        {
            pacer.Accumulate(rawDt, slowmo);
            while (pacer.TryTakeStep(out float stepDt))
            {
                Assert.InRange(stepDt, PerFrameInputPacer.MinCommandDt, PerFrameInputPacer.MaxSubStepDt);
                totalEmittedSimTime += stepDt;
                cmdsSinceTick++;
            }

            Assert.True(pacer.Remainder >= 0f && pacer.Remainder < PerFrameInputPacer.MinCommandDt);

            simTickAccum += rawDt * slowmo;
            while (simTickAccum >= serverTick)
            {
                simTickAccum -= serverTick;
                if (cmdsSinceTick > maxCmdsPerTick) maxCmdsPerTick = cmdsSinceTick;
                cmdsSinceTick = 0;
            }
        }

        float expectedSimTime = frames * rawDt * slowmo;
        Assert.InRange(totalEmittedSimTime + pacer.Remainder, expectedSimTime - 1e-4f, expectedSimTime + 1e-4f);
        // Must always stay well below MaxCommandsPerDatagram (40) and PredictionBuffer.Capacity (128).
        Assert.True(maxCmdsPerTick <= 30, $"slowmo={slowmo} @ {fps}fps emitted {maxCmdsPerTick} cmds/tick (risk of buffer overflow)");
    }

    [Fact]
    public void PerFrameInputPacer_300FpsSlowmo0_1_StaysInExactLockstepWithServerClamp()
    {
        // Regression test for the 3P slowmo 0.1 playermodel jolt on high-FPS GPUs (>200 FPS):
        // ServerNet.ProvideInputPerFrame clamps each command's dt to [MinCommandDt, MaxSubStepDt].
        // With PerFrameInputPacer, client prediction and server authority integrate the EXACT same dt
        // so reconciliation error is 0.000u instead of drifting +50% every 139 ms server tick.
        var inputBuf = new PredictionBuffer();
        var step = new LinearMoveStep();
        var reconciler = new Reconciler(inputBuf, step) { ErrorCompensation = 0f, TickRate = 72f };
        var pacer = new PerFrameInputPacer();
        var pendingServer = new Queue<InputCommand>();

        PredictedState serverState = new() { Origin = Vector3.Zero, Velocity = new Vector3(320f, 0f, 0f), OnGround = true };
        var vars = new PlayerState { MaxSpeed = 320f };

        const float slowmo = 0.1f;
        const float rawDt = 1f / 300f;
        const float serverTick = 1f / 72f;
        float simAccum = 0f;
        float serverTime = 0f;
        uint ackedSeq = 0;
        float maxReconcileErr = 0f;

        for (int f = 0; f < 600; f++) // 2 real seconds @ 300 FPS
        {
            pacer.Accumulate(rawDt, slowmo);
            while (pacer.TryTakeStep(out float dt))
            {
                var cmd = new InputCommand { Forward = 1f, DeltaTime = dt };
                uint seq = inputBuf.Push(cmd);
                cmd.Seq = seq;
                pendingServer.Enqueue(cmd);
                reconciler.Predict(serverState, ackedSeq, vars, serverTime);
            }

            simAccum += rawDt * slowmo;
            while (simAccum >= serverTick)
            {
                simAccum -= serverTick;
                serverTime += serverTick;
                while (pendingServer.Count > 0)
                {
                    InputCommand srvCmd = pendingServer.Dequeue();
                    // Exact ServerNet.ProvideInputPerFrame clamp:
                    srvCmd.DeltaTime = System.Math.Clamp(
                        srvCmd.DeltaTime, PerFrameInputPacer.MinCommandDt, PerFrameInputPacer.MaxSubStepDt);
                    step.Step(ref serverState, in srvCmd, in vars);
                    ackedSeq = srvCmd.Seq;
                }
                PredictedState prevPred = reconciler.Predicted;
                reconciler.Reconcile(serverState, ackedSeq, vars, serverTime, prevPred);
                if (reconciler.LastReconcileError > maxReconcileErr)
                    maxReconcileErr = reconciler.LastReconcileError;
            }
        }

        Assert.True(serverState.Origin.X > 60f, $"player should advance smoothly (~64u over 0.2s sim, got {serverState.Origin.X:F2}u)");
        Assert.True(maxReconcileErr < 0.001f, $"expected zero reconcile error under slowmo 0.1 @ 300fps, got {maxReconcileErr:F4}u");
    }

    private sealed class LinearMoveStep : IMovementStep
    {
        public void Step(ref PredictedState state, in InputCommand cmd, in PlayerState vars)
        {
            state.Origin += new Vector3(cmd.Forward * vars.MaxSpeed * cmd.DeltaTime, 0f, 0f);
        }
    }
}
