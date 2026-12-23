// Everything beyond the air. Each function adds to "col"; "solid" says how much of the stars it hides.
vec3 blackbody(float t) { // t: 0 red .. 1 blue
    return mix(mix(vec3(1.0, 0.45, 0.2), vec3(1.0, 0.92, 0.82), sat(t * 2.0)), vec3(0.6, 0.75, 1.0), sat(t * 2.0 - 1.0));
}

void nebula(vec3 d, inout vec3 col, inout float solid) {
    #if HAS_NEBULA
    vec3 p = d * 2.1 / P_NEBULA_SCALE + shift().xyx * 0.31;
    vec3 warp = vec3(fbm(p * 1.1, 4), fbm(p * 1.1 + 13.7, 4), fbm(p * 1.1 + 31.1, 4));
    vec3 q = p + warp * 1.15;
    float body = smoothstep(-0.34, 0.36, fbm(q, 6));
    float veil = ridged(q * 1.35 + 5.0, 7);
    float fine = ridged(p * 3.1 + warp * 2.2, 6);
    float mixer = smoothstep(-0.25, 0.3, fbm(p * 0.8 + warp * 0.7 + 40.0, 4));
    vec3 a = lin(P_NEBULA_A), b = lin(P_NEBULA_B);
    float gas = body * (0.16 + 1.0 * veil * veil + 0.35 * fine * fine);
    vec3 tint = mix(a, b, mixer);
    vec3 hot = mix(vec3(1), tint, 0.45);
    float core = pow(sat(body * veil * 1.25), 4.0);
    vec3 glow = tint * gas * 1.5 + hot * core * 1.8;
    // Cold dust in front, lit at its edges.
    float dust = smoothstep(0.02, 0.36, fbm(q * 1.6 + 71.0, 7) + 0.10) * P_NEBULA_DUST;
    glow = glow * (1.0 - 0.93 * dust) + tint * dust * (1.0 - dust) * body * 0.35;
    col = col * (1.0 - 0.8 * dust * body) + glow * P_NEBULA * 1.5;
    solid = max(solid, sat(dust * body * 1.1 + core * 0.4));
    #endif
}

void milkyWay(vec3 d, inout vec3 col, inout float solid) {
    #if HAS_MILKYWAY
    vec3 axis = direction(P_MILKYWAY_AZ, 90.0 - P_MILKYWAY_TILT);
    mat3 f = frame(axis); vec3 g = d * f; // g.z: distance from the band
    float along = atan(g.y, g.x), bulge = exp(-pow(along * 0.95, 2.0));
    float warp = fbm(d * 2.6 + 3.0, 4) * 0.16;
    float w = 0.13 + 0.11 * bulge, y = (g.z + warp * 0.35) / w;
    float band = exp(-y * y) * (0.5 + 0.9 * bulge);
    float mottled = 0.55 + 0.9 * smoothstep(-0.4, 0.5, fbm(d * 7.0, 6));
    float lane = smoothstep(-0.10, 0.30, fbm(d * vec3(4.2) + warp * 3.0 + 9.0, 7) + 0.22 - abs(g.z + warp * 0.5) * 3.4);
    lane = max(lane, 0.75 * smoothstep(0.05, 0.4, ridged(d * 3.3 + 21.0, 6) - 0.32 - abs(g.z) * 1.3));
    vec3 tone = mix(vec3(0.52, 0.62, 0.95), vec3(1.0, 0.80, 0.58), sat(bulge * 1.1 * exp(-y * y * 0.8)));
    float grain = pow(hash3(d * 900.0).x, 18.0) * 1.3 + pow(hash3(d * 520.0 + 9.0).x, 30.0) * 3.0;
    vec3 light = tone * band * mottled * (1.0 + grain) * 0.40;
    light += vec3(1.0, 0.25, 0.35) * band * pow(sat(fbm(d * 9.0 + 50.0, 4) * 2.2 - 0.25), 3.0) * 1.3;
    float dark = lane * exp(-y * y * 0.6);
    col += light * (1.0 - 0.9 * dark) * P_MILKYWAY; solid = max(solid, dark * 0.75);
    #endif
}

