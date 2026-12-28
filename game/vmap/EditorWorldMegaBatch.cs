using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Vmap;

/// <summary>
/// Merges compatible single-layer baked-vertex <see cref="EditorWorldShader"/> materials into
/// <see cref="Texture2DArray"/> buckets so each <c>VmapCell_*</c> collapses from 15–25 material surfaces down
/// to 2–4 draw calls while keeping the exact 1024-unit spatial cell grid for incremental
/// <see cref="VmapMapBuilder.RebuildDirtyCells"/> edits and post-bake <see cref="VmapMapBuilder.RecolorStep"/>.
///
/// <para><b>Zero fidelity loss:</b> textures keep their native compressed formats (with mathematically bit-exact
/// BC1→BC3 promotion for mixed Dxt1+Dxt5 dimension groups), full mipmap chains, anisotropic filtering, per-face
/// UV scales baked after tangent generation, per-material normal maps, and per-material glow maps or emissive
/// albedo self-glow.</para>
/// </summary>
internal static class EditorWorldMegaBatch
{
    public const string KeyPrefix = "__edmega:";

    public readonly record struct Slot(
        int BucketId,
        int AlbedoLayer,
        int NormalLayer,
        int GlowLayer,
        float GlowEnergy,
        Vector2 UvScale,
        float AlphaCutoff);

    public sealed class Plan
    {
        public readonly Dictionary<string, Slot> Slots;
        public readonly List<ShaderMaterial> BucketMaterials;
        internal readonly List<(Texture2DArray Albedo, Texture2DArray Normal, Texture2DArray Glow, bool Masked)> BucketArrays;
        private readonly Dictionary<(int BucketId, int AtlasPage, ulong LmId, ulong DlId, bool MapLight, int EncBits), ShaderMaterial> _atlasMaterials;
        public bool AtlasMode;
        public int BatchedMaterials;

        public Plan()
        {
            Slots = new Dictionary<string, Slot>(StringComparer.OrdinalIgnoreCase);
            BucketMaterials = new List<ShaderMaterial>();
            BucketArrays = new List<(Texture2DArray, Texture2DArray, Texture2DArray, bool)>();
            _atlasMaterials = new Dictionary<(int, int, ulong, ulong, bool, int), ShaderMaterial>();
        }

        private Plan(Plan shared, bool atlasMode)
        {
            Slots = shared.Slots;
            BucketMaterials = shared.BucketMaterials;
            BucketArrays = shared.BucketArrays;
            // Scope atlas materials to each Plan view so rebakes never inherit stale atlas textures/parameters.
            _atlasMaterials = new Dictionary<(int, int, ulong, ulong, bool, int), ShaderMaterial>();
            BatchedMaterials = shared.BatchedMaterials;
            AtlasMode = atlasMode;
        }

        public Plan CreateModeView(bool atlasMode)
        {
            if (!atlasMode && BucketMaterials.Count == 0 && BucketArrays.Count > 0)
            {
                for (int b = 0; b < BucketArrays.Count; b++)
                {
                    var arr = BucketArrays[b];
                    var mat = new ShaderMaterial
                    {
                        Shader = arr.Masked ? EditorWorldShader.MegaBatchMaskedInstance : EditorWorldShader.MegaBatchInstance,
                    };
                    mat.SetShaderParameter("albedo_arr", arr.Albedo);
                    mat.SetShaderParameter("normal_arr", arr.Normal);
                    mat.SetShaderParameter("glow_arr", arr.Glow);
                    BucketMaterials.Add(mat);
                }
            }
            return new Plan(this, atlasMode);
        }

        public bool AreArraysValid()
        {
            for (int b = 0; b < BucketArrays.Count; b++)
            {
                var arr = BucketArrays[b];
                if (!GodotObject.IsInstanceValid(arr.Albedo)
                    || !GodotObject.IsInstanceValid(arr.Normal)
                    || !GodotObject.IsInstanceValid(arr.Glow))
                    return false;
            }
            for (int m = 0; m < BucketMaterials.Count; m++)
                if (!GodotObject.IsInstanceValid(BucketMaterials[m]))
                    return false;
            return BucketArrays.Count > 0;
        }

