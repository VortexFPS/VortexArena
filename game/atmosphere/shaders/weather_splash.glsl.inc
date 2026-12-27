// The small crowns where drops hit the ground. Like the drops, they are worked out and never simulated.
shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never, shadows_disabled, skip_vertex_transform;
//@SHARED@
//@MAP@
uniform vec4 tint = vec4(1.0);
uniform vec3 shape = vec3(900.0, 1.0, 8.0);   // side of the box, size, places looked at on the way back to the sky
uniform vec3 slant = vec3(0.0);               // sideways motion of the drops in x and z for each unit fallen

varying flat vec3 life;     // age, seed, opacity

void vertex() {
    float box = shape.x, size = shape.y;
    vec3 h = hash3(ivec3(INSTANCE_ID, 3, 5)), cam = CAMERA_POSITION_WORLD;
    float beat = atmo_clock.x * (3.2 + h.z * 1.2) + h.x * 16.0;
    int turn = int(floor(beat)) & 65535;
    vec3 g = hash3(ivec3(INSTANCE_ID, turn, 77));
    float age = fract(beat);
    vec2 q = mod(g.xy * box - cam.xz, vec2(box)) - box * 0.5;
    vec3 at = vec3(cam.x + q.x, 0.0, cam.z + q.y);
    float top = top_at(at), dist = length(vec3(q.x, top - cam.y, q.y));
    float fade = (1.0 - age) * (1.0 - smoothstep(0.32, 0.5, dist / box));
    if (top > -60000.0 && fade >= 0.01) fade *= rain_reach(vec3(at.x, top + 1.0, at.z), slant.xy, int(shape.z), 2.0);
    life = vec3(age, g.z, fade * tint.a);
    UV = VERTEX.xy;
    if (top < -60000.0 || fade < 0.01) {
        POSITION = vec4(2.0, 2.0, 2.0, 1.0);
    } else {
        at.y = top + 0.4;
        vec3 side = normalize(vec3(q.y, 0.0, -q.x));
        vec3 w = at + side * VERTEX.x * size * (2.2 + 3.0 * age) + vec3(0.0, VERTEX.y * 0.5 + 0.5, 0.0) * size * 4.6 * sin(min(age * 1.5 + 0.25, 1.0) * PI);
        VERTEX = (VIEW_MATRIX * vec4(w, 1.0)).xyz;
        POSITION = PROJECTION_MATRIX * vec4(VERTEX, 1.0);
    }
}

void fragment() {
    // A handful of droplets on arcs, and the thin sheet they come from.
    float y = UV.y * 0.5 + 0.5, a = 0.0;
    for (int i = 0; i < 5; i++) {
        float k = fract(life.y * (3.7 + float(i) * 2.13)) * 2.0 - 1.0;
        vec2 d = vec2(UV.x - k * (0.35 + 0.6 * life.x), y - (0.45 + 0.5 * fract(k * 7.7)) * (1.0 - k * k * 0.5));
        a += smoothstep(0.17, 0.05, length(d * vec2(1.0, 0.75)));
    }
    float sheet = smoothstep(0.16, 0.0, abs(abs(UV.x) - 0.40 - 0.35 * life.x - y * 0.18)) * smoothstep(0.55, 0.0, y);
    a = sat(a * 0.8 + sheet * 0.7) * life.z;
    if (a < 0.01) discard;
    ALBEDO = to_buffer(tint.rgb + atmo_flash.rgb * 0.4);
    ALPHA = a;
}
