using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Vmap;

/// <summary>
/// The editor world's surface shader when lighting is BAKED (design doc §10.1, the "compute it once" step).
///
/// Structure is DarkPlaces'/q3map2's, and the same split the shipped <see cref="Loaders.LightmapShader"/>
/// uses: the precomputed light rides in <c>EMISSION</c>, where no light source touches it, while
/// <c>ALBEDO</c> stays available for the handful of REAL-TIME lights worth keeping (the sun, with its
/// shadows). That is what lets one shadowed directional light coexist with hundreds of baked fixtures at no
/// per-pixel cost per fixture.
///
/// The baked term arrives in the mesh's COLOR channel — a vertex lightmap. Vertex granularity rather than a
/// chart atlas is the deliberate first rung: it needs no UV2, no packing and no atlas residency, and the
/// geometry is subdivided at bake time so the gradients land where a lightmap's luxels would.
/// </summary>
public static class EditorWorldShader
{
    /// <summary>
    /// Fallback HDR range for the baked vertex colours, used only until a bake measures its own.
    ///
    /// The light is stored as <c>sqrt(value / range)</c> and squared back in the shader. The square root is
    /// not decoration: storing linearly at a range wide enough for the peaks would leave the median at ~2 of
    /// 255 levels and band every dark surface. The RANGE itself is measured per bake
    /// (<see cref="EditorLightBake.EncodeRange"/>) because a fixed one silently clips the top of the
    /// distribution, and a clipped bake looks exactly like a flat one.
    /// </summary>
    public const float BakedColorRange = 48f;


    public static readonly StringName AlbedoTexParam = "albedo_tex";
    public static readonly StringName AlbedoTintParam = "albedo_tint";
    public static readonly StringName UvScaleParam = "uv_scale";
    public static readonly StringName AlphaCutoffParam = "alpha_cutoff";
    public static readonly StringName GlowTexParam = "glow_tex";
    public static readonly StringName GlowEnergyParam = "glow_energy";
    public static readonly StringName NormalTexParam = "normal_tex";
    public static readonly StringName NormalStrengthParam = "normal_strength";
    public static readonly StringName LightmapTexParam = "lightmap_tex";
    public static readonly StringName DeluxemapTexParam = "deluxemap_tex";
    public static readonly StringName HasDeluxemapParam = "has_deluxemap";
    public static readonly StringName AtlasEncodeRangeParam = "atlas_encode_range";
    public static readonly StringName AmbientFloorParam = "ambient_floor";

    private static Shader? _shader;
    private static Shader? _maskedShader;
    private static Shader? _megaShader;
    private static Shader? _megaMaskedShader;
    private static Shader? _overlayMix;
    private static Shader? _overlayAdd;
    private static Shader? _overlayMul;
    private static Shader? _atlasShader;
    private static Shader? _atlasMaskedShader;
    private static Shader? _megaAtlasShader;
    private static Shader? _megaAtlasMaskedShader;
    private static Shader? _atlasOverlayMix;
    private static Shader? _atlasOverlayAdd;
    private static Shader? _atlasOverlayMul;
    private static Shader? _unbakedFallbackShader;
    private static Shader? _unbakedFallbackMaskedShader;
    private static Shader? _unbakedFallbackOverlayMix;
    private static Shader? _unbakedFallbackOverlayAdd;
    private static Shader? _unbakedFallbackOverlayMul;

    public static Shader Instance => _shader ??= new Shader { Code = Code };

    /// <summary>Alpha-scissor variant of <see cref="Instance"/> (keeps opaque surfaces free of <c>discard</c> for Hi-Z and solid shadow batching).</summary>
    public static Shader MaskedInstance => _maskedShader ??= new Shader { Code = MaskedCode };

    /// <summary>Texture2DArray mega-batch variant of <see cref="Instance"/> (opaque baked vertex lighting).</summary>
    public static Shader MegaBatchInstance => _megaShader ??= new Shader { Code = MegaBatchCode };

    /// <summary>Texture2DArray mega-batch variant of <see cref="Instance"/> with per-vertex alpha scissor cutoff.</summary>
    public static Shader MegaBatchMaskedInstance => _megaMaskedShader ??= new Shader { Code = MegaBatchMaskedCode };

