using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Diagnostics;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Godot-free unit tests for deterministic GPU resource disposal ordering and multi-map world-resource
/// retention/forgetting policies (F7-A).
/// </summary>
public sealed class ResourceDisposalAndRetentionTests
{
    private sealed record FakeResource(string Name, ResourceOwnershipTier Tier);

    [Fact]
    public void SortOwnerFirstOrdersOwnersThenIntermediatesThenLeavesPreservingRelativeOrder()
    {
        var inputs = new FakeResource?[]
        {
            new("albedo_tex", ResourceOwnershipTier.Leaf),
            new("wall_mat", ResourceOwnershipTier.Intermediate),
            new("cell_mesh_0", ResourceOwnershipTier.Owner),
            null,
            new("lightmap_tex", ResourceOwnershipTier.Leaf),
            new("sky_env", ResourceOwnershipTier.Intermediate),
            new("cell_mesh_1", ResourceOwnershipTier.Owner),
            new("hero_skin", ResourceOwnershipTier.Owner),
            new("sky_mat", ResourceOwnershipTier.Intermediate),
            new("mega_array", ResourceOwnershipTier.Leaf),
        };

        List<FakeResource> ordered = ResourceDisposalOrder.SortOwnerFirst(inputs, static r => r.Tier);

        Assert.Equal(
            new[]
            {
                "cell_mesh_0", "cell_mesh_1", "hero_skin",
                "wall_mat", "sky_env", "sky_mat",
                "albedo_tex", "lightmap_tex", "mega_array",
            },
            ordered.Select(r => r.Name).ToArray());
    }

    [Fact]
    public void WorldResourceScopeKeepsSameMapAndNonWorldAssetsWhileForgettingEarlierMapWalls()
    {
        var scope = new WorldResourceScope();
        Assert.False(scope.HasLevelScope);
        Assert.False(scope.LevelTrimDue);

        // First map: bromine
        scope.BeginLevel("bromine");
        Assert.True(scope.HasLevelScope);
        Assert.False(scope.LevelTrimDue);
        scope.TagMaterial("textures/bromine/wall_a");
        scope.TagMaterial("textures/shared/trim");
        scope.TagTexture("textures/bromine/wall_a.tga");
        scope.TagTexture("textures/shared/trim.tga");
        scope.TagCube("env/bromine_cube");

        // Replaying the same map must not mark trim due or forget active resources.
        scope.BeginLevel("BROMINE");
        Assert.False(scope.LevelTrimDue);
        scope.TagMaterial("textures/bromine/wall_a");
        scope.TagMaterial("textures/shared/trim");
        scope.TagTexture("textures/bromine/wall_a.tga");
        scope.TagTexture("textures/shared/trim.tga");
        Assert.False(scope.IsStaleWorldMaterial("textures/bromine/wall_a"));
        Assert.False(scope.TryTakeStaleWorldTexture("textures/bromine/wall_a.tga"));

        // Switching to a different map: graphite_b2 (shares trim, drops bromine wall & cube).
        scope.BeginLevel("graphite_b2");
        Assert.True(scope.LevelTrimDue);
        scope.TagMaterial("textures/shared/trim");
        scope.TagMaterial("textures/graphite/floor");
        scope.TagTexture("textures/shared/trim.tga");
        scope.TagTexture("textures/graphite/floor.tga");
        scope.TagCube("env/graphite_cube");

        // Earlier map world material is stale; active map & non-world weapon materials are protected.
        Assert.True(scope.IsStaleWorldMaterial("textures/bromine/wall_a"));
        Assert.False(scope.IsStaleWorldMaterial("textures/shared/trim"));
        Assert.False(scope.IsStaleWorldMaterial("textures/graphite/floor"));
        Assert.False(scope.IsStaleWorldMaterial("models/weapons/v_nex model"));

        scope.ForgetMaterials(new[] { "textures/bromine/wall_a" });
        Assert.False(scope.IsStaleWorldMaterial("textures/bromine/wall_a"));

        // Earlier map world texture is taken once; shared, active, and non-world model/HUD textures stay untouched.
        Assert.True(scope.TryTakeStaleWorldTexture("textures/bromine/wall_a.tga"));
        Assert.False(scope.TryTakeStaleWorldTexture("textures/bromine/wall_a.tga")); // already forgotten
        Assert.False(scope.TryTakeStaleWorldTexture("textures/shared/trim.tga"));
        Assert.False(scope.TryTakeStaleWorldTexture("textures/graphite/floor.tga"));
        Assert.False(scope.TryTakeStaleWorldTexture("models/player/meridian.tga"));

        // Reflection cube tracking
        Assert.False(scope.IsActiveLevelCube("env/bromine_cube"));
        Assert.True(scope.IsActiveLevelCube("env/graphite_cube"));

        scope.EndLevelTrim();
        Assert.False(scope.LevelTrimDue);

        // Full reset (private loader release/recycle)
        scope.Clear();
        Assert.False(scope.HasLevelScope);
        Assert.False(scope.LevelTrimDue);
        Assert.False(scope.IsActiveLevelCube("env/graphite_cube"));
        Assert.False(scope.TryTakeStaleWorldTexture("textures/graphite/floor.tga"));
    }

    [Fact]
    public void WorldResourceScopeRetainsTrimDueAcrossConsecutiveDifferentLevelsUntilTrimmed()
    {
        var scope = new WorldResourceScope();
        scope.BeginLevel("map_a");
        scope.TagTexture("textures/a.tga");

        // Switch to map_b, then immediately back to map_a before trim ran: trim must remain due so map_b's walls still trim.
        scope.BeginLevel("map_b");
        Assert.True(scope.LevelTrimDue);
        scope.TagTexture("textures/b.tga");

        scope.BeginLevel("map_a");
        Assert.True(scope.LevelTrimDue);
        scope.TagTexture("textures/a.tga");

        Assert.True(scope.TryTakeStaleWorldTexture("textures/b.tga"));
        Assert.False(scope.TryTakeStaleWorldTexture("textures/a.tga"));
    }
}
