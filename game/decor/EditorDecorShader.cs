using System.Threading;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Decor;

/// <summary>
/// Render variant for <see cref="EditorDecorShader"/> (backlog D1, overhaul plan §11 &amp; §15 decision O3-A).
/// </summary>
public enum EditorDecorShaderMode
{
    /// <summary>Standard real-time PBR/Lambert lit preview with dynamic lights and sun.</summary>
    Lit = 0,

    /// <summary>Precomputed P3 lightmap + deluxemap atlas on <c>UV2</c> with blend mask on <c>CUSTOM1.xy</c>.</summary>
    LightmapAtlas = 1,

    /// <summary>Unshaded fullbright view (used by flat editor mode, D10 Understand view, and D14 solid view).</summary>
    Flat = 2,

    /// <summary>Double-sided alpha-cutout real-time lit variant for soft foliage/banners (vines, moss cards, flags).</summary>
    DoubleSidedLit = 3,

    /// <summary>Double-sided translucent alpha-blended lit variant for stained-glass panes.</summary>
    TranslucentGlass = 4,
}

/// <summary>
/// Diagnostic overlay mode baked into <see cref="EditorDecorShader"/> via the <c>overlay_mode</c> uniform so
/// D10 Step 1 ("Understand the map" class cutaway) and D14 ("What is solid" collision view) need no shader swap.
/// </summary>
public enum EditorDecorOverlayMode
{
    /// <summary>Normal decorated rendering.</summary>
    None = 0,

    /// <summary>Tint the surface by architectural class/room colour for D10 Step 1 Understand view.</summary>
    ClassTint = 1,

    /// <summary>Flat solid-vs-render diagnostic colour for D14 "What is solid" fairness comparison.</summary>
    SolidView = 2,
}

/// <summary>
/// Colour-graded multi-layer spatial shader for procedural map decoration (backlog D1, plan §11, §12 &amp; §15
/// decision O3-A).
///
/// <para>Supports:</para>
/// <list type="bullet">
///   <item>Base albedo texture with full 5-knob colour grading (<c>tint_rgb</c>, <c>hue_shift_deg</c>,
///     <c>saturation</c>, <c>contrast</c>, <c>brightness</c>) mathematically matching
///     <see cref="DecorColorGrade.ApplyToRgb"/> (exact Rodrigues hue rotation around <c>(1,1,1)/sqrt(3)</c> +
///     Rec.709 luminance saturation).</item>
///   <item>Up to 3 weathering/overgrowth overlay layers (e.g. dirt/grime, wear/scuff, damp/moss/vines/frost)
///     driven by a 4-channel RGBA linear blend mask (<c>UV2</c> in preview/lit mode, <c>CUSTOM1.xy</c> in P3
///     lightmap-atlas mode, or world-space triplanar/box projection), each with height-aware sharp blend
///     contrast and its own colour grading.</item>
///   <item>Preview/lit, P3 lightmap-atlas (<c>UV2</c> lightmap + <c>CUSTOM1.xy</c> blend mask), flat/unshaded,
///     and double-sided soft-foliage variants.</item>
///   <item>Optional cutaway plane (<c>cutaway_enabled</c> / <c>cutaway_y_max</c>) and class-tint / solid-view
///     uniforms for D10 Step 1 Understand view and D14 "What is solid" fairness view.</item>
/// </list>
///
/// All shader parameters are pre-cached <see cref="StringName"/> constants (zero XG0001 allocations).
/// </summary>
public static partial class EditorDecorShader
{
    public const int MaxOverlayLayers = DecorRoleMaterialSpec.MaxOverlayLayers;

    // ---- Base material & grading parameters --------------------------------------------------

    public static readonly StringName MapLightingParam = "decor_map_lighting";
    public static readonly StringName LightingTexParam = "decor_lighting_tex";
    public static readonly StringName GlossTexParam = "gloss_tex";
    public static readonly StringName ColorMetalParam = "color_metal";
    public static readonly StringName ReliefMapParam = "relief_map";
    public static readonly StringName HasMaterialParam = "has_material_set";
    public static readonly StringName FinishTexParam = "finish_tex";
    public static readonly StringName FinishFamilyParam = "finish_family";
    public static readonly StringName FinishPitchParam = "finish_pitch";
    public static readonly StringName FinishDetailParam = "finish_detail";
    public static readonly StringName FinishAccentParam = "finish_accent";
    public static readonly StringName BounceParam = "decor_bounce";
    public static readonly StringName WeatherSeedParam = "weather_seed";
    public static readonly StringName NoiseVolParam = "noise_vol";
    public static readonly StringName VertexTintParam = "vertex_tint";
    public static readonly StringName AlbedoTexParam = "albedo_tex";
    public static readonly StringName UvScaleParam = "uv_scale";
    public static readonly StringName AlphaCutoffParam = "alpha_cutoff";
    public static readonly StringName RoughnessParam = "roughness_value";
    public static readonly StringName MetallicParam = "metallic_value";

    public static readonly StringName TintRgbParam = "tint_rgb";
    public static readonly StringName HueShiftDegParam = "hue_shift_deg";
    public static readonly StringName SaturationParam = "saturation";
    public static readonly StringName ContrastParam = "contrast";
    public static readonly StringName BrightnessParam = "brightness";

    public static readonly StringName NormalTexParam = "normal_tex";
    public static readonly StringName NormalStrengthParam = "normal_strength";
    public static readonly StringName GlowTexParam = "glow_tex";
    public static readonly StringName GlowEnergyParam = "glow_energy";
    public static readonly StringName UnlitAmbientFloorParam = "unlit_ambient_floor";

    // ---- Blend mask & triplanar parameters ---------------------------------------------------

    public static readonly StringName BlendMaskTexParam = "blend_mask_tex";
    public static readonly StringName UseWorldMaskParam = "use_world_mask";
    public static readonly StringName WorldMaskScaleParam = "world_mask_scale";
    public static readonly StringName UseTriplanarOverlaysParam = "use_triplanar_overlays";

    // ---- Lightmap-atlas (P3) parameters ------------------------------------------------------

    public static readonly StringName LightmapTexParam = "lightmap_tex";
    public static readonly StringName DeluxemapTexParam = "deluxemap_tex";
    public static readonly StringName HasDeluxemapParam = "has_deluxemap";
    public static readonly StringName AtlasEncodeRangeParam = "atlas_encode_range";

    // ---- D10 Understand cutaway / D14 Solid-view diagnostic parameters -----------------------

    public static readonly StringName OverlayModeParam = "overlay_mode";
    public static readonly StringName ClassTintColorParam = "class_tint_color";
    public static readonly StringName CutawayEnabledParam = "cutaway_enabled";
    public static readonly StringName CutawayYMaxParam = "cutaway_y_max";

    // ---- D17 Split-wipe compare (V key) & stained-glass translucency parameters --------------

    public static readonly StringName SplitWipeEnabledParam = "split_wipe_enabled";
    public static readonly StringName SplitWipeXParam = "split_wipe_x";
    public static readonly StringName GlassAlphaParam = "glass_alpha";

    /// <summary>Cached <see cref="StringName"/> parameter bundle for one overlay layer slot (0..2).</summary>
    public readonly struct OverlayLayerParams
    {
        public readonly StringName Enabled;
        public readonly StringName Texture;
        public readonly StringName ChannelMask;
        public readonly StringName Emissive;
        public readonly StringName Strength;
        public readonly StringName HeightContrast;
        public readonly StringName UvScale;
        public readonly StringName BlendMode;
        public readonly StringName TintRgb;
        public readonly StringName HueShiftDeg;
        public readonly StringName Saturation;
        public readonly StringName Contrast;
        public readonly StringName Brightness;

        public OverlayLayerParams(int index)
        {
            string p = $"layer{index}_";
            Enabled = new StringName(p + "enabled");
            Texture = new StringName(p + "tex");
            ChannelMask = new StringName(p + "channel_mask");
            Emissive = new StringName(p + "emissive");
            Strength = new StringName(p + "strength");
            HeightContrast = new StringName(p + "height_contrast");
            UvScale = new StringName(p + "uv_scale");
            BlendMode = new StringName(p + "blend_mode");
            TintRgb = new StringName(p + "tint_rgb");
            HueShiftDeg = new StringName(p + "hue_shift_deg");
            Saturation = new StringName(p + "saturation");
            Contrast = new StringName(p + "contrast");
            Brightness = new StringName(p + "brightness");
        }
    }

    public static readonly OverlayLayerParams Layer0Params = new(0);
    public static readonly OverlayLayerParams Layer1Params = new(1);
    public static readonly OverlayLayerParams Layer2Params = new(2);

    private static readonly OverlayLayerParams[] LayerParamTable = { Layer0Params, Layer1Params, Layer2Params };

    private static Shader? _litShader;
    private static Shader? _fixedLitShader;
    private static Shader? _cutoutShadowShader;
    private static Shader? _atlasShader;
    private static Shader? _flatShader;
    private static Shader? _doubleSidedLitShader;
    private static Shader? _translucentGlassShader;
    private static ImageTexture3D? _noiseVolume;

    /// <summary>
    /// 64×64×64 tileable 3D value-noise volume matching the original <c>decor_noise</c> lattice hash.
    /// Replaces 8-corner ALU hashing and 7 manual lerps per call with a single L1-cached hardware trilinear fetch.
    /// </summary>
    internal static ImageTexture3D NoiseVolume
    {
        get
        {
            if (_noiseVolume is not null && GodotObject.IsInstanceValid(_noiseVolume))
                return _noiseVolume;
            const int N = 64;
            var slices = new Godot.Collections.Array<Image>();
            for (int z = 0; z < N; z++)
            {
                var buf = new byte[N * N];
                uint hz = unchecked((uint)z * 0xC2B2AE3Du);
                for (int y = 0; y < N; y++)
                {
                    uint hyz = unchecked((uint)y * 0x85EBCA77u) ^ hz;
                    int row = y * N;
                    for (int x = 0; x < N; x++)
                    {
                        uint h = unchecked((uint)x * 0x9E3779B1u) ^ hyz;
                        h = unchecked((h ^ (h >> 15)) * 0x27D4EB2Fu);
                        buf[row + x] = (byte)(h >> 24);
                    }
                }
                slices.Add(Image.CreateFromData(N, N, false, Image.Format.R8, buf));
            }
            var tex = new ImageTexture3D();
            tex.CreateKept(Image.Format.R8, N, N, N, false, slices);
            foreach (Image slice in slices) slice.Dispose();
            return _noiseVolume = tex;
        }
    }

    // A theme's worker can ask for a shader at the same time as the main thread. Both must get the same one:
    // materials are told apart by it.
    private static Shader Shared(ref Shader? field, string code)
    {
        if (Volatile.Read(ref field) is { } shader) return shader;
        shader = new Shader { Code = VortexArena.Common.Presentation.CaptureShaderTime.Apply(code) };
        return Interlocked.CompareExchange(ref field, shader, null) ?? shader;
    }

#if DEBUG
    internal static void ReleaseReviewShaders()
    {
        _litShader?.Dispose();
        _fixedLitShader?.Dispose();
        _cutoutShadowShader?.Dispose();
        _atlasShader?.Dispose();
        _flatShader?.Dispose();
        _doubleSidedLitShader?.Dispose();
        _translucentGlassShader?.Dispose();
        foreach (var shader in ExactShaders.Values) shader.Dispose();
        ExactShaders.Clear();
        _noiseVolume?.Dispose();
        _noiseVolume = null;
        _litShader = _fixedLitShader = _cutoutShadowShader = _atlasShader = _flatShader = _doubleSidedLitShader = _translucentGlassShader = null;
    }
#endif

    /// <summary>Cached real-time PBR/Lambert lit decoration shader (UV2 = blend mask).</summary>
    public static Shader LitInstance => Shared(ref _litShader, LitCode);

    /// <summary><see cref="LitInstance"/> for masonry and joinery, which neither sways nor has holes.
    /// Godot redraws a lamp's shadow map in every frame when a caster in its reach has a shader that reads
    /// the clock and also moves vertices or discards pixels. It decides that from the shader text, not from
    /// what the shader does for one mesh, so a single shared shader kept every lamp shadow on every map
    /// redrawing. Without those two features the depth pass also uses the engine's own plain material.</summary>
    public static Shader FixedLitInstance => Shared(ref _fixedLitShader, FixedLitCode);

    /// <summary>Casts the shadow of foliage at rest, for the reason given at <see cref="FixedLitInstance"/>.</summary>
    public static Shader CutoutShadowInstance => Shared(ref _cutoutShadowShader, CutoutShadowCode);

    /// <summary>Cached P3 lightmap-atlas decoration shader (UV2 = lightmap/deluxemap, CUSTOM1.xy = blend mask).</summary>
    public static Shader LightmapAtlasInstance => Shared(ref _atlasShader, LightmapAtlasCode);

    /// <summary>Cached unshaded decoration shader (UV2 = blend mask; ideal for flat/Understand/solid views).</summary>
    public static Shader FlatInstance => Shared(ref _flatShader, FlatCode);

    /// <summary>Cached double-sided alpha-cutout lit decoration shader for soft foliage and hanging banners.</summary>
    public static Shader DoubleSidedLitInstance => Shared(ref _doubleSidedLitShader, DoubleSidedLitCode);

    /// <summary>Cached double-sided translucent lit decoration shader for stained-glass panes.</summary>
    public static Shader TranslucentGlassInstance => Shared(ref _translucentGlassShader, TranslucentGlassCode);

    /// <summary>Return the cached <see cref="Shader"/> for <paramref name="mode"/>.</summary>
    public static Shader GetShader(EditorDecorShaderMode mode) => mode switch
    {
        EditorDecorShaderMode.LightmapAtlas => LightmapAtlasInstance,
        EditorDecorShaderMode.Flat => FlatInstance,
        EditorDecorShaderMode.DoubleSidedLit => DoubleSidedLitInstance,
        EditorDecorShaderMode.TranslucentGlass => TranslucentGlassInstance,
        _ => LitInstance,
    };

    /// <summary>Get the cached <see cref="OverlayLayerParams"/> for slot <paramref name="slot"/> (0..2).</summary>
    public static OverlayLayerParams GetLayerParams(int slot)
    {
        if ((uint)slot >= (uint)LayerParamTable.Length)
            throw new ArgumentOutOfRangeException(nameof(slot), slot, $"Overlay layer slot must be 0..{MaxOverlayLayers - 1}.");
        return LayerParamTable[slot];
    }

    /// <summary>
    /// Map a procedural <see cref="WeatheringChannel"/> to its 4-channel RGBA mask selector matching
    /// <see cref="DecorFieldSampler.GenerateFaceBlendMask"/>:
    /// <c>R</c> = Dirt/Grime/Soot, <c>G</c> = Wear/Rust, <c>B</c> = Damp/Frost, <c>A</c> = Moss/Vines/Emissive.
    /// </summary>
    public static Vector4 ChannelMaskFor(WeatheringChannel channel) => channel switch
    {
        WeatheringChannel.Dirt or WeatheringChannel.Grime or WeatheringChannel.Soot => new Vector4(1f, 0f, 0f, 0f),
        WeatheringChannel.Wear or WeatheringChannel.Rust => new Vector4(0f, 1f, 0f, 0f),
        WeatheringChannel.Damp or WeatheringChannel.Frost => new Vector4(0f, 0f, 1f, 0f),
        WeatheringChannel.Moss or WeatheringChannel.Vines or WeatheringChannel.Emissive => new Vector4(0f, 0f, 0f, 1f),
        _ => Vector4.Zero,
    };

    /// <summary>Encode a <see cref="VmapBlend"/> into the shader's <c>layerN_blend_mode</c> integer uniform.</summary>
    public static int ShaderBlendModeFor(VmapBlend blend) => blend switch
    {
        VmapBlend.Add => 1,
        VmapBlend.Multiply => 2,
        _ => 0,
    };

    // =============================================================================================
    //  Material Factories & Helpers
    // =============================================================================================

    /// <summary>
    /// Build a configured <see cref="ShaderMaterial"/> for a theme role material specification, composing
    /// <see cref="DecorRoleMaterialSpec.BaseGrade"/> with <paramref name="variantGrade"/> via
    /// <see cref="DecorColorGrade.Compose"/> and binding up to 3 weathering/overgrowth overlay layers.
    /// </summary>
    public static ShaderMaterial CreateMaterial(
        DecorRoleMaterialSpec roleSpec,
        DecorColorGrade variantGrade,
        Texture2D? baseTex,
        IReadOnlyList<Texture2D?>? overlayTextures = null,
        Texture2D? blendMaskTex = null,
        Texture2D? normalTex = null,
        Texture2D? glowTex = null,
        float glowEnergy = 0f,
        float alphaCutoff = 0f,
        EditorDecorShaderMode mode = EditorDecorShaderMode.Lit,
        bool useTriplanarOverlays = false,
        bool useWorldMask = false,
        float worldMaskScale = 1f / 256f)
    {
        ArgumentNullException.ThrowIfNull(roleSpec);

        var mat = new ShaderMaterial
        {
            Shader = mode == EditorDecorShaderMode.Lit && alphaCutoff <= 0f ? FixedLitInstance : GetShader(mode),
        };
        mat.SetShaderParameter(NoiseVolParam, NoiseVolume);

        if (baseTex is not null)
            mat.SetShaderParameter(AlbedoTexParam, baseTex);

        float texScale = float.IsFinite(roleSpec.TexScale) && roleSpec.TexScale > 1e-4f ? roleSpec.TexScale : 1f;
        mat.SetShaderParameter(UvScaleParam, new Vector2(texScale, texScale));
        mat.SetShaderParameter(AlphaCutoffParam, Math.Clamp(alphaCutoff, 0f, 1f));

        DecorColorGrade composedBase = DecorColorGrade.Compose(roleSpec.BaseGrade, variantGrade);
        ApplyBaseGrade(mat, composedBase);

        if (normalTex is not null)
        {
            mat.SetShaderParameter(NormalTexParam, normalTex);
            mat.SetShaderParameter(NormalStrengthParam, 1f);
        }
        else
        {
            mat.SetShaderParameter(NormalStrengthParam, 0f);
        }

        if (glowTex is not null && glowEnergy > 0f)
        {
            mat.SetShaderParameter(GlowTexParam, glowTex);
            mat.SetShaderParameter(GlowEnergyParam, glowEnergy);
        }
        else
        {
            mat.SetShaderParameter(GlowEnergyParam, 0f);
        }

        if (blendMaskTex is not null)
            mat.SetShaderParameter(BlendMaskTexParam, blendMaskTex);
        mat.SetShaderParameter(UseWorldMaskParam, useWorldMask);
        mat.SetShaderParameter(WorldMaskScaleParam, float.IsFinite(worldMaskScale) && worldMaskScale > 0f ? worldMaskScale : 1f / 256f);
        mat.SetShaderParameter(UseTriplanarOverlaysParam, useTriplanarOverlays);

        int layerCount = Math.Min(roleSpec.OverlayLayers.Count, MaxOverlayLayers);
        for (int i = 0; i < MaxOverlayLayers; i++)
        {
            if (i < layerCount)
            {
                Texture2D? layerTex = overlayTextures is not null && i < overlayTextures.Count ? overlayTextures[i] : null;
                ApplyOverlayLayer(mat, i, roleSpec.OverlayLayers[i], variantGrade, layerTex);
            }
            else
            {
                mat.SetShaderParameter(LayerParamTable[i].Enabled, false);
            }
        }

        return mat;
    }

