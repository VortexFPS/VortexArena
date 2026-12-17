using System.Collections.Generic;
using System.Linq;
using VortexArena.Legacy.Replay;
using VortexArena.Net.Capture;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// [merge seam: T65 capture hardening x T75 .dem capture] Every capture rehearses now (CaptureRenderJob.Rehearse is
/// always true), and a <c>.dem</c> render child runs the same <see cref="CaptureDrivePlan"/> over
/// <see cref="LegacyCaptureTimeline"/> (game/legacy/LegacyGame.Capture.cs). These drive the plan, rehearsal included,
/// the way that file does (position on the clip's level once ready, then step), over a bundled recording: the
/// rehearsal runs, the clip is captured after it, and what the recording holds on the clip's first frame does not
/// depend on the rehearsal or on how the frames before it went, because every seek restarts the recording.
/// </summary>
public class LegacyCaptureRehearsalTests
{
    private const string Orchestra = "little-bot-orchestra.dem";
    private const int Fps = 30;

    private sealed record Run(List<string> ClipStart, bool Rehearsed, List<CapturePhase> Phases);

    private static Run Render(string path, DpDemoIndex index, bool rehearse, double preReadyWall)
    {
        using LegacyDemoRig rig = new(path, index, warmupSeconds: 0.5);
        var capture = new LegacyCaptureTimeline(rig.Timeline);
        var window = new CaptureTimeRange(20.0, 20.5);
        double tick = rig.Timeline.TickSeconds > 0 ? rig.Timeline.TickSeconds : 1.0 / 30;
        var plan = new CaptureDrivePlan(window, Fps, warmupFrames: 6, prerollSeconds: 0.5, tick, seekNotBeforeFrame: 0, rehearse);
        var phases = new List<CapturePhase>();
        List<string>? clipStart = null;
        rig.PlayTo(2.0, preReadyWall); // the level loading: a different number and length of frames per machine
        for (int frame = 0; frame < 4000 && plan.Phase is not (CapturePhase.Done or CapturePhase.Failed); frame++)
        {
            bool ready = rig.Session.DemoPlaying;
            if (ready && !capture.Positioned && !capture.Engaged && plan.Phase == CapturePhase.WaitingForReplay)
            {
                Assert.True(capture.Position(plan.SeekTarget));
                ready = false;
            }
            plan.Step(capture, ready, assetsSettled: true);
            if (phases.Count == 0 || phases[^1] != plan.Phase)
                phases.Add(plan.Phase);
            if (plan.WindowIndex == 0)
                clipStart = LegacyDemoRig.Fingerprint(rig.Session, programMemory: false);
            rig.Frame(1.0 / Fps);
        }
        Assert.Equal(CapturePhase.Done, plan.Phase);
        Assert.NotNull(clipStart);
        return new Run(clipStart!, plan.Rehearsed, phases);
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
