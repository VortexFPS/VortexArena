using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Legacy.Replay;
using VortexArena.Net.Capture;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// [T65 x T75] Video capture of a legacy <c>.dem</c>: the capture drive's timeline (<see cref="LegacyCaptureTimeline"/>)
/// over a bundled recording. The movie must not depend on how fast the machine renders: frames are fixed steps of
/// the recording, and the frame clock (the wall clock in a game) moves nothing.
/// </summary>
public class LegacyCaptureTimelineTests
{
    private const string Orchestra = "little-bot-orchestra.dem";

    [Fact]
    public void AdvanceTo_Lands_On_Each_Frame_And_The_Frame_Clock_Moves_Nothing()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        using LegacyDemoRig rig = new(path, warmupSeconds: 0);
        var capture = new LegacyCaptureTimeline(rig.Timeline);
        Assert.True(capture.Paused);
        Assert.True(capture.Seek(12.0));
        Assert.True(rig.Timeline.LastSeek.Restarted); // a capture's seek always starts the recording again
        Assert.Equal(12.0, capture.Time, 6);

        // Paused (the plan's warm-up and settle): game frames of any length do not move the recording.
        for (int i = 0; i < 5; i++)
            rig.Frame(0.5);
        Assert.Equal(12.0, capture.Time, 6);
        capture.AdvanceTo(13.0);
        Assert.Equal(12.0, capture.Time, 6);

        capture.SetSpeed(1f);
        capture.Paused = false;
        for (int n = 1; n <= 30; n++)
        {
            double t = 12.0 + n / 30.0;
            capture.AdvanceTo(t);
            Assert.Equal(t, capture.Time, 6);
            rig.Frame(0.25); // a slow machine's frame: still nothing beyond the fixed step
            Assert.Equal(t, capture.Time, 6);
        }
        Assert.True(rig.Session.DemoPaused); // the session itself never runs on its frame clock
        capture.AdvanceTo(12.5);              // behind the playhead: a capture never rewinds by playing
        Assert.Equal(13.0, capture.Time, 6);
    }

    /// <summary>
    /// Two renders whose machines differ: the frames before the seek (a level loading, the warm-up) take a different
    /// number and length, and the seek still lands both on the same state, program memory included, because a
    /// capture's seek starts the recording again. Through the clip the render child's frame clock is the movie's
    /// (one frame = 1/fps, VideoCaptureHook), so the frames there have one length in both.
    /// </summary>
    [Fact]
    public void Two_Renders_Reach_The_Same_Program_State_Whatever_Came_Before_The_Seek()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        DpDemoIndex index = DpDemoIndex.Scan(path);
        List<string> Render(double before, double preSeekWall)
        {
            using LegacyDemoRig rig = new(path, index, warmupSeconds: 0.5);
            rig.PlayTo(before, preSeekWall);
            var capture = new LegacyCaptureTimeline(rig.Timeline);
            Assert.True(capture.Seek(20.0));
            Assert.True(rig.Timeline.LastSeek.Restarted);
            capture.Paused = false;
            for (int n = 1; n <= 60; n++)
            {
                capture.AdvanceTo(20.0 + n / 60.0);
                rig.Frame(1.0 / 60);
            }
            return LegacyDemoRig.Fingerprint(rig.Session);
        }
        List<string> fast = Render(3.0, 1.0 / 240), slow = Render(7.0, 1.0 / 7);
        Assert.True(fast.SequenceEqual(slow), LegacyDemoRig.Diff(fast, slow));
    }

    /// <summary>What the recording holds (entities, client state, stats) does not depend on the frame clock at all:
    /// renders whose frames are of different lengths read the same messages on the same steps.</summary>
    [Fact]
    public void The_Read_State_Does_Not_Depend_On_The_Frame_Length()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        DpDemoIndex index = DpDemoIndex.Scan(path);
        List<string> Render(double wallFrame)
        {
            using LegacyDemoRig rig = new(path, index, warmupSeconds: 0);
            var capture = new LegacyCaptureTimeline(rig.Timeline);
            Assert.True(capture.Seek(20.0));
            capture.Paused = false;
            for (int n = 1; n <= 60; n++)
            {
                capture.AdvanceTo(20.0 + n / 60.0);
                rig.Frame(wallFrame);
            }
            return LegacyDemoRig.Fingerprint(rig.Session, programMemory: false);
        }
        List<string> fast = Render(1.0 / 240), slow = Render(1.0 / 7);
        Assert.True(fast.SequenceEqual(slow), LegacyDemoRig.Diff(fast, slow));
    }

    [Fact]
    public void A_Capture_Never_Runs_The_Recording_At_Another_Rate()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        using LegacyDemoRig rig = new(path, warmupSeconds: 0);
        rig.Timeline.SetSpeed(2f);
        var capture = new LegacyCaptureTimeline(rig.Timeline);
        Assert.True(capture.Seek(5.0));
        capture.SetSpeed(4f);
        Assert.Equal(1f, rig.Timeline.Speed);
        Assert.True(rig.Timeline.Paused);
    }

    /// <summary>Before the plan's seek a held capture still lets the recording play (a paused DarkPlaces playback
    /// would never read the level's signon), and AdvanceTo does nothing there.</summary>
    [Fact]
    public void Before_The_Seek_The_Recording_Plays_To_Load_Its_Level()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        using LegacyDemoRig rig = new(path, warmupSeconds: 0);
        var capture = new LegacyCaptureTimeline(rig.Timeline);
        capture.Paused = true;
        Assert.False(capture.Engaged);
        Assert.False(rig.Timeline.Paused);
        capture.AdvanceTo(30);
        Assert.True(capture.Time < 1);
        for (int i = 0; i < 120; i++)
            rig.Frame(1.0 / 60);
        Assert.True(capture.Time > 1, $"the recording played to {capture.Time}");
        Assert.False(capture.EffectsFrozen);
        Assert.True(capture.Seek(10));
        Assert.True(capture.Engaged);
        Assert.True(capture.EffectsFrozen);       // held by the plan
        capture.Paused = false;
        Assert.False(capture.EffectsFrozen);      // the clip plays; the session underneath stays paused
        Assert.True(rig.Session.DemoPaused);
    }
}
