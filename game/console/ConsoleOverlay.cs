using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Config;
using VortexArena.Common.Diagnostics;
using VortexArena.Engine.Console;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Menu;
using ServerCommands = VortexArena.Server.Commands;

namespace VortexArena.Game.Console;

/// <summary>
/// The in-game developer console overlay — the C# successor to DP's drop-down console (<c>Con_DrawConsole</c> +
/// <c>Con_DrawInput</c> + <c>Key_Console</c>). A high <see cref="CanvasLayer"/> (above the menu/HUD) holding a
/// drop-down with a scrollback <see cref="RichTextLabel"/> and an input <see cref="LineEdit"/>. Backtick
/// (<c>`</c>) toggles it; typed lines run through the shared <see cref="ConfigInterpreter"/> (the same buffer
/// that loads the <c>.cfg</c> tree), so the console interprets commands EXACTLY as a config file would —
/// <c>set</c>/<c>seta</c>/<c>alias</c>/<c>exec</c>/<c>$cvar</c> + the console/cvar builtins
/// (<see cref="ConsoleCommands"/>) + gameplay commands routed to the live server.
///
/// <para>It mirrors the whole <see cref="Log"/> stream into the scrollback (so every <c>LOG_*</c> line is
/// visible like DP) and renders Quake <c>^</c> colour codes via <see cref="Log.ToBBCode"/>.</para>
///
/// <h3>The DP presentation this reproduces</h3>
/// <list type="bullet">
///   <item><b>The background</b> is Xonotic's own art, not a flat panel: up to three layers
///     (<c>gfx/conback</c>, <c>conback2</c>, <c>conback3</c>) composited at
///     <c>scr_conalpha × scr_conalpha{,2,3}factor</c>, tinted by <c>scr_conbrightness</c>, each scrolling at its
///     own <c>scr_conscroll*_x/y</c> rate. Each layer is drawn full-screen-sized with its BOTTOM edge at the
///     console's bottom (DP <c>Con_DrawConsole</c>), clipped by the drop-down — so it looks identical whatever
///     <c>scr_conheight</c> is. Missing art falls back to DP's flat black fill.</item>
///   <item><b>The geometry</b> is cvar-driven: <c>scr_conheight</c> (fraction of the screen) and
///     <c>con_textsize</c> (in the <c>vid_conwidth × vid_conheight</c> virtual canvas, so the text is the same
///     apparent size at every resolution). Ctrl+= / Ctrl+- / Ctrl+0 zoom it live, as in DP.</item>
///   <item><b>The furniture</b>: the <c>]</c> prompt beside the input line, and the build version drawn in red
///     on the console's last line (DP draws <c>engineversion</c> there).</item>
///   <item><b>A monospace face</b> (DejaVu Sans Mono, which Xonotic ships and DP uses for <c>FONT_CONSOLE</c>),
///     so the column-formatted completion lists line up.</item>
/// </list>
///
/// <h3>Input model</h3>
/// <para><see cref="_Input"/> handles toggle, Escape, copy, paste and the modified mouse wheel. Everything
/// else arrives at the focused input line and is routed through <see cref="HandleKey"/> — one place holding the
/// whole <c>Key_Console</c> + <c>Key_Parse_CommonKeys</c> key map (history, history search, scrollback paging,
/// completion, text zoom, line editing). Keys DP has that Godot's <see cref="LineEdit"/> already implements
/// natively (word-wise caret motion, Home/End, cut, undo) are left to it.</para>
/// <para>The play path (<c>NetGame</c>) independently freezes gameplay input on
/// <see cref="ConsoleState.IsOpen"/> (its polled WASD is not stopped by event consumption). The mouse is freed
/// while open and restored via the host's <c>shouldCaptureOnClose</c> on close.</para>
/// </summary>
public partial class ConsoleOverlay : CanvasLayer
{
    private const int MaxParagraphs = 2048;

    /// <summary>Where the input history is kept between sessions (DP <c>darkplaces_history.txt</c>).</summary>
    private static string HistoryPath => UserPaths.Resolve("console_history.txt");

    private Control _panel = null!;
    private ConsoleBackground _background = null!;
    private RichTextLabel _output = null!;
    private Label _prompt = null!;
    private ConsoleLineEdit _input = null!;
    private Label _version = null!;
    private Button _jumpButton = null!;
    private Button _copyButton = null!;
    private readonly List<Button> _buttons = new();

    /// <summary>Whether the view follows new output or is frozen where the user scrolled to.</summary>
    private readonly ConsoleScrollState _scroll = new(MaxParagraphs);
    private bool _movingScroll;                  // true while WE move the scrollbar, so it is not taken for the user
    private double _jumpProgress = -1;           // 0..1 during the smooth jump to the bottom, otherwise negative
    private double _jumpFrom;
    private double _copiedLeft;                  // seconds "Copied!" stays on the copy button
    private const double JumpSeconds = 0.18;
    private const double CopiedSeconds = 1.5;
    private const string CopyCaption = "Copy Log";

    // What the ghost suggestion was last worked out for, so it is only looked up when the line changes.
    private string _ghostLine = "";
    private int _ghostCaret = -1;

    private ConfigInterpreter? _interp;
    private CvarService? _cvars;
    private ConsoleCommands? _commands;
    private Func<bool>? _shouldCaptureOnClose;
    // Kept (not just handed to ConsoleCommands) so a host command registered here can take the SAME route a
    // gameplay command does — `lsmaps` asks the live server when there is one and answers locally when not.
    private Func<string, string?>? _localRouter;
    private Action<string>? _remoteSender;

    internal Func<IEnumerable<VortexArena.Common.Framework.Entity>?>? ClientEntities { get; init; }
    internal Func<bool>? IsHosting { get; init; }
    internal Func<(string Host, int Port, int? FallbackPort)?>? RconTargetResolver { get; init; }
    internal Func<bool>? IsPlayingLegacyDemo { get; init; }
    internal Func<bool, bool>? AnswerNamePrompt { get; init; }
    internal Func<string, bool>? LegacyDiagnostic { get; init; }

    private sealed class ClientDeferEntry
    {
        public ulong FireAtMsec;
        public string Command = "";
        public bool Cancelled;
    }
    private readonly List<ClientDeferEntry> _clientDefers = new();

    /// <summary>The input history (DP's <c>Key_History_*</c> ring), loaded at Initialize and saved on teardown.</summary>
    private readonly ConsoleHistory _history = new();

    private Action<LogEntry>? _logSubscription;  // EntryRecorded handler we installed (detached on teardown)
    private Action<string>? _cvarChangedSub;     // CvarService.Changed handler watching `developer`
    private int _renderedDeveloper = -1;         // dev level the scrollback was last rendered at
    private bool _eatEscapeRelease;              // true between the Escape press we consumed and its matching release
    private readonly int _mainThread = System.Environment.CurrentManagedThreadId;
    private bool _exiting;                       // suppresses deferred log appends once tree teardown begins

    // Last applied style, so the per-frame refresh only touches the theme when something actually changed.
    private int _styledFontPx = -1;
    private float _styledHeight = -1f;
    private Vector2 _styledViewport = new(-1, -1);

    /// <summary>True while the drop-down is showing (mirrors <see cref="ConsoleState.IsOpen"/>).</summary>
    public bool IsOpen => _panel.Visible;

    /// <summary>Restore any client-side <c>settemp</c> overrides (called on match teardown/map transition).</summary>
    public void RestoreSettemp() => _commands?.RestoreSettemp();

    public override void _Ready()
    {
        Layer = 128;                              // above the menu (10), HUD (5), engine overlay (120)
        ProcessMode = ProcessModeEnum.Always;     // usable even while the in-game menu pauses the tree
        SetProcess(false);                        // toggled on while Open() so closed console does 0 per-frame work
        BuildUi();

        // Subscribe to the Log facade's ALWAYS-ON ring buffer. The buffer captures every Log.* call BEFORE the
        // `developer` gate, so a Trace emitted at developer 0 still lands in the scrollback — switching to
        // `set developer 1` reveals it retroactively (see RebuildScrollback). The live sink (Main._Ready's
        // GD.PrintRich → editor Output) is left alone; we read the buffer in parallel.
        _logSubscription = OnLogEntry;
        Log.EntryRecorded += _logSubscription;

        // Replay everything captured BEFORE we attached (MenuState.Boot, registries, etc.) so the console shows
        // the boot log even on its first open. Rendered at the current developer level — when the cvar changes
        // later we re-render the whole buffer.
        RebuildScrollback();
    }

    public override void _EnterTree()
    {
        _exiting = false;
    }

    public override void _ExitTree()
    {
        _exiting = true;
        if (_logSubscription != null)
        {
            Log.EntryRecorded -= _logSubscription;
            _logSubscription = null;
        }
        if (_cvarChangedSub != null && _cvars != null)
        {
            _cvars.Changed -= _cvarChangedSub;
            _cvarChangedSub = null;
        }
        if (_output != null && GodotObject.IsInstanceValid(_output))
            _output.Clear();
        SaveHistory();
    }

    /// <summary>
    /// Wire the console to the shared command buffer + cvar store and the host hooks. Called once by
    /// <see cref="Shell"/> after the overlay is in the tree. <paramref name="localRouter"/> runs a gameplay
    /// command on the in-process listen-server world (null on a pure client → falls to
    /// <paramref name="remoteSender"/>); <paramref name="shouldCaptureOnClose"/> tells the console whether to
    /// recapture the mouse when it closes (true only when a match is live and not paused).
    /// </summary>
    public void Initialize(
        ConfigInterpreter interp,
        CvarService cvars,
        Func<string, string?>? localRouter,
        Action<string>? remoteSender,
        Func<bool> shouldCaptureOnClose)
    {
        _interp = interp;
        _cvars = cvars;
        _shouldCaptureOnClose = shouldCaptureOnClose;
        _localRouter = localRouter;
        _remoteSender = remoteSender;
        _commands = new ConsoleCommands(interp, cvars, Print, Clear, localRouter, remoteSender);
        _commands.BindKeyName = BindInput.TranslateEngineKey;
        _commands.IsConnectedRemote = () => MenuCommand.InMatch?.Invoke() == true;
        _commands.OfflineMaplistProvider = () => MapList.OfflineMaplistReply(cvars);
        _commands.MapExists = map => VortexArena.Formats.Vmap.VmapMapSource.MapExists(
            map, MenuState.Vfs, VortexArena.Game.Vmap.VmapService.FindPackage);
        _commands.MapSupportsGametype = map =>
        {
            string mode = Common.Menu.MapInfoBackend.ConfiguredGametype(cvars);
            return MapInfoCache.Supports(MapInfoCache.Get(map), mode, cvars);
        };
        RegisterHostCommands(interp);
        WireCompletionSources(_commands.Completion);
        WirePanels();

        // The console-surface commands need things only the overlay owns: the rendered scrollback (condump),
        // somewhere to write it, and the live input history.
        // `condump` dumps the LOG BUFFER rendered at the current developer level, not the RichTextLabel's parsed
        // text: the label's BBCode has already been consumed by the parser, so its text has no colour codes left
        // for `condump_stripcolors` to decide about. The buffer holds the raw `^`-coded lines — DP's console
        // buffer, which is exactly what Con_ConDump_f writes.
        _commands.ScrollbackProvider = BuildScrollbackText;
        _commands.FileWriter = WriteUserFile;
        _commands.History = _history;
        _commands.SaveConfigHandler = SaveConsoleConfig;
        _commands.FileListProvider = pattern =>
        {
            VortexArena.Formats.Vfs.VirtualFileSystem? vfs = MenuState.Vfs;
            return vfs is null ? Array.Empty<string>() : SearchContent(vfs, pattern);
        };
        _commands.FileLocateProvider = path =>
            MenuState.Vfs is { } vfs && vfs.TryLocate(path, out string source) ? source : null;

        LoadHistory();

        // Watch the `developer` cvar live: when it changes, re-render the entire scrollback so Trace/Debug
        // entries previously hidden become visible (and vice-versa). The buffer itself keeps everything.
        _cvarChangedSub = name =>
        {
            if (string.Equals(name, "developer", StringComparison.Ordinal))
                Callable.From(RebuildScrollback).CallDeferred();
            if (name.StartsWith("con_", StringComparison.Ordinal))
                _panelCvarsDirty = true;
            _inspector.MarkCvarsChanged();
        };
        cvars.Changed += _cvarChangedSub;

        // Re-render now that we know the live cvar (the boot replay in _Ready ran against dev 0 by default).
        RebuildScrollback();
        RefreshStyle(force: true);
    }

