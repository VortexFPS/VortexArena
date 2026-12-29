// [T75] Camera paths over a legacy .dem playback: the same campath_* commands and the same "campath" scripted director
// as the native replay (VortexArena.Net.Cinematic), on the legacy camera override (owner decision 2026-12-16: camera
// paths override the client program's view at the renderer).
//
// Design notes:
//   * Clocks: the legacy override already evaluates directors at the timeline's demo time, so the director needs no
//     clock map, and entity ids are the recording's entity numbers (no remap). The legacy sampler holds one instant
//     (a DarkPlaces playback is not time-addressable), so chase smoothing and blends that look back see "now", and
//     "action" shots use the interactive action camera stepped at the playhead (LiveActionShots). A .dem capture
//     (LegacyGame.Capture.cs) drives the same director frame by frame from a seek, with the action cameras reset
//     there (LegacyCameraOverride.BeginCapture), so it repeats (CampathEditorUxTests.Live_Action_Shots_Repeat_*).
//   * The commands are queued like the other playback controls (QueueDemoControl) and are refused from the
//     recording's own text: a crafted .dem must not be able to stuff `campath_save` or `campath_play`.
//   * [T75 follow-up] campath_edit opens a compact panel (game/hud/CampathPickerPanel.cs): the player picker, the
//     look-at toggles and the Save As / Load dialogs of the native editor, minus what needs the native replay bar (the
//     keyframe strip, the editor key layer). Its buttons type campath lines into the session's console.
using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Legacy;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Replay;
using VortexArena.Net.Camera;
using VortexArena.Net.Cinematic;
using VortexArena.Net.Replay;

namespace VortexArena.Game.Legacy;

public sealed partial class LegacyGame
{
    private readonly CampathSession _campath = new();
    private LegacyCampathHost? _campathHost;
    private ViewPose? _campathLastView;
    private string? _campathRestoreDirector;

    /// <summary>[T75] Register the scripted director on the legacy camera override.</summary>
    private void SetupDemoCampath(LegacyCameraOverride camera)
    {
        var director = new ScriptedDirector(() => _campath.Script);
        director.UseDirectorsOf(camera.Core);
        // [T75] "action" shots: the interactive action camera stepped at the playhead (the legacy sampler answers only
        // "now", so the time-pure one has no opinion), with the same cl_actioncam_* tunables as camera_director action.
        director.Environment = director.Environment.WithLiveActions(camera.ScriptActions)
            .WithActionCamSettings(() => _actionCamSettings.Get(ReadActionCamCvar));
        camera.Core.Register(director);
        // [T75] The Demos menu's "Play with script" for a .dem: load and preview it at the end of the first frame (the
        // commands run where every playback control runs). Taking the request always clears it.
        if (ReplayScriptHandoff.Shared.Take(DemoPath ?? "") is { } script)
            _demoFrameEnd.Enqueue(() =>
            {
                Action<string> print = text => ConsolePrint?.Invoke(text);
                RunCampathControl(new[] { "campath_load", script }, print);
                if (_campath.Script is { Shots.Count: > 0 })
                    RunCampathControl(new[] { "campath_play" }, print);
            });
    }

    /// <summary>[T75] Demo teardown: autosave unsaved script edits, and if a preview left cl_camera_director on
    /// "campath" (meaningless outside a demo), put back what the preview displaced so the next session starts on the
    /// viewer's own choice.</summary>
    private void CampathDemoTeardown()
    {
        // The unsaved-changes guard, as the native replay has it: edits made over this .dem go to autosave/.
        string dir = System.IO.Path.Combine(OS.GetUserDataDir(), "demos", "scripts");
        if (_demoTimeline is not null && CampathCommands.AutosaveIfDirty(_campath, dir) is { } path)
            GD.Print($"campath: the script had unsaved changes; saved them to {path}");
        if (_demoTimeline is not null && _cvars is { } cvars
            && string.Equals(DesiredDirector(), ScriptedDirector.DirectorName, StringComparison.OrdinalIgnoreCase))
            cvars.Set(CameraDirectorCvar, _campathRestoreDirector ?? "");
        _campathRestoreDirector = null;
        // The panel belongs to the demo.
        if (_campathPanel is { } panel)
        {
            panel.QueueFree();
            _campathPanel = null;
        }
    }

    // =====================================================================================
    //  [T75 follow-up] The panel: player picker, look-at toggles, Save As / Load
    // =====================================================================================

    private VortexArena.Game.Hud.CampathPickerPanel? _campathPanel;
    private bool _campathPanelPointing = true;

    private const string CampathPanelHelp =
        "campath_edit [1|0|toggle|cursor] — open/close the camera-path panel over the demo: player picker, look-at, Save As / Load (cursor: swap between flying the camera and pointing at the panel)";

    /// <summary>[T75] The panel is open and has the cursor: the mouse is free for it, and moves no camera.</summary>
    private bool CampathPanelPointing => _campathPanel is { Visible: true } && _campathPanelPointing;

