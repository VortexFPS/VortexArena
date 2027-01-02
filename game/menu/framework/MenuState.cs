using System;
using System.IO;
using System.Linq;
using System.Text;
using Godot;
using VortexArena.Formats.Vfs;
using VortexArena.Common.Config;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Console;
using VortexArena.Game.Loaders;
using FileAccess = Godot.FileAccess;

namespace VortexArena.Game.Menu;

/// <summary>
/// Process-wide menu/client state — the C# stand-in for the engine's global cvar store + gamedir that the
/// QuakeC menu (menu.dat) shares with the running game. Xonotic's menu has no model of its own: every widget
/// reads/writes an <em>engine</em> cvar, and those same cvars drive the game. To reproduce that faithfully the
/// front-end needs ONE cvar store that (a) exists before any match (so the menu can bind to it), (b) is loaded
/// with authentic defaults from the stock config tree, (c) layers the user's saved preferences on top, and
/// (d) is the very store the match then runs on so a setting changed in the menu is live in-game.
///
/// <see cref="Boot"/> (called once at startup by <see cref="Shell"/>) mounts the asset VFS, builds that shared
/// <see cref="CvarService"/>, execs the client+server config chain into it, applies <c>user://config.cfg</c>,
/// and installs a process-wide <see cref="Api.Services"/> facade so <see cref="Api.Cvars"/> works at the menu.
/// The match (<see cref="GameDemo"/>) reuses both the <see cref="Vfs"/> and the <see cref="Cvars"/> store.
/// </summary>
public static class MenuState
{
    /// <summary>Where the menu persists the user's archived (DP <c>seta</c>) preferences
    /// (under <see cref="UserPaths.BaseDir"/>, i.e. <c>~/XonData/config.cfg</c> by default).</summary>
    public static string UserConfigPath => UserPaths.Resolve("config.cfg");

