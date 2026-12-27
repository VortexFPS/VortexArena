// DarkPlaces crypto.c OOB negotiation state machine:
//   Server -> Client: challenge <token>\0d0pk\<binary-advertisement>
//   Client -> Server: d0si <binary-client-hello-and-dh>
//   Server -> Client: d0ir <binary-server-dh-id-proof-mac>
//   Client -> Server: d0er <binary-client-proof-mac-and-connect>
//   Server -> Client: accept\0<16-byte-mac>
//
// Supports crypto_aeslevel 0 (disabled), 1 (opportunistic/preferred, default), 2 (prefer encrypted),
// and 3 (required — fails cleanly without plaintext fallback when peer lacks encryption).
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using VortexArena.Legacy.Protocol;
using VortexArena.Net;

namespace VortexArena.Legacy.Crypto;

/// <summary>Client crypto configuration passed to <see cref="DpConnectionHandshake"/>.</summary>
public sealed class DpCryptoOptions
{
    /// <summary>Local identity store providing player identity and trusted authority keys.</summary>
    public LegacyIdentityStore? IdentityStore { get; set; }

    /// <summary>
    /// DarkPlaces <c>crypto_aeslevel</c>:
    /// 0 = disabled, 1 = opportunistic/preferred (default), 2 = prefer encrypted, 3 = required.
    /// </summary>
    public int AesLevel { get; set; } = 1;

    /// <summary>Preferred key slot (0..15) when multiple identities exist.</summary>
    public int PreferredSlot { get; set; }

    /// <summary>Peer server address (e.g. "192.0.2.1:26000") used for binding and host-key caching.</summary>
    public string PeerAddress { get; set; } = "";
}

/// <summary>Outcome of a DarkPlaces crypto handshake negotiation.</summary>
public sealed class DpCryptoSessionInfo
{
    public string PeerKeyFp { get; init; } = "";
    public string PeerIdFp { get; init; } = "";
    public int PeerIdStatus { get; init; }
    public int EncryptLevel { get; init; }
    public bool Authenticated { get; init; }

    public PeerCryptoInfo ToPeerInfo() =>
        new(PeerKeyFp, PeerIdFp, PeerIdStatus, EncryptLevel, Authenticated);
}

internal enum DpCryptoPhase
{
    None,
    WaitingForD0Ir,
    WaitingForAccept,
    Completed,
    Failed,
}

/// <summary>
/// Shared binary wire codecs and transcript/MAC helpers for the DarkPlaces <c>d0pk\</c> / <c>d0si</c> /
/// <c>d0ir</c> / <c>d0er</c> / <c>accept</c> handshake.
/// </summary>
public static class DpCryptoWire
{
    public const byte ProtocolVersion = 1;
    public const int NonceBytes = 16;
    public const int MacBytes = 16;

    internal static ReadOnlySpan<byte> ChallengeCryptoPrefix => "d0pk\\"u8;
    internal static ReadOnlySpan<byte> VerbD0Si => "d0si "u8;
    internal static ReadOnlySpan<byte> VerbD0Ir => "d0ir "u8;
    internal static ReadOnlySpan<byte> VerbD0Er => "d0er "u8;
    internal static ReadOnlySpan<byte> VerbAcceptWithMac => "accept\0"u8;

    internal const byte FlagHasPublicId = 1 << 0;
    internal const byte FlagHasCaSchnorrSig = 1 << 1;
    internal const byte FlagHasCaRsaSig = 1 << 2;
    internal const byte FlagHasProof = 1 << 3;

    /// <summary>
    /// Builds a DarkPlaces server <c>challenge &lt;token&gt;\0d0pk\...</c> OOB datagram advertising
    /// crypto support, <paramref name="serverAesLevel"/> (0..3), and authority fingerprints.
    /// </summary>
    public static byte[] BuildChallengeWithCrypto(
        string challengeToken,
        int serverAesLevel,
        uint serverSessionId,
        IReadOnlyList<string>? authorityKeyFps = null)
    {
        byte[] prefix = Encoding.ASCII.GetBytes("challenge " + challengeToken);
        using var ms = new MemoryStream(128);
        ms.Write(MasterServerProtocol.OobHeader);
        ms.Write(prefix);
        ms.WriteByte(0); // NUL separator between challenge token and binary crypto payload
        ms.Write(ChallengeCryptoPrefix);
        ms.WriteByte(ProtocolVersion);
        ms.WriteByte((byte)Math.Clamp(serverAesLevel, 0, 3));

        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(u32, serverSessionId);
        ms.Write(u32);

        int count = Math.Min(authorityKeyFps?.Count ?? 0, LegacyIdentityStore.MaxSlots);
        ms.WriteByte((byte)count);
        for (int i = 0; i < count; i++)
        {
            byte[] fpBytes = Encoding.UTF8.GetBytes(authorityKeyFps![i]);
            D0KeyFormat.WriteBytes(ms, fpBytes);
        }

        return ms.ToArray();
    }

