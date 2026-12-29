using Godot;
using VortexArena.Formats.Materials;

namespace VortexArena.Game.Loaders;

/// <summary>
/// The lightmap-modulate spatial shader used by IBSP world geometry.
/// (It is no longer <c>unshaded</c>: the baked result is written to EMISSION and realtime lights add to it
/// through light(); the paragraph below describes the baked term.)
///
/// Quake 3 maps ship precomputed per-surface lightmaps and feed each face's lightmap UVs as a second UV
/// channel. Godot's <see cref="LightmapGI"/> cannot ingest these precomputed pages, so the BSP path bypasses
/// it: every world surface samples its albedo with the regular UV and multiplies by the lightmap sampled with
/// <c>UV2</c>. The result is rendered <c>unshaded</c> (the baked lightmap already contains all the lighting) so
/// realtime lights do not double-light the surface — matching Darkplaces' default lightmap path for parity
/// (dynamic relighting is intentionally lost; see asset-pipeline.md §"Lightmaps").
///
/// <para><b>Color space.</b> Xonotic exposes two modes (<c>vid_sRGB</c>/<c>mod_q3bsp_sRGBlightmaps</c>): the
/// "recommended" <c>sRGB-enable</c> path decodes diffuse + lightmap to linear and multiplies in linear space,
/// while the literal stock default (<c>sRGB-disable.cfg</c>) multiplies in gamma space and displays the product
/// directly. Godot always renders linear and re-encodes linear→sRGB on output, so this shader samples
/// albedo/lightmap <i>raw</i> (no <c>source_color</c>) and does the color management explicitly via the
/// <c>srgb_color</c> uniform: when set it decodes both inputs and lets Godot encode the linear product; when
/// clear it multiplies raw and pre-encodes the product with <c>srgb_to_linear</c> to cancel Godot's output
/// transform. <b>What is actually drawn since October 2026</b> is neither: the global
/// <c>world_gamma_space</c> (set by <c>NativeColour</c> for the native game and by a legacy session) selects
/// DarkPlaces' own arithmetic - the stored texel times the stored lightmap texel times two, written to a 3D
/// buffer that holds display values - which is what DarkPlaces shows with Xonotic's shipped configuration
/// (<c>vid_sRGB 0</c>: <c>sRGB-disable.cfg</c> is what <c>xonotic-client.cfg</c> executes). The per-material
/// <c>srgb_color</c> path is the earlier native look, reached with <c>r_darkplaces_colour 0</c>; an earlier
/// version of this comment said that look matched Xonotic's "sRGB-enable mode" - measured against
/// DarkPlaces it was 0.47 to 0.60 of its luminance and redder, whichever of Xonotic's two modes is meant
/// (planning/specs/legacy-compat.md sections 15 and 16).
/// Either way the x2 overbright matches DP's <c>render_lightmap_diffuse</c> (<c>gl_rmain.c</c>).</para>
///
/// <para><b>Deluxemaps.</b> On a deluxemapped map (q3map2 <c>-light -deluxe</c>) the lump also carries a
/// per-texel light-<i>direction</i> ("deluxe") page. We reproduce Darkplaces'
/// MODE_LIGHTDIRECTIONMAP_MODELSPACE combine (<c>shader_glsl.h</c> ~1605-1622, plus the SHADING combine
/// ~1657-1664): decode <c>lightnormal_modelspace = deluxe*2-1</c>, rotate it into the surface's tangent frame
/// via the per-surface basis (<c>dot(·, VectorS/T/R)</c>) and normalize, then apply both the angle-attenuation
/// undo <c>lightcolor *= 1/max(0.25, lightnormal.z)</c> AND the directional diffuse
/// <c>diffuse = possatdot(surfacenormal, lightnormal)</c>. With no per-surface normalmap the surface normal is
/// the flat tangentspace <c>(0,0,1)</c>, so the final color is <c>albedo * diffuse * lightcolor</c>. The tangent
/// frame is threaded through the BSP path: <see cref="VortexArena.Game.MapLoader"/> generates per-vertex tangents
/// for deluxemapped lightmap surfaces.</para>
///
/// <para><b>Vertex lighting.</b> A face with a negative lightmap index (q3map2 vertex-lit, e.g. <c>-3</c>) has no
/// lightmap page; DP renders it with the per-vertex RGB (MODE_VERTEXCOLOR). When <c>use_vertex_color</c> is set
/// the modulation comes from the interpolated mesh <c>COLOR</c> instead of the lightmap texture, sharing the same
/// overbright + color-space handling.</para>
///
/// The shader is a string constant (Godot builds <c>.gdshader</c> from source text at runtime via
/// <see cref="Shader.Code"/>); the factory methods wrap it in a ready-to-use <see cref="ShaderMaterial"/>.
/// </summary>
public static class LightmapShader
{
    /// <summary>Uniform name for the surface albedo (diffuse) texture, sampled with <c>UV</c>.</summary>
    public static readonly StringName AlbedoUniform = "albedo_tex";

    /// <summary>Uniform name for the lightmap page texture, sampled with <c>UV2</c>.</summary>
    public static readonly StringName LightmapUniform = "lightmap_tex";

    /// <summary>Uniform name for the deluxemap (light-direction) page texture, sampled with <c>UV2</c>.</summary>
    public static readonly StringName DeluxemapUniform = "deluxemap_tex";

    /// <summary>Uniform name for the tangent-space pre-transformed deluxemap atlas texture, sampled with <c>UV2</c>
    /// on the zero-dlight specialized shader tier (eliminates per-pixel model→tangent matrix math and 9 varying floats).</summary>
    public static readonly StringName DeluxemapTangentUniform = "deluxemap_ts_tex";

    /// <summary>Uniform name for the flag that enables deluxemap directional re-modulation.</summary>
    public static readonly StringName UseDeluxemapUniform = "use_deluxemap";

    /// <summary>Uniform name for the flag that modulates by the per-vertex <c>COLOR</c> instead of a lightmap page.</summary>
    public static readonly StringName UseVertexColorUniform = "use_vertex_color";

    /// <summary>Uniform name for the sRGB color-space flag (Xonotic <c>vid_sRGB</c>/<c>mod_q3bsp_sRGBlightmaps</c>).</summary>
    public static readonly StringName SrgbColorUniform = "srgb_color";

    /// <summary>Global shader parameter: 0 (the native game) leaves every material on its own
    /// <c>srgb_color</c> setting; 1 (a legacy session) makes every world surface combine as DarkPlaces does with
    /// Xonotic's default <c>vid_sRGB 0</c> - texel times lightmap texel times two on the stored 8-bit values, the
    /// product shown as it is - with DarkPlaces' own specular term (see <c>dp_exact</c> in the source).
    /// 2 and 3 are a developer aid: 2 is DarkPlaces' <c>gl_lightmaps 1</c> (the lighting on a mid-grey texture,
    /// no glow, no gloss), 3 is <c>r_shadow_gloss 0</c>.</summary>
    public static readonly StringName GammaSpaceUniform = "world_gamma_space";

    /// <summary>Uniform name for a scalar lightmap brightness multiplier (Q3 overbright ≈ 2).</summary>
    public static readonly StringName LightmapScaleUniform = "lightmap_scale";

    /// <summary>Uniform name for the alpha-test cutoff (0 disables the test).</summary>
    public static readonly StringName AlphaCutoffUniform = "alpha_cutoff";

    /// <summary>Uniform name for the albedo-UV scale (Q3 <c>tcMod scale</c>; lightmap UV2 stays unscaled).</summary>
    public static readonly StringName AlbedoUvScaleUniform = "albedo_uv_scale";

    /// <summary>Uniform name for the self-illumination (<c>_glow</c>) texture, sampled with the albedo UV.</summary>
    public static readonly StringName GlowUniform = "glow_tex";

    /// <summary>Uniform name for the flag that enables the fullbright glow add.</summary>
    public static readonly StringName UseGlowUniform = "use_glow";

    /// <summary>Uniform name for the additive glow scale (DP <c>Color_Glow</c>; ~1).</summary>
    public static readonly StringName GlowScaleUniform = "glow_scale";

    /// <summary>Uniform name for the per-pixel surface-normal (<c>_norm</c>) companion texture.</summary>
    public static readonly StringName NormalUniform = "normal_tex";

    /// <summary>Uniform name for the flag that enables <c>_norm</c> per-pixel normal perturbation.</summary>
    public static readonly StringName UseNormalUniform = "use_normal";
    public static readonly StringName NormRgUniform = "norm_rg";

    /// <summary>Uniform name for the specular (<c>_gloss</c>) companion texture.</summary>
    public static readonly StringName GlossUniform = "gloss_tex";

    /// <summary>Uniform names for a shader's <c>dpglossexponentmod</c> / <c>dpglossintensitymod</c> (a legacy
    /// session's gloss; the native highlight does not read them).</summary>
    public static readonly StringName DpGlossExponentModUniform = "dp_gloss_exponent_mod";
    public static readonly StringName DpGlossIntensityModUniform = "dp_gloss_intensity_mod";

    /// <summary>Uniform name for the flag that enables the <c>_gloss</c> deluxe specular highlight.</summary>
    public static readonly StringName UseGlossUniform = "use_gloss";

