using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Conductor.Protocol;
using VortexArena.Common.Loading;

namespace VortexArena.Net;

/// <summary>Input parameters for <see cref="MapPackageDownloader.DownloadAsync"/>.</summary>
public sealed record MapPackageDownloadRequest
{
    public required string MapName { get; init; }
    public required string FileName { get; init; }
    public required string DownloadUrl { get; init; }
    /// <summary>Directory where the final <c>.pk3</c> will be atomically placed (e.g. <c>&lt;userdir&gt;/data/maps</c>).</summary>
    public required string DestinationDirectory { get; init; }
    /// <summary>Expected lowercase hex SHA-256 of the downloaded <c>.pk3</c>, or empty/null when unknown.</summary>
    public string? ExpectedSha256 { get; init; }
    /// <summary>Advisory byte size reported by server/catalog (used for progress when Content-Length is absent).</summary>
    public long ExpectedSizeBytes { get; init; }
    /// <summary>Hard ceiling on downloaded bytes (clamped to <see cref="MapPackageDownloader.MaxPackageBytes"/>).</summary>
    public long MaxBytes { get; init; } = MapPackageDownloader.MaxPackageBytes;
    /// <summary>Optional bandwidth limit in bytes/sec (0 = unlimited).</summary>
    public double MaxBytesPerSecond { get; init; }
    public int MaxRedirects { get; init; } = 5;
    public double ConnectTimeoutSeconds { get; init; } = 15;
    public double StallTimeoutSeconds { get; init; } = 45;

    /// <summary>
    /// Unit-test hook ONLY (internal via <c>InternalsVisibleTo("VortexArena.Tests")</c>).
    /// Permits <c>http://</c> and loopback targets against a local test HTTP server. Never settable by production code.
    /// </summary>
    internal bool AllowUnsafeLoopbackHttpForTests { get; init; }
}

/// <summary>Outcome of <see cref="MapPackageDownloader.DownloadAsync"/>.</summary>
public sealed record MapPackageDownloadResult(
    bool Success,
    string? SavedPath,
    string FileName,
    string? Sha256,
    long BytesDownloaded,
    string? Error);

/// <summary>
/// Godot-free, SSRF-hardened HTTP map <c>.pk3</c> downloader and Conductor Map Catalog fallback client.
///
/// <para>Security invariants enforced unconditionally in production:</para>
/// <list type="bullet">
///   <item>HTTPS-only with no credentials and no private/loopback/link-local/CGNAT/ULA hosts
///         (<see cref="MapCatalogValidation.ValidateDownloadUrl"/>).</item>
///   <item>Connect-time DNS resolution check refusing every disallowed IP via
///         <see cref="MapCatalogValidation.IsDisallowedDownloadAddress"/>, connecting directly to the validated IP
///         to prevent DNS rebinding.</item>
///   <item>Manual redirect handling (max 5 hops) re-validating every redirect target URL.</item>
///   <item>Streaming write to <c>&lt;safe-filename&gt;.part</c> with hard byte cap (512 MiB max), stall timeout,
///         incremental SHA-256 verification, ZIP integrity + path-traversal + symlink + target-map verification,
///         and atomic rename to <c>.pk3</c>.</item>
/// </list>
/// </summary>
public static class MapPackageDownloader
{
    /// <summary>Hard maximum size of a downloaded map package (512 MiB).</summary>
    public const long MaxPackageBytes = 512L * 1024 * 1024;

    private const int MaxZipEntries = 100_000;
    private const double ProgressEmitIntervalSeconds = 0.05;

