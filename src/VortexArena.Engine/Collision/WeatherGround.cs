// What the weather has left on the ground at one place. The formulas are those of the shaders weather_ground.glsl.inc
// and weather_pool.glsl.inc: a change in one of them must be made in the other as well.
using System;
using System.Numerics;
using VortexArena.Common.Atmosphere;

namespace VortexArena.Engine.Collision;

public static class WeatherGround
{
    /// <summary>Places looked at along the path of slanted rain, for the ground.</summary>
    public const int Steps = 16;

    private static readonly AtmoParam Fall = P("fall"), Wetness = P("wet"), Puddles = P("puddles"), Cover = P("cover"), CoverTint = P("cover_tint");

    private static AtmoParam P(string key) => WeatherSchema.Schema[key];

    /// <param name="map">Null while it is not known: everything then lies open.</param>
    /// <param name="p">A point of the ground.</param>
    /// <param name="normal">Of the ground there.</param>
    /// <param name="slant">From <see cref="WeatherMotion.MeanSlant"/>.</param>
    public static GroundSample At(SkyExposure? map, Vector3 p, Vector3 normal, AtmoValues weather, PuddleTide tide, Vector2 slant)
    {
        ArgumentNullException.ThrowIfNull(weather);
        // The shaders' x and z.
        Vector2 at = new(p.X, -p.Y);
        float open = 1f, above = 0f, low = 0f, lake = 0f;
        if (map is not null)
        {
            Vector4 jitter = Noise(at / 125f);
            Vector2 shift = new Vector2(jitter.Y - 0.5f, jitter.W - 0.5f) * new Vector2(1.2f, 0.5f);
            open = Openness(map, p, shift, out above);
            float slope = slant.Length();
            if (slope > SkyExposure.ReachStraight)
            {
                Vector3 from = p + normal * (2f + map.Cell * 0.5f) + new Vector3(shift.X, shift.Y, 0f) * map.Cell;
                float reach = map.RainReach(from, slant, Steps, Slack(map));
                open = float.Lerp(open, reach, SkyExposure.Smooth(SkyExposure.ReachStraight, 0.14f, slope));
            }
            low = Lowness(map, p);
            lake = (1f - Cut(0.10f, 0.22f, low)) * (1f - Cut(6f, 14f, above));
            low = System.Math.Clamp((low - 0.5f) * 0.55f, -0.12f, 0.20f);
            open *= 1f - lake;
        }
        if (open < 0.004f)
            return default;
        float cell = map?.Cell ?? 8f, grounded = 1f - Cut(5f + cell, 12f + cell, above), up = normal.Z;
        WaterAt(at, low, out float big, out Vector4 fine, out float damp, out float depth, weather.Get(Puddles), tide);

        float wet = weather.Get(Wetness) * open * float.Lerp(0.45f + 0.4f * fine.Y, 1f, Cut(0.2f, 0.7f, up)) * Cut(-0.6f, -0.1f, up);
        float level = Cut(0.955f, 0.99f, up) * grounded * open, pool = 0f, puddles = weather.Get(Puddles);
        if (puddles > 0f)
        {
            pool = Cut(-0.004f, 0.050f, depth) * level;
            wet = MathF.Max(wet, damp * level * MathF.Min(puddles * 3f, 1f));
        }
        float cover = 0f, amount = weather.Get(Cover);
        if (amount > 0f)
        {
            float lie = Cut(0.45f, 0.85f, up) * grounded * open, patchy = big * 0.5f + fine.X * 0.3f + fine.Y * 0.2f;
            cover = Cut(0.98f - amount * 1.05f, 1.16f - amount, patchy + amount * 0.22f) * lie * float.Lerp(0.86f, 1f, fine.W);
            cover *= 1f - pool * (1f - amount);
            pool *= 1f - cover;
            wet *= 1f - cover * 0.6f;
        }
        GroundKind kind = cover > 0.35f ? IsAsh(weather) ? GroundKind.Ash : GroundKind.Snow
            : pool > 0.35f ? GroundKind.Puddle : wet > 0.2f ? GroundKind.Wet : GroundKind.Dry;
        return new GroundSample(open, wet, pool, cover, kind);
    }

