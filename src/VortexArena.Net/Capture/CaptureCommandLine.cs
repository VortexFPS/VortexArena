using System.Globalization;

namespace VortexArena.Net.Capture;

/// <summary>[T65] What a launch is, capture-wise.</summary>
public enum CaptureLaunchMode
{
    /// <summary>No capture flag: an ordinary launch.</summary>
    None,
    /// <summary><c>--capture</c> or <c>--capture-batch</c>: this process is the capture RUNNER. It renders nothing
    /// itself; it relaunches the game once per clip with Movie Maker on, trims and transcodes, and quits.</summary>
    Runner,
    /// <summary><c>--capture-job &lt;file&gt;</c> (set by the runner, never typed): this process is a RENDER CHILD,
    /// launched with <c>--write-movie</c>, and drives one replay clip at fixed frame steps.</summary>
    RenderChild,
}

/// <summary>
/// [T65] The capture flags (docs/DEMOS.md "Video capture"; video-capture.md §3):
/// <code>
/// --playdemo &lt;demo&gt; --capture &lt;out.mp4|.ogv|.avi&gt;      (alias --capture-video)
///     [--capture-range &lt;a&gt;-&lt;b&gt; | --capture-bookmark &lt;id|#n|label&gt;]
///     [--capture-fps N] [--capture-size WxH] [--capture-format avi|mp4|ogv]
///     [--capture-view auto|follow:&lt;who&gt;|freefly[:x y z pitch yaw]|director:&lt;name&gt;] [--capture-script &lt;path.xgcs&gt;]
///     [--capture-quality 0..1] [--capture-ffmpeg &lt;path&gt;] [--capture-keep-avi] [--capture-hashes]
///     [--capture-warmup N] [--capture-preroll S] [--capture-rehearse]
/// --capture-batch &lt;jobs.json&gt;   (many clips; the same flags become the batch's base settings)
/// </code>
/// Precedence: cvars (<c>capturevideo_*</c>, <c>demo_bookmark_pre/post</c>) &lt; these flags &lt; a job file's
/// <c>defaults</c> &lt; the job's own keys. Every problem is collected, so a script sees all of them at once.
/// </summary>
public sealed class CaptureCommandLine
{
    public const string FlagCapture = "--capture";
    public const string FlagCaptureVideo = "--capture-video";
    public const string FlagBatch = "--capture-batch";
    public const string FlagJob = "--capture-job";

    // Flags taking one value, and boolean switches. Anything else starting with --capture- is a typo and refused.
    private static readonly HashSet<string> ValueFlags = new(StringComparer.Ordinal)
    {
        FlagCapture, FlagCaptureVideo, FlagBatch, FlagJob, "--capture-range", "--capture-bookmark", "--capture-fps",
        "--capture-size", "--capture-format", "--capture-view", "--capture-script", "--capture-quality",
        "--capture-ffmpeg", "--capture-warmup", "--capture-preroll",
    };

    private static readonly HashSet<string> SwitchFlags = new(StringComparer.Ordinal) { "--capture-keep-avi", "--capture-hashes", "--capture-rehearse" };

    public CaptureLaunchMode Mode { get; private set; }
    public List<CaptureJob> Jobs { get; } = new();
    public string? RenderJobPath { get; private set; }
    public List<string> Errors { get; } = new();

    /// <summary>True when the command line mentions capture at all (including a broken capture request).</summary>
    public bool Requested => Mode != CaptureLaunchMode.None || Errors.Count > 0;

    /// <summary>Every capture flag, so the relaunch can strip them (a child must never re-run the runner).</summary>
    public static bool IsCaptureFlag(string arg) => ValueFlags.Contains(arg) || SwitchFlags.Contains(arg)
                                                     || arg.StartsWith("--capture-", StringComparison.Ordinal);

    public static bool TakesValue(string arg) => ValueFlags.Contains(arg);

