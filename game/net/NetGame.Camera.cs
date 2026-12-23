using System;
using Godot;
using VortexArena.Common.Gameplay;   // WarpzoneTrace
using VortexArena.Common.Services;
using VortexArena.Engine.Console;    // BindTable
using VortexArena.Game.Client;
using VortexArena.Game.Console;      // ConsoleState
using VortexArena.Net;
using VortexArena.Net.Camera;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Net;

// Camera core wiring (T77, planning/specs/demo-replay-and-spectator.md §8 "Camera core"): the NetGame side of the
// shared camera-director host — one CameraDirectorHost per session, fed from this client's interpolated entity
// table, collision world, PVS and warpzones, driving either the replay SpectatorCamera or (the live seam) the
// game's own camera while spectating. Kept in its own partial so NetGame.cs carries only two call sites.
public sealed partial class NetGame : Node3D
{
    private CameraDirectorHost? _cameraHost;
    private ActionCamDirector? _actionCam;
    private readonly ActionCamSettingsCache _actionCamSettings = new();
    private (string? Map, object? Pvs) _actionCamWorld;
    private NVec3 _cameraLiveLastAngles;
    private bool _cameraLiveAnglesSeeded;

    /// <summary>The camera-director host (null on a dedicated host, which draws nothing).</summary>
    internal CameraDirectorHost? CameraHost => _cameraHost;

    /// <summary>
    /// [T77] The live seam: true while a camera director (not FirstPersonView) is placing the game's own camera —
    /// <c>cl_camera_director</c> names a director and the local client is observing or following a player. The
    /// per-frame UpdateCamera call is skipped then (one frame of latency when the gate flips, because the host
    /// processes after NetGame). Never true in a replay, whose camera is the SpectatorCamera.
    /// </summary>
    private bool LiveDirectorDrivesCamera => _spectatorCam is null && _cameraHost is { DrivingCamera: true };

    /// <summary>
    /// [T77] True when the game camera is NOT at the viewed player's own eye: FirstPersonView's chase (death cam,
    /// event chase, chase_active) or a live camera director that is not first person. Everything that belongs to
    /// the first-person eye — the weapon viewmodel (a child of the camera), the porto preview, the zoom reticle,
    /// the hook rope's gun origin, shownames' chase handling — keys on this instead of FirstPersonView.ChaseActive,
    /// which a director-driven frame never updates (UpdateCamera is skipped), so following a player first-person
    /// and switching to a director would otherwise leave the spectatee's gun floating in front of a chase camera.
    /// While a director drives, ITS declaration decides (<see cref="ICameraDirector.IsFirstPerson"/>, via
    /// <see cref="CameraDirectorCore.DetachedFromEye"/>) — no director is assumed to be third person.
    /// </summary>
    private bool CameraDetachedFromEye => CameraDirectorCore.DetachedFromEye(
        LiveDirectorDrivesCamera || _spectatorCam is not null, _cameraHost?.PresentingFirstPerson == true, _view.ChaseActive);

    /// <summary>The player whose view we show: the server's spectatee live, the followed recorded player in a local
    /// replay (whose spectatee field says "observing", see <see cref="SyncReplayFollow"/>), or 0.</summary>
    private int ViewedPlayerId => _client is { SpectatingNetId: not 0 } c ? c.SpectatingNetId : LocalReplayHudFollowId;

    /// <summary>True while a replay shows a player's own view (first-person follow, or such a script shot).</summary>
    private bool ReplayAtPlayersEye => _spectatorCam is not null && _cameraHost is { PresentingFirstPerson: true };

    /// <summary>A capture's own choice of view (<c>--capture-view firstperson:</c>), which the viewer's saved
    /// <c>cl_camera_follow_firstperson</c> must not change.</summary>
    private bool _captureFirstPerson;

