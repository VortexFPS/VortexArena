using System.Globalization;
using VortexArena.Common;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests.Legacy;

[Collection("GlobalState")]
public sealed class PlayerStatsV9ParityTests
{
    public PlayerStatsV9ParityTests()
    {
        Api.Services = new EngineServices(new CollisionWorld());
        Cvars.RegisterDefaults();
        ServerFlags.Value = 0;
    }

    private static Player MakePlayer(int id, string name, string persistentId = "", bool isBot = false, int team = 0) =>
        new()
        {
            PlayerId = id,
            NetName = name,
            NetAddress = $"198.51.100.{id}",
            PersistentId = persistentId,
            Flags = EntFlags.Client,
            IsBot = isBot,
            Team = team,
        };

    [Fact]
    public void ConsentGates_UidTracking_Uid2Name_UidRanking_AndMidMatchConsentUpdate()
    {
        Cvars.Set("g_playerstats_gamereport_uri", "https://custom.xonstat.invalid/stats/submit");
        var tracking = new Dictionary<Player, int>();
        var showName = new Dictionary<Player, int>();
        var ranking = new Dictionary<Player, int>();

        var ps = new PlayerStats
        {
            AllowUidTrackingProvider = p => tracking.TryGetValue(p, out int v) ? v : 1,
            AllowUid2NameProvider = p => showName.TryGetValue(p, out int v) ? v : -1,
            AllowUidRankingProvider = p => ranking.TryGetValue(p, out int v) ? v : 1,
        };
        ps.Init();

        // Human 1: full consent (tracking=1, uid2name=1, ranking=1).
        Player p1 = MakePlayer(1, "Consenting", persistentId: "FP_P1_AAA");
        tracking[p1] = 1;
        showName[p1] = 1;
        ranking[p1] = 1;

        // Human 2: opted out of tracking, name, and ranking.
        Player p2 = MakePlayer(2, "PrivatePlayer", persistentId: "FP_P2_SECRET");
        tracking[p2] = 0;
        showName[p2] = 0;
        ranking[p2] = 0;

        // Human 3: starts opted out of tracking, opts in mid-match via UpdatePlayerConsent.
        Player p3 = MakePlayer(3, "LateOptIn", persistentId: "FP_P3_LATE");
        tracking[p3] = 0;
        showName[p3] = -1; // default -1 => name omitted
        ranking[p3] = 1;

        // Bot 4: always emits netname, never emits `r` ranked line.
        Player bot = MakePlayer(4, "Botty", isBot: true);

        ps.AddPlayer(p1);
        ps.AddPlayer(p2);
        ps.AddPlayer(p3);
        ps.AddPlayer(bot);

        Assert.Equal("FP_P1_AAA", ps.StatsIdOf(p1));
        Assert.Equal("player#2", ps.StatsIdOf(p2));
        Assert.Equal("player#3", ps.StatsIdOf(p3));
        Assert.StartsWith("bot#", ps.StatsIdOf(bot));

        // Human 3 opts into tracking mid-match.
        tracking[p3] = 1;
        ps.UpdatePlayerConsent(p3);
        Assert.Equal("FP_P3_LATE", ps.StatsIdOf(p3));

        string report = ps.GameReport(true, new[] { p1, p2, p3, bot }, now: 120f, teamplay: false);

        // Human 1: persistent ID, netname, r 1.
        Assert.Contains("P FP_P1_AAA\ni 1\nn Consenting\nr 1\n", report);

        // Human 2: anonymized player#2, NO persistent ID, NO netname, r 0.
        Assert.DoesNotContain("FP_P2_SECRET", report);
        Assert.DoesNotContain("PrivatePlayer", report);
        Assert.Contains("P player#2\ni 2\nr 0\n", report);

        // Human 3: upgraded to FP_P3_LATE, no netname (uid2name == -1), r 1.
        Assert.DoesNotContain("LateOptIn", report);
        Assert.Contains("P FP_P3_LATE\ni 3\nr 1\n", report);

        // Bot: bot# id, emits netname, does NOT emit `r`.
        int botSection = report.IndexOf("P bot#", StringComparison.Ordinal);
        Assert.True(botSection >= 0);
        int nextPlayer = report.IndexOf("\nP ", botSection + 1, StringComparison.Ordinal);
        string botBlock = nextPlayer >= 0 ? report[botSection..nextPlayer] : report[botSection..];
        Assert.Contains("n Botty", botBlock);
        Assert.DoesNotContain("\nr ", botBlock);
    }

