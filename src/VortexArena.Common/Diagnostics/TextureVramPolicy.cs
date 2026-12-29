using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace VortexArena.Common.Diagnostics;

/// <summary>
/// Content-addressable deduplication key for loaded textures: two distinct virtual paths whose source bytes
/// hash identically under the same compression category, compression mode, and picmip level decode to the exact
/// same GPU texture and can safely share one <c>Texture2D</c> in VRAM.
/// </summary>
public readonly record struct ContentDedupKey(
    ulong HashLo,
    ulong HashHi,
    long ByteLength,
    int Category,
    int CompressionMode,
    int Picmip,
    int FormatTag = 0)
{
    /// <summary>Compute a zero-allocation 128-bit SHA-256 prefix content key over <paramref name="data"/>.</summary>
    public static ContentDedupKey Compute(
        ReadOnlySpan<byte> data,
        int category,
        int compressionMode,
        int picmip,
        int formatTag = 0)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(data, digest);
        ulong lo = BitConverter.ToUInt64(digest);
        ulong hi = BitConverter.ToUInt64(digest[8..]);
        return new ContentDedupKey(lo, hi, data.Length, category, compressionMode, picmip, formatTag);
    }
}

/// <summary>
/// Tracks virtual-path aliases and content-hash deduplication for resident GPU textures so multiple
/// byte-identical virtual paths (for example <c>erebus_norm.png</c>, <c>erebusfullbright_norm.png</c>,
/// <c>megaerebus_norm.png</c>) share a single GPU texture without risking premature disposal when one alias
/// is evicted. Caller synchronizes access (typically under <c>AssetSystem._textureCacheGate</c>).
/// </summary>
public sealed class TextureAliasRegistry
{
    private readonly record struct Entry(ulong ResourceId, ContentDedupKey? ContentKey);

    private readonly Dictionary<string, Entry> _byVpath = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, int> _aliasCounts = new();
    private readonly Dictionary<ContentDedupKey, ulong> _byContent = new();
    private readonly Dictionary<ulong, List<ContentDedupKey>> _keysByResource = new();

    /// <summary>Number of tracked virtual-path bindings.</summary>
    public int VpathCount => _byVpath.Count;

    /// <summary>Number of distinct GPU texture resource IDs currently referenced.</summary>
    public int DistinctResourceCount => _aliasCounts.Count;

    /// <summary>Number of virtual-path entries sharing an existing GPU texture instead of uploading a duplicate.</summary>
    public int DeduplicatedAliasCount => System.Math.Max(0, _byVpath.Count - _aliasCounts.Count);

    /// <summary>Look up an already-resident GPU resource ID for <paramref name="key"/>.</summary>
    public bool TryResolveContent(ContentDedupKey key, out ulong resourceId)
        => _byContent.TryGetValue(key, out resourceId);

    /// <summary>Bind <paramref name="vpath"/> to <paramref name="resourceId"/> (and optional content key).</summary>
    public void Register(string vpath, ulong resourceId, ContentDedupKey? contentKey = null)
    {
        if (string.IsNullOrEmpty(vpath) || resourceId == 0)
            return;

        if (_byVpath.TryGetValue(vpath, out Entry prev))
        {
            if (prev.ResourceId == resourceId)
            {
                if (contentKey is { } newKey && prev.ContentKey is null)
                {
                    _byVpath[vpath] = new Entry(resourceId, newKey);
                    AttachContentKey(resourceId, newKey);
                }
                return;
            }
            Remove(vpath, out _, out _);
        }

        _byVpath[vpath] = new Entry(resourceId, contentKey);
        _aliasCounts.TryGetValue(resourceId, out int count);
        _aliasCounts[resourceId] = count + 1;
        if (contentKey is { } ck)
            AttachContentKey(resourceId, ck);
    }

    private void AttachContentKey(ulong resourceId, ContentDedupKey key)
    {
        if (!_byContent.ContainsKey(key))
            _byContent[key] = resourceId;
        if (!_keysByResource.TryGetValue(resourceId, out List<ContentDedupKey>? list))
        {
            list = new List<ContentDedupKey>(1);
            _keysByResource[resourceId] = list;
        }
        if (!list.Contains(key))
            list.Add(key);
    }

