using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Game.Client;

namespace VortexArena.Game.Loaders;

/// <summary>
/// Deterministic owner-first disposal of Godot GPU <see cref="Resource"/> graphs (meshes/multimeshes →
/// materials/environments/skies → textures/images/other).
///
/// <para>Godot 4 C# wraps each native <c>RefCounted</c> resource in a strong GCHandle until finalized, so a
/// <c>Node → ArrayMesh → Material → Texture2D</c> chain takes 3+ full Gen-2 GC passes to unwind — and under
/// <c>SustainedLowLatency</c> or multi-session switching, hundreds of MB of dead VRAM accumulate. Collecting
/// owned resources while nodes exist and disposing owners before leaves after <c>QueueFree</c> settles drops
/// native refcounts to zero deterministically without stalling frames.</para>
/// </summary>
internal static class ResourceDisposer
{
    /// <summary>Disposal priority tier (lower disposes first: owners before leaves).</summary>
    internal static ResourceOwnershipTier DisposalTier(Resource r) => r switch
    {
        Mesh or MultiMesh or Skin => ResourceOwnershipTier.Owner,
        Material or Godot.Environment or Sky => ResourceOwnershipTier.Intermediate,
        _ => ResourceOwnershipTier.Leaf,
    };

    /// <summary>Order <paramref name="resources"/> owner-first so native refcounts drop to 0 deterministically.</summary>
    internal static List<Resource> OrderOwnerFirst(IEnumerable<Resource> resources)
        => ResourceDisposalOrder.SortOwnerFirst(resources, DisposalTier);

