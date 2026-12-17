namespace Vx.Commands;

/// <summary>
/// Persistent local selection of safe or separate rendering. Godot 4.6.3 can crash on Linux at exit
/// with a separate render thread (godotengine/godot#126350). Linux uses the platform-specific default
/// of safe while other systems still pipeline drawing. Changing rendering does not change sv_threaded.
///
/// A Godot feature override takes priority over the generic key even when the generic key loads later
/// (project_settings.cpp:410). On Linux overwrite the same feature key as project.godot.
///
/// <para><b>Why override.cfg and not project.godot.</b> Three properties, all of which were checked against
/// the pinned 4.6.3 source rather than assumed:</para>
/// <list type="number">
///   <item><b>It is read early enough.</b> <c>ProjectSettings::_setup</c> loads <c>override.cfg</c>
///         (project_settings.cpp:749-750 for a PCK-carrying binary, :773 for a project directory) and that
///         runs at main.cpp:2056 — well before main.cpp:2722 reads <c>thread_model</c>.</item>
///   <item><b>It cannot leak into an export.</b> main.cpp:2056 passes <c>p_ignore_override = editor</c>, and
///         <c>--export-release</c> sets <c>editor = true</c> at parse time (main.cpp:1637-1640) — i.e.
///         BEFORE that setup call. The exporter's <c>save_custom</c> therefore serialises ProjectSettings
///         that never saw this file. A clone with the override on still produces a stock export.</item>
///   <item><b>It leaves git clean.</b> The tracked <c>project.godot</c> is untouched, so the setting cannot
///         ride along in an unrelated commit — which is the failure mode of "just edit the file".</item>
/// </list>
///
/// <para><b>Why it is written in more than one place.</b> Godot resolves <c>override.cfg</c> relative to
/// whatever is running, and this repo has two of those: <c>vx run debug</c> is the engine on the project
/// directory (<c>res://</c> = the repo root), while <c>vx run</c> is an exported binary with an embedded PCK
/// (<c>exec_path.get_base_dir()</c> = <c>dist/&lt;preset&gt;/</c>). Writing one and not the other produces
/// the worst possible outcome — a switch that works for whichever half you did not test.</para>
///
/// <para>The file is edited as a MARKED BLOCK rather than owned outright, and an override.cfg carrying
/// anything vx did not write is refused rather than rewritten: this is a file a person may reasonably have
/// their own reasons to keep, and clobbering it to toggle one key would be a poor trade.</para>
/// </summary>
internal static class RenderThread
{
    private const string Key = "driver/threads/thread_model";
    private const string Begin = "; >>> vx: render thread";
    private const string LegacyBegin = "; >>> vx: managed block — ./vx build --render-thread removes it";
    private const string End = "; <<< vx";

    /// <summary>What a single override.cfg location currently says.</summary>
    internal sealed record Site(string Path, string Label, bool Exists, bool Linux, bool? Choice)
    {
        internal string Setting => Linux ? Key + ".linux" : Key;
        internal bool Separate => Choice ?? DefaultSeparate;
        internal bool DefaultSeparate => !Linux;
        internal bool NonDefault => Separate != DefaultSeparate;
        internal string Mode => Separate ? "separate" : "safe";
    }

    /// <summary>
    /// Every place Godot would look, for the ways this repo starts the game. Only locations whose artifact
    /// exists are returned: seeding <c>dist/</c> for a preset nobody has exported would leave a stray file
    /// that outlives the reason for it.
    /// </summary>
    internal static List<Site> Sites()
    {
        var sites = new List<Site> { Read(Env.RepoRoot, "project (vx run debug)", OperatingSystem.IsLinux()) };

        foreach ((string preset, string outRel) in Wrappers.AllPresets)
        {
            string artifact = Path.Combine(Env.RepoRoot, outRel.Replace('/', Path.DirectorySeparatorChar));
            // macOS exports a .app BUNDLE and the executable lives inside it, so the directory Godot derives
            // from exec_path is Contents/MacOS — not the bundle root, which is what a glob over dist/ would
            // have picked.
            string dir = Directory.Exists(artifact) && artifact.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(artifact, "Contents", "MacOS")
                : Path.GetDirectoryName(artifact)!;
            if (File.Exists(artifact) || Directory.Exists(artifact))
                sites.Add(Read(dir, $"export ({preset})", preset.StartsWith("linux-", StringComparison.Ordinal)));
        }
        return sites;
    }

