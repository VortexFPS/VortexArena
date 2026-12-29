namespace VortexArena.Engine.Rendering;

/// <summary>
/// The shader programs of the marks on the world and of the gibs, as text. They are here and not beside the
/// nodes that use them so the tests can read them: what makes a mark sit correctly in fog is a property of the
/// text (which blend, which fog), and nothing else would notice it being edited away.
/// </summary>
public static class GoreShaders
{
    /// <summary>The scene's baked light at a point, on the scale the skins use (PlayerSkinShader lobe 1).</summary>
    private const string GridLight = """
        global uniform sampler3D lightgrid_tex : filter_linear, repeat_disable;
        global uniform mat4 lightgrid_matrix;
        global uniform vec4 lightgrid_params;
        global uniform float world_lightmap_scale;
        global uniform float dp_framebuffer;

        // rgb of `lit` is the light a surface facing `n` gets; `dir` points at the light.
        void gore_light(vec3 world, vec3 n, out vec3 lit, out vec3 dir) {
            lit = vec3(0.65);
            dir = vec3(0.0, 1.0, 0.0);
            if (lightgrid_params.w > 0.5) {
                vec3 tc = (lightgrid_matrix * vec4(world, 1.0)).xyz;
                vec3 at = vec3(tc.xy, clamp(tc.z, lightgrid_params.x, lightgrid_params.y));
                vec3 amb = textureLod(lightgrid_tex, at, 0.0).rgb * lightgrid_params.z;
                vec3 dif = textureLod(lightgrid_tex, at + vec3(0.0, 0.0, 0.3333333), 0.0).rgb * lightgrid_params.z;
                vec3 q = textureLod(lightgrid_tex, at + vec3(0.0, 0.0, 0.6666667), 0.0).rgb * 2.0 - 1.0;
                vec3 d = vec3(q.x, q.z, -q.y);
                if (dot(d, d) > 1e-6) dir = normalize(d);
                lit = (amb + dif * max(dot(n, dir), 0.0)) * world_lightmap_scale;
            }
            lit = min(lit, vec3(1.6));
        }

        // The arithmetic here is on display values, as the rest of the scene's. The buffer may hold either.
        vec3 gore_out(vec3 shown) {
            return dp_framebuffer > 0.5 ? shown : pow(max(shown, vec3(0.0)), vec3(2.2));
        }

        // Tilt `n` by the slope of a height field given at every pixel, without a tangent frame.
        vec3 gore_bump(vec3 n, vec3 world, float height) {
            vec3 px = dFdx(world), py = dFdy(world);
            vec3 r1 = cross(py, n), r2 = cross(n, px);
            float det = dot(px, r1);
            vec3 g = sign(det) * (dFdx(height) * r1 + dFdy(height) * r2);
            vec3 b = abs(det) * n - g;
            return dot(b, b) > 1e-12 ? normalize(b) : n;
        }

        """;

