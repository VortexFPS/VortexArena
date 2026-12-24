// Camera paths (T75) — the .xgcs file: JSON read/write, validation, and the demo binding check.
//
// Design note (spec §8). A script is small, edited by hand as often as by the game, and shared between people, so
// it is text (JSON) and the reader treats it as UNTRUSTED input: a script someone sends you is parsed with a size
// cap, a depth cap, count caps (shots, keys) and a range check on every number before anything evaluates it; a file
// that fails is refused whole with the reasons, never half-loaded. What is merely SUSPICIOUS — a key the reader does
// not know (a newer build's field, or a typo), a script authored over a different demo or build — loads with
// warnings, because the author may well have renamed the demo, and a wrong-but-honest camera is better than none.
//
// Schema (version 1):
//   {
//     "format": "vortex-cinematic-script", "schemaVersion": 1, "name": "…", "notes": "…",
//     "demo": { "file": "duel.xgd", "kind": "xgd", "buildParity": 12648430, "durationSeconds": 312.5, "durationTicks": 22500 },
//     "shots": [
//       { "start": 4, "end": 12, "transition": "cut", "source": "cinematic",
//         "keys": [ { "t": 4, "pos": [0, 0, 64], "ang": [10, 90, 0], "fov": 90, "ease": "inout", "lookAt": 3 }, … ] },
//       { "start": 12, "end": 20, "transition": "blend", "blendSeconds": 0.5, "source": "follow",
//         "subject": 3, "view": "chase", "chaseDistance": 160, "chaseHeight": 24, "chaseSmoothing": 0.3, "fov": 0 },
//       { "start": 20, "end": 25, "source": "static", "pose": { "t": 20, "pos": […], "ang": […] } },
//       { "start": 25, "end": 40, "source": "director", "director": "action", "subject": 3, "params": { "k": "v" } }
//     ]
//   }
// Numbers are written shortest-round-trip, so model → JSON → model is exact.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75] The result of reading a script: the model (null when refused), errors, and warnings.</summary>
public sealed class CinematicLoadResult
{
    public CinematicScript? Script { get; init; }
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public bool Ok => Script is not null && Errors.Count == 0;
}

/// <summary>[T75] Read, write and validate <c>.xgcs</c> camera-path scripts.</summary>
public static class CinematicScriptIo
{
    public const string Extension = ".xgcs";
    public const string FormatTag = "vortex-cinematic-script";

    // Limits for untrusted files. Generous for real use (an hour of keys at 30 Hz is 108 000), small enough that a
    // hostile file cannot make the game allocate or evaluate without bound.
    public const long MaxFileBytes = 8L * 1024 * 1024;
    public const int MaxDepth = 16;
    public const int MaxShots = 10_000;
    public const int MaxKeysPerShot = 120_000;
    public const int MaxTotalKeys = 250_000;
    public const int MaxParams = 64;
    public const int MaxStringLength = 256;
    public const int MaxNotesLength = 8192;
    public const double MaxTime = 10_000_000;      // ~115 days of demo
    public const float MaxCoordinate = 1_000_000f; // Quake maps are ±65 536
    public const float MaxAngle = 100_000f;
    public const double MaxBlendSeconds = 60;
    public const float MaxChaseDistance = 8192f;
    public const float MaxChaseSmoothing = 5f;
    public const int MaxEntityId = 1 << 20;

    // =====================================================================================
    //  Reading
    // =====================================================================================

