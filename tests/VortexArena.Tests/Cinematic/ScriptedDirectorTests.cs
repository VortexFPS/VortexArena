using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using VortexArena.Net;
using VortexArena.Net.Camera;
using VortexArena.Net.Capture;
using VortexArena.Net.Cinematic;
using VortexArena.Net.Demo;
using Xunit;
using static VortexArena.Tests.Cinematic.CinematicTestKit;

namespace VortexArena.Tests.Cinematic;

/// <summary>[T75] The scripted director, the time-addressable demo sampler, the replay clock map and the capture seam.</summary>
[Collection("CaptureScriptFactory")] // sets CaptureCameraSeam.ScriptDirectorFactory (a static), like the T65 tests
public class ScriptedDirectorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "va-campath-" + Guid.NewGuid().ToString("N"));

    public ScriptedDirectorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private static CinematicScript TwoShots(ShotTransition second, double blend = 0)
    {
        var s = new CinematicScript();
        s.Shots.Add(PathShot(0, 5, Key(0, 0, 0, 0), Key(5, 50, 0, 0)));
        s.Shots.Add(new CinematicShot
        {
            Start = 5, End = 10, Source = ShotSourceNames.Static, Transition = second, BlendSeconds = blend,
            Keys = { Key(5, 900, 0, 0) },
        });
        return s;
    }

    private static ViewPose? Run(ScriptedDirector d, double hostTime, IEntitySampler? sampler = null, int followed = 0)
        => d.Evaluate(new CameraContext(hostTime, 1 / 60f, sampler ?? new FnSampler(), NullWorldQuery.Instance, followed));

    [Fact]
    public void Reports_A_Cut_When_A_Cut_Shot_Begins_And_After_A_Seek_But_Not_Into_A_Blend()
    {
        CinematicScript script = TwoShots(ShotTransition.Cut);
        var d = new ScriptedDirector(() => script);
        Assert.True(d.IsTimePure);
        Assert.Equal("campath", d.Name);
        d.Enter(default, null);
        Run(d, 1);
        Assert.False(d.WantsCut);
        Run(d, 4.9);
        Assert.False(d.WantsCut);
        Run(d, 5.1);
        Assert.True(d.WantsCut);   // into the cut shot
        Run(d, 5.2);
        Assert.False(d.WantsCut);
        d.OnTimelineDiscontinuity();
        Run(d, 2);
        Assert.True(d.WantsCut);   // a seek
        Assert.Equal(0, d.LastShot);

        script = TwoShots(ShotTransition.Blend, 1);
        Run(d, 4.9);
        Run(d, 5.1);
        Assert.False(d.WantsCut);  // a blend is entered smoothly
        Run(d, 4.9);
        d.OnTimelineDiscontinuity();
        Run(d, 7);                 // a seek past the blend window lands on the new shot: a cut
        Assert.True(d.WantsCut);
    }

    [Fact]
    public void No_Script_Means_No_Opinion()
    {
        var d = new ScriptedDirector(() => null);
        Assert.Null(Run(d, 1));
        var core = new CameraDirectorCore();
        core.Register(d);
        Assert.Null(core.HostFrame("campath", new CameraContext(1, 0.016f, new FnSampler(), NullWorldQuery.Instance), true, null, true, 0.3f));
    }

    [Fact]
    public void Host_Clock_Is_Mapped_To_Demo_Time_And_A_Now_Sampler_Is_Asked_At_Host_Time()
    {
        // The host clock runs 100 s ahead of demo time (a replay world's snapshot stamps).
        var script = new CinematicScript();
        script.Shots.Add(Follow(0, 10, 3, FollowView.FirstPerson));
        var live = new FnSampler { Addressable = false };
        live.Entities[3] = t => new EntityPose(new Vector3((float)t, 0, 0), Vector3.Zero, Vector3.Zero);
        var d = new ScriptedDirector(() => script) { DemoTimeOf = t => t - 100 };
        ViewPose p = Run(d, 104, live)!.Value;
        Assert.Equal(4.0, d.LastDemoTime);
        Assert.Equal(104f, p.Origin.X);            // asked at host time: what the live table holds "now"
        Assert.All(live.Asked, t => Assert.Equal(104.0, t));

        // With a demo-time sampler the director asks it in demo time instead.
        var demoTime = new FnSampler();
        demoTime.Entities[3] = t => new EntityPose(new Vector3((float)t, 0, 0), Vector3.Zero, Vector3.Zero);
        d.DemoSampler = demoTime;
        Assert.Equal(4f, Run(d, 104, live)!.Value.Origin.X);
    }

    [Fact]
    public void First_Person_Shots_Report_Their_Subject_And_The_Eye_Only_For_The_Follow_Target()
    {
        var script = new CinematicScript();
        script.Shots.Add(Follow(0, 10, 3, FollowView.FirstPerson));
        var s = new FnSampler();
        s.Entities[3] = t => new EntityPose(Vector3.Zero, Vector3.Zero, Vector3.Zero);
        var d = new ScriptedDirector(() => script);
        Run(d, 1, s, followed: 0);
        Assert.Equal(3, d.FirstPersonSubject);
        Assert.False(d.IsFirstPerson);
        Run(d, 1, s, followed: 3);
        Assert.True(d.IsFirstPerson);
    }

    [Fact]
    public void Director_Shots_Resolve_Through_The_Host_But_Never_Back_To_Campath()
    {
        var script = new CinematicScript();
        script.Shots.Add(new CinematicShot { Start = 0, End = 10, Source = ShotSourceNames.Director, Director = "campath" });
        var core = new CameraDirectorCore();
        core.Register(new FreeFlyDirector());
        var d = new ScriptedDirector(() => script);
        d.UseDirectorsOf(core);
        core.Register(d);
        Assert.Null(Run(d, 1)); // itself: refused (it would recurse); free fly: not time-pure
    }

    [Fact]
    public void A_Director_Shot_Naming_The_Mod_Director_Is_Refused_And_Leaves_The_Mods_Cut_Alone()
    {
        // [T75 review] The mod director presents whatever a WASM mod pushed last: not a function of t. A script that
        // named it would make EvaluateAt depend on mod activity, and evaluating it would eat the mod's next cut.
        var script = new CinematicScript();
        script.Shots.Add(new CinematicShot { Start = 0, End = 10, Source = ShotSourceNames.Director, Director = ModPoseDirector.DirectorName });
        var core = new CameraDirectorCore();
        var mod = new ModPoseDirector();
        core.Register(mod);
        var d = new ScriptedDirector(() => script);
        d.UseDirectorsOf(core);
        core.Register(d);
        mod.Present(new ViewPose(new Vector3(1, 2, 3), Vector3.Zero, 90), cut: true);
        Assert.Null(Run(d, 1));
        Assert.False(CameraDirectorCore.CanEvaluateDeterministically(mod, EmptyEntitySampler.Instance));
        mod.Evaluate(new CameraContext(0, 0.1f, EmptyEntitySampler.Instance, NullWorldQuery.Instance));
        Assert.True(mod.WantsCut); // still pending: the script never touched it
    }

    // =====================================================================================
    //  DemoTimeEntitySampler over a recorded demo
    // =====================================================================================

    [Fact]
    public void Demo_Sampler_Answers_Any_Time_The_Same_Whatever_The_Order()
    {
        byte[] demo = RecordDemo(400, teleportAt: 250);
        using DemoTimeEntitySampler a = SamplerOver(demo);
        Assert.True(a.IsTimeAddressable);
        var times = new List<double>();
        for (int i = 0; i < 300; i++)
            times.Add(i * 0.0181);
        var forward = new Dictionary<double, EntityPose>();
        int id = DemoPlayback.RemapId(1);
        foreach (double t in times)
        {
            Assert.True(a.TrySample(id, t, out EntityPose p), $"t={t}");
            forward[t] = p;
        }

        // A fresh sampler asked in shuffled order, with jumps far back and forth between questions.
        using DemoTimeEntitySampler b = SamplerOver(demo);
        var rng = new Random(7);
        var order = new List<double>(times);
        for (int i = order.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }
        foreach (double t in order)
        {
            b.TrySample(id, rng.NextDouble() * 5.5, out _);
            Assert.True(b.TrySample(id, t, out EntityPose p));
            Assert.Equal(forward[t], p);
        }
        Assert.True(b.Seeks > 0);
    }

    [Fact]
    public void Demo_Sampler_Matches_The_Recording_And_Carries_View_Angles()
    {
        byte[] demo = RecordDemo(300);
        using DemoTimeEntitySampler s = SamplerOver(demo);
        int id1 = DemoPlayback.RemapId(1), id2 = DemoPlayback.RemapId(2);
        Assert.True(s.TrySample(id1, 100 / TickRate, out EntityPose at));
        Near(P1(100), at.Origin);
        Assert.NotNull(at.ViewAngles);
        Near(new Vector3(-10f + 100 * 0.05f, 50f, 0), at.ViewAngles!.Value, 0.02f);
        Assert.True(s.TrySample(id1, 100.5 / TickRate, out EntityPose half));
        Near((P1(100) + P1(101)) * 0.5f, half.Origin, 0.01f);   // blended between ticks like the replay host
        Assert.True(s.TrySample(id2, 0, out EntityPose b));
        Near(P2(0), b.Origin);
        Assert.False(s.TrySample(1, 1, out _));                  // a live viewer id: not in the recording
        Assert.False(s.TrySample(id1, double.NaN, out _));
        var list = new List<CameraEntity>();
        s.GetEntities(list);
        Assert.Equal(new[] { id1, id2 }, list.ConvertAll(e => e.Id));

        // v2-style demo with no view angles: the pose has none.
        using DemoTimeEntitySampler noView = SamplerOver(RecordDemo(100, viewAngles: false));
        Assert.True(noView.TrySample(id1, 0.5, out EntityPose nv));
        Assert.Null(nv.ViewAngles);
    }

    [Fact]
    public void Demo_Sampler_Does_Not_Blend_Across_A_Recorded_Teleport()
    {
        using DemoTimeEntitySampler s = SamplerOver(RecordDemo(300, teleportAt: 150));
        int id = DemoPlayback.RemapId(1);
        Assert.True(s.TrySample(id, 149.5 / TickRate, out EntityPose p));
        Near(P1(149), p.Origin); // held, not dragged half way across the map
    }

    [Fact]
    public void Demo_Sampler_Sweeping_Forward_Seeks_Once()
    {
        using DemoTimeEntitySampler s = SamplerOver(RecordDemo(400));
        int id = DemoPlayback.RemapId(1);
        for (int f = 0; f < 300; f++)
        {
            double t = 1.0 + f / 60.0;
            for (int k = 0; k < 20; k++) // a chase window's worth of look-back every frame
                s.TrySample(id, t - k / 72.0, out _);
        }
        Assert.Equal(1, s.Seeks);
    }

    [Fact]
    public void Replay_Clock_Maps_Snapshot_Stamps_Back_To_Demo_Time()
    {
        using var pb = new DemoPlayback(new MemoryStream(RecordDemo(300)));
        Assert.Equal(0.0, pb.DemoSecondsAtReplayTime(5f));       // no history: the playhead
        var into = new Dictionary<int, NetEntityState>();
        float world = 500f;
        for (int i = 0; i < 30; i++)
        {
            pb.Advance(1 / 60.0);
            into.Clear();
            pb.CopyEntities(into, world);
            world += 1 / 72f;
        }
        double playhead = pb.Time;
        Assert.Equal(playhead, pb.DemoSecondsAtReplayTime(world - 1 / 72f), 6);     // the newest stamp
        double older = pb.DemoSecondsAtReplayTime(world - 11 / 72f);
        Assert.InRange(playhead - older, 9.5 / 60, 10.5 / 60);                       // ten snapshots back
        // Paused: every new stamp maps to the same instant (the camera holds still while the world clock runs).
        pb.Paused = true;
        for (int i = 0; i < 10; i++)
        {
            into.Clear();
            pb.CopyEntities(into, world);
            world += 1 / 72f;
        }
        Assert.Equal(playhead, pb.DemoSecondsAtReplayTime(world - 1 / 72f), 6);
        Assert.Equal(playhead, pb.DemoSecondsAtReplayTime(world - 5 / 72f), 6);
    }

    // =====================================================================================
    //  The capture seam
    // =====================================================================================

    private string WriteDemo(out byte[] bytes)
    {
        bytes = RecordDemo(400);
        string path = Path.Combine(_dir, "duel.xgd");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string WriteScript(CinematicScript s, string name = "cam.xgcs")
    {
        string path = Path.Combine(_dir, name);
        Assert.Null(CinematicScriptIo.WriteFile(s, path));
        return path;
    }

    [Fact]
    public void Capture_Binds_A_Script_Deterministically_Over_The_Demo_File()
    {
        string demoPath = WriteDemo(out byte[] bytes);
        var script = new CinematicScript();
        script.Shots.Add(PathShot(1, 3, Key(1, 0, 0, 100, yaw: 0, lookAt: 1), Key(3, 300, 0, 100, yaw: 90)));
        script.Shots.Add(Follow(3, 5, 1, FollowView.FirstPerson));
        string scriptPath = WriteScript(script);

        Func<CaptureScriptRequest, CaptureScriptBinding?>? savedFactory = CaptureCameraSeam.ScriptDirectorFactory;
        Func<string, CaptureTimeRange?>? savedSpan = CaptureCameraSeam.ScriptSpanResolver;
        var log = new List<string>();
        try
        {
            CinematicCapture.Install(log.Add);
            using var timeline = new DemoPlayback(new MemoryStream(bytes));
            var live = new FnSampler { Addressable = false };
            var request = new CaptureScriptRequest(scriptPath, timeline, live, demoPath);
            Assert.True(CaptureCameraSeam.TryBindScript(request, out CaptureScriptBinding binding, out string? error), error);
            Assert.IsType<ScriptedDirector>(binding.Director);
            Assert.IsType<DemoTimeEntitySampler>(binding.Sampler);
            Assert.True(CameraDirectorCore.CanEvaluateDeterministically(binding.Director, binding.Sampler!));

            // Two "renders": the same host times give the same poses, in any order.
            var director = (ScriptedDirector)binding.Director;
            director.DemoTimeOf = null; // drive it in demo time directly (no replay world in this test)
            var first = new List<ViewPose>();
            for (int f = 0; f < 240; f++)
                first.Add(Run(director, 1 + f / 60.0, binding.Sampler)!.Value);
            for (int f = 239; f >= 0; f--)
                Assert.Equal(first[f], Run(director, 1 + f / 60.0, binding.Sampler)!.Value);
            // The first-person shot looks along the recorded view angles (v3), from the recorded eye.
            ViewPose fp = Run(director, 4.0, binding.Sampler)!.Value;
            int tick = (int)Math.Round(4.0 * TickRate);
            Near(P1(tick) + new Vector3(0, 0, Eye), fp.Origin, 0.05f);
            SameAim(new Vector3(-10f + tick * 0.05f, tick * 0.5f, 0), fp.Angles, 0.1f);

            // The span resolver gives the runner the script's window.
            Assert.Equal(new CaptureTimeRange(1, 5), CaptureCameraSeam.ScriptSpanResolver!(scriptPath));

            // No demo file: a director over the live sampler, which the capture refuses as non-deterministic.
            Assert.False(CaptureCameraSeam.TryBindScript(request with { DemoPath = "" }, out _, out string? e2));
            Assert.Contains("not deterministic", e2);
            // A broken script: refused with the reasons logged.
            File.WriteAllText(scriptPath, "{ \"schemaVersion\": 99 }");
            Assert.False(CaptureCameraSeam.TryBindScript(request, out _, out string? e3));
            Assert.Contains("could not be loaded", e3);
            Assert.Contains(log, l => l.Contains("newer build"));
            Assert.Null(CaptureCameraSeam.ScriptSpanResolver!(scriptPath));
        }
        finally
        {
            CaptureCameraSeam.ScriptDirectorFactory = savedFactory;
            CaptureCameraSeam.ScriptSpanResolver = savedSpan;
        }
    }

    [Fact]
    public void Capture_Warns_When_The_Script_Was_Made_For_Another_Demo()
    {
        string demoPath = WriteDemo(out byte[] bytes);
        var script = new CinematicScript { Demo = { File = "other.xgd", BuildParity = 0x1234, DurationSeconds = 99 } };
        script.Shots.Add(Static(0, 1, Key(0, 0, 0, 0)));
        string scriptPath = WriteScript(script);
        using var timeline = new DemoPlayback(new MemoryStream(bytes));
        var log = new List<string>();
        Assert.NotNull(CinematicCapture.Bind(new CaptureScriptRequest(scriptPath, timeline, new FnSampler(), demoPath), log.Add));
        Assert.Contains(log, l => l.Contains("other.xgd"));
        Assert.Contains(log, l => l.Contains("build parity"));
    }
}
