using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Regression tests for Native mode entity slot reuse cooldown, <see cref="ModelService"/> reverse
/// index lookup, and <see cref="NetEntityRouting"/> identity / projectile classification.
/// </summary>
public sealed class EntityModelRoutingAndSlotReuseTests
{
    private sealed class FakeClock : VortexArena.Common.Services.IGameClock
    {
        public float Time { get; set; }
        public float FrameTime { get; set; } = 1f / 60f;
        public void Advance(float dt) => Time += dt;
    }

    [Fact]
    public void EntityService_WithClock_QuarantinesFreedSlotsForCooldownAndReusesFifo()
    {
        var services = new EngineServices(new CollisionWorld());
        var entities = services.EntityTable;
        Assert.Same(services.ClockImpl, entities.Clock);
        var clock = new FakeClock();
        entities.Clock = clock;
        entities.ReuseCooldownSeconds = 0.5f;

        clock.Advance(1.0f);
        Entity a = entities.Spawn();
        Entity b = entities.Spawn();
        int idxA = a.Index;
        int idxB = b.Index;
        Assert.NotEqual(idxA, idxB);

        // Free a at t = 1.0, b at t = 1.2.
        entities.Remove(a);
        clock.Advance(0.2f); // t = 1.2
        entities.Remove(b);

        // Immediate spawn at t = 1.2 must NOT reuse a or b (same-tick/early reuse causes model swap).
        Entity c = entities.Spawn();
        Assert.NotEqual(idxA, c.Index);
        Assert.NotEqual(idxB, c.Index);

        // Still inside cooldown at t = 1.45 (< 1.50 for a).
        clock.Advance(0.25f); // t = 1.45
        Entity d = entities.Spawn();
        Assert.NotEqual(idxA, d.Index);
        Assert.NotEqual(idxB, d.Index);

        // Past a's cooldown (t = 1.55 >= 1.50), still inside b's cooldown (1.70): reuses a first (FIFO).
        clock.Advance(0.10f); // t = 1.55
        Entity e = entities.Spawn();
        Assert.Equal(idxA, e.Index);

        // Still inside b's cooldown at t = 1.55: does NOT reuse b yet.
        Entity f = entities.Spawn();
        Assert.NotEqual(idxB, f.Index);

        // Past b's cooldown at t = 1.75: reuses b.
        clock.Advance(0.20f); // t = 1.75
        Entity g = entities.Spawn();
        Assert.Equal(idxB, g.Index);
    }

    [Fact]
    public void EntityService_WithoutClock_ReusesFreedSlotsImmediatelyInFifoOrder()
    {
        var entities = new EntityService();
        Entity a = entities.Spawn();
        Entity b = entities.Spawn();
        int idxA = a.Index;
        int idxB = b.Index;

        entities.Remove(a);
        entities.Remove(b);

        Entity reusedFirst = entities.Spawn();
        Entity reusedSecond = entities.Spawn();
        Assert.Equal(idxA, reusedFirst.Index);
        Assert.Equal(idxB, reusedSecond.Index);
    }

    [Fact]
    public void ModelService_NameForIndex_AndTryGetModelByIndex_RoundTrip()
    {
        var models = new ModelService();
        int idxA = models.Register("models/items/g_h25.md3");
        int idxB = models.Register("*1", new Vector3(-16, -16, 0), new Vector3(16, 16, 64), isBrushModel: true);

        Assert.Equal("", models.NameForIndex(0));
        Assert.Equal("", models.NameForIndex(-1));
        Assert.Equal("", models.NameForIndex(999));
        Assert.Equal("models/items/g_h25.md3", models.NameForIndex(idxA));
        Assert.Equal("*1", models.NameForIndex(idxB));

        Assert.True(models.TryGetModelByIndex(idxB, out var defB));
        Assert.Equal("*1", defB.Name);
        Assert.True(defB.IsBrushModel);
        Assert.False(models.TryGetModelByIndex(-5, out _));
        Assert.False(models.TryGetModelByIndex(999, out _));
    }

