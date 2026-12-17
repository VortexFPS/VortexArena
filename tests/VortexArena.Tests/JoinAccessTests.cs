using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T80] Join access control on the native server (planning/specs/demo-replay-and-spectator.md §18.2): the
/// password proof, the allowlist, spectator slots, the relay redirect, the handshake tails that carry them,
/// and the client's redirect loop guard. ServerNet only reads cvars and applies <see cref="JoinAccess.Evaluate"/>,
/// so these cover every branch of the decision without a Godot host.
/// </summary>
public class JoinAccessTests
{
    private const string Relay = "relay.example.org:26010";
    private static readonly string Alice = new('a', 64);
    private static readonly string Bob = new('b', 64);

    private static readonly byte[] Challenge = Enumerable.Range(0, ServerChallenge.ChallengeSize).Select(i => (byte)i).ToArray();
    private static readonly byte[] PublicKey = Enumerable.Range(0, 91).Select(i => (byte)(255 - i)).ToArray();

    private static JoinAccessPolicy Policy(string password = "", IEnumerable<string>? allow = null, int maxSpec = -1, string relay = "")
        => new(password, new HashSet<string>(allow ?? Array.Empty<string>()), maxSpec, relay);

    private static JoinAttempt Attempt(JoinIntent intent = JoinIntent.Play, string fingerprint = "", string? password = null,
        byte[]? challenge = null, byte[]? key = null)
    {
        byte[] ch = challenge ?? Challenge;
        byte[] pk = key ?? PublicKey;
        byte[] proof = password is null ? Array.Empty<byte>() : JoinPassword.Proof(password, Challenge, PublicKey);
        return new JoinAttempt(intent, fingerprint.Length > 0 ? fingerprint : Alice, ch, pk, proof);
    }

    // ---- open server: unchanged behaviour ----

    [Fact]
    public void OpenServer_AdmitsPlayersAndSpectators()
    {
        Assert.Equal(JoinVerdict.AdmitPlayer, JoinAccess.Evaluate(JoinAccessPolicy.Open, Attempt(), 0).Verdict);
        Assert.Equal(JoinVerdict.AdmitSpectator, JoinAccess.Evaluate(JoinAccessPolicy.Open, Attempt(JoinIntent.Spectate), 50).Verdict);
    }

    // ---- password ----

    [Fact]
    public void Password_Right_Admits()
    {
        var d = JoinAccess.Evaluate(Policy("hunter2-but-longer"), Attempt(password: "hunter2-but-longer"), 0);
        Assert.Equal(JoinVerdict.AdmitPlayer, d.Verdict);
    }

    [Fact]
    public void Password_Wrong_Rejects_WithWrongPasswordReason()
    {
        var d = JoinAccess.Evaluate(Policy("hunter2"), Attempt(password: "hunter3"), 0);
        Assert.Equal(JoinVerdict.Reject, d.Verdict);
        Assert.Equal(JoinAccess.ReasonPasswordWrong, d.Reason);
    }

    [Fact]
    public void Password_Missing_Rejects_AndTellsThePlayerHowToSetIt()
    {
        var d = JoinAccess.Evaluate(Policy("hunter2"), Attempt(), 0);
        Assert.Equal(JoinVerdict.Reject, d.Verdict);
        Assert.Equal(JoinAccess.ReasonPasswordMissing, d.Reason);
        Assert.Contains("password", d.Reason);
        Assert.Contains("--password", d.Reason);
    }

    [Fact]
    public void Password_Missing_WithRelay_RedirectsInsteadOfRejecting()
    {
        var d = JoinAccess.Evaluate(Policy("hunter2", relay: Relay), Attempt(), 0);
        Assert.Equal(JoinVerdict.Redirect, d.Verdict);
        Assert.Equal(Relay, d.RedirectAddress);
    }

    [Fact]
    public void Password_Wrong_WithRelay_StillRejects_SoThePlayerLearnsItWasWrong()
    {
        var d = JoinAccess.Evaluate(Policy("hunter2", relay: Relay), Attempt(password: "nope"), 0);
        Assert.Equal(JoinVerdict.Reject, d.Verdict);
        Assert.Equal(JoinAccess.ReasonPasswordWrong, d.Reason);
    }

