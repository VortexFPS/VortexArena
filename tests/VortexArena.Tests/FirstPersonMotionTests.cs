using System.Numerics;
using VortexArena.Common.Physics;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The movement of the first-person view and weapon: crouching, jumping, landing and sway.</summary>
public class FirstPersonMotionTests
{
    private const float Dt = 1f / 60f;

    // ------------------------------------------------------------------------------------------------
    //  Crouching
    // ------------------------------------------------------------------------------------------------

    [Fact]
    public void ACrouchedPlayersEyeIsLower()
    {
        Assert.Equal(35f, PlayerPhysics.ViewOfsFor(false).Z);
        Assert.Equal(20f, PlayerPhysics.ViewOfsFor(true).Z);
    }

    [Fact]
    public void TheEyeGlidesIntoACrouchWithoutAStep()
    {
        var eye = new EyeHeightSmoother();
        Assert.Equal(35f, eye.Step(35f, 0.05f, Dt));
        float last = 35f, fastest = 0f;
        for (int i = 0; i < 30; i++)
        {
            float now = eye.Step(20f, 0.05f, Dt);
            Assert.InRange(now, 20f, last); // down all the way, and never past the end
            fastest = MathF.Max(fastest, last - now);
            last = now;
        }
        Assert.InRange(last, 20f, 20.1f); // there within half a second
        Assert.True(fastest < 2.5f, $"{fastest:F1} units in one frame");
    }

    [Fact]
    public void TheEyeStartsACrouchSoftlyAndTurnsBackHalfway()
    {
        var eye = new EyeHeightSmoother();
        eye.Step(35f, 0.05f, 0.002f);
        float first = 35f - eye.Step(20f, 0.05f, 0.002f), before = eye.Height;
        for (int i = 0; i < 20; i++) { before = eye.Height; eye.Step(20f, 0.05f, 0.002f); }
        float middle = before - eye.Height;
        Assert.True(first < 0.2f * middle, $"starts at {first:F3} a frame, {middle:F3} in the middle");
        // Standing up again in the middle of it bends the path instead of breaking it.
        float turned = eye.Height - eye.Step(35f, 0.05f, 0.002f);
        Assert.InRange(turned, 0.5f * middle, middle);
    }

    [Theory]
    [InlineData(20f)]
    [InlineData(60f)]
    [InlineData(500f)]
    public void ACrouchTakesTheSameTimeAtAnyFrameRate(float fps)
    {
        var eye = new EyeHeightSmoother();
        eye.Step(35f, 0.05f, 1f / fps);
        for (int i = 0; i < (int)(fps * 0.1f + 0.5f); i++) eye.Step(20f, 0.05f, 1f / fps);
        Assert.Equal(20f + 15f * 3f * MathF.Exp(-2f), eye.Height, 1);
    }

    [Fact]
    public void WithoutSmoothingOrAfterAResetTheEyeIsThereAtOnce()
    {
        var eye = new EyeHeightSmoother();
        eye.Step(35f, 0f, Dt);
        Assert.Equal(20f, eye.Step(20f, 0f, Dt));
        eye.Step(35f, 0.05f, Dt);
        eye.Reset();
        Assert.Equal(35f, eye.Step(35f, 0.05f, Dt));
    }

    // ------------------------------------------------------------------------------------------------
    //  Jumping and landing
    // ------------------------------------------------------------------------------------------------

    private static readonly JumpLandView.Settings Shipped = JumpLandView.Settings.FromCvars(0.05f, 3f, 200f);

    // Fall at the given speed, land, and record the view.
    private static List<(float Offset, Vector2 Tilt)> Land(float impact, JumpLandView.Settings settings, float dt = Dt, float side = 0f, bool held = false)
    {
        var view = new JumpLandView();
        for (int i = 0; i < 5; i++) view.Step(new(-impact, side, false, held), settings, dt);
        var seen = new List<(float, Vector2)>();
        for (float t = 0f; t < 1.5f; t += dt)
        {
            view.Step(new(0f, side, true, held), settings, dt);
            seen.Add((view.Offset, view.Tilt));
        }
        return seen;
    }

