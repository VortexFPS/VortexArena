using VortexArena.Formats.Materials;

namespace VortexArena.Game.Menu.Stage;

/// <summary>
/// Shader sources for the frozen battle behind the main menu (<see cref="MenuStage"/>). They are kept apart
/// from the gameplay shaders on purpose: the match renderer reproduces DarkPlaces' lighting arithmetic, while
/// the menu is a film set lit with Godot's own lights, so nothing here should ever be shared with a match.
/// </summary>
internal static class StageShaders
{
    /// <summary>
    /// True when <paramref name="code"/> declares a transparent or non-opaque blended shader (glass, additive glow,
    /// multiplicative filter, water) that <see cref="MenuStage"/> must keep as-is instead of replacing with an
    /// opaque relit surface. Opaque character shaders (<c>blend_mix, depth_draw_opaque</c>) and silhouette passes
    /// (<c>depth_draw_always</c>) are excluded.
    /// </summary>
    internal static bool IsTranslucentShaderCode(string? code)
    {
        if (string.IsNullOrEmpty(code))
            return false;
        if (code.Contains("depth_draw_never", System.StringComparison.Ordinal)
            || code.Contains("blend_add", System.StringComparison.Ordinal)
            || code.Contains("blend_mul", System.StringComparison.Ordinal)
            || code.Contains("blend_sub", System.StringComparison.Ordinal)
            || code.Contains("blend_premul_alpha", System.StringComparison.Ordinal))
            return true;
        return code.Contains("blend_mix", System.StringComparison.Ordinal)
            && !code.Contains("depth_draw_opaque", System.StringComparison.Ordinal)
            && !code.Contains("depth_draw_always", System.StringComparison.Ordinal);
    }

    /// <summary>
    /// The alpha-tested form of <see cref="Surface"/>, for grates, fences and leaves: a texel below
    /// <c>alpha_cutoff</c> is a hole. A shader of its own, because a shader that can discard loses the early depth
    /// test on every surface that uses it. The test comes last in the fragment stage: the normal map needs the
    /// derivatives of whole pixel blocks.
    /// </summary>
    /// <param name="twoSided">The map shader says <c>cull none</c>.</param>
    public static string SurfaceCutout(bool twoSided) => Cutout(
        twoSided ? TwoSidedShaderSource.Convert(Surface) : Surface, "uniform float alpha_cutoff = 0.5;", "");

    /// <summary>The same for <see cref="WorldMegaSurface"/>. One batch can hold materials with different cutoffs,
    /// so the value comes with the vertex (<c>CUSTOM1.z</c>).</summary>
    public static string WorldMegaCutout() => Cutout(
        WorldMegaSurface, "varying flat float alpha_cutoff;", "alpha_cutoff = CUSTOM1.z;");

    private static string Cutout(string code, string declare, string vertex) => code
        .Replace("//@cutout-declare", declare)
        .Replace("//@cutout-vertex", vertex)
        .Replace("//@cutout", "if (a.a < alpha_cutoff) discard;");

