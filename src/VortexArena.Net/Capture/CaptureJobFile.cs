using System.Globalization;
using System.Text;
using System.Text.Json;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] The batch job file (<c>--capture-batch jobs.json</c>): many clips in one run, the frag-movie workflow.
/// Also what the console <c>capture run</c> writes before it starts the capture runner, so the CLI, the console and
/// a hand-written file all go through one parser. Schema (version 1; unknown keys are an error so a typo such as
/// <c>"bookmrak"</c> cannot silently capture the whole demo):
/// <code>
/// {
///   "version": 1,
///   "demo": "match.xgd",                      // default demo for every job (optional)
///   "defaults": { "fps": 60, "size": "1920x1080", "format": "mp4", "view": "auto" },
///   "jobs": [
///     { "out": "frag1.mp4", "range": "6:52-7:07" },
///     { "out": "frag2.mp4", "bookmark": "3", "view": "follow:Pika" },
///     { "out": "whole.avi", "demo": "other.xgd" }
///   ]
/// }
/// </code>
/// Settings keys (in <c>defaults</c> or per job): <c>fps</c>, <c>size</c>, <c>format</c>, <c>view</c>, <c>script</c>,
/// <c>quality</c>, <c>ffmpeg</c>, <c>keepAvi</c>, <c>hashes</c>, <c>warmupFrames</c>, <c>preroll</c>, <c>pre</c>,
/// <c>post</c>. Job keys: <c>out</c> (required), <c>demo</c>, <c>range</c> (<c>"a-b"</c> or <c>[a, b]</c>),
/// <c>bookmark</c> (id, <c>#n</c> or label). Relative <c>out</c>/<c>script</c> paths are relative to the job file.
/// </summary>
public static class CaptureJobFile
{
    public const int Version = 1;

    private static readonly HashSet<string> SettingKeys = new(StringComparer.Ordinal)
    {
        "fps", "size", "format", "view", "script", "quality", "ffmpeg", "keepAvi", "hashes", "rehearse", "warmupFrames",
        "preroll", "pre", "post",
    };

    private static readonly HashSet<string> JobKeys = new(StringComparer.Ordinal) { "out", "demo", "range", "bookmark" };

