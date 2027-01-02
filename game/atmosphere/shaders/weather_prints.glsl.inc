// Footprints. Each is a small box around one step; the pixels inside it find their place on the sole from the depth
// picture. Drawn right after the ground pass, which would paint over anything drawn before it, and mostly as a
// factor on what is there, so that a print takes the colour of the snow or the floor it is in.
shader_type spatial;
render_mode unshaded, cull_front, depth_draw_never, depth_test_disabled, fog_disabled, shadows_disabled, skip_vertex_transform, blend_premul_alpha;
//@SHARED@
//@MAP@
uniform sampler2D depth_tex : hint_depth_texture, filter_nearest, repeat_disable;
#if CURRENT_RENDERER == RENDERER_COMPATIBILITY
// OpenGL's depth runs 0 near to 1 far. Turned round here, so that everything below reads as on Vulkan: 0 is the sky.
#define DEPTH_AT(uv) (1.0 - texture(depth_tex, uv).r)
#define CLIP_Z(d) (1.0 - 2.0 * (d))
#else
#define DEPTH_AT(uv) (texture(depth_tex, uv).r)
#define CLIP_Z(d) (d)
#endif
uniform sampler2D noise : filter_linear_mipmap, repeat_enable;
uniform sampler2D prints : filter_nearest, repeat_disable;   // rows: place and yaw; kind * 2 + left, strength, born; normal
uniform vec4 clocks = vec4(0.0);        // snow, ash, wet, track (Footprints.cs)
uniform vec4 state = vec4(0.0);         // clock of the wakes, cover, puddles
uniform vec3 cover_tint = vec3(1.0);
uniform vec3 sky_light = vec3(0.5);
//@POOL@

varying flat vec4 place;    // xyz, yaw
varying flat vec4 look_of;  // kind, side, strength, wear
varying flat vec3 plane;

void vertex() {
    vec4 a = texelFetch(prints, ivec2(INSTANCE_ID, 0), 0), b = texelFetch(prints, ivec2(INSTANCE_ID, 1), 0);
    int code = int(b.x + 0.5), kind = code / 2;
    float wear = (kind == 4 ? state.x : clocks[min(kind, 3)]) - b.z;
    place = a;
    plane = texelFetch(prints, ivec2(INSTANCE_ID, 2), 0).xyz;
    look_of = vec4(float(kind), (code & 1) == 1 ? 1.0 : -1.0, b.y, wear);
    vec3 size = kind == 4 ? vec3(30.0, 8.0, 30.0) : vec3(6.0, 8.0, 9.0);
    vec3 ahead = vec3(cos(a.w), 0.0, -sin(a.w)), right = vec3(-ahead.z, 0.0, ahead.x);
    vec3 w = a.xyz + right * VERTEX.x * size.x + vec3(0.0, VERTEX.y * size.y, 0.0) - ahead * VERTEX.z * size.z;
    VERTEX = (VIEW_MATRIX * vec4(w, 1.0)).xyz;
    bool gone = wear >= 1.0 || b.y <= 0.0 || distance(a.xyz, CAMERA_POSITION_WORLD) > 2200.0;
    POSITION = gone ? vec4(2.0, 2.0, 2.0, 1.0) : PROJECTION_MATRIX * vec4(VERTEX, 1.0);
}

// Distance to the edge of a boot sole, in units, below zero inside. x: towards the outer side, y: towards the toes.
float sole(vec2 q) {
    float t = (q.y + 6.6) / 13.2, s = abs(2.0 * t - 1.0);
    if (s >= 1.0) return max(length(vec2(q.x, abs(q.y) - 6.6)), 0.3);
    float waist = (t - 0.40) / 0.13;
    float wide = 2.15 + 0.65 * smoothstep(0.35, 0.70, t) - 0.60 * exp(-waist * waist);
    return abs(q.x + 0.45 - 0.75 * smoothstep(0.25, 0.65, t)) - wide * sqrt(1.0 - s * s * s * s * s);
}

// Height of the snow or ash around the sole: a hollow with a raised rim. "soft" is how far the edge has slumped.
float relief(vec2 q, float ragged, float soft) {
    float d = sole(q) + ragged, r = (d - 0.9 - soft * 0.5) / (0.9 + soft);
    return 0.38 * exp(-r * r) - smoothstep(0.5 + soft, -1.1 - soft * 0.6, d);
}