        public ShaderMaterial GetAtlasMaterial(
            int bucketId,
            int atlasPage,
            Texture2D lightmapTex,
            Texture2D? deluxemapTex,
            bool mapLighting,
            float encodeRange)
        {
            bool hasDeluxe = deluxemapTex is not null && GodotObject.IsInstanceValid(deluxemapTex);
            ulong lmId = GodotObject.IsInstanceValid(lightmapTex) ? lightmapTex.GetInstanceId() : 0UL;
            ulong dlId = hasDeluxe ? deluxemapTex!.GetInstanceId() : 0UL;
            int encBits = BitConverter.SingleToInt32Bits(encodeRange);
            var key = (bucketId, atlasPage, lmId, dlId, mapLighting, encBits);
            if (_atlasMaterials.TryGetValue(key, out ShaderMaterial? cached) && GodotObject.IsInstanceValid(cached))
                return cached;
            var arr = BucketArrays[bucketId];
            var mat = new ShaderMaterial
            {
                Shader = arr.Masked ? EditorWorldShader.MegaBatchAtlasMaskedInstance : EditorWorldShader.MegaBatchAtlasInstance,
            };
            mat.SetShaderParameter("albedo_arr", arr.Albedo);
            mat.SetShaderParameter("normal_arr", arr.Normal);
            mat.SetShaderParameter("glow_arr", arr.Glow);
            mat.SetShaderParameter(EditorWorldShader.LightmapTexParam, lightmapTex);
            if (hasDeluxe)
                mat.SetShaderParameter(EditorWorldShader.DeluxemapTexParam, deluxemapTex!);
            mat.SetShaderParameter(EditorWorldShader.HasDeluxemapParam, hasDeluxe);
            mat.SetShaderParameter("map_lighting", mapLighting);
            mat.SetShaderParameter(EditorWorldShader.AtlasEncodeRangeParam, encodeRange);
            _atlasMaterials[key] = mat;
            return mat;
        }
    }

    private readonly record struct TexSpec(int Width, int Height, Image.Format Format, bool HasMipmaps, int MipmapCount);

    private sealed class Candidate
    {
        public string MaterialName = string.Empty;
        public bool Masked;
        public bool AllowTiling;
        public Vector2 UvScale;
        public float AlphaCutoff;
        public float GlowEnergy;
        public bool UseAlbedoAsGlow;
        public Texture2D AlbedoTex = null!;
        public Image AlbedoImg = null!;
        public bool AlbedoOwned;
        public TexSpec AlbedoSpec;
        public Texture2D? NormalTex;
        public Image? NormalImg;
        public bool NormalOwned;
        public TexSpec? NormalSpec;
        public Texture2D? GlowTex;
        public Image? GlowImg;
        public bool GlowOwned;
        public TexSpec? GlowSpec;
    }

    private sealed class Bucket
    {
        public bool Masked;
        public TexSpec AlbedoSpec;
        public TexSpec? NormalSpec;
        public TexSpec? GlowSpec;
        public readonly List<Candidate> Members = new();
    }

    private static readonly object s_gate = new();
    private static Texture2DArray? s_dummyBlackArr;
    private static Texture2DArray? s_dummyNormalArr;
    private static WeakReference<AssetSystem>? s_cachedPlanAssets;
    private static int s_cachedPlanGen = -1;
    private static HashSet<string>? s_cachedEligibleSet;
    private static Plan? s_cachedPlan;

    internal static Texture2DArray DummyBlackArray
    {
        get
        {
            lock (s_gate)
            {
                if (s_dummyBlackArr is not null && GodotObject.IsInstanceValid(s_dummyBlackArr))
                    return s_dummyBlackArr;
                // Do not synchronously Dispose() img after CreateFromImagesKept: Godot's separate render thread
                // (thread_model=2) holds Ref<Image> asynchronously during upload.
                Image img = Image.CreateFromData(1, 1, false, Image.Format.Rgba8, new byte[] { 0, 0, 0, 0 });
                var arr = new Texture2DArray();
                arr.CreateFromImagesKept(new Godot.Collections.Array<Image> { img });
                return s_dummyBlackArr = arr;
            }
        }
    }

    internal static Texture2DArray DummyNormalArray
    {
        get
        {
            lock (s_gate)
            {
                if (s_dummyNormalArr is not null && GodotObject.IsInstanceValid(s_dummyNormalArr))
                    return s_dummyNormalArr;
                Image img = Image.CreateFromData(1, 1, false, Image.Format.Rgba8, new byte[] { 128, 128, 255, 255 });
                var arr = new Texture2DArray();
                arr.CreateFromImagesKept(new Godot.Collections.Array<Image> { img });
                return s_dummyNormalArr = arr;
            }
        }
    }

