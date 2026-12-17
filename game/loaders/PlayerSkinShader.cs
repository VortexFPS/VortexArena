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

// Zero plane disables clipping for ordinary draws. Evaluate after skinning/morphing.
instance uniform vec4 warp_plane : instance_index(10) = vec4(0.0);
varying float warp_distance;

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
    warp_distance = dot(warp_plane, MODEL_MATRIX * vec4(VERTEX, 1.0));
    POSITION = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);
    POSITION.z = mix(POSITION.z, POSITION.w, 1.0 - viewmodel_depth_range);
    // Lightgrid texture coordinate, from the (possibly morphed) WORLD position — DP computes the same thing
    // in its vertex stage (shader_glsl.h:1344, LightGridTC = LightGridMatrix * Attrib_Position). The matrix
    // already folds in the Quake<->Godot axis swap, so this is one mat4 multiply and nothing per fragment.
    lightgrid_tc = (lightgrid_matrix * vec4((MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz, 1.0)).xyz;
}

void fragment() {
    if (warp_distance < 0.0) { discard; }
    v_shadowable = vec3(0.0);
    vec4 base = texture(albedo_tex, UV);
    // DP _shirt/_pants: greyscale mask, additively (Screen-ish) blended with the team color tint.
    float shirt = texture(shirt_mask, UV).r;
    float pants = texture(pants_mask, UV).r;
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
        vec3 glow = has_glow ? texture(glow_tex, UV).rgb * glowmod : vec3(0.0);

        // ---- lobe 1: the per-pixel lightgrid texture sample (F1-B) ----
        // Zero when no grid is bound (lightgrid_params.w == 0), so the whole lobe folds away and this is
        // exactly the lobe-2-only shading the pre-F1-B build did.
        vec3 amb1 = vec3(0.0), dif1 = vec3(0.0);
        float ndl1 = 0.0, spc1 = 0.0;
        if (lightgrid_params.w > 0.5) {
            // Clamp z into block 0's DATA range before the +1/3 and +2/3 offsets, so all three samples stay
            // inside their own block. DP only clamps the TOP (min(z, 1/3), shader_glsl.h:1573) and leans on
            // clamp-to-edge for the rest — which is correct for the base sample but lets a position BELOW the
            // grid shift the offset samples into the wrong block. Clamping both ends costs nothing and cannot
            // be wrong: outside the grid we land on the neutral padding slices (black light, no direction),
            // which is DP's intended ""the grid does not cover this"" degradation.
            vec3 LGTC = vec3(lightgrid_tc.xy, clamp(lightgrid_tc.z, lightgrid_params.x, lightgrid_params.y));
            amb1 = texture(lightgrid_tex, LGTC).rgb * lightgrid_params.z;
            dif1 = texture(lightgrid_tex, LGTC + vec3(0.0, 0.0, 0.3333333)).rgb * lightgrid_params.z;
            // The direction is stored in QUAKE axes as x*127+127; decode, then swap to Godot
            // (godot = (qx, qz, -qy), the Coords.ToGodot mapping).
            vec3 dq = texture(lightgrid_tex, LGTC + vec3(0.0, 0.0, 0.6666667)).rgb * 2.0 - 1.0;
            vec3 dw = vec3(dq.x, dq.z, -dq.y);
            // A padding/unlit cell decodes to ~0; normalize() of that is a NaN that would blacken the pixel.
            if (dot(dw, dw) > 1e-6) {
                vec3 l1 = normalize((VIEW_MATRIX * vec4(dw, 0.0)).xyz);
                ndl1 = max(dot(nrm, l1), 0.0);
                spc1 = pow(max(dot(nrm, normalize(l1 + VIEW)), 0.0), spec_pow);
            }
        }

        // ---- lobe 2: the per-entity instance uniforms ----
        // On a grid-texture map this is the dynamic-light probe (N2); otherwise it is the CPU grid sample.
        // DP specular: Blinn half-vector against the light direction, exponent
        // 1 + r_shadow_glossexponent(32) * gloss.a, colored by gloss.rgb x the directed term
        // (default.glsl MODE_LIGHTDIRECTION; no N.L gate — DP has none, the high exponent handles it).
        vec3 ldir = normalize((VIEW_MATRIX * vec4(grid_dir, 0.0)).xyz);
        float ndl = max(dot(nrm, ldir), 0.0);
        float spec = pow(max(dot(nrm, normalize(ldir + VIEW)), 0.0), spec_pow);

        vec3 lit;
        vec3 light_albedo = vec3(0.0);   // what the engine's lights multiply; nothing unless set below
        if (model_light_gamma > 1.5) {
            // DarkPlaces, vid_sRGB 0 (shader_glsl.h, MODE_LIGHTGRID; gl_rmain.c R_UpdateCurrentTexture):
            //   diffusetex = texel + pants * Color_Pants + shirt * Color_Shirt  [+ reflectmask * reflectcube]
            //   color = diffusetex * Color_Diffuse * (ambientcolor + diffuse * lightcolor)
            //         + glosstex.rgb * Color_Specular * specular * lightcolor + glowtex * Color_Glow
            // with Color_Diffuse = colormod * 2, Color_Specular = 2 (both twos are in lightgrid_params.z),
            // Color_Glow = glowmod, diffuse = sat(dot(N, L)), and - r_shadow_glossexact 1 -
            //   specular = pow(sat(dot(reflect(L, N), -eye)), 1 + (32 * dpglossexponentmod * 0.25 - 1) * glosstex.a),
            // Color_Specular also times dpglossintensitymod.
            vec3 d_tex = skin_to_display(base.rgb) + shirt * skin_to_display(shirt_color) + pants * skin_to_display(pants_color);
            if (has_reflect && has_reflect_cube) {
                vec3 rdir = reflect(-VIEW, nrm);
                vec3 rworld = normalize((INV_VIEW_MATRIX * vec4(rdir, 0.0)).xyz);
                d_tex += texture(reflect_mask, UV).rgb * skin_to_display(texture(reflect_cube, vec3(rworld.x, -rworld.z, rworld.y)).rgb);
            }
            vec3 d_mod = skin_to_display(colormod) * entity_tint;
            vec3 d_glow = has_glow ? texture(glow_tex, UV).rgb * skin_to_display(glowmod) : vec3(0.0);
            vec3 res;
            // A level without a light grid is drawn at full light (r_shadow.c R_CompleteLightPoint, the unlit-map case).
            bool no_grid = lightgrid_params.w < 0.5 && grid_lit < 1.5;
            if (model_light_gamma > 2.5 || grid_lit > 2.5 || no_grid) {
                // EF_FULLBRIGHT / RF_FULLBRIGHT / r_fullbright: MODE_FLATCOLOR, Color_Ambient = colormod.
                res = d_tex * d_mod + d_glow;
            } else {
                float e_pow = 1.0 + (32.0 * dp_gloss_exponent_mod * 0.25 - 1.0) * gloss_px.a;
                float s1 = 0.0;
                if (lightgrid_params.w > 0.5) {
                    vec3 dq2 = texture(lightgrid_tex, vec3(lightgrid_tc.xy, clamp(lightgrid_tc.z, lightgrid_params.x, lightgrid_params.y)) + vec3(0.0, 0.0, 0.6666667)).rgb * 2.0 - 1.0;
                    vec3 dw2 = vec3(dq2.x, dq2.z, -dq2.y);
                    if (dot(dw2, dw2) > 1e-6) {
                        vec3 l2 = normalize((VIEW_MATRIX * vec4(dw2, 0.0)).xyz);
                        s1 = pow(clamp(dot(reflect(l2, nrm), -VIEW), 0.0, 1.0), e_pow);
                    }
                }
                float s2 = pow(clamp(dot(reflect(ldir, nrm), -VIEW), 0.0, 1.0), e_pow);
                // world_lightmap_scale: r_refdef.scene.lightmapintensity, which DarkPlaces multiplies by the
                // value of light style 0 (1.03125 for the usual m) - it scales the grid light of a model
                // exactly as it scales a wall's lightmap (render_lightmap_diffuse / _specular).
                res = (d_tex * d_mod * (amb1 + grid_ambient + dif1 * ndl1 + grid_diffuse * ndl)
                    + gloss_px.rgb * dp_gloss_intensity_mod * (dif1 * s1 + grid_diffuse * s2)) * world_lightmap_scale + d_glow;
            }
            res = clamp(res, vec3(0.0), vec3(1.0));
            if (dp_framebuffer > 0.5) {
                // The buffer holds display values: the result is written as it is, and a dynamic light adds
                // diffusetex * colormod * light to it there, as DarkPlaces' light pass does. A full-bright
                // entity takes no light (render_rtlight_disabled).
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
            // Gamma-faithful (A): rebuild the authored gamma texels ((a*b)^(1/g) == a^(1/g)*b^(1/g), so the
            // tint factors survive re-encoding), run DP's multiply there, clamp to displayable range (DP's
            // framebuffer saturates — overbright clips to white, no bloom), then pre-decode so the Linear
            // tonemap + output sRGB encode round-trips back to exactly this value on screen.
            vec3 g_tex = pow(max(tinted, vec3(0.0)), vec3(1.0 / 2.2));
            vec3 g_gloss = pow(max(gloss_px.rgb, vec3(0.0)), vec3(1.0 / 2.2));
            vec3 g_glow = pow(max(glow, vec3(0.0)), vec3(1.0 / 2.2));
            vec3 res_g = g_tex * (amb1 + grid_ambient)
                       + g_tex * (dif1 * ndl1 + grid_diffuse * ndl)
                       + g_gloss * (dif1 * spc1 + grid_diffuse * spec) + g_glow;
            lit = pow(clamp(res_g, vec3(0.0), vec3(1.0)), vec3(2.2));
        } else {
            // Linear variant (r_model_light_gamma 0): same structure, straight multiply in linear space.
            lit = tinted * (amb1 + grid_ambient)
                + tinted * (dif1 * ndl1 + grid_diffuse * ndl)
                + gloss_px.rgb * (dif1 * spc1 + grid_diffuse * spec) + glow;
        }
        // (N8) Rim: brightest where the surface turns away from the eye. Added AFTER the light terms so it
        // survives a dark room - the entire point is that it is readable when the model is not.
        lit += rim_color * pow(1.0 - max(dot(nrm, VIEW), 0.0), rim_power);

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
        vec3 rim_n = has_normal ? NORMAL : normalize(NORMAL);
        vec3 rim = rim_color * pow(1.0 - max(dot(rim_n, VIEW), 0.0), rim_power);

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

    private static Shader? _shared;

    /// <summary>The shared <see cref="Shader"/> instance compiled from <see cref="Code"/>.</summary>
    private static readonly object _sharedGate = new();

    /// <summary>
    /// The shared <see cref="Shader"/> instance compiled from <see cref="Code"/>.
    ///
    /// <para>Locked, not <c>??=</c>. The menu warm resolves materials on a streamer worker, and a stock
    /// player model reaches TryBuildSkinMaterial there — so this can be FIRST TOUCHED off the main thread
    /// while a match touches it on the main thread over the same AssetSystem. Unguarded, two Shader objects
    /// get compiled, half the skin materials bind each, Godot compiles a duplicate pipeline set that
    /// GpuWarmPass's pre-warm misses, and one Shader leaks. The non-volatile field could also publish the
    /// reference before the Code setter's effects were visible, yielding a material bound to an empty
    /// shader and then cached permanently.</para>
    /// </summary>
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

    public static Shader Shader
    {
        get
        {
            lock (_sharedGate)
                return _shared ??= new Shader { Code = VortexArena.Game.Client.DisplayFramebuffer.Active ? Code + DarkPlacesLightCode : Code };
        }
    }
}