    /// <summary>True when at least one OTHER cached virtual path still points to <paramref name="resourceId"/>.</summary>
    public bool HasOtherAliases(string vpath, ulong resourceId)
    {
        if (!_aliasCounts.TryGetValue(resourceId, out int count))
            return false;
        if (_byVpath.TryGetValue(vpath, out Entry e) && e.ResourceId == resourceId)
            return count > 1;
        return count > 0;
    }

    /// <summary>
    /// True when evicting <paramref name="vpath"/> may deterministically dispose its GPU resource: native
    /// refcount must be at most 1 (cache-only hold) and no other cached virtual path may alias it.
    /// </summary>
    public bool CanDisposeOnEvict(string vpath, ulong resourceId, int nativeRefCount)
        => nativeRefCount <= 1 && !HasOtherAliases(vpath, resourceId);

    /// <summary>Remove <paramref name="vpath"/> from the registry; sets <paramref name="isLastAlias"/> when
    /// no remaining virtual paths point to <paramref name="removedResourceId"/>.</summary>
    public bool Remove(string vpath, out ulong removedResourceId, out bool isLastAlias)
    {
        removedResourceId = 0;
        isLastAlias = false;
        if (!_byVpath.Remove(vpath, out Entry entry))
            return false;

        removedResourceId = entry.ResourceId;
        if (!_aliasCounts.TryGetValue(removedResourceId, out int count))
        {
            isLastAlias = true;
            return true;
        }

        count--;
        if (count > 0)
        {
            _aliasCounts[removedResourceId] = count;
            isLastAlias = false;
            return true;
        }

        _aliasCounts.Remove(removedResourceId);
        if (_keysByResource.Remove(removedResourceId, out List<ContentDedupKey>? keys))
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (_byContent.TryGetValue(keys[i], out ulong mapped) && mapped == removedResourceId)
                    _byContent.Remove(keys[i]);
            }
        }
        isLastAlias = true;
        return true;
    }

    /// <summary>Drop all tracked entries.</summary>
    public void Clear()
    {
        _byVpath.Clear();
        _aliasCounts.Clear();
        _byContent.Clear();
        _keysByResource.Clear();
    }
}

/// <summary>
/// Pure-C# detectors for provably inert companion textures (all-black <c>_glow</c>/<c>_gloss</c> maps and
/// uniform flat <c>(0,0,1)</c> <c>_norm</c> maps), covering both uncompressed pixel buffers and
/// block-compressed BC1/BC3/BC5 mip-0 blocks so inert companions can short-circuit to 1x1 shared singletons
/// instead of occupying megabytes of VRAM.
/// </summary>
public static class CompanionContentCheck
{
    /// <summary>True when every pixel in mip-0 has R=G=B=0 (supports strides 1=L8, 3=RGB8, 4=RGBA8).</summary>
    public static bool IsAllBlackRgb(ReadOnlySpan<byte> data, int mip0Bytes, int stride)
    {
        if (mip0Bytes <= 0 || data.Length < mip0Bytes)
            return false;
        if (stride == 4)
        {
            for (int i = 0; i < mip0Bytes; i += 4)
                if ((data[i] | data[i + 1] | data[i + 2]) != 0)
                    return false;
            return true;
        }
        if (stride == 3)
        {
            for (int i = 0; i < mip0Bytes; i += 3)
                if ((data[i] | data[i + 1] | data[i + 2]) != 0)
                    return false;
            return true;
        }
        if (stride == 1)
        {
            for (int i = 0; i < mip0Bytes; i++)
                if (data[i] != 0)
                    return false;
            return true;
        }
        return false;
    }

    /// <summary>True when every pixel in mip-0 is a uniform flat tangent-space normal <c>(127..129, 127..129, >=254)</c>
    /// (supports strides 2=RG8, 3=RGB8, 4=RGBA8).</summary>
    public static bool IsFlatNormal(ReadOnlySpan<byte> data, int mip0Bytes, int stride)
    {
        if (mip0Bytes <= 0 || data.Length < mip0Bytes)
            return false;
        if (stride is 3 or 4)
        {
            for (int i = 0; i < mip0Bytes; i += stride)
            {
                if ((uint)(data[i] - 127) > 2u || (uint)(data[i + 1] - 127) > 2u || data[i + 2] < 254)
                    return false;
            }
            return true;
        }
        if (stride == 2)
        {
            for (int i = 0; i < mip0Bytes; i += 2)
            {
                if ((uint)(data[i] - 127) > 2u || (uint)(data[i + 1] - 127) > 2u)
                    return false;
            }
            return true;
        }
        return false;
    }