    [Theory]
    [InlineData("projectile", true)]
    [InlineData("rocket", true)]
    [InlineData("grenade", true)]
    [InlineData("mine", true)]
    [InlineData("grapplinghook", true)]
    [InlineData("blasterbolt", true)]
    [InlineData("electro_orb", true)]
    [InlineData("fireball", true)]
    [InlineData("porto", true)]
    [InlineData("weapon_proj_laser", true)]
    [InlineData("monster_projectile", true)]
    [InlineData("projectile_plasma", true)]
    [InlineData("generic", false)]
    [InlineData("item", false)]
    [InlineData("item_health_medium", false)]
    [InlineData("item_armor_big", false)]
    [InlineData("weapon_vortex", false)]
    [InlineData("misc_gamemodel", false)]
    [InlineData("func_door", false)]
    [InlineData("prop_crate", false)]
    [InlineData("player", false)]
    [InlineData("body", false)]
    [InlineData("gib", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void NetEntityRouting_IsProjectileClass_MatchesOnlyVerifiedProjectileClasses(string? className, bool expected)
    {
        Assert.Equal(expected, NetEntityRouting.IsProjectileClass(className));
    }

    [Theory]
    [InlineData("models/map/stone_arch.md3")]
    [InlineData("models/props/mine_cart.md3")]
    [InlineData("models/decor/iron_spike.md3")]
    [InlineData("models/props/crane_hook.md3")]
    [InlineData("models/props/wooden_crate_bolt.md3")]
    [InlineData("models/items/g_porto_pickup.md3")]
    public void NetEntityRouting_ResolveIdentity_NeverRoutesGenericPropsWithProjectileSubstringsAsProjectiles(string propModel)
    {
        NetEntityRouting.ResolveIdentity(
            NetEntityKind.Generic,
            propModel,
            modelIndex: 0,
            resolveModelIndex: null,
            out string className,
            out string model);

        Assert.Equal("generic", className);
        Assert.Equal(propModel, model);
        Assert.False(NetEntityRouting.IsProjectileClass(className));
    }

    [Fact]
    public void NetEntityRouting_ResolveIdentity_ClearsEmptyModelAndGuardsProjectileBoundary()
    {
        // Empty stateModel with modelIndex 0 must output empty model (never retain prior tenant).
        NetEntityRouting.ResolveIdentity(
            NetEntityKind.Item,
            stateModel: "",
            modelIndex: 0,
            resolveModelIndex: null,
            out string itemClass,
            out string itemModel);
        Assert.Equal("item", itemClass);
        Assert.Equal("", itemModel);

        // Empty stateModel with modelIndex > 0 falls back to ResolveModelIndex.
        NetEntityRouting.ResolveIdentity(
            NetEntityKind.Item,
            stateModel: "",
            modelIndex: 7,
            resolveModelIndex: idx => idx == 7 ? ("item_health_medium", "models/items/g_h25.md3") : ("", ""),
            out string resolvedItemClass,
            out string resolvedItemModel);
        Assert.Equal("item_health_medium", resolvedItemClass);
        Assert.Equal("models/items/g_h25.md3", resolvedItemModel);

        // ResolveModelIndex returning a projectile class for a Generic entity must NOT flip it into ProjectileRenderer.
        NetEntityRouting.ResolveIdentity(
            NetEntityKind.Generic,
            stateModel: "",
            modelIndex: 8,
            resolveModelIndex: _ => ("rocket", "models/props/mine_crate.md3"),
            out string guardedGenericClass,
            out string guardedGenericModel);
        Assert.Equal("generic", guardedGenericClass);
        Assert.Equal("models/props/mine_crate.md3", guardedGenericModel);
        Assert.False(NetEntityRouting.IsProjectileClass(guardedGenericClass));

        // ResolveModelIndex returning a non-projectile class for a Projectile entity must NOT demote it.
        NetEntityRouting.ResolveIdentity(
            NetEntityKind.Projectile,
            stateModel: "",
            modelIndex: 9,
            resolveModelIndex: _ => ("item_health_medium", "models/projectiles/rocket.md3"),
            out string guardedProjClass,
            out string guardedProjModel);
        Assert.Equal("projectile", guardedProjClass);
        Assert.Equal("models/projectiles/rocket.md3", guardedProjModel);
        Assert.True(NetEntityRouting.IsProjectileClass(guardedProjClass));

        // Body entities always retain "body" classname.
        NetEntityRouting.ResolveIdentity(
            NetEntityKind.Body,
            stateModel: "models/player/erebus.iqm",
            modelIndex: 3,
            resolveModelIndex: _ => ("player", "models/player/other.iqm"),
            out string bodyClass,
            out string bodyModel);
        Assert.Equal("body", bodyClass);
        Assert.Equal("models/player/erebus.iqm", bodyModel);
    }
}
