using System;
using System.Linq;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

// Xonotic selection.qc W_SwitchWeapon_Force changes the request, not m_weapon.
// weaponsystem.qc defers WS_INUSE; hagar.qc only aborts/refunds on primary+secondary.
[Collection("GlobalState")]
public class HagarHeldWeaponParityTests : IDisposable
{
    public void Dispose() => MutatorActivation.DeactivateAll();

    private sealed class TestFacade : IEngineServices
    {
        public EngineServices Inner { get; } = new(new CollisionWorld());
        public MutableClock GameClock { get; } = new();
        public ITraceService Trace => Inner.Trace;
        public IEntityService Entities => Inner.Entities;
        public ICvarService Cvars => Inner.Cvars;
        public ISoundService Sound => Inner.Sound;
        public IModelService Models => Inner.Models;
        public IGameClock Clock => GameClock;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SwitchRequestKeepsHagarEquippedUntilReleaseOrExplicitAbort(bool abort)
    {
        var f = new TestFacade();
        Api.Services = f;
        VehicleCommon.GameStopped = false;
        f.Cvars.Set("g_balance_hagar_switchdelay_drop", "0.2");
        f.Cvars.Set("g_balance_hagar_switchdelay_raise", "0.2");
        f.Cvars.Set("g_balance_hagar_secondary_load", "1");
        f.Cvars.Set("g_balance_hagar_secondary_load_max", "4");
        f.Cvars.Set("g_balance_hagar_secondary_load_speed", "0.5");
        f.Cvars.Set("g_balance_hagar_secondary_load_abort", "1");
        GameRegistries.Reset();
        StatusEffectsCatalog.RegisterAll();
        GameRegistries.Bootstrap();
        Combat.System = new DamageSystem();
        MutatorActivation.Apply();

        var p = new Player { Flags = EntFlags.Client, Health = 100 };
        p.SetResourceExplicit(ResourceType.Health, 100f);
        p.SetResourceExplicit(ResourceType.Rockets, 40f);
        Weapon hagar = Weapons.ByName("hagar")!;
        Weapon mortar = Weapons.ByName("mortar")!;
        Inventory.GiveWeapon(p, hagar);
        Inventory.GiveWeapon(p, mortar);
        Inventory.SwitchWeapon(p, hagar);
        var st = p.WeaponState(new WeaponSlot(0));

        float now = 1f;
        void Tick(int n, bool secondary = false, bool primary = false)
        {
            for (int i = 0; i < n; i++)
            {
                f.GameClock.Time = now;
                WeaponFireDriver.Frame(p, new MovementInput
                {
                    ButtonAttack1 = primary, ButtonAttack2 = secondary, FrameTime = 1f / 72f
                });
                now += 1f / 72f;
            }
        }
        int Missiles() => f.Entities.FindByClass("missile").Count(m => m.NetName == "hagar");

        Tick(72);
        Tick(50, secondary: true);
        Assert.Equal(2, st.HagarLoad);
        Assert.Equal(0, Missiles());

        Inventory.SwitchWeapon(p, mortar);
        Assert.Equal(mortar.RegistryId, p.SwitchWeaponId);
        Assert.Equal(hagar.RegistryId, Inventory.HeldWeaponId(p));
        Tick(70, secondary: true);
        Assert.Equal(4, st.HagarLoad);
        Assert.Equal(WeaponFireState.InUse, st.State);
        Assert.Equal(hagar.RegistryId, Inventory.HeldWeaponId(p));
        Assert.Equal(4, WepentResolver.Resolve(p, _ => 0, now).HagarLoad);
        Assert.Equal(36f, p.GetResource(ResourceType.Rockets));
        Assert.Equal(0, Missiles());

        if (abort)
        {
            Tick(1, secondary: true, primary: true);
            Assert.Equal(0, Missiles());
            Assert.Equal(40f, p.GetResource(ResourceType.Rockets));
            Assert.True(st.HagarLoadBlock);
        }
        else
        {
            Tick(1);
            Assert.Equal(4, Missiles());
            Assert.Equal(36f, p.GetResource(ResourceType.Rockets));
            Assert.Equal(Weapon.WFrameFire2, st.FireAnimFrame);
            Assert.Equal(5, WepentResolver.Resolve(p, _ => 0, now).ViewmodelFrame);
            Assert.Equal(hagar.RegistryId, Inventory.HeldWeaponId(p));
            Assert.Equal(WeaponFireState.InUse, st.State);
        }
        Assert.Equal(0, st.HagarLoad);
        Tick(72);
        Assert.Equal(mortar.RegistryId, Inventory.HeldWeaponId(p));
        Assert.Equal(abort ? 0 : 4, Missiles());

        Inventory.SwitchWeapon(p, hagar);
        Tick(72);
        Assert.Equal(hagar.RegistryId, Inventory.HeldWeaponId(p));
        Assert.Equal(0, st.HagarLoad);
        Tick(1, secondary: true);
        Assert.Equal(1, st.HagarLoad);
    }

