// Values that change every frame, shared by the sky, the ground, the fog and everything that falls.
global uniform float dp_framebuffer;   // 1: the 3D buffer holds display values, 0: linear light
global uniform vec4 atmo_clock;        // seconds, wind shift x and z in units, sky brightness
global uniform vec4 atmo_overcast;     // rgb, amount
global uniform vec4 atmo_fog;          // rgb, amount
global uniform vec4 atmo_flash;        // rgb of the lightning at this moment, direction in radians
global uniform vec4 atmo_bolt;         // seed, brightness, distance (0 near, 1 far), unused

vec3 to_display(vec3 c) { return mix(c * 12.92, 1.055 * pow(max(c, vec3(0.0)), vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), c)); }
vec3 from_display(vec3 c) { return mix(c / 12.92, pow((max(c, vec3(0.0)) + 0.055) / 1.055, vec3(2.4)), step(vec3(0.04045), c)); }
vec3 to_buffer(vec3 c) { return dp_framebuffer > 0.5 ? to_display(c) : c; }
vec3 from_buffer(vec3 c) { return dp_framebuffer > 0.5 ? from_display(c) : c; }
float sat(float x) { return clamp(x, 0.0, 1.0); }

uvec3 pcg3(uvec3 v) {
    v = v * 1664525u + 1013904223u;
    v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
    v ^= v >> uvec3(16u);
    v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
    return v;
}
vec3 hash3(ivec3 p) { return vec3(pcg3(uvec3(p + ivec3(32768)))) * (1.0 / 4294967296.0); }

// A closed cloud deck seen from below. "noise" is the shared noise picture.
vec4 deck(vec3 d, sampler2D noise) {
    vec2 p = d.xz / (max(d.y, 0.0) + 0.16);
    vec2 drift = atmo_clock.yz * 0.00002;
    float big = textureLod(noise, p * 0.055 - drift, 0.0).r;
    vec2 warp = vec2(big, textureLod(noise, p * 0.055 - drift + 0.37, 0.0).r) - 0.5;
    float mid = textureLod(noise, p * 0.16 - drift * 2.6 + warp * 0.10, 0.0).r;
    float fine = textureLod(noise, p * 0.47 - drift * 5.0 + warp * 0.24, 0.0).g;
    float n = big * 0.5 + mid * 0.33 + fine * 0.17;
    float amount = atmo_overcast.a;
    float cover = smoothstep(1.02 - amount * 1.02, 1.32 - amount * 1.02, n + amount * 0.35);
    float low = exp(-max(d.y, 0.0) * 7.0);
    float relief = smoothstep(0.30, 0.70, big * 0.45 + mid * 0.35 + fine * 0.20);
    vec3 c = atmo_overcast.rgb * mix(mix(0.42, 1.38, relief), 1.12, low * 0.8);
    // Lightning lights the thin parts of the deck most, near where it struck.
    float near = 0.25 + 0.75 * pow(sat(0.5 + 0.5 * dot(normalize(d.xz + 1e-4), vec2(cos(atmo_flash.a), -sin(atmo_flash.a)))), 3.0);
    c += atmo_flash.rgb * near * mix(0.25, 1.0, relief) * 0.8;
    return vec4(c, mix(cover, amount, low * 0.7));
}