    /// <summary>
    /// Cached lightmap-atlas spatial shader (backlog P3): samples precomputed RGBA8 <c>lightmap_tex</c> and
    /// optional <c>deluxemap_tex</c> via <c>UV2</c> with smooth bilinear luxel filtering instead of vertex
    /// <c>COLOR</c>/<c>CUSTOM0</c>.
    /// </summary>
    public static Shader LightmapAtlasInstance => _atlasShader ??= new Shader { Code = LightmapAtlasCode };

    /// <summary>Alpha-scissor variant of <see cref="LightmapAtlasInstance"/> (keeps opaque atlas surfaces free of <c>discard</c>).</summary>
    public static Shader LightmapAtlasMaskedInstance => _atlasMaskedShader ??= new Shader { Code = LightmapAtlasMaskedCode };

    /// <summary>Texture2DArray mega-batch variant of <see cref="LightmapAtlasInstance"/> (opaque Enhanced / atlas).</summary>
    public static Shader MegaBatchAtlasInstance => _megaAtlasShader ??= new Shader { Code = MegaBatchAtlasCode };

    /// <summary>Texture2DArray mega-batch variant of <see cref="LightmapAtlasInstance"/> with per-vertex alpha scissor.</summary>
    public static Shader MegaBatchAtlasMaskedInstance => _megaAtlasMaskedShader ??= new Shader { Code = MegaBatchAtlasMaskedCode };

    /// <summary>
    /// Cached lightmap-atlas overlay shader for an extra unweighted face layer blended over an atlas-lit base pass.
    /// </summary>
    public static Shader LightmapAtlasOverlayInstance(VmapBlend blend) => blend switch
    {
        VmapBlend.Add => _atlasOverlayAdd ??= new Shader { Code = LightmapAtlasOverlayCode(VmapBlend.Add) },
        VmapBlend.Multiply => _atlasOverlayMul ??= new Shader { Code = LightmapAtlasOverlayCode(VmapBlend.Multiply) },
        _ => _atlasOverlayMix ??= new Shader { Code = LightmapAtlasOverlayCode(VmapBlend.Alpha) },
    };

    /// <summary>Build the GDShader source for a lightmap-atlas overlay pass.</summary>
    public static string LightmapAtlasOverlayCode(VmapBlend blend) => blend switch
    {
        VmapBlend.Add =>
            AtlasShaderHeader
            + "render_mode cull_back, depth_draw_never, blend_add, ambient_light_disabled;\n"
            + AtlasShaderBody
            + "}\n",
        VmapBlend.Multiply =>
            AtlasShaderHeader
            + "render_mode cull_back, depth_draw_never, blend_mul, ambient_light_disabled;\n"
            + AtlasShaderBody
            + "}\n",
        _ =>
            AtlasShaderHeader
            + "render_mode cull_back, depth_draw_never, blend_mix, ambient_light_disabled;\n"
            + AtlasShaderBody
            + "    ALPHA = t.a;\n"
            + "}\n",
    };

    /// <summary>
    /// Cached baked-mode overlay shader for an extra face layer blended over the base pass.
    /// Keeps the base shader's vertex lighting, deluxemap, and emission terms while turning depth writes off
    /// (<c>depth_draw_never</c>) and selecting the matching GPU blend mode.
    /// </summary>
    public static Shader OverlayInstance(VmapBlend blend) => blend switch
    {
        VmapBlend.Add => _overlayAdd ??= new Shader { Code = OverlayCode(VmapBlend.Add) },
        VmapBlend.Multiply => _overlayMul ??= new Shader { Code = OverlayCode(VmapBlend.Multiply) },
        _ => _overlayMix ??= new Shader { Code = OverlayCode(VmapBlend.Alpha) },
    };

