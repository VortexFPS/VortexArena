using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Net;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The server list as the Vortex menu reads it. The list itself is <see cref="MultiplayerScreen.Browser"/>, shared with
/// the classic menu; this adds what the pages say about a server (which rules it runs, whether it suits quick play),
/// one way to join it, and the memory of the last server played on.
/// </summary>
public static class VxServers
{
    public const string LastCvar = "menu_last_server";
    public const string ModesCvar = "menu_quick_modes", PingCvar = "menu_quick_maxping", StockCvar = "menu_quick_stock",
        BotsCvar = "menu_quick_bots", XonoticCvar = "menu_quick_xonotic";

    private const ulong Cooldown = 10_000;
    private static ulong _next;
    private static bool _asked;

    public static ServerBrowser Browser => MultiplayerScreen.Browser;
    public static int Revision => Browser.Revision;
    /// <summary>When the list was last asked for, in engine milliseconds.</summary>
    public static ulong AskedAt { get; private set; }

    public static void RegisterDefaults(CvarService c)
    {
        c.Register(LastCvar, "", CvarFlags.Save, "address of the last server played on, offered again on the menu's home page");
        c.Register(ModesCvar, "ctf dm freezetag", CvarFlags.Save, "game modes quick play looks for");
        c.Register(PingCvar, "120", CvarFlags.Save, "highest ping quick play accepts, in milliseconds; 0 for any");
        c.Register(StockCvar, "0", CvarFlags.Save, "1 keeps quick play to servers with stock rules");
        c.Register(BotsCvar, "1", CvarFlags.Save, "0 keeps quick play off servers where only bots are playing");
        c.Register(XonoticCvar, "1", CvarFlags.Save, "1 lets quick play pick Xonotic servers too");
    }

    /// <summary>Ask the masters again, unless that was done moments ago.</summary>
    public static void Refresh(bool force = false)
    {
        ulong now = Time.GetTicksMsec();
        if (MultiplayerScreen.SuppressAutoRefresh && !force || _asked && now < _next && !force)
            return;
        (_asked, _next, AskedAt) = (true, now + Cooldown, now);
        Browser.Refresh();
    }

    public static void Poll() => Browser.Poll();

    /// <summary>Everything worth showing: servers that answered, and favourites even when they did not.</summary>
    public static IEnumerable<ServerEntry> Known()
    {
        foreach (ServerEntry s in Browser.Servers)
            if (s.Queried || s.Favorite) yield return s;
    }

    private static int s_totalsRev = int.MinValue;
    private static (int Servers, int Players) s_totals;
    private static int s_totalsTextRev = int.MinValue;
    private static int s_totalsTextLangVer = int.MinValue;
    private static bool s_totalsTextLooking;
    private static string s_totalsText = "";

    public static (int Servers, int Players) Totals()
    {
        int rev = Browser.Revision;
        if (rev == s_totalsRev) return s_totals;
        int n = 0, p = 0;
        foreach (ServerEntry s in Browser.Servers)
            if (s.Queried) { n++; p += s.Humans; }
        s_totalsRev = rev;
        return s_totals = (n, p);
    }

    public static string TotalsText()
    {
        int rev = Browser.Revision;
        int langVer = Localization.Version;
        (int n, int p) = Totals();
        bool looking = n == 0 && Time.GetTicksMsec() - AskedAt < 4000;
        if (rev == s_totalsTextRev && langVer == s_totalsTextLangVer && looking == s_totalsTextLooking)
            return s_totalsText;
        s_totalsTextRev = rev;
        s_totalsTextLangVer = langVer;
        s_totalsTextLooking = looking;
        if (n == 0)
            return s_totalsText = looking ? Localization.Tr("Looking for servers") : Localization.Tr("No servers found");
        return s_totalsText = $"{n} {Localization.Tr(n == 1 ? "server" : "servers")}, {p} {Localization.Tr(p == 1 ? "player online" : "players online")}";
    }

    // ---------------------------------------------------------------------------------------------- describing

    public enum Code { Stock, Changed, Mod, Xonotic, Unknown }

    /// <summary>True when <paramref name="s"/> is a Vortex Arena server.</summary>
    public static bool IsVortex(ServerEntry s) => ServerBrowserLogic.IsVortexGame(s.Game, s.IsVortexArena);

    /// <summary>True when <paramref name="s"/> matches the selected game filter pill.</summary>
    public static bool MatchesGameFilter(ServerEntry s, ServerGameFilter filter)
        => ServerBrowserLogic.MatchesGameFilter(s.Game, s.IsVortexArena, s.Queried, filter);

    /// <summary>Display label for a game filter pill.</summary>
    public static string GameFilterLabel(ServerGameFilter filter) => filter switch
    {
        ServerGameFilter.VortexArena => "Vortex Arena",
        ServerGameFilter.Xonotic => "Xonotic",
        ServerGameFilter.Rexuiz => "Rexuiz",
        _ => "All",
    };

