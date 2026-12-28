using System.Globalization;
using System.Text;
using VortexArena.Common;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Gameplay;

namespace VortexArena.Server;

/// <summary>
/// The server player-stats game report — complete Godot-free parity with Xonotic's
/// <c>common/playerstats.qc</c> GameReport V9 pipeline (Init / AddPlayer / AddTeam / AddEvent /
/// Event accumulator / FinalizePlayer / GameReport / V9 serializer / consent gates / async upload).
/// </summary>
public sealed class PlayerStats
{
    /// <summary>Official XonStat game-report submission endpoint (used to distinguish SERVERFLAG_PLAYERSTATS_CUSTOM).</summary>
    public const string DefaultGameReportUri = "https://stats.xonotic.org/stats/submit";

    /// <summary>Canonical host name of the official XonStat service.</summary>
    public const string OfficialXonStatHost = "stats.xonotic.org";

    /// <summary>Default Xonotic/Vortex server UDP port emitted on the V9 <c>U</c> line when <c>port</c> cvar is unset.</summary>
    public const int DefaultServerPort = 26000;

    /// <summary>Default minimum match duration (seconds) required before dispatching a remote HTTP(S) stats upload.</summary>
    public const float DefaultMinMatchDurationSeconds = 15f;

    /// <summary>Minimum duration (seconds) for CTS speedrun maps (short maps can complete in a few seconds).</summary>
    public const float DefaultCtsMinMatchDurationSeconds = 1f;

    /// <summary>Default minimum human participants required for remote HTTP(S) upload (matches xonstat-go MinimumRequiredPlayers = 2; CTS allows 1).</summary>
    public const int DefaultMinHumanPlayers = 2;

    // ---- canonical event-id strings (QC PLAYERSTATS_* constants) ----
    public const string Alivetime = "alivetime";
    public const string AvgLatency = "avglatency";
    public const string Wins = "wins";
    public const string Matches = "matches";
    public const string Joins = "joins";
    public const string ScoreboardValid = "scoreboardvalid";
    public const string ScoreboardPos = "scoreboardpos";
    public const string Rank = "rank";
    public const string TotalPrefix = "total-";           // total-<scorelabel>
    public const string ScoreboardPrefix = "scoreboard-"; // scoreboard-<scorelabel>

    private static readonly int[] KillSpreeMilestones = { 3, 5, 10, 15, 20, 25, 30 };

    private readonly Dictionary<string, float> _events = new(StringComparer.Ordinal);   // "<prefix>:<eventid>" -> value
    private readonly Dictionary<string, string> _meta = new(StringComparer.Ordinal);    // "<id>:_playerid" etc.
    private readonly List<string> _players = new();     // ordered player stats ids
    private readonly HashSet<string> _playerSet = new(StringComparer.Ordinal);
    private readonly List<int> _teams = new();          // ordered team numbers
    private readonly List<string> _eventIds = new();    // ordered registered event ids
    private readonly HashSet<string> _eventSet = new(StringComparer.Ordinal);

    private readonly Dictionary<Player, string> _statsId = new();
    private readonly Dictionary<Player, float> _alivetimeStart = new();

    private bool _firstBloodAwarded;
    private string _configuredUri = "";
    private bool _lastTeamplay;
    private int _lastActivePlayers;

    /// <summary>QC <c>PS_GR_OUT_DB &gt;= 0</c>: whether the report DB is live (g_playerstats_gamereport_uri set).</summary>
    public bool Enabled { get; private set; }

    /// <summary>QC <c>PlayerStats_GameReport_DelayMapVote</c>: blocks the map vote until the report is built/uploaded.</summary>
    public bool DelayMapVote { get; private set; }

    /// <summary>In-flight async report upload task when <see cref="ReportUploader"/> is configured, else null.</summary>
    public Task? PendingUpload { get; private set; }

    /// <summary>The most recently built V9 report payload (empty when disabled or discarded during warmup).</summary>
    public string LastReport { get; private set; } = "";

    /// <summary>Human-readable reason why the most recent <see cref="GameReport"/> skipped remote HTTP upload (empty when uploaded or not applicable).</summary>
    public string LastSkipReason { get; private set; } = "";

    /// <summary>True once a match is in warmup (suppresses accumulation + discards the report). Host-wired.</summary>
    public Func<bool> IsWarmup { get; set; } = static () => false;

    /// <summary>True when running singleplayer campaign mode (QC <c>world.qc:931</c>: disables PlayerStats). Defaults to <c>g_campaign</c>.</summary>
    public Func<bool>? IsCampaignProvider { get; set; }

    /// <summary>True when the server is public (<c>sv_public &gt; 0</c>). Gates official XonStat <see cref="ServerFlags.PlayerStats"/> and uploads (QC <c>common/playerstats.qc:271,303</c>).</summary>
    public Func<bool>? IsPublicServerProvider { get; set; }

    /// <summary>True when a <c>d0_blind_id</c> server signer is available for official XonStat (QC <c>checkextension("DP_CRYPTO")</c> in <c>common/playerstats.qc:303</c>).</summary>
    public Func<bool>? HasCryptoSignerProvider { get; set; }

    /// <summary>Minimum distinct human players who participated required for remote HTTP(S) upload (non-CTS). Default: 2.</summary>
    public int MinHumanPlayers { get; set; } = DefaultMinHumanPlayers;

    /// <summary>Minimum match duration (seconds) required for remote HTTP(S) upload (non-CTS). Default: 15s.</summary>
    public float MinMatchDurationSeconds { get; set; } = DefaultMinMatchDurationSeconds;