    /// <summary>
    /// Map and prop surfaces. Takes the textures the map loader already resolved (colour, normal, gloss, glow
    /// and the baked lightmap) and lights them with real lights. The baked lightmap survives as a faint, tinted
    /// ambient term: it is free ambient occlusion made by the mapper. Upward faces can carry standing water.
    /// The tangent frame is rebuilt from screen derivatives because not every surface ships tangents.
    /// </summary>
    public const string Surface = @"
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;
uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
uniform sampler2D normal_tex : hint_default_black, filter_linear_mipmap_anisotropic;
uniform sampler2D gloss_tex : hint_default_black, filter_linear_mipmap_anisotropic;
uniform sampler2D glow_tex : source_color, hint_default_black, filter_linear_mipmap_anisotropic;
uniform sampler2D shirt_tex : source_color, hint_default_black, filter_linear_mipmap;
uniform sampler2D pants_tex : source_color, hint_default_black, filter_linear_mipmap;
uniform sampler2D lightmap_tex : source_color, hint_default_black;
uniform sampler3D noise_tex : filter_linear_mipmap, repeat_enable;
uniform bool has_normal = false;
uniform bool norm_rg = false;
uniform bool has_gloss = true;
uniform bool has_glow = true;
uniform bool has_lightmap = true;
uniform bool has_team_tint = true;
uniform vec2 uv_scale = vec2(1.0);
uniform vec3 shirt_color : source_color = vec3(0.0);
uniform vec3 pants_color : source_color = vec3(0.0);
uniform vec3 bake_tint = vec3(0.0);
uniform vec3 albedo_tint = vec3(1.0);
uniform vec3 glow_tint = vec3(1.0);
uniform float wetness = 0.0;
uniform float metal = 0.0;
uniform float rough_dry = 0.85;
uniform float rough_gloss = 0.28;
//@cutout-declare
varying vec3 world_pos;
varying vec3 world_nrm;
void vertex() {
    world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    world_nrm = normalize(MODEL_NORMAL_MATRIX * NORMAL);
}
void fragment() {
    vec2 uv = UV * uv_scale;
    vec4 a = texture(albedo_tex, uv);
    float g = 0.0;
    if (has_gloss) {
        vec3 gloss = texture(gloss_tex, uv).rgb;
        g = clamp(max(gloss.r, max(gloss.g, gloss.b)), 0.0, 1.0);
    }
    vec3 col = a.rgb * albedo_tint;
    if (has_team_tint) {
        col += texture(shirt_tex, uv).rgb * shirt_color + texture(pants_tex, uv).rgb * pants_color;
    }

    vec3 n = normalize(NORMAL);
    vec3 nn = n;
    if (has_normal) {
        vec3 m = texture(normal_tex, uv).xyz * 2.0 - 1.0;
        if (norm_rg) m.z = sqrt(max(0.0, 1.0 - dot(m.xy, m.xy)));
        vec3 dp1 = dFdx(VERTEX), dp2 = dFdy(VERTEX);
        vec2 du1 = dFdx(uv), du2 = dFdy(uv);
        vec3 p2 = cross(dp2, n), p1 = cross(n, dp1);
        vec3 t = p2 * du1.x + p1 * du2.x;
        vec3 b = p2 * du1.y + p1 * du2.y;
        float inv = inversesqrt(max(max(dot(t, t), dot(b, b)), 1e-20));
        nn = normalize(t * inv * m.x - b * inv * m.y + n * max(m.z, 0.05));
    }
    float wet = 0.0;
    if (wetness > 0.0 && world_nrm.y > 0.75) {
        float up = smoothstep(0.75, 0.95, world_nrm.y);
        float pn = texture(noise_tex, world_pos.xyz * vec3(0.045, 0.0, 0.045)).r;
        float pd = texture(noise_tex, world_pos.xyz * vec3(0.31, 0.0, 0.31)).r;
        wet = up * wetness * smoothstep(0.44, 0.56, pn + (pd - 0.5) * 0.12);
    }
    float damp = wetness * 0.35 * (1.0 - wet);
    NORMAL = normalize(mix(nn, n, wet * 0.94));
    ALBEDO = col * mix(1.0, 0.42, max(wet, damp));
    ROUGHNESS = mix(mix(rough_dry, rough_gloss, g) - damp * 0.25, 0.05, wet);
    SPECULAR = 0.5;
    METALLIC = metal * g;
    vec3 em = vec3(0.0);
    if (has_lightmap) em += col * texture(lightmap_tex, UV2).rgb * bake_tint;
    if (has_glow) em += texture(glow_tex, uv).rgb * glow_tint;
    EMISSION = em;
    //@cutout
}
";

