using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Atmosphere;
using VortexArena.Engine.Collision;
using Xunit;

namespace VortexArena.Tests;

/// <summary>What the weather leaves on the ground, and how wind and walls decide where rain arrives.</summary>
public class WeatherGroundTests
{
    private const int Solid = SuperContents.Solid;
    private static readonly Vector2 East = new(1f, 0f);

    private static Brush Box(float x0, float y0, float z0, float x1, float y1, float z1, int contents = Solid)
        => Brush.FromBox(new(x0, y0, z0), new(x1, y1, z1), contents);

    // A yard with a wall across it, a thin roof on the right, and a pond at the bottom left.
    private static SkyExposure Yard(params Brush[] more) => SkyExposure.Build(
    [
        Box(-1024, -1024, -16, 1024, 1024, 0),
        Box(-16, -1024, 0, 0, 512, 200),
        Box(500, -300, 128, 900, 300, 136),
        Box(-900, -900, 0, -600, -600, 4, SuperContents.Water),
        Brush.FromBox(new(-1024, -1024, 1000), new(1024, 1024, 1016), SuperContents.Sky, Q3SurfaceFlags.Sky),
        .. more,
    ])!;

    private static AtmoValues Weather(string fall, params (string Key, float Value)[] settings)
    {
        var v = new AtmoValues(WeatherSchema.Schema);
        Assert.True(v.TrySet("fall", fall));
        foreach ((string key, float value) in settings)
            Assert.True(v.Set(key, value), key);
        return v;
    }

    private static GroundSample At(SkyExposure? map, float x, float y, AtmoValues v, float z = 0f)
        => WeatherGround.At(map, new Vector3(x, y, z), Vector3.UnitZ, v, default, WeatherMotion.MeanSlant(v));

    private static IEnumerable<Vector2> Places(float x0, float y0, float x1, float y1, float step = 17f)
    {
        for (float y = y0; y <= y1; y += step)
            for (float x = x0; x <= x1; x += step)
                yield return new Vector2(x, y);
    }

    [Fact]
    public void Dry_weather_leaves_nothing()
    {
        GroundSample s = At(Yard(), -300, 0, Weather("none"));
        Assert.Equal(GroundKind.Dry, s.Kind);
        Assert.Equal(0f, s.Wet + s.Pool + s.Cover);
    }

    [Fact]
    public void Snow_lies_in_the_open_and_not_under_the_roof()
    {
        SkyExposure map = Yard();
        AtmoValues v = Weather("snow", ("cover", 1f), ("wind", 0f));
        Assert.All(Places(-500, -400, -100, 400), p => Assert.Equal(GroundKind.Snow, At(map, p.X, p.Y, v).Kind));
        Assert.All(Places(530, -270, 870, 270), p => Assert.Equal(GroundKind.Dry, At(map, p.X, p.Y, v).Kind));
        Assert.Equal(GroundKind.Snow, At(map, 700, 0, v, 136f).Kind);
        // No map yet: everything counts as open.
        Assert.Equal(GroundKind.Snow, At(null, 700, 0, v).Kind);
        // It slides off a wall.
        Assert.Equal(0f, WeatherGround.At(map, new(-300, 0, 0), Vector3.UnitX, v, default, default).Cover);
    }

    [Theory]
    [InlineData("ash", "303030", GroundKind.Ash)]
    [InlineData("dust", "c0a060", GroundKind.Ash)]
    [InlineData("snow", "f0f4fc", GroundKind.Snow)]
    public void The_layer_is_snow_or_ash(string fall, string tint, GroundKind kind)
    {
        AtmoValues v = Weather(fall, ("cover", 1f), ("wind", 0f));
        Assert.True(v.TrySet("cover_tint", tint));
        Assert.Equal(kind, At(Yard(), -300, 0, v).Kind);
    }

    [Fact]
    public void Shipped_snow_is_snow_and_shipped_ash_is_ash()
    {
        Assert.False(WeatherGround.IsAsh(AtmoCatalog.Weathers.Find("snow")!.Values));
        Assert.True(WeatherGround.IsAsh(AtmoCatalog.Weathers.Find("ashfall")!.Values));
    }

