using System;
using System.Collections.Generic;

namespace VortexArena.Net.Transport;

/// <summary>
/// Multiplexes multiple <see cref="INetServerTransport"/> backends (for example native ENet + browser WebRTC)
/// behind a single <see cref="INetServerTransport"/> for one authoritative <c>ServerNet</c>.
///
/// <para>Guarantees required by ADR-0021 and the Phase 4 Vortex transport gate:</para>
/// <list type="bullet">
///   <item><b>Collision-free peer IDs:</b> every <c>(backend, rawPeerId)</c> maps bijectively to a unique
///         positive public peer ID never colliding with <see cref="NetTransportConstants.ServerPeerId"/>,
///         <see cref="NetTransportConstants.LocalLoopbackPeerId"/> (reserved strictly for the primary
///         in-process local client), any live peer on another backend, or a recently retired peer ID.</item>
///   <item><b>Common capacity:</b> enforces a single shared <see cref="MaxClients"/> limit across ENet and
///         WebRTC remote peers combined. Excess peers are disconnected immediately on connect before they
///         ever reach <c>ServerNet</c>.</item>
///   <item><b>Preserved native ENet fast path:</b> backends with zero connected peers are skipped on
///         <see cref="Broadcast"/> and <see cref="Flush"/>, and <see cref="Send"/> forwards
///         <see cref="ReadOnlySpan{T}"/> without intermediate copies.</item>
///   <item><b>Clean no-WebRTC mode:</b> constructing with a single ENet backend (or null optional WebRTC)
///         works identically with zero WebRTC overhead.</item>
/// </list>
/// </summary>
public sealed class CompositeServerTransport : INetServerTransport
{
    private readonly record struct BackendPeerKey(int BackendIndex, int RawPeerId);
    private readonly record struct PublicPeerEntry(int BackendIndex, int RawPeerId);

    private readonly INetServerTransport[] _backends;
    private readonly int[] _backendPeerCounts;
    private readonly List<int> _peers = new();
    private readonly Dictionary<BackendPeerKey, int> _rawToPublic = new();
    private readonly Dictionary<int, PublicPeerEntry> _publicToRaw = new();
    // Recently disconnected public peer IDs held back from immediate reuse so a stale staged packet in
    // ServerNet's outbox cannot accidentally land on a newly joined client.
    private readonly Queue<int> _retiredQueue = new();
    private readonly HashSet<int> _retiredSet = new();
    private const int RetiredHistoryLimit = 256;

    // Monotonic virtual peer ID counter for remapped or non-primary peers (starts high enough to stay
    // visibly distinct from small ENet test IDs while staying well below LocalLoopbackPeerId).
    private int _nextVirtualPeerId = 1_000_000;
    private int _remotePeerCount;
    private bool _disposed;

    public CompositeServerTransport(int maxClients, INetServerTransport primary, params INetServerTransport?[] additional)
    {
        if (primary is null)
            throw new ArgumentNullException(nameof(primary));
        MaxClients = Math.Max(1, maxClients);

        var list = new List<INetServerTransport>(1 + (additional?.Length ?? 0)) { primary };
        if (additional is not null)
        {
            for (int i = 0; i < additional.Length; i++)
            {
                if (additional[i] is { } extra)
                    list.Add(extra);
            }
        }

        _backends = list.ToArray();
        _backendPeerCounts = new int[_backends.Length];

        for (int i = 0; i < _backends.Length; i++)
        {
            int idx = i;
            INetServerTransport backend = _backends[idx];
            backend.PeerConnected += rawId => OnBackendPeerConnected(idx, rawId);
            backend.PeerDisconnected += rawId => OnBackendPeerDisconnected(idx, rawId);
            backend.PacketSpanReceived += (rawId, channel, data) => OnBackendPacketSpanReceived(idx, rawId, channel, data);
        }
    }

    public NetTransportKind Kind => _backends.Length == 1 ? _backends[0].Kind : NetTransportKind.Composite;

    public bool IsActive
    {
        get
        {
            if (_disposed) return false;
            for (int i = 0; i < _backends.Length; i++)
                if (_backends[i].IsActive)
                    return true;
            return false;
        }
    }