    /// <summary>
    /// Build a configured <see cref="ShaderMaterial"/> directly from a <see cref="DecorResolvedMaterial"/>
    /// (already resolved against a variant by <see cref="DecorThemePack.ResolveMaterial"/>).
    /// </summary>
    public static ShaderMaterial CreateMaterial(
        DecorResolvedMaterial resolved,
        Texture2D? baseTex,
        IReadOnlyList<Texture2D?>? overlayTextures = null,
        Texture2D? blendMaskTex = null,
        Texture2D? normalTex = null,
        Texture2D? glowTex = null,
        float glowEnergy = 0f,
        float alphaCutoff = 0f,
        EditorDecorShaderMode mode = EditorDecorShaderMode.Lit,
        bool useTriplanarOverlays = false,
        bool useWorldMask = false,
        float worldMaskScale = 1f / 256f)
    {
        ArgumentNullException.ThrowIfNull(resolved);

        var tempSpec = new DecorRoleMaterialSpec
        {
            Role = resolved.Role,
            BaseTexture = resolved.BaseTexture,
            BaseGrade = resolved.EffectiveBaseGrade,
            TexScale = resolved.TexScale,
            OverlayLayers = resolved.EffectiveLayers,
        };

        return CreateMaterial(
            tempSpec,
            DecorColorGrade.Identity,
            baseTex,
            overlayTextures,
            blendMaskTex,
            normalTex,
            glowTex,
            glowEnergy,
            alphaCutoff,
            mode,
            useTriplanarOverlays,
            useWorldMask,
            worldMaskScale);
    }

    /// <summary>Apply base colour grading uniforms matching <see cref="DecorColorGrade.ApplyToRgb"/>.</summary>
    public static void ApplyBaseGrade(ShaderMaterial mat, DecorColorGrade grade)
    {
        ArgumentNullException.ThrowIfNull(mat);
        DecorColorGrade g = grade.Clamped();
        mat.SetShaderParameter(TintRgbParam, new Vector3(g.TintRgb.X, g.TintRgb.Y, g.TintRgb.Z));
        mat.SetShaderParameter(HueShiftDegParam, g.HueShiftDeg);
        mat.SetShaderParameter(SaturationParam, g.Saturation);
        mat.SetShaderParameter(ContrastParam, g.Contrast);
        mat.SetShaderParameter(BrightnessParam, g.Brightness);
    }

    /// <summary>Configure one weathering/overgrowth overlay slot (0..2) on <paramref name="mat"/>.</summary>
    public static void ApplyOverlayLayer(
        ShaderMaterial mat,
        int slot,
        DecorMaterialLayerSpec layer,
        DecorColorGrade variantGrade,
        Texture2D? layerTex)
    {
        ArgumentNullException.ThrowIfNull(mat);
        ArgumentNullException.ThrowIfNull(layer);

        OverlayLayerParams lp = GetLayerParams(slot);
        float strength = float.IsFinite(layer.Strength) ? Math.Clamp(layer.Strength, 0f, 1f) : 0f;
        bool active = strength > 1e-4f && layer.Channel != WeatheringChannel.None;
        mat.SetShaderParameter(lp.Enabled, active);
        if (!active)
            return;

        if (layerTex is not null)
            mat.SetShaderParameter(lp.Texture, layerTex);

        mat.SetShaderParameter(lp.ChannelMask, ChannelMaskFor(layer.Channel));
        mat.SetShaderParameter(lp.Emissive, layer.Channel == WeatheringChannel.Emissive);
        mat.SetShaderParameter(lp.Strength, strength);

        float contrast = float.IsFinite(layer.Contrast) && layer.Contrast > 0f
            ? Math.Clamp(layer.Contrast * 0.35f, 0f, 4f)
            : 0.35f;
        mat.SetShaderParameter(lp.HeightContrast, contrast);

        float scale = float.IsFinite(layer.Scale) && layer.Scale > 1e-4f ? layer.Scale : 1f;
        mat.SetShaderParameter(lp.UvScale, scale);
        mat.SetShaderParameter(lp.BlendMode, ShaderBlendModeFor(layer.BlendMode));

        DecorColorGrade g = DecorColorGrade.Compose(layer.Grade, variantGrade);
        mat.SetShaderParameter(lp.TintRgb, new Vector3(g.TintRgb.X, g.TintRgb.Y, g.TintRgb.Z));
        mat.SetShaderParameter(lp.HueShiftDeg, g.HueShiftDeg);
        mat.SetShaderParameter(lp.Saturation, g.Saturation);
        mat.SetShaderParameter(lp.Contrast, g.Contrast);
        mat.SetShaderParameter(lp.Brightness, g.Brightness);
    }

    /// <summary>Bind P3 lightmap &amp; optional deluxemap atlas textures onto a lightmap-atlas decoration material.</summary>
    public static void ApplyLightmapAtlas(
        ShaderMaterial mat,
        Texture2D lightmapTex,
        Texture2D? deluxemapTex = null,
        float encodeRange = 0f)
    {
        ArgumentNullException.ThrowIfNull(mat);
        ArgumentNullException.ThrowIfNull(lightmapTex);

        mat.SetShaderParameter(LightmapTexParam, lightmapTex);
        if (deluxemapTex is not null)
        {
            mat.SetShaderParameter(DeluxemapTexParam, deluxemapTex);
            mat.SetShaderParameter(HasDeluxemapParam, true);
        }
        else
        {
            mat.SetShaderParameter(HasDeluxemapParam, false);
        }
        mat.SetShaderParameter(AtlasEncodeRangeParam, encodeRange > 0f ? encodeRange : 0f);
    }

    /// <summary>
    /// Configure D10 Step 1 Understand cutaway / class-tint mode or D14 "What is solid" diagnostic view on
    /// <paramref name="mat"/> without swapping shaders.
    /// </summary>
    public static void ApplyDiagnosticOverlay(
        ShaderMaterial mat,
        EditorDecorOverlayMode overlayMode,
        Color tintColor,
        bool cutawayEnabled = false,
        float cutawayYMax = 1e9f)
    {
        ArgumentNullException.ThrowIfNull(mat);
        Generalise(mat);
        mat.SetShaderParameter(OverlayModeParam, (int)overlayMode);
        mat.SetShaderParameter(ClassTintColorParam, new Vector4(tintColor.R, tintColor.G, tintColor.B, tintColor.A));
        mat.SetShaderParameter(CutawayEnabledParam, cutawayEnabled);
        mat.SetShaderParameter(CutawayYMaxParam, cutawayYMax);
        SelectClipping(mat);
    }

    /// <summary>The cutaway and the split view cut a mesh open, which <see cref="FixedLitInstance"/> cannot do.
    /// Use the full shader while either is on.</summary>
    private static void SelectClipping(ShaderMaterial mat)
    {
        bool clip = mat.GetShaderParameter(CutawayEnabledParam).AsBool() || mat.GetShaderParameter(SplitWipeEnabledParam).AsBool();
        if (clip && mat.Shader == FixedLitInstance)
        {
            mat.Shader = LitInstance;
            mat.SetMeta(FixedMeta, true);
        }
        else if (!clip && mat.HasMeta(FixedMeta))
        {
            mat.Shader = FixedLitInstance;
            mat.RemoveMeta(FixedMeta);
        }
        if (!clip && mat.GetShaderParameter(OverlayModeParam).AsInt32() == 0) Specialise(mat);
    }

    private static readonly StringName FixedMeta = "decor_fixed";

    /// <summary>
    /// Configure screen-space split-wipe clipping on <paramref name="mat"/> for V-key before/after comparison
    /// (left of <paramref name="splitX"/> discards decoration so Original shows through; right shows Decorated).
    /// </summary>
    public static void ApplySplitWipe(ShaderMaterial mat, bool enabled, float splitX = 0.5f)
    {
        ArgumentNullException.ThrowIfNull(mat);
        Generalise(mat);
        mat.SetShaderParameter(SplitWipeEnabledParam, enabled);
        mat.SetShaderParameter(SplitWipeXParam, DecorCompareState.ClampSplitX(splitX));
        SelectClipping(mat);
    }

    // =============================================================================================
    //  GDShader Source Generation
    // =============================================================================================

    // The authored theme's mask and material response are linear in Forward+.
    // Convert only when the game uses its display-valued 3D buffer. Do not change
    // the whole environment's colour correction (shared with sky, effects and models).
    private const string LitOutput = @"
    vec3 mirrored = vec3(0.);
    if (overlay_mode==0) {
        // Broaden only highlights whose normal varies within the pixel.
        // In particular, a nearly dry rim can otherwise flicker as the camera
        // moves. Clamp the variance at normal seams and thin metallic edges.
        vec3 nx = dFdx(NORMAL), ny = dFdy(NORMAL);
        float variance = min(.17, .5*(dot(nx,nx)+dot(ny,ny)));
        float alpha = ROUGHNESS*ROUGHNESS;
        ROUGHNESS = sqrt(sqrt(min(1.,alpha*alpha+variance)));
    }
    if (overlay_mode==0) {
        // The engine reflects the open sky in every surface. Indoors that turns metal the colour
        // of the horizon, and a ceiling the colour of the ground below it. Reflect the room.
        // Its picture is coarse, so the grain of a surface would tear it into spots: bend the ray with the
        // shape of the surface, and only a little with its grain.
        vec3 even = normalize(mix((VIEW_MATRIX*vec4(wn,.0)).xyz,NORMAL,.24));
        vec3 ray = (INV_VIEW_MATRIX*vec4(reflect(-VIEW,even),.0)).xyz;
        // Rough stone shows no picture of the room, only its light.
        float shine = max(1.-smoothstep(.62,.8,ROUGHNESS),smoothstep(.1,.3,METALLIC));
        vec4 around = vec4(0);
        if (capture_count>0 && shine>0.) around = decor_radiance(v_world_pos,ray,ROUGHNESS)*vec4(1.,1.,1.,shine);
        // A finite lamp has much higher radiance than the sky. Limit its peak
        // smoothly without desaturating the reflected hue.
        vec3 incoming = around.rgb/(1.+.19*max(max(around.r,around.g),around.b));
        vec3 nearby = min(irradiance,vec3(2.2))*.41+decor_bounce*(decor_map_lighting ? .9 : .5);
        vec3 room = mix(nearby,incoming,around.a)*mix(.45,1.,occlusion);
        mirrored = decor_map_lighting && dp_framebuffer>.5 && !OUTPUT_IS_SRGB ? dp_display(room) : room;
#ifndef DECOR_OWN_AMBIENT
        RADIANCE = vec4(mirrored,mix(.86,.97,around.a));
#endif
        if (around.a>0. && wn.y>.59) {
            float grazing = pow(1.-clamp(dot(NORMAL,VIEW),.0,1.),4.);
            float coat = (.018+.17*grazing+.071*wet+.012*METALLIC)*(1.-.83*ROUGHNESS);
            glow += incoming * coat * occlusion * around.a;
        }
    }
    if (vertex_tint && overlay_mode == 0 && UV2.y > 4.5) {
        METALLIC = 0.;
        ROUGHNESS = .81;
        SPECULAR = .22;
    } else if (vertex_tint && overlay_mode == 0 && UV2.y > 3.5) {
        float edge = smoothstep(.3,1.,UV.y);
        float fresnel = 1.0-abs(dot(NORMAL,VIEW));
        // Edge-lit, two-sided tissue. Dense fibres absorb more of the warm
        // backlight, while the thin margin transmits a soft apricot rim.
        float pulp = decor_noise(v_world_pos*.35);
        float thin = clamp(.15+.64*edge+.37*pulp,0.,1.);
        vec3 shell = mix(vec3(.23,.049,.043),vec3(.93,.48,.29),thin);
        float shine = pow(clamp(fresnel,0.,1.),2.);
        // Light that already fell on the skin is dyed by it.
        glow *= mix(vec3(1.),shell*shell*1.3,.9);
        ALBEDO = mix(ALBEDO,shell*shell,.86);
        glow += shell*shell*(.05+(.15+.40*shine)*thin)*(.55+.45*min(irradiance,vec3(1.)));
        ROUGHNESS = .24+.25*pulp;
        SPECULAR = .32;
    } else if (vertex_tint && overlay_mode == 0 && UV2.y > 2.5) {
        float shell = abs(dot(NORMAL, VIEW));
        float embryo = decor_noise(v_world_pos*.24);
        float swirl = decor_noise(v_world_pos*.53+embryo);
        vec3 yolk = mix(COLOR.rgb,vec3(1.0,.56,.25),.33*embryo);
        // The yolk shines through the middle of the sac. The skin stays dark at the rim.
        vec3 lit = yolk*mix(yolk,vec3(1.),.12);
        glow *= mix(lit,vec3(1.),.08)*.55;
        ALBEDO *= mix(lit,vec3(1.),.08)*.8;
        glow += lit * (.07 + .74*pow(shell,2.6) + .17*swirl*shell);
        ROUGHNESS = 0.29;
        SPECULAR = 0.47;
    }
    if (unlit_ambient_floor > 0.0 && overlay_mode == 0) {
        float u_hemi = mix(0.76, 1.05, clamp(wn.y * 0.5 + 0.5, 0.0, 1.0));
        float u_key = 0.86 + 0.18 * clamp(dot(wn, normalize(vec3(0.42, 0.78, 0.46))), -1.0, 1.0);
        glow += final_albedo * clamp(unlit_ambient_floor, 0.0, 1.5) * u_hemi * u_key;
    }
    if ((decor_map_lighting || unlit_ambient_floor > 0.0) && overlay_mode == 0 && dp_framebuffer > 0.5 && !OUTPUT_IS_SRGB) {
        ALBEDO = dp_display(ALBEDO);
        glow = dp_display(glow);
    }
#ifdef DECOR_OWN_AMBIENT
    if (overlay_mode==0) {
        // All that the engine would add beside the lights: the constant light of the scene, and the room in the
        // sheen of the surface. Its own code for that works through every kind of light and mirror.
        vec4 fit = ROUGHNESS*vec4(-1.,-.0275,-.572,.022)+vec4(1.,.0425,1.04,-.04);
        float facing = clamp(dot(NORMAL,VIEW),0.,1.);
        float lobe = min(fit.x*fit.x,exp2(-9.28*facing))*fit.x+fit.y;
        vec2 sheen = vec2(-1.04,1.04)*lobe+fit.zw;
        vec3 f0 = mix(vec3(.16*SPECULAR*SPECULAR),ALBEDO,METALLIC);
        glow += .88*mirrored*(f0*sheen.x+sheen.y*clamp(50.*f0.g,METALLIC,1.)) + own_ambient_light*ALBEDO*(1.-METALLIC)*AO;
    }
#endif
    EMISSION = glow + diag_emission;
}
";

    public static string LitCode => BuildLitCode("");

    /// <summary>The code of <see cref="FixedLitInstance"/>.</summary>
    public static string FixedLitCode => BuildLitCode("#define DECOR_FIXED\n");

    /// <summary>The code of <see cref="CutoutShadowInstance"/>.</summary>
    public const string CutoutShadowCode = @"
shader_type spatial;
render_mode cull_disabled, unshaded;
uniform sampler2D albedo_tex : hint_default_white, repeat_enable, filter_linear_mipmap_anisotropic;
uniform float alpha_cutoff;
uniform vec2 uv_scale = vec2(1.0);
void fragment() {
    if (texture(albedo_tex, UV * uv_scale).a < alpha_cutoff) discard;
}
";

    private static string BuildLitCode(string defines) =>
        "// Vortex Arena D1 colour-graded multi-layer decoration shader (real-time lit). Generated in C#.\n"
        + "shader_type spatial;\n"
        + "render_mode cull_back, depth_draw_opaque;\n"
        + defines
        + CommonUniforms
        + Client.DisplayFramebuffer.ShaderFunctions
        + CommonFunctions
        + StandardVertexStage
        + "\nvoid fragment() {\n"
        + CutawayAndCompositeBlock("UV2")
        + @"    float gloss = (surface_relief || full_material_cover) ? 0.0 : texture(gloss_tex, base_uv).r * (1.0 - coverage);
    ALBEDO = final_albedo * (1.0 - 0.46 * wet);
    float finish_rough = mix(roughness_value - gloss * 0.47, material_rough, material_weight);
    ROUGHNESS = mix(clamp(finish_rough - alloy * 0.39 + (grain - 0.5) * 0.17, 0.18, 0.96), 0.127, wet);
    if (!vertex_tint && has_material_set && wn.y > 0.65) {
        // Raked sunlight on a ramp must leave tread detail visible.
        float satin = paint_style == 1 ? .55 : (paint_style == 6 ? .535 : .485);
        if (floor_plan && (paving == 2 || paving == 8 || paving == 10)) satin = .34;
        ROUGHNESS = max(ROUGHNESS, satin + (grain-.5)*.053 - .28*wet);
        SPECULAR = mix(.29,.38,wet);
    }
    METALLIC = max(max(metallic_value, material_metal), alloy * 0.54) * (1.0 - wet);
    // The transport atlas already includes the sky bounce. Reserve some
    // hemispherical light for the finish, attenuated twice in recesses.
    AO = decor_map_lighting && !OUTPUT_IS_SRGB ? occlusion*(.14+.27*occlusion) : occlusion;
    AO_LIGHT_AFFECT = decor_map_lighting ? 0.08 : 0.48;
    if (overlay_mode == 0) {
        // Widen polished highlights as the view-space pixel footprint grows.
        // Keep the derivatives in uniform control flow and leave the normal,
        // relief and silhouette alone, including at grazing angles.
        if (decor_map_lighting && vertex_tint && has_material_set && !OUTPUT_IS_SRGB) {
            vec3 dx = dFdx(VERTEX), dy = dFdy(VERTEX);
            float footprint = smoothstep(.53,3.1,sqrt(max(dot(dx,dx),dot(dy,dy))));
            float polished = smoothstep(.14,.48,METALLIC);
            if (abs(UV2.y) < .375) {
                ROUGHNESS = max(ROUGHNESS, (.24+.29*footprint)*polished);
            }
        }
        if (!baked_light) {
            vec3 base_n = has_normal_map ? mix(texture(normal_tex, base_uv).rgb, vec3(0.5,0.5,1.0), coverage) : vec3(0.5,0.5,1.0);
            NORMAL = decor_bump(VERTEX, NORMAL, base_uv, base_n, material_normal * (1.0 - wet*.86),
                (dot(final_albedo, DECOR_LUMA_WEIGHTS) * 0.46 + grain * (has_material_set ? 0.036 : 0.19) + relief) * (1.0 - wet));
        }
        if (natural > 0) {
            NORMAL = normalize((VIEW_MATRIX * vec4(ground_normal, 0.0)).xyz);
            ROUGHNESS = max(material_rough, .5) - .3*wet;
            SPECULAR = .3;
        }
    }
    vec3 glow = (overlay_mode == 0 && has_glow_map) ? texture(glow_tex, base_uv).rgb * glow_energy * (1.0-coverage) : vec3(0.0);
    if (overlay_mode == 0) {
        vec3 sky_fill = mix(vec3(1.08,0.9,0.76),vec3(0.85,0.96,1.12),wn.y * 0.5 + 0.5);
        float indirect = mix(0.48,1.0,occlusion);
        vec3 reflected = max(final_albedo, vec3(0.0));
        // Roll off the fill in bright tile and metal highlights. Low-reflectance stone and
        // deep alcoves otherwise collapse to black after the filmic toe and ambient occlusion.
        float lift = 1.0-smoothstep(0.025,0.26,dot(reflected,DECOR_LUMA_WEIGHTS));
        reflected = mix(reflected, sqrt(reflected), (OUTPUT_IS_SRGB ? 0.16 : 0.50) * lift);
        glow += final_albedo * irradiance + reflected * sky_fill * decor_bounce * indirect + layer_glow;
        if (vertex_tint && UV2.y < -0.5)
            glow += decor_fixture(UV2, COLOR.rgb, v_world_pos, abs(dot(NORMAL,VIEW)));
    }