    /// <summary>Optional log sink for gating/diagnostic notices (defaults to <see cref="Log.Info"/>).</summary>
    public Action<string>? LogSink { get; set; }

    // ---- consent providers (QC replicated cl_allow_uid* cvars) ----

    /// <summary>
    /// QC <c>cvar_cl_allow_uidtracking</c>: persistent ID (<see cref="Player.PersistentId"/>) is only used
    /// when this returns <c>1</c>; otherwise falls back to per-match <c>player#&lt;id&gt;</c>.
    /// </summary>
    public Func<Player, int> AllowUidTrackingProvider { get; set; } = static _ => 1;

    /// <summary>
    /// QC <c>cvar_cl_allow_uid2name</c>: player netname (<c>n</c> line) is only written when this returns
    /// <c>1</c> (or for bots).
    /// </summary>
    public Func<Player, int> AllowUid2NameProvider { get; set; } = static _ => 1;

    /// <summary>
    /// QC <c>cvar_cl_allow_uidranking</c>: value for the per-player <c>r &lt;0|1&gt;</c> ranked line (real clients).
    /// </summary>
    public Func<Player, int> AllowUidRankingProvider { get; set; } = static _ => 1;

    // ---- match metadata providers (V9 headers) ----

    /// <summary>Watermark for the V9 <c>R</c> line (defaults to g_xonoticversion / g_vortexversion / BuildInfo.Version).</summary>
    public Func<string>? WatermarkProvider { get; set; }

    /// <summary>Active gametype netname (e.g. "dm", "ctf") for the V9 <c>G</c> line (subject to duel hack).</summary>
    public Func<string>? GametypeProvider { get; set; }

    /// <summary>Active map name for the V9 <c>M</c> line (falls back to <c>mapname</c> cvar).</summary>
    public Func<string>? MapNameProvider { get; set; }

    /// <summary>Match correlation ID for the V9 <c>I</c> line (QC <c>matchid</c>).</summary>
    public Func<string>? MatchIdProvider { get; set; }

    /// <summary>Count of non-default gameplay cvars for the V9 <c>C</c> line (<c>cvar_purechanges_count</c>).</summary>
    public Func<int>? PurechangesCountProvider { get; set; }

    /// <summary>Server listen port for the V9 <c>U</c> line (falls back to <c>port</c> cvar).</summary>
    public Func<int>? PortProvider { get; set; }

    /// <summary>Match start time (<c>game_starttime</c>) subtracted from <c>now</c> for the V9 <c>D</c> line.</summary>
    public Func<float> GameStartTimeProvider { get; set; } = static () => 0f;

    /// <summary>Rounds played in round-based modes for the optional V9 <c>RP</c> line (emitted when &gt; 0).</summary>
    public Func<int>? RoundsPlayedProvider { get; set; }

    /// <summary>Optional ladder tag for the V9 <c>L</c> line (falls back to <c>g_playerstats_gamereport_ladder</c>).</summary>
    public Func<string>? LadderProvider { get; set; }

    /// <summary>Configured max-players cap for the Xonotic duel hack (DM + maxplayers==2 + &lt;=2 players -&gt; "duel").</summary>
    public Func<int>? MaxPlayersProvider { get; set; }

    /// <summary>Active non-observer player count for the duel hack (falls back to tracked player count).</summary>
    public Func<int>? ActivePlayerCountProvider { get; set; }

    // ---- per-player / per-team feed providers ----

    /// <summary>Per-player ping (ms) provider for the latency stat (host-wired; default 0).</summary>
    public Func<Player, float> PingProvider { get; set; } = static _ => 0f;

    /// <summary>
    /// Per-player accuracy provider (QC <c>PlayerStats_GameReport_Accuracy</c>): yields (eventId, value) pairs
    /// like <c>("acc-vortex-hit", 12)</c>. Host-wired to the accuracy subsystem; default yields nothing.
    /// </summary>
    public Func<Player, IEnumerable<(string eventId, float value)>>? AccuracyProvider { get; set; }

    /// <summary>
    /// Per-player anticheat reporter (QC <c>anticheat_report_to_playerstats</c>): invokes the callback with
    /// each (eventId, value). Host-wired to <see cref="AntiCheat.ReportToPlayerStats"/>; default no-op.
    /// </summary>
    public Action<Player, Action<string, double>>? AnticheatReporter { get; set; }

    /// <summary>
    /// QC the damage-weighted handicap averages for the report (common/playerstats.qc:264-265): yields the
    /// already-divided <c>handicapgiven</c> / <c>handicaptaken</c> values.
    /// </summary>
    public Func<Player, (float given, float taken)>? HandicapReportProvider { get; set; }

    /// <summary>The per-player scoreboard rank/position + score columns at finalize. Host-wired to <see cref="Scores"/>.</summary>
    public Func<Player, int>? ScoreboardPosProvider { get; set; }
    public Func<Player, int>? RankProvider { get; set; }
    public Func<Player, IEnumerable<(string label, int value)>>? ScoreColumnsProvider { get; set; }

    /// <summary>Per-team score columns at finalize for <c>Q team#N</c> lines (QC <c>PlayerScore_TeamStats</c>).</summary>
    public Func<int, IEnumerable<(string label, int value)>>? TeamScoreColumnsProvider { get; set; }

    /// <summary>Whether the player won the match (host-wired via <see cref="WinnerPredicate"/>; default false).</summary>
    public Func<Player, bool> WinnerPredicate { get; set; } = static _ => false;

