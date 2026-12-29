// The one owner of the procedural sky and the weather in a running game.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Atmosphere;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Client;
using VortexArena.Game.Client.Particles;
using VortexArena.Game.Menu;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Atmosphere;

/// <summary>
/// Shows the sky and the weather it is told to show. The match gives it a sky choice, a
/// <see cref="WeatherOrder"/> and a clock; the map editor gives it previews through the same two calls.
/// </summary>
public sealed partial class AtmosphereHost : Node3D
{
    public const string SkyQualityCvar = "r_sky_quality", WeatherCvar = "r_weather", FlashCvar = "r_weather_flashes",
        SoundCvar = "r_weather_sound", ForceSkyCvar = "r_sky_force", ForceWeatherCvar = "r_weather_force";

    /// <summary>The live node, if a map is showing. The editor's panel talks to it.</summary>
    public static AtmosphereHost? Current { get; private set; }

    private readonly WeatherClock _clock = new();
    private readonly WeatherClock _ruled = new();   // the server's weather, for fog that a player cannot turn off
    private readonly FogLayer _fog = new();
    private SkyWorker? _worker;
    private Godot.Environment? _env;
    private WeatherView? _view;
    private FootprintLayer? _prints;
    private GroundState _ground;
    private bool _groundKnown;

    // Sky.
    private string _skyText = "", _shownText = "";
    private AtmoValues? _sky;
    private SkyLook? _look;           // what is on screen when it is ours
    private SkyLook? _wrapped;        // the map's own sky, able to show weather
    private Task<SkyLook.OldSky?>? _reading;   // what that is made from; null inside when it cannot be made
    private SkyPicture? _loading;     // on its way to the graphics card
    private readonly List<(SkyLook Look, int Frames)> _retired = new();   // replaced, but a frame in flight may still draw it
    private Sky? _original;           // the sky the game put there
    private bool _originalKnown;

    // Settings, read when one of them changes.
    private CvarService? _cvars;
    private bool _cvarsDirty = true;
    private int _skyQuality = 2, _weatherQuality = 2;
    private float _flashes = 1f, _volume = 1f;
    private string _forceSky = "", _forceWeather = "";
    private WeatherOrder _order = WeatherOrder.None;

    // Running state.
    private double _seconds, _windX, _windZ;
    private float _cursor;

    /// <summary>The server's time as the client shows it, in seconds.</summary>
    public Func<double>? ServerTime { get; set; }

    /// <summary>The server insists on the fog of its weather (<c>sv_weather_fog_required</c>): it shows whatever the
    /// player's own weather settings say.</summary>
    public bool FogRequired { get; set; }

    public AtmoValues Weather { get; private set; } = new(WeatherSchema.Schema);
    internal (string? Stage, long Started) SkyProgress => _worker?.Progress ?? default;
    internal string? TakeSkyWarning() => _worker?.TakeWarning();
    public bool HasSky => _sky is not null;
    public int WeatherQuality => _weatherQuality;
    public SkyLight? Light { get; private set; }
    /// <summary>True when weather is active or forced and needs the collision shelter map.</summary>
    public bool NeedsExposure => !_order.IsEmpty || _forceWeather.Length > 0 || !_clock.Order.IsEmpty;
    private bool _idleNeutralPushed;

    /// <summary>The sky text that is on screen, or empty while the map shows its own sky.</summary>
    public string SkyText => _skyText;

    public static void RegisterDefaults(CvarService c)
    {
        ArgumentNullException.ThrowIfNull(c);
        c.Register(SkyQualityCvar, "2", CvarFlags.Save);
        c.Register(WeatherCvar, "2", CvarFlags.Save);
        c.Register(FlashCvar, "1", CvarFlags.Save);
        c.Register(SoundCvar, "1", CvarFlags.Save);
        c.Register(ForceSkyCvar, "", CvarFlags.None);
        c.Register(ForceWeatherCvar, "", CvarFlags.None);
    }

    public static AtmosphereHost Create(Godot.Environment env, Func<string, byte[]?> read)
    {
        AtmoShaders.Warm();
        return new AtmosphereHost { Name = "Atmosphere", _env = env, _worker = new SkyWorker(read) };
    }

    public override void _EnterTree() => Current = this;

    public override void _Ready()
    {
        ProcessPriority = 90;   // after everything that may write to the environment in the same frame
        _view = new WeatherView { Name = "WeatherView" };
        AddChild(_view);
        AddChild(_prints = new FootprintLayer { Name = "Footprints" });
    }

