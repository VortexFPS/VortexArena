using System;
using System.Collections.Generic;
using System.Globalization;
using VortexArena.Common.Services;

namespace VortexArena.Legacy;

/// <summary>
/// Audio settings shared between the player's Vortex configuration and a legacy session's mixer:
/// volumes plus attenuation, spatialization, and DSP preferences (<c>snd_soundradius</c>,
/// <c>snd_attenuation_exponent</c>, <c>snd_attenuation_decibel</c>, <c>snd_waterfx</c>,
/// <c>snd_softclip</c>, etc.). Only finite numeric values cross.
/// </summary>
public static class LegacyAudioCvars
{
    private static readonly HashSet<string> ExtraAudioSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "snd_soundradius",
        "snd_attenuation_exponent",
        "snd_attenuation_decibel",
        "snd_waterfx",
        "snd_softclip",
        "snd_mutewhenidle",
        "snd_swapstereo",
        "snd_spatialization_occlusion",
        "snd_spatialization_control",
        "snd_spatialization_min",
        "snd_spatialization_max",
        "snd_spatialization_min_radius",
        "snd_spatialization_max_radius",
        "snd_spatialization_power",
    };

    public static bool IsVolumeSetting(string name) =>
        name.Equals("mastervolume", StringComparison.OrdinalIgnoreCase)
        || name.Equals("volume", StringComparison.OrdinalIgnoreCase)
        || name.Equals("bgmvolume", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("snd_", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith("volume", StringComparison.OrdinalIgnoreCase));

    public static bool IsAudioSetting(string name) =>
        IsVolumeSetting(name) || ExtraAudioSettings.Contains(name);

    /// <returns>True if the destination store's value was changed.</returns>
    public static bool Copy(ICvarService player, ICvarService session, string name)
    {
        if (!IsAudioSetting(name) || !player.Has(name) || !session.Has(name))
            return false;

        string value = player.GetString(name);
        if (value.Length is 0 or > 64
            || !float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float number)
            || !float.IsFinite(number)
            || session.GetString(name) == value)
            return false;

        session.Set(name, value);
        return true;
    }
}
