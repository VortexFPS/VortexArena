// [T75] The game's side of the WASM mod camera and replay-control API (owner approval 2026-12-17, plan doc §0;
// planning/specs/demo-replay-and-spectator.md §8 "WASM mod camera API"). ModPresentationControl (Godot-free, in
// VortexArena.Modding) has already decided whether a request is allowed, inside its rate and sane; this partial only
// carries it out on this session's camera host and replay timeline, and says which context the viewer is in.
//
// Design notes:
//   * A requested director is an OVERRIDE ahead of cl_camera_director, never a cvar write: unloading the mod gives the
//     player back exactly the choice they had, and nothing the mod did is saved to their config.
//   * The time controls reach only _demoPlayback — the replay this process hosts. A relay viewer or a live client has
//     no local timeline, so those contexts refuse by construction as well as by the gate; a replay host with another
//     viewer connected is a shared timeline and refuses too.
//   * Mod triggers live in their own schedule (not the console's demo_at list): a mod can neither see nor clear the
//     player's triggers, and its tags are numbers delivered as events, never console commands.
using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Game.Client;
using VortexArena.Modding;
using VortexArena.Net.Camera;
using VortexArena.Net.Replay;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Net;

public sealed partial class NetGame : Node3D
{
    private ModPoseDirector? _modPoseDirector;
    private string? _modCameraDirector;
    private ModPresentationBackend? _modPresentationBackend;

    /// <summary>[T75] Register the host-owned "mod" director (one line in SetupCameraDirector).</summary>
    private void RegisterModCameraDirector(CameraDirectorHost host)
    {
        _modPoseDirector = new ModPoseDirector();
        host.Core.Register(_modPoseDirector);
    }

    /// <summary>[T75] The director a mod asked for, while the camera gate allows it (else null: the normal choice).</summary>
    private string? ModCameraOverride()
        => _modCameraDirector is { } name && ModPresentationControl.CameraAllowedIn(ModViewContextNow()) ? name : null;

    /// <summary>[T75] Hand the mod layer this session's backend (WireModState) / take it back (UnwireModState).</summary>
    private void WireModPresentation(VortexArena.Game.Modding.ModLayer mods)
        => mods.PresentationBackend = _modPresentationBackend ??= new ModPresentationBackend(this);

    private void UnwireModPresentation(VortexArena.Game.Modding.ModLayer mods)
    {
        if (_modPresentationBackend is not null && ReferenceEquals(mods.PresentationBackend, _modPresentationBackend))
            mods.PresentationBackend = null; // releases the camera and drops the mod's triggers first
        _modPresentationBackend?.DisposeTriggers();
    }

    /// <summary>
    /// [T75] Where the viewer is, for the mod gate. Mirrors <see cref="DesiredCameraDirector"/>'s live rule (observing or
    /// following, never over --observe or the editor) so a mod can never get a camera the player's own
    /// cl_camera_director could not. A relay viewer is classified from the relay's handshake flag (T80 F2,
    /// ClientNet.ServerAnnouncedReplay, through <see cref="ModViewContextRules.IsRelayViewer"/>): camera yes, time
    /// control no. The rule itself is
    /// <see cref="ModViewContextRules.Classify"/> (Godot-free, tested); this only gathers the facts.
    /// </summary>
    private ModViewContext ModViewContextNow() => ModViewContextRules.Classify(new ModViewFacts
    {
        CaptureActive = VideoCaptureHook.Active,
        HasCameraHost = _cameraHost is not null,
        HostsReplay = _demoPlayback is not null,
        ConnectedPeers = _server?.ConnectedPeerCount ?? 0,
        RelayViewer = ModViewContextRules.IsRelayViewer(_client?.ServerAnnouncedReplay ?? false, _demoPlayback is not null, // [T80 F2]
            IsLocalObserving || _client is { SpectatingNetId: not 0 }),
        ClientReady = _client is not null && _cameraReady,
        ToolCamera = ObserverCamera.Active || _editorOrtho is { IsOpen: true },
        Observing = IsLocalObserving || _client is { SpectatingNetId: not 0 },
    });

    /// <summary>[T75] <see cref="IModPresentationBackend"/> over this session's camera host and replay timeline.</summary>
    private sealed class ModPresentationBackend : IModPresentationBackend
    {
        private readonly NetGame _g;
        private ReplayTriggerSchedule? _schedule;
        private ReplayTriggerDriver? _driver;
        private IReplayTimeline? _driverTimeline;
        private readonly List<string> _fire = new();

        public ModPresentationBackend(NetGame game) => _g = game;

        private bool Alive => IsInstanceValid(_g) && _g.IsInsideTree();

        public ModViewContext Context => Alive ? _g.ModViewContextNow() : ModViewContext.None;

        // ---- camera ----

        public bool HasDirector(string name)
            => _g._cameraHost is { } host && host.Core.TryGet(name, out ICameraDirector d) && d is not ModPoseDirector;

        public void RequestDirector(string name)
        {
            _g._modPoseDirector?.Clear();
            _g._modCameraDirector = name;
        }

        public void SetPose(in ModCameraPose pose, float blendSeconds)
        {
            if (_g._modPoseDirector is not { } director || _g._cameraHost is not { } host)
                return;
            var view = new ViewPose(new NVec3(pose.OriginX, pose.OriginY, pose.OriginZ),
                new NVec3(pose.Pitch, pose.Yaw, pose.Roll), pose.Fov);
            bool cut = blendSeconds <= 0f;
            director.Present(view, cut);
            // Already presenting the mod's poses: glide from what is on screen. (Taking the view over from another
            // director uses the host's own switch transition, or a cut when the mod asked for one.)
            if (!cut && ReferenceEquals(host.Core.Active, director))
                host.Core.StartBlend(blendSeconds);
            _g._modCameraDirector = ModPoseDirector.DirectorName;
        }

