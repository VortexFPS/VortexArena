using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Modding;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Modding;
using VortexArena.Modding;
using VortexArena.Server;
using VortexArena.Server.Modding;
using Xunit;

namespace VortexArena.Tests.Modding;

/// <summary>
/// Server mods in C# (<see cref="IVortexServerMod"/>): loading and unloading them, the content and hooks they
/// add to a real <see cref="GameWorld"/>, and the messages they exchange with the client mod.
/// </summary>
[Collection("GlobalState")]
public sealed class ServerModHostTests : IDisposable
{
    private readonly ModTempDir _dir = new();
    private GameWorld? _world;

    public ServerModHostTests()
    {
        Api.Services = new EngineServices(new CollisionWorld());
        GameRegistries.Bootstrap();
    }

    public void Dispose()
    {
        _world?.Shutdown();
        _dir.Dispose();
    }

    // ---- in-process mod: the context and the hooks ----

    /// <summary>A mod whose behaviour each test fills in.</summary>
    private sealed class ProbeMod : IVortexServerMod
    {
        public string Id { get; init; } = "probe";
        public string Name => "Probe";
        public string Version => "1.0";
        public string Description => Context is null ? "Records what the server tells it" : throw new InvalidOperationException("metadata re-read");
        public string Author => "tests";

        public Action<IServerModContext>? Load { get; init; }
        public Action<int, byte[]>? Message { get; init; }
        public Action? Unload { get; init; }
        public Action? Tick { get; init; }
        public IServerModContext Context { get; private set; } = null!;
        public List<string> Log { get; } = new();
        public int Ticks { get; private set; }
        public float LastDt { get; private set; }

        public void OnLoad(IServerModContext ctx) { Context = ctx; Log.Add("load"); Load?.Invoke(ctx); }
        public void OnMapStart(string mapName) => Log.Add("map " + mapName);
        public void OnServerTick(float dt) { Ticks++; LastDt = dt; Tick?.Invoke(); }
        public void OnClientMessage(int peerId, ReadOnlySpan<byte> payload) => Message?.Invoke(peerId, payload.ToArray());
        public void OnUnload() { Log.Add("unload"); Unload?.Invoke(); }
    }

    private sealed class Input : IMovementInput
    {
        public Vector3 ViewAngles => default;
        public Vector3 MoveValues { get; set; }
        public float FrameTime => SimulationLoop.TicRate;
        public bool ButtonJump => false;
        public bool ButtonCrouch => false;
        public bool ButtonUse => false;
        public bool ButtonAttack1 => false;
        public bool ButtonAttack2 => false;
        public bool Typing => false;
    }

    private GameWorld Boot(IEnumerable<IVortexServerMod> mods, string gametype = "dm", string assemblies = "",
        params EntityDict[] entities)
    {
        CollisionWorld floor = new();
        floor.AddBrush(Brush.FromBox(new Vector3(-4096f, -4096f, -64f), new Vector3(4096f, 4096f, 0f), SuperContents.Solid));
        floor.BuildGrid();
        List<EntityDict> map = new() { new("worldspawn"), new("info_player_deathmatch", new Vector3(0f, 0f, 32f)) };
        map.AddRange(entities);
        GameWorld world = _world = new GameWorld(floor, map) { MapName = "testmap" };
        world.InProcessMods.AddRange(mods);
        world.Boot(gametype, applyStartupOverrides: cvars => cvars.Set(ServerModManager.AssemblyCvar, assemblies));
        return world;
    }

    [Fact]
    public void ModExtensionsRespectServerAuthorityAndUnload()
    {
        bool denyJoin = true;
        int calls = 0;
        var mod = new ProbeMod
        {
            Load = ctx =>
            {
                ctx.AddHook(GameHooks.ServerCommand, (ref GameHooks.ServerCommandArgs a) =>
                {
                    if (a.Words[0] != "probe_admin") return false;
                    calls++;
                    a.Reply("admin only");
                    return true;
                });
                ctx.AddHook(GameHooks.ChatFormat, (ref GameHooks.ChatFormatArgs a) =>
                {
                    a.Text = a.Text.Replace("@test", "expanded");
                    return false;
                });
                ctx.AddHook(GameHooks.Asset, (ref GameHooks.AssetArgs a) =>
                {
                    if (!a.Sound && a.Path == "old.md3") a.Path = "new.md3";
                    return false;
                });
                ctx.AddHook(GameHooks.JoinRequest, (ref GameHooks.JoinRequestArgs a) => denyJoin);
                ctx.AddHook(GameHooks.PlayerContact, (ref GameHooks.PlayerContactArgs a) => a.Mover.Team == a.Other.Team);
                ctx.AddHook(MutatorHooks.OnEntityPreSpawn, (ref MutatorHooks.OnEntityPreSpawnArgs a) =>
                {
                    if (a.Entity.ClassName == "before_probe") a.Entity.ClassName = "after_probe";
                    return false;
                });
                ctx.RegisterMapEntitySpawner("after_probe", map => { calls++; return true; });
            }
        };
        GameWorld world = Boot([mod], entities: [new EntityDict("before_probe")]);
        Assert.Equal(1, calls);
        var p = world.Clients.ClientConnect(isBot: false, netName: "test").Player;
        Assert.False(world.Clients.Join(p));
        Assert.True(p.IsObserver);
        denyJoin = false;
        Assert.True(world.Clients.Join(p));
        world.Commands.Execute("probe_admin", false, p);
        Assert.Equal(1, calls);
        Assert.Contains("admin only", world.Commands.Execute("probe_admin").Output);
        Assert.Equal(2, calls);
        Assert.Equal("expanded", world.Commands.Chat.FormatMessage(p, "@test"));
        Api.Entities.SetModel(p, "old.md3");
        Assert.Equal("new.md3", p.Model);
        Assert.Equal("old.md3", GameHooks.ResolveAsset(p, "old.md3", true));
        Assert.Equal("*1", GameHooks.ResolveAsset(p, "*1", false));
        var other = Join(world, "second");
        Api.Entities.SetOrigin(p, new Vector3(-128, 0, 50));
        Api.Entities.SetOrigin(other, new Vector3(0, 0, 50));
        p.Team = other.Team = Teams.Red;
        float Sweep(float size) => Api.Trace.Trace(p.Origin, new Vector3(-size), new Vector3(size),
            new Vector3(128, 0, 50), MoveFilter.Normal, p).Fraction;
        Assert.Equal(1f, Sweep(8));
        Assert.True(Sweep(0) < 1);
        other.Team = Teams.Blue;
        Assert.True(Sweep(8) < 1);
        world.Shutdown();
        _world = null;
        Assert.Equal("old.md3", GameHooks.ResolveAsset(null, "old.md3", false));
        Assert.Equal(0, GameHooks.JoinRequest.Count);
        Assert.Equal(0, GameHooks.PlayerContact.Count);
        Assert.Equal(0, GameHooks.ServerCommand.Count);
        Assert.Equal(0, GameHooks.ChatFormat.Count);
    }