    /// <summary>
    /// In a replay the picture comes from the SpectatorCamera, while everything that asks where the view is (name tags,
    /// waypoints, damage numbers, warpzones, the gun that hangs off it) reads the game camera. Keep the game camera at
    /// the same pose, after the host has placed the view; it used to stay at the map's origin.
    /// </summary>
    private void MirrorReplayCamera(CameraDirectorHost host)
    {
        if (_spectatorCam is not { } cam || !IsInstanceValid(cam) || !IsInstanceValid(_camera) || !host.DrivingCamera)
            return;
        cam.Near = _camera.Near;
        cam.Far = _camera.Far;
        _camera.GlobalTransform = cam.GlobalTransform;
        _camera.Fov = cam.Fov;
        if (host.Core.Pose is { } pose)
            _view.SetRenderedView(pose.Origin, pose.Forward);
    }

    /// <summary>
    /// [T77] The body half of <see cref="CameraDetachedFromEye"/> for a director frame (UpdateCamera, which normally
    /// decides it, is skipped): a first-person director sits inside the followed player, so that body is hidden
    /// exactly like FirstPersonView's own first-person follow; any other director looks AT the spectatee and
    /// shows it. Called every frame the live director drives, so a switch between a first-person and a chase
    /// director while driving is picked up too (DrivingChanged only fires on the driving edge).
    /// </summary>
    private void SyncLiveDirectorViewedBody()
    {
        if (_cameraHost is not { } host)
            return;
        _render?.SetViewedFirstPerson(host.PresentingFirstPerson ? host.Core.FollowedId : 0);
    }

    /// <summary>
    /// [T77] Build the camera-director host and its directors. In a demo replay also build the SpectatorCamera
    /// (the free-roam view that replaces the first-person predicted eye — UpdateCamera is gated off while it
    /// exists) and point the host at it; otherwise point the host at the game camera for the live seam.
    /// </summary>
    private void SetupCameraDirector()
    {
        if (_dedicatedNoClient || _cameraHost is not null)
            return;

        RegisterCameraCvarsAndCommands();

        var sampler = new InterpolatedEntitySampler(new ClientNetEntitySource(() => _client)
            { RecordedViewAngles = TryGetReplayViewAngles }); // [T78] v3 demos: every recorded player's view
        var host = new CameraDirectorHost
        {
            Name = "CameraDirectorHost",
            Sampler = sampler,
            World = new TraceWorldQuery(
                () => Api.Services is null ? null : Api.Trace,
                () => _render?.Pvs,
                () => _view.MapWarpzones ?? WarpzoneTrace.AmbientManager),
            // The clock remote models are drawn at (ClientNet.RemoteRenderTime, read through the sampler's own
            // source so camera and renderer share one property), not _renderClock (a snapshot behind it).
            Clock = () => sampler.RenderTime,
            DesiredDirector = DesiredCameraDirector,
        };
        host.Core.Register(new FreeFlyDirector());
        host.Core.Register(new FollowDirector
        {
            ReacquireGrace = () => CvarOr(ClientViewCvars, "cl_camera_follow_grace",
                FollowDirector.DefaultReacquireGraceSeconds),
            // First person in a replay only: live, cl_camera_director follow is asked for as the chase camera (the
            // normal camera already is the spectatee's own view).
            FirstPerson = () => _spectatorCam is not null
                && (VideoCaptureHook.Active ? _captureFirstPerson : CvarOr(ClientViewCvars, "cl_camera_follow_firstperson", 1f) != 0f),
            IsDead = id => _client is { } c && c.TryGetViewedState(id, out NetEntityState s) && (s.Flags & NetEntityFlags.Dead) != 0,
            IsCrouched = id => _client is { } c && c.TryGetViewedState(id, out NetEntityState s) && (s.Flags & NetEntityFlags.Crouched) != 0,
            FirstPersonFov = ViewerFov,
        });
        // [T79] The action camera: replay, relay viewing and live spectating alike. In a replay (and a capture of
        // one) nobody followed means "the first player"; live, it means the observer's own view.
        _actionCam = new ActionCamDirector
        {
            Settings = () => _actionCamSettings.Get(ReadActionCamCvar),
            AutoSubject = _demoPlayback is not null,
        };
        host.Core.Register(_actionCam);

        if (_demoPlayback is not null)
        {
            // [T65] Replay: WASD + mouse look, click = follow a player, F = free flight. The host holds its last pose when a director
            // has nothing to say (there is no other camera to fall back to), and the camera keeps its own fov.
            _spectatorCam = new SpectatorCamera { Name = "SpectatorCamera", Host = host, ClicksSwitchPlayer = () => !CampathEditorOpen };
            AddChild(_spectatorCam);
            _spectatorCam.MakeCurrent();
            host.Target = _spectatorCam;
            host.InputSource = _spectatorCam.PollInput;
            float freeFov = ViewPose.HorizontalFov43(_spectatorCam.Fov);
            host.DefaultFov = () => freeFov; // back to it after a first-person view
            host.FallbackDirector = () => _spectatorCam?.DefaultDirector; // a stale cvar must not freeze the replay
        }
        else
        {
            // Live: the game camera, the server's spectatee as the follow target, the viewer's own fov, and the
            // view handed back to FirstPersonView whenever the director has nothing to show.
            host.Target = _camera;
            host.InputSource = LiveCameraInput;
            host.ExternalFollowId = () => _client?.SpectatingNetId ?? 0;
            host.DefaultFov = ViewerFov;
            host.ReleaseWhenIdle = true;
            host.DrivingChanged += driving =>
            {
                // A director may look AT the spectatee (chase, action cam): show the body FirstPersonView hid.
                if (driving)
                    _render?.SetViewedFirstPerson(0);
                _cameraLiveAnglesSeeded = false;
            };
        }

        RegisterModCameraDirector(host); // [T75] the host-owned "mod" director (NetGame.ModCamera.cs)
        _cameraHost = host;
        AddChild(host);
        SetupCampath(host); // [T75] the "campath" scripted director + its per-frame driver (NetGame.Campath.cs)
    }