    /// <summary>
    /// Download, verify, and atomically install a map <c>.pk3</c> package. Never throws for network, HTTP,
    /// verification, or I/O failures — always cleans up the <c>.part</c> file and returns a descriptive error.
    /// </summary>
    public static async Task<MapPackageDownloadResult> DownloadAsync(
        MapPackageDownloadRequest request,
        Action<LoadingDownloadState>? onProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string mapName = (request.MapName ?? "").Trim();
        string fileName = (request.FileName ?? "").Trim();
        string urlText = (request.DownloadUrl ?? "").Trim();
        string expectedSha = (request.ExpectedSha256 ?? "").Trim().ToLowerInvariant();

        if (!MapPackageWire.IsSafeMapName(mapName))
            return Fail(fileName, $"invalid map name '{mapName}'");
        if (!MapPackageWire.IsSafePackageFileName(fileName))
            return Fail(fileName, $"unsafe package file name '{fileName}'");
        if (expectedSha.Length > 0 && !AnnounceValidation.IsHexSha256(expectedSha))
            return Fail(fileName, "expected SHA-256 digest is malformed");
        if (string.IsNullOrWhiteSpace(request.DestinationDirectory))
            return Fail(fileName, "destination directory is empty");

        long maxBytes = request.MaxBytes <= 0 || request.MaxBytes > MaxPackageBytes
            ? MaxPackageBytes
            : request.MaxBytes;

        if (ValidateUrl(urlText, request.AllowUnsafeLoopbackHttpForTests, out Uri? initialUri) is { } urlErr)
            return Fail(fileName, $"URL blocked: {urlErr}");

        string destDir;
        string finalPath;
        string partPath;
        try
        {
            destDir = Path.GetFullPath(request.DestinationDirectory);
            Directory.CreateDirectory(destDir);
            finalPath = Path.Combine(destDir, fileName);
            // Unique suffix prevents concurrent attempts from colliding on the same .part file.
            partPath = Path.Combine(destDir, $"{fileName}.{Guid.NewGuid():N}.part");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Fail(fileName, $"cannot prepare destination directory: {ex.Message}");
        }

        string sourceHost = initialUri!.Host;
        var speedMeter = new DownloadSpeedMeter();
        long startStamp = Stopwatch.GetTimestamp();
        double lastEmitSeconds = -1.0;

        void EmitProgress(long received, long total, string statusText, bool force = false)
        {
            if (onProgress is null)
                return;
            double now = Stopwatch.GetElapsedTime(startStamp).TotalSeconds;
            if (!force && lastEmitSeconds >= 0 && now - lastEmitSeconds < ProgressEmitIntervalSeconds)
                return;
            lastEmitSeconds = now;
            double bps = speedMeter.Update(received, now);
            onProgress(new LoadingDownloadState
            {
                FileName = fileName,
                Kind = LoadingDownloadKind.MapPack,
                BytesReceived = received,
                TotalBytes = total > 0 ? total : 0,
                BytesPerSecond = bps,
                CurrentFileIndex = 1,
                TotalFiles = 1,
                SourceUrlOrServer = sourceHost,
                StatusText = statusText,
            });
        }

        try
        {
            EmitProgress(0, request.ExpectedSizeBytes, "Connecting...", force: true);

            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                UseCookies = false,
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(Math.Clamp(request.ConnectTimeoutSeconds, 1, 120)),
                MaxResponseHeadersLength = 32,
                MaxConnectionsPerServer = 2,
                ConnectCallback = (context, token) =>
                    ConnectValidatedAsync(context.DnsEndPoint, request.AllowUnsafeLoopbackHttpForTests, token),
            };
            using var client = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };

            Uri currentUri = initialUri;
            int maxRedirects = Math.Clamp(request.MaxRedirects, 0, 10);
            long received = 0;
            string actualSha;