    [Fact]
    public void ReplayDoesNotLoadLiveServerMods()
    {
        var mod = new ProbeMod();
        _world = new GameWorld(new CollisionWorld()) { ReplayMode = true };
        _world.InProcessMods.Add(mod);
        _world.Boot("dm");

        Assert.Null(_world.Mods);
        Assert.Empty(mod.Log);
    }

    [Fact]
    public void MonsterStatusEffectsExpireAndShutdownReleasesPendingUpdates()
    {
        GameWorld world = Boot([]);
        world.GameStartTime = 0;
        Entity monster = Api.Entities.Spawn();
        monster.Flags |= EntFlags.Monster;
        StatusEffectsCatalog.Apply(monster, MonsterFramework.SpawnShield, 0.05f);
        Assert.True(StatusEffectsCatalog.Has(monster, MonsterFramework.SpawnShield));
        Run(world, 20);
        Assert.False(StatusEffectsCatalog.Has(monster, MonsterFramework.SpawnShield));

        StatusEffectsCatalog.Update(monster);
        Assert.True(StatusEffectsCatalog.IsDirty(monster));
        world.Shutdown();
        _world = null;
        Assert.False(StatusEffectsCatalog.IsDirty(monster));
    }

    private static Player Join(GameWorld world, string name = "mario")
    {
        world.Services.Cvars.Set("sv_spectate", "0");
        Player player = world.Clients.ClientConnect(isBot: false, netName: name).Player;
        world.Clients.Join(player);
        return player;
    }

    private static void Run(GameWorld world, int ticks)
    {
        for (int i = 0; i < ticks; i++) world.Frame(SimulationLoop.TicRate);
    }

    private static int SubscribedHooks() =>
        GameHooks.MapEntitySpawn.Count + GameHooks.ServerTick.Count + GameHooks.PlayerSpawn.Count
        + GameHooks.PlayerPreThink.Count + GameHooks.PlayerPostThink.Count + GameHooks.PlayerDeath.Count
        + GameHooks.PlayerImpulse.Count + GameHooks.ClientConnected.Count + GameHooks.ClientDisconnected.Count
        + GameHooks.ClientCommand.Count + GameHooks.PlayerPhysicsModify.Count;

    [Fact]
    public void HookSnapshotSurvivesRemovalAndRetainsRegistrationOrder()
    {
        HookChain<int> chain = new();
        List<int> seen = new();
        for (int i = 0; i < 32; i++)
        {
            int value = i;
            chain.Add((ref int _) => { seen.Add(value); return false; });
        }
        chain.Add((ref int _) => { chain.Clear(); return true; }, HookOrder.First);
        int arg = 0;
        Assert.True(chain.Call(ref arg));
        Assert.Equal(Enumerable.Range(0, 32), seen);
        Assert.Equal(0, chain.Count);
    }

    [Fact]
    public void ImpulseHandlersSeeBothReturnedAndWrittenHandledState()
    {
        List<bool> seen = new();
        ProbeMod mod = new()
        {
            Load = ctx =>
            {
                ctx.AddHook(GameHooks.PlayerImpulse, (ref GameHooks.PlayerImpulseArgs a) =>
                {
                    a.Handled = a.Impulse == 2;
                    return a.Impulse == 1;
                });
                ctx.AddHook(GameHooks.PlayerImpulse, (ref GameHooks.PlayerImpulseArgs a) => { seen.Add(a.Handled); return false; });
            },
        };
        Player player = Join(Boot([mod]));
        Assert.True(GameHooks.FirePlayerImpulse(player, 1));
        Assert.True(GameHooks.FirePlayerImpulse(player, 2));
        Assert.Equal(new[] { true, true }, seen);
    }

    [Fact]
    public void WithoutAMod_ThereIsNoManager_AndNoHookIsSubscribed()
    {
        GameWorld world = Boot(Array.Empty<IVortexServerMod>());
        Join(world);
        Run(world, 5);
        Assert.Null(world.Mods);
        Assert.Equal(0, SubscribedHooks());
    }

    [Fact]
    public void AMod_IsLoaded_ToldTheMap_Ticked_AndUnloadedWithTheWorld()
    {
        ProbeMod mod = new();
        GameWorld world = Boot(new[] { mod });
        Assert.Equal(new[] { "load", "map testmap" }, mod.Log);
        Assert.Equal("probe", Assert.Single(world.Mods!.Mods).Id);

        Run(world, 10);
        Assert.Equal(10, mod.Ticks);
        Assert.Equal(world.Simulation.FrameTime, mod.LastDt);
        Assert.Contains("probe: Probe 1.0 by tests", world.Commands.Execute("servermods").Output);

        world.Shutdown();
        Assert.Equal(new[] { "load", "map testmap", "unload" }, mod.Log);
        Assert.Null(world.Mods);
        Assert.Equal(0, SubscribedHooks());
    }

