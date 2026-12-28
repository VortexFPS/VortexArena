using System;
using System.Collections.Generic;
using System.IO;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;
using Xunit;
using static VortexArena.Tests.Relay.RelayTestKit;

namespace VortexArena.Tests.Relay;

/// <summary>
/// [T80 F2] The uplink end to end over an in-memory transport (no socket, no game client): handshake and auth, the
/// feed, acks and back-pressure, reconnect with backoff, the relay's ingest rules (busy, throttle, configured upstream,
/// handshake timeout, resume), the chat policy both ways, and recording at the relay.
/// </summary>
public partial class RelayUplinkTests
{
    /// <summary>A match server with an uplink, a relay ingest, and the loopback between them.</summary>
    private sealed class Rig
    {
        public readonly LoopbackUplink Net = new();
        public readonly FakeUplinkHost Host = new();
        public readonly RelayUplink Uplink;
        public readonly RelayIngest Ingest;
        public readonly List<string> Logs = new();
        public readonly List<(string Sender, string Text)> ChatToPlayers = new();
        public string RelayKey = Key;
        public int Tick;
        public double Now;

        public Rig(int seed = 1, float keyframeIntervalSeconds = 1f)
        {
            Uplink = new RelayUplink(Host, Net, Parity, TickRate, keyframeIntervalSeconds, jitterSeed: seed) { Log = Logs.Add };
            Uplink.SpectatorChat = (s, t) => ChatToPlayers.Add((s, t));
            Ingest = new RelayIngest(Net, () => RelayKey, Parity) { Log = Logs.Add };
            Net.Relay = Ingest;
        }

        /// <summary>One frame: the sim ticks (taps into the sink), the uplink pumps, the network delivers, the relay
        /// pumps (acks), the uplink reads the acks next frame.</summary>
        public void Frame(bool simulate = true)
        {
            Now += TickDt;
            Net.Now = Now;
            if (simulate)
            {
                Uplink.Sink.RecordTick(TimeAt(Tick), SceneAt(Tick, 100000));
                if (Tick % 9 == 0)
                    Uplink.Sink.RecordEventPacket(EventAt(Tick), reliable: true);
                Tick++;
            }
            Uplink.Pump(Now);
            Net.DeliverToRelay();
            Ingest.Pump(Now);
        }

        /// <summary>Run frames (no simulation) until the uplink streams: four round trips of the handshake.</summary>
        public void Connect()
        {
            for (int i = 0; i < 20 && Uplink.Phase != RelayUplinkPhase.Streaming; i++)
                Frame(simulate: false);
            Xunit.Assert.Equal(RelayUplinkPhase.Streaming, Uplink.Phase);
        }

        public void Frames(int n, bool simulate = true)
        {
            for (int i = 0; i < n; i++)
                Frame(simulate);
        }
    }

    [Fact]
    public void Handshake_Then_Config_Header_And_Frames_Reach_The_Relay()
    {
        var rig = new Rig();
        rig.Host.StreamConfig = RelayStreamConfig.FromCvars(delay: 5f, delayMin: 2f, chat: 1f);
        rig.Connect();
        rig.Frames(10);
        rig.Uplink.Pump(rig.Now); // read the last ack
        Assert.Equal(RelayUplinkPhase.Streaming, rig.Uplink.Phase);
        RelayStream s = Assert.IsType<RelayStream>(rig.Ingest.Stream);
        Assert.Equal("stormkeep", s.Header.MapName);
        Assert.Equal(DemoKind.Relay, s.Header.Kind);
        Assert.Equal(5f, s.Config.DelaySeconds);
        Assert.Equal(RelayChatPolicy.SpectatorsToPlayers, s.Config.Chat);
        Assert.True(s.Buffer.HasKeyframe);
        Assert.True(s.Buffer.Count > 5);
        Assert.Equal(0u, rig.Uplink.InFlightBytes); // everything acknowledged
    }

