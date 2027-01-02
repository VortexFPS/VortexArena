using System.Collections.Generic;
using System.Threading;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Common.Math;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class Wave23PathfindingAndDecisionTests(ITestOutputHelper output)
{
    [Fact]
    public void LiveCtfMapGauntlet()
    {
        RunGauntlet(null);
    }

    internal void RunGauntlet(Action<BotBrain?>? observe)
    {
        LiveGeneratedCtfWithoutMapPacks(observe);
        // Optional comma-separated map list. "+" suppresses authored waypoints,
        // "!" forces simultaneous failed ratings on all twenty live bots.
        string? names = Environment.GetEnvironmentVariable("VA_CTF_GAUNTLET");
        if (string.IsNullOrWhiteSpace(names)) return;
        using var vfs = new VirtualFileSystem();
        Assert.True(vfs.MountContentRoot(Environment.GetEnvironmentVariable("VA_CTF_DATA") ?? TestPaths.Data));
        foreach (string spec in names.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            bool inject = spec.StartsWith('!');
            bool generated = spec.TrimStart('!').StartsWith('+');
            string map = spec.TrimStart('!', '+');
            var bsp = BspReader.Read(vfs.ReadBytes($"maps/{map}.bsp"));
            var built = BspCollisionBuilder.Build(bsp);
            var world = new GameWorld(built.World, EntityDict.FromBsp(bsp))
            {
                MapName = map, BrushModels = built.Submodels, MapBsp = bsp, Pvs = new BspPvs(bsp),
                ConfigReader = path => generated && path.Contains(".waypoints", StringComparison.Ordinal)
                    ? null : vfs.Exists(path) ? vfs.ReadText(path) : null
            };
            RunMatch(world, built.World, generated, inject, observe);
        }
    }

    private void RunMatch(GameWorld world, CollisionWorld collision, bool generated, bool injectFailure, Action<BotBrain?>? observe)
    {
        const float dt = 1f / 64;
        bool prevSync = NavDistanceField.SynchronousRequests;
        NavDistanceField.SynchronousRequests = true;
        try
        {
            SpawnSystem.Reseed(23);
            Prandom.Seed(23);
            world.Boot("ctf");
            world.Simulation.TickSeconds = dt;
            world.RefreshZeroInput();
            world.Bots.SetBotSeed(23);
            world.Bots.MaxClients = 32;
            Cvars.Set("sv_spectate", "0");
            Cvars.Set("bot_join_empty", "1");
            Cvars.Set("bot_neural", "1");
            Cvars.Set("bot_wander_enable", "1");
            Cvars.Set("bot_neural_ticks_per_think", "4");
            Cvars.Set("skill", "10");
            Cvars.Set("bot_number", "20");
            if (observe != null)
            {
                Cvars.Set("bot_neural_traversal_gaze", "1");
                Cvars.Set("bot_neural_pro_strafe", "1");
            }
            var all = world.Services.EntityTable.All;
            var features = new MapFeatures();
            features.Build(all);
            var field = NavFieldBaker.BakeParallel(collision, world.MapName, NavFieldIo.GeometryHash(collision),
                NavFieldBaker.GatherEntityVolumes(all));
            var policy = PolicyNetwork.Load(Environment.GetEnvironmentVariable("VA_CTF_POLICY") ?? Path.Combine(TestPaths.Data, "neural", "policy.vxpw"), out string? error);
            Assert.True(policy != null, error);
            world.Bots.Neural = NeuralBotService.ForPreparedMap(policy!, field, features, world.MapName);
            var brains = world.Bots.Brains;
            for (int i = 0; i < 64 * 8 && brains.Count < 20; ++i) world.Frame(dt);
            Assert.Equal(20, brains.Count);
            Assert.Equal(!generated, world.Bots.Network!.HasUserWaypoints);
            if (injectFailure)
            {
                Assert.True(world.GameType is Ctf { Flags.Count: >= 2 });
                // Reproduce the latch independently of random item availability:
                // every single brain starts the window with a failed pass and no goal.
                Cvars.Set("bot_god", "1");
                foreach (var b in brains)
                {
                    b.Nav.ClearRoute();
                    b.Unstuck.NoteRatingProducedNothing();
                    Assert.True(b.Unstuck.IsStuck);
                }
                float failedAt = world.Time;
                for (int i = 0; i < 32; ++i) world.Frame(dt);
                Assert.All(brains, b =>
                {
                    Assert.False(b.Unstuck.IsStuck);
                    Assert.InRange(b.LastRatingTime - failedAt, 0, 0.5f);
                });
                Cvars.Set("bot_god", "0");
            }
            long elapsed = 0;
            int missingAir = 0, missingGround = 0;
            var retry = new int[20];
            int longest = 0;
            int active = 0, alive = 0, goals = 0, stuck = 0, decisions = 0;
            foreach (var brain in brains)
                brain.DecisionSample = ticks =>
                {
                    ++decisions;
                    if (brain.Unstuck.IsStuck) ++stuck;
                    if (!brain.Nav.HasGoal) return;
                    elapsed += ticks;
                    ++active;
                };
            for (int tick = 0; tick < 30 * 64; ++tick)
            {
                world.Frame(dt);
                foreach (var brain in brains)
                {
                    if (brain.Bot.IsDead || brain.Bot.IsObserver) continue;
                    observe?.Invoke(brain);
                    ++alive;
                    if (brain.Nav.HasGoal) ++goals;
                    else if (brain.Bot.OnGround) ++missingGround;
                    else ++missingAir;
                }
                for (int i = 0; i < brains.Count; ++i)
                {
                    var b = brains[i];
                    if (b.Bot.IsDead || b.Bot.IsObserver || b.LastRatingTime >= world.Time - dt)
                        retry[i] = 0;
                    else if (retry[i] != 0 || !b.Nav.HasGoal)
                        longest = Math.Max(longest, ++retry[i]);
                }
            }
            observe?.Invoke(null);
            int end = brains.Count(b => b.Unstuck.IsStuck);
            output.WriteLine($"forcedFailure={injectFailure} retry={longest} missingAir={missingAir} missingGround={missingGround} {world.MapName} generated={generated} stuck={end}/20 goals={goals}/{alive} " +
                $"stuck decisions={stuck}/{decisions} active={active} us={elapsed * 1e6 / Stopwatch.Frequency / active:F3}");
            Assert.Equal(20, brains.Count);
            Assert.True(active > 0 && alive > 0);
            Assert.Equal(0, end);
            Assert.True(observe == null ? goals >= 0.95 * alive : goals > 0.99 * alive);
            Assert.True(longest * dt <= 0.5f);
        }
        finally
        {
            NavDistanceField.SynchronousRequests = prevSync;
            world.Shutdown();
        }
    }

    private static CollisionWorld Floor()
    {
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new(-1536, -1024, -96), new(1536, 1024, 0), SuperContents.Solid));
        world.BuildGrid();
        return world;
    }

    private void LiveGeneratedCtfWithoutMapPacks(Action<BotBrain?>? observe)
    {
        var collision = Floor();
        foreach (int sign in new[] { -1, 1 })
        {
            float x = sign * 1504, y = sign * 992;
            collision.AddBrush(Brush.FromBox(new(x - 32, -1024, 0), new(x + 32, 1024, 512), SuperContents.Solid));
            collision.AddBrush(Brush.FromBox(new(-1536, y - 32, 0), new(1536, y + 32, 512), SuperContents.Solid));
        }
        collision.BuildGrid();
        var entities = new List<EntityDict>
        {
            new("worldspawn"),
            new("item_flag_team1", new Vector3(-1248, 0, 32)),
            new("item_flag_team2", new Vector3(1248, 0, 32))
        };
        for (int i = 0; i < 24; ++i)
        {
            var pos = new Vector3((i % 2 == 0 ? -1 : 1) * 800, (i / 2 - 6) * 128, 32);
            entities.Add(new EntityDict("info_player_deathmatch", pos));
            entities.Add(new EntityDict("item_health_medium", pos * new Vector3(0.6f, 1, 1)));
        }
        RunMatch(new GameWorld(collision, entities) { MapName = "generated_ctf" }, collision, true, injectFailure: true, observe);
    }

    private static EngineServices Setup(CollisionWorld collision)
    {
        var es = new EngineServices(collision);
        Api.Services = es;
        GameRegistries.Reset();
        StatusEffectsCatalog.RegisterAll();
        GameRegistries.Bootstrap();
        Cvars.RegisterDefaults();
        Cvars.Set("bot_wander_enable", "1");
        return es;
    }

    private static Player PlayerAt(float x, int team = Teams.Red) => new()
    {
        Health = 100, MaxHealth = 100, IsBot = true, Flags = EntFlags.Client, Team = team, Origin = new(x, 0, 24)
    };

    private static NeuralBotService Service(CollisionWorld collision)
    {
        var field = NavFieldBaker.Bake(collision, "gauntlet", NavFieldIo.GeometryHash(collision));
        var features = new MapFeatures();
        features.Build(Api.Entities.All!);
        return NeuralBotService.ForPreparedMap(PolicyNetwork.CreateUntrained(608, ActionSpace.Size), field, features, "gauntlet");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void RecoveryAlwaysReleases(int graph)
    {
        var floor = Floor();
        floor.AddBrush(Brush.FromBox(new(80, -1024, 0), new(144, 1024, 256), SuperContents.Solid));
        floor.BuildGrid();
        Setup(floor);
        var net = graph == 0 ? null : new WaypointNetwork();
        if (graph == 2) net!.Add(new(300, 0, 24));
        if (graph == 3) net!.Add(new(-300, 0, 24), WaypointFlags.Generated);
        var brain = new BotBrain(PlayerAt(0), net);
        int claims = 0;
        brain.TryOwnUnstuckQueueHook = _ => ++claims == 1;
        brain.ReleaseUnstuckQueueHook = _ => --claims;
        brain.Unstuck.NoteRatingProducedNothing();
        brain.Unstuck.Think(brain.Bot, net, brain.Nav);
        Assert.False(brain.Unstuck.IsStuck);
        Assert.True(brain.GoalRatingTimedOut);
        Assert.Equal(0, claims);
        Assert.Equal(graph == 3, brain.Nav.HasGoal);
        brain.Neural = Service(floor);
        brain.Nav.ClearRoute();
        brain.Unstuck.NoteRatingProducedNothing();
        Assert.True(brain.Unstuck.Think(brain.Bot, net, brain.Nav));
        Assert.False(brain.Unstuck.IsStuck);
        var route = NavDistanceField.Build(brain.Neural.Field!, brain.Nav.FinalGoal!.Value);
        Assert.True(route.DistanceAt(brain.Bot.Origin) < NavDistanceField.Unreachable);
    }

    [Fact]
    public void GroundedHullCanStepBackOntoLedgeButCannotCrossVoid()
    {
        var floor = new CollisionWorld();
        floor.AddBrush(Brush.FromBox(new(-512, -256, -32), new(0, 256, 0), SuperContents.Solid));
        floor.AddBrush(Brush.FromBox(new(192, -256, -32), new(512, 256, 0), SuperContents.Solid));
        floor.BuildGrid();
        Setup(floor);
        var field = Service(floor).Field!;
        var target = new Vector3(-320, 0, 24);
        var straddling = NavDistanceField.TravelCosts.Begin(field, new Vector3(8, 0, 24));
        Assert.True(straddling.Distance(target) < NavDistanceField.Unreachable);
        var unsupported = NavDistanceField.TravelCosts.Begin(field, new Vector3(48, 0, 24));
        Assert.Equal(NavDistanceField.Unreachable, unsupported.Distance(target));
    }

    [Fact]
    public void ShortEntryWalkRequiresSupportAndCannotBypassWalls()
    {
        var floor = Floor();
        floor.AddBrush(Brush.FromBox(new(-8, -1024, 0), new(8, 1024, 256), SuperContents.Solid));
        floor.BuildGrid();
        Setup(floor);
        var field = Service(floor).Field!;
        var bot = PlayerAt(-64);
        bot.Flags |= EntFlags.OnGround;
        var costs = NavDistanceField.TravelCosts.Begin(field, bot.Origin);
        Assert.True(costs.CanWalkToEntry(bot, new(-160, 0, 24), null));
        Assert.False(costs.CanWalkToEntry(bot, new(64, 0, 24), null));
        bot.Flags &= ~EntFlags.OnGround;
        Assert.False(costs.CanWalkToEntry(bot, new(-160, 0, 24), null));
    }

    [Fact]
    public void InactiveRecoveryLeaseExpiresWithoutThink()
    {
        var floor = Floor();
        var loop = new SimulationLoop(Setup(floor), floor);
        var brain = new BotBrain(PlayerAt(0));
        brain.Unstuck.NoteRatingProducedNothing();
        Assert.True(brain.Unstuck.IsStuck);
        for (int i = 0; i < 40; ++i) loop.Tick();
        Assert.False(brain.Unstuck.IsStuck);
        Assert.True(brain.GoalRatingTimedOut);
    }

    [Fact]
    public void TraceBudgetFinishesLongWalkAndRearms()
    {
        Setup(Floor());
        var brain = new BotBrain(PlayerAt(-640));
        BotTracewalk.ResetTickBudget();
        try
        {
            bool Walk() => BotTracewalk.CanWalk(brain.Bot.Origin, new(640, 0, 24),
                brain.Nav.Mins, brain.Nav.Maxs, maxWalkDistance: 1500);
            Assert.True(Walk());
            Assert.True(BotTracewalk.TickBudgetSpent);
            BotTracewalk.ResetTickBudget();
            Assert.True(Walk());
        }
        finally { BotTracewalk.EndTickBudget(); }
    }

    [Theory]
    [InlineData(13, 322)]
    [InlineData(13, 576)]
    [InlineData(14, 608)]
    public void GauntletUsesDirectedDistances(int stage, int size)
    {
        var kind = (CourseGenerator.Stage)stage;
        var course = CourseGenerator.Generate(kind, 23);
        Setup(course.World);
        var service = Service(course.World);
        var route = NavDistanceField.Build(service.Field!, course.Target);
        float dist = route.DistanceAt(course.Spawn);
        Assert.InRange(dist, course.SpanLength + 32, 3200);
        var rater = new GoalRater();
        var bot = PlayerAt(0);
        bot.Origin = course.Spawn;
        var brain = new BotBrain(bot) { Neural = service };
        brain.BeginGoalRating(rater);
        var upper = course.Spawn + Vector3.UnitZ * 224;
        rater.Rate(bot.Origin, null, upper, 1e6f, 640);
        Assert.False(rater.HasGoal);
        Assert.Equal(dist, rater.TravelTime(course.Target) * Cvars.MaxSpeed, 1);
        rater.Rate(bot.Origin, null, course.Target, 1f, 640);
        Assert.Equal(course.Target, rater.Best.Position);
        var env = new TrainingEnv(new() { Agents = 2, Stage = kind, Seed = 23, ObsSize = size });
        try
        {
            var obs = new float[size * 2];
            env.Reset(obs);
            Assert.True(obs.All(float.IsFinite));
            Assert.NotEqual(env.AgentSpawn(0), env.AgentSpawn(1));
            Assert.NotEqual(env.AgentTarget(0), env.AgentTarget(1));
        }
        finally { env.Shutdown(); }
    }

    [Fact]
    public void RouteLeaseHitsAreAllocationFreeAndRetargetSafe()
    {
        var floor = Floor();
        Setup(floor);
        var brain = new BotBrain(PlayerAt(0));
        var field = Service(floor).Field!;
        Vector3 goal = new(512, 0, 24);
        brain.RouteFor(field, new Vector3(-512, 0, 24), 0, out _, out _);
        Assert.True(SpinWait.SpinUntil(() => brain.RouteFor(field, goal, 1, out _, out _) != null, 5000));
        var route = brain.RouteFor(field, goal, 2, out _, out _);
        Assert.Equal(goal, route!.Goal);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; ++i)
            if (brain.RouteFor(field, goal, 3, out bool ready, out _) != route || !ready)
                throw new InvalidOperationException("Stale route");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"RouteFor: {allocated} bytes in 10000 hits");
        Assert.Equal(0, allocated);
        field.BindLethalHurtBoxes(new[] { new NavField.LethalHurtBox(new(160, -64, 0), new(256, 64, 96)) });
        Assert.Null(brain.RouteFor(field, goal, 4, out bool stale, out _));
        Assert.False(stale);
    }

    private static Entity Health(EngineServices es, float x, float amount)
    {
        var item = es.EntityTable.Spawn();
        item.Origin = new(x, 0, 24);
        item.ClassName = "item_health";
        item.Flags = EntFlags.Item;
        item.Solid = Solid.Trigger;
        item.SetResourceExplicit(ResourceType.Health, amount);
        return item;
    }

    [Fact]
    public void SquadReallocatesOnStealDropAndCapture()
    {
        var previous = Api.Services;
        var floor = Floor();
        var es = Setup(floor);
        var service = Service(floor);
        var ctf = new Ctf();
        var red = ctf.SpawnFlag(Teams.Red, new(1024, 0, 24));
        var blue = ctf.SpawnFlag(Teams.Blue, new(-1024, 0, 24));
        ctf.Activate();
        try
        {
            var team = Enumerable.Range(0, 8).Select(i => PlayerAt(-900 + i * 224)).ToArray();
            var brains = team.Select(p => new BotBrain(p)
                { GameType = ctf, PlayerProvider = () => team, Neural = service }).ToArray();
            var thief = PlayerAt(300, Teams.Blue);
            Health(es, -1024, 100);
            var gun = es.EntityTable.Spawn();
            gun.ClassName = "weapon_vortex";
            gun.NetName = "vortex";
            gun.Solid = Solid.Trigger;
            gun.Flags = EntFlags.Item;
            gun.Origin = new(-960, 128, 24);
            team[0].Enemy = thief;
            var ratings = brains.Select(_ => new GoalRater()).ToArray();
            void RateTeam()
            {
                for (int i = 0; i < team.Length; ++i)
                    BotObjectiveRoles.RoleCtf(brains[i], ratings[i]);
            }

            Assert.True(SpinWait.SpinUntil(() =>
                NavDistanceField.Request(service.Field!, blue.HomeOrigin, null) != null, 5000));
            RateTeam();
            var attacks = ratings.Where((_, i) => brains[i].CtfRole == CtfBotRole.Attacker)
                .Select(r => r.Best.Position).Distinct().ToArray();
            Assert.Contains(blue.HomeOrigin, attacks);
            Assert.True(attacks.Length > 1);
            Assert.Single(brains, b => b.CtfRole == CtfBotRole.Defender);
            ctf.FlagTouch(blue.Entity!, team[0]);
            ctf.FlagTouch(red.Entity!, thief);
            RateTeam();
            Assert.Single(brains, b => b.CtfRole == CtfBotRole.Carrier);
            Assert.Single(brains, b => b.CtfRole == CtfBotRole.Escort);
            Assert.Contains(brains, b => b.CtfRole == CtfBotRole.Interceptor);
            Assert.Equal(red.HomeOrigin, ratings[0].Best.Position);
            ctf.DropFlag(thief);
            RateTeam();
            var returner = Assert.Single(brains, b => b.CtfRole == CtfBotRole.Returner);
            Assert.Equal(red.DropOrigin, ratings[Array.IndexOf(brains, returner)].Best.Position);
            ctf.FlagTouch(red.Entity!, returner.Bot);
            Assert.Equal(FlagStatus.AtBase, red.Status);
            RateTeam();
            Assert.Equal(red.HomeOrigin, ratings[0].Best.Position);
            // Advance the carrier along the actual field to touch range, checking
            // every tactical decision for a switch to the off-route bait.
            var path = NavDistanceField.Build(service.Field!, red.HomeOrigin);
            for (int i = 0; i < 32 && Vector3.Distance(team[0].Origin, red.HomeOrigin) > 48; ++i)
            {
                team[0].Origin = path.PointAlongRoute(team[0].Origin, 96);
                BotObjectiveRoles.RoleCtf(brains[0], ratings[0]);
                Assert.Equal(red.HomeOrigin, ratings[0].Best.Position);
            }
            Assert.True(Vector3.Distance(team[0].Origin, red.HomeOrigin) <= 48);
            ctf.FlagTouch(red.Entity!, team[0]);
            Assert.Null(ctf.CarriedBy(team[0]));
            Assert.Equal(FlagStatus.AtBase, blue.Status);
            Assert.Equal(1, ctf.GetTeamCaps(Teams.Red));
        }
        finally
        {
            ctf.Deactivate();
            Api.Services = previous;
        }
    }

    [Fact]
    public void EqualPickupsStayCommittedUntilFailureOrExpiry()
    {
        var floor = Floor();
        var es = Setup(floor);
        var loop = new SimulationLoop(es, floor);
        var brain = new BotBrain(PlayerAt(0)) { Neural = Service(floor) };
        var a = Health(es, -256, 50);
        var b = Health(es, 256, 50);
        brain.Nav.SetDestination(a.Origin, a);
        var rater = new GoalRater();
        for (int i = 0; i < 10; i++)
        {
            brain.BeginGoalRating(rater);
            rater.Rate(brain.Bot.Origin, b, b.Origin, 100 + i, 640);
            rater.Rate(brain.Bot.Origin, a, a.Origin, 100, 640);
            Assert.Same(a, rater.Best.Target);
        }
        brain.RejectCurrentGoal(0);
        brain.BeginGoalRating(rater);
        rater.Rate(brain.Bot.Origin, a, a.Origin, 10000, 640);
        rater.Rate(brain.Bot.Origin, null, a.Origin + Vector3.UnitX, 10000, 640);
        rater.Rate(brain.Bot.Origin, b, b.Origin, 100, 640);
        Assert.Same(b, rater.Best.Target);
        for (int i = 0; i < 240; i++) loop.Tick();
        Assert.False(brain.IsRejected(a, a.Origin));
    }

    [Theory]
    [InlineData("dm")]
    [InlineData("duel")]
    [InlineData("tdm")]
    [InlineData("dom")]
    [InlineData("kh")]
    [InlineData("ka")]
    [InlineData("tka")]
    [InlineData("ons")]
    [InlineData("freezetag")]
    [InlineData("ca")]
    [InlineData("lms")]
    public void PrioritizesModeWinCondition(string mode)
    {
        var floor = Floor();
        var es = Setup(floor);
        var bot = PlayerAt(0);
        var brain = new BotBrain(bot, skill: 9) { Neural = Service(floor), GameTypeNetName = mode };
        Health(es, 128, 5);
        Entity major = Health(es, -352, 100);
        Entity expected = major;
        var teammate = PlayerAt(896);
        if (mode == "dom")
        {
            var dom = new Domination();
            brain.GameType = dom;
            expected = es.EntityTable.Spawn();
            expected.Origin = teammate.Origin;
            dom.Points.Add(new ControlPoint(expected.Origin) { Entity = expected });
        }
        if (mode == "kh")
        {
            var kh = new KeyHunt();
            kh.AssignKeyNoScore(bot, kh.SpawnKey(Teams.Red, bot));
            kh.AssignKeyNoScore(teammate, kh.SpawnKey(Teams.Blue, teammate));
            brain.GameType = kh;
            expected = teammate;
        }
        if (mode is "ka" or "tka")
        {
            var ball = es.EntityTable.Spawn();
            ball.ClassName = "keepawayball";
            teammate.Team = mode == "ka" ? Teams.Blue : Teams.Red;
            ball.GtCarrier = teammate;
            brain.GameType = mode == "ka" ? new Keepaway() : new TeamKeepaway();
            expected = teammate;
        }
        if (mode == "freezetag")
        {
            var ft = new FreezeTag();
            ft.Frozen[teammate] = new FrozenState { IsFrozen = true };
            brain.PlayerProvider = () => new[] { bot, teammate };
            brain.GameType = ft;
            expected = teammate;
        }
        if (mode is "ca" or "lms")
        {
            Cvars.Set("bot_nofire", "0");
            Cvars.Set("bot_ignore_bots", "0");
            var enemy = PlayerAt(480, Teams.Blue);
            enemy.Health = 10;
            enemy.TakeDamage = DamageMode.Aim;
            brain.PlayerProvider = () => new[] { bot, enemy };
            expected = enemy;
        }
        if (mode == "ons")
        {
            expected = es.EntityTable.Spawn();
            expected.ClassName = "onslaught_generator";
            expected.Team = Teams.Blue;
            expected.Origin = teammate.Origin;
        }
        var rater = new GoalRater();
        BotRoles.ChooseRole(mode)(brain, rater);
        Assert.Same(expected, rater.Best.Target);
    }
}