    /// <summary>
    /// The director the host should run this frame. Replay: <c>cl_camera_director</c> if set, else the spectator's
    /// own FreeFly/Follow choice (also the host's fallback when the cvar names an unknown director). Live: <c>cl_camera_director</c>, but only while observing or following someone —
    /// a director never replaces a PLAYING client's own eye — and never over the <c>--observe</c> pin or the
    /// editor's ortho view, which own the camera outright.
    /// </summary>
    private string? DesiredCameraDirector()
    {
        TrackActionCamWorld();
        // [T75] A mod's request outranks the cvar while the mod gate is open (replay, relay, spectating); it is an
        // override, not a cvar write, so the player's own choice comes back when the mod lets go or stops.
        if (ModCameraOverride() is { } mod)
            return mod;
        string chosen = (ClientViewCvars.GetString("cl_camera_director") ?? "").Trim();
        if (_spectatorCam is not null)
            return chosen.Length > 0 ? chosen : _spectatorCam.DefaultDirector;
        if (chosen.Length == 0 || _client is null || !_cameraReady)
            return null;
        if (ObserverCamera.Active || _editorOrtho is { IsOpen: true })
            return null;
        if (!IsLocalObserving && _client.SpectatingNetId == 0)
            return null;
        return chosen;
    }

    /// <summary>The viewer's own <c>fov</c> setting.</summary>
    private float ViewerFov()
    {
        float fov = CvarOr(ClientViewCvars, "fov", _view.BaseFov);
        return fov >= 1f ? fov : _view.BaseFov;
    }

    // [T79] A spectate press camera_follow queued for the next input command (live; see TakeCameraFollowPulse).
    private VortexArena.Net.InputButtons _cameraFollowPulse;

