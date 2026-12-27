using System.Buffers.Binary;
using System.Text;
using VortexArena.Legacy.Crypto;
using VortexArena.Legacy.Protocol;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests.Legacy;

public sealed class DpCryptoHandshakeTests
{
    private static (LegacyIdentityStore ClientStore, LegacyIdentityStore ServerStore, D0AuthorityKeyPair Ca) CreateSignedStores()
    {
        D0AuthorityKeyPair ca = D0BlindId.GenerateAuthority();
        var clientStore = new LegacyIdentityStore();
        clientStore.SaveAuthorityKey(ca.PublicKey, 0);
        D0Identity clientId = ca.SignIdentity(D0BlindId.GenerateIdentity(ca.PublicKey));
        clientStore.SaveIdentity(clientId, 0);

        var serverStore = new LegacyIdentityStore();
        serverStore.SaveAuthorityKey(ca.PublicKey, 0);
        D0Identity serverId = ca.SignIdentity(D0BlindId.GenerateIdentity(ca.PublicKey));
        serverStore.SaveIdentity(serverId, 0);

        return (clientStore, serverStore, ca);
    }

    private static List<byte[]> RunHandshakeLoop(
        DpConnectionHandshake client,
        DpCryptoServerHandshake server,
        double startTime = 1.0)
    {
        var allClientSent = new List<byte[]>();
        var toServer = new List<byte[]>();
        var toClient = new List<byte[]>();

        client.Start(startTime);
        client.Update(startTime, toServer);

        for (int round = 0; round < 8 && toServer.Count > 0; round++)
        {
            foreach (byte[] pkt in toServer)
            {
                allClientSent.Add(pkt);
                server.Receive(pkt, toClient);
            }
            toServer.Clear();

            foreach (byte[] reply in toClient)
            {
                client.Receive(reply, startTime + round * 0.05, toServer);
            }
            toClient.Clear();
        }

        return allClientSent;
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(1, 2, 1)]
    [InlineData(2, 1, 1)]
    [InlineData(2, 2, 2)]
    [InlineData(2, 3, 2)]
    [InlineData(3, 1, 1)]
    [InlineData(3, 2, 2)]
    [InlineData(3, 3, 3)]
    public void Handshake_MutualCryptoNegotiation_SucceedsAcrossLevels1To3(
        int clientLevel,
        int serverLevel,
        int expectedEncryptLevel)
    {
        var (clientStore, serverStore, ca) = CreateSignedStores();
        using var client = new DpConnectionHandshake(
            cryptoOptions: new DpCryptoOptions
            {
                IdentityStore = clientStore,
                AesLevel = clientLevel,
                PeerAddress = "198.51.100.10:26000",
            });
        using var server = new DpCryptoServerHandshake(serverLevel, serverStore);

        RunHandshakeLoop(client, server);

        Assert.Equal(DpHandshakeState.Accepted, client.State);
        Assert.True(server.Accepted);
        Assert.True(client.CryptoAuthenticated);
        Assert.Equal(expectedEncryptLevel, client.EncryptLevel);
        Assert.Equal(ca.PublicKey.Fingerprint, client.PeerKeyFp);
        Assert.Equal(serverStore.PrimaryIdFp, client.PeerIdFp);
        Assert.Equal(2, client.PeerIdStatus);

        Assert.NotNull(server.PeerSessionInfo);
        Assert.Equal(clientStore.PrimaryIdFp, server.PeerSessionInfo!.PeerIdFp);
        Assert.Equal(2, server.PeerSessionInfo.PeerIdStatus);
        Assert.Equal(expectedEncryptLevel, server.PeerSessionInfo.EncryptLevel);

        // Both sides derived matching AES-256 session ciphers with 64-packet anti-replay window.
        using DpAesPacketCipher? clientCipher = client.TakeNegotiatedCipher();
        using DpAesPacketCipher? serverCipher = server.TakeCipher();
        Assert.NotNull(clientCipher);
        Assert.NotNull(serverCipher);

        byte[] p1 = "hello encrypted darkplaces 1"u8.ToArray();
        byte[] p2 = "hello encrypted darkplaces 2"u8.ToArray();
        byte[] w1 = clientCipher!.Encrypt(p1);
        byte[] w2 = clientCipher.Encrypt(p2);

        // Out-of-order within the 64-packet sliding window both decrypt cleanly, while replay fails.
        Assert.True(serverCipher!.TryDecrypt(w2, out byte[]? out2));
        Assert.Equal(p2, out2);
        Assert.True(serverCipher.TryDecrypt(w1, out byte[]? out1));
        Assert.Equal(p1, out1);
        Assert.False(serverCipher.TryDecrypt(w1, out _));

        // Peer metadata cached in clientStore under normalized address.
        Assert.True(clientStore.TryGetPeerCrypto("198.51.100.10", out PeerCryptoInfo cached));
        Assert.Equal(serverStore.PrimaryIdFp, cached.IdFp);
        Assert.Equal(expectedEncryptLevel, cached.EncryptLevel);
    }

