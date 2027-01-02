using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace VortexArena.Net.Transport;

/// <summary>
/// Canonical WebRTC data-channel configuration for Vortex Arena (ADR-0021):
/// <list type="bullet">
///   <item>Channel 0 (<c>vortex-reliable</c>): negotiated, ordered, reliable — handshake, spawns/removes,
///         notifications, scores, console commands, mod frames.</item>
///   <item>Channel 1 (<c>vortex-unreliable</c>): negotiated, unordered, <c>maxRetransmits = 0</c> — per-tick
///         snapshots, client input frames, fire-and-forget effects and positional sounds.</item>
/// </list>
/// </summary>
public static class WebRtcChannelSpec
{
    public const string ReliableLabel = "vortex-reliable";
    public const int ReliableChannelId = NetTransportConstants.ReliableChannel;

    public const string UnreliableLabel = "vortex-unreliable";
    public const int UnreliableChannelId = NetTransportConstants.UnreliableChannel;
    public const int UnreliableMaxRetransmits = 0;

    public static readonly WebRtcDataChannelOptions ReliableOptions = new(
        Label: ReliableLabel,
        Id: ReliableChannelId,
        Negotiated: true,
        Ordered: true,
        MaxRetransmits: null);

    public static readonly WebRtcDataChannelOptions UnreliableOptions = new(
        Label: UnreliableLabel,
        Id: UnreliableChannelId,
        Negotiated: true,
        Ordered: false,
        MaxRetransmits: UnreliableMaxRetransmits);
}

public readonly record struct WebRtcDataChannelOptions(
    string Label,
    int Id,
    bool Negotiated,
    bool Ordered,
    int? MaxRetransmits);

/// <summary>STUN/TURN server descriptor passed to WebRTC peer connection initialization.</summary>
public sealed record IceServerConfig(
    [property: JsonPropertyName("urls")] string[] Urls,
    [property: JsonPropertyName("username")] string? Username = null,
    [property: JsonPropertyName("credential")] string? Credential = null);

/// <summary>Configuration for establishing a Vortex WebRTC client or server transport.</summary>
public sealed record WebRtcTransportConfig(
    Uri SignalingEndpoint,
    IReadOnlyList<IceServerConfig> IceServers,
    int ConnectTimeoutMs = 15_000,
    int IcePollIntervalMs = 200,
    int MaxUnreliablePayloadBytes = NetTransportConstants.MaxUnreliablePayload)
{
    /// <summary>
    /// Validates that <paramref name="endpoint"/> uses HTTPS (required by ADR-0021 for signaling and browser
    /// master queries), permitting plain HTTP only for explicit loopback addresses (<c>localhost</c>,
    /// <c>127.0.0.1</c>, <c>::1</c>) during local/WSL development.
    /// </summary>
    public static bool IsAllowedSignalingUri(Uri? endpoint, bool allowLoopbackHttp = true)
    {
        if (endpoint is null || !endpoint.IsAbsoluteUri)
            return false;
        if (string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!allowLoopbackHttp || !string.Equals(endpoint.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return false;
        return endpoint.IsLoopback;
    }
}

/// <summary>Single ICE candidate exchanged over HTTPS signaling.</summary>
public sealed record WebRtcIceCandidateMessage(
    [property: JsonPropertyName("media")] string Media,
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("candidate")] string Candidate);

/// <summary>Client → Server HTTPS offer request creating a pending WebRTC peer session.</summary>
public sealed record WebRtcOfferRequest(
    [property: JsonPropertyName("sdpType")] string SdpType,
    [property: JsonPropertyName("sdp")] string Sdp,
    [property: JsonPropertyName("protocolVersion")] uint ProtocolVersion,
    [property: JsonPropertyName("iceCandidates")] WebRtcIceCandidateMessage[]? IceCandidates = null);

/// <summary>Server → Client HTTPS answer response binding a signaling session ID and SDP answer.</summary>
public sealed record WebRtcAnswerResponse(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("sdpType")] string SdpType,
    [property: JsonPropertyName("sdp")] string Sdp,
    [property: JsonPropertyName("iceCandidates")] WebRtcIceCandidateMessage[]? IceCandidates = null,
    [property: JsonPropertyName("iceServers")] IceServerConfig[]? IceServers = null,
    [property: JsonPropertyName("error")] string? Error = null);

/// <summary>Incremental ICE candidate trickle request/response for an established signaling session.</summary>
public sealed record WebRtcIceExchangeRequest(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("candidates")] WebRtcIceCandidateMessage[] Candidates);

public sealed record WebRtcIcePollResponse(
    [property: JsonPropertyName("candidates")] WebRtcIceCandidateMessage[] Candidates,
    [property: JsonPropertyName("closed")] bool Closed = false);

/// <summary>
/// HTTPS browser master-list entry returned by the Vortex master/signaling directory.
/// Desktop clients continue using UDP <see cref="MasterServerLink"/> / <see cref="ServerBrowserLink"/>
/// unchanged; browser clients query the HTTPS mirror and use <see cref="WebRtcSignalingUrl"/> to join.
/// </summary>
public sealed record BrowserServerEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("address")] string Address,
    [property: JsonPropertyName("map")] string Map,
    [property: JsonPropertyName("gametype")] string Gametype,
    [property: JsonPropertyName("players")] int Players,
    [property: JsonPropertyName("maxPlayers")] int MaxPlayers,
    [property: JsonPropertyName("webRtcSignalingUrl")] string? WebRtcSignalingUrl = null,
    [property: JsonPropertyName("protocolVersion")] uint ProtocolVersion = 0);

