using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T80] The server's admission sequence (<see cref="JoinGate"/>: local-host bypass, password throttle, access
/// rules, seat check, in that order), the no-spectators rule for play-intent clients, the watch-only connection
/// reserve, the cached join policy, and the client's redirect flow as Shell runs it (connect → redirect →
/// follow → loop refused). ServerNet and Shell are thin over these, so the wiring's decisions are tested here.
/// </summary>
public class JoinGateTests
{
    private const string Relay = "relay.example.org:26010";
    private static readonly string DuelistA = new('a', 64);
    private static readonly string DuelistB = new('b', 64);
    private static readonly string Stranger = new('c', 64);
    private static readonly byte[] Challenge = Enumerable.Range(0, ServerChallenge.ChallengeSize).Select(i => (byte)i).ToArray();
    private static readonly byte[] PublicKey = Enumerable.Range(0, 91).Select(i => (byte)(200 - i)).ToArray();

    private static JoinAccessPolicy Policy(string password = "", IEnumerable<string>? allow = null, int maxSpec = -1, string relay = "")
        => new(password, new HashSet<string>(allow ?? Array.Empty<string>()), maxSpec, relay);

    private static JoinAttempt Attempt(string id, JoinIntent intent = JoinIntent.Play, string? password = null) =>
        new(intent, id, Challenge, PublicKey,
            password is null ? Array.Empty<byte>() : JoinPassword.Proof(password, Challenge, PublicKey));

    private static JoinGateInput Input(JoinAccessPolicy policy, JoinAttempt attempt, int seatsTaken = 0, int maxSeats = 2,
        int spectators = 0, bool slotFree = true, bool localHost = false, string address = "203.0.113.5", double now = 0) =>
        new(localHost, address, now, policy, attempt, spectators, seatsTaken, maxSeats, slotFree);

    // ---- reviewer finding 1: watch-only spectators must not take player seats ----

    [Fact]
    public void PrivateDuel_StrangersWatchingDoNotBlockTheDuelists()
    {
        // maxplayers 2, allowlist = the two duelists, no password, no relay, default sv_maxspectators (-1 → the
        // reserve, here 2). Two strangers come to watch, then both duelists arrive.
        var gate = new JoinGate();
        JoinAccessPolicy policy = Policy(allow: new[] { DuelistA, DuelistB },
            maxSpec: JoinAccessPolicy.EffectiveSpectatorCap(-1, JoinAccessPolicy.SpectatorPeerReserve(-1, 2)));
        int seats = 0, spectators = 0;
        foreach (string s in new[] { Stranger, new string('d', 64) })
        {
            JoinGateOutcome o = gate.Judge(Input(policy, Attempt(s, JoinIntent.Spectate), seats, spectators: spectators));
            Assert.True(o.SpectatorOnly);
            spectators++; // watch-only: ClientManager.SeatCount does not count them
        }
        foreach (string d in new[] { DuelistA, DuelistB })
        {
            JoinGateOutcome o = gate.Judge(Input(policy, Attempt(d), seats, spectators: spectators));
            Assert.True(o.Admitted, $"duelist refused: {o.Decision.Reason}");
            Assert.False(o.SpectatorOnly);
            seats++;
        }
        // A third would-be watcher finds the spectator pool full, and it never reads "server is full".
        JoinGateOutcome third = gate.Judge(Input(policy, Attempt(new string('e', 64), JoinIntent.Spectate), seats, spectators: spectators));
        Assert.Equal(JoinRefusal.Access, third.Refusal);
        Assert.Equal(JoinAccess.ReasonSpectatorsFull, third.Decision.Reason);
    }

    [Fact]
    public void SeatCheck_AppliesToPlayers_NotToWatchOnlySpectators()
    {
        var gate = new JoinGate();
        JoinGateOutcome player = gate.Judge(Input(JoinAccessPolicy.Open, Attempt(DuelistA), seatsTaken: 2, maxSeats: 2));
        Assert.Equal(JoinRefusal.ServerFull, player.Refusal);
        Assert.Equal(JoinGate.ReasonServerFull, player.Decision.Reason);

        JoinGateOutcome watcher = gate.Judge(Input(JoinAccessPolicy.Open, Attempt(Stranger, JoinIntent.Spectate), seatsTaken: 2, maxSeats: 2));
        Assert.True(watcher.SpectatorOnly);
    }

