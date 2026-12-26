// The passes that make the pictures.
vec3 tone(vec3 c) {
    c *= vec3(0.94, 1.0, 1.10) * 0.185 * P_EXPOSURE; c = c * (2.51 * c + 0.03) / (c * (2.43 * c + 0.59) + 0.14); c = sat(c);
    float l = lum(c); c = max(mix(vec3(l), c, P_SATURATION), 0.0); c = pow(c, vec3(P_CONTRAST)) * pow(0.35, 1.0 - P_CONTRAST);
    return sat(c);
}
vec3 encode(vec3 c) { return mix(c * 12.92, 1.055 * pow(c, vec3(1.0 / 2.4)) - 0.055, step(0.0031308, c)); }

void moon(vec3 rd, inout vec3 col, inout float solid) {
    #if MOON
    vec3 S = sunDir(); float rad = radians(P_SUN_SIZE) * 0.5; if (dot(rd, S) < cos(rad * 1.2)) return;
    mat3 f = frame(S); vec2 q = (rd * f).xy / sin(rad); float r = length(q), a = smoothstep(1.0, 1.0 - 0.0016 / rad, r); if (r > 1.0) return;
    vec3 n = vec3(q, sqrt(max(0.0, 1.0 - r * r))); float sea_ = smoothstep(-0.10, 0.20, fbm(n * 1.6 + 2.0, 6)), rays = 0.0, bump = 0.0;
    for (int k = 0; k < 4; k++) { float s = 2.4 * pow(2.1, float(k)); vec3 cp = n * s; ivec3 ci = ivec3(floor(cp));
        for (int z = -1; z <= 1; z++) for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) { ivec3 cc = ci + ivec3(x, y, z); vec3 h = hash3(cc + k * 31); if (h.x > 0.42) continue;
            vec3 o = vec3(cc) + 0.5 + (h.yzx - 0.5) * 0.7; float d = length(cp - o) / (0.12 + 0.26 * h.y); if (d < 1.0) bump -= 0.10 * (1.0 - d); else rays += 0.13 * exp(-(d - 1.0) * 3.2) * h.z; } }
    float alb = mix(0.42, 1.0, sea_) + bump + rays + fbm(n * 14.0, 4) * 0.12;
    col = mix(col, lin(P_SUN_COLOR) * max(alb, 0.12) * mix(0.8, 1.0, n.z) * 6.0 * sqrt(P_SUN_POWER), a); solid = max(solid, a);
    #endif
}

// The world without clouds in the open sky. "far" returns the distance to solid ground, or a negative number.
vec3 world(vec3 ro, vec3 rd, float jitter, out float far, out float solid) {
    vec3 col = vec3(0); far = -1.0; solid = 0.0;
    #if LAND_TERRAIN
    far = marchLand(ro, rd, 1e9, false);
    #endif
    #if LAND_CITY
    far = marchCity(ro, rd, col);
    #endif
    #if LAND_ISLES
    far = marchIsles(ro, rd, col);
    #endif
    bool wet = false; vec2 s;
    #if LAND_TERRAIN
    if (P_SEA > -499.0 && shell(ro.y, rd.y, P_SEA, s) && s.x > 0.0 && (far < 0.0 || s.x < far)) { far = s.x; wet = true; }
    if (far < 0.0 && shell(ro.y, rd.y, min(P_SEA, 0.0), s) && s.x > 0.0) far = s.x;
    bool hitTree = false;
    #if HAS_FOREST && defined(PASS_SCENE)
    hitTree = traceForest(ro, rd, far, col);
    #endif
    if (!hitTree && far > 0.0) { vec3 p = ro + rd * far; col = wet ? shadeWater(ro, p, rd, far) : shadeLand(p, rd, far, false); }
    #endif
    vec3 seen;
    if (far < 0.0) {
        col = space(rd, solid); moon(rd, col, solid);
        vec3 veil = air(ro, rd, 1e9, 40, seen);
        #if LAND_NONE
        if (P_AIR + P_HAZE > 0.0 && shell(ro.y, rd.y, 0.0, s) && s.x > 0.0) { vec3 g = lin(P_SOIL) * (sunE() * lightThrough(0.0, sunDir().y) / PI * sat(sunDir().y) + E[0].rgb); col = g; solid = 1.0; }
        #endif
        col = col * seen + veil;
    } else { vec3 veil = air(ro, rd, far, 20, seen); col = col * seen + veil; }
    #if LAND_TERRAIN || LAND_CITY
    { vec4 m = valleyMist(ro, rd, far < 0.0 ? 60000.0 : far); col = col * (1.0 - m.a) + m.rgb; }
    #endif
    { vec4 m = plume(ro, rd, far < 0.0 ? 1e9 : far, jitter); col = col * (1.0 - m.a) + m.rgb; solid = max(solid, m.a); }
    if (far > 0.0) { vec4 c = allClouds(ro, rd, far, 96, jitter); col = col * (1.0 - c.a) + c.rgb; }
    return col;
}

