using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;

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
public static class EditorDecorShader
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
    private static Shader? _atlasShader;
    private static Shader? _flatShader;
    private static Shader? _doubleSidedLitShader;
    private static Shader? _translucentGlassShader;

    /// <summary>Cached real-time PBR/Lambert lit decoration shader (UV2 = blend mask).</summary>
    public static Shader LitInstance => _litShader ??= new Shader { Code = LitCode };

    /// <summary>Cached P3 lightmap-atlas decoration shader (UV2 = lightmap/deluxemap, CUSTOM1.xy = blend mask).</summary>
    public static Shader LightmapAtlasInstance => _atlasShader ??= new Shader { Code = LightmapAtlasCode };

    /// <summary>Cached unshaded decoration shader (UV2 = blend mask; ideal for flat/Understand/solid views).</summary>
    public static Shader FlatInstance => _flatShader ??= new Shader { Code = FlatCode };

    /// <summary>Cached double-sided alpha-cutout lit decoration shader for soft foliage and hanging banners.</summary>
    public static Shader DoubleSidedLitInstance => _doubleSidedLitShader ??= new Shader { Code = DoubleSidedLitCode };

    /// <summary>Cached double-sided translucent lit decoration shader for stained-glass panes.</summary>
    public static Shader TranslucentGlassInstance => _translucentGlassShader ??= new Shader { Code = TranslucentGlassCode };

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

        var mat = new ShaderMaterial { Shader = GetShader(mode) };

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
        mat.SetShaderParameter(OverlayModeParam, (int)overlayMode);
        mat.SetShaderParameter(ClassTintColorParam, new Vector4(tintColor.R, tintColor.G, tintColor.B, tintColor.A));
        mat.SetShaderParameter(CutawayEnabledParam, cutawayEnabled);
        mat.SetShaderParameter(CutawayYMaxParam, cutawayYMax);
    }

    /// <summary>
    /// Configure screen-space split-wipe clipping on <paramref name="mat"/> for V-key before/after comparison
    /// (left of <paramref name="splitX"/> discards decoration so Original shows through; right shows Decorated).
    /// </summary>
    public static void ApplySplitWipe(ShaderMaterial mat, bool enabled, float splitX = 0.5f)
    {
        ArgumentNullException.ThrowIfNull(mat);
        mat.SetShaderParameter(SplitWipeEnabledParam, enabled);
        mat.SetShaderParameter(SplitWipeXParam, DecorCompareState.ClampSplitX(splitX));
    }

    // =============================================================================================
    //  GDShader Source Generation
    // =============================================================================================

    // The authored theme's mask and material response are linear in Forward+.
    // Convert only when the game uses its display-valued 3D buffer. Do not change
    // the whole environment's colour correction (shared with sky, effects and models).
    private const string LitOutput = @"
    if (decor_map_lighting && overlay_mode == 0 && dp_framebuffer > 0.5 && !OUTPUT_IS_SRGB) {
        ALBEDO = dp_display(ALBEDO);
        glow = dp_display(glow);
    }
    EMISSION = glow + diag_emission;
}
";

    public static string LitCode =>
        "// Vortex Arena D1 colour-graded multi-layer decoration shader (real-time lit). Generated in C#.\n"
        + "shader_type spatial;\n"
        + "render_mode cull_back, depth_draw_opaque;\n"
        + CommonUniforms
        + Client.DisplayFramebuffer.ShaderFunctions
        + CommonFunctions
        + StandardVertexStage
        + "\nvoid fragment() {\n"
        + CutawayAndCompositeBlock("UV2")
        + @"    float gloss = texture(gloss_tex, base_uv).r * (1.0 - coverage);
    ALBEDO = final_albedo * (1.0 - 0.29 * wet);
    float finish_rough = mix(roughness_value - gloss * 0.47, material_rough, material_weight);
    ROUGHNESS = mix(clamp(finish_rough - alloy * 0.39 + (grain - 0.5) * 0.17, 0.18, 0.96), 0.18, wet);
    METALLIC = max(max(metallic_value, material_metal), alloy * 0.54) * (1.0 - wet);
    AO = occlusion;
    AO_LIGHT_AFFECT = decor_map_lighting ? 0.08 : 0.48;
    if (overlay_mode == 0) {
        NORMAL = decor_bump(VERTEX, NORMAL, base_uv, mix(texture(normal_tex, base_uv).rgb, vec3(0.5,0.5,1.0), coverage), material_normal,
            (dot(final_albedo, DECOR_LUMA_WEIGHTS) * 0.46 + grain * 0.19 + relief) * (1.0 - wet));
    }
    vec3 glow = overlay_mode == 0 ? texture(glow_tex, base_uv).rgb * glow_energy : vec3(0.0);
    if (overlay_mode == 0) {
        vec3 sky_fill = mix(vec3(1.08,0.9,0.76),vec3(0.85,0.96,1.12),wn.y * 0.5 + 0.5);
        float indirect = mix(0.48,1.0,occlusion);
        vec3 reflected = max(final_albedo, vec3(0.0));
        // Roll off the fill in bright tile and metal highlights. Low-reflectance stone and
        // deep alcoves otherwise collapse to black after the filmic toe and ambient occlusion.
        float lift = 1.0-smoothstep(0.025,0.26,dot(reflected,DECOR_LUMA_WEIGHTS));
        reflected = mix(reflected, sqrt(reflected), (OUTPUT_IS_SRGB ? 0.16 : 0.50) * lift);
        glow += final_albedo * irradiance + reflected * sky_fill * decor_bounce * indirect + layer_glow;
        if (vertex_tint && UV2.y < -0.5) glow += COLOR.rgb * (0.9 + UV2.x * 0.58);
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
        + @"    float gloss = texture(gloss_tex, base_uv).r * (1.0 - coverage);
    ALBEDO = final_albedo * (1.0 - 0.29 * wet);
    float finish_rough = mix(roughness_value - gloss * 0.47, material_rough, material_weight);
    ROUGHNESS = mix(clamp(finish_rough - alloy * 0.39 + (grain - 0.5) * 0.17, 0.18, 0.96), 0.18, wet);
    METALLIC = max(max(metallic_value, material_metal), alloy * 0.54) * (1.0 - wet);
    AO = occlusion;
    AO_LIGHT_AFFECT = decor_map_lighting ? 0.08 : 0.48;
    if (overlay_mode == 0) {
        NORMAL = decor_bump(VERTEX, NORMAL, base_uv, mix(texture(normal_tex, base_uv).rgb, vec3(0.5,0.5,1.0), coverage), material_normal,
            (dot(final_albedo, DECOR_LUMA_WEIGHTS) * 0.46 + grain * 0.19 + relief) * (1.0 - wet));
    }
    vec3 glow = overlay_mode == 0 ? texture(glow_tex, base_uv).rgb * glow_energy : vec3(0.0);
    if (vertex_tint && UV2.y > 0.5 && overlay_mode == 0) {
        if (!FRONT_FACING) NORMAL = -NORMAL;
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
        if (vertex_tint && UV2.y < -0.5) glow += COLOR.rgb * (0.9 + UV2.x * 0.58);
    }
    // A moving leaf receives the local light. Do not add a self-lit silhouette.
    if (decor_map_lighting && vertex_tint && UV2.y > 0.5 && overlay_mode == 0) {
        // The foliage uses the same low-frequency light as the surrounding stone.
        // Keep both sides diffuse and avoid wet metal highlights on leaf blades.
        METALLIC = 0.0;
        ROUGHNESS = max(ROUGHNESS, 0.68);
        glow = final_albedo * (irradiance * 0.76 + decor_bounce * occlusion * 0.12);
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
    vec3 glow = overlay_mode == 0 ? texture(glow_tex, base_uv).rgb * glow_energy : vec3(0.0);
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

        vec3 glow = overlay_mode == 0 ? texture(glow_tex, base_uv).rgb * glow_energy : vec3(0.0);
        EMISSION = final_albedo * (baked + vec3(editor_bake_ambient)) + glow + diag_emission;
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
uniform sampler2D decor_lighting_tex : hint_default_black, filter_linear, repeat_disable;
uniform sampler2D gloss_tex : hint_default_black, filter_linear_mipmap_anisotropic;
uniform sampler2D finish_tex : source_color, hint_default_black, filter_linear_mipmap_anisotropic;
uniform sampler2D color_metal : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D relief_map : filter_linear_mipmap_anisotropic, repeat_enable;
uniform bool has_material_set = false;
uniform int finish_family = 0;
uniform float finish_pitch = 128.0;
uniform float finish_detail = 0.0;
uniform vec3 finish_accent = vec3(1.0);
uniform bool decor_map_lighting = false;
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

// Continuous, normalized three-plane sampling. Avoid the old 45-degree seam on vaults.
vec4 decor_triplanar(sampler2D tex, vec3 p, vec3 n) {
    vec3 w = n * n;
    w *= w;
    w /= max(dot(w, vec3(1.0)), 0.00001);
    return texture(tex, vec2(p.z, -p.y)) * w.x + texture(tex, p.xz) * w.y
        + texture(tex, vec2(p.x, -p.y)) * w.z;
}

float decor_hash(vec3 q) {
    q = fract(q * vec3(0.1031, 0.1030, 0.0973));
    q += dot(q, q.yxz + 33.33);
    return fract((q.x + q.y) * q.z);
}

float decor_noise(vec3 p) {
    vec3 i = floor(p);
    vec3 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    vec3 dx = vec3(1,0,0), dy = vec3(0,1,0), dz = vec3(0,0,1);
    return mix(mix(mix(decor_hash(i), decor_hash(i+dx), f.x),
                   mix(decor_hash(i+dy), decor_hash(i+dx+dy), f.x), f.y),
               mix(mix(decor_hash(i+dz), decor_hash(i+dz+dx), f.x),
                   mix(decor_hash(i+dz+dy), decor_hash(i+vec3(1.0)), f.x), f.y), f.z);
}

// Signed distances in map units. Preserve projection and mip derivatives across randomized
// inserts. The inset mask, patina, relief and metal response all share one antialiased edge.
void decor_finish(vec2 world, vec3 seed, float macro, float streak, float grain, float splash,
        vec3 original_finish, inout float coverage, inout vec3 base, inout float relief, inout float alloy, inout vec3 emission) {
    bool machined = finish_family == 1;
    bool shell = finish_family == 2;
    bool timber = finish_family == 3;
    float pitch = clamp(finish_pitch, 56.0, 212.0);
    vec2 size = pitch * (machined ? vec2(1.0, 0.67) : (timber ? vec2(1.32, 0.32) : vec2(0.86, 0.54)));
    vec2 q = world + vec2(0.0, 0.017);
    float aa = max(0.12, 0.56 * length(fwidth(world)));
    float fade = 1.0 - smoothstep(1.4, 7.0, aa);
    if (!machined) q.x += mod(floor(q.y / size.y), 2.0) * size.x * 0.5;
    vec2 cell = floor(q / size);
    vec2 local = q - (cell + 0.5) * size;
    vec2 gap = 0.5 * size - abs(local);
    float edge = min(gap.x, gap.y);
    if (machined) edge = min(edge, (gap.x + gap.y - pitch * 0.085) * 0.707);
    if (shell) {
        // Nearest hexagonal cell in a staggered lattice. Shared edges are single joints.
        vec2 period = pitch * vec2(0.64, 1.1085125);
        vec2 a = mod(world,period) - period * 0.5;
        vec2 b = mod(world + period * 0.5, period) - period * 0.5;
        local = dot(a,a) < dot(b,b) ? a : b;
        cell = floor(2.0 * (world - local) / period + 0.5);
        edge = 0.5 * period.x - max(abs(local.x), dot(abs(local),vec2(0.5,0.8660254)));
    }
    float id = decor_hash(vec3(cell, 3.84) + seed * 0.03);
    float patina = clamp(0.55 * macro + 0.28 * streak + 0.17 * grain,0.0,1.0);
    float abrasion = smoothstep(0.46,0.72,patina + 0.13*splash);
    float reveal = smoothstep(0.0, 1.0, finish_detail);
    float chip = (grain - 0.5) * (machined ? 0.45 : 1.85) + (streak - 0.5) * 0.72;
    float line = edge + chip;
    float joint = 1.0 - smoothstep(0.37 - aa,0.82 + aa,abs(line));
    float bevel = 1.0 - smoothstep(0.65 - aa,2.2 + aa,abs(line));
    float rim = max(0.0, bevel - joint);
    float key = 1.0 - smoothstep(0.35-aa,0.64+aa,abs(edge-3.8));
    float recess = smoothstep(3.5-aa,4.2+aa,edge);
    float inset = smoothstep(0.53,0.75,id + (macro-0.5)*0.56) * recess;
    float bolt = 0.0;
    float mark = 0.0;
    if (machined) {
        float radius = length(gap - vec2(0.096,0.082)*pitch);
        float socket = 1.0 - smoothstep(1.1-aa,1.53+aa,radius);
        bolt = socket - 0.75 * (1.0 - smoothstep(0.5-aa,0.96+aa,radius));
        float stripe = max(abs(local.x + 0.21*pitch)-0.115*pitch,abs(gap.y-7.1)-0.84);
        mark = (1.0-smoothstep(-aa,aa,stripe))*step(0.55,id);
        // Short diagonal safety hatching in occasional recessed plates.
        if (id > 0.83) {
            float bars = 0.5 + 0.5 * sin((world.x + world.y)*0.69);
            mark += smoothstep(0.49,0.63,bars) * (1.0 - smoothstep(0.8,2.2,aa))
                * (1.0-smoothstep(2.6-aa,2.6+aa,abs(gap.x-12.0))) * smoothstep(9.0,11.0,gap.y);
        }
    } else if (!timber) {
        float fillet = abs(abs(local.x) + abs(local.y) - pitch*0.119) * 0.707;
        mark = (1.0-smoothstep(0.32-aa,0.82+aa,fillet)) * step(0.81,id);
    }
    vec2 uv = world / pitch;
    // Two independent scales. Offset only the plate interior. The mortar hides the change
    // of UV origin so straight brick courses and milled panels remain intact at the border.
    vec2 delta = vec2(fract(id*41.8),fract(id*23.5));
    vec3 detail = textureGrad(finish_tex,uv*1.59+delta,dFdx(uv)*1.59,dFdy(uv)*1.59).rgb;
    vec3 fleck = texture(finish_tex, mat2(vec2(0.8,0.6),vec2(-0.6,0.8))*uv*4.27).rgb;
    float fine = clamp(dot(fleck, DECOR_LUMA_WEIGHTS)*1.8,0.0,1.0);
    // Replace whole plate interiors in coherent groups. The procedural finish has
    // its own response, so a buried grate must lose its legacy gloss and bumps too.
    if (has_material_set) {
        float cluster = decor_hash(vec3(floor(cell / vec2(2.0, 3.0)), 7.1) + seed*0.01);
        coverage = reveal * smoothstep(0.30,0.58,cluster*0.57 + id*0.43)
            * smoothstep(0.0,1.85+aa,edge) * fade;
        base = mix(base,original_finish,coverage*0.94);
    }
    float intensity = max(0.0,dot(base, DECOR_LUMA_WEIGHTS));
    float detail_y = dot(detail,DECOR_LUMA_WEIGHTS);
    vec3 insert_rgb = mix(vec3(detail_y),detail,0.78) *
        clamp((0.055 + intensity)/(0.065 + detail_y),0.52,1.65);
    vec3 tint = mix(vec3(0.78,0.84,0.96),vec3(1.13,1.04,0.87),patina);
    base *= mix(vec3(1.0),tint*(0.66 + id*0.56 + fine*0.29),reveal);
    base = mix(base,insert_rgb,(0.53*inset + 0.23*abrasion*recess)*reveal);
    base += vec3(0.058,0.049,0.039) * abrasion * (0.27+fine) * reveal;
    vec3 enamel = mix(vec3(0.56), finish_accent, 0.82);
    base = mix(base,base*(0.61+enamel*0.72),step(0.68,id)*reveal*0.86);
    float frame = key * (shell || machined ? 0.9 : step(0.54,id));
    float amount = fade * reveal;
    base *= 1.0 - clamp((0.74*joint+0.55*frame+0.84*bolt)*amount,0.0,0.86);
    base += (0.029 + 0.085*abrasion) * rim * amount;
    base = mix(base,enamel*0.51,amount*mark*(1.0-0.63*abrasion));
    relief = amount * (-0.88*bevel - 0.51*frame + 0.31*rim - 0.39*bolt - 0.18*inset + 0.16*fine);
    alloy = amount * clamp(rim + mark + (machined ? 0.54 : 0.16)*inset,0.0,1.0);
    emission += finish_accent * amount * mark * (machined ? 0.32 : 0.11);
}

// A continuous triangular lattice. Adjacent triangles share both random phases
// along their common edge. Keep grain direction and use the original UV gradients
// for every tap so the phase jumps never select a blurry mip.
void decor_material(vec2 uv, vec2 parallax, out vec4 pigment, out vec4 relief_data) {
    vec2 dx = dFdx(uv), dy = dFdy(uv);
    vec2 q = vec2(uv.x - uv.y * 0.57735, uv.y * 1.1547);
    vec2 cell = floor(q);
    vec2 f = fract(q);
    float half_id = step(1.0, f.x + f.y);
    vec2 t = mix(f, 1.0 - f, half_id);
    vec3 w = max(vec3(1.0 - t.x - t.y, t), vec3(0.0));
    w *= w;
    w /= max(0.00001, dot(w, vec3(1.0)));
    pigment = vec4(0.0);
    relief_data = vec4(0.0);
    for (int i = 0; i < 3; i++) {
        vec2 vertex = cell + vec2(half_id) + (1.0 - 2.0*half_id) *
            (i == 0 ? vec2(0.0) : (i == 1 ? vec2(1.0,0.0) : vec2(0.0,1.0)));
        vec2 phase = vec2(decor_hash(vec3(vertex, 1.7)), decor_hash(vec3(vertex, 8.2)));
        vec2 coord = uv + phase;
        vec4 tap = textureGrad(relief_map, coord, dx, dy);
        if (dot(parallax, parallax) > 1e-10) {
            coord += parallax * (tap.b - 0.5);
            tap = textureGrad(relief_map, coord, dx, dy);
        }
        relief_data += tap * w[i];
        pigment += textureGrad(color_metal, coord, dx, dy) * w[i];
    }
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
    vec4 mask_sample,
    vec4 channel_mask,
    float strength,
    float height_contrast,
    int blend_mode,
    vec3 g_tint,
    float g_hue_deg,
    float g_sat,
    float g_contrast,
    float g_bright) {
    float mask_sum = channel_mask.r + channel_mask.g + channel_mask.b + channel_mask.a;
    float raw_w = mask_sum > 0.0 ? dot(mask_sample, channel_mask) : 1.0;
    float scaled_w = clamp(raw_w * clamp(strength, 0.0, 1.0), 0.0, 1.0);
    if (scaled_w <= 0.0001) {
        return current_rgb;
    }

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
    if (vertex_tint && UV2.y > 0.5) {
        float phase = dot(VERTEX.xz, vec2(0.039, 0.026)) + TIME * 1.65;
        VERTEX.xz += UV2.x * vec2(sin(phase) + 0.33 * sin(2.71 * phase), cos(phase * 0.84));
    }
    v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
}
";

    private const string AtlasVertexStage = @"
void vertex() {
    v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
    v_blend_uv = CUSTOM1.xy;
}
";

    private static string CutawayAndCompositeBlock(string maskUvExpr) => $@"    if (split_wipe_enabled && (FRAGCOORD.x / max(VIEWPORT_SIZE.x, 1.0)) < split_wipe_x) {{
        discard;
    }}
    if (cutaway_enabled && v_world_pos.y > cutaway_y_max) {{
        discard;
    }}

    vec3 wn = normalize(v_world_normal);
    vec2 base_uv = use_triplanar_overlays ? decor_box_uv(v_world_pos, wn, uv_scale.x / 160.0) : UV * uv_scale;
    if (has_material_set && vertex_tint && UV2.y == 0.0) {{
        base_uv = decor_box_uv(v_world_pos, wn, 1.0 / 96.0);
    }}
    if (!has_material_set && use_triplanar_overlays && alpha_cutoff <= 0.0 && overlay_mode == 0) {{
        vec3 eye = (INV_VIEW_MATRIX * vec4(VIEW, 0.0)).xyz;
        base_uv = decor_relief(base_uv, eye, wn, length(VERTEX));
    }}
    vec4 base_sample = texture(albedo_tex, base_uv);
    if (alpha_cutoff > 0.0 && base_sample.a < alpha_cutoff) {{
        discard;
    }}

    vec3 composite = decor_apply_color_grade(
        base_sample.rgb, tint_rgb, hue_shift_deg, saturation, contrast, brightness);
    float base_luma = clamp(dot(composite, DECOR_LUMA_WEIGHTS), 0.0, 1.0);

    vec2 mask_uv = use_world_mask
        ? fract(decor_box_uv(v_world_pos, v_world_normal, world_mask_scale))
        : {maskUvExpr};
    vec4 mask_val = texture(blend_mask_tex, mask_uv);
    vec3 original_finish = vec3(0.0);
    float coverage = 0.0;
    vec2 material_normal = vec2(0.0);
    float material_weight = 0.0;
    float material_rough = 0.0;
    float material_metal = 0.0;
    float relief = 0.0;
    float alloy = 0.0;
    float wet = 0.0;
    float grain = 0.5;
    float occlusion = 1.0;
    vec3 irradiance = vec3(0.0);
    vec3 layer_glow = vec3(0.0);
    float seam = 0.0;
    if (vertex_tint) {{
        composite *= COLOR.rgb;
        if (UV2.y == 0.0) {{
            // Deep chamfers and polished arrises stay distinct even on dark kit textures.
            composite = mix(composite, COLOR.rgb * COLOR.rgb * 0.39, 0.31);
            alloy = COLOR.r * 0.74;
            if (has_material_set && overlay_mode == 0) {{
                // Share a world-space grain through the caps, returns and straight runs.
                // Recesses collect dirt, projecting arrises expose polished bare material.
                vec2 uv = decor_box_uv(v_world_pos + weather_seed, wn, 1.0 / 66.0);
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
                composite *= mix(vec3(1.0),cm.rgb * (0.93 + 0.86*nr.b) *
                    (1.0 - 0.53*stain) + vec3(0.11*polish),material_weight);
            }}
        }}
        if (UV2.y > 0.5) {{
            composite = mix(composite, COLOR.rgb, 0.56);
        }}
    }}
    if (use_triplanar_overlays && !use_world_mask) {{
        vec3 p = v_world_pos + weather_seed;
        float footprint = length(fwidth(v_world_pos));
        float macro = decor_noise(p / 86.0);
        float streak = decor_noise(p * vec3(0.13, 0.022, 0.13));
        grain = mix(decor_noise(p * 0.65), 0.5, smoothstep(0.6, 3.0, footprint));
        float splash = smoothstep(0.68, 0.82, grain) * smoothstep(0.35, 0.72, macro);
        // A narrow, antialiased vein for luminous strata, independent of plant growth.
        if (layer0_emissive || layer1_emissive || layer2_emissive) {{
            float vein = decor_noise(p * 0.056 + vec3(macro * 0.61 + grain * 0.08));
            float width = max(fwidth(vein), 0.008);
            seam = (1.0 - smoothstep(0.009, 0.015 + width, abs(vein - 0.5)))
                * smoothstep(0.35, 0.72, streak) * (1.0 - smoothstep(0.04, 0.26, width));
        }}
        if (has_material_set && overlay_mode == 0) {{
            vec3 view_world = (INV_VIEW_MATRIX * vec4(VIEW, 0.0)).xyz;
            float facing = abs(dot(wn, view_world));
            float fade = smoothstep(0.18, 0.48, facing) * (1.0 - smoothstep(0.45, 2.0, footprint));
            vec2 parallax = decor_box_uv(view_world, wn, 0.009 * fade / max(facing, 0.25));
            vec4 cm, nr;
            decor_material(decor_box_uv(p, wn, 1.0/132.0), parallax, cm, nr);
            material_weight = smoothstep(0.0, 0.82, finish_detail);
            material_normal = (nr.rg * 2.0 - 1.0) * material_weight * 1.32;
            material_rough = nr.a;
            material_metal = cm.a * material_weight;
            vec3 patina = cm.rgb * (1.38 + (nr.b - 0.5) * 0.72);
            original_finish = patina * (0.060 + 0.077 * macro + 0.031 * grain) *
                mix(vec3(1.0), tint_rgb, 0.47);
            vec3 substrate = composite * (0.67 + 0.66 * macro);
            composite = mix(composite, (substrate * 0.77 + vec3(0.023 + 0.19 * base_luma)) * patina,
                material_weight * 0.84);
            base_luma = clamp(dot(composite, DECOR_LUMA_WEIGHTS), 0.0, 1.0);
        }}
        if (finish_family > 0 && finish_detail > 0.001 && overlay_mode == 0) {{
            decor_finish(decor_box_uv(v_world_pos, wn, 1.0),weather_seed,macro,streak,grain,splash,
                original_finish,coverage,composite,relief,alloy,layer_glow);
        }}
        float breakup = macro * 0.55 + streak * 0.25 + grain * 0.2;
        mask_val = clamp(mask_val * (0.55 + 2.5 * smoothstep(0.28, 0.76, breakup) + splash), 0.0, 1.0);
        wet = mask_val.b * smoothstep(0.32, 0.7, breakup) * (0.25 + 0.75 * max(wn.y, 0.0));
        vec4 lighting = texture(decor_lighting_tex, mask_uv);
        occlusion = lighting.a * (1.0 - 0.28 * mask_val.r);
        irradiance = decor_map_lighting
            ? (OUTPUT_IS_SRGB ? sqrt(lighting.rgb) : lighting.rgb)
            : lighting.rgb * (OUTPUT_IS_SRGB ? 1.75 : 2.4);
        composite *= (0.82 + 0.28 * macro + 0.08 * grain) * (1.0 - mask_val.r * (0.23 + 0.32 * splash));
    }}

    if (layer0_enabled) {{
        vec4 l0_sample = use_triplanar_overlays
            ? decor_triplanar(layer0_tex, v_world_pos * (layer0_uv_scale / 112.0), wn)
            : texture(layer0_tex, base_uv * layer0_uv_scale);
        composite = decor_apply_layer(
            composite, base_luma, l0_sample, layer0_emissive ? vec4(seam) : mask_val,
            layer0_channel_mask, layer0_strength, layer0_height_contrast, layer0_blend_mode,
            layer0_tint_rgb, layer0_hue_shift_deg, layer0_saturation, layer0_contrast, layer0_brightness);
        if (layer0_emissive) layer_glow += l0_sample.rgb * layer0_tint_rgb * layer0_strength * seam * 2.8;
    }}
    if (layer1_enabled) {{
        vec4 l1_sample = use_triplanar_overlays
            ? decor_triplanar(layer1_tex, v_world_pos * (layer1_uv_scale / 112.0), wn)
            : texture(layer1_tex, base_uv * layer1_uv_scale);
        composite = decor_apply_layer(
            composite, base_luma, l1_sample, layer1_emissive ? vec4(seam) : mask_val,
            layer1_channel_mask, layer1_strength, layer1_height_contrast, layer1_blend_mode,
            layer1_tint_rgb, layer1_hue_shift_deg, layer1_saturation, layer1_contrast, layer1_brightness);
        if (layer1_emissive) layer_glow += l1_sample.rgb * layer1_tint_rgb * layer1_strength * seam * 2.8;
    }}
    if (layer2_enabled) {{
        vec4 l2_sample = use_triplanar_overlays
            ? decor_triplanar(layer2_tex, v_world_pos * (layer2_uv_scale / 112.0), wn)
            : texture(layer2_tex, base_uv * layer2_uv_scale);
        composite = decor_apply_layer(
            composite, base_luma, l2_sample, layer2_emissive ? vec4(seam) : mask_val,
            layer2_channel_mask, layer2_strength, layer2_height_contrast, layer2_blend_mode,
            layer2_tint_rgb, layer2_hue_shift_deg, layer2_saturation, layer2_contrast, layer2_brightness);
        if (layer2_emissive) layer_glow += l2_sample.rgb * layer2_tint_rgb * layer2_strength * seam * 2.8;
    }}

    // The compatibility renderer works in display space. Keep headroom for direct lights.
    if (use_triplanar_overlays || vertex_tint) {{
        // Keep colour contrast in shadow without clipping bright stone or reflective metal.
        float energy = max(0.0, dot(composite, DECOR_LUMA_WEIGHTS));
        composite = mix(vec3(energy),composite,0.91);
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