" + LitOutput;

    public static string DoubleSidedLitCode =>
        "// Vortex Arena D1 colour-graded multi-layer decoration shader (double-sided lit foliage/banners). Generated in C#.\n"
        + "shader_type spatial;\n"
        + "render_mode cull_disabled, depth_draw_opaque;\n"
        + CommonUniforms
        + Client.DisplayFramebuffer.ShaderFunctions
        + CommonFunctions
        + StandardVertexStage
        + "\nvoid fragment() {\n"
        + CutawayAndCompositeBlock("UV2")
        + @"    float gloss = (surface_relief || full_material_cover) ? 0.0 : texture(gloss_tex, base_uv).r * (1.0 - coverage);
    ALBEDO = final_albedo * (1.0 - 0.46 * wet);
    float finish_rough = mix(roughness_value - gloss * 0.47, material_rough, material_weight);
    ROUGHNESS = mix(clamp(finish_rough - alloy * 0.39 + (grain - 0.5) * 0.17, 0.18, 0.96), 0.127, wet);
    METALLIC = max(max(metallic_value, material_metal), alloy * 0.54) * (1.0 - wet);
    // The transport atlas already includes the sky bounce. Reserve some
    // hemispherical light for the finish, attenuated twice in recesses.
    AO = decor_map_lighting && !OUTPUT_IS_SRGB ? occlusion*(.14+.27*occlusion) : occlusion;
    AO_LIGHT_AFFECT = decor_map_lighting ? 0.08 : 0.48;
    if (overlay_mode == 0) {
        if (!baked_light) {
            vec3 base_n = has_normal_map ? mix(texture(normal_tex, base_uv).rgb, vec3(0.5,0.5,1.0), coverage) : vec3(0.5,0.5,1.0);
            NORMAL = decor_bump(VERTEX, NORMAL, base_uv, base_n, material_normal * (1.0 - wet*.86),
                (dot(final_albedo, DECOR_LUMA_WEIGHTS) * 0.46 + grain * (has_material_set ? 0.036 : 0.19) + relief) * (1.0 - wet));
        }
    }
    vec3 glow = (overlay_mode == 0 && has_glow_map) ? texture(glow_tex, base_uv).rgb * glow_energy * (1.0-coverage) : vec3(0.0);
    if (vertex_tint && UV2.y > 0.75 && overlay_mode == 0) {
        if (dot(NORMAL,VIEW)<0.) NORMAL = -NORMAL;
        float rim = pow(1.0 - abs(clamp(dot(NORMAL, VIEW), -1.0, 1.0)), 2.5);
        glow += final_albedo * (0.13 + 0.38 * rim);
    }
    if (overlay_mode == 0) {
        vec3 sky_fill = mix(vec3(1.08,0.9,0.76),vec3(0.85,0.96,1.12),wn.y * 0.5 + 0.5);
        float indirect = mix(0.48,1.0,occlusion);
        vec3 reflected = max(final_albedo, vec3(0.0));
        // Roll off the fill in bright tile and metal highlights. Low-reflectance stone and
        // deep alcoves otherwise collapse to black after the filmic toe and ambient occlusion.
        float lift = 1.0-smoothstep(0.025,0.26,dot(reflected,DECOR_LUMA_WEIGHTS));
        reflected = mix(reflected, sqrt(reflected), (OUTPUT_IS_SRGB ? 0.16 : 0.50) * lift);
        glow += final_albedo * irradiance + reflected * sky_fill * decor_bounce * indirect + layer_glow;
        if (vertex_tint && UV2.y < -0.5)
            glow += decor_fixture(UV2, COLOR.rgb, v_world_pos, abs(dot(NORMAL,VIEW)));
    }
    // A moving leaf receives the local light. Do not add a self-lit silhouette.
    if (decor_map_lighting && vertex_tint && UV2.y > 0.75 && overlay_mode == 0) {
        // The foliage uses the same low-frequency light as the surrounding stone.
        // Keep both sides diffuse and avoid wet metal highlights on leaf blades.
        METALLIC = 0.0;
        ROUGHNESS = max(ROUGHNESS, 0.68);
        glow = final_albedo * (irradiance * 0.76 + decor_bounce * occlusion * 0.12);
        if (UV2.y > 1.5 && UV2.y < 2.5) {
            float rim = pow(1.-clamp(abs(dot(NORMAL,VIEW)),.0,1.),2.);
            float thin = smoothstep(.025,.43,abs(UV.y-.5));
            float back = FRONT_FACING ? .051 : .17;
            vec3 leaf_light = vec3(1.37,1.,.46)*(back+(.29+.43*rim)*thin);
            glow += final_albedo * leaf_light * (.34+irradiance*1.27);
            ROUGHNESS = .48+.13*thin;
        } else if (UV2.y > 2.5 && UV2.y < 4.5) {
            glow += final_albedo * vec3(.17,.053,.029);
        }
        SPECULAR = 0.16;
    }
" + LitOutput;

    public static string TranslucentGlassCode =>
        "// Vortex Arena D17 colour-graded translucent stained-glass decoration shader. Generated in C#.\n"
        + "shader_type spatial;\n"
        + "render_mode cull_disabled, depth_draw_never, blend_mix;\n"
        + CommonUniforms
        + CommonFunctions
        + StandardVertexStage
        + "\nvoid fragment() {\n"
        + CutawayAndCompositeBlock("UV2")
        + @"    ALBEDO = final_albedo;
    ALPHA = clamp(glass_alpha * base_sample.a, 0.05, 0.95);
    ROUGHNESS = 0.16;
    METALLIC = 0.05;
    vec3 glass_glow = overlay_mode == 0 ? final_albedo * 0.28 : vec3(0.0);
    vec3 glow = overlay_mode == 0 ? texture(glow_tex, base_uv).rgb * glow_energy * (1.0-coverage) : vec3(0.0);
    EMISSION = glass_glow + glow + diag_emission;
}
";

    public static string FlatCode =>
        "// Vortex Arena D1 colour-graded multi-layer decoration shader (flat/unshaded). Generated in C#.\n"
        + "shader_type spatial;\n"
        + "render_mode cull_back, depth_draw_opaque, unshaded;\n"
        + CommonUniforms
        + CommonFunctions
        + StandardVertexStage
        + "\nvoid fragment() {\n"
        + CutawayAndCompositeBlock("UV2")
        + @"    ALBEDO = final_albedo + diag_emission;
}
";

    public static string LightmapAtlasCode =>
        "// Vortex Arena D1 colour-graded multi-layer decoration shader (P3 lightmap atlas UV2 + CUSTOM1.xy blend mask). Generated in C#.\n"
        + "shader_type spatial;\n"
        + "render_mode cull_back, depth_draw_opaque, ambient_light_disabled;\n"
        + CommonUniforms
        + Vmap.EditorWorldShader.OriginalLightFunctions
        + AtlasUniforms
        + CommonFunctions
        + AtlasVertexStage
        + "\nvoid fragment() {\n"
        + CutawayAndCompositeBlock("v_blend_uv")
        + @"    ALBEDO = final_albedo;
    ROUGHNESS = roughness_value;
    METALLIC = metallic_value;

    if (overlay_mode == 2) {
        EMISSION = final_albedo + diag_emission;
    } else {
        vec3 stored = max(texture(lightmap_tex, UV2).rgb, vec3(0.0));
        float decode_range = atlas_encode_range > 0.0 ? atlas_encode_range : editor_bake_range;
        vec3 baked = pow(stored * stored * decode_range, vec3(editor_bake_gamma)) * editor_bake_scale;

        if (has_deluxemap && normal_strength > 0.0 && editor_deluxe > 0.0 && overlay_mode == 0) {
            vec3 nm = texture(normal_tex, base_uv).xyz * 2.0 - 1.0;
            nm.xy *= normal_strength;
            vec3 n_view = normalize(TANGENT * nm.x + BINORMAL * nm.y + NORMAL * nm.z);
            vec3 n_world = normalize((INV_VIEW_MATRIX * vec4(n_view, 0.0)).xyz);
            vec3 flat_world = normalize((INV_VIEW_MATRIX * vec4(NORMAL, 0.0)).xyz);

            vec3 dq = texture(deluxemap_tex, UV2).rgb * 2.0 - 1.0;
            vec3 dg = vec3(dq.x, dq.z, -dq.y);
            float dg_len = length(dg);
            vec3 ldir = dg_len > 1e-4 ? dg / dg_len : flat_world;

            float nd_flat = max(dot(flat_world, ldir), 0.0) + DELUXE_SOFT;
            float nd_px = max(dot(n_world, ldir), 0.0) + DELUXE_SOFT;
            float k = clamp(nd_px / nd_flat, DELUXE_FLOOR, DELUXE_CEIL);
            baked *= mix(1.0, k, editor_deluxe);
        }

        vec3 glow = overlay_mode == 0 ? texture(glow_tex, base_uv).rgb * glow_energy * (1.0-coverage) : vec3(0.0);
        EMISSION = original_light(final_albedo, baked + vec3(editor_bake_ambient), glow) + diag_emission;
        ALBEDO = final_albedo;
    }
}
";

    private const string CommonUniforms = @"
// Base albedo & colour grading (matches DecorColorGrade.ApplyToRgb)
uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
uniform vec2 uv_scale = vec2(1.0, 1.0);
uniform float alpha_cutoff = 0.0;
uniform float roughness_value = 0.88;
uniform float metallic_value = 0.0;

uniform vec3 tint_rgb = vec3(1.0, 1.0, 1.0);
uniform float hue_shift_deg = 0.0;
uniform float saturation = 1.0;
uniform float contrast = 1.0;
uniform float brightness = 1.0;

uniform sampler2D normal_tex : hint_normal;
uniform float normal_strength = 0.0;
uniform sampler2D glow_tex : source_color, hint_default_black;
uniform float glow_energy = 0.0;
uniform float unlit_ambient_floor = 0.0;
uniform sampler2D decor_lighting_tex : hint_default_black, filter_linear, repeat_disable;
uniform sampler2D gloss_tex : hint_default_black, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D finish_tex : source_color, hint_default_black, filter_linear_mipmap_anisotropic;
uniform sampler2D color_metal : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D relief_map : hint_default_black, filter_linear_mipmap_anisotropic, repeat_enable;
uniform bool has_material_set = false;
uniform int finish_family = 0;
uniform float finish_pitch = 128.0;
uniform float finish_detail = 0.0;
uniform vec3 finish_accent = vec3(1.0);
uniform bool decor_map_lighting = false;
uniform sampler3D contact_light : filter_linear, repeat_disable;
uniform vec3 contact_scale = vec3(0.0);
uniform vec3 contact_offset = vec3(0.0);
varying flat int support_kind;
uniform int paint_style = 0;
uniform float order_rail = 0.0;
uniform int jamb_count = 0;
uniform vec4 jamb_centres[12];
uniform vec4 jamb_axes[12];
varying flat int pipe_axis;
uniform sampler2D surroundings : filter_linear_mipmap, repeat_enable;
uniform sampler3D noise_vol : filter_linear, repeat_enable;
uniform vec4 capture_centres[16];
uniform float capture_rows[16];
uniform float capture_inv_rows = 1.0;
uniform bool baked_light = false;
uniform bool own_ambient = false;
uniform vec3 own_ambient_light = vec3(0.0);
uniform int capture_count = 0;
uniform bool surface_relief = false;
uniform bool glazed = false;
uniform bool ravine = false;
uniform bool boughs = false;
uniform bool surface_attributes = false;
uniform sampler2D weather_atlas : filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec3 weather_amount = vec3(0.0);
uniform vec3 wall_pigment = vec3(0.0);
uniform vec3 paint_levels = vec3(-1000000.);
uniform vec3 landing_z = vec3(0.0);
uniform bool surface_levels = false;
uniform bool full_material_cover = false;
uniform bool has_normal_map = true;
uniform bool has_glow_map = true;
// 1 for rock, 2 for loose soil, 0 for anything built. How far up a slope soil lies, and how coarse it is.
uniform int natural = 0;
uniform vec2 ground_lay = vec2(0.0);
uniform vec3 deck_pigment = vec3(0.0);
// Distance to the nearest wall or drop around every flat floor and ceiling. Shares the sampler of the normal map,
// which a generated material never has.
uniform bool floor_plan = false;
uniform int paving = 0;
uniform vec3 tile_pigment = vec3(0.0);
uniform vec3 inlay_pigment = vec3(0.0);
varying vec4 v_plan;
uniform vec3 apron_pigment = vec3(0.0);
uniform vec3 edge_pigment = vec3(0.0);
uniform vec3 decor_bounce = vec3(0.0);
uniform vec3 weather_seed = vec3(0.0);
uniform bool vertex_tint = false;

// 4-channel linear RGBA weathering/overgrowth blend mask (R=Dirt/Grime, G=Wear/Rust, B=Damp/Frost, A=Moss/Vines)
uniform sampler2D blend_mask_tex : hint_default_black, filter_linear, repeat_disable;
uniform bool use_world_mask = false;
uniform float world_mask_scale = 0.00390625;
uniform bool use_triplanar_overlays = false;

// Overlay layer 0
uniform bool layer0_enabled = false;
uniform bool layer0_emissive = false;
uniform sampler2D layer0_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
uniform vec4 layer0_channel_mask = vec4(1.0, 0.0, 0.0, 0.0);
uniform float layer0_strength = 0.0;
uniform float layer0_height_contrast = 0.35;
uniform float layer0_uv_scale = 1.0;
uniform int layer0_blend_mode = 0;
uniform vec3 layer0_tint_rgb = vec3(1.0, 1.0, 1.0);
uniform float layer0_hue_shift_deg = 0.0;
uniform float layer0_saturation = 1.0;
uniform float layer0_contrast = 1.0;
uniform float layer0_brightness = 1.0;

// Overlay layer 1
uniform bool layer1_enabled = false;
uniform bool layer1_emissive = false;
uniform sampler2D layer1_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
uniform vec4 layer1_channel_mask = vec4(0.0, 1.0, 0.0, 0.0);
uniform float layer1_strength = 0.0;
uniform float layer1_height_contrast = 0.35;
uniform float layer1_uv_scale = 1.0;
uniform int layer1_blend_mode = 0;
uniform vec3 layer1_tint_rgb = vec3(1.0, 1.0, 1.0);
uniform float layer1_hue_shift_deg = 0.0;
uniform float layer1_saturation = 1.0;
uniform float layer1_contrast = 1.0;
uniform float layer1_brightness = 1.0;

// Overlay layer 2
uniform bool layer2_enabled = false;
uniform bool layer2_emissive = false;
uniform sampler2D layer2_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
uniform vec4 layer2_channel_mask = vec4(0.0, 0.0, 0.0, 1.0);
uniform float layer2_strength = 0.0;
uniform float layer2_height_contrast = 0.35;
uniform float layer2_uv_scale = 1.0;
uniform int layer2_blend_mode = 0;
uniform vec3 layer2_tint_rgb = vec3(1.0, 1.0, 1.0);
uniform float layer2_hue_shift_deg = 0.0;
uniform float layer2_saturation = 1.0;
uniform float layer2_contrast = 1.0;
uniform float layer2_brightness = 1.0;

// D10 Understand view (class tint + cutaway) & D14 What-is-solid diagnostic mode
uniform int overlay_mode = 0;
uniform vec4 class_tint_color = vec4(1.0, 1.0, 1.0, 0.0);
uniform bool cutaway_enabled = false;
uniform float cutaway_y_max = 1000000000.0;

// D17 Split-wipe compare (V key) & stained-glass alpha
uniform bool split_wipe_enabled = false;
uniform float split_wipe_x = 0.5;
uniform float glass_alpha = 0.62;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
";

    private const string AtlasUniforms = @"
uniform sampler2D lightmap_tex : hint_default_black, filter_linear, repeat_disable;
uniform sampler2D deluxemap_tex : hint_default_black, filter_linear, repeat_disable;
uniform bool has_deluxemap = false;
uniform float atlas_encode_range = 0.0;

varying vec2 v_blend_uv;

global uniform float editor_bake_scale;
global uniform float editor_bake_ambient;
global uniform float editor_bake_gamma;
global uniform float editor_bake_range;
global uniform float editor_deluxe;

const float DELUXE_FLOOR = 0.55;
const float DELUXE_CEIL = 1.6;
const float DELUXE_SOFT = 0.25;
";

    private const string CommonFunctions = @"
const vec3 DECOR_LUMA_WEIGHTS = vec3(0.2126, 0.7152, 0.0722);
const vec3 DECOR_GREY_AXIS = vec3(0.57735027, 0.57735027, 0.57735027);

// Exact GPU twin of DecorColorGrade.ApplyToRgb (Rodrigues hue rotation + Rec.709 saturation).
vec3 decor_apply_color_grade(
    vec3 rgb,
    vec3 g_tint,
    float g_hue_deg,
    float g_sat,
    float g_contrast,
    float g_bright) {
    vec3 c = rgb * g_tint;
    if (abs(g_hue_deg) > 0.00001) {
        float rad = radians(g_hue_deg);
        float cos_a = cos(rad);
        float sin_a = sin(rad);
        float k_dot_c = dot(DECOR_GREY_AXIS, c);
        c = c * cos_a + cross(DECOR_GREY_AXIS, c) * sin_a + DECOR_GREY_AXIS * (k_dot_c * (1.0 - cos_a));
    }
    if (abs(g_sat - 1.0) > 0.00001) {
        float luma = dot(c, DECOR_LUMA_WEIGHTS);
        c = vec3(luma) + (c - vec3(luma)) * g_sat;
    }
    if (abs(g_contrast - 1.0) > 0.00001) {
        // A display-space 0.5 pivot in linear light crushes the shadow colours.
        // A power curve on luminance preserves hue and keeps detail below middle grey.
        float pivot = OUTPUT_IS_SRGB ? 0.46 : 0.18;
        float ratio = clamp(dot(c, DECOR_LUMA_WEIGHTS) / pivot, 0.025, 4.0);
        c *= pow(ratio, g_contrast - 1.0);
    }
    if (abs(g_bright - 1.0) > 0.00001) {
        c *= g_bright;
    }
    return clamp(c, vec3(0.0), vec3(1.0));
}

// Dominant-axis planar UV projection for world-space mask or seamless triplanar overlays.
vec2 decor_box_uv(vec3 wpos, vec3 wnorm, float scale) {
    vec3 an = abs(wnorm);
    if (an.y >= an.x && an.y >= an.z) {
        return vec2(wpos.x, wpos.z) * scale;
    }
    if (an.x >= an.z) {
        return vec2(wpos.z, -wpos.y) * scale;
    }
    return vec2(wpos.x, -wpos.y) * scale;
}

// Short relief trace using diffuse luminance as a height estimate for legacy
// materials. Fade before minification and at grazing angles to avoid UV swimming.
vec2 decor_relief(vec2 uv, vec3 eye, vec3 n, float distance_to_eye) {
    vec2 dx = dFdx(uv), dy = dFdy(uv);
    float cosine = abs(dot(eye, n));
    float weight = (1.0 - smoothstep(100.0, 340.0, distance_to_eye))
        * smoothstep(0.15, 0.5, cosine);
    if (weight < 0.01) return uv;
    vec2 step_uv = decor_box_uv(eye, n, 0.007 * weight) / (6.0 * max(cosine, 0.25));
    vec2 cursor = uv + step_uv * 3.0;
    float last = 1.0;
    for (int k = 0; k <= 6; k++) {
        vec3 sample_rgb = textureGrad(albedo_tex, cursor, dx, dy).rgb;
        float height = dot(sample_rgb, DECOR_LUMA_WEIGHTS);
        if (!OUTPUT_IS_SRGB) height = sqrt(max(height, 0.0));
        float delta = 1.0 - float(k) / 6.0 - height;
        if (delta <= 0.0) {
            return cursor + step_uv * clamp(-delta / max(0.0001, last - delta), 0.0, 1.0);
        }
        last = delta;
        cursor -= step_uv;
    }
    return uv;
}

