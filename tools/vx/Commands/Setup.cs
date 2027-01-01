using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Vx.Commands;

/// <summary>
/// <c>vx setup</c> — bring a clone to a runnable state. "<see cref="Doctor"/>, plus act on what it found."
///
/// <para><b>Install policy, which is the part worth getting right.</b> Installing software is the most
/// invasive thing a setup script does and where these tools usually earn their reputation. So: nothing
/// happens without an explicit yes (<c>--yes</c>, or an interactive confirmation — never a default), and
/// everything vx installs on its own authority goes into <c>.godot-bin/</c> INSIDE the clone rather than
/// system-wide, so uninstalling is <c>rm -rf</c> and two clones can pin two engine versions. Every action
/// prints the command it is really running.</para>
///
/// <para><b>System packages are opt-in twice</b> (<c>--install-deps</c>, 2026-08-03). The rule used to be
/// that vx never ran a package manager at all — it printed <c>"apt/dnf/pacman install python3"</c> and left
/// the rest to you. That held up badly the first time someone outside the usual three distros tried it: on a
/// Gentoo derivative the right answer is <c>emerge dev-lang/python</c>, which that string does not contain
/// and does not hint at. So the line moved, but only by one step:</para>
/// <list type="bullet">
///   <item><b>By default, still nothing.</b> The exact command for the DETECTED manager is printed and the
///         machine is untouched — strictly better advice than before, same blast radius.</item>
///   <item><b><c>--install-deps</c> adds them to the plan</b>, where they are listed with the literal
///         command line and then gated on the same confirmation as everything else. Two deliberate acts:
///         asking for the flag, and confirming the plan.</item>
///   <item><b>sudo is run, not printed</b> — but only along that path, only with stdio attached so the
///         password prompt is the real one, and only after the command has been shown. It is never wrapped:
///         when a package manager fails, the person needs to see what actually ran.</item>
/// </list>
/// <para>The <c>ci</c> and <c>launcher</c> profiles refuse system installs outright. Both run unattended, a
/// sudo prompt there is a hang rather than a question, and neither should be reshaping a host it does not
/// own. Package-name and manager detection live in <see cref="Packages"/>.</para>
/// </summary>
internal static class Setup
{
    /// <param name="CheckSystemDeps">
    /// Whether host toolchain dependencies (<c>dotnet</c>, <c>python3</c>, <c>git</c>, <c>curl</c>,
    /// <c>unzip</c>) are audited as manual prerequisites. False for editor-only setups (<c>launcher</c>
    /// profile or <c>--editor-only</c>) so an unattended editor install succeeds whenever the pinned Godot
    /// editor is installed or already available without failing on unrelated host tools that <c>vx</c> does
    /// not need.
    /// </param>
    /// <param name="MaySystemInstall">
    /// Whether <c>--install-deps</c> is honoured at all. False for the two unattended profiles: reshaping a
    /// host you were merely invoked on is not the same permission as setting up the clone you were pointed at.
    /// </param>
    internal sealed record Profile(
        string Name,
        string Blurb,
        bool Godot,
        bool Maps,
        bool Templates,
        bool CheckSystemDeps,
        bool MayPrompt,
        bool MaySystemInstall);

    internal static readonly Profile[] Profiles =
    [
        new("play",     "run the game: engine + maps",                         true,  true,  true,  true,  true,  true),
        new("dev",      "develop: engine + maps + export templates",           true,  true,  true,  true,  true,  true),
        new("server",   "dedicated server: maps only, no editor",              false, true,  true,  true,  true,  true),
        new("ci",       "non-interactive; installs nothing it is not told to", true,  true,  true,  true,  false, false),
        // Editor-only: VortexLauncher's SourceProvider invokes `vx setup --profile launcher --yes` solely to
        // auto-install a missing pinned Godot editor into .godot-bin/. SourceProvider already fetches only
        // the host platform's export template (`vx engine --only <host-platform>`) and conditionally fetches
        // compiled maps (`vx maps`, honouring the user's "Include compiled maps" / --skip-maps toggle).
        // Downloading all 4 export templates and ~700 MB of maps here wasted bandwidth and bypassed
        // --skip-maps. CheckSystemDeps is also false so unattended launcher runs succeed whenever the pinned
        // Godot editor is installed or already available (e.g. godot-mono on PATH) without failing on
        // unrelated manual items like curl/unzip. MayPrompt/MaySystemInstall stay false.
        new("launcher", "invoked by VortexLauncher; pinned Godot editor only", true,  false, false, false, false, false),
    ];

