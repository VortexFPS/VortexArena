// The prints that boots leave in snow, ash, puddles and wet ground: what each step leaves, and how long it stays.
using System;
using System.Collections.Generic;
using System.Numerics;

namespace VortexArena.Common.Atmosphere;

public enum GroundKind { Dry, Wet, Puddle, Snow, Ash }

/// <summary>What the weather has left at one place of the ground. All numbers run from 0 to 1.</summary>
/// <param name="Open">Share of what falls that arrives here.</param>
/// <param name="Wet">The wet film.</param>
/// <param name="Pool">Standing water.</param>
/// <param name="Cover">The layer of snow, ash or sand.</param>
public readonly record struct GroundSample(float Open, float Wet, float Pool, float Cover, GroundKind Kind);

public enum PrintKind
{
    /// <summary>A hollow in snow. Falling snow fills it.</summary>
    Snow,
    /// <summary>A mark in ash or sand that shows the ground below.</summary>
    Ash,
    /// <summary>A dark print on damp ground. Rain washes it out.</summary>
    Wet,
    /// <summary>A print from a wet sole on dry ground. It only dries.</summary>
    Track,
    /// <summary>Rings that run out from a step into a puddle.</summary>
    Wake,
}

/// <param name="Position">Quake units.</param>
/// <param name="Normal">Of the ground.</param>
/// <param name="Yaw">Where the toes point, in radians.</param>
/// <param name="Strength">0 to about 1.3. A landing presses harder than a step.</param>
/// <param name="Born">Reading of the clock of its kind when it was made.</param>
public readonly record struct Footprint(Vector3 Position, Vector3 Normal, float Yaw, PrintKind Kind, bool Left, float Strength, float Born);

/// <summary>
/// The newest prints of all players. A new one takes the place of the oldest. Nothing is written when a print fades:
/// each kind has a clock that runs faster in weather that wears it out, and a print is gone when its clock has moved
/// on by one. The shader does that subtraction, so the graphics card needs new data only when somebody takes a step.
/// </summary>
public sealed class FootprintRing
{
    public const int Kinds = 5;
    private const float Rewind = 2048f;   // keeps the clocks small enough for exact differences

    private readonly Footprint[] _prints;
    private readonly float[] _clocks = new float[Kinds], _last = new float[Kinds];
    private int _next;

    public FootprintRing(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _prints = new Footprint[capacity];
        Array.Fill(_last, float.NegativeInfinity);
    }

    public int Capacity => _prints.Length;

    /// <summary>Prints ever written into the ring that were not overwritten, faded ones included.</summary>
    public int Count { get; private set; }

    /// <summary>In no particular order.</summary>
    public ReadOnlySpan<Footprint> Prints => _prints.AsSpan(0, Count);

    /// <summary>Changes when <see cref="Prints"/> does.</summary>
    public int Version { get; private set; }

    /// <summary>One reading per <see cref="PrintKind"/>.</summary>
    public ReadOnlySpan<float> Clocks => _clocks;

    /// <summary>True while at least one print can be seen.</summary>
    public bool Any
    {
        get
        {
            for (int i = 0; i < Kinds; i++)
                if (_clocks[i] - _last[i] < 1f)
                    return true;
            return false;
        }
    }

    /// <summary>0 for a fresh print, 1 for one that is gone.</summary>
    public float Wear(in Footprint p) => System.Math.Clamp(_clocks[(int)p.Kind] - p.Born, 0f, 1f);

    public void Add(Vector3 position, Vector3 normal, float yaw, PrintKind kind, bool left, float strength)
    {
        float now = _clocks[(int)kind];
        _prints[_next] = new Footprint(position, normal, yaw, kind, left, strength, now);
        _last[(int)kind] = now;
        _next = (_next + 1) % _prints.Length;
        Count = System.Math.Min(Count + 1, _prints.Length);
        Version++;
    }

    public void Clear()
    {
        Count = _next = 0;
        Array.Fill(_last, float.NegativeInfinity);
        Version++;
    }

