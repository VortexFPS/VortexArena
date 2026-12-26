// What the weather leaves on the ground: a wet film, puddles with rings, a layer of snow or ash. One pass over
// the screen that finds each pixel's place in the map from the depth picture, so it works on every surface
// without touching a single map material.
shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never, depth_test_disabled, fog_disabled, shadows_disabled, blend_premul_alpha;
//@DEFINES@
//@SHARED@
//@MAP@
uniform sampler2D depth_tex : hint_depth_texture, filter_nearest, repeat_disable;
#if HIGH
uniform sampler2D screen_tex : hint_screen_texture, filter_linear, repeat_disable;
#endif
uniform sampler2D noise : filter_linear_mipmap, repeat_enable;
uniform samplerCube mirror : source_color, filter_linear;
uniform vec4 ground = vec4(0.0);        // wetness, puddles, ripples, cover
uniform vec3 cover_tint = vec3(1.0);
uniform vec3 water_tint = vec3(0.02);
uniform vec3 glow_tint = vec3(0.0);
uniform vec3 sky_light = vec3(0.5);

void vertex() { POSITION = vec4(VERTEX.xy, 1.0, 1.0); }

float cut(float a, float b, float x) { return smoothstep(a, b, x); }

// Rings from drops. Returns the slope of the water.
vec2 rings(vec2 p, float cell, float amount) {
    vec2 sum = vec2(0.0), q = p / cell, base = floor(q);
    for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++) {
            ivec2 c = ivec2(base) + ivec2(x, y);
            float beat = atmo_clock.x * 1.15 + hash3(ivec3(c, 11)).x;
            vec3 h = hash3(ivec3(c, 40 + (int(floor(beat)) & 4095)));
            if (h.z > amount) continue;
            float t = fract(beat);
            vec2 d = q - (vec2(c) + 0.2 + 0.6 * h.xy);
            float r = length(d) + 1e-4, front = t * 0.95;
            float w = sin((r - front) * 34.0) * exp(-abs(r - front) * 11.0) * (1.0 - t) * (1.0 - t) * step(r, front + 0.12);
            sum += d / r * w;
        }
    return sum;
}

