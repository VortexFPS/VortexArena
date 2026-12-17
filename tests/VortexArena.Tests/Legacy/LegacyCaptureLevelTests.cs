using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Legacy.Replay;
using VortexArena.Net.Camera;
using VortexArena.Net.Cinematic;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// [T65 x T75] A .dem capture across a level change (review of the editor-UX branch): the clip's level must be the one
/// that loads and settles BEFORE the seek, and the seek's restart must not load the levels it reads through, or the
/// clip begins on models still being built. Also the capture camera's clean start (no blend from the viewer's view,
/// action cameras cold).
/// </summary>
public class LegacyCaptureLevelTests
{
    private const string Orchestra = "little-bot-orchestra.dem";

    // ---- which levels a restart loads ----------------------------------------------------------------------

    [Fact]
    public void A_Restart_To_The_Shown_Level_Reads_The_Earlier_Levels_Through_And_Keeps_The_Shown_Map()
    {
        var keeper = new LegacyRestartWorldKeeper();
        keeper.Arm("maps/b.bsp", targetLevel: 2);
        Assert.Equal(LegacyRestartLevel.PassThrough, keeper.OnLevel("maps/a.bsp", worldUsable: true));
        Assert.Equal(LegacyRestartLevel.PassThrough, keeper.OnLevel("maps/b.bsp", worldUsable: true)); // b twice: level 1 is not the target
        Assert.Equal(LegacyRestartLevel.Keep, keeper.OnLevel("maps/b.bsp", worldUsable: true));
        Assert.False(keeper.Armed);
        Assert.False(keeper.Disarm());                      // kept: nothing to load after the seek
        Assert.Equal(LegacyRestartLevel.Load, keeper.OnLevel("maps/c.bsp", worldUsable: true)); // later levels load
    }

    [Fact]
    public void A_Restart_Into_Another_Map_Loads_It_And_Only_It()
    {
        var keeper = new LegacyRestartWorldKeeper();
        keeper.Arm("maps/b.bsp", targetLevel: 1);
        Assert.Equal(LegacyRestartLevel.PassThrough, keeper.OnLevel("maps/b.bsp", true));
        Assert.Equal(LegacyRestartLevel.Load, keeper.OnLevel("maps/a.bsp", true));
        Assert.False(keeper.Disarm());
    }

    [Fact]
    public void A_Backward_Seek_On_The_Shown_Level_Keeps_It_As_Before()
    {
        var keeper = new LegacyRestartWorldKeeper();
        keeper.Arm("maps/a.bsp", targetLevel: 0);
        Assert.Equal(LegacyRestartLevel.Keep, keeper.OnLevel("maps/a.bsp", true));
        keeper.Arm("maps/a.bsp", targetLevel: 0);
        Assert.Equal(LegacyRestartLevel.Load, keeper.OnLevel("maps/z.bsp", true));
    }

    [Fact]
    public void Nothing_Shown_Or_An_Unusable_World_Loads_Every_Level()
    {
        var keeper = new LegacyRestartWorldKeeper();
        keeper.Arm(null, 3);
        Assert.Equal(LegacyRestartLevel.Load, keeper.OnLevel("maps/a.bsp", true));
        keeper.Arm("maps/a.bsp", 3);
        Assert.Equal(LegacyRestartLevel.Load, keeper.OnLevel("maps/a.bsp", worldUsable: false));
        Assert.Equal(LegacyRestartLevel.Load, keeper.OnLevel("maps/b.bsp", true)); // disarmed by the unusable world
        // Not armed at all (an ordinary level change): load.
        Assert.Equal(LegacyRestartLevel.Load, new LegacyRestartWorldKeeper().OnLevel("maps/a.bsp", true));
    }

    [Fact]
    public void A_Seek_That_Stops_In_A_Level_It_Read_Through_Says_So_Once()
    {
        // The index saw fewer levels than the recording holds (a level with no stamped update), or the recording
        // ended early: the restart stopped in a level it never loaded.
        var keeper = new LegacyRestartWorldKeeper();
        keeper.Arm("maps/b.bsp", targetLevel: 3);
        Assert.Equal(LegacyRestartLevel.PassThrough, keeper.OnLevel("maps/a.bsp", true));
        Assert.True(keeper.Disarm());
        Assert.False(keeper.Disarm());
        Assert.Equal(LegacyRestartLevel.Load, keeper.OnLevel("maps/a.bsp", true));
        // Armed but no level begun (no serverinfo read): nothing to load.
        keeper.Arm("maps/b.bsp", 2);
        Assert.False(keeper.Disarm());
    }

    // ---- the timeline names the level a seek lands in --------------------------------------------------------