    [Fact]
    public void PasswordProof_IsBoundToChallengeAndKey()
    {
        byte[] proof = JoinPassword.Proof("pw", Challenge, PublicKey);
        Assert.Equal(JoinPassword.ProofSize, proof.Length);
        Assert.True(JoinPassword.Verify("pw", Challenge, PublicKey, proof));

        byte[] otherChallenge = (byte[])Challenge.Clone();
        otherChallenge[0] ^= 1;
        Assert.False(JoinPassword.Verify("pw", otherChallenge, PublicKey, proof)); // replay on a new connection
        byte[] otherKey = (byte[])PublicKey.Clone();
        otherKey[^1] ^= 1;
        Assert.False(JoinPassword.Verify("pw", Challenge, otherKey, proof));       // lifted onto another identity
        Assert.False(JoinPassword.Verify("pw", Challenge, PublicKey, proof.AsSpan(0, 31)));
        Assert.False(JoinPassword.Verify("pw", Challenge, PublicKey, ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Password_ProofForAnotherChallenge_IsWrong()
    {
        byte[] other = new byte[ServerChallenge.ChallengeSize];
        var attempt = Attempt(password: "pw", challenge: other); // proof was made over Challenge, server issued `other`
        Assert.Equal(JoinAccess.ReasonPasswordWrong, JoinAccess.Evaluate(Policy("pw"), attempt, 0).Reason);
    }

    // ---- allowlist ----

    [Fact]
    public void Allowlist_ListedPlayer_Admitted()
    {
        Assert.Equal(JoinVerdict.AdmitPlayer, JoinAccess.Evaluate(Policy(allow: new[] { Alice }), Attempt(fingerprint: Alice), 0).Verdict);
    }

    [Fact]
    public void Allowlist_UnlistedPlayer_Rejected_WithTheirOwnId()
    {
        var d = JoinAccess.Evaluate(Policy(allow: new[] { Alice }), Attempt(fingerprint: Bob), 0);
        Assert.Equal(JoinVerdict.Reject, d.Verdict);
        Assert.Contains(Bob, d.Reason);
    }

    [Fact]
    public void Allowlist_UnlistedPlayer_WithRelay_Redirected()
    {
        var d = JoinAccess.Evaluate(Policy(allow: new[] { Alice }, relay: Relay), Attempt(fingerprint: Bob), 0);
        Assert.Equal(JoinVerdict.Redirect, d.Verdict);
        Assert.Equal(Relay, d.RedirectAddress);
    }

    [Fact]
    public void Allowlist_AndPassword_BothRequired()
    {
        var policy = Policy("pw", allow: new[] { Alice });
        Assert.Equal(JoinVerdict.AdmitPlayer, JoinAccess.Evaluate(policy, Attempt(fingerprint: Alice, password: "pw"), 0).Verdict);
        Assert.Equal(JoinVerdict.Reject, JoinAccess.Evaluate(policy, Attempt(fingerprint: Alice), 0).Verdict);
        Assert.Equal(JoinVerdict.Reject, JoinAccess.Evaluate(policy, Attempt(fingerprint: Bob, password: "pw"), 0).Verdict);
    }

    [Fact]
    public void Allowlist_DoesNotConstrainSpectators()
    {
        var d = JoinAccess.Evaluate(Policy(allow: new[] { Alice }), Attempt(JoinIntent.Spectate, fingerprint: Bob), 0);
        Assert.Equal(JoinVerdict.AdmitSpectator, d.Verdict);
    }

    [Fact]
    public void ParseAllowlist_ReadsCvarAndFile_KeepsOnlyFullIds_Lowercased()
    {
        var ignored = new List<string>();
        string upperBob = Bob.ToUpperInvariant();
        var ids = JoinAccessPolicy.ParseAllowlist($"{Alice}, {upperBob};deadbeef",
            new[] { "# operator's duel list", $"{new string('c', 64)}  // carol", "", "  " }, ignored);
        Assert.Equal(new HashSet<string> { Alice, Bob, new string('c', 64) }, ids);
        Assert.Equal(new[] { "deadbeef" }, ignored);
        Assert.Empty(JoinAccessPolicy.ParseAllowlist("", null));
        Assert.False(JoinAccessPolicy.IsFingerprint(new string('g', 64)));
    }

    // ---- spectator slots and the relay redirect ----

    [Fact]
    public void Spectator_ZeroSlots_Rejected()
    {
        var d = JoinAccess.Evaluate(Policy(maxSpec: 0), Attempt(JoinIntent.Spectate), 0);
        Assert.Equal(JoinVerdict.Reject, d.Verdict);
        Assert.Equal(JoinAccess.ReasonNoSpectators, d.Reason);
    }

    [Fact]
    public void Spectator_SlotsFull_Rejected_ButFreeSlotAdmits()
    {
        Assert.Equal(JoinAccess.ReasonSpectatorsFull, JoinAccess.Evaluate(Policy(maxSpec: 2), Attempt(JoinIntent.Spectate), 2).Reason);
        Assert.Equal(JoinVerdict.AdmitSpectator, JoinAccess.Evaluate(Policy(maxSpec: 2), Attempt(JoinIntent.Spectate), 1).Verdict);
    }

    [Fact]
    public void Spectator_ZeroSlots_DoesNotAffectPlayers()
    {
        Assert.Equal(JoinVerdict.AdmitPlayer, JoinAccess.Evaluate(Policy(maxSpec: 0), Attempt(), 0).Verdict);
    }

    [Fact]
    public void Spectator_WithRelay_Redirected_EvenWithZeroSlotsAndWithoutPassword()
    {
        var d = JoinAccess.Evaluate(Policy("pw", maxSpec: 0, relay: Relay), Attempt(JoinIntent.Spectate), 0);
        Assert.Equal(JoinVerdict.Redirect, d.Verdict);
        Assert.Equal(Relay, d.RedirectAddress);
        Assert.Equal(JoinAccess.ReasonRedirectSpectator, d.Reason);
    }

    [Fact]
    public void Spectator_NoRelay_NeedsThePasswordLikeAnyoneElse()
    {
        Assert.Equal(JoinAccess.ReasonPasswordMissing, JoinAccess.Evaluate(Policy("pw"), Attempt(JoinIntent.Spectate), 0).Reason);
        Assert.Equal(JoinAccess.ReasonPasswordWrong, JoinAccess.Evaluate(Policy("pw"), Attempt(JoinIntent.Spectate, password: "x"), 0).Reason);
        Assert.Equal(JoinVerdict.AdmitSpectator, JoinAccess.Evaluate(Policy("pw"), Attempt(JoinIntent.Spectate, password: "pw"), 0).Verdict);
    }

    [Fact]
    public void Player_WithRelay_AndRightPassword_IsAdmitted()
    {
        var d = JoinAccess.Evaluate(Policy("pw", allow: new[] { Alice }, maxSpec: 0, relay: Relay), Attempt(fingerprint: Alice, password: "pw"), 0);
        Assert.Equal(JoinVerdict.AdmitPlayer, d.Verdict);
    }

    // ---- handshake tails ----

    [Fact]
    public void Intent_RoundTrips_AndAbsentOrUnknownMeansPlay()
    {
        var w = new BitWriter();
        HandshakeWire.WriteIntent(w, JoinIntent.Spectate);
        var r = new BitReader(w.WrittenSpan);
        Assert.Equal(JoinIntent.Spectate, HandshakeWire.ReadIntent(ref r));

        var empty = new BitReader(ReadOnlySpan<byte>.Empty);
        Assert.Equal(JoinIntent.Play, HandshakeWire.ReadIntent(ref empty));
        var unknown = new BitReader(new byte[] { 200 });
        Assert.Equal(JoinIntent.Play, HandshakeWire.ReadIntent(ref unknown));
    }

    [Fact]
    public void ChallengeFlags_RoundTrip_AndAbsentMeansNone()
    {
        var w = new BitWriter();
        HandshakeWire.WriteChallengeFlags(w, HandshakeWire.ChallengeFlags.PasswordRequired);
        var r = new BitReader(w.WrittenSpan);
        Assert.Equal(HandshakeWire.ChallengeFlags.PasswordRequired, HandshakeWire.ReadChallengeFlags(ref r));
        var empty = new BitReader(ReadOnlySpan<byte>.Empty);
        Assert.Equal(HandshakeWire.ChallengeFlags.None, HandshakeWire.ReadChallengeFlags(ref empty));
    }

    [Fact]
    public void PasswordProof_RoundTrips_AndTruncatedReadsAsNone()
    {
        byte[] proof = JoinPassword.Proof("pw", Challenge, PublicKey);
        var w = new BitWriter();
        HandshakeWire.WritePasswordProof(w, proof);
        var r = new BitReader(w.WrittenSpan);
        Assert.Equal(proof, HandshakeWire.ReadPasswordProof(ref r));

        var w0 = new BitWriter();
        HandshakeWire.WritePasswordProof(w0, ReadOnlySpan<byte>.Empty);
        var r0 = new BitReader(w0.WrittenSpan);
        Assert.Empty(HandshakeWire.ReadPasswordProof(ref r0));

        var truncated = new BitReader(w.WrittenSpan[..10]);
        Assert.Empty(HandshakeWire.ReadPasswordProof(ref truncated));
    }

    [Fact]
    public void Redirect_RoundTrips_AndRejectsUnusableAddresses()
    {
        var w = new BitWriter();
        HandshakeWire.WriteRedirect(w, Relay, "watch there");
        var r = new BitReader(w.WrittenSpan);
        Assert.True(HandshakeWire.TryReadRedirect(ref r, out string address, out string reason));
        Assert.Equal(Relay, address);
        Assert.Equal("watch there", reason);

        foreach (string bad in new[] { "", "   ", "http://evil/x", "a b:1", new string('x', 300), "host\n:1" })
        {
            var wb = new BitWriter();
            HandshakeWire.WriteRedirect(wb, bad, "r");
            var rb = new BitReader(wb.WrittenSpan);
            Assert.False(HandshakeWire.TryReadRedirect(ref rb, out _, out _), $"'{bad}' must be refused");
        }

        var ipv6 = new BitWriter();
        HandshakeWire.WriteRedirect(ipv6, "[2001:db8::1]:26010", "");
        var r6 = new BitReader(ipv6.WrittenSpan);
        Assert.True(HandshakeWire.TryReadRedirect(ref r6, out string a6, out _));
        Assert.Equal("[2001:db8::1]:26010", a6);
    }

    // ---- the client's redirect loop guard ----

    [Fact]
    public void RedirectTrail_FollowsOneHopToTheRelay()
    {
        var trail = new RedirectTrail();
        trail.Start("duel.example.org");
        Assert.True(trail.TryFollow(Relay, out _));
        Assert.Equal(1, trail.Hops);
    }

    [Fact]
    public void RedirectTrail_RefusesABounceBackToTheStart_InAnySpelling()
    {
        var trail = new RedirectTrail();
        trail.Start("localhost");
        Assert.True(trail.TryFollow("127.0.0.1:26010", out _));
        Assert.False(trail.TryFollow("127.0.0.1:26000", out string refusal)); // == localhost, default port
        Assert.Contains("loop", refusal);
    }

    [Fact]
    public void RedirectTrail_RefusesSelfRedirect()
    {
        var trail = new RedirectTrail();
        trail.Start("Duel.Example.org:26000");
        Assert.False(trail.TryFollow("duel.example.org", out _));
    }

    [Fact]
    public void RedirectTrail_CapsTheChain()
    {
        var trail = new RedirectTrail();
        trail.Start("a:26001");
        Assert.True(trail.TryFollow("b:26001", out _));
        Assert.True(trail.TryFollow("c:26001", out _));
        Assert.False(trail.TryFollow("d:26001", out string refusal));
        Assert.Contains("Too many", refusal);
    }

    [Fact]
    public void RedirectTrail_StartResets()
    {
        var trail = new RedirectTrail();
        trail.Start("a:26001");
        Assert.True(trail.TryFollow("b:26001", out _));
        trail.Start("b:26001"); // a new connect the player asked for
        Assert.Equal(0, trail.Hops);
        Assert.True(trail.TryFollow("a:26001", out _));
    }

    [Fact]
    public void RedirectTrail_Normalize()
    {
        Assert.Equal("127.0.0.1:26000", RedirectTrail.Normalize(" LOCALHOST ", 26000));
        Assert.Equal("host:27000", RedirectTrail.Normalize("host:27000", 26000));
        Assert.Equal("2001:db8::1:26000", RedirectTrail.Normalize("2001:db8::1", 26000));
        Assert.Equal("2001:db8::1:26010", RedirectTrail.Normalize("[2001:db8::1]:26010", 26000));
        Assert.Equal("", RedirectTrail.Normalize("  ", 26000));
    }

    // ---- redirect targets given as names: resolved once, checked, then connected to by address ----

    private static RedirectTrail ResolvingTrail(Dictionary<string, string[]> dns, List<string>? lookups = null) => new()
    {
        Resolver = host =>
        {
            lookups?.Add(host);
            return dns.TryGetValue(host, out string[]? ips)
                ? ips.Select(System.Net.IPAddress.Parse).ToArray()
                : null;
        },
    };

    [Fact]
    public void RedirectTrail_NameResolvingToAPrivateAddress_IsRefusedFromAPublicServer()
    {
        var trail = ResolvingTrail(new() { ["relay.evil.example"] = new[] { "192.168.1.1" } });
        trail.Start("203.0.113.9:26000");
        Assert.False(trail.TryFollow("relay.evil.example:26010", out string refusal, out _));
        Assert.Contains("local-network", refusal);
    }

    [Fact]
    public void RedirectTrail_NameWithAnyPrivateAnswer_IsRefused()
    {
        var trail = ResolvingTrail(new() { ["relay.mixed.example"] = new[] { "198.51.100.4", "10.0.0.1" } });
        trail.Start("203.0.113.9");
        Assert.False(trail.TryFollow("relay.mixed.example:26010", out _, out _));
    }

    [Fact]
    public void RedirectTrail_PublicName_ConnectsToTheCheckedAddress()
    {
        var lookups = new List<string>();
        var trail = ResolvingTrail(new() { ["relay.example.org"] = new[] { "2001:db8::7", "198.51.100.4" } }, lookups);
        trail.Start("203.0.113.9");
        Assert.True(trail.TryFollow("relay.example.org:26010", out _, out string connectTo));
        Assert.Equal("198.51.100.4:26010", connectTo); // IPv4 preferred; never the name, so no second lookup
        Assert.Equal(new[] { "relay.example.org" }, lookups); // resolved once

        var v6 = ResolvingTrail(new() { ["relay6.example.org"] = new[] { "2001:db8::7" } });
        v6.Start("203.0.113.9");
        Assert.True(v6.TryFollow("relay6.example.org:26010", out _, out string connectTo6));
        Assert.Equal("[2001:db8::7]:26010", connectTo6);
        Assert.Equal("2001:db8::7:26010", RedirectTrail.Normalize(connectTo6, 26000));
    }

    [Fact]
    public void RedirectTrail_UnresolvableName_IsRefused_LiteralsNeedNoLookup()
    {
        var lookups = new List<string>();
        var trail = ResolvingTrail(new(), lookups);
        trail.Start("203.0.113.9");
        Assert.False(trail.TryFollow("nowhere.example:26010", out string refusal, out _));
        Assert.Contains("could not look up", refusal);

        Assert.True(trail.TryFollow("198.51.100.4:26010", out _, out string connectTo));
        Assert.Equal("198.51.100.4:26010", connectTo);
        Assert.Equal(new[] { "nowhere.example" }, lookups);
    }

    [Fact]
    public void RedirectTrail_LoopThroughAName_IsCaughtByAddress()
    {
        var trail = ResolvingTrail(new() { ["back.example"] = new[] { "203.0.113.9" } });
        trail.Start("203.0.113.9:26000");
        Assert.False(trail.TryFollow("back.example:26000", out string refusal, out _));
        Assert.Contains("redirect loop", refusal);
    }

    [Fact]
    public void RedirectTrail_LanNameOrigin_MayRedirectToALanRelay()
    {
        var trail = ResolvingTrail(new()
        {
            ["lanbox.lan"] = new[] { "192.168.0.10" },
            ["lanrelay.lan"] = new[] { "192.168.0.11" },
        });
        trail.Start("lanbox.lan");
        Assert.True(trail.OriginIsLocalScope);
        Assert.True(trail.TryFollow("lanrelay.lan:26010", out _, out string connectTo));
        Assert.Equal("192.168.0.11:26010", connectTo);
    }

    [Fact]
    public void RedirectTrail_WithoutAResolver_KeepsTheTargetAsGiven()
    {
        var trail = new RedirectTrail();
        trail.Start("203.0.113.9");
        Assert.True(trail.TryFollow("relay.example.org:26010", out _, out string connectTo));
        Assert.Equal("relay.example.org:26010", connectTo);
        Assert.Null(trail.OnRedirect("relay2.example.org:26011", "", out string next));
        Assert.Equal("relay2.example.org:26011", next);
    }

    // ---- wrong-password throttle: per network, exponential backoff, never a lockout ----

    [Theory]
    [InlineData("203.0.113.5", "203.0.113.5")]
    [InlineData(" 203.0.113.5 ", "203.0.113.5")]
    [InlineData("203.0.113.5:26000", "203.0.113.5")]
    [InlineData("::ffff:203.0.113.5", "203.0.113.5")]          // IPv4-mapped: same key as the IPv4 address
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::/64")]
    [InlineData("[2001:db8:1:2::77]:26000", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:3::1", "2001:db8:1:3::/64")]       // the next /64 is another network
    [InlineData("Not-An-IP", "not-an-ip")]
    public void Throttle_KeyFor_GroupsIPv6ByPrefix(string address, string expected) =>
        Assert.Equal(expected, JoinFailureThrottle.KeyFor(address));

    [Fact]
    public void Throttle_FreeFailuresThenDoublingBackoff_Capped()
    {
        for (int f = 1; f <= JoinFailureThrottle.FreeFailures; f++)
            Assert.Equal(0, JoinFailureThrottle.DelayAfter(f));
        Assert.Equal(JoinFailureThrottle.BaseDelaySeconds, JoinFailureThrottle.DelayAfter(JoinFailureThrottle.FreeFailures + 1));
        Assert.Equal(JoinFailureThrottle.BaseDelaySeconds * 2, JoinFailureThrottle.DelayAfter(JoinFailureThrottle.FreeFailures + 2));
        Assert.Equal(JoinFailureThrottle.BaseDelaySeconds * 4, JoinFailureThrottle.DelayAfter(JoinFailureThrottle.FreeFailures + 3));
        Assert.Equal(JoinFailureThrottle.MaxDelaySeconds, JoinFailureThrottle.DelayAfter(JoinFailureThrottle.FreeFailures + 40));
        Assert.Equal(JoinFailureThrottle.MaxDelaySeconds, JoinFailureThrottle.DelayAfter(int.MaxValue));
    }

    [Fact]
    public void Throttle_IsARateLimit_NeverALockout()
    {
        // A guesser who retries the instant it may: the key is never closed longer than MaxDelaySeconds at a
        // time, so anyone else behind the same address gets a turn within that.
        var t = new JoinFailureThrottle();
        double now = 0;
        int checks = 0;
        while (now < 3600)
        {
            double wait = t.RetryAfter("198.51.100.1", now);
            Assert.InRange(wait, 0, JoinFailureThrottle.MaxDelaySeconds);
            if (wait > 0) { now += wait; continue; }
            t.RecordFailure("198.51.100.1", now);
            checks++;
        }
        // ...and the guesser is held to about two checks a minute once the backoff saturates.
        Assert.InRange(checks, 100, 140);
        Assert.False(t.IsBlocked("198.51.100.2", now), "another network is untouched");
    }

    [Fact]
    public void Throttle_EarlyAttemptsDoNotExtendTheWait()
    {
        // Only a password that was actually checked counts; refusals for arriving early cost nothing more.
        var t = new JoinFailureThrottle();
        for (int i = 0; i <= JoinFailureThrottle.FreeFailures; i++) t.RecordFailure("k", 0);
        Assert.Equal(JoinFailureThrottle.BaseDelaySeconds, t.RetryAfter("k", 0));
        for (int i = 0; i < 50; i++) Assert.True(t.IsBlocked("k", 0.01 * i));
        Assert.False(t.IsBlocked("k", JoinFailureThrottle.BaseDelaySeconds));
    }

    [Fact]
    public void Throttle_CountFadesAfterQuiet_AndSuccessClearsIt()
    {
        var t = new JoinFailureThrottle();
        for (int i = 0; i < JoinFailureThrottle.FreeFailures + 3; i++) t.RecordFailure("k", i * 100);
        Assert.Equal(0, t.RecordFailure("k", 10_000), 3); // long quiet: starts from zero, a free failure again
        Assert.Equal(1, t.FailuresOf("k", 10_000));

        for (int i = 0; i < JoinFailureThrottle.FreeFailures + 2; i++) t.RecordFailure("k", 10_000 + i * 60);
        Assert.True(t.FailuresOf("k", 10_300) > JoinFailureThrottle.FreeFailures);
        t.RecordSuccess("k");
        Assert.False(t.IsBlocked("k", 10_300));
        Assert.Equal(0, t.FailuresOf("k", 10_300));
    }

    [Fact]
    public void Throttle_MemoryIsBounded()
    {
        var t = new JoinFailureThrottle();
        for (int i = 0; i < JoinFailureThrottle.MaxTracked + 50; i++)
            t.RecordFailure("net" + i, 0);
        // The newest key is tracked; the bound held (the oldest got dropped rather than the table growing).
        Assert.Equal(1, t.FailuresOf("net" + (JoinFailureThrottle.MaxTracked + 49), 0));
    }

    [Fact]
    public void Throttle_ReasonNamesTheWait()
    {
        Assert.Contains("Try again in 3 s", JoinFailureThrottle.ReasonBlocked(2.2));
        Assert.Contains("Try again in 1 s", JoinFailureThrottle.ReasonBlocked(0.001));
    }
}
