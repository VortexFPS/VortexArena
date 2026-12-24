using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Net.Transport;

namespace VortexArena.Game.Net;

/// <summary>
/// Godot <see cref="WebRtcDataChannel"/> adapter implementing <see cref="IWebRtcDataChannel"/>.
/// Always configures binary framing (<see cref="WebRtcDataChannel.WriteModeEnum.Binary"/>) so
/// Vortex protocol packets cross WebRTC unmodified.
/// </summary>
internal sealed class GodotWebRtcDataChannel : IWebRtcDataChannel
{
    private readonly WebRtcDataChannel _channel;
    private bool _disposed;

    public GodotWebRtcDataChannel(WebRtcDataChannel channel, WebRtcDataChannelOptions options)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _channel.WriteMode = WebRtcDataChannel.WriteModeEnum.Binary;
        Label = options.Label;
        Id = options.Id;
        IsOrdered = options.Ordered;
        MaxRetransmits = options.MaxRetransmits;
    }

    public string Label { get; }
    public int Id { get; }
    public bool IsOrdered { get; }
    public int? MaxRetransmits { get; }

    public WebRtcChannelState ReadyState => _disposed
        ? WebRtcChannelState.Closed
        : _channel.GetReadyState() switch
        {
            WebRtcDataChannel.ChannelState.Connecting => WebRtcChannelState.Connecting,
            WebRtcDataChannel.ChannelState.Open => WebRtcChannelState.Open,
            WebRtcDataChannel.ChannelState.Closing => WebRtcChannelState.Closing,
            _ => WebRtcChannelState.Closed,
        };

    public int AvailablePacketCount => _disposed ? 0 : _channel.GetAvailablePacketCount();

    public void Poll()
    {
        if (_disposed) return;
        _channel.Poll();
    }

    public bool TryGetPacket(out byte[] packet)
    {
        if (_disposed || _channel.GetAvailablePacketCount() <= 0)
        {
            packet = Array.Empty<byte>();
            return false;
        }
        packet = _channel.GetPacket();
        return packet is { Length: > 0 };
    }

    public bool Send(ReadOnlySpan<byte> payload)
    {
        if (_disposed || payload.IsEmpty)
            return false;
        return _channel.PutPacket(payload) == Error.Ok;
    }

    public void Close()
    {
        if (_disposed) return;
        _channel.Close();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _channel.Close();
        _channel.Dispose();
    }
}

/// <summary>
/// Godot <see cref="WebRtcPeerConnection"/> adapter implementing <see cref="IWebRtcPeerSession"/>.
/// On browser-wasm, Godot binds directly to the browser's native <c>RTCPeerConnection</c>; on desktop
/// dedicated/listen servers, Godot delegates to the optional <c>webrtc-native</c> GDExtension.
/// </summary>
internal sealed class GodotWebRtcPeerSession : IWebRtcPeerSession
{
    private readonly WebRtcPeerConnection _peer;
    private bool _disposed;

    public GodotWebRtcPeerSession(WebRtcPeerConnection peer, string remoteAddress)
    {
        _peer = peer ?? throw new ArgumentNullException(nameof(peer));
        RemoteAddress = remoteAddress;
        _peer.SessionDescriptionCreated += OnSessionDescriptionCreated;
        _peer.IceCandidateCreated += OnIceCandidateCreated;
    }

    public string RemoteAddress { get; }

    // Godot's WebRtcPeerConnection does not expose ICE candidate-pair RTT/loss directly yet;
    // ServerNet/ClientNet fall back cleanly to echoed snapshot timestamps when RoundTripMs == -1.
    public int RoundTripMs => -1;
    public float PacketLoss => 0f;

    public WebRtcConnectionState ConnectionState => _disposed
        ? WebRtcConnectionState.Closed
        : _peer.GetConnectionState() switch
        {
            WebRtcPeerConnection.ConnectionState.New => WebRtcConnectionState.New,
            WebRtcPeerConnection.ConnectionState.Connecting => WebRtcConnectionState.Connecting,
            WebRtcPeerConnection.ConnectionState.Connected => WebRtcConnectionState.Connected,
            WebRtcPeerConnection.ConnectionState.Disconnected => WebRtcConnectionState.Disconnected,
            WebRtcPeerConnection.ConnectionState.Failed => WebRtcConnectionState.Failed,
            _ => WebRtcConnectionState.Closed,
        };

    public event Action<string, string>? SessionDescriptionCreated;
    public event Action<WebRtcIceCandidateMessage>? IceCandidateCreated;