    public static void ClearPlanCache()
    {
        Plan? previous;
        Texture2DArray? dummyBlack;
        Texture2DArray? dummyNormal;
        lock (s_gate)
        {
            previous = s_cachedPlan;
            dummyBlack = s_dummyBlackArr;
            dummyNormal = s_dummyNormalArr;
            s_cachedPlanAssets = null;
            s_cachedPlanGen = -1;
            s_cachedEligibleSet = null;
            s_cachedPlan = null;
        }
        if (previous is null || previous.BucketArrays.Count == 0)
            return;
        var dead = new HashSet<Resource>();
        for (int i = 0; i < previous.BucketArrays.Count; i++)
        {
            var bk = previous.BucketArrays[i];
            if (bk.Albedo is not null && !ReferenceEquals(bk.Albedo, dummyBlack) && !ReferenceEquals(bk.Albedo, dummyNormal) && GodotObject.IsInstanceValid(bk.Albedo))
                dead.Add(bk.Albedo);
            if (bk.Normal is not null && !ReferenceEquals(bk.Normal, dummyBlack) && !ReferenceEquals(bk.Normal, dummyNormal) && GodotObject.IsInstanceValid(bk.Normal))
                dead.Add(bk.Normal);
            if (bk.Glow is not null && !ReferenceEquals(bk.Glow, dummyBlack) && !ReferenceEquals(bk.Glow, dummyNormal) && GodotObject.IsInstanceValid(bk.Glow))
                dead.Add(bk.Glow);
        }
        previous.BucketArrays.Clear();
        if (dead.Count > 0)
            _ = ResourceDisposer.DisposeAllAsync(Godot.Engine.GetMainLoop() as SceneTree, dead);
    }

    public static void ReleaseStaticResources()
    {
        lock (s_gate)
        {
            s_dummyBlackArr = null;
            s_dummyNormalArr = null;
            s_cachedPlanAssets = null;
            s_cachedPlanGen = -1;
            s_cachedEligibleSet = null;
            s_cachedPlan = null;
        }
    }

    public static Plan? TryBuildPlan(
        AssetSystem assets,
        IEnumerable<string> eligibleMaterialNames,
        Func<AssetSystem, string, bool> isUnlitOverlay,
        Func<AssetSystem, string, float> surfaceEmit,
        bool atlasMode = false)
    {
        var filteredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string matName in eligibleMaterialNames)
        {
            if (!string.IsNullOrEmpty(matName) && !isUnlitOverlay(assets, matName))
                filteredNames.Add(matName);
        }
        if (filteredNames.Count < 2)
            return null;

        // Fast path: reuse cached Texture2DArray buckets & Slots whenever the same AssetSystem already built a
        // superset plan (eliminates 60-86 ms + 36 MB Texture2DArray rebuilds across Legacy <-> Enhanced swaps,
        // visibility/region toggles, and background world rebuilds on the same map).
        int contentGen = assets.ContentGeneration;
        lock (s_gate)
        {
            if (s_cachedPlan is { } cached
                && s_cachedEligibleSet is { } cachedSet
                && s_cachedPlanAssets is { } weakAssets
                && weakAssets.TryGetTarget(out AssetSystem? cachedAssets)
                && ReferenceEquals(cachedAssets, assets)
                && s_cachedPlanGen == contentGen
                && filteredNames.IsSubsetOf(cachedSet)
                && cached.AreArraysValid())
            {
                return cached.CreateModeView(atlasMode);
            }
        }

        using IDisposable imageLease = assets.AcquireWorldTextureImageCache();
        var candidates = new List<Candidate>(filteredNames.Count);
        var buckets = new List<Bucket>();
        var imageCache = new Dictionary<ulong, (Image Img, TexSpec Spec)>();
        var ownedCacheImages = new List<Image>();

