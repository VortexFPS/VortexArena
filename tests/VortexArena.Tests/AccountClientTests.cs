using System.Net;
using System.Text;
using System.Text.Json;
using Conductor.Protocol;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>Signing in to a player account from the game, against a stand-in for the account server.</summary>
public sealed class AccountClientTests : IDisposable
{
    private const string Server = "https://accounts.example";
    private readonly string _folder = Directory.CreateTempSubdirectory("account-").FullName;
    private readonly FakeServer _server = new();
    private readonly Clock _clock = new();

    public void Dispose() => Directory.Delete(_folder, true);

    private AccountClient Client() => new(Server, _folder, _server, _clock);
    private static CancellationToken Ct => new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;

    private void SignedIn(string access = "vat_1", string refresh = "vrt_1", int seconds = 900) =>
        new AccountStore(_folder, Server).Save(new StoredAccount("acc1", "ses1", "Player", access, _clock.GetUtcNow().AddSeconds(seconds), refresh));

    [Theory]
    [InlineData("https://accounts.example", "https://accounts.example")]
    [InlineData(" https://Accounts.Example/ ", "https://accounts.example")]
    [InlineData("https://accounts.example:8443", "https://accounts.example:8443")]
    [InlineData("http://localhost:5280", "http://localhost:5280")]
    [InlineData("http://127.0.0.1:5280/", "http://127.0.0.1:5280")]
    [InlineData("http://[::1]:5280", "http://[::1]:5280")]
    [InlineData("", null)]
    [InlineData("accounts.example", null)]
    [InlineData("http://accounts.example", null)]
    [InlineData("http://localhost.accounts.example", null)]
    [InlineData("http://192.168.1.5:5280", null)]
    [InlineData("ftp://localhost", null)]
    [InlineData("file:///c:/x", null)]
    [InlineData("https://user:pass@accounts.example", null)]
    [InlineData("https://accounts.example/path", null)]
    [InlineData("https://accounts.example/?a=b", null)]
    public void OnlyHttpsOrThisComputerIsAnAccountServer(string setting, string? expected) => Assert.Equal(expected, AccountClient.ServerFrom(setting));

