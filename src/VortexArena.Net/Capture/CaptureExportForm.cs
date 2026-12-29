using System.Globalization;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Capture;

/// <summary>[T65 x T75] What part of the demo an export renders.</summary>
public enum CaptureExportSpan : byte
{
    /// <summary>The script's span (first shot start to last shot end); needs a script.</summary>
    Script,
    /// <summary>The whole demo.</summary>
    WholeDemo,
    /// <summary>An explicit <c>from</c>–<c>to</c>.</summary>
    Range,
    /// <summary>Around a bookmark (the demo's v3 marker trailer; demo_bookmark_pre/post or the marker's own).</summary>
    Bookmark,
}

/// <summary>[T65 x T75] The camera of an export that has no script.</summary>
public enum CaptureExportCamera : byte
{
    /// <summary><c>auto</c>: the first recorded player (.xgd), the recording's own view (.dem).</summary>
    Auto,
    /// <summary>The action camera on the first recorded player.</summary>
    Action,
    /// <summary>The camera-path script (<see cref="CaptureExportForm.ScriptPath"/>).</summary>
    Script,
}

/// <summary>
/// [T65 x T75] The Demos menu's per-export settings dialog, Godot-free (owner decision 2026-12-17 "Camera-path editor
/// UX": resolution, fps, format, range or bookmark, script, quality per export). The dialog edits one of these, seeded
/// from the <c>capturevideo_*</c> cvars (<see cref="FromDefaults"/>), and Export renders <see cref="Build"/>'s job: the
/// settings travel IN the job (the runner's job file and the render child's job), so an export never changes the
/// cvars and two exports with different settings can be queued one after the other.
/// </summary>
public sealed class CaptureExportForm
{
    /// <summary>The sizes the dialog offers (the first is the window's own).</summary>
    public static readonly IReadOnlyList<string> SizePresets = new[] { "window", "1280x720", "1920x1080", "2560x1440", "3840x2160" };

    /// <summary>The frame rates the dialog offers.</summary>
    public static readonly IReadOnlyList<int> FpsPresets = new[] { 24, 30, 60, 120 };

    public static readonly IReadOnlyList<CaptureFormat> Formats = new[] { CaptureFormat.Mp4, CaptureFormat.Avi, CaptureFormat.Ogv };

    /// <summary>The demo (an OS path: a <c>.xgd</c>, or a <c>.dem</c> the menu staged as a file).</summary>
    public string Demo { get; set; } = "";

    /// <summary>The output name (bare: written into <see cref="OutputDir"/>; the format's extension is added).</summary>
    public string OutputName { get; set; } = "";

    public string OutputDir { get; set; } = "";

    /// <summary><c>WxH</c> or <c>window</c> (<see cref="CaptureSize.TryParse"/>).</summary>
    public string Size { get; set; } = "window";

    public int Fps { get; set; } = 60;

    public CaptureFormat Format { get; set; } = CaptureFormat.Mp4;

    /// <summary>0..1 (the transcode's CRF / Theora quality).</summary>
    public float Quality { get; set; } = 0.75f;

    public CaptureExportSpan Span { get; set; } = CaptureExportSpan.WholeDemo;

    /// <summary>For <see cref="CaptureExportSpan.Range"/>: demo times as demo_seek takes them (seconds or m:ss).</summary>
    public string RangeFrom { get; set; } = "0";
    public string RangeTo { get; set; } = "";

    /// <summary>For <see cref="CaptureExportSpan.Bookmark"/>: <c>#n</c>, an id or a label (as <c>capture bookmark</c>).</summary>
    public string Bookmark { get; set; } = "";

    public CaptureExportCamera Camera { get; set; } = CaptureExportCamera.Auto;

    /// <summary>The camera-path script (a <c>.xgcs</c> path), or empty.</summary>
    public string ScriptPath { get; set; } = "";

    /// <summary>Everything else (ffmpeg, warm-up, pre-roll, bookmark pre/post) from the cvars. Every capture rehearses
    /// (CaptureRenderJob.Rehearse); it is not a setting.</summary>
    public CaptureSettings Base { get; set; } = new();

    /// <summary>
    /// A form for <paramref name="demo"/> seeded from <paramref name="defaults"/> (the <c>capturevideo_*</c> cvars) and, when
    /// given, a script: the script's span and camera, output <c>&lt;demo&gt;-&lt;script&gt;</c>.
    /// </summary>
    public static CaptureExportForm FromDefaults(string demo, CaptureSettings defaults, string outputDir, string? scriptPath = null)
    {
        bool script = !string.IsNullOrWhiteSpace(scriptPath);
        var f = new CaptureExportForm
        {
            Demo = demo,
            OutputDir = outputDir,
            Base = defaults,
            Size = defaults.Size.ToString(),
            Fps = defaults.Fps,
            Format = defaults.Format ?? defaults.DefaultFormat,
            Quality = defaults.Quality,
            Span = script ? CaptureExportSpan.Script : CaptureExportSpan.WholeDemo,
            Camera = script ? CaptureExportCamera.Script : CaptureExportCamera.Auto,
            ScriptPath = script ? scriptPath! : "",
        };
        f.OutputName = SafeName(Path.GetFileNameWithoutExtension(demo)) + (script ? "-" + SafeName(Path.GetFileNameWithoutExtension(scriptPath!)) : "");
        return f;
    }

