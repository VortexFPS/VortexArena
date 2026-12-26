using static VortexArena.Common.Atmosphere.AtmoDef;

namespace VortexArena.Common.Atmosphere;

/// <summary>What falls from the sky. The order is part of the saved format.</summary>
public enum PrecipKind { None, Rain, AcidRain, Snow, Sleet, Hail, Ash, Embers, Dust, Leaves, Petals, Spores }

/// <summary>Every tunable value of the weather.</summary>
public static class WeatherSchema
{
    public const string Fall = "Rain, snow and dust";
    public const string Ground = "On the ground";
    public const string Air = "Fog";
    public const string Sky = "Sky and lightning";

    public static AtmoSchema Schema { get; } = new(
    [
        E("fall", "What falls", Fall, 0, "Kind of precipitation or airborne dust.",
            "none", "rain", "acid-rain", "snow", "sleet", "hail", "ash", "embers", "dust", "leaves", "petals", "spores"),
        N("amount", "Amount", Fall, 0, 1, 0.5f, "", "How much falls."),
        N("size", "Size", Fall, 0.3f, 3, 1, "×", "Size of drops and flakes."),
        N("speed", "Fall speed", Fall, 0.2f, 3, 1, "×", "Compared with the natural speed for its kind."),
        C("tint", "Colour", Fall, "ffffff", "Tints the drops and flakes."),
        N("mix", "Embers in the ash", Fall, 0, 1, 0, "", "Share of glowing embers, for ash."),
        N("wind", "Wind speed", Fall, 0, 40, 3, "m/s", "Slants the rain and blows flakes along."),
        N("wind_az", "Wind direction", Fall, 0, 360, 30, "°", "Direction the wind blows toward."),
        N("gusts", "Gusts", Fall, 0, 1, 0.3f, "", "How unsteady the wind is."),

        N("wet", "Wetness", Ground, 0, 1, 0, "", "Darkens open ground and makes it shine."),
        N("puddles", "Puddles", Ground, 0, 1, 0, "", "Water that collects in low places."),
        N("ripples", "Ripples", Ground, 0, 1, 0.6f, "", "Rings where drops hit the puddles."),
        N("cover", "Snow or ash cover", Ground, 0, 1, 0, "", "How much lies on open ground."),
        C("cover_tint", "Cover colour", Ground, "f0f4fc", "Colour of the layer on the ground."),
        N("glow", "Puddle glow", Ground, 0, 1, 0, "", "Glowing puddles, for acid."),
        C("water_tint", "Puddle colour", Ground, "10161a", "Colour of deep puddles."),

        N("fog", "Fog", Air, 0, 1, 0, "", "How thick the fog is. One hides things at about 1500 units."),
        C("fog_tint", "Fog colour", Air, "aeb8c4", "Colour of the fog."),
        N("fog_low", "Ground fog", Air, 0, 1, 0, "", "Extra fog that lies near the floor."),
        N("fog_height", "Ground fog height", Air, 16, 1024, 160, "u", "Depth of the ground fog above the lowest open floor."),
        N("fog_drift", "Moving fog", Air, 0, 1, 0.5f, "", "Drifting banks instead of even fog. Needs the High setting."),

        N("overcast", "Overcast", Sky, 0, 1, 0, "", "Covers the sky with cloud."),
        C("overcast_tint", "Cloud colour", Sky, "7d8794", "Colour of the cloud cover."),
        N("dim", "Darkness", Sky, 0, 1, 0, "", "Darkens the map while the weather lasts."),
        N("lightning", "Lightning", Sky, 0, 1, 0, "", "How often lightning strikes. One is about every five seconds."),
        C("lightning_tint", "Lightning colour", Sky, "cfdcff", "Colour of the flash."),
        N("sound", "Sound", Sky, 0, 1, 0.8f, "", "Loudness of rain, wind and thunder."),
    ]);
}