void fragment() {
    float depth = texture(depth_tex, SCREEN_UV).r;
    if (depth <= 0.0) discard;
    mat4 to_world = INV_VIEW_MATRIX * INV_PROJECTION_MATRIX;
    vec2 px = 1.0 / VIEWPORT_SIZE;
    #define AT(uv, z) (to_world * vec4((uv) * 2.0 - 1.0, z, 1.0))
    vec4 h0 = AT(SCREEN_UV, depth);
    vec3 p = h0.xyz / h0.w, cam = INV_VIEW_MATRIX[3].xyz, look = p - cam;
    float dist = length(look);
    look /= dist;

    // Openness, softened over the four nearest texels of the shelter map.
    float open = 1.0, above = 0.0;
    if (map_rect.w > 0.5) {
        vec2 q = map_at(p) + (texture(noise, p.xz / 125.0).ga - 0.5) * vec2(1.2, 0.5) - 0.5, f = fract(q);
        ivec2 c = ivec2(floor(q)), size = textureSize(top_map, 0);
        if (c.x < 0 || c.y < 0 || c.x + 1 >= size.x || c.y + 1 >= size.y) discard;
        vec4 t = vec4(texelFetch(top_map, c, 0).r, texelFetch(top_map, c + ivec2(1, 0), 0).r,
            texelFetch(top_map, c + ivec2(0, 1), 0).r, texelFetch(top_map, c + ivec2(1, 1), 0).r);
        vec4 w = vec4((1.0 - f.x) * (1.0 - f.y), f.x * (1.0 - f.y), (1.0 - f.x) * f.y, f.x * f.y);
        float slack = 5.0 + map_rect.z;
        open = dot(w, smoothstep(vec4(p.y + slack + 4.0), vec4(p.y + slack), t));
        above = p.y - max(max(t.x, t.y), max(t.z, t.w));
    }
    if (open < 0.004) discard;

    // The normal, from whichever neighbour on each side lies on the same surface.
    float l = texture(depth_tex, SCREEN_UV - vec2(px.x, 0.0)).r, r = texture(depth_tex, SCREEN_UV + vec2(px.x, 0.0)).r;
    float u = texture(depth_tex, SCREEN_UV - vec2(0.0, px.y)).r, d = texture(depth_tex, SCREEN_UV + vec2(0.0, px.y)).r;
    bool left = abs(l - depth) < abs(r - depth), up = abs(u - depth) < abs(d - depth);
    vec4 hx = left ? AT(SCREEN_UV - vec2(px.x, 0.0), l) : AT(SCREEN_UV + vec2(px.x, 0.0), r);
    vec4 hy = up ? AT(SCREEN_UV - vec2(0.0, px.y), u) : AT(SCREEN_UV + vec2(0.0, px.y), d);
    vec3 n = normalize(cross(hx.xyz / hx.w - p, hy.xyz / hy.w - p) + vec3(0.0, 1e-7, 0.0));
    if (dot(n, look) > 0.0) n = -n;

    float grounded = 1.0 - cut(5.0 + map_rect.z, 12.0 + map_rect.z, above);
    float foot = dist * 0.0014 / max(abs(dot(n, look)), 0.08);        // units under one pixel
    #define LOD(tile) max(log2(foot * 256.0 / (tile)), 0.0)
    float big = textureLod(noise, p.xz / 1250.0, LOD(1250.0)).r, basin = textureLod(noise, p.xz / 620.0 + 0.31, LOD(620.0)).r;
    vec4 fine = textureLod(noise, p.xz / 250.0, LOD(250.0));

    // Wet film. Walls get streaks, floors get all of it.
    float wet = ground.x * open * mix(0.45 + 0.4 * fine.g, 1.0, cut(0.2, 0.7, n.y));
    // Puddles: only on level ground, first where the shelter map says water would collect.
    float level = cut(0.955, 0.99, n.y) * grounded * open, pool = 0.0;
    if (ground.y > 0.0 && level > 0.0) {
        float low = map_rect.w > 0.5 ? texture(low_map, (map_at(p)) / vec2(textureSize(low_map, 0))).r - 0.5 : 0.0;
        float fill = big * 0.34 + basin * 0.52 + fine.r * 0.10 + fine.g * 0.04 + clamp(low * 0.55, -0.12, 0.20);
        float shore = 0.80 - ground.y * 0.46;
        pool = cut(shore - 0.004, shore + 0.014, fill) * level;
        wet = max(wet, cut(shore - 0.10, shore, fill) * level * min(ground.y * 3.0, 1.0));
    }
    float cover = 0.0;
    if (ground.w > 0.0) {
        float lie = cut(0.45, 0.85, n.y) * grounded * open, patchy = big * 0.5 + fine.r * 0.3 + fine.g * 0.2;
        cover = cut(0.98 - ground.w * 1.05, 1.16 - ground.w * 1.0, patchy + ground.w * 0.22) * lie;
        cover *= mix(0.86, 1.0, fine.a);
        // Puddles stay open water in thin snow and freeze over in deep snow.
        cover *= 1.0 - pool * (1.0 - ground.w);
        pool *= 1.0 - cover;
        wet *= 1.0 - cover * 0.6;
    }
    if (wet + pool + cover < 0.004) discard;

    vec3 m = n;
    if (pool > 0.01 && ground.z > 0.0 && dist < 1400.0) {
        vec2 s = rings(p.xz, 26.0, ground.z) + rings(p.xz + 13.7, 41.0, ground.z) * 0.8;
        m = normalize(n + vec3(s.x, 0.0, s.y) * 0.46 * (1.0 - cut(500.0, 1400.0, dist)));
    }
    vec2 breeze = (textureLod(noise, p.xz / 125.0 + atmo_clock.yz * 0.00012, LOD(125.0)).rg - 0.5) * 0.028;
    m = normalize(m + vec3(breeze.x, 0.0, breeze.y) * pool + (vec3(fine.g, 0.5, fine.r) - 0.5) * 0.22 * (1.0 - pool));

    float facing = sat(-dot(m, look));
    // Standing water is given more shine than physics would, because the ground of these maps is lit so much darker
    // than their sky. Without it puddles read as stains.
    float fresnel = mix(0.03 + 0.97 * pow(1.0 - facing, 5.0), 0.15 + 0.85 * pow(1.0 - facing, 3.0), pool);
    vec3 way = reflect(look, m);
    way.y = abs(way.y) + 0.02;
    way = normalize(way);
    vec3 seen = textureLod(mirror, way, 0.0).rgb;
    if (atmo_overcast.a > 0.001) { vec4 k = deck(way, noise); seen = mix(seen, k.rgb, k.a); }
    if (pool > 0.02 && map_rect.w > 0.5) {
        // Walls and roofs in the water, from the shelter map: dark shapes, but in the right places.
        float s = 14.0 + 10.0 * fine.a, hit = 0.0;
        for (int i = 0; i < 9; i++) {
            vec3 q = p + way * s;
            hit = max(hit, cut(0.0, 6.0 + s * 0.12, top_at(q) - q.y));
            s *= 1.5;
        }
        seen = mix(seen, sky_light * 0.05 + atmo_fog.rgb * atmo_fog.a * 0.25, hit * 0.88);
    }
    #if HIGH
    if (pool > 0.02) {
        // Follow the reflected ray through the depth picture.
        mat4 to_clip = PROJECTION_MATRIX * VIEW_MATRIX;
        float s = 6.0 + 3.0 * fract(52.9829189 * fract(dot(FRAGCOORD.xy, vec2(0.06711056, 0.00583715)))), before = 0.0;
        for (int i = 0; i < 22; i++) {
            vec3 q = p + n * 1.5 + way * s;
            vec4 c = to_clip * vec4(q, 1.0);
            if (c.w <= 1.0) break;
            vec2 uv = c.xy / c.w * 0.5 + 0.5;
            if (uv.x < 0.0 || uv.y < 0.0 || uv.x > 1.0 || uv.y > 1.0) break;
            float z = texture(depth_tex, uv).r;
            vec4 b = INV_PROJECTION_MATRIX * vec4(uv * 2.0 - 1.0, z, 1.0);
            float behind = c.w - (-b.z / b.w);
            if (z > 0.0 && behind > 0.0 && behind < (s - before) * 1.6 + 6.0) {
                // Close in on the place where the ray meets the surface. Without this neighbouring pixels pick
                // different spots and the picture breaks into dots.
                float near = before, far = s;
                for (int k = 0; k < 5; k++) {
                    float mid = (near + far) * 0.5;
                    vec4 e = to_clip * vec4(p + n * 1.5 + way * mid, 1.0);
                    vec2 at = e.xy / e.w * 0.5 + 0.5;
                    vec4 g = INV_PROJECTION_MATRIX * vec4(at * 2.0 - 1.0, texture(depth_tex, at).r, 1.0);
                    if (e.w + g.z / g.w > 0.0) { far = mid; uv = at; } else near = mid;
                }
                vec2 edge = smoothstep(vec2(0.0), vec2(0.08), uv) * smoothstep(vec2(0.0), vec2(0.08), 1.0 - uv);
                seen = mix(seen, from_buffer(textureLod(screen_tex, uv, 0.0).rgb), edge.x * edge.y);
                break;
            }
            before = s;
            s *= 1.33;
        }
    }
    #endif

    // Combine: the ground shows through by "keep", and "add" is light on top of it.
    float keep = mix(1.0, 0.62, wet);
    vec3 add = seen * fresnel * wet * 0.65;
    keep = mix(keep, 0.12 * (1.0 - fresnel * 0.7), pool);
    vec3 shine = vec3(0.0);
    if (glow_tint.g + glow_tint.r + glow_tint.b > 0.0 && pool > 0.0) {
        // Glowing liquid: bright threads that wander, over a dim body.
        vec2 q = p.xz / 210.0 + (textureLod(noise, p.xz / 330.0 + atmo_clock.x * 0.011, LOD(330.0)).rg - 0.5) * 0.7;
        float thread = 1.0 - abs(textureLod(noise, q - atmo_clock.x * 0.008, LOD(210.0)).r * 2.0 - 1.0);
        shine = glow_tint * (0.10 + 0.22 * big + 0.75 * pow(thread, 7.0));
    }
    add = mix(add, seen * fresnel + water_tint * sky_light * 0.35 + shine, pool);
    // Low drifts, lit from one side.
    float drift = cover > 0.0 ? (textureLod(noise, p.xz / 420.0, LOD(420.0)).r - textureLod(noise, (p.xz + vec2(7.0, 5.0)) / 420.0, LOD(420.0)).r) * 2.2
        + (fine.r - textureLod(noise, (p.xz + vec2(3.0, 2.0)) / 250.0, LOD(250.0)).r) * 1.3 : 0.0;
    vec3 heap = cover_tint * sky_light * (0.84 + 0.18 * fine.r + 0.10 * (fine.a - 0.5) + clamp(drift, -0.22, 0.22)) + atmo_flash.rgb * cover_tint * 0.5;
    float haze = exp(-dist * atmo_fog.a * 0.0021);
    add *= haze;
    heap = mix(atmo_fog.rgb, heap, haze);
    #if HIGH
    vec3 under = from_buffer(textureLod(screen_tex, SCREEN_UV, 0.0).rgb);
    float lit = dot(under, vec3(0.2126, 0.7152, 0.0722));
    // Let the shadows of the map show on the snow.
    heap *= mix(0.62, 1.12, sat(lit * 5.0));
    ALBEDO = to_buffer(mix(under * keep + add, heap, cover));
    ALPHA = 1.0;
    #else
    // The buffer may hold display values, where light does not simply add. Assume an ordinary ground colour.
    float k = dp_framebuffer > 0.5 ? pow(keep, 1.0 / 2.2) : keep;
    vec3 glow = dp_framebuffer > 0.5 ? max(to_display(from_display(vec3(0.22 * k)) + add) - 0.22 * k, vec3(0.0)) : add;
    float a = cover * 0.93;
    ALBEDO = glow * (1.0 - a) + to_buffer(heap) * a;
    ALPHA = 1.0 - k * (1.0 - a);
    #endif
}
