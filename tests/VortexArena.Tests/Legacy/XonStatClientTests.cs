using System.Net;
using System.Net.Http;
using System.Text;
using VortexArena.Legacy.Crypto;
using VortexArena.Legacy.XonStat;
using Xunit;

namespace VortexArena.Tests.Legacy;

public sealed class XonStatClientTests
{
    private sealed class MockHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, byte[]?, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, Uri Uri, string? DetachedSig, string? Body)> Requests { get; } = new();

        public MockHttpHandler(Func<HttpRequestMessage, byte[]?, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[]? body = request.Content is not null
                ? await request.Content.ReadAsByteArrayAsync(cancellationToken)
                : null;
            string? sig = request.Headers.TryGetValues(D0BlindId.DetachedSignatureHeaderName, out var vals)
                ? vals.FirstOrDefault()
                : null;

            lock (Requests)
            {
                Requests.Add((
                    request.Method,
                    request.RequestUri!,
                    sig,
                    body is null ? null : Encoding.UTF8.GetString(body)));
            }

            return _responder(request, body);
        }
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage TextResponse(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, "text/plain") };

    private const string SamplePlayerJson = """
    {
      "player": {
        "player_id": 4242,
        "nick": "^1Vortex^7Hero",
        "stripped_nick": "VortexHero",
        "create_dt": "2023-05-10T12:00:00Z",
        "active_ind": true
      },
      "overall_stats": {
        "overall": {
          "games": "120",
          "wins": 75,
          "losses": 45,
          "total_kills": 1800,
          "total_deaths": 900,
          "alivetime": "36000",
          "favorite_map": "stormkeep"
        },
        "dm": {
          "games": 80,
          "wins": 50,
          "losses": 30,
          "total_kills": 1200,
          "total_deaths": 600,
          "alivetime": 24000,
          "favorite_map": "dance"
        },
        "ctf": {
          "games": 40,
          "wins": 25,
          "losses": 15,
          "total_kills": 600,
          "total_deaths": 300,
          "alivetime": 12000
        }
      },
      "elos": {
        "dm": { "elo": 1650.5, "glicko": 1710.2, "rd": 45.0, "games": 80 },
        "ctf": { "elo": 1520.0, "games": 40 }
      },
      "ranks": {
        "dm": { "rank": 12, "max_rank": 5000, "percentile": 99.76 },
        "ctf": { "rank": 88, "max_rank": 3000 }
      },
      "weapons": {
        "vortex": { "actual": 45000, "max": 90000, "hit": 450, "fired": 900, "frags": 310, "games": 110 },
        "devastator": { "actual": 30000, "max": 75000, "hit": 300, "fired": 750, "frags": 220, "games": 95 }
      },
      "recent_games": [
        {
          "game_id": 99001,
          "game_type_cd": "dm",
          "map_name": "stormkeep",
          "map_id": 7,
          "server_name": "^2EU Duel #1",
          "server_id": 3,
          "start_dt": "2025-11-01T20:00:00Z",
          "duration": 600,
          "player_count": 6,
          "winner": "VortexHero"
        }
      ],
      "fav_maps": [
        { "map_id": 7, "map_name": "stormkeep", "times_played": 45, "game_type_cd": "dm" }
      ]
    }
    """;

    [Fact]
    public async Task GetPlayerAsync_ParsesNestedStatsElosRanksWeaponsGamesAndMaps()
    {
        var handler = new MockHttpHandler((req, _) =>
        {
            Assert.Equal("/player/4242.json", req.RequestUri!.AbsolutePath);
            return JsonResponse(SamplePlayerJson);
        });

        using var client = new XonStatClient(handler: handler);
        XonStatResult<XonStatPlayerProfile> res = await client.GetPlayerAsync(4242);

        Assert.True(res.IsSuccess, res.ErrorMessage);
        Assert.False(res.FromCache);
        XonStatPlayerProfile p = res.Value!;
        Assert.Equal(4242, p.PlayerId);
        Assert.Equal("^1Vortex^7Hero", p.Nick);
        Assert.Equal("VortexHero", p.StrippedNick);
        Assert.True(p.ActiveInd);
        Assert.Equal(120, p.Overall.Games);
        Assert.Equal(75, p.Overall.Wins);
        Assert.Equal(45, p.Overall.Losses);
        Assert.Equal(1800, p.Overall.Kills);
        Assert.Equal(900, p.Overall.Deaths);
        Assert.Equal(2.0, p.Overall.Kdr, precision: 3);
        Assert.Equal(36000, p.Overall.AliveTimeSeconds);
        Assert.Equal("stormkeep", p.Overall.FavoriteMap);

        XonStatGametypeStats dm = Assert.Single(p.Gametypes, g => g.Gametype == "dm");
        Assert.Equal("Deathmatch", dm.GametypeName);
        Assert.Equal(1650.5, dm.Elo);
        Assert.Equal(1710.2, dm.Glicko);
        Assert.Equal(12, dm.Rank);
        Assert.Equal(80, dm.Games);
        Assert.Equal("dance", dm.FavoriteMap);

        XonStatWeaponStats vortex = Assert.Single(p.Weapons, w => w.WeaponCode == "vortex");
        Assert.Equal("Vortex", vortex.WeaponName);
        Assert.Equal(45000, vortex.Actual);
        Assert.Equal(90000, vortex.Max);
        Assert.Equal(50.0, vortex.AccuracyPct, precision: 2);
        Assert.Equal(310, vortex.Frags);

        XonStatGameSummary game = Assert.Single(p.RecentGames);
        Assert.Equal(99001, game.GameId);
        Assert.Equal("stormkeep", game.MapName);

        XonStatMapSummary favMap = Assert.Single(p.TopMaps);
        Assert.Equal("stormkeep", favMap.Name);
        Assert.Equal(45, favMap.GameCount);
    }

    [Fact]
    public async Task GetMyProfileAsync_WithIdentityStore_SendsSignedPostAndEnrichesFromJson()
    {
        D0AuthorityKeyPair ca = D0BlindId.GenerateAuthority();
        D0Identity id = ca.SignIdentity(D0BlindId.GenerateIdentity(ca.PublicKey));
        var store = new LegacyIdentityStore();
        store.SaveAuthorityKey(ca.PublicKey, 0);
        store.SaveIdentity(id, 0);

        string? verifiedSig = null;
        byte[]? capturedBody = null;

        var handler = new MockHttpHandler((req, body) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/player/me")
            {
                capturedBody = body;
                verifiedSig = req.Headers.GetValues(D0BlindId.DetachedSignatureHeaderName).Single();
                return TextResponse("V 1\nP 4242\nn ^1Vortex^7Hero\n");
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/player/4242.json")
            {
                return JsonResponse(SamplePlayerJson);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new XonStatClient(handler: handler, identityStore: store);
        XonStatResult<XonStatPlayerProfile> res = await client.GetMyProfileAsync();

        Assert.True(res.IsSuccess, res.ErrorMessage);
        Assert.Equal(4242, res.Value!.PlayerId);
        Assert.Equal(id.Fingerprint, res.Value.CryptoIdFp);
        Assert.Equal(2, res.Value.Weapons.Count); // enriched from /player/4242.json!

        // Cryptographically verify the detached signature sent on POST /player/me.
        Assert.NotNull(verifiedSig);
        Assert.NotNull(capturedBody);
        Assert.True(D0BlindId.VerifyDetached(capturedBody!, verifiedSig!, ca.PublicKey, out string fp, out D0KeyStatus st));
        Assert.Equal(id.Fingerprint, fp);
        Assert.Equal(D0KeyStatus.Signed, st);
    }

    [Fact]
    public async Task GetMyProfileAsync_WithoutPrivateKey_FallsBackToSkillHashkeyLookup()
    {
        const string fakeIdfp = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
        var handler = new MockHttpHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/skill" && req.RequestUri.Query.Contains("hashkey="))
                return JsonResponse("""[{ "game_type_cd": "overall", "player_id": 4242, "mu": 28.4, "sigma": 2.1, "rank": 15 }]""");
            if (req.RequestUri.AbsolutePath == "/player/4242.json")
                return JsonResponse(SamplePlayerJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new XonStatClient(handler: handler);
        XonStatResult<XonStatPlayerProfile> res = await client.GetMyProfileAsync(fakeIdfp);

        Assert.True(res.IsSuccess, res.ErrorMessage);
        Assert.Equal(4242, res.Value!.PlayerId);
        Assert.Equal(fakeIdfp, res.Value.CryptoIdFp);
    }

    [Fact]
    public async Task SearchPlayers_Games_GameDetail_Leaderboard_Servers_Maps_AndSkill_AllParse()
    {
        var handler = new MockHttpHandler((req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            string query = req.RequestUri.Query;
            return path switch
            {
                "/players.json" => JsonResponse("""
                    {
                      "players": [
                        { "player_id": 10, "nick": "^3Alice", "elo": 1820.5, "games": 50, "wins": 35, "losses": 15, "kills": 900, "deaths": 450 }
                      ]
                    }
                    """),
                "/games.json" => JsonResponse("""
                    {
                      "games": [
                        { "game_id": 500, "game_type_cd": "ctf", "map_name": "implosion", "map_id": 9, "server_name": "US CTF", "server_id": 4, "duration": 720, "player_count": 8, "winner": "Red" }
                      ]
                    }
                    """),
                "/player/10/games.json" => JsonResponse("""
                    [
                      { "game_id": 501, "game_type_cd": "duel", "map_name": "aerowalk", "server_name": "EU Duel", "duration": 600, "player_count": 2, "winner": "Alice" }
                    ]
                    """),
                "/game/500.json" => JsonResponse("""
                    {
                      "game": {
                        "game_id": 500,
                        "game_type_cd": "ctf",
                        "map_name": "implosion",
                        "map_id": 9,
                        "server_name": "US CTF",
                        "server_id": 4,
                        "duration": 720
                      },
                      "tstats": [
                        { "team": 5, "score": 10, "caps": 5 },
                        { "team": 14, "score": 6, "caps": 3 }
                      ],
                      "pgstats": [
                        {
                          "player_id": 10,
                          "nick": "^3Alice",
                          "team": 5,
                          "score": 120,
                          "kills": 24,
                          "deaths": 8,
                          "suicides": 1,
                          "alivetime": 680,
                          "elo_before": 1810.0,
                          "elo_delta": 10.5
                        }
                      ],
                      "pwstats": {
                        "10": [
                          { "weapon_cd": "vortex", "actual": 3200, "max": 6400, "hit": 32, "fired": 64, "frags": 14 }
                        ]
                      }
                    }
                    """),
                "/ranks/duel.json" => JsonResponse("""
                    {
                      "ranks": [
                        { "rank": 1, "player_id": 10, "nick": "^3Alice", "elo": 2100.0, "games": 200, "wins": 170, "losses": 30 }
                      ]
                    }
                    """),
                "/servers.json" => JsonResponse("""
                    {
                      "servers": [
                        { "server_id": 4, "name": "^4US CTF Central", "games": 1400, "players": 16, "location": "US" }
                      ]
                    }
                    """),
                "/maps.json" => JsonResponse("""
                    {
                      "maps": [
                        { "map_id": 9, "name": "implosion", "games": 850, "game_type_cd": "ctf" }
                      ]
                    }
                    """),
                "/skill" when query.Contains("game_type_cd=duel") => JsonResponse("""
                    [{ "game_type_cd": "duel", "mu": 31.25, "sigma": 1.85, "rank": 3, "elo": 2050.0, "player_id": 10, "nick": "Alice" }]
                    """),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });

        using var client = new XonStatClient(handler: handler);

        var search = await client.SearchPlayersAsync("Alice", page: 2);
        Assert.True(search.IsSuccess, search.ErrorMessage);
        XonStatPlayerSummary alice = Assert.Single(search.Value!);
        Assert.Equal("Alice", alice.StrippedNick);
        Assert.Equal(1820.5, alice.Elo);

        var games = await client.GetGamesAsync(gametype: "ctf", mapId: 9, serverId: 4);
        Assert.True(games.IsSuccess, games.ErrorMessage);
        Assert.Equal(500, Assert.Single(games.Value!).GameId);

        var playerGames = await client.GetGamesAsync(playerId: 10);
        Assert.True(playerGames.IsSuccess, playerGames.ErrorMessage);
        Assert.Equal(501, Assert.Single(playerGames.Value!).GameId);

        var detail = await client.GetGameDetailAsync(500);
        Assert.True(detail.IsSuccess, detail.ErrorMessage);
        Assert.Equal(2, detail.Value!.TeamScores.Count);
        XonStatGamePlayerRow row = Assert.Single(detail.Value.Players);
        Assert.Equal("Alice", row.StrippedNick);
        Assert.Equal(24, row.Kills);
        Assert.Equal(10.5, row.EloDelta);
        XonStatWeaponStats w = Assert.Single(row.Weapons);
        Assert.Equal("vortex", w.WeaponCode);
        Assert.Equal(50.0, w.AccuracyPct, precision: 2);

        var lb = await client.GetLeaderboardAsync("duel", page: 1);
        Assert.True(lb.IsSuccess, lb.ErrorMessage);
        Assert.Equal(1, Assert.Single(lb.Value!).Rank);

        var servers = await client.GetServersAsync();
        Assert.True(servers.IsSuccess, servers.ErrorMessage);
        XonStatServerSummary srv = Assert.Single(servers.Value!);
        Assert.Equal("US CTF Central", srv.StrippedName);
        Assert.Equal(1400, srv.GameCount);

        var maps = await client.GetMapsAsync();
        Assert.True(maps.IsSuccess, maps.ErrorMessage);
        Assert.Equal("implosion", Assert.Single(maps.Value!).Name);

        var skill = await client.GetPlayerSkillAsync("duel", "HASHKEY==");
        Assert.True(skill.IsSuccess, skill.ErrorMessage);
        XonStatSkillEntry sk = Assert.Single(skill.Value!);
        Assert.Equal(31.25, sk.Mu);
        Assert.Equal(1.85, sk.Sigma);
        Assert.Equal(3, sk.Rank);
    }

    [Fact]
    public async Task Caching_ReturnsCachedHit_RespectsClearCache_AndExpiresByClock()
    {
        DateTimeOffset now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        int hits = 0;
        var handler = new MockHttpHandler((_, _) =>
        {
            hits++;
            return JsonResponse(SamplePlayerJson);
        });

        using var client = new XonStatClient(
            handler: handler,
            cacheTtl: TimeSpan.FromMinutes(5),
            clock: () => now);

        var first = await client.GetPlayerAsync(4242);
        Assert.True(first.IsSuccess);
        Assert.False(first.FromCache);
        Assert.Equal(1, hits);

        // Within TTL -> cache hit, handler not called again.
        now = now.AddMinutes(2);
        var second = await client.GetPlayerAsync(4242);
        Assert.True(second.IsSuccess);
        Assert.True(second.FromCache);
        Assert.Equal(1, hits);

        // Past TTL -> re-fetched.
        now = now.AddMinutes(4);
        var third = await client.GetPlayerAsync(4242);
        Assert.True(third.IsSuccess);
        Assert.False(third.FromCache);
        Assert.Equal(2, hits);

        // ClearCache() forces re-fetch immediately.
        client.ClearCache();
        var fourth = await client.GetPlayerAsync(4242);
        Assert.True(fourth.IsSuccess);
        Assert.False(fourth.FromCache);
        Assert.Equal(3, hits);
    }

    [Fact]
    public async Task ErrorHandling_HttpErrorsMalformedJsonAndNetworkExceptions_ReturnDescriptiveFail()
    {
        var handler404 = new MockHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        using (var c = new XonStatClient(handler: handler404))
        {
            var r = await c.GetPlayerAsync(999999);
            Assert.False(r.IsSuccess);
            Assert.Equal(404, r.HttpStatusCode);
            Assert.False(string.IsNullOrEmpty(r.ErrorMessage));
        }

        var handler500 = new MockHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using (var c = new XonStatClient(handler: handler500))
        {
            var r = await c.GetLeaderboardAsync("dm");
            Assert.False(r.IsSuccess);
            Assert.Equal(500, r.HttpStatusCode);
        }

        var handlerBadJson = new MockHttpHandler((_, _) => JsonResponse("{ not valid json !!!"));
        using (var c = new XonStatClient(handler: handlerBadJson))
        {
            var r = await c.GetMapsAsync();
            Assert.False(r.IsSuccess);
            Assert.Contains("JSON", r.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        }

        var handlerNetworkErr = new MockHttpHandler((_, _) => throw new HttpRequestException("simulated offline"));
        using (var c = new XonStatClient(handler: handlerNetworkErr))
        {
            var r = await c.GetServersAsync();
            Assert.False(r.IsSuccess);
            Assert.Contains("simulated offline", r.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void XonStatText_StripsColorCodes_AndFormatsGametypesAndWeapons()
    {
        Assert.Equal("Red^Blue", XonStatText.StripColors("^1Red^^^x00FBlue"));
        Assert.Equal("Red^x00FBlue", XonStatText.StripColors("^1Red^^x00FBlue"));
        Assert.Equal("HexColor", XonStatText.StripColors("^xF80Hex^7Color"));
        Assert.Equal("Capture the Flag", XonStatText.GametypeDisplayName("ctf"));
        Assert.Equal("Vortex", XonStatText.WeaponDisplayName("nex"));
    }
}
