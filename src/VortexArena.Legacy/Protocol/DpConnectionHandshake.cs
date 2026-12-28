// Port of Base/darkplaces/netconn.c NetConn_ClientFrame (the connect retry, lines 2697-2719),
// NetConn_ClientParsePacket (challenge/accept/reject/ping, lines 2146-2187 and 2304-2312),
// cl_main.c CL_EstablishConnection (the retry budget), and crypto.c (d0pk\ / d0si / d0ir / d0er
// negotiation across crypto_aeslevel 0..3).
using System.Text;
using VortexArena.Legacy.Crypto;
using VortexArena.Net;

namespace VortexArena.Legacy.Protocol;

public enum DpHandshakeState
{
    /// <summary>Not started.</summary>
    Idle,
    /// <summary>Sending getchallenge (or crypto d0si/d0er) once a second and waiting for the server.</summary>
    Connecting,
    /// <summary>The server answered <c>accept</c>; the netchan may start.</summary>
    Accepted,
    /// <summary>The server answered <c>reject</c>, or required encryption could not be negotiated; <see cref="DpConnectionHandshake.RejectReason"/> has its text.</summary>
    Rejected,
    /// <summary>Every attempt went unanswered ("Connect: failed, no reply").</summary>
    TimedOut,
}

/// <summary>
/// The connectionless exchange that precedes a DarkPlaces game connection. All of it is the
/// out-of-band packet layer <see cref="MasterServerProtocol"/> already implements: four 0xFF bytes and
/// an ASCII command (plus optional binary <c>d0_blind_id</c> crypto negotiation payloads).
///
/// <code>
/// client: getchallenge
/// server: challenge &lt;token&gt;[\0d0pk\&lt;crypto-adv&gt;]
/// [when crypto negotiated: d0si -&gt; d0ir -&gt; d0er (carrying connect\...)]
/// [plaintext path:         connect\protocol\darkplaces 3\protocols\DP7\challenge\&lt;token&gt;]
/// server: accept[\0&lt;16-byte-mac&gt;]        or: reject &lt;reason&gt;
/// </code>
/// </summary>
public sealed class DpConnectionHandshake : IDisposable
{
    private readonly string _userInfo;
    private readonly int _maxTries;
    private readonly DpCryptoClientHandshake _crypto;
    private int _remainingTries;
    private double _nextSendTime;
    private bool _disposed;

    /// <param name="userInfo">Extra <c>\key\value</c> pairs for the connect request
    /// (cls.connect_userinfo). Empty for a normal connect; names and colours are sent later, in band.</param>
    /// <param name="maxTries">How many getchallenge / handshake retries before giving up. DarkPlaces uses 10.</param>
    /// <param name="cryptoOptions">Optional crypto negotiation settings (<c>crypto_aeslevel</c>, local identity store, peer address).</param>
    public DpConnectionHandshake(string userInfo = "", int maxTries = 10, DpCryptoOptions? cryptoOptions = null)
    {
        _userInfo = userInfo ?? "";
        _maxTries = Math.Max(1, maxTries);
        _crypto = new DpCryptoClientHandshake(cryptoOptions ?? new DpCryptoOptions());
    }

    /// <summary>Seconds between handshake retries (cls.connect_nextsendtime = host.realtime + 1).</summary>
    public const double RetryInterval = 1.0;

    /// <summary>The longest challenge token echoed back. DarkPlaces builds the connect request in a
    /// 1400-byte buffer; a token that would not fit is not a token.</summary>
    public const int MaxChallengeLength = 1024;

    public DpHandshakeState State { get; private set; } = DpHandshakeState.Idle;
    public string Challenge { get; private set; } = "";
    public string RejectReason { get; private set; } = "";
    public int RemainingTries => _remainingTries;

    /// <summary>Configured client <c>crypto_aeslevel</c> (0..3).</summary>
    public int AesLevel => _crypto.AesLevel;

    /// <summary>Negotiated peer authority key fingerprint (44-char base64 SHA-256), or empty.</summary>
    public string PeerKeyFp => _crypto.SessionInfo?.PeerKeyFp ?? "";

    /// <summary>Negotiated peer identity fingerprint (44-char base64 SHA-256), or empty.</summary>
    public string PeerIdFp => _crypto.SessionInfo?.PeerIdFp ?? "";

    /// <summary>Negotiated peer identity status: 0 none, 1 unsigned, 2 CA-signed.</summary>
    public int PeerIdStatus => _crypto.SessionInfo?.PeerIdStatus ?? 0;

    /// <summary>Negotiated encryption level: 0 plaintext, 1..3 AES-256 encrypted.</summary>
    public int EncryptLevel => _crypto.SessionInfo?.EncryptLevel ?? 0;

    /// <summary>True when a cryptographic handshake completed with the peer.</summary>
    public bool CryptoAuthenticated => _crypto.SessionInfo?.Authenticated == true;

    /// <summary>Takes ownership of the negotiated AES-256 packet cipher (null when plaintext).</summary>
    public DpAesPacketCipher? TakeNegotiatedCipher() => _crypto.TakeCipher();

    /// <summary>CL_EstablishConnection: arm the retry budget and reset all per-peer crypto state.</summary>
    public void Start(double now)
    {
        _crypto.Reset();
        State = DpHandshakeState.Connecting;
        _remainingTries = _maxTries;
        // DarkPlaces sets nextsendtime to 0 so the first frame sends; "one tick ago" says the same
        // thing without assuming the caller's clock starts above zero.
        _nextSendTime = now - 1;
        Challenge = "";
        RejectReason = "";
    }

