using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using VortexArena.Common.Config;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vfs;
using VortexArena.Legacy;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Protocol;
using VortexArena.Net;

namespace VortexArena.Tools.WebSpike.RelayBudgetProbe;

internal static class Program
{
    private sealed record ArmResult(
        string Mode,
        string ServerKind,
        string FinalState,
        string? LastError,
        bool HandshakeAccepted,
        int FinalSignonStage,
        int CsprogsRawBytes,
        int CsprogsWireBytes,
        bool DownloadCompleted,
        int EntityFramesReceived,
        bool ObserverSynced,
        int ObserverReliableFragments,
        int ObserverReliableMessages,
        bool CurlAdvertisementObserved,
        string[] AuthorizedCurlUrls,
        long TotalC2SDatagramBytes,
        long TotalC2SCreditBytes,
        long TotalS2CReceivedBytes,
        long TotalS2CForwardedBytes,
        long TotalS2CDroppedDatagrams,
        long TotalS2CDroppedBytes,
        string? FirstDropPhase,
        string? FirstDropKind,
        int FirstDropPacketSize,
        long FirstDropDeficit,
        List<PhaseSummary> Phases);

    private sealed record PhaseSummary(
        string Phase,
        double DurationSec,
        long C2SDatagrams,
        long C2SDatagramBytes,
        long C2SCreditFrames,
        long C2SCreditBytes,
        long S2CDatagramsReceived,
        long S2CBytesReceived,
        long S2CDatagramsForwarded,
        long S2CBytesForwarded,
        long S2CDroppedDatagrams,
        int MaxC2SBytes,
        int MaxS2CBytes,
        long S2CReliableFragments,
        double S2CToC2SRatio,
        double S2CKiBPerSec,
        double CreditKiBPerSec);

    public static int Main(string[] args)
    {
        string? externalTarget = null;
        string? legacyDataDir = null;
        int csprogsRawKb = 96;
        int cryptoBlobBytes = 96; // Realistic d0_blind_id challenge suffix on stock Xonotic servers
        int gameplaySeconds = 3;
        int snapshotHz = 20;
        int snapshotPayloadBytes = 420;
        double externalTimeoutSec = 90.0;
        int clientRate = 40000; // Matches stock Xonotic _cl_rate 40000 (default DpSignonConfig 20000 takes ~40s for 782 kB csprogs)
        int creditHeadroomBytes = MinimalGatewayRelay.DefaultCreditHeadroomBytes;
        bool skipNoCredit = false;
        string? jsonOut = null;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--target" && i + 1 < args.Length) externalTarget = args[++i];
            else if (args[i] == "--data" && i + 1 < args.Length) legacyDataDir = args[++i];
            else if (args[i] == "--timeout" && i + 1 < args.Length) externalTimeoutSec = double.Parse(args[++i], CultureInfo.InvariantCulture);
            else if (args[i] == "--rate" && i + 1 < args.Length) clientRate = int.Parse(args[++i], CultureInfo.InvariantCulture);
            else if (args[i] == "--headroom" && i + 1 < args.Length) creditHeadroomBytes = int.Parse(args[++i], CultureInfo.InvariantCulture);
            else if (args[i] == "--skip-nocredit") skipNoCredit = true;
            else if (args[i] == "--csprogs-kb" && i + 1 < args.Length) csprogsRawKb = int.Parse(args[++i], CultureInfo.InvariantCulture);
            else if (args[i] == "--crypto-blob" && i + 1 < args.Length) cryptoBlobBytes = int.Parse(args[++i], CultureInfo.InvariantCulture);
            else if (args[i] == "--seconds" && i + 1 < args.Length) gameplaySeconds = int.Parse(args[++i], CultureInfo.InvariantCulture);
            else if (args[i] == "--snapshot-hz" && i + 1 < args.Length) snapshotHz = int.Parse(args[++i], CultureInfo.InvariantCulture);
            else if (args[i] == "--snapshot-bytes" && i + 1 < args.Length) snapshotPayloadBytes = int.Parse(args[++i], CultureInfo.InvariantCulture);
            else if (args[i] == "--json" && i + 1 < args.Length) jsonOut = args[++i];
        }

        if (legacyDataDir is not null && !Directory.Exists(legacyDataDir))
        {
            Console.Error.WriteLine($"ERROR: --data directory does not exist: {legacyDataDir}");
            return 2;
        }

        var modes = skipNoCredit
            ? new[] { RelayBudgetMode.Unconstrained, RelayBudgetMode.StrictWithCredit }
            : new[] { RelayBudgetMode.Unconstrained, RelayBudgetMode.StrictNoCredit, RelayBudgetMode.StrictWithCredit };

