using System;
using System.Collections.Generic;
using System.IO;
using VortexArena.Net.Capture;
using Xunit;

namespace VortexArena.Tests.Capture;

/// <summary>[T65 x T75] The Demos menu's per-export settings dialog (<see cref="CaptureExportForm"/>): the settings
/// travel in the job, never through the capturevideo_* cvars.</summary>
public class CaptureExportFormTests
{
    private static readonly string Out = Path.Combine(Path.GetTempPath(), "va-export-out");

    private static CaptureSettings Cvars => new() { Fps = 30, Size = new CaptureSize(1280, 720), Format = CaptureFormat.Avi, Quality = 0.5f, Ffmpeg = "ff", PrerollSeconds = 2 };

    [Fact]
    public void Seeded_From_The_Cvars_And_The_Script()
    {
        CaptureExportForm f = CaptureExportForm.FromDefaults("/d/duel.xgd", Cvars, Out, "/s/take 1.xgcs");
        Assert.Equal((30, "1280x720", CaptureFormat.Avi, 0.5f), (f.Fps, f.Size, f.Format, f.Quality));
        Assert.Equal(CaptureExportSpan.Script, f.Span);
        Assert.Equal(CaptureExportCamera.Script, f.Camera);
        Assert.Equal("duel-take_1", f.OutputName);

        CaptureExportForm plain = CaptureExportForm.FromDefaults("/d/duel.dem", new CaptureSettings(), Out);
        Assert.Equal((CaptureExportSpan.WholeDemo, CaptureExportCamera.Auto, "duel"), (plain.Span, plain.Camera, plain.OutputName));
        Assert.Equal("window", plain.Size);
        Assert.Equal(CaptureFormat.Mp4, plain.Format); // no capturevideo_format: the spec's default
    }

    [Fact]
    public void Build_Carries_Every_Choice_Into_The_Job_And_Keeps_The_Rest_From_The_Cvars()
    {
        CaptureExportForm f = CaptureExportForm.FromDefaults("/d/duel.xgd", Cvars, Out, "/s/take.xgcs");
        f.Size = "1920x1080";
        f.Fps = 60;
        f.Format = CaptureFormat.Mp4;
        f.Quality = 0.9f;
        CaptureJob job = f.Build(out string? error)!;
        Assert.Null(error);
        Assert.Equal(Path.Combine(Out, "duel-take.mp4"), job.Output);
        Assert.Equal(new CaptureSize(1920, 1080), job.Settings.Size);
        Assert.Equal((60, CaptureFormat.Mp4, 0.9f), (job.Settings.Fps, job.Settings.Format, job.Settings.Quality));
        Assert.Equal(new CaptureView(CaptureViewKind.Script, Path.GetFullPath("/s/take.xgcs")), job.Settings.View);
        Assert.Null(job.Range);                    // the runner trims a script job with no range to the script's span
        Assert.Null(job.Bookmark);
        Assert.Equal(("ff", 2.0), (job.Settings.Ffmpeg, job.Settings.PrerollSeconds)); // untouched cvar settings

        // Through the runner's job file and back: nothing is lost on the way to the render child.
        string json = CaptureJobFile.Write(new[] { job });
        Assert.True(CaptureJobFile.TryParse(json, Out, new CaptureSettings(), p => p, out List<CaptureJob> parsed, out List<string> errors),
            string.Join("; ", errors));
        Assert.Equal(job.Settings.Size, parsed[0].Settings.Size);
        Assert.Equal(job.Settings.Fps, parsed[0].Settings.Fps);
        Assert.Equal(job.Settings.View, parsed[0].Settings.View);
    }

