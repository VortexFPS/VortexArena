// Trees are independent objects. The texture is a spatial index, not a height field.
// Each 12 m square holds up to four positions with independent, full-square offsets.
// A crown fits in half a square, so a ray only needs the four cells around each point.
#if HAS_FOREST
const float PLOT = 12.0;
const int SLOTS = 4;
#if defined(PASS_FOREST)
layout(set = 1, binding = 0, rgba32f) uniform writeonly image2D outTrees;
void main() {
    ivec2 id = ivec2(gl_GlobalInvocationID.xy) + pc.area.xy;
    if (any(greaterThanEqual(id, pc.area.zw))) return;
    ivec2 cell = ivec2(id.x / SLOTS, id.y) - pc.area.w / 2;
    vec3 r = hash2(id, int(P_SEED) + 1800), traits = hash2(id, int(P_SEED) + 1827);
    vec2 p = (vec2(cell) + r.xy) * PLOT;
    float distance_ = length(p);
    vec2 uv = toMap(p);
    vec4 stand = textureLod(kindMap, uv, 0.0);
    float h = mapHeight(uv);
    float nearMap = smoothstep(22.0, 55.0, distance_);
    float far = 1.0 - smoothstep(1960.0, 2900.0, distance_);
    // Size and spacing change together over a grove. Juveniles also grow in the
    // gaps between older trees. Keep individual trees at the fringes of clearings.
    float age = sat(0.51 + 1.35 * fbm(p / 87.0 + shift(), 3, 1832));
    float occupancy = stand.g * nearMap * (0.92 - age * 0.28) * far;
    #if HAS_ISLAND
    // Keep the exposed beach clear and let the first trees follow the dunes.
    occupancy *= smoothstep(2.8, 9.0, h - P_SEA);
    #endif
    vec4 tree = vec4(0);
    if (r.z < occupancy && h > P_SEA + 0.8 && stand.b < 0.01) {
        float species;
        #if HAS_ISLAND
        float coast = 1.0 - smoothstep(8.0, 75.0, h - P_SEA);
        species = traits.x < stand.a ? (traits.z < 0.85 - 0.52 * coast ? 4.0 : 5.0) : 3.0;
        #else
        bool broad = traits.x < stand.a * 0.82;
        species = broad ? (traits.z < 0.55 ? 3.0 : 4.0) :
            (traits.z < 0.43 ? 0.0 : traits.z < 0.81 ? 1.0 : 2.0);
        #endif
        float mature = (species < 2.0 ? 31.0 : species < 4.0 ? 25.0 : 22.0);
        float tall = mature * (0.27 + 0.53 * sqrt(traits.y) + 0.31 * age);
        tall *= (0.70 + 0.30 * smoothstep(0.0, 0.44, stand.g)) * (0.65 + 0.35 * far);
        float merged = smoothstep(0.04, 0.75, stand.g) * smoothstep(1650.0, 2850.0, distance_);
        tree = vec4(p.x, h - dot(p, p) * CURVE - 0.3 - 13.0 * merged, p.y, species * 64.0 + tall);
    }
    imageStore(outTrees, id, tree);
}
#endif

#if defined(PASS_SCENE)
layout(set = 1, binding = 5) uniform sampler2D treeMap;
ivec2 plots(vec2 p) {
    return ivec2(floor(p / PLOT - 0.5)) + textureSize(treeMap, 0).y / 2;
}
vec4 treeAt(ivec2 plots_, int slot) {
    return texelFetch(treeMap, ivec2(plots_.x * SLOTS + slot % (2 * SLOTS), plots_.y + slot / (2 * SLOTS)), 0);
}

float crownRadius(float species, float h) {
    float aspect = species < 1.0 ? 0.174 : species < 2.0 ? 0.226 :
                   species < 3.0 ? 0.248 : species < 4.0 ? 0.215 : 0.36;
    return min(5.65, h * aspect);
}