    /// <summary>
    /// The marks on walls and floors, one clipped triangle per instance (DecalSplats packs them).
    ///
    /// <para><b>Fog.</b> DarkPlaces' own blend multiplies what is already in the frame. Here the wall in the
    /// frame has had its fog added, so multiplying darkens the fog too: a far mark stays a black shape hanging
    /// in white fog. This shader lays its own colour over the wall instead and lets the engine fog that colour
    /// with the same fog as the wall's: <c>a·fog(mark) + (1-a)·fog(wall) = fog(a·mark + (1-a)·wall)</c>. It is
    /// the picture of a stained wall seen through the fog, for every kind of fog the engine has. That needs
    /// both <c>blend_mix</c> and no <c>fog_disabled</c>, and no second fog term of its own.</para>
    ///
    /// <para><b>Light.</b> A mix needs the mark's own colour under the light there, so it is lit by the map's
    /// light grid. A burn has no colour left, comes out black and is then exactly DarkPlaces' darkening.</para>
    ///
    /// <para><b>Depth.</b> The mark lies in the wall's own plane. The vertex moves toward the eye along the line
    /// of sight, which changes its depth and not its place on the screen, by a few hundredths of a unit near
    /// the eye and a few units across a large map. A constant step in depth would be nothing up close and
    /// would show far marks through what stands in front of them.</para>
    /// </summary>
    public const string Decal = """
        shader_type spatial;
        render_mode blend_mix, unshaded, cull_disabled, shadows_disabled, depth_draw_never;

        """ + GridLight + """
        uniform sampler2D atlas_tex : filter_linear;
        uniform float now = 0.0;
        uniform float hold = 12.0;
        uniform float fade_dur = 2.0;

        varying vec2 v_uv;
        varying vec4 v_mark;             // rgb: what the mark removes, a: strength
        varying vec3 v_light;
        varying vec3 v_world;
        varying flat vec3 v_normal;
        varying flat vec3 v_to_light;
        varying flat vec3 v_life;        // birth, has a picture, wet

        void vertex() {
            float spawn = INSTANCE_CUSTOM.z;
            v_uv = vec2(0.0);
            v_mark = vec4(0.0);
            v_light = vec3(0.0);
            v_world = vec3(0.0);
            v_normal = vec3(0.0, 1.0, 0.0);
            v_to_light = vec3(0.0, 1.0, 0.0);
            v_life = vec3(spawn, 0.0, 0.0);
            if (now - spawn >= hold + fade_dur || spawn < -100000.0) {
                POSITION = vec4(2.0, 2.0, 2.0, 1.0);
            } else {
                vec3 w = vec3(1.0 - UV.x - UV.y, UV.x, UV.y);
                vec4 view = MODELVIEW_MATRIX * vec4(VERTEX, 1.0);
                float dist = max(length(view.xyz), 0.5);
                view.xyz *= 1.0 - min((0.03 + 0.0008 * dist) / dist, 0.05);
                POSITION = PROJECTION_MATRIX * view;

                v_uv = COLOR.xy * w.x + COLOR.zw * w.y + INSTANCE_CUSTOM.xy * w.z;
                float strength = dot(MODEL_MATRIX[2].xyz, w);
                float wet = strength > 1.5 ? 1.0 : 0.0;
                strength -= 2.0 * wet;
                float code = abs(INSTANCE_CUSTOM.w);
                float r = floor(code / 65536.0);
                float rest = code - r * 65536.0;
                float g = floor(rest / 256.0);
                v_mark = vec4(vec3(r, g, rest - g * 256.0) / 255.0, strength);
                v_life = vec3(spawn, INSTANCE_CUSTOM.w > 0.0 ? 1.0 : 0.0, wet);
                v_world = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
                vec3 across = cross(MODEL_MATRIX[0].xyz, MODEL_MATRIX[1].xyz);
                v_normal = across / max(length(across), 1e-9);
                vec3 lit, to_light;
                gore_light(v_world + v_normal * 8.0, v_normal, lit, to_light);
                v_light = lit;
                v_to_light = to_light;
            }
        }

        void fragment() {
            float age = now - v_life.x;
            float fade = age <= hold ? 1.0 : max(0.0, 1.0 - (age - hold) / fade_dur);
            vec3 tex = v_life.y > 0.5 ? texture(atlas_tex, v_uv).rgb
                                      : vec3(1.0 - smoothstep(0.3, 0.5, distance(v_uv, vec2(0.5))));
            vec3 removed = tex * v_mark.rgb;
            float most = max(removed.r, max(removed.g, removed.b));
            float cover = clamp(most * v_mark.a * fade, 0.0, 1.0);

            // What is left of white after the mark took its share is the mark's own colour. Grey leaves none.
            vec3 pigment = most > 1e-4 ? 1.0 - removed / most : vec3(0.0);
            float chroma = max(pigment.r, max(pigment.g, pigment.b));
            vec3 colour = pigment * mix(0.5, 1.25, smoothstep(0.0, 0.3, chroma));

            float fresh = v_life.z * (1.0 - smoothstep(3.0, max(hold, 3.5), age));
            colour *= mix(1.0, mix(0.62, 1.0, fresh), v_life.z);       // blood dries darker
            vec3 shown = colour * v_light * mix(1.1, 0.8, cover);
            vec3 n = gore_bump(v_normal, v_world, (tex.r + tex.g + tex.b) * 0.6 * v_life.z);
            if (fresh > 0.0) {
                vec3 half_way = normalize(normalize(CAMERA_POSITION_WORLD - v_world) + v_to_light);
                float shine = pow(max(dot(n, half_way), 0.0), 40.0);
                shown += v_light * shine * 0.5 * fresh * smoothstep(0.35, 0.9, cover);
            }
            ALBEDO = gore_out(shown);
            // The same darkening whichever values the buffer holds.
            ALPHA = dp_framebuffer > 0.5 ? cover : 1.0 - pow(1.0 - cover, 2.2);
        }
        """;

    // Cheap value noise on a gib's own surface, so the blood stays put on it as it turns.
    private const string Noise = """
        float gore_hash(vec3 p) {
            p = fract(p * 0.3183099 + vec3(0.1, 0.23, 0.37));
            p *= 17.0;
            return fract(p.x * p.y * p.z * (p.x + p.y + p.z));
        }
        float gore_noise(vec3 p) {
            vec3 i = floor(p), f = fract(p);
            f = f * f * (3.0 - 2.0 * f);
            return mix(mix(mix(gore_hash(i), gore_hash(i + vec3(1,0,0)), f.x),
                           mix(gore_hash(i + vec3(0,1,0)), gore_hash(i + vec3(1,1,0)), f.x), f.y),
                       mix(mix(gore_hash(i + vec3(0,0,1)), gore_hash(i + vec3(1,0,1)), f.x),
                           mix(gore_hash(i + vec3(0,1,1)), gore_hash(i + vec3(1,1,1)), f.x), f.y), f.z);
        }

        """;

