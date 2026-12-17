using VortexArena.Common.Presentation;

namespace VortexArena.Engine.Particles;

/// <summary>
/// [T65] The faithful particle simulation's raw draws (<see cref="IParticleRng"/>) from a visual stream, so a
/// reseed reaches the particle sim too. Looked up per draw (not cached) so swapping <see cref="VisualRandom.Current"/>
/// is seen at once.
/// </summary>
public sealed class VisualParticleRng : IParticleRng
{
    private readonly VisualStream _stream;

    public VisualParticleRng(VisualStream stream = VisualStream.Particles) => _stream = stream;

    public int NextRaw() => VisualRandom.Get(_stream).NextRaw31();
}
