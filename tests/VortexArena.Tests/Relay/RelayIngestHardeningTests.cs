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
/// [T80 F2] Review round: the uplink port cannot be squatted, one connection's frames never land in another's stream,
/// a dead stream is finalized, the sink never stamps a tap with a pre-gap time, and the relay's recordings never
/// overwrite each other.
/// </summary>
public partial class RelayUplinkTests
{
    // ---- slot squatting ----

    [Fact]
    public void A_Stranger_Is_Refused_On_Connect_When_An_Upstream_Is_Configured()
    {
        var net = new LoopbackUplink();
        var ingest = new RelayIngest(net, () => Key, Parity);
        ingest.AllowedUpstreams.Add("198.51.100.1");
        net.Relay = ingest;
        LoopbackUplink.Link squatter = net.ConnectSilent("203.0.113.66");
        // Refused at once, with a reason, before it ever sends a byte: it does not wait out the handshake timeout.
        Assert.Contains(net.ToServer, d => RelayCodec.PeekId(d) == RelayMessageId.Reject);
        var inbox = new List<byte[]>();
        squatter.Poll(inbox);
        Assert.Equal(RelayLinkState.Closed, squatter.State);
        Assert.Equal(0, ingest.ConnectionCount);
    }

    [Fact]
    public void One_Network_Cannot_Hold_More_Than_Its_Share_Of_Pending_Handshakes()
    {
        var net = new LoopbackUplink();
        var ingest = new RelayIngest(net, () => Key, Parity);
        net.Relay = ingest;
        var links = new List<LoopbackUplink.Link>();
        for (int i = 0; i < 6; i++)
            links.Add(net.ConnectSilent("203.0.113.66"));
        Assert.Equal(RelayIngest.MaxPendingPerNetwork, ingest.ConnectionCount);
        Assert.Equal(6 - RelayIngest.MaxPendingPerNetwork, net.Aborts);
        // another network is unaffected
        net.ConnectSilent("198.51.100.7");
        Assert.Equal(RelayIngest.MaxPendingPerNetwork + 1, ingest.ConnectionCount);
    }

    [Fact]
    public void Silent_Connections_Count_Against_Their_Network_And_Are_Aborted()
    {
        var net = new LoopbackUplink();
        var ingest = new RelayIngest(net, () => Key, Parity);
        net.Relay = ingest;
        double now = 0;
        for (int round = 0; round <= JoinFailureThrottle.FreeFailures; round++)
        {
            net.Now = now;
            net.ConnectSilent("203.0.113.66");
            now += RelayIngest.HandshakeTimeout + 0.5;
            ingest.Pump(now);
            Assert.Equal(0, ingest.ConnectionCount); // aborted, slot free at once
        }
        // the network has used its free silences: its next connection is refused on the spot
        net.Now = now;
        int toServer = net.ToServer.Count;
        net.ConnectSilent("203.0.113.66");
        Assert.Contains(net.ToServer.GetRange(toServer, net.ToServer.Count - toServer),
            d => RelayCodec.PeekId(d) == RelayMessageId.Reject);
    }

    [Fact]
    public void A_Refused_Peer_That_Never_Finishes_Closing_Is_Aborted_After_The_Grace()
    {
        var net = new LoopbackUplink { IgnoreGracefulClose = true };
        var ingest = new RelayIngest(net, () => Key, Parity);
        ingest.AllowedUpstreams.Add("198.51.100.1");
        net.Relay = ingest;
        LoopbackUplink.Link link = net.ConnectSilent("203.0.113.66");
        link.Poll(new List<byte[]>());
        Assert.Equal(1, ingest.ConnectionCount); // closing politely
        ingest.Pump(RelayIngest.CloseGrace + 0.1);
        Assert.Equal(0, ingest.ConnectionCount);
        Assert.Equal(1, net.Aborts);
    }

