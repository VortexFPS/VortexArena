using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Conductor.Protocol;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Net;

namespace VortexArena.Game.Menu;

/// <summary>
/// One row in the server browser. C# successor to QC's <c>entity</c>-per-server <c>ServerList</c> entries
/// (qcsrc/menu/xonotic/serverlist.qc), trimmed to the columns the browser shows.
/// </summary>
public sealed class ServerEntry
{
    public string Name = "";
    public string Address = "";       // "ip:port" — what Connect parses
    public string Map = "";
    public string Gametype = "";
    public int Players;
    public int Bots;
    public int MaxPlayers;
    public int Ping = -1;             // -1 = unknown / not yet measured
    public bool Favorite;
    public bool IsLan;

    // --- Fields derived from the server's `qcstatus` infostring key (SLIST_FIELD_QCSTATUS). Xonotic servers
    //     pack their gameplay-visible state into one colon-separated token list built by WinningConditionHelper
    //     (qcsrc/server/scores.qc:452): "gametype:version:P<purechanges>:S<freeslots>:F<serverflags>:T<tos>:
    //     M<modname>::<player labels>". The browser's categories, icons and row dimming all read these, which
    //     is why they are parsed onto the row rather than left in the raw string.

    /// <summary>The raw <c>qcstatus</c> value, kept so the Server Info dialog can show it verbatim.</summary>
    public string QcStatus = "";
    /// <summary>The server's game version (<c>g_xonoticversion</c>), token 1 of qcstatus.</summary>
    public string Version = "";
    /// <summary>The mod name (qcstatus <c>M</c>), lowercased. Empty = the server didn't report one.</summary>
    public string ModName = "";
    /// <summary>True when the server reports zero setting changes from stock (qcstatus <c>P0</c>).</summary>
    public bool Pure;
    /// <summary>False when the server didn't report purity at all — then <see cref="Pure"/> means nothing.</summary>
    public bool PureAvailable;
    /// <summary>Slots the gamecode will actually let you play in (qcstatus <c>S</c>); -1 = not reported.</summary>
    public int QcFreeSlots = -1;
    /// <summary>SERVERFLAG_* bits (qcstatus <c>F</c>); -1 = not reported.</summary>
    public int ServerFlags = -1;
    /// <summary>The server's terms-of-service URL (qcstatus <c>T</c>), if it published one.</summary>
    public string TermsOfServiceUrl = "";
    /// <summary>Space-separated player names, for the filter box (SLIST_FIELD_PLAYERS).</summary>
    public string PlayerNames = "";

    /// <summary>True when the server reports that it submits player statistics (SERVERFLAG_PLAYERSTATS).</summary>
    public bool HasPlayerStats => ServerFlags >= 0 && (ServerFlags & ServerListInfo.ServerFlagPlayerStats) != 0;
    /// <summary>... and to a non-default stats server (SERVERFLAG_PLAYERSTATS_CUSTOM).</summary>
    public bool HasCustomStatsServer => ServerFlags >= 0 && (ServerFlags & ServerListInfo.ServerFlagPlayerStatsCustom) != 0;

    /// <summary>Human players (SLIST_FIELD_NUMHUMANS): the connected count minus the bots among them.</summary>
    public int Humans => System.Math.Max(0, Players - Bots);

    /// <summary>Connectable slots (SLIST_FIELD_FREESLOTS) — what the "Full" filter and the row dimming test.</summary>
    public int FreeSlots => MaxPlayers > 0 ? System.Math.Max(0, MaxPlayers - Players) : 1;

    /// <summary>True for a bracketed IPv6 literal address (the QC <c>substring(s,0,1) == "["</c> test).</summary>
    public bool IsIPv6 => Address.StartsWith('[');
    /// <summary>True for a dotted IPv4 literal (QC IS_DIGIT on the first character).</summary>
    public bool IsIPv4 => Address.Length > 0 && Address[0] >= '0' && Address[0] <= '9';

    /// <summary>Which <see cref="ServerCategory"/> this row sorts under; filled by the browser on refresh.</summary>
    public ServerCategory Category = ServerCategory.Normal;

    // --- Joinability. The browser asks the STOCK Xonotic masters for its internet list, so most of what comes
    //     back is Darkplaces servers running the original QuakeC game. The native netcode shares no wire
    //     format with them; they are joined through legacy compatibility mode (planning/specs/legacy-compat.md)
    //     when Xonotic data is configured, and refused with setup instructions when it is not. Either way they
    //     sort under their own "Xonotic Servers (legacy mode)" heading (ServerCategory.Xonotic).

    /// <summary>True once this row has been filled in from a real <c>infoResponse</c>, rather than being a
    /// placeholder built from a bookmark or a typed address. Only a queried row can be judged.</summary>
    public bool Queried;

    /// <summary>
    /// True when the server tagged its reply with <see cref="Net.ServerNet.VortexServerKey"/> — i.e. it
    /// speaks this game's protocol rather than Darkplaces'.
    /// </summary>
    public bool IsVortexArena;

    /// <summary>The build-parity hash the server reported, or 0 when it isn't a VortexArena server.</summary>
    public uint BuildParity;

    /// <summary>Stable Conductor server identifier when listed by Conductor, or empty when unknown.</summary>
    public string ServerId = "";

    /// <summary>Secondary address for a row merged across LAN + WAN (e.g. the public WAN address when
    /// <see cref="Address"/> holds the direct LAN endpoint), so bookmarks and last-server lookups match either.</summary>
    public string AlternateAddress = "";

    /// <summary>Normalized game slug reported by Conductor or inferred from UDP getinfo
    /// (<c>"vortex"</c>, <c>"xonotic"</c>, <c>"rexuiz"</c>, <c>"nexuiz"</c>, or <c>""</c> when unknown).</summary>
    public string Game = "";

    /// <summary>Direct UDP <c>getinfo</c> ping port when distinct from the game port (0 = same as game port).</summary>
    public int QueryPort;

    /// <summary>GeoIP region hint from Conductor, or empty when unavailable.</summary>
    public string Region = "";

    /// <summary>True when this server is orchestrated by Conductor.</summary>
    public bool Orchestrated;

    /// <summary>True when joining requires a password.</summary>
    public bool PasswordProtected;

    /// <summary>Structured player roster from Conductor (empty when not reported).</summary>
    public IReadOnlyList<ServerPlayer> Roster = Array.Empty<ServerPlayer>();

