using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Atmosphere;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>Footprints: who makes them, what kind they are, and how they go away.</summary>
public class FootprintTests
{
    private static AtmoValues Weather(string fall, float amount = 0.5f)
    {
        var v = new AtmoValues(WeatherSchema.Schema);
        Assert.True(v.TrySet("fall", fall));
        v.Set("amount", amount);
        return v;
    }

    private static readonly AtmoValues Calm = Weather("none", 0f);
    private static readonly GroundSample Dry = default, Snow = new(1f, 0f, 0f, 1f, GroundKind.Snow), Ash = new(1f, 0f, 0f, 1f, GroundKind.Ash),
        Puddle = new(1f, 1f, 1f, 0f, GroundKind.Puddle), Wet = new(1f, 0.8f, 0f, 0f, GroundKind.Wet);

    private static void Add(FootprintRing ring, PrintKind kind, float x = 0f)
        => ring.Add(new Vector3(x, 0f, 0f), Vector3.UnitZ, 0f, kind, true, 1f);

    private static float SecondsUntilGone(PrintKind kind, AtmoValues weather)
    {
        var ring = new FootprintRing(4);
        Add(ring, kind);
        float t = 0f;
        for (; ring.Any && t < 1000f; t += 0.1f)
            ring.Tick(0.1f, weather);
        Assert.Equal(1f, ring.Wear(ring.Prints[0]));
        return t;
    }

    [Fact]
    public void A_new_print_is_fresh_and_wears_out()
    {
        var ring = new FootprintRing(8);
        Assert.False(ring.Any);
        ring.Tick(5f, Calm);
        Add(ring, PrintKind.Snow, 3f);
        Assert.True(ring.Any);
        Assert.Equal(1, ring.Count);
        Assert.Equal(3f, ring.Prints[0].Position.X);
        Assert.Equal(0f, ring.Wear(ring.Prints[0]));
        int version = ring.Version;
        float before = 0f;
        for (int i = 0; i < 20; i++)
        {
            ring.Tick(5f, Calm);
            float wear = ring.Wear(ring.Prints[0]);
            Assert.True(wear > before);
            before = wear;
        }
        Assert.Equal(version, ring.Version);   // fading sends nothing to the graphics card
        ring.Clear();
        Assert.Equal((0, false), (ring.Count, ring.Any));
        Assert.NotEqual(version, ring.Version);
    }

    [Fact]
    public void Falling_snow_fills_prints_and_rain_washes_them_out()
    {
        Assert.InRange(SecondsUntilGone(PrintKind.Snow, Calm), 100f, 140f);
        Assert.InRange(SecondsUntilGone(PrintKind.Snow, Weather("snow", 1f)), 15f, 35f);
        Assert.True(SecondsUntilGone(PrintKind.Snow, Weather("snow", 1f)) < SecondsUntilGone(PrintKind.Snow, Weather("snow", 0.3f)));
        Assert.True(SecondsUntilGone(PrintKind.Ash, Weather("ash", 1f)) < SecondsUntilGone(PrintKind.Ash, Weather("snow", 1f)));
        Assert.True(SecondsUntilGone(PrintKind.Wet, Weather("rain", 1f)) < SecondsUntilGone(PrintKind.Wet, Calm) * 0.5f);
        // A track is indoors, where the weather does not reach.
        Assert.Equal(SecondsUntilGone(PrintKind.Track, Calm), SecondsUntilGone(PrintKind.Track, Weather("rain", 1f)));
        Assert.InRange(SecondsUntilGone(PrintKind.Wake, Weather("rain", 1f)), 1f, 2f);
    }

    [Fact]
    public void A_full_ring_drops_the_oldest()
    {
        var ring = new FootprintRing(16);
        for (int i = 0; i < 41; i++)
            Add(ring, PrintKind.Snow, i);
        Assert.Equal((16, 16), (ring.Count, ring.Capacity));
        Assert.Equal(Enumerable.Range(25, 16).Select(i => (float)i), ring.Prints.ToArray().Select(p => p.Position.X).Order());
        Assert.Throws<ArgumentOutOfRangeException>(() => new FootprintRing(0));
    }

    [Fact]
    public void Wear_stays_exact_after_days()
    {
        // The clocks start again now and then. No print may notice.
        var ring = new FootprintRing(4);
        for (int i = 0; i < 2900; i++)
        {
            Add(ring, PrintKind.Wake);
            float rate = FootprintRing.WearRate(PrintKind.Wake, Calm);
            ring.Tick(0.5f / rate, Calm);
            Assert.Equal(0.5f, ring.Wear(ring.Prints[i % 4]), 3);
            ring.Tick(0.5f / rate, Calm);
            Assert.InRange(ring.Clocks[(int)PrintKind.Wake], 0f, 2050f);
        }
    }

