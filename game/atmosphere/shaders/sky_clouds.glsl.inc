// Clouds as a lit volume, ice clouds as a thin sheet, and the aurora. Needs noiseVolume and airTable.
float cloudLow, cloudHigh;      // altitudes of the layer, set by cloudSetup
void cloudSetup(float eye) { cloudLow = max(eye + P_CLOUD_BASE * 1000.0, 5.0); cloudHigh = cloudLow + P_CLOUD_DEPTH * 1000.0; }

// Light that reaches a surface from every side. Filled in by the ambient pass.
vec3 ambient(vec3 n) {
    vec3 S = sunDir(); vec2 flat_ = normalize(S.xz + 1e-4); float toSun = dot(n.xz, flat_);
    vec3 side = mix(E[2].rgb, E[1].rgb, 0.5 + 0.5 * toSun);
    return mix(mix(side, E[3].rgb, sat(-n.y)), E[0].rgb, sat(n.y * 0.5 + 0.5) * sat(n.y + 1.0) * 0.8);
}

float coverAt(vec2 p) {
    float n = textureLod(noiseVolume, vec3(p / (21000.0 * P_CLOUD_SCALE), 0.37 + P_SEED * 0.013), 0.0).a - 0.5;
    n += 0.4 * (textureLod(noiseVolume, vec3(p / (7400.0 * P_CLOUD_SCALE) + 0.3, 0.71 + P_SEED * 0.017), 0.0).a - 0.5);
    return sat(P_CLOUD_COVER * 1.12 + n * 1.15 * (1.0 - abs(P_CLOUD_COVER * 2.0 - 1.0) * 0.5));
}
float cloudAt(vec3 p, bool fine) {
    float h = altitude(p), y = (h - cloudLow) / (cloudHigh - cloudLow);
    if (y <= 0.0 || y >= 1.0) return 0.0;
    float cov = coverAt(p.xz); if (cov <= 0.01) return 0.0;
    vec3 q = p / (5200.0 * P_CLOUD_SCALE) + shift().xyx * 0.1;
    vec4 n = textureLod(noiseVolume, q, 0.0);
    // A closed layer hangs lower in some places than in others.
    float full = smoothstep(0.6, 0.95, P_CLOUD_COVER);
    if (full > 0.0) { y -= full * (0.05 + 0.34 * sat(textureLod(noiseVolume, p * vec3(1, 0.4, 1) / (8200.0 * P_CLOUD_SCALE) + 0.13, 0.0).a * 2.4 - 0.75)); if (y <= 0.0) return 0.0; }
    float tall = mix(0.35, 1.0, sat(n.a * 1.8 - 0.45)) ;
    float shape = smoothstep(0.0, 0.10, y) * smoothstep(tall, tall * 0.35, y);
    shape = mix(shape, smoothstep(0.0, 0.18, y) * smoothstep(1.0, 0.65, y), smoothstep(0.75, 1.0, P_CLOUD_COVER) * 0.8);
    float body = n.r * 0.72 + n.g * 0.28;
    float d = sat(remap(body * mix(0.62, 1.0, shape) , 1.0 - cov * 0.82, 1.0 - cov * 0.82 + 0.34, 0.0, 1.0)) * shape;
    if (d <= 0.0) return 0.0;
    if (fine) {
        vec3 u = p / (1150.0 * P_CLOUD_SCALE) + n.b * 0.09; vec4 m = textureLod(noiseVolume, u, 0.0);
        vec4 m2 = textureLod(noiseVolume, u * 3.7 + 0.21, 0.0);
        float e = m.g * 0.55 + m.b * 0.25 + m2.g * 0.20; e = mix(1.0 - e, e, sat(y * 4.0));
        d = sat(remap(d, (1.0 - e) * mix(0.30, 0.85, P_CLOUD_WISP), 1.0, 0.0, 1.0));
    }
    return d;
}

float cloudShade(vec3 p, vec3 S) {        // optical depth toward a light
    float len = 70.0, at = 20.0, depth = 0.0;
    for (int i = 0; i < 7; i++) { depth += cloudAt(p + S * (at + len * 0.5), i < 3) * len; at += len; len *= 1.65; }
    return depth;
}
// Share of the light that gets past the clouds to a point below or beside them.
float cloudShadow(vec3 p, vec3 S) {
    if (P_CLOUD_COVER <= 0.0 || S.y < 0.02) return 1.0;
    float h = altitude(p); if (h > cloudHigh) return 1.0;
    float a = max((cloudLow - h) / S.y, 0.0), b = (cloudHigh - h) / S.y, sum = 0.0; if (a > 60000.0) return 1.0;
    for (int i = 0; i < 6; i++) sum += cloudAt(p + S * mix(a, b, (float(i) + 0.5) / 6.0), false);
    return mix(0.10, 1.0, exp(-sum * (b - a) / 6.0 * 0.006 * P_CLOUD_DENSITY));
}

