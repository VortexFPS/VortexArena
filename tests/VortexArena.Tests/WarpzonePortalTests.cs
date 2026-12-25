using System;
using System.IO;
using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Formats.Materials;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Guards the <see cref="WarpzoneTransform"/> math the warpzone PORTAL render relies on (PortalRenderer places its
/// SubViewport camera at the warp-transformed main-camera pose). These are the parts verifiable without a running
/// engine — the rendered result (handedness through the Quake↔Godot conversion, near-clip) still needs an
/// in-game eyeball, but if these invariants break, the portal camera is provably wrong.
/// </summary>
public class WarpzonePortalTests
{
    private const float Eps = 1e-3f;

    private static void AssertVec(Vector3 expected, Vector3 actual)
    {
        Assert.True((expected - actual).Length() < Eps, $"expected {expected} got {actual}");
    }

    // A straight-through portal: IN plane at origin facing +X, OUT plane 256 along +X facing -X (you walk in one
    // side and continue out the other) — the canonical corridor warpzone.
    private static WarpzoneTransform StraightThrough() =>
        new(new Vector3(0, 0, 0), new Vector3(0, 0, 0), new Vector3(256, 0, 0), new Vector3(0, 180, 0));

    // A 90°-turn portal with the OUT plane offset and yawed, to exercise real rotation.
    private static WarpzoneTransform Turned() =>
        new(new Vector3(100, 50, 0), new Vector3(0, 0, 0), new Vector3(-300, 600, 0), new Vector3(0, 90, 0));

    [Fact]
    public void TransformOrigin_MapsInPlaneOriginToOutPlaneOrigin()
    {
        foreach (WarpzoneTransform t in new[] { StraightThrough(), Turned() })
            AssertVec(t.OutOrigin, t.TransformOrigin(t.InOrigin));
    }

    [Fact]
    public void Rotate_MapsInForwardToNegatedOutForward_ThePortalHandedness()
    {
        // The 180°-flipped basis (inFwd → -outFwd) is what makes a portal camera look "out" of the exit. If this
        // sign flips, the portal renders the back of the exit instead of the view through it.
        foreach (WarpzoneTransform t in new[] { StraightThrough(), Turned() })
            AssertVec(-t.OutForward, t.Rotate(t.InForward));
    }

    [Fact]
    public void Rotate_IsLengthPreserving()
    {
        WarpzoneTransform t = Turned();
        var v = new Vector3(12f, -34f, 56f);
        Assert.True(System.MathF.Abs(t.Rotate(v).Length() - v.Length()) < Eps);
    }

    [Fact]
    public void Inverse_UndoesTheTransform()
    {
        // OUT→IN should round-trip a point back (no roll in these planes, so the inverse is exact).
        WarpzoneTransform t = StraightThrough();
        WarpzoneTransform inv = t.Inverse();
        var p = new Vector3(-40f, 17f, 9f);
        AssertVec(p, inv.TransformOrigin(t.TransformOrigin(p)));
    }

    [Fact]
    public void PortalCamera_InFrontOfIn_LandsBehindOut_LookingThrough()
    {
        // A camera 64 units in FRONT of the IN plane (along +inForward, the approach side) maps to 64 units along
        // -outForward from the OUT origin — i.e. behind the exit plane, facing back through it. This is exactly the
        // portal-camera placement PortalRenderer computes each frame.
        WarpzoneTransform t = StraightThrough();
        Vector3 camPos = t.InOrigin + t.InForward * 64f;
        Vector3 portalPos = t.TransformOrigin(camPos);
        AssertVec(t.OutOrigin - t.OutForward * 64f, portalPos);
    }

    private static string? PortalRendererSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "game", "client", "PortalRenderer.cs");
            if (File.Exists(candidate))
                return File.ReadAllText(candidate);
            dir = dir.Parent;
        }
        return null;
    }

    [Fact]
    public void PortalShaders_SampleSubViewportRawAndRouteThroughDisplayFramebuffer()
    {
        string? src = PortalRendererSource();
        if (src is null) return;

        // Sampling a shared-World3D SubViewport texture with `: source_color` forces an extra sRGB->linear
        // decode when r_darkplaces_colour = 1 (dp_framebuffer = 1), making portals much darker than the
        // direct view on the other side of the plane. Both linked portals and fixed cameras must sample
        // portal_tex raw and route it through dp_fb(...) (inside wz_shown) so both colour pipelines match the main camera.
        Assert.DoesNotContain("uniform sampler2D portal_tex : source_color", src);
        Assert.Contains("uniform sampler2D portal_tex : filter_linear, repeat_disable;", src);
        Assert.Contains("ALBEDO = wz_shown(texture(portal_tex, dp_distort(uv, shift, vec2(textureSize(portal_tex, 0)))).rgb);", src);
        Assert.Contains("DpWaterModel.SafeDistortion", src);
        Assert.Contains("0.5 / size_px", DpWaterModel.SafeDistortion);
        Assert.Contains("clamp(base + shift", DpWaterModel.SafeDistortion);
        Assert.Contains("global uniform float dp_time;", src);
        Assert.Contains("texture(wz_normal_map, UV + wz_scroll * dp_time)", src);
        Assert.Contains("smoothstep(0.0, 6.0, min(edge.x, edge.y))", src);
        Assert.Contains("if (wz_match_view) { uv = SCREEN_UV; }", src);
        Assert.Contains("ALBEDO = wz_shown(texture(portal_tex, UV).rgb);", src);
        Assert.Contains("WorldTint.EnsureRegistered();", src);
        Assert.Contains("vec3 c = dp_fb(display);", src);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.02)]
    [InlineData(0.18)]
    [InlineData(0.5)]
    [InlineData(1.0)]
    public void ADecoratedMapsToneCurveIsTakenOffBeforeTheWindowIsDrawn(double light)
    {
        // Godot's filmic curve at white 1 (servers/rendering/renderer_rd/shaders/effects/tonemap.glsl).
        static double Bend(double x) => (x * (0.88 * x + 0.06) + 0.002) / (x * (0.88 * x + 0.6) + 0.06) - 0.01 / 0.3;
        double once = Bend(light) / Bend(1.0);

        // The window shader's inverse, with the numbers it carries.
        double y = once * 0.578355 + 0.0333333;
        double a = 0.88 * (1.0 - y), b = 0.6 * (0.1 - y), c = 0.2 * (0.01 - 0.3 * y);
        double back = Math.Max(0.0, (Math.Sqrt(Math.Max(0.0, b * b - 4.0 * a * c)) - b) / (2.0 * a));

        Assert.Equal(light, back, 4);
        string? src = PortalRendererSource();
        if (src is null) return;
        Assert.Contains("vec3 y = c * 0.578355 + 0.0333333;", src);
        Assert.Contains("vec3 qa = 0.88 * (1.0 - y);", src);
        Assert.Contains("vec3 qb = 0.6 * (0.1 - y);", src);
        Assert.Contains("vec3 qc = 0.2 * (0.01 - 0.3 * y);", src);
    }

    [Fact]
    public void PortalSubViewportTransfer_MatchesDirectViewInBothFramebufferModes()
    {
        // Under dp_framebuffer = 1 (r_darkplaces_colour 1), the SubViewport shares WorldEnvironment's
        // InverseOutputTable so its resolved RGBA8 texture already stores display value d.
        // Raw sample -> dp_fb(d) = d -> main viewport linear_to_srgb + InverseOutputTable -> d.
        float[] samples = [0.05f, 0.119201f, 0.184582f, 0.234449f, 0.5f, 0.85f];
        foreach (float display in samples)
        {
            float dpFramebufferOut = DpColour.Shown(display);
            Assert.Equal(display, dpFramebufferOut, precision: 4);

            // Decoding with sRGB->linear (what `: source_color` did) darkens every interior tone,
            // and crushes dark-to-mid samples (<= 0.25) to under a quarter of their display value.
            float wrongSourceColor = DpColour.ToLinear(display);
            Assert.True(wrongSourceColor < display,
                $"expected source_color decode to darken display {display}, got {wrongSourceColor}");
            if (display <= 0.25f)
                Assert.True(wrongSourceColor < display * 0.25f,
                    $"expected source_color decode to crush display {display} by >4x, got {wrongSourceColor}");

            // Under dp_framebuffer = 0 (r_darkplaces_colour 0), the SubViewport writes sRGB-encoded
            // display values; dp_fb decodes via ToLinear and the main viewport re-encodes via ToDisplay.
            float linearOut = DpColour.ToDisplay(DpColour.ToLinear(display));
            Assert.Equal(display, linearOut, precision: 4);
        }
    }
}