// Soft shadows from adjacent crowns. Trace simplified envelopes along the sun
// direction, including trees behind the camera and on the other side of a face.
float treeShadow(vec3 p, vec3 S, float bias) {
    if (S.y <= 0.0 || length(p.xz) > 2940.0) return 1.0;
    float light = 1.0;
    for (float d = bias; d < 58.0; d += 3.0) {
        vec3 q = p + S * d;
        if (q.y > 42.0 + groundAt(q.xz)) break;
        ivec2 base = plots(q.xz);
        for (int i = 0; i < 4 * SLOTS; i++) {
            vec4 tree = treeAt(base, i);
            if (tree.w == 0.0) continue;
            float h = mod(tree.w, 64.0), y = (q.y - tree.y) / h;
            // Test the continuous trunk segment as well, even when a step
            // lands on either side. Contact and cast shadow meet at the root.
            float along = clamp(dot(tree.xz - q.xz, S.xz) / max(0.0001, dot(S.xz, S.xz)), -1.5, 1.5);
            float yStem = y + along * S.y / h;
            if (yStem >= 0.0 && yStem < 0.75 && d + along >= 0.0) {
                float stem = length(q.xz + S.xz * along - tree.xz);
                float penumbra = 0.08 + d * 0.02;
                light = min(light, smoothstep(-penumbra, penumbra, stem - h * (0.017 - 0.008 * yStem)));
            }
            if (y < 0.12 || y >= 1.0) continue;
            float species = floor(tree.w / 64.0);
            float w = species == 5.0 ? 1.0 - smoothstep(0.06, 0.19, abs(y - 0.85))
                : species < 2.0 ? min((1.0 - y) * 1.44, (y - 0.12) * 6.0)
                : sqrt(max(0.0, 1.0 - pow(abs(y - 0.70) / 0.30, 2.0)));
            float gap = length(q.xz - tree.xz) - crownRadius(species, h) * w * 0.86;
            light = min(light, smoothstep(-1.1, 0.36 + 0.012 * d, gap));
        }
        if (light < 0.02) break;
    }
    return mix(0.105, 1.0, light);
}

struct BranchHit {
    float t;
    vec3 normal;
    float level;
    float species;
    vec3 tint;
    float openness;
};

