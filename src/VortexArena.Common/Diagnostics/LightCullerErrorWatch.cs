using System;

namespace VortexArena.Common.Diagnostics;

/// <summary>
/// The Godot-free half of the light-culler error watch (game/client/LightCullerErrorWatch.cs): which engine
/// errors it reacts to, and how often it reports. Kept here so both rules are unit-tested.
/// </summary>
public static class LightCullerErrorMatch
{
    /// <summary>
    /// True for Godot's <c>Condition "!res" is true</c> error from <c>RenderingLightCuller::prepare_camera</c>
    /// (servers/rendering/rendering_light_culler.cpp). The function name arrives as the compiler's
    /// <c>__FUNCTION__</c>: MSVC includes the class (<c>RenderingLightCuller::prepare_camera</c>), GCC and Clang
    /// do not (<c>prepare_camera</c>). The file check keeps an unrelated <c>prepare_camera</c> elsewhere in the
    /// engine out; an empty file is accepted, since the function name alone is already specific.
    /// </summary>
    public static bool IsPrepareCameraError(string? function, string? file)
    {
        if (string.IsNullOrEmpty(function))
            return false;
        bool fn = function == "prepare_camera" || function.EndsWith("::prepare_camera", StringComparison.Ordinal);
        if (!fn)
            return false;
        return string.IsNullOrEmpty(file) || file.Contains("rendering_light_culler", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Turns a running count of matched errors into report decisions, on the main thread. The light-culler error
/// comes in bursts (dozens in the frames after a map load), and each full report walks every camera in the
/// scene, so only the first <c>fullReports</c> polls that saw new errors get a full report; after that, one
/// summary line each time the total crosses a multiple of <c>summaryEvery</c>.
/// </summary>
public sealed class ErrorBurstThrottle
{
    public enum Decision { None, Full, Summary }

    private readonly int _fullReports;
    private readonly long _summaryEvery;
    private long _seen;
    private int _fulls;

    public ErrorBurstThrottle(int fullReports, long summaryEvery)
    {
        if (fullReports < 0) throw new ArgumentOutOfRangeException(nameof(fullReports));
        if (summaryEvery < 1) throw new ArgumentOutOfRangeException(nameof(summaryEvery));
        _fullReports = fullReports;
        _summaryEvery = summaryEvery;
    }

    /// <summary>Errors accounted for by earlier calls to <see cref="Next"/>.</summary>
    public long Seen => _seen;

    /// <summary>Full reports made so far.</summary>
    public int FullReports => _fulls;

    /// <summary>
    /// Call once per poll with the total number of matched errors so far (it only ever grows). Returns what to
    /// report for the errors that arrived since the previous call; <see cref="Decision.None"/> when there were
    /// none, or when they fall inside a quiet stretch.
    /// </summary>
    public Decision Next(long total)
    {
        if (total <= _seen)
            return Decision.None;
        long before = _seen;
        _seen = total;
        if (_fulls < _fullReports)
        {
            _fulls++;
            return Decision.Full;
        }
        return total / _summaryEvery > before / _summaryEvery ? Decision.Summary : Decision.None;
    }
}