void galaxy(vec3 d, inout vec3 col, inout float solid) {
    #if HAS_GALAXY
    vec3 c = direction(P_GALAXY_AZ, P_GALAXY_EL); mat3 f = frame(c); vec3 g = d * f;
    if (g.z <= 0.05) return;
    vec2 p = g.xy / g.z / tan(radians(P_GALAXY) * 0.5);
    p = mat2(0.86, 0.5, -0.5, 0.86) * p; p.y /= 0.46;       // seen at a slant
    float r = length(p); if (r > 1.7) return;
    float a = atan(p.y, p.x), wind_ = log(max(r, 0.02)) * 3.1;
    vec2 n = p * 5.0; float warp = fbm(n, 5, 811) * 0.55;
    float arm = 0.5 + 0.5 * cos(2.0 * (a - wind_) + warp * 2.4), arm2 = 0.5 + 0.5 * cos(4.0 * (a - wind_) + 1.0 + warp * 3.5);
    float disc = exp(-r * 2.7) * smoothstep(1.65, 0.7, r);
    float arms = pow(arm, 2.4) + 0.35 * pow(arm2, 3.0);
    float core = exp(-r * 15.0) * 7.0 + exp(-r * 6.0) * 1.3;
    float dust = smoothstep(0.35, 0.95, 0.5 + 0.5 * cos(2.0 * (a - wind_) + 0.85 + warp * 3.0)) * smoothstep(0.08, 0.25, r) * (0.5 + fbm(p * 11.0, 5, 821));
    vec3 light = mix(vec3(0.42, 0.56, 1.0), vec3(1.0, 0.78, 0.52), exp(-r * 3.4)) * disc * (0.12 + arms * (0.6 + 0.9 * sat(0.5 + fbm(p * 9.0, 5, 831)))) * 2.6;
    light += vec3(1.0, 0.8, 0.58) * core * 0.55;
    light += vec3(1.0, 0.3, 0.45) * disc * pow(arm, 5.0) * pow(sat(fbm(p * 14.0, 4, 841) * 2.0), 2.0) * 5.0;
    float bits = pow(hash2(ivec2(p * 420.0), 851).x, 40.0) * disc * arms * 18.0;
    light *= 1.0 - 0.8 * sat(dust) * exp(-r * 0.7);
    col += light + bits * vec3(0.7, 0.82, 1.0); solid = max(solid, sat(lum(light) * 2.5));
    #endif
}

// Planets are lit from a little nearer the viewer than the sun really is, so that most of them show a day side.
vec3 planetSun = vec3(0, 1, 0);
// Light from "n" lit by both suns, with a night side that is dark but not black.
vec3 sunlit(vec3 n, float soft) {
    vec3 l = sunE() * smoothstep(-soft, 1.0, dot(n, planetSun));
    #if HAS_SUN2
    l += sun2E() * smoothstep(-soft, 1.0, dot(n, sun2Dir()));
    #endif
    return l / PI;
}

