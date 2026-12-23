// [T65 x T75] Video capture of a legacy .dem (planning/specs/video-capture.md §15): the render child's drive, when the
// capture runner launched this process with --legacy-demo, Movie Maker and a capture job (VideoCaptureHook.Active).
// Everything with a decision in it is Godot-free and tested: the plan (src/VortexArena.Net/Capture/CaptureDrivePlan.cs,
// shared with the native replay), the timeline adapter (src/VortexArena.Legacy/Replay/LegacyCaptureTimeline.cs) and
// the camera (src/VortexArena.Legacy/Replay/LegacyCaptureView.cs). This file wires them into the node's frame.
//
// Design notes:
//   * The frame clock is the movie's. LegacyGame.Now reads CaptureNow under capture: one movie frame (1/fps) per
//     process frame, from a fixed origin, so nothing the session or the program times depends on how fast this
//     machine renders.
//   * The plan steps BEFORE the session's frame draws (the image written for a process frame is the one its frame
//     drew), inside the session scope the time controls also run in.
//   * Once the first level is up the recording is positioned on the clip's level and held (LegacyCaptureTimeline
//     .Position), so the plan's warm-up and asset wait are spent on the level the clip shows, and the recording cannot
//     play on into another one. The seek's restart then reads the earlier levels through without loading them and
//     keeps the shown map (LegacyRestartWorldKeeper): nothing loads after the seek in a recording that changes level.
//   * The seek always restarts the recording (LegacyCaptureTimeline.Seek): what the client program holds at the clip's
//     start is the recording's alone. The visual streams and Godot's global generator are seeded there too, from the
//     recording and the job.
//   * The camera is fixed for the whole capture: the recording's own view until the first seek (the viewer's
//     cl_camera_director never runs), then the pinned director, taken over with a cut and with cold action cameras
//     (LegacyCameraOverride.BeginCapture). Every capture rehearses, so the first seek is the rehearsal's: the camera
//     is started cold again on the clip's own seek (LegacyCaptureDrive.CameraStep). Input is cut off, and the
//     playback commands that would move the playhead are refused (CapturePlayheadGuard).
//   * After the rehearsal the recording is positioned on the clip's start again (LegacyCaptureDrive.AfterStep): a
//     rehearsal that played on into the next level would otherwise leave that level shown at the seek, and the
//     seek's restart would build the clip's level on the clip's first frames.
using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Game.Client;
using VortexArena.Legacy;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Replay;
using VortexArena.Net.Capture;

namespace VortexArena.Game.Legacy;

public sealed partial class LegacyGame
{
    private static long s_captureFrames;
    private CaptureDrivePlan? _capturePlan;
    private LegacyCaptureTimeline? _captureTimeline;
    private string? _captureDirectorPin;
    private bool _captureViewApplied;
    private LegacyCaptureViewPlan? _captureViewPlan;

    /// <summary>[T75] The frame clock of a render child: one movie frame per process frame, from 1 s.</summary>
    private static double CaptureNow
        => 1.0 + s_captureFrames / (double)Math.Max(1, VideoCaptureHook.Job?.Fps ?? 60);

    /// <summary>[T75] Under capture, the recording's effects run with the capture's playing (the session underneath
    /// stays paused); otherwise with the session's own pause.</summary>
    private bool DemoEffectsFrozen(LegacyClientSession session)
        => _captureTimeline is { } capture ? capture.EffectsFrozen : session.DemoPaused || session.DemoAtEnd;