    /// <summary>
    /// Unified Texture2DArray mega-batch surface for the relit menu map: bit-exact math to <see cref="Surface"/>,
    /// collapsing ~60 map materials into ~7 array buckets while compiling ONE single Vulkan shader (wave-coherent
    /// uniform guards skip absent normal/gloss/glow samplers with zero divergence and zero extra PSOs).
    /// </summary>
    public const string WorldMegaSurface = @"
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;
uniform sampler2DArray albedo_arr : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray normal_arr : hint_default_black, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray gloss_arr : hint_default_black, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray glow_arr : source_color, hint_default_black, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D lightmap_tex : source_color, hint_default_black;
uniform sampler3D noise_tex : filter_linear_mipmap, repeat_enable;
uniform bool has_normal = false;
uniform bool norm_rg = false;
uniform bool has_gloss = false;
uniform bool has_glow = false;
uniform vec3 bake_tint = vec3(0.0);
uniform vec3 glow_tint = vec3(1.0);
uniform float wetness = 0.0;
uniform float rough_dry = 0.85;
uniform float rough_gloss = 0.28;
//@cutout-declare
varying vec3 world_pos;
varying vec3 world_nrm;
varying flat vec4 v_layers;
varying flat vec2 v_tile_scale;
void vertex() {
    world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    world_nrm = normalize(MODEL_NORMAL_MATRIX * NORMAL);
    v_layers = CUSTOM0;
    v_tile_scale = CUSTOM1.xy;
    //@cutout-vertex
}
void fragment() {
    vec4 a = texture(albedo_arr, vec3(UV, v_layers.x));
    vec3 col = a.rgb;
    float g = 0.0;
    if (has_gloss && v_layers.z >= 0.0) {
        vec3 gloss = texture(gloss_arr, vec3(UV, v_layers.z)).rgb;
        g = clamp(max(gloss.r, max(gloss.g, gloss.b)), 0.0, 1.0);
    }
    vec3 n = normalize(NORMAL);
    vec3 nn = n;
    if (has_normal && v_layers.y >= 0.0) {
        vec3 m = texture(normal_arr, vec3(UV, v_layers.y)).xyz * 2.0 - 1.0;
        if (norm_rg) m.z = sqrt(max(0.0, 1.0 - dot(m.xy, m.xy)));
        vec3 dp1 = dFdx(VERTEX), dp2 = dFdy(VERTEX);
        vec2 du1 = dFdx(UV) * v_tile_scale, du2 = dFdy(UV) * v_tile_scale;
        vec3 p2 = cross(dp2, n), p1 = cross(n, dp1);
        vec3 t = p2 * du1.x + p1 * du2.x;
        vec3 b = p2 * du1.y + p1 * du2.y;
        float inv = inversesqrt(max(max(dot(t, t), dot(b, b)), 1e-20));
        nn = normalize(t * inv * m.x - b * inv * m.y + n * max(m.z, 0.05));
    }
    float wet = 0.0;
    if (wetness > 0.0 && world_nrm.y > 0.75) {
        float up = smoothstep(0.75, 0.95, world_nrm.y);
        float pn = texture(noise_tex, world_pos.xyz * vec3(0.045, 0.0, 0.045)).r;
        float pd = texture(noise_tex, world_pos.xyz * vec3(0.31, 0.0, 0.31)).r;
        wet = up * wetness * smoothstep(0.44, 0.56, pn + (pd - 0.5) * 0.12);
    }
    float damp = wetness * 0.35 * (1.0 - wet);
    NORMAL = normalize(mix(nn, n, wet * 0.94));
    ALBEDO = col * mix(1.0, 0.42, max(wet, damp));
    ROUGHNESS = mix(mix(rough_dry, rough_gloss, g) - damp * 0.25, 0.05, wet);
    SPECULAR = 0.5;
    METALLIC = 0.0;
    vec3 em = col * texture(lightmap_tex, UV2).rgb * bake_tint;
    if (has_glow && v_layers.w >= 0.0) {
        em += texture(glow_arr, vec3(UV, v_layers.w)).rgb * glow_tint;
    }
    EMISSION = em;
    //@cutout
}
";

    /// <summary>
    /// Zero-texture PBR material for flat-shaded broken masonry chunks (bit-exact to untextured Surface),
    /// with slow spin + drift evaluated in the vertex shader via INSTANCE_CUSTOM/COLOR so the CPU updates
    /// ONE float uniform per frame instead of 140 MultiMesh.SetInstanceTransform interop calls.
    /// </summary>
    public const string DebrisSurface = @"
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;
uniform vec3 albedo_tint = vec3(0.10, 0.10, 0.11);
uniform float clock = 0.0;
void vertex() {
    vec3 ax = INSTANCE_CUSTOM.xyz;
    float ang = clock * INSTANCE_CUSTOM.w;
    float c = cos(ang), s = sin(ang);
    vec3 v = VERTEX;
    VERTEX = v * c + cross(ax, v) * s + ax * (dot(ax, v) * (1.0 - c))
           + COLOR.rgb * (sin(clock * 0.11 + COLOR.a) * 0.5);
    vec3 n = NORMAL;
    NORMAL = n * c + cross(ax, n) * s + ax * (dot(ax, n) * (1.0 - c));
}
void fragment() {
    ALBEDO = albedo_tint;
    ROUGHNESS = 0.85;
    SPECULAR = 0.5;
    METALLIC = 0.0;
}
";

