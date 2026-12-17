using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Presentation;
using VortexArena.Engine.Particles;
using VortexArena.Net.Capture;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T65] The seeded visual random streams (video-capture.md §11.7): reseeding repeats every stream, the streams are
/// independent of each other's draw counts, the <see cref="System.Random"/> surface keeps its contracts, and the seed
/// policy (<see cref="VisualSeed"/>, <see cref="ReplayVisualSeeding"/>) depends on recorded data and the request only.
/// </summary>
public sealed class VisualRandomTests
{
    private static List<ulong> Take(VisualRng rng, int n) => Enumerable.Range(0, n).Select(_ => rng.NextULong()).ToList();

    [Fact]
    public void Reseeding_Repeats_Every_Stream()
    {
        var set = new VisualRandomSet(1234);
        var first = Enum.GetValues<VisualStream>().Select(s => Take(set.Get(s), 16)).ToList();
        set.Reseed(1234);
        var again = Enum.GetValues<VisualStream>().Select(s => Take(set.Get(s), 16)).ToList();
        Assert.Equal(first, again);
        // And an independent set with the same seed agrees (nothing hides in process state).
        var other = new VisualRandomSet(1234);
        Assert.Equal(first, Enum.GetValues<VisualStream>().Select(s => Take(other.Get(s), 16)).ToList());
    }

    [Fact]
    public void Streams_Do_Not_Shift_Each_Other()
    {
        // The whole point of per-system streams: a change in how much the casings draw leaves the gibs alone.
        var a = new VisualRandomSet(99);
        var b = new VisualRandomSet(99);
        Take(b.Get(VisualStream.Casings), 1000);
        b.Get(VisualStream.Decals).NextDouble();
        Assert.Equal(Take(a.Get(VisualStream.Gibs), 32), Take(b.Get(VisualStream.Gibs), 32));
        Assert.Equal(Take(a.Get(VisualStream.Particles), 32), Take(b.Get(VisualStream.Particles), 32));
    }

    [Fact]
    public void Streams_Are_Distinct_And_Seeds_Matter()
    {
        var set = new VisualRandomSet(7);
        var heads = Enum.GetValues<VisualStream>().Select(s => set.Get(s).NextULong()).ToList();
        Assert.Equal(heads.Count, heads.Distinct().Count());
        Assert.Equal(VisualRandomSet.StreamCount, Enum.GetValues<VisualStream>().Length);
        Assert.NotEqual(Take(new VisualRandomSet(7).Get(VisualStream.Gibs), 4), Take(new VisualRandomSet(8).Get(VisualStream.Gibs), 4));
    }

    [Fact]
    public void Unseeded_Sets_Differ_And_Unseed_Leaves_The_Seed()
    {
        var a = new VisualRandomSet();
        var b = new VisualRandomSet();
        Assert.Null(a.Seed);
        Assert.NotEqual(Take(a.Get(VisualStream.Effects), 4), Take(b.Get(VisualStream.Effects), 4));
        a.Reseed(5);
        var seeded = Take(a.Get(VisualStream.Effects), 4);
        a.Unseed();
        Assert.Null(a.Seed);
        Assert.NotEqual(seeded, Take(a.Get(VisualStream.Effects), 4));
    }

