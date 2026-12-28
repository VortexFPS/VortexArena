// Scattering along a ray. Needs airTable.
vec3 lightThrough(float h, float mu) {
    if (P_AIR + P_HAZE <= 0.0) return vec3(mu > -0.05 ? 1.0 : 0.0);
    float x = sign(mu) * sqrt(abs(mu)) * 0.5 + 0.5;
    vec2 size = vec2(textureSize(airTable, 0));
    vec2 uv = vec2(x, sqrt(sat(h / AIR_TOP)));
    return textureLod(airTable, (uv * (size - 1.0) + 0.5) / size, 0.0).rgb;
}
float phaseR(float c) { return 0.0596831 * (1.0 + c * c); }
float phaseM(float c, float g) {
    float g2 = g * g; return 0.1193662 * (1.0 - g2) * (1.0 + c * c) / ((2.0 + g2) * pow(1.0 + g2 - 2.0 * g * c, 1.5));
}
float phaseHG(float c, float g) { float g2 = g * g; return 0.0795775 * (1.0 - g2) / pow(1.0 + g2 - 2.0 * g * c, 1.5); }

// Light that reaches the eye from the air between it and tmax (metres), and how much shows through.
vec3 air(vec3 ro, vec3 rd, float tmax, int steps, out vec3 through) {
    through = vec3(1);
    if (P_AIR + P_HAZE <= 0.0) return vec3(0);
    float eye = max(altitude(ro), 1.0); vec2 t;
    if (shell(eye, rd.y, 0.0, t) && t.x > 0.0) tmax = min(tmax, t.x);
    shell(eye, rd.y, AIR_TOP, t); tmax = min(tmax, t.y);
    vec3 S = sunDir(), S2 = sun2Dir(), total = vec3(0);
    float c1 = dot(rd, S), c2 = dot(rd, S2);
    vec3 bR = betaR(), bM = betaM();
    float g = 0.76;
    vec3 E1 = sunE(), E2 = sun2E();
    vec3 glow = lin(P_GLOW_TINT) * P_GLOW * 0.35;
    float prev = 0.0;
    for (int i = 0; i < steps; i++) {
        float s = float(i + 1) / float(steps), at = tmax * s * s, dt = at - prev, mid = 0.5 * (at + prev); prev = at;
        vec3 p = ro + rd * mid; float h = altitude(p);
        vec3 upAt = normalize(p + vec3(0, EARTH, 0));
        vec3 d = density(h), ext = extinction(d), step1 = exp(-ext * dt);
        vec3 scatR = bR * d.x, scatM = bM * d.y;
        vec3 L1 = E1 * lightThrough(h, dot(upAt, S));
        vec3 light = L1 * (scatR * phaseR(c1) + scatM * phaseM(c1, g));
        // Light that has scattered more than once has no direction left and reaches a little past the terminator.
        vec3 many = E1 * lightThrough(h * 0.5 + 6000.0, dot(upAt, S) * 0.9 + 0.09) * 0.045;
        #if HAS_SUN2
        light += E2 * lightThrough(h, dot(upAt, S2)) * (scatR * phaseR(c2) + scatM * phaseM(c2, g));
        many += E2 * lightThrough(h * 0.5 + 6000.0, dot(upAt, S2) * 0.9 + 0.09) * 0.045;
        #endif
        light += (scatR + scatM) * (many + glow);
        total += through * light * (1.0 - step1) / max(ext, 1e-12);
        through *= step1;
    }
    return total;
}
