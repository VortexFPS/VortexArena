using System;
using System.Linq;
using VortexArena.Net;
using VortexArena.Net.Relay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T80] The relay uplink protocol groundwork (planning/specs/demo-replay-and-spectator.md §18.3): message round
/// trips, malformed-input refusal, the mutual key handshake end to end, and the delay rule.
/// </summary>
public class RelayProtocolTests
{
    private const string Key = "correct horse battery staple";
    private const uint Parity = 0xC0FFEE11;
    private static readonly byte[] Ns = Enumerable.Repeat((byte)0x11, RelayProtocol.NonceSize).ToArray();
    private static readonly byte[] Nr = Enumerable.Repeat((byte)0x22, RelayProtocol.NonceSize).ToArray();

    private static BitReader Body(BitWriter w, RelayMessageId expected)
    {
        Assert.Equal(expected, RelayCodec.PeekId(w.WrittenSpan));
        return new BitReader(w.WrittenSpan[1..]);
    }

    // ---- codec round trips ----

    [Fact]
    public void Hello_RoundTrips()
    {
        var w = new BitWriter();
        new RelayHello(RelayProtocol.Version, Parity, Ns, "Duel ^1Final", "stormkeep", "duel").Write(w);
        var r = Body(w, RelayMessageId.Hello);
        Assert.True(RelayHello.TryRead(ref r, out RelayHello? h, out bool wrongMagic));
        Assert.False(wrongMagic);
        Assert.Equal(RelayProtocol.Version, h!.Version);
        Assert.Equal(Parity, h.BuildParity);
        Assert.Equal(Ns, h.ServerNonce);
        Assert.Equal(("Duel ^1Final", "stormkeep", "duel"), (h.ServerName, h.Map, h.Gametype));
    }

    [Fact]
    public void Hello_WrongMagic_IsFlagged()
    {
        var w = new BitWriter();
        w.WriteULong(0x12345678);
        w.WriteBytes(new byte[64]);
        var r = new BitReader(w.WrittenSpan);
        Assert.False(RelayHello.TryRead(ref r, out _, out bool wrongMagic));
        Assert.True(wrongMagic);
    }

    [Fact]
    public void Challenge_Auth_Accept_Reject_RoundTrip()
    {
        var w = new BitWriter();
        new RelayChallenge(RelayProtocol.Version, Nr).Write(w);
        var r = Body(w, RelayMessageId.Challenge);
        Assert.True(RelayChallenge.TryRead(ref r, out RelayChallenge? ch));
        Assert.Equal(Nr, ch!.RelayNonce);

        byte[] proof = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        w = new BitWriter();
        new RelayAuthProof(proof).Write(w);
        r = Body(w, RelayMessageId.Auth);
        Assert.True(RelayAuthProof.TryRead(ref r, out RelayAuthProof? auth));
        Assert.Equal(proof, auth!.Proof);

        w = new BitWriter();
        new RelayAccept(7, proof).Write(w);
        r = Body(w, RelayMessageId.Accept);
        Assert.True(RelayAccept.TryRead(ref r, out RelayAccept? acc));
        Assert.Equal(7u, acc!.StreamId);
        Assert.Equal(proof, acc.RelayProof);

        w = new BitWriter();
        new RelayReject(RelayRejectCode.Busy, "one match per relay").Write(w);
        r = Body(w, RelayMessageId.Reject);
        Assert.True(RelayReject.TryRead(ref r, out RelayReject? rej));
        Assert.Equal(RelayRejectCode.Busy, rej!.Code);
        Assert.Equal("one match per relay", rej.Reason);
    }

    [Fact]
    public void StreamConfig_RoundTrips_IncludingZeroDelay()
    {
        foreach (var cfg in new[]
                 {
                     new RelayStreamConfig(0f, 0f, RelayChatPolicy.RelayOnly),
                     new RelayStreamConfig(90f, 30f, RelayChatPolicy.SpectatorsToPlayers),
                 })
        {
            var w = new BitWriter();
            cfg.Write(w);
            var r = Body(w, RelayMessageId.StreamConfig);
            Assert.True(RelayStreamConfig.TryRead(ref r, out RelayStreamConfig? back));
            Assert.Equal(cfg, back);
        }
    }

