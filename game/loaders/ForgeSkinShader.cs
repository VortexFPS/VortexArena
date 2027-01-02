using System;
using System.Globalization;
using System.Threading.Tasks;
using Godot;
using VortexArena.Formats.Vfs;
using VortexArena.Game.Client;

namespace VortexArena.Game.Loaders;

/// <summary>
/// The material of Player Forge characters. Ordinary DarkPlaces skins carry a colour, a gloss picture and one
/// light direction; these carry occlusion, roughness and metalness, close-up detail tiles and a reflected
/// studio. The light itself comes from the same places as for every other model (the level's light grid, the
/// entity's own terms, the packed dynamic lights), so a Forge character is never brighter or darker than its
/// neighbours. Uniform names and instance indices match <see cref="PlayerSkinShader"/>, which means tinting,
/// the first-person depth range, model morphs and warpzone clipping work unchanged.
/// </summary>
public static class ForgeSkinShader
{
    /// <summary>Resource names that select this material: plates, gear and garment. The garment's texture is
    /// denser.</summary>
    public const string Armor = "models/player/vfa_",
        Gear = "models/player/vfg_",
        Suit = "models/player/vfs_";

    /// <summary>Everyday clothes and the person in them, drawn from both sides: three digits follow, the span of the
    /// texture, then <see cref="Holes"/> when the colour picture has clear parts.</summary>
    public const string Clothes = "models/player/vfw";
    public const char Holes = 'c';

    /// <summary>What a material covers: a sculpted outfit, cloth and skin, or hair and lace with soft holes.</summary>
    internal enum Cover
    {
        Outfit,
        Cloth,
        Cut,
    }

    internal static Cover Covers(string name) =>
        !name.StartsWith(Clothes, StringComparison.Ordinal) ? Cover.Outfit
        : name.Length > Clothes.Length + 3 && name[Clothes.Length + 3] == Holes ? Cover.Cut
        : Cover.Cloth;

    /// <summary>How many model units one repeat of the texture covers.</summary>
    private const float ArmorSpan = 82,
        SuitSpan = 42.6f;

    internal static readonly StringName OrmTex = "orm_tex",
        OrmKind = "orm_kind";
    private static readonly StringName DetailTex = "detail_tex",
        HasDetail = "has_detail",
        EnvTex = "env_tex",
        Span = "span";

    private const int EnvWidth = 256,
        EnvHeight = 128;

    private const string Uniforms =
        @"
uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
uniform sampler2D shirt_mask : hint_default_black, filter_linear_mipmap_anisotropic;
uniform sampler2D pants_mask : hint_default_black, filter_linear_mipmap_anisotropic;
uniform sampler2D normal_tex : hint_normal, filter_linear_mipmap_anisotropic;
uniform sampler2D orm_tex : hint_default_white, filter_linear_mipmap_anisotropic;
uniform sampler2D orm_kind : hint_default_white, filter_nearest;
uniform sampler2D glow_tex : source_color, hint_default_black, filter_linear_mipmap_anisotropic;
uniform sampler2DArray detail_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D env_tex : filter_linear_mipmap, repeat_enable;
uniform bool has_detail = false;
uniform bool has_shirt = false;
uniform bool has_pants = false;
uniform bool has_glow = false;
uniform float span = 82.0;
uniform float viewmodel_depth_range = 1.0;
uniform float morph_amount = 0.0;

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
global uniform vec3 entity_tint;
global uniform float model_light_gamma;
global uniform float dp_framebuffer;
global uniform float world_lightmap_scale;
varying vec3 lightgrid_tc;

vec3 to_display(vec3 c) {
    return mix(c * 12.92, 1.055 * pow(max(c, vec3(0.0)), vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), c));
}
vec3 to_linear(vec3 c) {
    return mix(c * (1.0 / 12.92), pow((max(c, vec3(0.0)) + 0.055) * (1.0 / 1.055), vec3(2.4)), step(vec3(0.04045), c));
}

// A player colour as paint: a pure red would outshine everything beside it and a pure blue would sink into black.
vec3 dye(vec3 c) {
    float red = smoothstep(0.3, 0.9, c.r - max(c.g, c.b)), blue = smoothstep(0.3, 0.9, c.b - max(c.r, c.g));
    return c * (1.0 - 0.45 * red) + vec3(0.05, 0.12, 0.0) * blue;
}

// The same colour where it covers most of a player: as strong as it can be and still show folds and lamps.
vec3 team_paint(vec3 c) {
    float red = smoothstep(0.3, 0.9, c.r - max(c.g, c.b)), blue = smoothstep(0.3, 0.9, c.b - max(c.r, c.g));
    return c * (1.0 - 0.38 * red) + vec3(0.015, 0.07, 0.0) * blue;
}

// The normal map. Close up, where a texel covers several pixels, a cubic filter: the straight one draws the wall of
// every slanted groove as a flight of steps.
vec2 relief(vec2 uv) {
    vec2 plain = texture(normal_tex, uv).xy, size = vec2(textureSize(normal_tex, 0)), at = uv * size;
    float close = 1.0 - smoothstep(0.55, 0.9, max(length(dFdx(at)), length(dFdy(at))));
    if (close <= 0.0) { return plain; }
    at -= 0.5;
    vec2 f = fract(at), c = at - f, g = 1.0 - f, f3 = f * f * f, g3 = g * g * g;
    // The four weights of a cubic spline, in two pairs: each pair is one read between two texels.
    vec2 w0 = g3 / 6.0, w3 = f3 / 6.0, w1 = 2.0 / 3.0 - f * f + 0.5 * f3, a = w0 + w1, b = 1.0 - a;
    vec2 lo = (c - 0.5 + w1 / a) / size, hi = (c + 1.5 + w3 / b) / size;
    vec2 smooth_ = (textureLod(normal_tex, lo, 0.0).xy * a.x + textureLod(normal_tex, vec2(hi.x, lo.y), 0.0).xy * b.x) * a.y
        + (textureLod(normal_tex, vec2(lo.x, hi.y), 0.0).xy * a.x + textureLod(normal_tex, hi, 0.0).xy * b.x) * b.y;
    return mix(plain, smooth_, close);
}