    /// <summary>Attempts to parse the binary crypto payload after the NUL in <c>challenge &lt;token&gt;\0...</c>.</summary>
    public static bool TryParseChallengeCrypto(
        ReadOnlySpan<byte> trailingAfterNul,
        out int serverAesLevel,
        out uint serverSessionId,
        out List<string> authorityKeyFps)
    {
        serverAesLevel = 0;
        serverSessionId = 0;
        authorityKeyFps = new List<string>();

        if (trailingAfterNul.Length < ChallengeCryptoPrefix.Length + 7)
            return false;
        if (!trailingAfterNul[..ChallengeCryptoPrefix.Length].SequenceEqual(ChallengeCryptoPrefix))
            return false;

        int offset = ChallengeCryptoPrefix.Length;
        byte version = trailingAfterNul[offset++];
        if (version != ProtocolVersion)
            return false;

        byte aes = trailingAfterNul[offset++];
        if (aes > 3)
            return false;

        serverAesLevel = aes;
        serverSessionId = BinaryPrimitives.ReadUInt32BigEndian(trailingAfterNul.Slice(offset, 4));
        offset += 4;

        int count = trailingAfterNul[offset++];
        if (count > LegacyIdentityStore.MaxSlots)
            return false;

        for (int i = 0; i < count; i++)
        {
            if (!D0KeyFormat.TryReadBytes(trailingAfterNul, ref offset, out byte[] fpBytes))
                return false;
            authorityKeyFps.Add(Encoding.UTF8.GetString(fpBytes));
        }

        return offset == trailingAfterNul.Length;
    }

    internal static int ResolveNegotiatedEncryptLevel(int clientAesLevel, int serverAesLevel, out string? error)
    {
        error = null;
        int c = Math.Clamp(clientAesLevel, 0, 3);
        int s = Math.Clamp(serverAesLevel, 0, 3);

        if (c == 3 && s == 0)
        {
            error = "Connection requires encryption (crypto_aeslevel 3), but the server has encryption disabled (crypto_aeslevel 0).";
            return -1;
        }
        if (s == 3 && c == 0)
        {
            error = "Server requires encryption (crypto_aeslevel 3), but local crypto_aeslevel is 0 (disabled).";
            return -1;
        }
        if (c == 0 || s == 0)
            return 0;

        // Both sides support encryption (>= 1).
        return Math.Max(1, Math.Min(c, s));
    }

    internal static byte[] ComputeTranscriptHash(
        string challenge,
        uint serverSessionId,
        uint clientSessionId,
        int negotiatedAesLevel,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce,
        BigInteger clientDhPub,
        BigInteger serverDhPub,
        BigInteger clientPublicId,
        BigInteger serverPublicId)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendField(hash, "dp-crypto-transcript-v1"u8);
        AppendField(hash, Encoding.UTF8.GetBytes(challenge));
        Span<byte> meta = stackalloc byte[9];
        BinaryPrimitives.WriteUInt32BigEndian(meta[..4], serverSessionId);
        BinaryPrimitives.WriteUInt32BigEndian(meta.Slice(4, 4), clientSessionId);
        meta[8] = (byte)negotiatedAesLevel;
        AppendField(hash, meta);
        AppendField(hash, clientNonce);
        AppendField(hash, serverNonce);
        AppendField(hash, D0KeyFormat.EncodeUnsignedBigEndian(clientDhPub));
        AppendField(hash, D0KeyFormat.EncodeUnsignedBigEndian(serverDhPub));
        AppendField(hash, D0KeyFormat.EncodeUnsignedBigEndian(clientPublicId));
        AppendField(hash, D0KeyFormat.EncodeUnsignedBigEndian(serverPublicId));
        return hash.GetHashAndReset();
    }

    internal static byte[] ComputeMac16(ReadOnlySpan<byte> sharedSecret, ReadOnlySpan<byte> transcriptHash, ReadOnlySpan<byte> label)
    {
        byte[] data = new byte[transcriptHash.Length + label.Length];
        transcriptHash.CopyTo(data);
        label.CopyTo(data.AsSpan(transcriptHash.Length));
        Span<byte> full = stackalloc byte[32];
        HMACSHA256.HashData(sharedSecret, data, full);
        return full[..MacBytes].ToArray();
    }

    private static void AppendField(IncrementalHash hash, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        hash.AppendData(len);
        if (!data.IsEmpty)
            hash.AppendData(data);
    }

    internal static byte[] WrapOob(ReadOnlySpan<byte> verb, ReadOnlySpan<byte> payload)
    {
        byte[] packet = new byte[4 + verb.Length + payload.Length];
        MasterServerProtocol.OobHeader.CopyTo(packet);
        verb.CopyTo(packet.AsSpan(4));
        payload.CopyTo(packet.AsSpan(4 + verb.Length));
        return packet;
    }
}

/// <summary>
/// Client-side DarkPlaces crypto handshake engine bound to one peer connection attempt.
/// Owned and driven by <see cref="DpConnectionHandshake"/>; wiped cleanly on reset/disconnect.
/// </summary>
internal sealed class DpCryptoClientHandshake : IDisposable
{
    private readonly DpCryptoOptions _options;
    private D0SchnorrGroup _group = D0BlindId.DefaultGroup;
    private D0AuthorityPublicKey? _selectedAuthority;
    private D0Identity? _selectedIdentity;
    private BigInteger _dhPrivate;
    private BigInteger _dhPublic;
    private uint _serverSessionId;
    private uint _clientSessionId;
    private byte[] _clientNonce = Array.Empty<byte>();
    private byte[]? _sharedSecret;
    private byte[]? _transcriptHash;
    private string _challenge = "";
    private bool _disposed;

