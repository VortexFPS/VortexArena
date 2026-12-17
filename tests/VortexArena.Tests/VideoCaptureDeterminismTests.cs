using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Net;
using VortexArena.Net.Capture;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T65] Bit-identical capture (video-capture.md §11.7), checked headless with <see cref="CaptureDeterminismHarness"/>,
/// plus the integration review's gaps: the capture's playhead refusals and the bookmark jump, both through the code the
/// console runs (<see cref="CapturePlayheadGuard"/>, <see cref="DemoBookmarkJump"/>), and the drive plan's new gates
/// (pinned seek frame, asset settling, presentation clock).
/// </summary>
public sealed class VideoCaptureDeterminismTests
{
    private static readonly byte[] Demo = CaptureDeterminismHarness.RecordDemo();

    private static CaptureDeterminismHarness.Result Run(CaptureDeterminismHarness.Options o) => CaptureDeterminismHarness.Run(Demo, o);

    // ---------------------------------------------------------------------------------------------
    //  The harness
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Two_Renders_Of_One_Clip_Hash_Identically()
    {
        var a = Run(new());
        var b = Run(new());
        Assert.Equal(CapturePhase.Done, a.Plan.Phase);
        Assert.Equal(90, a.FrameHashes.Count); // 1.5 s at 60 fps
        Assert.Equal(a.FrameHashes, b.FrameHashes);
        // The clip is not trivially static: it plays, spawns effects, plays sounds, and the seek cleared transients.
        Assert.True(a.FrameHashes.Distinct().Count() > 80);
        Assert.True(a.EffectsSpawnedInClip > 5);
        Assert.True(a.SoundsInClip > 3);
        Assert.True(a.ClearsApplied >= 1);
    }

    [Fact]
    public void Load_Time_Warmup_Length_And_Prior_Playback_Do_Not_Change_A_Frame()
    {
        var baseline = Run(new());
        var cases = new[]
        {
            new CaptureDeterminismHarness.Options { NotReadyFrames = 13 },                       // slower load
            new CaptureDeterminismHarness.Options { WarmupFrames = 37 },                         // warm-up not a phase multiple
            new CaptureDeterminismHarness.Options { WarmupFrames = 61, NotReadyFrames = 29 },
            new CaptureDeterminismHarness.Options { PreJunkSeconds = 6.321 },                     // the replay had played past the clip
            new CaptureDeterminismHarness.Options { PreJunkSeconds = 2.0, NotReadyFrames = 4 },   // effects live before the seek
            new CaptureDeterminismHarness.Options { AssetBusyFrames = 70 },                       // streaming finished late
        };
        foreach (var o in cases)
        {
            var r = Run(o);
            Assert.Equal(baseline.SeekDriveFrame, r.SeekDriveFrame); // the pinned frame held
            Assert.False(r.Plan.SeekLate);
            Assert.Equal(baseline.FrameHashes, r.FrameHashes);
        }
    }

    [Fact]
    public void Warmup_Length_Differs_Without_A_Pin_The_Playhead_Still_Repeats_But_The_World_Clock_Does_Not()
    {
        // Why the seek frame is pinned: without it a longer warm-up seeks later, and the replay world's clock (it
        // ticks from the first frame) stands elsewhere at the seek, so world-clock visuals would differ.
        var a = Run(new() { SeekNotBeforeFrame = 0, WarmupFrames = 10 });
        var b = Run(new() { SeekNotBeforeFrame = 0, WarmupFrames = 37 });
        Assert.NotEqual(a.SeekDriveFrame, b.SeekDriveFrame);
        Assert.Equal(0, a.SeekDriveFrame % a.Plan.PhasePeriod);
        Assert.Equal(0, b.SeekDriveFrame % b.Plan.PhasePeriod);
        Assert.NotEqual(a.FrameHashes, b.FrameHashes);
    }

    [Fact]
    public void A_Replay_Ready_Too_Late_For_The_Pin_Is_Flagged()
    {
        var r = Run(new() { NotReadyFrames = 200 }); // past the harness's 120-frame pin
        Assert.Equal(CapturePhase.Done, r.Plan.Phase);
        Assert.True(r.Plan.SeekLate);
        Assert.True(r.SeekDriveFrame > 120);
    }

    [Fact]
    public void Unseeded_Visuals_Are_Caught_By_The_Harness()
    {
        // The negative control: with the old unseeded randomness two renders differ, so the equality above is not
        // vacuous.
        var a = Run(new() { Seeded = false });
        var b = Run(new() { Seeded = false });
        Assert.NotEqual(a.FrameHashes, b.FrameHashes);
    }

