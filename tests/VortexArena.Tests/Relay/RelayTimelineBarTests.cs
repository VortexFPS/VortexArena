using System;
using System.Collections.Generic;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;
using VortexArena.Net.Replay;
using Xunit;
using static VortexArena.Tests.Relay.RelayTestKit;

namespace VortexArena.Tests.Relay;

/// <summary>
/// [T80] The relay viewer's control bar (planning/specs/demo-replay-and-spectator.md §18.5 "viewer UI"): the
/// relay-to-viewer timeline message (codec, bounds, hostile input), the handshake feature flag, the relay's send
/// schedule, the client-side <see cref="RelayTimelineProxy"/> against a real relay's viewers (scrub clamping, the live
/// edge, coalesced seeks), the bar's layout, and the refused-seek replies that now name the relay's buffer.
/// </summary>
public class RelayTimelineBarTests
{
    private const int Total = 72 * 120; // a two-minute scripted match

    // =====================================================================================
    //  A relay with one remote viewer, wired end to end without a transport
    // =====================================================================================

    /// <summary>
    /// A relay fed in real time (as in RelayViewersTests) plus the bar's two halves: the relay's publisher and the
    /// client's proxy. The proxy's commands run on the relay exactly as the relay host runs a viewer's client command
    /// (<see cref="ReplayTimelineCommands.Run"/> on that viewer's timeline, <c>demo_live</c> through GoLive), and
    /// <see cref="Deliver"/> hands the relay's packets to the proxy as the client's dispatcher would.
    /// </summary>
    private sealed class Rig
    {
        public const int Peer = 7;
        public readonly RelayFrameBuffer Buffer = new(Header());
        public readonly RelayLiveClock Clock = new();
        public readonly RelayViewers Viewers;
        public readonly RelayTimelinePublisher Publisher;
        public readonly RelayTimelineProxy Proxy;
        public readonly List<string> Sent = new();
        public readonly List<string> Replies = new();
        public readonly List<RelayTimelinePacket> Packets = new();
        public double Now = 100.0;
        /// <summary>One-way latency each way: a command reaches the relay, and a packet the client, this much later.
        /// Zero delivers at once (the commands run inside the proxy's call).</summary>
        public double Latency;
        private readonly Queue<(double At, string Line)> _toRelay = new();
        private readonly Queue<(double At, byte[] Data)> _toClient = new();
        private readonly DemoFrameEncoder _encoder;
        private readonly ReplayTriggerSchedule _triggers = new();
        private int _next;

        public Rig(double delay, double dvrSeconds = 600)
        {
            Clock.Delay = delay;
            Viewers = new RelayViewers(Buffer, Clock) { DvrSeconds = dvrSeconds, MaxDvrViewers = 4 };
            Publisher = new RelayTimelinePublisher(Viewers);
            _encoder = new DemoFrameEncoder(new RelayBufferTests.BufferOutput(Buffer), TickRate, 1f);
            Proxy = new RelayTimelineProxy(line =>
            {
                Sent.Add(line);
                if (Latency > 0)
                    _toRelay.Enqueue((Now + Latency, line));
                else
                    RunOnRelay(line);
            }, () => Now);
        }

        /// <summary>What the relay host does with a viewer's client command.</summary>
        private void RunOnRelay(string line)
        {
            string[] argv = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (argv[0] == "demo_live")
            {
                Replies.Add(Viewers.GoLive(Peer) ? "back to live" : "already live");
                return;
            }
            // As NetGame.RegisterReplayTimeCommands: the relay's reason goes to the seek line, anything left after.
            ReplayTimelineCommands.Run(argv, n => string.Join(' ', argv[n..]), Viewers.TimelineFor(Peer), _triggers, Replies.Add,
                () => Viewers.TakeRefusal(Peer) is { Length: > 0 } why ? why : null);
            if (Viewers.TakeRefusal(Peer) is { Length: > 0 } rest)
                Replies.Add(rest);
        }

        /// <summary>Feed and tick for <paramref name="seconds"/> of real time, one 72 Hz frame at a time, delivering
        /// the relay's timeline packets after each frame like the broadcast does.</summary>
        public void Run(double seconds)
        {
            int frames = (int)Math.Round(seconds * TickRate);
            for (int i = 0; i < frames; i++)
            {
                if (_next < Total)
                {
                    _encoder.RecordTick(TimeAt(_next), SceneAt(_next, Total));
                    _next++;
                }
                Viewers.Tick(TickDt);
                Now += TickDt;
                Proxy.Pump();
                Deliver();
            }
        }

        public void Deliver()
        {
            while (_toRelay.Count > 0 && _toRelay.Peek().At <= Now)
                RunOnRelay(_toRelay.Dequeue().Line);
            Packets.Clear();
            Publisher.Collect(Peer, Now, Packets);
            foreach (RelayTimelinePacket p in Packets)
            {
                if (Latency > 0)
                    _toClient.Enqueue((Now + Latency, p.Data));
                else
                    Proxy.ApplyPacket(p.Data);
            }
            while (_toClient.Count > 0 && _toClient.Peek().At <= Now)
                Proxy.ApplyPacket(_toClient.Dequeue().Data);
        }

        /// <summary>Add a marker at <paramref name="seconds"/> of stream time (the buffer shows it once the delay
        /// reaches it).</summary>
        public void Mark(uint id, double seconds, DemoMarkerSource source)
            => Buffer.AddMarker(new DemoMarker(id, (uint)Math.Round((10.0 + seconds) * TickRate), source,
                source == DemoMarkerSource.User ? DemoMarkerKind.UserBookmark : DemoMarkerKind.Kill, "m", -1));

        public IReplayTimeline Timeline => Viewers.TimelineFor(Peer);
    }

    // =====================================================================================
    //  The message codec
    // =====================================================================================

    private static RelayTimelineState SampleState(double play = 61.25, double live = 90.5, double start = 12.0) =>
        new(play, live, start, -2f, Paused: false, Detached: true, DelaySeconds: 30f, TickSeconds: 1f / 72f, MarkerDigest: 0xDEADBEEF);