    /// <summary>Let time pass in the given weather.</summary>
    public void Tick(float seconds, AtmoValues weather)
    {
        ArgumentNullException.ThrowIfNull(weather);
        for (int i = 0; i < Kinds; i++)
        {
            _clocks[i] += seconds * WearRate((PrintKind)i, weather);
            if (_clocks[i] < Rewind)
                continue;
            float back = _clocks[i];
            _clocks[i] = 0f;
            _last[i] -= back;
            for (int k = 0; k < Count; k++)
                if ((int)_prints[k].Kind == i)
                    _prints[k] = _prints[k] with { Born = _prints[k].Born - back };
            Version++;
        }
    }

    private static readonly AtmoParam Fall = WeatherSchema.Schema["fall"], Amount = WeatherSchema.Schema["amount"];

    /// <summary>Share of a print that is lost in one second.</summary>
    public static float WearRate(PrintKind print, AtmoValues weather)
    {
        ArgumentNullException.ThrowIfNull(weather);
        var fall = (PrecipKind)weather.GetChoice(Fall);
        float amount = weather.Get(Amount);
        return print switch
        {
            PrintKind.Snow => 1f / 120f + (fall is PrecipKind.Snow or PrecipKind.Sleet ? amount / 30f : 0f),
            PrintKind.Ash => 1f / 150f + (fall is PrecipKind.Ash or PrecipKind.Dust ? amount / 50f : 0f),
            PrintKind.Wet => 1f / 22f + (WeatherMotion.IsDrops(fall) ? amount / 8f : 0f),
            PrintKind.Track => 1f / 25f,
            _ => 1f / 1.4f,
        };
    }
}

/// <summary>The soles of one player: how much water they still carry decides what the next step leaves.</summary>
public sealed class WetSoles
{
    /// <summary>Prints that a step out of a puddle leaves on dry ground.</summary>
    public const int FromPuddle = 6;
    public const int FromWetGround = 4;
    public const int FromSnow = 2;

    private const double DryAfter = 5.0;   // seconds in which standing still costs one print

    private float _water;
    private double _at;

    /// <summary>Wet prints left in the soles.</summary>
    public float Water => _water;

    /// <summary>The boot was under water.</summary>
    public void Soak(double now) => (_water, _at) = (FromPuddle, now);

    /// <summary>Take one step.</summary>
    /// <param name="now">Seconds, on any clock that does not go back.</param>
    public void Step(FootprintRing ring, in GroundSample ground, Vector3 position, Vector3 normal, float yaw, bool left, float strength, double now)
    {
        ArgumentNullException.ThrowIfNull(ring);
        _water = MathF.Max(0f, _water - (float)(System.Math.Max(0.0, now - _at) / DryAfter));
        _at = now;
        switch (ground.Kind)
        {
            case GroundKind.Snow:
                ring.Add(position, normal, yaw, PrintKind.Snow, left, strength * MathF.Min(ground.Cover * 1.3f, 1f));
                _water = FromSnow;
                break;
            case GroundKind.Ash:
                ring.Add(position, normal, yaw, PrintKind.Ash, left, strength * MathF.Min(ground.Cover * 1.3f, 1f));
                _water = 0f;   // the sole is caked
                break;
            case GroundKind.Puddle:
                ring.Add(position, normal, yaw, PrintKind.Wake, left, strength * MathF.Min(0.4f + ground.Pool, 1f));
                _water = FromPuddle;
                break;
            case GroundKind.Wet:
                ring.Add(position, normal, yaw, PrintKind.Wet, left, strength * MathF.Min(0.35f + 0.5f * ground.Wet + 0.05f * _water, 1f));
                _water = MathF.Max(_water - 1f, FromWetGround * MathF.Min(ground.Wet * 1.6f, 1f));
                break;
            default:
                if (_water < 0.5f)
                    break;
                ring.Add(position, normal, yaw, PrintKind.Track, left, MathF.Min(strength, 1f) * MathF.Min(_water / FromPuddle, 1f));
                _water -= 1f;
                break;
        }
    }
}