public sealed record BrowserMasterQueryResponse(
    [property: JsonPropertyName("servers")] BrowserServerEntry[] Servers);

/// <summary>
/// Source-generated, trim-safe JSON serialization context for <c>browser-wasm</c> Release builds where
/// reflection-based <see cref="JsonSerializer"/> is disabled (<c>JsonSerializerIsReflectionDisabled</c>).
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IceServerConfig))]
[JsonSerializable(typeof(WebRtcIceCandidateMessage))]
[JsonSerializable(typeof(WebRtcOfferRequest))]
[JsonSerializable(typeof(WebRtcAnswerResponse))]
[JsonSerializable(typeof(WebRtcIceExchangeRequest))]
[JsonSerializable(typeof(WebRtcIcePollResponse))]
[JsonSerializable(typeof(BrowserServerEntry))]
[JsonSerializable(typeof(BrowserMasterQueryResponse))]
public sealed partial class WebRtcSignalingJsonContext : JsonSerializerContext;

/// <summary>Abstraction for HTTPS SDP/ICE signaling between a browser/WebRTC client and a Vortex server.</summary>
public interface IWebRtcSignalingClient : IDisposable
{
    Task<WebRtcAnswerResponse> SendOfferAsync(WebRtcOfferRequest offer, CancellationToken cancellationToken = default);
    Task<WebRtcIcePollResponse> ExchangeIceCandidatesAsync(
        string sessionId,
        IReadOnlyList<WebRtcIceCandidateMessage> localCandidates,
        CancellationToken cancellationToken = default);
    Task CloseSessionAsync(string sessionId, CancellationToken cancellationToken = default);
}

/// <summary>
/// HTTPS signaling client implementing <see cref="IWebRtcSignalingClient"/> over <see cref="HttpClient"/>
/// using source-generated JSON (compatible with <c>browser-wasm</c> trimming/AOT).
/// Enforces HTTPS for all non-loopback endpoints per ADR-0021.
/// </summary>
public sealed class HttpWebRtcSignalingClient : IWebRtcSignalingClient
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _baseEndpoint;

    public HttpWebRtcSignalingClient(Uri baseEndpoint, HttpClient? httpClient = null, bool allowLoopbackHttp = true)
    {
        if (!WebRtcTransportConfig.IsAllowedSignalingUri(baseEndpoint, allowLoopbackHttp))
            throw new ArgumentException($"Signaling endpoint must use HTTPS (or loopback HTTP for local testing): '{baseEndpoint}'", nameof(baseEndpoint));

        string normalized = baseEndpoint.AbsoluteUri.EndsWith('/') ? baseEndpoint.AbsoluteUri : baseEndpoint.AbsoluteUri + "/";
        _baseEndpoint = new Uri(normalized, UriKind.Absolute);
        _http = httpClient ?? new HttpClient();
        _ownsHttp = httpClient is null;
    }

    public async Task<WebRtcAnswerResponse> SendOfferAsync(WebRtcOfferRequest offer, CancellationToken cancellationToken = default)
    {
        Uri uri = new(_baseEndpoint, "offer");
        using HttpResponseMessage response = await _http
            .PostAsJsonAsync(uri, offer, WebRtcSignalingJsonContext.Default.WebRtcOfferRequest, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        WebRtcAnswerResponse? answer = await response.Content
            .ReadFromJsonAsync(WebRtcSignalingJsonContext.Default.WebRtcAnswerResponse, cancellationToken)
            .ConfigureAwait(false);
        return answer ?? throw new InvalidOperationException("Signaling server returned an empty WebRTC answer.");
    }

    public async Task<WebRtcIcePollResponse> ExchangeIceCandidatesAsync(
        string sessionId,
        IReadOnlyList<WebRtcIceCandidateMessage> localCandidates,
        CancellationToken cancellationToken = default)
    {
        Uri uri = new(_baseEndpoint, "ice");
        var payload = new WebRtcIceExchangeRequest(
            sessionId,
            localCandidates is WebRtcIceCandidateMessage[] arr ? arr : [.. localCandidates]);
        using HttpResponseMessage response = await _http
            .PostAsJsonAsync(uri, payload, WebRtcSignalingJsonContext.Default.WebRtcIceExchangeRequest, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        WebRtcIcePollResponse? poll = await response.Content
            .ReadFromJsonAsync(WebRtcSignalingJsonContext.Default.WebRtcIcePollResponse, cancellationToken)
            .ConfigureAwait(false);
        return poll ?? new WebRtcIcePollResponse([]);
    }

    public async Task CloseSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        try
        {
            Uri uri = new(_baseEndpoint, $"session/{Uri.EscapeDataString(sessionId)}");
            using HttpRequestMessage req = new(HttpMethod.Delete, uri);
            using HttpResponseMessage _ = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort signaling teardown on disconnect.
        }
    }

    /// <summary>Query the HTTPS browser master server directory (preserving desktop UDP master discovery unchanged).</summary>
    public async Task<BrowserMasterQueryResponse> QueryMasterServersAsync(CancellationToken cancellationToken = default)
    {
        Uri uri = new(_baseEndpoint, "servers");
        using HttpResponseMessage response = await _http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        BrowserMasterQueryResponse? list = await response.Content
            .ReadFromJsonAsync(WebRtcSignalingJsonContext.Default.BrowserMasterQueryResponse, cancellationToken)
            .ConfigureAwait(false);
        return list ?? new BrowserMasterQueryResponse([]);
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