    /// <summary>
    /// [T79] The button <c>camera_follow</c> queued, for exactly one input command (SampleInput ORs it in; the next
    /// command, without it, is the release the server's edge detector needs). Live, the SERVER decides who an
    /// observer follows (QC ObserverOrSpectatorThink: +attack = SpectateNext, +attack2 = free flight), so cycling the
    /// target is that press, not a client-side pick. Dropped unless the local client is observing or spectating:
    /// for a player in the match +attack is a shot.
    /// </summary>
    private VortexArena.Net.InputButtons TakeCameraFollowPulse()
    {
        VortexArena.Net.InputButtons pulse = _cameraFollowPulse;
        _cameraFollowPulse = VortexArena.Net.InputButtons.None;
        return _client is { SpectateeStatus: not 0 } ? pulse : VortexArena.Net.InputButtons.None;
    }

    /// <summary>[T79] <c>camera_follow</c> live (a server or a relay): the server's own spectate controls.</summary>
    private string LiveCameraFollow(string arg)
    {
        if (_client is not { SpectateeStatus: not 0 })
            return "camera_follow: you are playing — spectate first (the follow and action cameras watch the player you spectate)";
        if (arg.Length == 0 || arg.Equals("next", StringComparison.OrdinalIgnoreCase))
        {
            _cameraFollowPulse = VortexArena.Net.InputButtons.Attack;
            return "camera_follow: asked the server for the next player";
        }
        if (arg.Equals("none", StringComparison.OrdinalIgnoreCase) || arg.Equals("free", StringComparison.OrdinalIgnoreCase) || arg == "0")
        {
            _cameraFollowPulse = VortexArena.Net.InputButtons.Attack2;
            return "camera_follow: back to free flight";
        }
        // [T78 recorder gaps] A relay (or a remote replay host): the recorded players are ours to name, like a local
        // replay; the host echoes the choice back as our spectatee, with that player's recorded HUD.
        if (_client is { ServerAnnouncedReplay: true } replayClient && _cameraHost is { } host)
        {
            int current = replayClient.SpectatingNetId;
            int target = PickReplayFollow(host, arg, current, out string? error);
            if (error is not null)
                return error;
            if (target == 0)
                return "camera_follow: no recorded player in view to follow";
            replayClient.SendReplayFollow(target, owned: false);
            return $"camera_follow: asked the replay for player {target}";
        }
        return "camera_follow: live, the server cycles forward only — camera_follow next (or +attack), or none for "
               + "free flight; prev and a player number work in a replay";
    }

    /// <summary>The player to go back to when <c>camera_follow free</c> is run in free flight.</summary>
    private int _followBeforeFree;

    /// <summary><c>camera_follow free</c> (F in a replay): to free flight from wherever the camera is, and back to the
    /// last player from free flight. A director picked by name (the action camera) is let go too, or it would keep
    /// the view.</summary>
    private string ToggleFreeFlight(CameraDirectorHost host)
    {
        bool flying = host.Core.Active?.Name == FreeFlyDirector.DirectorName;
        if (!flying)
        {
            if (host.Core.FollowedId != 0)
                _followBeforeFree = host.Core.FollowedId;
            // From a player's own eye, start from behind them: flight would begin inside their head.
            if (host.PresentingFirstPerson && host.Core.Pose is { } eye && host.World is { } world
                && host.Core.TryGet(FollowDirector.DirectorName, out ICameraDirector d) && d is FollowDirector follow)
                host.Core.SeedPose(ChasePlacement.Place(world, eye.Origin,
                    eye.Origin - eye.Forward * follow.ChaseDistance + new NVec3(0f, 0f, follow.ChaseHeight), eye.Angles));
            if (!string.IsNullOrEmpty(ClientViewCvars.GetString("cl_camera_director")))
                ClientViewCvars.Set("cl_camera_director", "");
            host.SetFollowTarget(0);
            return "camera: free flight";
        }
        string back = _followBeforeFree != 0 ? _followBeforeFree.ToString(System.Globalization.CultureInfo.InvariantCulture) : "next";
        int target = PickReplayFollow(host, back, 0, out _);
        if (target == 0)
            target = PickReplayFollow(host, "next", 0, out _); // that player is gone at this time: anyone
        host.SetFollowTarget(target);
        return target == 0 ? "camera: free flight (no player to follow)" : $"camera_follow: player {target}";
    }

