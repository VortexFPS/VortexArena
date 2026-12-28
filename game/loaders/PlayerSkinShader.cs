using Godot;

namespace VortexArena.Game.Loaders;

/// <summary>
/// The Darkplaces "skin" material shader: a diffuse surface plus the team-colorable <c>_shirt</c>/<c>_pants</c>
/// masks and the <c>_reflect</c> reflection mask that the channel-suffix companions carry.
///
/// <para>Darkplaces loads, alongside the diffuse, a family of sibling images by filename suffix
/// (<c>darkplaces.txt</c>): <c>_pants</c>/<c>_shirt</c> are <b>greyscale masks additively ("Screen") blended
/// over the diffuse, tinted by the player's pants/shirt color</b> (DP <c>gl_rmain.c</c>
/// <c>Color_Pants</c>/<c>Color_Shirt</c> uniforms over <c>Texture_Pants</c>/<c>Texture_Shirt</c>), and
/// <c>_reflect</c> is a reflection mask that modulates an environment cubemap added to the diffuse
/// (<c>Texture_ReflectMask</c> × <c>Texture_ReflectCube</c> in DP's GLSL). The stock
/// <see cref="StandardMaterial3D"/> can express none of these — two independent tinted additive masks have
/// no slot — so a model that uses them must compile to this dedicated shader.</para>
///
/// <para>The shirt/pants colors are bound as uniforms (<see cref="ShirtColorUniform"/>/
/// <see cref="PantsColorUniform"/>), defaulting to black exactly as DP does when an entity has no colormap
/// (so the masks contribute nothing until a team color is applied). The player renderer can set them per
/// entity from the colormap to drive team coloring; the masks are wired regardless, so they are no longer
/// dropped. The reflection mask drives a metallic-style environment reflection (a true cubemap reflection
/// from <c>dpreflectcube</c> would bind <see cref="ReflectCubeUniform"/>, otherwise the surface reflects the
/// world environment where the mask is bright).</para>
/// </summary>
public static class PlayerSkinShader
{
    // C2 STANDING RULE (godot#105750 / planning/PERFORMANCE_REPORT.md C2): the uniform names below are
    // `static readonly StringName`, not `const string`. Godot's *ShaderParameter / GlobalShaderParameter APIs
    // take a StringName, so a string literal there mints a StringName allocation per call — a GC treadmill if it
    // ever lands in a per-frame path. NEVER pass a string literal to a StringName/NodePath Godot API from a hot
    // path; cache it here. The XG0002 analyzer flags new violations inside _Process/_PhysicsProcess/_Draw.

    /// <summary>Uniform: the diffuse/albedo texture (sampled with UV).</summary>
    public static readonly StringName AlbedoUniform = "albedo_tex";

    /// <summary>Uniform: the <c>_shirt</c> greyscale mask.</summary>
    public static readonly StringName ShirtMaskUniform = "shirt_mask";

    /// <summary>Uniform: the <c>_pants</c> greyscale mask.</summary>
    public static readonly StringName PantsMaskUniform = "pants_mask";

    /// <summary>Uniform: the team shirt color (RGB). Default black = no contribution (DP no-colormap default).</summary>
    public static readonly StringName ShirtColorUniform = "shirt_color";

    /// <summary>Uniform: the team pants color (RGB). Default black = no contribution.</summary>
    public static readonly StringName PantsColorUniform = "pants_color";

    /// <summary>Uniform: the <c>_reflect</c> reflection mask (greyscale, modulates the environment reflection).</summary>
    public static readonly StringName ReflectMaskUniform = "reflect_mask";

    /// <summary>Uniform: optional explicit reflection cubemap (<c>dpreflectcube</c>); unbound → world environment.</summary>
    public static readonly StringName ReflectCubeUniform = "reflect_cube";

    /// <summary>Uniform: scalar reflection strength applied through the mask (0..1).</summary>
    public static readonly StringName ReflectStrengthUniform = "reflect_strength";

    /// <summary>Uniform: the <c>_glow</c>/<c>_luma</c> emission map (added unlit).</summary>
    public static readonly StringName GlowUniform = "glow_tex";

    /// <summary>Instance uniform: per-entity albedo tint (DP <c>colormod</c>); default white = identity.</summary>
    public static readonly StringName ColormodUniform = "colormod";

    /// <summary>Instance uniform: per-entity glow/emission tint (DP <c>glowmod</c>); default white.</summary>
    public static readonly StringName GlowmodUniform = "glowmod";

    /// <summary>Instance uniform: 1 = light this instance from the lightgrid sample (DP model lighting)
    /// instead of Godot's scene lights. Default 0 = the PBR path (also the no-grid-map fallback).</summary>
    public static readonly StringName GridLitUniform = "grid_lit";

    /// <summary>Instance uniform: the PER-ENTITY ambient RGB (lobe 2). Carries the CPU lightgrid sample when
    /// the map has no GPU grid texture, and the dynamic-light probe's ambient term when it does.</summary>
    public static readonly StringName GridAmbientUniform = "grid_ambient";

    /// <summary>Instance uniform: the PER-ENTITY directed RGB (lobe 2) — drives its N·L lobe AND its specular.</summary>
    public static readonly StringName GridDiffuseUniform = "grid_diffuse";

    /// <summary>Instance uniform: lobe 2's light direction, normalized, GODOT world axes, pointing AT the light.</summary>
    public static readonly StringName GridDirUniform = "grid_dir";

    // ---- F1-B: the global GPU lightgrid (DP mod_q3bsp_lightgrid_texture) ----------------------------------

    /// <summary>Global shader param: the packed lightgrid 3-D texture (see <see cref="LightGridTexture"/>).</summary>
    public static readonly StringName LightGridTexUniform = "lightgrid_tex";

    /// <summary>Global shader param: Godot world position → lightgrid texture coordinate (mat4).</summary>
    public static readonly StringName LightGridMatrixUniform = "lightgrid_matrix";

    /// <summary>Global shader param: <c>(zmin, zmax, scale, enabled)</c> for the grid sample. <c>enabled</c>
    /// 0 means no grid texture is bound and lobe 1 contributes nothing.</summary>
    public static readonly StringName LightGridParamsUniform = "lightgrid_params";

    /// <summary>Global shader param behind <c>r_model_light_gamma</c>: 1 = DP-faithful gamma-space light
    /// response on grid-lit models, 0 = plain linear multiply. Registered/polled by <c>WorldTint</c>.</summary>
    public static readonly StringName ModelLightGammaUniform = "model_light_gamma";

    /// <summary>
    /// Uniform: the DP viewmodel depth-range max (<c>MATERIALFLAG_SHORTDEPTHRANGE</c> /
    /// <c>GL_DepthRange(0, 0.0625)</c>, gl_rmain.c:8581). 1 (default) = full depth range — identity for every
    /// world/player material; <c>ViewModelRenderFx</c> sets 0.0625 on the first-person weapon's own material
    /// duplicates so the gun's depth is compressed into the nearest 1/16 of the depth buffer and it never
    /// clips into world geometry. Shared name with <see cref="Md3MorphShader"/>.
    /// </summary>
    public static readonly StringName ViewmodelDepthRangeUniform = "viewmodel_depth_range";