    [Fact]
    public void State_Round_Trips_To_The_Millisecond()
    {
        byte[] bytes = RelayTimelineWire.EncodeState(513, SampleState());
        Assert.Equal(RelayTimelineWire.StateBytes, bytes.Length);
        Assert.Equal(RelayTimelineWire.Control, bytes[0]);
        Assert.True(RelayTimelineWire.TryDecodeState(bytes, out ushort seq, out RelayTimelineState s));
        Assert.Equal(513, seq);
        Assert.Equal(61.25, s.Playhead, 3);
        Assert.Equal(90.5, s.LiveEdge, 3);
        Assert.Equal(12.0, s.BufferStart, 3);
        Assert.Equal(-2f, s.Speed);
        Assert.False(s.Paused);
        Assert.True(s.Detached);
        Assert.Equal(30f, s.DelaySeconds);
        Assert.Equal(0xDEADBEEF, s.MarkerDigest);
        Assert.Equal(29.25, s.BehindLive, 3);
    }

    [Fact]
    public void Encoding_Clamps_What_The_Wire_Cannot_Carry()
    {
        var odd = new RelayTimelineState(double.NaN, 1e12, -5, float.NaN, true, false, 1e9f, 0f, 0);
        Assert.True(RelayTimelineWire.TryDecodeState(RelayTimelineWire.EncodeState(1, odd), out _, out RelayTimelineState s));
        Assert.Equal(0.0, s.Playhead);
        Assert.Equal(RelayTimelineWire.MaxTimelineSeconds, s.LiveEdge, 3);
        Assert.Equal(0.0, s.BufferStart);
        Assert.Equal(1f, s.Speed);
        Assert.Equal(RelayProtocol.MaxDelaySeconds, s.DelaySeconds);
        Assert.True(s.TickSeconds > 0f);
        Assert.True(s.Paused);
    }

    [Fact]
    public void Every_Truncation_Of_A_State_Is_Refused()
    {
        byte[] bytes = RelayTimelineWire.EncodeState(9, SampleState());
        for (int n = 0; n < bytes.Length; n++)
            Assert.False(RelayTimelineWire.TryDecodeState(bytes.AsSpan(0, n), out _, out _), $"accepted {n} bytes");
    }

    [Fact]
    public void Trailing_Bytes_Are_Ignored_So_A_Field_Can_Be_Appended_Later()
    {
        byte[] bytes = RelayTimelineWire.EncodeState(9, SampleState());
        byte[] longer = new byte[bytes.Length + 5];
        bytes.CopyTo(longer, 0);
        Assert.True(RelayTimelineWire.TryDecodeState(longer, out _, out RelayTimelineState s));
        Assert.Equal(61.25, s.Playhead, 3);
    }

    /// <summary>Patch one float of an encoded state (offsets after control, kind, u16 seq, flags, three u32 times).</summary>
    private static byte[] WithFloat(int index, float value)
    {
        byte[] bytes = RelayTimelineWire.EncodeState(9, SampleState());
        BitConverter.TryWriteBytes(bytes.AsSpan(1 + 1 + 2 + 1 + 12 + index * 4), value);
        return bytes;
    }

    [Theory]
    [InlineData(0, float.NaN)]            // speed
    [InlineData(0, 0f)]                   // speed 0 is not a rate (pause has its own flag)
    [InlineData(0, 1000f)]
    [InlineData(1, -1f)]                  // delay
    [InlineData(1, 1e9f)]
    [InlineData(2, 0f)]                   // tick
    [InlineData(2, float.PositiveInfinity)]
    public void Hostile_Floats_Are_Refused(int field, float value)
        => Assert.False(RelayTimelineWire.TryDecodeState(WithFloat(field, value), out _, out _));

    [Fact]
    public void A_Buffer_Start_Past_The_Live_Edge_Is_Refused_And_A_Stray_Playhead_Is_Clamped()
    {
        byte[] bytes = RelayTimelineWire.EncodeState(9, SampleState());
        BitConverter.TryWriteBytes(bytes.AsSpan(5 + 8), 100_000u); // buffer start 100 s > live 90.5 s
        Assert.False(RelayTimelineWire.TryDecodeState(bytes, out _, out _));

        bytes = RelayTimelineWire.EncodeState(9, SampleState());
        BitConverter.TryWriteBytes(bytes.AsSpan(5), 5_000u); // playhead 5 s, before the buffer start
        Assert.True(RelayTimelineWire.TryDecodeState(bytes, out _, out RelayTimelineState s));
        Assert.Equal(12.0, s.Playhead, 3);
    }

    [Fact]
    public void Other_Kinds_And_Other_Control_Bytes_Are_Not_This_Message()
    {
        byte[] bytes = RelayTimelineWire.EncodeState(9, SampleState());
        bytes[1] = 99;
        Assert.False(RelayTimelineWire.TryDecodeState(bytes, out _, out _));
        bytes[1] = RelayTimelineWire.KindState;
        bytes[0] = 40;
        Assert.False(RelayTimelineWire.TryDecodeState(bytes, out _, out _));
        Assert.Null(RelayTimelineWire.TryDecodeMarkers(bytes, out _));
        Assert.False(new RelayTimelineProxy(_ => { }, () => 0).ApplyPacket(new byte[] { RelayTimelineWire.Control, 77, 1, 2 }));
    }