    /// <summary>
    /// The GDShader source. Unshaded so the baked lightmap is the only lighting term; the albedo is
    /// modulated by <c>lightmap * scale</c> (or the per-vertex color when <c>use_vertex_color</c>). A 1×1
    /// white fallback is used when a texture is unbound. See the type doc for the color-space, deluxemap, and
    /// vertex-lighting details.
    /// </summary>
    public const string Code = @"// VortexArena lightmap-modulate shader (Q3 BSP world surfaces). Generated in C#.
shader_type spatial;
// NOT `unshaded`, so real-time point lights can reach the world (DP r_shadow_realtime_dlight): a muzzle
// flash or an explosion should light the wall next to it. The BAKED result is written to EMISSION, which no
// light touches, so a surface with no dynamic light near it renders byte-identically to the unshaded version;
// ALBEDO carries the plain diffuse purely so the light() below has something to modulate.
// `ambient_light_disabled` is essential: the scene's ambient/sky would otherwise be added on top of a
// lightmap that already accounts for all of it, washing every map out.
// (F3-A) `shadows_disabled` is GONE from render_mode. It was retired on 2026-08-02 because nothing cast:
// the light() below discards directional light (the lightmap already owns it) and no omni had shadows on,
// so the per-pixel PCF tap chain at 4x MSAA bought nothing. With the light budget able to grant shadows to
// dynamic lights that reasoning no longer holds - a muzzle flash SHOULD be occluded by the pillar between
// you and it. Godot only samples a shadow map for lights that actually have shadows enabled and reach the
// cluster, so with the default r_shadow_realtime_dlight_shadows 0 this costs nothing measurable; the cost
// arrives with the cvar, which is where it belongs. ATTENUATION in light() carries the shadow term, so the
// dynamic contribution below is shadowed for free once a light casts.
// (historical) the old note read: the world RECEIVES no shadow map — the light() below discards
// directional light entirely (the lightmap already owns it) and no omni here casts — so paying the
// per-pixel PCF tap chain at 4x MSAA bought nothing. If a future feature wants the world shadowed,
// remove this together with the r_sun_shadow default (they were retired as a pair).
render_mode cull_back, depth_draw_opaque, ambient_light_disabled;

// NOTE: albedo/lightmap are sampled RAW (no source_color) — the stock Xonotic config renders in gamma space.
// The srgb_color path decodes them explicitly. See LightmapShader's type doc.
uniform sampler2D albedo_tex : hint_default_white, filter_linear_mipmap_anisotropic;
uniform sampler2D lightmap_tex : hint_default_white;
uniform sampler2D deluxemap_tex : hint_default_black;   // light-direction page (deluxemapped maps only).
uniform bool use_deluxemap = false;     // enable the deluxemap directional re-modulation.
uniform bool use_vertex_color = false;  // modulate by per-vertex COLOR (q3map2 vertex-lit faces) not a page.
uniform bool srgb_color = true;         // true = decode diffuse+lightmap from sRGB then multiply in linear
                                        // (Xonotic's recommended sRGB-enable mode); false = literal stock
                                        // sRGB-disable gamma-space combine (brighter, clips highlights).
uniform float lightmap_scale = 2.0;     // Q3 overbright: lightmaps are stored at half intensity.
uniform float alpha_cutoff = 0.0;       // >0 enables alpha test (masked surfaces).
uniform vec2 albedo_uv_scale = vec2(1.0, 1.0);   // Q3 tcMod scale on the albedo UV (lightmap UV2 stays raw).
uniform sampler2D glow_tex : hint_default_black; // self-illumination (_glow companion); added fullbright.
uniform bool use_glow = false;          // enable the glow add (a _glow page was found for this surface).
uniform float glow_scale = 1.0;         // DP Color_Glow (straight additive scale; ~1).
// Per-pixel normal/specular companions. Only applied on DELUXEMAPPED surfaces (they need a per-texel light
// DIRECTION to shade against); on a flat lightmap the surface normal has no light to dot with, so they go
// unused — matching DP, which only normal/gloss-maps the lightdirectionmap modes.
uniform sampler2D normal_tex : filter_linear_mipmap_anisotropic; // tangentspace _norm companion (raw; decoded *2-1).
uniform bool use_normal = false;        // a _norm page was found for this surface.
uniform bool norm_rg = false;           // BC5/RGTC two-channel normal: reconstruct z = sqrt(1 - x^2 - y^2).
uniform sampler2D gloss_tex : hint_default_black;               // _gloss specular map (DP Texture_Gloss).
uniform bool use_gloss = false;         // a _gloss page was found for this surface.
uniform float specular_power = 32.0;    // DP r_shadow_glossexponent (× glosstex.a per-texel in the shader).
uniform float specular_scale = 0.15;    // DP Color_Specular (gloss intensity) — a subtle glint; 0 disables.
// A legacy session's gloss (dp_exact below): the shader's dpglossexponentmod and dpglossintensitymod, which
// DarkPlaces multiplies into r_shadow_glossexponent and r_shadow_glossintensity (gl_rmain.c: specularpower *=
// specularpowermod, specularscale *= specularscalemod). Most of Xonotic's wall shaders say 4 and 1.5.
uniform float dp_gloss_exponent_mod = 1.0;
uniform float dp_gloss_intensity_mod = 1.0;
// dpreflectcube (shader_glsl.h USEREFLECTCUBE): the texture's _reflect mask times a cube map, sampled along the
// reflected view vector, ADDED to the texel before it is lit. DarkPlaces' arithmetic only (dp_exact below).
uniform sampler2D reflect_mask : hint_default_black, filter_linear_mipmap_anisotropic;
uniform samplerCube reflect_cube : filter_linear_mipmap;
uniform bool use_reflect = false;

// Dynamic whole-map colour tint (VortexArena.Game.WorldTint). A GLOBAL shader parameter so one
// RenderingServer.GlobalShaderParameterSet re-tints every world surface at once; the strength is folded into the
// multiplier on the C# side, so this is a trivial final multiply and the registered default (1,1,1) is identity.
global uniform vec3 map_tint;

// Real-time dynamic-light strength on world surfaces (DP r_shadow_realtime_dlight). Global so one
// RenderingServer.GlobalShaderParameterSet reaches every world surface; 0 restores the pre-dlight look
// exactly, since the baked term lives in EMISSION and is unaffected either way.
global uniform float world_dlight;
// (F4) DP r_shadow_realtime_world_lightmaps: while realtime WORLD lighting is on, the baked lightmaps are
// re-admitted at this brightness (DP default 0 = fully replaced by the authored lights; its own help text
// suggests 0.5 for a tenebrae-like look). 1 when the mode is off, so the normal path is untouched.
global uniform float world_lightmap_scale;
// r_glsl_deluxemapping (F9 wiring): the live gate over the per-surface use_deluxemap flag. The flag says
// ""this surface HAS a deluxe page""; this global says ""the player wants the directional re-modulation"".
// Both must hold - so flipping the cvar takes effect instantly on every deluxemapped surface, with no
// material rebuild, exactly like the tints.
global uniform float deluxe_enabled;
// mod_q3bsp_nolightmaps (F9 wiring): 1 = render the world FULLBRIGHT (DP loads white lightmaps; here the
// lightmap term collapses to 1 after all scaling, which displays the plain albedo). The menu's
// ""Use lightmaps"" checkbox is this cvar INVERTED - see the dialog polarity note.
global uniform float world_nolightmaps;
// 0 = the native game (each material's own srgb_color). 1 = a legacy session: DarkPlaces' arithmetic with
// Xonotic's default vid_sRGB 0 - nothing is converted, the stored values are multiplied and the product is the
// pixel (gl_rmain.c R_UpdateCurrentTexture: render_lightmap_diffuse = colormod * lightmapintensity * 2;
// shader_glsl.h MODE_LIGHTMAP / MODE_LIGHTDIRECTIONMAP_MODELSPACE). 2, 3: developer aid, see GammaSpaceUniform.
global uniform float world_gamma_space;
// 1 while a legacy session keeps DISPLAY values in the 3D buffer (VortexArena.Game.Client.DisplayFramebuffer):
// the combine below is then written as it is, and blending, fog and the dynamic lights act on it as they do
// in DarkPlaces' frame buffer. 0 = linear light, the native game.
global uniform float dp_framebuffer;
// r_shadow_usenormalmap (DarkPlaces' arithmetic): 1 = a realtime light is shaded by N.L on the normal-mapped
// normal and has a specular term; 0 = its diffuse scale joins the ambient one and nothing depends on N.L
// (r_shadow.c R_Shadow_RenderLighting).
global uniform float dp_usenormalmap;
// r_shadows (DarkPlaces' model shadows): r_shadows_darken while the pass is on, 0 while it is off. The scene's
// directional light is then the shadow map of the models thrown along r_shadows_throwdirection, and a
// shadowed pixel keeps (1 - darken) of its lit colour (shader_glsl.h USESHADOWMAPORTHO).
global uniform float dp_model_shadow;

varying vec4 v_light_gloss;   // gloss.rgb * intensity, exponent: the specular term of a realtime light
varying vec3 v_shadowable;    // the lit colour before glow: what a model shadow darkens

// Per-surface tangent frame (DP VectorS/T/R = tangent/binormal/normal), captured in modelspace so the
// modelspace deluxe light direction can be rotated into it without a view-space mismatch.
varying vec3 v_tangent;
varying vec3 v_binormal;
varying vec3 v_normal;
varying vec4 v_color;   // per-vertex color (vertex-lit faces); white when the mesh has no COLOR array.
varying vec3 v_eye_model; // camera minus vertex in modelspace (deluxe specular half-angle; normalized in frag).

// Accurate piecewise sRGB transfer functions — the same curve Godot uses for its framebuffer encode, so
// srgb_to_linear here exactly cancels Godot's linear->sRGB output transform in the default gamma-space mode.
vec3 srgb_to_linear(vec3 c) {
    return mix(c * (1.0 / 12.92), pow((c + 0.055) * (1.0 / 1.055), vec3(2.4)), step(vec3(0.04045), c));
}
vec3 linear_to_srgb(vec3 c) {
    vec3 clamped = max(c, vec3(0.0));
    return mix(clamped * 12.92, pow(clamped, vec3(1.0 / 2.4)) * 1.055 - 0.055, step(vec3(0.0031308), clamped));
}
@@DPLIGHT@@
void vertex() {
    // In vertex() the basis is modelspace (pre view transform) — the same space the deluxemap encodes the
    // light direction in. Every lightmapped surface carries a TANGENT array (MapLoader generates one).
    v_tangent = TANGENT;
    v_binormal = BINORMAL;
    v_normal = NORMAL;
    v_color = COLOR;
    // Eye vector in modelspace for the deluxe specular half-angle. Orthogonal transpose avoids 4x4 inverse
    // and preserves normalized direction for all rigid transforms and uniform scales.
    vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    v_eye_model = transpose(mat3(MODEL_MATRIX)) * (INV_VIEW_MATRIX[3].xyz - world_pos);
}

void fragment() {
    vec4 base = texture(albedo_tex, UV * albedo_uv_scale);
    vec3 albedo = base.rgb;
    // Lighting term: the per-vertex color for q3map2 vertex-lit faces, otherwise the baked lightmap page.
    vec3 lm = use_vertex_color ? v_color.rgb : texture(lightmap_tex, UV2).rgb;
    // Self-illumination map (aligned with the diffuse UV); black/zero when this surface has no _glow page.
    vec3 glow = use_glow ? texture(glow_tex, UV * albedo_uv_scale).rgb : vec3(0.0);

    bool dp_exact = world_gamma_space > 0.5;
    bool linear_combine = srgb_color && !dp_exact;
    if (world_gamma_space > 1.5 && world_gamma_space < 2.5) {
        // gl_lightmaps 1 (gl_rmain.c: basetexture = r_texture_grey128, no glow, no gloss, a flat normal map).
        albedo = vec3(0.5);
        glow = vec3(0.0);
    }
    if (linear_combine) {
        // sRGB-enable mode: decode diffuse + lightmap (and vertex colors) + glow to linear before combining.
        albedo = srgb_to_linear(albedo);
        lm = srgb_to_linear(lm);
        glow = srgb_to_linear(glow);
    }
    // The normal-mapped normal in view space (the normal map's T runs along decreasing v), for the reflection
    // cube and the realtime lights; and the gloss texel, for the lightmap's and the realtime lights' specular.
    // (One sample of the normal map serves the lightmap's directional term below as well.)
    vec3 rn = normalize(NORMAL);
    vec3 rts = vec3(0.0, 0.0, 1.0);   // the normal map's texel, tangent space, unit length
    if (use_normal) {
        vec3 rt = texture(normal_tex, UV * albedo_uv_scale).xyz * 2.0 - 1.0;
        if (norm_rg) { rt.z = sqrt(max(0.0, 1.0 - dot(rt.xy, rt.xy))); }
        rts = normalize(rt);
        if (dp_exact) { rn = normalize(TANGENT * rt.x - BINORMAL * rt.y + NORMAL * rt.z); }
    }
    vec4 gtex = use_gloss ? texture(gloss_tex, UV * albedo_uv_scale) : vec4(0.0);
    v_light_gloss = (use_gloss && dp_exact && world_gamma_space < 1.5)
        ? vec4(gtex.rgb * dp_gloss_intensity_mod, 1.0 + (32.0 * dp_gloss_exponent_mod * 0.25 - 1.0) * gtex.a) : vec4(0.0, 0.0, 0.0, 1.0);
    if (use_reflect && dp_exact) {
        //   TangentReflectVector = reflect(-EyeVector, surfacenormal); diffusetex += reflectmask * reflectcube
        // The cube map is in Quake axes (x, y, z) = Godot (x, -z, y).
        vec3 rw = (INV_VIEW_MATRIX * vec4(reflect(-VIEW, rn), 0.0)).xyz;
        albedo += texture(reflect_mask, UV * albedo_uv_scale).rgb * texture(reflect_cube, vec3(rw.x, -rw.z, rw.y)).rgb;
    }

    vec3 spec_accum = vec3(0.0);   // deluxe specular highlight; added (overbright-scaled) into combined below.
    if (use_deluxemap && deluxe_enabled > 0.5) {
        // DP shader_glsl.h MODE_LIGHTDIRECTIONMAP_MODELSPACE (~1605-1622) + the SHADING combine (~1657-1664).
        // Decode the modelspace light direction. q3map2 stores it in Quake space; rotate to Godot space so it
        // matches the Godot-space tangent frame (the rotation is orthogonal, so it preserves the dots below).
        vec3 d = texture(deluxemap_tex, UV2).rgb * 2.0 - 1.0;
        vec3 lightnormal_modelspace = vec3(d.x, d.z, -d.y);   // Coords.ToGodot
        vec3 vs = normalize(v_tangent);
        vec3 vt = normalize(v_binormal);
        // DarkPlaces' tangent frame has T along DECREASING v (model_shared.c
        // Mod_BuildTextureVectorsFromNormals: sdir = +dP/du and tdir = -dP/dv for every winding), which is the
        // frame Xonotic's normal maps are drawn in; this mesh's BINORMAL runs along increasing v. A legacy
        // session takes DarkPlaces' sign, so a bump is lit from the side the light is on. (Only a surface with
        // a normal map can tell: without one the term below is the same for either sign.)
        if (dp_exact) { vt = -vt; }
        vec3 vr = normalize(v_normal);
        vec3 lightnormal;
        lightnormal.x = dot(lightnormal_modelspace, vs);
        lightnormal.y = dot(lightnormal_modelspace, vt);
        lightnormal.z = dot(lightnormal_modelspace, vr);
        lightnormal = normalize(lightnormal);
        // Per-pixel surface normal from the _norm companion (tangentspace), else the flat face normal (0,0,1).
        // DP MODE_LIGHTDIRECTIONMAP_TANGENTSPACE: the directional diffuse is dot(surfacenormal, lightnormal),
        // which reduces to clamp(lightnormal.z,0,1) when there is no normalmap (sn = (0,0,1)) — the old path.
        // BC5/RGTC normals carry only X/Y (industry-standard normal compression — blue samples as 0);
        // reconstruct Z on the unit hemisphere. Full-channel textures keep the direct decode.
        vec3 sn = vec3(0.0, 0.0, 1.0);
        if (use_normal && !(world_gamma_space > 1.5 && world_gamma_space < 2.5)) {
            sn = rts;
        }
        float diffuse = clamp(dot(sn, lightnormal), 0.0, 1.0);
        // lightcolor = lightmap / max(0.25, lightnormal.z)  (angle-attenuation undo); reused by the specular.
        lm *= 1.0 / max(0.25, lightnormal.z);
        // Specular: Blinn half-vector between the light dir and the tangentspace eye (DP shader_glsl.h ~1660:
        // specular = pow(dot(N,H), SpecularPower * glosstex.a); added as glosstex.rgb * Color_Specular * specular
        // * lightcolor). The per-texel ALPHA modulates the exponent (highlight tightness) and Color_Specular
        // (specular_scale, low) keeps it a subtle glint rather than the broad sheen a fixed low exponent gives.
        if (use_gloss && dp_exact) {
            // DarkPlaces as Xonotic configures it (r_shadow_gloss 1, r_shadow_glossintensity 1,
            // r_shadow_glossexponent 32, r_shadow_glossexact 1): SHADESPECULAR with USEEXACTSPECULARMATH,
            //   specular = pow(sat(dot(reflect(lightnormal, surfacenormal), -eyenormal)), 1 + SpecularPower * gloss.a)
            // where SpecularPower = 32 * dpglossexponentmod * 0.25 - 1 (gl_rmain.c:1930), added as gloss.rgb *
            // Color_Specular * specular * lightcolor with Color_Specular = 2 * dpglossintensitymod (the same
            // overbright two as the diffuse).
            if (world_gamma_space < 1.5) {
                vec3 eye_ts = normalize(vec3(dot(v_eye_model, vs), dot(v_eye_model, vt), dot(v_eye_model, vr)));
                float spec = pow(clamp(dot(reflect(lightnormal, sn), -eye_ts), 0.0, 1.0), 1.0 + (32.0 * dp_gloss_exponent_mod * 0.25 - 1.0) * gtex.a);
                spec_accum = lm * spec * gtex.rgb * dp_gloss_intensity_mod;
            }
        } else if (use_gloss) {
            vec3 eye_ts = normalize(vec3(dot(v_eye_model, vs), dot(v_eye_model, vt), dot(v_eye_model, vr)));
            vec3 halfdir = normalize(lightnormal + eye_ts);
            float spec = pow(clamp(dot(sn, halfdir), 0.0, 1.0), specular_power * gtex.a);
            spec_accum = lm * spec * gtex.rgb * specular_scale;
        }
        lm *= diffuse;   // SHADEDIFFUSE: re-modulate the light by the (possibly normal-mapped) diffuse term.
    }

    lm *= lightmap_scale * world_lightmap_scale;
    // mod_q3bsp_nolightmaps: collapse the whole lighting term to 1 -> the surface displays its raw albedo.
    lm = mix(lm, vec3(1.0), world_nolightmaps);
    if (dp_exact) { spec_accum *= 1.0 - world_nolightmaps; }   // DarkPlaces' fullbright has no specular term
    if (native_debug_lighting.x > 0.5) {
        lm = vec3(native_debug_light(rn));
        spec_accum = vec3(0.0);
    }
    // Self-illumination (DP shader_glsl.h: color.rgb += Texture_Glow * Color_Glow): added on top of the lit
    // diffuse and NOT modulated by the lightmap, so light fixtures glow at full intensity regardless of how
    // lit their own luxels are. Without this, lightmapped lights render as a dim diffuse×lightmap and look dark.
    vec3 combined = albedo * lm + spec_accum * lightmap_scale * world_lightmap_scale + glow * glow_scale;
    combined *= map_tint;   // dynamic whole-map tint (identity (1,1,1) when no tint is active).
    v_shadowable = clamp(combined - glow * glow_scale * map_tint, vec3(0.0), vec3(1.0));
    // A realtime light is shaded on the normal-mapped normal, as DarkPlaces' light pass is. (The baked term
    // above is already computed; the engine's ambient light is off for this shader.)
    if (dp_framebuffer > 0.5 && dp_usenormalmap > 0.5) { NORMAL = rn; }
    // In sRGB mode combined is linear (let Godot encode it). In the default gamma-space mode it's the
    // display-ready value, so pre-encode it to linear to cancel Godot's linear->sRGB output transform.
    // On the Compatibility (GLES3) renderer the 3D buffer already holds display (sRGB) values with no
    // linear->sRGB output transform, so linear_combine encodes to sRGB and display modes pass through raw.
    // The baked result goes to EMISSION, not ALBEDO: emission is not affected by lighting, so the static
    // lightmap look survives exactly as-is and dynamic lights ADD to it rather than replacing it.
#if CURRENT_RENDERER == RENDERER_COMPATIBILITY
    vec3 out_emission = linear_combine ? linear_to_srgb(combined) : clamp(combined, vec3(0.0), vec3(1.0));
    vec3 out_albedo = (linear_combine ? linear_to_srgb(albedo) : albedo) * map_tint;
#else
    vec3 out_emission = linear_combine ? combined
        : (dp_framebuffer > 0.5 ? clamp(combined, vec3(0.0), vec3(1.0)) : srgb_to_linear(combined));
    vec3 out_albedo = (linear_combine || dp_framebuffer > 0.5 ? albedo : srgb_to_linear(albedo)) * map_tint;
#endif
    EMISSION = out_emission;
    // Linear diffuse for the dynamic-light term below. Tinted to match, so a dlight on a tinted map picks up
    // the tint too.
    ALBEDO = out_albedo;
    // World surfaces are OPAQUE: do NOT write ALPHA. Writing it pushes the material into Godot's transparent
    // pass, which is depth-sorted per-object and doesn't occlude — i.e. you'd see through walls. Masked
    // surfaces (grates/foliage) instead alpha-TEST via discard below, which stays in the opaque pass.
    if (alpha_cutoff > 0.0 && base.a < alpha_cutoff) {
        discard;
    }
}

// DP's realtime-dlight model: the baked lightmap is the static term, and dynamic lights add a simple
// Lambert diffuse on top. DIRECTIONAL lights are deliberately ignored — the scene carries a generic sun for
// lighting player models, and letting it reach the world would add a second, constant light term to surfaces
// whose lighting is already fully baked, flattening every map.
void light() {
    // Guarded rather than early-returned: Godot rejects `return` inside light().
    if (native_debug_lighting.x < 0.5 && !LIGHT_IS_DIRECTIONAL) {
        float ndotl = clamp(dot(normalize(NORMAL), normalize(LIGHT)), 0.0, 1.0);
        if (dp_framebuffer > 0.5) {
            // DarkPlaces' dynamic light pass (shader_glsl.h MODE_LIGHTSOURCE, drawn GL_ONE GL_ONE):
            //   fb += diffusetex * lightcolor * attenuation * sat(dot(N, L))
            // The engine multiplies what is gathered here by ALBEDO (the texel) and adds it to the buffer,
            // which holds display values - so this is that sum. A legacy session's lights have no distance
            // falloff of the engine's own beyond its range window (1 - (d/r)^4)^2, from which d/r is taken
            // back and DarkPlaces' table is evaluated: (1 - d/r) * 2 / (1 + (d/r)^2), at most 1
            // (r_shadow.c R_Shadow_MakeTextures_SamplePoint). LIGHT_COLOR carries the engine's factor of pi.
            // The light's ambient, diffuse and specular scales (an .rtlights line's last fields) come packed
            // in its specular parameter; with r_shadow_usenormalmap 0 the diffuse joins the ambient.
            float att = dp_light_att(ATTENUATION);
            vec3 scales = dp_light_scales(SPECULAR_AMOUNT);
            if (dp_usenormalmap < 0.5) { scales = vec3(scales.x + scales.y, 0.0, 0.0); }
            DIFFUSE_LIGHT += LIGHT_COLOR * (att * (scales.x + scales.y * ndotl) * world_dlight * 0.31830989);
            if (scales.z > 0.0 && v_light_gloss.a > 1.0) {
                //   specular = pow(sat(dot(reflect(lightnormal, surfacenormal), -eyenormal)), 1 + SpecularPower * gloss.a)
                float spec = pow(clamp(dot(reflect(-normalize(LIGHT), normalize(NORMAL)), normalize(VIEW)), 0.0, 1.0), v_light_gloss.a);
                SPECULAR_LIGHT += LIGHT_COLOR * v_light_gloss.rgb * (att * scales.z * spec * world_dlight * 0.31830989);
            }
        } else {
            DIFFUSE_LIGHT += ALBEDO * LIGHT_COLOR * ATTENUATION * ndotl * world_dlight;
        }
    } else if (native_debug_lighting.x < 0.5 && dp_framebuffer > 0.5 && dp_model_shadow > 0.0) {
        // r_shadows: the directional light is only a shadow map of the models. ATTENUATION is the fraction
        // of unshadowed samples; a shadowed pixel keeps (1 - r_shadows_darken) of its lit colour.
        SPECULAR_LIGHT -= v_shadowable * (dp_model_shadow * (1.0 - clamp(ATTENUATION, 0.0, 1.0)));
    }
}
";

