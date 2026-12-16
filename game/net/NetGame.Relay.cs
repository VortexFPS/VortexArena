using System;
using Godot;
using VortexArena.Net;

namespace VortexArena.Game.Net;

// [T80] Private match servers and their relays: the NetGame side of planning/specs/demo-replay-and-spectator.md
// §18. Kept in its own partial so it does not interleave with NetGame.cs, which merges from main often.
public sealed partial class NetGame
{
    /// <summary>
    /// [T80] Callback (owned by <see cref="Shell"/>) invoked once when the server redirected this client to its
    /// relay instead of admitting it: <c>(address, reason)</c>. Shell decides whether to follow it (its
    /// <see cref="RedirectTrail"/> refuses loops) and starts a fresh client session there. Null = treat the
    /// redirect as an ordinary refusal.
    /// </summary>
    internal Action<string, string>? OnRedirect { get; set; }

    /// <summary>[T80] This session follows a server's redirect (set by Shell before the connect). It then connects
    /// as a spectator and never offers the saved password (<see cref="RedirectTrail.JoinSettings"/>).</summary>
    internal bool FollowingRedirect { get; set; }

    /// <summary>[T80] Copy the join settings onto a new client before it handshakes: the <c>password</c> cvar and
    /// whether to connect as a spectator (<c>cl_connect_spectate</c>), or the redirect-follow settings.</summary>
    private void ConfigureJoinAccess(ClientNet client)
    {
        string password = _sharedCvars?.GetString("password") ?? "";
        bool spectate = _sharedCvars is { } cv && cv.GetFloat("cl_connect_spectate") != 0f;
        (client.Password, client.Intent) = RedirectTrail.JoinSettings(password, spectate, FollowingRedirect);
    }

    /// <summary>[T80] Called from <see cref="CheckConnectionFailure"/> before the reject check. True when the server
    /// redirected us and the redirect was handed on (to <see cref="OnRedirect"/>, or failed as a refusal); the
    /// connection watchdog then stops for this instance, exactly as for a reject.</summary>
    private bool TryHandleRedirect()
    {
        if (_client?.RedirectAddress is not { } address)
            return false;
        string reason = _client.RedirectReason;
        if (OnRedirect is not { } redirect)
        {
            FailConnection(string.IsNullOrWhiteSpace(reason)
                ? $"The server sent you to {address}."
                : $"{reason} ({address})");
            return true;
        }
        _connectFailed = true; // stop polling this instance until Shell takes it down
        GD.Print($"[NetGame] redirected to {address}: {reason}");
        // Deferred: the handler tears this node down and builds the next session, which must not happen from
        // inside this node's own _Process.
        Callable.From(() => redirect(address, reason)).CallDeferred();
        return true;
    }
}
