using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public class ThirdPersonMuzzleTests
{
    private static readonly Vector3 Muzzle = new(60, -10, 30);

    [Fact]
    public void ARunnersRocketLeavesTheBarrelAndJoinsItsTruePathWithoutFlyingBackwards()
    {
        // The server spawned it 45 units behind the gun of a player running along +X at 450 with a 100 ms round trip.
        Vector3 spawn = new(15, 0, 35), velocity = new(1300, 0, 0);
        Vector3 offset = ThirdPersonMuzzle.ProjectileOffset(Muzzle, spawn);
        float blend = ThirdPersonMuzzle.BlendTime(offset, velocity.Length());
        Assert.Equal(Muzzle, spawn + offset);

        Vector3 last = Muzzle;
        for (float t = 0.004f; t < 0.5f; t += 0.004f)
        {
            Vector3 drawn = spawn + velocity * t + ThirdPersonMuzzle.OffsetAt(offset, t, blend);
            Assert.True(drawn.X > last.X, $"went backwards at {t}");
            last = drawn;
        }
        Assert.Equal(Vector3.Zero, ThirdPersonMuzzle.OffsetAt(offset, blend, blend));
    }

    [Theory]
    [InlineData(20f)]
    [InlineData(900f)]
    [InlineData(6000f)]
    public void TheOffsetFadesWithinItsBounds(float speed)
    {
        float blend = ThirdPersonMuzzle.BlendTime(new Vector3(50, 0, 0), speed);
        Assert.InRange(blend, ThirdPersonMuzzle.MinBlendTime, ThirdPersonMuzzle.MaxBlendTime);
        Assert.Equal(50f, ThirdPersonMuzzle.OffsetAt(new Vector3(50, 0, 0), 0f, blend).X);
        Assert.InRange(ThirdPersonMuzzle.OffsetAt(new Vector3(50, 0, 0), blend * 0.5f, blend).X, 24.9f, 25.1f);
    }

    [Fact]
    public void AShotFarFromTheGunIsLeftAlone()
    {
        Vector3 beyondAPortal = Muzzle + new Vector3(ThirdPersonMuzzle.MaxShift + 1, 0, 0);
        Assert.Equal(Vector3.Zero, ThirdPersonMuzzle.ProjectileOffset(Muzzle, beyondAPortal));
        Assert.Equal(beyondAPortal, ThirdPersonMuzzle.BurstOrigin(Muzzle, beyondAPortal));
        Assert.Equal(beyondAPortal, ThirdPersonMuzzle.BeamStart(Muzzle, beyondAPortal, new Vector3(4000, 0, 0)));
        Assert.Equal(Muzzle, ThirdPersonMuzzle.BurstOrigin(Muzzle, Muzzle + Vector3.UnitY * 20));
    }

    [Fact]
    public void ABeamStartsAtTheBarrelAndEndsWhereItHit()
    {
        Vector3 start = new(12, 0, 35), end = new(900, 0, 35);
        Assert.Equal(Muzzle, ThirdPersonMuzzle.BeamStart(Muzzle, start, end));
        // The barrel pokes through the wall the shot stopped at.
        Assert.Equal(start, ThirdPersonMuzzle.BeamStart(Muzzle, start, new Vector3(30, 0, 35)));

        Vector3[] arc = [start, new(300, 40, 35), end];
        Vector3[] moved = ThirdPersonMuzzle.BeamPath(Muzzle, arc);
        Assert.Equal(Muzzle, moved[0]);
        Assert.Equal(end, moved[2]);
        Assert.Equal(arc[1] + (Muzzle - start) * 0.5f, moved[1]);
        Assert.Equal(new Vector3(12, 0, 35), arc[0]); // the decoded event is shared, never edited in place
    }

    [Theory]
    [InlineData("vortex", "VORTEX_BEAM")]
    [InlineData("vaporizer", "VAPORIZER_BEAM")]
    public void BeamsNameTheShooterSoOnlyTheirOwnViewMovesThem(string weapon, string effect)
    {
        var previousServices = Api.Services;
        var previousSink = EffectEmitter.Sink;
        var captured = new EffectEmitter.RecordingSink();
        try
        {
            var world = new GameWorld(new CollisionWorld()) { MapName = "stormkeep" };
            world.Boot("dm");
            EffectEmitter.Sink = captured;
            var shooter = new Player { Flags = EntFlags.Client };
            EffectEmitter.EmitShot(Effects.ByName(effect), shooter, Vector3.Zero, new Vector3(500, 0, 0));
            Assert.NotNull(Weapons.ByName(weapon));
            EffectRequest beam = Assert.Single(captured.Log);
            Assert.Same(shooter, beam.ShotOwner);
            Assert.Null(beam.Except);
            // The flag is added per recipient by the server; the shared record must not carry it.
            Assert.Equal(0, EffectNetProtocol.Encode(beam)![12] & EffectNetProtocol.NetOwnShot);
        }
        finally
        {
            EffectEmitter.Sink = previousSink;
            Api.Services = previousServices;
        }
    }

    [Fact]
    public void BulletTracersNameTheShooter()
    {
        var previousServices = Api.Services;
        var previousSink = EffectEmitter.Sink;
        var captured = new EffectEmitter.RecordingSink();
        try
        {
            var world = new GameWorld(new CollisionWorld()) { MapName = "stormkeep" };
            world.Boot("dm");
            EffectEmitter.Sink = captured;
            var shooter = new Player { Flags = EntFlags.Client };
            WeaponFiring.FireBullet(shooter, Vector3.Zero, Vector3.UnitX, 2000f, 10f, 0, 0f, 0f, tracerEffect: "RIFLE");
            Assert.Same(shooter, Assert.Single(captured.Log, e => e.IsTrail).ShotOwner);
        }
        finally
        {
            EffectEmitter.Sink = previousSink;
            Api.Services = previousServices;
        }
    }

    [Fact]
    public void TheOwnShotBitIsFreeOnTheWire()
    {
        int others = EffectNetProtocol.NetVelocity | EffectNetProtocol.NetColorMin | EffectNetProtocol.NetColorMax
            | EffectNetProtocol.NetColorSame | EffectNetProtocol.NetFirstPersonCasing
            | VortexArena.Net.MuzzleFlashSource.Flag | VortexArena.Net.ArcPathWire.Flag;
        Assert.Equal(0, others & EffectNetProtocol.NetOwnShot);
        Assert.InRange(EffectNetProtocol.NetOwnShot, 1, 255);
    }
}
