using System;
using System.Collections.Generic;
using System.Text;
using Godot;
using VortexArena.Common.Config;

namespace VortexArena.Game.Menu;

/// <summary>
/// The menu's console-command dispatcher — the C# stand-in for the engine command layer the QuakeC menu
/// pokes through <c>cmd</c> / command buttons (<c>makeXonoticCommandButton(label, "vid_restart")</c>,
/// <c>"snd_restart"</c>, <c>"disconnect"</c>, <c>"quit"</c>, <c>set</c>/<c>toggle</c>, …). A command string may
/// hold several <c>;</c>-separated statements and embed <c>$cvar</c> / <c>${cvar}</c> expansions, exactly like
/// the stock configs; we split, expand, tokenize, and dispatch each.
///
/// cvar statements (<c>set</c>/<c>seta</c>/<c>toggle</c>/<c>inc</c>/<c>dec</c>/<c>reset…</c>) act on the shared
/// <see cref="MenuState.Cvars"/> store directly. Engine actions that need the host (quit, disconnect, video/
/// audio restart, starting a map) are exposed as hooks the <see cref="Shell"/> wires once at boot. Anything we
/// don't recognise is logged rather than silently dropped — honest about what has no client backend yet.
/// </summary>
public static class MenuCommand
{
    // ---- host hooks (wired once by Shell) ----------------------------------------------------------------

    /// <summary><c>quit</c> — leave the application.</summary>
    public static Action? Quit;

    /// <summary><c>disconnect</c> — leave the current match and return to the main menu.</summary>
    public static Action? Disconnect;

    /// <summary><c>togglemenu</c> — the DP engine command bound to Escape: toggle the in-game pause menu.
    /// Arg 0 = force close; any other value (or no arg) = toggle (open if closed, close/pop if open).</summary>
    public static Action<int>? ToggleMenu;

    /// <summary><c>vid_restart</c> — re-apply the video mode (resolution/fullscreen/vsync) to the window.</summary>
    public static Action? VideoRestart;

    /// <summary><c>snd_restart</c> — re-apply audio settings to the buses.</summary>
    public static Action? AudioRestart;

    /// <summary><c>map NAME</c> / <c>menu_cmd map NAME</c> — start a local match on the given map.</summary>
    public static Action<string>? StartMap;

    /// <summary>
    /// <c>editor [map]</c> — host a map in the editor gametype. Empty string means "the one already
    /// running", so the editor is reachable from wherever you are without a trip through the menu.
    /// </summary>
    public static Action<string>? StartEditor;

    /// <summary><c>connect ADDR</c> — connect to a server.</summary>
    public static Action<string>? Connect;

    /// <summary><c>reconnect</c> — reconnect to the last connected server.</summary>
    public static Action? Reconnect;

    /// <summary>Play a demo selected from the mounted native game data. The second argument enables timedemo.</summary>
    public static Action<string, bool>? PlayDemo;

    /// <summary>[T75] Play a native demo (<c>.xgd</c>) and preview a camera-path script (<c>.xgcs</c>) over it.</summary>
    public static Action<string, string>? PlayDemoWithScript;

    /// <summary>[T65 x T75] Render one export job (the Demos tab's Export video dialog) through the capture runner;
    /// returns the line to show. The job carries its own settings (the cvars are not changed).</summary>
    public static Func<VortexArena.Net.Capture.CaptureJob, string>? ExportDemo;

    /// <summary>[T65 x T75] The export dialog's defaults: the <c>capturevideo_*</c> cvars and the output folder.</summary>
    public static Func<(VortexArena.Net.Capture.CaptureSettings Defaults, string OutputDir)>? CaptureDefaults;

    /// <summary>[T75] A demo the Demos tab lists, as an OS file the capture runner can open (a <c>.dem</c> from the game's
    /// file system is copied out first; a <c>.xgd</c> already is one). Null with the reason when it cannot be.</summary>
    public static Func<string, (string? Path, string? Error)>? StageDemoForCapture;

