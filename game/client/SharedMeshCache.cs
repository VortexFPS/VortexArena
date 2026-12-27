using Godot;
using System;
using System.Collections.Generic;

namespace VortexArena.Game.Client;

/// <summary>
/// [crash fix 2026-07-26] Main-thread visual cache for TRANSIENT props (shell casings, gibs, MD3
/// projectile bodies): the model loaders build a fresh node tree — including a fresh
/// <see cref="ArrayMesh"/> — on every call, and each <c>QueueFree</c>d spawn then released that
/// mesh on the .NET FINALIZER thread, whose <c>RenderingServer::free</c> races the main thread's
/// RenderingDevice work (the 0xC0000374 heap-corruption family; measured 10-25 resources/s from
/// casings alone under sustained fire). This cache builds ONE tree per key, extracts its first
/// mesh (+ the composed local transform down to it), frees the rest, and hands every subsequent
/// spawn a bare <see cref="MeshInstance3D"/> SHARING that mesh — per-spawn resource creation and
/// destruction drop to zero.
///
/// Only suitable for props whose visual is a single static mesh (no tags/skeleton needed on the
/// spawned instance — a skinned mesh renders its bind pose, fine for flying brass). Held weapons
/// keep their per-build trees (muzzle-tag attachments) and dispose deterministically instead.
/// Main-thread only. Failed builds retry for a few spawns (a first-resolve failure can be TRANSIENT —
/// early-join before the resolver/VFS is warm) and only then negative-cache, so a genuinely missing
/// model still stops re-parsing per spawn.
/// </summary>
public static class SharedMeshCache
{
    /// <summary>
    /// One cached prop visual. The MATERIALS matter as much as the mesh: builders are split on where they
    /// put them — <c>IqmBuilder</c>/MD3 call <c>ArrayMesh.SurfaceSetMaterial</c> (mesh-level, so extracting
    /// the mesh carries them along), but <c>MdlBuilder</c> deliberately applies the palette-decoded skin as a
    /// <see cref="MeshInstance3D.MaterialOverride"/> on the INSTANCE so a per-instance fade can never mutate
    /// the shared resource. Keeping only the mesh therefore rendered every MDL-sourced prop untextured —
    /// <c>models/casing_shell.mdl</c> (the shotgun casing) and the Quake1 <c>chunk.mdl</c> gibs. Capture both
    /// levels here and re-apply per instance.
    /// </summary>
    private readonly record struct Prop(
        Mesh? Mesh, Transform3D Xform, Material? Override, Material?[]? SurfaceOverrides);

    private static readonly Dictionary<(object? Scope, string Key), Prop> _cache = new();

    // Consecutive failed builds per key — a permanent negative entry only lands after MaxBuildAttempts,
    // so one transient early-session failure can't condemn a model to the placeholder for the whole process.
    private static readonly Dictionary<(object? Scope, string Key), int> _failures = new();
    private const int MaxBuildAttempts = 8;

    /// <summary>A fresh MeshInstance3D sharing the cached mesh + materials for <paramref name="key"/>, or null
    /// when the builder produced no usable mesh (caller falls back to its generated prop). Pass a non-null
    /// <paramref name="scope"/> (e.g. a private <c>AssetLoader</c>) for sessions whose resources must be
    /// reclaimed via <see cref="ClearScope"/> at teardown instead of staying pinned process-wide.</summary>
    public static MeshInstance3D? Instantiate(string key, Func<Node3D?> build, object? scope = null)
    {
        var cacheKey = (scope, key);
        if (!_cache.TryGetValue(cacheKey, out Prop v) || (v.Mesh is not null && !GodotObject.IsInstanceValid(v.Mesh)))
        {
            v = Extract(build);
            if (v.Mesh is not null)
            {
                _cache[cacheKey] = v;
                _failures.Remove(cacheKey);
            }
            else
            {
                int n = _failures.GetValueOrDefault(cacheKey) + 1;
                _failures[cacheKey] = n;
                if (n >= MaxBuildAttempts)
                    _cache[cacheKey] = v; // stubbornly missing — negative-cache so it never re-parses per spawn
                return null;
            }
        }
        if (v.Mesh is null)
            return null;

        var inst = new MeshInstance3D { Mesh = v.Mesh, Transform = v.Xform, MaterialOverride = v.Override };
        if (v.SurfaceOverrides is not null)
        {
            int n = System.Math.Min(v.SurfaceOverrides.Length, inst.GetSurfaceOverrideMaterialCount());
            for (int s = 0; s < n; s++)
                if (v.SurfaceOverrides[s] is not null)
                    inst.SetSurfaceOverrideMaterial(s, v.SurfaceOverrides[s]);
        }
        return inst;
    }