    [Fact]
    public void AccessRules_RunBeforeTheSeatCheck_SoAStrangerHearsWhy()
    {
        var gate = new JoinGate();
        JoinGateOutcome o = gate.Judge(Input(Policy("long-enough-password"), Attempt(Stranger), seatsTaken: 2, maxSeats: 2));
        Assert.Equal(JoinRefusal.Access, o.Refusal);
        Assert.Equal(JoinAccess.ReasonPasswordMissing, o.Decision.Reason);
    }

    [Fact]
    public void LocalHost_SkipsTheRules_ButNotTheSeatCheck()
    {
        var gate = new JoinGate();
        JoinAccessPolicy locked = Policy("pw-pw-pw-pw", allow: new[] { DuelistA }, maxSpec: 0, relay: Relay);
        JoinGateOutcome host = gate.Judge(Input(locked, Attempt(Stranger), localHost: true, slotFree: false));
        Assert.True(host.Admitted);
        Assert.False(host.MustPlay, "the loopback observer of a dedicated host must not be forced into the match");

        JoinGateOutcome full = gate.Judge(Input(locked, Attempt(Stranger), seatsTaken: 2, maxSeats: 2, localHost: true));
        Assert.Equal(JoinRefusal.ServerFull, full.Refusal);
    }

    // ---- throttle wiring (counted by flag, not by comparing reason strings) ----

    [Fact]
    public void WrongPasswords_BackOffTheNetwork_ThenTheRightPasswordGetsIn()
    {
        var gate = new JoinGate();
        JoinAccessPolicy policy = Policy("the-real-password");
        int guesses = JoinFailureThrottle.FreeFailures + 1;
        for (int i = 0; i < guesses; i++)
        {
            JoinGateOutcome o = gate.Judge(Input(policy, Attempt(Stranger, password: "guess" + i), now: 0));
            Assert.True(o.Decision.WrongPassword);
            Assert.Equal(JoinFailureThrottle.DelayAfter(i + 1), o.ThrottleDelay);
        }
        // During the wait, even the right password is not looked at, and the refusal says how long to wait.
        JoinGateOutcome early = gate.Judge(Input(policy, Attempt(DuelistA, password: "the-real-password"), now: 0.5));
        Assert.Equal(JoinRefusal.Throttled, early.Refusal);
        Assert.Equal(JoinFailureThrottle.ReasonBlocked(JoinFailureThrottle.BaseDelaySeconds - 0.5), early.Decision.Reason);

        // Another network is unaffected, and once the (short, bounded) wait is over the right password works.
        Assert.True(gate.Judge(Input(policy, Attempt(DuelistA, password: "the-real-password"), address: "198.51.100.7", now: 0.5)).Admitted);
        Assert.True(gate.Judge(Input(policy, Attempt(DuelistA, password: "the-real-password"),
            now: JoinFailureThrottle.BaseDelaySeconds)).Admitted);
    }

    [Fact]
    public void WrongPasswords_FromAnIPv6Host_HoppingAddressesInItsSlash64_ShareOneBudget()
    {
        var gate = new JoinGate();
        JoinAccessPolicy policy = Policy("the-real-password");
        for (int i = 0; i <= JoinFailureThrottle.FreeFailures; i++)
            gate.Judge(Input(policy, Attempt(Stranger, password: "guess" + i), address: $"2001:db8:5:6::{i + 1:x}", now: 0));
        JoinGateOutcome hop = gate.Judge(Input(policy, Attempt(Stranger, password: "another"), address: "2001:db8:5:6:ffff::9", now: 0.1));
        Assert.Equal(JoinRefusal.Throttled, hop.Refusal);
        Assert.Equal("2001:db8:5:6::/64", hop.ThrottleKey);
        // A different /64 (another customer) is not slowed.
        Assert.Equal(JoinRefusal.Access, gate.Judge(Input(policy, Attempt(Stranger, password: "x"), address: "2001:db8:5:7::1", now: 0.1)).Refusal);
    }

    [Fact]
    public void SharedNat_GuesserNeverStarvesAnAllowlistedDuelist()
    {
        // A stranger hammering wrong passwords from the same carrier NAT as the duelist: the duelist's checks
        // are spent from their own verified identity's budget, so they get straight in.
        var gate = new JoinGate();
        JoinAccessPolicy policy = Policy("the-real-password", allow: new[] { DuelistA, DuelistB });
        const string nat = "100.64.7.7";
        for (int i = 0; i < 20; i++)
            gate.Judge(Input(policy, Attempt(Stranger, password: "guess" + i), address: nat, now: i * 0.01));
        Assert.Equal(JoinRefusal.Throttled, gate.Judge(Input(policy, Attempt(Stranger, password: "x"), address: nat, now: 1)).Refusal);

        JoinGateOutcome duelist = gate.Judge(Input(policy, Attempt(DuelistA, password: "the-real-password"), address: nat, now: 1));
        Assert.True(duelist.Admitted, duelist.Decision.Reason);
        Assert.Equal(JoinFailureThrottle.IdentityKey(DuelistA), JoinGate.ThrottleKey(
            Input(policy, Attempt(DuelistA.ToUpperInvariant()), address: nat)));
    }

