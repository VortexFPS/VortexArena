using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using VortexArena.Server.Bot.Neural;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public class MonsterNavigationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ZombieReachesGoalAroundWallWithEitherBotPolicy(bool neural)
    {
        var collision = new CollisionWorld();
        collision.AddBrush(Brush.FromBox(new(-512, -512, -64), new(512, 512, 0), SuperContents.Solid));
        collision.AddBrush(Brush.FromBox(new(-32, -160, 0), new(32, 512, 192), SuperContents.Solid));
        collision.BuildGrid();
        var world = new GameWorld(collision, [new("worldspawn"), new("info_player_deathmatch", new(256, 0, 32))]);
        world.Boot("dm", applyStartupOverrides: cv => cv.Set("bot_neural", neural ? "1" : "0"));
        world.GameStartTime = 0;
        var monster = Api.Entities.Spawn();
        try
        {
            Api.Entities.SetOrigin(monster, new(-96, 0, 25));
            Assert.True(MonsterAI.SpawnFromMap(Monsters.ByName("zombie")!, monster, checkAppear: false));
            var state = MonsterAI.StateOf(monster)!;
            state.SpawnTime = 0;
            state.MoveFlags = MonsterAI.MonsterMove_NoMove;
            var goal = state.MonsterMoveTo = new(192, 0, 24);
            Vector3? Target() => world.ServerServices.WalkTarget(monster, goal);
            Target();
            world.NeuralBots!.WaitForBake(TimeSpan.FromSeconds(10));
            Assert.True(SpinWait.SpinUntil(() => Target() != null, TimeSpan.FromSeconds(5)));
            Assert.True(Target()!.Value.Y < 0);
            monster.Flags |= EntFlags.Fly;
            Assert.Null(Target());
            monster.Flags &= ~EntFlags.Fly;
            monster.Flags |= EntFlags.Swim;
            Assert.Null(Target());
            monster.Flags &= ~EntFlags.Swim;
            Assert.Null(world.ServerServices.WalkTarget(monster, new(4096, 4096, 24)));
            for (int i = 0; i < 720 && Vector3.Distance(monster.Origin, goal) > 64; i++)
                world.Frame(SimulationLoop.TicRate);
            Assert.True(Vector3.Distance(monster.Origin, goal) <= 64, monster.Origin.ToString());
            Assert.Equal(goal, state.MonsterMoveTo);
            if (!neural)
            {
                Assert.Null(world.Bots.Neural);
                var field = world.NeuralBots.Field;
                world.ApplyBotPolicy("auto");
                Assert.Same(field, world.Bots.Neural!.Field);
            }
        }
        finally
        {
            MonsterAI.Forget(monster);
            world.Shutdown();
        }
    }

    [Fact]
    public void NoCachedFieldAndBakeDisabledPreservesDirectMovement()
    {
        var collision = new CollisionWorld();
        collision.AddBrush(Brush.FromBox(new(-512, -512, -64), new(512, 512, 0), SuperContents.Solid));
        collision.BuildGrid();
        var world = new GameWorld(collision, [new("worldspawn"), new("info_player_deathmatch", new(256, 0, 32))]);
        world.Boot("dm", applyStartupOverrides: cv =>
        {
            cv.Set("bot_neural", "0");
            cv.Set("bot_neural_bake", "0");
        });
        world.GameStartTime = 0;
        var monster = Api.Entities.Spawn();
        try
        {
            Api.Entities.SetOrigin(monster, new(0, 0, 25));
            Assert.True(MonsterAI.SpawnFromMap(Monsters.ByName("zombie")!, monster, checkAppear: false));
            var state = MonsterAI.StateOf(monster)!;
            state.SpawnTime = 0;
            state.MonsterMoveTo = new(300, 0, 25);
            MonsterAI.Move(monster, state);
            Assert.True(monster.Velocity.X > 0);
            Assert.False(world.NeuralBots!.Baking);
            Assert.Null(world.NeuralBots.Field);
        }
        finally
        {
            MonsterAI.Forget(monster);
            world.Shutdown();
        }
    }

    [Fact]
    public void WalkersCannotUseJumpAcrossGap()
    {
        var collision = new CollisionWorld();
        collision.AddBrush(Brush.FromBox(new(-320, -160, -64), new(-48, 160, 0), SuperContents.Solid));
        collision.AddBrush(Brush.FromBox(new(48, -160, -64), new(320, 160, 0), SuperContents.Solid));
        collision.BuildGrid();
        Api.Services = new EngineServices(collision);
        var field = NavFieldBaker.Bake(collision, "gap", 1);
        var start = new Vector3(-160, 0, 24);
        var goal = new Vector3(160, 0, 24);
        Assert.True(NavDistanceField.Build(field, goal).DistanceAt(start) < NavDistanceField.Unreachable);
        NavDistanceField? walk = null;
        Assert.True(SpinWait.SpinUntil(() => (walk = NavDistanceField.RequestWalk(field, goal, 18)) != null,
            TimeSpan.FromSeconds(5)));
        Assert.Equal(NavDistanceField.Unreachable, walk!.DistanceAt(start));
        Assert.Same(walk, NavDistanceField.RequestWalk(field, goal, 18));
    }
}
