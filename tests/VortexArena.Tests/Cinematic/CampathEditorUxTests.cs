using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Net.Camera;
using VortexArena.Net.Cinematic;
using VortexArena.Tests.Camera;
using Xunit;
using static VortexArena.Tests.Cinematic.CinematicTestKit;

namespace VortexArena.Tests.Cinematic;

/// <summary>
/// [T75 follow-up] The camera-path editor UX (owner decision 2026-12-17): the player picker and look-at toggles, the
/// file commands behind Save As / Load, and the integration-review fixes (subject-less director shots, the shifted
/// sampler's memo identity, action shots over a "now"-only sampler).
/// </summary>
public class CampathEditorUxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "va-campath-ux-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHost _host;
    private readonly CampathSession _session = new();
    private readonly List<string> _out = new();

    public CampathEditorUxTests()
    {
        Directory.CreateDirectory(_dir);
        _host = new FakeHost(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Run(string line)
    {
        _out.Clear();
        var argv = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(line, "\"([^\"]*)\"|(\\S+)"))
            argv.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        Assert.True(CampathCommands.Run(argv, _host, _session, _out.Add));
        return string.Join("\n", _out);
    }

    private CinematicScript Script => _session.Script!;

    // =====================================================================================
    //  (a) a director shot with nobody to watch
    // =====================================================================================

    [Fact]
    public void Director_Shot_Without_A_Player_And_Nobody_Followed_Is_Refused_With_The_Reason()
    {
        _host.Clock.Time = 2;
        string reply = Run("campath_shot add director from 2 to 6");
        Assert.Contains("needs a player", reply);
        Assert.Contains("campath_players", reply);
        Assert.Null(_session.Script?.Shots.Find(s => s.Source == ShotSourceNames.Director));
        // Same for naming the action director explicitly.
        Assert.Contains("needs a player", Run("campath_shot add director action from 2 to 6"));
    }

    [Fact]
    public void Director_Shot_Without_A_Player_Watches_The_Followed_One()
    {
        _host.Clock.Time = 2;
        _host.Followed = 2;
        string reply = Run("campath_shot add director from 2 to 6");
        Assert.Contains("the followed player", reply);
        CinematicShot shot = Assert.Single(Script.Shots);
        Assert.Equal(2, shot.SubjectId);
        Assert.Equal("", shot.Director); // still the default director
    }

    [Fact]
    public void Director_Shot_Naming_A_Director_That_Needs_No_Subject_Is_Not_Refused()
    {
        // A plugged-in director that is not a director shot source: the evaluator hands it the time as it is.
        _host.Clock.Time = 2;
        Run("campath_shot add director orbit from 2 to 6");
        Assert.Equal("orbit", Assert.Single(Script.Shots).Director);
    }

    [Fact]
    public void Loading_A_Subject_Less_Director_Shot_Warns_And_Still_Opens()
    {
        var s = new CinematicScript { Name = "old" };
        s.Shots.Add(new CinematicShot { Start = 0, End = 4, Source = ShotSourceNames.Director }); // the default: action
        s.Shots.Add(new CinematicShot { Start = 4, End = 8, Source = ShotSourceNames.Director, SubjectId = 1 });
        CinematicLoadResult r = CinematicScriptIo.Read(CinematicScriptIo.Write(s));
        Assert.True(r.Ok, string.Join("; ", r.Errors));
        string w = Assert.Single(r.Warnings, x => x.Contains("needs a player", StringComparison.Ordinal));
        Assert.StartsWith("shot 0:", w);
        Assert.Contains("subject", w);

        // Setting the director afterwards says so too; naming a subject clears it.
        _session.Script = r.Script;
        Assert.Contains("needs a player", Run("campath_shot set 0 director action"));
        Assert.DoesNotContain("warning", Run("campath_shot set 0 subject Bot"));
    }

    // =====================================================================================
    //  (b) the clock-shifted sampler and memos keyed by sampler reference
    // =====================================================================================

    /// <summary>A view of a sampler through a clock offset (a new one per offset, as the fix makes them).</summary>
    private sealed class Shifted(IEntitySampler inner, double offset) : IEntitySampler
    {
        public bool IsTimeAddressable => inner.IsTimeAddressable;
        public void GetEntities(List<CameraEntity> into) => inner.GetEntities(into);
        public bool TrySample(int id, double time, out EntityPose pose) => inner.TrySample(id, time + offset, out pose);
    }

    private static PathSampler Walker(bool addressable = true) => new(t => (PathSampler.Walk(t,
        (0, new Vector3(150f, 256f, 24f)), (5, new Vector3(450f, 256f, 24f)), (8, new Vector3(700f, 256f, 24f)),
        (12, new Vector3(950f, 256f, 24f)), (40, new Vector3(950f, 256f, 24f))), new Vector3(0f, 0f, 0f)), id: 1, addressable: addressable);

    [Fact]
    public void A_Changed_Clock_Offset_Never_Serves_The_Old_Offsets_Action_Memo()
    {
        // Integration review (b): without a DemoSampler the director asks the host's sampler through a clock shift.
        // The action shot source memoizes by sampler REFERENCE; a reused wrapper whose offset changed would serve
        // trajectories computed through the old offset. Here the host clock runs 3 s ahead of demo time, then 0.
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler host = Walker();
        var script = new CinematicScript();
        script.Shots.Add(new CinematicShot { Start = 0, End = 30, Source = ShotSourceNames.Action, SubjectId = 1 });
        double offset = 3;
        var d = new ScriptedDirector(() => script) { DemoTimeOf = h => h - offset };
        d.Environment = new CinematicEnvironment { Sources = ShotSourceRegistry.CreateBuiltIn() };

        ViewPose? Expected(double demoT, double off)
            => script.EvaluateAt(demoT, new Shifted(host, off), new CinematicEnvironment { Sources = ShotSourceRegistry.CreateBuiltIn(), World = world })?.Pose;

        for (double t = 1; t < 6; t += 0.25)
            Assert.Equal(Expected(t, 3), d.Evaluate(new CameraContext(t + 3, 1 / 60f, host, world, 0)));
        offset = 0;
        int differed = 0;
        for (double t = 1; t < 6; t += 0.25)
        {
            ViewPose? expected = Expected(t, 0);
            Assert.Equal(expected, d.Evaluate(new CameraContext(t, 1 / 60f, host, world, 0)));
            if (expected != Expected(t, 3))
                differed++;
        }
        Assert.True(differed > 0, "the two offsets showed the same poses: the test would not catch a stale memo");
    }

    // =====================================================================================
    //  (c) action shots over a "now"-only sampler (legacy .dem)
    // =====================================================================================

    [Fact]
    public void Action_Shot_Over_A_Now_Only_Sampler_Uses_The_Live_Fallback_When_The_Host_Gives_One()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler now = Walker(addressable: false);
        var script = new CinematicScript();
        script.Shots.Add(new CinematicShot { Start = 0, End = 12, Source = ShotSourceNames.Action, SubjectId = 1 });
        script.Shots.Add(new CinematicShot { Start = 12, End = 20, Source = ShotSourceNames.Director, SubjectId = 1 });

        // No fallback: no opinion (the documented behaviour before the fix, still what a host without one gets).
        Assert.Null(script.EvaluateAt(3, now, new CinematicEnvironment { World = world }));

        var live = new LiveActionShots();
        var env = new CinematicEnvironment { World = world, LiveActions = live };
        var reference = new ActionCamDirector(timePure: false);
        int shown = 0;
        for (double t = 0.5; t < 12; t += 1 / 30.0)
        {
            ViewPose? expected = reference.Evaluate(new CameraContext(t, 0f, now, world, 1));
            ViewPose? actual = script.EvaluateAt(t, now, env)?.Pose;
            Assert.Equal(expected, actual);
            if (actual is not null) shown++;
        }
        Assert.True(shown > 100, $"the action shot showed {shown} poses");
        // The default director shot reaches the same fallback.
        Assert.NotNull(script.EvaluateAt(13, now, env));
        Assert.Same(live.DirectorFor(1), live.DirectorFor(1));
    }

    [Fact]
    public void Live_Fallback_Restarts_Cold_On_A_Timeline_Jump_And_Bounds_Its_Subjects()
    {
        var live = new LiveActionShots();
        for (int i = 1; i <= LiveActionShots.MaxSubjects + 3; i++)
            live.DirectorFor(i);
        ActionCamDirector oldest = live.DirectorFor(LiveActionShots.MaxSubjects + 3);
        Assert.Same(oldest, live.DirectorFor(LiveActionShots.MaxSubjects + 3));

        // ScriptedDirector passes a seek on to the fallback (the pose after it is a cold pick, as the live camera's).
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler now = Walker(addressable: false);
        var script = new CinematicScript();
        script.Shots.Add(new CinematicShot { Start = 0, End = 12, Source = ShotSourceNames.Action, SubjectId = 1 });
        var d = new ScriptedDirector(() => script) { Environment = new CinematicEnvironment { LiveActions = live } };
        for (double t = 0.5; t < 6; t += 1 / 30.0)
            d.Evaluate(new CameraContext(t, 1 / 60f, now, world, 0));
        d.OnTimelineDiscontinuity();
        var cold = new ActionCamDirector(timePure: false);
        Assert.Equal(cold.Evaluate(new CameraContext(6.2, 0f, now, world, 1)), d.Evaluate(new CameraContext(6.2, 1 / 60f, now, world, 0)));
        Assert.True(d.WantsCut);
    }

    // The frames a .dem capture renders: one evaluation per fixed step (1/60 s) from a seek, through two action
    // shots on different players and a blend between them.
    private static List<ViewPose?> RenderActionShots(LiveActionShots live, PathSampler now, BoxWorld world, bool extraLookups = false)
    {
        var script = new CinematicScript();
        script.Shots.Add(new CinematicShot { Start = 0, End = 6, Source = ShotSourceNames.Action, SubjectId = 1 });
        script.Shots.Add(new CinematicShot { Start = 6, End = 12, Source = ShotSourceNames.Action, SubjectId = 1, Transition = ShotTransition.Blend, BlendSeconds = 1 });
        var d = new ScriptedDirector(() => script) { Environment = new CinematicEnvironment { LiveActions = live } };
        d.OnTimelineDiscontinuity(); // the capture's seek
        var poses = new List<ViewPose?>();
        for (int n = 0; n < 600; n++)
        {
            double t = 1.0 + n / 60.0;
            if (extraLookups)
            {
                // What the editor and campath_goto may ask on the same frame: the same instant again.
                script.EvaluateAt(t, now, new CinematicEnvironment { World = world, LiveActions = live });
            }
            poses.Add(d.Evaluate(new CameraContext(t, 1 / 60f, now, world, 0)));
        }
        return poses;
    }

    /// <summary>
    /// [T65 x T75] The repeatability a .dem capture with action shots rests on: the interactive fallback, stepped once
    /// per fixed-step frame from a seek, gives the same poses in two renders; a reset (LegacyCameraOverride.BeginCapture
    /// at the capture's seek) makes a used fallback render as a fresh one, whatever it showed before; and asking the
    /// same instant again on a frame (a blend, the editor, campath_goto) changes nothing that follows.
    /// </summary>
    [Fact]
    public void Live_Action_Shots_Repeat_Frame_For_Frame_From_A_Seek()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler now = Walker(addressable: false);
        List<ViewPose?> first = RenderActionShots(new LiveActionShots(), now, world);
        Assert.True(first.Count(p => p is not null) > 500, "the action shots showed something");
        Assert.Equal(first, RenderActionShots(new LiveActionShots(), now, world));

        // A fallback used before (pre-seek frames at other instants, rooms flooded on the way), then reset.
        var used = new LiveActionShots();
        for (double t = 9; t < 11; t += 1 / 17.0)
            used.Evaluate(1, t, now, world, () => ActionCamSettings.Default);
        used.Reset();
        Assert.Equal(first, RenderActionShots(used, now, world));

        Assert.Equal(first, RenderActionShots(new LiveActionShots(), now, world, extraLookups: true));
    }

    [Fact]
    public void Environment_Helpers_Keep_Every_Member()
    {
        var live = new LiveActionShots();
        Func<ActionCamSettings> settings = () => ActionCamSettings.Default;
        var env = new CinematicEnvironment { LiveActions = live, ActionCamSettings = settings, TickSeconds = 0.5, EyeHeight = 20 };
        foreach (CinematicEnvironment e in new[] { env.With(NullWorldQuery.Instance), env.WithActionCamSettings(settings),
                     env.WithDirectors(_ => null), env.WithLiveActions(live) })
        {
            Assert.Same(live, e.LiveActions);
            Assert.Same(settings, e.ActionCamSettings);
            Assert.Equal(0.5, e.TickSeconds);
            Assert.Equal(20f, e.EyeHeight);
        }
    }

    // =====================================================================================
    //  The player picker and look-at toggles
    // =====================================================================================

    [Fact]
    public void Picker_Rows_Are_Sorted_Labelled_Coloured_And_Mark_The_Current_Player()
    {
        var players = new List<CampathPlayer>
        {
            new(3, "^1Bo^7b", 4, Present: false), new(1, "Pika", 0x34), new(0, "world", 0), new(2, "Bot\n", 0xF5),
        };
        List<CampathPickerRow> rows = CampathPicker.Rows(players, current: 2);
        Assert.Equal(new[] { 1, 2, 3 }, rows.Select(r => r.Id));
        Assert.Equal("1  Pika", rows[0].Label);
        Assert.Equal("3  Bob", rows[2].Label);
        Assert.DoesNotContain('\n', rows[1].Label);
        Assert.False(rows[2].Present);
        Assert.True(rows[1].Current);
        Assert.Equal(VortexArena.Common.Gameplay.Teams.ColormapPaletteColor(4, 0f), rows[0].Color); // pants nibble
        Assert.Equal(VortexArena.Common.Gameplay.Teams.ColormapPaletteColor(5, 0f), rows[1].Color);

        var many = Enumerable.Range(1, 100).Select(i => new CampathPlayer(i, "p" + i, 0)).ToList();
        Assert.Equal(CampathPicker.MaxRows, CampathPicker.Rows(many, 0).Count);
    }

    [Fact]
    public void Every_Pick_Is_A_Campath_Line_That_Does_What_It_Says()
    {
        _host.Clock.Time = 1;
        Run("campath_key add");
        _host.Clock.Time = 3;
        Run("campath_key add");
        Run(CampathPicker.Command(CampathPickTarget.ShotLookAt, 2, shot: 0)!);
        Assert.All(Script.Shots[0].Keys, k => Assert.Equal(2, k.LookAtId));
        Assert.Equal(2, CampathPicker.ShotLookAt(Script.Shots[0]));
        Assert.Equal(CampathPicker.ClearLookAtCommand(CampathPickTarget.ShotLookAt, 0),
            CampathPicker.ToggleLookAt(Script, CampathPickTarget.ShotLookAt, (-1, -1), 0));
        Run(CampathPicker.ClearLookAtCommand(CampathPickTarget.ShotLookAt, 0));
        Assert.Equal(0, CampathPicker.ShotLookAt(Script.Shots[0]));
        Assert.Null(CampathPicker.ToggleLookAt(Script, CampathPickTarget.ShotLookAt, (-1, -1), 0)); // none: open the picker

        Run("campath_select 0.1");
        Run(CampathPicker.Command(CampathPickTarget.KeyLookAt, 3)!);
        Assert.Equal(3, Script.Shots[0].Keys[1].LookAtId);
        Assert.Equal(0, Script.Shots[0].Keys[0].LookAtId);
        Assert.Equal(-1, CampathPicker.ShotLookAt(Script.Shots[0])); // the keys differ
        Assert.Equal(3, CampathPicker.SelectedKeyLookAt(Script, _session.SelectedKey));
        Run(CampathPicker.ToggleLookAt(Script, CampathPickTarget.KeyLookAt, _session.SelectedKey, 0)!);
        Assert.Equal(0, Script.Shots[0].Keys[1].LookAtId);

        _host.Clock.Time = 5;
        Run(CampathPicker.Command(CampathPickTarget.FollowShot, 1, firstPerson: true)!);
        CinematicShot follow = Script.Shots[^1];
        Assert.Equal((ShotSourceNames.Follow, 1, FollowView.FirstPerson), (follow.Source, follow.SubjectId, follow.View));
        int followIndex = Script.Shots.IndexOf(follow);
        Run(CampathPicker.Command(CampathPickTarget.ShotSubject, 3, shot: followIndex)!);
        Assert.Equal(3, follow.SubjectId);
        _host.Clock.Time = 50;
        Run(CampathPicker.Command(CampathPickTarget.ActionShot, 2)!);
        Assert.Equal((ShotSourceNames.Action, 2), (Script.Shots[^1].Source, Script.Shots[^1].SubjectId));

        Assert.Null(CampathPicker.Command(CampathPickTarget.ShotSubject, 1));       // needs a shot
        Assert.Null(CampathPicker.Command(CampathPickTarget.FollowShot, 0));        // needs a player
        Assert.Contains("lookat is for cinematic", Run($"campath_shot set {followIndex} lookat 1"));
        string bad = Run("campath_shot set 0 lookat nobody");
        Assert.True(bad.Contains("no recorded player", StringComparison.Ordinal), bad);
        // Each pick is one undo step.
        Assert.Contains("undid", Run("campath_undo"));
    }

    [Fact]
    public void Campath_Players_Lists_Who_Is_In_View_And_Who_Is_Followed()
    {
        _host.Followed = 2;
        _host.Absent.Add(3);
        string reply = Run("campath_players");
        Assert.Contains("*  1  Pika", reply);
        Assert.Contains("*> 2  Bot", reply);
        Assert.Contains("   3  Bob", reply);
        Assert.Contains("3 player(s)", reply);
    }

    // =====================================================================================
    //  Rename (the Save As / Load dialog's rename)
    // =====================================================================================

    [Fact]
    public void Rename_Moves_The_File_Renames_The_Script_And_Follows_The_Session()
    {
        _host.Clock.Time = 1;
        Run("campath_new take1");
        Run("campath_key add");
        Run("campath_save");
        string old = Path.Combine(_dir, "take1.xgcs");
        Assert.True(File.Exists(old));
        Assert.Contains("renamed", Run("campath_rename take1 final"));
        Assert.False(File.Exists(old));
        string renamed = Path.Combine(_dir, "final.xgcs");
        CinematicLoadResult r = CinematicScriptIo.ReadFile(renamed);
        Assert.True(r.Ok);
        Assert.Equal("final", r.Script!.Name);
        Assert.Equal(renamed, _session.Path);
        Assert.Equal("final", Script.Name);
        Assert.False(_session.Dirty);
    }

    [Fact]
    public void Rename_Never_Overwrites_And_Refuses_Bad_Names()
    {
        File.WriteAllText(Path.Combine(_dir, "a.xgcs"), "{}");
        File.WriteAllText(Path.Combine(_dir, "b.xgcs"), "{}");
        Assert.Contains("exists", Run("campath_rename a b"));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(_dir, "b.xgcs")));
        Assert.Contains("no script", Run("campath_rename missing c"));
        Assert.Contains("..", Run("campath_rename a ../escape"));
        Assert.Contains("usage", Run("campath_rename a"));
        // An unreadable file is moved as it is.
        Assert.Contains("renamed", Run("campath_rename a c"));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(_dir, "c.xgcs")));
    }

    [Fact]
    public void Case_Only_Rename_Never_Overwrites_A_Different_File_On_A_Case_Sensitive_File_System()
    {
        string lower = Path.Combine(_dir, "take.xgcs"), upper = Path.Combine(_dir, "Take.xgcs");
        File.WriteAllText(lower, "lower");
        if (File.Exists(upper))
            return; // case-insensitive file system: this test is about the other kind
        File.WriteAllText(upper, "upper");
        Assert.Contains("exists", Run("campath_rename take Take"));
        Assert.Equal("lower", File.ReadAllText(lower));
        Assert.Equal("upper", File.ReadAllText(upper));
        Assert.False(File.Exists(lower + ".renaming"));
    }

    [Fact]
    public void Case_Only_Rename_Of_A_Lone_File_Goes_Ahead()
    {
        File.WriteAllText(Path.Combine(_dir, "solo.xgcs"), "{}");
        Assert.Contains("renamed", Run("campath_rename solo Solo"));
        Assert.True(CampathCommands.FileExistsExactCase(Path.Combine(_dir, "Solo.xgcs")));
        Assert.False(CampathCommands.FileExistsExactCase(Path.Combine(_dir, "solo.xgcs")));
        Assert.Empty(Directory.GetFiles(_dir, "*.renaming"));
    }

    [Fact]
    public void Exact_Case_Probe_Counts_Only_The_Stored_Name()
    {
        File.WriteAllText(Path.Combine(_dir, "Mixed.xgcs"), "{}");
        Assert.True(CampathCommands.FileExistsExactCase(Path.Combine(_dir, "Mixed.xgcs")));
        Assert.False(CampathCommands.FileExistsExactCase(Path.Combine(_dir, "mixed.xgcs")));
        Assert.False(CampathCommands.FileExistsExactCase(Path.Combine(_dir, "absent.xgcs")));
    }
}

