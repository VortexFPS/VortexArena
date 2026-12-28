// The blur half of DarkPlaces' post-processing shader (gl_rmain.c R_BlendView, shader_glsl.h MODE_POSTPROCESS),
// which Xonotic's client program (qcsrc/client/view.qc) drives through r_glsl_postprocess_uservec1.
using System;
using System.Globalization;
using VortexArena.Common.Services;

namespace VortexArena.Legacy.Presentation;

/// <summary>
/// Screen blur as a stock Xonotic client program asks for it: <c>hud_damage_blur</c> when hurt and
/// <c>hud_contents_blur</c> under water. The program works out how much itself, bounded by
/// <c>hud_postprocessing_maxblurradius</c> and <c>hud_postprocessing_maxbluralpha</c>, and leaves the result as
/// "radius alpha 0 0" in <c>r_glsl_postprocess_uservec1</c>. The native game has no blur when hurt.
/// </summary>
public static class LegacyPostProcess
{
    public const string DamageBlurCvar = "hud_damage_blur";
    public const string MaxAlphaCvar = "hud_postprocessing_maxbluralpha";

    // hud_damage_blur is a radius in pixels at a full flash, bounded by hud_postprocessing_maxblurradius (8).
    // 10 is what Xonotic uses for hud_contents_blur, 0.5 what its effects presets use for the bound on alpha.
    public const string DamageBlurOn = "10";
    private const string VisibleMaxAlpha = "0.5";

    // The values come from the server's program: more than this only costs, or reads far outside the picture.
    private const float RadiusLimit = 32f;

    /// <summary>Whether being hurt blurs the screen: the program needs a strength and an alpha to be let through.</summary>
    public static bool DamageBlurVisible(ICvarService cvars) =>
        cvars.GetFloat(DamageBlurCvar) > 0f && cvars.GetFloat(MaxAlphaCvar) > 0f;

    /// <summary>
    /// Turns the blur when hurt on or off. Turning it on lifts <see cref="MaxAlphaCvar"/> from 0, which would hide
    /// it; turning it off leaves that alone, because the blur under water is bounded by it too.
    /// </summary>
    public static void SetDamageBlur(ICvarService cvars, bool on)
    {
        cvars.Set(DamageBlurCvar, on ? DamageBlurOn : "0");
        if (on) LetBlurThrough(cvars);
    }

    public static void LetBlurThrough(ICvarService cvars)
    {
        if (!(cvars.GetFloat(MaxAlphaCvar) > 0f)) cvars.Set(MaxAlphaCvar, VisibleMaxAlpha);
    }

    /// <summary>The blur the session's cvars ask for this frame. False when there is nothing to draw.</summary>
    public static bool ReadBlur(ICvarService session, out float radius, out float alpha)
    {
        radius = alpha = 0f;
        if (session.GetFloat("r_glsl_postprocess") == 0f || session.GetFloat("r_glsl_postprocess_uservec1_enable") == 0f) return false;
        return ParseBlur(session.GetString("r_glsl_postprocess_uservec1"), out radius, out alpha);
    }

    /// <summary>Reads "radius alpha ...". Anything that is not two positive numbers is no blur.</summary>
    public static bool ParseBlur(string? vector, out float radius, out float alpha)
    {
        radius = alpha = 0f;
        ReadOnlySpan<char> rest = vector.AsSpan().Trim();
        int gap = rest.IndexOf(' ');
        if (gap <= 0 || !Number(rest[..gap], out float r)) return false;
        rest = rest[gap..].TrimStart();
        int end = rest.IndexOf(' ');
        if (!Number(end < 0 ? rest : rest[..end], out float a)) return false;
        if (r <= 0f || a <= 0f) return false;
        radius = MathF.Min(r, RadiusLimit);
        alpha = MathF.Min(a, 1f);
        return true;
    }

    private static bool Number(ReadOnlySpan<char> text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
}
