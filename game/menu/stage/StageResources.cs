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
/// A scene is 450-560 MB. It is kept for the session, unless the player wants the memory back in matches
/// (<c>menu_stage_keep_warm 0</c>): then a new one is built on every return to the menu. Its textures hang off materials that hang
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

    private Task<Prepared>? StartPrepare(long buildEpoch) => _work = Track(ct => Prepare(buildEpoch, ct), cts => _prepareCts = cts);

    /// <summary>Run something on another thread that has to be over before the game quits. Null when it already does.</summary>
    private Task<T>? Track<T>(Func<CancellationToken, T> run, Action<CancellationTokenSource>? started = null) =>
        _released ? null : TrackWork(run, started);

    /// <summary>The same for work that belongs to no scene.</summary>
    internal static Task<T>? TrackWork<T>(Func<CancellationToken, T> run, Action<CancellationTokenSource>? started = null)
    {
        CancellationTokenSource cts;
        Task<T> work;
        lock (s_prepareGate)
        {
            if (s_shuttingDown)
                return null;
            cts = new CancellationTokenSource();
            started?.Invoke(cts);
            CancellationToken ct = cts.Token;
            work = Task.Run(() =>
            {
                try { return run(ct); }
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
            s_activePrepares.Add((work, cts));
        }
        return work;
    }

    /// <summary>Wait for another thread's work on the main thread, keeping the renderer's queue moving: with
    /// <c>--render-thread safe</c> the other thread waits for it.</summary>
    private static void Join(Task work)
    {
        try
        {
            while (!work.Wait(1)) RenderingServer.ForceSync();
        }
        catch (AggregateException) { }              // whoever reads the result finds out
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
            Join(work);
            joined++;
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
    private void FreeResources(bool now)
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
        List<AssetLoader> loaders = ReleaseHeroes(all);
        loaders.Add(_assets);
        if (now)
        {
            if (_work is not null) Join(_work);
            if (_heroWork is not null) Join(_heroWork);
            CollectLoaded(all, _work, _heroWork, loaders);
            // The nodes hold on to what they use until they go, in a moment.
            foreach (Resource r in all)
                if (IsInstanceValid(r)) r.Dispose();
            GD.Print($"[MenuStage] released {all.Count} resources at shutdown");
        }
        else
            FreeLater(GetTree(), all, _work, _heroWork, loaders);
        (_work, _heroWork) = (null, null);
    }

    /// <summary>The scene stands. Let go of the files and the geometry it was made from, and remember only the resources.</summary>
    private void KeepForRelease(Prepared set)
    {
        var all = new HashSet<Resource>();
        CollectPrepared(set, all);
        _owned.AddRange(all);
        _work = null;
        ClearCachedStageWorld();
        // Evict standalone world textures already packed into WorldMegaBatch Texture2DArrays that have no
        // remaining fallback/prop material references (cuts MenuStage VRAM while menu_stage_keep_warm=1).
        if (_assets is not null && set.StageWorld?.MegaPlan is { AbsorbedTextureIds.Count: > 0 } plan)
        {
            (int count, long bytes) = _assets.Assets.ForgetUnreferencedAbsorbedTextures(plan.AbsorbedTextureIds);
            if (count > 0)
                GD.Print($"[MenuStage] evicted {count} megabatch-absorbed standalone textures (~{bytes / 1048576.0:0.0} MB VRAM)");
        }
    }

    private static void CollectPrepared(Prepared set, HashSet<Resource> all)
    {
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

    private static void CollectLoaded(HashSet<Resource> all, Task<Prepared>? work, Task<HeroLoad>? hero, List<AssetLoader> loaders)
    {
        if (work is { IsCompletedSuccessfully: true }) CollectPrepared(work.Result, all);
        if (hero is { IsCompletedSuccessfully: true }) loaders.Add(hero.Result.Loader);
        foreach (AssetLoader loader in loaders) loader.ReleaseResources(all);
    }

    internal static void AddMesh(HashSet<Resource> all, Mesh? mesh)
    {
        if (mesh is null || PlayerModel.IsPlaceholder(mesh) || WearCache.Owns(mesh) || !all.Add(mesh)) return;
        for (int s = 0; s < mesh.GetSurfaceCount(); s++) Add(all, mesh.SurfaceGetMaterial(s));
    }

    private static void Add(HashSet<Resource> all, Resource? r)
    {
        if (r is not null && !PlayerModel.IsPlaceholder(r) && !WearCache.Owns(r)) all.Add(r);
    }

    private static async void FreeLater(SceneTree tree, HashSet<Resource> all, Task<Prepared>? work, Task<HeroLoad>? hero, List<AssetLoader> loaders)
    {
        // The nodes go at the end of this frame. The other thread may still be filling the loaders' caches.
        for (int i = 0; i < 2 || work is { IsCompleted: false } || hero is { IsCompleted: false }; i++)
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        CollectLoaded(all, work, hero, loaders);
        int count = await DisposeAll(tree, all);
        GD.Print($"[MenuStage] released {count} resources; {RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.VideoMemUsed) / 1048576} MB of video memory in use");
    }

    /// <summary>Free resources a few at a time, so that no frame is late for it.</summary>
    internal static async Task<int> DisposeAll(SceneTree tree, HashSet<Resource> all)
    {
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
        return count;
    }
}
