// What stands around the map: terrain, water, city, floating islands. Needs heightMap, kindMap and the cloud functions.
float eyeAltitude() { return E[7].x; }

float mapHeight(vec2 uv) {
    vec2 size = vec2(textureSize(heightMap, 0)), f = fract(uv * size - 0.5);
    vec4 g = textureGather(heightMap, (floor(uv * size - 0.5) + 1.0) / size, 0);
    return mix(mix(g.w, g.z, f.x), mix(g.x, g.y, f.x), f.y);
}
float groundAt(vec2 p) { return length(p) > 89000.0 ? min(P_SEA, 0.0) : mapHeight(toMap(p)); }
// Slope from a smooth cubic fit, so that texels do not show.
vec3 groundNormal(vec2 p) {
    vec2 size = vec2(textureSize(heightMap, 0)), x = toMap(p) * size - 0.5, i = floor(x), f = x - i;
    vec4 wx = vec4(pow(1.0 - f.x, 3.0), 3.0 * f.x * f.x * f.x - 6.0 * f.x * f.x + 4.0, 0, f.x * f.x * f.x) / 6.0; wx.z = 1.0 - wx.x - wx.y - wx.w;
    vec4 wy = vec4(pow(1.0 - f.y, 3.0), 3.0 * f.y * f.y * f.y - 6.0 * f.y * f.y + 4.0, 0, f.y * f.y * f.y) / 6.0; wy.z = 1.0 - wy.x - wy.y - wy.w;
    vec4 dx = vec4(-0.5 * (1.0 - f.x) * (1.0 - f.x), 1.5 * f.x * f.x - 2.0 * f.x, 0, 0.5 * f.x * f.x); dx.z = -dx.x - dx.y - dx.w;
    vec4 dy = vec4(-0.5 * (1.0 - f.y) * (1.0 - f.y), 1.5 * f.y * f.y - 2.0 * f.y, 0, 0.5 * f.y * f.y); dy.z = -dy.x - dy.y - dy.w;
    vec4 rows[4]; ivec2 b = ivec2(i) - 1, m = ivec2(size);
    for (int y = 0; y < 4; y++) for (int k = 0; k < 4; k++)
        rows[y][k] = texelFetch(heightMap, ivec2((b.x + k + m.x) % m.x, clamp(b.y + y, 0, m.y - 1)), 0).r;
    float du = 0.0, dv = 0.0;
    for (int y = 0; y < 4; y++) { du += dot(rows[y], dx) * wy[y]; dv += dot(rows[y], wx) * dy[y]; }
    float r = max(length(p), NEAR); vec2 out_ = p / max(length(p), 1e-3), round_ = vec2(-out_.y, out_.x);
    vec2 g = round_ * du * size.x / (TAU * r) + out_ * dv * size.y / (ROWS * r);
    return normalize(vec3(-g.x, 1.0, -g.y));
}

float landTop() { return P_RELIEF * 1.75 + 260.0 + P_VOLCANO * P_RELIEF * 0.6 + P_SPIRES * max(P_RELIEF, 250.0) + P_CRYSTALS * 250.0 + max(P_SEA, 0.0); }
float marchLand(vec3 ro, vec3 rd, float tmax, bool rough) {
    float top = landTop(), flat_ = length(rd.xz), t = 0.5, last = 0.0, gapLast = 1.0; vec2 s;
    if (ro.y > top) { if (rd.y >= 0.0) return -1.0; t = (ro.y - top) / -rd.y * 0.98; }
    if (flat_ < 1e-4) return rd.y < 0.0 ? ro.y - groundAt(ro.xz) : -1.0;
    int count = rough ? 90 : 720; float grow = rough ? 0.02 : 0.0012, lean = rough ? 0.7 : P_SPIRES + P_CRYSTALS > 0.0 ? 0.24 : 0.31;
    for (int i = 0; i < count && t < tmax; i++) {
        vec3 p = ro + rd * t; float r = length(p.xz), h = altitude(p); if (r > 89000.0 || (h > top && rd.y >= 0.0)) return -1.0;
        float gap = h - groundAt(p.xz);
        if (gap < 0.0) {
            float a = last, b = t;
            for (int k = 0; k < 9; k++) { float m = 0.5 * (a + b); vec3 q = ro + rd * m; if (altitude(q) < groundAt(q.xz)) b = m; else a = m; }
            return b;
        }
        last = t; t += max(gap * lean, 0.15 + t * grow);
    }
    return -1.0;
}
float landShadow(vec3 p, vec3 S) {
    if (S.y < -0.03) return 0.0;
    float top = landTop(), t = 4.0 + length(p) * 0.004, k = 1.0;
    for (int i = 0; i < 56; i++) {
        vec3 q = p + S * t; float h = altitude(q); if (h > top || t > 40000.0) break;
        k = min(k, 0.5 + 0.5 * (h - groundAt(q.xz)) / (t * 0.016)); if (k <= 0.0) return 0.0;
        t += max(t * 0.13, 3.0);
    }
    return smoothstep(0.0, 1.0, k);
}

