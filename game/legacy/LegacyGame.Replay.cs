// [T81] The time controls and the camera override of a legacy .dem playback (planning/specs/demo-replay-and-spectator.md
// §19). Everything with a decision in it is Godot-free: the timeline (src/VortexArena.Legacy/Replay/LegacyDemoTimeline.cs),
// the commands (src/VortexArena.Net/Replay/ReplayTimelineCommands.cs, shared with the native replay), the director host
// (src/VortexArena.Legacy/Replay/LegacyCamera.cs). This file only wires them into the node's frame.
//
// Design notes:
//   * A seek runs at the END of the node's frame, never inside a command: the commands are typed into (or bound on)
//     the session's own console, which runs during the session's frame, and a backward seek replaces that session.
//   * A backward seek starts the playback again with a new session. The node re-hooks what it hooks onto a session
//     (CreateSession) and the presentation begins the level again - the map is rebuilt (a keep-the-world path is a
//     follow-up; see the spec §19 "Cost").
//   * A recording's stuffed text may not run the time controls (LegacyClientSession.DemoRefusedCommands): a crafted
//     recording could otherwise seek itself back forever. DarkPlaces' own playdemo stays refused from server text.
using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Engine.Console;
using VortexArena.Game.Client;
using VortexArena.Game.Console;
using VortexArena.Legacy;
using VortexArena.Legacy.Csqc;
using VortexArena.Common.Config;
using VortexArena.Legacy.Replay;
using VortexArena.Net.Camera;
using VortexArena.Net.Cinematic;
using VortexArena.Net.Replay;

namespace VortexArena.Game.Legacy;

public sealed partial class LegacyGame
{
    /// <summary>The cvar that names the camera director (the native client's own, read here for a recording).</summary>
    private const string CameraDirectorCvar = "cl_camera_director";

    private LegacyDemoTimeline? _demoTimeline;
    private ReplayTriggerDriver? _demoTriggerDriver;
    private readonly ReplayTriggerSchedule _demoTriggers = new();
    private readonly List<string> _demoTriggerFire = new();
    private readonly Queue<Action> _demoControl = new();
    private LegacyCameraOverride? _demoCamera;
    private readonly ActionCamSettingsCache _actionCamSettings = new();
    private LegacyDemoCvarJournal? _demoCvarJournal;
    private double _demoFrameDelta;

    /// <summary>[T81] The time controls of the recording being played; null for a server, a local game or a timedemo.</summary>
    public IReplayTimeline? DemoTimeline => _demoTimeline;

    /// <summary>
    /// [T81] A recording played at its own pace: scan it once (its length, its levels, its seed), hand the session to a
    /// <see cref="LegacyDemoTimeline"/> and start it. False when the scan finds nothing to move along (the caller
    /// then plays it as before, without time controls).
    /// </summary>
    private bool StartDemoTimeline(LegacyQcHost services, Func<System.IO.Stream> openDemo)
    {
        DpDemoIndex index;
        long began = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            using System.IO.Stream scan = openDemo();
            index = DpDemoIndex.Scan(scan);
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            Log("the demo could not be scanned for its timeline: " + e.Message);
            return false;
        }
        if (index.Stamps.Count == 0)
        {
            Log("the demo has no timed messages: played without time controls" + (index.Error is { } error ? $" ({Printable(error, 200)})" : ""));
            return false;
        }
        Log(string.Create(CultureInfo.InvariantCulture,
            $"demo timeline: {index.Duration:0.0} s in {index.Messages} messages, {index.Segments.Count} level(s), scanned in {System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalSeconds:0.000} s"));