    public override void _ExitTree()
    {
        if (Current == this)
            Current = null;
        if (_cvars is not null)
            _cvars.Changed -= OnCvar;
        _worker?.Dispose();
        _worker = null;
        _loading?.Drop();
        _loading = null;
        if (_env is not null && IsInstanceValid(_env)
            && ((_look is not null && ReferenceEquals(_env.Sky, _look.Sky))
                || (_wrapped is not null && ReferenceEquals(_env.Sky, _wrapped.Sky))))
            _env.Sky = _original;
        Show(null);
        _wrapped?.Dispose();
        _wrapped = null;
        _reading = null;
        _original = null;
        foreach ((SkyLook old, _) in _retired)
            old.Dispose();
        _retired.Clear();
        AtmoShaders.PushGlobals(new Vector4(0, 0, 0, 1), default, default, default, default);
        WorldTint.SetWeather(Vector3.One, Vector3.One);
        if (_env is not null && IsInstanceValid(_env))
            _fog.Release(_env);
        _env = null;
    }

    /// <summary>Show a sky: preset text, or empty for the map's own sky.</summary>
    /// <param name="editing">True while a slider moves, so that only quick versions are made.</param>
    public void SetSky(string? text, bool editing = false)
    {
        text = text?.Trim() ?? "";
        if (text == _skyText && editing == _draft)
            return;
        // A finished edit asks for the same sky again, now in full.
        if (text == _skyText && _forceSky.Length == 0)
            _shownText = "\0";
        _skyText = text;
        _draft = editing;
        ShowSky(editing);
    }

    public void SetWeather(WeatherOrder order)
    {
        if (_order == order)
            return;
        _order = order;
        if (_forceWeather.Length == 0)
            _clock.Order = order;
    }

    /// <summary>What lies open to the sky. Null until it is known; weather then falls everywhere.</summary>
    public void SetExposure(SkyExposure? map) => _view?.SetExposure(map);

    /// <summary>What lies open to the sky, or null while that is not known.</summary>
    public SkyExposure? Exposure => _view?.Exposure;
    internal ShelterTextures Shelter => _view?.Shelter ?? default;

    /// <summary>What the weather has left on the ground at a place: water, snow, ash or nothing.</summary>
    public GroundSample GroundAt(NVec3 point, NVec3 normal)
        => _weatherQuality > 0 && !_clock.Order.IsEmpty ? WeatherGround.At(Exposure, point, normal, Weather, _ground.Tide, _ground.Rain) : default;

    /// <summary>Finds the floor under a boot. Without it there are no footprints.</summary>
    public GroundProbe? Floor { get; set; }

    /// <summary>True while steps can leave prints.</summary>
    public bool WantsFootfalls => _prints?.Active ?? false;

    /// <summary>A boot came down. The place may be a little above or below the floor.</summary>
    /// <param name="walker">Number of the player, to know which soles are wet.</param>
    public void Step(int walker, in Footfall step) => _prints?.Add(walker, step);

    /// <summary>Call before code that rewrites the map's fog, so that it does not see the weather's share.</summary>
    public void ReleaseFog()
    {
        if (_env is not null)
            _fog.Release(_env);
    }

    private bool _draft;

    private void ShowSky(bool editing)
    {
        string text = _forceSky.Length > 0 ? _forceSky : _skyText;
        if (text == _shownText)
            return;
        _shownText = text;
        if (AtmoChoice.TryParse(text, AtmoCatalog.Skies, out AtmoChoice choice))
        {
            _sky = choice.Resolve(AtmoCatalog.Skies);
            RequestSky(_sky, _skyQuality, editing);
            return;
        }
        _sky = null;
        _worker?.Clear();
        Show(null);
        Light = null;
        _cursor = 1f;
        Restore();
    }

    private void RequestSky(AtmoValues values, int quality, bool editing)
    {
        _loading?.Drop();
        _loading = null;
        _worker?.Ask(values, SizeFor(quality), editing);
    }

    private static SkyBakeSize SizeFor(int quality) => quality switch
    {
        <= 1 => SkyBakeSize.Low,
        2 => SkyBakeSize.Medium,
        _ => SkyBakeSize.High,
    };

    private void Restore()
    {
        if (_env is null)
            return;
        if (_original is not null)
            Put(_original);
        else if (SkyLook.IsOurs(_env.Sky))
            _env.Sky = null;   // its pictures are about to go
    }

    private void Put(Sky sky)
    {
        if (_env is null || ReferenceEquals(_env.Sky, sky))
            return;
        _env.Sky = sky;
        SceneLightingSettings.NoteSkyChanged(sky);
    }

