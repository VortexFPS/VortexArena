using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Services;
using VortexArena.Game.Client;
using VortexArena.Net.Camera;
using VortexArena.Net.Capture;
using VortexArena.Server;

namespace VortexArena.Game.Net;

// Video capture (T65, planning/specs/video-capture.md): the NetGame side. Two halves, both replay-only:
//   * In a RENDER CHILD (VideoCaptureHook.Active, launched by the capture runner with Movie Maker on) the capture
//     drive replaces the wall-clock playhead advance with CaptureDrivePlan's exact frame steps and fixes the camera.
//   * In an ordinary replay the console `capture` command set queues clips of the demo being watched and starts a
//     headless capture runner on them (Movie Maker cannot be switched on in this already-running process).
// Kept in its own partial so NetGame.cs and NetGame.Replay.cs carry only one-line call sites.
public sealed partial class NetGame : Node3D
{
    private CaptureDrivePlan? _capturePlan;
    private DemoCaptureTimeline? _captureTimeline;
    private bool _captureViewApplied;
    private ViewPose? _capturePendingPose;
    private string _captureDirector = "";
    private readonly CaptureQueue _captureQueue = new();
    private static System.Diagnostics.Process? s_captureRunnerProcess;
    private static string? s_captureRunnerLog;


    /// <summary>
    /// [T65] One frame of the capture drive, called from <see cref="DriveReplay"/> in place of the wall-clock
    /// advance. Returns false when this process is not capturing (the replay then drives as usual). The replay
    /// host is single-threaded (StartListenServer), so the plan, the playhead, the entity copy and the event drain
    /// all run on the main thread in that order, every frame.
    /// </summary>
    private bool DriveCapture()
    {
        if (!VideoCaptureHook.Active || VideoCaptureHook.Job is not { } job || _demoPlayback is null)
            return false;

        if (_capturePlan is null)
        {
            double duration = _demoPlayback.Duration;
            var window = new CaptureTimeRange(Math.Min(job.Start, duration), Math.Min(job.End, duration));
            _captureTimeline = new DemoCaptureTimeline(_demoPlayback);
            if (!(window.End > window.Start))
            {
                // The runner resolved the window against the same header; only a demo changed underneath gets here.
                _capturePlan = new CaptureDrivePlan(new CaptureTimeRange(0, Math.Max(duration, 1.0 / job.Fps)), job.Fps, 0, 0,
                    _demoPlayback.TickSeconds);
                _capturePlan.Fail($"the window {job.Start:0.###}-{job.End:0.###}s is outside the {duration:0.###}s demo");
                VideoCaptureHook.AfterStep(_capturePlan, GetTree());
                return true;
            }
            // [T65] Seek on a pinned absolute frame: the replay world's clock and tick phase are then the same at the
            // seek in every render (CaptureDrivePlan.PinnedSeekFrame). A rehearsal moves the pin by its own length.
            long rehearsal = job.Rehearse ? CaptureDrivePlan.RehearsalFrames(window, job.Fps, job.PrerollSeconds) : 0;
            int pin = CaptureDrivePlan.PinnedSeekFrame(job.Fps, _demoPlayback.TickSeconds, rehearsal);
            _capturePlan = new CaptureDrivePlan(window, job.Fps, job.WarmupFrames, job.PrerollSeconds, _demoPlayback.TickSeconds,
                pin, job.Rehearse);
            _visualSeeding.BeginCapture(job); // [T65] the visual streams' seed: this demo + this job (VisualSeed)
            GD.Print($"[capture] plan: seek to {_capturePlan.SeekTarget:0.###}s after {job.WarmupFrames} warm-up frames "
                     + (job.Rehearse ? $"and a {rehearsal}-frame rehearsal of the clip " : "")
                     + $"(not before drive frame {pin}), "
                     + $"settle {_capturePlan.SettleFrames}, pre-roll {_capturePlan.PrerollFrameCount}, clip "
                     + $"{_capturePlan.WindowFrames} frames (tick phase period {_capturePlan.PhasePeriod})");
        }
        if (_capturePlan.Phase is CapturePhase.Done or CapturePhase.Failed)
            return true;

        bool ready = CaptureReplayReady;
        if (ready && !_captureViewApplied)
        {
            _captureViewApplied = true;
            if (!ApplyCaptureView(job, out string? viewError))
            {
                _capturePlan.Fail(viewError ?? "the capture view could not be set up");
                VideoCaptureHook.AfterStep(_capturePlan, GetTree());
                return true;
            }
            PreloadCaptureAssets(job, _capturePlan.SeekTarget); // [T65] the clip's models and sounds, before the rehearsal
        }
        ApplyPendingCapturePose();

        _capturePlan.Step(_captureTimeline!, ready, CaptureAssetsSettled);
        if (_capturePlan.RehearsalStartedThisStep)
            GD.Print("[capture] rehearsing the clip (uncaptured) so everything it loads is ready before its first frame");
        if (_capturePlan.SeekedThisStep)
        {
            // [T65] Everything drawn from here on is a function of the demo and the job: the visual streams, and
            // Godot's global generator for anything that still draws from it (engine internals, legacy paths).
            _visualSeeding.CaptureSeeked();
            GD.Seed(_visualSeeding.CaptureSeed ?? 0UL);
            if (_capturePlan.SeekLate)
                GD.PrintErr($"[capture] the replay took longer than {CaptureDrivePlan.PinnedSeekSeconds}s to load and warm up; "
                            + $"seeked on frame {_capturePlan.SeekDriveFrame} instead of the pinned one (world-clock visuals such "
                            + "as item spin may differ from another render)");
            if (_capturePlan.AssetsUnsettledAtSeek)
                GD.PrintErr($"[capture] assets were still streaming after {CaptureDrivePlan.MaxAssetWaitSeconds}s of "
                            + "warm-up; seeking anyway (an asset may land on a different frame in another render)");
        }
        VideoCaptureHook.AfterStep(_capturePlan, GetTree());
        return true;
    }

