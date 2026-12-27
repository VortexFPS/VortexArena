// Everything that falls or floats. Each piece is worked out from its number and the time alone, in a box that
// wraps around the viewer, so there is nothing to simulate and nothing to send to the graphics card.
shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never, shadows_disabled, skip_vertex_transform;
//@SHARED@
//@MAP@
uniform int kind = 0;                 // 0 rain, 1 snow, 2 hail, 3 ash, 4 ember, 5 dust, 6 leaf, 7 petal, 8 spore
uniform float box = 1000.0;
uniform float hollow = 0.0;           // no pieces nearer than this share of the box
uniform vec3 drop = vec3(0.0);        // distance fallen (repeats after 8 boxes), size, salt
uniform vec3 speed = vec3(0.0);       // velocity in units per second
uniform vec4 tint = vec4(1.0);        // linear colour, opacity
uniform vec4 other = vec4(0.0);       // second colour, share of pieces that use it as glowing embers
uniform int reach_steps = 8;          // places looked at on the way back to the sky

varying flat vec4 shade;
varying flat vec2 seed;
varying flat float glowing;

void vertex() {
    ivec3 id = ivec3(INSTANCE_ID, int(drop.z), 7);
    vec3 h = hash3(id), g = hash3(id + ivec3(0, 0, 13)), cam = CAMERA_POSITION_WORLD;
    float rate = (7.0 + floor(g.x * 3.0)) / 8.0, t = atmo_clock.x, half_box = box * 0.5;
    vec3 p = h * box + vec3(atmo_clock.y, -drop.x * rate, atmo_clock.z);
    p = mod(p - cam, vec3(box)) - half_box;
    if (kind != 0 && kind != 2) {
        float w = 0.6 + g.y * 1.3, a = kind == 6 || kind == 7 ? 16.0 : kind == 5 ? 26.0 : 9.0;
        p += vec3(sin(t * w + g.z * 40.0), sin(t * w * 0.7 + g.x * 40.0) * 0.4, cos(t * w * 0.83 + g.y * 40.0)) * a;
    }
    float dist = length(p);
    vec3 at = p + cam, view = p / max(dist, 1.0);
    float fade = (1.0 - smoothstep(0.38, 0.5, dist / box)) * smoothstep(hollow, hollow + 0.12, dist / box + 0.12 * step(hollow, 0.0)) * smoothstep(14.0, 60.0, dist);
    float size = drop.y * mix(0.65, 1.45, g.z * g.z), pixel = dist * 0.0011;
    seed = vec2(g.x, h.x);
    glowing = kind == 4 || (kind == 3 && g.y < other.a) ? 1.0 : 0.0;
    vec2 c = VERTEX.xy;                                  // -1 to 1
    vec3 out_at;
    if (kind == 0) {
        vec3 along = normalize(speed), side = normalize(cross(along, view));
        float wide = 0.30 * size, seen = max(wide, pixel);
        out_at = at + side * c.x * seen - along * (c.y * 0.5 + 0.5) * length(speed) * 0.030 * size;
        fade *= min(wide / seen * 1.35, 1.0);
    } else {
        float r = size * (kind == 1 ? 1.15 : kind == 2 ? 1.1 : kind == 3 ? 0.95 : kind == 4 ? 0.8 : kind == 5 ? 34.0 : kind == 6 ? 3.6 : kind == 7 ? 2.6 : 1.1);
        if (glowing > 0.5 && kind == 3) r *= 0.6;
        float seen = max(r, pixel * 1.1);
        fade *= min(r * r / (seen * seen) * 1.5, 1.0);
        vec3 right = INV_VIEW_MATRIX[0].xyz, up = INV_VIEW_MATRIX[1].xyz;
        float turn = g.y * TAU + t * (g.x - 0.5) * (kind == 5 ? 0.15 : 2.5);
        if (kind == 6 || kind == 7 || (kind == 3 && glowing < 0.5)) {
            float tip = t * (1.0 + g.z * 2.2) + g.x * TAU;
            right = vec3(cos(turn), 0.0, sin(turn));
            up = vec3(-sin(turn) * cos(tip), sin(tip), cos(turn) * cos(tip));
        } else {
            vec3 a = right * cos(turn) + up * sin(turn);
            up = up * cos(turn) - right * sin(turn);
            right = a;
        }
        out_at = at + (right * c.x + up * c.y) * seen;
        if (kind != 6 && kind != 7) {
            // In a strong wind the eye sees a short streak.
            vec3 way = speed - view * dot(speed, view);
            float pace = length(way), smear = max(pace * 0.011 - seen, 0.0);
            if (smear > 0.0 && kind != 5) {
                way /= pace;
                out_at += way * dot(out_at - at, way) / seen * smear;
                fade *= inversesqrt(1.0 + smear / seen);
            }
        }
    }
    // Under a roof nothing falls, and in the wind nothing falls behind a wall. A little above the ground it is gone
    // too, so that splashes take over. Leaves, dust and what rises have no straight path: only a roof stops those.
    if (fade > 0.004) {
        float down = -speed.y * rate;
        vec2 slant = kind < 4 && down > 1.0 ? speed.xz / down : vec2(0.0);
        slant *= min(1.0, 2.2 / max(length(slant), 0.001));
        fade *= rain_reach(at, slant, reach_steps, 0.0);
    }
    if (fade < 0.004) fade = 0.0;
    UV = c;
    shade = vec4(tint.rgb * mix(0.8, 1.15, g.x), tint.a * fade);
    if (kind == 6) shade.rgb = mix(tint.rgb, other.rgb, g.x) * mix(0.55, 1.1, h.y);
    if (glowing > 0.5) shade.rgb = mix(vec3(1.6, 0.36, 0.05), vec3(2.2, 0.95, 0.25), g.x) * (0.55 + 0.45 * sin(t * (4.0 + 6.0 * g.z) + g.y * 40.0));
    if (kind == 8) shade.rgb *= 0.7 + 0.5 * sin(t * 1.4 + g.y * 40.0);
    POSITION = fade <= 0.0 ? vec4(2.0, 2.0, 2.0, 1.0) : PROJECTION_MATRIX * (VIEW_MATRIX * vec4(out_at, 1.0));
    VERTEX = (VIEW_MATRIX * vec4(out_at, 1.0)).xyz;
}

