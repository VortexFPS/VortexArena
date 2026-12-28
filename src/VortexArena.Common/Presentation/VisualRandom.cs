using System;
using System.Threading;

namespace VortexArena.Common.Presentation;

// =====================================================================================================
//  [T65] Seeded randomness for client VISUAL code (planning/specs/video-capture.md §11.7).
//
//  Gibs, casings, decals, particle bursts, punch angles, beam jitter and sound variants all draw random
//  numbers. Drawn from Random.Shared or Godot's global generator they differ in every run, so two captures of
//  the same clip could never be bit-identical, and a seek in a replay could never show the same gibs twice.
//
//  Every visual system draws from its OWN stream (VisualStream) instead of one shared generator: a change in
//  how many numbers one system draws (a new casing variant, a decal cvar) then shifts nothing in the others.
//  A process starts unseeded (each stream seeded from entropy: live play looks as random as before); a replay
//  reseeds every stream at each timeline discontinuity and a video capture reseeds at its seek
//  (VortexArena.Net.Capture.VisualSeed), which makes everything drawn after that point a function of the demo
//  and the instant alone.
//
//  Main thread only, like the visual code that draws from it (no locks on the hot path). Every draw site is on the
//  main thread, the sound system's included (DpSoundSystem.StartSound is only called from main-thread code; the
//  mixer thread mixes, it never starts a sound). The one system that draws off the main thread, the faithful
//  particle simulation on its worker, does NOT draw from the shared Particles stream: it owns a private copy
//  (VortexArena.Engine.Particles.VisualParticleRng) that adopts the shared stream's seed only at a main-thread
//  sync point where no worker run is in flight, so a reseed can never land in the middle of a worker run.
// =====================================================================================================

/// <summary>
/// [T65] The independent visual random streams. The numbers are part of the seed derivation, so never renumber
/// one: add new streams at the end.
/// </summary>
public enum VisualStream : byte
{
    /// <summary>The faithful CPU particle simulation (effectinfo blocks, trails): its lhrandom draws. The simulation
    /// draws from a private copy seeded from this stream (it runs on a worker), see <c>VisualParticleRng</c>.</summary>
    Particles = 0,
    /// <summary>Effect bursts outside the particle sim (blood shower vectors, stain textures, impact jitter).</summary>
    Effects = 1,
    /// <summary>The seed each GPU particle system gets when determinism is on (one draw per emitter start).</summary>
    GpuParticleSeeds = 2,
    /// <summary>Model gibs: which pieces, toss velocities, spin, lifetime jitter.</summary>
    Gibs = 3,
    /// <summary>Ejected shell casings.</summary>
    Casings = 4,
    /// <summary>Decal orientation and variant choice (impact marks, blood splats).</summary>
    Decals = 5,
    /// <summary>Per-entity presentation: control-point icon punch and lift, cosmetic frame choices.</summary>
    EntityView = 6,
    /// <summary>Beam jitter and flicker.</summary>
    Beams = 7,
    /// <summary>First-person muzzle flash roll.</summary>
    Muzzle = 8,
    /// <summary>Sound choices: player sound variants, the identical-sound start offset.</summary>
    Sounds = 9,
    /// <summary>Map particle emitters (func_pointparticles and friends).</summary>
    MapEmitters = 10,
    /// <summary>Everything else in the world: vehicle debris, generator debris, nade orbs, particle fonts.</summary>
    World = 11,
    /// <summary>HUD effects (crosshair jitter).</summary>
    Hud = 12,
    /// <summary>Music choice (intermission tracks).</summary>
    Music = 13,
}

/// <summary>
/// [T65] One visual random stream: SplitMix64, small and fast, reseedable, and a drop-in <see cref="Random"/> so
/// code that takes a <c>System.Random</c> (<c>PointParticleEmitter</c>) can be handed a stream unchanged. Every
/// <see cref="Random"/> member is overridden, so nothing falls through to the base class's own generator.
/// </summary>
public sealed class VisualRng : Random
{
    private ulong _state;

    public VisualRng(ulong seed) => Reseed(seed);

    /// <summary>The seed this stream was last given.</summary>
    public ulong Seed { get; private set; }

    /// <summary>Raw 64-bit draws since the last reseed: a test and diagnostics view (two runs that drew a different
    /// number of values have diverged even if the pictures happen to match).</summary>
    public long Draws { get; private set; }

    /// <summary>[T65] Counts reseeds. A private copy of this stream (the particle worker's,
    /// <c>VisualParticleRng</c>) compares it at its sync points to notice that it must adopt <see cref="Seed"/>.</summary>
    public int Generation { get; private set; }

