using VortexArena.Common.Services;

namespace VortexArena.Common.Config;

/// <summary>
/// High-level entry points for loading the stock Xonotic configuration into an <see cref="ICvarService"/>.
/// Wraps <see cref="ConfigInterpreter"/> with the right entry file(s) and a couple of pre-seeded aliases so a
/// host (the Godot client, the dedicated server, or a test) can populate authentic cvar values in one call:
///
/// <code>
///   var interp = ConfigLoader.LoadServerConfig(cvars, path => vfs.Exists(path) ? vfs.ReadText(path) : null);
///   Log($"loaded {interp.CvarsAssigned} cvars from {interp.FilesExecuted} cfg files");
/// </code>
///
/// The default entry is <c>xonotic-server.cfg</c>, which <c>exec</c>s the entire authoritative gameplay-cvar
/// chain (<c>balance-xonotic.cfg</c> → <c>bal-wep-xonotic.cfg</c>, <c>physicsX.cfg</c>, <c>physics.cfg</c>,
/// <c>turrets.cfg</c>, <c>vehicles.cfg</c>, <c>gametypes-server.cfg</c>, <c>mutators.cfg</c>, <c>monsters.cfg</c>,
/// <c>minigames.cfg</c>) without needing the client/menu config tree. The <c>readFile</c> delegate resolves a
/// config path (relative to the gamedir root, e.g. <c>"balance-xonotic.cfg"</c>) to its text, or null if absent.
///
/// <para>This used to say the chain execs <c>physicsBryan.cfg</c> — "the default physics, stock Xonotic +
/// <c>sv_step_upspeed_max 1</c>". That was **false**, and had been for a while: no such file existed, and
/// <c>xonotic-server.cfg:675</c> execs unmodified upstream <c>physicsX.cfg</c>. The divergence had been
/// applied by hand-editing both files and did not survive the content tree being re-pointed at a clean
/// upstream checkout. It is now <see cref="VortexCommonEntry"/> → <c>vortex-physics.cfg</c>, which upstream
/// does not own and an upstream refresh cannot revert.</para>
/// </summary>
public static class ConfigLoader
{
    /// <summary>The server-side gameplay entry config (execs balance/physics/gametypes/mutators/… in turn).</summary>
    public const string ServerEntry = "xonotic-server.cfg";

    /// <summary>The full client/common root (also pulls in the client/HUD/menu tree — heavier; rarely needed headless).</summary>
    public const string CommonEntry = "xonotic-common.cfg";

    /// <summary>The notification cvar table (centerprint/announcer toggles), exec'd separately by the common root.</summary>
    public const string NotificationsEntry = "notifications.cfg";

    /// <summary>
    /// The Vortex divergence layer's single entry point (restructure D8, §11). It execs the
    /// <c>vortex-*.cfg</c> files in turn, so adding a layer file later is a content change with no code
    /// change here.
    ///
    /// <para>Policy: the <c>xonotic-*.cfg</c> tree is upstream and is NEVER edited. Divergence is applied
    /// additively on top, exploiting the same last-wins <c>set</c> semantics this class already documents.
    /// The reason is concrete — the port's one config divergence was already lost exactly once the other
    /// way. <c>physicsBryan.cfg</c> was a hand-edited copy of <c>physicsX.cfg</c> plus a hand-edit to
    /// <c>xonotic-server.cfg</c> to exec it; re-pointing the content tree at a clean upstream checkout
    /// silently reverted both, and nothing failed loudly — the game simply ran stock physics while this
    /// file's own comment went on describing it as running ours.</para>
    ///
    /// <para>Must be exec'd LAST of the entry files (so it overrides) and BEFORE
    /// <c>Cvar_LockDefaults</c> (so its values become shipped defaults rather than being
    /// indistinguishable from player-typed ones — G15). A missing layer file is a no-op that increments
    /// <c>FilesMissing</c>, never a crash.</para>
    ///
    /// <para><c>vortex-binds.cfg</c> is deliberately NOT reachable from here: binds need the interpreter's
    /// <c>bind</c> sink to be registered first, so they are exec'd from the two call sites that re-exec
    /// <c>binds-xonotic.cfg</c>. See that file's header.</para>
    /// </summary>
    public const string VortexCommonEntry = "vortex-common.cfg";