    [Fact]
    public void Alivetime_FlushesOnEveryDeathAndObserverTransition_NoUndercount()
    {
        Cvars.Set("g_playerstats_gamereport_uri", "https://stats.xonotic.org/stats/submit");
        var ps = new PlayerStats();
        ps.Init();

        Player p = MakePlayer(1, "Survivor", persistentId: "FP_SURV");
        Player killer = MakePlayer(2, "Killer", persistentId: "FP_KILL");
        ps.AddPlayer(p);
        ps.AddPlayer(killer);

        // Life 1: spawn at t=10, killed at t=25 => 15s.
        ps.BeginAlivetime(p, 10f);
        ps.RecordDeath(killer, p, now: 25f, teamplay: false, attackerKillStreak: 1, victimScoreAfterDeath: 0);
        Assert.Equal(15f, ps.GetPlayer(p, PlayerStats.Alivetime), precision: 3);

        // Life 2: respawn at t=30, move to observer at t=50 => +20s = 35s.
        ps.BeginAlivetime(p, 30f);
        ps.FlushAlivetime(p, 50f);
        Assert.Equal(35f, ps.GetPlayer(p, PlayerStats.Alivetime), precision: 3);

        // Life 3: respawn at t=60, match ends at t=70 => +10s = 45s.
        ps.BeginAlivetime(p, 60f);
        string report = ps.GameReport(true, new[] { p, killer }, now: 70f, teamplay: false);

        Assert.Contains("e alivetime 45\n", report);
        Assert.Contains("e joins 1\n", report);
    }

    [Fact]
    public void V9Headers_DuelHack_ServerFlags_AndOptionalRpAndL()
    {
        // Official XonStat URI sets PlayerStats ONLY (not PlayerStatsCustom) when sv_public > 0 + signer available.
        Cvars.Set("g_playerstats_gamereport_uri", PlayerStats.DefaultGameReportUri);
        Cvars.Set("sv_public", "1");
        Cvars.Set("modname", "VortexArena");
        Cvars.Set("hostname", "Vortex Duel Arena");
        Cvars.Set("g_playerstats_gamereport_ladder", "summer-cup");

        var ps = new PlayerStats
        {
            WatermarkProvider = () => "v0.9.0-test",
            GametypeProvider = () => "dm",
            MapNameProvider = () => "aerowalk",
            MatchIdProvider = () => "42.1700000000.123456",
            PurechangesCountProvider = () => 3,
            PortProvider = () => 26001,
            GameStartTimeProvider = () => 15f,
            RoundsPlayedProvider = () => 7,
            MaxPlayersProvider = () => 2,
            ActivePlayerCountProvider = () => 2,
        };
        ps.Init();

        Assert.NotEqual(0, ServerFlags.Value & ServerFlags.PlayerStats);
        Assert.Equal(0, ServerFlags.Value & ServerFlags.PlayerStatsCustom);

        // Private server (sv_public 0) with official XonStat URI must NOT set SERVERFLAG_PLAYERSTATS (QC playerstats.qc:303).
        Cvars.Set("sv_public", "0");
        var psPrivate = new PlayerStats();
        psPrivate.Init();
        Assert.Equal(0, ServerFlags.Value & ServerFlags.PlayerStats);
        Assert.Equal(0, ServerFlags.Value & ServerFlags.PlayerStatsCustom);

        // Public server without crypto signer also must NOT advertise official SERVERFLAG_PLAYERSTATS.
        Cvars.Set("sv_public", "1");
        var psUnsigned = new PlayerStats { HasCryptoSignerProvider = () => false };
        psUnsigned.Init();
        Assert.Equal(0, ServerFlags.Value & ServerFlags.PlayerStats);
        Cvars.Set("sv_public", "0");

        // Re-init ps with sv_public 1 for full V9 header verification.
        Cvars.Set("sv_public", "1");
        ps.Init();

        Player a = MakePlayer(1, "Alpha", persistentId: "FP_A");
        Player b = MakePlayer(2, "Bravo", persistentId: "FP_B");
        ps.AddPlayer(a);
        ps.AddPlayer(b);

        string report = ps.GameReport(true, new[] { a, b }, now: 315f, teamplay: false);

        // Verify all V9 header lines in exact Xonotic V9 format.
        Assert.StartsWith("V 9\n", report);
        Assert.Contains("\nR v0.9.0-test\n", report);
        Assert.Contains("\nG duel\n", report); // DM + maxplayers==2 + <=2 players => duel hack!
        Assert.Contains("\nO VortexArena\n", report);
        Assert.Contains("\nM aerowalk\n", report);
        Assert.Contains("\nI 42.1700000000.123456\n", report);
        Assert.Contains("\nS Vortex Duel Arena\n", report);
        Assert.Contains("\nC 3\n", report);
        Assert.Contains("\nU 26001\n", report);
        Assert.Contains("\nD 300\n", report); // 315 - 15 = 300
        Assert.Contains("\nRP 7\n", report);
        Assert.Contains("\nL summer-cup\n", report);

        // Custom URI sets BOTH PlayerStats and PlayerStatsCustom, and >2 players disables duel hack.
        Cvars.Set("g_playerstats_gamereport_uri", "https://stats.local/submit");
        Cvars.Set("g_playerstats_gamereport_ladder", "");
        var psCustom = new PlayerStats
        {
            GametypeProvider = () => "dm",
            MaxPlayersProvider = () => 2,
            ActivePlayerCountProvider = () => 3,
            RoundsPlayedProvider = () => 0,
        };
        psCustom.Init();

        Assert.NotEqual(0, ServerFlags.Value & ServerFlags.PlayerStats);
        Assert.NotEqual(0, ServerFlags.Value & ServerFlags.PlayerStatsCustom);
        string customReport = psCustom.BuildReport(now: 60f);
        Assert.Contains("\nG dm\n", customReport);
        Assert.DoesNotContain("\nRP ", customReport);
        Assert.DoesNotContain("\nL ", customReport);
    }

