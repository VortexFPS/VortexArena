using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Game.Client;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Menu.Stage;

/// <summary>
/// Gives back the scene's video memory when it goes away, instead of leaving it to the garbage collector.
/// </summary>
/// <remarks>
/// A scene is 450-560 MB and a new one is built on every return to the menu. Its textures hang off materials that hang
/// off meshes, and C# only lets go of one link of such a chain per full collection, which the game does its best to
/// avoid. Measured before this: 1.2, 1.8, 2.0, 2.2 GB over three returns. The scene has a loader of its own, so
/// everything in that loader's caches is the scene's alone. What is shared stays: shaders, which are kept for the life
/// of the process, and the player model's placeholder.
/// </remarks>
public sealed partial class MenuStage
{
    private static readonly object s_prepareGate = new();
    private static readonly List<(Task Work, CancellationTokenSource Cts)> s_activePrepares = new();
    private static bool s_shuttingDown;

    /// <summary>Resources made here rather than by the loader.</summary>
    private readonly List<Resource> _owned = new();
    /// <summary>The preparation, which may still be running on another thread when the scene goes away.</summary>
    private Task<Prepared>? _work;
    private CancellationTokenSource? _prepareCts;

    private Task<Prepared>? StartPrepare(long buildEpoch)
    {
        CancellationTokenSource cts;
        Task<Prepared> work;
        lock (s_prepareGate)
        {
            if (s_shuttingDown || _released)
                return null;
            cts = new CancellationTokenSource();
            _prepareCts = cts;
            CancellationToken ct = cts.Token;
            work = Task.Run(() =>
            {
                try { return Prepare(buildEpoch, ct); }
                finally
                {
                    lock (s_prepareGate)
                    {
                        for (int i = s_activePrepares.Count - 1; i >= 0; i--)
                        {
                            if (ReferenceEquals(s_activePrepares[i].Cts, cts))
                                s_activePrepares.RemoveAt(i);
                        }
                    }
                }
            });
            _work = work;
            s_activePrepares.Add((work, cts));
        }
        return work;
    }

    /// <summary>
    /// Cancel and join every in-flight background <see cref="Prepare"/> task before Godot tears down
    /// <c>CSharpLanguage</c> and <c>ObjectDB</c> during process exit. Without this, an early exit (e.g.
    /// <c>--screenshot</c> or quitting while the menu scene is still warming textures) leaves a ThreadPool
    /// worker calling <c>Image.CreateFromData</c>/<c>ImageTexture.CreateFromImage</c> into torn-down native
    /// state, causing an access violation (<c>0xC0000005</c>).
    /// </summary>
    public static void BeginShutdown()
    {
        (Task Work, CancellationTokenSource Cts)[] active;
        lock (s_prepareGate)
        {
            s_shuttingDown = true;
            active = s_activePrepares.ToArray();
        }
        foreach ((_, CancellationTokenSource cts) in active)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        int joined = 0;
        foreach ((Task work, _) in active)
        {
            // Keep Godot's RenderingServer queue moving under thread_model=1 (--render-thread safe),
            // matching BackgroundAssetStreamer.BeginShutdown().
            try
            {
                while (!work.Wait(1))
                    RenderingServer.ForceSync();
                joined++;
            }
            catch (AggregateException) { joined++; }
        }
        if (joined > 0)
            GD.Print($"[MenuStage] joined {joined} background prepare task(s) at shutdown");
    }

    private T Own<T>(T resource) where T : Resource
    {
        _owned.Add(resource);
        return resource;
    }

    /// <summary>Collect what the scene uses while its nodes still exist, and free it once they are gone.</summary>
    private void FreeResources()
    {
        // Clear any cached PackedStageWorld before queuing its textures for disposal so no future MenuStage
        // can borrow a Texture2DArray or LightmapAtlas that FreeLater() is about to dispose.
        ClearCachedStageWorld();
        if (_prepareCts is { } cts)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (_assets is null) return;
        var all = new HashSet<Resource>(_owned);
        foreach (MeshInstance3D mi in Meshes(this))
        {
            AddMesh(all, mi.Mesh);
            Add(all, mi.MaterialOverride);
            for (int s = 0; s < mi.GetSurfaceOverrideMaterialCount(); s++) Add(all, mi.GetSurfaceOverrideMaterial(s));
        }
        _owned.Clear();
        FreeLater(GetTree(), all, _work, _assets);
    }

    private static void AddMesh(HashSet<Resource> all, Mesh? mesh)
    {
        if (mesh is null || PlayerModel.IsPlaceholder(mesh) || !all.Add(mesh)) return;
        for (int s = 0; s < mesh.GetSurfaceCount(); s++) Add(all, mesh.SurfaceGetMaterial(s));
    }

    private static void Add(HashSet<Resource> all, Resource? r)
    {
        if (r is not null && !PlayerModel.IsPlaceholder(r)) all.Add(r);
    }

    private static async void FreeLater(SceneTree tree, HashSet<Resource> all, Task<Prepared>? work, AssetLoader assets)
    {
        // The nodes go at the end of this frame. The other thread may still be filling the loader's caches.
        for (int i = 0; i < 2 || work is { IsCompleted: false }; i++)
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        if (work is { IsCompletedSuccessfully: true })
        {
            Prepared set = work.Result;
            MapLoader.CollectResources(set.Bsp, set.Light, set.World, all);
            if (set.StageWorld is { } sw)
            {
                Add(all, sw.LightmapAtlas);
                Add(all, sw.Atlas?.Lightmap);
                Add(all, sw.Atlas?.Deluxe);
                if (sw.MegaPlan is { } plan)
                {
                    foreach (WorldMegaBatch.StageBucket bk in plan.Buckets)
                    {
                        Add(all, bk.AlbedoArr);
                        Add(all, bk.NormalArr);
                        Add(all, bk.GlossArr);
                        Add(all, bk.GlowArr);
                    }
                }
            }
            if (set.Noise is not null)
                foreach (Image slice in set.Noise) all.Add(slice);
        }
        assets.ReleaseResources(all);

        // Dispose owners before the textures they reference (meshes/multimeshes -> materials/env -> textures/other)
        // so native RefCounted drops hit 0 deterministically without depending on HashSet iteration order.
        var ordered = new List<Resource>(all.Count);
        foreach (Resource r in all)
            if (r is Mesh or MultiMesh) ordered.Add(r);
        foreach (Resource r in all)
            if (r is Material or Godot.Environment or Sky) ordered.Add(r);
        foreach (Resource r in all)
            if (r is not (Mesh or MultiMesh or Material or Godot.Environment or Sky)) ordered.Add(r);

        int count = 0;
        ulong deadline = Time.GetTicksMsec() + 4;
        foreach (Resource r in ordered)
        {
            // PlayerModel frees some of its own on the way out.
            if (!IsInstanceValid(r)) continue;
            r.Dispose();
            count++;
            if (Time.GetTicksMsec() < deadline) continue;
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            deadline = Time.GetTicksMsec() + 4;
        }
        GD.Print($"[MenuStage] released {count} resources; {RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.VideoMemUsed) / 1048576} MB of video memory in use");
    }
}
