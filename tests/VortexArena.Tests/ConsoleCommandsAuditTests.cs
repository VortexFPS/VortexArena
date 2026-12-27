using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using VortexArena.Common.Config;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Scoring;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Console;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vfs;
using VortexArena.Net;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Regression and feature tests for the console-commands audit:
/// <c>lsmaps</c>/<c>maplist</c>/<c>printmaplist</c>, <c>endmatch</c>, <c>devmap</c>,
/// <c>cvar_resettodefaults_*</c>, <c>settemp</c> auto-restore, live <c>name</c>/<c>color</c>/
/// <c>playermodel</c>/<c>playerskin</c> routing, <c>rcon</c>, <c>changelevel</c>/<c>chmap</c>,
/// <c>saveconfig</c>/<c>writeconfig</c>, <c>aliaslist</c>, <c>ls</c>/<c>dir</c>/<c>which</c>,
/// <c>defer_clear</c>/<c>defer_clear_all</c>, <c>team</c>, <c>status</c>, and <c>sv_cmd</c> prefix dispatch.
/// </summary>
[Collection("GlobalState")]
public class ConsoleCommandsAuditTests
{
    private static GameWorld NewWorld(string gametype = "dm")
    {
        var world = new GameWorld(new CollisionWorld()) { MapName = "boil" };
        world.Boot(gametype);
        return world;
    }

    private static Player NewCaller(string name = "Player")
    {
        var p = new Player { NetName = name, Flags = EntFlags.Client, PlayerId = 1 };
        Api.Entities.SetOrigin(p, System.Numerics.Vector3.Zero);
        return p;
    }

    private static (ConfigInterpreter Interp, CvarService Cvars, List<string> Output, ConsoleCommands Cc) MakeConsole(
        Func<string, string?>? localRouter = null, Action<string>? remote = null)
    {
        var cvars = new CvarService();
        var interp = new ConfigInterpreter(cvars, _ => null);
        var output = new List<string>();
        BindTable.Reset();
        var cc = new ConsoleCommands(interp, cvars, output.Add, clear: output.Clear, localRouter, remote);
        return (interp, cvars, output, cc);
    }

    // ========================================================================= lsmaps / maps / listmaps

    [Fact]
    public void Lsmaps_AcceptsOptionalGametypeFilter_AndWildcardAll()
    {
        var world = NewWorld("dm");
        string? seenMode = null;
        world.Commands.Replies.RecordMapCatalog = mode =>
        {
            seenMode = mode;
            return mode switch
            {
                "ctf" => new[] { "dance", "implosion" },
                "" => new[] { "boil", "dance", "implosion" },
                _ => new[] { "boil" },
            };
        };

        string defaultReply = world.Commands.Execute("lsmaps", isServerConsole: true).Output;
        Assert.Equal("dm", seenMode);
        Assert.Contains("boil", defaultReply);

        string ctfReply = world.Commands.Execute("lsmaps ctf", isServerConsole: true).Output;
        Assert.Equal("ctf", seenMode);
        Assert.Contains("dance", ctfReply);
        Assert.Contains("implosion", ctfReply);
        Assert.DoesNotContain("boil", ctfReply);

        string allReply = world.Commands.Execute("lsmaps all", isServerConsole: true).Output;
        Assert.Equal("", seenMode);
        Assert.Contains("Maps available (3)", allReply);

        string starReply = world.Commands.Execute("lsmaps *", isServerConsole: true).Output;
        Assert.Equal("", seenMode);
        Assert.Contains("Maps available (3)", starReply);
    }

    [Fact]
    public void Lsmaps_MapsAndListmaps_AliasesWorkForServerAndRemoteClients()
    {
        var world = NewWorld("dm");
        world.Commands.Replies.RecordMapCatalog = mode => mode == "ctf" ? new[] { "dance" } : new[] { "boil" };
        Player caller = NewCaller();

        Assert.True(ClientCommandRegistry.IsClientCallable("maps"));
        Assert.True(ClientCommandRegistry.IsClientCallable("listmaps"));

        Assert.Contains("dance", world.Commands.Execute("maps ctf", isServerConsole: false, caller: caller).Output);
        Assert.Contains("dance", world.Commands.Execute("listmaps ctf", isServerConsole: false, caller: caller).Output);
        Assert.Contains("dance", world.Commands.Execute("sv_cmd maps ctf", isServerConsole: true).Output);
        Assert.Contains("boil", world.Commands.Execute("sv_cmd listmaps", isServerConsole: true).Output);
    }

