using System;
using System.IO;
using VortexArena.Engine.Console;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

public class ScreenshotCommentsTests : IDisposable
{
    private readonly string _tempDir;

    public ScreenshotCommentsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "va-shotcomment-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void RegisterDefaults_RegistersArchivedCvarDefaultOff()
    {
        var cvars = new CvarService();
        ScreenshotComments.RegisterDefaults(cvars);

        Assert.True(cvars.Has(ScreenshotComments.CvarName));
        Assert.Equal("0", cvars.GetString(ScreenshotComments.CvarName));
        Assert.False(ScreenshotComments.IsEnabled(cvars));
        Assert.False(string.IsNullOrWhiteSpace(cvars.GetDescription(ScreenshotComments.CvarName)));

        cvars.Set(ScreenshotComments.CvarName, "1");
        Assert.True(ScreenshotComments.IsEnabled(cvars));
    }

    [Theory]
    [InlineData("/home/u/XonData/screenshots/xonotic20261227120000-00.png", "/home/u/XonData/screenshots/xonotic20261227120000-00.txt")]
    [InlineData("/home/u/XonData/screenshots/xonotic000042.jpg", "/home/u/XonData/screenshots/xonotic000042.txt")]
    [InlineData("/home/u/XonData/screenshots/va.shot.01.tga", "/home/u/XonData/screenshots/va.shot.01.txt")]
    [InlineData("va_2026-12-27_12-00-00.png", "va_2026-12-27_12-00-00.txt")]
    public void GetCommentPath_PairsSameBasenameWithTxt(string shotPath, string expected)
        => Assert.Equal(expected, ScreenshotComments.GetCommentPath(shotPath));

    [Fact]
    public void FormatComment_IncludesMetadataAndTrimmedBody()
    {
        var meta = new ScreenshotCommentMetadata(
            ScreenshotFileName: "xonotic20261227120000-00.png",
            TimestampUtc: new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc),
            Map: "stormkeep",
            Gametype: "ctf",
            Position: "128.0 -64.0 32.0",
            Angles: "-4.5 90.0");

        string text = ScreenshotComments.FormatComment("  Shadow seam near red flag ramp\r\n  needs lightmap check  ", meta);

        Assert.Contains("# Screenshot: xonotic20261227120000-00.png", text);
        Assert.Contains("# Captured: 2026-12-27T12:00:00Z", text);
        Assert.Contains("# Map: stormkeep (ctf)", text);
        Assert.Contains("# Location: pos 128.0 -64.0 32.0 | ang -4.5 90.0", text);
        Assert.Contains("Shadow seam near red flag ramp\n  needs lightmap check", text);
    }

    [Fact]
    public void TryWriteComment_WritesPairedFileAndSkipsEmptyComments()
    {
        string shotPath = Path.Combine(_tempDir, "screenshots", "va_2026-12-27_12-00-00.png");
        var meta = new ScreenshotCommentMetadata("", new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc), Map: "catharsis", Gametype: "dm");

        // Blank / whitespace comment must not create a file.
        Assert.False(ScreenshotComments.TryWriteComment(shotPath, "   \n\t ", meta, out string emptyPath));
        Assert.False(File.Exists(emptyPath));

        // Real comment writes paired .txt file next to screenshot.
        Assert.True(ScreenshotComments.TryWriteComment(shotPath, "Lighting looks great here!", meta, out string writtenPath));
        Assert.Equal(Path.Combine(_tempDir, "screenshots", "va_2026-12-27_12-00-00.txt"), writtenPath);
        Assert.True(File.Exists(writtenPath));

        string content = File.ReadAllText(writtenPath);
        Assert.Contains("# Screenshot: va_2026-12-27_12-00-00.png", content);
        Assert.Contains("# Map: catharsis (dm)", content);
        Assert.Contains("Lighting looks great here!", content);
    }
}