    public void Reseed(ulong seed)
    {
        Seed = seed;
        _state = seed;
        Draws = 0;
        Generation++;
    }

    /// <summary>The next raw 64 bits (SplitMix64, Steele/Lea/Flood 2014).</summary>
    public ulong NextULong()
    {
        Draws++;
        ulong z = _state += 0x9E37_79B9_7F4A_7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>The next 32 bits (Godot's <c>GD.Randi</c> range).</summary>
    public uint NextUInt() => (uint)(NextULong() >> 32);

    /// <summary>The next value in [0, 2^31 − 1] (libc <c>rand()</c>'s range, the particle sim's raw draw).</summary>
    public int NextRaw31() => (int)(NextULong() >> 33);

    /// <summary>[0, 1): 53 random bits.</summary>
    public override double NextDouble() => (NextULong() >> 11) * (1.0 / (1UL << 53));

    /// <summary>[0, 1): 24 random bits.</summary>
    public override float NextSingle() => (NextULong() >> 40) * (1f / (1 << 24));

    protected override double Sample() => NextDouble();

    /// <summary>[0, int.MaxValue), as <see cref="Random.Next()"/> promises.</summary>
    public override int Next()
    {
        int v;
        do v = NextRaw31();
        while (v == int.MaxValue);
        return v;
    }

    public override int Next(int maxValue)
    {
        if (maxValue < 0)
            throw new ArgumentOutOfRangeException(nameof(maxValue));
        return maxValue <= 1 ? 0 : (int)(NextBelow((ulong)maxValue));
    }

    public override int Next(int minValue, int maxValue)
    {
        if (minValue > maxValue)
            throw new ArgumentOutOfRangeException(nameof(minValue));
        ulong span = (ulong)((long)maxValue - minValue);
        return span <= 1 ? minValue : (int)(minValue + (long)NextBelow(span));
    }

    public override long NextInt64()
    {
        long v;
        do v = (long)(NextULong() >> 1);
        while (v == long.MaxValue);
        return v;
    }

    public override long NextInt64(long maxValue)
    {
        if (maxValue < 0)
            throw new ArgumentOutOfRangeException(nameof(maxValue));
        return maxValue <= 1 ? 0 : (long)NextBelow((ulong)maxValue);
    }

    public override long NextInt64(long minValue, long maxValue)
    {
        if (minValue > maxValue)
            throw new ArgumentOutOfRangeException(nameof(minValue));
        ulong span = (ulong)(maxValue - minValue);
        return span <= 1 ? minValue : minValue + (long)NextBelow(span);
    }

    public override void NextBytes(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        NextBytes(buffer.AsSpan());
    }

    public override void NextBytes(Span<byte> buffer)
    {
        for (int i = 0; i < buffer.Length; i += 8)
        {
            ulong v = NextULong();
            for (int b = 0; b < 8 && i + b < buffer.Length; b++)
                buffer[i + b] = (byte)(v >> (8 * b));
        }
    }

    /// <summary>Uniform in [<paramref name="min"/>, <paramref name="max"/>] like Godot's <c>GD.RandRange(double, double)</c>
    /// (the order of the bounds does not matter).</summary>
    public double Range(double min, double max) => min + (max - min) * NextDouble();

    /// <summary>Uniform in [<paramref name="min"/>, <paramref name="max"/>] (float).</summary>
    public float Range(float min, float max) => min + (max - min) * NextSingle();

    /// <summary>Uniform integer in [<paramref name="min"/>, <paramref name="max"/>] INCLUSIVE, like Godot's
    /// <c>GD.RandRange(int, int)</c> (unlike <see cref="Random.Next(int, int)"/>, whose upper bound is exclusive).</summary>
    public int RangeInclusive(int min, int max)
    {
        if (min > max)
            (min, max) = (max, min);
        return (int)(min + (long)NextBelow((ulong)((long)max - min + 1)));
    }

    /// <summary>Uniform in [−1, 1): QC <c>crandom()</c>.</summary>
    public float Signed() => NextSingle() * 2f - 1f;

    // Lemire's nearly-divisionless bounded draw would be faster; plain rejection keeps it obviously unbiased.
    private ulong NextBelow(ulong bound)
    {
        ulong limit = ulong.MaxValue - ulong.MaxValue % bound;
        ulong v;
        do v = NextULong();
        while (v >= limit);
        return v % bound;
    }
}

/// <summary>
/// [T65] The full set of visual streams. Instances are independent (tests and the determinism harness build their
/// own); the game uses the process-wide one, <see cref="VisualRandom.Current"/>.
/// </summary>
public sealed class VisualRandomSet
{
    /// <summary>One past the highest <see cref="VisualStream"/> value.</summary>
    public const int StreamCount = (int)VisualStream.Music + 1;

    private readonly VisualRng[] _streams = new VisualRng[StreamCount];

    /// <summary>Unseeded: every stream from fresh entropy (live play stays as random as it was).</summary>
    public VisualRandomSet()
    {
        for (int i = 0; i < StreamCount; i++)
            _streams[i] = new VisualRng(EntropySeed());
    }

    /// <summary>Seeded with <paramref name="seed"/> (see <see cref="Reseed"/>).</summary>
    public VisualRandomSet(ulong seed) : this() => Reseed(seed);

    /// <summary>The master seed of the last <see cref="Reseed"/>, or null while unseeded.</summary>
    public ulong? Seed { get; private set; }

    /// <summary>How many times this set was reseeded (diagnostics; the harness checks the capture reseeded).</summary>
    public int Reseeds { get; private set; }

    public VisualRng Get(VisualStream stream) => _streams[(int)stream];

    /// <summary>
    /// Reseed every stream from <paramref name="seed"/>: stream <c>i</c> gets <c>StreamSeed(seed, i)</c>, a mix of
    /// both, so the streams are uncorrelated with each other and stream <c>i</c>'s numbers depend only on the master
    /// seed and <c>i</c>, never on how much any other stream drew.
    /// </summary>
    public void Reseed(ulong seed)
    {
        Seed = seed;
        Reseeds++;
        for (int i = 0; i < StreamCount; i++)
            _streams[i].Reseed(StreamSeed(seed, i));
    }

    /// <summary>Back to entropy (a replay ended; live play must not repeat the last replay's numbers).</summary>
    public void Unseed()
    {
        Seed = null;
        for (int i = 0; i < StreamCount; i++)
            _streams[i].Reseed(EntropySeed());
    }

    /// <summary>The seed stream <paramref name="index"/> gets from master seed <paramref name="seed"/>.</summary>
    public static ulong StreamSeed(ulong seed, int index) => Mix64(seed ^ Mix64(0xA5A5_0000UL + (ulong)index));

    /// <summary>Total draws over all streams since their last reseed.</summary>
    public long TotalDraws
    {
        get
        {
            long n = 0;
            for (int i = 0; i < StreamCount; i++)
                n += _streams[i].Draws;
            return n;
        }
    }

    /// <summary>The SplitMix64 finalizer: a 64-bit bijection with full avalanche.</summary>
    public static ulong Mix64(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EBUL;
        return z ^ (z >> 31);
    }

    private static ulong EntropySeed() => (ulong)Random.Shared.NextInt64() ^ ((ulong)Random.Shared.NextInt64() << 1); // capture-audit: live play only: the entropy an unseeded stream starts from
}

/// <summary>
/// [T65] The process-wide visual random streams. Client visual code draws from these instead of
/// <c>Random.Shared</c>, <c>new Random()</c> or <c>GD.Randi/Randf/RandRange</c>; replay and capture reseed them
/// (<c>VortexArena.Net.Capture.VisualSeed</c>).
/// </summary>
public static class VisualRandom
{
    private static VisualRandomSet s_current = new();

    /// <summary>The live set. Replaceable for a test that must observe draws without racing other tests.</summary>
    public static VisualRandomSet Current
    {
        get => Volatile.Read(ref s_current);
        set => Volatile.Write(ref s_current, value ?? throw new ArgumentNullException(nameof(value)));
    }

    public static VisualRng Get(VisualStream stream) => Current.Get(stream);

    public static VisualRng Effects => Current.Get(VisualStream.Effects);
    public static VisualRng Gibs => Current.Get(VisualStream.Gibs);
    public static VisualRng Casings => Current.Get(VisualStream.Casings);
    public static VisualRng Decals => Current.Get(VisualStream.Decals);
    public static VisualRng EntityView => Current.Get(VisualStream.EntityView);
    public static VisualRng Beams => Current.Get(VisualStream.Beams);
    public static VisualRng Muzzle => Current.Get(VisualStream.Muzzle);
    public static VisualRng Sounds => Current.Get(VisualStream.Sounds);
    public static VisualRng MapEmitters => Current.Get(VisualStream.MapEmitters);
    public static VisualRng World => Current.Get(VisualStream.World);
    public static VisualRng Hud => Current.Get(VisualStream.Hud);
    public static VisualRng Music => Current.Get(VisualStream.Music);

    /// <summary>The seed for the next GPU particle system started while <see cref="PresentationDeterminism.Active"/>.</summary>
    public static uint NextGpuParticleSeed() => Current.Get(VisualStream.GpuParticleSeeds).NextUInt();
}