    [Fact]
    public void ASpawner_TakesOverItsMapEntities_AndLeavesTheOthersAlone()
    {
        List<string> seen = new();
        ProbeMod mod = new()
        {
            Load = ctx =>
            {
                ctx.AddHook(GameHooks.MapWorldspawn, (ref GameHooks.MapWorldspawnArgs a) =>
                {
                    seen.Add(a.Fields["message"] + a.Fields["worldtype"]);
                    return false;
                });
                ctx.RegisterMapEntitySpawner("smb_goomba", e =>
                {
                    seen.Add($"{e.ClassName} {e.Origin.X} {e.GetInt("coins")} {e.GetString("skin", "brown")}");
                    e.Entity!.NetName = "goomba";
                    return true;
                });
                ctx.RegisterMapEntitySpawner("item_health_mega", e => { e.Entity = null; return true; });
                ctx.RegisterMapEntitySpawner("item_armor_mega", _ => { seen.Add("declined"); return false; });
                ctx.RegisterMapEntitySpawner("smb_pipe", _ => throw new InvalidOperationException("no pipes today"));
                ctx.RegisterMapEntitySpawner("smb_swap", e =>
                {
                    Entity other = Api.Entities.Spawn();
                    other.ClassName = "smb_other";
                    other.TargetName = "swapped";
                    e.Entity = other;
                    return true;
                });
            },
        };
        GameWorld world = Boot(new[] { mod }, entities: new[]
        {
            Dict("worldspawn", Vector3.Zero, ("message", "map"), ("worldtype", "2")),
            Dict("smb_goomba", new Vector3(100, 0, 40), ("coins", "3.0")),
            Dict("item_health_mega", new Vector3(200, 0, 40)),
            Dict("item_armor_mega", new Vector3(300, 0, 40)),
            Dict("smb_pipe", new Vector3(400, 0, 40)),
            Dict("smb_swap", new Vector3(500, 0, 40)),
        });

        Assert.Equal(new[] { "map2", "smb_goomba 100 3 brown", "declined" }, seen);
        Assert.Equal("goomba", Assert.Single(Api.Entities.FindByClass("smb_goomba")).NetName);
        Assert.Empty(Api.Entities.FindByClass("item_health_mega"));       // the mod wants nothing there
        Assert.Single(Api.Entities.FindByClass("item_armor_mega"));       // declined: the game's own item
        Assert.Single(Api.Entities.FindByClass("smb_pipe"));              // handler threw: as if nobody handled it
        Assert.Empty(Api.Entities.FindByClass("smb_swap"));               // replaced, and the original removed
        Assert.Single(Api.Entities.FindByClass("smb_other"));
        Assert.Contains(world.Mods!.Errors, e => e.Contains("no pipes today"));
        Assert.DoesNotContain("smb_goomba", world.UnhandledClasses);
        Assert.Contains("smb_pipe", world.UnhandledClasses);
    }

    private static EntityDict Dict(string className, Vector3 origin, params (string Key, string Value)[] fields)
    {
        EntityDict dict = new(className, origin);
        foreach ((string key, string value) in fields) dict.Fields[key] = value;
        return dict;
    }

    [Fact]
    public void PlayerHooks_FollowAPlayerFromConnectToDisconnect()
    {
        List<string> log = new();
        int pre = 0, post = 0;
        ProbeMod mod = new()
        {
            Load = ctx =>
            {
                ctx.AddHook(GameHooks.ClientConnected, (ref GameHooks.ClientArgs a) => { log.Add($"connect {a.PeerId} {a.Player.NetName}"); return false; });
                ctx.AddHook(GameHooks.ClientDisconnected, (ref GameHooks.ClientArgs a) => { log.Add($"disconnect {a.PeerId} {a.Player.NetName}"); return false; });
                ctx.AddHook(GameHooks.PlayerSpawn, (ref GameHooks.PlayerSpawnArgs a) => { log.Add("spawn " + a.Player.NetName); return false; });
                ctx.AddHook(GameHooks.PlayerPreThink, (ref GameHooks.PlayerThinkArgs _) => { pre++; return false; });
                ctx.AddHook(GameHooks.PlayerPostThink, (ref GameHooks.PlayerThinkArgs _) => { post++; return false; });
                ctx.AddHook(GameHooks.PlayerDeath, (ref GameHooks.PlayerDeathArgs a) =>
                {
                    log.Add($"death {a.Victim.NetName} by {a.Attacker?.NetName ?? "world"}: {a.DeathType}");
                    return false;
                });
            },
        };
        GameWorld world = Boot(new[] { mod });
        world.PeerIdProvider = p => p.NetName == "mario" ? 7 : -1;
        Player player = Join(world);
        Assert.Equal(new[] { "connect 7 mario", "spawn mario" }, log);
        Assert.Equal(7, mod.Context.PeerIdOf(player));
        Assert.Same(player, mod.Context.PlayerOf(7));
        Assert.Null(mod.Context.PlayerOf(-1));

        Run(world, 5);
        Assert.Equal((5, 5), (pre, post));

        world.GameStartTime = 0f;
        Kill(player);
        Assert.Equal("death mario by world: " + DeathTypes.Generic, log[^1]);
        Run(world, 5);
        Assert.Equal((10, 10), (pre, post));        // a dead player thinks as well

        world.Clients.ClientDisconnect(player);
        Assert.Equal("disconnect 7 mario", log[^1]);
    }

    private static void Kill(Player player)
    {
        player.SpawnShieldExpire = 0f;
        for (int i = 0; i < 5 && !player.IsDead; i++)
            Combat.Damage(player, null, null, 1000f, DeathTypes.Generic, player.Origin, Vector3.Zero);
        Assert.True(player.IsDead);
    }