    // Character classes from data/core.pk3dir/commands.cfg:309-325 used by sv_vote_command_restriction_*
    // (notably `set sv_vote_command_restriction_votemode "1;$_isgraph;$_isgraph"` in vortex-server.cfg).
    // Seeded into private server config loads so vote argument validation matches the menu/client path
    // without executing unrelated menu aliases from commands.cfg.
    public const string VoteIsCntrl = "";
    public const string VoteIsBlank = " ";
    public const string VoteIsPunct = "!#%&'()*+,-./:<=>?@[]_`{|}~";
    public const string VoteIsDigit = "0123456789";
    public const string VoteIsUpper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    public const string VoteIsLower = "abcdefghijklmnopqrstuvwxyz";
    public const string VoteIsXDigit = "0123456789abcdefABCDEF";
    public const string VoteIsAlpha = VoteIsUpper + VoteIsLower;
    public const string VoteIsAlnum = VoteIsAlpha + VoteIsDigit;
    public const string VoteIsGraph = VoteIsPunct + VoteIsAlnum;
    public const string VoteIsAscii = VoteIsGraph + VoteIsBlank;
    public const string VoteIsPrint = VoteIsGraph + VoteIsBlank;
    public const string VoteIsSpace = VoteIsBlank;

    /// <summary>Seed the vote argument character-class cvars (<c>_isgraph</c>, <c>_isdigit</c>, …) matching
    /// <c>commands.cfg</c> when not already present, so server-only config loads expand
    /// <c>$_isgraph</c> identically to the full menu config pass.</summary>
    public static void SeedVoteCharacterClasses(ICvarService cvars)
    {
        static void Seed(ICvarService c, string name, string value)
        {
            if (!c.Has(name))
                c.Set(name, value);
        }

        Seed(cvars, "_iscntrl", VoteIsCntrl);
        Seed(cvars, "_isblank", VoteIsBlank);
        Seed(cvars, "_ispunct", VoteIsPunct);
        Seed(cvars, "_isdigit", VoteIsDigit);
        Seed(cvars, "_isupper", VoteIsUpper);
        Seed(cvars, "_islower", VoteIsLower);
        Seed(cvars, "_isxdigit", VoteIsXDigit);
        Seed(cvars, "_isalpha", VoteIsAlpha);
        Seed(cvars, "_isalnum", VoteIsAlnum);
        Seed(cvars, "_isgraph", VoteIsGraph);
        Seed(cvars, "_isascii", VoteIsAscii);
        Seed(cvars, "_isprint", VoteIsPrint);
        Seed(cvars, "_isspace", VoteIsSpace);
    }

    /// <summary>
    /// Build an interpreter, pre-seed the conditional-exec aliases (so any stray <c>if_client</c>/<c>if_dedicated</c>
    /// directive runs its arguments rather than being misread), and execute each entry file in order. Later files
    /// override earlier ones (DP <c>set</c> semantics) — pass a balance variant after the server entry to mod it.
    /// </summary>
    public static ConfigInterpreter Load(ICvarService cvars, Func<string, string?> readFile, params string[] entryFiles)
        => Load(cvars, readFile, archiveHook: null, entryFiles);

    /// <summary>
    /// <see cref="Load(ICvarService, Func{string, string?}, string[])"/> with a <c>seta</c> archive callback.
    /// In DP the shipped cfg tree itself decides which cvars are archiveable: <c>seta name value</c> sets
    /// CVAR_SAVE on the cvar (<c>Cvar_SetA_f</c> → <c>Cvar_Get(…, CVAR_SAVE, …)</c>) while plain <c>set</c> does
    /// not, and <c>Cvar_WriteVariables</c> later persists only the archived-and-changed ones. Pass the store's
    /// mark-archived here (the client does: <c>MenuState.Boot</c> → <c>CvarService.MarkArchived</c>) so that
    /// provenance survives the port; a store that is never saved (a private world store) can pass null.
    /// </summary>
    public static ConfigInterpreter Load(ICvarService cvars, Func<string, string?> readFile,
        Action<string>? archiveHook, params string[] entryFiles)
        => Load(cvars, readFile, archiveHook, descriptionHook: null, entryFiles);