    internal enum PlanStepKind
    {
        InstallSystemDeps,
        InstallGodot,
        FetchMaps,
        FetchTemplates,
    }

    internal sealed record PlanStep(PlanStepKind Kind, string What, Func<int> Act);

    internal sealed record SetupPlan(
        Profile EffectiveProfile,
        IReadOnlyList<PlanStep> Steps,
        IReadOnlyList<string> ManualItems)
    {
        internal int EmptyPlanExitCode => ManualItems.Count > 0 ? 1 : 0;
    }

    internal const string MacOsDittoPath = "/usr/bin/ditto";

    internal readonly record struct ArchiveExtractResult(bool Ok, string? ErrorMessage)
    {
        internal static ArchiveExtractResult Success => new(true, null);
        internal static ArchiveExtractResult Fail(string message) => new(false, message);
    }

    /// <summary>System dependencies vx knows how to name, in the order a fresh clone needs them.</summary>
    private static readonly (string Dep, Func<bool> Missing, string Fallback)[] SystemDeps =
    [
        ("python3", () => Env.FindPython() is null,
            "install Python 3 — https://www.python.org/downloads/ (tick 'Add to PATH')"),
        ("git", () => Env.Which("git") is null, "install git — https://git-scm.com/downloads"),
        ("curl", () => Env.Which("curl") is null, "install curl"),
        ("unzip", () => Env.Which("unzip") is null, "install unzip"),
    ];

