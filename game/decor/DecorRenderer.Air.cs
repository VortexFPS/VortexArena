using System;
using Godot;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    // Local, translucent scattering in the air immediately in front of a
    // fitted window or pressure valve. A closed box bounds raster cost. March
    // only between the near intersection, the back face and the opaque scene.
    private const string AirCode = """
        shader_type spatial;
        render_mode unshaded, cull_front, depth_draw_never, depth_test_disabled, fog_disabled;
        uniform sampler2D scene_depth : hint_depth_texture, filter_nearest, repeat_disable;
        uniform sampler2D aperture : source_color, filter_linear_mipmap, repeat_disable;
        uniform vec3 extent;
        uniform vec3 tint;
        uniform bool jet;
        uniform float strength;
        uniform float cone_tangent = 0.;

        // Four channels of inexpensive value noise, continuous in 3D, so a
        // tilted camera never sees a bank of rotating particle cards.
        vec4 random4(vec4 a) {
            vec4 f = fract(a * .1031);
            f *= f + 33.33;
            return fract(f*(f+f));
        }
        float density(vec3 p) {
            vec3 i = floor(p);
            vec3 f = fract(p);
            f = f*f*(3.-2.*f);
            vec4 ids = dot(i,vec3(1.,157.,113.)) + vec4(0.,1.,157.,158.);
            vec4 v = mix(random4(ids),random4(ids+113.),f.z);
            vec2 u = mix(v.xy,v.zw,f.y);
            return mix(u.x,u.y,f.x);
        }
        void fragment() {
            float z = textureLod(scene_depth,SCREEN_UV,0.).r;
            vec4 opaque = INV_PROJECTION_MATRIX*vec4(SCREEN_UV*2.-1.,z,1.);
            float stop = length(opaque.xyz)/max(.000001,opaque.w);
            // Rigid world transforms, with the full box dimensions on the mesh.
            mat3 local = transpose(mat3(MODEL_MATRIX));
            vec3 o = local*(CAMERA_POSITION_WORLD-MODEL_MATRIX[3].xyz);
            vec3 v = local*(mat3(INV_VIEW_MATRIX)*normalize(VERTEX));
            vec3 inv = 1./(v + mix(vec3(-.000001),vec3(.000001),step(vec3(0.),v)));
            vec3 plane = -o*inv;
            vec3 radius = extent*abs(inv);
            vec3 enter = plane-radius;
            vec3 leave = plane+radius;
            float from = max(max(enter.x,enter.y),max(enter.z,0.));
            float to = min(min(leave.x,leave.y),min(leave.z,stop));
            if (to <= from || length(o) < extent.z*.85) discard;
            float step_size = (to-from)/16.;
            vec3 light = vec3(0.);
            float mass = 0.;
            for (int i=0;i<16;i++) {
                vec3 p = o + v*(from+step_size*(.5+float(i)));
                float h = .5+.5*p.z/extent.z;
                vec2 uv = p.xy/extent.xy;
                float tail = smoothstep(.0,.055,h)*(1.-smoothstep(.58,.99,h));
                if (jet) {
                    // Pull the escaping vapour upwards, widen it, and let two
                    // independently advected eddies fold the edges back in.
                    vec3 q = p*.067 - vec3(0.,0.,TIME*2.07);
                    float a = density(q+vec3(2.,.12*TIME,0.));
                    vec2 bend = vec2(.41*sin(h*7.-TIME*1.31)+.45*(a-.5),
                                     .29*cos(h*6.-TIME*.76));
                    vec2 r = (uv-h*bend)/(.095+.78*h);
                    float b = density(2.4*q+vec3(.34*TIME,a,.63*TIME));
                    float cloud = smoothstep(.24,.81,.66*a+.34*b);
                    float air = max(0.,1.-dot(r,r))*(.08+cloud)*tail;
                    mass += air;
                    light += air*(.59+.83*cloud)*tint;
                } else {
                    // The same pane illuminates the ground and filters the air.
                    // Let only a few shafts reach the limit of the traced span.
                    bool lamp = cone_tangent > 0.;
                    vec2 q = lamp ? p.xy/max(1.,2.*h*extent.z*cone_tangent) : uv/(.69+.25*h);
                    float edge = 1.-smoothstep(.38,1.,dot(q,q));
                    vec3 glass = textureLod(aperture,.5+q*vec2(.5,-.5),lamp ? 1.15 : 3.1).rgb;
                    if (lamp) edge *= 1.-smoothstep(.72,1.,dot(uv,uv));
                    float lum = dot(glass,vec3(.24,.62,.14));
                    float dust = density(p*.025-vec3(0.,TIME*.13,0.));
                    float air = (.04+1.64*lum)*edge*tail*(.58+.72*dust);
                    mass += air;
                    light += air*tint*(.37+1.93*glass);
                }
            }
            float fade = smoothstep(extent.z*.85,extent.z*1.68,length(o));
            ALBEDO = light/max(mass,.00001);
            ALPHA = min(jet ? .46 : .23, 1.-exp(-strength*mass*step_size))*fade;
        }
        """;

    private void LocalAir(Vector3 start, Vector3 axis, float radius, float length,
        Vector3 tint, float strength, Texture2D? glass = null, float coneTangent = 0)
    {
        if (!EnhancedShadows.Forward || _mapLighting.Quality < 1 || _document == null) return;
        Vector3 up = Math.Abs(axis.Y) < .93f ? Vector3.Up : Vector3.Forward;
        var basis = Basis.LookingAt(-axis,up);
        // Clip to the first obstruction along the actual path. A depth read
        // alone could reveal the far end of the volume from the next room.
        var trace = WorldTrace(_document);
        var origin = Coords.ToQuake(start);
        for (int i=0;i<9;i++)
        {
            float angle = i*Mathf.Tau/8;
            var ray = axis*length;
            if (i!=0) ray += radius*.71f*(Mathf.Sin(angle)*basis.X+Mathf.Cos(angle)*basis.Y);
            var q = Coords.ToQuake(ray.Normalized());
            float step = ray.Length()/16;
            for (int k=1;k<=16;k++)
            {
                if (!trace.Blocked(origin,q,step*k)) continue;
                float fraction=(k-1)/16f;
                length *= fraction;
                // A cone keeps its angle when a side ray strikes the
                // ceiling. A constant radius would fan the remaining
                // probes farther out after every hit.
                if (coneTangent > 0) radius *= fraction;
                break;
            }
            if (length < 42) return;
        }
        var half = new Vector3(radius,radius,length*.5f);
        var mat = new ShaderMaterial { Shader = _airShader ??= new Shader { Code = AirCode } };
        mat.SetShaderParameter("jet",glass==null);
        mat.SetShaderParameter("cone_tangent",coneTangent);
        mat.SetShaderParameter("extent",half);
        mat.SetShaderParameter("tint",tint);
        mat.SetShaderParameter("strength",strength);
        if (glass != null) mat.SetShaderParameter("aperture",glass);
        string name = glass == null ? "Valve vapour" : coneTangent > 0 ? "Work light dust" : "Window dust";
        _lightsRoot!.AddChild(new MeshInstance3D
        {
            Name = name.Replace(" ",string.Empty),
            Transform = new Transform3D(basis,start+axis*half.Z),
            Mesh = new BoxMesh { Size = half*2 },
            MaterialOverride = mat,
            Layers = EditorLighting.WorldLayerMask,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled
        });
        GD.Print($"[MapLighting] {name} span {length:F1}");
    }

    private LightTrace? _airTrace;
    private (VmapDocument? Doc, string Map) _airTraceOf;

    private LightTrace WorldTrace(VmapDocument doc) => _airTrace ??= new LightTrace(LightTrace.World(doc));

    // In the editor the light is set up again after every pause, over the same walls. A match needs this only once.
    // A changed map clears the decoration first, and the trace with it.
    private void KeepWorldTrace(bool keep)
    {
        var of = (_document, _solution?.InterpretedMapFingerprint ?? string.Empty);
        if (!keep || of != _airTraceOf) _airTrace = null;
        _airTraceOf = of;
    }
    private static Shader? _airShader;
}