    [Fact]
    public void SharedNat_WithoutAnAllowlist_APlayerWaitsAtMostTheCap()
    {
        var gate = new JoinGate();
        JoinAccessPolicy policy = Policy("the-real-password");
        const string nat = "100.64.7.7";
        double now = 0;
        // The guesser retries the moment it may, for ten minutes.
        while (now < 600)
        {
            JoinGateOutcome g = gate.Judge(Input(policy, Attempt(Stranger, password: "guess"), address: nat, now: now));
            now += g.Refusal == JoinRefusal.Throttled ? 0.05 : 0.001;
        }
        // A real player arriving now is in within MaxDelaySeconds, retrying once a second.
        double start = now;
        while (!gate.Judge(Input(policy, Attempt(DuelistA, password: "the-real-password"), address: nat, now: now)).Admitted)
            now += 1;
        Assert.InRange(now - start, 0, JoinFailureThrottle.MaxDelaySeconds);
    }

    [Fact]
    public void MissingPasswords_AreNeverCountedAsGuesses()
    {
        var gate = new JoinGate();
        for (int i = 0; i < JoinFailureThrottle.FreeFailures * 5; i++)
        {
            JoinGateOutcome o = gate.Judge(Input(Policy("the-real-password"), Attempt(Stranger), now: i));
            Assert.False(o.Decision.WrongPassword);
            Assert.Equal(JoinRefusal.Access, o.Refusal);
        }
        Assert.True(gate.Judge(Input(Policy("the-real-password"), Attempt(Stranger, password: "the-real-password"), now: 20)).Admitted);
    }

    [Fact]
    public void WrongPassword_FromASpectator_IsFlaggedToo()
    {
        JoinDecision d = JoinAccess.Evaluate(Policy("pw-pw-pw-pw"), Attempt(Stranger, JoinIntent.Spectate, "nope"), 0);
        Assert.True(d.WrongPassword);
    }

    // ---- reviewer finding 2: "no spectators" holds for play-intent clients too ----

    [Fact]
    public void NoSpectatorServer_AdmitsPlayIntentOnlyAsMustPlay()
    {
        JoinDecision d = JoinAccess.Evaluate(Policy(maxSpec: 0), Attempt(Stranger), 0, playerSlotFree: true);
        Assert.Equal(JoinVerdict.AdmitPlayer, d.Verdict);
        Assert.True(d.MustPlay);
    }

    [Fact]
    public void NoSpectatorServer_WithTheMatchFull_RefusesPlayIntent()
    {
        JoinDecision d = JoinAccess.Evaluate(Policy(maxSpec: 0), Attempt(Stranger), 0, playerSlotFree: false);
        Assert.Equal(JoinVerdict.Reject, d.Verdict);
        Assert.Equal(JoinAccess.ReasonMatchFullNoSpectators, d.Reason);
    }

    [Fact]
    public void RelayServer_WithTheMatchFull_RedirectsPlayIntent()
    {
        JoinDecision d = JoinAccess.Evaluate(Policy(relay: Relay), Attempt(Stranger), 0, playerSlotFree: false);
        Assert.Equal(JoinVerdict.Redirect, d.Verdict);
        Assert.Equal(Relay, d.RedirectAddress);
        Assert.Equal(JoinAccess.ReasonRedirectMatchFull, d.Reason);
    }

    [Fact]
    public void RelayServer_AllowlistedDuelist_IsMustPlay()
    {
        JoinDecision d = JoinAccess.Evaluate(Policy(allow: new[] { DuelistA }, relay: Relay), Attempt(DuelistA), 0);
        Assert.Equal(JoinVerdict.AdmitPlayer, d.Verdict);
        Assert.True(d.MustPlay);
    }