    [Fact]
    public void AHarderLandingDipsTheViewDeeperUpToALimit()
    {
        float last = 0f;
        foreach (float impact in new[] { 200f, 260f, 400f, 600f, 1200f, 6000f })
        {
            float dip = -Land(impact, Shipped).Min(v => v.Offset);
            Assert.True(dip > last, $"{impact}: {dip:F2}");
            Assert.True(dip < JumpLandView.MaxDip);
            last = dip;
        }
        Assert.InRange(-Land(260f, Shipped).Min(v => v.Offset), 3f, 6f); // an ordinary jump
        Assert.True(Land(60f, Shipped).All(v => MathF.Abs(v.Offset) < 0.01f)); // a step down
    }

    [Fact]
    public void ALandingIsOneSmoothDipThatComesToRest()
    {
        var seen = Land(400f, Shipped, 0.005f);
        int low = seen.FindIndex(v => v.Offset == seen.Min(o => o.Offset));
        Assert.InRange(low * 0.005f, 0.03f, 0.16f);
        for (int i = 1; i < low; i++) Assert.True(seen[i].Offset < seen[i - 1].Offset);
        Assert.True(seen.Max(v => v.Offset) < 0.15f * -seen[low].Offset); // hardly swings over
        Assert.True(MathF.Abs(seen[^1].Offset) < 0.01f && seen[^1].Tilt.Length() < 0.01f);
        // No kink: the speed changes gradually everywhere after the push.
        for (int i = 2; i < seen.Count; i++)
            Assert.True(MathF.Abs(seen[i].Offset - 2f * seen[i - 1].Offset + seen[i - 2].Offset) < 0.1f);
    }

    [Fact]
    public void ALandingNodsAndLeansAFractionOfADegree()
    {
        var right = Land(600f, Shipped, side: 300f);
        var left = Land(600f, Shipped, side: -300f);
        Assert.InRange(right.Max(v => v.Tilt.X), 0.2f, JumpLandView.MaxTilt);
        Assert.InRange(right.Max(v => v.Tilt.Y), 0.1f, JumpLandView.MaxTilt);
        for (int i = 0; i < right.Count; i++) Assert.Equal(right[i].Tilt.Y, -left[i].Tilt.Y, 4);
        Assert.True(Land(9000f, Shipped, side: 9000f).All(v => MathF.Abs(v.Tilt.X) <= JumpLandView.MaxTilt && MathF.Abs(v.Tilt.Y) <= JumpLandView.MaxTilt));
    }

    [Fact]
    public void AJumpSettlesTheViewALittle()
    {
        var view = new JumpLandView();
        view.Step(new(0f, 0f, true, true), Shipped, Dt);
        float low = 0f, up = 0f;
        for (int i = 0; i < 30; i++)
        {
            view.Step(new(260f - 800f * i * Dt, 0f, false, true), Shipped, Dt);
            low = MathF.Min(low, view.Offset);
            up = MathF.Min(up, view.Tilt.X);
        }
        Assert.InRange(low, -2.5f, -0.5f);
        Assert.InRange(up, -0.6f, -0.05f);
        // Walking off a ledge is no jump.
        view.Reset();
        view.Step(new(0f, 0f, true, false), Shipped, Dt);
        view.Step(new(-13f, 0f, false, false), Shipped, Dt);
        Assert.Equal(0f, view.Offset);
    }

    [Fact]
    public void ALandingWhileTheViewStillMovesDoesNotMakeItJump()
    {
        var view = new JumpLandView();
        float last = 0f;
        for (int i = 0; i < 240; i++)
        {
            bool ground = i % 20 == 19; // a landing every third of a second
            view.Step(new(ground ? 0f : -300f, 0f, ground, false), Shipped, Dt);
            Assert.True(MathF.Abs(view.Offset - last) < 2.5f, $"frame {i}: {last:F2} to {view.Offset:F2}");
            Assert.InRange(view.Offset, -JumpLandView.MaxDip, JumpLandView.MaxLift);
            last = view.Offset;
        }
    }

