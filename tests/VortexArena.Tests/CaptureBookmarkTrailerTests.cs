using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Net;
using VortexArena.Net.Capture;
using VortexArena.Net.Demo;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T65 x T78] <c>--capture-bookmark</c> / <c>capture bookmark</c> resolve against the format-v3 marker trailer
/// (<see cref="DemoTrailerCaptureMarkers"/>): the marks a recording took come back as capture markers on the same
/// clock <c>demo_bookmark_next</c> seeks with, and the §17.4 window falls around them.
/// </summary>
public sealed class CaptureBookmarkTrailerTests : IDisposable
{
    private const float TickRate = 72f;
    private const float TickDt = 1f / TickRate;
    private const float T0 = 10f; // the recording starts mid-match: demo seconds are NOT server seconds

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "va-capture-bookmark-" + Guid.NewGuid().ToString("N"));

    public CaptureBookmarkTrailerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private static Dictionary<int, NetEntityState> Scene(int tick) => new()
    {
        [1] = new NetEntityState
        {
            EntNum = 1, Kind = NetEntityKind.Player, ModelIndex = 3, Origin = new Vector3(tick * 4f, 0, 16), Health = 100,
            Model = "models/player/erebus.iqm",
        },
    };

    /// <summary>72 s of demo: a kill at tick 720 (10 s), user bookmarks at 1440 (20 s, "nice") and 2880 (40 s).</summary>
    private string RecordDemo(bool finalize = true)
    {
        string path = Path.Combine(_dir, "match.xgd");
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite))
        {
            var header = new DemoHeaderInfo { BuildParity = 0xC0FFEE, TickRate = TickRate, MapName = "catharsis", Gametype = "dm" };
            var rec = new DemoRecorder(fs, header, 2f, leaveOpen: true);
            for (int t = 0; t <= 72 * 72; t++)
            {
                rec.RecordTick(T0 + t * TickDt, Scene(t));
                if (t == 720) rec.AddMarker(DemoMarkerKind.Kill, "A fragged B", authorNetId: 9);
                if (t == 1440) rec.AddMarker(DemoMarkerKind.UserBookmark, "nice", authorNetId: 2);
                if (t == 2880) rec.AddMarker(DemoMarkerKind.UserBookmark, "", authorNetId: 2);
            }
            if (finalize)
                rec.Stop();
        }
        return path;
    }

    [Fact]
    public void User_Bookmarks_Come_Back_On_The_Playhead_Clock()
    {
        string path = RecordDemo();
        IReadOnlyList<CaptureMarker> marks = DemoTrailerCaptureMarkers.Instance.Load(path);

        Assert.Equal(2, marks.Count); // the kill is an automatic moment, not a bookmark
        Assert.Equal(20.0, marks[0].Seconds, 2);
        Assert.Equal("nice", marks[0].Label);
        Assert.Equal(40.0, marks[1].Seconds, 2);

        // The same instants the replay's demo_bookmark_next seeks around.
        using var fs = File.OpenRead(path);
        using var pb = new DemoPlayback(fs, leaveOpen: true);
        var userMarks = pb.Markers.Where(m => m.Source == DemoMarkerSource.User).ToList();
        Assert.Equal(userMarks.Select(m => m.Id), marks.Select(m => m.Id));
        for (int i = 0; i < marks.Count; i++)
            Assert.Equal(pb.MarkerSeconds(userMarks[i]), marks[i].Seconds, 6);
    }

    [Fact]
    public void IncludeAutomatic_Adds_The_Recorders_Moments()
    {
        string path = RecordDemo();
        IReadOnlyList<CaptureMarker> marks = new DemoTrailerCaptureMarkers { IncludeAutomatic = true }.Load(path);
        Assert.Equal(3, marks.Count);
        Assert.Equal("A fragged B", marks[0].Label);
        Assert.Equal(10.0, marks[0].Seconds, 2);
    }

    [Theory]
    [InlineData("#1", 10.0, 25.0)]   // first bookmark in time, pre 10 / post 5
    [InlineData("#2", 30.0, 45.0)]
    [InlineData("nice", 10.0, 25.0)] // by label
    public void Capture_Window_Falls_Around_A_Trailer_Bookmark(string key, double start, double end)
    {
        string path = RecordDemo();
        IReadOnlyList<CaptureMarker> marks = DemoTrailerCaptureMarkers.Instance.Load(path);
        Assert.True(CaptureWindow.Resolve(null, key, 72.0, marks, 10, 5, out CaptureTimeRange window, out string? error), error);
        Assert.Equal(start, window.Start, 2);
        Assert.Equal(end, window.End, 2);
    }

    [Fact]
    public void Bookmark_Ids_Are_The_Recorders()
    {
        string path = RecordDemo();
        IReadOnlyList<CaptureMarker> marks = DemoTrailerCaptureMarkers.Instance.Load(path);
        string id = marks[1].Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(CaptureWindow.Resolve(null, id, 72.0, marks, 10, 5, out CaptureTimeRange window, out string? error), error);
        Assert.Equal(30.0, window.Start, 2);
    }

    [Fact]
    public void The_Runner_Host_Reads_The_Trailer()
    {
        string path = RecordDemo();
        var host = new ProcessCaptureRunnerHost("/nonexistent/game", _ => (true, 72.0, null), DemoTrailerCaptureMarkers.Instance);
        Assert.Equal(2, host.LoadMarkers(path).Count);
    }

    [Fact]
    public void No_Trailer_Or_No_File_Means_No_Bookmarks_Not_A_Crash()
    {
        string truncated = RecordDemo(finalize: false);
        Assert.Empty(DemoTrailerCaptureMarkers.Instance.Load(truncated));
        Assert.Empty(DemoTrailerCaptureMarkers.Instance.Load(Path.Combine(_dir, "missing.xgd")));
        string junk = Path.Combine(_dir, "junk.xgd");
        File.WriteAllBytes(junk, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        Assert.Empty(DemoTrailerCaptureMarkers.Instance.Load(junk));

        Assert.False(CaptureWindow.Resolve(null, "1", 72.0, DemoTrailerCaptureMarkers.Instance.Load(truncated), 10, 5,
            out _, out string? error));
        Assert.Contains("no bookmarks", error);
    }
}