    /// <summary>Game icon slug for a filter pill, or empty for <see cref="ServerGameFilter.All"/>.</summary>
    public static string GameFilterIconSlug(ServerGameFilter filter) => filter switch
    {
        ServerGameFilter.VortexArena => "vortex",
        ServerGameFilter.Xonotic => "xonotic",
        ServerGameFilter.Rexuiz => "rexuiz",
        _ => "",
    };

    /// <summary>Primary rule-chip label used when sorting by the Rules column.</summary>
    public static string RulesLabel(ServerEntry s)
    {
        foreach ((string t, _) in Chips(s)) return t;
        return "";
    }

    /// <summary>Compare two server rows via <see cref="ServerBrowserLogic.CompareServers"/>.</summary>
    public static int CompareServers(ServerEntry a, ServerEntry b, ServerSortColumn column, bool descending, bool vortexFirst)
    {
        var ka = new ServerSortKey(a.Game, a.IsVortexArena, Name(a), RulesLabel(a), MapTitle(a.Map), a.Humans, a.Ping, a.Address);
        var kb = new ServerSortKey(b.Game, b.IsVortexArena, Name(b), RulesLabel(b), MapTitle(b.Map), b.Humans, b.Ping, b.Address);
        return ServerBrowserLogic.CompareServers(ka, kb, column, descending, vortexFirst);
    }

    /// <summary>What a player will run into there, judged from the server's own status line.</summary>
    public static Code CodeOf(ServerEntry s) =>
        !s.Queried ? Code.Unknown
        : s.IsIncompatibleXonotic ? Code.Xonotic
        : s.ModName.Length > 0 && !ServerListInfo.IsStockGame(s.ModName) ? Code.Mod
        : s.PureAvailable && !s.Pure ? Code.Changed
        : Code.Stock;

