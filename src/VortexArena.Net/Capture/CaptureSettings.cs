using System.Globalization;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] The container a capture ends up in (planning/specs/video-capture.md §4). Godot's Movie Maker writes
/// <see cref="Avi"/> (MJPEG video + PCM audio) on every machine; <see cref="Mp4"/> and <see cref="Ogv"/> are an
/// ffmpeg transcode of that AVI, done only when ffmpeg is found, otherwise the AVI is kept and the run says so.
/// </summary>
public enum CaptureFormat
{
    Avi,
    Mp4,
    Ogv,
}

/// <summary>[T65] Names and file extensions of <see cref="CaptureFormat"/>.</summary>
public static class CaptureFormats
{
    /// <summary>Parse <c>avi</c> / <c>mp4</c> / <c>ogv</c> (case-insensitive, an optional leading dot).</summary>
    public static bool TryParse(string? text, out CaptureFormat format)
    {
        format = CaptureFormat.Avi;
        string s = (text ?? "").Trim().TrimStart('.').ToLowerInvariant();
        switch (s)
        {
            case "avi": format = CaptureFormat.Avi; return true;
            case "mp4": format = CaptureFormat.Mp4; return true;
            case "ogv": format = CaptureFormat.Ogv; return true;
            default: return false;
        }
    }

    /// <summary>The format a file name asks for by its extension, or null when the extension names none.</summary>
    public static CaptureFormat? FromPath(string path)
    {
        string ext = Path.GetExtension(path ?? "");
        return TryParse(ext, out CaptureFormat f) && ext.Length > 1 ? f : null;
    }

    public static string Extension(CaptureFormat format) => format switch
    {
        CaptureFormat.Mp4 => ".mp4",
        CaptureFormat.Ogv => ".ogv",
        _ => ".avi",
    };
}

