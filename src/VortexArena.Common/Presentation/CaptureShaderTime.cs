using System.Text.RegularExpressions;

namespace VortexArena.Common.Presentation;

/// <summary>
/// [T65] The surface-shader clock under a video capture (planning/specs/video-capture.md §11.7).
///
/// <para>Q3 surface animation (tcMod scroll/turb/rotate/stretch/page, animMap flipbooks, deformVertexes) and the
/// other generated shaders that animate (water, warp-zone ripples, the modern particle process shader) read Godot's
/// built-in <c>TIME</c>. <c>TIME</c> counts every engine frame since the process started, and under Movie Maker every
/// frame has the same fixed step, so at a given clip frame it holds (frames before it) × step. The frames before the
/// capture's drive starts (boot, the loading curtain, loads that yield frames) differ between two renders of one
/// clip, so <c>TIME</c> at the clip would too, and the animated surfaces would be out of phase.</para>
///
/// <para>So while <see cref="PresentationDeterminism.Active"/>, every generated shader is rewritten at creation
/// (<see cref="Apply"/>) to read the global uniform <see cref="Uniform"/> instead of <c>TIME</c>, and the capture drive
/// publishes the drive plan's shader clock into it every frame (a product of the frame number: frames since the
/// seek / fps). Outside a capture the source is returned unchanged, so live play keeps Godot's clock untouched.</para>
/// </summary>
public static class CaptureShaderTime
{
    /// <summary>The global shader uniform the capture's shaders read in place of <c>TIME</c>.</summary>
    public const string Uniform = "va_capture_time";

    /// <summary>Godot's default <c>rendering/limits/time/time_rollover_secs</c>: <c>TIME</c> wraps here, and so does the
    /// capture clock (float32 seconds keep their precision).</summary>
    public const double RolloverSeconds = 3600.0;

    private static readonly Regex TimeToken = new(@"\bTIME\b", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary><paramref name="code"/> rewritten by <see cref="Rewrite"/> while capturing, otherwise unchanged.</summary>
    public static string Apply(string code) => PresentationDeterminism.Active ? Rewrite(code) : code;

    /// <summary>
    /// Replace every <c>TIME</c> token in a Godot shader source by <see cref="Uniform"/> and declare it as a global
    /// uniform after the header (the <c>shader_type</c> statement, and the <c>render_mode</c> statement when one
    /// follows it, so the declaration never sits between the two). A source without a <c>TIME</c> token, or without a
    /// <c>shader_type</c> statement to anchor the declaration to, is returned unchanged.
    /// </summary>
    public static string Rewrite(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (!TimeToken.IsMatch(code))
            return code;
        int type = code.IndexOf("shader_type", StringComparison.Ordinal);
        int end = type < 0 ? -1 : code.IndexOf(';', type);
        if (end < 0)
            return code;
        int mode = code.IndexOf("render_mode", end, StringComparison.Ordinal);
        if (mode >= 0 && code.AsSpan(end + 1, mode - end - 1).Trim().IsEmpty && code.IndexOf(';', mode) is > 0 and var modeEnd)
            end = modeEnd;
        string body = TimeToken.Replace(code[(end + 1)..], Uniform);
        return code[..(end + 1)] + "\nglobal uniform float " + Uniform + ";" + body;
    }

    /// <summary>The value published for a capture clock of <paramref name="seconds"/> (wrapped like <c>TIME</c>).</summary>
    public static float Publish(double seconds)
        => double.IsFinite(seconds) && seconds > 0 ? (float)(seconds % RolloverSeconds) : 0f;
}
