using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VortexArena.Net;
using VortexArena.Net.Capture;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Cross-branch seams on feature-demo-merge: format v3's replay state (loop rebuild, recorded chat, the match clock)
/// driven by the two other consumers of the playhead: legacy-timeline's shared, timeline-agnostic demo_* commands
/// (<see cref="ReplayTimelineCommands"/> over <see cref="IReplayTimeline"/>) and video-capture's fixed-step drive
/// (<see cref="CaptureDrivePlan"/> over <see cref="DemoCaptureTimeline"/>).
/// </summary>
public partial class DemoFormatV3Tests
{
    private static List<string> RunTimelineCommand(IReplayTimeline timeline, params string[] argv)
    {
        var printed = new List<string>();
        Assert.True(ReplayTimelineCommands.Run(argv, first => ReplayTimelineCommands.JoinTail(argv, first), timeline,
            new ReplayTriggerSchedule(), printed.Add));
        return printed;
    }

    [Fact]
    public void Shared_Timeline_Commands_Reach_The_V3_Loop_And_Chat_Rebuild()
    {
        using MemoryStream ms = Record(300, (t, rec) =>
        {
            if (t >= 50) rec.RecordEventPacket(SoundBundle(ArcLoop(1)), reliable: false);
            if (t == 100) rec.RecordEventPacket(DemoEventIndex.EncodeChat("Alice^7: hi"), reliable: true);
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        IReplayTimeline timeline = pb; // what the command layer sees: no DemoPlayback API

        var kinds = new List<ReplayDiscontinuityKind>();
        timeline.Discontinuity += d => kinds.Add(d.Kind);

        RunTimelineCommand(timeline, "demo_seek", "2"); // tick 144: the loop runs, the chat line is 0.6 s old
        Assert.Equal(ReplayDiscontinuityKind.Seek, Assert.Single(kinds));
        ReplayDiscontinuityMarker seek = LastMarker(pb);
        Assert.Equal(DemoPlayback.RemapId(1), Assert.Single(LoopRecords(seek)).SourceNetId);
        Assert.Single(seek.Rebuild, r => r.Packet[0] == DemoEventIndex.ControlReplayChat);

        RunTimelineCommand(timeline, "demo_step", "-3"); // a backward step rebuilds like a seek
        Assert.Equal(ReplayDiscontinuityKind.Step, kinds[^1]);
        ReplayDiscontinuityMarker step = LastMarker(pb);
        Assert.Single(LoopRecords(step));
        Assert.Single(step.Rebuild, r => r.Packet[0] == DemoEventIndex.ControlReplayChat);

        // Paused by the step: the loop the rebuild restarted is held, not aged out on real time.
        Assert.True(timeline.Paused);
        Assert.Equal(0f, pb.LoopKeepaliveScale);
        Assert.True(pb.MatchClockFrozen);
        RunTimelineCommand(timeline, "demo_pause"); // resume
        Assert.Equal(1f, pb.LoopKeepaliveScale);
        Assert.False(pb.MatchClockFrozen);
    }

    [Fact]
    public void Bookmark_Seek_Goes_Through_The_Same_Discontinuity_Path()
    {
        using MemoryStream ms = Record(300, (t, rec) =>
        {
            if (t >= 50) rec.RecordEventPacket(SoundBundle(ArcLoop(1)), reliable: false);
            if (t == 200) rec.AddMarker(DemoMarkerKind.UserBookmark, "here", authorNetId: 2);
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        var kinds = new List<ReplayDiscontinuityKind>();
        ((IReplayTimeline)pb).Discontinuity += d => kinds.Add(d.Kind);

        DemoMarker mark = Assert.Single(pb.Markers);
        double? target = DemoMarkerNavigation.Target(new[] { (pb.MarkerSeconds(mark), 1.0) }, pb.Time, +1);
        Assert.NotNull(target);
        Assert.True(((IReplayTimeline)pb).Seek(target!.Value));
        Assert.Equal(ReplayDiscontinuityKind.Seek, Assert.Single(kinds));
        Assert.Single(LoopRecords(LastMarker(pb)));
    }

    /// <summary>
    /// What the render child does each Movie Maker frame (fixed host delta), Godot-free: the capture drive moves the
    /// playhead, the replay server samples entities at its own world clock (which sets the recorded → replay clock
    /// offset) and the match-clock gate decides what to send.
    /// </summary>
    private static List<(CapturePhase Phase, double Playhead, float KeepaliveScale, bool Frozen, float World, byte[]? Clock)>
        CaptureFrames(byte[] demo, int notReady, double preJunk)
    {
        const int fps = 60;
        using var pb = new DemoPlayback(new MemoryStream(demo));
        pb.Advance(preJunk);
        var gate = new ReplayMatchClockGate();
        var tl = new DemoCaptureTimeline(pb);
        var plan = new CaptureDrivePlan(new CaptureTimeRange(2.0, 3.0), fps, 5, 0.5, pb.TickSeconds);
        var frames = new List<(CapturePhase, double, float, bool, float, byte[]?)>();
        var into = new Dictionary<int, NetEntityState>();
        float world = 500f;
        for (int f = 0; f < 10_000 && !plan.QuitThisStep; f++)
        {
            world += 1f / fps;
            plan.Step(tl, f >= notReady);
            pb.CopyEntities(into, world);
            byte[]? clock = pb.RebasedMatchState() is { } rebased ? gate.Next(rebased, world, pb.MatchClockFrozen) : null;
            frames.Add((plan.Phase, pb.Time, pb.LoopKeepaliveScale, pb.MatchClockFrozen, world, clock));
        }
        Assert.Equal(CapturePhase.Done, plan.Phase);
        return frames;
    }

    [Theory]
    [InlineData(6f, 0.25f)]
    [InlineData(33f, 0.05f)]
    public void Zero_Start_Clock_Follows_The_Picture_Not_The_Host(float world, double frame)
    {
        using var ms = Record(220, (t, rec) =>
        {
            if (t == 0) rec.RecordState(DemoStateChannel.MatchState, MatchStatePacket(0f));
        });
        using var pb = new DemoPlayback(ms);
        var entities = new Dictionary<int, NetEntityState>();
        foreach (double time in new[] { 2d, 2d + frame, 2d + frame * 2, 0.995, 1.005 })
        {
            // The host stamp can repeat when the renderer outruns its ticks.
            Assert.True(pb.Seek(time));
            pb.CopyEntities(entities, world);
            double elapsed = world - DemoStateIndex.MatchStateGameStart(pb.RebasedMatchState()!);
            Assert.Equal(T0 + time, elapsed, 4);
        }
    }

    [Fact]
    public void Paused_Seek_Updates_The_Visible_Second_Immediately_Even_When_Rebased_Start_Is_Zero()
    {
        var gate = new ReplayMatchClockGate();
        Assert.Equal(-0.25f, SentStart(gate.Next(MatchStatePacket(0f), 5.25f, frozen: true)));
        Assert.Equal(1.75f, SentStart(gate.Next(MatchStatePacket(2f), 5.25f, frozen: true)));
    }

    [Fact]
    public void Capture_Drive_Holds_Loops_And_The_Clock_While_Held_And_Runs_Them_At_1x_In_The_Clip()
    {
        byte[] match = MatchStatePacket(TimeOf(0) - 30f); // the match had run 30 s when the recording started
        byte[] demo;
        using (MemoryStream ms = Record(72 * 6, (t, rec) =>
               {
                   rec.RecordState(DemoStateChannel.MatchState, match);
                   if (t >= 72) rec.RecordEventPacket(SoundBundle(ArcLoop(1)), reliable: false);
               }))
            demo = ms.ToArray();

        var frames = CaptureFrames(demo, notReady: 3, preJunk: 0.0);

        foreach (var f in frames)
        {
            if (f.Phase is CapturePhase.Preroll or CapturePhase.Window)
            {
                Assert.Equal(1f, f.KeepaliveScale); // recorded keepalives arrive at 1x: loops age at 1x
                Assert.False(f.Frozen);
            }
            else if (f.Phase is CapturePhase.WaitingForReplay or CapturePhase.Warmup or CapturePhase.Settle)
            {
                Assert.Equal(0f, f.KeepaliveScale); // held: the loops the capture's seek restarted stay alive
                Assert.True(f.Frozen);
            }
        }

        // The first frame that plays sends the clock at once (frozen -> running), before any clip frame.
        int firstPlaying = frames.FindIndex(f => f.Phase == CapturePhase.Preroll);
        Assert.True(firstPlaying > 0);
        Assert.NotNull(frames[firstPlaying].Clock);

        // Through the clip the viewer's timer (world − last sent game start) shows the recorded match time within a
        // tick: 30 s before the recording plus the playhead.
        byte[]? last = null;
        int checkedFrames = 0;
        foreach (var f in frames)
        {
            if (f.Clock is not null)
                last = f.Clock;
            if (f.Phase != CapturePhase.Window || last is null)
                continue;
            double shown = f.World - DemoStateIndex.MatchStateGameStart(last);
            Assert.InRange(shown - (30.0 + f.Playhead), -1.5 * TickDt, 1.5 * TickDt);
            checkedFrames++;
        }
        Assert.True(checkedFrames >= 59, $"only {checkedFrames} clip frames checked");
    }

    [Fact]
    public void Capture_Of_A_V3_Demo_Repeats_Its_Clock_Packets_Byte_For_Byte()
    {
        byte[] match = MatchStatePacket(TimeOf(0) - 30f);
        byte[] demo;
        using (MemoryStream ms = Record(72 * 6, (t, rec) => rec.RecordState(DemoStateChannel.MatchState, match)))
            demo = ms.ToArray();

        var a = CaptureFrames(demo, notReady: 3, preJunk: 0.0);
        var b = CaptureFrames(demo, notReady: 3, preJunk: 0.0);
        Assert.Equal(a.Count, b.Count);
        for (int i = 0; i < a.Count; i++)
        {
            Assert.Equal(a[i].Playhead, b[i].Playhead);
            Assert.Equal(a[i].Clock, b[i].Clock);
        }

        // Whatever the replay did before the capture took the playhead, the clip's frames sample the same instants.
        var c = CaptureFrames(demo, notReady: 11, preJunk: 1.234);
        Assert.Equal(a.Where(f => f.Phase == CapturePhase.Window).Select(f => f.Playhead),
                     c.Where(f => f.Phase == CapturePhase.Window).Select(f => f.Playhead));
    }
}
