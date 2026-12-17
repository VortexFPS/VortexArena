using System;

namespace VortexArena.Common.Config;

/// <summary>Renderer-agnostic 3D upscaler mode chosen from <c>r_upscaler</c>.</summary>
public enum RenderUpscalerMode
{
    Bilinear = 0,
    Fsr = 1,
    Fsr2 = 2,
}

/// <summary>Resolved 3D render-scale state for one playable match viewport.</summary>
public readonly record struct RenderScaleSettings(float Scale, RenderUpscalerMode Mode, bool DisableMsaa);

/// <summary>
/// Godot-free resolution-scaling and upscaler selection policy backing <c>GameRenderScale</c>.
/// Keeps clamping, native-resolution bypass, non-Forward+ fallback, and FSR 2.2 MSAA handling
/// deterministic and unit-testable without a Godot runtime.
/// </summary>
public static class RenderScalePolicy
{
    public const float MinScale = 0.5f;
    public const float MaxScale = 1.0f;

    /// <summary>
    /// Resolve effective 3D render scale, upscaler mode, and MSAA override from raw cvar values.
    /// Non-finite or non-positive scales revert to native (1.0); other values clamp to [0.5, 1.0].
    /// Native resolution always bypasses upscalers (including FSR 2.2 jitter/TAA). Non-Forward+
    /// renderers safely fall back to bilinear without altering the stored cvar preference.
    /// </summary>
    public static RenderScaleSettings Resolve(float rawScale, float rawUpscaler, bool supportsFsr)
    {
        float scale = !float.IsFinite(rawScale) || rawScale <= 0f
            ? MaxScale
            : System.Math.Clamp(rawScale, MinScale, MaxScale);

        // FSR 2.2 at 100% still jitters and runs temporal AA. Native must bypass it entirely.
        RenderUpscalerMode mode = scale < MaxScale && supportsFsr
            ? rawUpscaler switch
            {
                1f => RenderUpscalerMode.Fsr,
                2f => RenderUpscalerMode.Fsr2,
                _ => RenderUpscalerMode.Bilinear,
            }
            : RenderUpscalerMode.Bilinear;

        // FSR 2.2 already anti-aliases; disable MSAA while FSR 2.2 is active.
        bool disableMsaa = mode == RenderUpscalerMode.Fsr2;
        return new RenderScaleSettings(scale, mode, disableMsaa);
    }
}
