using System;
using Godot;
using VortexArena.Net;
using BitReader = VortexArena.Net.BitReader;

namespace VortexArena.Game.Net;

/// <summary>
/// [T80] The client half of join access control: what this client asks for (play or spectate), the password it
/// answers a passworded server with, and the redirect a relay-enabled server sends spectators
/// (planning/specs/demo-replay-and-spectator.md §18.2).
/// </summary>
public sealed partial class ClientNet
{
    /// <summary>Sent in the handshake. The host sets it from <c>cl_connect_spectate</c> before connecting.</summary>
    public JoinIntent Intent { get; set; } = JoinIntent.Play;

    /// <summary>The join password (the <c>password</c> cvar). Read when the server's challenge asks for one, never
    /// sent in the clear: only its <see cref="JoinPassword"/> proof over this connection's challenge travels.</summary>
    public string Password { get; set; } = "";

    /// <summary>Where the server told us to go instead (its relay), or null. Like <see cref="RejectReason"/>, the
    /// host polls it and decides what to do; this class never reconnects by itself, because a redirect is a new
    /// game session (map, world, prediction), which the host owns.</summary>
    public string? RedirectAddress { get; private set; }

    /// <summary>The server's explanation that came with <see cref="RedirectAddress"/>.</summary>
    public string RedirectReason { get; private set; } = "";

    /// <summary>[T80 F2] The server said, in its accept, that it serves a replay (a demo replay host or a relay). It
    /// opens the discontinuity-marker gate for a REMOTE viewer, whose process does not host the replay itself
    /// (<see cref="VortexArena.Net.Replay.ReplayDiscontinuityPolicy.ViewerAcceptsMarkers"/>).</summary>
    public bool ServerAnnouncedReplay { get; private set; }

    /// <summary>[T80 F2] Read the accept's replay flag: a byte after the warpzone key (bit 0 = replay). Absent on a
    /// live-play server, which writes nothing after the key.</summary>
    private void ReadAcceptReplayTail(ref BitReader r)
    {
        ServerAnnouncedReplay = false;
        if (r.Remaining <= 0)
            return;
        int flags = r.ReadByte();
        ServerAnnouncedReplay = !r.BadRead && (flags & 1) != 0;
    }

    /// <summary>
    /// [T78 recorder gaps] Tell a replay host or relay which recorded player this viewer follows (0 = nobody), so it
    /// sends that player's recorded HUD in our owner block. <paramref name="owned"/>: our own camera picks the target (a
    /// local replay), so the host must not cycle it on +attack. Sent only to a server that announced a replay in its
    /// accept: a live server has no recorded players, and an older one would not know the message.
    /// </summary>
    public void SendReplayFollow(int replayId, bool owned)
    {
        if (!Accepted || !ServerAnnouncedReplay)
            return;
        _writer.Reset();
        VortexArena.Net.Replay.ReplayFollowWire.Write(_writer, replayId, owned);
        _transport.SendToServer(_writer.WrittenSpan, reliable: true);
    }

    /// <summary>The proof for the auth tail: empty unless the server asked AND we have a password. Sending an
    /// empty proof to a server that asked is how the server learns "no password set" and can say so.</summary>
    private byte[] PasswordProofFor(HandshakeWire.ChallengeFlags flags, ReadOnlySpan<byte> challenge)
    {
        if ((flags & HandshakeWire.ChallengeFlags.PasswordRequired) == 0 || string.IsNullOrEmpty(Password))
            return Array.Empty<byte>();
        return JoinPassword.Proof(Password, challenge, Identity.PublicKey);
    }

    private void HandleRedirect(ref BitReader r)
    {
        if (Accepted) return; // only meaningful as the answer to our handshake
        if (!HandshakeWire.TryReadRedirect(ref r, out string address, out string reason))
        {
            // Unusable address: treat it as a refusal so the player sees something instead of a hung loader.
            RejectReason = string.IsNullOrWhiteSpace(reason)
                ? "The server redirected to an address this client cannot use."
                : reason;
            GD.PrintErr($"[ClientNet] handshake REDIRECT with an unusable address; treated as a refusal.");
            return;
        }
        GD.Print($"[ClientNet] handshake REDIRECT to {address}: {reason}");
        RedirectReason = reason;
        RedirectAddress = address;
    }
}
