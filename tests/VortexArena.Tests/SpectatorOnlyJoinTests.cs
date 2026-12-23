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

    private static GameWorld World()
    {
        var floor = new CollisionWorld();
        floor.AddBrush(Brush.FromBox(new Vector3(-4096f, -4096f, -64f), new Vector3(4096f, 4096f, 0f), SuperContents.Solid));
        floor.BuildGrid();
        var ents = new List<EntityDict>
        {
            new("worldspawn"),
            new EntityDict("info_player_deathmatch", new Vector3(0f, 0f, 16f)),
            new EntityDict("info_player_deathmatch", new Vector3(128f, 0f, 16f)),
        };
        var world = new GameWorld(floor, ents);
        world.Boot("dm");
        return world;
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

            for (int i = 0; i < (int)(5f / SimulationLoop.TicRate); i++)
                world.Frame(SimulationLoop.TicRate);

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