    [Theory]
    [InlineData(10f, 30f)]          // delay below the floor
    [InlineData(float.NaN, 0f)]
    [InlineData(0f, -1f)]
    [InlineData(4000f, 0f)]         // past MaxDelaySeconds
    [InlineData(float.PositiveInfinity, 0f)]
    public void StreamConfig_InvalidValues_AreRefusedOnRead(float delay, float min)
    {
        var w = new BitWriter();
        new RelayStreamConfig(delay, min, RelayChatPolicy.RelayOnly).Write(w);
        var r = Body(w, RelayMessageId.StreamConfig);
        Assert.False(RelayStreamConfig.TryRead(ref r, out _));
    }

    [Fact]
    public void StreamConfig_UnknownChatPolicy_Refused()
    {
        var w = new BitWriter();
        w.WriteByte((byte)RelayMessageId.StreamConfig);
        w.WriteFloat(0f);
        w.WriteFloat(0f);
        w.WriteByte(9);
        var r = Body(w, RelayMessageId.StreamConfig);
        Assert.False(RelayStreamConfig.TryRead(ref r, out _));
    }

    [Fact]
    public void StreamConfig_FromCvars_AppliesTheFloorAndMapsChat()
    {
        Assert.Equal(new RelayStreamConfig(30f, 30f, RelayChatPolicy.SpectatorsToPlayers), RelayStreamConfig.FromCvars(5f, 30f, 1f));
        Assert.Equal(new RelayStreamConfig(0f, 0f, RelayChatPolicy.RelayOnly), RelayStreamConfig.FromCvars(0f, 0f, 0f));
        Assert.Equal(new RelayStreamConfig(0f, 0f, RelayChatPolicy.RelayOnly), RelayStreamConfig.FromCvars(float.NaN, -5f, 0f));
        var cfg = RelayStreamConfig.FromCvars(120f, 30f, 0f);
        Assert.True(RelayStreamConfig.IsValid(cfg.DelaySeconds, cfg.MinDelaySeconds));
        Assert.Equal(120f, cfg.DelaySeconds);
    }

    [Fact]
    public void Chat_RoundTrips_BothDirections_AndRefusesOversizedOrEmptyText()
    {
        foreach (var dir in new[] { RelayMessageId.PlayerChat, RelayMessageId.SpectatorChat })
        {
            var w = new BitWriter();
            new RelayChat(dir, "fan", "gg wp").Write(w);
            var r = Body(w, dir);
            Assert.True(RelayChat.TryRead(ref r, dir, out RelayChat? chat));
            Assert.Equal(new RelayChat(dir, "fan", "gg wp"), chat);
        }

        // An oversized line from a peer that did not truncate is refused on read...
        var big = new BitWriter();
        big.WriteByte((byte)RelayMessageId.SpectatorChat);
        big.WriteString("fan");
        big.WriteString(new string('x', RelayProtocol.MaxChatBytes + 1));
        var rb = Body(big, RelayMessageId.SpectatorChat);
        Assert.False(RelayChat.TryRead(ref rb, RelayMessageId.SpectatorChat, out _));

        var empty = new BitWriter();
        new RelayChat(RelayMessageId.SpectatorChat, "fan", "").Write(empty);
        var re = Body(empty, RelayMessageId.SpectatorChat);
        Assert.False(RelayChat.TryRead(ref re, RelayMessageId.SpectatorChat, out _));

        Assert.Throws<InvalidOperationException>(() => new RelayChat(RelayMessageId.Bye, "a", "b").Write(new BitWriter()));
    }

    // ---- writers never produce what readers refuse (reviewer finding: long hostname / chat line) ----

    [Fact]
    public void Chat_Writer_TruncatesALongLine_SoTheUplinkSurvivesIt()
    {
        var w = new BitWriter();
        new RelayChat(RelayMessageId.SpectatorChat, new string('n', 400), new string('x', 600)).Write(w);
        var r = Body(w, RelayMessageId.SpectatorChat);
        Assert.True(RelayChat.TryRead(ref r, RelayMessageId.SpectatorChat, out RelayChat? chat));
        Assert.Equal(RelayProtocol.MaxChatBytes, chat!.Text.Length);
        Assert.Equal(RelayProtocol.MaxNameBytes, chat.Sender.Length);
    }