#if defined(PASS_AMBIENT)
void main() {
    if (any(greaterThan(gl_GlobalInvocationID.xy, uvec2(0)))) return;
    float base = 0.0;
    #if LAND_TERRAIN
    base = max(mapHeight(vec2(0.5, 0.0)), P_SEA > -499.0 ? P_SEA : -1e9);
    #endif
    float eye = base + P_EYE; E[7] = vec4(eye, base, 0, 0); cloudSetup(eye);
    for (int i = 0; i < 4; i++) E[i] = vec4(0);
    vec3 S = sunDir(), up = vec3(0), sunward = vec3(0), away = vec3(0), ground, seen; vec4 w = vec4(0); vec3 ro = vec3(0, max(eye, 20.0), 0); vec2 flat_ = normalize(S.xz + 1e-4);
    // First the open sky, then the same again with clouds that this first light brightens.
    for (int pass_ = 0; pass_ < 2; pass_++) {
        up = sunward = away = vec3(0); w = vec4(0);
        for (int i = 0; i < 96; i++) {
            float y = (float(i) + 0.5) / 96.0, a = float(i) * 2.39996; vec3 d = vec3(cos(a) * sqrt(1.0 - y * y), y, sin(a) * sqrt(1.0 - y * y));
            vec3 c = air(ro, d, 1e9, 16, seen);
            #if HAS_NEBULA || HAS_MILKYWAY || HAS_GALAXY || HAS_HOLE || HAS_PLANETS || HAS_HALO
            { float so; c += space(d, so) * seen; }
            #endif
            if (pass_ == 1) { vec4 k = allClouds(ro, d, 1e9, 14, 0.5); k.rgb -= polarLight(d) * 0.88; c = c * (1.0 - k.a) + k.rgb; }
            c = min(c, vec3(30.0)); float t = 0.5 + 0.5 * dot(normalize(d.xz), flat_);
            up += c * y; w.x += y; sunward += c * t * (1.0 - y); w.y += t * (1.0 - y); away += c * (1.0 - t) * (1.0 - y); w.z += (1.0 - t) * (1.0 - y);
        }
        up /= w.x; sunward /= w.y; away /= w.z; vec3 g = lin(P_SOIL);
        #if LAND_TERRAIN
        g = mix(g, leafy(), P_GREEN * 0.7); if (P_SEA > -499.0) g = mix(g, lin(P_WATER), 0.5); if (P_SNOWLINE < 100.0) g = lin(P_SNOW) * 0.8;
        #endif
        ground = g * (sunE() * lightThrough(ro.y, S.y) / PI * sat(S.y) * (pass_ == 0 ? 1.0 : cloudShadow(ro, S)) + up) + lin(P_LAVA_TINT) * P_LAVA * 0.4;
        if (eye > cloudHigh && P_CLOUD_COVER > 0.0) ground = mix(ground, lin(P_CLOUD_TINT) * 0.75 * (sunE() * lightThrough(cloudHigh, S.y) / PI * sat(S.y) + up), sat(P_CLOUD_COVER * 1.3));
        E[0] = vec4(up, 1); E[1] = vec4(mix(sunward, ground, 0.35), 1); E[2] = vec4(mix(away, ground, 0.35), 1); E[3] = vec4(ground, 1);
    }
    // What the game needs to know: how the sun looks from the map, and the finished colours of zenith, horizon and ground.
    float h = max(eye, 0.0); vec3 t1 = lightThrough(h, S.y + 0.004), t2 = lightThrough(h, sun2Dir().y + 0.004);
    E[4] = vec4(sunE() * t1, S.y); E[5] = vec4(sun2E() * t2, 0); E[6] = vec4(tone(up), lum(up)); E[8] = vec4(tone(sunward), 0); E[9] = vec4(tone(away), 0); E[10] = vec4(tone(ground), 0); E[11] = vec4(0.185 * P_EXPOSURE, cloudShadow(ro, S), cloudLow, cloudHigh);
}
#endif