    [Fact]
    public void The_Configured_Upstream_Still_Gets_In_While_Strangers_Hammer_The_Port()
    {
        var rig = new Rig();
        rig.Net.ClientAddress = "198.51.100.1";
        rig.Ingest.AllowedUpstreams.Add("198.51.100.1");
        for (int i = 0; i < 40; i++)
            rig.Net.ConnectSilent($"203.0.113.{i}"); // refused on connect; these never acknowledge the close either
        rig.Net.IgnoreGracefulClose = true;
        rig.Now += RelayIngest.CloseGrace + 0.1;
        rig.Ingest.Pump(rig.Now);
        Assert.Equal(0, rig.Ingest.ConnectionCount); // every slot back within the grace, not the handshake timeout
        rig.Net.IgnoreGracefulClose = false;
        rig.Connect();
        rig.Frames(5);
        Assert.True(rig.Ingest.Stream!.Connected);
    }

    // ---- one stream per connection ----

    [Fact]
    public void Two_Servers_Racing_In_The_Resume_Window_Never_Mix_Their_Frames()
    {
        var rig = new Rig();
        rig.Connect();
        rig.Frames(20);
        RelayStream first = rig.Ingest.Stream!;
        rig.Net.Sever();
        rig.Frames(1);
        Assert.False(first.Connected);

        // Two servers handshake at once while the stream waits: both pass the first-packet Busy check.
        var a = new RelayUplink(new FakeUplinkHost(), rig.Net, Parity, TickRate, 1f, jitterSeed: 3);
        var b = new RelayUplink(new FakeUplinkHost { ServerName = "Duel Final" }, rig.Net, Parity, TickRate, 1f, jitterSeed: 4);
        int ta = 5000, tb = 9000;
        for (int i = 0; i < 40; i++)
        {
            rig.Now += TickDt;
            rig.Net.Now = rig.Now;
            if (a.Sink.Enabled)
                a.Sink.RecordTick(TimeAt(ta), SceneAt(ta++, 100000));
            if (b.Sink.Enabled)
                b.Sink.RecordTick(TimeAt(tb), SceneAt(tb++, 100000));
            a.Pump(rig.Now);
            b.Pump(rig.Now);
            rig.Net.DeliverToRelay();
            rig.Ingest.Pump(rig.Now);
        }
        // exactly one of them streams; the other was told the relay is busy
        Assert.True(a.Phase == RelayUplinkPhase.Streaming ^ b.Phase == RelayUplinkPhase.Streaming,
            $"a={a.Phase} b={b.Phase}");
        RelayUplink winner = a.Phase == RelayUplinkPhase.Streaming ? a : b;
        RelayUplink loser = ReferenceEquals(winner, a) ? b : a;
        Assert.Same(first, rig.Ingest.Stream);
        Assert.Equal(0, first.Buffer.Refused); // no interleaved, out-of-order frames

        // the loser closing does not mark the winner's stream disconnected
        loser.Close("bye", rig.Now);
        rig.Net.DeliverToRelay();
        rig.Ingest.Pump(rig.Now);
        Assert.True(first.Connected);
    }

    // ---- the end of a stream ----

