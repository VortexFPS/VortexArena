using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Conductor.Protocol;
using VortexArena.Common.Loading;
using VortexArena.Formats.Vfs;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

public sealed class MapPackageDownloaderTests : IDisposable
{
    private readonly string _tempRoot;

    public MapPackageDownloaderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vx-mapdl-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); }
        catch { /* best-effort temp cleanup */ }
    }

    // -------------------------------------------------------------------------
    //  Happy path: download, SHA-256, ZIP validation, atomic save, progress
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DownloadAsync_ValidPk3_DownloadsVerifiesSha256ZipAtomicSaveAndProgress()
    {
        byte[] pk3Bytes = BuildZipBytes(
            ("maps/testarena.bsp", Encoding.ASCII.GetBytes("IBSP" + new string('A', 64 * 1024))),
            ("maps/testarena.mapinfo", Encoding.UTF8.GetBytes("title Test Arena\ngametype dm\n")));
        string expectedSha = Sha256Hex(pk3Bytes);

        using var server = new LoopbackHttpServer((stream, _) =>
            WriteHttpResponseAsync(stream, 200, "OK", pk3Bytes, sendContentLength: true, chunkSize: 16 * 1024));

        string destDir = Path.Combine(_tempRoot, "maps-ok");
        var progressEvents = new List<LoadingDownloadState>();

        var result = await MapPackageDownloader.DownloadAsync(
            new MapPackageDownloadRequest
            {
                MapName = "testarena",
                FileName = "map-testarena.pk3",
                DownloadUrl = $"{server.BaseUrl}/map-testarena.pk3",
                DestinationDirectory = destDir,
                ExpectedSha256 = expectedSha,
                ExpectedSizeBytes = pk3Bytes.Length,
                AllowUnsafeLoopbackHttpForTests = true,
            },
            progress => { lock (progressEvents) { progressEvents.Add(progress); } });

        Assert.True(result.Success, result.Error);
        Assert.Null(result.Error);
        Assert.Equal("map-testarena.pk3", result.FileName);
        Assert.Equal(expectedSha, result.Sha256);
        Assert.Equal(pk3Bytes.Length, result.BytesDownloaded);
        Assert.NotNull(result.SavedPath);
        Assert.True(File.Exists(result.SavedPath!));
        Assert.Equal(pk3Bytes, await File.ReadAllBytesAsync(result.SavedPath!));

        // Atomic move must leave no lingering .part files.
        Assert.Empty(Directory.GetFiles(destDir, "*.part"));

        // Progress callbacks fired with expected metadata and completed byte total.
        Assert.NotEmpty(progressEvents);
        Assert.All(progressEvents, p =>
        {
            Assert.Equal("map-testarena.pk3", p.FileName);
            Assert.Equal(LoadingDownloadKind.MapPack, p.Kind);
            Assert.Equal(1, p.CurrentFileIndex);
            Assert.Equal(1, p.TotalFiles);
        });
        Assert.Contains(progressEvents, p => p.BytesReceived == pk3Bytes.Length && p.TotalBytes == pk3Bytes.Length);
    }

    [Fact]
    public async Task DownloadAsync_ValidVmapPk3_Succeeds()
    {
        byte[] pk3Bytes = BuildZipBytes(("maps/skybox_vmap.vmap", Encoding.UTF8.GetBytes("{\"version\":1}")));
        string expectedSha = Sha256Hex(pk3Bytes);

        using var server = new LoopbackHttpServer((stream, _) =>
            WriteHttpResponseAsync(stream, 200, "OK", pk3Bytes, sendContentLength: true));

        string destDir = Path.Combine(_tempRoot, "maps-vmap");
        var result = await MapPackageDownloader.DownloadAsync(new MapPackageDownloadRequest
        {
            MapName = "skybox_vmap",
            FileName = "skybox_vmap.pk3",
            DownloadUrl = $"{server.BaseUrl}/skybox_vmap.pk3",
            DestinationDirectory = destDir,
            ExpectedSha256 = expectedSha,
            AllowUnsafeLoopbackHttpForTests = true,
        });

        Assert.True(result.Success, result.Error);
        Assert.True(File.Exists(Path.Combine(destDir, "skybox_vmap.pk3")));
        Assert.Empty(Directory.GetFiles(destDir, "*.part"));
    }

    [Fact]
    public async Task DownloadAsync_AdvisorySizeDiffersFromActualHttpLength_SucceedsWhenSha256Matches()
    {
        // Older servers with symlinked maps may report a small lstat size_bytes (e.g. 43) while the real
        // HTTP response is much larger. Size is a progress hint only; MaxBytes + SHA-256 are authoritative.
        byte[] pk3Bytes = BuildZipBytes(("maps/lunarium.bsp", Encoding.ASCII.GetBytes("IBSP" + new string('L', 32 * 1024))));
        string expectedSha = Sha256Hex(pk3Bytes);

        using var server = new LoopbackHttpServer((stream, _) =>
            WriteHttpResponseAsync(stream, 200, "OK", pk3Bytes, sendContentLength: true));

        string destDir = Path.Combine(_tempRoot, "maps-advisory-size");
        var result = await MapPackageDownloader.DownloadAsync(new MapPackageDownloadRequest
        {
            MapName = "lunarium",
            FileName = "map-lunarium-38c426d0.pk3",
            DownloadUrl = $"{server.BaseUrl}/map-lunarium-38c426d0.pk3",
            DestinationDirectory = destDir,
            ExpectedSha256 = expectedSha,
            ExpectedSizeBytes = 43, // stale symlink lstat length
            AllowUnsafeLoopbackHttpForTests = true,
        });

        Assert.True(result.Success, result.Error);
        Assert.Equal(pk3Bytes.Length, result.BytesDownloaded);
        Assert.Equal(expectedSha, result.Sha256);
    }

    // -------------------------------------------------------------------------
    //  Integrity & security rejections
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DownloadAsync_BadSha256_RejectedAndPartDeleted()
    {
        byte[] pk3Bytes = BuildZipBytes(("maps/arena1.bsp", Encoding.ASCII.GetBytes("IBSP123456")));
        string wrongSha = new string('0', 64);

        using var server = new LoopbackHttpServer((stream, _) =>
            WriteHttpResponseAsync(stream, 200, "OK", pk3Bytes, sendContentLength: true));

        string destDir = Path.Combine(_tempRoot, "maps-badsha");
        var result = await MapPackageDownloader.DownloadAsync(new MapPackageDownloadRequest
        {
            MapName = "arena1",
            FileName = "arena1.pk3",
            DownloadUrl = $"{server.BaseUrl}/arena1.pk3",
            DestinationDirectory = destDir,
            ExpectedSha256 = wrongSha,
            AllowUnsafeLoopbackHttpForTests = true,
        });

        Assert.False(result.Success);
        Assert.Contains("SHA-256", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(destDir, "arena1.pk3")));
        Assert.Empty(Directory.GetFiles(destDir, "*.part"));
    }

    [Fact]
    public async Task DownloadAsync_CorruptZip_RejectedAndPartDeleted()
    {
        byte[] garbage = Encoding.UTF8.GetBytes("definitely not a zip archive at all");
        string sha = Sha256Hex(garbage);

        using var server = new LoopbackHttpServer((stream, _) =>
            WriteHttpResponseAsync(stream, 200, "OK", garbage, sendContentLength: true));

        string destDir = Path.Combine(_tempRoot, "maps-corrupt");
        var result = await MapPackageDownloader.DownloadAsync(new MapPackageDownloadRequest
        {
            MapName = "arena1",
            FileName = "arena1.pk3",
            DownloadUrl = $"{server.BaseUrl}/arena1.pk3",
            DestinationDirectory = destDir,
            ExpectedSha256 = sha,
            AllowUnsafeLoopbackHttpForTests = true,
        });

        Assert.False(result.Success);
        Assert.Contains("ZIP", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(destDir, "arena1.pk3")));
        Assert.Empty(Directory.GetFiles(destDir, "*.part"));
    }

    [Theory]
    [InlineData("../evil.bsp")]
    [InlineData("maps/../../evil.bsp")]
    [InlineData("/etc/passwd")]
    [InlineData("\\windows\\system.ini")]
    [InlineData("C:\\evil.bsp")]
    [InlineData("C:evil.bsp")]
    public async Task DownloadAsync_ZipPathTraversal_RejectedAndPartDeleted(string maliciousEntry)
    {
        byte[] pk3Bytes = BuildZipBytes(
            ("maps/testarena.bsp", Encoding.ASCII.GetBytes("IBSP1234")),
            (maliciousEntry, Encoding.ASCII.GetBytes("pwn")));

        using var server = new LoopbackHttpServer((stream, _) =>
            WriteHttpResponseAsync(stream, 200, "OK", pk3Bytes, sendContentLength: true));

        string destDir = Path.Combine(_tempRoot, "maps-traversal-" + Guid.NewGuid().ToString("N")[..6]);
        var result = await MapPackageDownloader.DownloadAsync(new MapPackageDownloadRequest
        {
            MapName = "testarena",
            FileName = "testarena.pk3",
            DownloadUrl = $"{server.BaseUrl}/testarena.pk3",
            DestinationDirectory = destDir,
            AllowUnsafeLoopbackHttpForTests = true,
        });

        Assert.False(result.Success);
        Assert.False(File.Exists(Path.Combine(destDir, "testarena.pk3")));
        Assert.Empty(Directory.GetFiles(destDir, "*.part"));
    }

    [Fact]
    public async Task DownloadAsync_ZipSymlink_RejectedAndPartDeleted()
    {
        byte[] pk3Bytes = BuildZipBytesWithAttributes(
            ("maps/testarena.bsp", Encoding.ASCII.GetBytes("IBSP1234"), 0),
            ("maps/link.txt", Encoding.ASCII.GetBytes("/etc/passwd"), unchecked((int)(0xA1FFu << 16))));

        using var server = new LoopbackHttpServer((stream, _) =>
            WriteHttpResponseAsync(stream, 200, "OK", pk3Bytes, sendContentLength: true));

        string destDir = Path.Combine(_tempRoot, "maps-symlink");
        var result = await MapPackageDownloader.DownloadAsync(new MapPackageDownloadRequest
        {
            MapName = "testarena",
            FileName = "testarena.pk3",
            DownloadUrl = $"{server.BaseUrl}/testarena.pk3",
            DestinationDirectory = destDir,
            AllowUnsafeLoopbackHttpForTests = true,
        });

        Assert.False(result.Success);
        Assert.Contains("symbolic link", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(destDir, "testarena.pk3")));
        Assert.Empty(Directory.GetFiles(destDir, "*.part"));
    }

    [Fact]
    public async Task DownloadAsync_MissingTargetMap_RejectedAndPartDeleted()
    {
        byte[] pk3Bytes = BuildZipBytes(("maps/different_map.bsp", Encoding.ASCII.GetBytes("IBSP1234")));

        using var server = new LoopbackHttpServer((stream, _) =>
            WriteHttpResponseAsync(stream, 200, "OK", pk3Bytes, sendContentLength: true));

        string destDir = Path.Combine(_tempRoot, "maps-missingbsp");
        var result = await MapPackageDownloader.DownloadAsync(new MapPackageDownloadRequest
        {
            MapName = "wanted_map",
            FileName = "wanted_map.pk3",
            DownloadUrl = $"{server.BaseUrl}/wanted_map.pk3",
            DestinationDirectory = destDir,
            AllowUnsafeLoopbackHttpForTests = true,
        });

        Assert.False(result.Success);
        Assert.Contains("maps/wanted_map.bsp", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(destDir, "wanted_map.pk3")));
        Assert.Empty(Directory.GetFiles(destDir, "*.part"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadAsync_OversizedStream_RejectedAndPartDeleted(bool sendContentLength)
    {
        byte[] bigPayload = new byte[16 * 1024];
        new Random(42).NextBytes(bigPayload);

        using var server = new LoopbackHttpServer((stream, _) =>
            WriteHttpResponseAsync(stream, 200, "OK", bigPayload, sendContentLength: sendContentLength, chunkSize: 4096));

        string destDir = Path.Combine(_tempRoot, "maps-oversize-" + sendContentLength);
        var result = await MapPackageDownloader.DownloadAsync(new MapPackageDownloadRequest
        {
            MapName = "arena1",
            FileName = "arena1.pk3",
            DownloadUrl = $"{server.BaseUrl}/arena1.pk3",
            DestinationDirectory = destDir,
            MaxBytes = 4096,
            AllowUnsafeLoopbackHttpForTests = true,
        });

        Assert.False(result.Success);
        Assert.Contains("maximum allowed", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(destDir, "arena1.pk3")));
        Assert.Empty(Directory.GetFiles(destDir, "*.part"));
    }

    [Theory]
    [InlineData("http://maps.example.org/test.pk3")]
    [InlineData("ftp://maps.example.org/test.pk3")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:secret@maps.example.org/test.pk3")]
    [InlineData("https://127.0.0.1/test.pk3")]
    [InlineData("https://[::1]/test.pk3")]
    [InlineData("https://localhost/test.pk3")]
    [InlineData("https://10.0.0.5/test.pk3")]
    [InlineData("https://172.16.1.2/test.pk3")]
    [InlineData("https://192.168.1.1/test.pk3")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://100.64.0.1/test.pk3")]
    [InlineData("https://[fc00::1]/test.pk3")]
    public async Task DownloadAsync_DisallowedUrls_RejectedInProductionMode(string badUrl)
    {
        string destDir = Path.Combine(_tempRoot, "maps-badurl");
        var result = await MapPackageDownloader.DownloadAsync(new MapPackageDownloadRequest
        {
            MapName = "test",
            FileName = "test.pk3",
            DownloadUrl = badUrl,
            DestinationDirectory = destDir,
            AllowUnsafeLoopbackHttpForTests = false,
        });

        Assert.False(result.Success);
        Assert.Contains("URL blocked", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("../evil.pk3")]
    [InlineData("sub/map.pk3")]
    [InlineData("map.txt")]
    [InlineData(".pk3")]
    [InlineData("")]
    public async Task DownloadAsync_UnsafeFileName_Rejected(string badFileName)
    {
        string destDir = Path.Combine(_tempRoot, "maps-badname");
        var result = await MapPackageDownloader.DownloadAsync(new MapPackageDownloadRequest
        {
            MapName = "test",
            FileName = badFileName,
            DownloadUrl = "https://maps.example.org/test.pk3",
            DestinationDirectory = destDir,
        });

        Assert.False(result.Success);
        Assert.Contains("unsafe package file name", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DownloadAsync_RedirectToDisallowedScheme_Rejected()
    {
        using var server = new LoopbackHttpServer((stream, _) =>
            WriteRedirectResponseAsync(stream, "file:///etc/passwd"));

        string destDir = Path.Combine(_tempRoot, "maps-badredir");
        var result = await MapPackageDownloader.DownloadAsync(new MapPackageDownloadRequest
        {
            MapName = "test",
            FileName = "test.pk3",
            DownloadUrl = $"{server.BaseUrl}/test.pk3",
            DestinationDirectory = destDir,
            AllowUnsafeLoopbackHttpForTests = true,
        });

        Assert.False(result.Success);
        Assert.Contains("redirect URL blocked", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    //  Conductor catalog fallback
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LookupFromConductorAsync_FindsMatchingPackageWithDownloadUrlAndSha256()
    {
        string sha = new string('a', 64);
        var handler = new StubHttpHandler(req =>
        {
            string path = req.RequestUri!.PathAndQuery;
            if (path.StartsWith("/api/v1/servers?", StringComparison.Ordinal))
            {
                return JsonResponse(new ServerListResponse
                {
                    GeneratedAt = DateTimeOffset.UtcNow,
                    Servers =
                    [
                        new ServerListEntry
                        {
                            ServerId = "srv-1",
                            Address = "203.0.113.10",
                            Port = 26000,
                            Hostname = "Test Server",
                            Map = "neon_arena",
                            Gametype = "dm",
                            Players = 2,
                            Bots = 0,
                            MaxPlayers = 16,
                            GameVersion = "0.1.0",
                            NetProtocol = 209069702,
                            VerifiedAt = DateTimeOffset.UtcNow,
                            MapCatalogHash = new string('b', 64),
                        },
                    ],
                });
            }
            if (path == "/api/v1/servers/srv-1/catalog")
            {
                return JsonResponse(new ServerCatalogResponse
                {
                    ServerId = "srv-1",
                    CatalogHash = new string('b', 64),
                    ReportedAt = DateTimeOffset.UtcNow,
                    Packages =
                    [
                        new ServerCatalogEntry
                        {
                            PackageSha256 = sha,
                            Name = "map-neon_arena.pk3",
                            SizeBytes = 123456,
                            Title = "Neon Arena",
                        },
                    ],
                });
            }
            if (path == $"/api/v1/catalog/{sha}")
            {
                return JsonResponse(new CatalogPackageResponse
                {
                    PackageSha256 = sha,
                    SizeBytes = 123456,
                    Title = "Neon Arena",
                    DownloadUrl = "https://maps.example.org/map-neon_arena.pk3",
                    Mapinfo = new Dictionary<string, string> { ["maps"] = "neon_arena" },
                });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        MapPackageInfo? found = await MapPackageDownloader.LookupFromConductorAsync(
            "https://conductor.example.org",
            "neon_arena",
            "203.0.113.10",
            26000,
            CancellationToken.None,
            handlerOverride: handler);

        Assert.NotNull(found);
        Assert.Equal("neon_arena", found!.MapName);
        Assert.Equal("map-neon_arena.pk3", found.FileName);
        Assert.Equal(sha, found.Sha256);
        Assert.Equal(123456, found.SizeBytes);
        Assert.Equal("https://maps.example.org/map-neon_arena.pk3", found.DownloadUrl);
    }

    // -------------------------------------------------------------------------
    //  Server-side active map resolver & off-thread hash cache
    // -------------------------------------------------------------------------

    [Fact]
    public async Task MapPackageResolver_ResolvesPk3OffThreadAndCachesByFileStamp()
    {
        MapPackageHashCache.ClearForTests();

        string mapsDir = Path.Combine(_tempRoot, "server-data", "maps");
        Directory.CreateDirectory(mapsDir);
        string pk3Path = Path.Combine(mapsDir, "custom_dm.pk3");
        byte[] pk3Bytes = BuildZipBytes(("maps/custom_dm.bsp", Encoding.ASCII.GetBytes("IBSP_RESOLVE_TEST")));
        await File.WriteAllBytesAsync(pk3Path, pk3Bytes);
        string expectedSha = Sha256Hex(pk3Bytes);

        using var vfs = new VirtualFileSystem();
        vfs.MountContentRoot(Path.Combine(_tempRoot, "server-data"));

        using var resolver1 = new MapPackageResolver(_ => { });
        resolver1.BeginResolve(vfs, "custom_dm", svMasterCatalogUrl: "", svCurlDefaultUrl: "https://maps.example.org/packs/");

        // Wait up to 3s for background hash worker to finish.
        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (resolver1.Current is null && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.NotNull(resolver1.Current);
        Assert.Equal("custom_dm", resolver1.Current!.MapName);
        Assert.Equal("custom_dm.pk3", resolver1.Current.FileName);
        Assert.Equal(expectedSha, resolver1.Current.Sha256);
        Assert.Equal(pk3Bytes.Length, resolver1.Current.SizeBytes);
        Assert.Equal("https://maps.example.org/packs/custom_dm.pk3", resolver1.Current.DownloadUrl);

        // Second resolver on the same unchanged file must hit MapPackageHashCache synchronously (instant!).
        using var resolver2 = new MapPackageResolver(_ => { });
        resolver2.BeginResolve(vfs, "custom_dm", svMasterCatalogUrl: "https://cdn.example.org", svCurlDefaultUrl: "https://ignored.example.org");
        Assert.NotNull(resolver2.Current);
        Assert.Equal(expectedSha, resolver2.Current!.Sha256);
        Assert.Equal("https://cdn.example.org/custom_dm.pk3", resolver2.Current.DownloadUrl);

        // Invalid HTTP (non-HTTPS) base URL must not advertise a package.
        using var resolver3 = new MapPackageResolver(_ => { });
        resolver3.BeginResolve(vfs, "custom_dm", svMasterCatalogUrl: "http://maps.example.org", svCurlDefaultUrl: "");
        Assert.Null(resolver3.Current);
    }

    // -------------------------------------------------------------------------
    //  Handshake & wire backwards compatibility
    // -------------------------------------------------------------------------

    [Fact]
    public void HandshakeAndWire_OldClientToNewServer_IsBackwardsCompatible()
    {
        // Case 1: Very old client that wrote no ClientFeatures byte at all.
        var w1 = new BitWriter();
        HandshakeWire.WriteIntent(w1, JoinIntent.Play);
        var r1 = new BitReader(w1.WrittenSpan);
        Assert.Equal(JoinIntent.Play, HandshakeWire.ReadIntent(ref r1));
        var features1 = HandshakeWire.ReadClientFeatures(ref r1);
        Assert.Equal(HandshakeWire.ClientFeatures.None, features1);
        Assert.False((features1 & HandshakeWire.ClientFeatures.MapPackageInfo) != 0);

        // Case 2: 501daeb9 client that wrote only ClientFeatures.RelayTimeline (bit 0).
        var w2 = new BitWriter();
        HandshakeWire.WriteIntent(w2, JoinIntent.Spectate);
        HandshakeWire.WriteClientFeatures(w2, HandshakeWire.ClientFeatures.RelayTimeline);
        var r2 = new BitReader(w2.WrittenSpan);
        Assert.Equal(JoinIntent.Spectate, HandshakeWire.ReadIntent(ref r2));
        var features2 = HandshakeWire.ReadClientFeatures(ref r2);
        Assert.Equal(HandshakeWire.ClientFeatures.RelayTimeline, features2);
        Assert.False((features2 & HandshakeWire.ClientFeatures.MapPackageInfo) != 0);
    }

    [Fact]
    public void HandshakeAndWire_NewClientToOldServer_UnknownFeatureBitIgnoredCleanly()
    {
        // New client writes RelayTimeline | MapPackageInfo (value 3).
        var w = new BitWriter();
        HandshakeWire.WriteIntent(w, JoinIntent.Play);
        HandshakeWire.WriteClientFeatures(w,
            HandshakeWire.ClientFeatures.RelayTimeline | HandshakeWire.ClientFeatures.MapPackageInfo);

        // Simulate 501daeb9 server reading features with its original bitmask (bit 0 only).
        var r = new BitReader(w.WrittenSpan);
        Assert.Equal(JoinIntent.Play, HandshakeWire.ReadIntent(ref r));
        int rawByte = r.ReadByte();
        Assert.False(r.BadRead);
        var oldServerDecoded = (HandshakeWire.ClientFeatures)(rawByte & (int)HandshakeWire.ClientFeatures.RelayTimeline);
        Assert.Equal(HandshakeWire.ClientFeatures.RelayTimeline, oldServerDecoded);
    }

    [Fact]
    public void HandshakeAndWire_NewToNew_RoundtripsAndRejectsMalformed()
    {
        var original = new MapPackageInfo(
            MapName: "stormkeep_pro",
            FileName: "map-stormkeep_pro_v2.pk3",
            Sha256: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            SizeBytes: 162L * 1024 * 1024 + 777,
            DownloadUrl: "https://maps.vortexfps.org/map-stormkeep_pro_v2.pk3");

        var w = new BitWriter();
        MapPackageWire.WritePacket(w, original);
        // Append trailing future-version bytes to verify forward-compatible decoding.
        w.WriteString("future-optional-field");

        MapPackageInfo? decoded = MapPackageWire.ReadPacket(w.WrittenSpan);
        Assert.NotNull(decoded);
        Assert.Equal(original, decoded);

        // Rejects non-HTTPS download URL on the wire.
        var badUrlW = new BitWriter();
        MapPackageWire.WritePacket(badUrlW, original with { DownloadUrl = "http://maps.vortexfps.org/a.pk3" });
        Assert.Null(MapPackageWire.ReadPacket(badUrlW.WrittenSpan));

        // Rejects path-traversal filename on the wire.
        var badFileW = new BitWriter();
        MapPackageWire.WritePacket(badFileW, original with { FileName = "../evil.pk3" });
        Assert.Null(MapPackageWire.ReadPacket(badFileW.WrittenSpan));

        // Rejects malformed SHA-256 on the wire.
        var badShaW = new BitWriter();
        MapPackageWire.WritePacket(badShaW, original with { Sha256 = "not-a-sha256" });
        Assert.Null(MapPackageWire.ReadPacket(badShaW.WrittenSpan));

        // Rejects size > MaxPackageBytes on the wire.
        var hugeW = new BitWriter();
        MapPackageWire.WritePacket(hugeW, original with { SizeBytes = MapPackageDownloader.MaxPackageBytes + 1 });
        Assert.Null(MapPackageWire.ReadPacket(hugeW.WrittenSpan));

        // Rejects truncated packet.
        Assert.Null(MapPackageWire.ReadPacket(w.WrittenSpan[..5]));
    }

    // -------------------------------------------------------------------------
    //  Test helpers
    // -------------------------------------------------------------------------

    private static string Sha256Hex(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static byte[] BuildZipBytes(params (string Name, byte[] Content)[] entries)
        => BuildZipBytesWithAttributes(entries.Select(e => (e.Name, e.Content, 0)).ToArray());

    private static byte[] BuildZipBytesWithAttributes(params (string Name, byte[] Content, int ExternalAttrs)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] content, int attrs) in entries)
            {
                ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Fastest);
                if (attrs != 0)
                    entry.ExternalAttributes = attrs;
                using Stream es = entry.Open();
                es.Write(content, 0, content.Length);
            }
        }
        return ms.ToArray();
    }

    private static HttpResponseMessage JsonResponse<T>(T value) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(value, AnnounceProtocol.Json),
                Encoding.UTF8,
                "application/json"),
        };

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        byte[] body,
        bool sendContentLength,
        int chunkSize = 0)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        if (sendContentLength)
            sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes);

        if (chunkSize <= 0 || chunkSize >= body.Length)
        {
            await stream.WriteAsync(body);
        }
        else
        {
            for (int off = 0; off < body.Length; off += chunkSize)
            {
                int len = Math.Min(chunkSize, body.Length - off);
                await stream.WriteAsync(body.AsMemory(off, len));
                await stream.FlushAsync();
            }
        }
        await stream.FlushAsync();
    }

    private static async Task WriteRedirectResponseAsync(NetworkStream stream, string location)
    {
        string resp = $"HTTP/1.1 302 Found\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(resp));
        await stream.FlushAsync();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class LoopbackHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public string BaseUrl { get; }

        public LoopbackHttpServer(Func<NetworkStream, string, Task> handler)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _acceptLoop = Task.Run(() => ServeAsync(handler, _cts.Token));
        }

        private async Task ServeAsync(Func<NetworkStream, string, Task> handler, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(ct); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (NetworkStream stream = client.GetStream())
                    {
                        byte[] buf = new byte[4096];
                        int total = 0;
                        string reqText = "";
                        while (total < buf.Length)
                        {
                            int n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct);
                            if (n <= 0) break;
                            total += n;
                            reqText = Encoding.ASCII.GetString(buf, 0, total);
                            if (reqText.Contains("\r\n\r\n", StringComparison.Ordinal))
                                break;
                        }
                        try { await handler(stream, reqText); }
                        catch { /* client disconnected early (e.g. oversize abort) */ }
                    }
                }, ct);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _cts.Dispose();
        }
    }
}
