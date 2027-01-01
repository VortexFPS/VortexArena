using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Conductor.Protocol;

namespace VortexArena.Net;

/// <summary>
/// Godot-free HTTP client for fetching the server list from Conductor (<c>GET /api/v1/servers</c>).
/// Follows cursor pagination up to <see cref="MaxPages"/> and caches single-page responses with ETag /
/// <c>If-None-Match</c> so unchanged refreshes cost a <c>304 Not Modified</c> and zero JSON parsing.
/// </summary>
public sealed class ConductorBrowserClient : IDisposable
{
    public const int MaxPages = 5;

    public sealed record FetchResult(
        ServerListEntry[] Servers,
        bool FromCache,
        string? Error)
    {
        public bool Success => Error is null;
    }

    private readonly HttpClient _http;
    private readonly object _cacheLock = new();
    private string? _lastMasterUrl;
    private EntityTagHeaderValue? _lastETag;
    private ServerListEntry[] _cachedServers = Array.Empty<ServerListEntry>();

    public ConductorBrowserClient()
        : this(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }, disposeHandler: true)
    {
    }

    public ConductorBrowserClient(HttpMessageHandler handler, bool disposeHandler = false)
    {
        _http = new HttpClient(handler, disposeHandler)
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("VortexArena-Client");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<FetchResult> FetchAsync(string masterUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(masterUrl))
            return new FetchResult(Array.Empty<ServerListEntry>(), false, "Master URL is empty");

        string baseUrl = masterUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            return new FetchResult(Array.Empty<ServerListEntry>(), false, $"Invalid master URL: {masterUrl}");
        }

        EntityTagHeaderValue? cachedETag = null;
        ServerListEntry[] cachedServers = Array.Empty<ServerListEntry>();
        lock (_cacheLock)
        {
            if (string.Equals(_lastMasterUrl, baseUrl, StringComparison.OrdinalIgnoreCase) && _lastETag is not null)
            {
                cachedETag = _lastETag;
                cachedServers = _cachedServers;
            }
        }

        var collected = new List<ServerListEntry>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        EntityTagHeaderValue? firstPageETag = null;
        string? cursor = null;
        bool singlePage = false;

        try
        {
            for (int page = 0; page < MaxPages; page++)
            {
                string url = page == 0
                    ? $"{baseUrl}{AnnounceProtocol.ServersPath}?{ServerListQuery.Limit}={AnnounceProtocol.ListLimitMax}"
                    : $"{baseUrl}{AnnounceProtocol.ServersPath}?{ServerListQuery.Limit}={AnnounceProtocol.ListLimitMax}&{ServerListQuery.Cursor}={Uri.EscapeDataString(cursor!)}";

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (page == 0 && cachedETag is not null)
                    request.Headers.IfNoneMatch.Add(cachedETag);

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);

                if (page == 0 && response.StatusCode == HttpStatusCode.NotModified)
                    return new FetchResult(cachedServers, FromCache: true, Error: null);

                if (!response.IsSuccessStatusCode)
                    return new FetchResult(Array.Empty<ServerListEntry>(), false, $"HTTP {(int)response.StatusCode}");

                if (page == 0)
                    firstPageETag = response.Headers.ETag;

                ServerListResponse? body = await response.Content
                    .ReadFromJsonAsync<ServerListResponse>(AnnounceProtocol.Json, ct)
                    .ConfigureAwait(false);

                if (body?.Servers is null)
                    return new FetchResult(Array.Empty<ServerListEntry>(), false, "Invalid server list response");

                foreach (ServerListEntry entry in body.Servers)
                {
                    if (string.IsNullOrEmpty(entry.ServerId) || seenIds.Add(entry.ServerId))
                        collected.Add(entry);
                }

                if (string.IsNullOrEmpty(body.NextCursor)
                    || string.Equals(body.NextCursor, cursor, StringComparison.Ordinal))
                {
                    singlePage = page == 0;
                    break;
                }

                cursor = body.NextCursor;
            }

            ServerListEntry[] servers = collected.ToArray();
            lock (_cacheLock)
            {
                _lastMasterUrl = baseUrl;
                if (singlePage && firstPageETag is not null)
                {
                    _lastETag = firstPageETag;
                    _cachedServers = servers;
                }
                else
                {
                    _lastETag = null;
                    _cachedServers = Array.Empty<ServerListEntry>();
                }
            }

            return new FetchResult(servers, FromCache: false, Error: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return new FetchResult(Array.Empty<ServerListEntry>(), false, "Request timed out");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException
                                      or UriFormatException or InvalidOperationException)
        {
            return new FetchResult(Array.Empty<ServerListEntry>(), false, ex.Message);
        }
    }

    public void Dispose() => _http.Dispose();
}