        bool first = true;
        // What the recording does to the cvar store is taken back by a backward seek (the store outlives sessions).
        _demoCvarJournal = _cvars is { } store ? new LegacyDemoCvarJournal(store) : null;
        _demoTimeline = new LegacyDemoTimeline(index, () =>
        {
            if (!first) return CreateSession(services);
            first = false;
            return _session!;
        }, openDemo, () => Now)
        {
            // A recording chosen in the menu holds on its last frame (it can be sought back from there); one named on
            // the command line ends the connection as before, which is what scripts and the headless smoke wait for.
            HoldAtEnd = DemoFiles is not null || VideoCaptureHook.Active,   // [T75] a capture holds for its tail frames
            CvarJournal = _demoCvarJournal,
        };
        _demoTimeline.SessionStarted += OnDemoSessionStarted;
        _demoTimeline.Discontinuity += OnDemoDiscontinuity;
        _demoTriggerDriver = new ReplayTriggerDriver(_demoTriggers, _demoTimeline);
        _demoCamera = new LegacyCameraOverride(() => _session,
            new LegacyWorldQuery(() => _session?.Presentation.World, () => (_session?.Presentation.World as BspLegacyWorld)?.Pvs));
        if (_cvars is { } cvars && !cvars.Has(CameraDirectorCvar))
            cvars.Register(CameraDirectorCvar, "", VortexArena.Common.Services.CvarFlags.None,
                "camera director that replaces the recording's view (empty: the recording's own; see camera_director list)");
        // [T79] The action camera reads the same cl_actioncam_* cvars as the native client. They are registered here
        // too: a run that goes straight to a legacy .dem never builds a native session, which is what registers them
        // otherwise. In the player's store (saved, as natively) and in this session's console, seeded with the
        // player's value, so `cl_actioncam_distance 400` typed in either is found and completes with Tab.
        if (PlayerCvars is { } player)
            VortexArena.Game.Net.NetGame.RegisterActionCamCvars(player);
        if (_cvars is { } session)
            foreach (ActionCamSettings.CvarInfo cvar in ActionCamSettings.Cvars)
                if (!session.Has(cvar.Name))
                    session.Register(cvar.Name, PlayerCvars is { } p && p.Has(cvar.Name) ? p.GetString(cvar.Name) ?? cvar.DefaultValue : cvar.DefaultValue,
                        VortexArena.Common.Services.CvarFlags.None, cvar.Help);
        _demoCamera.ActionCam.Settings = () => _actionCamSettings.Get(ReadActionCamCvar);
        SetupDemoCampath(_demoCamera); // [T75] the "campath" scripted director (LegacyGame.Campath.cs)
        _presentation!.CameraOverride = EvaluateDemoCamera;
        _demoTimeline.Start();
        return true;
    }

    // A session the timeline started: the first, or the one a backward seek made in place of the last.
    private void OnDemoSessionStarted(LegacyClientSession session)
    {
        foreach ((string name, _) in ReplayTimelineCommands.All) session.DemoRefusedCommands.Add(name);
        foreach (string name in DemoOnlyCommands) session.DemoRefusedCommands.Add(name);
        foreach ((string name, _) in CampathCommands.All) session.DemoRefusedCommands.Add(name); // [T75]
        if (ReferenceEquals(session, _session)) return;
        // A backward seek: the recording begins the level it is already showing again. The presentation keeps the
        // map, the models it has built and the parsed model data instead of rebuilding them (seconds of a frozen
        // frame); only what belonged to the old program's entities goes.
        // [T65] A recording that changes level reads its earlier levels through on the way (LegacyRestartWorldKeeper).
        _presentation?.KeepLoadedWorldForNextLevel(_demoTimeline?.RestartTargetSegment ?? 0);
        _session = session;
        // What this node tracks of a session starts over with it; the level itself is still the one being shown.
        _lastState = VortexArena.Legacy.Protocol.DpClientState.Connecting;
        _lastStage = -1;
        _traceInstalled = false;
    }

    // A seek or a backward step moved the playback: what belongs to the instant left behind goes, and the camera
    // director cuts instead of gliding across the jump.
    private void OnDemoDiscontinuity(ReplayDiscontinuity jump)
    {
        // [T65] A restart that stopped in a level it only read through loads that level now.
        if (_presentation?.EndRestart() == true)
            Log("demo: the seek ended in a level the restart read through; loading it now");
        _presentation?.ClearTransients();
        // A restarted playback began its level again; the scene is already up, and the loading screen is not.
        if (_presentation is { } presentation) presentation.Loading = false;
        _demoCamera?.TimelineDiscontinuity();
        if (_demoTimeline is { LastSeek: var seek })
            Log(string.Create(CultureInfo.InvariantCulture,
                $"demo {jump.Kind}: {jump.FromSeconds:0.00} s -> {jump.ToSeconds:0.00} s ({(seek.Restarted ? "restarted, " : "")}{seek.MessagesRead} messages read in {seek.Seconds:0.000} s)"));
    }

    private static readonly string[] DemoOnlyCommands = { "demo_restart", "camera_director", "camera_follow", "campath_edit" };

    /// <summary>[T81] The time controls on the session's console, for a recording only (a server's session keeps
    /// forwarding these words as DarkPlaces would).</summary>
    private void RegisterDemoTimeCommands(ConfigInterpreter interpreter)
    {
        if (string.IsNullOrEmpty(DemoPath) || Timedemo) return;
        foreach ((string name, string help) in ReplayTimelineCommands.All)
            _commands.Register(interpreter, name, argv => QueueDemoControl(argv), help);
        _commands.Register(interpreter, "demo_restart", argv => QueueDemoControl(argv),
            "demo_restart — play the recording again from its start (the player's own; a recording's text cannot run it)");
        _commands.Register(interpreter, "camera_director", argv => QueueDemoControl(argv),
            "camera_director [name|list|none] — show, list or pick the camera director over the recording (sets cl_camera_director)");
        _commands.Register(interpreter, "camera_follow", argv => QueueDemoControl(argv),
            "camera_follow [next|prev|<entity>] — the player the follow and action cameras watch");
        // [T75] Camera-path scripting, the same commands as the native replay (LegacyGame.Campath.cs).
        foreach ((string name, string help) in CampathCommands.All)
            _commands.Register(interpreter, name, argv => QueueDemoControl(argv), help);
        _commands.Register(interpreter, "campath_edit", argv => QueueDemoControl(argv), CampathPanelHelp);
    }

    // The command ran inside the session's frame: what it does happens at the end of that frame.
    private void QueueDemoControl(IReadOnlyList<string> argv)
    {
        // The recording's own text or program may not drive its playback, however it spells the command (a quoted
        // name, a $cvar, an alias): the session knows where the running command came from.
        if (argv.Count == 0 || _session?.RefusesPlaybackCommand(argv[0]) == true) return;
        string[] copy = new string[argv.Count];
        for (int i = 0; i < copy.Length; i++) copy[i] = argv[i];
        if (_demoControl.Count < 64) _demoControl.Enqueue(() => RunDemoControl(copy));
    }

    private void RunDemoControl(string[] argv)
    {
        if (argv.Length == 0) return;
        Action<string> print = text => ConsolePrint?.Invoke(text);
        // [T75] A render child's capture owns the playhead and the camera.
        if (VortexArena.Net.Capture.CapturePlayheadGuard.Refuse(VideoCaptureHook.Active, argv[0].ToLowerInvariant(), print)) return;
        switch (argv[0].ToLowerInvariant())
        {
            case "demo_restart":
                if (_demoTimeline is { } timeline) timeline.Seek(0);
                else print("not playing a demo");
                return;
            case "camera_director":
                CameraDirectorCommand(argv, print);
                return;
            case "camera_follow":
                CameraFollowCommand(argv, print);
                return;
            case "campath_edit":
                print(CampathPanelCommand(argv)); // [T75] the picker / Save As / Load panel (LegacyGame.Campath.cs)
                return;
        }
        if (RunCampathControl(argv, print)) return; // [T75]
        ReplayTimelineCommands.Run(argv, first => ReplayTimelineCommands.JoinTail(argv, first), _demoTimeline, _demoTriggers, print);
    }

    private void CameraDirectorCommand(string[] argv, Action<string> print)
    {
        if (_demoCamera is not { } camera || _cvars is not { } cvars)
        {
            print("camera_director: not playing a demo");
            return;
        }
        string arg = argv.Length > 1 ? argv[1].Trim() : "";
        if (arg.Length == 0)
        {
            print($"camera_director: {(camera.Driving ? camera.Core.Active?.Name : "the recording's own view")}; {CameraDirectorCvar} \"{DesiredDirector()}\"; following {camera.Core.FollowedId}");
            return;
        }
        if (arg.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            print("camera directors: " + string.Join(", ", camera.Core.Names) + " (none: the recording's own view)");
            return;
        }
        if (arg.Equals("none", StringComparison.OrdinalIgnoreCase) || arg == "\"\"")
        {
            cvars.Set(CameraDirectorCvar, "");
            return;
        }
        if (camera.Core.ResolveDirector(arg, null, out _) is not { } registered)
        {
            print($"camera_director: unknown director '{arg}' (camera_director list)");
            return;
        }
        cvars.Set(CameraDirectorCvar, registered);
    }

    private void CameraFollowCommand(string[] argv, Action<string> print)
    {
        if (_demoCamera is not { } camera)
        {
            print("camera_follow: not playing a demo");
            return;
        }
        string arg = argv.Length > 1 ? argv[1] : "next";
        if (int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) && id > 0)
            camera.Core.FollowedId = id;
        else
            camera.CycleFollow(arg.Equals("prev", StringComparison.OrdinalIgnoreCase) ? -1 : 1);
        print($"camera_follow: entity {camera.Core.FollowedId}");
    }

    // [T79] A cl_actioncam_* value as cl_camera_director is read: this session's store first (typed into the
    // session's console), then the player's own; null (the default) when neither has one.
    private float? ReadActionCamCvar(string name)
    {
        if (_cvars is { } cvars && cvars.Has(name) && (cvars.GetString(name) ?? "").Length > 0)
            return cvars.GetFloat(name);
        if (PlayerCvars is { } player && player.Has(name) && (player.GetString(name) ?? "").Length > 0)
            return player.GetFloat(name);
        return null;
    }

    // cl_camera_director: this session's store first (typed into the session's console), then the player's own.
    private string DesiredDirector()
    {
        if (_captureDirectorPin is { } pinned) return pinned;   // [T75] a capture's camera (LegacyGame.Capture.cs)
        string chosen = _cvars is { } cvars && cvars.Has(CameraDirectorCvar) ? (cvars.GetString(CameraDirectorCvar) ?? "").Trim() : "";
        if (chosen.Length == 0 && PlayerCvars is { } player && player.Has(CameraDirectorCvar))
            chosen = (player.GetString(CameraDirectorCvar) ?? "").Trim();
        return chosen;
    }

    /// <summary>[T81] Before the program draws: whether a director drives this frame (see
    /// <see cref="GodotLegacyPresentation.CameraDriven"/>).</summary>
    private void BeginDemoCameraFrame(GodotLegacyPresentation presentation, double delta)
    {
        _demoFrameDelta = delta;
        // Only a director that will actually drive: an unknown name (a director only the native client has, a typo)
        // or one with no pose (follow with nobody to follow) leaves the program's first-person view with its own
        // settings - viewmodel shown, own body hidden, PVS culling on.
        presentation.CameraDriven = _demoCamera is { } camera && _inGame && camera.ExpectsToDrive(DesiredDirector());
        // The mouse moves nothing while the recording's own view is shown: what it did then does not jolt a director
        // that takes over later.
        if (!presentation.CameraDriven) _mouseDelta = Vector2.Zero;
    }

    // The presentation's CameraOverride: called once a frame from RenderScene with the program's view.
    private ViewPose? EvaluateDemoCamera(ViewPose programView)
    {
        if (_demoCamera is not { } camera || _demoTimeline is not { } timeline || !_inGame) return null;
        // [T81] A director may trace the world every frame: its own line in the profiler (nested in "legacy").
        using var _scope = FrameProfiler.Scope("legacy.camera");
        string desired = DesiredDirector();
        if (desired.Length == 0 && !camera.Driving)
        {
            CampathAfterFrame(programView); // [T75] the recorder and "key the camera now" see the recording's own view
            return null;
        }
        ViewPose? pose = camera.Frame(desired, programView, timeline.Time, (float)Math.Clamp(_demoFrameDelta, 0, 0.25), DemoCameraInput());
        CampathAfterFrame(pose ?? programView);
        return pose;
    }

    // Free fly over a recording: the mouse turns it (sensitivity and m_yaw/m_pitch as for play) and the player's own
    // movement binds move it, while the game has the keys.
    private CameraInput DemoCameraInput()
    {
        Vector2 delta = _mouseDelta;
        _mouseDelta = Vector2.Zero;
        if (!GameHasKeyFocus || _cvars is not { } cvars || _captureDirectorPin is not null || CampathPanelPointing) return CameraInput.None;
        float sensitivity = cvars.Has("sensitivity") && cvars.GetFloat("sensitivity") > 0 ? cvars.GetFloat("sensitivity") : 3f;
        float yawScale = cvars.Has("m_yaw") ? cvars.GetFloat("m_yaw") : 0.022f;
        float pitchScale = cvars.Has("m_pitch") ? cvars.GetFloat("m_pitch") : 0.022f;
        float forward, side, up;
        bool fast;
        if (_shared is not null)
        {
            // Started from Xonotic's own menu: the keys go through Xonotic's bindings, and every held movement
            // button arrived as a "+command" on the console (_scriptHeld), as for play.
            (forward, side, up) = LegacyCameraView.MoveAxes(_scriptHeld);
            fast = _scriptHeld.Speed;
        }
        else
        {
            forward = Math.Clamp(BindTable.Forward, -1f, 1f);
            side = Math.Clamp(BindTable.Side, -1f, 1f);
            up = BindTable.JumpHeld ? 1f : Math.Clamp(BindTable.Up, -1f, 1f);
            fast = Input.IsPhysicalKeyPressed(Key.Shift);
        }
        return new CameraInput(delta.Y * sensitivity * pitchScale, -delta.X * sensitivity * yawScale, forward, side, up, fast, true);
    }

    /// <summary>[T81] The end of the node's frame: the time-control commands of this frame, then the demo_at triggers
    /// the playhead crossed (their commands go into the console and so run - and seek - next frame).</summary>
    private void EndDemoTimelineFrame()
    {
        if (_demoTimeline is null) return;
        using var _scope = FrameProfiler.Scope("legacy.timeline");
        int budget = _demoControl.Count;
        while (budget-- > 0 && _demoControl.Count > 0 && !_shutDown && !_failed)
            _demoControl.Dequeue()();
        if (_demoTriggerDriver is not { } driver || _session is not { } session) return;
        _demoTriggerFire.Clear();
        driver.Poll(_demoTriggerFire);
        foreach (string command in _demoTriggerFire)
            if (command.Length is > 0 and <= 1024) session.Console.AddText(command + "\n");
    }

    private void DisposeDemoTimeline()
    {
        _demoControl.Clear();
        CampathDemoTeardown(); // [T75] autosave unsaved edits; a campath preview must not outlive its demo; the panel goes
        _demoTriggerDriver?.Dispose();
        _demoTriggerDriver = null;
        if (_presentation is { } presentation)
        {
            presentation.CameraOverride = null;
            presentation.CameraDriven = false;
        }
        _demoCamera = null;
        _demoCvarJournal?.Dispose();
        _demoCvarJournal = null;
        if (_demoTimeline is { } timeline)
        {
            timeline.SessionStarted -= OnDemoSessionStarted;
            timeline.Discontinuity -= OnDemoDiscontinuity;
        }
        // The timeline does not dispose the session it is playing: the node's Shutdown does, as for any session.
        _demoTimeline = null;
    }
}
