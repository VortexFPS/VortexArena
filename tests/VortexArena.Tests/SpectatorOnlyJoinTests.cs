using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T80] A client admitted as a spectator for the whole connection (<c>JoinIntent.Spectate</c> on a server with
/// no relay) must not be able to take a seat: it got in without passing the player allowlist, so <c>join</c> and
/// the delayed autojoin both have to refuse it. ServerNet sets <see cref="ClientManager.ClientInfo.SpectatorOnly"/>
/// right after ClientConnect; this drives the server layer directly.
/// </summary>
[Collection("GlobalState")]
public class SpectatorOnlyJoinTests
{
    public SpectatorOnlyJoinTests()
    {
        Api.Services = new EngineServices(new CollisionWorld());
        Cvars.RegisterDefaults();
    }

    private static GameWorld World(string mode = "dm", bool withSpawns = true)
    {
        var floor = new CollisionWorld();
        floor.AddBrush(Brush.FromBox(new Vector3(-4096f, -4096f, -64f), new Vector3(4096f, 4096f, 0f), SuperContents.Solid));
        floor.BuildGrid();
        var ents = new List<EntityDict> { new("worldspawn") };
        if (withSpawns)
        {
            ents.Add(new EntityDict("info_player_deathmatch", new Vector3(0f, 0f, 16f)));
            ents.Add(new EntityDict("info_player_deathmatch", new Vector3(128f, 0f, 16f)));
        }
        var world = new GameWorld(floor, ents);
        world.Boot(mode);
        return world;
    }

    [Fact]
    public void FreeFlightPressSurvivesReleaseInSameBatchAfterRespawn()
    {
        var world = World();
        var clients = world.Clients;
        var info = clients.ClientConnect(false, "watcher");
        var watcher = info.Player;
        var target = clients.ClientConnect(true, "target").Player;
        for (int i = 0; i < 200 && Api.Clock.Time <= info.JoinTime + ClientManager.MinSpecTime; i++)
            world.Frame(SimulationLoop.TicRate);
        clients.SpectateNext(watcher);
        target.DeadState = DeadFlag.Dead;
        clients.ObserverOrSpectatorThink(watcher, false, false);
        target.DeadState = DeadFlag.No;
        target.Health = 100;
        clients.ObserverOrSpectatorThink(watcher, false, false);
        Assert.Same(target, watcher.Spectatee);

        var batch = new SpectatorButtonBatch();
        batch.Capture(next: false, freeFlight: true);
        batch.Capture(next: false, freeFlight: false);
        clients.ObserverOrSpectatorThink(watcher, false, false, presses: batch.Take());
        Assert.Null(watcher.Spectatee);
        Assert.True(watcher.IsObserver);
        Assert.False(batch.Take().FreeFlight);
        batch.Capture(next: true, freeFlight: false);
        clients.ObserverOrSpectatorThink(watcher, false, false, presses: batch.Take());
        Assert.Same(target, watcher.Spectatee);
        batch.Capture(next: false, freeFlight: true);
        clients.ObserverOrSpectatorThink(watcher, false, false, presses: batch.Take());
        Assert.Null(watcher.Spectatee);
    }

    [Fact]
    public void PreviousIsOneShotAndRespectsGraceAndServerRestrictions()
    {
        GameWorld world = World();
        var clients = world.Clients;
        Api.Cvars.Set("sv_spectate", "1");
        var info = clients.ClientConnect(false, "watcher");
        Player watcher = info.Player;
        Player first = clients.ClientConnect(false, "first").Player;
        Player last = clients.ClientConnect(false, "last").Player;
        Assert.True(clients.Join(first));
        Assert.True(clients.Join(last));
        void Step(int step) => clients.ObserverOrSpectatorThink(watcher, false, false, followStep: step);
        Step(-1);
        Assert.Null(watcher.Spectatee);
        float graceEnd = info.JoinTime + ClientManager.MinSpecTime;
        for (int i = 0; i < 200 && Api.Clock.Time <= graceEnd; i++)
            world.Frame(SimulationLoop.TicRate);
        Assert.True(Api.Clock.Time > graceEnd, $"clock={Api.Clock.Time} join={info.JoinTime} world={world.Time}");
        Assert.Contains(first, clients.Players);
        Assert.Contains(last, clients.Players);
        Assert.False(first.IsDead || last.IsDead);
        clients.IsWarmup = () => false;
        Api.Cvars.Set("sv_spectate", "2");
        Step(-1);
        Assert.Null(watcher.Spectatee);
        Api.Cvars.Set("sv_spectate", "1");
        Step(-1);
        Assert.Same(last, watcher.Spectatee);
        Step(0);
        Assert.Same(last, watcher.Spectatee);
        Step(1);
        Assert.Same(first, watcher.Spectatee);
        Step(-1);
        Assert.Same(last, watcher.Spectatee);
    }

    [Fact]
    public void FollowSurvivesDeathAndRespawnAndSkipsObserversOnTargetLoss()
    {
        GameWorld world = World();
        var clients = world.Clients;
        Player watcher = clients.ClientConnect(false, "watcher").Player;
        Player first = clients.ClientConnect(true, "first").Player;
        Player observer = clients.ClientConnect(false, "observer").Player;
        Player second = clients.ClientConnect(true, "second").Player;
        void Think() => clients.ObserverOrSpectatorThink(watcher, false, false);
        clients.SpectateNext(watcher);
        Assert.Same(first, watcher.Spectatee);

        first.DeadState = DeadFlag.Dead;
        first.Health = -20;
        Think();
        Assert.Same(first, watcher.Spectatee);
        Assert.Equal(MoveType.None, watcher.MoveType);
        Assert.True(watcher.Health <= 0);
        first.DeadState = DeadFlag.No;
        first.Health = 100;
        first.Origin = new Vector3(100, 120, 80);
        Think();
        Assert.Same(first, watcher.Spectatee);
        Assert.Equal(first.Origin, watcher.Origin);
        Assert.Equal(100f, watcher.Health);

        clients.PutObserverInServer(first);
        Think();
        Assert.True(observer.IsObserver);
        Assert.Same(second, watcher.Spectatee);
        clients.ClientDisconnect(second);
        Think();
        Assert.Null(watcher.Spectatee);
        Assert.Equal(-1, watcher.ActiveWeaponId);
    }

    [Fact]
    public void FreeFlightClearsTheWatchedLoadoutWithoutMovingOrRejoining()
    {
        GameWorld world = World();
        var clients = world.Clients;
        Player watcher = clients.ClientConnect(false, "watcher").Player;
        Player target = clients.ClientConnect(true, "target").Player;
        target.ActiveWeaponId = target.SwitchWeaponId = 3;
        target.Velocity = Vector3.UnitX * 400f;
        target.PressedKeys = 7;
        target.SetResourceExplicit(ResourceType.Rockets, 15);
        clients.Spectate(watcher, target);
        Assert.Equal(3, watcher.ActiveWeaponId);
        Assert.Equal(15f, watcher.GetResource(ResourceType.Rockets));
        clients.StopSpectating(watcher);
        Assert.True(watcher.IsObserver);
        Assert.Null(watcher.Spectatee);
        Assert.Equal(target.Origin, watcher.Origin);
        Assert.Equal(Vector3.Zero, watcher.Velocity);
        Assert.Equal(Vector3.Zero, watcher.ViewOfs);
        Assert.Equal(0, watcher.PressedKeys);
        Assert.Equal(0f, watcher.Health);
        Assert.Equal(-1, watcher.ActiveWeaponId);
        Assert.Equal(-1, watcher.SwitchWeaponId);
        Assert.Empty(watcher.OwnedWeapons);
        Assert.Equal(0f, watcher.GetResource(ResourceType.Rockets));
        Assert.Equal(3, target.ActiveWeaponId);
        Assert.Equal(15f, target.GetResource(ResourceType.Rockets));
    }

    [Fact]
    public void SpectatorOnly_CannotJoin_ButAnOrdinaryClientCan()
    {
        GameWorld world = World();
        Api.Cvars.Set("sv_spectate", "1");
        ClientManager.ClientInfo watcher = world.Clients.ClientConnect(isBot: false, netName: "watcher");
        watcher.SpectatorOnly = true;
        ClientManager.ClientInfo player = world.Clients.ClientConnect(isBot: false, netName: "player");

        for (int i = 0; i < 200 && world.Time <= ClientManager.MinSpecTime; i++)
            world.Frame(SimulationLoop.TicRate);

        Assert.False(world.Clients.JoinAllowed(watcher.Player, world.Time));
        world.Commands.Execute("join", isServerConsole: false, caller: watcher.Player);
        Assert.True(watcher.Player.IsObserver, "a watch-only client stays an observer after `join`");

        world.Commands.Execute("join", isServerConsole: false, caller: player.Player);
        Assert.False(player.Player.IsObserver, "an ordinary client still joins");
    }

    [Fact]
    public void SpectatorOnly_IsNotAutojoined_EvenWithSvSpectate0()
    {
        GameWorld world = World();
        Api.Cvars.Set("sv_spectate", "0"); // the autojoin enable
        ClientManager.ClientInfo watcher = world.Clients.ClientConnect(isBot: false, netName: "watcher");
        watcher.SpectatorOnly = true;
        Player p = watcher.Player;

        float until = world.Time + 2.0f;
        while (world.Time < until)
        {
            world.Frame(SimulationLoop.TicRate);
            world.Clients.ObserverOrSpectatorThink(p, jumpHeld: false, attackHeld: false);
        }
        Assert.True(p.IsObserver, "a watch-only client is never autojoined");
    }

    [Fact]
    public void SpectatorOnly_JoinCommand_SaysWhy()
    {
        GameWorld world = World();
        ClientManager.ClientInfo watcher = world.Clients.ClientConnect(isBot: false, netName: "watcher");
        watcher.SpectatorOnly = true;
        for (int i = 0; i < 200 && world.Time <= ClientManager.MinSpecTime; i++)
            world.Frame(SimulationLoop.TicRate);

        CommandContext ctx = world.Commands.Execute("join", isServerConsole: false, caller: watcher.Player);
        Assert.Contains(ClientManager.SpectatorOnlyJoinRefusal, ctx.Output);
    }

    [Fact]
    public void A_Watch_Only_World_Gives_Nobody_A_Body()
    {
        GameWorld world = World();
        Api.Cvars.Set("sv_spectate", "0"); // the listen host's setting, which autojoins
        world.Clients.WatchOnly = true;    // a replay
        Player p = world.Clients.ClientConnect(isBot: false, netName: "viewer").Player;
        // Replay hosts run their own follow buttons, NOT the live join think below.
        Assert.True(p.MoveType is MoveType.Noclip or MoveType.FlyWorldOnly);
        for (int i = 0; i < 400; i++)
        {
            world.Frame(SimulationLoop.TicRate);
            world.Clients.ObserverOrSpectatorThink(p, jumpHeld: i % 2 == 0, attackHeld: false);
        }
        world.Commands.Execute("join", isServerConsole: false, caller: p);
        Assert.False(world.Clients.Join(p));
        Assert.True(p.IsObserver);
    }

    [Fact]
    public void SpectatorOnly_DoesNotTakeASeat()
    {
        GameWorld world = World();
        world.Bots.MaxClients = 2;
        ClientManager.ClientInfo watcher = world.Clients.ClientConnect(isBot: false, netName: "watcher");
        watcher.SpectatorOnly = true;
        world.Clients.ClientConnect(isBot: false, netName: "duelist");

        Assert.Equal(2, world.Clients.PlayerCount);
        Assert.Equal(1, world.Clients.SeatCount);
        Assert.False(watcher.TakesSeat);
        // The browser's free-slot count is not eaten by the watcher either (QC maxclients - totalClients).
        Assert.Equal(1, world.FreeSlotsForStatus());
    }

    [Fact]
    public void Duel_Reserves_The_Last_Place_Until_Spawn_Or_Disconnect()
    {
        GameWorld world = World("duel");
        world.Bots.MaxClients = 8;
        var first = world.Clients.ClientConnect(netName: "first");
        first.MustPlay = true;
        Assert.True(world.Clients.Join(first.Player));
        Assert.Equal(1, world.FreeSlotsForStatus());

        var second = world.Clients.ClientConnect(netName: "second");
        second.MustPlay = true;
        Assert.True(second.Player.IsObserver);
        Assert.Equal(0, world.FreeSlotsForStatus());
        world.Clients.ClientDisconnect(second.Player);
        Assert.Equal(1, world.FreeSlotsForStatus());

        var replacement = world.Clients.ClientConnect(netName: "replacement");
        replacement.MustPlay = true;
        for (int i = 0; i < 160; i++)
        {
            world.Frame(SimulationLoop.TicRate);
            world.Clients.ObserverOrSpectatorThink(replacement.Player, false, false);
        }
        Assert.False(replacement.Player.IsObserver);
        Assert.Equal(0, world.FreeSlotsForStatus());
    }

    [Theory]
    [InlineData("198.51.100.")]
    [InlineData("abc123")]
    public void PlayBan_PreventsRequiredAdmission_ButStillAllowsOrdinarySpectating(string prefix)
    {
        GameWorld world = World("duel");
        const string address = "198.51.100.42", id = "abc123def456";
        Api.Cvars.Set(Bans.PlayBanList, prefix);
        Api.Cvars.Set("sv_spectate", "1");
        Assert.True(world.FreeSlotsForStatus() > 0);
        Assert.False(world.CanAdmitRequiredPlayer(address, id));
        Assert.True(world.CanAdmitRequiredPlayer("203.0.113.42", "123abcdef456"));

        var ordinary = world.Clients.ClientConnect(netAddress: address, persistentId: id);
        while (world.Time < ClientManager.MinSpecTime + 1f)
            world.Frame(SimulationLoop.TicRate);
        Assert.True(world.Clients.ObserverOrSpectatorThink(ordinary.Player, true, false));
        Assert.True(ordinary.Player.IsObserver);
        Assert.True(ordinary.IsConnected);
        Api.Cvars.Set(Bans.PlayBanList, "");
        Assert.True(world.CanAdmitRequiredPlayer(address, id));
        Assert.True(world.Clients.JoinAllowed(ordinary.Player, world.Time));
    }

    [Theory]
    [InlineData(true)]  // gametype refuses the join
    [InlineData(false)] // join allowed, but no spawn point
    public void MustPlay_BlockedInitialJoin_ClosesAndReleasesItsReservation(bool withSpawns)
    {
        GameWorld world = World("duel", withSpawns);
        world.Bots.MaxClients = 8;
        var gate = world.Clients.GametypeJoinGate;
        if (withSpawns)
        {
            Assert.True(world.Clients.Join(world.Clients.ClientConnect(netName: "first").Player));
            world.Clients.GametypeJoinGate = _ => false;
        }
        int free = world.FreeSlotsForStatus();
        int seats = world.Clients.SeatCount;
        var blocked = world.Clients.ClientConnect(netName: "blocked");
        blocked.MustPlay = true;
        Assert.Equal(free - 1, world.FreeSlotsForStatus());

        bool keep = true;
        for (int i = 0; keep && world.Time < 8f; i++)
        {
            world.Frame(SimulationLoop.TicRate);
            keep = world.Clients.ObserverOrSpectatorThink(blocked.Player, i % 2 == 0, attackHeld: true);
            Assert.Null(blocked.Player.Spectatee);
        }
        Assert.False(keep);
        Assert.False(blocked.IsConnected);
        Assert.Equal(seats, world.Clients.SeatCount);
        Assert.Equal(free, world.FreeSlotsForStatus());

        if (withSpawns)
        {
            world.Clients.GametypeJoinGate = gate;
            var replacement = world.Clients.ClientConnect(netName: "replacement");
            replacement.MustPlay = true;
            // The join gate reads the tick's start time. World.Time already points at the next tick.
            while (Api.Clock.Time < replacement.JoinTime + ClientManager.MinSpecTime)
                world.Frame(SimulationLoop.TicRate);
            Assert.True(world.Clients.ObserverOrSpectatorThink(replacement.Player, false, false));
            Assert.False(replacement.Player.IsObserver);
        }
    }

    [Fact]
    public void MustPlay_WaitsForGraceAndMod_ThenRetriesATemporaryBlock()
    {
        GameWorld world = World();
        var client = world.Clients.ClientConnect();
        client.MustPlay = true;
        Assert.True(world.Clients.ObserverOrSpectatorThink(client.Player, true, false));
        Assert.True(client.Player.IsObserver);

        // ServerNet doesn't drive observer think during a required download. Neither elapsed
        // world time nor a round reset may admit the client or consume its join attempts.
        while (world.Time < 8f)
            world.Frame(SimulationLoop.TicRate);
        world.ResetMap(fakeRoundStart: true);
        Assert.True(client.Player.IsObserver);
        var gate = world.Clients.GametypeJoinGate;
        world.Clients.GametypeJoinGate = _ => false;
        Assert.True(world.Clients.ObserverOrSpectatorThink(client.Player, false, false));
        Assert.True(client.Player.IsObserver);
        world.Clients.GametypeJoinGate = gate;
        float until = world.Time + 2f;
        while (client.Player.IsObserver && world.Time < until)
        {
            world.Frame(SimulationLoop.TicRate);
            Assert.True(world.Clients.ObserverOrSpectatorThink(client.Player, false, false));
        }
        Assert.False(client.Player.IsObserver);
    }

    [Fact]
    public void MustPlay_IsAutojoined_EvenWithSvSpectate1()
    {
        GameWorld world = World();
        Api.Cvars.Set("sv_spectate", "1"); // would otherwise hold a remote client as an observer
        ClientManager.ClientInfo duelist = world.Clients.ClientConnect(isBot: false, netName: "duelist");
        duelist.MustPlay = true;
        ClientManager.ClientInfo ordinary = world.Clients.ClientConnect(isBot: false, netName: "ordinary");

        float until = world.Time + 2.0f;
        while (world.Time < until)
        {
            world.Frame(SimulationLoop.TicRate);
            world.Clients.ObserverOrSpectatorThink(duelist.Player, jumpHeld: false, attackHeld: false);
            world.Clients.ObserverOrSpectatorThink(ordinary.Player, jumpHeld: false, attackHeld: false);
        }
        Assert.False(duelist.Player.IsObserver, "a client on a no-spectator server is put into the match");
        Assert.True(ordinary.Player.IsObserver, "an ordinary client still gets the sv_spectate observer hold");
    }

    [Fact]
    public void MustPlay_CannotSpectate()
    {
        GameWorld world = World();
        Api.Cvars.Set("sv_spectate", "1");
        Api.Cvars.Set("sv_relay_address", "relay.example.org:26010");
        try
        {
            ClientManager.ClientInfo duelist = world.Clients.ClientConnect(isBot: false, netName: "duelist");
            duelist.MustPlay = true;
            for (int i = 0; i < 200 && world.Time <= ClientManager.MinSpecTime; i++)
                world.Frame(SimulationLoop.TicRate);
            world.Commands.Execute("join", isServerConsole: false, caller: duelist.Player);
            Assert.False(duelist.Player.IsObserver);

            CommandContext ctx = world.Commands.Execute("spectate", isServerConsole: false, caller: duelist.Player);
            Assert.Contains(ClientManager.MustPlaySpectateRefusal, ctx.Output);
            Assert.Contains("relay.example.org:26010", ctx.Output);
            for (int i = 0; i < 300; i++)
                world.Frame(SimulationLoop.TicRate); // past any kill-delay countdown
            Assert.False(duelist.Player.IsObserver, "`spectate` must not turn a must-play client into an observer");
        }
        finally
        {
            Api.Cvars.Set("sv_relay_address", "");
        }
    }

    [Fact]
    public void MustPlay_TurnedObserverByAGamePath_IsNotKickedBySvSpectate0()
    {
        // The join gate (sv_maxspectators / relay redirect) runs once, at connect. Afterwards a must-play client
        // can still become an observer through game paths (idle move-to-spec, LMS elimination); being an
        // observer is fine, being disconnected is not. An ordinary observer still gets the stock kick.
        GameWorld world = World();
        Api.Cvars.Set("sv_spectate", "0");
        Api.Cvars.Set("g_maxplayers_spectator_blocktime", "1");
        try
        {
            ClientManager.ClientInfo duelist = world.Clients.ClientConnect(isBot: false, netName: "duelist");
            duelist.MustPlay = true;
            ClientManager.ClientInfo ordinary = world.Clients.ClientConnect(isBot: false, netName: "ordinary");
            float until = world.Time + 2.0f;
            while (world.Time < until)
            {
                world.Frame(SimulationLoop.TicRate);
                world.Clients.ObserverOrSpectatorThink(duelist.Player, jumpHeld: false, attackHeld: false);
                world.Clients.ObserverOrSpectatorThink(ordinary.Player, jumpHeld: false, attackHeld: false);
            }
            Assert.False(duelist.Player.IsObserver);
            Assert.False(ordinary.Player.IsObserver);

            // Both are moved to spectators the way sv_maxidle_playertospectator does it.
            world.Clients.PutObserverInServer(duelist.Player);
            world.Clients.PutObserverInServer(ordinary.Player);
            Assert.True(duelist.Player.IsObserver);

            for (int i = 0; i < (int)(8f / SimulationLoop.TicRate); i++)
            {
                world.Frame(SimulationLoop.TicRate);
                Assert.True(world.Clients.ObserverOrSpectatorThink(duelist.Player, false, false));
            }

            Assert.True(duelist.Player.IsObserver);
            Assert.NotNull(world.Clients.InfoOf(duelist.Player));
            Assert.True(duelist.IsConnected, "a must-play client is never disconnected for being an observer");
            Assert.Null(world.Clients.InfoOf(ordinary.Player)); // control: the stock sv_spectate 0 kick still fires
        }
        finally
        {
            Api.Cvars.Set("g_maxplayers_spectator_blocktime", "10");
        }
    }
}