    /// <summary>
    /// Parse. <paramref name="baseSettings"/> carries the cvar defaults; <paramref name="resolveDemo"/> applies the
    /// game's demo-name rules (bare names live in <c>demos/</c>); <paramref name="readFile"/> reads the batch file
    /// (null when missing); <paramref name="workingDir"/> anchors a relative <c>--capture</c> output.
    /// </summary>
    public static CaptureCommandLine Parse(IReadOnlyList<string> args, CaptureSettings baseSettings,
        Func<string, string> resolveDemo, Func<string, string?> readFile, string workingDir)
    {
        var r = new CaptureCommandLine();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var switches = new HashSet<string>(StringComparer.Ordinal);
        string? demo = null;
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            if (a == "--playdemo" && i + 1 < args.Count)
            {
                demo = args[++i];
                continue;
            }
            if (!a.StartsWith("--capture", StringComparison.Ordinal))
                continue;
            if (SwitchFlags.Contains(a))
            {
                switches.Add(a);
                continue;
            }
            if (!ValueFlags.Contains(a))
            {
                r.Errors.Add($"unknown capture flag '{a}'");
                continue;
            }
            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                r.Errors.Add($"{a} needs a value");
                continue;
            }
            string key = a == FlagCaptureVideo ? FlagCapture : a;
            if (values.ContainsKey(key))
                r.Errors.Add($"{a} given twice");
            values[key] = args[++i];
        }
        if (values.Count == 0 && switches.Count == 0)
            return r; // not a capture launch (errors, if any, were for --capture-typos and are reported)

        // The render child: the runner wrote everything into the job file; nothing else on the line matters here.
        if (values.TryGetValue(FlagJob, out string? jobPath))
        {
            r.Mode = CaptureLaunchMode.RenderChild;
            r.RenderJobPath = jobPath;
            return r;
        }

        CaptureSettings s = ApplyFlags(baseSettings, values, switches, r.Errors, workingDir);
        bool single = values.TryGetValue(FlagCapture, out string? output);
        bool batch = values.TryGetValue(FlagBatch, out string? batchPath);
        if (single && batch)
        {
            r.Errors.Add("--capture and --capture-batch are exclusive (put every clip in the job file)");
            return r;
        }
        if (!single && !batch)
        {
            r.Errors.Add("capture settings given without --capture <out> or --capture-batch <jobs.json>");
            return r;
        }

        if (batch)
        {
            if (values.ContainsKey("--capture-range") || values.ContainsKey("--capture-bookmark"))
                r.Errors.Add("--capture-range / --capture-bookmark belong in each job of a --capture-batch file");
            string full = Path.GetFullPath(Path.Combine(workingDir, batchPath!));
            string? json = readFile(full);
            if (json is null)
            {
                r.Errors.Add($"capture batch file '{full}' not found");
                return r;
            }
            // A --playdemo beside a batch is the default demo for jobs that name none.
            Func<string, string> resolve = resolveDemo;
            CaptureJobFile.TryParse(InjectDefaultDemo(json, demo), Path.GetDirectoryName(full) ?? workingDir, s, resolve,
                out List<CaptureJob> jobs, out List<string> errors);
            r.Errors.AddRange(errors.Select(e => $"{full}: {e}"));
            if (r.Errors.Count == 0)
            {
                r.Jobs.AddRange(jobs);
                r.Mode = CaptureLaunchMode.Runner;
            }
            return r;
        }

        if (string.IsNullOrWhiteSpace(demo))
        {
            r.Errors.Add("--capture needs a demo: --playdemo <file.xgd> (live play is not captured; record it, then capture the demo)");
            return r;
        }
        CaptureTimeRange? range = null;
        if (values.TryGetValue("--capture-range", out string? rangeText))
        {
            if (CaptureTimeRange.TryParse(rangeText, out CaptureTimeRange parsed, out string? error))
                range = parsed;
            else
                r.Errors.Add(error!);
        }
        values.TryGetValue("--capture-bookmark", out string? bookmark);
        var job = new CaptureJob
        {
            Demo = resolveDemo(demo!),
            Output = Path.GetFullPath(Path.Combine(workingDir, output!)),
            Range = range,
            Bookmark = string.IsNullOrWhiteSpace(bookmark) ? null : bookmark.Trim(),
            Settings = s,
        };
        if (job.Validate() is { } problem)
            r.Errors.Add(problem);
        if (r.Errors.Count == 0)
        {
            r.Jobs.Add(job);
            r.Mode = CaptureLaunchMode.Runner;
        }
        return r;
    }

    private static CaptureSettings ApplyFlags(CaptureSettings s, Dictionary<string, string> v, HashSet<string> switches,
        List<string> errors, string workingDir)
    {
        if (v.TryGetValue("--capture-fps", out string? fps))
        {
            if (int.TryParse(fps, NumberStyles.None, CultureInfo.InvariantCulture, out int n))
                s = s with { Fps = n };
            else
                errors.Add($"--capture-fps '{fps}' is not a whole number");
        }
        if (v.TryGetValue("--capture-size", out string? size))
        {
            if (CaptureSize.TryParse(size, out CaptureSize parsed, out string? error))
                s = s with { Size = parsed };
            else
                errors.Add(error!);
        }
        if (v.TryGetValue("--capture-format", out string? format))
        {
            if (CaptureFormats.TryParse(format, out CaptureFormat f))
                s = s with { Format = f };
            else
                errors.Add($"--capture-format '{format}' is not avi, mp4 or ogv");
        }
        if (v.TryGetValue("--capture-view", out string? view))
        {
            if (CaptureView.TryParse(view, out CaptureView parsed, out string? error))
                s = s with
                {
                    View = parsed.Kind == CaptureViewKind.Script
                        ? new CaptureView(CaptureViewKind.Script, Path.GetFullPath(Path.Combine(workingDir, parsed.Argument)))
                        : parsed,
                };
            else
                errors.Add(error!);
        }
        if (v.TryGetValue("--capture-script", out string? script))
        {
            if (v.ContainsKey("--capture-view"))
                errors.Add("--capture-script and --capture-view are exclusive (the script is the view)");
            else if (CaptureScriptPath.IsValid(script, out string? error))
                s = s with { View = new CaptureView(CaptureViewKind.Script, Path.GetFullPath(Path.Combine(workingDir, script!))) };
            else
                errors.Add(error!);
        }
        if (v.TryGetValue("--capture-quality", out string? q))
        {
            if (float.TryParse(q, NumberStyles.Float, CultureInfo.InvariantCulture, out float quality))
                s = s with { Quality = quality };
            else
                errors.Add($"--capture-quality '{q}' is not a number");
        }
        if (v.TryGetValue("--capture-ffmpeg", out string? ff))
            s = s with { Ffmpeg = ff };
        if (v.TryGetValue("--capture-warmup", out string? warm))
        {
            if (int.TryParse(warm, NumberStyles.None, CultureInfo.InvariantCulture, out int w))
                s = s with { WarmupFrames = w };
            else
                errors.Add($"--capture-warmup '{warm}' is not a whole number of frames");
        }
        if (v.TryGetValue("--capture-preroll", out string? pre))
        {
            if (double.TryParse(pre, NumberStyles.Float, CultureInfo.InvariantCulture, out double p))
                s = s with { PrerollSeconds = p };
            else
                errors.Add($"--capture-preroll '{pre}' is not a number of seconds");
        }
        if (switches.Contains("--capture-keep-avi"))
            s = s with { KeepAvi = true };
        if (switches.Contains("--capture-hashes"))
            s = s with { Hashes = true };
        if (switches.Contains("--capture-rehearse"))
            s = s with { Rehearse = true };
        return s;
    }

    // A batch file without a top-level "demo" inherits --playdemo. Done on the JSON text so the file parser stays
    // the single source of truth; a file that names its own demo is left alone.
    private static string InjectDefaultDemo(string json, string? demo)
    {
        if (string.IsNullOrWhiteSpace(demo))
            return json;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json,
                documentOptions: new System.Text.Json.JsonDocumentOptions
                {
                    CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true,
                });
            if (node is System.Text.Json.Nodes.JsonObject obj && !obj.ContainsKey("demo"))
            {
                obj["demo"] = demo;
                return obj.ToJsonString();
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Left for the file parser to report with its own message.
        }
        return json;
    }
}

