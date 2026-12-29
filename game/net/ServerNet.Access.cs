using System;
using System.IO;
using Godot;
using VortexArena.Net;

namespace VortexArena.Game.Net;

/// <summary>
/// [T80] Join access control on the native server: <c>sv_password</c>, the player allowlist, the watch-only
/// spectator pool and the spectator redirect to <c>sv_relay_address</c>
/// (planning/specs/demo-replay-and-spectator.md §18.2). The decisions are Godot-free (<see cref="JoinGate"/>,
/// <see cref="JoinAccess.Evaluate"/>, <see cref="JoinPolicyCache"/>); this partial feeds them the server's state,
/// applies the outcome to the peer and logs it. It runs on whichever thread owns <c>_peers</c> (the sim worker
/// under sv_threaded), like the rest of the handshake.
/// </summary>
public sealed partial class ServerNet
{
    private readonly JoinGate _joinGate = new();
    private JoinPolicyCache? _joinPolicy;

    /// <summary>Connections opened beyond <c>maxplayers</c> for watch-only spectators, fixed at start from
    /// <c>sv_maxspectators</c> (<see cref="JoinAccessPolicy.SpectatorPeerReserve"/>).</summary>
    private int _spectatorReserve;

    /// <summary>The flags sent with the SessionAuth challenge: ask for a password proof only when there is one,
    /// so a client never hands its saved password's proof to a server that did not ask (<see cref="JoinPassword"/>).</summary>
    private HandshakeWire.ChallengeFlags JoinChallengeFlags() =>
        _world.Services.Cvars.GetString("sv_password").Length > 0
            ? HandshakeWire.ChallengeFlags.PasswordRequired
            : HandshakeWire.ChallengeFlags.None;

    /// <summary>The watch-only reserve for a server about to open <paramref name="maxClients"/> seats, read from
    /// <c>sv_maxspectators</c> as it stands now.</summary>
    private static int SpectatorReserveFor(VortexArena.Server.GameWorld world, int maxClients)
    {
        string text = world.Services.Cvars.GetString("sv_maxspectators");
        int cvar = text.Length == 0 ? -1 : (int)world.Services.Cvars.GetFloat("sv_maxspectators");
        return JoinAccessPolicy.SpectatorPeerReserve(cvar, maxClients);
    }

    /// <summary>
    /// Judge a peer whose identity signature just verified: the access rules, then the seat check
    /// (<see cref="JoinGate"/> owns the order). True = carry on admitting it, with
    /// <see cref="PeerState.SpectatorOnly"/> / <see cref="PeerState.MustPlay"/> set as decided. False = it was
    /// refused or redirected and is only waiting for its link to close.
    /// </summary>
    private bool AdmitThroughJoinGate(int peerId, PeerState st)
    {
        JoinAccessPolicy policy = ReadJoinPolicy();
        var attempt = new JoinAttempt(st.Intent, st.IdentityFingerprint, st.AuthChallenge ?? Array.Empty<byte>(),
            st.PendingPublicKey ?? Array.Empty<byte>(), st.PasswordProof);
        // The free-slot count is only consulted on a server that refuses spectators; skip the roster walk otherwise.
        bool slotFree = !policy.SpectatorsRefused || _world.FreeSlotsForStatus() > 0;
        var input = new JoinGateInput(st.IsLocalHost, st.Address, WallSeconds, policy, attempt,
            ConnectedSpectatorCount(), _world.Clients.SeatCount, _maxClients, slotFree);
        JoinGateOutcome outcome = _joinGate.Judge(input);
        // A play ban normally means "watch instead". Only check after the access rules (including
        // password throttling), but before ClientConnect reserves a seat or sends a join notification.
        if (outcome.MustPlay && !_world.CanAdmitRequiredPlayer(st.Address, st.IdentityFingerprint))
        {
            JoinDecision decision = policy.HasRelay
                ? new(JoinVerdict.Redirect, JoinAccess.ReasonRedirectSpectator, policy.RelayAddress)
                : new(JoinVerdict.Reject, "You can only spectate, but this server does not accept spectators.");
            outcome = new JoinGateOutcome(decision, JoinRefusal.Access);
        }

        switch (outcome.Refusal)
        {
            case JoinRefusal.None:
                st.SpectatorOnly = outcome.SpectatorOnly;
                st.MustPlay = outcome.MustPlay;
                return true;

            case JoinRefusal.ServerFull:
                // DP SV_ConnectClient's full-server check. `maxplayers` counts humans AND bots in ONE budget
                // (host_cmd.c:3070), but bots are not ENet peers, so the roster is the authority, not the transport.
                Reject(peerId, outcome.Decision.Reason);
                GD.Print($"[ServerNet] peer {peerId} REJECTED: server full ({_world.Clients.SeatCount}/{_maxClients} " +
                         $"seats: {_world.Clients.HumanCount} human, {_world.Clients.BotCount} bot; " +
                         $"{ConnectedSpectatorCount()} watch-only).");
                return false;

            case JoinRefusal.Throttled:
                RejectAndDropLater(peerId, outcome.Decision.Reason);
                GD.Print($"[ServerNet] peer {peerId} REJECTED: password checks from {outcome.ThrottleKey} are backing off " +
                         $"after repeated wrong passwords ({st.Address}).");
                return false;

            default:
                if (outcome.ThrottleDelay > 0)
                    GD.Print($"[ServerNet] {outcome.ThrottleKey}: " +
                             $"{_joinGate.Throttle.FailuresOf(outcome.ThrottleKey, WallSeconds)} wrong passwords, " +
                             $"next password check from it in {outcome.ThrottleDelay:0}s.");
                if (outcome.Decision.Verdict == JoinVerdict.Redirect)
                {
                    RedirectAndDropLater(peerId, outcome.Decision.RedirectAddress, outcome.Decision.Reason);
                    GD.Print($"[ServerNet] peer {peerId} REDIRECTED to relay {outcome.Decision.RedirectAddress} " +
                             $"({st.Intent}, id {Short(st.IdentityFingerprint)}).");
                }
                else if (outcome.Decision.WrongPassword)
                {
                    // A per-attempt cost on top of the network's backoff: the answer waits a moment.
                    RejectAfterDelay(peerId, outcome.Decision.Reason, JoinFailureThrottle.ReplyDelaySeconds);
                    GD.Print($"[ServerNet] peer {peerId} REJECTED: {outcome.Decision.Reason} " +
                             $"({st.Intent}, id {Short(st.IdentityFingerprint)}).");
                }
                else
                {
                    RejectAndDropLater(peerId, outcome.Decision.Reason);
                    GD.Print($"[ServerNet] peer {peerId} REJECTED: {outcome.Decision.Reason} " +
                             $"({st.Intent}, id {Short(st.IdentityFingerprint)}).");
                }
                return false;
        }
    }

