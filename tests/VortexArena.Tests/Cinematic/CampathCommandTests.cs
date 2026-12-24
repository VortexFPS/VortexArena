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

/// <summary>[T75] The campath_* console commands (cinematic-playback-scripts.md §6) over a fake host.</summary>
public class CampathCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "va-campath-cmd-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHost _host;
    private readonly CampathSession _session = new();
    private readonly List<string> _out = new();

    public CampathCommandTests() => _host = new FakeHost(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>Run one console line (split like the console: whitespace, double quotes group).</summary>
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

    private void At(double t, float x, float y = 0, float z = 0, float yaw = 0)
    {
        _host.Clock.Time = t;
        _host.Pose = new ViewPose(new Vector3(x, y, z), new Vector3(0, yaw, 0));
    }

    [Fact]
    public void Shot_Add_Action_Takes_A_Subject() // [T75 x T79]
    {
        At(2, 0);
        Assert.Contains("action <who>", Run("campath_shot add action from 2 to 6"));
        Assert.Null(_session.Script?.Shots.Find(sh => sh.Source == ShotSourceNames.Action));
        Run("campath_shot add action Pika from 2 to 6");
        CinematicShot shot = Assert.Single(Script.Shots, sh => sh.Source == ShotSourceNames.Action);
        Assert.Equal(1, shot.SubjectId);
        Assert.Equal(2.0, shot.Start);
        Assert.Equal(6.0, shot.End);
    }

    [Fact]
    public void Every_Command_Is_Known_And_Others_Are_Not_Ours()
    {
        Assert.Equal(16, CampathCommands.All.Count);
        Assert.All(CampathCommands.All, c => Assert.StartsWith("campath_", c.Name));
        Assert.True(CampathCommands.IsCampathCommand("CAMPATH_KEY"));
        Assert.False(CampathCommands.Run(new[] { "demo_seek", "1" }, _host, _session, _out.Add));
        Assert.False(CampathCommands.Run(Array.Empty<string>(), _host, _session, _out.Add));
    }

    [Fact]
    public void Key_Add_At_The_Camera_Builds_A_Cinematic_Shot_Spanning_The_Keys()
    {
        At(2, 0);
        Assert.Contains("key 0.0", Run("campath_key add"));
        At(4, 100, yaw: 90);
        Assert.Contains("key 0.1", Run("campath_key add"));
        At(3, 50);
        Assert.Contains("key 0.1", Run("campath_key add"));     // between the two: sorted in
        Assert.Single(Script.Shots);
        CinematicShot s = Script.Shots[0];
        Assert.Equal(ShotSourceNames.Cinematic, s.Source);
        Assert.Equal(2.0, s.Start);
        Assert.Equal(4.001, s.End, 6);                            // first key to last: not to the demo's end
        Assert.Equal(new[] { 2.0, 3, 4 }, s.Keys.Select(k => k.Time));
        Assert.Equal("duel.xgd", Script.Demo.File);              // bound to the playing demo
        Assert.True(_session.Dirty);
        At(3, 999);
        Run("campath_key add");                                  // the same time: replaced, not duplicated
        Assert.Equal(3, s.Keys.Count);
        Assert.Equal(999f, s.Keys[1].Position.X);
    }

    [Fact]
    public void Key_Add_From_Explicit_Values_Works_Without_A_Camera_For_Cfg_Macros()
    {
        _host.Pose = null;
        Assert.Contains("no camera", Run("campath_key add"));
        Run("campath_key add 1:02.5 10 20 30 5 90 0 100");
        PoseKey k = Script.Shots[0].Keys[0];
        Assert.Equal(62.5, k.Time);
        Assert.Equal(new Vector3(10, 20, 30), k.Position);
        Assert.Equal(new Vector3(5, 90, 0), k.Angles);
        Assert.Equal(100f, k.Fov);
        Assert.Contains("usage", Run("campath_key add 1 2 3"));
        Assert.Contains("fov", Run("campath_key add 5 0 0 0 0 0 0 400"));
        Assert.Contains("usage", Run("campath_key add 5 nan 0 0 0 0"));
        Assert.Single(Script.Shots[0].Keys);
    }

    [Fact]
    public void Key_Angles_Use_The_File_Limit_Not_The_Larger_Position_Limit()
    {
        Run("campath_key add 0 100001 0 0 100000 -100000");
        Run("campath_save take");
        Assert.False(_session.Dirty);
        Run("campath_key set 0.0 pos 7 8 9 ang 0 100001");
        Run("campath_key add 1 0 0 0 -100001 0");
        Run("campath_key add 2 0 0 0 0 0 100001");
        PoseKey key = Assert.Single(Script.Shots[0].Keys);
        Assert.Equal(new Vector3(100001, 0, 0), key.Position);
        Assert.Equal(new Vector3(100000, -100000, 0), key.Angles);
        Assert.False(_session.Dirty);
    }

    [Fact]
    public void Key_Insert_Delete_Move_And_Set()
    {
        Run("campath_key add 0 0 0 0 0 0");
        Run("campath_key add 2 100 0 0 0 90");
        Assert.Contains("key 0.1", Run("campath_key insert 0"));         // half way, on the curve
        PoseKey mid = Script.Shots[0].Keys[1];
        Assert.Equal(1.0, mid.Time);
        Assert.Equal(50f, mid.Position.X, 2);
        Assert.Contains("last key", Run("campath_key insert 2"));

        Run("campath_key move 1 1.5");
        Assert.Equal(1.5, Script.Shots[0].Keys[1].Time);
        Assert.Contains("already has a key", Run("campath_key move 1 2"));

        Run("campath_key set 0.1 pos 1 2 3 ang 4 5 6 fov 75 ease inout lookat bob");
        PoseKey e = Script.Shots[0].Keys[1];
        Assert.Equal(new Vector3(1, 2, 3), e.Position);
        Assert.Equal(new Vector3(4, 5, 6), e.Angles);
        Assert.Equal(75f, e.Fov);
        Assert.Equal(KeyEase.EaseInOut, e.Ease);
        Assert.Equal(3, e.LookAtId);
        Run("campath_key set 1 lookat none");
        Assert.Equal(0, Script.Shots[0].Keys[1].LookAtId);
        At(1.5, 7, 7, 7, 45);
        Run("campath_key set 1 here");
        Assert.Equal(new Vector3(7, 7, 7), Script.Shots[0].Keys[1].Position);
        Assert.Contains("unknown field", Run("campath_key set 1 colour red"));
        Assert.Contains("no keyframe", Run("campath_key set 9 fov 90"));

        Run("campath_key delete 1");
        Assert.Equal(2, Script.Shots[0].Keys.Count);
        Run("campath_key delete 0.1");
        Assert.Contains("removed", Run("campath_key delete 0"));
        Assert.Empty(Script.Shots);
    }

    [Fact]
    public void Shot_Add_Cut_Blend_Range_Set_And_Delete()
    {
        Run("campath_key add 0 0 0 0 0 0");
        Run("campath_key add 5 100 0 0 0 0");
        string r = Run("campath_shot add follow Pika firstperson from 5 to 9");
        Assert.Contains("shot 1", r);
        CinematicShot f = Script.Shots[1];
        Assert.Equal(ShotSourceNames.Follow, f.Source);
        Assert.Equal(1, f.SubjectId);                      // colour codes ignored, by name
        Assert.Equal(FollowView.FirstPerson, f.View);
        Assert.Contains("several", Run("campath_shot add follow B from 9 to 10")); // Bot or Bob
        Run("campath_shot add follow 2 from 9 to 12");
        Assert.Equal(2, Script.Shots[2].SubjectId);

        At(12, 1, 2, 3);
        Run("campath_shot add static from 12 to 14");    // a static shot takes the camera's pose
        Assert.Equal(new Vector3(1, 2, 3), Script.Shots[3].Keys[0].Position);
        Run("campath_shot add director action Bot to 20"); // from the playhead (12)... carves the static out
        Assert.Equal(ShotSourceNames.Director, Script.Shots.Last().Source);
        Assert.Contains("unknown shot source", Run("campath_shot add teleporter from 30 to 31"));

        Run("campath_shot blend 0.5 1");
        Assert.Equal(ShotTransition.Blend, Script.Shots[1].Transition);
        Assert.Equal(0.5, Script.Shots[1].BlendSeconds);
        Assert.Contains("usage", Run("campath_shot blend 1000 1"));
        Run("campath_shot cut 1");
        Assert.Equal(ShotTransition.Cut, Script.Shots[1].Transition);

        Assert.Contains("overlaps", Run("campath_shot range 1 4 9"));
        Run("campath_shot range 1 5 8");
        Assert.Equal((5.0, 8.0), (Script.Shots[1].Start, Script.Shots[1].End));
        Run("campath_shot set 1 view chase");
        Run("campath_shot set 1 distance 300");
        Assert.Equal(FollowView.Chase, Script.Shots[1].View);
        Assert.Equal(300f, Script.Shots[1].ChaseDistance);
        Assert.Contains("distance", Run("campath_shot set 1 distance 99999"));

        int before = Script.Shots.Count;
        Run("campath_shot delete 1");
        Assert.Equal(before - 1, Script.Shots.Count);
        Assert.Contains("no shot", Run("campath_shot delete 99"));

        var errors = new List<string>();
        CinematicScriptIo.Validate(Script, ShotSourceRegistry.Default, errors, new List<string>());
        Assert.Empty(errors); // whatever the commands did, the script is still a valid one
    }

    [Fact]
    public void An_Unreadable_Edit_Neither_Replaces_A_Good_File_Nor_Creates_An_Autosave()
    {
        Run("campath_new take");
        Run("campath_key add 0 0 0 0 0 0");
        Run("campath_save");
        string path = Path.Combine(_dir, "take.xgcs");
        // A pose can also come from the flight recorder or an editor, not just parsed arguments.
        Script.Shots[0].Keys[0].Angles = new Vector3(0, CinematicScriptIo.MaxAngle + 1, 0);
        _session.Dirty = true;
        int edited = _session.Revision;
        _host.Clock.Duration = 10;
        double duration = Script.Demo.DurationSeconds;
        Assert.Contains("ang", Run("campath_save"));
        Assert.True(_session.Dirty);
        Assert.Equal(edited, _session.Revision);
        Assert.Equal(duration, Script.Demo.DurationSeconds);
        Assert.Equal(Vector3.Zero, CinematicScriptIo.ReadFile(path).Script!.Shots[0].Keys[0].Angles);
        Assert.Null(CampathCommands.AutosaveIfDirty(_session, _dir));
        Assert.False(File.Exists(Path.Combine(_dir, "autosave", "take.xgcs")));
    }

    [Fact]
    public void A_Compact_Script_That_Expands_Past_The_Byte_Limit_Survives_Save_And_Rename()
    {
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "compact.xgcs");
        using (var file = new StreamWriter(path))
        {
            file.Write("{\"schemaVersion\":1,\"shots\":[{\"start\":0,\"end\":60000,\"keys\":[");
            for (int i = 0; i < 60000; i++)
            {
                if (i > 0) file.Write(',');
                file.Write($"{{\"t\":{i},\"pos\":[0,0,0]}}");
            }
            file.Write("]}]}");
        }
        long originalSize = new FileInfo(path).Length;
        Assert.Contains("loaded", Run("campath_load compact"));
        Run("campath_key set 0.0 pos 1 2 3");
        Assert.Contains("bytes", Run("campath_save"));
        Assert.True(_session.Dirty);
        Assert.Contains("bytes", Run("campath_rename compact larger"));
        Assert.Equal(path, _session.Path);
        Assert.False(File.Exists(Path.Combine(_dir, "larger.xgcs")));
        Assert.Equal(originalSize, new FileInfo(path).Length);
        Assert.Equal(Vector3.Zero, CinematicScriptIo.ReadFile(path).Script!.Shots[0].Keys[0].Position);
    }

    [Fact]
    public void Save_Load_List_And_Info_Round_Trip_Through_The_Scripts_Folder()
    {
        Run("campath_new intro");
        Run("campath_key add 0 0 0 0 0 0");
        Run("campath_key add 3 30 0 0 0 0");
        Assert.Contains("saved", Run("campath_save"));
        Assert.True(File.Exists(Path.Combine(_dir, "intro.xgcs")));
        Assert.False(_session.Dirty);
        Run("campath_save sub/take2");
        Assert.True(File.Exists(Path.Combine(_dir, "sub", "take2.xgcs")));
        Assert.Contains("intro", Run("campath_list"));

        _session.Script = null;
        Assert.Contains("loaded 'intro'", Run("campath_load intro"));
        Assert.Equal(2, Script.Shots[0].Keys.Count);
        Assert.Contains("intro", Run("campath_info"));
        Assert.Contains("0.1", Run("campath_info 0"));

        // Binding warnings on load.
        _host.Clock.Duration = 2;
        Assert.Contains("past the end", Run("campath_load intro"));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/../../escape")]
    [InlineData("..\\escape")]
    public void Names_Cannot_Climb_Out_Of_The_Scripts_Folder(string name)
    {
        Run("campath_new x");
        Run("campath_key add 0 0 0 0 0 0");
        Assert.Contains("..", Run($"campath_save {name}"));
        Assert.Contains("..", Run($"campath_load {name}"));
        Assert.Empty(Directory.Exists(Path.GetDirectoryName(_dir)!) ? Directory.GetFiles(Path.GetDirectoryName(_dir)!, "escape*") : Array.Empty<string>());
    }

    [Fact]
    public void Save_Always_Writes_An_Xgcs_File()
    {
        Assert.True(CampathCommands.TryResolvePath(_dir, "autoexec.cfg", out string p, out _));
        Assert.EndsWith("autoexec.cfg.xgcs", p);
        Assert.True(CampathCommands.TryResolvePath(_dir, "a.XGCS", out p, out _));
        Assert.EndsWith("a.XGCS", p);
        Assert.False(CampathCommands.TryResolvePath(_dir, "  ", out _, out _));
    }

    [Fact]
    public void Load_Refuses_A_Broken_File_And_Keeps_The_Current_Script()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "bad.xgcs"), "{ \"schemaVersion\": 7 }");
        Run("campath_key add 0 0 0 0 0 0");
        CinematicScript keep = Script;
        Assert.Contains("cannot load", Run("campath_load bad"));
        Assert.Same(keep, _session.Script);
    }

    [Fact]
    public void Play_Seeks_Resumes_And_Previews_Stop_Restores()
    {
        Assert.Contains("no shots", Run("campath_play"));
        Run("campath_key add 10 0 0 0 0 0");
        Run("campath_key add 20 0 0 0 0 0");
        _host.Clock.Paused = true;
        Run("campath_play start");
        Assert.Equal(10.0, _host.Clock.Time);
        Assert.False(_host.Clock.Paused);
        Assert.True(_host.Preview);
        Run("campath_play 15");
        Assert.Equal(15.0, _host.Clock.Time);
        Assert.Contains("stopped", Run("campath_stop"));
        Assert.False(_host.Preview);
        Assert.Contains("not previewing", Run("campath_stop"));
    }

    [Fact]
    public void Goto_Pauses_Seeks_And_Places_The_Camera_At_The_Key()
    {
        Run("campath_key add 10 1 2 3 4 5");
        Run("campath_key add 20 6 7 8 9 10");
        _host.Preview = true;
        Assert.Contains("no shot at the playhead", Run("campath_goto 1")); // "n" is in the active shot: none at 0 s
        Assert.Contains("at key 0.1", Run("campath_goto 0.1"));
        Assert.True(_host.Clock.Paused);
        Assert.Equal(20.0, _host.Clock.Time);
        Assert.False(_host.Preview);
        Assert.Equal(new Vector3(6, 7, 8), _host.Placed.Last().Origin);
        Assert.Contains("at shot 0", Run("campath_goto shot 0"));
        Assert.Equal(10.0, _host.Clock.Time);
        Assert.Contains("no keyframe", Run("campath_goto 7"));
    }

    [Fact]
    public void Record_Samples_At_The_Rate_And_Bakes_Keys_Within_Tolerance()
    {
        Run("campath_record 20");
        Assert.True(_session.Recording);
        // The demo plays at 60 fps for 4 s; the camera flies a curve.
        for (int f = 0; f <= 240; f++)
        {
            double t = 30 + f / 60.0;
            float s = f / 60f;
            _session.Tick(t, new ViewPose(new Vector3(s * 100, MathF.Sin(s) * 80, 50), new Vector3(0, s * 20, 0)));
        }
        int recorded = _session.RecordedSamples.Count;
        Assert.InRange(recorded, 78, 82);                        // 20 Hz of demo time, not of frames
        string r = Run("campath_record stop");
        Assert.Contains("baked", r);
        Assert.False(_session.Recording);
        CinematicShot shot = Script.Shots.Single();
        Assert.Equal(30.0, shot.Start);
        Assert.InRange(shot.End, 33.9, 34.0);
        Assert.True(shot.Keys.Count < recorded / 2);

        // Paused (the demo time stands still) or no camera: nothing is recorded.
        Run("campath_record");
        for (int f = 0; f < 30; f++)
            _session.Tick(50, new ViewPose(Vector3.Zero, Vector3.Zero));
        _session.Tick(50.1, null);
        Assert.True(_session.RecordedSamples.Count <= 1);
        Assert.Contains("nothing recorded", Run("campath_record stop"));
        Assert.Contains("not recording", Run("campath_record cancel"));
        Assert.Contains("usage", Run("campath_record 500"));
    }

    [Fact]
    public void Recorder_Restarts_On_A_Backward_Seek_And_Is_Capped()
    {
        _session.StartRecording(120);
        for (int i = 0; i < 100; i++)
            _session.Tick(10 + i / 60.0, new ViewPose(new Vector3(i, 0, 0), Vector3.Zero));
        _session.Tick(5, new ViewPose(Vector3.Zero, Vector3.Zero)); // seek back: what came after 5 s is dropped
        Assert.All(_session.RecordedSamples, s => Assert.True(s.Time <= 5));
        for (int i = 0; i < CampathSession.MaxRecordedSamples + 50; i++)
            _session.Tick(6 + i / 120.0, new ViewPose(Vector3.Zero, Vector3.Zero));
        Assert.Equal(CampathSession.MaxRecordedSamples, _session.RecordedSamples.Count);
        Assert.True(_session.RecorderFull);
    }

    [Fact]
    public void Subjects_Resolve_By_Id_Name_Or_Unique_Prefix()
    {
        var players = new List<(int, string)> { (1, "^1Pi^7ka"), (2, "Bot"), (3, "Bob") };
        Assert.True(CampathSubjects.TryResolve("pika", players, out int id, out _));
        Assert.Equal(1, id);
        Assert.True(CampathSubjects.TryResolve("3", players, out id, out _));
        Assert.Equal(3, id);
        Assert.True(CampathSubjects.TryResolve("Bot", players, out id, out _));
        Assert.Equal(2, id);
        Assert.False(CampathSubjects.TryResolve("Bo", players, out _, out string? err));
        Assert.Contains("several", err);
        Assert.False(CampathSubjects.TryResolve("zed", players, out _, out _));
        Assert.Equal("Pika", CampathSubjects.StripColors("^1Pi^xF00ka"));
    }
}
