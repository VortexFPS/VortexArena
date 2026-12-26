// The shelter map (SkyExposure.cs): the height of the open ground, or of the roof, for each place.
uniform sampler2D top_map : filter_nearest, repeat_disable;
uniform sampler2D low_map : filter_linear, repeat_disable;
uniform vec4 map_rect = vec4(0.0, 0.0, 8.0, 0.0);   // lowest x and y, units per texel, 1 when there is a map

vec2 map_at(vec3 world) { return (vec2(world.x, -world.z) - map_rect.xy) / map_rect.z; }
float top_at(vec3 world) {
    if (map_rect.w < 0.5) return -65536.0;
    ivec2 c = ivec2(floor(map_at(world))), size = textureSize(top_map, 0);
    if (c.x < 0 || c.y < 0 || c.x >= size.x || c.y >= size.y) return -65536.0;
    return texelFetch(top_map, c, 0).r;
}