    [Fact]
    public void Markers_Round_Trip_And_Keep_The_Newest_When_Over_The_Cap()
    {
        var marks = new List<RelayTimelineMark>
        {
            new(3.5, DemoMarkerSource.Auto, DemoMarkerKind.Kill),
            new(7.25, DemoMarkerSource.User, DemoMarkerKind.UserBookmark),
        };
        uint digest = RelayTimelineWire.MarkerDigest(marks);
        IReadOnlyList<RelayTimelineMark>? got = RelayTimelineWire.TryDecodeMarkers(RelayTimelineWire.EncodeMarkers(digest, marks), out uint d);
        Assert.NotNull(got);
        Assert.Equal(digest, d);
        Assert.Equal(marks, got);

        var many = new List<RelayTimelineMark>();
        for (int i = 0; i < RelayTimelineWire.MaxMarkers + 40; i++)
            many.Add(new RelayTimelineMark(i, DemoMarkerSource.Auto, DemoMarkerKind.Kill));
        got = RelayTimelineWire.TryDecodeMarkers(RelayTimelineWire.EncodeMarkers(1, many), out _);
        Assert.Equal(RelayTimelineWire.MaxMarkers, got!.Count);
        Assert.Equal(40.0, got[0].Seconds); // the oldest 40 were dropped
    }

    [Fact]
    public void Marker_Lists_That_Lie_About_Their_Size_Are_Refused_Before_Allocating()
    {
        var w = new BitWriter();
        w.WriteByte(RelayTimelineWire.Control);
        w.WriteByte(RelayTimelineWire.KindMarkers);
        w.WriteULong(0);
        w.WriteUShort(RelayTimelineWire.MaxMarkers + 1);
        Assert.Null(RelayTimelineWire.TryDecodeMarkers(w.ToArray(), out _));

        w.Reset();
        w.WriteByte(RelayTimelineWire.Control);
        w.WriteByte(RelayTimelineWire.KindMarkers);
        w.WriteULong(0);
        w.WriteUShort(3); // claims three, carries one
        w.WriteULong(1000);
        w.WriteByte(0);
        w.WriteByte((byte)DemoMarkerKind.Kill);
        Assert.Null(RelayTimelineWire.TryDecodeMarkers(w.ToArray(), out _));
    }

    [Fact]
    public void An_Unknown_Marker_Kind_Draws_As_Its_Source_s_Plain_Tick()
    {
        var w = new BitWriter();
        w.WriteByte(RelayTimelineWire.Control);
        w.WriteByte(RelayTimelineWire.KindMarkers);
        w.WriteULong(0);
        w.WriteUShort(2);
        w.WriteULong(1000); w.WriteByte(1); w.WriteByte(200);
        w.WriteULong(2000); w.WriteByte(9); w.WriteByte(200); // an unknown source reads as automatic
        IReadOnlyList<RelayTimelineMark> got = RelayTimelineWire.TryDecodeMarkers(w.ToArray(), out _)!;
        Assert.Equal(DemoMarkerKind.UserBookmark, got[0].Kind);
        Assert.Equal(DemoMarkerSource.Auto, got[1].Source);
        Assert.Equal(DemoMarkerKind.Kill, got[1].Kind);
    }

    [Fact]
    public void Sequence_Comparison_Survives_Wraparound()
    {
        Assert.True(RelayTimelineWire.IsNewer(2, 1));
        Assert.False(RelayTimelineWire.IsNewer(1, 2));
        Assert.False(RelayTimelineWire.IsNewer(5, 5));
        Assert.True(RelayTimelineWire.IsNewer(3, 65530));
        Assert.False(RelayTimelineWire.IsNewer(65530, 3));
    }

    // =====================================================================================
    //  The handshake feature flag
    // =====================================================================================

    [Fact]
    public void Client_Features_Are_An_Optional_Tail_And_Unknown_Bits_Are_Dropped()
    {
        var w = new BitWriter();
        w.WriteByte((byte)JoinIntent.Spectate);
        var r = new BitReader(w.WrittenSpan);
        Assert.Equal(JoinIntent.Spectate, HandshakeWire.ReadIntent(ref r));
        Assert.Equal(HandshakeWire.ClientFeatures.None, HandshakeWire.ReadClientFeatures(ref r)); // an older client

        w.Reset();
        HandshakeWire.WriteIntent(w, JoinIntent.Spectate);
        w.WriteByte(0xFF); // a newer client asking for things this build does not know
        r = new BitReader(w.WrittenSpan);
        HandshakeWire.ReadIntent(ref r);
        Assert.Equal(HandshakeWire.ClientFeatures.RelayTimeline | HandshakeWire.ClientFeatures.MapPackageInfo,
            HandshakeWire.ReadClientFeatures(ref r));
    }

    [Fact]
    public void The_Accept_Flag_Keeps_Bit_Zero_For_Older_Clients()
    {
        // An older client tests (flags & 1) only: the relay bit must not disturb the replay bit.
        Assert.Equal(1, (int)HandshakeWire.AcceptFlags.Replay);
        Assert.Equal(0, (int)HandshakeWire.AcceptFlags.RelayTimeline & 1);
    }

    // =====================================================================================
    //  The relay's send schedule
    // =====================================================================================

    [Fact]
    public void Nothing_Is_Sent_Before_The_Relay_Shows_The_Match()
    {
        var rig = new Rig(delay: 5);
        rig.Run(2.0);
        rig.Packets.Clear();
        rig.Publisher.Collect(Rig.Peer, rig.Now, rig.Packets);
        Assert.Empty(rig.Packets);
        Assert.False(rig.Proxy.WindowKnown);
        Assert.False(rig.Proxy.Seek(1.0)); // nothing to scrub yet, and nothing sent
        Assert.Empty(rig.Sent);
    }

    [Fact]
    public void The_Periodic_State_Is_Unreliable_At_The_Configured_Rate()
    {
        var rig = new Rig(delay: 0);
        rig.Run(3.0);
        var all = new List<RelayTimelinePacket>();
        for (int i = 0; i < 72 * 2; i++) // two seconds of broadcasts with nothing happening
        {
            rig.Now += TickDt;
            rig.Packets.Clear();
            rig.Publisher.Collect(Rig.Peer, rig.Now, rig.Packets);
            all.AddRange(rig.Packets);
        }
        int states = all.FindAll(p => RelayTimelineWire.PeekKind(p.Data) == RelayTimelineWire.KindState).Count;
        Assert.InRange(states, 7, 9); // 4 Hz
        Assert.All(all, p => Assert.False(p.Reliable && RelayTimelineWire.PeekKind(p.Data) == RelayTimelineWire.KindState));

        rig.Publisher.SetRate(10);
        Assert.Equal(0.1, rig.Publisher.StateIntervalSeconds, 6);
        rig.Publisher.SetRate(1000);
        Assert.Equal(1.0 / 20, rig.Publisher.StateIntervalSeconds, 6);
        rig.Publisher.SetRate(0);
        rig.Packets.Clear();
        rig.Publisher.Collect(Rig.Peer, rig.Now + 10, rig.Packets);
        Assert.Empty(rig.Packets); // off
    }