void planet(vec3 d, float type, float size, float az, float el, vec3 ca, vec3 cb, float ring, float tilt, float salt,
            inout vec3 col, inout float solid) {
    if (type < 0.5) return;
    vec3 c = direction(az, el); float cosTo = dot(d, c), rad = radians(size) * 0.5;
    float reach = ring > 0.0 ? 2.6 : 1.35;
    if (cosTo < cos(min(rad * reach, 3.1))) return;
    float D = 1.0 / sin(min(rad, 1.5)); vec3 centre = c * D;
    mat3 f = frame(c); float ct = cos(radians(tilt)), st = sin(radians(tilt));
    vec3 pole = normalize(f[1] * ct * 0.93 + f[0] * st * 0.93 - f[2] * 0.37);
    mat3 local = frame(pole);
    ca = lin(ca); cb = lin(cb);
    vec3 S = normalize(sunDir() - c * 0.6); planetSun = S;
    float pixel = 0.0012 / rad;                              // size of a texel on the unit sphere
    int oct = int(clamp(log2(1.0 / (pixel * 1.5)), 3.0, 9.0));

    // The ring's far half goes behind the ball, the near half in front of it.
    float ringT = -1.0; vec4 ringC = vec4(0);
    if (ring > 0.0) {
        float dn = dot(d, pole); ringT = dot(centre, pole) / (abs(dn) < 1e-5 ? 1e-5 : dn);
        vec3 h = d * ringT - centre; float r = length(h);
        if (ringT > 0.0 && r > 1.28 && r < 2.45) {
            float x = (r - 1.28) / 1.17;
            float bands = 0.5 + 0.5 * vnoise(vec2(r * 9.0, salt), 861) + 0.45 * vnoise(vec2(r * 31.0, salt), 862) + 0.28 * vnoise(vec2(r * 90.0, salt), 863);
            bands *= smoothstep(0.0, 0.05, x) * smoothstep(1.0, 0.93, x) * (1.0 - 0.92 * smoothstep(0.022, 0.012, abs(x - 0.63))) * mix(0.35, 1.0, smoothstep(0.12, 0.3, x));
            float a = sat(bands * 0.95) * ring;
            vec2 sh; float dark = sphere(h, S, 1.0, sh) && sh.y > 0.0 ? 0.03 : 1.0;
            float through_ = dot(S, pole) * dot(-d, pole) > 0.0 ? 1.0 : 0.45;
            vec3 tone = mix(mix(ca, vec3(lum(ca)), 0.4), cb, 0.5 + 0.5 * vnoise(vec2(r * 17.0, salt), 864));
            ringC = vec4((tone * 1.25 + 0.08) * SUN_E * P_SUN_POWER * lin(P_SUN_COLOR) / PI * 0.62 * dark * through_, a);
        }
    }
    vec2 t; bool hit = sphere(-centre, d, 1.0, t);
    if (ringC.a > 0.0 && (!hit || ringT > t.x)) { if (!hit) { col = mix(col, ringC.rgb, ringC.a); solid = max(solid, ringC.a); } }

    // Glow of the planet's own air outside the edge.
    float airy = type == 2.0 ? 1.0 : type == 3.0 ? 0.35 : type == 4.0 ? 0.3 : 0.0;
    vec3 airTone = type == 2.0 ? vec3(0.28, 0.52, 1.0) : mix(ca, vec3(1), 0.35);
    float edge = length(cross(d, centre)); // closest approach to the centre
    if (!hit && airy > 0.0) {
        vec3 n = normalize(d * dot(d, centre) - centre);
        col += airTone * airy * exp(-(edge - 1.0) * 55.0) * sunlit(n, 0.35) * 0.55;
    }
    if (!hit) return;
    vec3 n = d * t.x - centre, m = n * local; // m: rotated with the planet
    vec3 q = m + salt * 1.7;
    vec3 alb = ca; vec3 emit = vec3(0); vec3 bumpN = n; float gloss = 0.0, clouds = 0.0, soft = 0.03, cont = 0.0;
    if (type == 3.0) {                                       // gas giant
        float lat = m.z; vec3 w = q * 2.2;
        float swirl = fbm(vec3(w.xy * 1.4, w.z * 6.0), 6);
        float curl = fbm(vec3(q.xy * 3.0 + swirl * 0.9, lat * 15.0 + swirl * 1.6), min(oct, 7));
        float y = lat * 7.0 + swirl * 0.42 + curl * 0.22;
        float band = 0.5 + 0.5 * sin(y * 2.1 + sin(y * 0.9 + salt) * 1.9), fine = vnoise(vec2(y * 5.2, salt), 871);
        alb = mix(ca, cb, smoothstep(0.12, 0.88, band + fine * 0.35 + curl * 0.5));
        alb = mix(alb, vec3(0.92, 0.88, 0.8) * mix(vec3(1), ca, 0.35), 0.5 * smoothstep(0.1, 0.55, curl + fine * 0.3));
        // One great storm, with the bands bent round it.
        vec3 eye = normalize(vec3(cos(salt * 2.3 + 2.6), sin(salt * 2.3 + 2.6), -0.38)); vec2 e = vec2(dot(m - eye, normalize(cross(vec3(0,0,1), eye))), m.z - eye.z) * vec2(1.0, 1.9);
        float er = length(e); if (dot(m, eye) > 0.0) { float ea = atan(e.y, e.x) + 0.5 / (er + 0.05);
            float st_ = fbm(vec3(vec2(cos(ea), sin(ea)) * er * 14.0, salt), 5);
            alb = mix(alb, mix(cb * 1.25, vec3(0.9, 0.8, 0.7) * ca, 0.35 + st_), smoothstep(0.24, 0.13, er)); }
        alb *= 0.92; soft = 0.12;
    } else {
        cont = fbm(q * 1.55 + 0.6 * vec3(fbm(q * 1.4, 4), fbm(q * 1.4 + 9.0, 4), 0), oct);
        float e = 0.012, hill = ridged(q * 3.6, min(oct, 7));
        vec3 T1 = normalize(cross(m, vec3(0.31, 0.2, 0.93))), T2 = cross(m, T1);
        #define REL(x) (fbm((x) * 5.0, min(oct, 7)) + 0.6 * ridged((x) * 3.6, min(oct, 6)))
        float b0 = REL(q), bx = REL(q + T1 * e), by = REL(q + T2 * e); float strength = 0.042;
        if (type == 1.0 || type == 6.0) {                    // bare rock, with craters
            alb = mix(cb, ca, smoothstep(-0.28, 0.3, cont + hill * 0.2));
            for (int k = 0; k < 4; k++) {
                float s = 3.2 * pow(2.3, float(k)); vec3 cp = q * s; ivec3 ci = ivec3(floor(cp)); float amount = type == 6.0 ? 0.62 : 0.3;
                for (int z = -1; z <= 1; z++) for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
                    ivec3 cc = ci + ivec3(x, y, z); vec3 h = hash3(cc + k * 57); if (h.x > amount) continue;
                    vec3 o = vec3(cc) + 0.5 + (h - 0.5) * 0.6; float cr = 0.18 + 0.27 * h.y; vec3 to = cp - o; float dist = length(to) / cr;
                    if (dist > 2.2) continue;
                    float slopeAt = dist < 1.0 ? dist * 1.3 : -1.1 * exp(-(dist - 1.0) * 4.0);
                    vec3 lean = to / max(length(to), 1e-4) * slopeAt * 0.42;
                    bumpN -= (local * lean) * (dist < 1.0 ? 1.0 : 1.0) * 0.8;
                    alb *= dist < 0.9 ? 0.88 : 1.0 + 0.16 * exp(-(dist - 1.0) * 3.0) * h.z;
                }
            }
            if (type == 6.0) alb *= mix(0.52, 1.0, smoothstep(-0.12, 0.16, fbm(q * 1.2 + 4.0, 5)));
            strength = 0.03;
        } else if (type == 2.0) {                            // seas, land, ice caps and weather
            float land = smoothstep(0.0, 0.035, cont - 0.02); float lat = abs(m.z);
            vec3 ground = mix(ca, cb, smoothstep(-0.2, 0.3, fbm(q * 3.0 + 3.0, 6) + (lat - 0.4) * 0.6));
            vec3 seaC = mix(vec3(0.008, 0.03, 0.09), vec3(0.02, 0.12, 0.17), smoothstep(-0.12, 0.02, cont));
            alb = mix(seaC, ground * (0.7 + 0.6 * hill), land); gloss = 1.0 - land; strength *= land;
            float ice = smoothstep(0.80, 0.86, lat + fbm(q * 4.0, 5) * 0.12); alb = mix(alb, vec3(0.85, 0.9, 0.95), ice); gloss *= 1.0 - ice;
            vec3 cw = q * vec3(2.0, 2.0, 3.0) + 11.0; vec3 cq = cw + 0.9 * vec3(fbm(cw, 4), fbm(cw + 5.0, 4), 0);
            clouds = smoothstep(0.02, 0.42, fbm(cq * 1.3, oct) + 0.16 * ridged(cq * 1.1, 5));
        } else if (type == 4.0) {                            // ice, with cracks
            float crack = pow(sat(ridged(q * 2.6 + cont, oct) * 1.15), 5.0);
            alb = mix(ca, vec3(0.86, 0.92, 0.98), smoothstep(-0.25, 0.35, cont)); alb = mix(alb, cb, crack * 0.85); strength = 0.018; gloss = 0.35;
        } else if (type == 5.0) {                            // crust over lava
            float crack = pow(sat(ridged(q * 2.3 + cont * 0.6, oct) * 1.12), 6.0), pool = smoothstep(0.17, 0.3, cont);
            alb = cb * (0.55 + 0.7 * hill); vec3 hot = mix(ca, vec3(1.0, 0.85, 0.45), sat(crack * crack + pool * 0.35 * hill));
            emit = hot * (crack * 5.0 + pool * (0.7 + 2.2 * hill * hill)) * 1.7; strength = 0.05;
        }
        bumpN += local * ((T1 * (b0 - bx) + T2 * (b0 - by)) / e * strength);
    }
    bumpN = normalize(bumpN);
    vec3 light = sunlit(bumpN, soft) * mix(1.0, smoothstep(-0.12, 0.12, dot(n, S)), HAS_SUN2 == 1 ? 0.0 : 1.0);
    if (ring > 0.0) {
        float k = dot(-n, pole) / dot(S, pole); vec3 h = n + S * k; float r = length(h);
        if (k > 0.0 && r > 1.28 && r < 2.45) light *= 1.0 - 0.75 * ring * smoothstep(0.0, 0.05, (r - 1.28) / 1.17) * (0.5 + 0.5 * vnoise(vec2(r * 9.0, salt), 861));
    }
    vec3 c0 = alb * light * 0.8 + emit;
    if (gloss > 0.0) { vec3 hv = normalize(S - d); c0 += sunE() * pow(sat(dot(n, hv)), 90.0) * gloss * 0.55; }
    if (clouds > 0.0) c0 = mix(c0, vec3(0.9) * sunlit(n, 0.1) * 0.85, clouds * 0.92);
    if (type == 2.0) {                                       // city lights on the night side
        float dark = smoothstep(0.02, -0.16, dot(n, S)); float towns = pow(sat(fbm(q * 9.0, 6) * 1.6 + 0.2), 5.0) * step(0.03, cont);
        c0 += vec3(1.0, 0.68, 0.32) * towns * dark * 1.2 * (1.0 - clouds * 0.7);
    }
    float rim = 1.0 - sat(dot(n, -d));
    if (type == 3.0) c0 *= 1.0 - 0.45 * pow(rim, 3.0);
    c0 = mix(c0, airTone * sunlit(n, 0.3) * 0.9, airy * sat(pow(rim, 2.6) * 0.9 + 0.05));
    float cover = smoothstep(1.0, 1.0 - pixel * 2.0, edge);
    col = mix(col, c0, cover); solid = max(solid, cover);
    if (ringC.a > 0.0 && ringT < t.x) col = mix(col, ringC.rgb, ringC.a);
}

