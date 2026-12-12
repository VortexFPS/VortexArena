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
    private static Shader? _overlayMix;
    private static Shader? _overlayAdd;
    private static Shader? _overlayMul;
    private static Shader? _atlasShader;
    private static Shader? _atlasOverlayMix;
    private static Shader? _atlasOverlayAdd;
    private static Shader? _atlasOverlayMul;
    private static Shader? _unbakedFallbackShader;
    private static Shader? _unbakedFallbackOverlayMix;
    private static Shader? _unbakedFallbackOverlayAdd;
    private static Shader? _unbakedFallbackOverlayMul;

    public static Shader Instance => _shader ??= new Shader { Code = Code };

    /// <summary>
    /// Cached lightmap-atlas spatial shader (backlog P3): samples precomputed RGBA8 <c>lightmap_tex</c> and
    /// optional <c>deluxemap_tex</c> via <c>UV2</c> with smooth bilinear luxel filtering instead of vertex
    /// <c>COLOR</c>/<c>CUSTOM0</c>.
    /// </summary>
    public static Shader LightmapAtlasInstance => _atlasShader ??= new Shader { Code = LightmapAtlasCode };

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

    private const string ShaderBody = @"
uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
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
    if (alpha_cutoff > 0.0 && t.a < alpha_cutoff) {
        discard;
    }

    vec3 base = t.rgb * albedo_tint;

    // ALBEDO feeds the real-time lights (the sun): its shadows and direction stay live and correct.
    ALBEDO = base;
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
    EMISSION = base * (baked + vec3(editor_bake_ambient))
        + texture(glow_tex, UV * uv_scale).rgb * glow_energy;
";

    public const string Code =
        ShaderHeader
        + "render_mode cull_back, depth_draw_opaque, ambient_light_disabled;\n"
        + ShaderBody
        + "}\n";

    private const string AtlasShaderHeader = @"// Vortex Arena editor world (baked lightmap atlas + deluxemap via UV2). Generated in C#.
shader_type spatial;
// ambient_light_disabled: the baked lightmap atlas already accounts for direct + indirect bounce lighting.
";

    private const string AtlasShaderBody = @"
uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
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
    if (alpha_cutoff > 0.0 && t.a < alpha_cutoff) {
        discard;
    }

    vec3 base = t.rgb * albedo_tint;
    ALBEDO = base;
    ROUGHNESS = 0.9;
    METALLIC = 0.0;

    vec3 stored = max(texture(lightmap_tex, UV2).rgb, vec3(0.0));
    float decode_range = atlas_encode_range > 0.0 ? atlas_encode_range : editor_bake_range;
    vec3 baked = pow(stored * stored * decode_range, vec3(editor_bake_gamma)) * editor_bake_scale;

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

    EMISSION = base * (baked + vec3(editor_bake_ambient))
        + texture(glow_tex, UV * uv_scale).rgb * glow_energy;
";

    public const string LightmapAtlasCode =
        AtlasShaderHeader
        + "render_mode cull_back, depth_draw_opaque, ambient_light_disabled;\n"
        + AtlasShaderBody
        + "}\n";

    /// <summary>
    /// Cached readable ambient/hemisphere fallback shader for unbaked <c>.vmap</c> worlds booted in normal
    /// gametypes when no P3 <c>"lightmaps"</c> blob is present in <c>baked.vcache</c> (L1-A).
    /// Keeps real-time lights active on <c>ALBEDO</c> while contributing a hemisphere- and soft-key-modulated
    /// floor into <c>EMISSION</c> so enclosed indoor rooms are never pitch-black and corners retain clear 3D depth.
    /// </summary>
    public static Shader UnbakedFallbackInstance => _unbakedFallbackShader ??= new Shader { Code = UnbakedFallbackCode };

    /// <summary>Cached overlay shader matching <see cref="UnbakedFallbackInstance"/> for unweighted face layers.</summary>
    public static Shader UnbakedFallbackOverlayInstance(VmapBlend blend) => blend switch
    {
        VmapBlend.Add => _unbakedFallbackOverlayAdd ??= new Shader { Code = UnbakedFallbackOverlayCode(VmapBlend.Add) },
        VmapBlend.Multiply => _unbakedFallbackOverlayMul ??= new Shader { Code = UnbakedFallbackOverlayCode(VmapBlend.Multiply) },
        _ => _unbakedFallbackOverlayMix ??= new Shader { Code = UnbakedFallbackOverlayCode(VmapBlend.Alpha) },
    };

    public static string UnbakedFallbackOverlayCode(VmapBlend blend) => blend switch
    {
        VmapBlend.Add =>
            UnbakedFallbackHeader
            + "render_mode cull_back, depth_draw_never, blend_add;\n"
            + UnbakedFallbackBody
            + "}\n",
        VmapBlend.Multiply =>
            UnbakedFallbackHeader
            + "render_mode cull_back, depth_draw_never, blend_mul;\n"
            + UnbakedFallbackBody
            + "}\n",
        _ =>
            UnbakedFallbackHeader
            + "render_mode cull_back, depth_draw_never, blend_mix;\n"
            + UnbakedFallbackBody
            + "    ALPHA = t.a;\n"
            + "}\n",
    };

    private const string UnbakedFallbackHeader = @"// Vortex Arena .vmap readable unbaked ambient fallback (L1-A). Generated in C#.
shader_type spatial;
";

    private const string UnbakedFallbackBody = @"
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
    ALBEDO = base;
    ROUGHNESS = 0.9;
    METALLIC = 0.0;

    if (normal_strength > 0.0) {
        NORMAL_MAP = texture(normal_tex, UV * uv_scale).rgb;
        NORMAL_MAP_DEPTH = normal_strength;
    }

    vec3 wn = normalize(v_world_normal);
    float hemi = mix(0.76, 1.05, clamp(wn.y * 0.5 + 0.5, 0.0, 1.0));
    float key_fill = 0.86 + 0.18 * clamp(dot(wn, normalize(vec3(0.42, 0.78, 0.46))), -1.0, 1.0);
    vec3 fallback_light = base * clamp(ambient_floor, 0.0, 1.5) * hemi * key_fill;
    vec3 glow = glow_energy > 0.0 ? texture(glow_tex, UV * uv_scale).rgb * glow_energy : vec3(0.0);
    EMISSION = fallback_light + glow;
";

    public const string UnbakedFallbackCode =
        UnbakedFallbackHeader
        + "render_mode cull_back, depth_draw_opaque;\n"
        + UnbakedFallbackBody
        + "}\n";
}