    /// <summary>
    /// Optional async HTTP report uploader: <c>(uri, v9ReportBody) =&gt; Task&lt;bool&gt;</c> (returns true when
    /// accepted). Supports space-separated failover URIs like QC <c>url_multi_fopen</c>. While uploading,
    /// <see cref="DelayMapVote"/> remains true and is cleared automatically on completion or failure.
    /// </summary>
    public Func<string, string, Task<bool>>? ReportUploader { get; set; }

    private static float Skill => Cvars.FloatOr("skill", 5f);

    // =============================================================================================
    // lifecycle (QC PlayerStats_GameReport_Init / _Reset_All)
    // =============================================================================================

    /// <summary>
    /// QC <c>PlayerStats_GameReport_Init</c>: enable the report DB when <c>g_playerstats_gamereport_uri</c> is
    /// set, update <see cref="ServerFlags"/> bits, clear the tallies, arm <see cref="DelayMapVote"/>, and
    /// pre-register the global event keys.
    /// </summary>
    public void Init()
    {
        _events.Clear(); _meta.Clear();
        _players.Clear(); _playerSet.Clear();
        _teams.Clear();
        _eventIds.Clear(); _eventSet.Clear();
        _statsId.Clear();
        _alivetimeStart.Clear();
        _firstBloodAwarded = false;
        _lastTeamplay = false;
        _lastActivePlayers = 0;
        LastReport = "";
        LastSkipReason = "";
        PendingUpload = null;

        bool isCampaign = IsCampaignProvider?.Invoke() ?? Cvars.Bool("g_campaign");
        _configuredUri = isCampaign ? "" : Cvars.String("g_playerstats_gamereport_uri").Trim();
        Enabled = !string.IsNullOrEmpty(_configuredUri);

        // QC common/playerstats.qc:298-308: maintain SERVERFLAG_PLAYERSTATS and SERVERFLAG_PLAYERSTATS_CUSTOM.
        // Official XonStat requires sv_public > 0 and crypto signing capability (DP_CRYPTO) so private/listen
        // servers and unsigned hosts never falsely advertise stats recording.
        int sf = ServerFlags.Value & ~(ServerFlags.PlayerStats | ServerFlags.PlayerStatsCustom);
        if (Enabled)
        {
            if (!IsOfficialXonStatUriList(_configuredUri))
            {
                sf |= ServerFlags.PlayerStats | ServerFlags.PlayerStatsCustom;
            }
            else if (IsPublicServer() && HasCryptoSigner())
            {
                sf |= ServerFlags.PlayerStats;
            }
        }
        ServerFlags.Value = sf;

        if (!Enabled)
        {
            DelayMapVote = false;
            return;
        }

        DelayMapVote = true;
        AddEvent(Alivetime); AddEvent(AvgLatency); AddEvent(Wins); AddEvent(Matches); AddEvent(Joins);
        AddEvent(ScoreboardValid); AddEvent(ScoreboardPos); AddEvent(Rank);
        AddEvent("handicapgiven"); AddEvent("handicaptaken");
        // per-weapon accuracy events
        foreach (Weapon w in Weapons.All)
        {
            AddEvent($"acc-{w.NetName}-real");
            AddEvent($"acc-{w.NetName}-hit");
            AddEvent($"acc-{w.NetName}-fired");
            AddEvent($"acc-{w.NetName}-cnt-hit");
            AddEvent($"acc-{w.NetName}-cnt-fired");
            AddEvent($"acc-{w.NetName}-frags");
        }
        // achievements
        foreach (string a in new[] { "kill-spree-3", "kill-spree-5", "kill-spree-10", "kill-spree-15",
                     "kill-spree-20", "kill-spree-25", "kill-spree-30", "botlike", "firstblood", "firstvictim" })
            AddEvent("achievement-" + a);

        AntiCheat.RegisterPlayerStats(AddEvent);
    }

    /// <summary>QC <c>PlayerStats_GameReport_Reset_All</c>: close + re-init the DB (on match restart).</summary>
    public void ResetAll(IEnumerable<Player>? clients = null, IEnumerable<int>? teams = null)
    {
        Init();
        if (!Enabled) return;
        if (teams is not null) foreach (int t in teams) AddTeam(t);
        if (clients is not null)
        {
            foreach (Player p in clients)
            {
                _statsId.Remove(p);
                AddEvent($"kills-{p.PlayerId}");
                AddPlayer(p);
            }
        }
    }

    // =============================================================================================
    // registration (QC AddEvent / AddPlayer / AddTeam)
    // =============================================================================================

    /// <summary>QC <c>PlayerStats_GameReport_AddEvent</c>: register a global event key (deduped, ordered).</summary>
    public void AddEvent(string eventId)
    {
        if (!Enabled || string.IsNullOrEmpty(eventId)) return;
        if (_eventSet.Add(eventId))
            _eventIds.Add(eventId);
    }

    /// <summary>
    /// QC <c>PlayerStats_GameReport_AddPlayer</c>: assign + register the player's stats id (persistent ID
    /// ONLY when <c>cl_allow_uidtracking == 1</c>; bots use <c>bot#&lt;skill&gt;#&lt;name&gt;</c>; empty or
    /// colliding IDs fall back to <c>player#&lt;id&gt;</c> / <c>bot#&lt;id&gt;</c>). Idempotent.
    /// </summary>
    public void AddPlayer(Player p)
    {
        if (!Enabled || _statsId.ContainsKey(p)) return;
        string s = ComputeStatsId(p);

        _statsId[p] = s;
        if (_playerSet.Add(s))
            _players.Add(s);
    }

