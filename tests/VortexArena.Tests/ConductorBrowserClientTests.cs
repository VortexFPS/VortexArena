using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Conductor.Protocol;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for <see cref="ConductorBrowserClient"/> and the additive v1 protocol extensions in
/// <see cref="ServerListEntry"/>, <see cref="AnnounceRequest"/>, and <see cref="AnnounceValidation"/>.
/// </summary>
public class ConductorBrowserClientTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder)
            => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int index = Requests.Count;
            Requests.Add(request);
            return Task.FromResult(_responder(request, index));
        }
    }

    private static HttpResponseMessage JsonResponse(string json, string? etag = null, HttpStatusCode status = HttpStatusCode.OK)
    {
        var resp = new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (etag is not null)
            resp.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        return resp;
    }

    [Fact]
    public async Task FetchAsync_Parses_Vortex_Xonotic_And_Rexuiz_Entries_With_Rosters_And_QueryPort()
    {
        const string payload = """
        {
          "protocol_version": 1,
          "generated_at": "2026-12-30T18:00:00Z",
          "next_cursor": null,
          "servers": [
            {
              "server_id": "srv-vortex-1",
              "address": "203.0.113.10",
              "port": 26000,
              "query_port": 26001,
              "hostname": "^4Vortex ^7Official CTF",
              "map": "dance",
              "gametype": "ctf",
              "players": 4,
              "bots": 2,
              "max_players": 16,
              "game_version": "0.9.0",
              "net_protocol": 123456,
              "password_protected": true,
              "region": "us-east",
              "verified_at": "2026-12-30T17:59:00Z",
              "orchestrated": true,
              "game": "vortex",
              "mod_name": "Vortex",
              "pure": true,
              "free_slots": 10,
              "server_flags": 4,
              "qc_status": "ctf:0.9.0:P0:S10:F4:MVortex::",
              "tos_url": "https://vortexfps.org/tos",
              "tags": ["official", "ctf"],
              "player_list": [
                { "name": "Alice", "score": 25, "team": 1, "ping": 32, "bot": false },
                { "name": "[BOT]Zoe", "score": 10, "team": 2, "bot": true }
              ],
              "relay_address": "203.0.113.11:26010"
            },
            {
              "server_id": "srv-xon-1",
              "address": "198.51.100.20",
              "port": 26000,
              "hostname": "Xonotic Classic DM",
              "map": "stormkeep",
              "gametype": "dm",
              "players": 6,
              "bots": 0,
              "max_players": 12,
              "game_version": "0.8.6",
              "net_protocol": 3,
              "password_protected": false,
              "region": "eu-central",
              "verified_at": "2026-12-30T17:58:00Z",
              "orchestrated": false,
              "game": "xonotic",
              "mod_name": "Xonotic",
              "pure": true,
              "free_slots": 6
            },
            {
              "server_id": "srv-rex-1",
              "address": "192.0.2.30",
              "port": 26000,
              "hostname": "Rexuiz Arena",
              "map": "aggressor",
              "gametype": "dm",
              "players": 2,
              "bots": 1,
              "max_players": 16,
              "game_version": "2.5.4",
              "net_protocol": 3,
              "password_protected": false,
              "verified_at": "2026-12-30T17:57:00Z",
              "orchestrated": false,
              "game": "rexuiz",
              "mod_name": "Rexuiz"
            }
          ]
        }
        """;

        using var handler = new StubHandler((_, _) => JsonResponse(payload, "\"etag-1\""));
        using var client = new ConductorBrowserClient(handler);

        var result = await client.FetchAsync("https://conductor.vortexfps.org/", CancellationToken.None);

        Assert.True(result.Success);
        Assert.False(result.FromCache);
        Assert.Equal(3, result.Servers.Length);
        Assert.Single(handler.Requests);
        Assert.Equal("https://conductor.vortexfps.org/api/v1/servers?limit=500", handler.Requests[0].RequestUri!.ToString());

        ServerListEntry vx = result.Servers[0];
        Assert.Equal("vortex", vx.Game);
        Assert.Equal(26001, vx.QueryPort);
        Assert.Equal("Vortex", vx.ModName);
        Assert.True(vx.Pure);
        Assert.Equal(10, vx.FreeSlots);
        Assert.Equal(4, vx.ServerFlags);
        Assert.Equal("us-east", vx.Region);
        Assert.True(vx.Orchestrated);
        Assert.True(vx.PasswordProtected);
        Assert.Equal("https://vortexfps.org/tos", vx.TosUrl);
        Assert.Equal("203.0.113.11:26010", vx.RelayAddress);
        Assert.NotNull(vx.PlayerList);
        Assert.Equal(2, vx.PlayerList!.Count);
        Assert.Equal("Alice", vx.PlayerList[0].Name);
        Assert.Equal(25, vx.PlayerList[0].Score);
        Assert.Equal(32, vx.PlayerList[0].Ping);
        Assert.False(vx.PlayerList[0].Bot);
        Assert.True(vx.PlayerList[1].Bot);

        ServerListEntry xon = result.Servers[1];
        Assert.Equal("xonotic", xon.Game);
        Assert.Null(xon.QueryPort);

        ServerListEntry rex = result.Servers[2];
        Assert.Equal("rexuiz", rex.Game);
        Assert.Equal("Rexuiz", rex.ModName);
    }

    [Fact]
    public async Task FetchAsync_Sends_IfNoneMatch_And_Reuses_Cached_Entries_On_304()
    {
        const string payload = """
        {
          "protocol_version": 1,
          "generated_at": "2026-12-30T18:00:00Z",
          "next_cursor": null,
          "servers": [
            {
              "server_id": "srv-1",
              "address": "203.0.113.10",
              "port": 26000,
              "hostname": "Cached Host",
              "map": "boil",
              "gametype": "dm",
              "players": 1,
              "bots": 0,
              "max_players": 8,
              "game_version": "0.9.0",
              "net_protocol": 42,
              "verified_at": "2026-12-30T17:59:00Z"
            }
          ]
        }
        """;

        using var handler = new StubHandler((req, call) =>
        {
            if (call == 0)
                return JsonResponse(payload, "\"v1-abc\"");
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });
        using var client = new ConductorBrowserClient(handler);

        var first = await client.FetchAsync("https://conductor.vortexfps.org", CancellationToken.None);
        var second = await client.FetchAsync("https://conductor.vortexfps.org", CancellationToken.None);

        Assert.True(first.Success);
        Assert.False(first.FromCache);
        Assert.Single(first.Servers);

        Assert.True(second.Success);
        Assert.True(second.FromCache);
        Assert.Single(second.Servers);
        Assert.Equal("Cached Host", second.Servers[0].Hostname);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Empty(handler.Requests[0].Headers.IfNoneMatch);
        Assert.Contains(handler.Requests[1].Headers.IfNoneMatch, t => t.Tag == "\"v1-abc\"");
    }

    [Fact]
    public async Task FetchAsync_Follows_Pagination_And_Respects_MaxPages_Cap()
    {
        static string PageJson(int page, string? nextCursor) => $$"""
        {
          "protocol_version": 1,
          "generated_at": "2026-12-30T18:00:00Z",
          "next_cursor": {{(nextCursor is null ? "null" : $"\"{nextCursor}\"")}},
          "servers": [
            {
              "server_id": "srv-{{page}}",
              "address": "203.0.113.{{page + 1}}",
              "port": 26000,
              "hostname": "Server {{page}}",
              "map": "dance",
              "gametype": "dm",
              "players": 0,
              "bots": 0,
              "max_players": 8,
              "game_version": "0.9.0",
              "net_protocol": 1,
              "verified_at": "2026-12-30T17:59:00Z"
            }
          ]
        }
        """;

        using var handler = new StubHandler((req, call) =>
        {
            // Keep returning a fresh cursor forever so we also prove the MaxPages safety cap halts pagination.
            return JsonResponse(PageJson(call, $"cur-{call + 1}"), call == 0 ? "\"page0\"" : null);
        });
        using var client = new ConductorBrowserClient(handler);

        var result = await client.FetchAsync("https://conductor.vortexfps.org", CancellationToken.None);

        Assert.True(result.Success);
        Assert.False(result.FromCache);
        Assert.Equal(ConductorBrowserClient.MaxPages, result.Servers.Length);
        Assert.Equal(ConductorBrowserClient.MaxPages, handler.Requests.Count);
        Assert.Contains("cursor=cur-1", handler.Requests[1].RequestUri!.Query);
        Assert.Contains("cursor=cur-4", handler.Requests[4].RequestUri!.Query);

        // Multi-page response must NOT cache the page-0 ETag for the next refresh.
        var next = await client.FetchAsync("https://conductor.vortexfps.org", CancellationToken.None);
        Assert.True(next.Success);
        Assert.Empty(handler.Requests[ConductorBrowserClient.MaxPages].Headers.IfNoneMatch);
    }

    [Fact]
    public async Task FetchAsync_Returns_Error_On_Server_Failure()
    {
        using var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var client = new ConductorBrowserClient(handler);

        var result = await client.FetchAsync("https://conductor.vortexfps.org", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(result.Servers);
        Assert.Contains("503", result.Error);
    }

    [Fact]
    public void AnnounceValidation_Accepts_Valid_Additive_Fields_And_Rejects_Invalid_Ones()
    {
        static AnnounceRequest Base() => new()
        {
            Port = 26000,
            Hostname = "Test Server",
            Map = "dance",
            Gametype = "dm",
            Players = 1,
            Bots = 1,
            MaxPlayers = 8,
            GameVersion = "0.9.0",
            NetProtocol = 1,
            SvPublic = 1,
        };

        // Omitting all additive fields remains valid (backwards-compatible v1).
        Assert.Null(AnnounceValidation.Validate(Base()));

        // Valid additive fields pass.
        var full = Base() with
        {
            AddressOverride = "203.0.113.5",
            Game = "vortex",
            ModName = "Vortex",
            Pure = true,
            FreeSlots = 6,
            ServerFlags = 4,
            QcStatus = "dm:0.9.0:P0:S6:F4:MVortex::",
            TosUrl = "https://example.org/tos",
            Tags = new[] { "official", "na" },
            PlayerList = new[]
            {
                new ServerPlayer { Name = "Alice", Score = 12, Team = 0, Ping = 25, Bot = false },
                new ServerPlayer { Name = "[BOT]Bob", Score = 5, Team = 0, Bot = true },
            },
            RelayAddress = "203.0.113.6:26010",
            RelayOf = "Match Host",
            RelayDelaySeconds = 30,
        };
        Assert.Null(AnnounceValidation.Validate(full));

        // Invalid fields fail with snake_case field names.
        Assert.Equal("game", AnnounceValidation.Validate(Base() with { Game = "Vortex!" })!.Error.Field);
        Assert.Equal("mod_name", AnnounceValidation.Validate(Base() with { ModName = new string('a', 65) })!.Error.Field);
        Assert.Equal("free_slots", AnnounceValidation.Validate(Base() with { FreeSlots = -1 })!.Error.Field);
        Assert.Equal("qc_status", AnnounceValidation.Validate(Base() with { QcStatus = new string('x', 513) })!.Error.Field);
        Assert.Equal("tos_url", AnnounceValidation.Validate(Base() with { TosUrl = new string('u', 257) })!.Error.Field);
        Assert.Equal("tags", AnnounceValidation.Validate(Base() with { Tags = new[] { "" } })!.Error.Field);
        Assert.Equal("player_list", AnnounceValidation.Validate(Base() with { PlayerList = new[] { new ServerPlayer { Name = new string('p', 65) } } })!.Error.Field);
        Assert.Equal("relay_address", AnnounceValidation.Validate(Base() with { RelayAddress = new string('r', 129) })!.Error.Field);
        Assert.Equal("relay_of", AnnounceValidation.Validate(Base() with { RelayOf = new string('r', 129) })!.Error.Field);
        Assert.Equal("relay_delay_seconds", AnnounceValidation.Validate(Base() with { RelayDelaySeconds = -5 })!.Error.Field);
    }
}
