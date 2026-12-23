// What the weather does over time. Everything is a function of the server's clock and a short text, so every
// client shows the same weather without a stream of updates.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace VortexArena.Common.Atmosphere;

/// <summary>Worldspawn keys that hold a map's sky and weather.</summary>
public static class AtmoKeys
{
    /// <summary>"preset key=value ...": the procedural sky. Replaces the map's six-sided sky.</summary>
    public const string Sky = "atmo_sky";

    /// <summary>"preset key=value ...": the weather the map starts with.</summary>
    public const string Weather = "atmo_weather";

    /// <summary>"preset:seconds preset:seconds ... fade:seconds": weather that changes by itself, in a loop.</summary>
    public const string Cycle = "atmo_cycle";

    /// <summary>
    /// "map" keeps the light the map had before it got a sky. Anything else, or no key, lights the map with the sun
    /// and the open sky of <see cref="Sky"/> when its lightmaps are made.
    /// </summary>
    public const string Light = "atmo_light";
}

/// <summary>A repeating list of weather presets.</summary>
public sealed class WeatherCycle
{
    public const float DefaultFade = 20f;
    public const int MaxSteps = 16;

    public readonly record struct Step(string PresetId, float Seconds);

    public IReadOnlyList<Step> Steps { get; }

    /// <summary>Seconds each change takes. It happens at the start of a step.</summary>
    public float Fade { get; }

    public float Length { get; }

    public WeatherCycle(IReadOnlyList<Step> steps, float fade)
    {
        Steps = steps;
        Fade = fade;
        Length = steps.Sum(s => s.Seconds);
    }

    public static WeatherCycle? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > AtmoChoice.MaxLength)
            return null;
        var steps = new List<Step>();
        float fade = DefaultFade;
        foreach (string token in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = token.Split(':');
            float seconds = 60f;
            if (parts.Length > 2 || parts.Length == 2 && !float.TryParse(parts[1], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out seconds) || !float.IsFinite(seconds))
                return null;
            if (parts[0].Equals("fade", StringComparison.OrdinalIgnoreCase))
                fade = System.Math.Clamp(seconds, 0f, 300f);
            else if (AtmoCatalog.Weathers.Find(parts[0]) is { } preset && steps.Count < MaxSteps)
                steps.Add(new Step(preset.Id, System.Math.Clamp(seconds, 5f, 3600f)));
            else
                return null;
        }
        return steps.Count == 0 ? null : new WeatherCycle(steps, fade);
    }

    public override string ToString()
        => string.Join(' ', Steps.Select(s => FormattableString.Invariant($"{s.PresetId}:{s.Seconds:0.#}")))
            + FormattableString.Invariant($" fade:{Fade:0.#}");

    /// <summary>The step shown at a time, the step before it, and how far the change between them has come.</summary>
    public (int From, int To, float Blend) At(double time)
    {
        double t = time % Length;
        if (t < 0)
            t += Length;
        int at = 0;
        while (at < Steps.Count - 1 && t >= Steps[at].Seconds)
            t -= Steps[at++].Seconds;
        int before = (at + Steps.Count - 1) % Steps.Count;
        // The very first step has nothing to change from.
        if (Steps.Count == 1 || time < Steps[0].Seconds && at == 0)
            before = at;
        float fade = MathF.Min(Fade, Steps[at].Seconds);
        return (before, at, fade <= 0f ? 1f : Smooth((float)(t / fade)));
    }

    internal static float Smooth(float x)
    {
        x = System.Math.Clamp(x, 0f, 1f);
        return x * x * (3f - 2f * x);
    }
}

/// <summary>
/// The full weather instruction a server gives its clients: either a cycle, or a change from one weather to
/// another that began at a server time.
/// </summary>
public sealed record WeatherOrder(string From, string To, float Start, float Fade, string Cycle)
{
    public static WeatherOrder None { get; } = new("", "", 0f, 0f, "");

    public bool IsEmpty => From.Length == 0 && To.Length == 0 && Cycle.Length == 0;

    public static WeatherOrder Fixed(string weather) => new("", weather, 0f, 0f, "");

    /// <summary>The order for a map's worldspawn keys.</summary>
    public static WeatherOrder FromMap(IReadOnlyDictionary<string, string> worldspawn)
    {
        if (worldspawn.TryGetValue(AtmoKeys.Cycle, out string? cycle) && WeatherCycle.Parse(cycle) is { } parsed)
            return new("", "", 0f, 0f, parsed.ToString());
        return worldspawn.TryGetValue(AtmoKeys.Weather, out string? weather)
            && AtmoChoice.TryParse(weather, AtmoCatalog.Weathers, out AtmoChoice choice)
            ? Fixed(choice.ToString())
            : None;
    }
}

/// <summary>Works out the weather at a time from a <see cref="WeatherOrder"/>. Allocates only when the order changes.</summary>
public sealed class WeatherClock
{
    private readonly AtmoValues _now = new(WeatherSchema.Schema);
    private readonly List<AtmoValues> _steps = new();
    private WeatherOrder _order = WeatherOrder.None;
    private WeatherCycle? _cycle;
    private AtmoValues _from = new(WeatherSchema.Schema), _to = new(WeatherSchema.Schema);

    public WeatherOrder Order
    {
        get => _order;
        set
        {
            if (_order == value)
                return;
            _order = value;
            _cycle = WeatherCycle.Parse(value.Cycle);
            _steps.Clear();
            foreach (WeatherCycle.Step step in _cycle?.Steps ?? [])
                _steps.Add(Resolve(step.PresetId));
            _from = Resolve(value.From);
            _to = Resolve(value.To);
        }
    }

    /// <summary>The weather at a server time. The result is reused by the next call.</summary>
    public AtmoValues At(double time)
    {
        if (_cycle is not null)
        {
            (int from, int to, float blend) = _cycle.At(time);
            _now.LerpFrom(_steps[from], _steps[to], blend);
            FixFall(_steps[from], _steps[to], blend);
        }
        else
        {
            float blend = _order.Fade <= 0f ? 1f : WeatherCycle.Smooth((float)((time - _order.Start) / _order.Fade));
            _now.LerpFrom(_from, _to, blend);
            FixFall(_from, _to, blend);
        }
        return _now;
    }

    // Rain must not turn into snow half way through. The old kind thins out first, then the new kind starts.
    private void FixFall(AtmoValues from, AtmoValues to, float t)
    {
        AtmoParam fall = WeatherSchema.Schema["fall"], amount = WeatherSchema.Schema["amount"];
        if (from.Get(fall) == to.Get(fall) || t is <= 0f or >= 1f)
            return;
        _now.Set(amount, t < 0.5f ? from.Get(amount) * (1f - 2f * t) : to.Get(amount) * (2f * t - 1f));
    }

    private static AtmoValues Resolve(string text)
    {
        if (AtmoChoice.TryParse(text, AtmoCatalog.Weathers, out AtmoChoice choice))
            return choice.Resolve(AtmoCatalog.Weathers);
        AtmoValues none = AtmoCatalog.Weathers.Find("clear")!.Values.Clone();
        none.Set("sound", 0f);
        return none;
    }
}
