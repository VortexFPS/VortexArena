using Godot;
using VortexArena.Common.Presentation;

namespace VortexArena.Game.Client;

/// <summary>
/// [T65] GPU particle systems under a video capture (planning/specs/video-capture.md §11.7). A
/// <see cref="GpuParticles3D"/> draws its per-particle randomness on the GPU from a seed Godot picks itself, a new one
/// at every (re)start, so two renders of one clip scatter the same burst differently. While
/// <see cref="PresentationDeterminism.Active"/>, every emitter gets <c>use_fixed_seed</c> and a seed from the
/// <see cref="VisualStream.GpuParticleSeeds"/> stream (reseeded at the capture's seek), so the same burst at the same
/// frame gets the same seed in every render. Outside a capture nothing changes.
///
/// <para>What this cannot promise: the simulation then runs in the particle shader. Its steps follow the fixed frame
/// delta (Movie Maker) and the node's <c>fixed_fps</c>, both the same in every render, and on one machine with one
/// driver the GPU computes the same floats. A different GPU, driver or Godot version may round differently, and a
/// <c>preprocess</c> or <c>sub_emitter</c> chain multiplies any difference. Bit-identical frames are a same-machine,
/// same-build promise.</para>
/// </summary>
public static class DeterministicParticles
{
    /// <summary>Pin <paramref name="particles"/>' seed when capturing. Call before it (re)starts emitting: after
    /// construction, or just before <c>Restart()</c> on a pooled node.</summary>
    public static void Apply(GpuParticles3D particles)
    {
        if (!PresentationDeterminism.Active)
            return;
        particles.UseFixedSeed = true;
        particles.Seed = VisualRandom.NextGpuParticleSeed();
    }
}
