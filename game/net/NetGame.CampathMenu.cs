using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Net.Capture;
using VortexArena.Net.Cinematic;

namespace VortexArena.Game.Net;

// Camera paths (T75 part 2, planning/specs/cinematic-playback-scripts.md §7b): what the Demos menu does with a script.
// "Play with script" hands the script to the next replay through ReplayScriptHandoff (the replay is a new NetGame, as
// for PendingReplayDemo; the request names its demo and is cleared by whichever replay starts next); "Export" queues a capture job the same way `capture demo <out> script=<file>` does in a
// replay and starts the capture runner. Kept in its own partial so NetGame.cs carries no menu code.
public sealed partial class NetGame : Node3D
{
    /// <summary>[T75] The script this replay loads and previews once its camera is up: taken from
    /// <see cref="ReplayScriptHandoff.Shared"/> as the replay starts (see <see cref="TakeMenuReplayScript"/>).</summary>
    private string? _menuReplayScript;

    /// <summary>
    /// [T75] As a replay boots (before anything that can refuse it): take the Demos menu's "Play with script" request
    /// if it names this demo. Taking it always clears it, so a replay that never reaches camera setup cannot leave it
    /// for a later, unrelated replay.
    /// </summary>
    private void TakeMenuReplayScript()
    {
        if (IsReplay)
            _menuReplayScript = ReplayScriptHandoff.Shared.Take(_replayDemoPath);
    }

    /// <summary>[T75] After the campath director is registered: load and preview the script the menu chose.</summary>
    private void ConsumePendingReplayScript()
    {
        string? script = _menuReplayScript;
        _menuReplayScript = null;
        if (script is null || _demoPlayback is null)
            return;
        _campathHost ??= new NativeCampathHost(this);
        Action<string> print = line => GD.Print(line);
        CampathCommands.Run(new[] { "campath_load", script }, _campathHost, _campath, print);
        if (_campath.Script is { Shots.Count: > 0 })
            CampathCommands.Run(new[] { "campath_play" }, _campathHost, _campath, print);
    }

    /// <summary>
    /// [T65 x T75] The Demos menu's Export video dialog: render <paramref name="job"/> (its own settings, built by
    /// CaptureExportForm) through the capture runner. Returns the line to show. Starts a capture runner, which starts a
    /// second game client to render: the dialog says so before calling this.
    /// </summary>
    internal static string ExportCapture(CaptureJob job)
    {
        if (job.Validate() is { } problem)
            return problem;
        return StartCaptureRunner(new[] { job }, CaptureCameraPins());
    }

    /// <summary>[T65 x T75] The export dialog's defaults: the capturevideo_* cvars and the output folder.</summary>
    internal static (CaptureSettings Defaults, string OutputDir) CaptureExportDefaults()
        => (CaptureCvars.FromLookup(name => Menu.MenuState.Cvars.Has(name) ? Menu.MenuState.Cvars.GetString(name) : null),
            CaptureOutputDir());
}
