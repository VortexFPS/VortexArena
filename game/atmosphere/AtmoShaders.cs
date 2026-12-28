// The shader text and the uniforms that the live sky and all weather materials share.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Atmosphere;

namespace VortexArena.Game.Atmosphere;

internal static class AtmoShaders
{
    private static readonly StringName ClockName = "atmo_clock", OvercastName = "atmo_overcast", FogName = "atmo_fog",
        FlashName = "atmo_flash", BoltName = "atmo_bolt";

    private static readonly Dictionary<string, Shader> Cache = [];
    private static Vector4 _clock, _overcast, _fog, _flash, _bolt;
    private static Task<Image>? _noiseTask;
    private static ImageTexture? _noise;

    /// <summary>Adds the shared uniforms. Called with the game's other global uniforms, before any shader compiles.</summary>
    public static void RegisterGlobals()
    {
        void Add(StringName name, Vector4 value)
            => RenderingServer.GlobalShaderParameterAdd(name, RenderingServer.GlobalShaderParameterType.Vec4, value);
        Add(ClockName, _clock = new Vector4(0, 0, 0, 1));
        Add(OvercastName, _overcast = default);
        Add(FogName, _fog = default);
        Add(FlashName, _flash = default);
        Add(BoltName, _bolt = default);
    }

    public static void PushGlobals(Vector4 clock, Vector4 overcast, Vector4 fog, Vector4 flash, Vector4 bolt)
    {
        Push(ClockName, ref _clock, clock);
        Push(OvercastName, ref _overcast, overcast);
        Push(FogName, ref _fog, fog);
        Push(FlashName, ref _flash, flash);
        Push(BoltName, ref _bolt, bolt);
    }

    private static void Push(StringName name, ref Vector4 known, Vector4 value)
    {
        if (known == value)
            return;
        known = value;
        RenderingServer.GlobalShaderParameterSet(name, value);
    }

    /// <summary>One of the embedded shader files as text.</summary>
    public static string Text(string part)
    {
        using Stream stream = typeof(AtmoShaders).Assembly.GetManifestResourceStream($"atmosphere/{part}.glsl.inc")
            ?? throw new InvalidDataException($"Missing shader part {part}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>A shader for the scene, compiled once for each set of defines.</summary>
    public static Shader Get(string part, string defines)
    {
        string key = part + "\n" + defines;
        if (Cache.TryGetValue(key, out Shader? known) && GodotObject.IsInstanceValid(known))
            return known;
        string code_ = Text(part), code = code_.Replace("//@DEFINES@", defines).Replace("//@SHARED@", Text("atmo_shared"))
            .Replace("//@MAP@", code_.Contains("//@MAP@") ? Text("weather_map") : "")
            .Replace("//@POOL@", code_.Contains("//@POOL@") ? Text("weather_pool") : "");
        return Cache[key] = new Shader { Code = code };
    }

    /// <summary>Start the work behind <see cref="Noise"/> early, so that its first use does not wait.</summary>
    public static void Warm() => _noiseTask ??= Task.Run(MakeNoise);

    /// <summary>Repeating noise: soft clouds, finer clouds, cells, and one random value per texel.</summary>
    public static ImageTexture Noise
    {
        get
        {
            if (_noise is not null && GodotObject.IsInstanceValid(_noise))
                return _noise;
            Warm();
            return _noise = ImageTexture.CreateFromImage(_noiseTask!.GetAwaiter().GetResult());
        }
    }

    /// <summary>Drop everything that holds a graphics resource. Called when the game closes.</summary>
    public static void Release()
    {
        Cache.Clear();
        _noise = null;
    }

    private static Image MakeNoise()
    {
        Image image = Image.CreateFromData(WeatherNoise.Size, WeatherNoise.Size, false, Image.Format.Rgba8, WeatherNoise.Pixels);
        image.GenerateMipmaps();
        return image;
    }
}