vec3 lavaGlow(float heat) { vec3 c = lin(P_LAVA_TINT); return mix(c * c * 1.2, mix(c, vec3(1.0, 0.75, 0.35), 0.35), sat(heat * heat)) * heat * 2.0; }

#if HAS_FOREST && defined(PASS_SCENE)
float treeShadow(vec3 p, vec3 S, float bias);
#endif

// Exposed rock needs detail along the vertical axis as well as across a slope.
// Two oblique families of fractures break up faces that would otherwise show
// vertical streaks from the polar terrain grid. Fade each scale before it aliases.
float fissures(vec3 p, float foot) {
    vec3 q = vec3(p.x + p.y * 0.26, p.y + dot(p.xz, vec2(-0.18, 0.12)), p.z - p.y * 0.37);
    float broad = vnoise(q / vec3(76.0, 32.0, 87.0));
    float fine = vnoise(ROT3 * q / vec3(25.0, 11.0, 32.0) + 0.35 * broad);
    return (0.20 - abs(broad)) * holds(56.0, foot) + (0.20 - abs(fine)) * 0.41 * holds(19.0, foot);
}

vec3 shadeLand(vec3 p, vec3 rd, float t, bool cheap) {
    float h = altitude(p), foot = t * pc.down.w, r = length(p.xz); vec2 uv = toMap(p.xz); vec4 kind = textureLod(kindMap, uv, 0.0);
    vec3 n = groundNormal(p.xz);
    vec3 S = sunDir();
    float big = fbm(p.xz / 640.0 + shift(), cheap ? 3 : 5, 801), mid = fbm(p.xz / 41.0, 4, 811) * sat(8.0 / max(foot, 0.01) * 0.25 + 0.2);
    float groundFoot = foot / max(0.15, abs(dot(n, rd)));
    float grain = vnoise(p.xz / 3.1, 821) * holds(3.1, groundFoot) * 0.48;
    float cliff = 1.0 - smoothstep(0.55, 0.92, n.y), strata = 0.0;
    if (!cheap && cliff > 0.0 && foot < 28.0) {
        vec3 across = normalize(vec3(n.z, 0.0, -n.x)), up = cross(n, across);
        float e = max(1.4, foot * 0.68);
        strata = fissures(p, foot);
        vec2 grad = vec2(fissures(p + across * e, foot), fissures(p + up * e, foot)) - strata;
        n = normalize(n - (across * grad.x + up * grad.y) * (3.9 * cliff / e));
    }
    float slope = n.y, layer = h / 34.0 + big * 3.2 + P_TERRACES * h / 60.0;
    float bands = 0.5 + 0.5 * sin(layer * 1.9 + sin(layer * 0.73) * 1.6) * 0.75 + 0.25 * vnoise(vec2(layer * 3.1, 3.0), 841);
    vec3 rock = mix(lin(P_ROCK), lin(P_ROCK2), sat(bands * (0.55 + 0.45 * P_TERRACES) + big * 0.5)) * max(0.24, 0.86 + 0.5 * mid + 0.4 * grain + 0.5 * strata * cliff);
    vec3 soil = lin(P_SOIL) * (0.92 + 0.35 * big + 0.3 * mid + 0.3 * grain);
    vec3 alb = mix(rock, soil, smoothstep(0.66, 0.88, slope + mid * 0.16));
    #if HAS_CRATERS
    alb *= 0.88 + 0.35 * smoothstep(-0.1, 0.35, fbm(p.xz / 2600.0 + 5.0, 6, 851));
    #endif
    float tree = 0.0;
    if (P_GREEN > 0.0) {
        float dry = P_SEA > -499.0 ? smoothstep(P_SEA + 2.0, P_SEA + 9.0, h + mid * 5.0) : 1.0;
        float veg = smoothstep(0.62, 0.80, slope + mid * 0.14 + (P_GREEN - 0.6) * 0.25) * dry * smoothstep(-0.12, 0.2, big * 0.8 + P_GREEN * 0.95 - 0.42 + mid * 0.35)
            * smoothstep(P_SNOWLINE + 40.0, P_SNOWLINE - 380.0, h + big * 260.0);
        vec3 grass = leafy(); grass = mix(grass, lin(P_SOIL) * vec3(0.95, 1.0, 0.8), 0.26 + 0.5 * sat(big * 0.9 + 0.1)) * (0.95 + 0.6 * mid + 0.4 * grain);
        alb = mix(alb, grass, veg);
        #if HAS_FOREST
        tree = smoothstep(0.025, 0.82, kind.g);
        // Beyond the distance at which individual trees are resolved, group them into
        // stands. Shade the forest floor separately so clearings still admit sun.
        float distant = smoothstep(1450.0, 2800.0, r);
        vec3 needles = mix(vec3(0.55, 0.72, 0.84), vec3(0.92, 1.06, 0.78), kind.a);
        vec3 understory = mix(leafy(), lin(P_SOIL), 0.28) * vec3(0.70, 0.74, 0.61);
        float crowns = vnoise(p.xz / 12.0, 861) * holds(12.0, groundFoot);
        vec3 leaf = mix(understory, leafy() * needles * (0.85 + 0.48 * crowns), distant) * (0.93 + 0.48 * mid + 0.28 * big);
        alb = mix(alb, leaf, tree);
        #endif
    }
    float cold = 0.0;
    if (P_SNOWLINE < 5999.0) {
        cold = smoothstep(P_SNOWLINE - 130.0, P_SNOWLINE + 170.0, h + big * 300.0 + mid * 90.0) * smoothstep(0.52, 0.80, slope + mid * 0.15 + 0.09 * sat((h - P_SNOWLINE) / 900.0) - 0.10 * dot(n, S));
        alb = mix(alb, lin(P_SNOW) * 0.90, cold * mix(1.0, 0.55, tree));
    }
    vec3 emit = vec3(0);
    #if HAS_LAVA
    {
        float low = P_VOLCANO > 0.0 ? 0.6 : 1.0; vec2 q = p.xz / 420.0 + shift(); vec2 w = vec2(fbm(q, 4, 871), fbm(q + 4.0, 4, 873)) * 1.3; vec2 cc;
        vec4 k = cells(q * 0.9 + w, 881, cc); float crack = smoothstep(0.055, 0.0, k.y - k.x);
        float vein = smoothstep(0.045, 0.0, abs(vnoise(q * 0.42 + w * 0.5, 883))) * smoothstep(0.55, 0.9, slope);
        float area = smoothstep(0.1, 0.45, fbm(p.xz / 2300.0 + 2.0, 3, 887) + P_LAVA * 0.75 - 0.2) * smoothstep(P_RELIEF * 0.45, P_RELIEF * 0.05, h) * low;
        float heat = max(crack * 0.75, vein) * area * (0.55 + 0.6 * sat(0.5 + fbm(p.xz / 26.0, 4, 891)));
        alb = mix(alb, vec3(0.022, 0.02, 0.02), sat(area * P_LAVA * 1.3)); emit += lavaGlow(heat * P_LAVA * 1.1);
    }
    #endif
    #if HAS_VOLCANO
    {
        vec2 v = p.xz - volcanoAt().xz; float d = length(v), w = P_RELIEF + 200.0, a = atan(v.y, v.x);
        float inside = smoothstep(w * 0.17, w * 0.10, d); vec2 q = vec2(cos(a), sin(a)) * 2.7;
        float line = abs(fbm(vec3(q, d / w * 1.5) , 5)) ; float river = smoothstep(0.034, 0.0, line) * smoothstep(w * 1.9, w * 0.2, d) * smoothstep(0.0, 0.2, fbm(q * 0.8 + 3.0, 2, 895) + 0.18);
        float ash = smoothstep(w * 2.2, w * 0.5, d); alb = mix(alb, alb * vec3(0.33, 0.31, 0.32), ash * 0.85);
        emit += lavaGlow(inside * 1.2 + river * (0.5 + 0.8 * sat(0.5 + fbm(v / 40.0, 3, 897)))) * max(P_VOLCANO, 0.4);
        emit += lin(P_LAVA_TINT) * alb * exp(-d / (w * 0.35)) * 6.0;
    }
    #endif
    float gem = kind.b;
    if (gem > 0.01) { alb = mix(alb, lin(P_CRYSTAL_TINT) * 0.75, gem); }
    float open = kind.r * kind.r * 0.75 + kind.r * 0.25;
    if (tree > 0.0) open *= mix(1.0, 0.56 + 0.27 * kind.a + 0.16 * smoothstep(1450.0, 2800.0, r), tree);
    float ndl = sat(dot(n, S)); if (tree > 0.0) ndl = mix(ndl, sat(ndl * 0.7 + 0.14), tree);
    float sh = ndl > 0.0 && dot(sunE(), vec3(1)) > 0.0 ? (cheap ? 0.75 : landShadow(p + n * (0.6 + foot), S) * cloudShadow(p, S)) : 0.0;
    #if HAS_FOREST && defined(PASS_SCENE)
    if (!cheap && sh > 0.0 && r < 3000.0) sh *= treeShadow(p, S, 0.5);
    #endif
    vec3 sun = sunE() * lightThrough(h, S.y) / PI;
    vec3 c = alb * sun * ndl * sh;
    #if HAS_SUN2
    c += alb * sun2E() * lightThrough(h, sun2Dir().y) / PI * sat(dot(n, sun2Dir())) * (cheap ? 0.7 : landShadow(p + n, sun2Dir()));
    #endif
    vec3 bounce = lin(P_SOIL) * sun * sat(S.y) * 0.22;
    c += alb * (ambient(n) * open * 1.35 + bounce * (1.0 - n.y * 0.5) * open);
    if (cold > 0.0) { vec3 v = reflect(rd, n); c += sun * pow(sat(dot(v, S)), 18.0) * 0.25 * cold * sh; }
    if (gem > 0.01) {
        float f = pow(1.0 - sat(dot(n, -rd)), 3.0); vec3 tone = lin(P_CRYSTAL_TINT);
        c += gem * (tone * (0.12 + 0.55 * sat(0.5 + mid) + 0.5 * pow(1.0 - sat(n.y), 2.0) * sat(0.5 + fbm(p.xz / 9.0 + p.y / 14.0, 3, 865))) + ambient(reflect(rd, n)) * (0.12 + f) + sun * pow(sat(dot(reflect(rd, n), S)), 40.0) * 2.0 * sh);
    }
    #if HAS_CRYSTALS
    c += alb * lin(P_CRYSTAL_TINT) * (1.0 - kind.r) * 1.1;
    #endif
    return c + emit;
}

