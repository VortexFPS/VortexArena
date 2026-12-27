using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Regression tests for <see cref="FakeShadowTrace"/> (<c>FakeShadowRenderer</c>): rejecting void,
/// sky, caulk, nodraw, clip, trigger, nomarks, noimpact, nonsolid, and solid-start hits; stepping
/// past thin invisible overlays onto real floors; hitting solid moving brushes (<c>func_plat</c> /
/// <c>func_door</c> / <c>func_train</c>); and filtering invalid shadow casters.
/// </summary>
public sealed class FakeShadowVoidTests
{
    private static readonly Vector3 Down = new(0f, 0f, -1f);

    private static EngineServices WorldWithBrushes(params Brush[] brushes)
    {
        var world = new CollisionWorld();
        foreach (var b in brushes)
            world.AddBrush(b);
        world.BuildGrid();
        return new EngineServices(world);
    }

    [Fact]
    public void TraceDrop_LandsOnNormalSolidFloor()
    {
        var services = WorldWithBrushes(
            Brush.FromBox(new Vector3(-256, -256, -64), new Vector3(256, 256, 0),
                SuperContents.Solid | SuperContents.Opaque, 0, "textures/e8/metalfloor"));

        FakeShadowTrace.DropResult drop = FakeShadowTrace.TraceDrop(
            services.Trace, new Vector3(0, 0, 64), Down, 256f);

        Assert.True(drop.Valid);
        Assert.False(drop.HitEntity);
        Assert.InRange(drop.EndPos.Z, -0.05f, 0.05f);
        Assert.InRange(drop.Fraction, 0.24f, 0.26f);
        Assert.True(drop.PlaneNormal.Z > 0.99f);
    }

    [Theory]
    [InlineData(Q3SurfaceFlags.Sky, SuperContents.Solid, "textures/e8/floor")]
    [InlineData(Q3SurfaceFlags.NoImpact, SuperContents.Solid, "textures/e8/floor")]
    [InlineData(Q3SurfaceFlags.NoMarks, SuperContents.Solid, "textures/e8/floor")]
    [InlineData(Q3SurfaceFlags.NoDraw, SuperContents.Solid, "textures/e8/floor")]
    [InlineData(Q3SurfaceFlags.NonSolid, SuperContents.Solid, "textures/e8/floor")]
    [InlineData(0, SuperContents.Solid | SuperContents.Sky, "textures/e8/floor")]
    [InlineData(0, SuperContents.Solid, "common/caulk")]
    [InlineData(0, SuperContents.Solid, "textures/common/caulk")]
    [InlineData(0, SuperContents.Solid, "common/nodraw")]
    [InlineData(0, SuperContents.Solid, "common/sky")]
    [InlineData(0, SuperContents.Solid, "skies/space_nebula")]
    [InlineData(0, SuperContents.Solid, "textures/common/void")]
    [InlineData(0, SuperContents.Solid, "common/clip")]
    [InlineData(0, SuperContents.Solid, "common/weapclip")]
    [InlineData(0, SuperContents.Solid, "common/full_clip")]
    [InlineData(0, SuperContents.Solid, "common/playerclip")]
    [InlineData(0, SuperContents.Solid, "common/monsterclip")]
    [InlineData(0, SuperContents.Solid, "common/botclip")]
    [InlineData(0, SuperContents.Solid, "common/trigger")]
    [InlineData(0, SuperContents.Solid, "common/hint")]
    [InlineData(0, SuperContents.Solid, "common/skip")]
    [InlineData(0, SuperContents.Solid, "common/antiportal")]
    [InlineData(0, SuperContents.Solid, "common/areaportal")]
    [InlineData(0, SuperContents.Solid, "common/origin")]
    [InlineData(0, SuperContents.Solid, "common/cushion")]
    [InlineData(0, SuperContents.Solid, "common/donotenter")]
    [InlineData(0, SuperContents.Solid, "common/nolightmap")]
    public void TraceDrop_RejectsVoidSkyCaulkClipNoDrawNoImpactNoMarksAndToolBrushes(
        int surfaceFlags, int contents, string textureName)
    {
        var services = WorldWithBrushes(
            Brush.FromBox(new Vector3(-256, -256, -64), new Vector3(256, 256, 0),
                contents, surfaceFlags, textureName));

        FakeShadowTrace.DropResult drop = FakeShadowTrace.TraceDrop(
            services.Trace, new Vector3(0, 0, 64), Down, 256f);

        Assert.False(drop.Valid);
        Assert.True(FakeShadowTrace.IsRejectedSurface(surfaceFlags, contents, textureName));
    }

    [Fact]
    public void TraceDrop_RejectsStartSolidAndAllSolid()
    {
        var services = WorldWithBrushes(
            Brush.FromBox(new Vector3(-256, -256, -64), new Vector3(256, 256, 128),
                SuperContents.Solid | SuperContents.Opaque, 0, "textures/e8/metalfloor"));

        // Start inside solid brush -> StartSolid / AllSolid must be rejected.
        FakeShadowTrace.DropResult drop = FakeShadowTrace.TraceDrop(
            services.Trace, new Vector3(0, 0, 32), Down, 256f);

        Assert.False(drop.Valid);
    }

