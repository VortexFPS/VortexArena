using System;
using VortexArena.Common.Diagnostics;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for Batch G8 VRAM optimization primitives: content-hash texture deduplication, alias-safe
/// GPU texture eviction, mega-batch absorbed texture untagging, uncompressed + BC-compressed inert
/// companion detection, and directional shadow atlas sizing.
/// </summary>
public sealed class VramOptimizationTests
{
    [Fact]
    public void ContentDedupKey_MatchesIdenticalBytesAndSettings_DiffersOnAnyChange()
    {
        byte[] a = { 1, 2, 3, 4, 5, 6, 7, 8 };
        byte[] b = { 1, 2, 3, 4, 5, 6, 7, 8 };
        byte[] c = { 1, 2, 3, 4, 5, 6, 7, 9 };

        ContentDedupKey kA = ContentDedupKey.Compute(a, category: 1, compressionMode: 1, picmip: 0);
        ContentDedupKey kB = ContentDedupKey.Compute(b, category: 1, compressionMode: 1, picmip: 0);
        ContentDedupKey kDiffBytes = ContentDedupKey.Compute(c, category: 1, compressionMode: 1, picmip: 0);
        ContentDedupKey kDiffCat = ContentDedupKey.Compute(a, category: 2, compressionMode: 1, picmip: 0);
        ContentDedupKey kDiffMode = ContentDedupKey.Compute(a, category: 1, compressionMode: 2, picmip: 0);
        ContentDedupKey kDiffPicmip = ContentDedupKey.Compute(a, category: 1, compressionMode: 1, picmip: 1);
        ContentDedupKey kDiffFmt = ContentDedupKey.Compute(a, category: 1, compressionMode: 1, picmip: 0, formatTag: 7);

        Assert.Equal(kA, kB);
        Assert.NotEqual(kA, kDiffBytes);
        Assert.NotEqual(kA, kDiffCat);
        Assert.NotEqual(kA, kDiffMode);
        Assert.NotEqual(kA, kDiffPicmip);
        Assert.NotEqual(kA, kDiffFmt);
    }

    [Fact]
    public void TextureAliasRegistry_DeduplicatesIdenticalContentAndGuardsEvictionUntilLastAlias()
    {
        var reg = new TextureAliasRegistry();
        byte[] normBytes = { 0x89, 0x50, 0x4E, 0x47, 10, 20, 30, 40 };
        ContentDedupKey key = ContentDedupKey.Compute(normBytes, category: 1, compressionMode: 1, picmip: 0);
        const ulong texId = 42_001;

        reg.Register("textures/erebus_norm.png", texId, key);
        Assert.True(reg.TryResolveContent(key, out ulong resolved));
        Assert.Equal(texId, resolved);
        Assert.Equal(1, reg.VpathCount);
        Assert.Equal(1, reg.DistinctResourceCount);
        Assert.Equal(0, reg.DeduplicatedAliasCount);
        Assert.True(reg.CanDisposeOnEvict("textures/erebus_norm.png", texId, nativeRefCount: 1));
        Assert.False(reg.CanDisposeOnEvict("textures/erebus_norm.png", texId, nativeRefCount: 2));

        // Second byte-identical path aliases the same GPU texture.
        reg.Register("textures/erebusfullbright_norm.png", texId, key);
        Assert.Equal(2, reg.VpathCount);
        Assert.Equal(1, reg.DistinctResourceCount);
        Assert.Equal(1, reg.DeduplicatedAliasCount);
        Assert.True(reg.HasOtherAliases("textures/erebus_norm.png", texId));
        Assert.False(reg.CanDisposeOnEvict("textures/erebus_norm.png", texId, nativeRefCount: 1));

        // Evicting the first alias keeps the GPU resource alive and content-lookup intact for the second.
        Assert.True(reg.Remove("textures/erebus_norm.png", out ulong removed1, out bool isLast1));
        Assert.Equal(texId, removed1);
        Assert.False(isLast1);
        Assert.True(reg.TryResolveContent(key, out ulong stillThere));
        Assert.Equal(texId, stillThere);
        Assert.True(reg.CanDisposeOnEvict("textures/erebusfullbright_norm.png", texId, nativeRefCount: 1));

        // Evicting the final alias allows deterministic disposal and clears the content lookup.
        Assert.True(reg.Remove("textures/erebusfullbright_norm.png", out ulong removed2, out bool isLast2));
        Assert.Equal(texId, removed2);
        Assert.True(isLast2);
        Assert.False(reg.TryResolveContent(key, out _));
        Assert.Equal(0, reg.VpathCount);
        Assert.Equal(0, reg.DistinctResourceCount);
    }

    [Fact]
    public void WorldResourceScope_UntagTexture_ClearsAbsorbedEntryWithoutAffectingOthers()
    {
        var scope = new WorldResourceScope();
        scope.BeginLevel("map_a");
        scope.TagTexture("textures/wall_a.dds");
        scope.TagTexture("textures/wall_b.dds");

        // Evict standalone wall_a after mega-batch absorption.
        scope.UntagTexture("textures/wall_a.dds");

        // Switch to map_b: wall_b should still be recognized as stale from map_a, while wall_a is already untagged.
        scope.BeginLevel("map_b");
        Assert.False(scope.TryTakeStaleWorldTexture("textures/wall_a.dds"));
        Assert.True(scope.TryTakeStaleWorldTexture("textures/wall_b.dds"));
    }

