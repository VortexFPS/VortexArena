// The shader text and the uniforms that the live sky and all weather materials share.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Godot;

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
            .Replace("//@MAP@", code_.Contains("//@MAP@") ? Text("weather_map") : "");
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
        const int size = 256;
        byte[] data = new byte[size * size * 4];
        Parallel.For(0, size, new ParallelOptions { MaxDegreeOfParallelism = 4 }, y =>
        {
            for (int x = 0; x < size; x++)
            {
                float u = (x + 0.5f) / size, v = (y + 0.5f) / size;
                int at = (y * size + x) * 4;
                data[at] = Byte(0.5f + 0.95f * Fbm(u, v, 4, 6, 1));
                data[at + 1] = Byte(0.5f + 0.95f * Fbm(u, v, 12, 4, 2));
                data[at + 2] = Byte(Cells(u, v, 12, 3));
                data[at + 3] = (byte)(Hash(x, y, 4) >> 24);
            }
        });
        Image image = Image.CreateFromData(size, size, false, Image.Format.Rgba8, data);
        image.GenerateMipmaps();
        return image;
    }

    private static byte Byte(float v) => (byte)Math.Clamp(v * 255f + 0.5f, 0f, 255f);

    private static uint Hash(int x, int y, int salt)
    {
        uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)salt * 2246822519u;
        h = (h ^ (h >> 13)) * 1274126177u;
        h = (h ^ (h >> 16)) * 2654435769u;
        return h ^ (h >> 15);
    }

    private static float Fbm(float u, float v, int cells, int octaves, int salt)
    {
        float sum = 0f, size = 0.5f;
        for (int o = 0; o < octaves; o++, cells *= 2, size *= 0.55f)
            sum += Gradient(u * cells, v * cells, cells, salt + o * 7) * size;
        return sum;
    }

    private static float Gradient(float x, float y, int period, int salt)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;
        float Corner(int dx, int dy)
        {
            float a = Hash((x0 + dx) % period, (y0 + dy) % period, salt) * (MathF.Tau / 4294967296f);
            return MathF.Cos(a) * (fx - dx) + MathF.Sin(a) * (fy - dy);
        }
        static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);
        float sx = Fade(fx), sy = Fade(fy);
        return 1.5f * Mathf.Lerp(Mathf.Lerp(Corner(0, 0), Corner(1, 0), sx), Mathf.Lerp(Corner(0, 1), Corner(1, 1), sx), sy);
    }

    private static float Cells(float u, float v, int period, int salt)
    {
        float x = u * period, y = v * period, best = 9f;
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                uint h = Hash((x0 + dx + period) % period, (y0 + dy + period) % period, salt);
                float px = x0 + dx + (h & 0xffff) / 65535f - x, py = y0 + dy + (h >> 16) / 65535f - y;
                best = MathF.Min(best, px * px + py * py);
            }
        return MathF.Sqrt(best);
    }
}
