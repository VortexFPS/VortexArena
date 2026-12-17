using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using VortexArena.Net.Capture;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T65] Source audits for the parts of bit-identical capture that no headless test can run (video-capture.md §11.7):
/// the Godot client code itself. They read the game's source, so they fail the moment someone reintroduces what the
/// capture work removed.
/// <list type="bullet">
///   <item>Client visual code draws no unseeded random numbers (<c>Random.Shared</c>, <c>new Random()</c>,
///   <c>GD.Rand*</c>) and reads no wall clock, except on a line that says why it cannot change a frame
///   (<see cref="Annotation"/>: <c>// capture-audit: &lt;reason&gt;</c>). A new <c>GD.Randf()</c> in an impact
///   effect, or one call site reverted to <c>Random.Shared</c>, fails here even though every harness hash still
///   matches.</item>
///   <item>Every console command NetGame registers that can move the replay playhead goes through the capture
///   guard under its own name, and every <c>demo_*</c> command is either guarded or listed as harmless.</item>
/// </list>
/// [T65 hardening] The scan covers the Godot-free visual code in <c>src/</c> too (particles, audio, effects, rendering,
/// the presentation switches, the material generators, decoration), and the sources must be there: a checkout without
/// them FAILS (<see cref="RequireSources"/>) instead of passing with nothing scanned.
/// </summary>
public sealed class CaptureDeterminismAuditTests
{
    private static string GameDir => Path.Combine(TestPaths.RepoRoot, "game");
    private static string SrcDir => Path.Combine(TestPaths.RepoRoot, "src");

    /// <summary>game/ folders whose code draws or sounds a frame of a replay, or runs in the render child beside it
    /// (game/net: NetGame and its partials build the replay's visuals; the console and the mod layer draw over it).</summary>
    private static readonly string[] GameVisualDirs = { "client", "hud", "audio", "loaders", "decor", "text", "net", "modding", "console" };

    /// <summary>src/ folders of Godot-free code that decides what a frame shows or what is mixed.</summary>
    private static readonly string[] SrcVisualDirs =
    {
        "VortexArena.Engine/Particles", "VortexArena.Engine/Audio", "VortexArena.Engine/Effects", "VortexArena.Engine/Rendering",
        "VortexArena.Common/Presentation", "VortexArena.Formats/Materials", "VortexArena.Decor",
    };

    /// <summary>
    /// game/ folders deliberately NOT scanned, each with the reason. Every game/ folder is either scanned
    /// (<see cref="GameVisualDirs"/>, plus the .cs files directly in game/) or listed here
    /// (<see cref="Every_Game_Folder_Is_Scanned_Or_Listed_With_A_Reason"/>), so a new folder cannot go unaudited
    /// silently. A "not yet" entry is a known hole in the bit-identical promise, named in video-capture.md §11.7
    /// "Still open".
    /// </summary>
    private static readonly (string Path, string Why)[] NotYetAudited =
    {
        ("game/legacy", "not yet, apart from the .dem capture drive (LegacyCaptureDriveFiles, scanned): .dem capture is offered "
                        + "since T65 x T75 (2026-12-17), but the legacy presentation reads the wall clock for perf logs and also "
                        + "for visuals (the r_showtoggle phase, the read grace, the precache budget), and LegacyGame's frame clock "
                        + "is the movie's only under capture. video-capture.md 11.8 promises no bit-identical .dem frames; audit "
                        + "and annotate the presentation before it does."),
        ("game/menu", "never drawn in a render child: the child boots straight into the replay with input cut off, and no "
                      + "menu screen opens during a capture (the Demos menu's Export starts a runner, which starts the child)."),
        ("game/editor", "the map editor's HUD: an editor session is a different game mode, never a replay or a capture."),
        ("game/vmap", "the map editor's world builder and services: editor-only, never a replay or a capture."),
    };

    /// <summary>
    /// [merge seam: T65 hardening x T75] The <c>.dem</c> capture drive, scanned although game/legacy is not yet: the render
    /// child's plan step, the timeline adapter it drives, the timeline underneath (its seek and step) and the restart's
    /// level keeper. What they read decides which recording instant each clip frame shows.
    /// </summary>
    private static readonly string[] LegacyCaptureDriveFiles =
    {
        "game/legacy/LegacyGame.Capture.cs",
        "src/VortexArena.Legacy/Replay/LegacyCaptureTimeline.cs",
        "src/VortexArena.Legacy/Replay/LegacyDemoTimeline.cs",
        "src/VortexArena.Legacy/Replay/LegacyRestartWorldKeeper.cs",
    };

