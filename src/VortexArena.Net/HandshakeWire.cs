namespace VortexArena.Net;

/// <summary>
/// The [T80] additions to the native handshake, as codecs the server and client share. Each one is a TAIL: it
/// is written after the fields the message already had, and a reader that finds no bytes left takes the old
/// meaning, while the older readers in this codebase never look past the fields they know. That is why the
/// protocol version did NOT move for them: a bump changes <c>NetProtocol.BuildParity</c>, and playdemo refuses
/// every .xgd whose recorded parity differs, so it would have orphaned every demo for a change the demo frames
/// never see. The one new message, <c>HandshakeRedirect</c>, is followed by a plain <c>HandshakeReject</c>
/// (<see cref="LegacyRedirectRejectText"/>) so a client that does not know it still gets a readable refusal.
///
/// <para>Message shapes after the control byte:</para>
/// <list type="bullet">
///   <item><c>HandshakeRequest</c>: parity, name, public key, then <b><c>u8 intent</c></b> (<see cref="JoinIntent"/>),
///   then <b><c>u8 client features</c></b> (<see cref="ClientFeatures"/>, [T80] relay control bar).</item>
///   <item><c>HandshakeChallenge</c>: challenge, then <b><c>u8 flags</c></b> (<see cref="ChallengeFlags"/>).</item>
///   <item><c>HandshakeAuth</c>: signature, then <b><c>u16 len + password proof</c></b> (0 = none sent).</item>
///   <item><c>HandshakeRedirect</c> (new): <c>string address, string reason</c>.</item>
///   <item><c>HandshakeAccept</c>: ..., the optional warpzone key, then <b><c>u8 flags</c></b> (<see cref="AcceptFlags"/>;
///   written by replay hosts and relays only, read and written in game/net, ClientNet.Access / ServerNet.Relay).</item>
/// </list>
/// </summary>
public static class HandshakeWire
{
    /// <summary>What the server tells the client alongside its challenge.</summary>
    [Flags]
    public enum ChallengeFlags : byte
    {
        None = 0,

        /// <summary>The server has <c>sv_password</c> set: answer with a <see cref="JoinPassword"/> proof.</summary>
        PasswordRequired = 1,
    }

    /// <summary>[T80] What a client can do beyond the base protocol, sent after its intent. A server sends a feature's
    /// messages only to a client that listed it, so a client that predates a feature (and so writes no byte here, or
    /// a zero) never receives them. Unknown bits are ignored: a newer client asking for more costs an older server
    /// nothing.</summary>
    [Flags]
    public enum ClientFeatures : byte
    {
        None = 0,

        /// <summary>The client understands <c>NetControl.RelayTimeline</c> and drives a relay viewer's control bar
        /// from it (<see cref="VortexArena.Net.Relay.RelayTimelineWire"/>).</summary>
        RelayTimeline = 1,

        /// <summary>The client understands <c>NetControl.MapPackageInfo</c> (<see cref="MapPackageWire"/>) and can
        /// automatically download a missing map <c>.pk3</c> over HTTPS on join.</summary>
        MapPackageInfo = 2,
    }

    private const ClientFeatures KnownClientFeatures = ClientFeatures.RelayTimeline | ClientFeatures.MapPackageInfo;

    /// <summary>[T80] The accept's flag byte (after the warpzone key). Only a replay host or relay writes it.</summary>
    [Flags]
    public enum AcceptFlags : byte
    {
        None = 0,

        /// <summary>This host serves a replay (a demo replay host or a relay): the client's discontinuity-marker gate
        /// opens (<c>ReplayDiscontinuityPolicy.ViewerAcceptsMarkers</c>).</summary>
        Replay = 1,

        /// <summary>This host will send <c>NetControl.RelayTimeline</c> to this client (a relay, and the client asked
        /// for it with <see cref="ClientFeatures.RelayTimeline"/>). An older client reads bit 0 only.</summary>
        RelayTimeline = 2,
    }

