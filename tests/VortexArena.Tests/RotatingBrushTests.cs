using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class RotatingBrushTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RotatorSpinsAtItsPivotAndOnlyBlocksWithClipGeometry(bool solid)
    {
        var pivot = new Vector3(368, 384, -208);
        var ring = new EntityDict("func_rotating", pivot);
        ring.Fields["model"] = "*14";
        var mins = new Vector3(-40, -40, -48);
        var maxs = new Vector3(40, 40, 16);
        var clips = solid ? new[] { Brush.FromBox(mins, maxs, SuperContents.Solid) } : System.Array.Empty<Brush>();
        var previous = Api.Services;
        var world = new GameWorld(new CollisionWorld(), new[] { ring })
        {
            BrushModels = new[] { new BspCollisionBuilder.Submodel("*14", mins, maxs, clips) },
        };
        try
        {
            world.Boot("ctf");
            var rotor = world.Services.EntityTable.All.Single(e => e.ClassName == "func_rotating");
            world.Frame(0.05f);
            Assert.Equal(pivot, rotor.Origin);
            Assert.True(rotor.Angles.Y > 0);
            Assert.Equal(solid ? Solid.Bsp : Solid.Not, rotor.Solid);
            Assert.True(Net.BrushSnapshot.TryCreate(rotor.Index, rotor, out var pose));
            Assert.Equal(!solid, pose.Flags.HasFlag(Net.NetEntityFlags.NonSolidBrush));
            Assert.Equal(rotor.Angles, pose.Angles);
            var trace = world.Services.TraceImpl.Trace(pivot + Vector3.UnitX * 100,
                new(-16, -16, -24), new(16, 16, 45), pivot, MoveFilter.Normal, null);
            Assert.Equal(solid, trace.Ent == rotor);

            var stopped = rotor.Angles;
            rotor.Use!(rotor, rotor);
            world.Frame(0.05f);
            Assert.Equal(stopped, rotor.Angles);
            rotor.Use(rotor, rotor);
            world.Frame(0.05f);
            Assert.True(rotor.Angles.Y > stopped.Y);
            Assert.Equal(pivot, rotor.Origin);
        }
        finally
        {
            world.Shutdown();
            Api.Services = previous;
        }
    }
}