    [Fact]
    public void Shutdown_Flushes_The_Last_Simulation_Tick_Before_Bye()
    {
        var rig = new Rig();
        rig.Connect();
        rig.Frames(5);
        rig.Uplink.Sink.RecordTick(TimeAt(5), SceneAt(5, 100000));
        rig.Uplink.Close("next map", rig.Now);
        RelayStream stream = Assert.IsType<RelayStream>(rig.Ingest.Stream);
        Assert.True(stream.Ended);
        Assert.Equal(TimeAt(5), stream.Buffer.NewestServerTime);
    }

    [Fact]
    public void A_Config_Change_Is_Sent_Again_And_The_Floor_Holds()
    {
        var rig = new Rig();
        rig.Connect();
        rig.Frames(5);
        rig.Host.StreamConfig = RelayStreamConfig.FromCvars(delay: 0f, delayMin: 30f, chat: 0f);
        rig.Frames(2);
        Assert.Equal(30f, rig.Ingest.Stream!.Config.DelaySeconds); // sv_relay_delay 0 under a 30 s floor is 30 s
    }

    [Fact]
    public void Wrong_Key_Is_Refused_Throttled_And_Retried_Slowly()
    {
        var rig = new Rig();
        rig.RelayKey = "a completely different key";
        rig.Frames(10);
        Assert.Null(rig.Ingest.Stream);
        Assert.Equal(RelayUplinkPhase.Waiting, rig.Uplink.Phase);
        Assert.Contains("BadKey", rig.Uplink.LastStatus);
        int connects = rig.Net.Connects;
        rig.Frames((int)(60 * TickRate), simulate: false); // a minute: a hopeless refusal waits RefusedBackoff
        Assert.Equal(connects, rig.Net.Connects);
    }

    [Fact]
    public void An_Impostor_Relay_Never_Gets_The_Feed()
    {
        // The relay must prove the key too: a server never streams an omniscient feed to whoever answered.
        var rig = new Rig();
        var impostor = new ImpostorRelay(rig.Net);
        rig.Net.Relay = null;
        rig.Uplink.Pump(rig.Now += 0.1);
        impostor.Answer();
        rig.Uplink.Pump(rig.Now += 0.1);
        impostor.Answer();
        rig.Uplink.Pump(rig.Now += 0.1);
        Assert.NotEqual(RelayUplinkPhase.Streaming, rig.Uplink.Phase);
        Assert.False(rig.Uplink.Sink.Enabled);
    }

    /// <summary>Answers a Hello with a Challenge and an Auth with an Accept whose proof it cannot compute.</summary>
    private sealed class ImpostorRelay
    {
        private readonly LoopbackUplink _net;
        public ImpostorRelay(LoopbackUplink net) => _net = net;

        public void Answer()
        {
            foreach (var link in LinksOf(_net))
            {
                foreach (byte[] d in link.Outbox)
                {
                    var w = new BitWriter();
                    if (RelayCodec.PeekId(d) == RelayMessageId.Hello)
                        new RelayChallenge(RelayProtocol.Version, new byte[RelayProtocol.NonceSize]).Write(w);
                    else if (RelayCodec.PeekId(d) == RelayMessageId.Auth)
                        new RelayAccept(7, new byte[RelayProtocol.ProofSize]).Write(w);
                    if (w.Length > 0)
                        link.Inbox.Add(w.ToArray());
                }
                link.Outbox.Clear();
            }
        }
    }

    /// <summary>The first Frame message delivered to the relay at or after index <paramref name="from"/> of the delivery
    /// log, decoded.</summary>
    private static (DemoFrameType Type, uint Tick, float Time) FirstFrameAfter(LoopbackUplink net, int from)
    {
        for (int i = from; i < net.ToRelay.Count; i++)
        {
            byte[] d = net.ToRelay[i].Data;
            if (RelayCodec.PeekId(d) != RelayMessageId.Frame)
                continue;
            var r = new BitReader(d.AsSpan(1));
            Assert.True(RelayFeed.TryReadFrame(ref r, out DemoFrameType type, out uint tick, out float time, out _));
            return (type, tick, time);
        }
        throw new Xunit.Sdk.XunitException("no frame was delivered");
    }