// Continuous, normalized three-plane sampling. Avoid the old 45-degree seam on vaults. A wall or a floor lies in
// one of the planes, so it reads the texture once. The caller hands over the screen gradients of p, taken outside
// of any branch.
vec4 decor_triplanar(sampler2D tex, vec3 p, vec3 dx, vec3 dy, vec3 n) {
    vec3 w = n * n;
    w = max(w * w - .008, vec3(0.0));
    w /= dot(w, vec3(1.0));
    vec4 sum = vec4(0.0);
    if (w.x > 0.0) sum += textureGrad(tex, vec2(p.z, -p.y), vec2(dx.z, -dx.y), vec2(dy.z, -dy.y)) * w.x;
    if (w.y > 0.0) sum += textureGrad(tex, p.xz, dx.xz, dy.xz) * w.y;
    if (w.z > 0.0) sum += textureGrad(tex, vec2(p.x, -p.y), vec2(dx.x, -dx.y), vec2(dy.x, -dy.y)) * w.z;
    return sum;
}

// How much of a layer shows here. Where it is nothing, its textures are not read.
float decor_layer_weight(vec4 mask_sample, vec4 channel_mask, float strength) {
    float mask_sum = channel_mask.r + channel_mask.g + channel_mask.b + channel_mask.a;
    float raw_w = mask_sum > 0.0 ? dot(mask_sample, channel_mask) : 1.0;
    // A coat too thin to see is not worth its pictures.
    return clamp(raw_w * clamp(strength, 0.0, 1.0) * 1.03 - .03, 0.0, 1.0);
}

float decor_hash(vec3 q) {
    q = fract(q * vec3(0.1031, 0.1030, 0.0973));
    q += dot(q, q.yxz + 33.33);
    return fract((q.x + q.y) * q.z);
}

float decor_noise(vec3 p) {
    vec3 i = floor(p);
    vec3 f = p - i;
    f = f * f * (3.0 - 2.0 * f);
    // Hardware trilinear on a 64^3 tileable R8 volume (fits in L1 cache) replaces 8 integer hashes and 7 lerps.
    return textureLod(noise_vol, (i + f + 0.5) * 0.015625, 0.0).r;
}

// The grate casts its own shadows. The fuel bed has a fixed crust and
// narrow fissures that brighten at different times. Lose the high frequency
// contrast before individual coals get too small to resolve in motion.
vec3 decor_fixture(vec2 mark, vec3 base, vec3 p, float facing) {
    if (mark.y < -2.5) {
        vec2 q = p.xz * vec2(.18,.23);
        float footprint = length(fwidth(q));
        float crust = decor_noise(p*.38);
        q += .37*(crust-.5);
        vec2 site = floor(q);
        float nearest = 4., second = 4.;
        for (int x=-1; x<=1; x++) {
            for (int y=-1; y<=1; y++) {
                vec2 cell = site+vec2(float(x),float(y));
                vec2 d = cell-q+.09+.82*vec2(decor_hash(vec3(cell,1.)),decor_hash(vec3(cell,3.)));
                float r = dot(d,d);
                second = min(second,max(nearest,r));
                nearest = min(nearest,r);
            }
        }
        float joint = sqrt(second)-sqrt(nearest);
        float seam = 1.-smoothstep(.035,.22+min(.21,footprint),joint);
        float fire = decor_noise(vec3(p.xz*.073,TIME*.63));
        float coal = .025+smoothstep(.21,.75,.58*crust+.42*fire)*.46;
        float heat = mix(coal,.81+.61*fire,seam)*(.28+1.14*fire);
        heat = mix(heat,.69,smoothstep(.24,.78,footprint))*(.61+.49*base.r);
        return vec3(2.9*heat,.47*heat*heat,.03*heat*heat*heat);
    }
    // A hot core inside coloured glass. The edge turns away from the eye, where the glass is
    // thicker, so it keeps the hue of the lamp and the shape stays legible at full brightness.
    float strength = max(max(base.r,base.g),max(base.b,.001));
    vec3 tint = base/strength;
    float core = smoothstep(.12,.93,facing);
    vec3 glass = tint*mix(tint,vec3(1.),.22);
    float level = min(1.,strength)*(.91+.15*mark.x);
    return mix(glass*.62,mix(tint,vec3(1.),.19)*1.06,core)*level*(.93+.13*decor_noise(p*.56));
}

// At the midpoint of a rounded wall, switching box faces both jumps to
// unrelated texels and takes a screen derivative across the cut. Blend two
// independent projections here. Keep the cheaper single lookup on axis walls.
float decor_wall_mix(vec3 n) {
    if (abs(n.y) >= .55) return 0.0;
    return smoothstep(-.51,.51,abs(n.x)-abs(n.z));
}

// Distance inside a four-pointed star. The side of the axis tells the lit half of a point from the dark one.
float decor_star(vec2 q, float tip, float notch, out float side) {
    float turn = atan(q.y,q.x+1e-5);
    turn -= floor(turn/1.5707963+.5)*1.5707963;
    side = sign(turn);
    vec2 p = length(q)*vec2(cos(turn),abs(sin(turn)));
    vec2 e = notch*vec2(.70710678)-vec2(tip,0.);
    return dot(p-vec2(tip,0.),normalize(vec2(-e.y,e.x)));
}

// Place of a point in the paving: distance to the nearest joint, a number for each stone, the share of the second
// colour, the coordinates along and across its grain, and the height of the face.
void decor_paving(vec2 q, out float joint, out float id, out float second, out vec2 along, out float face) {
    joint = 100.;
    id = .5;
    second = 0.;
    along = q;
    face = 0.;
    if (paving == 10 || paving == 4 || paving == 5) q = vec2(q.x+q.y,q.y-q.x)*.70710678;
    if (paving == 1) {
        // Coursed flags in two heights and random lengths.
        float band = floor(q.y/84.), y = q.y-band*84.;
        bool tall = y > 34.;
        float row = band*2.+(tall ? 1. : 0.);
        vec2 size = tall ? vec2(112.,50.) : vec2(82.,34.);
        if (tall) y -= 34.;
        float x = q.x+size.x*decor_hash(vec3(row,3.1,7.7));
        float n = floor(x/size.x);
        x -= n*size.x;
        float cut = size.x*mix(.36,.64,decor_hash(vec3(n,row,2.3)));
        float part = step(cut,x);
        joint = min(min(y,size.y-y),min(min(x,size.x-x),abs(x-cut)));
        id = decor_hash(vec3(n*2.+part,row,1.3));
        second = step(.66,decor_hash(vec3(n*2.+part,row,9.4)));
    } else if (paving == 2 || paving == 10) {
        float size = paving == 2 ? 48. : 42.;
        vec2 c = floor(q/size+.5);
        vec2 f = abs(q-c*size);
        joint = size*.5-max(f.x,f.y);
        id = decor_hash(vec3(c,1.3));
        second = mod(c.x+c.y,2.);
    } else if (paving == 3) {
        const float size = 40.;
        vec2 r = vec2(size,size*1.7320508), h = r*.5;
        vec2 a = mod(q,r)-h, b = mod(q-h,r)-h;
        vec2 g = dot(a,a) < dot(b,b) ? a : b;
        vec2 e = abs(g);
        joint = size*.5-max(e.x*.5+e.y*.8660254,e.x);
        vec2 c = floor((q-g)/h+.5);
        id = decor_hash(vec3(c,1.3));
        second = step(mod(floor((c.x-3.*c.y)*.5+.5),3.),.5);
    } else if (paving == 4 || paving == 5 || paving == 6) {
        // A strip of L cells turns at right angles to its neighbours.
        float size = paving == 6 ? 46. : (paving == 5 ? 12. : 11.);
        float len = paving == 6 ? 2. : 4.;
        vec2 c = floor(q/size), f = q-c*size;
        float r = mod(c.x-c.y,2.*len);
        if (r < len-.5) {
            along = vec2(r*size+f.x,f.y);
            c.x -= r;
        } else {
            r = 2.*len-1.-r;
            along = vec2(r*size+f.y,f.x);
            c.y -= r;
            second = 1.;
        }
        joint = min(min(along.x,len*size-along.x),min(along.y,size-along.y));
        id = decor_hash(vec3(c,1.3+second));
        face = along.y/size;
    } else if (paving == 7) {
        const vec2 size = vec2(96.,64.);
        vec2 c = floor(q/size+.5), f = size*.5-abs(q-c*size);
        joint = min(min(f.x,f.y),(f.x+f.y-3.)*.7071);
        id = decor_hash(vec3(c,1.3));
        second = step(.72,decor_hash(vec3(c,9.4)));
        face = length(f-vec2(6.));
    } else if (paving == 8) {
        vec2 c = floor(q/48.+.5), f = abs(q-c*48.);
        float k = f.x+f.y-35.;
        if (k > 0.) {
            c = floor(q/48.)+.5;
            joint = k*.7071;
            second = 1.;
        } else joint = min(24.-max(f.x,f.y),-k*.7071);
        id = decor_hash(vec3(c*2.,1.3));
    } else if (paving == 9) {
        vec2 st = q/27., c = floor(st), f = st-c, best = vec2(0.);
        float first = 9., next = 9.;
        for (int x=-1; x<=1; x++) for (int y=-1; y<=1; y++) {
            vec2 g = vec2(float(x),float(y));
            vec2 o = g-f+.5+.36*(vec2(decor_hash(vec3(c+g,2.1)),decor_hash(vec3(c+g,5.7)))*2.-1.);
            float d = dot(o,o);
            if (d < first) { next = first; first = d; best = c+g; }
            else next = min(next,d);
        }
        joint = (sqrt(next)-sqrt(first))*13.5;
        id = decor_hash(vec3(best,1.3));
        second = step(.6,decor_hash(vec3(best,9.4)));
        face = 1.-min(1.,first*1.8);
    } else if (paving == 11 || paving == 14) {
        float size = paving == 11 ? 14. : 18.;
        float row = floor(q.y/size), y = q.y-row*size;
        float x = q.x+176.*decor_hash(vec3(row,3.1,7.7));
        float n = floor(x/176.);
        x -= n*176.;
        along = vec2(x,y);
        joint = min(min(y,size-y),min(x,176.-x));
        id = decor_hash(vec3(n,row,1.3));
        second = step(.6,decor_hash(vec3(n,row,9.4)));
        // Boards rest on beams.
        if (paving == 14) face = 7.-abs(q.x-floor(q.x/144.+.5)*144.);
    } else if (paving == 12) {
        vec2 c = floor(q/128.+.5), f = 64.-abs(q-c*128.);
        face = min(f.x,f.y)-10.;
        joint = min(abs(face),abs(face-7.));
        id = decor_hash(vec3(c,1.3));
        second = smoothstep(6.8,7.2,face);
    } else if (paving == 13) {
        const vec2 size = vec2(120.,60.);
        vec2 c = floor(q/size+.5), f = size*.5-abs(q-c*size);
        joint = min(f.x,f.y);
        id = decor_hash(vec3(c,1.3));
        second = step(.7,decor_hash(vec3(c,9.4)));
        face = length(f-vec2(5.));
    }
}

// Paints a floor or ceiling from its plan: a border along the walls and drops with a metal inlay, a field of paving
// and, in the middle of a large floor, a rose.
vec3 decor_floor(vec4 survey, vec2 q, bool top, float macro, float joint, float id, float second, vec2 along, float face,
        inout float rough, inout float metallic, inout float relief, inout float shade) {
    float aa = max(.1,.5*length(fwidth(q)));
    float d = survey.r*127.5;
    vec3 stone = mix(deck_pigment,tile_pigment,mix(second,.45,smoothstep(5.,16.,aa)));
    float near = 1.-smoothstep(1.4,6.,aa);
    stone *= 1.+(.34*(id-.5)+.12*(macro-.5))*mix(.4,1.,near);
    bool wood = paving == 5 || paving == 11 || paving == 14;
    bool polished = paving == 2 || paving == 8 || paving == 10;
    float kerf = paving == 9 ? 1.7 : (wood ? .34 : (polished ? .3 : (paving == 7 ? .5 : .62)));
    float line = (1.-smoothstep(kerf-aa*.5,kerf+aa,joint))*min(1.,kerf*2.4/aa);
    float bevel = (1.-smoothstep(kerf,kerf+(polished ? .9 : 1.9)+aa,joint))*near;
    float lift = 0.;
    rough = polished ? .20+.13*id+.1*macro : clamp(rough*.8+.12*(id-.5),.34,.9);
    metallic = 0.;
    if (paving == 6) {
        // Woven rush with a dark cloth binding on the long sides.
        float weave = sin(along.y*5.2)*(1.-smoothstep(.12,.5,aa));
        float hem = 1.-smoothstep(2.4-aa*.5,2.6+aa*.5,min(along.y,46.-along.y));
        stone *= 1.+.10*weave;
        stone = mix(stone,vec3(.018,.02,.026),hem*.92);
        lift += .05*weave*(1.-hem);
        rough = .82;
    } else if (paving == 7) {
        // Pressed tread, clear of the seams, and a screw in each corner.
        metallic = .34;
        rough = .47+.16*(id-.5)+.12*(macro-.5);
        vec2 t = q/vec2(22.,5.);
        float u = abs(fract(t.x)-.5);
        float fade = 1.-smoothstep(.12,.42,length(fwidth(t)));
        float bar = abs(fract(t.y+u*2.85)-.5);
        float land = smoothstep(.02,.06,u)*(1.-smoothstep(.43,.48,u))*smoothstep(6.,9.,joint)*(1.-second);
        float ridge = fade*land*(1.-smoothstep(.06,.17,bar));
        float screw = (1.-smoothstep(1.7-aa*.5,1.9+aa*.5,face))*near;
        stone *= 1.+.32*ridge+.5*screw;
        lift += .16*ridge+.22*screw;
        rough -= .1*ridge;
    } else if (paving == 9) {
        lift += .5*face*near;
        stone *= .66+.5*face;
    } else if (wood) {
        float ring = decor_noise(vec3(along.x*.05,along.y*1.1,id*91.));
        stone *= .74+.5*ring*mix(.5,1.,near);
        rough = .42+.2*ring;
    } else if (paving == 12) {
        // Coffers sink in two steps between beams.
        stone = mix(apron_pigment*(.86+.16*macro),stone,smoothstep(-.3,.3,face));
        shade *= mix(1.,mix(.5,1.,smoothstep(0.,26.,face)),step(0.,face));
        lift -= .5*smoothstep(-.6,.6,face)+.4*smoothstep(6.4,7.6,face);
        line *= .8;
    } else if (paving == 13) {
        metallic = .12;
        stone *= 1.-.45*(1.-smoothstep(1.2-aa*.5,1.5+aa*.5,face))*near;
    }
    if (paving == 14) {
        float beam = smoothstep(-aa*.5,aa*.5,face);
        stone = mix(stone,apron_pigment*(.8+.2*macro),beam);
        shade *= mix(mix(.55,1.,smoothstep(0.,-14.,face)),1.,beam);
        line *= 1.-beam;
        lift += .5*beam;
    }
    stone *= 1.-(paving == 9 ? .8 : (wood ? .72 : .66))*line;
    lift -= .34*bevel+.14*line;

    float radius = survey.a*255., r = length(q);
    if (top && radius > 40. && r < radius+aa) {
        // The rose belongs to the middle of the space and takes its colours from the paving around it.
        float ring = radius-8., side, minor;
        vec3 dark = tile_pigment, pale = deck_pigment;
        if (dot(pale,vec3(1.)) < dot(dark,vec3(1.))) { dark = deck_pigment; pale = tile_pigment; }
        vec3 rose = mix(dark,inlay_pigment,.24);
        float cut = 100.;
        if (paving == 3 || paving == 4 || paving == 5) {
            float t = atan(q.y,q.x+1e-5)*2.5464791, wedge = fract(t);
            float ray = step(.5,wedge)*step(ring*.3,r)*step(r,ring*.9);
            rose = mix(rose,pale,ray);
            cut = min(min(abs(wedge-.5),min(wedge,1.-wedge))*r/2.5464791,min(abs(r-ring*.3),abs(r-ring*.9)));
            if (r < ring*.3) cut = abs(r-ring*.3);
        } else {
            float b = decor_star(vec2(q.x+q.y,q.y-q.x)*.70710678,ring*.72,ring*.36,minor);
            float a = decor_star(q,ring*.97,ring*.27,side);
            if (b < 0.) rose = mix(apron_pigment,pale,.35)*(minor > 0. ? 1. : .62);
            if (a < 0.) rose = pale*(side > 0. ? 1.12 : .58);
            cut = a < 0. ? -a : min(a,abs(b));
        }
        float core = ring*.13;
        if (r < core) rose = inlay_pigment;
        rose = mix(rose,apron_pigment*.8,smoothstep(ring-aa*.5,ring+aa*.5,r));
        rose *= 1.-.6*(1.-smoothstep(.3-aa*.5,.3+aa,cut))*min(1.,.8/aa);
        float hoop = min(min(abs(r-core),abs(r-ring)),abs(r-radius+1.));
        float brass = (1.-smoothstep(.8-aa*.5,.8+aa*.5,hoop))*min(1.,1.6/aa);
        rose = mix(rose,edge_pigment*.8,brass);
        float inside = 1.-smoothstep(radius-aa*.5,radius+aa*.5,r);
        stone = mix(stone,rose*(.9+.2*macro),inside);
        lift = mix(lift,.12*brass,inside);
        rough = mix(rough,mix(.24+.1*macro,.3,brass),inside);
        metallic = mix(metallic,.75*brass,inside);
    }

    float width = top ? 22. : 15.;
    float strip = 1.-smoothstep(width-aa*.5,width+aa*.5,d);
    vec3 edging = apron_pigment*(.80+.24*macro);
    stone = mix(stone,edging,strip);
    rough = mix(rough,polished ? .30 : .55,strip);
    metallic *= 1.-strip;
    lift *= 1.-strip;
    if (top) {
        float gap = abs(d-width-1.);
        float brass = (1.-smoothstep(1.-aa*.5,1.+aa*.5,gap))*min(1.,2./aa);
        float slot = (1.-smoothstep(1.7-aa*.5,1.7+aa,gap))*min(1.,2./aa);
        stone = mix(stone*(1.-.6*slot),edge_pigment*.72,brass);
        metallic = mix(metallic,.72,brass);
        rough = mix(rough,.31,brass);
        lift += .1*brass-.16*slot*(1.-brass);
        // A drop has a nosing, a wall gathers dirt.
        float nose = (1.-smoothstep(4.4-aa*.5,4.4+aa*.5,d))*step(.5,survey.g);
        float rebate = (1.-smoothstep(.7-aa*.5,.7+aa,abs(d-5.2)))*step(.5,survey.g)*min(1.,1.4/aa);
        stone = mix(stone*(1.-.55*rebate),edge_pigment*.34,nose);
        metallic = mix(metallic,.5,nose);
        shade *= mix(1.,.58+.42*smoothstep(0.,15.,d),1.-step(.5,survey.g));
    } else {
        lift += .34*strip;
        float slot = 1.-smoothstep(.6-aa*.5,.6+aa,abs(d-width-.6));
        stone *= 1.-.5*slot*min(1.,1.2/aa);
    }
    relief += lift;
    return stone;
}