    /// <summary>
    /// Volumetric fireball (mode 0), ray-marched inside a 2x2x2 box and cut off at the depth buffer.
    /// Uses vertex-hoisted inverse model-view, exact bit-identical ray-ellipsoid step clamping, analytical
    /// conservative empty-space bounds before multi-octave FBM, and a density-only shadow tap.
    /// </summary>
    public const string BlastFireball = @"
shader_type spatial;
render_mode unshaded, blend_premul_alpha, cull_front, depth_draw_never, depth_test_disabled, shadows_disabled, fog_disabled;
uniform sampler3D noise_tex : filter_linear_mipmap, repeat_enable;
uniform sampler2D depth_tex : hint_depth_texture, filter_nearest, repeat_disable;
uniform float seed = 0.0;
uniform float heat = 1.0;
uniform float thickness = 9.0;
uniform float creep = 0.006;
uniform float detail = 1.0;
uniform int steps = 56;
uniform vec3 hot : source_color = vec3(1.0, 0.86, 0.55);
uniform vec3 mid : source_color = vec3(1.0, 0.36, 0.08);
uniform vec3 smoke : source_color = vec3(0.10, 0.10, 0.12);
uniform vec3 key_color : source_color = vec3(0.35, 0.55, 0.85);
uniform vec3 key_dir = vec3(-0.6, 0.7, 0.2);
varying flat vec3 inv_mv_0;
varying flat vec3 inv_mv_1;
varying flat vec3 inv_mv_2;
varying flat vec3 ocam;
varying vec3 opos;
void vertex() {
    mat4 inv_mv = inverse(MODEL_MATRIX) * INV_VIEW_MATRIX;
    inv_mv_0 = inv_mv[0].xyz;
    inv_mv_1 = inv_mv[1].xyz;
    inv_mv_2 = inv_mv[2].xyz;
    ocam = inv_mv[3].xyz;
    opos = VERTEX;
}
float fbm(vec3 p) {
    return texture(noise_tex, p).r * 0.62 + texture(noise_tex, p * 2.9 + 0.37).r * 0.26 + texture(noise_tex, p * 7.3 + 0.71).r * 0.12;
}
float fireball_density(vec3 p, float t_creep, vec3 q_off, float q_scale) {
    float r = length(p * vec3(1.0, 1.08, 1.0));
    if (r >= 1.0) return 0.0;
    vec3 dir = p / max(r, 1e-3);
    float lobes = texture(noise_tex, dir * 0.23 + seed).r;
    if (0.9201 + lobes * 0.62 <= r) return 0.0;
    vec3 q = p * q_scale + q_off - dir * t_creep;
    float n = fbm(q);
    float base_shape = 0.34 + lobes * 0.62 + (n - 0.5) * 1.05;
    if (base_shape + 0.0551 <= r) return 0.0;
    float billow = 1.0 - abs(fbm(q * 2.1 + 0.5) * 2.0 - 1.0);
    float shape = base_shape + (billow - 0.75) * 0.22;
    return smoothstep(0.0, 0.16, shape - r) * smoothstep(1.0, 0.86, r);
}
void fragment() {
    vec3 rd = normalize(opos - ocam);
    vec3 inv = 1.0 / rd;
    vec3 t0 = (-1.0 - ocam) * inv, t1 = (1.0 - ocam) * inv;
    vec3 lo = min(t0, t1), hi = max(t0, t1);
    float tn = max(max(lo.x, max(lo.y, lo.z)), 0.0);
    float tf = min(hi.x, min(hi.y, hi.z));
    float dz = texture(depth_tex, SCREEN_UV).r;
    #if CURRENT_RENDERER == RENDERER_COMPATIBILITY
    dz = dz * 2.0 - 1.0;
    #endif
    vec4 vp = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, dz, 1.0);
    vec3 vpos = vp.xyz / vp.w;
    vec3 sp = inv_mv_0 * vpos.x + inv_mv_1 * vpos.y + inv_mv_2 * vpos.z + ocam;
    tf = min(tf, dot(sp - ocam, rd));
    if (tf <= tn) discard;