    [Fact]
    public void HoppingAlongDipsTheViewLessEvenWhenNoFrameSeesTheGround()
    {
        Assert.True(Land(260f, Shipped, held: true).Min(v => v.Offset) > 0.8f * Land(260f, Shipped).Min(v => v.Offset));
        var view = new JumpLandView();
        view.Step(new(-250f, 0f, false, true), Shipped, 0.05f);
        view.Step(new(-260f, 0f, false, true), Shipped, 0.05f);
        view.Step(new(240f, 0f, false, true), Shipped, 0.05f);
        Assert.True(view.Offset < -1f, $"{view.Offset:F2}");
    }

    [Fact]
    public void TheBobfallCvarsScaleTheMotion()
    {
        float normal = Land(300f, Shipped).Min(v => v.Offset);
        float half = Land(300f, JumpLandView.Settings.FromCvars(0.025f, 3f, 200f)).Min(v => v.Offset);
        Assert.InRange(half / normal, 0.45f, 0.6f);
        foreach (var off in new[] { JumpLandView.Settings.FromCvars(0f, 3f, 200f), JumpLandView.Settings.FromCvars(0.05f, 0f, 200f) })
            Assert.All(Land(300f, off), v => Assert.Equal((0f, Vector2.Zero), v));
    }

    [Fact]
    public void ATeleportIsNoLanding()
    {
        var view = new JumpLandView();
        view.Step(new(-900f, 0f, false, false), Shipped, Dt);
        view.Teleported();
        view.Step(new(0f, 0f, true, false), Shipped, Dt);
        Assert.Equal(0f, view.Offset);
    }

    [Fact]
    public void ALandingLooksTheSameAtAnyFrameRate()
    {
        float slow = Land(400f, Shipped, 1f / 30f).Min(v => v.Offset), fast = Land(400f, Shipped, 1f / 480f).Min(v => v.Offset);
        Assert.InRange(slow / fast, 0.85f, 1.02f);
    }

    // ------------------------------------------------------------------------------------------------
    //  Weapon sway
    // ------------------------------------------------------------------------------------------------

    private static readonly WeaponSway.Settings NoBob = WeaponSway.Settings.Default with { BobSide = 0f, BobUp = 0f };

    private static WeaponSway.Frame Move(float forward = 0f, float right = 0f, float up = 0f, bool ground = true, bool crouched = false) =>
        new(new Vector3(forward, -right, up), Vector3.Zero, ground, crouched);

    private static WeaponSway Run(WeaponSway.Frame from, WeaponSway.Frame to, float seconds, WeaponSway.Settings? settings = null, float dt = Dt, Action<WeaponSway>? seen = null)
    {
        var sway = new WeaponSway();
        for (int i = 0; i < 60; i++) sway.Step(from, settings ?? NoBob, Dt);
        for (float t = 0f; t < seconds; t += dt)
        {
            sway.Step(to, settings ?? NoBob, dt);
            seen?.Invoke(sway);
        }
        return sway;
    }

    [Fact]
    public void AStandingPlayersWeaponHangsStill()
    {
        var sway = Run(Move(), Move(), 1f, WeaponSway.Settings.Default);
        Assert.True(sway.Offset.Length() < 1e-4f && sway.Angles.Length() < 1e-4f);
    }