// Waves as many small slopes. Those too small to see become roughness instead.
vec3 waterNormal(vec2 p, float foot, out float rough) {
    vec2 g = vec2(0); float var = 0.0, len = 95.0, tall = P_WAVES * 1.15; vec2 q = p;
    float ca = cos(radians(P_WIND_AZ)), sa = -sin(radians(P_WIND_AZ)); q = mat2(ca, -sa, sa, ca) * q;
    mat2 turn = mat2(ca, sa, -sa, ca);
    for (int i = 0; i < 9; i++) {
        float keep = sat(len / (foot * 3.0 + 1e-4) - 0.5), k = 0.105 * pow(0.93, float(i)) * tall; vec2 u = q / len * vec2(1.0, 0.55), e = vec2(0.06, 0);
        if (keep > 0.0) {
            #define WAVE(x) (1.0 - abs(vnoise(x, 1201 + i)) * 1.3)
            float b = WAVE(u); g += turn * vec2(WAVE(u + e.xy) - b, WAVE(u + e.yx) - b) / e.x * k * keep * 0.55;
        }
        var += k * k * (1.0 - keep) * 1.3; q = ROT2 * q + 13.7; turn = turn * transpose(ROT2); len *= 0.47;
    }
    rough = sqrt(var + 0.0006); return normalize(vec3(-g.x, 1.0, -g.y));
}
vec3 shadeWater(vec3 ro, vec3 p, vec3 rd, float t) {
    vec3 S = sunDir(); float foot = t * pc.down.w / max(-rd.y, 0.02), rough; foot = mix(t * pc.down.w, foot, 0.35);
    vec3 n = waterNormal(p.xz, foot, rough), up = normalize(p * CURVE * 2.0 * vec3(1, 0, 1) + vec3(0, 1, 0)); n = normalize(n + up - vec3(0, 1, 0));
    if (dot(n, -rd) < 0.02) n = normalize(n - rd * (0.02 - dot(n, -rd)) * 1.02);
    float deep = P_SEA - groundAt(p.xz), c = sat(dot(n, -rd)), f = 0.02 + 0.98 * pow(1.0 - c, 5.0) / (1.0 + 18.0 * rough * rough * 1.6);
    vec3 r = reflect(rd, normalize(mix(n, up, 0.35))); r.y = max(r.y, 0.012 + rough * 0.12); r = normalize(r);
    vec3 seen, sky = air(p, r, 1e9, 14, seen); vec4 cl = cloudVolume(p, r, 1e9, 22, 0.5); vec4 ice = iceClouds(p, r); sky = sky * (1.0 - cl.a) * (1.0 - ice.a) + cl.rgb + ice.rgb * (1.0 - cl.a) + polarLight(r) * (1.0 - cl.a);
    #if LAND_TERRAIN
    { float hit = marchLand(p + vec3(0, 1.0, 0), r, 30000.0, true); if (hit > 0.0) { vec3 q = p + r * hit; sky = shadeLand(q, r, hit + t, true) * exp(-hit * 1.5e-5); } }
    #endif
    float open = cloudShadow(p, S);
    #if LAND_TERRAIN
    open *= landShadow(p + vec3(0, 1.5, 0), S);
    #endif
    vec3 sun = sunE() * lightThrough(max(altitude(p), 0.0), S.y);
    // Light that enters the water and comes back out.
    vec3 body = lin(P_WATER), bed = lin(P_SOIL) * exp(-max(deep, 0.0) * vec3(0.42, 0.13, 0.10));
    vec3 under = (body * 1.4 + bed) * (sun / PI * sat(S.y) * open + E[0].rgb);
    under += body * vec3(0.5, 1.0, 0.8) * sun / PI * pow(sat(dot(rd, S) * 0.5 + 0.5), 3.0) * 0.5 * open * P_WAVES;
    // Sun glitter.
    vec3 hv = normalize(S - rd); float nh = max(dot(n, hv), 0.05), a2 = max(rough * rough * 2.0, 0.0006), d = exp((nh * nh - 1.0) / (a2 * nh * nh)) / (PI * a2 * pow(nh, 4.0));
    vec3 glint = sun * d * (0.02 + 0.98 * pow(1.0 - sat(dot(hv, S)), 5.0)) / max(4.0 * max(c, 0.05), 0.2) * open * step(0.0, S.y + 0.02);
    vec3 col = mix(under, sky, f) + min(glint, vec3(60.0));
    float foamN = fbm(p.xz / 13.0, 5, 1251), shore = smoothstep(3.6, 0.2, deep + foamN * 3.0) * smoothstep(-0.2, 0.25, foamN + 0.12 + 0.3 * sin(deep * 2.3));
    float caps = smoothstep(0.55, 0.9, P_WAVES) * smoothstep(0.23, 0.42, fbm(p.xz / vec2(31.0, 17.0), 6, 1261)) * exp(-t / 9000.0);
    return mix(col, vec3(0.75) * (sun / PI * sat(S.y + 0.1) * open + E[0].rgb), sat(shore * 0.8 + caps * 0.75) * exp(-foot * 0.06));
}

