using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Vmap;

/// <summary>
/// Weighted overlay spatial shaders for painted blend-map layers (backlog F2, plan §13), in all three editor
/// render modes:
/// <list type="bullet">
///   <item><see cref="FlatInstance"/> — unshaded (fullbright) editor mode.</item>
///   <item><see cref="LitInstance"/> — real-time PerPixel PBR lighting.</item>
///   <item><see cref="BakedInstance"/> — precomputed vertex lightmap + deluxemap (matching
///   <see cref="EditorWorldShader"/>).</item>
/// </list>
///
/// Each pass samples the shared <c>blend_atlas</c> page at <c>UV2</c> (linear filtering, repeat disabled;
/// slots carry a 2-texel replicated gutter so edge taps never bleed across faces) and extracts the layer's
/// weight via <c>dot(texture(blend_atlas, UV2), channel_mask)</c> — avoiding dynamic channel indexing, which
/// GDShader does not support. A luminance-height modulation (<c>height_contrast</c>) sharpens transitions along
/// texture crevices while preserving exact <c>weight = 0 -&gt; alpha = 0</c> and
/// <c>weight = 1 -&gt; full layer alpha</c> endpoints.
/// </summary>
public static class EditorBlendShader
{
    public static readonly StringName AlbedoTexParam = "albedo_tex";
    public static readonly StringName AlbedoTintParam = "albedo_tint";
    public static readonly StringName UvScaleParam = "uv_scale";
    public static readonly StringName AlphaCutoffParam = "alpha_cutoff";
    public static readonly StringName BlendAtlasParam = "blend_atlas";
    public static readonly StringName ChannelMaskParam = "channel_mask";
    public static readonly StringName HeightContrastParam = "height_contrast";
    public static readonly StringName GlowTexParam = "glow_tex";
    public static readonly StringName GlowEnergyParam = "glow_energy";
    public static readonly StringName NormalTexParam = "normal_tex";
    public static readonly StringName NormalStrengthParam = "normal_strength";
    public static readonly StringName LightmapTexParam = "lightmap_tex";
    public static readonly StringName DeluxemapTexParam = "deluxemap_tex";
    public static readonly StringName HasDeluxemapParam = "has_deluxemap";
    public static readonly StringName AtlasEncodeRangeParam = "atlas_encode_range";
    public static readonly StringName AmbientFloorParam = "ambient_floor";

    private static Shader? _flatMix;
    private static Shader? _flatAdd;
    private static Shader? _flatMul;

    private static Shader? _litMix;
    private static Shader? _litAdd;
    private static Shader? _litMul;

    private static Shader? _bakedMix;
    private static Shader? _bakedAdd;
    private static Shader? _bakedMul;

    private static Shader? _atlasMix;
    private static Shader? _atlasAdd;
    private static Shader? _atlasMul;

    private static Shader? _unbakedFallbackMix;
    private static Shader? _unbakedFallbackAdd;
    private static Shader? _unbakedFallbackMul;

    /// <summary>Cached flat (unshaded) weighted overlay shader for the requested blend mode.</summary>
    public static Shader FlatInstance(VmapBlend blend) => blend switch
    {
        VmapBlend.Add => _flatAdd ??= new Shader { Code = FlatCode(VmapBlend.Add) },
        VmapBlend.Multiply => _flatMul ??= new Shader { Code = FlatCode(VmapBlend.Multiply) },
        _ => _flatMix ??= new Shader { Code = FlatCode(VmapBlend.Vertex) },
    };

    /// <summary>Cached lit (real-time PerPixel) weighted overlay shader for the requested blend mode.</summary>
    public static Shader LitInstance(VmapBlend blend) => blend switch
    {
        VmapBlend.Add => _litAdd ??= new Shader { Code = LitCode(VmapBlend.Add) },
        VmapBlend.Multiply => _litMul ??= new Shader { Code = LitCode(VmapBlend.Multiply) },
        _ => _litMix ??= new Shader { Code = LitCode(VmapBlend.Vertex) },
    };

