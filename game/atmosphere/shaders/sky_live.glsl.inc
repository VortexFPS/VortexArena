// The sky as the game draws it: baked pictures, plus everything that moves or changes with the weather.
shader_type sky;
//@DEFINES@
//@SHARED@

#if SKY_BAKED
uniform samplerCube scene : source_color, filter_linear;
uniform samplerCube clouds : source_color, filter_linear;
uniform float has_clouds = 0.0;
uniform vec3 flow = vec3(0.0);       // how far the clouds move in one period, compared with their height; period in seconds
uniform vec4 sun_dir = vec4(0.0, 1.0, 0.0, 0.01);   // half width in radians
uniform vec4 sun2_dir = vec4(0.0, 1.0, 0.0, 0.01);
uniform vec3 sun_color = vec3(0.0);  // black: no disc, or a moon that is part of the picture
uniform vec3 sun2_color = vec3(0.0);
uniform vec2 stars = vec2(0.0);      // amount, 1 = visible below the horizon as well
#elif SKY_CUBE
uniform samplerCube sky_cube : source_color, filter_linear;
#else
uniform sampler2D face_px : source_color, filter_linear, repeat_disable;
uniform sampler2D face_nx : source_color, filter_linear, repeat_disable;
uniform sampler2D face_py : source_color, filter_linear, repeat_disable;
uniform sampler2D face_ny : source_color, filter_linear, repeat_disable;
uniform sampler2D face_pz : source_color, filter_linear, repeat_disable;
uniform sampler2D face_nz : source_color, filter_linear, repeat_disable;
#endif
uniform sampler2D noise : filter_linear_mipmap, repeat_enable;

#if SKY_BAKED
// Sample a pixel's footprint in direction space so the filter crosses face
// boundaries. A rotated pattern avoids repeating rows when turning the camera.
// A magnified face needs only the centre sample.
vec4 landscape(vec3 d, vec3 dx, vec3 dy) {
    float major = max(max(abs(d.x), abs(d.y)), abs(d.z));
    float span = max(length(dx), length(dy)) * (0.5 * float(textureSize(scene, 0).x)) / major;
    if (span <= 1.10) return textureLod(scene, d, 0.0);
    vec3 u = dx * 0.375 + dy * 0.125;
    vec3 v = dy * 0.375 - dx * 0.125;
    vec4 a = (textureLod(scene, d + u, 0.0) + textureLod(scene, d - u, 0.0)
            + textureLod(scene, d + v, 0.0) + textureLod(scene, d - v, 0.0)) * 0.25;
    if (span >= 1.65) return a;
    return mix(textureLod(scene, d, 0.0), a, smoothstep(1.10, 1.65, span));
}

// The same arrangement as the review pictures (sky_main.glsl.inc), with a slow twinkle.
vec3 star_field(vec3 d, float width) {
    vec3 sum = vec3(0.0);
    for (int k = 0; k < 2; k++) {
        float s = k == 0 ? 90.0 : 210.0;
        vec3 a = abs(d);
        int ax = a.x > a.y && a.x > a.z ? 0 : a.y > a.z ? 1 : 2;
        vec2 q = (ax == 0 ? d.yz : ax == 1 ? d.xz : d.xy) / (ax == 0 ? a.x : ax == 1 ? a.y : a.z) * s;
        float side = ax == 0 ? d.x : ax == 1 ? d.y : d.z;
        ivec2 c = ivec2(floor(q));
        vec3 h = hash3(ivec3(c, ax * 2 + (side > 0.0 ? 1 : 0) + k * 10 + 2000));
        if (h.z > (k == 0 ? 0.018 : 0.04) * min(stars.x, 1.5)) continue;
        vec2 o = vec2(c) + 0.2 + 0.6 * h.xy;
        float r = length(q - o) / s;
        float m = (pow(fract(h.z * 6110.0), 12.0) * 2.6 + 0.09) * (k == 0 ? 1.0 : 0.55);
        m *= 0.82 + 0.18 * sin(atmo_clock.x * (1.5 + 3.0 * h.x) + h.y * 40.0);
        sum += mix(vec3(1.0, 0.8, 0.6), vec3(0.7, 0.82, 1.0), fract(h.x * 57.0)) * m * exp(-r * r / (width * width * 0.55));
    }
    return sum;
}