    // Decoration themes, the editor and a late map load all put their own sky in the environment. Remember that
    // one as the original and put the wanted one back.
    private void KeepSky(bool weather)
    {
        if (_env is null)
            return;
        Sky? now = _env.Sky;
        if (now is not null && !SkyLook.IsOurs(now) && !ReferenceEquals(now, _original))
        {
            _original = now;
            _originalKnown = true;
            if (_wrapped is not null)
            {
                _retired.Add((_wrapped, 3));
                _wrapped = null;
            }
            _reading = null;
        }
        else if (!_originalKnown && now is not null && !SkyLook.IsOurs(now))
        {
            _original = now;
            _originalKnown = true;
        }
        if (_look is not null)
            Put(_look.Sky);
        else if (_original is not null && _sky is null)
        {
            if (weather && _wrapped is null)
            {
                _reading ??= SkyLook.Read(_original);
                if (_reading.IsCompletedSuccessfully && _reading.Result is { } old)
                    _wrapped = SkyLook.From(old);
            }
            Put(weather && _wrapped is not null ? _wrapped.Sky : _original);
        }
    }

    public override void _Process(double delta)
    {
        using var scope = FrameProfiler.Scope("atmosphere");
        if (_env is null || !IsInstanceValid(_env))
            return;
        PollCvars();
        LoadSky();

        bool hasWeather = !_clock.Order.IsEmpty || (FogRequired && !_order.IsEmpty);
        if (!hasWeather && _sky is null && _look is null && _wrapped is null && _loading is null && _retired.Count == 0)
        {
            bool preparing = _view?.Preparing ?? false;
            if (_idleNeutralPushed && !preparing)
                return;
            if (!_idleNeutralPushed)
            {
                AtmoShaders.PushGlobals(new Vector4(0f, 0f, 0f, 1f), default, default, default, default);
                WorldTint.SetWeather(Vector3.One, Vector3.One);
                _fog.Update(_env, 0f, default);
            }
            _groundKnown = false;
            var idle = new WeatherFrame(Weather, false, _weatherQuality, 0.0, 0f, 0f, default, 1f, null, default, _volume, 0f, default);
            _view?.Show(idle);
            _prints?.Next(this, idle, Vector3.One, _view?.Prepared ?? false);
            if (!(_view?.Preparing ?? false))
                _idleNeutralPushed = true;
            return;
        }
        _idleNeutralPushed = false;

        double server = ServerTime?.Invoke() ?? _seconds;
        AtmoValues w = Weather = _clock.At(server);
        bool on = _weatherQuality > 0 && !_clock.Order.IsEmpty;
        float overcast = on ? w.Get(WeatherView.Overcast) : 0f, fog = on ? w.Get(WeatherView.Fog) : 0f;
        float low = on ? w.Get(WeatherView.FogLow) : 0f;
        NVec3 fogTint = w.GetColor(WeatherView.FogTint);
        if (FogRequired && (_weatherQuality == 0 || _forceWeather.Length > 0) && !_order.IsEmpty)
        {
            _ruled.Order = _order;
            AtmoValues rule = _ruled.At(server);
            if (rule.Get(WeatherView.Fog) > fog)
            {
                fog = rule.Get(WeatherView.Fog);
                fogTint = rule.GetColor(WeatherView.FogTint);
            }
        }
        bool inSky = fog > 0f || on && (overcast > 0f || w.Get(WeatherView.Lightning) > 0f);
        _cursor += (float)delta * 4f;
        if (_cursor >= 1f || inSky && _look is null && _wrapped is null)
        {
            _cursor = 0f;
            KeepSky(inSky);
        }

        // Wind. The shift is kept in a range that every pattern using it repeats in.
        float dt = (float)Math.Min(delta, 0.1);
        _seconds += delta;
        float t = (float)(_seconds % 100000.0);
        float gust = WeatherMotion.Gust(t, w.Get(WeatherView.Gusts));
        float az = Mathf.DegToRad(w.Get(WeatherView.WindAz)), speed = w.Get(WeatherView.Wind) * WeatherView.UnitsPerMetre * gust;
        var wind = new Vector3(MathF.Cos(az) * speed, 0f, -MathF.Sin(az) * speed);
        _windX = Wrap(_windX + wind.X * dt);
        _windZ = Wrap(_windZ + wind.Z * dt);

        // The dry strip behind a wall moves slowly when the wind turns or the rain ends.
        System.Numerics.Vector2 rain = on ? WeatherMotion.MeanSlant(w) : default;
        _ground = new GroundState(_groundKnown ? System.Numerics.Vector2.Lerp(rain, _ground.Rain, MathF.Exp(-dt / 3f)) : rain,
            WeatherMotion.Tide(server, w, gust));
        _groundKnown = on;

        SkyLook? look = _look ?? _wrapped;
        float level = look?.Level ?? 1f;
        Lightning strike = on ? Lightning.At(server, w.Get(WeatherView.Lightning)) : default;
        Vector3 flash = Linear(w.GetColor(WeatherView.LightningTint)) * strike.Light * _flashes * 1.6f;
        // Night keeps its colour and loses its brightness.
        Vector3 cloud = Linear(w.GetColor(WeatherView.OvercastTint)) * level, haze = Linear(fogTint) * MathF.Max(level, 0.12f);
        haze += flash * 0.25f;
        AtmoShaders.PushGlobals(new Vector4(t, (float)_windX, (float)_windZ, level),
            on ? new Vector4(cloud.X, cloud.Y, cloud.Z, overcast) : default,
            fog > 0f ? new Vector4(haze.X, haze.Y, haze.Z, fog) : default,
            new Vector4(flash.X, flash.Y, flash.Z, strike.Direction),
            new Vector4(strike.Seed, strike.Bolt * _flashes, strike.Distance, 0f));

        float dark = on ? w.Get(WeatherView.Dim) : 0f, shine = flash.Y * (1f - 0.5f * strike.Distance);
        Vector3 cool = Vector3.One.Lerp(new Vector3(0.36f, 0.40f, 0.46f), dark);
        WorldTint.SetWeather(cool * (1f + shine * 0.45f), Vector3.One.Lerp(cool, 0.5f) * (1f + shine * 0.3f));

        _fog.Update(_env, fog, haze);
        var frame = new WeatherFrame(w, on, _weatherQuality, server, t, dt, wind, level, look, strike, _volume, low, _ground);
        _view?.Show(frame);
        _prints?.Next(this, frame, _view?.Daylight ?? Vector3.One, _view?.Prepared ?? false);
    }

