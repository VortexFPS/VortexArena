using System;
using Godot;
using VortexArena.Common.Gameplay;   // WarpzoneTrace
using VortexArena.Common.Services;
using VortexArena.Engine.Console;    // BindTable
using VortexArena.Game.Client;
using VortexArena.Game.Console;      // ConsoleState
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
    /// [T77] Build the camera-director host and its directors. In a demo replay also build the SpectatorCamera
    /// (the free-roam view that replaces the first-person predicted eye — UpdateCamera is gated off while it
    /// exists) and point the host at it; otherwise point the host at the game camera for the live seam.
    /// </summary>
    private void SetupCameraDirector()
    {
        if (_dedicatedNoClient || _cameraHost is not null)
            return;

        RegisterCameraCvarsAndCommands();

        var host = new CameraDirectorHost
        {
            Name = "CameraDirectorHost",
            Sampler = new InterpolatedEntitySampler(new ClientNetEntitySource(() => _client)),
            World = new TraceWorldQuery(
                () => Api.Services is null ? null : Api.Trace,
                () => _render?.Pvs,
                () => _view.MapWarpzones ?? WarpzoneTrace.AmbientManager),
            Clock = () => _renderClock,
            DesiredDirector = DesiredCameraDirector,
        };
        host.Core.Register(new FreeFlyDirector());
        host.Core.Register(new FollowDirector());

        if (_demoPlayback is not null)
        {
            // [T65] Replay: WASD + mouse look, F = follow a player. The host holds its last pose when a director
            // has nothing to say (there is no other camera to fall back to), and the camera keeps its own fov.
            _spectatorCam = new SpectatorCamera { Name = "SpectatorCamera", Host = host };
            AddChild(_spectatorCam);
            _spectatorCam.MakeCurrent();
            host.Target = _spectatorCam;
            host.InputSource = _spectatorCam.PollInput;
        }
        else
        {
            // Live: the game camera, the server's spectatee as the follow target, the viewer's own fov, and the
            // view handed back to FirstPersonView whenever the director has nothing to show.
            host.Target = _camera;
            host.InputSource = LiveCameraInput;
            host.ExternalFollowId = () => _client?.SpectatingNetId ?? 0;
            host.DefaultFov = () =>
            {
                float fov = CvarOr(ClientViewCvars, "fov", _view.BaseFov);
                return fov >= 1f ? fov : _view.BaseFov;
            };
            host.ReleaseWhenIdle = true;
            host.DrivingChanged += driving =>
            {
                // A director may look AT the spectatee (chase, action cam): show the body FirstPersonView hid.
                if (driving)
                    _render?.SetViewedFirstPerson(0);
                _cameraLiveAnglesSeeded = false;
            };
        }

        _cameraHost = host;
        AddChild(host);
    }

    /// <summary>
    /// The director the host should run this frame. Replay: <c>cl_camera_director</c> if set, else the spectator's
    /// own FreeFly/Follow choice. Live: <c>cl_camera_director</c>, but only while observing or following someone —
    /// a director never replaces a PLAYING client's own eye — and never over the <c>--observe</c> pin or the
    /// editor's ortho view, which own the camera outright.
    /// </summary>
    private string? DesiredCameraDirector()
    {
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
        float up = Math.Clamp(BindTable.Up, -1f, 1f);
        if (BindTable.JumpHeld)
            up = 1f;
        return new CameraInput(dPitch, dYaw,
            Math.Clamp(BindTable.Forward, -1f, 1f), Math.Clamp(BindTable.Side, -1f, 1f), up,
            Input.IsPhysicalKeyPressed(Key.Shift), true);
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
        if (ClientViewCvars is VortexArena.Engine.Simulation.CvarService cs)
            cs.Register("cl_camera_director", "", CvarFlags.None, help);
        else
            ClientViewCvars.Register("cl_camera_director", "");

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
    }
}
