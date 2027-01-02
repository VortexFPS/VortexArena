using System;
using System.Runtime.InteropServices;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Gameplay;
using VortexArena.Game;
using VortexArena.Game.Net;

namespace VortexArena;

/// <summary>
/// Boot scene for the VortexArena Godot host. Prints the discovered registries (proving the C# libraries
/// load) and then launches the walkable <see cref="GameDemo"/> — which boots the gameplay/engine facade
/// and drives the ported player movement. This will grow into the real client/server bootstrap
/// (see planning/legacy/todo/phase-2..3).
/// </summary>
public partial class Main : Node
{
    public Main()
    {
        // Godot 4.6 instantiates Main.tscn, then starts Movie Maker, THEN calls _Ready. --resolution
        // sets only the window: Main::start reads the movie dimensions separately from ProjectSettings.
        // Change them in memory in the render child only, before it can crop/resize every frame.
        if (string.IsNullOrEmpty(Godot.Engine.GetWriteMoviePath()))
            return;
        string[] args = OS.GetCmdlineArgs();
        int at = Array.IndexOf(args, "--capture-size");
        if (at < 0 || at + 1 >= args.Length || Array.IndexOf(args, VortexArena.Net.Capture.CaptureCommandLine.FlagJob) < 0
            || !VortexArena.Net.Capture.CaptureSize.TryParse(args[at + 1], out var size, out _) || size.IsWindowSize)
            return;
        ProjectSettings.SetSetting("display/window/size/viewport_width", size.Width);
        ProjectSettings.SetSetting("display/window/size/viewport_height", size.Height);
        ProjectSettings.SetSetting("display/window/size/window_width_override", size.Width);
        ProjectSettings.SetSetting("display/window/size/window_height_override", size.Height);
    }

