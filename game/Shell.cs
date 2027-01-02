using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Console;
using VortexArena.Game.Menu;
using VortexArena.Server;

namespace VortexArena.Game;

/// <summary>
/// The application shell — the C# successor to the engine's menu/client lifecycle (DP <c>menu_restart</c> +
/// the <c>CL_</c> connect/disconnect flow). It owns the single front-end <see cref="MenuRoot"/> and the live
/// match (<see cref="VortexArena.Game.Net.NetGame"/> — a listen server or a remote client), and switches
/// between them: boot into the main menu, start a match from the Create/Singleplayer screens, drop the in-game
/// menu on Escape (Xonotic's behavior), and tear the match down on Disconnect. It also performs the one-time
/// client bootstrap (<see cref="MenuState.Boot"/>),
/// applies the saved settings to the engine, and wires the <see cref="MenuCommand"/> host hooks + the menu's
/// StartGame/Connect callbacks to real actions.
///
/// Pause model (#19 auto-pause): <see cref="SyncAutoPause"/> sets <c>GetTree().Paused</c> for a SOLO local game
/// while the pause menu / console is open or the window is unfocused. The shell and its menu layer are
/// <see cref="Node.ProcessModeEnum.Always"/> so they keep running (Escape, the menu UI, the pause release).
/// NOTE: <see cref="VortexArena.Game.Net.NetGame"/> is ALSO deliberately Always — pausing its subtree would
/// starve the ENet pump and time the link out — so the tree pause does NOT stop its _Process; instead NetGame
/// freezes the authoritative sim itself by driving the server tick with dt=0 while <c>GetTree().Paused</c>
/// (transport keeps pumping, zero fixed ticks run). The ModelViewer (no netcode) is plain Pausable.
/// </summary>
public partial class Shell : Node
{
    private WelcomeDialogData _welcome;

    /// <summary>The game data dir to mount (forwarded to <see cref="MenuState.Boot"/> + each match).</summary>
    [Export] public string DataPath { get; set; } = "res://data";

    /// <summary>If set at boot, skip the menu and start straight into this map (CI/dev; the smoke test uses it).</summary>
    public string? BootMap { get; set; }

    /// <summary>If set at boot (CLI <c>--model &lt;name&gt;</c>), skip the menu and open the no-net player-model
    /// viewer on that hero model (windowed visual-QA capture; <c>tools/visual-qa.sh</c> drives the sweep).</summary>
    public string? BootModel { get; set; }
    /// <summary><c>--anim-lab &lt;routine&gt;</c>: run <see cref="BootModel"/> through a scripted movement routine.</summary>
    public string? BootAnimLab { get; set; }
    public string? AnimLabCsv { get; set; }

    /// <summary>CLI <c>--check-models</c>: build every shipped .md3, report any that draw nothing, and exit.</summary>
    public bool CheckModels { get; set; }

    /// <summary>If set at boot (CLI <c>--menu-stage [shot]</c>), open the prototype menu battle scene on that shot.</summary>
    public string? BootMenuStage { get; set; }
    public string? MenuStageCaptureDir { get; set; }
    public string? MenuStageDefFile { get; set; }

    /// <summary>CLI <c>--capture-map-media</c>: take a map's pictures and quit.</summary>
    public MapMediaCapturer? BootMapMedia { get; set; }

    /// <summary>The gametype short code to boot <see cref="BootMap"/> with (drives the per-gametype map-entity
    /// filter — which conditional walls appear). Defaults to Deathmatch.</summary>
    public string BootGametype { get; set; } = "dm";

    /// <summary>If set at boot, open this menu sub-screen for visual capture (dev/CI screenshot of one dialog).</summary>
    public string? DebugScreen { get; set; }

    /// <summary>If set at boot (CLI <c>--connect &lt;addr&gt;</c>), skip the menu and join this server.</summary>
    public string? ConnectAddress { get; set; }

    /// <summary>If set at boot (CLI <c>--legacy-connect &lt;addr&gt;</c>), skip the menu and join this stock
    /// Xonotic server in legacy compatibility mode (<see cref="ConnectToLegacyServer"/>).</summary>
    public string? LegacyConnectAddress { get; set; }

    /// <summary>If true at boot (CLI <c>--legacy-menu</c>), start Xonotic's own menu program in place of the
    /// native front end (<see cref="StartLegacyMenu"/>). Needs the same Xonotic game data as a legacy join.</summary>
    public bool BootLegacyMenu { get; set; }

    /// <summary>If set at boot (CLI <c>--legacy-map &lt;map&gt;</c>), skip the menu and start a LOCAL Xonotic game
    /// on that map: Xonotic's own server program in this process, joined by its own client program
    /// (<see cref="StartLegacyLocalGame"/>). <see cref="BootLegacyGametype"/> (<c>--legacy-gametype</c>) and
    /// <see cref="BootLegacyBots"/> (<c>--legacy-bots</c>) are optional.</summary>
    public string? BootLegacyMap { get; set; }
    /// <summary>If set at boot (CLI <c>--legacy-demo &lt;file&gt;</c>), skip the menu and play this DarkPlaces
    /// recording in legacy compatibility mode (DarkPlaces' <c>playdemo</c>): no server and no socket.</summary>
    public string? BootLegacyDemo { get; set; }
    public string? BootLegacyGametype { get; set; }
    public int? BootLegacyBots { get; set; }

    /// <summary>If true at boot (CLI <c>--host [map]</c>), skip the menu and start a listen server on
    /// <see cref="BootMap"/> (a flat floor when empty) then self-connect a networked client.</summary>
    public bool BootHost { get; set; }

    /// <summary>Bot count for the <c>--host</c> listen server (CLI <c>--bots N</c>); 0 = no bots.</summary>
    public int BootBots { get; set; }

    /// <summary>Server slot count for this boot (CLI <c>--maxplayers N</c>, DP's <c>-dedicated N</c>/<c>-listen N</c>);
    /// 0 = unset, keep whatever the config tree chose. Applied in <see cref="_Ready"/> AFTER the cfg load rather
    /// than at parse time: DP lets <c>xonotic-server.cfg</c>'s own <c>maxplayers</c> win over its CLI flag, which
    /// would make this flag inert here, so it follows the port's <c>--cvar</c> convention (CLI is the last word)
    /// instead. Deliberate divergence — see docs/RUNNING.md.</summary>
    public int BootMaxPlayers { get; set; }

    /// <summary>[T63] <c>--playdemo &lt;path&gt;</c>: boot straight into a demo replay (a ReplayMode listen server +
    /// free-fly observer), bypassing the menu. Path is a <c>.xgd</c> (OS path, or <c>user://[demos/]</c> relative).</summary>
    public string? PlayDemoPath { get; set; }

#if VA_BOTPLAYER
    /// <summary>Bot-player harness (CLI <c>--bot-player</c>): drive the LOCAL player from a bot brain so an
    /// unattended run exercises the real player pipeline. Compile-gated — see Directory.Build.props.</summary>
    public bool BootBotPlayer { get; set; }

    /// <summary>Skill for the bot-player brain (CLI <c>--bot-player &lt;skill&gt;</c>); default mid-range.</summary>
    public float BootBotPlayerSkill { get; set; } = 5f;
#endif

    /// <summary>UDP port every listen server this process hosts binds (CLI <c>--port N</c>, DP <c>-port</c>).
    /// Defaults to the stock game port; override it so scripted/agent runs don't collide with a live instance
    /// already holding 26000 (a second host on a busy port otherwise self-connects to the WRONG server).</summary>
    public int BootPort { get; set; } = VortexArena.Game.Net.NetGame.DefaultPort;

    /// <summary>True when the port was pinned by the user (CLI <c>--port N</c>). A pinned port is honoured
    /// exactly — hosting FAILS loudly if it is taken. An unpinned (default) port auto-increments through
    /// <see cref="HostPortScanLimit"/> instead, so a stray binder on 26000 (another live instance, a DarkPlaces
    /// client — both default there) can't silently swallow the listen server's self-connect.</summary>
    public bool BootPortExplicit { get; set; }

    /// <summary>Top of the auto-increment scan range for an unpinned host port (inclusive).</summary>
    private const int HostPortScanLimit = 26100;

    /// <summary>Boot-failure exit code for "UDP port in use", as documented in docs/RUNNING.md under DS-4.
    /// A supervisor (systemd <c>Restart=on-failure</c>, the launcher's RestartPolicy.OnFailure) reads this to
    /// tell "the port is taken, retrying will not help until something frees it" from a crash worth
    /// restarting.</summary>
    private const int HostPortInUseExit = 2;

    /// <summary>True when nothing interactive is in front of this process: a dedicated server, or any headless
    /// run (CI smokes, scripted captures, an agent driving the game).
    ///
    /// <para>The distinction that matters is "can a human read and dismiss a modal", not "is this a server" —
    /// <c>--headless --host</c> is a listen server with no display, and a dialog is exactly as useless there as
    /// on a dedicated box. Anything that would block waiting for a click has to take a different branch on
    /// this side of the check.</para></summary>
    private static bool IsUnattended =>
        VortexArena.Game.Net.NetGame.DedicatedRequested || DisplayServer.GetName() == "headless";

    private CanvasLayer _menuLayer = null!;
    private MenuRoot _menu = null!;
    private ModelViewer? _viewer;
    private Menu.Stage.MenuStage? _menuStage;
    private VortexArena.Game.Net.NetGame? _netGame;
    // A session on a stock Xonotic server (legacy compatibility mode): the sibling of _netGame. At most one
    // of the two exists at a time; TeardownGame clears both.
    private VortexArena.Game.Legacy.LegacyGame? _legacyGame;
    // Last connected remote server (Native or Legacy), for DP `reconnect`.
    private string? _lastConnectAddress;
    private bool _lastConnectWasLegacy;
    // Xonotic's own menu program (menu.dat), when --legacy-menu or the legacy_menu command started it. While
    // it exists the native menu stays hidden, a legacy session runs on ITS console, and Escape is its key.
    private VortexArena.Game.Legacy.LegacyMenu? _legacyMenu;
    private ConsoleOverlay _console = null!;
    private bool _paused;                    // the in-game (pause) menu is open
    private bool _windowFocused = true;      // OS window focus, tracked from _Notification (drives auto-pause)
    private CanvasLayer? _loadingLayer;
    private LoadingScreen? _loadingScreen;
    private Game.Hud.ChatPrompt _chatPrompt = null!;   // [#46] the messagemode chat input line
    private Client.ScreenshotService? _screenshots;

    /// <summary>[#46] <c>messagemode</c>/<c>messagemode2</c>: open the chat prompt (in a match only — at the
    /// menu there is nobody to talk to; print the standard hint instead, like other match-only commands).</summary>
    private void OpenChatPrompt(bool team)
    {
        if (!MatchRunning || ConsoleState.IsOpen)
        {
            if (!MatchRunning)
                VortexArena.Common.Diagnostics.Log.Help("messagemode: not connected — start a match first.");
            return;
        }
        _chatPrompt.Open(team);
    }

    /// <summary>
    /// DP <c>commandmode</c> (the <c>/</c> prompt): open the same input line, but the typed text is submitted as
    /// a raw COMMAND rather than chat, optionally prefilled. Base's interactive scoreboard uses it for Ctrl+T
    /// (<c>commandmode tell "&lt;player&gt;^7"</c>) so the player only has to type the message.
    /// </summary>
    private void OpenCommandPrompt(string prefill)
    {
        if (!MatchRunning || ConsoleState.IsOpen)
        {
            if (!MatchRunning)
                VortexArena.Common.Diagnostics.Log.Help("commandmode: not connected — start a match first.");
            return;
        }
        _chatPrompt.Open(team: false, commandMode: true, prefill: prefill ?? "");
    }

    /// <summary>Apply any <c>--cvar NAME VALUE</c> command-line overrides into the shared store (repeatable; each
    /// <c>--cvar</c> token consumes the next two args). For test/automation/A-B runs that need to pin a cvar at
    /// boot — e.g. <c>vid_vsync</c> / <c>cl_frameprofiler</c> — without touching a config file.</summary>
    private static readonly Dictionary<string, string> CommandLineCvars = new(StringComparer.Ordinal);

    private static void ApplyCvarOverrides()
    {
        string[] args = OS.GetCmdlineArgs();
        for (int i = 0; i + 2 < args.Length; i++)
        {
            if (args[i] != "--cvar")
                continue;
            CommandLineCvars[args[i + 1]] = args[i + 2];
            MenuState.Cvars.Set(args[i + 1], args[i + 2]);
            VortexArena.Common.Diagnostics.Log.Info($"[shell] --cvar {args[i + 1]} = \"{args[i + 2]}\"");
            i += 2;
        }
    }

    /// <summary>
    /// DP's <c>+command</c> command line (<c>COM_AddCommandLine</c> / <c>Host_AddConfigText</c>): every argument
    /// beginning <c>+</c> is a console command, taking the arguments after it up to the next <c>+</c>/<c>--</c>
    /// flag — <c>vortex +toggleconsole</c>, <c>+exec mytest.cfg</c>, <c>+connect 10.0.0.4</c>. This is how a
    /// Xonotic player scripts a launch, and the port had no equivalent.
    ///
    /// <para>Run LAST in the boot sequence — after the config tree, the user config, the <c>--cvar</c> pins and
    /// the console's own command registrations — so a <c>+</c> command sees the fully-built console and is the
    /// final word, exactly as it is in DP. Deferred by one frame so a command that changes scenes
    /// (<c>+map</c>, <c>+connect</c>) does not re-enter the tree from inside <c>_Ready</c>.</para>
    /// </summary>
    private void RunBootCommands()
    {
        string[] args = OS.GetCmdlineArgs();
        var lines = new List<(string Line, string? Cvar)>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Length < 2 || args[i][0] != '+')
                continue;
            var parts = new List<string> { args[i][1..] };
            // Everything up to the next +command or --flag belongs to this command.
            while (i + 1 < args.Length && args[i + 1].Length > 0
                   && args[i + 1][0] != '+' && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                parts.Add(args[++i]);
            string? cvar = parts.Count >= 3 && parts[0] is "set" or "seta" ? parts[1]
                : parts.Count >= 2 && IsPinnedMapCvar(parts[0]) ? parts[0] : null;
            lines.Add((string.Join(' ', parts), cvar));
        }
        if (lines.Count == 0)
            return;

