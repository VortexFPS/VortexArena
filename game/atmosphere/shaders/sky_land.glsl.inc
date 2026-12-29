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
    float r = length(p) + 1e-3;
    // Give tall ranges a broad base. Warping by the full detail field folded the
    // ridgelines back over themselves, especially on the high-relief presets.
    float span = max(5600.0 * P_LAND_SCALE, 2.65 * P_RELIEF);
    vec2 q = p / span + shift();
    q += 0.24 * vec2(fbm(q * 0.85, 3, 11), fbm(q * 0.85 + 5.2, 3, 17));
    float near = P_RANGE_NEAR * 1000.0;
    vec2 dir = p / r;
    float open = smoothstep(-0.12, 0.3, fbm(dir * 1.7 + shift() * 0.37, 2, 71) + 0.33 - P_GAP * 0.85);
    // Foothills give way to a divided watershed. The signed field makes connected
    // high ground. Only the smaller spurs follow sharp, folded ridges.
    float away = smoothstep(near * 0.33, near * 1.65, r);
    float high = away * open;
    float mass = vnoise(q, 101);
    float divide = vnoise(ROT2 * q * 1.37 + 3.7, 91);
    float ridge = 1.0 - abs(divide) * 1.58;
    float sum = mix(0.43 + mass * 0.65, 0.14 + 0.55 * ridge + 0.58 * mass, P_RIDGES);
    vec2 a = ROT2 * q * 2.03;
    float amp = 0.43, scale = span / 2.03;
    for (int i = 1; i < 11; i++) {
        float keep = holds(scale, fine); if (keep <= 0.0) break;
        float n = vnoise(a, 101 + i);
        float spur = 0.24 - abs(n);
        sum += amp * keep * mix(n, spur, P_RIDGES * 0.78);
        a = ROT2 * a * 2.03 + vec2(3.1, 8.7);
        amp *= 0.515; scale /= 2.03;
    }
    float h01 = pow(max(sum, 0.0), 1.45) * high;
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
    float h = landBase(p, fine);
    // The erosion direction must vary more slowly than a gully. Differentiating
    // individual rocks turned metre-scale changes into hundred-metre spikes.
    float w = 680.0 * P_LAND_SCALE;
    float e = max(fine, w * 0.18);
    vec2 dx = vec2(e, 0.0), dy = dx.yx;
    vec2 g = vec2(landBase(p + dx, e) - landBase(p - dx, e),
                  landBase(p + dy, e) - landBase(p - dy, e)) / (2.0 * e);
    float steep = length(g), r = length(p);
    if (P_EROSION > 0.0) {
        vec2 slope = g / max(0.45, steep);
        float amp = 0.095, cut = 0.0;
        for (int i = 0; i < 6; i++) {
            float keep = holds(w, fine * 1.25); if (keep <= 0.0) break;
            vec2 axis = vec2(slope.y, -slope.x);
            vec3 groove = gully(p / w + shift(), axis, 601 + i);
            cut += w * amp * keep * groove.x;
            slope += groove.yz * amp * keep;
            w *= 0.48; amp *= 0.92;
        }
        h += cut * P_EROSION * smoothstep(0.06, 0.65, steep) * min(1.0, P_RELIEF / 600.0);
    }
    // Broken rock on steep ground, soft bumps on flat ground.
    float size = 130.0, amp = 8.0, rough = mix(0.06, 1.0, smoothstep(0.25, 0.9, steep)) * (1.0 - 0.85 * P_DUNES * step(steep, 0.7)), n = 0.0;
    for (int i = 0; i < 6; i++) {
        float keep = holds(size, fine); if (keep <= 0.0) break;
        n += keep * (0.5 - abs(vnoise(p / size, 641 + i)) * 1.4) * amp; size *= 0.47; amp *= 0.52;
    }
    return h + n * rough * smoothstep(8.0, 120.0, r);
}

// Forest stands live in the terrain map, but trunks and crowns are separate from the ground.
// The green channel is the probability of establishment, alpha is the local mix of broadleaves.
vec2 woodland(vec2 p, float h, float steep, float fine) {
    #if HAS_FOREST
    if (fine > 80.0 || h < P_SEA + 1.0 || h > P_SNOWLINE + 100.0) return vec2(0);
    vec2 q = ROT2 * p + shift() * 81.0;
    vec2 w = q + 120.0 * vec2(fbm(q / 210.0, 4, 701), fbm(q / 230.0, 4, 705));
    float rainfall = fbm(w / 490.0, 4, 710) + 0.68 * fbm(q / 123.0, 4, 715);
    float gaps = fbm(w / 37.0, 3, 720) * holds(37.0, fine);
    float vigor = rainfall + 0.46 * gaps + (P_TREES - 0.56) * 0.98;
    float soil = (1.0 - smoothstep(0.44, 0.94, steep)) * smoothstep(1.0, 10.0, h - P_SEA)
        * (1.0 - smoothstep(-270.0, 70.0, h - P_SNOWLINE + rainfall * 150.0));
    float density = smoothstep(-0.23, 0.34, vigor) * soil * min(1.0, P_TREES * 3.8);
    float mix_ = fbm(w / 210.0, 4, 724) + 0.55 * fbm(q / 75.0, 3, 728);
    float broad = smoothstep(-0.23, 0.34, mix_ - 0.13 - max(h, 0.0) * 0.00026);
    #if HAS_ISLAND
    broad = 0.78 + 0.22 * broad;
    #endif
    return vec2(density * (1.0 - smoothstep(45.0, 80.0, fine)), broad);
    #else
    return vec2(0);
    #endif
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
    vec2 trees = woodland(p, h, steep, fine);
    #if HAS_FOREST
    // At long range a crown is only a handful of pixels across. Roll the canopy
    // into the height field gradually so the treeline continues up distant ridges.
    if (trees.x > 0.0 && length(p) > 1650.0) {
        float mass = smoothstep(0.04, 0.75, trees.x) * smoothstep(1650.0, 2850.0, length(p));
        float crowns = fbm(ROT2 * p / 19.0, 2, 737) * holds(19.0, fine);
        float stand = fbm(p / 54.0, 3, 742) * holds(54.0, fine);
        h += mass * max(0.0, 13.0 + 15.0 * crowns + 9.0 * stand);
    }
    #endif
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
    imageStore(outHeight, c, vec4(h)); imageStore(outKind, c, vec4(0, trees.x, gem, trees.y));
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
    float turn = 0.17;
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
