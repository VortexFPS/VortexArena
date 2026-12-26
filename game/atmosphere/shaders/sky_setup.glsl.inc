// The passes that run once: the shared noise volume, the air's transmittance table, the ambient light.
#if defined(PASS_NOISE)
layout(set = 1, binding = 0, rgba8) uniform writeonly image3D outVolume;
#define N 128
float worley(vec3 p, int cellsPerSide) {
    p *= float(cellsPerSide); ivec3 i = ivec3(floor(p)); vec3 f = fract(p); float d = 9.0;
    for (int z = -1; z <= 1; z++) for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
        ivec3 c = i + ivec3(x, y, z);
        vec3 o = vec3(x, y, z) + hash3((c + cellsPerSide) % cellsPerSide) - f;
        d = min(d, dot(o, o));
    }
    return 1.0 - sqrt(d);
}
float perlin(vec3 p, int period) {
    p *= float(period); ivec3 i = ivec3(floor(p)); vec3 f = fract(p);
    vec3 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0); float r = 0.0;
    for (int k = 0; k < 8; k++) {
        ivec3 o = ivec3(k & 1, (k >> 1) & 1, k >> 2);
        vec3 w = mix(1.0 - u, u, vec3(o));
        r += w.x * w.y * w.z * dot(normalize(hash3((i + o) % period + 91) * 2.0 - 1.0), f - vec3(o));
    }
    return r;
}
void main() {
    ivec3 c = ivec3(gl_GlobalInvocationID); if (any(greaterThanEqual(c, ivec3(N)))) return;
    vec3 p = (vec3(c) + 0.5) / float(N);
    float pf = 0.0, a = 1.0; int f = 4;
    for (int k = 0; k < 5; k++) { pf += perlin(p, f) * a; a *= 0.5; f *= 2; }
    pf = sat(pf * 0.62 + 0.5);
    float w1 = worley(p, 4) * 0.625 + worley(p, 8) * 0.25 + worley(p, 16) * 0.125;
    float w2 = worley(p, 8) * 0.625 + worley(p, 16) * 0.25 + worley(p, 32) * 0.125;
    float w3 = worley(p, 16) * 0.625 + worley(p, 32) * 0.375;
    imageStore(outVolume, c, vec4(sat(remap(pf, w1 - 1.0, 1.0, 0.0, 1.0)), w2, w3, pf));
}
#endif

#if defined(PASS_AIR)
// x: cosine of the light's height, y: altitude.
layout(set = 1, binding = 0, rgba16f) uniform writeonly image2D outTable;
void main() {
    ivec2 c = ivec2(gl_GlobalInvocationID.xy), size = imageSize(outTable);
    if (any(greaterThanEqual(c, size))) return;
    vec2 uv = vec2(c) / vec2(size - 1);
    float mu = sign(uv.x - 0.5) * pow(abs(uv.x * 2.0 - 1.0), 2.0), h = uv.y * uv.y * AIR_TOP;
    vec2 t; shell(h, mu, AIR_TOP, t);
    vec3 depth = vec3(0); float len = max(t.y, 0.0); const int STEPS = 64;
    float prev = 0.0;
    for (int i = 0; i < STEPS; i++) {
        float s = float(i + 1) / float(STEPS), at = len * s * s, mid = 0.5 * (at + prev);
        float r = sqrt((EARTH + h) * (EARTH + h) + mid * mid + 2.0 * (EARTH + h) * mu * mid) - EARTH;
        depth += extinction(density(r)) * (at - prev) * (r < -200.0 ? 30.0 : 1.0); prev = at;
    }
    // The ground hides a light below the horizon. A soft edge stands for the light's own width.
    float horizon = -sqrt(max(0.0, 1.0 - pow(EARTH / (EARTH + h), 2.0)));
    float seen = smoothstep(horizon - 0.012, horizon + 0.006, mu);
    imageStore(outTable, c, vec4(exp(-depth) * seen, 1));
}
#endif
