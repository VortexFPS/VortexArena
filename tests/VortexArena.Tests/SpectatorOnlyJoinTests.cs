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
}