    [Fact]
    public void Goodbye_Plays_The_Delayed_Finish_Before_The_Next_Maps_In_Order()
    {
        var rig = new Rig();
        rig.Host.StreamConfig = RelayStreamConfig.FromCvars(2, 2, 1);
        var ended = new List<RelayStream>();
        int lost = 0;
        rig.Ingest.StreamEnded = ended.Add;
        rig.Ingest.LinkLost = (_, _) => lost++;
        rig.Connect();
        RelayStream first = rig.Ingest.Stream!;
        using var viewers = new RelayViewers(first, () => rig.Now);
        for (int i = 0; i <= 4 * TickRate; i++)
        {
            rig.Frame();
            viewers.Tick(TickDt);
        }
        Assert.Equal(2, viewers.Live!.Time, 3);
        viewers.Live.ClearPendingEvents();
        double end = rig.Now;
        rig.Uplink.Close("map change", rig.Now);
        Assert.Same(first, Assert.Single(ended));
        Assert.Equal(0, lost);
        Assert.False(first.Connected);
        Assert.False(viewers.Drained);

        rig.Host.Map = "afterslime";
        rig.Tick = 0;
        rig.Connect();
        rig.Frames(73); // the second match ends while still shorter than its delay
        RelayStream second = rig.Ingest.Stream!;
        Assert.False(rig.Ingest.SendSpectatorChat(first, "fan", "gg"));
        rig.Uplink.Close("map change", rig.Now);
        rig.Host.Map = "runningman";
        rig.Host.StreamConfig = RelayStreamConfig.FromCvars(0, 0, 1);
        rig.Connect();
        rig.Frames(2);
        RelayStream third = rig.Ingest.Stream!;

        rig.Now = end + 1.5;
        viewers.Tick(1.5);
        Assert.Null(viewers.NextStream);
        Assert.InRange(viewers.Live.Time, 3.49, 3.5);
        Assert.DoesNotContain(viewers.Live.PendingEvents, e => DemoEventIndex.ReadChatLine(e.Data) == "tick 288");
        Assert.Equal(double.NegativeInfinity, second.Buffer.Horizon);
        Assert.Equal(double.NegativeInfinity, third.Buffer.Horizon);
        rig.Now += 0.6;
        viewers.Tick(0.6);
        Assert.Same(second, viewers.NextStream);
        AssertSameSet(SceneAt(288, 100000), Sample(viewers));
        Assert.Contains(viewers.Live.PendingEvents, e => DemoEventIndex.ReadChatLine(e.Data) == "tick 288");
        Assert.True(viewers.TryGetTimelineState(1, 0, out var final) && final.Paused);
        Assert.True(viewers.TimelineFor(1).Seek(1)); // still rewindable until the old host is torn down

        rig.Now += 3;
        using var queued = new RelayViewers(second, () => rig.Now);
        queued.Tick(0);
        AssertSameSet(SceneAt(0, 100000), Sample(queued)); // already due, but the opening was not skipped
        Assert.Null(queued.NextStream);
        queued.Tick(1.1);
        AssertSameSet(SceneAt(72, 100000), Sample(queued));
        Assert.Same(third, queued.NextStream);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void A_Held_Feed_Expires_Loops_Only_When_Final_And_Not_On_The_Dvr(int rate)
    {
        var rig = new Rig();
        rig.Connect();
        rig.Frames(40);
        using var viewers = new RelayViewers(rig.Ingest.Stream!, () => rig.Now);
        var publisher = new RelayTimelinePublisher(viewers);
        publisher.SetRate(rate);
        var proxy = new RelayTimelineProxy(_ => { }, () => rig.Now);
        var packets = new List<RelayTimelinePacket>();
        void Publish()
        {
            rig.Now += 0.15;
            viewers.Tick(0.15);
            packets.Clear();
            publisher.Collect(1, rig.Now, packets);
            foreach (var packet in packets)
            {
                Assert.True(packet.Reliable);
                Assert.True(proxy.ApplyPacket(packet.Data));
            }
            Assert.Equal(rate != 0, proxy.WindowKnown);
            Assert.Equal(0f, proxy.PresentationScale);
        }

        viewers.Tick(1); // catch up to the head of the queued feed
        Publish(); // no new frames yet
        Assert.Equal(0f, proxy.LoopKeepaliveScale);
        rig.Uplink.Close("done", rig.Now);
        Publish(); // still held, but no future keepalive
        Assert.Equal(1f, proxy.LoopKeepaliveScale);
        viewers.TimelineFor(1).Paused = true;
        Assert.True(viewers.TimelineFor(1).Seek(0));
        Publish();
        Assert.Equal(0f, proxy.LoopKeepaliveScale);
        Assert.True(viewers.GoLive(1));
        Publish();
        Assert.Equal(1f, proxy.LoopKeepaliveScale);
    }

    [Fact]
    public void An_Outage_Freezes_The_Gate_Until_Finalization_Even_For_A_Match_Shorter_Than_The_Delay()
    {
        var rig = new Rig();
        rig.Host.StreamConfig = RelayStreamConfig.FromCvars(3, 0, 0);
        rig.Connect();
        rig.Frames(73);
        RelayStream stream = rig.Ingest.Stream!;
        using var viewers = new RelayViewers(stream, () => rig.Now);
        rig.Net.Sever();
        viewers.Tick(RelayIngest.ResumeWindow - 1);
        Assert.Null(viewers.Live);
        Assert.False(viewers.Drained);
        rig.Now += RelayIngest.ResumeWindow + 1;
        rig.Ingest.Pump(rig.Now);
        double end = rig.Now;
        rig.Now += 1.9;
        viewers.Tick(2.5); // part of this frame was before the stream was finalized
        Assert.Null(viewers.Live);
        rig.Now = end + 2;
        viewers.Tick(0.1);
        AssertSameSet(SceneAt(0, 100000), Sample(viewers));
        rig.Now = end + 3;
        viewers.Tick(1);
        AssertSameSet(SceneAt(72, 100000), Sample(viewers));
        Assert.True(viewers.Drained);
    }

    [Fact]
    public void A_Clock_Reset_On_Reconnect_Finalizes_The_Old_Map_Without_Applying_The_New_Delay_To_It()
    {
        var rig = new Rig();
        rig.Host.StreamConfig = RelayStreamConfig.FromCvars(5, 0, 0);
        rig.Connect();
        rig.Frames(73);
        RelayStream old = rig.Ingest.Stream!;
        using var viewers = new RelayViewers(old, () => rig.Now);
        rig.Net.Sever();
        rig.Frame(simulate: false);
        rig.Now += 2;
        rig.Tick = 0;
        rig.Host.StreamConfig = RelayStreamConfig.FromCvars(0, 0, 0);
        rig.Connect();
        viewers.Tick(0.1); // the header matches, but the first timestamp has not arrived yet
        Assert.Null(viewers.Live);
        rig.Frame();
        Assert.True(old.Ended);
        Assert.Equal(5f, old.Config.DelaySeconds);
        Assert.Equal(0f, rig.Ingest.Stream!.Config.DelaySeconds);
        rig.Now += 3.9;
        viewers.Tick(3.9);
        Assert.Null(viewers.Live);
        Assert.Null(viewers.NextStream);
        rig.Now += 0.11;
        viewers.Tick(0.11);
        rig.Now += 1.1;
        viewers.Tick(1.1);
        Assert.Same(rig.Ingest.Stream, viewers.NextStream);
    }

    [Fact]
    public void A_Stream_Whose_Server_Never_Returns_Is_Finalized_After_The_Resume_Window()
    {
        var rig = new Rig();
        var file = new MemoryStream();
        RelayRecorder? recorder = null;
        rig.Ingest.OpenRecorder = s => recorder = new RelayRecorder(new KeepOpen(file), s.Header);
        RelayStream? ended = null;
        rig.Ingest.StreamEnded = s => ended = s;
        rig.Connect();
        rig.Frames(150);
        RelayStream first = rig.Ingest.Stream!;
        rig.Net.Sever();
        rig.Host.UplinkAddress = ""; // the server is gone for good
        rig.Frames(1, simulate: false);

        rig.Ingest.Pump(rig.Now + RelayIngest.ResumeWindow - 1);
        Assert.Null(ended);
        rig.Ingest.Pump(rig.Now + RelayIngest.ResumeWindow + 1);
        Assert.Same(first, ended);
        Assert.True(first.Ended);

        // the file is complete (index + trailer): it plays, with its duration, without a scan
        file.Position = 0;
        using var pb = new DemoPlayback(file);
        Assert.True(pb.DurationSeconds > 1.5f);
        Assert.False(recorder!.Recording);
    }

    [Fact]
    public void A_Server_That_Comes_Back_After_The_Stream_Ended_Starts_A_New_One()
    {
        var rig = new Rig();
        rig.Connect();
        rig.Frames(20);
        RelayStream first = rig.Ingest.Stream!;
        rig.Net.Sever();
        rig.Frames(1);
        rig.Ingest.Pump(rig.Now + RelayIngest.ResumeWindow + 1);
        Assert.True(first.Ended);
        rig.Now += RelayIngest.ResumeWindow + 1;
        rig.Frames((int)(3 * TickRate));
        Assert.Equal(RelayUplinkPhase.Streaming, rig.Uplink.Phase);
        Assert.NotSame(first, rig.Ingest.Stream);
    }

    // ---- the sink across a gap ----

    [Fact]
    public void Taps_Between_A_Relink_And_The_Next_Tick_Are_Never_Stamped_With_The_Old_Time()
    {
        var sink = new RelayUplinkSink(TickRate, 1f) { Enabled = true };
        for (int t = 0; t < 10; t++)
            sink.RecordTick(TimeAt(t), SceneAt(t, 1000));
        sink.Enabled = false;              // link down
        sink.Enabled = true;               // link back up (BeginStreaming), before the next broadcast
        sink.RecordEventPacket(EventAt(10), reliable: true);
        sink.RecordState(DemoStateChannel.Scoreboard, new byte[] { 1, 2 });
        Assert.Null(sink.AddMarker(DemoMarkerKind.Kill, "early", -1));
        var staged = new List<byte[]>();
        sink.Drain(staged);
        Assert.Empty(staged);

        sink.RecordTick(TimeAt(500), SceneAt(500, 1000));
        sink.RecordEventPacket(EventAt(500), reliable: true);
        sink.Drain(staged);
        List<(DemoFrameType Type, float Time)> frames = Frames(staged);
        Assert.Equal(DemoFrameType.Keyframe, frames[0].Type);
        Assert.All(frames, f => Assert.Equal(TimeAt(500), f.Time)); // the state rides the keyframe, the event too
        Assert.Contains(frames, f => f.Type == DemoFrameType.State);
        Assert.Contains(frames, f => f.Type == DemoFrameType.Event);
    }

    [Fact]
    public void An_Overflow_While_Staging_The_Keyframe_Itself_Still_Forces_The_Next_One()
    {
        var sink = new RelayUplinkSink(TickRate, 60f) { Enabled = true, MaxStagedBytes = 40 };
        sink.RecordTick(TimeAt(0), SceneAt(0, 1000)); // the keyframe alone is past the cap: dropped
        var staged = new List<byte[]>();
        sink.Drain(staged);
        Assert.Empty(Frames(staged));
        sink.MaxStagedBytes = 1 << 20;
        sink.RecordTick(TimeAt(1), SceneAt(1, 1000));
        sink.Drain(staged);
        Assert.Equal(DemoFrameType.Keyframe, Frames(staged)[0].Type);
    }

    private static List<(DemoFrameType Type, float Time)> Frames(List<byte[]> staged)
    {
        var list = new List<(DemoFrameType, float)>();
        foreach (byte[] d in staged)
        {
            if (RelayCodec.PeekId(d) != RelayMessageId.Frame)
                continue;
            var r = new BitReader(d.AsSpan(1));
            Assert.True(RelayFeed.TryReadFrame(ref r, out DemoFrameType type, out _, out float time, out _));
            list.Add((type, time));
        }
        return list;
    }

    // ---- recordings never overwrite each other ----

    [Fact]
    public void Two_Recordings_With_The_Same_Name_Both_Survive()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"vx-relay-{Guid.NewGuid():N}");
        try
        {
            string path = Path.Combine(dir, "relay_20261217-120000_stormkeep.xgd");
            RelayRecorder one = RelayRecorder.CreateFile(path, Header());
            one.Stop();
            long firstLength = new FileInfo(path).Length;
            RelayRecorder two = RelayRecorder.CreateFile(path, Header());
            two.Stop();
            Assert.Equal(Path.Combine(dir, "relay_20261217-120000_stormkeep_2.xgd"), two.Path);
            Assert.Equal(firstLength, new FileInfo(path).Length);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