// ---- city --------------------------------------------------------------------------------------------------
const float BLOCK = 92.0;
bool box(vec3 ro, vec3 inv, vec3 lo, vec3 hi, out float t, out vec3 n) {
    vec3 a = (lo - ro) * inv, b = (hi - ro) * inv, mn = min(a, b), mx = max(a, b); float s = max(max(mn.x, mn.y), mn.z), e = min(min(mx.x, mx.y), mx.z);
    t = s; n = -sign(inv) * step(mn.yzx, mn.xyz) * step(mn.zxy, mn.xyz); return e > max(s, 0.0) && s > 0.0;
}
float skyline(vec2 c) {   // how tall this part of the city is, 0..1
    float r = length(c); return sat((0.30 + 1.25 * pow(sat(0.5 + fbm(c / 1500.0 + shift(), 3, 1301)), 2.2)) * smoothstep(12000.0, 3500.0, r)) * smoothstep(150.0, 480.0, r);
}
vec3 facade(vec3 p, vec3 n, vec3 rd, float t, float id, float id2, float tall, float roofY, vec2 size, vec2 local) {
    vec3 S = sunDir(), glass = mix(vec3(0.025, 0.03, 0.04), vec3(0.16, 0.15, 0.14), step(0.55, id2) * 0.9) * (0.7 + 0.6 * id);
    float foot = t * pc.down.w, sun = sat(dot(n, S)) * (S.y > 0.0 ? 1.0 : 0.0);
    vec3 sunL = sunE() * lightThrough(p.y, S.y) / PI, amb = ambient(n) * mix(0.35, 1.0, sat(p.y / 90.0));
    vec3 street = lin(P_CITY_TINT) * exp(-p.y / 38.0) * 0.9 * P_CITY;
    if (n.y > 0.5) return vec3(0.09) * (sunL * sun + amb) + lin(P_NEON) * step(0.93, id) * 0.4;
    float u = abs(n.x) > 0.5 ? local.y : local.x, w = mix(2.6, 4.4, id), fl = mix(3.4, 4.3, id2); vec2 g = vec2(u / w, p.y / fl), cell = floor(g), f = fract(g);
    float fine = sat(1.6 - foot / w * 1.5), pane = smoothstep(0.08, 0.14, f.x) * smoothstep(0.94, 0.88, f.x) * smoothstep(0.16, 0.24, f.y) * smoothstep(0.95, 0.88, f.y);
    vec3 h = hash2(ivec2(cell) + ivec2(int(id * 991.0), int(id2 * 773.0)), 1311 + int(n.x + n.z * 2.0)); vec3 hf = hash2(ivec2(int(cell.y), int(id * 4099.0)), 1321);
    float busy = P_CITY * mix(0.35, 1.25, hash2(ivec2(int(id * 7919.0), 3), 1331).x), lit = step(h.x, busy * (hf.x > 0.82 ? 2.2 : 0.75)) * (0.25 + 1.1 * h.y * h.y);
    vec3 tone = h.z > 0.87 ? mix(lin(P_NEON), vec3(1), 0.4) : h.z > 0.6 ? vec3(0.85, 0.92, 1.0) : lin(P_CITY_TINT);
    vec3 mean = (lin(P_CITY_TINT) * 0.66 + vec3(0.25)) * busy * 0.36;
    // Far away single windows blur into clumps rather than one even glow.
    float clump = 0.35 + 1.5 * pow(hash2(ivec2(floor(g / 5.0)) + int(id * 501.0), 1341).x, 2.5);
    vec3 glow = mix(mean * clump * 0.7, tone * lit * pane, fine) * 1.5;
    float fres = 0.05 + 0.6 * pow(1.0 - sat(dot(n, -rd)), 4.0); vec3 r = reflect(rd, n); r.y = abs(r.y);
    vec3 wall = glass * mix(1.0, 0.45, pane * fine), c = wall * (sunL * sun + amb + street) + ambient(r) * fres * mix(0.7, 1.0, pane * fine) + sunL * pow(sat(dot(r, S)), 220.0) * 5.0 * step(0.0, S.y);
    c += glow;
    float edge = min(abs(u), 1e3), top = roofY - p.y;                                   // light strips and signs
    if (id > 0.80) c += lin(P_NEON) * smoothstep(1.3 + foot, 0.0, abs(top - 3.0)) * 4.5 * P_CITY;
    if (id2 > 0.86 && tall > 120.0) c += mix(lin(P_NEON), lin(P_CITY_TINT), step(0.5, fract(id * 17.0))) * smoothstep(0.9 + foot, 0.0, abs(edge)) * 3.2 * P_CITY;
    if (id2 < 0.09 && p.y > roofY * 0.55 && p.y < roofY * 0.85) { vec2 q = floor(vec2(u, p.y) / 3.2); float on = step(0.35, hash2(ivec2(q), 1351 + int(id * 99.0)).x); c += mix(lin(P_NEON), lin(P_NEON).zxy, step(0.5, id)) * on * step(abs(u), size.x * 0.32) * 3.5 * P_CITY; }
    return c;
}
float marchCity(vec3 ro, vec3 rd, out vec3 col) {
    vec3 inv = 1.0 / (rd + vec3(equal(rd, vec3(0))) * 1e-6); vec2 c = floor(ro.xz / BLOCK), st = sign(rd.xz + 1e-9), side = (st * 0.5 + 0.5 + c - ro.xz / BLOCK) * BLOCK * inv.xz, delta = BLOCK * abs(inv.xz);
    side = abs(side); float t = 0.0; col = vec3(0); float down = rd.y < 0.0 ? ro.y / -rd.y : 1e9;
    for (int i = 0; i < 190 && t < min(down, 14000.0); i++) {
        vec2 mid = (c + 0.5) * BLOCK; float s = skyline(mid);
        if (s > 0.015) {
            float best = 1e9; vec3 bestCol = vec3(0);
            int parts = hash2(ivec2(c), 1361).x > 0.55 ? 1 : 2;
            for (int k = 0; k < parts * parts; k++) {
                vec3 h = hash2(ivec2(c) * 2 + ivec2(k & 1, k >> 1), 1367), h2 = hash2(ivec2(c) * 2 + ivec2(k & 1, k >> 1), 1373);
                float inner = BLOCK - 20.0, part = inner / float(parts); vec2 o = mid - inner * 0.5 + (vec2(k & 1, k >> 1) + 0.5) * part, half_ = part * (0.34 + 0.13 * h2.xy);
                float tall = 14.0 + P_TOWER * s * (0.12 + 0.95 * pow(h.x, 2.6)); int tiers = h2.z > 0.5 && tall > 70.0 ? 3 : 1; float y0 = 0.0;
                for (int q = 0; q < tiers; q++) {
                    float y1 = tiers == 1 ? tall : tall * (q == 0 ? 0.58 : q == 1 ? 0.86 : 1.0); vec2 hw = half_ * (1.0 - 0.2 * float(q)); float ht; vec3 n;
                    if (box(ro, inv, vec3(o.x - hw.x, y0, o.y - hw.y), vec3(o.x + hw.x, y1, o.y + hw.y), ht, n) && ht < best) { best = ht; vec3 p = ro + rd * ht; bestCol = facade(p, n, rd, ht, h.y, h.z, tall, y1, hw, p.xz - o); }
                    y0 = y1;
                }
                if (tall > P_TOWER * 0.5) { float ht; vec3 n; if (box(ro, inv, vec3(o.x - 0.8, tall, o.y - 0.8), vec3(o.x + 0.8, tall * 1.14, o.y + 0.8), ht, n) && ht < best) { best = ht; float y = (ro + rd * ht).y; bestCol = vec3(0.05) + vec3(3.5, 0.15, 0.1) * step(tall * 1.125, y); } }
            }
            if (best < down && best < 1e8) { col = bestCol; return best; }
        }
        if (side.x < side.y) { t = side.x; side.x += delta.x; c.x += st.x; } else { t = side.y; side.y += delta.y; c.y += st.y; }
    }
    if (down < 1e8) {                                      // streets with traffic
        vec3 p = ro + rd * down; vec2 g = abs(fract(p.xz / BLOCK) - 0.5) * BLOCK; float road = max(g.x, g.y), foot = down * pc.down.w, r = length(p.xz);
        vec3 S = sunDir(); col = vec3(0.05) * (sunE() * lightThrough(0.0, S.y) / PI * sat(S.y) * 0.5 + E[0].rgb * 0.5);
        float lane = smoothstep(37.5, 38.5, road); vec2 cell = floor(p.xz / vec2(7.0)); float car = step(0.72, hash2(ivec2(cell), 1381).x);
        vec3 lamp = lin(P_CITY_TINT) * (0.12 + 0.5 * exp(-pow((road - 40.0) / 3.0, 2.0))) * P_CITY; vec3 cars = mix(vec3(1.0, 0.93, 0.8), vec3(1.0, 0.08, 0.04), step(0.5, hash2(ivec2(floor(p.xz / BLOCK)), 1391).y)) * car * 2.6;
        col += (lamp + mix(vec3(0.35, 0.28, 0.2) * 0.8, cars, sat(1.5 - foot / 5.0)) * lane * P_CITY) * smoothstep(20000.0, 9000.0, r); return down;
    }
    return -1.0;
}