// Large, world-locked courses. The material owns the field colour and fine relief.
// The mask atlas uses one field for fracture, chipped paint, drips and grain.
// Two unequal projections break repetition. Keep vertical tails gravity-aligned.
// A paved floor passes the share of its stones that are broken, any other surface a negative number.
void decor_weather(vec3 p, vec3 n, vec3 eye, float radius, vec4 masks, float macro, float grain, float broken,
        int sk, int pa,
        inout vec3 field, inout float rough, inout float metallic,
        inout float relief, inout float water, inout vec3 emitted) {
    vec2 st = decor_box_uv(p,n,1.0);
    // Low-frequency domain warping keeps faults continuous over a full deck.
    // Damage gathers in a few places. Sound masonry between them keeps the joints and the paint legible.
    float drift = decor_noise(p/173.+vec3(31.7,5.3,11.9));
    float fault = broken < 0. ? smoothstep(.585,.70,drift) : broken;
    vec2 warp = vec2(macro-.5,drift-.5)*42.0;
    float side = decor_wall_mix(n);
    bool bend = side > 0.0 && side < 1.0;
    if (bend) st = vec2(p.x,-p.y);
    vec4 w = texture(weather_atlas,(st + warp) / 271.0);
    vec4 fine = texture(weather_atlas,st / vec2(83.0,137.0) + vec2(.183,.713));
    if (bend) {
        vec2 other = vec2(p.z,-p.y);
        w = mix(w,texture(weather_atlas,(other + warp)/271.0),side);
        fine = mix(fine,texture(weather_atlas,other/vec2(83.0,137.0) + vec2(.183,.713)),side);
    }
    float micro = fine.a-0.5;
    float etched = smoothstep(.47,.86,w.g + micro * .7);
    float grain_mix = (w.a-.5)*.53 + micro*.36 + (grain-.5)*.075;
    float exposed = smoothstep(.21,.62,macro + micro*.33);
    float crack = min(.66,weather_amount.x * max(w.r, .4*fine.r) * (.4+exposed)) * fault;
    float wear = weather_amount.y * etched * (.22+.78*(1.0-abs(n.y)));
    float damp = clamp(.8*masks.b + .3*masks.r,0.0,1.0);
    water = 0.;
    if (n.y > .82) {
        float up = smoothstep(.82,.998,n.y);
        rough -= .046 * up * (.38+macro);
        if (weather_amount.z > .001) {
            float bowl = decor_noise(p/42.+vec3(.86*macro));
            float level = macro*.38 + bowl*.26 + w.a*.22 + damp*.37 + fine.a*.14;
            float pooling = smoothstep(.595,.669,level);
            // An exposed patch has a thin meniscus and a polished centre. Runoff stays
            // on near-horizontal stone and collects in the low-frequency depressions.
            water = smoothstep(.963,.999,n.y) * min(1.0,weather_amount.z*1.72) * pooling;
            // Lift a dark meniscus and deposit a narrow tide mark above the water.
            float tide = up*weather_amount.z*(1.-smoothstep(.003,.031,abs(level-.594)));
            field *= 1.+.22*tide-.26*water;
            relief += .083*tide;
            relief -= .07 * water*(1.0-water);
        }
    }
    float vertical = 1.0-smoothstep(.32,.65,abs(n.y));
    float runoff = max(w.b, fine.b*.56)*vertical;
    // Orange streaks turn a blue base brown. Under a cold accent iron weathers to dark scale instead.
    float cold = smoothstep(.15,.6,(inlay_pigment.b-inlay_pigment.r)/max(max(inlay_pigment.b,inlay_pigment.g),.01));
    vec3 rust = mix(vec3(.241,.054,.009),vec3(.052,.056,.066),cold);
    vec3 metal = vec3(.38,.336,.28);
    if (sk == 1 || sk == 5) {
        float axis = pa == 1 ? p.x : (pa == 2 ? -p.z : p.y);
        float d = abs(mod(axis + 11.0, 139.0)-69.5);
        float aa = min(2.0,max(0.17,fwidth(axis)));
        float collar = 1.0-smoothstep(7.0-aa,7.0+aa,d);
        float groove = 1.0-smoothstep(.44,.85+aa,abs(d-8.0));
        vec3 shell = paint_style == 4 ? vec3(.026,.259,.238)
            : (paint_style == 6 ? vec3(.039,.062,.102) : apron_pigment);
        vec3 ring = paint_style == 4 ? vec3(.98,.427,.022)
            : (paint_style == 6 ? apron_pigment : edge_pigment);
        // Turn the normal about the long axis. Every quarter patch sees
        // the same angle, so the rib winds through seams and has no UV cut.
        vec2 radial = pa == 1 ? n.zy : (pa == 2 ? n.xy : n.xz);
        float turn = atan(radial.y,radial.x+1e-6);
        if (paint_style == 5 && pa != 0) {
            float thread = axis * .041 + turn + .86*macro;
            float ridge = cos(thread);
            float flare = smoothstep(.19,.83,sin(turn*3.0-.017*axis));
            float spine = smoothstep(.895-.33*flare,.956,ridge);
            float edge = smoothstep(.11,.51,flare) * smoothstep(.44,.93,ridge);
            shell = vec3(.13,.031,.071)*(.39+.92*macro);
            ring = vec3(.34,.109,.134) * (.39 + .57*ridge);
            collar = clamp(.61*spine + .58*edge*w.g,0.0,1.0);
            groove = smoothstep(.79,.97,cos(thread-.38)) * (1.0-spine);
            relief += .96*spine + .39*edge;
            emitted += vec3(.48,.061,.014)*edge*max(0.0,w.g-.27);
        }
        if (paint_style == 8 && sk == 1 && pa == 3) {
            // Intersect the transmitted ray with the opposite cylinder
            // wall. The interpolated outward normal gives the offset from
            // its axis, so even separately batched quarters agree.
            vec3 glass = normalize(vec3(n.x,.00001,n.z));
            vec3 incident = refract(-eye,glass,.744);
            float r = max(radius,6.);
            float path = clamp(-2.*r*dot(incident.xz,glass.xz) /
                max(.16,dot(incident.xz,incident.xz)),0.,3.6*r);
            float rim = pow(1.-clamp(dot(eye,glass),0.,1.),3.);
            float t = TIME*.17;
            vec3 beam = vec3(.0);
            // Sample three depths of a slowly rising current. Slender
            // caustics sit in front of the smoky, absorbing rear layer.
            for (int i=0;i<3;i++) {
                float depth = .125+.361*float(i);
                vec3 q = p+incident*(path*depth);
                vec3 flow = q*vec3(.059,.027,.059)-vec3(0.,t,0.);
                float roll = decor_noise(flow);
                float spray = decor_noise(flow*2.83+vec3(1.87*roll,t*.34,roll));
                float vapour = smoothstep(.48,.90,roll*.64+.57*spray);
                float caustic = 1.-smoothstep(.005,.062,abs(.55*roll+.45*spray-.61));
                vec3 juice = mix(vec3(.003,.038,.052),vec3(.037,.382,.174),vapour);
                juice += vec3(.46,.69,.136)*(caustic*caustic*.55+vapour*vapour*.11);
                beam += juice * exp(-depth*path*vec3(.017,.006,.013));
            }
            // Thin polished shell over the liquid. No extra translucent
            // draw, sorting dependency, or screen-space history.
            vec3 reflection = reflect(-eye,glass);
            float gleam = pow(max(.0,dot(reflection,vec3(.68,.23,-.696))),24.);
            float horizon = 1.-smoothstep(.023,.092,abs(reflection.y-.19));
            shell = vec3(.006,.056,.053)+.19*rim;
            float core = smoothstep(.19,.84,dot(eye,glass));
            float power = mix(.08,.49,smoothstep(12.,30.,radius));
            emitted += (beam*(.26+.74*core)*power+vec3(.29,.69,.72)*(.25*rim+gleam+.07*horizon))
                *(1.-collar);
            groove *= .57;
            wear *= .05;
            crack *= .05;
        }
        if (sk == 5) {
            field = mix(deck_pigment*.36,edge_pigment,paint_style == 6 ? .33 : .72);
        } else {
            float stud = 0.0;
            if (pa != 0 && paint_style != 5) {
                // Rounded stud at the centre of a collar with a dark socket.
                float across = (fract(turn * 2.546479 + .5)-.5)*21.0;
                float r = length(vec2(across,d));
                stud = 1.0-smoothstep(1.65-aa,1.95+aa,r);
                float seat = 1.0-smoothstep(2.0-aa,2.7+aa,r);
                ring = mix(ring,vec3(.034),seat);
                ring = mix(ring,vec3(.63,.55,.42),stud);
                relief += .37*stud-.24*seat;
                if (paint_style == 6) emitted += vec3(.095,.47,1.0)*smoothstep(.96,1.0,cos(turn*8.0))*groove;
            }
            field = mix(shell,ring,collar)*(1.0-.82*groove);
            relief += .37*collar-.54*groove;
            // A drawn seam below the flange and drips that share its angle
            // give the casting a rounded shoulder even on unadorned runs.
            if (pa != 0 && paint_style == 4) {
                float shade = smoothstep(7.,11.,d)*(1.0-smoothstep(11.,20.,d));
                float runoff_seam = pow(max(0.,cos(16.*turn)),3.) * shade;
                float lip = 1.-smoothstep(.27,1.21+aa,abs(d-5.98));
                field *= 1.+.49*lip-.34*shade-.29*runoff_seam;
                field = mix(field,rust,.46*runoff_seam*weather_amount.y);
                relief += .21*lip-.14*shade;
            }
            wear *= .48+1.83*collar+.96*groove;
        }
        metallic = sk == 5 ? .57 : (paint_style == 5 ? .03 : .37);
        rough = .36 + grain_mix;
        if (paint_style == 8 && sk == 1 && pa == 3) {
            rough = mix(.155+.12*grain_mix,rough,collar);
            metallic = mix(.025,.68,collar);
        }
    } else if (sk == 4) {
        float edge = abs(mod(p.y,14.0)-7.0);
        float louvre = smoothstep(1.5,3.6,edge);
        float visible = 1.0-smoothstep(3.0,7.0,fwidth(p.y));
        field = (order_rail > 0. ? apron_pigment*1.1 : mix(deck_pigment,apron_pigment,.15))*mix(.67,.18+.79*louvre,visible);
        metallic = .38;
        rough = .59;
        relief += visible*louvre*.64;
    }
    if (sk == 0 && order_rail == 0. && vertical > .0 && (paint_style == 4 || paint_style == 6)) {
        // One painted course per major landing, independent of brush cuts,
        // including the smooth return around columns. Use distance to the
        // nearest course so a mezzanine never doubles up the paint.
        bool enamel = paint_style == 6;
        float h = p.y - weather_seed.y;
        vec3 offsets = abs(vec3(h-(enamel?33.:27.))-paint_levels);
        float d = min(offsets.x,min(offsets.y,offsets.z));
        float aa = clamp(.7*fwidth(h),.25,2.);
        float width = enamel ? 8.5 : 28.;
        float band = 1.-smoothstep(width-aa,width+aa,d);
        float line = 1.-smoothstep(1.-aa,1.38+aa,abs(d-width-4.5));
        vec3 paint = enamel ? apron_pigment : vec3(.018,.057,.108);
        float chip_edge = smoothstep(width-6.,width+2.,d)*(.7*etched+.5*micro);
        float matte = clamp(.95-.45*chip_edge-.18*runoff,.32,.97);
        field = mix(field,paint*(.82+.42*macro),vertical*band*matte);
        field = mix(field,paint*.71,vertical*line*matte*.89);
        rough -= .17*vertical*band;
        relief += .054*vertical*band;
    }
    if (paint_style == 8 && order_rail == 0. && sk == 0 && vertical > 0.) {
        // A cool lower course contrasts with the iron-rich limestone.
        // Adjacent wall pieces use the same floor datum.
        vec3 dy = abs(vec3(p.y-weather_seed.y-26.)-paint_levels);
        float h = min(dy.x,min(dy.y,dy.z));
        float ivory = smoothstep(23.,24.45,h+micro*.87);
        float edge = 1.-smoothstep(.31,1.04,abs(h-20.6));
        field = mix(field,mix(apron_pigment*.52,edge_pigment*.73,edge)*(.76+.55*macro),
            (1.-ivory)*vertical*.9);
        relief += .18*edge*vertical;
        metallic += edge*.52*vertical;
    }
    if (paint_style == 2) {
        // Mixed moss colonies concentrated at damp, sheltered drip lines.
        float moss = smoothstep(.52,.81, .31*w.a + .21*fine.a + .84*damp + .48*runoff);
        field = mix(field,vec3(.068,.135,.018)*(1.0+grain_mix),moss*weather_amount.z);
        rust = vec3(.073,.088,.014);
    }
    if (paint_style == 7 && vertical > 0.0 && sk == 0) {
        // Furnace soot accumulates upward at the lip of a split in the wall.
        float charred = smoothstep(.42,.73,w.a*.56+fine.a*.34+.42*macro-.31*runoff);
        field *= mix(vec3(1.),vec3(.31,.34,.39),charred*.63*vertical);
    }
    if (paint_style == 5 && vertical > 0.0) {
        float vein = pow(w.r,1.7) * vertical * smoothstep(.48,.71,macro);
        emitted += vec3(.67,.096,.041)*vein;
        relief += .45*vein;
    }
    float corrosion = weather_amount.y*(.94*runoff + .25*exposed*w.g + .79*runoff*masks.r);
    float chip = min(1.0, wear*(.08+.9*exposed));
    if (paint_style == 4 && n.y > .68 && sk == 0 && broken < 0.) {
        // Pressed plate with alternating shoulders and narrow lands. Keep the
        // recess visible through the specular lobe and stop before aliasing.
        vec2 q = st / vec2(28., 5.45);
        float u = abs(fract(q.x)-.5);
        float fade = 1.0 - smoothstep(.133,.46,length(fwidth(q)));
        float phase = q.y + u * 2.85;
        float d = abs(fract(phase)-.5);
        float land = smoothstep(.015,.042,u)*(1.0-smoothstep(.449,.487,u));
        vec2 pitch = clamp(finish_pitch,80.,212.)*.70*vec2(1.64,1.04);
        vec2 gap = pitch*(.5-abs(fract(decor_box_uv(p-weather_seed,n,1.)/pitch)-.5));
        float deck = min(gap.x,gap.y);
        land *= smoothstep(3.,6.,deck);
        float thread = fade*land*(1.0-smoothstep(.034,.16,d));
        float shoulder = fade*land*smoothstep(.06,.14,d)*(1.0-smoothstep(.14,.245,d));
        float polish = smoothstep(.14,.91,macro+.26*w.g-.21*fine.a);
        field *= (1.0-.53*thread+.14*shoulder)*vec3(.78,.87,.96);
        rough += .27*thread-.092*shoulder+.079-.14*polish;
        relief += .055*shoulder-.114*thread;
        metallic = mix(.26,metallic,1.-shoulder);
    }
    field = mix(field, metal, chip);
    field = mix(field, rust, min(1.0,corrosion+.3*chip));
    field *= max(.09,(1.0+grain_mix) * (1.0-.94*crack));
    relief += .24*grain_mix - .54*crack - .17*chip;
    rough = clamp(rough + .32*grain_mix + .27*crack + .35*corrosion - .17*chip,.18,.96);
    metallic = clamp((metallic + .41*chip)*(1.0-corrosion),0.0,.78);
}

// Keep stochastic variation below the contrast of a real joint or a gameplay object.
void decor_finish(vec2 world, float ny, float slabs, vec3 seed, float macro, float grain, float splash,
        int sk, vec3 field, inout float coverage, inout vec3 base, inout float relief, inout float alloy) {
    bool metal = finish_family == 1;
    bool wood = finish_family == 3;
    float pitch = clamp(finish_pitch, 80.0, 212.0) * (ny > .65 ? .70 : 1.0);
    vec2 size = pitch * (metal ? vec2(1.64, 1.04) : (wood ? vec2(2.2, 0.62) : vec2(1.52, 0.87)));
    vec2 q = world;
    if (!metal && finish_family != 2) q.x += mod(floor(q.y / size.y), 2.0) * size.x * 0.5;
    vec2 cell = floor(q / size);
    vec2 gap = 0.5 * size - abs(q - (cell + 0.5) * size);
    float edge = min(gap.x, gap.y);
    if (metal) edge = min(edge, (gap.x + gap.y - pitch * 0.018) * 0.707);
    float aa = max(0.12, 0.56 * length(fwidth(world)));
    float reveal = smoothstep(0.0, 0.55, finish_detail);
    float amount = reveal * (1.0 - smoothstep(1.1, 5.5, aa));
    if (sk != 0) amount = 0.0;
    amount *= slabs;
    if (finish_family == 5 && ny < .65) amount *= 0.17;
    float id = decor_hash(vec3(cell, 3.84) + seed * 0.03);
    if (!metal) edge -= max(0.0,(.46-grain)*1.77)*weather_amount.x;
    float joint = 1.0 - smoothstep(0.22-aa,0.68+aa,edge);
    float bevel = 1.0 - smoothstep(0.45-aa,1.68+aa,edge);
    float rim = max(0.0, bevel - joint);
    float bolt = 0.0;
    if (metal) {
        float radius = length(gap - vec2(5.6));
        float collar = 1.0 - smoothstep(1.65-aa,2.13+aa,radius);
        float centre = 1.0 - smoothstep(.85-aa,1.41+aa,radius);
        float slot = 1.0 - smoothstep(.28-aa,.41+aa,abs(gap.x-gap.y));
        bolt = (collar - centre*(.91-.62*slot))*step(.17,id);
        alloy += centre*.45;
        relief += (.21*centre-.3*collar)*amount;
    }
    if (has_material_set) {
        coverage = reveal;
        base = mix(base, field, coverage);
    }
    // A picture of panels is grain only where there is no material. Over one it stamps a second layout.
    float fine = has_material_set ? .5 : dot(texture(finish_tex, world / pitch * 2.43).rgb, DECOR_LUMA_WEIGHTS);
    base *= 1.0 + reveal * (0.11*(id-0.5)*slabs + 0.12*(fine-0.5) + 0.09*(macro-0.5));
    base *= 1.0 - (0.74*joint+0.72*bolt)*amount;
    base += 0.081 * rim * amount;
    relief += amount * (-0.55*bevel + 0.21*rim - 0.31*bolt + 0.045*grain);
    alloy += amount * (0.54*rim + 0.17*splash);
}

// A continuous triangular lattice. Adjacent triangles share both random phases
// along their common edge. Keep grain direction and use the original UV gradients
// for every tap so the phase jumps never select a blurry mip.
// Tap 0 runs branchlessly; taps 1 & 2 are unrolled behind warp-coherent weight gates.
void decor_material_tap(vec2 uv, vec2 dx, vec2 dy, vec2 parallax, bool use_parallax, vec2 vertex, float wt,
        inout vec4 pigment, inout vec4 relief_data, inout vec4 detail) {
    vec2 phase = vec2(decor_hash(vec3(vertex, 1.7)), decor_hash(vec3(vertex, 8.2)));
    vec2 coord = uv + phase;
    vec4 tap = textureGrad(relief_map, coord, dx, dy);
    vec2 pcoord = use_parallax ? coord + parallax * (tap.b - 0.5) : coord;
    relief_data += tap * wt;
    pigment += textureGrad(color_metal, pcoord, dx, dy) * wt;
    if (surface_relief) {
        vec2 origin = vec2(vertex.x+.5*vertex.y, .8660254*vertex.y);
        vec2 st = .5 + (phase-.5)*.24 + .345*(pcoord-phase-origin);
        detail += (textureGrad(gloss_tex, st, dx*.345, dy*.345)-vec4(.502))*wt;
    }
}

void decor_material_core(vec2 uv, vec2 dx, vec2 dy, vec2 parallax, bool use_parallax, out vec4 pigment, out vec4 relief_data, out vec4 detail) {
    vec2 q = vec2(uv.x - uv.y * 0.57735, uv.y * 1.1547);
    vec2 cell = floor(q);
    vec2 f = fract(q);
    float half_id = step(1.0, f.x + f.y);
    vec2 t = mix(f, 1.0 - f, half_id);
    vec3 w = max(vec3(1.0 - t.x - t.y, t), vec3(0.0));
    // Quartic weights keep stone contrast and let ~70% of pixels finish on tap 0 and ~97% skip tap 2.
    w *= w;
    w *= w;
    w = max(w - .12 * dot(w, vec3(1.0)), vec3(0.0));
    w /= max(0.00001, dot(w, vec3(1.0)));

    float dir = 1.0 - 2.0 * half_id;
    vec2 v0 = cell + vec2(half_id);
    vec2 v1 = v0 + vec2(dir, 0.0);
    vec2 v2 = v0 + vec2(0.0, dir);
    float w0 = w.x, w1 = w.y, w2 = w.z;
    if (w1 > w0) { float tw = w0; w0 = w1; w1 = tw; vec2 tv = v0; v0 = v1; v1 = tv; }
    if (w2 > w1) { float tw = w1; w1 = w2; w2 = tw; vec2 tv = v1; v1 = v2; v2 = tv; }
    if (w1 > w0) { float tw = w0; w0 = w1; w1 = tw; vec2 tv = v0; v0 = v1; v1 = tv; }

    pigment = vec4(0.0);
    relief_data = vec4(0.0);
    detail = vec4(0.0);
    decor_material_tap(uv, dx, dy, parallax, use_parallax, v0, w0, pigment, relief_data, detail);
    if (w1 > 0.0) decor_material_tap(uv, dx, dy, parallax, use_parallax, v1, w1, pigment, relief_data, detail);
    if (w2 > 0.0) decor_material_tap(uv, dx, dy, parallax, use_parallax, v2, w2, pigment, relief_data, detail);
}