    [Fact]
    public void Different_Clips_Hash_Differently()
    {
        var a = Run(new());
        var b = Run(new() { Start = 4.5, End = 6.0 });
        Assert.Equal(a.FrameHashes.Count, b.FrameHashes.Count);
        Assert.NotEqual(a.FrameHashes, b.FrameHashes);
    }

    // ---------------------------------------------------------------------------------------------
    //  Drive plan gates
    // ---------------------------------------------------------------------------------------------

    private sealed class StillTimeline : ICaptureTimeline
    {
        public double Time { get; set; }
        public double Duration => 600;
        public bool Paused { get; set; }
        public bool Seek(double seconds) { Time = seconds; return true; }
        public void SetSpeed(float speed) => Paused = false;
        public void AdvanceTo(double seconds) { if (seconds > Time) Time = seconds; }
    }

    [Fact]
    public void Pinned_Seek_Frame_Is_Whole_Phase_Periods_And_Ignores_The_Warmup()
    {
        int frame = CaptureDrivePlan.PinnedSeekFrame(60, 1.0 / 72);
        Assert.Equal(CaptureDrivePlan.PinnedSeekSeconds * 60, frame);
        Assert.Equal(0, CaptureDrivePlan.PinnedSeekFrame(24, 1.0 / 72) % FixedStepClock.TickPhasePeriod(24, 1.0 / 72));

        long SeekFrame(int warmup, int notReady)
        {
            var plan = new CaptureDrivePlan(new CaptureTimeRange(10, 11), 60, warmup, 0.5, 1.0 / 72, frame);
            var tl = new StillTimeline();
            for (int f = 0; f < 20_000 && plan.SeekDriveFrame < 0; f++)
                plan.Step(tl, f >= notReady);
            return plan.SeekDriveFrame;
        }
        Assert.Equal(frame, SeekFrame(90, 0));
        Assert.Equal(frame, SeekFrame(7, 500));
        Assert.Equal(frame, SeekFrame(600, 1000));
    }

    [Fact]
    public void The_Seek_Waits_For_Assets_Then_Gives_Up_And_Says_So()
    {
        var plan = new CaptureDrivePlan(new CaptureTimeRange(10, 11), 30, 5, 0, 1.0 / 72);
        var tl = new StillTimeline();
        for (int f = 0; f < 200; f++)
            plan.Step(tl, true, assetsSettled: false);
        Assert.Equal(CapturePhase.Warmup, plan.Phase); // still waiting
        for (int f = 0; f < CaptureDrivePlan.MaxAssetWaitSeconds * 30 && plan.SeekDriveFrame < 0; f++)
            plan.Step(tl, true, assetsSettled: false);
        Assert.Equal(CapturePhase.Settle, plan.Phase);
        Assert.True(plan.AssetsUnsettledAtSeek);

        var settled = new CaptureDrivePlan(new CaptureTimeRange(10, 11), 30, 5, 0, 1.0 / 72);
        for (int f = 0; f < 100 && settled.SeekDriveFrame < 0; f++)
            settled.Step(tl, true, assetsSettled: f >= 40);
        Assert.InRange(settled.SeekDriveFrame, 40, 45); // the next aligned frame once settled
        Assert.False(settled.AssetsUnsettledAtSeek);
    }

    [Fact]
    public void Presentation_Clock_Restarts_At_A_Fixed_Instant_On_The_Seek()
    {
        List<double> ClockAfterSeek(int notReady, int warmup)
        {
            var plan = new CaptureDrivePlan(new CaptureTimeRange(10, 11), 60, warmup, 0.5, 1.0 / 72);
            var tl = new StillTimeline();
            var clocks = new List<double>();
            double last = -1;
            for (int f = 0; f < 10_000 && !plan.QuitThisStep; f++)
            {
                plan.Step(tl, f >= notReady);
                Assert.True(plan.PresentationSeconds >= last); // monotonic, across the seek too
                last = plan.PresentationSeconds;
                if (plan.SeekDriveFrame >= 0)
                    clocks.Add(plan.PresentationSeconds);
            }
            return clocks;
        }
        List<double> a = ClockAfterSeek(0, 10), b = ClockAfterSeek(77, 31);
        Assert.Equal(a, b);
        Assert.Equal(CaptureDrivePlan.PresentationClockAtSeek, a[0]);
        Assert.Equal(CaptureDrivePlan.PresentationClockAtSeek + 100 / 60.0, a[100]); // a product, not a sum
    }

    [Fact]
    public void Watchdog_Backstop_Covers_The_Pin_And_The_Asset_Wait()
    {
        double limit = CaptureWatchdog.ChildWallLimitSeconds(new CaptureTimeRange(10, 20), 60, 90, 1);
        double frames = (CaptureDrivePlan.PinnedSeekSeconds + CaptureDrivePlan.MaxAssetWaitSeconds) * 60;
        Assert.True(limit > frames * CaptureWatchdog.SecondsPerFrameBudget);
    }

