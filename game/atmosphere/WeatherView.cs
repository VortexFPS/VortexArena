// Everything of the weather that has a place in the world: what falls, what lies on the ground, fog, and sound.
using System;
using Godot;
using VortexArena.Common.Atmosphere;
using VortexArena.Engine.Collision;

namespace VortexArena.Game.Atmosphere;

/// <summary>One frame's weather.</summary>
internal readonly record struct WeatherFrame(AtmoValues Values, bool On, int Quality, double Server, float Seconds, float Delta,
    Vector3 Wind, float Level, SkyLook? Look, Lightning Strike, float Volume, float FogLow, GroundState Ground)
{
    /// <summary>Places each falling piece looks at on its way back to the sky.</summary>
    public int ReachSteps => Quality switch { <= 1 => 6, 2 => 8, _ => 10 };
}

/// <summary>What the ground of the whole map has in common at a moment: the mean slant of what falls (sideways units in
/// Quake x and y for each unit down), and how high the puddles stand.</summary>
internal readonly record struct GroundState(System.Numerics.Vector2 Rain, PuddleTide Tide)
{
    public Vector3 Slant => new(Rain.X, -Rain.Y, 0f);
    public Vector4 TideVector => new(Tide.Slow, Tide.Quick, Tide.Swell, Tide.Reach);
}

internal sealed partial class WeatherView : Node3D
{
    public const float UnitsPerMetre = WeatherMotion.UnitsPerMetre;

    /// <summary>The wind's shift restarts after this many units. Every box and picture moved by it must fit in evenly.</summary>
    public const double WindRepeat = 250000.0;

    private static AtmoParam P(string key) => WeatherSchema.Schema[key];

    public static readonly AtmoParam Fall = P("fall"), Amount = P("amount"), Size = P("size"), Speed = P("speed"), Tint = P("tint"), Mix = P("mix"),
        Wind = P("wind"), WindAz = P("wind_az"), Gusts = P("gusts"), Wet = P("wet"), Puddles = P("puddles"), Ripples = P("ripples"),
        Cover = P("cover"), CoverTint = P("cover_tint"), Glow = P("glow"), WaterTint = P("water_tint"), Fog = P("fog"), FogTint = P("fog_tint"),
        FogLow = P("fog_low"), FogHeight = P("fog_height"), FogDrift = P("fog_drift"), Overcast = P("overcast"), OvercastTint = P("overcast_tint"),
        Dim = P("dim"), Lightning = P("lightning"), LightningTint = P("lightning_tint"), Sound = P("sound");

    // Most pieces at full strength, for each setting of r_weather.
    private static readonly int[] Pieces = [0, 3000, 13000, 30000], Splashes = [0, 0, 800, 1800];

    private readonly GroundPass _ground = new();
    private readonly FogPass _fog = new();
    private readonly FallLayer[] _fall = [new("FallNear"), new("FallFar"), new("MixNear"), new("MixFar")];
    private readonly SplashLayer _splash = new();
    private readonly WeatherSound _sound = new();
    private int _ready, _readyFrames;
    private bool _wasPreparing;
    private SkyExposure? _map;

    /// <summary>What lies open to the sky, or null while that is not known.</summary>
    public SkyExposure? Exposure => _map;

    /// <summary>The same on the graphics card.</summary>
    public ShelterTextures Shelter => _shelter;

    /// <summary>Daylight on the ground, as of the last frame.</summary>
    public Vector3 Daylight { get; private set; } = Vector3.One * 0.5f;

    private ShelterTextures _shelter;

    /// <summary>True while the load-time weather shader warmup frames (or the cleanup frame that hides
    /// prepared layers when weather is off) are still pending.</summary>
    public bool Preparing => _readyFrames > 0 || _wasPreparing;

    /// <summary>True when the last frame drew every part for the sake of its shader.</summary>
    public bool Prepared => _wasPreparing;

    public override void _Ready()
    {
        AddChild(_ground.Node);
        AddChild(_fog.Node);
        foreach (FallLayer layer in _fall)
            AddChild(layer.Node);
        AddChild(_splash.Node);
        AddChild(_sound);
    }

    public void SetExposure(SkyExposure? map)
    {
        ShelterTextures previous = _shelter;
        _map = map;
        _shelter = map is null ? default : ShelterTextures.From(map);
        _ground.SetShelter(_shelter);
        _fog.SetShelter(_shelter);
        foreach (FallLayer layer in _fall)
            layer.SetShelter(_shelter);
        _splash.SetShelter(_shelter);
        previous.Dispose();
    }

