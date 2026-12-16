namespace VortexArena.Net;

/// <summary>
/// The client's loop guard for server redirects [T80]. A match server with <c>sv_relay_address</c> set answers
/// a spectator with <c>HandshakeRedirect</c>, and the client reconnects there on its own. Two misconfigured
/// servers pointing at each other (or a relay that, itself, has a relay address set) would otherwise bounce the
/// client forever with a loading screen flashing; this keeps the chain short and acyclic.
///
/// <para>One trail lives for one user-initiated connect. <see cref="Start"/> is called when the player asks to
/// connect; every redirect goes through <see cref="TryFollow"/>, which refuses a target already visited (in
/// any spelling of the same host:port) and refuses more than <see cref="MaxHops"/> hops in total. The relay
/// case needs exactly one hop; the second is headroom for a relay that hands off to a sibling when full.</para>
/// </summary>
public sealed class RedirectTrail
{
    /// <summary>The most redirects followed for one connect.</summary>
    public const int MaxHops = 2;

    private readonly List<string> _visited = new();
    private readonly int _defaultPort;

    public RedirectTrail(int defaultPort = 26000) => _defaultPort = defaultPort;

    /// <summary>Redirects followed so far.</summary>
    public int Hops { get; private set; }

    /// <summary>Every address this connect has touched, normalized, in order.</summary>
    public IReadOnlyList<string> Visited => _visited;

    /// <summary>Redirect targets below this port are refused: no relay needs a system port, and a hostile server
    /// should not be able to point every visitor's client at someone's web or DNS service.</summary>
    public const int MinRedirectPort = 1024;

    /// <summary>The address the player chose is itself on this machine or its LAN, so a redirect to another local
    /// address (a LAN party's relay) is what the operator meant rather than an attack on the player's network.</summary>
    public bool OriginIsLocalScope
    {
        get
        {
            if (_visited.Count == 0) return false;
            Split(_visited[0], _defaultPort, out string host, out _);
            return IsLocalScope(host);
        }
    }

    /// <summary>
    /// Called for every connect the host starts (Shell's <c>ConnectToServer</c>): a connect the player asked for
    /// begins a fresh trail, one made to follow a redirect keeps the current one. That distinction is the whole
    /// loop guard, so it lives here, where it has tests, rather than as an <c>if</c> in Shell.
    /// </summary>
    public void BeginConnect(string address, bool followingRedirect)
    {
        if (!followingRedirect || _visited.Count == 0)
            Start(address);
    }

    /// <summary>
    /// The server just redirected the current connect to <paramref name="target"/> with <paramref name="serverReason"/>.
    /// Null = follow it (the target is recorded; connect there with <c>followingRedirect: true</c>). Otherwise the
    /// message for the connection-failed dialog: the server's reason and why the client stopped.
    /// </summary>
    public string? OnRedirect(string target, string serverReason)
    {
        if (TryFollow(target, out string refusal))
            return null;
        return string.IsNullOrWhiteSpace(serverReason) ? refusal : $"{serverReason} {refusal}";
    }

    /// <summary>
    /// What a connect sends in its handshake [T80]. A connect the player made uses their settings: the
    /// <c>password</c> cvar and <c>cl_connect_spectate</c>. A connect that follows a redirect always comes as a
    /// spectator with NO password: a redirect only ever sends someone off to watch, and the saved password
    /// belongs to the server the player chose, so a redirect target that asks for one (a hostile server
    /// harvesting proofs to crack offline) gets nothing.
    /// </summary>
    public static (string Password, JoinIntent Intent) JoinSettings(string passwordCvar, bool spectateCvar, bool followingRedirect) =>
        followingRedirect
            ? ("", JoinIntent.Spectate)
            : (passwordCvar ?? "", spectateCvar ? JoinIntent.Spectate : JoinIntent.Play);

    /// <summary>Begin a fresh trail at the address the player chose.</summary>
    public void Start(string address)
    {
        _visited.Clear();
        Hops = 0;
        _visited.Add(Normalize(address, _defaultPort));
    }

