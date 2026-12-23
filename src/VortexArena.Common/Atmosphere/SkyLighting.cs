// The light a procedural sky gives a map when its lightmaps are made: the sun, a second sun and the open sky.
// This is the air model of game/atmosphere/shaders/sky_air.glsl.inc worked out on the processor, so a server, a
// tool or a test gets the same light without a graphics card. Clouds are estimated from their cover.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Threading;

namespace VortexArena.Common.Atmosphere;

/// <summary>A distant light. <paramref name="ToLight"/> is a unit vector in map space.</summary>
/// <param name="Azimuth">Map yaw the light comes from, in degrees.</param>
/// <param name="Elevation">Height above the horizon, in degrees.</param>
/// <param name="Photons">Linear colour times strength, in the units of q3map_sun.</param>
/// <param name="Spread">Angular radius in degrees. It decides how soft the shadows are.</param>
public sealed record SkyLamp(Vector3 ToLight, float Azimuth, float Elevation, Vector3 Photons, float Spread)
{
    public float Strength => MathF.Max(Photons.X, MathF.Max(Photons.Y, Photons.Z));
}

/// <summary>What a map's sky contributes to its baked light.</summary>
/// <param name="Dome">Light of the open sky, linear, in the units of q3map_skylight.</param>
public sealed record SkyLighting(SkyLamp? Sun, SkyLamp? Sun2, Vector3 Dome)
{
    /// <summary>Value of <see cref="AtmoKeys.Light"/> that keeps the light the map had before it got a sky.</summary>
    public const string KeepMapLight = "map";

    private static Tuple<string, SkyLighting>? _last;

    /// <summary>The light for a map's worldspawn keys, or null when the map does not take its light from its sky.</summary>
    public static SkyLighting? Of(IReadOnlyDictionary<string, string>? worldspawn)
    {
        if (worldspawn is null || !worldspawn.TryGetValue(AtmoKeys.Sky, out string? text)
            || worldspawn.TryGetValue(AtmoKeys.Light, out string? source)
                && source.Trim().Equals(KeepMapLight, StringComparison.OrdinalIgnoreCase))
            return null;
        // The editor asks every frame, so the last answer is kept.
        if (Volatile.Read(ref _last) is { } last && last.Item1 == text)
            return last.Item2;
        if (!AtmoChoice.TryParse(text, AtmoCatalog.Skies, out AtmoChoice choice))
            return null;
        SkyLighting result = Of(choice.Resolve(AtmoCatalog.Skies));
        Volatile.Write(ref _last, Tuple.Create(text, result));
        return result;
    }

    /// <summary>
    /// A short text that is equal for skies that light a map the same way. Saved lightmaps are keyed on it, so
    /// changing the stars or the mountains keeps them.
    /// </summary>
    public string Signature => _signature ??= Describe();

    private string? _signature;

    private string Describe()
    {
        static string C(Vector3 v) => FormattableString.Invariant($"{v.X:0},{v.Y:0},{v.Z:0}");
        static string L(SkyLamp? l) => l is null ? "-" : string.Create(CultureInfo.InvariantCulture,
            $"{l.Azimuth:0.#}/{l.Elevation:0.#}/{C(l.Photons)}/{l.Spread:0.#}");
        return $"sky1 {L(Sun)} {L(Sun2)} {C(Dome)}";
    }

    public static SkyLighting Of(AtmoValues sky)
    {
        SkyRadiance r = SkyRadiance.Of(sky);
        // A camera opens up at night, and so does the sky picture, but a match needs readable floors in both. The
        // square root keeps noon brighter than moonlight while moonlight still reaches the ground. A tenth of the
        // colour goes to white because a wall lit by pure orange loses its own colour.
        static Vector3 Settle(Vector3 light, float scale)
        {
            light = Vector3.SquareRoot(Vector3.Max(light, Vector3.Zero)) * scale;
            float grey = (light.X + light.Y + light.Z) / 3f;
            return Vector3.Lerp(light, new Vector3(grey), 0.1f);
        }
        static SkyLamp? Lamp(AtmoValues sky, string key, Vector3 light)
        {
            Vector3 photons = Settle(light, 105f);
            if (MathF.Max(photons.X, MathF.Max(photons.Y, photons.Z)) < 4f)
                return null;
            float az = sky.Get(key + "_az"), el = MathF.Max(sky.Get(key + "_el"), 0.5f);
            return new SkyLamp(SkyRadiance.Direction(az, el), az, el, photons,
                System.Math.Clamp(sky.Get(key + "_size") * 0.5f, 0.3f, 4f));
        }
        Vector3 dome = Vector3.Max(Settle(r.Up * r.Exposure, 240f), new Vector3(18f));
        return new SkyLighting(Lamp(sky, "sun", r.Sun * r.Exposure * r.SunSeen),
            Lamp(sky, "sun2", r.Sun2 * r.Exposure * r.SunSeen), dome);
    }
}

