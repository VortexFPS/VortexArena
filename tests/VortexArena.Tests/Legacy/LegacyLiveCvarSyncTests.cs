using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using VortexArena.Common.Config;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vfs;
using VortexArena.Legacy;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Menu;
using VortexArena.Legacy.Protocol;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// Bidirectional live cvar sync (<see cref="LegacyCvarSync"/>), live userinfo wire forwarding in
/// <see cref="LegacyClientSession"/> (<c>name</c>, <c>color</c>, <c>playermodel</c>, <c>playerskin</c>,
/// <c>rate</c>), generalized <c>sendcvar</c> forwarding in <see cref="CsqcConsole"/>, and
/// <c>color -1 -1</c> / multi-word <c>name</c> in <see cref="LegacyConsole"/>.
/// </summary>
public sealed class LegacyLiveCvarSyncTests
{
    [Fact]
    public void BidirectionalSync_MirrorsBothWays_WithVirtualAliases_AndNoFeedbackLoop()
    {
        CvarService player = new();
        CvarService legacy = new();
        CsqcEngineCvars.Register(legacy);
        using IDisposable virtuals = LegacyConsole.BindVirtualCvars(legacy);

        player.Register("_cl_name", "Player");
        player.Register("_cl_color", "0");
        player.Register("_cl_playermodel", "models/player/erebus.iqm");
        player.Register("_cl_playerskin", "0");
        player.Register("fov", "100");
        player.Register("cl_showfps", "0");
        player.Register("snd_soundradius", "1200");
        player.Register("snd_waterfx", "1");
        player.Register("sv_gravity", "800");
        player.Register("rcon_password", "secret");

        List<string> playerToLegacyCallbacks = new();
        using LegacyCvarSync sync = new(player, legacy, name => playerToLegacyCallbacks.Add(name));

        // Player -> Legacy (normal, identity, audio DSP).
        player.Set("_cl_name", "^1Alice");
        Assert.Equal("^1Alice", legacy.GetString("_cl_name"));
        Assert.Equal("^1Alice", legacy.GetString("name")); // virtual alias stays in sync
        player.Set("snd_soundradius", "2400");
        Assert.Equal("2400", legacy.GetString("snd_soundradius"));
        player.Set("snd_waterfx", "0");
        Assert.Equal("0", legacy.GetString("snd_waterfx"));

        // Private / server cvars never cross in either direction.
        player.Set("sv_gravity", "200");
        player.Set("rcon_password", "leaked");
        Assert.Equal("800", legacy.GetString("sv_gravity"));
        Assert.Equal("", legacy.GetString("rcon_password"));

        int callbacksBeforeReverse = playerToLegacyCallbacks.Count;

        // Legacy -> Player (including via virtual alias "name" and "showfps").
        legacy.Set("name", "Bob In Legacy");
        Assert.Equal("Bob In Legacy", player.GetString("_cl_name"));
        legacy.Set("showfps", "1");
        Assert.Equal("1", player.GetString("cl_showfps"));
        legacy.Set("fov", "115");
        Assert.Equal("115", player.GetString("fov"));
        legacy.Set("snd_soundradius", "1800");
        Assert.Equal("1800", player.GetString("snd_soundradius"));
        legacy.Set("sv_gravity", "100");
        Assert.Equal("200", player.GetString("sv_gravity")); // never overwritten by legacy server cvar

        // Legacy -> Player must NOT re-trigger Player -> Legacy callback (no feedback loop).
        Assert.Equal(callbacksBeforeReverse, playerToLegacyCallbacks.Count);
    }

