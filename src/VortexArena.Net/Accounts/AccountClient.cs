using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Conductor.Protocol;

namespace VortexArena.Net;

/// <summary>A game waiting for its player to confirm a code in the browser.</summary>
public sealed record AccountSignIn(string DeviceCode, string UserCode, string Page, string TypePage, bool HasSteam, DateTimeOffset Until, TimeSpan Interval)
{
    public override string ToString() => "AccountSignIn"; // the device code is a secret
}

public sealed record AccountKeyInfo(string Fingerprint, string Name, DateTimeOffset LinkedAt);
public sealed record AccountSessionInfo(string Id, string Kind, string Name, string? Platform, DateTimeOffset LastUsedAt, bool Current);
public sealed record AccountBanInfo(string Reason, DateTimeOffset? Until);

/// <summary>What the account server says about the signed-in player.</summary>
public sealed record AccountProfile
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool HasPassword { get; init; }
    public bool EmailConfirmed { get; init; }
    public bool TwoStep { get; init; }
    public DateTimeOffset? SteamConnectedAt { get; init; }
    public IReadOnlyList<AccountKeyInfo> Keys { get; init; } = [];
    public IReadOnlyList<AccountSessionInfo> Sessions { get; init; } = [];
    public AccountBanInfo? Ban { get; init; }
}

/// <summary><see cref="Code"/> is the server's error code, or one of the constants here.</summary>
public sealed class AccountException(string code) : Exception("account server: " + code)
{
    public const string Offline = "offline", SignedOut = "signed_out", BadAnswer = "bad_answer";
    public string Code { get; } = code;
}

/// <summary>
/// Talks to one account server (Conductor, protocol/player-accounts-v1.md there). The game never sees a password: the player
/// signs in in a browser, and the game gets a short access token and a refresh token that changes each time it is used.
/// </summary>
public sealed class AccountClient : IDisposable
{
    private const int MaxAnswer = 256 * 1024;
    private readonly HttpClient _http;
    private readonly AccountStore _store;
    private readonly TimeProvider _time;

    public string Server { get; }

    public AccountClient(string server, string folder, HttpMessageHandler? handler = null, TimeProvider? time = null)
    {
        Server = ServerFrom(server) ?? throw new ArgumentException("not an address of an account server", nameof(server));
        _store = new AccountStore(folder, Server);
        _time = time ?? TimeProvider.System;
        // No redirects: a token is for this server and not for where it points.
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(Server + "/api/v1/account/"), Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = MaxAnswer,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("VortexArena-account");
    }

    /// <summary>The address in the form the server signs with, or null when it may not be used: https, or http to this same
    /// computer. Tokens would cross the network readable otherwise.</summary>
    public static string? ServerFrom(string setting)
    {
        if (!Uri.TryCreate(setting.Trim(), UriKind.Absolute, out Uri? uri) || uri.UserInfo.Length > 0 || uri.PathAndQuery != "/" || uri.Fragment.Length > 0)
            return null;
        return uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback ? uri.GetLeftPart(UriPartial.Authority) : null;
    }

    public StoredAccount? Stored => _store.Load();

    // ---------------------------------------------------------------------------------------------- sign-in

    public async Task<AccountSignIn> StartAsync(string computer, string platform, CancellationToken ct)
    {
        JsonElement a = await SendAsync(HttpMethod.Post, "device/start", new { name = computer, platform }, null, ct).ConfigureAwait(false);
        string page = Str(a, "verification_uri_complete"), type = Str(a, "verification_uri");
        // The game opens this address in a browser, so it may only be a page of the server the player chose.
        if (!page.StartsWith(Server + "/", StringComparison.Ordinal) || !type.StartsWith(Server + "/", StringComparison.Ordinal))
            throw new AccountException(AccountException.BadAnswer);
        return new AccountSignIn(Str(a, "device_code"), Str(a, "user_code"), page, type, Flag(a, "steam"),
            _time.GetUtcNow().AddSeconds(Math.Clamp(Num(a, "expires_in"), 30, 3600)), TimeSpan.FromSeconds(Math.Clamp(Num(a, "interval"), 1, 30)));
    }

    /// <summary>The same confirmation page, reached by signing in with Steam first.</summary>
    public string SteamPage(AccountSignIn signIn) => $"{Server}/account/steam?next={Uri.EscapeDataString(signIn.Page[Server.Length..])}";