    [Fact]
    public void Puddles_cover_a_part_of_the_yard_and_grow_with_the_setting()
    {
        SkyExposure map = Yard();
        int Pools(float puddles)
        {
            AtmoValues v = Weather("rain", ("wet", 0.6f), ("puddles", puddles), ("wind", 0f));
            return Places(-560, -560, -100, 900).Count(p => At(map, p.X, p.Y, v).Kind == GroundKind.Puddle);
        }
        int all = Places(-560, -560, -100, 900).Count(), few = Pools(0.3f), some = Pools(0.6f), most = Pools(1f);
        Assert.Equal(0, Pools(0f));
        Assert.InRange(some, all / 50, all * 3 / 4);
        Assert.True(few < some && some < most, $"{few} {some} {most} of {all}");
        AtmoValues wet = Weather("rain", ("wet", 0.6f), ("wind", 0f));
        Assert.All(Places(-560, -560, -100, 900, 61f), p => Assert.Equal(GroundKind.Wet, At(map, p.X, p.Y, wet).Kind));
        Assert.Equal(GroundKind.Dry, At(map, 700, 0, wet).Kind);
    }

    [Fact]
    public void A_shore_has_no_hard_edge()
    {
        // Water deepens over several units: most steps of one unit along the shore change it by less than a quarter.
        AtmoValues v = Weather("rain", ("puddles", 0.6f), ("wind", 0f));
        var steps = new List<float>();
        for (float y = -800f; y < 800f; y += 40f)
        {
            float before = At(null, -800, y, v).Pool;
            for (float x = -799f; x < 800f; x += 1f)
            {
                float pool = At(null, x, y, v).Pool;
                if (MathF.Abs(pool - before) > 0.02f)
                    steps.Add(MathF.Abs(pool - before));
                before = pool;
            }
        }
        steps.Sort();
        Assert.True(steps.Count > 1000, $"only {steps.Count} points of shore");
        Assert.InRange(steps[steps.Count / 2], 0f, 0.13f);
        Assert.InRange(steps[steps.Count * 9 / 10], 0f, 0.30f);
    }

    [Fact]
    public void Damp_ground_surrounds_the_water()
    {
        AtmoValues v = Weather("none", ("puddles", 0.6f));
        int halo = 0;
        foreach (Vector2 p in Places(-800, -800, 800, 800, 9f))
        {
            GroundSample s = At(null, p.X, p.Y, v);
            if (s.Pool >= 0.05f)
                Assert.True(s.Wet > 0.5f);
            else if (s.Wet > 0.1f)
                halo++;
        }
        Assert.True(halo > 500, $"{halo}");
    }

    [Fact]
    public void Nothing_lies_on_open_water()
    {
        SkyExposure map = Yard();
        Assert.True(map.IsLiquid(-750, -750));
        Assert.False(map.IsLiquid(-300, 0));
        Assert.False(map.IsLiquid(-5000, 0));
        Assert.Equal(0, map.Low.Count(l => l is > 0 and < SkyExposure.LeastLow));
        foreach (AtmoValues v in new[] { Weather("snow", ("cover", 1f), ("wind", 0f)), Weather("rain", ("wet", 1f), ("puddles", 1f), ("wind", 0f)) })
            Assert.All(Places(-870, -870, -630, -630), p => Assert.Equal(GroundKind.Dry, At(map, p.X, p.Y, v, 4f).Kind));
    }