    // ---------------------------------------------------------------------------------------------
    //  CaptureOwnsPlayhead: the refusals, through the console's own runner
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Guard_Refuses_Exactly_The_Playhead_Commands()
    {
        foreach ((string name, _) in ReplayTimelineCommands.All)
            Assert.Equal(name is not ("demo_at" or "demo_at_clear"), CapturePlayheadGuard.Guards(name));
        Assert.True(CapturePlayheadGuard.Guards("playdemo"));
        Assert.True(CapturePlayheadGuard.Guards("capture"));
        Assert.True(CapturePlayheadGuard.Guards("demo_bookmark_next"));
        Assert.True(CapturePlayheadGuard.Guards("demo_bookmark_prev"));
        Assert.False(CapturePlayheadGuard.Guards("demo_markers"));
        Assert.False(CapturePlayheadGuard.Guards("demo_bind"));
        Assert.False(CapturePlayheadGuard.Guards("say"));

        var printed = new List<string>();
        Assert.False(CapturePlayheadGuard.Refuse(false, "demo_seek", printed.Add)); // not capturing: no refusal
        Assert.Empty(printed);
        Assert.True(CapturePlayheadGuard.Refuse(true, "demo_seek", printed.Add));
        Assert.Equal(new[] { CapturePlayheadGuard.Refusal }, printed);
    }

    /// <summary>NetGame's registration loop for the replay time commands, verbatim in shape: guard, then the shared
    /// runner (NetGame.Replay.cs RegisterReplayTimeCommands).</summary>
    private static void Console(string line, bool capturing, IReplayTimeline timeline, ReplayTriggerSchedule triggers, List<string> print)
    {
        string[] argv = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string tail(int first) => string.Join(' ', argv.Skip(first));
        if (CapturePlayheadGuard.Refuse(capturing, argv[0], print.Add))
            return;
        Assert.True(ReplayTimelineCommands.Run(argv, tail, timeline, triggers, print.Add));
    }

    private static readonly string[] PlayheadLines =
    {
        "demo_seek 1", "demo_seek -3", "demo_speed 2", "demo_speed -1", "demo_pause", "demo_step 5", "demo_step -2",
        "demo_faster", "demo_slower", "demo_time",
    };

    [Fact]
    public void Refused_Commands_Mid_Capture_Leave_The_Clip_Untouched()
    {
        List<(double, float)> Capture(bool interfere, bool capturing)
        {
            using var pb = new DemoPlayback(new MemoryStream(Demo));
            var tl = new DemoCaptureTimeline(pb);
            var plan = new CaptureDrivePlan(new CaptureTimeRange(2.0, 3.0), 60, 5, 0.5, pb.TickSeconds);
            var triggers = new ReplayTriggerSchedule();
            var into = new Dictionary<int, NetEntityState>();
            var frames = new List<(double, float)>();
            var printed = new List<string>();
            for (int f = 0; f < 10_000 && !plan.QuitThisStep; f++)
            {
                plan.Step(tl, true);
                if (interfere && plan.WindowIndex is 5 or 30)
                    foreach (string line in PlayheadLines.Append("demo_at 2.5 demo_seek 0").Append("demo_at_clear 9"))
                        Console(line, capturing, pb, triggers, printed);
                if (plan.WindowIndex < 0)
                    continue;
                into.Clear();
                pb.CopyEntities(into, 0f);
                frames.Add((pb.Time, into[DemoPlayback.RemapId(1)].Origin.X));
            }
            if (interfere && capturing)
            {
                // Every playhead line refused, the trigger edits allowed (they never fire in a render child).
                Assert.Equal(PlayheadLines.Length * 2, printed.Count(p => p == CapturePlayheadGuard.Refusal));
                Assert.Equal(2, triggers.Count); // demo_at ran twice; demo_at_clear 9 matched nothing
                Assert.Equal(CapturePhase.Done, plan.Phase);
            }
            return frames;
        }

        var clean = Capture(interfere: false, capturing: true);
        var guarded = Capture(interfere: true, capturing: true);
        Assert.Equal(60, clean.Count);
        Assert.Equal(clean, guarded);
        // The control: unguarded, the same lines change what the clip shows (or fail it).
        Assert.NotEqual(clean, Capture(interfere: true, capturing: false));
    }

    // ---------------------------------------------------------------------------------------------
    //  JumpToMarker: DemoBookmarkJump over a real v3 demo
    // ---------------------------------------------------------------------------------------------