    [Fact]
    public void CompanionContentCheck_DetectsUncompressedBlackRgbAndFlatNormals()
    {
        // All-black RGBA8 (non-zero alpha is ignored for RGB glow/gloss check).
        byte[] blackRgba = { 0, 0, 0, 255, 0, 0, 0, 128 };
        Assert.True(CompanionContentCheck.IsAllBlackRgb(blackRgba, blackRgba.Length, stride: 4));

        // Single non-zero channel fails.
        byte[] nonBlackRgba = { 0, 0, 0, 255, 0, 1, 0, 255 };
        Assert.False(CompanionContentCheck.IsAllBlackRgb(nonBlackRgba, nonBlackRgba.Length, stride: 4));

        // L8 all-black vs non-black.
        Assert.True(CompanionContentCheck.IsAllBlackRgb(new byte[] { 0, 0, 0, 0 }, 4, stride: 1));
        Assert.False(CompanionContentCheck.IsAllBlackRgb(new byte[] { 0, 0, 5, 0 }, 4, stride: 1));

        // Flat tangent-space normals: R,G in [127..129], B >= 254.
        byte[] flatNormRgb = { 128, 128, 255, 127, 129, 254 };
        Assert.True(CompanionContentCheck.IsFlatNormal(flatNormRgb, flatNormRgb.Length, stride: 3));

        byte[] tiltedNormRgb = { 128, 135, 255, 128, 128, 255 };
        Assert.False(CompanionContentCheck.IsFlatNormal(tiltedNormRgb, tiltedNormRgb.Length, stride: 3));

        byte[] flatNormRg = { 128, 128, 127, 129 };
        Assert.True(CompanionContentCheck.IsFlatNormal(flatNormRg, flatNormRg.Length, stride: 2));
        byte[] tiltedNormRg = { 120, 128, 128, 128 };
        Assert.False(CompanionContentCheck.IsFlatNormal(tiltedNormRg, tiltedNormRg.Length, stride: 2));
    }

    [Fact]
    public void CompanionContentCheck_DetectsCompressedBc1Bc3BlackAndBc5FlatNormals()
    {
        // 4x4 DXT1 block with c0=0, c1=0 (all-black)
        byte[] blackDxt1 = { 0, 0, 0, 0, 0xAA, 0x55, 0xFF, 0x00 };
        Assert.True(CompanionContentCheck.IsAllBlackBc1OrBc3(blackDxt1, 4, 4, isDxt5: false));

        // Non-zero c0 endpoint
        byte[] litDxt1 = { 1, 0, 0, 0, 0, 0, 0, 0 };
        Assert.False(CompanionContentCheck.IsAllBlackBc1OrBc3(litDxt1, 4, 4, isDxt5: false));

        // 4x4 DXT5 block: alpha block (bytes 0..7) opaque, color block (bytes 8..15) c0=0, c1=0
        byte[] blackDxt5 = { 255, 255, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x12, 0x34, 0x56, 0x78 };
        Assert.True(CompanionContentCheck.IsAllBlackBc1OrBc3(blackDxt5, 4, 4, isDxt5: true));

        // 4x4 BC5 block: both channels e0=129 > e1=127 (8-value ramp stays inside [127,129])
        byte[] flatBc5 =
        {
            129, 127, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            128, 127, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF,
        };
        Assert.True(CompanionContentCheck.IsFlatNormalBc5(flatBc5, 4, 4));

        // BC5 block with e0 <= e1 and all indices = 0 (stays at e0=128)
        byte[] flatBc5Eq =
        {
            128, 128, 0, 0, 0, 0, 0, 0,
            128, 128, 0, 0, 0, 0, 0, 0,
        };
        Assert.True(CompanionContentCheck.IsFlatNormalBc5(flatBc5Eq, 4, 4));

        // BC5 block with e0 <= e1 and texel 0 index = 6 (decodes to 0 — NOT flat!)
        byte[] spikeBc5 =
        {
            128, 128, 6, 0, 0, 0, 0, 0,
            128, 128, 0, 0, 0, 0, 0, 0,
        };
        Assert.False(CompanionContentCheck.IsFlatNormalBc5(spikeBc5, 4, 4));

        // BC5 block with non-flat endpoint (e0=200)
        byte[] tiltedBc5 =
        {
            200, 128, 0, 0, 0, 0, 0, 0,
            128, 128, 0, 0, 0, 0, 0, 0,
        };
        Assert.False(CompanionContentCheck.IsFlatNormalBc5(tiltedBc5, 4, 4));

        // 1x1 sentinel blocks banked to dds cache for inert companions still classify as inert on reload.
        byte[] black1x1Dxt1 = new byte[8];
        Assert.True(CompanionContentCheck.IsAllBlackBc1OrBc3(black1x1Dxt1, 1, 1, isDxt5: false));
        byte[] flat1x1Bc5 =
        {
            128, 128, 0, 0, 0, 0, 0, 0,
            128, 128, 0, 0, 0, 0, 0, 0,
        };
        Assert.True(CompanionContentCheck.IsFlatNormalBc5(flat1x1Bc5, 1, 1));
    }

    [Theory]
    [InlineData(false, false, false, ShadowAtlasPolicy.IdleDirectionalAtlasSize)]
    [InlineData(true,  false, false, ShadowAtlasPolicy.ModelShadowDirectionalAtlasSize)]
    [InlineData(false, true,  false, ShadowAtlasPolicy.FullDirectionalAtlasSize)]
    [InlineData(false, false, true,  ShadowAtlasPolicy.FullDirectionalAtlasSize)]
    [InlineData(true,  true,  false, ShadowAtlasPolicy.FullDirectionalAtlasSize)]
    public void ShadowAtlasPolicy_SelectsExpectedDirectionalAtlasResolution(
        bool modelShadows, bool sunShadow, bool editorOrEnhanced, int expectedSize)
    {
        Assert.Equal(expectedSize,
            ShadowAtlasPolicy.SelectDirectionalShadowAtlasSize(modelShadows, sunShadow, editorOrEnhanced));
    }
}