    /// <summary>
    /// Fast unshaded GDShader variant used whenever <c>DisplayFramebuffer.Active</c> is true and no shadow-casting
    /// lights or model shadows are active. Evaluates up to 32 packed dynamic lights via
    /// <see cref="VortexArena.Game.Client.DpDynamicLightBuffer"/> with zero Forward+ cluster lighting overhead.
    /// Declares the exact same uniforms as <see cref="Code"/> so <see cref="VortexArena.Game.Client.DpDynamicLightBuffer.SetUnshadedMode"/>
    /// can hot-swap any material back to the lit shader on demand.
    /// </summary>
    public const string UnshadedCode = @"// VortexArena lightmap-modulate shader (unshaded + packed DP dlights). Generated in C#.
shader_type spatial;
render_mode unshaded, cull_back, depth_draw_opaque;

uniform sampler2D albedo_tex : hint_default_white, filter_linear_mipmap_anisotropic;
uniform sampler2D lightmap_tex : hint_default_white;
uniform sampler2D deluxemap_tex : hint_default_black;
uniform bool use_deluxemap = false;
uniform bool use_vertex_color = false;
uniform bool srgb_color = true;
uniform float lightmap_scale = 2.0;
uniform float alpha_cutoff = 0.0;
uniform vec2 albedo_uv_scale = vec2(1.0, 1.0);
uniform sampler2D glow_tex : hint_default_black;
uniform bool use_glow = false;
uniform float glow_scale = 1.0;
uniform sampler2D normal_tex : filter_linear_mipmap_anisotropic;
uniform bool use_normal = false;
uniform bool norm_rg = false;
uniform sampler2D gloss_tex : hint_default_black;
uniform bool use_gloss = false;
uniform float specular_power = 32.0;
uniform float specular_scale = 0.15;
uniform float dp_gloss_exponent_mod = 1.0;
uniform float dp_gloss_intensity_mod = 1.0;
uniform sampler2D reflect_mask : hint_default_black, filter_linear_mipmap_anisotropic;
uniform samplerCube reflect_cube : filter_linear_mipmap;
uniform bool use_reflect = false;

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
varying vec4 v_color;
varying vec3 v_eye_model;

@@DPUNSHADED@@
void vertex() {
    v_tangent = TANGENT;
    v_binormal = BINORMAL;
    v_normal = NORMAL;
    v_color = COLOR;
    vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    v_eye_model = transpose(mat3(MODEL_MATRIX)) * (INV_VIEW_MATRIX[3].xyz - world_pos);
}

void fragment() {
    vec2 uv = UV * albedo_uv_scale;
    vec4 base = texture(albedo_tex, uv);
    if (alpha_cutoff > 0.0 && base.a < alpha_cutoff) {
        discard;
    }
    vec3 albedo = base.rgb;
    vec3 lm = use_vertex_color ? v_color.rgb : texture(lightmap_tex, UV2).rgb;
    vec3 glow = use_glow ? texture(glow_tex, uv).rgb : vec3(0.0);

    bool gl_lm = world_gamma_space > 1.5 && world_gamma_space < 2.5;
    if (gl_lm) {
        albedo = vec3(0.5);
        glow = vec3(0.0);
    }

    vec3 rts = vec3(0.0, 0.0, 1.0);
    if (use_normal) {
        vec3 rt = texture(normal_tex, uv).xyz * 2.0 - 1.0;
        if (norm_rg) {
            rt.z = sqrt(max(0.0, 1.0 - dot(rt.xy, rt.xy)));
            rts = rt;
        } else {
            rts = normalize(rt);
        }
    }
    vec4 gtex = (use_gloss && world_gamma_space < 1.5) ? texture(gloss_tex, uv) : vec4(0.0);
    bool need_dlight = dp_dlight_count > 0.5 && world_dlight > 0.0 && native_debug_lighting.x < 0.5;
    vec3 rn = vec3(0.0, 0.0, 1.0);
    if (use_reflect || need_dlight || native_debug_lighting.x > 0.5) {
        rn = use_normal
            ? normalize(TANGENT * rts.x - BINORMAL * rts.y + NORMAL * rts.z)
            : normalize(NORMAL);
    }
    if (use_reflect) {
        vec3 rw = (INV_VIEW_MATRIX * vec4(reflect(-VIEW, rn), 0.0)).xyz;
        albedo += texture(reflect_mask, uv).rgb * texture(reflect_cube, vec3(rw.x, -rw.z, rw.y)).rgb;
    }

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
        vec3 sn = (use_normal && !gl_lm) ? rts : vec3(0.0, 0.0, 1.0);
        float diffuse = clamp(dot(sn, lightnormal), 0.0, 1.0);
        lm *= 1.0 / max(0.25, lightnormal.z);
        if (use_gloss && world_gamma_space < 1.5 && dot(gtex.rgb, gtex.rgb) > 0.0) {
            vec3 eye_ts = normalize(vec3(dot(v_eye_model, vs), dot(v_eye_model, vt), dot(v_eye_model, vr)));
            float rdotv = dot(reflect(lightnormal, sn), -eye_ts);
            if (rdotv > 0.0) {
                float spec = pow(min(rdotv, 1.0), 1.0 + (32.0 * dp_gloss_exponent_mod * 0.25 - 1.0) * gtex.a);
                spec_accum = lm * spec * gtex.rgb * dp_gloss_intensity_mod;
            }
        }
        lm *= diffuse;
    }