    [Fact]
    public void Hello_Writer_TruncatesALongColouredHostname()
    {
        string name = string.Concat(Enumerable.Repeat("^1Duel ^7Arena ", 25)); // 350 bytes
        var w = new BitWriter();
        new RelayHello(RelayProtocol.Version, Parity, Ns, name, new string('m', 300), "duel").Write(w);
        var r = Body(w, RelayMessageId.Hello);
        Assert.True(RelayHello.TryRead(ref r, out RelayHello? hello, out _));
        Assert.StartsWith("^1Duel ^7Arena", hello!.ServerName);
        Assert.Equal(RelayProtocol.MaxNameBytes, System.Text.Encoding.UTF8.GetByteCount(hello.ServerName));
        Assert.Equal(RelayProtocol.MaxNameBytes, hello.Map.Length);
    }

    [Fact]
    public void Reject_And_Bye_Writers_TruncateTheReason()
    {
        var w = new BitWriter();
        new RelayReject(RelayRejectCode.NotARelayClient, new string('r', 2000)).Write(w);
        var r = Body(w, RelayMessageId.Reject);
        Assert.True(RelayReject.TryRead(ref r, out RelayReject? reject));
        Assert.Equal(RelayProtocol.MaxReasonBytes, reject!.Reason.Length);

        var b = new BitWriter();
        new RelayBye(new string('b', 2000)).Write(b);
        var rbye = Body(b, RelayMessageId.Bye);
        Assert.True(RelayBye.TryRead(ref rbye, out RelayBye? bye));
        Assert.Equal(RelayProtocol.MaxReasonBytes, bye!.Reason.Length);
    }

    [Fact]
    public void Truncate_CutsOnACharacterBoundary()
    {
        Assert.Equal("", RelayCodec.Truncate(null, 10));
        Assert.Equal("abc", RelayCodec.Truncate("abc", 10));
        Assert.Equal("ab", RelayCodec.Truncate("abc", 2));
        Assert.Equal("é", RelayCodec.Truncate("éé", 3));            // 2-byte chars: never half of one
        Assert.Equal("a", RelayCodec.Truncate("a\U0001F600", 4));   // the emoji is 4 bytes: needs 5 in all
        Assert.Equal("a\U0001F600", RelayCodec.Truncate("a\U0001F600b", 5)); // surrogate pair kept whole
    }

    [Fact]
    public void Bye_RoundTrips()
    {
        var w = new BitWriter();
        new RelayBye("match over").Write(w);
        var r = Body(w, RelayMessageId.Bye);
        Assert.True(RelayBye.TryRead(ref r, out RelayBye? bye));
        Assert.Equal("match over", bye!.Reason);
    }

    [Fact]
    public void TruncatedOrTrailingBytes_AreRefused()
    {
        var w = new BitWriter();
        new RelayAccept(1, new byte[32]).Write(w);
        var truncated = new BitReader(w.WrittenSpan[1..^1]);
        Assert.False(RelayAccept.TryRead(ref truncated, out _));

        w.WriteByte(0); // one byte of trailing garbage
        var trailing = new BitReader(w.WrittenSpan[1..]);
        Assert.False(RelayAccept.TryRead(ref trailing, out _));
    }

    // ---- delay rule ----

    [Theory]
    [InlineData(0f, 0f, 0f)]       // zero is a legal delay
    [InlineData(90f, 0f, 90f)]
    [InlineData(10f, 30f, 30f)]    // the server's minimum wins
    [InlineData(-5f, 0f, 0f)]
    [InlineData(float.NaN, 15f, 15f)]
    [InlineData(99999f, 0f, RelayProtocol.MaxDelaySeconds)]
    [InlineData(0f, float.NaN, 0f)]
    public void Delay_Effective(float requested, float min, float expected)
    {
        Assert.Equal(expected, RelayDelay.Effective(requested, min));
    }

    // ---- handshake end to end ----

    private static (RelayUplinkHandshake server, RelayListenerHandshake relay) Run(string serverKey, string relayKey,
        uint serverParity = Parity, uint relayParity = Parity, uint streamId = 3)
    {
        var server = new RelayUplinkHandshake(serverKey, serverParity, Ns);
        var relay = new RelayListenerHandshake(relayKey, relayParity, streamId, Nr);
        var toRelay = new BitWriter();
        server.Begin(toRelay, "duel", "stormkeep", "duel");
        for (int round = 0; round < 4 && toRelay.Length > 0; round++)
        {
            var toServer = new BitWriter();
            if (!relay.Receive(toRelay.WrittenSpan, toServer)) break;
            toRelay = new BitWriter();
            server.Receive(toServer.WrittenSpan, toRelay);
        }
        return (server, relay);
    }

