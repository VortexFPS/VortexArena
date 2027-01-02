using System.Globalization;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] Command lines for the processes a capture starts. Godot's Movie Maker can only be switched on at launch
/// (<c>--write-movie</c>; there is no runtime setter in 4.6, and the audio driver swap it needs happens before the
/// first mix), so every clip is rendered by a fresh process. The runner builds that process's arguments here.
///
/// Only an allow-list of the parent's arguments travels to a child: the content root, cvar pins, <c>+set</c>/<c>+seta</c>
/// and the renderer choice. Everything else is dropped on purpose: <c>--headless</c> (a headless child renders
/// blank), <c>--port</c> (the game that asked for the clip may hold that port), <c>--host</c>/<c>--connect</c> (a
/// render child replays a demo, nothing else), the parent's own capture flags (a child must never become a runner),
/// <c>--quit-after-seconds</c> and <c>--screenshot</c> (they would cut the movie short). Every other <c>+command</c>
/// is dropped too: <c>+connect</c>, <c>+map</c> and <c>+exec</c> are the DP spellings of a launch that does something
/// other than replay, and they run one frame after boot, after the child's replay has started.
///
/// After the passthrough the child gets <see cref="ChildCvarPins"/>, which win over the parent's pins (the
/// <c>--cvar</c> rule is last writer wins) and over the user's config.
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
        // [T75] Where the Xonotic data lives: a .dem render child plays the recording on it (legacy compatibility mode).
        "--legacy-data",
    };

    /// <summary>
    /// Cvars a render child always runs with, applied at boot before <c>ClientSettings.ApplyAll</c> reads them:
    /// <list type="bullet">
    ///   <item>the window: never fullscreen, and at the capture size when one was asked for. ApplyVideo sets the
    ///   window from <c>vid_*</c> after Godot's <c>--resolution</c>, so without these the config's fullscreen or
    ///   <c>vid_width</c>/<c>vid_height</c> would resize the window after Movie Maker started at another size;</item>
    ///   <item>pacing: no vsync, no fps cap, no frame governor. Movie Maker's content does not depend on them, but
    ///   they would hold a capture to wall-clock speed or slower;</item>
    ///   <item>wall-clock overlays off (<c>showfps</c>, <c>showposition</c>, the frame profiler graph): their numbers
    ///   come from real render speed, so they differ between two renders and would be burned into the movie.
    ///   Debug builds also turn these on when untouched; <c>VideoCaptureHook.Active</c> covers that case in code.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<(string Name, string Value)> ChildCvarPins(CaptureSize size)
    {
        var pins = new List<(string, string)> { ("vid_fullscreen", "0") };
        if (!size.IsWindowSize)
        {
            pins.Add(("vid_width", size.Width.ToString(CultureInfo.InvariantCulture)));
            pins.Add(("vid_height", size.Height.ToString(CultureInfo.InvariantCulture)));
        }
        pins.Add(("vid_vsync", "0"));
        pins.Add(("cl_maxfps", "0"));
        pins.Add(("cl_frame_governor", "0"));
        foreach (string overlay in OverlayCvars)
            pins.Add((overlay, "0"));
        return pins;
    }

    /// <summary>The wall-clock overlays a capture forces off (see <see cref="ChildCvarPins"/>).</summary>
    public static readonly string[] OverlayCvars =
    {
        "showfps", "cl_showfps", "showposition", "cl_showposition", "cl_frameprofiler",
    };

    /// <summary>
    /// [T65 hardening] The view settings that change how a followed player's view is framed, beside the camera's own
    /// tunables: first or third person (<c>chase_active</c>), the spectator angle smoothing, view-height and stair
    /// smoothing, view bob, roll and kick, idle sway, the death tilt and death/event chase, zoom, and the weapon
    /// model's presence, scale and follow/lean/bob motion. An explicit list rather than prefixes, so what a capture
    /// command line can carry is reviewed here. Every entry is a number (a switch or an amount). Declared before <see cref="CameraTunables"/>, whose
    /// initializer reads it (static initializers run in text order).
    /// </summary>
    public static readonly string[] ViewTunables =
    {
        "chase_active", "cl_spectate_smoothangles", "cl_smoothviewheight", "cl_stairsmoothspeed", "cl_stairsmooth_predict", "cl_stairsmooth_time", "cl_stairsmooth_players",
        "cl_bob", "cl_bob2", "cl_bob2cycle", "cl_bob2smooth", "cl_bobcycle", "cl_bobfall", "cl_bobfallcycle",
        "cl_bobfallminspeed", "cl_bob_limit", "cl_bob_limit_heightcheck", "cl_bob_limit_heightcheck_dontcrosswatersurface",
        "cl_bobup", "cl_bob_velocity_limit",
        "cl_bobmodel", "cl_bobmodel_classic", "cl_bobmodel_forward", "cl_bobmodel_side", "cl_bobmodel_speed", "cl_bobmodel_up",
        "cl_followmodel", "cl_followmodel_side_highpass", "cl_followmodel_side_limit", "cl_followmodel_side_lowpass",
        "cl_followmodel_side_speed", "cl_followmodel_up_highpass", "cl_followmodel_up_limit", "cl_followmodel_up_lowpass",
        "cl_followmodel_up_speed", "cl_followmodel_velocity_absolute",
        "cl_leanmodel", "cl_leanmodel_side_highpass", "cl_leanmodel_side_limit", "cl_leanmodel_side_lowpass",
        "cl_leanmodel_side_speed", "cl_leanmodel_up_highpass", "cl_leanmodel_up_limit", "cl_leanmodel_up_lowpass",
        "cl_leanmodel_up_speed",
        "cl_rollangle", "cl_rollspeed", "cl_rollkillspeed", "v_kickpitch", "v_kickroll", "v_kicktime", "v_idlescale",
        "v_deathtilt", "v_deathtiltangle",
        "cl_eventchase_death", "cl_eventchase_distance", "cl_eventchase_frozen", "cl_eventchase_speed",
        "cl_zoomfactor", "cl_zoomspeed", "cl_velocityzoom_enabled", "cl_velocityzoom_factor", "cl_velocityzoom_speed",
        "cl_velocityzoom_time", "cl_velocityzoom_type",
        "r_drawviewmodel", "cl_viewmodel_scale",
    };

    /// <summary>
    /// [T65 hardening] The camera and director tunables a capture's camera reads: every <c>cl_actioncam_*</c> cvar (the
    /// action camera, and a camera script's <c>action</c> shots), the follow director's re-acquire grace, the view's
    /// field of view and the chase offsets. A replay previews with the values of the session the user is in; a render
    /// child is a fresh process that reads only the saved config, so an unsaved change (or a cvar that is never saved,
    /// like <c>cl_camera_follow_grace</c>) would frame the movie differently from the preview. The session that starts
    /// the capture therefore pins its current values on the runner's command line (<see cref="CameraTunablePins"/>,
    /// <see cref="RunnerArgs"/>), and <see cref="Passthrough"/> carries them on to every render child. The view
    /// settings that frame a followed player's view (<see cref="ViewTunables"/>) travel the same way.
    /// </summary>
    public static IReadOnlyList<string> CameraTunables { get; } = BuildCameraTunables();

    private static string[] BuildCameraTunables()
    {
        var names = new SortedSet<string>(StringComparer.Ordinal)
        {
            "cl_camera_follow_grace", "fov", "chase_back", "chase_up", "chase_front", "chase_overhead", "chase_pitchangle",
        };
        foreach (Camera.ActionCamSettings.CvarInfo cvar in Camera.ActionCamSettings.Cvars)
            names.Add(cvar.Name);
        foreach (string name in ViewTunables)
            names.Add(name);
        return names.ToArray();
    }

    /// <summary>The longest cvar value a camera pin carries; every tunable is a number, so anything longer is junk.</summary>
    public const int MaxPinValueLength = 32;

    /// <summary>
    /// [T65 hardening] The <c>--cvar</c> pins for <see cref="CameraTunables"/> from <paramref name="lookup"/> (the starting
    /// session's cvar store; null = not registered there). Only finite numbers travel: a tunable the session does not
    /// have, an empty value or anything that is not a number is left to the child's own config, so the command line
    /// can never carry an argument a cvar would not accept. In <see cref="CameraTunables"/> order.
    /// </summary>
    public static List<(string Name, string Value)> CameraTunablePins(Func<string, string?> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        var pins = new List<(string, string)>();
        foreach (string name in CameraTunables)
        {
            string? value = lookup(name)?.Trim();
            if (string.IsNullOrEmpty(value) || value.Length > MaxPinValueLength
                || !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
                continue;
            pins.Add((name, value));
        }
        return pins;
    }

    /// <summary>The parent arguments a child inherits (see the class note). <paramref name="cameraPins"/> ([T65
    /// hardening], <see cref="CameraTunablePins"/>) replace any <c>--cvar</c> or <c>+set</c>/<c>+seta</c> of the same cvar in
    /// <paramref name="parentArgs"/> (a <c>+set</c> runs after boot and would undo a <c>--cvar</c> pin) and are appended as
    /// <c>--cvar</c> pins.</summary>
    public static List<string> Passthrough(IReadOnlyList<string> parentArgs,
        IReadOnlyList<(string Name, string Value)>? cameraPins = null)
    {
        var pinned = new HashSet<string>(StringComparer.Ordinal);
        if (cameraPins is not null)
            foreach ((string name, _) in cameraPins)
                pinned.Add(name);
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
                if (pinned.Contains(parentArgs[i + 1]))
                {
                    i += 2; // superseded by the camera pin below
                    continue;
                }
                kept.Add(a);
                kept.Add(parentArgs[++i]);
                kept.Add(parentArgs[++i]);
            }
            else if (a == "--legacy-menu")
            {
                // [T75] a flag with no value: the child must not boot Xonotic's menu over the recording
            }
            else if (a.Length > 1 && a[0] == '+')
            {
                // A +command and its arguments, up to the next +command or --flag (Shell.RunBootCommands' rule).
                // Only +set/+seta of a cvar the child does not pin itself travel; the rest is dropped (class note).
                var command = new List<string> { a };
                while (i + 1 < parentArgs.Count && parentArgs[i + 1].Length > 0 && parentArgs[i + 1][0] != '+'
                       && !parentArgs[i + 1].StartsWith("--", StringComparison.Ordinal))
                    command.Add(parentArgs[++i]);
                if (a is "+set" or "+seta" && command.Count >= 3 && !IsPinned(command[1]) && !pinned.Contains(command[1]))
                    kept.AddRange(command);
            }
            else if (CaptureCommandLine.TakesValue(a) || a is "--playdemo" or "--port" or "--write-movie" or "--fixed-fps"
                         or "--resolution" or "--quit-after-seconds" or "--screenshot" or "--screenshot-frames" or "--path"
                         or "--connect" or "--map" or "--gametype" or "--bots"
                         // [T75] The parent's own legacy session: a render child plays its one demo, nothing else.
                         or "--legacy-demo" or "--legacy-connect" or "--legacy-map" or "--legacy-gametype" or "--legacy-bots")
            {
                i++; // drop the flag and its value
            }
        }
        if (cameraPins is not null)
            foreach ((string name, string value) in cameraPins)
            {
                kept.Add("--cvar");
                kept.Add(name);
                kept.Add(value);
            }
        return kept;
    }

    private static bool IsPinned(string cvar)
        => cvar is "vid_fullscreen" or "vid_width" or "vid_height" or "vid_vsync" or "cl_maxfps" or "cl_frame_governor"
           || Array.IndexOf(OverlayCvars, cvar) >= 0;

    /// <summary>
    /// A render child: Godot's movie and window options, then the passthrough, cvar pins, demo and job.
    /// [T75] A DarkPlaces recording (<see cref="IsLegacyDemo"/>)
    /// goes as <c>--legacy-demo</c> instead: the child plays it in legacy compatibility mode, which needs the Xonotic data
    /// (the parent's <c>--legacy-data</c>, which travels, or the saved <c>legacy_xonotic_data</c> cvar). <paramref name="projectPath"/> is null for an exported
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
        a.Add("--write-movie");
        a.Add(rawAviPath);
        // --fixed-fps sets the movie writer's rate (Godot otherwise reads editor/movie_writer/fps) and the fixed
        // process delta: the same number, so one frame of the file is one fixed step of the game.
        a.Add("--fixed-fps");
        a.Add(fps.ToString(CultureInfo.InvariantCulture));
        if (!size.IsWindowSize)
        {
            // Godot consumes --resolution itself. Main's constructor also needs the size for the
            // movie writer, which uses project settings rather than the actual window dimensions.
            string dimensions = size.ToString();
            a.Add("--resolution");
            a.Add(dimensions);
            a.Add("--capture-size");
            a.Add(dimensions);
        }
        a.AddRange(Passthrough(parentArgs));
        foreach (var (name, value) in ChildCvarPins(size))
        {
            a.Add("--cvar");
            a.Add(name);
            a.Add(value);
        }
        a.Add(IsLegacyDemo(demo) ? "--legacy-demo" : "--playdemo");
        a.Add(demo);
        a.Add(CaptureCommandLine.FlagJob);
        a.Add(jobPath);
        return a;
    }

    /// <summary>[T75] A DarkPlaces recording (<c>.dem</c>), played by the legacy client rather than the native replay.</summary>
    public static bool IsLegacyDemo(string demo) => demo.EndsWith(".dem", StringComparison.OrdinalIgnoreCase);

    /// <summary>A headless capture runner over a job file (what the console's <c>capture run</c> starts).
    /// <paramref name="cameraPins"/>: the starting session's camera tunables (<see cref="CameraTunablePins"/>); the runner
    /// passes them to every render child through <see cref="Passthrough"/>.</summary>
    public static List<string> RunnerArgs(IReadOnlyList<string> parentArgs, string? projectPath, string jobsPath,
        IReadOnlyList<(string Name, string Value)>? cameraPins = null)
    {
        var a = new List<string>();
        if (!string.IsNullOrEmpty(projectPath))
        {
            a.Add("--path");
            a.Add(projectPath);
        }
        a.Add("--headless");
        a.AddRange(Passthrough(parentArgs, cameraPins));
        a.Add(CaptureCommandLine.FlagBatch);
        a.Add(jobsPath);
        return a;
    }

    internal static readonly StringComparer OutputComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static string OutputPath(string output, CaptureFormat format)
        => Path.GetFullPath(CaptureFormats.FromPath(output) is null ? output + CaptureFormats.Extension(format) : output);

    internal static string? CheckOutputs(IReadOnlyList<CaptureJob> jobs, out HashSet<string> outputs)
    {
        outputs = new HashSet<string>(jobs.Count, OutputComparer);
        foreach (CaptureJob job in jobs)
        {
            string final = job.FinalPath;
            if (!outputs.Add(final))
                return $"duplicate capture output '{final}'";
        }
        return null;
    }

    /// <summary>Keep each render's working files private, even across retries and same-stem outputs.
    /// Only a completed clip is moved into place, on the same filesystem.</summary>
    public static CaptureFiles FilesFor(string output, CaptureFormat format)
    {
        string final = OutputPath(output, format);
        // The requested filename may already use the filesystem's entire component length limit.
        string stem = Path.Combine(Path.GetDirectoryName(final)!, Guid.NewGuid().ToString("N"));
        return new CaptureFiles(
            Final: final,
            RawAvi: stem + ".capture-raw.avi",
            ClipAvi: stem + ".capture-clip.avi",
            Job: stem + ".capture-job.json",
            Result: stem + ".capture-result.json");
    }
}

/// <summary>[T65] The paths of one clip (<see cref="CaptureLaunch.FilesFor"/>).</summary>
public readonly record struct CaptureFiles(string Final, string RawAvi, string ClipAvi, string Job, string Result)
{
    public string Hashes => Final + ".frames.txt";
}