    /// <summary>
    /// The GDShader source. Lit (the skin reacts to scene lighting like a normal model surface), with the
    /// shirt/pants masks added as tinted terms over the albedo and the reflect mask driving the metallic
    /// channel so Godot's environment reflection shows through where the mask is bright. Optional
    /// normal/roughness(gloss)/glow are honored when their samplers are bound.
    /// </summary>
    public const string Code = @"// VortexArena player-skin shader (Darkplaces _shirt/_pants/_reflect masks). Generated in C#.
shader_type spatial;
// OPAQUE skin. These DP alias-model skins (players + weapon viewmodels) are solid: real translucency comes
// from a shader blendFunc (which compiles elsewhere), never from the diffuse alpha — in DP a model skin's
// alpha channel is a spec/gloss mask, not transparency. We must NOT write ALPHA below: in Godot 4 any
// assignment to ALPHA sets the shader's `uses_alpha` flag, which moves the material into the transparent
// pass (alpha-blended, and with the default depth_draw_opaque it stops writing depth). Depth-write off on a
// self-overlapping mesh lets its own back faces draw over its front faces in submission order — the
// ""I can see vertices through other vertices"" see-through artifact on every weapon model. Leaving ALPHA at
// its default (1.0) keeps the skin opaque with normal depth testing.
render_mode cull_back;

uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
uniform sampler2D shirt_mask : hint_default_black;
uniform sampler2D pants_mask : hint_default_black;
uniform sampler2D reflect_mask : hint_default_black;
uniform sampler2D normal_tex : hint_normal;
uniform bool norm_rg = false;  // BC5/RGTC two-channel normal: reconstruct z = sqrt(1 - x^2 - y^2).
uniform sampler2D gloss_tex : hint_default_white;
uniform sampler2D glow_tex : hint_default_black;
// dpreflectcube (playtest #36): the environment cubemap the _reflect mask gates. DP ADDS mask x cubemap on
// top of the lit diffuse (USEREFLECTCUBE in its GLSL) - the diffuse color always survives. Faces are loaded
// in DP box order (+X -X +Y -Y +Z -Z, QUAKE axes), so the sample direction below converts Godot->Quake.
uniform samplerCube reflect_cube : source_color, hint_default_black;
uniform bool has_shirt = false;
uniform bool has_pants = false;
uniform bool has_normal = false;
uniform bool has_gloss = false;
uniform bool has_glow = false;
uniform bool has_reflect = false;
uniform bool has_reflect_cube = false;
// A legacy session's gloss: the shader's dpglossexponentmod / dpglossintensitymod (see LightmapShader).
uniform float dp_gloss_exponent_mod = 1.0;
uniform float dp_gloss_intensity_mod = 1.0;
// Per-entity tints are instance uniforms so the shared (cached) skin material can still be reused while
// each model instance carries its own colors (set via MeshInstance3D.set_instance_shader_parameter).
// (The indices are the ones the declaration order gave these before they were written out: a mesh that also
// carries a DpSurfaceShader surface shares the instance's slots with it by index.)
instance uniform vec3 shirt_color : source_color, instance_index(0) = vec3(0.0);
instance uniform vec3 pants_color : source_color, instance_index(1) = vec3(0.0);
instance uniform vec3 colormod : source_color, instance_index(2) = vec3(1.0);
instance uniform vec3 glowmod : source_color, instance_index(3) = vec3(1.0);
// Lightgrid model lighting: DP lights every model from the BSP lightgrid -> MODE_LIGHTDIRECTION. When
// grid_lit is on, this branch reproduces that formula and bypasses Godot's scene lights entirely
// (EMISSION-only output):
//    tex x ambient  +  tex x diffuse x max(0,N.L)  +  gloss.rgb x diffuse x pow(max(0,N.H), 1+32*gloss.a)
//    + glow                                            (DP gl_rmain.c R_SetupShader_Surface, glsl default.glsl)
// Values are DP scale (1.0 = grid byte 128) and may exceed 1 — q3map overbright is what turns the near-black
// weapon albedos into readable gunmetal. NOT source_color: the C# side passes raw floats, no sRGB decode.
//
// TWO LOBES (F1-B + N2). The formula above is evaluated for two independent (ambient, diffuse, direction)
// triples and summed:
//   * lobe 1 = the PER-PIXEL sample of the map's baked lightgrid 3-D texture (DP's default
//     mod_q3bsp_lightgrid_texture path). Contributes nothing when no grid texture is bound.
//   * lobe 2 = the PER-ENTITY instance uniforms below. On a map with a grid texture these carry the
//     DYNAMIC-light probe (N2 — the nearest live dlights accumulated into one lobe, the same first-order
//     combine DP's R_CompleteLightPoint does for its LP_DYNLIGHT term); on a map WITHOUT one they carry the
//     CPU lightgrid sample, which is the pre-F1-B behaviour bit for bit.
// One code path serves both, so the no-grid fallback can never drift from the grid path's shading structure.
// 0 = PBR path. 1 = grid-lit IF a grid texture is bound, otherwise fall back to PBR - the default for
// players, items and props, which are attached before the map binds its grid and can have it dropped under
// them by r_model_lightgrid, so ""grid-lit"" has to be a request rather than an assertion. 2 = grid-lit
// unconditionally, for the one caller that always supplies its own lobe-2 terms (the viewmodel CPU sample).
instance uniform float grid_lit : instance_index(4) = 0.0;
// Lobe 2 defaults to NOTHING, not to white. It is additive on top of lobe 1 now, so a grid-lit instance that
// nobody pushes per-entity values to is lit purely by the map's grid — which is the common case after F1-B
// (players, items, gibs). A white default here would flood every such model with full ambient.
instance uniform vec3 grid_ambient : instance_index(5) = vec3(0.0);
instance uniform vec3 grid_diffuse : instance_index(6) = vec3(0.0);
instance uniform vec3 grid_dir : instance_index(7) = vec3(0.0, 1.0, 0.0); // Godot WORLD axes, points AT the light
// (N8) Gameplay rim light: a thin band along the silhouette, coloured by something the player needs to know
// at a glance - a teammate is teal, a powerup carrier pulses. Delivering that through the LIGHTING rather
// than through more HUD is the whole argument for it in a game where target identification happens in a
// fraction of a second. Black (the default) is off, and every driver of it is a cvar, because this is a
// competitive-information change and not a cosmetic one.
instance uniform vec3 rim_color : instance_index(8) = vec3(0.0);
instance uniform float rim_power : instance_index(9) = 2.5;

// ---- F1-B: the map's baked lightgrid as a 3-D texture, sampled PER PIXEL --------------------------------
// The port of DP's MODE_LIGHTGRID (shader_glsl.h:1567-1590). Layout, matrix and encoding are built by
// LightGridTexture.cs — see that file for the block/padding scheme. Three stacked z-blocks: ambient at
// [0,1/3), directed at [1/3,2/3), bent-normal direction at [2/3,1].
// `repeat_disable` is NOT optional: DP relies on clamp-to-edge here, and a repeating grid tiles the map's
// lighting across the whole scene.
global uniform sampler3D lightgrid_tex : filter_linear, repeat_disable;
global uniform mat4 lightgrid_matrix;
// x = z clamp min, y = z clamp max (the first/last DATA slice of block 0 — see below), z = value scale
// (255/128 x r_model_light_scale, matching the CPU path's raw-byte/128 DP scale), w = 1 when a grid is bound.
global uniform vec4 lightgrid_params;
varying vec3 lightgrid_tc;
varying vec3 v_shadowable;   // the lit colour before glow: what a model shadow (r_shadows) darkens
// DP first-person viewmodel depth hack (MATERIALFLAG_SHORTDEPTHRANGE = GL_DepthRange(0, 0.0625),
// gl_rmain.c:6214/8581): RENDER_VIEWMODEL entities compress their depth into the nearest 1/16 of the depth
// buffer with depth TESTING still on — the gun keeps its own self-occlusion but always beats world geometry,
// so it never clips into walls. This is that depth-range max: 1.0 (default) = full range, an IDENTITY remap
// for every world/player material (mix(z, w, 0.0) == z bit-exact). A PLAIN uniform, not an instance uniform:
// ViewModelRenderFx gives the gun its own duplicates of the shared skin materials and sets 0.0625 on those
// (per-instance values proved unreliable for a vertex-stage uniform here; a per-material value is exact and
// the duplicates share this same Shader object, so no new pipelines are introduced).
uniform float viewmodel_depth_range = 1.0;
uniform float reflect_strength = 1.0;
// GPU MD3 vertex-morph (cl_gpu_morph — ModelAnimator.ApplyFrameGpu): frameB position/normal streams ride
// CUSTOM0/CUSTOM1 and morph_amount blends toward them, so a skin-shaded morph model (the CTF flag's team-
// tintable _shirt skin — the r16 4.4ms/frame CPU-rebuild case) animates GPU-side like the Md3MorphShader
// path. Default 0.0 keeps the branch off — every existing shared-skin use renders bit-identically, incl.
// meshes with no CUSTOM arrays. Like viewmodel_depth_range this is a PLAIN per-material uniform (vertex-
// stage instance uniforms are unreliable); ModelAnimator gives each morphing surface its own Duplicate()
// of the resolved skin material (same Shader object — no new pipeline family) and drives the value there.
uniform float morph_amount = 0.0;
// Dynamic scene tint (VortexArena.Game.WorldTint) — a GLOBAL shader parameter applied to every model/skin
// (players, weapon viewmodels, pickups) so the ""everything else"" grade can differ from the whole-map tint.
// Strength is folded in on the C# side; default (1,1,1) is identity. Distinct from the per-entity colormod.
global uniform vec3 entity_tint;
// r_model_light_gamma (experiment A, registered/polled by WorldTint): DP renders models in GAMMA space
// (vid_sRGB 0 — light multiplies the gamma-encoded texel, no tonemap, so displayed brightness scales
// LINEARLY with light). The port is linear end-to-end, which compresses the same math perceptually
// (~L^0.45). 1 = emulate DP: redo the multiply on gamma-encoded values and pre-decode the result so
// Linear tonemap + sRGB encode displays it verbatim. 0 (default — preferred in the r15 playtest A/B)
// = plain linear multiply; the grid shading structure is identical either way.
// 2 = a legacy session (LegacyColour): DarkPlaces' own arithmetic, exactly, on the STORED texel values -
// what vid_sRGB 0 does. Every input that reaches this shader decoded (source_color) is encoded again with the
// exact sRGB curve, the sum is formed as shader_glsl.h MODE_LIGHTGRID forms it, and the result is decoded
// once more so that the output transform shows it unchanged. 3 = the same with every model at full light
// (developer aid: DarkPlaces' r_fullbright).
global uniform float model_light_gamma;
// 1 while a legacy session keeps display values in the 3D buffer (DisplayFramebuffer); 0 = linear light.
global uniform float dp_framebuffer;
// The lightmap intensity of the level (LightmapShader's global); read by the legacy arithmetic only.
global uniform float world_lightmap_scale;
" + VortexArena.Formats.Materials.DpColour.DebugLightingShader + @"

// The exact sRGB curve and its inverse (the pair the output transform uses), valid above 1 as well.
vec3 skin_to_linear(vec3 c) {
    return mix(c * (1.0 / 12.92), pow((max(c, vec3(0.0)) + 0.055) * (1.0 / 1.055), vec3(2.4)), step(vec3(0.04045), c));
}
vec3 skin_to_display(vec3 c) {
#if CURRENT_RENDERER == RENDERER_COMPATIBILITY
    return c;
#else
    return mix(c * 12.92, 1.055 * pow(max(c, vec3(0.0)), vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), c));
#endif
}

