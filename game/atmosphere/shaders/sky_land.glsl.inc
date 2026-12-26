// The height of the land, in a map whose columns are compass directions and whose rows are distances (logarithmic).
// A texel then covers the same angle at every distance, which is what a sky needs.
#define NEAR 10.0
#define ROWS 9.10498            // ln(90 km / 10 m)
vec2 fromMap(vec2 uv) { float a = (uv.x - 0.5) * TAU; return vec2(cos(a), sin(a)) * NEAR * exp(uv.y * ROWS); }
vec2 toMap(vec2 p) { return vec2(atan(p.y, p.x) / TAU + 0.5, log(max(length(p), NEAR) / NEAR) / ROWS); }
// How much of a feature of this size a texel of size "fine" can hold.
float holds(float size, float fine) { return sat(size / (fine * 2.0) - 1.0); }

vec3 volcanoAt() { return direction(P_VOLCANO_AZ, 0.0) * P_VOLCANO_KM * 1000.0; }
vec2 shift() { return vec2(fract(P_SEED * 0.6180340) * 97.0, fract(P_SEED * 0.7548777) * 89.0) - 40.0; }

float crater(vec2 p, float size, int salt, float chance) {
    vec2 c; vec4 k = cells(p / size, salt, c);
    if (k.z > chance) return 0.0;
    float r = 0.16 + 0.26 * k.w, d = k.x / r;
    float bowl = d < 1.0 ? d * d * 1.25 - 1.0 : 0.25 * exp(-(d - 1.0) * 4.5);
    bowl += k.w > 0.6 ? 0.35 * exp(-d * d * 22.0) : 0.0;
    return bowl * r * size * 0.2;
}