    /// <summary>
    /// Parse a job file. <paramref name="baseSettings"/> is what applies before the file's <c>defaults</c> (the
    /// command line's flags, or the cvars). <paramref name="resolveDemo"/> turns a demo name into a path (the
    /// game's <c>demos/</c> rules); <paramref name="baseDir"/> anchors relative output and script paths.
    /// </summary>
    public static bool TryParse(string json, string baseDir, CaptureSettings baseSettings, Func<string, string> resolveDemo,
        out List<CaptureJob> jobs, out List<string> errors)
    {
        jobs = new List<CaptureJob>();
        errors = new List<string>();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            errors.Add($"job file is not valid JSON: {ex.Message}");
            return false;
        }
        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errors.Add("job file must be a JSON object with a \"jobs\" array");
                return false;
            }
            foreach (JsonProperty p in root.EnumerateObject())
                if (p.Name is not ("version" or "demo" or "defaults" or "jobs"))
                    errors.Add($"unknown top-level key \"{p.Name}\"");
            if (!root.TryGetProperty("version", out JsonElement ver) || ver.ValueKind != JsonValueKind.Number
                || !ver.TryGetInt32(out int v) || v != Version)
                errors.Add($"job file needs \"version\": {Version}");

            string? defaultDemo = root.TryGetProperty("demo", out JsonElement d) ? AsString(d, "demo", errors) : null;
            CaptureSettings defaults = baseSettings;
            if (root.TryGetProperty("defaults", out JsonElement def))
            {
                if (def.ValueKind != JsonValueKind.Object)
                    errors.Add("\"defaults\" must be an object");
                else
                    defaults = ApplySettings(def, defaults, baseDir, "defaults", errors, allowJobKeys: false);
            }

            if (!root.TryGetProperty("jobs", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
            {
                errors.Add("job file needs a non-empty \"jobs\" array");
                return false;
            }

            // Even an explicit --capture-format is only a base setting for a batch. Only a format
            // on this job itself can contradict the extension on its "out".
            defaults = defaults.AsDefaults();
            int i = 0;
            foreach (JsonElement j in arr.EnumerateArray())
            {
                string where = $"jobs[{i++}]";
                if (j.ValueKind != JsonValueKind.Object)
                {
                    errors.Add($"{where} must be an object");
                    continue;
                }
                int before = errors.Count;
                CaptureSettings settings = ApplySettings(j, defaults, baseDir, where, errors, allowJobKeys: true);
                string? output = j.TryGetProperty("out", out JsonElement o) ? AsString(o, $"{where}.out", errors) : null;
                string? demo = j.TryGetProperty("demo", out JsonElement jd) ? AsString(jd, $"{where}.demo", errors) : defaultDemo;
                CaptureTimeRange? range = null;
                if (j.TryGetProperty("range", out JsonElement r))
                    range = ParseRange(r, where, errors);
                string? bookmark = null;
                if (j.TryGetProperty("bookmark", out JsonElement b))
                    bookmark = b.ValueKind == JsonValueKind.Number ? b.GetRawText() : AsString(b, $"{where}.bookmark", errors);

                if (string.IsNullOrWhiteSpace(output))
                    errors.Add($"{where} needs \"out\"");
                if (string.IsNullOrWhiteSpace(demo))
                    errors.Add($"{where} has no demo (set \"demo\" at the top or in the job)");
                if (errors.Count != before)
                    continue;

                var job = new CaptureJob
                {
                    Demo = resolveDemo(demo!),
                    Output = Path.GetFullPath(Path.Combine(baseDir, output!)),
                    Range = range,
                    Bookmark = bookmark,
                    Settings = settings,
                };
                if (job.Validate() is { } problem)
                    errors.Add($"{where}: {problem}");
                else
                    jobs.Add(job);
            }
        }
        // All or nothing: a batch with one broken job is fixed and re-run, never half-rendered.
        if (CaptureLaunch.CheckOutputs(jobs, out _) is { } conflict)
            errors.Add(conflict);
        if (errors.Count > 0)
            jobs.Clear();
        return errors.Count == 0;
    }

    /// <summary>Write jobs as a version-1 job file (every setting explicit, paths absolute), for the runner.</summary>
    public static string Write(IReadOnlyList<CaptureJob> jobs)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", Version);
            w.WriteStartArray("jobs");
            foreach (CaptureJob j in jobs)
            {
                w.WriteStartObject();
                w.WriteString("out", j.Output);
                w.WriteString("demo", j.Demo);
                if (j.Range is { } r)
                {
                    w.WriteStartArray("range");
                    w.WriteNumberValue(r.Start);
                    w.WriteNumberValue(r.End);
                    w.WriteEndArray();
                }
                if (j.Bookmark is { } bm)
                    w.WriteString("bookmark", bm);
                CaptureSettings s = j.Settings;
                w.WriteNumber("fps", s.Fps);
                w.WriteString("size", s.Size.IsWindowSize ? "0" : s.Size.ToString());
                // Freeze the console's format for a bare name even if the runner reads a different config.
                if (s.Format is not null || CaptureFormats.FromPath(j.Output) is null)
                    w.WriteString("format", j.Format.ToString().ToLowerInvariant());
                if (s.View.Kind == CaptureViewKind.Script)
                    w.WriteString("script", s.View.Argument);
                else
                    w.WriteString("view", s.View.ToString());
                w.WriteNumber("quality", s.Quality);
                w.WriteString("ffmpeg", s.Ffmpeg);
                w.WriteBoolean("keepAvi", s.KeepAvi);
                w.WriteBoolean("hashes", s.Hashes);
                w.WriteNumber("warmupFrames", s.WarmupFrames);
                w.WriteNumber("preroll", s.PrerollSeconds);
                w.WriteNumber("pre", s.BookmarkPre);
                w.WriteNumber("post", s.BookmarkPost);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static CaptureTimeRange? ParseRange(JsonElement r, string where, List<string> errors)
    {
        if (r.ValueKind == JsonValueKind.String)
        {
            if (CaptureTimeRange.TryParse(r.GetString(), out CaptureTimeRange range, out string? error))
                return range;
            errors.Add($"{where}.range: {error}");
            return null;
        }
        if (r.ValueKind == JsonValueKind.Array && r.GetArrayLength() == 2
            && r[0].ValueKind == JsonValueKind.Number && r[1].ValueKind == JsonValueKind.Number)
        {
            double a = r[0].GetDouble(), b = r[1].GetDouble();
            if (double.IsFinite(a) && double.IsFinite(b) && a >= 0 && b > a)
                return new CaptureTimeRange(a, b);
        }
        errors.Add($"{where}.range must be \"start-end\" or [start, end] with end after start");
        return null;
    }

    private static CaptureSettings ApplySettings(JsonElement obj, CaptureSettings s, string baseDir, string where,
        List<string> errors, bool allowJobKeys)
    {
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            string key = p.Name;
            JsonElement v = p.Value;
            string at = $"{where}.{key}";
            if (allowJobKeys && JobKeys.Contains(key))
                continue;
            if (!SettingKeys.Contains(key))
            {
                errors.Add($"unknown key \"{at}\"");
                continue;
            }
            switch (key)
            {
                case "fps":
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int fps))
                        s = s with { Fps = fps };
                    else
                        errors.Add($"{at} must be a whole number");
                    break;
                case "size":
                {
                    string text = v.ValueKind == JsonValueKind.Number ? v.GetRawText() : AsString(v, at, errors) ?? "";
                    if (CaptureSize.TryParse(text, out CaptureSize size, out string? error))
                        s = s with { Size = size };
                    else
                        errors.Add($"{at}: {error}");
                    break;
                }
                case "format":
                    if (CaptureFormats.TryParse(AsString(v, at, errors), out CaptureFormat format))
                        s = s with { Format = format };
                    else
                        errors.Add($"{at} must be avi, mp4 or ogv");
                    break;
                case "view":
                    if (CaptureView.TryParse(AsString(v, at, errors), out CaptureView view, out string? viewError))
                        s = s with { View = view.Kind == CaptureViewKind.Script ? AnchorScript(view, baseDir) : view };
                    else
                        errors.Add($"{at}: {viewError}");
                    break;
                case "script":
                {
                    string? path = AsString(v, at, errors);
                    if (CaptureScriptPath.IsValid(path, out string? error))
                        s = s with { View = new CaptureView(CaptureViewKind.Script, Path.GetFullPath(Path.Combine(baseDir, path!))) };
                    else
                        errors.Add($"{at}: {error}");
                    break;
                }
                case "quality":
                    if (v.ValueKind == JsonValueKind.Number)
                        s = s with { Quality = (float)v.GetDouble() };
                    else
                        errors.Add($"{at} must be a number 0..1");
                    break;
                case "ffmpeg":
                    s = s with { Ffmpeg = AsString(v, at, errors) ?? s.Ffmpeg };
                    break;
                case "keepAvi":
                    if (v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        s = s with { KeepAvi = v.GetBoolean() };
                    else
                        errors.Add($"{at} must be true or false");
                    break;
                case "hashes":
                    if (v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        s = s with { Hashes = v.GetBoolean() };
                    else
                        errors.Add($"{at} must be true or false");
                    break;
                case "rehearse":
                    // [T65 hardening] Every clip is rehearsed now (CaptureRenderJob.Rehearse). The key is still
                    // accepted, so a job file written for the earlier opt-in keeps loading; its value changes nothing.
                    if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        errors.Add($"{at} must be true or false");
                    break;
                case "warmupFrames":
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int warm))
                        s = s with { WarmupFrames = warm };
                    else
                        errors.Add($"{at} must be a whole number");
                    break;
                case "preroll":
                case "pre":
                case "post":
                    if (v.ValueKind != JsonValueKind.Number)
                    {
                        errors.Add($"{at} must be a number of seconds");
                        break;
                    }
                    double secs = v.GetDouble();
                    s = key switch
                    {
                        "preroll" => s with { PrerollSeconds = secs },
                        "pre" => s with { BookmarkPre = secs },
                        _ => s with { BookmarkPost = secs },
                    };
                    break;
            }
        }
        return s;
    }

    private static CaptureView AnchorScript(CaptureView view, string baseDir)
        => new(CaptureViewKind.Script, Path.GetFullPath(Path.Combine(baseDir, view.Argument)));

    private static string? AsString(JsonElement v, string at, List<string> errors)
    {
        if (v.ValueKind == JsonValueKind.String)
            return v.GetString();
        errors.Add($"{at} must be a string");
        return null;
    }
}