void decor_material(vec2 uv, vec2 dx, vec2 dy, vec2 parallax, out vec4 pigment, out vec4 relief_data, out vec4 detail) {
    decor_material_core(uv, dx, dy, parallax, dot(parallax, parallax) > 1e-7, pigment, relief_data, detail);
}

void decor_material_flat(vec2 uv, vec2 dx, vec2 dy, out vec4 pigment, out vec4 relief_data, out vec4 detail) {
    decor_material_core(uv, dx, dy, vec2(0.0), false, pigment, relief_data, detail);
}

// Project the reflected ray against the nearest room-sized volumes. Clamp to
// the interior of a latitude strip at the requested mip so poles never bleed.
// Alpha is how well the captures cover this point.
vec4 decor_radiance(vec3 world, vec3 ray, float rough) {
    vec3 q = vec3(world.x,-world.z,world.y);
    vec3 d = vec3(ray.x,-ray.z,ray.y);
    int i0 = -1, i1 = -1;
    float w0 = 0.0, w1 = 0.0;
    for (int i = 0; i < 16; i++) {
        if (i >= capture_count) break;
        vec4 site = capture_centres[i];
        vec3 offset = q - site.xyz;
        float w = 1.0 - dot(offset, offset) / (site.w * site.w * 1.54);
        if (w >= .024) {
            float ww = w * w;
            if (ww > w0) { w1 = w0; i1 = i0; w0 = ww; i0 = i; }
            else if (ww > w1) { w1 = ww; i1 = i; }
        }
    }
    if (i0 < 0) return vec4(0.0);
    float lod = clamp(rough * 5.4 - .68, .55, 3.5);
    float border = exp2(ceil(lod)) * .008;
    vec3 sgn_d = sign(d);
    vec3 inv_abs_d = 1.0 / max(vec3(.0001), abs(d));
    vec4 s0 = capture_centres[i0];
    vec3 o0 = q - s0.xyz;
    vec3 t0 = (vec3(s0.w, s0.w, s0.w * .67) - sgn_d * o0) * inv_abs_d;
    vec3 l0 = normalize(o0 + d * max(80.0, min(t0.x, min(t0.y, t0.z))));
    vec2 st0 = vec2(atan(l0.y, l0.x + .00001) * .15915494 + .5,
        (capture_rows[i0] + clamp(asin(clamp(l0.z, -1., 1.)) * .31830989 + .5, border, 1. - border)) * capture_inv_rows);
    vec3 sum = textureLod(surroundings, st0, lod).rgb * w0;
    float total = w0 + .0001;
    if (i1 >= 0 && w1 > w0 * .04) {
        vec4 s1 = capture_centres[i1];
        vec3 o1 = q - s1.xyz;
        vec3 t1 = (vec3(s1.w, s1.w, s1.w * .67) - sgn_d * o1) * inv_abs_d;
        vec3 l1 = normalize(o1 + d * max(80.0, min(t1.x, min(t1.y, t1.z))));
        vec2 st1 = vec2(atan(l1.y, l1.x + .00001) * .15915494 + .5,
            (capture_rows[i1] + clamp(asin(clamp(l1.z, -1., 1.)) * .31830989 + .5, border, 1. - border)) * capture_inv_rows);
        sum += textureLod(surroundings, st1, lod).rgb * w1;
        total += w1;
    }
    return vec4(sum / total, smoothstep(.0, .16, total));
}

// One relief map on three planes, with the slope it adds to the surface in world space.
void decor_ground_planes(sampler2D tex, vec3 p, vec3 dx, vec3 dy, vec3 w, out vec4 data, out vec3 slope) {
    data = vec4(0.);
    slope = vec3(0.);
    if (w.x > .01) {
        vec4 t = textureGrad(tex,vec2(p.z,-p.y),vec2(dx.z,-dx.y),vec2(dy.z,-dy.y));
        data += t*w.x;
        slope += vec3(0.,1.-2.*t.g,2.*t.r-1.)*w.x;
    }
    if (w.y > .01) {
        vec4 t = textureGrad(tex,p.xz,dx.xz,dy.xz);
        data += t*w.y;
        slope += vec3(2.*t.r-1.,0.,2.*t.g-1.)*w.y;
    }
    if (w.z > .01) {
        vec4 t = textureGrad(tex,vec2(p.x,-p.y),vec2(dx.x,-dx.y),vec2(dy.x,-dy.y));
        data += t*w.z;
        slope += vec3(2.*t.r-1.,1.-2.*t.g,0.)*w.z;
    }
}

// Glowing joints and clefts take the accent of their part of the map. Without one they take the mean colour of the
// texture, not its picture, so a thin line keeps one hue along its whole length.
vec3 decor_ember(sampler2D tex, vec3 tint) {
    float accent = max(inlay_pigment.r,max(inlay_pigment.g,inlay_pigment.b));
    if (accent > .02) return inlay_pigment*(.56/accent)/max(tint,vec3(.05));
    vec3 c = textureLod(tex,vec2(.5),12.).rgb;
    return c*.56/max(.02,max(c.r,max(c.g,c.b)));
}

// Ground nobody laid has no joints and no courses, and no plane of projection shows in it. Two sizes of the same
// broken stone keep any one block from repeating in sight. Soil fills whatever is level enough to hold it, hollows first.
vec3 decor_ground(vec3 p, vec3 n, float macro, float grain, out float rough, out vec3 normal, out float open) {
    vec3 w = n*n;
    w *= w;
    w *= w;
    w /= max(dot(w,vec3(1.)),.00001);
    vec3 dx = dFdx(p), dy = dFdy(p);
    vec4 a, b, s, t;
    vec3 sa, sb, ss, st;
    decor_ground_planes(relief_map,p/467.,dx/467.,dy/467.,w,a,sa);
    decor_ground_planes(relief_map,p/131.+.37,dx/131.,dy/131.,w,b,sb);
    float height = .67*a.b+.33*b.b;
    float far = smoothstep(1.2,7.,length(dx)+length(dy));
    // Beds of harder and softer stone run through the whole cliff, a little out of level.
    float fold = decor_noise(p/290.);
    float bed = decor_noise(vec3(p.x*.0031,p.y*.041+2.6*fold,p.z*.0031));
    float seam = decor_noise(vec3(p.x*.009,p.y*.17+7.*fold,p.z*.009));
    vec3 rock = wall_pigment*(.3+1.25*height)*(.72+.42*bed+.16*(seam-.5));
    rock *= mix(vec3(.86,.96,1.12),vec3(1.16,1.,.8),smoothstep(.3,.72,bed+.35*(macro-.5)));
    // Water leaves dark runs down a steep face.
    float run = decor_noise(vec3(p.x*.046,p.y*.0057,p.z*.046)+fold);
    rock *= 1.-.3*smoothstep(.52,.8,run)*(1.-abs(n.y));
    rough = clamp(.55+.36*a.a+.1*(b.a-.5),.5,.95);
    open = smoothstep(.06,.44,height);
    vec3 slope = sa+sb*.55;

    float edge = mix(.95,.3,ground_lay.x);
    float reach = natural == 2 ? .34 : edge;
    // Worn through to the stone in places, even where it could lie.
    float bare = smoothstep(.5,.7,decor_noise(p/217.+7.3)+.3*(macro-.5));
    float lie = n.y+.3*(macro-.5)+(natural == 2 ? .16 : .6)*(.5-height)+.1*(fold-.5)-(natural == 2 ? .5 : 1.1)*(1.-.7*ground_lay.x)*bare;
    float soil = smoothstep(reach-.07,reach+.09,lie);
    if (soil > .003) {
        decor_ground_planes(gloss_tex,p/233.,dx/233.,dy/233.,w,s,ss);
        decor_ground_planes(gloss_tex,p/71.+.61,dx/71.,dy/71.,w,t,st);
        float coarse = ground_lay.y;
        float lump = .6*s.b+.4*t.b;
        // Drifts are paler where they are dry. Pebbles show through in the colour of the rock.
        vec3 loose = deck_pigment*(mix(.86,.52,coarse)+mix(.28,.92,coarse)*lump)*(.76+.5*macro)*(1.+.12*(grain-.5));
        float dry = smoothstep(.34,.68,decor_noise(p/173.+3.1)+.3*(lump-.5));
        loose = mix(loose*vec3(.84,.93,.9),mix(loose,wall_pigment*(.5+.8*lump),.3*coarse+.08)*vec3(1.12,1.04,.94),dry);
        float pebble = smoothstep(.62,.72,lump)*smoothstep(.3,.9,coarse);
        loose = mix(loose,wall_pigment*(.5+.8*lump),.62*pebble);
        rock = mix(rock,loose,soil);
        slope = mix(slope,(ss+st*.6)*mix(.3,1.,coarse),soil);
        rough = mix(rough,mix(.74,.92,coarse),soil);
        open = mix(open,.72+.28*smoothstep(.1,.5,lump),soil);
        // The rim of a drift lies in the shade of the stone that holds it.
        open *= 1.-.24*soil*(1.-soil)*4.*(1.-far);
    }
    slope -= n*dot(slope,n);
    slope *= 1.-.55*far;
    normal = normalize(n+slope);
    // Light that was gathered beforehand has no direction left. Faces that turn away from the sky are shaded for it here.
    vec3 key = normalize(vec3(.35,.8,.45));
    rock *= clamp(1.+.85*dot(normal-n,key),.42,1.5);
    return rock;
}

// View-space cotangent frame. Generated sweeps and mirrored face projections have no tangent stream.
vec3 decor_bump(vec3 p, vec3 n, vec2 uv, vec3 normal_sample, vec2 relief_normal, float h) {
    vec3 dx = dFdx(p), dy = dFdy(p);
    vec2 du = dFdx(uv), dv = dFdy(uv);
    vec3 a = cross(dy, n), b = cross(n, dx);
    vec3 t = a * du.x + b * dv.x, bi = a * du.y + b * dv.y;
    float inv = inversesqrt(max(1e-12, max(dot(t,t), dot(bi,bi))));
    vec2 xy = (normal_sample.xy * 2.0 - 1.0) * normal_strength + relief_normal;
    float area = dot(dx, a);
    vec3 tangent_detail = (xy.x * t + xy.y * bi) * inv * sign(area);
    vec3 gradient = (a * dFdx(h) + b * dFdy(h)) * sign(area) / max(0.00001, abs(area));
    return normalize(n + tangent_detail - gradient / (1.0 + length(gradient)));
}

// Height-aware sharp blend weight preserving exact w=0 -> 0 and w=1 -> 1 endpoints.
float decor_height_blend(float mask_w, float layer_luma, float base_luma, float height_contrast) {
    float w = clamp(mask_w, 0.0, 1.0);
    float hc = max(height_contrast, 0.0);
    float h = clamp(0.5 + (layer_luma - base_luma) * 0.5, 0.0, 1.0);
    return clamp(w + w * (1.0 - w) * hc * (h - 0.5) * 2.0, 0.0, 1.0);
}

vec3 decor_apply_layer(
    vec3 current_rgb,
    float base_luma,
    vec4 layer_sample,
    float scaled_w,
    float height_contrast,
    int blend_mode,
    vec3 g_tint,
    float g_hue_deg,
    float g_sat,
    float g_contrast,
    float g_bright) {
    vec3 graded_layer = decor_apply_color_grade(
        layer_sample.rgb, g_tint, g_hue_deg, g_sat, g_contrast, g_bright);
    float layer_luma = clamp(dot(graded_layer, DECOR_LUMA_WEIGHTS), 0.0, 1.0);
    float blend_w = decor_height_blend(scaled_w, layer_luma, base_luma, height_contrast) * layer_sample.a;
    blend_w = clamp(blend_w, 0.0, 1.0);

    if (blend_mode == 1) {
        return clamp(current_rgb + graded_layer * blend_w, vec3(0.0), vec3(1.0));
    }
    if (blend_mode == 2) {
        return mix(current_rgb, current_rgb * graded_layer, blend_w);
    }
    return mix(current_rgb, graded_layer, blend_w);
}
";

    private const string StandardVertexStage = @"
void vertex() {
#ifndef DECOR_FIXED
    if (vertex_tint && UV2.y > 0.75 && UV2.y < 4.5) {
        float phase = dot(VERTEX.xz, vec2(0.039, 0.026)) + TIME * 1.65;
        VERTEX.xz += UV2.x * vec2(sin(phase) + 0.33 * sin(2.71 * phase), cos(phase * 0.84));
    }
#endif
    bool fitting = surface_attributes && COLOR.a < .5;
    support_kind = fitting ? int(COLOR.r * 8.0 + .5) : 0;
    pipe_axis = fitting ? int(COLOR.g * 4.0 + .5) : 0;
    v_plan = CUSTOM0;
    v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
}
";

    private const string AtlasVertexStage = @"
void vertex() {
    bool fitting = surface_attributes && COLOR.a < .5;
    support_kind = fitting ? int(COLOR.r * 8.0 + .5) : 0;
    pipe_axis = fitting ? int(COLOR.g * 4.0 + .5) : 0;
    v_plan = CUSTOM0;
    v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
    v_blend_uv = CUSTOM1.xy;
}
";

    private static string CutawayAndCompositeBlock(string maskUvExpr) => $@"#ifndef DECOR_FIXED
    if (split_wipe_enabled && (FRAGCOORD.x / max(VIEWPORT_SIZE.x, 1.0)) < split_wipe_x) {{
        discard;
    }}
    if (cutaway_enabled && v_world_pos.y > cutaway_y_max) {{
        discard;
    }}