    /// <summary>The source folders this audit reads; missing ones fail the test rather than let it pass vacuously.</summary>
    private static void RequireSources()
    {
        Assert.True(TestPaths.RepoRoot != TestPaths.Unresolved, "the capture audit cannot find the repository root");
        var missing = GameVisualDirs.Select(d => Path.Combine(GameDir, d))
            .Concat(SrcVisualDirs.Select(d => Path.Combine(SrcDir, d)))
            .Where(d => !Directory.Exists(d))
            .Concat(LegacyCaptureDriveFiles.Select(f => Path.Combine(TestPaths.RepoRoot, f)).Where(f => !File.Exists(f)))
            .ToList();
        Assert.True(missing.Count == 0, "the capture audit's sources are missing (run the tests from a full checkout, "
                                        + "or update the audit's lists): " + string.Join(", ", missing));
    }

    /// <summary>The client's visual code: what a captured frame is drawn from.</summary>
    private static IEnumerable<string> VisualSources()
    {
        RequireSources();
        foreach (string dir in GameVisualDirs)
            foreach (string f in Directory.EnumerateFiles(Path.Combine(GameDir, dir), "*.cs", SearchOption.AllDirectories))
                yield return f;
        foreach (string f in Directory.EnumerateFiles(GameDir, "*.cs", SearchOption.TopDirectoryOnly))
            yield return f;
        foreach (string f in LegacyCaptureDriveFiles)
            yield return Path.Combine(TestPaths.RepoRoot, f);
        foreach (string dir in SrcVisualDirs)
            foreach (string f in Directory.EnumerateFiles(Path.Combine(SrcDir, dir), "*.cs", SearchOption.AllDirectories))
                if (!IsBuildOutput(f))
                    yield return f;
    }

    private static bool IsBuildOutput(string path)
    {
        string p = path.Replace('\\', '/');
        return p.Contains("/obj/", StringComparison.Ordinal) || p.Contains("/bin/", StringComparison.Ordinal);
    }

    private static readonly Regex UnseededRandom =
        new(@"Random\.Shared|new\s+(System\.)?Random\s*\(|GD\.Rand|GD\.Randomize", RegexOptions.CultureInvariant);

    private static readonly Regex WallClock =
        new(@"Time\.GetTicks(Msec|Usec)|DateTime\.(Utc)?Now|Stopwatch|Environment\.TickCount|Time\.GetUnixTime",
            RegexOptions.CultureInvariant);

    /// <summary>
    /// [T65 hardening] The reviewed exception, on the line itself (or alone on the line above it):
    /// <c>// capture-audit: &lt;why this cannot change a captured frame&gt;</c>, at least a few characters of reason. It
    /// replaced a per-file count allowlist, which let a new read slip in wherever an old one was removed and said
    /// nothing at the call site. There is no file-wide exception: a profiler or a benchmark says so on each read too, so
    /// a new read in it is reviewed like any other.
    /// </summary>
    public static readonly Regex Annotation = new(@"//\s*capture-audit:\s*\S.{2,}", RegexOptions.CultureInvariant);

    /// <summary>The source with comments and plain string contents removed (a name in a comment or a log line is not a
    /// call). Interpolated strings are kept whole: their holes are code. Newlines are kept everywhere, so line N of the
    /// result is line N of the file.</summary>
    private static string Code(string path) => StripCode(File.ReadAllText(path));

    private static string StripCode(string text) => StripCode(text, keepStrings: false);