// Default shader has NO warp_plane discard so hardware Early-Z rejection stays active on every normal draw.
// Models actively straddling a warpzone portal temporarily swap to WarpClipShader via WarpzoneModels.

void vertex() {
    // GPU MD3 vertex-morph (see morph_amount above): frameA is the mesh's own streams, frameB rides
    // CUSTOM0/1 — identical math to Md3MorphShader.vertex(). Branch-gated on the uniform (dynamically
    // uniform, no divergence cost) so the default-0 case is EXACTLY the pre-morph shader: VERTEX/NORMAL
    // untouched.
    if (morph_amount > 0.0) {
        VERTEX = mix(VERTEX, CUSTOM0.xyz, morph_amount);
        NORMAL = normalize(mix(NORMAL, CUSTOM1.xyz, morph_amount));
    }
    // Custom projection ONLY to remap depth (the DP SHORTDEPTHRANGE viewmodel hack — see
    // viewmodel_depth_range above). Godot 4.3+ uses REVERSED-Z (NDC near = 1, far = 0), so GL's
    // glDepthRange(0, frac) window slice [0, frac] mirrors to [1-frac, 1]: z' = (1-frac)*w + frac*z.
    // At the default frac = 1.0 this is mix(z, w, 0.0) == z — bit-identical to the fixed-function
    // transform, so world/player instances render exactly as before. VERTEX is untouched by the depth
    // remap (morph aside), so view-space lighting in fragment() is unaffected. Viewmodel meshes cast no
    // shadows (the C# side sets CastShadow=Off), so the light-projection shadow pass never sees a
    // compressed depth. Computed from the (possibly morphed) VERTEX.
    POSITION = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);
    POSITION.z = mix(POSITION.z, POSITION.w, 1.0 - viewmodel_depth_range);
    // Lightgrid texture coordinate, from the (possibly morphed) WORLD position — DP computes the same thing
    // in its vertex stage (shader_glsl.h:1344, LightGridTC = LightGridMatrix * Attrib_Position). The matrix
    // already folds in the Quake<->Godot axis swap, so this is one mat4 multiply and nothing per fragment.
    lightgrid_tc = (lightgrid_matrix * vec4((MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz, 1.0)).xyz;
}

