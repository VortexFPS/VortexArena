using System.Collections.Generic;
using Godot;
using Blend = Godot.BaseMaterial3D.BlendModeEnum;
using Billboard = Godot.BaseMaterial3D.BillboardModeEnum;

namespace VortexArena.Game.Client.Particles;

/// <summary>Draw pass for ParticleProcessMaterial emitters. Their INSTANCE_CUSTOM channels differ
/// from the modern particle simulator: X is roll and Z is the animation offset or growth phase.</summary>
internal static class ParticleSprite
{
    // The prewarmer and the render thread both build materials. Share compiled variants across
    // bursts, trails and weather, including materials with no texture (the sampler defaults to white).
    private static readonly Dictionary<(Blend, Billboard), Shader> Shaders = new();

    public static ShaderMaterial Create(Blend blend, Texture2D? sprite = null, Color? tint = null,
        Billboard billboard = Billboard.Particles, int frames = 1, float? grow = null)
    {
        Shader shader;
        lock (Shaders)
        {
            if (!Shaders.TryGetValue((blend, billboard), out shader!))
                Shaders[(blend, billboard)] = shader = BuildShader(blend, billboard);
        }

        var material = new ShaderMaterial { Shader = shader };
        if (sprite is not null)
        {
            // Growing emitters historically sampled the original atlas with source_color.
            material.SetShaderParameter("albedo_tex", grow.HasValue ? sprite : DisplayFramebuffer.ForEngine(sprite) ?? sprite);
        }
        if (tint is { } colour && colour != Colors.White)
            material.SetShaderParameter("tint", DisplayFramebuffer.ForEngine(colour));
        if (frames > 1)
            material.SetShaderParameter("frames", frames);
        if (grow is { } ratio)
            material.SetShaderParameter("grow", ratio);
        return material;
    }

    private static Shader BuildShader(Blend blend, Billboard billboard)
    {
        string mode = blend switch
        {
            Blend.Add => "blend_add",
            Blend.Sub => "blend_sub",
            _ => "blend_mix",
        };
        string orient = billboard switch
        {
            // The emitter already aligned the spark's Y axis to its velocity.
            Billboard.Disabled => "",
            // Rain stays vertical as the camera pitches or rolls.
            Billboard.FixedY => """
                vec3 up = vec3(0.0, 1.0, 0.0);
                vec3 right = cross(up, INV_VIEW_MATRIX[2].xyz);
                if (length(right) < 0.0001) right = INV_VIEW_MATRIX[0].xyz;
                right = normalize(right);
                VERTEX.xy *= vec2(length(MODEL_MATRIX[0].xyz), length(MODEL_MATRIX[1].xyz));
                MODELVIEW_MATRIX = VIEW_MATRIX * mat4(vec4(right, 0.0), vec4(up, 0.0),
                    vec4(cross(right, up), 0.0), MODEL_MATRIX[3]);
                """,
            _ => """
                // Scale in local axes before rolling, so elongated particles rotate with their texture.
                float gs = mix(1.0, grow, clamp(INSTANCE_CUSTOM.z, 0.0, 1.0));
                VERTEX.xy *= gs * vec2(length(MODEL_MATRIX[0].xyz), length(MODEL_MATRIX[1].xyz));
                float c = cos(INSTANCE_CUSTOM.x);
                float s = sin(INSTANCE_CUSTOM.x);
                VERTEX.xy = mat2(vec2(c, -s), vec2(s, c)) * VERTEX.xy;
                MODELVIEW_MATRIX = VIEW_MATRIX * mat4(INV_VIEW_MATRIX[0], INV_VIEW_MATRIX[1],
                    INV_VIEW_MATRIX[2], MODEL_MATRIX[3]);
                """,
        };
        // Test depth so walls occlude particles. Transparent quads must never write depth.
        return new Shader
        {
            Code = $$"""
                shader_type spatial;
                render_mode {{mode}}, unshaded, cull_disabled, shadows_disabled, fog_disabled, depth_draw_opaque;
                {{ParticleFog.Shader}}
                uniform sampler2D albedo_tex : source_color, filter_linear, hint_default_white;
                uniform vec4 tint : source_color = vec4(1.0);
                uniform float grow = 1.0;
                uniform int frames = 1;
                void vertex() {
                    COLOR *= tint;
                    {{(blend == Blend.Mix ? ParticleFog.Alpha : ParticleFog.Fade)}}
                    {{orient}}
                    if (frames > 1) {
                        float cell = clamp(floor(INSTANCE_CUSTOM.z * float(frames)), 0.0, float(frames - 1));
                        UV.x = (UV.x + cell) / float(frames);
                    }
                }
                void fragment() {
                    vec4 t = texture(albedo_tex, UV);
                    ALBEDO = t.rgb * COLOR.rgb;
                    ALPHA = t.a * COLOR.a;
                }
                """,
        };
    }
}
