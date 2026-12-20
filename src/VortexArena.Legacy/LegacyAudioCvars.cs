using System;
using System.Globalization;
using VortexArena.Common.Services;

namespace VortexArena.Legacy;

/// <summary>
/// The narrow exception to the standalone legacy client's private cvar store: audio volumes
/// are player preferences, not server/gameplay state. Xonotic's mixer reads the session store,
/// while the native Audio tab updates the player's store. Mirror only these finite numeric
/// values in that direction, both at connection time and when the player moves a slider.
/// </summary>
public static class LegacyAudioCvars
{
    public static bool IsVolumeSetting(string name) =>
        name.Equals("mastervolume", StringComparison.OrdinalIgnoreCase)
        || name.Equals("volume", StringComparison.OrdinalIgnoreCase)
        || name.Equals("bgmvolume", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("snd_", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith("volume", StringComparison.OrdinalIgnoreCase));

    /// <returns>True if the legacy session's value was changed.</returns>
    public static bool Copy(ICvarService player, ICvarService session, string name)
    {
        if (!IsVolumeSetting(name) || !player.Has(name) || !session.Has(name))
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