    /// <summary>Resets all handshake and ephemeral cryptographic state cleanly.</summary>
    public void Reset()
    {
        _crypto.Reset();
        State = DpHandshakeState.Idle;
        _remainingTries = 0;
        Challenge = "";
        RejectReason = "";
    }

    /// <summary>The retry half of NetConn_ClientFrame: resend getchallenge (or the pending crypto message) when due.</summary>
    public void Update(double now, List<byte[]> outgoing)
    {
        if (State != DpHandshakeState.Connecting || !(_nextSendTime < now))
            return;
        if (_remainingTries <= 0)
        {
            _crypto.Reset();
            State = DpHandshakeState.TimedOut;
            return;
        }
        _remainingTries--;
        _nextSendTime = now + RetryInterval;
        if (_crypto.LastOutgoingPacket is { } pendingCrypto)
            outgoing.Add(pendingCrypto);
        else
            outgoing.Add(RconProtocol.BuildGetChallenge());
    }

    /// <summary>
    /// Handle one datagram if it is connectionless. Returns true when it was (whether or not it meant
    /// anything), false when it is an in-band datagram for the netchan.
    /// </summary>
    public bool Receive(ReadOnlySpan<byte> datagram, double now, List<byte[]> outgoing)
    {
        if (!MasterServerProtocol.TryStripOob(datagram, out ReadOnlySpan<byte> body))
            return false;

        bool connecting = State == DpHandshakeState.Connecting;

        if (connecting && body.Length >= 10 && body[..10].SequenceEqual("challenge "u8))
        {
            ReadOnlySpan<byte> rest = body[10..];
            int nul = rest.IndexOf((byte)0);
            ReadOnlySpan<byte> token = nul >= 0 ? rest[..nul] : rest;
            ReadOnlySpan<byte> cryptoBlob = nul >= 0 && nul + 1 < rest.Length ? rest[(nul + 1)..] : ReadOnlySpan<byte>.Empty;

            if (token.Length > MaxChallengeLength)
                return true;
            Challenge = Encoding.ASCII.GetString(token);

            if (_crypto.TryBeginFromChallenge(Challenge, cryptoBlob, outgoing))
            {
                if (_crypto.Phase == DpCryptoPhase.Failed)
                {
                    State = DpHandshakeState.Rejected;
                    RejectReason = _crypto.RejectReason;
                    _crypto.Reset();
                }
                else
                {
                    _nextSendTime = now + RetryInterval;
                }
                return true;
            }

            // Plaintext connect path (permitted at crypto_aeslevel 0, 1, 2 when server offers no crypto).
            outgoing.Add(BuildConnect(Challenge, _userInfo));
            return true;
        }

        if (connecting && body.StartsWith(DpCryptoWire.VerbD0Ir))
        {
            string connectText = BuildConnectText(Challenge, _userInfo);
            _crypto.HandleD0Ir(body[DpCryptoWire.VerbD0Ir.Length..], connectText, outgoing);
            if (_crypto.Phase == DpCryptoPhase.Failed)
            {
                State = DpHandshakeState.Rejected;
                RejectReason = _crypto.RejectReason;
                _crypto.Reset();
            }
            else
            {
                _nextSendTime = now + RetryInterval;
            }
            return true;
        }

        // Crypto-authenticated accept\0<16-byte-mac>.
        if (connecting && _crypto.Phase == DpCryptoPhase.WaitingForAccept)
        {
            if (_crypto.HandleAccept(body))
            {
                State = DpHandshakeState.Accepted;
                return true;
            }
            if (_crypto.Phase == DpCryptoPhase.Failed)
            {
                State = DpHandshakeState.Rejected;
                RejectReason = _crypto.RejectReason;
                _crypto.Reset();
                return true;
            }
        }

        // Plaintext "accept" must be the whole packet (length == 6), and is never accepted when
        // crypto_aeslevel 3 or an active crypto handshake requires authenticated encryption.
        if (connecting && _crypto.Phase == DpCryptoPhase.None && _crypto.AesLevel < 3 && body.SequenceEqual("accept"u8))
        {
            State = DpHandshakeState.Accepted;
            return true;
        }

        if (connecting && body.Length > 7 && body[..7].SequenceEqual("reject "u8))
        {
            _crypto.Reset();
            State = DpHandshakeState.Rejected;
            RejectReason = Encoding.UTF8.GetString(body[7..]).TrimEnd('\0', '\n', '\r');
            return true;
        }

        // A server pings a client it has not heard from; no answer and it drops us. Valid in any state.
        if (body.StartsWith("ping"u8))
        {
            outgoing.Add(Ack());
            return true;
        }
        return true; // some other connectionless packet (ack, infoResponse, ...): ours to ignore
    }

    /// <summary>The connect request text without the 4-byte OOB header.</summary>
    public static string BuildConnectText(string challenge, string userInfo = "") =>
        "connect\\protocol\\darkplaces 3\\protocols\\" + DpProtocol.ProtocolNameDp7
            + userInfo + "\\challenge\\" + challenge;

    /// <summary>The connect request (netconn.c:2163). DarkPlaces lists every protocol it speaks in
    /// <c>protocols</c>; this client speaks one.</summary>
    public static byte[] BuildConnect(string challenge, string userInfo = "") =>
        Oob(BuildConnectText(challenge, userInfo));

    private static byte[] Ack() => Oob("ack");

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
        _crypto.Dispose();
    }
}