void fragment() {
    v_shadowable = vec3(0.0);
    vec4 base = texture(albedo_tex, UV);
    // DP _shirt/_pants: greyscale mask, additively (Screen-ish) blended with the team color tint.
    float shirt = has_shirt ? texture(shirt_mask, UV).r : 0.0;
    float pants = has_pants ? texture(pants_mask, UV).r : 0.0;
    vec3 col = base.rgb + shirt * shirt_color + pants * pants_color;
    // colormod: the per-entity tint DP folds into the lighting term (default white = identity).
    // entity_tint: the global, dynamic scene grade (default white = identity), applied on top.
    vec3 tinted = col * colormod * entity_tint;
    // NOTE: deliberately NOT writing ALPHA — see the opaque-skin note in the render_mode header. base.a is a
    // spec/mask channel here, not transparency, and writing it would force the transparent (no-depth) pass.

    // grid_lit is a REQUEST, not an assertion (see the uniform above): 1 asks for grid lighting and settles
    // for the PBR path when no grid texture is bound, 2 insists because the caller supplies lobe 2 itself.
    // (A legacy session - model_light_gamma above 1.5 - lights every surface of this shader as DarkPlaces
    // does, asked or not: from the level's grid, or at full light on a level that has none.)
    bool grid_on = model_light_gamma > 1.5 || grid_lit > 1.5 || (grid_lit > 0.5 && lightgrid_params.w > 0.5);
    if (native_debug_lighting.x > 0.5) {
        vec3 glow = has_glow ? texture(glow_tex, UV).rgb * glowmod : vec3(0.0);
        float lighting = grid_lit > 2.5 ? 1.0 : native_debug_light(NORMAL);
        if (dp_framebuffer > 0.5) {
            vec3 texel = skin_to_display(base.rgb) + shirt * skin_to_display(shirt_color) + pants * skin_to_display(pants_color);
            vec3 display_glow = has_glow ? texture(glow_tex, UV).rgb * skin_to_display(glowmod) : vec3(0.0);
            EMISSION = clamp(texel * skin_to_display(colormod) * entity_tint * lighting + display_glow, vec3(0.0), vec3(1.0));
        } else {
            EMISSION = tinted * lighting + glow;
        }
        ALBEDO = vec3(0.0);
        ROUGHNESS = 1.0;
        METALLIC = 0.0;
        SPECULAR = 0.0;
    } else if (grid_on) {
        // ---- DP lightgrid model lighting (playtest r14 B/C/A) ----
        // Normal-mapping applied manually: NORMAL_MAP feeds Godot's scene-light path, which this branch
        // bypasses (missing/zero tangents degrade toward the vertex normal — same binding contract as
        // the PBR path's NORMAL_MAP).
        vec3 nrm = normalize(NORMAL);
        if (has_normal) {
            vec3 nm = texture(normal_tex, UV).rgb * 2.0 - 1.0;
            if (norm_rg) { nm.z = sqrt(max(0.0, 1.0 - dot(nm.xy, nm.xy))); }
            nrm = normalize(TANGENT * nm.x + BINORMAL * nm.y + NORMAL * nm.z);
        }
        vec4 gloss_px = has_gloss ? texture(gloss_tex, UV) : vec4(0.0);
        float spec_pow = 1.0 + 32.0 * gloss_px.a;
        bool dp_mode = model_light_gamma > 1.5;

        // ---- lobe 1: the per-pixel lightgrid texture sample (F1-B) ----
        // Zero when no grid is bound (lightgrid_params.w == 0), so the whole lobe folds away and this is
        // exactly the lobe-2-only shading the pre-F1-B build did.
        vec3 amb1 = vec3(0.0), dif1 = vec3(0.0);
        float ndl1 = 0.0, spc1 = 0.0;
        vec3 l1 = vec3(0.0, 1.0, 0.0);
        bool has_l1 = false;
        if (lightgrid_params.w > 0.5) {
            vec3 LGTC = vec3(lightgrid_tc.xy, clamp(lightgrid_tc.z, lightgrid_params.x, lightgrid_params.y));
            amb1 = texture(lightgrid_tex, LGTC).rgb * lightgrid_params.z;
            dif1 = texture(lightgrid_tex, LGTC + vec3(0.0, 0.0, 0.3333333)).rgb * lightgrid_params.z;
            vec3 dq = texture(lightgrid_tex, LGTC + vec3(0.0, 0.0, 0.6666667)).rgb * 2.0 - 1.0;
            vec3 dw = vec3(dq.x, dq.z, -dq.y);
            if (dot(dw, dw) > 1e-6) {
                l1 = normalize((VIEW_MATRIX * vec4(dw, 0.0)).xyz);
                has_l1 = true;
                ndl1 = max(dot(nrm, l1), 0.0);
                if (!dp_mode && has_gloss) {
                    spc1 = pow(max(dot(nrm, normalize(l1 + VIEW)), 0.0), spec_pow);
                }
            }
        }

        // ---- lobe 2: the per-entity instance uniforms ----
        vec3 ldir = normalize((VIEW_MATRIX * vec4(grid_dir, 0.0)).xyz);
        float ndl = max(dot(nrm, ldir), 0.0);
        float spec = (!dp_mode && has_gloss) ? pow(max(dot(nrm, normalize(ldir + VIEW)), 0.0), spec_pow) : 0.0;

        vec3 lit;
        vec3 light_albedo = vec3(0.0);   // what the engine's lights multiply; nothing unless set below
        if (dp_mode) {
            vec3 d_tex = skin_to_display(base.rgb);
            if (has_shirt && shirt > 0.0) { d_tex += shirt * skin_to_display(shirt_color); }
            if (has_pants && pants > 0.0) { d_tex += pants * skin_to_display(pants_color); }
            if (has_reflect && has_reflect_cube) {
                vec3 rdir = reflect(-VIEW, nrm);
                vec3 rworld = normalize((INV_VIEW_MATRIX * vec4(rdir, 0.0)).xyz);
                d_tex += texture(reflect_mask, UV).rgb * skin_to_display(texture(reflect_cube, vec3(rworld.x, -rworld.z, rworld.y)).rgb);
            }
            vec3 d_mod = (colormod == vec3(1.0) ? vec3(1.0) : skin_to_display(colormod)) * entity_tint;
            vec3 d_glow = has_glow ? texture(glow_tex, UV).rgb * (glowmod == vec3(1.0) ? vec3(1.0) : skin_to_display(glowmod)) : vec3(0.0);
            vec3 res;
            bool no_grid = lightgrid_params.w < 0.5 && grid_lit < 1.5;
            if (model_light_gamma > 2.5 || grid_lit > 2.5 || no_grid) {
                res = d_tex * d_mod + d_glow;
            } else {
                vec3 spec_term = vec3(0.0);
                if (has_gloss) {
                    float e_pow = 1.0 + (32.0 * dp_gloss_exponent_mod * 0.25 - 1.0) * gloss_px.a;
                    float s1 = has_l1 ? pow(clamp(dot(reflect(l1, nrm), -VIEW), 0.0, 1.0), e_pow) : 0.0;
                    float s2 = dot(grid_diffuse, grid_diffuse) > 0.0
                        ? pow(clamp(dot(reflect(ldir, nrm), -VIEW), 0.0, 1.0), e_pow) : 0.0;
                    spec_term = gloss_px.rgb * dp_gloss_intensity_mod * (dif1 * s1 + grid_diffuse * s2);
                }
                res = (d_tex * d_mod * (amb1 + grid_ambient + dif1 * ndl1 + grid_diffuse * ndl)
                    + spec_term) * world_lightmap_scale + d_glow;
            }
            res = clamp(res, vec3(0.0), vec3(1.0));
            if (dp_framebuffer > 0.5) {
                lit = res;
                if (!(model_light_gamma > 2.5 || grid_lit > 2.5 || no_grid)) { light_albedo = d_tex * d_mod; }
                v_shadowable = clamp(res - d_glow, vec3(0.0), vec3(1.0));
            } else {
#if CURRENT_RENDERER == RENDERER_COMPATIBILITY
                lit = res;
#else
                lit = skin_to_linear(res);
#endif
            }
        } else if (model_light_gamma > 0.5) {
            vec3 glow = has_glow ? texture(glow_tex, UV).rgb * glowmod : vec3(0.0);
            vec3 g_tex = pow(max(tinted, vec3(0.0)), vec3(1.0 / 2.2));
            vec3 g_gloss = pow(max(gloss_px.rgb, vec3(0.0)), vec3(1.0 / 2.2));
            vec3 g_glow = pow(max(glow, vec3(0.0)), vec3(1.0 / 2.2));
            vec3 res_g = g_tex * (amb1 + grid_ambient)
                       + g_tex * (dif1 * ndl1 + grid_diffuse * ndl)
                       + g_gloss * (dif1 * spc1 + grid_diffuse * spec) + g_glow;
            lit = pow(clamp(res_g, vec3(0.0), vec3(1.0)), vec3(2.2));
        } else {
            vec3 glow = has_glow ? texture(glow_tex, UV).rgb * glowmod : vec3(0.0);
            lit = tinted * (amb1 + grid_ambient)
                + tinted * (dif1 * ndl1 + grid_diffuse * ndl)
                + gloss_px.rgb * (dif1 * spc1 + grid_diffuse * spec) + glow;
        }
        if (dot(rim_color, rim_color) > 0.0) {
            lit += rim_color * pow(1.0 - max(dot(nrm, VIEW), 0.0), rim_power);
        }

        // EMISSION-only output: scene lights must not double-light the grid-lit surface. (In a legacy
        // session on display values the dynamic lights are DarkPlaces' own additive pass: light_albedo.)
        ALBEDO = light_albedo;
        ROUGHNESS = 1.0;
        METALLIC = 0.0;
        SPECULAR = 0.0;
        EMISSION = lit;
    } else {
        // ---- PBR path (grid off / no lightgrid on the map): the pre-r14 look. ----
        ALBEDO = tinted;

        if (has_normal) {
            vec3 nmap = texture(normal_tex, UV).rgb;
            if (norm_rg) {
                // Reconstruct the encoded [0,1] blue so Godot's NORMAL_MAP decode sees a full vector.
                vec2 xy = nmap.rg * 2.0 - 1.0;
                nmap.b = sqrt(max(0.0, 1.0 - dot(xy, xy))) * 0.5 + 0.5;
            }
            NORMAL_MAP = nmap;
        }

        // Resolve roughness/metallic locally (avoid reading write-only builtins), then assign once.
        float rough = has_gloss ? (1.0 - texture(gloss_tex, UV).g) : 1.0; // gloss is the inverse of roughness
        float metal = 0.0;
        vec3 reflect_add = vec3(0.0);
        if (has_reflect) {
            float m = texture(reflect_mask, UV).r * reflect_strength;
            if (has_reflect_cube) {
                // DP USEREFLECTCUBE (playtest #36): reflection = ReflectMask x ReflectCube(reflected view dir),
                // ADDED over the lit diffuse - it never replaces the base color. (The old METALLIC=m routing
                // ZEROED the diffuse albedo where the mask was bright - PBR metals have no diffuse - which
                // desaturated every weapon: the ""lacking color"" report.) Reflect in view space, take the
                // direction to Godot world space, then convert Godot(Y-up) -> Quake(Z-up) axes because the cube
                // faces are authored/loaded in DP box order.
                vec3 vdir = reflect(-VIEW, NORMAL);
                vec3 wdir = normalize((INV_VIEW_MATRIX * vec4(vdir, 0.0)).xyz);
                vec3 qdir = vec3(wdir.x, -wdir.z, wdir.y);
                reflect_add = texture(reflect_cube, qdir).rgb * m;
                rough = mix(rough, 0.3, m * 0.5); // a mild sheen; the diffuse keeps its full contribution
            } else {
                // No cubemap resolved: a restrained metallic sheen approximation. Kept well below 1 so the
                // albedo still contributes (full metalness was the color-killer).
                metal = m * 0.35;
                rough = mix(rough, 0.2, m);
                SPECULAR = mix(0.5, 1.0, m);
            }
        }
        ROUGHNESS = rough;
        METALLIC = metal;

        // (N8) Rim light on the PBR fallback path too, so a map with no light grid still gets it.
        vec3 rim = vec3(0.0);
        if (dot(rim_color, rim_color) > 0.0) {
            vec3 rim_n = has_normal ? NORMAL : normalize(NORMAL);
            rim = rim_color * pow(1.0 - max(dot(rim_n, VIEW), 0.0), rim_power);
        }

        // Emission composes the additive cubemap reflection with the _glow map (DP adds both over the lit surface).
        vec3 emis = reflect_add + rim;
        if (has_glow) {
            // glowmod: per-entity glow tint (DP render_glowmod); viewmodels/players use the pants color.
            emis += texture(glow_tex, UV).rgb * glowmod;
        }
        EMISSION = emis;
    }
}
";

    /// <summary>
    /// Fast unshaded GDShader for models when <c>DisplayFramebuffer.Active</c> is true and no shadow-casting lights
    /// or model shadows are active. Samples <c>albedo_tex</c> and <c>reflect_cube</c> raw (matching DarkPlaces
    /// <c>vid_sRGB 0</c>, eliminating per-pixel <c>pow()</c> round-trips), skips unused masks/gloss/rim terms,
    /// eliminates the duplicate 4th lightgrid sample, and evaluates up to 32 packed dynamic lights via
    /// <see cref="VortexArena.Game.Client.DpDynamicLightBuffer"/>. Declares the exact same uniforms and instance
    /// indices as <see cref="Code"/> for live hot-swapping.
    /// </summary>
    public const string UnshadedCode = @"// VortexArena player-skin shader (unshaded + raw DP display sampling + packed dlights). Generated in C#.