    /// <summary>True when this server runs Rexuiz.</summary>
    public bool IsRexuiz => string.Equals(Game, "rexuiz", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for any queried non-Vortex Arena server (Xonotic, Rexuiz, Nexuiz).</summary>
    public bool IsLegacyGame => Queried && !IsVortexArena;

    // --- [T80 F2] Relays (planning/specs/demo-replay-and-spectator.md §18). Carried as getinfo keys rather than a
    //     master-announce field: the modern master lane's wire (Conductor.Protocol) is vendored and must stay
    //     byte-identical upstream, so a new announce field is an owner decision; the infostring is ours.

    /// <summary>A match server's relay (<c>vx_relay</c>, its <c>sv_relay_address</c>): where its spectators watch.
    /// Empty = none.</summary>
    public string RelayAddress = "";

    /// <summary>A relay's match (<c>vx_relay_of</c>, the match server's name). Empty = this row is not a relay.</summary>
    public string RelayOf = "";

    /// <summary>A relay's delay behind its match in seconds (<c>vx_relay_delay</c>); -1 = not reported.</summary>
    public int RelayDelaySeconds = -1;

    /// <summary>This row is a relay: everyone on it watches; nobody plays.</summary>
    public bool IsRelay => RelayOf.Length > 0;

    /// <summary>
    /// A server we have queried and know to be running stock Xonotic (or any other Darkplaces game) — the
    /// case the Join path refuses with an explanation rather than dropping the player into a connection
    /// that cannot possibly complete. An unqueried row is NOT this: we simply don't know yet, and a typed
    /// address deserves the benefit of the doubt.
    /// </summary>
    public bool IsIncompatibleXonotic => Queried && !IsVortexArena;

    /// <summary>Humans/slots, the QC players column (SLIST_FIELD_NUMHUMANS / maxclients).</summary>
    public string PlayersText => MaxPlayers > 0 ? $"{Humans}/{MaxPlayers}" : Humans.ToString();

    public string PingText => Ping < 0 ? "-" : Ping.ToString();
}


/// <summary>
/// The chosen match configuration produced by the Create-Game screen and handed to whoever starts the
/// server. C# successor to the bundle of cvars the QC <c>MapList_LoadMap</c> set before issuing the map
/// change (gametype, map, bot count/skill, time/frag limits).
/// </summary>
public sealed class MatchConfig
{
    public string ForgeTrialModel = ""; // A one-match third-person preview, independent of the saved profile.
    public string Gametype = "";   // GameType.NetName from the registry (e.g. "dm")
    public string Map = "";
    public int BotCount;
    public int BotSkill = -1;      // 0..10 (QC skill rungs); -1 = unspecified — leave the `skill` cvar alone
                                   // (a bare CLI `--host --bots N` must not stomp the user's/stock skill with 0)
    public int TimeLimit;          // minutes, 0 = none
    public int FragLimit;          // 0 = none

    // Server slot count for this match — how many clients (humans AND bots) the host may hold. 0 = unset, keep
    // whatever the config tree / CLI already chose. QC computes it in commands.cfg:114's menu_loadmap_prepare and
    // passes it to the engine's `maxplayers` command; the port's equivalent lands in ServerSlots before the host
    // starts. Not a raw menu_maxplayers copy: see CreateGameScreen for the max() the alias applies.
    public int Slots;

    // Campaign: a non-empty CampaignId boots this match in campaign mode (QC g_campaign 1 + _campaign_name +
    // _campaign_index). The server then resolves gametype/bots/skill/limits/mutators from the campaign file at
    // CampaignIndex; Map/Gametype/BotCount above are the menu's pre-resolved copy, used to load the BSP + fill
    // bots client-side. Empty = a normal Create-Game / Instant-Action match.
    public string CampaignId = "";
    public int CampaignIndex;

    public override string ToString() =>
        $"gametype={Gametype} map={Map} bots={BotCount} skill={(BotSkill >= 0 ? BotSkill.ToString() : "default")} " +
        $"timelimit={TimeLimit} fraglimit={FragLimit}" +
        (CampaignId.Length > 0 ? $" campaign={CampaignId}#{CampaignIndex}" : "");
}

/// <summary>
/// The server-browser model: owns the live <see cref="ServerEntry"/> list, persists favorites, runs a
/// best-effort LAN discovery, and queries the Xonotic master servers for the internet list. C# successor
/// to <c>serverlist.qc</c>'s refresh machinery — refresh populates a list, the UI renders it, Connect
/// resolves a row/address to a callback — matching the QC flow.
///
/// Both the LAN sweep and the internet query speak the real Darkplaces connectionless (out-of-band)
/// protocol via <see cref="MasterServerProtocol"/>: a 4×<c>0xFF</c> marker + ASCII command, so the probe
/// matches exactly what a VortexArena server's <c>getinfo</c> handler answers. The internet path is async —
/// <see cref="Refresh"/> kicks the queries off and returns; UDP replies arrive over the following frames,
/// so the menu must pump <see cref="Poll"/> each frame for the rows to fill in.
///
/// Networking is intentionally decoupled: this model never opens a game connection itself. It exposes
/// <see cref="ConnectRequested"/> (an "ip:port" string) which the host's net layer subscribes to and turns
/// into a real connect. Same idea for Create Game via <see cref="MatchConfig"/> and the screen's StartGame
/// callback. Owns a <see cref="ServerBrowserLink"/> UDP socket, hence <see cref="IDisposable"/>.
/// </summary>
public sealed class ServerBrowser : IDisposable
{
    /// <summary>Favorites persist alongside the menu settings file (<c>~/XonData/favorites.cfg</c> by default).</summary>
    private static string FavoritesPath => UserPaths.Resolve("favorites.cfg");

    /// <summary>The default VortexArena game port (DP <c>port</c> 26000) — the Connect default.</summary>
    public const int LanDiscoveryPort = 26000;

    /// <summary>
    /// How many ports above <see cref="LanDiscoveryPort"/> the LAN sweep probes. The game socket is ENet (it
    /// drops OOB datagrams), so a host answers <c>getinfo</c> on a side socket at <c>gamePort+1..+8</c>
    /// (<c>ServerNet.EnableLanDiscovery</c>); sweeping the small range finds every local server.
    /// </summary>
    private const int LanSweepRange = 9;

    /// <summary>
    /// The game names asked for in <c>getservers</c>. Both, against every configured master: <c>Vortex</c>
    /// because that is what this game's servers report (<see cref="GameIdentity.Name"/>), and <c>Xonotic</c>
    /// because the browser deliberately lists upstream's servers too — under their own heading, joined through
    /// legacy compatibility mode when Xonotic data is configured. A master that knows nothing
    /// about one of the two simply doesn't answer that query.
    /// </summary>
    private static readonly string[] GameNames = { GameIdentity.Name, GameIdentity.LegacyName };

    private const int Protocol = GameIdentity.DpProtocol;