    /// <summary>Read a script file. Never throws for a bad file: an unreadable or oversized one is an error.</summary>
    public static CinematicLoadResult ReadFile(string path, ShotSourceRegistry? sources = null)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return Fail($"'{path}' not found");
            if (info.Length > MaxFileBytes)
                return Fail($"'{path}' is {info.Length} bytes; a camera script may be at most {MaxFileBytes} bytes");
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buf = new byte[(int)Math.Min(info.Length, MaxFileBytes) + 1];
            int read = 0, n;
            while (read < buf.Length && (n = fs.Read(buf, read, buf.Length - read)) > 0)
                read += n;
            if (read > MaxFileBytes)
                return Fail($"'{path}' grew past {MaxFileBytes} bytes while being read");
            return ReadUtf8(buf.AsMemory(0, read), sources);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException)
        {
            return Fail($"'{path}' could not be read: {ex.Message}");
        }
    }

    /// <summary>Parse and validate script text.</summary>
    public static CinematicLoadResult Read(string json, ShotSourceRegistry? sources = null)
        => ReadUtf8(Encoding.UTF8.GetBytes(json ?? ""), sources);

    /// <summary>Parse and validate script bytes (UTF-8 JSON; comments and trailing commas allowed).</summary>
    public static CinematicLoadResult Read(ReadOnlySpan<byte> utf8, ShotSourceRegistry? sources = null)
        => utf8.Length > MaxFileBytes ? Fail(SizeError) : ReadUtf8(utf8.ToArray(), sources);

    private static string SizeError => $"a camera script may be at most {MaxFileBytes} bytes";

    private static CinematicLoadResult ReadUtf8(ReadOnlyMemory<byte> utf8, ShotSourceRegistry? sources)
    {
        if (utf8.Length > MaxFileBytes)
            return Fail(SizeError);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                MaxDepth = MaxDepth,
            });
        }
        catch (JsonException ex)
        {
            return Fail($"not valid JSON: {ex.Message}");
        }
        using (doc)
        {
            var errors = new List<string>();
            var warnings = new List<string>();
            CinematicScript? script = Parse(doc.RootElement, errors, warnings);
            if (script is not null && errors.Count == 0)
                Validate(script, sources ?? ShotSourceRegistry.Default, errors, warnings);
            var result = new CinematicLoadResult { Script = errors.Count == 0 ? script : null };
            result.Errors.AddRange(errors);
            result.Warnings.AddRange(warnings);
            return result;
        }
    }

    private static CinematicLoadResult Fail(string error)
    {
        var r = new CinematicLoadResult();
        r.Errors.Add(error);
        return r;
    }

    private static readonly HashSet<string> RootKeys = new(StringComparer.Ordinal)
        { "format", "schemaVersion", "name", "notes", "demo", "shots" };
    private static readonly HashSet<string> DemoKeys = new(StringComparer.Ordinal)
        { "file", "kind", "buildParity", "durationSeconds", "durationTicks" };
    private static readonly HashSet<string> ShotKeys = new(StringComparer.Ordinal)
    {
        "start", "end", "transition", "blendSeconds", "source", "keys", "pose", "subject", "view", "fov",
        "chaseDistance", "chaseHeight", "chaseSmoothing", "director", "params",
    };
    private static readonly HashSet<string> KeyKeys = new(StringComparer.Ordinal)
        { "t", "pos", "ang", "fov", "ease", "lookAt" };

    private static CinematicScript? Parse(JsonElement root, List<string> errors, List<string> warnings)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            errors.Add("a camera script is a JSON object");
            return null;
        }
        UnknownKeys(root, RootKeys, "", warnings);
        if (root.TryGetProperty("format", out JsonElement fmt) && (fmt.ValueKind != JsonValueKind.String || fmt.GetString() != FormatTag))
            errors.Add($"\"format\" must be \"{FormatTag}\"");
        if (!root.TryGetProperty("schemaVersion", out JsonElement ver) || ver.ValueKind != JsonValueKind.Number
            || !ver.TryGetInt32(out int version) || version < 1)
        {
            errors.Add("\"schemaVersion\" is missing or not a positive integer");
            return null;
        }
        if (version > CinematicScript.CurrentSchemaVersion)
        {
            errors.Add($"schema version {version} was written by a newer build (this one reads up to {CinematicScript.CurrentSchemaVersion})");
            return null;
        }

        var script = new CinematicScript
        {
            SchemaVersion = CinematicScript.CurrentSchemaVersion,
            Name = Str(root, "name", "", MaxStringLength, "", errors),
            Notes = Str(root, "notes", "", MaxNotesLength, "", errors),
        };
        if (root.TryGetProperty("demo", out JsonElement demo))
        {
            if (demo.ValueKind != JsonValueKind.Object)
                errors.Add("\"demo\" must be an object");
            else
            {
                UnknownKeys(demo, DemoKeys, "demo.", warnings);
                script.Demo.File = Str(demo, "file", "", MaxStringLength, "demo.", errors);
                script.Demo.Kind = Str(demo, "kind", "xgd", 8, "demo.", errors);
                if (script.Demo.Kind is not ("xgd" or "dem"))
                    errors.Add("demo.kind must be \"xgd\" or \"dem\"");
                if (demo.TryGetProperty("buildParity", out JsonElement bp))
                {
                    if (bp.ValueKind == JsonValueKind.Number && bp.TryGetUInt32(out uint parity))
                        script.Demo.BuildParity = parity;
                    else
                        errors.Add("demo.buildParity must be an unsigned 32-bit integer");
                }
                script.Demo.DurationSeconds = Num(demo, "durationSeconds", 0, 0, MaxTime, "demo.", errors);
                if (demo.TryGetProperty("durationTicks", out JsonElement dt))
                {
                    if (dt.ValueKind == JsonValueKind.Number && dt.TryGetInt64(out long ticks) && ticks >= 0 && ticks <= (long)(MaxTime * 1000))
                        script.Demo.DurationTicks = ticks;
                    else
                        errors.Add("demo.durationTicks must be a non-negative integer");
                }
            }
        }

        if (!root.TryGetProperty("shots", out JsonElement shots))
            return script; // an empty script is a valid (new) script
        if (shots.ValueKind != JsonValueKind.Array)
        {
            errors.Add("\"shots\" must be an array");
            return null;
        }
        if (shots.GetArrayLength() > MaxShots)
        {
            errors.Add($"{shots.GetArrayLength()} shots; at most {MaxShots}");
            return null;
        }
        int totalKeys = 0, index = 0;
        foreach (JsonElement s in shots.EnumerateArray())
        {
            string where = $"shots[{index++}].";
            if (s.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"{where[..^1]} must be an object");
                continue;
            }
            UnknownKeys(s, ShotKeys, where, warnings);
            var shot = new CinematicShot
            {
                Start = Num(s, "start", double.NaN, 0, MaxTime, where, errors),
                End = Num(s, "end", double.NaN, 0, MaxTime, where, errors),
                Source = Str(s, "source", ShotSourceNames.Cinematic, 32, where, errors),
                BlendSeconds = Num(s, "blendSeconds", 0, 0, MaxBlendSeconds, where, errors),
                SubjectId = (int)Num(s, "subject", 0, 0, MaxEntityId, where, errors),
                Fov = FovNum(s, "fov", where, errors),
                ChaseDistance = (float)Num(s, "chaseDistance", CinematicShot.DefaultChaseDistance, 0, MaxChaseDistance, where, errors),
                ChaseHeight = (float)Num(s, "chaseHeight", CinematicShot.DefaultChaseHeight, -MaxChaseDistance, MaxChaseDistance, where, errors),
                ChaseSmoothing = (float)Num(s, "chaseSmoothing", CinematicShot.DefaultChaseSmoothing, 0, MaxChaseSmoothing, where, errors),
                Director = Str(s, "director", "", 32, where, errors),
            };
            if (double.IsNaN(shot.Start)) errors.Add($"{where}start is required");
            if (double.IsNaN(shot.End)) errors.Add($"{where}end is required");
            string transition = Str(s, "transition", "cut", 8, where, errors);
            shot.Transition = transition switch
            {
                "cut" => ShotTransition.Cut,
                "blend" => ShotTransition.Blend,
                _ => Bad(errors, $"{where}transition must be \"cut\" or \"blend\"", ShotTransition.Cut),
            };
            string view = Str(s, "view", "chase", 16, where, errors);
            shot.View = view switch
            {
                "chase" => FollowView.Chase,
                "firstperson" => FollowView.FirstPerson,
                _ => Bad(errors, $"{where}view must be \"chase\" or \"firstperson\"", FollowView.Chase),
            };

            if (s.TryGetProperty("keys", out JsonElement keys))
            {
                if (keys.ValueKind != JsonValueKind.Array)
                    errors.Add($"{where}keys must be an array");
                else
                {
                    int count = keys.GetArrayLength();
                    if (count > MaxKeysPerShot || totalKeys + count > MaxTotalKeys)
                    {
                        errors.Add($"{where}keys: too many keyframes (at most {MaxKeysPerShot} a shot, {MaxTotalKeys} a script)");
                        return null;
                    }
                    totalKeys += count;
                    int k = 0;
                    foreach (JsonElement key in keys.EnumerateArray())
                        if (ParseKey(key, $"{where}keys[{k++}].", errors, warnings) is { } pk)
                            shot.Keys.Add(pk);
                }
            }
            if (s.TryGetProperty("pose", out JsonElement pose))
            {
                if (shot.Keys.Count > 0)
                    errors.Add($"{where}has both \"keys\" and \"pose\"");
                else if (ParseKey(pose, $"{where}pose.", errors, warnings) is { } pk)
                {
                    shot.Keys.Add(pk);
                    totalKeys++;
                }
            }
            if (s.TryGetProperty("params", out JsonElement prm))
            {
                if (prm.ValueKind != JsonValueKind.Object)
                    errors.Add($"{where}params must be an object of strings");
                else
                {
                    foreach (JsonProperty p in prm.EnumerateObject())
                    {
                        if (shot.Params.Count >= MaxParams)
                        {
                            errors.Add($"{where}params: at most {MaxParams}");
                            break;
                        }
                        if (p.Name.Length > 64 || p.Value.ValueKind != JsonValueKind.String
                            || (p.Value.GetString()?.Length ?? 0) > MaxStringLength)
                        {
                            errors.Add($"{where}params.{Printable(p.Name)} must be a string of at most {MaxStringLength} characters");
                            continue;
                        }
                        shot.Params[p.Name] = p.Value.GetString()!;
                    }
                }
            }
            script.Shots.Add(shot);
        }
        return script;
    }

    private static PoseKey? ParseKey(JsonElement e, string where, List<string> errors, List<string> warnings)
    {
        if (e.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"{where[..^1]} must be an object");
            return null;
        }
        UnknownKeys(e, KeyKeys, where, warnings);
        var k = new PoseKey
        {
            Time = Num(e, "t", double.NaN, 0, MaxTime, where, errors),
            Position = Vec(e, "pos", MaxCoordinate, required: true, where, errors),
            Angles = Vec(e, "ang", MaxAngle, required: false, where, errors),
            Fov = FovNum(e, "fov", where, errors),
            LookAtId = (int)Num(e, "lookAt", 0, 0, MaxEntityId, where, errors),
        };
        if (double.IsNaN(k.Time))
            errors.Add($"{where}t is required");
        string ease = Str(e, "ease", "linear", 16, where, errors);
        k.Ease = TryParseEase(ease, out KeyEase parsed) ? parsed : Bad(errors, $"{where}ease must be linear, in, out or inout", KeyEase.Linear);
        return k;
    }

    /// <summary>The ease names of the file and the console: <c>linear</c>, <c>in</c>, <c>out</c>, <c>inout</c>.</summary>
    public static bool TryParseEase(string s, out KeyEase ease)
    {
        switch (s.Trim().ToLowerInvariant())
        {
            case "linear": ease = KeyEase.Linear; return true;
            case "in": case "easein": ease = KeyEase.EaseIn; return true;
            case "out": case "easeout": ease = KeyEase.EaseOut; return true;
            case "inout": case "easeinout": ease = KeyEase.EaseInOut; return true;
            default: ease = KeyEase.Linear; return false;
        }
    }

    public static string EaseName(KeyEase e) => e switch
    {
        KeyEase.EaseIn => "in",
        KeyEase.EaseOut => "out",
        KeyEase.EaseInOut => "inout",
        _ => "linear",
    };

    private static T Bad<T>(List<string> errors, string message, T fallback)
    {
        errors.Add(message);
        return fallback;
    }

    private static void UnknownKeys(JsonElement obj, HashSet<string> known, string where, List<string> warnings)
    {
        int reported = 0;
        foreach (JsonProperty p in obj.EnumerateObject())
            if (!known.Contains(p.Name) && reported++ < 8)
                warnings.Add($"ignoring unknown key \"{where}{Printable(p.Name)}\"");
    }

    private static string Str(JsonElement obj, string name, string fallback, int max, string where, List<string> errors)
    {
        if (!obj.TryGetProperty(name, out JsonElement e))
            return fallback;
        if (e.ValueKind != JsonValueKind.String)
        {
            errors.Add($"{where}{name} must be a string");
            return fallback;
        }
        string s = e.GetString() ?? "";
        if (s.Length > max)
        {
            errors.Add($"{where}{name} is longer than {max} characters");
            return fallback;
        }
        return s;
    }

    private static double Num(JsonElement obj, string name, double fallback, double min, double max, string where, List<string> errors)
    {
        if (!obj.TryGetProperty(name, out JsonElement e))
            return fallback;
        if (e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out double v) || !double.IsFinite(v) || v < min || v > max)
        {
            errors.Add($"{where}{name} must be a number in [{min.ToString(CultureInfo.InvariantCulture)}, {max.ToString(CultureInfo.InvariantCulture)}]");
            return fallback;
        }
        return v;
    }

    private static float FovNum(JsonElement obj, string name, string where, List<string> errors)
    {
        double v = Num(obj, name, 0, 0, 179, where, errors);
        if (v != 0 && v < 1)
        {
            errors.Add($"{where}{name} must be 0 (the viewer's own) or between 1 and 179 degrees");
            return 0f;
        }
        return (float)v;
    }

    private static Vector3 Vec(JsonElement obj, string name, float limit, bool required, string where, List<string> errors)
    {
        if (!obj.TryGetProperty(name, out JsonElement e))
        {
            if (required)
                errors.Add($"{where}{name} is required");
            return Vector3.Zero;
        }
        if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() is < 2 or > 3)
        {
            errors.Add($"{where}{name} must be an array of 3 numbers");
            return Vector3.Zero;
        }
        Span<float> c = stackalloc float[3];
        int i = 0;
        foreach (JsonElement n in e.EnumerateArray())
        {
            if (n.ValueKind != JsonValueKind.Number || !n.TryGetDouble(out double d) || !double.IsFinite(d) || Math.Abs(d) > limit)
            {
                errors.Add($"{where}{name}[{i}] must be a finite number within ±{limit.ToString(CultureInfo.InvariantCulture)}");
                return Vector3.Zero;
            }
            c[i++] = (float)d;
        }
        if (i == 2 && name == "pos")
        {
            errors.Add($"{where}{name} must have 3 components");
            return Vector3.Zero;
        }
        return new Vector3(c[0], c[1], i > 2 ? c[2] : 0f);
    }

    /// <summary>Make a name from an untrusted file safe to print on the console (no colour codes or control bytes).</summary>
    public static string Printable(string s)
    {
        var sb = new StringBuilder(Math.Min(s.Length, 64));
        foreach (char ch in s)
        {
            if (sb.Length >= 64) { sb.Append('…'); break; }
            sb.Append(char.IsControl(ch) || ch == '^' ? '?' : ch);
        }
        return sb.ToString();
    }

    // =====================================================================================
    //  Validation (structure; shared by the reader and the commands' save)
    // =====================================================================================

    /// <summary>
    /// The structural rules the evaluator relies on: shots ordered, non-overlapping and non-empty; keys strictly
    /// ascending within a shot; each shot valid for its source. A source the registry does not know is a WARNING (a
    /// newer build's source, or one this build has not loaded): the shot is skipped at playback.
    /// </summary>
    public static void Validate(CinematicScript script, ShotSourceRegistry sources, List<string> errors, List<string> warnings)
    {
        for (int i = 0; i < script.Shots.Count; i++)
        {
            CinematicShot s = script.Shots[i];
            string where = $"shot {i}";
            if (!(s.End > s.Start))
                errors.Add($"{where}: end ({Fmt(s.End)}) must be after start ({Fmt(s.Start)})");
            if (i > 0 && s.Start < script.Shots[i - 1].End)
                errors.Add($"{where}: starts at {Fmt(s.Start)}, before shot {i - 1} ends ({Fmt(script.Shots[i - 1].End)}); shots must be in order and not overlap");
            for (int k = 1; k < s.Keys.Count; k++)
                if (!(s.Keys[k].Time > s.Keys[k - 1].Time))
                {
                    errors.Add($"{where}: keyframe {k} (t={Fmt(s.Keys[k].Time)}) is not after keyframe {k - 1}; keyframe times must ascend");
                    break;
                }
            if (s.Transition == ShotTransition.Blend && !(s.BlendSeconds > 0))
                warnings.Add($"{where}: a blend of 0 s is a cut");
            if (!ShotSourceRegistry.IsValidName(s.Source))
            {
                errors.Add($"{where}: bad source name '{Printable(s.Source)}'");
                continue;
            }
            if (!sources.TryGet(s.Source, out IShotSource source))
            {
                warnings.Add($"{where}: shot source '{s.Source}' is not available in this build; the shot is skipped");
                continue;
            }
            if (source.Validate(s) is { } problem)
                errors.Add($"{where}: {problem}");
            else if (source.Advise(s, sources) is { } advice)
                warnings.Add($"{where}: {advice}");
        }
    }

    /// <summary>
    /// The demo-binding check (spec §8): the demo file name, kind, build parity and length the script was authored
    /// over against the demo being played. Every mismatch is a warning — reported, never silent, but not fatal
    /// (a renamed demo is still the same demo).
    /// </summary>
    public static List<string> CheckBinding(CinematicScript script, CinematicDemoBinding playing)
    {
        var w = new List<string>();
        CinematicDemoBinding b = script.Demo;
        if (b.File.Length > 0 && playing.File.Length > 0 && !string.Equals(b.File, playing.File, StringComparison.OrdinalIgnoreCase))
            w.Add($"script was made for demo '{Printable(b.File)}', not '{Printable(playing.File)}'");
        if (!string.Equals(b.Kind, playing.Kind, StringComparison.Ordinal))
            w.Add($"script was made for a .{b.Kind} recording, this is a .{playing.Kind}");
        if (b.BuildParity != 0 && playing.BuildParity != 0 && b.BuildParity != playing.BuildParity)
            w.Add($"script was made with build parity {b.BuildParity:X8}, this demo has {playing.BuildParity:X8} (ids and timing may differ)");
        if (b.DurationTicks > 0 && playing.DurationTicks > 0 && b.DurationTicks != playing.DurationTicks)
            w.Add($"script was made for a demo of {b.DurationTicks} ticks, this one has {playing.DurationTicks}");
        else if (b.DurationSeconds > 0 && playing.DurationSeconds > 0 && Math.Abs(b.DurationSeconds - playing.DurationSeconds) > 0.05)
            w.Add($"script was made for a demo of {Fmt(b.DurationSeconds)} s, this one is {Fmt(playing.DurationSeconds)} s");
        if (playing.DurationSeconds > 0 && script.EndTime > playing.DurationSeconds + 0.05)
            w.Add($"script runs to {Fmt(script.EndTime)} s, past the end of this demo ({Fmt(playing.DurationSeconds)} s)");
        return w;
    }

    private static string Fmt(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    // =====================================================================================
    //  Writing
    // =====================================================================================

    /// <summary>Serialize <paramref name="script"/> (indented, shortest round-trip numbers).</summary>
    public static string Write(CinematicScript script)
        => Encoding.UTF8.GetString(Serialize(script, long.MaxValue).Span);

    private static ReadOnlyMemory<byte> Serialize(CinematicScript script, long maxBytes)
    {
        var bytes = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = true }))
        {
            // Bound the work on long recordings before buffering the rest of an already oversized file.
            void CheckSize()
            {
                if (w.BytesCommitted + w.BytesPending >= maxBytes)
                    throw new IOException(SizeError);
            }

            w.WriteStartObject();
            w.WriteString("format", FormatTag);
            w.WriteNumber("schemaVersion", CinematicScript.CurrentSchemaVersion);
            w.WriteString("name", script.Name);
            if (script.Notes.Length > 0)
                w.WriteString("notes", script.Notes);
            w.WriteStartObject("demo");
            w.WriteString("file", script.Demo.File);
            w.WriteString("kind", script.Demo.Kind);
            if (script.Demo.BuildParity != 0) w.WriteNumber("buildParity", script.Demo.BuildParity);
            if (script.Demo.DurationSeconds > 0) w.WriteNumber("durationSeconds", script.Demo.DurationSeconds);
            if (script.Demo.DurationTicks > 0) w.WriteNumber("durationTicks", script.Demo.DurationTicks);
            w.WriteEndObject();
            w.WriteStartArray("shots");
            foreach (CinematicShot s in script.Shots)
            {
                CheckSize();
                w.WriteStartObject();
                w.WriteNumber("start", s.Start);
                w.WriteNumber("end", s.End);
                w.WriteString("transition", s.Transition == ShotTransition.Blend ? "blend" : "cut");
                if (s.Transition == ShotTransition.Blend || s.BlendSeconds != 0) w.WriteNumber("blendSeconds", s.BlendSeconds);
                w.WriteString("source", s.Source);
                if (s.Source == ShotSourceNames.Static && s.Keys.Count == 1)
                {
                    w.WritePropertyName("pose");
                    WriteKey(w, s.Keys[0]);
                }
                else if (s.Keys.Count > 0 || s.Source == ShotSourceNames.Cinematic)
                {
                    w.WriteStartArray("keys");
                    foreach (PoseKey k in s.Keys)
                    {
                        CheckSize();
                        WriteKey(w, k);
                    }
                    w.WriteEndArray();
                }
                if (s.SubjectId != 0) w.WriteNumber("subject", s.SubjectId);
                if (s.Source == ShotSourceNames.Follow)
                {
                    w.WriteString("view", s.View == FollowView.FirstPerson ? "firstperson" : "chase");
                    w.WriteNumber("chaseDistance", s.ChaseDistance);
                    w.WriteNumber("chaseHeight", s.ChaseHeight);
                    w.WriteNumber("chaseSmoothing", s.ChaseSmoothing);
                }
                else
                {
                    if (s.View != FollowView.Chase) w.WriteString("view", "firstperson");
                    if (s.ChaseDistance != CinematicShot.DefaultChaseDistance) w.WriteNumber("chaseDistance", s.ChaseDistance);
                    if (s.ChaseHeight != CinematicShot.DefaultChaseHeight) w.WriteNumber("chaseHeight", s.ChaseHeight);
                    if (s.ChaseSmoothing != CinematicShot.DefaultChaseSmoothing) w.WriteNumber("chaseSmoothing", s.ChaseSmoothing);
                }
                if (s.Fov != 0) w.WriteNumber("fov", s.Fov);
                if (s.Director.Length > 0) w.WriteString("director", s.Director);
                if (s.Params.Count > 0)
                {
                    w.WriteStartObject("params");
                    var names = new List<string>(s.Params.Keys);
                    names.Sort(StringComparer.Ordinal);
                    foreach (string n in names)
                        w.WriteString(n, s.Params[n]);
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        bytes.GetSpan(1)[0] = (byte)'\n';
        bytes.Advance(1);
        return bytes.WrittenMemory;
    }

    private static void WriteKey(Utf8JsonWriter w, PoseKey k)
    {
        w.WriteStartObject();
        w.WriteNumber("t", k.Time);
        WriteVec(w, "pos", k.Position);
        WriteVec(w, "ang", k.Angles);
        if (k.Fov != 0) w.WriteNumber("fov", k.Fov);
        if (k.Ease != KeyEase.Linear) w.WriteString("ease", EaseName(k.Ease));
        if (k.LookAtId != 0) w.WriteNumber("lookAt", k.LookAtId);
        w.WriteEndObject();
    }

    private static void WriteVec(Utf8JsonWriter w, string name, Vector3 v)
    {
        w.WriteStartArray(name);
        w.WriteNumberValue(v.X);
        w.WriteNumberValue(v.Y);
        w.WriteNumberValue(v.Z);
        w.WriteEndArray();
    }

    /// <summary>Write <paramref name="script"/> to <paramref name="path"/> atomically (a temp file renamed over it),
    /// creating the folder. Returns null on success, or the reason it failed.</summary>
    public static string? WriteFile(CinematicScript script, string path)
        => WriteFile(script, path, ShotSourceRegistry.Default, out _);

    internal static string? WriteFile(CinematicScript script, string path, ShotSourceRegistry sources,
        out IReadOnlyList<string> warnings)
    {
        warnings = Array.Empty<string>();
        try
        {
            // Validate the exact bytes we will install, including indentation and the final newline. The reader
            // owns all range and count checks; a structural Validate alone is not enough, even after a load.
            ReadOnlyMemory<byte> bytes = Serialize(script, MaxFileBytes);
            CinematicLoadResult result = ReadUtf8(bytes, sources);
            if (!result.Ok)
                return $"the script has problems; not saved: {result.Errors[0]}";
            warnings = result.Warnings;
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                file.Write(bytes.Span);
            File.Move(tmp, path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return ex.Message;
        }
    }
}
