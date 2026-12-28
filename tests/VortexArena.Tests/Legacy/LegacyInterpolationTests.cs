using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using VortexArena.Common.Config;
using VortexArena.Common.Math;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vfs;
using VortexArena.Legacy;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Protocol;
using VortexArena.QuakeC;
using VortexArena.Tests.QuakeC;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// DarkPlaces client-side interpolation outside the QuakeC VM: CL_LerpPoint, CL_LerpPlayer
/// (spectator svc_setangle, punchangle/punchvector, velocity, viewzoom, demo angles),
/// CL_MoveLerpEntityStates + CL_UpdateNetworkEntity (origin and vector-basis angle lerp, snap
/// conditions, monster RENDER_STEP, cl_nolerp, cl_lerpexcess), and clamped serverprevtime sync.
/// </summary>
public sealed class LegacyInterpolationTests
{
    [Fact]
    public void LerpPoint_Computes_Fraction_Respects_BoundMode1_And_LerpExcess()
    {
        DpClientClock clock = new() { BoundMode = 5 };
        clock.NetworkTimeReceived(10.0, signedOn: false);
        Assert.Equal(1f, clock.LerpPoint());

        clock.NetworkTimeReceived(10.05, signedOn: true);
        // After receiving 10.05, ServerPrevTime = 10.0, ServerTime = 10.05, Time ≈ 10.0.
        Assert.Equal(0f, clock.LerpPoint(), 3);

        clock.Advance(0.025);
        Assert.Equal(0.5f, clock.LerpPoint(), 3);

        clock.Advance(0.05); // now at 10.075 (past ServerTime 10.05)
        Assert.Equal(1f, clock.LerpPoint(), 3);

        clock.LerpExcess = 0.5f;
        Assert.Equal(1.5f, clock.LerpPoint(), 3);

        clock.Advance(0.05); // now at 10.125 (frac 2.5 -> clamped to 1 + 0.5)
        Assert.Equal(1.5f, clock.LerpPoint(), 3);

        // BoundMode 1 clamps cl.time into [ServerPrevTime, ServerTime].
        clock.BoundMode = 1;
        clock.LerpExcess = 0f;
        float clampedFrac = clock.LerpPoint();
        Assert.Equal(1f, clampedFrac, 3);
        Assert.Equal(10.05, clock.Time, 6);

        // Equal timestamps snap Time to ServerTime and return 1.
        clock.NetworkTimeReceived(10.05, signedOn: true);
        Assert.Equal(1f, clock.LerpPoint());
        Assert.Equal(10.05, clock.Time, 6);
    }

    [Fact]
    public void Spectator_SetAngle_Snaps_First_Frame_Then_Interpolates_Shortest_Arc_And_Releases_On_FreeLook()
    {
        CsqcClientState state = new() { Signon = DpProtocol.Signons };
        state.ViewAngles = new QcVector(0, 120, 0);

        // Tick 1: first svc_setangle (start spectating / teleporter): FixAngle1 is false -> snap.
        state.SyncNetworkTime(10.00, 10.00, 10.00);
        state.ApplySetAngle(new QcVector(10, 350, 0));
        Assert.True(state.FixAngle0);
        Assert.False(state.FixAngle1);
        state.LerpPlayer(0.25f);
        Assert.Equal(10f, state.ViewAngles.X, 4);
        Assert.Equal(350f, state.ViewAngles.Y, 4);

        // Tick 2: consecutive svc_setangle crossing 350 -> 10 (shortest arc is +20 deg, not -340 deg).
        state.SyncNetworkTime(10.05, 10.00, 10.00);
        state.ApplySetAngle(new QcVector(-10, 10, 0));
        Assert.True(state.FixAngle0);
        Assert.True(state.FixAngle1);

        // Simulate local mouse nudge between packets: CL_LerpPlayer must override it while FixAngle0 is true.
        state.ViewAngles = new QcVector(45, 180, 0);
        state.LerpPlayer(0.25f);
        Assert.Equal(5f, state.ViewAngles.X, 3);
        Assert.Equal(355f, state.ViewAngles.Y, 3);

        state.LerpPlayer(0.5f);
        Assert.Equal(0f, state.ViewAngles.X, 3);
        Assert.Equal(360f, state.ViewAngles.Y, 3);

        state.LerpPlayer(0.75f);
        Assert.Equal(-5f, state.ViewAngles.X, 3);
        Assert.Equal(365f, state.ViewAngles.Y, 3);

        // Tick 3: wrap across -170 -> +170 (shortest arc is -20 deg, passing through -180).
        state.SyncNetworkTime(10.10, 10.05, 10.05);
        state.ApplySetAngle(new QcVector(0, -170, 0));
        state.SyncNetworkTime(10.15, 10.10, 10.10);
        state.ApplySetAngle(new QcVector(0, 170, 0));
        state.LerpPlayer(0.5f);
        Assert.Equal(-180f, state.ViewAngles.Y, 3);

        // Tick 4: no svc_setangle (spectator holds +use or switches to free observer) -> local mouse takes over.
        state.SyncNetworkTime(10.20, 10.15, 10.15);
        Assert.False(state.FixAngle0);
        Assert.True(state.FixAngle1);
        state.ViewAngles = new QcVector(12, 42, 0);
        state.LerpPlayer(0.5f);
        Assert.Equal(12f, state.ViewAngles.X, 4);
        Assert.Equal(42f, state.ViewAngles.Y, 4);
    }

    [Fact]
    public void LerpPlayer_Interpolates_ClientData_While_Keeping_MovementVelocity_Uninterpolated()
    {
        CsqcClientState state = new() { Signon = DpProtocol.Signons };

        state.ApplyClientData(new DpClientData
        {
            PunchAngle = new Vector3(-4, 0, 2),
            PunchVector = new Vector3(0, 0, -6),
            Velocity = new Vector3(100, 0, 0),
            HasViewZoom = true,
            ViewZoom = 255,
        });
        state.ApplyClientData(new DpClientData
        {
            PunchAngle = new Vector3(0, 0, 0),
            PunchVector = new Vector3(0, 0, 0),
            Velocity = new Vector3(300, 0, 0),
            HasViewZoom = true,
            ViewZoom = 127,
        });

        state.LerpPlayer(0.5f);

        Assert.Equal(-2f, state.PunchAngle.X, 3);
        Assert.Equal(1f, state.PunchAngle.Z, 3);
        Assert.Equal(-3f, state.PunchVector.Z, 3);
        Assert.Equal(200f, state.InterpolatedVelocity.X, 3);
        Assert.Equal((255f + 127f) * 0.5f / 255f, state.ViewZoom, 4);
        // pmove_vel (cl.movement_velocity) must stay at the uninterpolated newest server velocity.
        Assert.Equal(300f, state.Velocity.X, 3);
    }