// The paint. Close up its borders are several pixels wide: there the slope between two colours is made steeper, never
// past either of them, so that no bright or dark line appears beside it.
vec3 paint(vec2 uv) {
    vec3 c = texture(albedo_tex, uv).rgb;
    vec2 size = vec2(textureSize(albedo_tex, 0)), at = uv * size;
    float close = 1.0 - smoothstep(0.4, 0.8, max(length(dFdx(at)), length(dFdy(at))));
    if (close <= 0.0) { return c; }
    vec2 d = 1.1 / size;
    vec3 n = textureLod(albedo_tex, uv - vec2(0.0, d.y), 0.0).rgb, s = textureLod(albedo_tex, uv + vec2(0.0, d.y), 0.0).rgb,
        w = textureLod(albedo_tex, uv - vec2(d.x, 0.0), 0.0).rgb, e = textureLod(albedo_tex, uv + vec2(d.x, 0.0), 0.0).rgb;
    vec3 low = min(c, min(min(n, s), min(w, e))), high = max(c, max(max(n, s), max(w, e)));
    // Fine grain keeps its softness: only real borders are strong enough to count.
    vec3 span_ = high - low;
    float strong = smoothstep(0.03, 0.12, max(span_.r, max(span_.g, span_.b)));
    return mix(c, clamp(c + 2.2 * (c - 0.25 * (n + s + w + e)), low, high), close * strong);
}

// Everything the maps say about this point. Tangent, bitangent and normal are view-space.
void surface(vec2 uv, vec3 t, vec3 b, vec3 n, out vec3 albedo, out vec3 nrm, out vec3 orm, out float cloth, out float glass, out float flesh, out float wet, out float hair) {
    albedo = paint(uv);
    if (has_shirt) { albedo += texture(shirt_mask, uv).r * shirt_color; }
    if (has_pants) {
        vec3 mark = texture(pants_mask, uv).rgb;
        albedo += mark.r * dye(pants_color);
        // In team play both player colours are the team's; then the marked panels show it too.
        vec3 apart = abs(shirt_color - pants_color);
        if (apart.r + apart.g + apart.b < 0.01 && pants_color.r + pants_color.g + pants_color.b > 0.01) {
            // The lower half of the mask is the rest of the armour: the same lights and darks in the team's hue. Pale
            // paint goes darker and stronger, or a red team would wear pink.
            vec3 team = dye(pants_color), own = albedo;
            // Dark paint comes up a little, or a graphite team mate would show his side on one shoulder only.
            float light = dot(albedo, vec3(0.3, 0.55, 0.15)), pale = smoothstep(0.08, 0.4, light);
            vec3 leaning = mix(vec3(1.0), team / max(dot(team, vec3(0.3, 0.55, 0.15)), 0.05), 0.68 + 0.17 * pale);
            albedo = mix(albedo, (light / (1.0 + 4.4 * light) + 0.012) * leaning, min(mark.g * 2.7, 1.0));
            // Their own paint is a middle tone: what is lighter or darker than that is wear and shade, and stays.
            albedo = mix(albedo, team * clamp(0.62 + 0.9 * light, 0.62, 0.95), max(mark.g * 2.0 - 1.0, 0.0));
            // An outfit with a team scheme says itself how light its team colour is, as a square root. What is not in
            // that colour goes graphite there, so that no other colour speaks against it.
            vec3 graphite = mix(vec3(light), own, 0.1) / (1.0 + 5.0 * light) + 0.006;
            vec3 banded = mix(mix(own, graphite, min(mark.g * 2.0, 1.0)), team_paint(pants_color) * mark.b * mark.b, max(mark.g * 2.0 - 1.0, 0.0));
            albedo = mix(albedo, banded, smoothstep(0.004, 0.02, mark.b));
        }
    }
    orm = texture(orm_tex, uv).rgb;
    vec2 tilt = relief(uv) * (255.0 / 127.0) - 128.0 / 127.0;
    int kind = int(textureLod(orm_kind, uv, 0.0).a * 255.0) / 28;
    cloth = kind == 4 || kind == 6 ? 1.0 : 0.0;
    glass = kind == 8 ? step(0.5, orm.b) : 0.0;
    // Close up the border of a visor is wider than a pixel: blend it there instead of showing the texels' steps.
    vec2 size = vec2(textureSize(orm_kind, 0)), texel = uv * size - 0.5, part = fract(texel);
    if (orm.b > 0.05 && max(length(dFdx(texel)), length(dFdy(texel))) < 1.0) {
        ivec2 at = ivec2(floor(texel));
        vec4 lies = vec4(texelFetch(orm_kind, at, 0).a, texelFetch(orm_kind, at + ivec2(1, 0), 0).a,
            texelFetch(orm_kind, at + ivec2(0, 1), 0).a, texelFetch(orm_kind, at + ivec2(1, 1), 0).a) * 255.0;
        lies = step(vec4(223.5), lies) * step(lies, vec4(251.5));
        glass = smoothstep(0.3, 0.7, mix(mix(lies.x, lies.y, part.x), mix(lies.z, lies.w, part.x), part.y)) * step(0.5, orm.b);
    }
    // Hair shares its number with glass and lamps, but only hair is neither metal nor polished: 1 = loose strands,
    // which run along the bitangent (strands.py marks them with a roughness of a third), 0.5 = stubble and the dense
    // hair under them, which is dull.
    hair = kind == 8 && orm.b < 0.3 && orm.g > 0.22 ? (orm.g < 0.4 ? 1.0 : 0.5) : 0.0;
    if (hair > 0.0) { orm.g = hair > 0.75 ? 0.46 : max(orm.g, 0.72); }
    // Skin is never metal: there the channel says how much light gets through from behind.
    flesh = kind == 7 ? 0.2 + 0.8 * orm.b : 0.0;
    if (kind == 7) { orm.b = 0.0; }
    wet = kind == 9 ? 1.0 : 0.0;
    // A mirror would show every step of an 8-bit normal. Its mesh is fine enough to do without; only grooves count.
    if (glass > 0.5) { tilt *= smoothstep(0.03, 0.12, length(tilt)); }
    if (has_detail && kind < 8) {
        // Godot 4.6.3 retains the names of global constant arrays after shader disposal.
        // Tile span and normal strength for paint, cast metal, brushed metal, rubber, webbing, leather, weave, skin.
        const float TILE[8] = { 5.0, 3.5, 2.5, 1.0, 1.2, 1.4, 1.5, 2.0 };
        const float BEND[8] = { 0.35, 0.3, 0.6, 0.3, 0.7, 0.45, 1.4, 0.4 };
        float k = span / TILE[kind];
        vec4 d = textureGrad(detail_tex, vec3(uv * k, float(kind)), dFdx(uv) * k, dFdy(uv) * k)
            * (255.0 / 127.0) - 128.0 / 127.0;
        // On the wall of a groove the fine relief would add up with the slope to a row of sparks.
        tilt += d.xy * BEND[kind] * (1.0 - 0.8 * smoothstep(0.15, 0.6, length(tilt)));
        albedo *= max(1.0 + d.z * 1.3, 0.0);
        orm.g += d.w;
    }
    nrm = normalize(t * tilt.x + b * tilt.y + n * sqrt(max(1.0 - dot(tilt, tilt), 0.04)));
    // Normals that change inside one pixel are roughness the eye cannot resolve: without this, bolts and
    // panel edges sparkle at a distance.
    vec3 du = dFdx(nrm), dv = dFdy(nrm);
    float a = orm.g * orm.g;
    orm.g = sqrt(sqrt(clamp(a * a + min(0.5 * (dot(du, du) + dot(dv, dv)), 0.2), 0.002, 1.0)));
}
";

    private const string Mirror =
        @"
