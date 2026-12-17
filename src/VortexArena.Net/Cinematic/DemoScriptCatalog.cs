// Camera paths (T75 part 2) — the Demos menu's script list (cinematic-playback-scripts.md §7b). Godot-free.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75] One camera-path script bound to a demo, as the Demos menu lists it.</summary>
public sealed record DemoScriptEntry(string Name, string Path, int Shots, double Start, double End, bool Autosave)
{
    /// <summary>"take2  0:12.0–1:03.5  4 shots" (autosaves marked).</summary>
    public string Label => string.Create(CultureInfo.InvariantCulture,
        $"{(Autosave ? "(autosave) " : "")}{Name}  {ReplayCommandParsing.FormatTime(Start)}–{ReplayCommandParsing.FormatTime(End)}  {Shots} shot{(Shots == 1 ? "" : "s")}");
}

/// <summary>
/// [T75] Which camera-path scripts belong to a demo, and the console lines the Demos menu runs for one. A script names
/// its demo by file name (<see cref="CinematicDemoBinding.File"/>), so the scripts folder is read and each script's
/// binding compared; <c>autosave/</c> (where a replay left with unsaved edits writes them) is listed too. Bounded: a
/// folder of thousands of scripts reads the first <see cref="MaxFiles"/> by name, and files over
/// <see cref="MaxFileBytes"/> are skipped unread (a baked recording is well under it).
/// </summary>
public static class DemoScriptCatalog
{
    public const int MaxFiles = 256;
    public const long MaxFileBytes = 8L * 1024 * 1024;
    public const string AutosaveFolder = "autosave";

    public static List<DemoScriptEntry> ForDemo(string scriptsDirectory, string demoPath)
    {
        var list = new List<DemoScriptEntry>();
        string demoFile = Path.GetFileName(demoPath ?? "");
        if (demoFile.Length == 0 || string.IsNullOrWhiteSpace(scriptsDirectory))
            return list;
        int budget = MaxFiles;
        Scan(scriptsDirectory, autosave: false, demoFile, list, ref budget);
        Scan(Path.Combine(scriptsDirectory, AutosaveFolder), autosave: true, demoFile, list, ref budget);
        list.Sort(static (a, b) => a.Autosave != b.Autosave ? a.Autosave.CompareTo(b.Autosave) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    private static void Scan(string dir, bool autosave, string demoFile, List<DemoScriptEntry> into, ref int budget)
    {
        string[] files;
        try
        {
            if (!Directory.Exists(dir))
                return;
            files = Directory.GetFiles(dir, "*" + Capture.CaptureScriptPath.Extension);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (string path in files)
        {
            if (budget-- <= 0)
                return;
            try
            {
                if (new FileInfo(path).Length > MaxFileBytes)
                    continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            CinematicLoadResult r = CinematicScriptIo.ReadFile(path);
            if (!r.Ok || r.Script is not { } s)
                continue;
            if (!string.Equals(s.Demo.File, demoFile, StringComparison.OrdinalIgnoreCase))
                continue;
            string name = Path.GetFileNameWithoutExtension(path);
            into.Add(new DemoScriptEntry(name, Path.GetFullPath(path), s.Shots.Count,
                s.Shots.Count > 0 ? s.StartTime : 0, s.Shots.Count > 0 ? s.EndTime : 0, autosave));
        }
    }

    /// <summary>
    /// The <c>capture</c> arguments that render <paramref name="script"/> over <paramref name="demoPath"/>: the whole
    /// script span (a <c>demo</c> job with a script view is trimmed to the script by the runner), output
    /// <c>&lt;demo&gt;-&lt;script&gt;</c> in <c>capturevideo_dir</c> with the format from <c>capturevideo_format</c>.
    /// </summary>
    public static List<string> ExportCaptureArgs(string demoPath, DemoScriptEntry script)
    {
        string output = SafeName(Path.GetFileNameWithoutExtension(demoPath)) + "-" + SafeName(script.Name);
        return new List<string> { "capture", "demo", output, "script=" + script.Path };
    }

    private static string SafeName(string s)
    {
        var b = new System.Text.StringBuilder(s.Length);
        foreach (char c in s)
            b.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        return b.Length > 0 ? b.ToString() : "capture";
    }
}