    /// <summary>
    /// Walk <paramref name="root"/> and collect meshes, multimeshes, skins, surface/override materials, and
    /// <see cref="SkyboxLoader"/> skies owned by this subtree (skipping process-lifetime shared placeholders and
    /// <see cref="Shader"/> singletons). Call BEFORE <c>QueueFree</c> removes the nodes.
    /// </summary>
    internal static void CollectSceneResources(Node? root, HashSet<Resource> into, bool collectMaterialsAndMeshes = true)
    {
        if (root is null || !GodotObject.IsInstanceValid(root))
            return;
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Node n = stack.Pop();
            if (!GodotObject.IsInstanceValid(n))
                continue;
            int childCount = n.GetChildCount();
            for (int i = 0; i < childCount; i++)
                stack.Push(n.GetChild(i));

            if (collectMaterialsAndMeshes && n is MeshInstance3D mi)
            {
                AddMesh(into, mi.Mesh);
                Add(into, mi.Skin);
                Add(into, mi.MaterialOverride);
                int ov = mi.GetSurfaceOverrideMaterialCount();
                for (int s = 0; s < ov; s++)
                    Add(into, mi.GetSurfaceOverrideMaterial(s));
            }
            else if (collectMaterialsAndMeshes && n is MultiMeshInstance3D mmi)
            {
                if (mmi.Multimesh is { } mm && GodotObject.IsInstanceValid(mm))
                {
                    Add(into, mm);
                    AddMesh(into, mm.Mesh);
                }
                Add(into, mmi.MaterialOverride);
            }
            else if (n is WorldEnvironment we && we.Environment is { } env && GodotObject.IsInstanceValid(env))
            {
                if (env.Sky is { } sky)
                    SkyboxLoader.CollectSkyResources(sky, into);
                into.Add(env);
            }
        }
    }

    /// <summary>
    /// Collect ONLY map-exclusive GPU resources under a level's <paramref name="mapRoot"/> when running on a
    /// shared <see cref="AssetSystem"/>: per-map cell <see cref="ArrayMesh"/>es (skipping shared model meshes),
    /// per-map <see cref="WorldMegaBatch"/> and <see cref="LightmapShader"/> <see cref="ShaderMaterial"/>s,
    /// their <see cref="Texture2DArray"/> buckets (skipping static dummy arrays), and their baked
    /// lightmap/deluxemap atlases (skipping <see cref="AssetSystem"/> singletons). Never collects shared
    /// <see cref="AssetSystem"/> wall/model textures or materials.
    /// </summary>
    internal static void CollectMapOwnedResources(Node? mapRoot, AssetSystem? assets, HashSet<Resource> into)
    {
        if (mapRoot is null || !GodotObject.IsInstanceValid(mapRoot))
            return;
        var stack = new Stack<Node>();
        stack.Push(mapRoot);
        while (stack.Count > 0)
        {
            Node n = stack.Pop();
            if (!GodotObject.IsInstanceValid(n))
                continue;
            int childCount = n.GetChildCount();
            for (int i = 0; i < childCount; i++)
                stack.Push(n.GetChild(i));
            if (n is not MeshInstance3D mi || mi.Mesh is not { } mesh || !GodotObject.IsInstanceValid(mesh))
                continue;
            if (PlayerModel.IsPlaceholder(mesh) || Models.IqmBuilder.IsShared(mesh))
                continue;

            into.Add(mesh);
            int surfaces = mesh.GetSurfaceCount();
            for (int s = 0; s < surfaces; s++)
                CollectMapOwnedMaterial(mesh.SurfaceGetMaterial(s), assets, into);
            CollectMapOwnedMaterial(mi.MaterialOverride, assets, into);
            int ov = mi.GetSurfaceOverrideMaterialCount();
            for (int s = 0; s < ov; s++)
                CollectMapOwnedMaterial(mi.GetSurfaceOverrideMaterial(s), assets, into);
        }
    }

    private static void CollectMapOwnedMaterial(Material? mat, AssetSystem? assets, HashSet<Resource> into)
    {
        if (mat is not ShaderMaterial sm || !GodotObject.IsInstanceValid(sm))
            return;
        Shader? shader = sm.Shader;
        bool isMega = WorldMegaBatch.IsMegaBatchShader(shader);
        bool isLightmap = !isMega && LightmapShader.IsLightmapShader(shader);
        if (!isMega && !isLightmap)
            return;
        if (!into.Add(sm))
            return;

        if (isMega)
        {
            TryAddMapOwnedTexture(sm.GetShaderParameter("albedo_arr").AsGodotObject() as Resource, assets, into);
            TryAddMapOwnedTexture(sm.GetShaderParameter("normal_arr").AsGodotObject() as Resource, assets, into);
            TryAddMapOwnedTexture(sm.GetShaderParameter("gloss_arr").AsGodotObject() as Resource, assets, into);
            TryAddMapOwnedTexture(sm.GetShaderParameter("glow_arr").AsGodotObject() as Resource, assets, into);
            TryAddMapOwnedTexture(sm.GetShaderParameter("reflect_mask_arr").AsGodotObject() as Resource, assets, into);
            TryAddMapOwnedTexture(sm.GetShaderParameter(LightmapShader.LightmapUniform).AsGodotObject() as Resource, assets, into);
            TryAddMapOwnedTexture(sm.GetShaderParameter(LightmapShader.DeluxemapUniform).AsGodotObject() as Resource, assets, into);
        }
        else
        {
            TryAddMapOwnedTexture(sm.GetShaderParameter(LightmapShader.LightmapUniform).AsGodotObject() as Resource, assets, into);
            TryAddMapOwnedTexture(sm.GetShaderParameter(LightmapShader.DeluxemapUniform).AsGodotObject() as Resource, assets, into);
            TryAddMapOwnedTexture(sm.GetShaderParameter(LightmapShader.DeluxemapTangentUniform).AsGodotObject() as Resource, assets, into);
        }
    }

    private static void TryAddMapOwnedTexture(Resource? r, AssetSystem? assets, HashSet<Resource> into)
    {
        if (r is null || !GodotObject.IsInstanceValid(r))
            return;
        if (WorldMegaBatch.IsDummyArray(r)
            || (assets is not null && (assets.IsSharedSingleton(r) || assets.OwnsCachedTexture(r))))
            return;
        into.Add(r);
    }

    internal static void AddMesh(HashSet<Resource> into, Mesh? mesh)
    {
        if (mesh is null || !GodotObject.IsInstanceValid(mesh)
            || PlayerModel.IsPlaceholder(mesh)
            || SpriteModel.IsShared(mesh)
            || VortexArena.Game.Client.Particles.DecalSplats.IsShared(mesh)
            || WearCache.Owns(mesh))
            return;
        if (!into.Add(mesh))
            return;
        int surfaces = mesh.GetSurfaceCount();
        for (int s = 0; s < surfaces; s++)
            Add(into, mesh.SurfaceGetMaterial(s));
    }

    internal static void Add(HashSet<Resource> into, Resource? r)
    {
        if (r is null || r is Shader || !GodotObject.IsInstanceValid(r)
            || PlayerModel.IsPlaceholder(r)
            || SpriteModel.IsShared(r)
            || VortexArena.Game.Client.Particles.DecalSplats.IsShared(r)
            || WearCache.Owns(r))
            return;
        into.Add(r);
    }

    /// <summary>Dispose all collected resources synchronously, owner-first. Only call once no live node uses them
    /// (or during process shutdown).</summary>
    internal static int DisposeAllNow(HashSet<Resource> all)
    {
        if (all.Count == 0)
            return 0;
        List<Resource> ordered = OrderOwnerFirst(all);
        int count = 0;
        for (int i = 0; i < ordered.Count; i++)
        {
            Resource r = ordered[i];
            if (!GodotObject.IsInstanceValid(r))
                continue;
            r.Dispose();
            count++;
        }
        all.Clear();
        return count;
    }

    /// <summary>Wait for <c>QueueFree</c>d nodes to finish exiting the tree, then dispose collected resources
    /// owner-first in short frame-budgeted slices so frame pacing stays smooth.</summary>
    internal static async Task<int> DisposeAllAsync(
        SceneTree? tree,
        HashSet<Resource> all,
        int waitFrames = 2,
        ulong budgetMsPerFrame = 4,
        Action<int>? onDone = null)
    {
        if (all.Count == 0)
        {
            onDone?.Invoke(0);
            return 0;
        }
        if (tree is null || !GodotObject.IsInstanceValid(tree))
        {
            int now = DisposeAllNow(all);
            onDone?.Invoke(now);
            return now;
        }

        for (int i = 0; i < waitFrames; i++)
        {
            if (!GodotObject.IsInstanceValid(tree))
                break;
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }

        List<Resource> ordered = OrderOwnerFirst(all);
        all.Clear();
        int count = 0;
        ulong deadline = Time.GetTicksMsec() + budgetMsPerFrame; // capture-audit: async disposal frame-time budget; never changes captured frame output
        for (int i = 0; i < ordered.Count; i++)
        {
            Resource r = ordered[i];
            if (!GodotObject.IsInstanceValid(r))
                continue;
            r.Dispose();
            count++;
            if (Time.GetTicksMsec() < deadline || !GodotObject.IsInstanceValid(tree)) // capture-audit: async disposal frame-time budget; never changes captured frame output
                continue;
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            deadline = Time.GetTicksMsec() + budgetMsPerFrame; // capture-audit: async disposal frame-time budget; never changes captured frame output
        }
        onDone?.Invoke(count);
        return count;
    }
}
