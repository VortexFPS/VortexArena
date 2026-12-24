using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using VortexArena.Legacy;
using VortexArena.Legacy.Protocol;
using VortexArena.Legacy.Replay;
using VortexArena.Net.Replay;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// [T81] The legacy <c>.dem</c> timeline over the two bundled recordings (data/core.pk3dir/demos): the scan, seeking
/// both ways against linear play, the rate, pause and step, holding at the end, and what a seek costs. The maps of
/// the recordings are not part of the repository; nothing here needs them (the program runs, its traces hit nothing).
/// </summary>
public class LegacyDemoTimelineTests
{
    private const string Orchestra = "little-bot-orchestra.dem";
    private const string Keybench = "the-big-keybench.dem";

    private readonly ITestOutputHelper _output;
    public LegacyDemoTimelineTests(ITestOutputHelper output) => _output = output;

    // ---- the scan ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(Orchestra, 10201, 338.8)]
    [InlineData(Keybench, 35605, 592.5)]
    public void Scan_MeasuresTheBundledDemos(string name, int messages, double seconds)
    {
        string path = LegacyDemoRig.BundledDemo(name);
        Stopwatch sw = Stopwatch.StartNew();
        DpDemoIndex index = DpDemoIndex.Scan(path);
        _output.WriteLine($"{name}: scanned in {sw.Elapsed.TotalSeconds:0.000} s - {index.Messages} messages, {index.Stamps.Count} stamps, {index.Duration:0.000} s, tick {index.TickSeconds:0.0000} s");
        Assert.Null(index.Error);
        Assert.Equal(messages, index.Messages);
        Assert.Equal(seconds, index.Duration, 1);
        Assert.Single(index.Segments);
        Assert.InRange(index.TickSeconds, 1.0 / 31, 1.0 / 29);
        // The seed is the file's: a second scan agrees, so two playbacks of one recording make the same choices.
        Assert.Equal(index.Seed, DpDemoIndex.Scan(path).Seed);
        // Timeline seconds rise with the messages.
        for (int i = 1; i < index.Stamps.Count; i++)
            Assert.True(index.Stamps[i].Message > index.Stamps[i - 1].Message);
    }

    [Fact]
    public void Scan_JoinsTheLevelsOfARecordingIntoOneTimeline()
    {
        // Level 1: server time 10.0 .. 12.0; level 2 (the server restarted its clock): 1.0 .. 4.0; then a damaged tail.
        MemoryStream demo = SyntheticDemo(new[] { 10.0, 10.5, 11.0, 12.0, 1.0, 2.0, 3.0, 4.0 }, truncatedTail: true);
        DpDemoIndex index = DpDemoIndex.Scan(demo);
        Assert.NotNull(index.Error);   // the cut-off tail is reported; what came before is kept
        Assert.Equal(2, index.Segments.Count);
        Assert.Equal(5.0, index.Duration, 6);
        Assert.Equal(0, index.SegmentAt(1.9));
        Assert.Equal(1, index.SegmentAt(2.5));
        Assert.Equal(2.5, index.ToServerTime(3.5, out int segment), 6);
        Assert.Equal(1, segment);
        Assert.Equal(3.5, index.ToTimeline(1, 2.5), 6);
        Assert.Equal(4, index.Segments[1].FirstMessage);
        Assert.Equal(1, index.SegmentOfMessage(6));
        // Stepping lands on recorded frames, across the level boundary too.
        Assert.Equal(2.0, index.StepFrom(1.9, 0), 6);
        Assert.Equal(3.0, index.StepFrom(2.0, 2), 6);
        Assert.Equal(0.0, index.StepFrom(0.6, -5), 6);
        // A different file seeds differently.
        Assert.NotEqual(index.Seed, DpDemoIndex.Scan(SyntheticDemo(new[] { 10.0, 10.5 }, false)).Seed);
    }

    // ---- seeking lands where linear play does -------------------------------------------------------------------