    /// <summary>[T75] campath_edit over a .dem: the compact panel (CampathPickerPanel), not the native editor (that one
    /// hangs off the native replay bar). Never in a capture render (CapturePlayheadGuard refuses it before this).</summary>
    private string CampathPanelCommand(string[] argv)
    {
        string arg = argv.Length > 1 ? argv[1].Trim().ToLowerInvariant() : "toggle";
        bool open = _campathPanel is { Visible: true };
        if (arg == "cursor")
        {
            if (!open) return "campath_edit: the panel is not open";
            _campathPanelPointing = !_campathPanelPointing;
            return _campathPanelPointing ? "campath: pointing at the panel" : "campath: flying the camera (campath_edit cursor to point again)";
        }
        bool want = arg switch { "1" or "on" => true, "0" or "off" => false, _ => !open };
        if (!want)
        {
            if (!open) return "campath: the panel is not open";
            _campathPanel!.CloseAll();
            return "campath: panel closed" + (_campath.Dirty ? " (the script has unsaved changes: campath_save)" : "");
        }
        if (_demoTimeline is null || _demoCamera is null)
            return "campath_edit: not playing a demo";
        if (_campathPanel is null)
        {
            if (GetNodeOrNull<CanvasLayer>("LegacyHud") is not { } hud)
                return "campath_edit: no HUD layer";
            _campathHost ??= new LegacyCampathHost(this);
            LegacyCampathHost host = _campathHost;
            _campathPanel = new VortexArena.Game.Hud.CampathPickerPanel
            {
                Name = "CampathPanel",
                Session = _campath,
                // Through the session's console, as a bind runs: it prints, and the recording cannot forge it.
                RunCommand = line => _session?.Console.AddText(line + "\n"),
                ScreenTime = () => host.ScreenTime,
                Players = host.ListPlayers,
                PlayingDemo = () => host.PlayingDemo,
                ScriptsDirectory = host.ScriptsDirectory,
                DescribeSubject = host.DescribeSubject,
            };
            hud.AddChild(_campathPanel);
        }
        _campathPanel.Visible = true;
        _campathPanel.Invalidate();
        _campathPanelPointing = true;
        return "campath: panel open — campath_edit cursor swaps pointing and flying; campath_edit 0 closes it";
    }

    /// <summary>[T75] Whether <paramref name="argv"/> is a campath command, run if so (end of the node's frame).</summary>
    private bool RunCampathControl(string[] argv, Action<string> print)
    {
        if (!CampathCommands.IsCampathCommand(argv[0]))
            return false;
        if (_demoTimeline is null || _demoCamera is null)
        {
            print("not playing a demo");
            return true;
        }
        _campathHost ??= new LegacyCampathHost(this);
        CampathCommands.Run(argv, _campathHost, _campath, print);
        return true;
    }

    /// <summary>[T75] After the camera override decided this frame's view: what is on screen, for the recorder and
    /// for keys added "now".</summary>
    private void CampathAfterFrame(ViewPose shown)
    {
        _campathLastView = shown;
        if (_campath.Recording && _demoTimeline is { } timeline)
            _campath.Tick(timeline.Time, shown);
    }

    private sealed class LegacyCampathHost : ICampathHost
    {
        private readonly LegacyGame _g;
        public LegacyCampathHost(LegacyGame game) => _g = game;

        public IReplayTimeline? Timeline => _g._demoTimeline;

        public double ScreenTime => _g._demoTimeline?.Time ?? 0;

        public ViewPose? CameraPose => _g._campathLastView;

        public bool PlaceCamera(ViewPose pose, out string? error)
        {
            error = null;
            if (_g._demoCamera is not { } camera || _g._cvars is not { } cvars)
            {
                error = "no camera";
                return false;
            }
            cvars.Set(CameraDirectorCvar, FreeFlyDirector.DirectorName);
            camera.PlaceFreeFly(pose);
            return true;
        }

        public CinematicDemoBinding PlayingDemo => new()
        {
            File = System.IO.Path.GetFileName(_g.DemoPath ?? ""),
            Kind = "dem",
            DurationSeconds = _g._demoTimeline?.Duration ?? 0,
        };

        private List<(int Id, string Name)> Players()
        {
            var list = new List<(int, string)>();
            if (_g._session is not { } s)
                return list;
            CsqcClientState st = s.State;
            int max = Math.Min(st.MaxClients, st.Scores.Length);
            for (int i = 0; i < max; i++)
                if (!string.IsNullOrEmpty(st.Scores[i].Name))
                    list.Add((i + 1, st.Scores[i].Name));
            return list;
        }

        public bool TryResolveSubject(string who, out int recordedId, out string? error)
            => CampathSubjects.TryResolve(who, Players(), out recordedId, out error);

        public string DescribeSubject(int recordedId) => CampathSubjects.Describe(recordedId, Players());

        public string ScriptsDirectory => System.IO.Path.Combine(OS.GetUserDataDir(), "demos", "scripts");

        public bool Previewing => string.Equals(_g.DesiredDirector(), ScriptedDirector.DirectorName, StringComparison.OrdinalIgnoreCase);

        public void SetPreview(bool on)
        {
            if (_g._cvars is not { } cvars)
                return;
            if (on)
            {
                if (!Previewing)
                    _g._campathRestoreDirector = _g.DesiredDirector();
                cvars.Set(CameraDirectorCvar, ScriptedDirector.DirectorName);
            }
            else if (Previewing)
            {
                cvars.Set(CameraDirectorCvar, _g._campathRestoreDirector ?? "");
                _g._campathRestoreDirector = null;
            }
        }

        public ShotSourceRegistry Sources => ShotSourceRegistry.Default;

        /// <summary>[T75] The scoreboard's players (entity numbers 1..maxclients, DarkPlaces colours), each marked
        /// present when the legacy sampler can place them now.</summary>
        public IReadOnlyList<CampathPlayer> ListPlayers()
        {
            if (_g._session is not { } s)
                return Array.Empty<CampathPlayer>();
            CsqcClientState st = s.State;
            var roster = new List<(int, string, int)>();
            int max = Math.Min(st.MaxClients, st.Scores.Length);
            for (int i = 0; i < max; i++)
                if (!string.IsNullOrEmpty(st.Scores[i].Name))
                    roster.Add((i + 1, st.Scores[i].Name, st.Scores[i].Colors));
            return CampathPicker.FromRoster(roster, _g._demoCamera?.Sampler, static id => id);
        }

        public int FollowedSubject => _g._demoCamera?.Core.FollowedId ?? 0;
    }
}
