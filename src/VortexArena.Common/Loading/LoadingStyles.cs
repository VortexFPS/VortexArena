using System;
using System.Collections.Generic;
using VortexArena.Common.Services;

namespace VortexArena.Common.Loading;

/// <summary>What the loading screen looks like. The numbers are saved in player profiles: keep them stable.</summary>
public enum LoadingStyle
{
    /// <summary>The map darkened and blurred behind a wide banner with the match on it.</summary>
    TacticalMatchCard = 0,
    /// <summary>The map as it is, with the match told in the corners and a thin bar on the bottom edge.</summary>
    MinimalEsportsFrame = 1,
}

/// <summary>
/// The <c>cl_loading_style</c> setting: its name, default, help and choices. The loading screen, the settings page and
/// the tests all read it from here, so none of them can offer or accept a value the others do not know.
/// </summary>
public static class LoadingStyles
{
    public const string Cvar = "cl_loading_style";
    public const LoadingStyle Default = LoadingStyle.TacticalMatchCard;

    public const string SettingLabel = "Loading screen";
    public const string SettingHelp = "What is shown while a match loads. The match card tells you the most. The minimal frame leaves the picture of the map clear.";

    /// <summary>The choices of the settings row, as (label, saved value).</summary>
    public static IReadOnlyList<(string Label, string Value)> Options { get; } = new[]
    {
        ("Tactical match card", "0"),
        ("Minimal frame", "1"),
    };

    public static void Register(ICvarService cvars) =>
        cvars.Register(Cvar, ((int)Default).ToString(System.Globalization.CultureInfo.InvariantCulture), CvarFlags.Save,
            "how the loading screen looks: 0 a banner with the match over a darkened picture of the map, 1 the clear picture with the match in the corners");

    public static LoadingStyle Current(ICvarService cvars) => FromValue(cvars.GetFloat(Cvar));

    /// <summary>The style a saved value stands for. A value from a newer or broken profile is the default.</summary>
    public static LoadingStyle FromValue(float value) => value switch
    {
        0f => LoadingStyle.TacticalMatchCard,
        1f => LoadingStyle.MinimalEsportsFrame,
        _ => Default,
    };
}