    /// <summary>
    /// The heart of it: the state after seeking BACK to t (a restart and a silent read forward) is the state linear
    /// play reaches at t - the engine's entity frames, the client state, the cvar store, and every global and entity
    /// field of the client program, which ran its CSQC_Init and parsed every message again on the way. Without
    /// warm-up frames and without drawing on either side: this is the READ half of the bar, exact to the bit. (The
    /// drawn half - the picture - is <see cref="Seek_DrawsThePictureOfLinearPlay"/>.)
    /// </summary>
    [Theory]
    [InlineData(Orchestra, 20.0)]
    [InlineData(Keybench, 20.0)]
    public void SeekBack_ReachesTheStateOfLinearPlay(string name, double target)
    {
        string path = LegacyDemoRig.BundledDemo(name);
        DpDemoIndex index = DpDemoIndex.Scan(path);
        using LegacyDemoRig linear = new(path, index);
        double reached = linear.PlayTo(target);
        List<string> expected = LegacyDemoRig.Fingerprint(linear.Session, cvars: linear.Cvars);

        using LegacyDemoRig seeking = new(path, index, warmupSeconds: 0);
        seeking.PlayTo(target * 2);
        Stopwatch sw = Stopwatch.StartNew();
        Assert.True(seeking.Timeline.Seek(reached));
        _output.WriteLine($"{name}: back to {reached:0.000} s in {sw.Elapsed.TotalSeconds:0.000} s ({seeking.Timeline.LastSeek})");
        Assert.True(seeking.Timeline.LastSeek.Restarted);
        Assert.Equal(2, seeking.SessionsStarted);
        Assert.Equal(reached, seeking.Timeline.Time, 6);
        List<string> actual = LegacyDemoRig.Fingerprint(seeking.Session, cvars: seeking.Cvars);
        Assert.True(expected.SequenceEqual(actual), LegacyDemoRig.Diff(expected, actual));
        Assert.True(expected.Count > 1000, $"the fingerprint holds the program's memory ({expected.Count} lines)");
    }

    [Fact]
    public void SeekForward_ReachesTheStateOfLinearPlay()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        DpDemoIndex index = DpDemoIndex.Scan(path);
        using LegacyDemoRig linear = new(path, index);
        double reached = linear.PlayTo(45);

