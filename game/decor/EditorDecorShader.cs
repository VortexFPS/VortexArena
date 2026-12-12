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

    public static string LitCode =>
        "// Vortex Arena D1 colour-graded multi-layer decoration shader (real-time lit). Generated in C#.\n"
        + "shader_type spatial;\n"
        + "render_mode cull_back, depth_draw_opaque;\n"
        + CommonUniforms
        + CommonFunctions
        + StandardVertexStage
        + "\nvoid fragment() {\n"
        + CutawayAndCompositeBlock("UV2")
        + @"    ALBEDO = final_albedo;
    ROUGHNESS = roughness_value;
    METALLIC = metallic_value;
    if (normal_strength > 0.0 && overlay_mode == 0) {
        NORMAL_MAP = texture(normal_tex, base_uv).rgb;
        NORMAL_MAP_DEPTH = normal_strength;
    }
    vec3 glow = overlay_mode == 0 ? texture(glow_tex, base_uv).rgb * glow_energy : vec3(0.0);
    vec3 unlit_fill = vec3(0.0);
    if (unlit_ambient_floor > 0.0 && overlay_mode == 0) {
        vec3 wn = normalize(v_world_normal);
        float hemi = mix(0.76, 1.05, clamp(wn.y * 0.5 + 0.5, 0.0, 1.0));
        float key_fill = 0.86 + 0.18 * clamp(dot(wn, normalize(vec3(0.42, 0.78, 0.46))), -1.0, 1.0);
        unlit_fill = final_albedo * clamp(unlit_ambient_floor, 0.0, 1.5) * hemi * key_fill;
    }
    EMISSION = unlit_fill + glow + diag_emission;
}
";

    public static string DoubleSidedLitCode =>
        "// Vortex Arena D1 colour-graded multi-layer decoration shader (double-sided lit foliage/banners). Generated in C#.\n"
        + "shader_type spatial;\n"
        + "render_mode cull_disabled, depth_draw_opaque;\n"
        + CommonUniforms
        + CommonFunctions
        + StandardVertexStage
        + "\nvoid fragment() {\n"
        + CutawayAndCompositeBlock("UV2")
        + @"    ALBEDO = final_albedo;
    ROUGHNESS = roughness_value;
    METALLIC = metallic_value;
    if (normal_strength > 0.0 && overlay_mode == 0) {
        NORMAL_MAP = texture(normal_tex, base_uv).rgb;
        NORMAL_MAP_DEPTH = normal_strength;
    }
    vec3 glow = overlay_mode == 0 ? texture(glow_tex, base_uv).rgb * glow_energy : vec3(0.0);
    vec3 unlit_fill = vec3(0.0);
    if (unlit_ambient_floor > 0.0 && overlay_mode == 0) {
        vec3 wn = normalize(v_world_normal);
        float hemi = mix(0.76, 1.05, clamp(wn.y * 0.5 + 0.5, 0.0, 1.0));
        float key_fill = 0.86 + 0.18 * clamp(dot(wn, normalize(vec3(0.42, 0.78, 0.46))), -1.0, 1.0);
        unlit_fill = final_albedo * clamp(unlit_ambient_floor, 0.0, 1.5) * hemi * key_fill;
    }
    EMISSION = unlit_fill + glow + diag_emission;
}
";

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
uniform float unlit_ambient_floor = 0.0;

// 4-channel linear RGBA weathering/overgrowth blend mask (R=Dirt/Grime, G=Wear/Rust, B=Damp/Frost, A=Moss/Vines)
uniform sampler2D blend_mask_tex : hint_default_black, filter_linear, repeat_disable;
uniform bool use_world_mask = false;
uniform float world_mask_scale = 0.00390625;
uniform bool use_triplanar_overlays = false;

// Overlay layer 0
uniform bool layer0_enabled = false;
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
        c = (c - vec3(0.5)) * g_contrast + vec3(0.5);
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

// Height-aware sharp blend weight preserving exact w=0 -> 0 and w=1 -> 1 endpoints.
float decor_height_blend(float mask_w, float layer_luma, float base_luma, float height_contrast) {
    float w = clamp(mask_w, 0.0, 1.0);
    float hc = max(height_contrast, 0.0);
    float h = clamp(0.5 + (layer_luma - base_luma) * 0.5, 0.0, 1.0);
    return clamp(w * (1.0 + hc) + (h - 1.0) * hc, 0.0, 1.0);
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

    vec2 base_uv = UV * uv_scale;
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

    if (layer0_enabled) {{
        vec2 l0_uv = use_triplanar_overlays
            ? decor_box_uv(v_world_pos, v_world_normal, layer0_uv_scale * 0.015625)
            : base_uv * layer0_uv_scale;
        composite = decor_apply_layer(
            composite, base_luma, texture(layer0_tex, l0_uv), mask_val,
            layer0_channel_mask, layer0_strength, layer0_height_contrast, layer0_blend_mode,
            layer0_tint_rgb, layer0_hue_shift_deg, layer0_saturation, layer0_contrast, layer0_brightness);
    }}
    if (layer1_enabled) {{
        vec2 l1_uv = use_triplanar_overlays
            ? decor_box_uv(v_world_pos, v_world_normal, layer1_uv_scale * 0.015625)
            : base_uv * layer1_uv_scale;
        composite = decor_apply_layer(
            composite, base_luma, texture(layer1_tex, l1_uv), mask_val,
            layer1_channel_mask, layer1_strength, layer1_height_contrast, layer1_blend_mode,
            layer1_tint_rgb, layer1_hue_shift_deg, layer1_saturation, layer1_contrast, layer1_brightness);
    }}
    if (layer2_enabled) {{
        vec2 l2_uv = use_triplanar_overlays
            ? decor_box_uv(v_world_pos, v_world_normal, layer2_uv_scale * 0.015625)
            : base_uv * layer2_uv_scale;
        composite = decor_apply_layer(
            composite, base_luma, texture(layer2_tex, l2_uv), mask_val,
            layer2_channel_mask, layer2_strength, layer2_height_contrast, layer2_blend_mode,
            layer2_tint_rgb, layer2_hue_shift_deg, layer2_saturation, layer2_contrast, layer2_brightness);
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