    /// <summary><c>camera_follow view</c> (1 in a replay): the followed player's own eyes, or the camera orbiting them.
    /// From free flight or the action camera it goes back to a player, in the view last used.</summary>
    private string ToggleFollowView(CameraDirectorHost host)
    {
        if (host.Core.FollowedId == 0)
            return ToggleFreeFlight(host);
        if (host.Core.Active?.Name == FollowDirector.DirectorName)
        {
            bool first = CvarOr(ClientViewCvars, "cl_camera_follow_firstperson", 1f) == 0f;
            ClientViewCvars.Set("cl_camera_follow_firstperson", first ? "1" : "0");
            return first ? "camera: first person" : "camera: orbit";
        }
        ClientViewCvars.Set("cl_camera_director", "");
        return $"camera_follow: player {host.Core.FollowedId}";
    }

    /// <summary>[T79] <c>camera_follow</c>: pick or cycle the replay's follow target; live, ask the server to cycle.</summary>
    private string CameraFollowCommand(CameraDirectorHost host, string arg)
    {
        if (_spectatorCam is null)
            return LiveCameraFollow(arg);
        if (arg.Equals("none", StringComparison.OrdinalIgnoreCase) || arg == "0")
        {
            host.SetFollowTarget(0);
            return "camera_follow: nobody";
        }
        if (arg.Equals("free", StringComparison.OrdinalIgnoreCase))
            return ToggleFreeFlight(host);
        if (arg.Equals("view", StringComparison.OrdinalIgnoreCase))
            return ToggleFollowView(host);
        int target = PickReplayFollow(host, arg, host.Core.FollowedId, out string? error);
        if (error is not null)
            return error;
        host.SetFollowTarget(target);
        return target == 0 ? "camera_follow: nobody" : $"camera_follow: player {target}";
    }

    /// <summary>[T79] The player <c>camera_follow next|prev|&lt;id&gt;</c> names among the players the camera can see, from
    /// <paramref name="current"/>. <paramref name="error"/> is the console reply when the id is not a player there.
    /// [T78 recorder gaps] Shared by the local replay and a relay viewer (who sends the pick to the host).</summary>
    private static int PickReplayFollow(CameraDirectorHost host, string arg, int current, out string? error)
    {
        error = null;
        var entities = new System.Collections.Generic.List<CameraEntity>();
        var ids = new System.Collections.Generic.List<int>();
        InterpolatedEntitySampler.CollectIds(host.Sampler ?? EmptyEntitySampler.Instance, CameraEntityKind.Player,
            entities, ids);
        if (int.TryParse(arg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture,
                out int id) && id > 0)
        {
            if (ids.Contains(id))
                return id;
            error = $"camera_follow: no player {id} (players: {string.Join(", ", ids)})";
            return 0;
        }
        if (arg.Equals("prev", StringComparison.OrdinalIgnoreCase))
            ids.Reverse(); // NextFollowId walks the list in order: reversed, it walks backward
        return CameraDirectorCore.NextFollowId(ids, current);
    }

