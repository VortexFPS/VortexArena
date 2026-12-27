// The shelter map (SkyExposure.cs): the height of the open ground, or of the roof, for each place.
uniform sampler2D top_map : filter_nearest, repeat_disable;   // its mipmaps hold the highest point of each block
uniform sampler2D low_map : filter_linear, repeat_disable;    // high where water collects; below 0.25 it is open water, slime or lava
uniform sampler2D gap_map : filter_nearest, repeat_disable;   // the lower side of the roof, and the floor or sill below it
uniform vec4 map_rect = vec4(0.0, 0.0, 8.0, 0.0);   // lowest x and y, units per texel, 1 when there is a map

vec2 map_at(vec3 world) { return (vec2(world.x, -world.z) - map_rect.xy) / map_rect.z; }
float top_at(vec3 world) {
    if (map_rect.w < 0.5) return -65536.0;
    ivec2 c = ivec2(floor(map_at(world))), size = textureSize(top_map, 0);
    if (c.x < 0 || c.y < 0 || c.x >= size.x || c.y >= size.y) return -65536.0;
    return texelFetch(top_map, c, 0).r;
}

float peak_at(vec2 at, int level) {
    ivec2 c = ivec2(floor(at)), size = textureSize(top_map, 0);
    if (c.x < 0 || c.y < 0 || c.x >= size.x || c.y >= size.y) return -65536.0;
    return texelFetch(top_map, min(c >> level, textureSize(top_map, level) - 1), level).r;
}

// How much of the slanted rain arrives at a point: its path is followed back towards the wind. The same as
// SkyExposure.RainReach, which says more about it. "slant" is the sideways motion in x and z for each unit fallen.
float rain_reach(vec3 p, vec2 slant, int steps, float bias) {
    if (map_rect.w < 0.5) return 1.0;
    float slope = length(slant), cell = map_rect.z;
    ivec2 own = ivec2(floor(map_at(p))), size = textureSize(top_map, 0);
    bool covered = top_at(p) > p.y + bias;
    // Close under a thin roof the slack would reach through it.
    if (!covered && own.x >= 0 && own.y >= 0 && own.x < size.x && own.y < size.y) covered = p.y < texelFetch(gap_map, own, 0).r;
    if (slope < 0.04) return covered ? 0.0 : 1.0;
    vec2 from = map_at(p), upwind = vec2(slant.x, -slant.y) / (-slope * cell);
    float lift = 1.0 / slope, reach = 1.0, start = 0.0;
    if (covered) {
        float stride = max(cell, 10.0);
        bool outside = false;
        for (int i = 0; i <= steps; i++) {
            start = stride * float(i);
            ivec2 c = ivec2(floor(from + upwind * start));
            float y = p.y + start * lift;
            if (c.x < 0 || c.y < 0 || c.x >= size.x || c.y >= size.y) { outside = true; break; }
            vec2 gap = texelFetch(gap_map, c, 0).rg;
            // Only open ground may stand a little higher. The same slack on a thin roof would let the rain through.
            if (texelFetch(top_map, c, 0).r <= y + (gap.x > -50000.0 ? 0.0 : bias)) { outside = true; break; }
            reach = min(reach, smoothstep(0.0, 6.0, gap.x - y));
            if (reach < 0.01 || y < gap.y - bias) break;
        }
        if (!outside) return 0.0;
        reach *= 1.0 - smoothstep(0.4, 1.0, start / (stride * float(steps)));
    }
    float before = start, along = 8.0, ratio = pow(640.0 / 8.0, 1.0 / float(steps - 1));
    int last = int(log2(float(max(size.x, size.y))));
    float highest = texelFetch(top_map, ivec2(0), last).r;
    for (int i = 0; i < steps; i++) {
        float d = start + along, part = (d - before) * 0.25, base = p.y + bias;
        if (base + before * lift > highest) break;
        // The blocks at both ends are as long as the step, so they miss nothing. Where they find something, short steps
        // say where it is.
        int level = clamp(int(ceil(log2(max(part * 4.0 / cell, 1.0)))), 0, last);
        vec2 next = from + upwind * d;
        bool leaves = next.x < 0.0 || next.y < 0.0 || next.x >= float(size.x) || next.y >= float(size.y);
        if (leaves || max(peak_at(next, level), peak_at(from + upwind * before, level)) > base + before * lift) {
            float over = -65536.0;
            for (int k = 0; k <= 4; k++) {
                float e = before + part * float(k);
                over = max(over, peak_at(from + upwind * e, max(level - 2, 0)) - base - e * lift);
            }
            reach = min(reach, 1.0 - smoothstep(0.0, 3.0 + 0.15 * d * lift, over));
            if (reach < 0.01) return 0.0;
        }
        if (leaves) break;
        before = d;
        along *= ratio;
    }
    return reach;
}
