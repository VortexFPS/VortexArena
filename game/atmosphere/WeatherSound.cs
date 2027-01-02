// The sound of the weather. The recordings are made by the game itself, so no sound files are needed.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Atmosphere;
using VortexArena.Engine.Collision;

namespace VortexArena.Game.Atmosphere;

/// <summary>Rain, rain on a roof, wind and thunder. Loudness follows how open the listener's place is.</summary>
internal sealed partial class WeatherSound : Node
{
    private const int Rate = 32000;

    private new sealed record Set(AudioStreamWav Rain, AudioStreamWav Roof, AudioStreamWav Wind, AudioStreamWav Hail, AudioStreamWav[] Thunder);

    private static Task<Set>? _making;

    private readonly AudioStreamPlayer[] _loops = new AudioStreamPlayer[4];
    private readonly float[] _loud = new float[4];
    private readonly AudioStreamPlayer[] _thunder = new AudioStreamPlayer[2];
    private readonly List<(double At, float Loud, int Pick)> _due = [];
    private Set? _set;
    private int _lastStrike = -1, _nextVoice;
    private float _open = 1f, _openWanted = 1f, _look;

    public override void _Ready() => Name = "WeatherSound";

    public void Show(in WeatherFrame f, float rain, bool hail, SkyExposure? map, Camera3D? camera)
    {
        float volume = f.On ? f.Volume * f.Values.Get(WeatherView.Sound) : 0f;
        float metres = f.Wind.Length() / WeatherView.UnitsPerMetre;
        if (_set is null)
        {
            if (volume <= 0f)
                return;
            _making ??= Task.Run(Make);
            if (!_making.IsCompleted)
                return;
            _set = _making.GetAwaiter().GetResult();
            AudioStreamWav[] streams = [_set.Rain, _set.Roof, _set.Wind, _set.Hail];
            for (int i = 0; i < 4; i++)
                AddChild(_loops[i] = new AudioStreamPlayer { Bus = "Ambient", Stream = streams[i], VolumeDb = -80f });
            for (int i = 0; i < _thunder.Length; i++)
                AddChild(_thunder[i] = new AudioStreamPlayer { Bus = "Ambient" });
        }

        _look -= f.Delta;
        if (_look <= 0f && camera is not null)
        {
            _look = 0.15f;
            Vector3 p = camera.GlobalPosition;
            _openWanted = map?.OpenAround(new System.Numerics.Vector3(p.X, -p.Z, p.Y), 420f) ?? 1f;
        }
        _open = Mathf.MoveToward(_open, _openWanted, f.Delta * 1.6f);

        float drops = MathF.Sqrt(rain), wind = Mathf.Clamp((metres - 1.5f) / 22f, 0f, 1f);
        bool muted = volume <= 0.0001f;
        Loop(0, muted ? 0f : volume * drops * _open * 0.55f, f.Delta, muted);
        Loop(1, muted ? 0f : volume * drops * (1f - _open) * 0.40f, f.Delta, muted);
        Loop(2, muted ? 0f : volume * wind * Mathf.Lerp(0.22f, 0.7f, _open), f.Delta, muted);
        Loop(3, !muted && hail ? volume * drops * Mathf.Lerp(0.25f, 0.5f, _open) : 0f, f.Delta, muted);
        _loops[2].PitchScale = 0.8f + wind * 0.45f;

        if (muted)
        {
            _due.Clear();
            for (int i = 0; i < _thunder.Length; i++)
                if (_thunder[i].Playing)
                    _thunder[i].Stop();
            return;
        }

        if (f.Strike.Light > 0.2f && f.Strike.Id != _lastStrike)
        {
            _lastStrike = f.Strike.Id;
            if (_due.Count < 4)
                _due.Add((f.Server + 0.25 + f.Strike.Distance * 3.6, (1f - 0.65f * f.Strike.Distance) * volume, f.Strike.Id));
        }
        for (int i = _due.Count - 1; i >= 0; i--)
        {
            (double at, float loud, int pick) = _due[i];
            if (f.Server < at && at - f.Server < 10.0)
                continue;
            _due.RemoveAt(i);
            float gain = loud * Mathf.Lerp(0.4f, 0.8f, _open);
            if (gain <= 0.0001f)
                continue;
            AudioStreamPlayer voice = _thunder[_nextVoice++ % _thunder.Length];
            voice.Stream = _set.Thunder[(pick & 0xffff) % _set.Thunder.Length];
            voice.PitchScale = 0.85f + (pick * 7 % 10) * 0.03f;
            voice.VolumeDb = Mathf.LinearToDb(gain);
            voice.Play();
        }
    }