#if defined(PASS_SCENE) || defined(PASS_CLOUD)
layout(set = 1, binding = 0, rgba8) uniform writeonly image2D outImage;
vec3 starField(vec3 d) {
    vec3 sum = vec3(0);
    for (int k = 0; k < 2; k++) { float s = k == 0 ? 90.0 : 210.0; vec3 a = abs(d); int ax = a.x > a.y && a.x > a.z ? 0 : a.y > a.z ? 1 : 2; vec2 q = (ax == 0 ? d.yz : ax == 1 ? d.xz : d.xy) / a[ax] * s; ivec2 c = ivec2(floor(q));
        vec3 h = hash2(c, ax * 2 + (d[ax] > 0.0 ? 1 : 0) + k * 10 + 2000); if (h.z > (k == 0 ? 0.018 : 0.04) * min(P_STARS, 1.5)) continue; vec2 o = vec2(c) + 0.2 + 0.6 * h.xy; float r = length(q - o) / s; float m = (pow(fract(h.z * 6110.0), 12.0) * 2.6 + 0.09) * (k == 0 ? 1.0 : 0.55);
        sum += mix(vec3(1.0, 0.8, 0.6), vec3(0.7, 0.82, 1.0), fract(h.x * 57.0)) * m * exp(-r * r / (pc.down.w * pc.down.w * 0.55)); }
    return sum;
}
void main() {
    ivec2 at = ivec2(gl_GlobalInvocationID.xy) + pc.area.xy, size = pc.area.zw; if (any(greaterThanEqual(at, size))) return;
    vec3 ro = vec3(0, eyeAltitude(), 0); cloudSetup(ro.y); int side = max(int(pc.right.w), 1); vec4 sum = vec4(0); float near = 0.0, block = 0.0, land = 0.0;
    for (int i = 0; i < side * side; i++) {
        vec2 sub = vec2(i % side, i / side) + 0.5;
        #if LAND_TERRAIN && defined(PASS_SCENE)
        // One ray in every stratum along both axes, even for thin trunks. Fixed
        // offsets keep a smooth gradient free of random per-pixel sampling noise.
        sub += (vec2(sub.y, float(side) - sub.x) / float(side) - 0.5);
        #endif
        vec2 q = (vec2(at) + sub / float(side)) / vec2(size) * 2.0 - 1.0;
        vec3 rd = normalize(pc.fwd.xyz + pc.right.xyz * q.x + pc.down.xyz * q.y);
        float jitter = (float(i) + 0.5) / float(side * side);
        #if defined(PASS_CLOUD)
        vec4 c = allClouds(ro, rd, 1e9, 164, jitter); float k = max(max(c.a, 1.0 - exp(-lum(c.rgb))), 1e-4); sum += vec4(tone(c.rgb / k) * k, c.a);
        #else
        float far, solid; vec3 c = world(ro, rd, jitter, far, solid);
        if (pc.fwd.w > 0.5 && far < 0.0) {
            vec3 sky = tone(c), glow = vec3(0); float dim = pow(sat(1.0 - lum(sky) * 32.0), 2.0) * (1.0 - solid); glow = starField(rd) * dim * min(P_STARS, 1.5) * smoothstep(-0.02, 0.12, rd.y + (P_AIR + P_HAZE > 0.0 ? 0.0 : 9.0));
            #if !MOON
            { float a = acos(clamp(dot(rd, sunDir()), -1.0, 1.0)) / radians(P_SUN_SIZE * 0.5); vec3 e = E[4].rgb; float m = max(max(e.r, e.g), e.b); if (m > 1e-3) glow += e / m * sat(m * 2.0) * (smoothstep(1.03, 0.97, a) * 2.5 + 0.35 / (1.0 + a * a * 0.6)) * (1.0 - solid); }
            #endif
            #if HAS_SUN2
            { float a = acos(clamp(dot(rd, sun2Dir()), -1.0, 1.0)) / radians(P_SUN2_SIZE * 0.5); vec3 e = E[5].rgb; float m = max(max(e.r, e.g), e.b); if (m > 1e-3) glow += e / m * sat(m * 2.0) * (smoothstep(1.03, 0.97, a) * 2.5 + 0.3 / (1.0 + a * a * 0.7)) * (1.0 - solid); }
            #endif
            vec4 k = allClouds(ro, rd, 1e9, 164, jitter); float g = max(max(k.a, 1.0 - exp(-lum(k.rgb))), 1e-4);
            sum.rgb += (sky + glow) * (1.0 - k.a) + tone(k.rgb / g) * g;
        } else sum.rgb += tone(c);
        if (far > 0.0) { land += 1.0; near += sat(20.0 / max(far, 20.0)); } else block += solid;
        #endif
    }
    float n = float(side * side); sum /= n; vec3 h = hash2(at, 77) - hash2(at, 78);
    #if defined(PASS_CLOUD)
    vec3 c = encode(sat(sum.rgb)); imageStore(outImage, at, vec4(sat(c + h / 255.0 * step(0.004, max(sum.a, lum(c)))), sum.a));
    #else
    // Alpha below 0.4: open sky, and how much it hides stars. Above 0.6: solid ground, and how near it is.
    float share = land / n, a = mix(0.4 * block / max(n - land, 1.0), 0.6 + 0.4 * sqrt(near / max(land, 1.0)), share);
    imageStore(outImage, at, vec4(sat(encode(sat(sum.rgb)) + h * 0.5 / 255.0), pc.fwd.w > 0.5 ? 1.0 : a));
    #endif
}
#endif