    private static readonly Dictionary<string, string> ModNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["instagib"] = "InstaGib", ["minstagib"] = "InstaGib", ["overkill"] = "Overkill", ["ok"] = "Overkill", ["cts"] = "Race", ["xdf"] = "Defrag",
        ["defrag"] = "Defrag", ["xpm"] = "XPM", ["nix"] = "NIX", ["nexball"] = "Nexball", ["dodging"] = "Dodging", ["smb"] = "SMB",
    };

    /// <summary>The rule set or mod's name, or "" for stock rules.</summary>
    public static string ModOf(ServerEntry s) =>
        s.ModName.Length == 0 || ServerListInfo.IsStockGame(s.ModName) ? "" : ModNames.TryGetValue(s.ModName, out string? n) ? n : MenuColorCodes.Strip(s.ModName);

    public static IEnumerable<(string Text, VxPaint.Tone Tone)> Chips(ServerEntry s)
    {
        if (!s.Queried) { yield return (Localization.Tr("No answer"), VxPaint.Tone.Plain); yield break; }
        string mod = ModOf(s);
        if (mod.Length > 0) yield return (mod, VxPaint.Tone.Cyan);
        else if (s.PureAvailable && !s.Pure) yield return (Localization.Tr("Changed rules"), VxPaint.Tone.Plain);
        else if (s.PureAvailable) yield return (Localization.Tr("Stock rules"), VxPaint.Tone.Plain);
        if (s.IsRexuiz) yield return ("Rexuiz", VxPaint.Tone.Plain);
        else if (s.IsIncompatibleXonotic) yield return ("Xonotic", VxPaint.Tone.Plain);
    }

    public static string ModeName(string gametype) =>
        gametype.Length == 0 || gametype == "?" ? "" : GameTypes.ByName(gametype == "ft" ? "freezetag" : gametype)?.DisplayName is { Length: > 0 } n ? Localization.Tr(n) : gametype.ToUpperInvariant();

    /// <summary>"Capture the Flag" where a line is long enough, the usual short name in a narrow list.</summary>
    public static string ModeShort(string gametype) => gametype switch { "tdm" => Localization.Tr("Team DM"), "lms" => Localization.Tr("Last Standing"), "tka" => Localization.Tr("Team Keepaway"), _ => ModeName(gametype) };

    private static readonly Dictionary<string, string> Titles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A map's own title when it is installed here, otherwise its file name made readable.</summary>
    public static string MapTitle(string map)
    {
        if (map.Length == 0 || map == "?") return "";
        if (Titles.TryGetValue(map, out string? had)) return had;
        string title = "";
        if (MenuState.Vfs is { } vfs && vfs.Exists($"maps/{map}.mapinfo"))
        {
            string t = MapInfoCache.Get(map).Title;
            if (t.Length > 0 && t[0] != '<') title = MenuColorCodes.Strip(t).TrimEnd(' ', '-');
        }
        if (title.Length == 0)
        {
            var words = map.Split(new[] { '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < words.Length; i++) words[i] = char.ToUpperInvariant(words[i][0]) + words[i][1..];
            title = string.Join(' ', words);
        }
        return Titles[map] = title;
    }

    public static void ForgetTitles() => Titles.Clear();

    public static string Name(ServerEntry s) => MenuColorCodes.Strip(s.Name).Trim() is { Length: > 0 } n ? n : s.Address;

    public static Color PingColor(int ping) => ping < 0 ? Vx.Muted
        : ping < 60 ? Vx.Frost
        : ping < 150 ? Vx.Amber
        : new Color("ff8a72");

    // --------------------------------------------------------------------------------------------- quick play

    public static HashSet<string> QuickModes()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string m in MenuState.Cvars.GetString(ModesCvar).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!GameTypes.IsHidden(m)) set.Add(m);
        return set;
    }

    public static void SetQuickModes(IEnumerable<string> modes) => Save(ModesCvar, string.Join(' ', modes));

    public static void Save(string cvar, string value)
    {
        MenuState.Cvars.Set(cvar, value);
        MenuState.Cvars.MarkArchived(cvar);
    }

    /// <summary>Servers quick play would join, best first: people in it, room for one more, and a short way there.</summary>
    public static List<ServerEntry> Fitting()
    {
        CvarService c = MenuState.Cvars;
        HashSet<string> modes = QuickModes();
        float maxPing = c.GetFloat(PingCvar);
        bool stock = c.GetFloat(StockCvar) != 0f, bots = c.GetFloat(BotsCvar) != 0f, xonotic = c.GetFloat(XonoticCvar) != 0f;
        var fit = new List<ServerEntry>();
        foreach (ServerEntry s in Browser.Servers)
        {
            if (!s.Queried || s.Ping < 0 || s.FreeSlots < 1 || maxPing > 0f && s.Ping > maxPing) continue;
            if (!modes.Contains(s.Gametype == "ft" ? "freezetag" : s.Gametype)) continue;
            if (s.Humans < 1 && !(bots && s.Bots > 0)) continue;
            if (!xonotic && s.IsIncompatibleXonotic) continue;
            if (stock && (ModOf(s).Length > 0 || s.PureAvailable && !s.Pure)) continue;
            fit.Add(s);
        }
        fit.Sort((a, b) => Score(b).CompareTo(Score(a)));
        return fit;
    }

    // Eight people is a full enough match; past that a shorter ping matters more than a longer name list.
    private static float Score(ServerEntry s) => Mathf.Min(s.Humans, 8) * 14f - Mathf.Max(0, s.Ping - 20) * 0.5f + (s.Favorite ? 25f : 0f) + (s.Humans == 0 ? -40f : 0f);

    /// <summary>The server with the most people on it, for the home page.</summary>
    public static ServerEntry? Busiest()
    {
        ServerEntry? best = null;
        foreach (ServerEntry s in Browser.Servers)
            if (s.Queried && s.Humans >= 2 && s.FreeSlots > 0 && (best is null || s.Humans > best.Humans || s.Humans == best.Humans && s.Ping < best.Ping))
                best = s;
        return best;
    }

    // ------------------------------------------------------------------------------------------------ joining

    /// <summary>The last server played on, once it has answered and has room.</summary>
    public static ServerEntry? Last()
    {
        string at = MenuState.Cvars.GetString(LastCvar);
        return at.Length > 0 && Browser.FindByAddress(at) is { Queried: true, FreeSlots: > 0 } s ? s : null;
    }

    /// <summary>Called by the shell whenever it connects somewhere, whatever asked for it.</summary>
    public static void Remember(string address)
    {
        string at = ServerBrowser.NormalizeAddress(address);
        if (at.Length > 0) Save(LastCvar, at);
    }

    public static void Join(VortexMenu host, string address)
    {
        if (Browser.FindByAddress(ServerBrowser.NormalizeAddress(address)) is { IsIncompatibleXonotic: true } old)
        {
            // Xonotic's own servers are joined through the compatibility client, which needs Xonotic's data files.
            if (MultiplayerScreen.LegacyConnectRequested is { } legacy && VortexArena.Game.Legacy.LegacyData.IsConfigured(MenuState.Cvars))
                legacy(old.Address);
            else
            {
                string who = MenuColorCodes.Strip(old.Name).Trim();
                if (who.Length == 0) who = old.Address;
                host.Ask("Xonotic server",
                    $"{who}\n\nThis is a stock Xonotic server. Vortex Arena joins Xonotic servers in legacy compatibility mode automatically when Xonotic game data is configured.\n\nSet legacy_xonotic_data in the console to a Xonotic \"data\" folder, or pick a Vortex Arena server.",
                    ("OK", () => { }));
            }
            return;
        }
        Browser.Connect(address);
    }
}