    public DpCryptoClientHandshake(DpCryptoOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public DpCryptoPhase Phase { get; private set; } = DpCryptoPhase.None;
    public string RejectReason { get; private set; } = "";
    public DpCryptoSessionInfo? SessionInfo { get; private set; }
    public DpAesPacketCipher? Cipher { get; private set; }
    public byte[]? LastOutgoingPacket { get; private set; }

    public int AesLevel => Math.Clamp(_options.AesLevel, 0, 3);

    public void Reset()
    {
        Phase = DpCryptoPhase.None;
        RejectReason = "";
        SessionInfo = null;
        Cipher?.Dispose();
        Cipher = null;
        LastOutgoingPacket = null;
        WipeEphemerals();
    }

    /// <summary>
    /// Handles a server's <c>challenge &lt;token&gt;\0&lt;crypto-payload&gt;</c> extension.
    /// Returns true if crypto negotiation started or failed definitively; returns false to allow
    /// plaintext fallback when permitted by <see cref="AesLevel"/>.
    /// </summary>
    public bool TryBeginFromChallenge(
        string challengeToken,
        ReadOnlySpan<byte> trailingAfterNul,
        List<byte[]> outgoing)
    {
        Reset();
        _challenge = challengeToken;

        if (AesLevel == 0)
            return false;

        if (trailingAfterNul.IsEmpty
            || !DpCryptoWire.TryParseChallengeCrypto(
                trailingAfterNul,
                out int serverAesLevel,
                out uint serverSessionId,
                out List<string> authorityFps))
        {
            if (AesLevel == 3)
            {
                Fail("Connection requires encryption (crypto_aeslevel 3), but the server does not support DarkPlaces encryption.");
                return true;
            }
            return false;
        }

        int tentative = DpCryptoWire.ResolveNegotiatedEncryptLevel(AesLevel, serverAesLevel, out string? policyError);
        if (tentative < 0)
        {
            Fail(policyError!);
            return true;
        }

        _serverSessionId = serverSessionId;
        _clientSessionId = RandomUInt32();
        _clientNonce = RandomNumberGenerator.GetBytes(DpCryptoWire.NonceBytes);

        if (_options.IdentityStore is { } store)
        {
            (_, _selectedAuthority, _selectedIdentity) = store.SelectForPeer(authorityFps, _options.PreferredSlot);
        }
        else
        {
            _selectedAuthority = null;
            _selectedIdentity = null;
        }

        _group = _selectedIdentity?.Group ?? _selectedAuthority?.Group ?? D0BlindId.DefaultGroup;
        _dhPrivate = D0BlindId.GenerateRandomScalar(_group.Order);
        _dhPublic = BigInteger.ModPow(_group.Generator, _dhPrivate, _group.Prime);

        byte[] d0si = BuildD0SiPacket(challengeToken);
        LastOutgoingPacket = d0si;
        Phase = DpCryptoPhase.WaitingForD0Ir;
        outgoing.Add(d0si);
        return true;
    }

    /// <summary>Processes a <c>d0ir </c> reply from the server and emits <c>d0er </c> containing the bound connect string.</summary>
    public bool HandleD0Ir(ReadOnlySpan<byte> bodyAfterVerb, string connectString, List<byte[]> outgoing)
    {
        if (Phase != DpCryptoPhase.WaitingForD0Ir)
            return true;

        if (!TryParseAndVerifyD0Ir(bodyAfterVerb, out int negotiatedAes, out DpCryptoSessionInfo? peerInfo, out byte[]? sharedSecret, out byte[]? transcriptHash, out string? error))
        {
            Fail(error ?? "Server crypto handshake (d0ir) verification failed.");
            return true;
        }

        _sharedSecret = sharedSecret;
        _transcriptHash = transcriptHash;
        SessionInfo = peerInfo;

        if (negotiatedAes > 0)
            Cipher = DpAesPacketCipher.CreateFromSharedSecret(sharedSecret!, transcriptHash!, isClient: true);

        byte[] d0er = BuildD0ErPacket(connectString);
        LastOutgoingPacket = d0er;
        Phase = DpCryptoPhase.WaitingForAccept;
        outgoing.Add(d0er);
        return true;
    }

    /// <summary>Verifies <c>accept\0&lt;16-byte-mac&gt;</c> when crypto handshake is in flight.</summary>
    public bool HandleAccept(ReadOnlySpan<byte> body)
    {
        if (Phase != DpCryptoPhase.WaitingForAccept)
            return false;

        if (body.SequenceEqual("accept"u8))
        {
            Fail("Server sent unauthenticated accept without crypto authentication tag.");
            return false;
        }

        if (!body.StartsWith(DpCryptoWire.VerbAcceptWithMac))
            return false;

        if (body.Length != DpCryptoWire.VerbAcceptWithMac.Length + DpCryptoWire.MacBytes)
        {
            Fail("Server accept packet has malformed crypto authentication tag length.");
            return false;
        }

        if (_sharedSecret is null || _transcriptHash is null)
        {
            Fail("Crypto handshake secrets unavailable while verifying server accept.");
            return false;
        }

        byte[] expectedMac = DpCryptoWire.ComputeMac16(_sharedSecret, _transcriptHash, "dp-accept-v1"u8);
        if (!CryptographicOperations.FixedTimeEquals(expectedMac, body[DpCryptoWire.VerbAcceptWithMac.Length..]))
        {
            Fail("Server accept crypto authentication tag verification failed.");
            return false;
        }

        Phase = DpCryptoPhase.Completed;
        LastOutgoingPacket = null;
        if (SessionInfo is not null && !string.IsNullOrEmpty(_options.PeerAddress))
            _options.IdentityStore?.RecordPeerCrypto(_options.PeerAddress, SessionInfo.ToPeerInfo());
        WipeEphemerals();
        return true;
    }

    public DpAesPacketCipher? TakeCipher()
    {
        DpAesPacketCipher? cipher = Cipher;
        Cipher = null;
        return cipher;
    }

    private byte[] BuildD0SiPacket(string challengeToken)
    {
        using var ms = new MemoryStream(512);
        ms.WriteByte(DpCryptoWire.ProtocolVersion);
        ms.WriteByte((byte)AesLevel);

        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(u32, _serverSessionId);
        ms.Write(u32);
        BinaryPrimitives.WriteUInt32BigEndian(u32, _clientSessionId);
        ms.Write(u32);
        ms.Write(_clientNonce);

        D0KeyFormat.WriteBytes(ms, Encoding.UTF8.GetBytes(challengeToken));
        D0KeyFormat.WriteBytes(ms, Encoding.UTF8.GetBytes(_selectedAuthority?.Fingerprint ?? ""));
        D0KeyFormat.WriteBigInt(ms, _dhPublic);

        byte flags = 0;
        if (_selectedIdentity is not null)
        {
            flags |= DpCryptoWire.FlagHasPublicId;
            if (_selectedIdentity.CaSignature is not null)
                flags |= DpCryptoWire.FlagHasCaSchnorrSig;
            if (_selectedIdentity.CaRsaSignature is { Length: > 0 })
                flags |= DpCryptoWire.FlagHasCaRsaSig;
        }
        ms.WriteByte(flags);

        if (_selectedIdentity is { } id)
        {
            D0KeyFormat.WriteBigInt(ms, id.PublicId);
            if (id.CaSignature is { } ca)
            {
                D0KeyFormat.WriteBigInt(ms, ca.Challenge);
                D0KeyFormat.WriteBigInt(ms, ca.Response);
            }
            if (id.CaRsaSignature is { Length: > 0 } rsa)
                D0KeyFormat.WriteBytes(ms, rsa);
        }

        return DpCryptoWire.WrapOob(DpCryptoWire.VerbD0Si, ms.ToArray());
    }

    private bool TryParseAndVerifyD0Ir(
        ReadOnlySpan<byte> data,
        out int negotiatedAes,
        out DpCryptoSessionInfo? info,
        out byte[]? sharedSecret,
        out byte[]? transcriptHash,
        out string? error)
    {
        negotiatedAes = 0;
        info = null;
        sharedSecret = null;
        transcriptHash = null;
        error = null;

        int offset = 0;
        if (data.Length < 1 + 1 + 4 + 4 + DpCryptoWire.NonceBytes + 2)
        {
            error = "Malformed server crypto reply (d0ir too short).";
            return false;
        }

        byte version = data[offset++];
        if (version != DpCryptoWire.ProtocolVersion)
        {
            error = $"Unsupported server crypto handshake version {version}.";
            return false;
        }

        int serverNegotiatedAes = data[offset++];
        if (serverNegotiatedAes > 3)
        {
            error = "Server reported invalid encryption level.";
            return false;
        }

        uint srvSession = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        uint cliSession = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;

        if (srvSession != _serverSessionId || cliSession != _clientSessionId)
        {
            error = "Server crypto reply session ID mismatch.";
            return false;
        }

        if (AesLevel == 3 && serverNegotiatedAes == 0)
        {
            error = "Connection requires encryption (crypto_aeslevel 3), but the server declined encryption.";
            return false;
        }

        ReadOnlySpan<byte> serverNonce = data.Slice(offset, DpCryptoWire.NonceBytes);
        offset += DpCryptoWire.NonceBytes;

        if (!D0KeyFormat.TryReadBigInt(data, ref offset, out BigInteger serverDhPub)
            || !_group.IsValidPublicElement(serverDhPub))
        {
            error = "Server Diffie-Hellman public key failed subgroup validation.";
            return false;
        }

        if (offset >= data.Length)
        {
            error = "Malformed server crypto reply (missing flags).";
            return false;
        }
        byte flags = data[offset++];

        BigInteger serverPubId = BigInteger.Zero;
        D0SchnorrSignature? serverCaSig = null;
        byte[]? serverCaRsaSig = null;
        D0SchnorrSignature? serverProof = null;

        if ((flags & DpCryptoWire.FlagHasPublicId) != 0)
        {
            if (!D0KeyFormat.TryReadBigInt(data, ref offset, out serverPubId) || !_group.IsValidPublicElement(serverPubId))
            {
                error = "Server public ID failed subgroup validation.";
                return false;
            }
        }
        if ((flags & DpCryptoWire.FlagHasCaSchnorrSig) != 0)
        {
            if (!D0KeyFormat.TryReadBigInt(data, ref offset, out BigInteger caC)
                || !D0KeyFormat.TryReadBigInt(data, ref offset, out BigInteger caZ))
            {
                error = "Malformed server CA signature.";
                return false;
            }
            serverCaSig = new D0SchnorrSignature(caC, caZ);
        }
        if ((flags & DpCryptoWire.FlagHasCaRsaSig) != 0)
        {
            if (!D0KeyFormat.TryReadBytes(data, ref offset, out serverCaRsaSig))
            {
                error = "Malformed server RSA CA signature.";
                return false;
            }
        }
        if ((flags & DpCryptoWire.FlagHasProof) != 0)
        {
            if (!D0KeyFormat.TryReadBigInt(data, ref offset, out BigInteger pC)
                || !D0KeyFormat.TryReadBigInt(data, ref offset, out BigInteger pZ))
            {
                error = "Malformed server Schnorr proof.";
                return false;
            }
            serverProof = new D0SchnorrSignature(pC, pZ);
        }

        if (offset + DpCryptoWire.MacBytes != data.Length)
        {
            error = "Malformed server crypto reply (trailing/missing MAC bytes).";
            return false;
        }
        ReadOnlySpan<byte> serverMac = data.Slice(offset, DpCryptoWire.MacBytes);

        BigInteger sharedInt = BigInteger.ModPow(serverDhPub, _dhPrivate, _group.Prime);
        sharedSecret = D0KeyFormat.EncodeUnsignedBigEndian(sharedInt);

        transcriptHash = DpCryptoWire.ComputeTranscriptHash(
            _challenge,
            _serverSessionId,
            _clientSessionId,
            serverNegotiatedAes,
            _clientNonce,
            serverNonce,
            _dhPublic,
            serverDhPub,
            _selectedIdentity?.PublicId ?? BigInteger.Zero,
            serverPubId);

        byte[] expectedMac = DpCryptoWire.ComputeMac16(sharedSecret, transcriptHash, "d0ir-mac-v1"u8);
        if (!CryptographicOperations.FixedTimeEquals(expectedMac, serverMac))
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
            sharedSecret = null;
            error = "Server crypto handshake MAC verification failed.";
            return false;
        }

        string peerIdFp = "";
        int peerIdStatus = 0;
        if (serverPubId > BigInteger.One)
        {
            if (serverProof is null || !D0BlindId.VerifyHandshakeTranscript(_group, serverPubId, transcriptHash, serverProof))
            {
                CryptographicOperations.ZeroMemory(sharedSecret);
                sharedSecret = null;
                error = "Server identity Schnorr proof verification failed.";
                return false;
            }
            peerIdFp = D0KeyFormat.ComputePublicIdFingerprint(serverPubId);
            peerIdStatus = (int)D0KeyFormat.ComputeIdentityStatus(_group, serverPubId, serverCaSig, serverCaRsaSig, _selectedAuthority);
        }

        negotiatedAes = serverNegotiatedAes;
        info = new DpCryptoSessionInfo
        {
            PeerKeyFp = _selectedAuthority?.Fingerprint ?? "",
            PeerIdFp = peerIdFp,
            PeerIdStatus = peerIdStatus,
            EncryptLevel = negotiatedAes,
            Authenticated = true,
        };
        return true;
    }

