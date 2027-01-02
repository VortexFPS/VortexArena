using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Conductor.Protocol;
using VortexArena.Common.Diagnostics;

namespace VortexArena.Net;

/// <summary>Game filter pills in the server browser.</summary>
public enum ServerGameFilter
{
    All = 0,
    VortexArena = 1,
    Xonotic = 2,
    Rexuiz = 3,
}

/// <summary>Sortable columns in the Vortex server browser.</summary>
public enum ServerSortColumn
{
    Players = 0,
    Name = 1,
    Rules = 2,
    Map = 3,
    Ping = 4,
}

/// <summary>Godot-free projection of a server row used for sorting.</summary>
public readonly record struct ServerSortKey(
    string Game,
    bool IsVortexArena,
    string Name,
    string Rules,
    string Map,
    int Humans,
    int Ping,
    string Address);

/// <summary>Godot-free projection of a server row used for LAN + WAN deduplication and metadata merging.</summary>
public readonly record struct ServerDedupeEntry(
    string Address,
    string AlternateAddress,
    string ServerId,
    bool IsLan,
    bool Favorite,
    bool Queried,
    string Game,
    bool IsVortexArena,
    uint BuildParity,
    string Name,
    string Map,
    string Gametype,
    int Players,
    int Bots,
    int MaxPlayers,
    int Ping,
    int QueryPort,
    string Region,
    bool Orchestrated,
    bool PasswordProtected,
    string ModName,
    bool Pure,
    bool PureAvailable,
    int QcFreeSlots,
    int ServerFlags,
    string QcStatus,
    string Version,
    string TermsOfServiceUrl,
    string PlayerNames,
    IReadOnlyList<ServerPlayer> Roster,
    string RelayAddress,
    string RelayOf,
    int RelayDelaySeconds);

/// <summary>
/// Godot-free server browser logic shared by the menu and unit tests: game filter matching,
/// Vortex-first default sorting, private/LAN IP classification, and LAN + WAN row deduplication.
/// </summary>
public static class ServerBrowserLogic
{
    /// <summary>
    /// Normalize a server's game slug to one of <c>"vortex"</c>, <c>"xonotic"</c>, <c>"rexuiz"</c>,
    /// <c>"nexuiz"</c>, or <c>""</c> when unqueried and unknown.
    /// </summary>
    public static string NormalizeGameSlug(string? game, bool isVortexArena, bool queried)
    {
        string raw = (game ?? "").Trim().ToLowerInvariant();
        if (raw is "vortex" or "vortexarena" or "vortex arena")
            return "vortex";
        if (raw is "xonotic" or "rexuiz" or "nexuiz")
            return raw;
        if (isVortexArena)
            return "vortex";
        if (queried)
            return "xonotic";
        return "";
    }