vec4 cloudVolume(vec3 ro, vec3 rd, float tmax, int steps, float jitter) {
    if (P_CLOUD_COVER <= 0.0) return vec4(0);
    float eye = altitude(ro); vec2 lo, hi; float a, b;
    bool hitLo = shell(eye, rd.y, cloudLow, lo), hitHi = shell(eye, rd.y, cloudHigh, hi);
    if (eye < cloudLow) { a = lo.y; b = hi.y; }
    else if (eye > cloudHigh) { if (!hitHi || hi.y < 0.0) return vec4(0); a = hi.x; b = hitLo && lo.x > 0.0 ? lo.x : hi.y; }
    else { a = 0.0; b = hitLo && lo.x > 0.0 ? lo.x : hi.y; }
    b = min(min(b, tmax), a + 45000.0); if (b <= a || a > 160000.0) return vec4(0);
    vec3 S = sunDir(), S2 = sun2Dir(); float c = dot(rd, S), c2 = dot(rd, S2);
    vec3 tint = lin(P_CLOUD_TINT); float thick = 0.055 * P_CLOUD_DENSITY, dark = mix(1.0, 0.25, P_CLOUD_DARK);
    vec3 up = E[0].rgb, below = E[3].rgb + lin(P_CLOUD_GLOW) * 0.4;
    vec3 total = vec3(0); float through = 1.0, mean = 0.0, weight = 0.0, t = a;
    float base = min((b - a) / float(steps), 260.0); int empty = 0;
    for (int i = 0; i < steps * 3 && t < b; i++) {
        float dt = min(b - t, max(base * 0.7, t * 0.65 / float(steps)) * (empty > 3 ? 1.3 : 1.0)); float at = t + dt * jitter; t += dt;
        vec3 p = ro + rd * at; float d = cloudAt(p, true);
        if (d <= 0.001) { empty++; continue; }
        empty = 0;
        float h = altitude(p), y = sat((h - cloudLow) / (cloudHigh - cloudLow)), ext = d * thick;
        vec3 sun = sunE() * lightThrough(h, S.y + 0.02), light = vec3(0);
        float od = cloudShade(p, S) * thick, sa = 1.0, se = 1.0, sp = 1.0;
        for (int k = 0; k < 4; k++) {                          // light that scatters again spreads and travels further
            float ph = mix(phaseHG(c, -0.18 * sp), phaseHG(c, 0.80 * sp), 0.62);
            light += sun * sa * ph * exp(-od * se); sa *= 0.62; se *= 0.30; sp *= 0.55;
        }
        light *= mix(1.0, 1.0 - exp(-od * 2.0 - 0.35), 0.55 * sat(0.5 - c * 0.5)) * 1.75;
        #if HAS_SUN2
        { float od2 = cloudShade(p, S2) * thick; vec3 s2 = sun2E() * lightThrough(h, S2.y + 0.02);
          light += s2 * (phaseHG(c2, 0.6) * exp(-od2) + 0.05 * exp(-od2 * 0.25)) * 1.7; }
        #endif
        light += mix(below, up, y * 0.75 + 0.25) * mix(0.62, 1.05, y) * (1.0 - 0.45 * d);
        light *= mix(dark, 1.0, sat(y * 1.5) * 0.8);
        light += lin(P_CLOUD_GLOW) * exp(-y * 3.5) * 0.5;
        float keep = exp(-ext * dt), w = through * (1.0 - keep);
        total += tint * light * w; mean += at * w; weight += w; through *= keep;
        if (through < 0.01) { through = 0.0; break; }
    }
    if (weight <= 0.0) return vec4(0);
    float alpha = 1.0 - through; vec3 seen, veil = air(ro, rd, mean / weight, 12, seen);
    // Far clouds dissolve into the horizon.
    float fade = exp(-pow(mean / weight / 90000.0, 2.0) * 1.5);
    return vec4(total * seen + veil * alpha, alpha) * fade;
}

