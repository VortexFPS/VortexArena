using System.Security.Cryptography;

namespace VortexArena.Net.Relay;

/// <summary>Where one side of an uplink handshake stands.</summary>
public enum RelayHandshakeState : byte
{
    /// <summary>Nothing exchanged yet.</summary>
    Idle,
    /// <summary>Server: Hello sent, waiting for the Challenge. Relay: Challenge sent, waiting for Auth.</summary>
    AwaitingChallengeOrAuth,
    /// <summary>Server: Auth sent, waiting for Accept or Reject.</summary>
    AwaitingAccept,
    /// <summary>Both keys proven; the stream may flow.</summary>
    Established,
    /// <summary>Refused or broken; <see cref="RelayUplinkHandshake.FailureReason"/> /
    /// <see cref="RelayListenerHandshake.FailureReason"/> say why. Terminal.</summary>
    Failed,
}

/// <summary>
/// The game server's side of the uplink handshake [T80] (spec §18.3). Pure: it turns received datagrams into
/// datagrams to send, and the host owns the socket. One instance per connection attempt.
///
/// <code>
/// server                                   relay
///   Hello(magic, ver, parity, Ns, names) →
///                                        ← Challenge(ver, Nr)
///   Auth(HMAC_k(server ‖ Ns ‖ Nr ‖ parity)) →
///                                        ← Accept(stream, HMAC_k(relay ‖ Ns ‖ Nr ‖ parity ‖ stream))
///                                          | Reject(code, reason)
///   StreamConfig(delay, min, chat) →         (then the feed, F2)
/// </code>
/// </summary>
public sealed class RelayUplinkHandshake
{
    private readonly string _key;
    private readonly uint _buildParity;
    private readonly byte[] _serverNonce;
    private byte[]? _relayNonce;

    /// <param name="key"><c>sv_relay_key</c>. Must pass <see cref="RelayAuth.IsUsableKey"/>.</param>
    /// <param name="buildParity">The server's <c>NetProtocol.BuildParity()</c>.</param>
    /// <param name="serverNonce">Test seam; null = a fresh random nonce, which is what a real server uses.</param>
    public RelayUplinkHandshake(string key, uint buildParity, byte[]? serverNonce = null)
    {
        if (!RelayAuth.IsUsableKey(key))
            throw new ArgumentException($"sv_relay_key must be at least {RelayAuth.MinKeyBytes} bytes.", nameof(key));
        _key = key;
        _buildParity = buildParity;
        _serverNonce = serverNonce ?? RandomNumberGenerator.GetBytes(RelayProtocol.NonceSize);
        if (_serverNonce.Length != RelayProtocol.NonceSize)
            throw new ArgumentException("nonce size", nameof(serverNonce));
    }

    public RelayHandshakeState State { get; private set; } = RelayHandshakeState.Idle;
    public string FailureReason { get; private set; } = "";

    /// <summary>The relay's code when it refused us; <see cref="RelayRejectCode.Unspecified"/> otherwise.</summary>
    public RelayRejectCode RejectCode { get; private set; }

    /// <summary>The stream id the relay assigned, once established.</summary>
    public uint StreamId { get; private set; }

    /// <summary>Write the opening Hello.</summary>
    public void Begin(BitWriter w, string serverName, string map, string gametype)
    {
        if (State != RelayHandshakeState.Idle) throw new InvalidOperationException("handshake already started");
        new RelayHello(RelayProtocol.Version, _buildParity, _serverNonce, serverName, map, gametype).Write(w);
        State = RelayHandshakeState.AwaitingChallengeOrAuth;
    }

    /// <summary>Feed one datagram from the relay. Returns true when <paramref name="reply"/> got bytes to send.</summary>
    public bool Receive(ReadOnlySpan<byte> packet, BitWriter reply)
    {
        if (State is RelayHandshakeState.Established or RelayHandshakeState.Failed)
            return false;
        var id = RelayCodec.PeekId(packet);
        // [T80 F2] A refusal may arrive before our Hello went out: the relay refuses an unwanted address the moment it
        // connects, so the operator still reads why. Anything else this early is ignored.
        if (State == RelayHandshakeState.Idle && id != RelayMessageId.Reject)
            return false;
        var r = new BitReader(packet.Length > 0 ? packet[1..] : packet);

        if (id == RelayMessageId.Reject)
        {
            if (RelayReject.TryRead(ref r, out RelayReject? rej))
            {
                RejectCode = rej!.Code;
                return Fail($"relay refused the uplink ({rej.Code}): {rej.Reason}");
            }
            return Fail("relay refused the uplink (unreadable reason)");
        }

        if (State == RelayHandshakeState.AwaitingChallengeOrAuth)
        {
            if (id != RelayMessageId.Challenge || !RelayChallenge.TryRead(ref r, out RelayChallenge? ch))
                return Fail($"expected a relay Challenge, got {id}");
            if (ch!.Version != RelayProtocol.Version)
                return Fail($"relay protocol version {ch.Version}, this server speaks {RelayProtocol.Version}");
            _relayNonce = ch.RelayNonce;
            new RelayAuthProof(RelayAuth.ServerProof(_key, _serverNonce, _relayNonce, _buildParity)).Write(reply);
            State = RelayHandshakeState.AwaitingAccept;
            return true;
        }

        // AwaitingAccept
        if (id != RelayMessageId.Accept || !RelayAccept.TryRead(ref r, out RelayAccept? acc))
            return Fail($"expected a relay Accept, got {id}");
        byte[] expected = RelayAuth.RelayProof(_key, _serverNonce, _relayNonce!, _buildParity, acc!.StreamId);
        if (!RelayAuth.Matches(expected, acc.RelayProof))
            return Fail("the relay did not prove it holds sv_relay_key; not streaming to it");
        StreamId = acc.StreamId;
        State = RelayHandshakeState.Established;
        return false;
    }

