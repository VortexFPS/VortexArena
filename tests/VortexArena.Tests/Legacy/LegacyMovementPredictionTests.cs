using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using VortexArena.Common.Config;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vfs;
using VortexArena.Legacy;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Protocol;
using VortexArena.QuakeC;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// DarkPlaces engine-side client movement prediction (<see cref="DpClientMovement"/> /
/// CL_ClientMovement_Replay / CL_UpdateMoveVars) for non-CSQC servers, and verification that it stays
/// inert during Xonotic CSQC (cl_movement_replay 0) and while spectating.
/// </summary>
public sealed class LegacyMovementPredictionTests
{
    /// <summary>Simple analytical world: flat floor at z=0, optional ceiling, optional step/wall, optional water level.</summary>
    private sealed class FlatWorld : ILegacyWorld
    {
        public float FloorZ = 0f;
        public float CeilingZ = float.PositiveInfinity;
        public float StepX = float.PositiveInfinity;
        public float StepTopZ = 0f;
        public float WaterTopZ = float.NegativeInfinity;

        public void Bounds(out QcVector mins, out QcVector maxs)
        {
            mins = new QcVector(-4096, -4096, -4096);
            maxs = new QcVector(4096, 4096, 4096);
        }

        public float DropToFloorDistance => 4096f;
        public int CheckPvs(QcVector viewPosition, QcVector mins, QcVector maxs) => 1;
        public bool MoveStep(int edict, QcVector move, bool setTrace) => false;
        public void LinkEdict(int edict, QcVector absMin, QcVector absMax) { }
        public void UnlinkEdict(int edict) { }

        public int PointSuperContents(QcVector point)
        {
            if (point.Z < FloorZ) return 0x1; // ContentsSolid
            if (point.Z < WaterTopZ) return 0x2; // ContentsWater
            return 0;
        }