    /// <summary>Remove every cached prop belonging to <paramref name="scope"/> (private loader teardown),
    /// adding its extracted meshes/materials to <paramref name="into"/> when supplied.</summary>
    public static int ClearScope(object scope, ICollection<Resource>? into = null)
    {
        if (scope is null)
            return 0;
        List<(object? Scope, string Key)>? drop = null;
        foreach (var kv in _cache)
        {
            if (!ReferenceEquals(kv.Key.Scope, scope))
                continue;
            (drop ??= new()).Add(kv.Key);
            if (into is not null)
            {
                if (kv.Value.Mesh is { } mesh && GodotObject.IsInstanceValid(mesh))
                {
                    into.Add(mesh);
                    int surfaces = mesh.GetSurfaceCount();
                    for (int s = 0; s < surfaces; s++)
                        if (mesh.SurfaceGetMaterial(s) is { } sm && GodotObject.IsInstanceValid(sm))
                            into.Add(sm);
                }
                if (kv.Value.Override is { } ov && GodotObject.IsInstanceValid(ov))
                    into.Add(ov);
                if (kv.Value.SurfaceOverrides is { } sovs)
                    for (int s = 0; s < sovs.Length; s++)
                        if (sovs[s] is { } sov && GodotObject.IsInstanceValid(sov))
                            into.Add(sov);
            }
        }
        if (drop is not null)
            for (int i = 0; i < drop.Count; i++)
                _cache.Remove(drop[i]);

        List<(object? Scope, string Key)>? dropFail = null;
        foreach (var k in _failures.Keys)
            if (ReferenceEquals(k.Scope, scope))
                (dropFail ??= new()).Add(k);
        if (dropFail is not null)
            for (int i = 0; i < dropFail.Count; i++)
                _failures.Remove(dropFail[i]);
        return drop?.Count ?? 0;
    }

    private static Prop Extract(Func<Node3D?> build)
    {
        Node3D? root;
        try { root = build(); }
        catch { return default; }
        if (root is null)
            return default;

        (MeshInstance3D? mi, Transform3D xform) = FindFirstMesh(root, Transform3D.Identity);
        Mesh? mesh = mi?.Mesh;
        Material? matOverride = null;
        Material?[]? surfaceOverrides = null;
        if (mi is not null)
        {
            // Read the materials BEFORE the tree is freed.
            matOverride = mi.MaterialOverride;
            int count = mi.GetSurfaceOverrideMaterialCount();
            for (int s = 0; s < count; s++)
            {
                Material? m = mi.GetSurfaceOverrideMaterial(s);
                if (m is null) continue;
                surfaceOverrides ??= new Material?[count];
                surfaceOverrides[s] = m;
            }
            mi.Mesh = null; // keep the extracted mesh alive past the tree free
        }
        root.Free();        // never entered the tree: immediate main-thread free is safe
        return new Prop(mesh, xform, matOverride, surfaceOverrides);
    }

    private static (MeshInstance3D?, Transform3D) FindFirstMesh(Node node, Transform3D acc)
    {
        if (node is Node3D n3)
            acc *= n3.Transform;
        if (node is MeshInstance3D mi && mi.Mesh is not null)
            return (mi, acc);
        foreach (Node c in node.GetChildren())
        {
            (MeshInstance3D? found, Transform3D x) = FindFirstMesh(c, acc);
            if (found is not null)
                return (found, x);
        }
        return (null, acc);
    }
}
