using System;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class ElectroTests : IDisposable
{
    private readonly IEngineServices _previous = Api.Services;
    private readonly IEffectSink _previousSink = EffectEmitter.Sink;
    private readonly Func<Entity, bool>? _previousFireGate = WeaponFireDriver.RoundFireForbidden;
    private readonly SimulationLoop _loop = new(new CollisionWorld());
    private readonly EffectEmitter.RecordingSink _effects = new();
    private readonly Entity _actor;
    private readonly Electro _weapon;

    public ElectroTests()
    {
        _loop.InstallAsAmbient();
        EffectEmitter.Sink = _effects;
        WeaponFireDriver.RoundFireForbidden = null;
        GameRegistries.Reset();
        GameRegistries.Bootstrap();
        EffectsList.RegisterAll();
        _weapon = Assert.IsType<Electro>(Weapons.ByName("electro"));
        _weapon.Configure();
        _actor = Api.Entities.Spawn();
        _actor.Flags = EntFlags.Client;
        _actor.Health = 100;
        Inventory.GiveWeapon(_actor, _weapon);
        _actor.WeaponState(new WeaponSlot(0)).State = WeaponFireState.Ready;
        for (int i = 0; i < 100; ++i) _loop.Tick(); // past the initial secondary lockout
    }

    public void Dispose()
    {
        EffectEmitter.Sink = _previousSink;
        WeaponFireDriver.RoundFireForbidden = _previousFireGate;
        Api.Services = _previous;
    }

    private void HoldSecondary(int ticks)
    {
        var held = new MovementInput { ButtonAttack2 = true };
        for (int i = 0; i < ticks; ++i)
        {
            WeaponFireDriver.Frame(_actor, held);
            _loop.Tick();
        }
    }

    [Theory]
    [InlineData("shotgun")]
    [InlineData("mortar")]
    [InlineData("minelayer")]
    [InlineData("hagar")]
    [InlineData("hlac")]
    [InlineData("hook")]
    [InlineData("seeker")]
    [InlineData("vaporizer")]
    [InlineData("arc")]
    public void OtherReserveWeaponsAlsoHonorUnlimitedAmmo(string name)
    {
        var weapon = Weapons.ByName(name)!;
        weapon.Configure();
        _actor.ActiveWeaponId = weapon.RegistryId;
        _actor.Items |= (int)ItemFlag.UnlimitedAmmo;
        _actor.SetResource(weapon.AmmoType, 1);
        WeaponFireDriver.Frame(_actor, new MovementInput { ButtonAttack1 = true });
        var state = _actor.WeaponState(new WeaponSlot(0));
        if (weapon is Hook) Assert.NotNull(state.Hook);
        else if (weapon is Arc) Assert.NotNull(state.ArcBeam);
        else Assert.True(state.AttackFinished > 0);
        Assert.Equal(1, _actor.GetResource(weapon.AmmoType));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnlimitedAmmoPreservesCellsAcrossBurstsAndBolt(bool item)
    {
        if (item) _actor.Items |= (int)ItemFlag.UnlimitedAmmo;
        else _actor.UnlimitedAmmo = true;
        _actor.SetResource(ResourceType.Cells, 0);
        HoldSecondary(155);
        Assert.Equal(6, Api.Entities.FindByClass("electro_orb").Count());
        // Let the last orb animation finish before requesting a bolt.
        for (int i = 0; i < 20; ++i)
        {
            WeaponFireDriver.Frame(_actor, null);
            _loop.Tick();
        }
        Assert.Equal(0, _actor.GetResource(ResourceType.Cells));
        WeaponFireDriver.Frame(_actor, new MovementInput { ButtonAttack1 = true });
        Assert.Single(Api.Entities.FindByClass("electro_bolt"));
        Assert.Equal(0, _actor.GetResource(ResourceType.Cells));
    }

    [Theory]
    [InlineData(true, 8, 2, 4)]
    [InlineData(false, 8, 4, 0)]
    [InlineData(false, 1, 0, 1)]
    [InlineData(false, 0, 0, 0)]
    public void FiniteAmmoIsCheckedBeforeEveryOrb(bool reserveBolt, int cells, int shots, int remaining)
    {
        _weapon.CombocSafeAmmoCheck = reserveBolt;
        _actor.SetResource(ResourceType.Cells, cells);
        HoldSecondary(155);
        Assert.Equal(shots, Api.Entities.FindByClass("electro_orb").Count());
        Assert.Equal(remaining, _actor.GetResource(ResourceType.Cells));
    }

    [Fact]
    public void LocalOrbFlashesFollowBurstAndReleaseCooldowns()
    {
        var prediction = new PredictedElectroBurst();
        Assert.True(prediction.TryFire(_weapon, 0f, true));
        Assert.False(prediction.PrimaryReady(_weapon, 0.1f));
        Assert.False(prediction.TryFire(_weapon, 0.1f, true));
        Assert.True(prediction.TryFire(_weapon, 0.2f, true));
        Assert.True(prediction.TryFire(_weapon, 0.4f, true));
        Assert.True(prediction.PrimaryReady(_weapon, 0.61f));
        Assert.False(prediction.TryFire(_weapon, 0.61f, true));
        Assert.True(prediction.TryFire(_weapon, 1.61f, true));
        prediction.Cancel();
        Assert.False(prediction.TryFire(_weapon, 1.82f, true));
        Assert.False(prediction.TryFire(_weapon, 3f, false));
        Assert.True(prediction.TryFire(_weapon, 3f, true));
    }

    [Fact]
    public void BromineHoldingSecondaryDoesNotDrainUnlimitedCells()
    {
        using var files = new VirtualFileSystem();
        if (!files.MountContentRoot(TestPaths.Data) || !files.Exists("maps/bromine.bsp")) return;
        var bsp = BspReader.Read(files.ReadBytes("maps/bromine.bsp"));
        var loop = new SimulationLoop(BspCollisionBuilder.Build(bsp, null, BspCollisionOptions.DarkPlaces).World);
        loop.InstallAsAmbient();
        var player = Api.Entities.Spawn();
        player.Flags = EntFlags.Client;
        player.Health = 100;
        player.Items |= (int)ItemFlag.UnlimitedAmmo;
        player.Angles = new(0, 180, 0);
        player.ViewOfs = new(0, 0, 24);
        Api.Entities.SetOrigin(player, new(-944, -96, 288)); // info_player_deathmatch
        Inventory.GiveWeapon(player, _weapon);
        player.WeaponState(new WeaponSlot(0)).State = WeaponFireState.Ready;
        player.SetResource(ResourceType.Cells, 2);
        var held = new MovementInput { ButtonAttack2 = true };
        for (int i = 0; i < 360; i++)
        {
            WeaponFireDriver.Frame(player, held);
            loop.Tick();
            Assert.Equal(2f, player.GetResource(ResourceType.Cells));
        }
        Assert.True(_effects.Log.Count(e => e.EffectName == "electro_muzzleflash") >= 6);
    }

    [Fact]
    public void ScheduledOrbCannotOverdrawMagazine()
    {
        Api.Cvars.Set("g_balance_electro_reload_ammo", "4");
        Api.Cvars.Set("g_balance_electro_reload_time", "1");
        _actor.UnlimitedAmmo = true;
        var state = _actor.WeaponState(new WeaponSlot(0));
        state.ClipLoad = state.ClipSize = 4;
        HoldSecondary(40);
        Assert.Equal(2, Api.Entities.FindByClass("electro_orb").Count());
        Assert.True(state.Reloading);
        Assert.Equal(0, state.OldClipLoad);
        Assert.Equal(0, _actor.GetResource(ResourceType.Cells));
    }

    [Fact]
    public void BoltImpactIsClearOfTheWall()
    {
        _actor.SetResource(ResourceType.Cells, 4);
        WeaponFireDriver.Frame(_actor, new MovementInput { ButtonAttack1 = true });
        Assert.Equal(0, _actor.GetResource(ResourceType.Cells));
        var bolt = Assert.Single(Api.Entities.FindByClass("electro_bolt"));
        var wall = new Entity { ClassName = "worldspawn", Solid = Solid.Bsp };
        var pos = new Vector3(1000, 0, 0);
        Api.Entities.SetOrigin(bolt, pos);
        using (TouchTrace.Begin(new TraceResult { PlaneNormal = Vector3.UnitY }))
            bolt.Touch!(bolt, wall);
        Assert.Equal(pos + 2 * Vector3.UnitY, Assert.Single(_effects.Log, e => e.EffectName == "electro_impact").Origin);
    }

    private Entity FireCrylink(bool secondary)
    {
        var gun = Assert.IsType<Crylink>(Weapons.ByName("crylink"));
        gun.Configure();
        _actor.SetResource(ResourceType.Cells, 3);
        _actor.ActiveWeaponId = gun.RegistryId;
        WeaponFireDriver.Frame(_actor, new MovementInput { ButtonAttack1 = !secondary, ButtonAttack2 = secondary });
        return Api.Entities.FindByClass("spike").First();
    }

    [Theory]
    [InlineData(false, "crylink_impactbig")]
    [InlineData(true, "crylink_impact")]
    public void CrylinkEmitsOneBurstAtEachContact(bool secondary, string effect)
    {
        var spike = FireCrylink(secondary);
        Assert.Equal(!secondary, spike.CsqcProjectileBouncing);
        var wall = new Entity { ClassName = "worldspawn", Solid = Solid.Bsp };
        for (int i = 0; i < (secondary ? 1 : 2); i++)
        {
            _effects.Clear();
            var pos = new Vector3(900, 0, 0);
            Api.Entities.SetOrigin(spike, pos);
            using (TouchTrace.Begin(new TraceResult { PlaneNormal = -Vector3.UnitX }))
                spike.Touch!(spike, wall);
            var impact = Assert.Single(_effects.Log);
            Assert.Equal(effect, impact.EffectName);
            Assert.Equal(pos - 2 * Vector3.UnitX, impact.Origin);
            Assert.Equal(secondary || i == 1, spike.IsFreed);
        }
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 0)]
    public void CrylinkShowsOnlyConfirmedJoinsEvenWithMissingSpikes(int survivors, int expected)
    {
        FireCrylink(false);
        var spikes = Api.Entities.FindByClass("spike").ToArray();
        foreach (var p in spikes.Skip(survivors)) Api.Entities.Remove(p);
        for (int i = 0; i < 30; i++)
        {
            _loop.Tick();
            WeaponFireDriver.Frame(_actor, null);
        }
        var joins = _effects.Log.Where(e => e.EffectName == "crylink_joinexplode").ToArray();
        Assert.Equal(expected, joins.Length);
        Assert.All(joins, j => Assert.Equal(1, j.Count));
        Assert.DoesNotContain(_effects.Log, e => e.EffectName == "crylink_linkexplode");
    }

    [Fact]
    public void CrylinkChainConnectsOnlyLiveMembersAtDetonation()
    {
        var previous = Combat.System;
        try
        {
            Combat.System = new DamageSystem();
            var first = FireCrylink(true);
            var others = Api.Entities.FindByClass("spike").Where(p => p != first).ToList();
            var target = Api.Entities.Spawn();
            target.ClassName = "player";
            target.Flags = EntFlags.Client;
            target.TakeDamage = DamageMode.Aim;
            target.Solid = Solid.BBox;
            target.Health = target.MaxHealth = 500;
            target.SetResource(ResourceType.Health, 500);
            Api.Entities.SetSize(target, new Vector3(-16), new Vector3(16));
            Api.Entities.SetOrigin(target, new Vector3(817, 0, 0));
            Vector3 trigger = new(800, 0, 0);
            Api.Entities.SetOrigin(first, trigger);
            Api.Entities.Remove(others[^1]);
            others.RemoveAt(others.Count - 1);
            var expected = others.Select((_, i) => trigger + (i + 1) * 5 * Vector3.UnitY).ToArray();
            for (int i = 0; i < others.Count; i++) Api.Entities.SetOrigin(others[i], expected[i]);
            _effects.Clear();
            using (TouchTrace.Begin(new TraceResult { PlaneNormal = -Vector3.UnitX }))
                first.Touch!(first, target);
            var links = _effects.Log.Where(e => e.EffectName == "crylink_linkexplode").ToArray();
            Assert.Equal(expected, links.Select(e => e.Velocity));
            Assert.All(links, e =>
            {
                Assert.Equal(trigger, e.Origin);
                Assert.NotNull(EffectNetProtocol.EncodeByName(e));
            });
            Assert.DoesNotContain(_effects.Log, e => e.EffectName == "crylink_joinexplode");
            Assert.All(others, e => Assert.True(e.IsFreed));
        }
        finally { Combat.System = previous; }
    }

    [Fact]
    public void CrylinkFullVolleyProducesOneJoinBurst()
    {
        FireCrylink(false);
        for (int i = 0; i < 30; ++i)
        {
            _loop.Tick();
            WeaponFireDriver.Frame(_actor, null);
        }
        Assert.Single(_effects.Log, e => e.EffectName == "crylink_impactbig");
        Assert.Equal(1, Assert.Single(_effects.Log, e => e.EffectName == "crylink_joinexplode").Count);
    }

    [Fact]
    public void LevelOrbUsesXonoticLaunchAndHalfStepGravity()
    {
        _actor.SetResource(ResourceType.Cells, 6);
        WeaponFireDriver.Frame(_actor, new MovementInput { ButtonAttack2 = true });
        Entity orb = Assert.Single(Api.Entities.FindByClass("electro_orb"));
        var start = orb.Origin;
        Assert.Equal(MoveType.Bounce, orb.MoveType);
        Assert.Equal(0.3f, orb.BounceFactor);
        Assert.Equal(0.05f, orb.BounceStop);
        for (int tick = 0; tick <= 36; tick++)
        {
            float t = tick / 72f;
            Assert.Equal(1000f * t, orb.Origin.X - start.X, 2);
            Assert.Equal(200f * t - 400f * t * t, orb.Origin.Z - start.Z, 2);
            Assert.Equal(200f - 800f * t, orb.Velocity.Z, 2);
            _loop.Tick();
        }
    }
}