    [Fact]
    public void SharedLegacyConsole_SyncsLiveBothWays_AndEndSessionAfterDisposeDoesNotOverwritePlayer()
    {
        string root = Path.Combine(Path.GetTempPath(), "va-sync-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "default.cfg"), "seta cl_gunalign 3\n");
            using VirtualFileSystem vfs = new();
            Assert.True(vfs.Mount(root));
            LegacyConsole shared = new(vfs, null);
            Assert.True(shared.LoadConfig());

            CvarService player = new();
            player.Register("_cl_name", "StartName");
            player.Register("cl_gunalign", "3");
            player.Register("fov", "100");

            shared.BeginSession();
            LegacyCvarSync sync = new(player, shared.Cvars);

            // Live edit in Vortex Settings/Profile menu reaches shared LegacyMenu console.
            player.Set("_cl_name", "VortexRenamed");
            Assert.Equal("VortexRenamed", shared.Cvars.GetString("_cl_name"));
            Assert.Equal("VortexRenamed", shared.Cvars.GetString("name"));

            // Live edit in LegacyMenu / legacy console reaches Vortex Settings/Profile menu.
            shared.ExecuteNow("name \"Legacy Menu Name\"; cl_gunalign 4");
            Assert.Equal("Legacy Menu Name", player.GetString("_cl_name"));
            Assert.Equal("4", player.GetString("cl_gunalign"));

            // Server-touched cvar restored on EndSession after sync.Dispose() leaves player untouched.
            shared.EnterSession();
            shared.ExecuteNow("fov 125");
            shared.LeaveSession();
            Assert.Equal("125", player.GetString("fov"));

            sync.Dispose();
            shared.EndSession();
            Assert.Equal("125", player.GetString("fov"));
            Assert.Equal("Legacy Menu Name", player.GetString("_cl_name"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LegacyConsole_MultiWordName_AndColorMinusOnePreserveExistingNibbles()
    {
        string root = Path.Combine(Path.GetTempPath(), "va-color-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "default.cfg"), "");
            using VirtualFileSystem vfs = new();
            Assert.True(vfs.Mount(root));
            LegacyConsole console = new(vfs, null);
            Assert.True(console.LoadConfig());

            // Multi-word name preserves all words.
            console.ExecuteNow("name Cool Space Name");
            Assert.Equal("Cool Space Name", console.Cvars.GetString("_cl_name"));
            Assert.Equal("Cool Space Name", console.Cvars.GetString("name"));

            // color 4 13 sets top=4, bottom=13 (4*16 + 13 = 77).
            console.ExecuteNow("color 4 13");
            Assert.Equal("77", console.Cvars.GetString("_cl_color"));

            // color -1 -1 preserves existing 4 13 instead of turning into 255!
            console.ExecuteNow("color -1 -1");
            Assert.Equal("77", console.Cvars.GetString("_cl_color"));

            // color 2 -1 updates top only; color -1 9 updates bottom only.
            console.ExecuteNow("color 2 -1");
            Assert.Equal(((2 << 4) | 13).ToString(), console.Cvars.GetString("_cl_color"));
            console.ExecuteNow("color -1 9");
            Assert.Equal(((2 << 4) | 9).ToString(), console.Cvars.GetString("_cl_color"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CsqcConsole_SendCvar_ForwardsReplicatedCvars_Sanitizes_AndBlocksPrivate()
    {
        CvarService cvars = new();
        CsqcEngineCvars.Register(cvars);
        cvars.Register("cl_weaponpriority", "vortex mortar");
        cvars.Register("cl_autoswitch", "1");
        cvars.Register("cl_gunalign", "3");
        cvars.Register("cl_noantilag", "0");
        cvars.Register("cl_physics", "xonotic");
        cvars.Register("cl_allow_uid2name", "-1");
        cvars.Register("cl_allow_uidtracking", "1");
        cvars.Set("rcon_password", "topsecret");
        cvars.Set("crypto_aeslevel", "2");
        cvars.Set("sv_gravity", "800");
        cvars.Set("sessionid", "abc123");

        using VirtualFileSystem vfs = new();
        LegacyQcHost services = new(cvars, vfs);
        ConfigInterpreter interpreter = new(cvars, _ => null);
        List<string> sent = new();
        CsqcConsole console = new(interpreter, services) { SendToServer = sent.Add };

        // Undecided cl_allow_uid2name (-1) remains unsent; private/server cvars remain blocked.
        console.AddText("sendcvar cl_allow_uid2name; sendcvar rcon_password; sendcvar crypto_aeslevel; sendcvar sv_gravity; sendcvar sessionid\n");
        console.Execute();
        Assert.Empty(sent);

        // Valid replicated gameplay cvars are forwarded cleanly.
        console.AddText("sendcvar cl_weaponpriority; sendcvar cl_autoswitch; sendcvar cl_gunalign; sendcvar cl_noantilag; sendcvar cl_physics; sendcvar cl_movement_track_canjump; sendcvar cl_allow_uidtracking\n");
        console.Execute();
        Assert.Equal(new[]
        {
            "sentcvar cl_weaponpriority \"vortex mortar\"",
            "sentcvar cl_autoswitch \"1\"",
            "sentcvar cl_gunalign \"3\"",
            "sentcvar cl_noantilag \"0\"",
            "sentcvar cl_physics \"xonotic\"",
            "sentcvar cl_movement_track_canjump \"1\"",
            "sentcvar cl_allow_uidtracking \"1\"",
        }, sent);

        // Quotes and newlines in values are stripped before sending on the wire.
        sent.Clear();
        cvars.Set("cl_weaponpriority", "vortex\"\nquit\r");
        Assert.True(console.SendCvar("cl_weaponpriority"));
        Assert.Equal(new[] { "sentcvar cl_weaponpriority \"vortexquit\"" }, sent);

        // Decided cl_allow_uid2name ("1") is sent.
        sent.Clear();
        cvars.Set("cl_allow_uid2name", "1");
        Assert.True(console.SendCvar("cl_allow_uid2name"));
        Assert.Equal(new[] { "sentcvar cl_allow_uid2name \"1\"" }, sent);
    }

    [Fact]
    public void Session_ForwardsLiveUserinfoAndReplicatedCvarsOverTheWire_WithoutReconnecting()
    {
        string root = Path.Combine(Path.GetTempPath(), "va-userinfo-wire-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "placeholder.txt"), "x");
            using VirtualFileSystem vfs = new();
            Assert.True(vfs.Mount(root));

            CvarService legacyCvars = new();
            CsqcEngineCvars.Register(legacyCvars);
            legacyCvars.Register("cl_gunalign", "3");
            legacyCvars.Register("cl_autoswitch", "1");
            legacyCvars.Register("cl_weaponpriority", "vortex mortar");
            using IDisposable virtuals = LegacyConsole.BindVirtualCvars(legacyCvars);

            CvarService playerCvars = new();
            playerCvars.Register("_cl_name", "InitialPlayer");
            playerCvars.Register("_cl_color", "0");
            playerCvars.Register("_cl_playermodel", "models/player/erebus.iqm");
            playerCvars.Register("_cl_playerskin", "0");
            playerCvars.Register("_cl_rate", "262144");
            playerCvars.Register("cl_gunalign", "3");
            playerCvars.Register("cl_autoswitch", "1");
            playerCvars.Register("cl_weaponpriority", "vortex mortar");

            legacyCvars.Set("_cl_name", "InitialPlayer");
            legacyCvars.Set("_cl_playermodel", "models/player/erebus.iqm");
            legacyCvars.Set("_cl_playerskin", "0");
            legacyCvars.Set("_cl_rate", "262144");

            ConfigInterpreter interpreter = new(legacyCvars, _ => null);
            LegacyQcHost services = new(legacyCvars, vfs);
            LegacyClientOptions options = new();
            options.Client.NetFps = 1000;
            options.Client.Signon.Name = "InitialPlayer";
            options.Client.Signon.TopColor = 0;
            options.Client.Signon.BottomColor = 0;
            options.Client.Signon.PlayerModel = "models/player/erebus.iqm";
            options.Client.Signon.PlayerSkin = "0";
            options.Client.Signon.Rate = 262144;

            using LegacyClientSession session = new(services, interpreter, new HeadlessLegacyPresentation(vfs), options);
            using LegacyCvarSync sync = new(playerCvars, legacyCvars, changed =>
            {
                if (session.Client.State == DpClientState.Connected && session.Client.Signon.Stage >= 1)
                {
                    string canonical = LegacyCvarSync.CanonicalName(changed);
                    if (LegacyPlayerCvars.IsReplicatedGameplayCvar(canonical))
                        session.Console.SendCvar(canonical);
                }
            });

            DpNetChannel server = new(0);
            List<byte[]> toClient = new();
            List<string> receivedCommands = new();
            double now = 0;

            void PumpClient(IReadOnlyList<byte[]> sent)
            {
                foreach (byte[] d in sent)
                {
                    if (d.Length >= 4 && d[0] == 0xFF && d[1] == 0xFF && d[2] == 0xFF && d[3] == 0xFF)
                    {
                        string text = Encoding.ASCII.GetString(d, 4, d.Length - 4);
                        if (text == "getchallenge") toClient.Add(Oob("challenge u1"));
                        else if (text.StartsWith("connect\\", StringComparison.Ordinal))
                        {
                            server = new DpNetChannel(now);
                            toClient.Add(Oob("accept"));
                        }
                        continue;
                    }
                    if (server.Receive(d, now, toClient, out byte[]? msg) != DpChannelReceive.Message || msg is null)
                        continue;
                    DpMessageReader r = new(msg);
                    while (r.Position < r.Length && !r.BadRead)
                    {
                        int clc = r.ReadByte();
                        if (clc == 4) receivedCommands.Add(r.ReadString());
                        else if (clc == 3) r.ReadSpan(55);
                        else if (clc == 50) r.ReadLong();
                        else if (clc == 51) { r.ReadLong(); r.ReadUShort(); }
                        else if (clc != 1) break;
                    }
                }
            }

            void Step(double dt)
            {
                now += dt;
                session.BeginFrame(now);
                byte[][] batch = toClient.ToArray();
                toClient.Clear();
                foreach (byte[] d in batch) session.Receive(d, now);
                PumpClient(session.Frame(now, default));
                server.Transmit(default, now, toClient);
            }

            void SendReliable(Action<DpMessageWriter> build)
            {
                build(server.Reliable);
                server.Transmit(default, now, toClient);
                for (int i = 0; i < 15; i++) Step(0.01);
            }

            // Connect and finish signon stage 1..3.
            session.Connect(now);
            for (int i = 0; i < 20 && session.Client.State != DpClientState.Connected; i++) Step(0.01);
            Assert.Equal(DpClientState.Connected, session.Client.State);
            SendReliable(w =>
            {
                w.WriteByte((int)Svc.StuffText); w.WriteString("csqc_progcrc -1\n");
                DpServerMessageParserTests.WriteServerInfo(w, maxClients: 8);
                w.WriteByte((int)Svc.SignonNum); w.WriteByte(1);
            });
            SendReliable(w => { w.WriteByte((int)Svc.SignonNum); w.WriteByte(2); });
            SendReliable(w => { w.WriteByte((int)Svc.SignonNum); w.WriteByte(3); });
            Assert.Contains("name \"InitialPlayer\"", receivedCommands);

            // Clear signon commands; now edit settings LIVE in Vortex's Profile/Settings menu!
            receivedCommands.Clear();

            playerCvars.Set("_cl_name", "^2LiveRenamed");
            playerCvars.Set("_cl_color", ((4 << 4) | 13).ToString());
            playerCvars.Set("_cl_playermodel", "models/player/nyx.iqm");
            playerCvars.Set("_cl_playerskin", "2");
            playerCvars.Set("_cl_rate", "524288");
            playerCvars.Set("cl_gunalign", "4");
            playerCvars.Set("cl_weaponpriority", "electro vortex");

            for (int i = 0; i < 15; i++) Step(0.01);

            Assert.Single(receivedCommands, c => c == "name \"^2LiveRenamed\"");
            Assert.Contains("color 4 13", receivedCommands);
            Assert.Contains("playermodel models/player/nyx.iqm", receivedCommands);
            Assert.Contains("playerskin 2", receivedCommands);
            Assert.Contains("rate 524288", receivedCommands);
            Assert.Contains("sentcvar cl_gunalign \"4\"", receivedCommands);
            Assert.Contains("sentcvar cl_weaponpriority \"electro vortex\"", receivedCommands);

            // Reverse direction: renaming inside legacy console sends on the wire AND syncs back to playerCvars!
            receivedCommands.Clear();
            legacyCvars.Set("name", "Console Rename");
            for (int i = 0; i < 15; i++) Step(0.01);

            Assert.Equal("Console Rename", playerCvars.GetString("_cl_name"));
            Assert.Single(receivedCommands, c => c == "name \"Console Rename\"");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        static byte[] Oob(string text)
        {
            byte[] t = Encoding.ASCII.GetBytes(text);
            byte[] p = new byte[4 + t.Length];
            p[0] = p[1] = p[2] = p[3] = 0xFF;
            t.CopyTo(p, 4);
            return p;
        }
    }
}