    [Fact]
    public void Spans_Map_To_Range_Bookmark_Or_The_Whole_Demo()
    {
        CaptureExportForm f = CaptureExportForm.FromDefaults("/d/duel.xgd", Cvars, Out, "/s/take.xgcs");
        f.Span = CaptureExportSpan.Range;
        f.RangeFrom = "1:05";
        f.RangeTo = "75.5";
        Assert.Equal(new CaptureTimeRange(65, 75.5), f.Build(out _)!.Range);
        f.RangeTo = "60";
        Assert.Null(f.Build(out string? error));
        Assert.Contains("after", error);

        f.Span = CaptureExportSpan.Bookmark;
        f.Bookmark = "#2";
        CaptureJob bm = f.Build(out _)!;
        Assert.Equal(("#2", (CaptureTimeRange?)null), (bm.Bookmark, bm.Range));
        f.Bookmark = " ";
        Assert.Null(f.Build(out error));

        // The whole demo with a script camera: an explicit range (a script job with none is cut to the script).
        f.Span = CaptureExportSpan.WholeDemo;
        Assert.Equal(CaptureExportForm.WholeDemoRange, f.Build(out _)!.Range);
        f.Camera = CaptureExportCamera.Action;
        CaptureJob action = f.Build(out _)!;
        Assert.Null(action.Range);
        Assert.Equal(new CaptureView(CaptureViewKind.Director, "action"), action.Settings.View);
        f.Span = CaptureExportSpan.Script;
        Assert.Null(f.Build(out error));            // the script's span needs the script as the camera
        Assert.Contains("script", error);
        Assert.True(CaptureWindow.Resolve(CaptureExportForm.WholeDemoRange, null, 42, Array.Empty<CaptureMarker>(), 0, 0,
            out CaptureTimeRange w, out _));
        Assert.Equal(new CaptureTimeRange(0, 42), w);
    }

    [Theory]
    [InlineData("big", 60, "0.5", "", null)]
    [InlineData("1920x1080", 0, "0.5", "", "fps")]
    [InlineData("1920x1080", 241, "0.5", "", "fps")]
    [InlineData("19x", 60, "0.5", "", "WxH")]
    [InlineData("1920x1080", 60, "1.5", "", "quality")]
    [InlineData("1920x1080", 60, "0.5", "../up", "plain file name")]
    [InlineData("1920x1080", 60, "0.5", "clip.avi", "ends in .avi")]
    public void Bad_Settings_Are_Refused_With_The_Reason(string size, int fps, string quality, string name, string? expect)
    {
        CaptureExportForm f = CaptureExportForm.FromDefaults("/d/duel.xgd", Cvars, Out);
        f.Format = CaptureFormat.Mp4;
        f.Size = size == "big" ? "window" : size;
        f.Fps = fps;
        f.Quality = float.Parse(quality, System.Globalization.CultureInfo.InvariantCulture);
        if (name.Length > 0)
            f.OutputName = name;
        CaptureJob? job = f.Build(out string? error);
        if (expect is null)
        {
            Assert.NotNull(job);
            return;
        }
        Assert.Null(job);
        Assert.Contains(expect, error);
    }

    [Fact]
    public void Script_Camera_Without_A_Script_Is_Refused_And_A_Matching_Extension_Is_Kept()
    {
        CaptureExportForm f = CaptureExportForm.FromDefaults("/d/duel.xgd", Cvars, Out);
        f.Camera = CaptureExportCamera.Script;
        Assert.Null(f.Build(out string? error));
        Assert.Contains("script", error);
        f.Camera = CaptureExportCamera.Auto;
        f.Format = CaptureFormat.Ogv;
        f.OutputName = "clip.ogv";
        Assert.Equal(Path.Combine(Out, "clip.ogv"), f.Build(out _)!.Output);
        Assert.StartsWith("clip.ogv · ", f.Describe());
        f.OutputName = "clip";
        Assert.StartsWith("clip.ogv · ", f.Describe());
    }
}