shader_type spatial;
render_mode unshaded, cull_back;

uniform sampler2D albedo_tex : hint_default_white, filter_linear_mipmap_anisotropic;
uniform sampler2D shirt_mask : hint_default_black;
uniform sampler2D pants_mask : hint_default_black;
uniform sampler2D reflect_mask : hint_default_black;
uniform sampler2D normal_tex : hint_normal;
uniform bool norm_rg = false;
uniform sampler2D gloss_tex : hint_default_white;
uniform sampler2D glow_tex : hint_default_black;
uniform samplerCube reflect_cube : hint_default_black;
uniform bool has_shirt = false;
uniform bool has_pants = false;
uniform bool has_normal = false;
uniform bool has_gloss = false;
uniform bool has_glow = false;
uniform bool has_reflect = false;
uniform bool has_reflect_cube = false;
uniform float dp_gloss_exponent_mod = 1.0;
uniform float dp_gloss_intensity_mod = 1.0;

instance uniform vec3 shirt_color : source_color, instance_index(0) = vec3(0.0);
instance uniform vec3 pants_color : source_color, instance_index(1) = vec3(0.0);
instance uniform vec3 colormod : source_color, instance_index(2) = vec3(1.0);
instance uniform vec3 glowmod : source_color, instance_index(3) = vec3(1.0);
instance uniform float grid_lit : instance_index(4) = 0.0;
instance uniform vec3 grid_ambient : instance_index(5) = vec3(0.0);
instance uniform vec3 grid_diffuse : instance_index(6) = vec3(0.0);
instance uniform vec3 grid_dir : instance_index(7) = vec3(0.0, 1.0, 0.0);
instance uniform vec3 rim_color : instance_index(8) = vec3(0.0);
instance uniform float rim_power : instance_index(9) = 2.5;

global uniform sampler3D lightgrid_tex : filter_linear, repeat_disable;
global uniform mat4 lightgrid_matrix;
global uniform vec4 lightgrid_params;
varying vec3 lightgrid_tc;

uniform float viewmodel_depth_range = 1.0;
uniform float reflect_strength = 1.0;
uniform float morph_amount = 0.0;

global uniform vec3 entity_tint;
global uniform float model_light_gamma;
global uniform float dp_framebuffer;
global uniform float world_lightmap_scale;
global uniform float dp_usenormalmap;
" + VortexArena.Formats.Materials.DpColour.DebugLightingShader + VortexArena.Game.Client.DpDynamicLightBuffer.ShaderDecl + @"

vec3 skin_to_display(vec3 c) {
    return mix(c * 12.92, 1.055 * pow(max(c, vec3(0.0)), vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), c));
}

void vertex() {
    if (morph_amount > 0.0) {
        VERTEX = mix(VERTEX, CUSTOM0.xyz, morph_amount);
        NORMAL = normalize(mix(NORMAL, CUSTOM1.xyz, morph_amount));
    }
    POSITION = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);
    POSITION.z = mix(POSITION.z, POSITION.w, 1.0 - viewmodel_depth_range);
    lightgrid_tc = (lightgrid_matrix * vec4((MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz, 1.0)).xyz;
}