vec3 disc(vec3 d, vec4 at, vec3 c, float halo) {
    float a = acos(clamp(dot(d, at.xyz), -1.0, 1.0)) / at.w;
    return c * (smoothstep(1.03, 0.97, a) * 2.5 + halo / (1.0 + a * a * 0.6));
}

vec4 cloud_layer(vec3 d) {
    if (flow.z <= 0.0 || abs(d.y) < 0.004) return texture(clouds, d);
    // Two copies slide along and take turns. Each fades out before it has moved far from where it was baked.
    float t = atmo_clock.x / flow.z;
    vec2 p = d.xz / abs(d.y);
    float a = fract(t), b = fract(t + 0.5), y = sign(d.y);
    vec4 one = texture(clouds, vec3(p.x - flow.x * (a - 0.5), y, p.y - flow.y * (a - 0.5)));
    vec4 two = texture(clouds, vec3(p.x - flow.x * (b - 0.5), y, p.y - flow.y * (b - 0.5)));
    return mix(two, one, 1.0 - abs(2.0 * a - 1.0));
}
#endif

float bolt(vec3 d) {
    float az = atan(-d.z, d.x), seed = atmo_bolt.x;
    float x = mod(az - atmo_flash.a + PI, TAU) - PI;
    if (abs(x) > 0.5 || d.y < -0.05 || d.y > 0.75) return 0.0;
    float sum = 0.0, scale = mix(1.0, 0.45, atmo_bolt.z);
    for (int k = 0; k < 3; k++) {
        float from = k == 0 ? 0.62 : 0.22 + 0.18 * fract(seed * (3.1 + float(k)));
        if (d.y > from * scale + 0.1) continue;
        float y = d.y / scale, path = 0.0, size = 0.085;
        for (int o = 0; o < 5; o++) {
            float f = y * (3.5 * pow(2.1, float(o))) + seed * 17.0 + float(k) * 5.3, i = floor(f);
            float u = hash3(ivec3(int(i), o, int(seed * 977.0) + k)).x, v = hash3(ivec3(int(i) + 1, o, int(seed * 977.0) + k)).x;
            path += (mix(u, v, fract(f)) - 0.5) * size;
            size *= 0.55;
        }
        path += float(k) * (0.62 - y) * (k == 1 ? 0.32 : -0.24) * (k == 0 ? 0.0 : 1.0);
        float off = abs(x - path * scale) / scale, w = k == 0 ? 0.0022 : 0.0012;
        sum += (w / (off + w * 0.35) * 0.9 + exp(-off * 60.0) * 0.18) * (k == 0 ? 1.0 : 0.5) * smoothstep(from * scale + 0.1, from * scale, d.y);
    }
    return sum;
}

vec3 original(vec3 dir) {
#if SKY_CUBE
    return texture(sky_cube, vec3(dir.x, -dir.z, dir.y)).rgb;
#elif SKY_SIX
    vec3 q = vec3(dir.x, -dir.z, dir.y), a = abs(q);
    vec3 n = q / max(a.x, max(a.y, a.z));
    if (a.x >= a.y && a.x >= a.z)
        return n.x > 0.0 ? textureLod(face_px, vec2((1.0 - n.z) * 0.5, (1.0 - n.y) * 0.5), 0.0).rgb
                         : textureLod(face_nx, vec2((1.0 + n.z) * 0.5, (1.0 - n.y) * 0.5), 0.0).rgb;
    if (a.y >= a.z)
        return n.y > 0.0 ? textureLod(face_py, vec2((1.0 + n.x) * 0.5, (1.0 + n.z) * 0.5), 0.0).rgb
                         : textureLod(face_ny, vec2((1.0 + n.x) * 0.5, (1.0 - n.z) * 0.5), 0.0).rgb;
    return n.z > 0.0 ? textureLod(face_pz, vec2((1.0 + n.x) * 0.5, (1.0 - n.y) * 0.5), 0.0).rgb
                     : textureLod(face_nz, vec2((1.0 - n.x) * 0.5, (1.0 - n.y) * 0.5), 0.0).rgb;
#else
    return vec3(0.0);
#endif
}