    private byte[] BuildD0ErPacket(string connectString)
    {
        using var ms = new MemoryStream(512);
        ms.WriteByte(DpCryptoWire.ProtocolVersion);

        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(u32, _serverSessionId);
        ms.Write(u32);
        BinaryPrimitives.WriteUInt32BigEndian(u32, _clientSessionId);
        ms.Write(u32);

        byte flags = 0;
        D0SchnorrSignature? proof = null;
        if (_selectedIdentity is not null && _transcriptHash is not null)
        {
            flags |= DpCryptoWire.FlagHasProof;
            proof = D0BlindId.SignHandshakeTranscript(_selectedIdentity, _transcriptHash);
        }
        ms.WriteByte(flags);

        if (proof is not null)
        {
            D0KeyFormat.WriteBigInt(ms, proof.Challenge);
            D0KeyFormat.WriteBigInt(ms, proof.Response);
        }

        byte[] clientMac = DpCryptoWire.ComputeMac16(_sharedSecret!, _transcriptHash!, "d0er-mac-v1"u8);
        ms.Write(clientMac);
        D0KeyFormat.WriteBytes(ms, Encoding.UTF8.GetBytes(connectString));

        return DpCryptoWire.WrapOob(DpCryptoWire.VerbD0Er, ms.ToArray());
    }

