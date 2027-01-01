using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Loading;
using VortexArena.Common.Services;
using VortexArena.Net;

namespace VortexArena.Game.Net;

/// <summary>
/// Automatic HTTPS <c>.pk3</c> map download on join for pure remote clients.
/// Triggered when <see cref="LoadClientMapFromServer"/> cannot find the server's map in the local VFS.
/// Primary source is the server's <see cref="NetControl.MapPackageInfo"/>; secondary fallback queries
/// Conductor's public Map Catalog API when <c>cl_master_url</c> is set.
/// </summary>
public sealed partial class NetGame
{
    private static readonly TimeSpan ServerPackageGraceWindow = TimeSpan.FromMilliseconds(1500);

    private CancellationTokenSource? _mapDownloadCts;
    private Task<MapPackageDownloadResult>? _mapDownloadTask;
    private TaskCompletionSource<MapPackageInfo>? _serverMapPackageWaiter;
    private volatile LoadingDownloadState? _mapDownloadProgress;
    private bool _mapDownloadAttempted;
    private bool _mapDownloadActive;
    private string _mapDownloadTargetMap = "";
    private string _mapDownloadTargetGametype = "";

    private bool IsMapDownloadActive => _mapDownloadActive;

    private void BeginClientMapDownload(string mapName, string gametype)
    {
        if (_mapDownloadAttempted || _mapDownloadActive || _isListenServer || _client is null)
            return;

        _mapDownloadAttempted = true;
        string cleanMap = mapName.Trim();

        ICvarService? cv = _sharedCvars ?? Menu.MenuState.Cvars;
        if (cv is not null && cv.Has("cl_curl_enabled") && cv.GetFloat("cl_curl_enabled") == 0f)
        {
            ReportMapDownloadNotice(
                $"Map '{cleanMap}' is not installed locally and automatic map downloads are disabled (cl_curl_enabled 0).");
            return;
        }

        if (_vfs is null)
        {
            ReportMapDownloadNotice(
                $"Map '{cleanMap}' is not installed locally and no content VFS is mounted to receive downloads.");
            return;
        }

        string destDir = Path.Combine(UserPaths.GameDir, "maps");
        string masterUrl = cv is not null && cv.Has("cl_master_url")
            ? cv.GetString("cl_master_url").Trim()
            : Conductor.Protocol.AnnounceProtocol.DefaultMasterUrl;
        double maxBytesPerSecond = cv is not null && cv.Has("cl_curl_maxspeed")
            ? Math.Max(0.0, cv.GetFloat("cl_curl_maxspeed")) * 1024.0
            : 0.0;

        string serverHost = _host;
        int serverPort = _port;
        string serverLabel = string.IsNullOrWhiteSpace(_client.ServerName) ? _host : _client.ServerName;

        _mapDownloadCts = new CancellationTokenSource();
        CancellationToken ct = _mapDownloadCts.Token;

        _serverMapPackageWaiter = new TaskCompletionSource<MapPackageInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.MapPackageReceived += OnClientMapPackageReceived;
        if (_client.ServerMapPackage is { } existingPkg
            && existingPkg.MapName.Equals(cleanMap, StringComparison.OrdinalIgnoreCase))
        {
            _serverMapPackageWaiter.TrySetResult(existingPkg);
        }

        _mapDownloadTargetMap = cleanMap;
        _mapDownloadTargetGametype = gametype;
        _mapDownloadActive = true;
        _mapDownloadProgress = new LoadingDownloadState
        {
            FileName = $"{cleanMap}.pk3",
            Kind = LoadingDownloadKind.MapPack,
            CurrentFileIndex = 1,
            TotalFiles = 1,
            SourceUrlOrServer = serverLabel,
            StatusText = "Checking for map package...",
        };

        GD.Print($"[NetGame] client: map '{cleanMap}' not found locally — starting automatic map download.");
        ConsolePrint?.Invoke($"^3Map '{cleanMap}' not found locally — checking for HTTPS download...^7");

        Task<MapPackageInfo> serverPkgTask = _serverMapPackageWaiter.Task;
        _mapDownloadTask = Task.Run(
            () => RunClientMapDownloadAsync(
                cleanMap, destDir, masterUrl, serverHost, serverPort, serverLabel,
                maxBytesPerSecond, serverPkgTask, ct),
            ct);
    }

    private void OnClientMapPackageReceived(MapPackageInfo pkg)
    {
        if (pkg.MapName.Equals(_mapDownloadTargetMap, StringComparison.OrdinalIgnoreCase))
            _serverMapPackageWaiter?.TrySetResult(pkg);
    }