    /// <summary>
    /// [T79] Register every <c>cl_actioncam_*</c> cvar in <paramref name="store"/> (saved, with its help text, so Tab
    /// completion and <c>search</c> know it) unless it is there already. Shared by the native session and the legacy
    /// .dem host (LegacyGame.Replay), which may run without a native session ever having registered them.
    /// </summary>
    internal static void RegisterActionCamCvars(VortexArena.Engine.Simulation.CvarService store)
    {
        foreach (ActionCamSettings.CvarInfo cvar in ActionCamSettings.Cvars)
            if (!store.Has(cvar.Name))
                store.Register(cvar.Name, cvar.DefaultValue, CvarFlags.Save, cvar.Help);
    }

    /// <summary>[T79] A cl_actioncam_* value, or null when unset (the default applies).</summary>
    private float? ReadActionCamCvar(string name)
    {
        string s = ClientViewCvars.GetString(name) ?? "";
        return s.Length == 0 ? null : ClientViewCvars.GetFloat(name);
    }

    /// <summary>
    /// [T79] The action camera memoizes rooms flooded from traces (maps without PVS) and, in its time-pure form,
    /// whole trajectories; both describe ONE level. The host's world query reads the current map through providers,
    /// so the director cannot see a map change itself: tell it here, once a frame, when the map name or the PVS
    /// object changed. Called from <see cref="DesiredCameraDirector"/>, which the host polls every frame.
    /// </summary>
    private void TrackActionCamWorld()
    {
        if (_actionCam is null)
            return;
        (string? Map, object? Pvs) now = (_client?.ServerMapName, _render?.Pvs);
        if (string.Equals(now.Map, _actionCamWorld.Map, StringComparison.Ordinal)
            && ReferenceEquals(now.Pvs, _actionCamWorld.Pvs))
            return;
        _actionCamWorld = now;
        _actionCam.InvalidateWorld();
    }

    /// <summary>
    /// Live camera input. Mouse look already lands in <see cref="_viewAngles"/> (and goes to the server as the
    /// observer's aim), so the director's look delta is that value's frame-to-frame change. While following, the
    /// server slaves those angles to the spectatee (QC SpectateCopy fixangle), so an orbiting director turns with
    /// the player being watched — acceptable for the seam; a director that wants its own look state can ignore it.
    /// Movement binds still also move the observer body server-side; a free-fly director over a live server is a
    /// diagnostic, not a shipped mode.
    /// </summary>
    private CameraInput LiveCameraInput()
    {
        NVec3 a = _viewAngles;
        float dPitch = 0f, dYaw = 0f;
        if (_cameraLiveAnglesSeeded)
        {
            dPitch = ViewPose.Wrap180(a.X - _cameraLiveLastAngles.X);
            dYaw = ViewPose.Wrap180(a.Y - _cameraLiveLastAngles.Y);
        }
        _cameraLiveLastAngles = a;
        _cameraLiveAnglesSeeded = true;

        bool active = Input.MouseMode == Input.MouseModeEnum.Captured && !ConsoleState.IsOpen && !GetTree().Paused;
        if (!active)
            return new CameraInput(dPitch, dYaw, 0f, 0f, 0f, false, false);
        bool fast = Input.IsPhysicalKeyPressed(Key.Shift);
        float up = BindTable.FlyUp(fast);
        return new CameraInput(dPitch, dYaw,
            Math.Clamp(BindTable.Forward, -1f, 1f), Math.Clamp(BindTable.Side, -1f, 1f), up,
            fast, true);
    }