    private void LoadSky()
    {
        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            (SkyLook old, int frames) = _retired[i];
            _retired[i] = (old, frames - 1);
            if (frames > 0)
                continue;
            _retired.RemoveAt(i);
            old.Dispose();
        }
        if (_worker?.Take() is { } next)
        {
            _loading?.Drop();
            _loading = next;
        }
        if (_loading is not { } picture)
            return;
        bool wanted = _sky is not null && picture.Values.Equals(_sky);
        if (wanted && !picture.Step())
            return;
        _loading = null;
        if (!wanted)
        {
            picture.Drop();
            return;
        }
        Show(SkyLook.From(picture));
        if (picture.Final) _worker?.Uploaded();
        Light = picture.Light;
        _cursor = 1f;
    }

    private void Show(SkyLook? look)
    {
        if (_look is not null)
            _retired.Add((_look, 8));
        _look = look;
    }

    private static double Wrap(double shift) => shift - Math.Floor(shift / WeatherView.WindRepeat) * WeatherView.WindRepeat;

    internal static Vector3 Linear(NVec3 c)
    {
        Color l = new Color(c.X, c.Y, c.Z).SrgbToLinear();
        return new Vector3(l.R, l.G, l.B);
    }

    private void OnCvar(string name)
    {
        if (name.StartsWith("r_sky", StringComparison.Ordinal) || name.StartsWith("r_weather", StringComparison.Ordinal))
            _cvarsDirty = true;
    }

    private void PollCvars()
    {
        CvarService cvars = MenuState.Cvars;
        if (!ReferenceEquals(cvars, _cvars))
        {
            if (_cvars is not null)
                _cvars.Changed -= OnCvar;
            _cvars = cvars;
            cvars.Changed += OnCvar;
            _cvarsDirty = true;
        }
        if (!_cvarsDirty)
            return;
        _cvarsDirty = false;
        float Read(string name, float def) => cvars.Has(name) ? cvars.GetFloat(name) : def;
        int quality = Math.Clamp((int)Read(SkyQualityCvar, 2f), 1, 3);
        _weatherQuality = Math.Clamp((int)Read(WeatherCvar, 2f), 0, 3);
        _flashes = Mathf.Clamp(Read(FlashCvar, 1f), 0f, 1f);
        _volume = Mathf.Clamp(Read(SoundCvar, 1f), 0f, 1f);
        _forceSky = cvars.Has(ForceSkyCvar) ? cvars.GetString(ForceSkyCvar).Trim() : "";
        string weather = cvars.Has(ForceWeatherCvar) ? cvars.GetString(ForceWeatherCvar).Trim() : "";
        if (weather != _forceWeather)
        {
            _forceWeather = weather;
            _clock.Order = weather.Length == 0 ? _order
                : WeatherCycle.Parse(weather) is { } cycle && weather.Contains(':') ? new WeatherOrder("", "", 0f, 0f, cycle.ToString())
                : WeatherOrder.Fixed(weather);
        }
        if (quality != _skyQuality)
        {
            _skyQuality = quality;
            if (_sky is not null)
                RequestSky(_sky, quality, false);
        }
        ShowSky(false);
    }
}

