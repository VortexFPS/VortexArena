using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Materials;

namespace VortexArena.Game.Loaders;

/// <summary>
/// Merges eligible atlas-lightmapped world materials (opaque and alpha-tested) into <see cref="Texture2DArray"/>
/// mega-batches so a map's 30–60+ distinct world textures collapse into ~3–8 shared array materials per PVS cell.
///
/// <para><b>Zero fidelity loss.</b> Every texture keeps its native compressed format (DXT1/DXT5/RGTC) and full
/// mipmap chain bit-for-bit without decompression or downscaling, uses hardware repeat wrapping + anisotropic
/// filtering (zero atlas bleeding), preserves per-surface UV scale (pre-baked into vertex UVs after tangent
/// generation), per-surface normal/gloss/glow maps, <c>dpglossexponentmod</c>/<c>dpglossintensitymod</c>,
/// <c>alpha_cutoff</c>, and both the <see cref="Client.DpDynamicLightBuffer"/> unshaded fast path and the lit
/// shadow-casting fallback.</para>
/// </summary>
public static class WorldMegaBatch
{
    public readonly record struct Slot(
        int BucketId,
        int AlbedoLayer,
        int NormalLayer,
        int GlossLayer,
        int GlowLayer,
        int ReflectMaskLayer,
        Vector2 UvScale,
        float DpGlossExponentMod,
        float DpGlossIntensityMod,
        float GlowScale,
        float AlphaCutoff);

    public sealed class Plan
    {
        public readonly Dictionary<int, Slot> Slots = new();
        public readonly List<ShaderMaterial> BucketMaterials = new();
        /// <summary>Standalone <see cref="Texture2D"/> instance IDs whose pixels were copied into
        /// <see cref="Texture2DArray"/> buckets; callers may evict any that remain unreferenced after build.</summary>
        public readonly HashSet<ulong> AbsorbedTextureIds = new();
        public int BatchedMaterials;
        public int BatchedGlow;
        public int BatchedNormal;
    }

    public readonly record struct StageSlot(
        int BucketId,
        int AlbedoLayer,
        int NormalLayer,
        int GlossLayer,
        int GlowLayer,
        Vector2 UvScale,
        Vector2 TileScale,
        float AlphaCutoff);

    public sealed class StageBucket
    {
        public Texture2DArray AlbedoArr = null!;
        public Texture2DArray? NormalArr;
        public bool NormRg;
        public Texture2DArray? GlossArr;
        public Texture2DArray? GlowArr;
        /// <summary>Every material in the bucket is alpha-tested, at its slot's own <see cref="StageSlot.AlphaCutoff"/>.</summary>
        public bool Masked;
    }

    public sealed class StagePlan
    {
        public readonly Dictionary<int, StageSlot> Slots = new();
        public readonly List<StageBucket> Buckets = new();
        /// <summary>Standalone <see cref="Texture2D"/> instance IDs copied into <see cref="StageBucket"/>
        /// texture arrays; <c>MenuStage</c> evicts unreferenced ones after build to reclaim duplicate VRAM.</summary>
        public readonly HashSet<ulong> AbsorbedTextureIds = new();
        public int BatchedMaterials;
    }

    private readonly record struct TexSpec(int Width, int Height, Image.Format Format, bool HasMipmaps, int MipmapCount);

    private sealed class Candidate
    {
        public int TextureIndex;
        public bool Masked;
        public bool AllowTiling = true;
        public Vector2 UvScale;
        public Vector2 TileScale = Vector2.One;
        public float DpGlossExpMod;
        public float DpGlossIntMod;
        public float GlowScale;
        public float AlphaCutoff;
        public Texture2D AlbedoTex = null!;
        public Image AlbedoImg = null!;
        public bool AlbedoOwned;
        public TexSpec AlbedoSpec;
        public Texture2D? NormalTex;
        public Image? NormalImg;
        public bool NormalOwned;
        public TexSpec? NormalSpec;
        public bool NormRg;
        public Texture2D? GlossTex;
        public Image? GlossImg;
        public bool GlossOwned;
        public TexSpec? GlossSpec;
        public Texture2D? GlowTex;
        public Image? GlowImg;
        public bool GlowOwned;
        public TexSpec? GlowSpec;
        public Texture2D? ReflectMaskTex;
        public Image? ReflectMaskImg;
        public bool ReflectMaskOwned;
        public TexSpec? ReflectMaskSpec;
        public Cubemap? ReflectCube;
        public ulong ReflectCubeId;
    }

    private sealed class Bucket
    {
        public bool Masked;
        public TexSpec AlbedoSpec;
        public TexSpec? NormalSpec;
        public bool NormRg;
        public TexSpec? GlossSpec;
        public TexSpec? GlowSpec;
        public Cubemap? ReflectCube;
        public ulong ReflectCubeId;
        public TexSpec? ReflectMaskSpec;
        public readonly List<Candidate> Members = new();
    }

    private static bool? s_isSoftwareGpu;

    private static bool IsSoftwareGpu()
    {
        if (s_isSoftwareGpu.HasValue)
            return s_isSoftwareGpu.Value;
        string adapter = RenderingServer.GetVideoAdapterName() ?? string.Empty;
        bool sw = adapter.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
               || adapter.Contains("swiftshader", StringComparison.OrdinalIgnoreCase)
               || adapter.Contains("softpipe", StringComparison.OrdinalIgnoreCase);
        s_isSoftwareGpu = sw;
        return sw;
    }

    /// <summary>True on all renderers unless <c>r_world_megabatch</c> is explicitly set to 0. With 3-tier
    /// zero-dlight shaders + <see cref="BspPvsIndexWorld"/>, mega-batching wins on both hardware GPUs and
    /// software rasterizers (fewer draws, lower render-thread CPU, and lower opaque pass time).</summary>
    public static bool Enabled()
    {
        var cv = VortexArena.Game.Menu.MenuState.Cvars;
        if (cv is null || string.IsNullOrWhiteSpace(cv.GetString("r_world_megabatch")))
            return true;
        return cv.GetFloat("r_world_megabatch") != 0f;
    }

    private static readonly bool s_diag = System.Environment.GetEnvironmentVariable("VORTEX_MEGABATCH_DIAG") == "1";

