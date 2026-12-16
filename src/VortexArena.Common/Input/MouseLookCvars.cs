using System;
using VortexArena.Common.Services;

namespace VortexArena.Common.Input;

/// <summary>
/// Client-side DarkPlaces mouse-look cvars. Never use the ambient Api.Cvars here:
/// on a local listen server it can point to the server's private configuration,
/// while the player's input settings live in the client/menu configuration.
/// </summary>
public static class MouseLookCvars
{
    /// <summary>The DP sensitivity multiplier, with the existing fallback for an unset/zero value.</summary>
    public static float Sensitivity(ICvarService clientCvars)
    {
        float value = clientCvars.GetFloat("sensitivity");
        return value > 0f ? value : 3f;
    }

    /// <summary>DP m_yaw in degrees per mouse count.</summary>
    public static float Yaw(ICvarService clientCvars)
    {
        float value = clientCvars.GetFloat("m_yaw");
        return value != 0f ? value : 0.022f;
    }

    /// <summary>
    /// DP m_pitch in degrees per mouse count (negative inverts Y).
    /// Previous builds archived +/-1 as a sign-only flag; normalize those
    /// values to +/-0.022 rather than interpreting them as degrees per count.
    /// </summary>
    public static float Pitch(ICvarService clientCvars)
    {
        float value = clientCvars.GetFloat("m_pitch");
        if (value == 0f) return 0.022f;
        if (MathF.Abs(value) >= 0.5f) return value < 0f ? -0.022f : 0.022f;
        return value;
    }
}