    [Fact]
    public void LiveFeeds_KillsAchievementsAccuracyScoreboardTotalAndTeamQFeeds()
    {
        Cvars.Set("g_playerstats_gamereport_uri", "https://stats.local/submit");
        Player p1 = MakePlayer(1, "Ace", persistentId: "FP_ACE", team: Teams.Red);
        Player p2 = MakePlayer(2, "Target", persistentId: "FP_TGT", team: Teams.Blue);

        var ps = new PlayerStats
        {
            AccuracyProvider = p => ReferenceEquals(p, p1)
                ? new[] { ("acc-vortex-hit", 800f), ("acc-vortex-fired", 1600f), ("acc-vortex-frags", 5f) }
                : Array.Empty<(string, float)>(),
            ScoreColumnsProvider = p => ReferenceEquals(p, p1)
                ? new[] { ("score", 5), ("kills", 5), ("deaths", 0) }
                : new[] { ("score", -5), ("kills", 0), ("deaths", 6) },
            TeamScoreColumnsProvider = team => team == Teams.Red
                ? new[] { ("score", 10), ("caps", 2) }
                : new[] { ("score", 4), ("caps", 1) },
            RankProvider = p => ReferenceEquals(p, p1) ? 1 : 2,
            ScoreboardPosProvider = p => ReferenceEquals(p, p1) ? 1 : 2,
            WinnerPredicate = p => ReferenceEquals(p, p1),
        };
        ps.Init();
        ps.AddTeam(Teams.Red);
        ps.AddTeam(Teams.Blue);
        ps.AddPlayer(p1);
        ps.AddPlayer(p2);

        // 5 kills by p1 on p2: firstblood/firstvictim on kill 1, spree-3 on kill 3, spree-5 on kill 5.
        for (int k = 1; k <= 5; k++)
        {
            ps.RecordDeath(p1, p2, now: 10f * k, teamplay: true, attackerKillStreak: k, victimScoreAfterDeath: -k + 1);
            ps.RecordScoreDelta(p1, "score", 1);
        }

        // Self-kill must NOT add kills-1.
        ps.RecordDeath(p1, p1, now: 55f, teamplay: true, attackerKillStreak: 0, victimScoreAfterDeath: 4);

        // Accident death dropping victim to -5 triggers achievement-botlike.
        ps.RecordDeath(null, p2, now: 60f, teamplay: true, attackerKillStreak: 0, victimScoreAfterDeath: -5);

        string report = ps.GameReport(true, new[] { p1, p2 }, now: 90f, teamplay: true);

        Assert.Contains("e kills-2 5\n", report);
        Assert.DoesNotContain("e kills-1", report);
        Assert.Contains("e achievement-firstblood 1\n", report);
        Assert.Contains("e achievement-firstvictim 1\n", report);
        Assert.Contains("e achievement-kill-spree-3 1\n", report);
        Assert.Contains("e achievement-kill-spree-5 1\n", report);
        Assert.Contains("e achievement-botlike 1\n", report);
        Assert.Contains("e acc-vortex-hit 800\n", report);
        Assert.Contains("e acc-vortex-fired 1600\n", report);
        Assert.Contains("e acc-vortex-frags 5\n", report);
        Assert.Contains("e total-score 5\n", report);
        Assert.Contains("e scoreboard-score 5\n", report);
        // Xonotic/XonStat V9 wire team numbers: Red (4) -> NUM_TEAM_1 (5), Blue (13) -> NUM_TEAM_2 (14).
        Assert.Contains("Q team#5\n", report);
        Assert.Contains("e scoreboard-caps 2\n", report);
        Assert.Contains("Q team#14\n", report);
        Assert.Contains("t 5\n", report);
        Assert.Contains("t 14\n", report);
    }