    /// <summary>
    /// [T75] One step of a .dem capture, before the session's frame: the movie clock moves one frame, then the plan
    /// moves the recording (hold, seek, or one exact frame forward). Does nothing outside a render child or before the
    /// recording's timeline exists.
    /// </summary>
    private void DriveLegacyCapture()
    {
        if (!VideoCaptureHook.Active || VideoCaptureHook.Job is not { } job) return;
        s_captureFrames++;
        if (_demoTimeline is not { } timeline) return;
        using var _scope = FrameProfiler.Scope("legacy.capture");
        if (_capturePlan is null)
        {
            // [T65] Until the capture's own camera is set at the seek, the recording's own view: the viewer's
            // cl_camera_director (an action camera flooding rooms, a free fly) does not run before the clip.
            _captureDirectorPin = "";
            _captureTimeline = new LegacyCaptureTimeline(timeline);
            double duration = timeline.Duration;
            var window = new CaptureTimeRange(Math.Min(job.Start, duration), Math.Min(job.End, duration));
            double tick = timeline.TickSeconds > 0 ? timeline.TickSeconds : 1.0 / 30;
            if (!(window.End > window.Start))
            {
                _capturePlan = new CaptureDrivePlan(new CaptureTimeRange(0, Math.Max(duration, 1.0 / job.Fps)), job.Fps, 0, 0, tick);
                _capturePlan.Fail($"the window {job.Start:0.###}-{job.End:0.###}s is outside the {duration:0.###}s demo");
                VideoCaptureHook.AfterStep(_capturePlan, GetTree());
                return;
            }
            long rehearsal = job.Rehearse ? CaptureDrivePlan.RehearsalFrames(window, job.Fps, job.PrerollSeconds) : 0;
            int pin = CaptureDrivePlan.PinnedSeekFrame(job.Fps, tick, rehearsal);
            _capturePlan = new CaptureDrivePlan(window, job.Fps, job.WarmupFrames, job.PrerollSeconds, tick, pin, job.Rehearse);
            Log($"capture: seek to {_capturePlan.SeekTarget:0.###} s after {job.WarmupFrames} warm-up frames (not before frame {pin}), "
                + $"clip {_capturePlan.WindowFrames} frames at {job.Fps} fps, camera {job.View}");
        }
        if (_capturePlan.Phase is CapturePhase.Done or CapturePhase.Failed) return;
        bool ready = _inGame && _presentation is { Loading: false } && _session is { DemoPlaying: true };
        // [T65] The first level is up: put the recording on the clip's level and hold it there, so the warm-up and the
        // asset wait below are spent on THAT level's models (a recording that changes level would otherwise reach it
        // only inside the seek). Not ready on this step: the level it lands in may be loading.
        bool wasPositioned = _captureTimeline!.Positioned;
        ready = LegacyCaptureDrive.BeforeStep(_capturePlan, _captureTimeline, ready);
        if (!wasPositioned && _captureTimeline.Positioned)
            Log($"capture: positioned on {_capturePlan.SeekTarget:0.###} s to load the clip's level before the seek");
        bool settled = _presentation is { SceneSettled: true };
        _capturePlan.Step(_captureTimeline!, ready, settled);
        if (_capturePlan.RehearsalStartedThisStep) // [T65 hardening] every capture rehearses, a .dem's too
            Log("capture: rehearsing the clip (uncaptured) so everything it loads is ready before its first frame");
        // [T65 x T75] The rehearsal played the clip through, into the next level if the clip crosses one: back on the
        // clip's start, so its level is the one loaded again and settled before the seek (the plan's warm-up waits for
        // SceneSettled), and the seek's restart keeps it instead of building it on the clip's first frames.
        if (LegacyCaptureDrive.AfterStep(_capturePlan, _captureTimeline))
            Log($"capture: rehearsed; positioned on {_capturePlan.SeekTarget:0.###} s again for the seek");
        if (_capturePlan.SeekedThisStep)
        {
            // The visual streams (the shared EffectSystem and particle backend draw from them) and Godot's generator,
            // after the seek's transient clear (OnDemoDiscontinuity): the native capture's order (NetGame.Capture.cs).
            ulong seed = CaptureSeed(timeline, job);
            VortexArena.Common.Presentation.VisualRandom.Current.Reseed(seed);
            GD.Seed(seed);
            // [T65 hardening x T75] As the native replay does at every discontinuity (NetGame.OnReplayDiscontinuity):
            // the scene particles restart with seeds from the stream just reseeded, and materials assigned during the
            // warm-up or the rehearsal move onto the capture clock before the clip's first frame.
            DeterministicParticles.ResetAtDiscontinuity();
            DeterministicShaders.SweepAtDiscontinuity(GetTree());
            if (_capturePlan.SeekLate)
                GD.PrintErr($"[capture] the level took longer than {CaptureDrivePlan.PinnedSeekSeconds}s to load and warm up; "
                            + $"seeked on frame {_capturePlan.SeekDriveFrame} instead of the pinned one");
            if (_capturePlan.AssetsUnsettledAtSeek)
                GD.PrintErr($"[capture] the scene was still loading after {CaptureDrivePlan.MaxAssetWaitSeconds}s of warm-up; seeking anyway");
        }
        // The camera is set up once, on the recording as it is at the first seek (its scoreboard names the players), so the
        // rehearsal looks through it; and started cold again on the clip's seek, so nothing the action cameras did in
        // the rehearsal or the machine-dependent warm-up after it reaches the clip.
        switch (LegacyCaptureDrive.CameraStep(_capturePlan, _captureTimeline, _captureViewApplied))
        {
            case LegacyCaptureCameraStep.Apply:
                _captureViewApplied = true;
                if (!ApplyLegacyCaptureView(job.View, out string? error))
                    _capturePlan.Fail(error ?? "the capture camera could not be set up");
                break;
            case LegacyCaptureCameraStep.ColdStart:
                StartLegacyCaptureCameraCold();
                break;
        }
        VideoCaptureHook.AfterStep(_capturePlan, GetTree());
    }