    private void Fail(string reason)
    {
        Phase = DpCryptoPhase.Failed;
        RejectReason = reason;
        LastOutgoingPacket = null;
        Cipher?.Dispose();
        Cipher = null;
        WipeEphemerals();
    }

    private void WipeEphemerals()
    {
        _dhPrivate = BigInteger.Zero;
        _dhPublic = BigInteger.Zero;
        if (_sharedSecret is not null)
        {
            CryptographicOperations.ZeroMemory(_sharedSecret);
            _sharedSecret = null;
        }
        if (_clientNonce.Length > 0)
        {
            CryptographicOperations.ZeroMemory(_clientNonce);
            _clientNonce = Array.Empty<byte>();
        }
        _transcriptHash = null;
    }

    private static uint RandomUInt32()
    {
        Span<byte> buf = stackalloc byte[4];
        RandomNumberGenerator.Fill(buf);
        uint val = BinaryPrimitives.ReadUInt32BigEndian(buf);
        return val == 0 ? 1u : val;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Reset();
    }
}

/// <summary>
/// Server-side DarkPlaces crypto handshake responder (peer-scoped), supporting <c>crypto_aeslevel</c> 0..3,
/// mutual Schnorr authentication, CA signature verification, and AES-256 packet cipher derivation.
/// </summary>
public sealed class DpCryptoServerHandshake : IDisposable
{
    private readonly LegacyIdentityStore? _identityStore;
    private readonly int _keySlot;
    private readonly D0SchnorrGroup _group;
    private readonly D0AuthorityPublicKey? _authority;
    private readonly D0Identity? _serverIdentity;