    public override void _Ready()
    {
        // C1: bias the GC toward low frame-pause latency for the interactive client — SustainedLowLatency defers
        // BLOCKING Gen2 collections (deferring the long pauses, not all collection), the right mode for a render
        // loop. Gated to the windowed client: a headless/dedicated host keeps the default latency mode (a
        // long-running server favours bounded memory + throughput over per-frame pauses). The GC FLAVOR
        // (workstation + concurrent) is pinned in VortexArena.csproj. Set first so it spans the whole session.
        if (DisplayServer.GetName() != "headless" && !VortexArena.Common.HostThreads.Browser)
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;

        // Route the C# log facade (lib/log.qh successor, VortexArena.Common.Diagnostics.Log) to Godot's console so
        // every LOG_INFO/WARN/TRACE/DEBUG/SEVERE/FATAL is visible in the editor Output panel + the player
        // console — the verbosity gate is the `developer` cvar (set developer 1 → trace, 2 → debug). Wired
        // first so even boot-time logging lands. Faults (Fatal/Severe) go through GD.PushError so they also
        // register in the editor's Debugger → Errors dock; the rest render with GD.PrintRich, colour-tinted by
        // level (and any Quake `^` colour codes translated to BBCode) via Log.ToBBCode. An exported game has no
        // Output panel, and its terminal or log file shows the escaped `[lb]` as it is, so it prints plain text.
        // Single Godot process =
        // single tag; "client" (a listen server shares this process — a future dedicated server would set
        // "server").
        Log.Program = "client";
        bool outputPanel = OS.HasFeature("editor");
        Log.Sink = (level, line) =>
        {
            if (level is LogLevel.Fatal or LogLevel.Severe)
                GD.PushError(Log.StripColors(line));       // real fault → Errors dock + stderr/Output
            else if (outputPanel)
                GD.PrintRich(Log.ToBBCode(level, line));   // colour-tinted, leveled output in the Output panel
            else
                GD.Print(Log.StripColors(line));
        };

        // Build the weapon/item/mutator/gametype catalogs by scanning the loaded assemblies
        // (reflection bootstrap; the source generator will replace this at compile time — ADR-0003).
        GameRegistries.Bootstrap();

        // Register the dynamic map/scene colour-tint global shader parameters (VortexArena.Game.WorldTint).
        // MUST happen before any world/skin shader that declares them compiles (i.e. before the first map loads),
        // else Godot rejects the unknown global and the surface fails to render — so it's done here, up front.
        WorldTint.EnsureRegistered();
        // [T65] The video capture's shader clock global (CaptureShaderTime), registered for the same reason: a render
        // child's rewritten shaders read it, and none may compile before it exists.
        VideoCaptureHook.EnsureShaderClockRegistered();

        // Always-on frame-time + GC hitch monitor (session-wide: menu + match). Self-driving; the on-screen
        // graph + hitch logging are gated by cl_frameprofiler (debug-default-on). Added early so it spans boot.
        AddChild(new VortexArena.Game.Client.FrameProfiler { Name = "FrameProfiler" });

        // Always-on: when Godot logs its light-culler "prepare_camera" error (a camera frustum it cannot
        // compute corners for), list every camera on the next frame. Session-wide so native matches, legacy
        // sessions and the menu are all covered. Nothing renders headless, so it is not added there.
        if (DisplayServer.GetName() != "headless")
            AddChild(new VortexArena.Game.Client.LightCullerErrorWatch { Name = "LightCullerErrorWatch" });

        // Boot banner through the new facade (a live end-to-end exercise of it): the summary at LOG_INFO
        // (always shown), the per-registry dump at LOG_TRACE — uncluttered at `developer 0`, and visible the
        // moment you `set developer 1`. Run with `developer 2` to also get DEBUG + source locations.
        Log.Info("=== VortexArena boot ===");
        Log.Info($"Weapons:   {Weapons.All.Count}");
        Log.Info($"Items:     {Items.All.Count}");
        Log.Info($"Mutators:  {Mutators.All.Count}");
        Log.Info($"GameTypes: {GameTypes.All.Count}");
        Log.Info($"Sounds:    {VortexArena.Common.Gameplay.Sounds.All.Count}");
        foreach (var w in Weapons.All)
            Log.Trace($"  weapon[{w.RegistryId}] {w.RegistryName} — {w.DisplayName}");

        string[] args = OS.GetCmdlineArgs();
        _traceLifecycle = Array.IndexOf(args, "--trace-lifecycle") >= 0;
        if (_traceLifecycle) TraceLifetime($"boot pid={System.Environment.ProcessId} display={DisplayServer.GetName()}");

        // `--bake-sdf <map.bsp> [-o out.psdf]` (planning/particles-dual-system.md §A.7): the headless SDF
        // compiler-side baker — reuses the §A.3 generator verbatim (zero drift vs the load-time output), writes
        // maps/<map>.psdf for the pk3, then quits. Runs before any game/menu boot.
        if (Array.IndexOf(args, VortexArena.Engine.Particles.SdfBakeCli.Flag) >= 0)
        {
            int code = VortexArena.Engine.Particles.SdfBakeCli.Run(args);
            Quit(GetTree(), code);
            return;
        }

        // [T65] Video capture (planning/specs/video-capture.md, docs/RUNNING.md "Video capture"): `--capture` /
        // `--capture-batch` make this process the capture RUNNER (no menu, no match: it relaunches the game once per
        // clip with Movie Maker on, then trims and transcodes); `--capture-job` marks such a relaunched RENDER CHILD,
        // which boots the replay as usual with the capture hook attached.
        // [T75] Camera-path scripts for --capture-script (runner and render child alike; see CinematicCapture).
        VortexArena.Net.Cinematic.CinematicCapture.Install(msg => GD.Print(msg));
        if (MaybeStartCapture(args))
            return;

        // `--net-loopback` runs the whole networked stack in-process (server+bot+client+render) — an
        // end-to-end exercise of the §2 netcode (auth handshake, delta snapshots, entity rendering, radar).
        if (Array.IndexOf(args, "--net-loopback") >= 0)
        {
            AddChild(new NetLoopback { Name = "NetLoopback" });
        }
        else
        {
            // The application shell: boots into the main menu front-end and owns the menu↔match lifecycle.
            // `--map <vpath>` boots straight into a no-net local match on that map, bypassing the menu (CI/dev/smoke).
            // `--model <name>` boots the no-net player-model viewer (turntable of models/player/<name>.iqm) for
            //   windowed visual-QA capture; pair with `--screenshot` (tools/visual-qa.sh drives the model sweep).
            // `--connect <addr>` joins a REAL networked server (host[:port], default 26000) — the full predicted
            //   client + render + camera + HUD (NetGame, client mode).
            // `--host [map]` boots a listen server (ServerNet on a GameWorld) and self-connects a networked client;
            //   pair with `--map`/`--gametype`/`--bots N` to pick the map / gametype / bot count.
            // `--gametype <short>` (e.g. dm/ctf/rc) selects the boot gametype — drives the per-gametype
            //   map-entity filter (which conditional walls appear); defaults to "dm".
            var shell = new Shell { Name = "Shell" };
            // `--data <dir>` overrides the asset root (default res://data). Mainly an escape hatch for
            // a packaged build whose data dir isn't beside the binary (ADR-0014: the exported default already
            // resolves exe-relative, so this is rarely needed) and for pointing a dev build at an external
            // gamedir. An absolute/user:// path here bypasses the res:// exe-relative resolution entirely.
            int d = Array.IndexOf(args, "--data");
            if (d >= 0 && d + 1 < args.Length)
                shell.DataPath = args[d + 1];
            int m = Array.IndexOf(args, "--map");
            if (m >= 0 && m + 1 < args.Length)
                shell.BootMap = args[m + 1];
            // `--model <name>` boots the no-net player-model viewer (visual-QA capture of one hero model from
            // several angles), parallel to `--map`. A bare name resolves to models/player/<name>.iqm.
            int mdl = Array.IndexOf(args, "--model");
            if (mdl >= 0 && mdl + 1 < args.Length)
                shell.BootModel = args[mdl + 1];
            // `--anim-lab <routine>` [+ `--anim-lab-csv <file>`]: run that model through a scripted movement routine
            // (PlayerMotionScript.Names) and quit. Add Godot's own `--write-movie out.avi --fixed-fps 60` to film it.
            int lab = Array.IndexOf(args, "--anim-lab"), labCsv = Array.IndexOf(args, "--anim-lab-csv");
            if (lab >= 0)
                shell.BootAnimLab = lab + 1 < args.Length && !args[lab + 1].StartsWith("--") ? args[lab + 1] : "run";
            if (labCsv >= 0 && labCsv + 1 < args.Length)
                shell.AnimLabCsv = args[labCsv + 1];
            shell.CheckModels = Array.IndexOf(args, "--check-models") >= 0;
            // `--menu-stage [shot]`: the frozen battle scene planned for behind the main menu (prototype). Extra
            // flags: `--menu-stage-capture <dir>` saves every shot and quits, `--menu-stage-def <file>` reads the
            // scene description from disk instead of the gamedir.
            int mst = Array.IndexOf(args, "--menu-stage");
            if (mst >= 0)
            {
                shell.BootMenuStage = mst + 1 < args.Length && !args[mst + 1].StartsWith("--") ? args[mst + 1] : "home";
                int msc = Array.IndexOf(args, "--menu-stage-capture"), msd = Array.IndexOf(args, "--menu-stage-def");
                if (msc >= 0 && msc + 1 < args.Length) shell.MenuStageCaptureDir = args[msc + 1];
                if (msd >= 0 && msd + 1 < args.Length) shell.MenuStageDefFile = args[msd + 1];
            }
            // `--capture-map-media <map> --capture-out <dir> [--capture-preview] [--capture-minimap]`: take the map's
            // 1080p preview and its minimap from above, and quit (docs/MAP-MEDIA-PIPELINE.md).
            int cmm = Array.IndexOf(args, "--capture-map-media");
            if (cmm >= 0)
            {
                int cmo = Array.IndexOf(args, "--capture-out");
                bool preview = Array.IndexOf(args, "--capture-preview") >= 0, minimap = Array.IndexOf(args, "--capture-minimap") >= 0;
                shell.BootMapMedia = new MapMediaCapturer
                {
                    Name = "MapMediaCapturer",
                    Map = cmm + 1 < args.Length && !args[cmm + 1].StartsWith("--") ? args[cmm + 1] : "",
                    OutDir = cmo >= 0 && cmo + 1 < args.Length ? args[cmo + 1] : "",
                    Preview = preview || !minimap,
                    Minimap = minimap || !preview,
                };
            }
            // `--playdemo <path>` boots straight into a demo replay (a ReplayMode listen server + free-fly
            // observer), bypassing the menu — the .xgd path is an OS path or a user://[demos/] relative name.
            int pd = Array.IndexOf(args, "--playdemo");
            if (pd >= 0 && pd + 1 < args.Length)
                shell.PlayDemoPath = args[pd + 1];
            int gt = Array.IndexOf(args, "--gametype");
            if (gt >= 0 && gt + 1 < args.Length)
                shell.BootGametype = args[gt + 1];
            int ms = Array.IndexOf(args, "--menu-screen");
            if (ms >= 0 && ms + 1 < args.Length)
                shell.DebugScreen = args[ms + 1];

            // `--camera-trace <scenario.json> <out.json>` (apparatus A2): boot the listen server on the scenario's
            // map, feed NetGame the scripted per-tick input, and dump the per-frame rendered camera + predicted
            // origin to out.json, then quit. Run with `--headless --fixed-fps 72` for a deterministic capture. The
            // scenario sets the map/gametype; we force a 0-bot listen server so nothing else perturbs the player.
            int ct = Array.IndexOf(args, "--camera-trace");
            if (ct >= 0 && ct + 2 < args.Length && CameraTrace.Configure(args[ct + 1], args[ct + 2]))
            {
                shell.BootMap = CameraTrace.Map;
                shell.BootGametype = CameraTrace.Gametype;
                shell.BootBots = CameraTrace.Bots; // 0 by default; a scenario can request bots to capture the bot-join transition
            }

            // `--observe "<x y z> [yaw pitch]"` [+ `--look-at "<x y z>"`]: dev/CI free camera — keep the local
            // client an OBSERVER (no auto-join, no body/viewmodel) and pin the camera at that Quake-space point,
            // aimed by yaw/pitch or at the --look-at target. Pair with `--map <name> --screenshot <path>` to
            // frame any spot on a map (an item pickup, a lightmap seam) without scripting player movement.
            int ob = Array.IndexOf(args, "--observe");
            if (ob >= 0 && ob + 1 < args.Length)
            {
                int la = Array.IndexOf(args, "--look-at");
                if (ObserverCamera.Configure(args[ob + 1], la >= 0 && la + 1 < args.Length ? args[la + 1] : null))
                {
                    int loop = Array.IndexOf(args, "--observe-loop");
                    if (loop >= 0) ObserverCamera.SetLoop(loop + 1 < args.Length ? args[loop + 1] : "");
                }
            }

            // Networked boot paths (CI/dev): join a server, or host a listen server + self-connect.
            int c = Array.IndexOf(args, "--connect");
            if (c >= 0 && c + 1 < args.Length)
                shell.ConnectAddress = args[c + 1];
            // [T80] `--password <text>` answers a passworded server (sv_password) — the `password` cvar for this
            //   run; `--spectate` connects as a spectator only, which a relay-enabled server answers with a
            //   redirect to its relay (planning/specs/demo-replay-and-spectator.md §18.2).
            int pw = Array.IndexOf(args, "--password");
            if (pw >= 0 && pw + 1 < args.Length)
                shell.BootPassword = args[pw + 1];
            if (Array.IndexOf(args, "--spectate") >= 0)
                shell.BootSpectate = true;
            // [T80 F2] `--relay [upstream]` runs a RELAY: a client-less process that receives a match server's pushed
            //   feed on its uplink port (`--relay-listen <port>`, default sv_relay_listen_port = 26010) and hosts
            //   viewers on --port with the match's delay and per-viewer rewind. The optional address is the only
            //   match server allowed to push (docs/DEDICATED-SERVER.md, "Relays").
            int rl = Array.IndexOf(args, "--relay");
            if (rl >= 0)
            {
                shell.BootRelay = true;
                if (rl + 1 < args.Length && !args[rl + 1].StartsWith("--"))
                    shell.BootRelayUpstream = args[rl + 1];
            }
            int rlp = Array.IndexOf(args, "--relay-listen");
            if (rlp >= 0 && rlp + 1 < args.Length && int.TryParse(args[rlp + 1], out int relayPort) && relayPort is > 0 and <= 65535)
                shell.BootRelayListenPort = relayPort;
            // Legacy compatibility mode (planning/specs/legacy-compat.md): `--legacy-connect <addr>` joins a
            //   stock Xonotic (DarkPlaces) server, host[:port], default port 26000; `--legacy-data <dir>` names
            //   the Xonotic "data" folder that supplies its game data for this run, in place of the
            //   legacy_xonotic_data cvar and without being saved into the player's configuration.
            int ld = Array.IndexOf(args, "--legacy-data");
            if (ld >= 0 && ld + 1 < args.Length)
                VortexArena.Game.Legacy.LegacyData.CommandLineDataDir = args[ld + 1];
            int lc = Array.IndexOf(args, "--legacy-connect");
            if (lc >= 0 && lc + 1 < args.Length)
                shell.LegacyConnectAddress = args[lc + 1];
            //   `--legacy-menu` starts Xonotic's own menu program (menu.dat) in place of the native front end;
            //   it needs the same `--legacy-data <dir>` (or the legacy_xonotic_data cvar).
            if (Array.IndexOf(args, "--legacy-menu") >= 0)
                shell.BootLegacyMenu = true;
            //   `--legacy-map <map> [--legacy-gametype <type>] [--legacy-bots <n>]` starts a LOCAL Xonotic game:
            //   Xonotic's own server program hosted in this process and joined by its own client program. It
            //   needs the same `--legacy-data <dir>`. No socket is opened unless the legacy_listen cvar asks.
            int lm = Array.IndexOf(args, "--legacy-map");
            if (lm >= 0 && lm + 1 < args.Length)
                shell.BootLegacyMap = args[lm + 1];
            //   `--legacy-demo <file.dem>` plays a DarkPlaces recording (its `playdemo`): no server, no socket.
            int ldm = Array.IndexOf(args, "--legacy-demo");
            if (ldm >= 0 && ldm + 1 < args.Length)
                shell.BootLegacyDemo = args[ldm + 1];
            int lgt = Array.IndexOf(args, "--legacy-gametype");
            if (lgt >= 0 && lgt + 1 < args.Length)
                shell.BootLegacyGametype = args[lgt + 1];
            int lb = Array.IndexOf(args, "--legacy-bots");
            if (lb >= 0 && lb + 1 < args.Length && int.TryParse(args[lb + 1], out int legacyBots))
                shell.BootLegacyBots = legacyBots;
            if (Array.IndexOf(args, "--host") >= 0)
            {
                shell.BootHost = true;
                // `--host <map>` (an arg right after the flag that isn't another flag) is a convenient map shorthand.
                int h = Array.IndexOf(args, "--host");
                if (h + 1 < args.Length && !args[h + 1].StartsWith("--") && string.IsNullOrEmpty(shell.BootMap))
                    shell.BootMap = args[h + 1];
            }
            // DS-1 `--dedicated [map]` (DP `-dedicated`): boot a CLIENT-LESS server — same host path as --host,
            // but NetGame builds no local client (see NetGame._dedicatedNoClient), so no player slot is burned
            // and the browser's player count is real. The dedicated-server export template implies it via
            // OS.HasFeature("dedicated_server"). `--headless --host` intentionally keeps the v1 observer host.
            if (VortexArena.Game.Net.NetGame.DedicatedRequested)
            {
                shell.BootHost = true;
                int ded = Array.IndexOf(args, "--dedicated");
                if (ded >= 0 && ded + 1 < args.Length && !args[ded + 1].StartsWith("--")
                    && string.IsNullOrEmpty(shell.BootMap))
                    shell.BootMap = args[ded + 1];
            }
            int b = Array.IndexOf(args, "--bots");
            if (b >= 0 && b + 1 < args.Length && int.TryParse(args[b + 1], out int bots))
                shell.BootBots = bots;
            // `--maxplayers <n>` (DP `-dedicated N` / `-listen N`): how many clients — humans AND bots together —
            // this host's server may hold. Stashed rather than applied now: the cfg tree hasn't loaded yet and
            // xonotic-server.cfg carries its own `maxplayers`, so Shell applies it once that has run.
            int mp = Array.IndexOf(args, "--maxplayers");
            if (mp >= 0 && mp + 1 < args.Length && int.TryParse(args[mp + 1], out int maxPlayers) && maxPlayers > 0)
                shell.BootMaxPlayers = maxPlayers;
            // `--port <n>` (DP `-port`): bind the hosted listen server off the stock 26000 — scripted/agent
            // runs must not collide with a live instance (a busy port makes the host's self-client attach to
            // the WRONG server behind a plausible-looking handshake; see RUNNING.md).
            int pt = Array.IndexOf(args, "--port");
            if (pt >= 0)
            {
                // Parsed and range-checked by VortexArena.Net.HostPort, which is also what
                // Shell.ResolveHostPort probes through. The range check is not tidiness: IPEndPoint THROWS on
                // anything outside 1..65535 rather than reporting it busy, so an unchecked value would take
                // the host path down instead of falling back. A bad --port logs and boots on the default
                // rather than refusing to start — a mistyped flag should not block the menu.
                string? portText = pt + 1 < args.Length ? args[pt + 1] : null;
                if (VortexArena.Net.HostPort.TryParse(portText, out int port, out string? portError))
                {
                    shell.BootPort = port;
                    shell.BootPortExplicit = true; // pinned: host FAILS if taken, no auto-increment (Shell.ResolveHostPort)
                }
                else
                {
                    Log.Severe($"[Main] --port: {portError}. Hosting on {shell.BootPort} instead.");
                }
            }
#if VA_BOTPLAYER
            // `--bot-player [skill]`: hand the LOCAL player to a bot brain so an unattended run drives the real
            // player pipeline (see Directory.Build.props / VaBotPlayer). The flag only exists in a build that
            // opted in at COMPILE time — a normal binary has no way to reach this, by construction.
            int bp = Array.IndexOf(args, "--bot-player");
            if (bp >= 0)
            {
                shell.BootBotPlayer = true;
                if (bp + 1 < args.Length && !args[bp + 1].StartsWith("--")
                    && float.TryParse(args[bp + 1], System.Globalization.NumberStyles.Float,
                                      System.Globalization.CultureInfo.InvariantCulture, out float bpSkill))
                    shell.BootBotPlayerSkill = bpSkill;
            }
#endif
            AddChild(shell);
        }

        // Optional dev/CI visual capture: `--screenshot <path> [--screenshot-frames N]` lets the scene settle,
        // saves the rendered viewport to a PNG, and quits. Windowed only (headless renders blank — see
        // docs/RUNNING.md "Visual capture"). An agent can then read the PNG to *see* the running game.
        MaybeCaptureScreenshot(args);

        // An unattended run must not query the public master servers when it falls back to the menu (see
        // MultiplayerScreen.SuppressAutoRefresh).
        if (Array.IndexOf(args, "--quit-after-seconds") >= 0
            || Array.Exists(args, a => a.StartsWith("--legacy-", StringComparison.Ordinal) && a != "--legacy-data")
            || System.Environment.GetEnvironmentVariable("VORTEX_NO_MASTER_QUERY") is "1")
            VortexArena.Game.Menu.MultiplayerScreen.SuppressAutoRefresh = true;

        // `--quit-after-seconds <s>`: wall-clock self-quit for scripted/CI runs (the headless host smoke).
        // Godot's own `--quit-after` counts FRAMES (wall-time varies wildly headless), and Windows `timeout`
        // can't kill the Godot child — an orphaned host then holds UDP 26000 and later runs fail with
        // "Couldn't create an ENet host". ProcessAlways (the default) so a paused tree still quits.
        int q = Array.IndexOf(args, "--quit-after-seconds");
        if (q >= 0 && q + 1 < args.Length && double.TryParse(args[q + 1],
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                out double quitSecs) && quitSecs > 0)
        {
            // The run's frame-time record (game/client/BenchCounter.cs): independent of the frame profiler,
            // so a capture with cl_frameprofiler 0 still has a number, written to a file before the quit.
            var bench = VortexArena.Game.Client.BenchCounter.FromArgs(args);
            AddChild(bench);
            GetTree().CreateTimer(quitSecs).Timeout += () =>
            {
                TraceLifetime("timed quit requested");
                bench.Report();
                GetTree().Quit();
            };
        }

        // DS-4: graceful shutdown on SIGTERM/SIGINT (systemd `stop`, Ctrl+C, a supervisor stop). Without this a
        // signal HARD-kills the process mid-frame — the ENet host never closes (peers hang until they time out)
        // and the UDP port isn't released (the next host then fails to bind, the RUNNING.md orphaned-port trap).
        // We cancel the default terminate and instead post a clean quit to the MAIN thread (the handler runs on a
        // threadpool thread, so every Godot touch must be deferred): notify connected clients, then Quit(0) —
        // which runs the normal teardown (NetGame._ExitTree → Shutdown → transport Close, releasing the port, and
        // the config-save guard). On Windows SIGINT is Ctrl+C; SIGTERM is best-effort (the CLR catches what the OS
        // delivers). Registrations are stored so the GC can't collect them (that would silently drop the handler).
        RegisterShutdownSignals();
    }

