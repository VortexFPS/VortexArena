// How the weather moves: the speed of what falls, the slant the wind gives it, gusts, and the slow rise and fall of
// puddles. The drawing code and the check of the ground under a boot both take these values from here.
using System;
using System.Numerics;

namespace VortexArena.Common.Atmosphere;

public static class WeatherMotion
{
    public const float UnitsPerMetre = 40f;

    // Metres per second downward.
    public const float RainFall = 14f, SnowFall = 1.5f, HailFall = 17f, AshFall = 0.9f;

    /// <summary>Most units the wind carries something sideways for each unit it falls, when a wall is looked for in its way.</summary>
    public const float MostSlant = 2.2f;

    /// <summary>The same for the layer of flakes on the ground. The wind also swirls them in behind a wall, so a wall
    /// keeps less ground free than the path of a single flake says.</summary>
    public const float MostDrift = 0.6f;

    private static readonly AtmoParam Fall = P("fall"), Amount = P("amount"), Speed = P("speed"), Wind = P("wind"), WindAz = P("wind_az"),
        Puddles = P("puddles");

    private static AtmoParam P(string key) => WeatherSchema.Schema[key];

    /// <summary>The wind's strength at a moment, as a share of its mean.</summary>
    public static float Gust(float seconds, float gusts) => 1f + gusts * 0.8f
        * (MathF.Sin(seconds * 0.37f) * 0.5f + MathF.Sin(seconds * 0.93f + 1.3f) * 0.3f + MathF.Sin(seconds * 2.1f + 0.4f) * 0.2f);

    /// <summary>True for what lands as water or ice and makes rings and splashes.</summary>
    public static bool IsDrops(PrecipKind kind) => kind is PrecipKind.Rain or PrecipKind.AcidRain or PrecipKind.Sleet or PrecipKind.Hail;

    /// <summary>Units moved sideways for each unit fallen, in the direction the wind blows. Zero for what does not fall.</summary>
    /// <param name="wind">Units per second.</param>
    /// <param name="down">Units per second downward.</param>
    public static Vector2 Slant(Vector2 wind, float down, float most = MostSlant)
    {
        if (down < 1f)
            return Vector2.Zero;
        Vector2 slant = wind / down;
        float length = slant.Length();
        return length > most ? slant * (most / length) : slant;
    }

    /// <summary>The slant of the present weather without gusts, in Quake x and y. The ground takes minutes to get wet or
    /// dry, so it follows this one.</summary>
    public static Vector2 MeanSlant(AtmoValues v)
    {
        ArgumentNullException.ThrowIfNull(v);
        var kind = (PrecipKind)v.GetChoice(Fall);
        float down = kind switch
        {
            PrecipKind.Rain or PrecipKind.AcidRain or PrecipKind.Sleet => RainFall,
            PrecipKind.Hail => HailFall,
            PrecipKind.Snow => SnowFall,
            PrecipKind.Ash => AshFall,
            _ => 0f,
        };
        if (down <= 0f || v.Get(Amount) <= 0f)
            return Vector2.Zero;
        (float sin, float cos) = MathF.SinCos(v.Get(WindAz) * (MathF.PI / 180f));
        return Slant(new Vector2(cos, sin) * v.Get(Wind), down * v.Get(Speed), IsDrops(kind) ? MostSlant : MostDrift);
    }

    /// <summary>The state of the puddles at a time. Players who share a clock see nearly the same puddles.</summary>
    /// <param name="time">Seconds.</param>
    /// <param name="gust">From <see cref="Gust"/>.</param>
    public static PuddleTide Tide(double time, AtmoValues v, float gust)
    {
        ArgumentNullException.ThrowIfNull(v);
        float rain = IsDrops((PrecipKind)v.GetChoice(Fall)) ? v.Get(Amount) : 0f, there = MathF.Min(v.Get(Puddles) * 3f, 1f);
        static float Turn(double time, double period)
        {
            double part = time / period;
            return (float)((part - System.Math.Floor(part)) * System.Math.Tau);
        }
        return new PuddleTide(Turn(time, 47.0), Turn(time, 19.0),
            there * rain * (0.010f * MathF.Sin(Turn(time, 83.0)) + 0.008f * System.Math.Clamp(gust - 1f, -0.8f, 0.8f)),
            there * (0.010f + 0.022f * rain));
    }
}

/// <summary>
/// How far the water stands above or below its mean. Every place swings in its own time, so basins fill and shrink one
/// after another. The unit is that of the noise the puddles are cut from: 0.01 moves a shore by about six units.
/// </summary>
/// <param name="Slow">Angle of the slow swing.</param>
/// <param name="Quick">Angle of the quick swing.</param>
/// <param name="Swell">Rise of all puddles together.</param>
/// <param name="Reach">Size of the swing of each place.</param>
public readonly record struct PuddleTide(float Slow, float Quick, float Swell, float Reach)
{
    /// <summary>Nothing raises or lowers the water by more than this.</summary>
    public const float Most = 0.05f;

    /// <param name="phase">The place's own time, an angle.</param>
    public float At(float phase) => Swell + Reach * (0.6f * MathF.Sin(Slow + phase) + 0.4f * MathF.Sin(Quick + phase * 1.7f));
}
