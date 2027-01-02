using System;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using Godot;
using VortexArena.Common.Atmosphere;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Voting;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Formats.Vfs;
using VortexArena.Net;
using VortexArena.Net.Transport;
using VortexArena.Server;
using NVec3 = System.Numerics.Vector3;
using BitWriter = VortexArena.Net.BitWriter;
using BitReader = VortexArena.Net.BitReader;
// [W14b LI1] alias the animdecide unit — the `Player` class in VortexArena.Common.Gameplay (imported above) shadows
// the `...Gameplay.Player` namespace, so `Player.AnimDecide` would bind to the class. The alias resolves the unit.

namespace VortexArena.Game.Net;

/// <summary>
/// The authoritative server's network driver — the glue that turns a headless <see cref="GameWorld"/> into a
/// networked match. It owns a <see cref="NetTransport.Server"/>, maps each connected ENet peer to a
/// <see cref="Player"/> on the world's <see cref="ClientManager"/>, feeds received <see cref="InputCommand"/>s
/// into the world's per-player movement, advances the simulation, and broadcasts a per-tick snapshot of the
/// relevant entity state back to every client. It also installs the <see cref="EffectEmitter"/> /
/// <see cref="NotificationSystem"/> NET sinks so server-emitted effects and notifications are serialized and
/// broadcast (resolving the "wire to netcode" TODOs in those systems).
///
/// Drive it by calling <see cref="Tick"/> once per host frame with the real elapsed time:
/// <list type="number">
///   <item>poll the transport (dispatches handshakes + queued input packets);</item>
///   <item>advance the <see cref="GameWorld"/> by the elapsed time (the world pulls each client's queued
///         input through <see cref="GameWorld.InputProvider"/>, runs authoritative movement, fires
///         effect/notification emissions which our sinks capture);</item>
///   <item>broadcast a snapshot to each client (owner-replicated full-precision state for prediction + the
///         quantized state of every other entity for interpolation), then flush the captured event bundles.</item>
/// </list>
///
/// Lag-compensation rewind (antilag.qc) is wired: each frame this records the position history of every player,
/// monster and nade (<see cref="BuildEntitySet"/> / <see cref="RecordAntilagEntities"/>), and at hitscan/projectile
/// fire it rewinds them all to the shooter's MEASURED view-time and restores them after the trace
/// (<see cref="BeginLagComp"/>/<see cref="EndLagComp"/>). Delta-compression of the snapshot is also in place
/// (<see cref="ServerSnapshotHistory"/>).
/// </summary>
public sealed partial class ServerNet : IDisposable
{
    private readonly INetServerTransport _transport;
    private readonly GameWorld _world;
    private readonly string _serverName;

    // S5 (sv_threaded, DEFAULT ON since 2026-07-11): the cross-thread serialisation gate for the listen/host worker-thread path.
    // NULL by default (single-threaded) — when null Tick runs with NO lock, byte-for-byte as today. The host
    // installs a shared lock object here AND takes the SAME object around the main thread's prediction span in
    // NetGame._Process; the ServerThread worker's Tick then locks it, so the sim and the main-thread prediction
    // never touch the shared world concurrently. Set ONCE at StartListenServer when sv_threaded is on.
    private object? _simGate;

    /// <summary>S5: install (or clear) the cross-thread serialisation gate. Set by the host when sv_threaded is on,
    /// BEFORE the ServerThread starts; the SAME object is taken by the main thread around its prediction span.</summary>
    public object? SimGate { get => _simGate; set => _simGate = value; }

    // S5: main→server one-way command handoff. When threaded, console/menu sinks (chat / bot_add / bot_remove /
    // changelevel) fire on the MAIN thread but must run on the worker that owns the world — they're enqueued here
    // and drained at the top of Tick (under the gate). When NOT threaded (_simGate == null) Enqueue runs the
    // action inline immediately, so the single-threaded path keeps its exact synchronous behavior.
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _inbound = new();

    /// <summary>S5: run <paramref name="action"/> on the sim thread. Threaded: enqueue for the worker to drain at the
    /// next tick top (under the gate). Single-threaded: invoke inline now (unchanged synchronous behavior).</summary>
    public void RunOnSimThread(Action action)
    {
        if (_simGate is null) action();
        else _inbound.Enqueue(action);
    }

    /// <summary>The transport's connection cap — the browser's slots fallback when g_maxplayers is unset.</summary>
    private int _maxClients = 32;

    // --- demo record/replay seams (T62/T63, planning/specs/demo-replay-and-spectator.md §4/§6) ---

    /// <summary>[T62] The optional demo tap: when set, <see cref="BroadcastSnapshots"/> hands it the omniscient
    /// per-tick entity set right after <see cref="BuildEntitySet"/> (before the per-client encode), and each
    /// flushed event bundle is recorded verbatim. Null = not recording (the live path pays one null check).</summary>
    public VortexArena.Net.Demo.IDemoSink? DemoSink { get; set; }

    // --- Phase 1 defensive server-side anti-cheat telemetry sidecar (.vxac.gz) ---
    private VortexArena.Net.AntiCheat.VxacTelemetryWriter? _antiCheatTelemetry;
    private readonly ServerCombatContextTracker _combatContext = new();
    private uint _vxacTick;

    /// <summary>
    /// Optional lock-free <c>.vxac</c> telemetry writer (<c>sv_anticheat_telemetry 1</c>). Records strictly
    /// anonymized human <c>InputCommand</c> substeps, lag-compensated shot projections, periodic enemy
    /// visibility/acoustic context, and kill events off the simulation thread. Null = off (single null check).
    /// </summary>
    public VortexArena.Net.AntiCheat.VxacTelemetryWriter? AntiCheatTelemetry
    {
        get => _antiCheatTelemetry;
        set => SetAntiCheatTelemetry(value);
    }

    private void SetAntiCheatTelemetry(VortexArena.Net.AntiCheat.VxacTelemetryWriter? writer)
    {
        _antiCheatTelemetry = writer;
        _combatContext.Clear();
        Action<Player, Weapon?>? hook = writer is not null ? OnTelemetryShotFired : null;
        foreach (PeerState peer in _peers.Values)
            if (peer.Player is { IsBot: false } pl)
                pl.TelemetryShot = hook;
    }

    /// <summary>[T63] The replay entity injector: when set, <see cref="BuildEntitySet"/> uses the recorded set
    /// INSTEAD of the live world scan (a replay host's humans are all observers, which the scan skips anyway),
    /// and observer join-edges are suppressed so viewers stay free-flying spectators.</summary>
    public VortexArena.Net.Demo.IReplayEntitySource? ReplaySource { get; set; }

    /// <summary>[T63] Broadcast a raw server→client wire packet (leading control byte included) to every viewer.
    /// <para>The replay drive no longer uses this: recorded events are drained by <see cref="FlushReplayEvents"/>
    /// inside the encode so they stay ordered after their snapshot ([T76]). Kept for hosts that inject packets
    /// of their own (the relay, T80). Routes through <see cref="BroadcastPacket"/>, so it is outbox-safe from
    /// the sim worker.</para></summary>
    public void BroadcastRaw(ReadOnlySpan<byte> packet, bool reliable) => BroadcastPacket(packet, reliable);

    // Reused writers (the networking spec's allocation discipline: one writer per send path, reset+refilled).
    private readonly BitWriter _snapshotWriter = new(2048);
    private readonly BitWriter _eventWriter = new(1024);
    private readonly BitWriter _effectRecordsWriter = new(1024);
    private readonly BitWriter _reliableWriter = new(1024);
    private readonly BitWriter _scratchWriter = new(512);

    /// <summary>Reusable scratch for the per-peer personalized GametypeStatusBlock (T53) — serialized first so
    /// it can be hash-gated before deciding to copy it into the snapshot.</summary>
    private readonly BitWriter _modeStatusScratch = new(256);

    private readonly Dictionary<int, PeerState> _peers = new();      // by Godot peer id
    private readonly Dictionary<Player, PeerState> _byPlayer = new(ReferenceEqualityComparer.Instance);

    /// <summary>Number of connected ENet peers (incl. not-yet-handshaked ones). On a listen server the local
    /// host is one peer, so <c>&gt; 1</c> means at least one REMOTE client is connected. Backed by
    /// <see cref="_livePeerIds"/>, which only the transport-polling thread (always MAIN) touches — the
    /// <c>_peers</c> table this used to count is mutated by the sim WORKER since the WS1 stage-2 inbound
    /// marshaling, so counting it here was a cross-thread read of a plain Dictionary.</summary>
    public int ConnectedPeerCount => _livePeerIds.Count;

    /// <summary>Fixed sim ticks the last <c>PumpTransport</c> ran (0 when rendering faster than 72 Hz, up to
    /// MaxTicksPerFrame on catch-up). Read by the <c>cl_motion_trace</c> diagnostic (r16 rubberband hunt).</summary>
    public int LastTicksRan { get; private set; }

    // --- snapshot delta-compression + movevar replication + teleport detection ---
    private ushort _snapshotSeq;                                     // global snapshot sequence (clients ack it)
    private readonly Dictionary<int, NetEntityState> _entityScratch = new(); // reused per-tick entity set
    // Set during BuildEntitySet when any player carries owner-private Feedback-block state; forces the
    // per-recipient pass in RelevantEntitiesFor to run so that state is stripped from other players' copies.
    private bool _scratchHasOwnerPrivate;
    // (§12.8) DP-faithful per-client PVS entity culling (sv_cullentities_pvs). _entityBounds holds each networked
    // entity's world-space bounds (filled in BuildEntitySet); _relevantScratch is the per-recipient filtered view
    // of _entityScratch fed to EncodeSnapshot — the delta encoder then turns "no longer relevant" into a removal
    // and "relevant again" into a spawn against THIS client's baseline, exactly like DP's per-client entity frame.
    private readonly Dictionary<int, (NVec3 Min, NVec3 Max)> _entityBounds = new();
    private readonly Dictionary<int, NetEntityState> _relevantScratch = new();

    // Per-recipient viewpoint clusters for the PVS entity cull: the viewer's own cluster plus the exit cluster
    // of every linked warpzone whose window the viewer can see (see RelevantEntitiesFor's warpzone union).
    private readonly List<int> _viewClustersScratch = new();
    private readonly List<NVec3> _losEyesScratch = new(4);
    private readonly List<int> _pvsPruneScratch = new();
    // Memoized "<classname> <netname>" catalog keys for model-less projectiles so BuildEntitySet doesn't
    // allocate a fresh interpolated string per projectile per tick-frame (3.2-4). Keyed by (classname, netname)
    // — both stable per projectile — so the set of distinct entries is tiny (one per projectile type).
    private readonly Dictionary<(string, string, bool, int), string> _projKeyCache = new();

    // Small stable per-player net ids (humans AND bots), decoupled from the large/random ENet peer id and kept
    // below EntityNetBase so the player and non-player id spaces never collide.
    // WS1 stage 3: ConcurrentDictionary — NetGame.LocalServerPlayer resolves PlayerByNetId from the RENDER
    // thread while the sim worker assigns/removes ids on join/leave; a plain Dictionary enumerated mid-resize
    // is undefined. Single logical writer (the sim thread); render-side readers are enumeration/TryGetValue.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Player, int> _playerNetIds = new(ReferenceEqualityComparer.Instance);
    private int _nextPlayerNetId = 1;
    private float[] _moveVars = System.Array.Empty<float>();         // this tick's movement cvars
    private uint _moveVarsHash;

    // this tick's scoreboard snapshot (built once, broadcast to all; per-client gated by _scoreVersion).
    private readonly List<VortexArena.Net.ScoreRowWire> _scoreRows = new();
    // #22: last roster/status signature — a change bumps the score version so the row set re-sends on join/leave.
    private long _lastRosterSig = long.MinValue;
    private int _lastBuiltScoreVersion = int.MinValue;
    private int _lastBuiltPeerStatsSeq = int.MinValue;
    private long _lastMeasuredPingSig;
    private float _nextMeasuredPingSampleTime;
    private readonly List<(int team, int score)> _scoreTeams = new();
    // QC Scoreboard_Rankings_Draw records for this map, in best-first order.
    private readonly List<(int timeEncoded, string holder)> _scoreRankings = new();
    // QC the CTS/race speed award (race_send_speedaward / _best): the round-best + persisted all-time best planar
    // speed (qu/s, rounded) + holder names, captured from the live Cts gametype; zeroed in non-CTS modes.
    private (int speed, string holder, int best, string bestHolder) _scoreSpeedAward;
    private int _scoreVersion;
    private int _lastRankingsHash;
    // this tick's score-LAYOUT generation (the active label/flag set + gametype/teamplay): the ScoreInfo block
    // (QC ENT_CLIENT_SCORES_INFO) is sent per-client only when this changed since they last got it (a mode
    // switch). Distinct from _scoreVersion, which gates the per-VALUE scoreboard block.
    private int _scoreInfoGen;
    private uint _scoreInfoHash;
    private readonly Dictionary<Player, NVec3> _lastSnapOrigin = new(ReferenceEqualityComparer.Instance);

    // [A5 #3/#7] ENT_CLIENT_STATUSEFFECTS: the last full status-effect bitmap encoded for each player (or null when
    // the player has no networked effects). StatusEffectsCatalog.Flush(p) re-encodes a player ONLY on the tick its
    // effects change (QC SendFlags); this side-table holds the CURRENT blob between those ticks so every snapshot
    // carries the authoritative state — without it a late joiner (or a client deltaing against an old baseline)
    // would never receive an effect applied before it connected. Cleared on disconnect (mirrors _lastSnapOrigin).
    private readonly Dictionary<Player, byte[]?> _statusBlob = new(ReferenceEqualityComparer.Instance);

    // --- lag compensation: a per-player position history rewound at hitscan/projectile fire (antilag.qc) ---
    private readonly Dictionary<Player, AntilagBuffer> _antilag = new(ReferenceEqualityComparer.Instance);

    // The antilag breadth beyond players (antilag.qc antilag_takeback_all/restore_all also rewind IL_EACH
    // g_monsters PLUS IL_EACH g_projectiles where classname=="nade"): a parallel per-Entity history for every
    // monster + nade. Keyed by the entity itself (the QC stores the ring on the entity — antilag_record(it, it,
    // altime)). Pruned each frame as entities free; cleared on (re)spawn via SetOrigin teleport detection.
    private readonly Dictionary<Entity, AntilagBuffer> _antilagEntities = new(ReferenceEqualityComparer.Instance);
    private readonly List<Entity> _antilagPruneScratch = new();   // reused: freed/gone entities to drop

    // antilag enable + record nudge, refreshed once per frame from the cvar store (xonotic-server.cfg:
    // g_antilag default 2 = "server side hit scan in the past"; g_antilag_nudge default 0). Only mode 2 takes
    // the shooter back on the server (antilag.qc traceline_antilag: autocvar_g_antilag != 2 → lag = 0); mode 1 is
    // client-verified hitscan and mode 0 is off — both apply zero server-side takeback.
    private int _antilagMode = 2;
    private float _antilagNudge;

    // --- master-server registration (server browser): periodic heartbeat + answer getinfo probes ---
    private MasterServerLink? _master;

    /// <summary>UDP port bound for out-of-band queries and rcon, or null if no OOB listener is active.</summary>
    public int? RconPort => _master?.LocalEndPoint.Port;
    // DS-7: the modern announce lane (HTTPS to Conductor), running alongside the dpmaster heartbeat above.
    // Null until EnableMasterAnnounce. Its Tick only compares a clock and hands a value snapshot to a worker,
    // so it is safe on the pump thread; nothing here ever waits on the network.
    private MasterAnnounce? _announce;
    // The sv_master_catalog_refresh hook we installed on the world's command table, kept so teardown can
    // remove OURS and only ours (map catalog §10).
    private System.Func<string>? _catalogRefreshHook;
    // DS-6: the rcon/srcon authenticator, wired to the same OOB socket that answers getinfo. Null until the
    // master link exists (WireRcon). Reads rcon_* cvars live, executes authenticated commands on the server.
    private RconServer? _rcon;
    private readonly List<IPEndPoint> _masters = new();
    private float _heartbeatAccum;
    private const float HeartbeatInterval = 180f; // DP re-registers every ~3 minutes
    private float _masterPollAccum; // wall time since the last master pump (WS4: pumped on tick frames + a 0.25s pause fallback)

    /// <summary>An origin jump beyond this in a single tick is a teleport/respawn, not movement → set the teleport bit
    /// so the client snaps instead of lerping (normal play moves &lt;~20u/tick at 72 Hz).</summary>
    private const float TeleportTickDistance = 150f;

    /// <summary>Low-pass factor for the measured RTT (per input frame): smaller = smoother but slower to track a
    /// latency change. ~0.25 reaches ~95% of a step in ~10 input frames, damping the per-packet jitter that would
    /// otherwise make the rewind depth (and thus hit registration) flicker.</summary>
    private const float RttSmoothing = 0.25f;

    /// <summary>Monitor poses both peers can resolve from the embedded map entities.</summary>
    public IReadOnlyDictionary<int, WarpzoneCamera.Pose>? BakedWarpzoneCameras { get; set; }
    private readonly SortedDictionary<int, WarpzoneCamera.Pose?> _cameraPoseOverrides = new();

    /// <summary>Per-frame captured fire-and-forget effects (broadcast unreliable in the event bundle).</summary>
    private readonly List<CapturedEffect> _effectQueue = new();
    private readonly List<EncodedEffect> _encodedEffects = new();
    private const float FireballAvailabilitySeconds = 0.1f;
    private readonly record struct LinkedFireballBlast(FireballBlastEffect Effect, float ExpiresAt, bool Published = false);
    private readonly List<LinkedFireballBlast> _fireballBlasts = new();
    private readonly List<(AttachedDamageHit Hit, bool SpawnParity, Entity? Shooter, int Shot)> _attachedDamageHits = new();

    /// <summary>Per-frame captured notifications (broadcast reliable in the reliable bundle).</summary>
    private readonly List<CapturedNotification> _notifyQueue = new();

    /// <summary>Per-frame captured positional sounds (broadcast unreliable in the sound bundle, DP SV_StartSound).</summary>
    private readonly List<CapturedSound> _soundQueue = new();

    /// <summary>Per-frame captured directional player damage hits (sent to the victim + their follow-spectators).</summary>
    private readonly List<(Player Victim, NVec3 SourceOrigin, float Damage)> _damageIndicatorQueue = new();

    /// <summary>One connected client: its peer id, its player, the input ring + ack cursor.</summary>
    private readonly record struct CasingDelivery(int QueueIndex, bool FirstPerson);

    private sealed class PeerState
    {
        public string Address = "";
        public int PeerId;
        public int NetId;               // the small stable entity id sent on the wire (not the raw ENet peer id)
        public Player? Player;          // null until the handshake completes
        public bool Accepted;
        public bool AwaitingEditorSnapshot;
        public bool SentVisibleWaypoints;
        public uint WaypointSequence;
        public byte[] ModeHudSent = Array.Empty<byte>(); // the last ModeHud packet (ServerNet.DemoLive.cs); empty = panels down
        public VortexArena.Net.Replay.ReplayViewerLive? ReplayLive; // [T78 recorder gaps] replay send gates (ServerNet.DemoLive.cs)
        // Session-owned and naturally ordered by effect index. Reused after each send.
        public List<CasingDelivery>? CasingDeliveries;
        public int LastServerFlags;
        public WeatherOrder? LastWeather;
        public VoteStatus? LastVoteStatus = VoteStatus.None;
        public int VoteMenuRevision = -1;
        public VoteMenuState? LastVoteMenuState;
        public bool AcceptsMapVisualSuggestions;
        public float? JoinNoticeAt;
        public OnslaughtDestruction? LastOnslaughtDestruction;
        public bool LastOnslaughtCamera;
        public WarpzoneCameraWire.Entry[] LastWarpzoneCameraPoses = Array.Empty<WarpzoneCameraWire.Entry>();
        public uint LastProcessedSeq;   // servercommandframe: the highest input seq applied
        public uint HighestQueuedSeq;   // highest seq currently queued (dedup of the redundant tail)
        public readonly Queue<InputCommand> Pending = new();
        public InputCommand Last;       // last applied input (repeated if the queue starves — held keys)
        public bool HasLast;

        /// <summary>Zero-alloc value-type dedup key for <see cref="NetControl.ItemsTime"/> sent to this peer.</summary>
        public ItemsTimeKey LastItemsTimeKey;

        // Legacy gentle-drain state (fix for the 3–7-deep "dead zone" the hard Trim leaves untouched). A client
        // HITCH can leave the queue sitting a few commands deep FOREVER — producer + consumer both pace at 72 Hz,
        // so 1-in-1-out preserves whatever depth a burst settled at, below the hard-trim trigger = permanent input
        // latency. We detect a PERSISTENT floor (the queue's recent MINIMUM depth never reaches the jitter floor)
        // over a trailing window and bleed one extra command per tick until it does. A healthy LOW-FPS client
        // (whose bursts fully drain between packets) periodically empties toward the floor, so its recent-min stays
        // low and it is NEVER drained — only a stuck post-hitch backlog is. (Per-frame mode drains fully, so unused.)
        public int LegacyMinDepth = int.MaxValue;   // min Pending.Count seen in the current window
        public int LegacyDepthSamples;              // ticks elapsed in the current window
        public int LegacyPersistentFloor;           // last window's measured min (> residual ⇒ a standing backlog)
        // Per-frame (variable-dt) input mode for this client (set from the input-frame header): when true,
        // ProvideInput drains ALL pending commands this tick and OnClientMove runs movement per command (each with
        // its own DeltaTime) — DP's process-queued-client-moves; false = the legacy one-command-per-tick path.
        public bool PerFrameInput;
        public MovementTimeBudget MoveBudget;
        public int FollowStep;
        public SpectatorButtonBatch SpectatorButtons;

        // The input resolved for the current sim tick + the sim time it was resolved at. GameWorld pulls
        // InputProvider TWICE per tick (movement + the W_WeaponFrame driver); we dequeue/ack only on the first
        // call of a tick and return this cached command on the second, so the queue isn't drained 2x and
        // LastProcessedSeq doesn't over-ack an input whose movement never ran.
        public IMovementInput? TickInput;
        public float TickInputTime = float.NaN;
        // Per-frame mode: the per-command movement inputs drained for THIS tick (one per client render frame),
        // iterated by OnClientMove so each integrates with its own dt. Reused (cleared) each tick; keyed live by
        // TickInputTime == world time. Empty/stale → OnClientMove falls back to the single merged TickInput.
        public readonly List<IMovementInput> TickBatch = new();

        /// <summary>QC PlayerUseKey is edge-driven (DP fires it once per +use press, not per tick): the
        /// RELEASED-&gt;PRESSED rising edge of the +use button (BIT(5)) triggers vehicle board/exit. Track the
        /// previous tick's +use state per player so a HELD key doesn't board-&gt;exit-&gt;board flicker.</summary>
        public bool UsePrevDown;

        /// <summary>Per-client delta-compression baseline ring (the entity stream this client interpolates).</summary>
        public readonly ServerSnapshotHistory SnapHistory = new();

        // Per-client exact PVS visibility memoization: static items and motionless entities skip recursive BSP
        // descents whenever the peer's viewpoint cluster set and entity bounds match the previous tick.
        public int PvsStamp;
        public VortexArena.Formats.Bsp.BspPvs? LastPvs;
        public readonly List<int> LastViewClusters = new(4);
        public readonly Dictionary<int, (int Stamp, NVec3 Min, NVec3 Max, bool Visible)> PvsCache = new();

        /// <summary>Per-peer deterministic LOS trace culling linger + PRNG state (sv_cullentities_trace).</summary>
        public readonly PeerLosCullState LosCull = new();

        /// <summary>The movevars hash last sent to this client (re-send the block only when the physics changes).</summary>
        public uint LastMoveVarsHash;
        /// <summary>Hash of the weapon settings this client last received (<see cref="WeaponBalanceBlock"/>); 0 = none.</summary>
        public uint LastWeaponBalanceHash;
        /// <summary>Which version of the wall-jump, dodge and multijump settings this client last received; 0 = none.</summary>
        public int LastMovementMutators;

        /// <summary>The hash of the preset-RESOLVED movevar vector last sent to this client (v7, T54 —
        /// g_physics_clientselect). 0 = no per-client override outstanding; when a peer's resolved physics stops
        /// deviating from the global block, a count-0 "clear" block is sent once and this resets to 0.</summary>
        public uint LastResolvedVarsHash;

        /// <summary>The score-table version last sent (re-send the scoreboard block only when a score changed). -1 = never.</summary>
        public int LastScoreVersion = -1;

        /// <summary>The score-LAYOUT hash last sent (re-send the ScoreInfo label/flag block only on a mode switch).
        /// 0 = never sent (so the first snapshot always carries the layout, even if it equals the default hash).</summary>
        public uint LastScoreInfoHash;
        public bool SentScoreInfo;
        public bool SentMapPackageInfo;

        /// <summary>FNV hash of the last GametypeStatusBlock sent to this client (0 = never) — the per-mode
        /// round/objective HUD stats (T53) are personalized (the KH "31 = self" slot, the SURV hunter
        /// visibility), so each peer gates on the hash of ITS OWN serialized block, resending only when the
        /// bytes change.</summary>
        public uint LastModeStatusHash;

        /// <summary>Hash of the item-pickup tally last sent to this peer inside the scoreboard block (QC's
        /// Inventory entity is per-viewer, so the tally can change without any score changing).</summary>
        public uint LastItemStatsHash;
        public readonly HashSet<int> LastScoreboardIgnores = new();

        /// <summary>The accuracy-change generation last sent to this client (T57, QC ENT_CLIENT_ACCURACY's
        /// per-weapon SendFlags change detection): the owner's per-weapon accuracy byte array is re-sent only
        /// when <see cref="Scores.AccuracyGeneration"/> moves. -1 = never sent (so the first snapshot to a client
        /// always carries the array, even when it's all zeros).</summary>
        public int LastAccuracyGen = -1;

        /// <summary>Measured round-trip latency in seconds (DP <c>host_client-&gt;ping = cmd.receivetime - cmd.time</c>,
        /// sv_user.c:847) — the server-receive time minus the server-time the client echoed from the snapshot it was
        /// responding to. Exponentially smoothed to damp per-packet jitter; this is the value <c>ANTILAG_LATENCY</c>
        /// (antilag.qh: <c>CS(e).ping * 0.001</c>) consumes to rewind. 0 on a LAN/listen/bot client (fully caught up).</summary>
        public float MeasuredRtt;
        public bool HasRtt;
        /// <summary>The mean deviation of the round trip samples from <see cref="MeasuredRtt"/>, in seconds.</summary>
        public float RttJitter;
        /// <summary>When this client's recent commands arrived and what it was drawing, for hit rewinding.</summary>
        public readonly VortexArena.Net.ShotViewTimes ViewTimes = new();

        /// <summary>[T47] QC <c>CS(this).cmd_floodtime</c> (server/command/cmd.qc): the per-client command-flood
        /// bucket cursor — the absolute sim time the client's command budget is "used up to". A new command is
        /// rejected when <c>frameStart + count*time &lt; CmdFloodTime</c>; otherwise the cursor advances by
        /// <c>antispam_time</c> from <c>max(frameStart, CmdFloodTime)</c> (exponential backoff under sustained
        /// spam). Initialized to 0; the count*time headroom means a fresh client never trips on its first burst.</summary>
        public float CmdFloodTime;

        /// <summary>[T47] QC <c>.ban_checked</c> (server/ipban.qc <c>Ban_MaybeEnforceBanOnce</c>): the ban gate runs
        /// at most once per client. Once set, the per-command ban check short-circuits to "not banned" (the QC
        /// once-guard) — a banned client is dropped on its first command, so re-checking is pointless.</summary>
        public bool BanChecked;

        /// <summary>The session challenge issued to this client and whether its identity is verified (SessionAuth).</summary>
        public byte[]? AuthChallenge;
        public byte[]? PendingPublicKey;   // the client's identity key, held until it signs the challenge
        public string PendingName = "";    // the requested name, applied on successful auth
        public string IdentityFingerprint = "";

        /// <summary>[T80] What the client asked for in its handshake, and the join-password proof it sent with its
        /// auth (empty = none). Judged by <see cref="EnforceJoinAccess"/> once the identity signature verifies.</summary>
        public JoinIntent Intent;
        public HandshakeWire.ClientFeatures Features; // [T80] e.g. the relay control bar's timeline message
        public byte[] PasswordProof = System.Array.Empty<byte>();

        /// <summary>[T80] Admitted as a spectator for the whole connection; counted against sv_maxspectators and
        /// never against the maxplayers seats.</summary>
        public bool SpectatorOnly;

        /// <summary>[T80] Admitted on a server that takes no spectators: put into the match at once, may not
        /// `spectate` (ClientManager.ClientInfo.MustPlay).</summary>
        public bool MustPlay;

        /// <summary>True for the host's own in-process client (see <see cref="SetLocalClient"/>).</summary>
        public bool IsLocalHost;

        /// <summary>Set once this peer has been told why it is being dropped and is only waiting for its link to
        /// close (<see cref="RejectAndDropLater"/>). Nothing it sends is acted on any more.</summary>
        public bool Rejected;
    }

    public ServerNet(INetServerTransport transport, GameWorld world, string serverName = "VortexArena Server")
    {
        _transport = transport;
        _world = world;
        _serverName = serverName;
        _maxClients = transport.MaxClients;
        if (_world.GameType is Onslaught ons)
            ons.RadarRequested += SendOnslaughtRadar;

        _transport.PeerConnected += OnPeerConnected;
        _transport.PeerDisconnected += OnPeerDisconnected;
        _transport.PacketSpanReceived += OnPacket;

        // The world asks us for each client's movement input every tick; serve it from that client's queue.
        _world.PeerIdProvider = PeerIdOf;
        _world.InputProvider = ProvideInput;
        _world.TickMovementBatch = TickMovementBatch;

        // Wire the NET sinks so server-emitted effects/notifications are serialized + broadcast (the
        // EffectEmitter/NotificationSystem "wire to netcode" TODOs). They capture into our per-frame queues;
        // Tick() flushes them after the snapshot.
        EffectEmitter.Sink = new EffectNetSink(this);
        NotificationSystem.Sink = new NotificationNetSink(this);

        // Positional sounds (DP SV_StartSound): the sim emits via Api.Sound.Play → SoundService.Broadcast. On a
        // listen server _world.Services.SoundImpl is the SAME instance Api.Sound resolves to, so capturing here
        // grabs exactly what the sim emits; flushed each frame in FlushSounds() like the effect bundle. A NAMED
        // method (not a lambda) so Dispose() can unsubscribe and a re-host on a reused world won't double-subscribe.
        _world.Services.SoundImpl.Broadcast += OnSoundEmitted;
        _world.Services.SoundImpl.SamplePrecached += OnSoundPrecached;
        VortexArena.Common.Gameplay.Damage.DamageSystem.PlayerDamaged += OnPlayerDamaged;
        _killedByHandler = OnPlayerKilled;
        VortexArena.Common.Gameplay.Damage.Combat.Death.Add(_killedByHandler, VortexArena.Common.Framework.HookOrder.Last);

        // Install the lag-compensation hook so hitscan weapon traces rewind other players to the shooter's view
        // time (antilag.qc). Weapons call LagComp.Begin/End ambiently; this routes it to our rewind/restore.
        LagComp.Provider = new LagCompProvider(this);

        // Feed the anticheat's snap-aim suppression window the real per-client ping (QC ANTILAG_LATENCY = the same
        // CS(e).ping the lag-comp rewind uses). FixAngle takes ping in MILLISECONDS (it multiplies by 0.001 like
        // QC), but EstimatedPing returns the smoothed round trip in SECONDS, so scale up. 0 for a LAN/bot client.
        _world.AntiCheat.PingProvider = p => EstimatedPing(p) * 1000f;
        _world.RoundTrip = EstimatedPing;

        // Per-player physics resolution (T54, QC Physics_UpdateStats → Physics_ClientOption): the shared sim
        // asks this for each player's preset-resolved movevar vector. Returns null when g_physics_clientselect
        // is off (the stock default) — the sim then reads the global cvars exactly as before.
        _presetProvider = ResolvePresetVector;
        MovementParameters.PresetProvider = _presetProvider;

    }

    // --- per-player preset physics (T54): the provider + a per-sim-tick resolve cache ---
    private readonly System.Func<Entity, float[]?> _presetProvider;
    private readonly Dictionary<Player, float[]?> _presetCache = new(ReferenceEqualityComparer.Instance);
    private float _presetCacheTime = float.NaN;
    private float[]? _presetCacheGlobals;

    /// <summary>
    /// QC <c>Physics_ClientOption</c> over the whole movevar vector for one player. Null when client physics
    /// selection is off, or when the player's resolution doesn't deviate from the globals (so the sim takes the
    /// plain FromCvars path). Cached per sim tick (keyed on <c>_world.Time</c>, which is constant within a tick)
    /// because the sim asks once per move and the snapshot writer asks again at broadcast.
    /// A bot/unknown player resolves with cl_physics "" — chain 2 skipped, but the g_physics_clientselect_default
    /// chain still applies, faithful to player.qc:34-40 running for ANY entity.
    /// </summary>
    private float[]? ResolvePresetVector(Entity e)
    {
        if (e is not Player p)
            return null;
        var cvars = _world.Services.Cvars;
        if (cvars.GetFloat("g_physics_clientselect") == 0f)
            return null;

        float now = _world.Time;
        if (_presetCacheTime != now)
        {
            _presetCache.Clear();
            _presetCacheGlobals = MoveVarsBlock.Capture(cvars);
            _presetCacheTime = now;
        }
        if (_presetCache.TryGetValue(p, out float[]? cached))
            return cached;

        string clPhysics = _byPlayer.ContainsKey(p) ? _world.Commands.GetClientCvar(p, "cl_physics", "") : "";
        float[] globals = _presetCacheGlobals!;
        float[] resolved = MoveVarsBlock.CaptureResolved(cvars, clPhysics, globals, _world.Services.CvarsImpl.Has);
        // No deviation from the global vector → null (the cheap shared path; also what keys the wire "clear").
        float[]? result = MoveVarsBlock.Hash(resolved) == MoveVarsBlock.Hash(globals) ? null : resolved;
        _presetCache[p] = result;
        return result;
    }

    /// <summary>Convenience: start a server on <paramref name="port"/> and drive <paramref name="world"/>.</summary>
    public static ServerNet? Start(GameWorld world, int port, int maxClients = 32, string serverName = "VortexArena Server")
    {
        // [T80] Watch-only spectators get connections of their own beyond the maxplayers seats
        // (ServerNet.Access.cs), so the transport opens seats + that reserve; the seat budget stays maxClients.
        int spectatorReserve = SpectatorReserveFor(world, maxClients);
        NetTransport.Server? t = NetTransport.Server.Start(port, maxClients + spectatorReserve);
        return t is null ? null : new ServerNet(t, world, serverName)
        {
            _maxClients = maxClients,
            _spectatorReserve = spectatorReserve,
        };
    }

    /// <summary>
    /// Start an authoritative server combining native ENet on <paramref name="port"/> with an optional
    /// <paramref name="webRtcTransport"/> behind a single <see cref="CompositeServerTransport"/> (ADR-0021).
    /// When <paramref name="webRtcTransport"/> is null (e.g. a no-WebRTC host), uses native ENet directly
    /// with zero wrapper overhead.
    /// </summary>
    public static ServerNet? StartHybrid(
        GameWorld world,
        int port,
        int maxClients = 32,
        string serverName = "VortexArena Server",
        INetServerTransport? webRtcTransport = null)
    {
        NetTransport.Server? enet = NetTransport.Server.Start(port, maxClients);
        if (enet is null)
            return null;
        INetServerTransport transport = webRtcTransport is null
            ? enet
            : new CompositeServerTransport(maxClients, enet, webRtcTransport);
        return new ServerNet(transport, world, serverName) { _maxClients = maxClients };
    }

    /// <summary>Attach an in-process listen-server client transport bypassing ENet/UDP loopback.</summary>
    public INetClientTransport AttachLocalClientTransport() => _transport.AttachLocalClient();

    // =====================================================================================
    //  Per-frame drive
    // =====================================================================================

    /// <summary>
    /// Advance one host frame: pump the transport, step the authoritative world by <paramref name="realDelta"/>
    /// seconds, then broadcast a snapshot to each client and flush the captured effect/notification bundles.
    /// </summary>
    public void Tick(float realDelta)
    {
        // Single-threaded path (sv_threaded 0, the default): everything runs inline on the caller's thread,
        // exactly as before — receive, sim, send. _simGate is null so no lock and the inbound queue is empty.
        TransportReceive(realDelta);
        int ticksRan = StepWorld(realDelta);
        PumpMods();
        PumpPendingDrops();
        // A movie samples the recording at n/fps, independently of simulation ticks. Even
        // with the same world stamp the newer sample replaces the previous one in the
        // view/clock histories, and the snapshot must precede this frame's event drain.
        TransportSend(realDelta, ticksRan > 0 || (ReplaySource is not null && VideoCaptureHook.Active));
    }

    // =====================================================================================
    //  Client mods: this server's offer (planning/specs/modding.md, section 9.6)
    // =====================================================================================

    /// <summary>
    /// The mod this server offers, or null - the default - when sv_mod_module and sv_mod_packs are empty. With
    /// null, nothing in this section runs: no peer state, no frames, and an incoming
    /// <see cref="NetControl.ModFrame"/> is dropped like any other id this server does not act on.
    ///
    /// Owned by whichever thread owns the world (the same rule as <c>_peers</c>): every call into it comes from
    /// the handshake, the packet dispatch, the disconnect handler or <see cref="PumpMods"/>, all of which run on
    /// the sim worker when the server is threaded and inline otherwise.
    /// </summary>
    private VortexArena.Game.Modding.ModServerBridge? _mods;
    private Action<int, byte[]>? _modSend;
    private Action<int, string>? _modDrop;

    /// <summary>Hands the server its mod offer (built by the host from the sv_mod_* cvars). Call once, before any
    /// client connects; the server disposes it. Null is allowed and means "no mod".</summary>
    public void AttachMods(VortexArena.Game.Modding.ModServerBridge? bridge)
    {
        // Delegates first: on a threaded server the sim worker may already be stepping, and PumpMods uses them
        // the moment it sees a bridge.
        _modSend = SendModFrame;
        _modDrop = DropForMod;
        _mods = bridge;
        _world.Mods?.AttachTransport(bridge);
    }

    // A connecting player is not in _byPlayer yet, and a leaving one no longer; this is the peer it belongs to.
    private int _peerInTransition = -1;

    /// <summary>The peer id of a player for the server mods, -1 for one without a connection.</summary>
    private int PeerIdOf(Player player) =>
        _byPlayer.TryGetValue(player, out PeerState? st) ? st.PeerId : _peerInTransition;

    /// <summary>True when this server offers a mod.</summary>
    public bool OffersMod => _mods is not null;

    private volatile string? _localClientFingerprint;

    /// <summary>
    /// Names the host's own client - the one this same process connects to its own server - by the fingerprint
    /// of the identity key it is about to authenticate with. Call before that client connects.
    ///
    /// It is offered the mod like everybody else, and its own cl_allow_mods decides whether it runs it; but a
    /// REQUIRED mod is never enforced against it. The operator cannot be thrown off their own server by a cvar
    /// they set, and on a dedicated host that client is only a loopback observer whose disconnection would
    /// take the whole server process down with it. The fingerprint is proven by a signature during the
    /// handshake, so no other client can claim it.
    /// </summary>
    public void SetLocalClient(string identityFingerprint) => _localClientFingerprint = identityFingerprint;

    /// <summary>False while a REQUIRED mod keeps this peer out of the match. Always true without a mod, for an
    /// optional one, and for the host's own client.</summary>
    private bool ModAllowsPlay(PeerState st) => _mods is null || st.IsLocalHost || _mods.MayPlay(st.PeerId);

    // Wall time, not world time: a download must keep moving and a timeout must keep counting while the sim
    // is paused or slowed (slowmo 0), and the offer flow's rate limits are per real second.
    private static double WallSeconds =>
        System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency; // capture-audit: download and offer rate limits: network only

    /// <summary>Once per host step: send the offer frames and file pieces that are due, apply the offer
    /// timeouts, and drop the peers the offer flow says must go. Then hand the messages of the clients' mods to
    /// the server's own mods. A no-op without a mod.</summary>
    private void PumpMods()
    {
        if (_mods is null) return;
        using (Prof.Sample("net.mods"))
        {
            _mods.Tick(WallSeconds, _modSend!, _modDrop!);
            _world.Mods?.PumpMessages();
        }
    }

    private void SendModFrame(int peerId, byte[] frame)
    {
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.ModFrame);
        _scratchWriter.WriteBytes(frame);
        SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    /// <summary>The offer flow wants this peer gone: it broke the offer protocol, or the mod is required and the
    /// client is not running it. The reason goes out first, as the same reject message a refused handshake
    /// uses, so the player is told why instead of watching a link time out.</summary>
    private void DropForMod(int peerId, string reason)
    {
        if (_peers.TryGetValue(peerId, out PeerState? st) && st.IsLocalHost)
        {
            GD.Print($"[ServerNet] the host's own client stays connected although: {reason}");
            return;
        }
        GD.Print($"[ServerNet] peer {peerId} dropped: {reason}");
        RejectAndDropLater(peerId, reason);
    }

    private void HandleModFrame(int peerId, byte[] data)
    {
        // Only from a client that passed the handshake; the hub itself drops frames from a peer it was never
        // told about, and validates everything else.
        if (_mods is null || !_peers.TryGetValue(peerId, out PeerState? st) || !st.Accepted) return;
        _mods.HandleFrame(peerId, data.AsSpan(1), WallSeconds);
    }

    // =====================================================================================
    //  (§13.5) S5 thread split — the ROOT-CAUSE fix for the threaded prediction desync.
    //
    //  The first S5 design ran the WHOLE Tick (transport + sim) on the worker. But the Godot ENet transport
    //  (ENetMultiplayerPeer / PacketPeerUDP, created on the MAIN thread in ServerNet.Start) is main-thread-
    //  affine — servicing it from the worker mis-delivered/garbled snapshots, so the client reconciled against
    //  corrupt authoritative state and prediction ran away (camera through walls, projectiles from the server's
    //  stale position). The per-trace ConcurrencyGate fixed the sim-side crash storm but could never fix a
    //  CORRUPT-SNAPSHOT problem — the transport was the real culprit.
    //
    //  Fix: the worker runs ONLY the pure-C# sim (GameWorld.Frame — the heavy 4-12 ms cost S5 exists to move
    //  off the render thread); ALL Godot transport (receive/send/flush) stays on the MAIN thread. Every
    //  shared-world access on both sides is still serialised by _simGate, so it's race-free; we only changed
    //  WHICH thread touches the Godot objects. This is strictly more faithful to S5's stated intent.
    // =====================================================================================

    /// <summary>WORKER thread: advance the authoritative sim under the gate, then ENCODE the fresh state into
    /// the outbox (WS1 stage 1 — the world-reading encode belongs to the world-owning thread; pre-Stage-1 it
    /// ran on main under the gate, double-loading tick frames). NO Godot transport here.</summary>
    public void StepSimThreaded(float realDelta)
    {
        if (_simGate is null) { StepWorld(realDelta); return; } // defensive; threaded path always has the gate
        // WS1 per-tick gating: the gate is held in SHORT units (inbound drain / each tick via
        // SimulationLoop.TickGate / encode) instead of one hold across the whole step — a render-thread
        // per-trace reader now waits at most one unit, never a multi-tick catch-up + encode.
        lock (_simGate)
        {
            // WS1 stage 2: process the transport events main marshaled over (connect → handshake → input, in
            // arrival order), THEN the main→server command actions (chat / bot_add / changelevel), so this
            // thread is the only one that ever touches peers/world.
            while (_inboundNet.TryDequeue(out var ev))
            {
                switch (ev.Kind)
                {
                    case InboundKind.Packet:
                        try { OnPacketCore(ev.Peer, ev.Channel, ev.Data!.AsSpan(0, ev.Length)); }
                        finally { System.Buffers.ArrayPool<byte>.Shared.Return(ev.Data!); }
                        break;
                    case InboundKind.Connected: OnPeerConnectedCore(ev.Peer, ev.Address!); break;
                    case InboundKind.Disconnected: OnPeerDisconnectedCore(ev.Peer); break;
                }
            }
            while (_inbound.TryDequeue(out Action? a)) a();
            PumpMods(); // under the gate, with the peers this thread just processed
            PumpPendingDrops();
        }
        int ticksRan = StepWorld(realDelta); // each tick locks the gate itself (SimulationLoop.TickGate)
        if (ticksRan > 0)
        {
            lock (_simGate)
                using (Prof.Sample("net.send")) EncodeGameState(); // → SendPacket stages (OnSimWorker)
            System.Threading.Interlocked.Exchange(ref _pendingBroadcastFlag, 1); // flush/master cadence signal
        }
        else if (_world.Simulation.TimeScale != _lastSentTimeScale)
        {
            // slowmo changed while 0 ticks ran (e.g. slowmo 0 pause or between slowed ticks): push MatchState
            // immediately so remote clients adopt the new timescale without waiting for a sim tick.
            lock (_simGate)
                SendMatchState();
            System.Threading.Interlocked.Exchange(ref _pendingBroadcastFlag, 1);
        }
    }

    /// <summary>MAIN thread (threaded path): pure Godot transport work, NO sim gate anywhere on the common
    /// path (WS1 stages 2+3) — Poll's handlers only enqueue (the worker processes them), staged packets drain
    /// to the ENet peer lock-free, and only the rare master-server pump (probe answers read world info) takes
    /// the gate, on the WS4 cadence. The render thread never waits on a mid-flight sim tick here.</summary>
    public void PumpTransportThreaded(float realDelta)
    {
        if (_simGate is null) return;
        TransportReceive(realDelta); // handlers marshal to _inboundNet — no world access on this thread
        bool advanced = System.Threading.Interlocked.Exchange(ref _pendingBroadcastFlag, 0) != 0;

        _masterPollAccum += realDelta;
        if (advanced || _masterPollAccum >= 0.25f)
        {
            // Gate ONLY when a master lane exists (probe answers read world info via BuildServerInfo, and the
            // DS-7 announce snapshot reads it too). An unregistered LAN listen server (both null — the common
            // case) must never block the render thread behind a worker tick for what would be a no-op pump.
            if (_master is not null || _announce is not null)
                lock (_simGate)
                    PumpMasterServer(_masterPollAccum);
            _masterPollAccum = 0f;
        }

        bool sent = DrainOutbox();
        if (sent)
            using (Prof.Sample("net.flush")) _transport.Flush();
    }

    private int _pendingBroadcastFlag; // worker sets when it encoded fresh state (Interlocked; flush/master cadence)

    // ---- WS1 stage 1 (variance program 2026-07-11): worker-side snapshot ENCODE -----------------------
    // The per-peer encode (BroadcastSnapshots + the Send* world-readers + event bundles) reads world state,
    // so it belongs on the thread that OWNS the world. Pre-Stage-1 it ran on MAIN under the gate — every
    // tick-frame paid sim (worker) + encode (main) serialised back-to-back, and a long tick stalled the
    // render thread at the gate before it could even send. Now the WORKER encodes right after its ticks
    // (already under its gate hold, world consistent), staging finished packets here; the MAIN thread hands
    // them to the Godot ENet peer (main-thread-affine) with NO gate. Pooled copies: the encode writers are
    // reused per peer, so the staged bytes must own their memory.
    /// <summary>Set on the sim worker (ServerThread.Run): sends stage into the outbox instead of touching
    /// the main-thread-affine Godot transport. Main-thread sends (handshake replies, the whole unthreaded
    /// path) pass straight through.</summary>
    [ThreadStatic] internal static bool OnSimWorker;

    /// <summary>What a staged outbound op does when the main thread drains it. One ordered queue (not one per
    /// kind) so a reject packet and the disconnect that follows it keep their encode order on the wire.</summary>
    private enum OutKind : byte { Packet, Broadcast, Disconnect }

    private readonly System.Collections.Concurrent.ConcurrentQueue<(OutKind Kind, int Peer, byte[]? Buf, int Len, bool Reliable)> _outbox = new();

    // Cap-and-shed for the outbox (review 2026-07-27): the worker stages one snapshot set per peer per tick
    // at 72 Hz whether or not main ever drains — a Windows modal main-loop stall (title-bar drag, resize)
    // parks _Process for seconds while the queue grows without bound (memory + rented buffers), then bursts
    // seconds of STALE snapshots on resume. Shed policy: once the staged-but-undrained UNRELIABLE count hits
    // the cap, new unreliable ops are dropped at the staging site — exactly the packets a stalled main could
    // not have sent anyway, and each is superseded by the next tick's fresh encode. RELIABLE ops and
    // Disconnects are never shed (event-driven, bounded, and must arrive); they bypass the counter entirely.
    private const int OutboxUnreliableCap = 256;
    private int _outboxUnreliable;   // Interlocked: ++ on worker stage, -- on main drain
    private bool _outboxShedding;    // worker-only, logs one line per shed episode

    /// <summary>Every ServerNet unicast send funnels here (the 17 former direct <c>_transport.Send</c> sites).</summary>
    private void SendPacket(int peerId, ReadOnlySpan<byte> payload, bool reliable)
    {
        if (!OnSimWorker)
        {
            _transport.Send(peerId, payload, reliable);
            return;
        }
        StageOutbound(OutKind.Packet, peerId, payload, reliable);
    }

    /// <summary>
    /// Broadcast counterpart of <see cref="SendPacket"/> — the funnel the shared bundles use (sound + the
    /// non-excluded effect bundle). These ran <c>_transport.Broadcast</c> INLINE from the worker until
    /// 2026-07-27: the WS1 stage-1 migration moved the 17 <c>_transport.Send</c> sites into the outbox but
    /// grepped for <c>Send</c>, so the two <c>Broadcast</c> sites kept calling straight into the Godot ENet
    /// peer from the sim worker while the main thread was polling/sending on the same object. That is a plain
    /// cross-thread call into a non-thread-safe Godot object and it crashed the listen server intermittently
    /// mid-combat (0xC0000005 inside <c>PacketPeer.PutPacket</c>, ~1 run in 3 with bots fighting).
    /// </summary>
    private void BroadcastPacket(ReadOnlySpan<byte> payload, bool reliable)
    {
        if (!OnSimWorker)
        {
            _transport.Broadcast(payload, reliable);
            return;
        }
        StageOutbound(OutKind.Broadcast, 0, payload, reliable);
    }

    /// <summary>
    /// Drop a peer (handshake reject). Same story as <see cref="BroadcastPacket"/>: <see cref="Reject"/> runs
    /// inside <c>OnPacketCore</c>, which on the threaded path is drained by the WORKER at its step top — so
    /// <c>ENetMultiplayerPeer.DisconnectPeer</c> was being called off-thread too. Staged in the SAME queue as
    /// the reject packet that precedes it, so the client still receives the reason before the link closes.
    /// </summary>
    private void DisconnectPeer(int peerId)
    {
        if (!OnSimWorker)
        {
            _transport.Disconnect(peerId);
            return;
        }
        _outbox.Enqueue((OutKind.Disconnect, peerId, null, 0, false));
    }

    /// <summary>Copy <paramref name="payload"/> into a pooled buffer and stage it — the encode writers are
    /// reused per peer, so staged bytes must own their memory.</summary>
    private void StageOutbound(OutKind kind, int peerId, ReadOnlySpan<byte> payload, bool reliable)
    {
        if (!reliable)
        {
            int inFlight = System.Threading.Volatile.Read(ref _outboxUnreliable);
            if (inFlight >= OutboxUnreliableCap)
            {
                if (!_outboxShedding)
                {
                    _outboxShedding = true;
                    GD.Print($"[ServerNet] outbox at cap ({OutboxUnreliableCap} unreliable ops staged, main thread stalled?) — shedding unreliable sends until it drains");
                }
                return; // superseded by the next tick's encode — nothing to burst on resume
            }
            if (_outboxShedding && inFlight < OutboxUnreliableCap / 2)
                _outboxShedding = false;
            System.Threading.Interlocked.Increment(ref _outboxUnreliable);
        }
        byte[] buf = System.Buffers.ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.CopyTo(buf);
        _outbox.Enqueue((kind, peerId, buf, payload.Length, reliable));
    }

    /// <summary>MAIN thread: hand worker-staged ops to the Godot transport. Lock-free vs the worker
    /// (ConcurrentQueue); FIFO, so per-peer order and packet-before-disconnect both hold. Returns true when
    /// anything was actually put on the wire (the caller then flushes).</summary>
    private bool DrainOutbox()
    {
        bool any = false;
        while (_outbox.TryDequeue(out (OutKind Kind, int Peer, byte[]? Buf, int Len, bool Reliable) p))
        {
            switch (p.Kind)
            {
                case OutKind.Packet:
                    // Drop packets staged for a peer that disconnected in the marshaling window (ENet spams a
                    // native "Invalid target peer" error otherwise). _livePeerIds is main-thread-owned, same
                    // thread as here.
                    if (_livePeerIds.Contains(p.Peer))
                    {
                        _transport.Send(p.Peer, new ReadOnlySpan<byte>(p.Buf!, 0, p.Len), p.Reliable);
                        any = true;
                    }
                    break;

                case OutKind.Broadcast:
                    // No per-peer filter to apply — ENet fans a broadcast out to whoever is live at send time.
                    // Skip it entirely when nobody is connected so we don't flag a flush for a no-op.
                    if (_livePeerIds.Count > 0)
                    {
                        _transport.Broadcast(new ReadOnlySpan<byte>(p.Buf!, 0, p.Len), p.Reliable);
                        any = true;
                    }
                    break;

                case OutKind.Disconnect:
                    // Graceful (now: false) — ENet closes after the queued reject packet above has gone out.
                    if (_livePeerIds.Contains(p.Peer))
                        _transport.Disconnect(p.Peer);
                    break;
            }
            // Disconnect ops carry Reliable=false but never touched the counter (enqueued directly,
            // not via StageOutbound) — only counted unreliable Packet/Broadcast entries decrement.
            if (p.Kind != OutKind.Disconnect && !p.Reliable)
                System.Threading.Interlocked.Decrement(ref _outboxUnreliable);
            if (p.Buf is not null)
                System.Buffers.ArrayPool<byte>.Shared.Return(p.Buf);
        }
        return any;
    }

    /// <summary>Receive handshakes + input frames (fills each peer's input queue). GODOT TRANSPORT — main thread
    /// only on the threaded path.</summary>
    private void TransportReceive(float realDelta)
    {
        using (Prof.Sample("net.poll")) _transport.Poll();
        SamplePeerStats(realDelta);
    }

    // Per-peer ENet statistics (ping + packet loss), sampled on the TRANSPORT-owning thread and read by the
    // scoreboard encode. BuildScoreboard used to call _transport.RoundTripMs/PacketLoss directly, but on the
    // threaded path it runs inside the WORKER's encode — and those go through ENetMultiplayerPeer.GetPeer() +
    // ENetPacketPeer.GetStatistic(), i.e. Godot objects the main thread is concurrently polling and sending on.
    // Same cross-thread class as the FlushSounds crash, just on the read side. Sampled here instead, published
    // through a ConcurrentDictionary the encode reads. ENet's RTT/loss are its own smoothed, seconds-scale
    // estimates, so the 4 Hz sample carries the same information the per-tick live read did.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, (int PingMs, float Loss)> _peerNetStats = new();
    private int _peerNetStatsSeq;
    private const float PeerStatsIntervalSeconds = 0.25f;
    private float _peerStatsAccum = PeerStatsIntervalSeconds; // due immediately on the first poll

    /// <summary>MAIN thread (transport owner): refresh <see cref="_peerNetStats"/> on a 4 Hz cadence.</summary>
    private void SamplePeerStats(float realDelta)
    {
        _peerStatsAccum += realDelta;
        if (_peerStatsAccum < PeerStatsIntervalSeconds)
            return;
        _peerStatsAccum = 0f;

        bool changed = false;
        // _livePeerIds is this thread's own view of the connected set (maintained in the connect/disconnect
        // handlers, which fire from the Poll above).
        foreach (int id in _livePeerIds)
        {
            var next = (_transport.RoundTripMs(id), _transport.PacketLoss(id));
            if (!_peerNetStats.TryGetValue(id, out var prev) || prev != next)
            {
                _peerNetStats[id] = next;
                changed = true;
            }
        }

        if (_peerNetStats.Count != _livePeerIds.Count)
            foreach (int id in _peerNetStats.Keys)          // snapshot; only walked after a disconnect
                if (!_livePeerIds.Contains(id) && _peerNetStats.TryRemove(id, out _))
                    changed = true;
        if (changed)
            System.Threading.Interlocked.Increment(ref _peerNetStatsSeq);
    }

    /// <summary>Step the authoritative world by <paramref name="realDelta"/> + drive observer joins. PURE C# —
    /// safe on the worker. Returns the number of fixed sim ticks that ran.</summary>
    private int StepWorld(float realDelta)
    {
        // slowmo / host_timescale (DP): scale the whole sim's real→sim time mapping (default 1). Read live so it
        // toggles in-session; clamp negatives to 0 (paused). The client scales its input cadence by the SAME
        // (replicated) value so prediction stays in lockstep — the time-mapping that makes movement fps-independent.
        _world.Simulation.TimeScale = ResolveSlowmo(_world.Services.Cvars);
        _movementClock += Math.Max(0f, realDelta) * (double)_world.Simulation.TimeScale;

        // DP overload semantics (frametime parity audit 2026-07-11), read live for in-session A/B:
        //   sv_overload_timedrop 1 (default) — cap the owed-tick backlog at DP's 0.1 s and SHED the excess
        //     (sv_main.c:2604 / perf_acc_lost): sustained overload becomes brief uniform slow-motion instead of
        //     burst catch-up ticks spiking the already-slow frames (the r16 cost-wave oscillator). 0 = legacy
        //     preserve-and-burst (spiral guard only).
        //   sv_catchup_wallbudget_ms (default 0 = off) — stop starting catch-up ticks once a frame has spent this
        //     much wall time ticking (DP aborttime, sv_main.c:2676; the first owed tick always runs). Kept as an
        //     opt-in knob: the 2026-07-11 playtest found no felt benefit and timedrop + the soft cap already
        //     bound catch-up cost.
        var cv = _world.Services.Cvars;
        // DP sys_ticrate, read live per host frame exactly like DP's host loop (sv.frametime = sys_ticrate):
        // a console change retunes the next tick. Unset/0 falls back to the engine default (the setter clamps).
        float ticrate = cv.GetFloat("sys_ticrate");
        _world.Simulation.TickSeconds = ticrate > 0f ? ticrate : VortexArena.Engine.Simulation.SimulationLoop.TicRate;
        _world.RefreshZeroInput();   // the default InputProvider's shared zero input follows the live tick too
        // The engine keeps wall-clock APIs out of the sim source (DeterminismTests) — the host injects the clock.
        _world.Simulation.WallClock ??= static () =>
            System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency; // capture-audit: live sim backlog pacing; a capture steps the replay playhead by the drive's fixed step
        _world.Simulation.BacklogDropSeconds =
            (string.IsNullOrWhiteSpace(cv.GetString("sv_overload_timedrop")) || cv.GetFloat("sv_overload_timedrop") != 0f)
                ? 0.1f : 0f;
        string budgetMs = cv.GetString("sv_catchup_wallbudget_ms");
        // [T65] Never under video capture: a wall-clock cap on catch-up ticks would make how many ticks a frame runs
        // depend on the machine's speed (PresentationDeterminism).
        _world.Simulation.CatchupWallBudgetSeconds = VortexArena.Common.Presentation.PresentationDeterminism.Active ? 0f
            : (string.IsNullOrWhiteSpace(budgetMs) ? 0f : MathF.Max(0f, cv.GetFloat("sv_catchup_wallbudget_ms"))) / 1000f;

        // The world runs its fixed ticks, pulling each client's queued input via ProvideInput and firing
        // effect/notification emissions into our sinks. ticksRan == 0 when the host renders faster than 72 Hz.
        int ticksRan = _world.Frame(realDelta);
        LastTicksRan = ticksRan; // exposed for the cl_motion_trace diagnostic (r16 rubberband hunt)
        Prof.Mark("ticks", ticksRan); // >1 ⇒ a server.tick spike is catch-up amortizing a prior stall, not new work

        // Observer/join lifecycle: a human connects as an OBSERVER (ClientConnect → TRANSMUTE(Observer)) and only
        // enters the match via Join — on +jump/+attack or the delayed autojoin. The headless world doesn't drive
        // this on the real-client path, so we run it here per accepted peer from its last input. (Bots autojoin.)
        // [T63] Suppressed in replay mode: a demo viewer must STAY a free-flying observer — +attack there means
        // "cycle spectate target", never "join the (recorded) match".
        if (ReplaySource is null)
        {
            // WS1 per-tick gating: this MUTATES the world (join → spawn), and StepWorld no longer runs under one big
            // gate hold — take a short hold of its own when threaded (null gate = unthreaded, lock-free as before).
            if (_simGate is { } g)
                lock (g) DriveObserverJoins();
            else
                DriveObserverJoins();
        }
        else
            DriveReplayFollowButtons(); // [T78 recorder gaps] +attack / +attack2 cycle the followed recorded player
        return ticksRan;
    }

    /// <summary>Read the live <c>slowmo</c> time scale (DP host_timescale), default 1 when unset, clamped to &gt;= 0
    /// (0 = paused). Shared by the server tick (<see cref="StepWorld"/>) and exposed so the client scales its input
    /// cadence by the same value.</summary>
    internal static float ResolveSlowmo(VortexArena.Common.Services.ICvarService cv)
    {
        string s = cv.GetString("slowmo");
        if (string.IsNullOrWhiteSpace(s)) return 1f;
        float v = cv.GetFloat("slowmo");
        return v < 0f ? 0f : v;
    }

    /// <summary>Encode + queue one game-state update per peer: the snapshot, the per-peer side channels, and
    /// the event bundles. READS WORLD STATE — call only on the thread that owns the world at the time (the
    /// main thread on the unthreaded path; the WORKER, under its gate hold, on the threaded path — WS1 stage 1).
    /// All sends route through <see cref="SendPacket"/>, which stages to the outbox on the worker.</summary>
    private void EncodeGameState()
    {
        SendMapPortals();
        BroadcastSnapshots();
        SendChangedServerFlags();
        SendChangedWeather();
        SendChangedWeaponBalance();
        SendChangedMovementMutators();
        SendDamageNumbers();
        SendScoreboardIgnores();
        SendMinigameState(); // [T38] push per-peer minigame session snapshots (reliable channel)
        SendMatchState();    // global match clock (GAMESTARTTIME/TIMELIMIT/warmup) → TIMER panel
        SendVotes();         // the running vote and the vote menu
        SendMapVote();       // per-peer end-of-match map/gametype ballot (QC ENT_CLIENT_MAPVOTE) → MapVotePanel
        SendWaypoints(); // per-peer waypoint sprites (CTF flags + player pings…) → 3D markers + radar icons
        SendOnslaughtDestruction();
        SendModeHud();      // Race/CTS timer + splits + records, Assault role → the player and their spectators
        SendWarpzoneCameraPoses();
        SendRadarLinks(); // Onslaught control-point/generator connection lines (QC ENT_CLIENT_RADARLINK) → radar
        SendItemsTime(); // per-peer item respawn-time table (QC itemstime IT_Write) → ItemsTimePanel countdowns
        FlushEventBundles();
    }

    /// <summary>Broadcast the snapshot (when the world advanced) + master-server pump + flush. GODOT TRANSPORT —
    /// unthreaded path only (the threaded path splits this: worker encodes in StepSimThreaded, main sends in
    /// PumpTransportThreaded). Reads world state.</summary>
    private void TransportSend(float realDelta, bool worldAdvanced)
    {
        // Send one snapshot per client + the shared event bundles, but ONLY when the world actually advanced.
        // The sim is a fixed 72 Hz accumulator, so when the render rate outruns it many frames run 0 ticks and
        // the world is identical to the last broadcast: re-encoding a duplicate snapshot per peer is pure waste.
        // Sending at the sim rate (DP networks at sys_ticrate, not the render rate) also lets a 0-tick frame
        // after a hitch recover a frame sooner. Events/minigame state are only produced inside a tick.
        bool pushedSlowmo = false;
        using (Prof.Sample("net.send"))
        {
            if (worldAdvanced)
                EncodeGameState();
            else if (_world.Simulation.TimeScale != _lastSentTimeScale)
            {
                SendMatchState();
                pushedSlowmo = true;
            }
        }

        // Master-server registration: answer browser probes + re-heartbeat periodically. Variance program WS4:
        // not every render frame — at 144+ fps ~2/3 of frames run 0 ticks and polling the master socket on each
        // was pure per-frame overhead. Pump on tick frames, with a 0.25s wall fallback so probes still get
        // answered while the sim is paused (autopause/slowmo 0). The ACCUMULATED delta is passed through so the
        // ~180s heartbeat keeps wall time across skipped frames.
        _masterPollAccum += realDelta;
        if (worldAdvanced || _masterPollAccum >= 0.25f)
        {
            PumpMasterServer(_masterPollAccum);
            _masterPollAccum = 0f;
        }

        // Flush: push the snapshots/bundles queued above onto the wire NOW (send-only) instead of letting them
        // wait for the next Poll(). On the in-process listen loop the client's Poll() later this SAME frame then
        // receives the snapshot, so the fire/knockback the server just simulated reconciles a render-frame sooner.
        // Variance program WS4: only on tick frames — snapshots/bundles are only queued when the world advanced,
        // so a 0-tick flush had nothing to push; the rare 0-tick queued reply (a handshake accept from this
        // frame's TransportReceive) departs on the NEXT frame's Poll (enet service sends too) — ≤1 render frame.
        if (worldAdvanced || pushedSlowmo)
            using (Prof.Sample("net.flush")) _transport.Flush();
    }

    /// <summary>
    /// Drive the observer→join lifecycle for each accepted human peer (server/client.qc ObserverOrSpectatorThink
    /// + the PlayerPreThink delayed autojoin). Reads the peer's last applied input for the +jump/+attack join
    /// edge and runs <see cref="ClientManager.ObserverOrSpectatorThink"/> (which also handles the ~1s delayed
    /// autojoin). A bot never reaches here (it joins at connect).
    ///
    /// T44 (spectator free-flight): an observer is no longer frozen here. In QC the per-client move tick
    /// (<c>sys_phys_update</c>) runs for EVERY IS_CLIENT — players AND spectators — and a spectator has
    /// MOVETYPE_NOCLIP/FLY so it FLIES (the fly branch, scaled by STAT(SPECTATORSPEED)). Zeroing the velocity
    /// each frame would defeat that. The observer reaches <c>Movement.Move</c> via the OnClientMove observer
    /// gate (see T44's gameWorldWiring seam) and its speed is driven by the spectator-speed ladder in
    /// <c>PlayerPhysics.SpectatorControl</c>.
    /// </summary>
    private void DriveObserverJoins()
    {
        foreach (PeerState st in _peers.Values)
        {
            var presses = st.SpectatorButtons.Take();
            int step = st.FollowStep;
            st.FollowStep = 0;
            if (!st.Accepted || st.Rejected || st.Player is not { IsObserver: true } observer)
                continue;
            // A REQUIRED mod (sv_mod_required 1): the client watches until it is running the mod. For an
            // optional mod MayPlay is true from the moment the offer is made, so this never holds anyone.
            if (!ModAllowsPlay(st))
                continue;

            var buttons = st.HasLast ? st.Last.TypedButtons : InputButtons.None;
            bool jump = (buttons & InputButtons.Jump) != 0;
            bool attack = (buttons & InputButtons.Attack) != 0;
            bool attack2 = (buttons & InputButtons.Attack2) != 0;
            if (!_world.Clients.ObserverOrSpectatorThink(observer, jump, attack, attack2, step, presses) && st.MustPlay)
            {
                // The roster has released the seat. Stop sending snapshots during the rejection linger.
                st.Accepted = false;
                RejectAndDropLater(st.PeerId, "Could not join the match. This server does not accept spectators.");
            }
        }
    }

    // Record fresh commands only. A later movement sample in the same batch must not
    // erase a wheel tick, and replaying the last command on starvation must not repeat it.
    private static void CaptureFollowStep(PeerState st, Player player, ref InputCommand cmd)
    {
        if (!player.IsObserver) return;
        st.SpectatorButtons.Capture((cmd.TypedButtons & InputButtons.Attack) != 0,
            (cmd.TypedButtons & InputButtons.Attack2) != 0);
        int step = player.Spectatee is null ? 0 : SpectatorRules.FollowStep(cmd.Impulse);
        if (step != 0)
            cmd.Impulse = 0; // consumed here, not a change to flight speed
        if ((cmd.TypedButtons & InputButtons.SpectatePrevious) != 0)
            step = -1;
        if (step != 0)
            st.FollowStep = step;
    }

    // =====================================================================================
    //  Master server (server browser): heartbeat to the master + answer getinfo probes
    // =====================================================================================

    /// <summary>
    /// Register this server with the given master(s) (DP <c>sv_masterextra*</c>) so it appears in the internet
    /// server browser. Resolves each <c>host:port</c> once, sends an immediate heartbeat, and answers clients'
    /// <c>getinfo</c> probes with this server's infostring. Call after <see cref="Start"/>; silently skips an
    /// address that can't be resolved.
    /// </summary>
    /// <summary>
    /// Make this server discoverable on the LAN: bind the out-of-band <c>getinfo</c> answerer to a well-known
    /// port NEXT TO the game port so browser broadcasts reach it. DP answers OOB probes on the game socket
    /// itself, but our game socket is ENet (it drops raw OOB datagrams), so the discovery socket lives on the
    /// first free port in <c>[gamePort+1 .. gamePort+8]</c> — the browser sweeps that small range and the
    /// <c>infoResponse</c> carries the real game <c>port</c> to connect to (<see cref="BuildServerInfo"/>).
    /// Safe to call when every candidate port is taken (discovery is then simply off, logged).
    /// </summary>
    public void EnableLanDiscovery(int gamePort)
    {
        if (_master is not null)
            return; // already discoverable (EnableMasterServer bound a link)
        if (VortexArena.Common.HostThreads.Browser) return; // no UDP sockets
        for (int candidate = gamePort + 1; candidate <= gamePort + 8; candidate++)
        {
            try
            {
                _master = new MasterServerLink(candidate);
                // The challenge is echoed: the browser matches on it, and Conductor lists nothing whose reply
                // lacks it (announce-v1 §4).
                _master.GetInfoRequested += (from, challenge) => _master!.SendInfoResponse(from, BuildServerInfo(gamePort), challenge);
                WireRcon(candidate); // DS-6: rcon rides the same OOB socket
                GD.Print($"[ServerNet] LAN discovery: answering getinfo on UDP {candidate} (game port {gamePort}).");
                return;
            }
            catch (System.Net.Sockets.SocketException)
            {
                // port taken (another local server's discovery socket) — try the next one
            }
        }
        GD.Print($"[ServerNet] LAN discovery unavailable: UDP {gamePort + 1}..{gamePort + 8} all in use.");
    }

    public void EnableMasterServer(IEnumerable<string> masters, int port)
    {
        if (VortexArena.Common.HostThreads.Browser) return; // no UDP sockets
        bool freshLink = _master is null;
        _master ??= new MasterServerLink();
        if (freshLink)
        {
            _master.GetInfoRequested += (from, challenge) => _master!.SendInfoResponse(from, BuildServerInfo(port), challenge);
            WireRcon(_master.LocalEndPoint.Port); // DS-6: only wire once per link (EnableLanDiscovery may have already)
        }
        foreach (string addr in masters)
        {
            if (TryResolve(addr, out IPEndPoint? ep))
                _masters.Add(ep!);
        }
        _heartbeatAccum = HeartbeatInterval; // heartbeat on the next Tick
        GD.Print($"[ServerNet] master-server registration enabled for {_masters.Count} master(s).");
    }

    /// <summary>
    /// DS-7: start the modern announce lane — periodic <c>POST {sv_master_url}/api/v1/announce</c> so this
    /// server appears in the Conductor directory. Purely additive to <see cref="EnableMasterServer"/>: the
    /// classic dpmaster heartbeat, <c>MasterServerProtocol</c> and the <c>getinfo</c> responder are untouched.
    ///
    /// That responder is the reason this needs no new listener and no new open port. The master verifies a
    /// claimed endpoint by sending it a classic UDP <c>getinfo</c> challenge and waiting for the matching
    /// <c>infoResponse</c> — the same answerer <see cref="EnableLanDiscovery"/> already bound. Announcing an
    /// endpoint you do not own therefore gets you nothing: the challenge goes to the real host, not to you.
    ///
    /// Costs nothing when <c>sv_public</c> is 0. The announce is itself the disclosure, so a private server
    /// does not send one, and <see cref="MasterAnnounce.Tick"/> bails before it touches the network.
    /// </summary>
    public void EnableMasterAnnounce(int gamePort)
    {
        if (_announce is not null || VortexArena.Common.HostThreads.Browser)
            return;

        _announce = new MasterAnnounce(() => BuildAnnounceSnapshot(gamePort), msg => GD.Print($"[announce] {msg}"));

        // Map catalog §10: `sv_master_catalog_refresh` after the operator dropped a .pk3 into the data dir.
        // Runs on this thread (console / rcon dispatch) and returns immediately — the rescan it starts is on
        // the announce lane's own worker, because hashing a few hundred packages here would stall the world
        // for as long as it takes to read them.
        _world.Commands.MasterCatalogRefreshHandler = _catalogRefreshHook = () => _announce!.RefreshCatalog() switch
        {
            CatalogRefresh.Started => "rebuilding the map catalog in the background",
            CatalogRefresh.AlreadyRunning => "map catalog rebuild already in progress",
            _ => "this server does not report a map catalog (sv_master_catalog 0, or no content mounted)",
        };

        // `fs_rescan` changes the mounted packages, so the pool this server reports has changed too. Without
        // this the catalog kept describing the old pool until the next map change rebuilt this ServerNet.
        Menu.MenuState.ContentRescanned += OnContentRescanned;

        // A map change reboots the listen server onto the new map (NetGame.StartListenServer via
        // Shell's MapChangeRequested handler), so a fresh ServerNet coming up on a map IS the map-change
        // path — the same reason EnableMasterServer arms an immediate dpmaster heartbeat right above.
        OnMapChanged();
    }

    private void OnContentRescanned()
    {
        _announce?.RequestCatalogRefresh();
        _mapPackageRefreshRequested = true;
    }

    /// <summary>DS-7: re-announce at the next pump instead of waiting out the 180 s cadence, per the protocol's
    /// freshness contract (a listing showing the previous map is worse than a listing a few seconds late).
    /// Called when this server comes up on a map; harmless when the modern lane is off.</summary>
    public void OnMapChanged() => _announce?.OnMapChanged();

    /// <summary>
    /// Sample everything the announce needs, on the thread that owns the world. Called from
    /// <see cref="MasterAnnounce.Tick"/>, which runs inside <see cref="PumpMasterServer"/> — the same place
    /// and the same threading assumption as <see cref="BuildServerInfo"/>. The worker that does the HTTP never
    /// reaches back into live server state; it only gets this value.
    /// </summary>
    private MasterAnnounce.AnnounceSnapshot BuildAnnounceSnapshot(int port)
    {
        VortexArena.Common.Services.ICvarService cv = _world.Services.Cvars;

        // The offer rides along only when a runner told us its key. conductor_control 1 on a box with no
        // runner beside it omits BOTH fields rather than sending a claim nothing can prove — and sending
        // available_for_control with no fingerprint would fail validation and cost us the whole listing,
        // turning a harmless misconfiguration into a delisting.
        string fingerprint = cv.GetString("conductor_control_key") ?? "";
        bool offerControl = cv.GetFloat("conductor_control") == 1f
                            && Conductor.Protocol.AnnounceValidation.IsHexSha256(fingerprint);

        // Self-hosters point sv_master_url at their own deployment; unset falls back to the one address the
        // protocol itself names, so an operator never has to know it to be listed.
        string masterUrl = cv.GetString("sv_master_url");
        if (string.IsNullOrWhiteSpace(masterUrl))
            masterUrl = Conductor.Protocol.AnnounceProtocol.DefaultMasterUrl;

        // Map catalog §10. The package list is sampled HERE, on the world's thread, for the same reason
        // everything else in this snapshot is: the scan worker must never reach into live state. It is a few
        // dozen strings, and the expensive part — reading and hashing what they point at — is what the worker
        // then does with them.
        // Null when there is no mounted content at all, and that is NOT the same as an empty pool: §3 says
        // absence means "does not report a catalog", and reporting zero packages because we could not look
        // is precisely the claim it tells the master not to render.
        IReadOnlyList<string>? packages =
            cv.GetFloat("sv_master_catalog") == 1f ? MountedPackagePaths() : null;
        bool reportCatalog = packages is not null;

        string addressOverride = cv.GetString("sv_master_address_override")?.Trim() ?? "";
        string qcStatus = BuildQcStatus();
        bool pure = !PrettyMutatorsPresent();
        int freeSlots = _world.FreeSlotsForStatus();
        int serverFlags = (int)cv.GetFloat("serverflags");
        IReadOnlyList<Conductor.Protocol.ServerPlayer> playerList = BuildAnnouncePlayerList();

        string? relayAddress = null;
        string? relayOf = null;
        int? relayDelaySeconds = null;
        string svRelay = cv.GetString("sv_relay_address");
        if (!string.IsNullOrWhiteSpace(svRelay) || RelayInfo is not null)
        {
            var relayInfo = new Dictionary<string, string>();
            AddRelayServerInfo(relayInfo);
            if (relayInfo.TryGetValue("vx_relay", out string? ra) && !string.IsNullOrWhiteSpace(ra))
                relayAddress = ra.Trim();
            if (relayInfo.TryGetValue("vx_relay_of", out string? ro) && !string.IsNullOrWhiteSpace(ro))
                relayOf = ro.Trim();
            if (relayInfo.TryGetValue("vx_relay_delay", out string? rd) && int.TryParse(rd, out int delay) && delay >= 0)
                relayDelaySeconds = delay;
        }

        return new MasterAnnounce.AnnounceSnapshot(
            MasterUrl: masterUrl,
            Port: port,
            Hostname: _serverName,
            Map: cv.GetString("mapname"),
            Gametype: _world.GameType?.RegistryName ?? "dm",
            // Humans and bots counted apart, so a bot-filled server does not read as a populated one in the
            // browser's notempty filter. _byPlayer holds the peer-backed players, i.e. the humans.
            Players: _byPlayer.Count,
            Bots: _world.Clients.BotCount,
            MaxPlayers: cv.GetFloat("g_maxplayers") > 0 ? (int)cv.GetFloat("g_maxplayers") : _maxClients,
            GameVersion: GameVersion,
            // The same build-parity hash the handshake rejects a mismatched client on, and the same value the
            // classic infostring carries as "protocol". Reinterpreted, not converted: both ends only ever
            // compare it for equality, so the sign bit is meaningless and wrapping is the correct cast.
            NetProtocol: unchecked((int)NetProtocol.BuildParity()),
            Mutators: ActiveMutatorNames(),
            SvPublic: (int)cv.GetFloat("sv_public"),
            // [T80] sv_password: the browser shows a lock and the player knows to set `password` first.
            PasswordProtected: cv.GetString("sv_password").Length > 0,
            AvailableForControl: offerControl,
            ControlKeyFingerprint: offerControl ? fingerprint : null,
            ReportCatalog: reportCatalog,
            PackagePaths: packages ?? System.Array.Empty<string>(),
            CatalogDownloadUrl: cv.GetString("sv_master_catalog_url"),
            // announce-v1 §3 query_port: the game socket is ENet and drops the master's getinfo challenge,
            // so the challenge has to go to the out-of-band socket EnableLanDiscovery bound beside it. Null
            // when none bound (all eight candidates taken): nothing here could answer the challenge anyway.
            QueryPort: _master?.LocalEndPoint.Port,
            AddressOverride: addressOverride.Length > 0 ? addressOverride : null,
            Game: "vortex",
            ModName: GameIdentity.Name,
            Pure: pure,
            FreeSlots: freeSlots,
            ServerFlags: serverFlags,
            QcStatus: qcStatus,
            PlayerList: playerList,
            RelayAddress: relayAddress,
            RelayOf: relayOf,
            RelayDelaySeconds: relayDelaySeconds);
    }

    private IReadOnlyList<Conductor.Protocol.ServerPlayer> BuildAnnouncePlayerList()
    {
        const int maxPlayers = 64;
        var list = new List<Conductor.Protocol.ServerPlayer>();

        foreach (KeyValuePair<Player, PeerState> kv in _byPlayer)
        {
            if (list.Count >= maxPlayers)
                break;
            Player p = kv.Key;
            PeerState st = kv.Value;
            int transportPing = _peerNetStats.TryGetValue(st.PeerId, out var ns) ? ns.PingMs : -1;
            int effectivePing = VortexArena.Net.ScoreboardBlock.EffectivePingMs(transportPing, st.HasRtt, st.MeasuredRtt);
            int? pingMs = effectivePing >= 0 ? effectivePing : null;
            list.Add(new Conductor.Protocol.ServerPlayer
            {
                Name = SanitizeAnnouncePlayerName(p.NetName, isBot: false),
                Score = p.ScoreFrags,
                Team = (int)p.Team,
                Ping = pingMs,
                Bot = false,
            });
        }

        if (list.Count < maxPlayers)
        {
            foreach (Player p in _world.Clients.Players)
            {
                if (list.Count >= maxPlayers)
                    break;
                if (!p.IsBot)
                    continue;
                list.Add(new Conductor.Protocol.ServerPlayer
                {
                    Name = SanitizeAnnouncePlayerName(p.NetName, isBot: true),
                    Score = p.ScoreFrags,
                    Team = (int)p.Team,
                    Bot = true,
                });
            }
        }

        return list;
    }

    private static string SanitizeAnnouncePlayerName(string? rawName, bool isBot)
    {
        string clean = Conductor.Protocol.AnnounceValidation.Sanitize(rawName ?? "");
        if (clean.Length == 0)
            return isBot ? "Bot" : "Player";
        return clean.Length > 64 ? clean[..64] : clean;
    }

    private static bool PrettyMutatorsPresent()
        => MutatorActivation.BuildMutatorsPrettyString("").Length > 0;

    /// <summary>
    /// The <c>.pk3</c> files this server actually has loaded, for the map catalog (map-catalog-v1 §10).
    ///
    /// Taken from the VFS's own mount list rather than by re-globbing the data directory, so the catalog
    /// describes what the server is serving instead of a second opinion about where content lives. A pack
    /// that failed to mount (corrupt, locked) is not in this list and is not reported, which is the right
    /// answer: a player who downloaded it could not join with it either.
    ///
    /// <c>.pk3dir</c> mounts and the gamedir itself are excluded because §10 is about files that can be
    /// hashed and fetched by hash, and a directory is neither.
    ///
    /// <para>Null when nothing is mounted at all — a bare test host, or a data dir that failed to mount.
    /// The caller turns that into "no catalog reported" rather than into an empty pool.</para>
    /// </summary>
    private static IReadOnlyList<string>? MountedPackagePaths()
    {
        if (Menu.MenuState.Vfs is not { } vfs)
            return null;

        var paths = new List<string>();
        foreach (string mount in vfs.MountedPaths)
        {
            if (mount.EndsWith(".pk3", System.StringComparison.OrdinalIgnoreCase) && System.IO.File.Exists(mount))
                paths.Add(mount);
        }
        return paths;
    }

    /// <summary>The active mutators as wire tokens (QC <c>BuildMutatorsString</c> — the machine-readable list,
    /// not the ", Blood loss" pretty labels the infostring's "modifications" key carries).</summary>
    private static List<string> ActiveMutatorNames()
    {
        var names = new List<string>();
        foreach (string token in MutatorActivation.BuildMutatorsString("").Split(':',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            names.Add(token);
        return names;
    }

    /// <summary>What this build calls itself to the master — see <see cref="VortexArena.Common.BuildInfo"/>,
    /// which is also what seeds the <c>g_vortexversion</c> cvar and the classic <c>qcstatus</c> version
    /// token, so every lane reports the same string.</summary>
    private static readonly string GameVersion = VortexArena.Common.BuildInfo.Version;

    /// <summary>
    /// DS-6: stand up the rcon authenticator on the OOB socket bound at <paramref name="oobPort"/>. Reads the
    /// <c>rcon_*</c> cvars live (a console/server.cfg change applies to the next packet); an empty
    /// <c>rcon_password</c> keeps rcon OFF. Authenticated commands run on the server-console path
    /// (<c>isServerConsole:true</c> — full admin privilege) and the console output is sent back as the DP rcon
    /// print reply. Runs on the master-pump thread; on the headless dedicated host that is the (single) main
    /// thread, so executing against the world is safe — the same assumption the rest of the unthreaded pump makes.
    /// </summary>
    private void WireRcon(int oobPort)
    {
        if (_master is null || _rcon is not null)
            return;

        var cvars = _world.Services.Cvars;
        _rcon = new RconServer(() => new RconConfig
        {
            Password = cvars.GetString("rcon_password") ?? "",
            SecureLevel = (int)cvars.GetFloat("rcon_secure"),
            MaxTimeDiffSeconds = cvars.GetFloat("rcon_secure_maxdiff") is float md and > 0f ? (int)md : 5,
            ChallengeTimeoutSeconds = cvars.GetFloat("rcon_secure_challengetimeout") is float ct and > 0f ? ct : 5.0,
        });

        _master.RconReceived += (from, body) =>
        {
            bool isLocal = IPAddress.IsLoopback(from.Address);
            RconServer.Result result = _rcon!.Handle(from, body, isLocal,
                execute: cmd =>
                {
                    // Audit EVERY authenticated rcon command with its source (DP logs the same). Runs before the
                    // command so a command that quits/rehosts is still attributed.
                    string audit = Commands.IsMatrixTokenCommand(cmd) ? "mx token [redacted]" : cmd;
                    GD.Print($"[rcon] {from.Address}: {audit}");
                    return _world.Commands.Execute(cmd, isServerConsole: true, caller: null).Output;
                },
                send: pkt => _master!.SendRaw(from, pkt));

            if (result is RconServer.Result.Denied or RconServer.Result.RateLimited)
                GD.Print($"[rcon] {result} from {from.Address}");
        };

        // Only announce rcon when it's actually enabled (a password is set) — else it's silently off.
        if (!string.IsNullOrEmpty(cvars.GetString("rcon_password")))
            GD.Print($"[ServerNet] rcon enabled on UDP {oobPort} (rcon_secure {(int)cvars.GetFloat("rcon_secure")}).");
    }

    private void PumpMasterServer(float realDelta)
    {
        // DS-7: the modern lane is driven from the same place as the classic heartbeat, and BEFORE the
        // _master guard — LAN discovery can fail to bind (all eight candidate ports taken) and leave _master
        // null on a server that still has every reason to announce over HTTPS.
        _announce?.Tick();

        if (_master is null)
            return;
        _master.Poll(); // answer any getinfo probes (the event handler replies)

        _heartbeatAccum += realDelta;
        if (_heartbeatAccum >= HeartbeatInterval)
        {
            _heartbeatAccum = 0f;
            foreach (IPEndPoint m in _masters)
                _master.SendHeartbeat(m);
        }
    }

    /// <summary>The DP infostring a browser sees: hostname, map, gametype, player counts, protocol parity.</summary>
    /// <summary>
    /// The infostring key a VortexArena server tags its <c>getinfo</c> reply with; its value is
    /// <see cref="NetProtocol.BuildParity"/>. Read by the server browser (<c>ServerEntry.IsVortexArena</c>)
    /// to tell a joinable host from the Xonotic/Darkplaces servers the shared masters also return.
    /// </summary>
    public const string VortexServerKey = "vortexarena";

    private Dictionary<string, string> BuildServerInfo(int port)
    {
        // QC server/client.qc:1107 MUTATOR_CALLHOOK(BuildMutatorsPrettyString, ""): accumulate each active
        // mutator's ", Token" pretty label, then strip the leading ", " (QC substring(s, 2, strlen(s)-2)).
        // Appended as the "modifications" key so the server browser / welcome screen can surface it.
        string prettyMutators = MutatorActivation.BuildMutatorsPrettyString("");
        if (prettyMutators.StartsWith(", ", StringComparison.Ordinal))
            prettyMutators = prettyMutators.Substring(2);

        int botCount = _world.Clients.BotCount;
        var info = new Dictionary<string, string>
        {
            ["hostname"] = _serverName,
            ["mapname"] = _world.Services.Cvars.GetString("mapname"),
            ["gametype"] = _world.GameType?.RegistryName ?? "dm",
            ["clients"] = (_byPlayer.Count + botCount).ToString(),
            ["bots"] = botCount.ToString(),
            // DP reports svs.maxclients here. g_maxplayers, when an operator sets it, is the tighter GAMEPLAY cap
            // and is what a browser should show; otherwise the server's slot count (`maxplayers`, adopted at
            // start) is the real number of slots — not a transport detail any more.
            ["sv_maxclients"] = _world.Services.Cvars.GetFloat("g_maxplayers") > 0
                ? _world.Services.Cvars.GetString("g_maxplayers")
                : _maxClients.ToString(),
            ["protocol"] = NetProtocol.BuildParity().ToString(),
            ["port"] = port.ToString(),
            // dpmaster indexes servers by this, so it is what decides which list a host appears in. Vortex
            // is its own game (see GameIdentity): a host of ours listed among Xonotic's would be an entry no
            // Xonotic client can join. The BROWSER still asks for Xonotic servers as well — that is a
            // separate, deliberate choice on the query side.
            ["gamename"] = GameIdentity.Name,
            // The one key that says "this host speaks the VortexArena wire protocol". It exists because the
            // browser queries the stock Xonotic masters, so nearly every row in the list is a Darkplaces
            // server this client cannot talk to at all — and there is otherwise nothing in a getinfo reply
            // that reliably separates the two: matching on the ABSENCE of some Darkplaces key would be a
            // guess that silently starts blocking real servers the day Darkplaces adds or drops one, and
            // `gamename` alone cannot be trusted for it either — a Darkplaces server can report any string
            // it likes. The value is the build-parity hash, so a client can also tell a VortexArena server
            // of a DIFFERENT build from one it can actually join.
            [VortexServerKey] = NetProtocol.BuildParity().ToString(),
        };
        // QC WriteString(msg_type, modifications) — only include the field when there are active mutators.
        if (prettyMutators.Length > 0)
            info["modifications"] = prettyMutators;

        AddRelayServerInfo(info); // [T80] vx_relay (and a relay host's own keys) for the server browser
        info["qcstatus"] = BuildQcStatus();
        return info;
    }

    /// <summary>
    /// The <c>qcstatus</c> infostring key — the compact status line every Xonotic server publishes and the
    /// server browser reads for everything the plain keys don't carry: which category the server sorts under,
    /// whether it is running stock settings, how many slots the gamecode will actually let you play in, and
    /// which feature flags it has. Format and token order are
    /// <c>WinningConditionHelper</c>'s (qcsrc/server/scores.qc:452):
    /// <code>gametype:version:P&lt;purechanges&gt;:S&lt;freeslots&gt;:F&lt;serverflags&gt;:M&lt;modname&gt;::&lt;score labels&gt;</code>
    ///
    /// <para>Without this the browser sees no mod name at all, which — per <c>CategoryForEntry</c> — means
    /// "a server too old to report one", and every VortexArena host would be filed under Modified Servers.</para>
    ///
    /// <para>The score-label block after the double colon is what the scoreboard-preview part of the QC status
    /// uses; nothing in the browser reads it, so it is left empty rather than fabricated.</para>
    /// </summary>
    private string BuildQcStatus()
    {
        VortexArena.Common.Services.ICvarService cv = _world.Services.Cvars;
        string gametype = _world.GameType?.RegistryName ?? "dm";
        // Token 1 is the version an operator sees in the browser's Server Info. Read through the cvar so a
        // host can override what it publishes, but fall back to the build string rather than shipping the
        // empty token upstream's absent g_xonoticversion used to produce. Sanitized because a ':' here would
        // be read as the start of the next qcstatus field.
        string version = cv.GetString("g_vortexversion");
        version = string.IsNullOrWhiteSpace(version)
            ? GameVersion
            : VortexArena.Common.BuildInfo.Sanitize(version);

        // QC nJoinAllowed(NULL) (client.qc:2171-2210) — the gamecode owns this number, because it is the only
        // side that can see the whole roster: bots occupy player slots, and the fill-only ones hand them back to
        // an arriving human. Counting `_maxClients - _byPlayer.Count` here (peers only) used to advertise a
        // bot-packed server as wide open.
        int freeSlots = _world.FreeSlotsForStatus();

        // "purechanges": how far the server has been moved off stock settings. The port has no cvar-change
        // ledger of its own yet, so report the honest lower bound of 0 ("official settings") only when nothing
        // has activated a mutator — a mutator IS a settings change, and claiming purity there would put a
        // green "stock" tick on a server that isn't one.
        int pureChanges = PrettyMutatorsPresent() ? 1 : 0;

        // The M token is the mod name. Reporting "Vortex" rather than "Xonotic" keeps it consistent with the
        // gamename above — and the browser's category table has a matching arm for it, so a Vortex host files
        // under Normal Servers instead of being read as somebody's modified Xonotic (see
        // ServerListInfo.CategoryForEntry, which notes this as its one deliberate divergence from Base).
        return $"{gametype}:{version}:P{pureChanges}:S{freeSlots}:F{(int)cv.GetFloat("serverflags")}:M{GameIdentity.Name}::";
    }

    // The heartbeat socket is IPv4, so an IPv6-only master is skipped here, once, rather than handed to the
    // heartbeat loop, where the send would throw on every tick (MasterAddress has the why).
    private static bool TryResolve(string hostPort, out IPEndPoint? ep)
    {
        if (MasterAddress.TryResolve(hostPort, allowIPv6: false, out ep, out string? problem))
            return true;
        GD.PrintErr($"[ServerNet] master '{hostPort}' skipped: {problem}");
        return false;
    }

    // =====================================================================================
    //  Connection lifecycle
    // =====================================================================================

    // ---- WS1 stage 2: inbound marshaling (threaded path) -----------------------------------------------
    // Transport events fire on MAIN (Godot ENet is polled there), but their handlers mutate peers/world — the
    // reason main used to take the sim gate to receive, and so could stall behind a mid-flight worker tick.
    // Now, when threaded, the events just enqueue here (the payload byte[] is already an owned copy from
    // GetPacket) and the WORKER processes them at the top of its next step, in arrival order (one queue keeps
    // connect → handshake → input ordering). Replies those handlers send route through SendPacket, which is
    // already worker-aware (stage 1). Unthreaded: handlers run inline exactly as before.
    private enum InboundKind : byte { Packet, Connected, Disconnected }
    private readonly System.Collections.Concurrent.ConcurrentQueue<(InboundKind Kind, int Peer, int Channel, byte[]? Data, int Length, string? Address)> _inboundNet = new();

    // MAIN-thread-owned view of which ENet peer ids are currently live — maintained in the connect/disconnect
    // handlers (which always fire on main, BEFORE marshaling), consumed by DrainOutbox to drop worker-staged
    // packets addressed to a peer that disconnected in the marshaling window (ENet rejects the target with a
    // native "Invalid target peer" error spam otherwise — caught by the 2026-07-11 two-instance test).
    private readonly HashSet<int> _livePeerIds = new();

    private bool MarshalInbound => _simGate is not null && !OnSimWorker;

    private void OnPeerConnected(int peerId)
    {
        _livePeerIds.Add(peerId); // main-thread view for the outbox drain filter
        string address = _transport.RemoteAddress(peerId);
        if (MarshalInbound) { _inboundNet.Enqueue((InboundKind.Connected, peerId, 0, null, 0, address)); return; }
        OnPeerConnectedCore(peerId, address);
    }

    private void OnPeerConnectedCore(int peerId, string address)
    {
        // ENet-level connect only — we wait for the client's HandshakeRequest (build-parity) before admitting
        // it as a player. Track the slot so we can attach the player on accept.
        _peers[peerId] = new PeerState { PeerId = peerId, Address = address };
        GD.Print($"[ServerNet] peer {peerId} connected (awaiting handshake).");
    }

    private void OnPeerDisconnected(int peerId)
    {
        _livePeerIds.Remove(peerId); // main-thread view for the outbox drain filter
        if (MarshalInbound) { _inboundNet.Enqueue((InboundKind.Disconnected, peerId, 0, null, 0, null)); return; }
        OnPeerDisconnectedCore(peerId);
    }

    private void OnPeerDisconnectedCore(int peerId)
    {
        _mods?.PeerDisconnected(peerId);
        RelayPeerLeft(peerId); // [T80] release a relay viewer's DVR playback
        ReplayFollowPeerLeft(peerId); // [T78 recorder gaps]
        if (_peers.Remove(peerId, out PeerState? st) && st.Player is not null)
        {
            st.Player.TelemetryShot = null;
            _combatContext.RemovePlayer(st.NetId);
            _byPlayer.Remove(st.Player);
            _world.Commands.EditorOps?.EnqueueRemoveClient(st.Player.GetHashCode());
            _antilag.Remove(st.Player);
            _lastSnapOrigin.Remove(st.Player);
            _statusBlob.Remove(st.Player);
            _playerNetIds.TryRemove(st.Player, out _);
            _peerInTransition = peerId;
            try { _world.Clients.ClientDisconnect(st.Player); }
            finally { _peerInTransition = -1; }
            GD.Print($"[ServerNet] peer {peerId} disconnected ({st.Player.NetName}).");
        }
    }

    private void OnPacket(int from, int channel, ReadOnlySpan<byte> data)
    {
        if (MarshalInbound)
        {
            byte[] buf = System.Buffers.ArrayPool<byte>.Shared.Rent(data.Length);
            data.CopyTo(buf);
            _inboundNet.Enqueue((InboundKind.Packet, from, channel, buf, data.Length, null));
            return;
        }
        OnPacketCore(from, channel, data);
    }

    private void OnPacketCore(int from, int channel, ReadOnlySpan<byte> data)
    {
        // A rejected peer is only waiting for its link to close (RejectAndDropLater).
        if (_pendingDrops.Count > 0 && _peers.TryGetValue(from, out PeerState? sender) && sender.Rejected)
            return;
        var r = new BitReader(data);
        var control = (NetControl)r.ReadByte();
        switch (control)
        {
            case NetControl.HandshakeRequest:
                HandleHandshake(from, ref r);
                break;
            case NetControl.HandshakeAuth:
                HandleAuth(from, ref r);
                break;
            case NetControl.InputFrame:
                HandleInputFrame(from, ref r);
                break;
            case NetControl.ClientCommand:
                HandleClientCommand(from, ref r);
                break;
            case NetControl.ModFrame:
                HandleModFrame(from, data.ToArray());
                break;
            case NetControl.MapVisualSubscription:
                if (channel == NetProtocol.ReliableChannel)
                    HandleMapVisualSubscription(from, ref r);
                break;
            case NetControl.ReplayFollow: // [T78 recorder gaps] a replay viewer's followed player (ServerNet.DemoLive.cs)
                if (channel == NetProtocol.ReliableChannel)
                    HandleReplayFollow(from, ref r);
                break;
            case NetControl.VoteMenuCall:
                if (channel == NetProtocol.ReliableChannel)
                    HandleVoteMenuCall(from, ref r);
                break;
            default:
                // unknown / not-server-bound control byte — ignore (a malformed or out-of-phase packet).
                break;
        }
    }

    /// <summary>The <see cref="Player"/> assigned the small stable net id <paramref name="netId"/> (humans and
    /// bots), or null if none — the reverse of the wire id (lets the host map <c>ClientNet.LocalNetId</c> back to
    /// the local player for console client-commands).</summary>
    public Player? PlayerByNetId(int netId)
    {
        foreach (var kv in _playerNetIds)
            if (kv.Value == netId)
                return kv.Key;
        return null;
    }

    /// <summary>
    /// DP <c>clc_stringcmd</c>: run a console command line on behalf of the sending peer's player. Dispatched as
    /// a CLIENT command (<c>isServerConsole: false</c>, <c>caller</c> = the peer's player) so caller-gated
    /// commands (kill/say/team/…) act on the right player; the command's output is returned to that peer as a
    /// <see cref="NetControl.ServerPrint"/>. Ignored from an unauthed/observer peer.
    /// </summary>
    private void HandleClientCommand(int peerId, ref BitReader r)
    {
        string line = r.ReadString();
        if (r.BadRead)
            return;
        if (!_peers.TryGetValue(peerId, out PeerState? st) || !st.Accepted || st.Player is null
            || string.IsNullOrWhiteSpace(line))
            return;

        // [T47] SV_ParseClientCommand's three pre-dispatch gates (server/command/cmd.qc:1170-1251), run in QC
        // order BEFORE any command executes. Any gate that returns drops the command silently (QC `return`):
        //
        // GATE 1 — UTF-8 round-trip validation (cmd.qc:1172-1178): QC re-encodes the command char-by-char through
        // chr2str(str2chr(...)) and drops it if it doesn't round-trip. Malformed input never reaches the parser.
        if (!ClientCommandRegistry.IsValidUtf8Command(line))
            return;

        // GATE 2 — Ban_MaybeEnforceBanOnce (cmd.qc:1180-1181 → ipban.qc): if the client is banned, tell+drop them
        // and don't parse the command. Runs at most once per client (the QC .ban_checked once-guard).
        if (!st.BanChecked)
        {
            st.BanChecked = true;
            if (_world.Bans.MaybeEnforceBan(st.Player))
                return; // banned → dropped by the wired Bans.DropClient pipeline; command discarded
        }

        // GATE 3 — per-client command flood bucket (cmd.qc:1191-1251): exponential-backoff anti-spam on the
        // common command stream, exempting the engine/server/chat-handled verbs (begin/download/prespawn/spawn/
        // sentcvar/pause/say/say_team/tell/minigame-non-common/…). A flooded command is rejected with a notice.
        // The exemption test + budget math live in ClientCommandRegistry (the testable Server assembly); this
        // method supplies the per-client cursor, the sim frame-start time, and the antispam cvar reads.
        string verb = FirstToken(line);
        // The command form of the same hold DriveObserverJoins applies: with a REQUIRED mod not yet running,
        // `join` waits. Never true for an optional mod or a server without one.
        if (verb == "join" && !ModAllowsPlay(st))
        {
            SendPrint(peerId, "^3This server requires its mod; you can join once your client is running it.");
            return;
        }
        if (!ClientCommandRegistry.IsCommandFloodExempt(verb, SecondToken(line)))
        {
            float antispamTime = Cvars.FloatOr("sv_clientcommand_antispam_time", 1f);
            float antispamCount = Cvars.FloatOr("sv_clientcommand_antispam_count", 8f);
            // QC uses gettime(GETTIME_FRAMESTART); _world.Time (the sim clock, constant within a tick) is the
            // faithful equivalent of that frame-start time. Capture the pre-update cursor for the wait notice.
            float floodBefore = st.CmdFloodTime;
            if (!ClientCommandRegistry.TryPassFlood(ref st.CmdFloodTime, _world.Time, antispamCount, antispamTime))
            {
                float wait = floodBefore - (_world.Time + antispamCount * antispamTime); // QC: cmd_floodtime - mod_time
                SendPrint(peerId, $"^3CMD FLOOD CONTROL: wait ^1{wait:0.######}^3 seconds, command was: {line}");
                return;
            }
        }

        CommandContext ctx = _world.Commands.Execute(line, isServerConsole: false, caller: st.Player);
        string output = ctx.Output;
        if (string.IsNullOrEmpty(output))
            return;
        output = output.TrimEnd('\n', '\r');
        // A report can span ten catalog pages, exceeding WriteString's UInt16 byte length.
        // Keep chunks on line boundaries where possible and preserve UTF-16 pairs on long lines.
        const int printChunkChars = 8192;
        for (int start = 0; start < output.Length;)
        {
            int end = Math.Min(start + printChunkChars, output.Length);
            if (end < output.Length)
            {
                int newline = output.LastIndexOf('\n', end - 1, end - start);
                if (newline >= start) end = newline + 1;
                else if (char.IsHighSurrogate(output[end - 1])) end--;
            }
            SendPrint(peerId, output[start..end].TrimEnd('\n', '\r'));
            start = end;
        }
    }

    /// <summary>The lowercased first whitespace-delimited token of <paramref name="line"/> (QC <c>strtolower(argv(0))</c>).</summary>
    private static string FirstToken(string line)
    {
        int i = 0;
        while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
        int start = i;
        while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
        return line.Substring(start, i - start).ToLowerInvariant();
    }

    /// <summary>The second whitespace-delimited token of <paramref name="line"/> (QC <c>argv(1)</c>), "" if absent.</summary>
    private static string SecondToken(string line)
    {
        int i = 0;
        while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
        while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;          // skip argv(0)
        while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
        int start = i;
        while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
        return start < line.Length ? line.Substring(start, i - start) : "";
    }

    /// <summary>Send one console line to a single peer (DP <c>svc_print</c>).</summary>
    private void SendPrint(int peerId, string text)
    {
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.ServerPrint);
        _scratchWriter.WriteString(text);
        SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    /// <summary>
    /// Broadcast one console line to EVERY accepted client (DP <c>bprint</c> over <c>svc_print</c>) — the host
    /// wires <see cref="Commands.ChatBroadcast"/> (vote/ban/team notices) and <see cref="Commands.ChatHandler"/>
    /// (player chat) to this so they reach all clients' consoles, the listen-server host included.
    /// </summary>
    public void BroadcastPrint(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.ServerPrint);
        _scratchWriter.WriteString(text);
        foreach (PeerState st in _peers.Values)
            if (st.Accepted)
                SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    private volatile bool _mapTransitionAnnounced;

    /// <summary>Called on the transport thread before the host tears down for a map change.</summary>
    public void AnnounceMapTransition()
    {
        _mapTransitionAnnounced = true;
        Span<byte> packet = stackalloc byte[] { (byte)NetControl.MapTransition };
        BroadcastPacket(packet, reliable: true);
        _transport.Flush();
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<int> _pendingEditorSnapshotPeers = new();

    /// <summary>Dequeue the next remote co-editor peer waiting for its initial <see cref="NetControl.EditorSnapshot"/>.</summary>
    public bool TryDequeueEditorSnapshotPeer(out int peerId)
        => _pendingEditorSnapshotPeers.TryDequeue(out peerId);

    /// <summary>
    /// Broadcast one applied map-editor op to every accepted client that has already received its initial
    /// document snapshot (design doc §11.7, phase E6).
    ///
    /// The line is the op as it was APPLIED, so a create carries the id the server assigned rather than a
    /// request for one — that is what keeps every peer's document numbered identically. Sent to the sender too:
    /// a remote editor does not apply optimistically, it waits for its own op to come back, which is what makes
    /// a refused edit simply not happen rather than something to roll back.
    /// </summary>
    public void BroadcastEditorOp(string wireLine)
    {
        if (string.IsNullOrEmpty(wireLine))
            return;

        // Sent in pieces, because an op line has no useful upper bound and WriteString's length field does:
        // it is a ushort, and WriteUShort CASTS rather than checks, so a longer string writes a truncated
        // length and every byte after it in the packet is read as something else. A paste of ~65 brushes is
        // already past that, which is an ordinary thing to do in a map editor. The channel is reliable and
        // ordered, so the pieces arrive in the order they were sent and the receiver just concatenates.
        for (int at = 0; at < wireLine.Length; at += EditorOpChunkChars)
        {
            int len = Math.Min(EditorOpChunkChars, wireLine.Length - at);
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.EditorOp);
            _scratchWriter.WriteByte(at + len < wireLine.Length ? (byte)1 : (byte)0);   // more to come
            _scratchWriter.WriteString(wireLine.Substring(at, len));
            foreach (PeerState st in _peers.Values)
                if (st.Accepted && !st.AwaitingEditorSnapshot)
                    SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
    }

    private void SendEditorOpToPeer(int peerId, string wireLine)
    {
        if (string.IsNullOrEmpty(wireLine))
            return;

        for (int at = 0; at < wireLine.Length; at += EditorOpChunkChars)
        {
            int len = Math.Min(EditorOpChunkChars, wireLine.Length - at);
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.EditorOp);
            _scratchWriter.WriteByte(at + len < wireLine.Length ? (byte)1 : (byte)0);
            _scratchWriter.WriteString(wireLine.Substring(at, len));
            SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
        }
    }

    /// <summary>
    /// Send a compressed <see cref="VortexArena.Formats.Vmap.VmapSnapshotWire"/> document snapshot to one
    /// joining co-editor peer, followed atomically by any <paramref name="trailingOps"/> applied while the
    /// snapshot was encoding, then clear its <see cref="PeerState.AwaitingEditorSnapshot"/> gate so future
    /// <see cref="BroadcastEditorOp"/> calls reach it normally.
    /// </summary>
    public bool SendEditorSnapshot(int peerId, byte[] compressedSnapshot, IReadOnlyList<string>? trailingOps = null)
    {
        if (compressedSnapshot is null || compressedSnapshot.Length == 0)
            return false;
        if (!_peers.TryGetValue(peerId, out PeerState? st) || !st.Accepted)
            return false;

        foreach ((byte flags, int totalBytes, ReadOnlyMemory<byte> chunk) in
                 VortexArena.Formats.Vmap.VmapSnapshotWire.SplitChunks(compressedSnapshot))
        {
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.EditorSnapshot);
            _scratchWriter.WriteByte(flags);
            if ((flags & VortexArena.Formats.Vmap.VmapSnapshotWire.FlagFirst) != 0)
                _scratchWriter.WriteLong(totalBytes);
            _scratchWriter.WriteUShort(chunk.Length);
            _scratchWriter.WriteBytes(chunk.Span);
            SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
        }

        if (trailingOps is not null)
        {
            for (int i = 0; i < trailingOps.Count; i++)
                SendEditorOpToPeer(peerId, trailingOps[i]);
        }

        st.AwaitingEditorSnapshot = false;
        _transport.Flush();
        return true;
    }

    /// <summary>Release a peer from <see cref="PeerState.AwaitingEditorSnapshot"/> if snapshot encoding failed.</summary>
    public void ClearAwaitingEditorSnapshot(int peerId)
    {
        if (_peers.TryGetValue(peerId, out PeerState? st))
            st.AwaitingEditorSnapshot = false;
    }

    /// <summary>
    /// Send one remote co-editor its personal server-tracked undo/redo availability and labels so its HUD and
    /// Undo/Redo buttons mirror its own stack rather than other mappers' edits.
    /// </summary>
    public void SendEditorUndoState(Player player, bool canUndo, bool canRedo, string? undoLabel, string? redoLabel)
    {
        if (player is null)
            return;
        if (!_byPlayer.TryGetValue(player, out PeerState? st) || !st.Accepted)
            return;
        if (st.PeerId == NetTransport.LocalLoopbackPeerId)
            return;

        byte flags = 0;
        if (canUndo) flags |= 1;
        if (canRedo) flags |= 2;

        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.EditorUndoState);
        _scratchWriter.WriteByte(flags);
        _scratchWriter.WriteString(undoLabel ?? string.Empty);
        _scratchWriter.WriteString(redoLabel ?? string.Empty);
        SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    /// <summary>
    /// Characters per <see cref="NetControl.EditorOp"/> piece. Counted in CHARS against a byte-sized limit on
    /// purpose: a char can encode to four UTF-8 bytes, so 8k chars can never exceed 32k bytes and stays well
    /// inside the 65535 the length field can express.
    /// </summary>
    private const int EditorOpChunkChars = 8192;

    // =============================================================================================
    // [T46] chat delivery — per-player sprint + team/private routing with ignore filtering. The chat engine
    // (Chat.Say) does the routing/ignore/flood logic over ClientManager.Players; these are the net send paths.
    // A host wires Commands.ChatToPlayer to SendChatToPlayer so each routed recipient gets a reliable svc_print.
    // =============================================================================================

    /// <summary>QC <c>sprint(client, text)</c>: send one chat line to a single player's console (DP svc_print over
    /// the reliable channel). No-op if the player has no accepted peer (a bot, or a not-yet-handshaked client).</summary>
    public void SendChatToPlayer(Player player, string text)
    {
        if (player is null || string.IsNullOrEmpty(text))
            return;
        if (!_byPlayer.TryGetValue(player, out PeerState? st) || !st.Accepted)
            return;
        SendPrint(st.PeerId, text);
    }

    /// <summary>
    /// QC the say_team FOREACH_CLIENT branch (chat.qc:328): deliver <paramref name="text"/> to every real client
    /// on <paramref name="team"/> who has not ignored <paramref name="sender"/>. Append-only convenience for a
    /// host that prefers ServerNet to own team routing; <see cref="Chat.Say"/> already routes per-player through
    /// <see cref="SendChatToPlayer"/>, so this is an alternative entry, not on the default path.
    /// </summary>
    public void SendTeamChat(Player? sender, int team, string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        foreach (Player p in _world.Clients.Players)
        {
            if (p.IsBot || p.IsObserver || (int)p.Team != team)
                continue;
            if (ReferenceEquals(p, sender))
                continue;
            if (sender is not null && IgnorePlayerInList(p, sender))
                continue;
            SendChatToPlayer(p, text);
        }
    }

    /// <summary>
    /// QC the private (tell) delivery (chat.qc:295-307): deliver <paramref name="text"/> to <paramref name="target"/>
    /// only, suppressed if the target has ignored <paramref name="sender"/>. Append-only convenience entry.
    /// </summary>
    public void SendPrivateChat(Player? sender, Player target, string text)
    {
        if (target is null || string.IsNullOrEmpty(text))
            return;
        if (sender is not null && IgnorePlayerInList(target, sender))
            return; // sender is ignored by target — drop it
        SendChatToPlayer(target, text);
    }

    /// <summary>QC <c>ignore_playerinlist(this, other)</c>: is <paramref name="other"/> on <paramref name="self"/>'s
    /// ignore list? Delegates to the chat engine's PersistentId-keyed check.</summary>
    public static bool IgnorePlayerInList(Player self, Player other) => Chat.IgnorePlayerInList(self, other);

    private readonly HashSet<int> _scoreboardIgnores = new();

    private void SendScoreboardIgnores()
    {
        foreach (PeerState st in _peers.Values)
        {
            if (st.Player is not { } viewer) continue;
            _scoreboardIgnores.Clear();
            if (viewer.IgnoreList.Count != 0)
                foreach (Player target in _world.Clients.Players)
                    if (Chat.IgnorePlayerInList(viewer, target))
                        _scoreboardIgnores.Add(NetIdFor(target));

            if (st.LastScoreboardIgnores.SetEquals(_scoreboardIgnores)) continue;
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.ScoreboardIgnores);
            _scratchWriter.WriteByte(_scoreboardIgnores.Count);
            foreach (int id in _scoreboardIgnores)
                _scratchWriter.WriteUShort(id);
            SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
            st.LastScoreboardIgnores.Clear();
            st.LastScoreboardIgnores.UnionWith(_scoreboardIgnores);
        }
    }

    /// <summary>
    /// QC <c>soundto(MSG_ONE, emitter, channel, sample, volume, atten, 0)</c>: send one positional sound to a
    /// single client only (the <c>target_speaker ACTIVATOR</c> BIT3 per-client sound). Encodes a one-record
    /// <see cref="NetControl.SoundBundle"/> using the same <see cref="VortexArena.Net.SoundWire"/> codec as
    /// <see cref="FlushSounds"/> and delivers it ONLY to <paramref name="client"/>'s peer (reliable so it
    /// arrives even on a laggy connection — matching QC's reliable SOUND channel for MSG_ONE). No-op if the
    /// player has no accepted peer (bot, unconnected, or non-remote entity).
    /// </summary>
    public void SendSoundToPlayer(
        Player client, Entity emitter, SoundChannel channel, string sample, float volume, float attenuation)
    {
        if (client is null || string.IsNullOrEmpty(sample)) return;
        if (!_byPlayer.TryGetValue(client, out PeerState? st) || !st.Accepted) return;

        // Build a one-record SoundBundle using the shared SoundWire codec (same layout as FlushSounds).
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.SoundBundle);
        int countPos = ReserveCount(_scratchWriter);
        var rec = new VortexArena.Net.SoundWire
        {
            Sample = sample,
            Origin = emitter.Origin + (emitter.Mins + emitter.Maxs) * 0.5f,
            Volume = volume,
            Attenuation = attenuation,
            Channel = (int)channel,
            SourceNetId = NetIdForEntity(emitter),
            Loop = false,
            Stop = false,
            Pitch = 1f,
        };
        rec.Write(_scratchWriter);
        PatchCount(_scratchWriter, countPos, 1);
        // Use reliable delivery — QC's soundto MSG_ONE goes on the reliable channel so the cue arrives
        // even when unreliable packets are lost. Mirrors SendChatToPlayer's reliable send pattern.
        SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    /// <summary>[T38] Push each changed minigame session's snapshot to its participating peers (QC
    /// <c>minigame_resend</c> + <c>minigame_CheckSend</c>), each carrying that peer's own team; and an empty
    /// envelope to anyone who just left / whose session ended (QC the per-entity removal → CSQC
    /// <c>deactivate_minigame</c>). Reliable channel — the board state must arrive.</summary>
    private void SendMinigameState()
    {
        MinigameSessionManager mg = _world.Minigames;

        // Changed sessions → per-participant envelope (carries that participant's own team).
        foreach (MinigameSession s in mg.DrainDirty())
        {
            foreach ((Player player, int team) in mg.Participants(s))
            {
                if (!_byPlayer.TryGetValue(player, out PeerState? st) || !st.Accepted)
                    continue;
                _scratchWriter.Reset();
                _scratchWriter.WriteByte((byte)NetControl.MinigameState);
                MinigameNetState.EncodeEnvelope(_scratchWriter, s, team);
                SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
            }
        }

        // Departed players → an empty envelope so the client hides the board.
        foreach (Player player in mg.DrainDeparted())
        {
            if (!_byPlayer.TryGetValue(player, out PeerState? st) || !st.Accepted)
                continue;
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.MinigameState);
            MinigameNetState.EncodeEnvelope(_scratchWriter, null, 0);
            SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
    }

    private readonly record struct MatchStateKey(
        bool Valid,
        int GameStartCenti,
        int TimeLimitDeci,
        bool Warmup,
        int WarmupLimitDeci,
        bool Intermission,
        string NextMap,
        int Overtimes,
        int RandomSeed,
        int MonstersTotal,
        int MonstersKilled,
        int SecretsTotal,
        int SecretsFound,
        ulong MapWeapons,
        int TimeScaleBits,
        bool MovesBeforeStart);

    private readonly record struct ItemsTimeKey(bool Valid, int Tier, bool SendFull, int Count, ulong TableHash);

    private float _nextMatchStateSend;
    private float _lastSentTimeScale = float.NaN;
    private MatchStateKey _lastMatchStateKey;
    private Func<Player, int>? _countLiveMinesDelegate;

    /// <summary>Broadcast the GLOBAL match-clock state (QC STAT(GAMESTARTTIME)/TIMELIMIT/WARMUP) to every
    /// accepted peer so the TIMER panel can count up/down on the play path. Sent immediately when a value
    /// changes (warmup→live, overtime, timelimit edit) and otherwise ~1×/s so a late joiner gets it within a
    /// second. Reliable + tiny (~18 bytes). Same field order as <see cref="ClientNet.HandleMatchState"/>.</summary>
    private void SendMatchState()
    {
        if (TrySendReplayMatchState()) // [T78] a replay shows the recorded match clock
            return;
        float gameStart = _world.GameStartTime;
        // A mode with no match clock reports NO limit, whatever the cvar happens to say — that is what makes
        // the HUD timer count up (TimerPanel: countUp = increment || timelimit <= 0).
        float timeLimitSec = _world.GameType is { HasTimeLimit: false }
            ? 0f
            : _world.Services.Cvars.GetFloat("timelimit") * 60f;
        bool warmup = _world.Warmup.WarmupStage;
        float warmupLimit = _world.Warmup.WarmupLimit;
        bool intermission = _world.Intermission.Running;
        // QC Set_NextMap / Send_NextMap_To_Player: the upcoming map name → the scoreboard "Next map:" line.
        string nextMap = _world.NextMapBroadcast ?? "";
        // QC STAT(OVERTIMES) (common/stats.qh): 0 = none, N = "Overtime #N", OVERTIME_SUDDENDEATH = "Sudden Death".
        // Drives the TIMER panel's persistent overtime/sudden-death subtext (the one-shot center notifications are
        // sent separately by the overtime cascade).
        int overtimes = _world.OverTime.Overtimes;
        // [W14a] QC randomseed: the networked deterministic-RNG seed (re-rolled every 5s). Rides this packet (the
        // smallest diff that reaches every accepted peer); the changed value is part of the dedup key below so a
        // re-roll forces an immediate re-send instead of waiting for the ~1×/s heartbeat.
        int randomSeed = _world.RandomSeed.Current;
        int monstersTotal = MonsterAI.MonstersTotal;
        int monstersKilled = MonsterAI.MonstersKilled;
        if (_world.GameType is Invasion { Type: Invasion.InvasionType.Round } invasion)
        {
            monstersTotal = invasion.Wave.MaxSpawned;
            monstersKilled = invasion.Wave.Killed;
        }
        int secretsTotal = MapObjectsState.SecretsTotal;
        int secretsFound = MapObjectsState.SecretsFound;
        ulong mapWeapons = _world.MapWeaponBits;
        float timeScale = ResolveSlowmo(_world.Services.Cvars);
        bool movesBeforeStart = _world.PlayersMoveBeforeStart;

        var key = new MatchStateKey(
            Valid: true,
            GameStartCenti: (int)MathF.Round(gameStart * 100f),
            TimeLimitDeci: (int)MathF.Round(timeLimitSec * 10f),
            Warmup: warmup,
            WarmupLimitDeci: (int)MathF.Round(warmupLimit * 10f),
            Intermission: intermission,
            NextMap: nextMap,
            Overtimes: overtimes,
            RandomSeed: randomSeed,
            MonstersTotal: monstersTotal,
            MonstersKilled: monstersKilled,
            SecretsTotal: secretsTotal,
            SecretsFound: secretsFound,
            MapWeapons: mapWeapons,
            TimeScaleBits: BitConverter.SingleToInt32Bits(timeScale),
            MovesBeforeStart: movesBeforeStart);
        if (key == _lastMatchStateKey && _world.Time < _nextMatchStateSend)
            return;
        _lastMatchStateKey = key;
        _lastSentTimeScale = timeScale;
        _nextMatchStateSend = _world.Time + 1f;

        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.MatchState);
        // [T78] The body layout is MatchStateWire (shared with ClientNet.HandleMatchState and the demo's rebase of
        // the game start, which must stay the first field). [W14a] randomSeed and everything after it are trailing
        // fields an old client stops reading before; any future field goes after them, in MatchStateWire.
        new MatchStateWire
        {
            GameStart = gameStart,
            TimeLimitSeconds = timeLimitSec,
            Warmup = warmup,
            WarmupLimit = warmupLimit,
            Intermission = intermission,
            NextMap = nextMap,
            Overtimes = overtimes,
            RandomSeed = randomSeed,
            MonstersTotal = monstersTotal,
            MonstersKilled = monstersKilled,
            SecretsTotal = secretsTotal,
            SecretsFound = secretsFound,
            MapWeaponBits = mapWeapons,
            HasTimeScale = true,
            TimeScale = timeScale,
            MovesBeforeStart = movesBeforeStart,
        }.Write(_scratchWriter);
        RecordDemoMatchState(_scratchWriter.WrittenSpan); // [T78] the demo keeps the match clock (game start stays first)

        foreach (PeerState st in _peers.Values)   // real network peers (matches BroadcastSnapshots; excludes bots)
            if (st.Accepted && st.Player is not null)
                SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    private float _nextMapVoteSend;
    private bool _lastMapVoteShowing;
    private int _lastMapVoteRevision;

    /// <summary>QC the <c>mapvote</c> net entity (server/mapvoting.qc) sent to every client: the live end-of-match
    /// ballot. Sent per peer because each one's own vote differs. Twice a second while the vote runs, at once when
    /// something is banned, drops out or wins, and once more when the vote is gone so the screen closes. Reliable.</summary>
    private void SendMapVote()
    {
        if (TrySendReplayMapVote()) // [T78 recorder gaps] a replay shows the recorded ballot
            return;
        MapVoting vote = _world.MapVote;
        // QC mv_active: the panel draws while the vote runs or while the finished winner is being revealed.
        bool showing = vote.Running || (vote.Finished && !string.IsNullOrEmpty(vote.WinningMap));
        if (!showing && !_lastMapVoteShowing)
            return;
        if (showing && _lastMapVoteShowing && vote.Revision == _lastMapVoteRevision && _world.Time < _nextMapVoteSend)
            return;
        _lastMapVoteShowing = showing;
        _lastMapVoteRevision = vote.Revision;
        _nextMapVoteSend = _world.Time + 0.5f;

        // [T78 recorder gaps] Record the spectator ballot (no own vote, cannot choose) in the live MapVoteWire format.
        if (DemoSink is not null)
        {
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.MapVote);
            MapVoteBallot recorded = _world.MapVoteFor(_demoSpectatorView, NetIdForPlayer);
            if (recorded.Showing)
                recorded = recorded with { Own = -1, CanChoose = false };
            MapVoteWire.Write(_scratchWriter, recorded);
            RecordDemoMapVote(_scratchWriter.WrittenSpan);
        }

        foreach (PeerState st in _peers.Values)   // real network peers (matches SendMatchState; excludes bots)
        {
            if (!st.Accepted || st.Player is null)
                continue;
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.MapVote);
            MapVoteWire.Write(_scratchWriter, _world.MapVoteFor(st.Player, NetIdForPlayer));
            SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
    }

    private float _nextVoteStatusCheck, _nextVoteMenuCheck;

    /// <summary>The running vote, the vote menu, and what of it each player can call. Each goes to a peer only when it
    /// differs from what that peer was sent last.</summary>
    private void SendVotes()
    {
        float now = _world.Time;
        bool status = now >= _nextVoteStatusCheck || _nextVoteStatusCheck - now > 1f;
        bool menu = now >= _nextVoteMenuCheck || _nextVoteMenuCheck - now > 1f;
        if (status) _nextVoteStatusCheck = now + 0.1f;
        if (menu) _nextVoteMenuCheck = now + 0.5f;
        if (!status && !menu)
            return;
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null)
                continue;
            if (status) SendVoteStatus(st);
            if (menu) SendVoteMenu(st);
        }
    }

    private void SendVoteStatus(PeerState st)
    {
        VoteStatus status = _world.Voting.StatusFor(st.Player!, NetIdForPlayer);
        if (status.SameAs(st.LastVoteStatus))
            return;
        st.LastVoteStatus = status;
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.VoteStatus);
        VoteStatusWire.Write(_scratchWriter, status);
        SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    private void SendVoteMenu(PeerState st)
    {
        VoteMenu? menu = _world.VoteMenu.Menu;
        int revision = menu?.Revision ?? 0;
        if (st.VoteMenuRevision != revision)
        {
            st.VoteMenuRevision = revision;
            st.LastVoteMenuState = null;
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.VoteMenu);
            VoteMenuWire.Write(_scratchWriter, menu);
            SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
        if (_world.VoteMenu.StateFor(st.Player!) is not { } state || state.SameAs(st.LastVoteMenuState))
            return;
        st.LastVoteMenuState = state;
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.VoteMenuState);
        VoteMenuStateWire.Write(_scratchWriter, state);
        SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    /// <summary>A player picked a tile of the vote menu. It passes the same gates as a typed command: bans, and the
    /// limit on how fast a client may send them.</summary>
    private void HandleVoteMenuCall(int peerId, ref BitReader r)
    {
        if (VoteMenuCallWire.Read(ref r) is not { } call
            || !_peers.TryGetValue(peerId, out PeerState? st) || !st.Accepted || st.Player is null)
            return;
        if (!st.BanChecked)
        {
            st.BanChecked = true;
            if (_world.Bans.MaybeEnforceBan(st.Player))
                return;
        }
        if (!ClientCommandRegistry.TryPassFlood(ref st.CmdFloodTime, _world.Time,
                Cvars.FloatOr("sv_clientcommand_antispam_count", 8f), Cvars.FloatOr("sv_clientcommand_antispam_time", 1f)))
        {
            SendPrint(peerId, "^3CMD FLOOD CONTROL: wait a moment before calling a vote.");
            return;
        }
        if (_world.VoteMenu.Call(st.Player, call, out bool menuChanged) is { } refusal)
            SendPrint(peerId, refusal);
        if (menuChanged)
            st.VoteMenuRevision = -1;   // send it again even if it is the one they were sent before
        SendVoteMenu(st);
        SendVoteStatus(st);
    }

    private void HandleMapVisualSubscription(int peerId, ref BitReader reader)
    {
        if (!_peers.TryGetValue(peerId, out PeerState? peer) || !peer.Accepted || reader.Remaining != 1)
            return;
        int choice = reader.ReadByte();
        if (choice > 1 || peer.AcceptsMapVisualSuggestions == (choice == 1))
            return;

        peer.AcceptsMapVisualSuggestions = choice == 1;
        SendClientInit(peer);
    }

    private void SendChangedWeather()
    {
        WeatherOrder order = VortexArena.Common.Gameplay.MapWeather.Order;
        foreach (PeerState peer in _peers.Values)
        {
            if (!peer.Accepted || ReferenceEquals(peer.LastWeather, order) || peer.LastWeather is null && order.IsEmpty)
                continue;
            peer.LastWeather = order;
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.Weather);
            WeatherWire.Write(_scratchWriter, order);
            SendPacket(peer.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
    }

    private int _weaponBalanceVersion = -1;
    private uint _weaponBalanceHash;
    private byte[] _weaponBalancePacked = System.Array.Empty<byte>();

    /// <summary>Send the weapon settings to every client whose copy is missing or out of date.</summary>
    private void SendChangedWeaponBalance()
    {
        int version = _world.WeaponSettingsVersion;
        if (version != _weaponBalanceVersion)
        {
            _weaponBalanceVersion = version;
            string text = WeaponBalanceBlock.Capture(_world.Services.CvarsImpl.Names, _world.Services.Cvars);
            uint hash = WeaponBalanceBlock.Hash(text);
            if (hash != _weaponBalanceHash)
            {
                _weaponBalanceHash = hash;
                _weaponBalancePacked = WeaponBalanceBlock.Pack(text);
            }
        }

        foreach (PeerState peer in _peers.Values)
        {
            if (!peer.Accepted || peer.LastWeaponBalanceHash == _weaponBalanceHash)
                continue;
            peer.LastWeaponBalanceHash = _weaponBalanceHash;
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.WeaponBalance);
            _scratchWriter.WriteBytes(_weaponBalancePacked);
            SendPacket(peer.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
    }

    private readonly float[] _movementMutators = new float[MovementMutatorBlock.Count];
    private int _movementMutatorsVersion;

    /// <summary>Send the wall-jump, dodge and multijump settings to every client whose copy is missing or out of date.</summary>
    private void SendChangedMovementMutators()
    {
        System.Span<float> now = stackalloc float[MovementMutatorBlock.Count];
        MovementMutatorBlock.Capture(now);
        if (_movementMutatorsVersion == 0 || !now.SequenceEqual(_movementMutators))
        {
            now.CopyTo(_movementMutators);
            _movementMutatorsVersion++;
        }

        foreach (PeerState peer in _peers.Values)
        {
            if (!peer.Accepted || peer.LastMovementMutators == _movementMutatorsVersion)
                continue;
            peer.LastMovementMutators = _movementMutatorsVersion;
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.MovementMutators);
            MovementMutatorBlock.Write(_scratchWriter, _movementMutators);
            SendPacket(peer.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
    }

    private void SendChangedServerFlags()
    {
        int flags = VortexArena.Common.Gameplay.ServerFlags.Value;
        foreach (PeerState peer in _peers.Values)
            if (peer.Accepted && peer.LastServerFlags != flags)
                SendClientInit(peer);
    }

    /// <summary>
    /// [W14a-QW4] QC <c>ClientInit_misc</c> (server/client.qc:907) — the per-server gameplay-constant bundle
    /// sent once to a joining client right after <see cref="NetControl.HandshakeAccept"/> (the welcome/accept
    /// handshake leg). Carries the constants a pure remote client needs at session init: the hook muzzle shot origin,
    /// <c>g_trueaim_minrange</c>, <c>g_balance_damagepush_speedfactor</c>, <c>g_balance_armor_blockpercent</c>, the
    /// networked <c>serverflags</c>, the map fog string, <c>g_nexball_meter_period</c>, and map visual suggestions. Field order mirrors
    /// <see cref="ClientNet.HandleClientInit"/>.
    ///
    /// Port divergence vs Base: QC sends FOUR hook + four arc shot origins (one per cl_gunalign side) compressed via
    /// compressShotOrigin; the port models the hook muzzle as a single offset (<c>Hook.HookShotOrigin</c>) and computes
    /// the arc muzzle inline (no stored arc_shotorigin), so only the single hook origin is networked here as a raw
    /// vector. The per-align arc array is RESERVED for a later wave if/when the port models it server-side.
    /// </summary>
    private void SendClientInit(PeerState peer)
    {
        var cvars = _world.Services.Cvars;
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.ClientInit);
        // QC hook_shotorigin[s] (a single port offset; see the divergence note above) — raw float vector.
        _scratchWriter.WriteVector(VortexArena.Common.Gameplay.Hook.HookShotOrigin, NetPrecision.Float);
        // QC autocvar_g_trueaim_minrange (WriteCoord) — the min range below which true-aim is skipped.
        _scratchWriter.WriteFloat(cvars.GetFloat("g_trueaim_minrange"));
        // QC this.cnt * 255 → g_balance_damagepush_speedfactor; this.count * 255 → g_balance_armor_blockpercent. The
        // port sends them as raw floats (no /255 byte quantization) — a faithful value with more precision than Base.
        _scratchWriter.WriteFloat(cvars.GetFloat("g_balance_damagepush_speedfactor"));
        _scratchWriter.WriteFloat(cvars.GetFloat("g_balance_armor_blockpercent"));
        // QC serverflags (the networked SERVERFLAG_* bitmap — fullbright/forbid-pickuptimer/teamplay).
        peer.LastServerFlags = VortexArena.Common.Gameplay.ServerFlags.Value;
        _scratchWriter.WriteLong(peer.LastServerFlags);
        // Both QC sv_foginterval branches deliver the initial fog. Native uses this typed field for both.
        _scratchWriter.WriteString(_world.MapFog);
        // QC g_nexball_meter_period (the nexball powershot meter cycle period).
        _scratchWriter.WriteFloat(cvars.GetFloat("g_nexball_meter_period"));
        if (peer.AcceptsMapVisualSuggestions && _world.MapVisualSuggestions != default)
            MapVisualSuggestionsWire.Write(_scratchWriter, _world.MapVisualSuggestions);
        SendPacket(peer.PeerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    /// <summary>Push the item respawn-time table to each peer — the C# port of QC's CSQC <c>itemstime</c> net
    /// message + <c>Item_ItemsTime_SetTimesForPlayer</c> / <c>SetTimesForAllPlayers</c> (itemstime.qc). The table
    /// is the <see cref="VortexArena.Common.Gameplay.ItemstimeMutator"/>'s <c>CurrentTimes</c> (absolute respawn
    /// times with the negative "another copy available now" encoding) plus the live <c>STAT(ITEMSTIME)</c> tier
    /// (= <c>sv_itemstime</c>). QC's <c>SetTimesForAllPlayers</c> only sends to a peer when
    /// <c>warmup_stage || !IS_PLAYER(it) || sv_itemstime == 2</c> — i.e. only spectators get times in a live
    /// non-warmup round unless <c>sv_itemstime==2</c>; a live player whose send-gate is closed gets the RESET
    /// table (Item_ItemsTime_ResetTimesForPlayer: -1 for absent item types, else 0) so its panel hides the
    /// countdowns. Reliable + small; resent to a peer only when ITS view changes (the table, the tier, or its
    /// own send-gate flipping on join/observe/spawn — covers QC's ClientConnect / MakePlayerObserver / PlayerSpawn
    /// hooks). The client decode mirrors this field order (<see cref="ClientNet.HandleItemsTime"/>).</summary>
    private VortexArena.Common.Gameplay.ItemstimeMutator? _cachedItemstimeMutator;
    private System.Collections.Generic.IReadOnlyDictionary<string, float>? _lastItemsTimeRef;
    private ulong _lastItemsTimeHash;

    private void SendItemsTime()
    {
        RecordDemoItemsTime(); // [T78 recorder gaps] the spectator's table into the recording (ServerNet.DemoLive.cs)
        if (TrySendReplayItemsTime()) // [T78 recorder gaps] a replay shows the recorded table
            return;
        _cachedItemstimeMutator ??= VortexArena.Common.Gameplay.Mutators.ByName("itemstime") as VortexArena.Common.Gameplay.ItemstimeMutator;
        if (_cachedItemstimeMutator is not { IsEnabled: true } itm)
            return;

        int tier = itm.Tier; // QC STAT(ITEMSTIME) = autocvar_sv_itemstime (0/1/2)
        bool warmup = _world.Warmup.WarmupStage;
        System.Collections.Generic.IReadOnlyDictionary<string, float> times = itm.CurrentTimes;

        // ItemstimeMutator.CurrentTimes is an immutable snapshot swapped only when contents change: reuse the
        // previous hash directly by reference instead of re-hashing every item name at 64 Hz.
        int itemCount = times.Count;
        ulong tableHash;
        if (ReferenceEquals(times, _lastItemsTimeRef))
        {
            tableHash = _lastItemsTimeHash;
        }
        else
        {
            tableHash = 14695981039346656037UL;
            if (times is Dictionary<string, float> concreteTimes)
            {
                foreach (KeyValuePair<string, float> kv in concreteTimes)
                {
                    ulong entryHash = 14695981039346656037UL;
                    string k = kv.Key;
                    for (int c = 0; c < k.Length; c++)
                        entryHash = (entryHash ^ k[c]) * 1099511628211UL;
                    int centi = (int)MathF.Round(kv.Value * 100f);
                    entryHash = (entryHash ^ unchecked((uint)centi)) * 1099511628211UL;
                    tableHash ^= entryHash;
                }
            }
            else
            {
                foreach (KeyValuePair<string, float> kv in times)
                {
                    ulong entryHash = 14695981039346656037UL;
                    string k = kv.Key;
                    for (int c = 0; c < k.Length; c++)
                        entryHash = (entryHash ^ k[c]) * 1099511628211UL;
                    int centi = (int)MathF.Round(kv.Value * 100f);
                    entryHash = (entryHash ^ unchecked((uint)centi)) * 1099511628211UL;
                    tableHash ^= entryHash;
                }
            }
            _lastItemsTimeRef = times;
            _lastItemsTimeHash = tableHash;
        }

        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null)
                continue;
            // QC IS_PLAYER(it): a live in-game client gets the table only in warmup or sv_itemstime==2; a
            // spectator/observer always gets it (Item_ItemsTime_SetTimesForAllPlayers send gate).
            bool sendFull = warmup || st.Player.IsObserver || tier == 2;

            // Per-peer dedup: resend the reliable message only when this peer's resolved view changed.
            var key = new ItemsTimeKey(true, tier, sendFull, itemCount, tableHash);
            if (key == st.LastItemsTimeKey)
                continue;
            st.LastItemsTimeKey = key;

            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.ItemsTime);
            _scratchWriter.WriteByte((byte)tier);
            _scratchWriter.WriteByte((byte)System.Math.Min(times.Count, 255));
            foreach (System.Collections.Generic.KeyValuePair<string, float> kv in times)
            {
                _scratchWriter.WriteString(kv.Key);
                // QC SetTimesForPlayer sends the real time; a gated-out live player gets the reset value. The
                // port's table only ever holds present items, so the reset value is the panel's "hide" sentinel -1.
                _scratchWriter.WriteFloat(sendFull ? kv.Value : -1f);
            }
            SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
    }

    private readonly System.Collections.Generic.List<VortexArena.Common.Gameplay.Waypoints.WaypointSprite> _wpScratch = new();
    private readonly System.Collections.Generic.List<VortexArena.Common.Gameplay.Waypoints.WaypointSprite> _wpVisible = new();

    private bool _havePortalBaseline, _mapPortalsChanged;
    private readonly List<WarpzoneStateWire.Entry> _mapPortals = new();
    private readonly List<WarpzoneStateWire.Entry> _lastPortals = new();

    // Ordered with the handshake. A joining peer needs a complete baseline even if
    // nothing moved this tick. Encode once per change, including the final unlink.
    private void SendMapPortals(PeerState? joining = null)
    {
        if (_world.GameType is EditorMode
            || (_world.Warpzones.Zones.Count == 0 && _lastPortals.Count == 0)) return;
        var zones = _world.Warpzones.Zones;
        _mapPortals.Clear();
        for (int i = 0; i < zones.Count; i++)
        {
            var z = zones[i];
            if (z.IsGunPortal && z.Owner is Player owner)
            {
                _mapPortals.Add(WarpzoneStateWire.GunEntry(z, NetIdFor(owner)));
                continue;
            }
            if (!_world.HasInlineModels || z.Owner is not null || z.Trigger is not { IsFreed: false } brush) continue;
            if (!VortexArena.Engine.Collision.BspWarpzoneViews.TryInlineModel(brush.Model, out int model)
                || (_world.MapBsp is { } bsp && model >= bsp.Models.Length) || model >= WarpzoneStateWire.GunBit) continue;
            int dest = 0;
            if (z.Linked && z.Partner is { Owner: null, Trigger: { IsFreed: false } exit })
                VortexArena.Engine.Collision.BspWarpzoneViews.TryInlineModel(exit.Model, out dest);
            _mapPortals.Add(new(model, dest, brush.Origin, brush.Angles, brush.Mins, brush.Maxs, z.InOrigin, z.InAngles));
        }
        if (_mapPortals.Count > WarpzoneStateWire.MaxZones) return;
        if (!_havePortalBaseline)
        {
            // A handshake can precede the first snapshot. Remember the exact
            // state sent so motion on the very next tick is never swallowed.
            _lastPortals.AddRange(_mapPortals);
            _havePortalBaseline = true;
            // A map without authored portals has no baseline until the first gun shot.
            if (joining is null && !_mapPortals.Exists(z => (z.Model & WarpzoneStateWire.GunBit) != 0)) return;
            _mapPortalsChanged = true;
        }
        else if (joining is null)
        {
            if (System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_mapPortals).SequenceEqual(
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_lastPortals))) return;
            _lastPortals.Clear();
            _lastPortals.AddRange(_mapPortals);
            _mapPortalsChanged = true;
        }
        if (joining is not null && _mapPortals.Count == 0) return;

        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.WarpzoneState);
        WarpzoneStateWire.Write(_scratchWriter, _mapPortals);
        foreach (var peer in _peers.Values)
            if (peer.Accepted && (joining is null || peer == joining))
                SendPacket(peer.PeerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    private void SendWarpzoneCameraPoses(PeerState? joiningPeer = null)
    {
        var baked = BakedWarpzoneCameras;
        if (baked is null)
            return;

        var overrides = _cameraPoseOverrides;
        overrides.Clear();
        foreach (int model in baked.Keys)
            if (model <= ushort.MaxValue)
                overrides[model] = null;
        foreach (WarpzoneCamera camera in _world.Warpzones.Cameras)
        {
            if (camera.Surface.IsFreed
                || !VortexArena.Engine.Collision.BspWarpzoneViews.TryInlineModel(camera.Surface.Model, out int model)
                || model > ushort.MaxValue)
                continue;
            var pose = camera.View;
            if (pose is not null && WarpzoneCameraWire.IsFinite(pose.Origin) && WarpzoneCameraWire.IsFinite(pose.Angles))
            {
                if (baked.TryGetValue(model, out var authored) && pose == authored)
                    overrides.Remove(model);
                else
                    overrides[model] = pose;
            }
        }

        if (overrides.Count == 0)
        {
            bool anyPeerHas = false;
            foreach (PeerState peer in _peers.Values)
            {
                if (peer.LastWarpzoneCameraPoses.Length > 0)
                {
                    anyPeerHas = true;
                    break;
                }
            }
            if (!anyPeerHas)
                return;
        }

        WarpzoneCameraWire.Entry[] entries = overrides.Count == 0
            ? Array.Empty<WarpzoneCameraWire.Entry>()
            : new WarpzoneCameraWire.Entry[overrides.Count];
        if (overrides.Count > 0)
        {
            int ei = 0;
            foreach (KeyValuePair<int, WarpzoneCamera.Pose?> entry in overrides)
                entries[ei++] = new WarpzoneCameraWire.Entry(entry.Key, entry.Value);
        }
        foreach (PeerState peer in _peers.Values)
        {
            if (!peer.Accepted || (joiningPeer is not null && joiningPeer != peer)
                || entries.AsSpan().SequenceEqual(peer.LastWarpzoneCameraPoses))
                continue;

            int start = 0;
            do
            {
                _scratchWriter.Reset();
                _scratchWriter.WriteByte((byte)NetControl.WarpzoneCameraPoses);
                WarpzoneCameraWire.WriteChunk(_scratchWriter, entries, start);
                SendPacket(peer.PeerId, _scratchWriter.WrittenSpan, reliable: true);
                start += WarpzoneCameraWire.EntriesPerChunk;
            } while (start < entries.Length);
            peer.LastWarpzoneCameraPoses = entries;

            if (_world.Services.Cvars.GetFloat("sv_warpzone_trace") != 0f)
                GD.Print($"[warpzone] sent {entries.Length} monitor pose override(s) to {peer.NetId}");
        }
    }

    private void SendOnslaughtDestruction()
    {
        if (TrySendReplayOnslaughtDestruction()) // a replay shows the recorded one
            return;
        OnslaughtDestruction? state = (_world.GameType as Onslaught)?.CpCombat.GeneratorDestruction;
        foreach (PeerState peer in _peers.Values)
        {
            if (!peer.Accepted || peer.Player is not { } player)
                continue;
            // ROUNDLOST is assigned to players and inherited by spectators following them.
            bool showCamera = state is not null && !(player.Spectatee ?? player).IsObserver;
            if (peer.LastOnslaughtDestruction == state && peer.LastOnslaughtCamera == showCamera)
                continue;
            peer.LastOnslaughtDestruction = state;
            peer.LastOnslaughtCamera = showCamera;
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.OnslaughtDestruction);
            OnslaughtDestructionWire.Write(_scratchWriter, state, showCamera);
            SendPacket(peer.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
    }

    /// <summary>Push the live waypoint sprites (QC the networked ENT_CLIENT_WAYPOINT entities) to each peer,
    /// filtered to what that peer may see (team/rule/predicate). The set is the persistent
    /// <see cref="VortexArena.Common.Gameplay.Waypoints.WaypointSprites"/> manager (player pings, deployed
    /// markers) merged with the gametype's per-tick objective rebuild (flags/points/keys via
    /// <c>GameType.CollectWaypoints</c>). Moving markers use best-effort snapshots. A peer's transition
    /// to no visible waypoints is reliable, including when team or visibility rules hide the last marker.</summary>
    private void SendWaypoints()
    {
        if (TrySendReplayWaypoints()) // [T78 recorder gaps] a replay shows the recorded sprites
            return;
        var mgr = VortexArena.Common.Gameplay.Waypoints.WaypointSprites.Active;
        _wpScratch.Clear();
        _world.GameType?.CollectWaypoints(_wpScratch);

        float now = _world.Time;
        RecordDemoWaypoints(mgr, _wpScratch, now); // [T78 recorder gaps] the spectator's sprites (ServerNet.DemoLive.cs)
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null)
                continue;
            Player peer = st.Player;

            // Gather the peer-visible subset (manager persistents + gametype objectives), capped to a byte count.
            _wpVisible.Clear();
            Player view = peer.Spectatee ?? peer;
            for (int wi = 0, wn = mgr.Count; wi < wn && _wpVisible.Count < 255; wi++)
            {
                var wp = mgr[wi];
                if (WaypointVisible(wp, view)) _wpVisible.Add(wp);
            }
            for (int wi = 0, wn = _wpScratch.Count; wi < wn && _wpVisible.Count < 255; wi++)
            {
                var wp = _wpScratch[wi];
                if (WaypointVisible(wp, view)) _wpVisible.Add(wp);
            }

            bool hasVisible = _wpVisible.Count != 0;
            if (!hasVisible && !st.SentVisibleWaypoints)
                continue;
            st.SentVisibleWaypoints = hasVisible;

            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.Waypoints);
            _scratchWriter.WriteLong(unchecked((int)++st.WaypointSequence));
            _scratchWriter.WriteFloat(now);
            _scratchWriter.WriteByte((byte)_wpVisible.Count);
            foreach (var wp in _wpVisible)
                WriteWaypointEntry(_scratchWriter, wp, view, now);
            SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: !hasVisible);
        }
    }

    /// <summary>One waypoint sprite as <see cref="NetControl.Waypoints"/> lists it, resolved for <paramref name="peer"/>
    /// (the teamplay image). Shared by the live send and the demo's spectator view (ServerNet.DemoLive.cs), so the two
    /// cannot drift apart. Field order mirrors <c>ClientNet.HandleWaypoints</c>.</summary>
    private static void WriteWaypointEntry(BitWriter w, VortexArena.Common.Gameplay.Waypoints.WaypointSprite wp,
        Player view, float now)
    {
        System.Numerics.Vector3 o = wp.Origin;
        w.WriteLong(wp.Id);
        w.WriteFloat(o.X);
        w.WriteFloat(o.Y);
        w.WriteFloat(o.Z);
        w.WriteByte((byte)(wp.Team & 0xFF));
        // QC Draw_WaypointSprite SPRITERULE_TEAMPLAY (waypointsprites.qc:514): a teamplay waypoint shows a
        // DIFFERENT image to own-team / enemy / spectator (model2 / model1 / model3). The port resolves it
        // here, per viewer, instead of networking the triple. Non-teamplay rules return SpriteName unchanged.
        string spriteFor = wp.SpriteFor((int)view.Team, view.IsObserver);
        w.WriteString(spriteFor);
        // QC packs the radar-icon byte: low 7 bits = m_radaricon (0/1), bit 7 = "ping now" (cnt|BIT(7)),
        // which the client turns into an expanding gfx/teamradar_ping ring. waypointsprites.qc:187-192.
        bool pinging = VortexArena.Common.Gameplay.Waypoints.WaypointSprites.IsPinging(wp);
        w.WriteByte((byte)((wp.RadarIcon & 0x7F) | (pinging ? 0x80 : 0)));
        if (pinging)
            w.WriteLong(unchecked((int)wp.PingSequence));
        w.WriteByte(Clamp255(wp.Color.X));
        w.WriteByte(Clamp255(wp.Color.Y));
        w.WriteByte(Clamp255(wp.Color.Z));
        w.WriteFloat(wp.Health);
        w.WriteFloat(VortexArena.Common.Gameplay.Waypoints.WaypointSprites.FadeAlpha(wp));
        w.WriteByte(wp.WpExtra is >= 0 and < 255 ? wp.WpExtra : 255);
        w.WriteFloat(wp.MaxDistance);
        w.WriteByte((byte)wp.DisplayFor(view, now));
    }

    private readonly System.Collections.Generic.List<VortexArena.Common.Gameplay.Onslaught.RadarLinkSegment> _radarLinkScratch = new();
    private bool _radarLinksWasNonEmpty;
    private uint _radarLinkSequence;

    /// <summary>Push the live Onslaught radar links (QC the networked ENT_CLIENT_RADARLINK entities) to every
    /// accepted peer so the team radar can draw the control-point/generator connection lines (QC
    /// draw_teamradar_link). The same graph is sent to every peer. Ordinary updates are best effort.
    /// The last empty graph is reliable so a peer can clear its HUD even after packet loss.</summary>
    private void SendRadarLinks()
    {
        if (TrySendReplayRadarLinks()) // [T78] a replay shows the recorded radar graph
            return;
        _radarLinkScratch.Clear();
        if (_world.GameType is VortexArena.Common.Gameplay.Onslaught ons)
            ons.CollectRadarLinks(_radarLinkScratch);

        if (_radarLinkScratch.Count == 0 && !_radarLinksWasNonEmpty)
            return; // link-less mode: never spam empty messages
        _radarLinksWasNonEmpty = _radarLinkScratch.Count > 0;

        int count = System.Math.Min(_radarLinkScratch.Count, 255);
        _scratchWriter.Reset();
        // [T78] The header layout is shared with the demo's recorded graph (DemoStateIndex.RadarLinksHeaderBytes).
        VortexArena.Net.Demo.DemoStateIndex.WriteRadarLinksHeader(_scratchWriter, (byte)NetControl.RadarLinks, ++_radarLinkSequence);
        _scratchWriter.WriteByte((byte)count);
        for (int i = 0; i < count; i++)
        {
            VortexArena.Common.Gameplay.Onslaught.RadarLinkSegment seg = _radarLinkScratch[i];
            _scratchWriter.WriteFloat(seg.A.X);
            _scratchWriter.WriteFloat(seg.A.Y);
            _scratchWriter.WriteByte((byte)(seg.TeamA & 0xFF));
            _scratchWriter.WriteFloat(seg.B.X);
            _scratchWriter.WriteFloat(seg.B.Y);
            _scratchWriter.WriteByte((byte)(seg.TeamB & 0xFF));
        }
        RecordDemoRadarLinks(_scratchWriter.WrittenSpan); // [T78]

        foreach (PeerState st in _peers.Values)
            if (st.Accepted && st.Player is not null)
                SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: count == 0);
    }

    private static byte Clamp255(float c) => (byte)System.Math.Clamp((int)(c * 255f), 0, 255);

    /// <summary>QC WaypointSprite_visible_for_player (waypointsprites.qc:982): a waypoint's team/rule/predicate
    /// gate for one viewer. Mirrors the QC control flow: personal-waypoint predicate first, then the SPECTATOR
    /// (sv_itemstime-gated) and the team-restricted DEFAULT branches.</summary>
    private bool WaypointVisible(VortexArena.Common.Gameplay.Waypoints.WaypointSprite wp, Player peer)
    {
        // QC IS_PLAYER(view): an in-game client (not an observer/spectator).
        bool isPlayer = !peer.IsObserver;

        // MUTATOR_HOOKFUNCTION(powerups, CustomizeWaypoint) (sv_powerups.qc:61): a flag/objective carrier holding
        // the Invisibility powerup is hidden from ENEMY radar — their waypoint sprite is restricted to their own
        // team. QC: IS_CLIENT(wp.owner) && (viewentity == viewer) && DIFF_TEAM(wp.owner, viewer)
        //          && StatusEffects_active(STATUSEFFECT_Invisibility, wp.owner). Only applies to real players
        // (a spectator is not "the view-entity", so they still see it — matches the QC e==player guard).
        if (wp.Owner is VortexArena.Common.Gameplay.Player carrier && isPlayer
            && (int)carrier.Team != (int)peer.Team
            && VortexArena.Common.Gameplay.StatusEffectsCatalog.ByName("invisibility") is { } invisDef
            && VortexArena.Common.Gameplay.StatusEffectsCatalog.Has(carrier, invisDef))
        {
            return false;
        }

        if (wp.VisibleForPlayer is not null) return wp.VisibleForPlayer(peer);
        switch (wp.Rule)
        {
            case VortexArena.Common.Gameplay.Waypoints.SpriteRule.Spectator:
            {
                // QC: hidden entirely when sv_itemstime == 0; for live players hidden unless warmup or sv_itemstime == 2.
                float itemstime = _world.Services.Cvars.GetFloat("sv_itemstime");
                if (itemstime == 0f)
                    return false;
                if (!_world.Warmup.WarmupStage && isPlayer && itemstime != 2f)
                    return false;
                return true;
            }
            case VortexArena.Common.Gameplay.Waypoints.SpriteRule.Teamplay:
                // QC Draw_WaypointSprite SPRITERULE_TEAMPLAY (waypointsprites.qc:514) is visible to EVERYONE — it
                // an empty sprite suppresses the world marker but leaves the radar icon visible.
                return wp.RadarIcon > 0 || !string.IsNullOrEmpty(wp.SpriteFor((int)peer.Team, !isPlayer));
            default: // SPRITERULE_DEFAULT
                // QC: a team-set Default waypoint is visible only to the same team AND only to live players.
                if (wp.Team != 0)
                {
                    if (wp.Team != (int)peer.Team)
                        return false;
                    if (!isPlayer)
                        return false;
                }
                return true;
        }
    }

    /// <summary>
    /// Drop a player from the server's per-player networking state — the bot-removal counterpart to
    /// <see cref="OnPeerDisconnected"/> (which only fires for real ENet peers). A removed bot leaves
    /// <see cref="GameWorld"/>'s client list (so the next snapshot delta despawns it on clients); this clears the
    /// id/antilag/baseline maps so they don't retain the dead player. Safe to call for any player (no-op if absent).
    /// </summary>
    public void ForgetPlayer(Player p)
    {
        p.TelemetryShot = null;
        if (_playerNetIds.TryRemove(p, out int oldNetId))
            _combatContext.RemovePlayer(oldNetId);
        _byPlayer.Remove(p);
        _antilag.Remove(p);
        _lastSnapOrigin.Remove(p);
        _statusBlob.Remove(p);
    }

    /// <summary>Send a reject reason and drop the peer (build mismatch / failed auth / full).</summary>
    private void Reject(int peerId, string reason)
    {
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.HandshakeReject);
        _scratchWriter.WriteString(reason);
        SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
        DisconnectPeer(peerId);
    }

    /// <summary>
    /// Tell a peer why it is being dropped, and drop it a moment AFTER the reason, not with it. Used when the
    /// mod offer drops a client (<see cref="DropForMod"/>).
    ///
    /// <see cref="Reject"/> sends the two together, and done that way the reason did not arrive: in a
    /// two-process run on 2026-10-08 the client showed "Lost connection to the server" and never logged the
    /// reject. Two things eat it. ENet's disconnect discards whatever is still queued for the peer
    /// (enet_peer_disconnect resets its queues), so the reason is thrown away before it is sent; and when it
    /// was flushed first, it reached the client in the same network poll as the disconnect, where Godot's
    /// ENet client closes itself and clears its received packets before the game has read them. So here the
    /// reason is sent now and the link is closed <see cref="RejectLingerSeconds"/> later; until then nothing
    /// the peer sends is acted on.
    ///
    /// Build-parity rejections also use this path so the mismatched client receives the reason.
    /// </summary>
    private void RejectAndDropLater(int peerId, string reason)
    {
        if (_peers.TryGetValue(peerId, out PeerState? st))
        {
            if (st.Rejected) return;
            st.Rejected = true;
        }
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.HandshakeReject);
        _scratchWriter.WriteString(reason);
        SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
        _pendingDrops.Add((peerId, WallSeconds + RejectLingerSeconds));
    }

    /// <summary>How long a rejected peer stays connected so that the reason can reach it. Long enough for a
    /// retransmission on a poor link; short enough that it does not matter that the peer is still there.</summary>
    private const double RejectLingerSeconds = 1.0;

    // Owned by the thread that owns _peers (Reject and PumpPendingDrops both run there).
    private readonly List<(int Peer, double At)> _pendingDrops = new();

    /// <summary>Once per host step: close the links of peers whose reason has had time to arrive. Only peers waiting for rejection are queued.</summary>
    private void PumpPendingDrops()
    {
        PumpDelayedRejects(); // [T80] wrong-password answers held back (ServerNet.Access.cs)
        PumpMapPackageInfo();
        if (_pendingDrops.Count == 0) return;
        double now = WallSeconds;
        for (int i = _pendingDrops.Count - 1; i >= 0; i--)
        {
            if (now < _pendingDrops[i].At) continue;
            int peerId = _pendingDrops[i].Peer;
            _pendingDrops.RemoveAt(i);
            if (!_peers.ContainsKey(peerId)) continue;                 // it left by itself meanwhile
            DisconnectPeer(peerId);
            // Forget the peer now rather than when the transport reports the link closed: ENet frees a peer's
            // channels the moment a disconnect is requested, and every snapshot sent to it until the close is
            // confirmed logs an engine error. The transport's own event, when it comes, finds nothing to do.
            OnPeerDisconnectedCore(peerId);
        }
    }

    private void HandleHandshake(int peerId, ref BitReader r)
    {
        if (!_peers.TryGetValue(peerId, out PeerState? st) || st.Accepted)
            return;

        uint clientParity = r.ReadULong();
        st.PendingName = r.ReadString();
        var publicKey = r.ReadBytes(r.ReadUShort()).ToArray(); // the client's identity public key (SPKI)
        st.Intent = HandshakeWire.ReadIntent(ref r);           // [T80] tail: play or spectate (absent = play)
        st.Features = HandshakeWire.ReadClientFeatures(ref r);  // [T80] tail: what the client understands (absent = none)
        uint serverParity = NetProtocol.BuildParity();

        if (clientParity != serverParity)
        {
            // build-parity gate: mismatched content/protocol — reject with a reason and drop.
            RejectAndDropLater(peerId, $"build mismatch (server 0x{serverParity:X8}, client 0x{clientParity:X8})");
            GD.Print($"[ServerNet] peer {peerId} REJECTED: parity {clientParity:X8} != {serverParity:X8}.");
            return;
        }

        // build OK — issue a session-auth challenge (SessionAuth). We admit the player only once it proves
        // ownership of its public identity key by signing this challenge (replaces d0_blind_id, ADR-0011).
        st.PendingPublicKey = publicKey;
        st.AuthChallenge = ServerChallenge.NewChallenge();
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.HandshakeChallenge);
        _scratchWriter.WriteUShort(st.AuthChallenge.Length);
        _scratchWriter.WriteBytes(st.AuthChallenge);
        HandshakeWire.WriteChallengeFlags(_scratchWriter, JoinChallengeFlags()); // [T80] tail: password wanted?
        SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    private void HandleAuth(int peerId, ref BitReader r)
    {
        if (!_peers.TryGetValue(peerId, out PeerState? st) || st.Accepted || st.AuthChallenge is null || st.PendingPublicKey is null)
            return;

        var signature = r.ReadBytes(r.ReadUShort()).ToArray();
        if (!r.BadRead)
            st.PasswordProof = HandshakeWire.ReadPasswordProof(ref r); // [T80] tail: join-password proof
        if (r.BadRead || !ServerChallenge.Verify(st.PendingPublicKey, st.AuthChallenge, signature))
        {
            Reject(peerId, "identity verification failed");
            GD.Print($"[ServerNet] peer {peerId} REJECTED: bad auth signature.");
            return;
        }
        st.IdentityFingerprint = PlayerIdentity.ComputeFingerprint(st.PendingPublicKey);
        st.IsLocalHost = _localClientFingerprint is { Length: > 0 } local && local == st.IdentityFingerprint;
        // [T80] password / allowlist / spectator pool / relay redirect, then DP SV_ConnectClient's full-server
        // check against the maxplayers seats (watch-only spectators excluded). JoinGate owns the order.
        if (!AdmitThroughJoinGate(peerId, st))
            return;
        st.AuthChallenge = null;

        // Validate/sanitize the requested client name (strip emojis/PUA/controls and require minimum readable length).
        string rawRequestedName = st.PendingName;
        PlayerNameValidationResult nameCheck = PlayerNamePolicy.Validate(rawRequestedName);
        string acceptedName = PlayerNamePolicy.EnsureValid(rawRequestedName, fallback: $"Player{peerId}");
        bool nameWasAdjusted = !string.IsNullOrEmpty(rawRequestedName) && (!nameCheck.IsValid || !string.Equals(rawRequestedName, acceptedName, StringComparison.Ordinal));

        // admit: create the player on the world's client roster (spawns it via PutClientInServer).
        ClientManager.ClientInfo info;
        _peerInTransition = peerId;
        try
        {
            info = _world.Clients.ClientConnect(isBot: false,
                netName: acceptedName,
                netAddress: st.IsLocalHost ? "local" : st.Address,
                persistentId: st.IdentityFingerprint);
        }
        finally { _peerInTransition = -1; }
        if (!info.IsConnected)
        {
            string reason = _world.Services.Cvars.GetFloat("g_ban_telluser") != 0f
                ? "You are banned from this server."
                : "banned";
            RejectAndDropLater(peerId, reason);
            return;
        }
        info.SpectatorOnly = st.SpectatorOnly;
        info.MustPlay = st.MustPlay;
        st.Player = info.Player;
        st.NetId = NetIdFor(info.Player);
        st.Accepted = true;
        if (_world.GameType is EditorMode && peerId != NetTransport.LocalLoopbackPeerId)
        {
            st.AwaitingEditorSnapshot = true;
            _pendingEditorSnapshotPeers.Enqueue(peerId);
        }
        if (_world.Services.Cvars.GetString("sv_join_notices").Length > 0)
            st.JoinNoticeAt = _world.Time + 1f;
        _byPlayer[info.Player] = st;

        // the client's stable network entity id is a small allocated id (NOT the large ENet peer id). The owner
        // uses it to pick + exclude its own state from the snapshot.
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.HandshakeAccept);
        _scratchWriter.WriteUShort(st.NetId);                     // your net entity id
        _scratchWriter.WriteFloat(1f / _world.Simulation.TickSeconds); // LIVE server tick RATE in Hz (1/dt) for client timing
        _scratchWriter.WriteString(_serverName);                   // server display name (for the client UI)
        // The current map + gametype so a pure remote client can load the BSP itself — rendering the world and
        // building its own prediction collision (NetGame.LoadClientMapFromServer). ClientNet.HandleAccept reads
        // these two strings in this exact order, right after the server name.
        _scratchWriter.WriteString(_world.Services.Cvars.GetString("mapname"));
        _scratchWriter.WriteString(_world.GameType?.RegistryName ?? "dm");
        // Presentation only, in the same per-peer reliable accept as the map and server name.
        WelcomeBriefing.Write(_scratchWriter, _world.BuildJoinWelcomeDetails());
        string warpzoneKey = _world.GameType is EditorMode ? ""
            : VortexArena.Engine.Collision.BspWarpzoneViews.PredictionKey(
                _world.HasInlineModels ? _world.MapBsp?.Entities ?? _world.MapEntityFields : null, _world.Warpzones);
        WriteAcceptReplayTail(_scratchWriter, warpzoneKey, st); // the optional warpzone key, then [T80] the replay flag
        SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
        if (_mapPackageResolver?.Current is { } activeMapPkg)
            SendMapPackageInfo(peerId, st, activeMapPkg);
        else if ((st.Features & HandshakeWire.ClientFeatures.MapPackageInfo) != 0)
            _allPeersNotifiedMapPackage = false;
        if (_mapTransitionAnnounced)
            SendPacket(peerId, stackalloc byte[] { (byte)NetControl.MapTransition }, reliable: true);
        SendActiveFireballBlasts(peerId);

        // [W14a-QW4] QC ClientInit_misc (server/client.qc:907): right after the accept, send the per-server
        // gameplay-constant bundle (the welcome/accept handshake leg) so a pure remote client has the constants the
        // hook/arc/trueaim/damagepush/armor/fog paths read.
        SendClientInit(st);
        SendQuickMenuFile(peerId);
        foreach (string sample in _world.Services.SoundImpl.PrecachedSamples)
            SendSoundPrecache(peerId, sample);
        if (warpzoneKey.Length == 0 || _mapPortalsChanged || _world.Warpzones.Zones.Any(z => z.IsGunPortal)) SendMapPortals(st);
        SendWarpzoneCameraPoses(st);

        // Offer this server's mod, if it has one. The offer itself goes out on the next PumpMods.
        _mods?.PeerAccepted(peerId, WallSeconds);
        if (_antiCheatTelemetry is not null && !info.Player.IsBot)
            info.Player.TelemetryShot = OnTelemetryShotFired;

        if (nameWasAdjusted)
            SendPrint(peerId, $"^3Your name was adjusted to \"{info.Player.NetName}\" ({nameCheck.ErrorReason ?? "invalid player name"}).");

        GD.Print($"[ServerNet] peer {peerId} accepted as '{info.Player.NetName}' (netId {peerId}, id {st.IdentityFingerprint[..8]}).");
    }

    internal VirtualFileSystem? ContentVfs { get; set; }

    private MapPackageResolver? _mapPackageResolver;
    private MapPackageInfo? _lastSentMapPackage;
    private bool _allPeersNotifiedMapPackage = true;
    private volatile bool _mapPackageRefreshRequested;

    /// <summary>
    /// Begin resolving and off-thread SHA-256 hashing of the active map's <c>.pk3</c> package so joining clients
    /// that support <see cref="HandshakeWire.ClientFeatures.MapPackageInfo"/> receive its download URL and hash
    /// without stalling the simulation thread.
    /// </summary>
    public void BeginResolveActiveMapPackage()
    {
        _mapPackageResolver ??= new MapPackageResolver(msg => GD.Print($"[ServerNet] {msg}"));
        var cv = _world.Services.Cvars;
        _mapPackageResolver.BeginResolve(
            ContentVfs,
            cv.GetString("mapname"),
            cv.GetString("sv_master_catalog_url"),
            cv.GetString("sv_curl_defaulturl"));
        _allPeersNotifiedMapPackage = false;
    }

    private void SendMapPackageInfo(int peerId, PeerState st, MapPackageInfo pkg)
    {
        if ((st.Features & HandshakeWire.ClientFeatures.MapPackageInfo) == 0)
            return;
        _scratchWriter.Reset();
        MapPackageWire.WritePacket(_scratchWriter, pkg);
        SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
        st.SentMapPackageInfo = true;
    }

    private void PumpMapPackageInfo()
    {
        if (_mapPackageRefreshRequested)
        {
            _mapPackageRefreshRequested = false;
            BeginResolveActiveMapPackage();
        }
        MapPackageInfo? pkg = _mapPackageResolver?.Current;
        if (pkg is null)
            return;
        if (!ReferenceEquals(pkg, _lastSentMapPackage))
        {
            _lastSentMapPackage = pkg;
            _allPeersNotifiedMapPackage = false;
            foreach (PeerState peer in _peers.Values)
                peer.SentMapPackageInfo = false;
        }
        if (_allPeersNotifiedMapPackage)
            return;
        foreach (KeyValuePair<int, PeerState> kv in _peers)
        {
            PeerState st = kv.Value;
            if (!st.Accepted || st.SentMapPackageInfo)
                continue;
            SendMapPackageInfo(kv.Key, st, pkg);
        }
        _allPeersNotifiedMapPackage = true;
    }

    private void SendQuickMenuFile(int peerId)
    {
        string file = _world.Services.Cvars.GetString("sv_quickmenu_file");
        if (!VortexArena.Legacy.Csqc.LegacyQcHost.IsSafePath(file) || ContentVfs?.Exists(file) != true)
            return;

        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.QuickMenuFile);
        _scratchWriter.WriteString(file);
        SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    private void SendOnslaughtRadar(Player player)
    {
        if (_byPlayer.TryGetValue(player, out PeerState? peer) && peer.Accepted)
            SendPacket(peer.PeerId, stackalloc byte[] { (byte)NetControl.OnslaughtRadar }, reliable: true);
    }

    private void HandleInputFrame(int peerId, ref BitReader r)
    {
        if (!_peers.TryGetValue(peerId, out PeerState? st) || !st.Accepted || st.Player is null)
            return;

        // The client leads its input frame with the newest snapshot it decoded; that closes the delta loop so
        // the server deltas the next snapshot against a baseline this client provably holds.
        st.SnapHistory.Ack((ushort)r.ReadUShort());

        // ...then the server-time stamp of the snapshot the client is responding to (its LatestServerTime).
        // Measured RTT = receive-time − that stamp — the faithful port of DP's
        // host_client->ping = cmd.receivetime - cmd.time (sv_user.c:847), in the SERVER clock domain on both
        // ends (the snapshot left the server at echoedTime and this input came back now), so there is no
        // client/server clock-offset error. Exponentially smoothed (DP networks a similarly-filtered ping).
        float echoedServerTime = r.ReadFloat();
        if (!r.BadRead && echoedServerTime > 0f)
        {
            float rtt = _world.Time - echoedServerTime;
            if (rtt < 0f) rtt = 0f;                 // clock/order skew → no rewind (antilag_getlag lag<0.001 → 0)
            if (!st.HasRtt) { st.MeasuredRtt = rtt; st.HasRtt = true; }
            else
            {
                st.RttJitter += (MathF.Abs(rtt - st.MeasuredRtt) - st.RttJitter) * RttSmoothing;
                st.MeasuredRtt += (rtt - st.MeasuredRtt) * RttSmoothing; // 1st-order low-pass
            }
        }

        // Per-frame (variable-dt) input mode for this client (see PeerState.PerFrameInput). Client-authoritative
        // for its own input cadence; the server still clamps each command's dt + caps the per-tick budget when it
        // drains. Position on the wire matches ClientNet.SendInput: snapAck, echoedServerTime, THIS flag, count.
        st.PerFrameInput = r.ReadByte() != 0;

        int count = r.ReadByte();
        _freshCommands.Clear();
        for (int i = 0; i < count; i++)
        {
            InputCommand cmd = InputCommand.Deserialize(ref r);
            if (r.BadRead)
                break;
            DbgRecv++;            // net_input_trace diagnostic
            // dedup by seq: the client sends a redundant tail; only enqueue commands we haven't processed and
            // haven't already queued (keep the queue monotonic in seq).
            if (cmd.Seq > st.LastProcessedSeq && cmd.Seq > st.HighestQueuedSeq)
            {
                if (st.PerFrameInput && st.Pending.Count >= MovementTimeBudget.MaxPerFrameQueuedCommands)
                {
                    InputCommand dropped = st.Pending.Dequeue();
                    if (dropped.Seq > st.LastProcessedSeq)
                        st.LastProcessedSeq = dropped.Seq;
                }
                st.Pending.Enqueue(cmd);
                st.HighestQueuedSeq = cmd.Seq;
                DbgEnqueued++;     // net_input_trace diagnostic
                cmd.DeltaTime = ClampCommandTime(cmd.DeltaTime);
                _freshCommands.Add(cmd);
            }
        }
        st.ViewTimes.Record(_freshCommands, _world.Time, _world.Simulation.TickSeconds);
    }

    // The new commands of the input frame being read; reused between frames.
    private readonly List<InputCommand> _freshCommands = new();

    private static float ClampCommandTime(float dt)
        => dt < PerFrameMinCommandDt ? PerFrameMinCommandDt : dt > PerFrameMaxCommandDt ? PerFrameMaxCommandDt : dt;

    // =====================================================================================
    //  Input feed (GameWorld.InputProvider)
    // =====================================================================================

    /// <summary>
    /// Supply the next authoritative movement input for <paramref name="p"/> this tick (QC the received move
    /// command). Pops the oldest un-applied <see cref="InputCommand"/> from the client's queue and converts it
    /// to a <see cref="MovementInput"/>; if the queue has starved (packet loss / client hitch) it repeats the
    /// last input so held movement keys keep the player moving rather than stuttering to a stop.
    /// </summary>
    private IMovementInput ProvideInput(Player p)
    {
        if (!_byPlayer.TryGetValue(p, out PeerState? st))
            return LiveZero();

        // QC applies exactly ONE usercmd per player per server frame; movement (SV_PlayerPhysics) and the weapon
        // driver (W_WeaponFrame) both read that same command. GameWorld calls InputProvider twice per tick — once
        // for movement, once for the weapon frame — so resolve/dequeue only on the FIRST call of a sim tick and
        // return the cached command on the second. (_world.Time is constant within a sim tick and advances each
        // tick, so it keys the per-tick cache.) Otherwise the queue drains at 2x and LastProcessedSeq over-acks
        // inputs whose movement never ran, corrupting predict/reconcile + antilag under input-queue jitter.
        float now = _world.Time;
        if (st.TickInput is not null && st.TickInputTime == now)
            return st.TickInput;

        // Per-frame (variable-dt) client: drain ALL pending commands this tick into the per-command movement batch
        // + a merged once-per-tick input, instead of the legacy one-command-per-tick below.
        if (st.PerFrameInput)
            return ProvideInputPerFrame(st, p, now);

        // Persistent-backlog gentle drain (complements the hard Trim below — it closes the 3–7-deep "dead zone"
        // the trim's >7 trigger leaves untouched). Sample the queue depth's recent MINIMUM over a trailing window;
        // if even the minimum stays above the jitter floor, a client hitch left a STANDING backlog (1-in-1-out
        // preserves it forever = permanent input latency). Bleed ONE command per tick until the floor is reached. A
        // healthy low-fps client drains its bursts to ~empty between packets, so its recent-min is low and it is
        // NEVER bled — only a stuck post-hitch backlog is. A bled command acks + dispatches its impulse unsimulated,
        // exactly the Trim contract (both ends agree the move never ran — a brief reconcile warp, like DP).
        const int backlogWindowTicks = 36; // ~0.5 s at 72 Hz — long enough that a healthy client hits its low min
        st.LegacyMinDepth = Math.Min(st.LegacyMinDepth, st.Pending.Count);
        if (++st.LegacyDepthSamples >= backlogWindowTicks)
        {
            st.LegacyPersistentFloor = st.LegacyMinDepth == int.MaxValue ? 0 : st.LegacyMinDepth;
            st.LegacyMinDepth = int.MaxValue;
            st.LegacyDepthSamples = 0;
        }
        if (st.LegacyPersistentFloor > InputQueuePolicy.LegacyTrimResidual
            && st.Pending.Count > InputQueuePolicy.LegacyTrimResidual)
        {
            InputCommand bleed = st.Pending.Dequeue();
            if (bleed.Seq > st.LastProcessedSeq)
                st.LastProcessedSeq = bleed.Seq;       // ack unsimulated → client stops replaying it
            if (bleed.Impulse != 0 && !p.IsObserver)
                _world.Commands.Execute($"impulse {bleed.Impulse}", isServerConsole: false, caller: p);
            st.LegacyPersistentFloor--;                // account for the bleed so we drain ~1 command/tick to the floor
            if (Log.WillTrace)
                Log.Trace($"[ServerNet] standing input backlog bled for '{p.NetName}': now {st.Pending.Count} (post-hitch latency drain)");
        }

        // LEGACY queue bound (DP sv_clmovement_inputtimeout). Producer and consumer both pace at exactly
        // 72 Hz, so the queue length never shrinks on its own — a client hitch's burst (up to 18 commands
        // per long frame, while the sim's B3 soft-cap + spiral guard run/drop FEWER catch-up ticks) would
        // otherwise become PERMANENT input latency (fire/jump executing queue-length ticks late for the
        // rest of the match, compounding with every further hitch — the felt "projectile leaves 0.5 s after
        // the click"). Past the abnormal-depth trigger, discard the OLDEST commands down to a small jitter
        // floor: dropped seqs still ack (client prediction stops replaying them — both ends agree the
        // movement never happened, the same brief reconcile warp DP shows), and their one-shot impulses
        // still dispatch so a hitch can't eat a weapon switch.
        if (st.Pending.Count > InputQueuePolicy.MaxLegacyQueuedCommands)
        {
            _droppedImpulseScratch.Clear();
            int before = st.Pending.Count;
            uint highestDropped = InputQueuePolicy.Trim(st.Pending,
                InputQueuePolicy.MaxLegacyQueuedCommands, InputQueuePolicy.LegacyTrimResidual,
                _droppedImpulseScratch);
            if (highestDropped > st.LastProcessedSeq)
                st.LastProcessedSeq = highestDropped;
            if (!p.IsObserver)
                foreach (int imp in _droppedImpulseScratch)
                    _world.Commands.Execute($"impulse {imp}", isServerConsole: false, caller: p);
            if (Log.WillTrace)
                Log.Trace($"[ServerNet] input backlog trimmed for '{p.NetName}': {before} -> {st.Pending.Count} " +
                          "(client hitch burst; surplus consumed unsimulated)");
            Prof.Event($"net: input backlog trimmed {before} -> {st.Pending.Count} ({p.NetName})");
        }

        InputCommand cmd;
        if (st.Pending.Count > 0)
        {
            cmd = st.Pending.Dequeue();
            var san = SanitizeClientCommand(p, ref cmd, _world.Simulation.FrameTime, _world.Simulation.FrameTime);
            RecordVxacInput(st, p, in cmd, now, starvedRepeat: false, san);
            CaptureFollowStep(st, p, ref cmd);
            st.Last = cmd;
            st.HasLast = true;
            st.LastProcessedSeq = cmd.Seq;     // ack cursor: highest input we've applied

            // C2S impulse (QC usercmd.impulse → ImpulseCommands): a fresh command may carry a one-shot weapon
            // switch/reload number. Dispatch it ONCE, here on dequeue (this is the FIRST ProvideInput call of the
            // tick — the second call returns the cached TickInput above, so it never re-runs), through the GATED
            // impulse command path (Commands.CmdImpulse → DispatchImpulse keeps the game_stopped / timeout /
            // round-not-started guards faithful) → WeaponImpulses.Handle. Then ZERO it on st.Last so the
            // starve-repeat below (which reuses st.Last when the queue drains) doesn't re-fire it every starved
            // tick — exactly QC's CS(this).impulse = 0 (impulse.qc:377). The Seq-dedup already drops the
            // redundant input tail, so this processes the impulse exactly once.
            //
            // T44: for an OBSERVER (spectator free-flight) the impulse is NOT a weapon command — the speed-step
            // impulses (1-19/200-209/220-229) drive the spectator-speed ladder in PlayerPhysics.SpectatorControl,
            // which reads it off the MovementInput. So skip the weapon dispatch for observers and let the impulse
            // ride into ToMovementInput(cmd, p) below (cmd keeps it; only st.Last is cleared). In QC the spectator
            // branch handles the impulse BEFORE weapon impulses for non-players (physics.qc:58-62), and weapon
            // impulses don't apply to a spectator anyway. We still ZERO st.Last so the starve-repeat doesn't
            // re-step the ladder every starved tick (QC's CS(this).impulse = 0 after spectator_control consumes it).
            if (cmd.Impulse != 0)
            {
                if (!p.IsObserver)
                    _world.Commands.Execute($"impulse {cmd.Impulse}", isServerConsole: false, caller: p);
                InputCommand last = st.Last;
                last.Impulse = 0;
                st.Last = last;
            }
        }
        else if (st.HasLast)
        {
            cmd = st.Last;                      // starved: repeat the last input (held keys keep moving)
            RecordVxacInput(st, p, in cmd, now, starvedRepeat: true, default);
        }
        else
        {
            st.TickInput = LiveZero();
            st.TickInputTime = now;
            return LiveZero();
        }

        IMovementInput resolved = ToMovementInput(cmd, p);

        // +use rising edge (QC PlayerUseKey, client.qc): board/exit a vehicle on the RELEASED->PRESSED edge of
        // the +use button. PlayerUseKey is edge-driven in DP (fired once per press), so detecting the edge here
        // — once per sim tick, since this is the FIRST ProvideInput call of the tick (the cached-return above
        // guards the W_WeaponFrame second call) — keeps a HELD +use from boarding then immediately exiting then
        // re-boarding. Routed to the server-authoritative VehicleBoarding.UseKey (Common-side, headless).
        bool useDown = resolved.ButtonUse;
        if (useDown && !st.UsePrevDown)
            UseKeyEdge(p);
        st.UsePrevDown = useDown;

        st.TickInput = resolved;
        st.TickInputTime = now;
        return resolved;
    }

    // Per-frame (variable-dt) guardrails. The client already clamps each command's dt to the SAME bounds before
    // stamping it (NetGame.MinInputDt/MaxInputDt) so re-clamping here is a no-op for an honest client and keeps
    // client prediction in lockstep; it only tames a buggy/cheating client. The per-tick budget caps how much
    // simulated time one server tick may drain (drain the rest next tick) so a flooded queue can't fast-forward.
    private const float PerFrameMinCommandDt = PerFrameInputPacer.MinCommandDt;
    private const float PerFrameMaxCommandDt = PerFrameInputPacer.MaxSubStepDt;
    // Diagnostic counters surfaced by net_input_trace (see NetGame [nettrace]). Cumulative, all peers: DbgRecv =
    // input commands deserialized off the wire; DbgEnqueued = passed the seq-dedup into a per-peer queue; DbgBatch =
    // drained into a movement batch. recv≫enq ⇒ heavy redundancy or dup; enq≫batch ⇒ queue not draining. Single
    // increments on the hot path — negligible; left always-on so the trace reads true the instant it's enabled.
    public int DbgRecv, DbgEnqueued, DbgBatch;

    private const float PerFrameTickBudget = 0.25f;

    /// <summary>
    /// The time the clients have had to make commands in: real time scaled by <c>slowmo</c>. Unlike the world's
    /// time it also counts what an overloaded server dropped, so those clients stay within <see cref="PeerState.MoveBudget"/>.
    /// </summary>
    private double _movementClock;

    /// <summary>
    /// Per-frame (variable-dt) input drain — DP's process-queued-client-moves. Dequeues ALL pending commands for
    /// this tick (up to <see cref="PerFrameTickBudget"/> simulated seconds), building <see cref="PeerState.TickBatch"/>
    /// (one movement input per command, integrated with its own clamped dt by OnClientMove) AND the MERGED
    /// once-per-tick input the single-call readers use: the LATEST command's angles/wish-move with the OR of every
    /// drained command's buttons (so a fire pressed in ANY sub-frame reaches this tick's weapon driver). Impulses
    /// dispatch per command (rapid weapon switches); the +use edge + starve-repeat mirror the legacy path.
    /// </summary>
    private IMovementInput ProvideInputPerFrame(PeerState st, Player p, float now)
    {
        st.TickBatch.Clear();
        st.MoveBudget.Refill(_movementClock);
        InputButtons mergedButtons = InputButtons.None;
        InputCommand last = default;
        bool any = false;
        float consumed = 0f;

        while (st.Pending.Count > 0 && consumed < PerFrameTickBudget)
        {
            InputCommand cmd = st.Pending.Dequeue();
            // Deterministically sanitize untrusted client input (NaN/Inf/range/clock-budget guards) before
            // movement or statistics see it. Honest commands stay bit-for-bit unchanged → prediction lockstep.
            var san = SanitizeClientCommand(p, ref cmd, PerFrameMinCommandDt, PerFrameMaxCommandDt);
            RecordVxacInput(st, p, in cmd, now, starvedRepeat: false, san);
            float dt = cmd.DeltaTime;

            CaptureFollowStep(st, p, ref cmd);
            st.Last = cmd;
            st.HasLast = true;
            st.LastProcessedSeq = cmd.Seq;

            // Impulse: dispatch once per command (the enqueue Seq-dedup already drops the redundant tail), then zero
            // it on st.Last so the starve-repeat can't re-fire it — exactly the legacy path, per command. Observers
            // keep the impulse on the dequeued cmd (it rides the batch entry into SpectatorControl's speed ladder).
            // A weapon impulse rides the batch too: GameWorld applies it at its own command, between the shots of
            // the commands around it.
            if (cmd.Impulse != 0)
            {
                if (!p.IsObserver && !WeaponImpulses.ActsOnWeapons(cmd.Impulse))
                    _world.Commands.Execute($"impulse {cmd.Impulse}", isServerConsole: false, caller: p);
                InputCommand z = st.Last; z.Impulse = 0; st.Last = z;
            }

            // Real-time movement budget: honest clients (including after network jitter/loss bursts) stay inside
            // their allowance + reserve. A speed-cheating client sending >1× command time per real second gets its
            // excess commands consumed unsimulated (Seq still acks so prediction reconciles back).
            if (st.MoveBudget.TryConsume(dt))
            {
                consumed += dt;
                st.TickBatch.Add(ToMovementInput(cmd, p));
                DbgBatch++; // net_input_trace diagnostic
            }
            mergedButtons |= cmd.TypedButtons;
            last = cmd;
            any = true;
        }

        if (!any)
        {
            // No queued command this world tick. This is EITHER a soft-capped EXTRA tick within a render frame (the
            // frame's real commands already drained on its first tick) OR a genuinely starved frame (client hitch /
            // packet loss). In BOTH cases the player must NOT advance on a FABRICATED command. The old "starve-
            // repeat" stepped the player on these ticks, advancing it MORE than the client predicted — and below the
            // sim rate that happens on every render frame, desyncing client vs server every frame (the catharsis
            // rubberband; see ListenServerDiagnosisTests). Path B = COMMAND-DRIVEN movement: leave the batch EMPTY
            // so OnClientMove runs ZERO moves; the player advances only by real commands, in lockstep with the
            // client (which also only predicted real commands). The held state still drives the once-per-tick MERGED
            // input below (view angles + weapon frame continue) — only the MOVEMENT is withheld.
            if (st.HasLast)
            {
                last = st.Last;
                mergedButtons = st.Last.TypedButtons;
                // Intentionally NOT adding to st.TickBatch — no fabricated movement step (the Path B fix).
            }
            else
            {
                st.TickInput = LiveZero();
                st.TickInputTime = now;
                return LiveZero(); // never had input → nothing to drive the weapon frame either
            }
        }

        // MERGED once-per-tick input: the latest command's angles/wish-move (freshest aim + intent) carrying the OR
        // of every drained command's buttons, at the tick frametime (the weapon driver/regen run once per tick).
        // Drives p.Angles, the dead-respawn buttons, the vehicle input and W_WeaponFrame.
        InputCommand mergedCmd = last;
        mergedCmd.Buttons = (int)((mergedButtons & ~InputButtons.Drag) | (last.TypedButtons & InputButtons.Drag));
        mergedCmd.Impulse = 0;
        mergedCmd.DeltaTime = _world.Simulation.TickSeconds;   // one merged command spans exactly this tick
        IMovementInput merged = ToMovementInput(mergedCmd, p);

        // +use rising edge from the merged state (once per tick, like the legacy path).
        bool useDown = merged.ButtonUse;
        if (useDown && !st.UsePrevDown)
            UseKeyEdge(p);
        st.UsePrevDown = useDown;

        st.TickInput = merged;
        st.TickInputTime = now;
        return merged;
    }

    /// <summary>
    /// The +use rising-edge dispatcher (QC PlayerUseKey, client.qc): the engine fires PlayerUseKey once per press
    /// and every interested mutator/gametype hooks it. VehicleBoarding handles seated exit / vehicle boarding first;
    /// if no vehicle consumed the key it fires <see cref="MutatorHooks.FirePlayerUseKey"/> which reaches CTF flag
    /// passing/requesting/throwing, Keepaway/Nexball drops, and KeyHunt key drops without double-firing on exit.
    /// </summary>
    private void UseKeyEdge(Player p)
    {
        VehicleBoarding.UseKey(p);
    }

    /// <summary>
    /// The per-command movement batch drained for <paramref name="p"/> THIS tick (per-frame mode) — one entry per
    /// real client command, each integrated with its own dt by OnClientMove. In per-frame mode this is returned
    /// even when EMPTY (a soft-capped extra tick / a starved frame): an empty batch means "the player runs ZERO
    /// moves this tick" (Path B command-driven movement — no fabricated starve-repeat), which is distinct from the
    /// LEGACY/no-net case (null → OnClientMove runs the single merged InputProvider command). Built by
    /// <see cref="ProvideInputPerFrame"/>, which OnClientMove triggers via its first InputProvider call.
    /// </summary>
    private IReadOnlyList<IMovementInput>? TickMovementBatch(Player p)
    {
        if (!_byPlayer.TryGetValue(p, out PeerState? st))
            return null;
        if (!st.PerFrameInput || st.TickInputTime != _world.Time)
            return null; // legacy / not drained this tick → caller runs the single merged command
        return st.TickBatch; // per-frame: the real commands (possibly empty → zero moves, never fabricated)
    }

    // Boxed ONCE into the interface (the hot ProvideInput paths return/store the same boxed object instead
    // of re-boxing the struct on every IMovementInput-typed assignment) and RE-boxed only when sys_ticrate
    // changes the live tick length — one allocation per rate change, zero steady-state. Single-writer: only
    // the server tick thread calls LiveZero.
    private static IMovementInput ZeroInput = new MovementInput { FrameTime = SimulationLoopTicRate };

    /// <summary>The shared boxed zero input, FrameTime following the live tick (sys_ticrate).</summary>
    private IMovementInput LiveZero()
    {
        if (ZeroInput.FrameTime != _world.Simulation.TickSeconds)
            ZeroInput = new MovementInput { FrameTime = _world.Simulation.TickSeconds };
        return ZeroInput;
    }

    // Scratch for the legacy input-queue trim (one-shot impulses carried by dropped commands); ProvideInput
    // runs on the sim thread only, so one shared buffer is safe.
    private readonly List<int> _droppedImpulseScratch = new(4);

    private static MovementInput ToMovementInput(in InputCommand c, Player p)
    {
        InputButtons b = c.TypedButtons;
        return new MovementInput
        {
            ViewAngles = p.WarpFrame.ToRoom(c.ViewAngles),
            // Rescale the normalized (±1) wish-move to wish-velocity units via the fixspeed value a live Base
            // client runs with — max(sv_maxspeed, sv_maxairspeed) = 360 stock (sys_phys_fixspeed stuffcmd; see
            // WishMoveScaling). MUST use the SAME scaling the client predictor (EntityMovementStep) uses or
            // prediction and authority disagree.
            MoveValues = WishMoveScaling.Scale(c.Forward, c.Side, c.Up),
            FrameTime = c.DeltaTime > 0f ? c.DeltaTime : SimulationLoopTicRate,
            ButtonJump = (b & InputButtons.Jump) != 0,
            ButtonCrouch = (b & InputButtons.Crouch) != 0,
            ButtonAttack1 = (b & InputButtons.Attack) != 0,
            ButtonAttack2 = (b & InputButtons.Attack2) != 0,
            ButtonUse = (b & InputButtons.Use) != 0,
            ButtonDrag = (b & InputButtons.Drag) != 0,
            // PHYS_INPUT_BUTTON_HOOK — the +hook / offhand-fire button, driving the offhand-weapon think
            // (grapple hook, offhand blaster, nade prime/throw) in WeaponFireDriver.Frame.
            ButtonHook = (b & InputButtons.Hook) != 0,
            // PHYS_INPUT_BUTTON_ZOOM — the +zoom bind. The rifle reads it (via the slot's ButtonZoom mirror)
            // to re-aim a scoped shot straight from the eye (rifle.qc:16-20). The wire bit is already sent by
            // the client (NetGame.cs InputButtons.Zoom); this is the missing server-side decode.
            ButtonZoom = (b & InputButtons.Zoom) != 0,
            // PHYS_INPUT_BUTTON_CHAT — the client is typing (chat prompt / console open). The client sends this
            // bit even while it has otherwise gone input-inactive (movement zeroed), so the typing flag actually
            // reaches the server. PlayerPhysics writes it onto player.ButtonChat, which the camp-check typecheck
            // gate, the type-frag classifier, spawn-near-teammate and monster-typefrag all consult.
            Typing = (b & InputButtons.Chat) != 0,
            // Carry the one-shot impulse (QC CS(this).impulse) so the spectator free-flight speed ladder
            // (PlayerPhysics.SpectatorControl) sees it. For a live PLAYER the impulse was already dispatched as
            // a weapon command in ProvideInput; PlayerPhysics' spectator branch is gated on IsObserver, so this
            // value is simply ignored by the player movement path (no double-processing). For an OBSERVER
            // ProvideInput skips that weapon dispatch, so the speed-step impulse (1-19/200-229) survives here.
            Impulse = c.Impulse,
            CommandSeq = c.Seq,
        };
    }

    // =====================================================================================
    //  Snapshot broadcast
    // =====================================================================================

    /// <summary>
    /// Send one snapshot per accepted client. Each snapshot carries: the server time, the recipient's acked
    /// input seq, their own full-precision authoritative state (the reconcile seed) + the movevars block when the
    /// physics changed, then a <b>delta-compressed</b> entity section (only spawned/changed/removed entities
    /// since this client's last-acked snapshot — <see cref="ServerSnapshotHistory"/>). The owner's own entity is
    /// excluded (the client predicts it). The entity set is built once per tick + the teleport bit detected.
    /// </summary>
    private int _broadcastCvarVer = int.MinValue;
    private bool _cachedCullEntitiesPvs;
    private LosCullSettings _cachedLosCull = LosCullSettings.Default;
    private bool _cachedEnforceDeterministic;
    private bool _cachedRadarShowEnemies;
    private bool _cachedSimpleItems = true;

    private AntiCheat.InputSanitizeResult SanitizeClientCommand(
        Player p, ref InputCommand cmd, float minDt, float maxDt)
    {
        if (p.IsBot)
            return default;
        NVec3 angles = cmd.ViewAngles;
        float fwd = cmd.Forward;
        float side = cmd.Side;
        float up = cmd.Up;
        float dt = cmd.DeltaTime;
        var res = _world.AntiCheat.SanitizeAndTrackInput(
            p, ref angles, ref fwd, ref side, ref up, ref dt, (float)_world.ClientTime, minDt, maxDt,
            _cachedEnforceDeterministic);
        cmd.ViewAngles = angles;
        cmd.Forward = fwd;
        cmd.Side = side;
        cmd.Up = up;
        cmd.DeltaTime = dt;
        if (res.HadInvalidFields && Log.WillTrace)
            Log.Trace($"[AntiCheat] sanitized invalid client InputCommand from '{p.NetName}' (slot {p.PlayerId}).");
        else if (res.ClockBudgetExceeded && Log.WillTrace)
            Log.Trace($"[AntiCheat] client clock budget exceeded for '{p.NetName}' (slot {p.PlayerId}).");
        return res;
    }

    private void RecordVxacInput(
        PeerState st, Player p, in InputCommand cmd, float now, bool starvedRepeat, AntiCheat.InputSanitizeResult san)
    {
        var vxac = _antiCheatTelemetry;
        if (vxac is null || !vxac.Active || p.IsBot)
            return;

        using (Prof.Sample("net.vxac"))
        {
            var flags = VortexArena.Net.AntiCheat.VxacInputFlags.None;
            if (_world.AntiCheat.IsFixAngleSuppressed(p, now))
                flags |= VortexArena.Net.AntiCheat.VxacInputFlags.FixAngleSuppressed;
            if (p.OnGround)
                flags |= VortexArena.Net.AntiCheat.VxacInputFlags.OnGround;
            if (p.IsDucked)
                flags |= VortexArena.Net.AntiCheat.VxacInputFlags.Ducked;
            if (p.IsDead || p.IsObserver)
                flags |= VortexArena.Net.AntiCheat.VxacInputFlags.DeadOrObserver;
            if (starvedRepeat)
                flags |= VortexArena.Net.AntiCheat.VxacInputFlags.StarvedRepeat;
            if (san.HadInvalidFields)
                flags |= VortexArena.Net.AntiCheat.VxacInputFlags.InvalidSanitized;
            if (san.ClockBudgetExceeded)
                flags |= VortexArena.Net.AntiCheat.VxacInputFlags.ClockBudgetExceeded;

            float pingMs = st.HasRtt ? st.MeasuredRtt * 1000f : 0f;
            float lossPct = _peerNetStats.TryGetValue(st.PeerId, out var ns) ? ns.Loss * 100f : 0f;
            float jitterMs = st.HasRtt && _peerNetStats.TryGetValue(st.PeerId, out var ns2)
                ? MathF.Abs(ns2.PingMs - pingMs)
                : 0f;

            vxac.TryRecordInputSubstep(new VortexArena.Net.AntiCheat.VxacInputSubstep
            {
                Tick = _vxacTick,
                ServerTime = now,
                SlotId = (ushort)Math.Clamp(st.NetId, 0, ushort.MaxValue),
                Flags = flags,
                ViewPitch = cmd.ViewAngles.X,
                ViewYaw = cmd.ViewAngles.Y,
                ViewRoll = cmd.ViewAngles.Z,
                Forward = cmd.Forward,
                Side = cmd.Side,
                Up = cmd.Up,
                Buttons = (ushort)(cmd.Buttons & 0xFFFF),
                Impulse = (byte)Math.Clamp(cmd.Impulse, 0, 255),
                WeaponId = (byte)Math.Clamp(HeldWeaponId(p), 0, 255),
                CmdDt = cmd.DeltaTime,
                OriginX = p.Origin.X,
                OriginY = p.Origin.Y,
                OriginZ = p.Origin.Z,
                VelX = p.Velocity.X,
                VelY = p.Velocity.Y,
                VelZ = p.Velocity.Z,
                SmoothedPingMs = pingMs,
                PacketLossPct = lossPct,
                JitterMs = jitterMs,
            });
        }
    }

    private void OnTelemetryShotFired(Player shooter, Weapon? weapon)
    {
        var vxac = _antiCheatTelemetry;
        if (vxac is null || !vxac.Active || shooter.IsBot || shooter.IsObserver)
            return;

        using (Prof.Sample("net.vxac"))
        {
            float now = _world.Time;
            int shooterNetId = NetIdForPlayer(shooter);
            NVec3 origin = shooter.Origin + shooter.ViewOfs;
            VortexArena.Common.Math.QMath.AngleVectors(shooter.Angles, out NVec3 forward, out NVec3 right, out NVec3 up);

            ushort targetSlot = 0;
            var hitFlags = VortexArena.Net.AntiCheat.VxacShotFlags.None;
            float normX = float.NaN;
            float normY = float.NaN;
            float dist = 0f;
            float targetSpeed = 0f;
            float firstLosAgeMs = -1f;
            float lastSoundAgeMs = -1f;
            float angleErrDeg = -1f;

            try
            {
                LagComp.Begin(shooter, force: true);
                hitFlags |= VortexArena.Net.AntiCheat.VxacShotFlags.LagCompActive;
                TraceResult trace = Api.Trace.Trace(origin, NVec3.Zero, NVec3.Zero,
                    origin + forward * WeaponFiring.CurrentMaxShotDistance, MoveFilter.Normal, shooter);
                dist = (trace.EndPos - origin).Length();
                if (trace.Ent is Player targetPlayer && !ReferenceEquals(targetPlayer, shooter))
                {
                    int targetNetId = NetIdForPlayer(targetPlayer);
                    targetSlot = (ushort)Math.Clamp(targetNetId, 0, ushort.MaxValue);
                    hitFlags |= VortexArena.Net.AntiCheat.VxacShotFlags.HitPlayer;
                    NVec3 proj = HitPlots.ProjectNormalized(origin, targetPlayer, forward, right, up, trace.EndPos);
                    normX = proj.X;
                    normY = proj.Y;
                    dist = proj.Z;
                    targetSpeed = targetPlayer.Velocity.Length();
                    NVec3 targetCenter = targetPlayer.Origin + (targetPlayer.Mins + targetPlayer.Maxs) * 0.5f;
                    angleErrDeg = ServerCombatContextTracker.AngleErrorDegrees(origin, forward, targetCenter);
                    if (_combatContext.TryGetPairVisibility(shooterNetId, targetNetId, out bool inPvs, out bool hasLos))
                    {
                        if (inPvs) hitFlags |= VortexArena.Net.AntiCheat.VxacShotFlags.TargetInPvs;
                        if (hasLos) hitFlags |= VortexArena.Net.AntiCheat.VxacShotFlags.TargetHasLos;
                    }
                    firstLosAgeMs = _combatContext.GetFirstLosAgeMs(shooterNetId, targetNetId, now);
                    lastSoundAgeMs = _combatContext.GetLastSoundAgeMs(targetNetId, now);
                }
            }
            finally
            {
                LagComp.End();
            }

            vxac.TryRecordShotEngagement(new VortexArena.Net.AntiCheat.VxacShotEngagement
            {
                Tick = _vxacTick,
                ServerTime = now,
                ShooterSlot = (ushort)Math.Clamp(shooterNetId, 0, ushort.MaxValue),
                TargetSlot = targetSlot,
                WeaponId = (byte)Math.Clamp(WeaponOrder.ToXonoticRegistryId(weapon?.NetName), 0, 255),
                HitFlags = hitFlags,
                HitboxNormX = normX,
                HitboxNormY = normY,
                Distance = dist,
                ShooterSpeed = shooter.Velocity.Length(),
                TargetSpeed = targetSpeed,
                TargetFirstLosAgeMs = firstLosAgeMs,
                TargetLastSoundAgeMs = lastSoundAgeMs,
                PreAimAngleErrorDeg = angleErrDeg,
            });
        }
    }

    private void BroadcastSnapshots()
    {
        float now = _world.Time;

        int cvarVer = _world.Services.CvarsImpl.ChangeVersion;
        if (cvarVer != _broadcastCvarVer || _moveVars is null)
        {
            _broadcastCvarVer = cvarVer;
            string antilag = _world.Services.Cvars.GetString("g_antilag");
            _antilagMode = string.IsNullOrEmpty(antilag) ? 2 : (int)_world.Services.Cvars.GetFloat("g_antilag");
            _antilagNudge = _world.Services.Cvars.GetFloat("g_antilag_nudge");
            _moveVars = MoveVarsBlock.Capture(_world.Services.Cvars);
            _moveVarsHash = MoveVarsBlock.Hash(_moveVars);
            _cachedCullEntitiesPvs = _world.Services.Cvars.GetFloat("sv_cullentities_pvs") != 0f;
            _cachedLosCull = LosCullSettings.FromCvars(_world.Services.Cvars);
            _cachedEnforceDeterministic = _world.Services.Cvars.GetFloat("sv_anticheat_enforce_deterministic") != 0f;
            _cachedRadarShowEnemies = _world.Services.Cvars.GetFloat("radar_showenemies") != 0f;
            _cachedSimpleItems = _world.Services.Cvars.GetString("sv_simple_items") is not { Length: > 0 }
                || _world.Services.Cvars.GetFloat("sv_simple_items") != 0f;
        }

        BuildEntitySet(now);

        // [T62] Demo tap: record the omniscient per-tick entity set (the data free-cam replay needs — spec §4
        // "record server-side, not in-eye") before any per-client PVS filtering/delta below can narrow it.
        // Runs every advanced tick independent of connected clients — a 0-bot listen server still records.
        DemoSink?.RecordTick(now, _entityScratch);
        // scoreboard: mirror the authoritative team totals into the score table so its Version reflects team
        // changes too, then snapshot every player's networked columns + the team totals once (same to all).
        BuildScoreboard();
        DemoTapAfterScoreboard(); // [T78] record angles/scores/edges; in a replay, swap in the recorded score blocks

        _snapshotSeq++;
        if (_snapshotSeq == 0) _snapshotSeq = 1; // 0 is the "no baseline" sentinel
        _vxacTick++;

        bool cullEntitiesPvs = _cachedCullEntitiesPvs;
        bool radarShowEnemies = _cachedRadarShowEnemies;
        bool teamplay = _world.GameType?.TeamGame ?? false;

        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null)
                continue;

            Player owner = st.Player;
            RelayBeginPeer(st); // [T80] a relay viewer off the live edge gets its own DVR's score blocks (ServerNet.Relay.cs)
            if (st.JoinNoticeAt is float noticeAt && now >= noticeAt)
            {
                st.JoinNoticeAt = null;
                var cvars = _world.Services.Cvars;
                if (JoinNotice.Create(cvars.GetFloat("sv_join_notices_time"), cvars.GetString("sv_join_notices")) is { } notice)
                {
                    _scratchWriter.Reset();
                    _scratchWriter.WriteByte((byte)NetControl.JoinNotice);
                    notice.Write(_scratchWriter);
                    SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
                }
            }
            if (owner.FixAngle)
            {
                _scratchWriter.Reset();
                _scratchWriter.WriteByte((byte)NetControl.FixAngle);
                FixAngleWire.Write(_scratchWriter, owner.FixAngleAngles);
                SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
                owner.FixAngle = false;
            }
            _snapshotWriter.Reset();
            _snapshotWriter.WriteByte((byte)NetControl.Snapshot);
            _snapshotWriter.WriteFloat(now);
            _snapshotWriter.WriteULong(st.LastProcessedSeq);       // ack: the last input we ran for this client

            // owner-replicated state (full precision — aim/position fidelity matters for prediction).
            _snapshotWriter.WriteUShort(st.NetId);                 // owner net id (echo, lets the client confirm)
            WriteOwnerState(_snapshotWriter, owner, st);

            // movevars: send the block only when this client's physics is stale (steady-state = one bool).
            bool sendMoveVars = st.LastMoveVarsHash != _moveVarsHash;
            _snapshotWriter.WriteBool(sendMoveVars);
            if (sendMoveVars)
            {
                MoveVarsBlock.Serialize(_snapshotWriter, _moveVars);
                st.LastMoveVarsHash = _moveVarsHash;
            }

            // [v7] per-peer preset-RESOLVED physics (T54 — QC Physics_ClientOption, player.qc:18-42): when this
            // client's g_physics_clientselect resolution deviates from the global block, send the resolved
            // vector (hash-gated like the movevars block); when the deviation ENDS (preset back to default /
            // clientselect turned off) send ONE count-0 block so the client clears its PredictionOverride.
            // Steady state either way is a single false bool. The same vector drives the server sim via
            // MovementParameters.PresetProvider (ResolvePresetVector), so authority and prediction agree.
            {
                float[]? resolved = ResolvePresetVector(owner);
                uint resolvedHash = resolved is null ? 0u : MoveVarsBlock.Hash(resolved);
                bool sendResolved = st.LastResolvedVarsHash != resolvedHash;
                _snapshotWriter.WriteBool(sendResolved);
                if (sendResolved)
                {
                    MoveVarsBlock.Serialize(_snapshotWriter, resolved ?? System.Array.Empty<float>());
                    st.LastResolvedVarsHash = resolvedHash;
                    if (_world.Services.Cvars.GetFloat("developer") != 0f)
                        GD.Print($"[ServerNet] resolved physics block → {owner.NetName}: "
                                 + (resolved is null ? "cleared (back to global)" : $"hash 0x{resolvedHash:X8}"));
                }
            }

            // ScoreInfo (the per-mode label/flag layout + gametype/teamplay): send the block only when the layout
            // changed since this client last got it — a gametype/mode switch (else one bool). MUST precede the
            // scoreboard block so the client applies the labels BEFORE deserializing the per-player columns, or the
            // first post-switch scoreboard frame would be dropped on a layout-hash mismatch (QC sends ScoreInfo on
            // its own linked entity; here both ride the snapshot, so order is the guarantee). Always sent on the
            // first snapshot to a client (SentScoreInfo=false) so a remote --connect client gets the layout even if
            // it equals the default hash.
            bool sendScoreInfo = !st.SentScoreInfo || st.LastScoreInfoHash != _scoreInfoHash;
            _snapshotWriter.WriteBool(sendScoreInfo);
            if (sendScoreInfo)
            {
                WriteScoreInfoBlock(_snapshotWriter); // [T78] the recorded layout in a replay
                st.LastScoreInfoHash = _scoreInfoHash;
                st.SentScoreInfo = true;
            }

            // scoreboard: send the block only when a score changed since this client last got it (one bool
            // otherwise). The block also carries THIS viewer's item-pickup tally (QC's per-viewer Inventory
            // entity), which changes independently of any score — so the gate covers both.
            CollectItemStats(owner, _itemStatsScratch, out uint itemStatsHash);
            bool sendScores = st.LastScoreVersion != _scoreVersion || st.LastItemStatsHash != itemStatsHash;
            _snapshotWriter.WriteBool(sendScores);
            if (sendScores)
            {
                WriteScoreboardBlock(_snapshotWriter); // [T78] the recorded scoreboard in a replay
                st.LastScoreVersion = _scoreVersion;
                st.LastItemStatsHash = itemStatsHash;
            }

            // Gametype status (T53): the per-mode round/objective HUD stats — QC STAT(REDALIVE..PINKALIVE)
            // (CA/FT), STAT(OBJECTIVE_STATUS) (the KH key pack), eliminatedPlayers (scoreboard grey-out) and
            // survivalStatuses (role + hunter disclosure). The block is PERSONALIZED per recipient (the KH
            // "31 = self" slot, the SURV hunter visibility), so serialize per peer into a scratch and hash-gate
            // (steady-state cost = one bool; QC's equivalent is stat delta-compression + linked-entity SendFlags).
            _modeStatusScratch.Reset();
            bool haveModeStatus = VortexArena.Net.GametypeStatusBlock.Capture(
                _modeStatusScratch, _world.GameType, owner, _world.Clients.Players, NetIdFor,
                roundStarted: _world.Rounds is { IsRoundStarted: true });
            haveModeStatus = ReplayModeStatus(st, haveModeStatus); // [T78 recorder gaps] a replay shows the recorded block
            uint modeStatusHash = haveModeStatus ? VortexArena.Net.GametypeStatusBlock.Hash(_modeStatusScratch.WrittenSpan) : 0u;
            bool sendModeStatus = haveModeStatus && st.LastModeStatusHash != modeStatusHash;
            _snapshotWriter.WriteBool(sendModeStatus);
            if (sendModeStatus)
            {
                _snapshotWriter.WriteBytes(_modeStatusScratch.WrittenSpan);
                st.LastModeStatusHash = modeStatusHash;
            }

            // [T57 accuracy] — the owner's per-weapon accuracy byte array (QC ENT_CLIENT_ACCURACY, owner-only)
            // is a PER-OWNER payload, so it is written/read at the END of the owner block (WriteOwnerState's
            // append-at-END slot), NOT here in the broadcast entity-shared region.

            // delta-compressed entity section (everyone but the recipient's own entity). DP-faithful per-client
            // PVS cull (sv_cullentities_pvs): out-of-PVS entities are dropped from THIS client's set and the
            // delta encoder removes them against its baseline (re-spawning them when they return into view).
            IReadOnlyDictionary<int, NetEntityState> sendSet = RelayPeerEntities(st, now) // [T80] relay DVR / go-live snap
                ?? RelevantEntitiesFor(st, owner, st.NetId, cullEntitiesPvs, radarShowEnemies, teamplay);
            // v14: the recipient's OWN entity is included (it used to be excluded via excludeEntNum). The client
            // never interpolates it — ClientNet.HandleSnapshot diverts it into LocalState, the decoded own-entity
            // slice every "watched == self" consumer reads (viewmodel anim frame/colors, vortex glow, powerup
            // status timers, hitsound damage diff, the own name tag). Matches Base, where CSQC receives the local
            // player's own entity too.
            st.SnapHistory.EncodeSnapshot(_snapshotWriter, sendSet, _snapshotSeq);
            LedgeMotionWire.Write(_snapshotWriter, owner.Ledge);

            // Snapshots are normally unreliable (latest-wins, loss-tolerant), but the FIRST frame to a client is a
            // full baseline of every networked entity (all of the map's static items at once) and exceeds the
            // unreliable MTU until the client's first ack lets the server delta-compress against it. An oversized
            // unreliable packet is lossy (fragmented, any lost fragment drops the whole frame) — so a dropped
            // baseline would leave the client missing static items until they next change (rare). Promote any
            // over-MTU snapshot to the reliable channel (ENet fragments it losslessly); the client dispatches by
            // the leading control byte regardless of channel. Scoreboard/layout changes also ride the reliable
            // channel: the next delta omits their payload, so losing this one can freeze a joined player's old row.
            ReadOnlySpan<byte> snapshot = _snapshotWriter.WrittenSpan;
            SendPacket(st.PeerId, snapshot,
                reliable: sendScoreInfo || sendScores || snapshot.Length > NetProtocol.MaxUnreliablePayload);
            SendAttachedDamage(st, sendSet, now);
        }
        RelayEndPeers(); // [T80] restore the shared score blocks
        if (DemoSink is not null)
            SendAttachedDamage(null, _entityScratch, now); // [T78 recorder gaps] every hit on the omniscient set, recorded
        _attachedDamageHits.Clear();
    }

    /// <summary>The attached-damage hits on what <paramref name="visible"/> holds, to <paramref name="peer"/>; with no
    /// peer, into the demo tap instead ([T78 recorder gaps]: the omniscient set, so a replay viewer sees every hit).</summary>
    private void SendAttachedDamage(PeerState? peer, IReadOnlyDictionary<int, NetEntityState> visible, float now)
    {
        if (_attachedDamageHits.Count == 0)
            return;

        _eventWriter.Reset();
        _eventWriter.WriteByte((byte)NetControl.EventBundle);
        int countPosition = ReserveCount(_eventWriter);
        int count = 0;
        int lastShot = 0;
        foreach (var (hit, spawnParity, shooter, tag) in _attachedDamageHits)
        {
            if (hit.Target.IsFreed || hit.Target is Player player && player.SpawnParity != spawnParity)
                continue;

            int targetId = NetIdForEntity(hit.Target);
            if (!visible.TryGetValue(targetId, out NetEntityState state)
                || (state.ModelIndex == 0 && string.IsNullOrEmpty(state.Model))
                || state.Alpha == 255 || state.Kind == NetEntityKind.Projectile)
                continue;

            int shot = shooter is not null && ReferenceEquals(shooter, peer?.Player) ? tag : 0;
            if (shot != lastShot)
            {
                VortexArena.Net.ShotTag.WriteEffectRecord(_eventWriter, shot, ownFlash: false);
                lastShot = shot;
                count++;
            }
            new AttachedDamageWire(targetId, hit.WeaponId, hit.HitOffset, hit.Damage, now,
                (state.Flags & NetEntityFlags.SpawnParity) != 0).Write(_eventWriter);
            count++;
            if (_eventWriter.Length + 4 + AttachedDamageWire.BodyLength + VortexArena.Net.ShotTag.EffectRecordSize
                > NetProtocol.MaxUnreliablePayload)
            {
                PatchCount(_eventWriter, countPosition, count);
                EmitAttachedDamage(peer);
                _eventWriter.Reset();
                _eventWriter.WriteByte((byte)NetControl.EventBundle);
                countPosition = ReserveCount(_eventWriter);
                count = 0;
                lastShot = 0;
            }
        }
        if (count > 0)
        {
            PatchCount(_eventWriter, countPosition, count);
            EmitAttachedDamage(peer);
        }
    }

    private DamagetextMutator? _damageNumbers;

    /// <summary>Send the damage numbers of this tick to everyone who may see them (QC write_damagetext).</summary>
    private void SendDamageNumbers()
    {
        _damageNumbers ??= Mutators.ByName("damagetext") as DamagetextMutator;
        if (_damageNumbers?.DrainPending() is not { Count: > 0 } events)
            return;
        float tier = _world.Services.Cvars.GetFloat("sv_damagetext");
        foreach (PeerState peer in _peers.Values)
        {
            if (!peer.Accepted || peer.Player is not { } viewer)
                continue;
            int count = 0;
            int countPosition = 0;
            foreach (DamageTextEvent hit in events)
            {
                bool own = ReferenceEquals(hit.Attacker, viewer);
                if (!DamagetextMutator.ShouldShowTo(tier, own, viewer.IsObserver && viewer.Spectatee is null,
                        viewer.Spectatee is { } watched && ReferenceEquals(hit.Attacker, watched)))
                    continue;
                int target = NetIdForEntity(hit.Target);
                if (target == 0)
                    continue; // clients do not know it, and refuse a message that names nobody
                if (count == 0)
                {
                    _scratchWriter.Reset();
                    _scratchWriter.WriteByte((byte)NetControl.DamageNumbers);
                    countPosition = ReserveCount(_scratchWriter);
                }
                Weapon? weapon = Weapons.ByName(VortexArena.Common.Gameplay.Damage.DeathTypes.WeaponNetNameOf(hit.DeathType));
                new VortexArena.Net.DamageNumberWire(target, weapon?.RegistryId ?? -1, hit.Flags,
                    hit.Health, hit.Armor, hit.Potential, hit.Position,
                    own ? VortexArena.Net.ShotTag.For(hit.Seq, hit.Index) : 0).Write(_scratchWriter);
                count++;
            }
            if (count == 0)
                continue;
            PatchCount(_scratchWriter, countPosition, count);
            SendPacket(peer.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
    }

    /// <summary>Whether this player may be told the health of the enemies in view, to predict their own kills.</summary>
    private bool PredictsKills(Player player)
        => !player.IsObserver
        && VortexArena.Common.Gameplay.Prediction.PredictedWeaponSettings.Allows(_world.Services.Cvars.GetFloat("sv_predict_kills"),
            _world.Commands.GetClientCvarFloat(player, "cl_predict_kills") != 0f)
        && _world.Services.Cvars.GetFloat("sv_predict_hits") != 0f
        && _world.Services.Cvars.GetFloat("sv_predict_weapons") != 0f;

    private void EmitAttachedDamage(PeerState? peer)
    {
        if (peer is null)
            DemoSink?.RecordEventPacket(_eventWriter.WrittenSpan, reliable: false);
        else
            SendPacket(peer.PeerId, _eventWriter.WrittenSpan, reliable: false);
    }

    /// <summary>The memoized "&lt;classname&gt; &lt;netname&gt; [bouncing] [&lt;nadetype&gt;]" catalog key a
    /// model-less projectile networks in its (otherwise unused) model field so the client's
    /// <c>ProjectileCatalog</c> picks the right type. Cached so the per-tick entity build allocates nothing.</summary>
    private string ProjectileCatalogKey(string className, string netName, bool bouncing, int nadeBonusType)
    {
        int nadeKey = className == "nade" ? nadeBonusType : 0;
        if (string.IsNullOrEmpty(netName) && !bouncing && nadeKey == 0)
            return className;
        var key = (className, netName ?? "", bouncing, nadeKey);
        if (!_projKeyCache.TryGetValue(key, out string? combined))
        {
            combined = string.IsNullOrEmpty(netName) ? className : $"{className} {netName}";
            if (bouncing)
                combined += " bouncing";
            if (nadeKey != 0)
            {
                var def = VortexArena.Common.Gameplay.Nades.NadeRegistry.ById(nadeKey);
                if (def is not null && def.Id != 0)
                    combined += " " + def.NetName;
            }
            _projKeyCache[key] = combined;
        }
        return combined;
    }

    private readonly Dictionary<int, Entity> _onslaughtShields = new();

    /// <summary>
    /// Build this tick's networked entity set (keyed by net id) from the player roster, stamping the teleport
    /// bit on any entity whose one-tick origin jump exceeds <see cref="TeleportTickDistance"/> (a teleport or
    /// respawn, which the client must snap to rather than lerp across). Reused dictionary — no per-tick alloc.
    /// </summary>
    private void BuildEntitySet(float now)
    {
        _entityScratch.Clear();
        _entityBounds.Clear();
        _onslaughtShields.Clear();
        _scratchHasOwnerPrivate = false;
        // sv_simple_items: whether this server lets its players draw pickups as flat icons (yes unless it says no).
        bool simpleItems = _cachedSimpleItems;

        // [T63] Replay injection (spec §6): the recorded set REPLACES the live scan — a replay world has no
        // match players (all humans are observers, skipped below) and its own map entities must not shadow the
        // recording. CopyEntities samples at the PLAYHEAD (spec §3's two-clock model — the playhead advances at
        // realDelta×speed in NetGame._Process while `now`/snapshot time keeps real-time, so pause/slow/fast render
        // smoothly), remaps recorded ids clear of live spectators, and stamps Teleported on the first post-seek
        // copy so the client snaps instead of lerping the gap. No bounds are filled, so the per-client PVS cull
        // conservatively keeps every recorded entity; antilag rings are pointless here (no shooting).
        if (ReplaySource is not null)
        {
            ReplaySource.CopyEntities(_entityScratch, now); // [T76] `now` rebases recorded absolute times
            return;
        }

        // QC world.qc:EndFrame records antilag history at `altime` (time + frametime*(1+g_antilag_nudge)), NOT at
        // the bare current time — so the ring aligns with the time the client will see this frame. Compute it once.
        float altime = LagCompensation.RecordTime(now, SimulationLoopTicRate, _antilagNudge);

        IReadOnlyList<Player> players = _world.Clients.Players;
        for (int i = 0; i < players.Count; i++)
        {
            Player p = players[i];

            // An OBSERVER (connected but not yet joined) has no live body — it's never spawned, so it would
            // otherwise be networked as a ghost player at the world origin. QC only puts live players in the
            // CSQCModel player stream; skip observers here so no client sees a phantom at (0,0,0).
            if (p.IsObserver)
                continue;

            int netId = NetIdFor(p); // humans AND bots get a stable id (bots aren't in _byPlayer)

            // Detect a teleport/respawn (a one-tick origin jump past the threshold) ONCE, up front — it both flags
            // the snapshot (so the client snaps instead of lerping) and, faithful to PutPlayerInServer's
            // antilag_clear(this, CS(this)) (client.qc:858), wipes this player's lag-comp ring so the next shot
            // can't rewind a freshly-spawned/teleported player back to their corpse for ~0.4s.
            bool teleported = _lastSnapOrigin.TryGetValue(p, out NVec3 prev)
                              && (p.Origin - prev).Length() > TeleportTickDistance;

            // [sv-antilag.clear.on_spawn] Explicit antilag_clear request from the spawn/teleport/vehicle-board
            // lifecycle (PutPlayerInServer sets Entity.AntilagNeedsClear, port of PutClientInServer's
            // antilag_clear, client.qc:858). This catches a (re)spawn/teleport that lands WITHIN the
            // TeleportTickDistance heuristic's threshold of the previous origin — which the jump test alone
            // would miss, leaving stale history that could rewind a fresh player toward its corpse. One-shot.
            bool explicitClear = p.AntilagNeedsClear;
            p.AntilagNeedsClear = false;

            // record the position history for lag compensation (antilag_record(it, CS(it), altime)).
            if (!_antilag.TryGetValue(p, out AntilagBuffer? hist))
            {
                hist = new AntilagBuffer();
                _antilag[p] = hist;
            }
            if (teleported || explicitClear)
            {
                hist.Clear();                 // antilag_clear: drop pre-teleport history before recording the new pos
                _lastSnapOrigin.Remove(p);    // forget the pre-jump origin so the post-jump baseline is this frame's
            }
            hist.Store(altime, p.Origin);

            var s = new NetEntityState
            {
                EntNum = netId,
                Kind = NetEntityKind.Player,
                ModelIndex = p.ModelIndex,
                CountdownIndicator = _world.PlayerStates.Of(p).VisibleCountdown,
                Frame = (int)p.Frame,
                Skin = (int)p.Skin,
                Origin = p.Origin,
                Angles = p.Angles,
                // [lean] the playermodel lean offset (PlayerLean.Step, GameWorld.OnPlayerPostThink) — a
                // render-only angle transform the client composes onto the body basis. Zero for a player at
                // constant velocity / with lean disabled, so the EntityField.Lean bit stays clear then.
                Lean = p.LeanAngles,
                Ragdoll = p.RagdollPose,
                Hat = p.CosmeticHat,
                Cape = p.CosmeticCape,
                // The remote player's velocity drives the client-side locomotion pick (LocomotionBlend.SelectLegs
                // → run/walk/idle) for the skeletal PlayerModel — exactly as CSQC's animdecide derives walk/run
                // from the networked velocity. Without it every remote velocity reads 0 and (combined with the
                // OnGround flag below) the bot is frozen in a single pose. (QC csqcmodel networks .velocity.)
                Velocity = p.Velocity,
                Health = (int)p.Health,
                Armor = (int)p.ArmorValue, // [T68] networked entcs armor → teammate shownames armor sub-bar
                Alpha = QuantizeAlpha(p.Alpha), // [W1-alpha-net] Cloaked/RunningGuns/Invisibility player transparency
                // Networked colormap is the player's TEAM only — never the Survival role. Survival's green-prey/
                // red-hunter override is applied CLIENT-side (ClientWorld.ResolveForcedColormap, from the disclosed
                // SurvivalHunterIds set) so it honors the per-recipient hunter-disclosure gate; stamping the role
                // into this shared snapshot byte would leak hunter identity to prey mid-round (cl_survival.qc derives
                // e.colormap from the disclosure-gated survival_status, not server-side).
                Colormap = (int)p.Team,
                // [r15 #43] QC entcs clientcolors: the packed 16*shirt+pants palette colors — FFA profile color
                // (the `color` client command / _cl_color) or the team-forced 17*teamcode (SetPlayerColors).
                // Drives the _shirt/_pants mask tint + glowmod on the player body AND their weapon models.
                Colors = p.ClientColors & 0xFF,
                // QC wepent: the remote third-person held weapon model follows the EXTERIOR weapon entity's
                // weaponname (CL_ExteriorWeaponentity_Think → w_ent.weaponname), which is the weapon slot's
                // ACTIVE/RAISING weapon (m_weapon) — set only at the WS_CLEAR→WS_RAISE transition in the switch
                // state machine, NOT the switch target. The port's p.ActiveWeaponId is the immediate switch
                // mirror (Inventory.SwitchWeapon sets it at once), so during the drop window it would jump the
                // remote's held model to the new weapon before the old one finished lowering. Network the slot-0
                // CurrentWeaponId (the weapon actually held this tick, post-lower) so the remote model snaps to
                // the new weapon at the same moment Base's exterior model does — the held weapon raise/lower
                // transition is reproduced. Falls back to ActiveWeaponId before the slot is first driven (a fresh
                // spawn / a non-weapon-sim entity whose CurrentWeaponId is still -1).
                Weapon = HeldWeaponId(p),
                Model = p.Model,           // QC .model (playermodel) — the client loads the skeletal IQM by name
                Flags = (p.OnGround ? NetEntityFlags.OnGround : 0)
                      | (p.Ledge.Climbing ? NetEntityFlags.Climbing : 0)
                      | (p.SpawnParity ? NetEntityFlags.SpawnParity : 0)
                      | (p.IsDead ? NetEntityFlags.Dead : 0)
                      | (p.IsDucked ? NetEntityFlags.Crouched : 0) // QC FL_DUCKED → remote crouch anim/hull
                      | (p.ButtonChat && !p.IsDead ? NetEntityFlags.Typing : 0)
                        // QC common/physics/player.qc:878 — csqcmodel_modelflags |= MF_ROCKET when
                        // (IT_USING_JETPACK && !IS_DEAD && !intermission). Networked so the client re-derives
                        // MF_ROCKET (rocket trail + looping jetpack-fly sound) for this player.
                      | (p.UsingJetpack && !p.IsDead && !_world.Intermission.Running ? NetEntityFlags.UsingJetpack : 0),
                // [T41/T46] the Feedback stats the client diffs/draws (view.qc HitSound + objective rings):
                //   - HitDamageDealtTotal: cumulative damage dealt — the client diffs it to fire the hit sound.
                //   - NadeTimer: 0..1 held-nade charge — drives the nade objective ring.
                //   - ReviveProgress: 0..1 Freeze-Tag thaw — drives the thaw ring (mirrored from FrozenState).
                // CaptureProgress is intentionally left 0: the stat is networked + rendered but no gametype sets
                // it (matches Base QC — an unfinished CTF/Assault ring producer; see NetEntity.cs).
                HitDamageDealtTotal = p.HitsoundDamageDealtTotal,
                NadeTimer = p.NadeTimer,
                ReviveProgress = p.ReviveProgress,
                // [W-nadeclient] owner-only nade STATs, carried in the SAME EntityField.Feedback block (appended after
                // the four ring floats in NetEntity.cs). NadeDarknessTime = QC STAT(NADE_DARKNESS_TIME) (absolute
                // expiry — the client computes remaining = NadeDarknessTime - now to fade the darkness overlay);
                // NadeBonus/NadeBonusType/NadeBonusScore = the banked-bonus count/type-id/progress driving the
                // ammo-panel nade-bonus counter + bonus-progress bar. All 0 on a fresh/no-nade player → the Feedback
                // bit stays clear; the privacy gate already strips this whole block for non-owner viewers (it's owner-
                // only state, never networked to remotes — see the WepentView/owner-block precedent).
                NadeDarknessTime = p.NadeDarknessTime,
                NadeBonus = p.NadeBonus,
                NadeBonusType = p.NadeBonusType,
                NadeBonusScore = p.NadeBonusScore,
                // [hitsound] QC STAT(HIT_TIME)/STAT(TYPEHIT_TIME)/STAT(KILL_TIME): the EndFrame-flushed hit-feedback
                // times (exactly one advances per frame, typehit > kill > hit). The client HitSound plays the
                // matching sound per advance; HitDamageDealtTotal above carries the pitch-driving damage diff.
                HitTime = p.HitTime,
                TypeHitTime = p.TypeHitTime,
                KillTime = p.KillTime,
                // Expire actions client-side using the rendered model's framegroups (including
                // forced models). The server's fallback duration can truncate a longer clip.
                UpperAction = (byte)p.AnimUpperAction,
                AnimActionTime = p.AnimActionStart,
                // [W14a-wepent] the exterior-weapon block (QC common/wepent.qh) populated from the live slot-0 weapon
                // state machine — the remote third-person held weapon's switch/transparency/skin.
                SwitchWeapon = p.WeaponState(new WeaponSlot(0)).SwitchWeaponId,
                SwitchingWeapon = p.WeaponState(new WeaponSlot(0)).SwitchingWeaponId,
                // QC the slot's WS_* .state compressed to the render-relevant phase: WS_RAISE → 1, WS_DROP → 2, else 0.
                WepPhase = p.WeaponState(new WeaponSlot(0)).State switch
                {
                    WeaponFireState.Raise => (byte)1,
                    WeaponFireState.Drop => (byte)2,
                    _ => (byte)0,
                },
                // QC the exterior weapon entity's .alpha — quantized exactly like the body alpha (0 = opaque, not
                // networked; 255 = hidden). Running Guns hides the body (body Alpha = -1 hidden) but keeps the gun
                // (DefaultWeaponAlpha = +1), and Cloaked fades both; the exterior-weapon alpha is the SetDefaultAlpha
                // hook's DefaultWeaponAlpha, networked independently of the body Alpha above so the two can differ.
                WepAlpha = (byte)QuantizeAlpha(VortexArena.Common.Gameplay.MutatorHooks.DefaultWeaponAlpha),
                // [W-wepent-view] the per-player wepent HUD view-state — the spectatee/third-person counterpart of
                // the owner-block OwnerWeaponRings; every client viewing this player gets its charge/clip/heat/beam.
                // Resolved by the SAME WepentResolver the owner block uses (ResolveOwnerWeaponRings now delegates to
                // it), so the owner's own rings and other players' views of this player stay in lockstep. An idle /
                // no-charge player resolves to WepentViewState.None, which NetEntityState.Diff compares field-by-field
                // against the baseline → the EntityField.WepentView bit stays clear and that player costs nothing here.
                WepentView = VortexArena.Common.Gameplay.WepentResolver.Resolve(p, _countLiveMinesDelegate ??= CountLiveMines, _world.Time),
                // [W-vehicleview] the per-player vehicle HUD view-state — the seated-pilot health/shield/energy/ammo/
                // reload bars, the vehicle hud id, weapon-2 mode, and lock strength/flags. Resolved off the
                // authoritative player exactly like WepentView above; an on-foot / observing player resolves to
                // VehicleViewState.None (VehKind 0), which NetEntityState.Diff compares field-by-field against the
                // baseline → the EntityField.VehicleView bit stays clear and that player costs nothing here.
                VehicleView = VortexArena.Common.Gameplay.VehicleViewResolver.Resolve(p),
                // ViewmodelSkin / GunAlign have NO server-side producer in the port (the viewmodel skin variant and
                // cl_gunalign side are client-local concepts; QC networks them off the wepent entity, which the port
                // doesn't yet model server-side). Left at their defaults (0) — the wire is RESERVED for a later wave
                // once a server-side exterior-weapon entity carries them; defaulting keeps them from desyncing.
            };
            // QC PutPlayerInServer sets effects |= EF_TELEPORT_BIT on every (re)spawn (client.qc:630), which tells
            // the engine to CANCEL position interpolation for that update so the model snaps to its spawn spot
            // instead of sliding across the map. The port carries that as NetEntityFlags.Teleported. The distance
            // heuristic (`teleported`) catches the common far jump, but a respawn that lands WITHIN
            // TeleportTickDistance of the death spot would still lerp — so also raise the flag on the explicit
            // spawn/teleport/board signal (Entity.AntilagNeedsClear → `explicitClear`), the same one-shot
            // PutPlayerInServer raises. This is the no-interp half of EF_TELEPORT_BIT, faithful regardless of jump
            // distance (EF_RESTARTANIM_BIT — anim restart — is a no-op for the port's stateless procedural
            // LocomotionBlend, which re-derives the pose every frame from live velocity/flags).
            if (teleported || explicitClear)
                s.Flags |= NetEntityFlags.Teleported;
            _lastSnapOrigin[p] = p.Origin;

            // [A5 #3/#7] ENT_CLIENT_STATUSEFFECTS: consume this player's status-effect dirty mark (QC SendFlags) —
            // Flush re-encodes the full bitmap only on a tick its effects changed, else returns null. Cache the
            // current blob (null = no effects, the "all clear" majorBits-only byte normalized away) so EVERY
            // snapshot — including a late joiner's full delta — carries the authoritative state; the delta then
            // re-sends the bytes only when they actually change (NetEntityState.Diff compares them by content).
            byte[]? flushed = StatusEffectsCatalog.Flush(p);
            if (flushed is not null)
                _statusBlob[p] = NormalizeStatusBlob(flushed);
            s.StatusEffects = _statusBlob.TryGetValue(p, out byte[]? cachedBlob) ? cachedBlob : null;

            // Does this player carry OWNER-PRIVATE Feedback-block state? If any player does, the per-recipient
            // pass below MUST run to strip it from everyone else's copy — so the "no filtering needed" fast
            // paths in RelevantEntitiesFor have to know. (Cheap: one bool per snapshot, not per recipient.)
            if (s.HitTime != 0f || s.TypeHitTime != 0f || s.KillTime != 0f || s.HitDamageDealtTotal != 0f
                || s.NadeDarknessTime != 0f || s.NadeBonus != 0f || s.NadeBonusScore != 0f)
            {
                _scratchHasOwnerPrivate = true;
            }

            _entityScratch[netId] = s;
            _entityBounds[netId] = RelevanceBounds(p.Origin, p.Mins, p.Maxs);
        }

        // non-player networked entities: projectiles, items, gibs, monsters/turrets/vehicles — everything with a
        // model the client must render (CSQCProjectile + the general CSQC entity stream). Keyed in a high net-id
        // range so they never collide with the small ENet peer ids. Solid inline models carry collision poses.
        // The client renders their map geometry separately.
        IReadOnlyList<Entity> all = _world.Services.EntityTable.All;
        for (int i = 0; i < all.Count; i++)
        {
            Entity e = all[i];
            if (e is null || e.IsFreed || e is Player)
                continue;
            // Antilag breadth (world.qc:EndFrame): record monsters/nades/manned vehicles BEFORE render skips so
            // antilag-eligibility remains independent of render-eligibility without a second full pass over `all`.
            if (IsAntilagged(e))
                RecordAntilagEntity(e, altime);
            if (!string.IsNullOrEmpty(e.Model) && e.Model.StartsWith('*'))
            {
                int brushId = EntityNetBase + e.Index;
                // Keep these out of origin-based PVS filtering. A brush's pivot can be across
                // the level from the visible surface, and collision is needed even out of view.
                if (brushId <= ushort.MaxValue && BrushSnapshot.TryCreate(brushId, e, out var brush))
                    _entityScratch[brushId] = brush;
                continue;
            }
            // Keep the model name for respawn; only drop broken breakables when they have no valid mdl_dead wreck model.
            if (e.ClassName is "misc_breakablemodel" or "func_breakable" && e.MoverState == Breakable.StateBroken
                && !(Breakable.HasDeadModel(e.MdlDead) && e.Model == e.MdlDead))
                continue;
            if (e.PhysNetSuppressed)
                continue;                          // QC setSendEntity(func_null): physical_items hid this item
                                                   // behind its ghost — the real edict no longer networks
            NetEntityKind kind = Classify(e);
            if (kind == NetEntityKind.None)
                continue;
            // A gibbed clone retains an edict for cleanup, but has no drawable body.
            if (kind == NetEntityKind.Body && e.Alpha < 0f)
                continue;
            // Projectiles carry NO server-side .model (QC sets the model client-side via CSQCProjectile); the
            // client renders them procedurally (ProjectileRenderer + ProjectileCatalog). So a projectile networks
            // even with an empty model — only NON-projectiles are dropped for having nothing to draw.
            // [W-nadeclient] a NadeOrb (like a Projectile) carries NO server-side model — the client renders it
            // procedurally from the NadeOrbState block (OrbType/OrbExpire/OrbRadius). So exempt it from the
            // empty-model drop alongside Projectile; only OTHER kinds are dropped for having nothing to draw.
            if (kind != NetEntityKind.Projectile && kind != NetEntityKind.NadeOrb
                && e.ModelIndex <= 0 && string.IsNullOrEmpty(e.Model))
                continue;                          // nothing to render

            // Give a model-less projectile a catalog key so the client picks the right type (rocket/grenade/
            // electro/…) instead of the Generic fallback: send its classname + netname in the (otherwise unused)
            // model field. ProjectileRenderer ignores the model geometry, so this only feeds ProjectileCatalog.
            string netModel = e.Model;
            if (kind == NetEntityKind.Projectile && string.IsNullOrEmpty(netModel))
                netModel = ProjectileCatalogKey(e.ClassName, e.NetName, e.CsqcProjectileBouncing, e.NadeBonusType);

            int netId = EntityNetBase + e.Index;
            if (netId > ushort.MaxValue)
                continue;
            if (e.ClassName == OnslaughtControlPoint.ShieldClassName)
                _onslaughtShields[netId] = e;
            var (modelOrigin, modelAngles) = Follow.RenderPose(e);
            var s = new NetEntityState
            {
                EntNum = netId,
                Kind = kind,
                ModelIndex = e.ModelIndex,
                CountdownIndicator = e.CountdownIndicator,
                // [W14a-wepent] non-player entities carry no exterior-weapon block; default the switch ids to the
                // -1 "none" sentinel so they MATCH the NetEntityState.Empty baseline and the EntityField.Wepent bit
                // stays clear (a non-player entity costs nothing for the wepent group on the wire).
                SwitchWeapon = -1,
                SwitchingWeapon = -1,
                // A weapon PICKUP's explicit identity: the weapon RegistryId + 1 (0 = not a weapon pickup, the
                // baseline default — costs nothing for other items). The client paints/classifies the pickup
                // from this id instead of guessing from the model filename (which a mapper can override).
                Weapon = e.Pickup is VortexArena.Common.Gameplay.WeaponPickup wpk ? wpk.Weapon.RegistryId + 1 : 0,
                Model = netModel,                  // QC .model (or, for a projectile, its catalog key) — resolved by name
                Frame = kind == NetEntityKind.Body && e.Model.EndsWith(".iqm", StringComparison.OrdinalIgnoreCase)
                    ? e.BodyCloneLocomotion : (int)e.Frame,
                Skin = (int)e.Skin,
                Colors = kind == NetEntityKind.Body ? e.Colors : 0,
                UpperAction = kind == NetEntityKind.Body ? (byte)e.AnimUpperAction : (byte)0,
                AnimActionTime = kind == NetEntityKind.Body ? e.AnimActionStart : 0f,
                Ragdoll = e.RagdollPose,
                Hat = e.CosmeticHat,
                Cape = e.CosmeticCape,
                Origin = modelOrigin,
                Angles = modelAngles,
                Velocity = e.Velocity,             // static entities keep 0 → the delta never sends it
                Effects = e.Effects,
                Colormap = (int)e.Team,
                // RENDER_COLORMAPPED entities (a thrown/death-dropped weapon inheriting the thrower's packed
                // shirt/pants — WeaponThrowing.ThrowerColormap — plus colormapped props/monsters): ship the
                // FULL authoritative colormap in its own delta field (protocol v17), so the client repaints
                // the loot in the DROPPER's colors (frozen at throw time — the server never rewrites a loot
                // colormap after spawn) and both QC encodings (packed 1024+ vs a sub-1024 slot reference)
                // survive the wire. 0 on the overwhelming majority of entities → the delta bit stays clear.
                ColorMapOverride = e.ColorMapOverride & 0xFFFF,
                Scale = NetEntityState.EncodeScale(e.ScaleFactor), // QC .scale (protocol v23; 0 = unscaled, not sent)
                Health = (int)e.Health,
                Alpha = QuantizeAlpha(kind == NetEntityKind.Projectile
                    ? Crylink.ProjectileRenderAlpha(e, _world.Time, _world.Simulation.TickSeconds)
                    : e.Alpha),
                Owner = e.GtCarrier is Player carrier
                    ? NetIdFor(carrier)
                    : (e.Owner is Player op ? NetIdFor(op) : 0),
                Shot = kind == NetEntityKind.Projectile && e.ShotOwner is Player shooter
                    ? new VortexArena.Net.ProjectileShot((ushort)NetIdFor(shooter), (ushort)e.ShotSeq, (byte)e.ShotIndex, e.ShotBorn)
                    : default,
                // QC ItemStatus bits (items.qc). ITS_EXPIRING: a loot item in its despawn-fx window — set the
                // frame it flips so the client starts the despawn animation. ITS_ANIMATE1/2: the item's static
                // bob+spin class (set once at spawn from the def) so the client renders the float/rotation and
                // lifts the model clear of the floor. Other non-player kinds leave these clear → Flags stays None.
                // ITS_AVAILABLE: a picked-up item awaiting respawn keeps its model (Item_Show(e,0) only clears
                // availability + solidity, it does NOT null the model) — networked as ItemGhost so the client
                // renders it faded instead of opaque. Item-only: non-items never clear ItemAvailable (default true).
                Flags = (kind == NetEntityKind.Body && e.DeadState != DeadFlag.No ? NetEntityFlags.Dead : NetEntityFlags.None)
                        | (e.ItemExpiringFx ? NetEntityFlags.ItemExpiring : NetEntityFlags.None)
                        | (e.ItemAnimate == 1 ? NetEntityFlags.ItemAnimate1 : NetEntityFlags.None)
                        | (e.ItemAnimate == 2 ? NetEntityFlags.ItemAnimate2 : NetEntityFlags.None)
                        | (kind == NetEntityKind.Item && !e.ItemAvailable ? NetEntityFlags.ItemGhost : NetEntityFlags.None)
                        | (kind == NetEntityKind.Item && !simpleItems ? NetEntityFlags.NoSimpleItem : NetEntityFlags.None),
            };

            // [objstream] Fold the turret-head + objective-state extras into the SAME snapshot record (no second
            // loop or extra dictionary roundtrip): both groups stay default on every non-turret/non-objective entity,
            // so NetEntityState.Diff leaves EntityField.TurretHead / EntityField.ObjState clear.
            // TURRET head aim/active (QC cl_turrets tur_head.angles/.avelocity + .active/DEAD_DEAD): TryGetState is the
            // non-allocating probe (State(e) would alloc for every non-turret entity each tick), so only a real turret
            // populates the head block; everything else leaves it default.
            if (VortexArena.Common.Gameplay.TurretAI.TryGetState(e, out var tst))
            {
                s.TurHeadPitch = tst.HeadAngles.X;
                s.TurHeadYaw = tst.HeadAngles.Y;
                s.TurHeadAVelYaw = tst.HeadAVelocity.Y;
                byte tf = 0;
                if (tst.Active) tf |= 1;             // bit0 = QC .active (awake / team-owned)
                if (e.DeadState != DeadFlag.No) tf |= 2; // bit1 = QC DEAD_DEAD (destroyed pose)
                s.TurFlags = tf;
            }
            // OBJECTIVE health fraction + build/own state (QC generator/CP-pad/icon STATUS hp/255 + build-bar): only
            // an entity that carries objective health (GtObjMaxHealth > 0) sets these — a normal entity has 0 max and
            // leaves the block default so the EntityField.ObjState bit stays clear.
            if (e.GtObjMaxHealth > 0f)
            {
                float frac = e.GtObjHealth / e.GtObjMaxHealth;
                s.ObjHealthByte = (byte)System.Math.Clamp((int)MathF.Round(frac * 255f), 0, 255);
                s.ObjState = ResolveObjState(e);
            }
            // [W-nadeclient] the nade_orb STATE block (QC the orb's networked id/expiry/radius — carried under
            // EntityField.NadeOrbState, present ONLY on a NadeOrb entity). OrbType = the Nades registry id (selects the
            // orb model + flash color); OrbExpire = the absolute expiry the client derives the scale-up/fade phase from
            // (QC .ltime, stored on e.NadeOrbExpire by the boom); OrbRadius = the hull half-width doubled into the full
            // qu diameter that drives the in-orb color-flash containment test + 3D model scale. The Origin rides the
            // normal Origin field. Default on every other kind so the NadeOrbState bit stays clear.
            if (kind == NetEntityKind.NadeOrb)
            {
                s.OrbType = (byte)e.NadeBonusType;
                s.OrbExpire = e.NadeOrbExpire;
                s.OrbRadius = (int)(e.Maxs.X * 2f);
            }
            _entityScratch[netId] = s;
            (NVec3 relMins, NVec3 relMaxs) = modelAngles != NVec3.Zero && (e.Mins != NVec3.Zero || e.Maxs != NVec3.Zero)
                ? VortexArena.Common.Gameplay.MapMover.RotationBounds(e.Mins, e.Maxs, modelAngles, default)
                : (e.Mins, e.Maxs);
            _entityBounds[netId] = RelevanceBounds(modelOrigin, relMins, relMaxs);
        }

        // Prune antilag rings for monsters/nades/vehicles that died/expired since last frame (recording was
        // folded into the single pass over `all` above).
        PruneAntilagEntities();
    }

    /// <summary>
    /// (§12.8) The world-space box used to PVS-test a networked entity for relevance: the entity's own hull
    /// (origin + Mins/Maxs) expanded to a conservative minimum half-extent so point entities (projectiles) and
    /// fast movers aren't culled right at a cluster boundary — wrongly hiding a visible entity is far worse than
    /// under-culling one solidly behind a wall. (DP caches each edict's clusters at link time; we box-test live
    /// per recipient, which is cheap at these entity counts.)
    /// </summary>
    private static (NVec3 Min, NVec3 Max) RelevanceBounds(NVec3 origin, NVec3 mins, NVec3 maxs)
    {
        const float minHalf = 48f;
        NVec3 lo = origin + mins, hi = origin + maxs;
        return (
            new NVec3(MathF.Min(lo.X, origin.X - minHalf), MathF.Min(lo.Y, origin.Y - minHalf), MathF.Min(lo.Z, origin.Z - minHalf)),
            new NVec3(MathF.Max(hi.X, origin.X + minHalf), MathF.Max(hi.Y, origin.Y + minHalf), MathF.Max(hi.Z, origin.Z + minHalf)));
    }

    /// <summary>
    /// [objstream] The objective entity's networked state byte (QC the cpicon build-bar vs generator healthbar
    /// selector): 3 = destroyed (no health left); for a control-point build icon (classname
    /// <c>onslaught_controlpoint_icon</c>) 1 = building / 2 = built; otherwise (a generator / Domination pad) 2 when
    /// the objective is team-owned, else 0 = neutral/idle. Mirrors the client's decoded <c>Entity.ObjState</c>.
    /// </summary>
    private static byte ResolveObjState(Entity e)
    {
        if (e.GtObjHealth <= 0f)
            return 3; // destroyed
        if (e.ClassName == "onslaught_controlpoint_icon")
            return e.GtIconBuilt ? (byte)2 : (byte)1; // mid-build vs captured
        return e.Team != 0f && e.Team != Teams.None ? (byte)2 : (byte)0; // owned vs neutral
    }

    /// <summary>
    /// The weapon a player is ACTUALLY holding (raising/in-use) this tick — the QC <c>wepent</c> exterior weapon's
    /// <c>m_weapon</c> (CL_ExteriorWeaponentity_Think reads <c>w_ent.weaponname</c>, which the switch state machine
    /// sets to the new weapon only at the WS_CLEAR→WS_RAISE transition, server/weapons/weaponsystem.qc:547). The
    /// port drives that in <see cref="VortexArena.Common.Gameplay.WeaponFireDriver"/> via slot-0
    /// <c>CurrentWeaponId</c>, which (unlike the immediately-mirrored <see cref="Player.ActiveWeaponId"/>) still
    /// holds the OLD weapon through the drop window — so the remote third-person held model lowers the old weapon
    /// and only snaps to the new one when the raise begins, exactly like Base's exterior weapon entity. Falls back
    /// to <see cref="Player.ActiveWeaponId"/> before the slot has been driven (CurrentWeaponId still -1 on a fresh
    /// spawn) so a just-spawned player still shows its weapon immediately.
    /// </summary>
    private static int HeldWeaponId(Player p)
    {
        return Inventory.HeldWeaponId(p);
    }

    /// <summary>
    /// (§12.8) Build the per-recipient entity set fed to the delta encoder. Two per-recipient filters compose here:
    /// <list type="bullet">
    /// <item>DP's <c>SV_MarkWriteEntityStateToClient</c> PVS cull (<c>sv_cullentities_pvs</c>): drop entities whose
    /// bounds aren't in the recipient's PVS (the delta encoder turns those into removals against this client's
    /// baseline and re-spawns them when they return). Disabled when culling is off / the map is unvised / the
    /// recipient is dead-or-spectating / the eye is in solid — all conservative "send everything" fallbacks.</item>
    /// <item>The ent_cs enemy-privacy mask (common/ent_cs.qc:_entcs_send, ENTCS_PUBLICMASK): for a live remote
    /// PLAYER whose recipient is an enemy active player (not <paramref name="radarShowEnemies"/>, not SAME_TEAM),
    /// strip the private ent_cs HEALTH/ARMOR resource slice so a modified client can't read every enemy's exact
    /// hit-points. Stripped fields are zeroed on the wire (a constant, so the delta sends one zero on first sight
    /// then nothing — equivalent to QC never including the bit in this recipient's SendFlags; the client's enemy
    /// value stays the default 0, and the shownames status bar is team-gated client-side anyway).</item>
    /// </list>
    /// A visible enemy retains the pose for its model but is marked RadarHidden. Outside
    /// the PVS, only private ent_cs contacts survive, as lightweight Nameplate records.
    /// Returns <see cref="_entityScratch"/> unchanged only when NEITHER filter applies (a fast no-op path).
    /// </summary>
    private Dictionary<int, NetEntityState> RelevantEntitiesFor(
        PeerState st, Player owner, int ownNetId, bool cullPvs, bool radarShowEnemies, bool teamplay)
    {
        // ent_cs privacy applies only when the recipient is an enemy that could read another player's private
        // fields: a live, active player (IS_PLAYER(to) || INGAME(to) → !IsObserver) in a game where enemies aren't
        // globally revealed. A spectator/observer recipient gets everyone's private fields (QC: the
        // `!(IS_PLAYER(to) || INGAME(to))` branch keeps them) — free spectating sees all.
        bool applyPrivacy = !radarShowEnemies && !owner.IsObserver;

        bool havePvsCull = cullPvs && _world.Pvs is { HasVis: true } && !owner.IsDead && !owner.IsObserver;
        LosCullSettings losCfg = _cachedLosCull;
        VortexArena.Common.Services.ITraceService? losTrace = _world.Services.Trace;
        bool haveLosCull = losCfg.Enabled && losTrace is not null && !radarShowEnemies
            && !owner.IsDead && (!owner.IsObserver || losCfg.CullSpectators);

        bool recordVxacVis = _antiCheatTelemetry is { Active: true } && !owner.IsBot && !owner.IsDead && !owner.IsObserver;
        NVec3 ownerForward = NVec3.Zero;
        if (recordVxacVis && (_vxacTick & 3u) == 0u)
            VortexArena.Common.Math.QMath.AngleVectors(owner.Angles, out ownerForward, out _, out _);

        // Fast path: neither filter narrows the set → send the shared scratch as-is.
        if (!havePvsCull && !haveLosCull && !recordVxacVis && !applyPrivacy && !_scratchHasOwnerPrivate && _onslaughtShields.Count == 0)
            return _entityScratch;

        int viewerCluster = -1;
        VortexArena.Formats.Bsp.BspPvs? pvs = null;
        NVec3 eye = ViewLocationState.FromTrigger(owner.ViewLoc)?.CameraOrigin(owner.Origin)
            ?? (owner.Origin + owner.ViewOfs);
        if (havePvsCull)
        {
            pvs = _world.Pvs;
            viewerCluster = pvs!.LeafCluster(pvs.FindLeaf(eye));
            if (viewerCluster < 0)
                havePvsCull = false; // eye in solid / outside the tree → conservatively send all (no PVS cull)
        }

        // [warpzone] Cluster UNION + exit-eye collection through visible portals: if the recipient can see a linked
        // warpzone's window, everything at its EXIT is on-screen through the portal — keep both PVS and LOS
        // culling portal-aware so far-side entities never vanish through a warpzone.
        _viewClustersScratch.Clear();
        _losEyesScratch.Clear();
        if (haveLosCull)
            _losEyesScratch.Add(eye);
        if (havePvsCull || haveLosCull)
        {
            if (havePvsCull)
                _viewClustersScratch.Add(viewerCluster);
            IReadOnlyList<VortexArena.Common.Gameplay.Warpzone> zones = _world.Warpzones.Zones;
            for (int zi = 0; zi < zones.Count; zi++)
            {
                VortexArena.Common.Gameplay.Warpzone wz = zones[zi];
                if (!wz.Linked) continue;
                NVec3 inP = wz.Transform.InOrigin + wz.Transform.InForward * 8f;
                if (havePvsCull)
                {
                    int inC = pvs!.LeafCluster(pvs.FindLeaf(inP));
                    if (inC < 0 || !pvs.ClustersVisible(viewerCluster, inC)) continue;
                    NVec3 outP = wz.Transform.OutOrigin + wz.Transform.OutForward * 8f;
                    int outC = pvs.LeafCluster(pvs.FindLeaf(outP));
                    if (outC >= 0 && !_viewClustersScratch.Contains(outC)) _viewClustersScratch.Add(outC);
                }
                if (haveLosCull && _losEyesScratch.Count < 8)
                    _losEyesScratch.Add(wz.Transform.TransformOrigin(eye));
            }
        }

        // Privacy still applies even with PVS/LOS culling off, so if none now narrows the set, take the fast path.
        if (!havePvsCull && !haveLosCull && !recordVxacVis && !applyPrivacy && !_scratchHasOwnerPrivate && _onslaughtShields.Count == 0)
            return _entityScratch;

        int peerPvsStamp = 0;
        if (havePvsCull)
        {
            bool sameView = ReferenceEquals(st.LastPvs, pvs)
                && st.LastViewClusters.Count == _viewClustersScratch.Count;
            if (sameView)
            {
                for (int vc = 0; vc < _viewClustersScratch.Count; vc++)
                    if (st.LastViewClusters[vc] != _viewClustersScratch[vc]) { sameView = false; break; }
            }
            if (!sameView)
            {
                if (!ReferenceEquals(st.LastPvs, pvs))
                {
                    st.LastPvs = pvs;
                    st.PvsCache.Clear();
                }
                st.LastViewClusters.Clear();
                for (int vc = 0; vc < _viewClustersScratch.Count; vc++)
                    st.LastViewClusters.Add(_viewClustersScratch[vc]);
                st.PvsStamp++;
                if (st.PvsStamp == 0)
                {
                    st.PvsCache.Clear();
                    st.PvsStamp = 1;
                }
            }
            peerPvsStamp = st.PvsStamp;
            if (st.PvsCache.Count > _entityScratch.Count + 64)
            {
                _pvsPruneScratch.Clear();
                foreach (int k in st.PvsCache.Keys)
                    if (!_entityScratch.ContainsKey(k))
                        _pvsPruneScratch.Add(k);
                for (int pi = 0; pi < _pvsPruneScratch.Count; pi++)
                    st.PvsCache.Remove(_pvsPruneScratch[pi]);
            }
        }
        if (haveLosCull && st.LosCull.VisibleUntil.Count > _entityScratch.Count + 64)
            st.LosCull.PruneDeadEntities(_entityScratch.ContainsKey, _pvsPruneScratch);

        float viewerPingSec = st.HasRtt ? st.MeasuredRtt : 0f;
        float worldNow = _world.Time;
        ReadOnlySpan<NVec3> losEyes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_losEyesScratch);

        int ownerTeam = (int)owner.Team;
        bool enemyHealth = applyPrivacy && PredictsKills(owner);
        // QC EndFrame stamps a follow-spectator's feedback stats from `it.enemy` (the spectatee), so a
        // spectator legitimately receives the watched player's hit/kill feedback — it becomes their own STAT
        // in Base. An observer has no networked entity of their own here, so the client reads it off the
        // spectatee's entity instead; keep the block on that ONE entity for this recipient only.
        int spectateeNetId = owner.Spectatee is { } sp ? NetIdFor(sp) : 0;

        var onslaught = _world.GameType as Onslaught;
        int shieldViewerTeam = (int)(owner.Spectatee ?? owner).Team;

        _relevantScratch.Clear();
        foreach (KeyValuePair<int, NetEntityState> kv in _entityScratch)
        {
            if (onslaught is not null && _onslaughtShields.TryGetValue(kv.Key, out Entity? shield)
                && !onslaught.CpCombat.CaptureShieldVisibleTo(shield, shieldViewerTeam))
                continue;

            bool isOwn = kv.Key == ownNetId;
            bool modelVisible = true;
            // To the client that flies its own copy of a projectile, one missing from a snapshot is one that ended.
            bool ownProjectile = kv.Value.Shot.Index != 0 && kv.Value.Shot.Shooter == ownNetId;

            bool hasBounds = _entityBounds.TryGetValue(kv.Key, out (NVec3 Min, NVec3 Max) b);

            // PVS cull: never cull the recipient's own entity (it ships as the client's LocalState slice); keep anything
            // whose bounds touch a cluster the recipient can see — DIRECTLY or THROUGH a visible portal (the
            // warpzone cluster union above). Exact memoization per (peer view cluster set, entity bounds) skips
            // redundant BSP tree descents for motionless pickups/props (~95% of entities).
            if (havePvsCull && !isOwn && !ownProjectile && hasBounds)
            {
                if (st.PvsCache.TryGetValue(kv.Key, out var cached)
                    && cached.Stamp == peerPvsStamp && cached.Min == b.Min && cached.Max == b.Max)
                {
                    modelVisible = cached.Visible;
                }
                else
                {
                    bool anyVisible = false;
                    for (int vc = 0; vc < _viewClustersScratch.Count && !anyVisible; vc++)
                        anyVisible = pvs!.BoxAnyClusterVisibleFrom(_viewClustersScratch[vc], b.Min, b.Max);
                    st.PvsCache[kv.Key] = (peerPvsStamp, b.Min, b.Max, anyVisible);
                    modelVisible = anyVisible;
                }
            }

            NetEntityState state = kv.Value;
            bool pvsVisible = modelVisible;
            bool directLosThisTick = modelVisible;

            // Deterministic LOS trace cull (sv_cullentities_trace): layer multi-sample world-geometry occlusion
            // traces with peek-lookahead and linger delay on top of PVS so occluded enemies are withheld from
            // remote clients. Teammates, world submodels (*...), viewmodels, and nameplates are never LOS-culled.
            if (modelVisible && haveLosCull && !isOwn && hasBounds
                && state.Kind != NetEntityKind.Nameplate && state.Kind != NetEntityKind.ViewModel)
            {
                bool isPlayerEntity = state.Kind == NetEntityKind.Player;
                bool isTeammate = isPlayerEntity && teamplay && ownerTeam != 0 && state.Colormap == ownerTeam;
                bool isBModel = !string.IsNullOrEmpty(state.Model) && state.Model[0] == '*';
                if (!isTeammate && !isBModel && (!losCfg.PlayersOnly || isPlayerEntity))
                {
                    using (Prof.Sample("net.los_cull"))
                    {
                        modelVisible = ServerVisibilityCuller.CanSeeEntity(
                            losTrace!, st.LosCull, in losCfg, kv.Key, isPlayerEntity,
                            worldNow, losEyes, owner.Velocity, viewerPingSec,
                            b.Min, b.Max, state.Velocity, out directLosThisTick);
                    }
                }
            }

            // Phase 1 defensive telemetry: track viewer-to-enemy visibility/sound context and emit sampled
            // VisibilityPair records every 4 ticks (~16–18 Hz) for human viewers against nearby enemy players.
            if (recordVxacVis && !isOwn && state.Kind == NetEntityKind.Player)
            {
                bool isTeammate = teamplay && ownerTeam != 0 && state.Colormap == ownerTeam;
                if (!isTeammate)
                {
                    using (Prof.Sample("net.vxac"))
                    {
                        bool exactLos = directLosThisTick;
                        if (!haveLosCull && pvsVisible && losTrace is not null && hasBounds)
                        {
                            NVec3 center = (b.Min + b.Max) * 0.5f;
                            exactLos = losTrace.Trace(eye, NVec3.Zero, NVec3.Zero, center, MoveFilter.WorldOnly, null).Fraction >= 1f;
                        }
                        _combatContext.UpdatePairVisibility(ownNetId, kv.Key, pvsVisible, exactLos, worldNow);
                        if ((_vxacTick & 3u) == 0u)
                        {
                            NVec3 enemyCenter = hasBounds ? (b.Min + b.Max) * 0.5f : state.Origin;
                            float dist = (enemyCenter - eye).Length();
                            if (dist <= 2500f)
                            {
                                float soundAgeMs = _combatContext.GetLastSoundAgeMs(kv.Key, worldNow);
                                var vflags = VortexArena.Net.AntiCheat.VxacVisFlags.None;
                                if (pvsVisible) vflags |= VortexArena.Net.AntiCheat.VxacVisFlags.InPvs;
                                if (exactLos) vflags |= VortexArena.Net.AntiCheat.VxacVisFlags.HasLos;
                                if (soundAgeMs >= 0f && soundAgeMs <= 2000f) vflags |= VortexArena.Net.AntiCheat.VxacVisFlags.TargetAudibleRecent;
                                _antiCheatTelemetry!.TryRecordVisibilityPair(new VortexArena.Net.AntiCheat.VxacVisibilityPair
                                {
                                    Tick = _vxacTick,
                                    ServerTime = worldNow,
                                    ViewerSlot = (ushort)Math.Clamp(ownNetId, 0, ushort.MaxValue),
                                    EnemySlot = (ushort)Math.Clamp(kv.Key, 0, ushort.MaxValue),
                                    VisFlags = vflags,
                                    Distance = dist,
                                    CrosshairAngleDeg = ServerCombatContextTracker.AngleErrorDegrees(eye, ownerForward, enemyCenter),
                                    LastLosAgeMs = _combatContext.GetLastLosAgeMs(ownNetId, kv.Key, worldNow),
                                    LastSoundAgeMs = soundAgeMs,
                                    EnemyOriginX = state.Origin.X,
                                    EnemyOriginY = state.Origin.Y,
                                    EnemyOriginZ = state.Origin.Z,
                                    EnemyVelX = state.Velocity.X,
                                    EnemyVelY = state.Velocity.Y,
                                    EnemyVelZ = state.Velocity.Z,
                                });
                            }
                        }
                    }
                }
            }

            if (!isOwn && state.Kind == NetEntityKind.Player)
            {
                bool privateData = !applyPrivacy || (teamplay && ownerTeam != 0 && state.Colormap == ownerTeam);
                if (!state.ApplyPlayerVisibility(modelVisible, privateData, enemyHealth))
                    continue;
            }
            else if (!modelVisible)
                continue;

            // [W-vehicleview] the cockpit block is owner-private: the host path reads only LocalServerPlayer.VehicleView,
            // so a remote client must see its OWN seated HUD and never another pilot's bars. Reset every non-own player's
            // VehicleView to None so EntityField.VehicleView stays clear for remotes (independent of the enemy-privacy
            // gate above, which only fires for enemy recipients — vehicle state is private from teammates too).
            if (applyPrivacy && !isOwn && state.Kind == NetEntityKind.Player
                && !state.VehicleView.Equals(VortexArena.Net.VehicleViewState.None))
            {
                state.VehicleView = VortexArena.Net.VehicleViewState.None;
            }

            // OWNER-PRIVATE Feedback block. In QC these are per-client STATs (STAT(HIT_TIME) etc.) — they are
            // not entity data at all, so no recipient but the owner ever sees them. The port carries them on
            // the player entity delta, which means they must be stripped here or every client learns the exact
            // frame any visible enemy landed a hit or scored a frag, and pays the delta bytes for it.
            // Deliberately NOT gated on applyPrivacy: that flag is off for spectators and in
            // radar-show-enemies modes, neither of which should hand out another player's private stats.
            if (!isOwn && kv.Key != spectateeNetId && state.Kind == NetEntityKind.Player)
            {
                state.HitTime = 0f;
                state.TypeHitTime = 0f;
                state.KillTime = 0f;
                state.HitDamageDealtTotal = 0f;
                state.NadeDarknessTime = 0f;
                state.NadeBonus = 0;
                state.NadeBonusType = 0;
                state.NadeBonusScore = 0f;
            }

            _relevantScratch[kv.Key] = state;
        }
        return _relevantScratch;
    }

    /// <summary>
    /// Normalize a freshly-flushed status-effect bitmap to the wire representation of "no effects": an entity with
    /// no active effects encodes to a single <c>majorBits = 0</c> byte (length 1) — collapse that (and any
    /// empty/null) to <c>null</c> so the delta treats it identically to a never-touched entity (the mask bit stays
    /// clear instead of shipping a 1-byte "nothing here" blob every snapshot). Any real effect set is ≥ 7 bytes.
    /// </summary>
    private static byte[]? NormalizeStatusBlob(byte[]? blob)
        => (blob is null || blob.Length <= 1) ? null : blob;

    /// <summary>
    /// Port of the monster + nade half of the <c>world.qc:EndFrame</c> antilag record loop
    /// (<c>IL_EACH(g_monsters, …) { antilag_record(it, it, altime); }</c> and the <c>g_projectiles</c> pass
    /// gated on <c>it.classname == "nade"</c>). Stores each live monster/nade's origin at <paramref name="altime"/>
    /// into its own per-entity <see cref="AntilagBuffer"/>, allocating one on first sight; entities that have since
    /// freed are pruned so their rings don't leak. We have no intrusive lists (IL_EACH) yet, so we filter the dense
    /// entity table: a monster carries <see cref="EntFlags.Monster"/> (set by <c>MonsterAI.Setup</c>) — the same
    /// test Invasion uses — and a nade is <c>ClassName == "nade"</c> (the thrown-grenade projectile; the nades
    /// subsystem that spawns it is T11, so this is currently a no-op until those entities exist, but the rewind is
    /// in place for when they do).
    /// </summary>
    private void RecordAntilagEntity(Entity e, float altime)
    {
        if (!_antilagEntities.TryGetValue(e, out AntilagBuffer? hist))
        {
            hist = new AntilagBuffer();
            _antilagEntities[e] = hist;
        }
        // A monster/nade/vehicle that teleported or (re)spawned in place gets its ring wiped first, mirroring
        // the player-side antilag_clear, so a shot can't rewind it to a pre-jump position. altime is strictly
        // newer than every stored stamp, so SampleAt(altime) returns the head (last recorded) origin to
        // diff against without a new API. The explicit one-shot AntilagNeedsClear flag is the QC
        // antilag_clear lifecycle (vehicle enter/exit sets it on the body, sv_vehicles.qc) — it catches a
        // board/unboard that doesn't move the body far enough to trip the jump heuristic.
        bool explicitClear = e.AntilagNeedsClear;
        e.AntilagNeedsClear = false;
        if (explicitClear
            || (hist.HasData && (e.Origin - hist.SampleAt(altime)).Length() > TeleportTickDistance))
            hist.Clear();
        hist.Store(altime, e.Origin);
    }

    private void PruneAntilagEntities()
    {
        // prune rings for monsters/nades that died/expired since last frame (freed, or no longer antilagged) so the
        // dictionary tracks only live entities — the QC equivalent is the entity simply leaving its intrusive list
        // on remove. Cheap over a small dict, so done every frame rather than gated on a (churn-blind) count check.
        if (_antilagEntities.Count > 0)
        {
            _antilagPruneScratch.Clear();
            foreach (Entity tracked in _antilagEntities.Keys)
                if (tracked.IsFreed || !IsAntilagged(tracked))
                    _antilagPruneScratch.Add(tracked);
            for (int i = 0; i < _antilagPruneScratch.Count; i++)
                _antilagEntities.Remove(_antilagPruneScratch[i]);
        }
    }

    /// <summary>Is this non-player entity one the antilag engine rewinds — a monster (FL_MONSTER, the same flag test
    /// <c>Invasion</c> uses), a thrown nade (<c>classname == "nade"</c>), or a MANNED vehicle body
    /// (antilag.qc antilag_takeback_all set)? Base records/rewinds a vehicle through the piloting player's
    /// <c>antilag_record</c>/<c>antilag_takeback</c> recursion into <c>e.vehicle</c> (skipping a VHF_PLAYERSLOT
    /// gunner slot). The port instead tracks the occupied vehicle directly as an antilag entity — equivalent,
    /// since the vehicle keeps its own ring and is rewound when other players' shots take back. A vehicle is
    /// "manned" while it has a piloting <see cref="Entity.Owner"/>; an unoccupied vehicle has no shooter to
    /// compensate for and Base never records it (no player recurses into it), so it drops out of the set.</summary>
    private static bool IsAntilagged(Entity e)
        => (e.Flags & EntFlags.Monster) != 0
           || e.ClassName == "nade"
           || IsMannedVehicle(e);

    /// <summary>A non-PLAYERSLOT vehicle body with a piloting owner — the entity Base's <c>antilag_record</c>
    /// recurses into via the player's <c>.vehicle</c> link (the <c>vehicle_flags != VHF_PLAYERSLOT</c> guard
    /// skips a multislot gunner SLOT, whose movement is its parent vehicle's, not its own).</summary>
    private static bool IsMannedVehicle(Entity e)
        => (e.VehicleFlags & VehicleFlags.IsVehicle) != 0
           && (e.VehicleFlags & VehicleFlags.PlayerSlot) == 0
           && e.Owner is Player;

    /// <summary>
    /// Snapshot the score table for this tick (QC PlayerScore_SendEntity / TeamScore_SendEntity). Mirrors the
    /// authoritative per-team totals (which the gametype owns) into the shared score table so its
    /// <see cref="VortexArena.Common.Gameplay.Scoring.GameScores.Version"/> reflects team changes, then captures
    /// every player's networked columns + the active team totals once. The version stamp gates the per-client send.
    /// </summary>
    private void BuildScoreboard()
    {
        // mirror the active gametype/teamplay into the score table so the ScoreInfo block (QC
        // ScoreInfo_SendEntity's WriteRegistered(Gametypes) + teamplay) carries the live mode for the client's
        // column filter. Idempotent; writing the same NetName doesn't bump the layout generation (only label/flag
        // changes do), so it doesn't spuriously force a ScoreInfo resend.
        VortexArena.Common.Gameplay.Scoring.GameScores.Gametype = _world.GameType?.RegistryName ?? "dm";
        VortexArena.Common.Gameplay.Scoring.GameScores.Teamplay = _world.Teamplay is { IsTeamGame: true };

        // mirror gametype-owned team totals into the score table (bumps Version on a team-score change).
        if (_world.Teamplay is { IsTeamGame: true })
            foreach (int t in _world.Teamplay.ActiveTeams)
                VortexArena.Common.Gameplay.Scoring.GameScores.SetTeamScore(t, _world.Scores.TeamScore(t));

        IReadOnlyList<Player> players = _world.Clients.Players;

        // #22: fold a cheap ROSTER signature (count + each player's net id / spectator flag / team) into the score
        // version so a roster/status change with no score change — you or the bots JOINING (observer→player), a team
        // switch, a disconnect — forces a re-send. Without this the row set is rebuilt below but the per-client send
        // stays gated on the score-only Version, so the client's board sat at the pre-join state ("you're a
        // spectator, no bots") until the first frag bumped it.
        bool clanArena = _world.GameType is ClanArena;
        bool IsSpectatorRow(Player p) => clanArena
            ? !ClanArena.IsParticipant(p)
            : p.IsObserver || p.FragsStatus == Player.FragsSpectator;
        long rosterSig = players.Count;
        for (int i = 0; i < players.Count; i++)
        {
            Player rp = players[i];
            int status = IsSpectatorRow(rp) ? 1 : 0;
            rosterSig = unchecked(rosterSig * 31 + NetIdFor(rp));
            rosterSig = unchecked(rosterSig * 31 + status);
            rosterSig = unchecked(rosterSig * 31 + (int)rp.Team);
        }
        if (rosterSig != _lastRosterSig)
        {
            _lastRosterSig = rosterSig;
            VortexArena.Common.Gameplay.Scoring.GameScores.MarkDirty();
        }

        int layoutGen = VortexArena.Common.Gameplay.Scoring.GameScores.LayoutGeneration;
        if (layoutGen != _scoreInfoGen || _scoreInfoHash == 0)
        {
            _scoreInfoGen = layoutGen;
            _scoreInfoHash = VortexArena.Net.ScoreInfoBlock.Hash();
        }

        int scoreVer = VortexArena.Common.Gameplay.Scoring.GameScores.Version;
        int peerStatsSeq = System.Threading.Volatile.Read(ref _peerNetStatsSeq);
        bool measuredPingChanged = false;
        if (_world.Time >= _nextMeasuredPingSampleTime || _world.Time < _nextMeasuredPingSampleTime - 1f)
        {
            _nextMeasuredPingSampleTime = _world.Time + PeerStatsIntervalSeconds;
            long measuredSig = 17;
            foreach (PeerState st in _byPlayer.Values)
            {
                int ms = st.HasRtt ? System.Math.Max(0, (int)System.MathF.Round(st.MeasuredRtt * 1000f)) : -1;
                measuredSig = unchecked(measuredSig * 31 + st.PeerId);
                measuredSig = unchecked(measuredSig * 31 + ms);
            }
            if (measuredSig != _lastMeasuredPingSig)
            {
                _lastMeasuredPingSig = measuredSig;
                measuredPingChanged = true;
            }
        }
        bool hasLiveRankingsOrAward = _world.GameType is Race or Cts or Ctf { LeaderboardEnabled: true };
        if (!hasLiveRankingsOrAward && !measuredPingChanged && scoreVer == _lastBuiltScoreVersion && peerStatsSeq == _lastBuiltPeerStatsSeq && _scoreRows.Count == players.Count)
            return;
        _lastBuiltScoreVersion = scoreVer;
        _lastBuiltPeerStatsSeq = peerStatsSeq;

        // Wire order supplies the QC client-slot tiebreak without changing stable entity IDs.
        _scoreRows.Clear();
        foreach (Player p in _world.Clients.PlayersByClientSlotValues)
        {
            // QC ping_packetloss (server/world.qc:74): a connected human's measured ENet packet loss, quantized
            // to a 0..255 byte (min(ceil(loss*255),255)); bots and unmapped players send 0.
            int plByte = 0;
            // QC SP_PING (scoreboard.qc:1041): a connected human's effective round-trip time (ms), combining
            // ENet's transport RTT and the server's gameplay-measured RTT (so client net_fakelag shows on remote
            // scoreboards too). Bots and unmapped players send -1.
            int pingMs = -1;
            if (_byPlayer.TryGetValue(p, out PeerState? plSt))
            {
                int transportPing = -1;
                if (_peerNetStats.TryGetValue(plSt.PeerId, out (int PingMs, float Loss) ns))
                {
                    plByte = System.Math.Min((int)System.MathF.Ceiling(ns.Loss * 255f), 255);
                    transportPing = ns.PingMs;
                }
                pingMs = VortexArena.Net.ScoreboardBlock.EffectivePingMs(transportPing, plSt.HasRtt, plSt.MeasuredRtt);
            }
            // carry the entcs name/team slice so the client can label/group the row without an entcs stream
            // (the port has no entcs name source; the scoreboard would otherwise have an opaque net id).
            _scoreRows.Add(new VortexArena.Net.ScoreRowWire(NetIdFor(p),
                VortexArena.Common.Gameplay.Scoring.GameScores.CaptureColumns(p), p.NetName, (int)p.Team,
                // QC pl.team == NUM_SPECTATOR: an observer is listed in the scoreboard spectator block, not the
                // score table. The port keeps the observer's last team color, so flag it explicitly here.
                isSpectator: IsSpectatorRow(p),
                packetLossByte: plByte,
                pingMs: pingMs)); // QC SP_PING: the human's ENet RTT (-1 for bots / unmapped)
        }

        _scoreTeams.Clear();
        if (_world.Teamplay is { IsTeamGame: true })
            foreach (int t in _world.Teamplay.ActiveTeams)
                _scoreTeams.Add((t, _world.Scores.TeamScore(t)));

        _scoreRankings.Clear();
        _scoreSpeedAward = default;
        string? recordType = _world.GameType switch
        {
            Race => RaceRecords.RaceRecord,
            Cts => RaceRecords.CtsRecord,
            Ctf ctf when ctf.LeaderboardEnabled => RaceRecords.CtfRecord,
            _ => null,
        };
        if (recordType is not null)
        {
            // QC CTF GetPressedKeys refreshes the alias for a client who opted in.
            if (recordType == RaceRecords.CtfRecord)
                foreach (Player player in _world.Clients.Players)
                    if (player.PersistentId.Length != 0 && _world.Commands.RankingIdentityAllowed(player))
                        RaceRecords.SetName(player.PersistentId, player.NetName);

            string map = _world.Services.Cvars.GetString("mapname");
            // QC race_send_rankings_cnt: m = min(RANKINGS_CNT, autocvar_g_cts_send_rankings_cnt) — the number of
            // ranked records networked for display. Base default g_cts_send_rankings_cnt = 15 (gametypes-server.cfg),
            // hard-capped at RANKINGS_CNT (99). Read the cvar live so a server config edit takes effect.
            int displayCnt = 15;
            string rcStr = _world.Services.Cvars.GetString("g_cts_send_rankings_cnt");
            if (!string.IsNullOrEmpty(rcStr))
            {
                float rc = _world.Services.Cvars.GetFloat("g_cts_send_rankings_cnt");
                if (float.IsFinite(rc) && rc >= 0f) displayCnt = (int)rc;
            }
            displayCnt = System.Math.Clamp(displayCnt, 0, VortexArena.Common.Gameplay.RaceRecords.RankingsCnt);
            for (int pos = 1; pos <= displayCnt; pos++)
            {
                float t = VortexArena.Common.Gameplay.RaceRecords.ReadTime(map, recordType, pos);
                if (t == 0f) break; // ranked table is dense from rank 1; first empty slot ends it
                _scoreRankings.Add((
                    VortexArena.Common.Gameplay.Scoring.GameScores.TimeEncode(t),
                    VortexArena.Common.Gameplay.RaceRecords.ReadName(map, recordType, pos)));
            }

            // QC race_send_speedaward / _best (server/race.qc:267): Race and CTS both track the round-best +
            // persisted all-time best planar speed; rounded to an int (QC floor(speed + 0.5)). Now that Race owns
            // SpeedAwardFrame too, feed both gametypes.
            int SpeedRound(float s) => (int)System.MathF.Floor(s + 0.5f);
            if (_world.GameType is VortexArena.Common.Gameplay.Cts cts)
            {
                _scoreSpeedAward = (SpeedRound(cts.SpeedAwardSpeed), cts.SpeedAwardHolder,
                                    SpeedRound(cts.SpeedAwardBest), cts.SpeedAwardBestHolder);
            }
            else if (_world.GameType is VortexArena.Common.Gameplay.Race raceGt)
            {
                _scoreSpeedAward = (SpeedRound(raceGt.SpeedAwardSpeed), raceGt.SpeedAwardHolder,
                                    SpeedRound(raceGt.SpeedAwardBest), raceGt.SpeedAwardBestHolder);
            }
        }

        // Rankings and speed records can change without any player score changing.
        var rankings = new System.HashCode();
        rankings.Add(_scoreRankings.Count);
        foreach (var record in _scoreRankings) rankings.Add(record);
        rankings.Add(_scoreSpeedAward);
        int rankingsHash = rankings.ToHashCode();
        if (rankingsHash != _lastRankingsHash)
        {
            _lastRankingsHash = rankingsHash;
            VortexArena.Common.Gameplay.Scoring.GameScores.MarkDirty();
        }
        _scoreVersion = VortexArena.Common.Gameplay.Scoring.GameScores.Version;
    }

    /// <summary>Net-id base for non-player entities, above the small ENet peer ids (so the two id spaces can't collide).</summary>
    internal const int EntityNetBase = 16384;

    /// <summary>
    /// [W1-alpha-net] Quantize an entity's render alpha (QC csqcmodel m_alpha) to the wire byte: a fully-opaque
    /// entity (alpha &gt;= 1) sends 0 so the <see cref="EntityField.Alpha"/> bit stays clear and costs nothing;
    /// a transparent entity sends 1..254 (clamped so a real fade never rounds to the 0 = opaque sentinel and a
    /// near-opaque value doesn't disappear); the QC <c>-1</c> "do not render" sentinel (Running Guns hides the
    /// player model; gibbing) sends 255 as a DISTINCT hidden marker — it is NOT opaque. The client maps 0 →
    /// opaque, 255 → hidden (-1), else <c>byte/255</c>.
    /// </summary>
    private static int QuantizeAlpha(float alpha)
    {
        if (alpha < 0f)
            return NetEntityState.HiddenAlpha; // QC -1 "don't render" sentinel — hidden, distinct from opaque (Running Guns player)
        if (alpha >= 1f)
            return 0;   // opaque — not networked
        return System.Math.Clamp((int)MathF.Round(alpha * 255f), 1, 254);
    }

    private static bool IsProjectileMoveType(MoveType mt)
        => mt is MoveType.Fly or MoveType.Toss or MoveType.FlyMissile or MoveType.Bounce or MoveType.BounceMissile;

    /// <summary>Classify a networked non-player entity into its CSQC render kind (None = not networkable).</summary>
    private static NetEntityKind Classify(Entity e)
    {
        string cn = e.ClassName ?? "";

        if (string.Equals(cn, PlayerBody.ClassName, StringComparison.OrdinalIgnoreCase))
            return NetEntityKind.Body;

        // Pickups (map items, weapon/ammo boxes, dropped loot) rest with MOVETYPE_TOSS but are NOT projectiles —
        // they must render their item MODEL via an EntityNode, not the procedural projectile visual. Match them by
        // their item classnames FIRST, because the projectile test below also keys on the shared FL_ITEM marker
        // (the port reuses EntFlags.Item as the FL_PROJECTILE stand-in) and would otherwise steal every Toss item.
        if (string.Equals(cn, "item", StringComparison.OrdinalIgnoreCase)
            || cn.StartsWith("item_", StringComparison.OrdinalIgnoreCase)
            || cn.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase)
            || cn.StartsWith("ammo_", StringComparison.OrdinalIgnoreCase))
            return NetEntityKind.Item;
        if (cn.Contains("gib", StringComparison.OrdinalIgnoreCase)
            || cn.Contains("debris", StringComparison.OrdinalIgnoreCase))
            return NetEntityKind.Gib;

        // A live projectile: the port marks every projectile with EntFlags.Item (its FL_PROJECTILE stand-in — see
        // every weapon's spawn), so a projectile is that marker PLUS an owner PLUS a projectile movetype
        // (rocket/grenade/bolt/nade/mine/…). Same test as TurretAI.IsMissile; excludes ownerless map geometry.
        // A Crylink spike and a Hagar rocket lose their owner when they bounce, so that they can hurt who fired
        // them, and fly on.
        if ((e.Flags & EntFlags.Item) != 0 && IsProjectileMoveType(e.MoveType)
            && (e.Owner is not null || e.ShotIndex != 0 || cn is "spike" or "missile"))
            return NetEntityKind.Projectile;
        // A placed mine (W_MineLayer_Stick: MOVETYPE_NONE, or FOLLOW on a moving bmodel) and a latched grappling
        // hook stop moving but stay on screen. Keep them on the projectile path, which draws their real model
        // (mine.md3 / hook.md3) oriented from their angles as DarkPlaces draws an alias model; as a generic entity
        // the mine went through EntityNode's yaw/pitch shortcuts and sat flipped off the surface, and the latched
        // hook head vanished from the snapshot (playtests #85, #88).
        if ((e.Flags & EntFlags.Item) != 0 && e.Owner is not null
            && (string.Equals(cn, "mine", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cn, "grapplinghook", StringComparison.OrdinalIgnoreCase)))
            return NetEntityKind.Projectile;

        // [W-nadeclient] the nade_orb effect entity (heal/ammo/entrap/veil/ice/darkness orb) is SOLID_TRIGGER, so the
        // generic Trigger→Item branch below would mis-classify it as an Item AND then drop it for carrying no server
        // model (orbs render procedurally, like projectiles). Classify it explicitly BEFORE that branch.
        if (string.Equals(cn, "nade_orb", StringComparison.OrdinalIgnoreCase))
            return NetEntityKind.NadeOrb;

        if (cn.Contains("_item", StringComparison.OrdinalIgnoreCase) || e.Solid == Solid.Trigger)
            return NetEntityKind.Item;
        return NetEntityKind.Generic; // monsters, turrets, vehicles, mapobjects with alias models
    }

    /// <summary>[T62] Public forward mapping for the demo header roster: the SAME stable id the snapshot
    /// networks this player under, so a replay's spectate-target list keys match the recorded entity stream.</summary>
    public int NetIdForPlayer(Player p) => NetIdFor(p);

    /// <summary>Get (or allocate) a player's small stable net id — works for bots (which have no ENet peer).</summary>
    private int NetIdFor(Player p)
    {
        if (!_playerNetIds.TryGetValue(p, out int id))
        {
            id = _nextPlayerNetId++;
            _playerNetIds[p] = id;
        }
        return id;
    }

    /// <summary>
    /// [W-wepent-charges] Resolve the owner-only weapon-HUD ring values (QC the networked wepent.* fields:
    /// vortex_charge / vortex_chargepool_ammo / clip_load / clip_size / hagar_load / minelayer_mines /
    /// arc_heat_percent) for the local viewmodel slot, off the AUTHORITATIVE player. This is the server-side
    /// twin of NetGame.UpdateCrosshairWeaponRings (which reads the same slot-0 scratch state on a listen host);
    /// the resolved scalars ride the owner block (WriteOwnerState) so a PURE remote / dedicated-server client
    /// gets the same crosshair rings the host already shows. Each value uses the panel's -1 'no data' sentinel
    /// when the active weapon doesn't own that ring (so only the held weapon's ring draws), exactly like the host
    /// feeder. Caps (HagarLoadMax / MineLimit) are sent resolved from the descriptor too, because a pure client's
    /// g_balance_* cvars aren't guaranteed to match the server's.
    /// </summary>
    private void ResolveOwnerWeaponRings(
        Player p,
        out float charge, out float chargePool,
        out float clipLoad, out float clipSize,
        out float hagarLoad, out float hagarLoadMax,
        out float mineCount, out float mineLimit,
        out float arcHeat)
    {
        // The owner block and the per-player WepentView field are produced by the SAME resolver
        // (WepentResolver.Resolve) so they can never drift. The resolver returns the unified WepentViewState
        // (charges/clip/load/heat) off the authoritative player; this method maps that struct into the owner
        // block's existing out-params (translating the struct's 0-means-inactive representation into the
        // CrosshairPanel -1 "no ring" sentinel the owner wire expects) and resolves the two owner-only CAPS
        // (HagarLoadMax / MineLimit) locally — those caps are NOT on the per-player WepentView wire (the design
        // keeps resolved caps owner-only; the client clamps the per-player view against the panel defaults).
        WepentViewState v = VortexArena.Common.Gameplay.WepentResolver.Resolve(p, _countLiveMinesDelegate ??= CountLiveMines, _world.Time);

        // [0,1] charge/pool/heat: the struct carries 0 when the active weapon doesn't own that ring; the owner
        // wire hides a ring with -1, so translate 0 → -1 (a held charge weapon at exactly 0 reads as hidden for
        // that frame, which matches "no ring to draw"). Clip uses matching sentinels already (-1 load / 0 size).
        charge = NoRingOr(v.VortexCharge);
        chargePool = NoRingOr(v.VortexChargePool);
        clipLoad = v.ClipLoad;                       // -1 = needs-reload sentinel preserved straight
        clipSize = v.ClipSize;                       // 0 = weapon has no clip → ring hidden
        hagarLoad = v.HagarLoad <= 0 ? -1f : v.HagarLoad;
        mineCount = v.MinelayerMines <= 0 ? -1f : v.MinelayerMines;
        arcHeat = NoRingOr(v.ArcHeat);

        // Resolved caps (owner-only): default to the CrosshairPanel defaults, overridden from the live weapon
        // descriptor when the matching ring is active so a pure client's g_balance_* needn't match the server.
        hagarLoadMax = 4f;
        mineLimit = 3f;
        Weapon? active = Inventory.HeldWeapon(p);
        if (active is null || p.IsDead || p.IsObserver)
            return;
        if (active is Hagar hg && hg.Secondary.LoadMax > 0f)
            hagarLoadMax = hg.Secondary.LoadMax;
        if (active is Minelayer ml && ml.Cvars.Limit > 0)
            mineLimit = ml.Cvars.Limit;

        // Local helper: map the resolver's 0-means-inactive [0,1] value to the owner wire's -1 "no ring" sentinel.
        static float NoRingOr(float value) => value > 0f ? value : -1f;
    }

    /// <summary>
    /// [W-wepent-view] Count this player's live mines (QC the W_MineLayer_Count <c>g_mines</c> scan) — the
    /// Mine Layer count ring's current value, which isn't cached on the weapon slot. Extracted from the old
    /// ResolveOwnerWeaponRings so BOTH the owner block and the per-player WepentView (which pass this as the
    /// <c>mineCounter</c> delegate to <see cref="VortexArena.Common.Gameplay.WepentResolver.Resolve"/>)
    /// reuse the same authoritative count.
    /// </summary>
    /// <summary>Scratch for the per-viewer item-pickup tally written into the scoreboard block.</summary>
    private readonly List<(string icon, int count)> _itemStatsScratch = new();

    /// <summary>
    /// QC the per-viewer <c>Inventory</c> entity (common/items/inventory.qh <c>Inventory_Send</c>, customized to
    /// its owner + spectators): collect <paramref name="viewer"/>'s item-pickup tally into
    /// <paramref name="into"/> and hash it so the snapshot can gate the resend. A spectator inherits the tally of
    /// whoever they are following (QC <c>Inventory_customize</c> "sends to spectators too").
    /// </summary>
    private static void CollectItemStats(Player? viewer, List<(string icon, int count)> into, out uint hash)
    {
        into.Clear();
        hash = 2166136261u;
        Entity? src = viewer;
        if (viewer?.Spectatee is { } tgt && !tgt.IsObserver) src = tgt;
        if (src?.ItemPickupCounts is not { Count: > 0 } counts) return;

        foreach (var kv in counts)
        {
            if (kv.Value <= 0 || string.IsNullOrEmpty(kv.Key)) continue;
            into.Add((kv.Key, kv.Value));
        }
        // Stable order so the hash (and the drawn grid) don't churn with dictionary iteration order.
        into.Sort(static (a, b) => string.CompareOrdinal(a.icon, b.icon));
        foreach ((string icon, int count) in into)
        {
            foreach (char c in icon) hash = (hash ^ c) * 16777619u;
            hash = (hash ^ (uint)count) * 16777619u;
        }
    }

    private int CountLiveMines(Player p)
    {
        int n = 0;
        IReadOnlyList<Entity> all = _world.Services.EntityTable.All;
        for (int i = 0, count = all.Count; i < count; i++)
        {
            Entity e = all[i];
            if (e is not null && !e.IsFreed && ReferenceEquals(e.Owner, p) && e.ClassName == "mine")
                ++n;
        }
        return n;
    }

    /// <summary>Owner-replicated authoritative state: origin + velocity (full precision) + onground + HUD stats +
    /// the active weapon id (the local first-person viewmodel selector — QC wepent m_weapon, which the owner is
    /// excluded from the entity stream for). Fixed-layout: keep these in lockstep with
    /// <c>ClientNet.HandleSnapshot</c>'s owner read, appending new fields at the END.</summary>
    private void WriteOwnerState(BitWriter w, Player p, PeerState st)
    {
        // [T78 recorder gaps] A replay viewer following a recorded player gets that player's recorded HUD in the fields
        // a live spectator's SpectateCopy fills (health, armor, weapon, respawn, keys, rings, ammo), and, when the host
        // owns the follow (relay / remote viewer), the follow in the spectatee field; a local replay's own camera keeps
        // "observing" there (followedId 0). Null everywhere else (ServerNet.DemoLive.cs, ReplayFollowView.Select).
        VortexArena.Net.Demo.DemoPlayerView? followed = ReplayFollowedView(st, out int followedId);
        // A death can occur after observer think. Keep the player id across that edge,
        // but never send the observer's last copied weapon in free flight or on a corpse.
        Player? watched = p.Spectatee is { IsObserver: false } target ? target : null;
        w.WriteVector(p.Origin, VortexArena.Net.NetPrecision.Float);
        w.WriteVector(p.Velocity, VortexArena.Net.NetPrecision.Float);
        w.WriteBool(p.OnGround);
        WarpFrameWire.Write(w, p.WarpFrame);
        // Health/armor ride a SIGNED 16-bit field, and WriteShort casts (silently truncating) — so a value
        // outside ±32767 wraps and can flip sign. A player's health goes hugely negative on death: QC
        // ClientKill_Now suicides with Damage(…, 100000, DEATH_KILL, …), whose overkill excess is passed on to
        // PlayerCorpseDamage, which subtracts it from the corpse UNCLAMPED (Base does the same — but Base
        // networks health as a full 32-bit stat). At ~-65000 the truncation produced a POSITIVE health on the
        // client, so `hidden` in EquipNetworkedWeapon (Health <= 0) stayed false and the first-person weapon
        // model kept drawing through the whole death — but only after a /kill, since a normal frag leaves health
        // only slightly negative and round-trips fine. Clamp (preserving sign) instead of truncating.
        w.WriteShort(System.Math.Clamp(followed?.Health ?? (int)(watched ?? p).Health, short.MinValue, short.MaxValue));
        w.WriteShort(System.Math.Clamp(followed?.Armor ?? (int)p.ArmorValue, short.MinValue, short.MaxValue));
        // A busy or dropping weapon keeps its physical m_weapon on screen until the slot actually clears.
        w.WriteShort(followed?.WeaponId ?? (p.IsObserver
            ? (watched is { IsDead: false } ? HeldWeaponId(watched) : -1)
            : HeldWeaponId(p)));

        // QC STAT(RESPAWN_TIME) (server/client.qc:2419-2436): the dead-player respawn countdown / "press fire"
        // prompt. Absolute sim time, negated while DEAD_RESPAWNING, 0 while alive/silent. Float (a sim time can
        // exceed a short over a long match).
        w.WriteFloat(followed?.RespawnTime ?? p.RespawnTimeStat);

        // QC spectatee_status (server/client.qc:1904, networked in ClientData BIT(1)): 0 = this owner is a live
        // player; its own net id = observing (free-fly; the client maps it to -1); another player's net id = it
        // is spectating that player (the client renders from their eyes). Net ids are assigned here, so the
        // Player-ref spectatee link is resolved to a wire id at send time.
        int spec;
        if (followedId != 0)
            spec = followedId;           // [T78 recorder gaps] following a recorded player in a replay
        else if (watched is not null)
            spec = NetIdFor(watched);
        else if (p.IsObserver)
            spec = NetIdFor(p);          // observing (not following anyone)
        else
            spec = 0;                    // a live player
        p.SpectateeStatus = spec;
        w.WriteShort(spec);
        ViewLocationWire.Write(w, ViewLocationState.FromTrigger((spec == 0 ? p : spec == st.NetId ? null : p.Spectatee)?.ViewLoc));

        // QC STAT(PRESSED_KEYS) (server/client.qc GetPressedKeys :2840 / SpectateCopy :1820): the owner's held-key
        // bitset (KEY_FORWARD/BACK/LEFT/RIGHT/JUMP/CROUCH/ATCK/ATCK2, bits 0..7 — the layout PressedKeysPanel reads).
        // GetPressedKeys keeps p.PressedKeys current each server frame for a live owner, the observer branch clears
        // it, and SpectateCopy copies the spectatee's bits onto a following observer — so this single owner-block
        // field already carries the RIGHT keys whether the owner is playing or spectating someone, and the client
        // HUD's pressedkeys/strafe cluster can show a SPECTATED player's keys (closes the frame.pressed_keys net gap).
        w.WriteShort(followed?.PressedKeys ?? p.PressedKeys);

        // QC view punch (PM_check_punch): the weapon-recoil view kick, decayed server-side and applied to the
        // owner's rendered view angles client-side. Owner-only (only the local player sees their own kick), so
        // it rides the owner block, not the entity stream. Small + cheap; sent unconditionally for lockstep.
        w.WriteVector(p.PunchAngle, VortexArena.Net.NetPrecision.Float);

        // QC view punch ORIGIN kick (PM_check_punch punchvector, decayed 30u/s server-side): added to the rendered
        // view ORIGIN (vieworg += view_punchvector, cl_player.qc:570) — owner-only, same block as PunchAngle. Stock
        // content never sets it non-zero, but the seam is now wired end-to-end so any future origin kick is faithful.
        w.WriteVector(p.PunchVector, VortexArena.Net.NetPrecision.Float);

        // QC STAT(MOVEVARS_HIGHSPEED) per-player (Physics_UpdateStats): the RESOLVED top-speed multiplier this tick
        // — the Speed powerup ×, the speed/disability buffs ×, the entrap nade × all folded into player.SpeedMultiplier
        // by the PlayerPhysics hooks and applied in PlayerPhysics.Move. The client-prediction carrier has none of
        // those status effects, so it can't recompute this; replicate it (owner-only) so the predicted leg
        // (PlayerPhysics: input.Predicted → adopt SpeedMultiplierPredicted) scales identically to authority. Sent
        // unconditionally for lockstep (steady state 1.0); cheap.
        // A free-flying observer flies at its own speed (sv_spectator_speed_multiplier and the wheel) and has no
        // powerups, so the field carries that speed instead.
        w.WriteFloat(p is { IsObserver: true, SpectatorSpeed: > 0f } ? p.SpectatorSpeed : p.SpeedMultiplier);

        // [T57 accuracy] — the owner's own per-weapon accuracy bytes (QC ENT_CLIENT_ACCURACY, owner-only:
        // a.drawonlytoclient = e, accuracy.qc:54). One QC accuracy_byte per Registry<Weapon> id (0 = never fired,
        // 1..101 = pct+1, 255 = >100%). Sent at the END of the owner block, in lockstep with ClientNet's matching
        // read. Change-gated like QC's accuracy_send SendFlags (accuracy.qc:38: "zero sendflags can never be
        // sent... so we can use that to say that we send no accuracy"): write the change generation, then a bool
        // "changed since last sent to THIS peer" (tracked in PeerState.LastAccuracyGen, the T53 hash pattern);
        // only when changed do the length + bytes ride along. Steady state = one int + one false bool.
        int accGen = _world.Scores.AccuracyGeneration(p);
        w.WriteLong(accGen);
        bool sendAccuracy = st.LastAccuracyGen != accGen;
        w.WriteBool(sendAccuracy);
        if (sendAccuracy)
        {
            byte[] bytes = _world.Scores.AccuracyBytes(p);
            int n = bytes.Length > 255 ? 255 : bytes.Length; // length byte — the per-weapon array is small
            w.WriteByte(n);
            w.WriteBytes(bytes.AsSpan(0, n));
            st.LastAccuracyGen = accGen;
        }

        // [W-wepent-charges] the owner-only weapon-HUD ring values (QC networked wepent vortex_charge /
        // vortex_chargepool_ammo / clip_load / clip_size / hagar_load / minelayer_mines / arc_heat_percent + the
        // resolved caps). Resolved server-side off the authoritative player so a pure remote / dedicated-server
        // client renders the same crosshair charge/clip/load/heat rings the listen host already does (previously
        // host-only). Written at the END of the owner block, read in lockstep by ClientNet.HandleSnapshot.
        ResolveOwnerWeaponRings(p,
            out float wsCharge, out float wsChargePool,
            out float wsClipLoad, out float wsClipSize,
            out float wsHagarLoad, out float wsHagarLoadMax,
            out float wsMineCount, out float wsMineLimit,
            out float wsArcHeat);
        (followed?.Rings ?? new VortexArena.Net.OwnerWeaponRings
        {
            VortexCharge = wsCharge, VortexChargePool = wsChargePool,
            ClipLoad = wsClipLoad, ClipSize = wsClipSize,
            HagarLoad = wsHagarLoad, HagarLoadMax = wsHagarLoadMax,
            MineCount = wsMineCount, MineLimit = wsMineLimit,
            ArcHeat = wsArcHeat,
        }).Write(w); // ClientNet.HandleSnapshot reads this via OwnerWeaponRings.Read, in lockstep

        // Owner inventory (QC the ammo/items STATs, stats.qh RES_* + STAT_WEAPONS + the STAT_ITEMS flag bits):
        // what a PURE remote client's full HUD (ammo panel, weapons panel, powerups item rows, crosshair ring
        // color) needs; a listen host reads the same values straight off LocalServerPlayer. Appended at the END
        // of the owner block; ClientNet.HandleSnapshot reads it via OwnerInventory.Read, in lockstep — the
        // struct's single Write/Read pair owns the wire layout (see OwnerWeaponRings for why).
        (followed?.Inventory ?? new VortexArena.Net.OwnerInventory
        {
            Shells = p.GetResource(ResourceType.Shells),
            Bullets = p.GetResource(ResourceType.Bullets),
            Rockets = p.GetResource(ResourceType.Rockets),
            Cells = p.GetResource(ResourceType.Cells),
            Fuel = p.GetResource(ResourceType.Fuel),
            WeaponBits = p.OwnedWeaponSet.Bits,
            UnlimitedAmmo = p.UnlimitedAmmo,
            ItemFlags = p.Items,
        }).Write(w);

        // Per-player gravity multiplier (trigger_gravity, e.g. Xoylent's low-grav zone), conveyor velocity,
        // and ground-brush mover carry velocity (func_plat / func_door / func_train / func_bobbing / func_rotating)
        // so client prediction stays in lockstep with server authority and view smoothing snaps on movers.
        ushort groundBrushNetId = 0;
        NVec3 groundVelocity = NVec3.Zero;
        float groundYawSpeed = 0f;
        if (p.OnGround && p.GroundEntity is { IsFreed: false, Solid: Solid.Bsp } gb)
        {
            int bid = EntityNetBase + gb.Index;
            if (bid > 0 && bid <= ushort.MaxValue)
            {
                groundBrushNetId = (ushort)bid;
                groundVelocity = VortexArena.Engine.Simulation.PhysicsContext.ComputeRiderCarryVelocity(
                    p, gb, _world.Simulation.FrameTime);
                groundYawSpeed = gb.AVelocity.Y;
            }
        }
        new VortexArena.Net.OwnerMoveCarry
        {
            Gravity = p.Gravity,
            ConveyorMoveDir = p.ConveyorMoveDir,
            GroundBrushNetId = groundBrushNetId,
            GroundVelocity = groundVelocity,
            GroundYawSpeed = groundYawSpeed,
        }.Write(w);

        // The state of the weapons after the acknowledged command, for the client that predicts them.
        VortexArena.Net.OwnerWeaponState weapons = _ownerWeapons;
        weapons.PerCommand = p.HasWeaponClock && !p.IsObserver;
        if (weapons.PerCommand)
        {
            weapons.Active = _world.WeaponsFollowCommands(p);
            weapons.FireForbidden = WeaponFireDriver.WeaponUseForbidden(p);
            weapons.Locked = WeaponFireDriver.WeaponLocked(p);
            weapons.RateFactor = Weapon.WeaponRateFactor(p);
            weapons.SpeedFactor = WeaponFiring.WeaponSpeedFactor(p);
            MutatorHooks.OwnDamageFactorsArgs own = WeaponFiring.OwnDamageFactors(p);
            weapons.DamageFactor = own.Damage;
            weapons.SelfForceFactor = own.SelfForce;
            weapons.SpreadKey = p.WeaponSpreadKey;
            weapons.CapturePushes(p.OwnPushes, _world.Time);
            weapons.Capture(p);
        }
        weapons.Write(w);
    }

    private readonly VortexArena.Net.OwnerWeaponState _ownerWeapons = new();

    // =====================================================================================
    //  Lag compensation (antilag.qc) — rewind other players to the shooter's view time at fire
    // =====================================================================================

    private readonly Dictionary<Player, NVec3> _antilagRestore = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Entity, NVec3> _antilagEntityRestore = new(ReferenceEqualityComparer.Instance);
    private bool _lagCompActive;

    /// <summary>
    /// <paramref name="shooter"/>'s MEASURED round-trip latency, in seconds — the value
    /// <c>ANTILAG_LATENCY(e) = min(0.4, CS(e).ping * 0.001)</c> (antilag.qh) consumes to pick the rewind depth.
    /// This is the smoothed <c>cmd.receivetime − cmd.time</c> the server computed from the snapshot timestamp the
    /// client echoes in each input frame (DP sv_user.c:847), NOT an assumption: 0 for a LAN/listen/bot client
    /// (fully caught up) and the genuine round trip otherwise. Replaces the earlier seq-gap heuristic.
    /// </summary>
    public float EstimatedPing(Player shooter)
    {
        if (!_byPlayer.TryGetValue(shooter, out PeerState? st) || !st.HasRtt)
            return 0f;
        return st.MeasuredRtt;
    }

    /// <summary>
    /// <see cref="ILagCompensation.Begin"/>: rewind every OTHER antilagged entity — players PLUS monsters PLUS
    /// nades — to where <paramref name="shooter"/> saw them at fire time (<c>antilag_takeback_all</c>), sampled
    /// from each recorded <see cref="AntilagBuffer"/> at the shooter's measured view-time
    /// (<c>time - ANTILAG_LATENCY</c>, <see cref="LagCompensation.ComputeTakebackTime"/>). Hitplot traces force
    /// the bracket for a network player with measurable latency. Gameplay traces honor the mode and the client's
    /// opt-out. The shooter is excluded from takeback, and active brackets do not nest.
    /// </summary>
    public void BeginLagComp(Entity shooter, bool force = false)
    {
        if (_lagCompActive || shooter is not Player sp || !_byPlayer.ContainsKey(sp))
            return;

        // The stock hitplot eye trace uses traceline_antilag_force, with its own 1 ms threshold.
        // The gameplay bracket still checks g_antilag and the shooter's replicated opt-out.
        float latency = EstimatedPing(sp);
        if (force ? latency < 0.001f :
            _antilagMode != 2 || _world.Commands.GetClientCvarBool(sp, "cl_noantilag"))
            return;
        _lagCompActive = true;
        // Base's rewind depth is the shooter's measured latency alone: ANTILAG_LATENCY(e) = min(0.4, ping)
        // (antilag.qh), with NO added ticrate (the "add one ticrate?" there is a commented-out musing). The single
        // frame-of-lag compensation QC applies is on the RECORD side (altime = time + frametime*(1+nudge), see
        // RecordTime). For a shot that belongs to an input command, the time the client was drawing refines it.
        PeerState peer = _byPlayer[sp];
        uint command = WeaponShot.Index == 0 && ReferenceEquals(WeaponShot.Actor, sp) ? WeaponShot.Seq : 0u;
        float t = peer.ViewTimes.Resolve(command, _world.Time, latency, peer.RttJitter,
            snapshotInterval: _world.Simulation.TickSeconds,
            recordShift: LagCompensation.RecordTime(0f, SimulationLoopTicRate, _antilagNudge),
            limit: _world.Services.Cvars.GetFloat("sv_antilag_viewtime_max"));

        // players (FOREACH_CLIENT IS_PLAYER && it != ignore → antilag_takeback(it, CS(it), time - lag)).
        _antilagRestore.Clear();
        foreach (KeyValuePair<Player, AntilagBuffer> kv in _antilag)
        {
            if (ReferenceEquals(kv.Key, sp) || !kv.Value.HasData)
                continue;
            _antilagRestore[kv.Key] = kv.Key.Origin;
            _world.Services.Entities.SetOrigin(kv.Key, kv.Value.SampleAt(t));
        }

        // monsters + nades + manned vehicles (IL_EACH g_monsters / IL_EACH g_projectiles[classname=="nade"] →
        // antilag_takeback(it, it, ...); the vehicle case is Base's recursion into the player's `.vehicle`).
        // The shooter's OWN vehicle is excluded too: Base reaches a vehicle via its pilot's antilag_takeback,
        // and the player loop skips `it == ignore`, so a shooter piloting a vehicle never rewinds their own body.
        Entity? shooterVehicle = sp.Vehicle;
        _antilagEntityRestore.Clear();
        foreach (KeyValuePair<Entity, AntilagBuffer> kv in _antilagEntities)
        {
            if (ReferenceEquals(kv.Key, shooter) || ReferenceEquals(kv.Key, shooterVehicle)
                || kv.Key.IsFreed || !kv.Value.HasData)
                continue;
            _antilagEntityRestore[kv.Key] = kv.Key.Origin;
            _world.Services.Entities.SetOrigin(kv.Key, kv.Value.SampleAt(t));
        }
    }

    /// <summary><see cref="ILagCompensation.End"/>: restore every rewound entity — players, monsters, nades, and
    /// manned vehicle bodies — to its authoritative present position (<c>antilag_restore_all</c>).</summary>
    public void EndLagComp()
    {
        if (!_lagCompActive)
            return;
        foreach (KeyValuePair<Player, NVec3> kv in _antilagRestore)
            _world.Services.Entities.SetOrigin(kv.Key, kv.Value);
        _antilagRestore.Clear();
        foreach (KeyValuePair<Entity, NVec3> kv in _antilagEntityRestore)
            if (!kv.Key.IsFreed)
                _world.Services.Entities.SetOrigin(kv.Key, kv.Value);
        _antilagEntityRestore.Clear();
        _lagCompActive = false;
    }

    /// <summary>The ambient <see cref="LagComp"/> provider weapon code calls; routes to <see cref="BeginLagComp"/>/<see cref="EndLagComp"/>.</summary>
    private sealed class LagCompProvider : ILagCompensation
    {
        private readonly ServerNet _net;
        public LagCompProvider(ServerNet net) => _net = net;
        public void Begin(Entity shooter) => _net.BeginLagComp(shooter);
        public void BeginForced(Entity shooter) => _net.BeginLagComp(shooter, force: true);
        public void End() => _net.EndLagComp();
    }

    // Snapshot entity count is patched after the loop (we don't know it up front without a pre-scan).
    private static int ReserveCount(BitWriter w) { int at = w.Length; w.WriteUShort(0); return at; }

    private static void PatchCount(BitWriter w, int at, int count)
        => w.PatchUShortAt(at, count);

    // =====================================================================================
    //  Effect + notification NET sinks (resolves the EffectEmitter / NotificationSystem TODOs)
    // =====================================================================================

    private readonly struct CapturedNotification
    {
        public readonly NotificationDispatch Dispatch;
        public CapturedNotification(in NotificationDispatch d) { Dispatch = d; }
    }

    /// <summary>A sound, and the player's input command it came out of, if one did.</summary>
    private readonly record struct CapturedSound(VortexArena.Engine.Simulation.SoundEvent Event, Entity? Shooter, int Shot);

    /// <summary>An effect, and the player's input command it came out of, if one did.</summary>
    private readonly record struct CapturedEffect(EffectRequest Request, Entity? Shooter, int Shot);

    internal void CaptureEffect(in EffectRequest request)
    {
        if (request.CasingOwner is { } shooter)
        {
            // Stock selects recipients inside SpawnCasing. Later movement, observer transitions and catch-up
            // ticks may change the scene before EncodeGameState flushes the frame.
            int queueIndex = _effectQueue.Count;
            bool hasRecipient = false;
            foreach (PeerState peer in _peers.Values)
            {
                if (!peer.Accepted || peer.Player is not { } recipient
                    || !_world.Commands.GetClientCvarBool(recipient, "cl_casings", fallback: true))
                    continue;

                bool firstPerson = ReferenceEquals(recipient, shooter)
                    || (recipient.IsObserver && ReferenceEquals(recipient.Spectatee, shooter));
                if (firstPerson
                    ? (int)_world.Commands.GetClientCvarFloat(recipient, "r_drawviewmodel", fallback: 1f) == 0
                    : !CasingShooterInPvs(recipient, shooter))
                    continue;

                (peer.CasingDeliveries ??= new()).Add(new CasingDelivery(queueIndex, firstPerson));
                hasRecipient = true;
            }
            if (!hasRecipient)
                return;
        }
        _effectQueue.Add(new CapturedEffect(request, WeaponShot.Actor, VortexArena.Net.ShotTag.Current));
    }

    internal void CaptureNotification(in NotificationDispatch d) => _notifyQueue.Add(new CapturedNotification(d));

    /// <summary>SoundService.Broadcast handler — queue a server-emitted sound for this frame's sound bundle.</summary>
    private void OnSoundEmitted(VortexArena.Engine.Simulation.SoundEvent e)
    {
        _soundQueue.Add(new CapturedSound(e, WeaponShot.Actor, VortexArena.Net.ShotTag.Current));
        if (_antiCheatTelemetry is not null && !e.Stop && e.Volume > 0.05f && e.Source is Player sp)
            _combatContext.RecordAudibleSound(NetIdForPlayer(sp), _world.Time);
    }

    private void OnSoundPrecached(string sample)
    {
        foreach (PeerState peer in _peers.Values)
            if (peer.Accepted)
                SendSoundPrecache(peer.PeerId, sample);
    }

    private void SendSoundPrecache(int peerId, string sample)
    {
        if (!VortexArena.Legacy.Csqc.LegacyQcHost.IsSafePath(sample))
            return;
        _scratchWriter.Reset();
        _scratchWriter.WriteByte((byte)NetControl.SoundPrecache);
        _scratchWriter.WriteString(sample);
        SendPacket(peerId, _scratchWriter.WrittenSpan, reliable: true);
    }

    /// <summary>
    /// Flush the per-frame captured effects + notifications to clients. Effects go in an unreliable
    /// <see cref="NetControl.EventBundle"/> (fire-and-forget, like the QC temp-entities), notifications in a
    /// reliable <see cref="NetControl.ReliableBundle"/> (kill-feed / scores must arrive). Both honor the
    /// per-request exclusion/target so a shooter doesn't get told about their own muzzleflash twice, etc.
    /// </summary>
    private void FlushEventBundles()
    {
        FlushEffects();
        FlushFireballBlasts();
        FlushSounds();
        FlushNotifications();
        FlushReplayEvents();
        FlushDamageIndicators();
        FlushKilledBy();
    }

    private VortexArena.Common.Framework.HookHandler<VortexArena.Common.Gameplay.Damage.DeathEvent>? _killedByHandler;
    private readonly List<(Player Victim, Player Killer, int WeaponId)> _killedByQueue = new();

    // Runs last on the death bus, once a gametype had its chance to change who gets the kill.
    private bool OnPlayerKilled(ref VortexArena.Common.Gameplay.Damage.DeathEvent ev)
    {
        if (ev.Victim is Player victim && ev.Attacker is Player killer && !ReferenceEquals(victim, killer)
            && _byPlayer.ContainsKey(victim))
        {
            string weapon = VortexArena.Common.Gameplay.Damage.DeathTypes.WeaponNetNameOf(ev.DeathType);
            int weaponId = weapon.Length > 0 && Weapons.ByName(weapon) is { } w ? w.RegistryId : -1;
            _killedByQueue.Add((victim, killer, weaponId));
        }
        if (_antiCheatTelemetry is { Active: true } vxac && ev.Victim is Player vxVictim)
        {
            string weapon = VortexArena.Common.Gameplay.Damage.DeathTypes.WeaponNetNameOf(ev.DeathType);
            int weaponId = weapon.Length > 0 && Weapons.ByName(weapon) is { } w ? w.RegistryId : 0;
            ushort killerSlot = ev.Attacker is Player vxKiller ? (ushort)Math.Clamp(NetIdForPlayer(vxKiller), 0, ushort.MaxValue) : (ushort)0;
            ushort victimSlot = (ushort)Math.Clamp(NetIdForPlayer(vxVictim), 0, ushort.MaxValue);
            vxac.TryRecordMatchEvent(new VortexArena.Net.AntiCheat.VxacMatchEvent
            {
                Tick = _vxacTick,
                ServerTime = _world.Time,
                EventKind = VortexArena.Net.AntiCheat.VxacEventKind.Kill,
                WeaponId = (byte)Math.Clamp(weaponId, 0, 255),
                ActorSlot = killerSlot,
                TargetSlot = victimSlot,
            });
        }
        return false;
    }

    private void FlushKilledBy()
    {
        foreach (var (victim, killer, weaponId) in _killedByQueue)
        {
            if (!_byPlayer.TryGetValue(victim, out PeerState? peer) || !peer.Accepted)
                continue;
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.KilledBy);
            KilledByWire.Write(_scratchWriter, new KilledBy(NetIdFor(killer), weaponId));
            SendPacket(peer.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
        _killedByQueue.Clear();
    }

    private readonly List<VortexArena.Net.Demo.DemoEventPacket> _replayEvents = new();

    /// <summary>
    /// [T76] Re-broadcast the recorded event packets the demo playhead crossed. Drained HERE — inside the same
    /// encode, right after the snapshot carrying the matching recorded entity state — instead of from the replay
    /// drive in NetGame._Process: there they went straight to the transport before the tick that built the
    /// snapshot, so a viewer could get a projectile's sound before the projectile, and on a threaded host they
    /// skipped the worker outbox altogether and raced the staged snapshots. Live order is snapshot, then this
    /// tick's events (the recorder stamps events with the tick just recorded); this keeps it. A replay world is
    /// inert, so the live effect/sound/notification queues above are empty and add nothing in between.
    /// </summary>
    private void FlushReplayEvents()
    {
        if (ReplaySource is null || FlushRoutedReplayEvents()) // [T80] a relay routes each viewer's own events
            return;
        ReplaySource.DrainEvents(_replayEvents);
        for (int i = 0; i < _replayEvents.Count; i++)
            BroadcastPacket(_replayEvents[i].Data, _replayEvents[i].Reliable);
        _replayEvents.Clear();
    }

    private void OnPlayerDamaged(Player victim, NVec3 sourceOrigin, float damage)
    {
        if (damage <= 0f)
            return;
        if (_byPlayer.ContainsKey(victim))
        {
            _damageIndicatorQueue.Add((victim, sourceOrigin, damage));
            return;
        }
        foreach (PeerState st in _peers.Values)
        {
            if (st.Accepted && st.Player is { IsObserver: true } obs && ReferenceEquals(obs.Spectatee, victim))
            {
                _damageIndicatorQueue.Add((victim, sourceOrigin, damage));
                return;
            }
        }
    }

    private void FlushDamageIndicators()
    {
        if (_damageIndicatorQueue.Count == 0)
            return;
        for (int i = 0; i < _damageIndicatorQueue.Count; i++)
        {
            var (victim, sourceOrigin, damage) = _damageIndicatorQueue[i];
            foreach (PeerState st in _peers.Values)
            {
                if (!st.Accepted || st.Player is null)
                    continue;
                bool match = ReferenceEquals(st.Player, victim)
                    || (st.Player.IsObserver && ReferenceEquals(st.Player.Spectatee, victim));
                if (!match)
                    continue;
                _scratchWriter.Reset();
                _scratchWriter.WriteByte((byte)NetControl.DamageIndicator);
                _scratchWriter.WriteFloat(sourceOrigin.X);
                _scratchWriter.WriteFloat(sourceOrigin.Y);
                _scratchWriter.WriteFloat(sourceOrigin.Z);
                _scratchWriter.WriteFloat(damage);
                SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: false);
            }
        }
        _damageIndicatorQueue.Clear();
    }

    private void CaptureFireballBlast(FireballBlastEffect effect)
        => _fireballBlasts.Add(new LinkedFireballBlast(effect, Api.Clock.Time + FireballAvailabilitySeconds));

    private void DiscardExpiredFireballBlasts()
    {
        float now = _world.Time;
        _fireballBlasts.RemoveAll(blast => blast.ExpiresAt <= now);
    }

    private void FlushFireballBlasts()
    {
        if (_fireballBlasts.Count == 0)
            return;

        DiscardExpiredFireballBlasts();
        for (int i = 0; i < _fireballBlasts.Count; i++)
        {
            LinkedFireballBlast blast = _fireballBlasts[i];
            if (blast.Published)
                continue;

            WriteFireballBlast(blast.Effect);
            foreach (PeerState peer in _peers.Values)
                if (peer.Accepted)
                    SendPacket(peer.PeerId, _eventWriter.WrittenSpan, reliable: true);
            DemoSink?.RecordEventPacket(_eventWriter.WrittenSpan, reliable: true); // [T78] blasts replay like effects

            _fireballBlasts[i] = blast with { Published = true };
        }
    }

    private void SendActiveFireballBlasts(int peerId)
    {
        if (_fireballBlasts.Count == 0)
            return;

        DiscardExpiredFireballBlasts();
        foreach (LinkedFireballBlast blast in _fireballBlasts)
        {
            // Unpublished blasts will go to this peer on their first flush, alongside other accepted peers.
            if (!blast.Published)
                continue;
            WriteFireballBlast(blast.Effect);
            SendPacket(peerId, _eventWriter.WrittenSpan, reliable: true);
        }
    }

    private void WriteFireballBlast(FireballBlastEffect effect)
    {
        _eventWriter.Reset();
        _eventWriter.WriteByte((byte)NetControl.FireballBlast);
        FireballBlastWire.Write(_eventWriter, effect);
    }

    private readonly record struct EncodedEffect(Entity? Except, int CasingQueueIndex,
        int Offset, int FirstPersonOffset, int Length, Entity? Shooter, int Shot, Entity? ShotOwner);

    private void FlushEffects()
    {
        if (_effectQueue.Count == 0)
            return;

        // [T62] Demo tap: the demo is omniscient, so record EVERY effect unfiltered (the per-recipient "except"
        // routing below is a live-shooter courtesy that doesn't apply to a replay viewer).
        if (DemoSink is { } demoSink) // [T80] read once: the host may swap the tap between ticks
        {
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.EventBundle);
            int dpos = ReserveCount(_scratchWriter);
            int dn = 0;
            for (int i = 0; i < _effectQueue.Count; i++)
                if (WriteEffect(_scratchWriter, _effectQueue[i].Request)) dn++;
            PatchCount(_scratchWriter, dpos, dn);
            if (dn > 0)
                demoSink.RecordEventPacket(_scratchWriter.WrittenSpan, reliable: false);
        }

        if (_effectQueue.Exists(static e => e.Request.Except is not null || e.Request.CasingOwner is not null || e.Shot != 0 || e.Request.ShotOwner is not null))
        {
            // Encode once, then filter in queue order so casings stay in sequence with shared gib splashes.
            _effectRecordsWriter.Reset();
            for (int i = 0; i < _effectQueue.Count; i++)
            {
                EffectRequest request = _effectQueue[i].Request;
                int offset = _effectRecordsWriter.Length;
                if (!WriteEffect(_effectRecordsWriter, request))
                    continue;
                int length = _effectRecordsWriter.Length - offset;
                int viewOffset = _effectRecordsWriter.Length;
                if (request.CasingOwner is not null)
                    WriteEffect(_effectRecordsWriter, request, firstPersonCasing: true);
                else if (request.ShotOwner is not null)
                    WriteEffect(_effectRecordsWriter, request, ownShot: true);
                int casingQueueIndex = request.CasingOwner is not null ? i : -1;
                _encodedEffects.Add(new EncodedEffect(request.Except, casingQueueIndex, offset, viewOffset, length,
                    _effectQueue[i].Shooter, _effectQueue[i].Shot, request.ShotOwner));
            }

            foreach (PeerState peer in _peers.Values)
            {
                if (peer.Accepted && peer.Player is { } player && WriteRecipientEffects(player, peer.CasingDeliveries))
                    SendPacket(peer.PeerId, _eventWriter.WrittenSpan, reliable: false);
                peer.CasingDeliveries?.Clear();
            }
            _encodedEffects.Clear();
        }
        else
        {
            _eventWriter.Reset();
            _eventWriter.WriteByte((byte)NetControl.EventBundle);
            int countPosition = ReserveCount(_eventWriter);
            int count = 0;
            foreach (CapturedEffect effect in _effectQueue)
            {
                if (WriteEffect(_eventWriter, effect.Request))
                    count++;
            }
            PatchCount(_eventWriter, countPosition, count);
            if (count > 0)
                BroadcastPacket(_eventWriter.WrittenSpan, reliable: false);
        }

        _effectQueue.Clear();
    }

    private bool WriteRecipientEffects(Player recipient, List<CasingDelivery>? casingDeliveries)
    {
        _eventWriter.Reset();
        _eventWriter.WriteByte((byte)NetControl.EventBundle);
        int countPosition = ReserveCount(_eventWriter);
        int count = 0;
        int deliveryIndex = 0;
        (int Shot, bool OwnFlash) marked = default;
        foreach (EncodedEffect effect in _encodedEffects)
        {
            // The shooter is told which command their effects came from, so that their client leaves out what it
            // has shown already. That goes for the muzzle flash too, which they are otherwise not sent: a shot
            // their client did not see coming would have no flash at all.
            int shot = ReferenceEquals(effect.Shooter, recipient) ? effect.Shot : 0;
            bool ownFlash = ReferenceEquals(effect.Except, recipient);
            if (ownFlash && shot == 0)
                continue;

            int offset = effect.Offset;
            if (effect.CasingQueueIndex >= 0)
            {
                if (casingDeliveries is null)
                    continue;
                while (deliveryIndex < casingDeliveries.Count
                    && casingDeliveries[deliveryIndex].QueueIndex < effect.CasingQueueIndex)
                    deliveryIndex++;
                if (deliveryIndex == casingDeliveries.Count
                    || casingDeliveries[deliveryIndex].QueueIndex != effect.CasingQueueIndex)
                    continue;
                if (casingDeliveries[deliveryIndex++].FirstPerson)
                    offset = effect.FirstPersonOffset;
            }
            else if (effect.ShotOwner is { } shooter && (ReferenceEquals(recipient, shooter)
                || recipient.IsObserver && ReferenceEquals(recipient.Spectatee, shooter)))
            {
                offset = effect.FirstPersonOffset;
            }

            if (marked != (shot, ownFlash))
            {
                marked = (shot, ownFlash);
                VortexArena.Net.ShotTag.WriteEffectRecord(_eventWriter, shot, ownFlash);
                count++;
            }
            _eventWriter.WriteBytes(_effectRecordsWriter.WrittenSpan.Slice(offset, effect.Length));
            count++;
        }

        PatchCount(_eventWriter, countPosition, count);
        return count > 0;
    }

    private bool CasingShooterInPvs(Player recipient, Entity shooter)
    {
        if (_world.Pvs is not { HasVis: true } pvs)
            return true;

        // SpawnCasing tests the recipient's eye against the firing player's linked bounds.
        NVec3 eye = recipient.Origin + recipient.ViewOfs;
        int cluster = pvs.LeafCluster(pvs.FindLeaf(eye));
        return cluster >= 0 && pvs.BoxAnyClusterVisibleFrom(cluster,
            shooter.Origin + shooter.Mins - NVec3.One, shooter.Origin + shooter.Maxs + NVec3.One);
    }

    /// <summary>
    /// Encode one effect into the bundle: the registered effect id (ushort) then the EFF_NET_* body from
    /// <see cref="EffectNetProtocol.Encode"/> (the faithful QC Net_Write_Effect layout). Returns false for a
    /// non-networkable request (no registered effect / count-0 point effect) so the count stays accurate.
    /// </summary>
    private bool WriteEffect(BitWriter w, in EffectRequest r, bool firstPersonCasing = false, bool ownShot = false)
    {
        // Engine-fallback by-name path (QC Send_Effect_ → __pointparticles(_particleeffectnum(name))): no registered
        // Effect carries the name, so write the ByNameSentinelId + the effectinfo NAME and let the client resolve it
        // through its own effectinfo.txt catalog (DP's _particleeffectnum). This makes unregistered effectinfo names
        // (arbitrary cheat args, non-canonical impact_<material>) reach REMOTE clients, not just the listen-server
        // in-process mirror.
        Span<byte> body = stackalloc byte[EffectNetProtocol.MaxBodyBytes];
        bool byName = r.Effect is null;
        int length;
        if (!(byName ? EffectNetProtocol.TryEncodeByName(body, r, out length)
                     : EffectNetProtocol.TryEncode(body, r, out length, firstPersonCasing)))
            return false;

        int shooter = r.FlashWeapon is null ? 0 : NetIdForEntity(r.Except);
        if (shooter > 0)
            body[12] |= MuzzleFlashSource.Flag; // extraflags immediately after the origin
        if (r.ArcPath is not null)
            body[12] |= ArcPathWire.Flag;
        if (ownShot)
            body[12] |= EffectNetProtocol.NetOwnShot;
        w.WriteUShort(r.Effect?.RegistryId ?? EffectNetProtocol.ByNameSentinelId);
        int sizePos = w.Length;
        w.WriteUShort(length + (shooter > 0 ? MuzzleFlashSource.Size : 0)
            + (r.ArcPath is { } arc ? ArcPathWire.Size(arc) : 0));
        if (byName) w.WriteString(r.EffectName);
        w.WriteBytes(body.Slice(0, length));
        if (shooter > 0)
            new MuzzleFlashSource(shooter, r.FlashWeapon!.RegistryId, r.FlashMode).Write(w);
        // The weapon knows its shooter by entity number, clients know players by net id.
        if (r.ArcPath is { } path) ArcPathWire.Write(w, path with { Shooter = NetIdOfPlayer(path.Shooter) });
        if (byName) PatchCount(w, sizePos, w.Length - sizePos - sizeof(ushort));
        return true;
    }

    /// <summary>
    /// Flush this frame's captured positional sounds to all clients in one unreliable
    /// <see cref="NetControl.SoundBundle"/>. DP <c>sound()</c> is a pure broadcast — no per-recipient exclusion
    /// (unlike effects) — so this is a single shared bundle. One record per emission; repeats are kept
    /// (shotgun pellets, footsteps). PHS/occlusion culling is a follow-up.
    /// </summary>
    private void FlushSounds()
    {
        if (_soundQueue.Count == 0)
            return;

        // Players whose shots made sounds (so their commands are named) OR who have a per-recipient unicast sound
        // (e.g. Vortex/Vaporizer `nexwhoosh` fly-by via soundtoat/MSG_ONE) receive a custom bundle. Everyone else
        // shares the broadcast-only bundle. BroadcastPacket and SendPacket, NOT _transport directly — on the
        // threaded path this runs on the sim worker and the Godot ENet peer is main-thread-affine.
        bool custom = false;
        foreach (PeerState peer in _peers.Values)
            if (peer.Accepted && peer.Player is { } player && NeedsCustomSoundBundle(player))
            {
                custom = true;
                if (WriteSounds(player) > 0)
                    SendPacket(peer.PeerId, _eventWriter.WrittenSpan, reliable: false);
            }

        if (WriteSounds(null) > 0)
        {
            if (!custom)
                BroadcastPacket(_eventWriter.WrittenSpan, reliable: false);
            else
                foreach (PeerState peer in _peers.Values)
                    if (peer.Accepted && !(peer.Player is { } player && NeedsCustomSoundBundle(player)))
                        SendPacket(peer.PeerId, _eventWriter.WrittenSpan, reliable: false);
            // [T62] Demo tap: record the broadcast bundle (unicast per-client fly-bys stay client-private).
            DemoSink?.RecordEventPacket(_eventWriter.WrittenSpan, reliable: false);
        }

        _soundQueue.Clear();
    }

    private static bool MatchesSoundRecipient(Player player, Entity target)
        => ReferenceEquals(player, target) || (player.IsObserver && ReferenceEquals(player.Spectatee, target));

    private bool NeedsCustomSoundBundle(Player player)
    {
        foreach (CapturedSound sound in _soundQueue)
        {
            if (sound.Shot != 0 && ReferenceEquals(sound.Shooter, player))
                return true;
            if (sound.Event.Recipient is { } target && MatchesSoundRecipient(player, target))
                return true;
        }
        return false;
    }

    /// <summary>Write the queued sounds for <paramref name="recipient"/> (null = broadcast-only bundle).</summary>
    private int WriteSounds(Player? recipient)
    {
        _eventWriter.Reset();
        _eventWriter.WriteByte((byte)NetControl.SoundBundle);
        int countPos = ReserveCount(_eventWriter);
        int n = 0;
        foreach (CapturedSound sound in _soundQueue)
        {
            if (sound.Event.Recipient is { } target)
            {
                if (recipient is null || !MatchesSoundRecipient(recipient, target))
                    continue;
            }
            int shot = recipient is not null && ReferenceEquals(sound.Shooter, recipient) ? sound.Shot : 0;
            if (WriteSound(_eventWriter, sound.Event, shot)) n++;
        }
        PatchCount(_eventWriter, countPos, n);
        return n;
    }

    /// <summary>
    /// Encode one sound record via the shared <see cref="VortexArena.Net.SoundWire"/> codec: sample, origin (raw
    /// floats, matching <see cref="WriteEffect"/>'s origin — NOT the quantized WriteVector path), volume,
    /// attenuation, channel, the SOURCE entity's net id, and the loop/stop flags. The net id + flags let the
    /// client key a looping AudioStreamPlayer3D by (entity, channel) and replace/stop it as the emitter moves
    /// (Arc beam owner, vehicles). Returns false for a non-stop record with an empty sample (nothing to play) so
    /// the bundle count stays accurate; a STOP record is always written though its sample is empty. Inverse of
    /// <c>ClientNet.HandleSoundBundle</c>.
    /// </summary>
    private bool WriteSound(BitWriter w, in VortexArena.Engine.Simulation.SoundEvent e, int shot)
    {
        if (!e.Stop && string.IsNullOrEmpty(e.Sample))
            return false;
        var rec = new VortexArena.Net.SoundWire
        {
            Sample = e.Sample,
            Origin = e.Origin,
            Volume = e.Volume,
            Attenuation = e.Attenuation,
            Channel = (int)e.Channel,
            SourceNetId = NetIdForEntity(e.Source),
            Loop = e.Loop,
            Stop = e.Stop,
            Pitch = e.Pitch,
            Shot = shot,
        };
        rec.Write(w);
        return true;
    }

    /// <summary>
    /// The network id of a sound's SOURCE entity — the SAME id space the snapshot uses (<see cref="BuildEntitySet"/>),
    /// so the client can match a looping sound to the player/vehicle entity it follows. Players get their small
    /// stable id (<see cref="NetIdFor"/>); any other entity gets the <see cref="EntityNetBase"/>+index id. 0 when
    /// the entity is null or the id would overflow the ushort wire field — the loop then simply doesn't follow
    /// (it still plays at its emit origin).
    /// </summary>
    internal int NetIdForEntity(Entity? e)
    {
        if (e is null) return 0;
        if (e is Player p) return NetIdFor(p);
        int id = EntityNetBase + e.Index;
        return id <= ushort.MaxValue ? id : 0;
    }

    /// <summary>The net id of the player with this entity number, or 0.</summary>
    private int NetIdOfPlayer(int entity)
    {
        IReadOnlyList<Player> players = _world.Clients.Players;
        for (int i = 0; i < players.Count; i++)
            if (players[i].Index == entity) return NetIdFor(players[i]);
        return 0;
    }

    private void FlushNotifications()
    {
        if (_notifyQueue.Count == 0)
            return;

        // [T62] Demo tap: record the BROADCAST notifications (kill-feed / captures — NOTIF_ALL/ALL_EXCEPT; a
        // replay viewer is never the excluded player). Targeted per-player notifications (pickup messages,
        // private centerprints) are personal to the original recipient and stay out of the demo.
        if (DemoSink is { } demoSink) // [T80] read once: the host may swap the tap between ticks
        {
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.ReliableBundle);
            int dpos = ReserveCount(_scratchWriter);
            int dn = 0;
            for (int i = 0; i < _notifyQueue.Count; i++)
            {
                NotificationDispatch d = _notifyQueue[i].Dispatch;
                if (d.Broadcast is not (NotifBroadcast.All or NotifBroadcast.AllExcept))
                    continue;
                WriteNotification(_scratchWriter, d);
                RecordDemoMarker(d); // [T78] frags, flag events, round ends → timeline markers
                dn++;
            }
            PatchCount(_scratchWriter, dpos, dn);
            if (dn > 0)
                demoSink.RecordEventPacket(_scratchWriter.WrittenSpan, reliable: true);
        }

        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null) continue;

            _reliableWriter.Reset();
            _reliableWriter.WriteByte((byte)NetControl.ReliableBundle);
            int cpos = ReserveCount(_reliableWriter);
            int n = 0;
            for (int i = 0; i < _notifyQueue.Count; i++)
            {
                NotificationDispatch d = _notifyQueue[i].Dispatch;
                if (!NotificationReaches(d, st.Player)) continue;
                WriteNotification(_reliableWriter, d);
                n++;
            }
            PatchCount(_reliableWriter, cpos, n);
            if (n > 0)
                SendPacket(st.PeerId, _reliableWriter.WrittenSpan, reliable: true);
        }

        _notifyQueue.Clear();
    }

    /// <summary>
    /// Does a notification's broadcast/target reach this player? (the QC NOTIF_ONE/ALL/EXCEPT routing).
    /// Includes spectator-follow routing: IS_SPEC(to) && to.enemy == other for NOTIF_ONE/ALL_EXCEPT;
    /// IS_SPEC(to) && to.enemy.team == other.team for NOTIF_TEAM[_EXCEPT].
    /// </summary>
    private static bool NotificationReaches(in NotificationDispatch d, Player p)
    {
        switch (d.Broadcast)
        {
            case NotifBroadcast.All:
                return true;
            case NotifBroadcast.AllExcept:
                // Exclude the target and spectators following the target.
                return !ReferenceEquals(d.Target, p)
                    && !(p.IsObserver && p.Spectatee == d.Target);
            case NotifBroadcast.One:
                // Reach the target and spectators following the target.
                return ReferenceEquals(d.Target, p)
                    || (p.IsObserver && p.Spectatee == d.Target);
            case NotifBroadcast.OneOnly:
                // Reach only the target, not spectators.
                return ReferenceEquals(d.Target, p);
            case NotifBroadcast.Team:
                // Reach the target's team and spectators following the target's team.
                if (d.Target is not Player t)
                    return false;
                return t.Team == p.Team
                    || (p.IsObserver && p.Spectatee?.Team == t.Team);
            case NotifBroadcast.TeamExcept:
                // Reach the target's team except the target, and spectators following the target's team
                // (but not the target themselves).
                if (d.Target is not Player te)
                    return false;
                // QC factors `to_client != other_client` over BOTH branches (all.qc:78-82): never reach the target.
                return !ReferenceEquals(d.Target, p)
                    && (te.Team == p.Team
                        || (p.IsObserver && p.Spectatee != d.Target && p.Spectatee?.Team == te.Team));
            default:
                return true;
        }
    }

    /// <summary>
    /// Encode a notification: its registry id (ushort), the resolved text, and the raw string/float args (so
    /// the client can re-localize/re-format if it wants). Compact + reliable.
    /// </summary>
    private void WriteNotification(BitWriter w, in NotificationDispatch d)
    {
        w.WriteUShort(d.Notification.RegistryId);
        w.WriteByte((byte)d.WireType); // normally d.Notification.Type; a CenterKill retraction overrides it
        w.WriteString(d.Text);
        w.WriteByte(d.StringArgs.Length);
        for (int i = 0; i < d.StringArgs.Length; i++) w.WriteString(d.StringArgs[i]);
        w.WriteByte(d.FloatArgs.Length);
        for (int i = 0; i < d.FloatArgs.Length; i++) w.WriteFloat(d.FloatArgs[i]);
    }

    // The world's fixed tick dt (SimulationLoop.TicRate is the per-tick seconds, 1/72). Mirrored from the
    // engine constant so the input dt fallback and the advertised tick rate stay in lockstep with the sim.
    private const float SimulationLoopTicRate = VortexArena.Engine.Simulation.SimulationLoop.TicRate;

    private sealed class EffectNetSink : IEffectSink
    {
        private readonly ServerNet _net;
        public EffectNetSink(ServerNet net) => _net = net;
        public void Emit(in EffectRequest request) => _net.CaptureEffect(request);
        public void Emit(FireballBlastEffect effect) => _net.CaptureFireballBlast(effect);
        public void Emit(AttachedDamageHit hit)
            => _net._attachedDamageHits.Add((hit, hit.Target is Player p && p.SpawnParity,
                WeaponShot.Actor, VortexArena.Net.ShotTag.Current));
    }

    private sealed class NotificationNetSink : INotificationSink
    {
        private readonly ServerNet _net;
        public NotificationNetSink(ServerNet net) => _net = net;
        public void Dispatch(in NotificationDispatch dispatch) => _net.CaptureNotification(dispatch);
    }

    public void Dispose()
    {
        // (Any in-progress demo is finalized by NetGame.Shutdown → StopDemoRecording before this runs.)
        SetAntiCheatTelemetry(null);

        _fireballBlasts.Clear();
        ListenForMatchEvents(false); // [match events] the static event must not keep a torn-down server alive
        if (_world.GameType is Onslaught ons)
            ons.RadarRequested -= SendOnslaughtRadar;
        // restore the default recording sinks so a torn-down server doesn't leave dangling net sinks.
        if (EffectEmitter.Sink is EffectNetSink) EffectEmitter.Sink = EffectEmitter.Recorder;
        if (NotificationSystem.Sink is NotificationNetSink) NotificationSystem.Sink = NotificationSystem.Recorder;
        _world.Services.SoundImpl.Broadcast -= OnSoundEmitted; // drop the sound capture (avoid a re-host double-subscribe)
        _world.Services.SoundImpl.SamplePrecached -= OnSoundPrecached;
        VortexArena.Common.Gameplay.Damage.DamageSystem.PlayerDamaged -= OnPlayerDamaged;
        _damageIndicatorQueue.Clear();
        if (_killedByHandler is not null) VortexArena.Common.Gameplay.Damage.Combat.Death.Remove(_killedByHandler);
        _killedByQueue.Clear();
        if (LagComp.Provider is LagCompProvider) LagComp.Provider = null;
        // drop the per-player physics resolver only if it is still OURS (a re-host may have installed a new one).
        if (ReferenceEquals(MovementParameters.PresetProvider, _presetProvider))
            MovementParameters.PresetProvider = null;
        // Unhook before disposing, and only if it is still OURS (same rule as the preset provider above): the
        // world can outlive this ServerNet, and a sv_master_catalog_refresh landing afterwards would report a
        // rebuild that a disposed lane cancels on the spot.
        if (ReferenceEquals(_world.Commands.MasterCatalogRefreshHandler, _catalogRefreshHook))
            _world.Commands.MasterCatalogRefreshHandler = null;
        Menu.MenuState.ContentRescanned -= OnContentRescanned;
        // DS-7 first: it joins its in-flight announce (bounded wait) while the transport is still alive, so a
        // map change that tears this down mid-announce does not race the socket out from under the worker.
        _mapPackageResolver?.Dispose();
        _mapPackageResolver = null;
        _announce?.Dispose();
        _master?.Dispose();
        _master = null; // a _Process still queued this frame must not poll the closed socket
        _world.Mods?.AttachTransport(null);
        _world.PeerIdProvider = null;
        _mods?.Dispose();
        _mods = null;
        _transport.Dispose();
    }
}
