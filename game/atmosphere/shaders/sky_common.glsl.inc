// Shared by every pass of the sky generator. Metres, Y up, the map at the origin's column.
#version 450
//@DEFINES@
layout(local_size_x = 8, local_size_y = 8) in;

layout(set = 0, binding = 0, std430) readonly buffer Params { float P[]; };
layout(set = 0, binding = 1, std430) buffer Env { vec4 E[]; };
layout(push_constant) uniform Push {
    vec4 right;   // w: samples per side
    vec4 down;    // w: width of one sample, radians
    vec4 fwd;     // w: 1 = one finished picture (clouds, stars and sun included)
    ivec4 area;   // offset x, offset y, full width, full height
} pc;

#define PI 3.14159265
#define TAU 6.2831853
#define EARTH 6360000.0
#define CURVE (0.5 / EARTH)
#define SUN_E 20.0

float sat(float x) { return clamp(x, 0.0, 1.0); }
vec3 sat(vec3 x) { return clamp(x, 0.0, 1.0); }
float lum(vec3 c) { return dot(c, vec3(0.2126, 0.7152, 0.0722)); }
float remap(float x, float a, float b, float c, float d) { return c + (x - a) / (b - a) * (d - c); }
vec3 lin(vec3 c) { return pow(c, vec3(2.2)); }
vec3 leafy() { vec3 c = lin(vec3(P_PLANTS)); return mix(vec3(lum(c)), c, 0.72); }

// ---- hashing and noise -------------------------------------------------------------------------------------
uvec3 pcg3(uvec3 v) {
    v = v * 1664525u + 1013904223u;
    v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
    v ^= v >> 16u;
    v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
    return v;
}
vec3 hash3(ivec3 p) { return vec3(pcg3(uvec3(p + 32768))) * (1.0 / 4294967296.0); }
vec3 hash3(vec3 p) { return hash3(ivec3(floor(p))); }
vec3 hash2(ivec2 p, int salt) { return hash3(ivec3(p, salt)); }

float vnoise(vec2 p, int salt) {
    ivec2 i = ivec2(floor(p)); vec2 f = fract(p);
    vec2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    #define G2(o) dot(hash2(i + o, salt).xy * 2.0 - 1.0, f - vec2(o))
    float r = mix(mix(G2(ivec2(0,0)), G2(ivec2(1,0)), u.x), mix(G2(ivec2(0,1)), G2(ivec2(1,1)), u.x), u.y);
    #undef G2
    return r * 1.35;
}
float vnoise(vec3 p) {
    ivec3 i = ivec3(floor(p)); vec3 f = fract(p);
    vec3 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    #define G3(o) dot(hash3(i + o) * 2.0 - 1.0, f - vec3(o))
    float r = mix(mix(mix(G3(ivec3(0,0,0)), G3(ivec3(1,0,0)), u.x), mix(G3(ivec3(0,1,0)), G3(ivec3(1,1,0)), u.x), u.y),
                  mix(mix(G3(ivec3(0,0,1)), G3(ivec3(1,0,1)), u.x), mix(G3(ivec3(0,1,1)), G3(ivec3(1,1,1)), u.x), u.y), u.z);
    #undef G3
    return r * 1.2;
}
const mat2 ROT2 = mat2(0.80, 0.60, -0.60, 0.80);
const mat3 ROT3 = mat3(0.00, 0.80, 0.60, -0.80, 0.36, -0.48, -0.60, -0.48, 0.64);
float fbm(vec2 p, int oct, int salt) {
    float a = 0.5, s = 0.0;
    for (int i = 0; i < oct; i++) { s += a * vnoise(p, salt + i); p = ROT2 * p * 2.03; a *= 0.5; }
    return s;
}
float fbm(vec3 p, int oct) {
    float a = 0.5, s = 0.0;
    for (int i = 0; i < oct; i++) { s += a * vnoise(p); p = ROT3 * p * 2.02 + 7.1; a *= 0.5; }
    return s;
}
float ridged(vec3 p, int oct) {
    float a = 0.5, s = 0.0, w = 1.0;
    for (int i = 0; i < oct; i++) {
        float n = 1.0 - abs(vnoise(p)) * 1.6; n *= n;
        s += a * n * w; w = sat(n * 1.4); p = ROT3 * p * 2.04 + 3.7; a *= 0.5;
    }
    return s;
}
// Distance to the nearest and second nearest point, and the nearest point's hash.
vec4 cells(vec2 p, int salt, out vec2 centre) {
    ivec2 i = ivec2(floor(p)); vec2 f = fract(p);
    float d1 = 9.0, d2 = 9.0; float id = 0.0, id2 = 0.0; centre = vec2(0);
    for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
        vec3 h = hash2(i + ivec2(x, y), salt);
        vec2 o = vec2(x, y) + 0.5 + (h.xy - 0.5) * 0.8;
        float d = length(o - f);
        if (d < d1) { d2 = d1; d1 = d; id = h.z; id2 = fract(h.x * 37.1 + h.y * 11.7); centre = vec2(i) + o; }
        else if (d < d2) d2 = d;
    }
    return vec4(d1, d2, id, id2);
}