// ---- floating islands --------------------------------------------------------------------------------------
float isleShape(vec3 q, float size, vec3 h, out float top) {
    float r = length(q.xz) / size, edge = 1.0 + 0.34 * fbm(q.xz / size * 1.6 + h.xy * 31.0, 4, 1401);
    vec2 u = q.xz / size; float hills = fbm(u * 2.2 + h.yz * 17.0, 6, 1411), body = sat(1.0 - r / edge);
    top = (0.05 + 0.55 * h.z * smoothstep(0.1, 0.6, body)) * size * sat(0.45 + hills * 1.7) * smoothstep(0.0, 0.14, body);
    float under = pow(body, 0.62) * (0.75 + 0.6 * h.x) * size * (0.62 + 0.75 * ridged(vec3(u * 2.1 + h.zx * 9.0, q.y / size * 0.8), 5));
    float side = (r - edge) * size * 0.6; return max(side, max(q.y - top, -q.y - under) * 0.62);
}
float marchIsles(vec3 ro, vec3 rd, out vec3 col) {
    float best = 1e9; vec3 bh, bc; float bs = 0.0; col = vec3(0);
    for (int i = 0; i < 26; i++) {
        vec3 h = hash3(ivec3(i, int(P_SEED), 77)), h2 = hash3(ivec3(i, int(P_SEED), 78)); float dist = 380.0 * pow(24.0, (float(i) + h.x) / 26.0), size = dist * (0.07 + 0.17 * h2.x * h2.x) * mix(1.0, 0.7, float(i) / 26.0);
        float a = float(i) * 2.39996 + h.y * 0.9; vec3 c = vec3(cos(a) * dist, ro.y + dist * mix(-0.30, 0.34, h.z), sin(a) * dist); vec2 t;
        if (!sphere(ro - c, rd, size * 1.55, t) || t.x > best || t.y < 0.0) continue;
        float s = max(t.x, 0.0), top; for (int k = 0; k < 110 && s < t.y; k++) {
            float d = isleShape(ro + rd * s - c, size, h2, top); if (d < s * 0.0005) { if (s < best) { best = s; bh = h2; bc = c; bs = size; } break; } s += max(d * 0.75, s * 0.0004); }
    }
    if (best > 1e8) return -1.0;
    vec3 p = ro + rd * best, q = p - bc; float top, e = max(best * 0.0009, bs * 0.004), d0 = isleShape(q, bs, bh, top), dump;
    vec3 n = normalize(vec3(isleShape(q + vec3(e, 0, 0), bs, bh, dump), isleShape(q + vec3(0, e, 0), bs, bh, dump), isleShape(q + vec3(0, 0, e), bs, bh, dump)) - d0);
    float big = fbm(q / bs * 5.0, 5), fine = fbm(q / bs * 26.0, 5); vec3 S = sunDir();
    vec3 rock = mix(lin(P_ROCK), lin(P_ROCK2), sat(0.5 + 0.5 * sin(q.y / bs * 34.0 + big * 7.0) * 0.7 + fine)) * (0.85 + 0.8 * fine);
    float green = smoothstep(0.45, 0.72, n.y + fine * 0.25) * smoothstep(-0.05 * bs, 0.0, q.y) * P_GREEN; float forest = smoothstep(0.0, 0.18, big + P_TREES - 0.55);
    vec3 leaf = leafy() * mix(1.0, 0.42 + 0.5 * sat(0.5 + fbm(q / bs * 90.0, 3) * 1.6), forest); vec3 alb = mix(rock, mix(lin(P_SOIL), leaf, 0.85), green);
    if (P_SNOWLINE < 5999.0) alb = mix(alb, lin(P_SNOW) * 0.9, smoothstep(0.4, 0.65, n.y + fine * 0.3) * step(P_SNOWLINE, q.y / bs * 1000.0));
    float shade = 1.0, s = bs * 0.02; for (int k = 0; k < 26 && s < bs * 2.0; k++) { float d = isleShape(q + n * e * 2.0 + S * s, bs, bh, dump); shade = min(shade, 0.5 + 0.5 * d / (s * 0.05)); if (shade <= 0.0) break; s += max(d, bs * 0.02); }
    float ao = sat(0.35 + 0.65 * isleShape(q + n * bs * 0.09, bs, bh, dump) / (bs * 0.06));
    col = alb * (sunE() * lightThrough(max(p.y, 0.0), S.y) / PI * sat(dot(n, S)) * smoothstep(0.0, 1.0, shade) * cloudShadow(p, S) + ambient(n) * mix(0.45, 1.0, ao));
    #if HAS_CRYSTALS
    { vec2 cc; vec4 k = cells(q.xz / bs * 17.0 + q.y / bs * 9.0, 1421, cc); float g = smoothstep(0.2, 0.05, k.x) * step(k.z, P_CRYSTALS * 0.5) * smoothstep(0.3, -0.3, n.y); col += lin(P_CRYSTAL_TINT) * g * 5.0; }
    #endif
    return best;
}