    private void Loop(int i, float wanted, float delta, bool immediateMute)
    {
        _loud[i] = immediateMute ? 0f : Mathf.MoveToward(_loud[i], wanted, delta * 0.7f);
        AudioStreamPlayer p = _loops[i];
        if (_loud[i] <= 0.001f)
        {
            if (p.Playing)
                p.Stop();
            return;
        }
        p.VolumeDb = Mathf.LinearToDb(_loud[i]);
        if (!p.Playing)
            p.Play();
    }

    private static Set Make()
    {
        Task<AudioStreamWav> rain = Task.Run(() => Wrap(Rain(6f, 1, 0.72f, 2600), true));
        Task<AudioStreamWav> roof = Task.Run(() => Wrap(Rain(5f, 2, 0.12f, 700), true));
        Task<AudioStreamWav> hail = Task.Run(() => Wrap(Hail(5f, 3), true));
        Task<AudioStreamWav> wind = Task.Run(() => Wrap(Wind(11f, 4), true));
        var thunder = new Task<AudioStreamWav>[3];
        for (int i = 0; i < 3; i++)
        {
            int n = i;
            thunder[i] = Task.Run(() => Wrap(Thunder(5.5f + n, 5 + n), false));
        }
        return new Set(rain.Result, roof.Result, wind.Result, hail.Result, [thunder[0].Result, thunder[1].Result, thunder[2].Result]);
    }

    // Two channels, one after the other in the array.
    private static float[][] Rain(float seconds, int seed, float bright, int dropsPerSecond)
    {
        float[][] both = Loopable(seconds, seed, (r, _) =>
        {
            float low = 0f, lower = 0f;
            return _ =>
            {
                float white = r.NextSingle() * 2f - 1f;
                low += (white - low) * bright;
                lower += (low - lower) * 0.03f;
                return (low - lower) * 0.22f;
            };
        });
        // Single drops close by, on top of the even hiss.
        for (int c = 0; c < 2; c++)
        {
            var r = new Random(seed * 100 + c); // capture-audit: deterministically seeded PRNG for procedural weather audio
            float[] a = both[c];
            for (int i = 0; i < seconds * dropsPerSecond / 10; i++)
            {
                int at = r.Next(a.Length);
                float tone = (bright > 0.5f ? 1800f : 260f) * (0.6f + r.NextSingle() * 1.6f), loud = MathF.Pow(r.NextSingle(), 4f) * 0.35f;
                for (int k = 0; k < Rate / 90; k++)
                    a[(at + k) % a.Length] += MathF.Sin(k * tone * MathF.Tau / Rate) * loud * MathF.Exp(-k * 350f / Rate);
            }
        }
        return both;
    }

    private static float[][] Hail(float seconds, int seed)
    {
        float[][] both = [new float[(int)(seconds * Rate)], new float[(int)(seconds * Rate)]];
        for (int c = 0; c < 2; c++)
        {
            var r = new Random(seed * 100 + c); // capture-audit: deterministically seeded PRNG for procedural weather audio
            float[] a = both[c];
            for (int i = 0; i < seconds * 260; i++)
            {
                int at = r.Next(a.Length);
                float tone = 900f + r.NextSingle() * 3200f, loud = MathF.Pow(r.NextSingle(), 3f) * 0.5f, dull = 500f + r.NextSingle() * 700f;
                for (int k = 0; k < Rate / 60; k++)
                    a[(at + k) % a.Length] += (MathF.Sin(k * tone * MathF.Tau / Rate) * 0.6f + (r.NextSingle() - 0.5f) * 0.8f) * loud * MathF.Exp(-k * dull / Rate);
            }
        }
        return both;
    }

