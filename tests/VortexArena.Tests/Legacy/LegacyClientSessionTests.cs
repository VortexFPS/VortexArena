using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using VortexArena.Common.Config;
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
/// The whole legacy client - connection, clock, client program, input history - against a scripted
/// server: everything the live join against a real DarkPlaces server found working or broken, pinned
/// here so it stays that way without a server. (The live run itself is tools/dp-probe.)
/// </summary>
public partial class LegacyClientSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Demo_Closes_Immediately_At_Eof_Or_Recorded_Disconnect(bool recordedDisconnect)
    {
        using Rig rig = new(localProgram: false);
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("-1\n"u8);
            if (recordedDisconnect)
            {
                writer.Write(1);
                writer.Write(0f);
                writer.Write(0f);
                writer.Write(0f);
                writer.Write((byte)Svc.Disconnect);
            }
        }
        stream.Position = 0;
        rig.Session.PlayDemo(stream, 0, timeDemo: true);

        Assert.False(rig.Session.ReadDemo());
        Assert.False(rig.Session.DemoPlaying);
        Assert.False(stream.CanRead);
        Assert.Equal(DpClientState.Disconnected, rig.Session.Client.State);
    }

    [Fact]
    public void Timedemo_reads_one_record_per_frame_before_during_and_after_signon()
    {
        using Rig rig = new(localProgram: false);
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("-1\n"u8);
            void Record(Action<DpMessageWriter> encode)
            {
                DpMessageWriter message = new();
                encode(message);
                writer.Write(message.WrittenSpan.Length);
                writer.Write(0f);
                writer.Write(0f);
                writer.Write(0f);
                writer.Write(message.WrittenSpan);
            }
            Record(w => DpServerMessageParserTests.WriteServerInfo(w));
            for (int stage = 1; stage <= 3; stage++)
                Record(w => { w.WriteByte(25); w.WriteByte(stage); });
            Record(w => { w.WriteByte((int)Svc.Entities); w.WriteLong(1); w.WriteLong(0); w.WriteShort(0x8000); });
            Record(w => w.WriteByte((int)Svc.Nop));
        }
        stream.Position = 0;
        rig.Session.PlayDemo(stream, 0, timeDemo: true);
        for (int frame = 1; frame <= 6; frame++)
        {
            Assert.True(rig.Session.ReadDemo());
            Assert.Equal(frame, rig.Session.DemoMessages);
            Assert.Equal(Math.Min(frame - 1, DpProtocol.Signons), rig.Session.State.Signon);
        }
        Assert.Equal(0, rig.Session.MessagesNotDecoded);
        Assert.False(rig.Session.ReadDemo());
    }

    /// <summary>
    /// A client program that reads two bytes per entity update into globals and counts its frames -
    /// enough to show that the bytes of svc_csqcentities reach the program and the parser resumes at
    /// the right place after it.
    /// </summary>
    private static byte[] Program()
    {
        ProgsBuilder b = new();
        b.Int(0, "self", QcType.Entity);
        b.Float(0, "time");
        int first = b.Float(0, "ent_first"), second = b.Float(0, "ent_second"), frames = b.Float(0, "frames_drawn"), one = b.Float(1);
        int readByte = b.Builtin("ReadByte", 360);
        b.Function("CSQC_UpdateView");
        b.Emit(QcOp.AddF, frames, one, frames);
        b.Emit(QcOp.Done);
        b.Function("CSQC_Ent_Update");
        b.EmitRaw((int)QcOp.Call0, readByte);
        b.Emit(QcOp.StoreF, ProgsFile.OfsReturn, first);
        b.EmitRaw((int)QcOp.Call0, readByte);
        b.Emit(QcOp.StoreF, ProgsFile.OfsReturn, second);
        b.Emit(QcOp.Done);
        b.Function("CSQC_Ent_Remove");
        b.Emit(QcOp.Done);
        return b.Build();
    }

    private sealed class Rig : IDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "va-session-" + Guid.NewGuid().ToString("N"));
        public readonly VirtualFileSystem Vfs = new();
        public readonly CvarService Cvars = new();
        public readonly LegacyClientSession Session;
        public readonly List<string> Events = new(), Commands = new();
        public readonly StringBuilder Printed = new();
        public DpNetChannel Server = new(0);
        public readonly List<byte[]> ToClient = new();
        public readonly byte[] ProgramBytes;
        public double Now;
        public int Frame = 500, Nops, MoveDatagrams;

        public Rig(bool localProgram, byte[]? program = null, Action<LegacyClientOptions>? configure = null)
        {
            ProgramBytes = program ?? Program();
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, "placeholder.txt"), "x");
            if (localProgram) File.WriteAllBytes(Path.Combine(Root, "csprogs.dat"), ProgramBytes);
            Assert.True(Vfs.Mount(Root));
            ConfigInterpreter interpreter = new(Cvars, path => Vfs.Exists(path) ? Vfs.ReadText(path) : null);
            LegacyQcHost services = new(Cvars, Vfs) { PrintSink = s => Printed.Append(s) };
            LegacyClientOptions options = new();
            options.Client.NetFps = 1000;
            options.Client.Signon.Rate = 1_000_000;
            configure?.Invoke(options);
            Session = new LegacyClientSession(services, interpreter, new HeadlessLegacyPresentation(Vfs), options);
            Session.Event += Events.Add;
        }

        private static byte[] Oob(string text)
        {
            byte[] t = Encoding.ASCII.GetBytes(text);
            byte[] p = new byte[4 + t.Length];
            p[0] = p[1] = p[2] = p[3] = 0xFF;
            t.CopyTo(p, 4);
            return p;
        }

        public void Take(IReadOnlyList<byte[]> sent)
        {
            foreach (byte[] d in sent)
            {
                if (d.Length >= 4 && d[0] == 0xFF && d[1] == 0xFF && d[2] == 0xFF && d[3] == 0xFF)
                {
                    string text = Encoding.ASCII.GetString(d, 4, d.Length - 4);
                    if (text == "getchallenge") ToClient.Add(Oob("challenge abc"));
                    else if (text.StartsWith("connect\\", StringComparison.Ordinal)) { Server = new DpNetChannel(Now); ToClient.Add(Oob("accept")); }
                    continue;
                }
                if (Server.Receive(d, Now, ToClient, out byte[]? message) != DpChannelReceive.Message) continue;
                DpMessageReader r = new(message!);
                bool move = false;
                while (r.Position < r.Length && !r.BadRead)
                {
                    int clc = r.ReadByte();
                    if (clc == 1) Nops++;
                    else if (clc == 3) { r.ReadSpan(55); move = true; }
                    else if (clc == 4) Commands.Add(r.ReadString());
                    else if (clc == 50) r.ReadLong();
                    else if (clc == 51) { r.ReadLong(); r.ReadUShort(); }
                    else break;
                }
                if (move) MoveDatagrams++;
            }
        }

        public void Step(double dt = 0.01, LegacyInput input = default)
        {
            Now += dt;
            Session.BeginFrame(Now);
            byte[][] batch = ToClient.ToArray();
            ToClient.Clear();
            foreach (byte[] d in batch) Session.Receive(d, Now);
            Take(Session.Frame(Now, input));
            Session.Draw(dt);
            Server.Transmit(default, Now, ToClient);
        }

        public void Settle(int steps = 30)
        {
            for (int i = 0; i < steps; i++) Step();
        }

        public void Reliable(Action<DpMessageWriter> build)
        {
            build(Server.Reliable);
            Server.Transmit(default, Now, ToClient);
            Settle();
        }

        public void Unreliable(Action<DpMessageWriter> build)
        {
            DpMessageWriter w = new();
            build(w);
            Server.Transmit(w.WrittenSpan, Now, ToClient);
        }

        public void Dispose()
        {
            Session.Dispose();
            Vfs.Dispose();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }

    [Fact]
    public void Session_samples_connect_timeout_at_accept_and_message_timeout_on_fresh_server_traffic()
    {
        using Rig rig = new(localProgram: false);
        rig.Cvars.Set("net_connecttimeout", "12");
        rig.Cvars.Set("net_messagetimeout", "6");
        rig.Session.Connect(0);
        rig.Settle();
        DpClient client = rig.Session.Client;
        Assert.Equal(DpClientState.Connected, client.State);
        double accepted = client.Channel.LastMessageTime;
        Assert.Equal(accepted + 12, client.Channel.TimeoutAt);
        rig.Cvars.Set("net_connecttimeout", "4");
        Assert.Equal(accepted + 12, client.Channel.TimeoutAt);

        rig.Unreliable(w => w.WriteByte(1)); // svc_nop
        rig.Step();
        double received = rig.Now;
        Assert.Equal(received + 6, client.Channel.TimeoutAt);
        rig.Cvars.Set("net_messagetimeout", "2");
        Assert.Equal(received + 6, client.Channel.TimeoutAt);
        rig.Unreliable(w => w.WriteByte(1));
        rig.Step();
        double deadline = rig.Now + 2;
        Assert.Equal(deadline, client.Channel.TimeoutAt);
        client.Update(deadline);
        Assert.Equal(DpClientState.Connected, client.State);
        client.Update(deadline + 0.01);
        Assert.Equal(DpClientState.TimedOut, client.State);
    }

    [Fact]
    public void Joins_Runs_The_Local_Program_Decodes_Csqc_Entities_And_Sends_Predicted_Input()
    {
        using Rig rig = new(localProgram: true);
        LegacyClientSession session = rig.Session;
        session.Connect(0);
        rig.Settle();
        Assert.Equal(DpClientState.Connected, session.Client.State);

        // Signon 1 names a client program the game data already has: no download, straight to prespawn,
        // and the program is running before the next server message can arrive.
        rig.Reliable(w =>
        {
            w.WriteByte(9); w.WriteString("csqc_progname csprogs.dat\n");
            w.WriteByte(9); w.WriteString($"csqc_progsize {rig.ProgramBytes.Length}\n");
            w.WriteByte(9); w.WriteString($"csqc_progcrc {Crc16.Block(rig.ProgramBytes)}\n");
            w.WriteByte(9); w.WriteString("cl_serverextension_download 2\n");
            DpServerMessageParserTests.WriteServerInfo(w, maxClients: 8);
            w.WriteByte(5); w.WriteShort(1);   // svc_setview 1
            w.WriteByte(25); w.WriteByte(1);   // svc_signonnum 1
        });
        Assert.Contains("prespawn", rig.Commands);
        Assert.DoesNotContain(rig.Commands, c => c.StartsWith("download", StringComparison.Ordinal));
        Assert.NotNull(session.Host);
        Assert.True(session.Host!.Initialized);
        Assert.Equal(1, session.ProgramsStarted);
        Assert.Contains(rig.Events, e => e.Contains("from the game data") && e.Contains("CSQC_Init completed"));
        // The map named by the server is not in this test's data: an empty world, and the client goes on.
        Assert.Contains("not in the game data", ((HeadlessLegacyPresentation)session.Presentation).Map.LoadError);

        // Signon 2 and 3. Two commands stuffed in one string stay two commands (the second is not
        // glued to the first), "cmd" is forwarded with $gameversion filled in, and the program has
        // not been asked to draw yet.
        rig.Reliable(w =>
        {
            w.WriteByte(9); w.WriteString("set probe_a 1\nset probe_b \"two words\"\n");
            w.WriteByte(25); w.WriteByte(2);
        });
        Assert.Contains("spawn", rig.Commands);
        Assert.Equal("1", rig.Cvars.GetString("probe_a"));
        Assert.Equal("two words", rig.Cvars.GetString("probe_b"));
        rig.Reliable(w =>
        {
            w.WriteByte(9); w.WriteString("cmd clientversion $gameversion\n");
            w.WriteByte(25); w.WriteByte(3);
        });
        Assert.Equal(new[] { "begin", "clientversion 806" }, rig.Commands.Skip(rig.Commands.Count - 2));
        Assert.Equal(0, session.FramesDrawn);
        Assert.Equal(0, rig.MoveDatagrams);

        // The first update: time, a CSQC entity whose two payload bytes only the program can measure,
        // then - after it - an entity frame. If the program did not consume exactly its bytes, the
        // parser would not find svc_entities where it is.
        rig.Unreliable(w =>
        {
            w.WriteByte(7); w.WriteFloat(10.0f);
            w.WriteByte(58); w.WriteShort(77); w.WriteByte(41); w.WriteByte(42); w.WriteShort(0);
            w.WriteByte(57); w.WriteLong(rig.Frame++); w.WriteLong(0);
            w.WriteShort(0x8000);
        });
        rig.Step();
        Assert.Equal(DpProtocol.Signons, session.State.Signon);
        Assert.Equal(1, session.EntityFrames);
        Assert.Equal(0, session.MessagesNotDecoded);
        Assert.Equal(1, session.Host.EntityUpdates);
        Assert.Equal(0, session.Host.DesyncCount);
        Assert.Equal(0, session.Host.ReadsOutsideMessage);
        QcVm vm = session.Host.Vm;
        Assert.Equal(41, vm.GlobalFloat(vm.FindGlobal("ent_first")!.Offset));
        Assert.Equal(42, vm.GlobalFloat(vm.FindGlobal("ent_second")!.Offset));
        Assert.True(session.Host.EdictForServerEntity(77) > 0);
        // Until now the clock simply was the server's.
        Assert.Equal(10.0, session.State.Time, 3);

        // In the game: a second of frames at 100 Hz with a 50 Hz server. The clock runs between
        // stamps, input goes out, each command sent enters the history the program predicts from.
        LegacyInput forward = new() { ForwardMove = 360 };
        for (int i = 0; i < 100; i++)
        {
            if (i % 2 == 0)
                rig.Unreliable(w =>
                {
                    w.WriteByte(7); w.WriteFloat(10.0f + (i + 2) * 0.01f);
                    w.WriteByte(57); w.WriteLong(rig.Frame++); w.WriteLong((int)session.Client.ServerMoveSequence);
                    w.WriteShort(0x8000);
                });
            rig.Step(0.01, forward);
        }
        Assert.InRange(session.State.Time, 10.9, 11.05);
        Assert.InRange(session.FramesDrawn, 99, 101);
        Assert.Equal(session.FramesDrawn, (long)vm.GlobalFloat(vm.FindGlobal("frames_drawn")!.Offset));
        Assert.Equal(0, session.FramesFaulted);
        Assert.InRange(rig.MoveDatagrams, 90, 101);
        Assert.Equal(51, session.EntityFrames);
        CsqcUserCommand head = session.State.MoveCommands[0], previous = session.State.MoveCommands[1];
        Assert.Equal(360, head.ForwardMove);
        Assert.Equal(360, previous.ForwardMove);
        Assert.True(head.Sequence >= previous.Sequence && previous.Sequence > 0);
        Assert.InRange(previous.FrameTime, 0.005f, 0.03f);
        // Sequences in the history are distinct and descending past the head: one entry per packet sent.
        uint[] sequences = session.State.MoveCommands.Skip(1).Take(20).Select(c => c.Sequence).ToArray();
        Assert.Equal(sequences.OrderByDescending(s => s), sequences);
        Assert.Equal(sequences.Length, sequences.Distinct().Count());

        // A new level: the program is shut down and a new one started for it.
        CsqcHost old = session.Host;
        rig.Reliable(w =>
        {
            DpServerMessageParserTests.WriteServerInfo(w, maxClients: 8);
            w.WriteByte(5); w.WriteShort(1);
            w.WriteByte(25); w.WriteByte(1);
        });
        Assert.NotSame(old, session.Host);
        Assert.True(old.Disabled);
        Assert.Equal(2, session.ProgramsStarted);
        Assert.Equal(1, session.State.Signon);

        rig.Take(session.Disconnect(rig.Now));
        Assert.Null(session.Host);
        Assert.Equal(DpClientState.Disconnected, session.Client.State);
    }

    [Fact]
    public void A_Program_That_Is_Not_The_One_Named_Is_Downloaded_And_Keepalives_Cover_A_Long_Load()
    {
        using Rig rig = new(localProgram: false);
        LegacyClientSession session = rig.Session;
        session.Connect(0);
        rig.Settle();
        rig.Reliable(w =>
        {
            w.WriteByte(9); w.WriteString($"csqc_progname csprogs.dat\ncsqc_progsize {rig.ProgramBytes.Length}\ncsqc_progcrc {Crc16.Block(rig.ProgramBytes)}\ncl_serverextension_download 2\n");
            DpServerMessageParserTests.WriteServerInfo(w, maxClients: 8);
            w.WriteByte(25); w.WriteByte(1);
        });
        // Not in the game data: asked for, and no program (and no prespawn) until it has arrived.
        Assert.Contains("download csprogs.dat deflate", rig.Commands);
        Assert.DoesNotContain("prespawn", rig.Commands);
        Assert.Null(session.Host);

        byte[] wire = DpDownload.DeflateBytes(rig.ProgramBytes);
        rig.Reliable(w => { w.WriteByte(9); w.WriteString($"cl_downloadbegin {wire.Length} csprogs.dat deflate\n"); });
        Assert.Contains("sv_startdownload", rig.Commands);
        rig.Unreliable(w => { w.WriteByte(50); w.WriteLong(0); w.WriteShort(wire.Length); w.WriteBytes(wire); });
        rig.Settle(3);
        rig.Unreliable(w => { w.WriteByte(50); w.WriteLong(wire.Length); w.WriteShort(0); });
        rig.Settle(3);
        rig.Reliable(w => { w.WriteByte(9); w.WriteString($"cl_downloadfinished {wire.Length} {Crc16.Block(wire)} csprogs.dat\n"); });
        Assert.Contains("prespawn", rig.Commands);
        Assert.NotNull(session.Host);
        Assert.Contains(rig.Events, e => e.Contains("downloaded") && e.Contains("CSQC_Init completed"));

        // CL_KeepaliveMessage: asked from inside long work, it answers with a nop once five seconds
        // have passed since anything was sent, and with nothing before that.
        int nops = rig.Nops;
        Assert.Empty(session.KeepAlive(rig.Now + 1));
        Assert.Empty(session.KeepAlive(rig.Now + 4));
        rig.Now += 6;
        rig.Take(session.KeepAlive(rig.Now));
        Assert.Equal(nops + 1, rig.Nops);
        Assert.Empty(session.KeepAlive(rig.Now + 1));
        rig.Now += 5.5;
        rig.Take(session.KeepAlive(rig.Now));
        Assert.Equal(nops + 2, rig.Nops);
    }

    [Fact]
    public void A_Program_With_The_Wrong_Checksum_Is_Refused_And_Reported()
    {
        using Rig rig = new(localProgram: false);
        LegacyClientSession session = rig.Session;
        session.Connect(0);
        rig.Settle();
        byte[] other = Enumerable.Range(0, 3000).Select(i => (byte)(i * 7)).ToArray();
        byte[] wire = DpDownload.DeflateBytes(other);
        rig.Reliable(w =>
        {
            w.WriteByte(9); w.WriteString($"csqc_progname csprogs.dat\ncsqc_progsize {other.Length}\ncsqc_progcrc {Crc16.Block(other)}\ncl_serverextension_download 2\n");
            DpServerMessageParserTests.WriteServerInfo(w, maxClients: 8);
            w.WriteByte(25); w.WriteByte(1);
        });
        rig.Reliable(w => { w.WriteByte(9); w.WriteString($"cl_downloadbegin {wire.Length} csprogs.dat deflate\n"); });
        rig.Unreliable(w => { w.WriteByte(50); w.WriteLong(0); w.WriteShort(wire.Length); w.WriteBytes(wire); });
        rig.Settle(3);
        rig.Reliable(w => { w.WriteByte(9); w.WriteString($"cl_downloadfinished {wire.Length} {Crc16.Block(wire)} csprogs.dat\n"); });
        // The bytes are what the server named, but they are not a program: refused with the reason, no throw.
        Assert.Null(session.Host);
        Assert.NotNull(session.ProgramError);
        Assert.Contains(rig.Events, e => e.Contains("refused"));
        Assert.Equal(DpClientState.Connected, session.Client.State);
    }

    [Fact]
    public void Continuous_SetAngle_WhileSpectating_LocksAndInterpolatesViewAngles_UntilCleared()
    {
        // Issue #48: on a legacy server when spectating a player, the server sends svc_setangle every tick.
        // DarkPlaces sets cl.fixangle[0..1] and interpolates cl.viewangles between cl.mviewangles[1..0]
        // on every render frame so mouse/pad movement cannot warp the POV between net snapshots.
        using Rig rig = new(localProgram: true);
        LegacyClientSession session = rig.Session;
        session.Connect(0);
        rig.Settle();
        rig.Reliable(w =>
        {
            w.WriteByte(9); w.WriteString($"csqc_progname csprogs.dat\ncsqc_progsize {rig.ProgramBytes.Length}\ncsqc_progcrc {Crc16.Block(rig.ProgramBytes)}\n");
            DpServerMessageParserTests.WriteServerInfo(w, maxClients: 8);
            w.WriteByte(25); w.WriteByte(1);
            w.WriteByte(25); w.WriteByte(2);
            w.WriteByte(25); w.WriteByte(3);
            w.WriteByte((int)Svc.Entities); w.WriteLong(1); w.WriteLong(0); w.WriteShort(0x8000);
        });
        Assert.Equal(DpProtocol.Signons, session.State.Signon);
        Assert.False(session.State.FixAngle0);

        // Snapshot 1: server begins spectate fixangle stream at yaw=10.
        rig.Unreliable(w =>
        {
            w.WriteByte((int)Svc.Time); w.WriteFloat(1.0f);
            w.WriteByte((int)Svc.SetAngle); w.WriteAngle16i(0f); w.WriteAngle16i(10f); w.WriteAngle16i(0f);
        });
        rig.Step();
        Assert.True(session.State.FixAngle0);
        Assert.False(session.State.FixAngle1);
        Assert.InRange(session.State.ViewAngles.Y, 9.9f, 10.1f);

        // Snapshot 2 (50ms later): server updates spectatee aim to yaw=30.
        rig.Unreliable(w =>
        {
            w.WriteByte((int)Svc.Time); w.WriteFloat(1.05f);
            w.WriteByte((int)Svc.SetAngle); w.WriteAngle16i(0f); w.WriteAngle16i(30f); w.WriteAngle16i(0f);
        });
        rig.Step();
        Assert.True(session.State.FixAngle0);
        Assert.True(session.State.FixAngle1);

        // Even if something tries to drift ViewAngles between snapshots, the next frame's
        // BeginFrame/UpdateWorld/Draw restores the interpolated server-fixed angle (between 10 and 30).
        session.State.ViewAngles = new QcVector(45f, -120f, 0f);
        rig.Now += 0.01;
        session.BeginFrame(rig.Now);
        session.Draw(0.01);
        Assert.InRange(session.State.ViewAngles.X, -0.1f, 0.1f);
        Assert.InRange(session.State.ViewAngles.Y, 9.9f, 30.1f);

        // Snapshot 3 without svc_setangle (player leaves spectate / returns to free observer or joins):
        // FixAngle0 clears immediately so normal mouse look works again.
        rig.Unreliable(w =>
        {
            w.WriteByte((int)Svc.Time); w.WriteFloat(1.10f);
        });
        rig.Step();
        Assert.False(session.State.FixAngle0);
        Assert.True(session.State.FixAngle1);

        session.State.ViewAngles = new QcVector(15f, -75f, 0f);
        rig.Now += 0.01;
        session.BeginFrame(rig.Now);
        session.Draw(0.01);
        Assert.InRange(session.State.ViewAngles.X, 14.9f, 15.1f);
        Assert.InRange(session.State.ViewAngles.Y, -75.1f, -74.9f);
    }

    [Fact]
    public void LegacyInputMath_GatedMouseAndPadLook_HonorConsumedFixAngleAndFocus()
    {
        QcVector start = new(10f, 20f, 0f);

        // Mouse consumed by CSQC -> angles unchanged.
        Assert.Equal(start, VortexArena.Legacy.Presentation.LegacyInputMath.ApplyMouseLook(
            start, consumed: true, fixAngle: false, dx: 50f, dy: 25f, sensitivity: 3f, sensitivityScale: 1f, viewZoom: 1f));

        // Server locked camera via svc_setangle (spectating) -> mouse and gamepad both ignored.
        Assert.Equal(start, VortexArena.Legacy.Presentation.LegacyInputMath.ApplyMouseLook(
            start, consumed: false, fixAngle: true, dx: 50f, dy: 25f, sensitivity: 3f, sensitivityScale: 1f, viewZoom: 1f));
        Assert.Equal(start, VortexArena.Legacy.Presentation.LegacyInputMath.ApplyPadLook(
            start, focus: true, wantsMouseMove: false, fixAngle: true, yawDelta: 15f, pitchDelta: 10f, sensitivityScale: 1f));

        // Cursor mode or lost focus -> gamepad look ignored.
        Assert.Equal(start, VortexArena.Legacy.Presentation.LegacyInputMath.ApplyPadLook(
            start, focus: false, wantsMouseMove: false, fixAngle: false, yawDelta: 15f, pitchDelta: 10f, sensitivityScale: 1f));
        Assert.Equal(start, VortexArena.Legacy.Presentation.LegacyInputMath.ApplyPadLook(
            start, focus: true, wantsMouseMove: true, fixAngle: false, yawDelta: 15f, pitchDelta: 10f, sensitivityScale: 1f));

        // First frame after FixAngle clears -> normal mouse and gamepad look apply immediately.
        QcVector afterMouse = VortexArena.Legacy.Presentation.LegacyInputMath.ApplyMouseLook(
            start, consumed: false, fixAngle: false, dx: 50f, dy: 25f, sensitivity: 3f, sensitivityScale: 1f, viewZoom: 1f);
        Assert.NotEqual(start, afterMouse);
        Assert.True(afterMouse.Y < start.Y && afterMouse.X > start.X);

        QcVector afterPad = VortexArena.Legacy.Presentation.LegacyInputMath.ApplyPadLook(
            start, focus: true, wantsMouseMove: false, fixAngle: false, yawDelta: 15f, pitchDelta: 10f, sensitivityScale: 1f);
        Assert.Equal(new QcVector(20f, 35f, 0f), afterPad);
    }
}
