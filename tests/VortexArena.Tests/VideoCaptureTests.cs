using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using VortexArena.Net.Camera;
using VortexArena.Net.Capture;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T65] Video capture, the Godot-free half (planning/specs/video-capture.md): flag and setting parsing, the
/// range/bookmark window rule (§3b, demo-replay §17.4), the fixed-step clock and the per-frame drive plan that
/// steps the replay by exact frames, the console clip queue, the cvar defaults and the camera seam. The engine
/// half (Movie Maker, the window, audio) cannot run here; see the spec's manual checklist.
/// </summary>
[Collection("CaptureScriptFactory")] // both classes set CaptureCameraSeam.ScriptDirectorFactory (a static)
public class VideoCaptureTests
{
    private static readonly string Cwd = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "va-capture-cwd"));

    private static string Demo(string name) => Path.Combine("/demos", name.EndsWith(".xgd") ? name : name + ".xgd");

    private static CaptureCommandLine Parse(params string[] args)
        => CaptureCommandLine.Parse(args, new CaptureSettings(), Demo, _ => null, Cwd);

    // ---------------------------------------------------------------------------------------------
    //  Ranges, sizes, views
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("412.5-427.5", 412.5, 427.5)]
    [InlineData("412.5,427.5", 412.5, 427.5)]
    [InlineData("6:52-7:07", 412, 427)]
    [InlineData("6:52..7:07.5", 412, 427.5)]
    [InlineData(" 0 - 15 ", 0, 15)]
    [InlineData("1:00:00-1:00:10", 3600, 3610)]
    public void Range_Parses_Every_Spelling(string text, double start, double end)
    {
        Assert.True(CaptureTimeRange.TryParse(text, out CaptureTimeRange r, out string? error), error);
        Assert.Equal(start, r.Start, 9);
        Assert.Equal(end, r.End, 9);
    }

    [Theory]
    [InlineData("")]
    [InlineData("10")]
    [InlineData("20-10")]
    [InlineData("5-5")]
    [InlineData("a-b")]
    [InlineData("nan-5")]
    [InlineData("-5-10")]
    public void Range_Refuses_Nonsense(string text)
    {
        Assert.False(CaptureTimeRange.TryParse(text, out _, out string? error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Theory]
    [InlineData("1920x1080", 1920, 1080)]
    [InlineData("1280*720", 1280, 720)]
    [InlineData("0", 0, 0)]
    [InlineData("window", 0, 0)]
    public void Size_Parses(string text, int w, int h)
    {
        Assert.True(CaptureSize.TryParse(text, out CaptureSize s, out _));
        Assert.Equal((w, h), (s.Width, s.Height));
    }

    [Theory]
    [InlineData("1920")]
    [InlineData("1920x")]
    [InlineData("8x8")]
    [InlineData("10000x1000")]
    [InlineData("-1x5")]
    public void Size_Refuses_Out_Of_Range(string text) => Assert.False(CaptureSize.TryParse(text, out _, out _));

    [Theory]
    [InlineData("", CaptureViewKind.Auto, "")]
    [InlineData("auto", CaptureViewKind.Auto, "")]
    [InlineData("follow:3", CaptureViewKind.Follow, "3")]
    [InlineData("firstperson:Pika", CaptureViewKind.FirstPerson, "Pika")]
    [InlineData("freefly", CaptureViewKind.FreeFly, "")]
    [InlineData("freefly:100 200 64 10 90", CaptureViewKind.FreeFly, "100 200 64 10 90")]
    [InlineData("director:Action", CaptureViewKind.Director, "action")]
    [InlineData("script:shots/a.xgcs", CaptureViewKind.Script, "shots/a.xgcs")]
    public void View_Parses(string text, CaptureViewKind kind, string arg)
    {
        Assert.True(CaptureView.TryParse(text, out CaptureView v, out string? error), error);
        Assert.Equal(kind, v.Kind);
        Assert.Equal(arg, v.Argument);
    }

    [Theory]
    [InlineData("follow")]
    [InlineData("freefly:1 2 3")]
    [InlineData("director")]
    [InlineData("script:a.json")]
    [InlineData("orbit")]
    public void View_Refuses_Nonsense(string text) => Assert.False(CaptureView.TryParse(text, out _, out _));

    // ---------------------------------------------------------------------------------------------
    //  Command line
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void CommandLine_Without_Capture_Flags_Is_Not_A_Capture()
    {
        CaptureCommandLine cl = Parse("--playdemo", "match", "--host", "--bots", "4");
        Assert.Equal(CaptureLaunchMode.None, cl.Mode);
        Assert.False(cl.Requested);
    }

    [Fact]
    public void CommandLine_Single_Clip_Carries_Every_Flag()
    {
        CaptureCommandLine cl = Parse("--playdemo", "match", "--capture", "clips/frag.mp4", "--capture-range", "6:52-7:07",
            "--capture-fps", "30", "--capture-size", "1280x720", "--capture-view", "follow:2", "--capture-quality", "0.5",
            "--capture-ffmpeg", "/opt/ff/ffmpeg", "--capture-keep-avi", "--capture-hashes", "--capture-warmup", "12",
            "--capture-preroll", "0.5");
        Assert.Empty(cl.Errors);
        Assert.Equal(CaptureLaunchMode.Runner, cl.Mode);
        CaptureJob job = Assert.Single(cl.Jobs);
        Assert.Equal(Demo("match"), job.Demo);
        Assert.Equal(Path.Combine(Cwd, "clips", "frag.mp4"), job.Output);
        Assert.Equal(new CaptureTimeRange(412, 427), job.Range);
        Assert.Null(job.Bookmark);
        Assert.Equal(CaptureFormat.Mp4, job.Format);
        CaptureSettings s = job.Settings;
        Assert.Equal(30, s.Fps);
        Assert.Equal(new CaptureSize(1280, 720), s.Size);
        Assert.Equal(new CaptureView(CaptureViewKind.Follow, "2"), s.View);
        Assert.Equal(0.5f, s.Quality);
        Assert.Equal("/opt/ff/ffmpeg", s.Ffmpeg);
        Assert.True(s.KeepAvi);
        Assert.True(s.Hashes);
        Assert.Equal(12, s.WarmupFrames);
        Assert.Equal(0.5, s.PrerollSeconds);
    }

    [Fact]
    public void CommandLine_Capture_Video_Is_The_Spec_Alias()
    {
        CaptureCommandLine cl = Parse("--playdemo", "m", "--capture-video", "out.avi", "--capture-bookmark", "3");
        Assert.Empty(cl.Errors);
        CaptureJob job = Assert.Single(cl.Jobs);
        Assert.Equal("3", job.Bookmark);
        Assert.Equal(CaptureFormat.Avi, job.Format);
    }

    [Theory]
    [InlineData(new[] { "--capture", "out.mp4" }, "--playdemo")]
    [InlineData(new[] { "--playdemo", "m", "--capture", "o.mp4", "--capture-range", "1-2", "--capture-bookmark", "1" }, "range OR a bookmark")]
    [InlineData(new[] { "--playdemo", "m", "--capture", "o.mp4", "--capture-colour", "x" }, "unknown capture flag")]
    [InlineData(new[] { "--playdemo", "m", "--capture", "o.mp4", "--capture-fps" }, "needs a value")]
    [InlineData(new[] { "--playdemo", "m", "--capture", "o.mp4", "--capture-fps", "--capture-hashes" }, "needs a value")]
    [InlineData(new[] { "--playdemo", "m", "--capture", "o.mp4", "--capture-batch", "j.json" }, "exclusive")]
    [InlineData(new[] { "--playdemo", "m", "--capture-fps", "30" }, "without --capture")]
    [InlineData(new[] { "--playdemo", "m", "--capture", "o.mp4", "--capture-fps", "0" }, "fps 0")]
    [InlineData(new[] { "--playdemo", "m", "--capture", "o.mp4", "--capture-fps", "500" }, "fps 500")]
    [InlineData(new[] { "--playdemo", "m", "--capture", "o.avi", "--capture-format", "mp4" }, "contradicts")]
    [InlineData(new[] { "--playdemo", "m", "--capture", "o.mp4", "--capture-script", "a.json" }, ".xgcs")]
    [InlineData(new[] { "--playdemo", "m", "--capture", "o.mp4", "--capture-script", "a.xgcs", "--capture-view", "freefly" }, "exclusive")]
    [InlineData(new[] { "--playdemo", "m", "--capture", "o.mp4", "--capture", "p.mp4" }, "twice")]
    [InlineData(new[] { "--playdemo", "m", "--capture", "o.mp4", "--capture-range", "9-3" }, "ends before")]
    public void CommandLine_Refuses_With_A_Named_Error(string[] args, string fragment)
    {
        CaptureCommandLine cl = Parse(args);
        Assert.True(cl.Requested);
        Assert.NotEqual(CaptureLaunchMode.Runner, cl.Mode);
        Assert.Contains(cl.Errors, e => e.Contains(fragment, StringComparison.Ordinal));
    }

    [Fact]
    public void CommandLine_Script_Is_A_View_Anchored_To_The_Working_Dir()
    {
        CaptureCommandLine cl = Parse("--playdemo", "m", "--capture", "o.mp4", "--capture-script", "shots/a.xgcs");
        Assert.Empty(cl.Errors);
        Assert.Equal(new CaptureView(CaptureViewKind.Script, Path.Combine(Cwd, "shots", "a.xgcs")), cl.Jobs[0].Settings.View);
    }

    [Fact]
    public void CommandLine_Render_Child_Ignores_Everything_But_The_Job()
    {
        CaptureCommandLine cl = Parse("--playdemo", "m", "--write-movie", "/tmp/x.avi", "--capture-job", "/tmp/job.json");
        Assert.Empty(cl.Errors);
        Assert.Equal(CaptureLaunchMode.RenderChild, cl.Mode);
        Assert.Equal("/tmp/job.json", cl.RenderJobPath);
        Assert.Empty(cl.Jobs);
    }

    [Fact]
    public void CommandLine_Batch_Reads_The_File_And_Inherits_Playdemo_And_Flags()
    {
        string json = """
            { "version": 1, "defaults": { "fps": 30 },
              "jobs": [ { "out": "a.mp4", "range": "1-2" }, { "out": "b.avi", "demo": "other", "fps": 72 } ] }
            """;
        string batch = Path.Combine(Cwd, "set", "jobs.json");
        CaptureCommandLine cl = CaptureCommandLine.Parse(
            new[] { "--playdemo", "match", "--capture-batch", "set/jobs.json", "--capture-size", "640x480" },
            new CaptureSettings(), Demo, p => p == batch ? json : null, Cwd);
        Assert.Empty(cl.Errors);
        Assert.Equal(CaptureLaunchMode.Runner, cl.Mode);
        Assert.Equal(2, cl.Jobs.Count);
        Assert.Equal(Demo("match"), cl.Jobs[0].Demo);
        Assert.Equal(Demo("other"), cl.Jobs[1].Demo);
        Assert.Equal(Path.Combine(Cwd, "set", "a.mp4"), cl.Jobs[0].Output);
        Assert.Equal(30, cl.Jobs[0].Settings.Fps);     // file defaults beat flags
        Assert.Equal(72, cl.Jobs[1].Settings.Fps);     // a job's own key beats the defaults
        Assert.Equal(new CaptureSize(640, 480), cl.Jobs[1].Settings.Size); // flags beat cvars where the file is silent
    }

    [Fact]
    public void CommandLine_Extension_Beats_Cvars_And_Batch_Base_Format()
    {
        CaptureSettings saved = CaptureCvars.FromLookup(n => n == CaptureCvars.Format ? "ogv" : null);
        CaptureCommandLine single = CaptureCommandLine.Parse(
            new[] { "--playdemo", "m", "--capture", "a.avi" }, saved, Demo, _ => null, Cwd);
        Assert.Equal(CaptureFormat.Avi, Assert.Single(single.Jobs).Format);

        CaptureCommandLine batch = CaptureCommandLine.Parse(
            new[] { "--capture-format", "mp4", "--capture-batch", "jobs.json" }, saved, Demo,
            _ => """{ "version": 1, "demo": "m", "jobs": [ { "out": "a.avi" }, { "out": "b" } ] }""", Cwd);
        Assert.Empty(batch.Errors);
        Assert.Equal(CaptureFormat.Avi, batch.Jobs[0].Format);
        Assert.Equal(CaptureFormat.Mp4, batch.Jobs[1].Format);
    }

    [Fact]
    public void CommandLine_Batch_Missing_File_And_Bad_Jobs_Are_Errors()
    {
        CaptureCommandLine missing = CaptureCommandLine.Parse(new[] { "--capture-batch", "nope.json" }, new CaptureSettings(),
            Demo, _ => null, Cwd);
        Assert.Contains(missing.Errors, e => e.Contains("not found"));

        CaptureCommandLine bad = CaptureCommandLine.Parse(new[] { "--capture-batch", "j.json" }, new CaptureSettings(), Demo,
            _ => """{ "version": 1, "jobs": [ { "out": "a.mp4", "bookmrak": "3" } ] }""", Cwd);
        Assert.Contains(bad.Errors, e => e.Contains("bookmrak"));
        Assert.Contains(bad.Errors, e => e.Contains("no demo"));
        Assert.Empty(bad.Jobs);
    }

    // ---------------------------------------------------------------------------------------------
    //  Window resolution (range clamp, bookmark pre/post, errors)
    // ---------------------------------------------------------------------------------------------

    private static readonly CaptureMarker[] Marks =
    {
        new(3, 100, "Bookmark 3"),
        new(7, 2, "early"),
        new(9, 595, "late"),
        new(11, 300, "Frag", PreSeconds: 4, PostSeconds: 1),
        new(12, 50, "dup"),
        new(13, 60, "Dup"),
    };

    private static CaptureTimeRange Window(CaptureTimeRange? range, string? bookmark, double duration = 600)
    {
        Assert.True(CaptureWindow.Resolve(range, bookmark, duration, Marks, 10, 5, out CaptureTimeRange w, out string? e), e);
        return w;
    }

    [Fact]
    public void Window_Whole_Demo_When_Nothing_Is_Asked() => Assert.Equal(new CaptureTimeRange(0, 600), Window(null, null));

    [Fact]
    public void Window_Range_Is_Clamped_To_The_Demo()
        => Assert.Equal(new CaptureTimeRange(590, 600), Window(new CaptureTimeRange(590, 700), null));

    [Fact]
    public void Window_Bookmark_Is_Mark_Minus_Pre_To_Mark_Plus_Post()
        => Assert.Equal(new CaptureTimeRange(90, 105), Window(null, "3"));

    [Fact]
    public void Window_Bookmark_Override_Beats_The_Cvars()
        => Assert.Equal(new CaptureTimeRange(296, 301), Window(null, "Frag"));

    [Fact]
    public void Window_Bookmark_Clamps_At_Both_Ends()
    {
        Assert.Equal(new CaptureTimeRange(0, 7), Window(null, "early"));       // a mark 2 s in starts at 0, not -8
        Assert.Equal(new CaptureTimeRange(585, 600), Window(null, "9"));       // and one near the end stops there
    }

    [Fact]
    public void Window_Bookmark_By_Position_And_Label()
    {
        Assert.Equal(new CaptureTimeRange(0, 7), Window(null, "#1"));          // earliest mark
        Assert.Equal(new CaptureTimeRange(40, 55), Window(null, "#2"));
        Assert.Equal(new CaptureTimeRange(585, 600), Window(null, "LATE"));
    }

    [Theory]
    [InlineData("42", "id 42 not found")]
    [InlineData("#99", "not found")]
    [InlineData("nobody", "not found")]
    [InlineData("dup", "ambiguous")]
    public void Window_Unknown_Bookmark_Is_An_Error_Never_The_Whole_Demo(string key, string fragment)
    {
        Assert.False(CaptureWindow.Resolve(null, key, 600, Marks, 10, 5, out _, out string? error));
        Assert.Contains(fragment, error);
    }

    [Fact]
    public void Window_No_Bookmarks_And_Empty_Windows_Are_Errors()
    {
        Assert.False(CaptureWindow.Resolve(null, "1", 600, Array.Empty<CaptureMarker>(), 10, 5, out _, out string? e1));
        Assert.Contains("no bookmarks", e1);
        Assert.False(CaptureWindow.Resolve(new CaptureTimeRange(700, 710), null, 600, Marks, 10, 5, out _, out string? e2));
        Assert.Contains("empty", e2);
        Assert.False(CaptureWindow.Resolve(null, null, 0, Marks, 10, 5, out _, out _));
    }

    // ---------------------------------------------------------------------------------------------
    //  Fixed-step clock
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Clock_Is_A_Product_Not_A_Sum()
    {
        var clock = new FixedStepClock(412.5, 60);
        Assert.Equal(427.5, clock.TimeAt(900));
        Assert.Equal(412.5, clock.TimeAt(0));
        // Summing 1/60 drifts; walking by DeltaInto from the same start lands exactly on the product every frame.
        double walked = clock.Origin, summed = clock.Origin;
        for (long n = 1; n <= 36_000; n++)
        {
            walked += clock.DeltaInto(n);
            summed += 1.0 / 60;
            Assert.Equal(clock.TimeAt(n), walked, 9);
        }
        Assert.NotEqual(clock.TimeAt(36_000), summed);
    }

    [Theory]
    [InlineData(15.0, 60, 900)]
    [InlineData(0.55, 60, 33)]       // 0.55 × 60 = 33.0000000000004 in binary: 33, not 34
    [InlineData(1.0 / 60, 60, 1)]
    [InlineData(0.001, 60, 1)]
    [InlineData(10.01, 60, 601)]
    public void Clock_Frames_In_A_Window(double seconds, int fps, int frames)
        => Assert.Equal(frames, FixedStepClock.FramesIn(seconds, fps));

    [Theory]
    [InlineData(10.0, 1.0, 60, 60)]
    [InlineData(0.5, 1.0, 60, 30)]   // cannot reach before the demo's first frame
    [InlineData(0.0, 1.0, 60, 0)]
    [InlineData(10.0, 0.0, 60, 0)]
    public void Clock_Preroll_Is_Whole_Frames_Inside_The_Demo(double start, double preroll, int fps, int frames)
        => Assert.Equal(frames, FixedStepClock.PrerollFrames(start, preroll, fps));

    [Theory]
    [InlineData(60, 5)]
    [InlineData(30, 5)]
    [InlineData(72, 1)]
    [InlineData(144, 2)]
    [InlineData(24, 1)]
    [InlineData(25, 25)]
    public void Clock_Tick_Phase_Period_At_72Hz(int fps, int period)
        => Assert.Equal(period, FixedStepClock.TickPhasePeriod(fps, 1.0 / 72));

    [Theory]
    [InlineData(4)]
    [InlineData(24)]
    [InlineData(29)]
    [InlineData(60)]
    [InlineData(120)]
    public void Different_Load_Lengths_Start_The_Replay_On_The_Same_Audio_Block_Phase(int fps)
    {
        int period = FixedStepClock.AudioPhasePeriod(fps, 48000);
        int samples = 48000 / fps;
        Assert.InRange(period, 1, 512);
        Assert.Equal(0, period * samples % 512);
        for (int i = 1; i < period; ++i)
            Assert.NotEqual(0, i * samples % 512);
    }

    [Fact]
    public void Clock_Tick_Phase_Of_A_Fractional_Tick_Rate_Is_One()
        => Assert.Equal(1, FixedStepClock.TickPhasePeriod(60, 1 / 72.5));

    // ---------------------------------------------------------------------------------------------
    //  Drive plan (against a fake timeline and against a real DemoPlayback)
    // ---------------------------------------------------------------------------------------------

    private sealed class FakeTimeline : ICaptureTimeline
    {
        public double Time { get; set; }
        public double Duration { get; set; } = 600;
        public bool Paused { get; set; }
        public float Speed = -2f;
        public bool SeekWorks = true;
        public readonly List<string> Calls = new();

        public bool Seek(double seconds)
        {
            Calls.Add($"seek {seconds}");
            if (!SeekWorks)
                return false;
            Time = Math.Clamp(seconds, 0, Duration);
            return true;
        }

        public void SetSpeed(float speed)
        {
            Speed = speed;
            Paused = false;
        }

        public void AdvanceTo(double seconds)
        {
            Assert.False(Paused, "advanced while paused");
            if (seconds > Time)
                Time = Math.Min(seconds, Duration);
        }
    }

    private static List<(CapturePhase Phase, int Index, double Time, bool Quit)> RunPlan(CaptureDrivePlan plan,
        ICaptureTimeline tl, int notReadyFrames, int maxFrames = 100_000)
    {
        var log = new List<(CapturePhase, int, double, bool)>();
        for (int f = 0; f < maxFrames; f++)
        {
            plan.Step(tl, replayReady: f >= notReadyFrames);
            log.Add((plan.Phase, plan.WindowIndex, tl.Time, plan.QuitThisStep));
            if (plan.QuitThisStep)
                break;
        }
        return log;
    }

    [Fact]
    public void Plan_Holds_Warms_Up_Seeks_Prerolls_Captures_And_Quits()
    {
        var tl = new FakeTimeline { Time = 33 };
        var plan = new CaptureDrivePlan(new CaptureTimeRange(10, 12), 60, warmupFrames: 20, prerollSeconds: 0.5, tickSeconds: 1.0 / 72);
        var log = RunPlan(plan, tl, notReadyFrames: 7);

        Assert.Equal(CapturePhase.Done, plan.Phase);
        Assert.True(log[^1].Quit);
        Assert.Equal(120, plan.WindowFrames);
        Assert.Equal(30, plan.PrerollFrameCount);
        Assert.Equal(9.5, plan.SeekTarget);
        Assert.Single(tl.Calls); // exactly one seek, to the pre-roll start
        Assert.Equal("seek 9.5", tl.Calls[0]);

        // Nothing moves before the seek; the playhead is held where it was.
        int seekFrame = log.FindIndex(e => e.Phase == CapturePhase.Settle);
        Assert.True(seekFrame >= 7 + 20);
        Assert.Equal(0, seekFrame % plan.PhasePeriod); // aligned to the 72 Hz / 60 fps phase (5 frames)
        Assert.All(log.Take(seekFrame), e => Assert.Equal(33, e.Time));

        // Window frames: 0..119 in order, each exactly start + n/fps.
        var window = log.Where(e => e.Index >= 0).ToList();
        Assert.Equal(Enumerable.Range(0, 120), window.Select(e => e.Index));
        var clock = new FixedStepClock(10, 60);
        foreach (var e in window)
            Assert.Equal(clock.TimeAt(e.Index), e.Time); // exact, not to a tolerance
        Assert.Equal(10.0, window[0].Time); // the clip starts ON the asked instant

        // After the last clip frame: a held tail, then the quit.
        int last = log.FindLastIndex(e => e.Index >= 0);
        Assert.Equal(CaptureDrivePlan.TailFrames + 1, log.Count - 1 - last);
        Assert.All(log.Skip(last + 1), e => Assert.Equal(window[^1].Time, e.Time));
        Assert.True(tl.Paused);
    }

    [Fact]
    public void Plan_Window_Frames_Do_Not_Depend_On_The_Preroll()
    {
        List<double> Window(double preroll)
        {
            var plan = new CaptureDrivePlan(new CaptureTimeRange(7.3, 8.1), 60, 3, preroll, 1.0 / 72);
            return RunPlan(plan, new FakeTimeline(), 0).Where(e => e.Index >= 0).Select(e => e.Time).ToList();
        }
        List<double> a = Window(0), b = Window(0.5), c = Window(2.25);
        Assert.Equal(a, b);
        Assert.Equal(a, c);
        Assert.Equal(7.3, a[0]);
    }

    [Fact]
    public void Plan_Fails_When_Something_Else_Moves_The_Playhead()
    {
        var tl = new FakeTimeline();
        var plan = new CaptureDrivePlan(new CaptureTimeRange(10, 12), 60, 0, 0.5, 1.0 / 72);
        for (int f = 0; f < 10_000 && plan.WindowIndex < 5; f++)
            plan.Step(tl, true);
        Assert.Equal(CapturePhase.Window, plan.Phase);
        tl.Time += 3; // a stray demo_seek
        plan.Step(tl, true);
        Assert.Equal(CapturePhase.Failed, plan.Phase);
        Assert.True(plan.QuitThisStep);
        Assert.Contains("outside the capture's control", plan.Error);
    }

    [Fact]
    public void Plan_Window_Is_Identical_Whenever_The_Replay_Became_Ready()
    {
        List<double> Window(int notReady)
        {
            var tl = new FakeTimeline();
            var plan = new CaptureDrivePlan(new CaptureTimeRange(3.3, 4.4), 60, 10, 1.0, 1.0 / 72);
            return RunPlan(plan, tl, notReady).Where(e => e.Index >= 0).Select(e => e.Time).ToList();
        }
        List<double> a = Window(0), b = Window(1), c = Window(4), d = Window(37);
        Assert.Equal(66, a.Count);
        Assert.Equal(a, b);
        Assert.Equal(a, c);
        Assert.Equal(a, d);
    }

    [Fact]
    public void Plan_At_Demo_Start_Has_No_Preroll()
    {
        var tl = new FakeTimeline();
        var plan = new CaptureDrivePlan(new CaptureTimeRange(0, 1), 30, 0, 1.0, 1.0 / 72);
        var log = RunPlan(plan, tl, 0);
        Assert.Equal(0, plan.PrerollFrameCount);
        Assert.Equal(30, log.Count(e => e.Index >= 0));
        Assert.Equal(0.0, log.First(e => e.Index == 0).Time);
    }

    [Fact]
    public void Plan_A_Failed_Seek_Fails_The_Capture()
    {
        var tl = new FakeTimeline { SeekWorks = false };
        var plan = new CaptureDrivePlan(new CaptureTimeRange(5, 6), 60, 0, 0, 1.0 / 72);
        var log = RunPlan(plan, tl, 0);
        Assert.Equal(CapturePhase.Failed, plan.Phase);
        Assert.True(log[^1].Quit);
        Assert.Contains("seek", plan.Error);
        Assert.DoesNotContain(log, e => e.Index >= 0);
    }

    [Fact]
    public void Plan_Host_Failure_Asks_To_Quit()
    {
        var plan = new CaptureDrivePlan(new CaptureTimeRange(5, 6), 60, 0, 0, 1.0 / 72);
        plan.Fail("no camera");
        Assert.Equal(CapturePhase.Failed, plan.Phase);
        Assert.True(plan.QuitThisStep);
        Assert.Equal("no camera", plan.Error);
    }

    [Fact]
    public void Plan_Rejects_An_Empty_Window()
        => Assert.Throws<ArgumentException>(() => new CaptureDrivePlan(new CaptureTimeRange(5, 5), 60, 0, 0, 1.0 / 72));

    private static MemoryStream RecordWalker(int ticks)
    {
        var header = new DemoHeaderInfo { BuildParity = 1, TickRate = 72f, MapName = "m", Gametype = "dm" };
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, header, 1f, leaveOpen: true);
        for (int t = 0; t < ticks; t++)
            rec.RecordTick(10f + t / 72f, new Dictionary<int, NetEntityState>
            {
                [1] = new() { EntNum = 1, Kind = NetEntityKind.Player, ModelIndex = 3, Origin = new Vector3(t * 4f, 0, 16), Health = 100 },
            });
        rec.Stop();
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void Plan_Over_A_Real_Replay_Lands_On_Exact_Frames_And_Repeats_Bit_For_Bit()
    {
        byte[] demo = RecordWalker(72 * 8).ToArray();

        List<(double Time, float X)> Capture(int notReady, double preJunk, float straySpeed = 0f)
        {
            using var pb = new DemoPlayback(new MemoryStream(demo));
            pb.Advance(preJunk); // whatever the replay did before the capture took the playhead
            var tl = new DemoCaptureTimeline(pb);
            var plan = new CaptureDrivePlan(new CaptureTimeRange(2.0, 3.0), 60, 5, 0.5, pb.TickSeconds);
            var frames = new List<(double, float)>();
            var into = new Dictionary<int, NetEntityState>();
            for (int f = 0; f < 10_000 && !plan.QuitThisStep; f++)
            {
                plan.Step(tl, f >= notReady);
                if (straySpeed != 0f && plan.WindowIndex == 10)
                    pb.Speed = straySpeed; // a rate change from outside must not scale the frame steps
                if (plan.WindowIndex < 0)
                    continue;
                into.Clear();
                pb.CopyEntities(into, 0f);
                frames.Add((pb.Time, into[DemoPlayback.RemapId(1)].Origin.X));
            }
            Assert.Equal(CapturePhase.Done, plan.Phase);
            return frames;
        }

        var a = Capture(0, 0.0);
        var b = Capture(13, 4.321);
        var c = Capture(2, 0.0, straySpeed: 2f);
        Assert.Equal(60, a.Count);
        var clock = new FixedStepClock(2.0, 60);
        for (int n = 0; n < a.Count; n++)
            Assert.Equal(clock.TimeAt(n), a[n].Time); // exact: DemoPlayback.AdvanceTo lands on the target
        Assert.Equal(a, b); // playhead AND sampled entity state, bit for bit
        Assert.Equal(a, c);
        Assert.True(a[^1].X > a[0].X); // it actually played
    }

    [Fact]
    public void AdvanceTo_Lands_Exactly_Where_A_Relative_Advance_Misses_By_An_Ulp()
    {
        // a + (b - a) != b for these two doubles (found by search); the capture's frame steps rely on landing on b.
        const double from = 0.0002902957931201211, to = 2.5255073834596264;
        Assert.NotEqual(to, from + (to - from));

        byte[] demo = RecordWalker(72 * 4).ToArray();
        using var relative = new DemoPlayback(new MemoryStream(demo));
        relative.Advance(from);
        Assert.Equal(from, relative.Time);
        relative.Advance(to - relative.Time);
        Assert.NotEqual(to, relative.Time);

        using var absolute = new DemoPlayback(new MemoryStream(demo));
        absolute.Advance(from);
        absolute.Speed = 0.25f; // the rate does not scale an absolute target
        absolute.AdvanceTo(to);
        Assert.Equal(to, absolute.Time);

        // Never backward, never while paused, clamped to the length.
        absolute.AdvanceTo(1.0);
        Assert.Equal(to, absolute.Time);
        absolute.Paused = true;
        absolute.AdvanceTo(3.0);
        Assert.Equal(to, absolute.Time);
        absolute.Paused = false;
        absolute.AdvanceTo(1e9);
        Assert.Equal(absolute.Duration, absolute.Time);
        Assert.True(absolute.EndReached);
    }

    // ---------------------------------------------------------------------------------------------
    //  Console clip queue
    // ---------------------------------------------------------------------------------------------

    private static CaptureConsoleContext Ctx(string demo = "/d/m.xgd", double playhead = 100)
        => new(demo, playhead, 600, CaptureCvars.FromLookup(n => n == CaptureCvars.Format ? "mp4" : null), "/videos");

    private static string Run(CaptureQueue q, string line, out bool run, CaptureConsoleContext? ctx = null)
        => q.Execute(line.Split(' ', StringSplitOptions.RemoveEmptyEntries), ctx ?? Ctx(), out run);

    [Fact]
    public void Queue_Builds_Clips_From_Console_Lines()
    {
        var q = new CaptureQueue();
        Assert.Contains("queued clip 1", Run(q, "capture clip a 6:52-7:07", out _));
        Assert.Contains("queued clip 2", Run(q, "capture clip b.avi 10 20 fps=30 view=follow:2 hashes", out _));
        Assert.Contains("queued clip 3", Run(q, "capture here c", out _));
        Assert.Contains("queued clip 4", Run(q, "capture here d 2 3 size=1280x720", out _));
        Assert.Contains("queued clip 5", Run(q, "capture bookmark e 3", out _));
        Assert.Contains("queued clip 6", Run(q, "capture demo f format=ogv", out _));

        IReadOnlyList<CaptureJob> j = q.Jobs;
        Assert.Equal(6, j.Count);
        Assert.All(j, x => Assert.Equal("/d/m.xgd", x.Demo));
        Assert.Equal(Path.GetFullPath("/videos/a"), j[0].Output);
        Assert.Equal(new CaptureTimeRange(412, 427), j[0].Range);
        Assert.Equal(new CaptureTimeRange(10, 20), j[1].Range);
        Assert.Equal(30, j[1].Settings.Fps);
        Assert.True(j[1].Settings.Hashes);
        Assert.Equal(CaptureFormat.Avi, j[1].Format);
        Assert.Equal(new CaptureView(CaptureViewKind.Follow, "2"), j[1].Settings.View);
        Assert.Equal(new CaptureTimeRange(90, 105), j[2].Range);    // playhead − demo_bookmark_pre .. + post
        Assert.Equal(new CaptureTimeRange(98, 103), j[3].Range);
        Assert.Equal(new CaptureSize(1280, 720), j[3].Settings.Size);
        Assert.Equal("3", j[4].Bookmark);
        Assert.Null(j[5].Range);
        Assert.Equal(CaptureFormat.Ogv, j[5].Format);

        Assert.Contains("6 clip", Run(q, "capture run", out bool run));
        Assert.True(run);
        Assert.Contains("removed clip 2", Run(q, "capture remove 2", out _));
        Assert.Equal(5, q.Jobs.Count);
        Assert.Contains("cleared 5", Run(q, "capture clear", out _));
        Assert.Contains("no clips", Run(q, "capture run", out run));
        Assert.False(run);
    }

    [Fact]
    public void Queue_Resolves_Extensions_And_Freezes_Bare_Name_Format_For_The_Runner()
    {
        var q = new CaptureQueue();
        Run(q, "capture demo frag", out _);
        Assert.Contains("duplicate", Run(q, "capture demo ./frag.mp4", out _));
        Run(q, "capture demo frag.avi", out _);
        var saved = CaptureCvars.FromLookup(n => n == CaptureCvars.Format ? "ogv" : null);
        Assert.True(CaptureJobFile.TryParse(CaptureJobFile.Write(q.Jobs), Cwd, saved, d => d,
            out var jobs, out var errors), string.Join("; ", errors));
        Assert.Equal(new[] { CaptureFormat.Mp4, CaptureFormat.Avi }, jobs.Select(j => j.Format));
    }

    [Theory]
    [InlineData("capture clip a 20-10", "ends before")]
    [InlineData("capture clip a", "usage")]
    [InlineData("capture here a x", "seconds")]
    [InlineData("capture clip a 1-2 fps=fast", "fps")]
    [InlineData("capture clip a.avi 1-2 format=mp4", "contradicts")]
    [InlineData("capture clip a 1-2 colour=red", "unknown option")]
    [InlineData("capture clip a 1-2 view=orbit", "unknown capture view")]
    [InlineData("capture bookmark a", "usage")]
    [InlineData("capture explode", "unknown capture command")]
    [InlineData("capture remove 9", "usage")]
    public void Queue_Refuses_With_A_Reason(string line, string fragment)
    {
        var q = new CaptureQueue();
        Assert.Contains(fragment, Run(q, line, out bool run));
        Assert.False(run);
        Assert.Empty(q.Jobs);
    }

    [Fact]
    public void Queue_Here_Clamps_To_The_Demo_And_Needs_A_Demo()
    {
        var q = new CaptureQueue();
        Run(q, "capture here a", out _, Ctx(playhead: 3));
        Assert.Equal(new CaptureTimeRange(0, 8), q.Jobs[0].Range);
        Assert.Contains("not playing a demo", Run(q, "capture here b", out _, Ctx(demo: "")));
    }

    // ---------------------------------------------------------------------------------------------
    //  Cvar defaults
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Cvars_Feed_The_Default_Settings()
    {
        var cv = new Dictionary<string, string>
        {
            [CaptureCvars.Fps] = "30", [CaptureCvars.Width] = "1280", [CaptureCvars.Height] = "720",
            [CaptureCvars.Format] = "ogv", [CaptureCvars.View] = "follow:4", [CaptureCvars.Ffmpeg] = "/x/ffmpeg",
            [CaptureCvars.Quality] = "0.9", [CaptureCvars.BookmarkPre] = "8", [CaptureCvars.BookmarkPost] = "2.5",
        };
        CaptureSettings s = CaptureCvars.FromLookup(n => cv.TryGetValue(n, out string? v) ? v : null);
        Assert.Equal(30, s.Fps);
        Assert.Equal(new CaptureSize(1280, 720), s.Size);
        Assert.Equal(CaptureFormat.Ogv, s.ResolveFormat("bare"));
        Assert.Equal(CaptureFormat.Avi, s.ResolveFormat("clip.avi"));
        Assert.Equal(new CaptureView(CaptureViewKind.Follow, "4"), s.View);
        Assert.Equal("/x/ffmpeg", s.Ffmpeg);
        Assert.Equal(0.9f, s.Quality);
        Assert.Equal(8, s.BookmarkPre);
        Assert.Equal(2.5, s.BookmarkPost);
    }

    [Fact]
    public void Cvars_Malformed_Values_Keep_The_Defaults()
    {
        var cv = new Dictionary<string, string>
        {
            [CaptureCvars.Fps] = "fast", [CaptureCvars.Width] = "0", [CaptureCvars.Height] = "0", [CaptureCvars.Format] = "webm",
            [CaptureCvars.View] = "orbit", [CaptureCvars.Quality] = "7", [CaptureCvars.BookmarkPre] = "-3",
        };
        CaptureSettings s = CaptureCvars.FromLookup(n => cv.TryGetValue(n, out string? v) ? v : null);
        Assert.Equal(new CaptureSettings(), s);
    }

    [Fact]
    public void Cvars_Are_Read_From_A_Saved_Config_And_Pins()
    {
        const string cfg = "seta capturevideo_fps \"30\"\nseta cl_fov \"100\"\nset capturevideo_dir clips // mine\n"
                           + "seta demo_bookmark_pre \"6\"\nseta capturevideo_fps \"48\"\n";
        var found = CaptureCvars.ReadSavedCvars(cfg, new[] { CaptureCvars.Fps, CaptureCvars.Dir, CaptureCvars.BookmarkPre, "cl_x" });
        Assert.Equal("48", found[CaptureCvars.Fps]); // later lines win
        Assert.Equal("clips", found[CaptureCvars.Dir]);
        Assert.Equal("6", found[CaptureCvars.BookmarkPre]);
        Assert.False(found.ContainsKey("cl_fov"));

        var pins = CaptureCvars.ReadCvarPins(new[] { "--cvar", "capturevideo_fps", "24", "--host", "--cvar", "a", "b" });
        Assert.Equal("24", pins["capturevideo_fps"]);
        Assert.Equal("b", pins["a"]);
    }

    // ---------------------------------------------------------------------------------------------
    //  Camera seam
    // ---------------------------------------------------------------------------------------------

    private static readonly DemoRosterEntry[] Roster =
    {
        new(5, "^1Pika", 1, "erebus", 1),
        new(2, "Bot^7 Alice", 2, "ignis", 2),
        new(9, "twin", 0, "x", 0),
        new(10, "TWIN", 0, "x", 0),
    };

    [Fact]
    public void Seam_Follow_Resolves_Ids_And_Names_Into_The_Replay_Range()
    {
        Assert.True(CaptureCameraSeam.TryResolveFollow("5", Roster, out int a, out _));
        Assert.Equal(DemoPlayback.RemapId(5), a);
        Assert.True(CaptureCameraSeam.TryResolveFollow("pika", Roster, out int b, out _));
        Assert.Equal(DemoPlayback.RemapId(5), b);
        Assert.True(CaptureCameraSeam.TryResolveFollow("bot alice", Roster, out int c, out _));
        Assert.Equal(DemoPlayback.RemapId(2), c);
        Assert.False(CaptureCameraSeam.TryResolveFollow("twin", Roster, out _, out string? amb));
        Assert.Contains("ambiguous", amb);
        Assert.False(CaptureCameraSeam.TryResolveFollow("zed", Roster, out _, out string? none));
        Assert.Contains("no recorded player", none);
        // A number not in the roster is refused with the roster, not followed into nothing.
        Assert.False(CaptureCameraSeam.TryResolveFollow("12", Roster, out _, out string? missing));
        Assert.Contains("net id 12", missing);
        Assert.Contains("5=", missing);
        Assert.False(CaptureCameraSeam.TryResolveFollow("1", Array.Empty<DemoRosterEntry>(), out _, out string? empty));
        Assert.Contains("roster: empty", empty);
    }

    private static DemoPlayback RecordCameraSubjects()
    {
        var header = new DemoHeaderInfo { BuildParity = 1, TickRate = 8f, MapName = "m", Gametype = "dm" };
        header.Roster.Add(new DemoRosterEntry(1, "Observer", 0, "", 0));
        header.Roster.Add(new DemoRosterEntry(3, "Corpse", 0, "", 0));
        header.Roster.Add(new DemoRosterEntry(4, "Outside", 0, "", 0));
        header.Roster.AddRange(Roster);
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, header, 1f, leaveOpen: true);
        for (int t = 0; t <= 10; t++)
        {
            var tick = new Dictionary<int, NetEntityState>
            {
                [3] = new() { EntNum = 3, Kind = NetEntityKind.Body },
                [6] = new() { EntNum = 6, Kind = NetEntityKind.Player }, // not on the roster
            };
            if (t < 2 || t >= 8)
                tick[4] = new() { EntNum = 4, Kind = NetEntityKind.Player };
            if (t >= 4)
            {
                tick[9] = new() { EntNum = 9, Kind = NetEntityKind.Player };
                tick[5] = new() { EntNum = 5, Kind = NetEntityKind.Player };
            }
            if (t >= 6)
                tick[2] = new() { EntNum = 2, Kind = NetEntityKind.Player };
            rec.RecordTick(10f + t / 8f, tick);
        }
        rec.Stop();
        ms.Position = 0;
        return new DemoPlayback(ms);
    }

    [Theory]
    [InlineData("auto", 0.25, 5)] // before spawn: earliest frame with a player wins, not the pre-roll
    [InlineData("director:Follow", 0.5, 5)] // at spawn: lowest present id, not a spectator or a later joiner
    [InlineData("auto", 0.75, 2)]
    [InlineData("follow:2", 0.25, 2)] // explicit target may arrive later
    [InlineData("firstperson:pika", 0.25, 5)]
    public void Seam_Follows_A_Player_Body_In_The_Captured_Window(string text, double start, int expected)
    {
        using var scan = RecordCameraSubjects();
        var core = new CameraDirectorCore();
        core.Register(new FollowDirector());
        Assert.True(CaptureView.TryParse(text, out var view, out _));
        var job = new CaptureRenderJob { View = view, Start = start, End = 1, Fps = 8 };
        Assert.True(CaptureCameraSeam.TryBindDirector(job, core, scan, out string director, out string? error), error);
        Assert.Equal(FollowDirector.DirectorName, director);
        Assert.Equal(DemoPlayback.RemapId(expected), core.FollowedId);
        Assert.Contains(scan.Header.Roster, entry => entry.Name == "Observer");
    }

    [Theory]
    [InlineData("follow:Observer")]
    [InlineData("firstperson:1")]
    [InlineData("follow:Corpse")]
    [InlineData("firstperson:Outside")] // exists in the pre-roll and at the exclusive end only
    public void Seam_Refuses_Explicit_Targets_Absent_Throughout_The_Clip(string text)
    {
        using var scan = RecordCameraSubjects();
        Assert.True(CaptureView.TryParse(text, out var view, out _));
        var job = new CaptureRenderJob { View = view, Start = 0.25, End = 1, Fps = 8 };
        Assert.False(CaptureCameraSeam.TryBindDirector(job, new CameraDirectorCore(), scan, out _, out string? error));
        Assert.Contains("in this clip", error);
    }

    [Fact]
    public void Seam_Only_Auto_Free_Flies_Without_A_Player_In_The_Clip()
    {
        using var scan = RecordCameraSubjects();
        var core = new CameraDirectorCore { FollowedId = DemoPlayback.RemapId(4) };
        core.Register(new FollowDirector());
        var job = new CaptureRenderJob { Start = 0.25, End = 0.5, Fps = 8 };
        Assert.True(CaptureCameraSeam.TryBindDirector(job, core, scan, out string director, out _));
        Assert.Equal(FreeFlyDirector.DirectorName, director);
        Assert.Equal(0, core.FollowedId);
        job = job with { View = new CaptureView(CaptureViewKind.Director, "Follow") };
        Assert.False(CaptureCameraSeam.TryBindDirector(job, core, scan, out _, out string? error));
        Assert.Contains("recorded player", error);
    }

    [Fact]
    public void Queue_Retains_Clips_Until_A_Runner_Starts()
    {
        var queue = new CaptureQueue();
        Run(queue, "capture clip a 10-20", out _);
        Run(queue, "capture clip b 30-40", out _);
        CaptureJob[] clips = queue.Jobs.ToArray();
        Assert.Equal(2, clips.Length);
        Run(queue, "capture run", out bool run);
        Assert.True(run);
        Assert.Equal("busy", queue.StartRunner(_ => (false, "busy")));
        Assert.Equal("launch failed", queue.StartRunner(_ => (false, "launch failed")));
        Run(queue, "capture run", out run);
        Assert.True(run);
        queue.StartRunner(jobs =>
        {
            Assert.Equal(clips, jobs);
            return (true, "started");
        });
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public void Seam_FreeFly_Pose_Is_Quake_Space()
    {
        Assert.True(CaptureView.TryParse("freefly:1 2 3 -10 90", out CaptureView v, out _));
        ViewPose pose = Assert.IsType<ViewPose>(CaptureCameraSeam.FreeFlyPose(v));
        Assert.Equal(new Vector3(1, 2, 3), pose.Origin);
        Assert.Equal(new Vector3(-10, 90, 0), pose.Angles);
        Assert.Null(CaptureCameraSeam.FreeFlyPose(new CaptureView(CaptureViewKind.FreeFly, "")));
    }

    private sealed class FakeDirector : ICameraDirector
    {
        public FakeDirector(bool pure) => IsTimePure = pure;
        public string Name => "campath";
        public bool IsTimePure { get; }
        public bool IsFirstPerson => false;
        public bool WantsCut => false;
        public void Enter(in CameraContext ctx, ViewPose? from) { }
        public void Exit() { }
        public ViewPose? Evaluate(in CameraContext ctx) => null;
        public void OnTimelineDiscontinuity() { }
    }

    private sealed class FakeSampler : IEntitySampler
    {
        public FakeSampler(bool addressable) => IsTimeAddressable = addressable;
        public bool IsTimeAddressable { get; }
        public void GetEntities(List<CameraEntity> into) { }
        public bool TrySample(int id, double time, out EntityPose pose)
        {
            pose = default;
            return false;
        }
    }

    [Fact]
    public void Seam_Script_Needs_T75_And_A_Deterministic_Binding()
    {
        Func<CaptureScriptRequest, CaptureScriptBinding?>? saved = CaptureCameraSeam.ScriptDirectorFactory;
        try
        {
            using var pb = new DemoPlayback(RecordWalker(72));
            var live = new FakeSampler(addressable: false);
            var req = new CaptureScriptRequest("/s/a.xgcs", pb, live);

            CaptureCameraSeam.ScriptDirectorFactory = null;
            Assert.False(CaptureCameraSeam.TryBindScript(req, out _, out string? e1));
            Assert.Contains("T75", e1);

            CaptureCameraSeam.ScriptDirectorFactory = _ => null;
            Assert.False(CaptureCameraSeam.TryBindScript(req, out _, out string? e2));
            Assert.Contains("could not be loaded", e2);

            // A time-pure director over the live sampler (answers only for "now") is refused...
            CaptureCameraSeam.ScriptDirectorFactory = _ => new CaptureScriptBinding(new FakeDirector(pure: true), null);
            Assert.False(CaptureCameraSeam.TryBindScript(req, out _, out string? e3));
            Assert.Contains("not deterministic", e3);

            // ...and so is an interactive director over a time-addressable one.
            CaptureCameraSeam.ScriptDirectorFactory = _ => new CaptureScriptBinding(new FakeDirector(pure: false), new FakeSampler(true));
            Assert.False(CaptureCameraSeam.TryBindScript(req, out _, out _));

            // The T75 shape: a time-pure director with its own demo-time sampler.
            var sampler = new FakeSampler(true);
            CaptureScriptRequest? seen = null;
            CaptureCameraSeam.ScriptDirectorFactory = r =>
            {
                seen = r;
                return new CaptureScriptBinding(new FakeDirector(pure: true), sampler);
            };
            Assert.True(CaptureCameraSeam.TryBindScript(req, out CaptureScriptBinding ok, out _));
            Assert.Same(sampler, ok.Sampler);
            CaptureScriptRequest got = seen!.Value;
            Assert.Equal("/s/a.xgcs", got.ScriptPath);
            Assert.Same(pb, got.Timeline);
        }
        finally
        {
            CaptureCameraSeam.ScriptDirectorFactory = saved;
        }
    }

    // ---------------------------------------------------------------------------------------------
    //  Wiring guards (the Godot side cannot be run here; these pin the call sites the capture depends on)
    // ---------------------------------------------------------------------------------------------

    private static string Source(params string[] rel)
    {
        Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
        return File.ReadAllText(Path.Combine(new[] { TestPaths.RepoRoot }.Concat(rel).ToArray()));
    }

    [Fact]
    public void Wiring_Capture_Forces_Single_Thread_And_Owns_The_Playhead()
    {
        string netGame = Source("game", "net", "NetGame.cs");
        int at = netGame.IndexOf("bool wantThreaded =", StringComparison.Ordinal);
        Assert.True(at >= 0);
        string decision = netGame.Substring(at, netGame.IndexOf(';', at) - at);
        Assert.Contains("!VideoCaptureHook.Active", decision);

        string replay = Source("game", "net", "NetGame.Replay.cs");
        Assert.Contains("if (!DriveCapture())", replay);
        Assert.Contains("RegisterCaptureCommands(cmd)", replay);
    }

    [Fact]
    public void Wiring_Capture_Profiler_Scopes_Are_Registered()
    {
        string profiler = Source("game", "client", "FrameProfiler.cs");
        Assert.Contains("\"capture\"", profiler);
        Assert.Contains("\"capture.runner\"", profiler);
        Assert.Contains("Prof.Sample(ProfScope)", Source("game", "VideoCaptureHook.cs"));
        Assert.Contains("Prof.Sample(ProfScope)", Source("game", "CaptureRunner.cs"));
    }
}