        public LegacyTrace Trace(QcVector start, QcVector mins, QcVector maxs, QcVector end, int moveType, int ignoreEdict, int hitContentsMask, bool isLine)
        {
            LegacyTrace best = new() { Fraction = 1f, EndPos = end };
            if ((hitContentsMask & 0x1) == 0) return best;

            // Floor at z = FloorZ (and raised floor at StepTopZ for x + maxs.X > StepX).
            float floorAtStart = start.X + maxs.X > StepX ? MathF.Max(FloorZ, StepTopZ) : FloorZ;
            if (start.Z + mins.Z < floorAtStart || start.Z + maxs.Z > CeilingZ)
            {
                best.StartSolid = true;
                best.AllSolid = true;
                best.Fraction = 0f;
                best.EndPos = start;
                return best;
            }

            // Swept downward into floor
            float floorAtEnd = end.X + maxs.X > StepX ? MathF.Max(FloorZ, StepTopZ) : FloorZ;
            float startBottom = start.Z + mins.Z;
            float endBottom = end.Z + mins.Z;
            if (endBottom < floorAtEnd && startBottom >= floorAtEnd)
            {
                float dz = startBottom - endBottom;
                float frac = dz > 0f ? Math.Clamp((startBottom - floorAtEnd) / dz, 0f, 1f) : 0f;
                if (frac < best.Fraction)
                {
                    best.Fraction = frac;
                    best.EndPos = Lerp(start, end, frac);
                    best.PlaneNormal = new QcVector(0, 0, 1);
                }
            }

            // Swept forward into vertical step face at x = StepX while below StepTopZ
            if (start.Z + mins.Z < StepTopZ - 0.01f && end.X + maxs.X > StepX && start.X + maxs.X <= StepX)
            {
                float dx = end.X - start.X;
                float frac = dx > 0f ? Math.Clamp((StepX - (start.X + maxs.X)) / dx, 0f, 1f) : 0f;
                if (frac < best.Fraction)
                {
                    best.Fraction = frac;
                    best.EndPos = Lerp(start, end, frac);
                    best.PlaneNormal = new QcVector(-1, 0, 0);
                }
            }

            return best;

            static QcVector Lerp(QcVector a, QcVector b, float t) =>
                new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);
        }
    }

    private static DpEntityTable TableWithPlayer(int entNum, Vector3 origin, double time = 10.0)
    {
        DpEntityTable table = new();
        DpMessageWriter w = new();
        w.WriteLong(1);
        w.WriteLong(1);
        w.WriteShort(entNum);
        uint bits = DpProtocol.E5FullUpdate | DpProtocol.E5Origin | DpProtocol.E5Origin32 | DpProtocol.E5Model | DpProtocol.E5Extend1;
        w.WriteByte((int)(bits & 0xFF));
        w.WriteByte((int)((bits >> 8) & 0xFF));
        w.WriteVector(origin);
        w.WriteByte(2);
        w.WriteShort(0x8000);
        Assert.True(table.ReadFrame(new DpMessageReader(w.ToArray()), 0, out DpEntityFrame frame, out string? error), error);
        table.MoveLerpStates(frame, time, time, teleportFixAngle: false);
        return table;
    }

    private static CsqcClientState MakeReadyState(Vector3 origin, int health = 100)
    {
        CsqcClientState state = new();
        state.ApplyServerInfo(new DpServerInfo { MaxClients = 4, Models = new[] { "", "maps/test.bsp" }, Sounds = new[] { "" } });
        state.Signon = DpProtocol.Signons;
        state.MovementEnabled = true;
        state.MovementReplayEnabled = true;
        state.MovementReplay = true;
        state.ServerMoveSequence = 10;
        state.NetworkEntities = TableWithPlayer(1, origin);
        state.PlayerStandMins = new QcVector(-16, -16, -24);
        state.PlayerStandMaxs = new QcVector(16, 16, 32);
        state.PlayerCrouchMins = new QcVector(-16, -16, -24);
        state.PlayerCrouchMaxs = new QcVector(16, 16, 16);
        state.SetView(1);
        state.SetStat(CsqcClientState.StatHealth, health);
        return state;
    }

    [Fact]
    public void Replay_Predicts_Forward_Walk_StepUp_Jump_And_CanJump_Tracking()
    {
        FlatWorld world = new() { FloorZ = 0f, StepX = 32f, StepTopZ = 12f };
        CsqcClientState state = MakeReadyState(new Vector3(0, 0, 24));
        DpClientMovement movement = new();

        // Queue 4 unacknowledged forward commands (40 ms each = 160 ms total) walking up a 12u step.
        for (uint seq = 11; seq <= 14; seq++)
        {
            state.PushMoveCommand(new CsqcUserCommand
            {
                Sequence = seq,
                ViewAngles = new QcVector(0, 0, 0),
                ForwardMove = 320f,
                FrameTime = 0.04f,
                CanJump = true,
            });
        }

        movement.Replay(state, world);

        Assert.True(state.MovementPredicted);
        Assert.True(state.OnGround);
        Assert.True(state.MovementOrigin.X > 25f, $"expected forward movement past step, got X={state.MovementOrigin.X}");
        Assert.Equal(36f, state.MovementOrigin.Z, 1); // 12u step + 24u mins.Z -> Z = 36

        // GetNetworkEntityPose returns predicted MovementOrigin for PlayerEntity when not continuously fixangled.
        state.GetNetworkEntityPose(1, out Vector3 poseOrg, out _);
        Assert.Equal(state.MovementOrigin.X, poseOrg.X, 3);
        Assert.Equal(state.MovementOrigin.Z, poseOrg.Z, 3);

        // Now test jump + CanJump tracking: holding jump launches off the ground and clears CanJump.
        CsqcClientState jumpState = MakeReadyState(new Vector3(0, 0, 24));
        jumpState.PushMoveCommand(new CsqcUserCommand
        {
            Sequence = 11,
            Buttons = 2, // jump
            FrameTime = 0.02f,
            CanJump = true,
        });
        movement.Replay(jumpState, new FlatWorld { FloorZ = 0f });
        Assert.True(jumpState.MovementPredicted);
        Assert.False(jumpState.OnGround);
        Assert.True(jumpState.Velocity.Z > 200f, $"expected upward jump velocity, got Z={jumpState.Velocity.Z}");
        Assert.False(jumpState.MoveCommands[0].CanJump);
    }

    [Fact]
    public void Replay_Keeps_Player_Crouched_Under_Low_Ceiling_And_Predicts_Swimming()
    {
        // Low ceiling at z=42: standing maxs.Z=32 from z=24 reaches 56 (solid), crouching maxs.Z=16 reaches 40 (clear).
        FlatWorld tunnel = new() { FloorZ = 0f, CeilingZ = 42f };
        CsqcClientState state = MakeReadyState(new Vector3(0, 0, 24));
        DpClientMovement movement = new();
        state.PushMoveCommand(new CsqcUserCommand
        {
            Sequence = 11,
            ForwardMove = 320f,
            FrameTime = 0.04f,
            Crouch = false, // wants to stand, but ceiling keeps player crouched -> half maxspeed (160)
            CanJump = true,
        });
        movement.Replay(state, tunnel);
        Assert.True(state.MovementPredicted);
        Assert.True(state.Velocity.X <= 165f, $"expected crouched speed cap under low ceiling, got {state.Velocity.X}");

        // Swimming in water: holding jump swims upward at 200 u/s.
        FlatWorld pool = new() { FloorZ = -200f, WaterTopZ = 200f };
        CsqcClientState swimState = MakeReadyState(new Vector3(0, 0, 0));
        swimState.PushMoveCommand(new CsqcUserCommand
        {
            Sequence = 11,
            Buttons = 2, // jump -> swim upward
            FrameTime = 0.04f,
            CanJump = true,
        });
        movement.Replay(swimState, pool);
        Assert.True(swimState.MovementPredicted);
        Assert.True(swimState.MovementOrigin.Z > 5f, $"expected upward swim motion, got Z={swimState.MovementOrigin.Z}");
    }

    [Fact]
    public void Replay_Stays_Inert_For_Xonotic_Csqc_Spectating_Dead_Demo_And_MinPing()
    {
        FlatWorld world = new();
        DpClientMovement movement = new();

        // 1. Xonotic CSQC disables engine replay via cl_movement_replay 0: must not predict and must keep server velocity.
        CsqcClientState csqcState = MakeReadyState(new Vector3(0, 0, 24));
        csqcState.ApplyClientData(new DpClientData { Velocity = new Vector3(123, 0, 0) });
        csqcState.MovementReplayEnabled = false;
        csqcState.MovementPredicted = true; // even if previously predicted before csqcplayer spawned
        csqcState.PushMoveCommand(new CsqcUserCommand { Sequence = 11, ForwardMove = 320f, FrameTime = 0.05f });
        movement.Replay(csqcState, world);
        Assert.False(csqcState.MovementPredicted);
        Assert.Equal(123f, csqcState.Velocity.X, 3);

        // 2. Dead player (STAT_HEALTH <= 0) or intermission disables prediction.
        CsqcClientState deadState = MakeReadyState(new Vector3(0, 0, 24), health: 0);
        deadState.PushMoveCommand(new CsqcUserCommand { Sequence = 11, ForwardMove = 320f, FrameTime = 0.05f });
        movement.Replay(deadState, world);
        Assert.False(deadState.MovementPredicted);

        // 3. MinPing threshold: 10 ms unacked < 50 ms minping -> not predicted.
        CsqcClientState minPingState = MakeReadyState(new Vector3(0, 0, 24));
        minPingState.MovementMinPing = 50f;
        minPingState.PushMoveCommand(new CsqcUserCommand { Sequence = 11, ForwardMove = 320f, FrameTime = 0.01f });
        movement.Replay(minPingState, world);
        Assert.False(minPingState.MovementPredicted);

        // 4. Continuous spectator fixangle (FixAngle0 && FixAngle1): GetNetworkEntityPose must NOT use MovementOrigin.
        CsqcClientState specState = MakeReadyState(new Vector3(10, 0, 24));
        specState.PushMoveCommand(new CsqcUserCommand { Sequence = 11, ForwardMove = 320f, FrameTime = 0.05f });
        movement.Replay(specState, world);
        Assert.True(specState.MovementPredicted);
        Assert.True(specState.MovementOrigin.X > 15f);

        specState.SyncNetworkTime(10.05, 10.00, 10.05);
        specState.ApplySetAngle(new QcVector(0, 45, 0));
        specState.SyncNetworkTime(10.10, 10.05, 10.10);
        specState.ApplySetAngle(new QcVector(0, 50, 0));
        Assert.True(specState.FixAngle0 && specState.FixAngle1);

        specState.GetNetworkEntityPose(1, out Vector3 specPose, out _);
        Assert.Equal(10f, specPose.X, 2); // uses server/interpolated pose, not MovementOrigin
    }

    [Fact]
    public void UpdateMoveVars_Reads_Server_Stats_Or_Falls_Back_To_Cvars()
    {
        string root = Path.Combine(Path.GetTempPath(), "va-mv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "placeholder.txt"), "x");
            using VirtualFileSystem vfs = new();
            Assert.True(vfs.Mount(root));
            CvarService cvars = new();
            CsqcEngineCvars.Register(cvars);
            cvars.Set("sv_gravity", "650");
            cvars.Set("cl_movement_maxspeed", "360");
            LegacyQcHost services = new(cvars, vfs);
            CsqcClientState state = new();
            DpClientMovement movement = new();

            // Without STAT_MOVEVARS_TICRATE: falls back to cvars.
            movement.UpdateMoveVars(state, services);
            Assert.Equal(0f, movement.MoveVars.TicRate);
            Assert.Equal(650f, movement.MoveVars.Gravity, 3);
            Assert.Equal(360f, movement.MoveVars.MaxSpeed, 3);

            // With STAT_MOVEVARS_TICRATE populated: reads stats (reinterpreted float bits).
            state.SetStat(240, BitConverter.SingleToInt32Bits(1f / 64f)); // TICRATE
            state.SetStat(241, BitConverter.SingleToInt32Bits(0.5f));      // TIMESCALE
            state.SetStat(242, BitConverter.SingleToInt32Bits(900f));      // GRAVITY
            state.SetStat(244, BitConverter.SingleToInt32Bits(400f));      // MAXSPEED
            movement.UpdateMoveVars(state, services);
            Assert.Equal(1f / 64f, movement.MoveVars.TicRate, 5);
            Assert.Equal(0.5f, movement.MoveVars.TimeScale, 4);
            Assert.Equal(900f, movement.MoveVars.Gravity, 3);
            Assert.Equal(400f, movement.MoveVars.MaxSpeed, 3);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NonCsqc_Legacy_Session_Predicts_Local_Player_ViewEntityOrigin_Across_Unacked_Moves()
    {
        string root = Path.Combine(Path.GetTempPath(), "va-noncsqc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "placeholder.txt"), "x");
            using VirtualFileSystem vfs = new();
            Assert.True(vfs.Mount(root));
            CvarService cvars = new();
            CsqcEngineCvars.Register(cvars);
            cvars.Set("cl_movement", "1");
            cvars.Set("cl_movement_replay", "1");
            ConfigInterpreter interpreter = new(cvars, path => vfs.Exists(path) ? vfs.ReadText(path) : null);
            LegacyQcHost services = new(cvars, vfs);
            FlatWorld world = new() { FloorZ = 0f };
            TestWorldPresentation presentation = new(world);
            LegacyClientOptions options = new();
            options.Client.NetFps = 1000;
            options.Client.Signon.Rate = 1_000_000;
            using LegacyClientSession session = new(services, interpreter, presentation, options);

            DpNetChannel server = new(0);
            List<byte[]> toClient = new();
            double now = 0;
            int frameNum = 1;

            void Pump(IReadOnlyList<byte[]> sent)
            {
                foreach (byte[] d in sent)
                {
                    if (d.Length >= 4 && d[0] == 0xFF && d[1] == 0xFF && d[2] == 0xFF && d[3] == 0xFF)
                    {
                        string text = Encoding.ASCII.GetString(d, 4, d.Length - 4);
                        if (text == "getchallenge") toClient.Add(Oob("challenge p1"));
                        else if (text.StartsWith("connect\\", StringComparison.Ordinal))
                        {
                            server = new DpNetChannel(now);
                            toClient.Add(Oob("accept"));
                        }
                        continue;
                    }
                    server.Receive(d, now, toClient, out _);
                }
            }

            void Step(double dt, LegacyInput input = default)
            {
                now += dt;
                session.BeginFrame(now);
                byte[][] batch = toClient.ToArray();
                toClient.Clear();
                foreach (byte[] d in batch) session.Receive(d, now);
                Pump(session.Frame(now, input));
                session.UpdateWorld();
                server.Transmit(default, now, toClient);
            }

            void Reliable(Action<DpMessageWriter> build)
            {
                build(server.Reliable);
                server.Transmit(default, now, toClient);
                for (int i = 0; i < 20; i++) Step(0.01);
            }

            session.Connect(now);
            for (int i = 0; i < 20 && session.Client.State != DpClientState.Connected; i++) Step(0.01);
            Assert.Equal(DpClientState.Connected, session.Client.State);

            // Server has NO client program (csqc_progcrc -1), like plain Quake 1 / DP without CSQC.
            Reliable(w =>
            {
                w.WriteByte((int)Svc.StuffText); w.WriteString("csqc_progcrc -1\n");
                DpServerMessageParserTests.WriteServerInfo(w, maxClients: 4);
                w.WriteByte((int)Svc.SetView); w.WriteShort(1);
                w.WriteByte((int)Svc.SignonNum); w.WriteByte(1);
            });
            Reliable(w => { w.WriteByte((int)Svc.SignonNum); w.WriteByte(2); });
            Reliable(w => { w.WriteByte((int)Svc.SignonNum); w.WriteByte(3); });
            Assert.Null(session.Host);

            void SendServerTick(float serverTime)
            {
                DpMessageWriter tick = new();
                tick.WriteByte((int)Svc.Time); tick.WriteFloat(serverTime);
                tick.WriteByte((int)Svc.UpdateStat); tick.WriteByte(CsqcClientState.StatHealth); tick.WriteLong(100);
                tick.WriteByte((int)Svc.Entities);
                tick.WriteLong(frameNum++);
                tick.WriteLong(1); // servermovesequence = 1
                tick.WriteShort(1);
                uint bits = DpProtocol.E5FullUpdate | DpProtocol.E5Origin | DpProtocol.E5Origin32 | DpProtocol.E5Model | DpProtocol.E5Extend1;
                tick.WriteByte((int)(bits & 0xFF));
                tick.WriteByte((int)((bits >> 8) & 0xFF));
                tick.WriteVector(new Vector3(0, 0, 24));
                tick.WriteByte(2);
                tick.WriteShort(0x8000);
                server.Transmit(tick.WrittenSpan, now, toClient);
            }

            // Two initial ticks so mtime[0] > mtime[1] (10.05 > 10.00) and cl.time advances normally.
            SendServerTick(10.00f);
            Step(0.01);
            Assert.Equal(DpProtocol.Signons, session.State.Signon);
            SendServerTick(10.05f);
            Step(0.01);

            // Clear DarkPlaces' "dump the first two moves" window (sequence <= 2) before testing forward motion.
            for (int warmup = 0; warmup < 3; warmup++) Step(0.01);

            // Step 5 frames holding forward WITHOUT any further server snapshots: ViewEntityOrigin must advance smoothly!
            float prevX = session.State.ViewEntityOrigin.X;
            for (int f = 0; f < 5; f++)
            {
                Step(0.02, new LegacyInput { ForwardMove = 320f });
                Assert.True(session.State.MovementPredicted);
                Assert.True(session.State.ViewEntityOrigin.X > prevX,
                    $"frame {f}: expected predicted X > {prevX}, got {session.State.ViewEntityOrigin.X}");
                prevX = session.State.ViewEntityOrigin.X;
            }
            Assert.True(prevX > 15f, $"expected significant predicted forward motion, got {prevX}");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        static byte[] Oob(string text)
        {
            byte[] t = Encoding.ASCII.GetBytes(text);
            byte[] p = new byte[4 + t.Length];
            p[0] = p[1] = p[2] = p[3] = 0xFF;
            t.CopyTo(p, 4);
            return p;
        }
    }

    private sealed class TestWorldPresentation : ILegacyPresentation
    {
        private readonly NullLegacyPresentation _null = new();
        public TestWorldPresentation(ILegacyWorld world) => World = world;
        public ILegacyScene Scene => _null.Scene;
        public ILegacyDraw Draw => _null.Draw;
        public ILegacySound Sound => _null.Sound;
        public ILegacyEffects Effects => _null.Effects;
        public ILegacyWorld World { get; }
        public ILegacyModels Models => _null.Models;
        public void Attach(CsqcHost host) { }
        public void BeginLevel(CsqcClientState state) { }
        public void EndLevelLoad(CsqcClientState state) { }
    }
}
