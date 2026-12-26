// The weather of the running match, and target_weather, the map entity that changes it.
using VortexArena.Common.Atmosphere;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// What the server tells every client about the weather. One short order covers a whole change or a whole cycle,
/// because clients work out each moment from the server's clock.
/// </summary>
public static class MapWeather
{
    /// <summary>Longest change, in seconds.</summary>
    public const float MaxFade = 600f;

    /// <summary>The weather the map starts with.</summary>
    public static WeatherOrder FromMap { get; private set; } = WeatherOrder.None;

    /// <summary>The weather now. Compare references to notice a change.</summary>
    public static WeatherOrder Order { get; private set; } = WeatherOrder.None;

    /// <summary>A map was loaded. Null when its worldspawn says nothing.</summary>
    public static void Load(System.Collections.Generic.IReadOnlyDictionary<string, string>? worldspawn)
        => Order = FromMap = worldspawn is null ? WeatherOrder.None : WeatherOrder.FromMap(worldspawn);

    /// <summary>A round restart: back to what the map starts with.</summary>
    public static void Reset() => Order = FromMap;

    /// <summary>Change to a weather over some seconds, from whatever the weather is at this moment.</summary>
    /// <param name="weather">Preset text, a cycle such as "clear:60 rain:90", "map" for the map's own, or empty for none.</param>
    /// <returns>False when the text names no known weather.</returns>
    public static bool Change(string weather, float fade, double now)
    {
        weather = weather.Trim();
        if (weather.Equals("map", System.StringComparison.OrdinalIgnoreCase))
        {
            if (FromMap.Cycle.Length > 0)
            {
                Reset();
                return true;
            }
            weather = FromMap.To;
        }
        if (weather.Contains(':') && WeatherCycle.Parse(weather) is { } cycle)
        {
            Order = new WeatherOrder("", "", 0f, 0f, cycle.ToString());
            return true;
        }
        string to = "clear";
        if (weather.Length > 0)
        {
            if (!AtmoChoice.TryParse(weather, AtmoCatalog.Weathers, out AtmoChoice choice))
                return false;
            to = choice.ToString();
        }
        fade = float.IsFinite(fade) ? System.Math.Clamp(fade, 0f, MaxFade) : 0f;
        Order = new WeatherOrder(fade > 0f ? Now(now) : "", to, (float)now, fade, "");
        return true;
    }

    // The weather at a moment as text, also half way through another change.
    private static string Now(double now)
    {
        if (Order.IsEmpty)
            return "clear";
        var clock = new WeatherClock { Order = Order };
        AtmoValues values = clock.At(now);
        string near = Order.To.Length > 0 ? Order.To : "clear";
        AtmoPreset basis = AtmoChoice.TryParse(near, AtmoCatalog.Weathers, out AtmoChoice c) && AtmoCatalog.Weathers.Find(c.PresetId) is { } p
            ? p : AtmoCatalog.Weathers.Find("clear")!;
        return AtmoChoice.From(basis, values).ToString();
    }
}

/// <summary><c>target_weather</c>: changes the weather for everyone when it is triggered.</summary>
public static class TargetWeather
{
    public const float DefaultFade = 10f;

    /// <summary>Spawnflag: each use switches between this weather and the map's own.</summary>
    public const int Toggle = 1;

    public static void Setup(Entity this_)
    {
        this_.ClassName = "target_weather";
        this_.Use = Use;
        this_.Reset = static self =>
        {
            self.WeatherOn = false;
            MapWeather.Reset();
        };
        MapMover.IndexRegister(this_);
    }

    private static void Use(Entity self, Entity activator)
    {
        bool back = (self.SpawnFlags & Toggle) != 0 && self.WeatherOn;
        string text = back || string.IsNullOrWhiteSpace(self.WeatherText) ? "map" : self.WeatherText;
        if (MapWeather.Change(text, self.WeatherFade, MapMover.Now()))
            self.WeatherOn = !back;
        else
            Diagnostics.Log.Warn($"target_weather '{self.TargetName}': unknown weather '{text}'");
    }
}
