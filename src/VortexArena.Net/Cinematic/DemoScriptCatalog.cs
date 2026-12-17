// Camera paths (T75 part 2) — the Demos menu's script list (cinematic-playback-scripts.md §7b). Godot-free.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75] One camera-path script bound to a demo, as the Demos menu lists it.</summary>
public sealed record DemoScriptEntry(string Name, string Path, int Shots, double Start, double End, bool Autosave)
{
    /// <summary>
    /// The binding warnings against the demo it is listed for (<see cref="CinematicScriptIo.CheckBinding"/>): empty =
    /// made for this recording; otherwise a same-named file (a copied or re-recorded demo) the script was not made
    /// over. Listed rather than hidden, since a renamed demo is still the same demo, but marked and sorted last.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    /// <summary>True when the script's binding does not match the demo (see <see cref="Warnings"/>).</summary>
    public bool Mismatch => Warnings.Count > 0;

    /// <summary>"take2  0:12.0–1:03.5  4 shots" (autosaves and other recordings marked).</summary>
    public string Label => string.Create(CultureInfo.InvariantCulture,
        $"{(Mismatch ? "(other recording?) " : "")}{(Autosave ? "(autosave) " : "")}{Name}  {ReplayCommandParsing.FormatTime(Start)}–{ReplayCommandParsing.FormatTime(End)}  {Shots} shot{(Shots == 1 ? "" : "s")}");
}

/// <summary>
/// [T75] Which camera-path scripts belong to a demo, and the console lines the Demos menu runs for one. A script names
/// its demo by file name (<see cref="CinematicDemoBinding.File"/>), so the scripts folder is read and each script's
/// binding compared; <c>autosave/</c> (where a replay left with unsaved edits writes them) is listed too. Bounded: a
/// folder of thousands of scripts reads the first <see cref="MaxFiles"/> by name, and files over
/// <see cref="MaxFileBytes"/> are skipped unread (a baked recording is well under it).
/// <para>
/// The menu calls this on the main thread every time the highlight moves, so a script is parsed once per change of
/// (path, size, write time) and only its summary (binding, shot count, span) is kept; a rescan of an unchanged folder
/// is a directory listing plus a stat per file. The demo's identity beyond its name comes from its header
/// (<see cref="DemoFormat.ReadHeader"/>: build parity and length), so a same-named, different recording is marked.
/// </para>
/// </summary>
public static class DemoScriptCatalog
{
    public const int MaxFiles = 256;
    public const long MaxFileBytes = 8L * 1024 * 1024;
    public const string AutosaveFolder = "autosave";

    /// <summary>The most script summaries kept between calls (cleared wholesale past it).</summary>
    public const int MaxCachedSummaries = 1024;

    private sealed record Summary(long Length, DateTime WrittenUtc, bool Ok, CinematicScript? Header, int Shots, double Start, double End);

    private static readonly Dictionary<string, Summary> Cache = new(StringComparer.Ordinal);
    private static readonly object CacheLock = new();

    /// <summary>How many script files were parsed (not served from the cache) since start; for tests.</summary>
    public static int ParseCount { get; private set; }

    /// <summary>
    /// The scripts bound to <paramref name="demoPath"/>. <paramref name="playing"/> is the demo's binding as a script
    /// would record it (file, kind, parity, length); null = read it from the native demo's header when there is one,
    /// else compare by file name alone.
    /// </summary>
    public static List<DemoScriptEntry> ForDemo(string scriptsDirectory, string demoPath, CinematicDemoBinding? playing = null)
    {
        var list = new List<DemoScriptEntry>();
        string demoFile = Path.GetFileName(demoPath ?? "");
        if (demoFile.Length == 0 || string.IsNullOrWhiteSpace(scriptsDirectory))
            return list;
        playing ??= BindingOf(demoPath!);
        int budget = MaxFiles;
        Scan(scriptsDirectory, autosave: false, demoFile, playing, list, ref budget);
        Scan(Path.Combine(scriptsDirectory, AutosaveFolder), autosave: true, demoFile, playing, list, ref budget);
        list.Sort(static (a, b) => a.Mismatch != b.Mismatch ? a.Mismatch.CompareTo(b.Mismatch)
            : a.Autosave != b.Autosave ? a.Autosave.CompareTo(b.Autosave)
            : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    /// <summary>The binding of the demo at <paramref name="demoPath"/>: header-backed for a readable native demo, the
    /// file name (and kind) alone otherwise.</summary>
    public static CinematicDemoBinding BindingOf(string demoPath)
    {
        string file = Path.GetFileName(demoPath);
        bool native = file.EndsWith(".xgd", StringComparison.OrdinalIgnoreCase);
        if (native)
        {
            try
            {
                DemoHeaderInfo header = DemoFormat.ReadHeader(demoPath);
                return CinematicCapture.BindingFor(demoPath, header, header.DurationSeconds);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or EndOfStreamException or FormatException or ArgumentException)
            {
                // Unreadable header: fall back to the name (the replay itself will say what is wrong).
            }
        }
        return new CinematicDemoBinding { File = file, Kind = native ? "xgd" : "dem" };
    }

    private static Summary Summarize(string path, long length, DateTime written)
    {
        lock (CacheLock)
        {
            if (Cache.TryGetValue(path, out Summary? hit) && hit.Length == length && hit.WrittenUtc == written)
                return hit;
        }
        CinematicLoadResult r = CinematicScriptIo.ReadFile(path);
        Summary s;
        if (r.Ok && r.Script is { } script)
        {
            // Keep the binding only: the keys of a baked recording are what made the file big.
            var header = new CinematicScript { Name = script.Name, Demo = script.Demo.Clone() };
            s = new Summary(length, written, true, header, script.Shots.Count,
                script.Shots.Count > 0 ? script.StartTime : 0, script.Shots.Count > 0 ? script.EndTime : 0);
        }
        else
            s = new Summary(length, written, false, null, 0, 0, 0);
        lock (CacheLock)
        {
            ParseCount++;
            if (Cache.Count >= MaxCachedSummaries)
                Cache.Clear();
            Cache[path] = s;
        }
        return s;
    }

    private static void Scan(string dir, bool autosave, string demoFile, CinematicDemoBinding playing, List<DemoScriptEntry> into, ref int budget)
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
            long length;
            DateTime written;
            try
            {
                var info = new FileInfo(path);
                length = info.Length;
                written = info.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (length > MaxFileBytes)
                continue;
            Summary sum = Summarize(Path.GetFullPath(path), length, written);
            if (!sum.Ok || sum.Header is not { } s)
                continue;
            if (!string.Equals(s.Demo.File, demoFile, StringComparison.OrdinalIgnoreCase))
                continue;
            // CheckBinding's "runs past the end" reads EndTime from the shots, which the summary dropped: check it here.
            List<string> warnings = CinematicScriptIo.CheckBinding(s, playing);
            if (playing.DurationSeconds > 0 && sum.End > playing.DurationSeconds + 0.05)
                warnings.Add("script runs past the end of this demo");
            string name = Path.GetFileNameWithoutExtension(path);
            into.Add(new DemoScriptEntry(name, Path.GetFullPath(path), sum.Shots, sum.Start, sum.End, autosave) { Warnings = warnings });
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