/// <summary>Lightning at one moment. Worked out from the server's time, so all players see the same strike.</summary>
internal readonly record struct Lightning(float Light, float Bolt, float Direction, float Distance, float Seed, int Id)
{
    private const double Slot = 1.25;

    public static Lightning At(double time, float often)
    {
        if (often <= 0f || time < 0)
            return default;
        int slot = (int)(time / Slot);
        for (int i = slot; i > slot - 2 && i >= 0; i--)
        {
            uint h = (uint)i * 2654435769u;
            h = (h ^ (h >> 15)) * 2246822519u;
            h ^= h >> 13;
            float Part(int k) => ((h * (uint)(k * 2 + 3)) >> 8 & 0xffff) / 65535f;
            if (Part(0) > often * 0.27f)
                continue;
            float at = (float)(time - i * Slot) - Part(1) * 0.7f;
            if (at is < 0f or > 0.9f)
                continue;
            float distance = Part(2), second = 0.09f + Part(3) * 0.12f, third = second + 0.10f + Part(4) * 0.2f;
            static float Pulse(float x) => x < 0f ? 0f : MathF.Exp(-x * 16f);
            float light = Pulse(at) * 0.7f + Pulse(at - second) + Pulse(at - third) * 0.6f;
            return new Lightning(MathF.Min(light, 1.3f) * (1f - distance * 0.6f), Part(5) < 0.62f ? MathF.Min(light * 1.5f, 1f) : 0f,
                Part(6) * MathF.Tau, distance, Part(7), i);
        }
        return default;
    }
}

/// <summary>Adds the weather's fog to whatever fog the map has, and takes it away again without a trace.</summary>
internal sealed class FogLayer
{
    private static readonly StringName Curve = "particle_fog_curve";
    private const float Full = 0.0021f;   // fog of 1 hides 96% at 1500 units

    private bool _active, _hadFog;
    private float _density, _skyAffect;
    private Color _color;
    private Variant _curve;
    private float _putDensity;
    private Color _putColor;

    public void Update(Godot.Environment env, float fog, Vector3 haze)
    {
        if (fog <= 0.001f)
        {
            Release(env);
            return;
        }
        // Somebody else changed the fog since the last frame: that is the new base.
        if (!_active || !env.FogEnabled || env.FogDensity != _putDensity || env.FogLightColor != _putColor)
        {
            _hadFog = env.FogEnabled;
            _density = env.FogDensity;
            _color = env.FogLightColor;
            _skyAffect = env.FogSkyAffect;
            _curve = env.GetMeta(Curve, Vector4.Zero);
            _active = true;
        }
        float mine = fog * Full, theirs = _hadFog ? _density : 0f, share = mine / (mine + theirs);
        Color c = DisplayFramebuffer.ForEngine(new Color(haze.X, haze.Y, haze.Z).LinearToSrgb());
        env.FogEnabled = true;
        env.FogDensity = _putDensity = (float)(mine + theirs);
        env.FogLightColor = _hadFog ? _color.Lerp(c, share) : c;
        env.FogSkyAffect = _hadFog ? _skyAffect * (1f - share) : 0f;
        // Read back what the engine keeps, so the comparison above is exact.
        _putDensity = env.FogDensity;
        _putColor = env.FogLightColor;
        ParticleFog.SetMapCurve(env, (mine + theirs) / 0.004f, 1f, 0f, 16384f);
        ParticleFog.Apply(env);
    }

    public void Release(Godot.Environment env)
    {
        if (!_active)
            return;
        _active = false;
        if (env.FogDensity != _putDensity || env.FogLightColor != _putColor)
            return;   // already replaced
        env.FogDensity = _density;
        env.FogLightColor = _color;
        env.FogSkyAffect = _skyAffect;
        env.FogEnabled = _hadFog;
        env.SetMeta(Curve, _curve);
        ParticleFog.Apply(env);
    }
}
