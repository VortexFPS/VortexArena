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
/// [T80 F2] Relay viewers (planning/specs/demo-replay-and-spectator.md §18.5): the shared live timeline, per-viewer DVR
/// over the same buffer, the live-edge clamp, the seams a viewer's client sees (markers, generations, teleport), and
/// the caps.
/// </summary>
public class RelayViewersTests
{
    private const int Total = 72 * 60; // the scripted match is a minute long

    /// <summary>A relay fed in real time: <see cref="Run"/> appends the match's frames as the upstream clock reaches
    /// them and ticks the viewers like the relay host does each frame.</summary>
    private sealed class Rig
    {
        public readonly RelayFrameBuffer Buffer = new(Header());
        public readonly RelayLiveClock Clock = new();
        public readonly RelayViewers Viewers;
        private readonly DemoFrameEncoder _encoder;
        private int _next;

        public Rig(double delay)
        {
            Clock.Delay = delay;
            Viewers = new RelayViewers(Buffer, Clock) { DvrSeconds = 600, MaxDvrViewers = 2 };
            _encoder = new DemoFrameEncoder(new RelayBufferTests.BufferOutput(Buffer), TickRate, 1f);
        }

        /// <summary>Feed and tick for <paramref name="seconds"/> of real time, one 72 Hz frame at a time.</summary>
        public void Run(double seconds)
        {
            int frames = (int)Math.Round(seconds * TickRate);
            for (int i = 0; i < frames; i++)
            {
                if (_next < Total)
                {
                    _encoder.RecordTick(TimeAt(_next), SceneAt(_next, Total));
                    if (_next % 9 == 0)
                        _encoder.RecordEventPacket(EventAt(_next), reliable: true);
                    _next++;
                }
                Viewers.Tick(TickDt);
            }
        }

        public int UpstreamTick => _next - 1;
    }

    private static List<DemoEventPacket> Drain(IReplayEntitySource s)
    {
        var list = new List<DemoEventPacket>();
        s.DrainEvents(list);
        return list;
    }

    private static int CountMarkers(List<DemoEventPacket> events)
    {
        int n = 0;
        foreach (DemoEventPacket e in events)
            if (e.Data.Length > 0 && e.Data[0] == ReplayDiscontinuityWire.ControlReplayDiscontinuity)
                n++;
        return n;
    }

    [Fact]
    public void Zero_Delay_Viewers_See_The_Newest_Tick()
    {
        var rig = new Rig(delay: 0);
        rig.Run(3.0);
        Assert.NotNull(rig.Viewers.Live);
        AssertSameSet(SceneAt(rig.UpstreamTick, Total), Sample(rig.Viewers));
    }

    [Fact]
    public void A_Delay_Holds_The_Picture_Exactly_That_Far_Back()
    {
        var rig = new Rig(delay: 5);
        rig.Run(4.0);
        Assert.Null(rig.Viewers.Live);          // younger than the delay: nothing is shown yet
        Assert.Empty(Sample(rig.Viewers));
        rig.Run(6.0);
        Assert.NotNull(rig.Viewers.Live);
        rig.Viewers.Live!.Interpolate = false;
        int shown = (int)Math.Floor(rig.Viewers.Live.Time * TickRate + 1e-3); // the last recorded tick at or before the playhead
        Assert.InRange(shown, rig.UpstreamTick - 5 * 72 - 1, rig.UpstreamTick - 5 * 72); // within a tick of 5 s back
        AssertSameSet(SceneAt(shown, Total), Sample(rig.Viewers));
        // and the shared live event stream carries only what happened up to the delayed instant
        foreach (DemoEventPacket e in Drain(rig.Viewers))
        {
            string? line = DemoEventIndex.ReadChatLine(e.Data);
            Assert.NotNull(line); // only chat events in the script
            int tick = int.Parse(line.AsSpan(line.LastIndexOf(' ') + 1));
            Assert.True(tick <= shown, $"event of tick {tick} leaked past the delayed instant {shown}");
        }
    }

    [Fact]
    public void Leaving_The_Live_Edge_Is_Silent_And_Per_Viewer()
    {
        var rig = new Rig(delay: 2);
        rig.Run(10.0);
        IReplayTimeline a = rig.Viewers.TimelineFor(1);
        rig.Viewers.TimelineFor(2); // a second viewer who stays live
        double liveAt = rig.Viewers.Live!.Time;

        a.Paused = true;
        Assert.True(rig.Viewers.IsDetached(1));
        Assert.False(rig.Viewers.IsDetached(2));
        IReplayEntitySource dvr = rig.Viewers.PrivateSourceFor(1)!;
        Assert.Equal(liveAt, a.Time, 6);
        Assert.Equal(0, CountMarkers(Drain(dvr)));      // the picture did not jump: no marker, nothing cleared
        Assert.Null(rig.Viewers.PrivateSourceFor(2));

        rig.Run(3.0);
        Assert.Equal(liveAt, a.Time, 6);                // paused viewer holds
        Assert.True(rig.Viewers.Live.Time > liveAt + 2.9); // live moved on for everyone else
    }