    [Fact]
    public void Handshake_SameKey_EstablishesBothSides()
    {
        var (server, relay) = Run(Key, Key);
        Assert.Equal(RelayHandshakeState.Established, server.State);
        Assert.Equal(RelayHandshakeState.Established, relay.State);
        Assert.Equal(3u, server.StreamId);
        Assert.Equal("stormkeep", relay.Hello!.Map);
    }

    [Fact]
    public void Handshake_WrongKey_RelayRefusesWithBadKey()
    {
        var (server, relay) = Run(Key, "a different sixteen+ byte key");
        Assert.Equal(RelayHandshakeState.Failed, relay.State);
        Assert.Equal(RelayRejectCode.BadKey, relay.RejectCode);
        Assert.Equal(RelayHandshakeState.Failed, server.State);
        Assert.Equal(RelayRejectCode.BadKey, server.RejectCode);
    }

    [Fact]
    public void Handshake_BuildMismatch_Refused()
    {
        var (server, relay) = Run(Key, Key, relayParity: Parity + 1);
        Assert.Equal(RelayRejectCode.BuildMismatch, relay.RejectCode);
        Assert.Equal(RelayRejectCode.BuildMismatch, server.RejectCode);
    }

    [Fact]
    public void Handshake_RelayWithoutKey_RefusesEveryone()
    {
        var (server, relay) = Run(Key, "");
        Assert.Equal(RelayRejectCode.NotConfigured, relay.RejectCode);
        Assert.Equal(RelayHandshakeState.Failed, server.State);
    }

    [Fact]
    public void Handshake_ImpostorRelay_IsNotTrusted()
    {
        // An impostor answers with a Challenge, accepts whatever Auth it gets, and fabricates an Accept proof
        // without the key. The server must not reach Established.
        var server = new RelayUplinkHandshake(Key, Parity, Ns);
        var w = new BitWriter();
        server.Begin(w, "duel", "map", "duel");
        var challenge = new BitWriter();
        new RelayChallenge(RelayProtocol.Version, Nr).Write(challenge);
        Assert.True(server.Receive(challenge.WrittenSpan, new BitWriter()));
        var accept = new BitWriter();
        new RelayAccept(1, RelayAuth.RelayProof("guessed key, long enough", Ns, Nr, Parity, 1)).Write(accept);
        server.Receive(accept.WrittenSpan, new BitWriter());
        Assert.Equal(RelayHandshakeState.Failed, server.State);
        Assert.Contains("sv_relay_key", server.FailureReason);
    }

    [Fact]
    public void Handshake_NonRelayFirstPacket_RefusedAsNotARelayClient()
    {
        var relay = new RelayListenerHandshake(Key, Parity, 1, Nr);
        var reply = new BitWriter();
        Assert.True(relay.Receive(new byte[] { 1, 0, 0, 0 }, reply)); // a native HandshakeRequest's first bytes
        Assert.Equal(RelayRejectCode.NotARelayClient, relay.RejectCode);
        Assert.Equal(RelayMessageId.Reject, RelayCodec.PeekId(reply.WrittenSpan));
    }

    [Fact]
    public void Proofs_AreDirectional_AndBoundToNoncesAndParity()
    {
        byte[] s = RelayAuth.ServerProof(Key, Ns, Nr, Parity);
        byte[] r = RelayAuth.RelayProof(Key, Ns, Nr, Parity, 0);
        Assert.False(RelayAuth.Matches(s, r));                                        // a server proof is not a relay proof
        Assert.False(RelayAuth.Matches(s, RelayAuth.ServerProof(Key, Nr, Ns, Parity))); // nonces swapped
        Assert.False(RelayAuth.Matches(s, RelayAuth.ServerProof(Key, Ns, Nr, Parity + 1)));
        Assert.True(RelayAuth.Matches(s, RelayAuth.ServerProof(Key, Ns, Nr, Parity)));
        Assert.False(RelayAuth.Matches(s, s.AsSpan(0, 16)));
    }

    [Fact]
    public void ShortKey_IsUnusable_AndTheServerRefusesToStartWithIt()
    {
        Assert.False(RelayAuth.IsUsableKey("short"));
        Assert.False(RelayAuth.IsUsableKey(null));
        Assert.True(RelayAuth.IsUsableKey(Key));
        Assert.Throws<ArgumentException>(() => new RelayUplinkHandshake("short", Parity));
    }
}
