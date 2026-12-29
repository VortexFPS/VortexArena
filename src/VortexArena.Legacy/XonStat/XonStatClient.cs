// Async, Godot-free HTTP client for the XonStat REST/JSON and signed PlayerDetail API
// (default base URL: https://stats.xonotic.org). Supports injectable HttpMessageHandler for
// zero-network deterministic unit tests, defensive System.Text.Json parsing across real XonStat
// response shapes, d0_blind_id detached signing for POST /player/me, and thread-safe TTL caching.
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using VortexArena.Legacy.Crypto;
using VortexArena.Legacy.Downloads;

namespace VortexArena.Legacy.XonStat;

/// <summary>
/// Comprehensive async client for XonStat (<c>https://stats.xonotic.org</c> or custom instances).
/// Safe to share across UI panels and background fetches; all network/parse errors return
/// <see cref="XonStatResult{T}.Fail"/> rather than throwing (except explicit caller cancellation).
/// </summary>
public sealed class XonStatClient : IDisposable
{
    public const string DefaultBaseUrl = "https://stats.xonotic.org";

    private sealed record CacheEntry(object Value, DateTimeOffset ExpiresAt);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly LegacyIdentityStore? _identityStore;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private bool _disposed;

    public string BaseUrl { get; }
    public TimeSpan CacheTtl { get; set; }

