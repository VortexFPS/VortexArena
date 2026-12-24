using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Net.Camera;
using VortexArena.Net.Cinematic;
using Xunit;
using static VortexArena.Tests.Cinematic.CinematicTestKit;

namespace VortexArena.Tests.Cinematic;

/// <summary>
/// [T75 part 2] The editor's Godot-free half (cinematic-playback-scripts.md §7a): undo/redo of every campath edit, the
/// unsaved-changes guards, keyframe selection, the timeline drag (retime with fit), and what the overlay, the bar's
/// keyframe strip and the in-world path gizmo draw.
/// </summary>
public class CinematicEditorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "va-campath-ed-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHost _host;
    private readonly CampathSession _session = new();
    private readonly List<string> _out = new();

    public CinematicEditorTests() => _host = new FakeHost(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Run(string line)
    {
        _out.Clear();
        Assert.True(CampathCommands.Run(line.Split(' ', StringSplitOptions.RemoveEmptyEntries), _host, _session, _out.Add));
        return string.Join("\n", _out);
    }

    private CinematicScript Script => _session.Script!;

    private void KeyAt(double t, float x)
    {
        _host.Clock.Time = t;
        _host.Pose = new ViewPose(new Vector3(x, 0, 0), new Vector3(0, 0, 0));
        Run("campath_key add");
    }

    // ---- undo / redo ----

    [Fact]
    public void Every_Edit_Undoes_And_Redoes_Including_Replacing_The_Script()
    {
        KeyAt(1, 0);
        KeyAt(2, 10);
        KeyAt(3, 20);
        Assert.Equal(3, Script.Shots[0].Keys.Count);
        Run("campath_key move 0.1 2.5");
        Assert.Equal(2.5, Script.Shots[0].Keys[1].Time);

        Assert.Contains("undid", Run("campath_undo"));
        Assert.Equal(2.0, Script.Shots[0].Keys[1].Time);
        Assert.Contains("undid", Run("campath_undo"));
        Assert.Equal(2, Script.Shots[0].Keys.Count);
        Assert.Contains("redid", Run("campath_redo"));
        Assert.Equal(3, Script.Shots[0].Keys.Count);

        // A read-only or refused command leaves the history alone.
        int before = _session.History.UndoCount;
        Run("campath_info");
        Run("campath_key delete 9.9");
        Assert.Equal(before, _session.History.UndoCount);

        // A new edit drops the redo branch.
        Run("campath_undo");
        Assert.Equal(2, _session.History.RedoCount);
        KeyAt(4, 30);
        Assert.Equal(0, _session.History.RedoCount);
        Assert.Contains("nothing to redo", Run("campath_redo"));
    }

    [Fact]
    public void Undo_Restores_A_Copy_So_Later_Edits_Do_Not_Reach_Into_The_History()
    {
        KeyAt(1, 0);
        KeyAt(2, 10);
        Run("campath_undo");
        Script.Shots[0].Keys[0].Position = new Vector3(999, 0, 0); // edit the restored script in place
        Run("campath_redo");
        Run("campath_undo");
        Assert.Equal(999f, Script.Shots[0].Keys[0].Position.X);    // the redo snapshot captured the in-place edit
        Run("campath_redo");
        Assert.Equal(2, Script.Shots[0].Keys.Count);
    }

    [Fact]
    public void Saving_Marks_Every_Other_History_State_Unsaved()
    {
        Run("campath_new take");
        KeyAt(1, 0);
        Run("campath_save");
        Assert.False(_session.Dirty);
        Run("campath_undo");                                   // back to before the key: not what is on disk
        Assert.True(_session.Dirty);
        Run("campath_redo");                                   // exactly what is on disk again
        Assert.False(_session.Dirty);
        Run("campath_undo");
        KeyAt(5, 50);
        Run("campath_save");                                   // a different content on disk now
        Run("campath_undo");
        Assert.True(_session.Dirty);
    }

    [Fact]
    public void The_History_Is_Bounded()
    {
        for (int i = 0; i < CampathHistory.MaxSteps + 20; i++)
            KeyAt(i, i);
        Assert.Equal(CampathHistory.MaxSteps, _session.History.UndoCount);
    }

    // ---- unsaved-changes guard ----

    [Fact]
    public void New_And_Load_Over_Unsaved_Edits_Need_The_Same_Command_Twice()
    {
        Run("campath_new first");
        KeyAt(1, 0);
        Run("campath_save");
        KeyAt(2, 10);                                           // unsaved again
        Assert.Contains("unsaved changes", Run("campath_new second"));
        Assert.Equal("first", Script.Name);
        Assert.Contains("unsaved changes", Run("campath_load first"));
        Assert.Equal(2, Script.Shots[0].Keys.Count);            // a different line asks again
        Run("campath_load first");                              // the same line: go ahead
        Assert.Single(Script.Shots[0].Keys);
        Assert.False(_session.Dirty);

        // Something else in between forgets the confirmation.
        KeyAt(3, 20);
        Run("campath_new other");
        Run("campath_info");
        Assert.Contains("unsaved changes", Run("campath_new other"));
        Run("campath_new other");
        Assert.Equal("other", Script.Name);
        Run("campath_undo");                                    // and the discarded script comes back
        Assert.Equal("first", Script.Name);
        Assert.Equal(2, Script.Shots[0].Keys.Count);
    }

    [Fact]
    public void A_Replay_Ending_With_Unsaved_Edits_Autosaves_Them()
    {
        Assert.Null(CampathCommands.AutosaveIfDirty(_session, _dir));
        Run("campath_new my/../take");
        KeyAt(1, 0);
        string? path = CampathCommands.AutosaveIfDirty(_session, _dir);
        Assert.NotNull(path);
        Assert.StartsWith(Path.Combine(_dir, "autosave"), path);
        Assert.EndsWith(".xgcs", path);
        Assert.True(CinematicScriptIo.ReadFile(path!).Ok);
    }

    [Fact]
    public void An_Autosave_Never_Overwrites_An_Earlier_Sessions_Autosave()
    {
        // [T75 review] Session 1 quits with unsaved edits to take1; session 2 edits take1 too and quits. Both survive.
        Run("campath_new take1");
        KeyAt(1, 0);
        string first = CampathCommands.AutosaveIfDirty(_session, _dir)!;
        string firstText = File.ReadAllText(first);
        KeyAt(2, 5);
        string? second = CampathCommands.AutosaveIfDirty(_session, _dir);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
        Assert.EndsWith("take1-2.xgcs", second);
        Assert.Equal(firstText, File.ReadAllText(first));
        Assert.EndsWith("take1-3.xgcs", CampathCommands.AutosaveIfDirty(_session, _dir));
    }

    // ---- selection ----

    [Fact]
    public void Select_Walks_Keys_In_Time_And_Sel_Names_The_Selection()
    {
        KeyAt(1, 0);
        KeyAt(2, 10);
        KeyAt(3, 20);
        _host.Clock.Time = 1.5;
        Run("campath_select next");
        Assert.Equal((0, 1), _session.SelectedKey);
        Run("campath_select next");
        Run("campath_select next");                             // wraps
        Assert.Equal((0, 0), _session.SelectedKey);
        Run("campath_select prev");
        Assert.Equal((0, 2), _session.SelectedKey);

        Run("campath_key set sel pos 5 6 7");
        Assert.Equal(new Vector3(5, 6, 7), Script.Shots[0].Keys[2].Position);
        Run("campath_select 0.0");
        Run("campath_key delete sel");
        Assert.Equal((-1, -1), _session.SelectedKey);
        Assert.Contains("no keyframe selected", Run("campath_key delete sel"));
        Run("campath_select 0.1");                              // the old 0.2
        Run("campath_key delete 0.0");
        Assert.Equal((0, 0), _session.SelectedKey);             // follows its key
        Run("campath_select none");
        Assert.Equal((-1, -1), _session.SelectedKey);
    }

    [Fact]
    public void The_Selection_Follows_Its_Key_Through_Renumbering_Edits()
    {
        KeyAt(2, 0);
        KeyAt(4, 10);
        Run("campath_select 0.1");                              // the key at 4
        KeyAt(3, 5);                                            // a key before it: it becomes 0.2
        Assert.Equal((0, 2), _session.SelectedKey);
        Run("campath_key move 0.0 5 fit");                      // a key moved past it: 0.1 again
        Assert.Equal((0, 1), _session.SelectedKey);
        Assert.Equal(4.0, Script.Shots[0].Keys[1].Time);
        Run("campath_key move sel 1 fit");                      // the selected key itself, to the front
        Assert.Equal((0, 0), _session.SelectedKey);
        Run("campath_new other");                               // the script replaced: no selection
        Run("campath_new other");
        Assert.Equal((-1, -1), _session.SelectedKey);
    }

    // ---- the timeline drag ----

    [Fact]
    public void Dragging_An_End_Key_With_Fit_Retimes_The_Shot_And_Keeps_Selection()
    {
        KeyAt(2, 0);
        KeyAt(3, 10);
        KeyAt(4, 20);
        Run("campath_select 0.2");
        Run("campath_key move 0.2 6 fit");
        CinematicShot s = Script.Shots[0];
        Assert.Equal(6.0, s.Keys[2].Time);
        Assert.Equal(6.001, s.End, 6);                           // the shot follows its last key
        Run("campath_key move 0.0 1 fit");
        Assert.Equal(1.0, s.Start);
        Assert.Equal((0, 2), _session.SelectedKey);
        Run("campath_key move 0.2 0.5 fit");                    // last key dragged before the first: re-sorted
        Assert.Equal(0.5, s.Keys[0].Time);
        Assert.Equal(0.5, s.Start);
        Assert.Equal((0, 0), _session.SelectedKey);
        Assert.Equal(3.001, s.End, 6);
    }

    [Fact]
    public void A_Drag_Cannot_Push_A_Key_Into_The_Next_Shot_Or_Shrink_A_Shot_The_Author_Widened()
    {
        KeyAt(2, 0);
        KeyAt(3, 10);
        Run("campath_shot add static from 5 to 8");
        Run("campath_shot range 0 1 4");                          // the author's own wider range
        Run("campath_key move 0.1 9 fit");
        CinematicShot s = Script.Shots[0];
        Assert.True(s.Keys[1].Time < Script.Shots[1].Start);
        Assert.True(s.End <= Script.Shots[1].Start);
        Assert.Equal(1.0, s.Start);                              // not shrunk to the first key
        Assert.Equal(4.999, CinematicEditing.ClampKeyTime(Script, 0, 1, 1e9), 6);
        Assert.Equal(0, CinematicEditing.ClampKeyTime(Script, 0, 0, -50));
        Assert.Equal(Script.Shots[0].End, CinematicEditing.ClampKeyTime(Script, 1, 0, 0)); // not back into shot 0
    }

    [Fact]
    public void Timeline_Markers_Mapping_And_Hit_Test()
    {
        KeyAt(10, 0);
        KeyAt(20, 10);
        Run("campath_shot add static from 30 to 40");
        Run("campath_shot blend 0.5 1");
        List<TimelineMarker> m = CinematicEditing.Markers(Script, (0, 1));
        Assert.Equal(new[] { 10.0, 10, 20, 30, 30 }, m.Select(x => x.Time));
        Assert.Equal(TimelineMarkerKind.ShotStart, m[0].Kind);   // the boundary before its key at the same time
        Assert.True(m.Single(x => x is { Kind: TimelineMarkerKind.Key, Shot: 0, Key: 1 }).Selected);
        Assert.Equal(ShotTransition.Blend, m.First(x => x.Shot == 1).Transition);

        Assert.Equal(50f, CinematicEditing.TimeToX(10, 100, 500));
        Assert.Equal(500f, CinematicEditing.TimeToX(1e9, 100, 500));
        Assert.Equal(0f, CinematicEditing.TimeToX(double.NaN, 100, 500));
        Assert.Equal(20, CinematicEditing.XToTime(100, 100, 500), 4);
        Assert.Equal(0, CinematicEditing.XToTime(-5, 100, 500));

        int hit = CinematicEditing.HitKey(m, 101, 100, 500, 6);
        Assert.Equal((0, 1), (m[hit].Shot, m[hit].Key));
        Assert.Equal(-1, CinematicEditing.HitKey(m, 75, 100, 500, 6));
        int atBoundary = CinematicEditing.HitKey(m, 150, 100, 500, 6);   // a boundary and the static shot's key
        Assert.Equal(TimelineMarkerKind.Key, m[atBoundary].Kind);         // only keys are draggable
    }

    // ---- the shot list ----

    [Fact]
    public void Shot_Rows_And_The_Cut_Blend_Toggle()
    {
        KeyAt(1, 0);
        KeyAt(2, 10);
        Run("campath_shot add follow Pika from 3 to 6");
        List<ShotRow> rows = CinematicEditing.ShotRows(Script, 4, _host.DescribeSubject);
        Assert.Equal(2, rows.Count);
        Assert.True(rows[1].ContainsScreenTime);
        Assert.Contains("follow", rows[1].Label);
        Assert.Contains("Pika", rows[1].Label);
        Assert.Contains("cut", rows[1].Label);

        string toBlend = CinematicEditing.ToggleTransitionCommand(1);
        Assert.Equal("campath_shot toggle 1", toBlend);
        Run(toBlend);
        Assert.Equal(ShotTransition.Blend, Script.Shots[1].Transition);
        Assert.Contains("blend 0.5s", CinematicEditing.ShotRows(Script, 0, _host.DescribeSubject)[1].Label);
        Run(CinematicEditing.ToggleTransitionCommand(1));
        Assert.Equal(ShotTransition.Cut, Script.Shots[1].Transition);
        Run("campath_undo");
        Assert.Equal(ShotTransition.Blend, Script.Shots[1].Transition);
    }

    [Fact]
    public void Play_Toggle_Starts_And_Stops_The_Preview()
    {
        KeyAt(1, 0);
        KeyAt(2, 10);
        Run("campath_play toggle");
        Assert.True(_host.Preview);
        Run("campath_play toggle");
        Assert.False(_host.Preview);
    }

    // ---- the path in the world ----

    [Fact]
    public void Path_Geometry_Follows_The_Spline_And_Is_Bounded()
    {
        KeyAt(0, 0);
        KeyAt(1, 100);
        KeyAt(2, 200);
        Run("campath_select 0.1");
        (List<PathPolyline> paths, List<KeyGizmo> keys) = CinematicEditing.PathGeometry(Script, _session.SelectedKey);
        PathPolyline p = Assert.Single(paths);
        Assert.Equal(new Vector3(0, 0, 0), p.Points[0]);
        Assert.Equal(new Vector3(200, 0, 0), p.Points[^1]);
        Assert.All(p.Points, pt => Assert.InRange(pt.X, -0.01f, 200.01f));
        Assert.Equal(3, keys.Count);
        Assert.True(keys[1].Selected);
        Assert.Equal(1f, keys[1].Forward.X, 4);                     // yaw 0 looks along +x

        // A long recording draws a bounded number of points.
        var big = new CinematicScript();
        var shot = new CinematicShot { Start = 0, End = 3600, Source = ShotSourceNames.Cinematic };
        for (int i = 0; i <= 3600; i++)
            shot.Keys.Add(new PoseKey { Time = i, Position = new Vector3(i, 0, 0) });
        big.Shots.Add(shot);
        (paths, _) = CinematicEditing.PathGeometry(big, (-1, -1));
        Assert.True(paths.Sum(x => x.Points.Count) <= CinematicEditing.MaxPathPointsPerShot + 1);
        Assert.Empty(CinematicEditing.PathGeometry(null, (-1, -1)).Paths);
    }

    [Fact]
    public void Save_Load_And_Undo_Invalidate_The_Editor_At_The_Same_Playhead_And_Selection()
    {
        KeyAt(1, 10);
        int edited = _session.Revision;
        Run("campath_save first");
        Assert.False(_session.Dirty);
        Assert.True(_session.Revision > edited);

        KeyAt(1, 20);
        Run("campath_save second");
        int saved = _session.Revision;
        Run("campath_load first");
        Assert.Equal(10f, Script.Shots[0].Keys[0].Position.X);
        Assert.True(_session.Revision > saved);
        int loaded = _session.Revision;

        Run("campath_undo");
        Assert.Equal(20f, Script.Shots[0].Keys[0].Position.X);
        Assert.True(_session.Revision > loaded);
        Assert.False(_session.Dirty);
    }

    [Fact]
    public void Revision_Counts_Edits_And_History_Steps()
    {
        int r0 = _session.Revision;
        KeyAt(1, 0);
        int r1 = _session.Revision;
        Assert.True(r1 > r0);
        Run("campath_info");
        Assert.Equal(r1, _session.Revision);
        Run("campath_undo");
        Assert.True(_session.Revision > r1);
    }
}