        public void ReleaseCamera()
        {
            _g._modCameraDirector = null;
            _g._modPoseDirector?.Clear();
        }

        public bool TryReadCamera(out ModCameraState state)
        {
            state = default;
            if (!Alive || _g._cameraHost is not { } host)
                return false;
            ViewPose pose;
            float fov;
            if (host.DrivingCamera && host.Core.Pose is { } presented)
            {
                pose = presented;
                fov = presented.HasFov ? presented.Fov : CamFov();
            }
            else if (IsInstanceValid(_g._camera))
            {
                pose = CameraDirectorHost.ReadPose(_g._camera);
                fov = CamFov();
            }
            else
                return false;

            var flags = ModCameraFlags.None;
            if (host.DrivingCamera) flags |= ModCameraFlags.DirectorDriving;
            if (host.DrivingCamera && host.Core.CutThisFrame) flags |= ModCameraFlags.CutThisFrame;
            if (host.PresentingFirstPerson || !host.DrivingCamera && _g._spectatorCam is null) flags |= ModCameraFlags.FirstPerson;
            state = new ModCameraState
            {
                OriginX = pose.Origin.X, OriginY = pose.Origin.Y, OriginZ = pose.Origin.Z,
                Pitch = pose.Angles.X, Yaw = pose.Angles.Y, Roll = pose.Angles.Z,
                Fov = fov,
                Director = (int)DirectorId(host.DrivingCamera ? host.Core.Active?.Name : null),
                FollowedId = host.Core.FollowedId,
                Flags = (int)flags,
            };
            return true;

            float CamFov() => IsInstanceValid(_g._camera) ? ViewPose.HorizontalFov43(_g._camera.Fov) : 0f;
        }

        private static ModCameraDirectorId DirectorId(string? name) => name switch
        {
            null or "" => ModCameraDirectorId.None,
            FreeFlyDirector.DirectorName => ModCameraDirectorId.FreeFly,
            FollowDirector.DirectorName => ModCameraDirectorId.Follow,
            VortexArena.Net.Cinematic.ScriptedDirector.DirectorName => ModCameraDirectorId.Campath,
            "action" => ModCameraDirectorId.Action,
            ModPoseDirector.DirectorName => ModCameraDirectorId.Mod,
            _ => ModCameraDirectorId.Other,
        };

        public bool TryGetWorldBounds(out NVec3 mins, out NVec3 maxs)
        {
            mins = maxs = default;
            if (VortexArena.Common.Services.Api.Services?.Trace is not VortexArena.Engine.Collision.TraceService trace)
                return false;
            mins = trace.World.WorldMins;
            maxs = trace.World.WorldMaxs;
            return true; // ModPresentationControl ignores bounds that are not finite and ordered (an empty world)
        }

        // ---- replay ----

        private IReplayTimeline? Timeline => Alive ? _g._demoPlayback : null;

        public bool TryReadReplay(out ModReplayState state)
        {
            state = default;
            if (Timeline is not { } tl)
                return false;
            var flags = ModReplayFlags.None;
            if (tl.Paused) flags |= ModReplayFlags.Paused;
            if (tl.EndReached) flags |= ModReplayFlags.EndReached;
            state = new ModReplayState
            {
                Time = tl.Time, Duration = tl.Duration, Speed = tl.Speed, TickSeconds = (float)tl.TickSeconds,
                Flags = (int)flags, DiscontinuityGeneration = tl.DiscontinuityGeneration,
            };
            return true;
        }

        public bool Seek(double seconds) => Timeline is { } tl && tl.Seek(seconds);

        public void SetSpeed(float speed) => Timeline?.SetSpeed(speed);

        public void SetPaused(bool paused)
        {
            if (Timeline is not { } tl)
                return;
            if (paused)
                tl.Paused = true;
            else if (tl.Paused)
                tl.SetSpeed(Math.Abs(tl.Speed)); // resume FORWARD, as demo_pause does
        }

        public bool Step(int ticks) => Timeline is { } tl && tl.Step(ticks);

        public void AddTrigger(double seconds, int tag)
        {
            if (Timeline is not { } tl)
                return;
            if (!ReferenceEquals(tl, _driverTimeline))
            {
                DisposeTriggers();
                _schedule = new ReplayTriggerSchedule();
                _driver = new ReplayTriggerDriver(_schedule, tl);
                _driverTimeline = tl;
            }
            // The "command" is the tag and the instant, never run as a console line: PollTriggers parses it back.
            _schedule!.Add(seconds, string.Create(CultureInfo.InvariantCulture, $"{tag} {seconds:R}"));
        }

        public void ClearTriggers() => _schedule?.Clear();

        public int TriggerCount => _schedule is { } schedule && ReferenceEquals(Timeline, _driverTimeline) ? schedule.Count : 0;

        public void PollTriggers(List<(int Tag, double Seconds)> fired)
        {
            if (_driver is null || !ReferenceEquals(Timeline, _driverTimeline))
                return;
            _fire.Clear();
            _driver.Poll(_fire);
            foreach (string entry in _fire)
            {
                int space = entry.IndexOf(' ');
                if (space > 0
                    && int.TryParse(entry.AsSpan(0, space), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tag)
                    && double.TryParse(entry.AsSpan(space + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double t))
                    fired.Add((tag, t));
            }
        }

        public void DisposeTriggers()
        {
            _driver?.Dispose();
            _driver = null;
            _schedule = null;
            _driverTimeline = null;
        }
    }
}