/// <summary>
/// [T65] The cvar-backed capture defaults (video-capture.md §5) and the two bookmark-window cvars (§17.4), read
/// through a lookup so the same code serves the live console (the cvar store) and the command-line runner (which
/// has no cvar store: it reads <c>config.cfg</c> with <see cref="ReadSavedCvars"/> plus any <c>--cvar</c> pins).
/// </summary>
public static class CaptureCvars
{
    public const string Fps = "capturevideo_fps";
    public const string Width = "capturevideo_width";
    public const string Height = "capturevideo_height";
    public const string Format = "capturevideo_format";
    public const string View = "capturevideo_view";
    public const string Ffmpeg = "capturevideo_ffmpeg";
    public const string Quality = "capturevideo_quality";
    public const string Dir = "capturevideo_dir";
    public const string Rehearse = "capturevideo_rehearse";
    public const string BookmarkPre = "demo_bookmark_pre";
    public const string BookmarkPost = "demo_bookmark_post";

    /// <summary>(name, default, help) for registration; the defaults are the spec's table.</summary>
    public static readonly (string Name, string Default, string Help)[] All =
    {
        (Fps, "60", "video capture: fixed output frame rate (1-240)"),
        (Width, "0", "video capture: width; 0 with capturevideo_height 0 = the window size"),
        (Height, "0", "video capture: height; 0 with capturevideo_width 0 = the window size"),
        (Format, "mp4", "video capture: avi (always works), mp4 or ogv (both need ffmpeg; without it the AVI is kept)"),
        (View, "auto", "video capture: fixed perspective: auto, follow:<id|name>, freefly[:x y z pitch yaw], director:<name>, script:<path.xgcs>"),
        (Ffmpeg, "ffmpeg", "video capture: ffmpeg binary (a name on PATH, or a path) for mp4/ogv"),
        (Quality, "0.75", "video capture: 0-1; the mp4 CRF / ogv quality derive from it"),
        (Dir, "videos", "video capture: folder for relative output names (under the user data folder unless absolute)"),
        (Rehearse, "0", "video capture: 1 = play each clip once uncaptured first, so everything it loads is ready before its first frame (about doubles render time)"),
    };

