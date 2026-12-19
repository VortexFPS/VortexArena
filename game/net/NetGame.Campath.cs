using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Game.Client;
using VortexArena.Net.Camera;
using VortexArena.Net.Cinematic;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using VortexArena.Server;

namespace VortexArena.Game.Net;

// Camera paths (T75, planning/specs/cinematic-playback-scripts.md): the native replay's side of the scripting API.
// One CampathSession per replay; the campath_* commands (VortexArena.Net.Cinematic.CampathCommands) edit it through
// NativeCampathHost below; the "campath" ScriptedDirector, registered on the replay's camera host, plays it. The
// director evaluates the script at the demo time of the snapshot being DRAWN (DemoPlayback.DemoSecondsAtReplayTime of
// the host clock) over a private, time-addressable view of the demo file (DemoTimeEntitySampler, opened on first
// use), so a preview shows exactly what a `--capture-script` render of the same script will. Kept in its own partial
// so NetGame.cs and the other partials carry only one-line call sites.
public sealed partial class NetGame : Node3D
{
    private readonly CampathSession _campath = new();
    private ScriptedDirector? _campathDirector;
    private Lazy<DemoTimeEntitySampler>? _campathSampler;
    private NativeCampathHost? _campathHost;
    private CampathDriver? _campathDriver;
    private int _campathHiddenBody;
    private string? _campathRestoreDirector;

    /// <summary>
    /// [T75] Register the scripted director on the replay camera host and add the per-frame driver after the host.
    /// Replay only (a live match has no demo time).
    /// </summary>
    private void SetupCampath(CameraDirectorHost host)
    {
        if (_demoPlayback is not { } playback || _campathDirector is not null)
            return;
        string demoPath = _replayDemoPath;
        _campathSampler = new Lazy<DemoTimeEntitySampler>(() => DemoTimeEntitySampler.Open(demoPath));
        var director = new ScriptedDirector(() => _campath.Script)
        {
            DemoTimeOf = t => playback.DemoSecondsAtReplayTime((float)t),
            DemoSampler = new LazySampler(_campathSampler),
            // [T79] "action" shots read the same cl_actioncam_* tunables as the interactive action camera.
            Environment = new CinematicEnvironment
            {
                MapId = DemoPlayback.RemapId, TickSeconds = playback.TickSeconds,
                ActionCamSettings = () => _actionCamSettings.Get(ReadActionCamCvar),
            },
        };
        director.UseDirectorsOf(host.Core);
        host.Core.Register(director);
        _campathDirector = director;
        _campathDriver = new CampathDriver { Name = "CampathDriver", Tick = CampathFrame };
        AddChild(_campathDriver); // after the host: it reads the pose the host presented this frame
        ConsumePendingReplayScript(); // [T75 part 2] the Demos menu's "Play with script" (NetGame.CampathMenu.cs)
    }

    /// <summary>[T75] The campath_* console commands (they answer "not playing a demo" outside a replay).</summary>
    private void RegisterCampathCommands(Commands cmd)
    {
        foreach ((string name, string help) in CampathCommands.All)
            cmd.Register(name, help, ctx =>
            {
                // A capture render child pins its camera and owns the playhead: nothing here may change either.
                if (CaptureOwnsPlayhead(ctx, name))
                    return true;
                if (_demoPlayback is null || _cameraHost is null)
                {
                    ctx.Print("not playing a demo");
                    return true;
                }
                _campathHost ??= new NativeCampathHost(this);
                CampathCommands.Run(ctx.Argv, _campathHost, _campath, ctx.Print);
                return true;
            });
        RegisterCampathEditorCommands(cmd); // [T75 part 2] campath_edit / campath_bind (NetGame.CampathEditor.cs)
    }

    /// <summary>[T75] The demo time of what is on screen: the instant the drawn snapshot was sampled at.</summary>
    private double CampathScreenTime()
    {
        if (_demoPlayback is not { } pb)
            return 0;
        double clock = _cameraHost?.Clock?.Invoke() ?? double.NaN;
        return double.IsFinite(clock) ? pb.DemoSecondsAtReplayTime((float)clock) : pb.Time;
    }

    /// <summary>[T75] One frame, after the camera host: sample the flight recorder; hide the body a first-person
    /// script shot sits inside (UpdateCamera, which normally decides that, does not run in a replay).</summary>
    private void CampathFrame()
    {
        if (_cameraHost is not { } host || _demoPlayback is null)
            return;
        if (_campath.Recording)
            _campath.Tick(CampathScreenTime(), host.DrivingCamera ? host.Core.Pose : null);
        MirrorReplayCamera(host);
        int body = host.DrivingCamera && host.Core.Active is ScriptedDirector sd ? sd.FirstPersonSubject
            : host.PresentingFirstPerson ? host.Core.FollowedId : 0;
        if (body != _campathHiddenBody)
        {
            _campathHiddenBody = body;
            _render?.SetViewedFirstPerson(body);
        }
    }

