using System;
using System.Numerics;

namespace VortexArena.Engine.Rendering;

/// <summary>
/// Pure, Godot-free math for Xonotic client post-processing effects (<c>hud_postprocessing_maxbluralpha</c>,
/// <c>hud_postprocessing_maxblurradius</c>, <c>r_damageblur</c>, <c>hud_powerup</c>) and viewmodel cvar
/// clamping (<c>r_drawviewmodel</c>, <c>cl_viewmodel_scale</c>).
/// </summary>
public static class PostProcessFxMath
{
    public const float MinViewModelScale = 0.25f;
    public const float MaxViewModelScale = 2.0f;
    public const float MaxBlurRadiusPx = 16f;
    public const float MaxDamageBlurAlpha = 0.85f;
    public const float MaxPowerupVignetteAlpha = 0.45f;

    // Xonotic powerup edge-tint colors (Strength blue, Shield magenta, Speed cyan-teal, Invisibility indigo).
    public static readonly Vector3 StrengthColor = new(0.25f, 0.45f, 1.0f);
    public static readonly Vector3 ShieldColor = new(1.0f, 0.25f, 0.95f);
    public static readonly Vector3 SpeedColor = new(0.10f, 1.0f, 0.84f);
    public static readonly Vector3 InvisibilityColor = new(0.55f, 0.65f, 1.0f);

    /// <summary>Resolved per-frame post-process parameters for the fullscreen overlay shader.</summary>
    public readonly record struct FrameParams(
        float BlurAlpha,
        float BlurRadiusPx,
        Vector3 VignetteColor,
        float VignetteAlpha)
    {
        public bool BlurActive => BlurAlpha > 0.001f && BlurRadiusPx > 0.05f;
        public bool VignetteActive => VignetteAlpha > 0.001f;
        public bool AnyActive => BlurActive || VignetteActive;
    }

    /// <summary>Clamp <c>cl_viewmodel_scale</c> into a sensible range (default 1.0 on non-finite/non-positive).</summary>
    public static float ClampViewModelScale(float raw)
    {
        if (!float.IsFinite(raw) || raw <= 0f)
            return 1f;
        return Math.Clamp(raw, MinViewModelScale, MaxViewModelScale);
    }

    /// <summary>
    /// Xonotic / DarkPlaces <c>r_drawviewmodel</c> visibility gate: 0 hides the viewmodel, 1 shows it in
    /// first-person only (hides in chase), 2+ shows it even while chase camera is active.
    /// </summary>
    public static bool ShouldDrawViewModel(int drawViewModelMode, bool chaseActive)
        => drawViewModelMode != 0 && (!chaseActive || drawViewModelMode >= 2);

    /// <summary>
    /// Compute damage/underwater blur alpha + radius and powerup screen-edge vignette tint for the current frame.
    /// Returns zeroed inactive parameters whenever the relevant cvars or gameplay inputs are zero.
    /// </summary>
    public static FrameParams Compute(
        bool postProcessingEnabled,
        float maxBlurAlpha,
        float maxBlurRadius,
        float damageBlurCvar,
        float powerupCvar,
        float damageFlash,
        float underwaterFraction,
        float strengthTimeLeft,
        float shieldTimeLeft,
        float speedTimeLeft,
        float invisTimeLeft,
        float clockSeconds)
    {
        float dmg = float.IsFinite(damageFlash) ? Math.Clamp(damageFlash, 0f, 1f) : 0f;
        float water = float.IsFinite(underwaterFraction) ? Math.Clamp(underwaterFraction, 0f, 1f) : 0f;

        float blurAlpha = 0f;
        if (postProcessingEnabled && float.IsFinite(maxBlurAlpha) && maxBlurAlpha > 0f)
        {
            float clampedMax = Math.Clamp(maxBlurAlpha, 0f, 1f);
            float damageBlur = dmg * clampedMax;
            float waterBlur = water * clampedMax;
            blurAlpha = MathF.Max(damageBlur, waterBlur);
        }

        if (float.IsFinite(damageBlurCvar) && damageBlurCvar > 0f && dmg > 0f)
        {
            float rDamageBlur = Math.Clamp(dmg * damageBlurCvar, 0f, MaxDamageBlurAlpha);
            if (rDamageBlur > blurAlpha)
                blurAlpha = rDamageBlur;
        }

        float blurRadius = float.IsFinite(maxBlurRadius) && maxBlurRadius > 0f
            ? Math.Clamp(maxBlurRadius, 0f, MaxBlurRadiusPx)
            : 8f;

        Vector3 vigColor = Vector3.Zero;
        float vigAlpha = 0f;
        if (float.IsFinite(powerupCvar) && powerupCvar > 0f)
        {
            int activeCount = 0;
            float maxRemaining = 0f;

            if (strengthTimeLeft > 0f)
            {
                vigColor += StrengthColor;
                activeCount++;
                maxRemaining = MathF.Max(maxRemaining, strengthTimeLeft);
            }
            if (shieldTimeLeft > 0f)
            {
                vigColor += ShieldColor;
                activeCount++;
                maxRemaining = MathF.Max(maxRemaining, shieldTimeLeft);
            }
            if (speedTimeLeft > 0f)
            {
                vigColor += SpeedColor;
                activeCount++;
                maxRemaining = MathF.Max(maxRemaining, speedTimeLeft);
            }
            if (invisTimeLeft > 0f)
            {
                vigColor += InvisibilityColor;
                activeCount++;
                maxRemaining = MathF.Max(maxRemaining, invisTimeLeft);
            }

            if (activeCount > 0)
            {
                vigColor /= activeCount;
                float strength = Math.Clamp(powerupCvar, 0f, 1.5f);
                // Gentle pulse in the final 5 seconds to signal imminent powerup expiry (matching HUD pulse window).
                float pulse = 1f;
                if (maxRemaining < 5f && float.IsFinite(clockSeconds))
                    pulse = 0.72f + 0.28f * MathF.Sin(clockSeconds * 8f);
                vigAlpha = Math.Clamp(strength * 0.35f * pulse, 0f, MaxPowerupVignetteAlpha);
            }
        }

        return new FrameParams(blurAlpha, blurAlpha > 0.001f ? blurRadius : 0f, vigColor, vigAlpha);
    }
}
