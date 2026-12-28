using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace VortexArena.Net;

/// <summary>
/// The UDP socket layer for the connectionless master-server / server-info protocol — the C# successor to DP's
/// out-of-band <c>netconn.c</c> path (server heartbeats to dpmaster, the in-game server browser's
/// <c>getservers</c> query, and per-server <c>getinfo</c>/<c>infoResponse</c>). It wraps a single
/// <see cref="UdpClient"/> and uses the tested byte codec in <see cref="MasterServerProtocol"/>; the parsing is
/// pure, so this layer is just send + non-blocking receive + dispatch.
///
/// Drive the dedicated server's heartbeats and getinfo responses by calling <see cref="Poll"/> each frame.
/// For browser ping measurements use <see cref="ServerBrowserLink"/>, which timestamps arrivals between frames.
/// </summary>
public sealed class MasterServerLink : IDisposable
{
    private readonly UdpClient _udp;

    /// <summary>The wildcard of this link's family — Receive needs a sender placeholder of the socket's own family.</summary>
    private readonly IPAddress _any;

    /// <summary>The local UDP endpoint actually bound (port is ephemeral when 0 was requested).</summary>
    public IPEndPoint LocalEndPoint => (IPEndPoint)_udp.Client.LocalEndPoint!;

    /// <summary>The address family this link sends and receives on (IPv4 unless asked otherwise).</summary>
    public AddressFamily Family { get; }

    /// <param name="localPort">Port to bind; 0 = ephemeral.</param>
    /// <param name="family">IPv4 (the default, and what every server-side caller uses) or IPv6 — the client
    /// browser opens a second, IPv6 link for the masters that publish only an IPv6 address.</param>
    public MasterServerLink(int localPort = 0, AddressFamily family = AddressFamily.InterNetwork)
    {
        Family = family;
        _any = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        _udp = new UdpClient(new IPEndPoint(_any, localPort));
        _udp.Client.Blocking = false;
    }

    // ---- events (raised from Poll) ----

    /// <summary>
    /// How many datagrams one <see cref="Poll"/> will drain. BUDGETED: an unauthenticated UDP flood (rcon
    /// getchallenge spam, master noise) would otherwise pin the calling thread inside the drain and stop the
    /// sim from ticking at all. Anything left over is read next frame — the socket buffer is the queue.
    /// </summary>
    public int MaxPacketsPerPoll { get; set; } = 64;

    /// <summary>A master replied with a server list (client browser). The list is (ip, port) game servers.</summary>
    public event Action<IReadOnlyList<(IPAddress ip, int port)>>? ServerListReceived;

    /// <summary>A game server replied to our getinfo with its infostring (server browser detail row).</summary>
    public event Action<IPEndPoint, IReadOnlyDictionary<string, string>>? InfoReceived;

    /// <summary>A client asked this (server) for its info — answer with <see cref="SendInfoResponse"/>.</summary>
    public event Action<IPEndPoint, string>? GetInfoRequested;

    /// <summary>DS-6: a connectionless <c>rcon</c>/<c>srcon</c>/<c>getchallenge</c> packet arrived. Arg is the RAW
    /// OOB body (header already stripped) — passed as bytes, not a string, because a secure srcon packet embeds a
    /// raw 16-byte HMAC that ASCII-decoding would corrupt. The server hands it to <see cref="RconProtocol"/> and
    /// replies via <see cref="SendRaw"/>. Null handler = rcon disabled (the packet is ignored).</summary>
    public event Action<IPEndPoint, byte[]>? RconReceived;

    // =====================================================================================
    //  Send (server + client)
    // =====================================================================================

    /// <summary>Server → master: a keepalive heartbeat so the master keeps us in its list (call every ~3 min).</summary>
    public void SendHeartbeat(IPEndPoint master)
    {
        byte[] p = MasterServerProtocol.EncodeHeartbeat();
        _udp.Send(p, p.Length, master);
    }