    private static Site Read(string dir, string label, bool linux)
    {
        string path = Path.Combine(dir, "override.cfg");
        bool exists = File.Exists(path);
        var site = new Site(path, label, exists, linux, null);
        if (!exists) return site;

        bool rendering = false;
        bool? mode = null;
        foreach (var raw in File.ReadLines(path))
        {
            string line = raw.Split(';', 2)[0].Trim();
            if (line.StartsWith('[')) rendering = line == "[rendering]";
            if (!rendering) continue;
            var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2) continue;
            if (parts[0] == site.Setting && parts[1] is "1" or "2") mode = parts[1] == "2";
            // vx previously wrote only the generic =1. Keep syncing that opt-out on old clones.
            if (linux && mode is null && parts[0] == Key && parts[1] == "1") mode = false;
        }
        return site with { Choice = mode };
    }

    internal static string Description(Site site) => site.Mode +
        (site.Choice != null ? " (override.cfg)" : site.Linux ? " (Linux 4.6.3 fallback)" : " (project default)") +
        (site.Linux && site.Separate ? " — this engine can crash during shutdown" : "");

    internal static string? LaunchMode(string[] args)
    {
        int index = Array.IndexOf(args, "--render-thread");
        return index >= 0 && index + 1 < args.Length && args[index + 1] is "safe" or "separate"
            ? args[index + 1] : null;
    }

    internal static void Announce(string directory, string[] args)
    {
        string mode = LaunchMode(args) is { } oneShot ? oneShot + " (this launch only)"
            : Description(Read(directory, "", OperatingSystem.IsLinux()));
        Console.WriteLine($"→ render thread: {mode}");
    }

    /// <summary>Apply an explicit choice without editing the project's defaults.</summary>
    internal static int Apply(bool separate)
    {
        int failures = 0;
        var changed = new List<string>();

        foreach (Site site in Sites())
        {
            switch (Write(site, separate))
            {
                case Result.Changed: changed.Add(site.Label); break;
                case Result.Refused: failures++; break;
            }
        }

        if (failures > 0)
            return 1;

        string where = changed.Count == 0 ? "unchanged" : string.Join(", ", changed);
        Console.WriteLine($"→ render thread: {Description(Sites()[0])} — {where}");
        return 0;
    }

    /// <summary>
    /// Re-assert the current project state across every site. Called after an export, so a freshly written
    /// <c>dist/</c> inherits the switch instead of silently coming back with the render thread on.
    /// </summary>
    internal static void Sync()
    {
        var sites = Sites();
        if (sites[0].Choice is not { } separate) return;
        foreach (Site site in sites.Skip(1))
            if (site.Separate != separate)
                Write(site, separate);
    }

    private enum Result { Unchanged, Changed, Refused }

    private static Result Write(Site site, bool separate)
    {
        string[] lines = site.Exists ? File.ReadAllLines(site.Path) : [];
        int begin = Array.FindIndex(lines, l => l == Begin || l == LegacyBegin);
        int end = begin < 0 ? -1 : Array.FindIndex(lines, begin, l => l.StartsWith(End, StringComparison.Ordinal));

        // Someone else's file. Refusing beats merging: a stray `[rendering]` header appended below their
        // unsectioned keys would silently re-home them, and this is not vx's file to gamble with.
        if ((begin >= 0 && end < begin) ||
            (begin < 0 && lines.Any(l => l.Trim() is { Length: > 0 } t && !t.StartsWith(';'))))
        {
            Console.Error.WriteLine($"vx: cannot safely edit {site.Path} — leaving it alone.");
            Console.Error.WriteLine($"    Under [rendering], set {site.Setting}={(separate ? 2 : 1)}.");
            return Result.Refused;
        }

        var kept = new List<string>(lines);
        if (begin >= 0)
            kept.RemoveRange(begin, end + 1 - begin);

        if (!separate || site.Linux)
        {
            // APPENDED, always. `[rendering]` is section-scoped to everything that follows it, so a block
            // inserted anywhere but the end would capture whatever came after. (project.godot carries the
            // same warning: writing the key under the wrong section resolved it to `rendering/rendering/…`
            // and did nothing at all, which cost a wrong conclusion once already.)
            if (kept.Count > 0 && kept[^1].Trim().Length > 0) kept.Add("");
            kept.Add(Begin);
            kept.Add("; Local rendering choice from vx. Ignored by --export-release.");
            kept.Add("[rendering]");
            kept.Add($"{site.Setting}={(separate ? 2 : 1)}");
            kept.Add(End);
        }

        bool wantFile = kept.Any(l => l.Trim().Length > 0);
        bool same = site.Exists == wantFile && (!wantFile || lines.SequenceEqual(kept));
        if (same) return Result.Unchanged;

        if (!wantFile)
        {
            File.Delete(site.Path);
            return Result.Changed;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(site.Path)!);
        File.WriteAllLines(site.Path, kept);
        return Result.Changed;
    }
}