    [Fact]
    public void Random_Surface_Keeps_Its_Ranges()
    {
        var r = new VisualRng(42);
        for (int i = 0; i < 20_000; i++)
        {
            double d = r.NextDouble();
            Assert.InRange(d, 0.0, 0.9999999999999999);
            float f = r.NextSingle();
            Assert.True(f >= 0f && f < 1f);
            Assert.InRange(r.Next(), 0, int.MaxValue - 1);
            Assert.InRange(r.Next(7), 0, 6);
            Assert.InRange(r.Next(-3, 4), -3, 3);
            Assert.InRange(r.RangeInclusive(1, 3), 1, 3);
            Assert.InRange(r.NextRaw31(), 0, ParticleRandom.RandMax);
            Assert.InRange(r.Signed(), -1f, 1f);
            Assert.InRange(r.Range(-1.0, 1.0), -1.0, 1.0);
            Assert.InRange(r.NextInt64(10, 20), 10, 19);
        }
        Assert.Equal(0, r.Next(1));
        Assert.Equal(5, r.Next(5, 5));
        Assert.Equal(4, r.RangeInclusive(4, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => r.Next(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => r.Next(3, 2));

        // RangeInclusive reaches both ends (GD.RandRange(int, int) semantics), Next(min, max) never reaches max.
        var seen = new HashSet<int>();
        for (int i = 0; i < 1000; i++)
            seen.Add(r.RangeInclusive(1, 3));
        Assert.Equal(new HashSet<int> { 1, 2, 3 }, seen);

        var bytes = new byte[13];
        r.NextBytes(bytes);
        Assert.Contains(bytes, b => b != 0);
    }

    [Fact]
    public void Draws_Are_Counted_From_The_Last_Reseed()
    {
        var set = new VisualRandomSet(1);
        set.Get(VisualStream.Beams).NextDouble();
        set.Get(VisualStream.Beams).Next(5);
        set.Get(VisualStream.Hud).NextSingle();
        Assert.Equal(3, set.TotalDraws);
        set.Reseed(2);
        Assert.Equal(0, set.TotalDraws);
        Assert.Equal(2, set.Reseeds);
    }

    [Fact]
    public void Particle_Adapter_Draws_From_The_Particle_Stream()
    {
        var a = new VisualRandomSet(3);
        var expected = Enumerable.Range(0, 8).Select(_ => a.Get(VisualStream.Particles).NextRaw31()).ToList();
        lock (VisualRandomStaticGate.Lock)
        {
            VisualRandomSet saved = VisualRandom.Current;
            try
            {
                VisualRandom.Current = new VisualRandomSet(3);
                var rng = new VisualParticleRng();
                Assert.Equal(expected, Enumerable.Range(0, 8).Select(_ => rng.NextRaw()).ToList());
            }
            finally
            {
                VisualRandom.Current = saved;
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    //  Seeds
    // ---------------------------------------------------------------------------------------------

    private static DemoHeaderInfo Header(string map = "catharsis", long start = 1_700_000_000_000)
    {
        var h = new DemoHeaderInfo { MapName = map, Gametype = "dm", StartWallclockUnixMs = start, DurationSeconds = 600f, FrameCount = 43200 };
        h.Roster.Add(new DemoRosterEntry(1, "alice", 0, "erebus", 0));
        h.Roster.Add(new DemoRosterEntry(2, "bob", 0, "erebus", 0));
        return h;
    }

    private static CaptureRenderJob Job(double start = 10, double end = 20, int warmup = 90, string result = "/tmp/a.json")
        => new() { Demo = "/d/m.xgd", Start = start, End = end, Fps = 60, WarmupFrames = warmup, ResultPath = result };

    [Fact]
    public void Demo_Seed_Depends_On_The_Recording_Only()
    {
        Assert.Equal(VisualSeed.ForDemo(Header()), VisualSeed.ForDemo(Header()));
        Assert.NotEqual(VisualSeed.ForDemo(Header()), VisualSeed.ForDemo(Header(map: "dance")));
        Assert.NotEqual(VisualSeed.ForDemo(Header()), VisualSeed.ForDemo(Header(start: 1_700_000_000_001)));
        DemoHeaderInfo renamed = Header();
        renamed.Roster[1] = new DemoRosterEntry(2, "carol", 0, "erebus", 0);
        Assert.NotEqual(VisualSeed.ForDemo(Header()), VisualSeed.ForDemo(renamed));
    }

    [Fact]
    public void Capture_Seed_Ignores_Warmup_And_Paths_But_Not_The_Clip()
    {
        ulong demo = VisualSeed.ForDemo(Header());
        ulong a = VisualSeed.ForCapture(demo, Job());
        Assert.Equal(a, VisualSeed.ForCapture(demo, Job(warmup: 7, result: "/elsewhere/b.json")));
        Assert.NotEqual(a, VisualSeed.ForCapture(demo, Job(start: 11)));
        Assert.NotEqual(a, VisualSeed.ForCapture(demo, Job() with { Fps = 30 }));
        Assert.NotEqual(a, VisualSeed.ForCapture(demo, Job() with { View = new CaptureView(CaptureViewKind.Follow, "2") }));
        Assert.NotEqual(a, VisualSeed.ForCapture(demo + 1, Job()));
    }

    [Fact]
    public void Discontinuity_Seed_Is_The_Instant_Not_The_History()
    {
        Assert.Equal(VisualSeed.ForDiscontinuity(5, 12.5), VisualSeed.ForDiscontinuity(5, 12.5));
        Assert.NotEqual(VisualSeed.ForDiscontinuity(5, 12.5), VisualSeed.ForDiscontinuity(5, 12.500001));
        Assert.NotEqual(VisualSeed.ForDiscontinuity(5, 12.5), VisualSeed.ForDiscontinuity(6, 12.5));
    }

    [Fact]
    public void Replay_Seeding_Policy()
    {
        var set = new VisualRandomSet();
        var seeding = new ReplayVisualSeeding(set);
        Assert.Throws<InvalidOperationException>(() => seeding.BeginCapture(Job()));

        // Opening a replay seeds; two seeks to the same instant (from anywhere) seed alike.
        seeding.BeginReplay(Header());
        ulong demo = seeding.DemoSeed!.Value;
        Assert.Equal(VisualSeed.ForDiscontinuity(demo, 0.0), set.Seed);
        seeding.Discontinuity(new ReplayDiscontinuity(ReplayDiscontinuityKind.Seek, 1, 50, 30));
        ulong first = set.Seed!.Value;
        var drawsA = Take(set.Get(VisualStream.Gibs), 4);
        seeding.Discontinuity(new ReplayDiscontinuity(ReplayDiscontinuityKind.Step, 7, 90, 30));
        Assert.Equal(first, set.Seed);
        Assert.Equal(drawsA, Take(set.Get(VisualStream.Gibs), 4));

        // demo_visual_seed 0: an ordinary replay leaves the streams alone.
        seeding.Enabled = false;
        seeding.Discontinuity(new ReplayDiscontinuity(ReplayDiscontinuityKind.Seek, 8, 30, 45));
        Assert.Equal(first, set.Seed);

        // A capture seeds from the job at its seek and from the capture seed at its discontinuities, cvar or not.
        seeding.BeginCapture(Job());
        ulong capture = seeding.CaptureSeed!.Value;
        Assert.Equal(VisualSeed.ForCapture(demo, Job()), capture);
        seeding.CaptureSeeked();
        Assert.Equal(capture, set.Seed);
        seeding.Discontinuity(new ReplayDiscontinuity(ReplayDiscontinuityKind.Seek, 9, 0, 9.5));
        Assert.Equal(VisualSeed.ForDiscontinuity(capture, 9.5), set.Seed);

        // Leaving goes back to entropy.
        seeding.EndReplay();
        Assert.Null(set.Seed);
        Assert.Null(seeding.DemoSeed);
        Assert.Null(seeding.CaptureSeed);
    }

    [Fact]
    public void Presentation_Clock_Passes_Wall_Time_Through_Unless_Capturing()
    {
        lock (VisualRandomStaticGate.Lock)
        {
            try
            {
                PresentationDeterminism.Disable();
                Assert.False(PresentationDeterminism.Active);
                Assert.Equal(123.25, PresentationDeterminism.Seconds(123.25));
                Assert.Equal(4567UL, PresentationDeterminism.Msec(4567));

                double clock = 10_000.5;
                PresentationDeterminism.Enable(() => clock);
                Assert.True(PresentationDeterminism.Active);
                Assert.Equal(10_000.5, PresentationDeterminism.Seconds(123.25));
                Assert.Equal(10_000_500UL, PresentationDeterminism.Msec(4567));
                clock = -1;
                Assert.Equal(0UL, PresentationDeterminism.Msec(4567));
            }
            finally
            {
                PresentationDeterminism.Disable();
            }
        }
    }
}

/// <summary>Serializes the few tests that swap the process-wide visual state (<see cref="VisualRandom.Current"/>,
/// <see cref="PresentationDeterminism"/>). Every other test builds its own <see cref="VisualRandomSet"/>.</summary>
internal static class VisualRandomStaticGate
{
    public static readonly object Lock = new();
}