/// <summary>
/// [T65] What the capture runner hands ONE render child (<c>--capture-job &lt;file&gt;</c>): a single, fully resolved
/// clip. The window is already exact demo seconds (bookmarks were resolved by the runner, which can say "unknown
/// bookmark" without opening a window). The child writes a <see cref="CaptureRenderResult"/> to <see cref="ResultPath"/>.
/// </summary>
public sealed record CaptureRenderJob
{
    public string Demo { get; init; } = "";
    public double Start { get; init; }
    public double End { get; init; }
    public int Fps { get; init; } = 60;
    public CaptureView View { get; init; } = CaptureView.Auto;
    public int WarmupFrames { get; init; } = 90;
    public double PrerollSeconds { get; init; } = 1.0;
    /// <summary>
    /// [T65 hardening] Every render child rehearses (owner default 2026-12-17, "capture rehearsal on by default under
    /// capture", made the only kind): a rehearsed render seeks on a later pinned frame than an unrehearsed one
    /// (CaptureDrivePlan.RehearsalFrames), so two renders of one clip are bit-identical only if both rehearsed, and
    /// only a rehearsal compiles every pipeline the clip draws before its first frame. Not a setting, and not read
    /// from the file: an older job file's <c>"rehearse": false</c> is ignored.
    /// </summary>
    public bool Rehearse => true;
    public string ResultPath { get; init; } = "";