    /// <summary>60 s: a kill at 10 s, user bookmarks at 20 s ("nice") and 40 s, recorded mid-match (T0 = 10 s).</summary>
    private static byte[] MarkedDemo()
    {
        var header = new DemoHeaderInfo { BuildParity = 7, TickRate = 72f, MapName = "catharsis", Gametype = "dm" };
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, header, 2f, leaveOpen: true);
        for (int t = 0; t <= 72 * 60; t++)
        {
            rec.RecordTick(10f + t / 72f, new Dictionary<int, NetEntityState>
            {
                [1] = new() { EntNum = 1, Kind = NetEntityKind.Player, ModelIndex = 3, Origin = new Vector3(t, 0, 16), Health = 100 },
            });
            if (t == 720) rec.AddMarker(DemoMarkerKind.Kill, "A fragged B", authorNetId: 9);
            if (t == 1440) rec.AddMarker(DemoMarkerKind.UserBookmark, "nice", authorNetId: 2);
            if (t == 2880) rec.AddMarker(DemoMarkerKind.UserBookmark, "", authorNetId: 2);
        }
        rec.Stop();
        return ms.ToArray();
    }

    private static List<ReplayDiscontinuity> Discontinuities(DemoPlayback pb)
    {
        var list = new List<ReplayDiscontinuity>();
        foreach (DemoEventPacket e in pb.PendingEvents)
            if (ReplayDiscontinuityWire.Decode(e.Data) is { } m)
                list.Add(m.Discontinuity);
        pb.ClearPendingEvents();
        return list;
    }

    [Fact]
    public void Bookmark_Jump_Seeks_To_The_Window_Start_And_Raises_A_Seek()
    {
        using var pb = new DemoPlayback(new MemoryStream(MarkedDemo()));
        double nice = pb.MarkerSeconds(pb.Markers.Single(m => m.Label == "nice"));
        double second = pb.MarkerSeconds(pb.Markers.Last());
        Assert.Equal(20.0, nice, 2);

        string reply = DemoBookmarkJump.Jump(pb, +1, all: false, defaultPreSeconds: 10);
        Assert.Equal(nice - 10, pb.Time, 9);
        Assert.StartsWith("demo at ", reply);
        var d = Assert.Single(Discontinuities(pb));
        Assert.Equal(ReplayDiscontinuityKind.Seek, d.Kind);
        Assert.Equal((float)(nice - 10), (float)d.ToSeconds); // the wire carries a float

        // From inside the first window, next goes to the second mark (not back to the one we are before).
        DemoBookmarkJump.Jump(pb, +1, all: false, defaultPreSeconds: 10);
        Assert.Equal(second - 10, pb.Time, 9);
        Assert.Equal("no later bookmark", DemoBookmarkJump.Jump(pb, +1, all: false, defaultPreSeconds: 10));
        Assert.Empty(Discontinuities(pb).Where(x => x.Kind == ReplayDiscontinuityKind.Seek).Skip(1));

        // Previous goes back to the first; with `all` the kill counts too.
        DemoBookmarkJump.Jump(pb, -1, all: false, defaultPreSeconds: 10);
        Assert.Equal(nice - 10, pb.Time, 9);
        pb.Seek(0);
        DemoBookmarkJump.Jump(pb, +1, all: true, defaultPreSeconds: 4);
        Assert.Equal(pb.MarkerSeconds(pb.Markers.First(m => m.Kind == DemoMarkerKind.Kill)) - 4, pb.Time, 9);
    }

    [Fact]
    public void Bookmark_Jump_Clamps_At_The_Start_And_Reports_Nothing_Earlier()
    {
        using var pb = new DemoPlayback(new MemoryStream(MarkedDemo()));
        DemoBookmarkJump.Jump(pb, +1, all: false, defaultPreSeconds: 300); // a pre longer than the demo so far
        Assert.Equal(0.0, pb.Time);
        Assert.Equal("no earlier bookmark", DemoBookmarkJump.Jump(pb, -1, all: false, defaultPreSeconds: 10));
    }

    [Fact]
    public void Bookmark_Jump_Is_Refused_In_A_Render_Child_Before_It_Moves_Anything()
    {
        // NetGame's JumpToMarker runs the guard first, then DemoBookmarkJump.
        using var pb = new DemoPlayback(new MemoryStream(MarkedDemo()));
        var printed = new List<string>();
        bool refused = CapturePlayheadGuard.Refuse(true, "demo_bookmark_next", printed.Add);
        if (!refused)
            DemoBookmarkJump.Jump(pb, +1, false, 10);
        Assert.True(refused);
        Assert.Equal(0.0, pb.Time);
        Assert.Empty(Discontinuities(pb));
    }
}