    [Theory]
    [InlineData(SuperContents.Lava)]
    [InlineData(SuperContents.Slime)]
    [InlineData(SuperContents.Water)]
    public void A_bridge_over_a_liquid_still_gets_snow(int liquid)
    {
        SkyExposure map = Yard(Box(200, 600, 0, 500, 900, 4, liquid), Box(300, 600, 40, 400, 900, 48));
        AtmoValues v = Weather("snow", ("cover", 1f), ("wind", 0f));
        Assert.True(map.IsLiquid(230, 750));
        Assert.False(map.IsLiquid(350, 750));
        Assert.Equal(GroundKind.Snow, At(map, 350, 750, v, 48f).Kind);
        Assert.Equal(GroundKind.Dry, At(map, 230, 750, v, 4f).Kind);
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.6f)]
    public void The_lee_of_a_wall_stays_dry(float slope)
    {
        // The wall is 200 high, so its rain shadow is 200 times the slope long.
        SkyExposure map = Yard();
        Vector2 slant = East * slope;
        float shadow = 200f * slope;
        foreach (int steps in new[] { 6, 8, 10, 16 })
        {
            for (float x = 6f; x < shadow * 0.75f; x += 3f)
                Assert.True(map.RainReach(new(x, -200, 1), slant, steps) < 0.05f, $"{steps} steps: rain at {x}");
            for (float x = shadow * 1.25f; x < 480f; x += 3f)
                Assert.True(map.RainReach(new(x, -200, 1), slant, steps) > 0.95f, $"{steps} steps: no rain at {x}");
            // The windward side gets it all, up to the wall.
            Assert.Equal(1f, map.RainReach(new(-30, -200, 1), slant, steps), 2);
            // Beyond the end of the wall there is nothing in the way.
            Assert.Equal(1f, map.RainReach(new(100, 700, 1), slant, steps), 2);
            // High up, the drop has passed over the wall.
            Assert.Equal(1f, map.RainReach(new(60, -200, 190), slant, steps), 2);
        }
    }

    [Fact]
    public void The_edge_of_the_shaft_is_soft()
    {
        SkyExposure map = Yard();
        float[] edge = Enumerable.Range(0, 140).Select(i => map.RainReach(new(130 + i, -200, 1), East, 10)).ToArray();
        Assert.True(edge.Count(r => r is > 0.05f and < 0.95f) >= 8);
        for (int i = 1; i < edge.Length; i++)
            Assert.True(edge[i] >= edge[i - 1] - 0.3f, $"a gap at {130 + i}");
    }

    [Fact]
    public void Rain_slants_in_under_an_eave_but_not_through_the_roof()
    {
        SkyExposure map = Yard();
        // The windward edge of the roof is at 500 and 128 high.
        Assert.True(map.RainReach(new(520, 0, 1), East, 8) > 0.9f);
        Assert.True(map.RainReach(new(700, 0, 1), East, 8) < 0.05f);
        for (float z = 100f; z < 128f; z += 2f)
            for (float x = 560f; x < 880f; x += 20f)
                for (float bias = 0f; bias < 14f; bias += 3f)
                    Assert.Equal(0f, map.RainReach(new(x, 0, z), East * 1.3f, 8, bias));
        // On the lee side the dry ground reaches out from under the roof.
        Assert.True(map.RainReach(new(950, 0, 1), East, 8) < 0.05f);
        Assert.Equal(1f, map.RainReach(new(950, 0, 1), Vector2.Zero, 8));
    }

    [Fact]
    public void A_courtyard_gets_a_slanted_shaft()
    {
        // Open between 200 and 400, under a sky hole in a thick roof 160 high.
        SkyExposure map = SkyExposure.Build(
        [
            Box(-600, -400, -16, 1200, 400, 0), Box(-600, -400, 160, 200, 400, 200), Box(400, -400, 160, 1200, 400, 200),
            Brush.FromBox(new(-600, -400, 1000), new(1200, 400, 1016), SuperContents.Sky, Q3SurfaceFlags.Sky),
        ])!;
        Vector2 slant = East * 0.5f;
        Assert.True(map.RainReach(new(220, 0, 1), slant, 10) < 0.05f);
        Assert.True(map.RainReach(new(350, 0, 1), slant, 10) > 0.95f);
        Assert.True(map.RainReach(new(420, 0, 1), slant, 10) > 0.8f);
        Assert.True(map.RainReach(new(560, 0, 1), slant, 10) < 0.05f);
        Assert.Equal((0f, 1f, 0f), (map.RainReach(new(190, 0, 1), default, 10), map.RainReach(new(210, 0, 1), default, 10), map.RainReach(new(420, 0, 1), default, 10)));
    }

    [Fact]
    public void Without_wind_only_the_column_counts()
    {
        SkyExposure map = Yard();
        foreach (Vector2 p in Places(-1000, -1000, 1000, 1000, 53f))
            foreach (float z in new[] { 1f, 64f, 150f })
                Assert.Equal(map.TopAt(p.X, p.Y) > z + 2f ? 0f : 1f, map.RainReach(new(p, z), new Vector2(0.02f, -0.02f), 8));
    }

    [Fact]
    public void Wind_moves_the_dry_ground_of_the_evaluator_too()
    {
        SkyExposure map = Yard();
        AtmoValues calm = Weather("rain", ("wet", 1f), ("wind", 0f)), storm = Weather("rain", ("wet", 1f), ("wind", 20f), ("wind_az", 0f));
        Assert.Equal(GroundKind.Wet, At(map, 100, -200, calm).Kind);
        Assert.Equal(GroundKind.Dry, At(map, 100, -200, storm).Kind);
        Assert.Equal(GroundKind.Dry, At(map, 535, 0, calm).Kind);
        Assert.Equal(GroundKind.Wet, At(map, 535, 0, storm).Kind);
        Assert.Equal(GroundKind.Wet, At(map, -100, -200, storm).Kind);
    }

    [Fact]
    public void Slant_follows_wind_and_fall_speed_and_has_a_limit()
    {
        Assert.Equal(Vector2.Zero, WeatherMotion.MeanSlant(Weather("none", ("wind", 30f))));
        Assert.Equal(Vector2.Zero, WeatherMotion.MeanSlant(Weather("leaves", ("wind", 30f))));
        Assert.Equal(Vector2.Zero, WeatherMotion.MeanSlant(Weather("rain", ("wind", 30f), ("amount", 0f))));
        Vector2 east = WeatherMotion.MeanSlant(Weather("rain", ("wind", 14f), ("wind_az", 0f)));
        Assert.Equal(1f, east.X, 3);
        Assert.Equal(0f, east.Y, 3);
        Vector2 north = WeatherMotion.MeanSlant(Weather("rain", ("wind", 14f), ("wind_az", 90f), ("speed", 2f)));
        Assert.Equal(0.5f, north.Y, 3);
        Assert.Equal(WeatherMotion.MostSlant, WeatherMotion.MeanSlant(Weather("rain", ("wind", 40f), ("speed", 0.2f))).Length(), 3);
        Assert.Equal(WeatherMotion.MostDrift, WeatherMotion.MeanSlant(Weather("snow", ("wind", 40f))).Length(), 3);
        Assert.Equal(Vector2.Zero, WeatherMotion.Slant(new(100f, 0f), 0f));
    }

    [Fact]
    public void Puddles_swell_and_shrink_within_bounds()
    {
        AtmoValues storm = Weather("rain", ("puddles", 1f), ("amount", 1f), ("gusts", 1f));
        float lowest = 1f, highest = -1f, jump = 0f, before = float.NaN;
        for (double t = 0.0; t < 400.0; t += 0.05)
        {
            float gust = WeatherMotion.Gust((float)t, 1f);
            Assert.InRange(gust, 0.15f, 1.85f);
            PuddleTide tide = WeatherMotion.Tide(t, storm, gust);
            foreach (float phase in new[] { 0f, 2f, 7f })
                Assert.InRange(tide.At(phase), -PuddleTide.Most, PuddleTide.Most);
            float now = tide.At(3f);
            (lowest, highest) = (MathF.Min(lowest, now), MathF.Max(highest, now));
            if (!float.IsNaN(before))
                jump = MathF.Max(jump, MathF.Abs(now - before));
            before = now;
        }
        Assert.True(highest - lowest > 0.03f, $"{lowest} to {highest}");
        Assert.InRange(jump, 0f, 0.002f);   // no steps, also where an angle starts again
        // A gust pushes the water up, a lull lets it fall. Without puddles nothing moves.
        Assert.True(WeatherMotion.Tide(5, storm, 1.6f).Swell > WeatherMotion.Tide(5, storm, 0.4f).Swell);
        Assert.Equal((0f, 0f), (WeatherMotion.Tide(5, Weather("rain"), 1.6f).Swell, WeatherMotion.Tide(5, Weather("rain"), 1.6f).Reach));
        // Places take turns.
        PuddleTide one = WeatherMotion.Tide(11, storm, 1f);
        Assert.True(MathF.Abs(one.At(0f) - one.At(MathF.PI)) > 0.005f);
    }

    [Fact]
    public void The_tide_moves_the_shore_but_not_the_puddle()
    {
        var full = new PuddleTide(0f, 0f, PuddleTide.Most, 0f);
        var empty = new PuddleTide(0f, 0f, -PuddleTide.Most, 0f);
        AtmoValues v = Weather("rain", ("puddles", 0.6f), ("wind", 0f));
        int high = 0, low = 0;
        foreach (Vector2 p in Places(-800, -800, 800, 800, 23f))
        {
            var at = new Vector3(p, 0f);
            float a = WeatherGround.At(null, at, Vector3.UnitZ, v, full, default).Pool, b = WeatherGround.At(null, at, Vector3.UnitZ, v, empty, default).Pool;
            Assert.True(a >= b);
            high += a > 0.5f ? 1 : 0;
            low += b > 0.5f ? 1 : 0;
        }
        Assert.True(low > 0 && low < high, $"{low} {high}");
    }

    [Fact]
    public void The_shelter_pyramid_never_hides_a_wall()
    {
        SkyExposure map = Yard();
        Assert.Equal(map.Top.Max(), map.Peaks[^1]);
        int w = map.Width, h = map.Height, half = w / 2;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                Assert.True(map.Peaks[Math.Min(y / 2, h / 2 - 1) * half + Math.Min(x / 2, half - 1)] >= map.Top[y * w + x]);
        Assert.Equal(map.Top.Length * 2, map.Gap.Length);
    }

    [Fact]
    public void Shaders_use_the_same_numbers()
    {
        string Shader(string name) => File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "atmosphere", "shaders", name + ".glsl.inc"));
        static string N(float x) => x.ToString("0.0###", CultureInfo.InvariantCulture);
        string map = Shader("weather_map"), pool = Shader("weather_pool"), ground = Shader("weather_ground"), fall = Shader("weather_fall");
        Assert.Contains($"slope < {N(SkyExposure.ReachStraight)}", map);
        Assert.Contains($"along = {N(SkyExposure.ReachNear)}, ratio = pow({N(SkyExposure.ReachFar)} / {N(SkyExposure.ReachNear)}", map);
        Assert.Contains($"max(cell, {N(SkyExposure.ReachIn)})", map);
        Assert.Contains($"slant.xy, {WeatherGround.Steps},", ground);
        Assert.Contains($"{N(WeatherMotion.MostSlant)} / max(length(slant)", fall);
        Assert.Contains("(0.80 - puddles * 0.46)", pool);
        Assert.Contains("(wide.rg - 0.5) * 90.0", pool);
        Assert.Contains("cut(-0.004, 0.050, lap)", ground);
        // The same phase of the swing in both.
        Assert.Contains("tide.z + tide.w * (0.6 * sin(tide.x + phase) + 0.4 * sin(tide.y + phase * 1.7))", pool);
    }

    [Fact]
    public void The_noise_picture_repeats_without_a_seam()
    {
        Assert.Equal(WeatherNoise.Size * WeatherNoise.Size * 4, WeatherNoise.Pixels.Length);
        Vector4 a = WeatherNoise.Sample(0.2f, 0.7f), b = WeatherNoise.Sample(-3.8f, 5.7f);
        Assert.True(Vector4.Distance(a, b) < 1e-3f);
        for (int i = 0; i < 50; i++)
            Assert.InRange(MathF.Abs(WeatherNoise.Sample(0.9999f, i / 50f).X - WeatherNoise.Sample(0.0001f, i / 50f).X), 0f, 0.05f);
    }
}