    /// <summary>Build the GDShader source for a baked-mode overlay pass.</summary>
    public static string OverlayCode(VmapBlend blend) => blend switch
    {
        VmapBlend.Add =>
            ShaderHeader
            + "render_mode cull_back, depth_draw_never, blend_add, ambient_light_disabled;\n"
            + ShaderBody
            + "}\n",
        VmapBlend.Multiply =>
            ShaderHeader
            + "render_mode cull_back, depth_draw_never, blend_mul, ambient_light_disabled;\n"
            + ShaderBody
            + "}\n",
        _ =>
            ShaderHeader
            + "render_mode cull_back, depth_draw_never, blend_mix, ambient_light_disabled;\n"
            + ShaderBody
            + "    ALPHA = t.a;\n"
            + "}\n",
    };

    private const string ShaderHeader = @"// Vortex Arena editor world (baked vertex lighting). Generated in C#.
shader_type spatial;
// ambient_light_disabled: the baked term already accounts for fill; letting the environment add its own on
// top washes out exactly the contrast the bake exists to provide.
";

    // Original bakes and source_color textures are linear. The native display framebuffer
    // cancels Godot's final sRGB conversion, so encode the combined contribution here once.
    internal const string OriginalLightFunctions = Client.DisplayFramebuffer.ShaderFunctions + @"
vec3 original_light(inout vec3 base, vec3 light, vec3 glow) {
    vec3 lit = base * light + glow;
    if (dp_framebuffer > 0.5 && !OUTPUT_IS_SRGB) {
        base = dp_display(base);
        return dp_display(lit);
    }
    return lit;
}
";