    [Fact]
    public void Lsmaps_FallsBackGracefully_WhenRecordMapCatalogIsNull()
    {
        var world = NewWorld("dm");
        world.Commands.Replies.RecordMapCatalog = null;
        world.Rotation.AllowedMaps = () => new[] { "boil", "solarium" };

        string fromAllowed = world.Commands.Execute("lsmaps", isServerConsole: true).Output;
        Assert.Contains("Maps available (2)", fromAllowed);
        Assert.Contains("boil", fromAllowed);
        Assert.Contains("solarium", fromAllowed);

        // Even when AllowedMaps returns empty (or is unwired), fall back to g_maplist via MapListStore.
        world.Rotation.AllowedMaps = static () => Array.Empty<string>();
        Cvars.Set("g_maplist", "stormkeep xoylent");
        string fromCvar = world.Commands.Execute("lsmaps", isServerConsole: true).Output;
        Assert.Contains("stormkeep", fromCvar);
        Assert.Contains("xoylent", fromCvar);
    }

    // ========================================================================= maplist & printmaplist

    [Fact]
    public void Maplist_BareListShow_AndPrintmaplist_DisplayRotationOfflineAndServer()
    {
        var (interp, cvars, output, _) = MakeConsole();
        cvars.Set("g_maplist", "boil dance");

        interp.ExecuteLine("maplist");
        Assert.Contains(output, l => l.Contains("Maps in list (2)") && l.Contains("boil") && l.Contains("dance"));

        output.Clear();
        interp.ExecuteLine("maplist list");
        Assert.Contains(output, l => l.Contains("Maps in list (2)"));

        output.Clear();
        interp.ExecuteLine("maplist show");
        Assert.Contains(output, l => l.Contains("Maps in list (2)"));

        output.Clear();
        interp.ExecuteLine("printmaplist");
        Assert.Contains(output, l => l.Contains("Maps in list (2)"));

        // Server bus bare `maplist` also prints the rotation cleanly.
        var world = NewWorld("dm");
        Cvars.Set("g_maplist", "stormkeep boil");
        string serverBare = world.Commands.Execute("maplist", isServerConsole: true).Output;
        Assert.Contains("Maps in list (2)", serverBare);
        Assert.Contains("stormkeep", serverBare);
    }