    /// <summary>Cached baked (vertex lightmap + deluxemap) weighted overlay shader for the requested blend mode.</summary>
    public static Shader BakedInstance(VmapBlend blend) => blend switch
    {
        VmapBlend.Add => _bakedAdd ??= new Shader { Code = BakedCode(VmapBlend.Add) },
        VmapBlend.Multiply => _bakedMul ??= new Shader { Code = BakedCode(VmapBlend.Multiply) },
        _ => _bakedMix ??= new Shader { Code = BakedCode(VmapBlend.Vertex) },
    };

    /// <summary>
    /// Cached lightmap-atlas weighted overlay shader (backlog F2 + P3): samples <c>lightmap_tex</c> /
    /// <c>deluxemap_tex</c> at <c>UV2</c> and <c>blend_atlas</c> at <c>CUSTOM1.xy</c> so painted blend layers
    /// work seamlessly alongside per-face lightmap atlases.
    /// </summary>
    public static Shader LightmapAtlasInstance(VmapBlend blend) => blend switch
    {
        VmapBlend.Add => _atlasAdd ??= new Shader { Code = LightmapAtlasCode(VmapBlend.Add) },
        VmapBlend.Multiply => _atlasMul ??= new Shader { Code = LightmapAtlasCode(VmapBlend.Multiply) },
        _ => _atlasMix ??= new Shader { Code = LightmapAtlasCode(VmapBlend.Vertex) },
    };

    /// <summary>Cached weighted blend overlay shader for the L1-A unbaked ambient fallback mode.</summary>
    public static Shader UnbakedFallbackInstance(VmapBlend blend) => blend switch
    {
        VmapBlend.Add => _unbakedFallbackAdd ??= new Shader { Code = UnbakedFallbackCode(VmapBlend.Add) },
        VmapBlend.Multiply => _unbakedFallbackMul ??= new Shader { Code = UnbakedFallbackCode(VmapBlend.Multiply) },
        _ => _unbakedFallbackMix ??= new Shader { Code = UnbakedFallbackCode(VmapBlend.Vertex) },
    };

    /// <summary>Build GDShader source for flat (unshaded) weighted blending.</summary>
    public static string FlatCode(VmapBlend blend) =>
        "// Vortex Arena editor blend overlay (flat/unshaded). Generated in C#.\n"
        + "shader_type spatial;\n"
        + $"render_mode cull_back, depth_draw_never, {BlendModeToken(blend)}, unshaded;\n"
        + CommonUniforms
        + "\nvoid fragment() {\n"
        + SampleAndWeightBlock
        + (blend == VmapBlend.Multiply
            ? @"    if (layer_alpha <= 0.0) {
        discard;
    }
    ALBEDO = mix(vec3(1.0), base, layer_alpha);
    ALPHA = 1.0;
"
            : @"    ALBEDO = base;
    ALPHA = layer_alpha;
")
        + "}\n";

    /// <summary>Build GDShader source for lit (real-time PerPixel) weighted blending.</summary>
    public static string LitCode(VmapBlend blend) =>
        "// Vortex Arena editor blend overlay (real-time lit). Generated in C#.\n"
        + "shader_type spatial;\n"
        + $"render_mode cull_back, depth_draw_never, {BlendModeToken(blend)};\n"
        + CommonUniforms
        + LitUniforms
        + "\nvoid fragment() {\n"
        + SampleAndWeightBlock
        + @"    ROUGHNESS = 0.9;
    METALLIC = 0.0;
    if (normal_strength > 0.0) {
        NORMAL_MAP = texture(normal_tex, uv).rgb;
        NORMAL_MAP_DEPTH = normal_strength;
    }
    vec3 glow = texture(glow_tex, uv).rgb * glow_energy;
"
        + (blend == VmapBlend.Multiply
            ? @"    if (layer_alpha <= 0.0) {
        discard;
    }
    ALBEDO = mix(vec3(1.0), base, layer_alpha);
    EMISSION = glow * layer_alpha;
    ALPHA = 1.0;
"
            : @"    ALBEDO = base;
    EMISSION = glow;
    ALPHA = layer_alpha;
")
        + "}\n";