/// <summary>
/// [T65] A capture resolution. <c>0x0</c> means "the window size the game starts with" (no <c>--resolution</c> is
/// passed to the render child), which is what <c>capturevideo_width/height 0</c> mean in the spec (§5).
/// </summary>
public readonly record struct CaptureSize(int Width, int Height)
{
    /// <summary>Smallest and largest edge accepted. The floor keeps a typo (<c>19x10</c>) from producing a file
    /// nobody can watch; the ceiling is 8K, past which Godot's window and the MJPEG writer stop being sensible.</summary>
    public const int MinEdge = 16, MaxEdge = 7680;

    public bool IsWindowSize => Width == 0 && Height == 0;

    /// <summary>Parse <c>WxH</c> (also <c>W*H</c>, <c>W×H</c>), or <c>0</c> / <c>0x0</c> / <c>window</c> for the window size.</summary>
    public static bool TryParse(string? text, out CaptureSize size, out string? error)
    {
        size = default;
        error = null;
        string s = (text ?? "").Trim().ToLowerInvariant();
        if (s is "0" or "0x0" or "window")
            return true;
        int sep = s.IndexOfAny(new[] { 'x', '*', '×' });
        if (sep <= 0 || sep == s.Length - 1
            || !int.TryParse(s.AsSpan(0, sep), NumberStyles.None, CultureInfo.InvariantCulture, out int w)
            || !int.TryParse(s.AsSpan(sep + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int h))
        {
            error = $"capture size '{text}' is not WxH (e.g. 1920x1080)";
            return false;
        }
        if (w < MinEdge || h < MinEdge || w > MaxEdge || h > MaxEdge)
        {
            error = $"capture size {w}x{h} is outside {MinEdge}..{MaxEdge} per edge";
            return false;
        }
        size = new CaptureSize(w, h);
        return true;
    }

    public override string ToString() => IsWindowSize ? "window" : $"{Width}x{Height}";
}

/// <summary>
/// [T65] What the camera does for the whole capture. A capture has no live input, so the perspective is chosen up
/// front and held (spec §3a; demo-replay §8 "During video capture"). Spellings:
/// <list type="bullet">
///   <item><c>auto</c> (default) — follow the first recorded player, or free-fly when the demo has none.</item>
///   <item><c>follow:&lt;id|name&gt;</c> — follow a recorded player (roster net id or name).</item>
///   <item><c>firstperson:&lt;id|name&gt;</c> — through that player's own eyes.</item>
///   <item><c>freefly</c> / <c>freefly:&lt;x y z pitch yaw&gt;</c> — a fixed free camera (at that Quake-space pose).</item>
///   <item><c>director:&lt;name&gt;</c> — any registered camera director (<c>camera_director list</c>; the action
///   camera T79 lands here without a capture change).</item>
///   <item><c>script:&lt;path.xgcs&gt;</c> — a camera-path script (T75; <c>--capture-script</c> is sugar for it).</item>
/// </list>
/// </summary>
public readonly record struct CaptureView(CaptureViewKind Kind, string Argument)
{
    public static CaptureView Auto => new(CaptureViewKind.Auto, "");

    public static bool TryParse(string? text, out CaptureView view, out string? error)
    {
        view = Auto;
        error = null;
        string s = (text ?? "").Trim();
        if (s.Length == 0 || s.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return true;
        int colon = s.IndexOf(':');
        string head = (colon < 0 ? s : s[..colon]).Trim().ToLowerInvariant();
        string arg = colon < 0 ? "" : s[(colon + 1)..].Trim();
        switch (head)
        {
            case "follow" or "firstperson" or "chase":
                if (arg.Length == 0)
                {
                    error = $"capture view '{s}' needs a player: {head}:<net id|name>";
                    return false;
                }
                view = new CaptureView(head == "firstperson" ? CaptureViewKind.FirstPerson : CaptureViewKind.Follow, arg);
                return true;
            case "freefly" or "free":
                if (arg.Length > 0 && !TryParsePose(arg, out _))
                {
                    error = $"capture view '{s}': the pose is \"x y z pitch yaw\" (Quake units and degrees)";
                    return false;
                }
                view = new CaptureView(CaptureViewKind.FreeFly, arg);
                return true;
            case "director":
                if (arg.Length == 0)
                {
                    error = "capture view 'director' needs a name: director:<name> (camera_director list)";
                    return false;
                }
                view = new CaptureView(CaptureViewKind.Director, arg.ToLowerInvariant());
                return true;
            case "script":
                if (!CaptureScriptPath.IsValid(arg, out error))
                    return false;
                view = new CaptureView(CaptureViewKind.Script, arg);
                return true;
            default:
                error = $"unknown capture view '{s}' (auto, follow:<who>, firstperson:<who>, freefly[:x y z pitch yaw], director:<name>, script:<path.xgcs>)";
                return false;
        }
    }

    /// <summary>Parse a <c>freefly</c> pose: five numbers, space or comma separated (x y z pitch yaw).</summary>
    public static bool TryParsePose(string text, out (float X, float Y, float Z, float Pitch, float Yaw) pose)
    {
        pose = default;
        string[] parts = text.Split(new[] { ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5)
            return false;
        var v = new float[5];
        for (int i = 0; i < 5; i++)
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || !float.IsFinite(v[i]))
                return false;
        pose = (v[0], v[1], v[2], v[3], v[4]);
        return true;
    }

    public override string ToString() => Kind switch
    {
        CaptureViewKind.Auto => "auto",
        CaptureViewKind.Follow => $"follow:{Argument}",
        CaptureViewKind.FirstPerson => $"firstperson:{Argument}",
        CaptureViewKind.FreeFly => Argument.Length == 0 ? "freefly" : $"freefly:{Argument}",
        CaptureViewKind.Director => $"director:{Argument}",
        _ => $"script:{Argument}",
    };
}

public enum CaptureViewKind
{
    Auto,
    Follow,
    FreeFly,
    Director,
    Script,
    FirstPerson,
}

/// <summary>[T65] The <c>--capture-script</c> check: a <c>.xgcs</c> path (cinematic-playback-scripts.md §8). Whether
/// the file exists is checked by the caller that can see the file system.</summary>
public static class CaptureScriptPath
{
    public const string Extension = ".xgcs";

    public static bool IsValid(string? path, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "capture script path is empty";
            return false;
        }
        if (!path.Trim().EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            error = $"capture script '{path}' is not a {Extension} camera-path script";
            return false;
        }
        return true;
    }
}

/// <summary>
/// [T65] Everything about HOW one clip is rendered and encoded (not WHAT: the demo and the time window live in
/// <see cref="CaptureJob"/>). Defaults follow the spec's cvar table (§5): 60 fps, the window size, MJPEG quality
/// 0.75, ffmpeg from PATH.
/// </summary>
public sealed record CaptureSettings
{
    /// <summary>Fixed output frame rate. 1..240: past 240 the AVI grows absurdly and nobody's player keeps up.</summary>
    public int Fps { get; init; } = 60;

    public CaptureSize Size { get; init; }

    /// <summary>Explicit option on this clip; unlike a default it must agree with the file extension.</summary>
    public CaptureFormat? Format { get; init; }

    /// <summary>Inherited format for outputs with no extension.</summary>
    public CaptureFormat DefaultFormat { get; init; } = CaptureFormat.Mp4;

    internal CaptureSettings AsDefaults()
        => Format is { } f ? this with { DefaultFormat = f, Format = null } : this;

    public CaptureView View { get; init; } = CaptureView.Auto;

    /// <summary>0..1; the transcode's CRF / Theora quality derive from it (<see cref="FfmpegCommand"/>).</summary>
    public float Quality { get; init; } = 0.75f;

    /// <summary>The ffmpeg binary: a name searched on PATH, or a path.</summary>
    public string Ffmpeg { get; init; } = "ffmpeg";

    /// <summary>Keep the intermediate AVI after a successful transcode.</summary>
    public bool KeepAvi { get; init; }

    /// <summary>Write <c>&lt;out&gt;.frames.txt</c>: a SHA-256 per captured frame (video and audio), for checking that two
    /// captures of the same clip are bit-identical.</summary>
    public bool Hashes { get; init; }

    /// <summary>Frames rendered after the replay is ready and before the seek, so streamed assets, shaders and
    /// the loading curtain settle outside the clip.</summary>
    public int WarmupFrames { get; init; } = 90;

    /// <summary>Seconds played (captured but trimmed away) before the window starts, so effects already in flight at
    /// the window start (a rocket fired 0.4 s earlier) are on screen in the first frame.</summary>
    public double PrerollSeconds { get; init; } = 1.0;

    /// <summary>Seconds before / after a bookmark (§17.4: <c>demo_bookmark_pre</c> / <c>_post</c>).</summary>
    public double BookmarkPre { get; init; } = 10.0;
    public double BookmarkPost { get; init; } = 5.0;

    public const int MinFps = 1, MaxFps = 240;

    /// <summary>The extension and any explicit per-clip format take precedence over inherited settings.</summary>
    public CaptureFormat ResolveFormat(string outputPath)
        => Format ?? CaptureFormats.FromPath(outputPath) ?? DefaultFormat;

    /// <summary>Range checks every field; returns the first problem, or null.</summary>
    public string? Validate()
    {
        if (Fps < MinFps || Fps > MaxFps)
            return $"capture fps {Fps} is outside {MinFps}..{MaxFps}";
        if (!float.IsFinite(Quality) || Quality < 0f || Quality > 1f)
            return $"capture quality {Quality} is outside 0..1";
        if (string.IsNullOrWhiteSpace(Ffmpeg))
            return "capture ffmpeg path is empty";
        if (WarmupFrames < 0 || WarmupFrames > 100_000)
            return $"capture warmup {WarmupFrames} frames is outside 0..100000";
        if (!double.IsFinite(PrerollSeconds) || PrerollSeconds < 0 || PrerollSeconds > 30)
            return $"capture preroll {PrerollSeconds}s is outside 0..30";
        if (!double.IsFinite(BookmarkPre) || BookmarkPre < 0 || !double.IsFinite(BookmarkPost) || BookmarkPost < 0)
            return "bookmark pre/post seconds must be finite and not negative";
        return null;
    }
}

/// <summary>
/// [T65] One clip to render: a demo, an output file, a time window (an explicit <see cref="Range"/>, a
/// <see cref="Bookmark"/>, or neither = the whole demo) and the <see cref="Settings"/>.
/// </summary>
public sealed record CaptureJob
{
    public string Demo { get; init; } = "";
    public string Output { get; init; } = "";
    public CaptureTimeRange? Range { get; init; }
    public string? Bookmark { get; init; }
    public CaptureSettings Settings { get; init; } = new();

    public CaptureFormat Format => Settings.ResolveFormat(Output);

    internal string FinalPath => CaptureLaunch.OutputPath(Output, Format);

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Demo))
            return "capture needs a demo (--playdemo <file.xgd>, or \"demo\" in the job file)";
        if (string.IsNullOrWhiteSpace(Output))
            return "capture needs an output file";
        if (Range is not null && Bookmark is not null)
            return "a capture takes a range OR a bookmark, not both";
        if (Settings.Format is { } f && CaptureFormats.FromPath(Output) is { } byExt && f != byExt)
            return $"capture format {f.ToString().ToLowerInvariant()} contradicts the output file '{Output}'";
        return Settings.Validate();
    }
}