    [Fact]
    public void OrdinaryServer_NeverForcesPlay_AndIgnoresTheSlotCount()
    {
        foreach (int maxSpec in new[] { -1, 4 })
        {
            JoinDecision d = JoinAccess.Evaluate(Policy(maxSpec: maxSpec), Attempt(Stranger), 0, playerSlotFree: false);
            Assert.Equal(JoinVerdict.AdmitPlayer, d.Verdict);
            Assert.False(d.MustPlay);
        }
    }

    [Fact]
    public void SpectatorsRefused_IsZeroSlotsOrARelay()
    {
        Assert.True(Policy(maxSpec: 0).SpectatorsRefused);
        Assert.True(Policy(relay: Relay).SpectatorsRefused);
        Assert.True(Policy(maxSpec: 5, relay: Relay).SpectatorsRefused);
        Assert.False(Policy().SpectatorsRefused);
        Assert.False(Policy(maxSpec: 3).SpectatorsRefused);
    }

    // ---- the watch-only connection reserve ----

    [Theory]
    [InlineData(-1, 16, 4)]    // automatic: a quarter of the seats...
    [InlineData(-1, 64, 16)]
    [InlineData(-1, 2, 2)]     // ...at least 2 (a duel can still be watched)...
    [InlineData(-1, 1, 1)]     // ...but never more than the seats
    [InlineData(-1, 0, 0)]
    [InlineData(0, 16, 0)]
    [InlineData(4, 16, 4)]
    [InlineData(40, 16, 40)]   // an explicit number may exceed the seats: the operator asked for it
    [InlineData(5000, 16, JoinAccessPolicy.MaxSpectatorReserve)]
    [InlineData(-1, 8000, JoinAccessPolicy.MaxSpectatorReserve)]
    public void SpectatorPeerReserve(int cvar, int slots, int expected) =>
        Assert.Equal(expected, JoinAccessPolicy.SpectatorPeerReserve(cvar, slots));

    [Fact]
    public void DefaultSpectatorReserve_NeverDoublesTheConnectionsOfAServerWithMoreThanTwoSeats()
    {
        for (int slots = 3; slots <= 256; slots++)
            Assert.True(slots + JoinAccessPolicy.DefaultSpectatorReserve(slots) < 2 * slots,
                $"{slots} seats → {JoinAccessPolicy.DefaultSpectatorReserve(slots)} watch-only connections");
    }

    [Theory]
    [InlineData(-1, 16, 16)]
    [InlineData(0, 16, 0)]
    [InlineData(4, 16, 4)]
    [InlineData(40, 16, 16)]   // raised at runtime past the reserve opened at start: clamped
    [InlineData(4, 0, 0)]      // started with sv_maxspectators 0: no connections to give
    public void EffectiveSpectatorCap(int cvar, int reserve, int expected) =>
        Assert.Equal(expected, JoinAccessPolicy.EffectiveSpectatorCap(cvar, reserve));

    // ---- the cached policy (reviewer finding: per-attempt disk stats and log spam on the sim thread) ----

    private sealed class FakeFiles
    {
        public bool Exists = true;
        public DateTime Stamp = new(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
        public string[] Lines = Array.Empty<string>();
        public int Stats, Reads;
        public readonly List<string> Warnings = new();

        public JoinPolicyCache Cache() => new(f => "/data/" + f,
            _ => { Stats++; return new JoinPolicyCache.FileState(Exists, Stamp); },
            _ => { Reads++; return Lines; },
            Warnings.Add);
    }

    private static JoinPolicyCvars Cvars(string password = "", string allow = "", string file = "", string maxSpec = "-1",
        string relay = "", int reserve = 8) => new(password, allow, file, maxSpec, relay, reserve);

    [Fact]
    public void PolicyCache_RebuildsOnlyWhenACvarChanges()
    {
        var files = new FakeFiles();
        JoinPolicyCache cache = files.Cache();
        JoinAccessPolicy first = cache.Get(Cvars(password: "x"), 0);
        for (int i = 1; i < 100; i++)
            Assert.Same(first, cache.Get(Cvars(password: "x"), i * 0.01));
        Assert.Equal(1, cache.Rebuilds);
        JoinAccessPolicy changed = cache.Get(Cvars(password: "y"), 1);
        Assert.Equal("y", changed.Password);
        Assert.Equal(2, cache.Rebuilds);
        Assert.Equal(0, files.Stats);
    }