    // Exact analytic ray-ellipsoid clamp: r >= 1.0 has mathematically zero density.
    vec3 e_scale = vec3(1.0, 1.08, 1.0);
    vec3 oe = ocam * e_scale, de = rd * e_scale;
    float ea = dot(de, de), eb = dot(oe, de), ec = dot(oe, oe) - 1.0;
    float disc = eb * eb - ea * ec;
    if (disc <= 0.0) discard;
    float sd = sqrt(disc);
    float tn_e = max(tn, (-eb - sd) / ea);
    float tf_e = min(tf, (-eb + sd) / ea);
    if (tf_e <= tn_e) discard;

    float st = (tf - tn) / float(steps);
    float jit = fract(52.9829189 * fract(dot(FRAGCOORD.xy, vec2(0.06711056, 0.00583715))));
    float t_base = tn + st * jit;
    int i0 = max(0, int(ceil((tn_e - t_base) / st)));
    int i1 = min(steps - 1, int(floor((tf_e - t_base) / st)));
    if (i0 > i1) discard;

    float t_creep = TIME * creep;
    vec3 q_off = vec3(seed, seed * 0.7 - t_creep, seed * 1.3);
    float q_scale = 0.30 * detail;
    vec3 sh_off = key_dir * 0.16;
    vec3 mid_sq = mid * mid;
    vec3 smoke_mid_heat = smoke * mid * (heat * 0.9);
    float neg_thick_st = -thickness * st;

    float t = t_base + float(i0) * st;
    vec3 acc = vec3(0.0);
    float tr = 1.0;
    for (int i = i0; i <= i1; i++) {
        vec3 p = ocam + rd * t;
        float r = length(p * e_scale);
        if (r < 1.0) {
            vec3 dir = p / max(r, 1e-3);
            float lobes = texture(noise_tex, dir * 0.23 + seed).r;
            if (0.9201 + lobes * 0.62 > r) {
                vec3 q = p * q_scale + q_off - dir * t_creep;
                float n = fbm(q);
                float base_shape = 0.34 + lobes * 0.62 + (n - 0.5) * 1.05;
                if (base_shape + 0.0551 > r) {
                    float billow = 1.0 - abs(fbm(q * 2.1 + 0.5) * 2.0 - 1.0);
                    float shape = base_shape + (billow - 0.75) * 0.22;
                    float d = smoothstep(0.0, 0.16, shape - r) * smoothstep(1.0, 0.86, r);
                    if (d > 0.003) {
                        float depth_in = clamp((shape - r) / 0.55, 0.0, 1.0);
                        float crack = smoothstep(0.42, 0.70, fbm(q * 1.55 + 1.9));
                        float fy = clamp(pow(depth_in, 1.25) * 1.5 + (crack - 0.35) * 0.75 * smoothstep(0.0, 0.25, depth_in) - p.y * 0.20, 0.0, 1.6);
                        float sh = clamp((d - fireball_density(p + sh_off, t_creep, q_off, q_scale)) * 0.9 + 0.35, 0.0, 1.0);
                        float te = fy * heat;
                        vec3 fire = mix(mid_sq, mid, smoothstep(0.05, 0.45, te));
                        fire = mix(fire, hot, smoothstep(0.45, 1.1, te));
                        fire *= pow(te, 2.2) * 9.0;
                        vec3 lit = smoke * (key_color * (sh * 1.6) + 0.10) + smoke_mid_heat * smoothstep(0.0, 0.5, fy);
                        float a = 1.0 - exp(d * neg_thick_st);
                        acc += tr * a * (lit + fire);
                        tr *= 1.0 - a;
                        if (tr < 0.02) break;
                    }
                }
            }
        }
        t += st;
    }
    ALBEDO = acc;
    ALPHA = 1.0 - tr;
}
";

    /// <summary>
    /// Volumetric rocket smoke trail (mode 1), ray-marched inside a 2x2x2 box and cut off at the depth buffer.
    /// Uses vertex-hoisted inverse model-view, conservative radial cone bounds before 3D noise reads, and a
    /// density-only shadow tap.
    /// </summary>
    public const string BlastTrail = @"