/// <summary>[T75 part 2] The editor's key layer: its own defaults, independent of the replay layer, every default a
/// real campath line, and none of them taking a movement key (flying the camera is how keys are set).</summary>
/// <summary>[T75 review] A timeline drag holds the key it grabbed and is dropped by any edit made mid-drag.</summary>
public class KeyMarkerDragTests
{
    private static TimelineMarker Key(int shot, int key) => new(TimelineMarkerKind.Key, shot, key, 1.5, false);

    [Fact]
    public void A_Drag_Without_Edits_Releases_The_Grabbed_Key()
    {
        var d = new KeyMarkerDrag();
        Assert.True(d.Begin(Key(1, 2), revision: 7));
        d.Revalidate(7); // a rebuild for a selection change, no edit
        Assert.Equal(Key(1, 2), d.End(7));
        Assert.False(d.Active);
    }

    [Fact]
    public void An_Edit_During_The_Drag_Cancels_It_Even_If_The_Release_Comes_First()
    {
        var d = new KeyMarkerDrag();
        d.Begin(Key(0, 3), 4);
        d.Revalidate(5); // a bound key added a key: numbering changed
        Assert.False(d.Active);
        Assert.Null(d.End(5));

        d.Begin(Key(0, 3), 4);
        Assert.Null(d.End(6)); // the edit landed with no rebuild in between
    }