    /// <summary>[T75] Release the private demo reader (replay teardown).</summary>
    private void DisposeCampath()
    {
        AutosaveCampath(); // [T75 part 2] the unsaved-changes guard at replay end
        // A preview is a write to cl_camera_director, and that store outlives this replay (ClientViewCvars can be the
        // shared store). "campath" means nothing outside a replay, so leaving it would silently replace the viewer's
        // own choice live and start the next replay on a script-less director. Put back what preview displaced.
        if (_campathDirector is not null)
        {
            string current = (ClientViewCvars.GetString("cl_camera_director") ?? "").Trim();
            if (current.Equals(ScriptedDirector.DirectorName, StringComparison.OrdinalIgnoreCase))
                ClientViewCvars.Set("cl_camera_director", _campathRestoreDirector ?? "");
            _campathRestoreDirector = null;
        }
        if (_campathSampler is { IsValueCreated: true } lazy)
            lazy.Value.Dispose();
        _campathSampler = null;
    }

    /// <summary>[T75] A time-addressable sampler opened on first use (most replays never play a script).</summary>
    private sealed class LazySampler : IEntitySampler
    {
        private readonly Lazy<DemoTimeEntitySampler> _inner;
        public LazySampler(Lazy<DemoTimeEntitySampler> inner) => _inner = inner;
        public bool IsTimeAddressable => true;
        public void GetEntities(List<CameraEntity> into) => _inner.Value.GetEntities(into);
        public bool TrySample(int id, double time, out EntityPose pose) => _inner.Value.TrySample(id, time, out pose);
    }

    /// <summary>[T75] <see cref="ICampathHost"/> over the native replay.</summary>
    private sealed class NativeCampathHost : ICampathHost
    {
        private readonly NetGame _g;
        public NativeCampathHost(NetGame game) => _g = game;

        public IReplayTimeline? Timeline => _g._demoPlayback;

        public double ScreenTime => _g.CampathScreenTime();

        public ViewPose? CameraPose => _g._cameraHost?.Core.Pose;

        public bool PlaceCamera(ViewPose pose, out string? error)
        {
            error = null;
            if (_g._cameraHost is not { } host)
            {
                error = "no camera";
                return false;
            }
            // Free fly from the key: drop the follow target (the replay's default director is then free fly) and
            // put the camera there; a host still on another director picks the pose up when it switches next frame.
            host.Core.FollowedId = 0;
            host.PoseQuake = pose;
            string chosen = (_g.ClientViewCvars.GetString("cl_camera_director") ?? "").Trim();
            if (chosen.Length > 0 && !chosen.Equals(FreeFlyDirector.DirectorName, StringComparison.OrdinalIgnoreCase))
                error = $"cl_camera_director is '{chosen}', which may not stay at the key (camera_director none)";
            return error is null;
        }

        public CinematicDemoBinding PlayingDemo => _g._demoPlayback is { } pb
            ? CinematicCapture.BindingFor(_g._replayDemoPath, pb.Header, pb.Duration)
            : new CinematicDemoBinding();

        private List<(int Id, string Name)> Players()
        {
            var list = new List<(int, string)>();
            if (_g._demoPlayback is { } pb)
                foreach (DemoRosterEntry e in pb.Header.Roster)
                    list.Add((e.NetId, e.Name));
            return list;
        }

        public bool TryResolveSubject(string who, out int recordedId, out string? error)
            => CampathSubjects.TryResolve(who, Players(), out recordedId, out error);

        public string DescribeSubject(int recordedId) => CampathSubjects.Describe(recordedId, Players());

        public string ScriptsDirectory => System.IO.Path.Combine(OS.GetUserDataDir(), "demos", "scripts");

        public bool Previewing => string.Equals((_g.ClientViewCvars.GetString("cl_camera_director") ?? "").Trim(),
            ScriptedDirector.DirectorName, StringComparison.OrdinalIgnoreCase);

        public void SetPreview(bool on)
        {
            string current = (_g.ClientViewCvars.GetString("cl_camera_director") ?? "").Trim();
            if (on)
            {
                if (!current.Equals(ScriptedDirector.DirectorName, StringComparison.OrdinalIgnoreCase))
                    _g._campathRestoreDirector = current;
                _g.ClientViewCvars.Set("cl_camera_director", ScriptedDirector.DirectorName);
            }
            else if (Previewing)
            {
                _g.ClientViewCvars.Set("cl_camera_director", _g._campathRestoreDirector ?? "");
                _g._campathRestoreDirector = null;
            }
        }

        public ShotSourceRegistry Sources => ShotSourceRegistry.Default;

        /// <summary>[T75] The roster, each marked present when the replay's sampler has them now.</summary>
        public IReadOnlyList<CampathPlayer> ListPlayers()
        {
            if (_g._demoPlayback is not { } pb)
                return Array.Empty<CampathPlayer>();
            var roster = new List<(int, string, int)>();
            foreach (DemoRosterEntry e in pb.Header.Roster)
                roster.Add((e.NetId, e.Name, e.Colormap));
            return CampathPicker.FromRoster(roster, _g._cameraHost?.Sampler, DemoPlayback.RemapId);
        }

        public int FollowedSubject => _g._cameraHost is { } host ? DemoPlayback.RecordedPlayerId(host.Core.FollowedId) : 0;
    }
}