    [Fact]
    public void A_Change_Goes_Out_Reliably_At_Once_But_Never_Faster_Than_The_Change_Cap()
    {
        var rig = new Rig(delay: 0);
        rig.Run(5.0);
        rig.Packets.Clear();
        rig.Publisher.Collect(Rig.Peer, rig.Now, rig.Packets); // drain whatever was due
        rig.Now += 0.01;
        rig.Timeline.Paused = true;
        rig.Packets.Clear();
        rig.Publisher.Collect(Rig.Peer, rig.Now, rig.Packets);
        double lastSent = rig.Now;
        if (rig.Packets.Count == 0)
        {
            // inside the change cap of the previous message: it waits, then goes
            rig.Now += RelayTimelinePublisher.MinChangeIntervalSeconds;
            rig.Publisher.Collect(Rig.Peer, rig.Now, rig.Packets);
            lastSent = rig.Now;
        }
        RelayTimelinePacket p = Assert.Single(rig.Packets);
        Assert.True(p.Reliable);
        Assert.True(RelayTimelineWire.TryDecodeState(p.Data, out _, out RelayTimelineState s));
        Assert.True(s.Paused && s.Detached);

        // a second change right after: held for the cap, then sent
        rig.Timeline.Paused = false;
        rig.Packets.Clear();
        rig.Publisher.Collect(Rig.Peer, lastSent + 0.02, rig.Packets);
        Assert.Empty(rig.Packets);
        rig.Publisher.Collect(Rig.Peer, lastSent + RelayTimelinePublisher.MinChangeIntervalSeconds + 0.001, rig.Packets);
        Assert.True(Assert.Single(rig.Packets).Reliable);
    }

    [Fact]
    public void The_Marker_List_Is_Sent_Once_And_Again_Only_When_It_Changes()
    {
        var rig = new Rig(delay: 2);
        rig.Mark(1, 3.0, DemoMarkerSource.Auto);
        rig.Run(8.0);
        Assert.Single(rig.Proxy.Marks);
        int version = rig.Proxy.MarksVersion; // an empty list first (the mark was behind the delay), then the mark
        Assert.InRange(version, 1, 2);

        rig.Run(3.0); // a few marker refreshes with nothing new: no resend
        Assert.Equal(version, rig.Proxy.MarksVersion);

        rig.Mark(2, 9.5, DemoMarkerSource.User); // past the delay already at 11 s of stream: visible now
        rig.Run(1.5);
        Assert.Equal(2, rig.Proxy.Marks.Count);
        Assert.Equal(DemoMarkerSource.User, rig.Proxy.Marks[1].Source);
        Assert.Equal(9.5, rig.Proxy.Marks[1].Seconds, 1);
    }

    [Fact]
    public void A_Marker_The_Delay_Has_Not_Reached_Is_Not_Sent()
    {
        var rig = new Rig(delay: 10);
        rig.Run(12.0); // live shows stream second ~2
        rig.Mark(1, 8.0, DemoMarkerSource.User); // 6 s past the live edge
        rig.Run(1.5);
        Assert.Empty(rig.Proxy.Marks);
        rig.Run(7.0);
        Assert.Single(rig.Proxy.Marks);
    }

    // =====================================================================================
    //  The proxy against the relay: what the bar sees and does
    // =====================================================================================

    [Fact]
    public void A_Live_Viewer_Sees_The_Live_Edge_And_The_Buffer()
    {
        var rig = new Rig(delay: 3);
        rig.Run(20.0);
        RelayTimelineProxy p = rig.Proxy;
        Assert.True(p.WindowKnown);
        Assert.True(p.AtLiveEdge);
        Assert.Equal(rig.Viewers.Live!.Time, p.LiveEdge, 1);
        Assert.Equal(p.LiveEdge, p.Time, 6);
        Assert.Equal(0.0, p.BehindLive);
        Assert.Equal(0.0, p.EarliestTime, 1);
        Assert.Equal(3.0, p.DelaySeconds, 0);
        Assert.True(p.EndReached);
        Assert.Equal("LIVE (3 s delay)", ReplayBarLayout.TimeText(p));
    }

    [Fact]
    public void Scrubbing_Back_Detaches_Onto_The_Dvr_And_The_Bar_Shows_The_Distance_To_Live()
    {
        var rig = new Rig(delay: 1);
        rig.Run(30.0);
        double live = rig.Proxy.LiveEdge;
        Assert.True(rig.Proxy.Seek(live - 12.0));
        Assert.Equal("demo_seek " + (live - 12.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), rig.Sent[^1]);
        Assert.True(rig.Viewers.IsDetached(Rig.Peer));
        rig.Run(0.5);
        Assert.False(rig.Proxy.AtLiveEdge);
        Assert.Equal(12.0, rig.Proxy.BehindLive, 0);
        Assert.Equal(rig.Timeline.Time, rig.Proxy.Time, 1);
        Assert.Matches(@"^\d+:\d\d \(-0:1[12]\)$", ReplayBarLayout.TimeText(rig.Proxy));
    }