vec4 iceClouds(vec3 ro, vec3 rd) {
    if (P_CIRRUS <= 0.0 || rd.y < 0.0) return vec4(0);
    float eye = altitude(ro); vec2 t; if (!shell(eye, rd.y, max(9000.0, eye + 4000.0), t)) return vec4(0);
    vec3 p = ro + rd * t.y; vec2 q = p.xz / 15000.0 + shift();
    float ca = cos(radians(P_WIND_AZ)), sa = -sin(radians(P_WIND_AZ)); q = mat2(ca, -sa, sa, ca) * q;
    vec2 w = vec2(fbm(q * 0.7, 4, 1001), fbm(q * 0.7 + 7.0, 4, 1007)); vec2 s = q + w * 0.75;
    float streak = 0.5 + fbm(vec2(s.x * 0.7, s.y * 4.4), 8, 1011), patch_ = smoothstep(0.62 - 0.6 * P_CIRRUS, 1.05 - 0.45 * P_CIRRUS, 0.5 + fbm(q * 0.55 + w * 0.6, 4, 1021) * 1.3);
    float rip = 0.5 + fbm(s * vec2(5.5, 9.0), 5, 1031);
    float a = patch_ * pow(sat(streak), 2.1) * (0.55 + 0.7 * rip) * 1.15 * P_CIRRUS; a = 1.0 - exp(-a * 1.6);
    vec3 S = sunDir(); float c = dot(rd, S);
    vec3 light = sunE() * lightThrough(9000.0, S.y + 0.03) * (phaseHG(c, 0.75) * 0.55 + 0.055) * 1.7 + E[0].rgb * 0.75;
    #if HAS_SUN2
    light += sun2E() * lightThrough(9000.0, sun2Dir().y + 0.03) * 0.09;
    #endif
    vec3 seen, veil = air(ro, rd, t.y, 12, seen); a *= exp(-pow(t.y / 130000.0, 2.0));
    return vec4((light * seen + veil) * a, a);
}

vec3 polarLight(vec3 rd) {
    #if HAS_AURORA
    if (rd.y < 0.01) return vec3(0);
    vec3 total = vec3(0); vec3 low = lin(P_AURORA_A), high = lin(P_AURORA_B); const int STEPS = 90;
    for (int i = 0; i < STEPS; i++) {
        float y = (float(i) + fract(sin(dot(rd.xz, vec2(1271.1, 3117.7))) * 4375.5)) / float(STEPS), h = 1.0 + y * 0.8; vec2 p = rd.xz / (rd.y + 0.10) * h * 0.62 + shift() * 0.21;
        vec2 w = vec2(fbm(p * 0.55, 3, 1101), fbm(p * 0.55 + 8.0, 3, 1103)) * 2.3; vec2 q = p + w;
        float line = abs(vnoise(q * vec2(0.55, 1.15), 1111)), line2 = abs(vnoise(q * vec2(0.8, 1.7) + 31.0, 1113));
        float sheet = 1.7 * exp(-line * 62.0) + 0.8 * exp(-line2 * 80.0) + 0.05 * exp(-line * 7.0);
        float rays = 0.45 + 0.9 * sat(0.5 + vnoise(q * 9.0 + w * 3.0, 1121) * 1.2) * sat(0.6 + vnoise(q * 23.0, 1123));
        float where_ = smoothstep(-0.25, 0.25, fbm(p * 0.33 + 3.0, 2, 1131) + 0.1);
        float profile = smoothstep(0.0, 0.05, y) * (exp(-y * 4.2) + 0.12 * exp(-y * 1.3));
        vec3 tone = mix(low, high, smoothstep(0.10, 0.75, y)); tone = mix(tone, vec3(1.0, 0.25, 0.55) * lum(tone) * 1.6, smoothstep(0.06, 0.0, y) * 0.6);
        total += tone * sheet * mix(1.0, rays, 0.75) * where_ * profile;
    }
    return total / float(STEPS) * 13.0 * P_AURORA * smoothstep(0.01, 0.16, rd.y);
    #else
    return vec3(0);
    #endif
}

vec4 allClouds(vec3 ro, vec3 rd, float tmax, int steps, float jitter) {
    vec4 v = cloudVolume(ro, rd, tmax, steps, jitter);
    if (tmax > 1e6) {
        vec4 c = iceClouds(ro, rd); vec3 p = polarLight(rd); c.rgb += p * (1.0 - c.a * 0.5);
        v += c * (1.0 - v.a);
    }
    return v;
}