    [Fact]
    public void A_Shot_Start_Marker_Is_Not_Draggable()
    {
        var d = new KeyMarkerDrag();
        Assert.False(d.Begin(new TimelineMarker(TimelineMarkerKind.ShotStart, 1, -1, 2, false), 1));
        Assert.Null(d.End(1));
    }
}

public class CampathEditorKeyLayerTests
{
    [Fact]
    public void Editor_Layer_Has_Its_Own_Defaults_And_Leaves_Movement_Alone()
    {
        var editor = new VortexArena.Net.Replay.ReplayKeyLayer(defaults: VortexArena.Net.Replay.ReplayKeyLayer.EditorDefaults);
        var replay = new VortexArena.Net.Replay.ReplayKeyLayer();
        Assert.Equal("campath_key add", editor.Lookup("k"));
        Assert.Null(replay.Lookup("k"));
        Assert.Null(editor.Lookup("p"));                      // the replay layer's keys stay the replay layer's
        foreach (string movement in new[] { "w", "a", "s", "d", "SPACE", "UPARROW", "DOWNARROW", "LEFTARROW", "RIGHTARROW" })
            Assert.Null(editor.Lookup(movement));
        foreach ((string key, string command) in VortexArena.Net.Replay.ReplayKeyLayer.EditorDefaults)
        {
            Assert.StartsWith("campath_", command);
            Assert.Null(replay.Lookup(key));                  // no key means two things while the editor is open
        }
        editor.Bind("k", "campath_key insert sel");
        editor.ResetToDefaults();
        Assert.Equal("campath_key add", editor.Lookup("k"));
    }
}