    // Whose insides these are: 0 red blood, 1 the aliens' green, 2 a robot's oil and dull metal.
    private const string Species = """
        uniform float species = 0.0;
        vec3 gore_species(vec3 red) {
            if (species > 1.5) return vec3(dot(red, vec3(0.3, 0.35, 0.35))) * vec3(0.55, 0.52, 0.48);
            if (species > 0.5) return red.grb * vec3(0.9, 0.85, 0.8);
            return red;
        }

        """;

    /// <summary>
    /// Blood over the player's own skin, drawn as a second pass on a severed part. COLOR.r is how close the
    /// vertex is to the cut (GoreMeshBuilder writes it): soaked at the cut, breaking up into spatter away from it. COLOR.g is 1 on skin that takes blood: the pass
    /// also runs over the raw flesh, which is red already, and over hair, whose holes it would fill.
    /// </summary>
    public const string BloodCoat = """
        shader_type spatial;
        render_mode blend_mix, unshaded, cull_back, shadows_disabled, depth_draw_never;

        """ + GridLight + Noise + Species + """
        varying vec3 v_at;
        varying vec3 v_world;
        varying vec3 v_normal;
        varying vec3 v_light;
        varying vec3 v_to_light;

        void vertex() {
            v_at = VERTEX;
            v_world = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
            v_normal = normalize(mat3(MODEL_MATRIX) * NORMAL);
            vec3 lit, to_light;
            gore_light(v_world, v_normal, lit, to_light);
            v_light = lit;
            v_to_light = to_light;
            vec4 view = MODELVIEW_MATRIX * vec4(VERTEX, 1.0);
            float dist = max(length(view.xyz), 0.5);
            view.xyz *= 1.0 - min((0.02 + 0.0006 * dist) / dist, 0.05);
            POSITION = PROJECTION_MATRIX * view;
        }

        void fragment() {
            float clots = gore_noise(v_at * 0.55) * 0.65 + gore_noise(v_at * 1.7) * 0.35;
            float cover = smoothstep(0.52, 0.66, COLOR.r * 0.85 + clots * 0.55);
            vec3 n = gore_bump(normalize(v_normal), v_world, clots * 1.2);
            vec3 half_way = normalize(normalize(CAMERA_POSITION_WORLD - v_world) + v_to_light);
            float shine = pow(max(dot(n, half_way), 0.0), 36.0);
            vec3 shown = gore_species(vec3(0.42, 0.012, 0.01)) * v_light * (0.7 + 0.6 * clots) + v_light * shine * 0.55;
            ALBEDO = gore_out(shown);
            ALPHA = cover * 0.92 * step(0.99, COLOR.g);
        }
        """;

    /// <summary>
    /// Raw flesh: the caps that close a severed part, and the loose guts, bones and meat. COLOR.rgb is the
    /// tissue's own colour and COLOR.a how wet it is.
    /// </summary>
    public const string Flesh = """
        shader_type spatial;
        render_mode blend_mix, unshaded, cull_disabled, shadows_disabled;

        """ + GridLight + Noise + Species + """
        varying vec3 v_at;
        varying vec3 v_world;
        varying vec3 v_normal;

        void vertex() {
            v_at = VERTEX;
            v_world = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
            v_normal = normalize(mat3(MODEL_MATRIX) * NORMAL);
        }

        void fragment() {
            float fibre = gore_noise(v_at * vec3(1.3, 3.1, 1.3)) * 0.6 + gore_noise(v_at * 4.3) * 0.4;
            vec3 n = gore_bump(normalize(v_normal), v_world, fibre * 0.9);
            vec3 eye = normalize(CAMERA_POSITION_WORLD - v_world);
            // Shreds and caps are one sheet. Whichever side is seen is the outside.
            if (dot(n, eye) < 0.0) n = -n;
            vec3 lit, to_light;
            gore_light(v_world, n, lit, to_light);
            float shine = pow(max(dot(n, normalize(eye + to_light)), 0.0), 44.0);
            float rim = pow(1.0 - max(dot(n, eye), 0.0), 3.0);
            vec3 tissue = gore_species(COLOR.rgb) * (0.65 + 0.6 * fibre);
            vec3 shown = tissue * lit + lit * COLOR.a * (shine * 0.7 + rim * gore_species(vec3(0.16, 0.03, 0.03)));
            ALBEDO = gore_out(shown);
        }
        """;
}