    [Fact]
    public void TheStoredSignInIsNotReadableAndBelongsToOneServer()
    {
        SignedIn("vat_secret", "vrt_secret");
        var store = new AccountStore(_folder, Server);
        Assert.Equal("vrt_secret", store.Load()!.RefreshToken);
        Assert.Null(new AccountStore(_folder, "https://other.example").Load());
        Assert.DoesNotContain("vrt_secret", store.Load()!.ToString());
        Assert.Single(Directory.GetFiles(_folder));
        if (OperatingSystem.IsWindows())
        {
            string raw = Encoding.Latin1.GetString(File.ReadAllBytes(store.FilePath));
            Assert.DoesNotContain("vrt_secret", raw);
            Assert.DoesNotContain("vat_secret", raw);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.FilePath));
        }
    }

    [Fact]
    public void ADamagedFileMeansSignedOut()
    {
        SignedIn();
        var store = new AccountStore(_folder, Server);
        File.WriteAllBytes(store.FilePath, [1, 2, 3, 4]);
        Assert.Null(store.Load());
        SignedIn();
        Assert.NotNull(store.Load());
        store.Clear();
        Assert.Null(store.Load());
    }

    [Fact]
    public async Task TheGameWaitsForTheBrowserAndKeepsTheTokens()
    {
        int polls = 0;
        _server.On("device/start", _ => (200, Start()));
        _server.On("device/token", body =>
        {
            Assert.Equal("vdc_1", body.GetProperty("device_code").GetString());
            return ++polls switch { 1 => Error(400, "authorization_pending"), 2 => Error(400, "slow_down"), 3 => Error(429, "rate_limited"), _ => (200, Tokens(1)) };
        });
        using AccountClient client = Client();
        AccountSignIn asked = await client.StartAsync("DESKTOP", "windows", Ct);
        Assert.Equal("KX4 7QD", asked.UserCode);
        Assert.Equal(Server + "/account/steam?next=%2Faccount%2Fdevice%3Fcode%3DKX47QD", client.SteamPage(asked));
        await client.WaitAsync(asked, Ct);
        Assert.Equal(4, polls);
        Assert.Equal("vrt_1", client.Stored!.RefreshToken);
        Assert.Equal([3, 3, 5, 5], _clock.Waits.Select(w => (int)w.TotalSeconds));
    }

    [Theory]
    [InlineData("access_denied")]
    [InlineData("expired_token")]
    public async Task ARefusedCodeEndsTheWait(string code)
    {
        _server.On("device/start", _ => (200, Start()));
        _server.On("device/token", _ => Error(400, code));
        using AccountClient client = Client();
        AccountSignIn asked = await client.StartAsync("DESKTOP", "windows", Ct);
        Assert.Equal(code, (await Assert.ThrowsAsync<AccountException>(() => client.WaitAsync(asked, Ct))).Code);
        Assert.Null(client.Stored);
    }

    [Fact]
    public async Task ACodeNobodyConfirmsRunsOut()
    {
        _server.On("device/start", _ => (200, Start()));
        _server.On("device/token", _ => Error(400, "authorization_pending"));
        using AccountClient client = Client();
        AccountSignIn asked = await client.StartAsync("DESKTOP", "windows", Ct);
        Assert.Equal("expired_token", (await Assert.ThrowsAsync<AccountException>(() => client.WaitAsync(asked, Ct))).Code);
    }

    [Theory]
    [InlineData("https://evil.example/account/device")]
    [InlineData("https://accounts.example.evil.example/account/device")]
    [InlineData("https://accounts.example@evil.example/")]
    [InlineData("file:///c:/windows/system32/calc.exe")]
    public async Task ThePageToOpenMustBeOnTheServer(string page)
    {
        _server.On("device/start", _ => (200, Start(page)));
        using AccountClient client = Client();
        Assert.Equal(AccountException.BadAnswer, (await Assert.ThrowsAsync<AccountException>(() => client.StartAsync("DESKTOP", "windows", Ct))).Code);
    }

    [Fact]
    public async Task AnOldAccessTokenIsRenewedAndTheNewRefreshTokenKept()
    {
        SignedIn(seconds: 5);
        _server.On("token/refresh", body => { Assert.Equal("vrt_1", body.GetProperty("refresh_token").GetString()); return (200, Tokens(2)); });
        _server.On("me", _ => (200, Me()));
        using AccountClient client = Client();
        AccountProfile me = await client.ProfileAsync(Ct);
        Assert.Equal(("Vera", true, 2), (me.Name, me.TwoStep, me.Sessions.Count));
        Assert.Equal(("vat_2", "vrt_2", "Vera"), (client.Stored!.AccessToken, client.Stored.RefreshToken, client.Stored.Name));
        Assert.Equal("Bearer vat_2", _server.LastAuthorization);
    }

    [Fact]
    public async Task TwoCopiesOfTheGameNeverSpendTheSameRefreshToken()
    {
        SignedIn(seconds: 0);
        var spent = new HashSet<string>();
        int n = 1;
        _server.On("token/refresh", body =>
        {
            lock (spent)
                return spent.Add(body.GetProperty("refresh_token").GetString()!) ? (200, Tokens(++n)) : Error(401, "invalid_grant");
        });
        _server.On("me", _ => (200, Me()));
        using AccountClient one = Client(), two = Client();
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() => (i % 2 == 0 ? one : two).ProfileAsync(Ct))));
        Assert.Single(spent);
        Assert.Equal("vrt_2", one.Stored!.RefreshToken);
    }

    [Fact]
    public async Task ASessionTheServerEndedIsForgottenHere()
    {
        SignedIn();
        _server.On("me", _ => Error(401, "unauthorized"));
        _server.On("token/refresh", _ => Error(401, "invalid_grant"));
        using AccountClient client = Client();
        Assert.Equal(AccountException.SignedOut, (await Assert.ThrowsAsync<AccountException>(() => client.ProfileAsync(Ct))).Code);
        Assert.Null(client.Stored);
    }

    [Fact]
    public async Task AnUnreachableServerDoesNotSignOut()
    {
        SignedIn(seconds: 0);
        _server.On("token/refresh", _ => throw new HttpRequestException("no"));
        using AccountClient client = Client();
        Assert.Equal(AccountException.Offline, (await Assert.ThrowsAsync<AccountException>(() => client.ProfileAsync(Ct))).Code);
        Assert.NotNull(client.Stored);
        await client.SignOutAsync(Ct); // but the player can
        Assert.Null(client.Stored);
    }

    [Theory]
    [InlineData(500, "<html>")]
    [InlineData(200, "[]")]
    [InlineData(200, "null")]
    [InlineData(302, "")]
    public async Task RubbishIsAnErrorAndNotACrash(int status, string text)
    {
        SignedIn();
        _server.On("me", _ => (status, text));
        using AccountClient client = Client();
        Assert.Equal(AccountException.BadAnswer, (await Assert.ThrowsAsync<AccountException>(() => client.ProfileAsync(Ct))).Code);
    }

    [Fact]
    public async Task TheKeyProofNamesTheServerAndAccountTheGameKnows()
    {
        SignedIn();
        using PlayerIdentity key = PlayerIdentity.Generate();
        JsonElement sent = default;
        // An account id in the answer must not end up in what is signed.
        _server.On("keys/challenge", _ => (200, """{"challenge_id":"c1","challenge":"abc","account_id":"someone-else"}"""));
        _server.On("keys", body => { sent = body.Clone(); return (200, """{"fingerprint":"f"}"""); });
        using AccountClient client = Client();
        await client.LinkKeyAsync(key, "DESKTOP", Ct);
        byte[] spki = sent.GetProperty("public_key").GetBytesFromBase64(), proof = sent.GetProperty("signature").GetBytesFromBase64();
        Assert.Equal(key.PublicKey, spki);
        Assert.Equal(key.Fingerprint, AccountLink.Verify(spki, proof, Server, "acc1", "abc"));
        Assert.Null(AccountLink.Verify(spki, proof, Server, "someone-else", "abc"));
        Assert.Null(AccountLink.Verify(spki, proof, "https://other.example", "acc1", "abc"));
    }

    [Fact]
    public async Task TheDeskGoesFromSignedOutToSignedInAndBack()
    {
        bool confirmed = false;
        _server.On("device/start", _ => (200, Start()));
        _server.On("device/token", _ => Volatile.Read(ref confirmed) ? (200, Tokens(1)) : Error(400, "authorization_pending"));
        _server.On("me", _ => (200, Me()));
        _server.On("signout", _ => (204, ""));
        _clock.Hold = true;
        using var desk = new AccountDesk(_folder, "DESKTOP", "windows", (_, _) => Client());
        Assert.Equal(AccountState.Off, desk.View.State);
        desk.Use("http://not-allowed.example");
        Assert.Equal(AccountState.Off, desk.View.State);
        desk.Use(Server);
        Assert.Equal(AccountState.SignedOut, desk.View.State);

        string opened = "";
        desk.SignIn(steam: false, page => opened = page);
        await Until(() => desk.View.State == AccountState.Waiting && opened != "");
        Assert.Equal(Server + "/account/device?code=KX47QD", opened);
        desk.CancelSignIn();
        Assert.Equal(AccountState.SignedOut, desk.View.State);

        desk.SignIn(steam: false, _ => { });
        Volatile.Write(ref confirmed, true);
        _clock.Hold = false;
        await Until(() => desk.View.Profile is not null);
        Assert.Equal((AccountState.SignedIn, "Vera"), (desk.View.State, desk.View.Name));
        desk.SignOut();
        await Until(() => desk.View.State == AccountState.SignedOut);
        Assert.Null(new AccountStore(_folder, Server).Load());
    }

    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 1000 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    private static string Start(string page = Server + "/account/device?code=KX47QD") => JsonSerializer.Serialize(new
    {
        device_code = "vdc_1", user_code = "KX4 7QD", verification_uri = Server + "/account/device", verification_uri_complete = page, expires_in = 600, interval = 3, steam = true,
    });
    private static string Tokens(int n) => $$"""{"access_token":"vat_{{n}}","expires_in":900,"refresh_token":"vrt_{{n}}","account_id":"acc1","session_id":"ses1"}""";
    private static (int, string) Error(int status, string code) => (status, $$$"""{"error":{"code":"{{{code}}}","message":"x"}}""");
    private static string Me() => """
        {"id":"acc1","name":"Vera","created_at":"2026-12-01T00:00:00Z","has_password":true,"email_confirmed":true,"two_step":true,"keys":[],
         "sessions":[{"id":"ses1","kind":"game","name":"DESKTOP","platform":"windows","created_at":"2026-12-01T00:00:00Z","last_used_at":"2026-12-01T00:00:00Z","current":true},
                     {"id":"ses2","kind":"web","name":"Firefox","created_at":"2026-12-01T00:00:00Z","last_used_at":"2026-12-01T00:00:00Z","current":false}]}
        """;

    private sealed class FakeServer : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<JsonElement, (int, string)>> _answers = new();
        public string? LastAuthorization { get; private set; }
        public void On(string path, Func<JsonElement, (int, string)> answer) => _answers[path] = answer;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Yield();
            string at = request.RequestUri!.AbsoluteUri;
            Assert.StartsWith(Server + "/api/v1/account/", at);
            LastAuthorization = request.Headers.Authorization?.ToString();
            JsonElement body = request.Content is null ? default : JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)).RootElement;
            (int status, string text) = _answers[at[(Server + "/api/v1/account/").Length..]](body);
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(text) };
        }
    }

    /// <summary>A clock that jumps to the end of every wait.</summary>
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        public List<TimeSpan> Waits { get; } = new();
        public volatile bool Hold;
        public override DateTimeOffset GetUtcNow() { lock (Waits) return _now; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Hold) return new Never();
            lock (Waits) { Waits.Add(dueTime); _now += dueTime; }
            return System.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }

        private sealed class Never : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => default;
        }
    }
}