    /// <summary>Height of the water over the ground in the unit of the noise. Below zero the place is dry.</summary>
    public static float WaterDepth(Vector3 p, float low, float puddles, PuddleTide tide)
    {
        WaterAt(new Vector2(p.X, -p.Y), low, out _, out _, out _, out float depth, puddles, tide);
        return depth;
    }

    /// <summary>True when the layer on the ground is ash, dust or sand and not snow.</summary>
    public static bool IsAsh(AtmoValues weather)
    {
        ArgumentNullException.ThrowIfNull(weather);
        if ((PrecipKind)weather.GetChoice(Fall) is PrecipKind.Ash or PrecipKind.Embers or PrecipKind.Dust)
            return true;
        return Vector3.Dot(weather.GetColor(CoverTint), new Vector3(0.2126f, 0.7152f, 0.0722f)) < 0.55f;
    }

    private static void WaterAt(Vector2 at, float low, out float big, out Vector4 fine, out float damp, out float depth, float puddles, PuddleTide tide)
    {
        Vector4 wide = Noise(at / 1250f);
        big = wide.X;
        fine = Noise(at / 250f);
        Vector2 warp = new Vector2(wide.X - 0.5f, wide.Y - 0.5f) * 90f, q = at + warp * 0.4f;
        float basin = Noise((at + warp) / 620f + new Vector2(0.31f)).X;
        Vector4 mote = Noise(new Vector2(0.8f * q.X - 0.6f * q.Y, 0.6f * q.X + 0.8f * q.Y) / 83f);
        float fill = big * 0.31f + basin * 0.48f + fine.X * 0.08f + fine.Y * 0.03f + mote.X * 0.04f + mote.Y * 0.02f + (fine.W - 0.5f) * 0.006f + low;
        depth = fill + tide.At((big + basin) * 9f) - (0.80f - puddles * 0.46f);
        damp = Cut(-float.Lerp(0.045f, 0.14f, mote.X), 0f, depth);
    }

    private static float Slack(SkyExposure map) => 5f + map.Cell;

    // Softened over the four nearest columns.
    private static float Openness(SkyExposure map, Vector3 p, Vector2 shift, out float above)
    {
        float x = (p.X - map.Origin.X) / map.Cell + shift.X - 0.5f, y = (p.Y - map.Origin.Y) / map.Cell + shift.Y - 0.5f;
        int cx = (int)MathF.Floor(x), cy = (int)MathF.Floor(y);
        above = 0f;
        if (cx < 0 || cy < 0 || cx + 1 >= map.Width || cy + 1 >= map.Height)
            return 0f;
        float fx = x - cx, fy = y - cy, slack = Slack(map), open = 0f, highest = SkyExposure.Nothing;
        for (int i = 0; i < 4; i++)
        {
            float top = map.Top[(cy + (i >> 1)) * map.Width + cx + (i & 1)];
            float weight = ((i & 1) == 0 ? 1f - fx : fx) * (i >> 1 == 0 ? 1f - fy : fy);
            open += weight * (1f - Cut(p.Z + slack, p.Z + slack + 4f, top));
            highest = MathF.Max(highest, top);
        }
        above = p.Z - highest;
        return open;
    }

    private static float Lowness(SkyExposure map, Vector3 p)
    {
        float x = (p.X - map.Origin.X) / map.Cell - 0.5f, y = (p.Y - map.Origin.Y) / map.Cell - 0.5f;
        int cx = (int)MathF.Floor(x), cy = (int)MathF.Floor(y);
        float Texel(int tx, int ty) => map.Low[System.Math.Clamp(ty, 0, map.Height - 1) * map.Width + System.Math.Clamp(tx, 0, map.Width - 1)] / 255f;
        return float.Lerp(float.Lerp(Texel(cx, cy), Texel(cx + 1, cy), x - cx), float.Lerp(Texel(cx, cy + 1), Texel(cx + 1, cy + 1), x - cx), y - cy);
    }

    private static Vector4 Noise(Vector2 at) => WeatherNoise.Sample(at.X, at.Y);

    private static float Cut(float from, float to, float x) => SkyExposure.Smooth(from, to, x);
}
