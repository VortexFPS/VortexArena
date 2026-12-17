using System.Globalization;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] A requested span of demo time, as typed: <c>--capture-range 412.5-427.5</c>, <c>7:12-7:27</c>,
/// <c>412.5,427.5</c> (the spelling in video-capture.md §3b) or <c>7:12..7:27</c>. Times use the replay console's
/// own parser (<see cref="ReplayCommandParsing.TryParseTriggerTime"/>: seconds, m:ss, h:mm:ss), so a time read off
/// the control bar pastes straight in. Not clamped here: <see cref="CaptureWindow.Resolve"/> clamps to the demo.
/// </summary>
public readonly record struct CaptureTimeRange(double Start, double End)
{
    public static bool TryParse(string? text, out CaptureTimeRange range, out string? error)
    {
        range = default;
        error = null;
        string s = (text ?? "").Trim();
        string? a = null, b = null;
        int dots = s.IndexOf("..", StringComparison.Ordinal);
        if (dots > 0)
        {
            a = s[..dots];
            b = s[(dots + 2)..];
        }
        else
        {
            // ',' first (the spec spelling), then '-': a time never carries a sign, so the first '-' after the
            // first character is the separator.
            int sep = s.IndexOf(',');
            if (sep < 0)
                sep = s.IndexOf('-', 1 < s.Length ? 1 : 0);
            if (sep > 0)
            {
                a = s[..sep];
                b = s[(sep + 1)..];
            }
        }
        if (a is null || b is null
            || !ReplayCommandParsing.TryParseTriggerTime(a.Trim(), out double start)
            || !ReplayCommandParsing.TryParseTriggerTime(b.Trim(), out double end))
        {
            error = $"capture range '{text}' is not <start>-<end> in demo seconds or m:ss (e.g. 412.5-427.5, 6:52-7:07)";
            return false;
        }
        if (end <= start)
        {
            error = $"capture range '{text}' ends before it starts";
            return false;
        }
        range = new CaptureTimeRange(start, end);
        return true;
    }

    public double Length => End - Start;

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Start:0.###}-{End:0.###}");
}

/// <summary>
/// [T65] A bookmark as the capture path needs it (demo-replay §17.3, reduced to the fields a clip uses): a stable
/// id, the marked moment in demo seconds, a label, and the per-mark pre/post override (0 = use the cvars). The
/// marker trailer (format v3, T78) and the <c>.xgb</c> sidecar (T63) are the real sources; they reach the capture
/// through <see cref="ICaptureMarkerSource"/>.
/// </summary>
public readonly record struct CaptureMarker(uint Id, double Seconds, string Label, double PreSeconds = 0, double PostSeconds = 0);

/// <summary>
/// [T65] Where bookmarks come from: the v3 marker trailer (<see cref="DemoTrailerCaptureMarkers"/>, T78) today, the
/// <c>.xgb</c> sidecar (T63) later. The capture resolves <c>--capture-bookmark</c> against whatever they produce
/// without a second implementation of the §17.4 window rule.
/// </summary>
public interface ICaptureMarkerSource
{
    /// <summary>Every bookmark of the demo at <paramref name="demoPath"/>, trailer and sidecar merged.</summary>
    IReadOnlyList<CaptureMarker> Load(string demoPath);
}

/// <summary>[T65] A source with no bookmarks (tests; a host with no demo to read). The game uses
/// <see cref="DemoTrailerCaptureMarkers"/>.</summary>
public sealed class NoCaptureMarkers : ICaptureMarkerSource
{
    public static readonly NoCaptureMarkers Instance = new();
    public IReadOnlyList<CaptureMarker> Load(string demoPath) => Array.Empty<CaptureMarker>();
}

/// <summary>
/// [T65] Turns a job's "what" into the exact demo-time window a render covers (spec §3b, §17.4, §17.6).
/// </summary>
public static class CaptureWindow
{
    /// <summary>
    /// Resolve the window. Order: an explicit range; else a bookmark (<c>[mark − pre, mark + post]</c>, the mark's
    /// own override winning over the cvars); else the whole demo. Always clamped to <c>[0, duration]</c>. An unknown
    /// bookmark, or a window that is empty after clamping, is an error: never a silent whole-demo capture.
    /// </summary>
    public static bool Resolve(CaptureTimeRange? range, string? bookmark, double durationSeconds,
        IReadOnlyList<CaptureMarker> markers, double pre, double post, out CaptureTimeRange window, out string? error)
    {
        window = default;
        error = null;
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0)
        {
            error = "the demo has no playable length";
            return false;
        }

        double start, end;
        if (range is { } r)
        {
            start = r.Start;
            end = r.End;
        }
        else if (bookmark is not null)
        {
            if (!TryFindMarker(bookmark, markers, out CaptureMarker mark, out error))
                return false;
            double p = mark.PreSeconds > 0 ? mark.PreSeconds : pre;
            double q = mark.PostSeconds > 0 ? mark.PostSeconds : post;
            start = mark.Seconds - p;
            end = mark.Seconds + q;
        }
        else
        {
            start = 0;
            end = durationSeconds;
        }

        start = Math.Clamp(start, 0, durationSeconds);
        end = Math.Clamp(end, 0, durationSeconds);
        if (end <= start)
        {
            error = string.Create(CultureInfo.InvariantCulture,
                $"the capture window {start:0.###}-{end:0.###}s is empty inside a {durationSeconds:0.###}s demo");
            return false;
        }
        window = new CaptureTimeRange(start, end);
        return true;
    }

    /// <summary>
    /// Find a bookmark by <c>name|index</c>: a whole number is the marker's stable id (§17.3, the number in the
    /// automatic "Bookmark 3" label); <c>#N</c> is the N-th mark in time order (1-based); anything else matches
    /// a label, case-insensitively, and must match exactly one.
    /// </summary>
    public static bool TryFindMarker(string key, IReadOnlyList<CaptureMarker> markers, out CaptureMarker mark,
        out string? error)
    {
        mark = default;
        error = null;
        string k = key.Trim();
        if (markers.Count == 0)
        {
            error = $"bookmark '{k}' not found: this demo has no bookmarks";
            return false;
        }
        if (k.StartsWith('#') && int.TryParse(k.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int nth))
        {
            var ordered = markers.OrderBy(m => m.Seconds).ThenBy(m => m.Id).ToList();
            if (nth >= 1 && nth <= ordered.Count)
            {
                mark = ordered[nth - 1];
                return true;
            }
            error = $"bookmark {k} not found: the demo has {ordered.Count} bookmark(s)";
            return false;
        }
        if (uint.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out uint id))
        {
            foreach (CaptureMarker m in markers)
                if (m.Id == id)
                {
                    mark = m;
                    return true;
                }
            error = $"bookmark id {id} not found (ids: {string.Join(", ", markers.Select(m => m.Id))})";
            return false;
        }
        var byLabel = markers.Where(m => string.Equals(m.Label.Trim(), k, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byLabel.Count == 1)
        {
            mark = byLabel[0];
            return true;
        }
        error = byLabel.Count == 0
            ? $"bookmark '{k}' not found (labels: {string.Join(", ", markers.Select(m => $"\"{m.Label}\""))})"
            : $"bookmark '{k}' is ambiguous: ids {string.Join(", ", byLabel.Select(m => m.Id))} share that label; use the id";
        return false;
    }
}
