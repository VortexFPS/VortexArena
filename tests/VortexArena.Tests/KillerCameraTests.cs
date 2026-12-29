using System.Numerics;
using VortexArena.Common.Math;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Materials;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The view after a death: it turns to the killer and follows them, and their outline comes and goes.</summary>
public class KillerCameraTests
{
    private const float Frame = 1f / 60f;

    private static Vector3 Forward(KillerCamera camera)
    {
        QMath.AngleVectors(camera.Angles, out Vector3 forward, out _, out _);
        return forward;
    }

    private static float Degrees(Vector3 a, Vector3 b)
        => MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b)), -1f, 1f)) * QMath.Rad2Deg;

    private static void Run(KillerCamera camera, float seconds, Vector3? killer, bool inSight, float step = Frame)
    {
        for (float t = 0f; t < seconds - step * 0.5f; t += step) camera.Update(step, Vector3.Zero, killer, inSight);
    }

    [Theory]
    [InlineData(500, 0, 0)]       // straight ahead
    [InlineData(0, 500, 60)]
    [InlineData(-500, 0, 0)]      // exactly behind: every way round is as short
    [InlineData(-300, -300, 200)]
    [InlineData(1, 0, 900)]       // nearly overhead
    [InlineData(0, 20, -700)]     // nearly below
    public void TheViewLeavesTheDeathAngleGentlyAndEndsOnTheKiller(float x, float y, float z)
    {
        var killer = new Vector3(x, y, z);
        var camera = new KillerCamera();
        camera.Begin(3, new Vector3(0f, 0f, 35f));
        Assert.Equal(Vector3.Zero, camera.Angles); // the roll of a dying view is dropped, the direction kept
        float total = Degrees(Forward(camera), killer), before = total, fastest = 0f;
        for (int i = 0; i < 180; i++)
        {
            Vector3 was = Forward(camera);
            camera.Update(Frame, Vector3.Zero, killer, true);
            float turned = Degrees(was, Forward(camera)), left = Degrees(Forward(camera), killer);
            if (i == 0) Assert.True(turned < 0.1f, $"the first frame jumped {turned} degrees");
            Assert.True(left <= before + 0.1f, "turned away from the killer");
            fastest = MathF.Max(fastest, turned);
            before = left;
        }
        Assert.True(before < 0.5f, $"{before} degrees off after three seconds");
        Assert.True(fastest <= total * 0.12f + 0.1f, $"one frame turned {fastest} of {total} degrees");
    }

    [Fact]
    public void ItKeepsUpWithARunningKiller()
    {
        var camera = new KillerCamera();
        camera.Begin(3, new Vector3(0f, 90f, 0f));
        float worst = 0f;
        for (int i = 0; i < 300; i++)
        {
            var killer = new Vector3(600f, -400f + i * 400f * Frame, 0f);
            camera.Update(Frame, Vector3.Zero, killer, true);
            if (i > 120) worst = MathF.Max(worst, Degrees(Forward(camera), killer));
        }
        Assert.True(worst < 8f, $"fell {worst} degrees behind");
    }

    [Fact]
    public void AKillerWithNoPositionLeavesTheViewWhereItIs()
    {
        var camera = new KillerCamera();
        camera.Begin(3, new Vector3(0f, 90f, 0f));
        Run(camera, 1f, new Vector3(500f, 0f, 0f), true);
        Vector3 angles = camera.Angles;
        Run(camera, 1f, null, true);
        Assert.Equal(angles, camera.Angles);
        camera.Update(Frame, Vector3.Zero, Vector3.Zero, true); // standing inside the camera
        Assert.Equal(angles, camera.Angles);
    }

    [Fact]
    public void TheSameTurnAtAnyFrameRateAndSlowerInSlowMotion()
    {
        var killer = new Vector3(-100f, 500f, 100f);
        KillerCamera After(float seconds, float step)
        {
            var camera = new KillerCamera();
            camera.Begin(3, Vector3.Zero);
            Run(camera, seconds, killer, true, step);
            return camera;
        }
        Assert.True(Degrees(Forward(After(0.5f, 1f / 30f)), Forward(After(0.5f, 1f / 240f))) < 1.5f);
        // slowmo 0.5: half the match time in the same real time.
        Assert.True(Degrees(Forward(After(0.25f, 1f / 120f)), killer) > Degrees(Forward(After(0.5f, 1f / 120f)), killer) + 5f);
        // Nothing moves while the match is paused.
        KillerCamera paused = After(0.25f, 1f / 60f);
        Vector3 angles = paused.Angles;
        paused.Update(0f, Vector3.Zero, killer, true);
        Assert.Equal(angles, paused.Angles);
    }

    [Fact]
    public void TheOutlineFadesBehindAWallAndComesBackQuickly()
    {
        var killer = new Vector3(500f, 0f, 0f);
        var camera = new KillerCamera { HighlightSeconds = 60f };
        camera.Begin(3, Vector3.Zero);
        Assert.Equal(0f, camera.Highlight);
        Run(camera, 0.25f, killer, true);
        Assert.Equal(1f, camera.Highlight, 3);

        Run(camera, 1f, killer, false);
        Assert.InRange(camera.Highlight, 0.45f, 0.55f);
        Run(camera, 1.1f, killer, false);
        Assert.Equal(0f, camera.Highlight);
        Assert.True(camera.Highlighting); // dark, but watching for them

        Run(camera, 0.2f, killer, true);
        Assert.Equal(1f, camera.Highlight, 3);
        Assert.InRange(KillerCamera.HideSeconds, 1.5f, 2.5f);
        Assert.True(KillerCamera.ShowSeconds < KillerCamera.HideSeconds / 5f);
    }

    [Fact]
    public void TrackingEasesOffWithTheOutlineThenHoldsUntilSightReturns()
    {
        var camera = new KillerCamera { HighlightSeconds = 10f };
        camera.Begin(3, Vector3.Zero);
        Run(camera, 1f, Vector3.UnitX * 500f, true);
        var side = Vector3.UnitY * 500f;
        Run(camera, 1.8f, Vector3.UnitX * 500f, false);
        camera.Update(Frame, Vector3.Zero, side, false);
        Assert.InRange(camera.Angles.Y, 0.1f, 1.5f); // full tracking would turn about ten degrees
        Run(camera, 0.3f, side, false);
        Assert.Equal(0f, camera.Highlight);
        Vector3 held = camera.Angles;
        Run(camera, 1f, -side, false);
        Assert.Equal(held, camera.Angles);
        Run(camera, 1f, -side, true);
        Assert.True(Degrees(Forward(camera), -side) < 1f);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(1f)]
    public void WithNoOutlineOnlyVisibleKillersAreTracked(float duration)
    {
        var camera = new KillerCamera { HighlightSeconds = duration };
        camera.Begin(3, Vector3.Zero);
        Run(camera, 1.1f, Vector3.UnitX * 500f, true);
        Run(camera, 1f, Vector3.UnitY * 500f, false);
        Assert.Equal(Vector3.Zero, camera.Angles);
        Run(camera, 1f, Vector3.UnitY * 500f, true);
        Assert.True(Degrees(Forward(camera), Vector3.UnitY) < 1f);
        Assert.Equal(0f, camera.Highlight);
    }

    [Fact]
    public void AKillerHiddenFromTheStartIsLitForAMoment()
    {
        var camera = new KillerCamera();
        camera.Begin(3, Vector3.Zero);
        Run(camera, 0.2f, new Vector3(500f, 0f, 0f), false);
        Assert.True(camera.Highlight > 0.9f);
        Run(camera, 2.2f, new Vector3(500f, 0f, 0f), false);
        Assert.Equal(0f, camera.Highlight);
    }

    [Fact]
    public void TheOutlineEndsAfterItsTimeAndTheNameStays()
    {
        var killer = new Vector3(500f, 0f, 0f);
        var camera = new KillerCamera();
        Assert.InRange(camera.HighlightSeconds, 3f, 4f);
        camera.Begin(3, Vector3.Zero);
        Run(camera, 3.75f, killer, true);
        Assert.InRange(camera.Highlight, 0.4f, 0.6f);
        Run(camera, 0.3f, killer, true);
        Assert.False(camera.Highlighting);
        Assert.Equal(0f, camera.Highlight);
        Assert.Equal(1f, camera.Banner);
        Assert.True(camera.Active);
    }

    [Fact]
    public void RespawningEndsAllOfItAtOnce()
    {
        var camera = new KillerCamera();
        camera.Begin(3, Vector3.Zero);
        Run(camera, 1f, new Vector3(500f, 0f, 0f), true);
        camera.Reset();
        Assert.False(camera.Active);
        Assert.Equal(0f, camera.Highlight);
        Assert.Equal(0f, camera.Banner);
        camera.Update(Frame, Vector3.Zero, new Vector3(500f, 0f, 0f), true);
        Assert.Equal(0f, camera.Age);
    }

    [Theory]
    [InlineData(1, 7)]
    [InlineData(255, 0)]
    [InlineData(40000, -1)]
    public void TheServersMessageSurvivesTheWire(int killer, int weapon)
    {
        var writer = new BitWriter();
        KilledByWire.Write(writer, new KilledBy(killer, weapon));
        byte[] bytes = writer.WrittenSpan.ToArray();
        var reader = new BitReader(bytes);
        Assert.Equal(new KilledBy(killer, weapon), KilledByWire.Read(ref reader));
        var cut = new BitReader(bytes.AsSpan(0, bytes.Length - 1));
        Assert.Null(KilledByWire.Read(ref cut));
    }

    [Fact]
    public void NobodyIsNotAKiller()
    {
        var writer = new BitWriter();
        KilledByWire.Write(writer, new KilledBy(0, 3));
        var reader = new BitReader(writer.WrittenSpan.ToArray());
        Assert.Null(KilledByWire.Read(ref reader));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOutlineShowsThroughWallsAndDrawsEachPixelOnce(bool line)
    {
        string code = KillerOutlineShaderGen.Code(line);
        string modes = code.Split('\n').Single(l => l.StartsWith("render_mode", StringComparison.Ordinal));
        Assert.Contains("depth_test_disabled", modes);
        Assert.Contains("depth_draw_never", modes);
        Assert.Contains("unshaded", modes);
        Assert.Contains("shadows_disabled", modes);
        // Marked where drawn, and not drawn where marked: overlapping parts do not add up.
        Assert.Contains($"stencil_mode read, write, compare_not_equal, {KillerOutlineShaderGen.StencilMark};", code);
        Assert.Contains("ALPHA = ", code);
        Assert.Contains("strength", code);
        Assert.DoesNotContain("TIME", code);
        Assert.DoesNotContain("discard", code);
        Assert.Equal(line, code.Contains("VIEWPORT_SIZE", StringComparison.Ordinal));
    }

    [Fact]
    public void TheWashOfTheWholeFigureIsDrawnBeforeAnyLine()
    {
        Assert.True(KillerOutlineShaderGen.WashPriority < KillerOutlineShaderGen.LinePriority);
        Assert.True(KillerOutlineShaderGen.WashPriority > SilhouetteFadeShaderGen.BlendedPriority);
        Assert.InRange(KillerOutlineShaderGen.LinePriority, -128, 127);
    }

    [Fact]
    public void TheNewPerFrameWorkIsOnTheProfilersList()
    {
        string profiler = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "client", "FrameProfiler.cs"));
        Assert.Contains("\"ng.killcam\"", profiler);
        Assert.Contains("\"cw.killer\"", profiler);
    }
}