    internal static int Run(string[] args, bool json)
    {
        if (args.Any(static a => a is "--help" or "-h"))
        {
            PrintUsage();
            return 0;
        }

        bool yes = args.Contains("--yes") || args.Contains("-y");
        bool dryRun = args.Contains("--dry-run");
        bool installDeps = args.Contains("--install-deps");
        bool editorOnly = args.Contains("--editor-only");
        string? profileName = ValueOf(args, "--profile");

        // Interactive only when there is a human AND no profile was named. A profile is the non-interactive
        // contract that CI and the launcher use, so passing one must never open a prompt.
        bool interactive = profileName is null && !yes && !Console.IsInputRedirected && !Console.IsOutputRedirected;

        Profile profile;
        if (profileName is not null)
        {
            Profile? p = FindProfile(profileName);
            if (p is null)
            {
                Console.Error.WriteLine($"vx setup: unknown profile '{profileName}'");
                Console.Error.WriteLine($"          available: {string.Join(", ", Profiles.Select(x => x.Name))}");
                return 2;
            }
            profile = p;
        }
        else if (interactive && !editorOnly)
        {
            profile = AskProfile();
        }
        else
        {
            profile = Profiles.First(x => x.Name == "dev");
            if (!editorOnly)
                Console.WriteLine("vx setup: no --profile and not a terminal — assuming 'dev'.");
        }

        Profile effectiveProfile = editorOnly ? ApplyEditorOnly(profile) : profile;

        Console.WriteLine();
        Console.WriteLine($"vx setup — profile '{effectiveProfile.Name}' ({effectiveProfile.Blurb})");
        Console.WriteLine();

        // ---- plan ------------------------------------------------------------------------------------
        bool dotnetPresent = !effectiveProfile.CheckSystemDeps || Env.Which("dotnet") is not null;
        string[] missingDeps = effectiveProfile.CheckSystemDeps
            ? SystemDeps.Where(d => d.Missing()).Select(d => d.Dep).ToArray()
            : [];
        string? existingGodot = effectiveProfile.Godot ? Env.FindGodot() : null;
        bool mapsIncomplete = effectiveProfile.Maps && MapsIncomplete();
        bool templatesPresent = !effectiveProfile.Templates || TemplatesPresent();
        PackageManager? detectedPkg = effectiveProfile.CheckSystemDeps ? Packages.Detected : null;

        SetupPlan setupPlan = BuildPlan(
            profile,
            editorOnly,
            installDeps,
            dotnetPresent,
            missingDeps,
            godotPresent: existingGodot is not null,
            mapsIncomplete,
            templatesPresent,
            GodotVersion(),
            detectedPkg);

        if (setupPlan.ManualItems.Count > 0)
        {
            Console.WriteLine(detectedPkg is null
                ? "These are yours to install — no package manager vx recognises is on PATH:"
                : $"These are yours to install ({detectedPkg.Id} detected):");
            foreach (string m in setupPlan.ManualItems) Console.WriteLine($"  • {m}");
            Console.WriteLine();
        }

        if (setupPlan.Steps.Count == 0)
        {
            if (setupPlan.ManualItems.Count > 0)
                Console.WriteLine("Nothing else for vx to do until the above are installed.");
            else if (!effectiveProfile.Maps && !effectiveProfile.Templates && existingGodot is not null)
                Console.WriteLine($"Nothing to do — Godot editor already available at {existingGodot}.");
            else
                Console.WriteLine("Nothing to do — this clone is already set up. (`./vx doctor` for detail.)");
            return setupPlan.EmptyPlanExitCode;
        }

        Console.WriteLine("Plan:");
        for (int i = 0; i < setupPlan.Steps.Count; i++) Console.WriteLine($"  {i + 1}. {setupPlan.Steps[i].What}");
        Console.WriteLine();

        if (dryRun)
        {
            Console.WriteLine("--dry-run: nothing was changed.");
            return 0;
        }

        if (!yes)
        {
            if (!effectiveProfile.MayPrompt || !interactive)
            {
                // Refusing is the right answer, not proceeding. A setup that installs without consent
                // because it could not find a terminal is exactly the behaviour this policy exists to stop.
                Console.Error.WriteLine("vx setup: no confirmation possible here (not a terminal). Re-run with --yes to proceed,");
                Console.Error.WriteLine("          or --dry-run to see the plan without doing anything.");
                return 1;
            }
            Console.Write($"Proceed with {setupPlan.Steps.Count} action(s)? [y/N] ");
            string? answer = Console.ReadLine();
            if (answer is null || !answer.Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Nothing was changed.");
                return 0;
            }
            Console.WriteLine();
        }

        foreach (PlanStep step in setupPlan.Steps)
        {
            Console.WriteLine($"→ {step.What}");
            int rc = step.Act();
            if (rc != 0)
            {
                Console.Error.WriteLine($"vx setup: step failed ({rc}) — stopping. Fix it and re-run; setup is resumable.");
                return rc;
            }
            Console.WriteLine();
        }

        Console.WriteLine("Setup complete. `./vx doctor` to confirm.");
        return 0;
    }

    internal static Profile? FindProfile(string name)
        => Profiles.FirstOrDefault(x => x.Name == name);

    internal static Profile ApplyEditorOnly(Profile profile)
        => profile with
        {
            Blurb = profile.Name == "launcher"
                ? profile.Blurb
                : "editor only: pinned Godot editor into .godot-bin/",
            Godot = true,
            Maps = false,
            Templates = false,
            CheckSystemDeps = false,
        };