    private bool Fail(string reason)
    {
        FailureReason = reason;
        State = RelayHandshakeState.Failed;
        return false;
    }
}

/// <summary>
/// The relay's side of the uplink handshake [T80]. Pure, one instance per incoming connection. The relay
/// answers every refusal with a <see cref="RelayReject"/> and the host closes the link after sending it.
/// Rate limiting of repeated failures per address is the host's job (spec §18.7), because it spans
/// connections; this class reports <see cref="RelayHandshakeState.Failed"/> with
/// <see cref="RelayRejectCode.BadKey"/> so the host knows when to count one.
/// </summary>
public sealed class RelayListenerHandshake
{
    private readonly string _key;
    private readonly uint _buildParity;
    private readonly uint _streamId;
    private readonly byte[] _relayNonce;
    private RelayHello? _hello;

    /// <param name="key">The relay's key; an unusable one refuses every server (<see cref="RelayRejectCode.NotConfigured"/>).</param>
    /// <param name="buildParity">The relay's own build parity: a server on a different build is refused.</param>
    /// <param name="streamId">The id to assign if this server is accepted.</param>
    /// <param name="relayNonce">Test seam; null = random.</param>
    public RelayListenerHandshake(string key, uint buildParity, uint streamId, byte[]? relayNonce = null)
    {
        _key = key ?? "";
        _buildParity = buildParity;
        _streamId = streamId;
        _relayNonce = relayNonce ?? RandomNumberGenerator.GetBytes(RelayProtocol.NonceSize);
        if (_relayNonce.Length != RelayProtocol.NonceSize)
            throw new ArgumentException("nonce size", nameof(relayNonce));
    }

    public RelayHandshakeState State { get; private set; } = RelayHandshakeState.Idle;
    public string FailureReason { get; private set; } = "";
    public RelayRejectCode RejectCode { get; private set; }

    /// <summary>What the server said about itself, once its Hello was read.</summary>
    public RelayHello? Hello => _hello;

    /// <summary>Feed one datagram from the server. Returns true when <paramref name="reply"/> got bytes to send
    /// (a Challenge, an Accept, or a Reject).</summary>
    public bool Receive(ReadOnlySpan<byte> packet, BitWriter reply)
    {
        if (State is RelayHandshakeState.Established or RelayHandshakeState.Failed)
            return false;
        var id = RelayCodec.PeekId(packet);
        var r = new BitReader(packet.Length > 0 ? packet[1..] : packet);

        if (State == RelayHandshakeState.Idle)
        {
            if (id != RelayMessageId.Hello)
                return Refuse(reply, RelayRejectCode.NotARelayClient, "not a relay uplink");
            if (!RelayHello.TryRead(ref r, out RelayHello? hello, out bool wrongMagic))
                return Refuse(reply, RelayRejectCode.NotARelayClient, wrongMagic ? "not a relay uplink" : "malformed Hello");
            if (hello!.Version != RelayProtocol.Version)
                return Refuse(reply, RelayRejectCode.VersionMismatch,
                    $"relay protocol {RelayProtocol.Version}, server sent {hello.Version}");
            if (hello.BuildParity != _buildParity)
                return Refuse(reply, RelayRejectCode.BuildMismatch,
                    $"build mismatch (relay 0x{_buildParity:X8}, server 0x{hello.BuildParity:X8}); run the same build on both");
            if (!RelayAuth.IsUsableKey(_key))
                return Refuse(reply, RelayRejectCode.NotConfigured, "this relay has no key configured");
            _hello = hello;
            new RelayChallenge(RelayProtocol.Version, _relayNonce).Write(reply);
            State = RelayHandshakeState.AwaitingChallengeOrAuth;
            return true;
        }

        // AwaitingChallengeOrAuth: the Auth.
        if (id != RelayMessageId.Auth || !RelayAuthProof.TryRead(ref r, out RelayAuthProof? auth))
            return Refuse(reply, RelayRejectCode.Unspecified, $"expected Auth, got {id}");
        byte[] expected = RelayAuth.ServerProof(_key, _hello!.ServerNonce, _relayNonce, _buildParity);
        if (!RelayAuth.Matches(expected, auth!.Proof))
            return Refuse(reply, RelayRejectCode.BadKey, "wrong relay key");
        new RelayAccept(_streamId, RelayAuth.RelayProof(_key, _hello.ServerNonce, _relayNonce, _buildParity, _streamId)).Write(reply);
        State = RelayHandshakeState.Established;
        return true;
    }

    private bool Refuse(BitWriter reply, RelayRejectCode code, string reason)
    {
        new RelayReject(code, reason).Write(reply);
        RejectCode = code;
        FailureReason = reason;
        State = RelayHandshakeState.Failed;
        return true;
    }
}