    private string _challengeToken = "";
    private uint _serverSessionId;
    private uint _clientSessionId;
    private int _negotiatedAesLevel;
    private BigInteger _clientPublicId;
    private D0SchnorrSignature? _clientCaSig;
    private byte[]? _clientCaRsaSig;
    private byte[]? _sharedSecret;
    private byte[]? _transcriptHash;
    private bool _disposed;

    public DpCryptoServerHandshake(
        int aesLevel = 1,
        LegacyIdentityStore? identityStore = null,
        int keySlot = 0)
    {
        AesLevel = Math.Clamp(aesLevel, 0, 3);
        _identityStore = identityStore;
        _keySlot = keySlot;
        _authority = identityStore?.GetAuthorityKey(keySlot);
        _serverIdentity = identityStore?.GetIdentity(keySlot);
        _group = _serverIdentity?.Group ?? _authority?.Group ?? D0BlindId.DefaultGroup;
    }

    public int AesLevel { get; }
    public bool Accepted { get; private set; }
    public string ConnectString { get; private set; } = "";
    public DpCryptoSessionInfo? PeerSessionInfo { get; private set; }
    public DpAesPacketCipher? Cipher { get; private set; }

    /// <summary>Resets all per-peer state for a fresh connection attempt.</summary>
    public void Reset()
    {
        Accepted = false;
        ConnectString = "";
        PeerSessionInfo = null;
        Cipher?.Dispose();
        Cipher = null;
        _challengeToken = "";
        _serverSessionId = 0;
        _clientSessionId = 0;
        _negotiatedAesLevel = 0;
        _clientPublicId = BigInteger.Zero;
        _clientCaSig = null;
        _clientCaRsaSig = null;
        WipeSecrets();
    }

    /// <summary>Handles one OOB datagram from a connecting client and appends any reply to <paramref name="outgoing"/>.</summary>
    public bool Receive(ReadOnlySpan<byte> datagram, List<byte[]> outgoing, string challengeToken = "SrvTok01")
    {
        if (!MasterServerProtocol.TryStripOob(datagram, out ReadOnlySpan<byte> body))
            return false;

        if (body.SequenceEqual("getchallenge"u8))
        {
            Reset();
            _challengeToken = challengeToken;
            if (AesLevel == 0 && _serverIdentity is null && _authority is null)
            {
                outgoing.Add(Oob("challenge " + challengeToken));
                return true;
            }

            Span<byte> sid = stackalloc byte[4];
            RandomNumberGenerator.Fill(sid);
            _serverSessionId = BinaryPrimitives.ReadUInt32BigEndian(sid);
            if (_serverSessionId == 0) _serverSessionId = 1;

            List<string>? fps = _authority is not null ? new List<string> { _authority.Fingerprint } : null;
            outgoing.Add(DpCryptoWire.BuildChallengeWithCrypto(challengeToken, AesLevel, _serverSessionId, fps));
            return true;
        }

        if (body.StartsWith(DpCryptoWire.VerbD0Si))
            return HandleD0Si(body[DpCryptoWire.VerbD0Si.Length..], outgoing);

        if (body.StartsWith(DpCryptoWire.VerbD0Er))
            return HandleD0Er(body[DpCryptoWire.VerbD0Er.Length..], outgoing);

        if (body.StartsWith("connect\\"u8))
        {
            if (AesLevel == 3)
            {
                outgoing.Add(Oob("reject This server requires authentication and encryption (crypto_aeslevel 3)."));
                return true;
            }
            ConnectString = Encoding.UTF8.GetString(body);
            PeerSessionInfo = new DpCryptoSessionInfo
            {
                PeerKeyFp = "",
                PeerIdFp = "",
                PeerIdStatus = 0,
                EncryptLevel = 0,
                Authenticated = false,
            };
            Accepted = true;
            outgoing.Add(Oob("accept"));
            return true;
        }

        return false;
    }

    public DpAesPacketCipher? TakeCipher()
    {
        DpAesPacketCipher? c = Cipher;
        Cipher = null;
        return c;
    }

