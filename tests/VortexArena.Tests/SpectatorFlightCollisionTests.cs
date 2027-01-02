using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>What stops a free-flying spectator. The server and the client's prediction both move it with this code,
/// and a wall that only one of them sees pulls the camera back on every snapshot.</summary>
[Collection("GlobalState")]
public sealed class SpectatorFlightCollisionTests
{
    [Theory]
    [InlineData(true, false, MoveType.FlyWorldOnly)]
    [InlineData(false, false, MoveType.Noclip)]
    [InlineData(true, true, MoveType.Noclip)] // the map editor always flies through the level
    public void The_Setting_Picks_The_Flight_Mode(bool clipped, bool editor, MoveType expected)
        => Assert.Equal(expected, ClientManager.ObserverMoveType(clipped, editor));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Walls_Stop_A_Clipped_Spectator_And_Players_Do_Not(bool predicted)
    {
        IEngineServices? previous = Api.Services;
        try
        {
            var map = new CollisionWorld();
            map.AddBrush(Brush.FromBox(new(200, -500, -500), new(232, 500, 500), SuperContents.Solid));
            Api.Services = new EngineServices(map);

            Entity other = Api.Entities.Spawn();
            other.Solid = Solid.SlideBox;
            Api.Entities.SetSize(other, new(-16, -16, -24), new(16, 16, 45));
            Api.Entities.SetOrigin(other, new(100, 0, 0));

            Assert.InRange(FlyAhead(MoveType.FlyWorldOnly, predicted), 183.9f, 184f);
            Assert.True(FlyAhead(MoveType.Noclip, predicted) > 300f);
        }
        finally { Api.Services = previous; }
    }

    [Fact]
    public void Prediction_Flies_As_Fast_As_The_Server()
    {
        IEngineServices? previous = Api.Services;
        try
        {
            Api.Services = new EngineServices(new CollisionWorld());
            var observer = new Player { IsObserver = true, SpectatorSpeed = 2.5f };
            var predicted = new Entity { SpectatorSpeed = 2.5f };
            var physics = new PlayerPhysics();
            foreach (Entity e in new[] { observer, predicted })
            {
                e.MoveType = MoveType.Noclip;
                e.Flags = EntFlags.Client | EntFlags.JumpReleased;
                e.Mins = new(-16, -16, -24);
                e.Maxs = new(16, 16, 25);
                for (int i = 0; i < 72; i++)
                    physics.Move(e, new MovementInput
                    {
                        MoveValues = new(i < 50 ? 360 : 0, 0, 0), FrameTime = 1f / 72f, Predicted = e == predicted,
                    });
            }
            Assert.True(observer.Origin.X > 400f);
            Assert.Equal(observer.Origin, predicted.Origin);
        }
        finally { Api.Services = previous; }
    }

    private static float FlyAhead(MoveType flight, bool predicted)
    {
        Entity e = Api.Entities.Spawn();
        e.MoveType = flight;
        e.Solid = Solid.Not;
        e.Flags = EntFlags.Client | EntFlags.JumpReleased;
        e.Mins = new(-16, -16, -24);
        e.Maxs = new(16, 16, 25);
        var physics = new PlayerPhysics();
        for (int i = 0; i < 144; i++)
            physics.Move(e, new MovementInput { MoveValues = new(360, 0, 0), FrameTime = 1f / 72f, Predicted = predicted });
        float x = e.Origin.X;
        Api.Entities.Remove(e);
        return x;
    }
}
