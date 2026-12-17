using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Net.Capture;
using VortexArena.Net.Cinematic;

namespace VortexArena.Game.Net;

// Camera paths (T75 part 2, planning/specs/cinematic-playback-scripts.md §7b): what the Demos menu does with a script.
// "Play with script" hands the script to the next replay through a one-shot static (the replay is a new NetGame, as
// for PendingReplayDemo); "Export" queues a capture job the same way `capture demo <out> script=<file>` does in a
// replay and starts the capture runner. Kept in its own partial so NetGame.cs carries no menu code.
public sealed partial class NetGame : Node3D
{
    /// <summary>[T75] The script the next replay loads and previews (set by the Demos menu; consumed once).</summary>
    internal static string? PendingReplayScript;

    /// <summary>[T75] After the campath director is registered: load and preview the script the menu chose.</summary>
    private void ConsumePendingReplayScript()
    {
        string? script = PendingReplayScript;
        PendingReplayScript = null;
        if (script is null || _demoPlayback is null)
            return;
        _campathHost ??= new NativeCampathHost(this);
        Action<string> print = line => GD.Print(line);
        CampathCommands.Run(new[] { "campath_load", script }, _campathHost, _campath, print);
        if (_campath.Script is { Shots.Count: > 0 })
            CampathCommands.Run(new[] { "campath_play" }, _campathHost, _campath, print);
    }

    /// <summary>
    /// [T75] The Demos menu's Export: render <paramref name="script"/> over <paramref name="demoPath"/> with the
    /// <c>capturevideo_*</c> settings. Returns the line to show (queued and started, or why not). Starts a capture runner,
    /// which starts a second game client to render: the menu says so before calling this.
    /// </summary>
    internal static string ExportScriptCapture(string demoPath, DemoScriptEntry script)
    {
        var queue = new CaptureQueue();
        var context = new CaptureConsoleContext(demoPath, 0, 0,
            CaptureCvars.FromLookup(name => Menu.MenuState.Cvars.Has(name) ? Menu.MenuState.Cvars.GetString(name) : null),
            CaptureOutputDir());
        string reply = queue.Execute(DemoScriptCatalog.ExportCaptureArgs(demoPath, script), context, out _);
        if (queue.Jobs.Count == 0)
            return reply;
        return StartCaptureRunner(queue.Jobs);
    }
}
