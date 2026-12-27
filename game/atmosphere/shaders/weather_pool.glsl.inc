// Where puddles lie and how high they stand. WeatherGround.cs has the same formulas.
uniform vec4 tide = vec4(0.0);        // angles of the slow and the quick swing, rise of all puddles, size of the swing

struct Water {
    float depth;    // height over the ground in the unit of the noise; a floor is under clear water from 0.05
    float damp;     // the soaked ground around it
    float big;
    vec4 fine;
    vec4 mote;
};

// "low" is the shelter map's idea of where water collects. "foot" is the size of a pixel on the ground.
Water water_at(vec2 at, float low, float puddles, float foot) {
    Water w;
    #define WATER_LOD(tile) max(log2(foot * 256.0 / (tile)), 0.0)
    vec4 wide = textureLod(noise, at / 1250.0, WATER_LOD(1250.0));
    w.big = wide.r;
    w.fine = textureLod(noise, at / 250.0, WATER_LOD(250.0));
    // Bends the shores. The finer noise would tear them to shreds.
    vec2 warp = (wide.rg - 0.5) * 90.0, q = at + warp * 0.4;
    float basin = textureLod(noise, (at + warp) / 620.0 + 0.31, WATER_LOD(620.0)).r;
    w.mote = textureLod(noise, vec2(0.8 * q.x - 0.6 * q.y, 0.6 * q.x + 0.8 * q.y) / 83.0, WATER_LOD(83.0));
    float fill = w.big * 0.31 + basin * 0.48 + w.fine.r * 0.08 + w.fine.g * 0.03 + w.mote.r * 0.04 + w.mote.g * 0.02 + (w.fine.a - 0.5) * 0.006 + low;
    float phase = (w.big + basin) * 9.0;
    float swing = tide.z + tide.w * (0.6 * sin(tide.x + phase) + 0.4 * sin(tide.y + phase * 1.7));
    w.depth = fill + swing - (0.80 - puddles * 0.46);
    w.damp = smoothstep(-mix(0.045, 0.14, w.mote.r), 0.0, w.depth);
    return w;
}

float low_at(vec3 world) {
    return map_rect.w > 0.5 ? clamp((texture(low_map, map_at(world) / vec2(textureSize(low_map, 0))).r - 0.5) * 0.55, -0.12, 0.20) : 0.0;
}
