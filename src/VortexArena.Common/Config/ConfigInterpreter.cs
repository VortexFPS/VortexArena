using VortexArena.Common.Services;

namespace VortexArena.Common.Config;

/// <summary>
/// A Darkplaces-faithful console <em>config interpreter</em> — the C# successor to the engine command
/// buffer (DP <c>Cbuf_AddText</c>/<c>Cmd_ExecuteString</c>) plus the cvar/alias commands it dispatches
/// (<c>set</c>/<c>seta</c>/<c>alias</c>/<c>exec</c> in DP <c>cmd.c</c> + <c>cvar.c</c>). It reads the stock
/// Xonotic <c>.cfg</c> files (<c>xonotic-server.cfg</c> → <c>balance-*.cfg</c> / <c>physics*.cfg</c> /
/// <c>gametypes-server.cfg</c> / <c>mutators.cfg</c> / …) and stamps their thousands of <c>set</c>/bare cvar
/// assignments into an <see cref="ICvarService"/>, so the ~460 live <c>GetFloat()/GetString()</c> reads
/// scattered across the gameplay layer return <strong>authentic</strong> Xonotic values instead of the
/// hand-curated defaults table.
///
/// <para>Grammar handled (the DP console subset the configs actually use):</para>
/// <list type="bullet">
///   <item><c>// line</c> and <c>/* block */</c> comments (outside quotes).</item>
///   <item>Double-quoted tokens with <c>\"</c>/<c>\\</c>/<c>\n</c>/<c>\t</c> escapes (cvar descriptions).</item>
///   <item><c>;</c> and newlines as command separators (outside quotes).</item>
///   <item><c>set</c>/<c>seta</c>/<c>set_temp</c>/<c>seta_temp</c> <c>name value ["desc"]</c> — create-or-update.</item>
///   <item>bare <c>name value</c> — direct cvar assignment (how <c>physicsX.cfg</c> sets <c>sv_*</c>), guarded by a
///         small denylist so engine <em>commands</em> (<c>bind</c>, <c>map</c>, …) don't become junk cvars.</item>
///   <item><c>exec file.cfg</c> — recursive include with a reentrancy/cycle guard and depth cap.</item>
///   <item><c>alias</c>/<c>unalias</c> + alias invocation with argument substitution
///         (<c>$1</c>..<c>$9</c>, <c>$*</c>, <c>${* asis}</c>) and <c>$cvar</c>/<c>${cvar}</c> expansion, <c>$$</c>→<c>$</c>.</item>
/// </list>
///
/// Godot-free (ADR-0008) and dependency-light: file access is an injected
/// <c>Func&lt;string,string?&gt;</c> so the same interpreter serves disk-backed tests and the VFS-backed host.
/// Robust by construction — every command runs under try/catch and unknown commands are counted, not fatal,
/// so a stray client/render directive never aborts the gameplay-cvar load.
/// </summary>
public sealed class ConfigInterpreter
{
    private readonly ICvarService _cvars;
    private readonly Func<string, string?> _readFile;

    /// <summary>Alias table (DP <c>cmd_alias</c> list): name → raw body text (expanded on invocation).</summary>
    private readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Host-registered commands (e.g. a <c>bind</c> sink) consulted before alias/cvar fallback.</summary>
    private readonly Dictionary<string, Action<IReadOnlyList<string>>> _commands = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Host-registered commands that need the un-tokenized raw argument tail (DP <c>Cmd_Args</c>),
    /// e.g. <c>commandmode</c>, so quoting inside the prefill is preserved verbatim.</summary>
    private readonly Dictionary<string, Action<string>> _rawCommands = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>DP <c>cmd_function_t.description</c>: name → one-line help, for the commands that supplied one.</summary>
    private readonly Dictionary<string, string> _commandHelp = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Files currently on the <c>exec</c> stack — prevents infinite reentrant include recursion.</summary>
    private readonly HashSet<string> _execStack = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<string> _diagnostics = new();
    private int _aliasDepth;
    private long _commandBudget;
    private bool _forwardUnknownCommands = true;

    // Caps (generous; only there to stop a pathological alias/exec loop, never hit by real configs).
    private const int MaxExecDepth = 48;
    private const int MaxAliasDepth = 64;
    private const long MaxCommands = 2_000_000;
    private const int MaxDiagnostics = 64;