    /// <summary>
    /// <see cref="Load(ICvarService, Func{string, string?}, Action{string}, string[])"/> plus a
    /// <c>set name value "description"</c> help-string callback (<see cref="ConfigInterpreter.CvarDescriptionHook"/>).
    /// The client passes <c>CvarService.SetDescription</c> so the shipped tree's own help strings back
    /// <c>search</c>/<c>apropos</c> and Tab completion; headless callers that never show a console pass null.
    /// </summary>
    public static ConfigInterpreter Load(ICvarService cvars, Func<string, string?> readFile,
        Action<string>? archiveHook, Action<string, string>? descriptionHook, params string[] entryFiles)
    {
        var interp = new ConfigInterpreter(cvars, readFile)
        {
            CvarArchiveHook = archiveHook,
            CvarDescriptionHook = descriptionHook,
        };
        // `${* asis}` = "run my arguments as-is" — the passthrough form used by stock configs when these aren't
        // redefined to a no-op by the dedicated-server detection (which lives in the client/common tree we skip).
        interp.DefineAlias("if_client", "${* asis}");
        interp.DefineAlias("if_dedicated", "${* asis}");
        // `maxplayers` (DP Cmd_AddCommand, host_cmd.c:3070) — BEFORE the exec loop, because xonotic-server.cfg:31
        // is `maxplayers 16` and an unregistered two-token line would be swallowed by the interpreter's bare cvar
        // assignment instead of setting the server's slot count. This is the engine-always-has-it property the
        // shipped tree assumes; see ServerSlots.RegisterCommand.
        ServerSlots.RegisterCommand(interp);

        foreach (string file in entryFiles)
            interp.ExecuteFile(file);
        return interp;
    }

    /// <summary>
    /// Load the authoritative server gameplay configuration (<see cref="ServerEntry"/> + the notification table).
    /// This is the one call a headless/listen server makes after mounting assets to get real balance/physics/
    /// gametype/mutator/monster cvar values instead of the hand-curated defaults.
    /// </summary>
    /// <remarks>
    /// <see cref="VortexCommonEntry"/> comes last so the Vortex layer overrides the upstream chain.
    /// </remarks>
    public static ConfigInterpreter LoadServerConfig(ICvarService cvars, Func<string, string?> readFile)
    {
        SeedVoteCharacterClasses(cvars);
        return Load(cvars, readFile, ServerEntry, NotificationsEntry, VortexCommonEntry);
    }

    /// <summary>
    /// Immutable pre-parsed snapshot of <see cref="LoadServerConfig"/> produced off-thread (or cached across
    /// matches for the same VFS mount set) without mutating global <see cref="ServerSlots"/> state.
    /// Applying it to a fresh private server store replays every cvar assignment, private marker, alias, and
    /// <c>maxplayers</c> command in ~1-2 ms instead of re-reading and re-interpreting 32 <c>.cfg</c> files.
    /// </summary>
    public sealed class ServerConfigSnapshot
    {
        private readonly KeyValuePair<string, string>[] _cvars;
        private readonly string[] _privateCvars;
        private readonly KeyValuePair<string, string>[] _aliases;
        private readonly string[][] _maxPlayersCommands;
        private readonly int _cvarsAssigned;
        private readonly int _aliasesDefined;
        private readonly int _filesExecuted;
        private readonly int _filesMissing;

        private ServerConfigSnapshot(
            KeyValuePair<string, string>[] cvars,
            string[] privateCvars,
            KeyValuePair<string, string>[] aliases,
            string[][] maxPlayersCommands,
            int cvarsAssigned,
            int aliasesDefined,
            int filesExecuted,
            int filesMissing)
        {
            _cvars = cvars;
            _privateCvars = privateCvars;
            _aliases = aliases;
            _maxPlayersCommands = maxPlayersCommands;
            _cvarsAssigned = cvarsAssigned;
            _aliasesDefined = aliasesDefined;
            _filesExecuted = filesExecuted;
            _filesMissing = filesMissing;
        }

