using Godot;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    // The bake handles occlusion across a room. Here only resolve contacts
    // that fall between luxels, e.g. the gap beneath an eave or pipe collar.
    // Work in view units, independently of the map's resolution and FOV.
    // Blend before translucent objects. No scene colour fetch, render-device
    // ownership, temporal state, or camera registration is needed.
    private const string ContactShadowCode = """
        shader_type spatial;
        render_mode blend_mix, unshaded, depth_test_disabled, depth_draw_never, cull_disabled, fog_disabled, shadows_disabled;
        uniform sampler2D scene_depth : hint_depth_texture, filter_nearest, repeat_disable;
        void vertex() {
            POSITION = vec4(VERTEX.xy,1.,1.);
        }
        vec3 point_at(vec2 uv, mat4 inv) {
            float d = textureLod(scene_depth,uv,0.).r;
            vec4 v = inv*vec4(uv*2.-1.,d,1.);
            return v.xyz/max(v.w,.000001);
        }
        vec3 tangent(vec3 back, vec3 front) {
            return abs(back.z)<abs(front.z) ? back : front;
        }
        void fragment() {
            // Skip the sky, orthographic editors and first-person foreground.
            if (PROJECTION_MATRIX[3][3] != 0.) discard;
            vec2 uv = SCREEN_UV;
            mat4 inv = INV_PROJECTION_MATRIX;
            vec3 p = point_at(uv,inv);
            float z = -p.z;
            if (z < 17. || z > 2900.) discard;

            // The nearest derivative on each axis avoids normals that bridge
            // a silhouette. Use geometry, never a material's fine normal map.
            vec2 dx = vec2(1./VIEWPORT_SIZE.x,0.);
            vec2 dy = vec2(0.,1./VIEWPORT_SIZE.y);
            vec3 x = tangent(p-point_at(uv-dx,inv),point_at(uv+dx,inv)-p);
            vec3 y = tangent(p-point_at(uv-dy,inv),point_at(uv+dy,inv)-p);
            vec3 n = cross(x,y);
            n *= inversesqrt(max(dot(n,n),1.e-16));
            if (dot(n,p)>0.) n = -n;

            float span = abs(PROJECTION_MATRIX[1][1])*VIEWPORT_SIZE.y*.5/z;
            float radius = min(span*46.,86.);
            float shade = 0.;
            // Interleaved spirals with a fixed phase. Adjacent taps come from
            // opposite azimuths. Snap to pixel centres before reconstructing
            // the position so grazing planes don't shade themselves.
            vec2 axis = vec2(.94552,.32557);
            mat2 turn = mat2(vec2(-.737369,.67549),vec2(-.67549,-.737369));
            for (int i=0;i<24;i++) {
                float t = (float(i)+.5)/24.;
                vec2 tap = uv + round(axis*(1.+radius*t*t))/VIEWPORT_SIZE;
                axis = turn*axis;
                if (min(tap.x,tap.y)<=0. || max(tap.x,tap.y)>=1.) continue;
                vec3 delta = point_at(tap,inv)-p;
                float d2 = dot(delta,delta);
                float gate = max(0.,1.-d2/(48.*48.));
                float cos_theta = (dot(delta,n)-.12)*inversesqrt(d2+.13);
                shade += max(0.,cos_theta-.07)*gate*gate;
            }
            float coverage = smoothstep(17.,44.,z)*(1.-smoothstep(1740.,2900.,z));
            // Bound the loss even inside a pocket. A dark source submodel
            // always keeps at least 45% of its original linear radiance.
            ALPHA = coverage*min(.55,shade*(2.31/24.));
            ALBEDO = vec3(0.);
        }
        """;

    private static Shader? _contactShadowShader;
    internal static Shader ContactShadowShader => SharedShader(ref _contactShadowShader, ContactShadowCode);

    private void BuildContactShadows()
    {
        if (!Enhanced || _mapLighting.Quality < 2 || !EnhancedShadows.Forward ||
            _lightingConfig.PreserveOriginalMapLights) return;
        _contactShadows = new MeshInstance3D
        {
            Name = "SmallScaleContact",
            Mesh = new QuadMesh { Size = new Vector2(2, 2) },
            MaterialOverride = new ShaderMaterial
            {
                Shader = ContactShadowShader,
                RenderPriority = -127
            },
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            Layers = EditorLighting.WorldLayerMask,
            IgnoreOcclusionCulling = true,
            ExtraCullMargin = 16384,
        };
        _lightsRoot!.AddChild(_contactShadows);
    }
}
