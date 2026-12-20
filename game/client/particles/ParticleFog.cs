using Godot;

namespace VortexArena.Game.Client.Particles;

/// <summary>DarkPlaces depth fog for particle vertices. The world's Godot density is fitted to the
/// end of the curve, so keep the original map parameters on the environment for fog toggles.</summary>
internal static class ParticleFog
{
    private static readonly StringName Curve = "particle_fog_curve";
    private static readonly StringName Colour = "particle_fog_colour";
    private static Vector4 _curve;
    private static Vector3 _colour;

    public static void Register()
    {
        RenderingServer.GlobalShaderParameterAdd(Curve, RenderingServer.GlobalShaderParameterType.Vec4, Vector4.Zero);
        RenderingServer.GlobalShaderParameterAdd(Colour, RenderingServer.GlobalShaderParameterType.Vec3, Vector3.Zero);
    }

    public static void SetMapCurve(Godot.Environment env, float density, float alpha, float start, float range)
        => env.SetMeta(Curve, new Vector4(density, Mathf.Clamp(alpha, 0, 1), start, range));

    // Called after the scene has applied its fog switch and framebuffer colour conversion.
    // A legacy client program may override the level curve for just one frame.
    public static void Apply(Godot.Environment? env, Vector4? programCurve = null)
    {
        Vector4 curve = default;
        Vector3 colour = default;
        if (env is { FogEnabled: true })
        {
            curve = programCurve ?? env.GetMeta(Curve, Vector4.Zero).AsVector4();
            Color c = env.FogLightColor.SrgbToLinear();
            colour = new Vector3(c.R, c.G, c.B);
        }
        if (_curve != curve)
        {
            RenderingServer.GlobalShaderParameterSet(Curve, curve);
            _curve = curve;
        }
        if (_colour != colour)
        {
            RenderingServer.GlobalShaderParameterSet(Colour, colour);
            _colour = colour;
        }
    }

    // gl_rmain.c R_BuildFogTexture / RSurf_FogVertex: 1024 distance bins, capped at the last
    // sample. Use the current view so a portal sees the fade from its own camera.
    public const string Shader = """
        global uniform vec4 particle_fog_curve;
        global uniform vec3 particle_fog_colour;
        float particle_fog(float dist) {
            vec4 fog = particle_fog_curve;
            if (fog.w <= 0.0) return 0.0;
            float step_size = fog.w / 1024.0;
            float d = min(floor(dist / step_size), 1023.0) * step_size;
            return fog.y * (1.0 - exp(-fog.x * 0.004 * max(d - fog.z, 0.0)));
        }
        """ + "\n";

    // cl_particles.c: ADD and INVMOD fade out. Only ALPHA mixes in fog colour, before
    // multiplying by sprite coverage. The premultiplied batch carries zero alpha for ADD.
    private const string Amount = "particle_fog(distance(CAMERA_POSITION_WORLD, MODEL_MATRIX[3].xyz))";
    public const string Fade = "    COLOR.rgb *= 1.0 - " + Amount + ";\n";
    public const string Alpha = "    COLOR.rgb = mix(COLOR.rgb, particle_fog_colour, " + Amount + ");\n";
    public const string Premultiplied = "    COLOR.rgb = mix(COLOR.rgb, particle_fog_colour * COLOR.a, " + Amount + ");\n";
}
