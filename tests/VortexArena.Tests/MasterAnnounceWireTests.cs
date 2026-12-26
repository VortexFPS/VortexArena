using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// What <see cref="MasterAnnounce"/> puts on the wire and what it does with the master's answer, against a
/// local HTTP listener standing in for Conductor. The announce runs on a worker, so every assertion waits on
/// the request having arrived or the log line having been written rather than on a fixed delay.
/// </summary>
public class MasterAnnounceWireTests : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ConcurrentQueue<string> _bodies = new();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly string _url;

    /// <summary>What the fake master answers: status, content type, body.</summary>
    private (int Status, string ContentType, string Body) _reply =
        (200, "application/json", """{"protocol_version":1,"state":"pending_challenge","server_id":"01TEST"}""");

    public MasterAnnounceWireTests()
    {
        // A free port, taken and released. The window in which something else could grab it is the
        // next line, and on loopback in a test run that is not a race anyone loses.
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        _url = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(_url + "/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    private async Task ServeAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }

            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                _bodies.Enqueue(await reader.ReadToEndAsync());

            var (status, contentType, body) = _reply;
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
    }

    public void Dispose()
    {
        _announce?.Dispose();
        _cts.Cancel();
        _listener.Close();
        _cts.Dispose();
    }

    private MasterAnnounce.AnnounceSnapshot Snapshot(int? queryPort) => new(
        MasterUrl: _url, Port: 26000, Hostname: "test", Map: "dance", Gametype: "dm",
        Players: 0, Bots: 0, MaxPlayers: 8, GameVersion: "test", NetProtocol: 1, Mutators: Array.Empty<string>(),
        SvPublic: 1, PasswordProtected: false, AvailableForControl: false, ControlKeyFingerprint: null,
        ReportCatalog: false, PackagePaths: Array.Empty<string>(), CatalogDownloadUrl: null, QueryPort: queryPort);

    private static bool WaitFor(Func<bool> condition, int ms = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            if (condition())
                return true;
            Thread.Sleep(20);
        }
        return condition();
    }

    /// <summary>Kept alive until the test ends: disposing cancels the worker, which would turn every
    /// response-handling assertion into one about a cancelled request.</summary>
    private MasterAnnounce? _announce;

    private JsonObject AnnounceOnce(int? queryPort)
    {
        _announce = new MasterAnnounce(() => Snapshot(queryPort), _log.Enqueue);
        _announce.Tick();
        Assert.True(WaitFor(() => !_bodies.IsEmpty), "the announce never reached the master");
        return JsonNode.Parse(_bodies.First())!.AsObject();
    }

    /// <summary>announce-v1 §3/§4: the challenge goes to query_port, so the announce has to carry the port the
    /// getinfo responder is bound to, or a server whose game socket is ENet is never listed.</summary>
    [Fact]
    public void The_Announce_Carries_The_Query_Port()
    {
        JsonObject body = AnnounceOnce(queryPort: 26001);

        Assert.Equal(26000, (int)body["port"]!);
        Assert.Equal(26001, (int)body["query_port"]!);
    }

    /// <summary>No responder bound: the field is left out entirely rather than sent as null, which is what a
    /// master that predates it expects.</summary>
    [Fact]
    public void No_Query_Port_Is_Omitted()
    {
        JsonObject body = AnnounceOnce(queryPort: null);

        Assert.False(body.ContainsKey("query_port"));
    }

    /// <summary>A 400 names the field the master refused. Read as an AnnounceResponse instead it was a
    /// deserialization error on a worker nobody observes: no log line at all.</summary>
    [Fact]
    public void A_Refusal_Is_Logged_With_The_Masters_Error_Code()
    {
        _reply = (400, "application/json",
            """{"error":{"code":"invalid_field","message":"query_port must be 1-65535","field":"query_port"}}""");

        AnnounceOnce(queryPort: 26001);

        Assert.True(WaitFor(() => _log.Any(l => l.Contains("invalid_field"))),
            "no log line named the error: " + string.Join(" | ", _log));
    }

    /// <summary>A 200 that is not an announce response (a proxy's error page) is logged, not swallowed.</summary>
    [Fact]
    public void A_Body_That_Is_Not_An_Announce_Response_Is_Logged()
    {
        _reply = (200, "text/html", "<html>maintenance</html>");

        AnnounceOnce(queryPort: 26001);

        Assert.True(WaitFor(() => _log.Any(l => l.StartsWith("master announce failed", StringComparison.Ordinal))),
            "the bad body produced no log line: " + string.Join(" | ", _log));
    }

    [Fact]
    public void ResolveRetryDelay_HandlesDelta_HttpDate_AndClamping()
    {
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromSeconds(120),
            MasterAnnounce.ResolveRetryDelay(new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(120)), now));
        Assert.Equal(TimeSpan.FromSeconds(90),
            MasterAnnounce.ResolveRetryDelay(new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(90)), now));
        Assert.Equal(MasterAnnounce.MinRetryDelay,
            MasterAnnounce.ResolveRetryDelay(new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(-30)), now));
        Assert.Equal(MasterAnnounce.MaxRetryDelay,
            MasterAnnounce.ResolveRetryDelay(new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromDays(2)), now));
        Assert.Equal(TimeSpan.FromSeconds(Conductor.Protocol.AnnounceProtocol.AnnounceIntervalSeconds),
            MasterAnnounce.ResolveRetryDelay(null, now));
    }
}