    /// <summary>
    /// True when every mip-0 block of a BC1 (DXT1) or BC3 (DXT5) texture has both RGB565 endpoints equal to 0,
    /// guaranteeing every decoded RGB texel is exact <c>(0, 0, 0)</c>.
    /// </summary>
    public static bool IsAllBlackBc1OrBc3(ReadOnlySpan<byte> data, int width, int height, bool isDxt5)
    {
        if (width <= 0 || height <= 0)
            return false;
        int blockStride = isDxt5 ? 16 : 8;
        int colorOffset = isDxt5 ? 8 : 0;
        long blocks = (long)((width + 3) >> 2) * ((height + 3) >> 2);
        long mip0Bytes = blocks * blockStride;
        if (mip0Bytes <= 0 || mip0Bytes > data.Length)
            return false;
        for (int p = 0; p < (int)mip0Bytes; p += blockStride)
        {
            int c = p + colorOffset;
            // c0 == 0 and c1 == 0 means every 2-bit palette entry decodes to RGB (0, 0, 0).
            if ((data[c] | data[c + 1] | data[c + 2] | data[c + 3]) != 0)
                return false;
        }
        return true;
    }

    /// <summary>
    /// True when every mip-0 block of a BC5 (RGTC_RG) two-channel normal map has both R and G channel endpoints
    /// strictly within <c>[127, 129]</c> (and never uses the 6-value explicit-0/255 ramp when indices 6/7 appear),
    /// guaranteeing every decoded XY normal component is flat <c>(0, 0, 1)</c>.
    /// </summary>
    public static bool IsFlatNormalBc5(ReadOnlySpan<byte> data, int width, int height)
    {
        if (width <= 0 || height <= 0)
            return false;
        long blocks = (long)((width + 3) >> 2) * ((height + 3) >> 2);
        long mip0Bytes = blocks * 16;
        if (mip0Bytes <= 0 || mip0Bytes > data.Length)
            return false;
        for (int p = 0; p < (int)mip0Bytes; p += 16)
        {
            if (!IsFlatBc4ChannelBlock(data.Slice(p, 8)) || !IsFlatBc4ChannelBlock(data.Slice(p + 8, 8)))
                return false;
        }
        return true;
    }

    private static bool IsFlatBc4ChannelBlock(ReadOnlySpan<byte> block)
    {
        byte e0 = block[0];
        byte e1 = block[1];
        if ((uint)(e0 - 127) > 2u || (uint)(e1 - 127) > 2u)
            return false;
        if (e0 > e1)
            return true; // 8-entry ramp stays strictly within [e1, e0] ⊂ [127, 129]

        // 6-entry ramp: indices 6 and 7 decode to 0 and 255 respectively; reject if any texel uses 6 or 7.
        ulong bits = (ulong)block[2]
            | ((ulong)block[3] << 8)
            | ((ulong)block[4] << 16)
            | ((ulong)block[5] << 24)
            | ((ulong)block[6] << 32)
            | ((ulong)block[7] << 40);
        for (int i = 0; i < 16; i++)
        {
            if (((bits >> (3 * i)) & 0x7UL) >= 6UL)
                return false;
        }
        return true;
    }
}

/// <summary>
/// Pure-C# sizing policy for Godot's global directional shadow atlas so matches with no shadow-casting
/// directional light do not hold an unused 4096x4096 (32-64 MB) depth atlas in VRAM.
/// </summary>
public static class ShadowAtlasPolicy
{
    public const int IdleDirectionalAtlasSize = 256;
    public const int ModelShadowDirectionalAtlasSize = 1024;
    public const int FullDirectionalAtlasSize = 4096;

    /// <summary>Select the directional shadow atlas resolution for the active lighting mode.</summary>
    public static int SelectDirectionalShadowAtlasSize(
        bool modelShadowsActive,
        bool sunShadowEnabled,
        bool editorOrEnhancedDirectionalShadow)
    {
        if (editorOrEnhancedDirectionalShadow || sunShadowEnabled)
            return FullDirectionalAtlasSize;
        if (modelShadowsActive)
            return ModelShadowDirectionalAtlasSize;
        return IdleDirectionalAtlasSize;
    }
}