    /// <summary>Build GDShader source for baked (vertex lightmap + deluxemap) weighted blending.</summary>
    public static string BakedCode(VmapBlend blend) =>
        "// Vortex Arena editor blend overlay (baked vertex lighting + deluxemap). Generated in C#.\n"
        + "shader_type spatial;\n"
        + $"render_mode cull_back, depth_draw_never, {BlendModeToken(blend)}, ambient_light_disabled;\n"
        + CommonUniforms
        + LitUniforms
        + EditorWorldShader.OriginalLightFunctions
        + BakedPrelude
        + "\nvoid fragment() {\n"
        + SampleAndWeightBlock
        + BakedLightingBlock
        + (blend == VmapBlend.Multiply
            ? @"    if (layer_alpha <= 0.0) {
        discard;
    }
    ALBEDO = base * layer_alpha;
    EMISSION = mix(vec3(1.0), emit, layer_alpha);
    ALPHA = 1.0;
"
            : @"    ALBEDO = base;
    EMISSION = emit;
    ALPHA = layer_alpha;
")
        + "}\n";

    /// <summary>Build GDShader source for lightmap-atlas weighted blending (UV2 = lightmap, CUSTOM1.xy = blend).</summary>
    public static string LightmapAtlasCode(VmapBlend blend) =>
        "// Vortex Arena editor blend overlay (lightmap atlas + deluxemap via UV2, blend atlas via CUSTOM1.xy). Generated in C#.\n"
        + "shader_type spatial;\n"
        + $"render_mode cull_back, depth_draw_never, {BlendModeToken(blend)}, ambient_light_disabled;\n"
        + CommonUniforms
        + LitUniforms
        + EditorWorldShader.MapLightFunctions
        + AtlasPrelude
        + "\nvoid fragment() {\n"
        + AtlasSampleAndWeightBlock
        + AtlasLightingBlock
        + (blend == VmapBlend.Multiply
            ? @"    if (layer_alpha <= 0.0) {
        discard;
    }
    ALBEDO = base * layer_alpha;
    EMISSION = mix(vec3(1.0), emit, layer_alpha);
    ALPHA = 1.0;
"
            : @"    ALBEDO = base;
    EMISSION = emit;
    ALPHA = layer_alpha;
")
        + "}\n";

    /// <summary>Build GDShader source for weighted blending in the L1-A unbaked ambient fallback mode.</summary>
    public static string UnbakedFallbackCode(VmapBlend blend)
    {
        if (blend == VmapBlend.Multiply)
        {
            return "// Vortex Arena weighted blend overlay (unbaked ambient fallback multiply). Generated in C#.\n"
                + "shader_type spatial;\n"
                + "render_mode cull_back, depth_draw_never, blend_mul, unshaded;\n"
                + CommonUniforms
                + "uniform float ambient_floor = 0.85;\n"
                + "\nvoid fragment() {\n"
                + SampleAndWeightBlock
                + @"    if (layer_alpha <= 0.0) {
        discard;
    }
    ALBEDO = mix(vec3(1.0), base, layer_alpha);
    ALPHA = 1.0;
}
";
        }
        return "// Vortex Arena weighted blend overlay (unbaked ambient fallback). Generated in C#.\n"
            + "shader_type spatial;\n"
            + $"render_mode cull_back, depth_draw_never, {BlendModeToken(blend)}, ambient_light_disabled;\n"
            + CommonUniforms
            + LitUniforms
            + "uniform float ambient_floor = 0.85;\n"
            + EditorWorldShader.OriginalLightFunctions
            + @"
