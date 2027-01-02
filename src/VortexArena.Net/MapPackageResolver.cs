using System.Collections.Concurrent;
using System.Security.Cryptography;
using Conductor.Protocol;
using VortexArena.Formats.Vfs;

namespace VortexArena.Net;

/// <summary>
/// Process-wide cache of <c>.pk3</c> SHA-256 digests keyed by <c>(fullPath, length, lastWriteTimeUtcTicks)</c>.
/// Reused across map-change server reboots so rotating back to an already-hashed map package is an O(1) memory hit
/// with zero disk I/O and zero sim-thread blocking.
/// </summary>
public static class MapPackageHashCache
{
    private readonly record struct FileStamp(string FullPath, long Length, long LastWriteTicks);

    private const int MaxEntries = 2048;
    private static readonly ConcurrentDictionary<FileStamp, string> s_hashes = new();

    /// <summary>Fast, non-blocking cache lookup. Returns true if this exact file version has already been hashed.</summary>
    public static bool TryGetCached(string fullPath, long length, long lastWriteTicks, out string sha256)
        => s_hashes.TryGetValue(new FileStamp(fullPath, length, lastWriteTicks), out sha256!);

    /// <summary>Resolve a file path (following symlinks so Linux <c>lstat</c> symlink string lengths are
    /// never mistaken for the real <c>.pk3</c> byte size).</summary>
    internal static FileInfo? ResolveTargetFileInfo(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
                return null;
            if (fi.LinkTarget is not null && fi.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
                fi = target;
            return fi.Exists && fi.Length > 0 ? fi : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Return the cached lowercase hex SHA-256 for <paramref name="path"/>, or stream-hash it asynchronously
    /// without buffering the file in memory. Must be called off the simulation thread on cache misses.
    /// Uses the resolved file length (<c>stream.Length</c>) so symlinks report real package byte sizes.
    /// </summary>
    public static async Task<(string Sha256, long Length)?> GetOrComputeAsync(string path, CancellationToken ct)
    {
        FileInfo? resolved = ResolveTargetFileInfo(path);
        if (resolved is null)
            return null;

        string targetPath = Path.GetFullPath(resolved.FullName);
        var stamp = new FileStamp(targetPath, resolved.Length, resolved.LastWriteTimeUtc.Ticks);
        if (s_hashes.TryGetValue(stamp, out string? cached))
            return (cached, resolved.Length);

        await using var stream = new FileStream(
            targetPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1 << 16,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        long actualLength = stream.Length;
        if (actualLength <= 0)
            return null;

        byte[] digest = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        string hex = Convert.ToHexString(digest).ToLowerInvariant();

        var finalStamp = new FileStamp(targetPath, actualLength, resolved.LastWriteTimeUtc.Ticks);
        if (s_hashes.Count >= MaxEntries)
            s_hashes.Clear();
        s_hashes[finalStamp] = hex;
        return (hex, actualLength);
    }

    internal static void ClearForTests() => s_hashes.Clear();
}

/// <summary>
/// Resolves and caches <see cref="MapPackageInfo"/> for a server's active map without ever blocking the
/// simulation thread. If the active map is served from a mounted <c>.pk3</c> and a valid HTTPS download base URL
/// is configured (<c>sv_master_catalog_url</c>, falling back to <c>sv_curl_defaulturl</c>), the package SHA-256
/// is computed asynchronously on a background worker and published atomically via <see cref="Current"/>.
/// </summary>
public sealed class MapPackageResolver : IDisposable
{
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();

    private volatile MapPackageInfo? _current;
    private Task? _worker;
    private bool _disposed;

    public MapPackageResolver(Action<string> log) => _log = log;

    /// <summary>The resolved package info for the active map, or null if not yet ready or not downloadable.</summary>
    public MapPackageInfo? Current => _current;

    /// <summary>
    /// Resolve the active map's download base URL from <c>sv_master_catalog_url</c> (primary) or
    /// <c>sv_curl_defaulturl</c> (fallback), validated against <see cref="MapCatalogValidation.ValidateDownloadUrl"/>.
    /// </summary>
    public static string? ResolveDownloadBaseUrl(
        string? svMasterCatalogUrl,
        string? svCurlDefaultUrl,
        Action<string>? log = null)
    {
        (string cvarName, string raw) = !string.IsNullOrWhiteSpace(svMasterCatalogUrl)
            ? ("sv_master_catalog_url", svMasterCatalogUrl)
            : !string.IsNullOrWhiteSpace(svCurlDefaultUrl)
                ? ("sv_curl_defaulturl", svCurlDefaultUrl)
                : ("", "");

        if (raw.Length == 0)
            return null;

        string trimmed = raw.Trim().TrimEnd('/');
        if (MapCatalogValidation.ValidateDownloadUrl(trimmed + "/probe.pk3") is { } err)
        {
            log?.Invoke($"map-package: {cvarName} is not a valid HTTPS public base URL ({err.Error.Message}); not advertising map download");
            return null;
        }
        return trimmed;
    }

    /// <summary>
    /// Locate the backing <c>.pk3</c> file on disk for <paramref name="mapName"/> in <paramref name="vfs"/>,
    /// or null if the map is absent or backed by a loose directory / <c>.pk3dir</c>.
    /// </summary>
    public static string? LocateMapPk3(VirtualFileSystem? vfs, string? mapName)
    {
        if (vfs is null || string.IsNullOrWhiteSpace(mapName))
            return null;

        string clean = mapName.Trim();
        string[] candidates = clean.EndsWith(".vmap", StringComparison.OrdinalIgnoreCase)
            ? [$"maps/{clean}"]
            : [$"maps/{clean}.bsp", $"maps/{clean}.vmap"];

        foreach (string vpath in candidates)
        {
            if (vfs.TryLocate(vpath, out string sourcePath)
                && sourcePath.EndsWith(".pk3", StringComparison.OrdinalIgnoreCase)
                && File.Exists(sourcePath))
            {
                return sourcePath;
            }
        }
        return null;
    }

    /// <summary>
    /// Inspect the VFS on the caller's thread (fast metadata only) and kick off background SHA-256 hashing if needed.
    /// If the <c>.pk3</c> hash is already in <see cref="MapPackageHashCache"/>, <see cref="Current"/> is populated
    /// synchronously with zero disk reads!
    /// </summary>
    public void BeginResolve(
        VirtualFileSystem? vfs,
        string? mapName,
        string? svMasterCatalogUrl,
        string? svCurlDefaultUrl)
    {
        if (_disposed)
            return;

        if (!MapPackageWire.IsSafeMapName(mapName))
        {
            _current = null;
            return;
        }

        string? baseUrl = ResolveDownloadBaseUrl(svMasterCatalogUrl, svCurlDefaultUrl, _log);
        if (baseUrl is null)
        {
            _current = null;
            return;
        }

        string? pk3Path = LocateMapPk3(vfs, mapName);
        if (pk3Path is null)
        {
            _current = null;
            return;
        }

        string fileName = Path.GetFileName(pk3Path);
        if (!MapPackageWire.IsSafePackageFileName(fileName))
        {
            _log($"map-package: skipping unsafe .pk3 file name '{fileName}'");
            _current = null;
            return;
        }

        string downloadUrl = baseUrl + "/" + Uri.EscapeDataString(fileName);
        if (MapCatalogValidation.ValidateDownloadUrl(downloadUrl) is { } urlErr)
        {
            _log($"map-package: download URL for '{fileName}' rejected: {urlErr.Error.Message}");
            _current = null;
            return;
        }

        FileInfo? fi = MapPackageHashCache.ResolveTargetFileInfo(pk3Path);
        if (fi is null || fi.Length > MapPackageDownloader.MaxPackageBytes)
        {
            _current = null;
            return;
        }

        string targetPath = Path.GetFullPath(fi.FullName);
        string cleanMap = mapName!.Trim();

        // Fast path: already hashed in process cache (instant O(1), no disk I/O).
        if (MapPackageHashCache.TryGetCached(targetPath, fi.Length, fi.LastWriteTimeUtc.Ticks, out string cachedSha))
        {
            _current = new MapPackageInfo(cleanMap, fileName, cachedSha, fi.Length, downloadUrl);
            return;
        }

        // Slow path: hash off-thread so we never stall the sim tick loop on a large .pk3.
        _current = null;
        lock (_gate)
        {
            if (_disposed)
                return;
            CancellationToken ct = _shutdown.Token;
            _worker = Task.Run(async () =>
            {
                try
                {
                    var hashed = await MapPackageHashCache.GetOrComputeAsync(targetPath, ct).ConfigureAwait(false);
                    if (hashed is null || ct.IsCancellationRequested)
                        return;
                    if (hashed.Value.Length > MapPackageDownloader.MaxPackageBytes)
                        return;
                    _current = new MapPackageInfo(cleanMap, fileName, hashed.Value.Sha256, hashed.Value.Length, downloadUrl);
                    _log($"map-package: ready for '{cleanMap}' -> {fileName} ({hashed.Value.Length} B, sha256={hashed.Value.Sha256[..12]}...)");
                }
                catch (OperationCanceledException)
                {
                    // Shutting down.
                }
                catch (Exception ex)
                {
                    _log($"map-package: failed to hash '{fileName}': {ex.Message}");
                }
            }, ct);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _shutdown.Cancel();
        try { _worker?.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { }
        _shutdown.Dispose();
    }
}