    /// <summary>True when this row represents a Vortex Arena server.</summary>
    public static bool IsVortexGame(string? game, bool isVortexArena)
    {
        if (isVortexArena)
            return true;
        string raw = (game ?? "").Trim();
        return string.Equals(raw, "vortex", StringComparison.OrdinalIgnoreCase)
               || string.Equals(raw, "vortexarena", StringComparison.OrdinalIgnoreCase)
               || string.Equals(raw, "vortex arena", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when a server matches the selected game filter pill.
    /// <c>nexuiz</c> servers group cleanly under <see cref="ServerGameFilter.Rexuiz"/>.
    /// </summary>
    public static bool MatchesGameFilter(string? game, bool isVortexArena, bool queried, ServerGameFilter filter)
    {
        if (filter == ServerGameFilter.All)
            return true;
        string slug = NormalizeGameSlug(game, isVortexArena, queried);
        return filter switch
        {
            ServerGameFilter.VortexArena => slug == "vortex",
            ServerGameFilter.Xonotic => slug == "xonotic",
            ServerGameFilter.Rexuiz => slug is "rexuiz" or "nexuiz",
            _ => true,
        };
    }

    /// <summary>
    /// Compare two servers for the Vortex server browser. When <paramref name="vortexFirst"/> is true
    /// (the default order before an explicit column-header sort), Vortex Arena servers always sort
    /// ahead of Xonotic/Rexuiz/Nexuiz servers, then by the chosen column, ping (unknown last), name,
    /// and address.
    /// </summary>
    public static int CompareServers(
        in ServerSortKey a,
        in ServerSortKey b,
        ServerSortColumn column,
        bool descending,
        bool vortexFirst)
    {
        if (vortexFirst)
        {
            bool aVortex = IsVortexGame(a.Game, a.IsVortexArena);
            bool bVortex = IsVortexGame(b.Game, b.IsVortexArena);
            if (aVortex != bVortex)
                return aVortex ? -1 : 1;
        }

        int dir = descending ? -1 : 1;
        int c = column switch
        {
            ServerSortColumn.Name => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
            ServerSortColumn.Rules => string.Compare(a.Rules, b.Rules, StringComparison.OrdinalIgnoreCase),
            ServerSortColumn.Map => string.Compare(a.Map, b.Map, StringComparison.OrdinalIgnoreCase),
            ServerSortColumn.Ping => 0,
            _ => a.Humans.CompareTo(b.Humans),
        } * dir;
        if (c != 0)
            return c;

        // Measured pings always come ahead of servers that never answered (-1).
        c = (a.Ping < 0 ? 1 : 0) - (b.Ping < 0 ? 1 : 0);
        if (c != 0)
            return c;

        c = a.Ping.CompareTo(b.Ping) * (column == ServerSortColumn.Ping ? dir : 1);
        if (c != 0)
            return c;

        c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        if (c != 0)
            return c;

        return string.CompareOrdinal(a.Address, b.Address);
    }

    /// <summary>Strip Quake colour codes and surrounding whitespace from a server hostname.</summary>
    public static string NormalizeHostname(string? hostname)
        => string.IsNullOrEmpty(hostname) ? "" : Log.StripColors(hostname).Trim();

    /// <summary>
    /// Split <c>host:port</c> or <c>[ipv6]:port</c> into its bare host and port (0 when omitted).
    /// </summary>
    public static bool TrySplitAddressPort(string? address, out string host, out int port)
    {
        host = "";
        port = 0;
        if (string.IsNullOrWhiteSpace(address))
            return false;

        string trimmed = address.Trim();
        if (trimmed[0] == '[')
        {
            int close = trimmed.IndexOf(']');
            if (close <= 1)
                return false;
            host = trimmed[1..close];
            if (close + 1 < trimmed.Length && trimmed[close + 1] == ':')
                int.TryParse(trimmed[(close + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port);
            return host.Length > 0;
        }

        int colon = trimmed.LastIndexOf(':');
        if (colon > 0 && trimmed.IndexOf(':') == colon)
        {
            host = trimmed[..colon];
            int.TryParse(trimmed[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port);
            return host.Length > 0;
        }

        host = trimmed;
        return host.Length > 0;
    }

    /// <summary>True when <paramref name="address"/> is a private/RFC1918, loopback, link-local, or ULA IP.</summary>
    public static bool IsPrivateOrLanAddress(string? address)
    {
        if (!TrySplitAddressPort(address, out string host, out _))
            return false;
        return IPAddress.TryParse(host, out IPAddress? ip) && IsPrivateOrLanIp(ip);
    }

    /// <summary>True when <paramref name="ip"/> is a private/RFC1918, loopback, link-local, CGNAT, or IPv6 ULA address.</summary>
    public static bool IsPrivateOrLanIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10                                        // 10.0.0.0/8 (RFC 1918)
                   || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)      // 172.16.0.0/12 (RFC 1918)
                   || (b[0] == 192 && b[1] == 168)                   // 192.168.0.0/16 (RFC 1918)
                   || b[0] == 127                                    // 127.0.0.0/8 (loopback)
                   || (b[0] == 169 && b[1] == 254)                   // 169.254.0.0/16 (link-local)
                   || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);    // 100.64.0.0/10 (CGNAT / overlay)
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal)
                return true;
            byte[] b = ip.GetAddressBytes();
            return (b[0] & 0xfe) == 0xfc;                            // fc00::/7 (unique local)
        }

        return false;
    }

    /// <summary>Return the lower valid ping, or whichever ping is known when one is unmeasured (<c>-1</c>).</summary>
    public static int SelectPreferredPing(int a, int b)
    {
        if (a < 0) return b;
        if (b < 0) return a;
        return Math.Min(a, b);
    }