    /// <summary>Client → master: request the server list for <paramref name="game"/>/<paramref name="protocol"/>.</summary>
    public void RequestServers(IPEndPoint master, string game, int protocol)
    {
        byte[] p = MasterServerProtocol.EncodeGetServers(game, protocol);
        _udp.Send(p, p.Length, master);
    }

    /// <summary>Client → server: ask a game server for its info (browser detail / ping). The challenge echoes back.</summary>
    public void RequestInfo(IPEndPoint server, string challenge)
    {
        byte[] p = MasterServerProtocol.EncodeGetInfo(challenge);
        _udp.Send(p, p.Length, server);
    }

    /// <summary>Server → client: answer a getinfo with our infostring (hostname, map, players, …).</summary>
    public void SendInfoResponse(IPEndPoint to, IReadOnlyDictionary<string, string> info)
    {
        byte[] p = MasterServerProtocol.EncodeInfoResponse(info);
        _udp.Send(p, p.Length, to);
    }

    /// <summary>Longest <c>getinfo</c> challenge echoed back. Conductor sends 22 characters and Xonotic's
    /// browser under 40; anything near this is not a challenge anyone needs answered.</summary>
    public const int MaxEchoedChallengeLength = 128;

    /// <summary>
    /// Server → client: answer a <c>getinfo &lt;challenge&gt;</c>, echoing the token as the last infostring key,
    /// as DP does (<c>\challenge\…</c>, SvConnectionless.Status). The asker matches its reply on it, and the
    /// Conductor master will not list a server whose reply lacks it (announce-v1 §4). A bare <c>getinfo</c>
    /// gets no <c>challenge</c> key. A challenge over <see cref="MaxEchoedChallengeLength"/> gets no reply at
    /// all, the same rule the legacy server applies: echoing it would make this socket an amplifier for
    /// whatever source address the probe claimed.
    /// </summary>
    public void SendInfoResponse(IPEndPoint to, IReadOnlyDictionary<string, string> info, string? challenge)
    {
        if (string.IsNullOrEmpty(challenge))
        {
            SendInfoResponse(to, info);
            return;
        }
        if (challenge.Length > MaxEchoedChallengeLength)
            return;
        // Reject infostring delimiter or control characters in the probe token: echoing them would
        // corrupt the reply framing or let an untrusted probe inject extra infostring fields.
        foreach (char ch in challenge)
        {
            if (ch == '\\' || ch < 0x20 || ch == 0x7F)
                return;
        }

        // Last, and never shadowed by a key the server wrote: the parser takes the first occurrence.
        var withChallenge = new Dictionary<string, string>(info.Count + 1, StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in info)
        {
            if (kv.Key != "challenge")
                withChallenge[kv.Key] = kv.Value;
        }
        withChallenge["challenge"] = challenge;
        SendInfoResponse(to, withChallenge);
    }

    /// <summary>Send a pre-built datagram verbatim (e.g. a master forwarding a canned getserversResponse).</summary>
    public void SendRaw(byte[] datagram, IPEndPoint to) => _udp.Send(datagram, datagram.Length, to);

    // =====================================================================================
    //  Receive + dispatch
    // =====================================================================================

    /// <summary>Drain pending datagrams (non-blocking) and raise the matching event for each recognised message.</summary>
    public void Poll()
    {
        // A host tearing down mid-frame (map change) can still reach Poll once after Dispose: UdpClient then
        // throws a NullReferenceException from Available (its socket is gone), not an ObjectDisposedException.
        if (_disposed)
            return;
        for (int i = 0; i < MaxPacketsPerPoll; i++)
        {
            byte[] data;
            IPEndPoint from;
            try
            {
                if (_udp.Available <= 0)
                    return;
                var ep = new IPEndPoint(_any, 0);
                data = _udp.Receive(ref ep);
                from = ep;
            }
            catch (SocketException)
            {
                return; // would-block / transient — done for this frame
            }
            catch (ObjectDisposedException)
            {
                return; // closed under us
            }

            // Dispatch runs handler code (rcon auth + command execution + the reply send). A throw here used
            // to escape Poll → PumpMasterServer → _Process and take the whole frame loop down; one bad packet
            // or an oversized reply must never do that.
            try { Dispatch(data, from); }
            catch (Exception ex) { VortexArena.Common.Diagnostics.Log.Warn($"[master] dropped packet: {ex.Message}"); }
        }
    }