// Ray / ellipsoid in world space. Split a crown into asymmetric, overlapping
// branch fans, then break their outlines up at the tips. The inner parts stay
// solid even when an outer twig misses the ray.
void treeHit(vec3 ro, vec3 rd, vec4 tree, inout BranchHit hit) {
    vec3 v = ro - tree.xyz;
    float h = mod(tree.w, 64.0), species = floor(tree.w / 64.0);
    float rad = crownRadius(species, h);
    float flat2 = max(dot(rd.xz, rd.xz), 1e-8);
    float centre = -dot(v.xz, rd.xz) / flat2;
    vec2 offset = v.xz + rd.xz * centre;
    float r2 = rad * rad - dot(offset, offset);
    if (r2 < 0.0) return;
    float range_ = sqrt(r2 / flat2);
    float y = v.y + rd.y * centre, span = abs(rd.y) * range_;
    if (centre - range_ >= hit.t || centre + range_ < 0.0 || y - span > h || y + span < 0.0) return;

    ivec2 id = ivec2(floor(tree.xz * 27.0));
    vec3 seed = hash2(id, 1840);
    float bark = h * (0.016 - 0.008 * sat(y / h));
    if (dot(offset, offset) < bark * bark && y > 0.0 && y < 0.84 * h && centre < hit.t) {
        hit = BranchHit(centre, normalize(vec3(offset.x, 0.015, offset.y) - 0.08 * rd), y / h, 6.0, seed, 0.52);
    }

    bool spire = species < 2.0, palm = species == 5.0;
    int count = spire ? 9 + int(6.0 * seed.x) : 8 + int(5.0 * seed.x);
    // Spruce grows to the ground. Fir has a higher skirt. Pines have a bare
    // lower trunk with spreading, flattish boughs. Broadleaves carry much more volume.
    float skirt = (species < 1.0 ? 0.09 : species < 2.0 ? 0.18 : species < 3.0 ? 0.46 :
                   species < 4.0 ? 0.24 : species < 5.0 ? 0.32 : 0.54) + 0.13 * seed.z;
    float lean = (seed.y - 0.5) * 0.36;
    for (int k = 0; k < count; k++) {
        vec3 rnd = hash2(id, 1860 + k);
        float u = (float(k) + 0.18 + 0.62 * rnd.x) / float(count);
        float f = mix(skirt, 1.0, u);
        float angle = float(k) * 2.399963 + seed.z * TAU + rnd.y * 1.6;
        vec2 axis = vec2(cos(angle), sin(angle));
        float envelope = spire ? pow(1.0 - u, 0.70) * (0.82 + 0.18 * sin(u * PI))
                              : sqrt(4.0 * u * (1.0 - u));
        float reach = rad * envelope * (0.72 + 0.25 * rnd.z);
        float radius = spire ? reach * 0.89 : rad * (0.40 + 0.21 * rnd.x);
        float depth = spire ? h * (0.036 + 0.032 * (1.0 - u)) :
            h * (species == 2.0 || species == 5.0 ? 0.118 : species == 3.0 ? 0.17 : 0.141);
        depth = min(depth, h * (1.0 - f + 0.012));
        vec2 lateral = axis * (spire ? 0.15 * reach : min(reach * 0.59, rad - radius));
        lateral += vec2(lean, 0.08 * (seed.x - 0.5)) * rad * f * f;
        if (palm) {
            // Individual fronds radiate from the upper end of the trunk.
            f = 0.83 + 0.095 * u;
            radius = rad * (0.38 + 0.13 * rnd.z);
            depth = 0.036 * h;
            lateral = axis * (radius * 0.91);
        }
        vec3 a = v - vec3(lateral.x, h * f, lateral.y);
        // A few long, tipped boughs project below each tier.
        float width = max(0.08, radius);
        if (spire) {
            float droop = 0.28 * dot(a.xz, axis);
            a.y += droop;
        }
        vec3 inv = 1.0 / vec3(width, depth, width * (0.76 + 0.23 * rnd.y));
        vec3 branchRay = rd;
        if (spire) branchRay.y += 0.28 * dot(rd.xz, axis);
        if (palm) {
            vec2 side = vec2(-axis.y, axis.x);
            a.xz = vec2(dot(a.xz, axis), dot(a.xz, side));
            branchRay.xz = vec2(dot(rd.xz, axis), dot(rd.xz, side));
            float bend = 0.53 - 0.94 * u;
            a.y += bend * a.x;
            branchRay.y += bend * branchRay.x;
            inv.z = 3.9 / width;
        }
        vec3 ray = branchRay * inv, origin = a * inv;
        float invLen = 1.0 / dot(ray, ray), mid = -dot(origin, ray) * invLen;
        vec3 closest = origin + mid * ray;
        float d2 = dot(closest, closest);
        if (d2 >= 1.0 || mid - max(depth, width) >= hit.t) continue;
        vec3 shell_ = closest - ray * sqrt((1.0 - d2) * invLen);
        vec3 branch = shell_ * vec3(4.5, 2.3, 4.5) + rnd * 33.0;
        float clump = vnoise(branch) + 0.47 * vnoise(branch * 2.17);
        float fringe = clamp(0.84 + 0.47 * clump, 0.32, 1.0);
        if (d2 >= fringe) continue;
        float t = mid - sqrt((fringe - d2) * invLen);
        if (t <= 0.0 || t >= hit.t) continue;
        vec3 n = normalize((origin + t * ray) * inv);
        if (palm) {
            mat2 turn = mat2(axis, vec2(-axis.y, axis.x));
            n.xz = turn * n.xz;
            shell_.xz = turn * shell_.xz;
        }
        vec3 fan = normalize(vec3(shell_.x, 0.45 + 0.32 * clump, shell_.z));
        n = normalize(n * 0.46 + fan + 0.30 * (rnd - 0.5));
        hit = BranchHit(t, n, f, species, seed, clamp(0.80 + 0.46 * clump + 0.13 * rnd.z, 0.36, 1.15));
    }
}