#endif

    int sk = surface_attributes ? support_kind : 0;
    int pa = surface_attributes ? pipe_axis : 0;
    vec3 wn = normalize(v_world_normal);
    vec2 base_uv = use_triplanar_overlays ? decor_box_uv(v_world_pos, wn, uv_scale.x / 160.0) : UV * uv_scale;
    if (has_material_set && vertex_tint && abs(UV2.y) < 0.375) {{
        base_uv = decor_box_uv(v_world_pos, wn, 1.0 / 96.0);
    }}
    if (!has_material_set && use_triplanar_overlays && alpha_cutoff <= 0.0 && overlay_mode == 0) {{
        vec3 eye = (INV_VIEW_MATRIX * vec4(VIEW, 0.0)).xyz;
        base_uv = decor_relief(base_uv, eye, wn, length(VERTEX));
    }}
    vec4 base_sample = vec4(1.0);
    vec3 composite = vec3(0.0);
    float base_luma = 0.0;
    if (!full_material_cover) {{
        base_sample = texture(albedo_tex, base_uv);
#ifndef DECOR_FIXED
        if (alpha_cutoff > 0.0 && base_sample.a < alpha_cutoff) {{
            discard;
        }}
#endif
        composite = decor_apply_color_grade(
            base_sample.rgb, tint_rgb, hue_shift_deg, saturation, contrast, brightness);
        base_luma = clamp(dot(composite, DECOR_LUMA_WEIGHTS), 0.0, 1.0);
    }}

    vec2 mask_uv = use_world_mask
        ? fract(decor_box_uv(v_world_pos, v_world_normal, world_mask_scale))
        : {maskUvExpr};
    vec4 mask_val = texture(blend_mask_tex, mask_uv);
    vec3 field_color = vec3(0.0);
    float coverage = 0.0;
    vec2 material_normal = vec2(0.0);
    float material_weight = 0.0;
    float material_rough = 0.0;
    float material_metal = 0.0;
    float relief = 0.0;
    float alloy = 0.0;
    float wet = 0.0;
    float standing = 1.0;
    float grain = 0.5;
    float occlusion = 1.0;
    vec3 irradiance = vec3(0.0);
    vec3 ground_normal = wn;
    vec3 layer_glow = vec3(0.0);
    float seam = 0.0;
    if (vertex_tint) {{
        composite *= COLOR.rgb;
        if (abs(UV2.y) < 0.375) {{
            // Deep chamfers and polished arrises stay distinct even on dark kit textures.
            composite = mix(composite, COLOR.rgb * COLOR.rgb * 0.39, 0.31);
            alloy = COLOR.r * 0.74;
            if (has_material_set && overlay_mode == 0) {{
                // Share a world-space grain through the caps, returns and straight runs.
                // Recesses collect dirt, projecting arrises expose polished bare material.
                vec2 uv = decor_box_uv(v_world_pos + weather_seed, wn, 1.0 / 66.0);
                if (finish_family == 5 && abs(wn.y) < .7) {{
                    // Timber is sawn along its length, so a post has upright grain. The first texture coordinate runs along each member.
                    vec3 px = dFdx(v_world_pos), py = dFdy(v_world_pos);
                    vec2 side = abs(wn.x) >= abs(wn.z) ? vec2(px.z,py.z) : vec2(px.x,py.x);
                    vec2 along = vec2(dFdx(UV.x),dFdy(UV.x));
                    if (abs(side.x*along.y-side.y*along.x) > abs(along.x*py.y-along.y*px.y)) uv = uv.yx;
                }}
                vec4 cm = texture(color_metal, uv);
                vec4 nr = texture(relief_map, uv);
                float cavity = clamp(-UV2.x, 0.0, 1.0);
                float polish = smoothstep(0.49, 0.99, COLOR.r) * (1.0 - cavity);
                float stain = smoothstep(0.39, 0.79, decor_noise((v_world_pos + weather_seed) * 0.083)
                    + 0.24 * cavity - 0.18 * polish);
                material_weight = smoothstep(0.0,0.79,finish_detail);
                material_normal = (nr.rg * 2.0 - 1.0) * material_weight;
                material_rough = clamp(nr.a + 0.24*stain - 0.17*polish,0.18,0.96);
                material_metal = cm.a * material_weight * (1.0 - 0.65 * stain);
                alloy *= 1.0 - 0.64*stain;
                occlusion = 1.0 - 0.57*cavity*material_weight;
                vec3 trim = COLOR.rgb * mix(vec3(0.30),cm.rgb,0.32) *
                    (0.76 + 0.24*nr.b - 0.19*stain + 0.14*polish);
                if (finish_family == 2) trim *= vec3(0.16,0.41,0.37);
                if (finish_family == 5) {{
                    // Preserve brass fasteners and lacquer markings among cedar beams.
                    float brass = smoothstep(0.70,0.94,COLOR.r) * smoothstep(0.46,0.69,COLOR.g);
                    trim = mix(trim * vec3(1.16,0.48,0.34), COLOR.rgb * vec3(0.85,0.55,0.18), brass);
                }}
                if (abs(UV2.y) > 0.05 && deck_pigment.r > 0.0) {{
                    // Paint the actual profile. The upper metal lip catches
                    // light, the cove and the toe stay dark, even on a ramp.
                    float lip = smoothstep(0.45,0.86,wn.y) * smoothstep(0.55,0.89,COLOR.r);
                    vec3 enamel = UV2.y > 0.0 ? deck_pigment * 0.58 : apron_pigment;
                    // With a modelled wall order the mouldings share the paint of its piers and rails.
                    if (order_rail > .0) enamel = apron_pigment * (UV2.y > 0.0 ? .57 : .92);
                    vec3 coat = mix(enamel,edge_pigment,lip);
                    vec4 abrasions = texture(weather_atlas,uv*1.46);
                    float scratch = smoothstep(.64,.95,abrasions.g)*(.16+.61*lip);
                    float value = .23+.79*COLOR.r+.24*nr.b-.26*stain+.29*(abrasions.a-.5);
                    coat = mix(coat,edge_pigment*.73,scratch*weather_amount.y);
                    trim = mix(trim, coat*value, 0.92 - 0.30*cavity);
                    material_metal = mix(0.08,0.62,lip);
                    material_rough = mix(0.38 + stain*0.21,0.26,lip);
                }}
                if (COLOR.a > .1 && COLOR.a < .9 && (abs(UV2.y) < .01 || abs(UV2.y+.125) < .01)) {{
                    // Vertex alpha encodes an opaque fitting, a luminous insert
                    // or woven cloth. It does not affect depth or transparency.
                    bool gold = COLOR.a < .375;
                    bool glass = !gold && COLOR.a < .68 && abs(UV2.y) < .01;
                    trim = COLOR.rgb * (1.04 + .37*(nr.b-.5) - .22*stain);
                    material_metal = gold ? .54 : .035;
                    material_rough = gold ? .26+.19*stain : (glass ? .22 : .71);
                    alloy = 0.0;
                    // Enamelled plate is jointed by its own modelling. A second set of
                    // seams from the wall material would cross the work at random.
                    if (paint_style == 6) {{
                        trim *= mix(1.,.93/(.94+.37*(nr.b-.5)),.7);
                        material_normal *= .22;
                    }}
                    if (glass) {{
                        vec4 film = texture(weather_atlas, uv*.47);
                        float opacity = .77 + film.a*.36 + .18*nr.b - film.b*.31;
                        float rim = pow(clamp(1.0-abs(dot(NORMAL,VIEW)),0.0,1.0),3.0);
                        bool botanical = abs(COLOR.a-.4375) < .016;
                        bool leaded = abs(COLOR.a-.5625) < .046;
                        bool paper = abs(COLOR.a-.625) < .016;
                        // UV spans a whole opening. Mullions, tracery and the leading
                        // remain fixed while the distant canopy moves behind them.
                        vec3 eye = (INV_VIEW_MATRIX * vec4(VIEW,0.0)).xyz;
                        vec2 slope = vec2(dot(eye,cross(vec3(0,1,0),wn)),eye.y) / max(.44,abs(dot(wn,eye)));
                        float section = leaded ? (COLOR.a < .546 ? 1. : (COLOR.a > .578 ? 2. : 0.)) : .0;
                        vec2 pane = vec2(UV.x,1.0-UV.y);
                        float border = min(min(pane.x,1.0-pane.x),min(pane.y,1.0-pane.y));
                        float shade = .54 + .46*smoothstep(.0,.13,border);
                        if (glazed && (botanical || leaded)) {{
                            vec2 win = (pane-.5)*(botanical ? .71 : .954)+.5;
                            vec2 shear = vec2(slope.x,-slope.y);
                            vec2 near_uv = pane;
                            if (botanical) {{
                                float phase = floor(UV2.x/8.0);
                                float aspect = UV2.x-8.0*phase;
                                vec2 zoom = min(vec2(aspect*.44,2.27/max(aspect,.1)),vec2(1.0));
                                vec2 dice = fract(phase*vec2(.618034,.309017)+.19);
                                // Intersect two parallel planes behind the pane. The near
                                // canopy moves a fraction of the distant plane. Keep the
                                // perspective shift when mirroring either source.
                                vec2 crop = zoom*(.48+.16*dice.y);
                                vec2 far_ray = (pane-.5)*crop-shear*vec2(.059,.078);
                                win = .5+far_ray+(dice-.5)*(.65-crop);
                                if (dice.y > .48) win.x = 1.-win.x;
                                vec2 front = vec2(.91,.945)*sqrt(zoom);
                                near_uv = .5+front*(pane-.5)+(.91-front)*(fract(dice.yx*3.35)-.5);
                                near_uv -= shear*vec2(.013,.022);
                                if (dice.x > .5) near_uv.x = 1.-near_uv.x;
                                near_uv += vec2(.0019*sin(1.34*TIME+near_uv.y*8.+phase),.0);
                                win += (film.ga-.5)*.004;
                            }}
                            else {{
                                if (paint_style == 7) {{
                                    float offset = section < .5 ? .0 : (section > 1.5 ? .302 : -.302);
                                    win = vec2(.5+offset,.48)+(pane-.5)*vec2(section<.5 ? .59 : .175,.83);
                                    win -= vec2(slope.x,-slope.y)*.05;
                                }} else if (section > .5) {{
                                    win.x = (section > 1.5 ? .70 : .055)+.244*pane.x;
                                    win.y = .24 + .73*pane.y;
                                }}
                                win += (film.ga-.5)*.005;
                            }}
                            vec2 coord = clamp(win,vec2(.003),vec2(.997));
                            vec3 behind = texture(finish_tex,coord).rgb;
                            if (OUTPUT_IS_SRGB) behind *= behind;
                            if (botanical && ravine && UV2.x >= 256.) {{
                                vec3 basin = texture(surroundings,coord).rgb;
                                behind = basin*basin*1.27;
                            }}
                            if (botanical && boughs) {{
                                vec4 leaf = texture(layer2_tex,clamp(near_uv,vec2(.002),vec2(.998)));
                                if (OUTPUT_IS_SRGB) leaf.rgb *= leaf.rgb;
                                vec3 through = leaf.rgb*vec3(.62,.81,.79);
                                if (ravine && UV2.x >= 256.) through *= vec3(.17,.34,.48);
                                behind = mix(behind,through,leaf.a);
                            }}
                            vec3 light = botanical ? (behind*vec3(.33,.59,.53) + vec3(.001,.01,.015)) : behind*(section>.5 ? .81 : 1.54);
                            if (leaded && paint_style != 7) {{
                                // The raised came stays on the near surface. The daylight
                                // behind it shifts independently as the viewer moves.
                                vec3 beyond = textureLod(finish_tex,clamp(coord-shear*.08,vec2(.005),vec2(.995)),4.).rgb;
                                float lead = 1.-smoothstep(.009,.078,dot(behind,DECOR_LUMA_WEIGHTS));
                                float daylight = min(1.,dot(beyond,vec3(.33,.74,.36)));
                                light *= (.73+.95*daylight)*(1.-.42*lead);
                                relief += .32*lead;
                                material_metal = .47*lead;
                            }}
                            vec3 tint = paint_style == 7 ? vec3(1.19,.93,.82) : vec3(1);
                            // A recessed, shadowed sill on the side turned away
                            // from the eye. The actual frame occludes all layers.
                            vec2 reveal = abs(pane-.5-.031*shear);
                            float deep = smoothstep(.442,.528,max(reveal.x,reveal.y));
                            light *= tint * shade * opacity * (1.-.77*deep);
                            trim = mix(vec3(.013,.019,.024),light,.13)+rim*vec3(.085,.127,.15);
                            layer_glow += light * (1.0-.58*rim);
                            material_rough = .15+.19*film.b;
                            material_normal *= .19;
                        }} else if (paper) {{
                            float lamp = 1.0-smoothstep(.0,.69,length((pane-.5-vec2(slope.x,-slope.y)*.046)*vec2(1.2,.78)));
                            float fibre = decor_noise(v_world_pos*vec3(.86,.23,.86));
                            trim *= .68+.31*fibre;
                            layer_glow += vec3(1.0,.43,.14)*(.114+.57*lamp*lamp)*shade*(.89+.18*fibre);
                            material_rough = .81;
                        }} else {{
                            // Blown glass and flame. The seams and scratches of the
                            // plate around it stop at the frame.
                            trim = COLOR.rgb * (.86+.14*opacity) + vec3(.19,.23,.26) * rim;
                            layer_glow += COLOR.rgb * (.33+.07*opacity);
                            material_normal *= .06;
                        }}
                    }}
                }}
                // Continue the grain through the projected lips, bevels and
                // frames. Keep fibre and polished fittings off the glass insert.
                if (surface_relief && !(COLOR.a >= .38 && COLOR.a < .68 && abs(UV2.y) < .01)) {{
                    vec4 stock, tooling, grain_map;
                    decor_material_flat(uv*vec2(.46,.79),dFdx(uv)*vec2(.46,.79),dFdy(uv)*vec2(.46,.79),stock,tooling,grain_map);
                    float depth = paint_style == 1 ? 1.34 : .93;
                    if (paint_style == 1) {{
                        // Separate polished brass, dark cedar, and the red
                        // lacquer. A diffuse lift alone makes them all orange.
                        float cedar = smoothstep(.69,.74,COLOR.a)*smoothstep(.021,.10,COLOR.r-COLOR.b);
                        float hardener = clamp(.51+grain_map.b-.46*grain_map.a,0.,1.);
                        trim *= mix(vec3(1.),vec3(.51,.52,.53)+.28*hardener,cedar);
                        material_rough = mix(material_rough,.47-.20*hardener,cedar);
                        if (COLOR.a>.12 && COLOR.a<.35 && COLOR.r>COLOR.b*1.41) {{
                            material_rough = clamp(.26+.23*grain_map.a,.21,.37);
                            trim *= vec3(1.12,.978,.75);
                        }}
                    }}
                    trim *= clamp(1.+depth*(1.32*grain_map.b-.42*grain_map.a),.53,1.61);
                    material_normal += grain_map.rg*depth;
                    material_rough = clamp(material_rough+.49*grain_map.a,.19,.91);
                    relief += grain_map.b*.078;
                }}
                if (OUTPUT_IS_SRGB) trim = sqrt(max(trim, vec3(0.0)));
                // The theme's old texture belongs to a flat wall. Its picture, and above all its glow, has no place on a moulding or a lamp.
                coverage = material_weight;
                composite = mix(composite, trim, coverage);
                // A moulding is planed and polished. Pits in its narrow lips only turned into sparks of light.
                bool planed = COLOR.a > .9 || COLOR.a < .375;
                material_normal *= planed ? .17 : .45;
                if (planed) material_rough = max(material_rough,.37);
            }}
        }}
        // Perspective interpolation can move a constant tag a few ulps either
        // side of .5. Use disjoint ranges or tiny props sparkle at oblique angles.
        if (UV2.y >= .375 && UV2.y < .75) {{
            vec3 chip = OUTPUT_IS_SRGB ? sqrt(COLOR.rgb) : COLOR.rgb;
            bool hardware = UV2.x > .5 && UV2.x < 1.5 && COLOR.a < .8;
            float mottling = decor_noise(v_world_pos * 1.27);
            if (UV.x > 1.5) {{
                // The petiole and lobe tips pin the leaf's branching veins.
                float rib = abs(UV.x - 2.0);
                float aa = max(fwidth(rib),.004);
                float vein = 1.0-smoothstep(.01,.021+aa,rib);
                float branch = abs(fract(UV.y*5.4-rib*2.7)-.5);
                vein += .44*(1.0-smoothstep(.01,.07,branch))*(1.0-smoothstep(.012,.09,aa));
                chip *= .73 + .36*UV.y + .31*vein;
            }}
            composite = chip * (.86 + .23*mottling);
            coverage = 1.0;
            material_rough = .78;
            material_metal = .0;
            if (hardware) {{
                bool bevel = COLOR.a > .18 && COLOR.a < .31;
                float thread = UV.y*4.0 + UV.x/6.0;
                float thread_fade = 1.-smoothstep(.13,.53,fwidth(thread));
                float crest = .5+.5*cos(thread*6.2831853);
                float corner = min(UV.x,1.-UV.x);
                float rounding = (1.-smoothstep(.0,.073,corner))*(UV.x-.5);
                float oxide = smoothstep(.56,.77,mottling+.19*decor_noise(v_world_pos*3.7));
                float socket = COLOR.a > .44 ? .39+.43*(1.-UV.y) : 1.;
                if (abs(COLOR.a-.5)<.034) {{
                    relief += .10*crest*thread_fade;
                    socket *= .75+.42*crest*thread_fade;
                }}
                if (COLOR.a < .18) socket *= .37+.61*UV.y;
                composite *= socket;
                composite = mix(composite,vec3(.154,.042,.008),oxide*.61);
                material_normal.x += rounding*.34;
                material_rough = clamp((bevel ? .18 : .31)+.18*oxide+.16*(mottling-.5),.16,.68);
                material_metal = .86-.51*oxide;
                occlusion *= socket;
            }} else if (UV.x <= 1.5) {{
                composite *= .51+.18*grain+.28*(mottling-.5);
                material_rough = .59+.24*mottling;
                occlusion *= .72+.28*max(.0,wn.y);
            }}
            if (surface_relief) {{
                vec2 study = decor_box_uv(v_world_pos,wn,.021);
                vec4 scar = texture(gloss_tex,study)-vec4(.502);
                material_normal += scar.rg*.44;
                composite *= clamp(1.+1.88*scar.b-.74*scar.a,.49,1.37);
                material_rough = clamp(material_rough+.57*scar.a,.15,.94);
                relief += .073*scar.b;
            }}
            if (UV2.x > 1.5) layer_glow += chip * max(.0,COLOR.g-.28) * .71;
            material_weight = 1.0;
        }}
        if (UV2.y > 0.75) {{
            coverage = 1.0;
            composite = COLOR.rgb * (.79 + .45*decor_noise(v_world_pos*.51));
            if (UV2.y > 1.5 && UV2.y < 2.5) {{
                float t = UV.x;
                float side = abs(UV.y-.5);
                float aa = max(.008,fwidth(UV.y)*.57);
                float midrib = 1.0-smoothstep(.01-aa,.018+aa,side);
                float fork = abs(fract(t*6.0-side*1.68+side*side*.79)-.5);
                float veins = (1.0-smoothstep(.028,.095,fork))*(1.0-smoothstep(.025,.11,aa));
                float blade = (midrib*.78+.36*veins)*(1.0-smoothstep(.1,.24,aa));
                vec3 ribs = COLOR.rgb*1.48+vec3(.118,.079,.017);
                float bleed = decor_noise(v_world_pos*.19);
                composite = mix(composite*(.52+.34*t+.26*side+.19*bleed),ribs,blade);
                composite *= mix(vec3(.61,.82,1.),vec3(1.26,1.13,.62),bleed);
                float fold = (1.-side*side*4.)*(.4+.6*sin(3.14159*t));
                relief += .049*midrib+.016*veins+.31*fold;
            }} else if (UV2.y > 4.5) {{
                // Cylindrical, periodic bark. No UV discontinuity on the
                // underside of the trunk or across joined root segments.
                float turn = 6.2831853*UV.x;
                vec3 c = vec3(cos(turn),sin(turn),UV.y*5.);
                float grain_a = decor_noise(c*vec3(5.,5.,.79));
                float grain_b = decor_noise(c*vec3(17.,17.,2.1)+grain_a*1.47);
                float ridge = .5+.5*sin(15.*turn+5.1*grain_a+1.65*grain_b);
                float visible = 1.-smoothstep(.09,.42,length(fwidth(c.xy)));
                float cleft = smoothstep(.41,.76,.51*ridge+.49*grain_b);
                composite *= (.48+.54*grain_a+.23*grain_b+visible*(.75*cleft-.28));
                composite *= vec3(1.04,.87,.65);
                relief += (.14*ridge+.33*cleft+.17*grain_b)*visible;
            }}
            if (OUTPUT_IS_SRGB) composite = sqrt(max(composite,vec3(.0)));
            if (UV2.y > 2.5) {{
                composite *= .81;
            }}
        }}
    }}
    if (vertex_tint && contact_scale.x > 0.0 && overlay_mode == 0) {{
        vec3 q = vec3(v_world_pos.x, -v_world_pos.z, v_world_pos.y);
        vec4 bounce = texture(contact_light, q * contact_scale + contact_offset);
        occlusion *= mix(0.34, 1.0, bounce.a);
        irradiance = OUTPUT_IS_SRGB ? sqrt(bounce.rgb) : bounce.rgb;
    }}
    if (use_triplanar_overlays && !use_world_mask) {{
        vec3 p = v_world_pos + weather_seed;
        float footprint = length(fwidth(v_world_pos));
        float macro = decor_noise(p / 86.0);
        float streak = decor_noise(p * vec3(0.13, 0.022, 0.13));
        grain = footprint < 3.0 ? mix(decor_noise(p * 0.65), 0.5, smoothstep(0.6, 3.0, footprint)) : 0.5;
        float splash = smoothstep(0.68, 0.82, grain) * smoothstep(0.35, 0.72, macro);
        // Fire or current runs where the work is open: along the joints of a floor and in the clefts of rock.
        bool lit = layer0_emissive || layer1_emissive || layer2_emissive;
        float hot = lit ? smoothstep(.47,.66,decor_noise(p*.0083+4.7)+.24*(macro-.5)) : 0.;
        if (lit && order_rail == 0.) {{
            float vein = decor_noise(p * vec3(.031,.013,.031) + vec3(macro * 0.42 + grain * 0.04));
            float width = max(fwidth(vein), 0.008);
            seam = (1.0 - smoothstep(0.009, 0.015 + width, abs(vein - 0.5)))
                * smoothstep(0.50, 0.71, macro) * smoothstep(0.29, 0.71, streak) * (1.0 - smoothstep(0.04, 0.26, width));
        }}
        if (paint_style == 5) seam *= .065;
        float side_weight = decor_wall_mix(wn);
        bool bend = side_weight > 0.0 && side_weight < 1.0;
        bool paved = floor_plan && paving > 0 && abs(wn.y) > .9;
        // A step, a sill or the lid of a crate is one block. Only a ramp still shows courses.
        float slabs = paved || (tile_pigment.r > 0. && abs(wn.y) > .985) ? 0. : 1.;
        if (natural > 0 && has_material_set && overlay_mode == 0) {{
            float open;
            composite = decor_ground(p,wn,macro,grain,material_rough,ground_normal,open);
            if (OUTPUT_IS_SRGB) composite = sqrt(max(composite,vec3(0.)));
            occlusion *= mix(.5,1.,open);
            seam = paint_style == 7 ? .8*hot*smoothstep(.4,.05,open) : 0.;
            field_color = composite;
            base_luma = clamp(dot(composite,DECOR_LUMA_WEIGHTS),0.,1.);
            material_weight = 1.;
            coverage = 1.;
        }} else if (has_material_set && overlay_mode == 0) {{
            vec3 view_world = (INV_VIEW_MATRIX * vec4(VIEW, 0.0)).xyz;
            float facing = abs(dot(wn, view_world));
            float eff_foot = max(footprint, length(VERTEX) * 0.0055);
            float fade = smoothstep(0.18, 0.48, facing) * (1.0 - smoothstep(0.45, 2.0, eff_foot));
            float scale = 0.009 * fade / max(facing, 0.25);
            vec4 cm, nr, detail;
            float joint = 100., stone_id = .5, second = 0., face = 0.;
            vec2 along = vec2(0.);
            if (bend) {{
                vec4 alt_cm, alt_nr, alt_detail;
                vec2 face_x = vec2(p.x,-p.y)/132.0, face_z = vec2(p.z,-p.y)/132.0;
                decor_material(face_x,dFdx(face_x),dFdy(face_x),vec2(view_world.x,-view_world.y)*scale,cm,nr,detail);
                decor_material(face_z,dFdx(face_z),dFdy(face_z),vec2(view_world.z,-view_world.y)*scale,alt_cm,alt_nr,alt_detail);
                cm = mix(cm,alt_cm,side_weight);
                nr = mix(nr,alt_nr,side_weight);
                detail = mix(detail,alt_detail,side_weight);
                nr.r = mix(.5,nr.r,abs(2.0*side_weight-1.0));
            }} else {{
                vec2 stock = decor_box_uv(p,wn,1.0/132.0), dx = dFdx(stock), dy = dFdy(stock);
                if (paved) {{
                    // Every stone and board is cut from another part of the block, along its own grain.
                    decor_paving(v_plan.zw,joint,stone_id,second,along,face);
                    stock = (paving == 1 || paving > 11 || paving == 7 ? v_plan.zw : along)/132.0+vec2(stone_id*17.3,stone_id*5.9);
                    decor_material_flat(stock,dx,dy,cm,nr,detail);
                }} else {{
                    decor_material(stock,dx,dy,decor_box_uv(view_world,wn,scale),cm,nr,detail);
                }}
            }}
            material_weight = smoothstep(0.0, 0.82, finish_detail);
            material_normal = (nr.rg * 2.0 - 1.0) * material_weight * 1.32;
            material_rough = nr.a;
            material_metal = cm.a * material_weight;
            // A small upright face that hangs between two parts of a ceiling is painted with them.
            float turned = order_rail < 0. ? -1. : wn.y;
            // A continuous substrate suppresses baked seams in legacy diffuse maps.
            // Flat timber screens sit on pale plaster, with cedar reserved for the framing.
            bool plaster = finish_family == 5 && abs(turned) < 0.58;
            vec3 pigment = mix(cm.rgb, vec3(0.70), 0.24);
            if (turned > 0.65) pigment = mix(pigment, vec3(dot(pigment, DECOR_LUMA_WEIGHTS) * 0.25 + 0.33), 0.34);
            if (plaster) pigment = vec3(0.91,0.83,0.73) * (0.94 + 0.12*nr.b);
            float reflectance = turned > 0.65 ? 0.33 : (turned < -0.65 ? 0.26 : 0.51);
            if (finish_family == 2) pigment = mix(vec3(0.49,0.64,0.61),pigment,0.40);
            field_color = pigment * reflectance * mix(vec3(1.0), tint_rgb, 0.55)
                * (0.94 + 0.12*macro + 0.05*(grain-0.5));
            // Layer quiet pigment into the lower wall near large landings.
            // Sharp colour breaks belong to physical trim, never the plaster.
            if (deck_pigment.r > 0.0) {{
                float tone = dot(cm.rgb, DECOR_LUMA_WEIGHTS);
                float mottling = 0.55 + 0.65*tone + 0.36*(macro-0.5) + 0.09*(grain-0.5);
                vec3 painted = mix(vec3(1.0), tint_rgb, 0.20) * mottling;
                if (turned > 0.65) {{
                    field_color = mix(field_color, deck_pigment * painted, 0.95);
                    material_metal *= 0.28;
                    material_rough = clamp(nr.a * 0.78 + 0.21 * (macro-0.5), 0.32, 0.87);
                }} else if (abs(turned) < 0.58) {{
                    vec3 dist = abs((surface_levels ? v_plan.xyz : landing_z) - vec3(v_world_pos.y));
                    float base_dist = min(dist.x,min(dist.y,dist.z));
                    float foot = 1.0-smoothstep(0.0,60.0+macro*25.0,base_dist);
                    vec3 shade = deck_pigment * (0.67 + 0.49 * streak);
                    vec3 wall = field_color;
                    if (finish_family == 2) wall = mix(wall,vec3(.87,.81,.65),0.44);
                    field_color = mix(wall,shade,foot * 0.42);
                    if (sk > 0) {{
                        vec3 paint = sk == 1 ? mix(apron_pigment,edge_pigment,0.09)
                            : (sk == 2 ? (order_rail > 0. ? apron_pigment*.86 : deck_pigment*0.56) : apron_pigment*0.71);
                        field_color = paint*painted;
                        material_rough = 0.39 + 0.19*macro;
                        material_metal = sk == 1 ? 0.26 : 0.09;
                    }}
                    if (plaster) material_normal *= 0.33;
                }} else if (turned < -0.65) {{
                    field_color = mix(field_color,deck_pigment*painted,0.58);
                }}
            }}
            field_color = mix(field_color, field_color * finish_accent, 0.08);
            if (paved) {{
                vec4 survey = textureLod(normal_tex,v_plan.xy/vec2(textureSize(normal_tex,0)),0.);
                float shade = 1.;
                float tone = dot(cm.rgb,DECOR_LUMA_WEIGHTS);
                field_color = decor_floor(survey,v_plan.zw,wn.y>0.,macro,joint,stone_id,second,along,face,
                    material_rough,material_metal,relief,shade);
                field_color *= .72+.55*tone+.12*(grain-.5);
                occlusion *= shade;
                field_color *= mix(.72,1.,shade);
                if (lit && wn.y > 0. && survey.r*127.5 > 23. && (survey.a*255. < 40. || length(v_plan.zw) > survey.a*255.)) {{
                    float blur = .5*length(fwidth(v_plan.zw));
                    float slit = paving == 9 ? .7 : .55;
                    // The run never goes out inside a floor, or a lit joint would stop halfway across the room.
                    float run = paint_style == 7 ? mix(.25,.75,hot) : mix(.45,.85,hot);
                    seam = run*((1.-smoothstep(slit,slit+.5+blur,joint))*min(1.,1.5/(.6+blur))+.15*exp(-.3*max(0.,joint-slit)))*(paint_style == 5 ? .35 : 1.);
                }}
                // Dirt and rust gather along walls and in corners. People keep the middle of a floor clean.
                float open = smoothstep(18.,120.,survey.r*127.5);
                // Paint by hand is near full, and stays wherever it was put.
                mask_val.rg *= 1.-.8*open*(1.-smoothstep(.4,.7,mask_val.rg));
                standing = mix(1.,.4,open);
            }}
            if (wall_pigment.r + wall_pigment.g > .0 && abs(turned) < .58 && sk == 0) {{
                float depth = dot(cm.rgb,DECOR_LUMA_WEIGHTS);
                float variance = .78+.34*depth + .29*(macro-.5);
                field_color = mix(field_color,wall_pigment*variance,.84);
                material_metal *= .18;
                material_rough = .54 + .27*nr.a;
            }}
            decor_weather(p,wn,view_world,COLOR.b*128.,mask_val,macro,grain,paved ? smoothstep(.84,.9,stone_id) : -1.,sk,pa,field_color,material_rough,material_metal,relief,wet,layer_glow);
            wet *= standing;
            if (surface_relief) {{
                float variation = paint_style == 6 ? .51 : (paint_style == 1 && wn.y < .58 ? .65 : 1.0);
                float value = clamp(1.0+variation*(1.25*detail.b-.29*detail.a),.43,1.58);
                field_color *= value;
                material_normal += detail.rg * (.27+.38*variation);
                relief += .115*detail.b;
                material_rough = clamp(material_rough+detail.a*.49*variation,.21,.93);
                occlusion *= clamp(1.0-.44*max(0.0,detail.a-.07),.74,1.0);
                wet *= clamp(1.0+.64*detail.a,.0,1.0);
            }}
            if (surface_attributes && COLOR.a > .5 && sk == 0) {{
                float x = COLOR.r * COLOR.b * 1024.0;
                float y = COLOR.g;
                float aa = clamp(fwidth(x)*.68,.18,2.0);
                if (paint_style == 6) {{
                    // One tapered white blade on a red shoulder follows the actual climb.
                    float stripe = 1.0-smoothstep(13.0-aa,13.0+aa,x);
                    float taper = clamp(min(2.8*y,1.5-2.8*y),0.0,.68);
                    float blade = 1.0-smoothstep(13.0-aa,13.0+aa,x-29.0*taper);
                    field_color = mix(field_color,mix(edge_pigment,apron_pigment,stripe),blade*.96);
                }} else if (paint_style == 8 || paint_style == 3) {{
                    float d = min(x,(1.0-COLOR.r)*COLOR.b*1024.0);
                    float line = abs(d-9.0);
                    float inlay = 1.0-smoothstep(.84-aa,1.26+aa,line);
                    float joint = 1.-smoothstep(1.49-aa,1.82+aa,line);
                    float lip = 1.-smoothstep(.04,.36+aa,abs(line-.87));
                    vec3 bronze = edge_pigment*(.26+.32*macro+.35*lip);
                    field_color = mix(field_color,vec3(.014,.013,.019),joint);
                    field_color = mix(field_color,bronze,inlay);
                    material_metal = mix(material_metal,.83,inlay);
                    material_rough = mix(material_rough,.22+.08*macro,inlay);
                    relief -= .41*joint-.32*inlay;
                }}
            }}
            if (OUTPUT_IS_SRGB) field_color = sqrt(max(field_color, vec3(0.0)));
            material_normal *= (plaster ? 0.33 : (wn.y > 0.65 ? 0.47 : 0.57)) * (1.0-smoothstep(0.5,3.5,footprint));
            composite = mix(composite, field_color, 0.60*material_weight);
            base_luma = clamp(dot(composite, DECOR_LUMA_WEIGHTS), 0.0, 1.0);
        }}
        if (finish_family > 0 && finish_detail > 0.001 && overlay_mode == 0) {{
            vec3 alt = composite;
            float alt_depth = relief, alt_alloy = alloy;
            vec2 course = bend ? vec2(v_world_pos.x,-v_world_pos.y) : decor_box_uv(v_world_pos, wn, 1.0);
            decor_finish(course,wn.y,slabs,weather_seed,macro,grain,splash,sk,
                field_color,coverage,composite,relief,alloy);
            if (bend) {{
                decor_finish(vec2(v_world_pos.z,-v_world_pos.y),wn.y,slabs,weather_seed,macro,grain,splash,sk,
                    field_color,coverage,alt,alt_depth,alt_alloy);
                composite = mix(composite,alt,side_weight);
                relief = mix(relief,alt_depth,side_weight);
                alloy = mix(alloy,alt_alloy,side_weight);
            }}
        }}
        if (has_material_set && (sk == 6 || sk == 7)) {{
            // Inset light, bronze lip and through screws on the original
            // low wedge brush. Keep the guide far dimmer than a pickup.
            vec2 local = COLOR.gb;
            vec2 edge = min(local,1.-local);
            float aa = clamp(.55*length(fwidth(local)),.007,.29);
            float detail = 1.-smoothstep(.038,.16,aa);
            float rim = 1.-smoothstep(.026-aa,.043+aa,min(edge.x,edge.y));
            vec3 bronze = edge_pigment*(.39+.24*macro);
            vec3 steel = mix(vec3(.033,.035,.043),apron_pigment,.077);
            float bezel = 0.;
            float inset = 0.;
            float studs = 0.;
            if (sk == 7) {{
                vec2 led = abs(local-.5)-vec2(.34,.106);
                float d = length(max(led,vec2(0.)))+min(max(led.x,led.y),0.);
                bezel = 1.-smoothstep(.063-aa,.076+aa,d);
                inset = 1.-smoothstep(-aa,aa,d);
                vec3 lens = (paint_style==4 || paint_style==6) ?
                    vec3(.12,.69,.95) : mix(vec3(1.,.49,.096),edge_pigment,.36);
                layer_glow += lens*inset*1.46;
            }} else if (wn.y>.48 && wn.y<.98) {{
                bezel = 1.-smoothstep(.061-aa,.102+aa,abs(local.y-.66));
            }}
            if ((abs(wn.y)<.1 && COLOR.a<.35) || sk == 7) {{
                float r = length((edge-vec2(.143,.182))*vec2(COLOR.a/.12,1.));
                studs = 1.-smoothstep(.041-aa,.054+aa,r);
                studs *= .33+.67*smoothstep(.01-aa,.031+aa,r);
            }}
            float polish = max(.81*bezel,detail*max(.86*studs,.48*rim));
            composite = mix(steel,bronze,polish)*(.81+.32*grain);
            composite *= 1.-.92*inset;
            if (OUTPUT_IS_SRGB) composite = sqrt(composite);
            relief = .041*grain+detail*(.11*bezel-.29*inset+.16*studs-.12*rim);
            material_normal *= .28;
            material_rough = .41-.17*polish;
            material_metal = .58;
            alloy = 0.;
            wet = 0.;
            coverage = 1.;
        }}
        // Paint the complete return on the underlying host, across adjoining
        // pieces of the wall and the sloping underside of the arch.
        if (jamb_count > 0 && wn.y <= .1) {{
            float jamb_aa = clamp(length(fwidth(v_world_pos.xz))*.6,.12,1.5);
            for (int j=0; j<jamb_count; ++j) {{
                vec3 rel = v_world_pos-jamb_centres[j].xyz;
                vec2 axis = jamb_axes[j].xy;
                float d = -dot(rel.xz,axis);
                float edge = abs(dot(rel.xz,vec2(-axis.y,axis.x)));
                if (d<-.14 || d>jamb_axes[j].w || edge>jamb_centres[j].w+.5 ||
                    rel.y>.5 || rel.y < -jamb_axes[j].z || abs(dot(wn.xz,axis))>.08) continue;
                float band = abs(d-jamb_axes[j].w*.66);
                float line = 1.-smoothstep(1.28-jamb_aa,1.28+jamb_aa,band);
                float groove = 1.-smoothstep(2.12-jamb_aa,2.12+jamb_aa,band);
                vec3 lining = paint_style==1 ? vec3(.23,.051,.018) :
                    (paint_style==3 ? vec3(.082,.061,.12) : vec3(.72,.57,.36));
                vec3 pigment = mix(lining*(1.-.77*groove),edge_pigment,line);
                composite = mix(composite,OUTPUT_IS_SRGB?sqrt(pigment):pigment,.91);
                material_metal = .07+.61*line;
                material_rough = .48-.21*line;
                relief += .28*line-.17*groove;
            }}
        }}
        float breakup = macro * 0.55 + streak * 0.25 + grain * 0.2;
        mask_val = clamp(mask_val * (0.52 + 0.93 * smoothstep(0.38, 0.79, breakup) + 0.5*splash), 0.0, 1.0);
        float film = mask_val.b * smoothstep(0.32, 0.7, breakup) * (0.25 + 0.75 * max(wn.y, 0.0));
        wet = max(wet,has_material_set ? .33*film : film);
        // Water stands on floors. On the narrow top of a moulding it only turned into specks of light.
        if (vertex_tint) wet *= .2;
        vec4 lighting = texture(decor_lighting_tex, mask_uv);
        occlusion *= lighting.a * (1.0 - 0.28 * mask_val.r);
        irradiance = decor_map_lighting
            ? (OUTPUT_IS_SRGB ? sqrt(lighting.rgb) : lighting.rgb)
            : lighting.rgb * (OUTPUT_IS_SRGB ? 1.75 : 2.4);
        composite *= (0.91 + 0.15 * macro + 0.03 * grain) * (1.0 - mask_val.r * (0.23 + 0.32 * splash));
    }}

    vec3 layer_dx = vec3(0.0), layer_dy = vec3(0.0);
    vec2 layer_du = dFdx(base_uv), layer_dv = dFdy(base_uv);
    if (use_triplanar_overlays) {{
        layer_dx = dFdx(v_world_pos) / 112.0;
        layer_dy = dFdy(v_world_pos) / 112.0;
    }}
    if (layer0_enabled) {{
        float share = decor_layer_weight(layer0_emissive ? vec4(seam) : mask_val, layer0_channel_mask, layer0_strength);
        if (share > 0.0) {{
            vec4 coat = use_triplanar_overlays
                ? decor_triplanar(layer0_tex, v_world_pos * (layer0_uv_scale / 112.0),
                    layer_dx * layer0_uv_scale, layer_dy * layer0_uv_scale, wn)
                : textureGrad(layer0_tex, base_uv * layer0_uv_scale, layer_du * layer0_uv_scale, layer_dv * layer0_uv_scale);
            if (layer0_emissive) coat.rgb = decor_ember(layer0_tex,layer0_tint_rgb);
            composite = decor_apply_layer(composite, base_luma, coat, share, layer0_height_contrast, layer0_blend_mode,
                layer0_tint_rgb, layer0_hue_shift_deg, layer0_saturation, layer0_contrast, layer0_brightness);
            if (layer0_emissive) layer_glow += coat.rgb * layer0_tint_rgb * layer0_strength * seam * 2.8;
        }}
    }}
    if (layer1_enabled) {{
        float share = decor_layer_weight(layer1_emissive ? vec4(seam) : mask_val, layer1_channel_mask, layer1_strength);
        if (share > 0.0) {{
            vec4 coat = use_triplanar_overlays
                ? decor_triplanar(layer1_tex, v_world_pos * (layer1_uv_scale / 112.0),
                    layer_dx * layer1_uv_scale, layer_dy * layer1_uv_scale, wn)
                : textureGrad(layer1_tex, base_uv * layer1_uv_scale, layer_du * layer1_uv_scale, layer_dv * layer1_uv_scale);
            if (layer1_emissive) coat.rgb = decor_ember(layer1_tex,layer1_tint_rgb);
            composite = decor_apply_layer(composite, base_luma, coat, share, layer1_height_contrast, layer1_blend_mode,
                layer1_tint_rgb, layer1_hue_shift_deg, layer1_saturation, layer1_contrast, layer1_brightness);
            if (layer1_emissive) layer_glow += coat.rgb * layer1_tint_rgb * layer1_strength * seam * 2.8;
        }}
    }}
    if (layer2_enabled) {{
        float share = decor_layer_weight(layer2_emissive ? vec4(seam) : mask_val, layer2_channel_mask, layer2_strength);
        if (share > 0.0) {{
            vec4 coat = use_triplanar_overlays
                ? decor_triplanar(layer2_tex, v_world_pos * (layer2_uv_scale / 112.0),
                    layer_dx * layer2_uv_scale, layer_dy * layer2_uv_scale, wn)
                : textureGrad(layer2_tex, base_uv * layer2_uv_scale, layer_du * layer2_uv_scale, layer_dv * layer2_uv_scale);
            if (layer2_emissive) coat.rgb = decor_ember(layer2_tex,layer2_tint_rgb);
            composite = decor_apply_layer(composite, base_luma, coat, share, layer2_height_contrast, layer2_blend_mode,
                layer2_tint_rgb, layer2_hue_shift_deg, layer2_saturation, layer2_contrast, layer2_brightness);
            if (layer2_emissive) layer_glow += coat.rgb * layer2_tint_rgb * layer2_strength * seam * 2.8;
        }}
    }}

    // The compatibility renderer works in display space. Keep headroom for direct lights.
    if (use_triplanar_overlays || vertex_tint) {{
        // Keep colour contrast in shadow without clipping bright stone or reflective metal.
        float energy = max(0.0, dot(composite, DECOR_LUMA_WEIGHTS));
        composite = max(vec3(0.0),mix(vec3(energy),composite,has_material_set ? 1.06 : 0.91));
        composite *= mix(0.56, 1.0, occlusion) * (0.96 + 0.46 * (1.0-smoothstep(0.025,0.34,energy)));
        composite = composite / (1.0 + composite * (OUTPUT_IS_SRGB ? 0.86 : 0.48));
    }}
    vec3 final_albedo = composite;
    vec3 diag_emission = vec3(0.0);
    if (overlay_mode == 1) {{
        // D10 Understand view: desaturated architectural shade tinted cleanly by class/room colour.
        float lum = dot(composite, DECOR_LUMA_WEIGHTS);
        vec3 base_mono = mix(vec3(lum), composite, 0.25);
        float mix_amt = clamp(class_tint_color.a, 0.0, 1.0);
        final_albedo = mix(base_mono, class_tint_color.rgb * (0.55 + 0.45 * lum), mix_amt);
        diag_emission = class_tint_color.rgb * (0.14 * mix_amt);
    }} else if (overlay_mode == 2) {{
        // D14 What-is-solid diagnostic: directional flat-shaded solid hull representation.
        float shade = 0.62 + 0.38 * clamp(dot(normalize(v_world_normal), normalize(vec3(0.35, 0.82, 0.45))), -1.0, 1.0);
        vec3 solid_col = class_tint_color.a > 0.001 ? class_tint_color.rgb : vec3(0.72, 0.78, 0.84);
        final_albedo = solid_col * shade;
    }}
";
}
