using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Net.Capture;

namespace VortexArena.Game;

/// <summary>
/// [T65] The capture runner process (<c>--capture</c> / <c>--capture-batch</c>, and what the console's
/// <c>capture run</c> starts headless). It boots no menu and no match: <see cref="Main"/> adds only this node. It runs
/// <see cref="CaptureBatchRunner"/> on a worker thread (each clip is a separate game process with Movie Maker on,
/// waited for in turn), then quits with the batch's exit code (0 = every clip written, 1 = some failed, 2 = bad
/// arguments, reported by Main before this node exists).
///
/// Why a separate process per clip rather than capturing inside this one: Godot 4.6 switches Movie Maker on only
/// at launch (<c>--write-movie</c>; no runtime setter), and its audio capture needs the driver swap that happens
/// before the first mix. A relaunch per clip is also what makes every clip start from the same state.
/// </summary>
public partial class CaptureRunner : Node
{
    public const string ProfScope = "capture.runner";

    public IReadOnlyList<CaptureJob> Jobs { get; init; } = Array.Empty<CaptureJob>();

    /// <summary>Optional log file (the console-started runner has no terminal to print to).</summary>
    public string? LogPath { get; init; }

    private Task<int>? _task;
    private CaptureBatchRunner? _runner;
    private ProcessCaptureRunnerHost? _host;
    private readonly object _logLock = new();

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
        // A windowed runner has nothing to show: get its window out of the way of the render child's.
        if (DisplayServer.GetName() != "headless")
            DisplayServer.WindowSetMode(DisplayServer.WindowMode.Minimized);

        // [T65/T78] --capture-bookmark / `capture bookmark` resolve against the demo's v3 marker trailer.
        // The runner boots no match, and a match is what registers the effects and notifications NetProtocol.BuildParity
        // hashes: without them every native demo looks like another build's.
        VortexArena.Common.GameInit.InstallGameplaySystems();
        _host = new ProcessCaptureRunnerHost(OS.GetExecutablePath(), ReadDemo, new LegacyAwareMarkers(DemoTrailerCaptureMarkers.Instance));
        _runner = new CaptureBatchRunner(_host, Write)
        {
            ParentArgs = OS.GetCmdlineArgs(),
            ProjectPath = ProjectPathForChildren(),
        };
        Write($"[capture] {Jobs.Count} clip(s); each renders in its own game window (Movie Maker), one at a time");
        CaptureRunner self = this;
        _task = Task.Run(() => self._runner!.Run(self.Jobs));
    }

    public override void _Process(double delta)
    {
        using var _ = Prof.Sample(ProfScope);
        if (_task is { IsCompleted: true } t)
        {
            int code = t.IsFaulted ? 1 : t.Result;
            if (t.IsFaulted)
                Write($"[capture] runner crashed: {t.Exception?.GetBaseException().Message}");
            _task = null;
            GetTree().Quit(code);
        }
    }

    public override void _Notification(int what)
    {
        // Closing the runner stops the batch after the current clip; the running child is stopped too rather than
        // left as an orphan game window still writing a movie nobody will trim.
        if (what == NotificationWMCloseRequest || what == NotificationPredelete)
        {
            if (_runner is not null)
                _runner.CancelRequested = true;
            try
            {
                if (_host?.Current is { HasExited: false } child)
                    child.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone.
            }
        }
    }

    /// <summary>The project folder a child needs when this is the editor binary; null in an exported build (the
    /// binary finds its own pack).</summary>
    public static string? ProjectPathForChildren()
        => OS.HasFeature("template") ? null : ProjectSettings.GlobalizePath("res://").TrimEnd('/', '\\');

    /// <summary>Demo length plus the build-parity gate the replay host applies, checked BEFORE a window opens.</summary>
    private static (bool Ok, double Duration, string? Error) ReadDemo(string path)
    {
        if (CaptureLaunch.IsLegacyDemo(path))
            return ReadLegacyDemo(path);
        try
        {
            VortexArena.Net.Demo.DemoHeaderInfo header = VortexArena.Net.Demo.DemoFormat.ReadHeader(path);
            if (header.BuildParity != VortexArena.Game.Net.NetProtocol.BuildParity())
                return (false, 0, $"demo '{path}' was recorded by an incompatible build");
            return (true, header.DurationSeconds, null);
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException
                                       or ArgumentException or System.IO.EndOfStreamException)
        {
            return (false, 0, $"cannot read demo '{path}': {ex.Message}");
        }
    }

    /// <summary>[T75] A DarkPlaces recording: its length is the scan's (the timeline the render child seeks on). It has
    /// no build gate (the legacy client plays any protocol it knows) and no bookmarks (no marker trailer).</summary>
    private static (bool Ok, double Duration, string? Error) ReadLegacyDemo(string path)
    {
        try
        {
            VortexArena.Legacy.Replay.DpDemoIndex index = VortexArena.Legacy.Replay.DpDemoIndex.Scan(path);
            if (index.Stamps.Count == 0 || !(index.Duration > 0))
                return (false, 0, $"demo '{path}' has no timed messages" + (index.Error is { } e ? $" ({e})" : ""));
            return (true, index.Duration, null);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (false, 0, $"cannot read demo '{path}': {ex.Message}");
        }
    }

    // Called from the worker thread: GD.Print is thread-safe; the log file is serialized here.
    private void Write(string line)
    {
        GD.Print(line);
        if (LogPath is null)
            return;
        lock (_logLock)
        {
            try
            {
                System.IO.File.AppendAllText(LogPath, line + "\n");
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                // The console copy is what matters; a missing log line is not worth stopping a capture for.
            }
        }
    }
}

/// <summary>[T75] A .dem has no marker trailer: no bookmarks, rather than a parse of a file in another format.</summary>
internal sealed class LegacyAwareMarkers : ICaptureMarkerSource
{
    private readonly ICaptureMarkerSource _native;
    public LegacyAwareMarkers(ICaptureMarkerSource native) => _native = native;

    public IReadOnlyList<CaptureMarker> Load(string demoPath)
        => CaptureLaunch.IsLegacyDemo(demoPath) ? Array.Empty<CaptureMarker>() : _native.Load(demoPath);
}
