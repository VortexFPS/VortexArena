using System.Buffers.Binary;
using System.Text;
using VortexArena.Legacy.Downloads;
using VortexArena.Legacy.Protocol;

namespace VortexArena.Tools.WebSpike.RelayBudgetProbe;

public enum RelayBudgetMode
{
    /// <summary>Forward all datagrams with full metering (baseline asymmetry measurement).</summary>
    Unconstrained,
    /// <summary>Strict 1:1 return budget: cumulative S->C bytes may never exceed cumulative C->S bytes (no credit).</summary>
    StrictNoCredit,
    /// <summary>Strict 1:1 return budget with separately framed receive-credit padding consumed locally by the gateway.</summary>
    StrictWithCredit,
}

public enum RelayFrameType : byte
{
    /// <summary>Raw DarkPlaces UDP datagram: forwarded unchanged to the pinned UDP target.</summary>
    Datagram = 0x01,
    /// <summary>Receive-credit padding: consumed locally by the gateway (never sent to UDP) to fund return budget.</summary>
    ReceiveCredit = 0x02,
}

public sealed class PhaseCounters
{
    public string Phase { get; }
    public long C2SDatagrams;
    public long C2SDatagramBytes;
    public long C2SCreditFrames;
    public long C2SCreditBytes;
    public long S2CDatagramsReceived;
    public long S2CDatagramBytesReceived;
    public long S2CDatagramsForwarded;
    public long S2CDatagramBytesForwarded;
    public long S2CDatagramsDroppedBudget;
    public long S2CDatagramBytesDroppedBudget;
    public int MaxC2SDatagramBytes;
    public int MaxS2CDatagramBytes;
    public long S2CReliableFragments;
    public long S2CUnreliableDatagrams;
    public long S2COobDatagrams;
    public double StartSec;
    public double EndSec;

    public PhaseCounters(string phase, double startSec)
    {
        Phase = phase;
        StartSec = startSec;
        EndSec = startSec;
    }

    public double DurationSec => Math.Max(0.001, EndSec - StartSec);
    public double AsymmetryRatio => C2SDatagramBytes > 0 ? S2CDatagramBytesReceived / (double)C2SDatagramBytes : double.PositiveInfinity;
}

/// <summary>
/// Minimal Phase 3 gateway relay accounting &amp; enforcement core (planning/specs/legacy-web-gateway.md):
/// meters directional datagrams and bytes per phase, enforces the strict 1:1 return-budget invariant
/// (<c>cumulative_s2c_forwarded &lt;= cumulative_c2s_authenticated</c>), handles locally-consumed receive-credit
/// frames (never forwarded to UDP), and feeds a passive server-to-client observer outside the forwarding path.
/// </summary>
public sealed class MinimalGatewayRelay
{
    public const int MaxCreditFramePayload = 4096;

    /// <summary>
    /// Minimum proactive receive-credit runway recommended by live stock Xonotic 0.8.6 captures:
    /// 3,200 B dropped a 1,408 B signon burst datagram (619 B deficit), while 8,192 B achieved 0 drops
    /// across both 0-bot and 4-bot matches.
    /// </summary>
    public const int DefaultCreditHeadroomBytes = 8192;

    public RelayBudgetMode Mode { get; }
    public PassiveCurlObserver Observer { get; } = new();

    public long TotalC2SDatagramBytes { get; private set; }
    public long TotalC2SCreditBytes { get; private set; }
    public long TotalC2SAuthenticatedBytes => TotalC2SDatagramBytes + TotalC2SCreditBytes;
    public long TotalS2CReceivedBytes { get; private set; }
    public long TotalS2CForwardedBytes { get; private set; }
    public long TotalS2CDroppedBytes { get; private set; }
    public long TotalS2CDroppedDatagrams { get; private set; }

    public string? FirstBudgetDropPhase { get; private set; }
    public int FirstBudgetDropPacketSize { get; private set; }
    public long FirstBudgetDropDeficit { get; private set; }
    public string? FirstBudgetDropKind { get; private set; }

    private readonly List<PhaseCounters> _phases = new();
    private PhaseCounters _current;

    public IReadOnlyList<PhaseCounters> Phases => _phases;

    public MinimalGatewayRelay(RelayBudgetMode mode, double startSec = 0)
    {
        Mode = mode;
        _current = new PhaseCounters("handshake", startSec);
        _phases.Add(_current);
    }

    public void EnterPhase(string phase, double nowSec)
    {
        if (_current.Phase == phase) return;
        _current.EndSec = nowSec;
        _current = new PhaseCounters(phase, nowSec);
        _phases.Add(_current);
    }

    public void TouchTime(double nowSec) => _current.EndSec = Math.Max(_current.EndSec, nowSec);

    public long RemainingReturnBudget => TotalC2SAuthenticatedBytes - TotalS2CForwardedBytes;