    /// <summary>
    /// Give Tab completion the three catalogs only the client can answer for: the mounted content tree (DP's
    /// <c>con_completion_&lt;command&gt;</c> file patterns, e.g. <c>exec *.cfg</c>), the installed maps
    /// (<c>map</c>/<c>chmap</c>/<c>gotomap</c>…), and the bindable key names.
    /// </summary>
    private void WireCompletionSources(CommandCompletion completion)
    {
        completion.MapNames = () => MapList.Available();
        completion.KeyNames = () => BindInput.CompletionKeyNames;
        completion.GametypeNames = () => VortexArena.Common.Gameplay.GameTypes.MenuVisible.Select(g => g.NetName).ToList();
        completion.NickNames = () => MenuCommand.PlayerNames?.Invoke() ?? Array.Empty<string>();
        completion.FileSearch = glob =>
        {
            VortexArena.Formats.Vfs.VirtualFileSystem? vfs = MenuState.Vfs;
            if (vfs is null)
                return Array.Empty<string>();
            try { return SearchContent(vfs, glob); }
            catch (Exception ex)
            {
                Log.Trace($"[console] completion file search for \"{glob}\" failed: {ex.Message}");
                return Array.Empty<string>();
            }
        };
    }

    /// <summary>How many completion candidates one glob may return before we stop scanning the content tree.</summary>
    private const int MaxCompletionFiles = 2000;