/// <summary>Light at the map before it is fitted to the lightmap range. The names match the sky generator's.</summary>
public readonly record struct SkyRadiance(Vector3 Sun, Vector3 Sun2, Vector3 Up, float Exposure, float SunSeen)
{
    private const float Earth = 6360000f, AirTop = 90000f, SunPower = 20f;
    private const int Heights = 24;

    public static Vector3 Direction(float azimuth, float elevation)
    {
        (float sa, float ca) = MathF.SinCos(azimuth * (MathF.PI / 180f));
        (float se, float ce) = MathF.SinCos(elevation * (MathF.PI / 180f));
        return new Vector3(ca * ce, sa * ce, se);
    }

    private static Vector3 Linear(Vector3 c) => new(MathF.Pow(c.X, 2.2f), MathF.Pow(c.Y, 2.2f), MathF.Pow(c.Z, 2.2f));
    private static Vector3 Exp(Vector3 v) => new(MathF.Exp(v.X), MathF.Exp(v.Y), MathF.Exp(v.Z));

    private static float Smooth(float from, float to, float x)
    {
        x = System.Math.Clamp((x - from) / (to - from), 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    private static Vector3 Density(float h)
    {
        h = MathF.Max(h, 0f);
        return new(MathF.Exp(-h / 8000f), MathF.Exp(-h / 1300f), MathF.Max(0f, 1f - MathF.Abs(h - 25000f) / 15000f));
    }

    private readonly struct Air(AtmoValues sky)
    {
        public readonly Vector3 Rayleigh = 33.1e-6f * sky.Get("air") * Linear(sky.GetColor("air_tint"));
        public readonly Vector3 Mie = 5e-6f * sky.Get("haze") * Vector3.Lerp(Vector3.One, Linear(sky.GetColor("haze_tint")), 0.85f);
        private readonly Vector3 _ozone = new Vector3(0.65f, 1.881f, 0.085f) * 1e-6f * MathF.Min(sky.Get("air"), 1.5f);
        public readonly bool Empty = sky.Get("air") + sky.Get("haze") <= 0f;

        public Vector3 Extinction(Vector3 d) => Rayleigh * d.X + Mie * 1.1f * d.Y + _ozone * d.Z;

        /// <summary>Share of a distant light that reaches a height. <paramref name="mu"/> is the sine of its elevation.</summary>
        public Vector3 Through(float h, float mu)
        {
            if (Empty)
                return mu > -0.05f ? Vector3.One : Vector3.Zero;
            float ratio = Earth / (Earth + h);
            float horizon = -MathF.Sqrt(MathF.Max(0f, 1f - ratio * ratio));
            float seen = Smooth(horizon - 0.012f, horizon + 0.006f, mu);
            if (seen <= 0f)
                return Vector3.Zero;
            const int steps = 64;
            float length = Exit(h, mu), prev = 0f;
            Vector3 depth = default;
            for (int i = 1; i <= steps; i++)
            {
                float s = i / (float)steps, at = length * s * s, mid = 0.5f * (at + prev);
                double e = (double)Earth + h;
                float r = (float)(System.Math.Sqrt(e * e + (double)mid * mid + 2.0 * e * mu * mid) - Earth);
                depth += Extinction(Density(r)) * ((at - prev) * (r < -200f ? 30f : 1f));
                prev = at;
            }
            return Exp(-depth) * seen;
        }
    }

    // Distance from a height to the top of the air.
    private static float Exit(float h, float mu)
    {
        double b = ((double)Earth + h) * mu, c = ((double)h - AirTop) * (2.0 * Earth + h + AirTop);
        return (float)(-b + System.Math.Sqrt(System.Math.Max(0.0, b * b - c)));
    }

    // The light on its way down, by height. Rows follow the square of the height because the air is thin above.
    private static Vector3[] Column(in Air air, float mu, float scale, float shift)
    {
        var rows = new Vector3[Heights];
        for (int i = 0; i < Heights; i++)
        {
            float x = i / (Heights - 1f);
            rows[i] = air.Through(x * x * AirTop * scale + shift, mu);
        }
        return rows;
    }

    private static Vector3 At(Vector3[] rows, float h)
    {
        float x = MathF.Sqrt(System.Math.Clamp(h / AirTop, 0f, 1f)) * (Heights - 1);
        int i = System.Math.Min((int)x, Heights - 2);
        return Vector3.Lerp(rows[i], rows[i + 1], x - i);
    }

    public static SkyRadiance Of(AtmoValues sky)
    {
        var air = new Air(sky);
        float eye = System.Math.Clamp(sky.Get("eye"), 20f, 9000f);
        Vector3 toSun = Direction(sky.Get("sun_az"), sky.Get("sun_el")), toSun2 = Direction(sky.Get("sun2_az"), sky.Get("sun2_el"));
        Vector3 e1 = SunPower * sky.Get("sun_power") * Linear(sky.GetColor("sun_color"));
        Vector3 e2 = SunPower * sky.Get("sun2_power") * Linear(sky.GetColor("sun2_color"));
        Vector3 sun = e1 * air.Through(eye, toSun.Z + 0.004f), sun2 = e2 * air.Through(eye, toSun2.Z + 0.004f);

        Vector3 up = air.Empty ? Vector3.Zero
            : Scattered(air, eye, toSun, e1, Linear(sky.GetColor("glow_tint")) * sky.Get("glow") * 0.35f)
                + Scattered(air, eye, toSun2, e2, Vector3.Zero);
        float cover = sky.Get("cloud_cover");
        // A cloud sheet below the map shades nothing.
        bool above = sky.Get("cloud_base") + sky.Get("cloud_depth") > eye / 1000f;
        float shade = above ? Smooth(0.36f, 0.68f, cover) * MathF.Min(sky.Get("cloud_density") * 1.4f, 1f) : 0f;
        if (above && cover > 0.02f)
        {
            float share = Smooth(0.1f, 0.8f, cover);
            Vector3 lit = (sun * MathF.Max(toSun.Z, 0f) + sun2 * MathF.Max(toSun2.Z, 0f)) / MathF.PI * (0.45f - 0.3f * shade) + up;
            Vector3 cloud = Linear(sky.GetColor("cloud_tint")) * lit * (1f - 0.65f * sky.Get("cloud_dark"))
                + Linear(sky.GetColor("cloud_glow")) * 0.5f;
            up = Vector3.Lerp(up, cloud, share * 0.8f);
        }
        return new SkyRadiance(sun, sun2, up, 0.185f * sky.Get("exposure"), MathF.Max(0.1f, 1f - 0.9f * shade));
    }

    // Light scattered down to the map by the whole sky, averaged by the height of each direction.
    private static Vector3 Scattered(in Air air, float eye, Vector3 toSun, Vector3 light, Vector3 glow)
    {
        if (light == Vector3.Zero && glow == Vector3.Zero)
            return default;
        Vector3[] once = Column(air, toSun.Z, 1f, 0f), many = Column(air, toSun.Z * 0.9f + 0.09f, 0.5f, 6000f);
        const int directions = 48, steps = 12;
        Vector3 total = default;
        float weight = 0f;
        for (int i = 0; i < directions; i++)
        {
            float z = (i + 0.5f) / directions, a = i * 2.39996f, flat = MathF.Sqrt(1f - z * z);
            var ray = new Vector3(MathF.Cos(a) * flat, MathF.Sin(a) * flat, z);
            float c = Vector3.Dot(ray, toSun), length = Exit(eye, z), prev = 0f;
            float phaseR = 0.0596831f * (1f + c * c);
            const float g = 0.76f, g2 = g * g;
            float phaseM = 0.1193662f * (1f - g2) * (1f + c * c) / ((2f + g2) * MathF.Pow(1f + g2 - 2f * g * c, 1.5f));
            Vector3 through = Vector3.One, seen = default;
            for (int k = 1; k <= steps; k++)
            {
                float s = k / (float)steps, at = length * s * s, mid = 0.5f * (at + prev), dt = at - prev;
                prev = at;
                float h = eye + mid * z + mid * mid * (1f - z * z) / (2f * Earth);
                Vector3 d = Density(h), ext = air.Extinction(d), step = Exp(-ext * dt);
                Vector3 scatR = air.Rayleigh * d.X, scatM = air.Mie * d.Y;
                Vector3 source = light * At(once, h) * (scatR * phaseR + scatM * phaseM)
                    + (scatR + scatM) * (light * At(many, h) * 0.045f + glow);
                seen += through * source * (Vector3.One - step) / Vector3.Max(ext, new Vector3(1e-12f));
                through *= step;
            }
            total += Vector3.Min(seen, new Vector3(30f)) * z;
            weight += z;
        }
        return total / weight;
    }
}