vec3 studio(vec3 dir, float rough) {
    vec2 at = vec2(atan(dir.x, -dir.z) * 0.15915494 + 0.5, acos(clamp(dir.y, -1.0, 1.0)) * 0.31830989);
    return textureLod(env_tex, at, rough * 5.0).rgb;
}

float box(vec2 at, vec2 half_size, float soft) {
    vec2 d = abs(at) - half_size + soft;
    float far = length(max(d, vec2(0.0))) + min(max(d.x, d.y), 0.0);
    return 1.0 - smoothstep(-soft, soft, far);
}

// The window every living eye reflects. It keeps its place in the opening between the lids, where a real lamp
// overhead would be hidden behind the upper one, and fades where the brow shades the eye.
float glint(vec3 n, vec3 v, float ao) {
    vec3 side = normalize(cross(vec3(0.0, 1.0, 0.0), v)), over = cross(v, side);
    vec2 at = vec2(dot(n, side), dot(n, over)) - vec2(-0.14, 0.12);
    at.x += at.y * 0.18;
    float pane = box(at, vec2(0.086, 0.100), 0.055) * mix(0.5, 1.0, smoothstep(-0.08, 0.08, at.y));
    return 0.80 * pane * smoothstep(0.25, 0.85, ao);
}

// Skin reflects less where it turns away than polished matter does, or a lamp behind it leaves white frost there;
// and nothing at all from inside a nostril.
float sheen(float ndv, float ao) {
    return mix(0.42, 1.0, smoothstep(0.35, 0.88, ndv)) * smoothstep(0.18, 0.6, ao);
}

// What a tinted visor shows on top of its mirror image: a lit hall over a soft, dark horizon, and two soft boxes
// that follow the curve of the glass. It has a depth of colour of its own, so that a visor never reads as a black
// hole in a dark place.
vec3 lens(vec3 tint, vec3 r, float ndv) {
    vec2 at = vec2(atan(r.x, r.z), r.y);
    vec3 dark = tint * tint * vec3(0.10, 0.08, 0.07);
    // Floor: near black under the horizon, warmer towards the wearer's chest. Hall: brightest low, deep overhead.
    vec3 below = mix(dark, tint * vec3(0.18, 0.14, 0.11), smoothstep(-0.10, -0.80, at.y));
    vec3 above = tint * mix(0.44, 0.12, smoothstep(0.0, 0.85, at.y));
    vec3 c = mix(below, above, smoothstep(-0.12, 0.12, at.y));
    // One broad lamp from the side of the key light, one narrow one further round: each brighter towards its top.
    float lamps = box(at - vec2(0.60, 0.42), vec2(0.20, 0.23), 0.05) * mix(0.55, 1.0, smoothstep(0.2, 0.62, at.y))
        + 0.7 * box(at - vec2(1.06, 0.36), vec2(0.06, 0.24), 0.03) + 0.35 * box(at - vec2(-0.85, 0.34), vec2(0.07, 0.28), 0.05);
    return c * mix(1.15, 0.8, ndv) + tint * (studio(r, 0.05) * 0.26 + lamps * 0.8);
}
";

    private const string Lighting =
        Mirror
        + @"

// GGX highlight of one directed light, times N.L. The light's strength already contains the 1/pi of Lambert.
vec3 highlight(vec3 n, vec3 v, vec3 l, float ndv, float rough, vec3 f0) {
    float ndl = dot(n, l);
    if (ndl <= 0.0) { return vec3(0.0); }
    vec3 h = normalize(l + v);
    float ndh = max(dot(n, h), 0.0), a = rough * rough, a2 = a * a;
    float d = ndh * ndh * (a2 - 1.0) + 1.0;
    float vis = 0.5 / max(mix(2.0 * ndl * ndv, ndl + ndv, a), 1e-3);
    vec3 f = f0 + (1.0 - f0) * pow(1.0 - max(dot(v, h), 0.0), 5.0);
    return f * (min(a2 / (d * d), 24.0) * vis * ndl);
}