/// <summary>[T75 part 2] The Demos menu's script list and its Export line (cinematic-playback-scripts.md §7b).</summary>
public class DemoScriptCatalogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "va-campath-cat-" + Guid.NewGuid().ToString("N"));

    public DemoScriptCatalogTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private void Write(string relative, string demoFile, double from = 1, double to = 5)
    {
        var s = new CinematicScript { Name = Path.GetFileNameWithoutExtension(relative) };
        s.Demo.File = demoFile;
        var shot = new CinematicShot { Start = from, End = to, Source = ShotSourceNames.Static };
        shot.Keys.Add(new PoseKey { Time = from, Position = new Vector3(1, 2, 3) });
        s.Shots.Add(shot);
        string path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Assert.Null(CinematicScriptIo.WriteFile(s, path));
    }

    [Fact]
    public void Lists_Only_Scripts_Bound_To_The_Demo_Including_Autosaves()
    {
        Write("b-take.xgcs", "duel.xgd", 12, 63.5);
        Write("a-take.xgcs", "DUEL.xgd");
        Write("other.xgcs", "ctf.xgd");
        Write("autosave/lost.xgcs", "duel.xgd");
        File.WriteAllText(Path.Combine(_dir, "broken.xgcs"), "not a script");
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "x");

        List<DemoScriptEntry> list = DemoScriptCatalog.ForDemo(_dir, "/somewhere/demos/duel.xgd");
        Assert.Equal(new[] { "a-take", "b-take", "lost" }, list.Select(e => e.Name));
        Assert.True(list[2].Autosave);
        Assert.Equal(1, list[1].Shots);
        Assert.Equal(12, list[1].Start);
        Assert.Contains("(autosave)", list[2].Label);
        Assert.Contains("1 shot", list[1].Label);
        Assert.Empty(DemoScriptCatalog.ForDemo(Path.Combine(_dir, "missing"), "duel.xgd"));
        Assert.Empty(DemoScriptCatalog.ForDemo(_dir, ""));
    }

    [Fact]
    public void A_Rescan_Of_Unchanged_Scripts_Parses_Nothing_And_An_Edit_Is_Picked_Up()
    {
        // [T75 review] The menu rescans on every highlight move: only changed files may be parsed again.
        Write("one.xgcs", "duel.xgd");
        Write("two.xgcs", "ctf.xgd");
        int before = DemoScriptCatalog.ParseCount;
        Assert.Single(DemoScriptCatalog.ForDemo(_dir, "duel.xgd"));
        Assert.Equal(before + 2, DemoScriptCatalog.ParseCount);
        Assert.Single(DemoScriptCatalog.ForDemo(_dir, "duel.xgd"));
        Assert.Empty(DemoScriptCatalog.ForDemo(_dir, "other.xgd"));
        Assert.Equal(before + 2, DemoScriptCatalog.ParseCount);

        Write("two.xgcs", "duel.xgd", 2, 9);
        File.SetLastWriteTimeUtc(Path.Combine(_dir, "two.xgcs"), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(2, DemoScriptCatalog.ForDemo(_dir, "duel.xgd").Count);
        Assert.Equal(before + 3, DemoScriptCatalog.ParseCount);
    }

    [Fact]
    public void A_Same_Named_Different_Recording_Is_Marked_And_Sorted_Last()
    {
        // [T75 review] The file name is not the whole binding: parity and length say which recording it was.
        var made = new CinematicScript { Name = "made" };
        made.Demo.File = "duel.xgd";
        made.Demo.BuildParity = 0xAAAA0001;
        made.Demo.DurationSeconds = 60;
        made.Demo.DurationTicks = 4320;
        var shot = new CinematicShot { Start = 1, End = 5, Source = ShotSourceNames.Static };
        shot.Keys.Add(new PoseKey { Time = 1, Position = Vector3.One });
        made.Shots.Add(shot);
        Assert.Null(CinematicScriptIo.WriteFile(made, Path.Combine(_dir, "a-other.xgcs")));
        Write("b-this.xgcs", "duel.xgd");

        var playing = new CinematicDemoBinding { File = "duel.xgd", BuildParity = 0xAAAA0001, DurationSeconds = 90, DurationTicks = 6480 };
        List<DemoScriptEntry> list = DemoScriptCatalog.ForDemo(_dir, "/d/duel.xgd", playing);
        Assert.Equal(new[] { "b-this", "a-other" }, list.Select(e => e.Name));
        Assert.False(list[0].Mismatch);
        Assert.True(list[1].Mismatch);
        Assert.Contains("(other recording?)", list[1].Label);
        Assert.Contains(list[1].Warnings, w => w.Contains("4320"));
    }

    [Fact]
    public void Export_Queues_A_Whole_Script_Capture_Job()
    {
        Write("my take.xgcs", "duel.xgd");
        DemoScriptEntry e = Assert.Single(DemoScriptCatalog.ForDemo(_dir, "duel.xgd"));
        List<string> args = DemoScriptCatalog.ExportCaptureArgs("/d/duel.xgd", e);
        Assert.Equal("my_take", args[2][(args[2].IndexOf('-') + 1)..]);

        var queue = new VortexArena.Net.Capture.CaptureQueue();
        var ctx = new VortexArena.Net.Capture.CaptureConsoleContext("/d/duel.xgd", 0, 0, new VortexArena.Net.Capture.CaptureSettings(), _dir);
        queue.Execute(args, ctx, out bool run);
        Assert.False(run);
        VortexArena.Net.Capture.CaptureJob job = Assert.Single(queue.Jobs);
        Assert.Equal("/d/duel.xgd", job.Demo);
        Assert.Null(job.Range);                                    // the runner trims a script job to the script
        Assert.Equal(VortexArena.Net.Capture.CaptureViewKind.Script, job.Settings.View.Kind);
        Assert.Equal(e.Path, job.Settings.View.Argument);
        Assert.StartsWith(Path.Combine(_dir, "duel-"), job.Output);
    }
}