    private static IEnumerable<LoopbackUplink.Link> LinksOf(LoopbackUplink net)
    {
        var f = typeof(LoopbackUplink).GetField("_links", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return ((Dictionary<int, LoopbackUplink.Link>)f.GetValue(net)!).Values;
    }

    [Fact]
    public void Reconnect_Backs_Off_And_The_Stream_Resumes_After_A_Blip()
    {
        // A keyframe interval far longer than the test, so the only keyframe after the blip is the one the relink forces.
        var rig = new Rig(keyframeIntervalSeconds: 600f);
        rig.Connect();
        rig.Frames(20);
        RelayStream first = rig.Ingest.Stream!;
        int countBefore = first.Buffer.Count;

        int deliveredBefore = rig.Net.ToRelay.Count;
        rig.Net.Sever();
        rig.Frames(1);
        Assert.Equal(RelayUplinkPhase.Waiting, rig.Uplink.Phase);
        Assert.False(first.Connected);
        rig.Frames((int)(3 * TickRate)); // backoff (1 s +-20%) passes, reconnects, resumes
        Assert.Equal(RelayUplinkPhase.Streaming, rig.Uplink.Phase);
        Assert.Same(first, rig.Ingest.Stream);  // same buffer, same recording
        Assert.True(first.Connected);
        Assert.True(first.Buffer.Count > countBefore);
        Assert.Equal(0, first.Buffer.Refused);
        // The buffer would accept a delta after the gap, so look at the wire: the new link's first frame is a keyframe.
        Assert.Equal(DemoFrameType.Keyframe, FirstFrameAfter(rig.Net, deliveredBefore).Type);
    }

    [Fact]
    public void Backoff_Grows_While_The_Relay_Is_Down()
    {
        var rig = new Rig();
        rig.Net.Unreachable = true;
        rig.Frames((int)(40 * TickRate), simulate: false);
        // 1, 2, 4, 8, 16 s (+-20%): about five attempts in 40 s, not one per frame
        Assert.InRange(rig.Net.Connects, 4, 7);
    }

    [Fact]
    public void A_Second_Server_Is_Refused_While_A_Stream_Flows()
    {
        var rig = new Rig();
        rig.Connect();
        rig.Frames(5);
        var other = new RelayUplink(new FakeUplinkHost { ServerName = "intruder" }, rig.Net, Parity, TickRate, 1f, jitterSeed: 2);
        for (int i = 0; i < 5; i++)
        {
            other.Pump(rig.Now);
            rig.Net.DeliverToRelay();
            other.Pump(rig.Now);
        }
        Assert.Contains("Busy", other.LastStatus);
        Assert.Equal("Duel Final", rig.Ingest.Stream!.Hello.ServerName);
    }

    [Fact]
    public void Only_The_Configured_Upstream_May_Push()
    {
        var rig = new Rig();
        rig.Ingest.AllowedUpstreams.Add("198.51.100.1");
        rig.Frames(10);
        Assert.Null(rig.Ingest.Stream);
        Assert.Contains("configured match server", rig.Uplink.LastStatus);
    }

    [Fact]
    public void A_Silent_Connection_Is_Dropped_After_The_Handshake_Timeout()
    {
        var net = new LoopbackUplink();
        var ingest = new RelayIngest(net, () => Key, Parity);
        net.Relay = ingest;
        IRelayLink link = net.Connect("relay")!;
        ingest.Pump(RelayIngest.HandshakeTimeout + 1);
        var inbox = new List<byte[]>();
        link.Poll(inbox);
        Assert.Equal(RelayLinkState.Closed, link.State);
    }

    [Fact]
    public void Back_Pressure_Drops_And_Resyncs_With_A_Keyframe()
    {
        var rig = new Rig();
        rig.Connect();
        rig.Frames(5);
        rig.Uplink.WindowBytes = 1; // the relay "stops acknowledging": nothing more may be in flight
        rig.Uplink.Sink.MaxStagedBytes = 2_000;
        rig.Net.Relay = null;       // and stops answering
        for (int i = 0; i < 200; i++)
            rig.Frame();
        Assert.True(rig.Uplink.Sink.Drops > 0, "the backlog was dropped rather than grown without bound");
        // the relay comes back: the first frame it gets after the gap is a keyframe
        rig.Net.Relay = rig.Ingest;
        rig.Uplink.WindowBytes = 4u * 1024 * 1024;
        rig.Ingest.Pump(rig.Now); // re-ack
        int refusedBefore = rig.Ingest.Stream!.Buffer.Refused;
        int deliveredBefore = rig.Net.ToRelay.Count;
        rig.Frames(10);
        Assert.Equal(refusedBefore, rig.Ingest.Stream!.Buffer.Refused);
        Assert.Equal(DemoFrameType.Keyframe, FirstFrameAfter(rig.Net, deliveredBefore).Type);
    }

    [Fact]
    public void Spectator_Chat_Reaches_Players_Only_When_Allowed_And_Rate_Limited()
    {
        var rig = new Rig();
        rig.Host.StreamConfig = RelayStreamConfig.FromCvars(0f, 0f, chat: 0f);
        rig.Connect();
        rig.Frames(5);
        var watched = rig.Ingest.Stream!;
        Assert.False(rig.Ingest.SendSpectatorChat(watched, "fan", "gg")); // policy off: the relay keeps it

        rig.Host.StreamConfig = RelayStreamConfig.FromCvars(0f, 0f, chat: 1f);
        rig.Frames(2);
        for (int i = 0; i < 20; i++)
            Assert.True(rig.Ingest.SendSpectatorChat(watched, "fan", $"line {i}"));
        rig.Frames(1, simulate: false);
        Assert.Equal(5, rig.ChatToPlayers.Count); // the burst; the rest wait for the 1/s refill
        Assert.Equal(15, rig.Uplink.ChatRefused);
        rig.Frames((int)(2 * TickRate), simulate: false);
        Assert.True(rig.Ingest.SendSpectatorChat(watched, "fan", "later"));
        rig.Frames(1, simulate: false);
        Assert.Equal(("fan", "later"), rig.ChatToPlayers[^1]);
    }

    [Fact]
    public void A_Server_With_Chat_Off_Drops_Spectator_Chat_Even_From_A_Misbehaving_Relay()
    {
        var rig = new Rig();
        rig.Host.StreamConfig = RelayStreamConfig.FromCvars(0f, 0f, chat: 0f);
        rig.Connect();
        rig.Frames(5);
        foreach (var link in LinksOf(rig.Net))
        {
            var w = new BitWriter();
            new RelayChat(RelayMessageId.SpectatorChat, "fan", "spam").Write(w);
            link.Inbox.Add(w.ToArray());
        }
        rig.Frames(1);
        Assert.Empty(rig.ChatToPlayers);
        Assert.Equal(1, rig.Uplink.ChatRefused);
    }

    [Fact]
    public void Spectator_Lines_Are_Marked_And_Cannot_Impersonate()
    {
        string line = RelaySpectatorChatFormat.Format("^1Admin^7\n", "^xF00you are banned\r\n^");
        Assert.StartsWith(RelaySpectatorChatFormat.Prefix, line);
        Assert.DoesNotContain("\n", line);
        Assert.DoesNotContain("^1", line);
        Assert.DoesNotContain("^xF00", line);
        Assert.Contains("Admin", line);
        Assert.EndsWith("you are banned^^", line); // a trailing caret cannot combine with anything after it
        Assert.Contains("spectator", RelaySpectatorChatFormat.Format("", "hi"));
    }

    [Fact]
    public void A_Link_That_Comes_Up_Mid_Match_Carries_The_Current_Scoreboard_Behind_Its_First_Keyframe()
    {
        // ServerNet hands a state block over only when it changes; a relay connecting later must not wait for a frag.
        var rig = new Rig();
        rig.Uplink.Sink.RecordState(DemoStateChannel.Scoreboard, new byte[] { 7, 7, 7 });
        rig.Connect();
        rig.Frames(2);
        IDemoFrameSource view = rig.Ingest.Stream!.Buffer.View;
        rig.Ingest.Stream.Buffer.Horizon = double.PositiveInfinity;
        long o = view.FirstFrameOffset;
        Assert.True(view.ReadFrameAt(ref o, out DemoFrame first));
        Assert.Equal(DemoFrameType.Keyframe, first.Type);
        Assert.True(view.ReadFrameAt(ref o, out DemoFrame second));
        Assert.Equal(DemoFrameType.State, second.Type);
        Assert.Equal(new byte[] { (byte)DemoStateChannel.Scoreboard, 7, 7, 7 }, second.Payload);
    }

    [Theory]
    [InlineData("\x01^3alice^7: gg wp\n", "^3alice", "gg wp")]
    [InlineData("\x01\x0d^5(^3bob^5) ^7nice shot\n", "^3bob^5", "nice shot")]
    [InlineData("server notice", "", "server notice")]
    public void Delivered_Chat_Lines_Split_Into_Sender_And_Text(string line, string sender, string text)
        => Assert.Equal((sender, text), RelaySpectatorChatFormat.Split(line));

    [Fact]
    public void Team_Chat_Never_Enters_The_Feed()
    {
        var rig = new Rig();
        rig.Connect();
        rig.Frames(3);
        IDemoSink sink = rig.Uplink.Sink;
        sink.RecordChat(DemoChatScope.Team, DemoEventIndex.EncodeChat("(team) rush red"));
        sink.RecordChat(DemoChatScope.Private, DemoEventIndex.EncodeChat("psst"));
        sink.RecordChat(DemoChatScope.Public, DemoEventIndex.EncodeChat("gl hf"));
        rig.Frames(2, simulate: false);
        rig.Ingest.Stream!.Buffer.Horizon = double.PositiveInfinity;
        var lines = new List<string>();
        IDemoFrameSource view = rig.Ingest.Stream.Buffer.View;
        long o = view.FirstFrameOffset;
        while (view.ReadFrameAt(ref o, out DemoFrame f))
            if (f.Type == DemoFrameType.Event && DemoEventIndex.ReadChatLine(DemoFormat.DecodeEventFrame(f.Payload).Packet) is { } l)
                lines.Add(l);
        Assert.Contains("gl hf", lines);
        Assert.DoesNotContain("(team) rush red", lines);
        Assert.DoesNotContain("psst", lines);
    }

    [Fact]
    public void The_Relay_Records_The_Undelayed_Stream_As_A_V3_Relay_Demo()
    {
        var rig = new Rig();
        var file = new MemoryStream();
        RelayRecorder? recorder = null;
        rig.Ingest.OpenRecorder = s => recorder = new RelayRecorder(new KeepOpen(file), s.Header);
        rig.Host.StreamConfig = RelayStreamConfig.FromCvars(delay: 30f, 0f, 0f); // the delay does not touch the file
        rig.Connect();
        rig.Frames(2);
        rig.Uplink.Sink.AddMarker(DemoMarkerKind.Kill, "alpha fragged bravo", -1);
        rig.Uplink.Sink.AddRosterEntry(new DemoRosterEntry(3, "charlie", 0, "nyx", 0));
        rig.Frames(300);
        recorder!.Stop();

        file.Position = 0;
        using var pb = new DemoPlayback(file);
        Assert.Equal(DemoKind.Relay, pb.Header.Kind);
        Assert.Equal(DemoFormat.FormatVersion, pb.Header.FormatVersion);
        Assert.Contains(pb.Header.Roster, e => e.Name == "charlie");
        Assert.Contains(pb.Markers, m => m.Label == "alpha fragged bravo");
        Assert.True(pb.DurationSeconds > 4f, "the whole undelayed stream is in the file");
        pb.Interpolate = false;
        Assert.True(pb.Seek(2.0));
        AssertSameSet(SceneAt(144, 100000), Sample(pb));
    }

    /// <summary>Keeps the MemoryStream readable after the writer disposes its stream.</summary>
    private sealed class KeepOpen : Stream
    {
        private readonly Stream _s;
        public KeepOpen(Stream s) => _s = s;
        public override bool CanRead => _s.CanRead;
        public override bool CanSeek => _s.CanSeek;
        public override bool CanWrite => _s.CanWrite;
        public override long Length => _s.Length;
        public override long Position { get => _s.Position; set => _s.Position = value; }
        public override void Flush() => _s.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _s.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _s.Seek(offset, origin);
        public override void SetLength(long value) => _s.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _s.Write(buffer, offset, count);
        protected override void Dispose(bool disposing) { }
    }

    [Fact]
    public void End_To_End_A_Fake_Viewer_On_The_Relay_Sees_What_The_Servers_Own_Recording_Shows()
    {
        // server sink (fan-out: its own recording + the uplink) -> relay ingest -> shared buffer -> viewers.
        var rig = new Rig();
        var serverFile = new MemoryStream();
        var serverRecorder = new DemoRecorder(serverFile, Header(), keyframeIntervalSeconds: 1f, leaveOpen: true);
        IDemoSink tap = DemoSinkFanOut.Combine(serverRecorder, rig.Uplink.Sink)!;
        rig.Host.StreamConfig = RelayStreamConfig.FromCvars(delay: 3f, 0f, 0f);

        RelayViewers? viewers = null;
        rig.Ingest.StreamStarted = s => viewers = new RelayViewers(s, () => rig.Now);

        // drive the link up first, then feed the match through the fan-out like ServerNet does
        rig.Connect();
        Assert.True(rig.Uplink.Sink.Enabled);
        int t0 = rig.Tick;
        var viewerEvents = new List<DemoEventPacket>();
        for (int i = 0; i < 72 * 10; i++)
        {
            int t = rig.Tick++;
            tap.RecordTick(TimeAt(t), SceneAt(t, 100000));
            if (t % 9 == 0)
                tap.RecordEventPacket(EventAt(t), reliable: true);
            rig.Frame(simulate: false);
            viewers!.Tick(TickDt);
            viewers.DrainEvents(viewerEvents);
        }
        serverRecorder.Stop();

        // the fake viewer is ~3 s behind the server
        DemoPlayback live = viewers!.Live!;
        double lag = (TimeAt(rig.Tick - 1) - TimeAt(t0)) - live.Time;
        Assert.InRange(lag, 2.9, 3.1);

        // and it sees exactly what the server's own recording shows at the same instant
        live.Interpolate = false;
        serverFile.Position = 0;
        using var reference = new DemoPlayback(serverFile) { Interpolate = false };
        reference.Seek(live.Time);
        AssertSameSet(Sample(reference), Sample(live), remapOffset: 0);

        // with every event up to that instant, in order, and nothing after it
        var lines = new List<int>();
        foreach (DemoEventPacket e in viewerEvents)
            if (DemoEventIndex.ReadChatLine(e.Data) is { } line)
                lines.Add(int.Parse(line.AsSpan(line.LastIndexOf(' ') + 1)));
        Assert.NotEmpty(lines);
        for (int i = 1; i < lines.Count; i++)
            Assert.Equal(lines[i - 1] + 9, lines[i]);
        Assert.True(TimeAt(lines[^1]) - TimeAt(t0) <= live.Time + 1e-3);
    }
}