    /// <summary>
    /// Inspect all atlas-lightmapped texture indices in the map and build <see cref="Texture2DArray"/> mega-batches
    /// for every compatible group of 2+ materials. Singleton or incompatible materials stay on individual
    /// <see cref="LightmapShader"/> materials unchanged.
    /// </summary>
    public static Plan? TryBuildPlan(
        BspData bsp,
        AssetSystem assets,
        Texture2D lightmapAtlas,
        Texture2D? deluxeAtlas,
        IEnumerable<int> atlasTextureIndices)
    {
        var candidates = new List<Candidate>();
        var buckets = new List<Bucket>();
        var skipped = s_diag ? new List<string>() : null;

        try
        {
            foreach (int texIdx in atlasTextureIndices)
            {
                string shaderName = (texIdx >= 0 && texIdx < bsp.Textures.Length)
                    ? bsp.Textures[texIdx].ShaderName
                    : string.Empty;

                ShaderDef? def = assets.GetShader(shaderName);
                // Exclude custom DarkPlaces stage shaders (animated/scrolling/water/terrain-blended) and polygon-offset decals.
                if (def is not null)
                {
                    if (def.PolygonOffset)
                    {
                        skipped?.Add($"tex#{texIdx} '{shaderName}' -> PolygonOffset");
                        continue;
                    }
                    // The batches cull back faces; a two-sided grate keeps its own (cull_disabled) material.
                    if (def.Cull == CullMode.None)
                    {
                        skipped?.Add($"tex#{texIdx} '{shaderName}' -> TwoSided");
                        continue;
                    }
                    if (assets.DarkPlacesRules && DpSurfaceShader.UsesLightmappedDpShader(def))
                    {
                        skipped?.Add($"tex#{texIdx} '{shaderName}' -> DpSurfaceShader");
                        continue;
                    }
                }

                AssetSystem.LightmapDiffuse diffuse = assets.ResolveLightmapDiffuse(shaderName);
                // Keep translucent glass on LightmapShader. Reflection-cubemap surfaces mega-batch by cubemap id.
                if (diffuse.Translucent || diffuse.Texture is null)
                {
                    skipped?.Add($"tex#{texIdx} '{shaderName}' -> {(diffuse.Translucent ? "Translucent" : "NullTex")}");
                    continue;
                }

                if (!TryReadImage(assets, diffuse.Texture, out Image? albedoImg, out TexSpec albedoSpec, out bool albedoOwned))
                    continue;

                Image? normImg = null; TexSpec? normSpec = null; bool normRg = false; bool normOwned = false;
                if (diffuse.Normal is not null)
                {
                    if (!TryReadImage(assets, diffuse.Normal, out normImg, out TexSpec ns, out normOwned))
                    {
                        if (albedoOwned) albedoImg!.Dispose();
                        continue;
                    }
                    normSpec = ns;
                    normRg = AssetSystem.IsRgTexture(diffuse.Normal);
                }

                Image? glossImg = null; TexSpec? glossSpec = null; bool glossOwned = false;
                if (diffuse.Gloss is not null)
                {
                    if (!TryReadImage(assets, diffuse.Gloss, out glossImg, out TexSpec gs, out glossOwned))
                    {
                        if (albedoOwned) albedoImg!.Dispose();
                        if (normOwned) normImg?.Dispose();
                        continue;
                    }
                    glossSpec = gs;
                }

                Image? glowImg = null; TexSpec? glowSpec = null; bool glowOwned = false;
                if (diffuse.Glow is not null)
                {
                    if (!TryReadImage(assets, diffuse.Glow, out glowImg, out TexSpec gws, out glowOwned))
                    {
                        if (albedoOwned) albedoImg!.Dispose();
                        if (normOwned) normImg?.Dispose();
                        if (glossOwned) glossImg?.Dispose();
                        continue;
                    }
                    glowSpec = gws;
                }

                Image? reflectMaskImg = null; TexSpec? reflectMaskSpec = null; bool reflectMaskOwned = false;
                Cubemap? reflectCube = null; ulong reflectCubeId = 0;
                if (diffuse.ReflectMask is not null && diffuse.ReflectCube is not null)
                {
                    if (!TryReadImage(assets, diffuse.ReflectMask, out reflectMaskImg, out TexSpec rms, out reflectMaskOwned))
                    {
                        if (albedoOwned) albedoImg!.Dispose();
                        if (normOwned) normImg?.Dispose();
                        if (glossOwned) glossImg?.Dispose();
                        if (glowOwned) glowImg?.Dispose();
                        continue;
                    }
                    reflectMaskSpec = rms;
                    reflectCube = diffuse.ReflectCube;
                    reflectCubeId = reflectCube.GetInstanceId();
                }

                float expMod = 1.0f, intMod = 1.0f;
                if (assets.DarkPlacesRules && def is not null)
                {
                    if (def.Dp.GlossExponentMod is { } e) expMod = e;
                    if (def.Dp.GlossIntensityMod is { } im) intMod = im;
                }

                var cand = new Candidate
                {
                    TextureIndex = texIdx,
                    Masked = diffuse.AlphaCutoff > 0f,
                    AllowTiling = !HasClampedStage(def),
                    UvScale = diffuse.UvScale,
                    DpGlossExpMod = expMod,
                    DpGlossIntMod = intMod,
                    GlowScale = 1.0f,
                    AlphaCutoff = diffuse.AlphaCutoff,
                    AlbedoTex = diffuse.Texture,
                    AlbedoImg = albedoImg!,
                    AlbedoOwned = albedoOwned,
                    AlbedoSpec = albedoSpec,
                    NormalTex = diffuse.Normal,
                    NormalImg = normImg,
                    NormalOwned = normOwned,
                    NormalSpec = normSpec,
                    NormRg = normRg,
                    GlossTex = diffuse.Gloss,
                    GlossImg = glossImg,
                    GlossOwned = glossOwned,
                    GlossSpec = glossSpec,
                    GlowTex = diffuse.Glow,
                    GlowImg = glowImg,
                    GlowOwned = glowOwned,
                    GlowSpec = glowSpec,
                    ReflectMaskTex = reflectCube is not null ? diffuse.ReflectMask : null,
                    ReflectMaskImg = reflectMaskImg,
                    ReflectMaskOwned = reflectMaskOwned,
                    ReflectMaskSpec = reflectMaskSpec,
                    ReflectCube = reflectCube,
                    ReflectCubeId = reflectCubeId,
                };
                candidates.Add(cand);
            }

            // Lossless power-of-two compressed block tiling: merges small/rectangular repeating textures
            // (e.g. 128x512, 256x512, 256x256, 128x128 -> 512x512; 1024x256, 1024x512, 256x1024 -> 1024x1024)
            // into standard square Texture2DArray buckets via verbatim 4x4 BC block memcpy + exact UV scaling,
            // collapsing 10-17 opaque world streams down to ~2-4 with 0 compression loss and identical repeat/mip behavior.
            TileSmallCandidatesToStandardSizes(candidates);

            // Lossless BC1->BC3 promotion for mixed Dxt1+Dxt5 dimension groups: merges e.g. 512x512 Dxt1
            // normal/albedo maps with 512x512 Dxt5 maps in the same Texture2DArray with 0 bit loss while
            // leaving pure-Dxt1 groups untouched (zero extra VRAM where all members are already Dxt1).
            PromoteMixedDxt1Candidates(candidates);

            for (int ci = 0; ci < candidates.Count; ci++)
            {
                Candidate cand = candidates[ci];
                // Greedy compatibility match: materials without a companion texture join any compatible bucket
                // (their vertex layer index is -1 / flag bit 0 so the shader skips sampling that companion array).
                // Non-reflective materials (ReflectCubeId == 0) can share a reflective bucket with zero cost because
                // their MegaHasReflect bit is clear; two reflective materials only share if they use the same cubemap.
                Bucket? matched = null;
                for (int b = 0; b < buckets.Count; b++)
                {
                    Bucket bk = buckets[b];
                    if (bk.Masked != cand.Masked || bk.AlbedoSpec != cand.AlbedoSpec)
                        continue;
                    if (cand.ReflectCubeId != 0 && bk.ReflectCubeId != 0 && bk.ReflectCubeId != cand.ReflectCubeId)
                        continue;
                    if (cand.NormalSpec is { } ns2 && bk.NormalSpec is { } bns && (ns2 != bns || cand.NormRg != bk.NormRg))
                        continue;
                    if (cand.GlossSpec is { } gs2 && bk.GlossSpec is { } bgs && gs2 != bgs)
                        continue;
                    if (cand.GlowSpec is { } gws2 && bk.GlowSpec is { } bgws && gws2 != bgws)
                        continue;
                    if (cand.ReflectMaskSpec is { } rms2 && bk.ReflectMaskSpec is { } brms && rms2 != brms)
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
                        NormRg = cand.NormRg,
                        GlossSpec = cand.GlossSpec,
                        GlowSpec = cand.GlowSpec,
                        ReflectCube = cand.ReflectCube,
                        ReflectCubeId = cand.ReflectCubeId,
                        ReflectMaskSpec = cand.ReflectMaskSpec,
                    };
                    buckets.Add(matched);
                }
                else
                {
                    if (matched.NormalSpec is null && cand.NormalSpec is not null)
                    {
                        matched.NormalSpec = cand.NormalSpec;
                        matched.NormRg = cand.NormRg;
                    }
                    if (matched.GlossSpec is null && cand.GlossSpec is not null)
                        matched.GlossSpec = cand.GlossSpec;
                    if (matched.GlowSpec is null && cand.GlowSpec is not null)
                        matched.GlowSpec = cand.GlowSpec;
                    if (matched.ReflectCubeId == 0 && cand.ReflectCubeId != 0)
                    {
                        matched.ReflectCube = cand.ReflectCube;
                        matched.ReflectCubeId = cand.ReflectCubeId;
                    }
                    if (matched.ReflectMaskSpec is null && cand.ReflectMaskSpec is not null)
                        matched.ReflectMaskSpec = cand.ReflectMaskSpec;
                }
                matched.Members.Add(cand);
            }

            var plan = new Plan();
            var eligible = new List<(Bucket Bk,
                Godot.Collections.Array<Image> Albedo,
                Godot.Collections.Array<Image> Norm,
                Godot.Collections.Array<Image> Gloss,
                Godot.Collections.Array<Image> Glow,
                Godot.Collections.Array<Image> ReflectMask,
                List<(Candidate Cand, int A, int N, int G, int Gw, int Rm)> MemberSlots)>(buckets.Count);
            var arrayUploads = new List<(int BucketIdx, int Kind, Godot.Collections.Array<Image> Layers)>(buckets.Count * 4);

            for (int b = 0; b < buckets.Count; b++)
            {
                Bucket bk = buckets[b];
                if (s_diag)
                {
                    string firstName = bk.Members.Count > 0 && bk.Members[0].TextureIndex >= 0 && bk.Members[0].TextureIndex < bsp.Textures.Length
                        ? bsp.Textures[bk.Members[0].TextureIndex].ShaderName : "?";
                    GD.Print($"[MegaBatchDiag] bucket#{b} count={bk.Members.Count} masked={bk.Masked} " +
                             $"alb={bk.AlbedoSpec.Width}x{bk.AlbedoSpec.Height}/{bk.AlbedoSpec.Format}/m{bk.AlbedoSpec.MipmapCount} " +
                             $"norm={(bk.NormalSpec is { } ns ? $"{ns.Width}x{ns.Height}/{ns.Format}/rg={bk.NormRg}" : "none")} " +
                             $"gloss={(bk.GlossSpec is { } gs ? $"{gs.Width}x{gs.Height}/{gs.Format}" : "none")} " +
                             $"glow={(bk.GlowSpec is { } gws ? $"{gws.Width}x{gws.Height}/{gws.Format}" : "none")} " +
                             $"refl={(bk.ReflectMaskSpec is { } rms ? $"{rms.Width}x{rms.Height}/{rms.Format}" : "none")} first='{firstName}'");
                }
                // Only mega-batch when at least 2 distinct materials share the array.
                if (bk.Members.Count < 2)
                    continue;

                var albedoList = new Godot.Collections.Array<Image>();
                var albedoIds = new Dictionary<ulong, int>();
                var normList = new Godot.Collections.Array<Image>();
                var normIds = new Dictionary<ulong, int>();
                var glossList = new Godot.Collections.Array<Image>();
                var glossIds = new Dictionary<ulong, int>();
                var glowList = new Godot.Collections.Array<Image>();
                var glowIds = new Dictionary<ulong, int>();
                var reflectMaskList = new Godot.Collections.Array<Image>();
                var reflectMaskIds = new Dictionary<ulong, int>();

                var memberSlots = new List<(Candidate Cand, int A, int N, int G, int Gw, int Rm)>(bk.Members.Count);
                foreach (Candidate c in bk.Members)
                {
                    int aIdx = AddUnique(albedoIds, albedoList, c.AlbedoTex, c.AlbedoImg);
                    int nIdx = c.NormalTex is not null && c.NormalImg is not null
                        ? AddUnique(normIds, normList, c.NormalTex, c.NormalImg) : -1;
                    int gIdx = c.GlossTex is not null && c.GlossImg is not null
                        ? AddUnique(glossIds, glossList, c.GlossTex, c.GlossImg) : -1;
                    int gwIdx = c.GlowTex is not null && c.GlowImg is not null
                        ? AddUnique(glowIds, glowList, c.GlowTex, c.GlowImg) : -1;
                    int rmIdx = c.ReflectMaskTex is not null && c.ReflectMaskImg is not null
                        ? AddUnique(reflectMaskIds, reflectMaskList, c.ReflectMaskTex, c.ReflectMaskImg) : -1;
                    memberSlots.Add((c, aIdx, nIdx, gIdx, gwIdx, rmIdx));
                }

                int eIdx = eligible.Count;
                eligible.Add((bk, albedoList, normList, glossList, glowList, reflectMaskList, memberSlots));
                arrayUploads.Add((eIdx, 0, albedoList));
                if (normList.Count > 0) arrayUploads.Add((eIdx, 1, normList));
                if (glossList.Count > 0) arrayUploads.Add((eIdx, 2, glossList));
                if (glowList.Count > 0) arrayUploads.Add((eIdx, 3, glowList));
                if (reflectMaskList.Count > 0) arrayUploads.Add((eIdx, 4, reflectMaskList));
            }

            if (s_diag && skipped is { Count: > 0 })
            {
                foreach (string s in skipped)
                    GD.Print($"[MegaBatchDiag] skip {s}");
            }

            if (eligible.Count == 0)
                return null;

            // Upload Texture2DArrays with 2 concurrent transfer workers (matching AssetSystem._loadUploadGate)
            // so RenderingServer's transfer threads overlap without saturating the render thread.
            var uploaded = new Texture2DArray?[eligible.Count, 5];
            if (arrayUploads.Count >= 2 && assets.SupportsParallelTextureUploads)
            {
                System.Threading.Tasks.Parallel.For(0, arrayUploads.Count,
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 2 },
                    u =>
                    {
                        var job = arrayUploads[u];
                        uploaded[job.BucketIdx, job.Kind] = BuildArray(job.Layers);
                    });
            }
            else
            {
                for (int u = 0; u < arrayUploads.Count; u++)
                {
                    var job = arrayUploads[u];
                    uploaded[job.BucketIdx, job.Kind] = BuildArray(job.Layers);
                }
            }

            for (int e = 0; e < eligible.Count; e++)
            {
                var (bk, _, normList, glossList, glowList, reflectMaskList, memberSlots) = eligible[e];
                Texture2DArray? albedoArr = uploaded[e, 0];
                if (albedoArr is null)
                    continue;
                Texture2DArray? normArr = uploaded[e, 1];
                if (normList.Count > 0 && normArr is null)
                    continue;
                Texture2DArray? glossArr = uploaded[e, 2];
                if (glossList.Count > 0 && glossArr is null)
                    continue;
                Texture2DArray? glowArr = uploaded[e, 3];
                if (glowList.Count > 0 && glowArr is null)
                    continue;
                Texture2DArray? reflectMaskArr = uploaded[e, 4];
                if (reflectMaskList.Count > 0 && reflectMaskArr is null)
                    continue;

                int bucketId = plan.BucketMaterials.Count;
                ShaderMaterial mat = MakeMegaMaterial(
                    albedoArr, lightmapAtlas, deluxeAtlas,
                    normArr, bk.NormRg, glossArr, glowArr,
                    reflectMaskArr, bk.ReflectCube, bk.Masked);
                plan.BucketMaterials.Add(mat);

                foreach (var (c, aIdx, nIdx, gIdx, gwIdx, rmIdx) in memberSlots)
                {
                    plan.Slots[c.TextureIndex] = new Slot(
                        bucketId, aIdx, nIdx, gIdx, gwIdx, rmIdx,
                        c.UvScale, c.DpGlossExpMod, c.DpGlossIntMod, c.GlowScale, c.AlphaCutoff);
                    plan.AbsorbedTextureIds.Add(c.AlbedoTex.GetInstanceId());
                    if (c.NormalTex is not null) plan.AbsorbedTextureIds.Add(c.NormalTex.GetInstanceId());
                    if (c.GlossTex is not null) plan.AbsorbedTextureIds.Add(c.GlossTex.GetInstanceId());
                    if (c.GlowTex is not null) plan.AbsorbedTextureIds.Add(c.GlowTex.GetInstanceId());
                    if (c.ReflectMaskTex is not null) plan.AbsorbedTextureIds.Add(c.ReflectMaskTex.GetInstanceId());
                    plan.BatchedMaterials++;
                    if (nIdx >= 0) plan.BatchedNormal++;
                    if (gwIdx >= 0) plan.BatchedGlow++;
                }
            }