    // Owned by the thread that owns _peers, like _pendingDrops.
    private readonly List<(int Peer, string Reason, double At)> _delayedRejects = new();

    /// <summary>Like <see cref="RejectAndDropLater"/>, but the reason is sent only after <paramref name="delay"/>
    /// seconds. The peer is marked rejected at once, so nothing it sends meanwhile is acted on.</summary>
    private void RejectAfterDelay(int peerId, string reason, double delay)
    {
        if (!_peers.TryGetValue(peerId, out PeerState? st) || st.Rejected) return;
        st.Rejected = true;
        _delayedRejects.Add((peerId, reason, WallSeconds + delay));
    }

    /// <summary>Send the held-back rejections that are due (from <see cref="PumpPendingDrops"/>).</summary>
    private void PumpDelayedRejects()
    {
        if (_delayedRejects.Count == 0) return;
        double now = WallSeconds;
        for (int i = _delayedRejects.Count - 1; i >= 0; i--)
        {
            (int peerId, string reason, double at) = _delayedRejects[i];
            if (now < at) continue;
            _delayedRejects.RemoveAt(i);
            if (!_peers.ContainsKey(peerId)) continue; // it left by itself meanwhile
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.HandshakeReject);
            _scratchWriter.WriteString(reason);
            SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
            _pendingDrops.Add((peerId, now + RejectLingerSeconds));
        }
    }

    private static string Short(string fingerprint) => fingerprint.Length > 8 ? fingerprint[..8] : fingerprint;

    /// <summary>Watch-only peers currently admitted (the count <c>sv_maxspectators</c> caps).</summary>
    private int ConnectedSpectatorCount()
    {
        int n = 0;
        foreach (PeerState p in _peers.Values)
            if (p.Accepted && p.SpectatorOnly)
                n++;
        return n;
    }

    /// <summary>The join rules from the cvars, through <see cref="JoinPolicyCache"/>: rebuilt when a cvar changes
    /// (a console change applies to the next connection) and the allowlist file re-stat'd at most every couple
    /// of seconds, so a reconnect loop costs neither disk I/O nor log lines on the sim thread.</summary>
    private JoinAccessPolicy ReadJoinPolicy()
    {
        _joinPolicy ??= new JoinPolicyCache(
            file => Path.IsPathRooted(file) ? file : UserPaths.Resolve(file),
            path =>
            {
                try
                {
                    return File.Exists(path)
                        ? new JoinPolicyCache.FileState(true, File.GetLastWriteTimeUtc(path))
                        : new JoinPolicyCache.FileState(false, default);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return new JoinPolicyCache.FileState(false, default, e.Message);
                }
            },
            File.ReadAllLines,
            message => GD.PrintErr($"[ServerNet] {message}"));
        var cv = _world.Services.Cvars;
        var cvars = new JoinPolicyCvars(cv.GetString("sv_password"), cv.GetString("sv_allowlist"),
            cv.GetString("sv_allowlist_file"), cv.GetString("sv_maxspectators"), cv.GetString("sv_relay_address"),
            _spectatorReserve);
        return _joinPolicy.Get(cvars, WallSeconds);
    }

    /// <summary>Send <see cref="NetControl.HandshakeRedirect"/> and close the link a moment later, the same
    /// linger <see cref="RejectAndDropLater"/> uses so the address actually reaches the client.
    ///
    /// <para>A <see cref="NetControl.HandshakeReject"/> naming the relay follows on the same reliable channel. A
    /// current client acts on the redirect, which arrives first, and never gets as far as the reject; a build
    /// from before [T80] does not know the redirect id, skips it, and shows the reject instead of hanging on
    /// the loading screen until the link drops. That fallback is what lets the redirect ride without a
    /// protocol version bump (which would also have orphaned every recorded demo).</para></summary>
    private void RedirectAndDropLater(int peerId, string address, string reason)
    {
        if (_peers.TryGetValue(peerId, out PeerState? st))
        {
            if (st.Rejected) return;
            st.Rejected = true;
        }
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.HandshakeRedirect);
        HandshakeWire.WriteRedirect(_scratchWriter, address, reason);
        SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.HandshakeReject);
        _scratchWriter.WriteString(HandshakeWire.LegacyRedirectRejectText(address, reason));
        SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
        _pendingDrops.Add((peerId, WallSeconds + RejectLingerSeconds));
    }
}
