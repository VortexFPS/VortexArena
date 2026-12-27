using System.Globalization;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] The optional transcode (video-capture.md §4): the AVI Godot's Movie Maker writes is always kept as the
/// source of truth; when an mp4 or ogv was asked for and ffmpeg can be found, it is transcoded with conservative,
/// widely-built codecs (libx264 + aac, libtheora + libvorbis). Building the command is pure (tested); running it is
/// the caller's single side effect.
/// </summary>
public static class FfmpegCommand
{
    /// <summary>
    /// Find the ffmpeg binary. <paramref name="configured"/> is a bare name (searched on <paramref name="pathEnv"/>,
    /// with <c>.exe</c> tried on Windows) or a path (used as is when it exists). Null when not found: the caller
    /// keeps the AVI and says so (§4, "never silently fail").
    /// </summary>
    public static string? Locate(string? configured, string? pathEnv, bool isWindows, Func<string, bool> fileExists)
    {
        string name = string.IsNullOrWhiteSpace(configured) ? "ffmpeg" : configured.Trim();
        bool hasDir = name.Contains('/') || name.Contains('\\') || Path.IsPathRooted(name);
        if (hasDir)
        {
            if (fileExists(name))
                return name;
            if (isWindows && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && fileExists(name + ".exe"))
                return name + ".exe";
            return null;
        }
        if (string.IsNullOrEmpty(pathEnv))
            return null;
        char sep = isWindows ? ';' : ':';
        char dirSep = isWindows ? '\\' : '/';
        foreach (string raw in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            string dir = raw.Trim().Trim('"');
            if (dir.Length == 0)
                continue;
            string candidate = dir.EndsWith('/') || dir.EndsWith('\\') ? dir + name : dir + dirSep + name;
            if (isWindows && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (fileExists(candidate + ".exe"))
                    return candidate + ".exe";
            }
            if (fileExists(candidate))
                return candidate;
        }
        return null;
    }

    /// <summary>
    /// The ffmpeg argument list (no shell quoting involved: pass it as an argument list) that turns
    /// <paramref name="inputAvi"/> into <paramref name="output"/>. AVI needs no transcode, so asking for it throws.
    /// <list type="bullet">
    ///   <item>Both: <c>-y</c> (the output was chosen by the user), quiet logging, and a pad to even dimensions —
    ///   yuv420p (what every player decodes) cannot hold an odd width, and a window size can be odd.</item>
    ///   <item>mp4: libx264, CRF from <paramref name="quality"/> (<see cref="Crf"/>), yuv420p, aac 192k,
    ///   <c>+faststart</c> so a browser can start playing before the whole file arrives.</item>
    ///   <item>ogv: libtheora at <c>-q:v</c> 0..10 from quality, libvorbis q6 — the Xonotic-parity container.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<string> Build(CaptureFormat format, string inputAvi, string output, float quality)
    {
        if (format == CaptureFormat.Avi)
            throw new ArgumentException("an AVI capture needs no transcode", nameof(format));
        var a = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
            "-i", inputAvi,
            "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2",
        };
        if (format == CaptureFormat.Mp4)
        {
            a.AddRange(new[]
            {
                "-c:v", "libx264", "-preset", "medium", "-crf", Crf(quality).ToString(CultureInfo.InvariantCulture),
                "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "192k",
                "-movflags", "+faststart",
            });
        }
        else
        {
            a.AddRange(new[]
            {
                "-c:v", "libtheora", "-q:v", TheoraQuality(quality).ToString(CultureInfo.InvariantCulture),
                "-pix_fmt", "yuv420p",
                "-c:a", "libvorbis", "-q:a", "6",
            });
        }
        a.Add(output);
        return a;
    }

    /// <summary>x264 CRF for a 0..1 quality: 1 → 12 (visually lossless), 0.75 (default) → 18 (x264's own "good"),
    /// 0 → 36 (small, soft). Linear between, clamped.</summary>
    public static int Crf(float quality)
    {
        float q = float.IsFinite(quality) ? Math.Clamp(quality, 0f, 1f) : 0.75f;
        return (int)Math.Round(36 - 24 * q, MidpointRounding.AwayFromZero);
    }

    /// <summary>Theora's 0..10 scale from a 0..1 quality (0.75 → 8).</summary>
    public static int TheoraQuality(float quality)
    {
        float q = float.IsFinite(quality) ? Math.Clamp(quality, 0f, 1f) : 0.75f;
        return (int)Math.Round(10 * q, MidpointRounding.AwayFromZero);
    }

    /// <summary>The honest note when a compressed format was asked for and no ffmpeg exists (§4).</summary>
    public static string MissingNote(CaptureFormat wanted, string configured, string keptAvi)
        => $"ffmpeg not found ('{configured}') — kept the uncompressed AVI {keptAvi} instead of {CaptureFormats.Extension(wanted)}; "
           + "install ffmpeg on PATH or set capturevideo_ffmpeg / --capture-ffmpeg to its path to get mp4/ogv";
}