    public string ToJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", CaptureJobFile.Version);
            w.WriteString("demo", Demo);
            w.WriteNumber("start", Start);
            w.WriteNumber("end", End);
            w.WriteNumber("fps", Fps);
            w.WriteString("view", View.ToString());
            w.WriteNumber("warmupFrames", WarmupFrames);
            w.WriteNumber("preroll", PrerollSeconds);
            w.WriteBoolean("rehearse", Rehearse); // informational; TryParse ignores it
            w.WriteString("result", ResultPath);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static bool TryParse(string json, out CaptureRenderJob job, out string? error)
    {
        job = new CaptureRenderJob();
        error = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement r = doc.RootElement;
            if (r.GetProperty("version").GetInt32() != CaptureJobFile.Version)
            {
                error = "render job version mismatch";
                return false;
            }
            if (!CaptureView.TryParse(r.GetProperty("view").GetString(), out CaptureView view, out error))
                return false;
            job = new CaptureRenderJob
            {
                Demo = r.GetProperty("demo").GetString() ?? "",
                Start = r.GetProperty("start").GetDouble(),
                End = r.GetProperty("end").GetDouble(),
                Fps = r.GetProperty("fps").GetInt32(),
                View = view,
                WarmupFrames = r.GetProperty("warmupFrames").GetInt32(),
                PrerollSeconds = r.GetProperty("preroll").GetDouble(),
                ResultPath = r.GetProperty("result").GetString() ?? "",
            };
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            error = $"render job is malformed: {ex.Message}";
            return false;
        }
        if (string.IsNullOrWhiteSpace(job.Demo) || !(job.End > job.Start) || job.Start < 0
            || job.Fps < CaptureSettings.MinFps || job.Fps > CaptureSettings.MaxFps)
        {
            error = "render job has no demo, an empty window or an fps out of range";
            return false;
        }
        return true;
    }
}

