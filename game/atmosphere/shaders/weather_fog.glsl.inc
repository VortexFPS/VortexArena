// Fog that lies on the ground, and on the High setting banks of fog that drift through the open.
shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never, depth_test_disabled, fog_disabled, shadows_disabled;
//@DEFINES@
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
uniform vec4 layer = vec4(0.0, 160.0, 0.0, 0.0);   // density, depth of the layer, height of its floor, drift

uniform sampler2D ground_map : filter_linear, repeat_disable;

// Height of the open ground around a place. The mist lies on it.
float ground_at(vec3 p) {
    if (map_rect.w < 0.5) return layer.z;
    return texture(ground_map, (vec2(p.x, -p.z) - map_rect.xy) / (160.0 * vec2(textureSize(ground_map, 0)))).r;
}

void vertex() { POSITION = vec4(VERTEX.xy, 1.0, 1.0); }

void fragment() {
    float depth = DEPTH_AT(SCREEN_UV);
    vec4 h = INV_VIEW_MATRIX * INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, CLIP_Z(max(depth, 1e-7)), 1.0);
    vec3 cam = INV_VIEW_MATRIX[3].xyz, ray = h.xyz / h.w - cam;
    float dist = length(ray);
    ray /= dist;
    if (depth <= 0.0) dist = 6000.0;
    float H = layer.y * 0.45, thick = layer.x * 0.0085, sum = 0.0;
    #if MARCH
    const int steps = 18;
    // Only the part of the ray that can be inside the layer.
    float base = max(ground_at(cam), ground_at(cam + ray * min(dist, 1600.0) * 0.5));
    base = max(base, ground_at(cam + ray * min(dist, 3200.0)));
    float roof = base + layer.y * 2.2, near = 0.0, far = min(dist, 3200.0);
    if (cam.y > roof) near = ray.y < -1e-4 ? (roof - cam.y) / ray.y : 1e9;
    else if (ray.y > 1e-4) far = min(far, (roof - cam.y) / ray.y);
    if (near < far) {
        float jitter = fract(52.9829189 * fract(dot(FRAGCOORD.xy, vec2(0.06711056, 0.00583715))));
        float before = near;
        for (int i = 0; i < steps; i++) {
            float x = (float(i) + 1.0) / float(steps), at = near + (far - near) * x * x, size = at - before;
            vec3 p = cam + ray * (at - size * jitter);
            before = at;
            float y = (p.y - ground_at(p)) / H;
            float big = textureLod(noise, (p.xz - atmo_clock.yz) / 2500.0 + p.y * 0.0004, 0.0).r;
            float small = textureLod(noise, (p.xz - atmo_clock.yz * 1.5) / 625.0 + vec2(p.y * 0.0016, atmo_clock.x * 0.004), 0.0).g;
            float bank = mix(1.0, smoothstep(0.30, 0.78, big * 0.68 + small * 0.32) * 2.1, layer.w);
            float cover = top_at(p) > p.y + 8.0 ? 0.35 : 1.0;
            sum += exp(-max(y, 0.0) * mix(1.0, 1.6 - big * 1.1, layer.w)) * bank * cover * size;
        }
    }
    sum *= thick;
    #else
    // The exact amount for a layer that thins out with height.
    float reach = min(dist, 2400.0);
    float base = ground_at(cam) * 0.4 + ground_at(cam + ray * reach * 0.4) * 0.35 + ground_at(cam + ray * reach * 0.85) * 0.25;
    float a = clamp((cam.y - base) / H, -0.2, 30.0), k = ray.y * dist / H;
    float mean = abs(k) < 1e-3 ? 1.0 : (1.0 - exp(-clamp(k, -30.0, 60.0))) / k;
    sum = exp(-a) * mean * dist;
    vec3 p = cam + ray * min(dist, max(300.0, dist * 0.6));
    float big = textureLod(noise, (p.xz - atmo_clock.yz) / 2500.0, 1.0).r;
    sum *= thick * mix(1.0, 0.35 + big * 1.3, layer.w) * (depth > 0.0 && top_at(cam + ray * dist) > cam.y + ray.y * dist + 12.0 ? 0.5 : 1.0);
    #endif
    float amount = 1.0 - exp(-sum);
    if (amount < 0.003) discard;
    ALBEDO = to_buffer(atmo_fog.rgb);
    // A little noise hides the steps between shades.
    ALPHA = sat(amount * 0.96 + (fract(52.98 * fract(dot(FRAGCOORD.xy, vec2(0.0671, 0.0058)))) - 0.5) / 180.0);
}