    public XonStatClient(
        string baseUrl = DefaultBaseUrl,
        HttpMessageHandler? handler = null,
        LegacyIdentityStore? identityStore = null,
        TimeSpan? cacheTtl = null,
        TimeSpan? timeout = null,
        Func<DateTimeOffset>? clock = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new ArgumentException("Base URL must not be empty.", nameof(baseUrl));
        BaseUrl = baseUrl.Trim().TrimEnd('/');
        _identityStore = identityStore;
        CacheTtl = cacheTtl ?? TimeSpan.FromMinutes(5);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

        if (handler is not null)
        {
            _http = new HttpClient(handler, disposeHandler: false);
            _ownsHttp = true;
        }
        else
        {
            _http = new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
                UseCookies = false,
            }, disposeHandler: true);
            _ownsHttp = true;
        }

        _http.Timeout = timeout ?? TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", LegacyUserAgent.Default);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain;q=0.8");
    }

    /// <summary>Clears all cached XonStat responses.</summary>
    public void ClearCache() => _cache.Clear();

    // ============================================================================================
    //  Public API Endpoints
    // ============================================================================================

    /// <summary>
    /// Fetches the local player's full XonStat profile.
    /// Uses a signed <c>POST /player/me</c> with <c>X-D0-Blind-ID-Detached-Signature</c> when a private
    /// identity key is available in the store, and falls back to <c>/skill</c> or <c>/players.json</c>
    /// hashkey lookup + <c>GET /player/{id}.json</c>.
    /// </summary>
    public Task<XonStatResult<XonStatPlayerProfile>> GetMyProfileAsync(
        string? cryptoIdfp = null,
        CancellationToken ct = default) =>
        GetMyProfileAsync(cryptoIdfp, keySlot: 0, ct);

    /// <summary>Overload of <see cref="GetMyProfileAsync(string?, CancellationToken)"/> selecting a specific key slot.</summary>
    public async Task<XonStatResult<XonStatPlayerProfile>> GetMyProfileAsync(
        string? cryptoIdfp,
        int keySlot,
        CancellationToken ct = default)
    {
        string? resolvedIdfp = !string.IsNullOrWhiteSpace(cryptoIdfp)
            ? cryptoIdfp.Trim()
            : _identityStore?.GetMyIdFp(keySlot);
        if (string.IsNullOrWhiteSpace(resolvedIdfp))
            resolvedIdfp = null;

        string cacheKey = $"me:{keySlot}:{resolvedIdfp ?? ""}";
        if (TryGetCached<XonStatPlayerProfile>(cacheKey, out var cached))
            return XonStatResult<XonStatPlayerProfile>.Ok(cached!, fromCache: true);

        // 1) Signed POST /player/me when private key exists in IdentityStore.
        if (_identityStore?.GetIdentity(keySlot) is { } identity)
        {
            string bodyText = "V 1\nR VortexArena\n";
            byte[] bodyBytes = Encoding.UTF8.GetBytes(bodyText);
            string sig = D0BlindId.SignDetached(identity, bodyBytes);

            var postResult = await SendTextAsync(
                HttpMethod.Post,
                $"{BaseUrl}/player/me",
                bodyBytes,
                "text/plain",
                sig,
                ct,
                accept: "text/plain, application/json;q=0.8").ConfigureAwait(false);

            if (postResult.IsSuccess && postResult.Value is { } rawReply)
            {
                XonStatPlayerProfile? parsed = ParsePlayerMeResponse(rawReply, identity.Fingerprint);
                if (parsed is not null)
                {
                    // If /player/me returned a player_id without full JSON weapons/recent games, enrich from /player/{id}.
                    if (parsed.PlayerId > 0 && parsed.Weapons.Count == 0 && parsed.RecentGames.Count == 0)
                    {
                        var full = await GetPlayerAsync(parsed.PlayerId, ct).ConfigureAwait(false);
                        if (full.IsSuccess && full.Value is not null)
                        {
                            XonStatPlayerProfile enriched = WithCryptoIdFp(full.Value, identity.Fingerprint);
                            SetCached(cacheKey, enriched);
                            return XonStatResult<XonStatPlayerProfile>.Ok(enriched);
                        }
                    }

                    SetCached(cacheKey, parsed);
                    return XonStatResult<XonStatPlayerProfile>.Ok(parsed);
                }
            }
        }

        // 2) Fallback: resolve player_id by crypto_idfp via /skill or /players?hashkey=...
        if (resolvedIdfp is null)
            return XonStatResult<XonStatPlayerProfile>.Fail("No player identity fingerprint (crypto_idfp) or local d0_blind_id key is available.");

        int? resolvedPlayerId = null;

        var skillResult = await GetPlayerSkillAsync("overall", resolvedIdfp, ct).ConfigureAwait(false);
        if (skillResult.IsSuccess && skillResult.Value is { Count: > 0 } entries)
            resolvedPlayerId = entries.FirstOrDefault(e => e.PlayerId > 0)?.PlayerId;

        if (!resolvedPlayerId.HasValue)
        {
            var dmSkill = await GetPlayerSkillAsync("dm", resolvedIdfp, ct).ConfigureAwait(false);
            if (dmSkill.IsSuccess && dmSkill.Value is { Count: > 0 } dmEntries)
                resolvedPlayerId = dmEntries.FirstOrDefault(e => e.PlayerId > 0)?.PlayerId;
        }

        if (!resolvedPlayerId.HasValue)
        {
            var anySkill = await GetPlayerSkillAsync("", resolvedIdfp, ct).ConfigureAwait(false);
            if (anySkill.IsSuccess && anySkill.Value is { Count: > 0 } anyEntries)
                resolvedPlayerId = anyEntries.FirstOrDefault(e => e.PlayerId > 0)?.PlayerId;
        }

        if (!resolvedPlayerId.HasValue)
        {
            string escaped = Uri.EscapeDataString(resolvedIdfp);
            foreach (string lookupUrl in new[] { $"{BaseUrl}/players?hashkey={escaped}", $"{BaseUrl}/players.json?hashkey={escaped}" })
            {
                var lookup = await SendJsonAsync(lookupUrl, ct).ConfigureAwait(false);
                if (lookup.IsSuccess && lookup.Value is { } doc)
                {
                    using (doc)
                    {
                        var players = ParsePlayerList(doc.RootElement);
                        if (players.Count > 0 && players[0].PlayerId > 0)
                        {
                            resolvedPlayerId = players[0].PlayerId;
                            break;
                        }
                    }
                }
            }
        }

        if (!resolvedPlayerId.HasValue)
            return XonStatResult<XonStatPlayerProfile>.Fail("Could not resolve XonStat player profile for this cryptographic identity.", 404);

        var profile = await GetPlayerAsync(resolvedPlayerId.Value, ct).ConfigureAwait(false);
        if (!profile.IsSuccess || profile.Value is null)
            return profile;

        XonStatPlayerProfile finalProfile = WithCryptoIdFp(profile.Value, resolvedIdfp);
        SetCached(cacheKey, finalProfile);
        return XonStatResult<XonStatPlayerProfile>.Ok(finalProfile);
    }

    /// <summary>Fetches a player profile from <c>GET /player/{playerId}</c> (with legacy <c>.json</c> fallback)
    /// and enriches ratings, weapons, and recent games from the xonstat-go sub-endpoints when omitted.</summary>
    public async Task<XonStatResult<XonStatPlayerProfile>> GetPlayerAsync(int playerId, CancellationToken ct = default)
    {
        if (playerId <= 0)
            return XonStatResult<XonStatPlayerProfile>.Fail("Player ID must be positive.", 400);

        string idStr = playerId.ToString(CultureInfo.InvariantCulture);
        string cacheKey = $"player:{idStr}";
        if (TryGetCached<XonStatPlayerProfile>(cacheKey, out var cached))
            return XonStatResult<XonStatPlayerProfile>.Ok(cached!, fromCache: true);

        string primaryUrl = $"{BaseUrl}/player/{idStr}";
        string legacyUrl = $"{BaseUrl}/player/{idStr}.json";

        var fetched = await SendJsonWithFallbackAsync(new[] { primaryUrl, legacyUrl }, ct).ConfigureAwait(false);
        if (!fetched.IsSuccess || fetched.Value.Doc is null)
            return XonStatResult<XonStatPlayerProfile>.Fail(fetched.ErrorMessage ?? "Request failed.", fetched.HttpStatusCode);

        XonStatPlayerProfile profile;
        using (fetched.Value.Doc)
        {
            try
            {
                profile = ParsePlayerProfile(fetched.Value.Doc.RootElement, playerId);
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
            {
                return XonStatResult<XonStatPlayerProfile>.Fail($"Failed to parse XonStat response: {e.Message}", fetched.HttpStatusCode);
            }
        }

        // Live xonstat-go splits skill ratings, weapons, and recent games onto sub-endpoints rather than inlining them.
        bool fromModernRoute = string.Equals(fetched.Value.Url, primaryUrl, StringComparison.Ordinal);
        if (fromModernRoute)
            profile = await EnrichModernPlayerProfileAsync(profile, idStr, ct).ConfigureAwait(false);

        SetCached(cacheKey, profile);
        return XonStatResult<XonStatPlayerProfile>.Ok(profile, fromCache: false, httpStatusCode: fetched.HttpStatusCode);
    }

    private async Task<XonStatPlayerProfile> EnrichModernPlayerProfileAsync(
        XonStatPlayerProfile profile,
        string idStr,
        CancellationToken ct)
    {
        IReadOnlyList<XonStatGametypeStats> gametypes = profile.Gametypes;
        IReadOnlyList<XonStatWeaponStats> weapons = profile.Weapons;
        IReadOnlyList<XonStatGameSummary> recentGames = profile.RecentGames;

        bool needsSkills = gametypes.All(g => g.Elo is null && g.Glicko is null && g.SkillMu is null);
        Task<XonStatResult<JsonDocument>>? skillTask = needsSkills
            ? SendJsonAsync($"{BaseUrl}/player/{idStr}/skill", ct)
            : null;
        Task<XonStatResult<JsonDocument>>? weaponsTask = weapons.Count == 0
            ? SendJsonAsync($"{BaseUrl}/player/{idStr}/weapons", ct)
            : null;
        Task<XonStatResult<JsonDocument>>? gamesTask = recentGames.Count == 0
            ? SendJsonAsync($"{BaseUrl}/games?player_id={idStr}", ct)
            : null;

        if (skillTask is not null)
        {
            var skillRes = await skillTask.ConfigureAwait(false);
            if (skillRes.IsSuccess && skillRes.Value is { } sdoc)
            {
                using (sdoc)
                {
                    var skills = ParseSkillList(sdoc.RootElement, "overall");
                    if (skills.Count > 0)
                        gametypes = MergeSkillsIntoGametypes(gametypes, skills);
                }
            }
        }

        if (weaponsTask is not null)
        {
            var weapRes = await weaponsTask.ConfigureAwait(false);
            if (weapRes.IsSuccess && weapRes.Value is { } wdoc)
            {
                using (wdoc)
                {
                    var parsedWeapons = ParsePlayerWeaponsEndpoint(wdoc.RootElement);
                    if (parsedWeapons.Count > 0)
                        weapons = parsedWeapons;
                }
            }
        }

        if (gamesTask is not null)
        {
            var gamesRes = await gamesTask.ConfigureAwait(false);
            if (gamesRes.IsSuccess && gamesRes.Value is { } gdoc)
            {
                using (gdoc)
                {
                    var parsedGames = ParseGameList(gdoc.RootElement);
                    if (parsedGames.Count > 0)
                        recentGames = parsedGames;
                }
            }
        }

        if (ReferenceEquals(gametypes, profile.Gametypes)
            && ReferenceEquals(weapons, profile.Weapons)
            && ReferenceEquals(recentGames, profile.RecentGames))
        {
            return profile;
        }

        return new XonStatPlayerProfile
        {
            PlayerId = profile.PlayerId,
            Nick = profile.Nick,
            StrippedNick = profile.StrippedNick,
            CryptoIdFp = profile.CryptoIdFp,
            JoinedDate = profile.JoinedDate,
            ActiveInd = profile.ActiveInd,
            Overall = profile.Overall,
            Gametypes = gametypes,
            Weapons = weapons,
            RecentGames = recentGames,
            TopMaps = profile.TopMaps,
        };
    }

    /// <summary>Searches players by nickname via <c>GET /players?nick=...</c> (with legacy <c>/players.json</c> fallback).</summary>
    public async Task<XonStatResult<IReadOnlyList<XonStatPlayerSummary>>> SearchPlayersAsync(
        string query,
        int page = 1,
        CancellationToken ct = default)
    {
        int safePage = Math.Max(1, page);
        string pageStr = safePage.ToString(CultureInfo.InvariantCulture);
        string trimmed = (query ?? "").Trim();
        string modernUrl = trimmed.Length == 0
            ? (safePage == 1 ? $"{BaseUrl}/players" : $"{BaseUrl}/players?page={pageStr}")
            : (safePage == 1
                ? $"{BaseUrl}/players?nick={Uri.EscapeDataString(trimmed)}"
                : $"{BaseUrl}/players?nick={Uri.EscapeDataString(trimmed)}&page={pageStr}");
        string legacyUrl = trimmed.Length == 0
            ? $"{BaseUrl}/players.json?page={pageStr}"
            : $"{BaseUrl}/players.json?nick={Uri.EscapeDataString(trimmed)}&page={pageStr}";

        return await GetJsonCachedWithFallbackAsync(
            $"players:{trimmed}:{pageStr}",
            new[] { modernUrl, legacyUrl },
            doc => ParsePlayerList(doc.RootElement),
            ct).ConfigureAwait(false);
    }

    /// <summary>Fetches recent games from <c>GET /games</c> (xonstat-go) with legacy <c>.json</c> fallback.</summary>
    public async Task<XonStatResult<IReadOnlyList<XonStatGameSummary>>> GetGamesAsync(
        string? gametype = null,
        int? playerId = null,
        int? mapId = null,
        int? serverId = null,
        int page = 1,
        CancellationToken ct = default)
    {
        int safePage = Math.Max(1, page);
        string pageStr = safePage.ToString(CultureInfo.InvariantCulture);

        var modernParams = new List<string>();
        if (!string.IsNullOrWhiteSpace(gametype))
            modernParams.Add($"game_type_cd={Uri.EscapeDataString(gametype.Trim().ToLowerInvariant())}");
        if (playerId is > 0)
            modernParams.Add($"player_id={playerId.Value.ToString(CultureInfo.InvariantCulture)}");
        if (mapId is > 0)
            modernParams.Add($"map_id={mapId.Value.ToString(CultureInfo.InvariantCulture)}");
        if (serverId is > 0)
            modernParams.Add($"server_id={serverId.Value.ToString(CultureInfo.InvariantCulture)}");
        if (safePage > 1)
            modernParams.Add($"page={pageStr}");
        string modernUrl = modernParams.Count > 0
            ? $"{BaseUrl}/games?{string.Join("&", modernParams)}"
            : $"{BaseUrl}/games";

        var legacyParams = new List<string> { $"page={pageStr}" };
        if (!string.IsNullOrWhiteSpace(gametype))
            legacyParams.Add($"type={Uri.EscapeDataString(gametype.Trim().ToLowerInvariant())}");
        if (mapId is > 0)
            legacyParams.Add($"map_id={mapId.Value.ToString(CultureInfo.InvariantCulture)}");
        if (serverId is > 0)
            legacyParams.Add($"server_id={serverId.Value.ToString(CultureInfo.InvariantCulture)}");
        string legacyPath = playerId is > 0
            ? $"/player/{playerId.Value.ToString(CultureInfo.InvariantCulture)}/games.json"
            : "/games.json";
        string legacyUrl = $"{BaseUrl}{legacyPath}?{string.Join("&", legacyParams)}";

        string cacheKey = $"games:{gametype ?? ""}:{playerId}:{mapId}:{serverId}:{pageStr}";
        return await GetJsonCachedWithFallbackAsync(
            cacheKey,
            new[] { modernUrl, legacyUrl },
            doc => ParseGameList(doc.RootElement),
            ct).ConfigureAwait(false);
    }

    /// <summary>Fetches full match metadata, team scores, and scoreboard from <c>GET /game/{gameId}</c>
    /// (with legacy <c>.json</c> fallback and <c>/game/{gameId}/weapons</c> enrichment).</summary>
    public async Task<XonStatResult<XonStatGameDetail>> GetGameDetailAsync(int gameId, CancellationToken ct = default)
    {
        if (gameId <= 0)
            return XonStatResult<XonStatGameDetail>.Fail("Game ID must be positive.", 400);

        string idStr = gameId.ToString(CultureInfo.InvariantCulture);
        string cacheKey = $"game:{idStr}";
        if (TryGetCached<XonStatGameDetail>(cacheKey, out var cached))
            return XonStatResult<XonStatGameDetail>.Ok(cached!, fromCache: true);

        string primaryUrl = $"{BaseUrl}/game/{idStr}";
        string legacyUrl = $"{BaseUrl}/game/{idStr}.json";

        var fetched = await SendJsonWithFallbackAsync(new[] { primaryUrl, legacyUrl }, ct).ConfigureAwait(false);
        if (!fetched.IsSuccess || fetched.Value.Doc is null)
            return XonStatResult<XonStatGameDetail>.Fail(fetched.ErrorMessage ?? "Request failed.", fetched.HttpStatusCode);

        XonStatGameDetail detail;
        using (fetched.Value.Doc)
        {
            try
            {
                detail = ParseGameDetail(fetched.Value.Doc.RootElement, gameId);
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
            {
                return XonStatResult<XonStatGameDetail>.Fail($"Failed to parse XonStat response: {e.Message}", fetched.HttpStatusCode);
            }
        }

        // Enrich per-player weapon stats from /game/{id}/weapons when modern /game/{id} omitted them.
        if (string.Equals(fetched.Value.Url, primaryUrl, StringComparison.Ordinal)
            && detail.Players.Count > 0
            && detail.Players.All(p => p.Weapons.Count == 0))
        {
            var weapRes = await SendJsonAsync($"{BaseUrl}/game/{idStr}/weapons", ct).ConfigureAwait(false);
            if (weapRes.IsSuccess && weapRes.Value is { } wdoc)
            {
                using (wdoc)
                {
                    var byPlayer = ParseGameWeaponsEndpoint(wdoc.RootElement);
                    if (byPlayer.Count > 0)
                        detail = AttachGameWeapons(detail, byPlayer);
                }
            }
        }

        SetCached(cacheKey, detail);
        return XonStatResult<XonStatGameDetail>.Ok(detail, fromCache: false, httpStatusCode: fetched.HttpStatusCode);
    }

    /// <summary>Fetches rankings via <c>/ranks/{gametype}</c> / <c>/ranks/{gametype}.json</c>, falling back to
    /// <c>GET /topactive</c> on live xonstat-go instances where per-gametype rank endpoints were removed.</summary>
    public async Task<XonStatResult<IReadOnlyList<XonStatPlayerSummary>>> GetLeaderboardAsync(
        string gametype,
        int page = 1,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gametype))
            return XonStatResult<IReadOnlyList<XonStatPlayerSummary>>.Fail("Gametype must not be empty.", 400);

        int safePage = Math.Max(1, page);
        string pageStr = safePage.ToString(CultureInfo.InvariantCulture);
        string gt = gametype.Trim().ToLowerInvariant();
        string startQuery = safePage > 1 ? $"?start={((safePage - 1) * 20).ToString(CultureInfo.InvariantCulture)}" : "";

        return await GetJsonCachedWithFallbackAsync(
            $"ranks:{gt}:{pageStr}",
            new[]
            {
                $"{BaseUrl}/ranks/{Uri.EscapeDataString(gt)}?page={pageStr}",
                $"{BaseUrl}/ranks/{Uri.EscapeDataString(gt)}.json?page={pageStr}",
                $"{BaseUrl}/topactive{startQuery}",
            },
            doc => ParseLeaderboard(doc.RootElement),
            ct).ConfigureAwait(false);
    }

    /// <summary>Fetches tracked servers from <c>GET /topservers</c> (xonstat-go) with legacy <c>/servers.json</c> fallback.</summary>
    public async Task<XonStatResult<IReadOnlyList<XonStatServerSummary>>> GetServersAsync(
        int page = 1,
        CancellationToken ct = default)
    {
        int safePage = Math.Max(1, page);
        string pageStr = safePage.ToString(CultureInfo.InvariantCulture);
        string startQuery = safePage > 1 ? $"?start={((safePage - 1) * 20).ToString(CultureInfo.InvariantCulture)}" : "";

        return await GetJsonCachedWithFallbackAsync(
            $"servers:{pageStr}",
            new[] { $"{BaseUrl}/topservers{startQuery}", $"{BaseUrl}/servers.json?page={pageStr}" },
            doc => ParseServerList(doc.RootElement),
            ct).ConfigureAwait(false);
    }

    /// <summary>Fetches tracked maps from <c>GET /topmaps</c> (xonstat-go) with legacy <c>/maps.json</c> fallback.</summary>
    public async Task<XonStatResult<IReadOnlyList<XonStatMapSummary>>> GetMapsAsync(
        int page = 1,
        CancellationToken ct = default)
    {
        int safePage = Math.Max(1, page);
        string pageStr = safePage.ToString(CultureInfo.InvariantCulture);
        string startQuery = safePage > 1 ? $"?start={((safePage - 1) * 20).ToString(CultureInfo.InvariantCulture)}" : "";

        return await GetJsonCachedWithFallbackAsync(
            $"maps:{pageStr}",
            new[] { $"{BaseUrl}/topmaps{startQuery}", $"{BaseUrl}/maps.json?page={pageStr}" },
            doc => ParseMapList(doc.RootElement),
            ct).ConfigureAwait(false);
    }

    /// <summary>Fetches player skill ratings from <c>GET /skill?game_type_cd=...&amp;hashkey=...</c>.</summary>
    public async Task<XonStatResult<IReadOnlyList<XonStatSkillEntry>>> GetPlayerSkillAsync(
        string gametype,
        string cryptoIdfp,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cryptoIdfp))
            return XonStatResult<IReadOnlyList<XonStatSkillEntry>>.Fail("Player identity fingerprint (cryptoIdfp) must not be empty.", 400);

        string gt = (gametype ?? "").Trim().ToLowerInvariant();
        string escapedIdfp = Uri.EscapeDataString(cryptoIdfp.Trim());
        string url = gt.Length > 0
            ? $"{BaseUrl}/skill?game_type_cd={Uri.EscapeDataString(gt)}&hashkey={escapedIdfp}"
            : $"{BaseUrl}/skill?hashkey={escapedIdfp}";
        return await GetJsonCachedAsync(url, doc => ParseSkillList(doc.RootElement, gt.Length > 0 ? gt : "overall"), ct).ConfigureAwait(false);
    }

    // ============================================================================================
    //  HTTP & Cache Plumbing
    // ============================================================================================

    private async Task<XonStatResult<T>> GetJsonCachedWithFallbackAsync<T>(
        string cacheKey,
        string[] candidateUrls,
        Func<JsonDocument, T> parser,
        CancellationToken ct)
    {
        if (TryGetCached<T>(cacheKey, out T? cached))
            return XonStatResult<T>.Ok(cached!, fromCache: true);

        var fetched = await SendJsonWithFallbackAsync(candidateUrls, ct).ConfigureAwait(false);
        if (!fetched.IsSuccess || fetched.Value.Doc is null)
            return XonStatResult<T>.Fail(fetched.ErrorMessage ?? "Request failed.", fetched.HttpStatusCode);

        using JsonDocument doc = fetched.Value.Doc;
        try
        {
            T parsed = parser(doc);
            SetCached(cacheKey, parsed!);
            return XonStatResult<T>.Ok(parsed, fromCache: false, httpStatusCode: fetched.HttpStatusCode);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            return XonStatResult<T>.Fail($"Failed to parse XonStat response: {e.Message}", fetched.HttpStatusCode);
        }
    }

    private async Task<XonStatResult<(JsonDocument? Doc, string Url)>> SendJsonWithFallbackAsync(
        string[] candidateUrls,
        CancellationToken ct)
    {
        XonStatResult<JsonDocument>? lastFailure = null;
        for (int i = 0; i < candidateUrls.Length; i++)
        {
            string url = candidateUrls[i];
            var res = await SendJsonAsync(url, ct).ConfigureAwait(false);
            if (res.IsSuccess && res.Value is not null)
                return XonStatResult<(JsonDocument? Doc, string Url)>.Ok((res.Value, url), fromCache: false, httpStatusCode: res.HttpStatusCode);

            lastFailure = res;
            // Only fall back to legacy/alternate routes on HTTP 404 (route moved/renamed).
            if (res.HttpStatusCode != 404)
                break;
        }
        return XonStatResult<(JsonDocument? Doc, string Url)>.Fail(
            lastFailure?.ErrorMessage ?? "XonStat request failed.",
            lastFailure?.HttpStatusCode);
    }

    private async Task<XonStatResult<T>> GetJsonCachedAsync<T>(
        string url,
        Func<JsonDocument, T> parser,
        CancellationToken ct)
    {
        if (TryGetCached<T>(url, out T? cached))
            return XonStatResult<T>.Ok(cached!, fromCache: true);

        var jsonResult = await SendJsonAsync(url, ct).ConfigureAwait(false);
        if (!jsonResult.IsSuccess || jsonResult.Value is null)
            return XonStatResult<T>.Fail(jsonResult.ErrorMessage ?? "Request failed.", jsonResult.HttpStatusCode);

        using JsonDocument doc = jsonResult.Value;
        try
        {
            T parsed = parser(doc);
            SetCached(url, parsed!);
            return XonStatResult<T>.Ok(parsed, fromCache: false, httpStatusCode: jsonResult.HttpStatusCode);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            return XonStatResult<T>.Fail($"Failed to parse XonStat response: {e.Message}", jsonResult.HttpStatusCode);
        }
    }

    private async Task<XonStatResult<JsonDocument>> SendJsonAsync(string url, CancellationToken ct)
    {
        var textResult = await SendTextAsync(HttpMethod.Get, url, null, null, null, ct, accept: "application/json").ConfigureAwait(false);
        if (!textResult.IsSuccess || textResult.Value is null)
            return XonStatResult<JsonDocument>.Fail(textResult.ErrorMessage ?? "HTTP request failed.", textResult.HttpStatusCode);

        string trimmed = textResult.Value.TrimStart();
        if (trimmed.Length == 0)
            return XonStatResult<JsonDocument>.Fail("XonStat returned an empty response body.", textResult.HttpStatusCode);
        if (trimmed[0] == '<')
            return XonStatResult<JsonDocument>.Fail("XonStat returned HTML instead of JSON.", textResult.HttpStatusCode);

        try
        {
            JsonDocument doc = JsonDocument.Parse(textResult.Value);
            return XonStatResult<JsonDocument>.Ok(doc, fromCache: false, httpStatusCode: textResult.HttpStatusCode);
        }
        catch (JsonException e)
        {
            return XonStatResult<JsonDocument>.Fail($"Invalid JSON from XonStat: {e.Message}", textResult.HttpStatusCode);
        }
    }

    private async Task<XonStatResult<string>> SendTextAsync(
        HttpMethod method,
        string url,
        byte[]? body,
        string? contentType,
        string? detachedSignature,
        CancellationToken ct,
        string? accept = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            using var req = new HttpRequestMessage(method, url);
            if (!string.IsNullOrEmpty(accept))
                req.Headers.TryAddWithoutValidation("Accept", accept);
            if (!string.IsNullOrEmpty(detachedSignature))
                req.Headers.TryAddWithoutValidation(D0BlindId.DetachedSignatureHeaderName, detachedSignature);
            if (body is not null)
            {
                req.Content = new ByteArrayContent(body);
                if (!string.IsNullOrEmpty(contentType))
                    req.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }

            using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int status = (int)resp.StatusCode;
            string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                string detail = string.IsNullOrWhiteSpace(resp.ReasonPhrase) ? $"HTTP {status}" : $"HTTP {status} ({resp.ReasonPhrase})";
                return XonStatResult<string>.Fail($"XonStat request failed: {detail}", status);
            }

            return XonStatResult<string>.Ok(text, fromCache: false, httpStatusCode: status);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return XonStatResult<string>.Fail("XonStat request timed out.");
        }
        catch (HttpRequestException e)
        {
            int? status = e.StatusCode.HasValue ? (int)e.StatusCode.Value : null;
            return XonStatResult<string>.Fail($"XonStat network error: {e.Message}", status);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UriFormatException)
        {
            return XonStatResult<string>.Fail($"XonStat request error: {e.Message}");
        }
    }

    private bool TryGetCached<T>(string key, out T? value)
    {
        value = default;
        if (CacheTtl <= TimeSpan.Zero)
            return false;
        if (_cache.TryGetValue(key, out CacheEntry? entry))
        {
            if (_clock() < entry.ExpiresAt && entry.Value is T typed)
            {
                value = typed;
                return true;
            }
            _cache.TryRemove(key, out _);
        }
        return false;
    }

    private void SetCached(string key, object value)
    {
        if (CacheTtl <= TimeSpan.Zero)
            return;
        if (_cache.Count > 512)
            _cache.Clear();
        _cache[key] = new CacheEntry(value, _clock() + CacheTtl);
    }

    // ============================================================================================
    //  Defensive JSON & PlayerDetail V1 Parsers
    // ============================================================================================

    private static XonStatPlayerProfile? ParsePlayerMeResponse(string raw, string idfp)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed[0] == '<')
            return null;

        if (trimmed[0] == '{')
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                return WithCryptoIdFp(ParsePlayerProfile(doc.RootElement, 0), idfp);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // Classic XonStat POST /player/me text/plain V 1 format (common/playerstats.qc PlayerStats_PlayerDetail_Handler):
        //   V 1
        //   P <player_id>
        //   n <nick>
        //   G <gametype>
        //   e <event> <value>
        int playerId = 0;
        string nick = "";
        string currentGt = "overall";
        var perGt = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawLine in trimmed.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (line.Length < 2 || line[1] != ' ') continue;
            char tag = line[0];
            string rest = line[2..];
            switch (tag)
            {
                case 'P':
                    if (int.TryParse(rest.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid))
                        playerId = pid;
                    break;
                case 'n':
                    nick = rest;
                    break;
                case 'G':
                    currentGt = rest.Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(currentGt)) currentGt = "overall";
                    break;
                case 'e':
                    int sp = rest.IndexOf(' ');
                    if (sp > 0)
                    {
                        string evKey = rest[..sp].Trim();
                        string evVal = rest[(sp + 1)..].Trim();
                        if (!perGt.TryGetValue(currentGt, out var dict))
                            perGt[currentGt] = dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        dict[evKey] = evVal;
                    }
                    break;
            }
        }

        if (playerId <= 0 && string.IsNullOrEmpty(nick) && perGt.Count == 0)
            return null;

        var gtList = new List<XonStatGametypeStats>();
        XonStatOverallStats overall = new();

        foreach (var (gt, vals) in perGt)
        {
            int games = ParseIntText(vals.GetValueOrDefault("games")) ?? ParseIntText(vals.GetValueOrDefault("matches")) ?? 0;
            int wins = ParseIntText(vals.GetValueOrDefault("wins")) ?? 0;
            int losses = ParseIntText(vals.GetValueOrDefault("losses")) ?? Math.Max(0, games - wins);
            int kills = ParseIntText(vals.GetValueOrDefault("kills")) ?? 0;
            int deaths = ParseIntText(vals.GetValueOrDefault("deaths")) ?? 0;
            long alive = ParseLongText(vals.GetValueOrDefault("alivetime")) ?? 0;
            double? elo = ParseDoubleText(vals.GetValueOrDefault("elo"));
            int? rank = ParseIntText(vals.GetValueOrDefault("rank"));
            int? rankMax = ParseIntText(vals.GetValueOrDefault("rank_max"));
            double kdr = deaths > 0 ? Math.Round((double)kills / deaths, 2) : kills;
            double winPct = games > 0 ? Math.Round(100.0 * wins / games, 1) : 0;

            if (gt.Equals("overall", StringComparison.OrdinalIgnoreCase))
            {
                overall = new XonStatOverallStats
                {
                    Games = games, Wins = wins, Losses = losses, WinPct = winPct,
                    Kills = kills, Deaths = deaths, Kdr = kdr, AliveTimeSeconds = alive,
                    FavoriteMap = vals.GetValueOrDefault("favorite-map"),
                };
            }
            else
            {
                gtList.Add(new XonStatGametypeStats
                {
                    Gametype = gt, GametypeName = XonStatText.GametypeDisplayName(gt),
                    Elo = elo, Rank = rank, RankMax = rankMax,
                    Games = games, Wins = wins, Losses = losses, WinPct = winPct,
                    Kills = kills, Deaths = deaths, Kdr = kdr, AliveTimeSeconds = alive,
                    FavoriteMap = vals.GetValueOrDefault("favorite-map"),
                });
            }
        }

        return new XonStatPlayerProfile
        {
            PlayerId = playerId,
            Nick = nick,
            StrippedNick = XonStatText.StripColors(nick),
            CryptoIdFp = idfp,
            ActiveInd = true,
            Overall = overall,
            Gametypes = gtList,
        };
    }

    private static XonStatPlayerProfile WithCryptoIdFp(XonStatPlayerProfile p, string idfp) =>
        string.Equals(p.CryptoIdFp, idfp, StringComparison.Ordinal)
            ? p
            : new XonStatPlayerProfile
            {
                PlayerId = p.PlayerId,
                Nick = p.Nick,
                StrippedNick = p.StrippedNick,
                CryptoIdFp = idfp,
                JoinedDate = p.JoinedDate,
                ActiveInd = p.ActiveInd,
                Overall = p.Overall,
                Gametypes = p.Gametypes,
                Weapons = p.Weapons,
                RecentGames = p.RecentGames,
                TopMaps = p.TopMaps,
            };

    private static XonStatPlayerProfile ParsePlayerProfile(JsonElement root, int fallbackPlayerId)
    {
        JsonElement playerObj = TryProp(root, out var pEl, "player") && pEl.ValueKind == JsonValueKind.Object ? pEl : root;

        int playerId = GetInt(playerObj, "player_id", "id") ?? fallbackPlayerId;
        string nick = GetString(playerObj, "nick", "netname", "name") ?? "";
        string stripped = GetString(playerObj, "stripped_nick", "stripped_name") ?? XonStatText.StripColors(nick);
        string? hashkey = GetString(playerObj, "hashkey", "crypto_idfp");
        DateTimeOffset? joined = GetDate(playerObj, "create_dt", "create_date", "joined", "joined_dt");
        bool active = GetBool(playerObj, "active_ind", "active") ?? true;

        // Per-gametype accumulator keyed by gametype code.
        var gtBuilders = new Dictionary<string, GametypeAccumulator>(StringComparer.OrdinalIgnoreCase);
        GametypeAccumulator GetOrAddGt(string code)
        {
            string norm = code.Trim().ToLowerInvariant();
            if (!gtBuilders.TryGetValue(norm, out var acc))
                gtBuilders[norm] = acc = new GametypeAccumulator(norm);
            return acc;
        }

        GametypeAccumulator? overallAcc = null;
        GametypeAccumulator GetOverallAcc() => overallAcc ??= new GametypeAccumulator("overall");
        long? overallDmgDealt = null, overallDmgTaken = null;

        void MergeOverallObj(JsonElement el)
        {
            GetOverallAcc().MergeStats(el);
            overallDmgDealt ??= GetLong(el, "damage_given", "dmg_given", "dmg");
            overallDmgTaken ??= GetLong(el, "damage_received", "dmg_taken", "dmgtaken");
        }

        // Parse overall_stats (may be dict keyed by "overall"/"dm"/... OR flat object).
        if (TryProp(root, out var overallEl, "overall_stats") && overallEl.ValueKind == JsonValueKind.Object)
        {
            if (HasAnyProp(overallEl, "games", "wins", "kills", "deaths", "frags", "alivetime", "total_playing_time"))
            {
                MergeOverallObj(overallEl);
            }
            else
            {
                foreach (JsonProperty prop in overallEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    if (prop.Name.Equals("overall", StringComparison.OrdinalIgnoreCase))
                        MergeOverallObj(prop.Value);
                    else
                        GetOrAddGt(prop.Name).MergeStats(prop.Value);
                }
            }
        }

        // Parse games_played map if present (xonstat-go puts games/wins/losses here and kills/deaths/time in overall_stats).
        if (TryProp(root, out var gpEl, "games_played") && gpEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in gpEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                if (prop.Name.Equals("overall", StringComparison.OrdinalIgnoreCase))
                    MergeOverallObj(prop.Value);
                else
                    GetOrAddGt(prop.Name).MergeStats(prop.Value);
            }
        }

        // Parse elos / skills (dict keyed by gametype OR array of objects).
        if (TryProp(root, out var elosEl, "elos", "skills"))
            MergeGametypeCollection(elosEl, GetOrAddGt, isElo: true);

        // Parse ranks (dict keyed by gametype OR array of objects).
        if (TryProp(root, out var ranksEl, "ranks"))
            MergeGametypeCollection(ranksEl, GetOrAddGt, isRank: true);

        // Parse fav_maps (dict keyed by gametype -> {"map_name": ...} or array).
        var topMaps = new List<XonStatMapSummary>();
        if (TryProp(root, out var favEl, "fav_maps", "top_maps", "maps"))
        {
            if (favEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in favEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    string mapName = GetString(prop.Value, "map_name", "name", "map_cd") ?? "";
                    int mapId = GetInt(prop.Value, "map_id", "id") ?? 0;
                    int times = GetInt(prop.Value, "times_played", "games", "game_count", "count") ?? 0;
                    if (!prop.Name.Equals("overall", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(mapName))
                        GetOrAddGt(prop.Name).FavoriteMap ??= mapName;
                    if (!string.IsNullOrEmpty(mapName))
                    {
                        topMaps.Add(new XonStatMapSummary
                        {
                            MapId = mapId,
                            Name = mapName,
                            GameCount = times,
                            TopGametype = prop.Name.Equals("overall", StringComparison.OrdinalIgnoreCase) ? null : prop.Name,
                        });
                    }
                }
            }
            else if (favEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in favEl.EnumerateArray())
                    if (ParseMapSummary(item) is { } m) topMaps.Add(m);
            }
        }

        // Parse weapons (dict or array under weapons / wstats / weapon_stats / most_recent_weapons).
        var weapons = new List<XonStatWeaponStats>();
        if (TryProp(root, out var weapEl, "weapons", "wstats", "weapon_stats"))
            ParseWeaponCollection(weapEl, weapons);

        // Parse recent games.
        var recentGames = new List<XonStatGameSummary>();
        if (TryProp(root, out var gamesEl, "recent_games", "games") && gamesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement g in gamesEl.EnumerateArray())
                recentGames.Add(ParseGameSummary(g));
        }

        // Build overall stats from merged overall_stats + games_played, or synthesize from per-gametype sums.
        XonStatOverallStats overall;
        if (overallAcc is not null)
        {
            XonStatGametypeStats built = overallAcc.Build();
            overall = new XonStatOverallStats
            {
                Games = built.Games,
                Wins = built.Wins,
                Losses = built.Losses,
                WinPct = built.WinPct,
                Kills = built.Kills,
                Deaths = built.Deaths,
                Kdr = built.Kdr,
                AliveTimeSeconds = built.AliveTimeSeconds,
                FavoriteMap = built.FavoriteMap ?? (topMaps.Count > 0 ? topMaps[0].Name : null),
                DamageDealt = overallDmgDealt,
                DamageTaken = overallDmgTaken,
            };
        }
        else
        {
            int g = GetInt(playerObj, "games_played", "games") ?? gtBuilders.Values.Sum(x => x.Games);
            int w = gtBuilders.Values.Sum(x => x.Wins);
            int l = gtBuilders.Values.Sum(x => x.Losses);
            int k = gtBuilders.Values.Sum(x => x.Kills);
            int d = gtBuilders.Values.Sum(x => x.Deaths);
            long a = GetLong(playerObj, "total_time", "alivetime") ?? gtBuilders.Values.Sum(x => x.AliveTimeSeconds);
            overall = new XonStatOverallStats
            {
                Games = g,
                Wins = w,
                Losses = l,
                WinPct = g > 0 ? Math.Round(100.0 * w / g, 1) : 0,
                Kills = k,
                Deaths = d,
                Kdr = d > 0 ? Math.Round((double)k / d, 2) : k,
                AliveTimeSeconds = a,
                FavoriteMap = topMaps.Count > 0 ? topMaps[0].Name : null,
            };
        }

        var gametypes = gtBuilders.Values
            .Select(acc => acc.Build())
            .OrderByDescending(g => g.Games)
            .ThenBy(g => g.Gametype, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new XonStatPlayerProfile
        {
            PlayerId = playerId,
            Nick = nick,
            StrippedNick = stripped,
            CryptoIdFp = hashkey,
            JoinedDate = joined,
            ActiveInd = active,
            Overall = overall,
            Gametypes = gametypes,
            Weapons = weapons,
            RecentGames = recentGames,
            TopMaps = topMaps,
        };
    }

    private static XonStatOverallStats ParseOverallStatsObject(JsonElement el)
    {
        int wins = GetInt(el, "wins") ?? 0;
        int losses = GetInt(el, "losses") ?? 0;
        int games = GetInt(el, "games", "total_games", "matches") ?? (wins + losses);
        if (losses == 0 && games > wins) losses = games - wins;
        int kills = GetInt(el, "total_kills", "kills", "frags") ?? 0;
        int deaths = GetInt(el, "total_deaths", "deaths") ?? 0;
        double winPct = GetDouble(el, "win_pct") ?? (games > 0 ? Math.Round(100.0 * wins / games, 1) : 0);
        double kdr = GetDouble(el, "k_d_ratio", "kd_ratio", "kdr") ?? (deaths > 0 ? Math.Round((double)kills / deaths, 2) : kills);
        long alive = GetLong(el, "total_playing_time", "alivetime", "total_time", "playing_time") ?? 0;

        return new XonStatOverallStats
        {
            Games = games,
            Wins = wins,
            Losses = losses,
            WinPct = winPct,
            Kills = kills,
            Deaths = deaths,
            Kdr = kdr,
            AliveTimeSeconds = alive,
            FavoriteMap = GetString(el, "favorite_map", "fav_map"),
            DamageDealt = GetLong(el, "damage_given", "dmg_given", "dmg"),
            DamageTaken = GetLong(el, "damage_received", "dmg_taken", "dmgtaken"),
        };
    }

    private sealed class GametypeAccumulator(string code)
    {
        public string Code { get; } = code;
        public double? Elo;
        public double? Glicko;
        public double? GlickoRd;
        public double? SkillMu;
        public double? SkillSigma;
        public int? Rank;
        public int? RankMax;
        public double? Percentile;
        public int Games;
        public int Wins;
        public int Losses;
        public double? WinPct;
        public int Kills;
        public int Deaths;
        public double? Kdr;
        public long AliveTimeSeconds;
        public string? FavoriteMap;

        public void MergeStats(JsonElement el)
        {
            if (GetInt(el, "games", "total_games", "matches") is { } g) Games = Math.Max(Games, g);
            if (GetInt(el, "wins") is { } w) Wins = Math.Max(Wins, w);
            if (GetInt(el, "losses") is { } l) Losses = Math.Max(Losses, l);
            if (GetDouble(el, "win_pct") is { } wp) WinPct = wp;
            if (GetInt(el, "total_kills", "kills", "frags") is { } k) Kills = Math.Max(Kills, k);
            if (GetInt(el, "total_deaths", "deaths") is { } d) Deaths = Math.Max(Deaths, d);
            if (GetDouble(el, "k_d_ratio", "kd_ratio", "kdr") is { } kdr) Kdr = kdr;
            if (GetLong(el, "total_playing_time", "alivetime", "playing_time") is { } a) AliveTimeSeconds = Math.Max(AliveTimeSeconds, a);
            if (GetString(el, "favorite_map", "fav_map") is { Length: > 0 } fm) FavoriteMap = fm;
            MergeElo(el);
            MergeRank(el);
        }

        public void MergeElo(JsonElement el)
        {
            if (GetDouble(el, "elo", "score") is { } elo) Elo = elo;
            if (GetDouble(el, "glicko", "rating") is { } gl) Glicko = gl;
            if (GetDouble(el, "glicko_rd", "rd") is { } rd) GlickoRd = rd;
            if (GetDouble(el, "mu", "skill_mu") is { } mu) SkillMu = mu;
            if (GetDouble(el, "sigma", "skill_sigma") is { } sig) SkillSigma = sig;
            if (GetInt(el, "games", "matches") is { } g && g > Games) Games = g;
        }

        public void MergeRank(JsonElement el)
        {
            if (GetInt(el, "rank") is { } r) Rank = r;
            if (GetInt(el, "max_rank", "rank_max", "total") is { } rm) RankMax = rm;
            if (GetDouble(el, "percentile") is { } pct) Percentile = pct;
        }

        public XonStatGametypeStats Build()
        {
            int g = Games > 0 ? Games : Wins + Losses;
            int l = Losses > 0 ? Losses : Math.Max(0, g - Wins);
            double wp = WinPct ?? (g > 0 ? Math.Round(100.0 * Wins / g, 1) : 0);
            double kdr = Kdr ?? (Deaths > 0 ? Math.Round((double)Kills / Deaths, 2) : Kills);
            return new XonStatGametypeStats
            {
                Gametype = Code,
                GametypeName = XonStatText.GametypeDisplayName(Code),
                Elo = Elo,
                Glicko = Glicko,
                GlickoRd = GlickoRd,
                SkillMu = SkillMu,
                SkillSigma = SkillSigma,
                Rank = Rank,
                RankMax = RankMax,
                Percentile = Percentile,
                Games = g,
                Wins = Wins,
                Losses = l,
                WinPct = wp,
                Kills = Kills,
                Deaths = Deaths,
                Kdr = kdr,
                AliveTimeSeconds = AliveTimeSeconds,
                FavoriteMap = FavoriteMap,
            };
        }
    }

    private static void MergeGametypeCollection(
        JsonElement el,
        Func<string, GametypeAccumulator> getAcc,
        bool isElo = false,
        bool isRank = false)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in el.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                if (prop.Name.Equals("overall", StringComparison.OrdinalIgnoreCase)) continue;
                var acc = getAcc(prop.Name);
                if (isElo) acc.MergeElo(prop.Value);
                if (isRank) acc.MergeRank(prop.Value);
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in el.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? gt = GetString(item, "game_type_cd", "gametype", "type");
                if (string.IsNullOrWhiteSpace(gt) || gt.Equals("overall", StringComparison.OrdinalIgnoreCase)) continue;
                var acc = getAcc(gt);
                if (isElo) acc.MergeElo(item);
                if (isRank) acc.MergeRank(item);
            }
        }
    }

    private static void ParseWeaponCollection(JsonElement el, List<XonStatWeaponStats> dest)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in el.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                    dest.Add(ParseWeaponEntry(prop.Value, prop.Name));
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                    dest.Add(ParseWeaponEntry(item, null));
            }
        }
    }

    private static XonStatWeaponStats ParseWeaponEntry(JsonElement el, string? fallbackCode)
    {
        string code = GetString(el, "weapon_cd", "weapon", "code") ?? fallbackCode ?? "";
        string name = GetString(el, "weapon_name", "weapon_cd_init_caps", "name", "desc") ?? XonStatText.WeaponDisplayName(code);
        long actual = GetLong(el, "actual", "acc_actual", "damage_actual") ?? 0;
        long max = GetLong(el, "max", "acc_max", "damage_max") ?? 0;
        long hit = GetLong(el, "hit", "cnt_hit", "hits") ?? 0;
        long fired = GetLong(el, "fired", "cnt_fired") ?? 0;
        int frags = GetInt(el, "frags", "kills") ?? 0;
        int games = GetInt(el, "games") ?? 0;

        double? accPct = GetDouble(el, "accuracy_pct", "pct_accuracy", "accuracy", "acc");
        if (!accPct.HasValue)
        {
            if (max > 0) accPct = Math.Round(100.0 * actual / max, 1);
            else if (fired > 0) accPct = Math.Round(100.0 * hit / fired, 1);
            else accPct = 0.0;
        }

        return new XonStatWeaponStats
        {
            WeaponCode = code,
            WeaponName = name,
            Actual = actual,
            Max = max,
            Hit = hit,
            Fired = fired,
            AccuracyPct = accPct.Value,
            Frags = frags,
            Games = games,
        };
    }

    private static IReadOnlyList<XonStatGametypeStats> MergeSkillsIntoGametypes(
        IReadOnlyList<XonStatGametypeStats> existing,
        IReadOnlyList<XonStatSkillEntry> skills)
    {
        var byGt = existing.ToDictionary(g => g.Gametype, StringComparer.OrdinalIgnoreCase);
        foreach (XonStatSkillEntry sk in skills)
        {
            if (string.IsNullOrWhiteSpace(sk.Gametype) || sk.Gametype.Equals("overall", StringComparison.OrdinalIgnoreCase))
                continue;
            string gt = sk.Gametype.Trim().ToLowerInvariant();
            if (byGt.TryGetValue(gt, out XonStatGametypeStats? cur))
            {
                byGt[gt] = new XonStatGametypeStats
                {
                    Gametype = cur.Gametype,
                    GametypeName = cur.GametypeName,
                    Elo = cur.Elo ?? sk.Elo,
                    Glicko = cur.Glicko,
                    GlickoRd = cur.GlickoRd,
                    SkillMu = cur.SkillMu ?? (sk.Mu > 0 ? sk.Mu : null),
                    SkillSigma = cur.SkillSigma ?? (sk.Sigma > 0 ? sk.Sigma : null),
                    Rank = cur.Rank ?? sk.Rank,
                    RankMax = cur.RankMax,
                    Percentile = cur.Percentile,
                    Games = cur.Games,
                    Wins = cur.Wins,
                    Losses = cur.Losses,
                    WinPct = cur.WinPct,
                    Kills = cur.Kills,
                    Deaths = cur.Deaths,
                    Kdr = cur.Kdr,
                    AliveTimeSeconds = cur.AliveTimeSeconds,
                    FavoriteMap = cur.FavoriteMap,
                };
            }
            else
            {
                byGt[gt] = new XonStatGametypeStats
                {
                    Gametype = gt,
                    GametypeName = XonStatText.GametypeDisplayName(gt),
                    Elo = sk.Elo,
                    SkillMu = sk.Mu > 0 ? sk.Mu : null,
                    SkillSigma = sk.Sigma > 0 ? sk.Sigma : null,
                    Rank = sk.Rank,
                };
            }
        }
        return byGt.Values
            .OrderByDescending(g => g.Games)
            .ThenByDescending(g => g.Elo ?? g.Glicko ?? g.SkillMu ?? 0.0)
            .ThenBy(g => g.Gametype, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Parses xonstat-go <c>GET /player/{id}/weapons</c> Chart.js payloads (<c>accuracy[].summary</c>
    /// and <c>damage[].summary</c>) into per-weapon stats.</summary>
    private static IReadOnlyList<XonStatWeaponStats> ParsePlayerWeaponsEndpoint(JsonElement root)
    {
        var accByCode = new Dictionary<string, (string Name, long Hit, long Fired, double? Acc, long Actual, long Max, int Frags)>(StringComparer.OrdinalIgnoreCase);

        if (TryProp(root, out var accArr, "accuracy") && accArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in accArr.EnumerateArray())
            {
                JsonElement src = TryProp(item, out var sum, "summary") && sum.ValueKind == JsonValueKind.Object ? sum : item;
                string code = GetString(src, "weapon_cd", "weapon", "code") ?? GetString(item, "label") ?? "";
                if (string.IsNullOrWhiteSpace(code)) continue;
                string name = GetString(src, "weapon_cd_init_caps", "weapon_name", "name") ?? XonStatText.WeaponDisplayName(code);
                long hit = GetLong(src, "hit", "cnt_hit") ?? 0;
                long fired = GetLong(src, "fired", "cnt_fired") ?? 0;
                double? pct = GetDouble(src, "pct_accuracy", "accuracy_pct", "accuracy");
                accByCode.TryGetValue(code, out var cur);
                accByCode[code] = (name, hit, fired, pct ?? cur.Acc, cur.Actual, cur.Max, cur.Frags);
            }
        }

        if (TryProp(root, out var dmgArr, "damage") && dmgArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in dmgArr.EnumerateArray())
            {
                JsonElement src = TryProp(item, out var sum, "summary") && sum.ValueKind == JsonValueKind.Object ? sum : item;
                string code = GetString(src, "weapon_cd", "weapon", "code") ?? GetString(item, "label") ?? "";
                if (string.IsNullOrWhiteSpace(code)) continue;
                string name = GetString(src, "weapon_cd_init_caps", "weapon_name", "name") ?? XonStatText.WeaponDisplayName(code);
                long actual = GetLong(src, "actual", "damage_actual") ?? 0;
                long max = GetLong(src, "max", "damage_max") ?? 0;
                int frags = GetInt(src, "frags", "kills") ?? 0;
                accByCode.TryGetValue(code, out var cur);
                accByCode[code] = (string.IsNullOrEmpty(cur.Name) ? name : cur.Name, cur.Hit, cur.Fired, cur.Acc, actual, max, frags);
            }
        }

        var result = new List<XonStatWeaponStats>(accByCode.Count);
        foreach (var (code, v) in accByCode)
        {
            double acc = v.Acc ?? (v.Max > 0 ? Math.Round(100.0 * v.Actual / v.Max, 1)
                : v.Fired > 0 ? Math.Round(100.0 * v.Hit / v.Fired, 1) : 0.0);
            result.Add(new XonStatWeaponStats
            {
                WeaponCode = code,
                WeaponName = v.Name,
                Actual = v.Actual,
                Max = v.Max,
                Hit = v.Hit,
                Fired = v.Fired,
                AccuracyPct = Math.Round(acc, 1),
                Frags = v.Frags,
            });
        }
        return result;
    }

    /// <summary>Parses xonstat-go <c>GET /game/{id}/weapons</c> Chart.js <c>damage_data[].richData[]</c> grouped by player_id.</summary>
    private static Dictionary<int, List<XonStatWeaponStats>> ParseGameWeaponsEndpoint(JsonElement root)
    {
        var byPlayer = new Dictionary<int, List<XonStatWeaponStats>>();
        if (!TryProp(root, out var dmgArr, "damage_data") || dmgArr.ValueKind != JsonValueKind.Array)
            return byPlayer;

        foreach (JsonElement series in dmgArr.EnumerateArray())
        {
            string? fallbackCode = GetString(series, "label");
            if (!TryProp(series, out var rich, "richData") || rich.ValueKind != JsonValueKind.Array)
                continue;
            foreach (JsonElement entry in rich.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                int pid = GetInt(entry, "player_id") ?? 0;
                if (pid <= 0) continue;
                XonStatWeaponStats w = ParseWeaponEntry(entry, fallbackCode);
                if (w.Actual == 0 && w.Max == 0 && w.Frags == 0 && w.Fired == 0) continue;
                if (!byPlayer.TryGetValue(pid, out var list))
                    byPlayer[pid] = list = new List<XonStatWeaponStats>();
                list.Add(w);
            }
        }
        return byPlayer;
    }

    private static XonStatGameDetail AttachGameWeapons(
        XonStatGameDetail detail,
        Dictionary<int, List<XonStatWeaponStats>> byPlayer)
    {
        var updatedPlayers = new List<XonStatGamePlayerRow>(detail.Players.Count);
        foreach (XonStatGamePlayerRow row in detail.Players)
        {
            if (row.Weapons.Count == 0 && row.PlayerId is { } pid && byPlayer.TryGetValue(pid, out var weapons))
            {
                updatedPlayers.Add(new XonStatGamePlayerRow
                {
                    PlayerId = row.PlayerId,
                    Nick = row.Nick,
                    StrippedNick = row.StrippedNick,
                    Team = row.Team,
                    Score = row.Score,
                    Kills = row.Kills,
                    Deaths = row.Deaths,
                    Suicides = row.Suicides,
                    AliveTimeSeconds = row.AliveTimeSeconds,
                    AccuracyPct = row.AccuracyPct,
                    EloBefore = row.EloBefore,
                    EloDelta = row.EloDelta,
                    Rank = row.Rank,
                    Weapons = weapons,
                });
            }
            else
            {
                updatedPlayers.Add(row);
            }
        }
        return new XonStatGameDetail
        {
            GameId = detail.GameId,
            Gametype = detail.Gametype,
            GametypeName = detail.GametypeName,
            MapName = detail.MapName,
            MapId = detail.MapId,
            ServerName = detail.ServerName,
            ServerId = detail.ServerId,
            StartDt = detail.StartDt,
            DurationSeconds = detail.DurationSeconds,
            PlayerCount = detail.PlayerCount,
            Winner = detail.Winner,
            TeamScores = detail.TeamScores,
            Players = updatedPlayers,
        };
    }

    private static IReadOnlyList<XonStatPlayerSummary> ParsePlayerList(JsonElement root)
    {
        var list = new List<XonStatPlayerSummary>();
        JsonElement arr = root.ValueKind == JsonValueKind.Array
            ? root
            : TryProp(root, out var p, "players", "results", "data", "items") && p.ValueKind == JsonValueKind.Array ? p : default;

        if (arr.ValueKind != JsonValueKind.Array)
            return list;

        int index = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            index++;
            if (item.ValueKind != JsonValueKind.Object) continue;
            list.Add(ParsePlayerSummary(item, index));
        }
        return list;
    }

    private static IReadOnlyList<XonStatPlayerSummary> ParseLeaderboard(JsonElement root)
    {
        var list = new List<XonStatPlayerSummary>();
        JsonElement arr = root.ValueKind == JsonValueKind.Array
            ? root
            : TryProp(root, out var r, "ranks", "leaderboard", "players", "results") && r.ValueKind == JsonValueKind.Array ? r : default;

        if (arr.ValueKind != JsonValueKind.Array)
            return list;

        int index = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            index++;
            if (item.ValueKind != JsonValueKind.Object) continue;
            list.Add(ParsePlayerSummary(item, index));
        }
        return list;
    }

    private static XonStatPlayerSummary ParsePlayerSummary(JsonElement el, int defaultRank)
    {
        string nick = GetString(el, "nick", "netname", "name") ?? "";
        string stripped = GetString(el, "stripped_nick", "stripped_name") ?? XonStatText.StripColors(nick);
        int wins = GetInt(el, "wins") ?? 0;
        int losses = GetInt(el, "losses") ?? 0;
        int games = GetInt(el, "games", "games_played", "total_games") ?? (wins + losses);
        if (losses == 0 && games > wins) losses = games - wins;
        int kills = GetInt(el, "kills", "total_kills", "frags") ?? 0;
        int deaths = GetInt(el, "deaths", "total_deaths") ?? 0;

        return new XonStatPlayerSummary
        {
            Rank = GetInt(el, "rank") ?? defaultRank,
            PlayerId = GetInt(el, "player_id", "id") ?? 0,
            Nick = nick,
            StrippedNick = stripped,
            Elo = GetDouble(el, "elo", "skill"),
            Glicko = GetDouble(el, "glicko", "rating"),
            SkillMu = GetDouble(el, "mu", "skill_mu"),
            SkillSigma = GetDouble(el, "sigma", "skill_sigma"),
            Games = games,
            Wins = wins,
            Losses = losses,
            WinPct = GetDouble(el, "win_pct") ?? (games > 0 ? Math.Round(100.0 * wins / games, 1) : 0),
            Kills = kills,
            Deaths = deaths,
            Kdr = GetDouble(el, "kdr", "kd_ratio", "k_d_ratio") ?? (deaths > 0 ? Math.Round((double)kills / deaths, 2) : kills),
            JoinedDate = GetDate(el, "create_dt", "create_date", "joined"),
        };
    }

    private static IReadOnlyList<XonStatGameSummary> ParseGameList(JsonElement root)
    {
        var list = new List<XonStatGameSummary>();
        JsonElement arr = root.ValueKind == JsonValueKind.Array
            ? root
            : TryProp(root, out var g, "games", "recent_games", "results", "items") && g.ValueKind == JsonValueKind.Array ? g : default;

        if (arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (JsonElement item in arr.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object)
                list.Add(ParseGameSummary(item));
        return list;
    }

    private static XonStatGameSummary ParseGameSummary(JsonElement el)
    {
        string gt = GetString(el, "game_type_cd", "gametype", "game_type") ?? "";
        string mapName = GetString(el, "map_name", "map_cd", "map") ?? "";
        int? mapId = GetInt(el, "map_id");
        if (TryProp(el, out var mapObj, "map") && mapObj.ValueKind == JsonValueKind.Object)
        {
            mapName = GetString(mapObj, "name", "map_name") ?? mapName;
            mapId ??= GetInt(mapObj, "map_id", "id");
        }

        string serverName = GetString(el, "server_name", "server") ?? "";
        int? serverId = GetInt(el, "server_id");
        if (TryProp(el, out var srvObj, "server") && srvObj.ValueKind == JsonValueKind.Object)
        {
            serverName = GetString(srvObj, "name", "server_name") ?? serverName;
            serverId ??= GetInt(srvObj, "server_id", "id");
        }

        int? winnerTeam = GetInt(el, "winner_team", "winning_team");
        if (winnerTeam is <= 0)
            winnerTeam = null;

        string? winner = GetString(el, "winner", "winner_nick");
        // xonstat-go /game/{id} sets "winner": 0 (numeric 0) for FFA/unset; /games puts winning player's nick in "nick".
        if (winner == "0")
            winner = null;
        if (string.IsNullOrEmpty(winner) && winnerTeam is null)
            winner = GetString(el, "nick");

        return new XonStatGameSummary
        {
            GameId = GetInt(el, "game_id", "id") ?? 0,
            Gametype = gt,
            GametypeName = XonStatText.GametypeDisplayName(gt),
            MapName = mapName,
            MapId = mapId,
            ServerName = serverName,
            ServerId = serverId,
            StartDt = GetDate(el, "start_dt", "create_dt", "create_date", "epoch"),
            DurationSeconds = GetInt(el, "duration_secs", "duration", "duration_sec") ?? 0,
            PlayerCount = GetInt(el, "player_count", "players", "num_players") ?? 0,
            Winner = winner,
            WinnerTeam = winnerTeam,
        };
    }

    private static XonStatGameDetail ParseGameDetail(JsonElement root, int fallbackGameId)
    {
        JsonElement gameObj = TryProp(root, out var gEl, "game") && gEl.ValueKind == JsonValueKind.Object ? gEl : root;
        XonStatGameSummary meta = ParseGameSummary(gameObj);

        string mapName = meta.MapName;
        int? mapId = meta.MapId;
        if (TryProp(root, out var mapObj, "map") && mapObj.ValueKind == JsonValueKind.Object)
        {
            mapName = GetString(mapObj, "name", "map_name") ?? mapName;
            mapId ??= GetInt(mapObj, "map_id", "id");
        }

        string serverName = meta.ServerName;
        int? serverId = meta.ServerId;
        if (TryProp(root, out var srvObj, "server") && srvObj.ValueKind == JsonValueKind.Object)
        {
            serverName = GetString(srvObj, "name", "server_name") ?? serverName;
            serverId ??= GetInt(srvObj, "server_id", "id");
        }

        // Per-player weapon stats lookup (XonStat often returns pwstats keyed by player_id or player_game_stat_id).
        var weaponsByPlayerId = new Dictionary<int, List<XonStatWeaponStats>>();
        if (TryProp(root, out var pwEl, "pwstats", "player_weapon_stats", "weapons") && pwEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in pwEl.EnumerateObject())
            {
                if (!int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid)) continue;
                var wList = new List<XonStatWeaponStats>();
                ParseWeaponCollection(prop.Value, wList);
                weaponsByPlayerId[pid] = wList;
            }
        }

        var teamScores = new List<XonStatGameTeamScore>();
        if (TryProp(root, out var tsEl, "tstats", "team_game_stats", "team_scores", "teams"))
        {
            if (tsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement t in tsEl.EnumerateArray())
                {
                    if (t.ValueKind != JsonValueKind.Object) continue;
                    int teamNum = GetInt(t, "team", "team_id") ?? 0;
                    teamScores.Add(new XonStatGameTeamScore
                    {
                        Team = teamNum,
                        TeamName = GetString(t, "team_name", "name") ?? XonStatText.TeamDisplayName(teamNum),
                        Score = GetInt(t, "score", "total_score") ?? 0,
                        Caps = GetInt(t, "caps"),
                        Rounds = GetInt(t, "rounds"),
                    });
                }
            }
            else if (tsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in tsEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    int teamNum = GetInt(prop.Value, "team", "team_id")
                        ?? (int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int k) ? k : 0);
                    teamScores.Add(new XonStatGameTeamScore
                    {
                        Team = teamNum,
                        TeamName = GetString(prop.Value, "team_name", "name") ?? XonStatText.TeamDisplayName(teamNum),
                        Score = GetInt(prop.Value, "score", "total_score") ?? 0,
                        Caps = GetInt(prop.Value, "caps"),
                        Rounds = GetInt(prop.Value, "rounds"),
                    });
                }
            }
        }

        var players = new List<XonStatGamePlayerRow>();
        if (TryProp(root, out var pgEl, "player_game_stats", "pgstats", "game_stats", "players") && pgEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement row in pgEl.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                int? pid = GetInt(row, "player_id", "id");
                string nick = GetString(row, "nick", "netname", "name") ?? "";
                string stripped = GetString(row, "stripped_nick", "stripped_name") ?? XonStatText.StripColors(nick);

                var rowWeapons = new List<XonStatWeaponStats>();
                if (TryProp(row, out var rwEl, "weapons", "wstats"))
                    ParseWeaponCollection(rwEl, rowWeapons);
                else if (pid.HasValue && weaponsByPlayerId.TryGetValue(pid.Value, out var mapped))
                    rowWeapons = mapped;

                long aliveSec = GetLong(row, "alivetime_ms") is { } ms
                    ? ms / 1000L
                    : (GetLong(row, "alivetime", "alive_time") ?? 0);

                players.Add(new XonStatGamePlayerRow
                {
                    PlayerId = pid,
                    Nick = nick,
                    StrippedNick = stripped,
                    Team = GetInt(row, "team") ?? 0,
                    Score = GetInt(row, "score", "scoreboard_score") ?? 0,
                    Kills = GetInt(row, "kills") ?? 0,
                    Deaths = GetInt(row, "deaths") ?? 0,
                    Suicides = GetInt(row, "suicides") ?? 0,
                    AliveTimeSeconds = aliveSec,
                    AccuracyPct = GetDouble(row, "accuracy_pct", "accuracy", "avg_acc"),
                    EloBefore = GetDouble(row, "elo_before", "prev_elo", "elo"),
                    EloDelta = GetDouble(row, "elo_delta", "elo_change"),
                    Rank = GetInt(row, "scoreboard_pos", "rank", "scoreboardpos"),
                    Weapons = rowWeapons,
                });
            }
        }

        string? winner = meta.Winner;
        if (string.IsNullOrEmpty(winner) && players.Count > 0)
            winner = players.OrderByDescending(p => p.Score).First().StrippedNick;

        return new XonStatGameDetail
        {
            GameId = meta.GameId > 0 ? meta.GameId : fallbackGameId,
            Gametype = meta.Gametype,
            GametypeName = meta.GametypeName,
            MapName = mapName,
            MapId = mapId,
            ServerName = serverName,
            ServerId = serverId,
            StartDt = meta.StartDt,
            DurationSeconds = meta.DurationSeconds,
            PlayerCount = meta.PlayerCount > 0 ? meta.PlayerCount : players.Count,
            Winner = winner,
            TeamScores = teamScores,
            Players = players,
        };
    }

    private static IReadOnlyList<XonStatServerSummary> ParseServerList(JsonElement root)
    {
        var list = new List<XonStatServerSummary>();
        JsonElement arr = root.ValueKind == JsonValueKind.Array
            ? root
            : TryProp(root, out var s, "servers", "results", "items") && s.ValueKind == JsonValueKind.Array ? s : default;

        if (arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string name = GetString(item, "name", "server_name", "hostname") ?? "";
            list.Add(new XonStatServerSummary
            {
                ServerId = GetInt(item, "server_id", "id") ?? 0,
                Name = name,
                StrippedName = GetString(item, "stripped_name") ?? XonStatText.StripColors(name),
                GameCount = GetInt(item, "game_count", "games", "num_games") ?? 0,
                PlayerCount = GetInt(item, "player_count", "players", "active_players") ?? 0,
                LastActive = GetDate(item, "last_active", "last_game_dt", "create_dt", "updated_dt"),
                Location = GetString(item, "location", "country"),
                Revision = GetString(item, "revision", "version"),
            });
        }
        return list;
    }

    private static IReadOnlyList<XonStatMapSummary> ParseMapList(JsonElement root)
    {
        var list = new List<XonStatMapSummary>();
        JsonElement arr = root.ValueKind == JsonValueKind.Array
            ? root
            : TryProp(root, out var m, "maps", "results", "items") && m.ValueKind == JsonValueKind.Array ? m : default;

        if (arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (JsonElement item in arr.EnumerateArray())
            if (ParseMapSummary(item) is { } map) list.Add(map);
        return list;
    }

    private static XonStatMapSummary? ParseMapSummary(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        string name = GetString(item, "name", "map_name", "map_cd") ?? "";
        if (string.IsNullOrEmpty(name)) return null;
        return new XonStatMapSummary
        {
            MapId = GetInt(item, "map_id", "id") ?? 0,
            Name = name,
            GameCount = GetInt(item, "game_count", "games", "times_played", "count") ?? 0,
            TopGametype = GetString(item, "top_gametype", "game_type_cd", "gametype"),
            LastPlayed = GetDate(item, "last_played", "last_game_dt", "create_dt"),
        };
    }

    private static IReadOnlyList<XonStatSkillEntry> ParseSkillList(JsonElement root, string fallbackGametype)
    {
        var list = new List<XonStatSkillEntry>();
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in root.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object)
                    list.Add(ParseSkillEntry(item, fallbackGametype));
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (TryProp(root, out var skillsArr, "skills", "results") && skillsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in skillsArr.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object)
                        list.Add(ParseSkillEntry(item, fallbackGametype));
            }
            else if (HasAnyProp(root, "mu", "sigma", "elo", "game_type_cd", "player_id"))
            {
                list.Add(ParseSkillEntry(root, fallbackGametype));
            }
        }
        return list;
    }

    private static XonStatSkillEntry ParseSkillEntry(JsonElement el, string fallbackGametype) => new()
    {
        Gametype = GetString(el, "game_type_cd", "gametype", "type") ?? fallbackGametype,
        Mu = GetDouble(el, "mu", "skill_mu", "skill") ?? 0.0,
        Sigma = GetDouble(el, "sigma", "skill_sigma", "rd") ?? 0.0,
        Rank = GetInt(el, "rank"),
        Elo = GetDouble(el, "elo"),
        PlayerId = GetInt(el, "player_id", "id"),
        Nick = GetString(el, "nick", "netname", "name"),
    };

    // ---- primitive JSON extractors (tolerant of numeric strings, nulls, missing keys) ----------

    private static bool TryProp(JsonElement obj, out JsonElement value, params string[] names)
    {
        value = default;
        if (obj.ValueKind != JsonValueKind.Object)
            return false;
        foreach (string name in names)
        {
            if (obj.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null && value.ValueKind != JsonValueKind.Undefined)
                return true;
        }
        return false;
    }

    private static bool HasAnyProp(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (string name in names)
            if (obj.TryGetProperty(name, out _)) return true;
        return false;
    }

    private static string? GetString(JsonElement obj, params string[] names)
    {
        if (!TryProp(obj, out JsonElement el, names))
            return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    private static int? GetInt(JsonElement obj, params string[] names)
    {
        if (!TryProp(obj, out JsonElement el, names))
            return null;
        if (el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt32(out int i)) return i;
            if (el.TryGetDouble(out double d) && double.IsFinite(d)) return (int)Math.Round(d);
            return null;
        }
        if (el.ValueKind == JsonValueKind.String)
            return ParseIntText(el.GetString());
        return null;
    }

    private static long? GetLong(JsonElement obj, params string[] names)
    {
        if (!TryProp(obj, out JsonElement el, names))
            return null;
        if (el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt64(out long l)) return l;
            if (el.TryGetDouble(out double d) && double.IsFinite(d)) return (long)Math.Round(d);
            return null;
        }
        if (el.ValueKind == JsonValueKind.String)
            return ParseLongText(el.GetString());
        return null;
    }

    private static double? GetDouble(JsonElement obj, params string[] names)
    {
        if (!TryProp(obj, out JsonElement el, names))
            return null;
        if (el.ValueKind == JsonValueKind.Number)
            return el.TryGetDouble(out double d) && double.IsFinite(d) ? d : null;
        if (el.ValueKind == JsonValueKind.String)
            return ParseDoubleText(el.GetString());
        return null;
    }

    private static bool? GetBool(JsonElement obj, params string[] names)
    {
        if (!TryProp(obj, out JsonElement el, names))
            return null;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.TryGetInt32(out int n) ? n != 0 : null,
            JsonValueKind.String => el.GetString()?.Trim().ToLowerInvariant() switch
            {
                "true" or "1" or "t" or "yes" => true,
                "false" or "0" or "f" or "no" => false,
                _ => null,
            },
            _ => null,
        };
    }

    private static DateTimeOffset? GetDate(JsonElement obj, params string[] names)
    {
        if (!TryProp(obj, out JsonElement el, names))
            return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long epoch) && epoch > 0)
            return DateTimeOffset.FromUnixTimeSeconds(epoch);
        if (el.ValueKind == JsonValueKind.String)
        {
            string? text = el.GetString()?.Trim();
            if (string.IsNullOrEmpty(text)) return null;
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long unix) && unix > 0)
                return DateTimeOffset.FromUnixTimeSeconds(unix);
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
                return dto;
        }
        return null;
    }

    private static int? ParseIntText(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int i)) return i;
        if (double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d))
            return (int)Math.Round(d);
        return null;
    }

    private static long? ParseLongText(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)) return l;
        if (double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d))
            return (long)Math.Round(d);
        return null;
    }

    private static double? ParseDoubleText(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d) ? d : null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cache.Clear();
        if (_ownsHttp)
            _http.Dispose();
    }
}
