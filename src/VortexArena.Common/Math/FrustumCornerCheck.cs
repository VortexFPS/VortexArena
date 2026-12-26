using System;
using System.Numerics;

namespace VortexArena.Common.Math;

/// <summary>
/// The test Godot runs before it culls lights against a camera: RenderingLightCuller::prepare_camera
/// (servers/rendering/rendering_light_culler.cpp, Godot 4.6.3) intersects the camera's six frustum planes three at a
/// time to find the eight corners, and logs <c>Condition "!res" is true</c> and skips light culling for that render
/// when any corner has no single intersection point.
///
/// <para>Plane::intersect_3 (core/math/plane.cpp) fails exactly when the triple product of the three normals,
/// <c>cross(n0, n1) · n2</c>, is within <see cref="Epsilon"/> of zero (Math::is_zero_approx), meaning at least two of
/// the planes are close to parallel. A NaN product is NOT within epsilon, so Godot does not fail on NaN planes, and
/// neither does this check. Godot-free so the arithmetic is unit-tested; <c>FrustumProbe</c> (game/client) feeds it
/// live cameras behind <c>r_debug_frustum_probe</c>.</para>
/// </summary>
public static class FrustumCornerCheck
{
    /// <summary>Godot's CMP_EPSILON, the threshold Math::is_zero_approx uses for a 32-bit real_t.</summary>
    public const float Epsilon = 0.00001f;

    /// <summary>The plane order of Godot's Projection::Planes, which is also the order Camera3D.GetFrustum returns.</summary>
    public const int Near = 0, Far = 1, Left = 2, Top = 3, Right = 4, Bottom = 5;

    /// <summary>The eight corners in the order prepare_camera computes them.</summary>
    private static readonly (int A, int B, int C)[] Corners =
    {
        (Far, Left, Top), (Far, Left, Bottom), (Far, Right, Top), (Far, Right, Bottom),
        (Near, Left, Top), (Near, Left, Bottom), (Near, Right, Top), (Near, Right, Bottom),
    };

    /// <summary>A short name for a corner index, for log lines.</summary>
    public static string CornerName(int corner) => corner switch
    {
        0 => "far-left-top", 1 => "far-left-bottom", 2 => "far-right-top", 3 => "far-right-bottom",
        4 => "near-left-top", 5 => "near-left-bottom", 6 => "near-right-top", 7 => "near-right-bottom",
        _ => "none",
    };

    /// <summary>
    /// The first corner Godot cannot compute for these plane normals (in <see cref="Near"/>…<see cref="Bottom"/>
    /// order), or -1 when all eight exist. <paramref name="denom"/> is that corner's triple product.
    /// </summary>
    public static int FirstDegenerateCorner(ReadOnlySpan<Vector3> normals, out float denom)
    {
        if (normals.Length < 6)
            throw new ArgumentException("a frustum has six planes", nameof(normals));
        for (int i = 0; i < Corners.Length; i++)
        {
            (int a, int b, int c) = Corners[i];
            denom = Vector3.Dot(Vector3.Cross(normals[a], normals[b]), normals[c]);
            if (MathF.Abs(denom) < Epsilon)
                return i;
        }
        denom = float.NaN;
        return -1;
    }
}