    [Fact]
    public void SwitchRequestCompletesWhileHoldingHagarPrimaryFire()
    {
        var f = new TestFacade();
        Api.Services = f;
        VehicleCommon.GameStopped = false;
        f.Cvars.Set("g_balance_hagar_switchdelay_drop", "0.2");
        f.Cvars.Set("g_balance_hagar_switchdelay_raise", "0.2");
        f.Cvars.Set("g_balance_hagar_primary_refire", "0.16667");
        GameRegistries.Reset();
        StatusEffectsCatalog.RegisterAll();
        GameRegistries.Bootstrap();
        Combat.System = new DamageSystem();
        MutatorActivation.Apply();

        var p = new Player { Flags = EntFlags.Client, Health = 100 };
        p.SetResourceExplicit(ResourceType.Health, 100f);
        p.SetResourceExplicit(ResourceType.Rockets, 40f);
        Weapon hagar = Weapons.ByName("hagar")!;
        Weapon mortar = Weapons.ByName("mortar")!;
        Inventory.GiveWeapon(p, hagar);
        Inventory.GiveWeapon(p, mortar);
        Inventory.SwitchWeapon(p, hagar);

        float now = 1f;
        void Tick(int n, bool primary = false)
        {
            for (int i = 0; i < n; i++)
            {
                f.GameClock.Time = now;
                WeaponFireDriver.Frame(p, new MovementInput
                {
                    ButtonAttack1 = primary, FrameTime = 1f / 72f
                });
                now += 1f / 72f;
            }
        }

        // Raise Hagar and fire primary continuously.
        Tick(36);
        Tick(5, primary: true);
        Assert.Equal(hagar.RegistryId, Inventory.HeldWeaponId(p));

        // Request Mortar while keeping primary held with ample ammo remaining.
        Inventory.SwitchWeapon(p, mortar);
        Tick(72, primary: true);

        Assert.Equal(mortar.RegistryId, Inventory.HeldWeaponId(p));
        Assert.True(p.GetResource(ResourceType.Rockets) > 20f, "switch must complete long before ammo runs out");
    }