void sky() {
    vec3 d = EYEDIR, c;
    float land = 0.0, nearness = 0.0;
#if SKY_BAKED
    vec4 base = landscape(d, dFdx(d), dFdy(d));
    c = base.rgb;
    land = smoothstep(0.44, 0.56, base.a);
    nearness = pow(sat((base.a - 0.6) / 0.4), 2.0);
    float hidden = sat(base.a / 0.4);
    if (!AT_CUBEMAP_PASS && land < 1.0) {
        vec3 glow = vec3(0.0);
        float dark = pow(sat(1.0 - dot(c, vec3(0.2126, 0.7152, 0.0722)) * 32.0), 2.0);
        if (stars.x > 0.0 && dark > 0.0)
            glow = star_field(d, max(length(fwidth(d)), 0.0006)) * dark * min(stars.x, 1.5) * (stars.y > 0.5 ? 1.0 : smoothstep(-0.02, 0.12, d.y));
        if (sun_color.r + sun_color.g + sun_color.b > 0.0) glow += disc(d, sun_dir, sun_color, 0.35);
        if (sun2_color.r + sun2_color.g + sun2_color.b > 0.0) glow += disc(d, sun2_dir, sun2_color, 0.3);
        c += glow * (1.0 - hidden) * (1.0 - land);
    }
    if (has_clouds > 0.5) {
        vec4 k = cloud_layer(d);
        c = mix(c, c * (1.0 - k.a) + k.rgb, 1.0 - land);
    }
#else
    c = original(d);
#endif
    // Weather: a cloud deck in the sky, less light and more haze on the land.
    float amount = atmo_overcast.a;
    if (amount > 0.001) {
        vec4 k = deck(d, noise);
        float above = smoothstep(-0.02, 0.05, d.y);
        vec3 open = mix(c, k.rgb, k.a * mix(amount, 1.0, above));
        float grey = dot(c, vec3(0.2126, 0.7152, 0.0722));
        // No sun: glints on water and lit slopes come down to the brightness of the clouds.
        float cap = dot(atmo_overcast.rgb, vec3(0.2126, 0.7152, 0.0722)) * 0.9 + 0.02;
        float calm = mix(1.0, min(1.0, cap / max(grey, 1e-4)), amount);
        c *= calm;
        grey *= calm;
        vec3 dull = mix(c, vec3(grey), amount * 0.55) * mix(1.0, 0.55, amount);
        dull = mix(dull, atmo_overcast.rgb, amount * mix(0.50, 0.08, sqrt(nearness)));
        dull += atmo_flash.rgb * 0.10;
        c = mix(open, dull, land);
    }
    if (!AT_CUBEMAP_PASS && atmo_bolt.y > 0.001) c += atmo_flash.rgb * bolt(d) * atmo_bolt.y * (1.0 - land) * 2.2;
    if (atmo_fog.a > 0.001) {
        // Thicker toward the horizon. Land nearby keeps its shape, and far mountains stay as outlines in thin fog.
        float veil = atmo_fog.a * mix(1.15 / (max(d.y, 0.0) + 0.28), 1.0 + 2.4 * (1.0 - nearness), land);
        c = mix(c, atmo_fog.rgb, 1.0 - exp(-veil));
    }
    COLOR = to_buffer(c);
}