varying vec3 v_world_normal;
void vertex() {
    v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
}
void fragment() {
"
            + SampleAndWeightBlock
            + @"    ROUGHNESS = 0.9;
    METALLIC = 0.0;
    if (normal_strength > 0.0) {
        NORMAL_MAP = texture(normal_tex, uv).rgb;
        NORMAL_MAP_DEPTH = normal_strength;
    }
    vec3 wn = normalize(v_world_normal);
    float hemi = mix(0.76, 1.05, clamp(wn.y * 0.5 + 0.5, 0.0, 1.0));
    float key_fill = 0.86 + 0.18 * clamp(dot(wn, normalize(vec3(0.42, 0.78, 0.46))), -1.0, 1.0);
    vec3 glow = glow_energy > 0.0 ? texture(glow_tex, uv).rgb * glow_energy : vec3(0.0);
    ALBEDO = base;
    EMISSION = original_light(base, vec3(clamp(ambient_floor, 0.0, 1.5) * hemi * key_fill), glow);
    ALPHA = layer_alpha;
}
";
    }

    private static string BlendModeToken(VmapBlend blend) => blend switch
    {
        VmapBlend.Add => "blend_add",
        VmapBlend.Multiply => "blend_mul",
        _ => "blend_mix",
    };

    private const string CommonUniforms = @"
uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
uniform vec3 albedo_tint = vec3(1.0);
uniform vec2 uv_scale = vec2(1.0, 1.0);
uniform float alpha_cutoff = 0.0;

// Linear RGBA8 blend-map atlas sampled at UV2; no source_color so 0..1 weights stay linear.
uniform sampler2D blend_atlas : hint_default_black, filter_linear, repeat_disable;
// Unit channel selector (R/G/B/A); all-zero selects unweighted full 1.0.
uniform vec4 channel_mask = vec4(1.0, 0.0, 0.0, 0.0);
// Luminance-height modulation for crisp crevice transitions (0 = linear weight, >0 = crisper height edge).
uniform float height_contrast = 0.35;
";

    private const string LitUniforms = @"
uniform sampler2D glow_tex : source_color, hint_default_black;
uniform float glow_energy = 0.0;

uniform sampler2D normal_tex : hint_normal;
uniform float normal_strength = 0.0;
";

    private const string BakedPrelude = @"
varying vec3 v_deluxe;

global uniform float editor_bake_scale;
global uniform float editor_bake_ambient;
global uniform float editor_bake_gamma;
global uniform float editor_bake_range;
global uniform float editor_deluxe;

const float DELUXE_FLOOR = 0.55;
const float DELUXE_CEIL = 1.6;
const float DELUXE_SOFT = 0.25;

void vertex() {
    v_deluxe = CUSTOM0.xyz;
}
";

    private const string SampleAndWeightBlock = @"    vec2 uv = UV * uv_scale;
    vec4 t = texture(albedo_tex, uv);
    if (alpha_cutoff > 0.0 && t.a < alpha_cutoff) {
        discard;
    }

    float mask_sum = channel_mask.r + channel_mask.g + channel_mask.b + channel_mask.a;
    float weight = mask_sum > 0.0 ? dot(texture(blend_atlas, UV2), channel_mask) : 1.0;
    weight = clamp(weight, 0.0, 1.0);

    // Height-aware blend crispness using luminance as a texture-relief proxy:
    // weight = 0 -> (luma - 1) * contrast <= 0 -> 0.0; weight = 1 -> 1 + luma * contrast >= 1 -> 1.0.
    float luma = clamp(dot(t.rgb, vec3(0.299, 0.587, 0.114)), 0.0, 1.0);
    float contrast = max(height_contrast, 0.0);
    float blended_weight = clamp(weight * (1.0 + contrast) + (luma - 1.0) * contrast, 0.0, 1.0);
    float layer_alpha = clamp(t.a * blended_weight, 0.0, 1.0);
    vec3 base = t.rgb * albedo_tint;