            for (int hop = 0; ; hop++)
            {
                using var httpReq = new HttpRequestMessage(HttpMethod.Get, currentUri);
                httpReq.Headers.TryAddWithoutValidation("User-Agent", "VortexArena-Client");
                httpReq.Headers.TryAddWithoutValidation("Accept", "*/*");

                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(request.ConnectTimeoutSeconds, 1, 120) + 5));

                HttpResponseMessage response;
                try
                {
                    response = await client.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return Fail(fileName, $"timed out waiting for response from {currentUri.Host}");
                }

                using (response)
                {
                    int status = (int)response.StatusCode;
                    if (status is 301 or 302 or 303 or 307 or 308)
                    {
                        if (hop >= maxRedirects)
                            return Fail(fileName, $"too many redirects (limit {maxRedirects})");
                        Uri? loc = response.Headers.Location;
                        if (loc is null)
                            return Fail(fileName, "server returned a redirect with no Location header");
                        if (!loc.IsAbsoluteUri)
                            loc = new Uri(currentUri, loc);
                        if (ValidateUrl(loc.AbsoluteUri, request.AllowUnsafeLoopbackHttpForTests, out Uri? nextUri) is { } redirErr)
                            return Fail(fileName, $"redirect URL blocked: {redirErr}");
                        currentUri = nextUri!;
                        sourceHost = currentUri.Host;
                        continue;
                    }

                    if (status != 200)
                        return Fail(fileName, $"HTTP {status} {response.ReasonPhrase}".TrimEnd());

                    long? contentLength = response.Content.Headers.ContentLength;
                    if (contentLength is { } cl && cl > maxBytes)
                        return Fail(fileName, $"package size ({cl} bytes) exceeds maximum allowed ({maxBytes} bytes)");

                    long progressTotal = contentLength is > 0 ? contentLength.Value : request.ExpectedSizeBytes;
                    EmitProgress(0, progressTotal, "Downloading map...", force: true);

                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    await using (Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var file = new FileStream(
                        partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        bufferSize: 1 << 16, FileOptions.Asynchronous))
                    {
                        byte[] buffer = new byte[1 << 16];
                        long transferStart = Stopwatch.GetTimestamp();
                        TimeSpan stallTimeout = TimeSpan.FromSeconds(Math.Clamp(request.StallTimeoutSeconds, 1, 600));
                        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

                        for (; ; )
                        {
                            stallCts.CancelAfter(stallTimeout);
                            int n;
                            try
                            {
                                n = await body.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                                return Fail(fileName, "download stalled and timed out");
                            }

                            if (n <= 0)
                                break;

                            received += n;
                            if (received > maxBytes)
                                return Fail(fileName, $"download exceeded maximum allowed size ({maxBytes} bytes)");

                            hasher.AppendData(buffer, 0, n);
                            await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                            EmitProgress(received, progressTotal, "Downloading map...");

                            if (request.MaxBytesPerSecond > 0)
                            {
                                double due = received / request.MaxBytesPerSecond;
                                double elapsed = Stopwatch.GetElapsedTime(transferStart).TotalSeconds;
                                if (due > elapsed)
                                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(due - elapsed, 5.0)), ct).ConfigureAwait(false);
                            }
                        }
                    }

                    if (received == 0)
                        return Fail(fileName, "server returned an empty file");
                    if (contentLength is { } expectedLen && received != expectedLen)
                        return Fail(fileName, $"incomplete transfer ({received} of {expectedLen} bytes)");

                    actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                    EmitProgress(received, received, "Verifying package...", force: true);
                    break;
                }
            }

            if (expectedSha.Length > 0 && !string.Equals(actualSha, expectedSha, StringComparison.Ordinal))
                return Fail(fileName, $"SHA-256 hash mismatch (expected {expectedSha[..12]}..., got {actualSha[..12]}...)");

            if (ValidatePk3Archive(partPath, mapName) is { } zipErr)
                return Fail(fileName, zipErr);

            // Atomic commit: .part -> final .pk3 inside the same directory.
            File.Move(partPath, finalPath, overwrite: true);
            partPath = ""; // moved cleanly — skip delete in finally
            return new MapPackageDownloadResult(
                Success: true,
                SavedPath: finalPath,
                FileName: fileName,
                Sha256: actualSha,
                BytesDownloaded: received,
                Error: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Fail(fileName, "download cancelled");
        }
        catch (HttpRequestException ex)
        {
            return Fail(fileName, DescribeHttpError(ex));
        }
        catch (IOException ex)
        {
            return Fail(fileName, $"I/O error: {ex.Message}");
        }
        catch (SocketException ex)
        {
            return Fail(fileName, $"network error: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return Fail(fileName, $"file write denied: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            return Fail(fileName, ex.Message);
        }
        finally
        {
            if (!string.IsNullOrEmpty(partPath))
                TryDelete(partPath);
        }
    }

    /// <summary>
    /// Secondary fallback when the game server sent no <see cref="MapPackageInfo"/> (for example, an older server
    /// build or one without <c>sv_master_catalog_url</c>): queries Conductor's public Map Catalog API
    /// (<c>GET /api/v1/servers?map=...</c> → <c>GET /api/v1/servers/{id}/catalog</c> →
    /// <c>GET /api/v1/catalog/{sha256}</c>) to find a matching downloadable package.
    /// </summary>
    public static async Task<MapPackageInfo?> LookupFromConductorAsync(
        string masterUrl,
        string mapName,
        string? serverHost = null,
        int serverPort = 0,
        CancellationToken ct = default,
        HttpMessageHandler? handlerOverride = null)
    {
        if (string.IsNullOrWhiteSpace(masterUrl) || !MapPackageWire.IsSafeMapName(mapName))
            return null;

        string baseUrl = masterUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? masterUri)
            || (masterUri.Scheme != Uri.UriSchemeHttps && masterUri.Scheme != Uri.UriSchemeHttp))
            return null;

        bool ownClient = handlerOverride is null;
        HttpMessageHandler handler = handlerOverride ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        using var http = new HttpClient(handler, disposeHandler: ownClient)
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("VortexArena-Client");
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            string cleanMap = mapName.Trim();
            string serversUrl =
                $"{baseUrl}{AnnounceProtocol.ServersPath}?{ServerListQuery.Map}={Uri.EscapeDataString(cleanMap)}&{ServerListQuery.Limit}=50";
            using var listResp = await http.GetAsync(serversUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!listResp.IsSuccessStatusCode)
                return null;

            ServerListResponse? listBody = await listResp.Content
                .ReadFromJsonAsync<ServerListResponse>(AnnounceProtocol.Json, ct)
                .ConfigureAwait(false);
            if (listBody?.Servers is not { Count: > 0 } servers)
                return null;

            // Prioritize the exact game server we are connected to (if listed with a catalog), then up to 2 others.
            var candidateServers = servers
                .Where(s => !string.IsNullOrWhiteSpace(s.ServerId) && !string.IsNullOrWhiteSpace(s.MapCatalogHash))
                .OrderByDescending(s =>
                    !string.IsNullOrWhiteSpace(serverHost)
                    && string.Equals(s.Address, serverHost, StringComparison.OrdinalIgnoreCase)
                    && (serverPort <= 0 || s.Port == serverPort))
                .Take(3)
                .ToList();

            var seenShas = new HashSet<string>(StringComparer.Ordinal);
            int detailBudget = 8;

            foreach (ServerListEntry srv in candidateServers)
            {
                if (detailBudget <= 0)
                    break;

                string catalogUrl = baseUrl + MapCatalogProtocol.ServerCatalogPath(Uri.EscapeDataString(srv.ServerId));
                using var catResp = await http.GetAsync(catalogUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!catResp.IsSuccessStatusCode)
                    continue;

                ServerCatalogResponse? catalog = await catResp.Content
                    .ReadFromJsonAsync<ServerCatalogResponse>(AnnounceProtocol.Json, ct)
                    .ConfigureAwait(false);
                if (catalog?.Packages is not { Count: > 0 } pkgs)
                    continue;

                // Score entries likely to contain mapName (exact stem match > substring match).
                var ranked = pkgs
                    .Where(p =>
                        !string.IsNullOrEmpty(p.PackageSha256)
                        && AnnounceValidation.IsHexSha256(p.PackageSha256)
                        && MapPackageWire.IsSafePackageFileName(p.Name)
                        && p.SizeBytes >= 0
                        && p.SizeBytes <= MaxPackageBytes
                        && seenShas.Add(p.PackageSha256))
                    .Select(p => (Entry: p, Score: ScoreCatalogEntry(p, cleanMap)))
                    .Where(x => x.Score > 0)
                    .OrderByDescending(x => x.Score)
                    .ToList();

                foreach ((ServerCatalogEntry entry, _) in ranked)
                {
                    if (detailBudget <= 0)
                        break;
                    detailBudget--;

                    string pkgUrl = baseUrl + MapCatalogProtocol.PackagePath(entry.PackageSha256);
                    using var pkgResp = await http.GetAsync(pkgUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!pkgResp.IsSuccessStatusCode)
                        continue;

                    CatalogPackageResponse? detail = await pkgResp.Content
                        .ReadFromJsonAsync<CatalogPackageResponse>(AnnounceProtocol.Json, ct)
                        .ConfigureAwait(false);
                    if (detail is null || string.IsNullOrWhiteSpace(detail.DownloadUrl))
                        continue;
                    if (MapCatalogValidation.ValidateDownloadUrl(detail.DownloadUrl) is not null)
                        continue;

                    // If mapinfo lists its BSPs, confirm this pack actually carries the map we want.
                    if (detail.Mapinfo is { } mapinfo
                        && mapinfo.TryGetValue("maps", out string? mapsCsv)
                        && !string.IsNullOrWhiteSpace(mapsCsv)
                        && !CsvContainsMap(mapsCsv, cleanMap))
                    {
                        continue;
                    }

                    return new MapPackageInfo(
                        MapName: cleanMap,
                        FileName: entry.Name.Trim(),
                        Sha256: detail.PackageSha256,
                        SizeBytes: detail.SizeBytes > 0 ? detail.SizeBytes : entry.SizeBytes,
                        DownloadUrl: detail.DownloadUrl.Trim());
                }
            }

            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                      or NotSupportedException or UriFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Validate a downloaded <c>.pk3</c> file as a safe ZIP archive: no corruption, no path traversal,
    /// no absolute paths or drive letters, no symlinks/reparse points, and must contain
    /// <c>maps/&lt;mapName&gt;.bsp</c> (or <c>.vmap</c>). Returns null when valid, else a clear error message.
    /// </summary>
    public static string? ValidatePk3Archive(string archivePath, string mapName)
    {
        if (!MapPackageWire.IsSafeMapName(mapName))
            return $"invalid map name '{mapName}'";

        string cleanMap = mapName.Trim();
        bool explicitVmap = cleanMap.EndsWith(".vmap", StringComparison.OrdinalIgnoreCase);
        string targetBsp = explicitVmap ? "" : $"maps/{cleanMap}.bsp";
        string targetVmap = explicitVmap ? $"maps/{cleanMap}" : $"maps/{cleanMap}.vmap";

        try
        {
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

            if (zip.Entries.Count == 0)
                return "downloaded archive is empty";
            if (zip.Entries.Count > MaxZipEntries)
                return $"downloaded archive has too many entries ({zip.Entries.Count} > {MaxZipEntries})";

            ZipArchiveEntry? matchedMap = null;

            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                string rawName = entry.FullName;
                if (string.IsNullOrEmpty(rawName))
                    return "downloaded archive contains an empty entry path";

                if (IsSymlinkOrReparsePoint(entry))
                    return $"downloaded archive contains a symbolic link ('{SanitizeEntryForLog(rawName)}')";

                if (ValidateZipEntryPath(rawName) is { } pathErr)
                    return pathErr;

                string normalized = rawName.Replace('\\', '/');
                if (normalized.EndsWith('/'))
                    continue; // directory marker

                if (matchedMap is null
                    && ((!explicitVmap && normalized.Equals(targetBsp, StringComparison.OrdinalIgnoreCase))
                        || normalized.Equals(targetVmap, StringComparison.OrdinalIgnoreCase)))
                {
                    matchedMap = entry;
                }
            }

            if (matchedMap is null)
            {
                string expected = explicitVmap ? targetVmap : $"{targetBsp} (or .vmap)";
                return $"downloaded archive does not contain {expected}";
            }

            if (matchedMap.Length <= 0)
                return $"map entry '{matchedMap.FullName}' in downloaded archive is empty";

            // Probe-decompress the first byte of the target map entry to catch corrupt deflate streams.
            using Stream entryStream = matchedMap.Open();
            Span<byte> probe = stackalloc byte[1];
            if (entryStream.Read(probe) <= 0)
                return $"map entry '{matchedMap.FullName}' in downloaded archive could not be read";

            return null;
        }
        catch (InvalidDataException)
        {
            return "downloaded file is not a valid ZIP/.pk3 archive";
        }
        catch (IOException ex)
        {
            return $"failed to read downloaded archive: {ex.Message}";
        }
    }

    internal static string? ValidateUrl(string url, bool allowUnsafeLoopbackHttpForTests, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url))
            return "download URL is empty";

        if (!allowUnsafeLoopbackHttpForTests)
        {
            if (MapCatalogValidation.ValidateDownloadUrl(url) is { } err)
                return err.Error.Message;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return "download URL must be an absolute URL";
            // Also block the literal "localhost" hostname even before DNS resolution.
            if (IsLocalhostName(uri.Host))
                return "download_url must not point at localhost";
            return null;
        }

        // Test-only mode: still strictly restricted to loopback http/https and valid URI shape.
        if (url.Length > MapCatalogProtocol.DownloadUrlMaxLength)
            return "download URL exceeds maximum length";
        if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
            return "download URL must be an absolute URL";
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return "download URL must be http or https";
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return "download URL must not carry credentials";
        return null;
    }

    private static async ValueTask<Stream> ConnectValidatedAsync(
        DnsEndPoint endPoint,
        bool allowUnsafeLoopbackHttpForTests,
        CancellationToken ct)
    {
        string host = endPoint.Host;
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];

        IPAddress[] addresses = IPAddress.TryParse(host, out IPAddress? literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

        if (addresses.Length == 0)
            throw new HttpRequestException($"could not resolve host '{host}'");

        Exception? lastError = null;
        bool refusedAny = false;

        foreach (IPAddress candidate in addresses)
        {
            IPAddress addr = candidate.IsIPv4MappedToIPv6 ? candidate.MapToIPv4() : candidate;
            bool disallowed = MapCatalogValidation.IsDisallowedDownloadAddress(addr);
            if (disallowed && !(allowUnsafeLoopbackHttpForTests && IPAddress.IsLoopback(addr)))
            {
                refusedAny = true;
                continue;
            }

            var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(addr, endPoint.Port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                socket.Dispose();
                lastError = ex;
                if (ex is OperationCanceledException)
                    throw;
            }
        }

        if (refusedAny && lastError is null)
            throw new HttpRequestException($"host '{host}' resolved to a blocked private/loopback address");
        throw new HttpRequestException(
            $"failed to connect to {host}:{endPoint.Port}" + (lastError is null ? "" : $" ({lastError.Message})"));
    }

    private static string? ValidateZipEntryPath(string rawName)
    {
        if (rawName.Length > 512)
            return "downloaded archive contains an overly long entry path";
        foreach (char c in rawName)
        {
            if (c < 0x20 || c == 0x7F)
                return "downloaded archive contains a control character in an entry path";
        }
        if (rawName.StartsWith('/') || rawName.StartsWith('\\'))
            return $"downloaded archive contains an absolute path ('{SanitizeEntryForLog(rawName)}')";
        if (rawName.Contains(':'))
            return $"downloaded archive contains a drive or colon path ('{SanitizeEntryForLog(rawName)}')";

        string normalized = rawName.Replace('\\', '/');
        string trimmed = normalized.TrimEnd('/');
        if (trimmed.Length == 0)
            return $"downloaded archive contains an invalid path ('{SanitizeEntryForLog(rawName)}')";

        foreach (string seg in trimmed.Split('/'))
        {
            if (seg == ".." || seg.Length == 0)
                return $"downloaded archive contains path traversal ('{SanitizeEntryForLog(rawName)}')";
        }
        return null;
    }

    private static bool IsSymlinkOrReparsePoint(ZipArchiveEntry entry)
    {
        uint attrs = unchecked((uint)entry.ExternalAttributes);
        uint unixMode = attrs >> 16;
        if ((unixMode & 0xF000u) == 0xA000u) // S_IFLNK
            return true;
        if ((attrs & (uint)FileAttributes.ReparsePoint) != 0)
            return true;
        return false;
    }

    private static int ScoreCatalogEntry(ServerCatalogEntry entry, string mapName)
    {
        string stem = Path.GetFileNameWithoutExtension(entry.Name);
        if (stem.Equals(mapName, StringComparison.OrdinalIgnoreCase))
            return 100;
        if (stem.Equals("map-" + mapName, StringComparison.OrdinalIgnoreCase)
            || stem.Equals("map_" + mapName, StringComparison.OrdinalIgnoreCase))
            return 90;
        if (stem.Contains(mapName, StringComparison.OrdinalIgnoreCase))
            return 50;
        if (!string.IsNullOrWhiteSpace(entry.Title)
            && entry.Title.Contains(mapName, StringComparison.OrdinalIgnoreCase))
            return 25;
        return 0;
    }

    private static bool CsvContainsMap(string mapsCsv, string mapName)
    {
        string target = mapName.EndsWith(".vmap", StringComparison.OrdinalIgnoreCase)
            ? mapName[..^5]
            : mapName;
        foreach (string token in mapsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Equals(target, StringComparison.OrdinalIgnoreCase)
                || token.Equals(mapName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsLocalhostName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    private static string SanitizeEntryForLog(string s)
        => s.Length <= 80 ? s : s[..80] + "...";

    private static string DescribeHttpError(HttpRequestException ex)
        => ex.InnerException is { Message.Length: > 0 } inner && !ex.Message.Contains(inner.Message, StringComparison.Ordinal)
            ? $"{ex.Message} ({inner.Message})"
            : ex.Message;

    private static MapPackageDownloadResult Fail(string fileName, string error)
        => new(Success: false, SavedPath: null, FileName: fileName, Sha256: null, BytesDownloaded: 0, Error: error);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