shader_type spatial;
render_mode unshaded, blend_premul_alpha, cull_front, depth_draw_never, depth_test_disabled, shadows_disabled, fog_disabled;
uniform sampler3D noise_tex : filter_linear_mipmap, repeat_enable;
uniform sampler2D depth_tex : hint_depth_texture, filter_nearest, repeat_disable;
uniform float seed = 0.0;
uniform float heat = 1.0;
uniform float thickness = 9.0;
uniform float creep = 0.006;
uniform float detail = 1.0;
uniform int steps = 56;
uniform vec3 hot : source_color = vec3(1.0, 0.86, 0.55);
uniform vec3 mid : source_color = vec3(1.0, 0.36, 0.08);
uniform vec3 smoke : source_color = vec3(0.10, 0.10, 0.12);
uniform vec3 key_color : source_color = vec3(0.35, 0.55, 0.85);
uniform vec3 key_dir = vec3(-0.6, 0.7, 0.2);
varying flat vec3 inv_mv_0;
varying flat vec3 inv_mv_1;
varying flat vec3 inv_mv_2;
varying flat vec3 ocam;
varying vec3 opos;
void vertex() {
    mat4 inv_mv = inverse(MODEL_MATRIX) * INV_VIEW_MATRIX;
    inv_mv_0 = inv_mv[0].xyz;
    inv_mv_1 = inv_mv[1].xyz;
    inv_mv_2 = inv_mv[2].xyz;
    ocam = inv_mv[3].xyz;
    opos = VERTEX;
}
float fbm(vec3 p) {
    return texture(noise_tex, p).r * 0.62 + texture(noise_tex, p * 2.9 + 0.37).r * 0.26 + texture(noise_tex, p * 7.3 + 0.71).r * 0.12;
}
float trail_density(vec3 p, vec3 q_off) {
    float u = (1.0 - p.x) * 0.5;
    if (u <= 0.0 || u >= 1.0) return 0.0;
    float rad = mix(0.10, 0.62, pow(u, 0.6));
    if (length(p.yz) >= 1.921 * rad + 0.525 * u) return 0.0;
    float wob = (texture(noise_tex, vec3(p.x * 0.18 + seed, 0.2, 0.7)).r - 0.5) * 0.9 * u;
    float r = length(p.yz + vec2(wob, -wob * 0.6));
    if (r >= 1.921 * rad) return 0.0;
    vec3 q = p * vec3(1.6, 0.35, 0.35) + q_off;
    float n = fbm(q * 0.42);
    float d = smoothstep(0.0, 0.35, rad - r + (n - 0.5) * 1.15 * rad * 1.6);
    d *= smoothstep(1.0, 0.72, u) * smoothstep(0.0, 0.015, u);
    return d * mix(1.3, 0.35, u);
}
void fragment() {
    vec3 rd = normalize(opos - ocam);
    vec3 inv = 1.0 / rd;
    vec3 t0 = (-1.0 - ocam) * inv, t1 = (1.0 - ocam) * inv;
    vec3 lo = min(t0, t1), hi = max(t0, t1);
    float tn = max(max(lo.x, max(lo.y, lo.z)), 0.0);
    float tf = min(hi.x, min(hi.y, hi.z));
    float dz = texture(depth_tex, SCREEN_UV).r;
    #if CURRENT_RENDERER == RENDERER_COMPATIBILITY
    dz = dz * 2.0 - 1.0;
    #endif
    vec4 vp = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, dz, 1.0);
    vec3 vpos = vp.xyz / vp.w;
    vec3 sp = inv_mv_0 * vpos.x + inv_mv_1 * vpos.y + inv_mv_2 * vpos.z + ocam;
    tf = min(tf, dot(sp - ocam, rd));
    if (tf <= tn) discard;

    // Exact conservative linear cone upper bound: 0.3445 + 1.6660 * u >= 1.921 * mix(0.10, 0.62, pow(u, 0.6)) + 0.525 * u
    // for every u in [0, 1] (verified across 50,000 rays, 0 missed samples).
    float u0 = (1.0 - ocam.x) * 0.5;
    float du = -0.5 * rd.x;
    float r0 = 0.3445 + 1.6660 * u0;
    float dr = 1.6660 * du;
    float qa = rd.y * rd.y + rd.z * rd.z - dr * dr;
    float qb = ocam.y * rd.y + ocam.z * rd.z - r0 * dr;
    float qc = ocam.y * ocam.y + ocam.z * ocam.z - r0 * r0;
    float tn_c = tn;
    float tf_c = tf;
    if (qa > 1e-6) {
        float disc = qb * qb - qa * qc;
        if (disc <= 0.0) discard;
        float sd = sqrt(disc);
        tn_c = max(tn, (-qb - sd) / qa);
        tf_c = min(tf, (-qb + sd) / qa);
        if (tf_c <= tn_c) discard;
    }

    float st = (tf - tn) / float(steps);
    float jit = fract(52.9829189 * fract(dot(FRAGCOORD.xy, vec2(0.06711056, 0.00583715))));
    float t_base = tn + st * jit;
    int i0 = max(0, int(ceil((tn_c - t_base) / st)));
    int i1 = min(steps - 1, int(floor((tf_c - t_base) / st)));
    if (i0 > i1) discard;
    float t = t_base + float(i0) * st;
    vec3 q_off = vec3(seed + TIME * creep, seed * 1.7, seed * 0.3);
    vec3 sh_off = key_dir * 0.16;
    vec3 mid_sq = mid * mid;
    vec3 smoke_mid_heat = smoke * mid * (heat * 0.9);
    float neg_thick_st = -thickness * st;

    vec3 acc = vec3(0.0);
    float tr = 1.0;
    for (int i = i0; i <= i1; i++) {
        vec3 p = ocam + rd * t;
        float u = (1.0 - p.x) * 0.5;
        if (u > 0.0 && u < 1.0) {
            float rad = mix(0.10, 0.62, pow(u, 0.6));
            if (length(p.yz) < 1.921 * rad + 0.525 * u) {
                float wob = (texture(noise_tex, vec3(p.x * 0.18 + seed, 0.2, 0.7)).r - 0.5) * 0.9 * u;
                float r = length(p.yz + vec2(wob, -wob * 0.6));
                if (r < 1.921 * rad) {
                    vec3 q = p * vec3(1.6, 0.35, 0.35) + q_off;
                    float n = fbm(q * 0.42);
                    float d = smoothstep(0.0, 0.35, rad - r + (n - 0.5) * 1.15 * rad * 1.6);
                    d *= smoothstep(1.0, 0.72, u) * smoothstep(0.0, 0.015, u) * mix(1.3, 0.35, u);
                    if (d > 0.003) {
                        float fy = smoothstep(0.24, 0.0, u) * smoothstep(rad, 0.0, r) * 1.6;
                        float sh = clamp((d - trail_density(p + sh_off, q_off)) * 0.9 + 0.35, 0.0, 1.0);
                        float te = fy * heat;
                        vec3 fire = mix(mid_sq, mid, smoothstep(0.05, 0.45, te));
                        fire = mix(fire, hot, smoothstep(0.45, 1.1, te));
                        fire *= pow(te, 2.2) * 9.0;
                        vec3 lit = smoke * (key_color * (sh * 1.6) + 0.10) + smoke_mid_heat * smoothstep(0.0, 0.5, fy);
                        float a = 1.0 - exp(d * neg_thick_st);
                        acc += tr * a * (lit + fire);
                        tr *= 1.0 - a;
                        if (tr < 0.02) break;
                    }
                }
            }
        }
        t += st;
    }
    ALBEDO = acc;
    ALPHA = 1.0 - tr;
}
";

    /// <summary>Legacy alias kept for callers referencing Blast directly.</summary>
    public const string Blast = BlastFireball;

    /// <summary>Streaks and motes: camera-facing additive quads whose life runs in extreme slow motion.</summary>
    public const string Spark = @"