    [Fact]
    public void Handshake_UnsignedServerIdentity_RecordsStatus1()
    {
        var clientStore = new LegacyIdentityStore();
        clientStore.GenerateIdentity(0);
        var serverStore = new LegacyIdentityStore();
        serverStore.GenerateIdentity(0);

        using var client = new DpConnectionHandshake(
            cryptoOptions: new DpCryptoOptions { IdentityStore = clientStore, AesLevel = 2 });
        using var server = new DpCryptoServerHandshake(aesLevel: 2, identityStore: serverStore);

        RunHandshakeLoop(client, server);

        Assert.Equal(DpHandshakeState.Accepted, client.State);
        Assert.Equal(1, client.PeerIdStatus);
        Assert.Equal(serverStore.PrimaryIdFp, client.PeerIdFp);
        Assert.Equal(2, client.EncryptLevel);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    public void Handshake_Level0OrPlaintextPeerAtLevel1Or2_FallsBackToPlaintext(int clientLevel, int serverLevel)
    {
        using var client = new DpConnectionHandshake(
            cryptoOptions: new DpCryptoOptions { AesLevel = clientLevel });
        using var server = new DpCryptoServerHandshake(aesLevel: serverLevel);

        RunHandshakeLoop(client, server);

        Assert.Equal(DpHandshakeState.Accepted, client.State);
        Assert.True(server.Accepted);
        Assert.Equal(0, client.EncryptLevel);
        Assert.False(client.CryptoAuthenticated);
        Assert.Null(client.TakeNegotiatedCipher());
        Assert.Null(server.TakeCipher());
    }

    [Fact]
    public void Handshake_Level3ClientAgainstPlaintextServer_FailsCleanlyWithoutPlaintextFallback()
    {
        using var client = new DpConnectionHandshake(
            cryptoOptions: new DpCryptoOptions { AesLevel = 3 });
        var sent = new List<byte[]>();

        client.Start(1.0);
        client.Update(1.0, sent);
        Assert.Single(sent); // getchallenge

        // Plaintext server responds with bare challenge (no d0pk\ crypto advertisement).
        byte[] plainChallenge = BuildOob("challenge PlainOnly123");
        sent.Clear();
        client.Receive(plainChallenge, 1.1, sent);

        Assert.Equal(DpHandshakeState.Rejected, client.State);
        Assert.Contains("crypto_aeslevel 3", client.RejectReason);
        Assert.Empty(sent); // MUST NOT send plaintext connect\ fallback!
        Assert.Null(client.TakeNegotiatedCipher());
    }

    [Fact]
    public void Handshake_Level3ClientAgainstLevel0CryptoServer_FailsCleanlyWithoutPlaintextFallback()
    {
        var (clientStore, serverStore, _) = CreateSignedStores();
        using var client = new DpConnectionHandshake(
            cryptoOptions: new DpCryptoOptions { IdentityStore = clientStore, AesLevel = 3 });
        using var server = new DpCryptoServerHandshake(aesLevel: 0, identityStore: serverStore);

        List<byte[]> sentByClient = RunHandshakeLoop(client, server);

        Assert.Equal(DpHandshakeState.Rejected, client.State);
        Assert.False(server.Accepted);
        Assert.Contains("crypto_aeslevel 3", client.RejectReason);
        // Ensure zero plaintext connect\ packets were ever emitted by the client.
        Assert.DoesNotContain(sentByClient, pkt =>
            MasterServerProtocol.TryStripOob(pkt, out ReadOnlySpan<byte> body)
            && body.StartsWith("connect\\"u8));
    }

    [Fact]
    public void Handshake_TamperedD0IrOrSpoofedBareAccept_IsRejected_AndReconnectResetsState()
    {
        var (clientStore, serverStore, _) = CreateSignedStores();
        using var client = new DpConnectionHandshake(
            cryptoOptions: new DpCryptoOptions { IdentityStore = clientStore, AesLevel = 2 });
        using var server = new DpCryptoServerHandshake(aesLevel: 2, identityStore: serverStore);

        var toServer = new List<byte[]>();
        var toClient = new List<byte[]>();
        client.Start(1.0);
        client.Update(1.0, toServer);
        server.Receive(toServer[0], toClient); // challenge+d0pk
        toServer.Clear();
        client.Receive(toClient[0], 1.1, toServer); // d0si
        toClient.Clear();
        server.Receive(toServer[0], toClient); // d0ir

        // Flip a byte in the d0ir MAC at the end of the packet.
        byte[] tamperedD0Ir = (byte[])toClient[0].Clone();
        tamperedD0Ir[^1] ^= 0xFF;

        toServer.Clear();
        client.Receive(tamperedD0Ir, 1.2, toServer);
        Assert.Equal(DpHandshakeState.Rejected, client.State);
        Assert.Empty(toServer);
        Assert.Null(client.TakeNegotiatedCipher());

        // Reconnect: Start() must cleanly reset state before a second attempt.
        toServer.Clear();
        toClient.Clear();
        client.Start(5.0);
        client.Update(5.0, toServer);
        server.Receive(toServer[0], toClient);
        toServer.Clear();
        client.Receive(toClient[0], 5.1, toServer);
        toClient.Clear();
        server.Receive(toServer[0], toClient); // valid d0ir
        toServer.Clear();
        client.Receive(toClient[0], 5.2, toServer); // d0er

        // Now spoof a bare unauthenticated "accept" while client expects "accept\0<16-byte-mac>".
        client.Receive(BuildOob("accept"), 5.3, toServer);
        Assert.Equal(DpHandshakeState.Rejected, client.State);
        Assert.Contains("authentication tag", client.RejectReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NetChannel_EncryptedRoundTrip_Fragments_AntiReplay_TamperAndDowngradeProtection()
    {
        var (clientStore, serverStore, _) = CreateSignedStores();
        using var clientHs = new DpConnectionHandshake(
            cryptoOptions: new DpCryptoOptions { IdentityStore = clientStore, AesLevel = 3 });
        using var serverHs = new DpCryptoServerHandshake(aesLevel: 3, identityStore: serverStore);
        RunHandshakeLoop(clientHs, serverHs);

        var clientChan = new DpNetChannel(1.0);
        var serverChan = new DpNetChannel(1.0);
        using DpAesPacketCipher clientCipher = clientHs.TakeNegotiatedCipher()!;
        using DpAesPacketCipher serverCipher = serverHs.TakeCipher()!;
        clientChan.AttachCipher(clientCipher, requireEncryption: true);
        serverChan.AttachCipher(serverCipher, requireEncryption: true);

        Assert.True(clientChan.IsEncrypted);
        Assert.True(clientChan.EncryptionRequired);

        // 1) Multi-fragment reliable message (3200 bytes -> 4 stop-and-wait fragments).
        byte[] bigPayload = new byte[3200];
        for (int i = 0; i < bigPayload.Length; i++)
            bigPayload[i] = (byte)((i * 37) ^ 0xA5);

        clientChan.Reliable.WriteBytes(bigPayload);
        var toServer = new List<byte[]>();
        var toClient = new List<byte[]>();
        Assert.True(clientChan.Transmit(ReadOnlySpan<byte>.Empty, 1.0, toServer));
        byte[] capturedFirstFragment = (byte[])Assert.Single(toServer).Clone();

        int fragmentCount = 0;
        byte[]? delivered = null;
        double t = 1.1;
        while (toServer.Count > 0 && fragmentCount < 10)
        {
            byte[] wire = toServer[0];
            toServer.Clear();
            fragmentCount++;

            // Every wire datagram carries NETFLAG_CRYPTO0.
            Assert.Equal(DpProtocol.NetFlagCrypto0, BinaryPrimitives.ReadUInt32BigEndian(wire) & DpProtocol.NetFlagCryptoMask);

            DpChannelReceive r = serverChan.Receive(wire, t, toClient, out byte[]? msg);
            byte[] ack = Assert.Single(toClient);
            toClient.Clear();
            Assert.Equal(DpProtocol.NetFlagCrypto0, BinaryPrimitives.ReadUInt32BigEndian(ack) & DpProtocol.NetFlagCryptoMask);

            // Feed encrypted ACK back to client (which emits the next encrypted fragment if any).
            Assert.Equal(DpChannelReceive.Handled, clientChan.Receive(ack, t + 0.01, toServer, out _));

            if (r == DpChannelReceive.Message)
                delivered = msg;
            else
                Assert.Equal(DpChannelReceive.Handled, r);
            t += 0.05;
        }

        Assert.True(fragmentCount >= 3);
        Assert.Equal(bigPayload, delivered);
        Assert.False(clientChan.ReliableInFlight);

        // 2) Replay of captured ciphertext is rejected by the 64-packet anti-replay window.
        Assert.Equal(DpChannelReceive.Invalid, serverChan.Receive(capturedFirstFragment, 2.0, toClient, out _));
        Assert.Equal(1, serverChan.CryptoAuthFailures);

        // 3) Encrypted unreliable round-trip.
        toServer.Clear();
        Assert.True(clientChan.Transmit("unreliable-secret"u8, 2.1, toServer));
        byte[] u1 = Assert.Single(toServer);
        Assert.Equal(DpChannelReceive.Message, serverChan.Receive(u1, 2.2, toClient, out byte[]? p1));
        Assert.Equal("unreliable-secret"u8.ToArray(), p1);

        // 4) Tampered ciphertext fails HMAC verification before decryption.
        toServer.Clear();
        Assert.True(clientChan.Transmit("tamper-target"u8, 2.3, toServer));
        byte[] uTampered = Assert.Single(toServer);
        uTampered[DpAesPacketCipher.HeaderSize + DpAesPacketCipher.CounterSize + 2] ^= 0x01;
        Assert.Equal(DpChannelReceive.Invalid, serverChan.Receive(uTampered, 2.4, toClient, out _));
        Assert.Equal(2, serverChan.CryptoAuthFailures);

        // 5) Plaintext datagram injected into a requireEncryption channel is rejected (no downgrade!).
        var plainChan = new DpNetChannel(1.0);
        toServer.Clear();
        Assert.True(plainChan.Transmit("downgrade-attempt"u8, 2.5, toServer));
        byte[] injectedPlaintext = Assert.Single(toServer);
        Assert.Equal(DpChannelReceive.Invalid, serverChan.Receive(injectedPlaintext, 2.6, toClient, out _));
        Assert.Equal(3, serverChan.CryptoAuthFailures);
    }

    [Fact]
    public void DpClient_EndToEndEncryptedSession_AndDisconnectWipesCryptoState()
    {
        var (clientStore, serverStore, ca) = CreateSignedStores();
        var config = new DpClientConfig();
        config.Crypto.IdentityStore = clientStore;
        config.Crypto.AesLevel = 3;
        config.Crypto.PeerAddress = "203.0.113.5:26000";

        var handler = new RecordingHandler();
        var client = new DpClient(handler, config);
        using var serverHs = new DpCryptoServerHandshake(aesLevel: 3, identityStore: serverStore);

        client.Connect(now: 1.0);
        IReadOnlyList<byte[]> outPackets = client.Update(1.0);
        var serverOut = new List<byte[]>();

        for (int round = 0; round < 6 && client.State == DpClientState.Connecting; round++)
        {
            foreach (byte[] pkt in outPackets)
                serverHs.Receive(pkt, serverOut);
            foreach (byte[] reply in serverOut)
                client.Receive(reply, 1.0 + round * 0.05);
            serverOut.Clear();
            outPackets = client.Update(1.1 + round * 0.05);
        }

        Assert.Equal(DpClientState.Connected, client.State);
        Assert.True(client.CryptoAuthenticated);
        Assert.Equal(3, client.EncryptLevel);
        Assert.Equal(ca.PublicKey.Fingerprint, client.PeerKeyFp);
        Assert.Equal(serverStore.PrimaryIdFp, client.PeerIdFp);
        Assert.Equal(2, client.PeerIdStatus);
        Assert.True(client.Channel.IsEncrypted);

        // Exchange an encrypted server svc_print message over the established channel.
        var serverChan = new DpNetChannel(1.0);
        using DpAesPacketCipher serverCipher = serverHs.TakeCipher()!;
        serverChan.AttachCipher(serverCipher, requireEncryption: true);

        var w = new DpMessageWriter(64);
        w.WriteByte((byte)Svc.Print);
        w.WriteString("encrypted-hello\n");
        var srvPackets = new List<byte[]>();
        Assert.True(serverChan.Transmit(w.WrittenSpan, 1.4, srvPackets));
        byte[] encryptedMsg = Assert.Single(srvPackets);

        client.Receive(encryptedMsg, 1.5);
        Assert.Contains("encrypted-hello\n", handler.Prints);

        // Disconnect wipes cipher and peer crypto state cleanly.
        client.Disconnect(now: 2.0);
        Assert.Equal(DpClientState.Disconnected, client.State);
        Assert.False(client.Channel.IsEncrypted);
        Assert.False(client.CryptoAuthenticated);
        Assert.Equal(0, client.EncryptLevel);
        Assert.Equal("", client.PeerIdFp);
    }

    private static byte[] BuildOob(string ascii)
    {
        byte[] body = Encoding.ASCII.GetBytes(ascii);
        byte[] pkt = new byte[4 + body.Length];
        MasterServerProtocol.OobHeader.CopyTo(pkt);
        body.CopyTo(pkt, 4);
        return pkt;
    }

    private sealed class RecordingHandler : IDpClientHandler
    {
        public List<string> Prints { get; } = new();
        public void OnPrint(string text) => Prints.Add(text);
    }
}
