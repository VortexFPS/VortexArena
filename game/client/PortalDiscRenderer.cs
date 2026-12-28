using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>The same surface carries the waiting disc and, once linked, the live window.</summary>
internal static class PortalDiscRenderer
{
    private static Shader? _waiting;
    internal static Shader WaitingShaderForWarmup => _waiting ??= new Shader { Code = VortexArena.Common.Presentation.CaptureShaderTime.Apply(WaitingShader) };

    private const string WaitingShader = """
        shader_type spatial;
        render_mode unshaded, cull_disabled;
        uniform vec3 rim;
        void fragment() {
            float r = length(UV * 2.0 - 1.0);
            if (r > 1.0) discard;
            float pulse = 0.5 + 0.5 * sin(4.0 * TIME - 18.0 * r);
            ALBEDO = rim * (0.05 + 0.12 * pulse + 1.5 * smoothstep(0.86, 0.97, r));
        }
        """;

    public static Vector3 Tint(Warpzone zone) => zone.IsInPortal
        ? new Vector3(1f, 0.045f, 0.012f) : new Vector3(0.015f, 0.38f, 1f);

    public static MeshInstance3D Create(Warpzone zone)
    {
        var material = new ShaderMaterial { Shader = WaitingShaderForWarmup };
        material.SetShaderParameter("rim", Tint(zone));
        return new MeshInstance3D
        {
            Mesh = new QuadMesh { Size = Vector2.One * (2 * PortalAperture.Radius), Material = material },
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
    }

    internal static MeshInstance3D BuildWarmupInstance()
    {
        var material = new ShaderMaterial { Shader = WaitingShaderForWarmup };
        material.SetShaderParameter("rim", new Vector3(1f, 0.045f, 0.012f));
        return new MeshInstance3D
        {
            Name = "WarmPortalGunWaitingDisc",
            Mesh = new QuadMesh { Size = Vector2.One * (2 * PortalAperture.Radius), Material = material },
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
    }

    public static Transform3D Pose(Warpzone zone)
    {
        QMath.AngleVectors(zone.InAngles, out NVec3 normal, out var right, out var up);
        return new Transform3D(new Basis(Coords.ToGodot(-right), Coords.ToGodot(up), Coords.ToGodot(normal)),
            Coords.ToGodot(zone.InOrigin));
    }
}