    /// <summary>
    /// True when <paramref name="a"/> and <paramref name="b"/> represent the same server across LAN
    /// discovery and WAN/Conductor listings (or share the exact same address / Conductor <c>ServerId</c>).
    /// Never merges two distinct public WAN servers or two distinct LAN hosts.
    /// </summary>
    public static bool AreLanWanDuplicates(in ServerDedupeEntry a, in ServerDedupeEntry b)
    {
        if (a.Address.Length > 0 && string.Equals(a.Address, b.Address, StringComparison.OrdinalIgnoreCase))
            return true;

        if (a.ServerId.Length > 0 && b.ServerId.Length > 0
            && string.Equals(a.ServerId, b.ServerId, StringComparison.Ordinal))
        {
            return true;
        }

        bool aLan = a.IsLan || IsPrivateOrLanAddress(a.Address);
        bool bLan = b.IsLan || IsPrivateOrLanAddress(b.Address);
        if (aLan == bLan)
            return false;

        if (!a.Queried || !b.Queried)
            return false;

        if (!TrySplitAddressPort(a.Address, out _, out int portA) || portA <= 0)
            return false;
        if (!TrySplitAddressPort(b.Address, out _, out int portB) || portB <= 0)
            return false;
        if (portA != portB)
            return false;

        string hostA = NormalizeHostname(a.Name);
        string hostB = NormalizeHostname(b.Name);
        if (hostA.Length == 0 || hostB.Length == 0)
            return false;
        if (string.Equals(hostA, a.Address, StringComparison.OrdinalIgnoreCase)
            || string.Equals(hostB, b.Address, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(hostA, hostB, StringComparison.OrdinalIgnoreCase))
            return false;

        string mapA = (a.Map ?? "").Trim();
        string mapB = (b.Map ?? "").Trim();
        if (mapA.Length == 0 || mapB.Length == 0 || mapA == "?" || mapB == "?")
            return false;
        if (!string.Equals(mapA, mapB, StringComparison.OrdinalIgnoreCase))
            return false;

        string gameA = NormalizeGameSlug(a.Game, a.IsVortexArena, a.Queried);
        string gameB = NormalizeGameSlug(b.Game, b.IsVortexArena, b.Queried);
        if (gameA.Length > 0 && gameB.Length > 0
            && !string.Equals(gameA, gameB, StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    /// <summary>
    /// Merge a LAN-discovered entry and a WAN/Conductor entry into one row. Keeps the direct LAN
    /// address (for 1 ms local reachability without relying on hairpin NAT) and stores the WAN address
    /// in <see cref="ServerDedupeEntry.AlternateAddress"/>, while preserving the richer Conductor
    /// metadata (game, query port, roster, region, orchestrated, purity, free slots, mod name, password)
    /// and the lower valid ping.
    /// </summary>
    public static ServerDedupeEntry MergeEntries(in ServerDedupeEntry first, in ServerDedupeEntry second)
    {
        bool firstLan = first.IsLan || IsPrivateOrLanAddress(first.Address);
        bool secondLan = second.IsLan || IsPrivateOrLanAddress(second.Address);

        ServerDedupeEntry lan;
        ServerDedupeEntry rich;
        if (firstLan && !secondLan)
        {
            lan = first;
            rich = second;
        }
        else if (secondLan && !firstLan)
        {
            lan = second;
            rich = first;
        }
        else
        {
            bool secondRicher = (second.ServerId.Length > 0 && first.ServerId.Length == 0)
                                || (second.Roster.Count > first.Roster.Count)
                                || (second.Queried && !first.Queried);
            lan = secondRicher ? first : second;
            rich = secondRicher ? second : first;
        }

        string primaryAddress = firstLan != secondLan
            ? lan.Address
            : (lan.Address.Length > 0 ? lan.Address : rich.Address);
        string otherAddress = string.Equals(primaryAddress, rich.Address, StringComparison.OrdinalIgnoreCase)
            ? lan.Address
            : rich.Address;
        string alternateAddress = !string.IsNullOrEmpty(otherAddress)
                                  && !string.Equals(otherAddress, primaryAddress, StringComparison.OrdinalIgnoreCase)
            ? otherAddress
            : PickString(lan.AlternateAddress, rich.AlternateAddress);

        string game = PickString(rich.Game, lan.Game);
        bool isVortex = IsVortexGame(game, rich.IsVortexArena || lan.IsVortexArena);
        if (game.Length == 0 && isVortex)
            game = "vortex";

        bool useRichCounts = rich.Roster.Count > 0
                             || (rich.ServerId.Length > 0 && rich.MaxPlayers > 0)
                             || lan.MaxPlayers <= 0;
        int players = useRichCounts ? rich.Players : lan.Players;
        int bots = useRichCounts ? rich.Bots : lan.Bots;
        int maxPlayers = useRichCounts ? rich.MaxPlayers : lan.MaxPlayers;

        IReadOnlyList<ServerPlayer> roster = rich.Roster.Count > 0 ? rich.Roster : lan.Roster;
        string playerNames = PickString(rich.PlayerNames, lan.PlayerNames);

        bool pureAvailable = rich.PureAvailable || lan.PureAvailable;
        bool pure = rich.PureAvailable ? rich.Pure : lan.Pure;

        return new ServerDedupeEntry(
            Address: primaryAddress,
            AlternateAddress: alternateAddress,
            ServerId: PickString(rich.ServerId, lan.ServerId),
            IsLan: firstLan || secondLan,
            Favorite: first.Favorite || second.Favorite,
            Queried: first.Queried || second.Queried,
            Game: game,
            IsVortexArena: isVortex,
            BuildParity: lan.BuildParity != 0 ? lan.BuildParity : rich.BuildParity,
            Name: PickNonPlaceholder(rich.Name, rich.Address, lan.Name, lan.Address),
            Map: PickKnown(lan.Map, rich.Map),
            Gametype: PickKnown(rich.Gametype, lan.Gametype),
            Players: players,
            Bots: bots,
            MaxPlayers: maxPlayers,
            Ping: SelectPreferredPing(lan.Ping, rich.Ping),
            QueryPort: rich.QueryPort > 0 ? rich.QueryPort : lan.QueryPort,
            Region: PickString(rich.Region, lan.Region),
            Orchestrated: rich.Orchestrated || lan.Orchestrated,
            PasswordProtected: rich.PasswordProtected || lan.PasswordProtected,
            ModName: PickString(rich.ModName, lan.ModName),
            Pure: pure,
            PureAvailable: pureAvailable,
            QcFreeSlots: rich.QcFreeSlots >= 0 ? rich.QcFreeSlots : lan.QcFreeSlots,
            ServerFlags: rich.ServerFlags >= 0 ? rich.ServerFlags : lan.ServerFlags,
            QcStatus: PickString(rich.QcStatus, lan.QcStatus),
            Version: PickString(rich.Version, lan.Version),
            TermsOfServiceUrl: PickString(rich.TermsOfServiceUrl, lan.TermsOfServiceUrl),
            PlayerNames: playerNames,
            Roster: roster,
            RelayAddress: PickString(rich.RelayAddress, lan.RelayAddress),
            RelayOf: PickString(rich.RelayOf, lan.RelayOf),
            RelayDelaySeconds: rich.RelayDelaySeconds >= 0 ? rich.RelayDelaySeconds : lan.RelayDelaySeconds);
    }

    /// <summary>Deduplicate a sequence of server entries in order, merging LAN + WAN duplicates in place.</summary>
    public static List<ServerDedupeEntry> Deduplicate(IEnumerable<ServerDedupeEntry> entries)
    {
        var result = new List<ServerDedupeEntry>();
        foreach (ServerDedupeEntry entry in entries)
        {
            int matchIndex = -1;
            for (int i = 0; i < result.Count; i++)
            {
                if (AreLanWanDuplicates(result[i], entry))
                {
                    matchIndex = i;
                    break;
                }
            }
            if (matchIndex >= 0)
                result[matchIndex] = MergeEntries(result[matchIndex], entry);
            else
                result.Add(entry);
        }
        return result;
    }

    private static string PickString(string primary, string fallback)
        => !string.IsNullOrEmpty(primary) ? primary : (fallback ?? "");

    private static string PickKnown(string primary, string fallback)
        => !string.IsNullOrEmpty(primary) && primary != "?" ? primary : (!string.IsNullOrEmpty(fallback) ? fallback : "");

    private static string PickNonPlaceholder(string primary, string primaryAddr, string fallback, string fallbackAddr)
    {
        if (!string.IsNullOrEmpty(primary) && !string.Equals(primary, primaryAddr, StringComparison.OrdinalIgnoreCase))
            return primary;
        if (!string.IsNullOrEmpty(fallback) && !string.Equals(fallback, fallbackAddr, StringComparison.OrdinalIgnoreCase))
            return fallback;
        return PickString(primary, fallback);
    }
}