    private const string ShaderBodyPrefix = OriginalLightFunctions + @"
uniform sampler2D albedo_tex : source_color, filter_linear_mipmap_anisotropic;
uniform vec3 albedo_tint = vec3(1.0);
uniform vec2 uv_scale = vec2(1.0, 1.0);
uniform float alpha_cutoff = 0.0;

uniform sampler2D glow_tex : source_color, hint_default_black;  // fixture self-illumination page
uniform float glow_energy = 0.0;

uniform sampler2D normal_tex : hint_normal;   // the shader's _norm companion
uniform float normal_strength = 0.0;          // 0 when the material has no normal map

// The deluxemap: the direction the baked light arrived from, per vertex, in world space.
varying vec3 v_deluxe;

// LIVE controls, global on purpose: per-material uniforms are frozen into the material cache at build time,
// which is exactly how the first version of these knobs came to do nothing at all. A global is one
// RenderingServer set away from every surface, every frame, no rebuild, no rebake.
global uniform float editor_bake_scale;    // overall strength of the baked light
global uniform float editor_bake_ambient;  // flat floor added in-shader (ambient_light_disabled blocks the scene's)
global uniform float editor_bake_gamma;    // response curve on the baked light: >1 = punchier, more contrast
global uniform float editor_bake_range;    // HDR decode range, measured from the bake itself
global uniform float editor_deluxe;        // 0..1 blend of the per-pixel deluxe term

// How far the per-pixel term may push the baked light. Bounded on BOTH sides: the floor is what keeps a
// normal-mapped crevice from going black, the ceiling what keeps a facing-on one from blowing out.
const float DELUXE_FLOOR = 0.55;
const float DELUXE_CEIL = 1.6;

// Added to BOTH cosines before the ratio: it bounds how hard the term can push at grazing angles without
// biasing the ratio away from 1, which any one-sided floor does.
const float DELUXE_SOFT = 0.25;

void vertex() {
    // CUSTOM0 carries the baked light direction. It has to be forwarded through a varying: a custom vertex
    // attribute is not visible to the fragment stage on its own.
    v_deluxe = CUSTOM0.xyz;
}

void fragment() {
    vec4 t = texture(albedo_tex, UV * uv_scale);
";

    private const string ShaderBodySuffix = @"
    vec3 base = t.rgb * albedo_tint;

    // ALBEDO feeds the real-time lights (the sun): its shadows and direction stay live and correct.
    ROUGHNESS = 0.9;
    METALLIC = 0.0;

    // EMISSION carries what was computed offline: the baked fixture light modulating this surface's own
    // colour, plus the fixture's glow page for the emitting faces themselves. The gamma curve is applied to
    // the LIGHT, not the albedo — the same place a lightmap's own storage response lives, and the knob that
    // separates physically-averaged-and-flat from the punchy compiled look.
    vec3 stored = max(COLOR.rgb, vec3(0.0));
    vec3 baked = pow(stored * stored * editor_bake_range, vec3(editor_bake_gamma)) * editor_bake_scale;

    // DELUXE: re-shade the baked light against this PIXEL's normal instead of the vertex's.
    //
    // The bake already applied N.L using the vertex normal, so the correction is the ratio between the
    // per-pixel and per-vertex terms — that is what makes a normal-mapped brick react to where the light
    // actually is. Irradiance alone cannot do this: it records how much light arrived, never from where,
    // which is why every pixel of a face shades identically without it.
    if (normal_strength > 0.0 && editor_deluxe > 0.0) {
        vec3 nm = texture(normal_tex, UV * uv_scale).xyz * 2.0 - 1.0;
        nm.xy *= normal_strength;
        vec3 n_view = normalize(TANGENT * nm.x + BINORMAL * nm.y + NORMAL * nm.z);
        vec3 n_world = normalize((INV_VIEW_MATRIX * vec4(n_view, 0.0)).xyz);
        vec3 flat_world = normalize((INV_VIEW_MATRIX * vec4(NORMAL, 0.0)).xyz);
        vec3 ldir = normalize(v_deluxe);

        // SYMMETRIC softening, and that symmetry is the whole point: the ratio must be exactly 1 where the
        // normal map does nothing, so that a flat pixel keeps precisely the irradiance the bake computed.
        // Flooring only the denominator broke that identity — where light arrives at a shallow angle the
        // true cosine is ~0.05 but the denominator read 0.25, so an UNPERTURBED pixel came out at a fifth
        // of its own light. That is a smooth 45% darkening across every grazing-lit surface, which is what
        // the dark band on the ceiling slats actually was.
        float nd_flat = max(dot(flat_world, ldir), 0.0) + DELUXE_SOFT;
        float nd_px = max(dot(n_world, ldir), 0.0) + DELUXE_SOFT;

        // The ratio MODULATES the baked light; it must never annihilate it. COLOR holds irradiance — the
        // total that arrived from every direction — while v_deluxe is only its dominant one, so a pixel
        // whose normal turns away from that one direction is still lit by the rest.
        float k = clamp(nd_px / nd_flat, DELUXE_FLOOR, DELUXE_CEIL);
        baked *= mix(1.0, k, editor_deluxe);
    }
    EMISSION = original_light(base, baked + vec3(editor_bake_ambient), texture(glow_tex, UV * uv_scale).rgb * glow_energy);
    ALBEDO = base;
";

    private const string ShaderBody =
        ShaderBodyPrefix
        + "    if (alpha_cutoff > 0.0 && t.a < alpha_cutoff) {\n        discard;\n    }\n"
        + ShaderBodySuffix;

    public const string Code =
        ShaderHeader
        + "render_mode cull_back, depth_draw_opaque, ambient_light_disabled;\n"
        + ShaderBodyPrefix
        + ShaderBodySuffix
        + "}\n";

    public const string MaskedCode =
        ShaderHeader
        + "render_mode cull_disabled, depth_draw_opaque, ambient_light_disabled;\n"   // cut-outs are authored to be seen both ways
        + ShaderBody
        + "}\n";

    private const string MegaBatchBodyPrefix = OriginalLightFunctions + @"
uniform sampler2DArray albedo_arr : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray normal_arr : hint_normal, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray glow_arr : source_color, filter_linear_mipmap, repeat_enable;

varying vec3 v_deluxe;
varying flat float v_alpha_cutoff;
varying flat vec4 v_layers;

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
    v_alpha_cutoff = CUSTOM0.w;
    v_layers = CUSTOM1;
}

void fragment() {
    vec4 t = texture(albedo_arr, vec3(UV, v_layers.x));
";

    private const string MegaBatchBodySuffix = @"
    vec3 base = t.rgb;
    ROUGHNESS = 0.9;
    METALLIC = 0.0;

    vec3 stored = max(COLOR.rgb, vec3(0.0));
    vec3 baked = pow(stored * stored * editor_bake_range, vec3(editor_bake_gamma)) * editor_bake_scale;

    if (v_layers.y >= 0.0 && editor_deluxe > 0.0) {
        vec3 nm = texture(normal_arr, vec3(UV, v_layers.y)).xyz * 2.0 - 1.0;
        vec3 n_view = normalize(TANGENT * nm.x + BINORMAL * nm.y + NORMAL * nm.z);
        vec3 n_world = normalize((INV_VIEW_MATRIX * vec4(n_view, 0.0)).xyz);
        vec3 flat_world = normalize((INV_VIEW_MATRIX * vec4(NORMAL, 0.0)).xyz);
        vec3 ldir = normalize(v_deluxe);

        float nd_flat = max(dot(flat_world, ldir), 0.0) + DELUXE_SOFT;
        float nd_px = max(dot(n_world, ldir), 0.0) + DELUXE_SOFT;
        float k = clamp(nd_px / nd_flat, DELUXE_FLOOR, DELUXE_CEIL);
        baked *= mix(1.0, k, editor_deluxe);
    }

    vec3 glow_col = vec3(0.0);
    if (v_layers.w > 0.0) {
        if (v_layers.z >= 0.0) {
            glow_col = texture(glow_arr, vec3(UV, v_layers.z)).rgb * v_layers.w;
        } else if (v_layers.z < -1.5) {
            glow_col = base * v_layers.w;
        }
    }
    EMISSION = original_light(base, baked + vec3(editor_bake_ambient), glow_col);
    ALBEDO = base;
}
";