// Everything except the gullies, rock detail and trees. "fine" is the smallest feature the map can hold.
float landBase(vec2 p, float fine) {
    float r = length(p) + 1e-3; vec2 q = p / (5600.0 * P_LAND_SCALE) + shift();
    q += 0.55 * vec2(fbm(q * 0.8, 4, 11), fbm(q * 0.8 + 5.2, 4, 17));
    float near = P_RANGE_NEAR * 1000.0;
    float away = smoothstep(near * 0.45, near * 1.55, r);
    vec2 dir = p / r;
    float open = smoothstep(-0.12, 0.3, fbm(dir * 1.7 + shift() * 0.37, 2, 71) + 0.33 - P_GAP * 0.85);
    // Large shapes: ranges and valleys.
    float amp = 0.56, sum = 0.0, carry = 1.0; vec2 a = q;
    for (int i = 0; i < 9; i++) {
        float keep = holds(5600.0 * P_LAND_SCALE / pow(2.03, float(i)), fine); if (keep <= 0.0) break;
        float n = vnoise(a, 101 + i);
        float ridge = 1.0 - abs(n) * 1.75; ridge = max(ridge, 0.0); ridge = pow(ridge, 1.5);
        float v = mix(n * 0.5 + 0.5, ridge, P_RIDGES * (i < 5 ? 1.0 : 0.5));
        sum += mix(0.35, v, keep) * amp * carry;
        carry = mix(1.0, sat(v * 1.3 + 0.25), P_RIDGES * 0.8);
        a = ROT2 * a * 2.03; amp *= 0.49;
    }
    float high = away * open;
    // Peaks along a crest differ in height, or every ridge would end in a level top.
    float crest = 0.5 + fbm(q * 1.7 + 9.0, 5, 91) * 1.5 + 0.35 * fbm(q * 0.45 + 3.0, 2, 97);
    float h01 = pow(max(sum, 0.0), 1.35) * mix(1.1, 1.45 * smoothstep(-0.3, 1.05, crest) + 0.15, P_RIDGES) * high;
    if (P_TERRACES > 0.0) {
        float t = h01 * 4.6 + fbm(q * 5.0, 3, 41) * 0.35, s = floor(t), f = t - s;
        float steps = (s + smoothstep(0.0, 1.0, sat((f - 0.42) * 5.5)) + f * 0.12) / 4.6;
        h01 = mix(h01, steps, P_TERRACES);
    }
    float rolling = fbm(p / 900.0 + shift(), 5, 131) * min(P_RELIEF * 0.09, 55.0) * smoothstep(40.0, 900.0, r);
    float h = h01 * P_RELIEF * 1.12 + rolling;

    #if HAS_DUNES
    {
        vec2 w = p + 180.0 * vec2(fbm(p / 1300.0, 3, 201), fbm(p / 1300.0 + 9.0, 3, 207));
        w = mat2(0.94, 0.34, -0.34, 0.94) * w; float tall = 0.35 + 0.9 * sat(0.5 + fbm(p / 2600.0, 2, 211) * 1.6);
        float s = 0.0;
        for (int k = 0; k < 3; k++) {
            float len = 880.0 / pow(3.1, float(k));
            float keep = holds(len, fine * 3.0); if (keep <= 0.0) break;
            float x = w.x / len + fbm(w / (len * 2.8), 2, 221 + k) * (k == 0 ? 0.6 : 0.8), f = fract(x);
            float prof = f < 0.72 ? smoothstep(0.0, 1.0, f / 0.72) : 1.0 - smoothstep(0.0, 1.0, (f - 0.72) / 0.28);
            s += (prof - 0.3) * len * (k == 0 ? 0.19 : 0.06) * keep;
            w = mat2(0.86, -0.51, 0.51, 0.86) * w;
        }
        h += s * tall * P_DUNES * (1.0 - high * 0.8) * smoothstep(20.0, 260.0, r);
    }
    #endif
    #if HAS_CRATERS
    {
        float s = 0.0, size = 9000.0;
        for (int k = 0; k < 6; k++) {
            float keep = holds(size, fine * 3.0); if (keep <= 0.0) break;
            s += keep * crater(p + 311.0 * float(k) + shift() * 50.0, size, 301 + k, 0.25 + 0.55 * P_CRATERS); size *= 0.42;
        }
        h += s * P_CRATERS * smoothstep(30.0, 500.0, r);
    }
    #endif
    #if HAS_ISLAND
    {
        float R = P_ISLAND * 1000.0;
        float edge = (R * (1.0 + 0.42 * fbm(dir * 1.9 + shift(), 3, 401)) + R * 0.16 * fbm(p / (R * 0.16), 4, 409) - r) / R;
        float landMask = smoothstep(0.0, 0.42, edge);
        h = P_SEA + (h - min(P_SEA, 0.0)) * landMask + 26.0 * smoothstep(-0.03, 0.09, edge) - 24.0
            - 130.0 * smoothstep(0.0, 0.5, -edge);
        #if HAS_ISLETS
        vec2 c; vec4 k = cells(p / 5200.0 + shift(), 421, c);
        if (k.z < P_ISLETS && r > R * 1.35) {
            float rad = 0.07 + 0.2 * k.w * k.w, d = k.x / rad + fbm(p / 700.0, 4, 431) * 0.7;
            float body = smoothstep(1.0, 0.0, d);
            h = max(h, P_SEA - 30.0 + body * (90.0 + P_RELIEF * (0.25 + 0.6 * k.w)) * (0.65 + 0.7 * sum));
        }
        #endif
    }
    #endif
    #if HAS_VOLCANO
    {
        vec2 v = p - volcanoAt().xz; float d = length(v), w = P_RELIEF * 1.0 + 200.0;
        d *= 1.0 + 0.16 * fbm(v / (w * 0.8), 4, 501);
        float cone = w * 1.25 * exp(-d / (w * 0.95)) - w * 0.10;
        float rim = w * 0.17;
        if (d < rim * 1.6) cone = min(cone, w * 1.25 * exp(-rim / (w * 0.95)) - w * 0.10
            - w * 0.16 * (1.0 - smoothstep(0.35, 1.0, d / rim)));
        h = mix(h, max(h, cone), P_VOLCANO);
    }
    #endif
    #if HAS_SPIRES
    {
        float tall = max(P_RELIEF, 250.0);
        for (int k = 0; k < 2; k++) {
            float size = k == 0 ? 1500.0 : 560.0; vec2 c;
            vec4 s = cells(p / size + shift() + float(k) * 7.7, 521 + k, c);
            float rad = (0.05 + 0.12 * s.w) * (1.0 + 0.35 * fbm(p / (size * 0.06), 3, 531));
            float d = s.x / rad;
            if (s.z < P_SPIRES * 0.8 && d < 1.6) {
                float body = pow(sat(1.0 - d * 0.62), 0.42);
                h += body * tall * (0.3 + 0.7 * s.w) * (k == 0 ? 1.0 : 0.4) * smoothstep(280.0, 800.0, r);
            }
        }
    }
    #endif
    return h;
}