    /// <summary>Asks until the player has answered. Network trouble in between is waited out.</summary>
    public async Task WaitAsync(AccountSignIn signIn, CancellationToken ct)
    {
        TimeSpan wait = signIn.Interval;
        while (_time.GetUtcNow() < signIn.Until)
        {
            await Task.Delay(wait, _time, ct).ConfigureAwait(false);
            try
            {
                JsonElement tokens = await SendAsync(HttpMethod.Post, "device/token", new { device_code = signIn.DeviceCode }, null, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested(); // a player who pressed Cancel is not signed in at the next start
                using (await _store.LockAsync(ct).ConfigureAwait(false))
                    _store.Save(Read(tokens, ""));
                return;
            }
            catch (AccountException e) when (e.Code is "authorization_pending" or AccountException.Offline or "rate_limited") { }
            catch (AccountException e) when (e.Code == "slow_down") { wait += TimeSpan.FromSeconds(2); }
        }
        throw new AccountException("expired_token");
    }

    // -------------------------------------------------------------------------------------------- signed in

    public async Task<AccountProfile> ProfileAsync(CancellationToken ct)
    {
        JsonElement a = await CallAsync(HttpMethod.Get, "me", null, ct).ConfigureAwait(false);
        AccountProfile me;
        try { me = a.Deserialize<AccountProfile>(AnnounceProtocol.Json) ?? throw new AccountException(AccountException.BadAnswer); }
        catch (JsonException) { throw new AccountException(AccountException.BadAnswer); }
        using (await _store.LockAsync(ct).ConfigureAwait(false))
            if (_store.Load() is { } had && had.AccountId == me.Id && had.Name != me.Name)
                _store.Save(had with { Name = me.Name });
        return me;
    }

    public Task EndSessionAsync(string id, CancellationToken ct) => CallAsync(HttpMethod.Delete, "sessions/" + Uri.EscapeDataString(id), null, ct);

    /// <summary>Forgets the sign-in here in any case; tells the server when it can be reached.</summary>
    public async Task SignOutAsync(CancellationToken ct)
    {
        try { await CallAsync(HttpMethod.Post, "signout", null, ct).ConfigureAwait(false); }
        catch (AccountException) { }
        finally
        {
            using (await _store.LockAsync(CancellationToken.None).ConfigureAwait(false))
                _store.Clear();
        }
    }

    /// <summary>Shows the server that this computer's player key is the signed-in player's.</summary>
    public async Task LinkKeyAsync(PlayerIdentity key, string computer, CancellationToken ct)
    {
        string account = (_store.Load() ?? throw new AccountException(AccountException.SignedOut)).AccountId;
        JsonElement asked = await CallAsync(HttpMethod.Post, "keys/challenge", null, ct).ConfigureAwait(false);
        byte[] proof = key.SignAccountLink(Server, account, Str(asked, "challenge"));
        await CallAsync(HttpMethod.Post, "keys", new
        {
            challenge_id = Str(asked, "challenge_id"), public_key = Convert.ToBase64String(key.PublicKey), signature = Convert.ToBase64String(proof), name = computer,
        }, ct).ConfigureAwait(false);
    }

    private async Task<JsonElement> CallAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        string access = await AccessAsync(null, ct).ConfigureAwait(false);
        try { return await SendAsync(method, path, body, access, ct).ConfigureAwait(false); }
        catch (AccountException e) when (e.Code == "unauthorized")
        {
            // Another copy of the game renewed the sign-in, or the server ended it. One more try tells which.
            access = await AccessAsync(access, ct).ConfigureAwait(false);
            try { return await SendAsync(method, path, body, access, ct).ConfigureAwait(false); }
            catch (AccountException again) when (again.Code == "unauthorized") { throw new AccountException(AccountException.SignedOut); }
        }
    }

    /// <summary>An access token that should work. The server takes a second use of a refresh token for theft and ends the
    /// session, so the file is read again under the lock and the new token is stored before anything else happens.</summary>
    private async Task<string> AccessAsync(string? refused, CancellationToken ct)
    {
        using IDisposable _ = await _store.LockAsync(ct).ConfigureAwait(false);
        StoredAccount had = _store.Load() ?? throw new AccountException(AccountException.SignedOut);
        if (had.AccessToken != refused && had.AccessUntil > _time.GetUtcNow().AddSeconds(20))
            return had.AccessToken;
        try
        {
            // Not cancelled with the caller: the old token is spent the moment the server reads it.
            StoredAccount next = Read(await SendAsync(HttpMethod.Post, "token/refresh", new { refresh_token = had.RefreshToken }, null, CancellationToken.None).ConfigureAwait(false), had.Name);
            _store.Save(next);
            return next.AccessToken;
        }
        catch (AccountException e) when (e.Code == "invalid_grant")
        {
            _store.Clear();
            throw new AccountException(AccountException.SignedOut);
        }
    }

    private StoredAccount Read(JsonElement a, string name) => new(Str(a, "account_id"), Str(a, "session_id"), name, Str(a, "access_token"),
        _time.GetUtcNow().AddSeconds(Num(a, "expires_in")), Str(a, "refresh_token"));

    // --------------------------------------------------------------------------------------------------- http

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, string? access, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (access is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        if (method == HttpMethod.Post) request.Content = new StringContent(JsonSerializer.Serialize(body ?? new { }), Encoding.UTF8, "application/json");
        try
        {
            using HttpResponseMessage answer = await _http.SendAsync(request, ct).ConfigureAwait(false);
            string text = await answer.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (answer.StatusCode == HttpStatusCode.NoContent) return default;
            using JsonDocument doc = JsonDocument.Parse(text);
            if (answer.IsSuccessStatusCode) return doc.RootElement.Clone();
            throw new AccountException(doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out JsonElement e)
                && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("code", out JsonElement c) && c.ValueKind == JsonValueKind.String
                ? c.GetString()! : AccountException.BadAnswer);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new AccountException(AccountException.Offline);
        }
        catch (JsonException) { throw new AccountException(AccountException.BadAnswer); }
    }

    private static string Str(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            ? s : throw new AccountException(AccountException.BadAnswer);
    private static int Num(JsonElement a, string name) => a.TryGetProperty(name, out JsonElement v) && v.TryGetInt32(out int n) ? n : throw new AccountException(AccountException.BadAnswer);
    private static bool Flag(JsonElement a, string name) => a.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.True;

    public void Dispose() => _http.Dispose();
}