    public static void WriteClientFeatures(BitWriter w, ClientFeatures features) => w.WriteByte((byte)features);

    /// <summary>Read the features tail. Absent (an older client) means <see cref="ClientFeatures.None"/>; bits this
    /// build does not know are dropped.</summary>
    public static ClientFeatures ReadClientFeatures(ref BitReader r)
    {
        if (r.BadRead || r.Remaining < 1) return ClientFeatures.None;
        int v = r.ReadByte();
        return r.BadRead ? ClientFeatures.None : (ClientFeatures)(v & (int)KnownClientFeatures);
    }

    /// <summary>Longest redirect address accepted from a server. A host:port is far shorter; the cap only keeps a
    /// hostile server from handing the client something absurd to resolve and show.</summary>
    public const int MaxRedirectAddressLength = 255;

    /// <summary>Longest redirect reason shown to the player; a longer one is cut here. It goes straight into the
    /// connection-failed dialog, and a hostile server should not be able to fill the screen with it.</summary>
    public const int MaxRedirectReasonLength = 512;

    /// <summary>The <c>HandshakeReject</c> text sent right after a redirect, for clients that predate it.</summary>
    public static string LegacyRedirectRejectText(string address, string reason) =>
        string.IsNullOrWhiteSpace(reason)
            ? $"Not admitted here. Connect to {address} instead."
            : $"{reason} Connect to {address} instead.";

    public static void WriteIntent(BitWriter w, JoinIntent intent) => w.WriteByte((byte)intent);

    /// <summary>Read the intent tail. Absent (an older writer) or unknown values mean <see cref="JoinIntent.Play"/>:
    /// a client never gets MORE access by sending a value this build does not know.</summary>
    public static JoinIntent ReadIntent(ref BitReader r)
    {
        if (r.BadRead || r.Remaining < 1) return JoinIntent.Play;
        int v = r.ReadByte();
        return v == (int)JoinIntent.Spectate ? JoinIntent.Spectate : JoinIntent.Play;
    }

    public static void WriteChallengeFlags(BitWriter w, ChallengeFlags flags) => w.WriteByte((byte)flags);

    public static ChallengeFlags ReadChallengeFlags(ref BitReader r)
    {
        if (r.BadRead || r.Remaining < 1) return ChallengeFlags.None;
        return (ChallengeFlags)r.ReadByte();
    }

    public static void WritePasswordProof(BitWriter w, ReadOnlySpan<byte> proof)
    {
        w.WriteUShort(proof.Length);
        w.WriteBytes(proof);
    }

    /// <summary>Read the proof tail; empty when absent or malformed (which the server treats as "no password").</summary>
    public static byte[] ReadPasswordProof(ref BitReader r)
    {
        if (r.BadRead || r.Remaining < 2) return Array.Empty<byte>();
        int len = r.ReadUShort();
        if (len == 0 || len > 256) return Array.Empty<byte>();
        byte[] proof = r.ReadBytes(len).ToArray();
        return r.BadRead ? Array.Empty<byte>() : proof;
    }

    public static void WriteRedirect(BitWriter w, string address, string reason)
    {
        w.WriteString(address);
        w.WriteString(reason);
    }

    /// <summary>Read a redirect body. False when it is malformed or the address is empty, too long or contains
    /// characters no host:port has; the client then treats the packet as a plain refusal.</summary>
    public static bool TryReadRedirect(ref BitReader r, out string address, out string reason)
    {
        address = r.ReadString().Trim();
        reason = r.ReadString();
        if (reason.Length > MaxRedirectReasonLength)
            reason = reason[..MaxRedirectReasonLength];
        if (r.BadRead || address.Length == 0 || address.Length > MaxRedirectAddressLength)
            return false;
        foreach (char c in address)
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '@' or '?' or '#')
                return false;
        return true;
    }
}