    /// <summary>
    /// QC <c>REPLICATE_APPLYCHANGE("cl_allow_uidtracking", ...)</c>: re-evaluates a connected player's
    /// stats ID when their consent cvar changes mid-match.
    /// </summary>
    public void UpdatePlayerConsent(Player p)
    {
        if (!Enabled || p.IsBot || !_statsId.TryGetValue(p, out string? oldId))
            return;

        string desired = AllowUidTrackingProvider(p) == 1 && !string.IsNullOrEmpty(p.PersistentId)
            ? p.PersistentId
            : $"player#{p.PlayerId}";

        if (string.Equals(oldId, desired, StringComparison.Ordinal))
            return;

        // Avoid colliding with another distinct player's ID.
        if (_playerSet.Contains(desired))
            desired = $"player#{p.PlayerId}";
        if (string.Equals(oldId, desired, StringComparison.Ordinal))
            return;

        _statsId[p] = desired;
        if (_playerSet.Add(desired))
            _players.Add(desired);
    }

    private string ComputeStatsId(Player p)
    {
        string s;
        if (p.IsBot)
        {
            // QC common/playerstats.qc:89 uses e.cleanname (decolorized bot name, sanitized to a single line).
            string cleanName = SanitizeSingleLine(Log.StripColors(p.NetName ?? ""));
            s = $"bot#{Skill:0.######}#{cleanName}";
        }
        else if (AllowUidTrackingProvider(p) == 1 && !string.IsNullOrEmpty(p.PersistentId))
            s = SanitizeSingleLine(p.PersistentId);
        else
            s = "";

        if (s == "" || _playerSet.Contains(s))
            s = p.IsBot ? $"bot#{p.PlayerId}" : $"player#{p.PlayerId}";
        return s;
    }

    /// <summary>
    /// Converts Vortex Arena's 0-based Quake color team codes (<see cref="Teams.Red"/>=4,
    /// <see cref="Teams.Blue"/>=13, <see cref="Teams.Yellow"/>=12, <see cref="Teams.Pink"/>=9) to
    /// Xonotic SVQC / XonStat V9 1-based <c>NUM_TEAM_*</c> wire numbers (Red=5, Blue=14, Yellow=13, Pink=10).
    /// </summary>
    public static int ToWireTeamNumber(int team) => team switch
    {
        Teams.Red => 5,
        Teams.Blue => 14,
        Teams.Yellow => 13,
        Teams.Pink => 10,
        _ => team,
    };