    [Fact]
    public void ADamageHook_ChangesTheDamage()
    {
        ProbeMod mod = new()
        {
            Load = ctx => ctx.AddHook(MutatorHooks.DamageCalculate, (ref MutatorHooks.DamageCalculateArgs a) =>
            {
                a.Damage = 0f;
                return false;
            }),
        };
        GameWorld world = Boot(new[] { mod });
        Player player = Join(world);
        Run(world, 144);
        player.SpawnShieldExpire = 0f;
        float before = player.Health;
        Combat.Damage(player, null, null, 1000f, DeathTypes.Generic, player.Origin, Vector3.Zero);
        Assert.Equal(before, player.Health);
        world.Shutdown();
        Assert.False(player.IsDead);
        Combat.Damage(player, null, null, 1000f, DeathTypes.Generic, player.Origin, Vector3.Zero);
        Assert.True(player.IsDead);                 // the hook went with the mod
    }

    [Fact]
    public void APhysicsHook_ScalesSpeed_OrReplacesTheStep()
    {
        float speed = 1f;
        bool custom = false;
        ProbeMod mod = new()
        {
            Load = ctx => ctx.AddHook(GameHooks.PlayerPhysicsModify, (ref GameHooks.PlayerPhysicsModifyArgs a) =>
            {
                a.MaxSpeedMultiplier = speed;
                a.CustomStepHandled = custom;
                return false;
            }),
        };
        GameWorld world = Boot(new[] { mod });
        Input input = new() { MoveValues = new Vector3(1000f, 0f, 0f) };
        world.InputProvider = _ => input;
        Player player = Join(world);
        Run(world, 144);
        float normal = new Vector2(player.Velocity.X, player.Velocity.Y).Length();
        Assert.True(normal > 100f, $"running at {normal}");

        speed = 0.5f;
        Run(world, 144);
        float slowed = new Vector2(player.Velocity.X, player.Velocity.Y).Length();
        Assert.InRange(slowed, normal * 0.45f, normal * 0.55f);

        custom = true;
        Vector3 origin = player.Origin;
        Run(world, 10);
        Assert.Equal(origin, player.Origin);        // the mod said it moved the player, and did not
    }

    [Fact]
    public void Impulses_GoToTheMod_AndUnusedOnesToTheGame()
    {
        List<int> used = new();
        ProbeMod mod = new()
        {
            Load = ctx =>
            {
                ctx.RegisterImpulse(200, p => { used.Add(200); p.Velocity = new Vector3(0, 0, 700); return true; });
                ctx.RegisterImpulse(99, _ => { used.Add(99); return true; });
                ctx.RegisterImpulse(201, _ => throw new InvalidOperationException("bad impulse"));
            },
        };
        GameWorld world = Boot(new[] { mod });
        world.Services.Cvars.Set("sv_cheats", "1");
        Player player = Join(world);

        world.Commands.Execute("impulse 200", isServerConsole: false, caller: player);
        Assert.Equal(700f, player.Velocity.Z);
        ulong weapons = player.OwnedWeaponSet.Bits;
        world.Commands.Execute("impulse 99", isServerConsole: false, caller: player);
        Assert.Equal(weapons, player.OwnedWeaponSet.Bits);              // not the game's give-all
        world.Commands.Execute("impulse 201", isServerConsole: false, caller: player);
        Assert.Equal(new[] { 200, 99 }, used);
        Assert.Contains(world.Mods!.Errors, e => e.Contains("bad impulse"));
    }

    [Fact]
    public void ClientCommands_ReachTheMod_ButNeverGiveAPlayerTheConsole()
    {
        List<string> calls = new();
        List<string> hooked = new();
        ProbeMod mod = new()
        {
            Load = ctx =>
            {
                ctx.RegisterClientCommand("SMB_Warp", c =>
                {
                    calls.Add($"{c.PeerId} {c.Command} [{string.Join('|', c.Args)}] {c.RawArgs}");
                    c.Reply("warped");
                    return true;
                }, "go to a world");
                ctx.RegisterClientCommand("smb_no", _ => false);
                ctx.AddHook(GameHooks.ClientCommand, (ref GameHooks.ClientCommandArgs a) => { hooked.Add(a.Command); return false; });
                Assert.Throws<ArgumentException>(() => ctx.RegisterClientCommand("say", _ => true));
                Assert.Throws<ArgumentException>(() => ctx.RegisterClientCommand("two words", _ => true));
            },
        };
        GameWorld world = Boot(new[] { mod });
        world.PeerIdProvider = _ => 3;
        Player player = Join(world);

        string Client(string line) => world.Commands.Execute(line, isServerConsole: false, caller: player).Output;
        Assert.Contains("warped", Client("smb_warp 1-1 \"big mario\""));
        Assert.Equal("3 smb_warp [1-1|big mario] 1-1 \"big mario\"", Assert.Single(calls));
        Assert.Contains("Unknown command", Client("smb_no"));
        Assert.Contains("Unknown command", Client("smb_other"));

        // An administrator's verb and a cvar are refused as ever; the mod does not even see the former.
        hooked.Clear();
        Assert.Contains("Unknown command", Client("endmatch"));
        Assert.Contains("Unknown command", Client("set fraglimit 1"));
        Assert.Empty(hooked);
        string limit = world.Services.Cvars.GetString("fraglimit");
        Assert.Contains("Unknown command", Client("fraglimit 77"));
        Assert.Equal(limit, world.Services.Cvars.GetString("fraglimit"));

        // The player at the server's own keyboard is the console, and can use the command too.
        Assert.Contains("warped", world.Commands.Execute("smb_warp 2-1", isServerConsole: true, caller: player).Output);
    }

