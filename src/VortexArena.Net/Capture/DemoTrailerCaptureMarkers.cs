using VortexArena.Net.Demo;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65/T78] The capture's marker source over the format-v3 marker trailer: opens the demo with the streaming
/// reader (header, keyframe index and trailer only; no frames are decoded) and turns each <see cref="DemoMarker"/>
/// into a <see cref="CaptureMarker"/> on the playhead's clock (<see cref="DemoMarker.DemoSeconds"/>, the same
/// conversion <c>demo_bookmark_next</c> seeks with), keeping the marker's own pre/post override.
///
/// By default only <see cref="DemoMarkerSource.User"/> marks are bookmarks, as for <c>demo_bookmark_next</c>
/// without <c>all</c>: <c>#1</c> is then the first thing a person marked, not the first kill. A v2 demo, a
/// crash-truncated one (no trailer) or an unreadable file yields no markers, and the resolver reports
/// "this demo has no bookmarks". The <c>.xgb</c> sidecar (T63) is not merged here because it does not exist yet.
/// </summary>
public sealed class DemoTrailerCaptureMarkers : ICaptureMarkerSource
{
    /// <summary>User bookmarks only.</summary>
    public static readonly DemoTrailerCaptureMarkers Instance = new();

    /// <summary>Also the recorder's automatic moments (kills, flag events, round edges), like <c>demo_markers all</c>.</summary>
    public bool IncludeAutomatic { get; init; }

    public IReadOnlyList<CaptureMarker> Load(string demoPath)
    {
        try
        {
            using var stream = new FileStream(demoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Load(stream);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                                       or ArgumentException or EndOfStreamException)
        {
            // The runner already read the header (TryReadDemo) and reports an unreadable demo itself.
            return Array.Empty<CaptureMarker>();
        }
    }

    /// <summary>The markers of a demo already open as a stream (left open).</summary>
    public IReadOnlyList<CaptureMarker> Load(Stream demo)
    {
        using var reader = new DemoFormat.Reader(demo, leaveOpen: true);
        double duration = reader.DurationSeconds;
        if (!(duration > 0) && reader.Header.DurationSeconds > 0f)
            duration = reader.Header.DurationSeconds;
        var markers = new List<CaptureMarker>(reader.Markers.Count);
        foreach (DemoMarker m in reader.Markers)
        {
            if (!IncludeAutomatic && m.Source != DemoMarkerSource.User)
                continue;
            markers.Add(new CaptureMarker(m.Id, m.DemoSeconds(reader.Header.TickRate, reader.FirstServerTime, duration),
                m.Label, m.PreSeconds, m.PostSeconds));
        }
        return markers;
    }
}