    /// <summary>Encode a browser->gateway frame: [1-byte type][payload].</summary>
    public static byte[] FrameDatagram(ReadOnlySpan<byte> datagram)
    {
        byte[] frame = new byte[1 + datagram.Length];
        frame[0] = (byte)RelayFrameType.Datagram;
        datagram.CopyTo(frame.AsSpan(1));
        return frame;
    }

    /// <summary>Encode a browser->gateway receive-credit frame consumed locally by the gateway.</summary>
    public static byte[] FrameCredit(int payloadBytes)
    {
        int clamped = Math.Clamp(payloadBytes, 1, MaxCreditFramePayload);
        byte[] frame = new byte[1 + clamped];
        frame[0] = (byte)RelayFrameType.ReceiveCredit;
        return frame;
    }

    /// <summary>
    /// Process one authenticated browser->gateway frame. Returns the raw UDP datagram to forward to the
    /// pinned game server, or <c>null</c> when the frame was receive credit consumed locally.
    /// </summary>
    public byte[]? OnBrowserFrame(ReadOnlySpan<byte> frame, double nowSec)
    {
        TouchTime(nowSec);
        if (frame.Length < 2)
            throw new InvalidOperationException("Invalid browser relay frame.");

        var kind = (RelayFrameType)frame[0];
        ReadOnlySpan<byte> payload = frame[1..];
        switch (kind)
        {
            case RelayFrameType.Datagram:
                TotalC2SDatagramBytes += payload.Length;
                _current.C2SDatagrams++;
                _current.C2SDatagramBytes += payload.Length;
                if (payload.Length > _current.MaxC2SDatagramBytes)
                    _current.MaxC2SDatagramBytes = payload.Length;
                return payload.ToArray();

            case RelayFrameType.ReceiveCredit:
                if (payload.Length > MaxCreditFramePayload)
                    throw new InvalidOperationException($"Credit frame exceeds cap ({MaxCreditFramePayload} B).");
                TotalC2SCreditBytes += payload.Length;
                _current.C2SCreditFrames++;
                _current.C2SCreditBytes += payload.Length;
                return null; // NEVER sent to UDP

            default:
                throw new InvalidOperationException($"Unknown relay frame type 0x{frame[0]:X2}.");
        }
    }

    /// <summary>
    /// Process one UDP datagram received from the pinned DarkPlaces server. Always observes passively
    /// without mutating or ACKing, and enforces the strict 1:1 return budget when configured.
    /// </summary>
    public bool TryForwardServerDatagram(ReadOnlySpan<byte> datagram, double nowSec)
    {
        TouchTime(nowSec);
        TotalS2CReceivedBytes += datagram.Length;
        _current.S2CDatagramsReceived++;
        _current.S2CDatagramBytesReceived += datagram.Length;
        if (datagram.Length > _current.MaxS2CDatagramBytes)
            _current.MaxS2CDatagramBytes = datagram.Length;

        string pktKind = ClassifyServerDatagram(datagram);
        if (pktKind == "oob") _current.S2COobDatagrams++;
        else if (pktKind == "reliable-frag") _current.S2CReliableFragments++;
        else if (pktKind == "unreliable") _current.S2CUnreliableDatagrams++;

        // Passive observer runs outside the forwarding path without ACKing or mutating datagrams.
        Observer.ObserveServerDatagram(datagram);

        if (Mode != RelayBudgetMode.Unconstrained)
        {
            long nextForwarded = TotalS2CForwardedBytes + datagram.Length;
            if (nextForwarded > TotalC2SAuthenticatedBytes)
            {
                TotalS2CDroppedDatagrams++;
                TotalS2CDroppedBytes += datagram.Length;
                _current.S2CDatagramsDroppedBudget++;
                _current.S2CDatagramBytesDroppedBudget += datagram.Length;
                if (FirstBudgetDropPhase is null)
                {
                    FirstBudgetDropPhase = _current.Phase;
                    FirstBudgetDropPacketSize = datagram.Length;
                    FirstBudgetDropDeficit = nextForwarded - TotalC2SAuthenticatedBytes;
                    FirstBudgetDropKind = pktKind;
                }
                return false;
            }
        }

        TotalS2CForwardedBytes += datagram.Length;
        _current.S2CDatagramsForwarded++;
        _current.S2CDatagramBytesForwarded += datagram.Length;
        return true;
    }

    public static string ClassifyServerDatagram(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length >= 4 && datagram[0] == 0xFF && datagram[1] == 0xFF && datagram[2] == 0xFF && datagram[3] == 0xFF)
            return "oob";
        if (datagram.Length < DpProtocol.NetHeaderSize)
            return "short";
        uint header = BinaryPrimitives.ReadUInt32BigEndian(datagram);
        uint flags = header & ~DpProtocol.NetFlagLengthMask;
        if ((flags & DpProtocol.NetFlagData) != 0) return "reliable-frag";
        if ((flags & DpProtocol.NetFlagUnreliable) != 0) return "unreliable";
        if ((flags & DpProtocol.NetFlagAck) != 0) return "ack";
        return "other";
    }
}