// The band of light across hair: a strand is a thread and shines all round itself, so only the angle along it counts.
// A dim second band further down is light that went through the strand and took its colour.
vec3 band(vec3 strand, vec3 n, vec3 v, vec3 l, float rough, vec3 albedo) {
    vec3 h = normalize(l + v);
    float a = dot(normalize(strand + n * 0.10), h), b = dot(normalize(strand - n * 0.22), h);
    float wide = 0.10 + 0.32 * rough;
    float facing = smoothstep(-0.15, 0.45, dot(n, l));
    return facing * (exp(-a * a / (wide * wide)) * (vec3(0.012) + 0.30 * albedo) + exp(-b * b / (wide * wide * 2.2)) * 0.45 * albedo);
}

// Light wanders under the skin before it leaves: red the furthest, so it reaches past the edge of the shadow and
// sees less of the fine relief; ears and nostrils let some of it out on the far side.
vec3 through(vec3 n, vec3 broad, vec3 l, float flesh) {
    float fine = dot(n, l), wide = dot(broad, l);
    vec3 wrap = vec3(0.20, 0.135, 0.115);
    vec3 d = max((mix(vec3(fine), vec3(wide), vec3(0.45, 0.25, 0.15)) + wrap) / (1.0 + wrap), vec3(0.0));
    return d + max(flesh - 0.2, 0.0) * max(-wide, 0.0) * vec3(0.42, 0.08, 0.04);
}

// The light of the level on this surface, in linear light. `amb` and `dif` are DarkPlaces' display-space
// strengths: their sum is decoded, so a mid grey comes out exactly as bright as on any other model.
vec3 shade(vec3 albedo, vec3 n, vec3 broad, vec3 v, vec3 orm, float cloth, float glass, float flesh, float wet, float hair, vec3 strand, vec3 up, mat3 to_world,
        vec3 amb, vec3 dif1, vec3 l1, vec3 dif2, vec3 l2) {
    float ao = orm.r, rough = clamp(orm.g, 0.08, 1.0), metal = orm.b;
    float ndv = max(dot(n, v), 1e-3);
    vec3 f0 = mix(vec3(flesh > 0.0 ? 0.03 : 0.045), albedo, metal);
    // How much of its gloss living matter keeps.
    float gloss = flesh > 0.0 ? sheen(ndv, ao) : hair > 0.75 ? 0.35 : hair > 0.25 ? 0.12 : wet > 0.0 ? 0.6 : 1.0;
    // Light from the sky side is stronger than what the floor returns.
    float sky = 1.0 + 0.34 * dot(n, up);
    vec3 n1 = vec3(max(dot(n, l1), 0.0)), n2 = vec3(max(dot(n, l2), 0.0));
    if (flesh > 0.0) {
        n1 = through(n, broad, l1, flesh);
        n2 = through(n, broad, l2, flesh);
    }
    if (hair > 0.0) {
        // Light gets about between hairs: the side turned away from a lamp is dim, not black.
        n1 = vec3(max(dot(n, l1) + 0.25, 0.0) / 1.25);
        n2 = vec3(max(dot(n, l2) + 0.25, 0.0) / 1.25);
    }
    // Crevices lose nearly all ambient light but keep part of a direct one.
    float direct = mix(1.0, ao, 0.45);
    vec3 falls = pow(max(amb * sky * mix(ao, 1.0, 0.06) + (dif1 * n1 + dif2 * n2) * direct, vec3(0.0)), vec3(2.2));
    vec3 c = albedo * (1.0 - metal) * falls;
    // Fibres catch light at grazing angles.
    c += cloth * albedo * pow(1.0 - ndv, 3.0) * 0.35 * falls;
    vec3 k1 = pow(max(dif1, vec3(0.0)), vec3(2.2)), k2 = pow(max(dif2, vec3(0.0)), vec3(2.2));
    float spread = max(rough, 0.24);
    // Bumps on a side turned away from the light, or down in a crevice, are in shadow: they must not glitter.
    vec2 faces = smoothstep(vec2(-0.05), vec2(0.25), vec2(dot(broad, l1), dot(broad, l2))) * smoothstep(0.05, 0.6, ao);
    c += (k1 * faces.x * highlight(n, v, l1, ndv, spread, f0) + k2 * faces.y * highlight(n, v, l2, ndv, spread, f0)) * direct * (1.0 - 0.8 * cloth) * gloss;
    if (hair > 0.75) {
        c += (k1 * faces.x * band(strand, broad, v, l1, rough, albedo) + k2 * faces.y * band(strand, broad, v, l2, rough, albedo)) * direct;
    }
    // Reflected surroundings (Karis' fit of the environment BRDF), closed off in crevices.
    vec4 r = rough * vec4(-1.0, -0.0275, -0.572, 0.022) + vec4(1.0, 0.0425, 1.04, -0.04);
    float a004 = min(r.x * r.x, exp2(-9.28 * ndv)) * r.x + r.y;
    vec2 ab = vec2(-1.04, 1.04) * a004 + r.zw;
    float open = clamp(pow(ndv + ao, exp2(-16.0 * rough - 1.0)) - 1.0 + ao, 0.0, 1.0);
    vec3 around = pow(max(amb + 0.55 * (dif1 + dif2), vec3(0.0)), vec3(2.2));
    vec3 mirrored = studio(to_world * reflect(-v, n), rough);
    c += around * mirrored * (f0 * ab.x + ab.y) * open * (1.0 - 0.7 * cloth) * (1.0 - 0.65 * glass) * gloss;
    // A thin line of light along the edges that face up or away: it lifts the figure off a wall as dark as itself.
    float edge = pow(1.0 - ndv, 3.5) * smoothstep(-0.5, 0.6, dot(n, up)) * smoothstep(0.2, 0.7, ao);
    c += around * edge * mix(vec3(0.16), albedo, 0.5) * (1.0 - glass) * (flesh > 0.0 || hair > 0.0 || wet > 0.0 ? 0.25 : 0.75 - 0.35 * cloth);
    c += around * wet * glint(broad, v, ao);
    c += around * glass * lens(albedo, to_world * reflect(-v, n), ndv);
    return c;
}

