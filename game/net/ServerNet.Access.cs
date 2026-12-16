using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using VortexArena.Net;

namespace VortexArena.Game.Net;

/// <summary>
/// [T80] Join access control on the native server: <c>sv_password</c>, the player allowlist, the spectator
/// slot count and the spectator redirect to <c>sv_relay_address</c>
/// (planning/specs/demo-replay-and-spectator.md §18.2). The decision itself is the Godot-free
/// <see cref="JoinAccess.Evaluate"/>; this partial reads the cvars, applies the decision to the peer and logs it.
/// It runs on whichever thread owns <c>_peers</c> (the sim worker under sv_threaded), like the rest of the
/// handshake.
/// </summary>
public sealed partial class ServerNet
{
    private readonly JoinFailureThrottle _joinThrottle = new();

    // Allowlist file cache: re-read only when the path or the file's write time changes, so a connect burst does
    // not hit the disk once per peer, and an operator editing the file sees it apply to the next connection.
    private string _allowlistFilePath = "";
    private DateTime _allowlistFileStamp;
    private string[] _allowlistFileLines = Array.Empty<string>();

    /// <summary>The flags sent with the SessionAuth challenge: ask for a password proof only when there is one,
    /// so a client never hands its saved password's proof to a server that did not ask (<see cref="JoinPassword"/>).</summary>
    private HandshakeWire.ChallengeFlags JoinChallengeFlags() =>
        _world.Services.Cvars.GetString("sv_password").Length > 0
            ? HandshakeWire.ChallengeFlags.PasswordRequired
            : HandshakeWire.ChallengeFlags.None;

    /// <summary>
    /// Judge a peer whose identity signature just verified. True = carry on admitting it (as a player, or as a
    /// spectator with <see cref="PeerState.SpectatorOnly"/> set). False = it was refused or redirected and is
    /// only waiting for its link to close.
    ///
    /// <para>The listen host's own client always passes: the operator is never locked out of their own server
    /// by a password they set, and on a dedicated host that client is the loopback observer.</para>
    /// </summary>
    private bool EnforceJoinAccess(int peerId, PeerState st)
    {
        if (st.IsLocalHost)
            return true;

        double now = WallSeconds;
        if (_joinThrottle.IsBlocked(st.Address, now))
        {
            RejectAndDropLater(peerId, JoinFailureThrottle.ReasonBlocked);
            GD.Print($"[ServerNet] peer {peerId} REJECTED: join throttled after repeated wrong passwords ({st.Address}).");
            return false;
        }

        JoinAccessPolicy policy = ReadJoinPolicy();
        var attempt = new JoinAttempt(st.Intent, st.IdentityFingerprint, st.AuthChallenge ?? Array.Empty<byte>(),
            st.PendingPublicKey ?? Array.Empty<byte>(), st.PasswordProof);
        JoinDecision decision = JoinAccess.Evaluate(policy, attempt, ConnectedSpectatorCount());

        switch (decision.Verdict)
        {
            case JoinVerdict.AdmitPlayer:
            case JoinVerdict.AdmitSpectator:
                if (policy.PasswordRequired)
                    _joinThrottle.RecordSuccess(st.Address);
                st.SpectatorOnly = decision.Verdict == JoinVerdict.AdmitSpectator;
                return true;

            case JoinVerdict.Redirect:
                RedirectAndDropLater(peerId, decision.RedirectAddress, decision.Reason);
                GD.Print($"[ServerNet] peer {peerId} REDIRECTED to relay {decision.RedirectAddress} " +
                         $"({st.Intent}, id {Short(st.IdentityFingerprint)}).");
                return false;

            default:
                if (decision.Reason == JoinAccess.ReasonPasswordWrong
                    && _joinThrottle.RecordFailure(st.Address, now))
                    GD.Print($"[ServerNet] {st.Address}: {JoinFailureThrottle.MaxFailures} wrong passwords, " +
                             $"blocking joins from it for {JoinFailureThrottle.BlockSeconds:0}s.");
                RejectAndDropLater(peerId, decision.Reason);
                GD.Print($"[ServerNet] peer {peerId} REJECTED: {decision.Reason} ({st.Intent}, id {Short(st.IdentityFingerprint)}).");
                return false;
        }
    }

    private static string Short(string fingerprint) => fingerprint.Length > 8 ? fingerprint[..8] : fingerprint;

    /// <summary>Spectator-intent peers currently admitted (the count <c>sv_maxspectators</c> caps).</summary>
    private int ConnectedSpectatorCount()
    {
        int n = 0;
        foreach (PeerState p in _peers.Values)
            if (p.Accepted && p.SpectatorOnly)
                n++;
        return n;
    }

    /// <summary>Read the join rules from the cvars now, so a console change applies to the next connection.</summary>
    private JoinAccessPolicy ReadJoinPolicy()
    {
        var cv = _world.Services.Cvars;
        var ignored = new List<string>();
        HashSet<string> allowlist = JoinAccessPolicy.ParseAllowlist(cv.GetString("sv_allowlist"),
            AllowlistFileLines(cv.GetString("sv_allowlist_file")), ignored);
        if (ignored.Count > 0)
            GD.PrintErr($"[ServerNet] sv_allowlist: ignored {ignored.Count} entr{(ignored.Count == 1 ? "y" : "ies")} " +
                        "that are not full 64-character player ids.");
        string spectators = cv.GetString("sv_maxspectators");
        int maxSpectators = spectators.Length == 0 ? -1 : (int)cv.GetFloat("sv_maxspectators");
        return new JoinAccessPolicy(cv.GetString("sv_password"), allowlist, maxSpectators,
            cv.GetString("sv_relay_address").Trim());
    }

    /// <summary>The lines of <c>sv_allowlist_file</c> (resolved in the user data dir), cached by write time.
    /// A missing or unreadable file contributes nothing and says so in the log: an operator who set the cvar
    /// expects a list, and an allowlist that silently shrank to the cvar alone would admit or refuse the wrong
    /// people.</summary>
    private IEnumerable<string> AllowlistFileLines(string file)
    {
        if (string.IsNullOrWhiteSpace(file))
            return Array.Empty<string>();
        try
        {
            string path = Path.IsPathRooted(file) ? file : UserPaths.Resolve(file);
            if (!File.Exists(path))
            {
                GD.PrintErr($"[ServerNet] sv_allowlist_file '{file}' not found ({path}).");
                return Array.Empty<string>();
            }
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            if (path != _allowlistFilePath || stamp != _allowlistFileStamp)
            {
                _allowlistFileLines = File.ReadAllLines(path);
                _allowlistFilePath = path;
                _allowlistFileStamp = stamp;
            }
            return _allowlistFileLines;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            GD.PrintErr($"[ServerNet] sv_allowlist_file '{file}' could not be read: {e.Message}");
            return Array.Empty<string>();
        }
    }

    /// <summary>Send <see cref="NetControl.HandshakeRedirect"/> and close the link a moment later, the same
    /// linger <see cref="RejectAndDropLater"/> uses so the address actually reaches the client.</summary>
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
        _pendingDrops.Add((peerId, WallSeconds + RejectLingerSeconds));
    }
}