    [Fact]
    public void PolicyCache_StatsTheAllowlistFileAtMostEveryFewSeconds_AndPicksUpEdits()
    {
        var files = new FakeFiles { Lines = new[] { DuelistA } };
        JoinPolicyCache cache = files.Cache();
        Assert.Contains(DuelistA, cache.Get(Cvars(file: "allow.txt"), 0).Allowlist);
        for (int i = 0; i < 50; i++)
            cache.Get(Cvars(file: "allow.txt"), 0.01 * i);
        Assert.Equal(1, files.Stats);
        Assert.Equal(1, files.Reads);

        // Unchanged file after the interval: stat'd again, not re-read, not rebuilt.
        cache.Get(Cvars(file: "allow.txt"), JoinPolicyCache.FileRecheckSeconds + 0.1);
        Assert.Equal(2, files.Stats);
        Assert.Equal(1, files.Reads);
        Assert.Equal(1, cache.Rebuilds);

        // The operator edits it: picked up at the next check.
        files.Lines = new[] { DuelistA, DuelistB };
        files.Stamp = files.Stamp.AddSeconds(5);
        JoinAccessPolicy edited = cache.Get(Cvars(file: "allow.txt"), 2 * JoinPolicyCache.FileRecheckSeconds + 0.2);
        Assert.Contains(DuelistB, edited.Allowlist);
        Assert.Equal(2, files.Reads);
    }

    [Fact]
    public void PolicyCache_AMissingFile_IsReportedOnce_NotPerAttempt()
    {
        var files = new FakeFiles { Exists = false };
        JoinPolicyCache cache = files.Cache();
        for (int i = 0; i < 200; i++)
            cache.Get(Cvars(file: "missing.txt"), i * 0.5);
        Assert.Single(files.Warnings);
        Assert.Contains("not found", files.Warnings[0]);
        Assert.True(files.Stats <= 200 * 0.5 / JoinPolicyCache.FileRecheckSeconds + 1);

        // It appears, then disappears again: each change is reported once.
        files.Exists = true;
        files.Lines = new[] { DuelistA };
        Assert.Contains(DuelistA, cache.Get(Cvars(file: "missing.txt"), 1000).Allowlist);
        files.Exists = false;
        Assert.Empty(cache.Get(Cvars(file: "missing.txt"), 1010).Allowlist);
        Assert.Equal(2, files.Warnings.Count);
    }

    [Fact]
    public void PolicyCache_BadAllowlistEntries_AreReportedOnce()
    {
        var files = new FakeFiles();
        JoinPolicyCache cache = files.Cache();
        for (int i = 0; i < 20; i++)
            cache.Get(Cvars(allow: "deadbeef " + DuelistA), i);
        Assert.Single(files.Warnings);
        Assert.Contains("ignored 1 entry", files.Warnings[0]);
    }

    [Theory]
    [InlineData("-1", 8, 8)]
    [InlineData("", 8, 8)]
    [InlineData("junk", 8, 8)]
    [InlineData("0", 8, 0)]
    [InlineData("3", 8, 3)]
    [InlineData("3.0", 8, 3)]
    [InlineData("50", 8, 8)]
    public void PolicyCache_ClampsTheSpectatorCapToTheReserve(string cvar, int reserve, int expected)
    {
        JoinPolicyCache cache = new FakeFiles().Cache();
        Assert.Equal(expected, cache.Get(Cvars(maxSpec: cvar, reserve: reserve), 0).MaxSpectators);
    }

    // ---- the client's redirect flow, as Shell runs it ----

    [Fact]
    public void ShellFlow_FollowsToTheRelay_AndRefusesTheBounceBack()
    {
        var trail = new RedirectTrail();
        trail.BeginConnect("duel.example.org", followingRedirect: false);    // the player clicks a server
        Assert.Null(trail.OnRedirect(Relay, "Spectators watch through the relay."));
        trail.BeginConnect(Relay, followingRedirect: true);                  // Shell follows: trail kept
        string? failure = trail.OnRedirect("duel.example.org:26000", "Go back.");
        Assert.NotNull(failure);
        Assert.StartsWith("Go back.", failure);
        Assert.Contains("loop", failure);
    }

    [Fact]
    public void ShellFlow_AMapReconnectOnTheRelay_KeepsTheTrail()
    {
        var trail = new RedirectTrail();
        trail.BeginConnect("duel.example.org", followingRedirect: false);
        Assert.Null(trail.OnRedirect(Relay, ""));
        trail.BeginConnect(Relay, followingRedirect: true);
        trail.BeginConnect(Relay, followingRedirect: true); // OnMapReconnect passes followingRedirect through
        Assert.Equal(1, trail.Hops);
        Assert.NotNull(trail.OnRedirect("duel.example.org", ""));
    }