    [Fact]
    public void TraceDrop_PassesThroughPlayerClipAndThinWeapClipToHitRealFloorBeneath()
    {
        // PlayerClip brush sitting directly on top of a real floor.
        var playerClipWorld = WorldWithBrushes(
            Brush.FromBox(new Vector3(-256, -256, -64), new Vector3(256, 256, 0),
                SuperContents.Solid | SuperContents.Opaque, 0, "textures/e8/metalfloor"),
            Brush.FromBox(new Vector3(-256, -256, 0), new Vector3(256, 256, 24),
                SuperContents.PlayerClip, Q3SurfaceFlags.NoDraw, "textures/common/playerclip"));

        FakeShadowTrace.DropResult drop1 = FakeShadowTrace.TraceDrop(
            playerClipWorld.Trace, new Vector3(0, 0, 64), Down, 256f);
        Assert.True(drop1.Valid);
        Assert.InRange(drop1.EndPos.Z, -0.05f, 0.05f);

        // Thin (4qu) invisible weapclip/nodraw layer suspended above a real floor.
        var thinClipWorld = WorldWithBrushes(
            Brush.FromBox(new Vector3(-256, -256, -64), new Vector3(256, 256, 0),
                SuperContents.Solid | SuperContents.Opaque, 0, "textures/e8/metalfloor"),
            Brush.FromBox(new Vector3(-256, -256, 20), new Vector3(256, 256, 24),
                SuperContents.Solid, Q3SurfaceFlags.NoDraw, "textures/common/weapclip"));

        FakeShadowTrace.DropResult drop2 = FakeShadowTrace.TraceDrop(
            thinClipWorld.Trace, new Vector3(0, 0, 64), Down, 256f);
        Assert.True(drop2.Valid);
        Assert.InRange(drop2.EndPos.Z, -0.05f, 0.05f);
    }

    [Fact]
    public void TraceDrop_RejectsThickVoidNoDrawBrush_ThinNoDrawOverVoid_AndThinCaulkOverFloor()
    {
        // Thick (64qu) nodraw void brush (even with a floor underneath) must NOT produce a shadow.
        var thickVoid = WorldWithBrushes(
            Brush.FromBox(new Vector3(-256, -256, -128), new Vector3(256, 256, -100),
                SuperContents.Solid, 0, "textures/e8/metalfloor"),
            Brush.FromBox(new Vector3(-256, -256, -64), new Vector3(256, 256, 0),
                SuperContents.Solid, Q3SurfaceFlags.NoDraw, "textures/common/nodraw"));
        Assert.False(FakeShadowTrace.TraceDrop(thickVoid.Trace, new Vector3(0, 0, 64), Down, 256f).Valid);

        // Thin nodraw brush over empty space void -> no floor beneath -> no shadow.
        var thinOverVoid = WorldWithBrushes(
            Brush.FromBox(new Vector3(-256, -256, 20), new Vector3(256, 256, 24),
                SuperContents.Solid, Q3SurfaceFlags.NoDraw, "textures/common/nodraw"));
        Assert.False(FakeShadowTrace.TraceDrop(thinOverVoid.Trace, new Vector3(0, 0, 64), Down, 256f).Valid);

        // Caulk is a hard-stop void/seal shader even if thin -> must not punch through.
        var thinCaulk = WorldWithBrushes(
            Brush.FromBox(new Vector3(-256, -256, -64), new Vector3(256, 256, 0),
                SuperContents.Solid, 0, "textures/e8/metalfloor"),
            Brush.FromBox(new Vector3(-256, -256, 20), new Vector3(256, 256, 24),
                SuperContents.Solid, 0, "textures/common/caulk"));
        Assert.False(FakeShadowTrace.TraceDrop(thinCaulk.Trace, new Vector3(0, 0, 64), Down, 256f).Valid);
    }