    [Fact]
    public void Dvr_Seek_Rewinds_And_Markers_Keep_One_Rising_Generation_Per_Viewer()
    {
        var rig = new Rig(delay: 0);
        rig.Run(20.0);
        IReplayTimeline a = rig.Viewers.TimelineFor(1);
        Assert.True(a.Seek(5.0));
        IReplayEntitySource dvr = rig.Viewers.PrivateSourceFor(1)!;
        Assert.Equal(5.0, a.Time, 3);
        var interp = (DemoPlayback)dvr;
        interp.Interpolate = false;
        AssertSameSet(SceneAt(360, Total), Sample(dvr));
        List<DemoEventPacket> events = Drain(dvr);
        Assert.Equal(1, CountMarkers(events));
        int firstGen = ReplayDiscontinuityWire.Decode(events[^1].Data)!.Discontinuity.Generation;

        // go live: the jump marker comes from the relay for this viewer alone, newer than anything before it
        Assert.True(rig.Viewers.GoLive(1));
        Assert.Null(rig.Viewers.PrivateSourceFor(1));
        Assert.True(rig.Viewers.TakeTeleport(1));
        Assert.False(rig.Viewers.TakeTeleport(1)); // once
        var packets = new List<DemoEventPacket>();
        rig.Viewers.DrainPeerPackets(1, packets);
        ReplayDiscontinuityMarker jump = ReplayDiscontinuityWire.Decode(Assert.Single(packets).Data)!;
        Assert.Equal(ReplayDiscontinuityKind.Seek, jump.Discontinuity.Kind);
        Assert.True(jump.Discontinuity.Generation > firstGen);

        // and leaving again continues the count (a fresh playback must not restart at 1, or the client drops it)
        Assert.True(a.Seek(3.0));
        List<DemoEventPacket> again = Drain(rig.Viewers.PrivateSourceFor(1)!);
        Assert.True(ReplayDiscontinuityWire.Decode(again[^1].Data)!.Discontinuity.Generation > jump.Discontinuity.Generation);
    }

    [Fact]
    public void A_Dvr_Viewer_Can_Never_See_Past_The_Live_Edge()
    {
        var rig = new Rig(delay: 5);
        rig.Run(15.0);
        IReplayTimeline a = rig.Viewers.TimelineFor(1);
        Assert.True(a.Seek(2.0));
        a.SetSpeed(4f); // fast-forward towards the edge
        double maxLead = double.NegativeInfinity;
        for (int i = 0; i < 72 * 4; i++)
        {
            rig.Run(TickDt);
            if (rig.Viewers.IsDetached(1))
                maxLead = Math.Max(maxLead, a.Time - rig.Viewers.Live!.Time);
        }
        Assert.True(maxLead <= 1e-6, $"DVR ran {maxLead:0.000} s ahead of the shared live playhead");
        Assert.False(rig.Viewers.IsDetached(1), "reaching the edge while playing puts the viewer back on live");
        // seeking past the edge is just "go live"
        Assert.True(a.Seek(1e6));
        Assert.False(rig.Viewers.IsDetached(1));
    }

    [Fact]
    public void Faster_Than_Live_Is_Refused_At_The_Edge_And_Rewind_Works()
    {
        var rig = new Rig(delay: 0);
        rig.Run(10.0);
        IReplayTimeline a = rig.Viewers.TimelineFor(1);
        a.SetSpeed(2f);
        Assert.False(rig.Viewers.IsDetached(1));
        Assert.Contains("live", rig.Viewers.LastRefusal(1));
        double before = rig.Viewers.Live!.Time;
        a.SetSpeed(-1f);
        Assert.True(rig.Viewers.IsDetached(1));
        rig.Run(1.0);
        Assert.True(a.Time < before - 0.9, "rewound about a second");
    }