    [Fact]
    public void A_Seek_Tells_Which_Level_It_Lands_In_Before_The_New_Session_Starts()
    {
        string path = Path.Combine(Path.GetTempPath(), "va-two-levels-" + Guid.NewGuid().ToString("N") + ".dem");
        File.WriteAllBytes(path, LegacyDemoTimelineTests.SyntheticDemo(new[] { 10.0, 10.5, 11.0, 12.0, 1.0, 2.0, 3.0, 4.0 }, false).ToArray());
        try
        {
            using LegacyDemoRig rig = new(path, warmupSeconds: 0);
            Assert.Equal(2, rig.Timeline.Index.Segments.Count);
            var seen = new List<int>();
            rig.Timeline.SessionStarted += _ => seen.Add(rig.Timeline.RestartTargetSegment);
            Assert.True(rig.Timeline.Seek(3.5, restart: true));
            Assert.True(rig.Timeline.Seek(0.5, restart: true));
            Assert.Equal(new[] { 1, 0 }, seen);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- positioning: the clip's level is the one loaded before the seek -------------------------------------

    [Fact]
    public void Positioning_Puts_The_Recording_On_The_Target_And_Holds_It_There()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        using LegacyDemoRig rig = new(path, warmupSeconds: 0);
        var capture = new LegacyCaptureTimeline(rig.Timeline);
        rig.PlayTo(2.0);
        Assert.True(capture.Position(40.0));
        Assert.True(rig.Timeline.LastSeek.Restarted);
        Assert.True(capture.Positioned);
        Assert.False(capture.Engaged);
        Assert.Equal(40.0, capture.Time, 6);
        // The plan's warm-up: frames of any length, held or "playing", do not move it on (into another level).
        for (int i = 0; i < 30; i++)
            rig.Frame(0.5);
        capture.Paused = false;
        rig.Frame(0.5);
        capture.SetSpeed(1f);
        rig.Frame(0.5);
        Assert.Equal(40.0, capture.Time, 6);
        Assert.True(capture.EffectsFrozen);
        capture.AdvanceTo(41);                  // not engaged: the plan's AdvanceTo moves nothing yet
        Assert.Equal(40.0, capture.Time, 6);
        // The plan's seek takes over as before.
        Assert.True(capture.Seek(39.0));
        Assert.True(capture.Engaged);
        Assert.True(rig.Timeline.LastSeek.Restarted);
        capture.Paused = false;
        capture.AdvanceTo(39.5);
        Assert.Equal(39.5, capture.Time, 6);
    }

    /// <summary>Positioning is invisible in the clip: the seek's restart still lands on the recording's own state,
    /// whether the frames before it positioned (and held for however long) or not.</summary>
    [Fact]
    public void A_Positioned_Render_Reaches_The_Same_State_As_One_That_Was_Not()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        DpDemoIndex index = DpDemoIndex.Scan(path);
        List<string> Render(bool position, int heldFrames)
        {
            using LegacyDemoRig rig = new(path, index, warmupSeconds: 0.5);
            rig.PlayTo(1.0);
            var capture = new LegacyCaptureTimeline(rig.Timeline);
            if (position)
            {
                Assert.True(capture.Position(20.0));
                for (int i = 0; i < heldFrames; i++)
                    rig.Frame(1.0 / 60, draw: true);
            }
            Assert.True(capture.Seek(20.0));
            capture.Paused = false;
            for (int n = 1; n <= 60; n++)
            {
                capture.AdvanceTo(20.0 + n / 60.0);
                rig.Frame(1.0 / 60);
            }
            return LegacyDemoRig.Fingerprint(rig.Session);
        }
        List<string> plain = Render(false, 0), held = Render(true, 37), longer = Render(true, 211);
        Assert.True(plain.SequenceEqual(held), LegacyDemoRig.Diff(plain, held));
        Assert.True(plain.SequenceEqual(longer), LegacyDemoRig.Diff(plain, longer));
    }

    // ---- the capture camera starts clean -------------------------------------------------------------------

    private static LegacyCameraOverride Override(out FakeDirector a, out FakeDirector b)
    {
        var camera = new LegacyCameraOverride(() => null, NullWorldQuery.Instance);
        a = new FakeDirector("viewer") { Next = new ViewPose(new Vector3(1, 2, 3), Vector3.Zero) };
        b = new FakeDirector("pinned") { Next = new ViewPose(new Vector3(100, 0, 0), new Vector3(0, 90, 0)) };
        camera.Core.Register(a);
        camera.Core.Register(b);
        return camera;
    }

    [Fact]
    public void Without_BeginCapture_A_Switch_Blends_From_The_Viewers_Director()
    {
        LegacyCameraOverride camera = Override(out _, out _);
        var program = new ViewPose(Vector3.Zero, Vector3.Zero);
        Assert.NotNull(camera.Frame("viewer", program, 1.0, 1 / 60f, CameraInput.None));
        Assert.NotNull(camera.Frame("pinned", program, 1.0 + 1 / 60.0, 1 / 60f, CameraInput.None));
        Assert.True(camera.Core.Blending); // the 0.3 s switch blend: the reason for BeginCapture
    }

    [Fact]
    public void BeginCapture_Cuts_To_The_Pinned_Camera_And_Starts_Action_Cameras_Cold()
    {
        LegacyCameraOverride camera = Override(out FakeDirector viewer, out FakeDirector pinned);
        var program = new ViewPose(Vector3.Zero, Vector3.Zero);
        Assert.NotNull(camera.Frame("viewer", program, 1.0, 1 / 60f, CameraInput.None));
        Assert.True(camera.Driving);
        ActionCamDirector scriptAction = camera.ScriptActions.DirectorFor(1);

        camera.BeginCapture();
        Assert.False(camera.Driving);
        Assert.Null(camera.Core.Active);
        Assert.Equal(1, viewer.Exits);
        Assert.NotSame(scriptAction, camera.ScriptActions.DirectorFor(1)); // the script's action shots start cold

        ViewPose? first = camera.Frame("pinned", program, 2.0, 1 / 60f, CameraInput.None);
        Assert.False(camera.Core.Blending);
        Assert.Equal(pinned.Next, first); // the clip's first frame is the pinned camera's own pose, no glide
    }
}