    [Fact]
    public void A_Scrub_Is_Clamped_To_The_Buffer()
    {
        var rig = new Rig(delay: 0, dvrSeconds: 5);
        rig.Run(40.0); // the buffer keeps only ~5 s (plus a keyframe group) behind live
        RelayTimelineProxy p = rig.Proxy;
        Assert.True(p.EarliestTime > 20.0, $"buffer start {p.EarliestTime}");
        (double lo, double hi) = ReplayBarLayout.ScrubRange(p);
        Assert.Equal(p.EarliestTime, lo, 6);
        Assert.Equal(p.LiveEdge, hi, 6);

        Assert.True(p.Seek(0.0)); // far before the buffer
        string sent = rig.Sent[^1];
        Assert.StartsWith("demo_seek ", sent);
        double asked = double.Parse(sent["demo_seek ".Length..], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(p.LastState.BufferStart, asked, 2); // asked for the buffer start, not 0
        Assert.Equal(asked, p.Time, 2);                  // and the bar holds there until the relay answers
        rig.Run(0.3);
        Assert.True(rig.Timeline.Time >= rig.Viewers.Live!.MinPlayhead - 1e-6);
    }

    [Fact]
    public void Scrubbing_To_The_End_Or_Pressing_Live_Goes_Live()
    {
        var rig = new Rig(delay: 0);
        rig.Run(20.0);
        rig.Proxy.Seek(rig.Proxy.LiveEdge - 8.0);
        rig.Run(0.5);
        Assert.False(rig.Proxy.AtLiveEdge);

        Assert.True(rig.Proxy.Seek(rig.Proxy.LiveEdge + 100.0));
        Assert.Equal("demo_live", rig.Sent[^1]);
        Assert.Equal("back to live", rig.Replies[^1]);
        rig.Run(0.3);
        Assert.True(rig.Proxy.AtLiveEdge);
        Assert.False(rig.Viewers.IsDetached(Rig.Peer));

        rig.Proxy.Seek(rig.Proxy.LiveEdge - 8.0);
        rig.Run(0.5);
        rig.Proxy.GoLive();
        rig.Run(0.3);
        Assert.True(rig.Proxy.AtLiveEdge);
        Assert.Equal(rig.Proxy.LiveEdge, rig.Proxy.Time, 6);
    }

    /// <summary>The review's case: 60 fps, 30 ms each way, rewound two minutes, grabber dragged to the right end. The
    /// slider's maximum is the previous frame's edge and its value is rounded to the step, so the target lands short
    /// of the edge Seek reads now; it must still go live, not detach onto a DVR a few frames behind.</summary>
    [Fact]
    public void Dragging_To_The_Right_End_Goes_Live_Under_Latency_And_A_Frame_Old_Slider()
    {
        var rig = new Rig(delay: 0, dvrSeconds: 600) { Latency = 0.03 };
        rig.Run(150.0);
        RelayTimelineProxy p = rig.Proxy;
        p.Seek(p.LiveEdge - 120.0);
        rig.Run(1.0);
        Assert.True(rig.Viewers.IsDetached(Rig.Peer));
        Assert.False(p.AtLiveEdge);

        (double lo, double hi) = ReplayBarLayout.ScrubRange(p); // set in last frame's _Process
        rig.Now += 1.0 / 60;                                     // the drag event arrives a frame later
        double value = hi - 0.005;                               // the slider's step rounding
        Assert.True(value >= lo);

        // The bar's own snap (its right end is "live now") and the proxy's (a quarter second) each go live alone.
        Assert.True(ReplayBarLayout.ScrubTarget(p, value, hi, 0.01) >= p.LiveEdge);
        rig.Sent.Clear();
        Assert.True(p.Seek(value));
        Assert.Equal(new[] { "demo_live" }, rig.Sent);
        Assert.True(p.AtLiveEdge); // the readout says LIVE at once

        rig.Run(0.5);
        Assert.False(rig.Viewers.IsDetached(Rig.Peer));
        Assert.Equal(0, rig.Viewers.DetachedCount); // no DVR slot taken
        Assert.True(p.AtLiveEdge);
        Assert.False(p.LastState.Detached);
        Assert.Equal(p.LiveEdge, p.Time, 6);
        Assert.Equal("LIVE", ReplayBarLayout.TimeText(p));
    }

    /// <summary>After a go-live scrub the bar shows the live edge moving on, never the instant the drag estimated, and
    /// the relay's first live state settles it even though that state's edge has moved on by the latency.</summary>
    [Fact]
    public void After_A_Go_Live_Scrub_The_Bar_Follows_The_Live_Edge_At_Once()
    {
        var rig = new Rig(delay: 0) { Latency = 0.04 };
        rig.Run(30.0);
        RelayTimelineProxy p = rig.Proxy;
        p.Seek(p.LiveEdge - 10.0);
        rig.Run(1.0);
        Assert.False(p.AtLiveEdge);

        p.Seek(p.LiveEdge);
        double shown = p.Time;
        rig.Now += 0.1; // no answer yet
        Assert.Equal(shown + 0.1, p.Time, 3);
        Assert.Equal(p.LiveEdge, p.Time, 6);

        // A state that says live, with an edge well past the drag's estimate, clears the go-live at once.
        RelayTimelineState s = p.LastState;
        Assert.True(p.ApplyState((ushort)(ushort.MaxValue / 4), s with { Detached = false, Playhead = s.LiveEdge + 0.5, LiveEdge = s.LiveEdge + 0.5 }));
        Assert.Equal(p.LiveEdge, p.Time, 6);
        rig.Now += 2 * RelayTimelineProxy.PendingSeekHoldSeconds;
        Assert.True(p.AtLiveEdge);
    }

    [Fact]
    public void The_Bar_s_Right_End_Asks_For_The_Live_Edge_Only_On_A_Live_Window()
    {
        var w = new FakeWindow(time: 600, earliest: 60, live: 660.02);
        Assert.Equal(660.02, ReplayBarLayout.ScrubTarget(w, 659.995, 660.0, 0.01), 6); // the right end: live now
        Assert.Equal(650.0, ReplayBarLayout.ScrubTarget(w, 650.0, 660.0, 0.01), 6);   // anywhere else as is
        var file = new FakeTimeline { Time = 5, Duration = 100 };
        Assert.Equal(99.995, ReplayBarLayout.ScrubTarget(file, 99.995, 100.0, 0.01), 6); // a file replay: unchanged
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Pausing_And_Slow_Motion_Scale_Presentation_Even_With_The_Bar_Off(int rate)
    {
        var rig = new Rig(delay: 2);
        rig.Publisher.SetRate(rate);
        rig.Run(10);
        rig.Timeline.Paused = true;
        rig.Run(1);
        Assert.Equal(0f, rig.Proxy.PresentationScale);
        Assert.Equal(rate != 0, rig.Proxy.WindowKnown);
        rig.Timeline.SetSpeed(0.5f);
        rig.Timeline.Paused = false;
        rig.Run(1);
        Assert.Equal(0.5f, rig.Proxy.PresentationScale);
        Assert.Equal(0.5f, rig.Proxy.LoopKeepaliveScale);
        rig.Timeline.SetSpeed(-1f);
        rig.Run(1);
        Assert.Equal(0f, rig.Proxy.PresentationScale);
        Assert.True(rig.Viewers.GoLive(Rig.Peer));
        rig.Run(1);
        Assert.Equal(1f, rig.Proxy.PresentationScale);
    }

    [Fact]
    public void Pausing_During_A_Shared_Hold_Remains_Paused_When_Live_Resumes()
    {
        var rig = new Rig(delay: 1);
        rig.Run(5);
        rig.Clock.Delay = 2;
        rig.Run(0.3);
        Assert.Equal(0f, rig.Proxy.PresentationScale);
        Assert.False(rig.Proxy.Paused);
        double held = rig.Timeline.Time;
        rig.Proxy.Paused = true;
        Assert.Equal("demo_pause", Assert.Single(rig.Sent));
        rig.Run(2);
        Assert.True(rig.Proxy.Paused);
        Assert.True(rig.Viewers.IsDetached(Rig.Peer));
        Assert.Equal(held, rig.Timeline.Time, 6);
        Assert.True(rig.Viewers.Live!.Time > held);
    }

    [Fact]
    public void A_Hold_At_The_Live_Edge_Does_Not_Extrapolate_Into_The_Delay()
    {
        double now = 0;
        var proxy = new RelayTimelineProxy(_ => { }, () => now);
        proxy.ApplyState(1, SampleState(play: 30, live: 30) with { Paused = true, Detached = false, Speed = 1f });
        now += 0.5;
        Assert.Equal(30.0, proxy.Time);
        Assert.Equal(30.0, proxy.LiveEdge);
        Assert.Equal(0f, proxy.PresentationScale);
    }

    [Fact]
    public void Hidden_Bar_Rejects_Truncated_Rate_Changes_And_Late_States()
    {
        var rig = new Rig(delay: 2);
        rig.Publisher.SetRate(0);
        rig.Run(10);
        rig.Timeline.Paused = true;
        rig.Deliver();
        RelayTimelinePacket pause = Assert.Single(rig.Packets);
        Assert.True(pause.Reliable);
        var viewer = new RelayTimelineProxy(_ => { }, () => 0.0);
        for (int len = 0; len < pause.Data.Length; len++)
            Assert.False(viewer.ApplyPacket(pause.Data.AsSpan(0, len)));
        Assert.Equal(1f, viewer.PresentationScale);
        Assert.True(viewer.ApplyPacket(pause.Data));
        Assert.False(viewer.ApplyPacket(RelayTimelineWire.EncodeState(0, SampleState() with { Speed = 1f })));
        Assert.Equal(0f, viewer.PresentationScale);
        Assert.False(viewer.WindowKnown);
    }

    [Fact]
    public void A_Relay_That_Stops_Sending_Hides_The_Bar_And_The_Next_State_Shows_It()
    {
        var rig = new Rig(delay: 0);
        rig.Run(20.0);
        Assert.True(rig.Proxy.WindowKnown);
        rig.Publisher.SetRate(0);
        rig.Run(RelayTimelineProxy.StaleAfterSeconds - 0.5);
        Assert.True(rig.Proxy.WindowKnown); // a lost state or two does not flicker it
        rig.Run(1.0);
        Assert.False(rig.Proxy.WindowKnown);
        rig.Publisher.SetRate(4);
        rig.Run(0.1);
        Assert.True(rig.Proxy.WindowKnown);

        // At the slowest rate the relay allows (1 Hz), the bar stays up.
        rig.Publisher.SetRate(0.01);
        Assert.Equal(1.0, rig.Publisher.StateIntervalSeconds, 6);
        for (int i = 0; i < 20; i++)
        {
            rig.Run(0.25);
            Assert.True(rig.Proxy.WindowKnown);
        }
    }

    [Fact]
    public void A_Refused_Demo_Seek_With_A_Relay_Reason_Prints_Only_That_Reason()
    {
        var rig = new Rig(delay: 0);
        rig.Viewers.MaxDvrViewers = 0;
        rig.Run(30.0);
        rig.Replies.Clear();
        rig.Proxy.Seek(rig.Proxy.LiveEdge - 5.0); // the scrub, or PgDn's demo_seek -5: the same line on the relay
        Assert.Equal("this relay's DVR is full (0 viewers); you stay live", rig.Replies[0]);
        Assert.DoesNotContain(rig.Replies, r => r.Contains("the relay holds"));
        Assert.Single(rig.Replies, r => r.Contains("DVR is full")); // not echoed a second time after the seek line

        // Through the capture guard (the host's real path) the reason is taken the same way.
        var replies = new List<string>();
        string[] argv = { "demo_seek", "-5" };
        VortexArena.Net.Capture.CapturePlayheadGuard.RunTimelineCommand(false, "demo_seek", argv, n => string.Join(' ', argv[n..]),
            rig.Timeline, null, hostConsole: false, new ReplayTriggerSchedule(), replies.Add,
            () => rig.Viewers.TakeRefusal(Rig.Peer) is { Length: > 0 } why ? why : null);
        Assert.Equal("this relay's DVR is full (0 viewers); you stay live", replies[0]);
        Assert.DoesNotContain(replies, r => r.Contains("the relay holds"));

        // No reason from the relay: the bounds line, as before.
        var w = new FakeWindow(time: 600, earliest: 60, live: 660);
        replies.Clear();
        ReplayTimelineCommands.Run(new[] { "demo_seek", "0:30" }, _ => "", w, new ReplayTriggerSchedule(), replies.Add, () => null);
        Assert.StartsWith("demo_seek: cannot move to 0:30.0; the relay holds", replies[0]);
    }

    [Fact]
    public void A_Drag_Is_Coalesced_Under_The_Relay_s_Command_Flood_Limit()
    {
        var rig = new Rig(delay: 0);
        rig.Run(30.0);
        rig.Sent.Clear();
        double edge = rig.Proxy.LiveEdge;
        for (int i = 0; i < 60; i++) // a quick drag: sixty mouse events within a tenth of a second
        {
            rig.Proxy.Seek(edge - 20.0 + i * 0.1);
            rig.Now += 0.1 / 60;
        }
        Assert.Single(rig.Sent); // the first went at once, the rest wait
        rig.Now += RelayTimelinePublisher.MinChangeIntervalSeconds; // still inside the seek gap
        rig.Proxy.Pump();
        Assert.Single(rig.Sent);
        rig.Now += RelayTimelineProxy.MinSeekIntervalSeconds;
        rig.Proxy.Pump();
        Assert.Equal(2, rig.Sent.Count);
        Assert.EndsWith((edge - 20.0 + 59 * 0.1).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), rig.Sent[^1]); // the newest target won
        rig.Now += 1.0;
        rig.Proxy.Pump();
        Assert.Equal(2, rig.Sent.Count); // nothing left to send
    }

    [Fact]
    public void Buttons_Send_The_Viewer_s_Own_Commands_And_Reflect_The_Relay_s_Answer()
    {
        var rig = new Rig(delay: 0);
        rig.Run(20.0);
        rig.Proxy.Paused = true;
        Assert.Equal("demo_pause", rig.Sent[^1]);
        rig.Run(0.2);
        Assert.True(rig.Proxy.Paused);
        double held = rig.Proxy.Time;
        rig.Now += 1.0; // paused: no extrapolation
        Assert.Equal(held, rig.Proxy.Time, 6);
        rig.Proxy.Paused = true; // already paused: nothing sent
        Assert.Equal("demo_pause", rig.Sent[^1]);
        Assert.Single(rig.Sent);

        rig.Proxy.SetSpeed(-1f);
        Assert.Equal("demo_speed -1", rig.Sent[^1]);
        rig.Run(0.5);
        Assert.Equal(-1f, rig.Proxy.Speed);

        rig.Proxy.Step(-3);
        Assert.Equal("demo_step -3", rig.Sent[^1]);
        rig.Proxy.SetSpeed(float.NaN);
        Assert.Equal("demo_step -3", rig.Sent[^1]);
    }

    [Fact]
    public void Between_Messages_The_Playhead_Is_Extrapolated_But_Never_Far()
    {
        var p = new RelayTimelineProxy(_ => { }, () => _now);
        _now = 50.0;
        Assert.True(p.ApplyState(1, new RelayTimelineState(10.0, 40.0, 0.0, 2f, false, true, 0f, 1f / 72f, 0)));
        _now = 50.5;
        Assert.Equal(11.0, p.Time, 6);   // 2× for half a second
        Assert.Equal(40.5, p.LiveEdge, 6);
        _now = 500.0;                     // the relay went quiet
        Assert.Equal(10.0 + 2 * RelayTimelineProxy.MaxExtrapolationSeconds, p.Time, 6);
        Assert.Equal(40.0 + RelayTimelineProxy.MaxExtrapolationSeconds, p.LiveEdge, 6);

        // a stale message (older sequence) changes nothing
        Assert.False(p.ApplyState(0, new RelayTimelineState(30.0, 40.0, 0.0, 1f, false, true, 0f, 1f / 72f, 0)));
        Assert.Equal(1, p.StaleDropped);
        Assert.True(p.ApplyState(2, new RelayTimelineState(30.0, 40.0, 0.0, 1f, true, true, 0f, 1f / 72f, 0)));
        Assert.Equal(30.0, p.Time, 6);
    }

    private double _now;

    [Fact]
    public void A_Local_Replay_s_Bar_Is_Unchanged()
    {
        var tl = new FakeTimeline { Time = 65, Duration = 200 };
        Assert.Equal((0.0, 200.0), ReplayBarLayout.ScrubRange(tl));
        Assert.Equal("1:05 / 3:20", ReplayBarLayout.TimeText(tl));
    }

    // =====================================================================================
    //  Refused seeks name the relay's buffer
    // =====================================================================================

    /// <summary>A relay viewer's timeline whose seeks the relay refuses for no reason of its own.</summary>
    private sealed class FakeTimeline : IReplayTimeline
    {
        public double Time { get; set; }
        public double Duration { get; set; }
        public float Speed => 1f;
        public bool Paused { get; set; }
        public bool EndReached => false;
        public double TickSeconds => 1.0 / 72;
        public int DiscontinuityGeneration => 0;
        public event Action<ReplayDiscontinuity>? Discontinuity { add { } remove { } }
        public bool SeekResult { get; set; } = true;
        public List<double> Seeks { get; } = new();
        public bool Seek(double seconds) { Seeks.Add(seconds); if (SeekResult) Time = seconds; return SeekResult; }
        public bool Step(int ticks) => false;
        public void SetSpeed(float speed) { }
    }

    private sealed class FakeWindow : IReplayTimeline, IReplayLiveWindow
    {
        private readonly FakeTimeline _t = new();
        public FakeWindow(double time, double earliest, double live, bool atLive = false, bool seekResult = false)
        {
            _t.Time = time;
            _t.Duration = live;
            _t.SeekResult = seekResult;
            EarliestTime = earliest;
            LiveEdge = live;
            AtLiveEdge = atLive;
        }
        public List<double> Seeks => _t.Seeks;
        public bool WindowKnown { get; set; } = true;
        public double EarliestTime { get; }
        public double LiveEdge { get; }
        public bool AtLiveEdge { get; }
        public double DelaySeconds => 30;
        public double Time => _t.Time;
        public double Duration => _t.Duration;
        public float Speed => 1f;
        public bool Paused { get => false; set { } }
        public bool EndReached => AtLiveEdge;
        public double TickSeconds => 1.0 / 72;
        public int DiscontinuityGeneration => 0;
        public event Action<ReplayDiscontinuity>? Discontinuity { add { } remove { } }
        public bool Seek(double seconds) => _t.Seek(seconds);
        public bool Step(int ticks) => false;
        public void SetSpeed(float speed) { }
    }

    [Fact]
    public void A_Refused_Demo_Seek_On_A_Relay_Names_The_Buffer_Not_A_Missing_Frame()
    {
        var w = new FakeWindow(time: 600, earliest: 60, live: 660);
        var replies = new List<string>();
        ReplayTimelineCommands.Run(new[] { "demo_seek", "0:30" }, _ => "", w, new ReplayTriggerSchedule(), replies.Add);
        Assert.Equal("demo_seek: cannot move to 0:30.0; the relay holds 1:00.0 to 11:00.0 (you are at 10:00.0, 1:00.0 behind live)", replies[0]);
        Assert.DoesNotContain(replies, r => r.Contains("seekable frame"));

        // a file replay keeps its own line
        replies.Clear();
        ReplayTimelineCommands.Run(new[] { "demo_seek", "5" }, _ => "", new FakeTimeline { Duration = 10, SeekResult = false },
            new ReplayTriggerSchedule(), replies.Add);
        Assert.Equal("demo_seek: this demo has no seekable frame", replies[0]);

        // before the relay shows anything
        var dark = new FakeWindow(0, 0, 0) { WindowKnown = false };
        Assert.Equal("demo_seek: the relay is not showing the match yet (the delay has not elapsed)",
            ReplayLiveWindowText.SeekRefused("demo_seek", dark, dark, 5));
    }

    /// <summary>The bookmark jump over a real relay buffer's markers (the browse list), measured from and seeking a
    /// stand-in for the viewer's DVR.</summary>
    private static (Rig Rig, DemoPlayback Markers) BookmarkRig()
    {
        var rig = new Rig(delay: 0);
        rig.Mark(1, 5.0, DemoMarkerSource.User);
        rig.Mark(2, 50.0, DemoMarkerSource.User);
        rig.Run(60.0);
        return (rig, rig.Viewers.Live!);
    }

    [Fact]
    public void A_Refused_Bookmark_Jump_With_No_Relay_Reason_Prints_The_Relay_s_Position_And_Bounds()
    {
        (_, DemoPlayback markers) = BookmarkRig();
        var w = new FakeWindow(time: 58, earliest: 2, live: 60, seekResult: false);
        string reply = DemoBookmarkJump.Jump(markers, w, -1, all: false, defaultPreSeconds: 3, seekRefusal: () => null);
        Assert.Equal("demo_bookmark: cannot move to 0:47.0; the relay holds 0:02.0 to 1:00.0 (you are at 0:58.0, 0:02.0 behind live)", reply);

        // the relay's own reason, when it has one, still wins
        reply = DemoBookmarkJump.Jump(markers, w, -1, all: false, defaultPreSeconds: 3, seekRefusal: () => "this relay's DVR is full (4 viewers); you stay live");
        Assert.Equal("this relay's DVR is full (4 viewers); you stay live", reply);
    }

    [Fact]
    public void A_Bookmark_The_Buffer_Forgot_Is_Skipped_And_A_Pre_Roll_Past_Its_Start_Lands_On_The_Start()
    {
        (_, DemoPlayback markers) = BookmarkRig();
        // The buffer now starts at 0:20: the mark at 0:05 is gone, the one at 0:50 is still there.
        var w = new FakeWindow(time: 40, earliest: 20, live: 60, seekResult: true);
        Assert.Equal("no earlier bookmark in the relay's buffer (0:20.0 to 1:00.0)",
            DemoBookmarkJump.Jump(markers, w, -1, all: false, defaultPreSeconds: 3, seekRefusal: null));
        Assert.Empty(w.Seeks);

        // A long pre-roll reaching before the buffer start lands on the start, not before it.
        var near = new FakeWindow(time: 10, earliest: 45, live: 60, seekResult: true);
        DemoBookmarkJump.Jump(markers, near, +1, all: false, defaultPreSeconds: 30, seekRefusal: null);
        Assert.Equal(45.0, Assert.Single(near.Seeks), 1);
    }

    [Fact]
    public void A_Relay_Viewer_s_Seek_Before_The_Relay_Shows_Anything_Has_A_Reason()
    {
        var rig = new Rig(delay: 30);
        rig.Run(2.0);
        Assert.False(rig.Timeline.Seek(1.0));
        Assert.Equal("the relay is not showing the match yet (the delay has not elapsed)", rig.Viewers.TakeRefusal(Rig.Peer));
        Assert.False(((IReplayLiveWindow)rig.Timeline).WindowKnown);
    }

    [Fact]
    public void The_Relay_Side_Timeline_Reports_Its_Window()
    {
        var rig = new Rig(delay: 2);
        rig.Run(15.0);
        var w = (IReplayLiveWindow)rig.Timeline;
        Assert.True(w.WindowKnown);
        Assert.True(w.AtLiveEdge);
        Assert.Equal(rig.Viewers.Live!.Time, w.LiveEdge, 6);
        Assert.Equal(rig.Viewers.Live.MinPlayhead, w.EarliestTime, 6);
        Assert.Equal(2.0, w.DelaySeconds, 1);
        rig.Timeline.Paused = true;
        Assert.False(w.AtLiveEdge);
    }
}