    [Fact]
    public void ACvar_KeepsTheOperatorsValue_OnBothStores()
    {
        CvarService console = new();
        console.Set("smb_lives", "5");
        ProbeMod mod = new()
        {
            Load = ctx => { ctx.RegisterCvar("smb_lives", "3", "lives per player"); ctx.RegisterCvar("smb_time", "400"); },
        };
        GameWorld world = _world = new GameWorld(new CollisionWorld(), new List<EntityDict>()) { OperatorCvars = console };
        world.InProcessMods.Add(mod);
        world.Boot("dm");
        Assert.Equal("5", mod.Context.Cvars.GetString("smb_lives"));
        Assert.Equal("400", mod.Context.Cvars.GetString("smb_time"));
        Assert.Equal("400", console.GetString("smb_time"));
        Assert.Throws<InvalidOperationException>(() => mod.Context.RegisterCvar("smb_late", "1"));
        // A map must not be able to name code to load.
        Assert.False(world.Services.CvarsImpl.SetMapTemporary(ServerModManager.AssemblyCvar, "evil.dll"));
    }

    // ---- error isolation ----

    [Fact]
    public void AModThatThrows_IsReportedAFewTimes_AndTheServerPlaysOn()
    {
        ProbeMod broken = new() { Id = "broken", Tick = () => throw new InvalidOperationException("tick trouble") };
        ProbeMod refuses = new()
        {
            Id = "refuses",
            Load = ctx => { ctx.RegisterImpulse(200, _ => true); throw new InvalidOperationException("cannot start"); },
        };
        ProbeMod fine = new() { Id = "fine" };
        ProbeMod twin = new() { Id = "FINE" };
        GameWorld world = Boot(new[] { broken, refuses, fine, twin });

        Assert.Equal(new[] { "broken", "fine" }, world.Mods!.Mods.Select(m => m.Id));
        Assert.Equal(0, GameHooks.PlayerImpulse.Count);                 // what a failed OnLoad left behind is gone
        Run(world, 20);
        Assert.Equal(20, fine.Ticks);
        Assert.Equal(5, world.Mods.Errors.Count(e => e.Contains("tick trouble")));
    }

    [Fact]
    public void BadAssemblyPaths_AreReported_AndTheGoodOneStillLoads()
    {
        string garbage = _dir.Sub("garbage.dll");
        File.WriteAllText(garbage, "this is no assembly");
        string empty = Compile("NoMod", "public class Nothing { }");
        string good = Compile("GoodMod", FullModSource);
        GameWorld world = Boot(Array.Empty<IVortexServerMod>(),
            assemblies: $"{_dir.Sub("missing.dll")}; {garbage};{empty};;{good};{good}");

        Assert.Equal("smb-test", Assert.Single(world.Mods!.Mods).Id);
        Assert.Contains(world.Mods.Errors, e => e.Contains("missing.dll") && e.Contains("does not exist"));
        Assert.Contains(world.Mods.Errors, e => e.Contains("garbage.dll") && e.Contains("cannot be loaded"));
        Assert.Contains(world.Mods.Errors, e => e.Contains("NoMod.dll") && e.Contains("no public class"));
        Assert.Contains(world.Mods.Errors, e => e.Contains("listed twice"));
        Assert.Contains(world.Mods.Errors, e => e.Contains("Impostor"));     // the good mod's one clash of names
        Assert.Equal(5, world.Mods.Errors.Count);
        Run(world, 3);
    }

    // ---- a mod in a DLL of its own ----

    private const string FullModSource = """
        using System;
        using System.Numerics;
        using VortexArena.Common.Framework;
        using VortexArena.Common.Gameplay;
        using VortexArena.Common.Modding;

        [Weapon] public sealed class FireFlower : Weapon
        {
            public float Damage;
            // Sorts before every built-in weapon by name, and must not push them along.
            public FireFlower() { NetName = "aaa_fireflower"; DisplayName = "Fire Flower"; ItemModel = "models/fireflower.md3"; }
            public override void Configure() => Damage = 42f;
        }
        [Weapon] public sealed class Impostor : Weapon { public Impostor() { NetName = "vortex"; } }
        [Monster] public sealed class Goomba : Monster { public Goomba() { NetName = "goomba"; DisplayName = "Goomba"; StartHealth = 10; } }
        [Mutator] public sealed class LowGravity : MutatorBase
        {
            public LowGravity() { NetName = "smb_lowgravity"; }
            public override bool IsEnabled => true;
            public override void Hook() => VortexArena.Common.Services.Api.Cvars.Set("smb_mutator", "hooked");
        }
        [GameType] public sealed class CoinRush : GameType
        {
            public CoinRush() { NetName = "coinrush"; DisplayName = "Coin Rush"; }
            public override void OnActivate() => VortexArena.Common.Services.Api.Cvars.Set("smb_gametype", "active");
        }

        public sealed class SmbMod : IVortexServerMod
        {
            private IServerModContext _ctx = null!;
            public string Id => "smb-test";
            public string Name => "SMB";
            public string Version => "0.1";
            public string Description => "test mod";
            public string Author => "tests";
            public void OnLoad(IServerModContext ctx)
            {
                _ctx = ctx;
                ctx.RegisterCvar("smb_ticks", "0");
                ctx.RegisterMapEntitySpawner("smb_block", e => { e.Entity!.NetName = "block"; return true; });
                ctx.RegisterImpulse(200, p => { p.Velocity = new Vector3(0, 0, 700); return true; });
            }
            public void OnMapStart(string mapName) => _ctx.ServerCommand("set smb_map " + mapName);
            public void OnServerTick(float dt) => _ctx.Cvars.Set("smb_ticks", (_ctx.Cvars.GetFloat("smb_ticks") + 1).ToString());
            public void OnClientMessage(int peerId, ReadOnlySpan<byte> payload) => _ctx.Channel.SendToClient(peerId, 1, payload);
            public void OnUnload() { }
        }
        """;