/// <summary>
/// [T65] What a render child reports back. The frame numbers are the engine's process-frame counter
/// (<c>Engine.GetProcessFrames()</c>) at the first clip frame and at the quit; the runner maps them onto the AVI's
/// own frame numbers (<see cref="CaptureTrim.Locate"/>).
/// </summary>
public sealed record CaptureRenderResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public long WindowStartFrame { get; init; } = -1;
    public int WindowFrames { get; init; }
    public long QuitFrame { get; init; } = -1;
    public double Start { get; init; }
    public double End { get; init; }
    public int Fps { get; init; }

    public string ToJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", CaptureJobFile.Version);
            w.WriteBoolean("ok", Ok);
            if (Error is null)
                w.WriteNull("error");
            else
                w.WriteString("error", Error);
            w.WriteNumber("windowStartFrame", WindowStartFrame);
            w.WriteNumber("windowFrames", WindowFrames);
            w.WriteNumber("quitFrame", QuitFrame);
            w.WriteNumber("start", Start);
            w.WriteNumber("end", End);
            w.WriteNumber("fps", Fps);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static bool TryParse(string json, out CaptureRenderResult result)
    {
        result = new CaptureRenderResult { Ok = false, Error = "unreadable result" };
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement r = doc.RootElement;
            result = new CaptureRenderResult
            {
                Ok = r.GetProperty("ok").GetBoolean(),
                Error = r.TryGetProperty("error", out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null,
                WindowStartFrame = r.GetProperty("windowStartFrame").GetInt64(),
                WindowFrames = r.GetProperty("windowFrames").GetInt32(),
                QuitFrame = r.GetProperty("quitFrame").GetInt64(),
                Start = r.GetProperty("start").GetDouble(),
                End = r.GetProperty("end").GetDouble(),
                Fps = r.GetProperty("fps").GetInt32(),
            };
            return true;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }
}

/// <summary>[T65] Maps a render child's frame numbers onto the movie file's.</summary>
public static class CaptureTrim
{
    /// <summary>
    /// The AVI frame index of the first clip frame. Godot's movie writer adds one picture per main-loop iteration,
    /// including the iteration in which the tree was told to quit, so the file's LAST frame is the quit frame:
    /// <c>offset = (aviFrames − 1) − quitFrame</c>, and the clip starts at <c>windowStartFrame + offset</c>. The
    /// calibration is from the file itself, so an engine that numbers its first frame differently (or writes one
    /// frame more or less at the start) does not shift the clip. Returns false when the numbers cannot fit the file.
    /// </summary>
    public static bool Locate(int aviFrames, CaptureRenderResult r, out int firstFrame, out long offset, out string? error)
    {
        firstFrame = -1;
        offset = 0;
        error = null;
        if (r.WindowStartFrame < 0 || r.QuitFrame < r.WindowStartFrame || r.WindowFrames < 1)
        {
            error = "the render child reported no clip frames";
            return false;
        }
        offset = (aviFrames - 1L) - r.QuitFrame;
        long first = r.WindowStartFrame + offset;
        if (first < 0 || first + r.WindowFrames > aviFrames)
        {
            error = $"clip frames {first}..{first + r.WindowFrames - 1} do not fit the movie's {aviFrames} frames";
            return false;
        }
        firstFrame = (int)first;
        return true;
    }

    /// <summary>Format a window for logs: <c>6:52.0-7:07.0 (900 frames @ 60 fps)</c>.</summary>
    public static string Describe(CaptureTimeRange w, int fps)
        => string.Create(CultureInfo.InvariantCulture,
            $"{VortexArena.Net.Replay.ReplayCommandParsing.FormatTime(w.Start)}-{VortexArena.Net.Replay.ReplayCommandParsing.FormatTime(w.End)} "
            + $"({FixedStepClock.FramesIn(w.Length, fps)} frames @ {fps} fps)");
}
