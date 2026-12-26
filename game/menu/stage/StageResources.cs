using System;
using System.Collections.Generic;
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
    /// <summary>Resources made here rather than by the loader.</summary>
    private readonly List<Resource> _owned = new();
    /// <summary>The preparation, which may still be running on another thread when the scene goes away.</summary>
    private Task<Prepared>? _work;

    private T Own<T>(T resource) where T : Resource
    {
        _owned.Add(resource);
        return resource;
    }

    /// <summary>Collect what the scene uses while its nodes still exist, and free it once they are gone.</summary>
    private void FreeResources()
    {
        if (_assets is null) return;
        var all = new HashSet<Resource>(_owned);
        foreach ((_, Mesh mesh) in _held) AddMesh(all, mesh);
        foreach (MeshInstance3D mi in Meshes(this))
        {
            AddMesh(all, mi.Mesh);
            Add(all, mi.MaterialOverride);
            for (int s = 0; s < mi.GetSurfaceOverrideMaterialCount(); s++) Add(all, mi.GetSurfaceOverrideMaterial(s));
        }
        _owned.Clear();
        _held.Clear();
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
            foreach (Image slice in set.Noise) all.Add(slice);
        }
        assets.ReleaseResources(all);

        int count = 0;
        ulong deadline = Time.GetTicksMsec() + 4;
        foreach (Resource r in all)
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