// Stripes that run down the slope, the building block of the erosion filter.
vec3 gully(vec2 p, vec2 downhill, int salt) {
    ivec2 i = ivec2(floor(p)); vec2 f = fract(p); vec2 side = downhill * TAU; vec3 v = vec3(0); float total = 0.0;
    for (int y = -1; y <= 2; y++) for (int x = -1; x <= 2; x++) {
        vec2 d = f - vec2(x, y) + (hash2(i + ivec2(x, y), salt).xy - 0.5) * 0.9;
        float w = exp(-dot(d, d) * 2.0), ph = dot(d, side);
        v += vec3(cos(ph), -sin(ph) * side) * w; total += w;
    }
    return v / total;
}

float landHeight(vec2 p, float fine) {
    float e = max(fine, 6.0), h = landBase(p, fine);
    vec2 g = vec2(landBase(p + vec2(e, 0), fine) - h, landBase(p + vec2(0, e), fine) - h) / e;
    float steep = length(g), r = length(p);
    if (P_EROSION > 0.0) {
        float w = 1500.0 * P_LAND_SCALE; vec2 slope = g * 1.7; vec3 s = vec3(0); float a = 0.5, f = 1.0;
        for (int i = 0; i < 6; i++) {
            float keep = holds(w / f, fine * 1.25); if (keep <= 0.0) break;
            vec2 d = slope + s.yz * 1.5;
            d /= 1.0 + 0.75 * length(d);
            s += gully(p / w * f + shift(), vec2(d.y, -d.x), 601 + i) * a * keep * vec3(1, f * 0.6, f * 0.6);
            a *= 0.52; f *= 2.0;
        }
        h += s.x * w * 0.16 * P_EROSION * smoothstep(0.03, 0.75, steep) * min(1.0, P_RELIEF / 600.0);
    }
    // Broken rock on steep ground, soft bumps on flat ground.
    float size = 130.0, amp = 13.0, rough = mix(0.06, 1.0, smoothstep(0.25, 0.9, steep)) * (1.0 - 0.85 * P_DUNES * step(steep, 0.7)), n = 0.0;
    for (int i = 0; i < 6; i++) {
        float keep = holds(size, fine); if (keep <= 0.0) break;
        n += keep * (0.5 - abs(vnoise(p / size, 641 + i)) * 1.4) * amp; size *= 0.47; amp *= 0.52;
    }
    return h + n * rough * smoothstep(8.0, 120.0, r);
}

// Trees as bumps: height in x, chance that the texel holds forest in y.
vec2 canopy(vec2 p, float h, float steep, float fine) {
    if (P_TREES * P_GREEN <= 0.0 || fine > 40.0) return vec2(0);
    float patch_ = fbm(p / 520.0 + shift() * 3.0, 4, 701) + 0.42 - (1.0 - P_TREES) * 0.95;
    patch_ += 0.25 * smoothstep(0.0, 200.0, h - P_SEA) * P_TREES;
    float ok = smoothstep(0.0, 0.22, patch_) * smoothstep(0.95, 0.6, steep) * smoothstep(P_SEA + 5.0, P_SEA + 14.0, h)
        * smoothstep(P_SNOWLINE + 60.0, P_SNOWLINE - 220.0, h);
    if (ok <= 0.01) return vec2(0);
    vec2 c; float size = 11.0; vec4 k = cells(p / size, 709, c);
    float tall = 7.0 + 9.0 * k.w, body = sat(1.0 - pow(k.x * 1.75, 2.0));
    float far = sat((fine - 3.0) / 3.0), single = k.z < ok * 1.1 ? tall * sqrt(body) : 0.0;
    return vec2(mix(single, ok * (9.0 + 5.0 * vnoise(p / 34.0, 719) * holds(34.0, fine)), far), ok);
}