    private bool HandleD0Si(ReadOnlySpan<byte> data, List<byte[]> outgoing)
    {
        int offset = 0;
        if (data.Length < 1 + 1 + 4 + 4 + DpCryptoWire.NonceBytes + 6)
        {
            outgoing.Add(Oob("reject Malformed d0si packet."));
            return true;
        }

        byte version = data[offset++];
        if (version != DpCryptoWire.ProtocolVersion)
        {
            outgoing.Add(Oob($"reject Unsupported crypto version {version}."));
            return true;
        }

        int clientAes = data[offset++];
        uint srvSession = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        uint cliSession = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;

        if (srvSession != _serverSessionId)
        {
            outgoing.Add(Oob("reject Crypto session ID mismatch."));
            return true;
        }

        int negotiated = DpCryptoWire.ResolveNegotiatedEncryptLevel(clientAes, AesLevel, out string? policyError);
        if (negotiated < 0)
        {
            outgoing.Add(Oob("reject " + policyError));
            return true;
        }

        ReadOnlySpan<byte> clientNonce = data.Slice(offset, DpCryptoWire.NonceBytes);
        offset += DpCryptoWire.NonceBytes;

        if (!D0KeyFormat.TryReadBytes(data, ref offset, out byte[] challengeBytes)
            || !D0KeyFormat.TryReadBytes(data, ref offset, out _)
            || !D0KeyFormat.TryReadBigInt(data, ref offset, out BigInteger clientDhPub))
        {
            outgoing.Add(Oob("reject Malformed d0si fields."));
            return true;
        }

        string echoedChallenge = Encoding.UTF8.GetString(challengeBytes);
        if (!string.Equals(echoedChallenge, _challengeToken, StringComparison.Ordinal))
        {
            outgoing.Add(Oob("reject Challenge mismatch in crypto handshake."));
            return true;
        }

        if (!_group.IsValidPublicElement(clientDhPub))
        {
            outgoing.Add(Oob("reject Invalid client Diffie-Hellman key."));
            return true;
        }

        if (offset >= data.Length)
        {
            outgoing.Add(Oob("reject Malformed d0si flags."));
            return true;
        }
        byte flags = data[offset++];

        BigInteger clientPubId = BigInteger.Zero;
        D0SchnorrSignature? clientCaSig = null;
        byte[]? clientCaRsaSig = null;

        if ((flags & DpCryptoWire.FlagHasPublicId) != 0)
        {
            if (!D0KeyFormat.TryReadBigInt(data, ref offset, out clientPubId) || !_group.IsValidPublicElement(clientPubId))
            {
                outgoing.Add(Oob("reject Invalid client public ID."));
                return true;
            }
        }
        if ((flags & DpCryptoWire.FlagHasCaSchnorrSig) != 0)
        {
            if (!D0KeyFormat.TryReadBigInt(data, ref offset, out BigInteger caC)
                || !D0KeyFormat.TryReadBigInt(data, ref offset, out BigInteger caZ))
            {
                outgoing.Add(Oob("reject Malformed client CA signature."));
                return true;
            }
            clientCaSig = new D0SchnorrSignature(caC, caZ);
        }
        if ((flags & DpCryptoWire.FlagHasCaRsaSig) != 0)
        {
            if (!D0KeyFormat.TryReadBytes(data, ref offset, out clientCaRsaSig))
            {
                outgoing.Add(Oob("reject Malformed client RSA CA signature."));
                return true;
            }
        }

        if (offset != data.Length)
        {
            outgoing.Add(Oob("reject Unexpected trailing bytes in d0si."));
            return true;
        }

        _clientSessionId = cliSession;
        _negotiatedAesLevel = negotiated;
        _clientPublicId = clientPubId;
        _clientCaSig = clientCaSig;
        _clientCaRsaSig = clientCaRsaSig;

        BigInteger serverDhPriv = D0BlindId.GenerateRandomScalar(_group.Order);
        BigInteger serverDhPub = BigInteger.ModPow(_group.Generator, serverDhPriv, _group.Prime);
        BigInteger sharedInt = BigInteger.ModPow(clientDhPub, serverDhPriv, _group.Prime);
        _sharedSecret = D0KeyFormat.EncodeUnsignedBigEndian(sharedInt);

        byte[] serverNonce = RandomNumberGenerator.GetBytes(DpCryptoWire.NonceBytes);
        _transcriptHash = DpCryptoWire.ComputeTranscriptHash(
            _challengeToken,
            _serverSessionId,
            _clientSessionId,
            _negotiatedAesLevel,
            clientNonce,
            serverNonce,
            clientDhPub,
            serverDhPub,
            _clientPublicId,
            _serverIdentity?.PublicId ?? BigInteger.Zero);

        using var ms = new MemoryStream(512);
        ms.WriteByte(DpCryptoWire.ProtocolVersion);
        ms.WriteByte((byte)_negotiatedAesLevel);

        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(u32, _serverSessionId);
        ms.Write(u32);
        BinaryPrimitives.WriteUInt32BigEndian(u32, _clientSessionId);
        ms.Write(u32);
        ms.Write(serverNonce);
        D0KeyFormat.WriteBigInt(ms, serverDhPub);

        byte srvFlags = 0;
        D0SchnorrSignature? proof = null;
        if (_serverIdentity is not null)
        {
            srvFlags |= DpCryptoWire.FlagHasPublicId | DpCryptoWire.FlagHasProof;
            if (_serverIdentity.CaSignature is not null)
                srvFlags |= DpCryptoWire.FlagHasCaSchnorrSig;
            if (_serverIdentity.CaRsaSignature is { Length: > 0 })
                srvFlags |= DpCryptoWire.FlagHasCaRsaSig;
            proof = D0BlindId.SignHandshakeTranscript(_serverIdentity, _transcriptHash);
        }
        ms.WriteByte(srvFlags);

        if (_serverIdentity is not null)
        {
            D0KeyFormat.WriteBigInt(ms, _serverIdentity.PublicId);
            if (_serverIdentity.CaSignature is { } ca)
            {
                D0KeyFormat.WriteBigInt(ms, ca.Challenge);
                D0KeyFormat.WriteBigInt(ms, ca.Response);
            }
            if (_serverIdentity.CaRsaSignature is { Length: > 0 } rsa)
                D0KeyFormat.WriteBytes(ms, rsa);
            D0KeyFormat.WriteBigInt(ms, proof!.Challenge);
            D0KeyFormat.WriteBigInt(ms, proof.Response);
        }

        byte[] serverMac = DpCryptoWire.ComputeMac16(_sharedSecret, _transcriptHash, "d0ir-mac-v1"u8);
        ms.Write(serverMac);

        outgoing.Add(DpCryptoWire.WrapOob(DpCryptoWire.VerbD0Ir, ms.ToArray()));
        return true;
    }

