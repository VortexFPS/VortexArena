using Godot;
using VortexArena.Common.Presentation;

namespace VortexArena.Game.Client;

/// <summary>
/// [T65] GPU (and CPU) particle systems under a video capture (planning/specs/video-capture.md §11.7). A particle
/// node draws its per-particle randomness from a seed Godot picks itself, a new one at every (re)start, so two renders
/// of one clip would scatter the same burst differently. While <see cref="PresentationDeterminism.Active"/>:
/// <list type="bullet">
///   <item>every emitter gets <c>use_fixed_seed</c> and a seed from the <see cref="VisualStream.GpuParticleSeeds"/>
///   stream (reseeded at the capture's seek), so the same burst at the same frame gets the same seed in every render.
///   The systems this game creates call <see cref="Apply(GpuParticles3D)"/> themselves, right before they start
///   emitting; anything else that enters the tree (a scene's own particles, engine-made ones) is caught by
///   <see cref="Install"/>'s node-added hook;</item>
///   <item>the simulation step is pinned. Under Movie Maker every frame has the same delta, so a node's
///   <c>fixed_fps</c> steps, its interpolation fraction and its <c>preprocess</c> steps (run at 1/<c>fixed_fps</c>)
///   repeat in every render. A node with <c>fixed_fps</c> 0 would step by the frame delta and run its preprocess at
///   an engine default; it is given the capture's frame rate and no interpolation, so it steps exactly once per
///   captured frame and its preprocess runs at that same fixed step.</item>
/// </list>
/// Outside a capture nothing changes.
///
/// <para>What this cannot promise: the simulation runs in the particle shader on the GPU. On one machine with one
/// driver and one Godot build the GPU computes the same floats from the same inputs; a different GPU, driver or
/// Godot version may round differently, and a long <c>preprocess</c> or a <c>sub_emitter</c> chain multiplies any
/// difference. A node caught by the hook rather than by an explicit call gets its seed when it enters the tree,
/// which is before its first emission, but a scene that restarts its own particles later keeps that one seed.
/// Bit-identical frames are a same-machine, same-build promise.</para>
/// </summary>
public static class DeterministicParticles
{
    /// <summary>Pin <paramref name="particles"/>' seed and step when capturing. Call before it (re)starts emitting:
    /// after construction, or just before <c>Restart()</c> on a pooled node.</summary>
    public static void Apply(GpuParticles3D particles)
    {
        if (!PresentationDeterminism.Active)
            return;
        particles.UseFixedSeed = true;
        particles.Seed = VisualRandom.NextGpuParticleSeed();
        if (particles.FixedFps <= 0 && CaptureFps is int fps)
        {
            particles.FixedFps = fps;
            particles.Interpolate = false;
        }
    }

    /// <summary>The CPU particle node's twin of <see cref="Apply(GpuParticles3D)"/> (same seed stream).</summary>
    public static void Apply(CpuParticles3D particles)
    {
        if (!PresentationDeterminism.Active)
            return;
        particles.UseFixedSeed = true;
        particles.Seed = VisualRandom.NextGpuParticleSeed();
        if (particles.FixedFps <= 0 && CaptureFps is int fps)
            particles.FixedFps = fps;
    }

    /// <summary>
    /// In a render child, seed every particle node that enters <paramref name="tree"/> without a fixed seed (the ones
    /// this game does not create through <see cref="Apply(GpuParticles3D)"/>). Called once, by VideoCaptureHook.
    /// </summary>
    public static void Install(SceneTree tree)
    {
        if (!PresentationDeterminism.Active)
            return;
        tree.NodeAdded += OnNodeAdded;
    }

    private static void OnNodeAdded(Node node)
    {
        switch (node)
        {
            case GpuParticles3D gpu when !gpu.UseFixedSeed:
                Apply(gpu);
                break;
            case CpuParticles3D cpu when !cpu.UseFixedSeed:
                Apply(cpu);
                break;
        }
    }

    private static int? CaptureFps => VideoCaptureHook.Job?.Fps;
}