    [Fact]
    public void Maplist_PureRemoteClient_DoesNotMutateLocalGMaplist_AndForwardsView()
    {
        var sent = new List<string>();
        var (interp, cvars, output, cc) = MakeConsole(localRouter: null, remote: sent.Add);
        cc.IsConnectedRemote = () => true;
        cvars.Set("g_maplist", "local_only");

        interp.ExecuteLine("maplist");
        interp.ExecuteLine("maplist list");
        interp.ExecuteLine("maplist show");
        interp.ExecuteLine("printmaplist");
        Assert.Equal(new[] { "printmaplist", "printmaplist", "printmaplist", "printmaplist" }, sent);

        sent.Clear();
        output.Clear();
        interp.ExecuteLine("maplist add stormkeep");
        interp.ExecuteLine("maplist remove local_only");
        interp.ExecuteLine("maplist shuffle");
        interp.ExecuteLine("maplist cleanup");

        Assert.Equal("local_only", cvars.GetString("g_maplist"));
        Assert.Empty(sent);
        Assert.Equal(4, output.Count);
        Assert.All(output, line => Assert.Contains("remote server", line, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Maplist_Mutations_PrintClearConfirmations()
    {
        var (interp, cvars, output, cc) = MakeConsole();
        cc.MapExists = m => m != "gone";
        cc.MapSupportsGametype = _ => true;
        cc.ShuffleRng = new Random(42);
        cvars.Set("g_maplist", "boil gone");

        interp.ExecuteLine("maplist add dance");
        Assert.Contains(output, l => l.Contains("added \"dance\"", StringComparison.OrdinalIgnoreCase));

        output.Clear();
        interp.ExecuteLine("maplist remove missing");
        Assert.Contains(output, l => l.Contains("not in g_maplist", StringComparison.OrdinalIgnoreCase));

        output.Clear();
        interp.ExecuteLine("maplist remove dance");
        Assert.Contains(output, l => l.Contains("removed \"dance\"", StringComparison.OrdinalIgnoreCase));

        output.Clear();
        interp.ExecuteLine("maplist shuffle");
        Assert.Contains(output, l => l.Contains("shuffled", StringComparison.OrdinalIgnoreCase));

        output.Clear();
        interp.ExecuteLine("maplist cleanup");
        Assert.Contains(output, l => l.Contains("removed 1", StringComparison.OrdinalIgnoreCase));

        output.Clear();
        interp.ExecuteLine("maplist cleanup");
        Assert.Contains(output, l => l.Contains("removed 0", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Maplist_RegisterMaplistCommand_SharesHelpAndBehavior()
    {
        var cvars = new CvarService();
        var interp = new ConfigInterpreter(cvars, _ => null);
        var lines = new List<string>();
        ConsoleCommands.RegisterMaplistCommand(interp, cvars, lines.Add, mapExists: null, mapSupportsGametype: null);

        Assert.Equal(ConsoleCommands.MaplistHelp, interp.CommandDescription("maplist"));
        interp.ExecuteLine("maplist add boil");
        Assert.Equal("boil", cvars.GetString("g_maplist"));
        lines.Clear();
        interp.ExecuteLine("maplist");
        Assert.Contains(lines, l => l.Contains("boil"));
    }

    [Fact]
    public void Completion_CompletesMaplistSubcommands_Maps_Chmap_AndTeam()
    {
        var (interp, _, _, cc) = MakeConsole();
        cc.Completion.MapNames = () => new[] { "boil", "stormkeep" };

        var sub = cc.Completion.Complete("maplist a", "maplist a".Length);
        Assert.Equal("maplist add ", sub.Line);

        var secondArg = cc.Completion.Complete("maplist add st", "maplist add st".Length);
        Assert.Equal("maplist add stormkeep ", secondArg.Line);

        var chmap = cc.Completion.Complete("chmap bo", "chmap bo".Length);
        Assert.Equal("chmap boil ", chmap.Line);

        var team = cc.Completion.Complete("team r", "team r".Length);
        Assert.Equal("team red ", team.Line);
    }

    // ========================================================================= endmatch / devmap / cvar_resettodefaults

    [Fact]
    public void Endmatch_ShippedAlias_RoutesToSvCmd_InsteadOfDeadCvar()
    {
        string pk3Dir = TestPaths.CorePk3Dir;
        if (!File.Exists(Path.Combine(pk3Dir, "commands.cfg"))) return;

        var cvars = new CvarService();
        ConfigInterpreter interp = ConfigLoader.Load(cvars, p =>
        {
            string full = Path.Combine(pk3Dir, p);
            return File.Exists(full) ? File.ReadAllText(full) : null;
        }, "xonotic-common.cfg");

        var dispatched = new List<string>();
        foreach (string verb in new[] { "cmd", "sv_cmd", "cl_cmd", "menu_cmd" })
        {
            string captured = verb;
            interp.RegisterCommand(verb, argv => dispatched.Add($"{captured}:{string.Join(' ', argv.Skip(1))}"));
        }

        interp.ExecuteLine("endmatch");
        Assert.Equal(new[] { "sv_cmd:endmatch" }, dispatched);
        Assert.Equal("0", cvars.GetString("_endmatch"));
    }

    [Fact]
    public void Endmatch_SvCmdEndmatch_AndLegacyEndmatchCvar_TriggerIntermission()
    {
        try
        {
            var world = NewWorld("dm");
            Assert.False(world.Intermission.Running);
            world.Commands.Execute("sv_cmd endmatch", isServerConsole: true);
            Assert.True(world.Intermission.Running);

            // Legacy `_endmatch 1` compatibility path also ends the match on tick and resets `_endmatch`.
            var world2 = NewWorld("dm");
            Assert.False(world2.Intermission.Running);
            Cvars.Set("_endmatch", "1");
            world2.Frame(0.05f);
            Assert.True(world2.Intermission.Running);
            Assert.Equal("0", Cvars.String("_endmatch"));
        }
        finally
        {
            GameScores.GameStopped = false;
            Cvars.Set("_endmatch", "0");
        }
    }

    [Fact]
    public void Devmap_EnablesSvCheats_AndInvokesChangeLevel()
    {
        var world = NewWorld("dm");
        try
        {
            Cvars.Set("sv_cheats", "0");
            string? changedTo = null;
            world.Commands.ChangeLevelHandler = m => changedTo = m;

            string usage = world.Commands.Execute("devmap", isServerConsole: true).Output;
            Assert.Contains("usage: devmap", usage);
            Assert.Null(changedTo);
            Assert.Equal("0", Cvars.String("sv_cheats"));

            string ok = world.Commands.Execute("devmap stormkeep", isServerConsole: true).Output;
            Assert.Equal("stormkeep", changedTo);
            Assert.Equal("1", Cvars.String("sv_cheats"));
            Assert.Contains("sv_cheats 1", ok);
        }
        finally
        {
            Cvars.Set("sv_cheats", "0");
        }
    }

    [Fact]
    public void CvarResetToDefaults_RespectsSavedVsNosaveScope()
    {
        var (interp, cvars, _, _) = MakeConsole();
        cvars.Register("saved_pref", "1", CvarFlags.Save);
        cvars.Register("session_opt", "10", CvarFlags.None);
        cvars.LockDefaults();

        cvars.Set("saved_pref", "2");
        cvars.Set("session_opt", "20");

        // _saveonly / _saved resets ONLY archived cvars.
        interp.ExecuteLine("cvar_resettodefaults_saveonly");
        Assert.Equal("1", cvars.GetString("saved_pref"));
        Assert.Equal("20", cvars.GetString("session_opt"));

        // _nosaveonly / _nosave resets ONLY non-archived cvars.
        cvars.Set("saved_pref", "3");
        interp.ExecuteLine("cvar_resettodefaults_nosaveonly");
        Assert.Equal("3", cvars.GetString("saved_pref"));
        Assert.Equal("10", cvars.GetString("session_opt"));

        // _all resets both.
        cvars.Set("session_opt", "30");
        interp.ExecuteLine("cvar_resettodefaults_all");
        Assert.Equal("1", cvars.GetString("saved_pref"));
        Assert.Equal("10", cvars.GetString("session_opt"));
    }

    // ========================================================================= settemp auto-restore

    [Fact]
    public void Settemp_AutoRestores_OnMapChange_Changelevel_AndShutdown()
    {
        var world = NewWorld("dm");
        Cvars.Set("sv_gravity", "800");
        world.Commands.Execute("settemp sv_gravity 350", isServerConsole: true);
        Assert.Equal("350", Cvars.String("sv_gravity"));

        world.Commands.Execute("changelevel dance", isServerConsole: true);
        Assert.Equal("800", Cvars.String("sv_gravity"));

        // Shutdown also restores any active settemp overrides.
        world.Commands.Execute("settemp sv_gravity 250", isServerConsole: true);
        Assert.Equal("250", Cvars.String("sv_gravity"));
        world.Shutdown();
        Assert.Equal("800", Cvars.String("sv_gravity"));

        // Client ConsoleCommands.RestoreSettemp() restores local overrides too.
        var (interp, cvars, _, cc) = MakeConsole();
        cvars.Set("cl_demo_var", "orig");
        interp.ExecuteLine("settemp cl_demo_var temp");
        Assert.Equal("temp", cvars.GetString("cl_demo_var"));
        cc.RestoreSettemp();
        Assert.Equal("orig", cvars.GetString("cl_demo_var"));
    }

    // ========================================================================= live name / color / playermodel / playerskin

    [Fact]
    public void ConsoleCommands_IdentityCommands_SetArchivedCvarsAndForward()
    {
        var forwarded = new List<string>();
        var (interp, cvars, _, cc) = MakeConsole(localRouter: null, remote: forwarded.Add);
        cc.IsConnectedRemote = () => true;
        cvars.Set("_cl_color", "52"); // shirt=3, pants=4

        interp.ExecuteLine("name Captain Vortex");
        Assert.Equal("Captain Vortex", cvars.GetString("_cl_name"));
        Assert.Equal("Captain Vortex", cvars.GetString("name"));
        Assert.True(cvars.IsArchived("_cl_name"));

        interp.ExecuteLine("color -1 -1");
        Assert.Equal("52", cvars.GetString("_cl_color"));

        interp.ExecuteLine("color 2 7");
        Assert.Equal(((7 << 4) | 2).ToString(), cvars.GetString("_cl_color"));

        interp.ExecuteLine("playermodel models/player/nyx.iqm");
        Assert.Equal("models/player/nyx.iqm", cvars.GetString("_cl_playermodel"));

        interp.ExecuteLine("playerskin 2");
        Assert.Equal("2", cvars.GetString("_cl_playerskin"));

        Assert.Equal(new[]
        {
            "name \"Captain Vortex\"",
            "color 52",
            "color 114",
            "playermodel \"models/player/nyx.iqm\"",
            "playerskin 2",
        }, forwarded);
    }

    [Fact]
    public void ServerCommands_NameColorPlayermodelPlayerskin_UpdateLivePlayerSafely()
    {
        var world = NewWorld("dm");
        Cvars.Set("sv_defaultcharacter", "0");
        Player p = NewCaller("OldName");
        p.IsObserver = false;
        p.FragsStatus = Player.FragsPlayer;
        world.PlayerAssetExists = path => path is "models/player/erebus.iqm" or "models/player/nyx.iqm";

        var broadcasts = new List<string>();
        world.Commands.ChatBroadcast = broadcasts.Add;

        int verBefore = GameScores.Version;
        world.Commands.Execute("name \"New Hero\"", isServerConsole: false, caller: p);
        Assert.Equal("New Hero", p.NetName);
        Assert.True(GameScores.Version > verBefore);
        Assert.Contains(broadcasts, b => b.Contains("OldName") && b.Contains("New Hero"));

        // Color two-arg + negative preservation
        world.Commands.Execute("color 4 13", isServerConsole: false, caller: p);
        Assert.Equal((13 << 4) | 4, p.ClientColors);
        world.Commands.Execute("color -1 -1", isServerConsole: false, caller: p);
        Assert.Equal((13 << 4) | 4, p.ClientColors);
        world.Commands.Execute("color -1 5", isServerConsole: false, caller: p);
        Assert.Equal((5 << 4) | 4, p.ClientColors);

        // Playermodel normalization + path-traversal rejection
        world.Commands.Execute("playermodel nyx", isServerConsole: false, caller: p);
        Assert.Equal("models/player/nyx.iqm", p.DesiredPlayerModel);
        Assert.Equal("models/player/nyx.iqm", p.Model);

        string badTraversal = world.Commands.Execute("playermodel ../secret.iqm", isServerConsole: false, caller: p).Output;
        Assert.Contains("Invalid player model path", badTraversal);
        Assert.Equal("models/player/nyx.iqm", p.DesiredPlayerModel);

        string badPrefix = world.Commands.Execute("playermodel models/weapons/g_laser.md3", isServerConsole: false, caller: p).Output;
        Assert.Contains("models/player/", badPrefix);

        // Playerskin
        world.Commands.Execute("playerskin 3", isServerConsole: false, caller: p);
        Assert.Equal(3, p.DesiredPlayerSkin);
        Assert.Equal(3, p.Skin);

        string badSkin = world.Commands.Execute("playerskin 99", isServerConsole: false, caller: p).Output;
        Assert.Contains("usage: playerskin", badSkin);
        Assert.Equal(3, p.DesiredPlayerSkin);
    }

    // ========================================================================= rcon client <-> server

    [Fact]
    public async Task RconClient_RoundTripsAgainstRconServer_AllModesAndChunkedReplies()
    {
        const string pw = "super-secret-pw";
        int serverMode = 0;
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var server = new RconServer(
            () => new RconConfig { Password = pw, SecureLevel = serverMode, MaxTimeDiffSeconds = 10, ChallengeTimeoutSeconds = 10 },
            unixTime: () => nowUnix);

        using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var serverEp = (IPEndPoint)listener.Client.LocalEndPoint!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Task pump = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    UdpReceiveResult recv = await listener.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    if (recv.Buffer.Length < 4) continue;
                    bool isLocal = IPAddress.IsLoopback(recv.RemoteEndPoint.Address);
                    server.Handle(
                        recv.RemoteEndPoint,
                        recv.Buffer.AsSpan(4),
                        isLocal,
                        cmd => cmd == "bigdump" ? new string('A', 2500) : $"ok:{cmd}",
                        reply =>
                        {
                            // For bigdump, send multi-chunk packets to prove RconClient reassembles them!
                            if (reply.Length > 5 && reply[4] == (byte)'n' && reply.Length >= 1000)
                            {
                                foreach (byte[] chunk in RconProtocol.BuildResponseChunks(new string('A', 2500)))
                                    listener.Send(chunk, chunk.Length, recv.RemoteEndPoint);
                            }
                            else
                            {
                                listener.Send(reply, reply.Length, recv.RemoteEndPoint);
                            }
                        });
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
            }
        });

        try
        {
            // Mode 0: plaintext localhost
            serverMode = 0;
            RconSendResult r0 = await RconClient.SendAsync(serverEp, pw, 0, "status",
                timeout: TimeSpan.FromSeconds(2), followUpWindow: TimeSpan.FromMilliseconds(30), unixTime: () => nowUnix);
            Assert.True(r0.Ok, r0.Error);
            Assert.Equal("ok:status", r0.Output);

            // Mode 1: HMAC-MD4 TIME
            serverMode = 1;
            RconSendResult r1 = await RconClient.SendAsync(serverEp, pw, 1, "who",
                timeout: TimeSpan.FromSeconds(2), followUpWindow: TimeSpan.FromMilliseconds(30), unixTime: () => nowUnix);
            Assert.True(r1.Ok, r1.Error);
            Assert.Equal("ok:who", r1.Output);

            // Mode 2: Challenge-response HMAC-MD4
            serverMode = 2;
            RconSendResult r2 = await RconClient.SendAsync(serverEp, pw, 2, "endmatch",
                timeout: TimeSpan.FromSeconds(2), followUpWindow: TimeSpan.FromMilliseconds(30), unixTime: () => nowUnix);
            Assert.True(r2.Ok, r2.Error);
            Assert.Equal("ok:endmatch", r2.Output);

            // Multi-chunk reply assembly
            RconSendResult big = await RconClient.SendAsync(serverEp, pw, 2, "bigdump",
                timeout: TimeSpan.FromSeconds(2), followUpWindow: TimeSpan.FromMilliseconds(80), unixTime: () => nowUnix);
            Assert.True(big.Ok, big.Error);
            Assert.Equal(2500, big.Output.Length);

            // Wrong password returns server denial and NEVER leaks password
            RconSendResult bad = await RconClient.SendAsync(serverEp, "wrong-pw", 2, "status",
                timeout: TimeSpan.FromSeconds(2), followUpWindow: TimeSpan.FromMilliseconds(30), unixTime: () => nowUnix);
            Assert.True(bad.Ok);
            Assert.Contains("Bad rcon", bad.Output);
            Assert.DoesNotContain("wrong-pw", bad.Output);
            Assert.DoesNotContain(pw, bad.Output);
        }
        finally
        {
            cts.Cancel();
            listener.Close();
            await pump;
        }
    }

    [Fact]
    public void RconClient_TryResolveEndpoint_ParsesIpv4Ipv6AndRejectsInvalidPorts()
    {
        Assert.True(RconClient.TryResolveEndpoint("127.0.0.1", 26001, out var ep1, out _));
        Assert.Equal(26001, ep1!.Port);

        Assert.True(RconClient.TryResolveEndpoint("127.0.0.1:27001", 26001, out var ep2, out _));
        Assert.Equal(27001, ep2!.Port);

        Assert.True(RconClient.TryResolveEndpoint("[::1]:26005", 26001, out var ep3, out _));
        Assert.Equal(IPAddress.IPv6Loopback, ep3!.Address);
        Assert.Equal(26005, ep3.Port);

        Assert.False(RconClient.TryResolveEndpoint("127.0.0.1:99999", 26001, out _, out _));
    }

    [Fact]
    public void RconSecure_CvarAssignmentWorksInConfigInterpreter()
    {
        // Regression: rcon_secure was mistakenly listed in ConfigInterpreter.NonCvarCommands,
        // causing `rcon_secure 1` in commands.cfg and console input to be dropped instead of setting the cvar!
        var cvars = new CvarService();
        var interp = new ConfigInterpreter(cvars, _ => null);
        interp.ExecuteLine("rcon_secure 2");
        Assert.Equal("2", cvars.GetString("rcon_secure"));
    }

    // ========================================================================= changelevel, saveconfig, aliaslist, ls/which, defer_clear, team, status

    [Fact]
    public void Changelevel_And_Chmap_InvokeChangeLevelHandler()
    {
        var world = NewWorld("dm");
        string? target = null;
        world.Commands.ChangeLevelHandler = m => target = m;

        world.Commands.Execute("changelevel dance", isServerConsole: true);
        Assert.Equal("dance", target);

        world.Commands.Execute("sv_cmd chmap solarium", isServerConsole: true);
        Assert.Equal("solarium", target);
    }

    [Fact]
    public void Saveconfig_And_Writeconfig_PersistArchivedCvarsAndBinds()
    {
        var (interp, cvars, output, cc) = MakeConsole();
        cvars.Register("cl_fov", "90", CvarFlags.Save);
        cvars.Register("temp_only", "0", CvarFlags.None);
        cvars.LockDefaults();
        cvars.Set("cl_fov", "110");
        cvars.Set("temp_only", "1");
        BindTable.Bind("F", "+use");

        string? writtenName = null;
        string? writtenBody = null;
        cc.FileWriter = (name, text) =>
        {
            writtenName = name;
            writtenBody = text;
            return "/user/" + name;
        };

        interp.ExecuteLine("saveconfig");
        Assert.Equal("config.cfg", writtenName);
        Assert.Contains("seta cl_fov \"110\"", writtenBody);
        Assert.DoesNotContain("temp_only", writtenBody);
        Assert.Contains("bind F \"+use\"", writtenBody);

        interp.ExecuteLine("writeconfig custom.cfg");
        Assert.Equal("custom.cfg", writtenName);

        // Path traversal rejected
        writtenName = null;
        output.Clear();
        interp.ExecuteLine("saveconfig ../escape.cfg");
        Assert.Null(writtenName);
        Assert.Contains(output, l => l.Contains("invalid filename", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Aliaslist_ListsAllAndFiltersByPrefix()
    {
        var (interp, _, output, _) = MakeConsole();
        interp.DefineAlias("my_zoom", "fov 40");
        interp.DefineAlias("my_reset", "fov 100");
        interp.DefineAlias("other_cmd", "echo hi");

        interp.ExecuteLine("aliaslist");
        Assert.Contains(output, l => l.Contains("my_zoom") && l.Contains("fov 40"));
        Assert.Contains(output, l => l.Contains("other_cmd"));
        Assert.Contains(output, l => l.Contains("3 alias(es)"));

        output.Clear();
        interp.ExecuteLine("aliaslist my_");
        Assert.Contains(output, l => l.Contains("my_zoom"));
        Assert.Contains(output, l => l.Contains("my_reset"));
        Assert.DoesNotContain(output, l => l.Contains("other_cmd"));
        Assert.Contains(output, l => l.Contains("2 alias(es)"));
    }

    [Fact]
    public void Ls_Dir_And_Which_QueryMountedVirtualFileSystem()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "vx-vfs-cmd-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "maps"));
            File.WriteAllText(Path.Combine(tempRoot, "maps", "boil.bsp"), "bsp");
            File.WriteAllText(Path.Combine(tempRoot, "maps", "dance.bsp"), "bsp");
            File.WriteAllText(Path.Combine(tempRoot, "autoexec.cfg"), "// cfg");

            using var vfs = new VirtualFileSystem();
            Assert.True(vfs.Mount(tempRoot));
            Assert.True(vfs.TryLocate("maps/boil.bsp", out string located));
            Assert.Equal(Path.GetFullPath(tempRoot), Path.GetFullPath(located));
            Assert.False(vfs.TryLocate("maps/missing.bsp", out _));

            var (interp, _, output, cc) = MakeConsole();
            cc.FileListProvider = pattern => vfs.Find("")
                .Where(k => ConsoleSearch.Glob(k.ToLowerInvariant(), pattern.ToLowerInvariant()))
                .ToList();
            cc.FileLocateProvider = p => vfs.TryLocate(p, out string src) ? src : null;

            interp.ExecuteLine("ls maps/*.bsp");
            Assert.Contains(output, l => l == "maps/boil.bsp");
            Assert.Contains(output, l => l == "maps/dance.bsp");
            Assert.DoesNotContain(output, l => l == "autoexec.cfg");

            // Regression: `bsp` alias in commands.cfg (`alias bsp "ls maps/*.bsp"`) must not be truncated at `/*`.
            output.Clear();
            interp.DefineAlias("bsp", "ls maps/*.bsp");
            interp.ExecuteLine("bsp");
            Assert.Contains(output, l => l == "maps/boil.bsp");
            Assert.Contains(output, l => l == "maps/dance.bsp");

            output.Clear();
            interp.ExecuteLine("dir *.cfg");
            Assert.Contains(output, l => l == "autoexec.cfg");

            output.Clear();
            interp.ExecuteLine("which maps/boil.bsp");
            Assert.Contains(output, l => l.Contains("maps/boil.bsp ->") && l.Contains(Path.GetFileName(tempRoot)));

            output.Clear();
            interp.ExecuteLine("which maps/missing.bsp");
            Assert.Contains(output, l => l.Contains("not found", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void DeferClear_And_DeferClearAll_EmptyPendingServerDefers()
    {
        var world = NewWorld("dm");
        world.Commands.Execute("defer 5 echo first", isServerConsole: true);
        world.Commands.Execute("defer 10 echo second", isServerConsole: true);
        Assert.Equal(2, world.Commands.Deferred.Count);

        string cleared = world.Commands.Execute("sv_cmd defer_clear", isServerConsole: true).Output;
        Assert.Equal(0, world.Commands.Deferred.Count);
        Assert.Contains("Cleared 2", cleared);

        world.Commands.Execute("defer 3 echo third", isServerConsole: true);
        string clearedAll = world.Commands.Execute("defer_clear_all", isServerConsole: true).Output;
        Assert.Equal(0, world.Commands.Deferred.Count);
        Assert.Contains("Cleared 1", clearedAll);
    }

    [Fact]
    public void Team_Command_RoutesTeamSelection_AndSpectateEvenInFfa()
    {
        Assert.True(ClientCommandRegistry.IsClientCallable("team"));

        // In FFA: `team spec` still moves player to spectators instead of failing "Not a team game."
        var dmWorld = NewWorld("dm");
        Cvars.Set("sv_spectate", "1");
        Player dmPlayer = NewCaller("Solo");
        dmPlayer.IsObserver = false;
        dmPlayer.FragsStatus = Player.FragsPlayer;
        string dmSpec = dmWorld.Commands.Execute("team spec", isServerConsole: false, caller: dmPlayer).Output;
        Assert.Contains("now spectating", dmSpec);

        // In TDM: `team auto` assigns a team
        var tdmWorld = NewWorld("tdm");
        Player tdmPlayer = NewCaller("TeamPlayer");
        tdmPlayer.Team = Teams.None;
        string tdmAuto = tdmWorld.Commands.Execute("team auto", isServerConsole: false, caller: tdmPlayer).Output;
        Assert.Contains("auto-selected", tdmAuto);
        Assert.NotEqual(Teams.None, (int)tdmPlayer.Team);
    }

    [Fact]
    public void Status_IsAllowedForRemoteClients_AndSvCmdBansWorksOnServerConsole()
    {
        var world = NewWorld("dm");
        Player caller = NewCaller("Guest");

        Assert.True(ClientCommandRegistry.IsClientCallable("status"));
        string statusOut = world.Commands.Execute("status", isServerConsole: false, caller: caller).Output;
        Assert.DoesNotContain("Unknown command", statusOut);
        Assert.Contains("gametype:", statusOut);

        string bansOut = world.Commands.Execute("sv_cmd bans", isServerConsole: true).Output;
        Assert.DoesNotContain("Unknown command", bansOut);

        string svCmdUsage = world.Commands.Execute("sv_cmd", isServerConsole: true).Output;
        Assert.Contains("usage: sv_cmd", svCmdUsage);

        // Remote client still cannot invoke sv_cmd.
        string clientSvCmd = world.Commands.Execute("sv_cmd bans", isServerConsole: false, caller: caller).Output;
        Assert.Contains("Unknown command \"sv_cmd\"", clientSvCmd);
    }

    [Fact]
    public void NewConsoleCommands_AllProvideNonEmptyHelpText()
    {
        var (interp, _, _, _) = MakeConsole();
        string[] expected =
        {
            "maplist", "printmaplist", "color", "playermodel", "playerskin",
            "cvar_resettodefaults_all", "cvar_resettodefaults_saveonly", "cvar_resettodefaults_saved",
            "cvar_resettodefaults_nosaveonly", "cvar_resettodefaults_nosave",
            "saveconfig", "writeconfig", "aliaslist", "ls", "dir", "which",
        };
        foreach (string cmd in expected)
        {
            Assert.Contains(cmd, interp.CommandNames, StringComparer.OrdinalIgnoreCase);
            Assert.False(string.IsNullOrWhiteSpace(interp.CommandDescription(cmd)),
                $"Command '{cmd}' should have non-empty help text.");
        }
    }
}