// Highlights roll off instead of clipping to flat white.
vec3 shoulder(vec3 c) {
    vec3 over = max(c - 0.72, vec3(0.0));
    return min(c, vec3(0.72)) + 0.28 * (1.0 - exp(-over / 0.28));
}

// The level's terms at this point, or a plain overhead light when it has none.
void falling(bool lit_by_level, out vec3 amb, out vec3 dif1, out vec3 l1, out vec3 dif2, out vec3 l2, mat4 view) {
    l1 = l2 = (view * vec4(normalize(vec3(0.45, 0.8, 0.4)), 0.0)).xyz;
    dif1 = dif2 = vec3(0.0);
    if (!lit_by_level) {
        amb = vec3(0.62);
        dif1 = vec3(0.5);
        return;
    }
    amb = grid_ambient;
    if (lightgrid_params.w > 0.5) {
        vec3 at = vec3(lightgrid_tc.xy, clamp(lightgrid_tc.z, lightgrid_params.x, lightgrid_params.y));
        amb += texture(lightgrid_tex, at).rgb * lightgrid_params.z;
        vec3 q = texture(lightgrid_tex, at + vec3(0.0, 0.0, 0.6666667)).rgb * 2.0 - 1.0;
        vec3 w = vec3(q.x, q.z, -q.y);
        if (dot(w, w) > 1e-6) {
            l1 = normalize((view * vec4(w, 0.0)).xyz);
            dif1 = texture(lightgrid_tex, at + vec3(0.0, 0.0, 0.3333333)).rgb * lightgrid_params.z;
        }
    }
    if (dot(grid_diffuse, grid_diffuse) > 0.0) {
        l2 = normalize((view * vec4(grid_dir, 0.0)).xyz);
        dif2 = grid_diffuse;
    }
    amb *= world_lightmap_scale;
    dif1 *= world_lightmap_scale;
    dif2 *= world_lightmap_scale;
}
";

    // The lines PlayerSkinShader.InjectWarpClip looks for are spelled as it expects them.
    private const string Vertex =
        @"
void vertex() {
    if (morph_amount > 0.0) {
        VERTEX = mix(VERTEX, CUSTOM0.xyz, morph_amount);
        NORMAL = normalize(mix(NORMAL, CUSTOM1.xyz, morph_amount));
    }
    POSITION = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);
    POSITION.z = mix(POSITION.z, POSITION.w, 1.0 - viewmodel_depth_range);
    lightgrid_tc = (lightgrid_matrix * vec4((MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz, 1.0)).xyz;
}
";

    private const string Read =
        @"
    vec3 albedo, nrm, orm;
    float cloth, glass, flesh, wet, hair;
    surface(UV, TANGENT, BINORMAL, NORMAL, albedo, nrm, orm, cloth, glass, flesh, wet, hair);
    // A bump tilted past the edge of view would mirror at full strength. Nobody can see that side of it: turn it back.
    // Loose hairs are flat blades: the ones seen edge on would flash white, so they turn further.
    float seen = dot(nrm, VIEW);
    nrm = normalize(nrm + VIEW * max((hair > 0.75 ? 0.5 : 0.15) - seen, 0.0));
    seen = smoothstep(0.1, 0.6, seen);
    // Lights painted in a colour of their own keep it; team lights are white and take the player's.
    vec3 glow = has_glow
        ? texture(glow_tex, UV).rgb * (has_shirt ? glowmod : vec3(max(glowmod.r, max(glowmod.g, glowmod.b))))
        : vec3(0.0);
    // A lamp is a glowing body behind glass: hottest where one looks straight in, dim towards its rim.
    float into = max(dot(nrm, VIEW), 0.0), peak = max(glow.r, max(glow.g, glow.b));
    // A strong light washes out to white in the camera's response, so a coloured one is deepened first and held back a little.
    float hue = 1.0 - min(glow.r, min(glow.g, glow.b)) / max(peak, 0.001);
    glow *= sqrt(glow / max(peak, 0.001)) * mix(0.45, 1.0, into * into) * (0.7 + mix(1.9, 0.8, hue) * peak * peak * peak);
    albedo *= colormod * to_linear(entity_tint);
";

    private const string Level =
        @"
    bool no_grid = lightgrid_params.w < 0.5 && grid_lit < 1.5;
    bool fullbright = model_light_gamma > 2.5 || grid_lit > 2.5 || no_grid || native_debug_lighting.x > 0.5;
    vec3 amb, dif1, l1, dif2, l2;
    falling(!fullbright, amb, dif1, l1, dif2, l2, VIEW_MATRIX);
    vec3 up = (VIEW_MATRIX * vec4(0.0, 1.0, 0.0, 0.0)).xyz;
    vec3 body = shoulder(shade(albedo, nrm, NORMAL, VIEW, orm, cloth, glass, flesh, wet, hair, normalize(BINORMAL), up, mat3(INV_VIEW_MATRIX), amb, dif1, l1, dif2, l2));
    vec3 shown = to_display(min(body + glow * 1.4, vec3(1.0)));
    if (dot(rim_color, rim_color) > 0.0) {
        shown += rim_color * pow(1.0 - max(dot(nrm, VIEW), 0.0), rim_power);
    }