        Callable.From(() =>
        {
            foreach (var (line, cvar) in lines)
            {
                VortexArena.Common.Diagnostics.Log.Info($"[shell] +{line}");
                try
                {
                    MenuState.Interp?.ExecuteLine(line);
                    if (cvar is not null && IsPinnedMapCvar(cvar))
                        CommandLineCvars[cvar] = MenuState.Cvars.GetString(cvar);
                }
                catch (Exception ex)
                {
                    VortexArena.Common.Diagnostics.Log.Severe($"[shell] +{line} failed: {ex.Message}");
                }
            }
        }).CallDeferred();
    }

    /// <summary>DS-5: exec the operator's server.cfg on a server-host boot only (a pure client / model viewer never
    /// runs it). `--serverconfig &lt;name&gt;` overrides the filename (DP <c>-serverconfig</c>). The exec itself is a
    /// no-op when the file is absent, so this gate is really just "don't even look for it on a non-host boot".</summary>
    private void MaybeExecServerConfig()
    {
        bool hosting = BootHost || !string.IsNullOrWhiteSpace(BootMap);
        if (!hosting)
            return;
        string[] args = OS.GetCmdlineArgs();
        int sc = System.Array.IndexOf(args, "--serverconfig");
        string fileName = (sc >= 0 && sc + 1 < args.Length && !args[sc + 1].StartsWith("--"))
            ? args[sc + 1]
            : "server.cfg";
        VortexArena.Engine.Console.ConsoleCommands.RegisterMaplistCommand(
            MenuState.Interp!, MenuState.Cvars, text => GD.Print(text),
            map => VortexArena.Formats.Vmap.VmapMapSource.MapExists(map, MenuState.Vfs, Vmap.VmapService.FindPackage),
            map => MapInfoCache.Supports(MapInfoCache.Get(map),
                GameTypes.ByName(BootGametype)?.NetName ?? "dm", MenuState.Cvars),
            Random.Shared, // capture-audit: the maplist console command shuffles the server rotation; never drawn
            () => MapList.OfflineMaplistReply(MenuState.Cvars));
        MenuState.ExecServerConfig(fileName);
    }

    public override void _Ready()
    {
        // The shell (and, by inheritance, the menu layer) keeps processing while the tree is paused, so Escape
        // still toggles the in-game menu and the menu UI stays interactive over the frozen match.
        ProcessMode = ProcessModeEnum.Always;

        // --- one-time client bootstrap: mount assets, load the cvar config tree + user prefs, publish Api ---
        MenuState.Boot(DataPath);
        Game.Legacy.LegacyData.DefaultDataDir = DataPaths.Resolve(DataPath);
        // DS-5: on a server-host boot (--host / --map / --dedicated), exec the operator's server.cfg AFTER the
        // stock tree + config.cfg, and BEFORE the --cvar pins below (so a CLI
        // override is still the last word). Absent by default (the install ships only server.cfg.example), so a
        // pure client / capture / smoke run that hasn't opted in is unaffected. `--serverconfig <name>` picks a
        // different file (DP -serverconfig).
        MaybeExecServerConfig();
        // `--maxplayers N`: last word on the server's slot count, applied after the stock tree + server.cfg have
        // both had their say (either may carry a `maxplayers` line) and before any server starts and adopts it.
        if (BootMaxPlayers > 0)
            VortexArena.Common.Config.ServerSlots.Set(BootMaxPlayers);
        // --cvar NAME VALUE (repeatable): pin a cvar at boot AFTER the config tree loads and BEFORE ApplyAll, so a
        // test/automation/A-B run can force e.g. `--cvar vid_vsync 2 --cvar cl_frameprofiler 2` without editing a
        // config. Overrides the loaded config.cfg value (last writer wins), exactly like a console `set` would.
        ApplyCvarOverrides();
        ApplyJoinAccessFlags(); // [T80] --password / --spectate (Shell.Relay.cs)
        ClientSettings.ApplyAll();
        // The colour arithmetic of the 3D picture (r_darkplaces_colour): fixed here, once the cvar store holds
        // the configuration and the --cvar pins and before anything of a level is loaded.
        Game.Client.NativeColour.ApplyAtBoot(MenuState.SharedAssets?.Assets);

        // The scene behind the menu loads on another thread from here on, while everything below starts.
        Menu.Stage.MenuStageHost.Attach(this);
        Menu.Stage.MenuStageHost.PrepareEarly(BootsIntoMenu);

        WireCommandHooks();

        // Let the 2D overlays resolve content textures from the SHARED (session-lifetime) asset loader. NetGame
        // used to be the only place that wired this, so anything drawn outside a match — the console's
        // gfx/conback background above all — had no way to load its art and silently fell back. NetGame still
        // re-points it at its own loader when a match starts; same content tree, so the swap is invisible.
        if (MenuState.SharedAssets is { } bootAssets)
            Game.Hud.TextureCache.VfsResolver ??= bootAssets.LoadTexture;

        // --- the engine screen overlay (DP SCR_DrawScreen's own readouts, chiefly `showfps`). Created HERE, once
        //     for the session, rather than inside the match HUD: DP never drew showfps from the QC HUD, so in
        //     Xonotic it is on screen at the menu and on the loading screen too. Hosting it in NetGame's Hud was
        //     why the port's showfps only worked inside a live match. ---
        AddChild(new Game.Hud.EngineOverlay { Name = "EngineOverlay" });

        // --- in-game developer console (backtick), on its own high CanvasLayer above the menu/HUD. Shares the
        //     boot command interpreter (MenuState.Interp) so typed lines interpret exactly like a .cfg, routes
        //     gameplay commands to the live world (in-process listen server) or the remote server, and recaptures
        //     the mouse on close only when a match is live and not paused. Created before any boot-into-match path
        //     below so an early `--host`/`--connect` already has a console. ---
        _console = new ConsoleOverlay
        {
            Name = "Console",
            ClientEntities = () => _netGame?.ConsoleClientEntities,
            IsHosting = () => _netGame?.ServerWorld is not null || _legacyGame is { IsLocal: true, Ended: false },
            RconTargetResolver = ResolveRconTarget,
            IsPlayingLegacyDemo = () => _legacyGame?.DemoPath is { Length: > 0 },
            LiveStats = () => _netGame?.GetConsoleLiveStats() ?? _legacyGame?.GetConsoleLiveStats()
                ?? VortexArena.Engine.Console.ConsoleLiveStats.None,
            AnswerNamePrompt = allow =>
            {
                if (_menu?.Current is not DialogUid2Name prompt || !prompt.IsVisibleInTree())
                    return false;
                prompt.Answer(allow);
                return true;
            },
            LegacyDiagnostic = line =>
            {
                if (_legacyGame is not null)
                    _legacyGame.ConsoleCommand(line);
                else if (_legacyMenu is not null)
                    _legacyMenu.ConsoleCommand(line);
                else
                    return false;
                return true;
            },
        };
        AddChild(_console);
        _console.Initialize(
            MenuState.Interp!,                       // non-null after MenuState.Boot
            MenuState.Cvars,
            LocalRouteCommand,                       // gameplay cmd → in-process listen-server world (null on a pure client)
            RouteRemoteCommand,                      // pure-client fallback: DP clc_stringcmd to the remote server (or print a hint at the menu)
            () => MatchRunning && !_paused);         // recapture the mouse on close only inside a live match

        // The console outlives matches. Resolve its camera commands at invocation, including a .dem played
        // before any native game or after the last native camera host was torn down.
        void RegisterCameraCommand(string name, string help)
        {
            MenuState.Interp!.RegisterCommand(name, args =>
            {
                if (VortexArena.Net.Capture.CapturePlayheadGuard.Refuse(VideoCaptureHook.Active, name, _console.Print)) return;
                if (_legacyGame is { Ended: false, DemoTimeline: not null } legacy)
                    legacy.ForwardCameraCommand(args);
                else if (_netGame is { } game)
                    game.RunCameraCommand(name, args);
                else
                    _console.Print($"{name}: no game session");
            }, help);
        }
        RegisterCameraCommand("camera_director", "camera_director [name|list|none] — show, list or pick the camera director (sets cl_camera_director)");
        RegisterCameraCommand("camera_follow", "camera_follow [next|prev|<id>|none|free|view] — live: next or prev cycles players, none flies free. Replay also supports player IDs and switching view.");

        // --- the mod sandbox's draw layer (planning/specs/modding.md). Above the match HUD (layer 5), below
        //     the menu (10): a mod draws over the game, never over the menu or the console. Inert until a mod
        //     is loaded, which cl_allow_mods 0 (the default) prevents. ---
        // Legacy compatibility mode: the cvars that live in the player's own store (where Xonotic's game
        // data is; the status line) and the console command that joins a stock Xonotic server by address.
        Game.Legacy.LegacyData.RegisterCvars(MenuState.Cvars);
        MenuState.Interp!.RegisterCommand("legacy_connect", a =>
        {
            if (a.Count < 2) _console.Print("usage: legacy_connect <host[:port]>   (join a stock Xonotic server)");
            else ConnectToLegacyServer(a[1]);
        }, "join a stock Xonotic (DarkPlaces) server in legacy compatibility mode");
        MenuState.Interp!.RegisterCommand("legacy_menu", a =>
        {
            if (a.Count >= 2 && a[1] == "0") StopLegacyMenu(null);
            else StartLegacyMenu();
        }, "start Xonotic's own menu program (menu.dat) in place of this menu; \"legacy_menu 0\" returns to it. Needs Xonotic's menu.dat (auto-detected or via legacy_xonotic_data)");
        MenuState.Interp!.RegisterCommand("legacy_map", a =>
        {
            if (a.Count < 2 || !VortexArena.Legacy.Local.LegacyLocalCommands.IsMapName(a[1]))
                _console.Print("usage: legacy_map <map> [gametype] [bots]   (start a local Xonotic game: its own server and client programs)");
            else
                StartLegacyLocalGame(a[1], a.Count > 2 ? a[2] : null, a.Count > 3 && int.TryParse(a[3], out int bots) ? bots : null);
        }, "start a local Xonotic game (Xonotic's own server program in this process) on a map; needs Xonotic's progs.dat (auto-detected or via legacy_xonotic_data)");

        var modCanvas = new CanvasLayer { Name = "ModLayer", Layer = 6 };
        AddChild(modCanvas);
        VortexArena.Game.Client.CanvasLayerDetach.SetActive(modCanvas, false);
        var modLayer = new Game.Modding.ModLayer { Name = "Mods" };
        modLayer.SharedAssets = MenuState.SharedAssets;
        modCanvas.AddChild(modLayer);
        modLayer.Initialize(MenuState.Interp!, MenuState.Cvars, _console.Print);
        // The server's half: the sv_mod_* cvars a host sets to offer a mod. Registered here, on the shared
        // store, so a --cvar pin, server.cfg or the console can set them before a match starts; NetGame reads
        // them when it starts the listen server. All empty by default: no mod is offered.
        Game.Modding.ModServerBridge.RegisterCvars(MenuState.Cvars);

        // Keybind system: the runtime key→command table is already seeded by MenuState.Boot (above) from the
        // canonical binds-xonotic.cfg via the bind sink (BindInput.RegisterBindCommands), with the user's saved
        // `bind` lines layered on top — one source of truth shared by `bind`/gameplay input. Here we only wire
        // the runtime hook: release all held buttons whenever the console opens (DP in_releaseall).
        BindInput.Install();

        // [#46] The messagemode chat prompt (the DP engine chat input the stock ENTER/T/Y/Z binds target — Base
        // has NO QC-side chat input). Lives on its own high CanvasLayer (over the HUD, under the console) and
        // submits through the SAME dual route a console-typed `say` takes: the in-process listen world as a
        // client command, else the remote string-command channel. The commands exist even at the menu (they
        // print a hint), so a bind fired outside a match never lands in the void.
        var chatLayer = new CanvasLayer { Name = "ChatPromptLayer", Layer = 90 };
        AddChild(chatLayer);
        VortexArena.Game.Client.CanvasLayerDetach.SetActive(chatLayer, false);
        _chatPrompt = new Game.Hud.ChatPrompt { Name = "ChatPrompt" };
        _chatPrompt.AnchorProvider = vp => _netGame?.GetChatPromptAnchor(vp) ?? _legacyGame?.GetChatPromptAnchor(vp) ?? Game.Hud.ChatPanel.ComputeFallbackPromptRect(vp);
        _chatPrompt.PlayerNamesProvider = () => _netGame?.GetChatPlayerNames() ?? _legacyGame?.GetChatPlayerNames() ?? Array.Empty<string>();
        _chatPrompt.LocalNameProvider = () => _netGame?.ChatLocalName ?? _legacyGame?.ChatLocalName ?? ResolvePlayerName();
        _chatPrompt.Submit = line =>
        {
            if (LocalRouteCommand(line) is null)
                RouteRemoteCommand(line);
        };
        chatLayer.AddChild(_chatPrompt);
        MenuState.Interp!.RegisterCommand("messagemode", _ => OpenChatPrompt(team: false),
            "open the in-game global chat input prompt");
        MenuState.Interp!.RegisterCommand("messagemode2", _ => OpenChatPrompt(team: true),
            "open the in-game team chat input prompt");
        // DP commandmode [prefill…]: the raw-command variant of messagemode (see OpenCommandPrompt).
        // Use RegisterRawCommand so quotes around spaced player names (e.g. QuickMenu `commandmode tell "Al Pacino^7" `)
        // survive verbatim and a trailing space is appended like DP's Con_MsgCmdMode (`"%s "`).
        MenuState.Interp!.RegisterRawCommand("commandmode",
            raw => OpenCommandPrompt(VortexArena.Engine.Console.ChatLineEditor.FormatCommandModePrefill(raw)),
            "open the in-game single-line command prompt, optionally prefilled");
        // Direct hook for callers that must preserve exact quoting in the prefill (the scoreboard's Ctrl+T tell).
        Menu.MenuCommand.OpenCommandPrompt = OpenCommandPrompt;

        // Client weapon/impulse commands: route console-typed, `+command`, and script-driven weapon switches
        // (`weapnext`, `weapon_devastator`, `weapon_group_9`, `impulse 9`, etc.) through NetGame's impulse queue
        // so both client-side prediction and the server process them identically to key bindings.
        RegisterWeaponConsoleCommands();

        // The client-side `screenshot` command (DP CF_CLIENT, bound to F12 by binds-xonotic.cfg): a Godot node that
        // grabs the next rendered frame and writes it to user://screenshots/. Registered on the SHARED interpreter
        // so both the F12 bind (NetGame.RunBoundCommand → RunCommand → ExecuteLine) and a console-typed `screenshot`
        // reach it — and, being a registered command, it's caught client-side before the server router (never
        // forwarded, like DP). The cvar defaults were seeded above by ClientSettings.ApplyAll.
        var screenshots = new Client.ScreenshotService { Name = "ScreenshotService" };
        screenshots.MetadataProvider = () => _netGame?.GetScreenshotCommentMetadata()
            ?? new VortexArena.Engine.Console.ScreenshotCommentMetadata("", DateTime.UtcNow); // capture-audit: user screenshot comment timestamp metadata, never drawn
        _screenshots = screenshots;
        AddChild(screenshots);
        screenshots.RegisterCommand(MenuState.Interp!, MenuState.Cvars);

        // Live match context + console helpers for quiet hitch logging & profiler snapshots.
        Client.FrameProfiler.MatchContextProvider = () => _netGame?.GetHitchMatchContext() ?? default;
        MenuState.Interp!.RegisterCommand("prof_hitch_flush", _ => Client.FrameProfiler.Instance?.FlushLogsNow(),
            "flush the quiet hitch JSONL logs and session profiler files to disk immediately");
        MenuState.Interp!.RegisterCommand("prof_snapshot", _ => Client.FrameProfiler.Instance?.CaptureSnapshotNow(),
            "capture an immediate frame profiler snapshot into the session log");

        MenuState.Interp!.RegisterCommand("map_camera_save", a => MapCameraReply(_netGame?.SaveMapCamera(a)),
            "map_camera_save [label] [hero] - save this view as one of the map's cameras in your own maps/cameras/<map>.json; the same label again moves it, 'hero' makes it the preview shot");
        MenuState.Interp!.RegisterCommand("map_camera_next", a => MapCameraReply(_netGame?.NextMapCamera(a)),
            "map_camera_next [id] - while spectating nobody, go to the next of the map's cameras or to a named one");
        MenuState.Interp!.RegisterCommand("map_camera_list", _ => MapCameraReply(_netGame?.ListMapCameras()),
            "list the map's cameras");

        // Editable-map-format commands (vmap_import/_info/_list): local authoring actions, so they register
        // client-side on the shared interpreter and never route to the server. The asset system is passed so a
        // .map import can resolve real texture sizes for its texel-based texdefs.
        if (MenuState.Vfs is { } vfs)
        {
            var vmaps = new Vmap.VmapService(vfs, MenuState.SharedAssets?.Assets);
            vmaps.RegisterCommands(MenuState.Interp!);
            MenuState.Interp!.RegisterCommand("editor_import", _ =>
            {
                if (vmaps.Browsing) return;
                var game = _netGame;
                string? BlockReason() =>
                    game != _netGame || game is { ServerWorld: null } || _legacyGame is not null
                        ? "Disconnect from the current server before importing a local map."
                    : game?.HasUnsavedMapEdits == true
                        ? "Save your current map and map info before importing another map."
                    : null;
                game?.SetMapImportOpen(true);
                vmaps.Browse(this, BlockReason, () =>
                {
                    if (game is not null && IsInstanceValid(game)) game.SetMapImportOpen(false);
                }, EditorMap);
            }, "Browse for a Radiant .map file and open a new editable copy");
        }

        // `r_missingtextures [map] [-v]` — which of a map's textures will not render. Client-side and local like
        // the vmap commands: it audits this install's search path, so it never routes to the server. The no-arg
        // form needs the map the client is in, which is resolved per invocation (no match exists yet at boot).
        if (MenuState.SharedAssets is { } sharedAssets)
            Loaders.MissingTextures.RegisterCommand(
                MenuState.Interp!, sharedAssets, () => _netGame?.CurrentMap ?? string.Empty);

        // r_restart / vid_restart need the same answer: which map is the CLIENT in? Same resolver, because
        // the "mapname" cvar lives on the listen server's private store and never reaches the console's.
        VortexArena.Game.Console.ConsoleOverlay.CurrentMapResolver = () => _netGame?.CurrentMap ?? string.Empty;

        // `r_vram_census [N]` — inventory the RESIDENT texture cache by category + top offenders (perf
        // 2026-08-02: names where the ~3.4 GB actually lives; gl_texturecompression measured ~0 delta, so the
        // bulk is outside the compressible classes). Prefers the live match's cache (the resident set),
        // falling back to the shared menu instance before a match exists.
        MenuState.Interp!.RegisterCommand("r_vram_census", args =>
        {
            Loaders.AssetSystem? sys = _netGame?.LiveAssets ?? MenuState.SharedAssets?.Assets;
            if (sys is null) { Log.Info("[vram census] no asset system yet"); return; }
            int top = args.Count >= 2 && int.TryParse(args[1], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int n) && n > 0 ? n : 25;
            foreach (string line in sys.VramCensus(top).TrimEnd().Split('\n'))
                Log.Info(line);
        }, "inventory resident texture VRAM by category and top N textures: r_vram_census [N]");
        // ...and the same census, once, in every profiler session summary — so a capture's "vram NMB" monitor
        // line names its own composition without anyone having to remember the console command.
        Client.FrameProfiler.VramCensusProvider =
            () => (_netGame?.LiveAssets ?? MenuState.SharedAssets?.Assets)?.VramCensus(10) ?? "(no asset system)";

        // Editor view aids: the world-space alignment grid's cvars + its `editor_grid` / `editor_grid_size`
        // commands. Client-side and bindable; the grid node itself lives in the match scene (NetGame).
        Atmosphere.AtmosphereHost.RegisterDefaults(MenuState.Cvars);
        Vmap.EditorGrid.RegisterDefaults(MenuState.Cvars);
        Vmap.EditorGrid.RegisterCommands(MenuState.Interp!, MenuState.Cvars);
        Vmap.EditorController.RegisterDefaults(MenuState.Cvars);
        Vmap.EditorOrthoView.RegisterDefaults(MenuState.Cvars);
        Editor.Hud.EditorHudShell.RegisterDefaults(MenuState.Cvars);

        // Dev/CI: `--menu-screen nexposee:<Title>[:<Tab>]` opens that panel (and tab) inside the nexposee on boot (vs the plain
        // `--menu-screen settings` which pushes a framed dialog). Consumed by MainMenu; clear it so the
        // OpenDebugScreen path below doesn't also try to push an unknown screen.
        if (DebugScreen is { } ds && ds.StartsWith("nexposee:"))
        {
            MainMenu.AutoOpen = ds["nexposee:".Length..];
            DebugScreen = null;
        }
        // `--menu-screen vortex:<tab>[/<page>]` opens the Vortex menu on that page ("vortex:settings/audio").
        if (DebugScreen is { } vs && vs.StartsWith("vortex:"))
        {
            Menu.Vortex.VortexMenu.OpenAt = vs["vortex:".Length..];
            DebugScreen = null;
            BootQuietMenu = true;
        }

        // --- the front-end menu, on a CanvasLayer above any 3D match ---
        _menuLayer = new CanvasLayer { Name = "MenuLayer", Layer = 10 };
        AddChild(_menuLayer);
        _menu = new MenuRoot { Enabled = !VortexArena.Game.Net.NetGame.DedicatedRequested };
        _menu.ResumeRequested += Resume;
        if (!s_isHeadless && _menu.Enabled)
            AddChild(new Menu.Vortex.VxMusic(() => _menu.IsOpen && !MatchRunning && _legacyMenu is null
                && (_windowFocused || MenuState.Cvars.GetFloat("snd_mutewhenidle") == 0f)));
        _menu.DisconnectRequested += ReturnToMainMenu;
        _menu.VisibilityChanged += () =>
        {
            // The layer stays live (drawing, processing) for as long as the menu is drawn, a fade-out included;
            // _menuVisible is the logical open state that hands the cursor and input back to the game.
            _menuVisible = _menu.IsOpen;
            bool drawn = _menu.Visible;
            if (GodotObject.IsInstanceValid(_menuLayer))
            {
                VortexArena.Game.Client.CanvasLayerDetach.SetActive(_menuLayer, drawn);
                _menuLayer.ProcessMode = drawn ? ProcessModeEnum.Inherit : ProcessModeEnum.Disabled;
            }
        };
        _menuLayer.AddChild(_menu); // MenuRoot._Ready shows the main menu
        // Last, whatever is added later: it must see an event before the menu, the console and the match do.
        if (!s_isHeadless)
            AddChild(new PadInput { Name = "Gamepad" }, false, InternalMode.Back);
        _menuVisible = _menu.IsOpen;

        MouseCapture.SetWantCapture(false); // at the menu the cursor is free

        // Optional: boot straight into a match (smoke test / dev), bypassing the menu.
#if VA_BOTPLAYER
        // Bot-player harness: latch the request before any match starts, so NetGame binds the brain as soon
        // as the local player exists. Compile-gated — see Directory.Build.props.
        VortexArena.Game.Net.BotPlayerMode.Requested = BootBotPlayer;
        VortexArena.Game.Net.BotPlayerMode.Skill = BootBotPlayerSkill;
        if (BootBotPlayer)
            GD.Print("[bot-player] --bot-player: the local player will be driven by a bot brain.");
#endif

        if (BootRelay)
            StartRelay();                                   // [T80] --relay: wait for a match server, host its viewers
        else if (!string.IsNullOrWhiteSpace(PlayDemoPath))
            StartReplay(PlayDemoPath!);                     // --playdemo <path>: demo replay (ReplayMode + free-fly)
        else if (!string.IsNullOrWhiteSpace(ConnectAddress))
            ConnectToServer(ConnectAddress!);               // --connect <addr>: join a real server
        else if (!string.IsNullOrWhiteSpace(LegacyConnectAddress))
        {
            if (BootLegacyMenu) StartLegacyMenu();          // --legacy-menu too: the join runs on the Xonotic menu's console
            ConnectToLegacyServer(LegacyConnectAddress!);   // --legacy-connect <addr>: join a stock Xonotic server
        }
        else if (!string.IsNullOrWhiteSpace(BootLegacyDemo))
            StartLegacySession("demo " + BootLegacyDemo, null, BootLegacyDemo);   // --legacy-demo <file>: DarkPlaces' playdemo
        else if (!string.IsNullOrWhiteSpace(BootLegacyMap))
        {
            if (BootLegacyMenu) StartLegacyMenu();          // --legacy-menu too: the game runs on the Xonotic menu's console
            StartLegacyLocalGame(BootLegacyMap!, BootLegacyGametype, BootLegacyBots);   // --legacy-map <map>: a local Xonotic game
        }
        else if (BootLegacyMenu)
            StartLegacyMenu();                              // --legacy-menu: Xonotic's own menu program
        else if (BootHost)
            StartListenServer(new MatchConfig { Map = BootMap ?? "", Gametype = BootGametype, BotCount = BootBots }); // --host [map]
        else if (!string.IsNullOrWhiteSpace(BootMap))
            // --map: a quick local match on the chosen map — a 0-bot listen server (the SAME bring-up Create
            // Game / --host use, just unattended + bot-free). The old no-net GameDemo path is gone; one entry
            // path now, so a test/capture run exercises exactly what real play does.
            StartListenServer(new MatchConfig { Map = BootMap!, Gametype = BootGametype, BotCount = 0 });
        else if (!string.IsNullOrWhiteSpace(BootAnimLab))
            StartAnimLab(BootAnimLab!);                     // --anim-lab: scripted movement on a grid (animation QA)
        else if (!string.IsNullOrWhiteSpace(BootModel))
            StartModelViewer(BootModel!);                   // --model: no-net player-model viewer (visual QA)
        else if (CheckModels)
            GetTree().Quit(Loaders.Models.ModelMeshCheck.Run(MenuState.Vfs));
        else if (BootMapMedia is not null)
        {
            _menu.Visible = false;
            AddChild(BootMapMedia);
        }
        else if (!string.IsNullOrWhiteSpace(BootMenuStage))
            StartMenuStage(BootMenuStage!);                 // --menu-stage: the menu's frozen battle scene (prototype)
        else if (!string.IsNullOrWhiteSpace(DebugScreen))
            OpenDebugScreen(DebugScreen!);
        else if (!BootQuietMenu)
        {
            // Plain menu boot (the real launch path): warm the map-independent eager asset set into the shared
            // cache in the background NOW, so the first match's precache is a cache hit and the map loads fast.
            // Skipped above for a direct --map/--host/--connect/--menu-screen boot (including `--menu-screen
            // vortex:...`, which clears DebugScreen and sets BootQuietMenu).
            StartMenuAssetWarm();
            // …and, on this path only, the development-release disclaimer over the main menu. Deliberately NOT
            // on the boot-into-match / --menu-screen branches: automation and CI must never have a modal to
            // dismiss (see MaybeShowStartupDisclaimer).
            MaybeShowStartupDisclaimer();
        }

        // DP's `+command` command line, last: after every config, pin and registration above, so a launch-time
        // console command is the final word (and can act on the boot path chosen just now).
        RunBootCommands();
    }

    /// <summary>Nothing on the command line opens a match, a tool or a window of its own: what comes up is the main menu.</summary>
    private bool BootsIntoMenu =>
        !IsUnattended && !BootHost && !BootLegacyMenu && !CheckModels && BootMapMedia is null
        && (string.IsNullOrWhiteSpace(DebugScreen) || DebugScreen.StartsWith("vortex:") && !DebugScreen.StartsWith("vortex:forge"))
        && string.IsNullOrWhiteSpace(PlayDemoPath) && string.IsNullOrWhiteSpace(ConnectAddress) && string.IsNullOrWhiteSpace(LegacyConnectAddress)
        && string.IsNullOrWhiteSpace(BootLegacyDemo) && string.IsNullOrWhiteSpace(BootLegacyMap) && string.IsNullOrWhiteSpace(BootMap)
        && string.IsNullOrWhiteSpace(BootAnimLab) && string.IsNullOrWhiteSpace(BootModel) && string.IsNullOrWhiteSpace(BootMenuStage);

    // Set by `--menu-screen vortex:...`: a capture run must not have a notice over the page it asked for.
    private bool BootQuietMenu;

    /// <summary>
    /// Push the development-release disclaimer (<see cref="Menu.DialogDisclaimer"/>) over the freshly-shown main
    /// menu, unless the player has turned it off. Gated on <c>cl_startup_disclaimer</c> (default 1); the dialog's
    /// "Don't show this again" checkbox writes 0 and its OK button persists that to config.cfg, so the next
    /// launch goes straight to the menu. `set cl_startup_disclaimer 1` in the console brings it back.
    /// </summary>
    private void MaybeShowStartupDisclaimer()
    {
        if (MenuState.Cvars.GetFloat("cl_startup_disclaimer") == 0f)
            return;
        if (_menu.Current is Game.Menu.Vortex.VortexMenu vortex)
            vortex.ShowNotice();        // in its own look, and only once the player is past the title screen
        else
            _menu.Push(new DialogDisclaimer());
    }

    /// <summary>
    /// Phase 2 of the loading-speed work: at a plain menu boot, warm the map-independent eager asset set (weapons,
    /// stock player models, combat sounds) into MenuState's process-lifetime <see cref="MenuState.SharedAssets"/>
    /// in the background (<see cref="Client.MenuAssetWarmer"/>), so the first match's precache collapses to cache
    /// hits and the map loads fast. Gated on <c>cl_persist_asset_cache</c> (the warm is wasted if the match builds
    /// its own loader) and <c>cl_warm_at_boot</c>, and skipped without a mounted data dir (no shared loader).
    /// </summary>
    private void StartMenuAssetWarm()
    {
        if (MenuState.SharedAssets is null)
            return;
        if (MenuState.Cvars.GetFloat("cl_persist_asset_cache") == 0f
            || MenuState.Cvars.GetFloat("cl_warm_at_boot") == 0f)
            return;
        string localModel = MenuState.Cvars.GetString("_cl_playermodel");
        var warmer = new Client.MenuAssetWarmer(MenuState.SharedAssets, localModel)
        {
            Name = "MenuAssetWarmer",
            ProcessMode = ProcessModeEnum.Always,   // keep warming even if a match starts + pauses the tree mid-warm
        };
        AddChild(warmer);
    }

    /// <summary>Dev/CI: push a named sub-screen so a screenshot can capture that one dialog.</summary>
    private void OpenDebugScreen(string id)
    {
        // "settings" or "settings:TabName" (e.g. settings:Audio) to capture a specific tab.
        string baseId = id.Contains(':') ? id[..id.IndexOf(':')] : id;
        string? tab = id.Contains(':') ? id[(id.IndexOf(':') + 1)..] : null;
        Control? screen = baseId.ToLowerInvariant() switch
        {
            "settings" => new DialogSettings(),
            "media" => new MediaScreen(),
            "multiplayer" => new MultiplayerScreen(),
            "singleplayer" => new SingleplayerScreen(),
            "create" => new CreateGameScreen(),
            "credits" => new CreditsScreen(),
            "quit" => new QuitDialog(),
            "pause" => Menu.Vortex.VxPauseMenu.Create(),
            "profile" => new DialogMultiplayerProfile(),
            "mutators" => new DialogMutators(),
            "serverinfo" => new DialogServerInfo(),
            // Reached by clicking a map's picture in the Create tab; Afterslime is the list's first map there.
            "mapinfo" => new DialogCreateGameMapInfo("afterslime", "dm"),
            // Reached only from a running match (Demos tab) and from a user-bind row (Input tab).
            "democonfirm" => new DialogDemoConfirm(false, () => { }),
            "userbind" => new DialogUserbindEdit("userbind1"),
            "screenshotviewer" => DialogScreenshotViewer.OnFirstScreenshot(),
            // Reachable only by clicking a Xonotic row in the browser, so it needs an id of its own to be
            // inspectable in a capture at all.
            "incompatible" => new DialogIncompatibleServer("^3Example ^7Xonotic Server", "192.0.2.10:26000"),
            // Reached at runtime only on a failed connect (reject/drop/timeout), so it needs its own id to inspect.
            "connfailed" => new DialogConnectionFailed("192.0.2.10:26000", "Couldn't connect to the server."),
            "teamselect" => Menu.Vortex.VxTeamSelect.Create(),
            "firstrun" => new DialogFirstRun(),
            "tos" => new DialogTermsOfService(),
            "welcome" => new DialogWelcome(),
            // What a stock Xonotic server's welcome looks like (a local game on stormkeep), for a parity capture.
            "welcome-sample" => new DialogWelcome("Xonotic git Server",
                @"Welcome to Xonotic git\n\nGametype: ^1Deathmatch\n\nMap: ^2Stormkeep\n"
                + @"^9by: FruitieX, Cuinnton, SavageX, Strahlemann, W. Libert, tZork, Mirio\n\n"
                + "This match supports ^516 players maximum"),
            "hudpanels" => new DialogHudPanels(),
            "hudweapons" => new DialogHudPanelWeapons(),
            "cvarlist" => new DialogCvarList(),
            "settingsreset" => new DialogSettingsReset(),
            "bindingsreset" => new DialogBindingsReset(),
            "disclaimer" => new DialogDisclaimer(),
            "sandbox" => new DialogSandboxTools(),
            // Anything else by its QC dialog name (HUDammo, GameMenu, Uid2Name, BotPolicies, ...).
            _ => null,
        };
        if (screen is null)
        {
            if (_menu.Current is Menu.Vortex.VortexMenu open && Menu.Vortex.VortexMenu.PageFor(baseId) is { } pageAt)
            {
                open.Go(pageAt, instant: true);
                return;
            }
            screen = MenuDialogRegistry.Create(baseId);
        }
        if (screen is not null)
        {
            _menu.Push(screen);
            if (tab is not null && screen is DialogSettings ds)
                ds.SelectTab(tab);
            else if (tab is not null && screen is MediaScreen mediaScreen)
                mediaScreen.SelectTab(tab);
            else if (tab is not null && screen is MultiplayerScreen mp)
                mp.SelectTab(tab);
        }
        else
        {
            Log.Warn($"[Shell] unknown --menu-screen '{id}'.");
        }
    }

    /// <summary>Point the menu's StartGame/Connect callbacks and the command dispatcher at real shell actions.</summary>
    private void WireCommandHooks()
    {
        CreateGameScreen.StartGameRequested += OnStartGame;
        MultiplayerScreen.Browser.ConnectRequested += OnConnect;
        // The browser's route for a server it has identified as stock Xonotic (legacy compatibility mode).
        MultiplayerScreen.LegacyConnectRequested = ConnectToLegacyServer;

        MenuCommand.Quit = () => GetTree().Quit();
        MenuCommand.Disconnect = ReturnToMainMenu;
        MenuCommand.ToggleMenu = HandleToggleMenu;
        MenuCommand.VideoRestart = ClientSettings.ApplyVideo;
        MenuCommand.AudioRestart = ClientSettings.ApplyAudio;
        // DP parity (2026-07-11): `vid_vsync 1` / `cl_maxfps 144` typed in the console take effect INSTANTLY,
        // like DP — no vid_restart needed for the non-window-mode video cvars. Wired after boot-config load so
        // the bulk cfg exec doesn't re-apply per line.
        ClientSettings.InstallLiveVideoCvars(MenuState.Cvars);
        // ...and brightness, contrast, gamma, saturation, render resolution and texture filtering.
        Client.PictureSettings.Install(GetTree().Root, MenuState.Cvars);
        // ...and the volumes (playtest #60): DP reads them every frame, so a slider is heard as it moves.
        ClientSettings.InstallLiveAudioCvars(MenuState.Cvars);
        // QC `map`/`devmap`: in a running match this is a changelevel (keep mode + bots); at the menu it starts a
        // fresh listen server on the map then self-connects (the real "start a game" path).
        // ...unless Xonotic's own menu or a local Xonotic game is what is running: then "map" is that console's
        // command (a new local game on Xonotic's server program), not a native listen server.
        MenuCommand.StartMap = map =>
        {
            if (_legacyMenu is not null || _legacyGame is { IsLocal: true }) HandleLegacyMapCommand("map " + map);
            else ChangeLevel(map);
        };
        MenuCommand.StartEditor = EditorMap;
        MenuCommand.Connect = OnConnect;
        MenuCommand.Reconnect = ReconnectToLastServer;
        MenuCommand.PlayDemo = (path, timedemo) =>
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                _console.Print(timedemo ? "usage: timedemo <filename>" : "usage: playdemo <filename>");
                return;
            }
            // [T63] The port's own recordings (.xgd, from `record`/cl_autodemo) replay on the native host; there is
            // no benchmark mode for them, so Timedemo on one plays it normally. A .dem is DarkPlaces' format and
            // goes to the legacy viewer.
            VortexArena.Net.Cinematic.ReplayScriptHandoff.Shared.Clear(); // [T75] a plain Play never inherits a script
            string nativePath = Net.NetGame.ResolveDemoPath(path);
            if (path.EndsWith(Net.DemoFiles.Extension, StringComparison.OrdinalIgnoreCase)
                || System.IO.File.Exists(nativePath))
            {
                if (timedemo) Log.Info("[Shell] timedemo is not supported for .xgd demos; playing it instead");
                StartReplay(path);
                return;
            }
            if (MenuState.Vfs is { } files)
            {
                string demCandidate = path.EndsWith(".dem", StringComparison.OrdinalIgnoreCase) ? path : path + ".dem";
                if (files.Exists(path) || files.Exists(demCandidate) || files.Exists("demos/" + path)
                    || files.Exists("demos/" + demCandidate) || System.IO.File.Exists(path))
                {
                    StartLegacySession(path, null, path, files, timedemo);
                    return;
                }
            }
            _console.Print($"{(timedemo ? "timedemo" : "playdemo")}: demo \"{path}\" not found (looked for {nativePath}).");
        };
        // [T75] The Demos menu's camera-path scripts (NetGame.CampathMenu.cs; a .dem through LegacyGame.Campath.cs).
        MenuCommand.PlayDemoWithScript = (demo, script) =>
        {
            VortexArena.Net.Cinematic.ReplayScriptHandoff.Shared.Set(demo, script);
            if (demo.EndsWith(".xgd", StringComparison.OrdinalIgnoreCase))
                StartReplay(demo);
            else if (MenuState.Vfs is { } files)
                StartLegacySession(demo, null, demo, files);
        };
        // [T65 x T75] The Demos menu's Export video dialog: one job with its own settings.
        MenuCommand.ExportDemo = VortexArena.Game.Net.NetGame.ExportCapture;
        MenuCommand.CaptureDefaults = VortexArena.Game.Net.NetGame.CaptureExportDefaults;
        MenuCommand.StageDemoForCapture = StageDemoForCapture;

        // --- T50: the menu nav verbs + the live-match gameplay-command channel ---
        // The menu→match channel: route through the SAME path the console uses — the in-process listen-server
        // world as a CLIENT command (so join/spec/ready act on the local player), else the remote string-command
        // channel for a pure --connect client. This is what makes the pause-menu Join!/Spectate/Leave buttons
        // (and the team-select `cmd ...` buttons) actually reach the running match.
        MenuCommand.SendGameCommand = line =>
        {
            if (LocalRouteCommand(line) is null)
            {
                _netGame?.SendStringCommand(line);
                // On a Xonotic server the same buttons (Join, Spectate, team select) are console commands
                // for the legacy session, which forwards what it does not know to the server.
                _legacyGame?.ConsoleCommand(line);
            }
        };
        // QC gamestatus & (GAME_ISSERVER|GAME_CONNECTED): drives the Leave-match button's disabled state.
        MenuCommand.InMatch = () => MatchRunning;
        // A legacy server's program sets _teams_available; a native match has it from the networked scoreboard.
        MenuCommand.TeamsAvailable = () => _legacyGame is { } legacy
            ? legacy.TeamsAvailableMask
            : _netGame?.MatchSnapshot().TeamMask ?? 0;
        MenuCommand.Match = () => _netGame?.MatchSnapshot() ?? _legacyGame?.MatchSnapshot();
        MenuCommand.IsSpectating = () => _netGame?.IsSpectating ?? _legacyGame?.IsSpectating ?? false;
        MenuCommand.IsTeamplay = () => _netGame?.IsTeamplay ?? _legacyGame?.IsTeamplay ?? false;
        MenuCommand.IsWarmup = () => _netGame?.IsWarmup ?? _legacyGame?.IsWarmup ?? false;
        MenuCommand.IsRecording = () => _netGame?.IsRecording ?? _legacyGame?.DemoPath is { Length: > 0 };
        MenuCommand.MatchInfo = () => _netGame?.MatchInfo ?? _legacyGame?.MatchInfo ?? ("", "", "");
        MenuCommand.Votes = () => _netGame is { } native ? native.Votes : _legacyGame?.Votes;
        MenuCommand.BotStatus = () => _netGame?.ServerWorld?.NeuralStatus;
        MenuCommand.RefreshBotPolicy = () => _netGame?.ServerWorld?.RequestPolicyRefresh();
        MenuCommand._reaches = () => _legacyGame is { } stock ? stock.SettingReaches : null;
        MenuCommand._serverRule = name => _netGame?.PredictionRule(name) ?? 1;
        Menu.Vortex.ProfilePage.OnLegacyServer = () => _legacyGame is { DemoPath: null or "" };
        Menu.Vortex.ProfilePage.LegacyIdentity = () => _legacyMenu?.IdentityStore;

        // QC m_goto(name, false): open OVER the menu, keep the menu open on close (nexposee/servers/profile/…).
        MenuCommand.OpenDialogOverlay = name => OpenMenuDialog(name, [], resumeOnClose: false);
        // QC m_goto(name, true): open + hide-the-menu-on-close (directmenu → drop back into the match on Back).
        MenuCommand.OpenDialog = (name, args) => OpenMenuDialog(name, args, resumeOnClose: true);
        MenuCommand.CloseDialog = CloseMenuDialog;

        // [T28] QC menu_restart: rebuild the front-end (re-apply skin + re-translate) so a skin/language change shows.
        MenuCommand.MenuRestart = () => _menu.Restart();
    }

    /// <summary>
    /// Resolve a QC dialog name through <see cref="MenuDialogRegistry"/> and push it. <paramref name="resumeOnClose"/>
    /// reproduces QC <c>m_goto(name, true)</c> (directmenu): closing the dialog while a match is live resumes the
    /// match instead of returning to the pause menu. The <c>nexposee</c> name is special — it shows the main-menu
    /// fan as a full root screen rather than a framed sub-dialog, matching QC's "Main menu" button (the match
    /// stays connected; the nexposee just shows over it). Unknown names log (QC's invalid-command path).
    /// </summary>
    private void OpenMenuDialog(string name, IReadOnlyList<string> args, bool resumeOnClose)
    {
        bool welcome = name.Equals("Welcome", StringComparison.OrdinalIgnoreCase);
        bool demo = _legacyGame?.DemoPath is { Length: > 0 };
        if (resumeOnClose && demo && !welcome)
            return;
        if (args.Count > 0 && (!welcome || !ReadWelcomeArguments(args)))
            return;

        if (welcome)
        {
            if (!MatchRunning || string.IsNullOrEmpty(_welcome.Message))
            {
                if (IsNamedDialogOpen(name))
                    _menu.Pop();
                return;
            }
            if (IsNamedDialogOpen(name))
                return; // Welcome's payload has already been updated in place.
        }

        if (name.Equals("GameMenu", StringComparison.OrdinalIgnoreCase))
        {
            if (MatchRunning)
                OpenPauseMenu();
            return;
        }

        if (name.Equals("TeamSelect", StringComparison.OrdinalIgnoreCase) && !MatchRunning)
            return;

        if (name.Equals("nexposee", StringComparison.OrdinalIgnoreCase))
        {
            // QC keeps the match connected and shows the nexposee over it; ShowScreen replaces the stack with the
            // fan (Push'd dialogs from here layer on top, and Back collapses the fan — never tears the match down).
            _menu.ShowScreen(Menu.Vortex.VortexMenu.CreateMain());
            ShowInteractiveMenu();
            return;
        }

        // The Vortex menu, already open, turns to the page itself; a second one would lie on top of the first.
        bool menuUp = !MatchRunning || _paused;
        if (menuUp && _menu.Current is Menu.Vortex.VortexMenu open && Menu.Vortex.VortexMenu.PageFor(name) is { } at)
        {
            open.Go(at);
            return;
        }
        if (name.Equals("quitdialog", StringComparison.OrdinalIgnoreCase) && Menu.Vortex.Vx.Enabled)
        {
            if (!menuUp) OpenPauseMenu();
            if (_menu.Current is Menu.Vortex.VortexMenu main) { main.AskQuit(); return; }
            if (_menu.Current is Menu.Vortex.VxPauseMenu pause) { pause.AskQuit(); return; }
        }

        Control? screen = MenuDialogRegistry.Create(name);
        if (screen is null)
        {
            Log.Warn($"[Shell] menu_cmd: no dialog named '{name}'.");
            return;
        }
        if (screen is DialogWelcome dialog)
        {
            dialog.SetData(_welcome);
            dialog.Demo = demo;
        }
        if (MatchRunning && !_paused && resumeOnClose)
        {
            _menu.ShowResumeOnClose(screen, name);
            ShowInteractiveMenu();
            return;
        }
        if (MatchRunning && !_paused)
            _menu.ShowScreen(Menu.Vortex.VxPauseMenu.Create());
        if (resumeOnClose) _menu.PushResumeOnClose(screen, name);
        else _menu.Push(screen, name);
        ShowInteractiveMenu();
    }

    private bool IsNamedDialogOpen(string name) =>
        _menu.IsOpen && string.Equals(_menu.CurrentRouteName, name, StringComparison.OrdinalIgnoreCase);

    private bool ReadWelcomeArguments(IReadOnlyList<string> args)
    {
        if (!WelcomeDialogData.TryParse(args, MenuState.Cvars.GetString("g_campaign_name"), out var data))
        {
            Log.Warn("[Shell] menu_cmd: malformed Welcome arguments.");
            return false;
        }
        _welcome = data;
        if (_menu.Current is DialogWelcome dialog)
            dialog.SetData(data);
        return true;
    }

    private void CloseMenuDialog(string name, IReadOnlyList<string> args)
    {
        if (name.Equals("Welcome", StringComparison.OrdinalIgnoreCase) && args.Count > 0 && !ReadWelcomeArguments(args))
            return;
        if (IsNamedDialogOpen(name) && _menu.Current is not IQcDialog { QcClosable: false })
            _menu.Pop();
    }

    public override void _ExitTree()
    {
        // DP saves config.cfg at engine shutdown (Host_SaveConfig) — persist the archived cvars here so
        // settings edits survive a quit even without passing through a Back button.
        MenuState.SaveUserConfig();

        // Detach the static menu callbacks so a re-created shell (or test) doesn't double-fire.
        CreateGameScreen.StartGameRequested -= OnStartGame;
        MultiplayerScreen.Browser.ConnectRequested -= OnConnect;
        MultiplayerScreen.LegacyConnectRequested = null;
        MenuCommand.BotStatus = null;
        MenuCommand.RefreshBotPolicy = null;
        MenuCommand.TeamsAvailable = null;
        MenuCommand.IsSpectating = MenuCommand.IsTeamplay = MenuCommand.IsWarmup = MenuCommand.IsRecording = null;
        MenuCommand.MatchInfo = null;
        MenuCommand.Match = null;
        MenuCommand.Votes = null;
        Menu.Vortex.ProfilePage.OnLegacyServer = null;
        Menu.Vortex.ProfilePage.LegacyIdentity = null;
        Menu.Stage.MenuStageHost.Shutdown();

        // Release static GPU caches cleanly before Godot's ObjectDB exit audit.
        Client.DpDynamicLightBuffer.ReleaseStaticResources();
        Client.PlayerModel.DrainSkeletonPool();
        Client.WearCache.ReleaseStaticResources();
        Loaders.SpriteModel.ReleaseStaticResources();
        Client.Particles.DecalSplats.ReleaseStaticResources();
        Loaders.WorldMegaBatch.ReleaseStaticResources();
        Vmap.EditorWorldMegaBatch.ReleaseStaticResources();
        Client.DisplayFramebuffer.ReleaseStaticResources();
        Vmap.VmapLiquids.ReleaseStaticResources();
        Atmosphere.AtmoShaders.Release();
    }

    /// <summary>
    /// Release the OS mouse grab whenever Xonotic isn't the focused application, and restore the gameplay grab
    /// when it regains focus. Without this, a match started (or left running) while the window is unfocused —
    /// a scripted/background <c>--host</c> launch, or a match that ends while alt-tabbed away — would still
    /// confine the cursor to the window's screen rectangle: the Win32 <c>ClipCursor</c> that
    /// <see cref="Input.MouseModeEnum.Captured"/> sets is system-wide and persists until focus next changes,
    /// trapping the pointer in other apps. <see cref="MouseCapture"/> ANDs the game's desired capture with this
    /// focus state. Godot propagates the application-focus notifications to every node, so the shell (always in
    /// the tree) is a reliable single listener.
    /// </summary>
    public override void _Notification(int what)
    {
        // Handle both the window-level (WM_WINDOW_FOCUS) and whole-app (APPLICATION_FOCUS) edges: Godot
        // delivers both to every node, and SetFocused → Apply is idempotent, so catching either keeps us
        // correct regardless of which a given platform emits.
        if (what == NotificationWMWindowFocusOut || what == NotificationApplicationFocusOut)
        {
            _windowFocused = false;
            MouseCapture.SetFocused(false);
            ClientSettings.SetIdle(MenuState.Cvars, true);
            SyncAutoPause();   // #19: freeze a solo local game when the window loses focus / is minimized
        }
        else if (what == NotificationWMWindowFocusIn || what == NotificationApplicationFocusIn)
        {
            _windowFocused = true;
            MouseCapture.SetFocused(true);
            ClientSettings.SetIdle(MenuState.Cvars, false);
            SyncAutoPause();   // ...and resume it on regaining focus
        }
    }

    // -------------------------------------------------------------------------------------------------
    //  Escape — toggle the in-game menu (only while a match is running)
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// The single owner of the Escape→pause-menu toggle. Handled in <see cref="_UnhandledKeyInput"/> (Godot
    /// dispatches this BEFORE <c>_unhandled_input</c>) and the event is CONSUMED, so the gameplay bind path in
    /// <see cref="VortexArena.Game.Net.NetGame"/> — which runs in <c>_unhandled_input</c> and would otherwise
    /// also fire the <c>togglemenu</c> bind — never sees this Escape.
    /// Earlier-stage handlers still win: the console (<c>_Input</c>) eats Escape while open, and the key-rebind
    /// capture button (<c>_GuiInput</c>) eats it while capturing.
    ///
    /// <para><b>Why we toggle on the RELEASE edge, not the press.</b> While the mouse is
    /// <see cref="Input.MouseModeEnum.Captured"/>, the OS/Godot swallows the Escape <em>press</em> (it's used to
    /// break the pointer grab) — only the release reaches the app. A press-based toggle therefore silently
    /// dropped the very first Escape (mouse still captured), so the menu only opened from the second press on.
    /// The release edge always arrives, so toggling on it makes the first Escape open the menu reliably.</para>
    /// </summary>
    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (@event is not InputEventKey { Echo: false, Keycode: Key.Escape } key)
            return;
        if (!MatchRunning || ConsoleState.IsOpen)
            return; // at the main menu Escape does nothing; an open console owns its own Escape

        // Own BOTH edges so the gameplay bind path never also reacts to Escape, but only act on release.
        GetViewport().SetInputAsHandled();
        if (key.Pressed)
            return;

        // In-match Escape ownership, highest priority first — each acts on the RELEASE edge (the only edge that
        // reliably arrives while the mouse is captured, per the note above). Without these, cancelling the chat
        // prompt or pressing Escape in the HUD editor leaked to the generic pause menu instead:
        //   0. the screenshot comment prompt cancels cleanly without opening the pause menu;
        if (Client.ScreenshotCommentPrompt.IsOpen)
        {
            _screenshots?.CancelCommentPrompt();
            return;
        }
        //   1. the chat prompt cancels (it deliberately does NOT consume Escape, so both edges reach here);
        if (Game.Hud.ChatPrompt.IsOpen)
        {
            _chatPrompt.Close();
            return;
        }
        // While a match loads Escape is the loading screen's: it stops the load (LoadingScreen._Input has it first).
        // Whatever still gets here must not open the pause menu behind that screen.
        if (_loadingScreen is not null)
            return;
        // With Xonotic's own menu running, Escape is that menu's (LegacyMenu._Input has it first); the native
        // pause menu is never opened over it.
        if (_legacyMenu is not null)
            return;
        if (!_paused && _netGame?.HandleHudOverlayEscape() == true)
            return;
        //   1b. the interactive scoreboard: Escape closes it, and Escape WHILE the scoreboard key is held opens
        //       it (QC main.qc:545-551 checks S_TAB before falling through to the menu). Must be claimed here —
        //       Godot runs _UnhandledKeyInput before _UnhandledInput, and this method marks both Escape edges
        //       handled, so the play path's own handler never sees the key.
        if (Menu.MenuCommand.ScoreboardEscape?.Invoke() == true)
            return;
        //   2. the live HUD editor (no menu dialog up) opens its setup-exit dialog — QC menu_showhudexit —
        //      instead of the pause menu; with a dialog already up (_paused) fall through so Escape pops it.
        if (!_paused && MenuState.Cvars.GetFloat("_hud_configure") != 0f)
        {
            MenuCommand.Run("menu_showhudexit");
            return;
        }
        //   3. an in-world HUD UI that has the keyboard (quickmenu, maximized radar, minigame menu) closes, and only
        //      that (playtest #82: Escape on the quickmenu used to close it on the press and then open the game
        //      menu on the release). Not while a menu dialog is up: then the menu has the keys, as in DarkPlaces.
        if (!_paused && _netGame is not null && _netGame.HandleHudEscape())
            return;

        if (_paused)
        {
            // Inside a pushed sub-screen (Settings, …) Escape backs out one level; at the pause root it resumes.
            if (_menu.CanPop) _menu.Pop();
            else Resume();
        }
        else
        {
            OpenEscapeMenu();
        }
    }

    /// <summary>DP <c>togglemenu</c> engine command (console / aliases like <c>team_auto</c>): toggle the
    /// in-game pause menu. <paramref name="mode"/> 0 = force close; anything else = toggle (open if closed,
    /// close/pop if open). The Escape KEY is handled directly in <see cref="_UnhandledKeyInput"/>, so this
    /// path is only reached by an explicit <c>togglemenu</c> command, never by the Escape bind.</summary>
    private void HandleToggleMenu(int mode)
    {
        if (_loadingScreen is not null)
            return;   // it would open behind the loading screen
        if (_legacyMenu is not null)
        {
            _legacyMenu.ToggleMenu(mode);   // MR_ToggleMenu: Xonotic's menu opens over the game, as in DarkPlaces
            return;
        }
        if (!MatchRunning)
            return;
        if (mode == 0)
        {
            if (_paused) Resume();
            return;
        }
        if (_paused)
        {
            if (_menu.CanPop) _menu.Pop();
            else Resume();
        }
        else
        {
            OpenEscapeMenu();
        }
    }

    // -------------------------------------------------------------------------------------------------
    //  Match lifecycle
    // -------------------------------------------------------------------------------------------------

    /// <summary>Menu "Start" / campaign / Instant Action handler — host a listen server for the chosen config
    /// (a real networked match the local client joins), so Create Game actually starts a playable server.</summary>
    private void OnStartGame(MatchConfig config)
    {
        Log.Info($"[Shell] start game: {config}");
        StartListenServer(config);
    }

    /// <summary>
    /// Open the no-net <see cref="ModelViewer"/> on a hero player model (CLI <c>--model &lt;name&gt;</c>): a thin
    /// scene that loads the model through the real skeletal path and lays out a turntable contact sheet for a
    /// windowed visual-QA screenshot. Reuses the menu's shared VFS (no second mount). Pair with
    /// <c>--screenshot</c> to capture and quit; <c>tools/visual-qa.sh</c> drives the per-model sweep.
    /// </summary>
    public void StartModelViewer(string modelName)
    {
        TeardownGame();

        _viewer = new ModelViewer
        {
            Name = "ModelViewer",
            ProcessMode = ProcessModeEnum.Pausable,
            ModelName = string.IsNullOrWhiteSpace(modelName) ? "erebus" : modelName,
            SharedVfs = MenuState.Vfs,
        };
        AddChild(_viewer);

        // The viewer builds synchronously in _Ready; just reveal the stage (mouse stays free — there's no
        // gameplay to capture the pointer for).
        _menu.Visible = false;
        _paused = false;
        SetTreePaused(false);
        MouseCapture.SetWantCapture(false);
    }

    /// <summary>Open the no-net <see cref="AnimLab"/> (CLI <c>--model &lt;name&gt; --anim-lab &lt;routine&gt;</c>).</summary>
    private void StartAnimLab(string routine)
    {
        TeardownGame();
        AddChild(new AnimLab
        {
            Name = "AnimLab",
            ModelName = string.IsNullOrWhiteSpace(BootModel) ? "erebus" : BootModel!,
            Routine = routine,
            CsvPath = AnimLabCsv,
            SharedVfs = MenuState.Vfs,
        });
        _menu.Visible = false;
        _paused = false;
        SetTreePaused(false);
        MouseCapture.SetWantCapture(false);
    }

    /// <summary>Open the prototype menu battle scene on its own, with no menu over it (CLI <c>--menu-stage</c>).</summary>
    public void StartMenuStage(string shot)
    {
        TeardownGame();
        Menu.Stage.MenuStageHost.Drop();
        _menuStage = new Menu.Stage.MenuStage
        {
            Name = "MenuStage",
            SharedVfs = MenuState.Vfs,
            StartShot = shot,
            CaptureDir = MenuStageCaptureDir,
            DefFile = MenuStageDefFile,
        };
        AddChild(_menuStage);
        _menu.Visible = false;
        _paused = false;
        SetTreePaused(false);
        MouseCapture.SetWantCapture(false);
    }

    /// <summary>Open the in-game menu: show the pause screen and free the mouse. The match freezes ONLY for a
    /// solo local game (see <see cref="SyncAutoPause"/>); with remote clients connected it keeps running.</summary>
    private void OpenPauseMenu()
    {
        _menu.ShowScreen(Menu.Vortex.VxPauseMenu.Create());
        ShowInteractiveMenu();
    }

    /// <summary>What Escape opens over a match, as the player set it: the quick menu, or the main menu at once. Either
    /// is the only screen there is, so Escape again at its root resumes the match.</summary>
    private void OpenEscapeMenu()
    {
        if (!Common.Menu.EscapeInMatch.OpensMainMenu(MenuState.Cvars.GetFloat(Common.Menu.EscapeInMatch.Cvar)))
        {
            OpenPauseMenu();
            return;
        }
        _menu.ShowScreen(Menu.Vortex.VortexMenu.CreateMain());
        ShowInteractiveMenu();
    }

    private void ShowInteractiveMenu()
    {
        if (!_menu.Enabled)
            return;
        _menu.Visible = true;
        if (!MatchRunning)
            return;
        _paused = true;
        MouseCapture.MenuWantsCursor = true; // survives NetGame's per-frame reassert on an unpaused tree
        MouseCapture.SetWantCapture(false);
        SyncAutoPause(); // freeze the sim iff this is a solo local listen game
    }

    /// <summary>Resume the match: hide the menu, recapture the mouse, and release any auto-pause.</summary>
    private void Resume()
    {
        if (!MatchRunning)
            return;
        // menu.qc m_hide: the game has input from now on; the menu fades out over the next 0.2 s.
        _menu.CloseAnimated();
        _menuVisible = false;
        _paused = false;
        MouseCapture.MenuWantsCursor = false; // clear BEFORE SetWantCapture so recapture lands this frame
        MouseCapture.SetWantCapture(true);
        SyncAutoPause();
    }

    /// <summary>Xonotic's <c>sv_autopause</c> (#19, #81): freeze a SOLO local game while the player can't act on it
    /// — the pause menu, the console or the chat prompt is open, or the window is unfocused/minimized. That is QC
    /// Pause_TryPause (server/main.qc), which pauses while every real client holds BUTTON_CHAT, the bit DarkPlaces
    /// sends while <c>key_dest != key_game || key_consoleactive || !vid_activewindow</c> (cl_input.c). Gated on
    /// hosting a listen server with NO remote clients (a real multiplayer server must keep running for them) and on
    /// <see cref="AutoPauseEnabled"/>. The Shell owns <c>GetTree().Paused</c>: the match is
    /// <see cref="Node.ProcessModeEnum.Pausable"/> while the Shell is <see cref="Node.ProcessModeEnum.Always"/>, so
    /// this keeps running to RELEASE the pause.</summary>
    internal static bool IsTreePaused => s_treePaused;
    private static bool s_treePaused;
    private bool _menuVisible = true;
    private int _autoPauseCvarVer = int.MinValue;
    private bool _autoPauseEnabledCached = true;

    private void SetTreePaused(bool paused)
    {
        if (s_treePaused != paused)
        {
            s_treePaused = paused;
            GetTree().Paused = paused;
        }
    }

    private bool AutoPauseEnabledCached()
    {
        var cv = MenuState.Cvars;
        int ver = cv.ChangeVersion;
        if (ver != 0 && ver == _autoPauseCvarVer)
            return _autoPauseEnabledCached;
        _autoPauseCvarVer = ver;
        return _autoPauseEnabledCached = AutoPauseEnabled(cv);
    }

    private void SyncAutoPause()
    {
        bool cantAct = _paused || ConsoleState.IsOpen || Game.Hud.ChatPrompt.IsOpen
            || Client.ScreenshotCommentPrompt.IsOpen || !_windowFocused;
        if (!cantAct && !s_treePaused)
            return;
        bool eligible = MatchRunning
            && _loadingScreen is null                        // not mid-load: pausing then would stall the handshake
            && (_netGame?.IsListenServer ?? false)
            // A replay (or a relay host) is not a game anyone can miss: it has its own pause (demo_pause). Freezing its
            // world while the playhead runs on sends no snapshots, so an unfocused window or an open console showed an
            // empty map, and a video capture whose window never got the focus filmed one.
            && !(_netGame?.IsReplay ?? false)
            && !(_netGame?.HasRemoteClients ?? false)
            && !(_netGame?.InIntermission ?? false)            // QC: sv_autopause && !intermission_running
            && AutoPauseEnabledCached();
        bool want = eligible && cantAct;
        SetTreePaused(want);
    }

    /// <summary>
    /// Whether auto-pause is on. The authority is the SERVER's <c>sv_autopause</c> (xonotic-server.cfg: <c>seta
    /// sv_autopause 1</c>; the listen host decides whether its world stops), unset meaning on. The port's earlier
    /// spelling <c>cl_autopause</c> is still honoured as an off switch, because launch scripts and docs pass
    /// <c>--cvar cl_autopause 0</c>: either one at 0 turns auto-pause off.
    /// </summary>
    internal static bool AutoPauseEnabled(VortexArena.Engine.Simulation.CvarService cv) =>
        !IsExplicitZero(cv, "sv_autopause") && !IsExplicitZero(cv, "cl_autopause");

    private static bool IsExplicitZero(VortexArena.Engine.Simulation.CvarService cv, string name) =>
        !string.IsNullOrEmpty(cv.GetString(name)) && cv.GetFloat(name) == 0f;

    private static readonly bool s_isHeadless = DisplayServer.GetName() == "headless";
    private double _focusPollAccum;

    public override void _Process(double delta)
    {
        // #28: derive window focus from OS TRUTH (throttled to 10 Hz so Win32 GetForegroundWindow isn't polled
        // hundreds of times per second). Skipped headless.
        if (!s_isHeadless)
        {
            _focusPollAccum += delta;
            if (_focusPollAccum >= 0.1)
            {
                _focusPollAccum = 0.0;
                bool osFocused = MouseCapture.WindowReallyFocused();
                if (osFocused != _windowFocused)
                {
                    _windowFocused = osFocused;
                    MouseCapture.SetFocused(osFocused);
                }
            }
        }

        MouseCapture.MenuWantsCursor = _menuVisible;

        // Per-frame so console open/close and a remote client joining/leaving (which changes eligibility) are
        // picked up even without a discrete edge — e.g. a remote joins while the host sits in the menu → release
        // the pause so they aren't frozen. Shell is ProcessModeEnum.Always, so this runs even while paused.
        SyncAutoPause();
    }

    private void MapCameraReply(string? text)
    {
        text ??= "no match is running";
        if (_console is { } console) console.Print(text);
        else GD.Print(text);
    }

    /// <summary>True while a networked match (<see cref="VortexArena.Game.Net.NetGame"/> — listen server or
    /// remote client) is live. The no-net <see cref="ModelViewer"/> is intentionally NOT a "match" (no pause menu).</summary>
    private bool MatchRunning => _netGame is not null || _legacyGame is not null;

    /// <summary>
    /// A live match's connection failed before the player spawned (server reject, dropped link, or connect
    /// timeout — see <see cref="VortexArena.Game.Net.NetGame.OnConnectionFailed"/>). Tear it down, return to the
    /// main menu, and put a dismissable notice in front of the player naming the target and the reason — instead
    /// of the old behaviour where the loading screen sat at "Connecting…" forever. The <paramref name="net"/>
    /// guard drops a stale callback from a game the user already replaced (a second Create/Connect mid-failure).
    /// </summary>
    private void HandleConnectionFailed(VortexArena.Game.Net.NetGame net, string reason, string target)
    {
        if (net != _netGame)
            return; // superseded by a newer match; its own failure (if any) will drive the menu
        if (VideoCaptureHook.Active)
        {
            VideoCaptureHook.ReplayFailed(GetTree(), reason);
            return;
        }

        // Unattended runs exit instead of returning to a menu, for the same reason the port-bind failure above
        // does: a dedicated server or a headless run has nobody to read the notice and no input to dismiss it,
        // so the menu branch leaves the process alive and idle where a supervisor needs a failure. Plain
        // non-zero rather than a DS-4 code — DS-4 enumerates BOOT failures (2 = port in use, 3 = map not
        // found), and a handshake that was refused or timed out is not one of those.
        if (IsUnattended)
        {
            Log.Severe($"[Shell] connection to '{target}' failed: {reason}; exiting (nothing here can prompt).");
            VortexArena.Main.Quit(GetTree(), 1);
            return;
        }

        Log.Warn($"[Shell] connection to '{target}' failed: {reason}");
        ReturnToMainMenu();
        ShowConnectionFailed(target, reason);
    }

    private void ShowConnectionFailed(string target, string reason)
    {
        if (_menu.Current is Menu.Vortex.VortexMenu vortex)
        {
            string who = Menu.MenuColorCodes.Strip(target ?? "").Trim();
            string why = Menu.MenuColorCodes.Strip(reason ?? "").Trim();
            string body = who.Length > 0
                ? $"{who}\n{(why.Length > 0 ? why : "The connection could not be completed.")}"
                : (why.Length > 0 ? why : "The connection could not be completed.");
            vortex.Ask("Connection failed", body, ("OK", () => { }));
            return;
        }
        _menu.Push(new DialogConnectionFailed(target, reason));
    }

    /// <summary>Disconnect: tear the match down, persist preferences, and show the main menu again.</summary>
    private void ReturnToMainMenu() => LeaveToMainMenu(detach: false);

    /// <summary>The player stopped the load. Runs deferred, outside any callback of the match node, so the node can
    /// leave the tree at once and none of its remaining load steps run.</summary>
    private void CancelLoading()
    {
        if (_loadingScreen is null || !MatchRunning)
            return;     // it finished, or failed, in the same frame
        Log.Info("[Shell] loading cancelled by the player.");
        LeaveToMainMenu(detach: true);
    }

    private void LeaveToMainMenu(bool detach)
    {
        TeardownGame(detach);
        DismissLoadingScreen();
        if (_legacyMenu is not null)
        {
            // Xonotic's menu is the front end: it notices by itself that the client is disconnected and shows
            // its main menu again. The native menu stays hidden and its configuration is not involved.
            _menu.Visible = false;
            _paused = false;
            SetTreePaused(false);
            MouseCapture.SetWantCapture(false);
            return;
        }
        MenuState.SaveUserConfig();

        // Reinstall a clean menu-time facade (empty world) so no stale match entities linger behind the menu;
        // the shared cvar store is preserved so settings persist across the round-trip.
        Api.Services = new EngineServices(new CollisionWorld(), MenuState.Cvars);

        _menu.ShowScreen(Menu.Vortex.VortexMenu.CreateMain());
        _menu.Visible = true;
        _paused = false;
        SetTreePaused(false);
        MouseCapture.SetWantCapture(false);
    }

    /// <param name="detach">Take the match node out of the tree now instead of at the end of the frame. Only for
    /// callers that are not running inside that node: the rest of its callback would find itself without a tree.</param>
    private void TeardownGame(bool detach = false)
    {
        _welcome = default;
        _console?.RestoreSettemp();
        // Close the messagemode prompt if the match ends while it's open — otherwise the Shell-lifetime overlay
        // (CanvasLayer 90, above the menu) keeps drawing over the main menu and its _Input eats every keystroke,
        // and the static IsOpen leaks into the next match (movement/fire suppressed + BUTTON_CHAT forced).
        _chatPrompt?.Close();

        if (_viewer is not null)
        {
            _viewer.QueueFree();
            _viewer = null;
        }
        if (_menuStage is not null)
        {
            _menuStage.QueueFree();
            _menuStage = null;
        }
        if (_netGame is not null)
        {
            // Dispose the transports synchronously (releases the listen server's UDP port now) BEFORE the
            // deferred free, so an immediate re-host can bind the same port this frame.
            _netGame.Shutdown();
            Discard(_netGame, detach);
            _netGame = null;

            // --observe is a one-session boot capture: disarm when that session ENDS (not on the boot-path
            // TeardownGame that runs before the first session exists), so a later menu-created game
            // auto-joins normally and doesn't inherit a camera pinned at the previous map's coordinates.
            Net.ObserverCamera.Disarm();
        }
        if (_legacyGame is not null)
        {
            // Says goodbye to the server and closes the socket now, before the deferred free (the same
            // order as the NetGame branch above, for the same reason).
            _legacyGame.Shutdown();
            Discard(_legacyGame, detach);
            _legacyGame = null;
        }
    }

    private void Discard(Node match, bool detach)
    {
        // A match cancelled before its loading screen was painted has not been added yet.
        if (detach && match.GetParent() == this)
            RemoveChild(match);
        match.QueueFree();
    }

    // -------------------------------------------------------------------------------------------------
    //  Networked play — join a server, or host a listen server and self-connect (the real bring-up)
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Server-browser / address connect: build a REAL networked client (<see cref="VortexArena.Game.Net.NetGame"/>
    /// — ClientNet + prediction + the ClientWorld render bridge + a first-person camera following the predicted
    /// local player + a basic HUD/crosshair/radar) and connect to <paramref name="address"/>. Parses
    /// <c>host[:port]</c> (default 26000) and reuses the menu's shared VFS + cvar store so models/sounds resolve
    /// and prediction reads the user's physics cvars.
    /// </summary>
    private void OnConnect(string address) => ConnectToServer(address);

    /// <summary>Tear down any match and spin up a client NetGame connected to <paramref name="address"/>.
    /// <paramref name="followingRedirect"/> is set only by <see cref="HandleRedirect"/> [T80]: it keeps the
    /// current redirect trail instead of starting a new one, which is what makes the loop guard work.</summary>
    public async void ConnectToServer(string address, bool followingRedirect = false)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            Log.Warn("[Shell] connect: empty address.");
            return;
        }
        _redirectTrail.BeginConnect(address, followingRedirect); // [T80] fresh trail unless following a redirect
        _lastConnectAddress = address.Trim();
        _lastConnectWasLegacy = false;
        Log.Info($"[Shell] connecting to {address}.");
        Game.Menu.Vortex.VxServers.Remember(address);
        TeardownGame();
        ShowLoadingScreenFor(address);

        // Hide the menu (and unfreeze the tree) NOW so the loading screen is the only thing on screen during the
        // blocking connect — not the menu frozen behind the overlay. The cursor stays free until the player spawns.
        EnterMatchView();

        var net = new VortexArena.Game.Net.NetGame
        {
            Name = "NetClient",
            // Keep processing while the in-game menu pauses the tree, so the netcode keeps pumping (the link
            // would otherwise time out and prediction freeze). NetGame gates movement input on the pause itself.
            ProcessMode = ProcessModeEnum.Always,
        };
        net.ConfigureClient(address, ResolvePlayerName(), MenuState.Vfs, MenuState.Cvars, MenuState.SharedAssets);
        net.LoadingScreen = _loadingScreen;
        net.DismissLoadingScreen = DismissLoadingScreen;
        net.OnConnectionFailed = reason => HandleConnectionFailed(net, reason, address);
        net.OnRedirect = (target, reason) => HandleRedirect(net, target, reason, address); // [T80] Shell.Relay.cs
        net.FollowingRedirect = followingRedirect; // [T80] spectate, no password (RedirectTrail.JoinSettings)
        net.OnMapReconnect = () =>
        {
            if (_netGame == net)
                ConnectToServer(address, followingRedirect); // [T80] a relay stays a relay connect across maps
        };
        WireConsoleToNet(net);
        _netGame = net;

        // Wait for the loading screen to actually be PAINTED before kicking off the blocking connect.
        await WaitForFramePainted();
        if (_netGame != net) return; // abandoned: TeardownGame was called while we awaited

        AddChild(net);
    }

    /// <summary>
    /// [T75] A demo the Demos tab lists, as an OS file for the capture runner: a <c>.xgd</c> is one already; a
    /// <c>.dem</c> comes from the game's file system and is copied to <c>&lt;user&gt;/capture/demos/</c>
    /// (<see cref="VortexArena.Net.Capture.CaptureDemoStaging"/>), hashed while it is copied, once per process
    /// (<see cref="s_stagedDemos"/>). Blocking: the Demos tab calls it off the main thread.
    /// </summary>
    private static (string? Path, string? Error) StageDemoForCapture(string demo)
    {
        if (demo.EndsWith(".xgd", StringComparison.OrdinalIgnoreCase) || System.IO.Path.IsPathRooted(demo) && System.IO.File.Exists(demo))
            return (demo, null);
        if (MenuState.Vfs is not { } files)
            return (null, "the game's files are not mounted");
        string dir = System.IO.Path.Combine(OS.GetUserDataDir(), "capture", "demos");
        string? path = s_stagedDemos.GetOrStage(demo, () =>
        {
            try
            {
                using System.IO.Stream source = files.Open(demo);
                string? staged = VortexArena.Net.Capture.CaptureDemoStaging.Stage(source, System.IO.Path.GetFileName(demo), dir, out string? stageError);
                return (staged, stageError);
            }
            catch (Exception ex) when (ex is VortexArena.Formats.AssetParseException or System.IO.IOException)
            {
                return (null, $"cannot read {demo}: {ex.Message}");
            }
        }, out string? error);
        return (path, error);
    }

    // [T75] The .dem copies staged in this process (StageDemoForCapture).
    private static readonly VortexArena.Net.Capture.CaptureDemoStagingCache s_stagedDemos = new();

    /// <summary>
    /// [T63] Boot a DEMO REPLAY: a <see cref="VortexArena.Server.GameWorld.ReplayMode"/> listen server playing back
    /// <paramref name="demoPath"/>, with the local client self-connected as a free-flying observer
    /// (demo-replay-and-spectator.md §10). The <c>--playdemo</c> entry; the Demos-menu Play button routes here too.
    /// </summary>
    public void StartReplay(string demoPath)
    {
        string path = Net.NetGame.ResolveDemoPath(demoPath);
        if (Net.NetGame.PrepareReplay(path, out string? error) is { } replay)
        {
            StartOpenedReplay(replay);
            return;
        }

        VortexArena.Net.Cinematic.ReplayScriptHandoff.Shared.Clear();
        GD.PrintErr($"[Shell] cannot replay '{demoPath}': {error}");
        if (VideoCaptureHook.Active)
            VideoCaptureHook.ReplayFailed(GetTree(), error!);
        else if (IsUnattended && !MatchRunning)
            VortexArena.Main.Quit(GetTree(), 1);
        else
        {
            if (!MatchRunning)
                ReturnToMainMenu();
            _menu.Push(new DialogConnectionFailed(demoPath, error!));
        }
    }

    private async void StartOpenedReplay(Net.NetGame.PreparedReplay replay)
    {
        string demoPath = replay.Path;
        Log.Info($"[Shell] replaying demo: {demoPath}");
        TeardownGame(); // frees our own previous server's port before the probe below
        int hostPort = ResolveHostPort();
        if (hostPort < 0)
        {
            // A replay is a listen server too, so it needs a bindable port; ResolveHostPort has logged why not.
            replay.Playback.Dispose();
            VortexArena.Net.Cinematic.ReplayScriptHandoff.Shared.Clear();
            if (VideoCaptureHook.Active)
            {
                VideoCaptureHook.ReplayFailed(GetTree(), "No free port to host the replay.");
                return;
            }
            if (IsUnattended)
            {
                Log.Severe("[Shell] cannot host the replay without a port; exiting (DS-4 exit 2 = UDP port in use).");
                GetTree().Quit(HostPortInUseExit);
                return;
            }
            ReturnToMainMenu();
            _menu.Push(new DialogConnectionFailed(demoPath,
                BootPortExplicit
                    ? $"UDP port {BootPort} is already in use. Close the other program, or host on a different --port."
                    : $"No free network port ({BootPort}–{HostPortScanLimit}) was available to host the replay on."));
            return;
        }
        ShowLoadingScreen("", "", Localization.Tr("Recording"));

        // Hide the menu (unfreeze + capture mouse) so the loading screen owns the screen during the blocking load.
        EnterMatchView();

        var net = new VortexArena.Game.Net.NetGame
        {
            Name = "Replay",
            ProcessMode = ProcessModeEnum.Always, // the hosted replay server keeps ticking under the pause menu
        };
        // Reuse MenuState.SharedAssets so replays never duplicate ~1.8 GB of weapon/player/map textures into a throwaway AssetLoader.
        net.ConfigureReplay(replay, ResolvePlayerName(), MenuState.Vfs, MenuState.Cvars, hostPort, MenuState.SharedAssets);
        net.LoadingScreen = _loadingScreen;
        net.DismissLoadingScreen = DismissLoadingScreen;
        net.OnConnectionFailed = reason => HandleConnectionFailed(net, reason, demoPath);
        WireConsoleToNet(net);
        _netGame = net;

        await WaitForFramePainted();
        if (_netGame != net) return; // abandoned: TeardownGame was called while we awaited

        AddChild(net);
    }

    /// <summary>
    /// Join a stock Xonotic server in legacy compatibility mode (planning/specs/legacy-compat.md): the
    /// legacy-mode counterpart of <see cref="ConnectToServer"/>, with the same lifecycle - tear down what is
    /// running, show the loading screen, hide the menu, build the match node, and add it to the tree once
    /// the loading screen has been painted. The node is a <see cref="VortexArena.Game.Legacy.LegacyGame"/>
    /// rather than a NetGame: a second client stack (the DarkPlaces protocol and the server's own client
    /// program on a QuakeC VM) that shares none of the native one's state.
    ///
    /// <para>It needs Xonotic's game data, named by the <c>legacy_xonotic_data</c> cvar (or
    /// <c>--legacy-data</c>). Without it the join fails here, immediately, with a message that names the
    /// setting - the same failure path a refused connection takes.</para>
    /// </summary>
    public void ConnectToLegacyServer(string address)
    {
        if (!string.IsNullOrWhiteSpace(address))
        {
            _lastConnectAddress = address.Trim();
            _lastConnectWasLegacy = true;
        }
        Game.Menu.Vortex.VxServers.Remember(address);
        StartLegacySession(address, null);
    }

    private void ReconnectToLastServer()
    {
        if (string.IsNullOrWhiteSpace(_lastConnectAddress))
        {
            _console.Print("reconnect: no previous server to reconnect to.");
            return;
        }
        if (_lastConnectWasLegacy)
            ConnectToLegacyServer(_lastConnectAddress);
        else
            ConnectToServer(_lastConnectAddress);
    }

    private (string Host, int Port, int? FallbackPort)? ResolveRconTarget()
    {
        if (_netGame is not null)
        {
            if (_netGame.LocalRconPort is int localPort)
                return ("127.0.0.1", localPort, null);
            string host = string.IsNullOrWhiteSpace(_netGame.ConnectedHost) ? "127.0.0.1" : _netGame.ConnectedHost;
            int gamePort = _netGame.ConnectedPort > 0 ? _netGame.ConnectedPort : Net.NetGame.DefaultPort;
            return (host, gamePort + 1, gamePort);
        }
        if (_legacyGame is { IsLocal: false } legacy && !string.IsNullOrWhiteSpace(legacy.Address))
        {
            if (Game.Legacy.LegacyGame.TryParseAddress(legacy.Address, out string host, out int port))
                return (host, port, null);
            return (legacy.Address, 26000, null);
        }
        return null;
    }

    /// <summary>
    /// Start a LOCAL Xonotic game (planning/specs/legacy-compat.md LC-12): Xonotic's server program
    /// (progs.dat) hosted in this process - on its own thread unless <c>legacy_server_thread 0</c> - with its
    /// client program joining it through two in-process queues, as DarkPlaces connects a listen server's own
    /// player through its loopback driver. <c>--legacy-map</c>, the <c>legacy_map</c> console command, and
    /// Xonotic's own menu (Singleplayer, Multiplayer - Create) all end here. No socket is opened unless
    /// <c>legacy_listen</c> asks for one, and nothing is ever announced to a master server.
    /// </summary>
    public void StartLegacyLocalGame(string map, string? gametype = null, int? bots = null)
    {
        // SV_Map_f: whatever is running ends first. Before the request is built, because a session on the
        // Xonotic menu's console puts that console's cvars back to the player's values when it ends, and the
        // new server is to get the player's settings, not what the last server's client program had set.
        VortexArena.Legacy.Local.LegacyLocalGameRequest? running = _legacyGame?.LocalGame;
        TeardownGame();
        // A local Xonotic game in DarkPlaces is three programs: the menu program is what shows the Join /
        // Spectate dialog when the level is entered, the team selection, and the menu Escape opens. So it is
        // started too (legacy_local_menu 0 leaves it out: the game then runs with the native pause menu).
        if (_legacyMenu is null && MenuState.Cvars.GetFloat(Game.Legacy.LegacyLocalGames.MenuCvar) != 0)
            StartLegacyMenu();
        if (Game.Legacy.LegacyLocalGames.BuildRequest(map, gametype, bots, _legacyMenu, running, MenuState.Cvars, out string problem) is { } request)
            StartLegacySession("local game on " + map, request);
        else
            HandleLegacyConnectionFailed(null, problem, "local game on " + map);
    }

    /// <summary>"map x", "changelevel x", "restart", "maps" as a listen server's console reads them
    /// (<see cref="VortexArena.Game.Legacy.LegacyLocalGames.HandleMapCommand"/>). True if the line was one of them.</summary>
    private bool HandleLegacyMapCommand(string line) =>
        Game.Legacy.LegacyLocalGames.HandleMapCommand(line, _legacyMenu, _legacyGame, MenuState.Cvars,
            map => StartLegacyLocalGame(map), _console.Print);

    private async void StartLegacySession(string address, VortexArena.Legacy.Local.LegacyLocalGameRequest? local,
        string? demo = null, VortexArena.Formats.Vfs.VirtualFileSystem? demoFiles = null, bool timedemo = false)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            Log.Warn("[Shell] legacy_connect: empty address.");
            return;
        }
        string dataDir;
        if (demoFiles is not null)
            dataDir = DataPaths.Resolve(DataPath);
        else if (!Game.Legacy.LegacyData.TryResolve(MenuState.Cvars, out dataDir, out string problem,
            requiredFile: local is not null ? "progs.dat" : null))
        {
            HandleLegacyConnectionFailed(null, problem, address);
            return;
        }
        string action = demo is not null
            ? $"playing {address}"
            : local is null ? $"connecting to {address}" : $"starting a {address}";
        Log.Info($"[Shell] {action} (legacy compatibility mode; data {dataDir}).");
        TeardownGame();
        if (local is not null) ShowLoadingScreen(local.Map, local.GameType ?? "");
        else if (demo is not null) ShowLoadingScreen("", "", Localization.Tr("Recording"));
        else ShowLoadingScreenFor(address);
        EnterMatchView();

        var legacy = new Game.Legacy.LegacyGame
        {
            Name = "LegacyClient",
            // Like NetGame: the connection has to keep pumping while the pause menu has the tree paused.
            ProcessMode = ProcessModeEnum.Always,
            Address = address,
            DataDirectory = dataDir,
            // Read-only: the session copies the player's own settings out of it (LegacyPlayerCvars), follows them
            // while it runs, and keeps its own store for everything the server and its program set.
            PlayerCvars = MenuState.Cvars,
            LoadingScreen = _loadingScreen,
            DismissLoadingScreen = DismissLoadingScreen,
            UiHasFocus = () => _paused || _menu.IsOpen || Game.Hud.ChatPrompt.IsOpen
                || Client.ScreenshotCommentPrompt.IsOpen || _legacyMenu is { HasKeys: true },
            ToggleMenu = HandleToggleMenu,
            // Started from Xonotic's own menu: the session runs on that menu's console (null otherwise).
            Menu = _legacyMenu,
            // messagemode / messagemode2 are engine commands in DarkPlaces: the chat line is the shell's.
            OpenChat = team => OpenChatPrompt(team),
            // A local game: the session hosts the server too. Null for a join.
            LocalGame = local,
            DemoPath = demo,
            DemoFiles = demoFiles,
            Timedemo = timedemo,
            MapCommand = HandleLegacyMapCommand,
            // A level change (match end, vote, changelevel) puts the loading screen back up.
            ShowLoadingScreen = map => { ShowLoadingScreen(map, cancel: "Leave the match"); return _loadingScreen; },
        };
        // The standalone Xonotic client has no menu.dat. Route its CSQC Welcome (Join!/Spectate)
        // and TeamSelect requests to the native dialogs; the original Uid2Name vote stays on the HUD.
        legacy.NativeMenuCommand = (verb, name, args) =>
        {
            if (_legacyGame != legacy) return; // a disconnected session cannot open a late dialog
            if (verb == "directmenu")
                OpenMenuDialog(name, args, resumeOnClose: true);
            else if (verb == "closemenu")
                CloseMenuDialog(name, args);
        };
        legacy.ConnectionFailed = reason => HandleLegacyConnectionFailed(legacy, reason, address);
        legacy.Disconnected = () =>
        {
            if (legacy != _legacyGame) return;
            if (demo is not null && demoFiles is null)
            {
                // A recording played from the command line ends the run with it (a measurement, not a visit to
                // the menu - whose server list would go and ask the master servers).
                Log.Info("[Shell] the demo ended; exiting.");
                TeardownGame();
                GetTree().Quit();
                return;
            }
            ReturnToMainMenu();
        };
        legacy.ConsolePrint += line => _console.Print(VortexArena.Engine.Console.ChatFormatting.ToConsoleLine(line),
            VortexArena.Engine.Console.ChatFormatting.ParseMessage(line).IsChatMask
                ? VortexArena.Common.Diagnostics.ConsoleChannel.Chat
                : VortexArena.Common.Diagnostics.ConsoleChannel.Legacy);
        _legacyGame = legacy;

        await WaitForFramePainted();
        if (_legacyGame != legacy) return; // abandoned: TeardownGame was called while we awaited

        AddChild(legacy);
    }

    /// <summary>The legacy-mode twin of <see cref="HandleConnectionFailed"/>: same rules, same dialog.
    /// <paramref name="legacy"/> is null for a failure before any session existed (no game data configured).</summary>
    private void HandleLegacyConnectionFailed(VortexArena.Game.Legacy.LegacyGame? legacy, string reason, string target)
    {
        if (legacy is not null && legacy != _legacyGame)
            return; // superseded by a newer match

        if (IsUnattended)
        {
            Log.Severe($"[Shell] legacy connection to '{target}' failed: {reason}; exiting (nothing here can prompt).");
            // Close the socket before the tree goes down, so the server sees a disconnect rather than a timeout.
            TeardownGame();
            VortexArena.Main.Quit(GetTree(), 1);
            return;
        }

        Log.Warn($"[Shell] legacy connection to '{target}' failed: {reason}");
        ReturnToMainMenu();
        if (_legacyMenu is not null)
            _legacyMenu.ShowNotice($"The connection to {target} failed: {reason}");
        else
            ShowConnectionFailed(target, reason);
    }

    /// <summary>
    /// Start Xonotic's own menu program (menu.dat hosted on the QuakeC VM, planning/specs/legacy-compat.md
    /// LC-12) in place of the native front end: <c>--legacy-menu</c>, or the <c>legacy_menu</c> console
    /// command. The native menu is hidden, not torn down, and comes back when the Xonotic menu is closed
    /// (<c>legacy_menu 0</c>) or cannot run. Nothing of the native configuration is read or written by it.
    /// </summary>
    public void StartLegacyMenu()
    {
        if (_legacyMenu is not null)
            return;
        if (!Game.Legacy.LegacyData.TryResolve(MenuState.Cvars, out string dataDir, out string problem,
            requiredFile: "menu.dat"))
        {
            Log.Warn($"[Shell] legacy_menu: {problem}");
            _console.Print(problem);
            if (IsUnattended && BootLegacyMenu)
                VortexArena.Main.Quit(GetTree(), 1);
            return;
        }
        Log.Info($"[Shell] starting the Xonotic menu program (data {dataDir}).");
        TeardownGame();
        DismissLoadingScreen();
        _menu.Visible = false;
        _paused = false;
        SetTreePaused(false);
        MouseCapture.SetWantCapture(false);

        var menu = new Game.Legacy.LegacyMenu
        {
            Name = "LegacyMenu",
            DataDirectory = dataDir,
            ConsolePrint = line => _console.Print(line, VortexArena.Common.Diagnostics.ConsoleChannel.Legacy),
            ConnectRequested = ConnectToLegacyServer,
            DisconnectRequested = () => { if (_legacyGame is not null) ReturnToMainMenu(); },
            QuitRequested = () => GetTree().Quit(),
            ToggleConsole = () => _console.Toggle(),
            // "map x" from Singleplayer or Multiplayer - Create, and changelevel / restart for a running one.
            StartLocalGame = HandleLegacyMapCommand,
        };
        menu.Failed = reason => StopLegacyMenu(reason);
        _legacyMenu = menu;
        AddChild(menu);
    }

    /// <summary>Close Xonotic's menu program and show the native menu again. <paramref name="reason"/> is why
    /// it could not go on (shown to the player), or null when it was simply asked to close.</summary>
    private void StopLegacyMenu(string? reason)
    {
        if (_legacyMenu is not { } menu)
            return;
        TeardownGame();              // a session on its console goes first: it shares that console
        _legacyMenu = null;
        menu.Shutdown();
        menu.QueueFree();
        if (reason is not null && IsUnattended)
        {
            Log.Severe($"[Shell] the Xonotic menu stopped: {reason}; exiting (nothing here can prompt).");
            VortexArena.Main.Quit(GetTree(), 1);
            return;
        }
        ReturnToMainMenu();
        if (reason is not null)
            ShowConnectionFailed("Xonotic menu", reason);
    }

    /// <summary>
    /// Pick the UDP port the listen server will bind. Godot's ENet binds with address reuse, so a taken port
    /// "binds" anyway and the self-connect then hangs on the loading screen forever (the packets go to whoever
    /// bound first — e.g. a DarkPlaces client, which also defaults to 26000). So probe first: the desired port
    /// if free; otherwise auto-increment up to <see cref="HostPortScanLimit"/> — unless the port was pinned via
    /// <c>--port</c> (<see cref="BootPortExplicit"/>), which must be honoured exactly. Returns -1 (with the
    /// error already logged) when no port is usable.
    /// </summary>
    private int ResolveHostPort()
    {
        if (VortexArena.Game.Net.NetTransport.Server.IsPortFree(BootPort))
            return BootPort;

        if (BootPortExplicit)
        {
            Log.Severe($"[Shell] UDP {BootPort} (--port) is already in use by another program — " +
                      "close it or pick a different --port.");
            return -1;
        }

        // A DEDICATED server never moves. Its port is half of the address players connect to and the
        // browser advertises, so quietly hosting on 26001 does not rescue the server — it strands it,
        // running and healthy at an address nobody was told about, which is a worse failure than not
        // starting because nothing reports it. Auto-increment is a LISTEN-server convenience (somebody
        // is sitting there, and the game they wanted is the game they get); a dedicated host has an
        // operator instead, and an operator can be told.
        if (VortexArena.Game.Net.NetGame.DedicatedRequested)
        {
            Log.Severe($"[Shell] UDP {BootPort} is already in use, and a dedicated server will not move to " +
                       "another port — free it, or pass --port <n> to host somewhere else deliberately.");
            return -1;
        }

        for (int candidate = BootPort + 1; candidate <= HostPortScanLimit; candidate++)
        {
            if (VortexArena.Game.Net.NetTransport.Server.IsPortFree(candidate))
            {
                Log.Warn($"[Shell] UDP {BootPort} is in use by another program — hosting on {candidate} instead.");
                return candidate;
            }
        }

        Log.Severe($"[Shell] no free host port: UDP {BootPort}..{HostPortScanLimit} are all in use.");
        return -1;
    }

    /// <summary>
    /// Host a LISTEN SERVER for the chosen config — boot a <see cref="VortexArena.Server.GameWorld"/> + a
    /// <see cref="VortexArena.Game.Net.ServerNet"/> in-process (filled with the config's bots), then self-connect a
    /// networked client to 127.0.0.1. This is the "Create Game" / <c>map</c> path, and also the boot path for
    /// <c>--map</c> (a 0-bot listen server — the consolidated local-match path). Reuses the menu's shared VFS + cvar store.
    /// </summary>
    public async void StartListenServer(MatchConfig config)
    {
        Log.Info($"[Shell] hosting listen server: {config}");
        TeardownGame(); // frees our own previous server's port before the probe below
        int hostPort = ResolveHostPort();
        if (hostPort < 0)
        {
            // No bindable port (a pinned --port is taken, a dedicated server's port is taken, or the whole
            // scan range is busy). ResolveHostPort has already logged which.
            //
            // Unattended runs EXIT rather than showing this. A dedicated server or a headless run has no
            // player to read a modal and no input to dismiss one, so the dialog branch would leave the
            // process alive, idle, and sitting on a menu nobody can see — a hang where a supervisor needs a
            // failure. Exit 2 is the code docs/RUNNING.md (DS-4) already documents for "UDP port in use";
            // until now nothing implemented it, so systemd Restart=on-failure had nothing to act on.
            if (IsUnattended)
            {
                Log.Severe("[Shell] cannot host without a port; exiting (DS-4 exit 2 = UDP port in use).");
                VortexArena.Main.Quit(GetTree(), HostPortInUseExit);
                return;
            }

            // Interactive: surface it the same way a failed connect does — back to the menu with a visible
            // reason, not a silent no-op.
            ReturnToMainMenu();
            ShowConnectionFailed(config.Map ?? "",
                BootPortExplicit
                    ? $"UDP port {BootPort} is already in use. Close the other program, or host on a different --port."
                    : $"No free network port ({BootPort}–{HostPortScanLimit}) was available to host on.");
            return;
        }
        ShowLoadingScreen(config.Map ?? "", string.IsNullOrWhiteSpace(config.Gametype) ? "dm" : config.Gametype);

        // Hide the menu (and unfreeze) NOW so the loading screen is the only thing on screen during the blocking
        // load, not the menu frozen behind it. The cursor stays free until the player spawns.
        EnterMatchView();

        // Pass selections before gametype activation, particularly Race's qualifying clock setup.
        var matchOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
        if (config.TimeLimit > 0) matchOverrides["timelimit"] = config.TimeLimit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (config.FragLimit > 0) matchOverrides["fraglimit"] = config.FragLimit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (name, value) in matchOverrides)
            if (!CommandLineCvars.ContainsKey(name))
                MenuState.Cvars.Set(name, value); // keep the menu's selection available for later map changes
        foreach (string name in new[] { "timelimit_override", "fraglimit_override", "leadlimit_override",
                     "g_race_teams", "g_race_laps_limit", "g_race_qualifying_timelimit_override", "g_tdm_teams_override" })
            if (MenuState.Cvars.WasSetByUser(name))
                matchOverrides[name] = MenuState.Cvars.GetString(name);
        PointLimitSettings.For(config.Gametype)?.CopyHostOverrides(MenuState.Cvars, matchOverrides);
        foreach (var (name, value) in CommandLineCvars)
            if (IsPinnedMapCvar(name))
                matchOverrides[name] = value;
        // QC menu_loadmap_prepare runs `maxplayers <n>` just before the map loads (commands.cfg:114). Same moment
        // here: the NetGame below adopts the pending count as it starts. 0 = the caller expressed no preference
        // (a CLI/campaign boot), so whatever the config tree or --maxplayers chose stands.
        if (config.Slots > 0) VortexArena.Common.Config.ServerSlots.Set(config.Slots);

        var net = new VortexArena.Game.Net.NetGame
        {
            Name = "ListenServer",
            ForgeTrialModel = config.ForgeTrialModel,
            ProcessMode = ProcessModeEnum.Always, // the hosted server must keep ticking under the pause menu
        };
        net.ConfigureListenServer(
            map: config.Map ?? "",
            gametype: string.IsNullOrWhiteSpace(config.Gametype) ? "dm" : config.Gametype,
            botCount: config.BotCount,
            botSkill: config.BotSkill,
            port: hostPort,
            playerName: ResolvePlayerName(),
            serverName: MenuState.Cvars.GetString("hostname") is { Length: > 0 } hn ? hn : "Vortex Arena Listen Server",
            vfs: MenuState.Vfs,
            cvars: MenuState.Cvars,
            campaignName: config.CampaignId ?? "",   // non-empty → the server boots this as a campaign level
            campaignIndex: config.CampaignIndex,
            sharedAssets: MenuState.SharedAssets,   // persist the model/sound/material caches across maps & servers
            matchLimitOverrides: matchOverrides,
            portMayMove: !BootPortExplicit);
        net.LoadingScreen = _loadingScreen;
        net.DismissLoadingScreen = DismissLoadingScreen;
        net.OnConnectionFailed = reason => HandleConnectionFailed(net, reason, config.Map ?? "");
        WireConsoleToNet(net);
        _netGame = net;

        // Wait for the loading screen to actually be PAINTED before kicking off the blocking map load.
        await WaitForFramePainted();
        if (_netGame != net) return; // abandoned: TeardownGame was called while we awaited

        AddChild(net);
    }

    private static bool IsPinnedMapCvar(string name) =>
        VortexArena.Server.GameWorld.IsMatchLimitCvar(name) || MapTempDirective.IsGameplaySetting(name);

    /// <summary>
    /// Yield until the GPU has actually painted a frame (so any UI changes — e.g. the loading screen —
    /// are on screen before we hand control back to a synchronous, blocking caller). Uses
    /// <c>RenderingServer.frame_post_draw</c>, which fires after the renderer submits the frame.
    /// Falls back to two <see cref="SceneTree.ProcessFrame"/> ticks under <c>--headless</c>: the
    /// RenderingServer singleton still EXISTS there (dummy renderer), but the main loop never calls
    /// <c>RenderingServer.draw()</c> when no window can draw — so <c>frame_post_draw</c> never fires
    /// and awaiting it would hang the boot forever (the old "headless --host never loads the map" bug).
    /// </summary>
    private async System.Threading.Tasks.Task WaitForFramePainted()
    {
        var rs = RenderingServer.Singleton;
        if (rs is not null && DisplayServer.GetName() != "headless")
        {
            // Two cycles to be safe: the first may resume during the same iteration that scheduled the
            // await (depending on where in the main loop we were called from); the second is a guaranteed
            // post-draw fence.
            await ToSignal(rs, RenderingServer.SignalName.FramePostDraw);
            await ToSignal(rs, RenderingServer.SignalName.FramePostDraw);
        }
        else
        {
            // Headless: nothing is ever painted. Two process_frame ticks at least flushes one full iteration.
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    /// <summary>The local player's display name (QC <c>_cl_name</c>/<c>name</c> cvar), defaulting to "player".</summary>
    private static string ResolvePlayerName()
    {
        string n = MenuState.Cvars.GetString("_cl_name");
        if (string.IsNullOrWhiteSpace(n)) n = MenuState.Cvars.GetString("name");
        return string.IsNullOrWhiteSpace(n) ? "player" : n;
    }

    /// <summary>Hide the menu and unfreeze the tree for a match that is about to load. The cursor is left FREE:
    /// this runs at the START of the load (the loading screen is the only thing on screen), and capturing the
    /// pointer for a whole windowed map-load would trap it off-screen. NetGame grabs the cursor for mouse-look the
    /// frame the local player actually spawns (its per-frame reassert, gated on the loading screen closing).</summary>
    private void EnterMatchView()
    {
        _menu.Visible = false;
        _paused = false;
        SetTreePaused(false);
        MouseCapture.SetWantCapture(false);
    }

    // -------------------------------------------------------------------------------------------------
    //  Loading screen (DP SCR_DrawLoadingScreen)
    // -------------------------------------------------------------------------------------------------

    /// <summary>The loading screen for joining a server: what the server list knows about it, until it speaks for itself.</summary>
    private void ShowLoadingScreenFor(string address)
    {
        ServerEntry? s = Game.Menu.Vortex.VxServers.Known().FirstOrDefault(e => e.Address == address && e.Queried);
        if (s is null) ShowLoadingScreen("", "", address, cancel: "Cancel join");
        else ShowLoadingScreen(s.Map, s.Gametype, Game.Menu.Vortex.VxServers.Name(s), cancel: "Cancel join");
        if (s is null || _loadingScreen is null) return;
        _loadingScreen.Ping = s.Ping;
        if (s.MaxPlayers > 0) _loadingScreen.ServerNote = string.Format(Localization.Tr("{0} of {1} players"), s.Humans, s.MaxPlayers);
    }

    /// <summary>Show the loading screen on a high CanvasLayer above the HUD, before a match enters the tree.</summary>
    private void ShowLoadingScreen(string map, string gametype = "", string server = "", string cancel = "Cancel")
    {
        DismissLoadingScreen();

        LoadingScreen screen = _loadingScreen = new LoadingScreen { CancelLabel = cancel };
        if (!IsUnattended)
            screen.CancelRequested = () => Callable.From(() => { if (_loadingScreen == screen) CancelLoading(); }).CallDeferred();
        _loadingScreen.UpdateProgress(0f, "Loading");
        _loadingScreen.Describe(map, gametype, server);

        // CanvasLayer above everything (same layer 100 the old black connect overlay used)
        _loadingLayer = new CanvasLayer { Name = "LoadingLayer", Layer = 100 };
        _loadingLayer.AddChild(_loadingScreen);
        AddChild(_loadingLayer);
    }

    /// <summary>Tear down the loading screen layer (idempotent).</summary>
    internal void DismissLoadingScreen()
    {
        if (_loadingLayer is not null && GodotObject.IsInstanceValid(_loadingLayer))
        {
            _loadingLayer.QueueFree();
        }
        _loadingLayer = null;
        _loadingScreen = null;
    }

    // -------------------------------------------------------------------------------------------------
    //  Console ↔ match wiring
    // -------------------------------------------------------------------------------------------------

    /// <summary>Point a freshly-created match's input + console-output hooks at the shared console: bound keys run
    /// one-shot commands through the shared interpreter, and the server's console replies print in the overlay.</summary>
    private void WireConsoleToNet(VortexArena.Game.Net.NetGame net)
    {
        net.RunCommand = MenuState.Interp!.ExecuteLine;
        net.ConsolePrint += _console.Print;
        net.ConsoleChat += line => _console.Print(line, VortexArena.Common.Diagnostics.ConsoleChannel.Chat);
        net.OnMatchWelcome = (data, show) =>
        {
            if (_netGame != net)
                return;
            _welcome = data;
            if (_menu.Current is DialogWelcome dialog)
                dialog.SetData(data);
            // A replay has no match to join: its Join!/Spectate briefing would only cover the recording.
            if (show && !net.IsReplay)
                OpenMenuDialog("Welcome", [], resumeOnClose: true);
        };
        if (BootRelay)
            return; // Shell.Relay follows the next buffered stream instead of starting a new match.
        net.ReplayRequested += StartOpenedReplay;
        // A listen-server changelevel (map/gotomap/rotation) reboots the server on the new map, preserving the
        // mode + bots — and, on a campaign auto-advance (win → next level), the campaign id + index so the next
        // level comes up in campaign mode. The event is emitted deferred by NetGame, so this restart runs at idle.
        net.MapChangeRequested += (map, gametype, bots, skill, campId, campIdx) =>
            StartListenServer(new MatchConfig
            {
                Map = map, Gametype = gametype, BotCount = bots, BotSkill = skill,
                CampaignId = campId, CampaignIndex = campIdx,
            });
    }

    /// <summary>
    /// DP <c>map</c>/<c>changelevel</c>: while a listen server is running, change to <paramref name="map"/> keeping
    /// the current gametype + bot fill (routed through the server's deferred change-level path); at the menu (no
    /// match), start a fresh listen server on it. A pure <c>--connect</c> client has no local server to changelevel
    /// (the real server owns the map), so this no-ops there.
    /// </summary>
    private void ChangeLevel(string map) => ChangeLevel(map, null);

    /// <param name="gametype">Gametype to switch to, or null to keep the current one.</param>
    private void ChangeLevel(string map, string? gametype)
    {
        if (string.IsNullOrWhiteSpace(map))
            return;
        if (_netGame is { ServerWorld: not null })
            _netGame.RequestMapChange(map, gametype);                        // in a match → server-side changelevel
        else if (_netGame is null)
            StartListenServer(new MatchConfig { Map = map, Gametype = gametype ?? "dm" });
    }

    /// <summary>
    /// <c>editor [map]</c> — the map editor as a destination, alongside <c>map</c> and <c>devmap</c>.
    ///
    /// With no argument it re-hosts the map already running, which is the point: you are looking at
    /// something you want to change, and getting to the editor should not mean quitting to the menu and
    /// starting over. The gametype rides the same changelevel path every map switch uses.
    /// </summary>
    private void EditorMap(string map)
    {
        string target = !string.IsNullOrWhiteSpace(map) ? map!
            : _netGame?.CurrentMap ?? BootMap ?? "";
        if (string.IsNullOrWhiteSpace(target))
        {
            _console.Print("editor: no map running — use `editor <map>`.");
            return;
        }
        // Open only something that exists: an installed map, or one saved from the editor (editor_save <name>
        // writes a .vmap that may have no compiled bsp). A misspelt name used to come up as an empty flat floor
        // with no document, which reads as the editor being broken rather than the name being wrong. Checked
        // against the live search path, so a pack added with fs_rescan is openable at once.
        var vfs = Menu.MenuState.Vfs;
        string? error = VortexArena.Common.Menu.InstalledMaps.EditorOpenError(target,
            stem => vfs is null || vfs.Exists($"maps/{stem}.bsp") || vfs.Exists($"maps/{stem}.vmap"),
            stem => Vmap.VmapService.FindPackage(stem) is not null);
        if (error is not null)
        {
            _console.Print(error);
            return;
        }
        ChangeLevel(VortexArena.Common.Menu.InstalledMaps.Stem(target), "editor");
    }

    /// <summary>
    /// The console's gameplay-command router: run <paramref name="line"/> on the in-process listen-server world
    /// as a CLIENT command (so kill/say/team act on the local player) and return its output. Returns null when
    /// there is no local world (a pure <c>--connect</c> client or no match) so the console falls back to the
    /// remote string-command channel.
    /// </summary>
    private string? LocalRouteCommand(string line)
    {
        // T47 integration wire-up: the listen-server operator's in-game console is the HOST, so it runs as the
        // server console (isServerConsole: true) — without this flag the new client-command privilege gate would
        // reject the host's own kick/map/set/endmatch/etc. (a regression vs pre-T47). caller stays LocalServerPlayer
        // so kill/say/team still act on the host's player; the remote-client path (ServerNet.cs) stays gated.
        // WS1: routed through NetGame so the execute takes the sim gate when sv_threaded is on — a bare
        // Commands.Execute here mutated the worker-owned world from the main thread (`kill` mid-bot-combat).
        if (_netGame is null && _legacyGame is { IsLocal: true, Ended: false } legacyLocal)
        {
            // A local Xonotic game: the line is for Xonotic's console, where server commands (sv_cmd, kick,
            // changelevel, restart; endmatch and the rest through Xonotic's own aliases) go to the local server
            // and anything else unknown goes to it as the player's own command, as on a DarkPlaces listen server.
            legacyLocal.ConsoleCommand(line);
            return "";
        }
        return _netGame?.ExecuteHostConsoleCommand(line);
    }

    /// <summary>
    /// Fallback for the console's gameplay-command router when there is no in-process server: forward to the
    /// connected remote server (DP <c>clc_stringcmd</c>) on a pure <c>--connect</c> client, otherwise PRINT a
    /// hint so the user gets feedback instead of silent acceptance — the menu has no live game to route to,
    /// but the cvar/exec/bind side of the console always processes regardless.
    /// </summary>
    private void RouteRemoteCommand(string line)
    {
        if (_netGame is not null)
            _netGame.SendStringCommand(line);
        // A legacy session has a console of its own (its own cvars and aliases, Xonotic's): a typed line the
        // shared interpreter did not claim runs there, and what THAT does not know goes to the server, as
        // DarkPlaces forwards it. `cmd <text>` is a command of that console and sends the text as it stands.
        else if (_legacyGame is not null)
            _legacyGame.ConsoleCommand(line);
        // Xonotic's own menu has a console too (Xonotic's cvars, aliases and binds): a line the shared
        // interpreter did not claim runs there.
        else if (_legacyMenu is not null)
            _legacyMenu.ConsoleCommand(line);
        else
            VortexArena.Common.Diagnostics.Log.Help($"\"{line}\": no server — start a match (`map <name>`) or `connect <addr>` first.");
    }

    private void RegisterWeaponConsoleCommands()
    {
        var interp = MenuState.Interp!;
        interp.RegisterCommand("impulse", args =>
        {
            if (args.Count < 2 || !int.TryParse(args[1], System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int imp) || imp <= 0)
            {
                _console.Print("usage: impulse <number>");
                return;
            }
            if (_netGame is { } ng)
            {
                if (!ng.TryQueueImpulse(imp, fromConsole: true))
                    _console.Print("impulse requires an active player client.");
            }
            else if (_legacyGame is not null)
                _legacyGame.ConsoleCommand($"impulse {imp}");
            else
                _console.Print("Not in a match.");
        }, "send a client impulse number (weapon switch, reload, drop, etc.)");

        foreach ((string name, string help) in WeaponImpulses.ConsoleCommandNames())
        {
            string cmdName = name;
            interp.RegisterCommand(cmdName, _ =>
            {
                if (_netGame is { } ng)
                {
                    int cycling = (int)MenuState.Cvars.GetFloat("cl_weaponpriority_useforcycling");
                    int imp = WeaponImpulses.CommandToImpulse(cmdName, cycling);
                    if (imp > 0)
                        ng.TryQueueImpulse(imp, fromConsole: true);
                }
                else if (_legacyGame is not null)
                    _legacyGame.ConsoleCommand(cmdName);
                else
                    _console.Print("Not in a match.");
            }, help);
        }
    }
}