#if defined(PASS_HEIGHT)
layout(set = 1, binding = 0, r32f) uniform writeonly image2D outHeight;
layout(set = 1, binding = 1, rgba8) uniform writeonly image2D outKind;
void main() {
    ivec2 c = ivec2(gl_GlobalInvocationID.xy) + pc.area.xy, size = pc.area.zw;
    if (any(greaterThanEqual(c, size))) return;
    vec2 p = fromMap((vec2(c) + 0.5) / vec2(size)); float fine = length(p) * TAU / float(size.x);
    float h = landHeight(p, fine), e = max(fine, 5.0);
    float steep = length(vec2(landBase(p + vec2(e, 0), fine) - landBase(p - vec2(e, 0), fine),
                              landBase(p + vec2(0, e), fine) - landBase(p - vec2(0, e), fine))) / (2.0 * e);
    vec2 trees = canopy(p, h, steep, fine); h += trees.x;
    float gem = 0.0;
    #if HAS_CRYSTALS
    for (int k = 0; k < 2; k++) {
        float s = k == 0 ? 210.0 : 70.0; if (s < fine * 4.0) break;
        vec2 m; vec4 q = cells(p / s + 3.3, 731 + k, m);
        vec2 d = p / s + 3.3 - m; float turn = q.w * 6.28;
        d = mat2(cos(turn), sin(turn), -sin(turn), cos(turn)) * d; d += d.yx * vec2(0.2, 0.0);
        float hex = max(abs(d.x) * 0.866 + abs(d.y) * 0.5, abs(d.y));
        float clump = smoothstep(-0.05, 0.2, fbm(p / 1500.0 + 1.7, 2, 741) + P_CRYSTALS * 0.55 - 0.32);
        float rad = 0.05 + 0.09 * q.w, body = sat((1.0 - hex / rad) * 2.2);
        if (q.z < clump && body > 0.0) {
            float tall = s * (0.28 + 0.62 * q.w * q.w) * smoothstep(60.0, 300.0, length(p));
            h += tall * (0.6 * body + 0.4 * (1.0 - hex / rad)); gem = max(gem, body);
        }
    }
    #endif
    imageStore(outHeight, c, vec4(h)); imageStore(outKind, c, vec4(0, trees.y, gem, sat(trees.x / 20.0)));
}
#endif

#if defined(PASS_OCCLUDE)
// How open the ground is to the sky, from the heights around it.
layout(set = 1, binding = 0) uniform sampler2D inHeight;
layout(set = 1, binding = 1) uniform sampler2D inKind;
layout(set = 1, binding = 2, rgba8) uniform writeonly image2D outKind;
void main() {
    ivec2 c = ivec2(gl_GlobalInvocationID.xy) + pc.area.xy, size = pc.area.zw;
    if (any(greaterThanEqual(c, size))) return;
    float cell = NEAR * exp((float(c.y) + 0.5) / float(size.y) * ROWS) * TAU / float(size.x);
    vec2 texel = vec2(1.0 / float(size.x), TAU / (ROWS * float(size.x)));
    float h = texelFetch(inHeight, c, 0).r, closed = 0.0;
    float turn = hash2(c, 5).x * 0.7;
    for (int k = 0; k < 8; k++) {
        float a = turn + float(k) * TAU / 8.0; vec2 d = vec2(cos(a), sin(a)); float top = 0.0;
        for (int s = 0; s < 6; s++) {
            float dist = pow(2.0, float(s)) * 1.6;
            float o = textureLod(inHeight, (vec2(c) + 0.5) / vec2(size) + d * dist * texel, 0.0).r - h;
            top = max(top, o / (dist * cell));
        }
        closed += top / sqrt(1.0 + top * top);
    }
    vec4 kind = texelFetch(inKind, c, 0); kind.r = 1.0 - closed / 8.0;
    imageStore(outKind, c, kind);
}
#endif