    /// <summary>
    /// Decide whether to follow a redirect to <paramref name="target"/>. On true the target is recorded and the
    /// caller connects to it; on false <paramref name="refusal"/> is a sentence for the connection-failed dialog.
    /// </summary>
    public bool TryFollow(string target, out string refusal)
    {
        string key = Normalize(target, _defaultPort);
        if (key.Length == 0)
        {
            refusal = "The server redirected to an empty address.";
            return false;
        }
        // A redirect is followed without asking, so it must not be a way for a server in the public browser to
        // aim its visitors at the player's own router or machine, or at some other service's well-known port.
        Split(target, _defaultPort, out string host, out int port);
        if (port < MinRedirectPort)
        {
            refusal = $"The server redirected to {target}, a system port this client will not follow a redirect to.";
            return false;
        }
        if (IsLocalScope(host) && !OriginIsLocalScope)
        {
            refusal = $"The server redirected to {target}, a local-network address, which this client only follows from a server on the local network.";
            return false;
        }
        if (_visited.Contains(key))
        {
            refusal = $"The server redirected back to {target}, which this connection already tried (a redirect loop). Ask its operator to check sv_relay_address.";
            return false;
        }
        if (Hops >= MaxHops)
        {
            refusal = $"Too many server redirects ({Hops}); stopped before {target}.";
            return false;
        }
        Hops++;
        _visited.Add(key);
        refusal = "";
        return true;
    }

    /// <summary>
    /// Canonical <c>host:port</c> for comparing addresses: trimmed, lowercased, default port filled in, IPv6
    /// brackets dropped, and <c>localhost</c> folded onto <c>127.0.0.1</c> (the two spellings a test setup
    /// uses for the same box). DNS is not consulted: two different names for one machine are not caught, which
    /// the hop cap covers.
    /// </summary>
    public static string Normalize(string address, int defaultPort)
    {
        Split(address, defaultPort, out string host, out int port);
        return host.Length == 0 ? "" : $"{host}:{port}";
    }

    /// <summary>The host (lowercased, brackets dropped, <c>localhost</c> folded onto <c>127.0.0.1</c>) and port of
    /// an address as <see cref="Normalize"/> reads it. An empty host means an empty address.</summary>
    public static void Split(string address, int defaultPort, out string host, out int port)
    {
        string a = (address ?? "").Trim().ToLowerInvariant();
        host = a;
        port = defaultPort;
        if (a.Length == 0) return;
        if (a.StartsWith('['))
        {
            int close = a.IndexOf(']');
            if (close > 0)
            {
                host = a[1..close];
                string rest = a[(close + 1)..];
                if (rest.StartsWith(':') && int.TryParse(rest[1..], out int p6) && p6 is > 0 and <= 65535)
                    port = p6;
            }
        }
        else
        {
            int colon = a.LastIndexOf(':');
            // One colon = host:port. More than one with no brackets = a bare IPv6 address, no port.
            if (colon > 0 && a.IndexOf(':') == colon
                && int.TryParse(a[(colon + 1)..], out int p) && p is > 0 and <= 65535)
            {
                host = a[..colon];
                port = p;
            }
        }
        if (host == "localhost") host = "127.0.0.1";
    }

    /// <summary>
    /// True for a host that names this machine or its own network rather than the internet: loopback, the RFC
    /// 1918 / carrier-grade NAT / link-local IPv4 ranges, "this network", IPv6 loopback, link-local and
    /// unique-local, and multicast/broadcast. Only literal addresses (and <c>localhost</c>) are recognised; DNS
    /// is not consulted, so a public name that resolves to a private address is not caught (see the spec's
    /// open risks).
    /// </summary>
    public static bool IsLocalScope(string host)
    {
        if (host is "127.0.0.1" or "localhost") return true;
        if (!System.Net.IPAddress.TryParse(host, out System.Net.IPAddress? ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6Multicast
                || ip.Equals(System.Net.IPAddress.IPv6Any);
        byte[] b = ip.GetAddressBytes();
        return b[0] == 0 || b[0] == 10 || b[0] == 127
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)  // 100.64.0.0/10 carrier-grade NAT
            || (b[0] == 169 && b[1] == 254)                 // link-local
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || b[0] >= 224;                                 // multicast, reserved, broadcast
    }
}