    [Fact]
    public void The_Dvr_Cap_Keeps_Extra_Viewers_Live()
    {
        var rig = new Rig(delay: 0);
        rig.Run(5.0);
        rig.Viewers.TimelineFor(1).Paused = true;
        rig.Viewers.TimelineFor(2).Paused = true;
        rig.Viewers.TimelineFor(3).Paused = true;
        Assert.Equal(2, rig.Viewers.DetachedCount);
        Assert.False(rig.Viewers.IsDetached(3));
        Assert.Contains("full", rig.Viewers.LastRefusal(3));
        rig.Viewers.PeerLeft(1);
        Assert.Equal(1, rig.Viewers.DetachedCount);
        rig.Viewers.TimelineFor(3).Paused = true;
        Assert.True(rig.Viewers.IsDetached(3));
    }

    [Fact]
    public void A_Viewer_Paused_Past_The_Dvr_Window_Is_Moved_To_The_Oldest_Instant()
    {
        var rig = new Rig(delay: 0);
        rig.Viewers.DvrSeconds = 4;
        rig.Run(6.0);
        IReplayTimeline a = rig.Viewers.TimelineFor(1);
        a.Paused = true;
        double pausedAt = a.Time;
        rig.Run(10.0); // the buffer forgets that instant
        var pb = (DemoPlayback)rig.Viewers.PrivateSourceFor(1)!;
        Assert.True(pb.MinPlayhead > pausedAt);
        Assert.True(a.Time >= pb.MinPlayhead - 1e-6);
        Assert.Equal(1, CountMarkers(Drain(pb))); // moved with a Seek, so the client clears and rebuilds
        var sample = Sample(pb);
        Assert.NotEmpty(sample);
    }

    [Fact]
    public void A_Moving_Dvr_Cursor_Crossing_The_Evicted_Boundary_Continues_Decoding()
    {
        DemoHeaderInfo header = Header();
        header.TickRate = 10f;
        var buffer = new RelayFrameBuffer(header);
        var enc = new DemoFrameEncoder(new RelayBufferTests.BufferOutput(buffer), header.TickRate, 2f);
        for (int t = 0; t <= 80; t++)
            enc.RecordTick(t / header.TickRate, SceneAt(t, 81));
        using var viewers = new RelayViewers(buffer, new RelayLiveClock());
        viewers.Tick(0);
        IReplayTimeline timeline = viewers.TimelineFor(1);
        Assert.True(timeline.Seek(1.85));
        timeline.SetSpeed(1);
        var dvr = (DemoPlayback)viewers.PrivateSourceFor(1)!;
        dvr.Interpolate = false;
        Drain(dvr);
        buffer.Trim(6, long.MaxValue);
        Assert.Equal(2, dvr.MinPlayhead);
        viewers.Tick(0.2); // now past 2 s, even though the old next frame (1.9 s) was evicted
        viewers.Tick(0.25);
        Assert.Equal(2.3, timeline.Time, 6);
        AssertSameSet(SceneAt(23, 81), Sample(dvr));
        Assert.Equal(1, CountMarkers(Drain(dvr)));
    }

    [Fact]
    public void Attached_Viewers_Are_Told_About_Holds_And_Catchup_Without_Pausing_Dvr()
    {
        var rig = new Rig(delay: 1);
        rig.Run(5);
        IReplayTimeline live = rig.Viewers.TimelineFor(1);
        IReplayTimeline dvr = rig.Viewers.TimelineFor(2);
        Assert.True(dvr.Seek(1));
        dvr.SetSpeed(0.5f);
        rig.Clock.Delay = 3;
        rig.Run(1);
        Assert.True(rig.Viewers.TryGetTimelineState(1, 0, out var holding));
        Assert.True(holding.Paused && !holding.Detached);
        Assert.False(live.Paused);
        Assert.True(rig.Viewers.MatchClockFrozen);
        Assert.True(rig.Viewers.TryGetTimelineState(2, 0, out var privateState));
        Assert.True(privateState.Detached && !privateState.Paused);
        Assert.Equal(0.5f, privateState.Speed);
        Assert.Equal(1.5, dvr.Time, 4);

        rig.Clock.CatchupRate = 1.25;
        rig.Clock.Delay = 0;
        rig.Run(0.5);
        Assert.True(rig.Viewers.TryGetTimelineState(1, 0, out var catchingUp));
        Assert.False(catchingUp.Paused || live.Paused || rig.Viewers.MatchClockFrozen);
        Assert.Equal(1.25f, catchingUp.Speed);
        Assert.Equal(live.Speed, catchingUp.Speed);
    }

    [Fact]
    public void Pause_Before_The_Delay_Has_Elapsed_Is_Refused_With_A_Reason()
    {
        var rig = new Rig(delay: 30);
        rig.Run(1.0);
        rig.Viewers.TimelineFor(1).Paused = true;
        Assert.False(rig.Viewers.IsDetached(1));
        Assert.Contains("delay", rig.Viewers.LastRefusal(1));
    }
}