    private void Dispatch(byte[] data, IPEndPoint from)
    {
        if (!MasterServerProtocol.TryStripOob(data, out ReadOnlySpan<byte> body))
            return;
        string text = System.Text.Encoding.ASCII.GetString(body);

        if (text.StartsWith("getserversResponse", StringComparison.Ordinal))
        {
            ServerListReceived?.Invoke(MasterServerProtocol.ParseGetServersResponse(data));
        }
        else if (text.StartsWith("infoResponse", StringComparison.Ordinal))
        {
            InfoReceived?.Invoke(from, MasterServerProtocol.ParseInfoResponse(data));
        }
        // DS-6: rcon / srcon / getchallenge — the server-console-over-UDP verbs. Detected on the ASCII PREFIX
        // (intact even in a binary srcon packet) but forwarded as RAW bytes so the embedded 16-byte HMAC survives.
        // "getchallenge" is checked before "getinfo" (both start with "get") so a challenge request isn't mistaken
        // for an info probe.
        else if (text.StartsWith("getchallenge", StringComparison.Ordinal)
              || text.StartsWith("srcon ", StringComparison.Ordinal)
              || text.StartsWith("rcon ", StringComparison.Ordinal))
        {
            RconReceived?.Invoke(from, body.ToArray());
        }
        else if (TryParseGetInfoCommand(body, out string challenge))
        {
            GetInfoRequested?.Invoke(from, challenge);
        }
    }

    /// <summary>
    /// Parse an OOB <c>getinfo</c> or <c>getinfo &lt;challenge&gt;</c> command from raw body bytes before
    /// any lossy decoding or whitespace trimming. Allows at most one trailing protocol newline (<c>\n</c> or
    /// <c>\r\n</c>) and rejects malformed command prefixes or control/non-ASCII/delimiter challenge bytes.
    /// </summary>
    public static bool TryParseGetInfoCommand(ReadOnlySpan<byte> body, out string challenge)
    {
        challenge = "";
        // Strip at most one trailing protocol line terminator (LF or CRLF).
        if (body.Length > 0 && body[^1] == (byte)'\n')
        {
            body = body[..^1];
            if (body.Length > 0 && body[^1] == (byte)'\r')
                body = body[..^1];
        }

        ReadOnlySpan<byte> prefix = "getinfo"u8;
        if (!body.StartsWith(prefix))
            return false;

        if (body.Length == prefix.Length)
            return true;

        if (body[prefix.Length] != (byte)' ')
            return false;

        ReadOnlySpan<byte> token = body[(prefix.Length + 1)..];
        if (token.Length > MaxEchoedChallengeLength)
            return false;
        foreach (byte b in token)
        {
            if (b < 0x20 || b >= 0x7F || b == (byte)'\\')
                return false;
        }
        challenge = System.Text.Encoding.ASCII.GetString(token);
        return true;
    }

    /// <summary>DS-6: send a pre-built connectionless packet (rcon reply / challenge reply) to <paramref name="to"/>.
    /// The bytes already include the OOB header (<see cref="RconProtocol"/> builds them).</summary>
    public void SendRaw(IPEndPoint to, byte[] packet) => _udp.Send(packet, packet.Length, to);

    /// <summary>Set by <see cref="Dispose"/>; <see cref="Poll"/> becomes a no-op afterwards.</summary>
    private bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        _udp.Dispose();
    }
}
