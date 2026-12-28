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
            Assert.Equal("/player/4242", req.RequestUri!.AbsolutePath);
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

    [Fact]
    public async Task ModernXonStatGo_PlayerProfile_MergesGamesPlayedAndOverallStats_AndEnrichesSubEndpoints()
    {
        var handler = new MockHttpHandler((req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            string query = req.RequestUri.Query;
            return path switch
            {
                "/player/264034" => JsonResponse("""
                    {
                      "player": {
                        "player_id": 264034,
                        "nick": "^xF16awu^7",
                        "stripped_nick": "awu",
                        "active_ind": true,
                        "joined": "2021-12-11T07:05:43Z"
                      },
                      "games_played": {
                        "dm": { "game_type_cd": "dm", "games": 9803, "wins": 100, "losses": 50, "win_pct": 66.7 },
                        "overall": { "game_type_cd": "overall", "games": 10077, "wins": 113, "losses": 159, "win_pct": 41.5 }
                      },
                      "overall_stats": {
                        "dm": { "game_type_cd": "dm", "total_kills": 146709, "total_deaths": 191411, "k_d_ratio": 0.77, "total_playing_time": 500000 },
                        "overall": { "game_type_cd": "overall", "total_kills": 147000, "total_deaths": 192000, "k_d_ratio": 0.77, "total_playing_time": 510000 }
                      }
                    }
                    """),
                "/player/264034/skill" => JsonResponse("""
                    [{ "player_id": 264034, "game_type_cd": "dm", "mu": 1479.18, "sigma": 15.56 }]
                    """),
                "/player/264034/weapons" => JsonResponse("""
                    {
                      "player_id": 264034,
                      "accuracy": [
                        { "label": "shotgun", "summary": { "weapon_cd": "shotgun", "weapon_cd_init_caps": "Shotgun", "hit": 363, "fired": 931, "pct_accuracy": 38.99 } }
                      ],
                      "damage": [
                        { "label": "shotgun", "summary": { "weapon_cd": "shotgun", "actual": 12000, "max": 30000, "frags": 88 } }
                      ]
                    }
                    """),
                "/games" when query.Contains("player_id=264034") => JsonResponse("""
                    [{
                      "game_id": 2889149,
                      "game_type_cd": "dm",
                      "server_id": 21010,
                      "server_name": "Resurrection Server",
                      "map_id": 11609,
                      "map_name": "revrem",
                      "winning_team": -1,
                      "nick": "awu",
                      "duration": "5m",
                      "duration_secs": 332,
                      "create_dt": "2026-12-27T09:08:16Z"
                    }]
                    """),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });

        using var client = new XonStatClient(handler: handler);
        XonStatResult<XonStatPlayerProfile> res = await client.GetPlayerAsync(264034);

        Assert.True(res.IsSuccess, res.ErrorMessage);
        XonStatPlayerProfile p = res.Value!;
        // Merged games_played.overall + overall_stats.overall!
        Assert.Equal(10077, p.Overall.Games);
        Assert.Equal(113, p.Overall.Wins);
        Assert.Equal(159, p.Overall.Losses);
        Assert.Equal(147000, p.Overall.Kills);
        Assert.Equal(510000, p.Overall.AliveTimeSeconds);

        // Enriched from /player/264034/skill
        XonStatGametypeStats dm = Assert.Single(p.Gametypes, g => g.Gametype == "dm");
        Assert.Equal(1479.18, dm.SkillMu!.Value, precision: 2);
        Assert.Equal(15.56, dm.SkillSigma!.Value, precision: 2);

        // Enriched from /player/264034/weapons
        XonStatWeaponStats sg = Assert.Single(p.Weapons);
        Assert.Equal("shotgun", sg.WeaponCode);
        Assert.Equal("Shotgun", sg.WeaponName);
        Assert.Equal(363, sg.Hit);
        Assert.Equal(931, sg.Fired);
        Assert.Equal(88, sg.Frags);

        // Enriched from /games?player_id=264034
        XonStatGameSummary g = Assert.Single(p.RecentGames);
        Assert.Equal(2889149, g.GameId);
        Assert.Equal(332, g.DurationSeconds);
        Assert.Null(g.WinnerTeam);
        Assert.Equal("awu", g.Winner);

        // Tiles helper should pick SkillMu when Elo/Glicko are absent.
        var tiles = XonStatFormat.Tiles(p);
        Assert.Contains(tiles, t => t.Label == "Best rating" && t.Value == "1479");
    }

    [Fact]
    public async Task ModernXonStatGo_GameDetail_TopServers_TopMaps_TopActive_AndHtmlMeFallback()
    {
        var handler = new MockHttpHandler((req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            return path switch
            {
                "/game/2889149" => JsonResponse("""
                    {
                      "game_id": 2889149,
                      "game_type_cd": "dm",
                      "duration": "5m",
                      "duration_secs": 332,
                      "winner": 0,
                      "server_id": 21010,
                      "map_id": 11609,
                      "team_game_stats": {},
                      "player_game_stats": [
                        {
                          "player_id": 264034,
                          "nick": "awu",
                          "team": 0,
                          "alivetime": "5m",
                          "alivetime_ms": 300372,
                          "kills": 20,
                          "deaths": 16,
                          "suicides": 4,
                          "score": 16,
                          "scoreboard_pos": 1
                        }
                      ]
                    }
                    """),
                "/game/2889149/weapons" => JsonResponse("""
                    {
                      "game_id": 2889149,
                      "damage_data": [
                        {
                          "label": "devastator",
                          "richData": [
                            { "player_id": 264034, "weapon_cd": "devastator", "weapon_cd_init_caps": "Devastator", "actual": 1602, "max": 4050, "frags": 6 }
                          ]
                        }
                      ]
                    }
                    """),
                "/topservers" => JsonResponse("""
                    [{ "rank": 1, "server_id": 21010, "server_name": "Resurrection Server", "playtime": "19d 14h" }]
                    """),
                "/topmaps" => JsonResponse("""
                    [{ "rank": 1, "map_id": 519, "map_name": "afterslime", "games": 119 }]
                    """),
                "/topactive" => JsonResponse("""
                    [{ "rank": 1, "player_id": 300383, "nick": "Tu.", "alivetime": "1d 11h" }]
                    """),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });

        using var client = new XonStatClient(handler: handler);

        var detail = await client.GetGameDetailAsync(2889149);
        Assert.True(detail.IsSuccess, detail.ErrorMessage);
        Assert.Equal(332, detail.Value!.DurationSeconds);
        XonStatGamePlayerRow row = Assert.Single(detail.Value.Players);
        Assert.Equal("awu", row.Nick);
        Assert.Equal(300, row.AliveTimeSeconds);
        Assert.Equal(1, row.Rank);
        XonStatWeaponStats w = Assert.Single(row.Weapons);
        Assert.Equal("devastator", w.WeaponCode);
        Assert.Equal(6, w.Frags);

        var servers = await client.GetServersAsync();
        Assert.True(servers.IsSuccess, servers.ErrorMessage);
        Assert.Equal("Resurrection Server", Assert.Single(servers.Value!).StrippedName);

        var maps = await client.GetMapsAsync();
        Assert.True(maps.IsSuccess, maps.ErrorMessage);
        Assert.Equal(119, Assert.Single(maps.Value!).GameCount);

        // /ranks/dm and /ranks/dm.json 404 -> falls back cleanly to /topactive!
        var lb = await client.GetLeaderboardAsync("dm");
        Assert.True(lb.IsSuccess, lb.ErrorMessage);
        Assert.Equal("Tu.", Assert.Single(lb.Value!).StrippedNick);
    }

    [Fact]
    public async Task PlayerStatsUploader_PostsV9Payload_WithDetachedSignature_Failover_AndConsoleMode()
    {
        D0AuthorityKeyPair ca = D0BlindId.GenerateAuthority();
        D0Identity id = ca.SignIdentity(D0BlindId.GenerateIdentity(ca.PublicKey));

        var logs = new List<string>();
        var captured = new List<(Uri Uri, string? ContentType, string? Sig, string Body)>();
        var handler = new MockHttpHandler((req, body) =>
        {
            string? ct = req.Content?.Headers.ContentType?.ToString();
            string? sig = req.Headers.TryGetValues(D0BlindId.DetachedSignatureHeaderName, out var vs) ? vs.FirstOrDefault() : null;
            captured.Add((req.RequestUri!, ct, sig, body is null ? "" : Encoding.UTF8.GetString(body)));
            // First endpoint fails with 503; failover endpoint succeeds with 200.
            return req.RequestUri!.Host == "primary.xonstat.invalid"
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK);
        });

        var uploader = VortexArena.Server.PlayerStatsUploader.Create(
            handler: handler,
            signDetached: bytes => D0BlindId.SignDetached(id, bytes),
            log: logs.Add);

        // Console mode "-" succeeds without touching HTTP.
        Assert.True(await uploader("-", "V 9\nG dm\n"));
        Assert.Empty(captured);
        Assert.Contains(logs, l => l.Contains("GameReport V9"));

        // HTTP upload with failover + signature verification.
        bool firstOk = await uploader("https://primary.xonstat.invalid/stats/submit", "V 9\nG dm\nM dance\n");
        Assert.False(firstOk);
        bool secondOk = await uploader("https://backup.xonstat.invalid/stats/submit", "V 9\nG dm\nM dance\n");
        Assert.True(secondOk);

        Assert.Equal(2, captured.Count);
        Assert.Contains("text/plain", captured[1].ContentType!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("V 9\nG dm\nM dance\n", captured[1].Body);
        Assert.NotNull(captured[1].Sig);
        byte[] expectedSignedInput = VortexArena.Server.PlayerStatsUploader.BuildDetachedSignatureInput(
            Encoding.UTF8.GetBytes(captured[1].Body),
            "");
        Assert.True(D0BlindId.VerifyDetached(
            expectedSignedInput,
            captured[1].Sig!,
            ca.PublicKey,
            out string fp,
            out D0KeyStatus status));
        Assert.Equal(id.Fingerprint, fp);
        Assert.Equal(D0KeyStatus.Signed, status);
    }

    [Fact]
    public async Task PlayerStatsUploader_SkipsUnsignedOfficialXonStat_SignsQueryString_AndLogsSanitizedErrorBody()
    {
        D0AuthorityKeyPair ca = D0BlindId.GenerateAuthority();
        D0Identity id = ca.SignIdentity(D0BlindId.GenerateIdentity(ca.PublicKey));

        int httpHits = 0;
        var logs = new List<string>();
        string? capturedSig = null;
        string? capturedUa = null;

        var handler = new MockHttpHandler((req, _) =>
        {
            httpHits++;
            capturedSig = req.Headers.TryGetValues(D0BlindId.DetachedSignatureHeaderName, out var vs)
                ? vs.FirstOrDefault()
                : null;
            capturedUa = req.Headers.TryGetValues("User-Agent", out var uas)
                ? string.Join(" ", uas)
                : null;

            string longDirtyError = "  unable to verify request:\r\n\tmissing\u0007 X-D0-Blind-Id-Detached-Signature header  "
                + new string('x', 400);
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                ReasonPhrase = "Bad Request",
                Content = new StringContent(longDirtyError, Encoding.UTF8, "text/plain"),
            };
        });

        // 1) Unsigned upload to official stats.xonotic.org skips cleanly WITHOUT issuing an HTTP POST.
        var unsignedUploader = VortexArena.Server.PlayerStatsUploader.Create(
            handler: handler,
            signDetached: null,
            log: logs.Add);
        bool unsignedOk = await unsignedUploader("https://stats.xonotic.org/stats/submit", "V 9\nG dm\n");
        Assert.False(unsignedOk);
        Assert.Equal(0, httpHits);
        Assert.Contains(logs, l => l.Contains("Skipping upload") && l.Contains(D0BlindId.DetachedSignatureHeaderName));

        // 2) Signed upload to official XonStat with query string signs `payload + \0 + queryString`
        //    (matching DarkPlaces prvm_cmds.c:6288 & xonstat-go pkg/d0/verification.go:28),
        //    and surfaces the sanitized, truncated 400 response body in logs.
        logs.Clear();
        const string bodyText = "V 9\nG dm\nM xoylent\n";
        var signedUploader = VortexArena.Server.PlayerStatsUploader.Create(
            handler: handler,
            signDetached: bytes => D0BlindId.SignDetached(id, bytes),
            log: logs.Add,
            userAgent: "Xonotic VortexArena/Test");
        bool signedOk = await signedUploader("https://stats.xonotic.org/stats/submit?ladder=cup", bodyText);
        Assert.False(signedOk);
        Assert.Equal(1, httpHits);
        Assert.Equal("Xonotic VortexArena/Test", capturedUa);
        Assert.NotNull(capturedSig);

        byte[] expectedSigned = VortexArena.Server.PlayerStatsUploader.BuildDetachedSignatureInput(
            Encoding.UTF8.GetBytes(bodyText),
            "?ladder=cup");
        Assert.Equal(Encoding.UTF8.GetBytes(bodyText).Length + 1 + "ladder=cup".Length, expectedSigned.Length);
        Assert.Equal((byte)0, expectedSigned[Encoding.UTF8.GetBytes(bodyText).Length]);
        Assert.True(D0BlindId.VerifyDetached(expectedSigned, capturedSig!, ca.PublicKey, out string fp, out D0KeyStatus st));
        Assert.Equal(id.Fingerprint, fp);
        Assert.Equal(D0KeyStatus.Signed, st);

        string errLog = Assert.Single(logs, l => l.Contains("HTTP 400 (Bad Request):"));
        Assert.Contains("unable to verify request: missing X-D0-Blind-Id-Detached-Signature header", errLog);
        Assert.DoesNotContain("\r", errLog);
        Assert.DoesNotContain("\n", errLog);
        Assert.DoesNotContain("\u0007", errLog);
        Assert.EndsWith("...", errLog);
        Assert.True(errLog.Length < 400);
    }
}