";

    // The light of a match with display values in the 3D buffer, which is the normal case.
    private static string UnshadedCode =>
        "shader_type spatial;\nrender_mode unshaded, cull_back;\n"
        + Uniforms
        + "global uniform float dp_usenormalmap;\n"
        + VortexArena.Formats.Materials.DpColour.DebugLightingShader
        + DpDynamicLightBuffer.ShaderDecl
        + Lighting
        + Vertex
        + "void fragment() {"
        + Read
        + Level
        + @"
    if (!fullbright && dp_dlight_count > 0.5) {
        vec3 at = (INV_VIEW_MATRIX * vec4(VERTEX, 1.0)).xyz;
        // DarkPlaces adds these in display space. A little gloss keeps muzzle flashes alive on the plates.
        vec4 gloss = vec4(vec3((1.0 - orm.g) * 0.5), 2.0 + 60.0 * (1.0 - orm.g));
        shown += dp_eval_dlights(at, mat3(INV_VIEW_MATRIX) * nrm, normalize(mat3(INV_VIEW_MATRIX) * VIEW),
            to_display(albedo) * mix(1.0, orm.r, 0.5), gloss, dp_usenormalmap, 1.0);
    }
    ALBEDO = dp_framebuffer > 0.5 ? shown : to_linear(shown);
}
";

    // Real light nodes (shadow-casting dynamic lights, model shadows) or a linear 3D buffer, and menus,
    // where there is no light grid and the engine's own lights and reflections apply.
    private static string LitCode =>
        "shader_type spatial;\nrender_mode cull_back;\n"
        + Uniforms
        + VortexArena.Formats.Materials.DpColour.DebugLightingShader
        + Lighting
        + "varying vec3 v_shadowable;\n"
        + Vertex
        + "void fragment() {"
        + Read
        + @"
    v_shadowable = vec3(0.0);
    bool grid_on = model_light_gamma > 1.5 || grid_lit > 1.5 || (grid_lit > 0.5 && lightgrid_params.w > 0.5);
    if (grid_on) {"
        + Level
        + @"
        bool display = dp_framebuffer > 0.5;
        ALBEDO = display && !fullbright ? to_display(albedo) : vec3(0.0);
        v_shadowable = display && !fullbright ? to_display(body) : vec3(0.0);
        EMISSION = display ? shown : to_linear(shown);
        NORMAL = nrm;
        ROUGHNESS = 1.0;
        METALLIC = 0.0;
        SPECULAR = 0.0;
    } else {"
        + Physical
        + "    }\n}\n"
        + (DisplayFramebuffer.Active ? PlayerSkinShader.DarkPlacesLightCode : "");

    private const string Physical =
        @"
        ALBEDO = albedo;
        vec3 ball = NORMAL;
        NORMAL = nrm;
        ROUGHNESS = orm.g;
        METALLIC = orm.b;
        AO = orm.r;
        AO_LIGHT_AFFECT = 0.45;
        // Fibres catch light at grazing angles.
        RIM = 0.12 * cloth;
        RIM_TINT = 1.0;
        EMISSION = glow * 1.6;
        SPECULAR = mix(0.5, 0.22, cloth) * smoothstep(0.05, 0.6, orm.r);
        // Metal in the shade still sees the room around it: gold turns deep, not brown.
        EMISSION += albedo * albedo * orm.b * (1.0 - glass) * 0.085 * smoothstep(0.1, 0.8, orm.r);
        if (flesh > 0.0) {
            SPECULAR = 0.42 * sheen(max(dot(nrm, VIEW), 0.0), orm.r);
            BACKLIGHT = albedo * vec3(0.11, 0.075, 0.062) * (0.4 + flesh);
            // Light also gets about inside the skin: no fold and no shadow on it is black, and little redder than the rest.
            EMISSION += mix(vec3(dot(albedo, vec3(0.3, 0.55, 0.15))), albedo, 0.65) * 0.030 * smoothstep(0.02, 0.35, orm.r);
        }
        ANISOTROPY = 0.0;
        if (hair > 0.75) {
            // One soft band across the strands, weaker on fair hair: any metal in it, or more gloss, and the light from
            // behind turns the ends white.
            ANISOTROPY = 0.8;
            METALLIC = 0.0;
            SPECULAR = mix(0.30, 0.14, smoothstep(0.02, 0.20, dot(albedo, vec3(0.3, 0.55, 0.15)))) * seen;
            ROUGHNESS = max(ROUGHNESS, 0.50);
            ALBEDO *= 1.35;
        } else if (hair > 0.25) {
            SPECULAR = 0.12;
        }
        // Light gets about between hairs: the side turned away from a lamp is dim, not black.
        if (hair > 0.0) { BACKLIGHT = albedo * (hair > 0.75 ? 0.16 : 0.30); }
        if (wet > 0.0) {
            SPECULAR = 0.3;
            EMISSION += glint(ball, VIEW, orm.r);
            // The lashes would throw a row of dots on the ball; the shade of the lid is baked.
            LIGHT_VERTEX = VERTEX + 0.5 * VIEW;
        }
        if (glass > 0.0) {
            ALBEDO *= 1.0 - 0.65 * glass;
            EMISSION += glass * lens(albedo, mat3(INV_VIEW_MATRIX) * reflect(-VIEW, nrm), max(dot(nrm, VIEW), 0.0));
        }
";

    // Player Forge's own studio: always the engine's lights, whatever level is loaded behind the menu.
    private static string StudioCode =>
        "shader_type spatial;\nrender_mode cull_back;\n"
        + Uniforms
        + Mirror
        + "void fragment() {"
        + Read.Replace(" * to_linear(entity_tint)", "")
        + Physical
        + "}\n";

    // Everyday clothes are thin sheets with open sleeves and hems, and hair is cards with holes. Nothing here is a lamp
    // or a visor, so for hair the third channel of the surface map says which way it runs instead: half a turn from the
    // tangent towards the bitangent.
    private static string For(string code, Cover cover)
    {
        if (cover == Cover.Outfit)
            return code;
        code = code.Replace("cull_back", "cull_disabled")
            .Replace("cloth = kind == 4", "if (kind == 8) { orm.b = 0.0; }\n    cloth = kind == 4")
            .Replace(
                "    // A bump tilted past",
                @"    if (hair > 0.0) {
        float turn = textureLod(orm_kind, UV, 0.0).b * 3.14159265;
        vec3 along = normalize(TANGENT * cos(turn) + BINORMAL * sin(turn));
        TANGENT = cross(NORMAL, along);
        BINORMAL = along;
    }
    // A bump tilted past"
            );
        // Soft edges put a material among the transparent ones, which only cover each other if they are told to.
        return cover != Cover.Cut
            ? code
            : code.Replace("cull_disabled", "cull_disabled, depth_draw_always, alpha_to_coverage")
            .Replace(
                "void fragment() {",
                @"void fragment() {
    float cover = texture(albedo_tex, UV).a;
    if (cover < 0.98) {
        vec2 texels = UV * vec2(textureSize(albedo_tex, 0));
        // Small pictures of thin hairs average them away: keep about as much of them as there is close up.
        cover *= 1.0 + 0.25 * max(log2(max(length(dFdx(texels)), length(dFdy(texels)))), 0.0);
        // A pattern finer than the eye makes the soft ends of hair soft again.
        cover += 0.5 * fract(52.9829189 * fract(dot(FRAGCOORD.xy, vec2(0.06711056, 0.00583715)))) - 0.25;
    }
    ALPHA = clamp(cover, 0.0, 1.0);
    ALPHA_SCISSOR_THRESHOLD = 0.2;
    ALPHA_ANTIALIASING_EDGE = 0.2;
    ALPHA_TEXTURE_COORDINATE = UV * vec2(textureSize(albedo_tex, 0));"
            );
    }

    private static readonly object Gate = new();
    private static readonly System.Collections.Generic.Dictionary<(bool Unshaded, bool Clip, Cover Cover), Shader> Made = [];
    private static readonly Shader?[] StudioShaders = new Shader?[3];
    private static Texture2DArray? _detail;
    private static ImageTexture? _env;
    private static readonly Lazy<byte[]> EnvPixels = new(BakeStudio);

    public static bool Owns(string? name) =>
        name != null
        && (
            name.StartsWith(Armor, StringComparison.Ordinal)
            || name.StartsWith(Gear, StringComparison.Ordinal)
            || name.StartsWith(Suit, StringComparison.Ordinal)
            || name.StartsWith(Clothes, StringComparison.Ordinal)
        );

    /// <summary>Whether any player could wear a character made in the Player Forge.</summary>
    public static bool Installed() =>
        Menu.MenuState.Vfs is { } files
        && (
            files.Find(Common.Gameplay.ForgeModels.BuiltinPrefix, "iqm").Any()
            || files.Find(Common.Gameplay.ForgeModels.PackPrefix, "iqm").Any()
        );

    /// <summary>The in-game shaders, unshaded and lit; <paramref name="clip"/> asks for the warpzone halves and
    /// <paramref name="cover"/> for the ones of <see cref="Clothes"/>.</summary>
    internal static Shader Get(
        bool unshaded,
        bool clip,
        Cover cover,
        Func<string, Shader> make,
        Func<string, string> clipped
    )
    {
        lock (Gate)
        {
            if (Made.TryGetValue((unshaded, clip, cover), out var shader))
                return shader;
            string code = For(unshaded ? UnshadedCode : LitCode, cover);
            return Made[(unshaded, clip, cover)] = make(clip ? clipped(code) : code);
        }
    }

    internal static bool IsForge(Shader? shader, out Cover cover)
    {
        cover = default;
        lock (Gate)
            foreach (var (key, made) in Made)
                if (made == shader)
                {
                    cover = key.Cover;
                    return true;
                }
        return false;
    }

    /// <summary>Bind what every Forge material shares and the surface map of this one. Frame thread only.</summary>
    public static void Bind(string name, VirtualFileSystem files, Texture2D? orm, Action<StringName, Variant> set)
    {
        if (orm != null)
        {
            set(OrmTex, orm);
            set(OrmKind, orm);
        }
        set(
            Span,
            name.StartsWith(Suit, StringComparison.Ordinal) ? SuitSpan
            : name.StartsWith(Clothes, StringComparison.Ordinal)
            && name.Length >= Clothes.Length + 3
            && float.TryParse(name.AsSpan(Clothes.Length, 3), CultureInfo.InvariantCulture, out float span)
                ? span
            : ArmorSpan
        );
        if (Detail(files) is { } detail)
        {
            set(DetailTex, detail);
            set(HasDetail, true);
        }
        set(EnvTex, Studio);
    }

    /// <summary>A material for the Player Forge stage, lit by the engine's own lights.</summary>
    public static ShaderMaterial Preview(string name, VirtualFileSystem files, Texture2D orm)
    {
        Shader shader;
        lock (Gate)
            shader = StudioShaders[(int)Covers(name)] ??= new Shader { Code = For(StudioCode, Covers(name)) };
        var material = new ShaderMaterial { Shader = shader, ResourceName = name };
        Bind(name, files, orm, material.SetShaderParameter);
        return material;
    }

    private static Godot.Collections.Array<Image>? _tiles;

    /// <summary>Do the slow part of what the first <see cref="Bind"/> needs. Any thread but the frame thread.</summary>
    public static void Prepare(VirtualFileSystem files)
    {
        lock (Tiling)
            if (_detail == null)
                _tiles ??= Tiles(files);
        _ = EnvPixels.Value;
    }

    private static readonly object Tiling = new();

    private static Texture2DArray? Detail(VirtualFileSystem files)
    {
        if (_detail != null)
            return _detail;
        lock (Tiling)
        {
            var layers = _tiles ?? Tiles(files);
            _tiles = null;
            var array = new Texture2DArray();
            return layers == null || array.CreateFromImagesKept(layers) != Error.Ok ? null : _detail = array;
        }
    }

    private static Godot.Collections.Array<Image>? Tiles(VirtualFileSystem files)
    {
        if (!files.Exists("forge/detail.webp"))
            return null;
        using var strip = new Image();
        if (strip.LoadWebpFromBuffer(files.ReadBytes("forge/detail.webp")) != Error.Ok)
            return null;
        strip.Convert(Image.Format.Rgba8);
        int side = strip.GetWidth();
        var layers = new Godot.Collections.Array<Image>();
        for (int i = 0; i < strip.GetHeight() / side; i++)
        {
            var layer = strip.GetRegion(new Rect2I(0, i * side, side, side));
            layer.GenerateMipmaps();
            layers.Add(layer);
        }
        return layers;
    }

    /// <summary>Surroundings to reflect: a dark hall with soft lamps. Smaller mipmaps are blurred as rougher
    /// surfaces see them. Also the sky of the Player Forge stage.</summary>
    public static ImageTexture Studio
    {
        get
        {
            if (_env != null)
                return _env;
            using var image = Image.CreateFromData(EnvWidth, EnvHeight, true, Image.Format.Rgbah, EnvPixels.Value);
            return _env = ImageTexture.CreateFromImage(image);
        }
    }

    /// <summary>Radiance from a direction (Y up). The average over the sphere is about one.</summary>
    private static Vector3 Radiance(Vector3 d)
    {
        static float Soft(float x, float a, float b)
        {
            float t = Math.Clamp((x - a) / (b - a), 0, 1);
            return t * t * (3 - 2 * t);
        }
        // Floor, wall and ceiling, with a slightly brighter band where the walls meet the horizon.
        var c = new Vector3(.36f, .33f, .30f).Lerp(new Vector3(.62f, .66f, .74f), Soft(d.Y, -.12f, .1f));
        c = c.Lerp(new Vector3(.98f, 1.06f, 1.2f), Soft(d.Y, .15f, 1));
        c += new Vector3(.5f, .48f, .45f) * MathF.Exp(-d.Y * d.Y * 60);
        // Lamps: direction, half width and height in tangent space, colour.
        void Lamp(Vector3 to, float width, float height, Vector3 colour)
        {
            to = to.Normalized();
            float ahead = d.Dot(to);
            if (ahead <= .05f)
                return;
            var side = Vector3.Up.Cross(to).Normalized();
            float x = MathF.Abs(d.Dot(side) / ahead),
                y = MathF.Abs(d.Dot(to.Cross(side)) / ahead);
            c += colour * (1 - Soft(x, width * .8f, width * 1.15f)) * (1 - Soft(y, height * .8f, height * 1.15f));
        }
        Lamp(new(.8f, .75f, .7f), .5f, .3f, new(6.2f, 5.9f, 5.4f));
        Lamp(new(-1, .4f, .35f), .16f, .75f, new(3.6f, 4.0f, 4.8f));
        Lamp(new(-.35f, .5f, -1), .7f, .16f, new(4.4f, 4.6f, 5.0f));
        Lamp(new(.9f, .1f, -.7f), .1f, .6f, new(3.2f, 3.3f, 3.6f));
        Lamp(new(.1f, 1, .05f), .55f, .55f, new(2.6f, 2.7f, 2.9f));
        return c * .78f;
    }

    private static byte[] BakeStudio()
    {
        var sizes = new System.Collections.Generic.List<(int W, int H, int At)>();
        int total = 0;
        for (int w = EnvWidth, h = EnvHeight; ; w = Math.Max(1, w / 2), h = Math.Max(1, h / 2))
        {
            sizes.Add((w, h, total));
            total += w * h * 8;
            if (w == 1 && h == 1)
                break;
        }
        var bytes = new byte[total];
        for (int level = 0; level < sizes.Count; level++)
        {
            var (w, h, start) = sizes[level];
            float rough = Math.Min(level / 5f, 1);
            int samples = level == 0 ? 1 : 96 + 64 * Math.Min(level, 5);
            Parallel.For(
                0,
                h,
                y =>
                {
                    for (int x = 0; x < w; x++)
                    {
                        float phi = ((x + .5f) / w - .5f) * MathF.Tau,
                            theta = (y + .5f) / h * MathF.PI;
                        var n = new Vector3(
                            MathF.Sin(theta) * MathF.Sin(phi),
                            MathF.Cos(theta),
                            -MathF.Sin(theta) * MathF.Cos(phi)
                        );
                        var sum = Vector3.Zero;
                        float weight = 0;
                        var t = (MathF.Abs(n.Y) < .99f ? Vector3.Up : Vector3.Right).Cross(n).Normalized();
                        var b = n.Cross(t);
                        float a = rough * rough;
                        for (int i = 0; i < samples; i++)
                        {
                            var l = n;
                            float ndl = 1;
                            if (level > 0)
                            {
                                float u = (i + .5f) / samples,
                                    v = i * .61803399f % 1 * MathF.Tau;
                                float cos = MathF.Sqrt((1 - u) / (1 + (a * a - 1) * u)),
                                    sin = MathF.Sqrt(1 - cos * cos);
                                var half = t * (sin * MathF.Cos(v)) + b * (sin * MathF.Sin(v)) + n * cos;
                                l = half * (2 * n.Dot(half)) - n;
                                ndl = n.Dot(l);
                                if (ndl <= 0)
                                    continue;
                            }
                            sum += Radiance(l) * ndl;
                            weight += ndl;
                        }
                        sum /= Math.Max(weight, 1e-4f);
                        int at = start + (y * w + x) * 8;
                        void Put(int k, float value) =>
                            BitConverter.TryWriteBytes(bytes.AsSpan(at + 2 * k), (Half)value);
                        Put(0, sum.X);
                        Put(1, sum.Y);
                        Put(2, sum.Z);
                        Put(3, 1);
                    }
                }
            );
        }
        return bytes;
    }
}