    public bool Initialize(IReadOnlyList<IceServerConfig> iceServers, out string? error)
    {
        error = null;
        if (_disposed)
        {
            error = "WebRTC peer session is disposed.";
            return false;
        }
        try
        {
            var config = BuildGodotIceConfig(iceServers);
            Error err = _peer.Initialize(config);
            if (err != Error.Ok)
            {
                error = $"Godot WebRtcPeerConnection.Initialize failed: {err}";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"Godot WebRtcPeerConnection.Initialize threw: {ex.Message}";
            return false;
        }
    }

    public IWebRtcDataChannel CreateDataChannel(WebRtcDataChannelOptions options)
    {
        var opts = new Godot.Collections.Dictionary
        {
            ["negotiated"] = options.Negotiated,
            ["id"] = options.Id,
            ["ordered"] = options.Ordered,
        };
        if (options.MaxRetransmits.HasValue)
            opts["maxRetransmits"] = options.MaxRetransmits.Value;

        WebRtcDataChannel? dc = _peer.CreateDataChannel(options.Label, opts);
        if (dc is null)
            throw new InvalidOperationException($"WebRtcPeerConnection.CreateDataChannel('{options.Label}') returned null.");
        return new GodotWebRtcDataChannel(dc, options);
    }

    public bool CreateOffer()
        => !_disposed && _peer.CreateOffer() == Error.Ok;

    public bool SetRemoteDescription(string sdpType, string sdp)
        => !_disposed && _peer.SetRemoteDescription(sdpType, sdp) == Error.Ok;

    public bool AddIceCandidate(WebRtcIceCandidateMessage candidate)
        => !_disposed && _peer.AddIceCandidate(candidate.Media, candidate.Index, candidate.Candidate) == Error.Ok;

    public void Poll()
    {
        if (_disposed) return;
        _peer.Poll();
    }

    public void Close()
    {
        if (_disposed) return;
        _peer.Close();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _peer.SessionDescriptionCreated -= OnSessionDescriptionCreated;
        _peer.IceCandidateCreated -= OnIceCandidateCreated;
        _peer.Close();
        _peer.Dispose();
    }

    private void OnSessionDescriptionCreated(string type, string sdp)
    {
        if (_disposed) return;
        // Godot requires SetLocalDescription before sending the SDP over signaling.
        _peer.SetLocalDescription(type, sdp);
        SessionDescriptionCreated?.Invoke(type, sdp);
    }

    private void OnIceCandidateCreated(string media, long index, string name)
    {
        if (_disposed) return;
        IceCandidateCreated?.Invoke(new WebRtcIceCandidateMessage(media, (int)index, name));
    }

    private static Godot.Collections.Dictionary BuildGodotIceConfig(IReadOnlyList<IceServerConfig> iceServers)
    {
        var servers = new Godot.Collections.Array();
        if (iceServers is not null)
        {
            for (int i = 0; i < iceServers.Count; i++)
            {
                IceServerConfig s = iceServers[i];
                var urls = new Godot.Collections.Array();
                for (int u = 0; u < s.Urls.Length; u++)
                    urls.Add(s.Urls[u]);
                var entry = new Godot.Collections.Dictionary { ["urls"] = urls };
                if (!string.IsNullOrEmpty(s.Username))
                    entry["username"] = s.Username;
                if (!string.IsNullOrEmpty(s.Credential))
                    entry["credential"] = s.Credential;
                servers.Add(entry);
            }
        }
        return new Godot.Collections.Dictionary { ["iceServers"] = servers };
    }
}

/// <summary>
/// Godot <see cref="IWebRtcPeerSessionFactory"/> with safe capability probing.
/// On desktop hosts without the <c>webrtc-native</c> GDExtension, <see cref="ProbeAvailability"/>
/// returns <see cref="WebRtcAvailability.Unavailable"/> cleanly instead of failing ENet startup.
/// </summary>
public sealed class GodotWebRtcPeerSessionFactory : IWebRtcPeerSessionFactory
{
    public static readonly GodotWebRtcPeerSessionFactory Shared = new();

    public WebRtcAvailability ProbeAvailability()
    {
        try
        {
            using var probe = new WebRtcPeerConnection();
            Error err = probe.Initialize(new Godot.Collections.Dictionary());
            if (err != Error.Ok)
            {
                return WebRtcAvailability.Unavailable(
                    $"Godot WebRtcPeerConnection is unavailable on this runtime ({err}; desktop hosts require the webrtc-native GDExtension).");
            }
            probe.Close();
            return WebRtcAvailability.Available;
        }
        catch (Exception ex)
        {
            return WebRtcAvailability.Unavailable($"Godot WebRtcPeerConnection probe failed: {ex.Message}");
        }
    }

    public IWebRtcPeerSession? CreateSession(string remoteAddress = "")
    {
        try
        {
            return new GodotWebRtcPeerSession(new WebRtcPeerConnection(), remoteAddress);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[GodotWebRtc] Failed to create WebRtcPeerConnection: {ex.Message}");
            return null;
        }
    }
}