    public IReadOnlyList<int> Peers => _peers;
    public int MaxClients { get; }

    /// <summary>Number of child transport backends attached (1 when running ENet-only / no-WebRTC).</summary>
    public int BackendCount => _backends.Length;

    /// <summary>Connected peer count currently hosted on child backend <paramref name="backendIndex"/>.</summary>
    public int PeerCountOnBackend(int backendIndex)
        => (uint)backendIndex < (uint)_backendPeerCounts.Length ? _backendPeerCounts[backendIndex] : 0;

    /// <summary>Total capacity-rejected connections observed across all child backends.</summary>
    public int CapacityRejections { get; private set; }

    public event Action<int>? PeerConnected;
    public event Action<int>? PeerDisconnected;
    public event NetPacketSpanHandler? PacketSpanReceived;
    public event Action<int, int, byte[]>? PacketReceived;

    public void Poll()
    {
        if (_disposed) return;
        for (int i = 0; i < _backends.Length; i++)
            _backends[i].Poll();
    }

    public void Flush()
    {
        if (_disposed) return;
        for (int i = 0; i < _backends.Length; i++)
        {
            if (_backendPeerCounts[i] > 0)
                _backends[i].Flush();
        }
    }

    public void Send(int targetPeerId, ReadOnlySpan<byte> payload, bool reliable)
    {
        if (_disposed || payload.IsEmpty) return;
        if (targetPeerId == NetTransportConstants.TargetPeerBroadcast)
        {
            Broadcast(payload, reliable);
            return;
        }
        if (!_publicToRaw.TryGetValue(targetPeerId, out PublicPeerEntry entry))
            return;
        _backends[entry.BackendIndex].Send(entry.RawPeerId, payload, reliable);
    }

    public void Broadcast(ReadOnlySpan<byte> payload, bool reliable)
    {
        if (_disposed || payload.IsEmpty) return;
        for (int i = 0; i < _backends.Length; i++)
        {
            if (_backendPeerCounts[i] > 0)
                _backends[i].Broadcast(payload, reliable);
        }
    }

    public void Disconnect(int peerId, bool now = false)
    {
        if (_disposed) return;
        if (!_publicToRaw.TryGetValue(peerId, out PublicPeerEntry entry))
            return;
        _backends[entry.BackendIndex].Disconnect(entry.RawPeerId, now);
    }

    public string RemoteAddress(int peerId)
    {
        if (_disposed || !_publicToRaw.TryGetValue(peerId, out PublicPeerEntry entry))
            return string.Empty;
        return _backends[entry.BackendIndex].RemoteAddress(entry.RawPeerId);
    }

    public int RoundTripMs(int peerId)
    {
        if (_disposed || !_publicToRaw.TryGetValue(peerId, out PublicPeerEntry entry))
            return -1;
        return _backends[entry.BackendIndex].RoundTripMs(entry.RawPeerId);
    }

    public float PacketLoss(int peerId)
    {
        if (_disposed || !_publicToRaw.TryGetValue(peerId, out PublicPeerEntry entry))
            return 0f;
        return _backends[entry.BackendIndex].PacketLoss(entry.RawPeerId);
    }

