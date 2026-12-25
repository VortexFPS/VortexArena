using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class PortalGunTests : IDisposable
{
    private readonly IEngineServices? _old = Api.Services;
    private readonly IPlayerPhysics _physics = Movement.System;
    private readonly WarpzoneManager _zones = new();
    private readonly Entity _owner = new();
    private readonly CollisionWorld _world = new();
    private static readonly Vector3 Wall = new(0, 0, 64);
    private static readonly Vector3 Floor = new(400, 0, 0);

    public PortalGunTests()
    {
        _world.AddBrushes([
            Brush.FromBox(new(-32, -100, 0), new(0, 100, 160), SuperContents.Solid),
            Brush.FromBox(new(-32, -200, -32), new(600, 200, 0), SuperContents.Solid)
        ]);
        Api.Services = new EngineServices(_world);
        Movement.System = new PlayerPhysics();
    }

    public void Dispose()
    {
        Api.Services = _old!;
        Movement.System = _physics;
    }

    [Fact]
    public void FiringBothButtonsPlacesWindowsAndBadShotPreservesPair()
    {
        var original = Porto.PortalSpawner;
        var ambient = WarpzoneTrace.AmbientManager;
        var gun = new Porto();
        gun.Configure();
        var slot = new WeaponSlot(0);
        var state = _owner.WeaponState(slot);
        _owner.Origin = new Vector3(400, 0, 64);
        _owner.ActiveWeaponId = state.CurrentWeaponId = gun.RegistryId;
        var ctx = new PhysicsContext(Api.Trace, _ => { }) { Warpzones = _zones, FrameTime = 0.125f };
        void Fire(FireMode mode, Vector3 angles)
        {
            state.State = WeaponFireState.Ready;
            state.AttackFinished = 0;
            state.ButtonAttack = mode == FireMode.Primary;
            state.ButtonAttack2 = mode == FireMode.Secondary;
            _owner.Angles = angles;
            gun.WrThink(_owner, slot, mode);
            var bolt = Assert.Single(Api.Entities.FindByClass("porto"));
            MoveTypePhysics.PhysicsToss(ctx, bolt);
            Assert.True(bolt.IsFreed);
            Assert.Null(state.PortoCurrent);
        }
        try
        {
            WarpzoneTrace.AmbientManager = _zones;
            Porto.PortalSpawner = r => _zones.PlacePortoPortal(r.Origin, r.SurfaceNormal,
                r.RightVector, r.IsInPortal, r.PortalId, r.Owner);
            Fire(FireMode.Primary, new(0, 180, 0));
            var red = Assert.Single(_zones.Zones);
            Assert.True(red.IsInPortal && !red.Linked);
            Fire(FireMode.Secondary, new(90, 0, 0));
            Assert.True(red.Linked);
            var blue = red.Partner;
            Fire(FireMode.Primary, new(0, 170, 0)); // lands too near the edge
            Assert.Same(blue, red.Partner);
            Assert.Contains(red, _zones.Zones);
            Assert.Equal(2, _zones.Zones.Count);
        }
        finally
        {
            Porto.PortalSpawner = original;
            WarpzoneTrace.AmbientManager = ambient;
        }
    }

    private void Pair()
    {
        _zones.PlacePortoPortal(Wall, Vector3.UnitX, -Vector3.UnitY, true, 1, _owner);
        _zones.PlacePortoPortal(Floor, Vector3.UnitZ, -Vector3.UnitY, false, 2, _owner);
    }

    [Fact]
    public void RequiresBackingAndApproachClearance()
    {
        bool Fits(Vector3 p) => PortalAperture.Fits(Api.Trace, p, Vector3.UnitX, null);
        Assert.True(Fits(Wall));
        Assert.True(PortalAperture.Fits(Api.Trace, Floor, Vector3.UnitZ, null));
        Assert.False(Fits(Wall + Vector3.UnitY * 65));
        Assert.False(Fits(Wall - Vector3.UnitZ * 32));
        Assert.False(Fits(Wall + Vector3.UnitX * 10));
        _world.AddBrushes([Brush.FromBox(new(60, 8, 60), new(68, 16, 70), SuperContents.Solid)]);
        Assert.False(Fits(Wall));
    }

    [Fact]
    public void PointShotsCrossSolidBackingOnlyInsideTheDisc()
    {
        Pair();
        WarpzoneTraceResult Fire(Vector3 p) => WarpzoneTrace.TraceWarpzone(Api.Trace, _zones,
            p + Vector3.UnitX * 40, default, default, p - Vector3.UnitX * 100, MoveFilter.Normal, null);
        Assert.Equal(0, Fire(Wall + new Vector3(0, 40, 40)).ZonesCrossed);
        var shot = Fire(Wall);
        Assert.Equal(1, shot.ZonesCrossed);
        Assert.InRange(shot.Trace.EndPos.Z, 100, 101);
        var missile = new Entity { MoveType = MoveType.FlyMissile, Origin = Wall + Vector3.UnitX * 40,
            Velocity = -Vector3.UnitX * 1000 };
        var ctx = new PhysicsContext(Api.Trace, _ => { }) { Warpzones = _zones, FrameTime = 0.1f };
        MoveTypePhysics.PhysicsToss(ctx, missile);
        Assert.InRange(missile.Origin.Z, 60, 61);
        Assert.InRange(missile.Velocity.Z, 999, 1001);

        var rocket = new Entity { MoveType = MoveType.FlyMissile, Origin = Wall + Vector3.UnitX * 40,
            Mins = new(-3), Maxs = new(3), Velocity = -Vector3.UnitX * 1000 };
        MoveTypePhysics.PhysicsToss(ctx, rocket);
        Assert.InRange(rocket.Origin.Z, 66, 67);
        Assert.InRange(rocket.Velocity.Z, 999, 1001);
    }

    private readonly WarpzoneStateWire.Receiver _remote = new();
    private WarpzoneManager Replicate()
    {
        var writer = new BitWriter();
        WarpzoneStateWire.Write(writer, _zones.Zones.Select(z => WarpzoneStateWire.GunEntry(z, 7)).ToArray());
        var reader = new BitReader(writer.WrittenSpan);
        Assert.True(_remote.Receive(ref reader));
        return _remote.Manager;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ServerAndPredictionPreserveSpeedAgainstSolidBrushes(bool fall)
    {
        Pair();
        var remote = Replicate();
        Entity Run(bool predicted)
        {
            var p = new Entity { ClassName = "player", Flags = EntFlags.Client, MoveType = MoveType.Walk,
                Solid = Solid.SlideBox, Health = 100, Mins = new(-16,-16,-24), Maxs = new(16,16,45),
                Origin = fall ? Floor + new Vector3(0,0,30) : new Vector3(22,0,54),
                Velocity = (fall ? -Vector3.UnitZ : -Vector3.UnitX) * 800 };
            Movement.Move(p, new MovementInput { FrameTime = 0.02f, Predicted = predicted }, predicted ? remote : _zones);
            Assert.Equal(1, p.WarpFrame.Serial);
            Assert.True((fall ? p.Velocity.X : p.Velocity.Z) > 760);
            Assert.True((fall ? p.Origin.X : p.Origin.Z) > (fall ? 22 : 30));
            Assert.False(Api.Trace.Trace(p.Origin, p.Mins, p.Maxs, p.Origin, MoveFilter.WorldOnly, p).StartSolid);
            return p;
        }
        var client = Run(true);
        var server = Run(false);
        Assert.Equal(server.Origin, client.Origin);
        Assert.Equal(server.Velocity, client.Velocity);
        Assert.Equal(server.WarpFrame, client.WarpFrame);
    }

    [Fact]
    public void GroundedPlayerDropsThroughFloorUnlessExitIsBlocked()
    {
        Pair();
        Entity Step()
        {
            var player = new Entity
            {
                ClassName = "player", Flags = EntFlags.Client | EntFlags.OnGround,
                Origin = Floor + new Vector3(0, 0, 24.03125f), Health = 100,
                Solid = Solid.SlideBox, MoveType = MoveType.Walk
            };
            Movement.Move(player, new MovementInput { FrameTime = 0.016f, Predicted = true }, _zones);
            return player;
        }
        var through = Step();
        Assert.Equal(1, through.WarpFrame.Serial);
        Assert.True(through.Velocity.X > 0);
        Assert.False(through.OnGround);
        _world.AddBrushes([Brush.FromBox(new(4, -24, 40), new(36, 24, 90), SuperContents.Solid)]);
        var blocked = Step();
        Assert.Equal(0, blocked.WarpFrame.Serial);
        Assert.Equal(Floor.X, blocked.Origin.X);
    }

    [Fact]
    public void GunMembershipChangesKeepMapWindowsAlive()
    {
        var map = new WarpzoneStateWire.Entry(1, 0, default, default, -Vector3.One, Vector3.One, default, default);
        bool Apply(params WarpzoneStateWire.Entry[] entries)
        {
            var writer = new BitWriter();
            WarpzoneStateWire.Write(writer, entries);
            var reader = new BitReader(writer.WrittenSpan);
            return _remote.Receive(ref reader);
        }
        Assert.True(Apply(map));
        var authored = _remote.Manager.Zones[0];
        Pair();
        var red = WarpzoneStateWire.GunEntry(_zones.Zones[0], 4);
        var blue = WarpzoneStateWire.GunEntry(_zones.Zones[1], 4);
        Assert.True(Apply(map, red, blue));
        Assert.False(_remote.MapBindingsChanged);
        Assert.Same(authored, _remote.Manager.Zones[0]);
        Assert.False(Apply(map, red with { Destination = 1 }, blue));
        Assert.Equal(3, _remote.Manager.Zones.Count);
        Assert.True(Apply(map));
        Assert.Same(authored, Assert.Single(_remote.Manager.Zones));
    }

    [Fact]
    public void ReplaceRelinkAndRemoveReplicateAtomically()
    {
        Pair();
        var remote = Replicate();
        var red = remote.Zones.Single(z => z.IsInPortal);
        Assert.True(red.Linked && red.IsGunPortal);
        Assert.True(_zones.OverlapsPortal(Wall, Vector3.UnitX, _owner, false));
        Assert.False(_zones.OverlapsPortal(Wall, Vector3.UnitX, _owner, true));
        _zones.PlacePortoPortal(Wall + Vector3.UnitY * 12, Vector3.UnitX, default, true, 3, _owner);
        Assert.Same(remote, Replicate());
        Assert.Equal(12f, red.InOrigin.Y);
        Assert.Same(red, red.Partner!.Partner);
        _zones.ClearPortoPortal(_owner, 3);
        Assert.False(Assert.Single(Replicate().Zones).Linked);
        _zones.ClearAllPortoPortals(_owner);
        Assert.Empty(Replicate().Zones);
    }

    [Fact]
    public void PortalGunPrewarmGateMatchesExpectedMatchAvailability()
    {
        static CvarService Cvars(params (string Key, string Value)[] pairs)
        {
            var c = new CvarService();
            foreach (var (k, v) in pairs) c.Set(k, v);
            return c;
        }

        // Plain DM without weapon_porto or overrides should skip prewarming.
        Assert.False(Porto.IsExpectedInMatch(Cvars(), "dm", ["weapon_shotgun", "weapon_devastator"]));

        // Start loadout overrides & weaponstart.
        Assert.True(Porto.IsExpectedInMatch(Cvars(("g_balance_porto_weaponstartoverride", "1")), "dm"));
        Assert.True(Porto.IsExpectedInMatch(Cvars(("g_balance_porto_weaponstart", "1")), "dm"));
        Assert.False(Porto.IsExpectedInMatch(
            Cvars(("g_balance_porto_weaponstart", "1"), ("g_balance_porto_weaponstartoverride", "0")), "dm"));

        // Weapon arena & gametype arena defaults.
        Assert.True(Porto.IsExpectedInMatch(Cvars(("g_weaponarena", "all")), "dm"));
        Assert.True(Porto.IsExpectedInMatch(Cvars(("g_weaponarena", "porto blaster")), "dm"));
        Assert.False(Porto.IsExpectedInMatch(Cvars(("g_weaponarena", "most")), "dm", ["weapon_porto"]));
        Assert.False(Porto.IsExpectedInMatch(Cvars(), "ca", ["weapon_porto"]));
        Assert.True(Porto.IsExpectedInMatch(Cvars(("g_ca_weaponarena", "porto")), "ca"));

        // Replacement mutators suppress normal loadouts and pickups.
        Assert.False(Porto.IsExpectedInMatch(
            Cvars(("g_instagib", "1"), ("g_balance_porto_weaponstartoverride", "1")), "dm", ["weapon_porto"]));
        Assert.False(Porto.IsExpectedInMatch(Cvars(("g_overkill", "1")), "dm", ["weapon_porto"]));
        Assert.False(Porto.IsExpectedInMatch(Cvars(("g_nix", "1")), "dm", ["weapon_porto"]));
        Assert.False(Porto.IsExpectedInMatch(Cvars(("g_melee_only", "1")), "dm", ["weapon_porto"]));

        // Map pickups and weaponreplace.
        Assert.True(Porto.IsExpectedInMatch(Cvars(), "dm", ["weapon_porto"]));
        Assert.False(Porto.IsExpectedInMatch(
            Cvars(("g_balance_porto_weaponreplace", "blaster")), "dm", ["weapon_porto"]));
        Assert.True(Porto.IsExpectedInMatch(
            Cvars(("g_balance_shotgun_weaponreplace", "porto")), "dm", ["weapon_shotgun"]));

        // Warmup all-guns & random items/loot.
        Assert.True(Porto.IsExpectedInMatch(Cvars(("g_warmup", "1")), "dm"));
        Assert.False(Porto.IsExpectedInMatch(Cvars(("g_warmup", "1"), ("g_warmup_allguns", "0")), "dm"));
        Assert.True(Porto.IsExpectedInMatch(
            Cvars(("g_random_items", "1"), ("g_random_items_weapon_porto_probability", "1")), "dm"));
        Assert.False(Porto.IsExpectedInMatch(
            Cvars(("g_random_items", "1"), ("g_random_items_weapon_porto_probability", "0")), "dm"));
    }
}
