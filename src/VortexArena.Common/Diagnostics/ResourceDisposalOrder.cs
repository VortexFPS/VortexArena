using System;
using System.Collections.Generic;

namespace VortexArena.Common.Diagnostics;

/// <summary>
/// Ownership tier for deterministic GPU resource disposal (lower disposes first so native refcounts hit zero
/// without waiting for multi-pass GC finalization).
/// </summary>
public enum ResourceOwnershipTier
{
    /// <summary>Top-level resource owners (meshes, multimeshes, skins).</summary>
    Owner = 0,
    /// <summary>Intermediate holders referencing textures (materials, environments, skies).</summary>
    Intermediate = 1,
    /// <summary>Leaf GPU/CPU allocations (textures, cubemaps, images, audio streams).</summary>
    Leaf = 2,
}

/// <summary>Pure-C# owner-first disposal ordering helper shared by GPU teardown paths.</summary>
public static class ResourceDisposalOrder
{
    /// <summary>
    /// Return all non-null items from <paramref name="items"/> ordered strictly by
    /// <see cref="ResourceOwnershipTier.Owner"/> → <see cref="ResourceOwnershipTier.Intermediate"/> →
    /// <see cref="ResourceOwnershipTier.Leaf"/>, preserving relative order within each tier.
    /// </summary>
    public static List<T> SortOwnerFirst<T>(IEnumerable<T?> items, Func<T, ResourceOwnershipTier> classify)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(classify);

        var owners = new List<T>();
        var intermediates = new List<T>();
        var leaves = new List<T>();
        foreach (T? item in items)
        {
            if (item is null)
                continue;
            switch (classify(item))
            {
                case ResourceOwnershipTier.Owner:
                    owners.Add(item);
                    break;
                case ResourceOwnershipTier.Intermediate:
                    intermediates.Add(item);
                    break;
                default:
                    leaves.Add(item);
                    break;
            }
        }

        var ordered = new List<T>(owners.Count + intermediates.Count + leaves.Count);
        ordered.AddRange(owners);
        ordered.AddRange(intermediates);
        ordered.AddRange(leaves);
        return ordered;
    }
}

/// <summary>
/// Tracks which cached materials, textures, and reflection cubemaps were requested by level geometry
/// (<c>WorldScope</c>) versus shared models/HUD, and which belong to the currently active level so map switches
/// forget earlier levels' walls without evicting the active map or shared model/HUD assets. Thread-safe.
/// </summary>
public sealed class WorldResourceScope
{
    private readonly object _gate = new();
    private readonly HashSet<string> _worldTextures = new(StringComparer.Ordinal);
    private readonly HashSet<string> _worldMaterials = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _levelTextures, _levelMaterials, _levelCubes;
    private string? _levelName;
    private bool _levelTrimDue;

    /// <summary>True once a level other than the previous one has begun loading, until <see cref="EndLevelTrim"/>.</summary>
    public bool LevelTrimDue
    {
        get { lock (_gate) return _levelTrimDue; }
    }

    /// <summary>True once <see cref="BeginLevel"/> has been called at least once (native multi-map mode).</summary>
    public bool HasLevelScope
    {
        get { lock (_gate) return _levelMaterials is not null; }
    }

    /// <summary>Mark the start of loading <paramref name="name"/>. Everything tagged afterwards belongs to this level.</summary>
    public void BeginLevel(string name)
    {
        lock (_gate)
        {
            _levelTrimDue |= _levelName is not null && !string.Equals(_levelName, name, StringComparison.OrdinalIgnoreCase);
            _levelName = name;
            _levelTextures = new HashSet<string>(StringComparer.Ordinal);
            _levelMaterials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _levelCubes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Clear <see cref="LevelTrimDue"/> after an earlier level's unreferenced assets have been forgotten.</summary>
    public void EndLevelTrim()
    {
        lock (_gate)
            _levelTrimDue = false;
    }

    /// <summary>Record a texture vpath as used by level geometry.</summary>
    public void TagTexture(string vpath)
    {
        lock (_gate)
        {
            _worldTextures.Add(vpath);
            _levelTextures?.Add(vpath);
        }
    }

    /// <summary>Record a material cache key as used by level geometry.</summary>
    public void TagMaterial(string cacheKey)
    {
        lock (_gate)
        {
            _worldMaterials.Add(cacheKey);
            _levelMaterials?.Add(cacheKey);
        }
    }

    /// <summary>Record a reflection cubemap as used by the active level.</summary>
    public void TagCube(string name)
    {
        lock (_gate)
            _levelCubes?.Add(name);
    }

    /// <summary>True if <paramref name="cacheKey"/> belongs to an earlier level's world geometry (not the active
    /// level and not a non-world model/HUD material).</summary>
    public bool IsStaleWorldMaterial(string cacheKey)
    {
        lock (_gate)
            return _worldMaterials.Contains(cacheKey) && _levelMaterials?.Contains(cacheKey) != true;
    }

    /// <summary>Remove forgotten material keys from the world-material set.</summary>
    public void ForgetMaterials(IEnumerable<string> cacheKeys)
    {
        lock (_gate)
            foreach (string key in cacheKeys)
                _worldMaterials.Remove(key);
    }

    /// <summary>Atomically test and consume a stale world texture key: returns true and untags <paramref name="vpath"/>
    /// only when it was tagged as world geometry and does not belong to the active level.</summary>
    public bool TryTakeStaleWorldTexture(string vpath)
    {
        lock (_gate)
        {
            if (_levelTextures?.Contains(vpath) == true)
                return false;
            return _worldTextures.Remove(vpath);
        }
    }

    /// <summary>Remove <paramref name="vpath"/> from both world and active-level tracking (used when a
    /// standalone world texture has been absorbed into <c>WorldMegaBatch</c> and deterministically evicted).</summary>
    public void UntagTexture(string vpath)
    {
        lock (_gate)
        {
            _worldTextures.Remove(vpath);
            _levelTextures?.Remove(vpath);
        }
    }

    /// <summary>True if <paramref name="name"/> is actively referenced by the current level.</summary>
    public bool IsActiveLevelCube(string name)
    {
        lock (_gate)
            return _levelCubes?.Contains(name) == true;
    }

    /// <summary>Reset all tracked sets and level state (private loader release/recycle).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _worldTextures.Clear();
            _worldMaterials.Clear();
            _levelTextures = null;
            _levelMaterials = null;
            _levelCubes = null;
            _levelName = null;
            _levelTrimDue = false;
        }
    }
}