    [Fact]
    public void Each_ground_gets_its_own_print()
    {
        foreach ((GroundSample ground, PrintKind kind) in new[] { (Snow, PrintKind.Snow), (Ash, PrintKind.Ash), (Puddle, PrintKind.Wake), (Wet, PrintKind.Wet) })
        {
            var ring = new FootprintRing(4);
            new WetSoles().Step(ring, ground, Vector3.One, Vector3.UnitZ, 0.5f, true, 0.8f, 0);
            Footprint p = Assert.Single(ring.Prints.ToArray());
            Assert.Equal((kind, true, 0.5f), (p.Kind, p.Left, p.Yaw));
            Assert.InRange(p.Strength, 0.3f, 0.8f);
        }
        var none = new FootprintRing(4);
        new WetSoles().Step(none, Dry, Vector3.One, Vector3.UnitZ, 0f, true, 1f, 0);
        Assert.Equal(0, none.Count);
    }

    [Theory]
    [InlineData(GroundKind.Puddle, 6)]
    [InlineData(GroundKind.Wet, 4)]
    [InlineData(GroundKind.Snow, 2)]
    [InlineData(GroundKind.Ash, 0)]
    public void Wet_soles_leave_a_few_fading_tracks(GroundKind from, int tracks)
    {
        var ring = new FootprintRing(64);
        var soles = new WetSoles();
        GroundSample start = from switch { GroundKind.Puddle => Puddle, GroundKind.Wet => Wet, GroundKind.Snow => Snow, _ => Ash };
        soles.Step(ring, start, default, Vector3.UnitZ, 0f, true, 0.9f, 0);
        for (int i = 1; i < 15; i++)
            soles.Step(ring, Dry, default, Vector3.UnitZ, 0f, i % 2 == 0, 0.9f, i * 0.35);
        float[] strength = ring.Prints.ToArray().Where(p => p.Kind == PrintKind.Track).Select(p => p.Strength).ToArray();
        // Time dries them as well, so one fewer is fine.
        Assert.InRange(strength.Length, Math.Max(0, tracks - 1), tracks);
        Assert.Equal(strength.OrderDescending(), strength);
    }

    [Fact]
    public void Soles_dry_while_standing()
    {
        var ring = new FootprintRing(8);
        var soles = new WetSoles();
        soles.Soak(0);
        Assert.Equal(WetSoles.FromPuddle, soles.Water);
        soles.Step(ring, Dry, default, Vector3.UnitZ, 0f, true, 1f, 60);
        Assert.Equal(0, ring.Count);
    }

    private static List<(float Time, Footfall Step)> Walk(Func<float, (Vector3 Origin, Vector3 Velocity, bool Ground)> path, float seconds, float fps = 60f, float yaw = 0f, bool ducked = false)
    {
        var steps = new List<(float, Footfall)>();
        float t = 0f;
        var tracker = new StrideTracker(s => steps.Add((t, s)));
        for (int i = 0; t < seconds; i++)
        {
            t = i / fps;
            var (origin, velocity, ground) = path(t);
            tracker.Advance(origin, velocity, yaw, ground, ducked, i == 0 ? 1f / fps : 1f / fps);
        }
        return steps;
    }

    [Theory]
    [InlineData(30f)]
    [InlineData(60f)]
    [InlineData(240f)]
    public void The_local_player_steps_left_and_right_in_rhythm(float fps)
    {
        var steps = Walk(t => (new(360f * t, 0f, 24f), new(360f, 0f, 0f), true), 5f, fps);
        Assert.InRange(steps.Count, 5f * StrideTracker.Cadence(360f, false) - 2f, 5f * StrideTracker.Cadence(360f, false) + 1f);
        for (int i = 1; i < steps.Count; i++)
        {
            Assert.NotEqual(steps[i - 1].Step.Left, steps[i].Step.Left);
            Assert.InRange(steps[i].Step.Position.X - steps[i - 1].Step.Position.X, 40f, 140f);
        }
        // Facing east, left is north.
        Assert.All(steps, s => Assert.Equal(s.Step.Left ? 6f : -6f, s.Step.Position.Y, 2));
        Assert.All(steps, s => Assert.Equal(0f, s.Step.Position.Z, 2));
        Assert.All(steps, s => Assert.InRange(s.Step.Strength, 0.5f, 0.95f));
    }

    [Fact]
    public void Standing_flying_and_teleporting_make_no_steps()
    {
        Assert.Empty(Walk(_ => (new(0f, 0f, 24f), default, true), 5f));
        Assert.Empty(Walk(t => (new(500f * t, 0f, 300f), new(500f, 0f, 0f), false), 5f));
        Assert.Empty(Walk(t => (new(t < 1f ? 0f : 3000f, 0f, 24f), default, true), 2f));
    }

    [Fact]
    public void A_landing_puts_both_boots_down()
    {
        var steps = Walk(t => t < 1f ? (new(0f, 0f, 24f + 400f * (1f - t)), new(0f, 0f, -400f), false) : (new(0f, 0f, 24f), default, true), 2f);
        Assert.Equal(2, steps.Count);
        Assert.NotEqual(steps[0].Step.Left, steps[1].Step.Left);
        Assert.Equal(Footfall.OfLanding(400f), steps[0].Step.Strength, 3);
        Assert.True(Footfall.OfLanding(900f) > Footfall.OfLanding(100f));
        Assert.Equal(Footfall.OfLanding(900f), Footfall.OfLanding(5000f));
    }
}