    /// <summary>
    /// The masters a stock Xonotic client asks: <c>sv_master1</c>-<c>4</c> from xonotic-common.cfg, then
    /// DarkPlaces' own <c>sv_masterextra1</c>-<c>2</c> (Xonotic blanks <c>sv_masterextra3</c>). Mutable so a
    /// caller can point the browser at a private master; <see cref="RefreshInternet"/> resolves each
    /// <c>host:port</c> and queries it. Several publish only an IPv6 address — see <see cref="MasterAddress"/>.
    /// </summary>
    public List<string> Masters { get; } = new()
    {
        "dpm4.xonotic.xyz:27777",
        "dpm6.xonotic.xyz:27777",
        "master3.xonotic.org:27950",
        "master4.xonotic.org:42863",
        "dpmaster.deathmask.net:27950",
        "dpmaster.tchr.no:27950",
    };

    private readonly List<ServerEntry> _servers = new();
    private readonly List<string> _favoriteAddresses = new();

    /// <summary>The shared UDP socket for master queries + per-server info probes. Lazily created on refresh.</summary>
    private ServerBrowserLink? _link;

    /// <summary>
    /// The IPv6 twin of <see cref="_link"/>, for the masters that publish only an IPv6 address (an IPv4 socket
    /// cannot send to them). Null when the OS has no IPv6 stack.
    /// </summary>
    private ServerBrowserLink? _link6;

    /// <summary>Conductor HTTPS browser client (reused across refreshes for ETag caching).</summary>
    private readonly ConductorBrowserClient _conductor = new();
    private CancellationTokenSource? _fetchCts;
    private readonly ConcurrentQueue<(int Generation, ConductorBrowserClient.FetchResult Result)> _conductorResults = new();
    private int _refreshGeneration;

    /// <summary>Maps direct UDP <c>getinfo</c> probe endpoints (e.g. port 26001) back to the connectable
    /// game address key (<c>ip:26000</c>) for servers listed by Conductor.</summary>
    private readonly Dictionary<IPEndPoint, string> _probeToGameAddress = new();

    /// <summary>Addresses populated from Conductor in the current refresh, so late UDP <c>infoResponse</c>
    /// ping probes enrich live fields without clobbering Conductor's structured metadata.</summary>
    private readonly HashSet<string> _conductorPopulated = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The current server rows (read-only view for the UI).</summary>
    public IReadOnlyList<ServerEntry> Servers => _servers;

    /// <summary>
    /// Read-only lookup of the row for <paramref name="address"/> (normalized) — what the Server Info dialog
    /// reads when it pops up for the selected row (the C# stand-in for the QC host-cache index the
    /// serverinfo dialog reads via <c>gethostcachestring</c>). Returns null when no row matches (e.g. the
    /// address was typed manually and never queried). Append-only; never mutates the list.
    /// </summary>
    public ServerEntry? FindByAddress(string address)
    {
        if (string.IsNullOrEmpty(address))
            return null;
        string norm = NormalizeAddress(address);
        return _servers.Find(s => s.Address == norm)
               ?? _servers.Find(s => s.Address == address)
               ?? _servers.Find(s => s.AlternateAddress == norm)
               ?? _servers.Find(s => s.AlternateAddress == address);
    }

    /// <summary>
    /// Bumped on every change to the list — a row added, or an existing row's fields filled in by an async
    /// reply. The UI compares this between frames to know when to re-render (rows mutate in place, so a plain
    /// count check would miss detail fill-in). Starts at 0; <see cref="Refresh"/> is one change among many.
    /// </summary>
    public int Revision { get; private set; }

    /// <summary>
    /// Raised when the user asks to connect. The argument is the raw "ip" or "ip:port" target; the host's
    /// net layer wires this up (the QC equivalent was issuing a <c>connect &lt;ip&gt;</c> command).
    /// </summary>
    public event Action<string>? ConnectRequested;

    // No constructor work on purpose: the bookmark list lives in a cvar now, and this type is created from a
    // static field initialiser that can run before MenuState.Boot has applied the user's config. Every read
    // path calls LoadFavorites() itself, so the first touch is always after the store is populated.

    // -------------------------------------------------------------------------------------------------
    //  Refresh — rebuild the list from favorites + a LAN discovery sweep.
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Rebuild the server list. Starts from saved favorites, folds in any servers that answer a LAN
    /// discovery ping (within a short, bounded poll window), then kicks off the asynchronous internet
    /// query against the master servers. Non-blocking: the LAN results are immediate, while internet rows
    /// (and their pings) trickle in as the menu pumps <see cref="Poll"/> over subsequent frames.
    /// Never throws — networking failures are swallowed so the menu stays alive when offline.
    /// </summary>
    public void Refresh()
    {
        _servers.Clear();
        LoadFavorites();

        // 1) Favorites first — always shown so a saved server is one click away even when offline.
        foreach (string addr in _favoriteAddresses)
        {
            AddAndReturn(new ServerEntry
            {
                Name = addr,
                Address = addr,
                Gametype = "?",
                Map = "?",
                Favorite = true,
                Category = ServerCategory.Favorited,
            });
        }
        Revision++; // the Clear + favorites rebuild is itself a change the UI must pick up

        // 2) LAN sweep — append anything that replies on the local network right now.
        foreach (var lan in QueryLan())
            UpsertEntry(lan.Address, lan, isLan: true);

        // 3) Internet — fire getservers at each master; replies complete asynchronously via Poll().
        RefreshInternet();
    }