// The band of a ring world, seen by someone who stands on its inner face.
void ringWorld(vec3 d, inout vec3 col, inout float solid) {
    #if HAS_HALO
    vec3 along = direction(P_HALO_AZ, 0.0), axis = normalize(cross(along, vec3(0, 1, 0)));
    float lean = radians(P_HALO_LEAN); vec3 up = normalize(vec3(0, 1, 0) * cos(lean) + axis * sin(lean)); axis = normalize(cross(along, up));
    // Unit radius. The map stands on the inside of the hoop, a little off its middle line.
    vec3 centre = up * 0.9997 + axis * P_HALO_WIDTH * 0.05;
    vec3 ro = -centre; float y = dot(d, axis); vec3 d2 = d - axis * y, r2 = ro - axis * dot(ro, axis);
    float A = dot(d2, d2), B = dot(r2, d2), C = dot(r2, r2) - 1.0, disc = B * B - A * C;
    if (disc < 0.0) return;
    float t = (-B + sqrt(disc)) / A; vec3 h = ro + d * t; float x = dot(h, axis), half_ = P_HALO_WIDTH * 0.5;
    float px = 0.0012 * t + 1e-5, wall = half_ * 1.05;
    float cover = smoothstep(wall + px, wall - px, abs(x)) * smoothstep(0.004, 0.02, t);
    if (cover <= 0.0) return;
    vec3 n = -normalize(h - axis * x); float turn = atan(dot(h, along), dot(h, up)); vec2 s = vec2(turn, x);
    vec3 q = vec3(cos(turn), sin(turn), 0) * 9.0 + vec3(0, 0, x * 9.0) + shift().xyx;
    int oct = int(clamp(log2(0.11 / px), 3.0, 10.0));
    float cont = fbm(q + 0.8 * vec3(fbm(q, 4), 0, fbm(q + 7.0, 4)), oct), hill = ridged(q * 3.0, min(oct, 7));
    float edge = abs(x) / half_;
    cont += 0.2 * smoothstep(0.75, 1.0, edge);
    float land = smoothstep(0.0, 0.03, cont);
    vec3 ground = mix(lin(P_PLANTS) * 1.2, lin(P_SOIL) * 1.15, smoothstep(-0.15, 0.3, fbm(q * 2.0 + 5.0, 6)));
    ground = mix(ground, vec3(0.8, 0.85, 0.9), smoothstep(0.62, 0.8, hill + cont * 0.4)) * (0.55 + 0.75 * hill);
    vec3 alb = mix(mix(vec3(0.01, 0.045, 0.11), vec3(0.03, 0.17, 0.22), smoothstep(-0.1, 0.0, cont)), ground, land);
    vec3 cq = q * vec3(1.5, 1.5, 2.2) + 20.0; cq += vec3(fbm(cq, 4), fbm(cq + 3.0, 4), 0);
    float cloud = smoothstep(0.04, 0.45, fbm(cq, oct));
    alb = mix(alb, vec3(0.85), cloud * 0.9);
    // Metal walls with panel lines along both edges.
    float rimW = smoothstep(0.965, 0.975, edge);
    float panels = 0.55 + 0.45 * step(0.12, fract(turn * 180.0)) * step(0.12, fract(edge * 40.0));
    alb = mix(alb, vec3(0.42, 0.45, 0.5) * panels, rimW);
    vec3 S = sunDir(); float lit = smoothstep(-0.03, 0.22, dot(n, S));
    // The far side shades the near side when the light lies in the ring's plane.
    float Sy = dot(S, axis); vec3 h2 = h - axis * x; vec3 S2 = S - axis * Sy; float b = dot(h2, S2), a2 = dot(S2, S2);
    float ts = -2.0 * b / max(a2, 1e-4); float hx = x + Sy * ts; if (b < 0.0) lit *= smoothstep(half_ * 0.98, half_ * 1.12, abs(hx));
    vec3 c = alb * (sunE() / PI * 1.5 * lit + vec3(0.012, 0.018, 0.035) * SUN_E * 0.12);
    vec3 v = vec3(0.32, 0.56, 1.0); float graze = 1.0 - sat(dot(n, -d));
    c = mix(c, v * sunE() / PI * 0.5 * lit, (0.12 + 0.6 * pow(graze, 3.0)) * (1.0 - rimW));
    float dark = 1.0 - smoothstep(0.0, 0.08, lit); c += vec3(1.0, 0.7, 0.35) * dark * land * pow(sat(fbm(q * 6.0, 6) * 1.7 + 0.15), 5.0) * 1.0;
    c += vec3(0.5, 0.75, 1.0) * rimW * smoothstep(0.97, 1.0, fract(turn * 45.0)) * 1.1;
    col = mix(col, c, cover); solid = max(solid, cover);
    #endif
}