    /// <summary>
    /// QC <c>menu_restart</c> — rebuild the menu (re-runs <c>m_init_delayed</c>: re-apply the skin + rebuild the
    /// window). The faithful effect of a skin or language change: re-translate / re-style the live front-end.
    /// Wired by <see cref="Shell"/> to rebuild the <see cref="MenuRoot"/>'s theme + current screen. Inert (logged)
    /// when unwired (e.g. headless tests).
    /// </summary>
    public static Action? MenuRestart;

    // ---- nav verbs + the live-match gameplay channel (T50) -------------------------------------------------

    /// <summary>
    /// QC <c>m_goto(name, true)</c> — open the named dialog AND hide the menu when that dialog is closed (so a
    /// pause-menu "Servers"/"Profile"/"Input" drops the player back INTO the match on Back). Wired by
    /// <see cref="Shell"/> to push the registered dialog with resume-on-close bookkeeping.
    /// </summary>
    public static Action<string, IReadOnlyList<string>>? OpenDialog;

    /// <summary>
    /// QC <c>m_goto(name, false)</c> — open the named dialog OVER the menu, keeping the menu open when the dialog
    /// is closed (the <c>nexposee</c>/<c>servers</c>/<c>profile</c>/<c>settings</c> family). Wired by
    /// <see cref="Shell"/>.
    /// </summary>
    public static Action<string>? OpenDialogOverlay;

    /// <summary>QC <c>closemenu &lt;name&gt; [args]</c> — deliver input and close the named dialog if focused.</summary>
    public static Action<string, IReadOnlyList<string>>? CloseDialog;

    /// <summary>Live <c>_teams_available</c> bitmask for <see cref="DialogTeamSelect"/> (reads the active standalone
    /// legacy session's cvar store when present, else <see cref="MenuState.Cvars"/>).</summary>
    public static Func<int>? TeamsAvailable;

    /// <summary>
    /// The menu → live-match gameplay-command channel: the C# stand-in for the engine command layer that the QC
    /// command buttons (<c>"join"</c>/<c>"spec"</c>/<c>"ready"</c>/<c>"cmd ..."</c>) poke. Wired by
    /// <see cref="Shell"/> to the SAME path the console uses (local listen-server world, else the remote
    /// string-command channel). This is the canonical way a menu button reaches the running match — without it
    /// the join/spectate/leave buttons are inert (logged only).
    /// </summary>
    public static Action<string>? SendGameCommand;

    /// <summary>
    /// DP <c>commandmode &lt;prefill&gt;</c> — open the in-game command prompt with a half-typed line the player
    /// finishes (the submitted text runs as a command, not chat). Wired by <c>Shell</c> to the ChatPrompt; used by
    /// the interactive scoreboard's Ctrl+T (QC <c>commandmode tell "&lt;player&gt;^7"</c>). Passing the prefill
    /// through this hook rather than an <c>ExecuteLine("commandmode …")</c> string keeps a player name containing
    /// spaces or quotes intact — a re-tokenized command line would drop the quoting.
    /// </summary>
    public static Action<string>? OpenCommandPrompt;

    /// <summary>
    /// In-match Escape claim for the interactive scoreboard (QC HUD_Scoreboard_InputEvent's ESC branch + the
    /// TAB+ESC opener in main.qc:545). Returns true when it consumed the key, so <c>Shell</c> stops before the
    /// pause menu. Wired by the play path; null (and inert) at the menu.
    /// </summary>
    public static Func<bool>? ScoreboardEscape;

    /// <summary>Apply a temporary scoreboard layout in the current native match. Null reloads the saved layout.</summary>
    public static Action<string?>? ApplyScoreboardColumns;

    /// <summary>
    /// QC gamestatus test (<c>gamestatus &amp; (GAME_ISSERVER|GAME_CONNECTED)</c>): is a match currently live?
    /// Drives the Leave-match button's disabled state (leavematchbutton.qc). Wired by <see cref="Shell"/>;
    /// defaults to false (no match) when unwired.
    /// </summary>
    public static Func<bool>? InMatch;

