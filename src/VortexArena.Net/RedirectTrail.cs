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
        string a = (address ?? "").Trim().ToLowerInvariant();
        if (a.Length == 0) return "";
        string host = a;
        int port = defaultPort;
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
        return $"{host}:{port}";
    }
}
