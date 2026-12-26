using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Vfs;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class BarrelCollisionTests
{
    private const string Barrel = "models/containers/barrel01.md3";

    [Fact]
    public void NativeMapBarrelsMatchDarkPlacesShotsAndMovement()
    {
        using var files = new VirtualFileSystem();
        if (!files.MountContentRoot(TestPaths.Data) || !files.Exists(Barrel)) return;

        // Catharsis edicts 4177 and 4174. Expected contacts from golden/dp-traces/barrels-catharsis.txt.
        var tipped = new EntityDict("misc_breakablemodel", new(820.799927f, 2512.79956f, -288.000183f),
            new(16.674313f, 25.786049f, -88.020752f));
        var upright = new EntityDict("misc_breakablemodel", new(1006.4007f, 1849.3844f, -288f));
        upright.Fields["health"] = tipped.Fields["health"] = "25";
        upright.Fields["dmg"] = "40";
        upright.Fields["dmg_radius"] = "190";
        upright.Fields["dmg_edge"] = "30";
        upright.Fields["angle"] = "44.586792";
        tipped.Fields["model"] = upright.Fields["model"] = Barrel;
        var previous = Api.Services;
        var world = new GameWorld(new CollisionWorld(), new[] { tipped, upright });
        var models = new ModelCollisionCache(files);
        world.Services.EntityTable.MeshModels = models;
        try
        {
            world.Boot("dm");
            var trace = world.Services.TraceImpl;
            var shot = trace.Trace(new(847.049f, 2484.46f, -286), default, default,
                new(776.886f, 2565.523f, -286), MoveFilter.Normal, null);
            Assert.Equal(tipped.Origin, shot.Ent?.Origin);
            Assert.InRange(Vector3.Distance(shot.EndPos, new(822.04877f, 2513.34404f, -286)), 0, 0.01f);
            var drop = trace.Trace(new(1013.729f, 1838.804f, -193.22f), new(-5, -5, 0), new(5, 5, 10),
                new(1013.729f, 1838.804f, -286), MoveFilter.Normal, null);
            Assert.Equal(upright.Origin, drop.Ent?.Origin);
            Assert.InRange(drop.EndPos.Z, -243.23f, -243.17f);

            // The broadphase box extends past the curved side. A shot through its corner must miss.
            Vector3 corner = upright.Origin + new Vector3(20, 20, 0);
            Assert.Null(trace.Trace(corner + Vector3.UnitZ * 60, default, default, corner, MoveFilter.Normal, null).Ent);
            // A full player hull stops against the side, then passes through after the barrel explodes.
            TraceResult Walk() => trace.Trace(upright.Origin + new Vector3(-80, 0, 24), new(-16, -16, -24),
                new(16, 16, 45), upright.Origin + new Vector3(80, 0, 24), MoveFilter.Normal, null);
            Assert.Same(drop.Ent, Walk().Ent);
            Combat.Damage(drop.Ent!, null, null, 30, "rifle", drop.EndPos, default);
            Assert.Null(Walk().Ent);
            Assert.Equal(1, models.ModelsRead);
        }
        finally { world.Shutdown(); Api.Services = previous; }
    }

    [Fact]
    public void DestructionRemovesCollisionUntilRespawnAreaIsClear()
    {
        var map = new CollisionWorld();
        map.AddBrush(Brush.FromBox(new(-100, -100, -100), new(100, 100, 0), SuperContents.Solid));
        map.BuildGrid();
        var dict = new EntityDict("misc_breakablemodel");
        dict.Fields["health"] = "25";
        dict.Fields["respawntime"] = "35";
        dict.Fields["respawntimejitter"] = "10";
        dict.Fields["dmg_radius"] = "190";
        dict.Fields["dmg_edge"] = "30";
        var previous = Api.Services;
        var world = new GameWorld(map, new[] { dict });
        try
        {
            world.Boot("dm");
            var e = Api.Entities.FindByClass(dict.ClassName).Single();
            Api.Entities.SetSize(e, new(-16), new(16));
            Entity? Shoot() => Api.Trace.Trace(new(-32, 0, 8), default, default, new(32, 0, 8), MoveFilter.Normal, null).Ent;
            Assert.Same(e, Shoot());
            Assert.Equal(190, e.DmgRadius);
            Assert.Equal(30, e.DmgEdge);
            Combat.Damage(e, null, null, 30, "rifle", e.Origin, default);
            Assert.Null(Shoot());
            Assert.InRange(e.NextThink - world.Time, 25, 45);

            var occupant = Api.Entities.Spawn();
            occupant.Solid = Solid.SlideBox;
            Api.Entities.SetSize(occupant, new(-8), new(8));
            e.Think!(e);
            Assert.Equal(Solid.Not, e.Solid);
            Assert.Equal(world.Time + 5, e.NextThink);
            Api.Entities.Remove(occupant);
            e.Think!(e);
            Assert.Same(e, Shoot());
            Assert.Equal(25, e.Health);
        }
        finally { world.Shutdown(); Api.Services = previous; }
    }
}