void fragment() {
    vec3 d_tex = texture(albedo_tex, UV).rgb;
    if (has_shirt) {
        float shirt = texture(shirt_mask, UV).r;
        if (shirt > 0.0) { d_tex += shirt * skin_to_display(shirt_color); }
    }
    if (has_pants) {
        float pants = texture(pants_mask, UV).r;
        if (pants > 0.0) { d_tex += pants * skin_to_display(pants_color); }
    }
    vec3 d_mod = (colormod == vec3(1.0) ? vec3(1.0) : skin_to_display(colormod)) * entity_tint;
    vec3 d_glow = has_glow ? texture(glow_tex, UV).rgb * (glowmod == vec3(1.0) ? vec3(1.0) : skin_to_display(glowmod)) : vec3(0.0);

    if (native_debug_lighting.x > 0.5) {
        float lighting = grid_lit > 2.5 ? 1.0 : native_debug_light(NORMAL);
        ALBEDO = clamp(d_tex * d_mod * lighting + d_glow, vec3(0.0), vec3(1.0));
    } else {
        vec3 nrm = normalize(NORMAL);
        if (has_normal) {
            vec3 nm = texture(normal_tex, UV).rgb * 2.0 - 1.0;
            if (norm_rg) { nm.z = sqrt(max(0.0, 1.0 - dot(nm.xy, nm.xy))); }
            nrm = normalize(TANGENT * nm.x + BINORMAL * nm.y + NORMAL * nm.z);
        }
        if (has_reflect && has_reflect_cube) {
            vec3 rdir = reflect(-VIEW, nrm);
            vec3 rworld = normalize((INV_VIEW_MATRIX * vec4(rdir, 0.0)).xyz);
            d_tex += texture(reflect_mask, UV).rgb * texture(reflect_cube, vec3(rworld.x, -rworld.z, rworld.y)).rgb;
        }
        vec3 base_albedo = d_tex * d_mod;
        bool no_grid = lightgrid_params.w < 0.5 && grid_lit < 1.5;
        bool fullbright = model_light_gamma > 2.5 || grid_lit > 2.5 || no_grid;
        vec3 res;
        if (fullbright) {
            res = base_albedo + d_glow;
        } else {
            vec3 amb1 = vec3(0.0), dif1 = vec3(0.0);
            float ndl1 = 0.0;
            vec3 l1 = vec3(0.0, 1.0, 0.0);
            bool has_l1 = false;
            if (lightgrid_params.w > 0.5) {
                vec3 LGTC = vec3(lightgrid_tc.xy, clamp(lightgrid_tc.z, lightgrid_params.x, lightgrid_params.y));
                amb1 = texture(lightgrid_tex, LGTC).rgb * lightgrid_params.z;
                dif1 = texture(lightgrid_tex, LGTC + vec3(0.0, 0.0, 0.3333333)).rgb * lightgrid_params.z;
                vec3 dq = texture(lightgrid_tex, LGTC + vec3(0.0, 0.0, 0.6666667)).rgb * 2.0 - 1.0;
                vec3 dw = vec3(dq.x, dq.z, -dq.y);
                if (dot(dw, dw) > 1e-6) {
                    l1 = normalize((VIEW_MATRIX * vec4(dw, 0.0)).xyz);
                    has_l1 = true;
                    ndl1 = max(dot(nrm, l1), 0.0);
                }
            }
            bool has_lobe2_dif = dot(grid_diffuse, grid_diffuse) > 0.0;
            vec3 ldir = vec3(0.0, 1.0, 0.0);
            float ndl = 0.0;
            if (has_lobe2_dif) {
                ldir = normalize((VIEW_MATRIX * vec4(grid_dir, 0.0)).xyz);
                ndl = max(dot(nrm, ldir), 0.0);
            }
            vec3 spec_term = vec3(0.0);
            if (has_gloss) {
                vec4 gloss_px = texture(gloss_tex, UV);
                if (dot(gloss_px.rgb, gloss_px.rgb) > 0.0) {
                    float e_pow = 1.0 + (32.0 * dp_gloss_exponent_mod * 0.25 - 1.0) * gloss_px.a;
                    float rv1 = has_l1 ? dot(reflect(l1, nrm), -VIEW) : 0.0;
                    float s1 = rv1 > 0.0 ? pow(min(rv1, 1.0), e_pow) : 0.0;
                    float rv2 = has_lobe2_dif ? dot(reflect(ldir, nrm), -VIEW) : 0.0;
                    float s2 = rv2 > 0.0 ? pow(min(rv2, 1.0), e_pow) : 0.0;
                    spec_term = gloss_px.rgb * dp_gloss_intensity_mod * (dif1 * s1 + grid_diffuse * s2);
                }
            }
            res = (base_albedo * (amb1 + grid_ambient + dif1 * ndl1 + grid_diffuse * ndl)
                + spec_term) * world_lightmap_scale + d_glow;
        }
        vec3 lit = clamp(res, vec3(0.0), vec3(1.0));
        if (dot(rim_color, rim_color) > 0.0) {
            lit += rim_color * pow(1.0 - max(dot(nrm, VIEW), 0.0), rim_power);
        }
        if (!fullbright && dp_dlight_count > 0.5) {
            vec3 wpos = (INV_VIEW_MATRIX * vec4(VERTEX, 1.0)).xyz;
            vec3 wnrm = normalize(mat3(INV_VIEW_MATRIX) * normalize(NORMAL));
            vec3 wview = normalize(mat3(INV_VIEW_MATRIX) * VIEW);
            lit += dp_eval_dlights(wpos, wnrm, wview, base_albedo, vec4(0.0, 0.0, 0.0, 1.0), dp_usenormalmap, 1.0);
        }
        ALBEDO = lit;
    }
}
";

    private static Shader? _shared;
    private static Shader? _sharedUnshaded;
    private static Shader? _warpClipLit;
    private static Shader? _warpClipUnshaded;

    /// <summary>The shared <see cref="Shader"/> instance compiled from <see cref="Code"/>.</summary>
    private static readonly object _sharedGate = new();
    private static readonly System.Collections.Generic.Dictionary<uint, Shader> _specFast = new();
    private static readonly System.Collections.Generic.HashSet<Shader> _allShaders = new();

    private const uint SkinHasShirt       = 1u << 0;
    private const uint SkinHasPants       = 1u << 1;
    private const uint SkinHasNormal      = 1u << 2;
    private const uint SkinNormRg         = 1u << 3;
    private const uint SkinHasGloss       = 1u << 4;
    private const uint SkinHasGlow        = 1u << 5;
    private const uint SkinHasReflectCube = 1u << 6;
    private const uint SkinViewmodelDepth = 1u << 7;

    private static Shader TrackLocked(Shader shader)
    {
        _allShaders.Add(shader);
        return shader;
    }

    private static string BuildSpecializedSkinCode(uint mask, bool withDlightsAndDebug)
    {
        bool hasShirt   = (mask & SkinHasShirt) != 0;
        bool hasPants   = (mask & SkinHasPants) != 0;
        bool hasNormal  = (mask & SkinHasNormal) != 0;
        bool normRg     = hasNormal && (mask & SkinNormRg) != 0;
        bool hasGloss   = (mask & SkinHasGloss) != 0;
        bool hasGlow    = (mask & SkinHasGlow) != 0;
        bool hasReflect = (mask & SkinHasReflectCube) != 0;
        bool vmDepth    = (mask & SkinViewmodelDepth) != 0;

        var sb = new System.Text.StringBuilder(2600);
        sb.Append(withDlightsAndDebug
            ? "// VortexArena specialized player-skin shader (Tier 1 dlight/debug unshaded). Generated in C#.\n"
            : "// VortexArena specialized player-skin shader (Tier 0 zero-dlight). Generated in C#.\n");
        sb.Append("shader_type spatial;\nrender_mode unshaded, cull_back;\n\n");

        sb.Append("uniform sampler2D albedo_tex : hint_default_white, filter_linear_mipmap_anisotropic;\n");
        if (hasShirt) sb.Append("uniform sampler2D shirt_mask : hint_default_black;\n");
        if (hasPants) sb.Append("uniform sampler2D pants_mask : hint_default_black;\n");
        if (hasNormal) sb.Append("uniform sampler2D normal_tex : hint_normal;\n");
        if (hasGloss)
        {
            sb.Append("uniform sampler2D gloss_tex : hint_default_white;\n");
            sb.Append("uniform float dp_gloss_exponent_mod = 1.0;\n");
            sb.Append("uniform float dp_gloss_intensity_mod = 1.0;\n");
        }
        if (hasGlow) sb.Append("uniform sampler2D glow_tex : hint_default_black;\n");
        if (hasReflect)
        {
            sb.Append("uniform sampler2D reflect_mask : hint_default_black;\n");
            sb.Append("uniform samplerCube reflect_cube : hint_default_black;\n");
        }
        if (vmDepth) sb.Append("uniform float viewmodel_depth_range = 1.0;\n");
        sb.Append("uniform float morph_amount = 0.0;\n\n");

        // Keep all 10 instance uniform slots at fixed indices so tier swaps & multi-surface meshes stay aligned.
        sb.Append("instance uniform vec3 shirt_color : source_color, instance_index(0) = vec3(0.0);\n");
        sb.Append("instance uniform vec3 pants_color : source_color, instance_index(1) = vec3(0.0);\n");
        sb.Append("instance uniform vec3 colormod : source_color, instance_index(2) = vec3(1.0);\n");
        sb.Append("instance uniform vec3 glowmod : source_color, instance_index(3) = vec3(1.0);\n");
        sb.Append("instance uniform float grid_lit : instance_index(4) = 0.0;\n");
        sb.Append("instance uniform vec3 grid_ambient : instance_index(5) = vec3(0.0);\n");
        sb.Append("instance uniform vec3 grid_diffuse : instance_index(6) = vec3(0.0);\n");
        sb.Append("instance uniform vec3 grid_dir : instance_index(7) = vec3(0.0, 1.0, 0.0);\n");
        sb.Append("instance uniform vec3 rim_color : instance_index(8) = vec3(0.0);\n");
        sb.Append("instance uniform float rim_power : instance_index(9) = 2.5;\n\n");

        sb.Append("global uniform sampler3D lightgrid_tex : filter_linear, repeat_disable;\n");
        sb.Append("global uniform mat4 lightgrid_matrix;\n");
        sb.Append("global uniform vec4 lightgrid_params;\n");
        sb.Append("varying vec3 lightgrid_tc;\n");
        sb.Append("global uniform vec3 entity_tint;\n");
        sb.Append("global uniform float world_lightmap_scale;\n");
        if (withDlightsAndDebug)
        {
            sb.Append("global uniform float model_light_gamma;\n");
            sb.Append("global uniform float dp_usenormalmap;\n");
            sb.Append(VortexArena.Formats.Materials.DpColour.DebugLightingShader);
            sb.Append(VortexArena.Game.Client.DpDynamicLightBuffer.ShaderDecl);
        }

        sb.Append("\nvec3 skin_to_display(vec3 c) {\n");
        sb.Append("    return mix(c * 12.92, 1.055 * pow(max(c, vec3(0.0)), vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), c));\n");
        sb.Append("}\n\n");

        sb.Append("void vertex() {\n");
        sb.Append("    if (morph_amount > 0.0) {\n");
        sb.Append("        VERTEX = mix(VERTEX, CUSTOM0.xyz, morph_amount);\n");
        sb.Append("        NORMAL = normalize(mix(NORMAL, CUSTOM1.xyz, morph_amount));\n");
        sb.Append("    }\n");
        if (vmDepth)
        {
            sb.Append("    POSITION = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);\n");
            sb.Append("    POSITION.z = mix(POSITION.z, POSITION.w, 1.0 - viewmodel_depth_range);\n");
        }
        sb.Append("    lightgrid_tc = (lightgrid_matrix * vec4((MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz, 1.0)).xyz;\n");
        sb.Append("}\n\n");

        sb.Append("void fragment() {\n");
        sb.Append("    vec3 d_tex = texture(albedo_tex, UV).rgb;\n");
        if (hasShirt)
            sb.Append("    float shirt = texture(shirt_mask, UV).r; if (shirt > 0.0) { d_tex += shirt * skin_to_display(shirt_color); }\n");
        if (hasPants)
            sb.Append("    float pants = texture(pants_mask, UV).r; if (pants > 0.0) { d_tex += pants * skin_to_display(pants_color); }\n");
        sb.Append("    vec3 d_mod = (colormod == vec3(1.0) ? vec3(1.0) : skin_to_display(colormod)) * entity_tint;\n");
        sb.Append(hasGlow
            ? "    vec3 d_glow = texture(glow_tex, UV).rgb * (glowmod == vec3(1.0) ? vec3(1.0) : skin_to_display(glowmod));\n"
            : "    vec3 d_glow = vec3(0.0);\n");

        if (withDlightsAndDebug)
        {
            sb.Append("    if (native_debug_lighting.x > 0.5) {\n");
            sb.Append("        float lighting = grid_lit > 2.5 ? 1.0 : native_debug_light(NORMAL);\n");
            sb.Append("        ALBEDO = clamp(d_tex * d_mod * lighting + d_glow, vec3(0.0), vec3(1.0));\n");
            sb.Append("    } else {\n");
        }

        if (hasNormal)
        {
            if (normRg)
            {
                sb.Append("    vec2 nxy = texture(normal_tex, UV).xy * 2.0 - 1.0;\n");
                sb.Append("    vec3 nm = vec3(nxy, sqrt(max(0.0, 1.0 - dot(nxy, nxy))));\n");
            }
            else
            {
                sb.Append("    vec3 nm = texture(normal_tex, UV).rgb * 2.0 - 1.0;\n");
            }
            sb.Append("    vec3 nrm = normalize(TANGENT * nm.x + BINORMAL * nm.y + NORMAL * nm.z);\n");
        }
        else
        {
            sb.Append("    vec3 nrm = normalize(NORMAL);\n");
        }

        if (hasReflect)
        {
            sb.Append("    vec3 rworld = normalize((INV_VIEW_MATRIX * vec4(reflect(-VIEW, nrm), 0.0)).xyz);\n");
            sb.Append("    d_tex += texture(reflect_mask, UV).rgb * texture(reflect_cube, vec3(rworld.x, -rworld.z, rworld.y)).rgb;\n");
        }

        sb.Append("    vec3 base_albedo = d_tex * d_mod;\n");
        sb.Append("    bool no_grid = lightgrid_params.w < 0.5 && grid_lit < 1.5;\n");
        sb.Append(withDlightsAndDebug
            ? "    bool fullbright = model_light_gamma > 2.5 || grid_lit > 2.5 || no_grid;\n"
            : "    bool fullbright = grid_lit > 2.5 || no_grid;\n");
        sb.Append("    vec3 res;\n");
        sb.Append("    if (fullbright) {\n");
        sb.Append("        res = base_albedo + d_glow;\n");
        sb.Append("    } else {\n");
        sb.Append("        vec3 amb1 = vec3(0.0), dif1 = vec3(0.0);\n");
        sb.Append("        float ndl1 = 0.0;\n");
        if (hasGloss) sb.Append("        vec3 l1 = vec3(0.0, 1.0, 0.0); bool has_l1 = false; float raw_ndl1 = 0.0;\n");
        sb.Append("        if (lightgrid_params.w > 0.5) {\n");
        sb.Append("            vec3 lgtc = vec3(lightgrid_tc.xy, clamp(lightgrid_tc.z, lightgrid_params.x, lightgrid_params.y));\n");
        sb.Append("            amb1 = texture(lightgrid_tex, lgtc).rgb * lightgrid_params.z;\n");
        sb.Append("            dif1 = texture(lightgrid_tex, lgtc + vec3(0.0, 0.0, 0.3333333)).rgb * lightgrid_params.z;\n");
        sb.Append("            vec3 dq = texture(lightgrid_tex, lgtc + vec3(0.0, 0.0, 0.6666667)).rgb * 2.0 - 1.0;\n");
        sb.Append("            vec3 dw = vec3(dq.x, dq.z, -dq.y);\n");
        sb.Append("            if (dot(dw, dw) > 1e-6) {\n");
        sb.Append(hasGloss
            ? "                l1 = normalize((VIEW_MATRIX * vec4(dw, 0.0)).xyz); has_l1 = true; raw_ndl1 = dot(nrm, l1); ndl1 = max(raw_ndl1, 0.0);\n"
            : "                vec3 l1 = normalize((VIEW_MATRIX * vec4(dw, 0.0)).xyz); ndl1 = max(dot(nrm, l1), 0.0);\n");
        sb.Append("            }\n");
        sb.Append("        }\n");
        sb.Append("        bool has_lobe2_dif = dot(grid_diffuse, grid_diffuse) > 0.0;\n");
        sb.Append("        float ndl = 0.0;\n");
        if (hasGloss) sb.Append("        vec3 ldir = vec3(0.0, 1.0, 0.0); float raw_ndl2 = 0.0;\n");
        sb.Append("        if (has_lobe2_dif) {\n");
        sb.Append(hasGloss
            ? "            ldir = normalize((VIEW_MATRIX * vec4(grid_dir, 0.0)).xyz); raw_ndl2 = dot(nrm, ldir); ndl = max(raw_ndl2, 0.0);\n"
            : "            vec3 ldir = normalize((VIEW_MATRIX * vec4(grid_dir, 0.0)).xyz); ndl = max(dot(nrm, ldir), 0.0);\n");
        sb.Append("        }\n");
        if (hasGloss)
        {
            sb.Append("        vec3 spec_term = vec3(0.0);\n");
            sb.Append("        vec4 gloss_px = texture(gloss_tex, UV);\n");
            sb.Append("        if (gloss_px.r + gloss_px.g + gloss_px.b > 0.0) {\n");
            sb.Append("            float e_pow = 1.0 + (8.0 * dp_gloss_exponent_mod - 1.0) * gloss_px.a;\n");
            sb.Append("            float ndv = dot(nrm, VIEW);\n");
            sb.Append("            float rv1 = has_l1 ? (2.0 * raw_ndl1 * ndv - dot(l1, VIEW)) : 0.0;\n");
            sb.Append("            float s1 = rv1 > 0.0 ? pow(min(rv1, 1.0), e_pow) : 0.0;\n");
            sb.Append("            float rv2 = has_lobe2_dif ? (2.0 * raw_ndl2 * ndv - dot(ldir, VIEW)) : 0.0;\n");
            sb.Append("            float s2 = rv2 > 0.0 ? pow(min(rv2, 1.0), e_pow) : 0.0;\n");
            sb.Append("            spec_term = gloss_px.rgb * dp_gloss_intensity_mod * (dif1 * s1 + grid_diffuse * s2);\n");
            sb.Append("        }\n");
            sb.Append("        res = (base_albedo * (amb1 + grid_ambient + dif1 * ndl1 + grid_diffuse * ndl) + spec_term) * world_lightmap_scale + d_glow;\n");
        }
        else
        {
            sb.Append("        res = base_albedo * ((amb1 + grid_ambient + dif1 * ndl1 + grid_diffuse * ndl) * world_lightmap_scale) + d_glow;\n");
        }
        sb.Append("    }\n");
        sb.Append("    vec3 lit = clamp(res, vec3(0.0), vec3(1.0));\n");
        sb.Append("    if (rim_color.r + rim_color.g + rim_color.b > 0.0) {\n");
        sb.Append("        lit += rim_color * pow(1.0 - max(dot(nrm, VIEW), 0.0), rim_power);\n");
        sb.Append("    }\n");
        if (withDlightsAndDebug)
        {
            sb.Append("    if (!fullbright && dp_dlight_count > 0.5) {\n");
            sb.Append("        vec3 wpos = (INV_VIEW_MATRIX * vec4(VERTEX, 1.0)).xyz;\n");
            sb.Append("        vec3 wnrm = normalize(mat3(INV_VIEW_MATRIX) * normalize(NORMAL));\n");
            sb.Append("        vec3 wview = normalize(mat3(INV_VIEW_MATRIX) * VIEW);\n");
            sb.Append("        lit += dp_eval_dlights(wpos, wnrm, wview, base_albedo, vec4(0.0, 0.0, 0.0, 1.0), dp_usenormalmap, 1.0);\n");
            sb.Append("    }\n");
            sb.Append("    ALBEDO = lit;\n    }\n");
        }
        else
        {
            sb.Append("    ALBEDO = lit;\n");
        }
        sb.Append("}\n");
        return sb.ToString();
    }

    private static (Shader Fast, Shader Dlight, Shader Lit) GetSpecTrio(uint mask)
    {
        Shader lit = Shader;
        // Tier 1 uses the single shared UnshadedShader (pre-warmed in GpuWarmPass) so dynamic lights never
        // compile a storm of distinct specialized Tier 1 pipelines mid-match.
        Shader dlight = UnshadedShader;
        lock (_sharedGate)
        {
            if (!_specFast.TryGetValue(mask, out Shader? fast))
            {
                fast = TrackLocked(new Shader { Code = BuildSpecializedSkinCode(mask, withDlightsAndDebug: false) });
                _specFast[mask] = fast;
            }
            return (fast, dlight, lit);
        }
    }

    /// <summary>
    /// The light() of a skin while the 3D buffer holds display values (appended when the shader is first made in
    /// that state): DarkPlaces' light pass, shader_glsl.h MODE_LIGHTSOURCE - the light's colour times its
    /// falloff times (ambient + diffuse * N.L), which the engine multiplies by ALBEDO (the texel times
    /// colormod) and adds to the buffer - and the model shadows of r_shadows on the directional light.
    /// Without it the engine's own diffuse model and its falloff window would light a model differently
    /// from the wall beside it.
    /// </summary>
    public const string DarkPlacesLightCode = VortexArena.Formats.Lighting.DpLightModel.ShaderFunctions + @"
