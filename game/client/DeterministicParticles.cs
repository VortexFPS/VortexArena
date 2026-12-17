using System.Collections.Generic;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Presentation;

namespace VortexArena.Game.Client;

/// <summary>
/// [T65] GPU (and CPU) particle systems under a video capture (planning/specs/video-capture.md §11.7). A particle
/// node draws its per-particle randomness from a seed Godot picks itself, a new one at every (re)start, so two renders
/// of one clip would scatter the same burst differently. While <see cref="PresentationDeterminism.Active"/>:
/// <list type="bullet">
///   <item>every emitter gets <c>use_fixed_seed</c> and a seed from the <see cref="VisualStream.GpuParticleSeeds"/>
///   stream (reseeded at the capture's seek), so the same burst at the same frame gets the same seed in every render.
///   Every random draw the particle shader makes (emission-time <c>randomness</c>, the explosiveness spread,
///   <c>lifetime_randomness</c>, every process-material range) derives from that seed. The systems this game creates
///   call <see cref="Apply(GpuParticles3D)"/> themselves, right before they start emitting; anything else that enters
///   the tree (a scene's own particles, engine-made ones) is caught by <see cref="Install"/>'s node-added hook;</item>
///   <item>the simulation step and the preprocess are pinned (<see cref="ParticleCapturePolicy.Pin"/>): one step per
///   captured frame for a node whose <c>fixed_fps</c> is 0 or does not divide the capture rate (a rate that divides
///   it, 30 in a 60 fps capture, is kept and steps on a fixed frame pattern), and a
///   <c>preprocess</c> that runs a whole, rounding-proof number of steps;</item>
///   <item>[T65 hardening] the nodes the hook caught are watched (<see cref="ParticleRestartWatch"/>): when a scene
///   restarts one (its <c>emitting</c> rises again) it is reseeded before that frame is drawn, and at every replay
///   discontinuity (the capture's seek among them, <see cref="ResetAtDiscontinuity"/>) the looping ones restart with a
///   fresh seed, so their emission phase at a clip frame counts from the seek rather than from a load-time-dependent
///   number of frames before it. Seeds are drawn in node-path order, not in the order nodes entered the tree (which
///   asynchronous loads can change), and a watched node that is reparented is watched again when it re-enters.</item>
/// </list>
/// Outside a capture nothing changes.
///
/// <para>What this cannot promise: the simulation runs in the particle shader on the GPU. On one machine with one
/// driver and one Godot build the GPU computes the same floats from the same inputs; a different GPU, driver or
/// Godot version may round differently, and a long <c>preprocess</c> or a <c>sub_emitter</c> chain multiplies any
/// difference. A <c>Restart()</c> call on a node that is already emitting raises no edge and keeps its seed (still the
/// same seed in every render, so still repeatable). Bit-identical frames are a same-machine, same-build promise.</para>
/// </summary>
public static class DeterministicParticles
{
    /// <summary>Profiler scope of the per-frame restart watch (registered in FrameProfiler.TopLevelNodeScopes; it runs
    /// from <c>RenderingServer.frame_pre_draw</c>, outside any node's _Process).</summary>
    public const string ProfScope = "capture.particles";

    private static readonly ParticleRestartWatch s_watch = new();
    private static readonly List<ulong> s_restarted = new();
    private static readonly List<ulong> s_reseed = new();
    private static Callable s_preDraw;
    private static bool s_installed;

    /// <summary>Pin <paramref name="particles"/>' seed and step when capturing. Call before it (re)starts emitting:
    /// after construction, or just before <c>Restart()</c> on a pooled node.</summary>
    public static void Apply(GpuParticles3D particles)
    {
        if (!PresentationDeterminism.Active)
            return;
        particles.UseFixedSeed = true;
        particles.Seed = VisualRandom.NextGpuParticleSeed();
        if (CaptureFps is int fps)
        {
            ParticleStep pinned = ParticleCapturePolicy.Pin(
                new ParticleStep(particles.FixedFps, particles.Interpolate, particles.Preprocess), fps);
            particles.FixedFps = pinned.FixedFps;
            particles.Interpolate = pinned.Interpolate;
            particles.Preprocess = pinned.Preprocess;
        }
    }

    /// <summary>The CPU particle node's twin of <see cref="Apply(GpuParticles3D)"/> (same seed stream).</summary>
    public static void Apply(CpuParticles3D particles)
    {
        if (!PresentationDeterminism.Active)
            return;
        particles.UseFixedSeed = true;
        particles.Seed = VisualRandom.NextGpuParticleSeed();
        if (CaptureFps is int fps)
        {
            ParticleStep pinned = ParticleCapturePolicy.Pin(new ParticleStep(particles.FixedFps, false, particles.Preprocess), fps);
            particles.FixedFps = pinned.FixedFps;
            particles.Preprocess = pinned.Preprocess;
        }
    }

