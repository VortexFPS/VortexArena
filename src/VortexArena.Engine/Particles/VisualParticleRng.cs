using VortexArena.Common.Presentation;

namespace VortexArena.Engine.Particles;

/// <summary>
/// [T65] A particle RNG the owner can re-align with a shared source at a moment it chooses. The particle runner
/// (<see cref="ParticleSimRunner"/>) calls <see cref="Sync"/> only on its owner's thread and only while no worker run is
/// in flight, so whatever the source did meanwhile reaches the simulation at a point fixed by the call order,
/// never by thread timing.
/// </summary>
public interface ISyncedParticleRng : IParticleRng
{
    /// <summary>Adopt the source's state if it changed since the last sync. Owner thread, no run in flight.</summary>
    void Sync();
}

/// <summary>
/// [T65] The faithful particle simulation's raw draws (<see cref="IParticleRng"/>), seeded from the
/// <see cref="VisualStream.Particles"/> visual stream so a replay seek or the video capture's seek reaches the
/// particles too.
///
/// <para>The simulation runs on a worker (<see cref="ParticleSimRunner"/>), and the shared stream is reseeded on the
/// main thread (ReplayVisualSeeding, at any discontinuity and at replay teardown). Drawing from the shared stream
/// itself would let a reseed land in the middle of a worker run: how many particle draws came before and after it
/// would then depend on thread timing (a data race on the stream's state, and particles that differ between two
/// renders). So the simulation draws from a PRIVATE generator, and <see cref="Sync"/> (main thread, no run in
/// flight) copies the shared stream's seed into it when the stream was reseeded since the last sync. A reseed is then
/// seen at the next sync point, which the call order fixes: the runner's next <c>Begin</c>, <c>Flush</c> or
/// in-place spawn.</para>
/// </summary>
public sealed class VisualParticleRng : ISyncedParticleRng
{
    private readonly VisualStream _stream;
    private readonly VisualRandomSet? _set;
    private readonly VisualRng _own = new(0);
    private VisualRng? _source;
    private int _generation = -1;

    /// <summary>Follows the process-wide streams (<see cref="VisualRandom.Current"/>, looked up at each sync so a
    /// swapped set is seen).</summary>
    public VisualParticleRng(VisualStream stream = VisualStream.Particles)
    {
        _stream = stream;
        Sync();
    }

    /// <summary>Follows <paramref name="set"/> (tests and the determinism harness).</summary>
    public VisualParticleRng(VisualRandomSet set, VisualStream stream = VisualStream.Particles)
    {
        _set = set ?? throw new ArgumentNullException(nameof(set));
        _stream = stream;
        Sync();
    }

    /// <summary>Draws since the private generator last adopted a seed.</summary>
    public long Draws => _own.Draws;

    /// <summary>The seed last adopted.</summary>
    public ulong Seed => _own.Seed;

    public int NextRaw() => _own.NextRaw31();

    public void Sync()
    {
        VisualRng source = (_set ?? VisualRandom.Current).Get(_stream);
        if (ReferenceEquals(source, _source) && source.Generation == _generation)
            return;
        _source = source;
        _generation = source.Generation;
        _own.Reseed(source.Seed);
    }
}