    /// <summary>
    /// DP commands that legitimately take trailing arguments but are <em>not</em> cvars — used so a bare
    /// <c>name value…</c> line that is actually one of these doesn't get mis-recorded as a cvar. Engine cvars
    /// set bare (<c>sv_gravity 800</c>, <c>gameversion 806</c>) are <em>not</em> here, so they assign normally.
    /// </summary>
    private static readonly HashSet<string> NonCvarCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "bind", "unbind", "unbindall", "in_bind", "in_bindmap", "in_releaseall", "bindlist",
        "sv_cmd", "cl_cmd", "menu_cmd", "cmd", "rcon",
        "map", "devmap", "changelevel", "chmap", "gotomap", "gametype", "endmatch",
        "kill", "give", "god", "noclip", "impulse", "team", "selectteam",
        "say", "say_team", "tell", "name", "color", "playermodel", "playerskin",
        "kick", "ban", "banlist", "bans", "status", "quit", "disconnect", "connect", "reconnect",
        "playdemo", "timedemo", "stopdemo", "record", "stop",
        "saveconfig", "writeconfig", "ls", "dir", "which", "aliaslist",
        // `maxplayers <n>` (DP host_cmd.c:2517) is a COMMAND, not a cvar — xonotic-server.cfg:31 ships one and
        // without this entry the bare-assignment path below would mint a phantom `maxplayers` cvar that nothing
        // reads. ConfigLoader registers the real handler (ServerSlots.RegisterCommand) before any exec, which
        // pre-empts this list anyway; the entry is what protects a bare interpreter that skipped that wiring.
        "maxplayers",
        "defer", "defer_clear", "defer_clear_all", "wait", "echo", "toggle", "cycle", "inc", "dec", "play", "play2", "playall",
        "cd", "sv_startdownload", "prvm_language", "fpredict", "fdisconnect", "togglemenu",
        // The demo, camera-path, capture and relay commands live on the running world, not here: without an entry,
        // `demo_seek 30` minted a cvar named demo_seek and the replay keys (demo_speed -1, demo_seek +5) did nothing.
        // ReplayConsoleRoutingTests holds this in step with what game/net registers.
        "record", "playdemo", "stop", "capture", "relay_status",
        "camera_director", "camera_follow",
        "demo_pause", "demo_seek", "demo_speed", "demo_slower", "demo_faster", "demo_step", "demo_time", "demo_at",
        "demo_at_clear", "demo_bind", "demo_unbind", "demo_live", "demo_markers", "demo_bookmark",
        "demo_bookmark_next", "demo_bookmark_prev",
        "campath_new", "campath_load", "campath_save", "campath_list", "campath_info", "campath_key", "campath_shot",
        "campath_play", "campath_stop", "campath_record", "campath_goto", "campath_select", "campath_players",
        "campath_rename", "campath_undo", "campath_redo", "campath_edit", "campath_bind", "campath_unbind",
        "alias", "unalias", "exec", "set", "seta", // builtins (already handled; listed for completeness)
    };

    public ConfigInterpreter(ICvarService cvars, Func<string, string?> readFile)
    {
        _cvars = cvars ?? throw new ArgumentNullException(nameof(cvars));
        _readFile = readFile ?? throw new ArgumentNullException(nameof(readFile));
        _commandBudget = MaxCommands;
    }

    // =============================================================================================
    // diagnostics (so a host/test can audit what loaded and what was skipped)
    // =============================================================================================

    /// <summary>Count of cvar assignments performed (<c>set</c>/<c>seta</c> + bare). The headline "it worked" number.</summary>
    public int CvarsAssigned { get; private set; }

    /// <summary>Count of <c>alias</c> definitions processed.</summary>
    public int AliasesDefined { get; private set; }

    /// <summary>Count of <c>.cfg</c> files successfully exec'd (including nested includes).</summary>
    public int FilesExecuted { get; private set; }

    /// <summary>Count of <c>exec</c> targets that the file-reader couldn't resolve.</summary>
    public int FilesMissing { get; private set; }

    /// <summary>Count of single-token lines that matched no builtin/alias/cvar-assignment (render/client cmds, etc.).</summary>
    public int UnknownCommands { get; private set; }

    /// <summary>A bounded sample of notable events (missing files, cycles, first few unknown commands) for logging.</summary>
    public IReadOnlyList<string> Diagnostics => _diagnostics;

    /// <summary>The current alias table (read-only) — e.g. to inspect <c>if_client</c>/<c>if_dedicated</c> state.</summary>
    public IReadOnlyDictionary<string, string> Aliases => _aliases;

    /// <summary>The host-registered command names (DP <c>Cmd_AddCommand</c> table) — for console Tab-completion.</summary>
    public IReadOnlyCollection<string> CommandNames => _commands.Keys;

    /// <summary>
    /// Optional host catch-all for a line that matched no builtin / registered command / alias / bare cvar
    /// assignment — the C# successor to DP's "forward unknown commands to the server" (<c>Cmd_ForwardToServer</c>).
    /// Receives <c>(name, argv)</c> with <paramref>argv</paramref> already <c>$</c>-expanded and tokenized.
    /// It fires for exactly the gameplay/engine command surface: a single bare token (<c>kill</c>) OR a
    /// denylisted multi-token line (<c>say hello</c>) — a non-denylisted <c>name value</c> line is still a cvar
    /// assignment and never routed here. Null during config load, so the bulk cfg exec is byte-for-byte unchanged
    /// (unknowns are merely counted). The console sets this to its router into the live <see cref="ICvarService"/>'s
    /// world / the remote string-command channel.
    /// </summary>
    public Action<string, IReadOnlyList<string>>? UnknownCommandHandler { get; set; }

    /// <summary>Optional host dispatch for an expanded command line, with the original token quoting.</summary>
    public Func<string, string, bool>? HostCommandHandler { get; set; }

    /// <summary>
    /// Optional host callback fired after a <c>seta</c>/<c>seta_temp</c> assignment with the cvar name — the C#
    /// successor to DP's <c>CVAR_SAVE</c> archive flag that <c>seta</c> sets (a plain <c>set</c> does not).
    /// Wired BOTH at boot config load (ConfigLoader → MenuState, so the shipped tree's <c>seta</c>-vs-<c>set</c>
    /// choice decides which cvars may persist to <c>user://config.cfg</c> — DP's CF_ARCHIVE provenance) and by
    /// the console (a typed <c>seta</c> archives, like DP's <c>Cvar_SetA_f</c>). Null on stores that are never
    /// saved (a private world store), where archiving would be meaningless.
    /// </summary>
    public Action<string>? CvarArchiveHook { get; set; }

    /// <summary>An explicit assignment of a cvar's current value. Complements a store's value-change
    /// notification for hosts mirroring user choices to another store that can diverge independently.</summary>
    public event Action<string>? CvarReassigned;

    /// <summary>
    /// Optional host callback fired with <c>(name, description)</c> for a <c>set name value "description"</c>
    /// line — DP's third <c>Cvar_Set_f</c> argument, which becomes <c>cvar_t.description</c> and is what
    /// <c>apropos</c>/<c>search</c> matches keywords against and <c>cvarlist -d</c> prints. The shipped Xonotic
    /// tree carries ~3000 of these, so wiring this hook at boot is what makes a description search over the real
    /// cvar corpus possible at all. Null (the default) simply drops the third argument, as before.
    /// </summary>
    public Action<string, string>? CvarDescriptionHook { get; set; }

    private void Diag(string message)
    {
        if (_diagnostics.Count < MaxDiagnostics)
            _diagnostics.Add(message);
    }

    /// <summary>
    /// Register a host command handler (DP <c>Cmd_AddCommand</c>) consulted before the alias/cvar fallback —
    /// e.g. a <c>bind</c> collector, or a test probe. Returning normally consumes the command.
    /// <paramref name="description"/> is DP's <c>Cmd_AddCommand</c> fourth argument: the one-line help
    /// <c>search</c>/<c>apropos</c> matches keywords against and Tab completion prints. Optional — a command
    /// registered without one is still callable, it just has nothing to describe itself with.
    /// </summary>
    public void RegisterCommand(string name, Action<IReadOnlyList<string>> handler, string? description = null)
    {
        _rawCommands.Remove(name);
        _commands[name] = handler;
        if (!string.IsNullOrWhiteSpace(description))
            _commandHelp[name] = description!;
    }

    /// <summary>
    /// Register a host command that receives the raw argument tail after the command name (DP <c>Cmd_Args</c>)
    /// with original quoting and internal spacing intact. Also populates <see cref="CommandNames"/> and
    /// <see cref="CommandDescription"/> like <see cref="RegisterCommand"/>.
    /// </summary>
    public void RegisterRawCommand(string name, Action<string> handler, string? description = null)
    {
        _rawCommands[name] = handler;
        _commands[name] = argv => handler(argv.Count >= 2 ? string.Join(' ', argv.Skip(1)) : "");
        if (!string.IsNullOrWhiteSpace(description))
            _commandHelp[name] = description!;
    }

    /// <summary>
    /// Return the raw argument tail after the first command token (DP <c>Cmd_Args</c>), retaining original
    /// quoting and internal spacing.
    /// </summary>
    public static string RawArgs(string line)
    {
        if (string.IsNullOrEmpty(line))
            return "";
        int i = 0, n = line.Length;
        while (i < n && char.IsWhiteSpace(line[i]))
            i++;
        bool inQuotes = false;
        while (i < n && (inQuotes || !char.IsWhiteSpace(line[i])))
        {
            if (inQuotes && line[i] == '\\' && i + 1 < n)
            {
                i += 2;
                continue;
            }
            if (line[i] == '"')
                inQuotes = !inQuotes;
            i++;
        }
        while (i < n && char.IsWhiteSpace(line[i]))
            i++;
        return i < n ? line[i..] : "";
    }

    /// <summary>Remove a temporary host command only if another owner hasn't replaced its handler.</summary>
    public void UnregisterCommand(string name, Action<IReadOnlyList<string>> handler)
    {
        if (!_commands.TryGetValue(name, out var current) || current != handler) return;
        _commands.Remove(name);
        _commandHelp.Remove(name);
    }

    /// <summary>The one-line help for a registered command (DP <c>cmd_function_t.description</c>), or "".</summary>
    public string CommandDescription(string name)
        => _commandHelp.TryGetValue(name, out string? d) ? d : "";

    /// <summary>Run a registered command with arguments the caller has already parsed and expanded.</summary>
    public bool TryRunRegisteredCommand(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0 || !_commands.TryGetValue(argv[0], out var handler))
            return false;
        handler(argv);
        return true;
    }

    /// <summary>Pre-seed an alias (DP engine aliases). Body is stored raw and expanded on invocation.</summary>
    public void DefineAlias(string name, string body) => _aliases[name] = body;

    /// <summary>Copy execution counters from a pre-parsed <see cref="ConfigLoader.ServerConfigSnapshot"/>.</summary>
    internal void ApplySnapshotCounters(int cvarsAssigned, int aliasesDefined, int filesExecuted, int filesMissing)
    {
        CvarsAssigned = cvarsAssigned;
        AliasesDefined = aliasesDefined;
        FilesExecuted = filesExecuted;
        FilesMissing = filesMissing;
    }

    // =============================================================================================
    // public execution entry points
    // =============================================================================================

    /// <summary>
    /// Resolve <paramref name="path"/> through the file-reader and execute it as a config script (DP
    /// <c>exec</c>). Guards against reentrant include cycles and a depth blow-out. Returns false (and records a
    /// diagnostic) when the file can't be read; a missing include is never fatal.
    /// </summary>
    /// <param name="path">The mounted config path.</param>
    /// <param name="forwardUnknownCommands">Whether unresolved commands in this file and its includes may reach the host fallback.</param>
    public bool ExecuteFile(string path, bool forwardUnknownCommands = true)
    {
        if (_execStack.Count >= MaxExecDepth)
        {
            Diag($"exec depth limit ({MaxExecDepth}) reached at '{path}'");
            return false;
        }
        if (!_execStack.Add(path))
        {
            Diag($"exec cycle skipped: '{path}'");
            return false;
        }
        bool wasForwarding = _forwardUnknownCommands;
        _forwardUnknownCommands &= forwardUnknownCommands;
        try
        {
            string? text;
            try { text = _readFile(path); }
            catch (Exception ex) { Diag($"exec read error '{path}': {ex.Message}"); FilesMissing++; return false; }

            if (text is null)
            {
                Diag($"exec file not found: '{path}'");
                FilesMissing++;
                return false;
            }
            FilesExecuted++;
            ExecuteScript(text);
            return true;
        }
        finally
        {
            _forwardUnknownCommands = wasForwarding;
            _execStack.Remove(path);
        }
    }

    /// <summary>Execute a whole config script (a <c>.cfg</c> file's text): split into commands and run each.</summary>
    public void ExecuteScript(string text) => RunCommands(SplitIntoCommands(text), null);

    /// <summary>Execute a single console line (may contain <c>;</c>-separated commands and a trailing comment).</summary>
    public void ExecuteLine(string line) => RunCommands(SplitIntoCommands(line), null);

    /// <summary>
    /// Execute ONE already-separated command with an alias's argument vector (or null) - how a command buffer
    /// resumes the rest of an alias body that <see cref="HeldCommandSink"/> handed back to it.
    /// </summary>
    public void ExecuteCommand(string command, IReadOnlyList<string>? aliasArguments) => ExecuteCommandLine(command, aliasArguments);

    /// <summary>
    /// DP <c>wait</c> support for a host that owns a command buffer (cmd.c Cbuf_Execute / Cmd_Wait_f). In
    /// DarkPlaces an alias's body and an exec'd file are INSERTED at the front of the buffer, so a
    /// <c>wait</c> in the middle of one holds the rest of it until the next frame. This interpreter runs a
    /// body in place; with both hooks set it asks <see cref="HoldRequested"/> before every command of a body,
    /// file or line, and once the answer is true it runs nothing more of it: each remaining command goes to
    /// <see cref="HeldCommandSink"/> with the alias arguments it has to be expanded with (null outside an
    /// alias), innermost body first, for the buffer to run next frame through <see cref="ExecuteCommand"/>.
    /// Both null (the default, and the native game): bodies always run to their end, as before.
    /// </summary>
    public Func<bool>? HoldRequested { get; set; }

    /// <summary>See <see cref="HoldRequested"/>.</summary>
    public Action<string, IReadOnlyList<string>?>? HeldCommandSink { get; set; }

    private void RunCommands(List<string> commands, IReadOnlyList<string>? args)
    {
        for (int i = 0; i < commands.Count; i++)
        {
            if (HeldCommandSink is { } sink && HoldRequested?.Invoke() == true)
            {
                for (; i < commands.Count; i++) sink(commands[i], args);
                return;
            }
            ExecuteCommandLine(commands[i], args);
        }
    }

    // =============================================================================================
    // command dispatch
    // =============================================================================================

    /// <summary>
    /// Execute one already-separated command string (comments/<c>;</c> already stripped). <paramref name="args"/>
    /// is non-null only when running an alias body — it carries the alias's argument vector (index 0 = alias
    /// name) for <c>$1</c>/<c>$*</c> substitution.
    /// </summary>
    private void ExecuteCommandLine(string command, IReadOnlyList<string>? args)
    {
        if (--_commandBudget < 0)
            return; // runaway guard; real configs are nowhere near the budget

        // Peek before expansion so definitions can retain references until invocation.
        List<string> rawArgv = Tokenize(command);
        if (rawArgv.Count == 0)
            return;

        if (rawArgv[0].Equals("alias", StringComparison.OrdinalIgnoreCase))
        {
            CmdAlias(rawArgv, args);
            return;
        }

        // Cmd_ExecuteString's command-buffer entry bypasses expansion for bind definitions.
        // Alias invocation has its own preprocessing pass before the resulting command is executed.
        string verb = rawArgv[0];
        if (args is null && (verb is "bind" or "in_bind") && command.StartsWith(verb, StringComparison.Ordinal)
            && command.Length > verb.Length && char.IsWhiteSpace(command[verb.Length]))
        {
            Dispatch(command, rawArgv, args);
            return;
        }

        // Normal path: expand the full line (cvar refs, alias args, $$→$), then re-tokenize and dispatch.
        string expanded = Expand(command, args);
        List<string> argv = Tokenize(expanded);
        if (argv.Count == 0)
            return;

        Dispatch(expanded, argv, args);
    }

    private void Dispatch(string line, List<string> argv, IReadOnlyList<string>? args)
    {
        string cmd = argv[0];
        if (HostCommandHandler?.Invoke(cmd, line) == true)
            return;

        switch (cmd.ToLowerInvariant())
        {
            case "set":
            case "seta":
            case "set_temp":
            case "seta_temp":
            case "setp": // DP "set private"
                CmdSet(argv);
                return;
            case "alias": // reached only via an expanded alias body that produced an `alias …` line
                CmdAlias(argv, args);
                return;
            case "unalias":
                if (argv.Count >= 2) _aliases.Remove(argv[1]);
                return;
            case "exec":
                if (argv.Count >= 2) ExecuteFile(argv[1]);
                return;
            case "unset":
                if (argv.Count >= 2) SafeSet(argv[1], "");
                return;
            case "cvar_reset":
            case "reset":
                if (argv.Count >= 2 && _cvars.Has(argv[1]))
                    SafeSet(argv[1], _cvars.GetDefault(argv[1]));
                return;
        }

        // Host-registered command (raw-tail first for DP Cmd_Args consumers like `commandmode`, then tokenized).
        if (_rawCommands.TryGetValue(cmd, out var rawHandler))
        {
            rawHandler(RawArgs(line));
            return;
        }
        if (TryRunRegisteredCommand(argv))
            return;

        // Alias invocation (DP: aliases shadow cvars but not built-in commands).
        if (_aliases.TryGetValue(cmd, out string? body))
        {
            RunAlias(cmd, body, argv);
            return;
        }

        // Bare cvar assignment: `name value` (how physicsX.cfg / many engine cvars are set). DP assigns only
        // when `name` is a known cvar; we relax that to "anything not on the command denylist" so the dozens of
        // bare `sv_*`/`g_*` movement cvars register, while real commands (bind/map/…) are ignored.
        if (argv.Count >= 2 && !NonCvarCommands.Contains(cmd))
        {
            SafeSet(cmd, argv[1]);
            CvarsAssigned++;
            return;
        }

        // Not a builtin, registered command, alias, or bare cvar assignment — i.e. the gameplay/engine command
        // surface (a single bare token like `kill`, or a denylisted multi-token like `say hello`). Hand it to the
        // host's catch-all (the console's router to the live server / remote stringcmd) if one is wired. During
        // config load the hook is null, so this stays the original "count and move on" (the cfg exec is unchanged).
        if (_forwardUnknownCommands && UnknownCommandHandler is not null)
        {
            UnknownCommandHandler(cmd, argv);
            return;
        }

        // Single bare token, or a known non-cvar command we don't model: count and move on.
        UnknownCommands++;
        if (_diagnostics.Count < MaxDiagnostics && !NonCvarCommands.Contains(cmd))
            Diag($"unknown command: '{cmd}'");
    }

    /// <summary><c>set</c>/<c>seta</c> <c>name value ["description"]</c> (DP <c>Cvar_Set</c>, create-or-update).</summary>
    private void CmdSet(List<string> argv)
    {
        if (argv.Count < 2)
            return;
        string name = argv[1];
        string value = argv.Count >= 3 ? argv[2] : "";
        SafeSet(name, value);
        CvarsAssigned++;
        // DP Cvar_Set_f's third argument is the cvar's help string, not part of the value. It used to be
        // discarded here; the shipped tree spends ~3000 lines writing them, and `search`/Tab completion are
        // useless without them, so hand it to the host.
        if (argv.Count >= 4 && argv[3].Length > 0)
            CvarDescriptionHook?.Invoke(name, argv[3]);
        // `seta`/`seta_temp` carry DP's CVAR_SAVE (archive) bit; let the host persist them (no-op during cfg load).
        if (argv[0].StartsWith("seta", StringComparison.OrdinalIgnoreCase))
            CvarArchiveHook?.Invoke(name);
        if (argv[0].Equals("setp", StringComparison.OrdinalIgnoreCase))
            _cvars.MarkPrivate(name);
    }

    /// <summary>
    /// <c>alias name "body"</c> (DP <c>Cmd_Alias_f</c>). The body is stored raw (un-expanded) so deferred
    /// <c>$*</c>/<c>$1</c>/<c>$$</c> tokens expand when the alias runs, not when it's defined. Only the alias
    /// <em>name</em> is expanded (covers <c>alias _sv_dedicated_${x} …</c>, though stock configs don't use it).
    /// </summary>
    private void CmdAlias(List<string> rawArgv, IReadOnlyList<string>? args)
    {
        if (rawArgv.Count < 2)
            return;
        string name = rawArgv[1].IndexOf('$') >= 0 ? Expand(rawArgv[1], args) : rawArgv[1];
        if (string.IsNullOrEmpty(name))
            return;

        if (rawArgv.Count < 3)
        {
            _aliases[name] = "";
        }
        else
        {
            // DP joins everything after the name; near-universally there's a single quoted body token.
            string body = rawArgv.Count == 3 ? rawArgv[2] : string.Join(' ', rawArgv.GetRange(2, rawArgv.Count - 2));
            // Collapse `$$`→`$` at definition (DP's one-level deferral): `alias foo "cmd $$*"` stores `cmd $*`,
            // so the `$*` expands against foo's own arguments when foo runs — not at definition. Other refs
            // (`$cvar`, `$1`, `${* asis}`) are left intact for invocation-time expansion.
            _aliases[name] = CollapseDollarEscapes(body);
        }
        AliasesDefined++;
    }

    /// <summary>
    /// Invoke an alias: expand its body with the call's argument vector and execute the resulting command(s).
    /// Bounded by <see cref="MaxAliasDepth"/> against mutually-recursive aliases.
    /// </summary>
    private void RunAlias(string name, string body, IReadOnlyList<string> callArgs)
    {
        if (string.IsNullOrEmpty(body))
            return;
        if (_aliasDepth >= MaxAliasDepth)
        {
            Diag($"alias recursion limit at '{name}'");
            return;
        }
        _aliasDepth++;
        try
        {
            RunCommands(SplitIntoCommands(body), callArgs);
        }
        finally
        {
            _aliasDepth--;
        }
    }

    /// <summary>Collapse <c>$$</c>→<c>$</c> (DP's escape de-doubling) without touching single-<c>$</c> refs.</summary>
    private static string CollapseDollarEscapes(string s)
    {
        if (s.IndexOf("$$", StringComparison.Ordinal) < 0)
            return s;
        var sb = new System.Text.StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '$' && i + 1 < s.Length && s[i + 1] == '$')
            {
                sb.Append('$');
                i++; // consume the second '$'
            }
            else
            {
                sb.Append(s[i]);
            }
        }
        return sb.ToString();
    }

    /// <summary>Assign a cvar, swallowing any facade error (a ReadOnly cvar, etc.) so the load never aborts.</summary>
    private void SafeSet(string name, string value)
    {
        bool repeated;
        try
        {
            // The first write of an empty value also raises no change notification.
            repeated = CvarReassigned is not null && (_cvars.Has(name) ? _cvars.GetString(name) : "") == value;
            _cvars.Set(name, value);
        }
        catch (Exception ex) { Diag($"set '{name}' failed: {ex.Message}"); return; }
        if (repeated) CvarReassigned?.Invoke(name);
    }

    // =============================================================================================
    // $-expansion (DP Cmd_PreprocessString — the subset the configs use)
    // =============================================================================================

    /// <summary>
    /// Expand <c>$</c> references in a command string. <c>$$</c>→literal <c>$</c> (deferral); <c>$name</c> /
    /// <c>${name}</c> → cvar string value; inside an alias body <c>$1</c>..<c>$9</c>/<c>$0</c> → that argument,
    /// <c>$*</c> / <c>${* …}</c> / <c>${n- …}</c> → a range of arguments joined by spaces (tokens containing
    /// spaces are re-quoted so the result re-tokenizes faithfully). Unknown refs expand to empty (DP behavior).
    /// </summary>
    internal string Expand(string s, IReadOnlyList<string>? args)
    {
        if (s.IndexOf('$') < 0)
            return s;

        var sb = new System.Text.StringBuilder(s.Length + 16);
        int i = 0, n = s.Length;
        while (i < n)
        {
            char c = s[i];
            if (c != '$')
            {
                sb.Append(c);
                i++;
                continue;
            }
            // c == '$'
            if (i + 1 < n && s[i + 1] == '$')
            {
                sb.Append('$'); // $$ → literal $ (the following char is left untouched -> deferral)
                i += 2;
                continue;
            }
            if (i + 1 >= n)
            {
                sb.Append('$');
                break;
            }

            if (s[i + 1] == '{')
            {
                int close = s.IndexOf('}', i + 2);
                if (close < 0)
                {
                    sb.Append(s, i, n - i); // unterminated — emit the rest literally
                    break;
                }
                string inner = s.Substring(i + 2, close - (i + 2)).Trim();
                sb.Append(ResolveRef(inner, args));
                i = close + 1;
            }
            else
            {
                int start = i + 1;
                int j = start;
                // A bare $name selector: identifier chars, or a lone `*`.
                if (j < n && s[j] == '*')
                {
                    j++;
                }
                else
                {
                    while (j < n && (char.IsLetterOrDigit(s[j]) || s[j] == '_'))
                        j++;
                }
                if (j == start)
                {
                    sb.Append('$'); // lone $ with nothing parseable
                    i++;
                    continue;
                }
                sb.Append(ResolveRef(s.Substring(start, j - start), args));
                i = j;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// When true (the default), <c>${$1}</c> resolves the inner reference first and reads the cvar it names,
    /// as DarkPlaces does. Xonotic's own configuration relies on it: <c>alias makesaved "seta $1 \"${$1 ?}\""</c>
    /// otherwise reads a cvar literally named "$1", which is empty, and blanks every cvar it touches.
    ///
    /// It began as an opt-in for legacy mode, where that blanking hid the first-person weapon
    /// (r_drawviewmodel). Made the default on 2026-10-07 after running the native client's whole
    /// configuration chain both ways: of 6,027 cvars exactly two changed, cl_maxfps_alwayssleep and
    /// v_kicktime, each from "" to "0" - the same number. NestedReferenceDefaultTests pins that.
    /// Settable so the old behaviour can still be compared against.
    /// </summary>
    public bool NestedReferences { get; set; } = true;

    /// <summary>Resolve the inside of a <c>$ref</c> / <c>${ref}</c> to its replacement text.</summary>
    private string ResolveRef(string inner, IReadOnlyList<string>? args)
    {
        if (inner.Length == 0)
            return "";

        // Strip a trailing modifier word ("asis", "?", "!", "q", …) — we don't distinguish them.
        string selector = inner;
        int sp = inner.IndexOf(' ');
        if (sp >= 0)
            selector = inner.Substring(0, sp);
        if (selector.Length == 0)
            return "";

        // DP Cmd_GetCvarValue "${$1}": the name of the cvar is itself a reference (Xonotic's
        // `alias makesaved "seta $1 \"${$1 ?}\""`). Opt-in: see NestedReferences.
        if (NestedReferences && selector.Length > 1 && selector[0] == '$')
        {
            string name = ResolveRef(selector.Substring(1), args);
            return name.Length == 0 ? "" : _cvars.GetString(name);
        }

        // All-arguments: $*  /  ${* asis}
        if (selector == "*")
            return JoinArgs(args, 1, int.MaxValue);

        // Range from an index: ${2-}  /  ${2- asis}
        if (selector.Length >= 2 && selector[^1] == '-' && int.TryParse(selector[..^1], out int from))
            return JoinArgs(args, from, int.MaxValue);

        // Single positional argument: $1 .. $9, $0 (alias name)
        if (int.TryParse(selector, out int idx))
            return ArgAt(args, idx);

        // Otherwise a cvar reference.
        return _cvars.GetString(selector);
    }

    private static string ArgAt(IReadOnlyList<string>? args, int index)
        => args is not null && index >= 0 && index < args.Count ? args[index] : "";

    private static string JoinArgs(IReadOnlyList<string>? args, int from, int toExclusive)
    {
        if (args is null || from >= args.Count)
            return "";
        int end = System.Math.Min(toExclusive, args.Count);
        var sb = new System.Text.StringBuilder();
        for (int k = from; k < end; k++)
        {
            if (sb.Length > 0)
                sb.Append(' ');
            string a = args[k];
            // Re-quote a token that contains whitespace so the spliced result re-tokenizes to the same tokens.
            if (a.Length == 0 || a.IndexOf(' ') >= 0 || a.IndexOf('\t') >= 0)
            {
                sb.Append('"').Append(a).Append('"');
            }
            else
            {
                sb.Append(a);
            }
        }
        return sb.ToString();
    }

    // =============================================================================================
    // tokenizer (DP COM_ParseToken_Console / Cmd_TokenizeString — the relevant slice)
    // =============================================================================================

    /// <summary>
    /// Split a script/line into individual command strings, stripping <c>//</c> and <c>/* */</c> comments and
    /// breaking on physical line endings and unquoted <c>;</c> (so a <c>;</c> or
    /// <c>//</c> inside a quoted alias body or description is preserved). Quote characters and escapes are kept
    /// intact for <see cref="Tokenize"/> to interpret. Returns trimmed, non-empty command strings.
    /// </summary>
    public static List<string> SplitIntoCommands(string text)
    {
        var commands = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool inQuotes = false;
        int i = 0, n = text.Length;

        void Flush()
        {
            string s = sb.ToString().Trim();
            if (s.Length > 0)
                commands.Add(s);
            sb.Clear();
        }

        while (i < n)
        {
            char c = text[i];

            // DP Cbuf_ParseText ends a command at every physical line break, even inside quotes.
            if (c is '\r' or '\n')
            {
                inQuotes = false;
                Flush();
                i++;
                continue;
            }

            if (inQuotes)
            {
                if (c == '\\' && i + 1 < n && text[i + 1] is not ('\r' or '\n'))
                {
                    sb.Append(c).Append(text[i + 1]); // keep the escape pair for Tokenize
                    i += 2;
                    continue;
                }
                if (c == '"')
                    inQuotes = false;
                sb.Append(c);
                i++;
                continue;
            }

            // not in quotes
            // Match DP Cbuf_ParseText (cmd.c:232): only start a // line comment at start of command or after
            // whitespace so URLs like `https://example.com` are not truncated at `//`.
            if (c == '/' && i + 1 < n && text[i + 1] == '/'
                && (sb.Length == 0 || char.IsWhiteSpace(sb[^1])))
            {
                while (i < n && text[i] is not ('\r' or '\n'))
                    i++;
                continue;
            }
            // Only start a /* ... */ block comment at a token boundary (start of command or after whitespace),
            // never mid-token — otherwise path globs like `ls maps/*.bsp` (commands.cfg's `bsp` alias) get truncated.
            if (c == '/' && i + 1 < n && text[i + 1] == '*'
                && (sb.Length == 0 || char.IsWhiteSpace(sb[^1])))
            {
                i += 2;
                while (i + 1 < n && !(text[i] == '*' && text[i + 1] == '/'))
                    i++;
                i += 2;
                continue;
            }
            if (c == '"')
            {
                inQuotes = true;
                sb.Append(c);
                i++;
                continue;
            }
            if (c == ';')
            {
                Flush();
                i++;
                continue;
            }
            sb.Append(c);
            i++;
        }
        Flush();
        return commands;
    }

    /// <summary>
    /// Tokenize one command string into its argument vector, honoring double-quoted tokens (with
    /// <c>\"</c>/<c>\\</c>/<c>\n</c>/<c>\t</c>/<c>\r</c> escapes) so a quoted value/description is a single
    /// token. An empty quoted token (<c>set foo ""</c>) is preserved as an empty-string argument.
    /// </summary>
    public static List<string> Tokenize(string line)
    {
        var tokens = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool started = false;
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];

            if (inQuotes)
            {
                if (c == '\\' && i + 1 < line.Length)
                {
                    char e = line[i + 1];
                    sb.Append(e switch
                    {
                        'n' => '\n',
                        't' => '\t',
                        'r' => '\r',
                        '"' => '"',
                        '\\' => '\\',
                        _ => e,
                    });
                    i++;
                    continue;
                }
                if (c == '"')
                {
                    inQuotes = false;
                    continue;
                }
                sb.Append(c);
                continue;
            }

            if (c == '"')
            {
                inQuotes = true;
                started = true; // an opening quote starts a token even if it ends up empty
                continue;
            }
            if (c is ' ' or '\t' or '\r' or '\n')
            {
                if (started)
                {
                    tokens.Add(sb.ToString());
                    sb.Clear();
                    started = false;
                }
                continue;
            }
            started = true;
            sb.Append(c);
        }
        if (started)
            tokens.Add(sb.ToString());
        return tokens;
    }
}