    /// <summary>The job this form describes, or the first problem with it (nothing is written or started here).</summary>
    public CaptureJob? Build(out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(Demo))
        {
            error = "no demo";
            return null;
        }
        if (!CaptureSize.TryParse(Size, out CaptureSize size, out error))
            return null;
        if (Fps < CaptureSettings.MinFps || Fps > CaptureSettings.MaxFps)
        {
            error = $"fps must be {CaptureSettings.MinFps}..{CaptureSettings.MaxFps}";
            return null;
        }
        if (!float.IsFinite(Quality) || Quality < 0f || Quality > 1f)
        {
            error = "quality must be 0..1";
            return null;
        }
        string name = OutputName.Trim();
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\') || name.StartsWith('.'))
        {
            error = "the output name must be a plain file name";
            return null;
        }
        // The output's extension is the format's: a typed "clip.avi" with mp4 chosen is the dialog's contradiction to fix.
        CaptureFormat? byExtension = CaptureFormats.FromPath(name);
        if (byExtension is { } ext && ext != Format)
        {
            error = $"the output name ends in .{ext.ToString().ToLowerInvariant()} but the format is {Format.ToString().ToLowerInvariant()}";
            return null;
        }
        if (byExtension is null)
            name += CaptureFormats.Extension(Format);

        bool hasScript = !string.IsNullOrWhiteSpace(ScriptPath);
        if ((Camera == CaptureExportCamera.Script || Span == CaptureExportSpan.Script) && !hasScript)
        {
            error = "pick a camera script (or another camera and span)";
            return null;
        }
        if (Camera == CaptureExportCamera.Script && !CaptureScriptPath.IsValid(ScriptPath, out error))
            return null;
        CaptureView view = Camera switch
        {
            CaptureExportCamera.Script => new CaptureView(CaptureViewKind.Script, Path.GetFullPath(ScriptPath)),
            CaptureExportCamera.Action => new CaptureView(CaptureViewKind.Director, "action"),
            _ => CaptureView.Auto,
        };

        CaptureTimeRange? range = null;
        string? bookmark = null;
        switch (Span)
        {
            case CaptureExportSpan.Script:
                if (Camera != CaptureExportCamera.Script)
                {
                    error = "the script's span needs the script as the camera";
                    return null;
                }
                break; // no range: the runner captures the script's span (video-capture.md §11.4)
            case CaptureExportSpan.WholeDemo:
                if (Camera == CaptureExportCamera.Script)
                    range = WholeDemoRange;
                break;
            case CaptureExportSpan.Range:
                if (!ReplayCommandParsing.TryParseTriggerTime(RangeFrom.Trim(), out double from)
                    || !ReplayCommandParsing.TryParseTriggerTime(RangeTo.Trim(), out double to))
                {
                    error = "from and to are demo times (seconds or m:ss)";
                    return null;
                }
                if (!(to > from))
                {
                    error = "to must be after from";
                    return null;
                }
                range = new CaptureTimeRange(from, to);
                break;
            case CaptureExportSpan.Bookmark:
                if (string.IsNullOrWhiteSpace(Bookmark))
                {
                    error = "pick a bookmark";
                    return null;
                }
                bookmark = Bookmark.Trim();
                break;
        }

        var job = new CaptureJob
        {
            Demo = Demo,
            Output = Path.GetFullPath(Path.Combine(OutputDir, name)),
            Range = range,
            Bookmark = bookmark,
            Settings = Base with { Size = size, Fps = Fps, Format = Format, Quality = Quality, View = view },
        };
        error = job.Validate();
        return error is null ? job : null;
    }

    /// <summary>
    /// "The whole demo" with a script as the camera: an explicit range from 0 to past any demo's end (the runner clamps
    /// a window to the demo), because a script job with NO range is trimmed to the script's span.
    /// </summary>
    public static readonly CaptureTimeRange WholeDemoRange = new(0, 1e9);

    /// <summary>A one-line summary for the dialog's footer: "duel-take1.mp4 · 1920x1080 · 60 fps · script span".</summary>
    public string Describe()
    {
        string span = Span switch
        {
            CaptureExportSpan.Script => "the script's span",
            CaptureExportSpan.WholeDemo => "the whole demo",
            CaptureExportSpan.Range => $"{RangeFrom}–{RangeTo}",
            _ => $"bookmark {Bookmark}",
        };
        return string.Create(CultureInfo.InvariantCulture,
            $"{OutputName.Trim()}{(CaptureFormats.FromPath(OutputName.Trim()) is null ? CaptureFormats.Extension(Format) : "")} · {Size} · {Fps} fps · quality {Quality:0.00} · {span}");
    }

    /// <summary>A file-name-safe version of <paramref name="s"/> (the Demos menu's output names).</summary>
    public static string SafeName(string s)
    {
        var b = new System.Text.StringBuilder(s.Length);
        foreach (char c in s)
            b.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        return b.Length > 0 ? b.ToString() : "capture";
    }
}