    [Fact]
    public void TraceDrop_LandsOnSolidMovingBrushPlatform_AndIgnoresPlayersItemsAndInvisibleBrushes()
    {
        // Empty space world (no static floor at all).
        var services = WorldWithBrushes();

        // Register a moving brush submodel (*1: func_plat 128x128x16).
        int idx = services.ModelsImpl.Register("*1", new Vector3(-64, -64, -16), new Vector3(64, 64, 0), isBrushModel: true);
        Assert.True(services.ModelsImpl.TryGetModelByIndex(idx, out var platModel));
        platModel.CollisionBrushes = new[]
        {
            Brush.FromBox(new Vector3(-64, -64, -16), new Vector3(64, 64, 0),
                SuperContents.Solid | SuperContents.Opaque, 0, "textures/e8/plat_top"),
        };

        // Solid moving platform at z = 50 receives shadows.
        Entity plat = services.EntityTable.Spawn();
        plat.ClassName = "func_plat";
        plat.Solid = Solid.Bsp;
        services.EntityTable.SetModel(plat, "*1");
        services.EntityTable.SetOrigin(plat, new Vector3(0, 0, 50));

        FakeShadowTrace.DropResult onPlat = FakeShadowTrace.TraceDrop(
            services.Trace, new Vector3(0, 0, 100), Down, 256f);
        Assert.True(onPlat.Valid);
        Assert.True(onPlat.HitEntity);
        Assert.InRange(onPlat.EndPos.Z, 49.9f, 50.1f);

        // Player (Solid.SlideBox) and item (Solid.Trigger) over void are ignored by MoveFilter.NoMonsters.
        Entity player = services.EntityTable.Spawn();
        player.ClassName = "player";
        player.Solid = Solid.SlideBox;
        services.EntityTable.SetSize(player, new Vector3(-16, -16, -24), new Vector3(16, 16, 45));
        services.EntityTable.SetOrigin(player, new Vector3(200, 0, 50));

        Entity item = services.EntityTable.Spawn();
        item.ClassName = "item_health_medium";
        item.Solid = Solid.Trigger;
        services.EntityTable.SetSize(item, new Vector3(-16, -16, 0), new Vector3(16, 16, 32));
        services.EntityTable.SetOrigin(item, new Vector3(200, 0, 10));

        FakeShadowTrace.DropResult overActor = FakeShadowTrace.TraceDrop(
            services.Trace, new Vector3(200, 0, 120), Down, 256f);
        Assert.False(overActor.Valid);

        // Invisible Solid.Bsp brush (EF_NODRAW) over void must NOT receive a shadow.
        Entity hiddenBrush = services.EntityTable.Spawn();
        hiddenBrush.ClassName = "func_wall";
        hiddenBrush.Solid = Solid.Bsp;
        hiddenBrush.Effects = EffectFlags.NoDraw;
        services.EntityTable.SetModel(hiddenBrush, "*1");
        services.EntityTable.SetOrigin(hiddenBrush, new Vector3(400, 0, 50));

        FakeShadowTrace.DropResult overHiddenBrush = FakeShadowTrace.TraceDrop(
            services.Trace, new Vector3(400, 0, 100), Down, 256f);
        Assert.False(overHiddenBrush.Valid);
    }

    [Fact]
    public void IsValidCaster_FiltersInvisibleUnavailableFreedAndNonCasterEntities()
    {
        Entity MakeValidItem() => new()
        {
            ClassName = "item_health_medium",
            Model = "models/items/g_h25.md3",
            Mins = new Vector3(-16, -16, 0),
            Maxs = new Vector3(16, 16, 32),
            ItemAvailable = true,
            Alpha = 1f,
        };

        Assert.True(FakeShadowTrace.IsValidCaster(MakeValidItem(), drawUnavailableAsGhost: false));

        var player = MakeValidItem();
        player.ClassName = "player";
        Assert.True(FakeShadowTrace.IsValidCaster(player, drawUnavailableAsGhost: false));

        var weapon = MakeValidItem();
        weapon.ClassName = "weapon_vortex";
        Assert.True(FakeShadowTrace.IsValidCaster(weapon, drawUnavailableAsGhost: false));

        // EF_NODRAW -> skip
        var noDraw = MakeValidItem();
        noDraw.Effects = EffectFlags.NoDraw;
        Assert.False(FakeShadowTrace.IsValidCaster(noDraw, drawUnavailableAsGhost: true));

        // EF_NOSHADOW -> skip
        var noShadow = MakeValidItem();
        noShadow.Effects = EffectFlags.NoShadow;
        Assert.False(FakeShadowTrace.IsValidCaster(noShadow, drawUnavailableAsGhost: true));

        // Alpha < 0 -> skip
        var negAlpha = MakeValidItem();
        negAlpha.Alpha = -1f;
        Assert.False(FakeShadowTrace.IsValidCaster(negAlpha, drawUnavailableAsGhost: true));

        // Empty model -> skip
        var emptyModel = MakeValidItem();
        emptyModel.Model = "";
        Assert.False(FakeShadowTrace.IsValidCaster(emptyModel, drawUnavailableAsGhost: true));

        // Freed -> skip
        var freed = MakeValidItem();
        freed.IsFreed = true;
        Assert.False(FakeShadowTrace.IsValidCaster(freed, drawUnavailableAsGhost: true));

        // Zero bounds -> skip
        var zeroBounds = MakeValidItem();
        zeroBounds.Mins = Vector3.Zero;
        zeroBounds.Maxs = Vector3.Zero;
        Assert.False(FakeShadowTrace.IsValidCaster(zeroBounds, drawUnavailableAsGhost: true));

        // Non-caster class -> skip
        var prop = MakeValidItem();
        prop.ClassName = "misc_gamemodel";
        Assert.False(FakeShadowTrace.IsValidCaster(prop, drawUnavailableAsGhost: true));

        // Unavailable pickup: skipped when ghost items are disabled, allowed when drawn as ghost.
        var pickedUp = MakeValidItem();
        pickedUp.ItemAvailable = false;
        Assert.False(FakeShadowTrace.IsValidCaster(pickedUp, drawUnavailableAsGhost: false));
        Assert.True(FakeShadowTrace.IsValidCaster(pickedUp, drawUnavailableAsGhost: true));
    }
}