    /// <summary>
    /// [T65 hardening] Load, and render offscreen for pipeline compilation, every model and sound the clip shows, read
    /// from the demo itself (<see cref="CaptureAssetScan"/>: a second playback of the file from the pre-roll start to
    /// the clip end). Runs once, when the replay is ready, so the work lands in the warm-up: the plan waits for the warm
    /// pass (<see cref="CaptureAssetsSettled"/> includes <c>GpuWarmPass.AnyRunning</c>) before the rehearsal and again
    /// before the seek. A player model goes through the skeletal loader, so the streamed player path finds its parse
    /// and textures cached. A failed scan only costs the head start; the rehearsal still loads what the clip draws.
    /// <para>Runs after the capture view is applied, and nothing it throws leaves it: it is a head start, so a model
    /// that fails to load, or a scan that trips on something unforeseen, is logged and the capture goes on. Were it to
    /// throw before the view was set up, the view-applied latch would already be set and the clip would render from
    /// the default camera without an error.</para>
    /// <para>Textures load with the model that uses them (its skins), and the effect and projectile material families
    /// are pipeline-warmed for the whole map at load (NetGame's <c>GpuWarmPass.Run</c>, which the plan's settle check
    /// waits for), so the clip's effect ids are only logged here.</para>
    /// </summary>
    private void PreloadCaptureAssets(CaptureRenderJob job, double fromSeconds)
    {
        try
        {
            PreloadCaptureAssetsCore(job, fromSeconds);
        }
        catch (Exception ex) // best effort by design (see above): a preload failure must never cost the capture its view
        {
            GD.PrintErr($"[capture] preloading the clip's assets failed ({ex.GetType().Name}: {ex.Message}); "
                        + "the rehearsal loads them instead");
        }
    }

