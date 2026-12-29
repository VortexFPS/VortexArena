using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using VortexArena.Common.Diagnostics;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

public class QuietHitchLoggingTests : IDisposable
{
    private readonly string _tempDir;

    public QuietHitchLoggingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "va-hitch-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void RegisterDefaults_SetsQuietLoggingOnAndConsoleOff()
    {
        var cvars = new CvarService();
        HitchProfilerCvars.RegisterDefaults(cvars);

        Assert.Equal("0", cvars.GetString(HitchProfilerCvars.FrameProfiler));
        Assert.Equal("0", cvars.GetString(HitchProfilerCvars.Expanded));
        Assert.Equal("12", cvars.GetString(HitchProfilerCvars.HitchMs));
        Assert.Equal("1.8", cvars.GetString(HitchProfilerCvars.HitchFactor));
        Assert.Equal("1.0", cvars.GetString(HitchProfilerCvars.HitchWindow));
        Assert.Equal("1", cvars.GetString(HitchProfilerCvars.Watchdog));
        Assert.Equal("0", cvars.GetString(HitchProfilerCvars.Alert));
        Assert.Equal("0", cvars.GetString(HitchProfilerCvars.RenderTime));
        Assert.Equal("1", cvars.GetString(HitchProfilerCvars.HitchDetect));
        Assert.Equal("1", cvars.GetString(HitchProfilerCvars.HitchLog));
        Assert.Equal("0", cvars.GetString(HitchProfilerCvars.HitchConsole));

        Assert.True(HitchProfilerCvars.IsHitchDetectEnabled(cvars));
        Assert.True(HitchProfilerCvars.IsHitchLogEnabled(cvars));
        Assert.False(HitchProfilerCvars.IsHitchConsoleEnabled(cvars));
        Assert.False(string.IsNullOrWhiteSpace(cvars.GetDescription(HitchProfilerCvars.HitchConsole)));
        Assert.False(string.IsNullOrWhiteSpace(cvars.GetDescription(HitchProfilerCvars.HitchLog)));
    }

    [Fact]
    public void Dispatch_WhenConsoleOff_WritesJsonlAndSummaryWithoutConsoleOutput()
    {
        var cvars = new CvarService();
        HitchProfilerCvars.RegisterDefaults(cvars);
        var consoleLines = new List<string>();

        using var writer = new HitchLogWriter();
        var launch = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(writer.Start(_tempDir, launch, 4242, debugBuild: false));

        var record = new HitchRecord
        {
            TimestampUtc = launch.AddSeconds(14.5),
            SessionSeconds = 14.5,
            FrameId = 900,
            Ms = 34.2,
            MedianMs = 6.8,
            Multiplier = 5.03,
            DroppedFrames = 1,
            HitchClass = "CPU-LOGIC",
            Recovery = false,
            Reason = "bot.path 24.1ms",
            ProcMs = 30.1,
            RestMs = 4.1,
            AllocBytes = 40960,
            Map = "stormkeep",
            Gametype = "dm",
            Players = 8,
            TopScopes = new[] { new HitchScopeEntry("bot.path", 24.1, 20.0, 16384) },
        };

        writer.Dispatch(cvars, record, "[hitch CPU-LOGIC] 34.2ms", consoleLines.Add, flushNow: true);
        writer.Stop();

        Assert.Empty(consoleLines);
        Assert.True(File.Exists(writer.LatestJsonlPath));
        Assert.True(File.Exists(writer.SessionJsonlPath));
        Assert.True(File.Exists(writer.SummaryPath));

        string[] latestLines = File.ReadAllLines(writer.LatestJsonlPath);
        Assert.Single(latestLines);
        using (JsonDocument doc = JsonDocument.Parse(latestLines[0]))
        {
            JsonElement root = doc.RootElement;
            Assert.Equal("CPU-LOGIC", root.GetProperty("hitch_class").GetString());
            Assert.Equal(34.2, root.GetProperty("ms").GetDouble(), 1);
            Assert.Equal("stormkeep", root.GetProperty("map").GetString());
            Assert.Equal("dm", root.GetProperty("gametype").GetString());
            Assert.Equal(8, root.GetProperty("players").GetInt32());
            Assert.Equal("bot.path", root.GetProperty("top_scopes")[0].GetProperty("name").GetString());
        }

        using (JsonDocument sumDoc = JsonDocument.Parse(File.ReadAllText(writer.SummaryPath)))
        {
            JsonElement root = sumDoc.RootElement;
            Assert.Equal(1, root.GetProperty("total_hitches").GetInt64());
            Assert.Equal(1, root.GetProperty("primary_hitches").GetInt64());
            Assert.Equal(0, root.GetProperty("recovery_hitches").GetInt64());
            Assert.Equal(34.2, root.GetProperty("worst_ms").GetDouble(), 1);
            Assert.Equal(1, root.GetProperty("by_class").GetProperty("CPU-LOGIC").GetInt64());
        }
    }