    /// <summary>
    /// DP <c>FS_Search</c> for the completion patterns: expand one glob against the mounted content tree. A
    /// pattern ending in <c>/</c> asks for DIRECTORIES instead — the VFS index is flat (file paths only), so
    /// those are derived from the path segments, which is how DP's own directory listing behaves from the
    /// player's side.
    ///
    /// <para>Only the literal head of the pattern (up to its first wildcard, cut back to the last <c>/</c>) is
    /// used to narrow the index scan; the full glob then filters. As in DP, <c>*</c> crosses <c>/</c>, so
    /// <c>exec *.cfg</c> offers nested configs too.</para>
    /// </summary>
    private static IReadOnlyList<string> SearchContent(VortexArena.Formats.Vfs.VirtualFileSystem vfs, string glob)
    {
        bool wantDirs = glob.EndsWith("/", StringComparison.Ordinal);
        string pattern = (wantDirs ? glob[..^1] : glob).ToLowerInvariant();

        int star = pattern.IndexOfAny(new[] { '*', '?' });
        string literalHead = star < 0 ? pattern : pattern[..star];
        int slash = literalHead.LastIndexOf('/');
        string scanPrefix = slash < 0 ? "" : literalHead[..(slash + 1)];

        var results = new List<string>();
        if (wantDirs)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in vfs.Find(scanPrefix))
            {
                int at = key.IndexOf('/', scanPrefix.Length);
                if (at < 0)
                    continue;
                string dir = key[..at];
                if (seen.Add(dir) && ConsoleSearch.Glob(dir.ToLowerInvariant(), pattern))
                {
                    results.Add(dir + "/");
                    if (results.Count >= MaxCompletionFiles)
                        break;
                }
            }
            return results;
        }

        foreach (string key in vfs.Find(scanPrefix))
        {
            if (!ConsoleSearch.Glob(key.ToLowerInvariant(), pattern))
                continue;
            results.Add(key);
            if (results.Count >= MaxCompletionFiles)
                break;
        }
        return results;
    }

    /// <summary>
    /// Reset the renderer by reloading the current map. That IS the reset here: the settings a renderer
    /// restart is expected to pick up (gl_picmip and gl_texturecompression as each texture decodes,
    /// r_subdivisions_tolerance at patch tessellation, r_shadow_world_casts at world-cell creation) are all
    /// consumed while the map is built, and nothing short of rebuilding it re-applies them.
    /// </summary>
    /// <summary>
    /// Resolves the map the CLIENT is in. Wired by the Shell to <c>NetGame.CurrentMap</c>, the same source the
    /// missing-textures command uses. NOT the "mapname" cvar: that is set on the listen SERVER's private store
    /// (NetGame sets it on _serverWorld.Services.Cvars), which the shared menu/console store never sees - so
    /// reading it here reported "no map loaded" while standing on one.
    /// </summary>
    public static Func<string>? CurrentMapResolver { get; set; }

    private void ResetRenderer(string who)
    {
        string map = CurrentMapResolver?.Invoke() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(map))
            map = MenuState.Cvars.GetString("mapname");   // fallback: a store that happens to carry it
        if (string.IsNullOrWhiteSpace(map))
        {
            // Distinguish the two ways this can be empty, because they need different fixes: the resolver
            // never being installed is a wiring bug, whereas it returning empty just means no match is running.
            Print(CurrentMapResolver is null
                ? $"{who}: no map resolver installed (wiring bug - Shell should set CurrentMapResolver)."
                : $"{who}: no map loaded - these settings apply the next time a map loads.");
            return;
        }

        Print($"{who}: reloading {map} to re-apply the map-build render settings.");
        MenuCommand.StartMap?.Invoke(map);
    }

    /// <summary>Engine/host actions that need the Godot front-end (DP engine commands the console exposes). Wired
    /// here (not in the Godot-free <see cref="ConsoleCommands"/>) through the menu's existing host hooks.</summary>
    private void RegisterHostCommands(ConfigInterpreter interp)
    {
        // (N7) .rtlights authoring: status / reload / import-from-entities / save. Registered here with the
        // other host commands because they need the live client renderer, not just the config store.
        Client.RtLightsCommands.Register(interp, Print);
        Client.TextureCompressBench.Register(interp, Print);
        Client.RenderDevCommands.Register(interp, Print);   // r_observe / r_shot / r_hud / r_dumpmaterials

        interp.RegisterCommand("quit", _ => MenuCommand.Quit?.Invoke(), "exit the game");
        interp.RegisterCommand("exit", _ => MenuCommand.Quit?.Invoke(), "exit the game");
        interp.RegisterCommand("disconnect", _ => MenuCommand.Disconnect?.Invoke(),
            "leave the current match and return to the menu");
        interp.RegisterCommand("connect", a =>
        {
            if (a.Count >= 2) MenuCommand.Connect?.Invoke(a[1]);
            else Print("usage: connect <address>");
        }, "join a server: connect <address>");
        interp.RegisterCommand("reconnect", _ => MenuCommand.Reconnect?.Invoke(),
            "reconnect to the last connected server");
        interp.RegisterCommand("rcon", RunRconCommand,
            "send a remote-console admin command to a server using rcon_password: rcon <command>");
        interp.RegisterCommand("map", a =>
        {
            if (a.Count >= 2) MenuCommand.StartMap?.Invoke(a[1]);
            else Print("usage: map <name>");
        }, "host a match on a map: map <name>");
        interp.RegisterCommand("changelevel", a =>
        {
            if (a.Count < 2) { Print("usage: changelevel <name>"); return; }
            if (MenuCommand.InMatch?.Invoke() == true && IsHosting?.Invoke() != true)
            {
                Print($"changelevel: connected to a remote server — use 'vcall gotomap {a[1]}' to vote or 'rcon changelevel {a[1]}' as admin.");
                return;
            }
            MenuCommand.StartMap?.Invoke(a[1]);
        }, "switch the map while preserving the current server session: changelevel <name>");
        if (!interp.Aliases.ContainsKey("chmap"))
            interp.DefineAlias("chmap", "changelevel ${* ?}");
        interp.RegisterCommand("devmap", a =>
        {
            if (a.Count < 2) { Print("usage: devmap <name>"); return; }
            _cvars?.Set("sv_cheats", "1");
            _localRouter?.Invoke("set sv_cheats 1");
            MenuCommand.StartMap?.Invoke(a[1]);
        }, "host a match on a map with cheats enabled (sv_cheats 1): devmap <name>");
        interp.RegisterCommand("endmatch", _ =>
        {
            if (_localRouter?.Invoke("endmatch") is string outp)
            {
                string trimmed = outp.TrimEnd('\n', '\r', ' ', '\t');
                if (trimmed.Length > 0)
                    Print(trimmed);
                return;
            }
            Print(MenuCommand.InMatch?.Invoke() == true
                ? "endmatch: requires a server you are hosting (use 'vcall endmatch' to vote or 'rcon endmatch' as admin)."
                : "endmatch: no match running.");
        }, "end the current match immediately on the server you are hosting");
        // `editor [map]` sits beside map/devmap because it IS a map command — same changelevel path, only
        // the gametype differs. No argument re-hosts whatever is running, which is the whole point.
        interp.RegisterCommand("editor", a => MenuCommand.StartEditor?.Invoke(a.Count >= 2 ? a[1] : string.Empty),
            "open the in-game map editor, optionally on a named map: editor [name]");

        interp.RegisterCommand("playdemo", a =>
        {
            if (a.Count < 2) { Print("usage: playdemo <filename>"); return; }
            MenuCommand.PlayDemo?.Invoke(a[1], false);
        }, "play back a recorded demo (.xgd or legacy .dem): playdemo <filename>");
        interp.RegisterCommand("timedemo", a =>
        {
            if (a.Count < 2) { Print("usage: timedemo <filename>"); return; }
            MenuCommand.PlayDemo?.Invoke(a[1], true);
        }, "benchmark playback of a recorded demo: timedemo <filename>");
        interp.RegisterCommand("stopdemo", _ =>
        {
            if (_localRouter?.Invoke("stopdemo") is string localOut)
            {
                string trimmed = localOut.TrimEnd('\n', '\r', ' ', '\t');
                if (trimmed.Length > 0) Print(trimmed);
                return;
            }
            if (IsPlayingLegacyDemo?.Invoke() == true)
            {
                Print("stopping demo playback");
                MenuCommand.Disconnect?.Invoke();
                return;
            }
            Print("stopdemo: not recording or playing a demo.");
        }, "stop active demo recording or playback");
        interp.RegisterCommand("record", a =>
        {
            if (a.Count < 2) { Print("usage: record <filename>"); return; }
            if (_localRouter?.Invoke("record " + JoinTail(a)) is string localOut)
            {
                string trimmed = localOut.TrimEnd('\n', '\r', ' ', '\t');
                if (trimmed.Length > 0) Print(trimmed);
                return;
            }
            Print("record: recording requires a match you are hosting (start a match with `map <name>` first).");
        }, "record a server-side demo to demos/<filename>.xgd: record <filename>");
        interp.RegisterCommand("stop", _ =>
        {
            if (_localRouter?.Invoke("stop") is string localOut)
            {
                string trimmed = localOut.TrimEnd('\n', '\r', ' ', '\t');
                if (trimmed.Length > 0) Print(trimmed);
                return;
            }
            Print("stop: not recording a demo.");
        }, "stop and save the demo currently being recorded");

        interp.RegisterCommand("team", a =>
        {
            if (a.Count < 2) { Print("usage: team <red|blue|yellow|pink|auto|spec>"); return; }
            string sel = a[1].Trim().ToLowerInvariant();
            if (sel is "spec" or "spectator" or "spectate")
                ForwardToGame("spectate", "team");
            else
                ForwardToGame("selectteam " + JoinTail(a), "team");
        }, "join a team or spectate: team <red|blue|yellow|pink|auto|spec>");

        // DP Cbuf_Defer_f (cmd.c): "defer" lists pending commands, "defer clear" cancels all pending commands,
        // and "defer <seconds> <command>" runs a command after a delay. A deferred +button / -button latches or
        // releases that button exactly as its key would.
        interp.RegisterCommand("defer", a =>
        {
            if (a.Count == 1)
            {
                ListDeferredCommands();
                return;
            }
            if (a.Count == 2 && a[1].Equals("clear", StringComparison.OrdinalIgnoreCase))
            {
                ClearDeferredCommands(includeServer: true);
                return;
            }
            if (a.Count < 3 || !float.TryParse(a[1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float seconds) || !(seconds >= 0f))
            {
                Print("usage: defer <seconds> <command> | defer clear");
                return;
            }
            string line = string.Join(' ', a.Skip(2));
            var entry = new ClientDeferEntry
            {
                FireAtMsec = Time.GetTicksMsec() + (ulong)Math.Round(seconds * 1000.0), // capture-audit: interactive console defer command timer; never runs during video capture
                Command = line,
            };
            _clientDefers.Add(entry);
            SceneTreeTimer timer = GetTree().CreateTimer(seconds, processAlways: true, processInPhysics: false, ignoreTimeScale: true);
            timer.Timeout += () =>
            {
                _clientDefers.Remove(entry);
                if (entry.Cancelled)
                    return;
                // As typed, with no key: a deferred "-forward" lets go however many keys hold the button (DP KeyUp).
                if (!(line.Length > 1 && line[0] is '+' or '-' && !line.Contains(' ')
                      && VortexArena.Engine.Console.BindTable.ButtonCommand(line, key: null)))
                    interp.ExecuteLine(line);
            };
        }, "run a command after a delay, list pending defers, or clear them: defer [<seconds> <command>|clear]");
        interp.RegisterCommand("defer_clear", _ => ClearDeferredCommands(includeServer: true),
            "clear all queued deferred commands on the client (and hosted server)");
        interp.RegisterCommand("defer_clear_all", _ => ClearDeferredCommands(includeServer: true),
            "clear all queued deferred commands on the client and hosted server");

        // Fallback HUD handler before a match's HudConfigEditor installs the live one (which replaces this entry).
        interp.RegisterCommand("hud", a =>
        {
            if (a.Count >= 2 && a[1].Equals("scoreboard_columns_set", StringComparison.OrdinalIgnoreCase))
            {
                RunScoreboardColumns(a, 2);
                return;
            }
            if (a.Count >= 2 && a[1].Equals("scoreboard_columns_help", StringComparison.OrdinalIgnoreCase))
            {
                PrintScoreboardColumnsHelp();
                return;
            }
            Print("hud: start or join a match first to configure or control the HUD.");
        }, "HUD controls: hud configure | hud save <name> | hud radar [on|off] | hud quickmenu | hud clickradar");

        // DP Con_ToggleConsole_f — the command the `toggleconsole` bind (and the stock ESCAPE handling) calls.
        // It existed as a key but not as a command, so `bind F1 toggleconsole` reached the router as an unknown
        // gameplay command.
        interp.RegisterCommand("toggleconsole", _ => Callable.From(Toggle).CallDeferred(),
            "show or hide the console");

        interp.RegisterCommand("scoreboard_columns_set", a => RunScoreboardColumns(a, 1),
            "select a temporary scoreboard layout: scoreboard_columns_set [default|expand_default|all|ALL|<spec>]");
        interp.RegisterCommand("scoreboard_columns_help", _ => PrintScoreboardColumnsHelp(),
            "show scoreboard layout syntax and field names");

        // ---- the four command-PREFIX dispatchers every commands.cfg alias bottoms out in ----
        //
        // commands.cfg builds ~158 aliases of the form `alias lsmaps "qc_cmd_svcmd lsmaps ${* ?}"`, and the
        // qc_cmd_* names are themselves aliases resolving to one of four verbs (`cmd`, `sv_cmd`, `cl_cmd`,
        // `menu_cmd`) picked by the if_client/if_dedicated pair in xonotic-common.cfg. In QC each of those
        // four is a registered engine/progs command. None of them existed here — so every one of those
        // aliases expanded correctly and then died on the last hop, reaching the router as an unknown `cmd
        // <verb>` line and coming back "Unknown command". These four registrations are that last hop.
        //
        // Verified against the real cfg tree by CommandDispatchTests, which asserts what each alias actually
        // expands to rather than what this comment claims it does.

        // DP Cmd_ForwardToServer: the client→server channel. QC's CLIENT_COMMAND set (the `cmd` prefix) plus
        // everything aliased through qc_cmd_cmd/qc_cmd_svcmd — lsmaps, records, rankings, ladder, printmaplist,
        // teamstatus, info, time, cvar_changes, join, ready, vote, …
        interp.RegisterCommand("cmd", a =>
        {
            string tail = JoinTail(a);
            // Vote commands belong to the accepted client, including on a listen host.
            if (a.Count > 1 && a[1].Equals("vote", StringComparison.OrdinalIgnoreCase))
            {
                _remoteSender?.Invoke(tail);
                return;
            }
            if (ServerCommands.IsLocalDiagnosticLine(tail))
            {
                Print($"Unknown command \"{ServerCommands.Tokenize(tail)[0]}\"");
                return;
            }
            ForwardToGame(tail, "cmd");
        }, "send a client command to the server: cmd <command> [args]");

        interp.RegisterCommand("handlevote", args =>
        {
            // LocalCommand_handlevote uses only argv(1). Missing and nonnumeric operands become zero.
            string choice = args.Count > 1 ? args[1] : "";
            bool yes = choice.ToLowerInvariant() switch
            {
                "yes" or "true" or "on" => true,
                "no" or "false" or "off" => false,
                _ => VortexArena.QuakeC.QcStringBuiltins.StringToFloat(choice) != 0f,
            };
            if (AnswerNamePrompt?.Invoke(yes) != true)
                _remoteSender?.Invoke(yes ? "vote yes" : "vote no");
        }, "answer the active vote or nickname prompt: cl_cmd handlevote <yes|no>");
        if (!interp.Aliases.ContainsKey("vyes")) interp.DefineAlias("vyes", "cl_cmd handlevote yes");
        if (!interp.Aliases.ContainsKey("vno")) interp.DefineAlias("vno", "cl_cmd handlevote no");

        // These are both direct console commands and bind targets (P ships as waypoint_here_crosshair).
        // Register them explicitly so they always use the C2S route instead of depending on unknown-command
        // fallback behavior.
        string[] waypointCommands =
        {
            "waypoint_personal_here", "waypoint_personal_crosshair", "waypoint_personal_death",
            "waypoint_here_follow", "waypoint_here_here", "waypoint_here_crosshair", "waypoint_here_death",
            "waypoint_danger_here", "waypoint_danger_crosshair", "waypoint_danger_death",
            "waypoint_clear_personal", "waypoint_clear",
        };
        foreach (string waypointCommand in waypointCommands)
            interp.RegisterCommand(waypointCommand,
                a => ForwardToGame(string.Join(' ', a), waypointCommand),
                "place or clear a player waypoint in the current match");

        interp.RegisterCommand(CommandAliasDump.CommandName, args => RunClientDiagnostic(args, null),
            CommandAliasDump.Description);
        foreach (var (name, help) in LocalDiagnostics.CommandHelp)
            interp.RegisterCommand(name, args => RunClientDiagnostic(args, null), help);
        foreach (string name in new[] { "dumpweapons", "dumpturrets" })
            interp.RegisterCommand(name, args => RunBalanceDump(JoinDiagnosticArgs(args, 0), name, explicitServer: false),
                $"{name} [<filename>] — export live server balance");

        // QC SERVER_COMMAND (the sv_cmd prefix): admin verbs — kick/ban/gotomap/endmatch/shuffleteams/…
        // Deliberately NOT forwarded to a remote server: the tail alone would be judged by the server's
        // client-privilege gate and rejected anyway, so a round trip would only turn an honest local message
        // into a confusing remote one.
        interp.RegisterCommand("sv_cmd", a =>
        {
            if (a.Count > 1 && ServerCommands.IsLocalDiagnostic(a[1]))
            {
                string line = JoinDiagnosticArgs(a, 1);
                if (ServerCommands.IsBalanceDump(a[1]))
                    RunBalanceDump(line, a[1], explicitServer: true);
                else
                    RunServerDiagnostic(line);
                return;
            }
            string tail = a.Count > 1 ? a[1].ToLowerInvariant() switch
            {
                "bot_cmd" => JoinBotCommand(a, 1),
                "maplist" => JoinDiagnosticArgs(a, 1),
                _ => JoinTail(a)
            } : "";
            if (tail.Length == 0) { Print("usage: sv_cmd <command> [args]"); return; }
            string lineForServer = a[1].Equals("vote", StringComparison.OrdinalIgnoreCase) ? "sv_cmd " + tail : tail;
            if (_localRouter?.Invoke(lineForServer) is not string outp)
            {
                Print($"sv_cmd: \"{tail}\" needs a server you are hosting (try `map <name>` first).");
                return;
            }
            string trimmed = outp.TrimEnd('\n', '\r', ' ', '\t');
            if (trimmed.Length > 0)
                Print(trimmed);
        }, "run a server admin command on the server you are hosting: sv_cmd <command> [args]");
        interp.RegisterCommand("bot_cmd", a =>
        {
            if (_localRouter?.Invoke(JoinBotCommand(a, 0)) is string output)
                Print(output.TrimEnd());
            else
                Print("bot_cmd needs a server you are hosting.");
        }, "queue a command for a bot on the server you are hosting");

        // QC CLIENT_COMMAND run locally (the cl_cmd prefix). Dispatches only names that are REGISTERED
        // commands. Dispatch the parsed arguments directly so a quoted message or filename stays one
        // argument. Registered commands also take precedence over the alias that routed us here.
        interp.RegisterCommand("cl_cmd", a =>
        {
            if (a.Count >= 3 && a[1].Equals("help", StringComparison.OrdinalIgnoreCase)
                && a[2].Equals("handlevote", StringComparison.OrdinalIgnoreCase))
            {
                Print("Usage: cl_cmd handlevote <vote>");
                Print("  Where <vote> is the selection for either the current poll or uid2name.");
                return;
            }
            if (a.Count >= 3 && a[1].Equals("hud", StringComparison.OrdinalIgnoreCase))
            {
                if (a[2].Equals("scoreboard_columns_set", StringComparison.OrdinalIgnoreCase))
                {
                    RunScoreboardColumns(a, 3);
                    return;
                }
                if (a[2].Equals("scoreboard_columns_help", StringComparison.OrdinalIgnoreCase))
                {
                    PrintScoreboardColumnsHelp();
                    return;
                }
            }
            if (IsServerDiagnostic(a, 1))
            {
                Print("cl_cmd: unknown command \"sv_cmd\".");
                return;
            }
            if (a.Count > 1 && ServerCommands.IsLocalDiagnostic(a[1]))
            {
                RunClientDiagnostic(a.Skip(1).ToArray(), "cl_cmd");
                return;
            }
            if (a.Count < 2)
                Print("usage: cl_cmd <command> [args]");
            else if (!interp.TryRunRegisteredCommand(a.Skip(1).ToArray()))
                Print($"cl_cmd: unknown client command \"{a[1]}\".");
        }, "run a client-side command: cl_cmd <command> [args]");

        // QC MENU_COMMAND (the menu_cmd prefix): the front-end verbs, routed through the menu's own dispatcher.
        interp.RegisterCommand("menu_cmd", a =>
        {
            if (IsServerDiagnostic(a, 1))
            {
                Print("menu_cmd: unknown command \"sv_cmd\".");
                return;
            }
            if (a.Count > 1 && ServerCommands.IsLocalDiagnostic(a[1]))
            {
                RunClientDiagnostic(a.Skip(1).ToArray(), "menu_cmd");
                return;
            }
            if (a.Count < 2) { Print("usage: menu_cmd <command> [args]"); return; }
            MenuCommand.RunArguments(a.Skip(1).ToArray());
        }, "run a menu command: menu_cmd <command> [args]");

        // These binds and console aliases need the menu route even when the boot config kept only cvars.
        foreach (var (alias, dialog) in new[]
        {
            ("menu_showwelcomedialog", "Welcome"),
            ("menu_showgamemenudialog", "GameMenu"),
            ("team_selection_show", "TeamSelect"),
        })
        {
            if (!interp.Aliases.ContainsKey(alias))
                interp.DefineAlias(alias, "menu_cmd directmenu " + dialog);
        }

        // `lsmaps [gametype]` — QC CommonCommand_lsmaps. Registered CLIENT-side (and therefore ahead of the
        // `commands.cfg` alias, which registered commands outrank) because at the menu there is no server to
        // answer and the alias's route ends in the generic "no server — start a match first" hint. A player
        // asking what maps they have installed can be answered from the mounted search path without one.
        //
        // A live game still owns the answer. The host resolves its catalog with its own world settings.
        // On a remote server it is THEIR pool — which
        // is the question worth asking, since `vcall gotomap` can only pick from that.
        interp.RegisterCommand("lsmaps", a =>
        {
            string? filter = a.Count >= 2 && !string.IsNullOrWhiteSpace(a[1]) ? a[1].Trim() : null;
            string line = filter is null ? "lsmaps" : $"lsmaps {filter}";
            if (_localRouter?.Invoke(line) is string local)
            {
                string trimmed = local.TrimEnd('\n', '\r', ' ', '\t');
                if (trimmed.Length > 0)
                    Print(trimmed);
                return;
            }
            if (MenuCommand.InMatch?.Invoke() == true)
            {
                _remoteSender?.Invoke(line); // reply arrives async via the server print channel
                return;
            }
            // No server anywhere: report what THIS install has. The optional argument is the gametype filter
            // (QC MapInfo_CheckMap); with no live gametype to inherit, the unfiltered catalog is the honest
            // default rather than a guess at what the player will end up hosting.
            Print(MapList.LsmapsReply(filter, _cvars));
        }, "list the installed maps, optionally for one gametype: lsmaps [gametype]");
        if (!interp.Aliases.ContainsKey("maps")) interp.DefineAlias("maps", "lsmaps ${* ?}");
        if (!interp.Aliases.ContainsKey("listmaps")) interp.DefineAlias("listmaps", "lsmaps ${* ?}");

        interp.RegisterCommand("vid_restart", _ =>
        {
            MenuCommand.VideoRestart?.Invoke();
            // vid_restart_resetrenderer (default 1): also reset the renderer, i.e. do what r_restart does.
            //
            // This exists because of a real difference between the two engines. In DarkPlaces vid_restart
            // recreates the GL context, which re-uploads every texture - so gl_picmip and
            // gl_texturecompression genuinely ARE applied by vid_restart there, and players know it. Here
            // textures are cached Godot resources that re-applying the window settings never touches, so a
            // literal port of vid_restart would silently do less than the same command does in Base.
            //
            // Default 1 keeps the Base expectation. It is a cvar because the reset is a MAP RELOAD, which is
            // far more disruptive than the resolution change that usually triggers it - set it to 0 and
            // vid_restart only touches the window, leaving r_restart as the explicit way to ask.
            if (MenuState.Cvars.GetFloat("vid_restart_resetrenderer") != 0f)
                ResetRenderer("vid_restart");
        }, "re-apply the video settings (and reset the renderer, unless vid_restart_resetrenderer is 0)");
        interp.RegisterCommand("snd_restart", _ => MenuCommand.AudioRestart?.Invoke(),
            "restart the sound system");

        // (F9) r_restart - DP's renderer restart. Here it re-hosts the CURRENT map, because that is what
        // actually re-applies the settings that are baked in at map-build time: gl_picmip and
        // gl_texturecompression are consumed as each texture is decoded, r_subdivisions_tolerance when the
        // bezier patches are tessellated, r_shadow_world_casts when the world cells are created. A
        // vid_restart cannot touch any of them - it only re-applies the window/vsync/fps family.
        interp.RegisterCommand("r_restart", _ => ResetRenderer("r_restart"),
            "reload the current map to re-apply settings that are baked in at map-build time");
        interp.RegisterCommand("togglemenu", a =>
        {
            int mode = (a.Count >= 2 && a[1] == "0") ? 0 : -1;
            MenuCommand.ToggleMenu?.Invoke(mode);
        }, "show or hide the menu");
    }

    private static (bool Ok, string Message) SaveConsoleConfig(string? filename)
    {
        if (!MenuState.CanSaveConfig())
            return (false, $"saveconfig: config saving is suppressed for this run ({MenuState.ConfigSaveSuppressedBy ?? "not booted"}).");
        if (string.IsNullOrWhiteSpace(filename) || filename.Equals("config.cfg", StringComparison.OrdinalIgnoreCase))
        {
            MenuState.SaveUserConfig();
            return (true, $"Saved config to {UserPaths.Resolve("config.cfg")}.");
        }
        bool ok = MenuState.SaveNamedConfig(filename);
        return ok
            ? (true, $"Saved config to {UserPaths.Resolve($"{UserPaths.GameDirFolderName}/{filename}")}.")
            : (false, $"saveconfig: could not write \"{filename}\" (invalid filename or I/O error).");
    }

    private void ListDeferredCommands()
    {
        ulong nowMsec = Time.GetTicksMsec(); // capture-audit: interactive console defer command listing; never runs during video capture
        bool any = false;
        foreach (ClientDeferEntry entry in _clientDefers)
        {
            if (entry.Cancelled) continue;
            double rem = entry.FireAtMsec > nowMsec ? (entry.FireAtMsec - nowMsec) / 1000.0 : 0.0;
            Print(FormattableString.Invariant($"-> In {rem,9:0.00}: {entry.Command}"));
            any = true;
        }
        if (_localRouter?.Invoke("defer") is string serverOut)
        {
            string trimmed = serverOut.TrimEnd('\r', '\n');
            if (trimmed.Length > 0 && !trimmed.Equals("No commands are pending.", StringComparison.Ordinal))
            {
                Print(trimmed);
                any = true;
            }
        }
        if (!any)
            Print("No commands are pending.");
    }

    private void ClearDeferredCommands(bool includeServer)
    {
        int clientCleared = 0;
        foreach (ClientDeferEntry entry in _clientDefers)
        {
            if (!entry.Cancelled)
            {
                entry.Cancelled = true;
                clientCleared++;
            }
        }
        _clientDefers.Clear();

        string? serverMsg = includeServer ? _localRouter?.Invoke("defer_clear_all")?.TrimEnd('\r', '\n') : null;
        if (clientCleared > 0)
            Print($"Cleared {clientCleared} client deferred command(s).");
        if (!string.IsNullOrWhiteSpace(serverMsg))
            Print(serverMsg);
        else if (clientCleared == 0)
            Print("No deferred commands pending.");
    }

    private void RunRconCommand(IReadOnlyList<string> args)
    {
        string cmdLine = JoinTail(args);
        if (string.IsNullOrWhiteSpace(cmdLine))
        {
            Print("usage: rcon <command>");
            return;
        }
        string password = _cvars?.GetString("rcon_password") ?? "";
        if (string.IsNullOrEmpty(password))
        {
            Print("rcon: rcon_password is not set (set `rcon_password <password>` first).");
            return;
        }
        int secureLevel = (int)MathF.Round(_cvars?.GetFloat("rcon_secure") ?? 1f);
        string explicitAddress = _cvars?.GetString("rcon_address")?.Trim() ?? "";

        System.Net.IPEndPoint? primary;
        System.Net.IPEndPoint? fallback = null;
        if (!string.IsNullOrEmpty(explicitAddress))
        {
            if (!VortexArena.Net.RconClient.TryResolveEndpoint(
                    explicitAddress, VortexArena.Net.RconClient.DefaultRconPort, out primary, out string? err) || primary is null)
            {
                Print(err ?? "rcon: invalid rcon_address.");
                return;
            }
            bool hasExplicitPort = explicitAddress.StartsWith('[')
                ? explicitAddress.Contains("]:", StringComparison.Ordinal)
                : explicitAddress.IndexOf(':') > 0 && explicitAddress.IndexOf(':') == explicitAddress.LastIndexOf(':');
            if (!hasExplicitPort && primary.Port == VortexArena.Net.RconClient.DefaultRconPort)
                fallback = new System.Net.IPEndPoint(primary.Address, 26000);
        }
        else if (RconTargetResolver?.Invoke() is { } resolved)
        {
            if (!VortexArena.Net.RconClient.TryResolveEndpoint(
                    resolved.Host, resolved.Port, out primary, out string? err) || primary is null)
            {
                Print(err ?? "rcon: could not resolve server address.");
                return;
            }
            if (resolved.FallbackPort is int fbPort && fbPort != primary.Port)
                fallback = new System.Net.IPEndPoint(primary.Address, fbPort);
        }
        else
        {
            Print("rcon: not connected to a server and rcon_address is empty.");
            return;
        }

        System.Net.IPEndPoint target = primary;
        System.Net.IPEndPoint? secondary = fallback;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            VortexArena.Net.RconSendResult res = await VortexArena.Net.RconClient.SendAsync(
                target, password, secureLevel, cmdLine).ConfigureAwait(false);
            if (!res.Ok && secondary is not null && res.Error is not null
                && res.Error.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            {
                res = await VortexArena.Net.RconClient.SendAsync(
                    secondary, password, secureLevel, cmdLine).ConfigureAwait(false);
            }
            string reply = res.Ok
                ? res.Output.TrimEnd('\r', '\n')
                : (res.Error ?? "rcon: request failed.");
            Callable.From(() =>
            {
                if (!GodotObject.IsInstanceValid(this))
                    return;
                if (reply.Length > 0)
                    Print(reply);
            }).CallDeferred();
        });
    }

    private static bool IsServerDiagnostic(IReadOnlyList<string> args, int index) =>
        args.Count > index + 1 && args[index].Equals("sv_cmd", StringComparison.OrdinalIgnoreCase) &&
        ServerCommands.IsLocalDiagnostic(args[index + 1]);

    private void RunServerDiagnostic(string line)
    {
        if (_localRouter?.Invoke("sv_cmd " + line) is string output)
            PrintDiagnostic(output);
        else
            Print("sv_cmd needs a server you are hosting.");
    }

    private void RunBalanceDump(string line, string name, bool explicitServer)
    {
        if (!explicitServer && LegacyDiagnostic?.Invoke(line) == true)
            return;
        if (_localRouter?.Invoke("sv_cmd " + line) is string output)
            PrintDiagnostic(output);
        else
            Print($"{(name.Equals("dumpweapons", StringComparison.OrdinalIgnoreCase) ? "Weapons" : "Turrets")} dump command only works with sv_cmd.");
    }

    private void RunClientDiagnostic(IReadOnlyList<string> args, string? prefix)
    {
        if (LegacyDiagnostic?.Invoke((prefix is null ? "" : prefix + " ") + JoinDiagnosticArgs(args, 0)) == true)
            return;

        if (ServerCommands.IsBalanceDump(args[0]))
        {
            Print($"{(args[0].Equals("dumpweapons", StringComparison.OrdinalIgnoreCase) ? "Weapons" : "Turrets")} dump command only works with sv_cmd.");
            return;
        }

        var entities = prefix == "menu_cmd" ? null : ClientEntities?.Invoke();
        bool client = prefix == "cl_cmd" || entities is not null;
        if (args[0].Equals(CommandAliasDump.CommandName, StringComparison.OrdinalIgnoreCase))
        {
            // GENERIC_COMMANDS_aliases puts the bare command on qc_cmd_svcl. At the menu
            // an explicit menu_cmd selects MENUQC instead of an unloaded client program.
            bool dedicated = VortexArena.Game.Net.NetGame.DedicatedRequested;
            if (prefix is null && dedicated)
                RunServerDiagnostic(CommandAliasDump.CommandName);
            else if (prefix == "menu_cmd")
                DumpLocalCommandAliases(client: false);
            else if (!dedicated && entities is not null)
                DumpLocalCommandAliases(client: true);
            else
                Print("client: program is not loaded");
            return;
        }
        var output = new System.Text.StringBuilder();
        LocalDiagnostics.Run(args, client ? "client" : "menu",
            _cvars!, entities ?? Array.Empty<VortexArena.Common.Framework.Entity>(), text => output.Append(text));
        PrintDiagnostic(output.ToString());
    }

    private void DumpLocalCommandAliases(bool client)
    {
        // The frontend shares an interpreter. Select game commands for the requested scope and leave out
        // engine builtins, the host/server forwarders, and user-defined aliases.
        var interp = _interp!;
        var names = interp.CommandNames.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Print(CommandAliasDump.Save(client ? "cl_cmd" : "menu_cmd", UserPaths.OpenGameExport, writer =>
        {
            if (client)
                CommandAliasDump.WriteSection(writer, "client", "qc_cmd_cl", Describe(names.Where(name =>
                    name is "hud" or "scoreboard_columns_set" or "sendcvar")));
            CommandAliasDump.WriteSection(writer, "generic", "qc_cmd_svmenu", Describe(names.Where(name =>
                client ? CommandAliasDump.IsGeneric(name) : ServerCommands.IsLocalDiagnostic(name))), last: true);
        }));

        IEnumerable<(string, string)> Describe(IEnumerable<string> entries) =>
            entries.Select(name => (name, interp.CommandDescription(name)));
    }

    private static void RunScoreboardColumns(IReadOnlyList<string> args, int start)
    {
        string? spec = args.Count > start ? string.Join(' ', args.Skip(start)) : null;
        MenuCommand.ApplyScoreboardColumns?.Invoke(spec);
    }

    private void PrintScoreboardColumnsHelp()
    {
        var fields = VortexArena.Common.Gameplay.Scoring.GameScores.Fields
            .Select(field => field.Label).Where(label => label.Length != 0)
            .Concat(new[] { "ping", "pl", "name", "nick", "kd", "kdr", "kdratio", "sum", "diff", "k-d", "frags" })
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(label => label, StringComparer.OrdinalIgnoreCase);
        Print("scoreboard_columns_set [default|expand_default|all|ALL|<fields>]\n"
            + "Without arguments, reload scoreboard_columns. Map start also reloads it.\n"
            + "expand_default writes the built-in layout to scoreboard_columns. Other layouts are temporary.\n"
            + "all includes the available score fields. ALL adds sum, K/D and frags.\n"
            + "Separate left and right columns with |. Use +mode/field or -mode/field with comma-separated modes.\n"
            + "Filters also accept teams, noteams, noteamspawns and race. Prefix a field with ? to make it optional.\n"
            + "Example: scoreboard_columns_set name ping pl | +ctf/caps -dm/score\n"
            + "Fields: " + string.Join(", ", fields));
    }

    private void PrintDiagnostic(string output)
    {
        if (output.Length > 0)
            Print(output.TrimEnd('\r', '\n'));
    }

    private static string JoinDiagnosticArgs(IReadOnlyList<string> args, int start) =>
        string.Join(' ', args.Skip(start).Select(arg =>
            string.Concat('"', arg.Replace("\\", "\\\\").Replace("\"", "\\\""), '"')));

    /// <summary>Everything after the verb, rejoined — the line a prefix dispatcher passes on.</summary>
    private static string JoinTail(IReadOnlyList<string> argv)
        => argv.Count < 2 ? string.Empty : string.Join(' ', argv.Skip(1));

    private static string JoinBotCommand(IReadOnlyList<string> argv, int start) =>
        string.Join(' ', argv.Skip(start).Select(arg => arg.Any(char.IsWhiteSpace) ? $"\"{arg}\"" : arg));

    /// <summary>
    /// Send <paramref name="line"/> down the same client→server route an unrouted console line takes: the
    /// in-process listen world first, then the connected server. <paramref name="verb"/> only names the
    /// dispatcher in the usage message.
    /// </summary>
    private void ForwardToGame(string line, string verb)
    {
        if (line.Length == 0)
        {
            Print($"usage: {verb} <command> [args]");
            return;
        }
        if (_localRouter?.Invoke(line) is string outp)
        {
            string trimmed = outp.TrimEnd('\n', '\r', ' ', '\t');
            if (trimmed.Length > 0)
                Print(trimmed);
            return;
        }
        // No local world: the connected server, or (at the menu) the sender's own "no server" hint.
        _remoteSender?.Invoke(line);
    }

    // =============================================================================================
    //  UI construction + styling (DP Con_DrawConsole geometry)
    // =============================================================================================

    private void BuildUi()
    {
        // The drop-down itself. ClipContents is what lets the background layers be drawn full-screen-sized with
        // their bottom edge at the console's bottom (DP's `lines - vid_conheight` origin) and simply be cut off.
        _panel = new Control { Name = "ConsolePanel", Visible = false, ClipContents = true };
        VortexArena.Game.Client.CanvasLayerDetach.SetActive(this, false);
        _panel.AnchorLeft = 0f; _panel.AnchorTop = 0f; _panel.AnchorRight = 1f; _panel.AnchorBottom = 0f;
        // Stop, not Pass: while the drop-down is showing it must absorb clicks that land on it rather than
        // letting them through to the menu behind. Children (the scrollback's text selection, the input line)
        // are hit-tested first, so they still work. Invisible while closed, so it blocks nothing then.
        _panel.MouseFilter = Control.MouseFilterEnum.Stop;
        AddChild(_panel);

        _background = new ConsoleBackground { Name = "ConsoleBack" };
        _background.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _background.MouseFilter = Control.MouseFilterEnum.Ignore;
        _panel.AddChild(_background);

        // Content sits inside a margin so text never touches the screen edge (DP insets by con_textsize).
        var margin = new MarginContainer { Name = "ConsoleMargin" };
        margin.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        margin.AddThemeConstantOverride("margin_left", 8);
        margin.AddThemeConstantOverride("margin_right", 8);
        margin.AddThemeConstantOverride("margin_top", 4);
        margin.AddThemeConstantOverride("margin_bottom", 2);
        margin.MouseFilter = Control.MouseFilterEnum.Pass;
        _panel.AddChild(margin);

        var vbox = new VBoxContainer { Name = "ConsoleRows" };
        vbox.AddThemeConstantOverride("separation", 0);
        margin.AddChild(vbox);

        _output = new RichTextLabel
        {
            Name = "ConsoleOutput",
            BbcodeEnabled = true,
            ScrollActive = true,
            ScrollFollowing = true,
            SelectionEnabled = true,
            FocusMode = Control.FocusModeEnum.None,    // never steal focus from the input line
        };
        _output.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _output.GetVScrollBar().ValueChanged += OnScrollbarMoved;

        // The text on the left, the inspector and the filter rail on the right: they take width, never height.
        var body = new HBoxContainer { Name = "ConsoleBody", SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        body.AddThemeConstantOverride("separation", (int)SideGap);
        vbox.AddChild(body);

        // The scrollback and the jump button floating over its bottom-right corner share one cell of the row.
        var outputArea = new Control { Name = "ConsoleOutputArea", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        outputArea.MouseFilter = Control.MouseFilterEnum.Pass;
        body.AddChild(outputArea);
        _outputArea = outputArea;
        BuildSidePanels(body);
        BuildWatchBar(vbox);
        outputArea.AddChild(_output);

        _jumpButton = MakeButton("ConsoleJump", _scroll.BadgeText, "Go to the newest line and follow new output (Ctrl+End)",
            JumpToBottom, prominent: true);
        _jumpButton.Visible = false;
        _jumpButton.SetAnchorsPreset(Control.LayoutPreset.BottomRight);
        _jumpButton.GrowHorizontal = Control.GrowDirection.Begin;
        _jumpButton.GrowVertical = Control.GrowDirection.Begin;
        _jumpButton.OffsetRight = -20f;            // clear of the scrollbar
        _jumpButton.OffsetBottom = -6f;
        outputArea.AddChild(_jumpButton);

        // DP draws the `]` as part of the edit line itself (key_line[0]); here it is its own label so the
        // LineEdit's own editing (caret motion, select-all, clipboard) never has to step around it.
        var inputRow = new HBoxContainer { Name = "ConsoleInputRow" };
        inputRow.AddThemeConstantOverride("separation", 0);
        vbox.AddChild(inputRow);
        _inputRow = inputRow;

        _prompt = new Label { Name = "ConsolePrompt", Text = "]" };
        _prompt.AddThemeColorOverride("font_color", new Color(0.55f, 0.78f, 1f));
        inputRow.AddChild(_prompt);

        _input = new ConsoleLineEdit
        {
            Name = "ConsoleInput",
            PlaceholderText = "",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClearButtonEnabled = false,
        };
        // Flat: the drop-down IS the frame, so the default LineEdit box would just draw a second one.
        _input.AddThemeStyleboxOverride("normal", new StyleBoxEmpty());
        _input.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
        _input.HandleKey = HandleKey;
        // Only one selection owns Copy. The scrollback is selectable without taking keyboard
        // focus, so Godot won't clear the other control's selection for us.
        _output.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
                _input.Deselect();
        };
        _input.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
                _output.Deselect();
        };
        inputRow.AddChild(_input);
        BuildDrawer();

        // DP draws `engineversion` in red on the console's LAST line, below the input (Con_DrawConsole). The
        // action buttons use the empty left end of that line.
        var footer = new HBoxContainer { Name = "ConsoleFooter" };
        footer.AddThemeConstantOverride("separation", 6);
        vbox.AddChild(footer);
        _copyButton = MakeButton("ConsoleCopyLog", CopyCaption, "Copy the whole console log, without colour codes", CopyLog);
        footer.AddChild(_copyButton);
        footer.AddChild(MakeButton("ConsoleOpenData", "Open Data Dir",
            "Open the folder holding your config, logs, screenshots and demos", OpenDataDir));
        footer.AddChild(MakeButton("ConsoleClear", "Clear", "Clear the console (Ctrl+L)", Clear));

        _version = new Label { Name = "ConsoleVersion", Text = "VortexArena " + VortexArena.Common.BuildInfo.Version };
        _version.HorizontalAlignment = HorizontalAlignment.Right;
        _version.AddThemeColorOverride("font_color", new Color(1f, 0.25f, 0.25f, 0.85f));
        _version.MouseFilter = Control.MouseFilterEnum.Ignore;
        _version.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _version.ClipText = true;
        footer.AddChild(_version);
    }

    /// <summary>A small flat console button. It never takes keyboard focus, so the input line keeps it.</summary>
    private Button MakeButton(string name, string text, string tooltip, Action pressed, bool prominent = false)
    {
        Button button = ConsoleLook.Style(new Button { Name = name, Text = text, TooltipText = tooltip }, prominent);
        button.Pressed += pressed;
        _buttons.Add(button);
        return button;
    }

    /// <summary>Put the whole log on the clipboard as plain text, and say so on the button for a moment.</summary>
    private void CopyLog()
    {
        DisplayServer.ClipboardSet(Log.StripColors(BuildScrollbackText()));
        _copyButton.Text = "Copied!";
        _copiedLeft = CopiedSeconds;
    }

    private void OpenDataDir()
    {
        string dir = UserPaths.BaseDir;
        Error result = OS.ShellShowInFileManager(dir, openFolder: true);
        if (result != Error.Ok)
            Print($"could not open a file browser ({result}); your data directory is {dir}");
    }

    public override void _Process(double delta)
    {
        // Deliberately BEFORE the early-out so a closed console still proves it costs nothing, instead of being
        // an unscoped node that silently lands in proc:other either way.
        using var _scope = VortexArena.Game.Client.FrameProfiler.Scope("console");
        if (!IsOpen)
            return;
        RefreshStyle(force: false);
        // The conback layers scroll (scr_conscroll*), so while the console is up the background repaints every
        // frame. Closed, nothing here runs at all.
        _background.Advance(delta);
        AdvanceJump(delta);
        UpdateJumpButton();
        UpdatePanels();
        RefreshGhost();
        if (_copiedLeft > 0 && (_copiedLeft -= delta) <= 0)
            _copyButton.Text = CopyCaption;
    }

    /// <summary>Look up the suggestion drawn after the caret, when the line or the caret has changed.</summary>
    private void RefreshGhost()
    {
        string line = _input.Text;
        // While a line of the drawer is chosen, that is what the keys take; the faint text would say otherwise.
        int caret = _drawer is { IsOpen: true, Navigated: true } ? -1 : _input.CaretColumn;
        if (caret == _ghostCaret && line == _ghostLine)
            return;
        _ghostLine = line;
        _ghostCaret = caret;
        _input.SetGhost(caret < 0 ? "" : _commands?.Completion.Ghost(line, caret, _history.Lines) ?? "");
    }

    /// <summary>Take the suggestion into the line. False when there is none, so the key does its usual job.</summary>
    private bool AcceptGhost()
    {
        RefreshGhost();
        if (_input.Ghost.Length == 0)
            return false;
        SetInputText(_input.Text + _input.Ghost);
        return true;
    }

    /// <summary>
    /// Re-resolve the console's cvar-driven geometry: <c>scr_conheight</c> (drop-down height as a fraction of
    /// the screen) and <c>con_textsize</c> (text size in the <c>vid_conheight</c> virtual canvas, scaled to the
    /// real viewport so it reads the same at any resolution — DP's virtual 2D system). Only touches the theme
    /// when a value actually changed, so this is free on a steady frame.
    /// </summary>
    private void RefreshStyle(bool force)
    {
        Vector2 vp = GetViewport().GetVisibleRect().Size;
        if (vp.X <= 0f || vp.Y <= 0f)
            return;

        float heightFrac = CvarOr("scr_conheight", 0.5f);
        // DP clamps the console to the screen; a 0 fraction is the autoscreenshot alias hiding it entirely.
        float height = Mathf.Round(vp.Y * Mathf.Clamp(heightFrac, 0f, 1f));

        float virtualHeight = Mathf.Max(CvarOr("vid_conheight", 600f), 1f);
        float textSize = Mathf.Max(CvarOr("con_textsize", 8f), 1f);
        int fontPx = (int)Mathf.Clamp(Mathf.Round(textSize * vp.Y / virtualHeight), 8f, 64f);

        if (!force && fontPx == _styledFontPx && Mathf.IsEqualApprox(height, _styledHeight) && vp == _styledViewport)
            return;
        _styledFontPx = fontPx;
        _styledHeight = height;
        _styledViewport = vp;

        _panel.OffsetBottom = height;

        // DP Con_DrawConsole draws every console line with FONT_CONSOLE at con_textsize: the slot font-xolonium.cfg
        // loads as "fonts/unifont,fonts/xolonium-regular.otf" - GNU Unifont FIRST - with the outline and blur of
        // r_font_postprocess_* baked into each glyph. DpBitmapFont hands the stock controls that font map.
        FontFile? mono = VortexArena.Game.Text.DpBitmapFont.Screen(VortexArena.Game.Text.DpText.Console, textSize, fontPx);
        ApplyFont(_output, "normal_font", "normal_font_size", mono, fontPx);
        ApplyFont(_input, "font", "font_size", mono, fontPx);
        ApplyFont(_prompt, "font", "font_size", mono, fontPx);
        // The version line is deliberately smaller — it is a watermark, not content.
        // (DP draws engineversion with the console's own font and size: DrawQ_String(..., con_textsize, FONT_CONSOLE).)
        ApplyFont(_version, "font", "font_size", mono, fontPx);
        foreach (Button button in _buttons)
            ApplyFont(button, "font", "font_size", mono, fontPx);

        // Tell the completion engine how wide the text area is in characters, so its packed columns (DP
        // Con_DisplayList) wrap where the text actually wraps.
        float charWidth = Math.Max(1f, MeasureCharWidth(mono, fontPx));
        float sides = StylePanels(mono is not null ? mono : ThemeDB.FallbackFont, fontPx, charWidth, vp.X - 16f);
        if (_commands is not null)
            _commands.Completion.LineWidth = Math.Clamp((int)((vp.X - 16f - sides) / charWidth), 20, 400);
    }

    private static void ApplyFont(Control c, string fontName, string sizeName, FontFile? font, int px)
    {
        if (font is not null)
            c.AddThemeFontOverride(fontName, font);
        c.AddThemeFontSizeOverride(sizeName, px);
    }

    /// <summary>Width of one character in the console face — the columns are laid out in character cells, so a
    /// proportional fallback font would misalign them. Falls back to a 0.6 em estimate.</summary>
    private static float MeasureCharWidth(FontFile? font, int px)
    {
        if (font is null)
            return px * 0.6f;
        return font.GetStringSize("0", HorizontalAlignment.Left, -1, px).X;
    }

    /// <summary>
    /// The console face: DejaVu Sans Mono, which Xonotic ships in <c>font-dejavu.pk3dir</c> and DP uses for
    /// <c>FONT_CONSOLE</c>. Monospace matters here — the completion lists and <c>cvarlist</c> output are laid
    /// out in character columns. Null (no content tree mounted) falls back to Godot's default face, which still
    /// works, just without aligned columns.
    /// </summary>
    private static FontFile? ConsoleFont => _consoleFont ??= MenuState.SharedAssets?.GetFont("dejavusansmono");

    private static FontFile? _consoleFont;

    private float CvarOr(string name, float fallback)
    {
        if (_cvars is null || !_cvars.Has(name))
            return fallback;
        string raw = _cvars.GetString(name);
        return string.IsNullOrWhiteSpace(raw) ? fallback : _cvars.GetFloat(name);
    }

    // =============================================================================================
    //  open / close
    // =============================================================================================

    public override void _Input(InputEvent @event)
    {
        // Backtick toggles the console anywhere — consume it so it doesn't open the pause menu or leak into
        // gameplay. Closing obeys DP's `con_closeontoggleconsole` (keys.c:28): 0 = the key only ever opens
        // (Escape closes), 1 = it closes only with the caret at the start of the line, 2+ = anywhere. The point
        // of 1 (the default) is that a backtick typed mid-line is a CHARACTER, so an alias body or a say line
        // can actually contain one — which was impossible while this unconditionally toggled.
        if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Quoteleft })
        {
            if (!IsOpen)
            {
                Open();
                GetViewport().SetInputAsHandled();
                return;
            }
            int mode = _cvars is null ? 1 : (int)CvarOr("con_closeontoggleconsole", 1f);
            if (mode >= 2 || (mode == 1 && _input.CaretColumn == 0))
            {
                Close();
                GetViewport().SetInputAsHandled();
            }
            return;   // mode 0, or mid-line at mode 1: fall through and let the line edit type the character
        }

        // Escape release: if we previously closed the console on its matching press, swallow the release too —
        // Shell's pause-menu toggle fires on the Escape RELEASE edge (its design — see Shell._UnhandledKeyInput
        // comment about mouse-capture swallowing the press), so leaking the release would pop the pause menu the
        // instant the console closes. The press handler below set _eatEscapeRelease; clear it on the way out.
        if (_eatEscapeRelease && @event is InputEventKey { Pressed: false, Echo: false, Keycode: Key.Escape })
        {
            _eatEscapeRelease = false;
            GetViewport().SetInputAsHandled();
            return;
        }

        // DP keys.c Key_Event: "in all modes shift-escape toggles console", an engine binding no bind table can
        // lose, so a player can always get the console back; the release then goes nowhere. Toggled on the press,
        // or on the release when the press never arrived (a captured pointer can swallow it - see
        // Shell._UnhandledKeyInput); a release whose press was handled is eaten by the check above.
        if (@event is InputEventKey { Echo: false, Keycode: Key.Escape, ShiftPressed: true } shiftEscape)
        {
            Toggle();
            if (shiftEscape.Pressed)
                _eatEscapeRelease = true;
            GetViewport().SetInputAsHandled();
            return;
        }

        if (!IsOpen)
            return;

        // While open, Escape closes the console (instead of opening the pause menu — Shell never sees it).
        // One thing at a time: first out of a text box on the side, then the drawer, then the console itself.
        LineEdit? otherEditor = OtherEditor();
        if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape })
        {
            if (otherEditor is not null)
                LeaveEditor(otherEditor);
            else if (_drawer?.Dismiss() != true)
                Close();
            _eatEscapeRelease = true;        // consume the matching release so Shell's release-edge toggle no-ops
            GetViewport().SetInputAsHandled();
            return;
        }

        // The scrollback never receives keyboard focus. Route Copy to the selected control
        // here and let LineEdit handle its usual editing shortcuts (including Cut).
        if (@event is InputEventKey { Pressed: true, AltPressed: false } key)
        {
            bool command = key.IsCommandOrControlPressed();
            if (command && !key.ShiftPressed && !key.Echo && key.Keycode is Key.F or Key.I)
            {
                if (key.Keycode == Key.I)
                {
                    ToggleInspector();
                    _input.GrabFocus();        // the box being typed in may be about to disappear
                }
                else
                {
                    _search.GrabFocus();
                    _search.SelectAll();
                }
                GetViewport().SetInputAsHandled();
                return;
            }
            // The box on the side does its own copying and pasting, except that with nothing selected in it Copy
            // means the text selected in the scrollback.
            if (otherEditor is not null && (otherEditor.HasSelection() || !(command && key.Keycode is Key.C or Key.Insert)))
                return;
            if (command && key.Keycode is Key.C or Key.Insert)
            {
                string selected = _input.HasSelection() ? _input.GetSelectedText() : _output.GetSelectedText();
                if (selected.Length > 0)
                    DisplayServer.ClipboardSet(selected);
                GetViewport().SetInputAsHandled();
                return;
            }
            if ((command && key.Keycode == Key.V) || (key.ShiftPressed && key.Keycode == Key.Insert))
            {
                PasteText(DisplayServer.ClipboardGet());
                GetViewport().SetInputAsHandled();
                return;
            }
            if (key.Keycode is not (Key.Ctrl or Key.Meta or Key.Shift or Key.Pageup or Key.Pagedown))
                _output.Deselect();
        }

        // DP Key_Console's wheel rules. The UNMODIFIED wheel is deliberately left to the scrollback widget's own
        // smooth scrolling — it already does the right thing, and fighting it would only make it worse. Ctrl
        // (one line) and Shift (a quarter page) are the DP-specific steps the widget has no equivalent for.
        if (@event is InputEventMouseButton { Pressed: true } mb
            && mb.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown)
        {
            bool up = mb.ButtonIndex == MouseButton.WheelUp;
            if (mb.CtrlPressed)
            {
                ScrollLines(up ? -1 : 1);
                GetViewport().SetInputAsHandled();
            }
            else if (mb.ShiftPressed)
            {
                ScrollLines(up ? -QuarterPageLines() : QuarterPageLines());
                GetViewport().SetInputAsHandled();
            }
        }
    }

    public void Toggle()
    {
        if (IsOpen) Close();
        else Open();
    }

    public void Open()
    {
        if (IsOpen)
            return;
        VortexArena.Game.Client.CanvasLayerDetach.SetActive(this, true);
        _panel.Visible = true;
        SetProcess(true);
        ConsoleState.IsOpen = true;               // freezes the play path's polled input + fires release-all
        MouseCapture.SetWantCapture(false);        // free the cursor for typing (focus-gated in MouseCapture)
        PutText("", 0);
        RefreshStyle(force: true);
        OpenPanels();
        FollowOutput();
        UpdateJumpButton();
        _input.GrabFocus();
    }

    public void Close()
    {
        if (!IsOpen)
            return;
        OtherEditor()?.ReleaseFocus();
        ClosePanels();
        _panel.Visible = false;
        SetProcess(false);
        VortexArena.Game.Client.CanvasLayerDetach.SetActive(this, false);
        ConsoleState.IsOpen = false;
        _output.Deselect();
        _input.ReleaseFocus();
        SaveHistory();        // here as well as at exit, so a crash does not lose the session's commands
        // Want the cursor recaptured only if a match is live and not paused; otherwise leave it free (menu).
        // MouseCapture only actually grabs while the window is focused.
        MouseCapture.SetWantCapture(_shouldCaptureOnClose?.Invoke() ?? false);
    }

    // =============================================================================================
    //  output
    // =============================================================================================

    /// <summary>Append a line of command/server output (may carry Quake <c>^</c> colour codes). Routes through
    /// the Log facade at HELP level so the line lands in the buffer + the editor Output panel WITHOUT a
    /// <c>[::client::INFO]</c> header (HELP is bare-message at every dev level — DP's <c>LOG_HELP</c>) — typed
    /// console replies shouldn't disappear from the scrollback the next time the user reopens the console, and
    /// shouldn't gain a header at developer 1+.</summary>
    public void Print(string line) => Log.Help(line ?? "");

    /// <summary>The same for a line whose channel the caller knows, instead of one guessed from its text.</summary>
    public void Print(string line, ConsoleChannel channel) => Log.Help(line ?? "", channel);

    /// <summary>Clear the visible scrollback (the <c>clear</c> command). The Log buffer is preserved so
    /// reopening the console after `clear` still shows the history — matches DP's <c>con_clear</c> which
    /// scrolls past, not erases the journal.</summary>
    public void Clear()
    {
        _store.Clear();
        _hits = 0;
        ClearView();
        FollowOutput();
    }

    private void ClearView()
    {
        _movingScroll = true;
        _output.Clear();
        _paragraphs.Clear();
        _movingScroll = false;
    }

    /// <summary>Live handler installed on <see cref="Log.EntryRecorded"/>: render the entry at the current dev
    /// level if it would be visible. Deferred because logs may be emitted off the main thread / mid-frame.</summary>
    private void OnLogEntry(LogEntry entry)
    {
        if (_exiting)
            return;
        // Asked here and not below: by then the command has finished. Another thread's line is nobody's reply.
        bool isReply = _executing && System.Environment.CurrentManagedThreadId == _mainThread;
        Callable.From(() =>
        {
            if (_exiting || entry.Sequence <= _renderedThrough)
                return;                        // the second: a full render since then has it already
            int dev = CurrentDeveloper();
            if (!Log.IsVisibleAt(entry.Level, dev))
                return;
            string? rendered = Log.Render(entry, dev);
            if (rendered is null)
                return;
            AddLine(entry, rendered, isReply, live: true);
        }).CallDeferred();
    }

    /// <summary>Re-render the entire scrollback from the Log ring buffer at the current <c>developer</c>
    /// level. Called on _Ready, after Initialize wires the live cvar, and whenever `developer` changes —
    /// switching from 0 → 1 reveals previously buffered Trace lines; switching back hides them.</summary>
    private void RebuildScrollback()
    {
        if (_exiting || _output == null || !GodotObject.IsInstanceValid(_output))
            return;
        int dev = CurrentDeveloper();
        if (dev == _renderedDeveloper && _output.GetParagraphCount() > 0)
            return; // nothing to do — already at this level and scrollback isn't empty
        bool first = _renderedDeveloper < 0;
        IReadOnlyList<LogEntry> entries = Log.BufferSnapshot();
        _store.Reload(keepUnread: !first, fill: () =>
        {
            AddLine(new LogEntry(LogLevel.Help, "", "", "", 0, "", channel: ConsoleChannel.System, timeUtc: DateTime.UtcNow), // capture-audit: dev console welcome log timestamp; console is closed during capture
                "^8VortexArena console. ^7help^8 for a hint, ^7search <words>^8 to find a setting, ^7`^8 to close. " +
                $"developer = ^7{dev}^8.", isReply: false, live: false);
            foreach (LogEntry e in entries)
            {
                _renderedThrough = Math.Max(_renderedThrough, e.Sequence);
                if (Log.IsVisibleAt(e.Level, dev) && Log.Render(e, dev) is string rendered)
                    AddLine(e, rendered, isReply: false, live: false);
            }
        });
        ClearView();
        _heldId = 0;
        _scroll.Resume();
        RebuildView();
        _renderedDeveloper = dev;
    }

    /// <summary>The live <c>developer</c> level (0 when no cvar store is wired yet — early in _Ready).</summary>
    private int CurrentDeveloper() => _cvars is null ? 0 : (int)_cvars.GetFloat("developer");

    /// <summary>The scrollback as plain text with its Quake <c>^</c> colour codes intact — what <c>condump</c>
    /// writes. Same source and same developer-level filter the visible scrollback is rendered from, so the file
    /// matches what is on screen.</summary>
    private string BuildScrollbackText()
    {
        int dev = CurrentDeveloper();
        var sb = new System.Text.StringBuilder();
        foreach (LogEntry e in Log.BufferSnapshot())
        {
            if (!Log.IsVisibleAt(e.Level, dev))
                continue;
            if (Log.Render(e, dev) is string rendered)
                sb.Append(rendered).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// gl_draw.c DrawQ_GetTextColor: every text colour is "colour * r_textcontrast + r_textbrightness" (0.8 and
    /// 0.2 in Xonotic), so ^0 black reads as a fifth grey and ^4 blue is not lost on the dark console. The
    /// scrollback is BBCode, so the rule is applied to each <c>[color=#rrggbb]</c> as the line is appended.
    /// </summary>
    private static string LiftColors(string bbcode)
    {
        const string tag = "[color=#";
        int at = bbcode.IndexOf(tag, StringComparison.Ordinal);
        if (at < 0) return bbcode;
        VortexArena.Legacy.Presentation.LegacyTextLook look = VortexArena.Game.Text.DpText.Look;
        if (look.Contrast == 1f && look.Brightness == 0f) return bbcode;
        var sb = new System.Text.StringBuilder(bbcode.Length);
        int from = 0;
        while (at >= 0)
        {
            int hex = at + tag.Length;
            sb.Append(bbcode, from, hex - from);
            from = hex;
            if (hex + 6 < bbcode.Length && bbcode[hex + 6] == ']'
                && int.TryParse(bbcode.AsSpan(hex, 6), System.Globalization.NumberStyles.HexNumber, null, out int rgb))
            {
                for (int shift = 16; shift >= 0; shift -= 8)
                {
                    float channel = ((rgb >> shift) & 0xFF) / 255f * look.Contrast + look.Brightness;
                    sb.Append(((int)MathF.Round(Math.Clamp(channel, 0f, 1f) * 255f)).ToString("x2"));
                }
                from = hex + 6;
            }
            at = bbcode.IndexOf(tag, from, StringComparison.Ordinal);
        }
        sb.Append(bbcode, from, bbcode.Length - from);
        return sb.ToString();
    }

    /// <summary>
    /// Drop the oldest lines past the cap. When the view is frozen the text being read must not move: lines are
    /// only taken from above it, and the scroll offset is reduced by exactly their height.
    /// </summary>
    private void TrimScrollback()
    {
        int count = _output.GetParagraphCount();
        if (!_scroll.TrimDue(count))
            return;
        VScrollBar bar = _output.GetVScrollBar();
        double offset = bar.Value;
        int firstVisible = _scroll.IsFrozen
            ? ConsoleScrollState.FirstVisibleLine(count, offset, line => _output.GetParagraphOffset(line))
            : 0;
        int remove = _scroll.LinesToTrim(count, firstVisible);
        if (remove <= 0)
            return;

        double removedHeight = _scroll.IsFrozen ? _output.GetParagraphOffset(remove) - _output.GetParagraphOffset(0) : 0;
        _movingScroll = true;
        for (int i = 0; i < remove; i++)
            _output.RemoveParagraph(0);
        _paragraphs.TrimStart(remove);
        if (_scroll.IsFrozen)
        {
            _output.GetContentHeight();        // lays the text out again now, so the scrollbar has its new range
            bar.Value = ConsoleScrollState.OffsetAfterTrim(offset, removedHeight);
        }
        _movingScroll = false;
    }

    // =============================================================================================
    //  scrollback paging (DP con_backscroll)
    // =============================================================================================

    /// <summary>How many text lines the scrollback currently shows.</summary>
    private int VisibleLines()
        => Math.Max(1, (int)(_output.Size.Y / Math.Max(1, _styledFontPx + 2)));

    /// <summary>DP's half-page PgUp/PgDn step, in text lines.</summary>
    private int HalfPageLines() => Math.Max(1, VisibleLines() / 2);

    /// <summary>DP's quarter-page Ctrl+PgUp/PgDn (and Shift+wheel) step, in text lines.</summary>
    private int QuarterPageLines() => Math.Max(1, VisibleLines() / 4);

    /// <summary>Scroll the scrollback by <paramref name="lines"/> (negative = toward older text).</summary>
    private void ScrollLines(int lines)
    {
        _output.GetVScrollBar().Value += lines * LineHeight;      // OnScrollbarMoved freezes or resumes
    }

    /// <summary>One scrollback line's height in pixels, near enough for scroll steps.</summary>
    private double LineHeight => Math.Max(1, _styledFontPx + 2);

    /// <summary>
    /// The scrollbar moved and it was the user's doing (wheel, drag, a paging key). Away from the bottom the view
    /// freezes there; back at the bottom it follows again. Half a line of tolerance: the smallest step a user can
    /// take is one line.
    /// </summary>
    private void OnScrollbarMoved(double value)
    {
        if (_movingScroll)
            return;
        _jumpProgress = -1;
        VScrollBar bar = _output.GetVScrollBar();
        bool wasFrozen = _scroll.IsFrozen;
        _scroll.OnScrolled(value, bar.MaxValue, bar.Page, LineHeight * 0.5);
        _heldId = 0;                           // the user chose another place
        if (_scroll.IsFrozen && !wasFrozen)
            _frozenAtId = _store.LastId;
        else if (wasFrozen && !_scroll.IsFrozen)
            MarkShownSeen();
        if (_output.ScrollFollowing == _scroll.IsFrozen)
            _output.ScrollFollowing = !_scroll.IsFrozen;
    }

    /// <summary>Go to the newest line at once and follow new output.</summary>
    private void FollowOutput()
    {
        _heldId = 0;
        FollowNow();
        MarkShownSeen();
    }

    /// <summary>The newest line is in view, so what the chosen channel holds has been seen.</summary>
    private void MarkShownSeen()
    {
        if (IsOpen && _filter.Words.Count == 0 && _filter.Channel is { } channel)
            _store.MarkSeen(channel);
    }

    private void FollowNow()
    {
        _jumpProgress = -1;
        _scroll.Resume();
        _movingScroll = true;
        _output.ScrollFollowing = true;
        _output.ScrollToLine(Math.Max(0, _output.GetLineCount() - 1));
        VScrollBar bar = _output.GetVScrollBar();
        bar.Value = bar.MaxValue;
        _movingScroll = false;
    }

    /// <summary>The jump button: the same, but gliding there.</summary>
    private void JumpToBottom()
    {
        _scroll.Resume();
        _heldId = 0;
        MarkShownSeen();
        _jumpFrom = _output.GetVScrollBar().Value;
        _jumpProgress = 0;
    }

    private void AdvanceJump(double delta)
    {
        if (_jumpProgress < 0)
            return;
        _jumpProgress += delta / JumpSeconds;
        if (_jumpProgress >= 1)
        {
            FollowOutput();
            return;
        }
        VScrollBar bar = _output.GetVScrollBar();
        _movingScroll = true;
        bar.Value = ConsoleScrollState.JumpOffset(_jumpFrom, bar.MaxValue - bar.Page, _jumpProgress);
        _movingScroll = false;
    }

    private void UpdateJumpButton()
    {
        if (_jumpButton.Visible != _scroll.IsFrozen)
            _jumpButton.Visible = _scroll.IsFrozen;
        if (_scroll.IsFrozen && _jumpButton.Text != _scroll.BadgeText)
            _jumpButton.Text = _scroll.BadgeText;
    }

    /// <summary>DP Ctrl+Home / Ctrl+End: jump to the oldest / newest console text.</summary>
    private void ScrollToEnd(bool top)
    {
        if (top)
            _output.GetVScrollBar().Value = 0;
        else
            FollowOutput();
    }

    // =============================================================================================
    //  key handling (DP Key_Console + Key_Parse_CommonKeys)
    // =============================================================================================

    /// <summary>
    /// The console's key map, called from the focused input line for every key press. Returns true when the key
    /// was consumed (so Godot's <see cref="LineEdit"/> never also sees it).
    ///
    /// <para>Only the keys DP has AND Godot's LineEdit does not already implement are handled here. Word-wise
    /// caret motion (Ctrl+Left/Right), Home/End, Ctrl+Backspace/Delete, copy/cut and undo are
    /// native LineEdit behaviour that matches <c>Key_Parse_CommonKeys</c> closely enough to leave alone.
    /// DP's Insert-key overwrite mode has no LineEdit equivalent and is not reproduced.</para>
    /// </summary>
    private bool HandleKey(InputEventKey k)
    {
        bool ctrl = k.CtrlPressed, shift = k.ShiftPressed, alt = k.AltPressed;
        // DP forbids Ctrl+Alt shortcuts outright: on several non-English layouts AltGr emulates Ctrl+Alt, so
        // claiming those combos would eat the characters they type.
        if (ctrl && alt)
            return false;
        bool plain = !ctrl && !shift && !alt;

        if (HandleDrawerKey(k, plain))
            return true;

        // At the end of the line, the keys that would move the caret right take the suggestion drawn there.
        if ((plain && k.Keycode is Key.Right or Key.End || ctrl && !shift && k.Keycode == Key.E) && AcceptGhost())
            return true;

        switch (k.Keycode)
        {
            // ---- submit ----
            case Key.Enter or Key.KpEnter when !ctrl && !alt:
                Submit(_input.Text);
                return true;

            // ---- history ----
            case Key.Up when plain:
            case Key.P when ctrl:
                Fetch(_history.Up(_input.Text));
                return true;
            case Key.Down when plain:
            case Key.N when ctrl:
                Fetch(_history.Down());
                return true;
            case Key.Comma when ctrl:
                Fetch(_history.First(_input.Text));
                return true;
            case Key.Period when ctrl:
                Fetch(_history.Last(_input.Text));
                return true;

            // ---- history search (DP Ctrl+R / Ctrl+Shift+R, and its Ctrl+F on Ctrl+Shift+F: plain Ctrl+F filters) ----
            // These POINT at a match and echo it without fetching, so repeating the key keeps walking; the next
            // Up/Down is what pulls the found line into the edit line.
            case Key.R when ctrl && shift:
                EchoHistoryMatch(_history.FindForwards(_input.Text));
                return true;
            case Key.R when ctrl:
                EchoHistoryMatch(_history.FindBackwards(_input.Text));
                return true;
            case Key.F when ctrl && shift:
                PrintHistoryMatches(_input.Text);
                return true;

            // ---- completion ----
            case Key.Tab when ctrl:
                Apply(_commands?.Completion.AppendCvarValue(_input.Text, _input.CaretColumn));
                return true;
            case Key.Tab when !alt:
            case Key.Backtab when !alt:                 // what X11 sends for Shift+Tab
                Apply(_commands?.Completion.Cycle(_input.Text, _input.CaretColumn,
                    reverse: shift || k.Keycode == Key.Backtab));
                return true;

            // ---- line editing DP has and LineEdit does not ----
            case Key.U when ctrl:                       // vi/readline ^u: discard the line
                SetInputText("");
                return true;
            case Key.A when ctrl && shift:              // the native Ctrl+A, moved to make room for readline's
                _input.SelectAll();
                return true;
            case Key.A when ctrl:                       // readline ^a: start of line
                _input.Deselect();
                _input.CaretColumn = 0;
                return true;
            case Key.E when ctrl:                       // readline ^e: end of line
                _input.Deselect();
                _input.CaretColumn = _input.Text.Length;
                return true;
            case Key.W when ctrl:                       // readline ^w: delete the word before the caret
                SetInput(ConsoleLineEditing.DeleteWordBack(_input.Text, _input.CaretColumn));
                return true;
            case Key.K when ctrl:                       // readline ^k: delete to the end of the line
                SetInput(ConsoleLineEditing.KillToEnd(_input.Text, _input.CaretColumn));
                return true;
            case Key.Q when ctrl:                       // zsh ^q: park the line in history without running it
                Remember(_input.Text);
                SetInputText("");
                return true;
            case Key.L when ctrl:                       // readline ^l: clear the screen
                Clear();
                return true;
            case Key.H when ctrl:                       // readline ^h: backspace
                Backspace();
                return true;

            // ---- scrollback ----
            case Key.Pageup when ctrl:
                ScrollLines(-QuarterPageLines());
                return true;
            case Key.Pageup when plain:
                ScrollLines(-HalfPageLines());
                return true;
            case Key.Pagedown when ctrl:
                ScrollLines(QuarterPageLines());
                return true;
            case Key.Pagedown when plain:
                ScrollLines(HalfPageLines());
                return true;
            case Key.Home when ctrl:
                ScrollToEnd(top: true);
                return true;
            case Key.End when ctrl:
                ScrollToEnd(top: false);
                return true;

            // ---- text zoom (DP Ctrl+= / Ctrl+- / Ctrl+0 on con_textsize) ----
            case Key.Equal or Key.Plus or Key.KpAdd when ctrl:
                ZoomText(+1);
                return true;
            case Key.Minus or Key.KpSubtract when ctrl:
                ZoomText(-1);
                return true;
            case Key.Key0 when ctrl:
                ResetTextSize();
                return true;
        }
        return false;
    }

    /// <summary>Run the typed line: echo it as DP does (<c>]command</c>), record it, and interpret it.</summary>
    private void Submit(string text)
    {
        SetInputText("");
        if (string.IsNullOrWhiteSpace(text))
        {
            _history.Push("");        // resets the history cursor to "editing a fresh line"
            return;
        }

        FollowOutput();
        // Remembered before it runs, so that `history` lists itself as it does in DP.
        Execute(text, echoed: () => Remember(text));
    }

    /// <summary>The line with the value of any private cvar (<c>rcon_password</c>) masked.</summary>
    private string Redact(string line)
        => _cvars is null ? line : ConsoleRedaction.Redact(line, _cvars.IsPrivate);

    /// <summary>Add a line to the history, unless it carries a password: the history is saved to a file.</summary>
    private void Remember(string line) => _history.Push(Redact(line) == line ? line : "");

    /// <summary>Put a history line into the input (null = the history had nothing to move to).</summary>
    private void Fetch(string? line)
    {
        if (line is not null)
            SetInputText(line);
    }

    /// <summary>Echo a history search hit the way DP does: green index, then the line — without fetching it.</summary>
    private void EchoHistoryMatch((int Index, string Line)? hit)
    {
        if (hit is not { } h)
            return;
        Print($"^2{h.Index + 1}^7 {h.Line}");
    }

    /// <summary>DP Ctrl+F: list every history line matching what is typed so far, the current one highlighted.</summary>
    private void PrintHistoryMatches(string partial)
    {
        Print($"History commands containing \"{partial}\":");
        var matches = _history.FindAll(partial);
        foreach ((int index, string line, bool current) in matches)
            Print($"{(current ? "^2" : "^3")}{index}^7 {line}");
        Print($"{matches.Count} result{(matches.Count == 1 ? "" : "s")}");
    }

    /// <summary>Apply a completion outcome: print whatever it wants shown, then take its line + caret.</summary>
    private void Apply(CompletionOutcome? outcome)
    {
        if (outcome is not { } o)
            return;
        if (o.Output.Count > 0)
            FollowOutput();            // the list is the answer to a key just pressed; do not print it out of sight
        foreach (string line in o.Output)
            Print(line);
        _drawer?.Close();
        PutText(o.Line, o.Caret);
    }

    private void Backspace()
    {
        int caret = _input.CaretColumn;
        if (caret <= 0)
            return;
        SetInput((_input.Text.Remove(caret - 1, 1), caret - 1));
    }

    /// <summary>
    /// DP's console paste (<c>Key_Parse_CommonKeys</c> Ctrl+V): newlines become <c>; </c> so a multi-line block
    /// copied out of a config pastes as one runnable line instead of being silently truncated at the first
    /// break, which is what a plain single-line paste would do.
    /// </summary>
    private void PasteText(string clip)
    {
        if (string.IsNullOrEmpty(clip))
            return;
        string flat = clip.ReplaceLineEndings("; ").Replace('\t', ' ');
        // Godot columns count Unicode code points, unlike C# string offsets.
        if (_input.HasSelection())
        {
            int from = _input.GetSelectionFromColumn();
            _input.DeleteText(from, _input.GetSelectionToColumn());
            _input.Deselect();
            _input.CaretColumn = from;
        }
        _input.InsertTextAtCaret(flat);
        _output.Deselect();
        RefreshDrawer();
    }

    /// <summary>DP Ctrl+= / Ctrl+-: step <c>con_textsize</c> within its 1..128 bounds.</summary>
    private void ZoomText(int step)
    {
        if (_cvars is null)
            return;
        int size = (int)Mathf.Clamp(CvarOr("con_textsize", 8f) + step, 1f, 128f);
        _cvars.Set("con_textsize", size.ToString(System.Globalization.CultureInfo.InvariantCulture));
        RefreshStyle(force: true);
    }

    /// <summary>DP Ctrl+0: back to the shipped <c>con_textsize</c> default.</summary>
    private void ResetTextSize()
    {
        if (_cvars is null)
            return;
        string def = _cvars.GetDefault("con_textsize");
        _cvars.Set("con_textsize", string.IsNullOrEmpty(def) ? "8" : def);
        RefreshStyle(force: true);
    }

    /// <summary>An editing key changed the line: the drawer follows, as it does when typing.</summary>
    private void SetInput((string Text, int Caret) edit)
    {
        PutText(edit.Text, edit.Caret);
        RefreshDrawer();
    }

    /// <summary>The whole line was replaced (history, clearing): no list pops up over it.</summary>
    private void SetInputText(string s)
    {
        _drawer?.Close();
        PutText(s, s.Length);
    }

    // =============================================================================================
    //  history persistence (DP Key_History_Init / _Shutdown)
    // =============================================================================================

    private void LoadHistory()
    {
        try
        {
            if (!Godot.FileAccess.FileExists(HistoryPath))
                return;
            using Godot.FileAccess f = Godot.FileAccess.Open(HistoryPath, Godot.FileAccess.ModeFlags.Read);
            if (f is not null)
                _history.Load(f.GetAsText());
        }
        catch (Exception ex)
        {
            Log.Trace($"[console] could not read {HistoryPath}: {ex.Message}");
        }
    }

    private void SaveHistory()
    {
        try
        {
            // With nothing to save, still empty an existing file: `history -c` has to stick.
            if (_history.Count == 0 && !Godot.FileAccess.FileExists(HistoryPath))
                return;
            using Godot.FileAccess f = Godot.FileAccess.Open(HistoryPath, Godot.FileAccess.ModeFlags.Write);
            f?.StoreString(_history.Save());
        }
        catch (Exception ex)
        {
            Log.Trace($"[console] could not write {HistoryPath}: {ex.Message}");
        }
    }

    /// <summary>Write a console-produced file (currently <c>condump</c>) into the user data directory. Returns
    /// the resolved path on success, null on failure — the command reports either way.</summary>
    private static string? WriteUserFile(string name, string text)
    {
        try
        {
            string path = UserPaths.Resolve(name.Replace('\\', '/').TrimStart('/'));
            using Godot.FileAccess f = Godot.FileAccess.Open(path, Godot.FileAccess.ModeFlags.Write);
            if (f is null)
                return null;
            f.StoreString(text);
            return path;
        }
        catch (Exception ex)
        {
            Log.Trace($"[console] condump failed: {ex.Message}");
            return null;
        }
    }
}

/// <summary>
/// The console's layered background — DP <c>Con_DrawConsole</c>'s three <c>gfx/conback*</c> passes.
///
/// <para>Each layer is the SAME size as the whole screen and is positioned so its bottom edge sits at the
/// console's bottom (DP draws at <c>y = lines - vid_conheight</c>); the drop-down clips the rest. That is why
/// Xonotic's artwork reads correctly at any <c>scr_conheight</c> — you are always looking at the bottom slice
/// of a full-screen image, never a squashed one.</para>
///
/// <para>Layers 2 and 3 scroll at their own rates over layer 1 (<c>scr_conscroll2_*</c>/<c>3_*</c>), which is
/// what gives the Xonotic console its drifting look; the scroll offset wraps, so the texture repeat mode is
/// enabled on this control. Everything is tinted by <c>scr_conbrightness</c> and faded by
/// <c>scr_conalpha × scr_conalpha{,2,3}factor</c>. With no artwork mounted it falls back to DP's flat black
/// fill at the same alpha, so the console is still readable when content is missing — DP passes
/// <c>CACHEPICFLAG_FAILONMISSING</c> for exactly that reason.</para>
/// </summary>
public partial class ConsoleBackground : Control
{
    /// <summary>DP <c>host.realtime</c> as the scroll clock. Advanced by the overlay only while the console is
    /// open, so a closed console costs nothing.</summary>
    private double _clock;

    public override void _Ready()
    {
        // The scroll offsets run past the texture bounds and must wrap rather than clamp (DP's
        // CACHEPICFLAG_NOCLAMP for the scrolling layers).
        TextureRepeat = TextureRepeatEnum.Enabled;
    }

    /// <summary>Advance the scroll clock and repaint (only called while the console is showing).</summary>
    public void Advance(double delta)
    {
        _clock += delta;
        QueueRedraw();
    }

    public override void _Draw()
    {
        Vector2 size = Size;
        if (size.X <= 0f || size.Y <= 0f)
            return;

        float baseAlpha = Cvar("scr_conalpha", 1f);
        float brightness = Cvar("scr_conbrightness", 1f);

        // Layer 1 doubles as the fallback fill: if the art is missing (or brightness is ~0), DP fills black.
        float alpha1 = baseAlpha * Cvar("scr_conalphafactor", 1f);
        if (alpha1 > 0f)
        {
            Texture2D? back = brightness >= 0.01f ? VortexArena.Game.Hud.TextureCache.Get("gfx/conback") : null;
            if (back is not null)
                DrawLayer(back, size, brightness, alpha1, Cvar("scr_conscroll_x", 0f), Cvar("scr_conscroll_y", 0f));
            else
                DrawRect(new Rect2(Vector2.Zero, size), new Color(0f, 0f, 0f, Mathf.Clamp(alpha1, 0f, 1f)));
        }

        float alpha2 = baseAlpha * Cvar("scr_conalpha2factor", 0f);
        if (alpha2 > 0f && VortexArena.Game.Hud.TextureCache.Get("gfx/conback2") is { } back2)
            DrawLayer(back2, size, brightness, alpha2, Cvar("scr_conscroll2_x", 0f), Cvar("scr_conscroll2_y", 0f));

        float alpha3 = baseAlpha * Cvar("scr_conalpha3factor", 0f);
        if (alpha3 > 0f && VortexArena.Game.Hud.TextureCache.Get("gfx/conback3") is { } back3)
            DrawLayer(back3, size, brightness, alpha3, Cvar("scr_conscroll3_x", 0f), Cvar("scr_conscroll3_y", 0f));

        DrawEmblem(size, brightness, baseAlpha * Cvar("scr_conlogo_alpha", 0.12f));

        // A hairline at the bottom edge separates the drop-down from the game behind it. DP gets this for free
        // from the conback artwork's own border; ours has to survive the missing-art fallback too.
        DrawRect(new Rect2(0f, size.Y - 1f, size.X, 1f), new Color(0.5f, 0.6f, 0.75f, 0.55f));
    }

    /// <summary>
    /// The Vortex Arena emblem as a faint watermark. Drawn on its own rather than baked into a conback layer,
    /// because those are stretched to the window's shape (as in DP) and a logo inside one is distorted with it.
    /// </summary>
    private void DrawEmblem(Vector2 size, float brightness, float alpha)
    {
        if (alpha <= 0f || VortexArena.Game.Hud.TextureCache.GetFirst(
                "res://branding/vortex-arena-emblem.svg", "res://branding/vortex-arena-1024.png") is not { } emblem)
            return;
        Vector2 tex = emblem.GetSize();
        ConsoleRect at = ConsoleLogoLayout.Fit(size.X, size.Y, tex.X, tex.Y);
        float b = Mathf.Clamp(brightness, 0f, 1f);
        DrawTextureRect(emblem, new Rect2(at.X, at.Y, at.Width, at.Height), tile: false,
            new Color(b, b, b, Mathf.Clamp(alpha, 0f, 1f)));
    }

    /// <summary>
    /// One conback pass: the full-screen-sized image with its BOTTOM edge at the console's bottom, its source
    /// region offset by the layer's scroll rate (wrapping, hence <see cref="TextureRepeatEnum.Enabled"/>).
    /// </summary>
    private void DrawLayer(Texture2D tex, Vector2 size, float brightness, float alpha, float scrollX, float scrollY)
    {
        Vector2 screen = GetViewportRect().Size;
        if (screen.Y <= 0f)
            screen = size;

        // DP: sx = scr_conscroll_x * realtime, then keeps only the fraction — the offset wraps once per second
        // per unit of scroll rate.
        double sx = scrollX * _clock; sx -= Math.Floor(sx);
        double sy = scrollY * _clock; sy -= Math.Floor(sy);

        Vector2 texSize = tex.GetSize();
        var src = new Rect2((float)(sx * texSize.X), (float)(sy * texSize.Y), texSize.X, texSize.Y);
        // Bottom-aligned full-screen destination (DP's `0, lines - vid_conheight, vid_conwidth, vid_conheight`).
        var dst = new Rect2(0f, size.Y - screen.Y, size.X, screen.Y);

        float b = Mathf.Clamp(brightness, 0f, 1f);
        DrawTextureRectRegion(tex, dst, src, new Color(b, b, b, Mathf.Clamp(alpha, 0f, 1f)));
    }

    private static float Cvar(string name, float fallback)
    {
        CvarService c = MenuState.Cvars;
        if (!c.Has(name))
            return fallback;
        string raw = c.GetString(name);
        return string.IsNullOrWhiteSpace(raw) ? fallback : c.GetFloat(name);
    }
}

/// <summary>
/// The console input line — a <see cref="LineEdit"/> that hands every key press to the console's own key map
/// (<see cref="HandleKey"/>) before Godot's built-in editing sees it, and consumes the ones the console claims
/// via <see cref="Control.AcceptEvent"/>.
///
/// <para>Consuming matters for more than tidiness: Tab would otherwise move focus, the arrows would only move
/// the caret, and Enter would reach the native <see cref="LineEdit"/> submit path — which drops keyboard focus
/// from the field, forcing a re-click before the next command could be typed.</para>
///
/// <para>Anything the console does NOT claim falls through to the native handling, which is deliberate: Godot's
/// LineEdit already implements most of DP's <c>Key_Parse_CommonKeys</c> (word-wise caret motion, Home/End,
/// Ctrl+Backspace/Delete, select-all, copy/cut, undo) and reimplementing it here would only be a worse copy.</para>
/// </summary>
public partial class ConsoleLineEdit : LineEdit
{
    /// <summary>The console's key map. Returns true to consume the key.</summary>
    public Func<InputEventKey, bool>? HandleKey;

    /// <summary>The suggested rest of the line, drawn faintly after the text ("" = none).</summary>
    public string Ghost { get; private set; } = "";

    private static readonly StringName FontName = "font";
    private static readonly StringName FontSizeName = "font_size";

    public void SetGhost(string ghost)
    {
        if (ghost == Ghost)
            return;
        Ghost = ghost;
        QueueRedraw();
    }

    public override void _Draw()
    {
        // Once the text is wider than the box it scrolls, and its end is no longer where it is measured to be.
        if (Ghost.Length == 0 || GetScrollOffset() != 0f)
            return;
        Font font = GetThemeFont(FontName);
        int px = GetThemeFontSize(FontSizeName);
        float x = font.GetStringSize(Text, HorizontalAlignment.Left, -1, px).X;
        float baseline = (Size.Y - font.GetHeight(px)) * 0.5f + font.GetAscent(px);
        DrawString(font, new Vector2(x, baseline), Ghost, HorizontalAlignment.Left, -1, px, new Color(1f, 1f, 1f, 0.3f));
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (@event is not InputEventKey { Pressed: true } k)
            return;
        // Echo (auto-repeat) is allowed through for the keys where holding is natural — history stepping and
        // scrollback paging — which is what DP does; the rest are edge-triggered anyway.
        if (HandleKey?.Invoke(k) ?? false)
            AcceptEvent();
    }
}
