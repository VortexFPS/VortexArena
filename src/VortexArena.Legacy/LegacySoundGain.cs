using System;
using VortexArena.Common.Services;

namespace VortexArena.Legacy;

/// <summary>
/// How loud a sound of a legacy session is before distance, for the players used while the DarkPlaces mixer is off
/// (snd_main.c SND_Spatialize_WithSfx): the sound's own volume times the cvar of its channel
/// (<c>snd_staticvolume</c> or <c>snd_channelNvolume</c>), <c>volume</c> and <c>mastervolume</c>.
/// </summary>
public static class LegacySoundGain
{
    public const float SilentThreshold = 0.0001f;
    private const float Loudest = 4f;

    /// <summary>True when a linear gain is at or below the mute threshold (or non-finite) and playback should be skipped/stopped.</summary>
    public static bool IsSilent(float gain) => !(gain > SilentThreshold);

    private static readonly string[] ChannelCvars =
    {
        "snd_channel0volume", "snd_channel1volume", "snd_channel2volume", "snd_channel3volume", "snd_channel4volume",
        "snd_channel5volume", "snd_channel6volume", "snd_channel7volume", "snd_channel8volume", "snd_channel9volume",
    };

    /// <summary>The linear gain; never negative.</summary>
    public static float Linear(ICvarService cvars, float volume, int channel, bool isStatic = false)
    {
        float gain = Math.Clamp(volume, 0f, 1f);
        if (isStatic) gain *= Cvar(cvars, "snd_staticvolume", 1);
        else if ((uint)channel < (uint)ChannelCvars.Length) gain *= Cvar(cvars, ChannelCvars[channel], 1);
        return MathF.Max(0, gain * Cvar(cvars, "volume", 1) * Cvar(cvars, "mastervolume", 1));
    }

    /// <summary>The same gain in decibels, as a player takes it: silence is -80, and nothing is louder than four times.</summary>
    public static float Decibels(float gain) => !IsSilent(gain) ? 20f * MathF.Log10(MathF.Min(gain, Loudest)) : -80f;

    /// <summary>A cvar's number, or <paramref name="fallback"/> when it is missing, empty or not finite.</summary>
    public static float Cvar(ICvarService cvars, string name, float fallback) =>
        cvars.Has(name) && cvars.GetString(name).Length > 0 && cvars.GetFloat(name) is var value && float.IsFinite(value) ? value : fallback;
}
