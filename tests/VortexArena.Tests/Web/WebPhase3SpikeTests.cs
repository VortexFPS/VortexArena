using System.Text;
using VortexArena.Legacy.Protocol;
using VortexArena.Net;
using VortexArena.Tools.WebSpike.PredictionFixture;
using VortexArena.Tools.WebSpike.RelayBudgetProbe;
using Xunit;

namespace VortexArena.Tests.Web;

/// <summary>
/// Permanent CI guards for the Phase 3 browser-port spike invariants (planning/web-port-2026-11-19.md,
/// planning/specs/legacy-web-gateway.md):
///   1) Prediction determinism fixture reproducibility + JSON round-trip + exact first-mismatch reporting.
///   2) Gateway strict 1:1 return-budget enforcement, locally-consumed receive credit (never forwarded to UDP),
///      and passive fragmented DarkPlaces <c>curl --pak</c> advertisement observation (including fail-closed on gap).
/// </summary>
public class WebPhase3SpikeTests
{
    [Fact]
    public void PredictionFixture_IsBitIdenticalAcrossRuns_AndJsonRoundTrip()
    {
        var a = PredictionFixtureRunner.RunAll();
        var b = PredictionFixtureRunner.Deserialize(PredictionFixtureRunner.Serialize(PredictionFixtureRunner.RunAll()));

        var cmp = PredictionFixtureRunner.Compare(a, b);
        Assert.True(cmp.BitIdentical);
        Assert.Equal(4, cmp.ScenariosCompared);
        Assert.Equal(240, cmp.TicksCompared);
        Assert.Equal(0, cmp.TotalFieldMismatches);
        Assert.Equal(0, cmp.MaxFloatUlpDelta);
        Assert.Null(cmp.FirstMismatch);
    }

    [Fact]
    public void PredictionFixture_ComparerPinpointsExactFirstUlpMismatch()
    {
        var desktop = PredictionFixtureRunner.RunAll();
        var perturbed = PredictionFixtureRunner.Deserialize(PredictionFixtureRunner.Serialize(desktop));
        var s = perturbed.Scenarios[2]; // jump
        var orig = s.Samples[12];
        s.Samples[12] = orig with { OriginZBits = orig.OriginZBits + 1u };

        var cmp = PredictionFixtureRunner.Compare(desktop, perturbed);
        Assert.False(cmp.BitIdentical);
        Assert.Equal(1, cmp.TotalFieldMismatches);
        Assert.Equal(1, cmp.MaxFloatUlpDelta);
        Assert.NotNull(cmp.FirstMismatch);
        Assert.Equal("jump", cmp.FirstMismatch!.Scenario);
        Assert.Equal(12, cmp.FirstMismatch.Tick);
        Assert.Equal("Origin.Z", cmp.FirstMismatch.Field);
        Assert.Equal(1, cmp.FirstMismatch.UlpDelta);
    }

    [Fact]
    public void GatewayRelay_StrictBudgetDropsAmplification_AndCreditNeverHitsUdp()
    {
        var relay = new MinimalGatewayRelay(RelayBudgetMode.StrictWithCredit);
        byte[] getChallenge = RconProtocol.BuildGetChallenge(); // 16 B
        byte[]? forwarded = relay.OnBrowserFrame(MinimalGatewayRelay.FrameDatagram(getChallenge), 0.0);
        Assert.Equal(getChallenge, forwarded);

        // A 126-byte server challenge exceeds the 16-byte browser budget -> must be dropped.
        byte[] challengeResp = new byte[126];
        MasterServerProtocol.OobHeader.CopyTo(challengeResp);
        "challenge tok"u8.CopyTo(challengeResp.AsSpan(4));
        Assert.False(relay.TryForwardServerDatagram(challengeResp, 0.05));
        Assert.Equal(1, relay.TotalS2CDroppedDatagrams);
        Assert.Equal("handshake", relay.FirstBudgetDropPhase);
        Assert.Equal(110, relay.FirstBudgetDropDeficit);

        // Browser sends 200 bytes of receive credit -> consumed locally (returns null, NEVER sent to UDP).
        byte[]? creditOut = relay.OnBrowserFrame(MinimalGatewayRelay.FrameCredit(200), 0.10);
        Assert.Null(creditOut);
        Assert.Equal(16, relay.TotalC2SDatagramBytes);
        Assert.Equal(200, relay.TotalC2SCreditBytes);

        // Now the 126-byte server challenge fits strictly within cumulative authenticated bytes (126 <= 216).
        Assert.True(relay.TryForwardServerDatagram(challengeResp, 0.12));
        Assert.True(relay.TotalS2CForwardedBytes <= relay.TotalC2SAuthenticatedBytes);
    }