    /// <summary>
    /// In a render child, seed every particle node that enters <paramref name="tree"/> without a fixed seed (the ones
    /// this game does not create through <see cref="Apply(GpuParticles3D)"/>) and watch it for restarts. Called once,
    /// by VideoCaptureHook.
    /// </summary>
    public static void Install(SceneTree tree)
    {
        if (!PresentationDeterminism.Active || s_installed)
            return;
        s_installed = true;
        tree.NodeAdded += OnNodeAdded;
        tree.NodeRemoved += OnNodeRemoved;
        // After every node's _Process and before the frame is drawn: a restart a scene script made this frame is
        // reseeded before the GPU simulates it.
        s_preDraw = Callable.From(OnFramePreDraw);
        RenderingServer.Singleton.Connect(RenderingServer.SignalName.FramePreDraw, s_preDraw);
    }

    private static void OnNodeAdded(Node node)
    {
        switch (node)
        {
            case GpuParticles3D gpu:
                if (!gpu.UseFixedSeed)
                    Apply(gpu);
                else if (!s_watch.WasTracked(gpu.GetInstanceId()))
                    break; // the game seeded it itself (Apply), or the scene fixed its seed: not ours to watch
                // [T65 hardening] A node the hook seeded that comes back after a reparent keeps its seed and is
                // watched again (it left the watch when it left the tree).
                s_watch.Track(gpu.GetInstanceId(), gpu.Emitting, gpu.OneShot);
                break;
            case CpuParticles3D cpu:
                if (!cpu.UseFixedSeed)
                    Apply(cpu);
                else if (!s_watch.WasTracked(cpu.GetInstanceId()))
                    break;
                s_watch.Track(cpu.GetInstanceId(), cpu.Emitting, cpu.OneShot);
                break;
        }
    }

    private static void OnNodeRemoved(Node node)
    {
        if (node is GpuParticles3D or CpuParticles3D)
            s_watch.Forget(node.GetInstanceId());
    }

    private static void OnFramePreDraw()
    {
        if (s_watch.Count == 0)
            return;
        using var _ = Prof.Sample(ProfScope);
        s_restarted.Clear();
        s_watch.Poll(ReadEmitting, s_restarted);
        ParticleRestartWatch.OrderStable(s_restarted, PathKey);
        foreach (ulong id in s_restarted)
            Reseed(id);
    }

    /// <summary>
    /// [T65 hardening] A replay discontinuity reached the viewer (after its transient clear and the visual streams'
    /// reseed): restart the looping particle nodes the hook watches with a fresh seed and reseed the rest
    /// (<see cref="ParticleRestartWatch.AtDiscontinuity"/>). No-op outside a capture. NetGame calls it from
    /// <c>OnReplayDiscontinuity</c>.
    /// </summary>
    public static void ResetAtDiscontinuity()
    {
        if (!PresentationDeterminism.Active || s_watch.Count == 0)
            return;
        s_restarted.Clear();
        s_reseed.Clear();
        s_watch.AtDiscontinuity(s_restarted, s_reseed);
        // [T65 hardening] Seeds come off one stream, so the order they are drawn in decides which node gets which.
        // Tracking order is the order nodes entered the tree, which content that loads asynchronously can change
        // between renders; the node path does not.
        ParticleRestartWatch.OrderStable(s_restarted, PathKey);
        ParticleRestartWatch.OrderStable(s_reseed, PathKey);
        s_watch.PruneFreed(static id => GodotObject.InstanceFromId(id) is { } o && GodotObject.IsInstanceValid(o));
        foreach (ulong id in s_restarted)
        {
            switch (GodotObject.InstanceFromId(id))
            {
                case GpuParticles3D gpu:
                    Apply(gpu);
                    gpu.Restart();
                    break;
                case CpuParticles3D cpu:
                    Apply(cpu);
                    cpu.Restart();
                    break;
            }
        }
        foreach (ulong id in s_reseed)
            Reseed(id);
    }

    private static void Reseed(ulong id)
    {
        switch (GodotObject.InstanceFromId(id))
        {
            case GpuParticles3D gpu:
                Apply(gpu);
                break;
            case CpuParticles3D cpu:
                Apply(cpu);
                break;
        }
    }

    // The render-independent order key: the node's path in the tree (empty for a node that is gone or not in it,
    // which then keeps its tracking order among the other empties).
    private static string PathKey(ulong id)
        => GodotObject.InstanceFromId(id) is Node node && GodotObject.IsInstanceValid(node) && node.IsInsideTree()
            ? node.GetPath().ToString()
            : "";

    private static bool? ReadEmitting(ulong id) => GodotObject.InstanceFromId(id) switch
    {
        GpuParticles3D gpu when GodotObject.IsInstanceValid(gpu) => gpu.Emitting,
        CpuParticles3D cpu when GodotObject.IsInstanceValid(cpu) => cpu.Emitting,
        _ => null,
    };

    private static int? CaptureFps => VideoCaptureHook.Job?.Fps;
}
