using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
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

    // A platform whose floor is level with the joint between the two brushes of the wall beside it, 160 above the
    // ground: Stormkeep's wall at x = 1792, next to the mega health. The lower brush comes first, so at a tie the
    // trace reports its top, as it does there.
    private static EngineServices SeamWall(float seam = 0f, float lowerFace = 1792f)
    {
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new(lowerFace, -2000, -400), new(1900, 2000, seam), SuperContents.Solid));
        world.AddBrush(Brush.FromBox(new(1792, -2000, seam), new(1900, 2000, 400), SuperContents.Solid));
        world.AddBrush(Brush.FromBox(new(1400, 0, -16), new(1792, 400, 0), SuperContents.Solid));
        world.AddBrush(Brush.FromBox(new(1000, -2000, -400), new(1900, 2000, -160), SuperContents.Solid));
        var services = new EngineServices(world);
        services.TraceImpl.DarkPlacesArithmetic = true;
        return services;
    }

    private static void WithServices(EngineServices services, System.Action<PlayerPhysics> run)
    {
        var saved = Api.Services;
        var preset = MovementParameters.PresetProvider;
        var prediction = MovementParameters.PredictionOverride;
        try
        {
            Api.Services = services;
            MovementParameters.PresetProvider = null;
            MovementParameters.PredictionOverride = null;
            run(new PlayerPhysics());
        }
        finally
        {
            Api.Services = saved;
            MovementParameters.PresetProvider = preset;
            MovementParameters.PredictionOverride = prediction;
        }
    }

    // Forward and right, which at these angles heads into the wall and a little along it, off the platform's end.
    private static MovementInput IntoWall(int hz, bool predicted, float yaw = 30) => new()
    {
        FrameTime = 1f / hz, Predicted = predicted, ViewAngles = new(0, yaw, 0), MoveValues = new(360, 360, 0),
    };

    // Whether a seam catches the hull depends on how far it moved into the wall that tick, so try many approaches.
    [Theory]
    [InlineData(72, false)]
    [InlineData(72, true)]
    [InlineData(144, true)]
    [InlineData(250, true)]
    public void WalkingOffLedgeAlongWallSeam_FallsAndLandsOnce(int hz, bool predicted) => WithServices(SeamWall(), physics =>
    {
        for (int yaw = -10; yaw <= 30; yaw += 5)
            for (int from = 1760; from <= 1775; from += 5)
            {
                var player = new Entity
                {
                    Origin = new(from, 200, 24.03125f), Mins = new(-16, -16, -24), Maxs = new(16, 16, 45),
                    Gravity = 1, Flags = EntFlags.OnGround,
                };
                int landings = 0;
                for (int tick = 0; tick < 6 * hz && (landings == 0 || player.Origin.Y > -100f); tick++)
                {
                    bool was = player.OnGround;
                    physics.Move(player, IntoWall(hz, predicted, yaw));
                    if (player.OnGround && !was) landings++;
                    if (player.OnGround && player.Origin.Y < -17f) // past the platform only the ground holds the player
                        Assert.True(player.Origin.Z < -135f, $"yaw {yaw} from {from}: on ground at {player.Origin}");
                }
                Assert.True(landings == 1 && player.OnGround, $"yaw {yaw} from {from}: landed {landings} times, at {player.Origin}");
            }
    });

    [Fact]
    public void FallingPastWallSeam_IsNotSlowed() => WithServices(SeamWall(seam: -60f), physics =>
    {
        var start = new Vector3(1775.96875f, -300, 24.03125f);
        var slide = new Entity { Origin = start, Mins = new(-16, -16, -24), Maxs = new(16, 16, 45), Gravity = 1 };
        var free = new Entity { Origin = start - 200 * Vector3.UnitX, Mins = slide.Mins, Maxs = slide.Maxs, Gravity = 1 };
        for (int tick = 0; tick < 200 && !free.OnGround; tick++)
        {
            physics.Move(free, IntoWall(144, true) with { MoveValues = Vector3.Zero });
            physics.Move(slide, IntoWall(144, true));
            Assert.Equal(free.Origin.Z, slide.Origin.Z, 2);
            Assert.Equal(free.OnGround, slide.OnGround);
        }
        Assert.True(slide.OnGround);
    });

    // A ledge that sticks out of the wall is a floor, however narrow.
    [Theory]
    [InlineData(1f)]
    [InlineData(4f)]
    [InlineData(24f)]
    public void LandingOnNarrowLedgeAgainstWall_StillCounts(float width) => WithServices(SeamWall(seam: -60f, lowerFace: 1792f - width), physics =>
    {
        var player = new Entity
        {
            Origin = new(1700, -300, 24), Velocity = new(300, 0, 0), Mins = new(-16, -16, -24), Maxs = new(16, 16, 45), Gravity = 1,
        };
        for (int tick = 0; tick < 72; tick++)
            physics.Move(player, IntoWall(72, false));
        Assert.True(player.OnGround);
        Assert.Equal(-60f + 24.03125f, player.Origin.Z, 2);
    });

    [Fact]
    public void JumpingOntoPlatformEdge_StillLands() => WithServices(SeamWall(), physics =>
    {
        var player = new Entity
        {
            Origin = new(1600, -60, 40), Velocity = new(0, 320, 0), Mins = new(-16, -16, -24), Maxs = new(16, 16, 45), Gravity = 1,
        };
        var input = new MovementInput { FrameTime = 1f / 72, ViewAngles = new(0, 90, 0), MoveValues = new(360, 0, 0) };
        int landings = 0;
        for (int tick = 0; tick < 40; tick++)
        {
            bool was = player.OnGround;
            physics.Move(player, input);
            if (player.OnGround && !was) landings++;
        }
        Assert.Equal(1, landings);
        Assert.Equal(24.03125f, player.Origin.Z, 2);
    });

    // The real thing, at spots found by walking every ledge near Stormkeep's mega health. Without the seam check
    // these land 53 and 110 times.
    [Theory]
    [InlineData(72, 1768.37f, 152.61f, 24.03125f, 30f)]
    [InlineData(144, 1768.37f, -207.39f, -7.9687576f, 78.7f)]
    public void Stormkeep_LedgesBesideMegaHealth_DoNotHoldThePlayer(int hz, float x, float y, float z, float yaw)
    {
        using var vfs = new VirtualFileSystem();
        if (!TestPaths.HasData || !vfs.MountContentRoot(TestPaths.Data) || !vfs.Exists("maps/stormkeep.bsp"))
            return;
        var built = BspCollisionBuilder.Build(BspReader.Read(vfs.ReadBytes("maps/stormkeep.bsp")));
        WithServices(new EngineServices(built.World), physics =>
        {
            var player = new Entity
            {
                Origin = new(x, y, z), Mins = new(-16, -16, -24), Maxs = new(16, 16, 45), Gravity = 1, Flags = EntFlags.OnGround,
            };
            int landings = 0;
            for (int tick = 0; tick < 1.6f * hz; tick++)
            {
                bool was = player.OnGround;
                physics.Move(player, IntoWall(hz, true, yaw));
                if (player.OnGround && !was) landings++;
            }
            Assert.InRange(landings, 0, 2);
            Assert.True(player.Origin.Z < z - 20f, $"still at the ledge's height: {player.Origin}");
        });
    }
}