/// <summary>[T75 follow-up] The Save As / Load dialogs' decisions (<see cref="CampathFileDialog"/>).</summary>
public class CampathFileDialogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "va-campath-files-" + Guid.NewGuid().ToString("N"));

    public CampathFileDialogTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("take1", true)]
    [InlineData("take 1.xgcs", true)]
    [InlineData("  spaced  ", true)]
    [InlineData("", false)]
    [InlineData(".hidden", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("q\"uote", false)]
    [InlineData("semi;colon", false)]
    [InlineData("$cvar", false)]
    [InlineData("tab\tname", false)]
    public void Names_Are_Plain_File_Names_The_Console_Takes_Whole(string name, bool ok)
    {
        Assert.Equal(ok, CampathFileDialog.IsValidName(name, out string? error));
        Assert.Equal(ok, error is null);
        Assert.False(CampathFileDialog.IsValidName(new string('x', CampathFileDialog.MaxNameLength + 1), out _));
    }

    [Fact]
    public void Save_As_Asks_Before_Overwriting_Another_Script_But_Not_The_Open_One()
    {
        string other = Path.Combine(_dir, "other.xgcs");
        File.WriteAllText(other, "{}");
        CampathSavePlan fresh = CampathFileDialog.PlanSaveAs(_dir, "new.xgcs", currentPath: null);
        Assert.True(fresh.Ok);
        Assert.False(fresh.Overwrites);
        Assert.Equal(Path.Combine(_dir, "new.xgcs"), fresh.Path);
        Assert.Equal("campath_save \"new\"", fresh.Command);

        CampathSavePlan over = CampathFileDialog.PlanSaveAs(_dir, "other", currentPath: null);
        Assert.True(over.Overwrites);
        Assert.False(CampathFileDialog.PlanSaveAs(_dir, "other", currentPath: other).Overwrites); // it is the open one

        CampathSavePlan bad = CampathFileDialog.PlanSaveAs(_dir, "../x", null);
        Assert.False(bad.Ok);
        Assert.Equal("", bad.Command);
    }

    [Fact]
    public void Save_As_Command_Writes_What_The_Plan_Said()
    {
        var host = new FakeHost(_dir);
        var session = new CampathSession();
        var output = new List<string>();
        CampathCommands.Run(new[] { "campath_key", "add" }, host, session, output.Add);
        CampathSavePlan plan = CampathFileDialog.PlanSaveAs(_dir, "my take", session.Path);
        // The console splits on spaces outside quotes: the dialog's line keeps the name whole.
        var argv = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(plan.Command, "\"([^\"]*)\"|(\\S+)"))
            argv.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        CampathCommands.Run(argv, host, session, output.Add);
        Assert.True(File.Exists(plan.Path), string.Join("\n", output));
        Assert.Equal(plan.Path, session.Path);
    }

    [Fact]
    public void Load_Over_Unsaved_Edits_Asks_Then_Runs_The_Guarded_Line_Twice()
    {
        var session = new CampathSession();
        Assert.False(CampathFileDialog.LoadNeedsConfirm(session));
        session.Script = new CinematicScript();
        session.Dirty = true;
        Assert.True(CampathFileDialog.LoadNeedsConfirm(session));
        Assert.Single(CampathFileDialog.LoadCommands("/s/a.xgcs", dirty: false, discardConfirmed: false)!);
        Assert.Equal(2, CampathFileDialog.LoadCommands("/s/a.xgcs", dirty: true, discardConfirmed: true)!.Count);
        Assert.Equal("campath_load \"/s/a.xgcs\"", CampathFileDialog.LoadCommands("/s/a.xgcs", true, false)![0]);
        Assert.Null(CampathFileDialog.LoadCommands("/s/a\"b.xgcs", false, false));

        // Against the real guard: the doubled line replaces the dirty script.
        var host = new FakeHost(_dir);
        var saved = new CinematicScript { Name = "saved", Demo = host.PlayingDemo };
        saved.Shots.Add(PathShot(0, 2, Key(0, 1, 2, 3)));
        string path = Path.Combine(_dir, "saved.xgcs");
        Assert.Null(CinematicScriptIo.WriteFile(saved, path));
        var output = new List<string>();
        foreach (string line in CampathFileDialog.LoadCommands(path, session.Dirty, discardConfirmed: true)!)
            CampathCommands.Run(new[] { "campath_load", path }, host, session, output.Add);
        Assert.Equal("saved", session.Script!.Name);
        Assert.False(session.Dirty);
    }

    [Fact]
    public void Rename_Refuses_Autosaves_Same_Names_And_Taken_Names()
    {
        File.WriteAllText(Path.Combine(_dir, "taken.xgcs"), "{}");
        var entry = new DemoScriptEntry("take1", Path.Combine(_dir, "take1.xgcs"), 1, 0, 1, Autosave: false);
        Assert.Equal("campath_rename \"take1\" \"final\"", CampathFileDialog.RenameCommand(_dir, entry, "final.xgcs", out string? e));
        Assert.Null(e);
        Assert.Null(CampathFileDialog.RenameCommand(_dir, entry, "take1", out e));
        Assert.Contains("already", e);
        Assert.Null(CampathFileDialog.RenameCommand(_dir, entry, "taken", out e));
        Assert.Contains("exists", e);
        Assert.Null(CampathFileDialog.RenameCommand(_dir, entry, "bad/name", out e));
        Assert.Null(CampathFileDialog.RenameCommand(_dir, entry with { Autosave = true }, "x", out e));
        Assert.Contains("autosave", e);
    }

    [Theory]
    [InlineData("x\";disconnect;echo \"")]
    [InlineData("a;quit")]
    [InlineData("$rcon_password")]
    public void Rename_Refuses_A_Listed_Script_Whose_File_Name_The_Console_Would_Split(string fileName)
    {
        // A script pack's file name reaches the console line: it must pass the same check as a typed name.
        var entry = new DemoScriptEntry(fileName, Path.Combine(_dir, fileName + ".xgcs"), 1, 0, 1, Autosave: false);
        Assert.Null(CampathFileDialog.RenameCommand(_dir, entry, "clean", out string? e, _ => false));
        Assert.Contains("rename the file itself", e);
    }

    [Fact]
    public void Rename_To_A_Different_File_Differing_Only_In_Case_Is_Refused()
    {
        var entry = new DemoScriptEntry("take", Path.Combine(_dir, "take.xgcs"), 1, 0, 1, Autosave: false);
        // The probe says a file is stored under exactly "Take.xgcs" (a case-sensitive file system with both).
        Assert.Null(CampathFileDialog.RenameCommand(_dir, entry, "Take", out string? e, p => p.EndsWith("Take.xgcs", StringComparison.Ordinal)));
        Assert.Contains("exists", e);
        // Only the source under another case (a case-insensitive file system): a rename.
        Assert.Equal("campath_rename \"take\" \"Take\"", CampathFileDialog.RenameCommand(_dir, entry, "Take", out e, _ => false));
    }

    [Fact]
    public void Suggested_Name_And_The_Listed_Scripts_Follow_The_Playing_Demo()
    {
        var session = new CampathSession();
        var playing = new CinematicDemoBinding { File = "duel.dem", Kind = "dem" };
        Assert.Equal("duel", CampathFileDialog.SuggestedName(session, playing));
        session.Script = new CinematicScript { Name = "take2" };
        Assert.Equal("take2", CampathFileDialog.SuggestedName(session, playing));
        session.Path = Path.Combine(_dir, "file3.xgcs");
        Assert.Equal("file3", CampathFileDialog.SuggestedName(session, playing));

        var mine = new CinematicScript { Name = "mine", Demo = playing.Clone() };
        mine.Shots.Add(PathShot(0, 2, Key(0, 1, 2, 3)));
        var theirs = new CinematicScript { Name = "theirs", Demo = new CinematicDemoBinding { File = "other.dem", Kind = "dem" } };
        theirs.Shots.Add(PathShot(0, 2, Key(0, 1, 2, 3)));
        Assert.Null(CinematicScriptIo.WriteFile(mine, Path.Combine(_dir, "mine.xgcs")));
        Assert.Null(CinematicScriptIo.WriteFile(theirs, Path.Combine(_dir, "theirs.xgcs")));
        DemoScriptEntry listed = Assert.Single(CampathFileDialog.List(_dir, playing));
        Assert.Equal("mine", listed.Name);
        Assert.False(listed.Mismatch);
        Assert.Empty(CampathFileDialog.List(_dir, new CinematicDemoBinding()));
    }

    [Fact]
    public void Picker_Target_Shot_Prefers_The_Pin_Then_The_Selected_Key_Then_The_Playhead()
    {
        var s = new CinematicScript();
        s.Shots.Add(PathShot(0, 2, Key(0, 0, 0, 0), Key(1, 1, 0, 0)));
        s.Shots.Add(Follow(2, 4, 1));
        Assert.Equal(1, CampathPicker.TargetShot(s, -1, (-1, -1), 3));
        Assert.Equal(0, CampathPicker.TargetShot(s, -1, (0, 1), 3));
        Assert.Equal(1, CampathPicker.TargetShot(s, 1, (0, 1), 0.5));
        Assert.Equal(-1, CampathPicker.TargetShot(s, -1, (-1, -1), 10)); // after the last shot: none
        Assert.Equal(-1, CampathPicker.TargetShot(null, -1, (-1, -1), 0));
    }

    [Fact]
    public void Roster_Players_Are_Present_When_The_Sampler_Has_Them()
    {
        var sampler = new FnSampler();
        sampler.Entities[8193] = _ => new EntityPose(Vector3.Zero, Vector3.Zero);
        List<CampathPlayer> list = CampathPicker.FromRoster(new[] { (1, "a", 3), (2, "b", 4), (0, "nobody", 0) }, sampler,
            VortexArena.Net.Demo.DemoPlayback.RemapId);
        Assert.Equal(2, list.Count);
        Assert.True(list[0].Present);
        Assert.False(list[1].Present);
        Assert.All(CampathPicker.FromRoster(new[] { (1, "a", 3) }, null, id => id), p => Assert.True(p.Present));
        Assert.Equal(1, VortexArena.Net.Demo.DemoPlayback.RecordedPlayerId(VortexArena.Net.Demo.DemoPlayback.RemapId(1)));
        Assert.Equal(0, VortexArena.Net.Demo.DemoPlayback.RecordedPlayerId(5));
    }
}