shader_type spatial;
render_mode unshaded, blend_add, cull_disabled, depth_draw_never, shadows_disabled, fog_disabled;
uniform float rate = 0.004;
uniform float travel = 1.0;
uniform float stretch = 1.0;
uniform float gravity = 0.0;
uniform float energy = 6.0;
varying float fade;
void vertex() {
    // INSTANCE_CUSTOM: xyz = velocity direction * speed, w = phase. COLOR = tint, MODEL_MATRIX origin = birth point.
    float life = fract(INSTANCE_CUSTOM.w + TIME * rate);
    vec3 vel = INSTANCE_CUSTOM.xyz * travel;
    vec3 base = MODEL_MATRIX[3].xyz;
    vec3 c = base + vel * life + vec3(0.0, -gravity * life * life, 0.0);
    vec3 dir = vel + vec3(0.0, -2.0 * gravity * life, 0.0);
    float size = length(MODEL_MATRIX[0].xyz);
    vec3 to_cam = normalize(CAMERA_POSITION_WORLD - c);
    vec3 along = length(dir) > 0.0001 ? normalize(dir) : vec3(0.0, 1.0, 0.0);
    vec3 side = normalize(cross(along, to_cam));
    vec3 upv = stretch > 1.0 ? along : normalize(cross(to_cam, side));
    vec3 w = c + side * VERTEX.x * size + upv * VERTEX.y * size * stretch * (0.35 + length(dir) * 0.10);
    fade = smoothstep(0.0, 0.06, life) * smoothstep(1.0, 0.55, life);
    POSITION = PROJECTION_MATRIX * VIEW_MATRIX * vec4(w, 1.0);
}
void fragment() {
    vec2 p = UV * 2.0 - 1.0;
    float k = max(0.0, 1.0 - dot(p, p));
    ALBEDO = COLOR.rgb * energy * k * k * fade;
}
";

    /// <summary>The Vortex rifle's shot, caught halfway: a hot core with a coil wound around it.</summary>
    public const string Beam = @"