";

    private const string BakedLightingBlock = @"    ROUGHNESS = 0.9;
    METALLIC = 0.0;

    vec3 stored = max(COLOR.rgb, vec3(0.0));
    vec3 baked = pow(stored * stored * editor_bake_range, vec3(editor_bake_gamma)) * editor_bake_scale;

    if (normal_strength > 0.0 && editor_deluxe > 0.0) {
        vec3 nm = texture(normal_tex, uv).xyz * 2.0 - 1.0;
        nm.xy *= normal_strength;
        vec3 n_view = normalize(TANGENT * nm.x + BINORMAL * nm.y + NORMAL * nm.z);
        vec3 n_world = normalize((INV_VIEW_MATRIX * vec4(n_view, 0.0)).xyz);
        vec3 flat_world = normalize((INV_VIEW_MATRIX * vec4(NORMAL, 0.0)).xyz);
        vec3 ldir = normalize(v_deluxe);

        float nd_flat = max(dot(flat_world, ldir), 0.0) + DELUXE_SOFT;
        float nd_px = max(dot(n_world, ldir), 0.0) + DELUXE_SOFT;
        float k = clamp(nd_px / nd_flat, DELUXE_FLOOR, DELUXE_CEIL);
        baked *= mix(1.0, k, editor_deluxe);
    }

    vec3 emit = original_light(base, baked + vec3(editor_bake_ambient), texture(glow_tex, uv).rgb * glow_energy);
";

    private const string AtlasPrelude = @"
uniform sampler2D lightmap_tex : hint_default_black, filter_linear, repeat_disable;
uniform sampler2D deluxemap_tex : hint_default_black, filter_linear, repeat_disable;
uniform bool has_deluxemap = false;
uniform bool map_lighting = false;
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

void vertex() {
    v_blend_uv = CUSTOM1.xy;
}
";

    private const string AtlasSampleAndWeightBlock = @"    vec2 uv = UV * uv_scale;
    vec4 t = texture(albedo_tex, uv);
    if (alpha_cutoff > 0.0 && t.a < alpha_cutoff) {
        discard;
    }

    float mask_sum = channel_mask.r + channel_mask.g + channel_mask.b + channel_mask.a;
    float weight = mask_sum > 0.0 ? dot(texture(blend_atlas, v_blend_uv), channel_mask) : 1.0;
    weight = clamp(weight, 0.0, 1.0);

    float luma = clamp(dot(t.rgb, vec3(0.299, 0.587, 0.114)), 0.0, 1.0);
    float contrast = max(height_contrast, 0.0);
    float blended_weight = clamp(weight * (1.0 + contrast) + (luma - 1.0) * contrast, 0.0, 1.0);
    float layer_alpha = clamp(t.a * blended_weight, 0.0, 1.0);
    vec3 base = t.rgb * albedo_tint;
";

    private const string AtlasLightingBlock = @"    ROUGHNESS = 0.9;
    METALLIC = 0.0;

    vec3 stored = max(texture(lightmap_tex, UV2).rgb, vec3(0.0));
    float decode_range = atlas_encode_range > 0.0 ? atlas_encode_range : editor_bake_range;
    vec3 irradiance = stored * stored * decode_range;
    vec3 baked = map_lighting ? irradiance : pow(irradiance, vec3(editor_bake_gamma)) * editor_bake_scale;

    if (has_deluxemap && normal_strength > 0.0 && editor_deluxe > 0.0) {
        vec3 nm = texture(normal_tex, uv).xyz * 2.0 - 1.0;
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

    vec3 glow = texture(glow_tex, uv).rgb * glow_energy;
    vec3 emit;
    if (map_lighting) {
        emit = map_light(base, baked, glow);
    } else {
        emit = original_light(base, baked + vec3(editor_bake_ambient), glow);
    }
";
}