vec3 direction(float azimuth, float elevation) {
    float a = radians(azimuth), e = radians(elevation);
    return vec3(cos(e) * cos(a), sin(e), -cos(e) * sin(a));
}
mat3 frame(vec3 n) {
    vec3 u = normalize(cross(abs(n.y) > 0.95 ? vec3(1, 0, 0) : vec3(0, 1, 0), n));
    return mat3(u, cross(n, u), n);
}
bool sphere(vec3 ro, vec3 rd, float r, out vec2 t) {
    float b = dot(ro, rd), c = dot(ro, ro) - r * r, d = b * b - c;
    t = vec2(-1);
    if (d < 0.0) return false;
    // Derive the nearer root from the product. Subtracting two planet-sized
    // floats otherwise quantizes the sea surface and cloud entry in half metres.
    d = sqrt(d);
    float outer = b < 0.0 ? -b + d : -b - d;
    float inner = outer == 0.0 ? 0.0 : c / outer;
    t = b < 0.0 ? vec2(inner, outer) : vec2(outer, inner);
    return true;
}
// A distance along a sphere of radius EARTH+h, without losing precision near the ground.
bool shell(float eye, float up, float h, out vec2 t) {
    float b = (EARTH + eye) * up, c = (eye - h) * (2.0 * EARTH + eye + h), d = b * b - c;
    t = vec2(-1);
    if (d < 0.0) return false;
    // Derive the nearer root from the product. Subtracting two planet-sized
    // floats otherwise quantizes the sea surface and cloud entry in half metres.
    d = sqrt(d);
    float outer = b < 0.0 ? -b + d : -b - d;
    float inner = outer == 0.0 ? 0.0 : c / outer;
    t = b < 0.0 ? vec2(inner, outer) : vec2(outer, inner);
    return true;
}
float altitude(vec3 p) { return p.y + dot(p.xz, p.xz) * CURVE; }

// ---- the air -----------------------------------------------------------------------------------------------
#define AIR_TOP 90000.0
vec3 betaR() { return 33.1e-6 * lin(vec3(P_AIR_TINT)) * vec3(1.0) * P_AIR; }
vec3 betaM() { return 5.0e-6 * P_HAZE * mix(vec3(1), lin(vec3(P_HAZE_TINT)), 0.85); }
#define BETA_O (vec3(0.65, 1.881, 0.085) * 1e-6 * min(P_AIR, 1.5))
vec3 density(float h) {
    h = max(h, 0.0);
    return vec3(exp(-h / 8000.0), exp(-h / 1300.0), max(0.0, 1.0 - abs(h - 25000.0) / 15000.0));
}
vec3 extinction(vec3 d) { return betaR() * d.x + betaM() * 1.1 * d.y + BETA_O * d.z; }

vec3 sunDir()  { return direction(P_SUN_AZ, P_SUN_EL); }
vec3 sun2Dir() { return direction(P_SUN2_AZ, P_SUN2_EL); }
vec3 sunE()    { return SUN_E * P_SUN_POWER * lin(P_SUN_COLOR); }
vec3 sun2E()   { return SUN_E * P_SUN2_POWER * lin(P_SUN2_COLOR); }
