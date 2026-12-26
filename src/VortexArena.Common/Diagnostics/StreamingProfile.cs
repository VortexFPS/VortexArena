using System.Globalization;
using System.Text;

namespace VortexArena.Common.Diagnostics;

/// <summary>
/// Inclusive times from one profiler drain. Worker decode may overlap the main
/// thread, and a build may contain uploads. Never add these to estimate a frame.
/// </summary>
public struct StreamingProfile
{
    public const string CsvHeader = "stream_build_ms,predecode_ms,texture_prepare_ms,texture_upload_ms,texture_uploads," +
        "texture_max_ms,effect_spawn_ms,effect_spawns,effect_max_ms";
    private float _build, _decode, _prepare, _upload, _uploadMax, _effects, _effectMax;
    private int _uploads, _spawns;

    public void Add(string name, double milliseconds, double calls, double maximum)
    {
        switch (name)
        {
            case "stream.build": _build = (float)milliseconds; break;
            case "stream.predecode": _decode = (float)milliseconds; break;
            case "stream.prepare": _prepare = (float)milliseconds; break;
            case "stream.upload":
                _uploads = (int)calls;
                _upload = (float)milliseconds;
                _uploadMax = (float)maximum;
                break;
            case "effects.spawn":
                _spawns = (int)calls;
                _effects = (float)milliseconds;
                _effectMax = (float)maximum;
                break;
        }
    }

    public readonly void AppendCsv(StringBuilder line)
    {
        var ci = CultureInfo.InvariantCulture;
        line.Append(ci, $"{_build:F3},{_decode:F3},{_prepare:F3},{_upload:F3},{_uploads},{_uploadMax:F3},");
        line.Append(ci, $"{_effects:F3},{_spawns},{_effectMax:F3}");
    }
}