void fragment() {
    float depth = DEPTH_AT(SCREEN_UV);
    if (depth <= 0.0) discard;
    mat4 to_world = INV_VIEW_MATRIX * INV_PROJECTION_MATRIX;
    vec2 px = 1.0 / VIEWPORT_SIZE;
    #define AT(uv, z) (to_world * vec4((uv) * 2.0 - 1.0, CLIP_Z(z), 1.0))
    vec4 h0 = AT(SCREEN_UV, depth);
    vec3 p = h0.xyz / h0.w, off = p - place.xyz;
    int kind = int(look_of.x + 0.5);
    float wear = look_of.w, strength = look_of.z, dist = distance(p, INV_VIEW_MATRIX[3].xyz);
    // Only the ground itself, not the boot that stands on it.
    float hold = 1.0 - smoothstep(1.6, 3.2, abs(dot(off, plane)));
    if (hold <= 0.0) discard;
    vec3 dx = AT(SCREEN_UV + vec2(px.x, 0.0), depth).xyz / AT(SCREEN_UV + vec2(px.x, 0.0), depth).w - p;
    float foot = max(length(dx), 0.001);
    vec3 ahead = vec3(cos(place.w), 0.0, -sin(place.w)), right = vec3(-ahead.z, 0.0, ahead.x);
    float keep = 1.0;
    vec3 add = vec3(0.0);
    float base = 0.22;    // display value of the ground, for light that is added to it

    if (kind == 4) {
        // Rings that run out over the puddle, and nowhere else.
        float r = length(off.xz), fade = (1.0 - wear) * (1.0 - wear) * strength * hold;
        Water w = water_at(p.xz, low_at(p), state.z, foot);
        fade *= smoothstep(0.0, 0.05, w.depth) * smoothstep(29.0, 20.0, r);
        if (fade < 0.01) discard;
        float front = 3.0 + wear * 24.0, front2 = wear * 15.0;
        float wave = sin((r - front) * 1.1) * exp(-abs(r - front) * 0.30) + 0.6 * sin((r - front2) * 1.5) * exp(-abs(r - front2) * 0.45);
        // The side that faces away from the viewer mirrors the bright sky near the horizon.
        wave *= 0.75 + 0.25 * dot(normalize(off.xz + 1e-3), normalize(INV_VIEW_MATRIX[2].xz + 1e-3));
        // Foam where the boot went in.
        float splash = smoothstep(8.0, 2.0, r) * smoothstep(0.35, 0.0, wear) * w.mote.a;
        keep = 1.0 - 0.45 * max(-wave, 0.0) * fade;
        add = sky_light * (0.34 * max(wave, 0.0) + 0.5 * splash) * fade;
    } else {
        vec2 q = vec2(dot(off, right) * look_of.y, dot(off, ahead));
        if (abs(q.x) > 6.0 || abs(q.y) > 9.0) discard;
        vec4 grain = textureLod(noise, p.xz / 60.0 + place.w, max(log2(foot * 256.0 / 60.0), 0.0));
        float gone = smoothstep(0.0, 1.0, wear);
        // The bars of the sole, while they are wide enough to see.
        float bars = smoothstep(0.25, 0.60, abs(fract(q.y / 1.9 + 0.15 * abs(q.x)) - 0.5) * 2.0);
        bars = mix(0.62, bars, smoothstep(0.55, 0.20, foot)) * (1.0 - smoothstep(0.35, 0.15, abs(q.y + 1.9)) * 0.5);
        if (kind <= 1) {
            float soft = kind == 0 ? 0.25 + 1.6 * gone : 0.15 + 0.6 * gone, ragged = (grain.g - 0.5) * (kind == 0 ? 1.1 : 2.0);
            float h = relief(q, ragged, soft), e = max(0.45, foot);
            vec2 slope = vec2(relief(q + vec2(e, 0.0), ragged, soft), relief(q + vec2(0.0, e), ragged, soft)) - h;
            vec3 lean = right * slope.x * look_of.y + ahead * slope.y;
            // The same light as on the drifts of the ground pass.
            float light = dot(lean.xz, vec2(-0.81, -0.58)) / e, press = max(-h, 0.0), rim = max(h, 0.0);
            float amount = strength * (1.0 - gone) * hold * smoothstep(0.02, 0.30, state.y);
            if (kind == 0) {
                keep = 1.0 - (press * (0.30 + 0.10 * bars) + max(-light, 0.0) * 0.50) * amount;
                add = cover_tint * sky_light * (rim * 0.16 + max(light, 0.0) * 0.18 + press * vec3(0.0, 0.006, 0.022)) * amount;
            } else {
                // The boot carries the ash away and the dark ground shows.
                keep = 1.0 - (press * (0.50 + 0.18 * bars) * mix(0.75, 1.0, grain.r) + max(-light, 0.0) * 0.30) * amount;
                add = cover_tint * sky_light * (rim * 0.18 + max(light, 0.0) * 0.08) * amount;
            }
            base = clamp(to_display(cover_tint * sky_light * 0.9).g, 0.05, 0.95);
        } else {
            float d = sole(q) + (grain.g - 0.5) * 1.2, press = smoothstep(0.35 + 0.8 * wear, -0.7, d);
            // It dries in spots, from the edge and between the bars first.
            press *= smoothstep(wear * 1.25 - 0.30, wear * 1.25, grain.r * 0.6 + bars * 0.4 + 0.12) * mix(1.0, 0.35, gone);
            float amount = min(strength, 1.0) * press * hold * (kind == 3 ? mix(0.45, 1.0, bars) : 1.0);
            keep = 1.0 - amount * (kind == 3 ? 0.62 : 0.55);
            add = sky_light * amount * 0.006;
            // Mud and water pushed up around the sole. The rain takes it away first.
            float press_rim = smoothstep(0.5, 0.0, wear);
            if (kind == 2) add += sky_light * 0.022 * press_rim * exp(-pow((d - 0.8) / 0.6, 2.0)) * min(strength, 1.0) * (1.0 - gone) * hold;
        }
    }
    float haze = exp(-dist * atmo_fog.a * 0.0021) * smoothstep(2200.0, 1600.0, dist);
    keep = mix(1.0, clamp(keep, 0.0, 1.0), haze);
    add *= haze;
    float k = dp_framebuffer > 0.5 ? pow(keep, 1.0 / 2.2) : keep;
    ALBEDO = dp_framebuffer > 0.5 ? max(to_display(from_display(vec3(base * k)) + add) - base * k, vec3(0.0)) : add;
    ALPHA = 1.0 - k;
}