    /// <summary>
    /// DS-5: exec the operator's <c>server.cfg</c> (or <paramref name="fileName"/> from <c>--serverconfig</c>) over
    /// the loaded config tree — DP's dedicated-server convention. Runs AFTER the stock tree + <c>config.cfg</c>
    /// (so the operator's server settings override both) and, by the caller, BEFORE the <c>--cvar</c> pins (so a
    /// CLI override is still the last word). Read from the user dir (<c>~/XonData/server.cfg</c>), NOT the pk3 VFS,
    /// because it's operator-authored, not shipped. Uses the FULL interpreter (server.cfg legitimately contains
    /// <c>set</c>/<c>seta</c>/<c>alias</c>/<c>exec</c>, unlike the menu's own set-only config.cfg). No-op — and no
    /// error — when the file is absent (the stock install ships only <c>server.cfg.example</c>, so nobody who
    /// hasn't opted in pays anything). Returns the number of lines executed (0 = file absent/empty).
    /// </summary>
    public static int ExecServerConfig(string fileName = "server.cfg")
    {
        if (_interp is null)
            return 0;
        string path = UserPaths.Resolve(fileName);
        using FileAccess? f = FileAccess.Open(path, FileAccess.ModeFlags.Read);
        if (f is null)
            return 0; // no server.cfg — operator hasn't created one (the common/default case)

        int executed = 0;
        foreach (string raw in f.GetAsText().Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("//"))
                continue;
            _interp.ExecuteLine(line);
            executed++;
        }
        GD.Print($"[MenuState] server config: {executed} line(s) from {path}.");
        return executed;
    }

    private static CvarService? _cvars;
    private static VirtualFileSystem? _vfs;
    private static AssetLoader? _sharedAssets;
    private static ConfigInterpreter? _interp;
    private static bool _booted;

    /// <summary>
    /// The process-wide cvar store the whole front-end binds to (and the match runs on). Created lazily so a
    /// menu screen shown in isolation (a test, or before <see cref="Boot"/>) still has a live store to bind to.
    /// </summary>
    public static CvarService Cvars => _cvars ??= new CvarService();

    /// <summary>The mounted asset VFS (maps/models/configs/…), or null if the data dir didn't mount.</summary>
    public static VirtualFileSystem? Vfs => _vfs;

    /// <summary>
    /// The process-lifetime shared asset loader (parsed models, decoded sounds, compiled materials/textures,
    /// and the parsed <c>scripts/*.shader</c> dictionary), built once at <see cref="Boot"/> over the shared
    /// <see cref="Vfs"/>. Every match reuses this instance (injected into its <c>NetGame</c>) so those caches
    /// persist across map changes and server switches — the stock assets are parsed and GPU-uploaded once per
    /// session, not once per map. Null when no data dir mounted (matches then build a per-match loader). The
    /// map-coupled lightmap atlas + its surface materials are deliberately NOT cached here (they live in the
    /// per-match map render tree), so nothing map-specific leaks between maps. Treat returned resources as
    /// read-only — they are shared across the whole session.
    /// </summary>
    public static AssetLoader? SharedAssets => _sharedAssets;

    /// <summary>
    /// The shared DP command interpreter (Cbuf/Cmd) the config tree loaded into — and the SAME buffer the
    /// in-game console runs typed lines through, so the console interprets commands exactly as a <c>.cfg</c>
    /// does (cvars/alias/exec/<c>$</c>-expansion + its boot-time aliases). Non-null after <see cref="Boot"/>.
    /// </summary>
    public static ConfigInterpreter? Interp => _interp;

    /// <summary>True once <see cref="Boot"/> has run (so callers can avoid a redundant boot).</summary>
    public static bool Booted => _booted;

    /// <summary>
    /// The command-line flag that disabled config saving for this run, or null when saving is allowed.
    /// DP's <c>Host_SaveConfig</c> refuses to write config.cfg for automation runs (<c>-benchmark</c> /
    /// <c>-capturedemo</c>); the port's automation runs are <c>--quit-after-seconds</c> (perf harness, CI
    /// smoke, scripted A/B — which pin cvars via <c>--cvar</c> that must NOT end up in the player's real
    /// config) plus the explicit <c>--no-save-config</c> opt-out.
    /// </summary>
    public static string? ConfigSaveSuppressedBy { get; private set; }

    /// <summary>
    /// One-time client bootstrap. Idempotent. Mounts <paramref name="dataPath"/> as the asset VFS, loads the
    /// stock config chain (client + server + notifications) into the shared cvar store with authentic
    /// defaults, applies the user's saved preferences, and publishes the ambient <see cref="Api.Services"/>
    /// facade (empty collision world + the shared store) so the menu — and any gameplay code it reaches — can
    /// read/write cvars before a match exists. Tolerant: a missing data dir just leaves the store at its
    /// registered defaults and the menu still runs.
    /// </summary>
    public static void Boot(string dataPath)
    {
        if (_booted)
            return;
        _booted = true;

        // DP Host_SaveConfig guard: an automation run must never rewrite the player's real config.cfg with
        // harness state (--cvar pins, --bots fills). Detect it once here; SaveUserConfig checks the flag.
        // --quit-after-seconds = perf/CI smoke, --camera-trace/--screenshot = scripted capture runs (they
        // self-quit through the normal Shell teardown), --no-save-config = the explicit opt-out.
        foreach (string a in OS.GetCmdlineArgs())
        {
            // [T65] --capture/--capture-video/--capture-batch (a capture runner) and --capture-job (a render
            // child): they may finish while the game that asked for the clip still runs, and the child carries
            // --cvar pins (window size, no vsync, overlays off) that are not the player's settings.
            if (a is "--no-save-config" or "--quit-after-seconds" or "--camera-trace" or "--screenshot" or "--menu-script"
                  or "--capture" or "--capture-video" or "--capture-batch" or "--capture-job")
            {
                ConfigSaveSuppressedBy = a;
                VortexArena.Common.Diagnostics.Log.Info(
                    $"[MenuState] {a} present — config.cfg will NOT be saved this run (DP -benchmark rule).");
                break;
            }
        }

        // One-time relocation of the user's data out of Godot's hidden user:// dir into ~/XonData (no-op after
        // the first run). Must run before LoadUserConfig below, or the migrated config.cfg wouldn't be seen.
        UserPaths.MigrateLegacyUserData();

        _cvars ??= new CvarService();
        _cvars.Changed += name =>
        {
            if (name == "g_mapinfo_q3compat")
                MapInfoCache.Invalidate();
        };

        // --- mount the asset VFS (same gamedir the match uses; resolved identically) ---
        try
        {
            var vfs = new VirtualFileSystem();

            // MountContentRoot mounts <data>/maps (the fetched per-map packages) and then <data> itself,
            // in that order — see its remarks for why the order is load-bearing. Restructure G11, §9.3.
            string root = DataPaths.Resolve(dataPath);
            if (vfs.MountContentRoot(root))
            {
                DataPaths.MountedRoot = root;
                VortexArena.Server.Bot.Neural.PolicyCatalog.DataRoot = root;
                // The player's own gamedir (~/XonData/data), mounted SECOND so its whole block outranks the
                // shipped content — DP's FS_Init adds the basedir gamedir and then the userdir one. This is
                // where a downloaded map .pk3 goes, and mounting it here is what puts that map in the
                // create-game list and lets the host actually load it.
                //
                // Gated on the shipped root having mounted, for two reasons: without core content there is no
                // game for a user pack to add to, and keeping _vfs conditional on the SHIPPED root preserves
                // the boot diagnostic RUNNING.md documents (a low `config: N cvars` total means the data dir
                // didn't mount) — a user gamedir that always exists would otherwise mask it.
                string userGameDir = UserPaths.GameDir;
                Loaders.AssetSystem.DropOpaqueJpegAlphaCacheEntries(vfs, userGameDir);
                vfs.MountContentRoot(userGameDir);
                // The Player Forge characters every install can play as, made in memory as they are first read.
                VortexArena.Formats.Forge.ForgeBuiltins.Attach(vfs, Vortex.ForgePaint.Decode, WebpToPng);
                _vfs = vfs;
                MapInfoCache.Invalidate();
                VortexArena.Common.Diagnostics.Log.Info(
                    $"[MenuState] user gamedir mounted: {userGameDir} (drop .pk3 packs in its maps/ subfolder).");
            }
            else
                VortexArena.Common.Diagnostics.Log.Warn($"[MenuState] data dir '{dataPath}' not found — menu runs on registered cvar defaults only.");
        }
        catch (Exception ex)
        {
            VortexArena.Common.Diagnostics.Log.Severe($"[MenuState] failed to mount data dir '{dataPath}': {ex.Message}");
        }

        // --- build the PROCESS-LIFETIME asset loader now (parses every scripts/*.shader ONCE, here at boot,
        //     instead of re-parsing on every map load) so its model/sound/material/texture caches can persist
        //     across every match this session. Only when a data dir actually mounted; a bare/CI run leaves it
        //     null and matches fall back to a per-match loader. Construction touches only the VFS (no renderer),
        //     so it is safe this early in boot. Phase 2 will warm the eager asset set into this loader here. ---
        if (_vfs is not null)
        {
            try { _sharedAssets = new AssetLoader(_vfs); }
            catch (Exception ex)
            {
                VortexArena.Common.Diagnostics.Log.Severe($"[MenuState] shared asset loader failed to build: {ex.Message}");
            }
        }

        // --- publish the process-wide facade so Api.Cvars resolves to the shared store at the menu ---
        Api.Services = new EngineServices(new CollisionWorld(), _cvars);
        VortexArena.Server.Cvars.RegisterDefaults();
        // DP engine cvar whose default is 1: must exist before xonotic-client.cfg runs `makesaved r_drawviewmodel`,
        // otherwise `seta r_drawviewmodel "${r_drawviewmodel ?}"` creates it as "" (0 = hidden) before ClientSettings runs.
        _cvars.Register("r_drawviewmodel", "1", CvarFlags.Save, "draw your first-person weapon model");

        // --- load authentic defaults: the client master cfg (settings/binds/hud/crosshairs/effects) + the
        //     server gameplay tree (balance/physics/gametypes/mutators) + the notification table. The interpreter
        //     is KEPT (MenuState.Interp) so the in-game console shares this command buffer — runtime `exec`, the
        //     boot-time aliases, and the shared cvar store are all already wired into it. The file reader resolves
        //     through the VFS (returns null when unmounted, so a stray runtime `exec` is a no-op, not a crash). ---
        Func<string, string?> reader = ReadMountedConfig;
        if (_vfs is not null)
        {
            try
            {
                // The archive hook carries DP's CF_ARCHIVE provenance: a stock-tree `seta` marks the cvar
                // archiveable (persist WHEN the user later changes it), a plain `set` does not — the shipped
                // cfgs, not the C# registration tables, are the authority on what belongs in config.cfg.
                // vortex-common.cfg LAST: it is the Vortex divergence layer (D8/§11) and relies on
                // last-wins `set` to override the upstream chain without any xonotic-*.cfg being edited.
                // It also has to land before LockDefaults below, which it does — see the G15 note there.
                // The description hook carries DP's cvar_t.description: the third argument of
                // `set name value "help text"`. The shipped tree writes ~3000 of them and they were being
                // discarded, which is why `search` could only ever match cvar NAMES.
                _interp = ConfigLoader.Load(_cvars, reader, name => _cvars.MarkArchived(name),
                    (name, desc) => _cvars.SetDescription(name, desc, overwrite: true),
                    "commands.cfg", "xonotic-client.cfg", "xonotic-server.cfg", "notifications.cfg",
                    ConfigLoader.VortexCommonEntry);
                VortexArena.Common.Diagnostics.Log.Info($"[MenuState] config: {_interp.CvarsAssigned} cvars from {_interp.FilesExecuted} cfg files " +
                         $"({_interp.AliasesDefined} aliases, {_interp.FilesMissing} missing).");

                // The other half of DP's cvar_t.description: the ENGINE cvars the cfgs above assign bare
                // (cl_maxfps, con_textsize, vid_vsync, r_*) declare their help string in DarkPlaces C source,
                // not in any cfg. Loaded AFTER the tree so the tree's own descriptions win (SetDescription is
                // first-writer-wins). Metadata only — it never creates or assigns a cvar.
                int help = VortexArena.Engine.Console.CvarHelpTable.Load(_cvars, reader);
                if (help > 0)
                    VortexArena.Common.Diagnostics.Log.Info($"[MenuState] cvar help: {help} engine descriptions.");
            }
            catch (Exception ex)
            {
                VortexArena.Common.Diagnostics.Log.Severe($"[MenuState] config load failed: {ex.Message}");
            }
        }
        // Even without a data dir (config skipped/failed) the console still needs a live command buffer.
        _interp ??= new ConfigInterpreter(_cvars, reader);
        // `maxplayers` for that fallback interpreter — the tree path already got it inside ConfigLoader.Load
        // (it has to be registered before xonotic-server.cfg:31 execs). RegisterCommand overwrites by name, so
        // re-registering on the normal path is harmless and keeps the command present in both.
        ServerSlots.RegisterCommand(_interp);

        // `fs_rescan` (DP FS_Rescan_f). Registered HERE rather than alongside the console's host commands
        // because this is where the VFS lives and the command needs nothing from the Godot front-end — so the
        // one registration serves a console line, a bind, and a server.cfg alike.
        _interp.RegisterCommand("fs_rescan",
            _ => VortexArena.Common.Diagnostics.Log.Help(RescanContent()),
            "rescan mounted .pk3/.pk3dir content directories without restarting");

        // The default F11 bind reaches the shared console interpreter directly. This is a Vortex menu command.
        _interp.RegisterCommand("menu_showbotpolicies", _ => MenuCommand.Run("menu_showbotpolicies"),
            "open the Bot Policies dialog");
        _interp.RegisterCommand("menu_showplayerforge", _ => MenuCommand.Run("menu_showplayerforge"),
            "open the Player Forge character dialog");
        // The third-person camera. Here for the same reason: binds, the quick menu and the console all share this interpreter.
        _interp.RegisterCommand("thirdperson", _ => _cvars?.Set("chase_active", "1"),
            "see your own character from behind (same as chase_active 1)");
        _interp.RegisterCommand("firstperson", _ => _cvars?.Set("chase_active", "0"),
            "look through your character's eyes (same as chase_active 0)");
        _interp.RegisterCommand("chase_shoulder_swap",
            _ => _cvars?.Set("chase_shoulder", _cvars.GetFloat("chase_shoulder") < 0f ? "1" : "-1"),
            "move the third-person camera to the other shoulder");
        _interp.RegisterCommand("keybind_preset", argv =>
        {
            if (argv.Count < 2)
            {
                string current = CurrentKeybindPreset();
                string names = string.Join(", ", VortexArena.Common.Input.KeybindPresets.All.Select(p => p.Id));
                VortexArena.Common.Diagnostics.Log.Help($"keybind_preset: active=\"{current}\" (built-in: {names}; use keybind_profile for saved profiles)");
                return;
            }
            if (!ApplyKeybindPreset(argv[1]))
            {
                string names = string.Join(", ", VortexArena.Common.Input.KeybindPresets.All.Select(p => p.Id));
                VortexArena.Common.Diagnostics.Log.Help($"keybind_preset: unknown preset \"{argv[1]}\" (built-in: {names})");
            }
        }, "switch keyboard/mouse bindings to a built-in preset (vortex, classic) or profile:<slug>");

        _interp.RegisterCommand("keybind_profile", argv =>
        {
            string sub = argv.Count >= 2 ? argv[1].Trim().ToLowerInvariant() : "list";
            switch (sub)
            {
                case "list":
                {
                    var profiles = ListKeybindProfiles();
                    string active = CurrentKeybindPreset();
                    if (profiles.Count == 0)
                        VortexArena.Common.Diagnostics.Log.Help($"keybind_profile: no saved profiles yet (active=\"{active}\"). Use: keybind_profile save <name>");
                    else
                    {
                        string listed = string.Join(", ", profiles.Select(p => $"{p.DisplayName} [{p.Slug}, {p.BindCount} binds]"));
                        VortexArena.Common.Diagnostics.Log.Help($"keybind_profile: active=\"{active}\" — {listed}");
                    }
                    return;
                }
                case "save":
                {
                    string name = argv.Count >= 3 ? string.Join(' ', argv.Skip(2)) : "";
                    if (SaveKeybindProfile(name, out var saved, out string err) && saved is not null)
                        VortexArena.Common.Diagnostics.Log.Help($"keybind_profile: saved \"{saved.DisplayName}\" ({saved.BindCount} binds).");
                    else
                        VortexArena.Common.Diagnostics.Log.Help($"keybind_profile: {err}");
                    return;
                }
                case "load":
                {
                    string target = argv.Count >= 3 ? string.Join(' ', argv.Skip(2)) : "";
                    if (LoadKeybindProfile(target))
                        VortexArena.Common.Diagnostics.Log.Help($"keybind_profile: loaded \"{target}\".");
                    else
                        VortexArena.Common.Diagnostics.Log.Help($"keybind_profile: profile \"{target}\" not found.");
                    return;
                }
                case "delete":
                case "rm":
                {
                    string target = argv.Count >= 3 ? string.Join(' ', argv.Skip(2)) : "";
                    if (DeleteKeybindProfile(target))
                        VortexArena.Common.Diagnostics.Log.Help($"keybind_profile: deleted \"{target}\".");
                    else
                        VortexArena.Common.Diagnostics.Log.Help($"keybind_profile: profile \"{target}\" not found.");
                    return;
                }
                default:
                    VortexArena.Common.Diagnostics.Log.Help("usage: keybind_profile <list | save <name> | load <name> | delete <name>>");
                    return;
            }
        }, "manage personal saved keybind profiles (list, save, load, delete)");

        // --- THE LINCHPIN: populate the canonical keybind table from binds-xonotic.cfg. ---
        // xonotic-client.cfg:603 already exec'd binds-xonotic.cfg above, but `bind` is on the interpreter's
        // NonCvarCommands denylist and no `bind` sink was registered yet, so those binds were dropped (counted
        // as unknown commands). Register the sink now (BindInput → BindTable, translating engine key names like
        // UPARROW/MOUSE1/SHIFT into the canonical strings a live event encodes to) and re-exec the cfg so the
        // FULL canonical bind set lands in BindTable with zero new parsing — the single source of truth both
        // gameplay input paths read. (ConsoleCommands re-registers an equivalent `bind` sink when the console
        // is built later; RegisterCommand overwrites by name, so that's harmless — both feed BindTable.)
        BindInput.RegisterBindCommands(_interp);
        if (_vfs is not null)
        {
            _interp.ExecuteFile("binds-xonotic.cfg");
            // The bind half of the Vortex layer (D8/§11). It CANNOT ride along in vortex-common.cfg:
            // that runs during the config chain above, before the `bind` sink exists, so its binds would
            // be parsed and dropped exactly as binds-xonotic.cfg's were. It has to follow the re-exec,
            // here and in the settings scratch interpreter below — wire only one and Vortex binds land in
            // one code path and not the other.
            _interp.ExecuteFile("vortex-binds.cfg");
        }

        // Fallback: if no data dir mounted (CI/bare run, so binds-xonotic.cfg never exec'd), seed the table from
        // the thin KeyBindings.Defaults so the game is still playable. With a data dir the cfg already filled it.
        if (!VortexArena.Engine.Console.BindTable.List().Any())
            BindInput.SeedFromActions(KeyBindings.Defaults);

        // Layer the default keybind preset (Vortex Default) on top of stock binds-xonotic.cfg + gamepad binds
        // before LoadUserConfig runs, so first-run players get Vortex Default and saved user config.cfg still wins.
        ApplyPresetOverridesToBindTable(VortexArena.Common.Input.KeybindPresets.ResolveOrDefault(VortexArena.Common.Input.KeybindPresets.DefaultId));

        // (perf §12.7) The PORT "smoothest play" video defaults — vid_fullscreen 2 and vid_vsync 0 — used to
        // be assigned here in C#. They now live in data/core.pk3dir/vortex-client.cfg (D8/§11), exec'd via
        // vortex-common.cfg in the chain above, which is still before LockDefaults and so still makes them
        // locked DEFAULTS rather than values indistinguishable from player-typed ones. The rationale and the
        // measurements moved with them; config is the better home because it is visible to the player,
        // greppable, changeable without a rebuild, and counted by the same FilesExecuted/CvarsAssigned
        // accounting as everything else.
        //
        // One deliberate behaviour change: with no content tree mounted the layer is not there to exec, so
        // these no longer apply on a bare CI run. That is the consistent reading — nothing else from the
        // shipped cfgs applies either — but it is a change from unconditional, and it is why the values are
        // NOT duplicated here as a fallback: two sources of truth for a "smoothest play" default is how they
        // drift apart.

        // Lock the shipped baseline NOW — the full stock cfg tree is loaded but the user's saved overrides are
        // not yet applied. This is DP's Cvar_LockDefaults: it freezes each cvar's current value as its default so
        // SaveUserConfig can persist only what the user actually moved off-default (and so a cvar that only ever
        // appears via user/console `seta` — never in the stock tree — is treated as always-save, not "at default").
        _cvars.LockDefaults();

        // --- the user's saved preferences win over the stock defaults (incl. their saved `bind` lines) ---
        // --fresh-cvars: run on REGISTERED DEFAULTS, ignoring the player's saved cvar edits (the load-side
        // counterpart of the save suppression above). For debugging and A/B testing: a stale value tuned
        // against last week's semantics — e.g. an ambient saved as 10 when the scale meant something else —
        // silently overrides every recalibrated default and produces results nothing in the current code can
        // explain. The config FILE is untouched; a normal launch gets it all back.
        bool freshCvars = false;
        foreach (string a in OS.GetCmdlineArgs())
            if (a == "--fresh-cvars")
            {
                freshCvars = true;
                ConfigSaveSuppressedBy ??= a;   // never resave defaults over the player's real config
                VortexArena.Common.Diagnostics.Log.Info(
                    "[MenuState] --fresh-cvars — saved cvar edits IGNORED this run (registered defaults only).");
                break;
            }
        if (!freshCvars)
            LoadUserConfig();
        SeedGamepadBinds();
        SeedThirdPersonBinds();

        // --- i18n: load the active language's gettext catalog so the menu builds translated (menu.qc m_init +
        //     the engine's PRVM_PO_Load at progs load). prvm_language defaults to "en" (xonotic-client.cfg:91);
        //     it's on the interpreter's NonCvarCommands denylist (treated as a command, so it may not be stored as
        //     a cvar) — fall back to "en" when empty, and mirror it into _menu_prvm_language like m_init:74 so the
        //     language picker seeds its selection. en/""/dump => empty catalog (identity, the English baseline). ---
        string lang = _cvars.GetString("prvm_language");
        if (string.IsNullOrEmpty(lang))
        {
            lang = "en";
            _cvars.Set("prvm_language", lang);
        }
        if (string.IsNullOrEmpty(_cvars.GetString("_menu_prvm_language")))
            _cvars.Set("_menu_prvm_language", lang);
        Localization.SetLanguage(lang, _vfs);
    }

    /// <summary>
    /// Raised on the MAIN thread after an <c>fs_rescan</c> has rebuilt the search path and dropped the menu
    /// caches. For state derived from the installed content that nothing re-reads on its own: an open Create
    /// Game map list, and the map catalog a public server reports to the master (otherwise rebuilt only at the
    /// next map change or by <c>sv_master_catalog_refresh</c>).
    /// </summary>
    public static event Action? ContentRescanned;

    /// <summary>
    /// <c>fs_rescan</c> — re-read the content search path so a <c>.pk3</c> dropped into the user gamedir (or
    /// the shipped data dir) while the game is running becomes usable without a restart, and a pack deleted
    /// there stops being offered. Returns the rescan's tally, or null when no content is mounted at all.
    ///
    /// <para>Beyond the search path itself this drops the derived caches that would otherwise keep answering
    /// from the OLD one. All three cache MISSES as well as hits, which is what makes them wrong rather than
    /// merely stale after a rescan: a map that was not installed a moment ago is remembered as having no
    /// <c>.mapinfo</c> and no preview image, and its pack's <c>scripts/*.shader</c> were not in the table the
    /// material builder reads.</para>
    ///
    /// <para><b>What it does not do</b>, matching DP: assets already decoded this session keep their loaded
    /// copies. A newly shadowed texture or model that is already on screen stays as it is until the thing
    /// holding it is rebuilt (a map change, or <c>vid_restart</c>); this refreshes where files are FOUND.</para>
    ///
    /// <para>Returns the one-line summary rather than printing it, because the two callers report differently:
    /// the client console logs it, and the dedicated server's console prints it into the command's own output
    /// (<c>Commands.ContentRescanHandler</c>). Logging here as well would double it on a headless host.</para>
    /// </summary>
    public static string RescanContent()
    {
        if (_vfs is null)
            return "fs_rescan: no content is mounted — nothing to rescan.";

        // Timed and reported, because this is synchronous and a threaded host runs it ON THE SIM THREAD — an
        // operator who rescans a large tree mid-match deserves to see what it cost rather than wonder whether
        // the stutter they just felt was this.
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Both of these are internally synchronized, so they are safe on whichever thread called us.
        VirtualFileSystem.RescanResult r = _vfs.Rescan();
        _sharedAssets?.Assets.ReloadShaders();

        MapInfoCache.Invalidate();
        Callable.From(() =>
        {
            MenuSkin.InvalidateImageCache();
            // After the caches drop, so a listener that re-reads the map list sees the new search path.
            ContentRescanned?.Invoke();
        }).CallDeferred();

        // The real count off the search path, not MapList.Available() — that one substitutes a hardcoded
        // fallback list when nothing is installed, which would make an empty install report 21 maps.
        int maps = _vfs.Find("maps/", "bsp").Count();
        return $"fs_rescan: {r.Mounts} mounts ({r.Added} added, {r.Removed} removed, {r.Reused} reused), "
               + $"{maps} maps, {sw.ElapsedMilliseconds} ms.";
    }

    /// <summary>Directory holding user-saved keybind profiles (<c>~/XonData/keybinds</c>).</summary>
    public static string KeybindProfilesDir => Path.Combine(UserPaths.BaseDir, "keybinds");

    /// <summary>Detect which built-in preset or saved profile currently matches <see cref="BindTable"/>, or "custom".</summary>
    public static string CurrentKeybindPreset()
    {
        string stored = _cvars?.GetString(VortexArena.Common.Input.KeybindPresets.PresetCvar) ?? "";
        if (VortexArena.Common.Input.KeybindProfiles.TryExtractSlug(stored, out string slug)
            && VortexArena.Common.Input.KeybindProfiles.TryLoad(KeybindProfilesDir, slug, out _, out _, out var profileBinds)
            && VortexArena.Common.Input.KeybindProfiles.Matches(profileBinds, VortexArena.Engine.Console.BindTable.List()))
        {
            return VortexArena.Common.Input.KeybindProfiles.ProfileOptionId(slug);
        }
        return VortexArena.Common.Input.KeybindPresets.Detect(VortexArena.Engine.Console.BindTable.Get);
    }

    /// <summary>List all user-saved keybind profiles on disk.</summary>
    public static System.Collections.Generic.IReadOnlyList<VortexArena.Common.Input.KeybindProfiles.SavedProfile> ListKeybindProfiles() =>
        VortexArena.Common.Input.KeybindProfiles.List(KeybindProfilesDir);

    /// <summary>Save the current <see cref="BindTable"/> as a named user keybind profile.</summary>
    public static bool SaveKeybindProfile(
        string? name,
        out VortexArena.Common.Input.KeybindProfiles.SavedProfile? saved,
        out string error)
    {
        if (!VortexArena.Common.Input.KeybindProfiles.Save(
                KeybindProfilesDir,
                name,
                VortexArena.Engine.Console.BindTable.List(),
                out saved,
                out error) || saved is null)
            return false;

        if (_cvars is not null)
        {
            _cvars.Set(VortexArena.Common.Input.KeybindPresets.PresetCvar,
                VortexArena.Common.Input.KeybindProfiles.ProfileOptionId(saved.Slug));
            _cvars.MarkArchived(VortexArena.Common.Input.KeybindPresets.PresetCvar);
        }
        SaveUserConfig();
        return true;
    }

    /// <summary>Load a previously saved user keybind profile into <see cref="BindTable"/>.</summary>
    public static bool LoadKeybindProfile(string? nameOrSlug)
    {
        if (!VortexArena.Common.Input.KeybindProfiles.TryLoad(
                KeybindProfilesDir,
                nameOrSlug,
                out string slug,
                out _,
                out var binds))
            return false;

        VortexArena.Engine.Console.BindTable.UnbindAll();
        for (int i = 0; i < binds.Count; i++)
        {
            string? key = BindInput.TranslateEngineKey(binds[i].Key);
            if (key is not null)
                VortexArena.Engine.Console.BindTable.Bind(key, binds[i].Command);
        }

        if (_cvars is not null)
        {
            _cvars.Set(VortexArena.Common.Input.KeybindPresets.PresetCvar,
                VortexArena.Common.Input.KeybindProfiles.ProfileOptionId(slug));
            _cvars.MarkArchived(VortexArena.Common.Input.KeybindPresets.PresetCvar);
        }
        SaveUserConfig();
        return true;
    }

    /// <summary>Delete a saved user keybind profile from disk.</summary>
    public static bool DeleteKeybindProfile(string? nameOrSlug)
    {
        if (!VortexArena.Common.Input.KeybindProfiles.Delete(KeybindProfilesDir, nameOrSlug, out string deletedSlug))
            return false;

        if (_cvars is not null)
        {
            string active = _cvars.GetString(VortexArena.Common.Input.KeybindPresets.PresetCvar);
            if (string.Equals(active, VortexArena.Common.Input.KeybindProfiles.ProfileOptionId(deletedSlug), StringComparison.OrdinalIgnoreCase))
            {
                _cvars.Set(VortexArena.Common.Input.KeybindPresets.PresetCvar,
                    VortexArena.Common.Input.KeybindPresets.Detect(VortexArena.Engine.Console.BindTable.Get));
                _cvars.MarkArchived(VortexArena.Common.Input.KeybindPresets.PresetCvar);
            }
        }
        SaveUserConfig();
        return true;
    }

    /// <summary>
    /// Reset <see cref="BindTable"/> to a built-in keybind preset (<c>"vortex"</c> or <c>"classic"</c>) or a
    /// saved profile (<c>"profile:&lt;slug&gt;"</c>), update <c>cl_keybind_preset</c>, and persist the user config.
    /// Returns false if <paramref name="presetId"/> is unknown.
    /// </summary>
    public static bool ApplyKeybindPreset(string presetId)
    {
        if (VortexArena.Common.Input.KeybindProfiles.TryExtractSlug(presetId, out string slug))
            return LoadKeybindProfile(slug);

        VortexArena.Common.Input.KeybindPresets.Preset? preset =
            VortexArena.Common.Input.KeybindPresets.Find(presetId);
        if (preset is null)
            return false;

        LoadKeybindPresetBinds(preset);
        if (_cvars is not null)
        {
            _cvars.Set(VortexArena.Common.Input.KeybindPresets.PresetCvar, preset.Id);
            _cvars.MarkArchived(VortexArena.Common.Input.KeybindPresets.PresetCvar);
        }
        SaveUserConfig();
        return true;
    }

    /// <summary>
    /// Reload the runtime keybind table from the active preset (defaults to Vortex Default — <c>binds-xonotic.cfg</c>
    /// plus <c>vortex-binds.cfg</c>) — the menu "Reset all" action.
    /// </summary>
    public static void ReloadDefaultBinds()
    {
        string wanted = _cvars?.GetString(VortexArena.Common.Input.KeybindPresets.PresetCvar)
            ?? VortexArena.Common.Input.KeybindPresets.DefaultId;
        var preset = VortexArena.Common.Input.KeybindPresets.ResolveOrDefault(wanted);
        LoadKeybindPresetBinds(preset);
    }

    private static void LoadKeybindPresetBinds(VortexArena.Common.Input.KeybindPresets.Preset preset)
    {
        VortexArena.Engine.Console.BindTable.UnbindAll();
        Func<string, string?> reader = p => _vfs?.ReadBaseText(p);
        if (_vfs is not null)
        {
            var scratch = new ConfigInterpreter(new CvarService(), reader);
            BindInput.RegisterBindCommands(scratch);
            scratch.ExecuteFile("binds-xonotic.cfg");
            scratch.ExecuteFile("vortex-binds.cfg");
        }
        else
        {
            BindInput.SeedFromActions(KeyBindings.Defaults);
        }
        ApplyPresetOverridesToBindTable(preset);
    }

    private static void ApplyPresetOverridesToBindTable(VortexArena.Common.Input.KeybindPresets.Preset preset)
    {
        VortexArena.Common.Input.KeybindPresets.ApplyOverrides(
            preset,
            (k, cmd) =>
            {
                string? ck = BindInput.TranslateEngineKey(k);
                if (ck is not null) VortexArena.Engine.Console.BindTable.Bind(ck, cmd);
            },
            k =>
            {
                string? ck = BindInput.TranslateEngineKey(k);
                if (ck is not null) VortexArena.Engine.Console.BindTable.Unbind(ck);
            });
    }

    /// <summary>
    /// Give a config from before the gamepad could be bound the default gamepad binds, once. A saved config starts with
    /// <c>unbindall</c>, so it would never get them. Only buttons the player has not bound are touched, and once this
    /// has run a button they cleared stays cleared.
    /// </summary>
    private static void SeedGamepadBinds()
    {
        const string done = "_cl_gamepad_binds";
        if (_vfs is null || _cvars is null || _cvars.GetFloat(done) != 0f) return;
        var scratch = new ConfigInterpreter(new CvarService(), p => _vfs.Exists(p) ? _vfs.ReadText(p) : null);
        scratch.RegisterCommand("bind", argv =>
        {
            if (argv.Count >= 3 && VortexArena.Common.Input.GamepadKeys.Canonical(argv[1]) is { } key)
                VortexArena.Engine.Console.BindTable.BindIfFree(key, argv[2]);
        });
        scratch.ExecuteFile("vortex-binds.cfg");
        _cvars.Set(done, "1");
        _cvars.MarkArchived(done);
    }

    /// <summary>The same, for the third-person camera's two keys: a player who uses C or H for something keeps it, and
    /// one who already has a key for either command gets no second one.</summary>
    private static void SeedThirdPersonBinds()
    {
        const string done = "_cl_thirdperson_binds";
        if (_cvars is null || _cvars.GetFloat(done) != 0f) return;
        foreach (string id in new[] { "thirdperson", "shoulder_swap" })
            if (BindInput.KeyForAction(id).Length == 0)
                VortexArena.Engine.Console.BindTable.BindIfFree(KeyBindings.Defaults[id], BindInput.CommandForAction(id));
        _cvars.Set(done, "1");
        _cvars.MarkArchived(done);
    }

    /// <summary>
    /// Apply <c>user://config.cfg</c> (the menu's saved <c>seta</c> preferences) over the loaded defaults, and
    /// re-mark each as archived so it persists again on the next <see cref="SaveUserConfig"/>. The file is the
    /// menu's own output, so a small set/seta tokenizer is enough — no full interpreter needed.
    /// </summary>
    public static void LoadUserConfig()
    {
        if (_cvars is null)
            return;
        using FileAccess? f = FileAccess.Open(UserConfigPath, FileAccess.ModeFlags.Read);
        if (f is null)
            return; // first run / no saved prefs yet

        foreach (string raw in f.GetAsText().Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("//"))
                continue;
            // The user's saved `bind`/`unbind`/`unbindall` lines (DP Key_WriteBindings dump, emitted by
            // SaveUserConfig) run through the interpreter's bind sink so a rebind overrides the binds-xonotic.cfg
            // default just exec'd above (DP applies config.cfg after the defaults). They don't parse as `set`.
            if (line.StartsWith("bind ") || line.StartsWith("unbind ") || line == "unbindall"
                || line.StartsWith("unbindall "))
            {
                _interp?.ExecuteLine(line);
                continue;
            }
            if (!TryParseSet(line, out string name, out string value))
                continue;
            _cvars.Set(name, value);
            _cvars.MarkArchived(name);
        }
    }

    /// <summary>
    /// Write the user's changed preferences to <c>user://config.cfg</c> as <c>seta NAME "VALUE"</c> lines —
    /// DP's config.cfg rule (<c>Cvar_WriteVariables</c>): only archived cvars whose value differs from the
    /// locked default (plus user/console-created cvars that have no locked default), via
    /// <see cref="CvarService.ArchivedNamesToPersist"/>. Settings left at (or reset to) their shipped default
    /// are omitted, so the file stays a lean diff rather than a full dump. Called when the user applies settings
    /// or leaves the menu. Never throws.
    /// </summary>
    public static void SaveUserConfig()
    {
        if (!CanSaveConfig())
            return;
        WriteConfig("config.cfg", forExec: false);
    }

    /// <summary>Write a snapshot of the live preferences under the writable gamedir, as DP's named saveconfig does.</summary>
    internal static bool SaveNamedConfig(string filename)
    {
        if (!CanSaveConfig())
            return false;
        if (!VortexArena.Legacy.Csqc.LegacyQcHost.IsSafePath(filename) || filename.EndsWith('/'))
        {
            GD.PushWarning($"[MenuState] invalid saveconfig filename: '{filename}'.");
            return false;
        }

        return WriteConfig($"{UserPaths.GameDirFolderName}/{filename}", forExec: true);
    }

    private static string? ReadMountedConfig(string filename)
    {
        if (!VortexArena.Legacy.Csqc.LegacyQcHost.IsSafePath(filename)) return null;
        // The writable gamedir is the highest mount. Its startup index predates newly saved configs.
        string local = Path.Combine(UserPaths.BaseDir, UserPaths.GameDirFolderName, filename);
        if (File.Exists(local)) return File.ReadAllText(local);
        return _vfs?.ReadBaseText(filename);
    }

    private static bool WriteConfig(string relativePath, bool forExec)
    {
        // Keep the last successful config until the complete replacement is on disk.
        string? pending = null;
        try
        {
            string path = UserPaths.Resolve(relativePath);
            string temporaryPath = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = System.IO.FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporaryPath, options))
            {
                pending = temporaryPath;
                using var writer = new StreamWriter(stream);
                writer.Write(SerializeConfig(forExec));
            }
            if (!OperatingSystem.IsWindows() && File.Exists(path))
                File.SetUnixFileMode(temporaryPath, File.GetUnixFileMode(path) & (UnixFileMode)0x1ff);
            File.Move(temporaryPath, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[MenuState] could not write {relativePath}: {ex.Message}");
            if (pending is not null)
            {
                try { File.Delete(pending); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return false;
        }
    }

    internal static void FactoryReset()
    {
        if (SaveNamedConfig("backup.cfg"))
            ExecuteMenuConfig("default.cfg");
    }

    /// <summary>Execute an explicitly selected menu config through the shared, mounted command interpreter.</summary>
    internal static void ExecuteMenuConfig(string filename)
    {
        if (_interp?.ExecuteFile(filename, forwardUnknownCommands: false) != true)
        {
            GD.Print($"[MenuState] couldn't exec {filename}");
            return;
        }

        // The stock default.cfg reinstates upstream values and binds. ADR-0018 keeps the Vortex layer last.
        // The boot baseline stays locked, and cvars the scripts do not assign retain their current values.
        if (filename.Equals("default.cfg", StringComparison.OrdinalIgnoreCase))
        {
            _interp.ExecuteFile(ConfigLoader.VortexCommonEntry, forwardUnknownCommands: false);
            _interp.ExecuteFile("vortex-binds.cfg", forwardUnknownCommands: false);
            ApplyPresetOverridesToBindTable(VortexArena.Common.Input.KeybindPresets.ResolveOrDefault(_cvars?.GetString(VortexArena.Common.Input.KeybindPresets.PresetCvar)));
        }
    }

    // DP Host_SaveConfig guards: skip automated runs and sessions that never booted the config chain.
    internal static bool CanSaveConfig() => _booted && _cvars is not null && ConfigSaveSuppressedBy is null;

    private static string SerializeConfig(bool forExec)
    {
        var cvars = Cvars;
        var sb = new StringBuilder();
        sb.Append("// VortexArena — saved menu preferences (archived cvars + keybinds). Auto-generated; edits may be overwritten.\n");
        foreach (string name in cvars.ArchivedNamesToPersist.OrderBy(n => n, StringComparer.Ordinal))
        {
            string value = Escape(cvars.GetPersistentString(name));
            // Named configs run through command expansion. The primary config has a literal settings reader.
            if (forExec) value = value.Replace("$", "$$");
            sb.Append($"seta {name} \"{value}\"\n");
        }

        // Dump the runtime keybind table (DP Key_WriteBindings) as `bind "KEY" "cmd"` lines so the user's
        // rebinds persist alongside the archived cvars — replacing the legacy user://settings.cfg keybind
        // section (MenuSettings is quarantined). LoadUserConfig re-runs these through the bind sink at boot,
        // after binds-xonotic.cfg, so a rebind wins over the default.
        BindInput.WriteBindings(sb);

        return sb.ToString();
    }

    /// <summary>Parse a single <c>set</c>/<c>seta</c> line into (name, value), handling a quoted value. </summary>
    private static bool TryParseSet(string line, out string name, out string value)
    {
        name = "";
        value = "";
        // tokens: set|seta  NAME  VALUE-or-"quoted value"
        int sp = line.IndexOf(' ');
        if (sp < 0)
            return false;
        string verb = line[..sp];
        if (verb != "set" && verb != "seta")
            return false;

        string rest = line[(sp + 1)..].TrimStart();
        int sp2 = rest.IndexOf(' ');
        if (sp2 < 0)
        {
            name = rest;
            return name.Length > 0; // bare "set name" → empty value
        }
        name = rest[..sp2];
        string v = rest[(sp2 + 1)..].Trim();
        if (v.Length >= 2 && v[0] == '"' && v[^1] == '"')
            v = v[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        value = v;
        return name.Length > 0;
    }

    // For the pictures of the built-in characters: the engine reads WebP, the picture lookup asks for PNG.
    private static byte[] WebpToPng(byte[] webp)
    {
        using var img = new Godot.Image();
        return img.LoadWebpFromBuffer(webp) == Error.Ok ? img.SavePngToBuffer() : [];
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