    /// <summary>
    /// <c>cl_camera_director</c> (which director drives the view; empty = the default for the context) and the
    /// <c>camera_director</c> command. Client-side: lives in the client cvar store and the menu interpreter, so it
    /// works the same on a listen server, a pure client and a replay.
    /// </summary>
    private void RegisterCameraCvarsAndCommands()
    {
        const string help = "camera director driving the view: empty = default (replay: freefly/follow with F; "
                            + "live: the normal camera); see camera_director list. Live, only while spectating";
        const string graceHelp = "seconds a followed player may vanish (PVS edge, packet gap) and still be "
                                 + "re-attached with a glide instead of a camera cut; 0 = always cut";
        const string eyeHelp = "replay: follow a player through their own eyes (1) or with a camera orbiting them (0); the 1 key switches";
        string graceDefault = FollowDirector.DefaultReacquireGraceSeconds.ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        if (ClientViewCvars is VortexArena.Engine.Simulation.CvarService cs)
        {
            cs.Register("cl_camera_director", "", CvarFlags.None, help);
            cs.Register("cl_camera_follow_grace", graceDefault, CvarFlags.None, graceHelp);
            cs.Register("cl_camera_follow_firstperson", "1", CvarFlags.Save, eyeHelp);
            RegisterActionCamCvars(cs); // [T79]
        }
        else
        {
            ClientViewCvars.Register("cl_camera_director", "");
            ClientViewCvars.Register("cl_camera_follow_grace", graceDefault);
            ClientViewCvars.Register("cl_camera_follow_firstperson", "1", CvarFlags.Save);
            foreach (ActionCamSettings.CvarInfo cvar in ActionCamSettings.Cvars)
                if (!ClientViewCvars.Has(cvar.Name))
                    ClientViewCvars.Register(cvar.Name, cvar.DefaultValue, CvarFlags.Save);
        }

        if (Menu.MenuState.Interp is not { } interp)
            return;
        // Re-registered by every session (the handler closes over this NetGame); a torn-down session answers
        // politely instead of touching freed nodes.
        interp.RegisterCommand("camera_director", args =>
        {
            if (!IsInstanceValid(this) || !IsInsideTree() || _cameraHost is not { } host)
            {
                GD.Print("camera_director: no game session");
                return;
            }
            string arg = args.Count > 1 ? args[1].Trim() : "";
            if (arg.Length == 0)
            {
                string cvar = (ClientViewCvars.GetString("cl_camera_director") ?? "").Trim();
                GD.Print($"camera director: {(host.Core.Active?.Name ?? "none (normal camera)")}"
                         + $"{(host.DrivingCamera ? "" : " [not driving]")}; cl_camera_director \"{cvar}\"; "
                         + $"following {host.Core.FollowedId}");
                return;
            }
            if (arg.Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string name in host.Core.Names)
                {
                    bool pure = host.Core.TryGet(name, out ICameraDirector d) && d.IsTimePure;
                    GD.Print($"  {name}{(host.Core.Active?.Name == name ? "  (active)" : "")}"
                             + $"{(pure ? "  [time-pure]" : "")}");
                }
                return;
            }
            if (arg.Equals("none", StringComparison.OrdinalIgnoreCase) || arg == "\"\"")
            {
                ClientViewCvars.Set("cl_camera_director", "");
                GD.Print("camera director: default");
                return;
            }
            if (!host.Core.TryGet(arg, out _))
            {
                GD.Print($"camera_director: unknown director '{arg}' (camera_director list)");
                return;
            }
            ClientViewCvars.Set("cl_camera_director", arg.ToLowerInvariant());
            GD.Print($"camera director: {arg.ToLowerInvariant()}");
        }, "camera_director [name|list|none] — show, list or pick the camera director (sets cl_camera_director)");

        // [T79] Cycle the subject of the follow and action cameras from the console or a bind (a click does the same in
        // a replay, F is `free`). Live, the SERVER picks who an observer follows (QC SpectateNext on +attack): `next` sends that
        // press for one input command, `none` the +attack2 that drops to free flight.
        interp.RegisterCommand("camera_follow", args =>
        {
            if (!IsInstanceValid(this) || !IsInsideTree() || _cameraHost is not { } host)
            {
                GD.Print("camera_follow: no game session");
                return;
            }
            GD.Print(CameraFollowCommand(host, args.Count > 1 ? args[1].Trim() : "next"));
        }, "camera_follow [next|prev|<id>|none|free|view] — the player the follow and action cameras watch (free: to free flight and back; view: first person / orbit; live: next and none only)");
    }
}
