using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace VortexArena.Net;

/// <summary>
/// One browser refresh on one address family. Timestamp replies as they arrive, even while the menu
/// is resolving masters, sending other probes or between frames. Only Poll touches the browser model.
/// A fresh socket isolates refreshes even for older servers that omit the challenge from their reply.
/// </summary>
public sealed class ServerBrowserLink : IDisposable
{
    private readonly UdpClient _udp;
    private readonly Thread _receiver;
    private volatile bool _disposed;
    private readonly Channel<(IPEndPoint From, byte[] Data, long At)> _arrivals =
        Channel.CreateBounded<(IPEndPoint, byte[], long)>(4096);
    private readonly HashSet<IPEndPoint> _masters = new();
    private readonly Dictionary<IPEndPoint, long> _sent = new();
    private readonly HashSet<IPEndPoint> _answered = new();
    private readonly string _challenge = Guid.NewGuid().ToString("N")[..12];

    public event Action<IReadOnlyList<(IPAddress ip, int port)>>? ServerListReceived;
    public event Action<IPEndPoint, IReadOnlyDictionary<string, string>, int>? InfoReceived;

    public ServerBrowserLink(AddressFamily family = AddressFamily.InterNetwork)
    {
        _udp = new UdpClient(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        _udp.Client.ReceiveTimeout = 200;
        _receiver = new Thread(ReceiveLoop) { IsBackground = true, Name = "ServerBrowser" };
        _receiver.Start();
    }

    private void ReceiveLoop()
    {
        while (!_disposed)
        {
            try
            {
                // Poll with a short timeout rather than blocking indefinitely in recvfrom: on macOS,
                // disposing a socket while another thread is blocked in UdpClient.Receive can deadlock
                // teardown instead of waking the receiver.
                if (!_udp.Client.Poll(25_000, SelectMode.SelectRead)) continue;
                if (_disposed) return;

                IPEndPoint? from = null;
                byte[] packet = _udp.Receive(ref from);
                long at = Stopwatch.GetTimestamp();
                if (packet.Length <= 16384)
                    _arrivals.Writer.TryWrite((from, packet, at));
            }
            catch (SocketException) { } // e.g. ICMP port unreachable, receive timeout, or EINTR
            catch (ObjectDisposedException) { return; }
            // Dispose waits only 500 ms for this thread, so while replies are still streaming in it can close the
            // socket mid-iteration. UdpClient.Dispose nulls its socket, so Client.Poll or Receive then throws
            // NullReferenceException, and an exception escaping this background thread would end the process.
            catch (Exception) when (_disposed) { return; }
        }
    }

    public void RequestServers(IPEndPoint master, string game, int protocol)
    {
        _udp.Send(MasterServerProtocol.EncodeGetServers(game, protocol), master);
        _masters.Add(master);
    }

    /// <summary>Several masters can list the same endpoint. Never restart its timer or send twice.</summary>
    public bool Probe(IPEndPoint server)
    {
        if (_sent.ContainsKey(server)) return false;
        if (server.Address.Equals(IPAddress.Broadcast)) _udp.EnableBroadcast = true;
        byte[] packet = MasterServerProtocol.EncodeGetInfo(_challenge);
        long sent = Stopwatch.GetTimestamp();
        _udp.Send(packet, server);
        _sent.Add(server, sent);
        return true;
    }

    /// <summary>True once a datagram has been timestamped and queued for Poll.</summary>
    public bool HasPendingReplies => _arrivals.Reader.TryPeek(out _);

    public void Poll()
    {
        for (int i = 0; i < 512 && _arrivals.Reader.TryRead(out var reply); i++)
        {
            var (from, data, at) = reply;
            if (!MasterServerProtocol.TryStripOob(data, out var body)) continue;
            if (body.StartsWith("getserversResponse"u8))
            {
                if (_masters.Contains(from))
                    ServerListReceived?.Invoke(MasterServerProtocol.ParseGetServersResponse(data));
                continue;
            }

            // Broadcast replies come from individual hosts on the probed discovery port.
            if (!_sent.TryGetValue(from, out long sent)
                && !_sent.TryGetValue(new IPEndPoint(IPAddress.Broadcast, from.Port), out sent)) continue;
            if (at < sent || _answered.Contains(from)) continue;
            var info = MasterServerProtocol.ParseInfoResponse(data);
            if (info.Count == 0 || (info.TryGetValue("challenge", out string? echo) && echo != _challenge)) continue;

            _answered.Add(from);
            double ms = Stopwatch.GetElapsedTime(sent, at).TotalMilliseconds;
            InfoReceived?.Invoke(from, info, (int)Math.Clamp(Math.Round(ms), 1, int.MaxValue));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Let the receiver exit Poll/Receive before closing the socket so macOS teardown cannot deadlock.
        _receiver.Join(500);
        _udp.Dispose();
    }
}