vec3 shadeTree(BranchHit hit, vec3 p, vec3 rd) {
    float i = hit.species, y = hit.level;
    vec3 hue = i < 1.0 ? vec3(0.61, 0.85, 1.17) : i < 2.0 ? vec3(0.76, 0.95, 0.88) :
               i < 3.0 ? vec3(0.88, 0.85, 0.66) : i < 4.0 ? vec3(1.36, 1.32, 0.79) :
               i < 5.0 ? vec3(1.04, 1.09, 0.68) : vec3(0.87, 1.15, 0.82);
    vec3 leaf = leafy() * hue * mix(vec3(0.78, 0.89, 1.12), vec3(1.26, 1.10, 0.76), hit.tint.z);
    leaf *= (0.82 + 0.32 * hit.tint.x) * (0.83 + 0.55 * y);
    if (i == 6.0) leaf = lin(P_SOIL) * 0.62;
    vec3 S = sunDir(), n = hit.normal;
    float beam = landShadow(p, S) * cloudShadow(p, S);
    if (beam > 0.01) beam *= treeShadow(p, S, 3.7);
    vec3 sun = sunE() * lightThrough(altitude(p), S.y) / PI;
    float wrap = sat(0.30 + 0.68 * dot(n, S)) + 0.19 * pow(sat(dot(rd, S)), 4.0);
    vec3 indirect = mix(ambient(n), E[0].rgb, 0.42) * (0.92 + 1.08 * y);
    // Light scattered through the top of the stand fills the shaded side.
    vec3 through = 0.085 * sat(S.y) * sun * (0.25 + y);
    vec3 lit = leaf * (indirect + through + sun * beam * wrap) * hit.openness;
    // Let distant trees converge on the average light of the stand. This also
    // suppresses bright single-texel branch tips on backlit hillsides.
    float distant = smoothstep(1200.0, 2850.0, length(p.xz));
    vec3 canopy = leafy() * vec3(0.61, 0.75, 0.81) * (E[0].rgb + sun * sat(S.y) * beam);
    return mix(lit, canopy, 0.67 * distant);
}

// March above the terrain in long steps, then walk the half-cell-offset grid at
// crown height. Every position in a visited square can only see four root cells.
bool traceForest(vec3 ro, vec3 rd, inout float far, inout vec3 col) {
    float flat_ = length(rd.xz);
    if (flat_ < 1e-5) return false;
    float end = min(2906.0 / flat_, far > 0.0 ? far : 1e9);
    float t = 15.0 / flat_;
    vec2 inv = 1.0 / max(abs(rd.xz), vec2(1e-7));
    BranchHit hit;
    hit.t = end;
    for (int k = 0; k < 420 && t < hit.t; k++) {
        vec3 p = ro + t * rd;
        if (p.y > P_SNOWLINE + 115.0 && rd.y >= 0.0) break;
        float gap = altitude(p) - groundAt(p.xz);
        if (gap > 52.0) { t += (gap - 38.0) * 0.23; continue; }
        ivec2 base = plots(p.xz);
        for (int i = 0; i < 4 * SLOTS; i++) {
            vec4 tree = treeAt(base, i);
            if (tree.w != 0.0) treeHit(ro, rd, tree, hit);
        }
        vec2 f = fract(p.xz / PLOT - 0.5);
        vec2 next = mix(f, 1.0 - f, greaterThan(rd.xz, vec2(0))) * PLOT * inv;
        t += min(next.x, next.y) + 0.001;
    }
    if (hit.t >= end) return false;
    far = hit.t;
    col = shadeTree(hit, ro + rd * far, rd);
    return true;
}
#endif
#endif
