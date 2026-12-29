using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;
using VortexArena.Net.Replay;
using Xunit;
using Xunit.Abstractions;
using static VortexArena.Tests.Relay.RelayTestKit;

namespace VortexArena.Tests.Relay;

/// <summary>
/// [match events, 2026-12-21] The replay bar's match events end to end below the UI: the recorded frame and the trailer
/// index, a file replay's list, the relay's buffer and its incremental timeline message, the viewer's list, the filter
/// rules the owner set, the icon layout, and the words. The cost probes at the end are the perf half of the round.
/// </summary>
public class ReplayMatchEventTests
{
    private readonly ITestOutputHelper _out;

    public ReplayMatchEventTests(ITestOutputHelper output) => _out = output;

    private const int Red = Teams.Red, Blue = Teams.Blue;

    private static DemoMatchEvent Frag(ushort killer, ushort victim, string weapon = "vortex")
        => new(0, MatchEventKind.Frag, killer, victim, Red, Blue, ObjectiveType.None, 0, weapon);

    private static DemoMatchEvent FlagTaken(ushort by, int flagTeam)
        => new(0, MatchEventKind.ObjectivePickup, by, 0, Red, 0, ObjectiveType.Flag, (byte)flagTeam, "");

    // =====================================================================================
    //  The recorded frame and the trailer
    // =====================================================================================

    [Fact]
    public void A_Match_Event_Round_Trips_Through_Its_Frame_Payload()
    {
        var e = new DemoMatchEvent(0, MatchEventKind.Item, 3, 0, Red, 0, ObjectiveType.None, 0, "health_mega");
        var w = new BitWriter();
        e.Encode(w);
        Assert.True(DemoMatchEvent.TryDecode(w.WrittenSpan, 1234, out DemoMatchEvent back));
        Assert.Equal(e with { Tick = 1234 }, back);
    }

    [Fact]
    public void A_Long_Detail_Is_Clipped_And_A_Torn_Payload_Is_Refused()
    {
        var e = new DemoMatchEvent(0, MatchEventKind.Death, 1, 0, 0, 0, ObjectiveType.None, 0, new string('x', 500));
        var w = new BitWriter();
        e.Encode(w);
        Assert.True(DemoMatchEvent.TryDecode(w.WrittenSpan, 0, out DemoMatchEvent back));
        Assert.Equal(DemoMatchEvent.MaxDetailChars, back.Detail.Length);
        Assert.False(DemoMatchEvent.TryDecode(w.WrittenSpan[..5], 0, out _));
        Assert.False(DemoMatchEvent.TryDecode(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, 0, out _)); // kind None
    }

    /// <summary>Record a short match with three events at known ticks.</summary>
    private static MemoryStream RecordWithEvents(bool finalize = true)
    {
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, Header(), 1f, leaveOpen: true);
        for (int t = 0; t < 400; t++)
        {
            rec.RecordTick(TimeAt(t), SceneAt(t, 400));
            if (t == 72) rec.RecordMatchEvent(Frag(1, 2));
            if (t == 144) rec.RecordMatchEvent(FlagTaken(2, Blue));
            if (t == 300) rec.RecordMatchEvent(new DemoMatchEvent(0, MatchEventKind.RoundEnd, 0, 0, 0, 0, ObjectiveType.None, Red, ""));
        }
        if (finalize)
            rec.Stop();
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void The_Trailer_Indexes_Every_Event_And_Matches_The_Frames()
    {
        using MemoryStream ms = RecordWithEvents();
        using var r = new DemoFormat.Reader(ms, leaveOpen: true);
        Assert.NotNull(r.MatchEvents);
        Assert.Equal(new[] { MatchEventKind.Frag, MatchEventKind.ObjectivePickup, MatchEventKind.RoundEnd },
            r.MatchEvents!.Select(e => e.Kind));
        Assert.Equal(r.MatchEvents, r.ScanMatchEvents()); // the index says what the frames say, ticks included
    }

    [Fact]
    public void A_File_Cut_Before_Its_Trailer_Still_Lists_Its_Events_By_Scanning()
    {
        using MemoryStream ms = RecordWithEvents(finalize: false);
        using var pb = new DemoPlayback(new DemoFormat.Reader(new MemoryStream(ms.ToArray())), ownsSource: true);
        Assert.Equal(3, pb.MatchEvents.Count);
    }