// ---- smoke over the volcano and mist in the valleys --------------------------------------------------------
vec4 plume(vec3 ro, vec3 rd, float tmax, float jitter) {
    #if HAS_VOLCANO
    vec3 v = volcanoAt(); float w = P_RELIEF + 200.0, y0 = w * 1.0, y1 = y0 + 5200.0 + w; vec2 blow = direction(P_WIND_AZ, 0.0).xz;
    float dist = length(v.xz), reach = 5600.0; vec3 mid = vec3(v.x + blow.x * 2200.0, (y0 + y1) * 0.5, v.z + blow.y * 2200.0); vec2 t; if (!sphere(ro - mid, rd, reach, t) || t.y < 0.0) return vec4(0);
    float a = max(t.x, 0.0), b = min(t.y, tmax); if (b <= a) return vec4(0);
    const int STEPS = 72; float dt = (b - a) / float(STEPS), through = 1.0; vec3 total = vec3(0), S = sunDir(), hot = lin(P_LAVA_TINT);
    #define SMOKE(p, r_) smokeAt(p, v, blow, y0, y1, w, r_)
    for (int i = 0; i < STEPS; i++) {
        vec3 p = ro + rd * (a + (float(i) + jitter) * dt); float y = (altitude(p) - y0) / (y1 - y0); if (y < -0.01 || y > 1.0) continue;
        vec2 c = v.xz + blow * pow(max(y, 0.0), 1.7) * 4600.0; float r = w * 0.11 + 2500.0 * pow(max(y, 0.0), 0.8), d = length(p.xz - c) / r; if (d > 1.5) continue;
        vec4 n = textureLod(noiseVolume, p / 4300.0, 0.0), m = textureLod(noiseVolume, p / 1250.0 + n.b * 0.12, 0.0); float dens = sat((1.15 - d) * 1.7 - (1.0 - n.r) * 1.05 - (1.0 - m.g) * 1.0) * 1.5 * smoothstep(1.0, 0.7, y) * 1.4;
        if (dens <= 0.0) continue;
        float toSun = sat(1.0 - d + dot(normalize(vec3(p.xz - c, 0.0)).xy, S.xz) * 0.6); float shade = exp(-(1.0 - sat(dot(normalize(vec3(p.x - c.x, r * 0.25, p.z - c.y)), S) * 0.5 + 0.5)) * 3.2) ;
        vec3 light = sunE() * lightThrough(p.y, S.y) * (0.06 + 0.10 * phaseHG(dot(rd, S), 0.5)) * shade * mix(1.0, 0.5, dens) + ambient(vec3(0, 1, 0)) * 0.45 + hot * exp(-max(y, 0.0) * 34.0) * (2.5 + 5.0 * m.g);
        float keep = exp(-dens * dt * 0.006 * P_VOLCANO); total += through * (1.0 - keep) * light * vec3(0.42, 0.40, 0.39); through *= keep;
    }
    vec3 seen, veil = air(ro, rd, 0.5 * (a + b), 8, seen); return vec4(total * seen + veil * (1.0 - through), 1.0 - through);
    #else
    return vec4(0);
    #endif
}
vec4 valleyMist(vec3 ro, vec3 rd, float t) {
    if (P_MIST <= 0.0) return vec4(0);
    float tall = 35.0 + 120.0 * P_MIST, floor_ = max(P_SEA, -20.0), y0 = ro.y - floor_, dy = rd.y; t = min(t, 60000.0);
    float y1 = altitude(ro + rd * t) - floor_, mean = abs(y1 - y0) < 1.0 ? exp(-y0 / tall) : tall * (exp(-max(y0, 0.0) / tall) - exp(-max(y1, 0.0) / tall)) / (y1 - y0);
    vec3 p = ro + rd * min(t, 9000.0) * 0.8; float patch_ = 0.15 + 1.9 * sat(0.45 + fbm(p.xz / 1700.0 + shift(), 5, 1431) * 1.7);
    float a = 1.0 - exp(-max(mean, 0.0) * t * 0.00042 * P_MIST * patch_); vec3 S = sunDir();
    vec3 light = sunE() * lightThrough(200.0, S.y + 0.02) * (phaseHG(dot(rd, S), 0.72) * 0.75 + 0.045) + E[0].rgb * 0.7; return vec4(light * a, a);
}
