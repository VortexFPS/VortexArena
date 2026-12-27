using System.Numerics;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Regression tests for native-mode spectating viewmodel sway inputs (<see cref="SpectateViewStateSmoother"/>):
/// smooth velocity filtering, smoothed angle/OnGround passthrough, and clean discontinuity resets on
/// target switches, teleports, and spectate exit.
/// </summary>
public sealed class NativeSpectateViewStateTests
{
    [Fact]
    public void SmoothsDiscreteVelocitySteps_PassesAnglesAndOnGround_AndNeverSpikes()
    {
        SpectateViewStateSmoother smoother = new();

        // First frame entering spectate on target 2: signals cut and starts at zero velocity.
        bool cut0 = smoother.Update(
            targetNetId: 2,
            interpolatedOrigin: new Vector3(0, 0, 0),
            viewAnglesQuake: new Vector3(5, 45, 0),
            sampledVelocity: new Vector3(320, 0, 0),
            onGround: true,
            teleportedFlag: false,
            dt: 1f / 240f);
        Assert.True(cut0);
        Assert.True(smoother.Active);
        Assert.Equal(Vector3.Zero, smoother.VelocityQuake);
        Assert.Equal(new Vector3(5, 45, 0), smoother.ViewAnglesQuake);
        Assert.True(smoother.OnGround);

        // Simulate 60 high-FPS render frames (240 Hz) with a constant 320 u/s forward velocity:
        // VelocityQuake must rise smoothly and monotonically toward 320 without overshooting or stepping backwards.
        float prevVx = 0f;
        for (int i = 1; i <= 60; i++)
        {
            float dt = 1f / 240f;
            bool cut = smoother.Update(
                targetNetId: 2,
                interpolatedOrigin: new Vector3(i * 320f * dt, 0, 0),
                viewAnglesQuake: new Vector3(5, 45 + i * 0.25f, 0),
                sampledVelocity: new Vector3(320, 0, 0),
                onGround: i < 40,
                teleportedFlag: false,
                dt: dt);
            Assert.False(cut);
            Assert.True(smoother.VelocityQuake.X > prevVx, $"expected monotonic ramp at frame {i}: prev={prevVx}, cur={smoother.VelocityQuake.X}");
            Assert.InRange(smoother.VelocityQuake.X, 0f, 320.01f);
            Assert.Equal(i < 40, smoother.OnGround);
            Assert.Equal(45f + i * 0.25f, smoother.ViewAnglesQuake.Y, 3);
            prevVx = smoother.VelocityQuake.X;
        }
        Assert.True(prevVx > 300f, $"expected velocity to converge near 320 after 250 ms, got {prevVx}");
    }

    [Fact]
    public void ResetsCleanlyOnTargetSwitch_TeleportFlagEdge_OriginJump_AngleSnap_AndExit()
    {
        SpectateViewStateSmoother smoother = new();
        const float dt = 1f / 120f;

        // Seed and ramp up velocity on target 2.
        Assert.True(smoother.Update(2, new Vector3(0, 0, 0), new Vector3(0, 10, 0), new Vector3(400, 0, 0), true, false, dt));
        for (int i = 1; i <= 30; i++)
            Assert.False(smoother.Update(2, new Vector3(i * 400f * dt, 0, 0), new Vector3(0, 10, 0), new Vector3(400, 0, 0), true, false, dt));
        Assert.True(smoother.VelocityQuake.X > 300f);

        // 1. Target switch (2 -> 3): zeroes velocity and signals cut for NotifyTeleported().
        Assert.True(smoother.Update(3, new Vector3(500, 500, 0), new Vector3(0, 180, 0), new Vector3(0, 500, 0), false, false, dt));
        Assert.Equal(3, smoother.TargetNetId);
        Assert.Equal(Vector3.Zero, smoother.VelocityQuake);
        Assert.Equal(new Vector3(0, 180, 0), smoother.ViewAnglesQuake);
        Assert.False(smoother.OnGround);

        // Ramp velocity on target 3.
        for (int i = 1; i <= 20; i++)
            Assert.False(smoother.Update(3, new Vector3(500, 500 + i * 500f * dt, 0), new Vector3(0, 180, 0), new Vector3(0, 500, 0), true, false, dt));
        Assert.True(smoother.VelocityQuake.Y > 300f);

        // 2. Teleported flag rising edge fires ONCE even if multiple high-FPS render frames observe the same snapshot flag.
        Assert.True(smoother.Update(3, new Vector3(520, 600, 0), new Vector3(0, 185, 0), new Vector3(0, 500, 0), true, teleportedFlag: true, dt));
        Assert.Equal(Vector3.Zero, smoother.VelocityQuake);
        Assert.False(smoother.Update(3, new Vector3(520, 604, 0), new Vector3(0, 185, 0), new Vector3(0, 500, 0), true, teleportedFlag: true, dt));
        Assert.True(smoother.VelocityQuake.Y > 0f);

        // Clear flag, then test >1000u origin jump discontinuity.
        Assert.False(smoother.Update(3, new Vector3(520, 608, 0), new Vector3(0, 185, 0), new Vector3(0, 500, 0), true, teleportedFlag: false, dt));
        Assert.True(smoother.Update(3, new Vector3(2500, 608, 0), new Vector3(0, 185, 0), new Vector3(0, 500, 0), true, teleportedFlag: false, dt));
        Assert.Equal(Vector3.Zero, smoother.VelocityQuake);

        // 3. Large (>90 deg) angle snap triggers discontinuity reset.
        Assert.False(smoother.Update(3, new Vector3(2500, 612, 0), new Vector3(0, 190, 0), new Vector3(0, 500, 0), true, false, dt));
        Assert.True(smoother.Update(3, new Vector3(2500, 616, 0), new Vector3(0, 20, 0), new Vector3(0, 500, 0), true, false, dt));
        Assert.Equal(Vector3.Zero, smoother.VelocityQuake);

        // 4. Leaving spectate (targetNetId == 0) resets Active and signals cut once.
        Assert.True(smoother.Update(0, Vector3.Zero, Vector3.Zero, Vector3.Zero, false, false, dt));
        Assert.False(smoother.Active);
        Assert.False(smoother.Update(0, Vector3.Zero, Vector3.Zero, Vector3.Zero, false, false, dt));
    }

    [Fact]
    public void DerivesVelocityFromInterpolatedOrigin_WhenSampledVelocityIsZero()
    {
        SpectateViewStateSmoother smoother = new();
        const float dt = 0.01f;

        Assert.True(smoother.Update(4, new Vector3(0, 0, 0), Vector3.Zero, Vector3.Zero, true, false, dt));
        for (int i = 1; i <= 25; i++)
            Assert.False(smoother.Update(4, new Vector3(i * 4f, 0, 0), Vector3.Zero, Vector3.Zero, true, false, dt));

        // 4 units per 0.01 s = 400 u/s derived smoothly.
        Assert.InRange(smoother.VelocityQuake.X, 350f, 401f);
    }
}