    [Fact]
    public async Task AsyncReportUploader_DelaysMapVote_FailsOverAcrossMultipleUris_AndClearsOnCompletion()
    {
        Cvars.Set("g_playerstats_gamereport_uri", "https://primary.invalid/submit https://backup.invalid/submit");
        Cvars.Set("hostname", "Vortex Test Server");
        var attemptedUris = new List<string>();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var ps = new PlayerStats
        {
            GametypeProvider = () => "dm",
            MapNameProvider = () => "xoylent",
            MatchIdProvider = () => "1.1700000000.000001",
            ReportUploader = async (uri, body) =>
            {
                attemptedUris.Add(uri);
                Assert.StartsWith("V 9\n", body);
                if (uri.Contains("primary"))
                    return false; // trigger failover to backup URI
                return await gate.Task;
            },
        };
        ps.Init();

        Player p1 = MakePlayer(1, "Uploader1", persistentId: "FP_UP1");
        Player p2 = MakePlayer(2, "Uploader2", persistentId: "FP_UP2");
        ps.AddPlayer(p1);
        ps.AddPlayer(p2);

        string report = ps.GameReport(true, new[] { p1, p2 }, now: 100f, teamplay: false);
        Assert.StartsWith("V 9\n", report);
        Assert.True(ps.DelayMapVote);
        Assert.NotNull(ps.PendingUpload);

        // Complete the second URI upload; DelayMapVote must clear automatically.
        gate.SetResult(true);
        await ps.PendingUpload!;

        Assert.False(ps.DelayMapVote);
        Assert.Equal(new[] { "https://primary.invalid/submit", "https://backup.invalid/submit" }, attemptedUris);
    }

