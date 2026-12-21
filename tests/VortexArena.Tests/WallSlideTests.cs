using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public class WallSlideTests
{
    // A triangular prism with the same 45-degree face as Go's concrete wall.
    // Keep the world coordinates: rounding a wall-parallel sweep here can make
    // the hull hit the same plane twice without advancing at all.
    private static EngineServices GoWall()
    {
        var world = new CollisionWorld();
        var normal = Vector3.Normalize(new Vector3(1, 1, 0));
        var a = new Vector3(3224, 760, -608);
        var b = new Vector3(3528, 456, -608);
        var c = new Vector3(3224, 456, -608);
        var up = new Vector3(0, 0, 352);
        world.AddBrush(new Brush(new BrushPlane[]
        {
            new(normal, Vector3.Dot(normal, a)),
            new(-Vector3.UnitX, -a.X), new(-Vector3.UnitY, -b.Y),
            new(Vector3.UnitZ, -256), new(-Vector3.UnitZ, 608),
        }, new[] { a, b, c, a + up, b + up, c + up }, System.Array.Empty<Vector3>(),
            SuperContents.Solid) { HasAabbPlanes = true });
        world.AddBrush(Brush.FromBox(new(3000, 400, -640), new(3600, 1000, -568), SuperContents.Solid));
        var services = new EngineServices(world);
        services.TraceImpl.DarkPlacesArithmetic = true;
        return services;
    }

    [Theory]
    [InlineData(64, false)]
    [InlineData(144, true)]
    [InlineData(240, true)]
    public void PressingIntoWall_MatchesFreeFallThroughLanding(int hz, bool predicted)
    {
        var saved = Api.Services;
        var preset = MovementParameters.PresetProvider;
        var prediction = MovementParameters.PredictionOverride;
        try
        {
            Api.Services = GoWall();
            MovementParameters.PresetProvider = null;
            MovementParameters.PredictionOverride = null;
            var physics = new PlayerPhysics();
            var start = new Vector3(3280, 736, -416);
            var falling = new Vector3(0, 0, -300);
            var slide = new Entity { Origin = start, Velocity = falling, Gravity = 1 };
            var free = new Entity { Origin = start + 100 * Vector3.UnitX, Velocity = falling, Gravity = 1 };
            var input = new MovementInput
            {
                FrameTime = 1f / hz, Predicted = predicted,
                ViewAngles = new(0, 201, 0), MoveValues = new(360, 0, 0),
            };
            for (int tick = 0; tick < hz && !free.OnGround; tick++)
            {
                physics.Move(free, input with { MoveValues = Vector3.Zero });
                physics.Move(slide, input);
                Assert.Equal(free.Origin.Z, slide.Origin.Z, 2);
                Assert.Equal(free.Velocity.Z, slide.Velocity.Z, 3);
                Assert.Equal(free.OnGround, slide.OnGround);
                // The player's nearest corner must stay on the open side of x + y = 3984.
                Assert.InRange(slide.Origin.X + slide.Origin.Y, 4015.999f, 4016.05f);
            }
            Assert.True(slide.OnGround);
            Assert.True(slide.Origin.X < start.X && slide.Origin.Y > start.Y);
        }
        finally
        {
            Api.Services = saved;
            MovementParameters.PresetProvider = preset;
            MovementParameters.PredictionOverride = prediction;
        }
    }
}