    private bool HandleD0Er(ReadOnlySpan<byte> data, List<byte[]> outgoing)
    {
        if (_sharedSecret is null || _transcriptHash is null)
        {
            outgoing.Add(Oob("reject Unexpected d0er without active crypto handshake."));
            return true;
        }

        int offset = 0;
        if (data.Length < 1 + 4 + 4 + 1 + DpCryptoWire.MacBytes + 2)
        {
            outgoing.Add(Oob("reject Malformed d0er packet."));
            return true;
        }

        byte version = data[offset++];
        if (version != DpCryptoWire.ProtocolVersion)
        {
            outgoing.Add(Oob($"reject Unsupported d0er version {version}."));
            return true;
        }

        uint srvSession = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        uint cliSession = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        if (srvSession != _serverSessionId || cliSession != _clientSessionId)
        {
            outgoing.Add(Oob("reject Crypto session ID mismatch in d0er."));
            return true;
        }

        byte flags = data[offset++];
        D0SchnorrSignature? clientProof = null;
        if ((flags & DpCryptoWire.FlagHasProof) != 0)
        {
            if (!D0KeyFormat.TryReadBigInt(data, ref offset, out BigInteger pC)
                || !D0KeyFormat.TryReadBigInt(data, ref offset, out BigInteger pZ))
            {
                outgoing.Add(Oob("reject Malformed client Schnorr proof."));
                return true;
            }
            clientProof = new D0SchnorrSignature(pC, pZ);
        }

        if (offset + DpCryptoWire.MacBytes > data.Length)
        {
            outgoing.Add(Oob("reject Missing client MAC in d0er."));
            return true;
        }
        ReadOnlySpan<byte> clientMac = data.Slice(offset, DpCryptoWire.MacBytes);
        offset += DpCryptoWire.MacBytes;

        if (!D0KeyFormat.TryReadBytes(data, ref offset, out byte[] connectBytes) || offset != data.Length)
        {
            outgoing.Add(Oob("reject Malformed connect payload in d0er."));
            return true;
        }

        byte[] expectedMac = DpCryptoWire.ComputeMac16(_sharedSecret, _transcriptHash, "d0er-mac-v1"u8);
        if (!CryptographicOperations.FixedTimeEquals(expectedMac, clientMac))
        {
            outgoing.Add(Oob("reject Client crypto MAC verification failed."));
            return true;
        }

        string clientIdFp = "";
        int clientIdStatus = 0;
        if (_clientPublicId > BigInteger.One)
        {
            if (clientProof is null || !D0BlindId.VerifyHandshakeTranscript(_group, _clientPublicId, _transcriptHash, clientProof))
            {
                outgoing.Add(Oob("reject Client identity Schnorr proof verification failed."));
                return true;
            }
            clientIdFp = D0KeyFormat.ComputePublicIdFingerprint(_clientPublicId);
            clientIdStatus = (int)D0KeyFormat.ComputeIdentityStatus(_group, _clientPublicId, _clientCaSig, _clientCaRsaSig, _authority);
        }

        ConnectString = Encoding.UTF8.GetString(connectBytes);
        if (_negotiatedAesLevel > 0)
            Cipher = DpAesPacketCipher.CreateFromSharedSecret(_sharedSecret, _transcriptHash, isClient: false);

        PeerSessionInfo = new DpCryptoSessionInfo
        {
            PeerKeyFp = _authority?.Fingerprint ?? "",
            PeerIdFp = clientIdFp,
            PeerIdStatus = clientIdStatus,
            EncryptLevel = _negotiatedAesLevel,
            Authenticated = true,
        };

        byte[] acceptMac = DpCryptoWire.ComputeMac16(_sharedSecret, _transcriptHash, "dp-accept-v1"u8);
        Accepted = true;
        outgoing.Add(DpCryptoWire.WrapOob(DpCryptoWire.VerbAcceptWithMac, acceptMac));
        WipeSecrets();
        return true;
    }

    private void WipeSecrets()
    {
        if (_sharedSecret is not null)
        {
            CryptographicOperations.ZeroMemory(_sharedSecret);
            _sharedSecret = null;
        }
        _transcriptHash = null;
    }

    private static byte[] Oob(string text)
    {
        int n = Encoding.UTF8.GetByteCount(text);
        var packet = new byte[4 + n];
        MasterServerProtocol.OobHeader.CopyTo(packet);
        Encoding.UTF8.GetBytes(text, packet.AsSpan(4));
        return packet;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Reset();
    }
}