    internal static SetupPlan BuildPlan(
        Profile profile,
        bool editorOnly,
        bool installDeps,
        bool dotnetPresent,
        IReadOnlyList<string> missingSystemDeps,
        bool godotPresent,
        bool mapsIncomplete,
        bool templatesPresent,
        string godotVersion,
        PackageManager? detectedPackageManager = null,
        Func<string, string?>? packageNameFor = null,
        Func<string, string>? depAdvice = null,
        Func<IReadOnlyCollection<string>, int>? installSystemDepsAction = null,
        Func<int>? installGodotAction = null,
        Func<int>? fetchMapsAction = null,
        Func<int>? fetchTemplatesAction = null)
    {
        Profile effective = editorOnly ? ApplyEditorOnly(profile) : profile;
        var steps = new List<PlanStep>();
        var manual = new List<string>();

        if (effective.CheckSystemDeps)
        {
            if (!dotnetPresent)
                manual.Add("install the .NET SDK 10.0.100 or newer — https://dotnet.microsoft.com/download");

            if (missingSystemDeps.Count > 0)
            {
                bool canInstall = installDeps && effective.MaySystemInstall && detectedPackageManager is not null;
                Func<string, string?> nameFor = packageNameFor ?? Packages.NameFor;
                Func<string, string> adviceFor = depAdvice ?? (d => Packages.Advice(d, Fallback(d)));

                if (canInstall)
                {
                    // Named in the plan line with the LITERAL command, because "install 2 packages" is not
                    // something anyone can meaningfully consent to and this is the one step that touches the
                    // machine rather than the clone.
                    string[] known = missingSystemDeps.Where(d => nameFor(d) is not null).ToArray();
                    if (known.Length > 0)
                    {
                        Func<IReadOnlyCollection<string>, int> doInstall = installSystemDepsAction ?? Packages.Install;
                        steps.Add(new PlanStep(
                            PlanStepKind.InstallSystemDeps,
                            detectedPackageManager!.InstallCommand(known.Select(d => nameFor(d)!)),
                            () => doInstall(known)));
                    }
                    foreach (string d in missingSystemDeps.Except(known))
                        manual.Add(adviceFor(d));
                }
                else
                {
                    foreach (string d in missingSystemDeps)
                        manual.Add(adviceFor(d));

                    if (installDeps && !effective.MaySystemInstall)
                        manual.Add($"(--install-deps is ignored for the '{effective.Name}' profile — it runs unattended)");
                    else if (installDeps && detectedPackageManager is null)
                        manual.Add("(--install-deps found no supported package manager on PATH)");
                    else if (detectedPackageManager is not null)
                        manual.Add($"...or re-run with --install-deps to have vx run {detectedPackageManager.Id} for you");
                }
            }
        }

        if (effective.Godot && !godotPresent)
            steps.Add(new PlanStep(
                PlanStepKind.InstallGodot,
                $"install Godot {godotVersion} (mono) into .godot-bin/",
                installGodotAction ?? InstallGodot));

        if (effective.Maps && mapsIncomplete)
            steps.Add(new PlanStep(
                PlanStepKind.FetchMaps,
                "fetch the map packs pinned by data/maps.lock.json",
                fetchMapsAction ?? (() => Maps.Run([], json: false))));

        if (effective.Templates && !templatesPresent)
            steps.Add(new PlanStep(
                PlanStepKind.FetchTemplates,
                "fetch the export templates pinned by engine.lock.json",
                fetchTemplatesAction ?? (() => Engine.Run([], json: false))));

        return new SetupPlan(effective, steps, manual);
    }

    internal static void PrintUsage(TextWriter? w = null)
    {
        w ??= Console.Out;
        w.WriteLine("""
            vx setup — bring this clone to a runnable state

            Usage:
              ./vx setup [options]

            Options:
              --profile <name>  Select a setup profile (non-interactive):
                                  play      run the game: engine + maps
                                  dev       develop: engine + maps + export templates
                                  server    dedicated server: maps only, no editor
                                  ci        non-interactive; installs nothing it is not told to
                                  launcher  invoked by VortexLauncher; pinned Godot editor only
              --editor-only     Install only the pinned Godot editor into .godot-bin/
                                (skips maps, export templates, and system dependency checks,
                                regardless of profile).
              -y, --yes         Proceed without interactive confirmation.
              --dry-run         Print the plan and change nothing.
              --install-deps    Let vx run the detected system package manager for missing
                                dependencies (ignored for unattended profiles: ci, launcher).
              -h, --help        Show this message.
            """);
    }

    // ---------------------------------------------------------------------------------------------------