    [Fact]
    public void TheWeaponTrailsATurningViewAndCatchesUp()
    {
        var sway = new WeaponSway();
        float yaw = 170f, furthest = 0f, roll = 0f;
        for (int i = 0; i < 20; i++)
        {
            sway.Step(new(Vector3.Zero, new(0f, yaw, 0f), true, false), NoBob, Dt);
            (furthest, roll) = (MathF.Min(furthest, sway.Angles.Y), MathF.Min(roll, sway.Angles.Z));
            yaw += 3f; // to the left, across the 180 degree seam
            if (yaw > 180f) yaw -= 360f;
        }
        Assert.InRange(furthest, -WeaponSway.MaxAngles.Y, -1f); // still pointing to the right of the view
        Assert.True(roll < -0.3f);
        bool over = false;
        for (int i = 0; i < 90; i++)
        {
            sway.Step(new(Vector3.Zero, new(0f, yaw, 0f), true, false), NoBob, Dt);
            over |= sway.Angles.Y > 0.1f;
        }
        Assert.True(over, "a spring swings a little past its rest");
        Assert.True(sway.Angles.Length() < 0.05f);

        // Looking down leaves the muzzle up.
        for (int i = 0; i < 10; i++) sway.Step(new(Vector3.Zero, new(3f * i, yaw, 0f), true, false), NoBob, Dt);
        Assert.True(sway.Angles.X < -0.5f);
    }

    [Fact]
    public void AStrafeTiltsTheWeaponGraduallyAndMirrored()
    {
        float most = 0f, last = 0f;
        var right = Run(Move(), Move(right: 360f), 1.5f, seen: s =>
        {
            most = MathF.Max(most, MathF.Abs(s.Angles.Z - last));
            last = s.Angles.Z;
        });
        Assert.InRange(right.Angles.Z, 0.5f, 4f);
        Assert.True(right.Offset.Y < 0f, "lags behind to the left");
        Assert.True(most < 0.6f, $"{most:F2} degrees in a frame");
        var left = Run(Move(), Move(right: -360f), 1.5f);
        Assert.Equal(right.Angles.Z, -left.Angles.Z, 3);
        Assert.Equal(right.Offset.Y, -left.Offset.Y, 3);
    }

    [Fact]
    public void StartsAndStopsPushTheWeaponTheOtherWay()
    {
        float back = 0f, ahead = 0f;
        Run(Move(), Move(forward: 360f), 0.6f, seen: s => back = MathF.Min(back, s.Inertia.X));
        Run(Move(forward: 360f), Move(), 0.6f, seen: s => ahead = MathF.Max(ahead, s.Inertia.X));
        Assert.True(back < -0.3f, $"{back:F2}");
        Assert.True(ahead > 0.3f, $"{ahead:F2}");
        // At an even run nothing pushes any more.
        Assert.True(MathF.Abs(Run(Move(), Move(forward: 360f), 3f).Inertia.X) < 0.02f);
    }

    [Fact]
    public void TheWeaponHangsLowOnTheWayUpAndFloatsOnTheWayDown()
    {
        Assert.True(Run(Move(), Move(up: 260f, ground: false), 0.3f).Offset.Z < -0.3f);
        Assert.True(Run(Move(ground: false), Move(up: -300f, ground: false), 0.3f).Offset.Z > 0.3f);
        float low = 0f;
        var landed = Run(Move(up: -400f, ground: false), Move(), 1.5f, seen: s => low = MathF.Min(low, s.Offset.Z));
        Assert.True(low < -0.5f, $"a landing takes it down only {low:F2}");
        Assert.True(MathF.Abs(landed.Offset.Z) < 0.05f);
    }

    [Fact]
    public void ACrouchTucksTheWeaponInTowardTheHandThatHoldsIt()
    {
        var right = Run(Move(), Move(crouched: true), 1.5f);
        var left = Run(Move(), Move(crouched: true), 1.5f, NoBob with { Hand = -1f });
        Assert.InRange(right.Angles.Z, -6f, -2f);
        Assert.Equal(right.Angles.Z, -left.Angles.Z, 3);
        Assert.True(right.Offset.X < -0.3f && right.Offset.Z < -0.3f);
        Assert.True(Run(Move(crouched: true), Move(), 1.5f).Angles.Length() < 0.05f);
    }