    private string Compile(string name, string source)
    {
        string trusted = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        IEnumerable<MetadataReference> references = trusted.Split(Path.PathSeparator)
            .Append(typeof(IVortexServerMod).Assembly.Location).Distinct()
            .Select(static p => MetadataReference.CreateFromFile(p));
        CSharpCompilation compilation = CSharpCompilation.Create(name, new[] { CSharpSyntaxTree.ParseText(source) },
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        string path = _dir.Sub(name + ".dll");
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        return path;
    }

    [Fact]
    public void AnExternalAssembly_BringsItsContentAndGametype_WithoutMovingBuiltInIds()
    {
        string[] stock = Registry<Weapon>.All.Select(static w => w.NetName).ToArray();
        GameWorld world = Boot(Array.Empty<IVortexServerMod>(), gametype: "coinrush", assemblies: Compile("SmbMod", FullModSource),
            Dict("smb_block", new Vector3(100, 0, 40)), Dict("weapon_aaa_fireflower", new Vector3(200, 0, 40)),
            Dict("monster_goomba", new Vector3(300, 0, 40)));

        Assert.Equal(stock, Registry<Weapon>.All.Take(stock.Length).Select(static w => w.NetName));
        Weapon flower = Registry<Weapon>.All[^1];
        Assert.Equal(("aaa_fireflower", stock.Length), (flower.NetName, flower.RegistryId));
        Assert.Equal(42f, flower.GetType().GetField("Damage")!.GetValue(flower));      // configured like the others
        Assert.NotEqual("Impostor", Registry<Weapon>.ByName("vortex")!.GetType().Name);
        Assert.Contains(world.Mods!.Errors, e => e.Contains("Impostor") && e.Contains("already taken"));

        Assert.Equal("coinrush", world.GameType!.NetName);
        Assert.Equal("active", world.Services.Cvars.GetString("smb_gametype"));
        Assert.Equal("hooked", world.Services.Cvars.GetString("smb_mutator"));
        Assert.Equal("testmap", world.Services.Cvars.GetString("smb_map"));

        Assert.Equal("block", Assert.Single(Api.Entities.FindByClass("smb_block")).NetName);
        Assert.Empty(world.UnhandledClasses.Where(static c => c is "weapon_aaa_fireflower" or "monster_goomba"));
        Assert.True((world.MapWeaponBits & (1UL << flower.RegistryId)) != 0, "the map's fire flower is a weapon pickup");

        Player player = Join(world);
        world.Commands.Execute("impulse 200", isServerConsole: false, caller: player);
        Assert.Equal(700f, player.Velocity.Z);
        Run(world, 4);
        Assert.Equal("4", world.Services.Cvars.GetString("smb_ticks"));

        world.Shutdown();
        Assert.Equal(stock, Registry<Weapon>.All.Select(static w => w.NetName));
        Assert.Null(Registry<Monster>.ByName("goomba"));
        Assert.Null(Registry<MutatorBase>.ByName("smb_lowgravity"));
        Assert.Null(Registry<GameType>.ByName("coinrush"));
        Assert.False(SpawnFuncs.All.ContainsKey("weapon_aaa_fireflower"));
        Assert.Equal(0, SubscribedHooks());
    }

    [Fact]
    public void ReloadingAWeaponDropsItsOldPickupAndUsesTheOriginalSpawnKeyForCleanup()
    {
        string path = Compile("ReloadWeapon", FullModSource);
        GameWorld first = Boot([], assemblies: path);
        Weapon weapon = Weapons.ByName("aaa_fireflower")!;
        WeaponPickup pickup = ItemSpawnFuncs.PickupFor(weapon);
        var stockSpawn = SpawnFuncs.All["weapon_vortex"];
        weapon.NetName = "vortex";
        first.Shutdown();
        Assert.False(SpawnFuncs.All.ContainsKey("weapon_aaa_fireflower"));
        Assert.Same(stockSpawn, SpawnFuncs.All["weapon_vortex"]);

        Boot([], assemblies: path);
        Weapon next = Weapons.ByName("aaa_fireflower")!;
        Assert.NotSame(pickup, ItemSpawnFuncs.PickupFor(next));
        Assert.Same(next, ItemSpawnFuncs.PickupFor(next).Weapon);
    }

    [Fact]
    public void FailedWeaponConfigurationCannotBreakTheNextBalanceRefresh()
    {
        string path = Compile("FailedConfigure", FullModSource.Replace("Damage = 42f", "throw new Exception(\"bad balance\")"));
        var world = Boot([], assemblies: path);
        Assert.Contains(world.Mods!.Errors, e => e.Contains("bad balance"));
        Assert.Null(Weapons.ByName("aaa_fireflower"));
        Assert.False(SpawnFuncs.All.ContainsKey("weapon_aaa_fireflower"));
        Assert.NotNull(Registry<Monster>.ByName("goomba"));
        Weapons.ConfigureAll();
    }

    [Fact]
    public void FailedPluginLoadRollsBackRegisteredContent()
    {
        var world = Boot([new ProbeMod()]);
        int weapons = Registry<Weapon>.Count;
        string path = Compile("BadPlugin", FullModSource.Replace("_ctx = ctx;", "throw new Exception(\"failed to load\");"));
        Assert.False(world.Mods!.LoadAssembly(path));
        Assert.Equal(weapons, Registry<Weapon>.Count);
        Assert.Null(Registry<Weapon>.ByName("aaa_fireflower"));
        Assert.Null(Registry<Monster>.ByName("goomba"));
        Assert.False(SpawnFuncs.All.ContainsKey("weapon_aaa_fireflower"));
        Assert.Single(world.Mods.Mods);
    }

    [Fact]
    public void LaterAssemblyCannotRenumberAnEarlierWeapon()
    {
        string first = Compile("FirstWeapon", FullModSource.Replace("aaa_fireflower", "zzz_first"));
        string second = Compile("SecondWeapon", FullModSource.Replace("smb-test", "another-test"));
        var world = Boot([], assemblies: first);
        Weapon original = Registry<Weapon>.ByName("zzz_first")!;
        int retained = original.RegistryId;
        Assert.True(world.Mods!.LoadAssembly(second));
        Assert.Same(original, Registry<Weapon>.ById(retained));
        Assert.True(Registry<Weapon>.ByName("aaa_fireflower")!.RegistryId > retained);
    }

    [Fact]
    public void RegisterModAssembly_IsRepeatable_AndResetForgetsIt()
    {
        int weapons = Registry<Weapon>.Count, monsters = Registry<Monster>.Count;
        ServerModLoadContext context = new(Compile("RegistryMod", FullModSource));
        Assembly assembly = context.LoadMod();
        ModAssemblyResult first = GameRegistries.RegisterModAssembly(assembly);
        Assert.Equal((4, 1), (first.Registered, first.Problems.Count));
        Assert.Equal(0, GameRegistries.RegisterModAssembly(assembly).Registered);
        Assert.Equal((weapons + 1, monsters + 1), (Registry<Weapon>.Count, Registry<Monster>.Count));

        Assert.True(GameRegistries.UnregisterModAssembly(assembly));
        Assert.False(GameRegistries.UnregisterModAssembly(assembly));
        Assert.Equal((weapons, monsters), (Registry<Weapon>.Count, Registry<Monster>.Count));

        GameRegistries.RegisterModAssembly(assembly);
        GameRegistries.Reset();
        GameRegistries.Bootstrap();
        Assert.False(GameRegistries.IsModAssemblyRegistered(assembly));
        Assert.Equal((weapons, monsters), (Registry<Weapon>.Count, Registry<Monster>.Count));
        context.Unload();
    }

    [Fact]
    public void AnUnloadedAssembly_IsFreed_OnceTheNextMatchRuns()
    {
        WeakReference context = BootAndShutDown(Compile("FreedMod", FullModSource));
        // Several process-wide seams (PlayerPhysics.SpecialCommandGiveAll, Teleporters.OnPlayerFixAngle, ...) point
        // at the last world until the next one takes them over, and that world still knows its gametype.
        Join(Boot(Array.Empty<IVortexServerMod>()));
        for (int i = 0; i < 40 && context.IsAlive; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            if (context.IsAlive && i >= 3)
                System.Threading.Thread.Sleep(10);
        }
        Assert.False(context.IsAlive, "something still refers to the mod's assembly");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference BootAndShutDown(string path)
    {
        GameWorld world = Boot(Array.Empty<IVortexServerMod>(), gametype: "coinrush", assemblies: path,
            Dict("smb_block", new Vector3(100, 0, 40)), Dict("weapon_aaa_fireflower", new Vector3(200, 0, 40)),
            Dict("monster_goomba", new Vector3(300, 0, 40)));
        Player player = Join(world);
        Inventory.GiveWeapon(player, Registry<Weapon>.ByName("aaa_fireflower")!);
        Run(world, 144);
        WeakReference context = new(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(world.Mods!.Mods[0].Mod.GetType().Assembly));
        world.Shutdown();
        _world = null;
        return context;
    }

    // ---- messages between the two halves of a mod ----

    [Fact]
    public void WasmtimeGuestSendsToPluginAndReceivesItsReply()
    {
        List<(int Peer, string Text)> received = new();
        bool sent = false;
        ProbeMod mod = null!;
        mod = new ProbeMod
        {
            Message = (peer, bytes) =>
            {
                received.Add((peer, Encoding.UTF8.GetString(bytes)));
                sent = mod.Context.Channel.SendToClient(peer, 12, "reply"u8);
            },
        };
        var manager = Boot([mod]).Mods!;
        string path = _dir.Sub("roundtrip.wasm");
        File.WriteAllBytes(path, Wasmtime.Module.ConvertText("""
            (module
              (import "vortex_1" "send_to_server" (func $send (param i32 i32) (result i32)))
              (import "vortex_1" "log" (func $log (param i32 i32 i32)))
              (memory (export "memory") 1)
              (data (i32.const 0) "ping")
              (global $sent (mut i32) (i32.const 0))
              (func (export "mod_frame") (param f32)
                (if (i32.eqz (global.get $sent))
                  (then (global.set $sent (call $send (i32.const 0) (i32.const 4))))))
              (func (export "mod_alloc") (param i32) (result i32) (i32.const 1024))
              (func (export "mod_event") (param i32 i32 i32)
                (if (i32.ne (local.get 0) (i32.const 12)) (then unreachable))
                (if (i32.ne (local.get 1) (i32.const 1024)) (then unreachable))
                (call $log (i32.const 1) (local.get 1) (local.get 2))))
            """));
        CvarService vars = new();
        ModServerBridge.RegisterCvars(vars);
        vars.Set("sv_mod_module", path);
        vars.Set("sv_mod_id", "roundtrip");
        vars.Set("sv_mod_title", "Round trip");
        vars.Set("sv_mod_description", "test");
        vars.Set("sv_mod_author", "tests");
        vars.Set("sv_mod_capabilities", "net");
        using var bridge = ModServerBridge.TryCreate(vars, ModOfferFixture.Protocol, message => { })
            ?? throw new InvalidOperationException("could not create bridge");
        manager.AttachTransport(bridge);
        var host = new ModClientSessionTests.RecordingHost();
        List<string> sessionLogs = new();
        // Give Wasmtime ample frame budget so brief OS scheduler pauses on loaded CI runners do not
        // trip the 8 ms default epoch watchdog mid-delivery (watchdog budgets are tested in ModSandboxTests).
        ModClientOptions sessionOptions = ModOfferFixture.Options() with
        {
            LimitCeiling = ModLimits.Default with { FrameBudgetMs = 250 },
        };
        using ModClientSession session = new(sessionOptions, new ModCache(_dir.Sub("roundtrip")), new ModConsentStore(), host, sessionLogs.Add);
        bridge.PeerAccepted(7, 0);
        for (double now = 0; now < 5 && host.Logs.Count == 0; now += 0.05)
        {
            bridge.Tick(now, (_, frame) => session.HandleFrame(frame, now), (_, why) => Assert.Fail(why));
            session.Update(now);
            if (session.Offer.State == ModClientState.AwaitingConsent) session.ResolveConsent(ModConsentDecision.AllowOnce);
            session.Frame(0.016f, now);
            while (session.TryDequeueOutbound(out byte[] frame)) bridge.HandleFrame(7, frame, now);
            manager.PumpMessages();
        }
        Assert.Empty(manager.Errors);
        Assert.True(sent);
        Assert.Equal((7, "ping"), Assert.Single(received));
        Assert.True(session.Offer.State == ModClientState.Active, $"session left Active ({session.Offer.State}): {string.Join(" | ", sessionLogs)}");
        Assert.Equal("reply", Assert.Single(host.Logs));
        Assert.Equal(0, host.DirectSends);
    }

    [Fact]
    public void Messages_TravelFromTheClientsModToTheServersMod_AndBack()
    {
        List<string> received = new();
        ProbeMod mod = null!;
        mod = new ProbeMod
        {
            Message = (peer, payload) =>
            {
                string text = Encoding.UTF8.GetString(payload);
                received.Add($"{peer} {text}");
                mod.Context.Channel.SendToClient(peer, 12, Encoding.UTF8.GetBytes("echo " + text));
            },
        };
        GameWorld world = Boot(new[] { mod });
        Assert.False(mod.Context.Channel.SendToClient(1, 1, "x"u8));    // no network yet
        Assert.Equal(0, mod.Context.Channel.BroadcastToClients(1, "x"u8));

        // The real bridge, made from the operator's cvars, against two real clients' offer flow.
        string module = _dir.Sub("client.wasm");
        File.WriteAllBytes(module, ModOfferFixture.Bytes(3000, 5));
        CvarService cvars = new();
        ModServerBridge.RegisterCvars(cvars);
        Assert.True(cvars.Has(ServerModManager.AssemblyCvar));
        cvars.Set("sv_mod_module", module);
        cvars.Set("sv_mod_id", "smb");
        cvars.Set("sv_mod_title", "SMB");
        cvars.Set("sv_mod_description", "d");
        cvars.Set("sv_mod_author", "a");
        cvars.Set("sv_mod_capabilities", "net");
        List<string> printed = new();
        using ModServerBridge bridge = ModServerBridge.TryCreate(cvars, ModOfferFixture.Protocol, printed.Add)
            ?? throw new InvalidOperationException(string.Join('\n', printed));
        world.Mods!.AttachTransport(bridge);

        using ModOfferClient first = new(ModOfferFixture.Options(), new ModCache(_dir.Sub("a")), new ModConsentStore());
        using ModOfferClient second = new(ModOfferFixture.Options(), new ModCache(_dir.Sub("b")), new ModConsentStore());
        Dictionary<int, ModOfferClient> clients = new() { [1] = first, [2] = second };
        double now = 0;
        void Pump(double seconds)
        {
            for (double end = now + seconds; now < end; now += 0.05)
            {
                // As ServerNet.PumpMods does it.
                bridge.Tick(now, (id, frame) => clients[id].HandleFrame(frame, now), (id, why) => Assert.Fail($"dropped {id}: {why}"));
                world.Mods!.PumpMessages();
                foreach ((int id, ModOfferClient client) in clients)
                {
                    if (client.State == ModClientState.AwaitingConsent) client.ResolveConsent(ModConsentDecision.AllowOnce, now);
                    if (client.State == ModClientState.ReadyToLoad) client.ReportLoaded();
                    while (client.TryDequeueOutbound(out byte[] frame)) bridge.HandleFrame(id, frame, now);
                }
            }
        }
        bridge.PeerAccepted(1, now);
        bridge.PeerAccepted(2, now);
        Pump(5);
        Assert.Equal((ModClientState.Active, ModClientState.Active), (first.State, second.State));

        Assert.True(first.TrySendToServer("jump"u8, now));
        Assert.True(second.TrySendToServer("duck"u8, now));
        Pump(1);
        Assert.Empty(world.Mods.Errors);
        Assert.Equal(new[] { "1 jump", "2 duck" }, received.Order());
        Assert.True(first.TryDequeueEvent(out int eventId, out byte[] answer));
        Assert.Equal((12, "echo jump"), (eventId, Encoding.UTF8.GetString(answer)));
        Assert.True(second.TryDequeueEvent(out _, out answer));
        Assert.Equal("echo duck", Encoding.UTF8.GetString(answer));

        Assert.Equal(2, mod.Context.Channel.BroadcastToClients(30, "coin"u8));
        Assert.False(mod.Context.Channel.SendToClient(99, 30, "coin"u8));
        Assert.False(mod.Context.Channel.SendToClient(1, -1, "coin"u8));
        Pump(1);
        foreach (ModOfferClient client in clients.Values)
        {
            Assert.True(client.TryDequeueEvent(out eventId, out answer));
            Assert.Equal((30, "coin"), (eventId, Encoding.UTF8.GetString(answer)));
            Assert.False(client.TryDequeueEvent(out _, out _));
        }

        bridge.PeerDisconnected(2);
        Assert.Equal(1, mod.Context.Channel.BroadcastToClients(30, "coin"u8));
        world.Mods.AttachTransport(null);
        Assert.Equal(0, mod.Context.Channel.BroadcastToClients(30, "coin"u8));
    }
}
