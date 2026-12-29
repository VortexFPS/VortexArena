using System.Text;
using System.Text.RegularExpressions;
using VortexArena.Common.Config;

namespace VortexArena.Engine.Migration;

/// <summary>
/// What a player's <c>config.cfg</c> and <c>autoexec.cfg</c> set, read as text. Nothing in them is run: aliases and
/// <c>exec</c> lines are only noted, and every other command is passed over.
/// </summary>
public sealed partial class XonoticConfig
{
    private const int MaxFileBytes = 8 * 1024 * 1024;

    // Commands that take an argument, so "say hello" is not taken for a setting called "say" (ConfigInterpreter has the same list).
    private static readonly HashSet<string> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        "in_bind", "in_bindmap", "in_releaseall", "bindlist", "sv_cmd", "cl_cmd", "menu_cmd", "cmd", "rcon", "qc_cmd_cl", "qc_cmd_sv", "qc_cmd_svmenu",
        "map", "devmap", "changelevel", "chmap", "gotomap", "gametype", "endmatch", "kill", "give", "god", "noclip", "team", "selectteam",
        "say", "say_team", "tell", "name", "color", "topcolor", "bottomcolor", "rate", "playermodel", "playerskin", "impulse",
        "kick", "ban", "banlist", "bans", "status", "quit", "disconnect", "connect", "reconnect",
        "playdemo", "timedemo", "stopdemo", "record", "stop", "saveconfig", "writeconfig", "ls", "dir", "which", "aliaslist", "maxplayers",
        "defer", "defer_clear", "defer_clear_all", "wait", "echo", "toggle", "cycle", "inc", "dec", "play", "play2", "playall",
        "cd", "sv_startdownload", "prvm_language", "fpredict", "fdisconnect", "togglemenu", "unalias", "vid_restart", "snd_restart", "r_restart",
        "menu_restart", "curl", "packet", "loadconfig", "bf", "music", "stopsound", "search", "apropos", "cvarlist", "cmdlist",
    };

    public readonly record struct Setting(string Value, string File);

    private readonly Dictionary<string, Setting> _cvars = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Setting> _binds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Setting> _badBinds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Setting name → its last value.</summary>
    public IReadOnlyDictionary<string, Setting> Cvars => _cvars;
    /// <summary>DarkPlaces key name → the command on it.</summary>
    public IReadOnlyDictionary<string, Setting> Binds => _binds;
    /// <summary>Bind lines that cannot be read, by key name (or the whole line when even that is missing).</summary>
    public IReadOnlyDictionary<string, Setting> MalformedBinds => _badBinds;
    public HashSet<string> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> ExecutedFiles { get; } = new();
    /// <summary>Addresses given to the <c>addfav</c> command.</summary>
    public List<string> AddedFavorites { get; } = new();
    /// <summary>Files that are there but could not be read.</summary>
    public List<string> Unreadable { get; } = new();

    public string Value(string name) => _cvars.TryGetValue(name, out Setting s) ? s.Value : "";

    /// <summary>Read the files in the order Xonotic does: what <c>autoexec.cfg</c> sets wins.</summary>
    public static XonoticConfig Load(string? configPath, string? autoexecPath)
    {
        var config = new XonoticConfig();
        foreach (string? path in new[] { configPath, autoexecPath })
        {
            if (path is null) continue;
            if (ReadText(path) is { } text) config.Parse(text, Path.GetFileName(path));
            else config.Unreadable.Add(Path.GetFileName(path));
        }
        return config;
    }

    internal static string? ReadText(string path)
    {
        try
        {
            // Shared: Xonotic may be running and hold its files open.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > MaxFileBytes) return null;
            using var reader = new StreamReader(file, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Parse(string text, string file)
    {
        // Line by line, as DarkPlaces does: a quote somebody forgot to close costs that line and not the rest of the file.
        bool comment = false;
        foreach (string raw in text.Split('\n'))
            foreach (string command in ConfigInterpreter.SplitIntoCommands(WithoutBlockComments(raw, ref comment)))
                Read(command, file);
    }

    private static string WithoutBlockComments(string line, ref bool inside)
    {
        var kept = new StringBuilder(line.Length);
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            bool Pair(string p) => string.CompareOrdinal(line, i, p, 0, 2) == 0;
            if (inside)
            {
                if (Pair("*/")) { inside = false; i++; kept.Append(' '); }
                continue;
            }
            if (quoted && line[i] == '\\' && i + 1 < line.Length) { kept.Append(line[i++]).Append(line[i]); continue; }
            if (line[i] == '"') quoted = !quoted;
            else if (!quoted && Pair("//")) break;
            else if (!quoted && Pair("/*") && (i == 0 || char.IsWhiteSpace(line[i - 1]))) { inside = true; i++; continue; }
            kept.Append(line[i]);
        }
        return kept.ToString();
    }

    private void Read(string command, string file)
    {
        List<string> argv = ConfigInterpreter.Tokenize(command);
        if (argv.Count == 0) return;
        switch (argv[0].ToLowerInvariant())
        {
            case "set" or "seta" or "setp" or "set_temp" or "seta_temp":
                if (argv.Count >= 2) Set(argv[1], argv.Count > 2 ? argv[2] : "", file);
                break;
            case "unset" or "cvar_reset":
                if (argv.Count >= 2) _cvars.Remove(argv[1]);
                break;
            case "bind": Bind(argv, command, file); break;
            case "unbind":
                if (argv.Count >= 2) { _binds.Remove(argv[1]); _badBinds.Remove(argv[1]); }
                break;
            case "unbindall": _binds.Clear(); _badBinds.Clear(); break;
            case "alias":
                if (argv.Count >= 2) Aliases.Add(argv[1]);
                break;
            case "exec":
                if (argv.Count >= 2) ExecutedFiles.Add(argv[1]);
                break;
            case "addfav":
                if (argv.Count >= 2) AddedFavorites.Add(argv[1]);
                break;
            default:
                if (argv.Count >= 2 && !Commands.Contains(argv[0]) && !Aliases.Contains(argv[0])) Set(argv[0], argv[1], file);
                break;
        }
    }

    private void Set(string name, string value, string file)
    {
        if (CvarName().IsMatch(name)) _cvars[name] = new Setting(value, file);
    }

    private void Bind(List<string> argv, string command, string file)
    {
        if (argv.Count == 1) { _badBinds[command] = new Setting("", file); return; }
        if (argv.Count == 2 || OpenQuote(command))
        {
            _badBinds[argv[1]] = new Setting(argv.Count > 2 ? string.Join(' ', argv.Skip(2)) : "", file);
            return;
        }
        _badBinds.Remove(argv[1]);
        _binds[argv[1]] = new Setting(string.Join(' ', argv.Skip(2)).Trim(), file);
    }

    private static bool OpenQuote(string s)
    {
        bool open = false;
        for (int i = 0; i < s.Length; i++)
        {
            if (open && s[i] == '\\') i++;
            else if (s[i] == '"') open = !open;
        }
        return open;
    }

    /// <summary>
    /// The value the engine would store: <c>$$</c> is a dollar sign. False when it names another setting, whose value
    /// only running the file could tell.
    /// </summary>
    public static bool TryLiteral(string raw, out string value)
    {
        value = raw;
        if (!raw.Contains('$')) return true;
        string rest = raw.Replace("$$", "");
        value = raw.Replace("$$", "$");
        return !VariableReference().IsMatch(rest);
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.\-]*$")] private static partial Regex CvarName();
    [GeneratedRegex(@"\$(\{|[A-Za-z0-9_*""])")] private static partial Regex VariableReference();
}

/// <summary>Bookmarked servers: reading them out of a Xonotic folder, and telling when two are the same one.</summary>
public static partial class XonoticFavorites
{
    public const string Cvar = "net_slist_favorites";
    private const string DefaultPort = "26000";

    /// <summary>The addresses in the settings and in <c>favorites.cfg</c>, each server once.</summary>
    public static IReadOnlyList<string> Read(XonoticConfig config, string? favoritesPath)
    {
        var all = new List<string>(Split(config.Value(Cvar)));
        all.AddRange(config.AddedFavorites);
        if (favoritesPath is not null && XonoticConfig.ReadText(favoritesPath) is { } text) all.AddRange(ReadFile(text));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return all.Where(IsAddress).Where(a => seen.Add(Normalize(a))).ToList();
    }

    // Three shapes are around: commands (seta net_slist_favorites "…", addfav …), a plain list with one address on each
    // line, and the [favorites] addresses=PackedStringArray("…") this game wrote in its early versions.
    private static IEnumerable<string> ReadFile(string text)
    {
        var commands = new XonoticConfig();
        commands.Parse(text, "favorites.cfg");
        foreach (string a in Split(commands.Value(Cvar)).Concat(commands.AddedFavorites)) yield return a;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("addresses", StringComparison.OrdinalIgnoreCase) && line.Contains('='))
                foreach (Match m in Quoted().Matches(line))
                    foreach (string a in Split(m.Groups[1].Value)) yield return a;
            else if (line.Trim('"') is var bare && LooksLikeHost(bare)) yield return bare;
        }
    }

    public static IEnumerable<string> Split(string list) => list.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>One form for each server, to compare by: lower case with a port, or a server's key as it is.</summary>
    public static string Normalize(string address)
    {
        string a = address.Trim();
        if (IsKeyFingerprint(a)) return a;
        a = a.ToLowerInvariant();
        if (a.StartsWith('[')) return a.EndsWith(']') ? $"{a}:{DefaultPort}" : a;
        return a.Contains(':') ? a : $"{a}:{DefaultPort}";
    }

    public static bool IsAddress(string a) => a.Length is > 0 and <= 128 && (IsKeyFingerprint(a) || Address().IsMatch(a));
    private static bool IsKeyFingerprint(string a) => a.Length == 44 && Fingerprint().IsMatch(a);
    private static bool LooksLikeHost(string a) => IsKeyFingerprint(a) || Address().IsMatch(a) && (a.Contains('.') || a.Contains(':'));

    [GeneratedRegex(@"^(\[[0-9A-Fa-f:.%A-Za-z]+\](:\d{1,5})?|[A-Za-z0-9][A-Za-z0-9.\-]*(:\d{1,5})?|[0-9A-Fa-f:]*::[0-9A-Fa-f:]*)$")] private static partial Regex Address();
    [GeneratedRegex(@"^[A-Za-z0-9+/]{43}=$")] private static partial Regex Fingerprint();
    [GeneratedRegex("\"([^\"]*)\"")] private static partial Regex Quoted();
}
