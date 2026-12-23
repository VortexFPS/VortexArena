shader_type spatial;
render_mode cull_disabled, diffuse_burley, specular_schlick_ggx;

// Study material only. World-space grain stays aligned across triangulation,
// material swatches and the two landing joins. COLOR.a is an emission mask.
varying vec3 pos;
uniform bool tour = false;

float hash31(vec3 p) {
    p = fract(p * vec3(0.1031, 0.11369, 0.13787));
    p += dot(p, p.yzx + 19.19);
    return fract((p.x + p.y) * p.z);
}

float grain(vec3 p) {
    vec3 a = floor(p);
    vec3 t = fract(p);
    t = t*t*(3.0-2.0*t);
    vec3 x = vec3(1.0,0.0,0.0);
    vec3 y = vec3(0.0,1.0,0.0);
    vec3 z = vec3(0.0,0.0,1.0);
    vec4 low = vec4(hash31(a), hash31(a+x), hash31(a+y), hash31(a+x+y));
    vec4 high = vec4(hash31(a+z), hash31(a+x+z), hash31(a+y+z), hash31(a+x+y+z));
    vec4 h = mix(low, high, t.z);
    vec2 u = mix(h.xz, h.yw, t.x);
    return mix(u.x, u.y, t.y) - 0.5;
}

void vertex() {
    pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    if (tour) { pos /= 32.0; }
}

void fragment() {
    vec3 n = normalize(NORMAL);
    if (dot(n, VIEW) < 0.0) { n = -n; }
    vec3 pigment = COLOR.rgb;
    float bronze = smoothstep(0.10, 0.32, pigment.r - pigment.b);
    float footprint = max(length(dFdx(pos)), length(dFdy(pos)));
    float mottling = grain(pos * 1.4) * 0.14 + grain(pos * 6.0) * 0.11;
    float flecks = grain(pos * 36.0) * (1.0 - smoothstep(0.01, 0.04, footprint));
    float height = mottling + flecks * 0.13;
    vec3 tint = OUTPUT_IS_SRGB ? pigment : pow(pigment, vec3(2.2));
    ALBEDO = tint * (1.0 + height * (1.0 - bronze * 0.5));
    ROUGHNESS = clamp(mix(0.78, 0.43, bronze) + height * 0.35, 0.27, 0.94);
    METALLIC = bronze * 0.47;
    // Slope of the surface detail in view space. Clamp across depth breaks.
    vec3 r1 = cross(dFdy(VERTEX), n);
    vec3 r2 = cross(n, dFdx(VERTEX));
    float det = dot(dFdx(VERTEX), r1);
    vec3 gradient = (dFdx(height) * r1 + dFdy(height) * r2) / max(abs(det), 1e-8);
    NORMAL = normalize(n - sign(det) * clamp(gradient * (tour ? 0.128 : 0.004), vec3(-0.13), vec3(0.13)));
    EMISSION = tint * COLOR.a * 3.4;
    if (tour) {
        // The game expects baked lighting on the level. This replacement skin
        // has no lightmap UVs. Supply a directional sky and floor bounce on
        // the skin alone, including in rooms shielded from the key light.
        vec3 up = normalize(mat3(INV_VIEW_MATRIX) * NORMAL);
        float wrap = 0.5 + 0.5 * dot(up, normalize(vec3(0.7, 1.0, 0.42)));
        vec3 fill = mix(vec3(0.54, 0.52, 0.50), vec3(0.94, 0.96, 0.99), wrap);
        float grazing = pow(1.0 - clamp(dot(NORMAL, VIEW), 0.0, 1.0), 4.0);
        fill += vec3(0.16, 0.13, 0.09) * grazing * bronze;
        EMISSION = ALBEDO * (OUTPUT_IS_SRGB ? fill : pow(fill, vec3(2.2))) +
            tint * COLOR.a * (OUTPUT_IS_SRGB ? 0.65 : 1.85);
        // Lift the indoor midtones in the compatibility renderer. Keep the
        // linear path separate so the normal output transform runs once.
        if (OUTPUT_IS_SRGB) { EMISSION = sqrt(max(EMISSION, vec3(0.0))); }
    }
}