/// <summary>
/// Passive server-to-client DP7 observer (planning/specs/legacy-web-gateway.md):
/// reassembles reliable <c>NETFLAG_DATA</c>/<c>NETFLAG_EOM</c> fragments without ever sending ACKs or
/// modifying datagrams, parses the completed server message using <see cref="DpServerMessageParser"/>,
/// feeds <c>svc_stufftext</c> into <see cref="DpStuffTextBuffer"/>, and authorizes advertised
/// <c>curl --pak ...</c> URLs via <see cref="DpCurlCommand.Parse"/>. Fails closed if observer state desyncs.
/// </summary>
public sealed class PassiveCurlObserver : IDpClientHandler
{
    private readonly byte[] _reassembly = new byte[DpProtocol.NetMaxMessage];
    private int _reassemblyLen;
    private uint _expectedSeq;
    private readonly DpStuffTextBuffer _stuff = new();
    private readonly List<string> _lines = new();
    private readonly DpServerMessageParser _parser;

    public bool ObserverSynced { get; private set; } = true;
    public int ReliableFragmentsObserved { get; private set; }
    public int ReliableMessagesCompleted { get; private set; }
    public List<DpCurlCommand> AuthorizedDownloads { get; } = new();

    public PassiveCurlObserver()
    {
        _parser = new DpServerMessageParser(this);
    }

    public void ObserveServerDatagram(ReadOnlySpan<byte> datagram)
    {
        if (!ObserverSynced) return;
        if (datagram.Length < DpProtocol.NetHeaderSize) return;
        // Connectionless OOB packets don't advance reliable sequence.
        if (datagram[0] == 0xFF && datagram[1] == 0xFF && datagram[2] == 0xFF && datagram[3] == 0xFF) return;

        uint header = BinaryPrimitives.ReadUInt32BigEndian(datagram);
        uint length = header & DpProtocol.NetFlagLengthMask;
        uint flags = header & ~DpProtocol.NetFlagLengthMask;
        if (length != (uint)datagram.Length) return;
        if ((flags & DpProtocol.NetFlagData) == 0) return;

        uint seq = BinaryPrimitives.ReadUInt32BigEndian(datagram[4..]);
        if (seq < _expectedSeq) return; // duplicate retransmit
        if (seq > _expectedSeq)
        {
            // Out-of-order/missed reliable fragment: fail closed for download authorization.
            ObserverSynced = false;
            AuthorizedDownloads.Clear();
            return;
        }

        _expectedSeq++;
        ReliableFragmentsObserved++;
        ReadOnlySpan<byte> payload = datagram[DpProtocol.NetHeaderSize..];
        if (_reassemblyLen + payload.Length > _reassembly.Length)
        {
            ObserverSynced = false;
            AuthorizedDownloads.Clear();
            return;
        }
        payload.CopyTo(_reassembly.AsSpan(_reassemblyLen));
        _reassemblyLen += payload.Length;

        if ((flags & DpProtocol.NetFlagEom) != 0)
        {
            ReliableMessagesCompleted++;
            byte[] msg = _reassembly.AsSpan(0, _reassemblyLen).ToArray();
            _reassemblyLen = 0;
            // Parse only up to first unrecognized/CSQC custom payload; stufftext commands precede it.
            _parser.Parse(msg);
        }
    }

    public void OnStuffText(string text)
    {
        _lines.Clear();
        _stuff.Add(text, _lines);
        foreach (string line in _lines)
        {
            var argv = Tokenize(line);
            if (argv.Count == 0 || !argv[0].Equals("curl", StringComparison.OrdinalIgnoreCase))
                continue;
            var cmd = DpCurlCommand.Parse(argv, _ => false);
            if (cmd.Action == DpCurlAction.ClearAutodownload)
                AuthorizedDownloads.Clear();
            else if (cmd.Action == DpCurlAction.Download && !string.IsNullOrWhiteSpace(cmd.Url))
                AuthorizedDownloads.Add(cmd);
        }
    }

    private static List<string> Tokenize(string line)
    {
        var result = new List<string>();
        int i = 0;
        while (i < line.Length)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i >= line.Length) break;
            if (line[i] == '"')
            {
                i++;
                int start = i;
                while (i < line.Length && line[i] != '"') i++;
                result.Add(line[start..i]);
                if (i < line.Length) i++;
            }
            else
            {
                int start = i;
                while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
                result.Add(line[start..i]);
            }
        }
        return result;
    }
}
