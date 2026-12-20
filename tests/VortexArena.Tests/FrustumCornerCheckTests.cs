using System;
using System.Numerics;
using VortexArena.Common.Math;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// <see cref="FrustumCornerCheck"/> mirrors the corner test in Godot's RenderingLightCuller::prepare_camera, which
/// logs <c>Condition "!res" is true</c> (rendering_light_culler.cpp:544) when the frustum has no proper corner.
/// </summary>
public class FrustumCornerCheckTests
{
    // Outward normals of a symmetric perspective frustum looking down -Z, half-angles in radians.
    private static Vector3[] Perspective(float halfX, float halfY)
    {
        float cx = MathF.Cos(halfX), sx = MathF.Sin(halfX), cy = MathF.Cos(halfY), sy = MathF.Sin(halfY);
        return new[]
        {
            new Vector3(0, 0, 1),          // near (outward = behind the camera)
            new Vector3(0, 0, -1),         // far
            new Vector3(-cx, 0, sx),       // left
            new Vector3(0, cy, sy),        // top
            new Vector3(cx, 0, sx),        // right
            new Vector3(0, -cy, sy),       // bottom
        };
    }

    [Fact]
    public void Ordinary_view_has_all_eight_corners()
    {
        Vector3[] n = Perspective(MathF.PI / 180f * 53f, MathF.PI / 180f * 37f);
        Assert.Equal(-1, FrustumCornerCheck.FirstDegenerateCorner(n, out float denom));
        Assert.True(float.IsNaN(denom));
    }

    [Fact]
    public void Narrow_zoomed_view_still_has_its_corners()
    {
        // The side normals end up perpendicular to the view axis, so the triple products stay near 1.
        Vector3[] n = Perspective(MathF.PI / 180f * 0.5f, MathF.PI / 180f * 0.3f);
        Assert.Equal(-1, FrustumCornerCheck.FirstDegenerateCorner(n, out _));
    }

    [Fact]
    public void Side_planes_turned_almost_into_the_view_axis_fail_the_first_far_corner()
    {
        // A half-angle within ~0.1 degree of 90: left and top both face almost straight along -Z, like the far plane.
        float half = MathF.PI / 2f - 0.0005f;
        Vector3[] n = Perspective(half, half);
        Assert.Equal(0, FrustumCornerCheck.FirstDegenerateCorner(n, out float denom));
        Assert.True(MathF.Abs(denom) < FrustumCornerCheck.Epsilon);
        Assert.Equal("far-left-top", FrustumCornerCheck.CornerName(0));
    }

    [Fact]
    public void A_collapsed_far_plane_fails_like_godot_and_nan_passes_like_godot()
    {
        Vector3[] n = Perspective(1f, 0.8f);
        n[FrustumCornerCheck.Far] = Vector3.Zero;   // normalising a zero-length plane leaves a zero normal
        Assert.Equal(0, FrustumCornerCheck.FirstDegenerateCorner(n, out _));

        n = Perspective(1f, 0.8f);
        n[FrustumCornerCheck.Far] = new Vector3(float.NaN, float.NaN, float.NaN);
        // is_zero_approx(NaN) is false in Godot, so a NaN plane does not raise the error; the far corners pass.
        Assert.Equal(-1, FrustumCornerCheck.FirstDegenerateCorner(n, out _));
    }
}
