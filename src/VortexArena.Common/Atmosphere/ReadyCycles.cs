// Ready-made weather programs that a mapper can start from.
using System.Collections.Generic;

namespace VortexArena.Common.Atmosphere;

/// <summary>A named <see cref="WeatherCycle"/>.</summary>
public sealed record ReadyCycle(string Title, string Help, string Text);

public static class ReadyCycles
{
    public static IReadOnlyList<ReadyCycle> All { get; } =
    [
        new("Passing showers", "Dry spells with short rain.", "overcast:90 drizzle:40 rain:70 drizzle:30 clear:120 fade:20"),
        new("Storm rolls in", "Builds from calm to a thunderstorm and clears again.", "clear:120 overcast:60 rain:60 thunderstorm:120 drizzle:45 fade:25"),
        new("Winter day", "Light snow that grows to a blizzard.", "overcast:60 snow_light:90 snow:90 blizzard:75 snow_light:60 fade:25"),
        new("Restless volcano", "Quiet ash, then an eruption.", "haze:60 ashfall:120 eruption:60 embers:60 fade:15"),
        new("Toxic front", "Acid rain between banks of gas.", "swamp_gas:80 acid_rain:80 toxic_storm:60 swamp_gas:40 fade:20"),
        new("Desert wind", "Dust that thickens to a sandstorm.", "clear:90 dust:60 sandstorm:75 dust:45 fade:20"),
        new("Misty morning", "Fog that lifts and returns.", "fog:60 morning_mist:90 clear:150 morning_mist:60 fade:40"),
    ];
}
