using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Legacy.Replay;
using VortexArena.Net.Camera;
using VortexArena.Net.Capture;
using VortexArena.Net.Cinematic;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// [merge seam: T65 capture hardening x T75 .dem capture] Every capture rehearses now (CaptureRenderJob.Rehearse is
/// always true), and a <c>.dem</c> render child runs the same <see cref="CaptureDrivePlan"/> over
/// <see cref="LegacyCaptureTimeline"/> (game/legacy/LegacyGame.Capture.cs). These drive the plan, rehearsal included,
/// the way that file does (position on the clip's level once ready, then step), over a bundled recording: the
/// rehearsal runs, the clip is captured after it, and what the recording holds on the clip's first frame does not
/// depend on the rehearsal or on how the frames before it went, because every seek restarts the recording.
/// [merge review] Also the camera (started cold again at the clip's seek, not only at the rehearsal's) and a clip
/// across a level change (the rehearsal ends in the next level; the recording is positioned back so the real seek
/// keeps the clip's level instead of loading it on the clip's first frames). Both through
/// <see cref="LegacyCaptureDrive"/>, the decisions the render child makes around each step.
/// </summary>
public class LegacyCaptureRehearsalTests
{
    private const string Orchestra = "little-bot-orchestra.dem";
    private const int Fps = 30;

    private sealed record Run(List<string> ClipStart, bool Rehearsed, List<CapturePhase> Phases, CameraAtClip Camera);

    /// <summary>The capture camera as the clip's first frame finds it.</summary>
    private sealed record CameraAtClip(int ColdStartStep, int SeekStep, int PinnedEnteredStep, bool ScriptActionsReset);

    private static Run Render(string path, DpDemoIndex index, bool rehearse, double preReadyWall)
    {
        using LegacyDemoRig rig = new(path, index, warmupSeconds: 0.5);
        var capture = new LegacyCaptureTimeline(rig.Timeline);
        var window = new CaptureTimeRange(20.0, 20.5);
        double tick = rig.Timeline.TickSeconds > 0 ? rig.Timeline.TickSeconds : 1.0 / 30;
        var plan = new CaptureDrivePlan(window, Fps, warmupFrames: 6, prerollSeconds: 0.5, tick, seekNotBeforeFrame: 0, rehearse);
        var phases = new List<CapturePhase>();
        List<string>? clipStart = null;
        // The capture camera as the render child drives it: a pinned director, the override evaluated every frame.
        var camera = new LegacyCameraOverride(() => rig.Session, NullWorldQuery.Instance);
        var pinned = new FakeDirector("pinned") { Next = new ViewPose(new Vector3(100, 0, 0), Vector3.Zero) };
        camera.Core.Register(pinned);
        var program = new ViewPose(Vector3.Zero, Vector3.Zero);
        bool viewApplied = false;
        int coldStartStep = -1, seekStep = -1, pinnedEnters = 0, pinnedEnteredStep = -1;
        ActionCamDirector? earlyScriptActions = null;
        CameraAtClip? atClip = null;
        rig.PlayTo(2.0, preReadyWall); // the level loading: a different number and length of frames per machine
        for (int frame = 0; frame < 4000 && plan.Phase is not (CapturePhase.Done or CapturePhase.Failed); frame++)
        {
            bool ready = LegacyCaptureDrive.BeforeStep(plan, capture, rig.Session.DemoPlaying);
            plan.Step(capture, ready, assetsSettled: true);
            LegacyCaptureDrive.AfterStep(plan, capture);
            if (plan.SeekedThisStep) seekStep = frame;
            switch (LegacyCaptureDrive.CameraStep(plan, capture, viewApplied))
            {
                case LegacyCaptureCameraStep.Apply:
                    viewApplied = true;
                    camera.BeginCapture();
                    coldStartStep = frame;
                    break;
                case LegacyCaptureCameraStep.ColdStart:
                    camera.BeginCapture();
                    coldStartStep = frame;
                    break;
            }
            if (viewApplied)
            {
                Assert.NotNull(camera.Frame("pinned", program, capture.Time, 1f / Fps, CameraInput.None));
                if (pinned.Enters != pinnedEnters)
                {
                    pinnedEnters = pinned.Enters;
                    pinnedEnteredStep = frame;
                }
                if (plan.Phase == CapturePhase.Rehearsal)
                    earlyScriptActions ??= camera.ScriptActions.DirectorFor(1); // the action shots evaluate in the rehearsal
            }
            if (phases.Count == 0 || phases[^1] != plan.Phase)
                phases.Add(plan.Phase);
            if (plan.WindowIndex == 0)
            {
                clipStart = LegacyDemoRig.Fingerprint(rig.Session, programMemory: false);
                atClip = new CameraAtClip(coldStartStep, seekStep, pinnedEnteredStep,
                    earlyScriptActions is null || !ReferenceEquals(earlyScriptActions, camera.ScriptActions.DirectorFor(1)));
            }
            rig.Frame(1.0 / Fps);
        }
        Assert.Equal(CapturePhase.Done, plan.Phase);
        Assert.NotNull(clipStart);
        return new Run(clipStart!, plan.Rehearsed, phases, atClip!);
    }