    private static Profile AskProfile()
    {
        Console.WriteLine();
        Console.WriteLine("What are you setting this clone up for?");
        for (int i = 0; i < Profiles.Length; i++)
            Console.WriteLine($"  {i + 1}. {Profiles[i].Name,-9} {Profiles[i].Blurb}");
        Console.Write($"Choice [1-{Profiles.Length}, default 2=dev]: ");
        string? line = Console.ReadLine();
        return int.TryParse(line?.Trim(), out int n) && n >= 1 && n <= Profiles.Length
            ? Profiles[n - 1]
            : Profiles.First(x => x.Name == "dev");
    }

    internal static string? ValueOf(string[] args, string flag)
    {
        int i = Array.IndexOf(args, flag);
        if (i >= 0 && i + 1 < args.Length) return args[i + 1];
        string prefix = flag + "=";
        foreach (string a in args)
            if (a.StartsWith(prefix, StringComparison.Ordinal))
                return a[prefix.Length..];
        return null;
    }

    /// <summary>
    /// What to say about <paramref name="dep"/> when no package manager can name it. Apple's python3 is the
    /// one case where the answer is not a package at all but a Command Line Tools install.
    /// </summary>
    private static string Fallback(string dep)
        => dep == "python3" && Env.IsMacOS
            ? "xcode-select --install    (provides python3)"
            : SystemDeps.First(d => d.Dep == dep).Fallback;

    private static JsonNode GodotLock()
    {
        string p = Path.Combine(Env.RepoRoot, "tools", "godot.lock.json");
        if (!File.Exists(p)) throw new FileNotFoundException($"missing {p}");
        return JsonNode.Parse(File.ReadAllText(p))!;
    }

    private static string GodotVersion()
    {
        try { return GodotLock()["engine"]!["version"]!.GetValue<string>(); }
        catch { return "4.6.3"; }
    }

    /// <summary>Internal, not private: <see cref="Preflight"/> asks the same question before a launch,
    /// and two implementations of "are the maps installed" would eventually disagree.</summary>
    internal static bool MapsIncomplete()
    {
        string lockPath = Path.Combine(Env.RepoRoot, "data", "maps.lock.json");
        string dir = Path.Combine(Env.RepoRoot, "data", "maps");
        if (!File.Exists(lockPath)) return false;
        try
        {
            var manifest = JsonNode.Parse(File.ReadAllText(lockPath))!;
            if (manifest["runtime_models"] is JsonObject models)
                foreach (var map in models)
                    foreach (var file in map.Value!.AsObject())
                        if (!File.Exists(Path.Combine(dir, file.Key))) return true;
            int pinned = manifest["packs"]!.AsObject().Count;
            int have = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.pk3").Length : 0;
            return have < pinned;
        }
        catch { return false; }
    }

    /// <summary>Internal for the same reason as <see cref="MapsIncomplete"/> — see there.</summary>
    internal static bool TemplatesPresent()
        => Directory.Exists(Path.Combine(Env.RepoRoot, "tools", "engine-templates"))
           && Directory.GetFiles(Path.Combine(Env.RepoRoot, "tools", "engine-templates")).Length > 0;