    [Fact]
    public void Dispatch_WhenConsoleOn_EmitsConsoleLineAndWritesFile()
    {
        var cvars = new CvarService();
        HitchProfilerCvars.RegisterDefaults(cvars);
        cvars.Set(HitchProfilerCvars.HitchConsole, "1");

        var consoleLines = new List<string>();
        using var writer = new HitchLogWriter();
        Assert.True(writer.Start(_tempDir, DateTime.UtcNow, 1001, debugBuild: false));

        var record = new HitchRecord
        {
            TimestampUtc = DateTime.UtcNow,
            SessionSeconds = 5.0,
            FrameId = 120,
            Ms = 28.0,
            MedianMs = 7.0,
            Multiplier = 4.0,
            HitchClass = "GC-PAUSE",
            Reason = "GC gen2",
        };

        writer.Dispatch(cvars, record, "[hitch GC-PAUSE] 28.0ms", consoleLines.Add, flushNow: true);
        writer.Stop();

        Assert.Single(consoleLines);
        Assert.Equal("[hitch GC-PAUSE] 28.0ms", consoleLines[0]);
        Assert.Single(File.ReadAllLines(writer.LatestJsonlPath));
    }

    [Fact]
    public void Dispatch_WhenHitchLogOff_SkipsFileWrite()
    {
        var cvars = new CvarService();
        HitchProfilerCvars.RegisterDefaults(cvars);
        cvars.Set(HitchProfilerCvars.HitchLog, "0");

        using var writer = new HitchLogWriter();
        Assert.True(writer.Start(_tempDir, DateTime.UtcNow, 1002, debugBuild: false));

        var record = new HitchRecord
        {
            TimestampUtc = DateTime.UtcNow,
            Ms = 45.0,
            MedianMs = 6.0,
            Multiplier = 7.5,
            HitchClass = "EXTERNAL",
        };

        writer.Dispatch(cvars, record, "[hitch EXTERNAL] 45.0ms", _ => { }, flushNow: true);
        writer.Stop();

        Assert.Equal(0, writer.TotalHitches);
        Assert.Empty(File.ReadAllLines(writer.LatestJsonlPath));
    }

    [Theory]
    [InlineData(10.0, 5.0, 12.0, 1.8, false)]  // below floor
    [InlineData(15.0, 10.0, 12.0, 1.8, false)] // above floor, below 1.8x median
    [InlineData(20.0, 10.0, 12.0, 1.8, true)]  // above both floor and multiplier
    [InlineData(20.0, 10.0, 12.0, 2.5, false)] // higher multiplier filters it out
    public void IsHitchFrame_AppliesBothFloorAndMultiplier(double ms, double med, double floor, double factor, bool expected)
        => Assert.Equal(expected, HitchProfilerCvars.IsHitchFrame(ms, med, floor, factor));

    [Fact]
    public void SelectHitchFilesToPrune_KeepsLatestPointersAndNewestSessions()
    {
        string[] files =
        {
            Path.Combine(_tempDir, "hitches-latest.jsonl"),
            Path.Combine(_tempDir, "hitches-latest-summary.json"),
            Path.Combine(_tempDir, "hitches-session-20261201-010000-p1.jsonl"),
            Path.Combine(_tempDir, "hitches-session-20261202-010000-p2.jsonl"),
            Path.Combine(_tempDir, "hitches-session-20261203-010000-p3.jsonl"),
        };

        IReadOnlyList<string> stale = HitchLogWriter.SelectHitchFilesToPrune(files, keepSessions: 2);
        Assert.Single(stale);
        Assert.EndsWith("hitches-session-20261201-010000-p1.jsonl", stale[0], StringComparison.Ordinal);
    }
}