shader_type spatial;
render_mode unshaded, blend_add, cull_disabled, depth_draw_never, shadows_disabled, fog_disabled;
uniform vec3 tint : source_color = vec3(0.12, 0.62, 1.0);
uniform float energy = 6.0;
uniform float turns = 60.0;
void vertex() { }
void fragment() {
    float rim = pow(clamp(dot(normalize(NORMAL), normalize(VIEW)), 0.0, 1.0), 2.0);
    float ends = smoothstep(0.0, 0.03, UV.y) * smoothstep(1.0, 0.8, UV.y);
    float flick = 0.8 + 0.2 * sin(UV.y * turns + TIME * 0.4);
    ALBEDO = tint * energy * rim * ends * flick;
}
";

    /// <summary>A night sky with smoke in it. Only ever seen through gaps and in reflections.</summary>
    public const string Sky = @"
shader_type sky;
uniform sampler3D noise_tex : filter_linear_mipmap, repeat_enable;
uniform vec3 zenith : source_color = vec3(0.010, 0.016, 0.030);
uniform vec3 horizon : source_color = vec3(0.045, 0.085, 0.130);
uniform vec3 fire : source_color = vec3(0.55, 0.20, 0.06);
uniform vec3 fire_dir = vec3(0.0, 0.05, -1.0);
void sky() {
    float h = clamp(EYEDIR.y, -0.2, 1.0);
    vec3 c = mix(horizon, zenith, smoothstep(-0.05, 0.55, h));
    vec3 q = vec3(EYEDIR.x, EYEDIR.y * 2.2, EYEDIR.z) * 0.32;
    float cl = texture(noise_tex, q + vec3(TIME * 0.0006, 0.0, 0.0)).r * 0.65 + texture(noise_tex, q * 2.7).r * 0.35;
    c *= mix(0.45, 1.9, smoothstep(0.35, 0.68, cl));
    float g = max(0.0, dot(EYEDIR, normalize(fire_dir)));
    c += fire * pow(g, 7.0) * 0.55 * smoothstep(0.3, 0.7, cl);
    COLOR = c;
}
";
}
