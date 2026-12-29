using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using VortexArena.Net.Camera;
using VortexArena.Net.Capture;
using VortexArena.Net.Cinematic;
using VortexArena.Net.Demo;
using VortexArena.Tests.Camera;
using Xunit;
using static VortexArena.Tests.Cinematic.CinematicTestKit;

namespace VortexArena.Tests.Cinematic;

/// <summary>[T75 x T79] The action camera as camera paths' "action" shot source, and a script capture over it.</summary>
[Collection("CaptureScriptFactory")] // sets CaptureCameraSeam.ScriptDirectorFactory (a static), like ScriptedDirectorTests
public class ActionShotSourceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "va-actionshot-" + Guid.NewGuid().ToString("N"));

    public ActionShotSourceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    // Player 1 walks room A → doorway → room B of the T79 two-room world over 12 s, looking along +X.
    private static PathSampler Walker(bool addressable = true) => new(t => (PathSampler.Walk(t,
        (0, new Vector3(150f, 256f, 24f)), (5, new Vector3(450f, 256f, 24f)), (8, new Vector3(700f, 256f, 24f)),
        (12, new Vector3(950f, 256f, 24f))), new Vector3(0f, 0f, 0f)), id: 1, addressable: addressable);

    private static CinematicShot ActionShot(double start, double end, int subject)
        => new() { Start = start, End = end, Source = ShotSourceNames.Action, SubjectId = subject };

    private static ViewPose? Eval(CinematicScript s, double t, IEntitySampler sampler, IWorldQuery world)
        => s.EvaluateAt(t, sampler, new CinematicEnvironment { World = world })?.Pose;

    [Fact]
    public void Action_Is_A_Built_In_Shot_Source_That_Needs_A_Subject()
    {
        Assert.True(ShotSourceRegistry.Default.TryGet(ShotSourceNames.Action, out IShotSource src));
        Assert.IsType<ActionShotSource>(src);
        Assert.Equal(ActionCamDirector.DirectorName, ShotSourceNames.Action);
        Assert.Contains("action", ShotSourceRegistry.CreateBuiltIn().Names);
        Assert.NotNull(src.Validate(ActionShot(0, 5, 0)));
        Assert.Null(src.Validate(ActionShot(0, 5, 1)));

        // A .xgcs with an action shot loads without an "unknown source" warning, and round-trips.
        var s = new CinematicScript();
        s.Shots.Add(ActionShot(1, 4, 1));
        CinematicLoadResult r = CinematicScriptIo.Read(CinematicScriptIo.Write(s));
        Assert.True(r.Ok, string.Join("; ", r.Errors));
        Assert.DoesNotContain(r.Warnings, w => w.Contains("action", StringComparison.Ordinal));
        Assert.Equal(ShotSourceNames.Action, r.Script!.Shots[0].Source);
    }

    [Fact]
    public void Action_Shot_Poses_Equal_The_Time_Pure_Action_Camera()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler sampler = Walker();
        var s = new CinematicScript();
        s.Shots.Add(ActionShot(0, 12, 1));
        ActionCamDirector reference = ActionCamDirector.CreateShotSource();
        int shown = 0;
        for (double t = 0.5; t < 12; t += 0.25)
        {
            ViewPose? expected = reference.Evaluate(new CameraContext(t, 0f, sampler, world, 1));
            ViewPose? actual = Eval(s, t, sampler, world);
            Assert.Equal(expected, actual);
            if (actual is not null)
                shown++;
        }
        Assert.True(shown > 30, $"the action shot showed {shown} poses");
    }

    [Fact]
    public void Same_Sampler_And_World_Keep_One_Memo_And_Any_Evaluation_Order_Gives_The_Same_Poses()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler sampler = Walker();
        var source = (ActionShotSource)ShotSourceRegistry.CreateBuiltIn().TryGetOrThrow(ShotSourceNames.Action);
        Assert.Same(source.DirectorFor(sampler, world, 1), source.DirectorFor(sampler, world, 1));
        Assert.NotSame(source.DirectorFor(sampler, world, 1), source.DirectorFor(Walker(), world, 1));
        Assert.NotSame(source.DirectorFor(sampler, world, 1), source.DirectorFor(sampler, world, 2));

        var s = new CinematicScript();
        s.Shots.Add(ActionShot(0, 12, 1));
        var forward = new List<ViewPose?>();
        for (int f = 0; f < 600; f++)
            forward.Add(Eval(s, f / 50.0, sampler, world));
        // The memo is warm now: a second pass, backward, reuses it (cost) and gives the same answers (results).
        int samplesBefore = sampler.Samples;
        for (int f = 599; f >= 0; f--)
            Assert.Equal(forward[f], Eval(s, f / 50.0, sampler, world));
        Assert.True(sampler.Samples - samplesBefore < 600 * 8, "the second pass re-simulated: the memo was not kept");
        // A fresh sampler with the same data (another render) gives the same poses.
        PathSampler other = Walker();
        for (int f = 0; f < 600; f += 37)
            Assert.Equal(forward[f], Eval(s, f / 50.0, other, world));
    }

    [Fact]
    public void A_Now_Only_Sampler_Has_No_Action_Opinion()
    {
        var s = new CinematicScript();
        s.Shots.Add(ActionShot(0, 12, 1));
        Assert.Null(Eval(s, 3, Walker(addressable: false), BoxWorld.TwoRooms()));
    }

    [Fact]
    public void Director_Shot_Naming_Action_Reaches_The_Source_When_The_Hosts_Action_Is_Interactive()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler sampler = Walker();
        var script = new CinematicScript();
        script.Shots.Add(new CinematicShot { Start = 0, End = 12, Source = ShotSourceNames.Director, SubjectId = 1 }); // default: action
        var core = new CameraDirectorCore();
        core.Register(new ActionCamDirector { AutoSubject = true }); // the host's own, interactive (not time-pure)
        var d = new ScriptedDirector(() => script) { DemoSampler = sampler };
        d.UseDirectorsOf(core);
        core.Register(d);

        var actionOnly = new CinematicScript();
        actionOnly.Shots.Add(ActionShot(0, 12, 1));
        for (double t = 1; t < 12; t += 1.5)
        {
            ViewPose? viaDirector = d.Evaluate(new CameraContext(t, 1 / 60f, EmptyEntitySampler.Instance, world, 0));
            Assert.NotNull(viaDirector);
            Assert.Equal(Eval(actionOnly, t, sampler, world), viaDirector);
        }
    }

    [Fact]
    public void Action_Shot_Reads_The_Environments_Settings()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler sampler = Walker();
        var s = new CinematicScript();
        s.Shots.Add(ActionShot(0, 12, 1));
        var wide = ActionCamSettings.Default with { Fov = 110f };
        ViewPose? p = s.EvaluateAt(3, sampler, new CinematicEnvironment { World = world, ActionCamSettings = () => wide })?.Pose;
        Assert.Equal(110f, p!.Value.Fov);
        // Carried through With(world) (ScriptedDirector re-binds the world each frame).
        var env = new CinematicEnvironment { ActionCamSettings = () => wide }.With(world);
        Assert.Equal(110f, s.EvaluateAt(3, sampler, env)!.Value.Pose.Fov);
    }

    [Fact]
    public void Capture_Script_With_Action_Shots_Renders_The_Same_Twice()
    {
        byte[] bytes = RecordDemo();
        string demoPath = Path.Combine(_dir, "duel.xgd");
        File.WriteAllBytes(demoPath, bytes);
        var script = new CinematicScript();
        script.Shots.Add(ActionShot(1, 3, 1));
        script.Shots.Add(new CinematicShot { Start = 3, End = 5, Source = ShotSourceNames.Director, SubjectId = 2, Transition = ShotTransition.Blend, BlendSeconds = 0.5 });
        string scriptPath = Path.Combine(_dir, "action.xgcs");
        Assert.Null(CinematicScriptIo.WriteFile(script, scriptPath));
        BoxWorld world = BoxWorld.OpenField(4096f);

        Func<CaptureScriptRequest, CaptureScriptBinding?>? savedFactory = CaptureCameraSeam.ScriptDirectorFactory;
        Func<string, CaptureTimeRange?>? savedSpan = CaptureCameraSeam.ScriptSpanResolver;
        var log = new List<string>();
        try
        {
            CinematicCapture.Install(log.Add);
            List<ViewPose> Render(bool backward)
            {
                using var timeline = new DemoPlayback(new MemoryStream(bytes));
                var request = new CaptureScriptRequest(scriptPath, timeline, new FnSampler { Addressable = false }, demoPath);
                Assert.True(CaptureCameraSeam.TryBindScript(request, out CaptureScriptBinding binding, out string? error), error);
                Assert.True(CameraDirectorCore.CanEvaluateDeterministically(binding.Director, binding.Sampler!));
                var director = (ScriptedDirector)binding.Director;
                // As NetGame.Capture binds it: the host's directors (its "action" is interactive) and the tunables.
                var core = new CameraDirectorCore();
                core.Register(new ActionCamDirector { AutoSubject = true });
                director.UseDirectorsOf(core);
                director.Environment = director.Environment.WithActionCamSettings(() => ActionCamSettings.Default);
                director.DemoTimeOf = null; // drive it in demo time directly (no replay world in this test)
                var poses = new ViewPose[240];
                for (int i = 0; i < 240; i++)
                {
                    int f = backward ? 239 - i : i;
                    poses[f] = director.Evaluate(new CameraContext(1 + f / 60.0, 1 / 60f, binding.Sampler!, world, 0))!.Value;
                }
                return new List<ViewPose>(poses);
            }

            List<ViewPose> first = Render(backward: false);
            Assert.Equal(first, Render(backward: false));
            Assert.Equal(first, Render(backward: true));
            Assert.DoesNotContain(log, l => l.Contains("unknown", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            CaptureCameraSeam.ScriptDirectorFactory = savedFactory;
            CaptureCameraSeam.ScriptSpanResolver = savedSpan;
        }
    }
}

internal static class ShotSourceRegistryTestExtensions
{
    public static IShotSource TryGetOrThrow(this ShotSourceRegistry r, string name)
        => r.TryGet(name, out IShotSource s) ? s : throw new InvalidOperationException(name);
}