    [Fact]
    public void A_Dem_Capture_Rehearses_And_Then_Captures_The_Clip()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        DpDemoIndex index = DpDemoIndex.Scan(path);
        Run run = Render(path, index, rehearse: true, preReadyWall: 1.0 / 60);
        Assert.True(run.Rehearsed);
        int rehearsal = run.Phases.IndexOf(CapturePhase.Rehearsal);
        int clip = run.Phases.IndexOf(CapturePhase.Window);
        Assert.True(rehearsal >= 0 && clip > rehearsal, "phases: " + string.Join(" > ", run.Phases));
        Assert.Contains(CapturePhase.Warmup, run.Phases.Skip(rehearsal)); // back to the warm-up after it
    }

    /// <summary>
    /// [merge review] The camera is set up at the first seek, the rehearsal's, but must start cold on the clip's own
    /// seek (LegacyCameraOverride.BeginCapture): the interactive action cameras flood rooms on every rehearsal and
    /// warm-up frame, and how many warm-up frames follow the rehearsal depends on the machine.
    /// </summary>
    [Fact]
    public void The_Capture_Camera_Starts_Cold_On_The_Clip_s_Seek_Not_On_The_Rehearsal_s()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        DpDemoIndex index = DpDemoIndex.Scan(path);
        Run run = Render(path, index, rehearse: true, preReadyWall: 1.0 / 60);
        Assert.True(run.Rehearsed);
        Assert.True(run.Camera.SeekStep >= 0);
        Assert.Equal(run.Camera.SeekStep, run.Camera.ColdStartStep);       // the last cold start is the clip's seek
        Assert.Equal(run.Camera.SeekStep, run.Camera.PinnedEnteredStep);   // the pinned camera took over (a cut) there
        Assert.True(run.Camera.ScriptActionsReset, "the script's action shots kept what the rehearsal flooded");
    }

    // ---- a clip across a level change ---------------------------------------------------------------------

    /// <summary>
    /// What the presentation does with the levels a recording begins (GodotLegacyPresentation.BeginLevel and
    /// EndRestart over <see cref="LegacyRestartWorldKeeper"/>), over a synthetic recording whose levels are its index
    /// segments: a restart arms the keeper with the shown map and the target level and begins every level up to the
    /// target; forward play begins each new level unarmed (a load).
    /// </summary>
    private sealed class LevelModel
    {
        private readonly LegacyDemoRig _rig;
        private readonly LegacyRestartWorldKeeper _keeper = new();
        private bool _restarting;
        private int _playedSegment;

        public string Shown = Map(0);
        public int LoadedOnFrame;
        public int Frame;
        public LegacyRestartLevel? LastRestartLevel;

        public static string Map(int segment) => $"maps/level{segment}.bsp";

        public LevelModel(LegacyDemoRig rig)
        {
            _rig = rig;
            rig.Timeline.SessionStarted += _ =>
            {
                _keeper.Arm(Shown, rig.Timeline.RestartTargetSegment);
                _restarting = true;
            };
            rig.Timeline.Discontinuity += _ =>
            {
                if (!_restarting) return;
                int target = Segment;
                for (int level = 0; level <= target; level++)
                {
                    LegacyRestartLevel r = _keeper.OnLevel(Map(level), worldUsable: true);
                    if (level == target) LastRestartLevel = r;
                    if (r == LegacyRestartLevel.Load) Load(level);
                }
                if (_keeper.Disarm()) Load(target);
                _restarting = false;
                _playedSegment = target;
            };
        }

        private int Segment => _rig.Timeline.Index.SegmentAt(_rig.Timeline.Time);

        private void Load(int segment)
        {
            Shown = Map(segment);
            LoadedOnFrame = Frame;
        }

        /// <summary>After each frame: a level forward play reached begins (and loads).</summary>
        public void Poll()
        {
            while (_playedSegment < Segment)
            {
                _playedSegment++;
                Assert.Equal(LegacyRestartLevel.Load, _keeper.OnLevel(Map(_playedSegment), worldUsable: true));
                Load(_playedSegment);
            }
        }

        /// <summary>The scene settles a few frames after a load (SceneSettled: three frames without builds).</summary>
        public bool Settled => Frame - LoadedOnFrame >= 3;
    }

    /// <summary>A recording that changes level: the bundled one twice over (its messages again after its own), so the
    /// second copy's serverinfo begins a second level.</summary>
    private static string TwoLevelDemo()
    {
        byte[] one = File.ReadAllBytes(LegacyDemoRig.BundledDemo(Orchestra));
        int header = Array.IndexOf(one, (byte)'\n') + 1;
        string path = Path.Combine(Path.GetTempPath(), "va-capture-levels-" + Guid.NewGuid().ToString("N") + ".dem");
        using (FileStream f = File.Create(path))
        {
            f.Write(one);
            f.Write(one, header, one.Length - header);
        }
        return path;
    }

    [Fact]
    public void A_Rehearsal_Across_A_Level_Change_Leaves_The_Clip_s_Level_Loaded_And_Settled_For_The_Seek()
    {
        string path = TwoLevelDemo();
        try
        {
            DpDemoIndex index = DpDemoIndex.Scan(path);
            Assert.Equal(2, index.Segments.Count);
            double change = index.Segments[1].TimelineOffset;
            using LegacyDemoRig rig = new(path, index, warmupSeconds: 0.5);
            var model = new LevelModel(rig);
            var capture = new LegacyCaptureTimeline(rig.Timeline);
            // The clip starts a second before the level change and ends a second after it.
            var window = new CaptureTimeRange(change - 1.0, change + 1.0);
            double tick = rig.Timeline.TickSeconds > 0 ? rig.Timeline.TickSeconds : 1.0 / 30;
            var plan = new CaptureDrivePlan(window, Fps, warmupFrames: 6, prerollSeconds: 0.5, tick, seekNotBeforeFrame: 0, rehearse: true);
            Assert.Equal(0, index.SegmentAt(plan.SeekTarget));
            bool crossed = false, seeked = false;
            rig.PlayTo(2.0);
            model.Poll();
            for (int frame = 0; frame < 4000 && plan.Phase is not (CapturePhase.Done or CapturePhase.Failed); frame++)
            {
                model.Frame = frame;
                bool ready = LegacyCaptureDrive.BeforeStep(plan, capture, rig.Session.DemoPlaying);
                plan.Step(capture, ready, assetsSettled: model.Settled);
                LegacyCaptureDrive.AfterStep(plan, capture);
                if (plan.SeekedThisStep)
                {
                    seeked = true;
                    Assert.True(crossed, "the rehearsal did not reach the second level; the case is not exercised");
                    // The real seek's restart found the clip's level already shown: kept, not loaded inside the seek.
                    Assert.Equal(LegacyRestartLevel.Keep, model.LastRestartLevel);
                    Assert.Equal(LevelModel.Map(0), model.Shown);
                    Assert.True(model.LoadedOnFrame < frame - 2, $"the clip's level loaded on frame {model.LoadedOnFrame}, the seek is on {frame}");
                }
                rig.Frame(1.0 / Fps);
                model.Poll();
                if (plan.Phase == CapturePhase.Rehearsal && model.Shown == LevelModel.Map(1))
                    crossed = true; // the rehearsal played into the next level and loaded it
            }
            Assert.Equal(CapturePhase.Done, plan.Phase);
            Assert.True(seeked && crossed);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void The_Clip_s_First_Frame_Does_Not_Depend_On_The_Rehearsal_Or_The_Frames_Before_It()
    {
        string path = LegacyDemoRig.BundledDemo(Orchestra);
        DpDemoIndex index = DpDemoIndex.Scan(path);
        Run fast = Render(path, index, rehearse: true, preReadyWall: 1.0 / 240);
        Run slow = Render(path, index, rehearse: true, preReadyWall: 1.0 / 7);
        Run plain = Render(path, index, rehearse: false, preReadyWall: 1.0 / 60);
        Assert.True(fast.ClipStart.SequenceEqual(slow.ClipStart), LegacyDemoRig.Diff(fast.ClipStart, slow.ClipStart));
        Assert.True(fast.ClipStart.SequenceEqual(plain.ClipStart), LegacyDemoRig.Diff(fast.ClipStart, plain.ClipStart));
    }
}
