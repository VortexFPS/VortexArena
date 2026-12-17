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
///   <c>GD.Rand*</c>) and reads no wall clock outside a reviewed allowlist. A new <c>GD.Randf()</c> in an impact
///   effect, or one call site reverted to <c>Random.Shared</c>, fails here even though every harness hash still
///   matches.</item>
///   <item>Every console command NetGame registers that can move the replay playhead goes through the capture
///   guard under its own name, and every <c>demo_*</c> command is either guarded or listed as harmless.</item>
/// </list>
/// Skipped (passes vacuously) when the game sources are not next to the tests.
/// </summary>
public sealed class CaptureDeterminismAuditTests
{
    private static string GameDir => Path.Combine(TestPaths.RepoRoot, "game");

    private static bool HaveSources => Directory.Exists(Path.Combine(GameDir, "client"));

    /// <summary>The client's visual code: what a captured frame is drawn from.</summary>
    private static IEnumerable<string> VisualSources()
    {
        foreach (string dir in new[] { "client", "hud" })
            foreach (string f in Directory.EnumerateFiles(Path.Combine(GameDir, dir), "*.cs", SearchOption.AllDirectories))
                yield return f;
        foreach (string f in new[] { "net/ClientEntityView.cs", "loaders/PlayerSoundResolver.cs", "loaders/ShaderCompiler.cs",
                     "loaders/HeroMaterials.cs", "modding/ModLayer.cs", "audio/DpAudio.cs" })
            yield return Path.Combine(GameDir, f);
    }

    private static readonly Regex UnseededRandom =
        new(@"Random\.Shared|new\s+(System\.)?Random\s*\(|GD\.Rand|GD\.Randomize", RegexOptions.CultureInvariant);

    private static readonly Regex WallClock =
        new(@"Time\.GetTicks(Msec|Usec)|DateTime\.(Utc)?Now|Stopwatch|Environment\.TickCount|Time\.GetUnixTime",
            RegexOptions.CultureInvariant);

    /// <summary>
    /// Wall-clock reads in visual code that were reviewed and do not decide what a captured frame shows, with the
    /// most each file may hold. A new read in one of these files, or any read in another file, fails the audit: route
    /// it through <c>VisualClock</c> (the capture clock under capture), or add it here with the reason it is harmless.
    /// </summary>
    private static readonly Dictionary<string, (int Max, string Why)> WallClockAllowed = new()
    {
        ["client/VisualClock.cs"] = (2, "the capture clock's own wall-clock fallback outside a capture"),
        ["client/FrameProfiler.cs"] = (8, "profiler timing; off in a render child"),
        ["client/BenchCounter.cs"] = (5, "benchmark counters"),
        ["client/TextureCompressBench.cs"] = (3, "a dev benchmark command"),
        ["client/RenderDevCommands.cs"] = (2, "a dev command that waits wall seconds"),
        ["client/ModelAnimator.cs"] = (4, "build-time probes for the load log"),
        ["client/MenuAssetWarmer.cs"] = (2, "the menu warm's elapsed-time log line"),
        ["client/ScreenshotService.cs"] = (1, "the screenshot file name's timestamp"),
        ["client/BackgroundAssetStreamer.cs"] = (1, "the frame budget, ignored under capture (PresentationDeterminism)"),
        ["client/IdleWarmer.cs"] = (1, "the frame budget, replaced by a fixed count under capture"),
        ["client/FakeShadowRenderer.cs"] = (3, "the drop cache clock, the capture clock under capture"),
        ["client/particles/SdfCollisionService.cs"] = (1, "build-time measurement for the log"),
        ["hud/HudManager.cs"] = (3, "the redraw cap, off under capture (every panel redraws every frame)"),
        ["hud/HudConfigEditor.cs"] = (1, "the HUD editor (not in a replay)"),
        ["modding/ModLayer.cs"] = (4, "the mod offer's consent timeouts, the per-call CPU budget and (T75) the camera API's rate limits; IModHost.Time is VisualClock"),
        ["audio/DpAudio.cs"] = (19, "mixer latency measurement and the output path's fallback timer; never what is mixed"),
    };

    /// <summary>The source with comments and plain string contents removed (a name in a comment or a log line is not a
    /// call). Interpolated strings are kept whole: their holes are code.</summary>
    private static string Code(string path)
    {
        string text = File.ReadAllText(path);
        var sb = new StringBuilder(text.Length);
        bool inString = false, inChar = false, lineComment = false, blockComment = false, verbatim = false, keep = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            char next = i + 1 < text.Length ? text[i + 1] : '\0';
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
                else if (keep) sb.Append(c);
                continue;
            }
            if (inChar)
            {
                if (c == '\\') { i++; continue; }
                if (c == '\'') { inChar = false; sb.Append(c); }
                continue;
            }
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

    private static string Rel(string path) => Path.GetRelativePath(GameDir, path).Replace('\\', '/');

    [Fact]
    public void Client_Visual_Code_Draws_No_Unseeded_Random_Numbers()
    {
        if (!HaveSources)
            return;
        var offenders = new List<string>();
        foreach (string f in VisualSources().Where(File.Exists))
        {
            int n = UnseededRandom.Matches(Code(f)).Count;
            if (n > 0)
                offenders.Add($"{Rel(f)}: {n}");
        }
        Assert.True(offenders.Count == 0,
            "unseeded randomness in client visual code (draw from a VisualRandom stream instead, "
            + "video-capture.md §11.7): " + string.Join(", ", offenders));
    }

    [Fact]
    public void Client_Visual_Code_Reads_No_Wall_Clock_Outside_The_Allowlist()
    {
        if (!HaveSources)
            return;
        var offenders = new List<string>();
        foreach (string f in VisualSources().Where(File.Exists))
        {
            int n = WallClock.Matches(Code(f)).Count;
            string rel = Rel(f);
            int allowed = WallClockAllowed.TryGetValue(rel, out var entry) ? entry.Max : 0;
            if (n > allowed)
                offenders.Add($"{rel}: {n} (allowed {allowed})");
        }
        Assert.True(offenders.Count == 0,
            "wall-clock reads in client visual code (use VisualClock, the capture clock under capture, or review and "
            + "allowlist them): " + string.Join(", ", offenders));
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
        string src = Path.Combine(TestPaths.RepoRoot, "src");
        if (!HaveSources || !Directory.Exists(src))
            return;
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
        if (!HaveSources)
            return;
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