    // What the quick menu shows about the running match, for both client stacks. All wired by Shell; null (nothing
    // known) at the menu and in tests.

    /// <summary>The local player only watches: a spectator or a free-flying observer.</summary>
    public static Func<bool>? IsSpectating;

    /// <summary>The running mode has teams.</summary>
    public static Func<bool>? IsTeamplay;

    /// <summary>The match is in its warmup, where the players say that they are ready.</summary>
    public static Func<bool>? IsWarmup;

    /// <summary>A recording is being played back rather than a match.</summary>
    public static Func<bool>? IsRecording;

    /// <summary>The map's file name, the mode's short name and the server's name; each empty when not known.</summary>
    public static Func<(string Map, string Gametype, string Server)>? MatchInfo;

    /// <summary>The running match with its clock, teams and players, for the match bar and the team selection screen.
    /// Null without a match.</summary>
    public static Func<VortexArena.Common.Menu.MatchSnapshot?>? Match;

    /// <summary>The running match's voting; null at the menu, in a recording and before the server has let the player in.</summary>
    public static Func<IVoteSource?>? Votes;

    // Only local hosts have a policy service. Never send local model paths to a remote server.
    public static Func<string?>? BotStatus;
    public static Action? RefreshBotPolicy;

    /// <summary>Set during a match on a stock Xonotic server: whether one of the player's settings does anything there.</summary>
    public static Func<string, bool>? SettingReaches => _reaches?.Invoke();
    internal static Func<Func<string, bool>?>? _reaches;

    /// <summary>What the server of the running match says about one of the player's settings: 0 = off for everyone,
    /// 1 = the player's choice (also outside a match), 2 = on for everyone.</summary>
    public static int ServerRule(string cvar) => _serverRule?.Invoke(cvar) ?? 1;
    internal static Func<string, int>? _serverRule;

    /// <summary>
    /// The display names of everyone on the server right now, colour codes included — DP's <c>cl.scores[].name</c>
    /// as consumed by <c>Nicks_CompleteCountPossible</c> (console.c:2570). Feeds the console's nick completion, so
    /// <c>kick Play&lt;Tab&gt;</c> finishes the name instead of guessing at it. Wired by the play path from each
    /// scoreboard update; null (empty) at the menu, where there is nobody to complete.
    /// </summary>
    public static Func<IReadOnlyList<string>>? PlayerNames;

