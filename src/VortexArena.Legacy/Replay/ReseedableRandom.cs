// [T81] Legacy .dem timeline: the client program's random numbers, reseeded in place.
//
// Design note: a seeded playback reseeds the program's random() before every recorded message and every drawn
// frame (LegacyClientSession.DemoSeed), so a seek through a long recording reseeds tens of thousands of times.
// System.Random cannot be reseeded - each seed was a new object with a 56-int state - so this keeps one generator
// per program and only rewrites its 64-bit state.
namespace VortexArena.Legacy.Replay;

/// <summary>
/// [T81] A <see cref="Random"/> whose seed can be replaced without allocating (<see cref="Reseed"/>): splitmix64,
/// whose output for one seed is fixed forever (no runtime version changes it, unlike <see cref="Random"/>'s
/// unseeded algorithm), which is what a deterministic replay needs. Every public draw goes through
/// <see cref="NextUInt64"/>, so the base class's own state is never used.
/// </summary>
public sealed class ReseedableRandom : Random
{
    private ulong _state;

    public ReseedableRandom(int seed) => Reseed(seed);

    /// <summary>Start the sequence of <paramref name="seed"/> again, in place.</summary>
    public void Reseed(int seed) => _state = unchecked((ulong)(uint)seed * 0x9E3779B97F4A7C15UL + 0x632BE59BD9B4E019UL);

    /// <summary>splitmix64: the next 64 bits.</summary>
    public ulong NextUInt64()
    {
        ulong z = unchecked(_state += 0x9E3779B97F4A7C15UL);
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        return z ^ (z >> 31);
    }

    /// <summary>[0, int.MaxValue), as <see cref="Random.Next()"/>.</summary>
    public override int Next()
    {
        int value;
        do value = (int)(NextUInt64() >> 33);
        while (value == int.MaxValue);
        return value;
    }

    public override int Next(int maxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxValue);
        return (int)(NextDouble() * maxValue);
    }

    public override int Next(int minValue, int maxValue)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minValue, maxValue);
        return (int)(minValue + (long)(NextDouble() * ((long)maxValue - minValue)));
    }

    public override long NextInt64()
    {
        long value;
        do value = (long)(NextUInt64() >> 1);
        while (value == long.MaxValue);
        return value;
    }

    public override double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

    public override float NextSingle() => (NextUInt64() >> 40) * (1f / (1U << 24));

    public override void NextBytes(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        NextBytes(buffer.AsSpan());
    }

    public override void NextBytes(Span<byte> buffer)
    {
        for (int i = 0; i < buffer.Length; i++) buffer[i] = (byte)NextUInt64();
    }

    protected override double Sample() => NextDouble();
}
