using System;
using System.IO;
using System.Numerics;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>What a spectator's camera moves with (<see cref="SpectateViewStateSmoother.FirstPersonMotion"/>).</summary>
public class SpectatedViewMotionTests
{
    private const float Dt = 1f / 144f, Gravity = 800f;

    private static SpectateViewStateSmoother Running()
    {
        var smoother = new SpectateViewStateSmoother();
        for (int i = 0; i < 60; i++)
            smoother.Update(2, new Vector3(i * 320f * Dt, 0, 0), Vector3.Zero, new Vector3(320, 0, 0), true, false, Dt);
        return smoother;
    }

    [Fact]
    public void Eyes_of_a_living_player_move_with_them()
    {
        SpectateViewStateSmoother smoother = Running();
        (Vector3 velocity, bool ground) = smoother.FirstPersonMotion(alive: true, firstPerson: true);
        Assert.Equal(smoother.VelocityQuake, velocity);
        Assert.True(velocity.X > 300f);
        Assert.True(ground);
    }

    [Theory]
    [InlineData(false, true)]  // a corpse
    [InlineData(true, false)]  // an orbiting camera
    [InlineData(false, false)]
    public void Any_other_camera_is_at_rest(bool alive, bool firstPerson)
        => Assert.Equal((Vector3.Zero, false), Running().FirstPersonMotion(alive, firstPerson));

    [Fact]
    public void Free_observer_is_at_rest()
    {
        SpectateViewStateSmoother smoother = Running();
        smoother.Reset();
        Assert.Equal((Vector3.Zero, false), smoother.FirstPersonMotion(true, true));
    }

    /// <summary>A jump as a spectator receives it: the ground flag from the newest snapshot, the velocity
    /// interpolated a tenth of a second behind it.</summary>
    [Fact]
    public void Jump_lifts_the_view_and_the_landing_dips_it()
    {
        const float jump = 270f, lag = 0.1f, air = 2f * jump / Gravity;
        var smoother = new SpectateViewStateSmoother();
        var view = new JumpLandView();
        var settings = new JumpLandView.Settings(1f, 1f, 200f);
        static float Rise(float t) => t is > 0f and < air ? jump - Gravity * t : 0f;

        float inAir = 0f, landed = 0f;
        for (float t = -0.5f; t < air + 1f; t += Dt)
        {
            bool onGround = t is <= 0f or >= air;
            smoother.Update(2, new Vector3(0, 0, 0), Vector3.Zero, new Vector3(0, 0, Rise(t - lag)), onGround, false, Dt);
            (Vector3 velocity, bool ground) = smoother.FirstPersonMotion(true, true);
            view.Step(new JumpLandView.Frame(velocity.Z, 0f, ground, false), settings, Dt);
            if (t < air) inAir = MathF.Max(inAir, MathF.Abs(view.Offset));
            else landed = MathF.Min(landed, view.Offset);
        }
        Assert.True(inAir > 0.5f, $"the jump moved the view by {inAir}");
        Assert.True(landed < -0.5f, $"the landing moved the view by {landed}");
    }

    [Fact]
    public void Walking_off_a_ledge_leaves_the_ground_soon()
    {
        SpectateViewStateSmoother smoother = Running();
        float fall = 0f, time = 0f;
        while (smoother.FirstPersonMotion(true, true).OnGround && time < 1f)
        {
            time += Dt;
            fall -= Gravity * Dt;
            smoother.Update(2, new Vector3(320, 0, 0), Vector3.Zero, new Vector3(320, 0, fall), false, false, Dt);
        }
        Assert.InRange(time, 0f, 0.3f);
    }

    [Fact]
    public void Follow_camera_uses_it()
    {
        string source = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "net", "NetGame.cs"));
        Assert.Contains(".FirstPersonMotion(", source);
    }
}