    /// <summary>Returns true when <paramref name="uri"/> is an HTTP or HTTPS remote endpoint.</summary>
    public static bool IsRemoteHttpUri(string uri)
    {
        string trimmed = (uri ?? "").Trim();
        return trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns true when <paramref name="uri"/> targets the official XonStat service (<c>stats.xonotic.org</c>).</summary>
    public static bool IsOfficialXonStatUri(string uri)
    {
        string trimmed = (uri ?? "").Trim();
        if (string.Equals(trimmed, DefaultGameReportUri, StringComparison.OrdinalIgnoreCase))
            return true;
        return Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed)
            && string.Equals(parsed.Host, OfficialXonStatHost, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOfficialXonStatUriList(string uriList)
    {
        string[] uris = uriList.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return uris.Length > 0 && uris.All(IsOfficialXonStatUri);
    }

    private bool IsPublicServer() => IsPublicServerProvider?.Invoke() ?? (Cvars.Int("sv_public") > 0);

    private bool HasCryptoSigner() => HasCryptoSignerProvider?.Invoke() ?? true;

    private void EmitLog(string message)
    {
        if (LogSink is not null)
            LogSink(message);
        else
            Log.Info(message);
    }

    /// <summary>QC <c>PlayerStats_GameReport_AddTeam</c>: register a team number (deduped, ordered).</summary>
    public void AddTeam(int t)
    {
        if (!Enabled || t <= 0) return;
        if (!_teams.Contains(t))
            _teams.Add(t);
    }

    /// <summary>Returns the assigned stats ID for <paramref name="p"/> (or empty string if unregistered).</summary>
    public string StatsIdOf(Player p) => IdOf(p);

    private string IdOf(Player p) => _statsId.TryGetValue(p, out var s) ? s : "";

    // =============================================================================================
    // accumulation (QC PlayerStats_GameReport_Event & live match feeds)
    // =============================================================================================

    /// <summary>QC <c>PlayerStats_GameReport_Event(prefix, eventid, value)</c>: read-add-write; returns the new total.</summary>
    public float Event(string prefix, string eventId, float value)
    {
        if (!Enabled || string.IsNullOrEmpty(prefix)) return 0f;
        string key = prefix + ":" + eventId;
        float v = (_events.TryGetValue(key, out float cur) ? cur : 0f) + value;
        _events[key] = v;
        return v;
    }

    /// <summary>QC <c>PlayerStats_GameReport_Event_Player</c>.</summary>
    public float EventPlayer(Player p, string eventId, float value) => Event(IdOf(p), eventId, value);

    /// <summary>QC <c>PlayerStats_GameReport_Event_Team</c>.</summary>
    public float EventTeam(int team, string eventId, float value) => Event($"team#{team}", eventId, value);

    /// <summary>Read a player's accumulated event total (0 if absent).</summary>
    public float GetPlayer(Player p, string eventId)
        => _events.TryGetValue(IdOf(p) + ":" + eventId, out float v) ? v : 0f;

    /// <summary>Read a team's accumulated event total (0 if absent).</summary>
    public float GetTeam(int team, string eventId)
        => _events.TryGetValue($"team#{team}:{eventId}", out float v) ? v : 0f;

    /// <summary>
    /// QC <c>server/scores.qc:375</c>: record <c>total-&lt;label&gt; += delta</c> on every <c>PlayerScore_Add</c>
    /// outside warmup.
    /// </summary>
    public void RecordScoreDelta(Player p, string label, int delta)
    {
        if (!Enabled || delta == 0 || string.IsNullOrEmpty(label) || IsWarmup())
            return;
        string eventId = TotalPrefix + label;
        AddEvent(eventId);
        EventPlayer(p, eventId, delta);
    }

    /// <summary>
    /// Live per-death feed (QC <c>server/player.qc:456</c> &amp; <c>server/damage.qc:66,343-359,475</c>):
    /// flushes the victim's alivetime, tallies <c>kills-&lt;victim.PlayerId&gt;</c>, firstblood/firstvictim,
    /// kill-spree milestones (3/5/10/15/20/25/30), and the <c>achievement-botlike</c> accident medal.
    /// </summary>
    public void RecordDeath(
        Player? attacker,
        Player victim,
        float now,
        bool teamplay,
        int attackerKillStreak,
        int victimScoreAfterDeath)
    {
        if (!Enabled)
            return;

        // Always flush victim's alive time on death (fixes the last-life-only undercount!).
        FlushAlivetime(victim, now);

        if (IsWarmup())
            return;

        // Accident / trap death (no player attacker): check achievement-botlike at score -5.
        if (attacker is null)
        {
            if (victimScoreAfterDeath == -5)
                EventPlayer(victim, "achievement-botlike", 1);
            return;
        }

        // Self-kill or teamkill: no enemy murder credit.
        if (ReferenceEquals(attacker, victim))
            return;
        if (teamplay && Teams.SameTeam(attacker, victim))
            return;

        // Enemy murder: kills-<victim.PlayerId> += 1.
        string killKey = $"kills-{victim.PlayerId}";
        AddEvent(killKey);
        EventPlayer(attacker, killKey, 1);

        // First blood / first victim once per match outside warmup.
        if (!_firstBloodAwarded)
        {
            _firstBloodAwarded = true;
            EventPlayer(attacker, "achievement-firstblood", 1);
            EventPlayer(victim, "achievement-firstvictim", 1);
        }

        // Kill-spree milestones (3/5/10/15/20/25/30).
        if (Array.IndexOf(KillSpreeMilestones, attackerKillStreak) >= 0)
            EventPlayer(attacker, $"achievement-kill-spree-{attackerKillStreak}", 1);
    }

    /// <summary>QC the alivetime start stamp (PutPlayerInServer): begin counting this player's alive time.</summary>
    public void BeginAlivetime(Player p, float now)
    {
        if (!Enabled) return;
        // Defensive flush if a respawn occurs without an intervening death/observer flush.
        if (_alivetimeStart.TryGetValue(p, out float prev) && prev > 0f && now > prev)
            EventPlayer(p, Alivetime, now - prev);
        _alivetimeStart[p] = now > 0f ? now : float.Epsilon;
    }

    /// <summary>
    /// QC <c>PlayerFrame</c> alivetime AFK-gate (server/client.qc:2858): advances the start stamp forward
    /// by <paramref name="frameTime"/> whenever the player has been idle for at least 30 seconds.
    /// </summary>
    public void AdvanceAliveStart(Player p, float frameTime)
    {
        if (!Enabled) return;
        if (_alivetimeStart.TryGetValue(p, out float start) && start > 0f)
            _alivetimeStart[p] = start + frameTime;
    }

    /// <summary>QC the alivetime flush (on observe/death/finalize): add elapsed alive time + clear the stamp.</summary>
    public void FlushAlivetime(Player p, float now)
    {
        if (!Enabled) return;
        if (_alivetimeStart.TryGetValue(p, out float start) && start > 0f)
        {
            EventPlayer(p, Alivetime, Math.Max(0f, now - start));
            _alivetimeStart[p] = 0f;
        }
    }

    // =============================================================================================
    // finalize + report (QC FinalizePlayer / GameReport / V9 serializer / async upload)
    // =============================================================================================

    /// <summary>
    /// QC <c>PlayerStats_GameReport_FinalizePlayer</c>: flush alivetime, write player metadata
    /// (playerid, consent-gated netname, team, real-client ranked flag), joins event, handicap,
    /// accuracy + anticheat tallies, and average latency. Clears the player's stats id so they aren't
    /// double-finalized.
    /// </summary>
    public void FinalizePlayer(Player p, float now, bool teamplay)
    {
        if (!Enabled) return;
        string id = IdOf(p);
        if (string.IsNullOrEmpty(id)) return;

        FlushAlivetime(p, now);
        _meta[$"{id}:_playerid"] = p.PlayerId.ToString(CultureInfo.InvariantCulture);

        // Consent gate: cl_allow_uid2name == 1 (or bot) required to publish netname.
        if (p.IsBot || AllowUid2NameProvider(p) == 1)
            _meta[$"{id}:_netname"] = p.NetName;
        else
            _meta.Remove($"{id}:_netname");

        if (teamplay)
            _meta[$"{id}:_team"] = ToWireTeamNumber((int)p.Team).ToString(CultureInfo.InvariantCulture);

        // Real clients write the `r <0|1>` ranked line from cl_allow_uidranking.
        if (!p.IsBot)
            _meta[$"{id}:_ranked"] = AllowUidRankingProvider(p) != 0 ? "1" : "0";

        if (GetPlayer(p, Alivetime) > 0f)
            EventPlayer(p, Joins, 1);

        if (HandicapReportProvider is not null)
        {
            var (hGiven, hTaken) = HandicapReportProvider(p);
            EventPlayer(p, "handicapgiven", hGiven);
            EventPlayer(p, "handicaptaken", hTaken);
        }

        if (AccuracyProvider is not null)
        {
            foreach (var (eventId, value) in AccuracyProvider(p))
            {
                if (value == 0f || string.IsNullOrEmpty(eventId)) continue;
                AddEvent(eventId);
                EventPlayer(p, eventId, value);
            }
        }

        AnticheatReporter?.Invoke(p, (eventId, value) => EventPlayer(p, eventId, (float)value));

        float pingMs = PingProvider(p);
        if (pingMs > 0f)
        {
            float prev = EventPlayer(p, AvgLatency, 0);
            float updated = prev <= 0f ? pingMs : (prev + pingMs) / 2f;
            EventPlayer(p, AvgLatency, -prev + updated);
        }

        _statsId.Remove(p); // QC strfree(playerstats_id)
    }

    /// <summary>
    /// QC <c>PlayerStats_GameReport(finished)</c>: record each team's and client's rank/scoreboard
    /// columns, finalize players, discard if warmup, serialize the V9 payload, and dispatch async HTTP
    /// upload when <see cref="ReportUploader"/> is configured.
    /// </summary>
    public string GameReport(bool finished, IEnumerable<Player> clients, float now, bool teamplay)
    {
        if (!Enabled)
        {
            DelayMapVote = false;
            return "";
        }

        _lastTeamplay = teamplay;
        var clientList = clients as IList<Player> ?? clients.ToList();
        _lastActivePlayers = clientList.Count(c => !c.IsObserver);

        if (teamplay && TeamScoreColumnsProvider is not null)
        {
            foreach (int team in _teams)
            {
                foreach (var (label, value) in TeamScoreColumnsProvider(team))
                {
                    if (string.IsNullOrEmpty(label) || value == 0) continue;
                    string evId = ScoreboardPrefix + label;
                    AddEvent(evId);
                    EventTeam(team, evId, value);
                }
            }
        }

        // Capture active non-observer human stats IDs before FinalizePlayer clears _statsId.
        var activeHumanIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (Player p in clientList)
        {
            if (!p.IsBot && !p.IsObserver)
            {
                string sid = IdOf(p);
                if (!string.IsNullOrEmpty(sid))
                    activeHumanIds.Add(sid);
            }
        }

        foreach (Player p in clientList)
        {
            if (RankProvider is not null)
                EventPlayer(p, Rank, RankProvider(p));
            int pos = ScoreboardPosProvider?.Invoke(p) ?? 0;
            if (pos != 0)
            {
                EventPlayer(p, ScoreboardValid, 1);
                EventPlayer(p, ScoreboardPos, pos);
                if (ScoreColumnsProvider is not null)
                {
                    foreach (var (label, value) in ScoreColumnsProvider(p))
                    {
                        if (string.IsNullOrEmpty(label)) continue;
                        string evId = ScoreboardPrefix + label;
                        AddEvent(evId);
                        EventPlayer(p, evId, value);
                    }
                }
                if (finished)
                {
                    if (IsWinner(p)) EventPlayer(p, Wins, 1);
                    EventPlayer(p, Matches, 1);
                }
            }
            FinalizePlayer(p, now, teamplay);
        }

        // QC: warmup discards the report entirely.
        if (IsWarmup())
        {
            DelayMapVote = false;
            Enabled = false;
            LastReport = "";
            LastSkipReason = "match ended in warmup";
            return "";
        }

        string report = BuildReport(now, teamplayOverride: teamplay);
        LastReport = report;
        LastSkipReason = "";
        Enabled = false; // DB closed after building report (prevents double-report on Shutdown).

        if (ReportUploader is { } uploader && !string.IsNullOrEmpty(_configuredUri))
        {
            string[] allUris = _configuredUri.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var eligibleUris = new List<string>(allUris.Length);
            string? firstSkipReason = null;

            foreach (string uri in allUris)
            {
                if (!IsRemoteHttpUri(uri))
                {
                    // Local console "-" or filename targets always write for operator/dev debugging.
                    eligibleUris.Add(uri);
                    continue;
                }

                string? skipReason = EvaluateRemoteUploadGate(uri, finished, now, activeHumanIds);
                if (skipReason is null)
                {
                    eligibleUris.Add(uri);
                }
                else
                {
                    firstSkipReason ??= skipReason;
                }
            }

            if (eligibleUris.Count > 0)
            {
                DelayMapVote = true;
                PendingUpload = UploadWithFailoverAsync(eligibleUris, report, uploader);
            }
            else
            {
                DelayMapVote = false;
                LastSkipReason = firstSkipReason ?? "no eligible upload URIs";
                EmitLog($"[PlayerStats] Skipping remote stats upload: {LastSkipReason}.");
            }
        }
        else
        {
            DelayMapVote = false;
        }

        return report;
    }

    /// <summary>
    /// Evaluates whether a remote HTTP(S) stats submission should proceed or be skipped cleanly.
    /// Returns <c>null</c> when eligible, or a human-readable skip reason otherwise.
    /// </summary>
    private string? EvaluateRemoteUploadGate(string uri, bool finished, float now, HashSet<string> activeHumanIds)
    {
        if (IsCampaignProvider?.Invoke() ?? Cvars.Bool("g_campaign"))
            return "campaign match";

        if (IsOfficialXonStatUri(uri))
        {
            // QC common/playerstats.qc:271: never upload local/private (sv_public <= 0) matches to official XonStat.
            if (!IsPublicServer())
                return $"server is not public (sv_public <= 0) for official XonStat ({uri})";

            // Official XonStat enforces D0Verify (HTTP 400 without X-D0-Blind-ID-Detached-Signature).
            if (!HasCryptoSigner())
                return $"no server d0_blind_id signer configured for official XonStat ({uri})";
        }

        string gametype = ResolveGametype();
        bool isCts = string.Equals(gametype, "cts", StringComparison.OrdinalIgnoreCase);

        // xonstat-go rejects non-CTS unfinished matches with HTTP 422 (no `e matches 1` -> blank game).
        if (!finished && !(isCts && AnyHumanHasFastestLap()))
            return "match did not finish (aborted/shutdown)";

        // Minimum match duration prevents smoke tests / instant map changes from spamming stats endpoints.
        float rawDuration = now - GameStartTimeProvider();
        float duration = float.IsFinite(rawDuration) ? Math.Max(0f, rawDuration) : 0f;
        float minDuration = isCts
            ? Math.Min(MinMatchDurationSeconds, DefaultCtsMinMatchDurationSeconds)
            : MinMatchDurationSeconds;
        if (minDuration > 0f && duration < minDuration)
            return string.Format(
                CultureInfo.InvariantCulture,
                "match duration {0:0.0}s is below minimum {1:0.0}s",
                duration,
                minDuration);

        // xonstat-go requires >= 2 human participants (1 for CTS); bot-only / solo-vs-bots always HTTP 422.
        int requiredHumans = isCts ? 1 : Math.Max(1, MinHumanPlayers);
        int humanParticipants = CountHumanParticipants(activeHumanIds);
        if (humanParticipants < requiredHumans)
            return $"{humanParticipants} human player(s) participated (minimum {requiredHumans} required for {gametype})";

        // xonstat-go requires G, M, I, S metadata (missing any yields HTTP 422 invalid game metadata).
        string mapName = ResolveMapName();
        string matchId = SanitizeSingleLine(MatchIdProvider?.Invoke() ?? "");
        string hostname = SanitizeSingleLine(Cvars.String("hostname"));
        if (string.IsNullOrEmpty(gametype) || string.IsNullOrEmpty(mapName)
            || string.IsNullOrEmpty(matchId) || string.IsNullOrEmpty(hostname))
            return "missing required V9 metadata (G/M/I/S)";

        return null;
    }

    private int CountHumanParticipants(HashSet<string> activeHumanIds)
    {
        int count = 0;
        foreach (string pid in _players)
        {
            if (pid.StartsWith("bot#", StringComparison.Ordinal))
                continue;
            bool participated = activeHumanIds.Contains(pid)
                || GetEventById(pid, Joins) > 0f
                || GetEventById(pid, Alivetime) > 0f
                || GetEventById(pid, ScoreboardValid) > 0f;
            if (participated)
                count++;
        }
        return count;
    }

    private bool AnyHumanHasFastestLap()
    {
        foreach (string pid in _players)
        {
            if (pid.StartsWith("bot#", StringComparison.Ordinal))
                continue;
            if (GetEventById(pid, ScoreboardPrefix + "fastest") > 0f
                || GetEventById(pid, TotalPrefix + "fastest") > 0f)
                return true;
        }
        return false;
    }

    private float GetEventById(string prefix, string eventId)
        => _events.TryGetValue(prefix + ":" + eventId, out float v) && float.IsFinite(v) ? v : 0f;

    private async Task UploadWithFailoverAsync(IReadOnlyList<string> uris, string report, Func<string, string, Task<bool>> uploader)
    {
        try
        {
            foreach (string uri in uris)
            {
                try
                {
                    if (await uploader(uri, report).ConfigureAwait(false))
                        break;
                }
                catch
                {
                    // Try next failover URI if any.
                }
            }
        }
        finally
        {
            DelayMapVote = false;
        }
    }

    private bool IsWinner(Player p) => WinnerPredicate(p);

    /// <summary>
    /// Resolves the V9 <c>G</c> gametype line (QC <c>PlayerStats_GetGametype</c>), applying Xonotic's
    /// duel hack: Deathmatch with <c>maxplayers == 2</c> and at most 2 active players reports as <c>"duel"</c>.
    /// </summary>
    public string ResolveGametype()
    {
        string explicitOverride = Cvars.String("g_playerstats_gametype").Trim();
        string baseGt = !string.IsNullOrEmpty(explicitOverride)
            ? explicitOverride
            : (GametypeProvider?.Invoke() ?? "").Trim();

        if (string.IsNullOrEmpty(baseGt))
            baseGt = Common.Gameplay.Scoring.GameScores.Gametype;

        if (string.Equals(baseGt, "dm", StringComparison.OrdinalIgnoreCase))
        {
            int maxPlayers = MaxPlayersProvider?.Invoke() ?? Cvars.Int("g_maxplayers");
            int activePlayers = ActivePlayerCountProvider?.Invoke()
                ?? (_lastActivePlayers > 0 ? _lastActivePlayers : _players.Count);
            if (maxPlayers == 2 && activePlayers <= 2)
                return "duel";
        }

        return baseGt;
    }

    /// <summary>
    /// QC <c>URL_READY_CANWRITE</c> serializer: builds the complete "format version 9" XonStat report string
    /// (<c>V 9</c>, <c>R</c>, <c>G</c>, <c>O</c>, <c>M</c>, <c>I</c>, <c>S</c>, <c>C</c>, <c>U</c>,
    /// <c>D</c>, optional <c>RP</c>, optional <c>L</c>, team <c>Q</c> blocks, player <c>P/i/n/t/r/e</c> blocks).
    /// </summary>
    public string BuildReport(float now, bool? teamplayOverride = null)
    {
        var sb = new StringBuilder();
        sb.Append("V 9\n");

        string watermark = SanitizeSingleLine(ResolveWatermark());
        sb.Append("R ").Append(watermark).Append('\n');
        sb.Append("G ").Append(SanitizeSingleLine(ResolveGametype())).Append('\n');

        string modName = SanitizeSingleLine(Cvars.String("modname"));
        if (string.IsNullOrEmpty(modName))
            modName = "Xonotic";
        sb.Append("O ").Append(modName).Append('\n');

        string mapName = ResolveMapName();
        sb.Append("M ").Append(mapName).Append('\n');

        string matchId = SanitizeSingleLine(MatchIdProvider?.Invoke() ?? "");
        sb.Append("I ").Append(matchId).Append('\n');
        sb.Append("S ").Append(SanitizeSingleLine(Cvars.String("hostname"))).Append('\n');

        int pureChanges = PurechangesCountProvider?.Invoke() ?? 0;
        sb.Append("C ").Append(pureChanges.ToString(CultureInfo.InvariantCulture)).Append('\n');

        int port = PortProvider?.Invoke() ?? Cvars.Int("port");
        if (port <= 0)
            port = DefaultServerPort;
        sb.Append("U ").Append(port.ToString(CultureInfo.InvariantCulture)).Append('\n');

        float rawDuration = now - GameStartTimeProvider();
        float duration = float.IsFinite(rawDuration) ? Math.Max(0f, rawDuration) : 0f;
        sb.Append("D ").Append(Fmt(duration)).Append('\n');

        int roundsPlayed = RoundsPlayedProvider?.Invoke() ?? 0;
        if (roundsPlayed > 0)
            sb.Append("RP ").Append(roundsPlayed.ToString(CultureInfo.InvariantCulture)).Append('\n');

        string ladder = SanitizeSingleLine((LadderProvider?.Invoke() ?? Cvars.String("g_playerstats_gamereport_ladder")).Trim());
        if (!string.IsNullOrEmpty(ladder))
            sb.Append("L ").Append(ladder).Append('\n');

        bool teamplay = teamplayOverride ?? (_lastTeamplay || Cvars.Bool("teamplay"));
        if (teamplay)
        {
            foreach (int t in _teams)
            {
                sb.Append("Q team#").Append(ToWireTeamNumber(t).ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (string e in _eventIds)
                {
                    if (_events.TryGetValue($"team#{t}:{e}", out float v) && float.IsFinite(v) && v != 0f)
                        sb.Append("e ").Append(e).Append(' ').Append(Fmt(v)).Append('\n');
                }
            }
        }

        foreach (string p in _players)
        {
            sb.Append("P ").Append(SanitizeSingleLine(p)).Append('\n');
            if (_meta.TryGetValue($"{p}:_playerid", out string? pid) && !string.IsNullOrEmpty(pid))
                sb.Append("i ").Append(SanitizeSingleLine(pid)).Append('\n');
            if (_meta.TryGetValue($"{p}:_netname", out string? nn) && !string.IsNullOrEmpty(nn))
                sb.Append("n ").Append(SanitizeSingleLine(nn)).Append('\n');
            if (teamplay && _meta.TryGetValue($"{p}:_team", out string? tm) && !string.IsNullOrEmpty(tm))
                sb.Append("t ").Append(SanitizeSingleLine(tm)).Append('\n');
            if (_meta.TryGetValue($"{p}:_ranked", out string? ranked) && !string.IsNullOrEmpty(ranked))
                sb.Append("r ").Append(SanitizeSingleLine(ranked)).Append('\n');
            foreach (string e in _eventIds)
            {
                if (_events.TryGetValue($"{p}:{e}", out float v) && float.IsFinite(v) && v != 0f)
                    sb.Append("e ").Append(e).Append(' ').Append(Fmt(v)).Append('\n');
            }
        }

        sb.Append('\n');
        return sb.ToString();
    }

    private string ResolveMapName()
    {
        string mapName = MapNameProvider?.Invoke() ?? "";
        if (string.IsNullOrEmpty(mapName))
            mapName = Cvars.String("mapname");
        return SanitizeSingleLine(mapName);
    }

    private static string SanitizeSingleLine(string value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        if (value.IndexOfAny(new[] { '\r', '\n', '\0' }) < 0)
            return value;
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c is '\r' or '\n' or '\0')
                sb.Append(' ');
            else
                sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private string ResolveWatermark()
    {
        if (WatermarkProvider is not null)
        {
            string w = WatermarkProvider();
            if (!string.IsNullOrEmpty(w))
                return w;
        }
        string xon = Cvars.String("g_xonoticversion");
        if (!string.IsNullOrEmpty(xon)) return xon;
        string vtx = Cvars.String("g_vortexversion");
        if (!string.IsNullOrEmpty(vtx)) return vtx;
        return string.IsNullOrEmpty(BuildInfo.Version) ? "VortexArena" : BuildInfo.Version;
    }

    private static string Fmt(float v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Snapshot of all accumulated (key, value) tallies — for tests/inspection.</summary>
    public IReadOnlyDictionary<string, float> Events => _events;

    /// <summary>The registered player stats ids (ordered) — for tests/inspection.</summary>
    public IReadOnlyList<string> Players => _players;

    /// <summary>The registered team numbers (ordered) — for tests/inspection.</summary>
    public IReadOnlyList<int> TeamsList => _teams;
}