        using LegacyDemoRig seeking = new(path, index, warmupSeconds: 0);
        seeking.PlayTo(5);
        Assert.True(seeking.Timeline.Seek(reached));
        Assert.False(seeking.Timeline.LastSeek.Restarted);
        Assert.Equal(1, seeking.SessionsStarted);
        List<string> expected = LegacyDemoRig.Fingerprint(linear.Session, cvars: linear.Cvars), actual = LegacyDemoRig.Fingerprint(seeking.Session, cvars: seeking.Cvars);
        Assert.True(expected.SequenceEqual(actual), LegacyDemoRig.Diff(expected, actual));
    }

    /// <summary>
    /// The owner's bar as the game meets it - both sides DRAWING every frame, as the game always does: the first
    /// frame drawn after a seek (back, and forward) puts on screen what linear play puts on screen at that instant -
    /// every entity the program submits (model, place, pose, frame, look), every view property, every HUD text,
    /// picture and fill - and the networked state and the cvar store agree. The program's memory is NOT compared
    /// here: which entity NUMBERS its drawing allocated depends on how many frames it drew (a seek draws only its
    /// warm-up), so the one thing normalised in the picture is the number of the entity a model is tagged to.
    /// Without the warm-up the picture differed: Xonotic's zoom smoothing starts from "zoomed in" in a program that
    /// never drew, and the first half second after a seek had a different field of view.
    /// </summary>
    [Theory]
    [InlineData(15.0, 30.0)]   // back: a restart
    [InlineData(100.0, 30.0)]  // forward, from 30 s
    [InlineData(200.0, 230.0)] // back, longer
    public void Seek_DrawsThePictureOfLinearPlay(double target, double from)
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        DpDemoIndex index = DpDemoIndex.Scan(path);
        using LegacyDemoRig linear = new(path, index);
        double reached = linear.PlayTo(target, draw: true);
        using LegacyDemoRig seeking = new(path, index);
        seeking.PlayTo(from, draw: true);
        Assert.True(seeking.Timeline.Seek(reached));
        Assert.Equal(target < from, seeking.Timeline.LastSeek.Restarted);
        Assert.Equal(reached, seeking.Timeline.Time, 6);

        List<string> expectedState = LegacyDemoRig.Fingerprint(linear.Session, programMemory: false, cvars: linear.Cvars);
        List<string> actualState = LegacyDemoRig.Fingerprint(seeking.Session, programMemory: false, cvars: seeking.Cvars);
        Assert.True(expectedState.SequenceEqual(actualState), "networked state and cvars:\n" + LegacyDemoRig.Diff(expectedState, actualState));

        // The next frame, drawn on both: the picture.
        linear.Presentation.PictureLog = new();
        seeking.Presentation.PictureLog = new();
        linear.Frame(draw: true);
        seeking.Frame(draw: true);
        Assert.Equal(linear.Timeline.Time, seeking.Timeline.Time, 9);
        List<string> expected = Normalise(linear.Presentation.PictureLog), actual = Normalise(seeking.Presentation.PictureLog);
        _output.WriteLine($"{expected.Count} picture lines; seek {seeking.Timeline.LastSeek}");
        Assert.True(expected.Count > 20, "the frame draws something: " + string.Join(" | ", expected));
        Assert.True(expected.SequenceEqual(actual), "the picture:\n" + LegacyDemoRig.Diff(expected, actual));
        Assert.Equal(0, seeking.Session.FramesFaulted);

        static List<string> Normalise(List<string> picture) =>
            picture.Select(line => System.Text.RegularExpressions.Regex.Replace(line, @" t\d+/", " t#/")).ToList();
    }

    /// <summary>The same seek without the warm-up lands on a different field of view: what the warm-up is for.</summary>
    [Fact]
    public void Seek_WithoutWarmup_StartsTheProgramsSmoothingOver()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        DpDemoIndex index = DpDemoIndex.Scan(path);
        using LegacyDemoRig linear = new(path, index);
        double reached = linear.PlayTo(15, draw: true);
        using LegacyDemoRig seeking = new(path, index, warmupSeconds: 0);
        seeking.PlayTo(30, draw: true);
        Assert.True(seeking.Timeline.Seek(reached));
        linear.Presentation.PictureLog = new();
        seeking.Presentation.PictureLog = new();
        linear.Frame(draw: true);
        seeking.Frame(draw: true);
        static string? Fov(List<string> picture) => picture.LastOrDefault(l => l.StartsWith("view 8 ", StringComparison.Ordinal));
        Assert.NotNull(Fov(linear.Presentation.PictureLog));
        Assert.NotEqual(Fov(linear.Presentation.PictureLog), Fov(seeking.Presentation.PictureLog));
    }

    [Fact]
    public void Seek_RaisesOneDiscontinuityAndSilencesTheSkippedSpan()
    {
        using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo(Orchestra));
        rig.PlayTo(2);
        List<ReplayDiscontinuity> seen = new();
        rig.Timeline.Discontinuity += seen.Add;
        int generation = rig.Timeline.DiscontinuityGeneration;
        rig.Presentation.ResetCounts();
        Assert.True(rig.Timeline.Seek(120));
        Dictionary<string, long> quiet = new(rig.Presentation.Calls);
        rig.Presentation.ResetCounts();
        Assert.True(rig.Timeline.Seek(10));
        rig.Presentation.ResetCounts();
        rig.PlayTo(120);
        Dictionary<string, long> heard = new(rig.Presentation.Calls);
        static long Sounds(Dictionary<string, long> calls) => calls.Where(c => c.Key.EndsWith("Start", StringComparison.Ordinal) || c.Key.Contains("Particle", StringComparison.Ordinal)).Sum(c => c.Value);
        _output.WriteLine($"one-shot sounds and effects: seeking {Sounds(quiet)}, playing the same span {Sounds(heard)}");
        Assert.Equal(0, Sounds(quiet));
        Assert.True(Sounds(heard) > 0, "linear play over the same span starts sounds or effects: " + string.Join(", ", heard.Keys));

        Assert.Equal(2, seen.Count);
        Assert.Equal(ReplayDiscontinuityKind.Seek, seen[0].Kind);
        Assert.Equal(generation + 1, seen[0].Generation);
        Assert.Equal(120, seen[0].ToSeconds, 3);
        Assert.Equal(10, seen[1].ToSeconds, 3);
        Assert.Equal(generation + 2, rig.Timeline.DiscontinuityGeneration);
    }

    // ---- rate, pause, step, the end -----------------------------------------------------------------------------

    [Fact]
    public void Speed_ScalesThePlayheadWithTheViewersTimescale()
    {
        using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo(Orchestra));
        rig.PlayTo(10);
        double Advance(int frames)
        {
            double from = rig.Timeline.Time;
            for (int i = 0; i < frames; i++) rig.Frame();
            return rig.Timeline.Time - from;
        }
        Assert.InRange(Advance(120), 1.9, 2.1);   // 2 s of frames at 1x
        rig.Timeline.SetSpeed(2);
        Assert.Equal(2f, rig.Timeline.Speed);
        Assert.InRange(Advance(120), 3.9, 4.1);
        rig.Timeline.SetSpeed(0.25f);
        Assert.InRange(Advance(120), 0.45, 0.55);
        rig.Timeline.SetSpeed(1);
        // host_timescale (slowmo) is the viewer's too: DarkPlaces scales a demo's client frame by it.
        rig.Cvars.Set("host_timescale", "0.5");
        Assert.InRange(Advance(120), 0.95, 1.05);
        rig.Timeline.SetSpeed(2);
        Assert.InRange(Advance(120), 1.9, 2.1);
        rig.Cvars.Set("host_timescale", "1");
    }

    [Fact]
    public void SetSpeed_PausesAtZeroClampsAndRefusesRewind()
    {
        using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo(Orchestra));
        rig.PlayTo(5);
        rig.Timeline.SetSpeed(10);
        Assert.Equal(LegacyDemoTimeline.MaxSpeed, rig.Timeline.Speed);
        rig.Timeline.SetSpeed(0.01f);
        Assert.Equal(LegacyDemoTimeline.MinSpeed, rig.Timeline.Speed);
        rig.Timeline.SetSpeed(float.NaN);
        Assert.Equal(LegacyDemoTimeline.MinSpeed, rig.Timeline.Speed);
        // Smooth rewind would restart the playback every frame: refused, rate and state kept.
        rig.Timeline.SetSpeed(-1);
        Assert.Equal(LegacyDemoTimeline.MinSpeed, rig.Timeline.Speed);
        Assert.False(rig.Timeline.Paused);
        rig.Timeline.SetSpeed(0);
        Assert.True(rig.Timeline.Paused);
        Assert.Equal(LegacyDemoTimeline.MinSpeed, rig.Timeline.Speed);
        double held = rig.Timeline.Time;
        for (int i = 0; i < 30; i++) rig.Frame();
        Assert.Equal(held, rig.Timeline.Time);
        rig.Timeline.SetSpeed(1);
        Assert.False(rig.Timeline.Paused);
        for (int i = 0; i < 30; i++) rig.Frame();
        Assert.True(rig.Timeline.Time > held);
    }

    [Fact]
    public void Step_MovesByRecordedFramesAndPauses()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        DpDemoIndex index = DpDemoIndex.Scan(path);
        using LegacyDemoRig rig = new(path, index);
        rig.PlayTo(8);
        List<ReplayDiscontinuity> seen = new();
        rig.Timeline.Discontinuity += seen.Add;
        double from = rig.Timeline.Time;
        Assert.True(rig.Timeline.Step(3));
        Assert.True(rig.Timeline.Paused);
        double stepped = rig.Timeline.Time;
        // The first step finishes the frame the playhead is in, the next two are whole recorded frames.
        Assert.InRange(stepped - from, 2 * index.TickSeconds + 1e-6, 3 * index.TickSeconds + 1e-6);
        Assert.Empty(seen);                    // forward steps play through: no jump
        Assert.Equal(1, rig.SessionsStarted);

        // A step lands where a seek to the same instant does: the same frames read, the same program state.
        using LegacyDemoRig seeking = new(path, index, warmupSeconds: 0);
        seeking.PlayTo(2);
        Assert.True(seeking.Timeline.Seek(stepped));
        List<string> expected = LegacyDemoRig.Fingerprint(seeking.Session), actual = LegacyDemoRig.Fingerprint(rig.Session);
        Assert.True(expected.SequenceEqual(actual), LegacyDemoRig.Diff(expected, actual));

        double back = rig.Timeline.Index.StepFrom(rig.Timeline.Time, -1);
        Assert.True(rig.Timeline.Step(-1));
        Assert.Equal(back, rig.Timeline.Time, 4);
        Assert.True(rig.Timeline.Paused);      // the restart keeps the pause
        Assert.Equal(2, rig.SessionsStarted);
        Assert.Equal(ReplayDiscontinuityKind.Step, Assert.Single(seen).Kind);
        for (int i = 0; i < 10; i++) rig.Frame();
        Assert.Equal(back, rig.Timeline.Time, 4);
    }

    [Fact]
    public void Step_AtLevelChange_StopsOnTheFirstFrameOfTheNewLevel()
    {
        using LegacyDemoRig rig = LegacyDemoRig.Spliced(Orchestra, split: 360, resume: 0, end: 660);
        DpDemoIndex index = rig.Timeline.Index;
        double change = index.Segments[1].TimelineOffset;
        Assert.True(rig.Timeline.Seek(change - index.TickSeconds / 2));
        Assert.Equal(1, rig.Session.LevelsBegun);
        Assert.True(rig.Timeline.Step(1));
        Assert.Equal(change, rig.Timeline.Time, 6);
        Assert.Equal(2, rig.Session.LevelsBegun);
        Assert.True(rig.Timeline.Step(1));
        Assert.Equal(change + index.TickSeconds, rig.Timeline.Time, 5);
    }

    /// <summary>
    /// On the larger recording only about half the messages begin with their stamp, so the index sees only every
    /// other frame in places. A forward step goes by the session's own parse and moves exactly one recorded frame.
    /// </summary>
    [Fact]
    public void Step_OnKeybench_NeverSkipsARecordedFrame()
    {
        using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo(Keybench));
        rig.PlayTo(20);
        double tick = rig.Timeline.TickSeconds;
        double last = rig.Timeline.Time;
        for (int i = 0; i < 60; i++)
        {
            Assert.True(rig.Timeline.Step(1));
            double now = rig.Timeline.Time;
            Assert.InRange(now - last, 1e-6, 1.5 * tick);
            Assert.Equal(rig.Session.Clock.Time, rig.Session.Clock.ServerPrevTime, 6);   // on a recorded stamp
            last = now;
        }
    }

    /// <summary>
    /// Paused, or held on the last frame, the recording's clock stands still but the program keeps drawing; its
    /// "real time" (gettime, and the one-second wait before a freed entity number is used again) keeps running, as
    /// DarkPlaces' realtime does. On the recording's clock alone, every frame's freed entities stayed too young to
    /// reuse and the program's entity count grew every frame.
    /// </summary>
    [Fact]
    public void Paused_TheProgramsRealTimeRunsAndItsEntitiesDoNotGrow()
    {
        using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo(Orchestra));
        rig.PlayTo(20, draw: true);
        rig.Timeline.Paused = true;
        double clock = rig.Timeline.Time;
        double real = rig.Session.DemoRealTime!.Value;
        for (int i = 0; i < 120; i++) rig.Frame(draw: true);
        int edicts = rig.Session.Host!.Vm.NumEdicts;
        for (int i = 0; i < 600; i++) rig.Frame(draw: true);
        Assert.Equal(clock, rig.Timeline.Time);
        Assert.InRange(rig.Session.DemoRealTime!.Value - real, 11.9, 12.1);   // 720 frames of 1/60 s
        Assert.InRange(rig.Session.Host!.Vm.NumEdicts, 0, edicts + 8);
        Assert.Equal(0, rig.Session.FramesFaulted);
    }

    [Fact]
    public void End_HoldsTheLastFrameAndCanBeSoughtBackFrom()
    {
        using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo(Orchestra));
        rig.PlayTo(1);
        Assert.True(rig.Timeline.Seek(rig.Timeline.Duration));
        for (int i = 0; i < 10; i++) rig.Frame();
        Assert.True(rig.Timeline.EndReached, $"time {rig.Timeline.Time} of {rig.Timeline.Duration} {rig.Timeline.LastSeek} msgs {rig.Session.DemoMessages} of {rig.Timeline.Index.Messages} playing {rig.Session.DemoPlaying} clock {rig.Session.Clock.Time} server {rig.Session.Clock.ServerTime}");
        Assert.True(rig.Session.DemoAtEnd);
        Assert.Equal(DpClientState.Connected, rig.Session.Client.State);
        Assert.Equal(rig.Timeline.Duration, rig.Timeline.Time, 2);
        Assert.True(rig.Timeline.Seek(30));
        Assert.False(rig.Timeline.EndReached);
        Assert.Equal(30, rig.Timeline.Time, 3);
        for (int i = 0; i < 10; i++) rig.Frame();
        Assert.True(rig.Timeline.Time > 30, $"time {rig.Timeline.Time} paused {rig.Timeline.Paused} end {rig.Session.DemoAtEnd} speed {rig.Timeline.Speed} clock {rig.Session.Clock.Time} server {rig.Session.Clock.ServerTime} scale {rig.Session.Clock.ClientTimeScale} msgs {rig.Session.DemoMessages} sessions {rig.SessionsStarted}");
    }

    [Fact]
    public void End_WithoutHold_EndsTheConnectionAsBefore()
    {
        using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo(Orchestra), holdAtEnd: false);
        rig.Timeline.SetSpeed(4);
        rig.PlayTo(double.MaxValue, dt: 0.05);
        Assert.False(rig.Session.DemoPlaying);
        Assert.True(rig.Timeline.EndReached);
    }

    // ---- what a seek costs --------------------------------------------------------------------------------------

    /// <summary>
    /// Measured, not asserted beyond a generous ceiling (machines differ): a backward seek is a restart plus a silent
    /// read up to the target, so its cost grows with the target. The spec (§19) budgets 2 s for the worst case, a
    /// restart to just before the end of the longer recording, including the usual warm-up draws.
    /// </summary>
    [Fact]
    public void SeekCost_IsLogged()
    {
        foreach (string name in new[] { Orchestra, Keybench })
        {
            using LegacyDemoRig rig = new(LegacyDemoRig.BundledDemo(name));
            rig.PlayTo(1);
            Assert.True(rig.Timeline.Seek(rig.Timeline.Duration));
            LegacySeekReport toEnd = rig.Timeline.LastSeek;
            Assert.True(rig.Timeline.Seek(rig.Timeline.Duration - 1));
            LegacySeekReport nearEnd = rig.Timeline.LastSeek;
            Assert.True(rig.Timeline.Seek(rig.Timeline.Duration / 2));
            LegacySeekReport toMiddle = rig.Timeline.LastSeek;
            _output.WriteLine($"{name}: to the end {toEnd.Seconds:0.000} s ({toEnd.MessagesRead} messages, {toEnd.MessagesRead / Math.Max(toEnd.Seconds, 1e-9):0} a second); " +
                $"back one second {nearEnd.Seconds:0.000} s ({nearEnd.MessagesRead} messages); " +
                $"back to the middle {toMiddle.Seconds:0.000} s ({toMiddle.MessagesRead} messages)" +
                (nearEnd.Seconds > 2 ? " - backward seek OVER the 2 s budget" : ""));
            Assert.True(nearEnd.Restarted);
            Assert.True(toMiddle.Restarted);
            Assert.InRange(toEnd.Seconds, 0, 60);
            Assert.InRange(nearEnd.Seconds, 0, 60);
        }
    }

    // ---- the pieces underneath ----------------------------------------------------------------------------------

    [Fact]
    public void Clock_ClientTimeScaleScalesAfterTheFrameClamp()
    {
        DpClientClock clock = new() { Demo = true };
        clock.ClientTimeScale = 0.5;
        double before = clock.Time;
        clock.Advance(0.05);
        Assert.Equal(before + 0.025, clock.Time, 9);
        clock.Advance(1.0);                       // clamped to 0.1, then scaled
        Assert.Equal(before + 0.075, clock.Time, 9);
        clock.ClientTimeScale = double.NaN;       // nonsense counts as 1
        clock.Advance(0.01);
        Assert.Equal(before + 0.085, clock.Time, 9);
        clock.JumpTo(42);
        Assert.Equal(42, clock.Time);
        Assert.Equal(42, clock.OldTime);
        clock.JumpTo(double.PositiveInfinity);
        Assert.Equal(42, clock.Time);
    }

    [Theory]
    [InlineData(double.NaN, 5.0, 5.0)]   // the first stamp of a level
    [InlineData(5.0, 5.0333, 5.0)]      // within a frame: the parse sees the previous stamp, as DarkPlaces' cl.time
    [InlineData(5.0, 5.5, 5.5)]         // a gap: the clock jumped
    [InlineData(5.0, 4.0, 4.0)]         // backwards
    public void DeterministicDemoTime_DependsOnTheRecordingOnly(double previous, double stamp, double expected)
        => Assert.Equal(expected, LegacyClientSession.DeterministicDemoTime(previous, stamp));

    [Theory]
    [InlineData("demo_seek 0\n", true)]
    [InlineData("echo hi; DEMO_SPEED 4\n", true)]
    [InlineData("echo \"demo_seek 0; ok\"\n", false)]
    [InlineData("set demo_seek 1\n", false)]
    [InlineData("cl_cmd foo\nseta x 1\n", false)]
    [InlineData("   ;;  demo_restart", true)]
    public void StuffedText_NamingAPlaybackCommandIsRecognised(string text, bool refused)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase) { "demo_seek", "demo_speed", "demo_restart" };
        Assert.Equal(refused, LegacyClientSession.NamesRefusedCommand(text, names));
    }

    [Fact]
    public void MixSeed_SpreadsEveryInput()
    {
        HashSet<int> seen = new();
        for (int m = 0; m < 50; m++)
            for (long t = -1; t < 4; t++)
                Assert.True(seen.Add(LegacyClientSession.MixSeed(1234, m, t)));
        Assert.Equal(LegacyClientSession.MixSeed(7, 8, 9), LegacyClientSession.MixSeed(7, 8, 9));
    }

    // A DarkPlaces .dem: a track line, then blocks of (length, three view angles, message). Each message here is one
    // svc_time and nothing else; with truncatedTail the file ends inside a block.
    internal static MemoryStream SyntheticDemo(IReadOnlyList<double> stamps, bool truncatedTail)
    {
        MemoryStream ms = new();
        BinaryWriter w = new(ms);
        w.Write("-1\n"u8.ToArray());
        foreach (double t in stamps)
        {
            w.Write(5);
            w.Write(0f); w.Write(0f); w.Write(0f);
            w.Write((byte)Svc.Time);
            w.Write((float)t);
        }
        if (truncatedTail) w.Write(new byte[] { 9, 0 });
        w.Flush();
        ms.Position = 0;
        return ms;
    }
}