    // -------------------------------------------------------------------------------------------------
    //  Internet query — master servers (async; completes via Poll).
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Fetch the internet server list from Conductor over HTTPS (<c>cl_master_url</c>), or fall back to
    /// classic dpmaster UDP queries when <c>cl_master_url</c> is explicitly empty or Conductor fails.
    /// Always creates fresh UDP probe links so direct <c>getinfo</c> ping measurements stay isolated per
    /// refresh. Non-blocking: results land in <see cref="Poll"/> on the main thread. Never throws.
    /// </summary>
    public void RefreshInternet()
    {
        CancelConductorFetch();
        _refreshGeneration++;
        while (_conductorResults.TryDequeue(out _)) { }
        _probeToGameAddress.Clear();
        _conductorPopulated.Clear();

        // Use new reply ports so a late packet cannot be timed against the next refresh.
        CloseLinks();
        _link = TryCreateLink(System.Net.Sockets.AddressFamily.InterNetwork);
        if (System.Net.Sockets.Socket.OSSupportsIPv6)
            _link6 = TryCreateLink(System.Net.Sockets.AddressFamily.InterNetworkV6);

        string masterUrl = MenuState.Cvars.Has("cl_master_url")
            ? MenuState.Cvars.GetString("cl_master_url").Trim()
            : AnnounceProtocol.DefaultMasterUrl;

        if (masterUrl.Length == 0)
        {
            QueryClassicMasters();
            return;
        }

        int generation = _refreshGeneration;
        var cts = new CancellationTokenSource();
        _fetchCts = cts;
        CancellationToken token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                ConductorBrowserClient.FetchResult result = await _conductor.FetchAsync(masterUrl, token)
                    .ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                    _conductorResults.Enqueue((generation, result));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    _conductorResults.Enqueue((generation, new ConductorBrowserClient.FetchResult(
                        Array.Empty<ServerListEntry>(), false, ex.Message)));
                }
            }
        });
    }

    private void QueryClassicMasters()
    {
        if (_link is null)
            return;

        foreach (string master in Masters)
        {
            if (!MasterAddress.TryResolve(master, allowIPv6: _link6 is not null, out IPEndPoint? ep, out string? problem))
            {
                GD.Print($"[Menu] skipping master '{master}': {problem}");
                continue;
            }
            ServerBrowserLink target = ep!.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? _link6! : _link;
            // One line per master, not per game: both queries fail together when the route is missing (an
            // IPv6-only master on a machine whose IPv6 has no route out says "network is unreachable" here).
            try
            {
                foreach (string game in GameNames)
                    target.RequestServers(ep, game, Protocol);
            }
            catch (Exception e)
            {
                GD.Print($"[Menu] master query to {master} ({ep.Address}) failed: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Pump async Conductor results and UDP ping replies onto the list. The menu calls this each frame;
    /// rows appear and fill in over the following frames. No-op (and never throws) when no query is active.
    /// </summary>
    public void Poll()
    {
        try
        {
            while (_conductorResults.TryDequeue(out var item))
            {
                if (item.Generation != _refreshGeneration)
                    continue;
                ApplyConductorResult(item.Result);
            }
            _link?.Poll();
            _link6?.Poll();
        }
        catch (Exception e)
        {
            GD.Print($"[Menu] server-browser poll error: {e.Message}");
        }
    }

    private void ApplyConductorResult(ConductorBrowserClient.FetchResult result)
    {
        if (!result.Success)
        {
            GD.Print($"[Menu] Conductor server list failed ({result.Error}); falling back to classic dpmaster UDP.");
            QueryClassicMasters();
            return;
        }

        foreach (ServerListEntry entry in result.Servers)
        {
            string gameAddress = FormatAddressPort(entry.Address, entry.Port);
            ServerEntry? existing = _servers.Find(s => s.Address == gameAddress);
            ServerEntry row = existing ?? new ServerEntry { Address = gameAddress };

            row.ServerId = entry.ServerId ?? "";
            row.Favorite |= _favoriteAddresses.Contains(gameAddress);

            string game = string.IsNullOrEmpty(entry.Game) ? "vortex" : entry.Game;
            bool isVortex = string.Equals(game, "vortex", StringComparison.OrdinalIgnoreCase);

            row.Game = game;
            row.IsVortexArena = isVortex;
            row.BuildParity = isVortex ? unchecked((uint)entry.NetProtocol) : 0u;
            row.QueryPort = entry.QueryPort ?? 0;
            row.Name = string.IsNullOrEmpty(entry.Hostname) ? gameAddress : entry.Hostname;
            row.Map = entry.Map;
            row.Gametype = entry.Gametype;
            row.Players = entry.Players + entry.Bots;
            row.Bots = entry.Bots;
            row.MaxPlayers = entry.MaxPlayers;
            row.Version = entry.GameVersion;
            row.ModName = entry.ModName?.ToLowerInvariant() ?? "";
            row.Pure = entry.Pure ?? false;
            row.PureAvailable = entry.Pure.HasValue;
            row.QcFreeSlots = entry.FreeSlots ?? -1;
            row.ServerFlags = entry.ServerFlags ?? -1;
            row.TermsOfServiceUrl = entry.TosUrl ?? "";
            row.Region = entry.Region ?? "";
            row.Orchestrated = entry.Orchestrated;
            row.PasswordProtected = entry.PasswordProtected;
            row.Roster = entry.PlayerList ?? Array.Empty<ServerPlayer>();
            row.PlayerNames = row.Roster.Count > 0 ? string.Join('\n', row.Roster.Select(p => p.Name)) : "";
            row.RelayAddress = entry.RelayAddress ?? "";
            row.RelayOf = entry.RelayOf ?? "";
            row.RelayDelaySeconds = entry.RelayDelaySeconds ?? -1;
            if (row.IsRelay && row.RelayDelaySeconds > 0 && !row.Name.EndsWith(" delay", StringComparison.Ordinal))
                row.Name = $"{row.Name} - {row.RelayDelaySeconds} s delay";
            row.Queried = true;

            if (!string.IsNullOrEmpty(entry.QcStatus))
            {
                ParseQcStatus(row, entry.QcStatus);
                // Keep Conductor's structured fields whenever qcstatus omitted them.
                if (string.IsNullOrEmpty(row.ModName) && !string.IsNullOrEmpty(entry.ModName))
                    row.ModName = entry.ModName.ToLowerInvariant();
                if (!row.PureAvailable && entry.Pure.HasValue)
                {
                    row.Pure = entry.Pure.Value;
                    row.PureAvailable = true;
                }
                if (row.QcFreeSlots < 0 && entry.FreeSlots.HasValue)
                    row.QcFreeSlots = entry.FreeSlots.Value;
                if (row.ServerFlags < 0 && entry.ServerFlags.HasValue)
                    row.ServerFlags = entry.ServerFlags.Value;
                if (string.IsNullOrEmpty(row.TermsOfServiceUrl) && !string.IsNullOrEmpty(entry.TosUrl))
                    row.TermsOfServiceUrl = entry.TosUrl;
                if (string.IsNullOrEmpty(row.Version) && !string.IsNullOrEmpty(entry.GameVersion))
                    row.Version = entry.GameVersion;
                if (string.IsNullOrEmpty(row.Gametype) && !string.IsNullOrEmpty(entry.Gametype))
                    row.Gametype = entry.Gametype;
            }

            ServerEntry effective = MergeDuplicateIntoList(row, alreadyInList: existing is not null);
            _conductorPopulated.Add(effective.Address);

            // When merged with a LAN row that already measured direct LAN ping, keep that local ping
            // instead of issuing a redundant WAN probe over hairpin NAT.
            if (!(effective.IsLan && effective.Ping >= 0))
                ProbeConductorServer(entry, effective.Address);
        }

        Revision++;
    }

    private void ProbeConductorServer(ServerListEntry entry, string gameAddress)
    {
        string bareIp = entry.Address.Trim();
        if (bareIp.StartsWith('[') && bareIp.EndsWith(']'))
            bareIp = bareIp[1..^1];
        if (!IPAddress.TryParse(bareIp, out IPAddress? ip))
            return;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        int probePort = entry.QueryPort is > 0 and <= 65535 ? entry.QueryPort.Value : entry.Port;
        if (probePort is < 1 or > 65535)
            return;

        ServerBrowserLink? link = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? _link6 : _link;
        if (link is null)
            return;

        var probeEp = new IPEndPoint(ip, probePort);
        _probeToGameAddress[probeEp] = gameAddress;
        try
        {
            link.Probe(probeEp);
        }
        catch (Exception e)
        {
            GD.Print($"[Menu] ping probe to {probeEp} failed: {e.Message}");
        }
    }

    private static string FormatAddressPort(string host, int port)
    {
        string trimmed = host.Trim();
        if (trimmed.StartsWith('['))
            return trimmed.Contains("]:") ? trimmed : $"{trimmed}:{port}";
        return trimmed.Contains(':') ? $"[{trimmed}]:{port}" : $"{trimmed}:{port}";
    }

    private void CancelConductorFetch()
    {
        if (_fetchCts is null)
            return;
        try { _fetchCts.Cancel(); } catch (ObjectDisposedException) { }
        _fetchCts.Dispose();
        _fetchCts = null;
    }

    private ServerBrowserLink? TryCreateLink(System.Net.Sockets.AddressFamily family)
    {
        if (VortexArena.Common.HostThreads.Single) return null; // the link receives on a thread of its own
        ServerBrowserLink link;
        try
        {
            link = new ServerBrowserLink(family);
        }
        catch (Exception e)
        {
            GD.Print($"[Menu] {family} server query unavailable: {e.Message}");
            return null;
        }

        // A master answered: add a placeholder row per server and probe each for its details/ping. A getservers
        // list holds IPv4 servers only (even from an IPv6 master), so the probes go out on the IPv4 link.
        link.ServerListReceived += servers =>
        {
            ServerBrowserLink probe = _link ?? link;
            foreach ((IPAddress ip, int port) in servers)
            {
                string address = $"{ip}:{port}";
                try
                {
                    if (probe.Probe(new IPEndPoint(ip, port)) && !_servers.Exists(s => s.Address == address))
                        AddAndReturn(new ServerEntry { Name = address, Address = address });
                }
                catch (Exception e) { GD.Print($"[Menu] info probe to {address} failed: {e.Message}"); }
            }
        };

        // A server answered our probe: find/create its row and populate it from the infostring.
        link.InfoReceived += (from, info, ping) =>
        {
            string address = _probeToGameAddress.TryGetValue(from, out string? mapped)
                ? mapped
                : FormatAddressPort(from.Address.ToString(), from.Port);
            ServerEntry entry = _servers.Find(s => s.Address == address)
                                ?? AddAndReturn(new ServerEntry { Address = address });
            entry.Ping = entry.IsLan && entry.Ping >= 0
                ? ServerBrowserLogic.SelectPreferredPing(entry.Ping, ping)
                : ping;
            PopulateFromInfo(entry, info, fromConductor: _conductorPopulated.Contains(address));
            MergeDuplicateIntoList(entry, alreadyInList: true);
        };

        return link;
    }

    /// <summary>Add an entry to the list (bumping <see cref="Revision"/>) and hand it back so callers can keep populating it.</summary>
    private ServerEntry AddAndReturn(ServerEntry entry)
    {
        _servers.Add(entry);
        Revision++;
        return entry;
    }

    /// <summary>
    /// Insert <paramref name="entry"/> by address, or refresh an existing row's fields in place (favorites
    /// keep their star). Used by the immediate LAN sweep so a LAN server already listed as a favorite is
    /// updated rather than duplicated.
    /// </summary>
    private void UpsertEntry(string address, ServerEntry entry, bool isLan)
    {
        ServerEntry? existing = _servers.Find(s => s.Address == address);
        if (existing is null)
        {
            AddAndReturn(entry);
            return;
        }
        existing.Name = entry.Name;
        existing.Map = entry.Map;
        existing.Gametype = entry.Gametype;
        existing.Players = entry.Players;
        existing.Bots = entry.Bots;
        existing.MaxPlayers = entry.MaxPlayers;
        existing.Ping = entry.Ping;
        existing.QcStatus = entry.QcStatus;
        existing.Version = entry.Version;
        existing.ModName = entry.ModName;
        existing.Pure = entry.Pure;
        existing.PureAvailable = entry.PureAvailable;
        existing.QcFreeSlots = entry.QcFreeSlots;
        existing.ServerFlags = entry.ServerFlags;
        existing.TermsOfServiceUrl = entry.TermsOfServiceUrl;
        existing.PlayerNames = entry.PlayerNames;
        existing.Queried = entry.Queried;
        existing.IsVortexArena = entry.IsVortexArena;
        existing.BuildParity = entry.BuildParity;
        existing.ServerId = entry.ServerId;
        existing.AlternateAddress = entry.AlternateAddress;
        existing.Game = entry.Game;
        existing.QueryPort = entry.QueryPort;
        existing.Region = entry.Region;
        existing.Orchestrated = entry.Orchestrated;
        existing.PasswordProtected = entry.PasswordProtected;
        existing.Roster = entry.Roster;
        existing.RelayAddress = entry.RelayAddress;
        existing.RelayOf = entry.RelayOf;
        existing.RelayDelaySeconds = entry.RelayDelaySeconds;
        if (isLan) existing.IsLan = true;
        existing.Category = CategoryForEntry(existing);
        Revision++;
    }

    /// <summary>
    /// Deduplicate <paramref name="candidate"/> against existing rows in <see cref="_servers"/> using
    /// <see cref="ServerBrowserLogic.AreLanWanDuplicates"/>. When a LAN + WAN match is found, folds both
    /// into the existing row (keeping direct LAN address/ping and rich Conductor metadata) and removes any
    /// redundant row. Returns the surviving row.
    /// </summary>
    private ServerEntry MergeDuplicateIntoList(ServerEntry candidate, bool alreadyInList)
    {
        ServerDedupeEntry candSnap = ToDedupeEntry(candidate);
        ServerEntry? match = null;
        for (int i = 0; i < _servers.Count; i++)
        {
            ServerEntry other = _servers[i];
            if (ReferenceEquals(other, candidate))
                continue;
            if (ServerBrowserLogic.AreLanWanDuplicates(ToDedupeEntry(other), candSnap))
            {
                match = other;
                break;
            }
        }

        if (match is not null)
        {
            string oldMatchAddress = match.Address;
            ServerDedupeEntry merged = ServerBrowserLogic.MergeEntries(ToDedupeEntry(match), candSnap);
            ApplyDedupeEntry(match, merged);
            match.Category = CategoryForEntry(match);
            if (alreadyInList)
                _servers.Remove(candidate);
            if (_conductorPopulated.Contains(candidate.Address) || _conductorPopulated.Contains(oldMatchAddress))
                _conductorPopulated.Add(match.Address);
            Revision++;
            return match;
        }

        if (!alreadyInList)
            _servers.Add(candidate);
        candidate.Category = CategoryForEntry(candidate);
        return candidate;
    }

    private static ServerDedupeEntry ToDedupeEntry(ServerEntry e) => new(
        Address: e.Address,
        AlternateAddress: e.AlternateAddress,
        ServerId: e.ServerId,
        IsLan: e.IsLan,
        Favorite: e.Favorite,
        Queried: e.Queried,
        Game: e.Game,
        IsVortexArena: e.IsVortexArena,
        BuildParity: e.BuildParity,
        Name: e.Name,
        Map: e.Map,
        Gametype: e.Gametype,
        Players: e.Players,
        Bots: e.Bots,
        MaxPlayers: e.MaxPlayers,
        Ping: e.Ping,
        QueryPort: e.QueryPort,
        Region: e.Region,
        Orchestrated: e.Orchestrated,
        PasswordProtected: e.PasswordProtected,
        ModName: e.ModName,
        Pure: e.Pure,
        PureAvailable: e.PureAvailable,
        QcFreeSlots: e.QcFreeSlots,
        ServerFlags: e.ServerFlags,
        QcStatus: e.QcStatus,
        Version: e.Version,
        TermsOfServiceUrl: e.TermsOfServiceUrl,
        PlayerNames: e.PlayerNames,
        Roster: e.Roster,
        RelayAddress: e.RelayAddress,
        RelayOf: e.RelayOf,
        RelayDelaySeconds: e.RelayDelaySeconds);

    private static void ApplyDedupeEntry(ServerEntry target, in ServerDedupeEntry merged)
    {
        target.Address = merged.Address;
        target.AlternateAddress = merged.AlternateAddress;
        target.ServerId = merged.ServerId;
        target.IsLan = merged.IsLan;
        target.Favorite = merged.Favorite;
        target.Queried = merged.Queried;
        target.Game = merged.Game;
        target.IsVortexArena = merged.IsVortexArena;
        target.BuildParity = merged.BuildParity;
        target.Name = merged.Name;
        target.Map = merged.Map;
        target.Gametype = merged.Gametype;
        target.Players = merged.Players;
        target.Bots = merged.Bots;
        target.MaxPlayers = merged.MaxPlayers;
        target.Ping = merged.Ping;
        target.QueryPort = merged.QueryPort;
        target.Region = merged.Region;
        target.Orchestrated = merged.Orchestrated;
        target.PasswordProtected = merged.PasswordProtected;
        target.ModName = merged.ModName;
        target.Pure = merged.Pure;
        target.PureAvailable = merged.PureAvailable;
        target.QcFreeSlots = merged.QcFreeSlots;
        target.ServerFlags = merged.ServerFlags;
        target.QcStatus = merged.QcStatus;
        target.Version = merged.Version;
        target.TermsOfServiceUrl = merged.TermsOfServiceUrl;
        target.PlayerNames = merged.PlayerNames;
        target.Roster = merged.Roster;
        target.RelayAddress = merged.RelayAddress;
        target.RelayOf = merged.RelayOf;
        target.RelayDelaySeconds = merged.RelayDelaySeconds;
    }

    /// <summary>
    /// Copy the DP <c>infoResponse</c> key/values (the dict from
    /// <see cref="MasterServerProtocol.ParseInfoResponse"/>) onto a row: <c>hostname</c>, <c>mapname</c>,
    /// <c>gametype</c>, <c>clients</c>, <c>sv_maxclients</c>. Missing keys leave the field at its default.
    /// When <paramref name="fromConductor"/> is true, updates live ping/map/hostname/parity without wiping
    /// Conductor-provided roster, game slug, bot count (if omitted), region, orchestration, or password state.
    /// Bumps <see cref="Revision"/> since the row's visible fields changed.
    /// </summary>
    private void PopulateFromInfo(ServerEntry entry, IReadOnlyDictionary<string, string> info, bool fromConductor = false)
    {
        if (info.TryGetValue("hostname", out string? host) && host.Length > 0)
            entry.Name = host;
        else if (string.IsNullOrEmpty(entry.Name))
            entry.Name = entry.Address;

        // This IS a real reply, so the row can now be judged joinable or not (see IsIncompatibleXonotic).
        entry.Queried = true;
        bool hasVortexKey = info.TryGetValue(Net.ServerNet.VortexServerKey, out string? parity);
        if (!fromConductor || hasVortexKey)
        {
            entry.IsVortexArena = hasVortexKey;
            entry.BuildParity = hasVortexKey && uint.TryParse(parity, out uint reported) ? reported : (fromConductor ? entry.BuildParity : 0u);
        }

        if (!fromConductor)
        {
            if (entry.IsVortexArena)
                entry.Game = "vortex";
            else if (info.TryGetValue("gamename", out string? gn) && gn.Length > 0)
            {
                if (gn.Contains("rexuiz", StringComparison.OrdinalIgnoreCase)) entry.Game = "rexuiz";
                else if (gn.Contains("nexuiz", StringComparison.OrdinalIgnoreCase)) entry.Game = "nexuiz";
                else entry.Game = "xonotic";
            }
            else if (string.IsNullOrEmpty(entry.Game))
                entry.Game = "xonotic";
        }
        else if (hasVortexKey && string.IsNullOrEmpty(entry.Game))
        {
            entry.Game = "vortex";
        }

        if (info.TryGetValue("mapname", out string? map) && map.Length > 0) entry.Map = map;
        if (info.TryGetValue("qcstatus", out string? qc) && qc.Length > 0)
        {
            string prevMod = entry.ModName;
            bool prevPure = entry.Pure, prevPureAvail = entry.PureAvailable;
            int prevFree = entry.QcFreeSlots, prevFlags = entry.ServerFlags;
            string prevTos = entry.TermsOfServiceUrl, prevVer = entry.Version, prevGt = entry.Gametype;
            ParseQcStatus(entry, qc);
            if (fromConductor)
            {
                if (string.IsNullOrEmpty(entry.ModName) && prevMod.Length > 0) entry.ModName = prevMod;
                if (!entry.PureAvailable && prevPureAvail) { entry.Pure = prevPure; entry.PureAvailable = true; }
                if (entry.QcFreeSlots < 0 && prevFree >= 0) entry.QcFreeSlots = prevFree;
                if (entry.ServerFlags < 0 && prevFlags >= 0) entry.ServerFlags = prevFlags;
                if (string.IsNullOrEmpty(entry.TermsOfServiceUrl) && prevTos.Length > 0) entry.TermsOfServiceUrl = prevTos;
                if (string.IsNullOrEmpty(entry.Version) && prevVer.Length > 0) entry.Version = prevVer;
                if (string.IsNullOrEmpty(entry.Gametype) && prevGt.Length > 0) entry.Gametype = prevGt;
            }
        }
        if (info.TryGetValue("players", out string? pl) && (!fromConductor || (pl.Length > 0 && entry.Roster.Count == 0)))
            entry.PlayerNames = pl;
        if (info.TryGetValue("gametype", out string? gt) && gt.Length > 0)
            entry.Gametype = gt;

        int players = 0, bots = 0;
        bool hasClients = info.TryGetValue("clients", out string? c) && int.TryParse(c, out players);
        bool hasBots = info.TryGetValue("bots", out string? b) && int.TryParse(b, out bots);
        if (hasClients && (!fromConductor || hasBots || entry.Bots == 0))
            entry.Players = players;
        if (hasBots)
            entry.Bots = bots;
        if (info.TryGetValue("sv_maxclients", out string? m) && int.TryParse(m, out int max))
            entry.MaxPlayers = max;

        // [T80] relay keys: a relay's name says what it shows and how far behind ("Duel Final (relay) - 30 s delay").
        if (!fromConductor || info.ContainsKey("vx_relay"))
            entry.RelayAddress = info.TryGetValue("vx_relay", out string? relay) ? relay : "";
        if (!fromConductor || info.ContainsKey("vx_relay_of"))
            entry.RelayOf = info.TryGetValue("vx_relay_of", out string? relayOf) ? relayOf : "";
        if (!fromConductor || info.ContainsKey("vx_relay_delay"))
            entry.RelayDelaySeconds = info.TryGetValue("vx_relay_delay", out string? rd) && int.TryParse(rd, out int delay) && delay >= 0
                ? delay : -1;
        if (entry.IsRelay && entry.RelayDelaySeconds > 0 && !entry.Name.EndsWith(" delay", System.StringComparison.Ordinal))
            entry.Name = $"{entry.Name} - {entry.RelayDelaySeconds} s delay";

        // A VortexArena server answers getinfo on a SIDE socket and reports its real game port in the
        // infostring ("port") — re-key the row to the connectable address (and fold any duplicate row).
        // Skip when already keyed via Conductor's _probeToGameAddress mapping.
        if (!fromConductor && info.TryGetValue("port", out string? p) && int.TryParse(p, out int gamePort) && gamePort > 0)
        {
            int colonAt = entry.Address.LastIndexOf(':');
            string ip = colonAt > 0 ? entry.Address[..colonAt] : entry.Address;
            string rekeyed = $"{ip}:{gamePort}";
            if (rekeyed != entry.Address)
            {
                ServerEntry? existing = _servers.Find(s => s.Address == rekeyed && !ReferenceEquals(s, entry));
                if (existing is not null)
                {
                    entry.Favorite |= existing.Favorite;
                    _servers.Remove(existing);
                }
                entry.Address = rekeyed;
            }
            entry.Favorite |= _favoriteAddresses.Contains(rekeyed);
        }
        entry.Category = CategoryForEntry(entry);
        Revision++;
    }

    /// <summary>
    /// Split a server's <c>qcstatus</c> onto <paramref name="entry"/> — a direct port of the token walk
    /// <c>CategoryForEntry</c> and <c>drawListBoxItem</c> both do (serverlist.qc:117 / :853). Token 0 is the
    /// gametype, token 1 the version; from token 2 on, each is a one-letter key with the value after it, and an
    /// empty token ends the header section (what follows is the score-label block). Unknown keys are skipped,
    /// so a newer server adding one doesn't break the parse.
    /// </summary>
    private static void ParseQcStatus(ServerEntry entry, string qcstatus)
    {
        QcStatus q = ServerListInfo.ParseQcStatus(qcstatus);
        entry.QcStatus = qcstatus;
        if (q.Gametype.Length > 0)
            entry.Gametype = q.Gametype;
        entry.Version = q.Version;
        entry.Pure = q.Pure;
        entry.PureAvailable = q.PureAvailable;
        entry.QcFreeSlots = q.FreeSlots;
        entry.ServerFlags = q.ServerFlags;
        entry.ModName = q.ModName;
        entry.TermsOfServiceUrl = q.TermsOfServiceUrl;
    }

    // -------------------------------------------------------------------------------------------------
    //  Categories (serverlist.qc CategoryForEntry / CategoryOverride)
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Servers the master flagged as promoted, and servers the community list recommends. In Base these are
    /// fetched by the external response system (<c>_Nex_ExtResponseSystem_*</c>, an HTTP list pulled at
    /// startup); this port has no such fetch yet, so both stay empty and the <c>menu_slist_recommendations</c>
    /// bit-1 vote is a consistent "no" — which is exactly how Base behaves before its fetch completes. Public
    /// so a future fetcher can fill them without touching the categorisation logic.
    /// </summary>
    public List<string> PromotedServers { get; } = new();
    public List<string> RecommendedServers { get; } = new();

    /// <summary>
    /// Which category a row belongs to, before any override — the port of <c>CategoryForEntry</c>
    /// (serverlist.qc:117). Bookmarks win outright, then the recommendation vote, then the reported mod.
    /// </summary>
    public ServerCategory CategoryForEntry(ServerEntry e)
    {
        ICvarService cv = MenuState.Cvars;
        var input = new ServerListInfo.CategoryInput(
            IsFavorite: e.Favorite,
            IsPromoted: PromotedServers.Contains(e.Address),
            IsRecommended: RecommendedServers.Contains(e.Address),
            ModName: e.ModName,
            Pure: e.Pure,
            PureAvailable: e.PureAvailable,
            QcFreeSlots: e.QcFreeSlots,
            Humans: e.Humans,
            Ping: e.Ping,
            IsStockXonotic: e.IsIncompatibleXonotic);
        var rules = new ServerListInfo.RecommendationRules(
            Mode: (int)cv.GetFloat("menu_slist_recommendations"),
            MaxPing: cv.GetFloat("menu_slist_recommendations_maxping"),
            MinFreeSlots: cv.GetFloat("menu_slist_recommendations_minfreeslots"),
            MinHumans: cv.GetFloat("menu_slist_recommendations_minhumans"),
            PureThreshold: cv.GetFloat("menu_slist_recommendations_purethreshold"),
            ModImpurity: cv.GetFloat("menu_slist_modimpurity"));
        return ServerListInfo.CategoryForEntry(input, rules);
    }

    /// <summary>
    /// Fold a raw category through the override table, reading the enabled column out of the live cvar store.
    /// See <see cref="ServerListInfo.ApplyOverride"/> for what the two columns mean.
    /// </summary>
    public static ServerCategory CategoryOverride(ServerCategory cat)
        => ServerListInfo.ApplyOverride(cat,
            MenuState.Cvars.GetFloat("menu_slist_categories") != 0f,
            key => MenuState.Cvars.GetString($"menu_slist_categories_{key}_override"));

    /// <summary>The heading a category draws (the CTX'd SLCAT^ strings of serverlist.qh:150).</summary>
    public static string CategoryTitle(ServerCategory cat) => Localization.Tr(ServerListInfo.CategoryTitle(cat));

    // Preserve the short LAN discovery window. Each port has its own send time and the 10 ms
    // sleep between polls no longer gets counted as network latency.
    private IReadOnlyList<ServerEntry> QueryLan()
    {
        var found = new List<ServerEntry>();
        try
        {
            using var lan = new ServerBrowserLink();
            lan.InfoReceived += (from, info, ping) =>
            {
                var entry = new ServerEntry { Address = from.ToString(), IsLan = true, Ping = ping };
                PopulateFromInfo(entry, info);
                if (entry.QueryPort == 0 && ServerBrowserLogic.TrySplitAddressPort(entry.Address, out _, out int gamePort)
                    && gamePort > 0 && from.Port != gamePort)
                {
                    entry.QueryPort = from.Port;
                }
                found.Add(entry);
            };
            for (int port = LanDiscoveryPort; port < LanDiscoveryPort + LanSweepRange; port++)
                lan.Probe(new IPEndPoint(IPAddress.Broadcast, port));

            for (int attempt = 0; attempt < 5 && found.Count == 0; attempt++)
            {
                OS.DelayMsec(10);
                lan.Poll();
            }
        }
        catch (Exception e)
        {
            GD.Print($"[Menu] LAN discovery unavailable: {e.Message}");
        }
        return found;
    }

    // -------------------------------------------------------------------------------------------------
    //  Connect — resolve an address/row and fire the callback the net layer listens on.
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Normalise <paramref name="rawAddress"/> (default the port when omitted) and raise
    /// <see cref="ConnectRequested"/>. Returns the resolved target, or null if the address is blank.
    /// </summary>
    public string? Connect(string rawAddress)
    {
        string target = NormalizeAddress(rawAddress);
        if (string.IsNullOrEmpty(target))
            return null;

        if (ConnectRequested is null)
            GD.Print($"[Menu] Connect requested -> {target} (no net handler attached yet).");
        else
            ConnectRequested.Invoke(target);
        return target;
    }

    /// <summary>Trim an address and append the default port if the user omitted one.</summary>
    public static string NormalizeAddress(string raw)
    {
        string addr = raw?.Trim() ?? "";
        if (addr.Length == 0)
            return "";
        // IPv6 in brackets, or already has a :port — leave as-is. Bare host/IPv4 gets the default port.
        if (addr.StartsWith('[') || addr.Contains(':'))
            return addr;
        return $"{addr}:{LanDiscoveryPort}";
    }

    // -------------------------------------------------------------------------------------------------
    //  Favorites — add/remove + persistence.
    // -------------------------------------------------------------------------------------------------

    /// <summary>True when <paramref name="address"/> (normalised) is bookmarked — drives the Favorite toggle.</summary>
    public bool IsFavorite(string address)
    {
        LoadFavorites(); // the cvar is the store, and the console/`addfav` can change it behind our back
        return _favoriteAddresses.Contains(NormalizeAddress(address));
    }

    public void AddFavorite(string address)
    {
        string norm = NormalizeAddress(address);
        if (norm.Length == 0)
            return;
        LoadFavorites();
        if (_favoriteAddresses.Contains(norm))
            return;
        _favoriteAddresses.Add(norm);
        SaveFavorites();
    }

    public void RemoveFavorite(string address)
    {
        string norm = NormalizeAddress(address);
        LoadFavorites();
        if (_favoriteAddresses.Remove(norm))
            SaveFavorites();
    }

    /// <summary>
    /// QC <c>XonoticServerList_toggleFavorite</c>: flip a server's bookmark and re-sort, because bookmarking
    /// moves the row into (or out of) the Favorites category.
    /// </summary>
    public void ToggleFavorite(string address)
    {
        string norm = NormalizeAddress(address);
        ServerEntry? row = FindByAddress(norm);
        string alt = row is not null && row.AlternateAddress.Length > 0 ? NormalizeAddress(row.AlternateAddress) : "";
        bool wasFav = IsFavorite(norm) || (alt.Length > 0 && IsFavorite(alt));

        if (wasFav)
        {
            RemoveFavorite(norm);
            if (alt.Length > 0) RemoveFavorite(alt);
        }
        else
        {
            AddFavorite(norm);
        }

        // Recategorise in place rather than re-querying: the star changed, not the server.
        foreach (ServerEntry s in _servers)
        {
            if (s.Address != norm && s.AlternateAddress != norm && (alt.Length == 0 || (s.Address != alt && s.AlternateAddress != alt)))
                continue;
            s.Favorite = _favoriteAddresses.Contains(s.Address)
                         || (s.AlternateAddress.Length > 0 && _favoriteAddresses.Contains(s.AlternateAddress));
            s.Category = CategoryForEntry(s);
        }
        Revision++;
    }

    /// <summary>
    /// Read the bookmark list out of the <c>net_slist_favorites</c> cvar — the same store Base uses, so the
    /// <c>addfav</c>/<c>delfav</c> console aliases (data/core.pk3dir/commands.cfg:78) and the menu agree.
    /// The list is space-separated, exactly as <c>tokenize_console</c> reads it there.
    /// </summary>
    private void LoadFavorites()
    {
        MigrateLegacyFavorites();
        _favoriteAddresses.Clear();
        foreach (string token in MenuState.Cvars.GetString("net_slist_favorites")
                     .Split(' ', StringSplitOptions.RemoveEmptyEntries))
            _favoriteAddresses.Add(NormalizeAddress(token));
    }

    private void SaveFavorites()
        => MenuState.Cvars.Set("net_slist_favorites", string.Join(' ', _favoriteAddresses));

    /// <summary>
    /// One-time fold of the port's old <c>favorites.cfg</c> into the cvar, so nobody loses the servers they had
    /// bookmarked before the store moved. Deletes the file once its contents are in the cvar, which is what
    /// makes this run at most once.
    /// </summary>
    private void MigrateLegacyFavorites()
    {
        if (_migratedLegacy)
            return;
        _migratedLegacy = true;

        var cfg = new ConfigFile();
        if (cfg.Load(FavoritesPath) != Error.Ok)
            return;
        var legacy = (string[])cfg.GetValue("favorites", "addresses", Array.Empty<string>());

        var merged = new List<string>(MenuState.Cvars.GetString("net_slist_favorites")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        foreach (string addr in legacy)
        {
            string norm = NormalizeAddress(addr);
            if (norm.Length > 0 && !merged.Contains(norm))
                merged.Add(norm);
        }
        MenuState.Cvars.Set("net_slist_favorites", string.Join(' ', merged));
        DirAccess.RemoveAbsolute(FavoritesPath);
        GD.Print($"[Menu] migrated {legacy.Length} bookmark(s) from favorites.cfg into net_slist_favorites.");
    }

    private bool _migratedLegacy;

    // -------------------------------------------------------------------------------------------------
    //  Teardown — release the UDP socket.
    // -------------------------------------------------------------------------------------------------

    /// <summary>Release the master-server UDP socket and Conductor HTTP client. Idempotent; safe to call when no query ever ran.</summary>
    public void Dispose()
    {
        CancelConductorFetch();
        CloseLinks();
        _conductor.Dispose();
    }

    private void CloseLinks()
    {
        _link?.Dispose();
        _link = null;
        _link6?.Dispose();
        _link6 = null;
    }
}
