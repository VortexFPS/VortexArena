using System.Globalization;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] Command lines for the processes a capture starts. Godot's Movie Maker can only be switched on at launch
/// (<c>--write-movie</c>; there is no runtime setter in 4.6, and the audio driver swap it needs happens before the
/// first mix), so every clip is rendered by a fresh process. The runner builds that process's arguments here.
///
/// Only an allow-list of the parent's arguments travels to a child: the content root, cvar pins, <c>+commands</c>
/// and the renderer choice. Everything else is dropped on purpose: <c>--headless</c> (a headless child renders
/// blank), <c>--port</c> (the game that asked for the clip may hold that port), <c>--host</c>/<c>--connect</c> (a
/// render child replays a demo, nothing else), the parent's own capture flags (a child must never become a runner),
/// <c>--quit-after-seconds</c> and <c>--screenshot</c> (they would cut the movie short).
/// </summary>
public static class CaptureLaunch
{
    /// <summary>Environment of a render child: a capture window is usually not the focused one, and
    /// <c>snd_mutewhenidle</c> would otherwise record silence (DpAudio's <c>Blocked</c>).</summary>
    public static readonly IReadOnlyDictionary<string, string> ChildEnvironment =
        new Dictionary<string, string> { ["VORTEX_AUDIO_NOIDLEMUTE"] = "1" };

    private static readonly HashSet<string> PassOneValue = new(StringComparer.Ordinal)
    {
        "--data", "--main-pack", "--rendering-driver", "--rendering-method", "--gpu-index", "--display-driver", "--audio-output-latency",
    };

    /// <summary>The parent arguments a child inherits (see the class note).</summary>
    public static List<string> Passthrough(IReadOnlyList<string> parentArgs)
    {
        var kept = new List<string>();
        for (int i = 0; i < parentArgs.Count; i++)
        {
            string a = parentArgs[i];
            if (PassOneValue.Contains(a) && i + 1 < parentArgs.Count)
            {
                kept.Add(a);
                kept.Add(parentArgs[++i]);
            }
            else if (a == "--cvar" && i + 2 < parentArgs.Count)
            {
                kept.Add(a);
                kept.Add(parentArgs[++i]);
                kept.Add(parentArgs[++i]);
            }
            else if (a.Length > 1 && a[0] == '+')
            {
                // A +command and its arguments, up to the next +command or --flag (Shell.RunBootCommands' rule).
                kept.Add(a);
                while (i + 1 < parentArgs.Count && parentArgs[i + 1].Length > 0 && parentArgs[i + 1][0] != '+'
                       && !parentArgs[i + 1].StartsWith("--", StringComparison.Ordinal))
                    kept.Add(parentArgs[++i]);
            }
            else if (CaptureCommandLine.TakesValue(a) || a is "--playdemo" or "--port" or "--write-movie" or "--fixed-fps"
                         or "--resolution" or "--quit-after-seconds" or "--screenshot" or "--screenshot-frames" or "--path"
                         or "--connect" or "--map" or "--gametype" or "--bots")
            {
                i++; // drop the flag and its value
            }
        }
        return kept;
    }

    /// <summary>
    /// A render child: <c>[--path project] &lt;passthrough&gt; --playdemo &lt;demo&gt; --write-movie &lt;raw.avi&gt; --fixed-fps
    /// &lt;fps&gt; [--resolution WxH] --capture-job &lt;job.json&gt;</c>. <paramref name="projectPath"/> is null for an exported
    /// build (the binary finds its own pack) and the project folder when running from the editor binary.
    /// </summary>
    public static List<string> RenderChildArgs(IReadOnlyList<string> parentArgs, string? projectPath, string demo,
        string rawAviPath, int fps, CaptureSize size, string jobPath)
    {
        var a = new List<string>();
        if (!string.IsNullOrEmpty(projectPath))
        {
            a.Add("--path");
            a.Add(projectPath);
        }
        a.AddRange(Passthrough(parentArgs));
        a.Add("--playdemo");
        a.Add(demo);
        a.Add("--write-movie");
        a.Add(rawAviPath);
        // --fixed-fps sets the movie writer's rate (Godot otherwise reads editor/movie_writer/fps) and the fixed
        // process delta: the same number, so one frame of the file is one fixed step of the game.
        a.Add("--fixed-fps");
        a.Add(fps.ToString(CultureInfo.InvariantCulture));
        if (!size.IsWindowSize)
        {
            a.Add("--resolution");
            a.Add($"{size.Width}x{size.Height}");
        }
        a.Add(CaptureCommandLine.FlagJob);
        a.Add(jobPath);
        return a;
    }

    /// <summary>A headless capture runner over a job file (what the console's <c>capture run</c> starts).</summary>
    public static List<string> RunnerArgs(IReadOnlyList<string> parentArgs, string? projectPath, string jobsPath)
    {
        var a = new List<string>();
        if (!string.IsNullOrEmpty(projectPath))
        {
            a.Add("--path");
            a.Add(projectPath);
        }
        a.Add("--headless");
        a.AddRange(Passthrough(parentArgs));
        a.Add(CaptureCommandLine.FlagBatch);
        a.Add(jobsPath);
        return a;
    }

    /// <summary>
    /// The files one clip uses, all beside the output: the raw movie, the trimmed AVI, the job and the result. The
    /// output gains the format's extension when it has none.
    /// </summary>
    public static CaptureFiles FilesFor(string output, CaptureFormat format)
    {
        string final = Path.GetExtension(output).Length == 0 ? output + CaptureFormats.Extension(format) : output;
        string dir = Path.GetDirectoryName(final) ?? ".";
        string stem = Path.Combine(dir, Path.GetFileNameWithoutExtension(final));
        return new CaptureFiles(
            Final: final,
            RawAvi: stem + ".capture-raw.avi",
            ClipAvi: format == CaptureFormat.Avi ? final : stem + ".avi",
            Job: stem + ".capture-job.json",
            Result: stem + ".capture-result.json",
            Hashes: final + ".frames.txt");
    }
}

/// <summary>[T65] The paths of one clip (<see cref="CaptureLaunch.FilesFor"/>).</summary>
public readonly record struct CaptureFiles(string Final, string RawAvi, string ClipAvi, string Job, string Result, string Hashes);