    /// <summary>Comments removed; with <paramref name="keepStrings"/> every string literal's contents are kept too (an
    /// escape becomes a space, so <c>"\nTIME"</c> still has TIME as a word). Newlines are kept.</summary>
    private static string StripCode(string text, bool keepStrings)
    {
        var sb = new StringBuilder(text.Length);
        bool inString = false, inChar = false, lineComment = false, blockComment = false, verbatim = false, keep = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            char next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c == '\n' && !lineComment)
                sb.Append(c); // keep the line structure inside block comments, strings and code alike
            if (lineComment)
            {
                if (c == '\n') { lineComment = false; sb.Append(c); }
                continue;
            }
            if (blockComment)
            {
                if (c == '*' && next == '/') { blockComment = false; i++; }
                continue;
            }
            if (inString)
            {
                if (verbatim && c == '"' && next == '"') { i++; continue; }
                if (!verbatim && c == '\\') { i++; if (keepStrings) sb.Append(' '); continue; }
                if (c == '"') { inString = false; sb.Append(c); }
                else if ((keep || keepStrings) && c != '\n') sb.Append(c);
                continue;
            }
            if (inChar)
            {
                if (c == '\\') { i++; continue; }
                if (c == '\'') { inChar = false; sb.Append(c); }
                continue;
            }
            if (c == '\n')
                continue; // already appended
            if (c == '/' && next == '/') { lineComment = true; i++; continue; }
            if (c == '/' && next == '*') { blockComment = true; i++; continue; }
            if (c == '"')
            {
                char p1 = i > 0 ? text[i - 1] : '\0', p2 = i > 1 ? text[i - 2] : '\0';
                verbatim = p1 == '@' || (p1 == '$' && p2 == '@');
                keep = p1 == '$' || (p1 == '@' && p2 == '$');
                inString = true;
                sb.Append(c);
                continue;
            }
            if (c == '\'') { inChar = true; sb.Append(c); continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Lines (1-based) of <paramref name="path"/> where <paramref name="banned"/> matches real code and no
    /// annotation covers it.</summary>
    private static List<int> Unannotated(string path, Regex banned)
        => UnannotatedLines(File.ReadAllText(path), banned);

    private static List<int> UnannotatedLines(string text, Regex banned) => UnannotatedLines(text, banned, Annotation);

    private static List<int> UnannotatedLines(string text, Regex banned, Regex annotation)
    {
        string[] raw = text.Split('\n');
        string[] code = StripCode(text).Split('\n');
        var lines = new List<int>();
        for (int i = 0; i < raw.Length && i < code.Length; i++)
        {
            if (!banned.IsMatch(code[i]) || annotation.IsMatch(raw[i]))
                continue;
            if (i > 0 && annotation.IsMatch(raw[i - 1]) && raw[i - 1].TrimStart().StartsWith("//", StringComparison.Ordinal))
                continue;
            lines.Add(i + 1);
        }
        return lines;
    }

    private static string Rel(string path) => Path.GetRelativePath(TestPaths.RepoRoot, path).Replace('\\', '/');

    [Fact]
    public void Client_Visual_Code_Draws_No_Unseeded_Random_Numbers()
    {
        var offenders = new List<string>();
        foreach (string f in VisualSources())
        {
            List<int> lines = Unannotated(f, UnseededRandom);
            if (lines.Count > 0)
                offenders.Add($"{Rel(f)}:{string.Join(",", lines)}");
        }
        Assert.True(offenders.Count == 0,
            "unseeded randomness in client visual code (draw from a VisualRandom stream instead, video-capture.md "
            + "§11.7, or say on the line why it cannot reach a frame: // capture-audit: <reason>): " + string.Join("; ", offenders));
    }

    [Fact]
    public void Client_Visual_Code_Reads_No_Wall_Clock_Without_A_Reason_On_The_Line()
    {
        var offenders = new List<string>();
        foreach (string f in VisualSources())
        {
            List<int> lines = Unannotated(f, WallClock);
            if (lines.Count > 0)
                offenders.Add($"{Rel(f)}:{string.Join(",", lines)}");
        }
        Assert.True(offenders.Count == 0,
            "wall-clock reads in client visual code (use VisualClock, the capture clock under capture, or review the read "
            + "and say on the line why it cannot change a frame: // capture-audit: <reason>): " + string.Join("; ", offenders));
    }

    [Fact]
    public void Every_Capture_Audit_Annotation_Covers_A_Read()
    {
        // An exception that no longer excuses anything is removed, so the annotations stay a list of real reads.
        var stale = new List<string>();
        foreach (string f in VisualSources())
        {
            string[] raw = File.ReadAllText(f).Split('\n');
            string[] code = StripCode(string.Join('\n', raw)).Split('\n');
            for (int i = 0; i < raw.Length; i++)
            {
                if (!Annotation.IsMatch(raw[i]))
                    continue;
                bool alone = raw[i].TrimStart().StartsWith("//", StringComparison.Ordinal);
                int target = alone ? i + 1 : i;
                bool covers = target < code.Length && (WallClock.IsMatch(code[target]) || UnseededRandom.IsMatch(code[target]));
                if (!covers)
                    stale.Add($"{Rel(f)}:{i + 1}");
            }
        }
        Assert.True(stale.Count == 0, "capture-audit annotations with no wall-clock read or random draw to excuse: "
                                      + string.Join(", ", stale));
    }

    /// <summary>The builtin, as a word: in shader text it is <c>TIME</c>, never part of <c>LIFETIME</c> or <c>TIME_X</c>.</summary>
    private static readonly Regex TimeWord = new(@"\bTIME\b", RegexOptions.CultureInvariant);

    /// <summary>A shader built from source code: <c>new Shader { Code = … }</c>, <c>shader.Code = …</c> (not a
    /// <c>string Code = …</c> declaration, not <c>==</c>).</summary>
    private static readonly Regex ShaderCodeSite =
        new(@"(?<!string\s+)\bCode\s*=(?!=)", RegexOptions.CultureInvariant);

    /// <summary>The reviewed exception for a shader construction site that needs no rewrite of its own:
    /// <c>// capture-shader-time: &lt;why&gt;</c> on the line or alone on the line above.</summary>
    private static readonly Regex ShaderTimeNote = new(@"//\s*capture-shader-time:\s*\S.{2,}", RegexOptions.CultureInvariant);

    /// <summary>True when the file's code or string literals (comments excluded) contain the TIME builtin.</summary>
    private static bool ReadsTime(string text) => TimeWord.IsMatch(StripCode(text, keepStrings: true));

    /// <summary>Lines of <paramref name="text"/> that build a shader from code without the capture-clock rewrite on the
    /// same line or the next one, and without a <see cref="ShaderTimeNote"/>.</summary>
    private static List<int> UnrewrittenShaderSites(string text)
    {
        string[] raw = text.Split('\n');
        var lines = new List<int>();
        foreach (int line in UnannotatedLines(text, ShaderCodeSite, ShaderTimeNote))
        {
            int i = line - 1;
            bool applied = raw[i].Contains("CaptureShaderTime.Apply", StringComparison.Ordinal)
                           || (i + 1 < raw.Length && raw[i + 1].Contains("CaptureShaderTime.Apply", StringComparison.Ordinal));
            if (!applied)
                lines.Add(line);
        }
        return lines;
    }

    /// <summary>
    /// [T65 hardening] Every shader the game builds from source code that reads the <c>TIME</c> builtin goes through
    /// <c>CaptureShaderTime.Apply</c> (TIME counts every frame since boot, which differs between two renders). Checked
    /// per construction site, not per file: in a file whose shader text reads TIME, EVERY <c>Code = …</c> must apply
    /// the rewrite on its line (or the next) or say why it need not (<c>// capture-shader-time: &lt;reason&gt;</c>), so
    /// a second shader added beside one that is rewritten fails here. The Godot-free generators in <c>src/</c> whose
    /// text reads TIME (found by the scan, followed through the generators that call them) count as TIME text in every
    /// game file that uses them.
    /// </summary>
    [Fact]
    public void Every_Shader_That_Reads_Time_Goes_Through_The_Capture_Clock_Rewrite()
    {
        RequireSources();
        // src generators whose shader text reads TIME, closed over the generators that call them.
        var generatorFiles = SrcVisualDirs
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(SrcDir, d), "*.cs", SearchOption.AllDirectories))
            .Where(f => !IsBuildOutput(f) && Path.GetFileName(f) != "CaptureShaderTime.cs")
            .ToDictionary(f => Path.GetFileNameWithoutExtension(f), File.ReadAllText);
        var generators = new HashSet<string>(generatorFiles.Where(kv => ReadsTime(kv.Value)).Select(kv => kv.Key), StringComparer.Ordinal);
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach ((string name, string text) in generatorFiles)
                if (!generators.Contains(name) && generators.Any(g => Regex.IsMatch(StripCode(text), $@"\b{g}\.")))
                    grew = generators.Add(name);
        }
        Assert.Contains("Q3StageGlsl", generators);
        Assert.Contains("DpSurfaceShaderGen", generators);
        foreach (string g in generators)
            Assert.False(ShaderCodeSite.IsMatch(StripCode(generatorFiles[g])), $"{g} is Godot-free; it should not build a shader itself");

        var offenders = new List<string>();
        var timeFiles = new List<string>();
        foreach (string f in Directory.EnumerateFiles(GameDir, "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(f);
            string code = StripCode(text);
            bool usesGenerator = generators.Any(g => Regex.IsMatch(code, $@"\b{g}\."));
            if (!usesGenerator && !ReadsTime(text))
                continue;
            timeFiles.Add(Rel(f));
            List<int> lines = UnrewrittenShaderSites(text);
            if (lines.Count > 0)
                offenders.Add($"{Rel(f)}:{string.Join(",", lines)}");
        }
        Assert.True(timeFiles.Count >= 4, $"only {timeFiles.Count} game files with TIME shader text were found; is the scan still "
                                          + "looking at game/? " + string.Join(", ", timeFiles));
        foreach (string known in new[] { "game/loaders/ShaderCompiler.cs", "game/client/PortalRenderer.cs",
                     "game/client/particles/ModernParticleShaders.cs", "game/loaders/HeroMaterials.cs" })
            Assert.Contains(known, timeFiles);
        Assert.True(offenders.Count == 0, "shaders built from TIME-reading text without CaptureShaderTime.Apply on the line "
                                          + "(or // capture-shader-time: <reason>): " + string.Join("; ", offenders));
    }

    [Fact]
    public void The_Shader_Site_Check_Sees_A_Second_Shader_Without_The_Rewrite()
    {
        const string text = "class P {\n"
                            + "  const string A = \"shader_type spatial; void fragment() { ALBEDO = vec3(TIME); }\";\n"
                            + "  const string B = @\"shader_type spatial;\nvoid vertex() { VERTEX.y += TIME; }\";\n"
                            + "  Shader a = new Shader { Code = CaptureShaderTime.Apply(A) };\n"   // 5: rewritten
                            + "  Shader b = new Shader { Code = B };\n"                             // 6: forgotten
                            + "  Shader c = new Shader\n  {\n    Code =\n      CaptureShaderTime.Apply(B),\n  };\n" // 9: next line
                            + "  // capture-shader-time: the source went through Apply above\n  Shader d = new() { Code = A };\n" // 13
                            + "  public const string Code = \"x\"; bool e = s.Code == A;\n"         // declarations and == are not sites
                            + "}\n";
        Assert.True(ReadsTime(text));
        Assert.False(ReadsTime("class Q { // TIME in a comment\n string s = \"LIFETIME\"; }"));
        Assert.True(ReadsTime("class R { string s = \"x\\nTIME\"; }")); // an escape does not glue words together
        Assert.Equal(new[] { 6 }, UnrewrittenShaderSites(text));
    }

    [Fact]
    public void Every_Game_Folder_Is_Scanned_Or_Listed_With_A_Reason()
    {
        RequireSources();
        var listed = new HashSet<string>(NotYetAudited.Select(n => n.Path), StringComparer.Ordinal);
        var unaccounted = Directory.EnumerateDirectories(GameDir)
            .Select(d => Path.GetFileName(d)!)
            .Where(d => !d.StartsWith('.') && Directory.EnumerateFiles(Path.Combine(GameDir, d), "*.cs", SearchOption.AllDirectories).Any())
            .Where(d => !GameVisualDirs.Contains(d) && !listed.Contains("game/" + d))
            .ToList();
        Assert.True(unaccounted.Count == 0, "game/ folders the capture audit neither scans nor lists with a reason (add them to "
                                            + "GameVisualDirs or NotYetAudited): " + string.Join(", ", unaccounted));
    }

    /// <summary>
    /// [T65 x T75 x T79] The camera that frames a captured clip: the directors (free fly, follow, action camera), the
    /// camera-path evaluator, its shot sources and the scripted director, the legacy override, and the game code that
    /// drives them in a replay or a capture. None of it may draw random numbers AT ALL (seeded or not: a camera that
    /// needs variety must derive it from demo time) or read a clock other than the one it is handed (the entity
    /// render clock / demo time in <c>CameraContext</c>, the host's frame dt, which Movie Maker fixes under capture).
    /// So, unlike the visual code above, there is no allowlist: with this, a <c>--capture-script</c> or
    /// <c>--capture-view director:action</c> render needs neither the seeded visual streams nor the capture clock
    /// for its camera, because the camera reads neither kind of input.
    /// </summary>
    [Fact]
    public void Camera_Directors_And_Camera_Paths_Read_No_Randomness_And_No_Wall_Clock()
    {
        RequireSources();
        string src = SrcDir;
        var files = new List<string>();
        foreach (string dir in new[] { "VortexArena.Net/Camera", "VortexArena.Net/Cinematic" })
            files.AddRange(Directory.EnumerateFiles(Path.Combine(src, dir), "*.cs", SearchOption.AllDirectories));
        files.Add(Path.Combine(src, "VortexArena.Legacy/Replay/LegacyCamera.cs"));
        files.Add(Path.Combine(src, "VortexArena.Legacy/Replay/LegacyCaptureView.cs")); // [T75] a .dem capture's camera plan
        foreach (string f in new[] { "client/CameraDirectorHost.cs", "client/CampathDriver.cs", "client/SpectatorCamera.cs",
                     "hud/CinematicEditor.cs", "net/NetGame.Camera.cs", "net/NetGame.Campath.cs", "net/NetGame.CampathEditor.cs",
                     "net/NetGame.CampathMenu.cs", "legacy/LegacyGame.Campath.cs" })
            files.Add(Path.Combine(GameDir, f));
        var anyRandom = new Regex(@"\bRandom\b|VisualRandom|GD\.Rand", RegexOptions.CultureInvariant);
        var offenders = new List<string>();
        int scanned = 0;
        foreach (string f in files)
        {
            Assert.True(File.Exists(f), $"the camera audit lists a file that is gone: {f}");
            string code = Code(f);
            scanned++;
            int r = anyRandom.Matches(code).Count, w = WallClock.Matches(code).Count;
            if (r + w > 0)
                offenders.Add($"{Path.GetRelativePath(TestPaths.RepoRoot, f).Replace('\\', '/')}: {r} random, {w} wall clock");
        }
        Assert.True(scanned > 20, $"only {scanned} camera files scanned");
        Assert.True(offenders.Count == 0, "camera code must be a function of the time it is handed: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// [merge seam: T65 hardening x T75] Every capture drive does at its seek what the hardening added to the native
    /// replay's discontinuity: the watched particle nodes restart with seeds from the reseeded stream, and materials
    /// assigned during the warm-up or the rehearsal move onto the capture clock. The <c>.dem</c> drive seeks without a
    /// replay-discontinuity marker, so it must call both itself.
    /// </summary>
    [Fact]
    public void Every_Capture_Seek_Restarts_The_Particles_And_Sweeps_The_Shaders()
    {
        RequireSources();
        foreach (string f in new[] { "net/NetGame.Replay.cs", "legacy/LegacyGame.Capture.cs" })
        {
            string code = Code(Path.Combine(GameDir, f));
            Assert.True(code.Contains("DeterministicParticles.ResetAtDiscontinuity()", StringComparison.Ordinal),
                $"game/{f} seeks a capture without DeterministicParticles.ResetAtDiscontinuity()");
            Assert.True(code.Contains("DeterministicShaders.SweepAtDiscontinuity(", StringComparison.Ordinal),
                $"game/{f} seeks a capture without DeterministicShaders.SweepAtDiscontinuity()");
        }
    }

    [Fact]
    public void The_Audit_Sees_What_It_Bans()
    {
        // The scanner itself: a call is caught, the same text in a comment or a string is not.
        string tmp = Path.Combine(Path.GetTempPath(), $"va-audit-{Guid.NewGuid():N}.cs");
        try
        {
            File.WriteAllText(tmp, "class X {\n  float a = GD.Randf(); // Random.Shared in a comment\n"
                                   + "  string s = \"Random.Shared and Stopwatch in a string\";\n  /* new Random() */\n"
                                   + "  string v = @\"\"\"GD.Randi\"\"\";\n  int b = new System.Random(4).Next();\n"
                                   + "  ulong t = Time.GetTicksMsec();\n}\n");
            string code = Code(tmp);
            Assert.Equal(2, UnseededRandom.Matches(code).Count);
            Assert.Single(WallClock.Matches(code));
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    [Fact]
    public void Annotations_Excuse_Their_Own_Line_Only_And_Line_Numbers_Survive_Comments_And_Strings()
    {
        const string text = "class X {\n"
                            + "  /* a block comment\n     over two lines */ ulong a = Time.GetTicksMsec();\n"      // line 3
                            + "  string s = @\"verbatim\nstring\"; ulong b = Time.GetTicksMsec(); // capture-audit: log line\n" // 5
                            + "  // capture-audit: the profiler's own timer\n"
                            + "  long c = System.Diagnostics.Stopwatch.GetTimestamp();\n"                         // 7: excused above
                            + "  long d = System.Diagnostics.Stopwatch.GetTimestamp();\n"                         // 8
                            + "  ulong e = Time.GetTicksMsec(); // capture-audit:\n"                              // 9: no reason
                            + "  double f = Random.Shared.NextDouble(); // capture-audit: default, replaced by the host\n"
                            + "}\n";
        Assert.Equal(new[] { 3, 8, 9 }, UnannotatedLines(text, WallClock));
        Assert.Empty(UnannotatedLines(text, UnseededRandom));
        Assert.Equal(text.Split('\n').Length, StripCode(text).Split('\n').Length);
        // [review 2026-12-17] No file-wide exception: a note at the top of a profiler excuses nothing below it.
        string profiler = "// capture-audit-file: a profiler; its numbers never reach a frame\n" + text;
        Assert.Equal(new[] { 4, 9, 10 }, UnannotatedLines(profiler, WallClock));
    }

    // ---------------------------------------------------------------------------------------------
    //  The render child's playhead guard, at NetGame's registration sites
    // ---------------------------------------------------------------------------------------------

    /// <summary><c>demo_*</c> (and other replay) commands that do not move the playhead and are allowed in a render
    /// child. A new replay command must be added here or be guarded (CapturePlayheadGuard).</summary>
    private static readonly HashSet<string> NotPlayheadCommands = new(StringComparer.Ordinal)
    {
        "demo_bind", "demo_unbind", "demo_markers", "demo_bookmark", "record", "stop",
    };

    private static string NetGameSources()
        => string.Join("\n", Directory.EnumerateFiles(Path.Combine(GameDir, "net"), "NetGame*.cs").OrderBy(f => f).Select(File.ReadAllText));

    [Fact]
    public void Every_Playhead_Command_Registration_Runs_The_Guard_Under_Its_Own_Name()
    {
        RequireSources();
        string src = NetGameSources();

        // Literal registrations: a guarded name must call the guard with that same name; any demo_/play name must be
        // either guarded or listed as harmless.
        var literal = new Regex(@"cmd\.Register\(""(?<name>[a-z_0-9]+)""", RegexOptions.CultureInvariant);
        var names = new List<string>();
        foreach (Match m in literal.Matches(src))
        {
            string name = m.Groups["name"].Value;
            names.Add(name);
            int next = src.IndexOf("cmd.Register(", m.Index + m.Length, StringComparison.Ordinal);
            string body = next < 0 ? src[m.Index..] : src[m.Index..next];
            if (CapturePlayheadGuard.Guards(name))
                Assert.True(body.Contains($"CaptureOwnsPlayhead(ctx, \"{name}\")", StringComparison.Ordinal),
                    $"`{name}` is a guarded command but its registration does not call CaptureOwnsPlayhead(ctx, \"{name}\")");
            else if (name.StartsWith("demo", StringComparison.Ordinal) || name.Contains("play", StringComparison.Ordinal))
                Assert.True(NotPlayheadCommands.Contains(name),
                    $"`{name}` is a replay command that is neither guarded (CapturePlayheadGuard) nor listed as harmless");
        }
        Assert.Contains("playdemo", names);
        Assert.Contains("capture", names);

        // The time commands and the bookmark jumps are registered in loops, each through the one tested call with the
        // loop's own name.
        Assert.Matches(new Regex(@"foreach \(\(string name, string help\) in ReplayTimelineCommands\.All\)\s*cmd\.Register\(name, help, ctx =>"
                                 + @"[^}]*?CapturePlayheadGuard\.RunTimelineCommand\(VideoCaptureHook\.Active, name,", RegexOptions.Singleline), src);
        Assert.Matches(new Regex(@"foreach \(\(string name, _, string help\) in VortexArena\.Net\.Demo\.DemoBookmarkJump\.Commands\)\s*cmd\.Register\(name, help, ctx =>"
                                 + @"[^}]*?DemoBookmarkJump\.RunCommand\(name, ctx\.Argv, VideoCaptureHook\.Active,", RegexOptions.Singleline), src);

        // Nothing registers a time command or a bookmark jump a second time outside those loops.
        foreach ((string name, _) in ReplayTimelineCommands.All)
            Assert.DoesNotContain(name, names);
        foreach ((string name, _, _) in DemoBookmarkJump.Commands)
            Assert.DoesNotContain(name, names);
    }
}