void fragment() {
    float r = length(UV), a = 1.0;
    vec3 c = shade.rgb;
    if (kind == 0) {
        a = (1.0 - UV.x * UV.x) * smoothstep(-1.0, 0.3, -UV.y) * smoothstep(1.0, 0.75, -UV.y);
    } else if (kind == 1) {
        float arms = 0.5 + 0.5 * cos(atan(UV.y, UV.x) * 6.0);
        a = smoothstep(1.0, 0.25, r) * mix(1.0, 0.55 + 0.45 * arms, smoothstep(0.15, 0.7, r));
    } else if (kind == 2) {
        a = smoothstep(1.0, 0.8, r);
        c *= 0.7 + 0.5 * sat(1.0 - length(UV - vec2(-0.3, 0.35)));
    } else if (kind == 3 && glowing < 0.5) {
        float ragged = 0.74 + 0.10 * sin(atan(UV.y, UV.x) * 2.0 + seed.x * 40.0) + 0.09 * sin(atan(UV.y, UV.x) * 5.0 + seed.y * 40.0);
        a = smoothstep(ragged, ragged - 0.40, r);
    } else if (glowing > 0.5) {
        a = exp(-r * r * 5.0);
    } else if (kind == 5) {
        a = pow(sat(1.0 - r), 1.6) * 0.16;
    } else if (kind == 6) {
        float w = 0.52 * sqrt(sat(1.0 - UV.y * UV.y)) * (1.0 - 0.45 * UV.y);
        a = step(abs(UV.x), w);
        c *= 0.72 + 0.28 * smoothstep(0.0, 0.10, abs(UV.x));
    } else if (kind == 7) {
        float w = 0.72 * sqrt(sat(1.0 - UV.y * UV.y)) * (0.75 + 0.35 * UV.y);
        a = step(abs(UV.x), w) * step(UV.y, 0.94 - 0.35 * sat(1.0 - abs(UV.x) * 5.0));
        c *= 0.82 + 0.22 * UV.y;
    } else {
        a = exp(-r * r * 4.0);
    }
    a *= shade.a;
    if (a < 0.004) discard;
    if (glowing < 0.5) c += atmo_flash.rgb * 0.35;
    ALBEDO = to_buffer(c);
    ALPHA = sat(a);
}