    [Fact]
    public void ShellFlow_ANewConnectThePlayerAsksFor_StartsAFreshTrail()
    {
        var trail = new RedirectTrail();
        trail.BeginConnect("duel.example.org", followingRedirect: false);
        Assert.Null(trail.OnRedirect(Relay, ""));
        trail.BeginConnect("duel.example.org", followingRedirect: false);
        Assert.Equal(0, trail.Hops);
        Assert.Null(trail.OnRedirect(Relay, ""));
    }

    [Fact]
    public void ShellFlow_AFollowWithNoTrailYet_StartsOne()
    {
        var trail = new RedirectTrail();
        trail.BeginConnect(Relay, followingRedirect: true);
        Assert.Equal(RedirectTrail.Normalize(Relay, 26000), trail.Visited.Single());
    }

    // ---- redirect target policy (reviewer finding: hostile redirects) ----

    [Theory]
    [InlineData("192.168.1.1:26010")]
    [InlineData("10.0.0.5:26010")]
    [InlineData("172.20.1.1:26010")]
    [InlineData("127.0.0.1:26010")]
    [InlineData("localhost:26010")]
    [InlineData("169.254.0.1:26010")]
    [InlineData("100.64.0.1:26010")]
    [InlineData("[::1]:26010")]
    [InlineData("[fe80::1]:26010")]
    [InlineData("[fd00::1]:26010")]
    [InlineData("[::ffff:192.168.0.1]:26010")]
    [InlineData("255.255.255.255:26010")]
    [InlineData("0.0.0.0:26010")]
    public void PublicServer_CannotRedirectIntoTheLocalNetwork(string target)
    {
        var trail = new RedirectTrail();
        trail.BeginConnect("203.0.113.9", followingRedirect: false);
        string? failure = trail.OnRedirect(target, "");
        Assert.NotNull(failure);
        Assert.Contains("local-network", failure);
    }

    [Fact]
    public void LanServer_MayRedirectToALanRelay()
    {
        var trail = new RedirectTrail();
        trail.BeginConnect("192.168.1.20", followingRedirect: false);
        Assert.Null(trail.OnRedirect("192.168.1.21:26010", ""));
    }

    [Theory]
    [InlineData("relay.example.org:80")]
    [InlineData("198.51.100.4:53")]
    [InlineData("198.51.100.4:1023")]
    public void Redirect_ToASystemPort_IsRefused(string target)
    {
        var trail = new RedirectTrail();
        trail.BeginConnect("203.0.113.9", followingRedirect: false);
        Assert.Contains("system port", trail.OnRedirect(target, ""));
    }

    [Fact]
    public void Redirect_ToAPublicHostOrName_IsFollowed()
    {
        var trail = new RedirectTrail();
        trail.BeginConnect("203.0.113.9", followingRedirect: false);
        Assert.Null(trail.OnRedirect("198.51.100.4:26010", ""));
        Assert.Null(trail.OnRedirect("relay.example.org", "")); // default port 26000
    }

    [Fact]
    public void FollowingARedirect_ConnectsAsASpectator_WithoutThePassword()
    {
        Assert.Equal(("", JoinIntent.Spectate), RedirectTrail.JoinSettings("saved-password", false, followingRedirect: true));
        Assert.Equal(("saved-password", JoinIntent.Play), RedirectTrail.JoinSettings("saved-password", false, followingRedirect: false));
        Assert.Equal(("saved-password", JoinIntent.Spectate), RedirectTrail.JoinSettings("saved-password", true, followingRedirect: false));
        Assert.Equal(("", JoinIntent.Play), RedirectTrail.JoinSettings(null!, false, followingRedirect: false));
    }

    // ---- redirect wire: reason length, and the fallback for clients that predate the redirect ----

    [Fact]
    public void RedirectReason_IsCutToTheDialogLimit()
    {
        var w = new BitWriter();
        HandshakeWire.WriteRedirect(w, Relay, new string('r', 60000));
        var r = new BitReader(w.WrittenSpan);
        Assert.True(HandshakeWire.TryReadRedirect(ref r, out _, out string reason));
        Assert.Equal(HandshakeWire.MaxRedirectReasonLength, reason.Length);
    }

    [Fact]
    public void LegacyRejectText_NamesTheRelay()
    {
        Assert.Equal("Watch there. Connect to " + Relay + " instead.", HandshakeWire.LegacyRedirectRejectText(Relay, "Watch there."));
        Assert.Contains(Relay, HandshakeWire.LegacyRedirectRejectText(Relay, ""));
    }
}