    float lm_mul = lightmap_scale * world_lightmap_scale;
    lm *= lm_mul;
    lm = mix(lm, vec3(1.0), world_nolightmaps);
    spec_accum *= 1.0 - world_nolightmaps;
    if (native_debug_lighting.x > 0.5) {
        lm = vec3(native_debug_light(rn));
        spec_accum = vec3(0.0);
    }
    vec3 combined = (albedo * lm + spec_accum * lm_mul + glow * glow_scale) * map_tint;
    vec3 out_col = clamp(combined, vec3(0.0), vec3(1.0));
    if (need_dlight) {
        vec4 light_gloss = (use_gloss && world_gamma_space < 1.5)
            ? vec4(gtex.rgb * dp_gloss_intensity_mod, 1.0 + (32.0 * dp_gloss_exponent_mod * 0.25 - 1.0) * gtex.a)
            : vec4(0.0, 0.0, 0.0, 1.0);
        vec3 wpos = (INV_VIEW_MATRIX * vec4(VERTEX, 1.0)).xyz;
        vec3 wnrm = normalize(mat3(INV_VIEW_MATRIX) * rn);
        vec3 wview = normalize(mat3(INV_VIEW_MATRIX) * VIEW);
        out_col += dp_eval_dlights(wpos, wnrm, wview, albedo * map_tint, light_gloss, dp_usenormalmap, world_dlight);
    }
    ALBEDO = out_col;
}
";

    // The shader resource is immutable text, so a single shared instance is reused across every
    // lightmap material (the per-surface textures live on the ShaderMaterial, not the Shader).
    private static Shader? _shared;
    private static Shader? _sharedMasked;
    private static Shader? _sharedTranslucent;
    private static Shader? _sharedUnshaded;
    private static Shader? _sharedUnshadedMasked;
    private static Shader? _sharedUnshadedTranslucent;

    /// <summary>The shared opaque <see cref="Shader"/> instance compiled from <see cref="Code"/>.</summary>
    private static readonly object _sharedGate = new();
    private static readonly System.Collections.Generic.Dictionary<Shader, Shader> _depthBiased = new();
    private static readonly System.Collections.Generic.Dictionary<Shader, Shader> _twoSided = new();
    private static readonly System.Collections.Generic.Dictionary<uint, Shader> _specFast = new();
    private static readonly System.Collections.Generic.Dictionary<uint, Shader> _specDlight = new();
    private static readonly System.Collections.Generic.HashSet<Shader> _allShaders = new();
    private static readonly System.Collections.Generic.HashSet<Shader> _translucentShaders = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderMaterial, SpecBox> _matSpecs = new();

    private sealed class SpecBox
    {
        public uint Mask;
        public bool WorldCellScoped;
        public SpecBox(uint mask, bool worldCellScoped) { Mask = mask; WorldCellScoped = worldCellScoped; }
    }

    private const uint SpecHasDeluxe      = 1u << 0;
    private const uint SpecTangentDeluxe  = 1u << 1;
    private const uint SpecHasNormal      = 1u << 2;
    private const uint SpecNormRg         = 1u << 3;
    private const uint SpecHasGloss       = 1u << 4;
    private const uint SpecHasGlow        = 1u << 5;
    private const uint SpecHasReflect     = 1u << 6;
    private const uint SpecVertexLit      = 1u << 7;
    private const uint SpecHasUvScale     = 1u << 8;
    private const uint SpecMasked         = 1u << 9;
    private const uint SpecTranslucent    = 1u << 10;
    private const uint SpecPolygonOffset  = 1u << 11;
    private const uint SpecTwoSided       = 1u << 12;

    private static Shader TrackLocked(Shader shader, bool translucent = false)
    {
        _allShaders.Add(shader);
        if (translucent) _translucentShaders.Add(shader);
        return shader;
    }

    /// <summary>The variant of <paramref name="original"/> for a <c>cull none</c> shader (grates, chain-link,
    /// cactus leaves): drawn from behind too, with the front's lighting (see <see cref="TwoSidedShaderSource"/>).</summary>
    private static Shader GetTwoSidedLocked(Shader original)
    {
        if (!_twoSided.TryGetValue(original, out Shader? twoSided))
        {
            twoSided = TrackLocked(new Shader { Code = TwoSidedShaderSource.Convert(original.Code) },
                _translucentShaders.Contains(original));
            _twoSided.Add(original, twoSided);
        }
        return twoSided;
    }

    private static Shader GetDepthBiasedLocked(Shader original)
    {
        if (!_depthBiased.TryGetValue(original, out Shader? biased))
        {
            // Reverse Z: a small positive clip-depth offset pulls coplanar trim forward.
            string code = original.Code.Replace("void vertex() {", """
                void vertex() {
                    POSITION = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);
                    POSITION.z = min(POSITION.w, POSITION.z + 0.000001 * POSITION.w);
                """);
            biased = TrackLocked(new Shader { Code = code }, _translucentShaders.Contains(original));
            _depthBiased.Add(original, biased);
        }
        return biased;
    }

    /// <summary>
    /// Compile-time specialized Tier 0 (<c>FastZeroDlight</c>) world shader. Omits dead samplers, branches,
    /// debug cvars, and the dynamic-light loop, and avoids referencing <c>NORMAL</c>/<c>TANGENT</c>/
    /// <c>BINORMAL</c>/<c>VIEW</c>/<c>VERTEX</c>/<c>INV_VIEW_MATRIX</c> in <c>fragment()</c> on non-reflecting
    /// surfaces so Godot strips all built-in view-space normal/tangent/view transforms and varyings.
    /// </summary>
    private static string BuildFastShaderCode(uint mask)
    {
        bool hasDeluxe     = (mask & SpecHasDeluxe) != 0;
        bool tangentDeluxe = hasDeluxe && (mask & SpecTangentDeluxe) != 0;
        bool hasReflect    = (mask & SpecHasReflect) != 0;
        bool hasNormal     = (mask & SpecHasNormal) != 0 && (hasDeluxe || hasReflect);
        bool normRg        = hasNormal && (mask & SpecNormRg) != 0;
        bool hasGloss      = hasDeluxe && (mask & SpecHasGloss) != 0;
        bool hasGlow       = (mask & SpecHasGlow) != 0;
        bool vertexLit     = (mask & SpecVertexLit) != 0;
        bool hasUvScale    = (mask & SpecHasUvScale) != 0;
        bool masked        = (mask & SpecMasked) != 0;
        bool translucent   = (mask & SpecTranslucent) != 0;
        bool polyOffset    = (mask & SpecPolygonOffset) != 0;

        var sb = new System.Text.StringBuilder(1600);
        sb.Append("// VortexArena specialized lightmap shader (Tier 0 zero-dlight). Generated in C#.\n");
        sb.Append("shader_type spatial;\n");
        sb.Append("render_mode unshaded, cull_back, depth_draw_opaque;\n\n");

        sb.Append("uniform sampler2D albedo_tex : hint_default_white, filter_linear_mipmap_anisotropic;\n");
        if (!vertexLit)
            sb.Append("uniform sampler2D lightmap_tex : hint_default_white;\n");
        if (hasDeluxe)
            sb.Append(tangentDeluxe
                ? "uniform sampler2D deluxemap_ts_tex : hint_default_black;\n"
                : "uniform sampler2D deluxemap_tex : hint_default_black;\n");
        if (hasNormal)
            sb.Append("uniform sampler2D normal_tex : filter_linear_mipmap_anisotropic;\n");
        if (hasGloss)
        {
            sb.Append("uniform sampler2D gloss_tex : hint_default_black;\n");
            sb.Append("uniform float dp_gloss_exponent_mod = 1.0;\n");
            sb.Append("uniform float dp_gloss_intensity_mod = 1.0;\n");
        }
        if (hasGlow)
        {
            sb.Append("uniform sampler2D glow_tex : hint_default_black;\n");
            sb.Append("uniform float glow_scale = 1.0;\n");
        }
        if (hasReflect)
        {
            sb.Append("uniform sampler2D reflect_mask : hint_default_black, filter_linear_mipmap_anisotropic;\n");
            sb.Append("uniform samplerCube reflect_cube : filter_linear_mipmap;\n");
        }
        sb.Append("uniform float lightmap_scale = 2.0;\n");
        if (masked)
            sb.Append("uniform float alpha_cutoff = 0.0;\n");
        if (hasUvScale)
            sb.Append("uniform vec2 albedo_uv_scale = vec2(1.0, 1.0);\n");

        sb.Append("global uniform vec3 map_tint;\n");
        sb.Append("global uniform float world_lightmap_scale;\n\n");

        if (hasUvScale) sb.Append("varying vec2 v_uv;\n");
        if (vertexLit) sb.Append("varying vec3 v_color;\n");
        if (hasDeluxe && !tangentDeluxe)
        {
            sb.Append("varying vec3 v_tangent;\n");
            sb.Append("varying vec3 v_binormal;\n");
            sb.Append("varying vec3 v_normal;\n");
        }
        if (hasGloss) sb.Append("varying vec3 v_eye_ts;\n");

        bool needVertex = polyOffset || hasUvScale || vertexLit || (hasDeluxe && !tangentDeluxe) || hasGloss;
        if (needVertex)
        {
            sb.Append("\nvoid vertex() {\n");
            if (polyOffset)
            {
                sb.Append("    POSITION = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);\n");
                sb.Append("    POSITION.z = min(POSITION.w, POSITION.z + 0.000001 * POSITION.w);\n");
            }
            if (hasUvScale) sb.Append("    v_uv = UV * albedo_uv_scale;\n");
            if (vertexLit) sb.Append("    v_color = COLOR.rgb;\n");
            if (hasDeluxe && !tangentDeluxe)
            {
                sb.Append("    v_tangent = TANGENT;\n");
                sb.Append("    v_binormal = -BINORMAL;\n");
                sb.Append("    v_normal = NORMAL;\n");
            }
            if (hasGloss)
            {
                sb.Append("    vec3 eye_m = transpose(mat3(MODEL_MATRIX)) * (INV_VIEW_MATRIX[3].xyz - (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz);\n");
                sb.Append("    v_eye_ts = vec3(dot(eye_m, TANGENT), -dot(eye_m, BINORMAL), dot(eye_m, NORMAL));\n");
            }
            sb.Append("}\n");
        }

        string uvExpr = hasUvScale ? "v_uv" : "UV";
        sb.Append("\nvoid fragment() {\n");
        if (masked || translucent)
        {
            sb.Append("    vec4 base = texture(albedo_tex, ").Append(uvExpr).Append(");\n");
            if (masked)
                sb.Append("    if (alpha_cutoff > 0.0 && base.a < alpha_cutoff) { discard; }\n");
            sb.Append("    vec3 albedo = base.rgb;\n");
        }
        else
        {
            sb.Append("    vec3 albedo = texture(albedo_tex, ").Append(uvExpr).Append(").rgb;\n");
        }

        if (hasNormal)
        {
            if (normRg)
            {
                sb.Append("    vec2 nxy = texture(normal_tex, ").Append(uvExpr).Append(").xy * 2.0 - 1.0;\n");
                sb.Append("    vec3 sn = vec3(nxy, sqrt(max(0.0, 1.0 - dot(nxy, nxy))));\n");
            }
            else
            {
                sb.Append("    vec3 sn = normalize(texture(normal_tex, ").Append(uvExpr).Append(").xyz * 2.0 - 1.0);\n");
            }
        }

        if (hasReflect)
        {
            if (hasNormal)
                sb.Append("    vec3 rn = normalize(TANGENT * sn.x - BINORMAL * sn.y + NORMAL * sn.z);\n");
            else
                sb.Append("    vec3 rn = normalize(NORMAL);\n");
            sb.Append("    vec3 rw = (INV_VIEW_MATRIX * vec4(reflect(-VIEW, rn), 0.0)).xyz;\n");
            sb.Append("    albedo += texture(reflect_mask, ").Append(uvExpr).Append(").rgb * texture(reflect_cube, vec3(rw.x, -rw.z, rw.y)).rgb;\n");
        }

        sb.Append(vertexLit
            ? "    vec3 lm = v_color;\n"
            : "    vec3 lm = texture(lightmap_tex, UV2).rgb;\n");

        if (hasDeluxe)
        {
            if (tangentDeluxe)
            {
                sb.Append("    vec3 lightnormal = normalize(texture(deluxemap_ts_tex, UV2).rgb * 2.0 - 1.0);\n");
            }
            else
            {
                sb.Append("    vec3 d = texture(deluxemap_tex, UV2).rgb * 2.0 - 1.0;\n");
                sb.Append("    vec3 lm_ms = vec3(d.x, d.z, -d.y);\n");
                sb.Append("    vec3 lightnormal = normalize(vec3(dot(lm_ms, v_tangent), dot(lm_ms, v_binormal), dot(lm_ms, v_normal)));\n");
            }
            sb.Append("    lm *= (lightmap_scale * world_lightmap_scale) / max(0.25, lightnormal.z);\n");
            if (hasNormal)
                sb.Append("    float raw_ndl = dot(sn, lightnormal);\n    float ndl = max(raw_ndl, 0.0);\n");
            else
                sb.Append("    float raw_ndl = lightnormal.z;\n    float ndl = clamp(lightnormal.z, 0.0, 1.0);\n");
            sb.Append("    vec3 col = albedo * (lm * ndl);\n");
            if (hasGloss)
            {
                sb.Append("    vec4 gtex = texture(gloss_tex, ").Append(uvExpr).Append(");\n");
                sb.Append("    if (gtex.r + gtex.g + gtex.b > 0.0) {\n");
                sb.Append("        vec3 eye_ts = normalize(v_eye_ts);\n");
                sb.Append(hasNormal
                    ? "        float rdotv = 2.0 * raw_ndl * dot(sn, eye_ts) - dot(lightnormal, eye_ts);\n"
                    : "        float rdotv = 2.0 * raw_ndl * eye_ts.z - dot(lightnormal, eye_ts);\n");
                sb.Append("        if (rdotv > 0.0) {\n");
                sb.Append("            float spec = pow(min(rdotv, 1.0), 1.0 + (8.0 * dp_gloss_exponent_mod - 1.0) * gtex.a);\n");
                sb.Append("            col += lm * (spec * dp_gloss_intensity_mod) * gtex.rgb;\n");
                sb.Append("        }\n");
                sb.Append("    }\n");
            }
        }
        else
        {
            sb.Append("    vec3 col = albedo * (lm * (lightmap_scale * world_lightmap_scale));\n");
        }

        if (hasGlow)
            sb.Append("    col += texture(glow_tex, ").Append(uvExpr).Append(").rgb * glow_scale;\n");

        sb.Append("    ALBEDO = clamp(col * map_tint, vec3(0.0), vec3(1.0));\n");
        if (translucent)
            sb.Append("    ALPHA = base.a;\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>
    /// Compile-time specialized Tier 1 (<c>DlightUnshaded</c>) world shader: handles packed dynamic lights and
    /// all live debug lighting overrides while still stripping unused companion samplers/branches per material.
    /// </summary>
    private static string BuildDlightShaderCode(uint mask)
    {
        bool hasDeluxe     = (mask & SpecHasDeluxe) != 0;
        bool hasNormal     = (mask & SpecHasNormal) != 0;
        bool normRg        = hasNormal && (mask & SpecNormRg) != 0;
        bool hasGloss      = (mask & SpecHasGloss) != 0;
        bool hasGlow       = (mask & SpecHasGlow) != 0;
        bool hasReflect    = (mask & SpecHasReflect) != 0;
        bool vertexLit     = (mask & SpecVertexLit) != 0;
        bool hasUvScale    = (mask & SpecHasUvScale) != 0;
        bool masked        = (mask & SpecMasked) != 0;
        bool translucent   = (mask & SpecTranslucent) != 0;
        bool polyOffset    = (mask & SpecPolygonOffset) != 0;

        var sb = new System.Text.StringBuilder(2400);
        sb.Append("// VortexArena specialized lightmap shader (Tier 1 dlight/debug unshaded). Generated in C#.\n");
        sb.Append("shader_type spatial;\n");
        sb.Append("render_mode unshaded, cull_back, depth_draw_opaque;\n\n");

        sb.Append("uniform sampler2D albedo_tex : hint_default_white, filter_linear_mipmap_anisotropic;\n");
        if (!vertexLit)
            sb.Append("uniform sampler2D lightmap_tex : hint_default_white;\n");
        if (hasDeluxe)
            sb.Append("uniform sampler2D deluxemap_tex : hint_default_black;\n");
        if (hasNormal)
            sb.Append("uniform sampler2D normal_tex : filter_linear_mipmap_anisotropic;\n");
        if (hasGloss)
        {
            sb.Append("uniform sampler2D gloss_tex : hint_default_black;\n");
            sb.Append("uniform float dp_gloss_exponent_mod = 1.0;\n");
            sb.Append("uniform float dp_gloss_intensity_mod = 1.0;\n");
        }
        if (hasGlow)
        {
            sb.Append("uniform sampler2D glow_tex : hint_default_black;\n");
            sb.Append("uniform float glow_scale = 1.0;\n");
        }
        if (hasReflect)
        {
            sb.Append("uniform sampler2D reflect_mask : hint_default_black, filter_linear_mipmap_anisotropic;\n");
            sb.Append("uniform samplerCube reflect_cube : filter_linear_mipmap;\n");
        }
        sb.Append("uniform float lightmap_scale = 2.0;\n");
        if (masked)
            sb.Append("uniform float alpha_cutoff = 0.0;\n");
        if (hasUvScale)
            sb.Append("uniform vec2 albedo_uv_scale = vec2(1.0, 1.0);\n");

        sb.Append("global uniform vec3 map_tint;\n");
        sb.Append("global uniform float world_dlight;\n");
        sb.Append("global uniform float world_lightmap_scale;\n");
        sb.Append("global uniform float deluxe_enabled;\n");
        sb.Append("global uniform float world_nolightmaps;\n");
        sb.Append("global uniform float world_gamma_space;\n");
        sb.Append("global uniform float dp_usenormalmap;\n\n");

        if (hasUvScale) sb.Append("varying vec2 v_uv;\n");
        if (vertexLit) sb.Append("varying vec3 v_color;\n");
        if (hasDeluxe)
        {
            sb.Append("varying vec3 v_tangent;\n");
            sb.Append("varying vec3 v_binormal;\n");
            sb.Append("varying vec3 v_normal;\n");
            if (hasGloss) sb.Append("varying vec3 v_eye_ts;\n");
        }

        sb.Append(hasGloss
            ? VortexArena.Game.Client.DpDynamicLightBuffer.ShaderDecl
            : VortexArena.Game.Client.DpDynamicLightBuffer.ShaderDeclNoGloss);
        sb.Append(VortexArena.Formats.Materials.DpColour.DebugLightingShader);

        bool needVertex = polyOffset || hasUvScale || vertexLit || hasDeluxe;
        if (needVertex)
        {
            sb.Append("\nvoid vertex() {\n");
            if (polyOffset)
            {
                sb.Append("    POSITION = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);\n");
                sb.Append("    POSITION.z = min(POSITION.w, POSITION.z + 0.000001 * POSITION.w);\n");
            }
            if (hasUvScale) sb.Append("    v_uv = UV * albedo_uv_scale;\n");
            if (vertexLit) sb.Append("    v_color = COLOR.rgb;\n");
            if (hasDeluxe)
            {
                sb.Append("    v_tangent = TANGENT;\n");
                sb.Append("    v_binormal = -BINORMAL;\n");
                sb.Append("    v_normal = NORMAL;\n");
                if (hasGloss)
                {
                    sb.Append("    vec3 eye_m = transpose(mat3(MODEL_MATRIX)) * (INV_VIEW_MATRIX[3].xyz - (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz);\n");
                    sb.Append("    v_eye_ts = vec3(dot(eye_m, TANGENT), -dot(eye_m, BINORMAL), dot(eye_m, NORMAL));\n");
                }
            }
            sb.Append("}\n");
        }

        string uvExpr = hasUvScale ? "v_uv" : "UV";
        sb.Append("\nvoid fragment() {\n");
        if (masked || translucent)
        {
            sb.Append("    vec4 base = texture(albedo_tex, ").Append(uvExpr).Append(");\n");
            if (masked)
                sb.Append("    if (alpha_cutoff > 0.0 && base.a < alpha_cutoff) { discard; }\n");
            sb.Append("    vec3 albedo = base.rgb;\n");
        }
        else
        {
            sb.Append("    vec3 albedo = texture(albedo_tex, ").Append(uvExpr).Append(").rgb;\n");
        }
        sb.Append(vertexLit
            ? "    vec3 lm = v_color;\n"
            : "    vec3 lm = texture(lightmap_tex, UV2).rgb;\n");
        sb.Append(hasGlow
            ? "    vec3 glow = texture(glow_tex, " + uvExpr + ").rgb;\n"
            : "    vec3 glow = vec3(0.0);\n");
        sb.Append("    bool gl_lm = world_gamma_space > 1.5 && world_gamma_space < 2.5;\n");
        sb.Append("    if (gl_lm) { albedo = vec3(0.5); glow = vec3(0.0); }\n");

        if (hasNormal)
        {
            if (normRg)
            {
                sb.Append("    vec2 nxy = texture(normal_tex, ").Append(uvExpr).Append(").xy * 2.0 - 1.0;\n");
                sb.Append("    vec3 rts = vec3(nxy, sqrt(max(0.0, 1.0 - dot(nxy, nxy))));\n");
            }
            else
            {
                sb.Append("    vec3 rts = normalize(texture(normal_tex, ").Append(uvExpr).Append(").xyz * 2.0 - 1.0);\n");
            }
        }
        if (hasGloss)
            sb.Append("    vec4 gtex = (world_gamma_space < 1.5) ? texture(gloss_tex, ").Append(uvExpr).Append(") : vec4(0.0);\n");

        sb.Append("    bool need_dlight = dp_dlight_count > 0.5 && world_dlight > 0.0 && native_debug_lighting.x < 0.5;\n");
        sb.Append("    vec3 rn = vec3(0.0, 0.0, 1.0);\n");
        sb.Append(hasReflect
            ? "    rn = " + (hasNormal ? "normalize(TANGENT * rts.x - BINORMAL * rts.y + NORMAL * rts.z);\n" : "normalize(NORMAL);\n")
            : "    if (need_dlight || native_debug_lighting.x > 0.5) { rn = " + (hasNormal ? "normalize(TANGENT * rts.x - BINORMAL * rts.y + NORMAL * rts.z);" : "normalize(NORMAL);") + " }\n");

        if (hasReflect)
        {
            sb.Append("    vec3 rw = (INV_VIEW_MATRIX * vec4(reflect(-VIEW, rn), 0.0)).xyz;\n");
            sb.Append("    albedo += texture(reflect_mask, ").Append(uvExpr).Append(").rgb * texture(reflect_cube, vec3(rw.x, -rw.z, rw.y)).rgb;\n");
        }

        sb.Append("    vec3 spec_accum = vec3(0.0);\n");
        if (hasDeluxe)
        {
            sb.Append("    if (deluxe_enabled > 0.5) {\n");
            sb.Append("        vec3 d = texture(deluxemap_tex, UV2).rgb * 2.0 - 1.0;\n");
            sb.Append("        vec3 lm_ms = vec3(d.x, d.z, -d.y);\n");
            sb.Append("        vec3 lightnormal = normalize(vec3(dot(lm_ms, v_tangent), dot(lm_ms, v_binormal), dot(lm_ms, v_normal)));\n");
            if (hasNormal)
                sb.Append("        vec3 sn = gl_lm ? vec3(0.0, 0.0, 1.0) : rts;\n        float raw_ndl = dot(sn, lightnormal);\n        float diffuse = max(raw_ndl, 0.0);\n");
            else
                sb.Append("        float raw_ndl = lightnormal.z;\n        float diffuse = clamp(lightnormal.z, 0.0, 1.0);\n");
            sb.Append("        lm *= 1.0 / max(0.25, lightnormal.z);\n");
            if (hasGloss)
            {
                sb.Append("        if (world_gamma_space < 1.5 && gtex.r + gtex.g + gtex.b > 0.0) {\n");
                sb.Append("            vec3 eye_ts = normalize(v_eye_ts);\n");
                sb.Append(hasNormal
                    ? "            float rdotv = 2.0 * raw_ndl * dot(sn, eye_ts) - dot(lightnormal, eye_ts);\n"
                    : "            float rdotv = 2.0 * raw_ndl * eye_ts.z - dot(lightnormal, eye_ts);\n");
                sb.Append("            if (rdotv > 0.0) {\n");
                sb.Append("                float spec = pow(min(rdotv, 1.0), 1.0 + (8.0 * dp_gloss_exponent_mod - 1.0) * gtex.a);\n");
                sb.Append("                spec_accum = lm * spec * gtex.rgb * dp_gloss_intensity_mod;\n");
                sb.Append("            }\n");
                sb.Append("        }\n");
            }
            sb.Append("        lm *= diffuse;\n");
            sb.Append("    }\n");
        }

        sb.Append("    float lm_mul = lightmap_scale * world_lightmap_scale;\n");
        sb.Append("    lm *= lm_mul;\n");
        sb.Append("    lm = mix(lm, vec3(1.0), world_nolightmaps);\n");
        sb.Append("    spec_accum *= 1.0 - world_nolightmaps;\n");
        sb.Append("    if (native_debug_lighting.x > 0.5) { lm = vec3(native_debug_light(rn)); spec_accum = vec3(0.0); }\n");
        sb.Append(hasGlow
            ? "    vec3 combined = (albedo * lm + spec_accum * lm_mul + glow * glow_scale) * map_tint;\n"
            : "    vec3 combined = (albedo * lm + spec_accum * lm_mul) * map_tint;\n");
        sb.Append("    vec3 out_col = clamp(combined, vec3(0.0), vec3(1.0));\n");
        sb.Append("    if (need_dlight) {\n");
        sb.Append("        vec3 wpos = (INV_VIEW_MATRIX * vec4(VERTEX, 1.0)).xyz;\n");
        sb.Append("        vec3 wnrm = normalize(mat3(INV_VIEW_MATRIX) * rn);\n");
        if (hasGloss)
        {
            sb.Append("        vec4 light_gloss = (world_gamma_space < 1.5) ? vec4(gtex.rgb * dp_gloss_intensity_mod, 1.0 + (8.0 * dp_gloss_exponent_mod - 1.0) * gtex.a) : vec4(0.0, 0.0, 0.0, 1.0);\n");
            sb.Append("        vec3 wview = normalize(mat3(INV_VIEW_MATRIX) * VIEW);\n");
            sb.Append("        out_col += dp_eval_dlights(wpos, wnrm, wview, albedo * map_tint, light_gloss, dp_usenormalmap, world_dlight);\n");
        }
        else
        {
            sb.Append("        out_col += dp_eval_dlights_nogloss(wpos, wnrm, albedo * map_tint, dp_usenormalmap, world_dlight);\n");
        }
        sb.Append("    }\n");
        sb.Append("    ALBEDO = out_col;\n");
        if (translucent)
            sb.Append("    ALPHA = base.a;\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    private static (Shader Fast, Shader Dlight, Shader Lit) GetSpecTrio(uint mask)
    {
        bool translucent = (mask & SpecTranslucent) != 0;
        bool masked = (mask & SpecMasked) != 0;
        bool polyOffset = (mask & SpecPolygonOffset) != 0;
        bool twoSided = (mask & SpecTwoSided) != 0;
        Shader litBase = translucent ? TranslucentShader : masked ? MaskedShader : Shader;
        bool useSpecDlight = !VortexArena.Game.Client.DpDynamicLightBuffer.UseTierSplit;
        Shader dlightBase = translucent ? UnshadedTranslucentShader : masked ? UnshadedMaskedShader : UnshadedShader;

        lock (_sharedGate)
        {
            if (twoSided)
            {
                litBase = GetTwoSidedLocked(litBase);
                dlightBase = GetTwoSidedLocked(dlightBase);
            }
            Shader lit = polyOffset ? GetDepthBiasedLocked(litBase) : litBase;
            Shader dlight;
            if (useSpecDlight)
            {
                if (!_specDlight.TryGetValue(mask, out Shader? dl))
                {
                    dl = TrackLocked(new Shader { Code = SidedCode(BuildDlightShaderCode(mask), twoSided) }, translucent);
                    _specDlight[mask] = dl;
                }
                dlight = dl;
            }
            else
            {
                dlight = polyOffset ? GetDepthBiasedLocked(dlightBase) : dlightBase;
            }
            if (!_specFast.TryGetValue(mask, out Shader? fast))
            {
                fast = TrackLocked(new Shader { Code = SidedCode(BuildFastShaderCode(mask), twoSided) }, translucent);
                _specFast[mask] = fast;
            }
            return (fast, dlight, lit);
        }
    }

    private static string SidedCode(string code, bool twoSided) => twoSided ? TwoSidedShaderSource.Convert(code) : code;

    /// <summary>Draw <paramref name="material"/> from both sides: its shader says <c>cull none</c>.</summary>
    internal static void ApplyTwoSided(ShaderMaterial material)
        => ApplySpec(material, SpecTwoSided, GetTwoSidedLocked);

    internal static void ApplyPolygonOffset(ShaderMaterial material)
        => ApplySpec(material, SpecPolygonOffset, GetDepthBiasedLocked);

    private static void ApplySpec(ShaderMaterial material, uint spec, System.Func<Shader, Shader> variant)
    {
        if (_matSpecs.TryGetValue(material, out SpecBox? box))
        {
            box.Mask |= spec;
            var (fast, dlight, lit) = GetSpecTrio(box.Mask);
            material.Shader = VortexArena.Game.Client.DpDynamicLightBuffer.SelectShader(fast, dlight, lit, box.WorldCellScoped);
            VortexArena.Game.Client.DpDynamicLightBuffer.Replace(material, fast, dlight, lit, box.WorldCellScoped);
            return;
        }

        Shader original = material.Shader;
        lock (_sharedGate)
        {
            material.Shader = variant(original);
        }
    }

    /// <summary>Shared OPAQUE instance — <see cref="Code"/> with the alpha-test block textually removed
    /// (2026-08-02): a shader that *contains* `discard` is classified alpha-discard by Godot even when the
    /// uniform keeps it dead, which forces the depth prepass to run the fragment shader for ALL world
    /// geometry and weakens early-Z in the main pass. The overwhelming majority of world surfaces have
    /// `alpha_cutoff == 0`, so they now compile a discard-free program; masked surfaces (grates/foliage)
    /// keep it via <see cref="MaskedShader"/>. Locked for the reason spelled out in
    /// <c>PlayerSkinShader.Shader</c>.</summary>
    public static Shader Shader
    {
        get
        {
            lock (_sharedGate)
                return _shared ??= TrackLocked(new Shader { Code = Final(OpaqueCode) });
        }
    }

    /// <summary>The masked (alpha-tested) variant — the original <see cref="Code"/>, whose discard block
    /// keeps grates/foliage in the opaque pass. Chosen by <see cref="MakeMaterial"/> when
    /// <c>alphaCutoff &gt; 0</c>.</summary>
    public static Shader MaskedShader
    {
        get
        {
            lock (_sharedGate)
                return _sharedMasked ??= TrackLocked(new Shader { Code = Final(Code) });
        }
    }

    /// <summary>The opaque source: <see cref="Code"/> minus the alpha-test block (see <see cref="Shader"/>).
    /// Derived textually, like <see cref="TranslucentCode"/>, so the color math can never drift.</summary>
    private static readonly string OpaqueCode = Code.Replace(
        "    if (alpha_cutoff > 0.0 && base.a < alpha_cutoff) {\n        discard;\n    }\n", "");

    /// <summary>
    /// The translucent variant, for alpha-blended world surfaces (Q3 <c>blendFunc blend</c> over a lightmap —
    /// e.g. <c>trak5x/misc-glass</c>). Identical albedo×lightmap colour math to the opaque <see cref="Shader"/>,
    /// but it writes <c>ALPHA = base.a</c> so Godot renders it in the transparent pass and the diffuse texture's
    /// alpha channel drives the see-through. Built once by injecting the alpha write into <see cref="Code"/> so
    /// the colour-space / deluxe / glow math can never drift between the two variants.
    /// </summary>
    public static Shader TranslucentShader
    {
        get
        {
            lock (_sharedGate)
                return _sharedTranslucent ??= TrackLocked(new Shader { Code = Final(TranslucentCode) }, translucent: true);
        }
    }

    /// <summary>The translucent source: the opaque <see cref="Code"/> with a single <c>ALPHA = base.a</c> write
    /// added (the opaque variant deliberately leaves ALPHA unwritten to stay in the opaque pass).</summary>
    private static readonly string TranslucentCode = MakeTranslucent(Code);

    public static Shader UnshadedShader
    {
        get
        {
            lock (_sharedGate)
                return _sharedUnshaded ??= TrackLocked(new Shader { Code = FinalUnshaded(UnshadedOpaqueCode) });
        }
    }

    public static Shader UnshadedMaskedShader
    {
        get
        {
            lock (_sharedGate)
                return _sharedUnshadedMasked ??= TrackLocked(new Shader { Code = FinalUnshaded(UnshadedCode) });
        }
    }

    public static Shader UnshadedTranslucentShader
    {
        get
        {
            lock (_sharedGate)
                return _sharedUnshadedTranslucent ??= TrackLocked(new Shader { Code = FinalUnshaded(UnshadedTranslucentCode) }, translucent: true);
        }
    }

    private static readonly string UnshadedOpaqueCode = UnshadedCode.Replace("\r\n", "\n").Replace(
        "    if (alpha_cutoff > 0.0 && base.a < alpha_cutoff) {\n        discard;\n    }\n", "");

    private static readonly string UnshadedTranslucentCode = UnshadedOpaqueCode.Replace(
        "    ALBEDO = out_col;\n",
        "    ALBEDO = out_col;\n    ALPHA = base.a;\n");

    /// <summary>The source as compiled: <see cref="Code"/> with the DarkPlaces light helpers
    /// (<c>DpLightModel.ShaderFunctions</c>) in place of their marker.</summary>
    internal static string Final(string code) => code.Replace("@@DPLIGHT@@", VortexArena.Formats.Lighting.DpLightModel.ShaderFunctions
        + VortexArena.Formats.Materials.DpColour.DebugLightingShader);

    internal static string FinalUnshaded(string code) => code.Replace("@@DPUNSHADED@@",
        VortexArena.Game.Client.DpDynamicLightBuffer.ShaderDecl
        + VortexArena.Formats.Materials.DpColour.DebugLightingShader);

    /// <summary>The line of <see cref="Code"/> after which the translucent variant writes ALPHA. A constant, and
    /// checked: the replacement used to name a line that a later edit had rewritten, so the variant silently
    /// stayed opaque and lightmapped glass was a solid wall.</summary>
    internal const string TranslucentAnchor = "    ALBEDO = out_albedo;\n";

    internal static string MakeTranslucent(string code)
    {
        // The source is a literal in this file, so its line endings are this file's: a Windows checkout with
        // automatic line-ending conversion gives CRLF, and the anchor (and the discard block below) end in a
        // bare LF. Compared as written, the anchor was "gone", the type initializer threw, and the game
        // started to a grey window. The comparison is made on LF text whatever the checkout did.
        code = code.Replace("\r\n", "\n");
        if (!code.Contains(TranslucentAnchor, System.StringComparison.Ordinal))
            throw new System.InvalidOperationException("LightmapShader: the translucent variant's anchor line is gone from Code.");
        // A blended surface is not alpha-tested: the discard block goes.
        return code.Replace(TranslucentAnchor, TranslucentAnchor +
            "    ALPHA = base.a; // translucent variant (Q3 blendFunc blend): diffuse alpha drives the see-through.\n")
            .Replace("    if (alpha_cutoff > 0.0 && base.a < alpha_cutoff) {\n        discard;\n    }\n", "");
    }

    /// <summary>True if <paramref name="shader"/> is one of the lightmap shader instances (opaque or
    /// translucent). The BSP load tally uses this to recognise a surface that came back on the lightmap path
    /// regardless of transparency variant, so a translucent glass surface is not mistaken for a lightmap-bind
    /// miss (the regression signature the tally guards).</summary>
    public static bool IsLightmapShader(Shader? shader)
    {
        if (shader == null)
            return false;
        lock (_sharedGate)
            return _allShaders.Contains(shader);
    }

    public static bool IsTranslucentShader(Shader? shader)
    {
        if (shader == null)
            return false;
        lock (_sharedGate)
            return _translucentShaders.Contains(shader);
    }

    /// <summary>
    /// Build a <see cref="ShaderMaterial"/> that modulates <paramref name="albedo"/> by
    /// <paramref name="lightmap"/> (sampled via UV2). Either texture may be null; the shader falls back
    /// to white for an unbound sampler. <paramref name="lightmapScale"/> defaults to the Q3 overbright
    /// factor of 2.
    /// </summary>
    // Pure-C# bitflags per LightmapShader material (bit 0 = hasGlow, bit 1 = hasNormal) so MapLoader can
    // tally materials without synchronous RenderingServer GetShaderParameter round-trips.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderMaterial, BoxedByte> _matFlags = new();
    private sealed class BoxedByte { public byte Value; }

    internal static bool HasGlowFlag(ShaderMaterial mat)
        => _matFlags.TryGetValue(mat, out BoxedByte? b) && (b.Value & 1) != 0;

    internal static bool HasNormalFlag(ShaderMaterial mat)
        => _matFlags.TryGetValue(mat, out BoxedByte? b) && (b.Value & 2) != 0;

    public static ShaderMaterial MakeMaterial(
        Texture2D? albedo, Texture2D? lightmap, float lightmapScale = 2.0f,
        Texture2D? deluxemap = null, Vector2? albedoUvScale = null, float alphaCutoff = 0.0f,
        Texture2D? glow = null, float glowScale = 1.0f, bool translucent = false,
        Texture2D? normal = null, Texture2D? gloss = null, Texture2D? reflectMask = null, Cubemap? reflectCube = null,
        Texture2D? deluxemapTangent = null, bool vertexLit = false, bool worldCellScoped = false)
    {
        Vector2 uvScale = albedoUvScale ?? Vector2.One;
        bool normRg = normal != null && AssetSystem.IsRgTexture(normal);
        bool hasReflect = reflectMask != null && reflectCube != null;

        uint mask = 0;
        if (deluxemap != null) mask |= SpecHasDeluxe;
        if (deluxemap != null && deluxemapTangent != null) mask |= SpecTangentDeluxe;
        if (normal != null) mask |= SpecHasNormal;
        if (normRg) mask |= SpecNormRg;
        if (gloss != null) mask |= SpecHasGloss;
        if (glow != null) mask |= SpecHasGlow;
        if (hasReflect) mask |= SpecHasReflect;
        if (vertexLit) mask |= SpecVertexLit;
        if (uvScale != Vector2.One) mask |= SpecHasUvScale;
        if (!translucent && alphaCutoff > 0f) mask |= SpecMasked;
        if (translucent) mask |= SpecTranslucent;

        var (fast, dlight, lit) = GetSpecTrio(mask);
        var mat = new ShaderMaterial
        {
            Shader = VortexArena.Game.Client.DpDynamicLightBuffer.SelectShader(fast, dlight, lit, worldCellScoped),
        };
        _matSpecs.Add(mat, new SpecBox(mask, worldCellScoped));
        VortexArena.Game.Client.DpDynamicLightBuffer.Register(mat, fast, dlight, lit, worldCellScoped);
        if (albedo != null)
            mat.SetShaderParameter(AlbedoUniform, albedo);
        if (lightmap != null)
            mat.SetShaderParameter(LightmapUniform, lightmap);
        if (vertexLit)
            mat.SetShaderParameter(UseVertexColorUniform, true);
        if (deluxemap != null)
        {
            mat.SetShaderParameter(DeluxemapUniform, deluxemap);
            mat.SetShaderParameter(UseDeluxemapUniform, true);
            if (deluxemapTangent != null)
                mat.SetShaderParameter(DeluxemapTangentUniform, deluxemapTangent);
        }
        if (glow != null)
        {
            mat.SetShaderParameter(GlowUniform, glow);
            mat.SetShaderParameter(UseGlowUniform, true);
            mat.SetShaderParameter(GlowScaleUniform, glowScale);
        }
        if (normal != null)
        {
            mat.SetShaderParameter(NormalUniform, normal);
            mat.SetShaderParameter(UseNormalUniform, true);
            if (normRg)
                mat.SetShaderParameter(NormRgUniform, true);
        }
        if (gloss != null)
        {
            mat.SetShaderParameter(GlossUniform, gloss);
            mat.SetShaderParameter(UseGlossUniform, true);
        }
        if (hasReflect)
        {
            mat.SetShaderParameter("reflect_mask", reflectMask!);
            mat.SetShaderParameter("reflect_cube", reflectCube!);
            mat.SetShaderParameter("use_reflect", true);
        }
        mat.SetShaderParameter(LightmapScaleUniform, lightmapScale);
        mat.SetShaderParameter(AlphaCutoffUniform, alphaCutoff);
        mat.SetShaderParameter(AlbedoUvScaleUniform, uvScale);
        byte flags = (byte)((glow != null ? 1 : 0) | (normal != null ? 2 : 0));
        if (flags != 0)
            _matFlags.AddOrUpdate(mat, new BoxedByte { Value = flags });
        return mat;
    }

    /// <summary>
    /// Build a vertex-lit material: <paramref name="albedo"/> modulated by the interpolated mesh
    /// <c>COLOR</c> (the per-vertex RGB q3map2 bakes for surfaces with a negative lightmap index). Mirrors
    /// DP's MODE_VERTEXCOLOR — unshaded, with the same ×<paramref name="lightmapScale"/> overbright and
    /// color-space handling as the lightmap path. The mesh must carry a <c>Color</c> array (white otherwise).
    /// </summary>
    public static ShaderMaterial MakeVertexLitMaterial(Texture2D? albedo, float lightmapScale = 2.0f)
        => MakeMaterial(albedo, null, lightmapScale, vertexLit: true);
}