/// <summary>[T75] A .dem from the game's file system is staged as a file the capture runner can open.</summary>
public class CaptureDemoStagingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "va-stage-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void Same_Content_Reuses_One_File_And_Same_Names_With_Other_Content_Do_Not_Collide()
    {
        byte[] a = { 1, 2, 3 }, b = { 4, 5, 6, 7 };
        string? first = CaptureDemoStaging.Stage(a, "duel.dem", _dir, out string? e1);
        Assert.Null(e1);
        Assert.True(File.Exists(first));
        DateTime written = File.GetLastWriteTimeUtc(first!);
        Assert.Equal(first, CaptureDemoStaging.Stage(a, "duel.dem", _dir, out _));
        Assert.Equal(written, File.GetLastWriteTimeUtc(first!));
        string? other = CaptureDemoStaging.Stage(b, "duel.dem", _dir, out _);
        Assert.NotEqual(first, other);
        Assert.Equal(b, File.ReadAllBytes(other!));
        Assert.Equal("duel.dem", Path.GetFileName(other));   // the name a script binds to is kept
        Assert.Equal("duel.dem", Path.GetFileName(first));
        Assert.Equal("x_y.dem", Path.GetFileName(CaptureDemoStaging.Stage(a, "../x y.dem", _dir, out _)!));
        Assert.Null(CaptureDemoStaging.Stage(ReadOnlySpan<byte>.Empty, "e.dem", _dir, out string? empty));
        Assert.NotNull(empty);
    }

    [Fact]
    public void A_Stream_Is_Staged_Like_Bytes_And_A_Too_Large_One_Leaves_Nothing_Behind()
    {
        byte[] demo = new byte[200_000];
        new Random(7).NextBytes(demo);
        string? fromBytes = CaptureDemoStaging.Stage(demo, "big.dem", _dir, out _);
        using (var stream = new MemoryStream(demo))
            Assert.Equal(fromBytes, CaptureDemoStaging.Stage(stream, "big.dem", _dir, out string? e));
        Assert.Equal(demo, File.ReadAllBytes(fromBytes!));

        using (var stream = new MemoryStream(demo))
            Assert.Null(CaptureDemoStaging.Stage(stream, "big.dem", _dir, out string? tooLarge, maxBytes: 100_000));
        // The size check can trigger (it could not with a span of at most 2^31 - 1 bytes against 2^31).
        Assert.True(CaptureDemoStaging.MaxBytes < int.MaxValue);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp", SearchOption.AllDirectories));
        Assert.Single(Directory.GetFiles(_dir, "*.dem", SearchOption.AllDirectories));
    }

    [Fact]
    public void Opening_The_Export_Again_Reuses_The_Staged_Copy_Without_Reading_The_Demo()
    {
        var cache = new CaptureDemoStagingCache();
        int staged = 0;
        (string?, string?) Stage()
        {
            staged++;
            return (CaptureDemoStaging.Stage(new byte[] { 1, 2, 3 }, "duel.dem", _dir, out string? error), error);
        }
        string? first = cache.GetOrStage("demos/duel.dem", Stage, out _);
        Assert.Equal(first, cache.GetOrStage("DEMOS/duel.dem", Stage, out _));
        Assert.Equal(1, staged);
        File.Delete(first!);                                 // the copy went away: staged again
        Assert.Equal(first, cache.GetOrStage("demos/duel.dem", Stage, out _));
        Assert.Equal(2, staged);
        Assert.Null(cache.GetOrStage("demos/other.dem", () => (null, "cannot read"), out string? failure));
        Assert.Equal("cannot read", failure);
    }
}

/// <summary>[T75] A .dem render child: launched on the legacy client, with the Xonotic data and nothing of the
/// parent's own legacy session.</summary>
public class LegacyDemoCaptureLaunchTests
{
    [Fact]
    public void A_Dem_Goes_To_The_Legacy_Client_And_The_Parents_Legacy_Session_Does_Not_Travel()
    {
        string[] parent =
        {
            "--legacy-data", "/xon/data", "--legacy-demo", "old.dem", "--legacy-menu", "--legacy-map", "dance",
            "--legacy-gametype", "dm", "--legacy-bots", "4", "--legacy-connect", "10.0.0.1", "--data", "/d",
        };
        Assert.Equal(new[] { "--legacy-data", "/xon/data", "--data", "/d" }, CaptureLaunch.Passthrough(parent));

        List<string> dem = CaptureLaunch.RenderChildArgs(parent, null, "/v/duel.DEM", "/v/x.capture-raw.avi", 60, default, "/v/j.json");
        int at = dem.IndexOf("--legacy-demo");
        Assert.True(at >= 0);
        Assert.Equal("/v/duel.DEM", dem[at + 1]);
        Assert.DoesNotContain("--playdemo", dem);
        Assert.Single(dem, a => a == "--legacy-demo");

        List<string> xgd = CaptureLaunch.RenderChildArgs(parent, null, "/v/duel.xgd", "/v/x.capture-raw.avi", 60, default, "/v/j.json");
        Assert.Contains("--playdemo", xgd);
        Assert.DoesNotContain("--legacy-demo", xgd);
    }

    [Fact]
    public void The_Capture_Owns_The_Legacy_Restart_And_Camera_Commands()
    {
        foreach (string c in new[] { "demo_restart", "camera_director", "camera_follow", "demo_seek", "campath_play" })
            Assert.True(CapturePlayheadGuard.Guards(c), c);
        Assert.False(CapturePlayheadGuard.Guards("demo_at"));
    }
}