void rocks(vec3 d, inout vec3 col, inout float solid) {
    #if HAS_ASTEROIDS
    vec3 pole = normalize(vec3(sin(radians(P_ASTEROIDS_TILT)), cos(radians(P_ASTEROIDS_TILT)), 0.12)); mat3 f = frame(pole); vec3 g = d * f;
    float lat = asin(clamp(g.z, -1.0, 1.0)), lon = atan(g.y, g.x);
    // Fine dust and gravel between the rocks.
    float belt = exp(-pow(lat / 0.13, 2.0));
    vec3 S = sunDir(); float phase = 0.35 + 0.65 * pow(0.5 + 0.5 * dot(d, S), 2.0);
    col += lin(P_ROCK) * sunE() / PI * belt * P_ASTEROIDS * 0.05 * phase * (0.6 + 0.8 * fbm(vec3(g.xy * 7.0, g.z * 24.0), 5));
    for (int k = 4; k >= 0; k--) {                            // far to near
        float cell = 0.034 * pow(1.75, float(4 - k)), spread = 0.085 + 0.05 * float(4 - k);
        float count = max(8.0, floor(TAU / cell)); vec2 u = vec2(lon / TAU * count, lat / cell); ivec2 i = ivec2(floor(u));
        for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
            ivec2 c = i + ivec2(x, y); vec3 h = hash2(ivec2((c.x + int(count)) % int(count), c.y), 901 + k), h2 = hash2(c, 911 + k);
            float clat = (float(c.y) + 0.5 + (h.y - 0.5) * 0.7) * cell, clon = (float(c.x) + 0.5 + (h.x - 0.5) * 0.7) / count * TAU;
            if (h.z > P_ASTEROIDS * 0.85 * exp(-pow(clat / spread, 2.0))) continue;
            vec3 cd = f * vec3(cos(clat) * cos(clon), cos(clat) * sin(clon), sin(clat)); float rad = cell * (0.05 + 0.27 * pow(h2.x, 3.0));
            if (dot(cd, d) < 1.0 - rad * rad * 1.4) continue;
            // March a lumpy ball.
            vec3 ro = -cd / rad, squash = vec3(1.0, 0.72 + 0.4 * h2.y, 0.66 + 0.45 * h2.z); vec2 t; vec3 spin = h2 * 17.0;
            if (!sphere(ro, d, 1.32, t)) continue;
            float s = t.x; bool hit = false; vec3 p; int oct = rad > 0.012 ? 5 : 3;
            #define LUMP(p) (length((p) * squash) - 0.92 - 0.36 * fbm((p) * 1.25 + spin, oct) + 0.16 * smoothstep(0.35, 0.0, abs(vnoise((p) * 2.1 + spin * 2.0))))
            for (int j = 0; j < 26 && s < t.y; j++) { p = ro + d * s; float q = LUMP(p); if (q < 0.004) { hit = true; break; } s += q * 0.72; }
            if (!hit) continue;
            vec2 e = vec2(0.03, 0); float q0 = LUMP(p); vec3 n = normalize(vec3(LUMP(p + e.xyy), LUMP(p + e.yxy), LUMP(p + e.yyx)) - q0);
            vec3 alb = mix(lin(P_ROCK), lin(P_ROCK2), h.y) * (0.7 + 0.6 * h2.y);
            col = alb * (sunE() / PI * sat(dot(n, S)) + vec3(0.02, 0.025, 0.04) * SUN_E * 0.1) * (0.35 + 0.65 * sat(1.4 - float(k) * 0.12)); solid = 1.0;
        }
    }
    #endif
}

