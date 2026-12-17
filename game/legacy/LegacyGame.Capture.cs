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
//   * The seek always restarts the recording (LegacyCaptureTimeline.Seek): what the client program holds at the clip's
//     start is the recording's alone. The visual streams and Godot's global generator are seeded there too, from the
//     recording and the job.
//   * The camera is fixed for the whole capture after the seek: the pinned director overrides cl_camera_director,
//     input is cut off, and the playback commands that would move the playhead are refused (CapturePlayheadGuard).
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
        bool ready = _inGame && _presentation is { Loading: false } presentation && _session is { DemoPlaying: true };
        bool settled = _presentation is { SceneSettled: true };
        _capturePlan.Step(_captureTimeline!, ready, settled);
        if (_capturePlan.SeekedThisStep)
        {
            // The visual streams (the shared EffectSystem and particle backend draw from them) and Godot's generator,
            // after the seek's transient clear (OnDemoDiscontinuity): the native capture's order (NetGame.Capture.cs).
            ulong seed = CaptureSeed(timeline, job);
            VortexArena.Common.Presentation.VisualRandom.Current.Reseed(seed);
            GD.Seed(seed);
            if (_capturePlan.SeekLate)
                GD.PrintErr($"[capture] the level took longer than {CaptureDrivePlan.PinnedSeekSeconds}s to load and warm up; "
                            + $"seeked on frame {_capturePlan.SeekDriveFrame} instead of the pinned one");
            if (_capturePlan.AssetsUnsettledAtSeek)
                GD.PrintErr($"[capture] the scene was still loading after {CaptureDrivePlan.MaxAssetWaitSeconds}s of warm-up; seeking anyway");
        }
        // The camera is set once, on the recording as it is at the clip's start (its scoreboard names the players).
        if (_captureTimeline!.Engaged && !_captureViewApplied)
        {
            _captureViewApplied = true;
            if (!ApplyLegacyCaptureView(job.View, out string? error))
                _capturePlan.Fail(error ?? "the capture camera could not be set up");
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
        if (plan.FollowId != 0) camera.Core.FollowedId = plan.FollowId;
        if (plan.FreeFlyPose is { } pose) camera.PlaceFreeFly(pose);
        _captureDirectorPin = plan.Director;
        Log($"capture: camera {view} -> {(plan.Director.Length == 0 ? "the recording's own view" : $"director '{plan.Director}'")}"
            + (plan.FollowId != 0 ? $", following entity {plan.FollowId}" : ""));
        return true;
    }
}
