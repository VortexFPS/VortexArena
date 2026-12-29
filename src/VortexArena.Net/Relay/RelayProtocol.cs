using System.Security.Cryptography;
using System.Text;

namespace VortexArena.Net.Relay;

/// <summary>
/// The relay uplink protocol [T80] (planning/specs/demo-replay-and-spectator.md §18): the link a game server
/// opens OUTWARD to a separate headless relay process and pushes its omniscient feed down. Spectators never
/// talk this protocol; they connect to the relay with the ordinary native client protocol.
///
/// <para>F1 built versioning, message ids, the mutual-authentication handshake, the delay and chat settings and their
/// codecs. F2 adds the feed (<see cref="RelayFeed"/>: frames, the stream header, markers, roster, acks), whose
/// payload is the demo frame encoding split out of <c>DemoFormat.Writer</c>'s seek-and-patch file logic.</para>
///
/// <para>Every message is one datagram on the uplink's reliable channel: <c>u8 RelayMessageId</c>, then the
/// body. Integers are little-endian (<see cref="BitWriter"/>).</para>
/// </summary>
public static class RelayProtocol
{
    /// <summary>"VXRL" read little-endian: the first field of <see cref="RelayHello"/>, so a relay can tell a
    /// stray native client (whose first byte is <c>HandshakeRequest</c>) or a port scanner from a game server
    /// at the first packet, and say so in its log, instead of failing a later read.</summary>
    public const uint Magic = 0x4C525856;

    /// <summary>Relay protocol version. Separate from the game's <c>NetProtocol.ProtocolVersion</c>: the uplink
    /// handshake can change without breaking clients, and vice versa. The STREAM still requires the same build
    /// on both ends (<see cref="RelayHello.BuildParity"/>), because its frames are game-protocol payloads.</summary>
    public const ushort Version = 1;

    /// <summary>Bytes in each side's handshake nonce.</summary>
    public const int NonceSize = 32;

    /// <summary>Bytes in a handshake proof (HMAC-SHA256).</summary>
    public const int ProofSize = 32;

    /// <summary>The longest relay delay either end accepts, in seconds. An hour is past any broadcast delay in
    /// use (SourceTV tops out at minutes); the cap keeps a typo from making a relay buffer a whole day.</summary>
    public const float MaxDelaySeconds = 3600f;

    /// <summary>The longest chat line carried across the uplink, in UTF-8 bytes. Matches the order of the game's
    /// own chat limits; a longer line is refused on read, not truncated, so neither end has to guess where the
    /// other cut it.</summary>
    public const int MaxChatBytes = 512;

    /// <summary>The longest display name or map/gametype string in the handshake, in UTF-8 bytes.</summary>
    public const int MaxNameBytes = 256;

    /// <summary>The longest reject reason, in UTF-8 bytes.</summary>
    public const int MaxReasonBytes = 512;
}

/// <summary>Uplink message ids. Values are wire-stable; reserved ids are listed so nobody reuses them.</summary>
public enum RelayMessageId : byte
{
    None = 0,

    // ---- handshake ----
    /// <summary>Server → relay: magic, version, build parity, server nonce, server name, map, gametype.</summary>
    Hello = 1,
    /// <summary>Relay → server: relay version and the relay's nonce.</summary>
    Challenge = 2,
    /// <summary>Server → relay: proof that the server holds <c>sv_relay_key</c>.</summary>
    Auth = 3,
    /// <summary>Relay → server: accepted; proof that the relay holds the same key, and the stream id.</summary>
    Accept = 4,
    /// <summary>Relay → server: refused, with a code and a reason. The relay closes the link after it.</summary>
    Reject = 5,

    // ---- settings (server → relay, after Accept and whenever they change) ----
    /// <summary>The delay and the chat policy the relay must apply.</summary>
    StreamConfig = 6,

    /// <summary>[T80 F2] Relay → server: cumulative feed bytes received (<see cref="RelayAck"/>), the uplink's
    /// back-pressure signal. The server keeps at most a window of unacknowledged bytes in flight.</summary>
    Ack = 7,

    // ---- the feed (F2, server → relay) ----
    /// <summary>One demo frame record of any <c>DemoFrameType</c> (keyframe, delta, event, state block, view angles),
    /// encoded by the same <c>DemoFrameEncoder</c> a <c>.xgd</c> recording uses (<see cref="RelayFeed"/>). Broadcast
    /// event packets ride here as <c>Event</c> frames, so a relay viewer gets exactly what a demo viewer gets.</summary>
    Frame = 16,
    /// <summary>The stream's demo header (map, gametype, tick rate, roster, kind): sent once, before the first frame.
    /// (Was reserved as "EventPacket" in F1; events ride <see cref="Frame"/>.)</summary>
    StreamHeader = 17,
    /// <summary>A timeline marker (kill, flag event, round edge, bookmark) at its tick.
    /// (Was reserved as "MatchBlock" in F1; the v3 state blocks ride <see cref="Frame"/> as <c>State</c> frames.)</summary>
    Marker = 18,
    /// <summary>A player who joined after the stream started (roster catch-up for the relay's recording).</summary>
    RosterEntry = 19,

    // ---- chat ----
    /// <summary>Reserved, not sent: players' public chat rides the feed as recorded chat events (an <c>Event</c>
    /// frame), so it reaches viewers in step with the DELAYED picture and lands in the relay's recording. A separate
    /// live message would show a line before the frag it reacts to.</summary>
    PlayerChat = 32,
    /// <summary>Relay → server: a chat line from a relay viewer. Only valid when the stream's
    /// <see cref="RelayChatPolicy"/> allows it; the server drops it otherwise.</summary>
    SpectatorChat = 33,

