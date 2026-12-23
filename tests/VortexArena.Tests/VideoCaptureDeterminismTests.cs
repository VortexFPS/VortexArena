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
/// plus the integration review's gaps: the capture's playhead refusals and the bookmark jump, both through the calls
/// NetGame's registrations make (<see cref="CapturePlayheadGuard.RunTimelineCommand"/>,
/// <see cref="DemoBookmarkJump.RunCommand"/>; CaptureDeterminismAuditTests checks the registrations call them), and the
/// drive plan's gates (pinned seek frame, asset settling, rehearsal, presentation and shader clocks).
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
        Assert.True(a.MaxLiveParticlesInClip > 20); // the shipped particle sim ran, on its worker
    }

    [Fact]
    public void The_Particle_Worker_Schedule_Does_Not_Change_A_Frame()
    {
        // The seek's reseed lands while last frame's particle run is still on the worker (the race the private
        // generator in VisualParticleRng exists for); a random spin on the worker moves where it finishes.
        var baseline = Run(new());
        Assert.True(baseline.ReseedsDuringWorkerRun > 0);
        foreach (int seed in new[] { 1, 2, 3 })
            Assert.Equal(baseline.FrameHashes, Run(new() { WorkerJitterSeed = seed }).FrameHashes);
    }

    [Fact]
    public void Different_Warmup_Lengths_Render_The_Same_Clip()
    {
        // The integration review's case, on its own: only --capture-warmup differs.
        var baseline = Run(new() { WarmupFrames = 10 });
        foreach (int warmup in new[] { 0, 1, 23, 59, 90 })
        {
            var r = Run(new() { WarmupFrames = warmup });
            Assert.Equal(baseline.SeekDriveFrame, r.SeekDriveFrame);
            Assert.Equal(baseline.FrameHashes, r.FrameHashes);
        }
    }

    [Fact]
    public void A_Model_First_Shown_In_The_Clip_Lands_On_A_Machine_Chosen_Frame_Unless_Rehearsed()
    {
        // Entity 3 first appears inside the clip. A load that takes the machine's time (streaming, pipeline
        // compilation: 3 frames here, 9 on a slower machine) shows a placeholder for a different number of clip
        // frames. A rehearsal plays the clip once before the seek, so the model is loaded before the clip starts.
        var fast = Run(new() { ModelLoadFrames = 3 });
        var slow = Run(new() { ModelLoadFrames = 9 });
        Assert.NotEqual(fast.FrameHashes, slow.FrameHashes);

        var fastRehearsed = Run(new() { ModelLoadFrames = 3, Rehearse = true });
        var slowRehearsed = Run(new() { ModelLoadFrames = 9, Rehearse = true, NotReadyFrames = 17 });
        Assert.True(fastRehearsed.Plan.Rehearsed);
        Assert.False(slowRehearsed.Plan.SeekLate);
        Assert.Equal(fastRehearsed.FrameHashes, slowRehearsed.FrameHashes);
        // ... and equal to a render where the model was simply always there (nothing was left to load mid-clip).
        Assert.Equal(Run(new() { ModelLoadFrames = 0, Rehearse = true }).FrameHashes, fastRehearsed.FrameHashes);
    }

    [Fact]
    public void Rehearsed_Renders_Repeat_Whatever_Came_Before()
    {
        // A rehearsed render seeks on a later pin (the rehearsal's length is added), so its world clock at the seek
        // differs from an unrehearsed render's: each mode repeats itself, the two are not the same picture.
        var baseline = Run(new() { Rehearse = true });
        Assert.True(baseline.Plan.Rehearsed);
        foreach (var o in new CaptureDeterminismHarness.Options[]
                 {
                     new() { Rehearse = true, WarmupFrames = 41 },
                     new() { Rehearse = true, PreJunkSeconds = 6.321, NotReadyFrames = 9 },
                     new() { Rehearse = true, AssetBusyFrames = 70, WorkerJitterSeed = 5 },
                 })
        {
            var r = Run(o);
            Assert.Equal(baseline.SeekDriveFrame, r.SeekDriveFrame);
            Assert.True(baseline.FrameHashes.SequenceEqual(r.FrameHashes), $"{o} renders a different clip");
        }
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
            Assert.True(baseline.FrameHashes.SequenceEqual(r.FrameHashes), $"{o} renders a different clip");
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
    public void Watchdog_Backstop_Covers_The_Waits_At_The_Held_Frame_Budget_Not_Hours_More()
    {
        var window = new CaptureTimeRange(10, 20);
        double limit = CaptureWatchdog.ChildWallLimitSeconds(window, 60, 90, 1);
        double held = (CaptureDrivePlan.PinnedSeekSeconds + CaptureDrivePlan.MaxAssetWaitSeconds) * 60.0;
        Assert.True(limit > held * CaptureWatchdog.HeldFrameSecondsBudget);
        // The waits used to be budgeted like rendered frames: 9000 × 2 s = 5 extra hours for a 10 s clip.
        Assert.True(limit < held * CaptureWatchdog.SecondsPerFrameBudget);
        Assert.True(limit < 2 * 3600);
        // A rehearsal is rendered frames, budgeted as such.
        double rehearsed = CaptureWatchdog.ChildWallLimitSeconds(window, 60, 90, 1, rehearse: true);
        Assert.Equal(CaptureDrivePlan.RehearsalFrames(window, 60, 1) * CaptureWatchdog.SecondsPerFrameBudget, rehearsed - limit, 6);
    }

    [Fact]
    public void Silence_Watchdog_Fires_Only_After_Several_Missed_Heartbeats()
    {
        Assert.True(CaptureWatchdog.SilenceLimitSeconds >= 3 * CaptureWatchdog.HeartbeatSeconds);
        Assert.False(CaptureWatchdog.IsSilent(100, 100 - CaptureWatchdog.HeartbeatSeconds * 2));
        Assert.False(CaptureWatchdog.IsSilent(CaptureWatchdog.SilenceLimitSeconds, 0));
        Assert.True(CaptureWatchdog.IsSilent(CaptureWatchdog.SilenceLimitSeconds + 1, 0));
    }

    // ---------------------------------------------------------------------------------------------
    //  Rehearsal and the shader clock
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Rehearsal_Plays_The_Clip_Once_Then_Seeks_On_The_Moved_Pin()
    {
        var window = new CaptureTimeRange(10, 11);
        long rehearsal = CaptureDrivePlan.RehearsalFrames(window, 60, 0.5);
        Assert.Equal(2 + 30 + 60, rehearsal);
        int pin = CaptureDrivePlan.PinnedSeekFrame(60, 1.0 / 72, rehearsal);
        Assert.True(pin >= CaptureDrivePlan.PinnedSeekFrame(60, 1.0 / 72) + rehearsal);
        Assert.Equal(0, pin % FixedStepClock.TickPhasePeriod(60, 1.0 / 72));

        var plan = new CaptureDrivePlan(window, 60, 5, 0.5, 1.0 / 72, pin, rehearse: true);
        var tl = new StillTimeline();
        var rehearsedTimes = new List<double>();
        int starts = 0;
        for (int f = 0; f < 20_000 && plan.SeekDriveFrame < 0; f++)
        {
            plan.Step(tl, true);
            starts += plan.RehearsalStartedThisStep ? 1 : 0;
            Assert.Equal(-1, plan.WindowIndex); // nothing of the rehearsal is a clip frame
            if (plan.Phase == CapturePhase.Rehearsal && !plan.RehearsalStartedThisStep)
                rehearsedTimes.Add(tl.Time);
        }
        Assert.Equal(1, starts);
        Assert.True(plan.Rehearsed);
        Assert.Equal(pin, plan.SeekDriveFrame);
        Assert.False(plan.SeekLate);
        Assert.Equal(9.5, rehearsedTimes[0], 9);           // the pre-roll start
        Assert.Equal(10 + 59 / 60.0, rehearsedTimes[^1], 9); // the clip's last frame
        Assert.Equal(90, rehearsedTimes.Count);
    }

    [Fact]
    public void Rehearsal_Waits_For_What_It_Loaded_Before_Seeking()
    {
        var plan = new CaptureDrivePlan(new CaptureTimeRange(10, 11), 30, 5, 0, 1.0 / 72, 0, rehearse: true);
        var tl = new StillTimeline();
        int f = 0;
        for (; f < 5_000 && !plan.Rehearsed; f++)
            plan.Step(tl, true);
        int rehearsedAt = f;
        // The clip asked for assets during the rehearsal: the seek waits for them.
        for (; f < rehearsedAt + 50; f++)
            plan.Step(tl, true, assetsSettled: false);
        Assert.Equal(-1, plan.SeekDriveFrame);
        for (; f < rehearsedAt + 200 && plan.SeekDriveFrame < 0; f++)
            plan.Step(tl, true, assetsSettled: true);
        Assert.InRange(plan.SeekDriveFrame, rehearsedAt + 50, rehearsedAt + 50 + plan.PhasePeriod);
        Assert.False(plan.AssetsUnsettledAtSeek);
    }

    [Fact]
    public void Shader_Clock_Is_Frames_Since_The_Seek_Whatever_Came_Before()
    {
        List<double> ShaderClock(int notReady, int warmup)
        {
            var plan = new CaptureDrivePlan(new CaptureTimeRange(10, 11), 60, warmup, 0.5, 1.0 / 72);
            var tl = new StillTimeline();
            var clocks = new List<double>();
            for (int f = 0; f < 10_000 && !plan.QuitThisStep; f++)
            {
                plan.Step(tl, f >= notReady);
                if (plan.SeekDriveFrame < 0)
                    Assert.Equal(f / 60.0, plan.ShaderSeconds); // drive frames before the seek
                else
                    clocks.Add(plan.ShaderSeconds);
            }
            return clocks;
        }
        List<double> a = ShaderClock(0, 10), b = ShaderClock(77, 31);
        Assert.Equal(a, b);
        Assert.Equal(0.0, a[0]);
        Assert.Equal(100 / 60.0, a[100]); // a product, small enough for float32 shader math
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
        // [T75 x T65] The render child owns the camera too: every campath_* command and the editor are refused.
        foreach ((string name, _) in VortexArena.Net.Cinematic.CampathCommands.All)
            Assert.True(CapturePlayheadGuard.Guards(name), name);
        Assert.True(CapturePlayheadGuard.Guards("campath_edit"));

        var printed = new List<string>();
        Assert.False(CapturePlayheadGuard.Refuse(false, "demo_seek", printed.Add)); // not capturing: no refusal
        Assert.Empty(printed);
        Assert.True(CapturePlayheadGuard.Refuse(true, "demo_seek", printed.Add));
        Assert.Equal(new[] { CapturePlayheadGuard.Refusal }, printed);
    }

    /// <summary>One console line through the call NetGame's registration loop makes (RegisterReplayTimeCommands →
    /// <see cref="CapturePlayheadGuard.RunTimelineCommand"/>, with the REGISTERED name; the audit test checks the
    /// registration passes its loop variable).</summary>
    private static void Console(string line, bool capturing, IReplayTimeline timeline, ReplayTriggerSchedule triggers, List<string> print)
    {
        string[] argv = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string tail(int first) => string.Join(' ', argv.Skip(first));
        CapturePlayheadGuard.RunTimelineCommand(capturing, argv[0], argv, tail, timeline, triggers, print.Add);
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
    public void Bookmark_Commands_Are_Refused_In_A_Render_Child_Before_They_Move_Anything()
    {
        // The registered command body (NetGame.Replay.cs registers DemoBookmarkJump.Commands → RunCommand).
        using var pb = new DemoPlayback(new MemoryStream(MarkedDemo()));
        foreach ((string name, _, _) in DemoBookmarkJump.Commands)
        {
            var printed = new List<string>();
            DemoBookmarkJump.RunCommand(name, new[] { name, "all" }, captureActive: true, pb, _ => 1.0, printed.Add);
            Assert.Equal(new[] { CapturePlayheadGuard.Refusal }, printed);
        }
        Assert.Equal(0.0, pb.Time);
        Assert.Empty(Discontinuities(pb));
    }

    /// <summary>[T65 x T80] A timeline that is not the marker playback (a relay viewer's DVR), optionally refusing every
    /// seek the way the relay's DVR cap or delay does.</summary>
    private sealed class SeparateTimeline : IReplayTimeline
    {
        public double Time { get; set; } = 1.0;
        public bool RefuseSeeks;
        public readonly List<double> Seeks = new();
        public double Duration => 100;
        public float Speed => 1f;
        public bool Paused { get; set; }
        public bool EndReached => false;
        public double TickSeconds => 1.0 / 72;
        public int DiscontinuityGeneration => Seeks.Count;
        public event Action<ReplayDiscontinuity>? Discontinuity { add { } remove { } }
        public bool Seek(double seconds)
        {
            if (RefuseSeeks)
                return false;
            Seeks.Add(seconds);
            Time = seconds;
            return true;
        }
        public bool Step(int ticks) => false;
        public void SetSpeed(float speed) { }
    }

    [Fact]
    public void Bookmark_Command_On_A_Relay_Viewer_Moves_Their_Timeline_Over_The_Shared_Markers()
    {
        using var pb = new DemoPlayback(new MemoryStream(MarkedDemo()));
        double nice = pb.MarkerSeconds(pb.Markers.Single(m => m.Label == "nice"));
        var viewer = new SeparateTimeline();
        var printed = new List<string>();

        // The viewer's own timeline seeks; the marker source (the shared live playback) does not move.
        DemoBookmarkJump.RunCommand("demo_bookmark_next", new[] { "demo_bookmark_next" }, false, viewer, null, pb, _ => 10.0,
            printed.Add, seekRefusal: () => "unused");
        Assert.Equal(new[] { nice - 10 }, viewer.Seeks);
        Assert.Equal(0.0, pb.Time);
        Assert.Empty(Discontinuities(pb));
        Assert.StartsWith("demo at ", printed[^1]);

        // A seek the relay refuses prints the relay's reason, not the native "no seekable frame" line.
        viewer.Time = 1.0;
        viewer.RefuseSeeks = true;
        DemoBookmarkJump.RunCommand("demo_bookmark_next", new[] { "demo_bookmark_next" }, false, viewer, null, pb, _ => 10.0,
            printed.Add, seekRefusal: () => "too many viewers are rewound");
        Assert.Equal("too many viewers are rewound", printed[^1]);

        // No timeline for this caller (the relay's own console): its refusal line, nothing moves.
        DemoBookmarkJump.RunCommand("demo_bookmark_next", new[] { "demo_bookmark_next" }, false, null, "each viewer controls their own",
            pb, _ => 10.0, printed.Add, seekRefusal: null);
        Assert.Equal("each viewer controls their own", printed[^1]);

        // The capture guard still runs first.
        DemoBookmarkJump.RunCommand("demo_bookmark_prev", new[] { "demo_bookmark_prev" }, true, viewer, null, pb, _ => 10.0,
            printed.Add, seekRefusal: null);
        Assert.Equal(CapturePlayheadGuard.Refusal, printed[^1]);
    }

    [Fact]
    public void Timeline_Command_Routing_Guards_First_Then_Host_Only_Triggers_Then_The_Callers_Refusal()
    {
        var viewer = new SeparateTimeline();
        var triggers = new ReplayTriggerSchedule();
        var printed = new List<string>();
        void Run(string line, bool capturing, IReplayTimeline? tl, string? refusal, bool host)
        {
            string[] argv = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string tail(int first) => string.Join(' ', argv.Skip(first));
            CapturePlayheadGuard.RunTimelineCommand(capturing, argv[0], argv, tail, tl, refusal, host, triggers, printed.Add);
        }

        Run("demo_seek 30", true, viewer, null, host: false);
        Assert.Equal(CapturePlayheadGuard.Refusal, printed[^1]);
        Assert.Empty(viewer.Seeks);

        Run("demo_at 5 say hi", false, viewer, null, host: false); // a viewer may not schedule host-privileged lines
        Assert.Equal("demo_at is for the host console", printed[^1]);
        Assert.Equal(0, triggers.Count);

        Run("demo_seek 30", false, null, "only the host controls this replay's time", host: false);
        Assert.Equal("only the host controls this replay's time", printed[^1]);

        Run("demo_seek 30", false, viewer, null, host: false); // a relay viewer's own DVR
        Assert.Equal(new[] { 30.0 }, viewer.Seeks);

        Run("demo_at 5 say hi", false, null, "ignored for triggers", host: true);
        Assert.Equal(1, triggers.Count);
    }

    [Fact]
    public void Bookmark_Command_Reads_All_And_The_Pre_Cvar_And_Maps_The_Name_To_The_Direction()
    {
        using var pb = new DemoPlayback(new MemoryStream(MarkedDemo()));
        var printed = new List<string>();
        var asked = new List<string>();
        double? Cvar(string n) { asked.Add(n); return 4.0; }

        // next, `all`: the kill at 10 s counts, 4 s before it (demo_bookmark_pre from the cvar).
        DemoBookmarkJump.RunCommand("demo_bookmark_next", new[] { "demo_bookmark_next", "ALL" }, false, pb, Cvar, printed.Add);
        double kill = pb.MarkerSeconds(pb.Markers.First(m => m.Kind == DemoMarkerKind.Kill));
        Assert.Equal(kill - 4, pb.Time, 9);
        Assert.Equal(new[] { "demo_bookmark_pre" }, asked);
        Assert.StartsWith("demo at ", printed[^1]);

        // next without `all`: user marks only; the cvar unset falls back to the default pre-roll.
        DemoBookmarkJump.RunCommand("demo_bookmark_next", new[] { "demo_bookmark_next" }, false, pb, _ => null, printed.Add);
        double nice = pb.MarkerSeconds(pb.Markers.Single(m => m.Label == "nice"));
        Assert.Equal(nice - DemoBookmarkJump.DefaultPreSeconds, pb.Time, 9);

        // prev goes backwards.
        DemoBookmarkJump.RunCommand("demo_bookmark_prev", new[] { "demo_bookmark_prev", "all" }, false, pb, Cvar, printed.Add);
        Assert.Equal(kill - 4, pb.Time, 9);

        // Not playing; an unregistered name is a programming error.
        DemoBookmarkJump.RunCommand("demo_bookmark_prev", new[] { "demo_bookmark_prev" }, false, null, Cvar, printed.Add);
        Assert.Equal("not playing a demo", printed[^1]);
        Assert.Throws<ArgumentException>(() =>
            DemoBookmarkJump.RunCommand("demo_seek", new[] { "demo_seek" }, false, pb, Cvar, printed.Add));
    }
}