    [Fact]
    public void RemoteUploadGating_SkipsBotOnly_SoloHuman_TooShort_Aborted_PrivateOfficial_UnsignedOfficial_AndCampaign()
    {
        Cvars.Set("hostname", "Vortex Smoke Server");
        Cvars.Set("g_campaign", "0");

        int uploadCalls = 0;
        var logs = new List<string>();

        PlayerStats MakeStats(string uri, bool isPublic = true, bool hasSigner = true, string gametype = "dm")
        {
            Cvars.Set("g_playerstats_gamereport_uri", uri);
            Cvars.Set("sv_public", isPublic ? "1" : "0");
            var ps = new PlayerStats
            {
                GametypeProvider = () => gametype,
                MapNameProvider = () => "xoylent",
                MatchIdProvider = () => "1.1700000000.123456",
                GameStartTimeProvider = () => 0f,
                HasCryptoSignerProvider = () => hasSigner,
                LogSink = logs.Add,
                ReportUploader = (_, _) =>
                {
                    uploadCalls++;
                    return Task.FromResult(true);
                },
            };
            ps.Init();
            return ps;
        }

        // 1) Bot-only match (0 humans, 4 bots) -> skipped.
        var botOnly = MakeStats(PlayerStats.DefaultGameReportUri);
        var bots = Enumerable.Range(1, 4).Select(i => MakePlayer(i, $"Bot{i}", isBot: true)).ToArray();
        foreach (Player b in bots) botOnly.AddPlayer(b);
        botOnly.GameReport(finished: true, bots, now: 120f, teamplay: false);
        Assert.Equal(0, uploadCalls);
        Assert.Null(botOnly.PendingUpload);
        Assert.False(botOnly.DelayMapVote);
        Assert.Contains("0 human player(s)", botOnly.LastSkipReason);

        // 2) Solo human + bots in DM (< 2 humans) -> skipped.
        var soloVsBots = MakeStats(PlayerStats.DefaultGameReportUri);
        Player human1 = MakePlayer(1, "SoloHuman", persistentId: "FP_SOLO");
        Player bot1 = MakePlayer(2, "BotOne", isBot: true);
        soloVsBots.AddPlayer(human1);
        soloVsBots.AddPlayer(bot1);
        soloVsBots.GameReport(finished: true, new[] { human1, bot1 }, now: 120f, teamplay: false);
        Assert.Equal(0, uploadCalls);
        Assert.False(soloVsBots.DelayMapVote);
        Assert.Contains("1 human player(s)", soloVsBots.LastSkipReason);

        // 3) 1 active human + 1 pure human spectator who never spawned -> skipped.
        var onePlusSpec = MakeStats(PlayerStats.DefaultGameReportUri);
        Player activeH = MakePlayer(1, "Active", persistentId: "FP_ACT");
        Player specH = MakePlayer(2, "Spectator", persistentId: "FP_SPEC");
        specH.IsObserver = true;
        onePlusSpec.AddPlayer(activeH);
        onePlusSpec.AddPlayer(specH);
        onePlusSpec.GameReport(finished: true, new[] { activeH, specH }, now: 120f, teamplay: false);
        Assert.Equal(0, uploadCalls);
        Assert.Contains("1 human player(s)", onePlusSpec.LastSkipReason);

        // 4) 2 humans, 6-second match (below 15s minimum) -> skipped.
        var tooShort = MakeStats(PlayerStats.DefaultGameReportUri);
        Player h1 = MakePlayer(1, "Human1", persistentId: "FP_H1");
        Player h2 = MakePlayer(2, "Human2", persistentId: "FP_H2");
        tooShort.AddPlayer(h1);
        tooShort.AddPlayer(h2);
        tooShort.GameReport(finished: true, new[] { h1, h2 }, now: 6f, teamplay: false);
        Assert.Equal(0, uploadCalls);
        Assert.False(tooShort.DelayMapVote);
        Assert.Contains("below minimum", tooShort.LastSkipReason);

        // 5) 2 humans, 120s match, aborted/unfinished (finished: false) -> skipped.
        var aborted = MakeStats(PlayerStats.DefaultGameReportUri);
        aborted.AddPlayer(h1);
        aborted.AddPlayer(h2);
        aborted.GameReport(finished: false, new[] { h1, h2 }, now: 120f, teamplay: false);
        Assert.Equal(0, uploadCalls);
        Assert.False(aborted.DelayMapVote);
        Assert.Contains("did not finish", aborted.LastSkipReason);

        // 6) 2 humans, finished 120s match, private listen server (sv_public 0) on official XonStat -> skipped.
        var privateOfficial = MakeStats(PlayerStats.DefaultGameReportUri, isPublic: false, hasSigner: true);
        privateOfficial.AddPlayer(h1);
        privateOfficial.AddPlayer(h2);
        privateOfficial.GameReport(finished: true, new[] { h1, h2 }, now: 120f, teamplay: false);
        Assert.Equal(0, uploadCalls);
        Assert.False(privateOfficial.DelayMapVote);
        Assert.Contains("sv_public <= 0", privateOfficial.LastSkipReason);

        // 7) 2 humans, finished 120s match, public server, NO crypto signer on official XonStat -> skipped.
        var unsignedOfficial = MakeStats(PlayerStats.DefaultGameReportUri, isPublic: true, hasSigner: false);
        unsignedOfficial.AddPlayer(h1);
        unsignedOfficial.AddPlayer(h2);
        unsignedOfficial.GameReport(finished: true, new[] { h1, h2 }, now: 120f, teamplay: false);
        Assert.Equal(0, uploadCalls);
        Assert.False(unsignedOfficial.DelayMapVote);
        Assert.Contains("no server d0_blind_id signer", unsignedOfficial.LastSkipReason);

        // 8) Campaign mode disables PlayerStats entirely on Init (QC server/world.qc:931).
        Cvars.Set("g_campaign", "1");
        var campaign = MakeStats(PlayerStats.DefaultGameReportUri, isPublic: true, hasSigner: true);
        Assert.False(campaign.Enabled);
        Assert.Equal(0, ServerFlags.Value & (ServerFlags.PlayerStats | ServerFlags.PlayerStatsCustom));
        Cvars.Set("g_campaign", "0");

        Assert.NotEmpty(logs);
    }