    [Fact]
    public void A_File_Replay_Lists_Its_Events_In_Timeline_Seconds_And_Replay_Ids()
    {
        using MemoryStream ms = RecordWithEvents();
        using var pb = new DemoPlayback(new MemoryStream(ms.ToArray()));
        IReplayMatchEvents ev = pb;
        Assert.Equal(3, ev.MatchEvents.Count);
        ReplayMatchEvent frag = ev.MatchEvents[0];
        Assert.Equal(1.0, frag.Seconds, 2); // tick 72 of a recording that starts at tick 0
        Assert.Equal(DemoFormat.ReplayPlayerIdOffset + 1, frag.Actor);
        Assert.Equal(DemoFormat.ReplayPlayerIdOffset + 2, frag.Other);
        Assert.Equal(2.0, ev.MatchEvents[1].Seconds, 2);
        Assert.Equal(0, ev.MatchEvents[2].Actor); // nobody stays nobody

        // And the playback itself still plays: the new frame type is not world state.
        Assert.True(((IReplayTimeline)pb).Seek(4.0));
        Assert.Equal(4.0, pb.Playhead, 2);
    }

    [Fact]
    public void An_Event_Before_The_First_Frame_Has_No_Anchor_And_Is_Not_Written()
    {
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, Header(), 1f, leaveOpen: true);
        rec.RecordMatchEvent(Frag(1, 2));
        rec.RecordTick(TimeAt(0), SceneAt(0, 10));
        rec.Stop();
        ms.Position = 0;
        using var r = new DemoFormat.Reader(ms);
        Assert.Empty(r.MatchEvents!);
    }

    [Fact]
    public void A_Fan_Out_Hands_Each_Sink_The_Event()
    {
        var a = new CountingSink();
        var b = new CountingSink();
        IDemoSink fan = DemoSinkFanOut.Combine(a, b)!;
        fan.RecordMatchEvent(Frag(1, 2));
        Assert.Equal(1, a.Events);
        Assert.Equal(1, b.Events);
    }

    private sealed class CountingSink : IDemoSink
    {
        public int Events;
        public void RecordTick(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities) { }
        public void RecordEventPacket(ReadOnlySpan<byte> packet, bool reliable) { }
        public void RecordMatchEvent(in DemoMatchEvent e) => Events++;
    }

    [Theory]
    [InlineData("INFO_ROUND_TEAM_WIN_RED", Teams.Red, "")]
    [InlineData("INFO_ROUND_TEAM_WIN_PINK", Teams.Pink, "")]
    [InlineData("INFO_ROUND_TIED", 0, "tied")]
    [InlineData("INFO_ROUND_OVER", 0, "over")]
    public void Round_Ends_Come_From_The_Round_Notifications(string name, int team, string detail)
    {
        Assert.Equal((team, detail), DemoRoundEndEvent.Classify(name));
        Assert.Null(DemoRoundEndEvent.Classify("INFO_CTF_PICKUP_RED"));
        Assert.Null(DemoRoundEndEvent.Classify("CENTER_ROUND_TIED"));
    }

    // =====================================================================================
    //  The relay: buffer, incremental message, viewer list
    // =====================================================================================

    private sealed class Rig
    {
        public const int Peer = 7;
        public readonly RelayFrameBuffer Buffer = new(Header());
        public readonly RelayLiveClock Clock = new();
        public readonly RelayViewers Viewers;
        public readonly RelayTimelinePublisher Publisher;
        public readonly RelayTimelineProxy Proxy;
        public readonly List<RelayTimelinePacket> Packets = new();
        public readonly List<byte[]> EventPackets = new();
        public double Now = 100.0;
        public int Next;
        private readonly DemoFrameEncoder _encoder;
        private readonly int _total;
        public Func<int, DemoMatchEvent?>? EventAtTick;

        public Rig(double delay, double dvrSeconds = 600, int total = 72 * 120)
        {
            _total = total;
            Clock.Delay = delay;
            Viewers = new RelayViewers(Buffer, Clock) { DvrSeconds = dvrSeconds, MaxDvrViewers = 4 };
            Publisher = new RelayTimelinePublisher(Viewers);
            _encoder = new DemoFrameEncoder(new RelayBufferTests.BufferOutput(Buffer), TickRate, 1f);
            Proxy = new RelayTimelineProxy(_ => { }, () => Now);
        }

        public void Run(double seconds, bool deliver = true)
        {
            int frames = (int)Math.Round(seconds * TickRate);
            for (int i = 0; i < frames; i++)
            {
                if (Next < _total)
                {
                    _encoder.RecordTick(TimeAt(Next), SceneAt(Next, _total));
                    if (EventAtTick?.Invoke(Next) is { } e)
                        _encoder.RecordMatchEvent(e);
                    Next++;
                }
                Viewers.Tick(TickDt);
                Now += TickDt;
                if (deliver)
                    Deliver();
            }
        }

        public void Deliver()
        {
            Packets.Clear();
            Publisher.Collect(Peer, Now, Packets);
            foreach (RelayTimelinePacket p in Packets)
            {
                if (RelayTimelineWire.PeekKind(p.Data) == RelayTimelineWire.KindEvents)
                {
                    Assert.True(p.Reliable);
                    EventPackets.Add(p.Data);
                }
                Assert.True(Proxy.ApplyPacket(p.Data));
            }
        }
    }

    [Fact]
    public void The_Relay_Sends_Events_Only_Once_The_Delay_Reaches_Them()
    {
        var rig = new Rig(delay: 5) { EventAtTick = t => t % 72 == 0 && t > 0 ? Frag(1, 2) : null };
        rig.Run(8);  // 8 s fed, 3 s visible
        int seen = rig.Proxy.MatchEvents.Count;
        Assert.InRange(seen, 2, 3);
        Assert.All(rig.Proxy.MatchEvents, e => Assert.True(e.Seconds <= rig.Proxy.LiveEdge + 0.05));
        rig.Run(4);
        Assert.InRange(rig.Proxy.MatchEvents.Count, 6, 7);
        // Each event went out once: the messages carry no repeats.
        Assert.Equal(rig.Proxy.MatchEvents.Count, rig.Publisher.EventsSent);
        Assert.Equal(DemoFormat.ReplayPlayerIdOffset + 1, rig.Proxy.MatchEvents[0].Actor);
    }

    [Fact]
    public void A_Late_Viewer_Gets_The_Backlog_In_Bounded_Messages()
    {
        var rig = new Rig(delay: 1) { EventAtTick = t => t > 0 && t % 4 == 0 ? Frag(1, 2) : null }; // 18 a second
        rig.Run(20, deliver: false); // nobody watching yet: about 340 events build up
        for (int i = 0; i < 20; i++)
            rig.Deliver();
        int expected = (int)rig.Buffer.MatchEventsVisibleEnd;
        Assert.True(expected > 300);
        Assert.Equal(expected, rig.Proxy.MatchEvents.Count);
        Assert.All(rig.EventPackets, p => Assert.True(p.Length < 4096));
        Assert.True(rig.EventPackets.Count >= expected / RelayTimelineWire.MaxEventsPerMessage);
    }

    [Fact]
    public void Events_Older_Than_The_Buffer_Drop_Off_Both_Ends()
    {
        var rig = new Rig(delay: 1, dvrSeconds: 10) { EventAtTick = t => t > 0 && t % 72 == 0 ? Frag(1, 2) : null };
        rig.Run(40);
        Assert.True(rig.Buffer.MatchEventsStart > 0); // the relay trimmed the old ones
        double start = rig.Proxy.EarliestTime;
        Assert.All(rig.Proxy.MatchEvents, e => Assert.True(e.Seconds >= start - 0.5));
        Assert.InRange(rig.Proxy.MatchEvents.Count, 9, 13);
    }

    [Fact]
    public void A_Repeat_Changes_Nothing_And_A_New_Epoch_Starts_The_List_Over()
    {
        var proxy = new RelayTimelineProxy(_ => { }, () => 0);
        var two = new[] { new RelayTimelineEvent(1, Frag(1, 2)), new RelayTimelineEvent(2, Frag(2, 1)) };
        Assert.True(proxy.ApplyPacket(RelayTimelineWire.EncodeEvents(5, 0, two)));
        Assert.True(proxy.ApplyPacket(RelayTimelineWire.EncodeEvents(5, 0, two)));
        Assert.True(proxy.ApplyPacket(RelayTimelineWire.EncodeEvents(5, 1, two)));
        Assert.Equal(3, proxy.MatchEvents.Count); // 0, 1, then 2 (the overlap was skipped)
        Assert.True(proxy.ApplyPacket(RelayTimelineWire.EncodeEvents(6, 0, two[..1])));
        Assert.Single(proxy.MatchEvents);
    }

    [Fact]
    public void The_Event_Message_Refuses_Garbage_Before_Allocating()
    {
        var list = new List<RelayTimelineEvent>();
        byte[] good = RelayTimelineWire.EncodeEvents(1, 0, new[] { new RelayTimelineEvent(3.5, Frag(1, 2)) });
        Assert.True(RelayTimelineWire.TryDecodeEvents(good, out _, out _, list));
        Assert.Equal(3.5, list[0].Seconds, 3);
        Assert.Equal("vortex", list[0].Event.Detail);

        // Truncated anywhere: refused and empty.
        for (int cut = 2; cut < good.Length; cut++)
        {
            Assert.False(RelayTimelineWire.TryDecodeEvents(good[..cut], out _, out _, list));
            Assert.Empty(list);
        }
        // A count over the cap.
        byte[] big = (byte[])good.Clone();
        big[10] = 0xFF;
        big[11] = 0xFF;
        Assert.False(RelayTimelineWire.TryDecodeEvents(big, out _, out _, list));
        // A detail length that runs past the end.
        byte[] lying = (byte[])good.Clone();
        lying[^7] = 0xFF;
        Assert.False(RelayTimelineWire.TryDecodeEvents(lying, out _, out _, list));
        // More events than the cap are never encoded into one message.
        var many = Enumerable.Range(0, 200).Select(i => new RelayTimelineEvent(i, Frag(1, 2))).ToList();
        Assert.True(RelayTimelineWire.TryDecodeEvents(RelayTimelineWire.EncodeEvents(1, 0, many), out _, out _, list));
        Assert.Equal(RelayTimelineWire.MaxEventsPerMessage, list.Count);
    }

    [Fact]
    public void A_Relay_Feed_Accepts_The_Event_Frame_And_Records_It_In_The_Trailer()
    {
        Assert.True(RelayFeed.IsKnownFrameType(DemoFrameType.MatchEvent));
        // Frames straight off a relay's buffer, as the ingest hands them to the relay's own recording.
        var buf = new RelayFrameBuffer(Header());
        var enc = new DemoFrameEncoder(new RelayBufferTests.BufferOutput(buf), TickRate, 1f);
        enc.RecordTick(TimeAt(0), SceneAt(0, 10));
        enc.RecordTick(TimeAt(1), SceneAt(1, 10));
        Assert.True(enc.RecordMatchEvent(Frag(1, 2)));
        buf.Horizon = double.MaxValue; // no delay: every frame readable
        var file = new MemoryStream();
        var rec = new RelayRecorder(new NonClosing(file), Header());
        long offset = buf.View.FirstFrameOffset;
        while (buf.View.ReadFrameAt(ref offset, out DemoFrame f))
            rec.WriteFrame(f.Type, f.Tick, f.ServerTime, f.Payload);
        rec.Stop();
        file.Position = 0;
        using var r = new DemoFormat.Reader(file);
        Assert.Single(r.MatchEvents!);
        Assert.Equal(MatchEventKind.Frag, r.MatchEvents![0].Kind);
        Assert.Equal(enc.LastTick, r.MatchEvents![0].Tick);
    }

    private sealed class NonClosing : Stream
    {
        private readonly Stream _s;
        public NonClosing(Stream s) => _s = s;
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

    // =====================================================================================
    //  The filter: the owner's rules
    // =====================================================================================

    private const int Me = 8193, Mate = 8194, Foe = 8195;

    private static ReplayMatchEvent Ev(MatchEventKind kind, int actor, int other = 0, int actorTeam = Red, int otherTeam = Blue,
        ObjectiveType obj = ObjectiveType.None, int objTeam = 0, string detail = "")
        => new(10, kind, actor, other, actorTeam, otherTeam, obj, objTeam, detail);

    [Fact]
    public void Following_Shows_That_Players_Kills_And_Deaths_Only()
    {
        var f = new ReplayEventFilter();
        f.SetPerspective(Me, Red, ReplayEventFilter.AllKinds);
        Assert.Equal(ReplayEventLook.Normal, f.Judge(Ev(MatchEventKind.Frag, Me, Foe)).Look);
        Assert.Equal(ReplayEventLook.Death, f.Judge(Ev(MatchEventKind.Frag, Foe, Me, Blue, Red)).Look);
        Assert.Equal(ReplayEventLook.Death, f.Judge(Ev(MatchEventKind.Death, Me)).Look);
        Assert.False(f.Judge(Ev(MatchEventKind.Frag, Mate, Foe)).Visible);
        Assert.Equal(ReplayEventLook.Normal, f.Judge(Ev(MatchEventKind.CarrierKill, Me, Foe, obj: ObjectiveType.Flag)).Look);
    }

    [Fact]
    public void Free_Flight_Shows_Everyone_And_A_Player_Filter_Still_Narrows_It()
    {
        var f = new ReplayEventFilter();
        f.SetPerspective(0, 0, ReplayEventFilter.AllKinds);
        Assert.True(f.Judge(Ev(MatchEventKind.Frag, Mate, Foe)).Visible);
        Assert.True(f.Judge(Ev(MatchEventKind.Frag, Foe, Me, Blue, Red)).Visible);
        f.SetPlayers(new[] { Mate });
        Assert.True(f.Judge(Ev(MatchEventKind.Frag, Mate, Foe)).Visible);
        Assert.False(f.Judge(Ev(MatchEventKind.Frag, Foe, Me, Blue, Red)).Visible);
        // The filter wins over the followed player too.
        f.SetPerspective(Me, Red, ReplayEventFilter.AllKinds);
        Assert.False(f.Judge(Ev(MatchEventKind.Frag, Me, Foe)).Visible);
        f.ClearPlayers();
        Assert.True(f.Judge(Ev(MatchEventKind.Frag, Me, Foe)).Visible);
    }

    [Fact]
    public void Global_Events_Show_The_Followed_Players_Own_And_Others_Only_When_Asked()
    {
        var f = new ReplayEventFilter();
        ReplayMatchEvent foeTakesOurs = Ev(MatchEventKind.ObjectivePickup, Foe, actorTeam: Blue, obj: ObjectiveType.Flag, objTeam: Red);
        ReplayMatchEvent iTakeTheirs = Ev(MatchEventKind.ObjectivePickup, Me, obj: ObjectiveType.Flag, objTeam: Blue);
        ReplayMatchEvent round = Ev(MatchEventKind.RoundEnd, 0, objTeam: Blue);

        f.SetPerspective(Me, Red, ReplayEventFilter.AllKinds);
        Assert.False(f.Judge(foeTakesOurs).Visible);
        Assert.False(f.Judge(round).Visible);
        Assert.Equal(new ReplayEventVerdict(ReplayEventLook.Team, Blue), f.Judge(iTakeTheirs)); // their own: coloured by the flag

        f.SetPerspective(Me, Red, ReplayEventFilter.AllKinds, showGlobal: true);
        Assert.Equal(new ReplayEventVerdict(ReplayEventLook.Team, Red), f.Judge(foeTakesOurs));
        Assert.True(f.Judge(round).Visible);

        f.SetPerspective(0, 0, ReplayEventFilter.AllKinds); // free flight: everything
        Assert.True(f.Judge(foeTakesOurs).Visible);
        Assert.True(f.Judge(round).Visible);
    }

    [Fact]
    public void Enemy_Megas_Are_Hidden_By_Default_And_Shown_In_Their_Own_Colour_When_Asked()
    {
        var f = new ReplayEventFilter();
        f.SetPerspective(Me, Red, ReplayEventFilter.AllKinds);
        Assert.Equal(ReplayEventLook.Normal, f.Judge(Ev(MatchEventKind.Item, Me, detail: "health_mega")).Look);
        Assert.False(f.Judge(Ev(MatchEventKind.Item, Foe, actorTeam: Blue, detail: "armor_mega")).Visible);
        int v = f.Version;
        f.SetPerspective(Me, Red, ReplayEventFilter.AllKinds, showOthers: true);
        Assert.NotEqual(v, f.Version); // the toggle relays out
        Assert.Equal(ReplayEventLook.EnemyItem, f.Judge(Ev(MatchEventKind.Item, Foe, actorTeam: Blue, detail: "armor_mega")).Look);
        Assert.False(f.Judge(Ev(MatchEventKind.Item, Mate, detail: "armor_mega")).Visible); // a teammate's: never
    }

    [Fact]
    public void In_A_Duel_The_Opponent_Is_The_Enemy()
    {
        var f = new ReplayEventFilter();
        f.SetPerspective(Me, 0, ReplayEventFilter.AllKinds, showOthers: true); // no teams
        Assert.Equal(ReplayEventLook.EnemyItem,
            f.Judge(Ev(MatchEventKind.Item, Foe, actorTeam: 0, detail: "armor_mega")).Look);
        f.SetPerspective(Me, 0, ReplayEventFilter.AllKinds);
        Assert.False(f.Judge(Ev(MatchEventKind.Item, Foe, actorTeam: 0, detail: "armor_mega")).Visible);
    }

    [Fact]
    public void A_Carrier_Kill_Hides_The_Frag_Recorded_Beside_It()
    {
        var list = new List<ReplayMatchEvent>
        {
            Ev(MatchEventKind.Frag, Me, Foe),
            Ev(MatchEventKind.CarrierKill, Me, Foe, obj: ObjectiveType.Flag, objTeam: Red),
            Ev(MatchEventKind.ObjectiveDrop, Foe, actorTeam: Blue, obj: ObjectiveType.Flag, objTeam: Red),
            Ev(MatchEventKind.Frag, Me, Mate),
        };
        Assert.True(ReplayEventFilter.IsShadowedFrag(list, 0));
        Assert.False(ReplayEventFilter.IsShadowedFrag(list, 1));
        Assert.False(ReplayEventFilter.IsShadowedFrag(list, 3));
    }

    [Fact]
    public void A_Hidden_Kind_Never_Shows()
    {
        var f = new ReplayEventFilter();
        f.SetPerspective(0, 0, ReplayEventFilter.AllKinds & ~ReplayEventFilter.Bit(MatchEventKind.Frag));
        Assert.False(f.Judge(Ev(MatchEventKind.Frag, Me, Foe)).Visible);
        Assert.True(f.Judge(Ev(MatchEventKind.Death, Me)).Visible);
        int v = f.Version;
        f.SetPerspective(0, 0, ReplayEventFilter.AllKinds & ~ReplayEventFilter.Bit(MatchEventKind.Frag));
        Assert.Equal(v, f.Version); // nothing changed, no relayout
    }

    // =====================================================================================
    //  The layout
    // =====================================================================================

    [Fact]
    public void Icons_Far_Apart_Sit_On_The_Bottom_Lane_At_Their_Instants()
    {
        var l = new ReplayEventStripLayout { Lanes = 3, IconSize = 16, Gap = 2 };
        l.Layout(new float[] { 20, 100, 300 }, 400);
        Assert.Equal(3, l.Icons.Count);
        Assert.All(l.Icons, i => Assert.Equal(0, i.Lane));
        Assert.Equal(new float[] { 20, 100, 300 }, l.Icons.Select(i => i.X));
    }

    [Fact]
    public void Crowded_Icons_Climb_Lanes_Then_Merge_With_A_Count()
    {
        var l = new ReplayEventStripLayout { Lanes = 2, IconSize = 16, Gap = 2 };
        float[] xs = { 50, 51, 52, 53, 54 };
        l.Layout(xs, 400);
        Assert.Equal(2, l.Icons.Count);
        Assert.Equal(new[] { 0, 1 }, l.Icons.Select(i => i.Lane));
        Assert.Equal(5, l.Icons.Sum(i => i.Count));
        // Every event knows its icon, and an icon's span covers its events.
        for (int i = 0; i < xs.Length; i++)
        {
            ReplayEventIcon icon = l.Icons[l.IconOf(i)];
            Assert.InRange(xs[i], icon.MinX, icon.MaxX);
        }
        Assert.Equal(0, l.HitTest(50, 0));
        Assert.Equal(1, l.HitTest(51, 1));
        Assert.Equal(-1, l.HitTest(200, 0));
    }

    [Fact]
    public void Icons_Sit_Exactly_Over_Their_Moment_Even_At_The_Ends()
    {
        // Owner, 2026-12-21: no slanted lines. An icon is never moved off its instant; a full spot merges instead.
        var l = new ReplayEventStripLayout { Lanes = 3, IconSize = 16, Gap = 2 };
        l.Layout(new float[] { 0, 3, 397, 400 }, 400);
        Assert.Equal(new float[] { 0, 3, 397, 400 }, l.Icons.Select(i => i.X));
        Assert.Equal(new[] { 0, 1, 0, 1 }, l.Icons.Select(i => i.Lane));
    }

    // =====================================================================================
    //  The words and icons
    // =====================================================================================

    private static string Name(int id) => id switch { Me => "Lion", Foe => "Toxic", Mate => "Mate", _ => "" };

    [Fact]
    public void The_Hover_Line_Says_What_Happened()
    {
        Assert.Equal("Lion fragged Toxic (Vortex)",
            ReplayEventText.Describe(Ev(MatchEventKind.Frag, Me, Foe, detail: "vortex"), Name, w => w == "vortex" ? "Vortex" : w));
        Assert.Equal("Lion took the Blue flag",
            ReplayEventText.Describe(Ev(MatchEventKind.ObjectivePickup, Me, obj: ObjectiveType.Flag, objTeam: Blue), Name));
        Assert.Equal("Lion killed the flag carrier Toxic",
            ReplayEventText.Describe(Ev(MatchEventKind.CarrierKill, Me, Foe, obj: ObjectiveType.Flag, objTeam: Red), Name));
        Assert.Equal("Toxic got Mega Armor",
            ReplayEventText.Describe(Ev(MatchEventKind.Item, Foe, detail: "armor_mega"), Name));
        Assert.Equal("The Red flag returned",
            ReplayEventText.Describe(Ev(MatchEventKind.ObjectiveReturn, 0, obj: ObjectiveType.Flag, objTeam: Red), Name));
        Assert.Equal("Blue wins the round", ReplayEventText.Describe(Ev(MatchEventKind.RoundEnd, 0, objTeam: Blue), Name));
        Assert.Equal("Lion team-killed Mate", ReplayEventText.Describe(Ev(MatchEventKind.Frag, Me, Mate, Red, Red), Name));
        Assert.StartsWith("0:10", ReplayEventText.HoverLine(Ev(MatchEventKind.MatchStart, 0), Name));
    }

    [Fact]
    public void Joins_And_Leaves_Read_From_The_Recorded_Name()
    {
        static string Nobody(int id) => "";
        Assert.Equal("Lion joined Red", ReplayEventText.Describe(
            Ev(MatchEventKind.PlayerJoin, Me, objTeam: Red, detail: "^1Lion"), Nobody));
        Assert.Equal("Lion switched to Blue", ReplayEventText.Describe(
            Ev(MatchEventKind.PlayerJoin, Me, objTeam: Blue, detail: "switch ^xF00Lion^7"), Nobody));
        Assert.Equal("Toxic joined the game", ReplayEventText.Describe(Ev(MatchEventKind.PlayerJoin, Me, detail: "Toxic"), Nobody));
        Assert.Equal("Toxic left the game", ReplayEventText.Describe(Ev(MatchEventKind.PlayerLeave, 0, detail: "Toxic"), Nobody));
        Assert.Equal("a^b", ReplayEventText.StripColorCodes("a^^b^3"));
        Assert.Equal("player_red", ReplayEventText.IconName(Ev(MatchEventKind.PlayerLeave, Me, objTeam: Red)));
        Assert.Equal("Lion", ReplayEventText.JoinName("switch ^1Lion"));

        // Someone else's join is another player's action: hidden while following, unless asked; always the team colour.
        ReplayMatchEvent join = Ev(MatchEventKind.PlayerJoin, Me, objTeam: Red, detail: "Lion");
        var f = new ReplayEventFilter();
        f.SetPerspective(Foe, Blue, ReplayEventFilter.AllKinds);
        Assert.False(f.Judge(join).Visible);
        f.SetPerspective(Me, Red, ReplayEventFilter.AllKinds);
        Assert.Equal(new ReplayEventVerdict(ReplayEventLook.Team, Red), f.Judge(join)); // their own
        f.SetPerspective(Foe, Blue, ReplayEventFilter.AllKinds, showOthers: true);
        Assert.Equal(new ReplayEventVerdict(ReplayEventLook.Team, Red), f.Judge(join));
        f.SetPerspective(0, 0, ReplayEventFilter.AllKinds); // free flight: everyone's
        Assert.Equal(new ReplayEventVerdict(ReplayEventLook.Team, Red), f.Judge(join));
    }

    [Fact]
    public void Every_Icon_An_Event_Can_Ask_For_Exists_In_The_Default_Hud_Skin()
    {
        string dir = Path.Combine(RepoRoot(), "data", "core.pk3dir", "gfx", "hud", "default");
        if (!Directory.Exists(dir))
            return; // a checkout without the data folder: nothing to check against
        var asked = new HashSet<string>();
        int[] teams = { 0, Teams.Red, Teams.Blue, Teams.Yellow, Teams.Pink };
        foreach (MatchEventKind kind in Enum.GetValues<MatchEventKind>())
        foreach (ObjectiveType obj in Enum.GetValues<ObjectiveType>())
        foreach (int team in teams)
        foreach (string detail in new[] { "", "fall", "health_mega", "armor_mega", "strength", "shield", "superweapon:vaporizer", "buff:speed", "throw" })
        {
            string name = ReplayEventText.IconName(new ReplayMatchEvent(1, kind, Me, Foe, team, Blue, obj, team, detail));
            if (!name.StartsWith("weapon:", StringComparison.Ordinal))
                asked.Add(name);
        }
        var missing = asked.Where(n => !File.Exists(Path.Combine(dir, n + ".png")) && !File.Exists(Path.Combine(dir, n + ".tga"))).ToList();
        Assert.True(missing.Count == 0, "missing HUD icons: " + string.Join(", ", missing));
    }

    private static string RepoRoot()
    {
        string? d = AppContext.BaseDirectory;
        while (d is not null && !File.Exists(Path.Combine(d, "VortexArena.csproj")))
            d = Path.GetDirectoryName(d);
        return d ?? ".";
    }

    // =====================================================================================
    //  Cost probes (the perf half of the round)
    // =====================================================================================

    [Fact]
    public void Perf_Filter_And_Layout_Of_10000_Events_Is_Fast_And_Allocation_Free_Once_Warm()
    {
        var events = new List<ReplayMatchEvent>(10_000);
        var rnd = new Random(7);
        for (int i = 0; i < 10_000; i++)
            events.Add(Ev((MatchEventKind)rnd.Next(1, 19), 8193 + rnd.Next(8), 8193 + rnd.Next(8),
                rnd.Next(2) == 0 ? Red : Blue, Red, ObjectiveType.Flag, Blue));
        events.Sort((a, b) => a.Seconds.CompareTo(b.Seconds));
        var f = new ReplayEventFilter();
        f.SetPerspective(0, 0, ReplayEventFilter.AllKinds);
        var l = new ReplayEventStripLayout();
        var xs = new List<float>(10_000);

        void Once()
        {
            xs.Clear();
            for (int i = 0; i < events.Count; i++)
                if (f.Judge(events[i]).Visible)
                    xs.Add(i * 0.09f); // spread over a 900 px strip, so lanes fill and icons merge
            l.Layout(xs, 900);
        }

        for (int w = 0; w < 100; w++)
            Once(); // warm, past the JIT's tier-up (its recompiles allocate on this thread)
        var sw = new Stopwatch(); // created outside the measured window
        long before = GC.GetAllocatedBytesForCurrentThread();
        sw.Start();
        const int Rounds = 20;
        for (int r = 0; r < Rounds; r++)
            Once();
        sw.Stop();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        double ms = sw.Elapsed.TotalMilliseconds / Rounds;
        _out.WriteLine($"filter+layout of 10000 events: {ms:0.000} ms per pass, {l.Icons.Count} icons, {allocated} bytes allocated over {Rounds} passes");
        Assert.Equal(0, allocated);
        Assert.True(ms < 5.0, $"{ms:0.000} ms per pass");
    }

    [Fact]
    public void Perf_Recording_An_Event_Costs_Microseconds_And_A_Few_Dozen_Bytes()
    {
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, Header(), 1f, leaveOpen: true);
        rec.RecordTick(TimeAt(0), SceneAt(0, 10));
        long before = ms.Length;
        const int N = 20_000;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < N; i++)
            rec.RecordMatchEvent(Frag(1, 2, "rocketlauncher"));
        sw.Stop();
        double usPer = sw.Elapsed.TotalMilliseconds * 1000.0 / N;
        long bytesPer = (ms.Length - before) / N;
        _out.WriteLine($"RecordMatchEvent: {usPer:0.00} us and {bytesPer} bytes per event (frame), plus its trailer entry");
        rec.Stop();
        Assert.True(usPer < 50, $"{usPer:0.00} us per event");
        Assert.InRange(bytesPer, 20, 60);
    }

    [Fact]
    public void Perf_Relay_Event_Messages_Per_Viewer_Are_Small()
    {
        var events = Enumerable.Range(0, RelayTimelineWire.MaxEventsPerMessage)
            .Select(i => new RelayTimelineEvent(i, Frag(1, 2, "vortex"))).ToList();
        byte[] full = RelayTimelineWire.EncodeEvents(1, 0, events);
        byte[] one = RelayTimelineWire.EncodeEvents(1, 0, events.GetRange(0, 1));
        _out.WriteLine($"relay event message: {one.Length} bytes for one event, {full.Length} for {events.Count} ({full.Length / (double)events.Count:0.0} per event)");
        Assert.True(one.Length < 48);
        Assert.True(full.Length < 2048);

        // Publisher cost with 32 viewers over a busy minute (no packets lost, each event sent to each viewer once).
        var rig = new Rig(delay: 1) { EventAtTick = t => t > 0 && t % 9 == 0 ? Frag(1, 2) : null }; // 8 a second
        rig.Run(5);
        var sw = Stopwatch.StartNew();
        var packets = new List<RelayTimelinePacket>();
        long sent = 0;
        for (int frame = 0; frame < 72 * 60; frame++)
        {
            rig.Run(1.0 / 72, deliver: false);
            for (int peer = 100; peer < 132; peer++)
            {
                packets.Clear();
                rig.Publisher.Collect(peer, rig.Now, packets);
                foreach (RelayTimelinePacket p in packets)
                    sent += p.Data.Length;
            }
        }
        sw.Stop();
        _out.WriteLine($"publisher: 32 viewers x 60 s at 8 events/s: {sw.Elapsed.TotalMilliseconds / (72 * 60):0.000} ms per broadcast (all viewers, incl. the relay tick), {sent / 60 / 32} bytes/s per viewer of timeline traffic");
    }
}