    // The recording's own seed (DpDemoIndex.Seed, what the client program's RNG starts from) and the job (window, fps,
    // pre-roll, view: VisualSeed.ForCapture, as a native capture): two renders of one job draw the same numbers.
    private static ulong CaptureSeed(LegacyDemoTimeline timeline, CaptureRenderJob job)
        => VisualSeed.ForCapture(unchecked((ulong)(uint)timeline.Index.Seed), job);

    /// <summary>[T75] Pin the capture's camera (<see cref="LegacyCaptureView"/>) and cut the viewer's input off.</summary>
    private bool ApplyLegacyCaptureView(CaptureView view, out string? error)
    {
        error = null;
        if (_demoCamera is not { } camera || _session is not { } session)
        {
            error = "no camera over this recording";
            return false;
        }
        var players = new List<(int Id, string Name)>();
        CsqcClientState st = session.State;
        for (int i = 0; i < Math.Min(st.MaxClients, st.Scores.Length); i++)
            if (!string.IsNullOrEmpty(st.Scores[i].Name))
                players.Add((i + 1, st.Scores[i].Name));
        if (!LegacyCaptureView.TryPlan(view, players, name => camera.Core.TryGet(name, out _), out LegacyCaptureViewPlan plan, out error))
            return false;
        if (plan.ScriptPath is { } script)
        {
            Action<string> print = line => Log("capture: " + line);
            RunCampathControl(new[] { "campath_load", script }, print);
            if (_campath.Script is not { Shots.Count: > 0 })
            {
                error = $"the camera-path script {script} could not be loaded or has no shots";
                return false;
            }
        }
        _captureDirectorPin = plan.Director;
        _captureViewPlan = plan;
        StartLegacyCaptureCameraCold();
        Log($"capture: camera {view} -> {(plan.Director.Length == 0 ? "the recording's own view" : $"director '{plan.Director}'")}"
            + (plan.FollowId != 0 ? $", following entity {plan.FollowId}" : ""));
        return true;
    }

    /// <summary>[T65] A cut to the pinned camera, from its start pose, with action cameras that start cold
    /// (LegacyCameraOverride.BeginCapture): on the step the view is set up, and again on the clip's seek.</summary>
    private void StartLegacyCaptureCameraCold()
    {
        if (_demoCamera is not { } camera || _captureViewPlan is not { } plan) return;
        if (plan.FollowId != 0) camera.Core.FollowedId = plan.FollowId;
        if (plan.FreeFlyPose is { } pose) camera.PlaceFreeFly(pose);
        camera.BeginCapture();
    }
}
