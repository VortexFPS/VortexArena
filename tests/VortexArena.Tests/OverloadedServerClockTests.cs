using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// A server that cannot keep up leaves time out of its world. Its clients live through that time all the same, so the
/// limits on what they send must not count them as running fast.
/// </summary>
[Collection("GlobalState")]
public class OverloadedServerClockTests
{
    private const float Frame = 1f / 125f;

    private static SimulationLoop NewSim()
    {
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new Vector3(-512, -512, -64), new Vector3(512, 512, 0), SuperContents.Solid));
        world.BuildGrid();
        var services = new EngineServices(world);
        GameInit.Boot(services);
        return new SimulationLoop(services, world);
    }

    /// <summary>World time and real time of a server that is given <paramref name="share"/> of the ticks it needs.</summary>
    private static IEnumerable<(double World, double Client)> Overloaded(double share, float seconds)
    {
        double lost = 0;
        for (double real = 0; real < seconds; real += Frame)
        {
            lost += Frame * (1 - share);
            yield return (100 + real - lost, 100 + real);
        }
    }

    [Fact]
    public void TimeLost_CountsAllOfALongStall()
    {
        SimulationLoop sim = NewSim();
        sim.BacklogDropSeconds = 0.1f;
        float start = sim.Time;
        sim.Advance(2f);
        for (int i = 0; i < 40; i++)
            sim.Advance(0f);
        Assert.InRange(sim.Time - start + sim.TimeLostSeconds, 2 - 0.02, 2.001);
    }

    [Fact]
    public void WeaponClock_OfAnHonestPlayer_IsNeverCut()
    {
        int Cuts(bool countLost)
        {
            var player = new Entity();
            int cuts = 0;
            double last = double.NaN;
            foreach (var (world, client) in Overloaded(0.7, 20f))
            {
                WeaponTime.Advance(player, Frame, countLost ? client : world);
                if (!double.IsNaN(last) && System.Math.Abs(player.WeaponClock - last - Frame) > 1e-6)
                    cuts++;
                last = player.WeaponClock;
            }
            return cuts;
        }
        Assert.Equal(0, Cuts(countLost: true));
        Assert.True(Cuts(countLost: false) > 10); // what it did against the world's time
    }

    [Fact]
    public void TimersMoveWithThePlayer_BetweenTheClocks()
    {
        NewSim();
        float world = Api.Clock.Time;
        var player = new Entity();
        WeaponSlotState slot = player.WeaponState(new WeaponSlot(0));
        slot.AttackFinished = world + 1f;
        slot.StowedAttackFinished = [0f, world + 2f]; // weapons that are not in hand

        WeaponTime.Advance(player, 0f, world + 30.0);
        Assert.Equal(1f, slot.AttackFinished - WeaponTime.Now(player), 3);
        Assert.Equal(2f, slot.StowedAttackFinished[1] - WeaponTime.Now(player), 3);
        WeaponTime.Release(player);
        Assert.Equal(1f, slot.AttackFinished - WeaponTime.Now(player), 3);
        Assert.Equal(2f, slot.StowedAttackFinished[1] - WeaponTime.Now(player), 3);
        Assert.Equal(0f, slot.StowedAttackFinished[0]);
        Assert.Equal(0f, slot.ShotgunPrimaryTime); // never ran
    }

    [Theory]
    [InlineData(1f, false)]
    [InlineData(1.3f, true)]
    public void AntiCheat_TellsAnOverloadedServerFromAFastClient(float clientSpeed, bool caught)
    {
        NewSim();
        var antiCheat = new AntiCheat();
        var player = new Player();
        antiCheat.Init(player, 100f);
        foreach (var (world, client) in Overloaded(0.7, 20f))
        {
            Vector3 angles = default;
            float forward = 1f, side = 0f, up = 0f, dt = Frame * clientSpeed;
            antiCheat.SanitizeAndTrackInput(player, ref angles, ref forward, ref side, ref up, ref dt, (float)client,
                0.0005f, 0.1f, enforceClockBudget: true);
            antiCheat.Physics(player, new MovementInput { FrameTime = dt }, (float)world, dt, dt, 1f, client - world);
        }
        Assert.Equal(caught, antiCheat.EvaluateDeterministicViolations(player).ClockBudgetExceededCount > 0);
        if (!caught)
            Assert.InRange(antiCheat.Of(player).SpeedhackM1.Evaluate(), 0.9, 1.01);
    }
}