    /// <summary>
    /// There is no prebuilt engine for this machine — say so, say why, and say what to run instead.
    ///
    /// <para>This is not an error path in the usual sense. On ppc64le it is the EXPECTED path and the
    /// only one: upstream Godot publishes x86_64 and arm64 and nothing else, so an architecture without
    /// a pinned artifact is a fact about upstream rather than a hole in this lockfile. What would be a
    /// failure is saying "setup failed" and leaving the reader to work out that compiling the engine is
    /// both possible and supported here.</para>
    /// </summary>
    private static int NoPrebuiltEditor(string key, JsonNode plat, string[] arches)
    {
        string build = plat["build_from_source"]?.GetValue<string>()
                       ?? "tools/build-engine.sh --target editor --install";
        Console.Error.WriteLine();
        Console.Error.WriteLine($"vx setup: no prebuilt Godot editor for this machine ({key}, {Env.HostArch}).");
        Console.Error.WriteLine();
        if (arches.Length > 0 && !arches.Contains(Env.HostArch))
            Console.Error.WriteLine($"          The pinned '{key}' build is for {string.Join(", ", arches)}, "
                                    + $"and this host is {Env.HostArch}.");
        else
            Console.Error.WriteLine("          Upstream publishes no build for this architecture, so there is "
                                    + "nothing to pin.");
        Console.Error.WriteLine();
        Console.Error.WriteLine("          Build the engine instead — supported, and the whole point of the script:");
        Console.Error.WriteLine();
        Console.Error.WriteLine("              ./vx build-engine --target editor --install");
        Console.Error.WriteLine($"              (that is: {build})");
        Console.Error.WriteLine();
        Console.Error.WriteLine("          It takes hours and needs a C++ toolchain, scons and the .NET SDK.");
        Console.Error.WriteLine();
        // Installing Godot is the FIRST step in the plan and a failed step stops the rest, so the maps
        // and templates have not been fetched. Saying "everything else already ran" would be false and
        // would leave a POWER machine quietly missing its content.
        Console.Error.WriteLine("          This is setup's first step, so nothing after it ran either. Once the engine");
        Console.Error.WriteLine("          is built, re-run `./vx setup` — it skips whatever is already done. Or fetch");
        Console.Error.WriteLine("          the rest now, neither of which needs an engine:");
        Console.Error.WriteLine();
        Console.Error.WriteLine("              ./vx maps            # the map packs");
        Console.Error.WriteLine("              ./vx engine          # the export templates");
        Console.Error.WriteLine();
        Console.Error.WriteLine("          `./vx build` and `./vx test` need no engine and work now.");
        Console.Error.WriteLine();
        return 1;
    }