    public const string MegaBatchCode =
        ShaderHeader
        + "render_mode cull_back, depth_draw_opaque, ambient_light_disabled;\n"
        + MegaBatchBodyPrefix
        + MegaBatchBodySuffix;

    public const string MegaBatchMaskedCode =
        ShaderHeader
        + "render_mode cull_disabled, depth_draw_opaque, ambient_light_disabled;\n"
        + MegaBatchBodyPrefix
        + "    if (v_alpha_cutoff > 0.0 && t.a < v_alpha_cutoff) { discard; }\n"
        + MegaBatchBodySuffix;

    private const string AtlasShaderHeader = @"// Vortex Arena editor world (baked lightmap atlas + deluxemap via UV2). Generated in C#.
shader_type spatial;
// ambient_light_disabled: the baked lightmap atlas already accounts for direct + indirect bounce lighting.
";

    // Match LightmapShader's combine for normalized brush atlases. Both colour textures
    // here have source_color and the atlas contains *linear* samples. Recover display
    // values before the DarkPlaces multiply, including the 2x lightmap factor.
    internal const string MapLightFunctions = OriginalLightFunctions + @"
global uniform float world_gamma_space;
global uniform float world_lightmap_scale;
global uniform vec3 map_tint;

vec3 map_light(inout vec3 base, vec3 irradiance, vec3 glow) {
    float gain = 2.0 * world_lightmap_scale;
    if (world_gamma_space > 0.5 || OUTPUT_IS_SRGB) {
        vec3 raw = OUTPUT_IS_SRGB ? base : dp_display(base);
        vec3 lit = raw * dp_display(irradiance) * gain + (OUTPUT_IS_SRGB ? glow : dp_display(glow));
        base = (dp_framebuffer > 0.5 ? raw : base) * map_tint;
        return OUTPUT_IS_SRGB ? lit * map_tint : dp_fb(lit * map_tint);
    }
    base *= map_tint;
    return base * irradiance * gain + glow * map_tint;
}
";