    [Fact]
    public void NetworkEntity_Interpolates_Origin_And_Basis_Angles_And_Respects_Snap_Rules()
    {
        DpEntityTable table = new();

        void Apply(int frameNum, double serverTime, double serverPrevTime, int entNum, Vector3 origin, Vector3 angles,
            ushort modelIndex = 2, int effects = 0, byte flags = 0, ushort tagEnt = 0, byte tagIdx = 0, bool teleportFixAngle = false)
        {
            DpMessageWriter w = new();
            w.WriteLong(frameNum);
            w.WriteLong(0);
            w.WriteShort(entNum);
            uint bits = DpProtocol.E5FullUpdate | DpProtocol.E5Origin | DpProtocol.E5Origin32
                | DpProtocol.E5Angles | DpProtocol.E5Angles16 | DpProtocol.E5Model | DpProtocol.E5Extend1
                | DpProtocol.E5Flags | DpProtocol.E5Effects | DpProtocol.E5Extend2 | DpProtocol.E5Effects32
                | DpProtocol.E5Attachment;
            w.WriteByte((int)(bits & 0xFF));
            w.WriteByte((int)((bits >> 8) & 0xFF));
            w.WriteByte((int)((bits >> 16) & 0xFF));
            w.WriteByte(flags);
            w.WriteVector(origin);
            WriteAngles16(w, angles);
            w.WriteByte(modelIndex);
            w.WriteLong(effects);
            w.WriteShort(tagEnt);
            w.WriteByte(tagIdx);
            w.WriteShort(0x8000);
            DpMessageReader r = new(w.ToArray());
            Assert.True(table.ReadFrame(r, 0, out DpEntityFrame frame, out string? error), error);
            table.MoveLerpStates(frame, serverTime, serverPrevTime, teleportFixAngle);
        }

        // Frame 1: spawn -> snaps, no lerp.
        Apply(1, 10.00, 10.00, 5, new Vector3(0, 0, 0), new Vector3(20, 350, 0));
        int gen1 = table.SnapGeneration(5);
        Assert.Equal(1, gen1);
        table.EvaluatePose(5, 10.00, noLerp: false, lerpExcess: 0f, out Vector3 org, out Vector3 ang);
        Assert.Equal(new Vector3(0, 0, 0), org);

        // Frame 2: smooth move + yaw wrap across 350 -> 10 + pitch 20 -> 0.
        Apply(2, 10.05, 10.00, 5, new Vector3(100, 0, 0), new Vector3(0, 10, 0));
        Assert.Equal(gen1, table.SnapGeneration(5));

        table.EvaluatePose(5, 10.025, noLerp: false, lerpExcess: 0f, out org, out ang);
        Assert.Equal(50f, org.X, 2);
        // Basis-vector lerp between (pitch=20, yaw=350) and (pitch=0, yaw=10) crosses 0 deg (not 180 deg)
        // with a small spherical-weighting shift (~0.31 deg because cos(0) > cos(20)), and pitch ~10 deg
        // (never flipped to 350).
        float yawErr = MathF.Min(MathF.Abs(ang.Y), MathF.Abs(ang.Y - 360f));
        Assert.True(yawErr < 0.5f, $"expected midpoint yaw near 0/360, got {ang.Y}");
        Assert.InRange(ang.X, 9.5f, 10.5f);

        // Pure yaw wrap across 350 -> 10 at level pitch hits 0 deg cleanly.
        Apply(20, 30.00, 30.00, 7, Vector3.Zero, new Vector3(0, 350, 0));
        Apply(21, 30.05, 30.00, 7, Vector3.Zero, new Vector3(0, 10, 0));
        table.EvaluatePose(7, 30.025, noLerp: false, lerpExcess: 0f, out _, out Vector3 levelAng);
        float levelYawErr = MathF.Min(MathF.Abs(levelAng.Y), MathF.Abs(levelAng.Y - 360f));
        Assert.True(levelYawErr < 0.05f, $"expected pure yaw midpoint 0/360, got {levelAng.Y}");

        // cl_nolerp disables interpolation immediately.
        table.EvaluatePose(5, 10.025, noLerp: true, lerpExcess: 0f, out org, out ang);
        Assert.Equal(100f, org.X, 2);

        // EF_TELEPORT_BIT toggle snaps without interpolating.
        Apply(3, 10.10, 10.05, 5, new Vector3(200, 0, 0), new Vector3(0, 10, 0), effects: DpProtocol.EfTeleportBit);
        Assert.Equal(gen1 + 1, table.SnapGeneration(5));
        table.EvaluatePose(5, 10.075, noLerp: false, lerpExcess: 0f, out org, out _);
        Assert.Equal(200f, org.X, 2);

        // >1000-unit jump snaps without interpolating.
        Apply(4, 10.15, 10.10, 5, new Vector3(1500, 0, 0), new Vector3(0, 10, 0), effects: DpProtocol.EfTeleportBit);
        Assert.Equal(gen1 + 2, table.SnapGeneration(5));
        table.EvaluatePose(5, 10.125, noLerp: false, lerpExcess: 0f, out org, out _);
        Assert.Equal(1500f, org.X, 2);

        // Model swap snaps without interpolating.
        Apply(5, 10.20, 10.15, 5, new Vector3(1600, 0, 0), new Vector3(0, 10, 0), modelIndex: 3, effects: DpProtocol.EfTeleportBit);
        Assert.Equal(gen1 + 3, table.SnapGeneration(5));
        table.EvaluatePose(5, 10.175, noLerp: false, lerpExcess: 0f, out org, out _);
        Assert.Equal(1600f, org.X, 2);

        // One-frame fixangle (teleporter) snaps; continuous spectator fixangle (teleportFixAngle: false) does not.
        Apply(6, 10.25, 10.20, 5, new Vector3(1700, 0, 0), new Vector3(0, 10, 0), modelIndex: 3, effects: DpProtocol.EfTeleportBit, teleportFixAngle: true);
        Assert.Equal(gen1 + 4, table.SnapGeneration(5));
        table.EvaluatePose(5, 10.225, noLerp: false, lerpExcess: 0f, out org, out _);
        Assert.Equal(1700f, org.X, 2);

        Apply(7, 10.30, 10.25, 5, new Vector3(1800, 0, 0), new Vector3(0, 10, 0), modelIndex: 3, effects: DpProtocol.EfTeleportBit, teleportFixAngle: false);
        Assert.Equal(gen1 + 4, table.SnapGeneration(5));
        table.EvaluatePose(5, 10.275, noLerp: false, lerpExcess: 0f, out org, out _);
        Assert.Equal(1750f, org.X, 2);

        // cl_lerpexcess extends past 1.0 until ClearLerpDeltaTimes resets entities not updated in the new frame.
        table.EvaluatePose(5, 10.325, noLerp: false, lerpExcess: 0.5f, out org, out _);
        Assert.Equal(1850f, org.X, 2);
        table.ClearLerpDeltaTimes();
        table.EvaluatePose(5, 10.325, noLerp: false, lerpExcess: 0.5f, out org, out _);
        Assert.Equal(1800f, org.X, 2);

        // Monster RENDER_STEP interpolation advances only when moved past 0.01 and lerps over serverPrevTime delta.
        Apply(8, 20.00, 20.00, 6, new Vector3(0, 0, 0), Vector3.Zero, flags: DpProtocol.RenderStep);
        Apply(9, 20.05, 20.00, 6, new Vector3(0, 0, 0), Vector3.Zero, flags: DpProtocol.RenderStep); // stationary: no advance
        Apply(10, 20.10, 20.05, 6, new Vector3(40, 0, 0), Vector3.Zero, flags: DpProtocol.RenderStep);
        table.EvaluatePose(6, 20.075, noLerp: false, lerpExcess: 0f, out org, out _);
        Assert.Equal(20f, org.X, 2);
    }