    public void Show(WeatherFrame f)
    {
        // Draw every part for a few frames, which happens while the map loads. The server or a trigger would
        // otherwise make the game wait for shaders in the middle of a match.
        if (_ready != f.Quality)
            (_ready, _readyFrames) = (f.Quality, 3);
        bool prepare = f.Quality > 0 && _readyFrames > 0;
        _wasPreparing = prepare;
        if (prepare)
        {
            _readyFrames--;
            f = f with { On = true };
        }

        // Daylight that reaches the ground: the colour of the sky, held near grey, under the clouds of the weather.
        float dim = f.On ? f.Values.Get(Dim) : 0f;
        Vector3 sky = f.Look is { } look ? look.Zenith * 0.6f + look.Horizon * 0.4f : new Vector3(0.3f, 0.3f, 0.3f);
        float bright = MathF.Max(sky.X * 0.2126f + sky.Y * 0.7152f + sky.Z * 0.0722f, 1e-4f);
        Vector3 hue = Vector3.One.Lerp(sky / bright, 0.35f * (1f - f.Values.Get(Overcast)));
        Vector3 light = hue * (0.80f * MathF.Pow(f.Level, 0.62f) * (1f - 0.45f * dim));

        Daylight = light;
        _ground.Show(f, light, prepare);
        _fog.Show(f, _map?.Floor ?? 0f, prepare);

        int kind = f.On ? f.Values.GetChoice(Fall) : 0;
        float amount = kind > 0 ? f.Values.Get(Amount) : 0f;
        (FallKind main, FallKind extra) = (PrecipKind)kind switch
        {
            PrecipKind.Rain or PrecipKind.AcidRain => (FallKind.Rain, FallKind.None),
            PrecipKind.Snow => (FallKind.Snow, FallKind.None),
            PrecipKind.Sleet => (FallKind.Rain, FallKind.Snow),
            PrecipKind.Hail => (FallKind.Hail, FallKind.Rain),
            PrecipKind.Ash => (FallKind.Ash, FallKind.None),
            PrecipKind.Embers => (FallKind.Ember, FallKind.None),
            PrecipKind.Dust => (FallKind.Dust, FallKind.None),
            PrecipKind.Leaves => (FallKind.Leaf, FallKind.None),
            PrecipKind.Petals => (FallKind.Petal, FallKind.None),
            PrecipKind.Spores => (FallKind.Spore, FallKind.None),
            _ => (FallKind.None, FallKind.None),
        };
        // A strong wind carries grains as well as clouds of dust.
        float grains = main == FallKind.Dust ? Math.Clamp((f.Values.Get(Wind) - 8f) / 6f, 0f, 1f) : 1f;
        if (main == FallKind.Dust && grains > 0f)
            extra = FallKind.Snow;
        if (prepare && main == FallKind.None)
            main = FallKind.Rain;
        int pieces = Pieces[f.Quality];
        float share = extra == FallKind.None || main == FallKind.Dust ? 1f : 0.5f;
        _fall[0].Show(f, main, false, amount * share, (int)(pieces * 0.6f), light, prepare);
        _fall[1].Show(f, main, true, amount * share, (int)(pieces * 0.4f), light);
        _fall[2].Show(f, extra, false, amount * share * grains, (int)(pieces * 0.6f), light);
        _fall[3].Show(f, extra, true, amount * share * grains, (int)(pieces * 0.4f), light);

        bool wet = amount > 0f && (main is FallKind.Rain or FallKind.Hail);
        _splash.Show(f, wet && _map is not null ? amount * share : 0f, Splashes[f.Quality], light, prepare);
        _sound.Show(f, wet ? amount : 0f, main == FallKind.Hail, _map, GetViewport()?.GetCamera3D());
    }

    public override void _ExitTree()
    {
        ShelterTextures previous = _shelter;
        _shelter = default;
        _map = null;
        _ground.SetShelter(default);
        _fog.SetShelter(default);
        foreach (FallLayer layer in _fall)
            layer.SetShelter(default);
        _splash.SetShelter(default);
        _ground.Dispose();
        _fog.Dispose();
        foreach (FallLayer layer in _fall)
            layer.Dispose();
        _splash.Dispose();
        previous.Dispose();
    }
}