    // Write opt-in diagnostics through the process stream. A signal handler must
    // be able to record the last event even when the engine has stopped logging.
    private static bool _traceLifecycle;
    internal static void TraceLifetime(string message)
    {
        if (_traceLifecycle)
            Console.Error.WriteLine($"[lifetime] {DateTime.UtcNow:O} {message}");
    }

    public override void _Notification(int what)
    {
        if (!_traceLifecycle) return;
        switch ((long)what)
        {
            case NotificationWMCloseRequest: TraceLifetime("window close request"); break;
            case NotificationApplicationFocusIn: TraceLifetime("application focus gained"); break;
            case NotificationApplicationFocusOut: TraceLifetime("application focus lost"); break;
            case NotificationWMGoBackRequest: TraceLifetime("back request"); break;
        }
    }

    // Keep registrations with the scene. A process can still receive SIGTERM
    // while the renderer drains, after the native Main node has been freed.
    private PosixSignalRegistration? _sigTerm, _sigInt;
    private int _shuttingDown; // 0/1 latch so a repeated signal (impatient Ctrl+C) doesn't re-enter the quit

    private void RegisterShutdownSignals()
    {
        System.Threading.Interlocked.Exchange(ref _shuttingDown, 0);
        void Handle(PosixSignalContext ctx)
        {
            if (_traceLifecycle) TraceLifetime($"received {ctx.Signal}");
            // ESCALATION PATH: only the FIRST signal is cancelled+handled gracefully. A second one is left
            // uncancelled so the runtime terminates the process itself. Cancelling unconditionally meant that
            // once the latch was set — including when the graceful quit could not run, e.g. the main loop
            // blocked in a synchronous BSP/collision build, or GracefulQuit threw because the node had left
            // the tree — every later SIGTERM/SIGINT was swallowed. The server then ignored `systemctl stop`
            // until TimeoutStopSec expired, and Ctrl+C forever, leaving only kill -9.
            if (System.Threading.Interlocked.Exchange(ref _shuttingDown, 1) != 0)
            {
                // The engine may already be tearing down its logging singleton.
                return; // ctx.Cancel stays false → the OS default action runs
            }
            if (!GodotObject.IsInstanceValid(this))
                return; // Main is already disposed during teardown; let the OS terminate cleanly.
            ctx.Cancel = true; // first signal: quit gracefully below
            GD.Print($"[Main] received {ctx.Signal}; shutting down gracefully (signal again to force).");
            try
            {
                Callable.From(GracefulQuit).CallDeferred();
            }
            catch (ObjectDisposedException)
            {
                ctx.Cancel = false;
            }
        }

        if (VortexArena.Common.HostThreads.Browser) return; // a page gets no signals
        try { _sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Handle); } catch { /* unsupported on this OS */ }
        try { _sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Handle); } catch { /* unsupported on this OS */ }
    }

    public override void _ExitTree()
    {
        TraceLifetime("main exiting tree");
        System.Threading.Interlocked.Exchange(ref _shuttingDown, 1);
        _sigTerm?.Dispose();
        _sigTerm = null;
        _sigInt?.Dispose();
        _sigInt = null;
        TraceLifetime("shutdown handlers released");

        // Stop background menu-scene preparation and asset producers before shutting down decoders and flushing DDS writes.
        VortexArena.Game.Menu.Stage.MenuStage.BeginShutdown();
        VortexArena.Game.Client.BackgroundAssetStreamer.BeginShutdown();
        // Native and legacy playback share a separate Vorbis worker across matches.
        if (VortexArena.Game.Audio.DpSampleBank.EngineDecodes.StopAndJoin())
            GD.Print("[Audio] joined Vorbis decoder");
        VortexArena.Game.Loaders.AssetSystem.FlushPendingDdsSaves();

        // Upstream Godot 4.6.3 bug (godotengine/godot#119000, #124799; fixed in PR #126350):
        // Under rendering/driver/threads/thread_model=2 (separate render thread) on Linux Vulkan,
        // Main::cleanup() joins the render thread in RenderingServerDefault::finish() and then calls
        // RenderingDevice::finalize() from the MAIN thread inside DisplayServerX11::~DisplayServerX11(),
        // tripping ERR_RENDER_THREAD_GUARD() (rendering_device.cpp:7470), skipping vkDestroyDevice, and
        // causing libGLX_nvidia / libnvidia-glcore to SIGSEGV (exit 139) during vkDestroyInstance/XCloseDisplay
        // while also dropping buffered stdout.
        // Because Main is the sole root node (no autoloads), every child subsystem (Shell/MenuState config save,
        // NetGame ENet/UDP close & DDS flush, FrameProfiler session log/CSV flush, BenchCounter, ScreenshotHook)
        // has already completed _ExitTree() before Main._ExitTree() runs. Flush all managed + libc stdio streams
        // and terminate cleanly with Environment.ExitCode on standalone Linux separate-render-thread Vulkan builds.
        if (ShouldUseLinuxSeparateRenderThreadExitWorkaround())
        {
            int exitCode = System.Environment.ExitCode;
            try { Console.Out.Flush(); } catch { }
            try { Console.Error.Flush(); } catch { }
            try { NativeLinuxExit.FlushAllStdio(); } catch { }
            NativeLinuxExit.ExitImmediate(exitCode);
        }
    }

    /// <summary>Record the exit code before asking Godot's SceneTree to quit so the Linux
    /// separate-render-thread clean-exit workaround preserves non-zero exit codes.</summary>
    public static void Quit(SceneTree? tree, int exitCode = 0)
    {
        System.Environment.ExitCode = exitCode;
        tree?.Quit(exitCode);
    }

    private static bool ShouldUseLinuxSeparateRenderThreadExitWorkaround()
    {
        if (!OperatingSystem.IsLinux())
            return false;
        if (Godot.Engine.IsEditorHint() || DisplayServer.GetName() == "headless")
            return false;
        if (System.Environment.GetEnvironmentVariable("VORTEX_DISABLE_LINUX_EXIT_WORKAROUND") == "1")
            return false;

        // Upstream fix (godotengine/godot#126350) targets Godot 4.9; self-disable automatically once upgraded.
        var ver = Godot.Engine.GetVersionInfo();
        int major = ver.TryGetValue("major", out Variant majorV) ? majorV.AsInt32() : 4;
        int minor = ver.TryGetValue("minor", out Variant minorV) ? minorV.AsInt32() : 6;
        if (major > 4 || (major == 4 && minor >= 9))
            return false;

        // Running the game with the stock editor binary (`vx run debug`, i.e. `godot --path .`) has
        // OS.HasFeature("editor") == true even though it is a standalone game process and STILL hits the
        // unpatched 4.6.3 RenderingDevice::finalize() SIGSEGV on exit. Only skip when running inside the
        // editor UI itself or attached to an editor remote debugger so debugger teardown completes cleanly.
        string[] args = OS.GetCmdlineArgs();
        bool? renderThreadSeparate = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is "--editor" or "-e" or "--remote-debug")
                return false;
            if (args[i] == "--render-thread" && i + 1 < args.Length)
                renderThreadSeparate = args[i + 1].Equals("separate", StringComparison.OrdinalIgnoreCase);
        }
        return renderThreadSeparate
            ?? ProjectSettings.GetSetting("rendering/driver/threads/thread_model").AsInt32() == 2;
    }

    private static class NativeLinuxExit
    {
        [DllImport("libc", EntryPoint = "fflush")]
        private static extern int LibcFflush(IntPtr stream);

        [DllImport("libc", EntryPoint = "_exit")]
        private static extern void LibcExit(int status);

        public static void FlushAllStdio() => _ = LibcFflush(IntPtr.Zero);
        public static void ExitImmediate(int status) => LibcExit(status);
    }

    /// <summary>Runs on the MAIN thread (posted via CallDeferred): tell any live server its clients are about to
    /// lose the link, then quit cleanly with success. The normal tree teardown does the ENet close + port release.</summary>
    private void GracefulQuit()
    {
        TraceLifetime("graceful quit");
        try { NetGame.GracefulShutdownHook?.Invoke(); } catch { /* best-effort client notice */ }
        // Null-guarded like the sibling DS-4 quit sites: this runs deferred, so the node may have left the
        // tree in between. Throwing here would leave the shutdown latch set with the process still alive and
        // (before the escalation path above) deaf to every further signal.
        Quit(GetTree(), 0);
    }

    /// <summary>
    /// [T65] Handle the capture flags. Returns true when this process is a capture runner (or the flags were wrong):
    /// the caller then boots nothing else. A render child returns false after attaching <see cref="VideoCaptureHook"/>,
    /// so the Shell boots the <c>--playdemo</c> replay the hook drives.
    /// </summary>
    private bool MaybeStartCapture(string[] args)
    {
        // Godot splits arguments at `--` (or `++`). A runner may have its game flags on either side.
        string[] userArgs = OS.GetCmdlineUserArgs();
        static bool IsCapture(string a) => a.StartsWith("--capture", StringComparison.Ordinal);
        if (!Array.Exists(args, IsCapture) && !Array.Exists(userArgs, IsCapture))
            return false;
        if (userArgs.Length != 0)
            args = [.. args, .. userArgs];

        // The runner boots no cvar store, so its defaults come from the saved configuration plus any --cvar pins
        // (the same precedence the game itself applies: config.cfg, then the command line).
        var names = new System.Collections.Generic.List<string> { VortexArena.Net.Capture.CaptureCvars.BookmarkPre,
            VortexArena.Net.Capture.CaptureCvars.BookmarkPost };
        foreach (var c in VortexArena.Net.Capture.CaptureCvars.All)
            names.Add(c.Name);
        string? cfgText = null;
        try
        {
            string cfg = UserPaths.Resolve("config.cfg");
            if (System.IO.File.Exists(cfg))
                cfgText = System.IO.File.ReadAllText(cfg);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            Log.Warn($"[capture] could not read config.cfg for the capture defaults: {ex.Message}");
        }
        var saved = VortexArena.Net.Capture.CaptureCvars.ReadSavedCvars(cfgText, names);
        foreach (var (name, value) in VortexArena.Net.Capture.CaptureCvars.ReadCvarPins(args))
            saved[name] = value;
        var baseSettings = VortexArena.Net.Capture.CaptureCvars.FromLookup(n => saved.TryGetValue(n, out string? v) ? v : null);

        string cwd = System.IO.Directory.GetCurrentDirectory();
        var cl = VortexArena.Net.Capture.CaptureCommandLine.Parse(args, baseSettings,
            demo =>
            {
                // A path that exists as typed (relative to where the command ran) wins; otherwise the game's own
                // rule (a bare name lives in <user>/demos/, .xgd appended) — what --playdemo does.
                string asTyped = System.IO.Path.GetFullPath(System.IO.Path.Combine(cwd, demo));
                return System.IO.File.Exists(asTyped) ? asTyped : NetGame.ResolveDemoPath(demo);
            },
            path => System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null,
            cwd);
        if (cl.Errors.Count > 0)
        {
            foreach (string e in cl.Errors)
                GD.PrintErr($"[capture] {e}");
            GetTree().Quit(2);
            return true;
        }

        switch (cl.Mode)
        {
            case VortexArena.Net.Capture.CaptureLaunchMode.Runner:
            {
                int b = Array.IndexOf(args, VortexArena.Net.Capture.CaptureCommandLine.FlagBatch);
                string? log = b >= 0 && b + 1 < args.Length
                    ? System.IO.Path.GetFullPath(System.IO.Path.Combine(cwd, args[b + 1])) + ".log"
                    : null;
                AddChild(new CaptureRunner { Name = "CaptureRunner", Jobs = cl.Jobs, LogPath = log, ParentArgs = args });
                return true;
            }
            case VortexArena.Net.Capture.CaptureLaunchMode.RenderChild:
            {
                string jobPath = cl.RenderJobPath!;
                string? json = System.IO.File.Exists(jobPath) ? System.IO.File.ReadAllText(jobPath) : null;
                VortexArena.Net.Capture.CaptureRenderJob job = new();
                string? error = "not found";
                if (json is null || !VortexArena.Net.Capture.CaptureRenderJob.TryParse(json, out job, out error))
                {
                    GD.PrintErr($"[capture] render job '{jobPath}': {error}");
                    GetTree().Quit(2);
                    return true;
                }
                VideoCaptureHook.Configure(job);
                AddChild(new VideoCaptureHook { Name = "VideoCaptureHook" });
                return false;
            }
            default:
                return false;
        }
    }

    /// <summary>
    /// If launched with <c>--screenshot &lt;path&gt;</c>, attach a <see cref="ScreenshotHook"/> that waits a few
    /// rendered frames (override the count with <c>--screenshot-frames N</c>, default 90), writes the viewport
    /// to that PNG, and quits. No-op without the flag. Run WINDOWED — <c>--headless</c> captures blank.
    /// </summary>
    private void MaybeCaptureScreenshot(string[] args)
    {
        if (Array.IndexOf(args, "--menu-script") is >= 0 and var m && m + 1 < args.Length)
            AddChild(new MenuScript { Name = "MenuScript", Steps = args[m + 1].Split(';') });
        int i = Array.IndexOf(args, "--screenshot");
        if (i < 0 || i + 1 >= args.Length)
            return;

        int frames = 90;
        int f = Array.IndexOf(args, "--screenshot-frames");
        if (f >= 0 && f + 1 < args.Length && int.TryParse(args[f + 1], out int n) && n >= 0)
            frames = n;

        AddChild(new ScreenshotHook { Name = "ScreenshotHook", OutPath = args[i + 1], WarmupFrames = frames });
    }
}