        var results = new List<ArmResult>();
        foreach (var mode in modes)
        {
            if (externalTarget is not null)
            {
                results.Add(legacyDataDir is not null
                    ? RunAgainstExternalLegacySession(externalTarget, legacyDataDir, mode, gameplaySeconds, externalTimeoutSec, clientRate, creditHeadroomBytes)
                    : RunAgainstExternalUdp(externalTarget, mode, gameplaySeconds, externalTimeoutSec, clientRate, creditHeadroomBytes));
            }
            else
            {
                results.Add(RunAgainstLocalUdpDp7Server(mode, csprogsRawKb, cryptoBlobBytes, gameplaySeconds, snapshotHz, snapshotPayloadBytes, creditHeadroomBytes));
            }
        }

        PrintTable(results);

        if (jsonOut is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(jsonOut))!);
            File.WriteAllText(jsonOut, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        }

        // Verify expected probe invariants:
        // 1) Unconstrained and StrictWithCredit both reach signon 4/4, verify csprogs.dat, and receive entity frames.
        // 2) StrictWithCredit incurs 0 budget drops and strictly obeys S->C <= C->S (datagrams + credit).
        // 3) StrictNoCredit (when run) drops amplification and never reaches signon 4/4.
        var unconstrained = results.First(r => r.Mode == nameof(RelayBudgetMode.Unconstrained));
        var strictWithCredit = results.First(r => r.Mode == nameof(RelayBudgetMode.StrictWithCredit));
        var strictNoCredit = results.FirstOrDefault(r => r.Mode == nameof(RelayBudgetMode.StrictNoCredit));

        bool unconstrainedOk = unconstrained.HandshakeAccepted
            && unconstrained.FinalSignonStage == DpProtocol.Signons
            && unconstrained.DownloadCompleted
            && unconstrained.EntityFramesReceived > 0;
        bool strictWithCreditOk = strictWithCredit.HandshakeAccepted
            && strictWithCredit.FinalSignonStage == DpProtocol.Signons
            && strictWithCredit.DownloadCompleted
            && strictWithCredit.EntityFramesReceived > 0
            && strictWithCredit.TotalS2CDroppedDatagrams == 0
            && strictWithCredit.TotalS2CForwardedBytes <= strictWithCredit.TotalC2SDatagramBytes + strictWithCredit.TotalC2SCreditBytes;
        bool strictNoCreditOk = strictNoCredit is null
            || (strictNoCredit.TotalS2CDroppedDatagrams > 0 && strictNoCredit.FinalSignonStage < DpProtocol.Signons);

        if (!unconstrainedOk || !strictWithCreditOk || !strictNoCreditOk)
        {
            Console.Error.WriteLine("ERROR: probe invariants failed (require signon 4/4, verified csprogs.dat, entity frames > 0, and 0 budget drops under StrictWithCredit).");
            if (externalTarget is not null && legacyDataDir is null && (unconstrained.LastError?.Contains("CL_ParseTempEntity", StringComparison.Ordinal) == true || strictWithCredit.LastError?.Contains("CL_ParseTempEntity", StringComparison.Ordinal) == true))
                Console.Error.WriteLine("HINT: Stock Xonotic servers send custom CSQC tempentities (TE_CSQC) during signon stage 2; pass --data <xonotic-data-dir> to run with LegacyClientSession + CsqcHost.");
            return 1;
        }
        return 0;
    }

    private static ArmResult RunAgainstLocalUdpDp7Server(
        RelayBudgetMode mode, int csprogsRawKb, int cryptoBlobBytes, int gameplaySeconds, int snapshotHz, int snapshotPayloadBytes, int creditHeadroomBytes)
    {
        using var server = new LocalUdpDp7Server(csprogsRawKb, cryptoBlobBytes, snapshotHz, snapshotPayloadBytes);
        using var relayUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        relayUdp.Connect(server.EndPoint);
        relayUdp.Client.Blocking = false;

        var handler = new CountingHandler();
        var cfg = new DpClientConfig { NetFps = 64, ConnectTries = 4, ConnectTimeout = 5 };
        cfg.Signon.Name = "WebSpikeProbe";
        var client = new DpClient(handler, cfg);
        var relay = new MinimalGatewayRelay(mode, startSec: 0);

        // Simulated 64 Hz browser tick loop over real loopback UDP sockets on 127.0.0.1.
        const double dt = 1.0 / 64.0;
        double now = 0;
        double inGameAt = -1;
        double maxSimSeconds = 12.0;
        var moveCmd = new DpUserCmd { Predicted = true, ForwardMove = 360, ViewAngles = new Vector3(0, 45, 0) };

        client.Connect(now);

        for (int tick = 0; now < maxSimSeconds; tick++, now += dt)
        {
            // Advance phase label based on client state.
            if (client.State == DpClientState.Connecting)
                relay.EnterPhase("handshake", now);
            else if (client.Download.Active || (client.Signon.Stage == 1 && client.Signon.CsprogsData is null))
                relay.EnterPhase("csprogs_download", now);
            else if (client.Signon.Stage < DpProtocol.Signons)
                relay.EnterPhase("signon", now);
            else
            {
                if (inGameAt < 0) inGameAt = now;
                relay.EnterPhase("gameplay", now);
                if (now - inGameAt >= gameplaySeconds)
                    break;
            }

            if (client.Signon.Stage >= DpProtocol.Signons)
            {
                moveCmd.Time = (float)now;
                moveCmd.ViewAngles = new Vector3(0, (float)((now * 30.0) % 360.0), 0);
                client.QueueMove(moveCmd);
            }

            // Browser client generates DP7 datagrams -> send via framed gateway relay -> real UDP socket.
            var outgoing = client.Update(now);
            foreach (byte[] dgram in outgoing)
                SendBrowserDatagramThroughRelay(relay, relayUdp, dgram, now);

            // In StrictWithCredit mode, browser proactively tops up a bounded credit runway (default 8 KiB
            // ahead of forwarded bytes) via locally-consumed ReceiveCredit frames so bursty sign-on /
            // download / snapshot datagrams are never dropped while keeping S->C <= C->S strictly true.
            if (mode == RelayBudgetMode.StrictWithCredit)
                TopUpReceiveCredit(relay, now, desiredHeadroomBytes: creditHeadroomBytes);

            // Pump local UDP server (reads from its real UDP socket, runs DP7 state machine, replies via UDP).
            server.Pump(now);

            // Relay drains real UDP responses from server and enforces return budget.
            DrainServerUdp(relay, relayUdp, client, now);

            // Let download / signon finish promptly when server responds synchronously.
            if (client.State is DpClientState.Rejected or DpClientState.TimedOut or DpClientState.Failed)
                break;

            // Yield briefly so OS loopback UDP packets settle reliably.
            if (tick % 8 == 0) Thread.Sleep(1);
        }

        return BuildArmResult(mode, $"local-udp-dp7 (127.0.0.1, csprogs={csprogsRawKb}KB raw / {server.CsprogsWireBytes}B deflated, cryptoBlob={cryptoBlobBytes}B, headroom={creditHeadroomBytes}B)",
            client, handler.EntityFrames, client.Signon.LastDownload?.WireSize ?? server.CsprogsWireBytes, relay);
    }

    private static ArmResult RunAgainstExternalUdp(
        string target, RelayBudgetMode mode, int gameplaySeconds, double timeoutSec, int clientRate, int creditHeadroomBytes)
    {
        var remote = ResolveTarget(target);

        using var relayUdp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        relayUdp.Connect(remote);
        relayUdp.Client.Blocking = false;

        var handler = new CountingHandler();
        var cfg = new DpClientConfig { NetFps = 64, ConnectTries = 5, ConnectTimeout = 8 };
        cfg.Signon.Name = "WebSpikeProbe";
        cfg.Signon.Rate = clientRate;
        var client = new DpClient(handler, cfg);
        var relay = new MinimalGatewayRelay(mode, startSec: 0);

        var sw = Stopwatch.StartNew();
        double inGameAt = -1;
        int dlWire = 0;
        client.Connect(0);
        while (sw.Elapsed.TotalSeconds < timeoutSec)
        {
            double now = sw.Elapsed.TotalSeconds;
            if (client.State == DpClientState.Connecting) relay.EnterPhase("handshake", now);
            else if (client.Download.Active)
            {
                if (client.Download.ExpectedSize > 0) dlWire = client.Download.ExpectedSize;
                relay.EnterPhase("csprogs_download", now);
            }
            else if (client.Signon.Stage < DpProtocol.Signons) relay.EnterPhase("signon", now);
            else
            {
                if (inGameAt < 0) inGameAt = now;
                relay.EnterPhase("gameplay", now);
                if (now - inGameAt >= gameplaySeconds) break;
            }

            if (client.Signon.Stage >= DpProtocol.Signons)
                client.QueueMove(new DpUserCmd { Predicted = true, Time = (float)now });

            foreach (byte[] dgram in client.Update(now))
                SendBrowserDatagramThroughRelay(relay, relayUdp, dgram, now);

            if (mode == RelayBudgetMode.StrictWithCredit)
                TopUpReceiveCredit(relay, now, desiredHeadroomBytes: creditHeadroomBytes);

            DrainServerUdp(relay, relayUdp, client, now);
            if (client.State is DpClientState.Rejected or DpClientState.TimedOut or DpClientState.Failed)
                break;
            Thread.Sleep(2);
        }

        return BuildArmResult(mode, $"external-udp ({remote}, rate={clientRate}, headroom={creditHeadroomBytes}B)",
            client, handler.EntityFrames, client.Signon.LastDownload?.WireSize ?? dlWire, relay);
    }

    /// <summary>
    /// Full <see cref="LegacyClientSession"/> + <see cref="CsqcHost"/> external probe mode (<c>--data</c>)
    /// for unmodified stock DarkPlaces/Xonotic servers that emit custom CSQC tempentities (<c>TE_CSQC</c>)
    /// and <c>svc_csqcentities</c> during signon stage 2 and live gameplay.
    /// </summary>
    private static ArmResult RunAgainstExternalLegacySession(
        string target, string dataDir, RelayBudgetMode mode, int gameplaySeconds, double timeoutSec, int clientRate, int creditHeadroomBytes)
    {
        var remote = ResolveTarget(target);
        using var vfs = new VirtualFileSystem();
        if (!vfs.MountGameDir(dataDir))
            throw new InvalidOperationException($"Failed to mount game data directory: {dataDir}");

        var cvars = new CvarService();
        var interp = new ConfigInterpreter(cvars, path => vfs.Exists(path) ? vfs.ReadText(path) : null);
        CsqcEngineCvars.Register(cvars);
        cvars.Register("pr_checkextension", "1");
        cvars.Register("utf8_enable", "1");
        cvars.Register("developer", "0");
        interp.ExecuteFile("default.cfg");

        string writeRoot = Path.Combine(Path.GetTempPath(), "relay-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(writeRoot);
        try
        {
            var services = new LegacyQcHost(cvars, vfs) { WriteRoot = writeRoot };
            var presentation = new HeadlessLegacyPresentation(vfs);
            var options = new LegacyClientOptions
            {
                AlwaysDownloadProgram = true,
                Host = new CsqcHostOptions { KeepRunningAfterFault = true },
            };
            options.Client.Signon.Name = $"WebSpike_{mode}";
            options.Client.Signon.Rate = clientRate;
            options.Client.Signon.RateBurstSize = 1024;
            options.Client.NetFps = 64;
            options.PredictMovement = true;

            using var session = new LegacyClientSession(services, interp, presentation, options);
            using var transport = new DpUdpTransport(remote);
            var client = session.Client;
            var relay = new MinimalGatewayRelay(mode, startSec: 0);
            var sw = Stopwatch.StartNew();

            void SendThroughRelay(byte[] dgram, double now)
            {
                byte[] framed = MinimalGatewayRelay.FrameDatagram(dgram);
                byte[]? toUdp = relay.OnBrowserFrame(framed, now);
                if (toUdp is not null) transport.Send(toUdp);
            }

            presentation.ModelData.Working = () =>
            {
                double now = sw.Elapsed.TotalSeconds;
                foreach (byte[] d in session.KeepAlive(now)) SendThroughRelay(d, now);
                if (mode == RelayBudgetMode.StrictWithCredit)
                    TopUpReceiveCredit(relay, now, desiredHeadroomBytes: creditHeadroomBytes);
            };

            session.Connect(0);
            double inGameAt = -1;
            int dlWire = 0;
            bool joined = false;

            while (sw.Elapsed.TotalSeconds < timeoutSec)
            {
                double now = sw.Elapsed.TotalSeconds;
                if (client.State == DpClientState.Connecting)
                    relay.EnterPhase("handshake", now);
                else if (client.Download.Active)
                {
                    if (client.Download.ExpectedSize > 0) dlWire = client.Download.ExpectedSize;
                    relay.EnterPhase("csprogs_download", now);
                }
                else if (client.Signon.Stage < DpProtocol.Signons)
                    relay.EnterPhase("signon", now);
                else
                {
                    if (inGameAt < 0) inGameAt = now;
                    relay.EnterPhase("gameplay", now);
                    if (now - inGameAt >= gameplaySeconds) break;
                }

                session.BeginFrame(now);
                while (transport.TryReceive(out byte[] dgram))
                {
                    if (relay.TryForwardServerDatagram(dgram, now))
                        session.Receive(dgram, now);
                }

                LegacyInput input = default;
                if (inGameAt >= 0)
                {
                    if (!joined && now - inGameAt >= 0.5)
                    {
                        joined = true;
                        client.SendStringCommand("join");
                    }
                    input.ForwardMove = 360;
                }

                foreach (byte[] d in session.Frame(now, input))
                    SendThroughRelay(d, now);

                if (mode == RelayBudgetMode.StrictWithCredit)
                    TopUpReceiveCredit(relay, now, desiredHeadroomBytes: creditHeadroomBytes);

                if (client.State is DpClientState.Rejected or DpClientState.TimedOut or DpClientState.Failed or DpClientState.Disconnected)
                    break;

                Thread.Sleep(2);
            }

            return BuildArmResult(mode, $"external-legacy-session ({remote}, rate={clientRate}, headroom={creditHeadroomBytes}B)",
                client, (int)session.EntityFrames, client.Signon.LastDownload?.WireSize ?? dlWire, relay);
        }
        finally
        {
            try { Directory.Delete(writeRoot, true); } catch { }
        }
    }

    private static IPEndPoint ResolveTarget(string target)
    {
        var parts = target.Split(':');
        var host = parts[0];
        int port = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 26000;
        var addr = Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork);
        return new IPEndPoint(addr, port);
    }

    private static void SendBrowserDatagramThroughRelay(MinimalGatewayRelay relay, UdpClient udp, byte[] dgram, double now)
    {
        byte[] framed = MinimalGatewayRelay.FrameDatagram(dgram);
        byte[]? toUdp = relay.OnBrowserFrame(framed, now);
        if (toUdp is not null)
            udp.Send(toUdp, toUdp.Length);
    }

    private static void TopUpReceiveCredit(MinimalGatewayRelay relay, double now, int desiredHeadroomBytes)
    {
        long deficit = desiredHeadroomBytes - relay.RemainingReturnBudget;
        while (deficit > 0)
        {
            int chunk = (int)Math.Min(MinimalGatewayRelay.MaxCreditFramePayload, deficit);
            byte[] creditFrame = MinimalGatewayRelay.FrameCredit(chunk);
            byte[]? forwarded = relay.OnBrowserFrame(creditFrame, now);
            if (forwarded is not null)
                throw new InvalidOperationException("Receive-credit frame must NEVER be forwarded to UDP.");
            deficit -= chunk;
        }
    }

    private static void DrainServerUdp(MinimalGatewayRelay relay, UdpClient udp, DpClient client, double now)
    {
        for (int guard = 0; guard < 128 && udp.Available > 0; guard++)
        {
            IPEndPoint? from = null;
            byte[] dgram = udp.Receive(ref from);
            if (relay.TryForwardServerDatagram(dgram, now))
                client.Receive(dgram, now);
        }
    }

    private static ArmResult BuildArmResult(RelayBudgetMode mode, string serverKind, DpClient client, int entityFrames, int csprogsWireBytes, MinimalGatewayRelay relay)
    {
        var phases = relay.Phases.Select(p => new PhaseSummary(
            Phase: p.Phase,
            DurationSec: Math.Round(p.DurationSec, 3),
            C2SDatagrams: p.C2SDatagrams,
            C2SDatagramBytes: p.C2SDatagramBytes,
            C2SCreditFrames: p.C2SCreditFrames,
            C2SCreditBytes: p.C2SCreditBytes,
            S2CDatagramsReceived: p.S2CDatagramsReceived,
            S2CBytesReceived: p.S2CDatagramBytesReceived,
            S2CDatagramsForwarded: p.S2CDatagramsForwarded,
            S2CBytesForwarded: p.S2CDatagramBytesForwarded,
            S2CDroppedDatagrams: p.S2CDatagramsDroppedBudget,
            MaxC2SBytes: p.MaxC2SDatagramBytes,
            MaxS2CBytes: p.MaxS2CDatagramBytes,
            S2CReliableFragments: p.S2CReliableFragments,
            S2CToC2SRatio: double.IsInfinity(p.AsymmetryRatio) ? -1 : Math.Round(p.AsymmetryRatio, 2),
            S2CKiBPerSec: Math.Round(p.S2CDatagramBytesReceived / 1024.0 / p.DurationSec, 2),
            CreditKiBPerSec: Math.Round(p.C2SCreditBytes / 1024.0 / p.DurationSec, 2))).ToList();

        return new ArmResult(
            Mode: mode.ToString(),
            ServerKind: serverKind,
            FinalState: client.State.ToString(),
            LastError: client.LastError,
            HandshakeAccepted: client.State == DpClientState.Connected,
            FinalSignonStage: client.Signon.Stage,
            CsprogsRawBytes: client.Signon.CsprogsData?.Length ?? 0,
            CsprogsWireBytes: csprogsWireBytes,
            DownloadCompleted: client.Signon.CsprogsVerified,
            EntityFramesReceived: entityFrames,
            ObserverSynced: relay.Observer.ObserverSynced,
            ObserverReliableFragments: relay.Observer.ReliableFragmentsObserved,
            ObserverReliableMessages: relay.Observer.ReliableMessagesCompleted,
            CurlAdvertisementObserved: relay.Observer.AuthorizedDownloads.Count > 0,
            AuthorizedCurlUrls: relay.Observer.AuthorizedDownloads.Select(d => d.Url).ToArray(),
            TotalC2SDatagramBytes: relay.TotalC2SDatagramBytes,
            TotalC2SCreditBytes: relay.TotalC2SCreditBytes,
            TotalS2CReceivedBytes: relay.TotalS2CReceivedBytes,
            TotalS2CForwardedBytes: relay.TotalS2CForwardedBytes,
            TotalS2CDroppedDatagrams: relay.TotalS2CDroppedDatagrams,
            TotalS2CDroppedBytes: relay.TotalS2CDroppedBytes,
            FirstDropPhase: relay.FirstBudgetDropPhase,
            FirstDropKind: relay.FirstBudgetDropKind,
            FirstDropPacketSize: relay.FirstBudgetDropPacketSize,
            FirstDropDeficit: relay.FirstBudgetDropDeficit,
            Phases: phases);
    }

    private static void PrintTable(List<ArmResult> results)
    {
        foreach (var r in results)
        {
            Console.WriteLine($"=== ARM: {r.Mode} ({r.ServerKind}) ===");
            Console.WriteLine($"  state={r.FinalState} err={r.LastError ?? "none"} handshake={r.HandshakeAccepted} signonStage={r.FinalSignonStage}/4 csprogs={r.CsprogsRawBytes}B raw / {r.CsprogsWireBytes}B wire verified={r.DownloadCompleted} entityFrames={r.EntityFramesReceived}");
            Console.WriteLine($"  observerSynced={r.ObserverSynced} (frags={r.ObserverReliableFragments}, msgs={r.ObserverReliableMessages}) passiveCurlObserved={r.CurlAdvertisementObserved} urls=[{string.Join(", ", r.AuthorizedCurlUrls)}]");
            Console.WriteLine($"  totals: C2S_dgram={r.TotalC2SDatagramBytes}B  C2S_credit={r.TotalC2SCreditBytes}B  S2C_rx={r.TotalS2CReceivedBytes}B  S2C_fwd={r.TotalS2CForwardedBytes}B  drops={r.TotalS2CDroppedDatagrams} ({r.TotalS2CDroppedBytes}B)");
            if (r.FirstDropPhase is not null)
                Console.WriteLine($"  firstBudgetDrop: phase={r.FirstDropPhase} kind={r.FirstDropKind} pktSize={r.FirstDropPacketSize}B deficit={r.FirstDropDeficit}B");
            foreach (var p in r.Phases)
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"    {p.Phase,-16} dur={p.DurationSec:F2}s  C2S={p.C2SDatagrams}pkt/{p.C2SDatagramBytes}B (max {p.MaxC2SBytes}B)  credit={p.C2SCreditBytes}B ({p.CreditKiBPerSec:F1} KiB/s)  S2C={p.S2CDatagramsReceived}pkt/{p.S2CBytesReceived}B (max {p.MaxS2CBytes}B, frags={p.S2CReliableFragments}, {p.S2CKiBPerSec:F1} KiB/s)  ratio={p.S2CToC2SRatio:F2}x  dropped={p.S2CDroppedDatagrams}"));
            }
        }
    }

    private sealed class CountingHandler : IDpClientHandler
    {
        public int EntityFrames { get; private set; }
        public void OnEntityFrame(in DpEntityFrame frame, DpEntityTable entities) => EntityFrames++;
    }

    /// <summary>
    /// Authentic DP7 wire-protocol server over a real loopback UDP socket (127.0.0.1) for Phase 3 relay
    /// measurement: speaks OOB getchallenge/challenge(+optional crypto suffix)/connect/accept, fragmented
    /// reliable svc_serverinfo + split curl --pak advertisement, unreliable 1400B svc_downloaddata chunks
    /// for deflated csprogs.dat, signon 1..4, and periodic svc_entities snapshots.
    /// </summary>
    private sealed class LocalUdpDp7Server : IDisposable
    {
        private readonly UdpClient _udp;
        private readonly byte[] _csprogsRaw;
        private readonly byte[] _csprogsWire;
        private readonly int _csprogsRawCrc;
        private readonly int _csprogsWireCrc;
        private readonly int _cryptoBlobBytes;
        private readonly double _snapshotInterval;
        private readonly int _snapshotPayloadBytes;

        private IPEndPoint? _peer;
        private DpNetChannel? _chan;
        private bool _accepted;
        private bool _downloading;
        private int _downloadCursor;
        private double _downloadNextSendAt;
        private int _lastMoveSeq;
        private bool _inGame;
        private int _entityFrameSeq;
        private double _nextSnapshotAt;

        public IPEndPoint EndPoint => (IPEndPoint)_udp.Client.LocalEndPoint!;
        public int CsprogsWireBytes => _csprogsWire.Length;

        public LocalUdpDp7Server(int csprogsRawKb, int cryptoBlobBytes, int snapshotHz, int snapshotPayloadBytes)
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            _udp.Client.Blocking = false;
            _cryptoBlobBytes = cryptoBlobBytes;
            _snapshotInterval = 1.0 / Math.Max(1, snapshotHz);
            _snapshotPayloadBytes = Math.Max(32, snapshotPayloadBytes);

            // Pseudo-incompressible-ish bytecode pattern so deflate achieves realistic ~33% ratio like real csprogs.dat.
            _csprogsRaw = new byte[csprogsRawKb * 1024];
            uint s = 0x12345678u;
            for (int i = 0; i < _csprogsRaw.Length; i++)
            {
                s = s * 1664525u + 1013904223u;
                _csprogsRaw[i] = (i % 3 == 0) ? (byte)(s >> 24) : (byte)((i * 7) & 0x3F);
            }
            _csprogsWire = DpDownload.DeflateBytes(_csprogsRaw);
            _csprogsRawCrc = Crc16.Block(_csprogsRaw);
            _csprogsWireCrc = Crc16.Block(_csprogsWire);
        }

        public void Pump(double now)
        {
            while (_udp.Available > 0)
            {
                IPEndPoint? from = null;
                byte[] dgram = _udp.Receive(ref from);
                _peer = from;
                HandleDatagram(dgram, now);
            }

            if (_peer is null || _chan is null) return;

            var outgoing = new List<byte[]>();
            if (_downloading && now >= _downloadNextSendAt)
            {
                // Send one unreliable download block and wait for client ack (or 150 ms resend, like sv_user.c).
                int chunk = Math.Min(1400, _csprogsWire.Length - _downloadCursor);
                var w = new DpMessageWriter();
                w.WriteByte((byte)Svc.DownloadData);
                w.WriteLong(_downloadCursor);
                w.WriteShort(chunk);
                if (chunk > 0) w.WriteBytes(_csprogsWire.AsSpan(_downloadCursor, chunk));
                _chan.Transmit(w.ToArray(), now, outgoing);
                _downloadNextSendAt = now + 0.15;
            }
            else if (_inGame && now >= _nextSnapshotAt)
            {
                _nextSnapshotAt = now + _snapshotInterval;
                _entityFrameSeq++;
                var w = new DpMessageWriter();
                w.WriteByte((byte)Svc.Time);
                w.WriteFloat((float)now);
                // Write a realistic DP7 svc_entities frame (EntityFrame5) sized to ~_snapshotPayloadBytes.
                WriteRealisticEntityFrame(w, _entityFrameSeq, _lastMoveSeq, _snapshotPayloadBytes);
                _chan.Transmit(w.ToArray(), now, outgoing);
            }
            else
            {
                _chan.Transmit(ReadOnlySpan<byte>.Empty, now, outgoing);
            }

            foreach (byte[] pkt in outgoing)
                _udp.Send(pkt, pkt.Length, _peer);
        }

        private void HandleDatagram(byte[] dgram, double now)
        {
            if (MasterServerProtocol.TryStripOob(dgram, out ReadOnlySpan<byte> body))
            {
                if (body.StartsWith("getchallenge"u8))
                {
                    var prefix = Encoding.ASCII.GetBytes("challenge XonSpikeToken42");
                    byte[] resp = new byte[4 + prefix.Length + (_cryptoBlobBytes > 0 ? 1 + _cryptoBlobBytes : 0)];
                    MasterServerProtocol.OobHeader.CopyTo(resp);
                    prefix.CopyTo(resp, 4);
                    if (_cryptoBlobBytes > 0)
                    {
                        resp[4 + prefix.Length] = 0; // NUL delimiter before d0_blind_id binary blob
                        for (int i = 0; i < _cryptoBlobBytes; i++)
                            resp[5 + prefix.Length + i] = (byte)(0xA0 + (i & 0x1F));
                    }
                    _udp.Send(resp, resp.Length, _peer!);
                }
                else if (body.StartsWith("connect\\"u8))
                {
                    _accepted = true;
                    _chan = new DpNetChannel(now);
                    byte[] accept = new byte[4 + 6];
                    MasterServerProtocol.OobHeader.CopyTo(accept);
                    "accept"u8.CopyTo(accept.AsSpan(4));
                    _udp.Send(accept, accept.Length, _peer!);

                    // Queue multi-fragment signon-1 reliable message (> 2.5 KiB, crossing 1024B fragments).
                    WriteSignon1(_chan.Reliable);
                }
                return;
            }

            if (!_accepted || _chan is null) return;
            var outgoing = new List<byte[]>();
            var r = _chan.Receive(dgram, now, outgoing, out byte[]? msg);
            foreach (byte[] pkt in outgoing) _udp.Send(pkt, pkt.Length, _peer!);
            if (r == DpChannelReceive.Message && msg is not null)
                ParseClientMessage(msg, now);
        }

        private void WriteSignon1(DpMessageWriter w)
        {
            w.WriteByte((byte)Svc.Print); w.WriteString("\nServer: DarkPlaces Phase 3 Relay Probe\n");
            w.WriteByte((byte)Svc.StuffText); w.WriteString("csqc_progname csprogs.dat\n");
            w.WriteByte((byte)Svc.StuffText); w.WriteString($"csqc_progsize {_csprogsRaw.Length}\n");
            w.WriteByte((byte)Svc.StuffText); w.WriteString($"csqc_progcrc {_csprogsRawCrc}\n");
            w.WriteByte((byte)Svc.StuffText); w.WriteString("cl_serverextension_download 2\n");

            // Emit a realistic svc_serverinfo with 45 models and 25 sounds (>1.6 KiB) so the message
            // spans multiple 1024-byte DpNetChannel reliable fragments, and split the curl --pak command
            // across two svc_stufftext commands straddling the fragment boundary!
            w.WriteByte((byte)Svc.ServerInfo);
            w.WriteLong(DpProtocol.ProtocolNumberDp7);
            w.WriteByte(16);
            w.WriteByte(1);
            w.WriteString("Stormkeep Phase3 Relay Probe");
            w.WriteString("maps/stormkeep.bsp");
            for (int i = 1; i <= 45; i++)
                w.WriteString($"models/weapons/g_weapon_{i:D2}.md3");
            w.WriteString("");
            for (int i = 1; i <= 25; i++)
                w.WriteString($"sound/weapons/fire_sample_{i:D2}.ogg");
            w.WriteString("");

            // Split curl advertisement across two stufftext chunks right past the 1024B fragment seam!
            w.WriteByte((byte)Svc.StuffText);
            w.WriteString("curl --clear_autodownload\ncurl --pak --forthismap --as custom_arena_v3.pk3 ");
            w.WriteByte((byte)Svc.StuffText);
            w.WriteString("--for maps/custom_arena.bsp https://maps.example.invalid/packs/custom_arena_v3.pk3\ncurl --finish_autodownload\n");

            w.WriteByte((byte)Svc.SetView); w.WriteShort(1);
            w.WriteByte((byte)Svc.SignonNum); w.WriteByte(1);
        }

        private void ParseClientMessage(byte[] msg, double now)
        {
            var r = new DpMessageReader(msg);
            Span<byte> skipMove = stackalloc byte[DpClientMessages.MoveSize - 1];
            while (r.Remaining > 0)
            {
                int id = r.ReadByte();
                switch ((Clc)id)
                {
                    case Clc.Nop: break;
                    case Clc.Disconnect: _inGame = false; return;
                    case Clc.StringCmd:
                        string cmd = r.ReadString();
                        HandleStringCommand(cmd);
                        break;
                    case Clc.Move:
                        _lastMoveSeq = r.ReadLong();
                        r.ReadBytes(skipMove[..^4]);
                        break;
                    case Clc.AckFrame:
                        _ = r.ReadLong();
                        break;
                    case Clc.AckDownloadData:
                        int start = r.ReadLong();
                        int size = r.ReadShort();
                        if (_downloading)
                        {
                            if (start == _downloadCursor)
                            {
                                _downloadCursor += size;
                                _downloadNextSendAt = 0; // send next chunk immediately on ACK
                                if (size == 0)
                                {
                                    _downloading = false;
                                    _chan!.Reliable.WriteByte((byte)Svc.StuffText);
                                    _chan.Reliable.WriteString($"\ncl_downloadfinished {_csprogsWire.Length} {_csprogsWireCrc} csprogs.dat\n");
                                }
                            }
                        }
                        break;
                    default:
                        return;
                }
            }
        }

        private void HandleStringCommand(string cmd)
        {
            if (_chan is null) return;
            if (cmd.StartsWith("download csprogs.dat", StringComparison.Ordinal))
            {
                _chan.Reliable.WriteByte((byte)Svc.StuffText);
                _chan.Reliable.WriteString($"\ncl_downloadbegin {_csprogsWire.Length} csprogs.dat deflate\n");
            }
            else if (cmd == "sv_startdownload")
            {
                _downloading = true;
                _downloadCursor = 0;
                _downloadNextSendAt = 0;
            }
            else if (cmd == "prespawn")
            {
                _chan.Reliable.WriteByte((byte)Svc.SignonNum);
                _chan.Reliable.WriteByte(2);
            }
            else if (cmd == "spawn")
            {
                _chan.Reliable.WriteByte((byte)Svc.SignonNum);
                _chan.Reliable.WriteByte(3);
            }
            else if (cmd == "begin")
            {
                _inGame = true;
                _nextSnapshotAt = 0;
            }
        }

        private static void WriteRealisticEntityFrame(DpMessageWriter w, int frameNum, int serverMoveSeq, int targetBytes)
        {
            // DP7 svc_entities (EntityFrame5): frameNum(int32), serverMoveSeq(int32), then repeated [ushort entNum, E5 bits, fields], ending with 0x8000.
            int startLen = w.Length;
            w.WriteByte((byte)Svc.Entities);
            w.WriteLong(frameNum);
            w.WriteLong(serverMoveSeq);
            int ent = 1;
            while (w.Length - startLen + 24 < targetBytes && ent <= 64)
            {
                w.WriteShort(ent);
                // E5_ORIGIN (bit 1) | E5_ANGLES (bit 2) | E5_ORIGIN32 (bit 11 -> needs E5_EXTEND1 bit 7)
                uint bits = DpProtocol.E5Origin | DpProtocol.E5Angles | DpProtocol.E5Extend1 | DpProtocol.E5Origin32;
                w.WriteByte((byte)(bits & 0xFF));
                w.WriteByte((byte)((bits >> 8) & 0xFF));
                w.WriteFloat(ent * 32f + frameNum * 0.5f);
                w.WriteFloat(ent * 16f);
                w.WriteFloat(24f);
                w.WriteByte((byte)((frameNum + ent) & 0xFF));
                w.WriteByte((byte)((frameNum * 3) & 0xFF));
                w.WriteByte(0);
                ent++;
            }
            w.WriteShort(0x8000); // end of entity frame
        }

        public void Dispose() => _udp.Dispose();
    }
}
