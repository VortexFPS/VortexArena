using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Formats.Vmap;
using VortexArena.Engine.Collision;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class CtfFlagPlacementTests
{
    [Theory]
    [InlineData(80f, 38f)]
    [InlineData(69.5f, 45f)]
    public void DropUnderCeilingFitsAndRegainsNormalSizeInOpenSpace(float ceiling, float top)
    {
        var collision = new CollisionWorld();
        collision.AddBrush(Brush.FromBox(new(-100, -100, -64), new(100, 100, 0), SuperContents.Solid));
        collision.AddBrush(Brush.FromBox(new(-100, -100, ceiling), new(100, 100, 150), SuperContents.Solid));
        var world = new GameWorld(collision, new List<EntityDict> { new("item_flag_team2", new(500, 0, 0)) });
        world.Boot("ctf");
        var ctf = Assert.IsType<Ctf>(world.GameType);
        var flag = ctf.Flags[Teams.Blue];
        var carrier = new Player
        {
            Team = Teams.Red, Flags = EntFlags.Client, Origin = new(0, 0, 24.1f),
            Mins = new(-16, -16, -24), Maxs = new(16, 16, 45),
        };
        Assert.True(ctf.Pickup(carrier, flag));
        ctf.DropFlag(carrier);
        var entity = flag.Entity!;
        Assert.Equal(top, entity.Maxs.Z);
        Assert.InRange(entity.Origin.Z + top, ceiling - 0.1f, ceiling);
        Api.Entities.SetOrigin(entity, new(250, 0, 64));
        entity.Think!(entity);
        Assert.Equal(new Vector3(30, 30, 38), entity.Maxs);
    }

    [Theory]
    [InlineData("item_flag_team1", Teams.Red)]
    [InlineData("item_flag_neutral", Teams.None)]
    public void FlagSettlesOnPlatformAndReturnsToTheSameSpot(string name, int team)
    {
        var collision = new CollisionWorld();
        collision.AddBrush(Brush.FromBox(new(-100, -100, 0), new(100, 100, 24), SuperContents.Solid));
        var world = new GameWorld(collision, new List<EntityDict> { new(name, new(0, 0, 96)) });
        world.Boot("ctf");
        var ctf = Assert.IsType<Ctf>(world.GameType);
        var flag = ctf.Flags[team];
        var entity = flag.Entity!;
        Assert.Equal(new Vector3(-30, -30, -32), entity.Mins);
        Assert.Equal(new Vector3(30, 30, 38), entity.Maxs);
        Assert.InRange(entity.Origin.Z, 56f, 56.1f);
        Assert.Equal(entity.Origin, flag.HomeOrigin);
        Assert.Equal(entity.Origin, entity.GtSpawnOrigin);
        Assert.Equal(entity.Origin, Assert.Single(Api.Entities.FindByClass("ctf_captureshield")).Origin);
        Api.Entities.SetOrigin(entity, new(500, 0, 50));
        ctf.RespawnFlagEntity(flag);
        Assert.Equal(flag.HomeOrigin, entity.Origin);
    }

    [Theory]
    [InlineData("noalign")]
    [InlineData("spawnflags")]
    public void SuspendedFlagKeepsAuthoredHeightAndScale(string key)
    {
        var collision = new CollisionWorld();
        collision.AddBrush(Brush.FromBox(new(-100, -100, -64), new(100, 100, 0), SuperContents.Solid));
        var mapFlag = new EntityDict("item_flag_team2", new(0, 0, 96));
        mapFlag.Fields[key] = "1";
        mapFlag.Fields["scale"] = "0.75";
        var world = new GameWorld(collision, new List<EntityDict> { mapFlag });
        world.Boot("ctf");
        var ctf = Assert.IsType<Ctf>(world.GameType);
        var flag = ctf.Flags[Teams.Blue];
        var entity = flag.Entity!;
        Assert.Equal(128f, entity.Origin.Z);
        Assert.Equal(0.75f, entity.ScaleFactor);
        Assert.Equal(new Vector3(-40, -40, -43), entity.Mins);
        Assert.Equal(new Vector3(40, 40, 51), entity.Maxs);
        entity.ScaleFactor = Ctf.FlagVehicleScale;
        ctf.RespawnFlagEntity(flag);
        Assert.Equal(0.75f, entity.ScaleFactor);
    }

    [Fact]
    public void NeutralFlagDoesNotSurviveAMapChange()
    {
        var neutral = new List<EntityDict> { new("item_flag_neutral") };
        var teams = new List<EntityDict> { new("item_flag_team1"), new("item_flag_team2") };
        var first = new GameWorld(new CollisionWorld(), neutral);
        first.Boot("ctf");
        Assert.True(Assert.IsType<Ctf>(first.GameType).OneFlag);

        var next = new GameWorld(new CollisionWorld(), teams);
        next.Boot("ctf");
        var ctf = Assert.IsType<Ctf>(next.GameType);
        Assert.False(ctf.OneFlag);
        Assert.Null(ctf.NeutralFlag);
        Assert.Equal(2, ctf.FlagEntities.Count);

        next.RespawnMapEntities(neutral);
        Assert.True(ctf.OneFlag);
        Assert.Single(ctf.FlagEntities);
        Assert.Single(Api.Entities.FindByClass("item_flag_team"));
        Assert.Single(Api.Entities.FindByClass("ctf_captureshield"));
    }

    [Fact]
    public void ImplosionFlagsRestOnTheirBases()
    {
        using var vfs = new VirtualFileSystem();
        if (!TestPaths.HasData || !vfs.MountContentRoot(TestPaths.Data) || !vfs.Exists("maps/implosion.bsp"))
            return;
        var bsp = BspReader.Read(vfs.ReadBytes("maps/implosion.bsp"));
        var collision = BspCollisionBuilder.Build(bsp).World;
        collision.BuildGrid();
        var ents = new List<EntityDict>();
        foreach (var fields in bsp.Entities)
        {
            if (!fields.TryGetValue("classname", out string? name) || name is not ("item_flag_team1" or "item_flag_team2"))
                continue;
            Assert.True(VmapEntity.TryParseVector(fields["origin"], out var origin));
            ents.Add(new(name, origin));
        }
        var world = new GameWorld(collision, ents);
        world.Boot("ctf");
        var ctf = Assert.IsType<Ctf>(world.GameType);
        Assert.Equal(2, ctf.Flags.Count);
        foreach (var flag in ctf.Flags.Values)
            Assert.InRange(flag.HomeOrigin.Z, 160f, 160.1f);
    }
}
