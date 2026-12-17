using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Game.Hud;
using VortexArena.Net.Cinematic;
using VortexArena.Net.Replay;
using VortexArena.Server;

namespace VortexArena.Game.Net;

// Camera paths (T75 part 2, planning/specs/cinematic-playback-scripts.md §7a): the in-replay editor. campath_edit opens
// the panel (game/hud/CinematicEditor.cs) over the replay bar and the path gizmo in the world; the editor's own key
// layer (campath_bind) is consulted by the replay bar before the replay layer while the panel is open. The panel runs
// campath_* lines through the console, so everything here is wiring. Created on first open: most replays never edit.
public sealed partial class NetGame : Node3D
{
    private readonly ReplayKeyLayer _campathKeys =
        new(name => VortexArena.Game.Console.BindInput.TranslateEngineKey(name), ReplayKeyLayer.EditorDefaults);
    private CinematicEditor? _campathEditor;
    private CinematicPathGizmo? _campathGizmo;

    /// <summary>[T75] The editor is open and has the cursor (UiOwnsCursor: the mouse is free for the panel).</summary>
    private bool CampathEditorPointing => _campathEditor is { Visible: true, Pointing: true };

    private bool CampathEditorOpen => _campathEditor is { Visible: true };

    /// <summary>[T75] campath_edit, campath_bind, campath_unbind.</summary>
    private void RegisterCampathEditorCommands(Commands cmd)
    {
        cmd.Register("campath_edit", "campath_edit [1|0|toggle|cursor] — open/close the camera-path editor in a replay (cursor: swap between flying the camera and pointing at the panel)", ctx =>
        {
            if (CaptureOwnsPlayhead(ctx, "campath_edit"))
                return true;
            string arg = ctx.ArgCount > 1 ? ctx.Arg(1).Trim().ToLowerInvariant() : "toggle";
            if (arg == "cursor")
            {
                if (_campathEditor is { Visible: true } open)
                    open.Pointing = !open.Pointing;
                else
                    ctx.Print("campath_edit: the editor is not open");
                return true;
            }
            bool want = arg switch
            {
                "1" or "on" => true,
                "0" or "off" => false,
                _ => !CampathEditorOpen,
            };
            ctx.Print(SetCampathEditor(want));
            return true;
        });

        cmd.Register("campath_bind", "campath_bind <key> <command…> — bind a key in the camera-path editor's layer (active only while campath_edit is open; alone: list it)", ctx =>
        {
            if (ctx.ArgCount == 1)
            {
                foreach (KeyValuePair<string, string> kv in _campathKeys.List())
                    ctx.Print($"  {kv.Key,-12} {kv.Value}");
                return true;
            }
            if (ctx.ArgCount < 3)
            {
                string? existing = _campathKeys.Lookup(VortexArena.Game.Console.BindInput.TranslateEngineKey(ctx.Arg(1)) ?? ctx.Arg(1), ctx.Arg(1));
                ctx.Print(existing is null ? $"\"{ctx.Arg(1)}\" is not bound in the editor layer" : $"\"{ctx.Arg(1)}\" = \"{existing}\"");
                return true;
            }
            _campathKeys.Bind(ctx.Arg(1), ctx.ArgTail(2));
            _campathEditor?.Invalidate();
            return true;
        });

        cmd.Register("campath_unbind", "campath_unbind <key>|all|defaults — remove an editor-layer key (defaults: restore the shipped layer)", ctx =>
        {
            string key = ctx.Arg(1);
            if (string.Equals(key, "all", StringComparison.OrdinalIgnoreCase))
                _campathKeys.UnbindAll();
            else if (string.Equals(key, "defaults", StringComparison.OrdinalIgnoreCase))
                _campathKeys.ResetToDefaults();
            else if (!_campathKeys.Unbind(key))
                ctx.Print($"\"{key}\" is not bound in the editor layer");
            _campathEditor?.Invalidate();
            return true;
        });
    }

    /// <summary>[T75] Open or close the editor. Native replay only, never in a capture render.</summary>
    private string SetCampathEditor(bool open)
    {
        if (!open)
        {
            if (_campathEditor is null || !_campathEditor.Visible)
                return "campath: the editor is not open";
            _campathEditor.Visible = false;
            if (_campathGizmo is not null)
                _campathGizmo.Visible = false;
            return "campath: editor closed" + (_campath.Dirty ? " (the script has unsaved changes: campath_save)" : "");
        }
        if (_demoPlayback is null || _cameraHost is null || _replayBar is null)
            return "campath_edit: not playing a demo";
        if (VideoCaptureHook.Active)
            return "campath_edit: not in a capture render";
        if (_campathEditor is null)
        {
            _campathHost ??= new NativeCampathHost(this);
            NativeCampathHost host = _campathHost;
            _campathGizmo = new CinematicPathGizmo { Name = "CampathGizmo" };
            AddChild(_campathGizmo);
            _campathEditor = new CinematicEditor
            {
                Name = "CinematicEditor",
                Session = _campath,
                Bar = _replayBar,
                RunCommand = line => RunCommand?.Invoke(line),
                ScreenTime = CampathScreenTime,
                DescribeSubject = host.DescribeSubject,
                Previewing = () => host.Previewing,
                Keys = _campathKeys,
                Gizmo = _campathGizmo,
                Players = host.ListPlayers,                    // [T75] the picker
                PlayingDemo = () => host.PlayingDemo,          // [T75] Save As / Load
                ScriptsDirectory = host.ScriptsDirectory,
            };
            _replayBar.GetParent().AddChild(_campathEditor);
            _replayBar.EditorKeys = _campathKeys;
            _replayBar.EditorOpen = () => CampathEditorOpen;
        }
        _campathEditor.Visible = true;
        _campathEditor.Pointing = true;
        _campathEditor.Invalidate();
        _campathGizmo!.Visible = true;
        return "campath: editor open — C swaps flying and pointing, K adds a key (campath_bind lists the editor's keys)";
    }

    /// <summary>[T75] Replay teardown: unsaved edits go to demos/scripts/autosave/ rather than being lost.</summary>
    private void AutosaveCampath()
    {
        string dir = System.IO.Path.Combine(OS.GetUserDataDir(), "demos", "scripts");
        if (CampathCommands.AutosaveIfDirty(_campath, dir) is { } path)
            GD.Print($"campath: the script had unsaved changes; saved them to {path}");
    }
}