// Bends the ray round a black hole. Adds the disc and returns the direction the ray leaves in.
vec3 blackHole(vec3 d, inout vec3 front, inout float block) {
    #if HAS_HOLE
    vec3 c = direction(P_HOLE_AZ, P_HOLE_EL); float ang = radians(P_HOLE), D = 7.0 / tan(ang * 0.5);
    if (dot(d, c) < cos(min(ang * 2.6, 3.0))) return d;
    mat3 f = frame(c); vec3 pole = normalize(f[1] * 0.955 + f[0] * 0.22 - f[2] * 0.17);
    vec3 p = -c * D, v = d; vec2 t; if (!sphere(p, v, 26.0, t)) return d;
    p += v * max(t.x, 0.0); vec3 hv = cross(p, v); float h2 = dot(hv, hv); vec3 col = vec3(0); float a = 0.0; vec3 hot = lin(P_HOLE_TINT);
    mat3 pl = frame(pole); float jit = 0.0;
    for (int i = 0; i < 420; i++) {
        float r2 = dot(p, p), r = sqrt(r2);
        if (r < 1.0) { a = 1.0; break; }
        if (r > 27.0) break;
        float dt = clamp(r * 0.055, 0.02, 0.6); float y0 = dot(p, pole);
        vec3 np = p + v * dt; v = normalize(v - 1.5 * h2 * np / pow(dot(np, np), 2.5) * dt);
        float y1 = dot(np, pole);
        // Thin disc: test where the ray crosses the plane, and add some thickness near it.
        if (y0 * y1 < 0.0) {
            vec3 x = mix(p, np, y0 / (y0 - y1)); float rr = length(x);
            if (rr > 2.6 && rr < 11.0) {
                vec3 l = x * pl; float an = atan(l.y, l.x), spin = 6.5 * pow(rr, -0.5) * 3.0;
                vec2 u = vec2(cos(an + spin), sin(an + spin)) * 3.2; float n = fbm(vec3(u, rr * 2.6), 6), streak = fbm(vec3(u * 0.45, rr * 7.5), 5);
                float dens = smoothstep(2.6, 3.3, rr) * smoothstep(11.0, 5.0, rr) * sat(0.52 + n * 0.95 + streak * 0.75);
                vec3 dir = normalize(cross(pole, x)); float beta = 0.55 / sqrt(rr / 3.0), dop = 1.0 / (1.0 + beta * dot(dir, v)); dop = pow(dop, 3.0);
                float heat = pow(3.0 / rr, 1.6); vec3 tone = mix(hot * hot, mix(hot, vec3(1), 0.6), sat(heat * dop * 0.75));
                float al = sat(dens * 0.92); col += (1.0 - a) * al * tone * (heat * dop * 6.5); a += (1.0 - a) * al;
            }
        }
        float haze = exp(-abs(y1) * 5.0) * smoothstep(2.4, 3.4, length(np)) * smoothstep(12.0, 4.0, length(np)); col += (1.0 - a) * hot * haze * dt * 0.10;
        p = np; if (a > 0.995) break;
    }
    front += col; block = max(block, a); return v;
    #else
    return d;
    #endif
}

vec3 space(vec3 d, out float solid) {
    vec3 front = vec3(0), col = vec3(0); float block = 0.0; solid = 0.0;
    vec3 b = blackHole(d, front, block);
    nebula(b, col, solid); milkyWay(b, col, solid); galaxy(b, col, solid);
    #if HAS_PLANETS
    for (int i = 3; i > 0; i--) {                             // one call, so the driver compiles the planet once
        bool one = i == 1, two = i == 2;
        #define PICK(x) (one ? P_P1_##x : two ? P_P2_##x : P_P3_##x)
        planet(b, PICK(TYPE), PICK(SIZE), PICK(AZ), PICK(EL), PICK(A), PICK(B), PICK(RING), PICK(TILT), float(i) + P_SEED * 0.61, col, solid);
    }
    #endif
    col = col * (1.0 - block) + front; solid = max(solid, block);
    rocks(d, col, solid); ringWorld(d, col, solid);
    return col;
}