    /// <summary>Capture settings from cvars; a missing or malformed value keeps the built-in default.</summary>
    public static CaptureSettings FromLookup(Func<string, string?> cvar)
    {
        var s = new CaptureSettings();
        if (Int(cvar(Fps)) is { } fps)
            s = s with { Fps = fps };
        if (Int(cvar(Width)) is { } w && Int(cvar(Height)) is { } h && w > 0 && h > 0
            && CaptureSize.TryParse($"{w}x{h}", out CaptureSize size, out _))
            s = s with { Size = size };
        if (CaptureFormats.TryParse(cvar(Format), out CaptureFormat f))
            s = s with { Format = f };
        if (cvar(View) is { Length: > 0 } view && CaptureView.TryParse(view, out CaptureView v, out _))
            s = s with { View = v };
        if (cvar(Ffmpeg) is { Length: > 0 } ff)
            s = s with { Ffmpeg = ff };
        if (Num(cvar(Quality)) is { } q && q >= 0 && q <= 1)
            s = s with { Quality = (float)q };
        if (Int(cvar(Rehearse)) is { } rehearse)
            s = s with { Rehearse = rehearse != 0 };
        if (Num(cvar(BookmarkPre)) is { } pre && pre >= 0)
            s = s with { BookmarkPre = pre };
        if (Num(cvar(BookmarkPost)) is { } post && post >= 0)
            s = s with { BookmarkPost = post };
        return s;
    }

    /// <summary>
    /// The saved values of <paramref name="names"/> in a <c>config.cfg</c> text (<c>seta name "value"</c> lines, the
    /// file <c>MenuState.SaveUserConfig</c> writes); later lines win, as when the file is executed.
    /// </summary>
    public static Dictionary<string, string> ReadSavedCvars(string? cfgText, IEnumerable<string> names)
    {
        var wanted = new HashSet<string>(names, StringComparer.Ordinal);
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(cfgText))
            return found;
        foreach (string raw in cfgText.Split('\n'))
        {
            string line = raw.Trim();
            int sp = line.IndexOf(' ');
            if (sp <= 0)
                continue;
            string verb = line[..sp];
            if (verb is not ("seta" or "set"))
                continue;
            string rest = line[(sp + 1)..].TrimStart();
            int sp2 = rest.IndexOf(' ');
            if (sp2 <= 0)
                continue;
            string name = rest[..sp2].Trim('"');
            if (!wanted.Contains(name))
                continue;
            string value = rest[(sp2 + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"')
            {
                int close = value.IndexOf('"', 1);
                value = close > 0 ? value[1..close] : value[1..];
            }
            else
            {
                int c = value.IndexOf("//", StringComparison.Ordinal);
                if (c >= 0)
                    value = value[..c].Trim();
            }
            found[name] = value;
        }
        return found;
    }

    /// <summary>The <c>--cvar NAME VALUE</c> pins on a command line (later wins), for the runner's defaults.</summary>
    public static Dictionary<string, string> ReadCvarPins(IReadOnlyList<string> args)
    {
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i + 2 < args.Count; i++)
            if (args[i] == "--cvar")
            {
                pins[args[i + 1]] = args[i + 2];
                i += 2;
            }
        return pins;
    }

    private static int? Int(string? s)
        => int.TryParse((s ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : null;

    private static double? Num(string? s)
        => double.TryParse((s ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;
}