    [Fact]
    public async Task RemoteUploadGating_AllowsValidMultiHumanMatch_CtsSolo_AndLocalConsoleDump()
    {
        Cvars.Set("hostname", "Vortex Public Arena");
        Cvars.Set("g_campaign", "0");

        // 1) Valid 2-human finished match on public + signed official XonStat -> uploads!
        Cvars.Set("g_playerstats_gamereport_uri", PlayerStats.DefaultGameReportUri);
        Cvars.Set("sv_public", "1");
        string? uploadedBody = null;
        var validPs = new PlayerStats
        {
            GametypeProvider = () => "dm",
            MapNameProvider = () => "xoylent",
            MatchIdProvider = () => "1.1700000000.654321",
            HasCryptoSignerProvider = () => true,
            ReportUploader = (_, body) =>
            {
                uploadedBody = body;
                return Task.FromResult(true);
            },
        };
        validPs.Init();
        Player a = MakePlayer(1, "Alpha", persistentId: "FP_A");
        Player b = MakePlayer(2, "Bravo", persistentId: "FP_B");
        validPs.AddPlayer(a);
        validPs.AddPlayer(b);
        validPs.GameReport(finished: true, new[] { a, b }, now: 180f, teamplay: false);
        Assert.NotNull(validPs.PendingUpload);
        await validPs.PendingUpload!;
        Assert.NotNull(uploadedBody);
        Assert.Equal("", validPs.LastSkipReason);

        // 2) CTS allows 1 human player (even on short 5s map).
        Cvars.Set("g_playerstats_gamereport_uri", "https://custom.xonstat.invalid/stats/submit");
        bool ctsUploaded = false;
        var ctsPs = new PlayerStats
        {
            GametypeProvider = () => "cts",
            MapNameProvider = () => "runningmanctf",
            MatchIdProvider = () => "2.1700000000.000002",
            ReportUploader = (_, _) => { ctsUploaded = true; return Task.FromResult(true); },
        };
        ctsPs.Init();
        ctsPs.AddPlayer(a);
        ctsPs.GameReport(finished: true, new[] { a }, now: 5f, teamplay: false);
        Assert.NotNull(ctsPs.PendingUpload);
        await ctsPs.PendingUpload!;
        Assert.True(ctsUploaded);

        // 3) Local console "-" target bypasses remote HTTP gates (still dumps local bot smoke tests for debugging).
        Cvars.Set("g_playerstats_gamereport_uri", "-");
        Cvars.Set("sv_public", "0");
        bool consoleDumped = false;
        var localPs = new PlayerStats
        {
            GametypeProvider = () => "dm",
            MapNameProvider = () => "xoylent",
            ReportUploader = (uri, _) => { consoleDumped = uri == "-"; return Task.FromResult(true); },
        };
        localPs.Init();
        Player bot = MakePlayer(1, "BotOnly", isBot: true);
        localPs.AddPlayer(bot);
        localPs.GameReport(finished: false, new[] { bot }, now: 6f, teamplay: false);
        Assert.NotNull(localPs.PendingUpload);
        await localPs.PendingUpload!;
        Assert.True(consoleDumped);
    }