    // ---- link ----
    /// <summary>Either way: going away, with a reason.</summary>
    Bye = 48,
}

/// <summary>Why a relay refused an uplink.</summary>
public enum RelayRejectCode : byte
{
    Unspecified = 0,
    /// <summary>The first packet was not a relay Hello (wrong magic).</summary>
    NotARelayClient = 1,
    /// <summary>Different relay protocol version.</summary>
    VersionMismatch = 2,
    /// <summary>Different game build: the stream's frames would not decode.</summary>
    BuildMismatch = 3,
    /// <summary>The server's proof did not verify against the relay's key.</summary>
    BadKey = 4,
    /// <summary>This relay already carries a stream (v1 relays carry one match).</summary>
    Busy = 5,
    /// <summary>The relay has no key configured and refuses every uplink.</summary>
    NotConfigured = 6,
    /// <summary>Too many failed attempts from this address recently.</summary>
    RateLimited = 7,
}

/// <summary>Whether chat from relay viewers reaches the match server (<c>sv_relay_chat</c>). Players' public chat
/// always reaches the relay; team chat never leaves the match server.</summary>
public enum RelayChatPolicy : byte
{
    /// <summary>Spectator chat stays on the relay (<c>sv_relay_chat 0</c>, the default).</summary>
    RelayOnly = 0,
    /// <summary>Spectator chat is forwarded to the match server and shown to players (<c>sv_relay_chat 1</c>).</summary>
    SpectatorsToPlayers = 1,
}

/// <summary>
/// The uplink's shared-secret authentication (<c>sv_relay_key</c> on the server, the same key on the relay).
/// Mutual: the server proves the key to the relay (so nobody else can push a fake match into it), and the
/// relay proves it back in <see cref="RelayAccept"/> (so a server never streams an unreleased, possibly
/// zero-delay omniscient feed to an impostor that answered on the relay's address).
///
/// <para>Each proof is an HMAC-SHA256 under the key over a direction label, BOTH nonces and the build parity,
/// so a proof is only good for this one handshake, in this one direction. The key never crosses the wire.
/// The link is not encrypted after the handshake (ENet has no confidentiality); the spec's security section
/// says what that does and does not allow.</para>
/// </summary>
public static class RelayAuth
{
    private static readonly byte[] ServerLabel = Encoding.ASCII.GetBytes("vortex-relay-v1 server");
    private static readonly byte[] RelayLabel = Encoding.ASCII.GetBytes("vortex-relay-v1 relay");

    /// <summary>The server's proof, carried in <see cref="RelayAuthProof"/>.</summary>
    public static byte[] ServerProof(string key, ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> relayNonce, uint buildParity)
        => Compute(key, ServerLabel, serverNonce, relayNonce, buildParity, 0);

    /// <summary>The relay's proof, carried in <see cref="RelayAccept"/>. Also binds the stream id the relay
    /// assigned, so it cannot be altered in flight without the proof failing.</summary>
    public static byte[] RelayProof(string key, ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> relayNonce, uint buildParity, uint streamId)
        => Compute(key, RelayLabel, serverNonce, relayNonce, buildParity, streamId);

    /// <summary>Constant-time comparison. Wrong length or an empty key is a failure, never an exception.</summary>
    public static bool Matches(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
        => expected.Length == RelayProtocol.ProofSize && actual.Length == RelayProtocol.ProofSize
           && CryptographicOperations.FixedTimeEquals(expected, actual);

    /// <summary>True when <paramref name="key"/> is long enough to be worth using. A short shared secret can be
    /// guessed offline from one captured handshake, so both ends refuse to start with one (and log why).</summary>
    public static bool IsUsableKey(string? key) => key is not null && Encoding.UTF8.GetByteCount(key) >= MinKeyBytes;

    /// <summary>Minimum <c>sv_relay_key</c> length in UTF-8 bytes.</summary>
    public const int MinKeyBytes = 16;

    private static byte[] Compute(string key, byte[] label, ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> relayNonce,
        uint buildParity, uint streamId)
    {
        byte[] message = new byte[label.Length + serverNonce.Length + relayNonce.Length + 8];
        int at = 0;
        label.CopyTo(message, at); at += label.Length;
        serverNonce.CopyTo(message.AsSpan(at)); at += serverNonce.Length;
        relayNonce.CopyTo(message.AsSpan(at)); at += relayNonce.Length;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(at), buildParity); at += 4;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(at), streamId);
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(key ?? ""), message);
    }
}

/// <summary>
/// The relay delay rule [T80]: <c>sv_relay_delay</c> is what the server operator asks for, <c>sv_relay_delay_min</c>
/// is the floor the match imposes (a competitive duel may require one against ghosting), and the relay applies
/// the larger. Zero is a legal delay.
/// </summary>
public static class RelayDelay
{
    /// <summary>The delay the server sends in <see cref="RelayStreamConfig"/>: <c>max(requested, minimum)</c>,
    /// each first made finite and clamped to <c>[0, MaxDelaySeconds]</c>. A NaN or negative value reads as 0,
    /// so a broken cvar can only ever fall back to "no extra delay beyond the minimum", never below it.</summary>
    public static float Effective(float requested, float minimum)
    {
        float min = Sanitize(minimum);
        float req = Sanitize(requested);
        return req < min ? min : req;
    }

    /// <summary>Finite and within <c>[0, MaxDelaySeconds]</c>; NaN and negatives become 0.</summary>
    public static float Sanitize(float seconds)
    {
        if (!float.IsFinite(seconds) || seconds <= 0f)
            return float.IsPositiveInfinity(seconds) ? RelayProtocol.MaxDelaySeconds : 0f;
        return seconds > RelayProtocol.MaxDelaySeconds ? RelayProtocol.MaxDelaySeconds : seconds;
    }
}