        /// <summary>Thread-safe: parse the full server cfg chain into an isolated snapshot without touching
        /// static <see cref="ServerSlots"/> state.</summary>
        public static ServerConfigSnapshot Build(Func<string, string?> readFile, Action<ICvarService>? seedDefaults = null)
        {
            var store = new SnapshotCvarStore();
            seedDefaults?.Invoke(store);
            SeedVoteCharacterClasses(store);

            var maxPlayersCmds = new List<string[]>(4);
            var interp = new ConfigInterpreter(store, readFile);
            interp.DefineAlias("if_client", "${* asis}");
            interp.DefineAlias("if_dedicated", "${* asis}");
            interp.RegisterCommand("maxplayers", argv =>
            {
                var copy = new string[argv.Count];
                for (int i = 0; i < argv.Count; i++)
                    copy[i] = argv[i];
                maxPlayersCmds.Add(copy);
            });

            interp.ExecuteFile(ServerEntry);
            interp.ExecuteFile(NotificationsEntry);
            interp.ExecuteFile(VortexCommonEntry);

            var cvars = new KeyValuePair<string, string>[store.Assigned.Count];
            int ci = 0;
            foreach (var kv in store.Assigned)
                cvars[ci++] = kv;

            var priv = new string[store.Private.Count];
            store.Private.CopyTo(priv);

            var aliases = new KeyValuePair<string, string>[interp.Aliases.Count];
            int ai = 0;
            foreach (var kv in interp.Aliases)
                aliases[ai++] = kv;

            return new ServerConfigSnapshot(
                cvars,
                priv,
                aliases,
                maxPlayersCmds.ToArray(),
                interp.CvarsAssigned,
                interp.AliasesDefined,
                interp.FilesExecuted,
                interp.FilesMissing);
        }

        /// <summary>Replay this snapshot onto <paramref name="cvars"/> and return an equivalent
        /// <see cref="ConfigInterpreter"/> with aliases and <c>maxplayers</c> registered.</summary>
        public ConfigInterpreter ApplyTo(ICvarService cvars, Func<string, string?> readFile)
        {
            for (int i = 0; i < _cvars.Length; i++)
                cvars.Set(_cvars[i].Key, _cvars[i].Value);
            for (int i = 0; i < _privateCvars.Length; i++)
                cvars.MarkPrivate(_privateCvars[i]);

            var interp = new ConfigInterpreter(cvars, readFile);
            for (int i = 0; i < _aliases.Length; i++)
                interp.DefineAlias(_aliases[i].Key, _aliases[i].Value);
            ServerSlots.RegisterCommand(interp);
            for (int i = 0; i < _maxPlayersCommands.Length; i++)
                interp.TryRunRegisteredCommand(_maxPlayersCommands[i]);
            interp.ApplySnapshotCounters(_cvarsAssigned, _aliasesDefined, _filesExecuted, _filesMissing);
            return interp;
        }

        private sealed class SnapshotCvarStore : ICvarService
        {
            private readonly Dictionary<string, string> _defaults = new(StringComparer.Ordinal);
            public readonly Dictionary<string, string> Assigned = new(StringComparer.Ordinal);
            public readonly HashSet<string> Private = new(StringComparer.Ordinal);

            public float GetFloat(string name)
                => float.TryParse(GetString(name), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : 0f;

            public string GetString(string name)
                => Assigned.TryGetValue(name, out string? s) ? s : GetDefault(name);

            public string GetDefault(string name)
                => _defaults.TryGetValue(name, out string? s) ? s : "";

            public void Set(string name, string value)
            {
                _defaults.TryAdd(name, value);
                Assigned[name] = value;
            }

            public void Register(string name, string defaultValue, CvarFlags flags = CvarFlags.None)
            {
                _defaults[name] = defaultValue;
            }

            public void MarkPrivate(string name) => Private.Add(name);
            public bool Has(string name) => _defaults.ContainsKey(name);
        }
    }
}