    [Fact]
    public void PrimaryFireFollowedBySecondaryChargeAndSwitch_DoesNotPrematurelyReleaseSalvo()
    {
        var f = new TestFacade();
        Api.Services = f;
        VehicleCommon.GameStopped = false;
        f.Cvars.Set("g_balance_hagar_switchdelay_drop", "0.2");
        f.Cvars.Set("g_balance_hagar_switchdelay_raise", "0.2");
        f.Cvars.Set("g_balance_hagar_primary_refire", "0.16667");
        f.Cvars.Set("g_balance_hagar_secondary_load", "1");
        f.Cvars.Set("g_balance_hagar_secondary_load_max", "4");
        f.Cvars.Set("g_balance_hagar_secondary_load_speed", "0.5");
        f.Cvars.Set("g_balance_hagar_secondary_load_hold", "4");
        GameRegistries.Reset();
        StatusEffectsCatalog.RegisterAll();
        GameRegistries.Bootstrap();
        Combat.System = new DamageSystem();
        MutatorActivation.Apply();

        var p = new Player { Flags = EntFlags.Client, Health = 100 };
        p.SetResourceExplicit(ResourceType.Health, 100f);
        p.SetResourceExplicit(ResourceType.Rockets, 40f);
        Weapon hagar = Weapons.ByName("hagar")!;
        Weapon mortar = Weapons.ByName("mortar")!;
        Inventory.GiveWeapon(p, hagar);
        Inventory.GiveWeapon(p, mortar);
        Inventory.SwitchWeapon(p, hagar);
        var st = p.WeaponState(new WeaponSlot(0));

        float now = 1f;
        void Tick(int n, bool primary = false, bool secondary = false)
        {
            for (int i = 0; i < n; i++)
            {
                f.GameClock.Time = now;
                WeaponFireDriver.Frame(p, new MovementInput
                {
                    ButtonAttack1 = primary, ButtonAttack2 = secondary, FrameTime = 1f / 72f
                });
                now += 1f / 72f;
            }
        }
        int Missiles() => f.Entities.FindByClass("missile").Count(m => m.NetName == "hagar");

        Tick(36);
        // Fire one primary rocket (schedules primary W_Ready think ~0.167s ahead).
        Tick(1, primary: true);
        Assert.Equal(1, Missiles());
        Assert.Equal(WeaponFireState.InUse, st.State);

        // Immediately start charging secondary and request Mortar while primary's refire window is active.
        Tick(1, secondary: true);
        Assert.Equal(1, st.HagarLoad);
        Inventory.SwitchWeapon(p, mortar);

        // Advance well past primary refire (0.167s) while still holding secondary:
        // stale primary W_Ready must NOT flip the slot to Ready or trigger WrGoneThink!
        Tick(45, secondary: true);
        Assert.Equal(hagar.RegistryId, Inventory.HeldWeaponId(p));
        Assert.True(st.HagarLoad >= 2, $"salvo should still be charging, got {st.HagarLoad}");
        Assert.Equal(1, Missiles()); // only the initial primary rocket

        // Release secondary -> fires the charged salvo, then completes switch to Mortar.
        int charged = st.HagarLoad;
        Tick(1);
        Assert.Equal(1 + charged, Missiles());
        Tick(72);
        Assert.Equal(mortar.RegistryId, Inventory.HeldWeaponId(p));
    }

    [Fact]
    public void PutPlayerInServerFast_ClearsStaleHagarSlotState()
    {
        var f = new TestFacade();
        Api.Services = f;
        VehicleCommon.GameStopped = false;
        GameRegistries.Reset();
        StatusEffectsCatalog.RegisterAll();
        GameRegistries.Bootstrap();
        Combat.System = new DamageSystem();
        MutatorActivation.Apply();

        var p = new Player { Flags = EntFlags.Client, Health = 100 };
        Weapon hagar = Weapons.ByName("hagar")!;
        var slot = new WeaponSlot(0);
        WeaponSlotState old = p.WeaponState(slot);
        old.CurrentWeaponId = hagar.RegistryId;
        old.State = WeaponFireState.InUse;
        old.HagarLoad = 3;
        old.HagarWarning = true;
        old.AttackFinished = 999f;
        old.WeaponThink = (_, _) => { };
        old.WeaponNextThink = 999f;

        var cfg = SpawnSystem.FastTrainingSpawnConfig.Capture();
        SpawnSystem.PutPlayerInServerFast(p, System.Numerics.Vector3.Zero, cfg);

        WeaponSlotState fresh = p.WeaponState(slot);
        Assert.NotSame(old, fresh);
        Assert.Equal(0, fresh.HagarLoad);
        Assert.False(fresh.HagarWarning);
        Assert.Equal(0f, fresh.AttackFinished);
        Assert.Null(fresh.WeaponThink);
    }
}