    /// <summary>
    /// Download, verify and unpack the pinned editor into <c>.godot-bin/</c>, normalising the layout so
    /// <c>tools/lib/find-godot.sh</c>'s probe paths hold regardless of how upstream names the archive.
    /// </summary>
    private static int InstallGodot()
    {
        JsonNode lockDoc = GodotLock();
        string os = Env.IsMacOS ? "macos" : Env.IsWindows ? "windows" : "linux";

        // An architecture-specific entry wins over the plain one, so a machine that needs a different
        // download gets it without the common case growing a suffix. macOS deliberately has no suffixed
        // entry: its asset is a universal binary that serves both arches.
        JsonNode? platforms = lockDoc["platforms"];
        string key = platforms?[$"{os}-{Env.HostArch}"] is not null ? $"{os}-{Env.HostArch}" : os;
        JsonNode? plat = platforms?[key];
        if (plat is null)
        {
            Console.Error.WriteLine($"vx setup: tools/godot.lock.json pins no '{key}' build.");
            return 1;
        }

        // The entry that matched must actually BE for this machine. Without this check a Linux host that
        // is not x86_64 silently downloaded the x86_64 zip and discovered the mismatch by running it —
        // an Exec format error, several steps away from the cause. The pinned arch list is the authority,
        // not the platform name.
        var arches = plat["arch"]?.AsArray().Select(a => a!.GetValue<string>()).ToArray() ?? [];
        bool urlMissing = plat["url"] is null;
        if (urlMissing || (arches.Length > 0 && !arches.Contains(Env.HostArch)))
            return NoPrebuiltEditor(key, plat, arches);

        string url = plat["url"]!.GetValue<string>();
        string want = plat["sha256"]!.GetValue<string>();
        long size = plat["bytes"]!.GetValue<long>();
        string binDir = Path.Combine(Env.RepoRoot, ".godot-bin");
        Directory.CreateDirectory(binDir);
        string zip = Path.Combine(binDir, plat["filename"]!.GetValue<string>());

        Console.WriteLine($"   {url}");
        // The x3 is not padding. This archive is UNPACKED beside itself and the zip is only deleted once
        // extraction finishes, so the peak is the archive plus its contents; the Godot mono archives roughly
        // double when unpacked, which puts the high-water mark near three times the download.
        Console.WriteLine($"   {Env.HumanBytes(size)} to download, unpacked into .godot-bin/"
                          + (Env.SpaceNote(size * 3, binDir, headroom: 1.0) is { } note ? $"  ({note})" : ""));
        if (!(File.Exists(zip) && new FileInfo(zip).Length == size))
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            using HttpResponseMessage resp = http.Send(new HttpRequestMessage(HttpMethod.Get, url),
                HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            using Stream net = resp.Content.ReadAsStream();
            using var fs = new FileStream(zip, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            net.CopyTo(fs, 1 << 20);
        }

        string got;
        using (var fs = File.OpenRead(zip)) got = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        if (!string.Equals(got, want, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(zip);
            Console.Error.WriteLine($"vx setup: sha256 mismatch for the Godot archive");
            Console.Error.WriteLine($"          expected {want}");
            Console.Error.WriteLine($"          got      {got}");
            Console.Error.WriteLine("          refusing to install — the lockfile and the download disagree");
            return 1;
        }
        Console.WriteLine("   sha256 verified");

        string staging = Path.Combine(binDir, ".unpack");
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        ArchiveExtractResult extracted = ExtractGodotArchive(zip, staging, OperatingSystem.IsMacOS());
        if (!extracted.Ok)
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
            Console.Error.WriteLine(extracted.ErrorMessage);
            return 1;
        }
        Normalise(staging, binDir);
        Directory.Delete(staging, true);
        File.Delete(zip);

        string? found = Env.FindGodot();
        if (found is null)
        {
            Console.Error.WriteLine("vx setup: unpacked, but no engine at the expected path in .godot-bin/.");
            return 1;
        }
        Console.WriteLine($"   installed: {found}");
        if (Env.IsMacOS)
            Console.WriteLine("   note: macOS quarantines downloaded bundles — the first launch may need Gatekeeper approval.");
        return 0;
    }

    /// <summary>
    /// Unpack a downloaded Godot editor archive into <paramref name="stagingDir"/>.
    ///
    /// <para>On macOS, <see cref="ZipFile.ExtractToDirectory(string, string)"/> strips <c>.app</c> bundle
    /// symlinks and extended attributes, leaving a broken bundle. macOS therefore uses
    /// <c>/usr/bin/ditto -x -k &lt;zip&gt; &lt;dest&gt;</c> and fails loudly if <c>ditto</c> is missing or
    /// exits non-zero — never silently falling back to <see cref="ZipFile.ExtractToDirectory(string, string)"/>.</para>
    /// </summary>
    internal static ArchiveExtractResult ExtractGodotArchive(
        string zipPath,
        string stagingDir,
        bool isMacOs,
        Func<string, bool>? fileExists = null,
        Func<string, string[], (int Code, string Out, string Err)>? runProcess = null,
        Action<string, string>? extractZip = null)
    {
        if (isMacOs)
        {
            Func<string, bool> exists = fileExists ?? File.Exists;
            if (!exists(MacOsDittoPath))
            {
                return ArchiveExtractResult.Fail(
                    $"vx setup: {MacOsDittoPath} not found — cannot unpack macOS Godot .app archive '{Path.GetFileName(zipPath)}' "
                    + "without ditto (refusing to fall back to ZipFile, which strips .app symlinks and extended attributes).");
            }

            if (runProcess is null)
                Directory.CreateDirectory(stagingDir);

            string[] dittoArgs = ["-x", "-k", zipPath, stagingDir];
            (int code, string stdout, string stderr) = runProcess is not null
                ? runProcess(MacOsDittoPath, dittoArgs)
                : Env.Run(MacOsDittoPath, TimeSpan.FromMinutes(5), dittoArgs);

            if (code != 0)
            {
                string detail = !string.IsNullOrWhiteSpace(stderr) ? stderr
                    : !string.IsNullOrWhiteSpace(stdout) ? stdout
                    : "(no stderr output)";
                return ArchiveExtractResult.Fail(
                    $"vx setup: {MacOsDittoPath} -x -k failed (exit {code}) unpacking '{Path.GetFileName(zipPath)}': {detail}");
            }

            return ArchiveExtractResult.Success;
        }

        if (extractZip is not null)
            extractZip(zipPath, stagingDir);
        else
            ZipFile.ExtractToDirectory(zipPath, stagingDir);
        return ArchiveExtractResult.Success;
    }

    /// <summary>
    /// Move the unpacked payload to the fixed names find-godot.sh probes. Upstream archive layouts carry the
    /// version in every path, so without this the probe would have to change on every engine bump — and the
    /// shell and C# resolvers would both have to be edited in step, which is exactly the drift risk that
    /// having one resolution order exists to remove.
    /// </summary>
    private static void Normalise(string staging, string binDir)
    {
        if (Env.IsMacOS)
        {
            string? app = Directory.GetDirectories(staging, "*.app", SearchOption.TopDirectoryOnly).FirstOrDefault()
                          ?? Directory.GetDirectories(staging, "*.app", SearchOption.AllDirectories).FirstOrDefault()
                          ?? Directory.GetDirectories(staging).FirstOrDefault();
            if (app is null) return;
            string dest = Path.Combine(binDir, "Godot.app");
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
            Directory.Move(app, dest);
            // ditto preserves bundle symlinks, permissions, and extended attributes; ensure the main binary is executable.
            string exe = Path.Combine(dest, "Contents", "MacOS", "Godot");
            if (File.Exists(exe)) MakeExecutable(exe);
            return;
        }

        // The payload is inside a single top-level directory for the mono archives and loose at the root
        // for the plain ones. Take whichever this is.
        string[] topDirs = Directory.GetDirectories(staging);
        string root = topDirs.Length == 1 && Directory.GetFiles(staging).Length == 0 ? topDirs[0] : staging;

        // MOVE THE DIRECTORIES TOO, not only the executable.
        //
        // This loop used to walk files with SearchOption.AllDirectories and keep just the one whose name
        // matched, discarding everything else with the staging tree. That is correct for the PLAIN builds,
        // which are a lone binary, and silently wrong for the MONO ones: those ship a GodotSharp/ directory
        // of managed assemblies that has to sit beside the executable. Without it the editor still starts,
        // exits 0, and prints NOTHING — not even for --version — so every caller sees a binary that is
        // present, runnable and unidentifiable, and the failure surfaces much later as "engine unusable".
        // Measured on Ubuntu 24.04 against the pinned Godot_v4.6.3-stable_mono_linux_x86_64.zip.
        foreach (string dir in Directory.GetDirectories(root))
        {
            string dest = Path.Combine(binDir, Path.GetFileName(dir));
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
            Directory.Move(dir, dest);
        }

        foreach (string f in Directory.GetFiles(root))
        {
            string name = Path.GetFileName(f);
            // Unmatched files keep their own name rather than being dropped: the archives carry
            // LICENSE/README beside the binary, and there is no reason to be selective now that the
            // directory beside them is being kept.
            string dest = Env.IsWindows
                ? name.EndsWith("_console.exe", StringComparison.OrdinalIgnoreCase) ? "godot_console.exe"
                  : name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? "godot.exe" : name
                : name.Contains("linux", StringComparison.OrdinalIgnoreCase) ? "godot" : name;

            string target = Path.Combine(binDir, dest);
            File.Move(f, target, overwrite: true);
            // ZipFile does not preserve the Unix exec bit, so only the engine itself needs it back.
            if (!Env.IsWindows && dest == "godot") MakeExecutable(target);
        }
    }

    /// <summary>
    /// ZipFile does not carry the Unix exec bit across, so an extracted engine is not runnable until this
    /// runs — the symptom being "permission denied" from a binary that looks perfectly present.
    /// </summary>
    private static void MakeExecutable(string path)
    {
        // OperatingSystem.IsWindows() rather than Env.IsWindows: identical at runtime, but the platform-
        // compatibility analyzer can only reason about the former, and silencing CA1416 with a pragma would
        // hide the next genuinely unguarded call.
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                                 | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

}