    /// <summary>
    /// Run a command string (possibly several <c>;</c>-separated statements with <c>$cvar</c> expansions).
    /// Safe to call with user-authored text; never throws.
    /// </summary>
    public static void Run(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return;
        try
        {
            foreach (string statement in ConfigInterpreter.SplitIntoCommands(command))
            {
                List<string> tokens = ConfigInterpreter.Tokenize(Expand(statement));
                if (tokens.Count > 0)
                    Dispatch(tokens);
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[MenuCommand] '{command}' failed: {ex.Message}");
        }
    }

    /// <summary>Dispatch an already parsed console command without expanding or tokenizing its values again.</summary>
    internal static void RunArguments(IReadOnlyList<string> arguments)
    {
        if (arguments.Count > 0)
            Dispatch(new List<string>(arguments));
    }

    private static void Dispatch(List<string> t)
    {
        var cvars = MenuState.Cvars;
        string cmd = t[0];
        switch (cmd)
        {
            case "quit":
            case "menu_cmd" when t.Count > 1 && t[1] == "quit":
                Quit?.Invoke();
                break;

            case "disconnect":
                Disconnect?.Invoke();
                break;

            case "vid_restart":
                VideoRestart?.Invoke();
                break;

            case "snd_restart":
                AudioRestart?.Invoke();
                break;

            // xonotic-common.cfg:165-167's aliases, which the Audio tab's "Apply immediately" runs as
            // snd_attenuation_method_${menu_snd_attenuation_method}. That cfg is not part of this client's boot
            // chain, so the aliases are spelled out here (RegisterEngineAudioDefaults seeds method 1's values).
            case "snd_attenuation_method_0":
                SetAttenuation("0", "1200", "1", "0");   // Quake default
                break;
            case "snd_attenuation_method_1":
                SetAttenuation("1", "2400", "4", "0");   // nice approximation for method 2
                break;
            case "snd_attenuation_method_2":
                SetAttenuation("2", "1200", "0", "10");  // warning: plays sounds within up to 6000qu
                break;

            case "map":
            case "changelevel":
            case "chmap":
                if (t.Count > 1) StartMap?.Invoke(t[1]);
                break;

            case "devmap":
                if (t.Count > 1)
                {
                    cvars.Set("sv_cheats", "1");
                    StartMap?.Invoke(t[1]);
                }
                break;

            case "connect":
                if (t.Count > 1) Connect?.Invoke(t[1]);
                break;

            case "reconnect":
                Reconnect?.Invoke();
                break;

            case "playdemo":
                if (t.Count > 1) PlayDemo?.Invoke(t[1], false);
                break;

            case "timedemo":
                if (t.Count > 1) PlayDemo?.Invoke(t[1], true);
                break;

            case "set":
            case "seta":
                if (t.Count >= 3)
                {
                    cvars.Set(t[1], t[2]);
                    cvars.MarkArchived(t[1]); // menu-issued sets are user prefs → persist
                }
                break;

            case "toggle":
                if (t.Count >= 2)
                    Toggle(t);
                break;

            case "inc":
            case "dec":
                if (t.Count >= 2)
                {
                    float step = t.Count >= 3 && float.TryParse(t[2], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float s) ? s : 1f;
                    if (cmd == "dec") step = -step;
                    cvars.Set(t[1], (cvars.GetFloat(t[1]) + step).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    cvars.MarkArchived(t[1]);
                }
                break;

            case "cvar_resettodefaults_all":
                VortexArena.Engine.Console.ConsoleCommands.ResetCvarsToDefaults(cvars, archivedOnly: null);
                break;

            case "cvar_resettodefaults_saved":
            case "cvar_resettodefaults_saveonly":
                VortexArena.Engine.Console.ConsoleCommands.ResetCvarsToDefaults(cvars, archivedOnly: true);
                break;

            case "cvar_resettodefaults_nosave":
            case "cvar_resettodefaults_nosaveonly":
                VortexArena.Engine.Console.ConsoleCommands.ResetCvarsToDefaults(cvars, archivedOnly: false);
                break;

            // ---- nav verbs (menu_cmd.qc GameCommand) -------------------------------------------------------

            // "menu_cmd <verb> ..." — strip the menu_cmd prefix and re-dispatch on the verb (the QC command is
            // `menu_cmd directmenu servers`; a bare `directmenu servers` also reaches us, so handle both).
            case "menu_cmd" when t.Count > 1:
                Dispatch(t.GetRange(1, t.Count - 1));
                break;

            // directmenu <name> [args] → m_goto(name, true): open + HIDE-menu-on-close (drops back into match).
            case "directmenu":
                if (t.Count > 1) OpenDialog?.Invoke(t[1], t.GetRange(2, t.Count - 2));
                break;

            // directpanelhudmenu <panel> → the HUD-prefixed variant: QC menu_cmd.qc sets filter = "HUD" and
            // resolves the dialog named "HUD<panel>" (each dialog_hudpanel_<p>.qh registers e.g. "HUDweapons").
            // The registry carries the same names, so the HUD editor's double-click/Enter opens the RIGHT dialog.
            case "directpanelhudmenu":
                if (t.Count > 1) OpenDialog?.Invoke("HUD" + t[1], t.GetRange(2, t.Count - 2));
                break;

            // QC the DP `togglemenu [0]` command (bound to Escape; also issued by QC HUDSetup_Start to drop the
            // menu before enabling the HUD editor). Arg 0 = force close; no arg / non-zero = toggle.
            case "togglemenu":
                ToggleMenu?.Invoke(t.Count > 1 && int.TryParse(t[1], out int tmArg) ? tmArg : -1);
                break;

            // closemenu <name> [args] → initialize the dialog even when it is not open (QC close_mode).
            case "closemenu":
                if (t.Count > 1) CloseDialog?.Invoke(t[1], t.GetRange(2, t.Count - 2));
                break;

            // The m_goto(name, false) family: open OVER the menu, keep the menu open on close. QC remaps
            // skinselect→skinselector and languageselect→languageselector.
            case "nexposee":        OpenDialogOverlay?.Invoke("nexposee"); break;
            case "servers":         OpenDialogOverlay?.Invoke("servers"); break;
            case "profile":         OpenDialogOverlay?.Invoke("profile"); break;
            case "settings":        OpenDialogOverlay?.Invoke("settings"); break;
            case "inputsettings":   OpenDialogOverlay?.Invoke("inputsettings"); break;
            case "videosettings":   OpenDialogOverlay?.Invoke("videosettings"); break;
            case "skinselect":      OpenDialogOverlay?.Invoke("skinselector"); break;
            case "languageselect":  OpenDialogOverlay?.Invoke("languageselector"); break;

            // QC dialog_gamemenu.qc "Quit" → "menu_showquitdialog" opens the quit confirmation.
            case "menu_showquitdialog":
                OpenDialog?.Invoke("quitdialog", []);
                break;

            case "menu_showwelcomedialog":
                OpenDialog?.Invoke("Welcome", []);
                break;

            case "menu_showgamemenudialog":
                OpenDialog?.Invoke("GameMenu", []);
                break;

            // QC commands.cfg aliases `menu_showsandboxtools "menu_cmd directmenu SandboxTools"` (bound to F7 in
            // binds-xonotic.cfg). The alias normally expands through the directmenu verb above, but route the bare
            // command here too so the keybind opens the Sandbox Tools dialog even if the cfg alias isn't loaded.
            case "menu_showsandboxtools":
                OpenDialog?.Invoke("SandboxTools", []);
                break;

            case "menu_showbotpolicies":
                OpenDialog?.Invoke("BotPolicies", []);
                break;

            case "menu_showplayerforge":
                OpenDialog?.Invoke("PlayerForge", []);
                break;

            // QC commands.cfg `alias team_selection_show "menu_cmd directmenu TeamSelect"` (bound to F5 in
            // binds-xonotic.cfg). The dialog existed but nothing invoked it, leaving F5 a dead key.
            case "team_selection_show":
                OpenDialog?.Invoke("TeamSelect", []);
                break;

            // QC commands.cfg `alias menu_showhudoptions "menu_cmd directpanelhudmenu ${* ?}"`: with a panel
            // argument (the HUD editor's double-click / Enter on a panel) open that panel's own dialog
            // ("HUD<panel>", e.g. HUDweapons); bare, open the port's panel-dialog directory.
            case "menu_showhudpanels":
            case "menu_showhudoptions":
                if (t.Count > 1 && MenuDialogRegistry.Has("HUD" + t[1]))
                    OpenDialog?.Invoke("HUD" + t[1], []);
                else
                    OpenDialogOverlay?.Invoke("hudpanels");
                break;

            // QC commands.cfg `alias menu_showhudexit "menu_cmd directmenu HUDExit"`: ESC in the live HUD
            // editor opens the hudsetup-exit dialog (grid/dock/panel-bg defaults + the Exit-setup button).
            case "menu_showhudexit":
                OpenDialog?.Invoke("HUDExit", []);
                break;

            // ---- live-match gameplay commands (dialog_gamemenu / teamselect COMMANDBUTTON strings) ----------

            // "cmd <rest>" — DP forwards the rest to the server as a client command (clc_stringcmd). Strip the
            // leading "cmd" and send the remainder (e.g. "cmd selectteam red", "cmd spectate").
            case "cmd":
                if (t.Count > 1) SendGame(string.Join(' ', t.GetRange(1, t.Count - 1)));
                break;

            // "sandbox <rest>" — DP cfg alias `sandbox "cmd g_sandbox ${* ?}"` (commands.cfg). The Sandbox Tools
            // dialog buttons issue these. Expand the alias here (prepend the g_sandbox server verb, route through
            // the live-match channel) so the buttons drive the SandboxMutator backend (Commands.CmdSandbox →
            // HandleCommand) instead of falling through to the inert default.
            case "sandbox":
                SendGame(t.Count > 1 ? "g_sandbox " + string.Join(' ', t.GetRange(1, t.Count - 1)) : "g_sandbox");
                break;

            case "name":
            case "color":
            case "playermodel":
            case "playerskin":
                if (MenuState.Interp is { } playerInterp && _consoleDepth < 4 && ConsoleKnows(cmd, t))
                {
                    _consoleDepth++;
                    try { playerInterp.ExecuteCommand(Join(t), null); }
                    finally { _consoleDepth--; }
                }
                else
                {
                    ApplyPlayerProfileFallback(cmd, t, cvars);
                }
                break;

            // Direct gameplay verbs the pause-menu / team-select buttons issue. These are real server commands
            // (Commands.cs: ready/join/spectate; selectteam handles spec/spectator/spectate). resetmatch is the
            // campaign "Restart level" command.
            case "join":
            case "spec":
            case "spectate":
            case "team":
            case "ready":
            case "resetmatch":
                SendGame(string.Join(' ', t));
                break;

            // ---- i18n + skin + config (T28) ----------------------------------------------------------------

            // QC `prvm_language <id>`: the engine cvar that drives the .po load. Set it (it's on the
            // ConfigInterpreter NonCvarCommands denylist, so it's normally a command — here we both store the
            // value and swap the live catalog) and load the matching catalog so the NEXT menu_restart re-translates
            // the UI. menu.qc's "Set language" issues `prvm_language "$x"; menu_restart` so the pair takes effect.
            case "prvm_language":
                if (t.Count > 1)
                {
                    cvars.Set("prvm_language", t[1]);
                    cvars.MarkArchived("prvm_language");
                    Localization.SetLanguage(t[1], MenuState.Vfs);
                }
                break;

            // QC `menu_restart`: rebuild the menu so a language/skin change is visible (re-translate + restyle).
            case "menu_restart":
                if (MenuRestart is not null) MenuRestart();
                else GD.Print("[MenuCommand] menu_restart: no menu host wired (inert).");
                break;

            // Config actions are issued by the local menu and share the native interpreter and user paths.
            case "saveconfig":
            case "writeconfig":
                if (t.Count > 1 && !t[1].Equals("config.cfg", StringComparison.OrdinalIgnoreCase))
                    MenuState.SaveNamedConfig(t[1]);
                else MenuState.SaveUserConfig();
                break;

            case "exec":
                if (t.Count == 2) MenuState.ExecuteMenuConfig(t[1]);
                else GD.Print("exec <filename>: execute a script file");
                break;

            case "r_restart":
                MenuState.Interp?.ExecuteLine("r_restart");
                break;

            // The native widgets already observe the cvar store that the cfg just updated.
            // DP `wait` (used in `menu_loadmap_prepare` between `disconnect` and `g_campaign 0`) is a frame
            // yield in DP's Cbuf; our menu dispatcher runs synchronously so it is a harmless no-op here.
            case "sync":
            case "wait":
                break;

            default:
                // DP console semantics: a line starting with a registered cvar name is a bare cvar set/print —
                // exactly what ConfigInterpreter.ExecuteLine does. The QC HUD-setup command strings depend on it
                // (`_hud_configure 1` from HUDSetup_Start / DialogHudConfirm, `_hud_configure 0` from the
                // hudsetup-exit "Exit setup" button). Plain `set` semantics — deliberately NO MarkArchived, so a
                // transient like _hud_configure never lands in config.cfg (its Save flag decides persistence).
                if (cvars.Has(cmd))
                {
                    if (t.Count >= 2) cvars.Set(cmd, t[1]);
                    else GD.Print($"\"{cmd}\" is \"{cvars.GetString(cmd)}\"");
                    break;
                }
                // The QC menu's localcmd lands in DarkPlaces' console buffer, so anything the console knows works
                // from a menu button too. Hand a command the shared console interpreter has registered, an alias it
                // holds, or an `exec`, to it: "Apply immediately" on Game > Weapons (sendcvar cl_weaponpriority), the
                // Profile tab's `name`, the Effects quality presets (exec effects-*.cfg). Never an unknown word -
                // that would be forwarded to the server - and never `exec default.cfg`, which DarkPlaces treats as
                // "restore every cvar's initial value first" (Cvar_RestoreInitState), not as a plain exec.
                if (ConsoleKnows(cmd, t) && MenuState.Interp is { } interp && _consoleDepth < 4)
                {
                    _consoleDepth++;
                    try { interp.ExecuteCommand(Join(t), null); }
                    finally { _consoleDepth--; }
                    break;
                }
                GD.Print($"[MenuCommand] '{string.Join(' ', t)}' has no client backend yet (inert).");
                break;
        }
    }

    // A console command can itself call back into Run (menu_cmd, the HUD editor's menu_show* commands); bound the
    // nesting so a command that names itself on both sides cannot recurse forever.
    [ThreadStatic] private static int _consoleDepth;

    private static bool ConsoleKnows(string cmd, List<string> t)
    {
        if (MenuState.Interp is not { } interp)
            return false;
        if (string.Equals(cmd, "exec", StringComparison.OrdinalIgnoreCase))
            return t.Count >= 2 && !string.Equals(t[1], "default.cfg", StringComparison.OrdinalIgnoreCase);
        if (interp.Aliases.ContainsKey(cmd))
            return true;
        foreach (string name in interp.CommandNames)
            if (string.Equals(name, cmd, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>Re-quote the tokens (already $-expanded here) into one line for the console interpreter, escaped so
    /// it neither expands a <c>$</c> a second time nor re-splits a quoted value.</summary>
    internal static string Join(List<string> t)
    {
        var sb = new StringBuilder();
        foreach (string token in t)
        {
            if (sb.Length > 0) sb.Append(' ');
            string s = token.Replace("$", "$$");
            if (s.Length == 0 || s.IndexOfAny(new[] { ' ', '\t', ';', '"', '\\', '/' }) >= 0)
                sb.Append('"').Append(s.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
            else
                sb.Append(s);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Fallback when <see cref="MenuState.Interp"/> is unwired (e.g. headless menu tests) for player profile
    /// commands (<c>name</c>, <c>color</c>, <c>playermodel</c>, <c>playerskin</c>): update the backing
    /// <c>_cl_*</c> cvar and forward to the live match when connected.
    /// </summary>
    private static void ApplyPlayerProfileFallback(string cmd, List<string> t, VortexArena.Engine.Simulation.CvarService cvars)
    {
        if (t.Count < 2)
            return;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        switch (cmd)
        {
            case "name":
            {
                string val = string.Join(' ', t.GetRange(1, t.Count - 1));
                foreach (string cv in new[] { "_cl_name", "name" })
                {
                    cvars.Set(cv, val);
                    cvars.MarkArchived(cv);
                }
                if (InMatch?.Invoke() == true)
                    SendGame($"name {QuoteConsoleArg(val)}");
                break;
            }
            case "color":
            {
                int cur = (int)cvars.GetFloat("_cl_color") & 0xFF;
                int packed = cur;
                if (t.Count >= 3
                    && int.TryParse(t[1], System.Globalization.NumberStyles.Integer, inv, out int pants)
                    && int.TryParse(t[2], System.Globalization.NumberStyles.Integer, inv, out int shirt))
                {
                    if (pants >= 0 || shirt >= 0)
                    {
                        int newPants = pants < 0 ? (cur & 0x0F) : (pants & 0x0F);
                        int newShirt = shirt < 0 ? ((cur >> 4) & 0x0F) : (shirt & 0x0F);
                        packed = (newShirt << 4) | newPants;
                        cvars.Set("_cl_color", packed.ToString(inv));
                        cvars.MarkArchived("_cl_color");
                    }
                }
                else if (int.TryParse(t[1], System.Globalization.NumberStyles.Integer, inv, out int combined) && combined >= 0)
                {
                    packed = combined & 0xFF;
                    cvars.Set("_cl_color", packed.ToString(inv));
                    cvars.MarkArchived("_cl_color");
                }
                if (InMatch?.Invoke() == true)
                    SendGame($"color {packed}");
                break;
            }
            case "playermodel":
            {
                string model = t[1].Trim();
                if (model.Length == 0)
                    return;
                cvars.Set("_cl_playermodel", model);
                cvars.MarkArchived("_cl_playermodel");
                if (InMatch?.Invoke() == true)
                    SendGame($"playermodel {QuoteConsoleArg(model)}");
                break;
            }
            case "playerskin":
            {
                if (!int.TryParse(t[1], System.Globalization.NumberStyles.Integer, inv, out int skin) || skin < 0)
                    return;
                string value = skin.ToString(inv);
                cvars.Set("_cl_playerskin", value);
                cvars.MarkArchived("_cl_playerskin");
                if (InMatch?.Invoke() == true)
                    SendGame($"playerskin {value}");
                break;
            }
        }
    }

    private static string QuoteConsoleArg(string value)
        => string.Concat('"', value.Replace("\\", "\\\\").Replace("\"", "\\\""), '"');

    /// <summary>One of the snd_attenuation_method_N aliases: the method, then the curve DarkPlaces spatializes with.</summary>
    private static void SetAttenuation(string method, string radius, string exponent, string decibel)
    {
        var cvars = MenuState.Cvars;
        cvars.Set("menu_snd_attenuation_method", method);
        cvars.Set("snd_soundradius", radius);
        cvars.Set("snd_attenuation_exponent", exponent);
        cvars.Set("snd_attenuation_decibel", decibel);
    }

    /// <summary>Send a gameplay command to the live match, or log it inert when there's no channel wired.</summary>
    private static void SendGame(string line)
    {
        if (VortexArena.Server.Commands.IsLocalDiagnosticLine(line))
            VortexArena.Common.Diagnostics.Log.Help($"Unknown command \"{VortexArena.Server.Commands.Tokenize(line)[0]}\"");
        else if (SendGameCommand is not null)
            SendGameCommand(line);
        else
            GD.Print($"[MenuCommand] gameplay command '{line}' dropped — no live match channel (inert).");
    }

    /// <summary>QC <c>toggle cvar [v1 v2 …]</c>: cycle through the given values, or flip 0↔1 if none given.</summary>
    private static void Toggle(List<string> t)
    {
        var cvars = MenuState.Cvars;
        string name = t[1];
        if (t.Count <= 2)
        {
            cvars.Set(name, cvars.GetFloat(name) != 0f ? "0" : "1");
        }
        else
        {
            string cur = cvars.GetString(name);
            int at = t.IndexOf(cur, 2);
            int next = (at < 0 || at + 1 >= t.Count) ? 2 : at + 1;
            cvars.Set(name, t[next]);
        }
        cvars.MarkArchived(name);
    }

    // ---- parsing -----------------------------------------------------------------------------------------

    /// <summary>Replace <c>$name</c> / <c>${name}</c> with the cvar's current value (DP-style expansion).</summary>
    private static string Expand(string s)
    {
        if (s.IndexOf('$') < 0)
            return s;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '$') { sb.Append(s[i]); continue; }
            int j = i + 1;
            bool braced = j < s.Length && s[j] == '{';
            if (braced) j++;
            int start = j;
            while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_')) j++;
            string name = s[start..j];
            if (braced && j < s.Length && s[j] == '}') j++;
            sb.Append(name.Length > 0 ? MenuState.Cvars.GetString(name) : "$");
            i = j - 1;
        }
        return sb.ToString();
    }

}