        try
        {
            bool ReadCached(Texture2D tex, out Image img, out TexSpec spec)
            {
                ulong id = tex.GetInstanceId();
                if (imageCache.TryGetValue(id, out var cached))
                {
                    img = cached.Img;
                    spec = cached.Spec;
                    return true;
                }
                Image? raw = assets.TryGetMegaBatchImage(tex);
                bool owned = false;
                if (raw is null || raw.IsEmpty())
                {
                    raw = tex.GetImage();
                    owned = true;
                }
                if (raw is null || raw.IsEmpty() || raw.GetWidth() <= 0 || raw.GetHeight() <= 0)
                {
                    if (owned) raw?.Dispose();
                    img = null!;
                    spec = default;
                    return false;
                }
                spec = new TexSpec(raw.GetWidth(), raw.GetHeight(), raw.GetFormat(), raw.HasMipmaps(), raw.GetMipmapCount());
                img = raw;
                imageCache[id] = (img, spec);
                if (owned) ownedCacheImages.Add(img);
                return true;
            }

            foreach (string matName in filteredNames)
            {

                AssetSystem.LightmapDiffuse diffuse = assets.ResolveLightmapDiffuse(matName);
                Texture2D? albedo = diffuse.Texture ?? assets.LoadTexture(matName);
                if (albedo is null)
                    continue;
                if (!ReadCached(albedo, out Image albedoImg, out TexSpec albedoSpec))
                    continue;

                Image? normImg = null; TexSpec? normSpec = null;
                if (diffuse.Normal is not null)
                {
                    if (!ReadCached(diffuse.Normal, out Image ni, out TexSpec ns))
                        continue;
                    normImg = ni;
                    normSpec = ns;
                }

                float emit = surfaceEmit(assets, matName);
                float glowEnergy = 0f;
                bool useAlbedoAsGlow = false;
                Texture2D? glowTex = null;
                Image? glowImg = null; TexSpec? glowSpec = null;
                if (diffuse.Glow is not null)
                {
                    if (!ReadCached(diffuse.Glow, out Image gi, out TexSpec gs))
                        continue;
                    glowTex = diffuse.Glow;
                    glowImg = gi;
                    glowSpec = gs;
                    glowEnergy = 1.1f;
                }
                else if (emit > 0f)
                {
                    useAlbedoAsGlow = true;
                    glowEnergy = Math.Clamp(emit / 1000f, 0.3f, 1.5f);
                }

                Vector2 uvScale = diffuse.UvScale.X != 0f && diffuse.UvScale.Y != 0f
                    ? diffuse.UvScale
                    : Vector2.One;

                candidates.Add(new Candidate
                {
                    MaterialName = matName,
                    Masked = diffuse.AlphaCutoff > 0f,
                    AllowTiling = !WorldMegaBatch.HasClampedStage(assets.GetShader(matName)),
                    UvScale = uvScale,
                    AlphaCutoff = diffuse.AlphaCutoff,
                    GlowEnergy = glowEnergy,
                    UseAlbedoAsGlow = useAlbedoAsGlow,
                    AlbedoTex = albedo,
                    AlbedoImg = albedoImg,
                    AlbedoSpec = albedoSpec,
                    NormalTex = diffuse.Normal,
                    NormalImg = normImg,
                    NormalSpec = normSpec,
                    GlowTex = glowTex,
                    GlowImg = glowImg,
                    GlowSpec = glowSpec,
                });
            }

            if (candidates.Count < 2)
                return null;

            TileSmallCandidatesToStandardSizes(candidates);
            PromoteMixedDxt1(candidates);

            for (int ci = 0; ci < candidates.Count; ci++)
            {
                Candidate cand = candidates[ci];
                Bucket? matched = null;
                for (int b = 0; b < buckets.Count; b++)
                {
                    Bucket bk = buckets[b];
                    if (bk.Masked != cand.Masked || bk.AlbedoSpec != cand.AlbedoSpec)
                        continue;
                    if (cand.NormalSpec is { } ns2 && bk.NormalSpec is { } bns && ns2 != bns)
                        continue;
                    if (cand.GlowSpec is { } gs2 && bk.GlowSpec is { } bgs && gs2 != bgs)
                        continue;
                    matched = bk;
                    break;
                }
                if (matched is null)
                {
                    matched = new Bucket
                    {
                        Masked = cand.Masked,
                        AlbedoSpec = cand.AlbedoSpec,
                        NormalSpec = cand.NormalSpec,
                        GlowSpec = cand.GlowSpec,
                    };
                    buckets.Add(matched);
                }
                else
                {
                    if (matched.NormalSpec is null && cand.NormalSpec is not null)
                        matched.NormalSpec = cand.NormalSpec;
                    if (matched.GlowSpec is null && cand.GlowSpec is not null)
                        matched.GlowSpec = cand.GlowSpec;
                }
                matched.Members.Add(cand);
            }

            var plan = new Plan { AtlasMode = atlasMode };
            for (int b = 0; b < buckets.Count; b++)
            {
                Bucket bk = buckets[b];
                if (bk.Members.Count < 2)
                    continue;

                var albedoList = new Godot.Collections.Array<Image>();
                var albedoIds = new Dictionary<ulong, int>();
                var normList = new Godot.Collections.Array<Image>();
                var normIds = new Dictionary<ulong, int>();
                var glowList = new Godot.Collections.Array<Image>();
                var glowIds = new Dictionary<ulong, int>();

                var memberSlots = new List<(Candidate Cand, int A, int N, int Gw)>(bk.Members.Count);
                foreach (Candidate c in bk.Members)
                {
                    int aIdx = AddUnique(albedoIds, albedoList, c.AlbedoTex, c.AlbedoImg);
                    int nIdx = c.NormalTex is not null && c.NormalImg is not null
                        ? AddUnique(normIds, normList, c.NormalTex, c.NormalImg) : -1;
                    int gwIdx = c.GlowTex is not null && c.GlowImg is not null
                        ? AddUnique(glowIds, glowList, c.GlowTex, c.GlowImg)
                        : (c.UseAlbedoAsGlow ? -2 : -1);
                    memberSlots.Add((c, aIdx, nIdx, gwIdx));
                }

                Texture2DArray? albedoArr = BuildArray(albedoList);
                if (albedoArr is null)
                    continue;
                Texture2DArray? normArr = normList.Count > 0 ? BuildArray(normList) : null;
                if (normList.Count > 0 && normArr is null)
                    continue;
                Texture2DArray? glowArr = glowList.Count > 0 ? BuildArray(glowList) : null;
                if (glowList.Count > 0 && glowArr is null)
                    continue;

                int bucketId = plan.BucketArrays.Count;
                Texture2DArray finalNorm = normArr ?? DummyNormalArray;
                Texture2DArray finalGlow = glowArr ?? DummyBlackArray;
                plan.BucketArrays.Add((albedoArr, finalNorm, finalGlow, bk.Masked));

                if (!atlasMode)
                {
                    var mat = new ShaderMaterial
                    {
                        Shader = bk.Masked ? EditorWorldShader.MegaBatchMaskedInstance : EditorWorldShader.MegaBatchInstance,
                    };
                    mat.SetShaderParameter("albedo_arr", albedoArr);
                    mat.SetShaderParameter("normal_arr", finalNorm);
                    mat.SetShaderParameter("glow_arr", finalGlow);
                    plan.BucketMaterials.Add(mat);
                }

                foreach (var (c, aIdx, nIdx, gwIdx) in memberSlots)
                {
                    plan.Slots[c.MaterialName] = new Slot(
                        bucketId, aIdx, nIdx, gwIdx, c.GlowEnergy, c.UvScale, c.AlphaCutoff);
                    plan.BatchedMaterials++;
                }
            }

            if (plan.BucketArrays.Count == 0)
                return null;

            lock (s_gate)
            {
                s_cachedPlanAssets = new WeakReference<AssetSystem>(assets);
                s_cachedPlanGen = contentGen;
                s_cachedEligibleSet = filteredNames;
                s_cachedPlan = plan;
            }
            return plan.CreateModeView(atlasMode);
        }
        finally
        {
            // Only drop managed references — never synchronously Dispose() images handed to CreateFromImagesKept
            // while Godot's separate render thread (thread_model=2) may still hold Ref<Image> during upload.
            candidates.Clear();
            ownedCacheImages.Clear();
        }
    }

    private static bool TryPickTileTarget(Candidate c, bool has512Group, bool has1024Group, out int targetW, out int targetH)
    {
        targetW = 0;
        targetH = 0;
        if (!c.AllowTiling)
            return false;
        TexSpec a = c.AlbedoSpec;
        int w = a.Width, h = a.Height;
        if (!a.HasMipmaps || !WorldMegaBatch.IsPow2(w) || !WorldMegaBatch.IsPow2(h) || WorldMegaBatch.CompressedBlockBytes(a.Format) == 0)
            return false;
        if (c.NormalSpec is { } ns && (ns.Width != w || ns.Height != h || !ns.HasMipmaps || WorldMegaBatch.CompressedBlockBytes(ns.Format) == 0))
            return false;
        if (c.GlowSpec is { } gws && (gws.Width != w || gws.Height != h || !gws.HasMipmaps || WorldMegaBatch.CompressedBlockBytes(gws.Format) == 0))
            return false;

        if (w <= 512 && h <= 512 && (w < 512 || h < 512))
        {
            int factor512 = (512 / w) * (512 / h);
            if (has512Group && factor512 <= 16)
            {
                targetW = 512; targetH = 512; return true;
            }
            if (w <= 256 && h <= 256 && (w < 256 || h < 256) && (256 / w) * (256 / h) <= 8)
            {
                targetW = 256; targetH = 256; return true;
            }
            if (factor512 <= 4)
            {
                targetW = 512; targetH = 512; return true;
            }
        }
        else if (w <= 1024 && h <= 1024 && (w == 1024 || h == 1024) && (w < 1024 || h < 1024))
        {
            int factor1024 = (1024 / w) * (1024 / h);
            if ((has1024Group && factor1024 <= 8) || factor1024 <= 4)
            {
                targetW = 1024; targetH = 1024; return true;
            }
        }
        return false;
    }

    private static void TileSmallCandidatesToStandardSizes(List<Candidate> candidates)
    {
        Span<int> native512 = stackalloc int[2];
        Span<int> native1024 = stackalloc int[2];
        for (int i = 0; i < candidates.Count; i++)
        {
            Candidate c = candidates[i];
            int mk = c.Masked ? 1 : 0;
            if (c.AlbedoSpec.Width == 512 && c.AlbedoSpec.Height == 512) native512[mk]++;
            else if (c.AlbedoSpec.Width == 1024 && c.AlbedoSpec.Height == 1024) native1024[mk]++;
        }

        Span<int> count256 = stackalloc int[2];
        Span<int> count512 = stackalloc int[2];
        Span<int> count1024 = stackalloc int[2];
        for (int i = 0; i < candidates.Count; i++)
        {
            Candidate c = candidates[i];
            int mk = c.Masked ? 1 : 0;
            if (c.AlbedoSpec.Width == 256 && c.AlbedoSpec.Height == 256 && !(c.AllowTiling && native512[mk] >= 2))
                count256[mk]++;
            else if (c.AlbedoSpec.Width == 512 && c.AlbedoSpec.Height == 512)
                count512[mk]++;
            else if (c.AlbedoSpec.Width == 1024 && c.AlbedoSpec.Height == 1024)
                count1024[mk]++;
            else if (TryPickTileTarget(c, native512[mk] >= 2, native1024[mk] >= 2, out int tw, out _))
            {
                if (tw == 256) count256[mk]++;
                else if (tw == 512) count512[mk]++;
                else if (tw == 1024) count1024[mk]++;
            }
        }
        for (int i = 0; i < candidates.Count; i++)
        {
            Candidate c = candidates[i];
            int mk = c.Masked ? 1 : 0;
            if (!TryPickTileTarget(c, native512[mk] >= 2, native1024[mk] >= 2, out int tw, out int th))
                continue;
            if ((tw == 256 && count256[mk] < 2) || (tw == 512 && count512[mk] < 2) || (tw == 1024 && count1024[mk] < 2))
                continue;
            int origW = c.AlbedoSpec.Width, origH = c.AlbedoSpec.Height;
            Image? tAlb = WorldMegaBatch.TryTileCompressedImage(c.AlbedoImg, tw, th);
            if (tAlb is null) continue;
            Image? tNorm = c.NormalImg is not null ? WorldMegaBatch.TryTileCompressedImage(c.NormalImg, tw, th) : null;
            if (c.NormalImg is not null && tNorm is null) { tAlb.Dispose(); continue; }
            Image? tGlow = c.GlowImg is not null ? WorldMegaBatch.TryTileCompressedImage(c.GlowImg, tw, th) : null;
            if (c.GlowImg is not null && tGlow is null) { tAlb.Dispose(); tNorm?.Dispose(); continue; }

            int dstMips = WorldMegaBatch.ExpectedMipCount(tw, th);
            if (c.AlbedoOwned) c.AlbedoImg.Dispose();
            c.AlbedoImg = tAlb; c.AlbedoOwned = true;
            c.AlbedoSpec = c.AlbedoSpec with { Width = tw, Height = th, MipmapCount = dstMips };
            if (tNorm is not null && c.NormalSpec is { } ns)
            {
                if (c.NormalOwned) c.NormalImg!.Dispose();
                c.NormalImg = tNorm; c.NormalOwned = true;
                c.NormalSpec = ns with { Width = tw, Height = th, MipmapCount = dstMips };
            }
            if (tGlow is not null && c.GlowSpec is { } gws)
            {
                if (c.GlowOwned) c.GlowImg!.Dispose();
                c.GlowImg = tGlow; c.GlowOwned = true;
                c.GlowSpec = gws with { Width = tw, Height = th, MipmapCount = dstMips };
            }
            c.UvScale = new Vector2(c.UvScale.X * (origW / (float)tw), c.UvScale.Y * (origH / (float)th));
        }
    }

    private static void PromoteMixedDxt1(List<Candidate> candidates)
    {
        var hasDxt5 = new HashSet<(int Kind, int W, int H, bool HasMips, int Mips)>();
        for (int i = 0; i < candidates.Count; i++)
        {
            Candidate c = candidates[i];
            if (c.AlbedoSpec.Format == Image.Format.Dxt5)
                hasDxt5.Add((0, c.AlbedoSpec.Width, c.AlbedoSpec.Height, c.AlbedoSpec.HasMipmaps, c.AlbedoSpec.MipmapCount));
            if (c.NormalSpec is { Format: Image.Format.Dxt5 } ns)
                hasDxt5.Add((1, ns.Width, ns.Height, ns.HasMipmaps, ns.MipmapCount));
            if (c.GlowSpec is { Format: Image.Format.Dxt5 } gs)
                hasDxt5.Add((2, gs.Width, gs.Height, gs.HasMipmaps, gs.MipmapCount));
        }
        if (hasDxt5.Count == 0)
            return;

        for (int i = 0; i < candidates.Count; i++)
        {
            Candidate c = candidates[i];
            if (c.AlbedoSpec.Format == Image.Format.Dxt1
                && hasDxt5.Contains((0, c.AlbedoSpec.Width, c.AlbedoSpec.Height, c.AlbedoSpec.HasMipmaps, c.AlbedoSpec.MipmapCount))
                && WorldMegaBatch.TryPromoteDxt1ToDxt5(c.AlbedoImg) is { } pAlb)
            {
                if (c.AlbedoOwned) c.AlbedoImg.Dispose();
                c.AlbedoImg = pAlb;
                c.AlbedoOwned = true;
                c.AlbedoSpec = c.AlbedoSpec with { Format = Image.Format.Dxt5 };
            }
            if (c.NormalSpec is { Format: Image.Format.Dxt1 } ns && c.NormalImg is not null
                && hasDxt5.Contains((1, ns.Width, ns.Height, ns.HasMipmaps, ns.MipmapCount))
                && WorldMegaBatch.TryPromoteDxt1ToDxt5(c.NormalImg) is { } pNorm)
            {
                if (c.NormalOwned) c.NormalImg.Dispose();
                c.NormalImg = pNorm;
                c.NormalOwned = true;
                c.NormalSpec = ns with { Format = Image.Format.Dxt5 };
            }
            if (c.GlowSpec is { Format: Image.Format.Dxt1 } gs && c.GlowImg is not null
                && hasDxt5.Contains((2, gs.Width, gs.Height, gs.HasMipmaps, gs.MipmapCount))
                && WorldMegaBatch.TryPromoteDxt1ToDxt5(c.GlowImg) is { } pGlow)
            {
                if (c.GlowOwned) c.GlowImg.Dispose();
                c.GlowImg = pGlow;
                c.GlowOwned = true;
                c.GlowSpec = gs with { Format = Image.Format.Dxt5 };
            }
        }
    }

    private static int AddUnique(Dictionary<ulong, int> ids, Godot.Collections.Array<Image> list, Texture2D tex, Image img)
    {
        ulong id = tex.GetInstanceId();
        if (ids.TryGetValue(id, out int existing))
            return existing;
        int idx = list.Count;
        list.Add(img);
        ids[id] = idx;
        return idx;
    }

    private static Texture2DArray? BuildArray(Godot.Collections.Array<Image> layers)
    {
        var arr = new Texture2DArray();
        return arr.CreateFromImagesKept(layers) == Error.Ok ? arr : null;
    }
}
