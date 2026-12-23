using VortexArena.Common.Diagnostics;

namespace VortexArena.Net;

public enum AccountState { Off, SignedOut, Starting, Waiting, SignedIn }

/// <summary>Everything a page needs to draw, replaced as a whole. <see cref="Problem"/> is an English sentence to translate.</summary>
public sealed record AccountView(AccountState State, string Server = "", string Name = "", AccountSignIn? SignIn = null, AccountProfile? Profile = null, string? Problem = null, bool Busy = false);

/// <summary>
/// Being signed in, as the menu sees it: requests run in the background, and a page looks at <see cref="View"/> when
/// <see cref="Revision"/> has moved. Nothing here waits for the network on the caller's thread, and nothing else in the game
/// depends on it.
/// </summary>
public sealed class AccountDesk(string folder, string computer, string platform, Func<string, string, AccountClient>? connect = null) : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<string, string, AccountClient> _connect = connect ?? ((server, at) => new AccountClient(server, at));
    private AccountClient? _client;
    private CancellationTokenSource _stop = new();
    private volatile AccountView _view = new(AccountState.Off);
    private volatile int _revision;

    public AccountView View => _view;
    public int Revision => _revision;

    /// <summary>Set the server, as the player wrote it. Empty or unusable means no accounts at all.</summary>
    public void Use(string setting)
    {
        string? server = AccountClient.ServerFrom(setting);
        lock (_gate)
        {
            if (server == _client?.Server) return;
            Stop();
            _client?.Dispose();
            _client = server is null ? null : _connect(server, folder);
            if (_client is null)
            {
                if (setting.Trim().Length > 0) Log.Warn("[account] menu_account_server must be https://host, or http://localhost");
                Show(new AccountView(AccountState.Off));
                return;
            }
            Show(_client.Stored is { } had ? new AccountView(AccountState.SignedIn, server!, had.Name) : new AccountView(AccountState.SignedOut, server!));
        }
        Refresh();
    }

    /// <summary>Ask the server about the account again.</summary>
    public void Refresh()
    {
        if (_view.State == AccountState.SignedIn) Run(LoadAsync);
    }

    /// <summary>Get a code and wait for the player to confirm it. <paramref name="open"/> is called with the page to show them.</summary>
    public void SignIn(bool steam, Action<string> open)
    {
        lock (_gate)
        {
            if (_view.State is AccountState.Off or AccountState.SignedIn) return;
            Stop();
            Show(new AccountView(AccountState.Starting, _view.Server));
        }
        Run(async (client, ct) =>
        {
            AccountSignIn asked = await client.StartAsync(computer, platform, ct).ConfigureAwait(false);
            if (steam && !asked.HasSteam) throw new AccountException("no_steam");
            Show(new AccountView(AccountState.Waiting, client.Server, SignIn: asked), ct);
            open(steam ? client.SteamPage(asked) : asked.Page);
            await client.WaitAsync(asked, ct).ConfigureAwait(false);
            Show(new AccountView(AccountState.SignedIn, client.Server), ct);
            await LoadAsync(client, ct).ConfigureAwait(false);
        });
    }

    public void CancelSignIn()
    {
        lock (_gate)
        {
            if (_view.State is not (AccountState.Starting or AccountState.Waiting)) return;
            Stop();
            Show(new AccountView(AccountState.SignedOut, _view.Server));
        }
    }

    public void SignOut() => Run(async (client, ct) =>
    {
        await client.SignOutAsync(ct).ConfigureAwait(false);
        Show(new AccountView(AccountState.SignedOut, client.Server), ct);
    });

    public void EndSession(string id) => Run(async (client, ct) =>
    {
        await client.EndSessionAsync(id, ct).ConfigureAwait(false);
        await LoadAsync(client, ct).ConfigureAwait(false);
    });

    /// <param name="key">Opened only when it is needed.</param>
    public void LinkKey(Func<PlayerIdentity> key) => Run(async (client, ct) =>
    {
        using (PlayerIdentity mine = key())
            await client.LinkKeyAsync(mine, computer, ct).ConfigureAwait(false);
        await LoadAsync(client, ct).ConfigureAwait(false);
    });

    private async Task LoadAsync(AccountClient client, CancellationToken ct)
    {
        AccountProfile me = await client.ProfileAsync(ct).ConfigureAwait(false);
        Show(new AccountView(AccountState.SignedIn, client.Server, me.Name, Profile: me), ct);
    }

    private void Run(Func<AccountClient, CancellationToken, Task> work)
    {
        AccountClient client;
        CancellationToken ct;
        lock (_gate)
        {
            if (_client is null) return;
            (client, ct) = (_client, _stop.Token);
            Show(_view with { Busy = true, Problem = null });
        }
        _ = Task.Run(async () =>
        {
            try { await work(client, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception e)
            {
                string code = (e as AccountException)?.Code ?? e.GetType().Name;
                Log.Info($"[account] {code}"); // the code only: a message could quote what was sent
                lock (_gate)
                {
                    if (ct.IsCancellationRequested) return;
                    // Unreachable is not signed out: the name stays, and the page can be tried again.
                    bool still = _view.State == AccountState.SignedIn && code != AccountException.SignedOut;
                    Show(still ? _view with { Problem = Say(code), Busy = false } : new AccountView(AccountState.SignedOut, client.Server, Problem: Say(code)));
                }
            }
            finally
            {
                lock (_gate)
                    if (!ct.IsCancellationRequested && _view.Busy) Show(_view with { Busy = false });
            }
        }, CancellationToken.None);
    }

    private static string Say(string code) => code switch
    {
        AccountException.Offline => "The account server does not answer. You can play as usual.",
        AccountException.SignedOut => "You were signed out. Sign in again when you like.",
        "access_denied" => "The sign-in was turned down in the browser.",
        "expired_token" => "The code ran out before it was confirmed. Try again.",
        "rate_limited" => "Too many tries. Wait a few minutes.",
        "no_steam" => "This account server has no sign-in through Steam.",
        "key_taken" => "This computer's player key belongs to another account.",
        "too_many_keys" => "This account has too many player keys. Unlink one in the browser.",
        _ => "The account server gave an answer the game does not understand.",
    };

    /// <summary>End what is running. Held under the lock, so nothing old can show itself afterwards.</summary>
    private void Stop()
    {
        _stop.Cancel();
        _stop = new CancellationTokenSource();
    }

    private void Show(AccountView view, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (ct.IsCancellationRequested) return;
            _view = view;
            _revision++;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stop.Cancel();
            _client?.Dispose();
            _client = null;
        }
    }
}