    public INetClientTransport AttachLocalClient()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(CompositeServerTransport));
        return _backends[0].AttachLocalClient();
    }

    /// <summary>
    /// Diagnostic helper: resolves which child transport owns <paramref name="publicPeerId"/>, if live.
    /// </summary>
    public bool TryGetPeerBackend(int publicPeerId, out NetTransportKind kind, out int rawPeerId)
    {
        if (_publicToRaw.TryGetValue(publicPeerId, out PublicPeerEntry entry))
        {
            kind = _backends[entry.BackendIndex].Kind;
            rawPeerId = entry.RawPeerId;
            return true;
        }
        kind = default;
        rawPeerId = 0;
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < _backends.Length; i++)
            _backends[i].Dispose();
        _peers.Clear();
        _rawToPublic.Clear();
        _publicToRaw.Clear();
        Array.Clear(_backendPeerCounts);
        _remotePeerCount = 0;
    }

    private void OnBackendPeerConnected(int backendIndex, int rawPeerId)
    {
        if (_disposed) return;
        var key = new BackendPeerKey(backendIndex, rawPeerId);
        if (_rawToPublic.ContainsKey(key))
            return;

        bool isLocalLoopback = backendIndex == 0 && rawPeerId == NetTransportConstants.LocalLoopbackPeerId;

        // Shared capacity gate across all transports: local loopback is the listen host itself and is
        // counted alongside remote peers only if desired, while remote ENet + WebRTC share MaxClients.
        if (!isLocalLoopback && _remotePeerCount >= MaxClients)
        {
            CapacityRejections++;
            _backends[backendIndex].Disconnect(rawPeerId, now: true);
            return;
        }

        int publicId = AllocatePublicPeerId(backendIndex, rawPeerId, isLocalLoopback);
        _rawToPublic[key] = publicId;
        _publicToRaw[publicId] = new PublicPeerEntry(backendIndex, rawPeerId);
        _peers.Add(publicId);
        _backendPeerCounts[backendIndex]++;
        if (!isLocalLoopback)
            _remotePeerCount++;

        PeerConnected?.Invoke(publicId);
    }

    private void OnBackendPeerDisconnected(int backendIndex, int rawPeerId)
    {
        var key = new BackendPeerKey(backendIndex, rawPeerId);
        if (!_rawToPublic.Remove(key, out int publicId))
            return;

        _publicToRaw.Remove(publicId);
        _peers.Remove(publicId);
        if (_backendPeerCounts[backendIndex] > 0)
            _backendPeerCounts[backendIndex]--;

        bool isLocalLoopback = backendIndex == 0 && rawPeerId == NetTransportConstants.LocalLoopbackPeerId;
        if (!isLocalLoopback)
        {
            if (_remotePeerCount > 0)
                _remotePeerCount--;
            RetirePublicId(publicId);
        }

        PeerDisconnected?.Invoke(publicId);
    }

    private void OnBackendPacketSpanReceived(int backendIndex, int rawPeerId, int channel, ReadOnlySpan<byte> data)
    {
        if (_disposed || data.IsEmpty) return;
        var key = new BackendPeerKey(backendIndex, rawPeerId);
        if (!_rawToPublic.TryGetValue(key, out int publicId))
            return;
        PacketSpanReceived?.Invoke(publicId, channel, data);
        if (PacketReceived is { } arrayHandler)
            arrayHandler(publicId, channel, data.ToArray());
    }

    private int AllocatePublicPeerId(int backendIndex, int rawPeerId, bool isLocalLoopback)
    {
        if (isLocalLoopback)
            return NetTransportConstants.LocalLoopbackPeerId;

        // Primary backend (ENet) keeps its raw peer ID verbatim whenever valid and free, preserving native
        // log/diagnostic familiarity with zero remapping in the common ENet-only case.
        if (backendIndex == 0 && IsValidAvailableRemoteId(rawPeerId))
            return rawPeerId;

        // Secondary backends (WebRTC) or colliding/reserved raw IDs receive a monotonic virtual ID.
        while (true)
        {
            int candidate = _nextVirtualPeerId++;
            if (_nextVirtualPeerId >= NetTransportConstants.LocalLoopbackPeerId - 1 || _nextVirtualPeerId < 1_000_000)
                _nextVirtualPeerId = 1_000_000;
            if (IsValidAvailableRemoteId(candidate))
                return candidate;
        }
    }

    private bool IsValidAvailableRemoteId(int id)
        => id > NetTransportConstants.ServerPeerId
           && id != NetTransportConstants.LocalLoopbackPeerId
           && !_publicToRaw.ContainsKey(id)
           && !_retiredSet.Contains(id);

    private void RetirePublicId(int publicId)
    {
        if (!_retiredSet.Add(publicId))
            return;
        _retiredQueue.Enqueue(publicId);
        while (_retiredQueue.Count > RetiredHistoryLimit)
        {
            int oldest = _retiredQueue.Dequeue();
            _retiredSet.Remove(oldest);
        }
    }
}
