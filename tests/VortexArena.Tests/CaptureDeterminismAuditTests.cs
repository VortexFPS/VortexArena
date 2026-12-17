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

    /// <summary>game/ folders whose code draws or sounds a frame of a replay.</summary>
    private static readonly string[] GameVisualDirs = { "client", "hud", "audio", "loaders", "decor", "text" };

    /// <summary>Single game/ files outside those folders that do.</summary>
    private static readonly string[] GameVisualFiles = { "net/ClientEntityView.cs", "modding/ModLayer.cs" };

    /// <summary>src/ folders of Godot-free code that decides what a frame shows or what is mixed.</summary>
    private static readonly string[] SrcVisualDirs =
    {
        "VortexArena.Engine/Particles", "VortexArena.Engine/Audio", "VortexArena.Engine/Effects", "VortexArena.Engine/Rendering",
        "VortexArena.Common/Presentation", "VortexArena.Formats/Materials", "VortexArena.Decor",
    };

    /// <summary>
    /// Visual code deliberately NOT scanned yet, each with the reason. Anything listed here is a known hole in the
    /// bit-identical promise, named in video-capture.md §11.7 "Still open".
    /// </summary>
    private static readonly (string Path, string Why)[] NotYetAudited =
    {
        ("game/legacy", "legacy .dem capture is not offered (owner decision 2026-12-17 asks for it); its presentation reads "
                        + "the wall clock for perf logs and also for visuals (the r_showtoggle phase, the read grace, the "
                        + "precache budget). Audit and annotate before .dem capture is enabled."),
    };

    /// <summary>The source folders this audit reads; missing ones fail the test rather than let it pass vacuously.</summary>
    private static void RequireSources()
    {
        Assert.True(TestPaths.RepoRoot != TestPaths.Unresolved, "the capture audit cannot find the repository root");
        var missing = GameVisualDirs.Select(d => Path.Combine(GameDir, d))
            .Concat(SrcVisualDirs.Select(d => Path.Combine(SrcDir, d)))
            .Concat(new[] { Path.Combine(GameDir, "net") })
            .Where(d => !Directory.Exists(d))
            .Concat(GameVisualFiles.Select(f => Path.Combine(GameDir, f)).Where(f => !File.Exists(f)))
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
        foreach (string f in GameVisualFiles)
            yield return Path.Combine(GameDir, f);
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
    /// nothing at the call site. A file that is only a profiler or a benchmark may say so once, in its first lines:
    /// <c>// capture-audit-file: &lt;why&gt;</c> (wall clock only; randomness is always per line).
    /// </summary>
    public static readonly Regex Annotation = new(@"//\s*capture-audit:\s*\S.{2,}", RegexOptions.CultureInvariant);

    private static readonly Regex FileAnnotation = new(@"//\s*capture-audit-file:\s*\S.{2,}", RegexOptions.CultureInvariant);

    /// <summary>The source with comments and plain string contents removed (a name in a comment or a log line is not a
    /// call). Interpolated strings are kept whole: their holes are code. Newlines are kept everywhere, so line N of the
    /// result is line N of the file.</summary>
    private static string Code(string path) => StripCode(File.ReadAllText(path));

    private static string StripCode(string text)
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
                if (!verbatim && c == '\\') { i++; continue; }
                if (c == '"') { inString = false; sb.Append(c); }
                else if (keep && c != '\n') sb.Append(c);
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
    private static List<int> Unannotated(string path, Regex banned, bool fileAnnotationCounts)
        => UnannotatedLines(File.ReadAllText(path), banned, fileAnnotationCounts);

    private static List<int> UnannotatedLines(string text, Regex banned, bool fileAnnotationCounts)
    {
        string[] raw = text.Split('\n');
        string[] code = StripCode(text).Split('\n');
        var lines = new List<int>();
        if (fileAnnotationCounts && raw.Take(40).Any(l => FileAnnotation.IsMatch(l)))
            return lines;
        for (int i = 0; i < raw.Length && i < code.Length; i++)
        {
            if (!banned.IsMatch(code[i]) || Annotation.IsMatch(raw[i]))
                continue;
            if (i > 0 && Annotation.IsMatch(raw[i - 1]) && raw[i - 1].TrimStart().StartsWith("//", StringComparison.Ordinal))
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
            List<int> lines = Unannotated(f, UnseededRandom, fileAnnotationCounts: false);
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
            List<int> lines = Unannotated(f, WallClock, fileAnnotationCounts: true);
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

    /// <summary>
    /// [T65 hardening] Every game file that builds a shader reading the <c>TIME</c> builtin routes its source through
    /// <c>CaptureShaderTime.Apply</c> (TIME counts every frame since boot, which differs between two renders), and the
    /// Q3 stage generator's output reaches the GPU only through <c>ShaderCompiler</c>, which applies it. A new animated
    /// shader that forgets the rewrite fails here.
    /// </summary>
    [Fact]
    public void Every_Shader_That_Reads_Time_Goes_Through_The_Capture_Clock_Rewrite()
    {
        RequireSources();
        var time = new Regex(@"\bTIME\b", RegexOptions.CultureInvariant);
        var offenders = new List<string>();
        int builders = 0;
        foreach (string f in Directory.EnumerateFiles(GameDir, "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(f);
            if (!text.Contains("shader_type", StringComparison.Ordinal))
                continue;
            // TIME outside C# line comments (shader sources are C# string literals, so they count).
            bool readsTime = text.Split('\n').Any(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)
                                                       && time.IsMatch(l.Split("//")[0]));
            if (!readsTime)
                continue;
            builders++;
            if (!text.Contains("CaptureShaderTime.Apply(", StringComparison.Ordinal))
                offenders.Add(Path.GetRelativePath(TestPaths.RepoRoot, f).Replace('\\', '/'));
        }
        Assert.True(builders >= 3, $"only {builders} shader builders that read TIME were found; is the scan still looking at game/?");
        Assert.True(offenders.Count == 0, "shaders that read TIME without CaptureShaderTime.Apply: " + string.Join(", ", offenders));
        Assert.Contains("TIME", File.ReadAllText(Path.Combine(SrcDir, "VortexArena.Formats/Materials/Q3StageGlsl.cs")));
        Assert.Contains("CaptureShaderTime.Apply(", File.ReadAllText(Path.Combine(GameDir, "loaders/ShaderCompiler.cs")));
    }

    [Fact]
    public void The_Not_Yet_Audited_List_Names_Real_Folders()
    {
        foreach ((string path, string why) in NotYetAudited)
        {
            Assert.True(Directory.Exists(Path.Combine(TestPaths.RepoRoot, path)), $"{path} is listed as not yet audited but is gone");
            Assert.False(string.IsNullOrWhiteSpace(why));
        }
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
        Assert.Equal(new[] { 3, 8, 9 }, UnannotatedLines(text, WallClock, fileAnnotationCounts: true));
        Assert.Empty(UnannotatedLines(text, UnseededRandom, fileAnnotationCounts: false));
        Assert.Equal(text.Split('\n').Length, StripCode(text).Split('\n').Length);
        // A file-level note covers wall clock, never randomness.
        string profiler = "// capture-audit-file: a profiler; its numbers never reach a frame\n" + text;
        Assert.Empty(UnannotatedLines(profiler, WallClock, fileAnnotationCounts: true));
        Assert.Equal(new[] { 11 }, UnannotatedLines(profiler.Replace("// capture-audit: default, replaced by the host", ""),
            UnseededRandom, fileAnnotationCounts: false));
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