    private void PreloadCaptureAssetsCore(CaptureRenderJob job, double fromSeconds)
    {
        if (_assets is not { } assets || string.IsNullOrEmpty(_replayDemoPath))
            return;
        CaptureAssetList list;
        try
        {
            using var scan = VortexArena.Net.Demo.DemoPlayback.OpenFile(_replayDemoPath);
            list = CaptureAssetScan.Scan(scan, fromSeconds, job.End);
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException
                                       or ArgumentException or System.IO.EndOfStreamException)
        {
            GD.PrintErr($"[capture] could not scan the clip's assets ({ex.Message}); the rehearsal loads them instead");
            return;
        }
        var warm = new List<Node3D>();
        foreach (CaptureModelUse use in list.Models)
        {
            Node3D? node = use.Player ? assets.LoadSkeletalModel(use.Model, use.Skin)?.Root : null;
            node ??= assets.LoadModel(use.Model, use.Skin);
            if (node is not null)
                warm.Add(node);
        }
        foreach (string sample in list.Sounds)
            assets.LoadSound(sample);
        if (warm.Count > 0)
            GpuWarmPass.WarmNodes(this, warm, () =>
            {
                foreach (Node3D n in warm)
                    if (IsInstanceValid(n))
                        n.QueueFree();
            });
        GD.Print($"[capture] preloaded the clip's assets: {list} ({warm.Count} model node(s) rendered for pipeline warm)");
    }

    /// <summary>[T65] Nothing is streaming, warming or compiling: no asset can land on a frame chosen by the disk or
    /// the CPU once the clip plays (the streamers and warmers also run without wall-clock budgets under capture,
    /// PresentationDeterminism).</summary>
    private static bool CaptureAssetsSettled
        => !VortexArena.Game.Client.BackgroundAssetStreamer.AnyPending
           && !VortexArena.Game.Client.IdleWarmer.AnyPending
           && !VortexArena.Game.Client.GpuWarmPass.AnyRunning;

    /// <summary>The replay is on screen: the demo is open, the viewer has its first snapshot, the loading curtain is
    /// gone and the camera host exists. Warm-up frames are counted from here.</summary>
    private bool CaptureReplayReady
        => _demoPlayback is not null && _cameraReady && _client is { Accepted: true } && LoadingScreen is null
           && _cameraHost is not null;

    /// <summary>
    /// [T65] Fix the camera for the whole capture (spec §3a: no mid-capture switching). The host's input is cut off
    /// (a capture has no live input, and a stray key must not move the camera), and its director choice is pinned.
    /// </summary>
    private bool ApplyCaptureView(CaptureRenderJob job, out string? error)
    {
        error = null;
        if (_cameraHost is not { } host || _demoPlayback is null)
        {
            error = "no camera host in this replay";
            return false;
        }
        host.InputSource = static () => CameraInput.None;
        if (_spectatorCam is { } spectator && IsInstanceValid(spectator))
        {
            spectator.SetProcessUnhandledInput(false);
            spectator.SetProcessInput(false);
        }

        IReadOnlyList<VortexArena.Net.Demo.DemoRosterEntry> roster = _demoPlayback.Header.Roster;
        CaptureView view = job.View;
        switch (view.Kind)
        {
            case CaptureViewKind.Auto:
            {
                int id = CaptureCameraSeam.AutoFollowId(roster);
                host.Core.FollowedId = id;
                _captureDirector = id != 0 ? FollowDirector.DirectorName : FreeFlyDirector.DirectorName;
                break;
            }
            case CaptureViewKind.Follow:
            case CaptureViewKind.FirstPerson:
                if (!CaptureCameraSeam.TryResolveFollow(view.Argument, roster, out int followId, out error))
                    return false;
                host.Core.FollowedId = followId;
                _captureFirstPerson = view.Kind == CaptureViewKind.FirstPerson;
                _captureDirector = FollowDirector.DirectorName;
                break;
            case CaptureViewKind.FreeFly:
                host.Core.FollowedId = 0;
                _captureDirector = FreeFlyDirector.DirectorName;
                _capturePendingPose = CaptureCameraSeam.FreeFlyPose(view);
                break;
            case CaptureViewKind.Director:
                if (!host.Core.TryGet(view.Argument, out _))
                {
                    error = $"unknown camera director '{view.Argument}' (registered: {string.Join(", ", host.Core.Names)})";
                    return false;
                }
                _captureDirector = view.Argument;
                break;
            case CaptureViewKind.Script:
            {
                var request = new CaptureScriptRequest(view.Argument, _demoPlayback,
                    host.Sampler ?? (IEntitySampler)EmptyEntitySampler.Instance, _replayDemoPath);
                if (!CaptureCameraSeam.TryBindScript(request, out CaptureScriptBinding binding, out error))
                    return false;
                // [T75] A script's Director shots hand their time to this host's time-pure directors.
                // [T79] Its "action" shots read the cl_actioncam_* tunables, as the preview in a replay does.
                if (binding.Director is VortexArena.Net.Cinematic.ScriptedDirector scripted)
                {
                    scripted.UseDirectorsOf(host.Core);
                    scripted.Environment = scripted.Environment.WithActionCamSettings(() => _actionCamSettings.Get(ReadActionCamCvar));
                }
                host.Core.Register(binding.Director);
                if (binding.Sampler is not null)
                    host.Sampler = binding.Sampler;
                _captureDirector = binding.Director.Name;
                break;
            }
        }
        string pinned = _captureDirector;
        host.DesiredDirector = () => pinned;
        host.FallbackDirector = () => pinned;
        GD.Print($"[capture] camera: {view} -> director '{pinned}'"
                 + (host.Core.FollowedId != 0 ? $", following {host.Core.FollowedId}" : ""));
        return true;
    }