    /// <summary>
    /// End-to-end scripted-server test with a real QuakeC program: simulates spectating a moving,
    /// turning player at 20 Hz server ticks while rendering at 100 Hz (5 client frames per tick).
    /// Verifies CSQC_UpdateView observes smoothly interpolated view_angles, view_punchangle,
    /// view_punchvector, pmove_org, getentity(#504), uninterpolated pmove_vel, and clamped serverprevtime.
    /// </summary>
    [Fact]
    public void Session_Spectator_Smoothly_Interpolates_Camera_And_Entities_Between_Server_Ticks()
    {
        byte[] program = BuildInspectionProgram();
        string root = Path.Combine(Path.GetTempPath(), "va-interp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllBytes(Path.Combine(root, "csprogs.dat"), program);
            using VirtualFileSystem vfs = new();
            Assert.True(vfs.Mount(root));
            CvarService cvars = new();
            CsqcEngineCvars.Register(cvars);
            cvars.Set("cl_nettimesyncboundmode", "5");
            ConfigInterpreter interpreter = new(cvars, path => vfs.Exists(path) ? vfs.ReadText(path) : null);
            LegacyQcHost services = new(cvars, vfs);
            LegacyClientOptions options = new();
            options.Client.NetFps = 1000;
            options.Client.Signon.Rate = 1_000_000;
            using LegacyClientSession session = new(services, interpreter, new HeadlessLegacyPresentation(vfs), options);

            // Live cvar sync reaches Clock and State immediately.
            Assert.Equal(5, session.Clock.BoundMode);
            cvars.Set("cl_lerpexcess", "0.25");
            Assert.Equal(0.25f, session.Clock.LerpExcess, 4);
            Assert.Equal(0.25f, session.State.LerpExcess, 4);
            cvars.Set("cl_lerpexcess", "0");

            DpNetChannel server = new(0);
            List<byte[]> toClient = new();
            double now = 0;
            int frameNum = 1;

            void PumpClient(IReadOnlyList<byte[]> sent)
            {
                foreach (byte[] d in sent)
                {
                    if (d.Length >= 4 && d[0] == 0xFF && d[1] == 0xFF && d[2] == 0xFF && d[3] == 0xFF)
                    {
                        string text = Encoding.ASCII.GetString(d, 4, d.Length - 4);
                        if (text == "getchallenge") toClient.Add(Oob("challenge xyz"));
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

            void Step(double dt)
            {
                now += dt;
                session.BeginFrame(now);
                byte[][] batch = toClient.ToArray();
                toClient.Clear();
                foreach (byte[] d in batch) session.Receive(d, now);
                PumpClient(session.Frame(now, default));
                session.UpdateWorld();
                session.Draw(Math.Max(0.0, session.Clock.Time - session.Clock.OldTime));
                server.Transmit(default, now, toClient);
            }

            void Reliable(Action<DpMessageWriter> build)
            {
                build(server.Reliable);
                server.Transmit(default, now, toClient);
                for (int i = 0; i < 20; i++) Step(0.01);
            }

            void SendServerTick(float serverTime, Vector3 spectateeOrigin, Vector3 spectateeAngles,
                Vector3 punchAngle, Vector3 punchVec, Vector3 velocity)
            {
                DpMessageWriter w = new();
                w.WriteByte((int)Svc.Time);
                w.WriteFloat(serverTime);
                w.WriteByte((int)Svc.SetAngle);
                WriteAngles16(w, spectateeAngles);

                int bits = DpProtocol.SuPunch1 | (DpProtocol.SuPunch1 << 1) | (DpProtocol.SuPunch1 << 2)
                    | DpProtocol.SuVelocity1 | (DpProtocol.SuVelocity1 << 1) | (DpProtocol.SuVelocity1 << 2)
                    | DpProtocol.SuExtend1 | DpProtocol.SuPunchVec1 | (DpProtocol.SuPunchVec1 << 1) | (DpProtocol.SuPunchVec1 << 2);
                w.WriteByte((int)Svc.ClientData);
                w.WriteShort(bits);
                w.WriteByte(bits >> 16);
                for (int i = 0; i < 3; i++)
                {
                    w.WriteAngle16i(i == 0 ? punchAngle.X : i == 1 ? punchAngle.Y : punchAngle.Z);
                    w.WriteFloat(i == 0 ? punchVec.X : i == 1 ? punchVec.Y : punchVec.Z);
                    w.WriteFloat(i == 0 ? velocity.X : i == 1 ? velocity.Y : velocity.Z);
                }

                // Entity 2 = spectatee (viewentity), Entity 3 = world projectile/entity queried via getentity(#504).
                w.WriteByte((int)Svc.Entities);
                w.WriteLong(frameNum++);
                w.WriteLong(0); // disableclientprediction while spectating
                WriteEntity(w, 2, spectateeOrigin, spectateeAngles);
                WriteEntity(w, 3, new Vector3(spectateeOrigin.X * 2f, 0, 0), new Vector3(0, spectateeAngles.Y, 0));
                w.WriteShort(0x8000);
                server.Transmit(w.WrittenSpan, now, toClient);
            }

            // Connect and sign on spectating entity 2 (real player is entity 1, then svc_setview 2).
            session.Connect(now);
            for (int i = 0; i < 20 && session.Client.State != DpClientState.Connected; i++) Step(0.01);
            Assert.Equal(DpClientState.Connected, session.Client.State);

            Reliable(w =>
            {
                w.WriteByte((int)Svc.StuffText); w.WriteString("csqc_progname csprogs.dat\n");
                w.WriteByte((int)Svc.StuffText); w.WriteString($"csqc_progsize {program.Length}\n");
                w.WriteByte((int)Svc.StuffText); w.WriteString($"csqc_progcrc {Crc16.Block(program)}\n");
                DpServerMessageParserTests.WriteServerInfo(w, maxClients: 8);
                w.WriteByte((int)Svc.SetView); w.WriteShort(1);
                w.WriteByte((int)Svc.SetView); w.WriteShort(2); // spectating player 2
                w.WriteByte((int)Svc.SignonNum); w.WriteByte(1);
            });
            Reliable(w => { w.WriteByte((int)Svc.SignonNum); w.WriteByte(2); });
            Reliable(w => { w.WriteByte((int)Svc.SignonNum); w.WriteByte(3); });
            Assert.NotNull(session.Host);

            // Prime signon stage 4 with tick 0 and tick 1 (20 Hz = 50 ms server tick).
            SendServerTick(10.00f, new Vector3(0, 0, 0), new Vector3(0, 0, 0), Vector3.Zero, Vector3.Zero, new Vector3(100, 0, 0));
            Step(0.01);
            Assert.Equal(DpProtocol.Signons, session.State.Signon);

            // Let a second tick arrive 50 ms later (at 10.05) and sample 5 client frames at 100 Hz (dt = 10 ms)
            // between tick 1 (10.05) and tick 2 (10.10).
            SendServerTick(10.05f, new Vector3(100, 0, 0), new Vector3(0, 20, 0), new Vector3(-4, 0, 0), new Vector3(0, 0, -4), new Vector3(200, 0, 0));
            Step(0.01);
            // At this point Clock.ServerPrevTime == 10.00, ServerTime == 10.05, Clock.Time ≈ 10.00.
            // Advance 4 more 10 ms frames until the next server tick at 10.10.
            for (int i = 0; i < 4; i++) Step(0.01);

            SendServerTick(10.10f, new Vector3(200, 0, 0), new Vector3(0, 40, 0), new Vector3(0, 0, 0), new Vector3(0, 0, 0), new Vector3(400, 0, 0));

            List<float> observedYaw = new();
            List<float> observedPmoveX = new();
            List<float> observedEnt3X = new();
            List<float> observedPunchX = new();
            QcVm vm = session.Host!.Vm;
            int ofsAngles = vm.FindGlobal("seen_angles")!.Offset;
            int ofsPmoveOrg = vm.FindGlobal("seen_pmove_org")!.Offset;
            int ofsPmoveVel = vm.FindGlobal("seen_pmove_vel")!.Offset;
            int ofsPunch = vm.FindGlobal("seen_punch")!.Offset;
            int ofsEnt3Org = vm.FindGlobal("seen_ent3_org")!.Offset;
            int ofsServerPrev = vm.FindGlobal("seen_serverprevtime")!.Offset;
            int ofsServerDelta = vm.FindGlobal("seen_serverdeltatime")!.Offset;

            for (int f = 0; f < 5; f++)
            {
                // Nudge local mouse angles before UpdateWorld to confirm spectator mouse movement never twitches the camera.
                session.State.ViewAngles = new QcVector(77, 199, 0);
                Step(0.01);
                observedYaw.Add(vm.GlobalVector(ofsAngles).Y);
                observedPmoveX.Add(vm.GlobalVector(ofsPmoveOrg).X);
                observedEnt3X.Add(vm.GlobalVector(ofsEnt3Org).X);
                observedPunchX.Add(vm.GlobalVector(ofsPunch).X);
                // pmove_vel must remain the uninterpolated newest server velocity (400).
                Assert.Equal(400f, vm.GlobalVector(ofsPmoveVel).X, 2);
            }

            // Across the 5 client render frames spanning 50 ms, camera yaw, pmove_org, getentity(#504),
            // and view_punchangle must progress strictly monotonically — not jump once at 20 Hz.
            for (int i = 1; i < observedYaw.Count; i++)
            {
                Assert.True(observedYaw[i] > observedYaw[i - 1] + 2f,
                    $"camera yaw did not interpolate smoothly between server ticks: [{string.Join(", ", observedYaw)}]");
                Assert.True(observedPmoveX[i] > observedPmoveX[i - 1] + 10f,
                    $"pmove_org did not interpolate smoothly: [{string.Join(", ", observedPmoveX)}]");
                Assert.True(observedEnt3X[i] > observedEnt3X[i - 1] + 20f,
                    $"getentity(#504) origin did not interpolate smoothly: [{string.Join(", ", observedEnt3X)}]");
                Assert.True(observedPunchX[i] > observedPunchX[i - 1] + 0.3f,
                    $"view_punchangle did not interpolate smoothly: [{string.Join(", ", observedPunchX)}]");
            }

            // Verify serverprevtime clamping on a >100 ms packet gap matches DpClientClock.
            SendServerTick(10.50f, new Vector3(300, 0, 0), new Vector3(0, 60, 0), Vector3.Zero, Vector3.Zero, Vector3.Zero);
            Step(0.01);
            Assert.Equal(10.40f, vm.GlobalFloat(ofsServerPrev), 3);
            Assert.Equal(0.10f, vm.GlobalFloat(ofsServerDelta), 3);
            Assert.Equal(session.Clock.ServerPrevTime, session.State.ServerPrevTime, 6);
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

        static void WriteEntity(DpMessageWriter w, int number, Vector3 origin, Vector3 angles)
        {
            w.WriteShort(number);
            uint bits = DpProtocol.E5FullUpdate | DpProtocol.E5Origin | DpProtocol.E5Origin32
                | DpProtocol.E5Angles | DpProtocol.E5Angles16 | DpProtocol.E5Model | DpProtocol.E5Extend1;
            w.WriteByte((int)(bits & 0xFF));
            w.WriteByte((int)((bits >> 8) & 0xFF));
            w.WriteVector(origin);
            WriteAngles16(w, angles);
            w.WriteByte(2);
        }
    }

    [Fact]
    public void Demo_Playback_Interpolates_Angles_And_ClientData_Through_UpdateWorld()
    {
        string root = Path.Combine(Path.GetTempPath(), "va-demo-interp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "placeholder.txt"), "x");
            using VirtualFileSystem vfs = new();
            Assert.True(vfs.Mount(root));
            CvarService cvars = new();
            ConfigInterpreter interpreter = new(cvars, path => vfs.Exists(path) ? vfs.ReadText(path) : null);
            LegacyQcHost services = new(cvars, vfs);
            using LegacyClientSession session = new(services, interpreter, new HeadlessLegacyPresentation(vfs));

            using MemoryStream stream = new();
            using (BinaryWriter writer = new(stream, Encoding.ASCII, leaveOpen: true))
            {
                writer.Write("-1\n"u8);
                void Record(Vector3 angles, Action<DpMessageWriter> encode)
                {
                    DpMessageWriter msg = new();
                    encode(msg);
                    writer.Write(msg.WrittenSpan.Length);
                    writer.Write(angles.X);
                    writer.Write(angles.Y);
                    writer.Write(angles.Z);
                    writer.Write(msg.WrittenSpan);
                }

                Record(Vector3.Zero, w =>
                {
                    DpServerMessageParserTests.WriteServerInfo(w);
                    w.WriteByte((int)Svc.SignonNum); w.WriteByte(1);
                    w.WriteByte((int)Svc.SignonNum); w.WriteByte(2);
                    w.WriteByte((int)Svc.SignonNum); w.WriteByte(3);
                });
                Record(new Vector3(0, 350, 0), w =>
                {
                    w.WriteByte((int)Svc.Time); w.WriteFloat(1.00f);
                    w.WriteByte((int)Svc.ClientData); w.WriteShort(DpProtocol.SuPunch1); w.WriteAngle16i(-10f);
                    w.WriteByte((int)Svc.Entities); w.WriteLong(1); w.WriteLong(0); w.WriteShort(0x8000);
                });
                Record(new Vector3(0, 10, 0), w =>
                {
                    w.WriteByte((int)Svc.Time); w.WriteFloat(1.05f);
                    w.WriteByte((int)Svc.ClientData); w.WriteShort(DpProtocol.SuPunch1); w.WriteAngle16i(0f);
                    w.WriteByte((int)Svc.Entities); w.WriteLong(2); w.WriteLong(0); w.WriteShort(0x8000);
                });
                Record(new Vector3(0, 30, 0), w =>
                {
                    w.WriteByte((int)Svc.Time); w.WriteFloat(1.10f);
                    w.WriteByte((int)Svc.ClientData); w.WriteShort(DpProtocol.SuPunch1); w.WriteAngle16i(0f);
                    w.WriteByte((int)Svc.Entities); w.WriteLong(3); w.WriteLong(0); w.WriteShort(0x8000);
                });
            }
            stream.Position = 0;

            session.PlayDemo(stream, now: 0, timeDemo: false);
            session.BeginFrame(0);
            Assert.True(session.ReadDemo());
            session.UpdateWorld();
            Assert.Equal(DpProtocol.Signons, session.State.Signon);
            Assert.Equal(1.0, session.Clock.Time, 4);

            // Advance 25 ms -> halfway between t=1.00 (yaw 350, punch -10) and t=1.05 (yaw 10, punch 0).
            session.BeginFrame(0.025);
            Assert.True(session.ReadDemo());
            session.UpdateWorld();
            Assert.Equal(1.025, session.Clock.Time, 4);
            Assert.Equal(360f, session.State.ViewAngles.Y, 2);
            Assert.Equal(-5f, session.State.PunchAngle.X, 1);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteAngles16(DpMessageWriter w, Vector3 angles)
    {
        w.WriteAngle16i(angles.X);
        w.WriteAngle16i(angles.Y);
        w.WriteAngle16i(angles.Z);
    }

    private static byte[] BuildInspectionProgram()
    {
        ProgsBuilder b = new();
        b.Int(0, "self", QcType.Entity);
        b.Float(0, "time");
        int viewAngles = b.Vector(0, 0, 0, "view_angles");
        int viewPunch = b.Vector(0, 0, 0, "view_punchangle");
        int pmoveOrg = b.Vector(0, 0, 0, "pmove_org");
        int pmoveVel = b.Vector(0, 0, 0, "pmove_vel");
        int serverPrev = b.Float(0, "serverprevtime");
        int serverDelta = b.Float(0, "serverdeltatime");

        int seenAngles = b.Vector(0, 0, 0, "seen_angles");
        int seenPunch = b.Vector(0, 0, 0, "seen_punch");
        int seenPmoveOrg = b.Vector(0, 0, 0, "seen_pmove_org");
        int seenPmoveVel = b.Vector(0, 0, 0, "seen_pmove_vel");
        int seenEnt3Org = b.Vector(0, 0, 0, "seen_ent3_org");
        int seenServerPrev = b.Float(0, "seen_serverprevtime");
        int seenServerDelta = b.Float(0, "seen_serverdeltatime");

        int entThree = b.Float(3);
        int fieldOrigin = b.Float(1);
        int getEntity = b.Builtin("getentityvec", 504);

        b.Function("CSQC_UpdateView");
        b.Emit(QcOp.StoreV, viewAngles, seenAngles);
        b.Emit(QcOp.StoreV, viewPunch, seenPunch);
        b.Emit(QcOp.StoreV, pmoveOrg, seenPmoveOrg);
        b.Emit(QcOp.StoreV, pmoveVel, seenPmoveVel);
        b.Emit(QcOp.StoreF, serverPrev, seenServerPrev);
        b.Emit(QcOp.StoreF, serverDelta, seenServerDelta);
        b.Emit(QcOp.StoreF, entThree, ProgsFile.OfsParm0);
        b.Emit(QcOp.StoreF, fieldOrigin, ProgsFile.OfsParm0 + 3);
        b.EmitRaw((int)QcOp.Call2, getEntity);
        b.Emit(QcOp.StoreV, ProgsFile.OfsReturn, seenEnt3Org);
        b.Emit(QcOp.Done);
        return b.Build();
    }

    [Theory]
    [InlineData(4, 240, 20)]
    [InlineData(5, 240, 20)]
    [InlineData(5, 500, 60)]
    [InlineData(6, 500, 60)]
    [InlineData(7, 360, 60)]
    public void BoundedClock_IsMonotonic_AndNeverCollapsesFrameTimeAtHighFps(int mode, int renderHz, int serverHz)
    {
        DpClientClock clock = new() { BoundMode = mode, TicRate = 1.0 / serverHz };
        clock.NetworkTimeReceived(50.0, signedOn: false);

        double dt = 1.0 / renderHz;
        double tickPeriod = 1.0 / serverHz;
        double wall = 0.0;
        double nextPacketAt = tickPeriod;
        int tickIndex = 0;
        double prevTime = clock.Time;

        // Deterministic packet arrival jitter (+/- 6 ms alternating).
        double[] jitter = { -0.004, 0.006, -0.002, 0.005, -0.006, 0.003 };

        for (int f = 0; f < renderHz * 6; f++)
        {
            wall += dt;
            clock.Advance(dt);
            if (wall >= nextPacketAt)
            {
                tickIndex++;
                double serverStamp = 50.0 + tickIndex * tickPeriod;
                clock.NetworkTimeReceived(serverStamp, signedOn: true);
                nextPacketAt = (tickIndex + 1) * tickPeriod + jitter[tickIndex % jitter.Length];
            }

            // Clock.Time must NEVER move backwards during normal bounded sync, and frametime must NEVER collapse to 0!
            Assert.True(clock.Time > prevTime,
                $"mode {mode} at {renderHz} Hz: Clock.Time moved backwards or stalled ({prevTime:F6} -> {clock.Time:F6}) on frame {f}");
            Assert.True(clock.RenderFrameTime >= dt * 0.49,
                $"mode {mode} at {renderHz} Hz: RenderFrameTime collapsed ({clock.RenderFrameTime:F6} vs dt {dt:F6}) on frame {f}");
            Assert.True(clock.Time - clock.OldTime >= dt * 0.49,
                $"mode {mode} at {renderHz} Hz: Time - OldTime collapsed ({clock.Time - clock.OldTime:F6}) on frame {f}");
            prevTime = clock.Time;
        }

        // Still tracks ~1 tick behind server time after convergence.
        Assert.InRange(clock.Time, clock.ServerTime - 2.5 * tickPeriod, clock.ServerTime + 0.5 * tickPeriod);

        // Explicit large jump (>0.5 s) still snaps Time to the mode's target, while RenderFrameTime stays smooth (FrameDelta).
        clock.Advance(dt);
        clock.NetworkTimeReceived(clock.ServerTime + 2.0, signedOn: true);
        double expectedSnap = mode == 7 && clock.TicRate > 0 ? clock.ServerTime - clock.TicRate : clock.ServerPrevTime;
        Assert.Equal(expectedSnap, clock.Time, 6);
        Assert.InRange(clock.RenderFrameTime, dt * 0.49, dt * 1.51);
    }

    [Fact]
    public void TeleportFixAngle_OnlySnapsViewEntity_AndToleratesSingleDroppedSetAngleWhileSpectating()
    {
        // 1. MoveLerpStates with fixAngleEntity only snaps that entity, never unrelated entities.
        DpEntityTable table = new();

        void ApplyTwo(int frameNum, double serverTime, double serverPrevTime, Vector3 org2, Vector3 org3, bool teleportFixAngle, int fixAngleEntity)
        {
            DpMessageWriter w = new();
            w.WriteLong(frameNum);
            w.WriteLong(0);
            WriteSimple(w, 2, org2);
            WriteSimple(w, 3, org3);
            w.WriteShort(0x8000);
            DpMessageReader r = new(w.ToArray());
            Assert.True(table.ReadFrame(r, 0, out DpEntityFrame frame, out string? error), error);
            table.MoveLerpStates(frame, serverTime, serverPrevTime, teleportFixAngle, fixAngleEntity);

            static void WriteSimple(DpMessageWriter writer, int num, Vector3 pos)
            {
                writer.WriteShort(num);
                uint bits = DpProtocol.E5FullUpdate | DpProtocol.E5Origin | DpProtocol.E5Origin32 | DpProtocol.E5Model | DpProtocol.E5Extend1;
                writer.WriteByte((int)(bits & 0xFF));
                writer.WriteByte((int)((bits >> 8) & 0xFF));
                writer.WriteVector(pos);
                writer.WriteByte(2);
            }
        }

        ApplyTwo(1, 10.00, 10.00, new Vector3(0, 0, 0), new Vector3(0, 0, 0), false, 2);
        int gen2 = table.SnapGeneration(2), gen3 = table.SnapGeneration(3);

        // Teleport fixangle for entity 2 must snap entity 2 while entity 3 interpolates smoothly.
        ApplyTwo(2, 10.05, 10.00, new Vector3(100, 0, 0), new Vector3(100, 0, 0), teleportFixAngle: true, fixAngleEntity: 2);
        Assert.Equal(gen2 + 1, table.SnapGeneration(2));
        Assert.Equal(gen3, table.SnapGeneration(3));
        table.EvaluatePose(2, 10.025, noLerp: false, lerpExcess: 0f, out Vector3 org2Mid, out _);
        table.EvaluatePose(3, 10.025, noLerp: false, lerpExcess: 0f, out Vector3 org3Mid, out _);
        Assert.Equal(100f, org2Mid.X, 2);
        Assert.Equal(50f, org3Mid.X, 2);

        // 2. CsqcClientState: single dropped svc_setangle while spectating entity 2 does NOT snap;
        //    switching targets (svc_setview 3) or a >90 deg teleporter cut DOES snap.
        CsqcClientState state = new() { Signon = DpProtocol.Signons };
        state.SetView(1); // RealPlayerEntity = 1
        state.SetView(2); // Spectating player 2

        state.SyncNetworkTime(10.00, 10.00, 10.00);
        state.ApplySetAngle(new QcVector(0, 10, 0));
        Assert.True(state.IsTeleportFixAngle); // first fixangle snaps

        state.SyncNetworkTime(10.05, 10.00, 10.00);
        state.ApplySetAngle(new QcVector(0, 20, 0));
        Assert.False(state.IsTeleportFixAngle);

        // Tick 3: dropped svc_setangle.
        state.SyncNetworkTime(10.10, 10.05, 10.05);
        Assert.False(state.FixAngle0);

        // Tick 4: svc_setangle returns on the same spectated entity with a normal turn -> smooth lerp, NO snap!
        state.SyncNetworkTime(10.15, 10.10, 10.10);
        state.ApplySetAngle(new QcVector(0, 40, 0));
        Assert.False(state.IsTeleportFixAngle);
        Assert.Equal(20f, state.MViewAngles1.Y, 3);
        Assert.Equal(40f, state.MViewAngles0.Y, 3);
        state.LerpPlayer(0.5f);
        Assert.Equal(30f, state.ViewAngles.Y, 3);

        // Target switch (svc_setview 3) on consecutive tick MUST snap even though FixAngle1 was true!
        state.SyncNetworkTime(10.20, 10.15, 10.15);
        state.SetView(3);
        state.ApplySetAngle(new QcVector(0, 160, 0));
        Assert.True(state.IsTeleportFixAngle);
        Assert.Equal(160f, state.MViewAngles1.Y, 3);
        state.LerpPlayer(0.25f);
        Assert.Equal(160f, state.ViewAngles.Y, 3);

        // Large >90 deg turn after a dropped tick (teleporter) MUST snap.
        state.SyncNetworkTime(10.25, 10.20, 10.20);
        state.ApplySetAngle(new QcVector(0, 170, 0));
        state.SyncNetworkTime(10.30, 10.25, 10.25); // dropped
        state.SyncNetworkTime(10.35, 10.30, 10.30);
        state.ApplySetAngle(new QcVector(0, 30, 0)); // 140 deg delta
        Assert.True(state.IsTeleportFixAngle);
        Assert.Equal(30f, state.MViewAngles1.Y, 3);
    }

    [Fact]
    public void EvaluatePose_ClampsSmoothlyAtOnePlusExcess_AndSpectatingBridgesBriefPacketJitter()
    {
        DpEntityTable table = new();
        void Push(int frameNum, double t, double prevT, Vector3 pos)
        {
            DpMessageWriter w = new();
            w.WriteLong(frameNum);
            w.WriteLong(0);
            w.WriteShort(2);
            uint bits = DpProtocol.E5FullUpdate | DpProtocol.E5Origin | DpProtocol.E5Origin32 | DpProtocol.E5Model | DpProtocol.E5Extend1;
            w.WriteByte((int)(bits & 0xFF));
            w.WriteByte((int)((bits >> 8) & 0xFF));
            w.WriteVector(pos);
            w.WriteByte(2);
            w.WriteShort(0x8000);
            Assert.True(table.ReadFrame(new DpMessageReader(w.ToArray()), 0, out DpEntityFrame f, out string? err), err);
            table.MoveLerpStates(f, t, prevT, false, -1);
        }

        Push(1, 10.00, 10.00, new Vector3(0, 0, 0));
        Push(2, 10.05, 10.00, new Vector3(100, 0, 0));

        // Past 1.0 + excess (frac = 2.0 with excess = 0.25): holds smoothly at 1.25 (125) instead of snapping backward to 100!
        table.EvaluatePose(2, 10.10, noLerp: false, lerpExcess: 0.25f, out Vector3 held, out _);
        Assert.Equal(125f, held.X, 2);

        // Once ClearLerpDeltaTimes runs (entity not updated on next tick), settles cleanly to NewOrigin (100).
        table.ClearLerpDeltaTimes();
        table.EvaluatePose(2, 10.10, noLerp: false, lerpExcess: 0.25f, out Vector3 settled, out _);
        Assert.Equal(100f, settled.X, 2);

        // CsqcClientState.EffectiveLerpExcess bridges brief packet jitter while spectating even when cl_lerpexcess == 0.
        CsqcClientState state = new() { Signon = DpProtocol.Signons, LerpExcess = 0f, NetworkEntities = table };
        state.SetView(1);
        state.SetView(2);
        state.SyncNetworkTime(10.05, 10.00, 10.06);
        state.ApplySetAngle(new QcVector(0, 20, 0));
        Assert.True(state.IsSpectating);
        Assert.Equal(CsqcClientState.SpectateLerpExcess, state.EffectiveLerpExcess, 4);
        Assert.Equal(0f, state.LerpExcess); // user's cvar value is not mutated
    }

    [Fact]
    public void AddEntity_PreservesSourceEdict_AndDeferredViewModelMatchesFinalCameraTransform()
    {
        ProgsBuilder b = new();
        b.Int(0, "self", QcType.Entity);
        b.Float(0, "time");
        int entVar = b.Int(0, "vm_ent", QcType.Entity);
        int childVar = b.Int(0, "vm_child", QcType.Entity);
        int addEntity = b.Builtin("addentity", 302);

        b.Function("CSQC_UpdateView");
        b.Emit(QcOp.StoreF, entVar, ProgsFile.OfsParm0);
        b.EmitRaw((int)QcOp.Call1, addEntity);
        b.Emit(QcOp.StoreF, childVar, ProgsFile.OfsParm0);
        b.EmitRaw((int)QcOp.Call1, addEntity);
        b.Emit(QcOp.Done);

        byte[] prog = b.Build();
        string root = Path.Combine(Path.GetTempPath(), "va-vm-tag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string modelRel = "models/test_vm.md3";
            Directory.CreateDirectory(Path.Combine(root, "models"));
            File.WriteAllBytes(Path.Combine(root, modelRel), BuildMinimalMd3());

            using VirtualFileSystem vfs = new();
            Assert.True(vfs.Mount(root));
            CvarService cvars = new();
            ConfigInterpreter interpreter = new(cvars, _ => null);
            LegacyQcHost services = new(cvars, vfs);
            CsqcConsole console = new(interpreter, services);
            CsqcClientState state = new();
            state.ApplyPrecache(2, isSound: false, modelRel);

            RecordingScene scene = new();
            HeadlessLegacyPresentation pres = new(vfs);
            FormatLegacyModels models = new(vfs);
            QcVector camOrigin = new(100, 200, 300);
            QcVector camAngles = new(10, 90, 0);
            models.View = () => (camOrigin, camAngles);
            StubPresentation wrapper = new(pres, scene, models);

            using CsqcHost host = new(prog, prog.Length, Crc16.Block(prog), services, console, wrapper, state);
            Assert.True(host.Init(), host.FaultMessage);

            // Spawn an RF_VIEWMODEL parent edict and an attached child edict, then submit both via #302 addentity.
            int vmEdict = host.Vm.AllocEdict();
            host.Vm.FieldFloat(vmEdict, host.Fields.ModelIndex) = 2;
            host.Vm.FieldVector(vmEdict, host.Fields.Origin) = new QcVector(10, -4, -6);
            host.Vm.FieldFloat(vmEdict, host.Fields.RenderFlags) = 1; // RF_VIEWMODEL

            int childEdict = host.Vm.AllocEdict();
            host.Vm.FieldFloat(childEdict, host.Fields.ModelIndex) = 2;
            host.Vm.FieldVector(childEdict, host.Fields.Origin) = new QcVector(2, 0, 1);
            host.Vm.FieldInt(childEdict, host.Fields.TagEntity) = vmEdict;

            host.Vm.GlobalInt(host.Vm.FindGlobal("vm_ent")!.Offset) = vmEdict;
            host.Vm.GlobalInt(host.Vm.FindGlobal("vm_child")!.Offset) = childEdict;

            Assert.True(host.UpdateView(1024, 768, 0.01), host.FaultMessage);

            // Both #302 addentity submissions must have Edict == 0 (one-off) AND SourceEdict == actual VM edict!
            Assert.Equal(2, scene.Submitted.Count);
            Assert.Equal(0, scene.Submitted[0].Edict);
            Assert.Equal(vmEdict, scene.Submitted[0].SourceEdict);
            Assert.Equal(0, scene.Submitted[1].Edict);
            Assert.Equal(childEdict, scene.Submitted[1].SourceEdict);

            // Deferred TagMatrix(..., applyViewTransform: false) returns view-local placement + isViewModel == true
            // for BOTH the root viewmodel AND its attached child, and composing against a later-updated camera
            // matches immediate TagMatrix evaluated at that final camera!
            Assert.Equal(0, models.TagMatrix(childEdict, 0, out BoneMatrix viewLocal, out bool isViewModel, applyViewTransform: false));
            Assert.True(isViewModel);

            camOrigin = new QcVector(500, -120, 64);
            camAngles = new QcVector(-15, 135, 0);
            BoneMatrix composed = BoneMatrix.Concat(FormatLegacyModels.ViewMatrix(camOrigin, camAngles), viewLocal);
            Assert.Equal(0, models.TagMatrix(childEdict, 0, out BoneMatrix immediateAtFinal, out bool isVmFinal, applyViewTransform: true));
            Assert.True(isVmFinal);

            Assert.Equal(immediateAtFinal.Origin.X, composed.Origin.X, 3);
            Assert.Equal(immediateAtFinal.Origin.Y, composed.Origin.Y, 3);
            Assert.Equal(immediateAtFinal.Origin.Z, composed.Origin.Z, 3);
            Assert.Equal(immediateAtFinal.Fwd.X, composed.Fwd.X, 4);
            Assert.Equal(immediateAtFinal.Fwd.Y, composed.Fwd.Y, 4);
            Assert.Equal(immediateAtFinal.Fwd.Z, composed.Fwd.Z, 4);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        static byte[] BuildMinimalMd3()
        {
            using MemoryStream ms = new();
            using BinaryWriter bw = new(ms, Encoding.ASCII, leaveOpen: true);
            bw.Write("IDP3"u8);
            bw.Write(15);
            bw.Write(new byte[64]);
            bw.Write(0);
            bw.Write(1);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(108);
            bw.Write(164);
            bw.Write(164);
            bw.Write(164);
            for (int i = 0; i < 10; i++) bw.Write(0f);
            bw.Write(new byte[16]);
            return ms.ToArray();
        }
    }

    private sealed class RecordingScene : ILegacyScene
    {
        public readonly List<LegacyRenderEntity> Submitted = new();
        public void ClearScene() => Submitted.Clear();
        public void AddEngineEntities(int drawMask) { }
        public bool AddEntity(in LegacyRenderEntity entity) { Submitted.Add(entity); return true; }
        public bool SetProperty(int property, QcVector a, QcVector b) => true;
        public bool GetProperty(int property, out QcVector value) { value = default; return true; }
        public void RenderScene() { }
        public void AddDynamicLight(in LegacyDynamicLight light) { }
        public void DrawPolygon(string texture, int drawFlags, bool is2D, ReadOnlySpan<LegacyPolygonVertex> vertices) { }
        public QcVector Unproject(QcVector screen) => default;
        public QcVector Project(QcVector world) => default;
        public void CalcRefdef(in LegacyRefdefInput input) { }
        public void SetLightStyle(int style, string map) { }
        public QcVector GetLight(QcVector point, int flags, out QcVector ambient, out QcVector diffuse, out QcVector direction)
        { ambient = diffuse = direction = default; return default; }
    }

    private sealed class StubPresentation(HeadlessLegacyPresentation inner, ILegacyScene scene, FormatLegacyModels models) : ILegacyPresentation
    {
        public ILegacyScene Scene => scene;
        public ILegacyDraw Draw => inner.Draw;
        public ILegacySound Sound => inner.Sound;
        public ILegacyWorld World => inner.World;
        public ILegacyModels Models => models;
        public ILegacyEffects Effects => inner.Effects;
        public void Attach(CsqcHost host) { inner.Attach(host); models.Attach(host); }
    }
}