global uniform float dp_usenormalmap;
global uniform float dp_model_shadow;
void light() {
    if (!LIGHT_IS_DIRECTIONAL) {
        vec3 scales = dp_light_scales(SPECULAR_AMOUNT);
        if (dp_usenormalmap < 0.5) { scales = vec3(scales.x + scales.y, 0.0, 0.0); }
        float ndotl = clamp(dot(normalize(NORMAL), normalize(LIGHT)), 0.0, 1.0);
        DIFFUSE_LIGHT += LIGHT_COLOR * (dp_light_att(ATTENUATION) * (scales.x + scales.y * ndotl) * 0.31830989);
    } else if (dp_model_shadow > 0.0) {
        SPECULAR_LIGHT -= v_shadowable * (dp_model_shadow * (1.0 - clamp(ATTENUATION, 0.0, 1.0)));
    }
}
";

    internal static string ActiveCode => VortexArena.Game.Client.DisplayFramebuffer.Active ? Code + DarkPlacesLightCode : Code;

    public static Shader Shader
    {
        get
        {
            lock (_sharedGate)
                return _shared ??= TrackLocked(new Shader { Code = ActiveCode });
        }
    }

    public static Shader UnshadedShader
    {
        get
        {
            lock (_sharedGate)
                return _sharedUnshaded ??= TrackLocked(new Shader { Code = UnshadedCode });
        }
    }

    /// <summary>Warpzone-clipping variant matching the active unshaded/lit tier, used ONLY on meshes straddling a warpzone.</summary>
    public static Shader GetWarpClipShader(bool unshaded, Shader? of = null)
    {
        lock (_sharedGate)
        {
            if (ForgeSkinShader.IsForge(of, out var cover))
                return Forge(unshaded, cover, clip: true);
            if (of != null && (of == _cutoutLit || of == _cutoutFast || of == _cutoutClipLit || of == _cutoutClipFast))
                return unshaded
                    ? _cutoutClipFast ??= WithCoverage(InjectWarpClip(UnshadedCode))
                    : _cutoutClipLit ??= WithCoverage(InjectWarpClip(ActiveCode));
            if (unshaded)
                return _warpClipUnshaded ??= TrackLocked(new Shader { Code = InjectWarpClip(UnshadedCode) });
            return _warpClipLit ??= TrackLocked(new Shader
            {
                Code = InjectWarpClip(VortexArena.Game.Client.DisplayFramebuffer.Active ? Code + DarkPlacesLightCode : Code),
            });
        }
    }

    private static Shader Forge(bool unshaded, ForgeSkinShader.Cover cover, bool clip = false) =>
        ForgeSkinShader.Get(unshaded, clip, cover, code => TrackLocked(new Shader { Code = code }), InjectWarpClip);

    /// <summary>The unshaded in-game shaders of Player Forge characters, to compile while a map loads.</summary>
    internal static Shader[] ForgeShaders(bool clip)
    {
        lock (_sharedGate)
            return Array.ConvertAll(Enum.GetValues<ForgeSkinShader.Cover>(), cover => Forge(unshaded: true, cover, clip));
    }

    private static string InjectWarpClip(string code) => code
        .Replace("void vertex() {",
            "instance uniform vec4 warp_plane : instance_index(10) = vec4(0.0);\nvarying float warp_distance;\nvoid vertex() {")
        .Replace("    POSITION = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);",
            "    warp_distance = dot(warp_plane, MODEL_MATRIX * vec4(VERTEX, 1.0));\n    POSITION = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);")
        .Replace("void fragment() {",
            "void fragment() {\n    if (warp_distance < 0.0) { discard; }");

    /// <summary>True if <paramref name="shader"/> is any lit, unshaded, or specialized <see cref="PlayerSkinShader"/>.</summary>
    public static bool IsPlayerSkinShader(Shader? shader)
    {
        if (shader is null) return false;
        lock (_sharedGate)
            return _allShaders.Contains(shader);
    }

    /// <summary>Build a skin <see cref="ShaderMaterial"/> on the active unshaded/lit path and register it for live mode swaps.</summary>
    public static ShaderMaterial CreateMaterial(string? resourceName = null)
    {
        Shader lit = Shader;
        Shader unshaded = UnshadedShader;
        var mat = new ShaderMaterial
        {
            Shader = VortexArena.Game.Client.DpDynamicLightBuffer.SelectShader(unshaded, unshaded, lit),
        };
        if (!string.IsNullOrEmpty(resourceName))
            mat.ResourceName = resourceName;
        VortexArena.Game.Client.DpDynamicLightBuffer.Register(mat, unshaded, unshaded, lit);
        return mat;
    }

    // Only Forge cutout materials carry coverage in diffuse alpha. Keep the regular opaque
    // shaders and their early depth tests unchanged for every other model.
    private static Shader? _cutoutLit, _cutoutFast, _cutoutClipLit, _cutoutClipFast;
    private static Shader WithCoverage(string code) => TrackLocked(new Shader
    {
        Code = code.Replace("cull_back", "cull_disabled").Replace("void fragment() {",
            "void fragment() {\n    if (texture(albedo_tex, UV).a < 0.4) discard;")
    });

    /// <summary>Upgrade a configured skin material to compile-time specialized Tier 0/1 shaders matching its
    /// static feature flags (<c>has_shirt</c>, <c>has_pants</c>, <c>has_normal</c>, <c>norm_rg</c>,
    /// <c>has_gloss</c>, <c>has_glow</c>, <c>has_reflect_cube</c>, <c>viewmodel_depth_range</c>).</summary>
    public static void FinalizeMaterial(ShaderMaterial material)
    {
        if (material is null) return;
        if (material.ResourceName.StartsWith("models/player/vfcut_", System.StringComparison.Ordinal))
        {
            lock (_sharedGate)
            {
                var cutLit = _cutoutLit ??= WithCoverage(ActiveCode);
                var cutFast = _cutoutFast ??= WithCoverage(UnshadedCode);
                material.Shader = VortexArena.Game.Client.DpDynamicLightBuffer.SelectShader(cutFast, cutFast, cutLit);
                VortexArena.Game.Client.DpDynamicLightBuffer.Replace(material, cutFast, cutFast, cutLit);
            }
            return;
        }
        if (ForgeSkinShader.Owns(material.ResourceName))
        {
            lock (_sharedGate)
            {
                var cover = ForgeSkinShader.Covers(material.ResourceName);
                Shader forgeFast = Forge(unshaded: true, cover), forgeLit = Forge(unshaded: false, cover);
                material.Shader = VortexArena.Game.Client.DpDynamicLightBuffer.SelectShader(forgeFast, forgeFast, forgeLit);
                VortexArena.Game.Client.DpDynamicLightBuffer.Replace(material, forgeFast, forgeFast, forgeLit);
            }
            return;
        }
        uint mask = 0;
        if (material.GetShaderParameter("has_shirt").AsBool()) mask |= SkinHasShirt;
        if (material.GetShaderParameter("has_pants").AsBool()) mask |= SkinHasPants;
        if (material.GetShaderParameter("has_normal").AsBool()) mask |= SkinHasNormal;
        if (material.GetShaderParameter("norm_rg").AsBool()) mask |= SkinNormRg;
        if (material.GetShaderParameter("has_gloss").AsBool()) mask |= SkinHasGloss;
        if (material.GetShaderParameter("has_glow").AsBool()) mask |= SkinHasGlow;
        if (material.GetShaderParameter("has_reflect").AsBool() && material.GetShaderParameter("has_reflect_cube").AsBool())
            mask |= SkinHasReflectCube;
        Variant depthVar = material.GetShaderParameter(ViewmodelDepthRangeUniform);
        if (depthVar.VariantType != Variant.Type.Nil && depthVar.AsSingle() < 0.999f)
            mask |= SkinViewmodelDepth;

        var (fast, dlight, lit) = GetSpecTrio(mask);
        material.Shader = VortexArena.Game.Client.DpDynamicLightBuffer.SelectShader(fast, dlight, lit);
        VortexArena.Game.Client.DpDynamicLightBuffer.Replace(material, fast, dlight, lit);
    }

    /// <summary>Register a duplicated skin material (e.g. viewmodel depth duplicate) for live unshaded/lit swaps.</summary>
    public static void RegisterDynamicLightSwap(ShaderMaterial material)
        => FinalizeMaterial(material);
}