    /// <summary>A <c>freefly:x y z pitch yaw</c> pose is placed once the free-fly director is the active one (setting
    /// the pose re-enters the ACTIVE director from it, so it has to wait for the host's switch).</summary>
    private void ApplyPendingCapturePose()
    {
        if (_capturePendingPose is not { } pose || _cameraHost is not { } host)
            return;
        if (host.Core.Active?.Name != FreeFlyDirector.DirectorName)
            return;
        host.PoseQuake = pose;
        _capturePendingPose = null;
    }

    // =====================================================================================
    //  [T65] Console clip dumps: `capture …` (an ordinary replay; renders through a headless runner)
    // =====================================================================================

    /// <summary>
    /// [T65] Register the <c>capturevideo_*</c> cvars and the <c>capture</c> command. The cvars live in the shared
    /// client store (saved), so a cfg can set them before any replay; the command answers only in a replay.
    /// </summary>
    private void RegisterCaptureCommands(Commands cmd)
    {
        if (Menu.MenuState.Cvars is VortexArena.Engine.Simulation.CvarService store)
            foreach (var (name, value, help) in CaptureCvars.All)
                if (!store.Has(name))
                    store.Register(name, value, CvarFlags.Save, help);

        cmd.Register("capture", "capture clip <out> <a>-<b> | here <out> [before] [after] | bookmark <out> <id> | demo <out> | list | clear | run — queue clips of this demo and render them to video", ctx =>
        {
            // A render child never queues or starts captures: `capture run` there would start a runner, which
            // would start another render child (another 2.5-4 GB game client), and so on.
            if (CaptureOwnsPlayhead(ctx, "capture"))
                return true;
            var args = new List<string>(ctx.ArgCount);
            for (int i = 0; i < ctx.ArgCount; i++)
                args.Add(ctx.Arg(i));
            if (args.Count > 1 && args[1].Equals("status", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Print(CaptureRunnerStatus());
                return true;
            }
            var context = new CaptureConsoleContext(
                _demoPlayback is null ? "" : _replayDemoPath,
                _demoPlayback?.Time ?? 0,
                _demoPlayback?.Duration ?? 0,
                CaptureCvars.FromLookup(name => Menu.MenuState.Cvars.Has(name) ? Menu.MenuState.Cvars.GetString(name) : null),
                CaptureOutputDir());
            string reply = _captureQueue.Execute(args, context, out bool run);
            ctx.Print(reply);
            if (run)
            {
                ctx.Print(StartCaptureRunner(_captureQueue.Jobs, CaptureCameraPins()));
                _captureQueue.Clear();
            }
            return true;
        });
    }

    /// <summary>
    /// [T65] True (with a console note) in a render child, where the capture drive owns the playhead and
    /// <paramref name="command"/> (the name the caller registered) is one the capture refuses: every replay time
    /// command except <c>demo_at</c>/<c>demo_at_clear</c>, the bookmark jumps, <c>playdemo</c> and <c>capture</c>
    /// (<see cref="CapturePlayheadGuard"/>, which holds the list and is what the tests run).
    /// </summary>
    private static bool CaptureOwnsPlayhead(CommandContext ctx, string command)
        => CapturePlayheadGuard.Refuse(VideoCaptureHook.Active, command, ctx.Print);

    /// <summary><c>capturevideo_dir</c>, under the user data folder unless absolute (default <c>videos</c>).</summary>
    private static string CaptureOutputDir()
    {
        string dir = Menu.MenuState.Cvars.Has(CaptureCvars.Dir) ? Menu.MenuState.Cvars.GetString(CaptureCvars.Dir) : "videos";
        if (string.IsNullOrWhiteSpace(dir))
            dir = "videos";
        if (dir.StartsWith("user://", StringComparison.Ordinal))
            return ProjectSettings.GlobalizePath(dir);
        return System.IO.Path.IsPathRooted(dir) ? dir : System.IO.Path.Combine(OS.GetUserDataDir(), dir);
    }

    /// <summary>[T65] The session's current camera tunables (cl_actioncam_*, the follow grace, fov, chase offsets) as
    /// pins for the capture runner, so a render child frames the clip as the preview here did, saved config or not
    /// (<see cref="CaptureLaunch.CameraTunablePins"/>). Read from the shared client store, which the Demos menu's
    /// export reaches without a session.</summary>
    private static List<(string Name, string Value)> CaptureCameraPins()
        => CaptureLaunch.CameraTunablePins(name => Menu.MenuState.Cvars is { } cv && cv.Has(name) ? cv.GetString(name) : null);

    /// <summary>
    /// Write the queue as a job file under <c>&lt;user&gt;/capture/</c> and start a HEADLESS capture runner on it. The
    /// runner then starts one windowed render child per clip. Note the memory: while it renders, that child is a
    /// second game client beside this one.
    /// <paramref name="cameraPins"/> (T65) go on the runner as --cvar pins and on to every render child.
    /// </summary>
    private static string StartCaptureRunner(IReadOnlyList<CaptureJob> jobs, IReadOnlyList<(string Name, string Value)> cameraPins)
    {
        if (s_captureRunnerProcess is { HasExited: false })
            return "a capture runner is already rendering (capture status); queue again when it is done";
        try
        {
            string dir = System.IO.Path.Combine(OS.GetUserDataDir(), "capture");
            System.IO.Directory.CreateDirectory(dir);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture); // capture-audit: output file-name stamp, never drawn
            string jobsPath = System.IO.Path.Combine(dir, $"jobs-{stamp}.json");
            System.IO.File.WriteAllText(jobsPath, CaptureJobFile.Write(jobs));
            var psi = new System.Diagnostics.ProcessStartInfo(OS.GetExecutablePath()) { UseShellExecute = false };
            foreach (string a in CaptureLaunch.RunnerArgs(OS.GetCmdlineArgs(), CaptureRunner.ProjectPathForChildren(), jobsPath, cameraPins))
                psi.ArgumentList.Add(a);
            s_captureRunnerProcess = System.Diagnostics.Process.Start(psi);
            s_captureRunnerLog = jobsPath + ".log";
            return s_captureRunnerProcess is null
                ? "could not start the capture runner"
                : $"capture runner started (pid {s_captureRunnerProcess.Id}); log: {s_captureRunnerLog}";
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"could not start the capture runner: {ex.Message}";
        }
    }

    private static string CaptureRunnerStatus()
    {
        if (s_captureRunnerProcess is null)
            return "no capture runner started in this session";
        string state = s_captureRunnerProcess.HasExited
            ? $"finished (exit {s_captureRunnerProcess.ExitCode})"
            : "rendering";
        string last = "";
        try
        {
            if (s_captureRunnerLog is not null && System.IO.File.Exists(s_captureRunnerLog))
            {
                string[] lines = System.IO.File.ReadAllLines(s_captureRunnerLog);
                if (lines.Length > 0)
                    last = "\n  " + lines[^1];
            }
        }
        catch (System.IO.IOException)
        {
            // The runner is writing it right now; the state line is enough.
        }
        return $"capture runner: {state}; log {s_captureRunnerLog}{last}";
    }
}