    [Fact]
    public void TheBobIsAFigureOfEight()
    {
        var settings = WeaponSway.Settings.Default with { Follow = 0f, Lean = 0f };
        var path = new List<Vector3>();
        Run(Move(forward: 360f), Move(forward: 360f), 4f, settings, 1f / 240f, s => path.Add(s.Offset));
        int Crossings(Func<Vector3, float> axis)
        {
            float middle = path.Average(axis);
            int n = 0;
            for (int i = 1; i < path.Count; i++)
                if (axis(path[i - 1]) - middle < 0f != axis(path[i]) - middle < 0f) n++;
            return n;
        }
        int side = Crossings(p => p.Y), up = Crossings(p => p.Z);
        Assert.InRange(side, 8, 16);
        Assert.InRange(up, 2 * side - 2, 2 * side + 2);
        // A walk is slower and smaller, and in the air there are no steps.
        float Reach(WeaponSway.Frame f) { float m = 0f; Run(f, f, 3f, settings, seen: s => m = MathF.Max(m, s.Offset.Length())); return m; }
        Assert.True(Reach(Move(forward: 150f)) < 0.7f * Reach(Move(forward: 360f)));
        Assert.True(Reach(Move(forward: 360f, ground: false)) < 0.01f);
    }

    [Fact]
    public void NothingTakesTheWeaponOutOfReachOrBreaksIt()
    {
        var sway = new WeaponSway();
        var dice = new Random(4);
        for (int i = 0; i < 3000; i++)
        {
            float R(float most) => most * (2f * dice.NextSingle() - 1f);
            var f = new WeaponSway.Frame(new(R(4000f), R(4000f), R(3000f)), new(R(89f), R(180f), 0f), dice.Next(2) == 0, dice.Next(2) == 0);
            if (i % 97 == 0) f = f with { Velocity = new(float.NaN) };
            sway.Step(f, WeaponSway.Settings.Default, i % 50 == 0 ? 2f : 0.001f + 0.03f * dice.NextSingle());
            Vector3 o = Vector3.Abs(sway.Offset), a = Vector3.Abs(sway.Angles);
            Assert.True(o.X <= WeaponSway.MaxOffset.X && o.Y <= WeaponSway.MaxOffset.Y && o.Z <= WeaponSway.MaxOffset.Z, $"{i}: {o}");
            Assert.True(a.X <= WeaponSway.MaxAngles.X && a.Y <= WeaponSway.MaxAngles.Y && a.Z <= WeaponSway.MaxAngles.Z, $"{i}: {a}");
        }
    }

    [Fact]
    public void EveryPartCanBeSwitchedOff()
    {
        var off = new WeaponSway.Settings { BobSpeed = 1f, Hand = 1f };
        var sway = Run(Move(), Move(300f, 200f, 100f, false, true), 0.5f, off);
        Assert.Equal(Vector3.Zero, sway.Offset);
        Assert.Equal(Vector3.Zero, sway.Angles);
    }

    [Fact]
    public void ATeleportDoesNotThrowTheWeapon()
    {
        var sway = Run(Move(), Move(), 0.5f);
        sway.Teleported();
        sway.Step(new(Vector3.Zero, new(0f, 150f, 0f), true, false), NoBob, Dt);
        Assert.True(sway.Angles.Length() < 0.01f);
    }

    [Fact]
    public void TheSwayHardlyDependsOnTheFrameRate()
    {
        foreach (float seconds in new[] { 0.1f, 0.2f, 0.4f })
        {
            var slow = Run(Move(), Move(300f, 250f), seconds - 0.001f, dt: 1f / 30f);
            var fast = Run(Move(), Move(300f, 250f), seconds - 0.001f, dt: 1f / 480f);
            Assert.True(Vector3.Distance(slow.Offset, fast.Offset) < 0.12f, $"{seconds}: {slow.Offset} {fast.Offset}");
            Assert.True(Vector3.Distance(slow.Angles, fast.Angles) < 0.35f, $"{seconds}: {slow.Angles} {fast.Angles}");
        }
    }
}