    [Fact]
    public void V9Format_SanitizesNewlines_GuardsNonFiniteFloats_DefaultsModnameAndPort_AndMapsAllTeams()
    {
        Cvars.Set("g_playerstats_gamereport_uri", "https://stats.local/submit");
        Cvars.Set("skill", "5");
        Cvars.Set("modname", "");
        Cvars.Set("hostname", "Line1\r\nP FORGED_PLAYER");
        Cvars.Set("port", "0");
        Cvars.Set("g_playerstats_gamereport_ladder", "cup\nL forged");

        var ps = new PlayerStats
        {
            WatermarkProvider = () => "v1.0\nR forged",
            GametypeProvider = () => "ctf",
            MapNameProvider = () => "xoylent",
            MatchIdProvider = () => "1.1700000000.999999",
        };
        ps.Init();

        // All four canonical Vortex teams map to Xonotic/XonStat NUM_TEAM_* wire numbers.
        Assert.Equal(5, PlayerStats.ToWireTeamNumber(Teams.Red));
        Assert.Equal(14, PlayerStats.ToWireTeamNumber(Teams.Blue));
        Assert.Equal(13, PlayerStats.ToWireTeamNumber(Teams.Yellow));
        Assert.Equal(10, PlayerStats.ToWireTeamNumber(Teams.Pink));

        ps.AddTeam(Teams.Red);
        ps.AddTeam(Teams.Blue);
        ps.AddTeam(Teams.Yellow);
        ps.AddTeam(Teams.Pink);

        Player bot = MakePlayer(1, "^1Red^7Bot\nInjected", isBot: true, team: Teams.Red);
        Player human = MakePlayer(2, "Clean\r\nName", persistentId: "FP_CLEAN", team: Teams.Blue);
        ps.AddPlayer(bot);
        ps.AddPlayer(human);

        // Non-finite floats must be suppressed.
        ps.AddEvent("bad-nan");
        ps.AddEvent("bad-inf");
        ps.EventPlayer(human, "bad-nan", float.NaN);
        ps.EventPlayer(human, "bad-inf", float.PositiveInfinity);

        string report = ps.GameReport(true, new[] { bot, human }, now: 120f, teamplay: true);

        Assert.DoesNotContain("\r", report);
        Assert.EndsWith("\n\n", report);
        Assert.Contains("\nO Xonotic\n", report);       // empty modname falls back to Xonotic
        Assert.Contains("\nU 26000\n", report);          // unset/0 port falls back to 26000
        Assert.DoesNotContain("\nP FORGED_PLAYER\n", report);
        Assert.DoesNotContain("\nR forged\n", report);
        Assert.DoesNotContain("\nL forged\n", report);
        Assert.DoesNotContain("\nInjected\n", report);
        Assert.DoesNotContain("bad-nan", report);
        Assert.DoesNotContain("bad-inf", report);
        Assert.Contains("P bot#5#RedBot Injected\n", report); // decolorized + sanitized bot stats ID
        Assert.Contains("Q team#5\n", report);
        Assert.Contains("Q team#14\n", report);
        Assert.Contains("Q team#13\n", report);
        Assert.Contains("Q team#10\n", report);
    }

    [Fact]
    public void GameWorld_WiresPlayerStatsHooks_MirrorsServerFlags_AndDetachesCleanlyOnShutdown()
    {
        // Private / unsigned official XonStat must NOT falsely advertise SERVERFLAG_PLAYERSTATS
        // and must NOT touch the network when Shutdown() runs on an aborted 0-player match.
        var privateWorld = new GameWorld(new CollisionWorld());
        privateWorld.Boot("dm", installAmbient: true, applyStartupOverrides: cvars =>
        {
            cvars.Set("g_playerstats_gamereport_uri", PlayerStats.DefaultGameReportUri);
            cvars.Set("sv_public", "0");
        });

        Assert.True(privateWorld.PlayerStats.Enabled);
        Assert.Equal(0, ServerFlags.Value & ServerFlags.PlayerStats);
        Assert.Equal(
            ServerFlags.Value.ToString(CultureInfo.InvariantCulture),
            privateWorld.Services.Cvars.GetString("serverflags"));
        privateWorld.Shutdown();
        Assert.Null(privateWorld.PlayerStats.PendingUpload);

        // Custom URI sets BOTH SERVERFLAG_PLAYERSTATS and SERVERFLAG_PLAYERSTATS_CUSTOM and mirrors to cvar.
        var customWorld = new GameWorld(new CollisionWorld());
        customWorld.Boot("dm", installAmbient: true, applyStartupOverrides: cvars =>
            cvars.Set("g_playerstats_gamereport_uri", "https://custom.xonstat.invalid/stats/submit"));

        Assert.True(customWorld.PlayerStats.Enabled);
        Assert.NotEqual(0, ServerFlags.Value & ServerFlags.PlayerStats);
        Assert.NotEqual(0, ServerFlags.Value & ServerFlags.PlayerStatsCustom);
        Assert.Equal(
            ServerFlags.Value.ToString(CultureInfo.InvariantCulture),
            customWorld.Services.Cvars.GetString("serverflags"));
        customWorld.Shutdown();
        Assert.Null(customWorld.PlayerStats.PendingUpload);
    }
}