    [Fact]
    public void GatewayRelay_Default8KiBHeadroomSustainsMultiDatagramSignonBurstWithoutDrops()
    {
        Assert.Equal(8192, MinimalGatewayRelay.DefaultCreditHeadroomBytes);
        var relay = new MinimalGatewayRelay(RelayBudgetMode.StrictWithCredit);

        // Pre-fund the default 8,192 B headroom runway in MaxCreditFramePayload chunks.
        int remaining = MinimalGatewayRelay.DefaultCreditHeadroomBytes;
        while (remaining > 0)
        {
            int chunk = Math.Min(MinimalGatewayRelay.MaxCreditFramePayload, remaining);
            Assert.Null(relay.OnBrowserFrame(MinimalGatewayRelay.FrameCredit(chunk), 0.0));
            remaining -= chunk;
        }

        // Stock Xonotic 0.8.6 signon 2->4 bursts can deliver 4-5 consecutive 1,408 B datagrams between client frames.
        byte[] burstPacket = new byte[1408];
        for (int i = 0; i < 5; i++)
            Assert.True(relay.TryForwardServerDatagram(burstPacket, 0.01 + i * 0.001));

        Assert.Equal(0, relay.TotalS2CDroppedDatagrams);
        Assert.True(relay.TotalS2CForwardedBytes <= relay.TotalC2SAuthenticatedBytes);
    }

    [Fact]
    public void PassiveCurlObserver_ReassemblesFragmentedAdvertisement_AndFailsClosedOnSequenceGap()
    {
        var chan = new DpNetChannel(0);
        // Pad > 1100 bytes before the split curl command so it crosses a 1024-byte DP7 reliable fragment boundary.
        chan.Reliable.WriteByte((byte)Svc.Print);
        chan.Reliable.WriteString(new string('A', 1000));
        chan.Reliable.WriteByte((byte)Svc.StuffText);
        chan.Reliable.WriteString("curl --clear_autodownload\ncurl --pak --forthismap --as map_a.pk3 ");
        chan.Reliable.WriteByte((byte)Svc.StuffText);
        chan.Reliable.WriteString("--for maps/map_a.bsp https://cdn.example.invalid/map_a.pk3\ncurl --finish_autodownload\n");

        var observer = new PassiveCurlObserver();
        var serverPeer = new DpNetChannel(0);
        var toClient = new Queue<byte[]>();
        var batch = new List<byte[]>();
        var toServer = new List<byte[]>();

        // Drive fragment 0 and subsequent ACK-triggered fragments through the netchan (mirroring real stop-and-wait reliable transfer).
        chan.Transmit(ReadOnlySpan<byte>.Empty, 0, batch);
        foreach (byte[] dgram in batch) toClient.Enqueue(dgram);
        int guard = 0;
        while (toClient.Count > 0 && guard++ < 16)
        {
            byte[] dgram = toClient.Dequeue();
            observer.ObserveServerDatagram(dgram);
            toServer.Clear();
            serverPeer.Receive(dgram, guard * 0.05, toServer, out _);
            foreach (byte[] ack in toServer)
            {
                batch.Clear();
                chan.Receive(ack, guard * 0.05, batch, out _);
                foreach (byte[] next in batch) toClient.Enqueue(next);
            }
        }

        Assert.True(observer.ObserverSynced);
        Assert.True(observer.ReliableFragmentsObserved >= 2);
        Assert.Single(observer.AuthorizedDownloads);
        Assert.Equal("https://cdn.example.invalid/map_a.pk3", observer.AuthorizedDownloads[0].Url);

        // Sequence gap must fail closed and revoke previously authorized URLs.
        var gapChan = new DpNetChannel(0);
        gapChan.Reliable.WriteByte((byte)Svc.Print);
        gapChan.Reliable.WriteString(new string('B', 2200));
        var gapPkts = new List<byte[]>();
        gapChan.Transmit(ReadOnlySpan<byte>.Empty, 0, gapPkts);
        // Mutate sequence number to create a gap relative to observer._expectedSeq.
        byte[] skipped = (byte[])gapPkts[0].Clone();
        skipped[7] = (byte)(skipped[7] + 5);
        observer.ObserveServerDatagram(skipped);
        Assert.False(observer.ObserverSynced);
        Assert.Empty(observer.AuthorizedDownloads);
    }
}