    private static float[][] Wind(float seconds, int seed) => Loopable(seconds, seed, (r, c) =>
    {
        float low = 0f, band = 0f, low2 = 0f, band2 = 0f, phase = r.NextSingle() * MathF.Tau;
        return t =>
        {
            float white = r.NextSingle() * 2f - 1f, turn = t / seconds * MathF.Tau;
            // Swells made of whole turns, so that the loop has no seam.
            float swell = 0.5f + 0.25f * MathF.Sin(turn * 2f + phase * 0.2f) + 0.15f * MathF.Sin(turn * 5f + phase) + 0.10f * MathF.Sin(turn * 9f + c);
            float f = MathF.Tau * (170f + 380f * swell) / Rate, g = MathF.Tau * (520f + 700f * swell) / Rate;
            low += f * band;
            band += f * (white - low - 0.35f * band);
            low2 += g * band2;
            band2 += g * (white - low2 - 0.10f * band2);
            return (band * 0.32f + band2 * 0.035f * swell) * (0.35f + 0.65f * swell);
        };
    });

    private static float[][] Thunder(float seconds, int seed)
    {
        int n = (int)(seconds * Rate);
        float[][] both = [new float[n], new float[n]];
        var shared = new Random(seed); // capture-audit: deterministically seeded PRNG for procedural weather audio
        // A roll is a handful of claps that arrive one after another from along the bolt.
        var claps = new (float At, float Loud, float Fade)[7];
        for (int i = 0; i < claps.Length; i++)
            claps[i] = (i == 0 ? 0.02f : shared.NextSingle() * seconds * 0.5f, i == 0 ? 1f : 0.25f + shared.NextSingle() * 0.5f, 0.9f + shared.NextSingle() * 1.6f);
        for (int c = 0; c < 2; c++)
        {
            var r = new Random(seed * 50 + c); // capture-audit: deterministically seeded PRNG for procedural weather audio
            float brown = 0f, mid = 0f, slow = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / Rate, white = r.NextSingle() * 2f - 1f, loud = 0f, crack = 0f;
                foreach ((float at, float l, float fade) in claps)
                    if (t > at)
                    {
                        float d = t - at;
                        loud += l * MathF.Exp(-d * fade) * MathF.Min(d * 60f, 1f);
                        crack += l * MathF.Exp(-d * 13f);
                    }
                brown = brown * 0.996f + white * 0.06f;
                mid += (white - mid) * (0.05f + 0.35f * MathF.Min(crack, 1f));
                slow += (r.NextSingle() - slow) * 0.0006f;
                float end = MathF.Min((seconds - t) * 1.5f, 1f);
                both[c][i] = MathF.Tanh((brown * loud * (0.7f + slow) * 1.5f + mid * crack * 0.9f) * 0.9f) * end;
            }
        }
        return both;
    }

    // Make a little too much and blend the surplus into the beginning.
    private static float[][] Loopable(float seconds, int seed, Func<Random, int, Func<float, float>> make)
    {
        int n = (int)(seconds * Rate), over = Rate / 4;
        var both = new float[2][];
        for (int c = 0; c < 2; c++)
        {
            Func<float, float> next = make(new Random(seed * 10 + c), c); // capture-audit: deterministically seeded PRNG for procedural weather audio
            for (int i = 0; i < Rate / 2; i++)
                next(0f);
            float[] a = new float[n];
            for (int i = 0; i < n + over; i++)
            {
                float v = next((float)i / Rate);
                if (i < n)
                    a[i] = v * (i < over ? MathF.Sqrt((float)i / over) : 1f);
                else
                    a[i - n] += v * MathF.Sqrt(1f - (float)(i - n) / over);
            }
            both[c] = a;
        }
        return both;
    }

    private static AudioStreamWav Wrap(float[][] both, bool loop)
    {
        int n = both[0].Length;
        float peak = 0.01f;
        foreach (float[] a in both)
            foreach (float v in a)
                peak = MathF.Max(peak, MathF.Abs(v));
        float gain = 0.89f / peak * 32767f;
        byte[] data = new byte[n * 4];
        for (int i = 0; i < n; i++)
            for (int c = 0; c < 2; c++)
                BitConverter.TryWriteBytes(data.AsSpan(i * 4 + c * 2), (short)(both[c][i] * gain));
        return new AudioStreamWav
        {
            Format = AudioStreamWav.FormatEnum.Format16Bits, Stereo = true, MixRate = Rate, Data = data,
            LoopMode = loop ? AudioStreamWav.LoopModeEnum.Forward : AudioStreamWav.LoopModeEnum.Disabled, LoopEnd = n,
        };
    }
}