    private const string AtlasShaderBodyPrefix = MapLightFunctions + @"
uniform sampler2D albedo_tex : source_color, filter_linear_mipmap_anisotropic;
uniform vec3 albedo_tint = vec3(1.0);
uniform vec2 uv_scale = vec2(1.0, 1.0);
uniform float alpha_cutoff = 0.0;

uniform sampler2D glow_tex : source_color, hint_default_black;
uniform float glow_energy = 0.0;

uniform sampler2D normal_tex : hint_normal;
uniform float normal_strength = 0.0;

// Linear RGBA8 lightmap atlas sampled at UV2 (sqrt-HDR encoded; no source_color so decode stays linear).
uniform sampler2D lightmap_tex : hint_default_black, filter_linear, repeat_disable;
// Optional linear RGBA8 deluxemap atlas sampled at UV2 (Quake-space unit light direction * 0.5 + 0.5).
uniform sampler2D deluxemap_tex : hint_default_black, filter_linear, repeat_disable;
uniform bool has_deluxemap = false;
// Per-atlas HDR decode ceiling; falls back to global editor_bake_range when <= 0.
uniform bool map_lighting = false;
uniform float atlas_encode_range = 0.0;

global uniform float editor_bake_scale;
global uniform float editor_bake_ambient;
global uniform float editor_bake_gamma;
global uniform float editor_bake_range;
global uniform float editor_deluxe;

const float DELUXE_FLOOR = 0.55;
const float DELUXE_CEIL = 1.6;
const float DELUXE_SOFT = 0.25;

void fragment() {
    vec4 t = texture(albedo_tex, UV * uv_scale);
";

    private const string AtlasShaderBodySuffix = @"
    vec3 base = t.rgb * albedo_tint;
    ROUGHNESS = 0.9;
    METALLIC = 0.0;

    vec3 stored = max(texture(lightmap_tex, UV2).rgb, vec3(0.0));
    float decode_range = atlas_encode_range > 0.0 ? atlas_encode_range : editor_bake_range;
    vec3 irradiance = stored * stored * decode_range;
    vec3 baked = map_lighting ? irradiance : pow(irradiance, vec3(editor_bake_gamma)) * editor_bake_scale;

    if (has_deluxemap && normal_strength > 0.0 && editor_deluxe > 0.0) {
        vec3 nm = texture(normal_tex, UV * uv_scale).xyz * 2.0 - 1.0;
        nm.xy *= normal_strength;
        vec3 n_view = normalize(TANGENT * nm.x + BINORMAL * nm.y + NORMAL * nm.z);
        vec3 n_world = normalize((INV_VIEW_MATRIX * vec4(n_view, 0.0)).xyz);
        vec3 flat_world = normalize((INV_VIEW_MATRIX * vec4(NORMAL, 0.0)).xyz);

        // Deluxemap encodes Quake-space direction; map to Godot world space via Coords.ToGodot = (x, z, -y).
        vec3 dq = texture(deluxemap_tex, UV2).rgb * 2.0 - 1.0;
        vec3 dg = vec3(dq.x, dq.z, -dq.y);
        float dg_len = length(dg);
        vec3 ldir = dg_len > 1e-4 ? dg / dg_len : flat_world;

        float nd_flat = max(dot(flat_world, ldir), 0.0) + DELUXE_SOFT;
        float nd_px = max(dot(n_world, ldir), 0.0) + DELUXE_SOFT;
        float k = clamp(nd_px / nd_flat, DELUXE_FLOOR, DELUXE_CEIL);
        baked *= mix(1.0, k, editor_deluxe);
    }

    vec3 glow = texture(glow_tex, UV * uv_scale).rgb * glow_energy;
    if (map_lighting) {
        EMISSION = map_light(base, baked, glow);
    } else {
        EMISSION = original_light(base, baked + vec3(editor_bake_ambient), glow);
    }
    ALBEDO = base;
";

    private const string AtlasShaderBody =
        AtlasShaderBodyPrefix
        + "    if (alpha_cutoff > 0.0 && t.a < alpha_cutoff) {\n        discard;\n    }\n"
        + AtlasShaderBodySuffix;

    public const string LightmapAtlasCode =
        AtlasShaderHeader
        + "render_mode cull_back, depth_draw_opaque, ambient_light_disabled;\n"
        + AtlasShaderBodyPrefix
        + AtlasShaderBodySuffix
        + "}\n";

    public const string LightmapAtlasMaskedCode =
        AtlasShaderHeader
        + "render_mode cull_disabled, depth_draw_opaque, ambient_light_disabled;\n"   // cut-outs are authored to be seen both ways
        + AtlasShaderBody
        + "}\n";

    private const string MegaBatchAtlasBodyPrefix = MapLightFunctions + @"
uniform sampler2DArray albedo_arr : source_color, filter_linear_mipmap_anisotropic;
uniform sampler2DArray normal_arr : hint_normal, filter_linear_mipmap_anisotropic;
uniform sampler2DArray glow_arr : source_color, filter_linear_mipmap_anisotropic;

uniform sampler2D lightmap_tex : hint_default_black, filter_linear, repeat_disable;
uniform sampler2D deluxemap_tex : hint_default_black, filter_linear, repeat_disable;
uniform bool has_deluxemap = false;
uniform bool map_lighting = false;
uniform float atlas_encode_range = 0.0;

varying flat vec4 v_layers;
varying flat float v_alpha_cutoff;

global uniform float editor_bake_scale;
global uniform float editor_bake_ambient;
global uniform float editor_bake_gamma;
global uniform float editor_bake_range;
global uniform float editor_deluxe;

const float DELUXE_FLOOR = 0.55;
const float DELUXE_CEIL = 1.6;
const float DELUXE_SOFT = 0.25;

void vertex() {
    v_alpha_cutoff = CUSTOM0.w;
    v_layers = CUSTOM1;
}

void fragment() {
    vec4 t = texture(albedo_arr, vec3(UV, v_layers.x));
";

    private const string MegaBatchAtlasBodySuffix = @"
    vec3 base = t.rgb;
    ROUGHNESS = 0.9;
    METALLIC = 0.0;

    vec3 stored = max(texture(lightmap_tex, UV2).rgb, vec3(0.0));
    float decode_range = atlas_encode_range > 0.0 ? atlas_encode_range : editor_bake_range;
    vec3 irradiance = stored * stored * decode_range;
    vec3 baked = map_lighting ? irradiance : pow(irradiance, vec3(editor_bake_gamma)) * editor_bake_scale;

    if (has_deluxemap && v_layers.y >= 0.0 && editor_deluxe > 0.0) {
        vec3 nm = texture(normal_arr, vec3(UV, v_layers.y)).xyz * 2.0 - 1.0;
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

    vec3 glow_col = vec3(0.0);
    if (v_layers.w > 0.0) {
        if (v_layers.z >= 0.0) {
            glow_col = texture(glow_arr, vec3(UV, v_layers.z)).rgb * v_layers.w;
        } else if (v_layers.z < -1.5) {
            glow_col = base * v_layers.w;
        }
    }
    if (map_lighting) {
        EMISSION = map_light(base, baked, glow_col);
    } else {
        EMISSION = original_light(base, baked + vec3(editor_bake_ambient), glow_col);
    }
    ALBEDO = base;
}
";

    public const string MegaBatchAtlasCode =
        AtlasShaderHeader
        + "render_mode cull_back, depth_draw_opaque, ambient_light_disabled;\n"
        + MegaBatchAtlasBodyPrefix
        + MegaBatchAtlasBodySuffix;

    public const string MegaBatchAtlasMaskedCode =
        AtlasShaderHeader
        + "render_mode cull_disabled, depth_draw_opaque, ambient_light_disabled;\n"
        + MegaBatchAtlasBodyPrefix
        + "    if (v_alpha_cutoff > 0.0 && t.a < v_alpha_cutoff) { discard; }\n"
        + MegaBatchAtlasBodySuffix;

    /// <summary>
    /// Readable directional-hemisphere ambient fallback shader for unbaked Legacy <c>.vmap</c> maps played in
    /// normal gametypes (L1-A): supplies a directional hemisphere ambient floor via <c>EMISSION</c> while
    /// preserving real-time lights on <c>ALBEDO</c> and native display-buffer encoding via <see cref="OriginalLightFunctions"/>.
    /// </summary>
    public static Shader UnbakedFallbackInstance => _unbakedFallbackShader ??= new Shader { Code = UnbakedFallbackCode };

    /// <summary>Two-sided (<c>cull_disabled</c>) variant of <see cref="UnbakedFallbackInstance"/> for alpha-cutout materials.</summary>
    public static Shader UnbakedFallbackMaskedInstance => _unbakedFallbackMaskedShader ??= new Shader { Code = UnbakedFallbackMaskedCode };

    /// <summary>
    /// Cached unbaked-fallback overlay shader for an extra unweighted face layer blended over an unbaked
    /// hemisphere-lit base pass.
    /// </summary>
    public static Shader UnbakedFallbackOverlayInstance(VmapBlend blend) => blend switch
    {
        VmapBlend.Add => _unbakedFallbackOverlayAdd ??= new Shader { Code = UnbakedFallbackOverlayCode(VmapBlend.Add) },
        VmapBlend.Multiply => _unbakedFallbackOverlayMul ??= new Shader { Code = UnbakedFallbackOverlayCode(VmapBlend.Multiply) },
        _ => _unbakedFallbackOverlayMix ??= new Shader { Code = UnbakedFallbackOverlayCode(VmapBlend.Alpha) },
    };

    /// <summary>Build the GDShader source for an unbaked-fallback overlay pass.</summary>
    public static string UnbakedFallbackOverlayCode(VmapBlend blend) => blend switch
    {
        VmapBlend.Add =>
            UnbakedFallbackHeader
            + "render_mode cull_back, depth_draw_never, blend_add, ambient_light_disabled;\n"
            + UnbakedFallbackBody
            + "}\n",
        VmapBlend.Multiply =>
            UnbakedFallbackHeader
            + "render_mode cull_back, depth_draw_never, blend_mul, unshaded;\n"
            + @"
uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
uniform vec3 albedo_tint = vec3(1.0);
uniform vec2 uv_scale = vec2(1.0, 1.0);
uniform float alpha_cutoff = 0.0;
uniform float ambient_floor = 0.85;

void fragment() {
    vec4 t = texture(albedo_tex, UV * uv_scale);
    if (alpha_cutoff > 0.0 && t.a < alpha_cutoff) {
        discard;
    }
    ALBEDO = t.rgb * albedo_tint;
    ALPHA = 1.0;
}
",
        _ =>
            UnbakedFallbackHeader
            + "render_mode cull_back, depth_draw_never, blend_mix, ambient_light_disabled;\n"
            + UnbakedFallbackBody
            + "    ALPHA = t.a;\n"
            + "}\n",
    };

    private const string UnbakedFallbackHeader = @"// Vortex Arena .vmap readable unbaked ambient fallback (L1-A). Generated in C#.
shader_type spatial;
";

    private const string UnbakedFallbackBody = OriginalLightFunctions + @"
uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
uniform vec3 albedo_tint = vec3(1.0);
uniform vec2 uv_scale = vec2(1.0, 1.0);
uniform float alpha_cutoff = 0.0;
uniform float ambient_floor = 0.85;

uniform sampler2D glow_tex : source_color, hint_default_black;
uniform float glow_energy = 0.0;

uniform sampler2D normal_tex : hint_normal;
uniform float normal_strength = 0.0;

varying vec3 v_world_normal;

void vertex() {
    v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
}

void fragment() {
    vec4 t = texture(albedo_tex, UV * uv_scale);
    if (alpha_cutoff > 0.0 && t.a < alpha_cutoff) {
        discard;
    }

    vec3 base = t.rgb * albedo_tint;
    ROUGHNESS = 0.9;
    METALLIC = 0.0;

    if (normal_strength > 0.0) {
        NORMAL_MAP = texture(normal_tex, UV * uv_scale).rgb;
        NORMAL_MAP_DEPTH = normal_strength;
    }

    vec3 wn = normalize(v_world_normal);
    float hemi = mix(0.76, 1.05, clamp(wn.y * 0.5 + 0.5, 0.0, 1.0));
    float key_fill = 0.86 + 0.18 * clamp(dot(wn, normalize(vec3(0.42, 0.78, 0.46))), -1.0, 1.0);
    vec3 glow = glow_energy > 0.0 ? texture(glow_tex, UV * uv_scale).rgb * glow_energy : vec3(0.0);
    EMISSION = original_light(base, vec3(clamp(ambient_floor, 0.0, 1.5) * hemi * key_fill), glow);
    ALBEDO = base;
";

    public const string UnbakedFallbackCode =
        UnbakedFallbackHeader
        + "render_mode cull_back, depth_draw_opaque, ambient_light_disabled;\n"
        + UnbakedFallbackBody
        + "}\n";

    public const string UnbakedFallbackMaskedCode =
        UnbakedFallbackHeader
        + "render_mode cull_disabled, depth_draw_opaque, ambient_light_disabled;\n"
        + UnbakedFallbackBody
        + "}\n";
}