            return plan.BucketMaterials.Count > 0 ? plan : null;
        }
        finally
        {
            // Drop managed references without synchronous Image.Dispose() — tiled/promoted images were
            // handed to CreateFromImagesKept and may still be retained by the separate render thread.
            candidates.Clear();
        }
    }

    /// <summary>
    /// OFF-THREAD-SAFE: pack relit menu-stage world materials (<see cref="Menu.Stage.MenuStage"/>) into lossless
    /// <see cref="Texture2DArray"/> buckets using the same compressed POT block tiling and BC1→BC3 promotion as
    /// <see cref="TryBuildPlan"/>, preserving exact <see cref="StageSlot.TileScale"/> so screen-derivative normal
    /// mapping stays bit-exact.
    /// </summary>
    public static StagePlan? TryBuildStagePlan(
        BspData bsp,
        AssetSystem assets,
        IEnumerable<int> atlasTextureIndices)
    {
        var candidates = new List<Candidate>();
        var buckets = new List<Bucket>();

        try
        {
            foreach (int texIdx in atlasTextureIndices)
            {
                string shaderName = (texIdx >= 0 && texIdx < bsp.Textures.Length)
                    ? bsp.Textures[texIdx].ShaderName
                    : string.Empty;

                ShaderDef? def = assets.GetShader(shaderName);
                if (def is not null && (def.PolygonOffset || (assets.DarkPlacesRules && DpSurfaceShader.UsesLightmappedDpShader(def))))
                    continue;

                AssetSystem.LightmapDiffuse diffuse = assets.ResolveLightmapDiffuse(shaderName);
                if (diffuse.Translucent || diffuse.Texture is null)
                    continue;
                // The batches cull back faces; a two-sided grate is drawn on its own.
                if (diffuse.AlphaCutoff > 0f && def?.Cull == CullMode.None)
                    continue;

                if (!TryReadImage(assets, diffuse.Texture, out Image? albedoImg, out TexSpec albedoSpec, out bool albedoOwned))
                    continue;

                Image? normImg = null; TexSpec? normSpec = null; bool normRg = false; bool normOwned = false;
                if (diffuse.Normal is not null)
                {
                    if (!TryReadImage(assets, diffuse.Normal, out normImg, out TexSpec ns, out normOwned))
                    {
                        if (albedoOwned) albedoImg!.Dispose();
                        continue;
                    }
                    normSpec = ns;
                    normRg = AssetSystem.IsRgTexture(diffuse.Normal);
                }

                Image? glossImg = null; TexSpec? glossSpec = null; bool glossOwned = false;
                if (diffuse.Gloss is not null)
                {
                    if (!TryReadImage(assets, diffuse.Gloss, out glossImg, out TexSpec gs, out glossOwned))
                    {
                        if (albedoOwned) albedoImg!.Dispose();
                        if (normOwned) normImg?.Dispose();
                        continue;
                    }
                    glossSpec = gs;
                }

                Image? glowImg = null; TexSpec? glowSpec = null; bool glowOwned = false;
                if (diffuse.Glow is not null)
                {
                    if (!TryReadImage(assets, diffuse.Glow, out glowImg, out TexSpec gws, out glowOwned))
                    {
                        if (albedoOwned) albedoImg!.Dispose();
                        if (normOwned) normImg?.Dispose();
                        if (glossOwned) glossImg?.Dispose();
                        continue;
                    }
                    glowSpec = gws;
                }

                Vector2 uvScale = diffuse.UvScale.X != 0f && diffuse.UvScale.Y != 0f ? diffuse.UvScale : Vector2.One;
                candidates.Add(new Candidate
                {
                    TextureIndex = texIdx,
                    Masked = diffuse.AlphaCutoff > 0f,
                    AlphaCutoff = diffuse.AlphaCutoff,
                    AllowTiling = !HasClampedStage(def),
                    UvScale = uvScale,
                    AlbedoTex = diffuse.Texture,
                    AlbedoImg = albedoImg!,
                    AlbedoOwned = albedoOwned,
                    AlbedoSpec = albedoSpec,
                    NormalTex = diffuse.Normal,
                    NormalImg = normImg,
                    NormalOwned = normOwned,
                    NormalSpec = normSpec,
                    NormRg = normRg,
                    GlossTex = diffuse.Gloss,
                    GlossImg = glossImg,
                    GlossOwned = glossOwned,
                    GlossSpec = glossSpec,
                    GlowTex = diffuse.Glow,
                    GlowImg = glowImg,
                    GlowOwned = glowOwned,
                    GlowSpec = glowSpec,
                });
            }

            if (candidates.Count < 2)
                return null;

            TileSmallCandidatesToStandardSizes(candidates);
            PromoteMixedDxt1Candidates(candidates);

            for (int ci = 0; ci < candidates.Count; ci++)
            {
                Candidate cand = candidates[ci];
                Bucket? matched = null;
                for (int b = 0; b < buckets.Count; b++)
                {
                    Bucket bk = buckets[b];
                    if (bk.Masked != cand.Masked || bk.AlbedoSpec != cand.AlbedoSpec)
                        continue;
                    if (cand.NormalSpec is { } ns2 && bk.NormalSpec is { } bns && (ns2 != bns || cand.NormRg != bk.NormRg))
                        continue;
                    if (cand.GlossSpec is { } gs2 && bk.GlossSpec is { } bgs && gs2 != bgs)
                        continue;
                    if (cand.GlowSpec is { } gws2 && bk.GlowSpec is { } bgws && gws2 != bgws)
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
                        NormRg = cand.NormRg,
                        GlossSpec = cand.GlossSpec,
                        GlowSpec = cand.GlowSpec,
                    };
                    buckets.Add(matched);
                }
                else
                {
                    if (matched.NormalSpec is null && cand.NormalSpec is not null)
                    {
                        matched.NormalSpec = cand.NormalSpec;
                        matched.NormRg = cand.NormRg;
                    }
                    if (matched.GlossSpec is null && cand.GlossSpec is not null)
                        matched.GlossSpec = cand.GlossSpec;
                    if (matched.GlowSpec is null && cand.GlowSpec is not null)
                        matched.GlowSpec = cand.GlowSpec;
                }
                matched.Members.Add(cand);
            }

            var plan = new StagePlan();
            var eligible = new List<(Bucket Bk,
                Godot.Collections.Array<Image> Albedo,
                Godot.Collections.Array<Image> Norm,
                Godot.Collections.Array<Image> Gloss,
                Godot.Collections.Array<Image> Glow,
                List<(Candidate Cand, int A, int N, int G, int Gw)> MemberSlots)>(buckets.Count);
            var arrayUploads = new List<(int BucketIdx, int Kind, Godot.Collections.Array<Image> Layers)>(buckets.Count * 4);

            for (int b = 0; b < buckets.Count; b++)
            {
                Bucket bk = buckets[b];
                if (bk.Members.Count < 2)
                    continue;
                var albedoList = new Godot.Collections.Array<Image>();
                var albedoIds = new Dictionary<ulong, int>();
                var normList = new Godot.Collections.Array<Image>();
                var normIds = new Dictionary<ulong, int>();
                var glossList = new Godot.Collections.Array<Image>();
                var glossIds = new Dictionary<ulong, int>();
                var glowList = new Godot.Collections.Array<Image>();
                var glowIds = new Dictionary<ulong, int>();

                var memberSlots = new List<(Candidate Cand, int A, int N, int G, int Gw)>(bk.Members.Count);
                foreach (Candidate c in bk.Members)
                {
                    int aIdx = AddUnique(albedoIds, albedoList, c.AlbedoTex, c.AlbedoImg);
                    int nIdx = c.NormalTex is not null && c.NormalImg is not null ? AddUnique(normIds, normList, c.NormalTex, c.NormalImg) : -1;
                    int gIdx = c.GlossTex is not null && c.GlossImg is not null ? AddUnique(glossIds, glossList, c.GlossTex, c.GlossImg) : -1;
                    int gwIdx = c.GlowTex is not null && c.GlowImg is not null ? AddUnique(glowIds, glowList, c.GlowTex, c.GlowImg) : -1;
                    memberSlots.Add((c, aIdx, nIdx, gIdx, gwIdx));
                }

                int eIdx = eligible.Count;
                eligible.Add((bk, albedoList, normList, glossList, glowList, memberSlots));
                arrayUploads.Add((eIdx, 0, albedoList));
                if (normList.Count > 0) arrayUploads.Add((eIdx, 1, normList));
                if (glossList.Count > 0) arrayUploads.Add((eIdx, 2, glossList));
                if (glowList.Count > 0) arrayUploads.Add((eIdx, 3, glowList));
            }

            if (eligible.Count == 0)
                return null;

            var uploaded = new Texture2DArray?[eligible.Count, 4];
            if (arrayUploads.Count >= 2 && assets.SupportsParallelTextureUploads)
            {
                System.Threading.Tasks.Parallel.For(0, arrayUploads.Count,
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 2 },
                    u =>
                    {
                        var job = arrayUploads[u];
                        uploaded[job.BucketIdx, job.Kind] = BuildArray(job.Layers);
                    });
            }
            else
            {
                for (int u = 0; u < arrayUploads.Count; u++)
                {
                    var job = arrayUploads[u];
                    uploaded[job.BucketIdx, job.Kind] = BuildArray(job.Layers);
                }
            }

            for (int e = 0; e < eligible.Count; e++)
            {
                var (bk, _, normList, glossList, glowList, memberSlots) = eligible[e];
                Texture2DArray? albedoArr = uploaded[e, 0];
                if (albedoArr is null) continue;
                Texture2DArray? normArr = uploaded[e, 1];
                if (normList.Count > 0 && normArr is null) continue;
                Texture2DArray? glossArr = uploaded[e, 2];
                if (glossList.Count > 0 && glossArr is null) continue;
                Texture2DArray? glowArr = uploaded[e, 3];
                if (glowList.Count > 0 && glowArr is null) continue;

                int bucketId = plan.Buckets.Count;
                plan.Buckets.Add(new StageBucket
                {
                    AlbedoArr = albedoArr,
                    NormalArr = normArr,
                    NormRg = bk.NormRg,
                    GlossArr = glossArr,
                    GlowArr = glowArr,
                    Masked = bk.Masked,
                });

                foreach (var (c, aIdx, nIdx, gIdx, gwIdx) in memberSlots)
                {
                    plan.Slots[c.TextureIndex] = new StageSlot(bucketId, aIdx, nIdx, gIdx, gwIdx, c.UvScale, c.TileScale, c.AlphaCutoff);
                    plan.AbsorbedTextureIds.Add(c.AlbedoTex.GetInstanceId());
                    if (c.NormalTex is not null) plan.AbsorbedTextureIds.Add(c.NormalTex.GetInstanceId());
                    if (c.GlossTex is not null) plan.AbsorbedTextureIds.Add(c.GlossTex.GetInstanceId());
                    if (c.GlowTex is not null) plan.AbsorbedTextureIds.Add(c.GlowTex.GetInstanceId());
                    plan.BatchedMaterials++;
                }
            }

            return plan.Buckets.Count > 0 ? plan : null;
        }
        finally
        {
            // Drop managed references without synchronous Image.Dispose() under thread_model=2.
            candidates.Clear();
        }
    }

    internal static bool IsPow2(int v) => v > 0 && (v & (v - 1)) == 0;

    internal static int CompressedBlockBytes(Image.Format fmt) => fmt switch
    {
        Image.Format.Dxt1 => 8,
        Image.Format.Dxt5 => 16,
        Image.Format.RgtcR => 8,
        Image.Format.RgtcRg => 16,
        Image.Format.BptcRgba => 16,
        _ => 0,
    };

    internal static int ExpectedMipCount(int w, int h)
    {
        int m = 0;
        int cw = w, ch = h;
        while (cw > 1 || ch > 1)
        {
            cw = Math.Max(1, cw >> 1);
            ch = Math.Max(1, ch >> 1);
            m++;
        }
        return m;
    }

    /// <summary>
    /// Losslessly tiles a power-of-two block-compressed mipmapped repeating texture from <c>(srcW, srcH)</c>
    /// up to <c>(targetW, targetH)</c> by verbatim 4×4 BC block replication across every mip level.
    /// Returns <c>null</c> if the format, mip chain, or byte layout is unsupported or non-standard.
    /// </summary>
    internal static Image? TryTileCompressedImage(Image src, int targetW, int targetH)
    {
        int blockBytes = CompressedBlockBytes(src.GetFormat());
        if (blockBytes == 0 || !src.HasMipmaps())
            return null;

        int srcW = src.GetWidth(), srcH = src.GetHeight();
        if (!IsPow2(srcW) || !IsPow2(srcH) || !IsPow2(targetW) || !IsPow2(targetH))
            return null;
        if (srcW > targetW || srcH > targetH || (srcW == targetW && srcH == targetH))
            return null;

        int srcMipTail = ExpectedMipCount(srcW, srcH);
        if (src.GetMipmapCount() != srcMipTail)
            return null;

        byte[] raw = src.GetData();
        int srcLevels = srcMipTail + 1;
        Span<int> srcOff = stackalloc int[srcLevels];
        Span<int> srcBx = stackalloc int[srcLevels];
        Span<int> srcBy = stackalloc int[srcLevels];
        int offset = 0;
        for (int m = 0; m < srcLevels; m++)
        {
            int mw = Math.Max(1, srcW >> m);
            int mh = Math.Max(1, srcH >> m);
            int bx = (mw + 3) >> 2;
            int by = (mh + 3) >> 2;
            srcOff[m] = offset;
            srcBx[m] = bx;
            srcBy[m] = by;
            offset += bx * by * blockBytes;
        }
        if (offset != raw.Length)
            return null;

        int dstMipTail = ExpectedMipCount(targetW, targetH);
        int dstLevels = dstMipTail + 1;
        int dstTotal = 0;
        for (int m = 0; m < dstLevels; m++)
        {
            int mw = Math.Max(1, targetW >> m);
            int mh = Math.Max(1, targetH >> m);
            dstTotal += ((mw + 3) >> 2) * ((mh + 3) >> 2) * blockBytes;
        }

        byte[] dst = new byte[dstTotal];
        Span<byte> tiledBlock = stackalloc byte[16];
        int dOff = 0;
        for (int m = 0; m < dstLevels; m++)
        {
            int dw = Math.Max(1, targetW >> m);
            int dh = Math.Max(1, targetH >> m);
            int dbx = (dw + 3) >> 2;
            int dby = (dh + 3) >> 2;
            int dRowBytes = dbx * blockBytes;

            int sm = Math.Min(m, srcLevels - 1);
            int smw = Math.Max(1, srcW >> sm);
            int smh = Math.Max(1, srcH >> sm);
            int sbx = srcBx[sm];
            int sby = srcBy[sm];
            int sOff = srcOff[sm];
            int sRowBytes = sbx * blockBytes;

            // At sub-4 source mip dimensions on either axis (e.g. a 64x512 strip reaching 2x16 at mip 5, or
            // 2x2 at the tail) where the tiled destination grows wider or taller, unused texels in each 4x4
            // source BC block (x >= smw or y >= smh) would become real texels if copied verbatim. Replicate the
            // valid (min(4, smw) x min(4, smh)) index pattern periodically inside each source block and tile it.
            if ((smw < 4 && dw > smw) || (smh < 4 && dh > smh))
            {
                int vw = Math.Min(4, smw);
                int vh = Math.Min(4, smh);
                if ((smw < 4 && sbx != 1) || (smh < 4 && sby != 1))
                    return null;
                if ((dbx % sbx) != 0 || (dby % sby) != 0)
                    return null;
                int tilesX = dbx / sbx;
                int tilesY = dby / sby;
                for (int sy = 0; sy < sby; sy++)
                {
                    for (int sx = 0; sx < sbx; sx++)
                    {
                        if (!TryMakePeriodicSub4Block(
                                raw.AsSpan(sOff + (sy * sbx + sx) * blockBytes, blockBytes),
                                src.GetFormat(), vw, vh, tiledBlock[..blockBytes]))
                            return null;
                        for (int ty = 0; ty < tilesY; ty++)
                        {
                            int rowBase = dOff + (ty * sby + sy) * dRowBytes;
                            for (int tx = 0; tx < tilesX; tx++)
                                tiledBlock[..blockBytes].CopyTo(dst.AsSpan(rowBase + (tx * sbx + sx) * blockBytes, blockBytes));
                        }
                    }
                }
            }
            else if (dbx >= sbx && (dbx % sbx) == 0 && dby >= sby && (dby % sby) == 0)
            {
                int tilesX = dbx / sbx;
                int tilesY = dby / sby;
                for (int y = 0; y < sby; y++)
                {
                    int srcRowStart = sOff + y * sRowBytes;
                    int dstRowBase = dOff + y * dRowBytes;
                    for (int tx = 0; tx < tilesX; tx++)
                        Buffer.BlockCopy(raw, srcRowStart, dst, dstRowBase + tx * sRowBytes, sRowBytes);
                }
                int tileStripBytes = sby * dRowBytes;
                for (int ty = 1; ty < tilesY; ty++)
                    Buffer.BlockCopy(dst, dOff, dst, dOff + ty * tileStripBytes, tileStripBytes);
            }
            else
            {
                // Tiny tail mip (<= 4x4 px) where rectangular source hasn't yet collapsed to 1x1 block.
                for (int y = 0; y < dby; y++)
                {
                    int sy = y % sby;
                    for (int x = 0; x < dbx; x++)
                    {
                        int sx = x % sbx;
                        Buffer.BlockCopy(raw, sOff + (sy * sbx + sx) * blockBytes,
                            dst, dOff + (y * dbx + x) * blockBytes, blockBytes);
                    }
                }
            }
            dOff += dby * dRowBytes;
        }

        return Image.CreateFromData(targetW, targetH, true, src.GetFormat(), dst);
    }

    private static bool TryMakePeriodicSub4Block(
        ReadOnlySpan<byte> srcBlock, Image.Format fmt, int validW, int validH, Span<byte> dstBlock)
    {
        static void Replicate2BitIndices(ReadOnlySpan<byte> src8, Span<byte> dst8, int vw, int vh)
        {
            src8[..4].CopyTo(dst8[..4]); // c0, c1 endpoints unchanged
            uint srcBits = (uint)(src8[4] | (src8[5] << 8) | (src8[6] << 16) | (src8[7] << 24));
            uint dstBits = 0u;
            for (int y = 0; y < 4; y++)
            {
                int sy = y % vh;
                for (int x = 0; x < 4; x++)
                {
                    int sx = x % vw;
                    uint idx = (srcBits >> ((sy * 4 + sx) * 2)) & 0x3u;
                    dstBits |= idx << ((y * 4 + x) * 2);
                }
            }
            dst8[4] = (byte)(dstBits & 0xFFu);
            dst8[5] = (byte)((dstBits >> 8) & 0xFFu);
            dst8[6] = (byte)((dstBits >> 16) & 0xFFu);
            dst8[7] = (byte)((dstBits >> 24) & 0xFFu);
        }

        static void Replicate3BitIndices(ReadOnlySpan<byte> src8, Span<byte> dst8, int vw, int vh)
        {
            dst8[0] = src8[0]; // endpoint0 unchanged
            dst8[1] = src8[1]; // endpoint1 unchanged
            ulong srcBits = (ulong)src8[2] | ((ulong)src8[3] << 8) | ((ulong)src8[4] << 16)
                          | ((ulong)src8[5] << 24) | ((ulong)src8[6] << 32) | ((ulong)src8[7] << 40);
            ulong dstBits = 0UL;
            for (int y = 0; y < 4; y++)
            {
                int sy = y % vh;
                for (int x = 0; x < 4; x++)
                {
                    int sx = x % vw;
                    ulong idx = (srcBits >> ((sy * 4 + sx) * 3)) & 0x7UL;
                    dstBits |= idx << ((y * 4 + x) * 3);
                }
            }
            dst8[2] = (byte)(dstBits & 0xFFUL);
            dst8[3] = (byte)((dstBits >> 8) & 0xFFUL);
            dst8[4] = (byte)((dstBits >> 16) & 0xFFUL);
            dst8[5] = (byte)((dstBits >> 24) & 0xFFUL);
            dst8[6] = (byte)((dstBits >> 32) & 0xFFUL);
            dst8[7] = (byte)((dstBits >> 40) & 0xFFUL);
        }

        switch (fmt)
        {
            case Image.Format.Dxt1:
                Replicate2BitIndices(srcBlock, dstBlock, validW, validH);
                return true;
            case Image.Format.Dxt5:
                Replicate3BitIndices(srcBlock[..8], dstBlock[..8], validW, validH);
                Replicate2BitIndices(srcBlock[8..16], dstBlock[8..16], validW, validH);
                return true;
            case Image.Format.RgtcR:
                Replicate3BitIndices(srcBlock, dstBlock, validW, validH);
                return true;
            case Image.Format.RgtcRg:
                Replicate3BitIndices(srcBlock[..8], dstBlock[..8], validW, validH);
                Replicate3BitIndices(srcBlock[8..16], dstBlock[8..16], validW, validH);
                return true;
            default:
                return false;
        }
    }

    internal static bool HasClampedStage(ShaderDef? def)
    {
        if (def is null)
            return false;
        for (int i = 0; i < def.Stages.Count; i++)
        {
            ShaderStage st = def.Stages[i];
            if (st.ClampMap || st.AnimMap is { Clamp: true })
                return true;
        }
        return false;
    }

    private static bool IsTileEligible(Candidate c)
    {
        if (!c.AllowTiling)
            return false;
        TexSpec a = c.AlbedoSpec;
        int w = a.Width, h = a.Height;
        if (!a.HasMipmaps || !IsPow2(w) || !IsPow2(h) || CompressedBlockBytes(a.Format) == 0)
            return false;

        // Every companion channel must share the exact same (w, h), mipmaps, and a supported BC format
        // so one uniform UV scale keeps albedo/normal/gloss/glow/reflectMask in lockstep.
        if (c.NormalSpec is { } ns && (ns.Width != w || ns.Height != h || !ns.HasMipmaps || CompressedBlockBytes(ns.Format) == 0))
            return false;
        if (c.GlossSpec is { } gs && (gs.Width != w || gs.Height != h || !gs.HasMipmaps || CompressedBlockBytes(gs.Format) == 0))
            return false;
        if (c.GlowSpec is { } gws && (gws.Width != w || gws.Height != h || !gws.HasMipmaps || CompressedBlockBytes(gws.Format) == 0))
            return false;
        if (c.ReflectMaskSpec is { } rms && (rms.Width != w || rms.Height != h || !rms.HasMipmaps || CompressedBlockBytes(rms.Format) == 0))
            return false;
        return true;
    }

    private static bool TryPickTileTarget(
        Candidate c, bool has512Group, bool has1024Group, out int targetW, out int targetH)
    {
        targetW = 0;
        targetH = 0;
        if (!IsTileEligible(c))
            return false;

        int w = c.AlbedoSpec.Width, h = c.AlbedoSpec.Height;
        // Prefer collapsing small textures & strips (256x256, 64x512, 512x64, 512x32, 32x512, 256x32,
        // 128x128, 128x256, 256x128) directly into an existing 512x512 group (<= 16x expansion = 170 KB DXT1
        // per layer, 100% lossless via verbatim BC block tiling + exact sub-4 periodic mip replication).
        if (w <= 512 && h <= 512 && (w < 512 || h < 512))
        {
            int factor512 = (512 / w) * (512 / h);
            if (has512Group && factor512 <= 16)
            {
                targetW = 512;
                targetH = 512;
                return true;
            }
            if (w <= 256 && h <= 256 && (w < 256 || h < 256) && (256 / w) * (256 / h) <= 8)
            {
                targetW = 256;
                targetH = 256;
                return true;
            }
            if (factor512 <= 4)
            {
                targetW = 512;
                targetH = 512;
                return true;
            }
        }
        else if (w <= 1024 && h <= 1024 && (w == 1024 || h == 1024) && (w < 1024 || h < 1024))
        {
            int factor1024 = (1024 / w) * (1024 / h);
            if (factor1024 <= (has1024Group ? 8 : 4))
            {
                targetW = 1024;
                targetH = 1024;
                return true;
            }
        }
        return false;
    }

    private static void TileSmallCandidatesToStandardSizes(List<Candidate> candidates)
    {
        // Count existing native square buckets separately for opaque (0) and alpha-masked (1) so strips and
        // 256x256 textures collapse directly into existing 512x512 / 1024x1024 groups without creating
        // standalone tiled singletons.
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
            if (c.AlbedoSpec.Width == 256 && c.AlbedoSpec.Height == 256)
            {
                if (native512[mk] >= 2 && IsTileEligible(c)) count512[mk]++;
                else count256[mk]++;
            }
            else if (c.AlbedoSpec.Width == 512 && c.AlbedoSpec.Height == 512) count512[mk]++;
            else if (c.AlbedoSpec.Width == 1024 && c.AlbedoSpec.Height == 1024) count1024[mk]++;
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
            Image? tAlb = TryTileCompressedImage(c.AlbedoImg, tw, th);
            if (tAlb is null)
                continue;
            Image? tNorm = c.NormalImg is not null ? TryTileCompressedImage(c.NormalImg, tw, th) : null;
            if (c.NormalImg is not null && tNorm is null)
            {
                tAlb.Dispose();
                continue;
            }
            Image? tGloss = c.GlossImg is not null ? TryTileCompressedImage(c.GlossImg, tw, th) : null;
            if (c.GlossImg is not null && tGloss is null)
            {
                tAlb.Dispose(); tNorm?.Dispose();
                continue;
            }
            Image? tGlow = c.GlowImg is not null ? TryTileCompressedImage(c.GlowImg, tw, th) : null;
            if (c.GlowImg is not null && tGlow is null)
            {
                tAlb.Dispose(); tNorm?.Dispose(); tGloss?.Dispose();
                continue;
            }
            Image? tRefl = c.ReflectMaskImg is not null ? TryTileCompressedImage(c.ReflectMaskImg, tw, th) : null;
            if (c.ReflectMaskImg is not null && tRefl is null)
            {
                tAlb.Dispose(); tNorm?.Dispose(); tGloss?.Dispose(); tGlow?.Dispose();
                continue;
            }

            int dstMips = ExpectedMipCount(tw, th);
            if (c.AlbedoOwned) c.AlbedoImg.Dispose();
            c.AlbedoImg = tAlb; c.AlbedoOwned = true;
            c.AlbedoSpec = c.AlbedoSpec with { Width = tw, Height = th, MipmapCount = dstMips };

            if (tNorm is not null && c.NormalSpec is { } ns)
            {
                if (c.NormalOwned) c.NormalImg!.Dispose();
                c.NormalImg = tNorm; c.NormalOwned = true;
                c.NormalSpec = ns with { Width = tw, Height = th, MipmapCount = dstMips };
            }
            if (tGloss is not null && c.GlossSpec is { } gs)
            {
                if (c.GlossOwned) c.GlossImg!.Dispose();
                c.GlossImg = tGloss; c.GlossOwned = true;
                c.GlossSpec = gs with { Width = tw, Height = th, MipmapCount = dstMips };
            }
            if (tGlow is not null && c.GlowSpec is { } gws)
            {
                if (c.GlowOwned) c.GlowImg!.Dispose();
                c.GlowImg = tGlow; c.GlowOwned = true;
                c.GlowSpec = gws with { Width = tw, Height = th, MipmapCount = dstMips };
            }
            if (tRefl is not null && c.ReflectMaskSpec is { } rms)
            {
                if (c.ReflectMaskOwned) c.ReflectMaskImg!.Dispose();
                c.ReflectMaskImg = tRefl; c.ReflectMaskOwned = true;
                c.ReflectMaskSpec = rms with { Width = tw, Height = th, MipmapCount = dstMips };
            }

            c.UvScale = new Vector2(
                c.UvScale.X * (origW / (float)tw),
                c.UvScale.Y * (origH / (float)th));
            c.TileScale = new Vector2(
                c.TileScale.X * (tw / (float)origW),
                c.TileScale.Y * (th / (float)origH));
        }
    }

    /// <summary>
    /// Losslessly transcodes an opaque BC1 (<see cref="Image.Format.Dxt1"/>) image and its full mipmap chain
    /// into BC3 (<see cref="Image.Format.Dxt5"/>) by prepending an opaque 8-byte alpha block
    /// (<c>0xFF, 0xFF, 0, 0, 0, 0, 0, 0</c>) ahead of each verbatim 8-byte BC1 color block.
    /// Returns <c>null</c> if any block uses BC1 3-color-plus-punchthrough mode (<c>c0 &lt; c1</c> with indices 2/3
    /// or <c>c0 == c1</c> with index 3) so the promotion is guaranteed 100% mathematically bit-exact.
    /// </summary>
    internal static Image? TryPromoteDxt1ToDxt5(Image src)
    {
        if (src.GetFormat() != Image.Format.Dxt1)
            return null;
        byte[] raw = src.GetData();
        if (raw.Length == 0 || (raw.Length & 7) != 0)
            return null;

        int blocks = raw.Length >> 3;
        byte[] dst = new byte[blocks << 4];
        for (int b = 0; b < blocks; b++)
        {
            int s = b << 3;
            ushort c0 = (ushort)(raw[s] | (raw[s + 1] << 8));
            ushort c1 = (ushort)(raw[s + 2] | (raw[s + 3] << 8));
            if (c0 <= c1)
            {
                uint idx = (uint)(raw[s + 4] | (raw[s + 5] << 8) | (raw[s + 6] << 16) | (raw[s + 7] << 24));
                if (c0 == c1)
                {
                    if (((idx & (idx >> 1)) & 0x55555555u) != 0u)
                        return null;
                }
                else
                {
                    if ((idx & 0xAAAAAAAAu) != 0u)
                        return null;
                }
            }

            int d = b << 4;
            dst[d] = 0xFF;
            dst[d + 1] = 0xFF;
            // Bytes d+2..d+7 remain 0 (all 16 alpha indices select alpha0 = 255).
            Buffer.BlockCopy(raw, s, dst, d + 8, 8);
        }

        return Image.CreateFromData(src.GetWidth(), src.GetHeight(), src.HasMipmaps(), Image.Format.Dxt5, dst);
    }

    private static void PromoteMixedDxt1Candidates(List<Candidate> candidates)
    {
        // Track (channelKind, width, height, hasMips, mipCount) keys that already have a Dxt5 member.
        var hasDxt5 = new HashSet<(int Kind, int W, int H, bool HasMips, int Mips)>();
        for (int i = 0; i < candidates.Count; i++)
        {
            Candidate c = candidates[i];
            if (c.AlbedoSpec.Format == Image.Format.Dxt5)
                hasDxt5.Add((0, c.AlbedoSpec.Width, c.AlbedoSpec.Height, c.AlbedoSpec.HasMipmaps, c.AlbedoSpec.MipmapCount));
            if (c.NormalSpec is { Format: Image.Format.Dxt5 } ns)
                hasDxt5.Add((1, ns.Width, ns.Height, ns.HasMipmaps, ns.MipmapCount));
            if (c.GlossSpec is { Format: Image.Format.Dxt5 } gs)
                hasDxt5.Add((2, gs.Width, gs.Height, gs.HasMipmaps, gs.MipmapCount));
            if (c.GlowSpec is { Format: Image.Format.Dxt5 } gws)
                hasDxt5.Add((3, gws.Width, gws.Height, gws.HasMipmaps, gws.MipmapCount));
            if (c.ReflectMaskSpec is { Format: Image.Format.Dxt5 } rms)
                hasDxt5.Add((4, rms.Width, rms.Height, rms.HasMipmaps, rms.MipmapCount));
        }
        if (hasDxt5.Count == 0)
            return;

        for (int i = 0; i < candidates.Count; i++)
        {
            Candidate c = candidates[i];
            if (c.AlbedoSpec.Format == Image.Format.Dxt1
                && hasDxt5.Contains((0, c.AlbedoSpec.Width, c.AlbedoSpec.Height, c.AlbedoSpec.HasMipmaps, c.AlbedoSpec.MipmapCount))
                && TryPromoteDxt1ToDxt5(c.AlbedoImg) is { } pAlb)
            {
                if (c.AlbedoOwned) c.AlbedoImg.Dispose();
                c.AlbedoImg = pAlb;
                c.AlbedoOwned = true;
                c.AlbedoSpec = c.AlbedoSpec with { Format = Image.Format.Dxt5 };
            }
            if (c.NormalSpec is { Format: Image.Format.Dxt1 } ns && c.NormalImg is not null
                && hasDxt5.Contains((1, ns.Width, ns.Height, ns.HasMipmaps, ns.MipmapCount))
                && TryPromoteDxt1ToDxt5(c.NormalImg) is { } pNorm)
            {
                if (c.NormalOwned) c.NormalImg.Dispose();
                c.NormalImg = pNorm;
                c.NormalOwned = true;
                c.NormalSpec = ns with { Format = Image.Format.Dxt5 };
            }
            if (c.GlossSpec is { Format: Image.Format.Dxt1 } gs && c.GlossImg is not null
                && hasDxt5.Contains((2, gs.Width, gs.Height, gs.HasMipmaps, gs.MipmapCount))
                && TryPromoteDxt1ToDxt5(c.GlossImg) is { } pGloss)
            {
                if (c.GlossOwned) c.GlossImg.Dispose();
                c.GlossImg = pGloss;
                c.GlossOwned = true;
                c.GlossSpec = gs with { Format = Image.Format.Dxt5 };
            }
            if (c.GlowSpec is { Format: Image.Format.Dxt1 } gws && c.GlowImg is not null
                && hasDxt5.Contains((3, gws.Width, gws.Height, gws.HasMipmaps, gws.MipmapCount))
                && TryPromoteDxt1ToDxt5(c.GlowImg) is { } pGlow)
            {
                if (c.GlowOwned) c.GlowImg.Dispose();
                c.GlowImg = pGlow;
                c.GlowOwned = true;
                c.GlowSpec = gws with { Format = Image.Format.Dxt5 };
            }
            if (c.ReflectMaskSpec is { Format: Image.Format.Dxt1 } rms && c.ReflectMaskImg is not null
                && hasDxt5.Contains((4, rms.Width, rms.Height, rms.HasMipmaps, rms.MipmapCount))
                && TryPromoteDxt1ToDxt5(c.ReflectMaskImg) is { } pRefl)
            {
                if (c.ReflectMaskOwned) c.ReflectMaskImg.Dispose();
                c.ReflectMaskImg = pRefl;
                c.ReflectMaskOwned = true;
                c.ReflectMaskSpec = rms with { Format = Image.Format.Dxt5 };
            }
        }
    }

    private static bool TryReadImage(AssetSystem assets, Texture2D tex, out Image? img, out TexSpec spec, out bool owned)
    {
        if (assets.TryGetMegaBatchImage(tex) is { } cached && !cached.IsEmpty())
        {
            img = cached;
            owned = false;
        }
        else
        {
            img = tex.GetImage();
            // DummyTextureStorage::texture_2d_get returns the texture's stored image.
            // Several materials can read the same normal map, so disposing a readback
            // while tiling one candidate would invalidate every other borrow.
            owned = !assets.UsesDummyTextureStorage;
            if (img is null || img.IsEmpty())
            {
                if (owned) img?.Dispose();
                img = null;
                owned = false;
                spec = default;
                return false;
            }
        }
        int w = img.GetWidth(), h = img.GetHeight();
        if (w <= 0 || h <= 0)
        {
            if (owned) img.Dispose();
            img = null;
            owned = false;
            spec = default;
            return false;
        }
        spec = new TexSpec(w, h, img.GetFormat(), img.HasMipmaps(), img.GetMipmapCount());
        return true;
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

    private static readonly object s_gate = new();
    private static Texture2DArray? s_dummyBlackArr;
    private static Texture2DArray? s_dummyNormalArr;
    private static Shader? s_litOpaque;
    private static Shader? s_litMasked;
    private static Shader? s_litReflectOpaque;
    private static Shader? s_litReflectMasked;
    private static Shader? s_unshadedOpaque;
    private static Shader? s_unshadedMasked;

    internal static bool IsDummyArray(Resource? r)
    {
        if (r is null)
            return false;
        lock (s_gate)
            return ReferenceEquals(r, s_dummyBlackArr) || ReferenceEquals(r, s_dummyNormalArr);
    }

    private static Texture2DArray DummyBlackArray
    {
        get
        {
            lock (s_gate)
            {
                if (s_dummyBlackArr is not null) return s_dummyBlackArr;
                // Do not synchronously Dispose() img after CreateFromImagesKept under thread_model=2.
                Image img = Image.CreateFromData(1, 1, false, Image.Format.Rgba8, new byte[] { 0, 0, 0, 0 });
                var arr = new Texture2DArray();
                arr.CreateFromImagesKept(new Godot.Collections.Array<Image> { img });
                return s_dummyBlackArr = arr;
            }
        }
    }

    private static Texture2DArray DummyNormalArray
    {
        get
        {
            lock (s_gate)
            {
                if (s_dummyNormalArr is not null) return s_dummyNormalArr;
                Image img = Image.CreateFromData(1, 1, false, Image.Format.Rgba8, new byte[] { 128, 128, 255, 255 });
                var arr = new Texture2DArray();
                arr.CreateFromImagesKept(new Godot.Collections.Array<Image> { img });
                return s_dummyNormalArr = arr;
            }
        }
    }

    private static readonly Dictionary<uint, Shader> s_fastShaders = new();
    private static readonly Dictionary<uint, Shader> s_unshadedShaders = new();
    private static readonly HashSet<Shader> s_allMegaShaders = new();

    private const uint MegaHasDeluxe  = 1u << 0;
    private const uint MegaHasNormal  = 1u << 1;
    private const uint MegaNormRg     = 1u << 2;
    private const uint MegaHasGloss   = 1u << 3;
    private const uint MegaHasGlow    = 1u << 4;
    private const uint MegaMasked     = 1u << 5;
    private const uint MegaHasReflect = 1u << 6;

    private static Shader TrackLocked(Shader shader)
    {
        s_allMegaShaders.Add(shader);
        return shader;
    }

    public static Shader LitShader
    {
        get { lock (s_gate) return s_litOpaque ??= TrackLocked(new Shader { Code = FinalLit(LitOpaqueCode) }); }
    }

    public static Shader LitMaskedShader
    {
        get { lock (s_gate) return s_litMasked ??= TrackLocked(new Shader { Code = FinalLit(LitCode) }); }
    }

    public static Shader LitReflectShader
    {
        get { lock (s_gate) return s_litReflectOpaque ??= TrackLocked(new Shader { Code = FinalLit(LitReflectOpaqueCode) }); }
    }

    public static Shader LitMaskedReflectShader
    {
        get { lock (s_gate) return s_litReflectMasked ??= TrackLocked(new Shader { Code = FinalLit(LitReflectCode) }); }
    }

    public static Shader UnshadedShader
    {
        get { lock (s_gate) return s_unshadedOpaque ??= TrackLocked(new Shader { Code = FinalUnshaded(UnshadedOpaqueCode) }); }
    }

    public static Shader UnshadedMaskedShader
    {
        get { lock (s_gate) return s_unshadedMasked ??= TrackLocked(new Shader { Code = FinalUnshaded(UnshadedCode) }); }
    }

    private static Shader GetFastShader(uint mask)
    {
        lock (s_gate)
        {
            if (!s_fastShaders.TryGetValue(mask, out Shader? s))
            {
                s = TrackLocked(new Shader { Code = BuildFastCode(mask) });
                s_fastShaders[mask] = s;
            }
            return s;
        }
    }

    private static Shader GetUnshadedShader(uint mask)
    {
        lock (s_gate)
        {
            if (!s_unshadedShaders.TryGetValue(mask, out Shader? s))
            {
                s = TrackLocked(new Shader { Code = BuildUnshadedCode(mask) });
                s_unshadedShaders[mask] = s;
            }
            return s;
        }
    }

    public static bool IsMegaBatchShader(Shader? shader)
    {
        if (shader is null) return false;
        lock (s_gate)
            return s_allMegaShaders.Contains(shader);
    }

    public static void ReleaseStaticResources()
    {
        lock (s_gate)
        {
            // Drop managed references without calling .Dispose() while RenderingServer may still tear down meshes.
            s_dummyBlackArr = null;
            s_dummyNormalArr = null;
            s_allMegaShaders.Clear();
            s_fastShaders.Clear();
            s_unshadedShaders.Clear();
            s_litOpaque = null;
            s_litMasked = null;
            s_litReflectOpaque = null;
            s_litReflectMasked = null;
            s_unshadedOpaque = null;
            s_unshadedMasked = null;
        }
    }

    private static ShaderMaterial MakeMegaMaterial(
        Texture2DArray albedoArr,
        Texture2D lightmapAtlas,
        Texture2D? deluxeAtlas,
        Texture2DArray? normalArr,
        bool normRg,
        Texture2DArray? glossArr,
        Texture2DArray? glowArr,
        Texture2DArray? reflectMaskArr,
        Cubemap? reflectCube,
        bool masked)
    {
        bool hasReflect = reflectMaskArr is not null && reflectCube is not null;
        uint mask = 0;
        if (deluxeAtlas is not null) mask |= MegaHasDeluxe;
        if (normalArr is not null) mask |= MegaHasNormal;
        if (normalArr is not null && normRg) mask |= MegaNormRg;
        if (glossArr is not null) mask |= MegaHasGloss;
        if (glowArr is not null) mask |= MegaHasGlow;
        if (masked) mask |= MegaMasked;
        if (hasReflect) mask |= MegaHasReflect;

        Shader fast = GetFastShader(mask);
        Shader lit = hasReflect
            ? (masked ? LitMaskedReflectShader : LitReflectShader)
            : (masked ? LitMaskedShader : LitShader);
        // Compile-time specialize Tier 1 (DlightUnshaded) per bucket mask: each map builds only ~2-6 unique
        // bucket masks at load time, and GpuWarmPass warms all of them before frame 1. Eliminates unused
        // companion samplers, redundant fragment TBN/VERTEX/VIEW built-ins, and INV_VIEW_MATRIX per-pixel math.
        Shader unshaded = GetUnshadedShader(mask);
        var mat = new ShaderMaterial
        {
            Shader = Client.DpDynamicLightBuffer.SelectShader(fast, unshaded, lit, worldCellScoped: true),
        };
        Client.DpDynamicLightBuffer.Register(mat, fast, unshaded, lit, worldCellScoped: true);
        mat.SetShaderParameter("albedo_arr", albedoArr);
        mat.SetShaderParameter("lightmap_tex", lightmapAtlas);
        if (deluxeAtlas is not null)
        {
            mat.SetShaderParameter("deluxemap_tex", deluxeAtlas);
            mat.SetShaderParameter("use_deluxemap", true);
        }
        mat.SetShaderParameter("normal_arr", normalArr ?? DummyNormalArray);
        mat.SetShaderParameter("has_normal_arr", normalArr is not null);
        mat.SetShaderParameter("norm_rg", normRg);
        mat.SetShaderParameter("gloss_arr", glossArr ?? DummyBlackArray);
        mat.SetShaderParameter("has_gloss_arr", glossArr is not null);
        mat.SetShaderParameter("glow_arr", glowArr ?? DummyBlackArray);
        mat.SetShaderParameter("has_glow_arr", glowArr is not null);
        if (hasReflect)
        {
            mat.SetShaderParameter("reflect_mask_arr", reflectMaskArr!);
            mat.SetShaderParameter("reflect_cube", reflectCube!);
        }
        mat.SetShaderParameter("lightmap_scale", 2.0f);
        return mat;
    }

    /// <summary>
    /// Compile-time specialized Tier 0 (<c>FastZeroDlight</c>) mega-batch shader: strips all debug branches,
    /// the dynamic-light loop, unused companion samplers, and view-space built-ins so hardware GPUs run
    /// Texture2DArray mega-batches at peak shader occupancy with zero quality loss.
    /// </summary>
    private static string BuildFastCode(uint mask)
    {
        bool hasDeluxe  = (mask & MegaHasDeluxe) != 0;
        bool hasReflect = (mask & MegaHasReflect) != 0;
        bool hasNormal  = (mask & MegaHasNormal) != 0 && (hasDeluxe || hasReflect);
        bool normRg     = hasNormal && (mask & MegaNormRg) != 0;
        bool hasGloss   = hasDeluxe && (mask & MegaHasGloss) != 0;
        bool hasGlow    = (mask & MegaHasGlow) != 0;
        bool masked     = (mask & MegaMasked) != 0;
        bool needTbn    = hasDeluxe || (hasReflect && hasNormal);
        bool needMat    = hasGloss || hasReflect || masked;

        var sb = new System.Text.StringBuilder(2000);
        sb.Append("// VortexArena Texture2DArray mega-batch shader (Tier 0 zero-dlight). Generated in C#.\n");
        sb.Append("shader_type spatial;\nrender_mode unshaded, cull_back, depth_draw_opaque;\n\n");
        sb.Append("uniform sampler2DArray albedo_arr : filter_linear_mipmap_anisotropic, repeat_enable;\n");
        sb.Append("uniform sampler2D lightmap_tex : hint_default_white;\n");
        if (hasDeluxe)  sb.Append("uniform sampler2D deluxemap_tex : hint_default_black;\n");
        if (hasNormal)  sb.Append("uniform sampler2DArray normal_arr : filter_linear_mipmap_anisotropic, repeat_enable;\n");
        if (hasGloss)   sb.Append("uniform sampler2DArray gloss_arr : filter_linear_mipmap, repeat_enable;\n");
        if (hasGlow)    sb.Append("uniform sampler2DArray glow_arr : filter_linear_mipmap, repeat_enable;\n");
        if (hasReflect)
        {
            sb.Append("uniform sampler2DArray reflect_mask_arr : filter_linear_mipmap_anisotropic, repeat_enable;\n");
            sb.Append("uniform samplerCube reflect_cube : filter_linear_mipmap;\n");
        }
        sb.Append("uniform float lightmap_scale = 2.0;\n");
        sb.Append("global uniform vec3 map_tint;\n");
        sb.Append("global uniform float world_lightmap_scale;\n\n");

        if (needTbn)
            sb.Append("varying vec3 v_tangent;\nvarying vec3 v_binormal;\n");
        if (needTbn || hasReflect)
            sb.Append("varying vec3 v_normal;\n");
        if (hasReflect)
            sb.Append("varying vec3 v_world_pos;\n");
        if (hasDeluxe && hasGloss)
            sb.Append("varying vec3 v_eye_ts;\n");
        sb.Append("varying flat vec4 v_layers;\n");
        if (needMat) sb.Append("varying flat vec4 v_mat;\n");

        sb.Append("\nvoid vertex() {\n");
        if (hasReflect)
            sb.Append("    vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;\n    v_world_pos = world_pos;\n");
        if (needTbn)
            sb.Append("    v_tangent = TANGENT;\n    v_binormal = -BINORMAL;\n");
        if (needTbn || hasReflect)
            sb.Append("    v_normal = NORMAL;\n");
        if (hasDeluxe && hasGloss)
        {
            sb.Append(hasReflect
                ? "    vec3 eye_m = transpose(mat3(MODEL_MATRIX)) * (INV_VIEW_MATRIX[3].xyz - world_pos);\n"
                : "    vec3 eye_m = transpose(mat3(MODEL_MATRIX)) * (INV_VIEW_MATRIX[3].xyz - (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz);\n");
            sb.Append("    v_eye_ts = vec3(dot(eye_m, TANGENT), -dot(eye_m, BINORMAL), dot(eye_m, NORMAL));\n");
        }
        sb.Append("    v_layers = CUSTOM0;\n");
        if (needMat) sb.Append("    v_mat = CUSTOM1;\n");
        sb.Append("}\n\nvoid fragment() {\n");
        if (masked)
        {
            sb.Append("    vec4 base = texture(albedo_arr, vec3(UV, v_layers.x));\n");
            sb.Append("    if (v_mat.w > 0.0 && base.a < v_mat.w) { discard; }\n");
            sb.Append("    vec3 albedo = base.rgb;\n");
        }
        else
        {
            sb.Append("    vec3 albedo = texture(albedo_arr, vec3(UV, v_layers.x)).rgb;\n");
        }
        if (hasNormal)
        {
            sb.Append("    bool use_n = v_layers.y >= 0.0;\n");
            sb.Append("    vec3 sn = vec3(0.0, 0.0, 1.0);\n");
            sb.Append("    if (use_n) {\n");
            if (normRg)
                sb.Append("        vec2 nxy = texture(normal_arr, vec3(UV, v_layers.y)).xy * 2.0 - 1.0;\n        sn = vec3(nxy, sqrt(max(0.0, 1.0 - dot(nxy, nxy))));\n");
            else
                sb.Append("        sn = normalize(texture(normal_arr, vec3(UV, v_layers.y)).xyz * 2.0 - 1.0);\n");
            sb.Append("    }\n");
        }
        if (hasReflect)
        {
            sb.Append("    if (v_mat.z >= 0.0) {\n");
            sb.Append(hasNormal
                ? "        vec3 wnrm = use_n ? normalize(v_tangent * sn.x + v_binormal * sn.y + v_normal * sn.z) : normalize(v_normal);\n"
                : "        vec3 wnrm = normalize(v_normal);\n");
            sb.Append("        vec3 wview = normalize(INV_VIEW_MATRIX[3].xyz - v_world_pos);\n");
            sb.Append("        vec3 rw = reflect(-wview, wnrm);\n");
            sb.Append("        albedo += texture(reflect_mask_arr, vec3(UV, v_mat.z)).rgb * texture(reflect_cube, vec3(rw.x, -rw.z, rw.y)).rgb;\n");
            sb.Append("    }\n");
        }
        sb.Append("    vec3 lm = texture(lightmap_tex, UV2).rgb;\n");
        if (hasDeluxe)
        {
            sb.Append("    vec3 d = texture(deluxemap_tex, UV2).rgb * 2.0 - 1.0;\n");
            sb.Append("    vec3 lm_ms = vec3(d.x, d.z, -d.y);\n");
            sb.Append("    vec3 lightnormal = normalize(vec3(dot(lm_ms, v_tangent), dot(lm_ms, v_binormal), dot(lm_ms, v_normal)));\n");
            sb.Append("    lm *= (lightmap_scale * world_lightmap_scale) / max(0.25, lightnormal.z);\n");
            if (hasNormal)
                sb.Append("    float raw_ndl = dot(sn, lightnormal);\n    float ndl = max(raw_ndl, 0.0);\n");
            else
                sb.Append("    float raw_ndl = lightnormal.z;\n    float ndl = clamp(lightnormal.z, 0.0, 1.0);\n");
            sb.Append("    vec3 col = albedo * (lm * ndl);\n");
            if (hasGloss)
            {
                sb.Append("    if (v_layers.z >= 0.0) {\n");
                sb.Append("        vec4 gtex = texture(gloss_arr, vec3(UV, v_layers.z));\n");
                sb.Append("        if (gtex.r + gtex.g + gtex.b > 0.0) {\n");
                sb.Append("            vec3 eye_ts = normalize(v_eye_ts);\n");
                sb.Append(hasNormal
                    ? "            float rdotv = 2.0 * raw_ndl * dot(sn, eye_ts) - dot(lightnormal, eye_ts);\n"
                    : "            float rdotv = 2.0 * raw_ndl * eye_ts.z - dot(lightnormal, eye_ts);\n");
                sb.Append("            if (rdotv > 0.0) {\n");
                sb.Append("                float spec = pow(min(rdotv, 1.0), 1.0 + (8.0 * v_mat.x - 1.0) * gtex.a);\n");
                sb.Append("                col += lm * (spec * v_mat.y) * gtex.rgb;\n");
                sb.Append("            }\n        }\n    }\n");
            }
        }
        else
        {
            sb.Append("    vec3 col = albedo * (lm * (lightmap_scale * world_lightmap_scale));\n");
        }
        if (hasGlow)
            sb.Append("    if (v_layers.w >= 0.0) { col += texture(glow_arr, vec3(UV, v_layers.w)).rgb; }\n");
        sb.Append("    ALBEDO = clamp(col * map_tint, vec3(0.0), vec3(1.0));\n}\n");
        return sb.ToString();
    }

    /// <summary>
    /// Compile-time specialized Tier 1 (<c>DlightUnshaded</c>) mega-batch shader for static world brushes:
    /// strips unused companion Texture2DArrays, computes <c>v_eye_ts</c> and <c>v_world_pos</c> in vertex(),
    /// avoids fragment <c>TANGENT</c>/<c>BINORMAL</c>/<c>NORMAL</c>/<c>VERTEX</c>/<c>VIEW</c> built-ins and
    /// <c>INV_VIEW_MATRIX</c> multiplies, and uses the gloss-free dlight evaluator when the bucket has no gloss.
    /// Bit-identical visual output with zero mid-match PSO compiles (all bucket masks are warmed in GpuWarmPass).
    /// </summary>
    private static string BuildUnshadedCode(uint mask)
    {
        bool hasDeluxe  = (mask & MegaHasDeluxe) != 0;
        bool hasNormal  = (mask & MegaHasNormal) != 0;
        bool normRg     = hasNormal && (mask & MegaNormRg) != 0;
        bool hasGloss   = (mask & MegaHasGloss) != 0;
        bool hasGlow    = (mask & MegaHasGlow) != 0;
        bool masked     = (mask & MegaMasked) != 0;
        bool hasReflect = (mask & MegaHasReflect) != 0;
        bool needTbn    = hasDeluxe || hasNormal;
        bool needMat    = hasGloss || hasReflect || masked;

        var sb = new System.Text.StringBuilder(2800);
        sb.Append("// VortexArena Texture2DArray mega-batch shader (Tier 1 specialized dlight). Generated in C#.\n");
        sb.Append("shader_type spatial;\nrender_mode unshaded, cull_back, depth_draw_opaque;\n\n");
        sb.Append("uniform sampler2DArray albedo_arr : filter_linear_mipmap_anisotropic, repeat_enable;\n");
        sb.Append("uniform sampler2D lightmap_tex : hint_default_white;\n");
        if (hasDeluxe)  sb.Append("uniform sampler2D deluxemap_tex : hint_default_black;\n");
        if (hasNormal)  sb.Append("uniform sampler2DArray normal_arr : filter_linear_mipmap_anisotropic, repeat_enable;\n");
        if (hasGloss)   sb.Append("uniform sampler2DArray gloss_arr : filter_linear_mipmap, repeat_enable;\n");
        if (hasGlow)    sb.Append("uniform sampler2DArray glow_arr : filter_linear_mipmap, repeat_enable;\n");
        if (hasReflect)
        {
            sb.Append("uniform sampler2DArray reflect_mask_arr : filter_linear_mipmap_anisotropic, repeat_enable;\n");
            sb.Append("uniform samplerCube reflect_cube : filter_linear_mipmap;\n");
        }
        sb.Append("uniform float lightmap_scale = 2.0;\n\n");
        sb.Append("global uniform vec3 map_tint;\n");
        sb.Append("global uniform float world_dlight;\n");
        sb.Append("global uniform float world_lightmap_scale;\n");
        if (hasDeluxe) sb.Append("global uniform float deluxe_enabled;\n");
        sb.Append("global uniform float world_nolightmaps;\n");
        sb.Append("global uniform float world_gamma_space;\n");
        sb.Append("global uniform float dp_usenormalmap;\n\n");

        if (needTbn)
            sb.Append("varying vec3 v_tangent;\nvarying vec3 v_binormal;\n");
        sb.Append("varying vec3 v_normal;\n");
        sb.Append("varying vec3 v_world_pos;\n");
        if (hasDeluxe && hasGloss)
            sb.Append("varying vec3 v_eye_ts;\n");
        sb.Append("varying flat vec4 v_layers;\n");
        if (needMat)
            sb.Append("varying flat vec4 v_mat;\n\n");

        sb.Append(hasGloss ? Client.DpDynamicLightBuffer.ShaderDecl : Client.DpDynamicLightBuffer.ShaderDeclNoGloss);
        sb.Append(DpColour.DebugLightingShader);

        sb.Append("\nvoid vertex() {\n");
        sb.Append("    vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;\n");
        sb.Append("    v_world_pos = world_pos;\n");
        sb.Append("    v_normal = NORMAL;\n");
        if (needTbn)
            sb.Append("    v_tangent = TANGENT;\n    v_binormal = -BINORMAL;\n");
        if (hasDeluxe && hasGloss)
        {
            sb.Append("    vec3 eye_m = INV_VIEW_MATRIX[3].xyz - world_pos;\n");
            sb.Append("    v_eye_ts = vec3(dot(eye_m, TANGENT), -dot(eye_m, BINORMAL), dot(eye_m, NORMAL));\n");
        }
        sb.Append("    v_layers = CUSTOM0;\n");
        if (needMat)
            sb.Append("    v_mat = CUSTOM1;\n");
        sb.Append("}\n\nvoid fragment() {\n");

        if (masked)
        {
            sb.Append("    vec4 base = texture(albedo_arr, vec3(UV, v_layers.x));\n");
            sb.Append("    if (v_mat.w > 0.0 && base.a < v_mat.w) { discard; }\n");
            sb.Append("    vec3 albedo = base.rgb;\n");
        }
        else
        {
            sb.Append("    vec3 albedo = texture(albedo_arr, vec3(UV, v_layers.x)).rgb;\n");
        }
        sb.Append("    vec3 lm = texture(lightmap_tex, UV2).rgb;\n");
        sb.Append(hasGlow
            ? "    vec3 glow = (v_layers.w >= 0.0) ? texture(glow_arr, vec3(UV, v_layers.w)).rgb : vec3(0.0);\n"
            : "    vec3 glow = vec3(0.0);\n");
        sb.Append("    bool gl_lm = world_gamma_space > 1.5 && world_gamma_space < 2.5;\n");
        sb.Append("    if (gl_lm) { albedo = vec3(0.5); glow = vec3(0.0); }\n");

        if (hasNormal)
        {
            sb.Append("    bool use_n = v_layers.y >= 0.0;\n");
            sb.Append("    vec3 rts = vec3(0.0, 0.0, 1.0);\n");
            sb.Append("    if (use_n) {\n");
            if (normRg)
                sb.Append("        vec2 nxy = texture(normal_arr, vec3(UV, v_layers.y)).xy * 2.0 - 1.0;\n        rts = vec3(nxy, sqrt(max(0.0, 1.0 - dot(nxy, nxy))));\n");
            else
                sb.Append("        rts = normalize(texture(normal_arr, vec3(UV, v_layers.y)).xyz * 2.0 - 1.0);\n");
            sb.Append("    }\n");
        }
        if (hasGloss)
            sb.Append("    bool use_gl = v_layers.z >= 0.0 && world_gamma_space < 1.5;\n    vec4 gtex = use_gl ? texture(gloss_arr, vec3(UV, v_layers.z)) : vec4(0.0);\n");

        if (hasReflect)
        {
            sb.Append(hasNormal
                ? "    vec3 wnrm = use_n ? normalize(v_tangent * rts.x + v_binormal * rts.y + v_normal * rts.z) : normalize(v_normal);\n"
                : "    vec3 wnrm = normalize(v_normal);\n");
            sb.Append("    vec3 wview = normalize(INV_VIEW_MATRIX[3].xyz - v_world_pos);\n");
            sb.Append("    if (v_mat.z >= 0.0 && !gl_lm) {\n");
            sb.Append("        vec3 rw = reflect(-wview, wnrm);\n");
            sb.Append("        albedo += texture(reflect_mask_arr, vec3(UV, v_mat.z)).rgb * texture(reflect_cube, vec3(rw.x, -rw.z, rw.y)).rgb;\n");
            sb.Append("    }\n");
        }

        sb.Append("    vec3 spec_accum = vec3(0.0);\n");
        if (hasDeluxe)
        {
            sb.Append("    if (deluxe_enabled > 0.5) {\n");
            sb.Append("        vec3 d = texture(deluxemap_tex, UV2).rgb * 2.0 - 1.0;\n");
            sb.Append("        vec3 lm_ms = vec3(d.x, d.z, -d.y);\n");
            sb.Append("        vec3 lightnormal = normalize(vec3(dot(lm_ms, v_tangent), dot(lm_ms, v_binormal), dot(lm_ms, v_normal)));\n");
            if (hasNormal)
                sb.Append("        vec3 sn = (use_n && !gl_lm) ? rts : vec3(0.0, 0.0, 1.0);\n        float raw_ndl = dot(sn, lightnormal);\n        float diffuse = max(raw_ndl, 0.0);\n");
            else
                sb.Append("        float raw_ndl = lightnormal.z;\n        float diffuse = clamp(lightnormal.z, 0.0, 1.0);\n");
            sb.Append("        lm *= 1.0 / max(0.25, lightnormal.z);\n");
            if (hasGloss)
            {
                sb.Append("        if (use_gl && gtex.r + gtex.g + gtex.b > 0.0) {\n");
                sb.Append("            vec3 eye_ts = normalize(v_eye_ts);\n");
                sb.Append(hasNormal
                    ? "            float rdotv = 2.0 * raw_ndl * dot(sn, eye_ts) - dot(lightnormal, eye_ts);\n"
                    : "            float rdotv = 2.0 * raw_ndl * eye_ts.z - dot(lightnormal, eye_ts);\n");
                sb.Append("            if (rdotv > 0.0) {\n");
                sb.Append("                float spec = pow(min(rdotv, 1.0), 1.0 + (8.0 * v_mat.x - 1.0) * gtex.a);\n");
                sb.Append("                spec_accum = lm * spec * gtex.rgb * v_mat.y;\n");
                sb.Append("            }\n        }\n");
            }
            sb.Append("        lm *= diffuse;\n    }\n");
        }

        sb.Append("    float lm_mul = lightmap_scale * world_lightmap_scale;\n");
        sb.Append("    lm *= lm_mul;\n");
        sb.Append("    lm = mix(lm, vec3(1.0), world_nolightmaps);\n");
        if (hasGloss && hasDeluxe)
            sb.Append("    spec_accum *= 1.0 - world_nolightmaps;\n");

        sb.Append("    bool need_dlight = dp_dlight_count > 0.5 && world_dlight > 0.0 && native_debug_lighting.x < 0.5;\n");
        if (!hasReflect)
        {
            sb.Append("    vec3 wnrm = vec3(0.0, 1.0, 0.0);\n");
            sb.Append("    if (need_dlight || native_debug_lighting.x > 0.5) {\n");
            sb.Append(hasNormal
                ? "        wnrm = use_n ? normalize(v_tangent * rts.x + v_binormal * rts.y + v_normal * rts.z) : normalize(v_normal);\n"
                : "        wnrm = normalize(v_normal);\n");
            sb.Append("    }\n");
        }
        sb.Append("    if (native_debug_lighting.x > 0.5) {\n");
        sb.Append("        lm = vec3(native_debug_light(normalize(mat3(VIEW_MATRIX) * wnrm)));\n");
        sb.Append("        spec_accum = vec3(0.0);\n    }\n");
        sb.Append(hasGlow
            ? "    vec3 combined = (albedo * lm + spec_accum * lm_mul + glow) * map_tint;\n"
            : "    vec3 combined = (albedo * lm + spec_accum * lm_mul) * map_tint;\n");
        sb.Append("    vec3 out_col = clamp(combined, vec3(0.0), vec3(1.0));\n");
        sb.Append("    if (need_dlight) {\n");
        if (hasGloss)
        {
            sb.Append("        vec4 light_gloss = use_gl ? vec4(gtex.rgb * v_mat.y, 1.0 + (8.0 * v_mat.x - 1.0) * gtex.a) : vec4(0.0, 0.0, 0.0, 1.0);\n");
            if (!hasReflect)
                sb.Append("        vec3 wview = normalize(INV_VIEW_MATRIX[3].xyz - v_world_pos);\n");
            sb.Append("        out_col += dp_eval_dlights(v_world_pos, wnrm, wview, albedo * map_tint, light_gloss, dp_usenormalmap, world_dlight);\n");
        }
        else
        {
            sb.Append("        out_col += dp_eval_dlights_nogloss(v_world_pos, wnrm, albedo * map_tint, dp_usenormalmap, world_dlight);\n");
        }
        sb.Append("    }\n    ALBEDO = out_col;\n}\n");
        return sb.ToString();
    }

    private static string FinalLit(string code) => code.Replace("@@DPLIGHT@@",
        VortexArena.Formats.Lighting.DpLightModel.ShaderFunctions + DpColour.DebugLightingShader);

    private static string FinalUnshaded(string code) => code.Replace("@@DPUNSHADED@@",
        Client.DpDynamicLightBuffer.ShaderDecl + DpColour.DebugLightingShader);

    private static readonly string UnshadedOpaqueCode = UnshadedCode.Replace("\r\n", "\n").Replace(
        "    if (v_mat.w > 0.0 && base.a < v_mat.w) {\n        discard;\n    }\n", "");

    private static readonly string LitOpaqueCode = LitCode.Replace("\r\n", "\n").Replace(
        "    if (v_mat.w > 0.0 && base.a < v_mat.w) {\n        discard;\n    }\n", "");

    private static readonly string LitReflectCode = LitCode.Replace("\r\n", "\n")
        .Replace(
            "uniform bool has_glow_arr = false;\n",
            "uniform bool has_glow_arr = false;\nuniform sampler2DArray reflect_mask_arr : filter_linear_mipmap_anisotropic, repeat_enable;\nuniform samplerCube reflect_cube : filter_linear_mipmap;\n")
        .Replace(
            "    v_light_gloss = (use_gl && dp_exact && world_gamma_space < 1.5)\n        ? vec4(gtex.rgb * v_mat.y, 1.0 + (32.0 * v_mat.x * 0.25 - 1.0) * gtex.a) : vec4(0.0, 0.0, 0.0, 1.0);\n",
            "    v_light_gloss = (use_gl && dp_exact && world_gamma_space < 1.5)\n        ? vec4(gtex.rgb * v_mat.y, 1.0 + (32.0 * v_mat.x * 0.25 - 1.0) * gtex.a) : vec4(0.0, 0.0, 0.0, 1.0);\n    if (dp_exact && v_mat.z >= 0.0) {\n        vec3 rw = (INV_VIEW_MATRIX * vec4(reflect(-VIEW, rn), 0.0)).xyz;\n        albedo += texture(reflect_mask_arr, vec3(UV, v_mat.z)).rgb * texture(reflect_cube, vec3(rw.x, -rw.z, rw.y)).rgb;\n    }\n");

    private static readonly string LitReflectOpaqueCode = LitReflectCode.Replace(
        "    if (v_mat.w > 0.0 && base.a < v_mat.w) {\n        discard;\n    }\n", "");

    private const string UnshadedCode = @"// VortexArena Texture2DArray world mega-batch shader (unshaded + packed DP dlights). Generated in C#.
shader_type spatial;
render_mode unshaded, cull_back, depth_draw_opaque;

uniform sampler2DArray albedo_arr : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D lightmap_tex : hint_default_white;
uniform sampler2D deluxemap_tex : hint_default_black;
uniform bool use_deluxemap = false;
uniform bool srgb_color = true;
uniform float lightmap_scale = 2.0;
uniform sampler2DArray normal_arr : filter_linear_mipmap_anisotropic, repeat_enable;
uniform bool has_normal_arr = false;
uniform bool norm_rg = false;
uniform sampler2DArray gloss_arr : filter_linear_mipmap, repeat_enable;
uniform bool has_gloss_arr = false;
uniform sampler2DArray glow_arr : filter_linear_mipmap, repeat_enable;
uniform bool has_glow_arr = false;
uniform float specular_power = 32.0;
uniform float specular_scale = 0.15;

global uniform vec3 map_tint;
global uniform float world_dlight;
global uniform float world_lightmap_scale;
global uniform float deluxe_enabled;
global uniform float world_nolightmaps;
global uniform float world_gamma_space;
global uniform float dp_framebuffer;
global uniform float dp_usenormalmap;
global uniform float dp_model_shadow;

varying vec3 v_tangent;
varying vec3 v_binormal;
varying vec3 v_normal;
varying vec3 v_eye_model;
varying flat vec4 v_layers;
varying flat vec4 v_mat;

@@DPUNSHADED@@
void vertex() {
    v_tangent = TANGENT;
    v_binormal = BINORMAL;
    v_normal = NORMAL;
    vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    v_eye_model = transpose(mat3(MODEL_MATRIX)) * (INV_VIEW_MATRIX[3].xyz - world_pos);
    v_layers = CUSTOM0;
    v_mat = CUSTOM1;
}

void fragment() {
    vec4 base = texture(albedo_arr, vec3(UV, v_layers.x));
    if (v_mat.w > 0.0 && base.a < v_mat.w) {
        discard;
    }
    vec3 albedo = base.rgb;
    vec3 lm = texture(lightmap_tex, UV2).rgb;
    bool use_n = has_normal_arr && v_layers.y >= 0.0;
    bool use_gl = has_gloss_arr && v_layers.z >= 0.0;
    bool use_gw = has_glow_arr && v_layers.w >= 0.0;
    vec3 glow = use_gw ? texture(glow_arr, vec3(UV, v_layers.w)).rgb : vec3(0.0);

    bool gl_lm = world_gamma_space > 1.5 && world_gamma_space < 2.5;
    if (gl_lm) {
        albedo = vec3(0.5);
        glow = vec3(0.0);
    }

    vec3 rts = vec3(0.0, 0.0, 1.0);
    if (use_n) {
        vec3 rt = texture(normal_arr, vec3(UV, v_layers.y)).xyz * 2.0 - 1.0;
        if (norm_rg) {
            rt.z = sqrt(max(0.0, 1.0 - dot(rt.xy, rt.xy)));
            rts = rt;
        } else {
            rts = normalize(rt);
        }
    }
    vec4 gtex = (use_gl && world_gamma_space < 1.5) ? texture(gloss_arr, vec3(UV, v_layers.z)) : vec4(0.0);

    vec3 spec_accum = vec3(0.0);
    if (use_deluxemap && deluxe_enabled > 0.5) {
        vec3 d = texture(deluxemap_tex, UV2).rgb * 2.0 - 1.0;
        vec3 lightnormal_modelspace = vec3(d.x, d.z, -d.y);
        vec3 vs = normalize(v_tangent);
        vec3 vt = -normalize(v_binormal);
        vec3 vr = normalize(v_normal);
        vec3 lightnormal = normalize(vec3(
            dot(lightnormal_modelspace, vs),
            dot(lightnormal_modelspace, vt),
            dot(lightnormal_modelspace, vr)));
        vec3 sn = (use_n && !gl_lm) ? rts : vec3(0.0, 0.0, 1.0);
        float diffuse = clamp(dot(sn, lightnormal), 0.0, 1.0);
        lm *= 1.0 / max(0.25, lightnormal.z);
        if (use_gl && world_gamma_space < 1.5 && dot(gtex.rgb, gtex.rgb) > 0.0) {
            vec3 eye_ts = normalize(vec3(dot(v_eye_model, vs), dot(v_eye_model, vt), dot(v_eye_model, vr)));
            float rdotv = dot(reflect(lightnormal, sn), -eye_ts);
            if (rdotv > 0.0) {
                float spec = pow(min(rdotv, 1.0), 1.0 + (32.0 * v_mat.x * 0.25 - 1.0) * gtex.a);
                spec_accum = lm * spec * gtex.rgb * v_mat.y;
            }
        }
        lm *= diffuse;
    }

    float lm_mul = lightmap_scale * world_lightmap_scale;
    lm *= lm_mul;
    lm = mix(lm, vec3(1.0), world_nolightmaps);
    spec_accum *= 1.0 - world_nolightmaps;
    bool need_dlight = dp_dlight_count > 0.5 && world_dlight > 0.0 && native_debug_lighting.x < 0.5;
    vec3 rn = vec3(0.0, 0.0, 1.0);
    if (need_dlight || native_debug_lighting.x > 0.5) {
        rn = use_n
            ? normalize(TANGENT * rts.x - BINORMAL * rts.y + NORMAL * rts.z)
            : normalize(NORMAL);
    }
    if (native_debug_lighting.x > 0.5) {
        lm = vec3(native_debug_light(rn));
        spec_accum = vec3(0.0);
    }
    vec3 combined = (albedo * lm + spec_accum * lm_mul + glow) * map_tint;
    vec3 out_col = clamp(combined, vec3(0.0), vec3(1.0));
    if (need_dlight) {
        vec4 light_gloss = (use_gl && world_gamma_space < 1.5)
            ? vec4(gtex.rgb * v_mat.y, 1.0 + (32.0 * v_mat.x * 0.25 - 1.0) * gtex.a)
            : vec4(0.0, 0.0, 0.0, 1.0);
        vec3 wpos = (INV_VIEW_MATRIX * vec4(VERTEX, 1.0)).xyz;
        vec3 wnrm = normalize(mat3(INV_VIEW_MATRIX) * rn);
        vec3 wview = normalize(mat3(INV_VIEW_MATRIX) * VIEW);
        out_col += dp_eval_dlights(wpos, wnrm, wview, albedo * map_tint, light_gloss, dp_usenormalmap, world_dlight);
    }
    ALBEDO = out_col;
}
";

    private const string LitCode = @"// VortexArena Texture2DArray world mega-batch shader (lit shadow-capable fallback). Generated in C#.
shader_type spatial;
render_mode cull_back, depth_draw_opaque, ambient_light_disabled;

uniform sampler2DArray albedo_arr : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D lightmap_tex : hint_default_white;
uniform sampler2D deluxemap_tex : hint_default_black;
uniform bool use_deluxemap = false;
uniform bool srgb_color = true;
uniform float lightmap_scale = 2.0;
uniform sampler2DArray normal_arr : filter_linear_mipmap_anisotropic, repeat_enable;
uniform bool has_normal_arr = false;
uniform bool norm_rg = false;
uniform sampler2DArray gloss_arr : filter_linear_mipmap, repeat_enable;
uniform bool has_gloss_arr = false;
uniform sampler2DArray glow_arr : filter_linear_mipmap, repeat_enable;
uniform bool has_glow_arr = false;
uniform float specular_power = 32.0;
uniform float specular_scale = 0.15;

global uniform vec3 map_tint;
global uniform float world_dlight;
global uniform float world_lightmap_scale;
global uniform float deluxe_enabled;
global uniform float world_nolightmaps;
global uniform float world_gamma_space;
global uniform float dp_framebuffer;
global uniform float dp_usenormalmap;
global uniform float dp_model_shadow;

varying vec4 v_light_gloss;
varying vec3 v_shadowable;
varying vec3 v_tangent;
varying vec3 v_binormal;
varying vec3 v_normal;
varying vec3 v_eye_model;
varying flat vec4 v_layers;
varying flat vec4 v_mat;

vec3 srgb_to_linear(vec3 c) {
    return mix(c * (1.0 / 12.92), pow((c + 0.055) * (1.0 / 1.055), vec3(2.4)), step(vec3(0.04045), c));
}
@@DPLIGHT@@
void vertex() {
    v_tangent = TANGENT;
    v_binormal = BINORMAL;
    v_normal = NORMAL;
    vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    v_eye_model = transpose(mat3(MODEL_MATRIX)) * (INV_VIEW_MATRIX[3].xyz - world_pos);
    v_layers = CUSTOM0;
    v_mat = CUSTOM1;
}

void fragment() {
    vec4 base = texture(albedo_arr, vec3(UV, v_layers.x));
    if (v_mat.w > 0.0 && base.a < v_mat.w) {
        discard;
    }
    vec3 albedo = base.rgb;
    vec3 lm = texture(lightmap_tex, UV2).rgb;
    bool use_n = has_normal_arr && v_layers.y >= 0.0;
    bool use_gl = has_gloss_arr && v_layers.z >= 0.0;
    bool use_gw = has_glow_arr && v_layers.w >= 0.0;
    vec3 glow = use_gw ? texture(glow_arr, vec3(UV, v_layers.w)).rgb : vec3(0.0);

    bool dp_exact = world_gamma_space > 0.5;
    bool linear_combine = srgb_color && !dp_exact;
    if (world_gamma_space > 1.5 && world_gamma_space < 2.5) {
        albedo = vec3(0.5);
        glow = vec3(0.0);
    }
    if (linear_combine) {
        albedo = srgb_to_linear(albedo);
        lm = srgb_to_linear(lm);
        glow = srgb_to_linear(glow);
    }
    vec3 rn = normalize(NORMAL);
    vec3 rts = vec3(0.0, 0.0, 1.0);
    if (use_n) {
        vec3 rt = texture(normal_arr, vec3(UV, v_layers.y)).xyz * 2.0 - 1.0;
        if (norm_rg) { rt.z = sqrt(max(0.0, 1.0 - dot(rt.xy, rt.xy))); }
        rts = normalize(rt);
        if (dp_exact) { rn = normalize(TANGENT * rt.x - BINORMAL * rt.y + NORMAL * rt.z); }
    }
    vec4 gtex = use_gl ? texture(gloss_arr, vec3(UV, v_layers.z)) : vec4(0.0);
    v_light_gloss = (use_gl && dp_exact && world_gamma_space < 1.5)
        ? vec4(gtex.rgb * v_mat.y, 1.0 + (32.0 * v_mat.x * 0.25 - 1.0) * gtex.a) : vec4(0.0, 0.0, 0.0, 1.0);

    vec3 spec_accum = vec3(0.0);
    if (use_deluxemap && deluxe_enabled > 0.5) {
        vec3 d = texture(deluxemap_tex, UV2).rgb * 2.0 - 1.0;
        vec3 lightnormal_modelspace = vec3(d.x, d.z, -d.y);
        vec3 vs = normalize(v_tangent);
        vec3 vt = normalize(v_binormal);
        if (dp_exact) { vt = -vt; }
        vec3 vr = normalize(v_normal);
        vec3 lightnormal = normalize(vec3(
            dot(lightnormal_modelspace, vs),
            dot(lightnormal_modelspace, vt),
            dot(lightnormal_modelspace, vr)));
        vec3 sn = (use_n && !(world_gamma_space > 1.5 && world_gamma_space < 2.5)) ? rts : vec3(0.0, 0.0, 1.0);
        float diffuse = clamp(dot(sn, lightnormal), 0.0, 1.0);
        lm *= 1.0 / max(0.25, lightnormal.z);
        if (use_gl && dp_exact) {
            if (world_gamma_space < 1.5) {
                vec3 eye_ts = normalize(vec3(dot(v_eye_model, vs), dot(v_eye_model, vt), dot(v_eye_model, vr)));
                float spec = pow(clamp(dot(reflect(lightnormal, sn), -eye_ts), 0.0, 1.0), 1.0 + (32.0 * v_mat.x * 0.25 - 1.0) * gtex.a);
                spec_accum = lm * spec * gtex.rgb * v_mat.y;
            }
        } else if (use_gl) {
            vec3 eye_ts = normalize(vec3(dot(v_eye_model, vs), dot(v_eye_model, vt), dot(v_eye_model, vr)));
            vec3 halfdir = normalize(lightnormal + eye_ts);
            float spec = pow(clamp(dot(sn, halfdir), 0.0, 1.0), specular_power * gtex.a);
            spec_accum = lm * spec * gtex.rgb * specular_scale;
        }
        lm *= diffuse;
    }

    float lm_mul = lightmap_scale * world_lightmap_scale;
    lm *= lm_mul;
    lm = mix(lm, vec3(1.0), world_nolightmaps);
    if (dp_exact) { spec_accum *= 1.0 - world_nolightmaps; }
    if (native_debug_lighting.x > 0.5) {
        lm = vec3(native_debug_light(rn));
        spec_accum = vec3(0.0);
    }
    vec3 combined = (albedo * lm + spec_accum * lm_mul + glow) * map_tint;
    v_shadowable = clamp(combined - glow * map_tint, vec3(0.0), vec3(1.0));
    if (dp_framebuffer > 0.5 && dp_usenormalmap > 0.5) { NORMAL = rn; }
    EMISSION = linear_combine ? combined
        : (dp_framebuffer > 0.5 ? clamp(combined, vec3(0.0), vec3(1.0)) : srgb_to_linear(combined));
    ALBEDO = (linear_combine || dp_framebuffer > 0.5 ? albedo : srgb_to_linear(albedo)) * map_tint;
}

void light() {
    if (native_debug_lighting.x < 0.5 && !LIGHT_IS_DIRECTIONAL) {
        float ndotl = clamp(dot(normalize(NORMAL), normalize(LIGHT)), 0.0, 1.0);
        if (dp_framebuffer > 0.5) {
            float att = dp_light_att(ATTENUATION);
            vec3 scales = dp_light_scales(SPECULAR_AMOUNT);
            if (dp_usenormalmap < 0.5) { scales = vec3(scales.x + scales.y, 0.0, 0.0); }
            DIFFUSE_LIGHT += LIGHT_COLOR * (att * (scales.x + scales.y * ndotl) * world_dlight * 0.31830989);
            if (scales.z > 0.0 && v_light_gloss.a > 1.0) {
                float spec = pow(clamp(dot(reflect(-normalize(LIGHT), normalize(NORMAL)), normalize(VIEW)), 0.0, 1.0), v_light_gloss.a);
                SPECULAR_LIGHT += LIGHT_COLOR * v_light_gloss.rgb * (att * scales.z * spec * world_dlight * 0.31830989);
            }
        } else {
            DIFFUSE_LIGHT += ALBEDO * LIGHT_COLOR * ATTENUATION * ndotl * world_dlight;
        }
    } else if (native_debug_lighting.x < 0.5 && dp_framebuffer > 0.5 && dp_model_shadow > 0.0) {
        SPECULAR_LIGHT -= v_shadowable * (dp_model_shadow * (1.0 - clamp(ATTENUATION, 0.0, 1.0)));
    }
}
";
}