    private async Task<MapPackageDownloadResult> RunClientMapDownloadAsync(
        string mapName,
        string destDir,
        string masterUrl,
        string serverHost,
        int serverPort,
        string serverLabel,
        double maxBytesPerSecond,
        Task<MapPackageInfo> serverPkgTask,
        CancellationToken ct)
    {
        MapPackageInfo? pkg = null;

        // 1. Primary source: wait briefly for server-advertised NetControl.MapPackageInfo.
        if (serverPkgTask.IsCompletedSuccessfully)
        {
            pkg = serverPkgTask.Result;
        }
        else
        {
            Task delayTask = Task.Delay(ServerPackageGraceWindow, ct);
            Task finished = await Task.WhenAny(serverPkgTask, delayTask).ConfigureAwait(false);
            if (finished == serverPkgTask && serverPkgTask.IsCompletedSuccessfully)
                pkg = serverPkgTask.Result;
        }

        // 2. Secondary fallback: query Conductor's Map Catalog API if cl_master_url is configured.
        if (pkg is null && !string.IsNullOrWhiteSpace(masterUrl))
        {
            string catalogHost = Uri.TryCreate(masterUrl, UriKind.Absolute, out Uri? mUri) ? mUri.Host : masterUrl;
            _mapDownloadProgress = new LoadingDownloadState
            {
                FileName = $"{mapName}.pk3",
                Kind = LoadingDownloadKind.MapPack,
                CurrentFileIndex = 1,
                TotalFiles = 1,
                SourceUrlOrServer = catalogHost,
                StatusText = "Searching map catalog...",
            };
            pkg = await MapPackageDownloader.LookupFromConductorAsync(
                masterUrl, mapName, serverHost, serverPort, ct).ConfigureAwait(false);
        }

        if (pkg is null)
        {
            string hint = string.IsNullOrWhiteSpace(masterUrl)
                ? "server advertised no download URL and cl_master_url is empty"
                : "neither the server nor the map catalog provided a download URL";
            return new MapPackageDownloadResult(
                Success: false,
                SavedPath: null,
                FileName: $"{mapName}.pk3",
                Sha256: null,
                BytesDownloaded: 0,
                Error: hint);
        }

        var request = new MapPackageDownloadRequest
        {
            MapName = mapName,
            FileName = pkg.FileName,
            DownloadUrl = pkg.DownloadUrl,
            DestinationDirectory = destDir,
            ExpectedSha256 = pkg.Sha256,
            ExpectedSizeBytes = pkg.SizeBytes,
            MaxBytesPerSecond = maxBytesPerSecond,
        };

        return await MapPackageDownloader.DownloadAsync(
            request,
            progress => _mapDownloadProgress = progress,
            ct).ConfigureAwait(false);
    }

    /// <summary>Poll background map download completion on the main thread, mount the downloaded <c>.pk3</c>,
    /// and re-run <see cref="LoadClientMapFromServer"/> with zero manual reconnect.</summary>
    private void PumpClientMapDownload()
    {
        if (!_mapDownloadActive || _mapDownloadTask is null || !_mapDownloadTask.IsCompleted)
            return;

        if (_client is not null)
            _client.MapPackageReceived -= OnClientMapPackageReceived;
        _serverMapPackageWaiter = null;

        Task<MapPackageDownloadResult> completed = _mapDownloadTask;
        _mapDownloadTask = null;
        _mapDownloadActive = false;
        _mapDownloadProgress = null;
        LoadingScreen?.ClearDownloadProgress();

        MapPackageDownloadResult result;
        try
        {
            result = completed.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            ReportMapDownloadNotice($"Map '{_mapDownloadTargetMap}' download failed: {ex.Message}");
            return;
        }

        if (!result.Success || string.IsNullOrEmpty(result.SavedPath))
        {
            ReportMapDownloadNotice($"Map '{_mapDownloadTargetMap}' download failed: {result.Error ?? "unknown error"}");
            return;
        }

        // Mount the newly downloaded .pk3 into the VFS so LoadClientMapFromServer can resolve it immediately.
        try
        {
            if (ReferenceEquals(_vfs, Menu.MenuState.Vfs))
            {
                string rescanReport = Menu.MenuState.RescanContent();
                GD.Print($"[NetGame] client map download rescan: {rescanReport}");
            }
            if (_vfs is not null && !HasMapInVfs(_mapDownloadTargetMap))
            {
                _vfs.MountBelowDirectories(result.SavedPath);
                _assets?.Assets.ReloadShaders();
            }
        }
        catch (Exception ex)
        {
            ReportMapDownloadNotice($"Downloaded '{result.FileName}' but failed to mount it: {ex.Message}");
            return;
        }

        string msg = $"Downloaded and mounted '{result.FileName}' ({LoadingDownloadFormat.Bytes(result.BytesDownloaded)}) for map '{_mapDownloadTargetMap}'.";
        GD.Print($"[NetGame] client: {msg}");
        ConsolePrint?.Invoke($"^2{msg}^7");

        // Re-run map load now that the .pk3 is mounted — loads collision, world render, sky, radar, music, portals.
        LoadClientMapFromServer(_mapDownloadTargetMap, _mapDownloadTargetGametype, allowDownload: false);
        if (_clientMapLoaded && _client is not null)
            LoadingScreen?.Found(_client.ServerMapName, _client.ServerGametype, _client.ServerName);
    }

    private bool HasMapInVfs(string mapName)
    {
        if (_vfs is null)
            return false;
        if (mapName.EndsWith(".vmap", StringComparison.OrdinalIgnoreCase))
            return _vfs.Exists($"maps/{mapName}");
        return _vfs.Exists($"maps/{mapName}.bsp") || _vfs.Exists($"maps/{mapName}.vmap");
    }

    private void ReportMapDownloadNotice(string reason)
    {
        GD.PrintErr($"[NetGame] client: {reason} — staying on the flat prediction floor (world will not render).");
        ConsolePrint?.Invoke($"^1{reason}^7");
        LoadingScreen?.BeginStage(LoadingStage.Ready, reason, 0.98f, 0.5f);
    }

    private void CancelClientMapDownload()
    {
        if (_client is not null)
            _client.MapPackageReceived -= OnClientMapPackageReceived;
        _serverMapPackageWaiter?.TrySetCanceled();
        _serverMapPackageWaiter = null;
        if (_mapDownloadCts is not null)
        {
            try { _mapDownloadCts.Cancel(); } catch { }
            _mapDownloadCts.Dispose();
            _mapDownloadCts = null;
        }
        _mapDownloadTask = null;
        _mapDownloadActive = false;
        _mapDownloadProgress = null;
    }
}
